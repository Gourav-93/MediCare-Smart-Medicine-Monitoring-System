using System.Security.Claims;
using MediCare.Data;
using MediCare.DTOs;
using MediCare.Models;
using MediCare.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace MediCare.Controllers;

[ApiController]
[Route("api/prescription")]
[Authorize(Roles = "ADMIN,PATIENT,CAREGIVER")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PrescriptionController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly IPrescriptionDocumentStore _store;
    private readonly ICaregiverAuthorizationService _authorization;
    private readonly TimeProvider _timeProvider;

    public PrescriptionController(AppDbContext context,
        IPrescriptionDocumentStore store,
        ICaregiverAuthorizationService authorization,
        TimeProvider timeProvider)
    {
        _context = context;
        _store = store;
        _authorization = authorization;
        _timeProvider = timeProvider;
    }

    private int UserId() => int.TryParse(User.FindFirstValue(
        ClaimTypes.NameIdentifier), out var id) ? id : 0;
    private string Role() => User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;

    private async Task<bool> CanAccess(int patientId)
    {
        var userId = UserId();
        var role = Role();
        if (userId <= 0 || patientId <= 0) return false;
        if (role == "ADMIN") return await _context.Patients.AsNoTracking()
            .AnyAsync(patient => patient.Id == patientId);
        return await _authorization.CanAccessPatientAsync(userId, role, patientId);
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int patientId,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        if (page <= 0 || pageSize is < 1 or > 100) return BadRequest("Invalid page values.");
        if (!await CanAccess(patientId))
            return Forbid();
        var query = _context.Prescriptions.AsNoTracking()
            .Where(item => item.PatientId == patientId && !item.IsDeleted);
        var total = await query.CountAsync();
        var items = await query.OrderByDescending(item => item.PrescriptionDate)
            .ThenByDescending(item => item.Id).Skip((page - 1) * pageSize)
            .Take(pageSize).Select(item => new
            {
                item.Id, item.PatientId, item.Title, item.PrescriberName,
                item.PrescriptionDate, item.Notes, item.OriginalFileName,
                item.ContentType, item.SizeBytes, item.CreatedAtUtc, item.Version
            }).ToListAsync();
        return Ok(new { items, total, page, pageSize });
    }

    [HttpPost]
    [EnableRateLimiting("DocumentUploadPolicy")]
    [RequestSizeLimit(10_600_000)]
    public async Task<IActionResult> Create([FromForm] CreatePrescriptionDto dto,
        CancellationToken cancellationToken)
    {
        var userId = UserId();
        if (userId <= 0) return Unauthorized();
        if (!await CanAccess(dto.PatientId)) return Forbid();
        if (dto.PrescriptionDate == default || dto.PrescriptionDate.Date >
            _timeProvider.GetUtcNow().UtcDateTime.Date.AddDays(1))
            return BadRequest("A valid prescription date is required.");
        if (dto.Document == null || dto.Document.Length <= 0 ||
            dto.Document.Length > _store.MaximumUploadBytes)
            return BadRequest("A valid prescription document is required.");

        StoredPrescriptionDocument stored;
        try
        {
            await using var stream = dto.Document.OpenReadStream();
            stored = await _store.SaveAsync(stream, dto.Document.Length,
                cancellationToken);
        }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }

        var originalName = Path.GetFileName(dto.Document.FileName ?? "prescription")
            .Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();
        if (originalName.Length == 0) originalName = "prescription";
        if (originalName.Length > 200) originalName = originalName[..200];
        var item = new Prescription
        {
            PatientId = dto.PatientId,
            Title = dto.Title.Trim(),
            PrescriberName = string.IsNullOrWhiteSpace(dto.PrescriberName)
                ? null : dto.PrescriberName.Trim(),
            PrescriptionDate = dto.PrescriptionDate.Date,
            Notes = string.IsNullOrWhiteSpace(dto.Notes) ? null : dto.Notes.Trim(),
            StorageKey = stored.StorageKey,
            OriginalFileName = originalName,
            ContentType = stored.ContentType,
            SizeBytes = stored.SizeBytes,
            Sha256 = stored.Sha256,
            CreatedByUserId = userId,
            CreatedAtUtc = _timeProvider.GetUtcNow().UtcDateTime
        };
        try
        {
            _context.Prescriptions.Add(item);
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            await _store.DeleteAsync(stored.StorageKey, cancellationToken);
            throw;
        }
        return CreatedAtAction(nameof(Download), new { id = item.Id },
            new { item.Id, item.PatientId, item.Title, item.PrescriptionDate,
                item.OriginalFileName, item.ContentType, item.SizeBytes, item.Version });
    }

    [HttpGet("{id:long}/document")]
    public async Task<IActionResult> Download(long id,
        CancellationToken cancellationToken)
    {
        var item = await _context.Prescriptions.AsNoTracking()
            .FirstOrDefaultAsync(value => value.Id == id && !value.IsDeleted,
                cancellationToken);
        if (item == null) return NotFound();
        if (!await CanAccess(item.PatientId)) return Forbid();
        var stream = await _store.OpenReadAsync(item.StorageKey, cancellationToken);
        if (stream == null) return NotFound(new { message = "Prescription document is unavailable." });
        return File(stream, item.ContentType, item.OriginalFileName,
            enableRangeProcessing: true);
    }

    [HttpPut("{id:long}")]
    public async Task<IActionResult> Update(long id, UpdatePrescriptionDto dto)
    {
        var item = await _context.Prescriptions.FirstOrDefaultAsync(value =>
            value.Id == id && !value.IsDeleted);
        if (item == null) return NotFound();
        if (!await CanAccess(item.PatientId)) return Forbid();
        if (item.Version != dto.Version) return Conflict(new { message = "Prescription changed. Refresh and try again." });
        if (dto.PrescriptionDate == default || dto.PrescriptionDate.Date >
            _timeProvider.GetUtcNow().UtcDateTime.Date.AddDays(1))
            return BadRequest("A valid prescription date is required.");
        item.Title = dto.Title.Trim();
        item.PrescriberName = string.IsNullOrWhiteSpace(dto.PrescriberName) ? null : dto.PrescriberName.Trim();
        item.Notes = string.IsNullOrWhiteSpace(dto.Notes) ? null : dto.Notes.Trim();
        item.PrescriptionDate = dto.PrescriptionDate.Date;
        item.Version++;
        await _context.SaveChangesAsync();
        return Ok(new { item.Id, item.Title, item.PrescriberName,
            item.PrescriptionDate, item.Notes, item.Version });
    }

    [HttpDelete("{id:long}")]
    public async Task<IActionResult> Delete(long id, [FromQuery] long version)
    {
        var item = await _context.Prescriptions.FirstOrDefaultAsync(value =>
            value.Id == id && !value.IsDeleted);
        if (item == null) return NotFound();
        if (!await CanAccess(item.PatientId)) return Forbid();
        if (version < 0 || item.Version != version) return Conflict(new { message = "Prescription changed. Refresh and try again." });
        item.IsDeleted = true;
        item.DeletedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
        item.Version++;
        await _context.SaveChangesAsync();
        return NoContent();
    }
}
