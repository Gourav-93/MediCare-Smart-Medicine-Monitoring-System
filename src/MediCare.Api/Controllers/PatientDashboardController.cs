using System.Security.Claims;
using MediCare.Data;
using MediCare.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MediCare.Models;
using MediCare.Services.Interfaces;
using MediCare.Services;

namespace MediCare.Controllers;

[ApiController]
[Route("api/dashboard/patient")]
[Authorize(Roles = "PATIENT")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class PatientDashboardController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly ITimeZoneConversionService _timeZones;

    public PatientDashboardController(
        AppDbContext context,
        ITimeZoneConversionService timeZones)
    {
        _context = context;
        _timeZones = timeZones;
    }

    private int GetCurrentUserId()
    {
        var claim = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return int.TryParse(claim, out var id) && id > 0 ? id : 0;
    }

    private bool IsEffectiveOccurrence(
        MedicineSchedule schedule,
        DateTime occurrence,
        string? timeZoneId)
    {
        if (schedule.Time < TimeSpan.Zero || schedule.Time >= TimeSpan.FromDays(1) ||
            schedule.Medicine.IsDeleted ||
            occurrence.Date < schedule.Medicine.StartDate.Date ||
            occurrence.Date > schedule.Medicine.EndDate.Date ||
            !schedule.EffectiveFrom.HasValue ||
            !ScheduleRecurrencePolicy.OccursOn(schedule, occurrence.Date))
            return false;

        var utc = _timeZones.ConvertLocalToUtc(occurrence, timeZoneId);
        return utc >= schedule.EffectiveFrom.GetValueOrDefault() &&
            (!schedule.EffectiveUntil.HasValue ||
             utc < schedule.EffectiveUntil.Value) &&
            (!schedule.IsRetired || schedule.EffectiveUntil.HasValue);
    }

    [HttpGet]
    public async Task<IActionResult> GetDashboard()
    {
        var userId = GetCurrentUserId();
        if (userId <= 0)
            return Unauthorized();

        // Find patient profile
        var patient = await _context.Patients
            .AsNoTracking()
            .Include(p => p.User)
            .FirstOrDefaultAsync(p => p.UserId == userId);

        if (patient == null)
            return NotFound("Patient profile not found.");

        // Get active medicines (exclude soft-deleted)
        var medicines = await _context.Medicines
            .AsNoTracking()
            .Where(m => m.PatientId == patient.Id && !m.IsDeleted)
            .OrderBy(m => m.Name)
            .ToListAsync();

        // Total active medicines
        var totalMedicines = medicines.Count;

        // Today's date and time
        var localNow = _timeZones.GetLocalNow(patient.TimeZoneId);
        var now = localNow.DateTime;
        var nowUtc = localNow.UtcDateTime;
        var today = now.Date;

        var tomorrow = today.AddDays(1);
        var todayUtc = _timeZones.ConvertLocalToUtc(today, patient.TimeZoneId);
        var tomorrowUtc = _timeZones.ConvertLocalToUtc(
            tomorrow, patient.TimeZoneId);
        var overdueCutoffUtc = nowUtc.AddMinutes(-15);

        // Read-only dashboard. The background worker owns recovery.
        var todayAllSchedules = await _context.MedicineSchedules
            .AsNoTracking()
            .Include(s => s.Medicine)
            .Where(s =>
                !s.Medicine.IsDeleted &&
                s.Medicine.PatientId == patient.Id &&
                s.Medicine.StartDate.Date <= today &&
                s.Medicine.EndDate.Date >= today)
            .OrderBy(s => s.Time)
            .ToListAsync();

        todayAllSchedules = todayAllSchedules
            .Where(s => s.Time >= TimeSpan.Zero &&
                        s.Time < TimeSpan.FromDays(1) &&
                        IsEffectiveOccurrence(
                            s, today.Add(s.Time), patient.TimeZoneId))
            .ToList();

        // Include matching schedule IDs even for inconsistent patient links.
        // These rows are used only to detect identity conflicts, never returned.
        var todayScheduleIds = todayAllSchedules.Select(s => s.Id).ToList();

        // Use original occurrence date, even when snoozed past midnight.
        var todaysLogs = await _context.MedicineLogs
            .AsNoTracking()
            .Include(log => log.Medicine)
            .Where(log => (log.PatientId == patient.Id ||
                (log.ScheduleId.HasValue && todayScheduleIds.Contains(log.ScheduleId.Value))) &&
                (((log.OriginalScheduledTimeUtc ?? log.ScheduledTimeUtc).HasValue &&
                  (log.OriginalScheduledTimeUtc ?? log.ScheduledTimeUtc) >= todayUtc &&
                  (log.OriginalScheduledTimeUtc ?? log.ScheduledTimeUtc) < tomorrowUtc) ||
                 (!(log.OriginalScheduledTimeUtc ?? log.ScheduledTimeUtc).HasValue &&
                  log.OriginalScheduledTime.HasValue &&
                  log.OriginalScheduledTime.Value >= today &&
                  log.OriginalScheduledTime.Value < tomorrow) ||
                 (!(log.OriginalScheduledTimeUtc ?? log.ScheduledTimeUtc).HasValue &&
                  !log.OriginalScheduledTime.HasValue &&
                  log.ScheduledTime >= today &&
                  log.ScheduledTime < tomorrow)))
            .ToListAsync();

        var pendingMedicines = new List<MedicineLog>();
        var pendingSchedules = new List<MedicineSchedule>();
        int todayTotalCount = 0;
        int todayTakenCount = 0;
        int todayMissedCount = 0;

        foreach (var schedule in todayAllSchedules)
        {
            var occurrence = today.Add(schedule.Time);
            var matches = todaysLogs.Where(l =>
                l.ScheduleId == schedule.Id &&
                l.OriginalScheduledTime == occurrence)
                .Take(2).ToList();

            // Do not select an arbitrary duplicate historical record.
            if (matches.Count > 1 || matches.Any(l =>
                l.MedicineId != schedule.MedicineId || l.PatientId != patient.Id))
                continue;

            var log = matches.SingleOrDefault();

            // Incomplete identities require reconciliation before displaying
            // an actionable occurrence (consistent with log creation rules).
            var hasLegacy = todaysLogs.Any(l =>
                (l.ScheduleId == null || l.OriginalScheduledTime == null) &&
                (l.ScheduleId == schedule.Id ||
                 (l.ScheduleId == null && l.MedicineId == schedule.MedicineId &&
                  l.PatientId == patient.Id)) &&
                (l.OriginalScheduledTime ?? l.ScheduledTime) == occurrence);

            if (hasLegacy)
                continue;

            // Cancelled occurrences are historical only, never active doses.
            if (log?.Status == "Cancelled")
                continue;

            if (log != null && string.Equals(
                log.Status, "Taken", StringComparison.OrdinalIgnoreCase))
            {
                todayTotalCount++;
                todayTakenCount++;
                continue;
            }

            if (log != null && string.Equals(
                log.Status, "Missed", StringComparison.OrdinalIgnoreCase))
            {
                todayTotalCount++;
                todayMissedCount++;
                continue;
            }

            if (log != null &&
                log.Status != "Pending" && log.Status != "Snoozed")
                continue;

            // Display-only missed count until the worker persists the log.
            var dueUtc = log?.NextReminderAtUtc ??
                log?.ScheduledTimeUtc ??
                _timeZones.ConvertLocalToUtc(
                    log?.ScheduledTime ?? occurrence, patient.TimeZoneId);
            if (dueUtc <= overdueCutoffUtc)
            {
                todayTotalCount++;
                todayMissedCount++;
                continue;
            }

            todayTotalCount++;
            pendingSchedules.Add(schedule);
            pendingMedicines.Add(log ?? new MedicineLog
            {
                MedicineId = schedule.MedicineId,
                Medicine = schedule.Medicine,
                PatientId = patient.Id,
                ScheduleId = schedule.Id,
                ScheduledTime = occurrence,
                OriginalScheduledTime = occurrence,
                ScheduledTimeUtc = _timeZones.ConvertLocalToUtc(
                    occurrence, patient.TimeZoneId),
                OriginalScheduledTimeUtc = _timeZones.ConvertLocalToUtc(
                    occurrence, patient.TimeZoneId),
                Status = "Pending",
                MedicineName = schedule.Medicine.Name,
                Dosage = schedule.Medicine.Dosage,
                MealTiming = schedule.Medicine.MealTimeing
            });
        }

        pendingMedicines = pendingMedicines.OrderBy(log => log.ScheduledTime).ToList();

        // Missed medicine logs for audit and history
        var missedMedicines = await _context.MedicineLogs
            .AsNoTracking()
            .Include(log => log.Medicine)
            .Where(log =>
                log.PatientId == patient.Id &&
                log.Status == "Missed")
            .OrderByDescending(log => log.ScheduledTime)
            .Take(20)
            .ToListAsync();

        // Taken medicine logs for today & recent history
        var takenMedicines = await _context.MedicineLogs
            .AsNoTracking()
            .Include(log => log.Medicine)
            .Where(log =>
                log.PatientId == patient.Id &&
                log.Status == "Taken")
            .OrderByDescending(log => log.TakenTime)
            .Take(20)
            .ToListAsync();

        // Count persisted finalized records only, using the original
        // occurrence date/time. Historical reconciliation is separate.
        var finalizedCounts = await _context.MedicineLogs
            .AsNoTracking()
            .Where(log => log.PatientId == patient.Id &&
                (log.Status == "Taken" || log.Status == "Missed") &&
                ((((log.OriginalScheduledTimeUtc ?? log.ScheduledTimeUtc).HasValue) &&
                  (log.OriginalScheduledTimeUtc ?? log.ScheduledTimeUtc) <= nowUtc) ||
                 (!(log.OriginalScheduledTimeUtc ?? log.ScheduledTimeUtc).HasValue &&
                  (log.OriginalScheduledTime ?? log.ScheduledTime) <= now)))
            .GroupBy(log => log.Status)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToListAsync();

        var takenDoses = finalizedCounts
            .Where(x => string.Equals(x.Status, "Taken", StringComparison.OrdinalIgnoreCase))
            .Sum(x => x.Count);
        var missedDoses = finalizedCounts
            .Where(x => string.Equals(x.Status, "Missed", StringComparison.OrdinalIgnoreCase))
            .Sum(x => x.Count);
        var totalDoses = takenDoses + missedDoses;

        var adherencePercentage = totalDoses == 0
            ? 0
            : Math.Round((double)takenDoses / totalDoses * 100, 2);

        // Low stock medicines
        var lowStockMedicines = medicines
            .Where(m => m.Stock <= m.RefillThreshold)
            .ToList();

        // Active emergency alerts
        var activeEmergencies = await _context.EmergencyAlerts
            .AsNoTracking()
            .Where(e =>
                e.PatientId == patient.Id &&
                e.Status == "ACTIVE")
            .OrderByDescending(e => e.CreatedAt)
            .ToListAsync();

        // Unread notifications
        var unreadNotifications = await _context.Notifications
            .CountAsync(n =>
                n.UserId == userId &&
                !n.IsRead);

        // Patient information
        var patientInfo = new PatientInfoDto
        {
            Id = patient.Id,
            UserId = patient.UserId,
            Name = patient.User.Name,
            Email = patient.User.Email,
            DateOfBirth = patient.DateOfBirth,
            EmergencyContact = patient.EmergencyContact
        };

        // Final dashboard: returns only pending and upcoming doses for active routine display
        var dashboard = new PatientDashboardDto
        {
            Patient = patientInfo,

            TotalMedicines = totalMedicines,

            Medicines = medicines,

            TodaySchedules = pendingSchedules,

            PendingMedicines = pendingMedicines,

            MissedMedicines = missedMedicines,

            TakenMedicines = takenMedicines,

            TotalDoses = totalDoses,

            TakenDoses = takenDoses,

            MissedDoses = missedDoses,

            TodayTotalDoses = todayTotalCount,

            TodayTakenDoses = todayTakenCount,

            TodayMissedDoses = todayMissedCount,

            TodayPendingDoses = pendingMedicines.Count,

            AdherencePercentage = adherencePercentage,

            LowStockMedicines = lowStockMedicines,

            ActiveEmergencies = activeEmergencies,

            UnreadNotifications = unreadNotifications
        };

        return Ok(dashboard);
    }
}
