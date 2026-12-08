using System.Security.Claims;
using MediCare.Data;
using MediCare.DTOs;
using MediCare.Services.Interfaces;
using MediCare.Services;
using MediCare.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MediCare.Controllers;

[ApiController]
[Route("api/Caregiverpatient")]
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class CaregiverPatientController : ControllerBase
{
    private readonly ICaregiverPatientService _service;
    private readonly AppDbContext _context;
    private readonly IRealtimeEventPublisher _realtime;
    private readonly TimeProvider _timeProvider;

    public CaregiverPatientController(
        ICaregiverPatientService service,
        AppDbContext context,
        IRealtimeEventPublisher realtime,
        TimeProvider timeProvider)
    {
        _service = service;
        _context = context;
        _realtime = realtime;
        _timeProvider = timeProvider;
    }

    private int GetCurrentUserId()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        if (!int.TryParse(userId, out var id) || id <= 0)
        {
            return 0;
        }

        return id;
    }

    private string GetCurrentRole()
    {
        return User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;
    }

    // Caregivers may request access, but only the patient may approve it.
    [HttpPost("link")]
    [Authorize(Roles = "CAREGIVER,PATIENT")]
    public async Task<IActionResult> LinkPatient(CaregiverPatientDto dto)
    {
        var userId = GetCurrentUserId();
        if (userId <= 0) return Unauthorized();

        var role = GetCurrentRole();
        if (role == "CAREGIVER")
        {
            var caregiver = await _context.Caregivers
                .AsNoTracking().FirstOrDefaultAsync(c => c.UserId == userId);
            if (caregiver == null) return Forbid();
            if (dto.CaregiverId > 0 && dto.CaregiverId != caregiver.Id)
                return Forbid();
            dto.CaregiverId = caregiver.Id;

            if (dto.PatientId <= 0 && !string.IsNullOrWhiteSpace(dto.PatientEmail))
            {
                var email = dto.PatientEmail.Trim().ToLowerInvariant();
                dto.PatientId = await _context.Patients
                    .Where(p => p.User.Email.ToLower() == email && p.User.Role == "PATIENT")
                    .Select(p => p.Id).FirstOrDefaultAsync();
            }
        }
        else if (role == "PATIENT")
        {
            var patient = await _context.Patients
                .AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId);
            if (patient == null) return Forbid();
            if (dto.PatientId > 0 && dto.PatientId != patient.Id)
                return Forbid();
            dto.PatientId = patient.Id;

            if (dto.CaregiverId <= 0 && !string.IsNullOrWhiteSpace(dto.CaregiverEmail))
            {
                var email = dto.CaregiverEmail.Trim().ToLowerInvariant();
                dto.CaregiverId = await _context.Caregivers
                    .Where(c => c.User.Email.ToLower() == email && c.User.Role == "CAREGIVER")
                    .Select(c => c.Id).FirstOrDefaultAsync();
            }
        }
        else return Forbid();

        if (dto.PatientId <= 0 || dto.CaregiverId <= 0)
            return BadRequest(new { message = "Valid patient and caregiver details are required." });

        try
        {
            var request = await _service.LinkPatientAsync(dto);
            // Even a patient-created request remains pending until explicit approval.
            return Ok(new
            {
                request.Id,
                request.CaregiverId,
                request.PatientId,
                request.RelationType,
                request.Status,
                request.CreatedAt,
                message = "Linking request created. Patient approval is required."
            });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpGet("requests/received")]
    [Authorize(Roles = "PATIENT")]
    public async Task<IActionResult> GetReceivedRequests()
    {
        var userId = GetCurrentUserId();
        if (userId <= 0) return Unauthorized();
        var patientId = await _context.Patients
            .Where(p => p.UserId == userId).Select(p => p.Id).FirstOrDefaultAsync();
        if (patientId <= 0) return Forbid();

        var requests = await _service.GetPendingRequestsByPatientIdAsync(patientId);
        return Ok(requests.Select(r => new
        {
            r.Id,
            r.CaregiverId,
            r.PatientId,
            caregiverName = r.Caregiver?.User?.Name,
            caregiverEmail = r.Caregiver?.User?.Email,
            r.RelationType,
            r.Status,
            r.CreatedAt
        }));
    }

    [HttpGet("requests/sent")]
    [Authorize(Roles = "CAREGIVER")]
    public async Task<IActionResult> GetSentRequests()
    {
        var userId = GetCurrentUserId();
        if (userId <= 0) return Unauthorized();
        var caregiverId = await _context.Caregivers
            .Where(c => c.UserId == userId).Select(c => c.Id).FirstOrDefaultAsync();
        if (caregiverId <= 0) return Forbid();

        var requests = await _service.GetPendingRequestsByCaregiverIdAsync(caregiverId);
        return Ok(requests.Select(r => new
        {
            r.Id,
            r.CaregiverId,
            r.PatientId,
            r.RelationType,
            r.Status,
            r.CreatedAt
        }));
    }

    [HttpPost("requests/{requestId:int}/approve")]
    [Authorize(Roles = "PATIENT")]
    public async Task<IActionResult> ApproveRequest(
        int requestId, [FromBody] CaregiverApprovalDto dto)
    {
        if (dto == null) return BadRequest(new { message = "Permissions are required." });
        return await ProcessRequestAsync(requestId, true, dto);
    }

    [HttpPost("requests/{requestId:int}/reject")]
    [Authorize(Roles = "PATIENT")]
    public async Task<IActionResult> RejectRequest(int requestId)
    {
        return await ProcessRequestAsync(requestId, false, null);
    }

    private async Task<IActionResult> ProcessRequestAsync(
        int requestId, bool approve, CaregiverApprovalDto? approval)
    {
        if (requestId <= 0) return BadRequest(new { message = "Invalid request ID." });
        var userId = GetCurrentUserId();
        if (userId <= 0) return Unauthorized();
        if (GetCurrentRole() != "PATIENT") return Forbid();
        var patientId = await _context.Patients
            .Where(p => p.UserId == userId).Select(p => p.Id).FirstOrDefaultAsync();
        if (patientId <= 0) return Forbid();

        var caregiverUserId = await _context.CaregiverPatients
            .Where(link => link.Id == requestId && link.PatientId == patientId &&
                link.Status == "PENDING")
            .Select(link => link.Caregiver.UserId).FirstOrDefaultAsync();

        CaregiverPermission permissions = CaregiverPermission.None;
        if (approve)
        {
            try
            {
                permissions = CaregiverPermissionPolicy.Parse(approval?.Permissions);
                if (permissions == CaregiverPermission.None)
                    return BadRequest(new { message = "Select at least one caregiver permission." });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }

        var updated = approve
            ? await _service.ApproveRequestAsync(requestId, patientId,
                permissions, userId, HttpContext.TraceIdentifier)
            : await _service.RejectRequestAsync(requestId, patientId);

        if (!updated)
            return NotFound(new { message = "Pending request not found." });

        var eventType = approve ? "caregiver.approved" : "caregiver.rejected";
        await _realtime.PublishToPatientAsync(patientId, eventType,
            new { requestId, patientId, status = approve ? "APPROVED" : "REJECTED" });
        if (caregiverUserId > 0)
            await _realtime.PublishToUserAsync(caregiverUserId, eventType,
                new { requestId, patientId, status = approve ? "APPROVED" : "REJECTED" });

        return Ok(new
        {
            message = approve ? "Request approved." : "Request rejected.",
            status = approve ? "APPROVED" : "REJECTED",
            permissions = approve ? CaregiverPermissionPolicy.Names(permissions) : []
        });
    }

    [HttpGet("relationships/{id:int}/permissions")]
    [Authorize(Roles = "PATIENT,CAREGIVER")]
    public async Task<IActionResult> GetPermissions(int id)
    {
        var userId = GetCurrentUserId();
        if (userId <= 0 || id <= 0) return Unauthorized();
        var role = GetCurrentRole();
        var link = await _context.CaregiverPatients.AsNoTracking()
            .Where(item => item.Id == id && item.Status == "APPROVED" &&
                (role == "PATIENT" ? item.Patient.UserId == userId :
                    role == "CAREGIVER" && item.Caregiver.UserId == userId))
            .Select(item => new
            {
                item.Id, item.PatientId, item.CaregiverId,
                item.Permissions, item.PermissionVersion
            }).FirstOrDefaultAsync();
        if (link == null) return NotFound();
        return Ok(new
        {
            link.Id, link.PatientId, link.CaregiverId,
            permissions = CaregiverPermissionPolicy.Names(link.Permissions),
            version = link.PermissionVersion
        });
    }

    [HttpPut("relationships/{id:int}/permissions")]
    [Authorize(Roles = "PATIENT")]
    public async Task<IActionResult> UpdatePermissions(
        int id, CaregiverPermissionUpdateDto dto)
    {
        var userId = GetCurrentUserId();
        if (userId <= 0 || id <= 0) return Unauthorized();
        CaregiverPermission permissions;
        try { permissions = CaregiverPermissionPolicy.Parse(dto.Permissions); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
        if (permissions == CaregiverPermission.None)
            return BadRequest(new { message = "Select at least one caregiver permission." });

        await using var transaction = await _context.Database.BeginTransactionAsync();
        var current = await _context.CaregiverPatients.AsNoTracking()
            .Where(link => link.Id == id && link.Patient.UserId == userId &&
                link.Status == "APPROVED")
            .Select(link => new
            {
                link.Id, link.PatientId, link.CaregiverId, link.Caregiver.UserId,
                link.Permissions, link.PermissionVersion
            }).FirstOrDefaultAsync();
        if (current == null) return NotFound();
        if (current.PermissionVersion != dto.Version)
            return Conflict(new { message = "Permissions changed. Refresh and review before saving." });

        var changed = await _context.CaregiverPatients.Where(link =>
                link.Id == id && link.PatientId == current.PatientId &&
                link.Status == "APPROVED" && link.PermissionVersion == dto.Version)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(link => link.Permissions, permissions)
                .SetProperty(link => link.PermissionVersion, link => link.PermissionVersion + 1));
        if (changed != 1)
            return Conflict(new { message = "Permissions changed. Refresh and review before saving." });

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        _context.CaregiverPermissionAudits.Add(new CaregiverPermissionAudit
        {
            CaregiverPatientId = id,
            ActorUserId = userId,
            PatientId = current.PatientId,
            CaregiverId = current.CaregiverId,
            PreviousPermissions = (long)current.Permissions,
            UpdatedPermissions = (long)permissions,
            Action = "PermissionsUpdated",
            OccurredAtUtc = now,
            CorrelationId = HttpContext.TraceIdentifier
        });
        await _context.SaveChangesAsync();
        await transaction.CommitAsync();

        var data = new { relationshipId = id, current.PatientId,
            permissions = CaregiverPermissionPolicy.Names(permissions),
            version = dto.Version + 1 };
        await _realtime.PublishToUserAsync(current.UserId, "caregiver.permissions-changed", data);
        await _realtime.PublishToUserAsync(userId, "caregiver.permissions-changed", data);
        return Ok(data);
    }

    [HttpGet("relationships/{id:int}/permission-history")]
    [Authorize(Roles = "PATIENT")]
    public async Task<IActionResult> GetPermissionHistory(int id)
    {
        var userId = GetCurrentUserId();
        if (userId <= 0 || id <= 0) return Unauthorized();
        var owns = await _context.CaregiverPatients.AnyAsync(link =>
            link.Id == id && link.Patient.UserId == userId);
        if (!owns) return NotFound();
        var history = await _context.CaregiverPermissionAudits.AsNoTracking()
            .Where(item => item.CaregiverPatientId == id)
            .OrderByDescending(item => item.OccurredAtUtc)
            .Select(item => new
            {
                item.Id, item.ActorUserId, item.Action, item.OccurredAtUtc,
                previousPermissions = item.PreviousPermissions,
                updatedPermissions = item.UpdatedPermissions,
                item.CorrelationId
            }).ToListAsync();
        return Ok(history);
    }

    [HttpGet("caregiver/{caregiverId}")]
    [Authorize(Roles = "ADMIN,CAREGIVER")]
    public async Task<IActionResult> GetPatients(
        int caregiverId)
    {
        if (caregiverId <= 0)
        {
            return BadRequest("Invalid caregiverId.");
        }

        var role = GetCurrentRole();
        var currentUserId = GetCurrentUserId();
        if (currentUserId <= 0) return Unauthorized();

        var caregiver = await _context.Caregivers
            .FirstOrDefaultAsync(c => c.Id == caregiverId);

        if (caregiver == null)
        {
            return NotFound("Caregiver not found.");
        }

        // Caregiver can only see his own linked patients.
        if (role == "CAREGIVER" &&
            caregiver.UserId != currentUserId)
        {
            return Forbid();
        }

        var patients = await _service
            .GetPatientsAsync(caregiverId);

        return Ok(patients.Select(cp => new
        {
            cp.Id, cp.CaregiverId, cp.PatientId, cp.RelationType,
            cp.CaregivingNotes, cp.IsPrimary, cp.CreatedAt,
            cp.Status, cp.ApprovedAt, cp.RejectedAt,
            Patient = new
            {
                cp.Patient.Id, cp.Patient.UserId,
                cp.Patient.DateOfBirth, cp.Patient.EmergencyContact,
                cp.Patient.DoctorContact, cp.Patient.BloodGroup,
                cp.Patient.DoctorName, cp.Patient.HospitalOrClinicName,
                cp.Patient.MedicalConditions, cp.Patient.Allergies,
                cp.Patient.PastMedicalHistory, cp.Patient.MedicalNotes,
                User = new
                {
                    cp.Patient.User.Id, cp.Patient.User.Name,
                    cp.Patient.User.Email, cp.Patient.User.PhoneNumber,
                    cp.Patient.User.Gender, cp.Patient.User.Address,
                    cp.Patient.User.City, cp.Patient.User.ProfilePhotoUrl,
                    cp.Patient.User.Role, cp.Patient.User.CreatedAt
                }
            }
        }));
    }

    // =========================================================
    // GET CAREGIVERS OF PATIENT
    // ADMIN -> any patient
    // PATIENT -> only himself
    // CAREGIVER -> only patients linked to himself
    // =========================================================

    [HttpGet("patient/{patientId}")]
    [Authorize(Roles = "ADMIN,PATIENT,CAREGIVER")]
    public async Task<IActionResult> GetCaregivers(
        int patientId)
    {
        if (patientId <= 0)
        {
            return BadRequest("Invalid patientId.");
        }

        var role = GetCurrentRole();
        var currentUserId = GetCurrentUserId();
        if (currentUserId <= 0) return Unauthorized();

        var patient = await _context.Patients
            .FirstOrDefaultAsync(p => p.Id == patientId);

        if (patient == null)
        {
            return NotFound("Patient not found.");
        }

        // Patient can only see caregivers connected to himself.
        if (role == "PATIENT" &&
            patient.UserId != currentUserId)
        {
            return Forbid();
        }

        // Caregiver can only see caregivers of a patient
        // who is linked to that caregiver.
        if (role == "CAREGIVER")
        {
            var caregiver = await _context.Caregivers
                .FirstOrDefaultAsync(c => c.UserId == currentUserId);

            if (caregiver == null)
            {
                return Forbid();
            }

            var isLinked = await _service.IsApprovedAsync(caregiver.Id, patientId);

            if (!isLinked)
            {
                return Forbid();
            }
        }

        var caregivers = await _service
            .GetCaregiversAsync(patientId);

        return Ok(caregivers.Select(cp => new
        {
            cp.Id, cp.CaregiverId, cp.PatientId, cp.RelationType,
            cp.CaregivingNotes, cp.IsPrimary, cp.CreatedAt,
            cp.Status, cp.ApprovedAt, cp.RejectedAt,
            Caregiver = new
            {
                cp.Caregiver.Id, cp.Caregiver.UserId,
                cp.Caregiver.Relationship, cp.Caregiver.PreferredContactMethod,
                User = new
                {
                    cp.Caregiver.User.Id, cp.Caregiver.User.Name,
                    cp.Caregiver.User.Email, cp.Caregiver.User.PhoneNumber,
                    cp.Caregiver.User.Gender, cp.Caregiver.User.Address,
                    cp.Caregiver.User.City, cp.Caregiver.User.ProfilePhotoUrl,
                    cp.Caregiver.User.Role, cp.Caregiver.User.CreatedAt
                }
            }
        }));
    }

    // =========================================================
    // GET MY CAREGIVERS (READ-ONLY FOR PATIENT)
    // Uses logged-in patient identity from validated JWT claim.
    // Does not trust client-supplied patientId.
    // Returns only safe, read-only profile fields for linked caregivers.
    // =========================================================
    [HttpGet("my-caregivers")]
    [Authorize(Roles = "PATIENT,ADMIN")]
    public async Task<IActionResult> GetMyCaregivers()
    {
        var currentUserId = GetCurrentUserId();

        if (currentUserId <= 0)
        {
            return Unauthorized();
        }

        var patient = await _context.Patients
            .FirstOrDefaultAsync(p => p.UserId == currentUserId);

        if (patient == null)
        {
            return NotFound(new { message = "Patient profile record not found." });
        }

        var links = await _context.CaregiverPatients
            .Include(cp => cp.Caregiver)
                .ThenInclude(c => c.User)
            .Where(cp => cp.PatientId == patient.Id && cp.Status == "APPROVED")
            .OrderByDescending(cp => cp.IsPrimary)
            .ThenByDescending(cp => cp.CreatedAt)
            .ToListAsync();

        var dtos = links.Where(cp => cp.Caregiver?.User != null).Select(cp => new PatientLinkedCaregiverDto
        {
            CaregiverPatientId = cp.Id,
            CaregiverId = cp.CaregiverId,
            UserId = cp.Caregiver.UserId,
            FullName = cp.Caregiver.User.Name,
            Email = cp.Caregiver.User.Email,
            PhoneNumber = cp.Caregiver.User.PhoneNumber ?? string.Empty,
            Gender = cp.Caregiver.User.Gender,
            Address = cp.Caregiver.User.Address,
            City = cp.Caregiver.User.City,
            ProfilePhotoUrl = cp.Caregiver.User.ProfilePhotoUrl,
            Relationship = cp.Caregiver.Relationship ?? string.Empty,
            RelationType = string.IsNullOrWhiteSpace(cp.RelationType) ? (cp.Caregiver.Relationship ?? "Family Caregiver") : cp.RelationType,
            PreferredContactMethod = cp.Caregiver.PreferredContactMethod ?? "Phone / Email",
            CaregivingNotes = cp.CaregivingNotes,
            IsPrimary = cp.IsPrimary,
            LinkedSince = cp.CreatedAt,
            Permissions = CaregiverPermissionPolicy.Names(cp.Permissions).ToList(),
            PermissionVersion = cp.PermissionVersion
        }).ToList();

        return Ok(dtos);
    }

    [HttpDelete("unlink")]
    [Authorize(Roles = "ADMIN,CAREGIVER,PATIENT")]
    public async Task<IActionResult> UnlinkPatient(
        int caregiverId,
        int patientId)
    {
        if (caregiverId <= 0 || patientId <= 0)
        {
            return BadRequest("Valid caregiverId and patientId are required.");
        }

        var role = GetCurrentRole();
        var currentUserId = GetCurrentUserId();

        if (currentUserId <= 0)
        {
            return Unauthorized();
        }

        var caregiver = await _context.Caregivers
            .FirstOrDefaultAsync(c => c.Id == caregiverId);

        if (caregiver == null)
        {
            return NotFound("Caregiver not found.");
        }

        var patient = await _context.Patients
            .FirstOrDefaultAsync(p => p.Id == patientId);

        if (patient == null)
        {
            return NotFound("Patient not found.");
        }

        // Caregiver can only unlink their own relationship.
        if (role == "CAREGIVER" &&
            caregiver.UserId != currentUserId)
        {
            return Forbid();
        }

        // Patient can only unlink their own relationship.
        if (role == "PATIENT" &&
            patient.UserId != currentUserId)
        {
            return Forbid();
        }

        // Delete only the selected relationship and close its pending notification.
        // Caregivers cannot erase rejected requests.
        await using var transaction = await _context.Database.BeginTransactionAsync();

        var query = _context.CaregiverPatients.Where(cp =>
            cp.CaregiverId == caregiverId && cp.PatientId == patientId);

        if (role == "CAREGIVER")
        {
            query = query.Where(cp =>
                cp.Status == "PENDING" || cp.Status == "APPROVED");
        }

        var requestId = await query.Select(cp => cp.Id).FirstOrDefaultAsync();
        if (requestId <= 0)
            return NotFound(new { message = "Cancellable relationship not found." });

        // Repeat the status predicate in the DELETE itself to prevent races.
        var deleted = await query.Where(cp => cp.Id == requestId).ExecuteDeleteAsync();
        if (deleted == 0)
            return NotFound(new { message = "Cancellable relationship not found." });

        await _context.Notifications
            .Where(n => n.UserId == patient.UserId &&
                n.CaregiverPatientId == requestId &&
                n.Type == "CaregiverLinkRequest" && !n.IsRead)
            .ExecuteUpdateAsync(setters => setters.SetProperty(n => n.IsRead, true));

        await transaction.CommitAsync();
        await _realtime.PublishToUserAsync(caregiver.UserId, "caregiver.revoked",
            new { requestId, patientId });
        await _realtime.PublishToUserAsync(patient.UserId, "caregiver.revoked",
            new { requestId, patientId });
        return Ok("Patient unlinked successfully.");
    }
}
