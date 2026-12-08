using System.Security.Claims;
using MediCare.Data;
using MediCare.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MediCare.Models;
using MediCare.Services.Interfaces;

namespace MediCare.Controllers;

[ApiController]
[Route("api/dashboard/caregiver")]
[Authorize(Roles = "CAREGIVER")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class CaregiverDashboardController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly ITimeZoneConversionService _timeZones;
    private readonly TimeProvider _timeProvider;

    public CaregiverDashboardController(
        AppDbContext context,
        ITimeZoneConversionService timeZones,
        TimeProvider timeProvider)
    {
        _context = context;
        _timeZones = timeZones;
        _timeProvider = timeProvider;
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
        if (!string.Equals(schedule.Frequency, "Daily", StringComparison.OrdinalIgnoreCase) ||
            schedule.Time < TimeSpan.Zero || schedule.Time >= TimeSpan.FromDays(1) ||
            schedule.Medicine.IsDeleted ||
            occurrence.Date < schedule.Medicine.StartDate.Date ||
            occurrence.Date > schedule.Medicine.EndDate.Date ||
            !schedule.EffectiveFrom.HasValue)
            return false;

        var utc = _timeZones.ConvertLocalToUtc(occurrence, timeZoneId);
        return utc >= schedule.EffectiveFrom.Value &&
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

        // Find caregiver profile
        var caregiver = await _context.Caregivers
            .AsNoTracking()
            .Include(c => c.User)
            .FirstOrDefaultAsync(c => c.UserId == userId);

        if (caregiver == null)
            return NotFound("Caregiver profile not found.");

        // Find only patient-approved relationships
        var linkedPatients = await _context.CaregiverPatients
            .AsNoTracking()
            .Include(cp => cp.Patient)
                .ThenInclude(p => p.User)
            .Where(cp =>
                cp.CaregiverId == caregiver.Id &&
                cp.Status == "APPROVED")
            .Select(cp => cp.Patient)
            .ToListAsync();

        linkedPatients = linkedPatients
            .GroupBy(patient => patient.Id)
            .Select(group => group.First())
            .ToList();

        var permissionByPatient = await _context.CaregiverPatients
            .AsNoTracking()
            .Where(link => link.CaregiverId == caregiver.Id &&
                link.Status == "APPROVED")
            .GroupBy(link => link.PatientId)
            .Select(group => new
            {
                PatientId = group.Key,
                Permissions = group.Select(link => link.Permissions).First()
            })
            .ToDictionaryAsync(item => item.PatientId, item => item.Permissions);

        bool HasPermission(int patientId, CaregiverPermission permission) =>
            permissionByPatient.TryGetValue(patientId, out var permissions) &&
            (permissions & permission) == permission;

        var patientIds = linkedPatients
            .Select(p => p.Id)
            .Distinct()
            .ToList();

        // Caregiver information
        var caregiverInfo = new CaregiverInfoDto
        {
            Id = caregiver.Id,
            UserId = caregiver.UserId,
            Name = caregiver.User.Name,
            Email = caregiver.User.Email,
            Relationship = caregiver.Relationship
        };

        // Patient information
        var patients = linkedPatients
            .Where(p => HasPermission(p.Id,
                CaregiverPermission.ViewPatientProfile))
            .Select(p => new CaregiverDashboardPatientDto
            {
                PatientId = p.Id,
                UserId = p.UserId,
                Name = p.User.Name,
                Email = p.User.Email,
                DateOfBirth = p.DateOfBirth,
                EmergencyContact = p.EmergencyContact
            })
                    .ToList();

        // Active emergency alerts
        var activeEmergencies = await _context.EmergencyAlerts
            .AsNoTracking()
            .Include(e => e.Patient)
                .ThenInclude(p => p.User)
            .Where(e =>
                patientIds.Contains(e.PatientId) &&
                e.Status == "ACTIVE")
            .OrderByDescending(e => e.CreatedAt)
            .ToListAsync();
        activeEmergencies = activeEmergencies.Where(alert =>
            HasPermission(alert.PatientId,
                CaregiverPermission.ReceiveEmergencyAlerts) ||
            HasPermission(alert.PatientId,
                CaregiverPermission.ViewEmergencyHistory)).ToList();

        // Each patient has an independent local day. A caregiver can monitor
        // patients in different timezones, so one server-local date is invalid.
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var patientDays = linkedPatients.ToDictionary(patient => patient.Id, patient =>
        {
            var localNow = _timeZones.GetLocalNow(patient.TimeZoneId);
            var today = localNow.Date;
            var tomorrow = today.AddDays(1);
            return new PatientDay(
                patient.TimeZoneId,
                localNow.DateTime,
                today,
                tomorrow,
                _timeZones.ConvertLocalToUtc(today, patient.TimeZoneId),
                _timeZones.ConvertLocalToUtc(tomorrow, patient.TimeZoneId));
        });
        var minimumLocalDate = patientDays.Count == 0
            ? nowUtc.Date
            : patientDays.Values.Min(day => day.Today);
        var maximumLocalDate = patientDays.Count == 0
            ? nowUtc.Date
            : patientDays.Values.Max(day => day.Today);

        var missedMedicines = await _context.MedicineLogs
            .AsNoTracking()
            .Include(log => log.Medicine)
            .Include(log => log.Patient)
                .ThenInclude(p => p.User)
            .Where(log => patientIds.Contains(log.PatientId) && log.Status == "Missed")
            .OrderByDescending(log => log.ScheduledTime)
            .Take(20)
            .ToListAsync();
        missedMedicines = missedMedicines.Where(log =>
            HasPermission(log.PatientId,
                CaregiverPermission.ReceiveMissedDoseAlerts) ||
            HasPermission(log.PatientId,
                CaregiverPermission.ViewDoseHistory)).ToList();

        var todayAllSchedules = await _context.MedicineSchedules
            .AsNoTracking()
            .Include(schedule => schedule.Medicine)
                .ThenInclude(m => m.Patient)
                    .ThenInclude(p => p.User)
            .Where(schedule =>
                !schedule.Medicine.IsDeleted &&
                schedule.Frequency.ToUpper() == "DAILY" &&
                patientIds.Contains(schedule.Medicine.PatientId) &&
                schedule.Medicine.StartDate.Date <= maximumLocalDate &&
                schedule.Medicine.EndDate.Date >= minimumLocalDate)
            .OrderBy(schedule => schedule.Time)
            .ToListAsync();

        // Match against all effective schedule identities, including records
        // with inconsistent patient IDs. Such records are never returned.
        todayAllSchedules = todayAllSchedules
            .Where(schedule =>
            {
                if (!HasPermission(schedule.Medicine.PatientId,
                        CaregiverPermission.ViewSchedules))
                    return false;
                if (!patientDays.TryGetValue(
                    schedule.Medicine.PatientId, out var day))
                    return false;
                return schedule.Time >= TimeSpan.Zero &&
                    schedule.Time < TimeSpan.FromDays(1) &&
                    IsEffectiveOccurrence(
                        schedule,
                        day.Today.Add(schedule.Time),
                        day.TimeZoneId);
            })
            .ToList();

        var todayScheduleIds = todayAllSchedules.Select(s => s.Id).ToList();

        var minimumUtc = patientDays.Count == 0
            ? nowUtc
            : patientDays.Values.Min(day => day.TodayUtc);
        var maximumUtc = patientDays.Count == 0
            ? nowUtc
            : patientDays.Values.Max(day => day.TomorrowUtc);
        var maximumLocalTomorrow = patientDays.Count == 0
            ? nowUtc.Date.AddDays(1)
            : patientDays.Values.Max(day => day.Tomorrow);

        // Load a bounded superset, then apply each patient's exact local/UTC
        // window in memory. This keeps one query for all approved patients.
        var todaysLogs = await _context.MedicineLogs
            .AsNoTracking()
            .Include(log => log.Medicine)
            .Include(log => log.Patient)
                .ThenInclude(p => p.User)
            .Where(log =>
                (patientIds.Contains(log.PatientId) ||
                 (log.ScheduleId.HasValue &&
                  todayScheduleIds.Contains(log.ScheduleId.Value))) &&
                ((((log.OriginalScheduledTimeUtc ?? log.ScheduledTimeUtc).HasValue) &&
                  (log.OriginalScheduledTimeUtc ?? log.ScheduledTimeUtc) >= minimumUtc &&
                  (log.OriginalScheduledTimeUtc ?? log.ScheduledTimeUtc) < maximumUtc) ||
                 (!(log.OriginalScheduledTimeUtc ?? log.ScheduledTimeUtc).HasValue &&
                  (log.OriginalScheduledTime ?? log.ScheduledTime) >= minimumLocalDate &&
                  (log.OriginalScheduledTime ?? log.ScheduledTime) < maximumLocalTomorrow)))
            .ToListAsync();

        todaysLogs = todaysLogs.Where(log =>
        {
            if (!patientDays.TryGetValue(log.PatientId, out var day))
                return false;
            var utc = log.OriginalScheduledTimeUtc ?? log.ScheduledTimeUtc;
            return utc.HasValue
                ? utc.Value >= day.TodayUtc && utc.Value < day.TomorrowUtc
                : (log.OriginalScheduledTime ?? log.ScheduledTime) >= day.Today &&
                  (log.OriginalScheduledTime ?? log.ScheduledTime) < day.Tomorrow;
        }).ToList();

        var pendingMedicines = new List<MedicineLog>();
        var pendingSchedules = new List<MedicineSchedule>();

        foreach (var schedule in todayAllSchedules)
        {
            var day = patientDays[schedule.Medicine.PatientId];
            var scheduledTime = day.Today.Add(schedule.Time);
            var scheduledTimeUtc = _timeZones.ConvertLocalToUtc(
                scheduledTime, day.TimeZoneId);

            var matches = todaysLogs.Where(l =>
                l.ScheduleId == schedule.Id &&
                l.OriginalScheduledTime == scheduledTime)
                .Take(2).ToList();

            if (matches.Count > 1 || matches.Any(l =>
                l.MedicineId != schedule.MedicineId ||
                l.PatientId != schedule.Medicine.PatientId))
                continue;

            var log = matches.SingleOrDefault();

            // Do not present an actionable occurrence if a legacy
            // record with incomplete identity requires reconciliation.
            var hasLegacy = todaysLogs.Any(l =>
                (l.ScheduleId == null || l.OriginalScheduledTime == null) &&
                (l.ScheduleId == schedule.Id ||
                 (l.ScheduleId == null &&
                  l.MedicineId == schedule.MedicineId &&
                  l.PatientId == schedule.Medicine.PatientId)) &&
                (l.OriginalScheduledTime ?? l.ScheduledTime) == scheduledTime);

            if (hasLegacy)
                continue;

            // Cancelled occurrences remain in history, not the active routine.
            if (log?.Status == "Cancelled")
                continue;

            if (log != null && log.Status != "Pending" &&
                log.Status != "Snoozed")
                continue;

            // Do not present expired doses as pending while recovery catches up.
            var dueUtc = log?.NextReminderAtUtc ??
                log?.ScheduledTimeUtc ?? scheduledTimeUtc;
            if (dueUtc <= nowUtc.AddMinutes(-15))
                continue;

            pendingSchedules.Add(schedule);

            if (log != null)
            {
                pendingMedicines.Add(log);
            }
            else
            {
                pendingMedicines.Add(new MedicineLog
                {
                    MedicineId = schedule.MedicineId,
                    Medicine = schedule.Medicine,
                    PatientId = schedule.Medicine.PatientId,
                    Patient = schedule.Medicine.Patient,
                    ScheduleId = schedule.Id,
                    ScheduledTime = scheduledTime,
                    OriginalScheduledTime = scheduledTime,
                    ScheduledTimeUtc = scheduledTimeUtc,
                    OriginalScheduledTimeUtc = scheduledTimeUtc,
                    Status = "Pending",
                    MedicineName = schedule.Medicine.Name,
                    Dosage = schedule.Medicine.Dosage,
                    MealTiming = schedule.Medicine.MealTimeing
                });
            }
        }

        pendingMedicines = pendingMedicines
            .OrderBy(log => log.NextReminderAtUtc ?? log.ScheduledTimeUtc ??
                _timeZones.ConvertLocalToUtc(
                    log.ScheduledTime,
                    linkedPatients.First(patient => patient.Id == log.PatientId)
                        .TimeZoneId))
            .Take(20)
            .ToList();

        // Aggregate finalized occurrences in the database instead of
        // loading every historical log into application memory.
        var finalizedUtcCounts = await _context.MedicineLogs
            .AsNoTracking()
            .Where(log => patientIds.Contains(log.PatientId) &&
                (log.Status == "Taken" || log.Status == "Missed") &&
                (log.OriginalScheduledTimeUtc ?? log.ScheduledTimeUtc).HasValue &&
                (log.OriginalScheduledTimeUtc ?? log.ScheduledTimeUtc) <= nowUtc)
            .GroupBy(log => new { log.PatientId, log.Status })
            .Select(group => new
            {
                group.Key.PatientId,
                group.Key.Status,
                Count = group.Count()
            })
            .ToListAsync();

        var legacyFinalized = await _context.MedicineLogs
            .AsNoTracking()
            .Where(log => patientIds.Contains(log.PatientId) &&
                (log.Status == "Taken" || log.Status == "Missed") &&
                !(log.OriginalScheduledTimeUtc ?? log.ScheduledTimeUtc).HasValue)
            .Select(log => new
            {
                log.PatientId,
                log.Status,
                Scheduled = log.OriginalScheduledTime ?? log.ScheduledTime
            })
            .ToListAsync();

        var countMap = finalizedUtcCounts.ToDictionary(
            item => (item.PatientId, item.Status.ToUpperInvariant()),
            item => item.Count);
        foreach (var group in legacyFinalized
            .Where(log => patientDays.TryGetValue(log.PatientId, out var day) &&
                log.Scheduled <= day.LocalNow)
            .GroupBy(log =>
                (log.PatientId, Status: log.Status.ToUpperInvariant())))
        {
            countMap[group.Key] = countMap.GetValueOrDefault(group.Key) + group.Count();
        }

        var adherence = linkedPatients
            .Where(patient => HasPermission(patient.Id,
                CaregiverPermission.ViewAdherenceReports))
            .Select(patient =>
            {
                var taken = countMap.GetValueOrDefault((patient.Id, "TAKEN"));
                var missed = countMap.GetValueOrDefault((patient.Id, "MISSED"));
                var total = taken + missed;

                var percentage = total == 0
                    ? 0
                    : Math.Round(
                        (double)taken / total * 100,
                        2);

                return new PatientAdherenceDto
                {
                    PatientId = patient.Id,
                    PatientName = patient.User.Name,
                    TotalDoses = total,
                    TakenDoses = taken,
                    MissedDoses = missed,
                    AdherencePercentage = percentage
                };
            })
            .ToList();

        // Unread notifications for this caregiver
        var unreadNotifications = await _context.Notifications
            .CountAsync(n =>
                n.UserId == userId &&
                !n.IsRead);

        // Recent intake activity logs across linked patients
        var recentLogs = await _context.MedicineLogs
            .AsNoTracking()
            .Include(log => log.Medicine)
            .Include(log => log.Patient)
                .ThenInclude(p => p.User)
            .Where(log => patientIds.Contains(log.PatientId))
            .OrderByDescending(log => log.ScheduledTime)
            .Take(30)
            .ToListAsync();
        recentLogs = recentLogs.Where(log => HasPermission(log.PatientId,
            CaregiverPermission.ViewDoseHistory)).ToList();

        // Final dashboard response
        var dashboard = new CaregiverDashboardDto
        {
            Caregiver = caregiverInfo,
            Patients = patients,
            ActiveEmergencies = activeEmergencies,
            MissedMedicines = missedMedicines,
            TodaySchedules = pendingSchedules,
            PendingMedicines = pendingMedicines,
            RecentLogs = recentLogs,
            Adherence = adherence,
            UnreadNotifications = unreadNotifications
        };

        return Ok(dashboard);
    }

    private sealed record PatientDay(
        string? TimeZoneId,
        DateTime LocalNow,
        DateTime Today,
        DateTime Tomorrow,
        DateTime TodayUtc,
        DateTime TomorrowUtc);
}
