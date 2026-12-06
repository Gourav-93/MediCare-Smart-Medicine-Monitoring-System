using System.Security.Claims;
using MediCare.Data;
using MediCare.DTOs;
using MediCare.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MediCare.Controllers;

[ApiController]
[Route("api/medicinelog")]
[Authorize(Roles = "ADMIN,PATIENT,CAREGIVER")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class MedicineLogController : ControllerBase
{
    private readonly IMedicineLogService _service;
    private readonly AppDbContext _context;

    public MedicineLogController(
        IMedicineLogService service,
        AppDbContext context)
    {
        _service = service;
        _context = context;
    }

    private int GetCurrentUserId()
    {
        var claim = User.FindFirstValue(
            ClaimTypes.NameIdentifier);

        return int.TryParse(claim, out var id) && id > 0
            ? id
            : 0;
    }

    private string GetCurrentRole()
    {
        return User.FindFirstValue(ClaimTypes.Role) ?? "";
    }

    private async Task<bool> CanAccessPatientAsync(
        int patientId)
    {
        var userId = GetCurrentUserId();
        var role = GetCurrentRole();

        if (userId <= 0 || patientId <= 0)
            return false;

        // Admin can access existing patients
        if (role == "ADMIN")
        {
            return await _context.Patients
                .AnyAsync(p => p.Id == patientId);
        }

        // Patient can access only own records
        if (role == "PATIENT")
        {
            return await _context.Patients
                .AnyAsync(p =>
                    p.Id == patientId &&
                    p.UserId == userId);
        }

        // Caregiver must have patient approval
        if (role == "CAREGIVER")
        {
            var caregiver = await _context.Caregivers
                .AsNoTracking()
                .FirstOrDefaultAsync(c =>
                    c.UserId == userId);

            if (caregiver == null)
                return false;

            return await _context.CaregiverPatients
                .AnyAsync(cp =>
                    cp.CaregiverId == caregiver.Id &&
                    cp.PatientId == patientId &&
                    cp.Status == "APPROVED");
        }

        return false;
    }

    // GET: api/medicinelog (read-only)
    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        var role = GetCurrentRole();
        var userId = GetCurrentUserId();

        if (userId <= 0)
            return Unauthorized();

        if (role == "ADMIN")
        {
            var allLogs = await _context.MedicineLogs
                .AsNoTracking()
                .Include(l => l.Medicine)
                .Include(l => l.Patient)
                    .ThenInclude(p => p.User)
                .ToListAsync();

            return Ok(allLogs);
        }

        if (role == "PATIENT")
        {
            var patient = await _context.Patients
                .AsNoTracking()
                .FirstOrDefaultAsync(p =>
                    p.UserId == userId);

            if (patient == null)
                return NotFound(
                    "Patient profile not found.");

            var logs = await _context.MedicineLogs
                .AsNoTracking()
                .Include(l => l.Medicine)
                .Where(l => l.PatientId == patient.Id)
                .ToListAsync();

            return Ok(logs);
        }

        if (role == "CAREGIVER")
        {
            var caregiver = await _context.Caregivers
                .AsNoTracking()
                .FirstOrDefaultAsync(c =>
                    c.UserId == userId);

            if (caregiver == null)
                return NotFound(
                    "Caregiver profile not found.");

            var logs = await _context.MedicineLogs
                .AsNoTracking()
                .Include(l => l.Medicine)
                .Include(l => l.Patient)
                    .ThenInclude(p => p.User)
                .Where(l =>
                    _context.CaregiverPatients.Any(cp =>
                        cp.CaregiverId == caregiver.Id &&
                        cp.PatientId == l.PatientId &&
                        cp.Status == "APPROVED"))
                .OrderByDescending(l => l.ScheduledTime)
                .ToListAsync();

            return Ok(logs);
        }

        return Forbid();
    }

    // GET: api/medicinelog/{id}
    [HttpGet("{id}")]
    public async Task<IActionResult> GetById(int id)
    {
        if (GetCurrentUserId() <= 0)
            return Unauthorized();

        if (id <= 0)
            return BadRequest("Invalid medicine log ID.");

        var log = await _context.MedicineLogs
            .AsNoTracking()
            .Include(l => l.Medicine)
            .Include(l => l.Patient)
                .ThenInclude(p => p.User)
            .FirstOrDefaultAsync(l => l.Id == id);

        if (log == null)
            return NotFound("Medicine log not found.");

        if (!await CanAccessPatientAsync(log.PatientId))
            return Forbid();

        return Ok(log);
    }

    // POST: api/medicinelog
    [HttpPost]
    public async Task<IActionResult> Add(
        MedicineLogDto dto)
    {
        if (GetCurrentUserId() <= 0)
            return Unauthorized();

        if (dto == null)
            return BadRequest("Medicine log details are required.");

        if (dto.MedicineId <= 0 || dto.PatientId <= 0)
        {
            return BadRequest(
                "Valid medicine and patient IDs are required.");
        }

        if (!await CanAccessPatientAsync(dto.PatientId))
            return Forbid();

        var medicine = await _context.Medicines
            .AsNoTracking()
            .FirstOrDefaultAsync(m =>
                m.Id == dto.MedicineId);

        if (medicine == null || medicine.IsDeleted)
            return NotFound(
                "Medicine not found or has been deleted.");

        // Medicine must belong to the specified patient
        if (medicine.PatientId != dto.PatientId)
        {
            return BadRequest(
                "Medicine does not belong to the specified patient.");
        }

        // New scheduled logs require a valid schedule
        if (!dto.ScheduleId.HasValue ||
            dto.ScheduleId.Value <= 0)
        {
            return BadRequest(
                "A valid ScheduleId is required.");
        }

        // Validate schedule, medicine and patient relationship.
        // Do not exclude retired schedules here: the service checks
        // whether the original occurrence predates retirement.
        var scheduleExists = await _context.MedicineSchedules
            .AnyAsync(s =>
                s.Id == dto.ScheduleId.Value &&
                s.MedicineId == dto.MedicineId &&
                s.Medicine.PatientId == dto.PatientId &&
                !s.Medicine.IsDeleted);

        if (!scheduleExists)
        {
            return BadRequest(
                "Schedule does not belong to the specified medicine and patient.");
        }

        // Validate medicine prescription date range
        if (dto.ScheduledTime.Date < medicine.StartDate.Date ||
            dto.ScheduledTime.Date > medicine.EndDate.Date)
        {
            return BadRequest(
                "Scheduled time is outside the medicine date range.");
        }

        if (dto.ScheduledTime == DateTime.MinValue)
            return BadRequest("A valid scheduled time is required.");

        // Normalize and validate creation status
        var status = dto.Status?.Trim().ToUpperInvariant();

        if (status == "CANCELLED")
            return BadRequest(new
            {
                message = "Cancellation is server-controlled and cannot be requested directly."
            });

        if (status != "PENDING" &&
            status != "TAKEN" &&
            status != "MISSED")
        {
            return BadRequest(
                "Invalid status. Allowed values are Pending, Taken and Missed. Use the snooze endpoint for Snoozed.");
        }

        try
        {
            // Service validates the effective schedule period under a medicine lock,
            // then handles occurrence identity and stock transactions.
            var log = await _service.AddAsync(dto);

            return Ok(log);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new
            {
                message = "Medicine log or schedule changed. Refresh and try again."
            });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new
            {
                message = ex.Message
            });
        }
    }

    // PUT: api/medicinelog/{id}/taken
    [HttpPut("{id}/taken")]
    [Authorize(Roles = "PATIENT,CAREGIVER,ADMIN")]
    public async Task<IActionResult> MarkAsTaken(int id)
    {
        if (GetCurrentUserId() <= 0)
            return Unauthorized();

        if (id <= 0)
            return BadRequest("Invalid medicine log ID.");

        var log = await _context.MedicineLogs
            .AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == id);

        if (log == null)
            return NotFound("Medicine log not found.");

        if (!await CanAccessPatientAsync(log.PatientId))
            return Forbid();

        if (log.Status == "Cancelled")
            return Conflict(new
            {
                message = "This medicine occurrence has been cancelled.",
                status = "Cancelled"
            });

        try
        {
            // Service validates the original occurrence against its effective period
            // and commits stock deduction and status update atomically.
            var result = await _service.MarkAsTakenAsync(id);

            if (result == null)
                return NotFound("Medicine log not found.");

            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new
            {
                message = "Medicine log or schedule changed. Refresh and try again."
            });
        }
        catch (InvalidOperationException ex)
        {
            // Cancellation may have occurred after the initial controller read.
            if (await _context.MedicineLogs.AsNoTracking().AnyAsync(l =>
                l.Id == id && l.PatientId == log.PatientId &&
                l.Status == "Cancelled"))
            {
                return Conflict(new
                {
                    message = "This medicine occurrence has been cancelled.",
                    status = "Cancelled"
                });
            }

            return BadRequest(new
            {
                message = ex.Message
            });
        }
    }

    // GET: api/medicinelog/patient/{patientId}/history (read-only)
    [HttpGet("patient/{patientId}/history")]
    public async Task<IActionResult> GetCompleteHistory(
        int patientId,
        [FromQuery] MedicineLogFilterDto filter)
    {
        if (GetCurrentUserId() <= 0)
            return Unauthorized();

        if (patientId <= 0)
            return BadRequest("Valid PatientId is required.");

        if (!await CanAccessPatientAsync(patientId))
            return Forbid();

        if (filter == null)
            return BadRequest("History filter is required.");

        // Normalize supported history filters without hiding cancelled records.
        var requestedStatus = filter.Status?.Trim();
        var normalizedStatus = requestedStatus?.ToUpperInvariant() switch
        {
            null or "" or "ALL" => "All",
            "PENDING" => "Pending",
            "TAKEN" => "Taken",
            "MISSED" => "Missed",
            "SNOOZED" => "Snoozed",
            "CANCELLED" => "Cancelled",
            _ => null
        };

        if (normalizedStatus == null)
            return BadRequest("Invalid history status filter.");

        filter.Status = normalizedStatus;

        // Validate pagination
        if (filter.Page < 1)
        {
            return BadRequest(
                "Page must be greater than or equal to 1.");
        }

        if (filter.PageSize < 1 || filter.PageSize > 100)
        {
            return BadRequest(
                "PageSize must be between 1 and 100.");
        }

        // Prevent integer overflow in pagination
        if ((long)(filter.Page - 1) *
            filter.PageSize > int.MaxValue)
        {
            return BadRequest("Requested page is too large.");
        }

        // Validate history date range
        if (filter.FromDate.HasValue &&
            filter.ToDate.HasValue &&
            filter.FromDate.Value.Date >
            filter.ToDate.Value.Date)
        {
            return BadRequest(
                "FromDate cannot be greater than ToDate.");
        }

        try
        {
            var history = await _service
                .GetPatientHistoryAsync(patientId, filter);

            return Ok(history);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // PUT: api/medicinelog/{id}/snooze
    [HttpPut("{id}/snooze")]
    [Authorize(Roles = "PATIENT,CAREGIVER,ADMIN")]
    public async Task<IActionResult> SnoozeMedicine(
        int id,
        [FromQuery] int minutes = 15)
    {
        if (GetCurrentUserId() <= 0)
            return Unauthorized();

        if (id <= 0)
            return BadRequest("Invalid medicine log ID.");

        // Validate snooze duration
        if (minutes < 1 || minutes > 15)
        {
            return BadRequest(new
            {
                message =
                    "Snooze duration must be between 1 and 15 minutes."
            });
        }

        var log = await _context.MedicineLogs
            .AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == id);

        if (log == null)
            return NotFound(
                "Medicine log record not found.");

        if (!await CanAccessPatientAsync(log.PatientId))
            return Forbid();

        if (log.Status == "Cancelled")
            return Conflict(new
            {
                message = "This medicine occurrence has been cancelled.",
                status = "Cancelled"
            });

        try
        {
            // Service validates the original occurrence and handles
            // atomic snooze count, status and effective time changes.
            var result = await _service.SnoozeAsync(
                id, minutes);

            if (result == null)
                return NotFound("Medicine log not found.");

            return Ok(new
            {
                message =
                    $"Medicine snoozed by {minutes} minutes.",
                logId = result.Id,
                newScheduledTime = result.ScheduledTime,
                snoozeCount = result.SnoozeCount
            });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new
            {
                message = "Medicine log or schedule changed. Refresh and try again."
            });
        }
        catch (InvalidOperationException ex)
        {
            // Cancellation may have occurred after the initial controller read.
            if (await _context.MedicineLogs.AsNoTracking().AnyAsync(l =>
                l.Id == id && l.PatientId == log.PatientId &&
                l.Status == "Cancelled"))
            {
                return Conflict(new
                {
                    message = "This medicine occurrence has been cancelled.",
                    status = "Cancelled"
                });
            }

            return BadRequest(new
            {
                message = ex.Message
            });
        }
    }
}
