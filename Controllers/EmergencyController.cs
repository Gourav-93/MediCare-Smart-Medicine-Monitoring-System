using System.Security.Claims;
using MediCare.Data;
using MediCare.DTOs;
using MediCare.Models;
using MediCare.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;

namespace MediCare.Controllers;

[ApiController]
[Route("api/emergency")]
[Authorize(Roles = "PATIENT,CAREGIVER,ADMIN")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class EmergencyController(
    AppDbContext context,
    TimeProvider timeProvider,
    IRealtimeEventPublisher realtime) : ControllerBase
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

        var duplicate = await context.EmergencyAlerts
            .AsNoTracking()
            .FirstOrDefaultAsync(alert =>
                alert.PatientId == patient.Id &&
                alert.IdempotencyKey == idempotencyKey,
                cancellationToken);

        if (duplicate != null)
            return EmergencyQueuedResponse(duplicate, idempotencyKey, true);

        var caregivers = await context.CaregiverPatients
            .AsNoTracking()
            .Include(link => link.Caregiver)
                .ThenInclude(caregiver => caregiver.User)
                    .ThenInclude(user => user.NotificationPreference)
            .Where(link =>
                link.PatientId == patient.Id &&
                link.Status == "APPROVED" &&
                (link.Permissions & CaregiverPermission.ReceiveEmergencyAlerts) ==
                    CaregiverPermission.ReceiveEmergencyAlerts)
            .ToListAsync(cancellationToken);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var emergency = new EmergencyAlert
        {
            PatientId = patient.Id,
            Message = dto.Message.Trim(),
            Status = "ACTIVE",
            DeliveryStatus = "Queued",
            IdempotencyKey = idempotencyKey,
            CreatedAt = now
        };

        await using var transaction = await context.Database
            .BeginTransactionAsync(cancellationToken);

        try
        {
            context.EmergencyAlerts.Add(emergency);
            await context.SaveChangesAsync(cancellationToken);

            var queuedEmails = 0;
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

                if (!string.IsNullOrWhiteSpace(caregiver.User.Email) &&
                    preferences is not { EmailNotifications: false } &&
                    preferences is not { EmergencyAlerts: false })
                {
                    context.OutboxMessages.Add(new OutboxMessage
                    {
                        EventType = "EmergencyCaregiverEmail",
                        AggregateId = emergency.Id,
                        RecipientUserId = caregiver.UserId,
                        DeduplicationKey =
                            $"emergency:{emergency.Id}:email:user:{caregiver.UserId}",
                        Status = "Pending",
                        OccurredAtUtc = now,
                        AvailableAtUtc = now
                    });
                    queuedEmails++;
                }
            }

            emergency.DeliveryStatus = queuedEmails > 0
                ? "Queued"
                : "NotConfigured";
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            await realtime.PublishToPatientAsync(patient.Id, "emergency.created",
                new { emergency.Id, emergency.Status, emergency.DeliveryStatus,
                    emergency.CreatedAt }, cancellationToken);

            return EmergencyQueuedResponse(
                emergency, idempotencyKey, false, caregivers.Count, queuedEmails);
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

            return EmergencyQueuedResponse(duplicate, idempotencyKey, true);
        }
    }

    [HttpGet]
    public async Task<IActionResult> GetEmergencies(
        CancellationToken cancellationToken)
    {
        if (CurrentUserId <= 0)
            return Unauthorized();

        IQueryable<EmergencyAlert> query = context.EmergencyAlerts
            .AsNoTracking()
            .Include(alert => alert.Patient)
                .ThenInclude(patient => patient.User);

        if (CurrentRole == "PATIENT")
        {
            query = query.Where(alert => alert.Patient.UserId == CurrentUserId);
        }
        else if (CurrentRole == "CAREGIVER")
        {
            query = query.Where(alert => context.CaregiverPatients.Any(link =>
                link.Caregiver.UserId == CurrentUserId &&
                link.PatientId == alert.PatientId &&
                link.Status == "APPROVED" &&
                (link.Permissions & CaregiverPermission.ViewEmergencyHistory) ==
                    CaregiverPermission.ViewEmergencyHistory));
        }
        else if (CurrentRole != "ADMIN")
        {
            return Forbid();
        }

        return Ok(await query
            .OrderByDescending(alert => alert.CreatedAt)
            .Take(200)
            .ToListAsync(cancellationToken));
    }

    [HttpPut("{id:int}/acknowledge")]
    [Authorize(Roles = "CAREGIVER,ADMIN")]
    public async Task<IActionResult> AcknowledgeEmergency(
        int id,
        CancellationToken cancellationToken)
    {
        var emergency = await FindAuthorizedEmergencyAsync(id, cancellationToken);
        if (emergency == null)
            return NotFound(new { message = "Emergency alert not found." });

        if (emergency.Status == "RESOLVED")
            return Conflict(new { message = "A resolved emergency cannot be acknowledged." });

        if (emergency.AcknowledgedAt.HasValue)
        {
            return Ok(new
            {
                message = "Emergency was already acknowledged.",
                emergency.Id,
                emergency.Status,
                emergency.AcknowledgedAt
            });
        }

        emergency.AcknowledgedAt = timeProvider.GetUtcNow().UtcDateTime;
        emergency.AcknowledgedByUserId = CurrentUserId;
        emergency.Status = "ACKNOWLEDGED";
        await context.SaveChangesAsync(cancellationToken);
        await realtime.PublishToPatientAsync(emergency.PatientId, "emergency.acknowledged",
            new { emergency.Id, emergency.Status, emergency.AcknowledgedAt,
                emergency.AcknowledgedByUserId }, cancellationToken);

        return Ok(new
        {
            message = "Emergency acknowledged.",
            emergency.Id,
            emergency.Status,
            emergency.AcknowledgedAt
        });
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
        await realtime.PublishToPatientAsync(emergency.PatientId, "emergency.resolved",
            new { emergency.Id, emergency.Status, emergency.ResolvedAt }, cancellationToken);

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
                link.Status == "APPROVED" &&
                (link.Permissions & CaregiverPermission.AcknowledgeEmergencies) ==
                    CaregiverPermission.AcknowledgeEmergencies,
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
                    link.Status == "APPROVED" &&
                    (link.Permissions & CaregiverPermission.ViewPatientProfile) ==
                        CaregiverPermission.ViewPatientProfile),
                cancellationToken);
        }

        return null;
    }

    private IActionResult EmergencyQueuedResponse(
        EmergencyAlert emergency,
        string idempotencyKey,
        bool duplicate,
        int approvedCaregivers = 0,
        int emailsQueued = 0)
    {
        return Ok(new
        {
            message = duplicate
                ? "Emergency alert was already queued."
                : "Emergency alert saved and notifications queued.",
            emergencyId = emergency.Id,
            emergency.Status,
            emergency.DeliveryStatus,
            approvedCaregivers,
            emailsQueued,
            idempotencyKey,
            warning = "MediCare does not replace professional emergency services. Contact local emergency services when immediate help is required."
        });
    }
}
