using System.Security.Claims;
using MediCare.Data;
using MediCare.DTOs;
using MediCare.Models;
using MediCare.Services;
using MediCare.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MediCare.Controllers;

[ApiController]
[Route("api/health-vitals")]
[Authorize(Roles = "ADMIN,PATIENT,CAREGIVER")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HealthVitalController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly ICaregiverAuthorizationService _authorization;
    private readonly TimeProvider _timeProvider;
    public HealthVitalController(AppDbContext context,
        ICaregiverAuthorizationService authorization, TimeProvider timeProvider)
    { _context = context; _authorization = authorization; _timeProvider = timeProvider; }

    private int UserId() => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier),
        out var id) ? id : 0;
    private string Role() => User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;
    private async Task<bool> CanAccess(int patientId)
    {
        var userId = UserId(); var role = Role();
        if (userId <= 0 || patientId <= 0) return false;
        if (role == "ADMIN") return await _context.Patients.AsNoTracking()
            .AnyAsync(patient => patient.Id == patientId);
        return await _authorization.CanAccessPatientAsync(userId, role, patientId);
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int patientId,
        [FromQuery] DateTime? fromUtc, [FromQuery] DateTime? toUtc,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
    {
        if (!await CanAccess(patientId)) return Forbid();
        if (page <= 0 || pageSize is < 1 or > 100) return BadRequest("Invalid page values.");
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        if ((fromUtc.HasValue && fromUtc.Value.Kind != DateTimeKind.Utc) ||
            (toUtc.HasValue && toUtc.Value.Kind != DateTimeKind.Utc))
            return BadRequest("Vital range timestamps must include a UTC offset.");
        var from = fromUtc ?? now.AddDays(-90);
        var to = toUtc ?? now;
        if (from > to || to - from > TimeSpan.FromDays(3660))
            return BadRequest("The requested vital date range is invalid or too large.");
        var query = _context.HealthVitals.AsNoTracking().Where(item =>
            item.PatientId == patientId && !item.IsDeleted &&
            item.MeasuredAtUtc >= from && item.MeasuredAtUtc <= to);
        var total = await query.CountAsync();
        var items = await query.OrderByDescending(item => item.MeasuredAtUtc)
            .ThenByDescending(item => item.Id).Skip((page - 1) * pageSize)
            .Take(pageSize).ToListAsync();
        return Ok(new { items, total, page, pageSize, fromUtc = from, toUtc = to });
    }

    [HttpGet("trends")]
    public async Task<IActionResult> Trends([FromQuery] int patientId,
        [FromQuery] int days = 30)
    {
        if (days is < 1 or > 365) return BadRequest("Trend range must be 1 to 365 days.");
        if (!await CanAccess(patientId)) return Forbid();
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var from = now.AddDays(-days);
        var points = await _context.HealthVitals.AsNoTracking().Where(item =>
            item.PatientId == patientId && !item.IsDeleted &&
            item.MeasuredAtUtc >= from && item.MeasuredAtUtc <= now)
            .OrderBy(item => item.MeasuredAtUtc).Select(item => new
            {
                item.Id, item.MeasuredAtUtc, item.Systolic, item.Diastolic,
                item.HeartRate, item.TemperatureCelsius, item.OxygenSaturation,
                item.BloodGlucoseMgDl, item.WeightKg
            }).Take(2000).ToListAsync();
        return Ok(new { patientId, days, points });
    }

    [HttpPost]
    public async Task<IActionResult> Create(HealthVitalDto dto)
    {
        if (!await CanAccess(dto.PatientId)) return Forbid();
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        try { HealthVitalPolicy.Validate(dto, now); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
        var item = Map(dto, new HealthVital
        {
            PatientId = dto.PatientId, RecordedByUserId = UserId(), CreatedAtUtc = now
        });
        _context.HealthVitals.Add(item);
        await _context.SaveChangesAsync();
        return CreatedAtAction(nameof(List), new { patientId = item.PatientId }, item);
    }

    [HttpPut("{id:long}")]
    public async Task<IActionResult> Update(long id, HealthVitalDto dto)
    {
        var item = await _context.HealthVitals.FirstOrDefaultAsync(value =>
            value.Id == id && !value.IsDeleted);
        if (item == null) return NotFound();
        if (!await CanAccess(item.PatientId)) return Forbid();
        if (!dto.Version.HasValue || dto.Version != item.Version)
            return Conflict(new { message = "Vital record changed. Refresh and try again." });
        dto.PatientId = item.PatientId;
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        try { HealthVitalPolicy.Validate(dto, now); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
        Map(dto, item); item.UpdatedAtUtc = now; item.Version++;
        await _context.SaveChangesAsync();
        return Ok(item);
    }

    [HttpDelete("{id:long}")]
    public async Task<IActionResult> Delete(long id, [FromQuery] long version)
    {
        var item = await _context.HealthVitals.FirstOrDefaultAsync(value =>
            value.Id == id && !value.IsDeleted);
        if (item == null) return NotFound();
        if (!await CanAccess(item.PatientId)) return Forbid();
        if (version < 0 || version != item.Version)
            return Conflict(new { message = "Vital record changed. Refresh and try again." });
        item.IsDeleted = true; item.UpdatedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
        item.Version++; await _context.SaveChangesAsync(); return NoContent();
    }

    private static HealthVital Map(HealthVitalDto dto, HealthVital item)
    {
        item.MeasuredAtUtc = dto.MeasuredAtUtc;
        item.Systolic = dto.Systolic; item.Diastolic = dto.Diastolic;
        item.HeartRate = dto.HeartRate; item.TemperatureCelsius = dto.TemperatureCelsius;
        item.OxygenSaturation = dto.OxygenSaturation;
        item.BloodGlucoseMgDl = dto.BloodGlucoseMgDl; item.WeightKg = dto.WeightKg;
        item.Notes = string.IsNullOrWhiteSpace(dto.Notes) ? null : dto.Notes.Trim();
        return item;
    }
}
