using System.Security.Claims;
using MediCare.Data;
using MediCare.DTOs;
using MediCare.Models;
using MediCare.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MediCare.Controllers;

[ApiController]
[Route("api/medicineschedule")]
[Authorize(Roles = "ADMIN,PATIENT,CAREGIVER")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class MedicineScheduleController : ControllerBase
{
    private readonly IMedicineScheduleService _service;
    private readonly IMedicineLogService _medicineLogService;
    private readonly AppDbContext _context;
    private readonly ITimeZoneConversionService _timeZones;
    private readonly ICaregiverAuthorizationService _authorization;

    public MedicineScheduleController(
        IMedicineScheduleService service,
        IMedicineLogService medicineLogService,
        AppDbContext context,
        ITimeZoneConversionService timeZones,
        ICaregiverAuthorizationService authorization)
    {
        _service = service;
        _medicineLogService = medicineLogService;
        _context = context;
        _timeZones = timeZones;
        _authorization = authorization;
    }

    private int GetCurrentUserId()
    {
        var claim = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return int.TryParse(claim, out var id) && id > 0 ? id : 0;
    }

    private string GetCurrentRole()
    {
        return User.FindFirstValue(ClaimTypes.Role) ?? "";
    }

    private async Task<bool> CanAccessPatientAsync(int patientId)
    {
        var userId = GetCurrentUserId();
        var role = GetCurrentRole();

        if (userId <= 0 || patientId <= 0)
            return false;

        // ADMIN can access all patients
        if (role == "ADMIN")
        {
            return await _context.Patients
                .AnyAsync(p => p.Id == patientId);
        }

        // PATIENT can access only own data
        if (role == "PATIENT")
        {
            return await _context.Patients
                .AnyAsync(p =>
                    p.Id == patientId &&
                    p.UserId == userId);
        }

        // CAREGIVER can access only approved patients
        if (role == "CAREGIVER")
            return await _authorization.CanAccessPatientAsync(
                userId, role, patientId);

        return false;
    }

    private static bool IsValidScheduleTime(TimeSpan time) =>
        time >= TimeSpan.Zero && time < TimeSpan.FromDays(1);

    // Lifecycle timestamps are UTC; scheduled occurrences still use
    // the server's local scheduling timezone until B17 is completed.
    private bool IsEffectiveOccurrence(
        MedicineSchedule schedule, DateTime occurrence)
    {
        if (!IsValidScheduleTime(schedule.Time) ||
            schedule.Medicine.IsDeleted ||
            occurrence.TimeOfDay != schedule.Time ||
            !MediCare.Services.ScheduleRecurrencePolicy.OccursOn(schedule, occurrence.Date) ||
            occurrence.Date < schedule.Medicine.StartDate.Date ||
            occurrence.Date > schedule.Medicine.EndDate.Date ||
            !schedule.EffectiveFrom.HasValue)
            return false;

        var utc = _timeZones.ConvertLocalToUtc(
            occurrence,
            schedule.Medicine.Patient?.TimeZoneId);
        return utc >= schedule.EffectiveFrom.Value &&
            (!schedule.EffectiveUntil.HasValue ||
             utc < schedule.EffectiveUntil.Value) &&
            (!schedule.IsRetired || schedule.EffectiveUntil.HasValue);
    }

    // Do not create or guess occurrences outside verified lifecycle bounds.
    // New log creation is centralized in the medicine log service.
    private async Task<MedicineLog?> GetOrCreateOccurrenceAsync(
        MedicineSchedule schedule, DateTime occurrence, DateTime now)
    {
        var medicine = schedule.Medicine;
        if (!IsEffectiveOccurrence(schedule, occurrence))
            return null;

        var exact = await _context.MedicineLogs.AsNoTracking()
            .Where(l => l.ScheduleId == schedule.Id &&
                l.OriginalScheduledTime == occurrence)
            .OrderBy(l => l.Id)
            .Take(2).ToListAsync();

        if (exact.Count > 1 || exact.Any(l =>
            l.MedicineId != medicine.Id || l.PatientId != medicine.PatientId))
            return null;

        var hasLegacy = await _context.MedicineLogs.AsNoTracking().AnyAsync(l =>
            (!l.ScheduleId.HasValue || !l.OriginalScheduledTime.HasValue) &&
            (l.ScheduleId == schedule.Id || (!l.ScheduleId.HasValue &&
                l.MedicineId == medicine.Id && l.PatientId == medicine.PatientId)) &&
            (l.OriginalScheduledTime ?? l.ScheduledTime) == occurrence);

        if (hasLegacy) return null;
        if (exact.Count == 1) return exact[0];

        return await _medicineLogService.AddAsync(new MedicineLog
        {
            MedicineId = medicine.Id,
            PatientId = medicine.PatientId,
            ScheduleId = schedule.Id,
            ScheduledTime = occurrence,
            OriginalScheduledTime = occurrence,
            Status = now >= occurrence.AddMinutes(15) ? "Missed" : "Pending"
        });
    }

    // GET: api/medicineschedule/today
    [HttpGet("today")]
    public async Task<IActionResult> GetTodaySchedules([FromQuery] int? patientId = null)
    {
        var role = GetCurrentRole();
        var userId = GetCurrentUserId();

        if (userId <= 0)
            return Unauthorized();

        if (patientId.HasValue && patientId.Value <= 0)
            return BadRequest("A valid patient ID is required.");

        int targetPatientId = 0;

        if (role == "PATIENT")
        {
            var patient = await _context.Patients.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId);
            if (patient == null) return NotFound("Patient profile not found.");
            if (patientId.HasValue && patientId.Value != patient.Id)
                return Forbid();
            targetPatientId = patient.Id;
        }
        else if (role == "CAREGIVER")
        {
            var caregiver = await _context.Caregivers.FirstOrDefaultAsync(c => c.UserId == userId);
            if (caregiver == null) return NotFound("Caregiver profile not found.");

            if (patientId.HasValue && patientId.Value > 0)
            {
                var isLinked = await _context.CaregiverPatients
                    .AnyAsync(cp => cp.CaregiverId == caregiver.Id && cp.PatientId == patientId.Value &&
                        cp.Status == "APPROVED");
                if (!isLinked) return Forbid();
                targetPatientId = patientId.Value;
            }
            else
            {
                return BadRequest(new
                {
                    message = "PatientId is required when a caregiver views a schedule."
                });
            }
        }
        else if (role == "ADMIN")
        {
            if (patientId.HasValue && patientId.Value > 0)
            {
                targetPatientId = patientId.Value;
            }
            else
            {
                return BadRequest(new
                {
                    message = "PatientId is required when an administrator views a schedule."
                });
            }
        }

        else
        {
            return Forbid();
        }

        if (targetPatientId <= 0)
        {
            return Ok(new List<object>());
        }

        if (!await CanAccessPatientAsync(targetPatientId))
            return Forbid();

        // Read-only GET: the worker owns persistent overdue transitions.
        var timeZoneId = await _context.Patients.AsNoTracking()
            .Where(patient => patient.Id == targetPatientId)
            .Select(patient => patient.TimeZoneId)
            .FirstOrDefaultAsync();
        var now = _timeZones.GetLocalNow(timeZoneId).DateTime;
        var today = now.Date;

        // Fetch patient medicines and schedules (excluding soft-deleted)
        var schedules = await _context.MedicineSchedules.AsNoTracking()
            .Include(s => s.Medicine)
                .ThenInclude(m => m.Patient)
            .Where(s => !s.Medicine.IsDeleted &&
                        s.Medicine.PatientId == targetPatientId &&
                        s.Medicine.StartDate.Date <= today &&
                        s.Medicine.EndDate.Date >= today)
            .OrderBy(s => s.Time)
            .ToListAsync();

        // Fetch today's logs for this patient
        var todayLogs = await _context.MedicineLogs.AsNoTracking()
            .Where(l => (l.PatientId == targetPatientId ||
                        (l.ScheduleId.HasValue && l.Schedule!.Medicine.PatientId == targetPatientId)) &&
                        (l.OriginalScheduledTime ?? l.ScheduledTime).Date == today)
            .ToListAsync();

        var result = new List<object>();

        foreach (var s in schedules)
        {
            if (!IsValidScheduleTime(s.Time))
                continue;

            var scheduledDateTime = today.Add(s.Time);
            if (!IsEffectiveOccurrence(s, scheduledDateTime))
                continue;

            var exact = todayLogs.Where(l =>
                l.ScheduleId == s.Id && l.OriginalScheduledTime == scheduledDateTime)
                .Take(2).ToList();

            if (exact.Count > 1 || exact.Any(l =>
                l.MedicineId != s.MedicineId || l.PatientId != targetPatientId))
                continue;

            // Never guess incomplete identities, even alongside an exact match.
            if (todayLogs.Any(l =>
                (!l.ScheduleId.HasValue || !l.OriginalScheduledTime.HasValue) &&
                (l.ScheduleId == s.Id || (!l.ScheduleId.HasValue &&
                    l.MedicineId == s.MedicineId && l.PatientId == targetPatientId)) &&
                (l.OriginalScheduledTime ?? l.ScheduledTime) == scheduledDateTime))
                continue;

            var log = exact.SingleOrDefault();
            // Cancelled occurrences belong to history, not the active dose list.
            if (log != null && log.Status != "Pending" && log.Status != "Snoozed" &&
                log.Status != "Taken" && log.Status != "Missed")
                continue;

            string computedStatus = "Upcoming";
            DateTime displayScheduledTime = scheduledDateTime;
            int snoozeCount = 0;
            DateTime? takenTime = null;
            int? logId = null;

            if (log != null)
            {
                logId = log.Id;
                snoozeCount = log.SnoozeCount;
                takenTime = log.TakenTime;
                displayScheduledTime = log.ScheduledTime;

                if (log.Status == "Taken")
                {
                    computedStatus = "Taken";
                }
                else if (log.Status == "Missed")
                {
                    computedStatus = "Missed";
                }
                else if (log.Status == "Snoozed")
                {
                    computedStatus = now >= log.ScheduledTime.AddMinutes(15)
                        ? "Missed" : "Snoozed";
                }
                else
                {
                    if (now >= log.ScheduledTime.AddMinutes(15))
                        computedStatus = "Missed";
                    else
                        computedStatus = "Upcoming";
                }
            }
            else
            {
                if (now >= scheduledDateTime.AddMinutes(15))
                {
                    computedStatus = "Missed";
                }
                else
                {
                    computedStatus = "Upcoming";
                }
            }

            bool hasUsableIdentity = log == null ||
                (log.ScheduleId == s.Id &&
                 log.OriginalScheduledTime == scheduledDateTime);
            bool isActionable = hasUsableIdentity &&
                (log == null || log.Status == "Pending" || log.Status == "Snoozed") &&
                computedStatus != "Missed" &&
                now >= scheduledDateTime;
            bool canTake = isActionable;
            bool canSnooze = isActionable && snoozeCount < 2 &&
                now >= displayScheduledTime && now < displayScheduledTime.AddMinutes(15);

            result.Add(new
            {
                scheduleId = s.Id,
                medicineId = s.MedicineId,
                medicineName = s.Medicine.Name,
                dosage = s.Medicine.Dosage,
                dose = s.Medicine.Dose,
                stock = s.Medicine.Stock,
                version = s.Medicine.Version,
                startDate = s.Medicine.StartDate,
                endDate = s.Medicine.EndDate,
                mealTiming = s.Medicine.MealTimeing,
                frequency = s.Frequency,
                time = s.Time,
                scheduledTime = displayScheduledTime,
                originalScheduledTime = scheduledDateTime,
                status = computedStatus,
                logId = logId,
                takenTime = takenTime,
                snoozeCount = snoozeCount,
                patientId = targetPatientId,
                canTake = canTake,
                canSnooze = canSnooze
            });
        }

        return Ok(result);
    }

    private Task<bool> IsCancelledOccurrenceAsync(MedicineSchedule schedule, DateTime occurrence)
    {
        return _context.MedicineLogs.AsNoTracking().AnyAsync(l =>
            l.ScheduleId == schedule.Id && l.MedicineId == schedule.MedicineId &&
            l.PatientId == schedule.Medicine.PatientId &&
            l.OriginalScheduledTime == occurrence && l.Status == "Cancelled");
    }

    private IActionResult CancelledDoseConflict() => Conflict(new
    {
        message = "This medicine occurrence has been cancelled.",
        status = "Cancelled"
    });

    // POST: api/medicineschedule/{id}/take
    [HttpPost("{id}/take")]
    public async Task<IActionResult> TakeDose(int id)
    {
        if (GetCurrentUserId() <= 0) return Unauthorized();
        if (id <= 0) return BadRequest("A valid schedule ID is required.");
        var schedule = await _context.MedicineSchedules.AsNoTracking()
            .Include(s => s.Medicine)
                .ThenInclude(m => m.Patient)
            .FirstOrDefaultAsync(s => s.Id == id);

        if (schedule == null)
            return NotFound("Schedule not found.");

        if (!await CanAccessPatientAsync(schedule.Medicine.PatientId))
            return Forbid();

        var now = _timeZones.GetLocalNow(
            schedule.Medicine.Patient.TimeZoneId).DateTime;
        var today = now.Date;
        if (!IsValidScheduleTime(schedule.Time))
            return BadRequest(new { message = "Invalid schedule time." });

        var occurrence = today.Add(schedule.Time);
        if (await IsCancelledOccurrenceAsync(schedule, occurrence))
            return CancelledDoseConflict();

        if (schedule.Medicine.IsDeleted)
            return BadRequest("Cannot record dose for a deleted medicine.");

        if (!IsEffectiveOccurrence(schedule, occurrence))
            return BadRequest(new { message = "No effective scheduled dose for today." });

        if (now < occurrence)
            return BadRequest(new { message = "The scheduled dose is not due yet." });

        MedicineLog? log;
        try
        {
            log = await GetOrCreateOccurrenceAsync(schedule, occurrence, now);
        }
        catch (ArgumentException ex)
        {
            if (await IsCancelledOccurrenceAsync(schedule, occurrence))
                return CancelledDoseConflict();
            return BadRequest(new { message = ex.Message });
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { message = "Dose changed. Refresh and try again." });
        }
        catch (InvalidOperationException ex)
        {
            if (await IsCancelledOccurrenceAsync(schedule, occurrence))
                return CancelledDoseConflict();
            return BadRequest(new { message = ex.Message });
        }

        if (log == null)
            return Conflict(new { message = "Dose identity could not be verified. Review medicine history before continuing." });

        if (log.Status == "Cancelled")
            return CancelledDoseConflict();

        if (log.Status == "Taken")
        {
            var current = await _context.Medicines.AsNoTracking()
                .Where(m => m.Id == schedule.MedicineId)
                .Select(m => new { m.Stock, m.Version })
                .FirstOrDefaultAsync();
            return Ok(new { message = "Dose has already been marked as Taken.",
                log, stock = current?.Stock ?? 0, version = current?.Version });
        }

        MedicineLog? updated;
        try
        {
            updated = await _medicineLogService.MarkAsTakenAsync(log.Id, GetCurrentUserId());
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { message = "Dose changed. Refresh and try again." });
        }
        catch (ArgumentException ex)
        {
            if (await IsCancelledOccurrenceAsync(schedule, occurrence))
                return CancelledDoseConflict();
            return BadRequest(new { message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            if (await IsCancelledOccurrenceAsync(schedule, occurrence))
                return CancelledDoseConflict();
            return BadRequest(new { message = ex.Message });
        }
        if (updated == null) return NotFound("Medicine log not found.");

        // Read actual database stock instead of returning a tracked stale value.
        var currentMed = await _context.Medicines.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == schedule.MedicineId);

        return Ok(new
        {
            message = $"Dose of {schedule.Medicine.Name} marked as Taken.",
            log = updated,
            stock = currentMed?.Stock ?? 0,
            version = currentMed?.Version
        });
    }

    // POST: api/medicineschedule/{id}/snooze
    [HttpPost("{id}/snooze")]
    public async Task<IActionResult> SnoozeDose(int id, [FromQuery] int minutes = 15)
    {
        if (GetCurrentUserId() <= 0) return Unauthorized();
        if (id <= 0) return BadRequest("A valid schedule ID is required.");
        if (minutes < 1 || minutes > 15)
            return BadRequest(new { message = "Snooze duration must be between 1 and 15 minutes." });

        var schedule = await _context.MedicineSchedules.AsNoTracking()
            .Include(s => s.Medicine)
                .ThenInclude(m => m.Patient)
            .FirstOrDefaultAsync(s => s.Id == id);

        if (schedule == null)
            return NotFound("Schedule not found.");

        if (!await CanAccessPatientAsync(schedule.Medicine.PatientId))
            return Forbid();

        var now = _timeZones.GetLocalNow(
            schedule.Medicine.Patient.TimeZoneId).DateTime;
        var today = now.Date;
        if (!IsValidScheduleTime(schedule.Time))
            return BadRequest(new { message = "Invalid schedule time." });

        var occurrence = today.Add(schedule.Time);
        if (await IsCancelledOccurrenceAsync(schedule, occurrence))
            return CancelledDoseConflict();

        if (schedule.Medicine.IsDeleted)
            return BadRequest("Cannot snooze dose for a deleted medicine.");

        if (!IsEffectiveOccurrence(schedule, occurrence))
            return BadRequest(new { message = "No effective scheduled dose for today." });

        if (now < occurrence)
            return BadRequest(new { message = "The scheduled dose is not due yet." });

        MedicineLog? log;
        try
        {
            log = await GetOrCreateOccurrenceAsync(schedule, occurrence, now);
        }
        catch (ArgumentException ex)
        {
            if (await IsCancelledOccurrenceAsync(schedule, occurrence))
                return CancelledDoseConflict();
            return BadRequest(new { message = ex.Message });
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { message = "Dose changed. Refresh and try again." });
        }
        catch (InvalidOperationException ex)
        {
            if (await IsCancelledOccurrenceAsync(schedule, occurrence))
                return CancelledDoseConflict();
            return BadRequest(new { message = ex.Message });
        }

        if (log == null)
            return Conflict(new { message = "Dose identity could not be verified. Review medicine history before continuing." });

        if (log.Status == "Cancelled")
            return CancelledDoseConflict();

        if ((log.Status != "Pending" && log.Status != "Snoozed") ||
            log.SnoozeCount >= 2 || now >= log.ScheduledTime.AddMinutes(15))
            return BadRequest(new { message = "This dose cannot be snoozed." });

        try
        {
            var updated = await _medicineLogService.SnoozeAsync(log.Id, minutes);
            if (updated == null) return NotFound("Medicine log not found.");
            return Ok(new
            {
                message = $"Dose of {schedule.Medicine.Name} snoozed by {minutes} minutes.",
                log = updated,
                newScheduledTime = updated?.ScheduledTime,
                snoozeCount = updated?.SnoozeCount
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { message = "Dose changed. Refresh and try again." });
        }
        catch (ArgumentException ex)
        {
            if (await IsCancelledOccurrenceAsync(schedule, occurrence))
                return CancelledDoseConflict();
            return BadRequest(new { message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            if (await IsCancelledOccurrenceAsync(schedule, occurrence))
                return CancelledDoseConflict();
            return BadRequest(new { message = ex.Message });
        }
    }

    // GET: api/Medicineschedule
    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        var role = GetCurrentRole();
        var userId = GetCurrentUserId();

        if (userId <= 0)
            return Unauthorized();

        if (role == "ADMIN")
        {
            var allSchedules = await _context.MedicineSchedules.AsNoTracking()
                .Include(s => s.Medicine)
                .Where(s => !s.IsRetired && !s.Medicine.IsDeleted)
                .ToListAsync();

            return Ok(allSchedules);
        }

        if (role == "PATIENT")
        {
            var patient = await _context.Patients.AsNoTracking()
                .FirstOrDefaultAsync(p => p.UserId == userId);

            if (patient == null)
                return NotFound("Patient profile not found.");

            var schedules = await _context.MedicineSchedules.AsNoTracking()
                .Include(s => s.Medicine)
                .Where(s => !s.IsRetired && !s.Medicine.IsDeleted && s.Medicine.PatientId == patient.Id)
                .ToListAsync();

            return Ok(schedules);
        }

        if (role == "CAREGIVER")
        {
            var caregiver = await _context.Caregivers.AsNoTracking()
                .FirstOrDefaultAsync(c => c.UserId == userId);

            if (caregiver == null)
                return NotFound("Caregiver profile not found.");

            var schedules = await _context.MedicineSchedules.AsNoTracking()
                .Include(s => s.Medicine)
                .Where(s => !s.IsRetired && !s.Medicine.IsDeleted &&
                    _context.CaregiverPatients.Any(cp =>
                        cp.CaregiverId == caregiver.Id &&
                        cp.PatientId == s.Medicine.PatientId &&
                        cp.Status == "APPROVED"))
                .ToListAsync();

            return Ok(schedules);
        }

        return Forbid();
    }

    // GET: api/Medicineschedule/{id}
    [HttpGet("{id}")]
    public async Task<IActionResult> GetById(int id)
    {
        if (GetCurrentUserId() <= 0) return Unauthorized();
        if (id <= 0) return BadRequest("A valid schedule ID is required.");

        var schedule = await _context.MedicineSchedules.AsNoTracking()
            .Include(s => s.Medicine)
            .FirstOrDefaultAsync(s => s.Id == id);

        if (schedule == null || schedule.IsRetired || schedule.Medicine.IsDeleted)
            return NotFound("Schedule not found.");

        if (!await CanAccessPatientAsync(schedule.Medicine.PatientId))
            return Forbid();

        return Ok(schedule);
    }

    [HttpGet("{id}/preview")]
    public async Task<IActionResult> Preview(int id, [FromQuery] int days = 30)
    {
        if (GetCurrentUserId() <= 0) return Unauthorized();
        if (id <= 0 || days is < 1 or > 90)
            return BadRequest("Use a valid schedule ID and a preview range of 1-90 days.");
        var schedule = await _context.MedicineSchedules.AsNoTracking()
            .Include(s => s.Medicine).ThenInclude(m => m.Patient)
            .FirstOrDefaultAsync(s => s.Id == id && !s.IsRetired && !s.Medicine.IsDeleted);
        if (schedule == null) return NotFound("Schedule not found.");
        if (!await CanAccessPatientAsync(schedule.Medicine.PatientId)) return Forbid();

        var today = _timeZones.GetLocalNow(schedule.Medicine.Patient.TimeZoneId).Date;
        var occurrences = new List<object>();
        for (var offset = 0; offset < days; offset++)
        {
            var occurrence = today.AddDays(offset).Add(schedule.Time);
            if (!IsEffectiveOccurrence(schedule, occurrence)) continue;
            occurrences.Add(new
            {
                localTime = occurrence,
                utcTime = _timeZones.ConvertLocalToUtc(
                    occurrence, schedule.Medicine.Patient.TimeZoneId)
            });
        }
        return Ok(new
        {
            schedule.Id,
            schedule.Frequency,
            schedule.IsPaused,
            patientTimeZone = schedule.Medicine.Patient.TimeZoneId,
            occurrences
        });
    }

    // POST: api/Medicineschedule
    [HttpPost]
    public async Task<IActionResult> Add(MedicineScheduleDto dto)
    {
        if (GetCurrentUserId() <= 0) return Unauthorized();
        if (dto == null) return BadRequest("Schedule details are required.");
        if (dto.MedicineId <= 0) return BadRequest("A valid MedicineId is required.");

        if (!IsValidScheduleTime(dto.Time))
            return BadRequest("Schedule time must be within one day.");

        var medicine = await _context.Medicines.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == dto.MedicineId);

        if (medicine == null || medicine.IsDeleted)
            return BadRequest("Cannot create a schedule for a deleted or non-existent medicine.");

        if (!await CanAccessPatientAsync(medicine.PatientId))
            return Forbid();

        try
        {
            var schedule = await _service.AddAsync(dto);
            return Ok(schedule);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { message = "Schedule changed or conflicts with another schedule. Refresh and try again." });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // PUT: api/Medicineschedule/{id}
    [HttpPut("{id}")]
    public async Task<IActionResult> Update(
        int id,
        MedicineScheduleDto dto)
    {
        if (GetCurrentUserId() <= 0) return Unauthorized();
        if (id <= 0) return BadRequest("A valid schedule ID is required.");
        if (dto == null) return BadRequest("Schedule details are required.");

        var existingSchedule = await _context.MedicineSchedules.AsNoTracking()
            .Include(s => s.Medicine)
            .FirstOrDefaultAsync(s => s.Id == id);

        if (existingSchedule == null || existingSchedule.Medicine.IsDeleted)
            return NotFound("Schedule not found.");

        // Check access to existing medicine
        if (!await CanAccessPatientAsync(existingSchedule.Medicine.PatientId))
            return Forbid();

        if (existingSchedule.IsRetired)
            return Conflict(new { message = "Schedule already retired or replaced. Refresh and try again." });

        if (!IsValidScheduleTime(dto.Time))
            return BadRequest("Schedule time must be within one day.");

        // A schedule identity belongs to its original medicine and patient.
        if (dto.MedicineId != existingSchedule.MedicineId)
            return BadRequest("A schedule cannot be moved to another medicine. Create a new schedule instead.");

        // Check new medicine
        var newMedicine = await _context.Medicines.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == dto.MedicineId);

        if (newMedicine == null || newMedicine.IsDeleted)
            return BadRequest("Cannot link schedule to a deleted or non-existent medicine.");

        // Prevent moving schedule to another unauthorized patient
        if (!await CanAccessPatientAsync(newMedicine.PatientId))
            return Forbid();

        try
        {
            var schedule = await _service.UpdateAsync(id, dto);

            if (schedule == null)
                return NotFound("Schedule not found.");

            return Ok(schedule);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { message = "Schedule changed or conflicts with another schedule. Refresh and try again." });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // DELETE: api/Medicineschedule/{id}
    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id)
    {
        if (GetCurrentUserId() <= 0) return Unauthorized();
        if (id <= 0) return BadRequest("A valid schedule ID is required.");

        var schedule = await _context.MedicineSchedules.AsNoTracking()
            .Include(s => s.Medicine)
            .FirstOrDefaultAsync(s => s.Id == id);

        if (schedule == null)
            return NotFound("Schedule not found.");

        if (!await CanAccessPatientAsync(schedule.Medicine.PatientId))
            return Forbid();

        if (schedule.IsRetired)
            return Conflict(new { message = "Schedule already retired or replaced. Refresh and try again." });

        try
        {
            var deleted = await _service.DeleteAsync(id);
            if (!deleted)
                return Conflict(new { message = "Schedule is no longer active. Refresh and try again." });

            // Keep the existing string response for frontend compatibility.
            return Ok("Schedule deleted successfully.");
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { message = "Schedule changed. Refresh and try again." });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    [HttpPost("{id}/pause")]
    public async Task<IActionResult> Pause(int id) => await SetPauseState(id, true);

    [HttpPost("{id}/resume")]
    public async Task<IActionResult> Resume(int id) => await SetPauseState(id, false);

    private async Task<IActionResult> SetPauseState(int id, bool paused)
    {
        if (GetCurrentUserId() <= 0) return Unauthorized();
        if (id <= 0) return BadRequest("A valid schedule ID is required.");
        var schedule = await _context.MedicineSchedules.AsNoTracking()
            .Include(s => s.Medicine).FirstOrDefaultAsync(s => s.Id == id);
        if (schedule == null || schedule.IsRetired || schedule.Medicine.IsDeleted)
            return NotFound("Schedule not found.");
        if (!await CanAccessPatientAsync(schedule.Medicine.PatientId)) return Forbid();
        try
        {
            var updated = paused
                ? await _service.PauseAsync(id)
                : await _service.ResumeAsync(id);
            return updated == null ? NotFound("Schedule not found.") : Ok(updated);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            return Conflict(new { message = ex.Message });
        }
    }
}
