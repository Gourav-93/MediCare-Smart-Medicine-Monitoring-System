using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using mediCare.DTOs;
using MediCare.Data;
using MediCare.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MediCare.Services.Interfaces;

namespace MediCare.Controllers;

[ApiController]
[Route("api/report")]
[Authorize(Roles = "ADMIN,PATIENT,CAREGIVER")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class ReportController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly ITimeZoneConversionService _timeZones;
    private readonly ICaregiverAuthorizationService _authorization;

    public ReportController(
        AppDbContext context,
        ITimeZoneConversionService timeZones,
        ICaregiverAuthorizationService authorization)
    {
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
        return User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;
    }

    private static string EncodeHtml(object? value)
    {
        return HtmlEncoder.Default.Encode(value?.ToString() ?? string.Empty);
    }

    private async Task<bool> CanAccessPatientAsync(int patientId)
    {
        var userId = GetCurrentUserId();
        var role = GetCurrentRole();

        if (userId <= 0 || patientId <= 0)
            return false;

        if (role == "ADMIN")
            return await _context.Patients.AnyAsync(p => p.Id == patientId);

        if (role == "PATIENT")
            return await _context.Patients.AnyAsync(p => p.Id == patientId && p.UserId == userId);

        if (role == "CAREGIVER")
            return await _authorization.CanAccessPatientAsync(userId, role,
                patientId);

        return false;
    }

    // Report today's valid schedule occurrences, including retired schedules
    // whose effective period still covers today's dose.
    private List<string> GetScheduledTimes(
        Medicine medicine,
        DateTime today,
        List<MedicineLog> todayLogs,
        string? timeZoneId)
    {
        if (medicine.IsDeleted || today < medicine.StartDate.Date ||
            today > medicine.EndDate.Date)
            return new List<string>();

        return medicine.MedicineSchedules
            .Where(s => IsEffectiveOccurrence(
                    s, medicine, today, timeZoneId) &&
                CanReportScheduledOccurrence(s, medicine, today.Add(s.Time), todayLogs))
            .OrderBy(s => s.Time)
            .Select(s => s.Time.ToString(@"hh\:mm"))
            .ToList();
    }

    // Validate exact identity before showing a scheduled time. Cancelled
    // occurrences remain in history but are not part of today's routine.
    private static bool CanReportScheduledOccurrence(
        MedicineSchedule schedule, Medicine medicine, DateTime occurrence,
        List<MedicineLog> todayLogs)
    {
        var matches = todayLogs.Where(l => l.ScheduleId == schedule.Id &&
            l.OriginalScheduledTime == occurrence).Take(2).ToList();
        if (matches.Count > 1 || matches.Any(l => l.MedicineId != medicine.Id ||
            l.PatientId != medicine.PatientId))
            return false;

        if (todayLogs.Any(l =>
            (!l.ScheduleId.HasValue || !l.OriginalScheduledTime.HasValue) &&
            (l.ScheduleId == schedule.Id || (!l.ScheduleId.HasValue &&
                l.MedicineId == medicine.Id && l.PatientId == medicine.PatientId)) &&
            (l.OriginalScheduledTime ?? l.ScheduledTime) == occurrence))
            return false;

        return matches.Count == 0 || matches[0].Status is
            "Pending" or "Snoozed" or "Taken" or "Missed";
    }

    // Include future occurrences today for cancellation/identity checks.
    // Broaden by authorized schedule IDs only; these rows are never returned.
    private async Task<List<MedicineLog>> LoadTodayOccurrenceChecksAsync(
        int patientId,
        List<Medicine> medicines,
        DateTime today,
        string? timeZoneId)
    {
        var scheduleIds = medicines.SelectMany(m => m.MedicineSchedules)
            .Select(s => s.Id).Distinct().ToList();
        var tomorrow = today.AddDays(1);
        var todayUtc = _timeZones.ConvertLocalToUtc(today, timeZoneId);
        var tomorrowUtc = _timeZones.ConvertLocalToUtc(tomorrow, timeZoneId);
        return await _context.MedicineLogs.AsNoTracking()
            .Where(l => (l.PatientId == patientId ||
                (l.ScheduleId.HasValue && scheduleIds.Contains(l.ScheduleId.Value))) &&
                ((((l.OriginalScheduledTimeUtc ?? l.ScheduledTimeUtc).HasValue) &&
                  (l.OriginalScheduledTimeUtc ?? l.ScheduledTimeUtc) >= todayUtc &&
                  (l.OriginalScheduledTimeUtc ?? l.ScheduledTimeUtc) < tomorrowUtc) ||
                 (!(l.OriginalScheduledTimeUtc ?? l.ScheduledTimeUtc).HasValue &&
                  (l.OriginalScheduledTime ?? l.ScheduledTime) >= today &&
                  (l.OriginalScheduledTime ?? l.ScheduledTime) < tomorrow)))
            .ToListAsync();
    }

    private bool IsEffectiveOccurrence(
        MedicineSchedule schedule,
        Medicine medicine,
        DateTime today,
        string? timeZoneId)
    {
        if (schedule.MedicineId != medicine.Id ||
            !string.Equals(schedule.Frequency, "Daily", StringComparison.OrdinalIgnoreCase) ||
            schedule.Time < TimeSpan.Zero || schedule.Time >= TimeSpan.FromDays(1) ||
            !schedule.EffectiveFrom.HasValue ||
            (schedule.IsRetired && !schedule.EffectiveUntil.HasValue) ||
            (schedule.EffectiveUntil.HasValue &&
             schedule.EffectiveUntil.Value <= schedule.EffectiveFrom.Value))
            return false;

        var utc = _timeZones.ConvertLocalToUtc(
            today.Add(schedule.Time), timeZoneId);
        return utc >= schedule.EffectiveFrom.Value &&
            (!schedule.EffectiveUntil.HasValue || utc < schedule.EffectiveUntil.Value);
    }

    // Keep historical records, including retired/deleted prescriptions.
    // A snooze changes the displayed time, not the reporting date.
    private IQueryable<MedicineLog> ReportLogs(
        int patientId,
        DateTime sinceDate,
        DateTime localNow,
        DateTime sinceUtc,
        DateTime nowUtc)
    {
        return _context.MedicineLogs.AsNoTracking()
            .Include(l => l.Medicine)
            .Where(l => l.PatientId == patientId &&
                ((((l.OriginalScheduledTimeUtc ?? l.ScheduledTimeUtc).HasValue) &&
                  (l.OriginalScheduledTimeUtc ?? l.ScheduledTimeUtc) >= sinceUtc &&
                  (l.OriginalScheduledTimeUtc ?? l.ScheduledTimeUtc) <= nowUtc) ||
                 (!(l.OriginalScheduledTimeUtc ?? l.ScheduledTimeUtc).HasValue &&
                  (l.OriginalScheduledTime ?? l.ScheduledTime) >= sinceDate &&
                  (l.OriginalScheduledTime ?? l.ScheduledTime) <= localNow)));
    }

    private DateTime OccurrenceUtc(MedicineLog log, string? timeZoneId) =>
        log.OriginalScheduledTimeUtc ?? log.ScheduledTimeUtc ??
        _timeZones.ConvertLocalToUtc(
            log.OriginalScheduledTime ?? log.ScheduledTime, timeZoneId);

    private DateTime ScheduledLocal(MedicineLog log, string? timeZoneId) =>
        log.ScheduledTimeUtc.HasValue
            ? _timeZones.ConvertUtcToLocal(log.ScheduledTimeUtc.Value, timeZoneId)
            : log.ScheduledTime;

    private DateTime? TakenLocal(MedicineLog log, string? timeZoneId) =>
        log.TakenAtUtc.HasValue
            ? _timeZones.ConvertUtcToLocal(log.TakenAtUtc.Value, timeZoneId)
            : log.TakenTime;

    // GET: api/report/patient/{patientId}/data
    [HttpGet("patient/{patientId}/data")]
    public async Task<IActionResult> GetReportData(int patientId, [FromQuery] int days = 30)
    {
        if (GetCurrentUserId() <= 0)
            return Unauthorized();

        if (patientId <= 0)
            return BadRequest("Valid PatientId is required.");

        if (!await CanAccessPatientAsync(patientId))
            return Forbid();

        if (days < 1 || days > 365)
            return BadRequest("Days must be between 1 and 365.");

        Response.Headers["Cache-Control"] = "no-store";

        var patient = await _context.Patients
            .AsNoTracking()
            .Include(p => p.User)
            .FirstOrDefaultAsync(p => p.Id == patientId);

        if (patient == null)
            return NotFound("Patient not found.");

        var localNow = _timeZones.GetLocalNow(patient.TimeZoneId);
        var now = localNow.DateTime;
        var nowUtc = localNow.UtcDateTime;
        var today = now.Date;
        var sinceDate = today.AddDays(1 - days);
        var sinceUtc = _timeZones.ConvertLocalToUtc(
            sinceDate, patient.TimeZoneId);

        var medicines = await _context.Medicines
            .AsNoTracking()
            .Include(m => m.MedicineSchedules)
            .Where(m => m.PatientId == patientId && !m.IsDeleted)
            .ToListAsync();

        var todayLogs = await LoadTodayOccurrenceChecksAsync(
            patientId, medicines, today, patient.TimeZoneId);
        var logs = await ReportLogs(
                patientId, sinceDate, now, sinceUtc, nowUtc)
            .ToListAsync();
        logs = logs
            .OrderByDescending(log => OccurrenceUtc(log, patient.TimeZoneId))
            .ThenByDescending(log => log.Id)
            .ToList();

        var totalDoses = logs.Count(l => l.Status == "Taken" || l.Status == "Missed");
        var taken = logs.Count(l => l.Status == "Taken");
        var missed = logs.Count(l => l.Status == "Missed");
        var adherence = totalDoses == 0 ? 0 : Math.Round((double)taken / totalDoses * 100, 2);

        var report = new MedicalReportDto
        {
            PatientId = patient.Id,
            PatientName = patient.User.Name,
            PatientEmail = patient.User.Email,
            DateOfBirth = patient.DateOfBirth,
            EmergencyContact = patient.EmergencyContact,
            ReportGeneratedAt = now,
            OverallAdherence = adherence,
            TotalDosesRecorded = totalDoses,
            TotalTaken = taken,
            TotalMissed = missed,
            ActiveMedicines = medicines.Select(m => new MedicineItemSummaryDto
            {
                Name = m.Name,
                Dosage = m.Dosage,
                Dose = m.Dose,
                Stock = m.Stock,
                ScheduledTimes = GetScheduledTimes(
                    m, today, todayLogs, patient.TimeZoneId)
            }).ToList(),
            RecentLogs = logs.Select(l => new LogItemSummaryDto
            {
                MedicineName = !string.IsNullOrEmpty(l.MedicineName) ? l.MedicineName : (l.Medicine != null ? l.Medicine.Name : "Medicine"),
                ScheduledTime = ScheduledLocal(l, patient.TimeZoneId),
                TakenTime = TakenLocal(l, patient.TimeZoneId),
                Status = l.Status,
                CancelledAt = l.CancelledAt.HasValue
                    ? DateTime.SpecifyKind(l.CancelledAt.Value, DateTimeKind.Utc)
                    : (DateTime?)null,
                CancellationReason = l.CancellationReason
            }).ToList()
        };

        return Ok(report);
    }

    // GET: api/report/patient/{patientId}/print
    // Returns browser printable HTML formatted document (Print to PDF)
    [HttpGet("patient/{patientId}/print")]
    public async Task<IActionResult> GetPrintableReportHtml(int patientId, [FromQuery] int days = 30)
    {
        if (GetCurrentUserId() <= 0)
            return Unauthorized();

        if (patientId <= 0)
            return BadRequest("Valid PatientId is required.");

        if (!await CanAccessPatientAsync(patientId))
            return Forbid();

        if (days < 1 || days > 365)
            return BadRequest("Days must be between 1 and 365.");

        Response.Headers["Cache-Control"] = "no-store";

        var patient = await _context.Patients
            .AsNoTracking()
            .Include(p => p.User)
            .FirstOrDefaultAsync(p => p.Id == patientId);

        if (patient == null)
            return NotFound("Patient not found.");

        var localNow = _timeZones.GetLocalNow(patient.TimeZoneId);
        var now = localNow.DateTime;
        var nowUtc = localNow.UtcDateTime;
        var today = now.Date;
        var sinceDate = today.AddDays(1 - days);
        var sinceUtc = _timeZones.ConvertLocalToUtc(
            sinceDate, patient.TimeZoneId);

        var medicines = await _context.Medicines
            .AsNoTracking()
            .Include(m => m.MedicineSchedules)
            .Where(m => m.PatientId == patientId && !m.IsDeleted)
            .ToListAsync();

        var todayLogs = await LoadTodayOccurrenceChecksAsync(
            patientId, medicines, today, patient.TimeZoneId);
        var logs = await ReportLogs(
                patientId, sinceDate, now, sinceUtc, nowUtc)
            .ToListAsync();
        logs = logs
            .OrderByDescending(log => OccurrenceUtc(log, patient.TimeZoneId))
            .ThenByDescending(log => log.Id)
            .ToList();

        var totalDoses = logs.Count(l => l.Status == "Taken" || l.Status == "Missed");
        var taken = logs.Count(l => l.Status == "Taken");
        var missed = logs.Count(l => l.Status == "Missed");
        var adherence = totalDoses == 0 ? 0 : Math.Round((double)taken / totalDoses * 100, 2);

        var sb = new StringBuilder();
        sb.Append($@"<!DOCTYPE html>
<html>
<head>
    <meta charset='utf-8'/>
    <title>MediCare Compliance Report - {EncodeHtml(patient.User.Name)}</title>
    <link rel='stylesheet' href='/css/pages/printable-api-report.css'>
    <script src='/js/printable-api-report.js' defer></script>
</head>
<body>
    <div class='no-print align-right'>
        <button class='print-btn' id='printReportButton' type='button'>Print / Download PDF</button>
    </div>
    <div class='header'>
        <div>
            <h1 class='title'>MediCare Smart Health Report</h1>
            <div class='meta'>Patient: <strong>{EncodeHtml(patient.User.Name)}</strong> ({EncodeHtml(patient.User.Email)}) | Emergency Contact: {EncodeHtml(patient.EmergencyContact)}</div>
        </div>
        <div class='align-right'>
            <div class='badge'>Period: Last {days} Days</div>
            <div class='meta'>Generated: {now:dd MMM yyyy, hh:mm tt} ({EncodeHtml(patient.TimeZoneId ?? "legacy timezone")})</div>
        </div>
    </div>

    <div class='stats-grid'>
        <div class='stat-card'><div class='stat-val'>{adherence}%</div><div class='stat-lbl'>Adherence Rate</div></div>
        <div class='stat-card'><div class='stat-val'>{totalDoses}</div><div class='stat-lbl'>Finalized Doses</div></div>
        <div class='stat-card'><div class='stat-val stat-val-taken'>{taken}</div><div class='stat-lbl'>Doses Taken</div></div>
        <div class='stat-card'><div class='stat-val stat-val-missed'>{missed}</div><div class='stat-lbl'>Doses Missed</div></div>
    </div>

    <h3 class='medicines-heading'>Active Prescribed Medications</h3>
    <table>
        <thead>
            <tr><th>Medicine</th><th>Dosage</th><th>Dose Qty</th><th>Remaining Stock</th><th>Today’s Scheduled Times</th></tr>
        </thead>
        <tbody>");

        foreach (var m in medicines)
        {
            var times = string.Join(", ", GetScheduledTimes(
                m, today, todayLogs, patient.TimeZoneId));
            sb.Append($@"<tr>
                <td><strong>{EncodeHtml(m.Name)}</strong></td>
                <td>{EncodeHtml(m.Dosage)}</td>
                <td>{EncodeHtml(m.Dose)}</td>
                <td>{m.Stock}</td>
                <td>{(string.IsNullOrEmpty(times) ? "None" : times)}</td>
            </tr>");
        }

        sb.Append(@"</tbody></table>

    <h3 class='history-heading'>Recent Medication Intake Logs (up to 40)</h3>
    <p class='history-note'>Cancelled doses are retained for history and excluded from adherence and finalized dose totals.</p>
    <table>
        <thead>
            <tr><th>Scheduled Time</th><th>Medicine</th><th>Recorded Status</th><th>Actual Taken Time</th><th>Cancelled At (UTC)</th><th>Cancellation Reason</th></tr>
        </thead>
        <tbody>");

        foreach (var l in logs.Take(40))
        {
            var cls = l.Status switch
            {
                "Taken" => "status-taken",
                "Missed" => "status-missed",
                "Cancelled" => "status-cancelled",
                _ => "status-pending"
            };
            var scheduledLocal = ScheduledLocal(l, patient.TimeZoneId);
            var takenLocal = TakenLocal(l, patient.TimeZoneId);
            var takenStr = takenLocal.HasValue
                ? takenLocal.Value.ToString("dd MMM yyyy, hh:mm tt") : "-";
            var medName = !string.IsNullOrEmpty(l.MedicineName) ? l.MedicineName : (l.Medicine != null ? l.Medicine.Name : "Medicine");
            var cancelledAtStr = l.Status == "Cancelled" && l.CancelledAt.HasValue
                ? l.CancelledAt.Value.ToString("dd MMM yyyy, HH:mm") : "-";
            var cancellationReason = l.Status == "Cancelled" &&
                !string.IsNullOrWhiteSpace(l.CancellationReason)
                ? l.CancellationReason : "-";
            sb.Append($@"<tr>
                <td>{scheduledLocal:dd MMM yyyy, hh:mm tt}</td>
                <td><strong>{EncodeHtml(medName)}</strong></td>
                <td class='{cls}'>{EncodeHtml(l.Status)}</td>
                <td>{takenStr}</td>
                <td>{EncodeHtml(cancelledAtStr)}</td>
                <td>{EncodeHtml(cancellationReason)}</td>
            </tr>");
        }

        sb.Append(@"</tbody></table>
    <div class='report-footer'>
        This document is an automated electronic adherence dossier generated by MediCare Smart Health System.
    </div>
</body>
</html>");

        return Content(sb.ToString(), "text/html", Encoding.UTF8);
    }
}
