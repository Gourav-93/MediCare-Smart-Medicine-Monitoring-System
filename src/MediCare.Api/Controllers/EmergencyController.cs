using System.Security.Claims;
using MediCare.Data;
using MediCare.DTOs;
using MediCare.Models;
using MediCare.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MySqlConnector;

namespace MediCare.Controllers;

[ApiController]
[Route("api/emergency")]
[Authorize(Roles = "PATIENT,CAREGIVER,ADMIN")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class EmergencyController(
    AppDbContext context,
    TimeProvider timeProvider,
    IEmailService emailService,
    ILogger<EmergencyController> logger) : ControllerBase
{
    private int CurrentUserId =>
        int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
            ? id
            : 0;

    private string CurrentRole =>
        User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;

    [HttpPost]
    [Authorize(Roles = "PATIENT")]
    public async Task<IActionResult> CreateEmergency(
        [FromBody] EmergencyAlertDto dto,
        CancellationToken cancellationToken)
    {
        if (CurrentUserId <= 0)
            return Unauthorized();

        var patient = await context.Patients
            .Include(item => item.User)
            .FirstOrDefaultAsync(
                item => item.UserId == CurrentUserId,
                cancellationToken);

        if (patient == null)
            return NotFound(new { message = "Patient profile not found." });

        var idempotencyKey = string.IsNullOrWhiteSpace(dto.IdempotencyKey)
            ? Request.Headers["Idempotency-Key"].FirstOrDefault()
            : dto.IdempotencyKey.Trim();
        idempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey)
            ? Guid.NewGuid().ToString("N")
            : idempotencyKey.Trim();

        if (idempotencyKey.Length is < 16 or > 100 ||
            idempotencyKey.Any(character =>
                !(char.IsLetterOrDigit(character) || character is '-' or '_' or '.')))
        {
            return BadRequest(new
            {
                message = "Idempotency key must be 16-100 letters, digits, dots, dashes, or underscores."
            });
        }

        await using var transaction = await context.Database
            .BeginTransactionAsync(cancellationToken);

        // Serialize emergency creation for this patient across requests and API instances.
        // The lock remains held until the alert and its notifications are committed.
        var connection = context.Database.GetDbConnection();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = "SELECT Id FROM Patients WHERE Id = @patientId FOR UPDATE";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@patientId";
            parameter.Value = patient.Id;
            command.Parameters.Add(parameter);
            await command.ExecuteScalarAsync(cancellationToken);
        }

        var duplicate = await context.EmergencyAlerts.AsNoTracking()
            .FirstOrDefaultAsync(alert => alert.PatientId == patient.Id &&
                alert.IdempotencyKey == idempotencyKey, cancellationToken);
        if (duplicate == null)
            duplicate = await context.EmergencyAlerts.AsNoTracking()
                .Where(alert => alert.PatientId == patient.Id && alert.Status != "RESOLVED")
                .OrderByDescending(alert => alert.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);

        if (duplicate != null)
        {
            await transaction.CommitAsync(cancellationToken);
            return Ok(new { emergencyId = duplicate.Id, Status = duplicate.Status, duplicate = true });
        }

        var caregivers = await context.CaregiverPatients
            .AsNoTracking()
            .Include(link => link.Caregiver)
                .ThenInclude(caregiver => caregiver.User)
                    .ThenInclude(user => user.NotificationPreference)
            .Where(link =>
                link.PatientId == patient.Id &&
                link.Status == "APPROVED")
            .ToListAsync(cancellationToken);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var emergency = new EmergencyAlert
        {
            PatientId = patient.Id,
            Message = dto.Message.Trim(),
            Status = "ACTIVE",
            IdempotencyKey = idempotencyKey,
            CreatedAt = now
        };

        try
        {
            context.EmergencyAlerts.Add(emergency);
            await context.SaveChangesAsync(cancellationToken);

            foreach (var link in caregivers)
            {
                var caregiver = link.Caregiver;
                var preferences = caregiver.User.NotificationPreference;

                if (preferences is not { InAppNotifications: false } &&
                    preferences is not { EmergencyAlerts: false })
                {
                    context.Notifications.Add(new Notification
                    {
                        UserId = caregiver.UserId,
                        Title = "Emergency alert",
                        Message =
                            $"Emergency alert from patient {patient.User.Name}: {emergency.Message}",
                        Type = "EmergencyAlert",
                        IsRead = false,
                        CreatedAt = now,
                        PatientId = patient.Id,
                        DeduplicationKey =
                            $"emergency:{emergency.Id}:inapp:user:{caregiver.UserId}"
                    });
                }

            }

            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

        }
        catch (DbUpdateException exception) when
            (exception.InnerException is MySqlException { Number: 1062 })
        {
            await transaction.RollbackAsync(cancellationToken);
            context.ChangeTracker.Clear();
            duplicate = await context.EmergencyAlerts
                .AsNoTracking()
                .FirstOrDefaultAsync(alert =>
                    alert.PatientId == patient.Id &&
                    alert.IdempotencyKey == idempotencyKey,
                    cancellationToken);
            if (duplicate == null)
                throw;

            return Ok(new { emergencyId = duplicate.Id, duplicate = true });
        }
        var emailsAccepted = 0;
        var emailFailures = 0;
        foreach (var link in caregivers)
        {
            var recipient = link.Caregiver.User;
            if (string.IsNullOrWhiteSpace(recipient.Email) ||
                recipient.NotificationPreference is { EmailNotifications: false } or { EmergencyAlerts: false })
                continue;

            var stillApproved = await context.CaregiverPatients.AnyAsync(item =>
                item.Id == link.Id && item.PatientId == patient.Id &&
                item.Caregiver.UserId == recipient.Id && item.Status == "APPROVED",
                CancellationToken.None);
            if (!stillApproved)
                continue;

            try
            {
                await emailService.SendEmailAsync(recipient.Email, "MediCare emergency alert",
                    $"An emergency alert was recorded by {patient.User.Name}.\n\n" +
                    $"Emergency message: {emergency.Message}\n\n" +
                    "Sign in to MediCare to view it. Contact local emergency services when immediate help is needed.");
                emailsAccepted++;
            }
            catch (Exception exception)
            {
                emailFailures++;
                logger.LogWarning("Emergency {EmergencyId} email failed ({ErrorType}).",
                    emergency.Id, exception.GetType().Name);
            }
        }

        return Ok(new { emergencyId = emergency.Id, emergency.Status, emailsAccepted, emailFailures });

    }

    [HttpGet]
    public async Task<IActionResult> GetEmergencies(
        CancellationToken cancellationToken)
    {
        if (CurrentUserId <= 0)
            return Unauthorized();

        IQueryable<EmergencyAlert> query = context.EmergencyAlerts
            .AsNoTracking();

        if (CurrentRole == "PATIENT")
        {
            query = query.Where(alert => alert.Patient.UserId == CurrentUserId);
        }
        else if (CurrentRole == "CAREGIVER")
        {
            query = query.Where(alert => context.CaregiverPatients.Any(link =>
                link.Caregiver.UserId == CurrentUserId &&
                link.PatientId == alert.PatientId &&
                link.Status == "APPROVED"));
        }
        else if (CurrentRole != "ADMIN")
        {
            return Forbid();
        }

        return Ok(await query
            .OrderByDescending(alert => alert.CreatedAt)
            .Take(200)
            .Select(alert => new
            {
                alert.Id, alert.PatientId, PatientName = alert.Patient.User.Name,
                alert.Message, Status = alert.Status == "RESOLVED" ? "RESOLVED" : "ACTIVE",
                alert.CreatedAt, alert.ResolvedAt
            })
            .ToListAsync(cancellationToken));
    }

    [HttpPut("{id:int}/resolve")]
    public async Task<IActionResult> ResolveEmergency(
        int id,
        CancellationToken cancellationToken)
    {
        var emergency = await FindAuthorizedEmergencyAsync(id, cancellationToken);
        if (emergency == null)
            return NotFound(new { message = "Emergency alert not found." });

        if (emergency.Status == "RESOLVED")
        {
            return Ok(new
            {
                message = "Emergency was already resolved.",
                emergency.Id,
                emergency.Status,
                emergency.ResolvedAt
            });
        }

        emergency.Status = "RESOLVED";
        emergency.ResolvedAt = timeProvider.GetUtcNow().UtcDateTime;
        await context.SaveChangesAsync(cancellationToken);

        return Ok(new
        {
            message = "Emergency resolved.",
            emergency.Id,
            emergency.Status,
            emergency.ResolvedAt
        });
    }

    [HttpGet("contacts")]
    public async Task<IActionResult> GetEmergencyContacts(
        [FromQuery] int? patientId,
        CancellationToken cancellationToken)
    {
        var patient = await ResolveAuthorizedPatientAsync(
            patientId, cancellationToken);
        if (patient == null)
            return NotFound(new { message = "Patient profile not found or access denied." });

        var primary = patient.EmergencyContacts
            .Where(contact => contact.IsActive)
            .OrderByDescending(contact => contact.IsPrimary)
            .ThenBy(contact => contact.Priority)
            .FirstOrDefault();

        return Ok(new EmergencyContactsDto
        {
            EmergencyPhone = primary?.PhoneNumber ?? patient.EmergencyContact,
            ContactName = primary?.ContactName ?? string.Empty,
            Relationship = primary?.Relationship ?? string.Empty
        });
    }

    [HttpPut("contacts")]
    [Authorize(Roles = "PATIENT,ADMIN")]
    public async Task<IActionResult> UpdateEmergencyContacts(
        [FromBody] EmergencyContactsDto dto,
        [FromQuery] int? patientId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(dto.EmergencyPhone))
            return BadRequest(new { message = "Emergency phone number is required." });

        var patient = await ResolveAuthorizedPatientAsync(
            patientId, cancellationToken);
        if (patient == null)
            return NotFound(new { message = "Patient profile not found or access denied." });

        var phone = dto.EmergencyPhone.Trim();
        var primary = patient.EmergencyContacts
            .OrderByDescending(contact => contact.IsPrimary)
            .ThenBy(contact => contact.Priority)
            .FirstOrDefault();

        if (primary == null)
        {
            primary = new EmergencyContact
            {
                PatientId = patient.Id,
                ContactName = string.IsNullOrWhiteSpace(dto.ContactName)
                    ? "Emergency contact"
                    : dto.ContactName.Trim(),
                Relationship = string.IsNullOrWhiteSpace(dto.Relationship)
                    ? "Not specified"
                    : dto.Relationship.Trim(),
                PhoneNumber = phone,
                IsPrimary = true,
                IsActive = true,
                Priority = 1,
                CreatedAt = timeProvider.GetUtcNow().UtcDateTime
            };
            context.EmergencyContacts.Add(primary);
        }
        else
        {
            primary.PhoneNumber = phone;
            primary.IsPrimary = true;
            primary.IsActive = true;
            if (!string.IsNullOrWhiteSpace(dto.ContactName))
                primary.ContactName = dto.ContactName.Trim();
            if (!string.IsNullOrWhiteSpace(dto.Relationship))
                primary.Relationship = dto.Relationship.Trim();
        }

        patient.EmergencyContact = phone;
        await context.SaveChangesAsync(cancellationToken);
        return Ok(new
        {
            message = "Emergency contact updated.",
            emergencyPhone = phone
        });
    }

    private async Task<EmergencyAlert?> FindAuthorizedEmergencyAsync(
        int id,
        CancellationToken cancellationToken)
    {
        if (id <= 0 || CurrentUserId <= 0)
            return null;

        var emergency = await context.EmergencyAlerts
            .Include(alert => alert.Patient)
            .FirstOrDefaultAsync(alert => alert.Id == id, cancellationToken);
        if (emergency == null)
            return null;

        if (CurrentRole == "ADMIN" ||
            (CurrentRole == "PATIENT" &&
             emergency.Patient.UserId == CurrentUserId))
        {
            return emergency;
        }

        if (CurrentRole == "CAREGIVER" &&
            await context.CaregiverPatients.AnyAsync(link =>
                link.Caregiver.UserId == CurrentUserId &&
                link.PatientId == emergency.PatientId &&
                link.Status == "APPROVED",
                cancellationToken))
        {
            return emergency;
        }

        return null;
    }

    private async Task<Patient?> ResolveAuthorizedPatientAsync(
        int? requestedPatientId,
        CancellationToken cancellationToken)
    {
        if (CurrentUserId <= 0 ||
            (requestedPatientId.HasValue && requestedPatientId <= 0))
        {
            return null;
        }

        var query = context.Patients
            .Include(patient => patient.EmergencyContacts)
            .AsQueryable();

        if (CurrentRole == "PATIENT")
        {
            var patient = await query.FirstOrDefaultAsync(
                item => item.UserId == CurrentUserId,
                cancellationToken);
            return requestedPatientId.HasValue && patient?.Id != requestedPatientId
                ? null
                : patient;
        }

        if (!requestedPatientId.HasValue)
            return null;

        if (CurrentRole == "ADMIN")
        {
            return await query.FirstOrDefaultAsync(
                patient => patient.Id == requestedPatientId,
                cancellationToken);
        }

        if (CurrentRole == "CAREGIVER")
        {
            return await query.FirstOrDefaultAsync(patient =>
                patient.Id == requestedPatientId &&
                context.CaregiverPatients.Any(link =>
                    link.PatientId == patient.Id &&
                    link.Caregiver.UserId == CurrentUserId &&
                    link.Status == "APPROVED"),
                cancellationToken);
        }

        return null;
    }

}
