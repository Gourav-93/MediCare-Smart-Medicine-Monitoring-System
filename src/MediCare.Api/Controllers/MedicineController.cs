using System.Security.Claims;
using MediCare.Data;
using MediCare.DTOs;
using MediCare.Services.Interfaces;
using MediCare.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;

namespace MediCare.Controllers;

[ApiController]
[Route("api/medicine")]
[Authorize(Roles = "ADMIN,PATIENT,CAREGIVER")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class MedicineController : ControllerBase
{
    private readonly IMedicineService _service;
    private readonly AppDbContext _context;
    private readonly ICaregiverAuthorizationService _authorization;
    private readonly TimeProvider _timeProvider;

    public MedicineController(
        IMedicineService service,
        AppDbContext context,
        ICaregiverAuthorizationService authorization,
        TimeProvider timeProvider)
    {
        _service = service;
        _context = context;
        _authorization = authorization;
        _timeProvider = timeProvider;
    }

    private int GetCurrentUserId()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        if (int.TryParse(userId, out var id) && id > 0)
        {
            return id;
        }

        return 0;
    }

    private string GetCurrentRole()
    {
        return User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;
    }

    // Check whether the current user is allowed to access a patient.
    private async Task<bool> CanAccessPatientAsync(int patientId)
    {
        var currentUserId = GetCurrentUserId();
        var role = GetCurrentRole();

        if (patientId <= 0 || currentUserId <= 0)
        {
            return false;
        }

        // ADMIN can access every patient.
        if (role == "ADMIN")
        {
            return await _context.Patients
                .AnyAsync(p => p.Id == patientId);
        }

        // PATIENT can access only his own patient record.
        if (role == "PATIENT")
        {
            return await _context.Patients
                .AnyAsync(p =>
                    p.Id == patientId &&
                    p.UserId == currentUserId);
        }

        if (role == "CAREGIVER")
            return await _authorization.CanAccessPatientAsync(
                currentUserId, role, patientId);

        return false;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        var currentUserId = GetCurrentUserId();
        var role = GetCurrentRole();

        if (currentUserId <= 0)
            return Unauthorized();

        if (role == "ADMIN")
        {
            var allMedicines = await _service.GetAllAsync();
            return Ok(allMedicines);
        }

        if (role == "PATIENT")
        {
            var patient = await _context.Patients.AsNoTracking()
                .FirstOrDefaultAsync(p => p.UserId == currentUserId);

            if (patient == null)
            {
                return NotFound("Patient profile not found.");
            }

            var medicines = await _context.Medicines.AsNoTracking()
                .Where(m => m.PatientId == patient.Id && !m.IsDeleted)
                .ToListAsync();

            return Ok(medicines);
        }

        if (role == "CAREGIVER")
        {
            var caregiver = await _context.Caregivers.AsNoTracking()
                .FirstOrDefaultAsync(c => c.UserId == currentUserId);

            if (caregiver == null)
            {
                return NotFound("Caregiver profile not found.");
            }

            var medicines = await _context.Medicines.AsNoTracking()
                .Where(m => !m.IsDeleted && _context.CaregiverPatients
                    .Any(cp =>
                        cp.CaregiverId == caregiver.Id &&
                        cp.PatientId == m.PatientId &&
                        cp.Status == "APPROVED"))
                .ToListAsync();

            return Ok(medicines);
        }

        return Forbid();
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetById(int id)
    {
        if (GetCurrentUserId() <= 0)
            return Unauthorized();

        if (id <= 0)
            return BadRequest("A valid medicine ID is required.");
        var medicine = await _service.GetByIdAsync(id);

        if (medicine == null)
        {
            return NotFound("Medicine not found.");
        }

        if (!await CanAccessPatientAsync(medicine.PatientId))
        {
            return Forbid();
        }

        return Ok(medicine);
    }

    [HttpPost]
    public async Task<IActionResult> Add(MedicineDto dto)
    {
        if (dto == null)
            return BadRequest("Medicine details are required.");
        var role = GetCurrentRole();
        var currentUserId = GetCurrentUserId();

        if (currentUserId <= 0)
            return Unauthorized();

        if (role == "PATIENT")
        {
            var patient = await _context.Patients.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == currentUserId);
            if (patient == null)
            {
                return NotFound("Patient profile not found.");
            }
            dto.PatientId = patient.Id;
        }

        if (dto.PatientId <= 0)
        {
            return BadRequest("Valid PatientId is required.");
        }

        if (!await CanAccessPatientAsync(dto.PatientId))
        {
            return Forbid();
        }

        // Require explicit prescription dates rather than inventing a duration.
        if (dto.StartDate == default || dto.EndDate == default ||
            dto.EndDate.Date < dto.StartDate.Date)
            return BadRequest("Valid start and end dates are required; end date cannot precede start date.");

        if (dto.Dose <= 0 || dto.Stock < 0)
            return BadRequest("Dose must be positive and stock cannot be negative.");

        try
        {
            var medicine = await _service.AddAsync(dto);

            return Ok(medicine);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    [HttpPut("{id}")]
    public async Task<IActionResult> Update(
        int id,
        MedicineDto dto)
    {
        if (GetCurrentUserId() <= 0)
            return Unauthorized();

        if (id <= 0)
            return BadRequest("A valid medicine ID is required.");

        if (dto == null)
            return BadRequest("Medicine details are required.");

        var medicine = await _service.GetByIdAsync(id);
        if (medicine == null)
            return NotFound("Medicine not found.");

        if (!await CanAccessPatientAsync(medicine.PatientId))
            return Forbid();

        if (dto.PatientId == 0)
            dto.PatientId = medicine.PatientId;

        if (dto.PatientId != medicine.PatientId)
            return BadRequest("An existing medicine cannot be transferred to another patient.");

        if (dto.Stock != medicine.Stock)
            return BadRequest("Use the stock adjustment operation to change inventory.");

        // The client must send the version originally loaded with the edit form.
        if (!dto.Version.HasValue || dto.Version.Value < 0 ||
            dto.Version.Value == long.MaxValue)
        {
            return BadRequest(new
            {
                message = "A valid medicine version is required. Refresh the medicine details."
            });
        }

        if (dto.Version.Value != medicine.Version)
        {
            return Conflict(new
            {
                message = "Medicine details or stock changed. Refresh and try again."
            });
        }

        // Preserve the client version; service and repository recheck it.
        // Preserve existing dates when omitted on update.
        if (dto.StartDate == default)
            dto.StartDate = medicine.StartDate;
        if (dto.EndDate == default)
            dto.EndDate = medicine.EndDate;

        if (dto.StartDate == default || dto.EndDate == default ||
            dto.EndDate.Date < dto.StartDate.Date)
            return BadRequest("Invalid medicine date range.");

        if (dto.Dose <= 0 || dto.Stock < 0)
            return BadRequest("Dose must be positive and stock cannot be negative.");

        try
        {
            var updatedMedicine =
                await _service.UpdateAsync(id, dto);

            if (updatedMedicine == null)
            {
                return NotFound("Medicine not found.");
            }

            return Ok(updatedMedicine);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { message = "Medicine details or stock changed. Refresh and try again." });
        }
        catch (InvalidOperationException ex) when (ex.Message == "Medicine not found or has been deleted.")
        {
            return NotFound("Medicine not found.");
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // A prescription with history gets a new medicine identity. The old identity
    // remains available to reports and intake history.
    [HttpPost("{id:int}/replacement")]
    public async Task<IActionResult> ReplacePrescription(int id, MedicineDto dto)
    {
        var actorId = GetCurrentUserId();
        if (actorId <= 0) return Unauthorized();
        if (id <= 0 || dto == null) return BadRequest("Valid medicine details are required.");
        if (!dto.Version.HasValue || dto.Version.Value < 0 || dto.Version.Value == long.MaxValue)
            return BadRequest("Refresh the medicine before replacing its prescription.");
        if (string.IsNullOrWhiteSpace(dto.Name) || string.IsNullOrWhiteSpace(dto.Dosage) ||
            dto.Dose <= 0 || dto.StartDate == default || dto.EndDate.Date < dto.StartDate.Date ||
            dto.Stock < 0 || string.IsNullOrWhiteSpace(dto.MealTiming))
            return BadRequest("A valid name, dosage, dose, stock and date range are required.");

        var current = await _context.Medicines.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == id && !m.IsDeleted);
        if (current == null) return NotFound("Medicine not found.");
        if (!await CanAccessPatientAsync(current.PatientId)) return Forbid();
        if (dto.PatientId != 0 && dto.PatientId != current.PatientId)
            return BadRequest("A prescription cannot be transferred to another patient.");
        if (dto.Stock != current.Stock)
            return BadRequest("Use the stock adjustment operation to change inventory.");

        await using var transaction = await _context.Database.BeginTransactionAsync();
        // This is the same parent-row locking protocol used by schedule and intake mutations.
        var locked = await _context.Database.SqlQuery<int>($"""
            SELECT Id AS Value FROM Medicines WHERE Id = {id} AND IsDeleted = 0 FOR UPDATE
            """).ToListAsync();
        if (locked.Count != 1) return Conflict(new { message = "Medicine changed. Refresh and try again." });
        current = await _context.Medicines.AsNoTracking().SingleAsync(m => m.Id == id);
        if (current.Version != dto.Version.Value || current.Stock != dto.Stock)
            return Conflict(new { message = "Medicine details or stock changed. Refresh and try again." });

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var uncertainLogs = await _context.MedicineLogs.AsNoTracking().AnyAsync(l =>
            l.MedicineId == id && l.TakenTime == null &&
            (l.Status == "Pending" || l.Status == "Snoozed") &&
            !l.OriginalScheduledTimeUtc.HasValue);
        if (uncertainLogs)
            return Conflict(new { message = "Some pending doses have no reliable time. Resolve them before replacing this prescription." });

        var activeSchedules = await _context.MedicineSchedules.AsNoTracking()
            .Where(s => s.MedicineId == id && !s.IsRetired).ToListAsync();
        if (activeSchedules.GroupBy(s => s.Time).Any(group => group.Count() > 1))
            return Conflict(new { message = "Duplicate active schedules need review before replacing this prescription." });
        var replacement = new Medicine
        {
            PatientId = current.PatientId, Name = dto.Name.Trim(), Dosage = dto.Dosage.Trim(),
            Dose = dto.Dose, Stock = current.Stock, RefillThreshold = current.RefillThreshold,
            ExpiryDate = dto.ExpiryDate ?? current.ExpiryDate, StartDate = dto.StartDate.Date,
            EndDate = dto.EndDate.Date, MealTimeing = dto.MealTiming,
            Version = 0
        };
        _context.Medicines.Add(replacement);
        await _context.SaveChangesAsync();
        if (current.Stock > 0)
            _context.MedicineStockTransactions.Add(new MedicineStockTransaction
            {
                MedicineId = replacement.Id, PatientId = current.PatientId,
                ActorUserId = actorId, QuantityDelta = current.Stock,
                BalanceAfter = current.Stock, Type = "PrescriptionTransferIn",
                Reason = $"Inventory carried from medicine {id} during prescription replacement",
                IdempotencyKey = $"prescription-replacement-{id}-{dto.Version.Value}",
                ExpiryDate = replacement.ExpiryDate, OccurredAtUtc = now
            });

        var retired = await _context.MedicineSchedules
            .Where(s => s.MedicineId == id && !s.IsRetired)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.IsRetired, true)
                .SetProperty(s => s.RetiredAt, (DateTime?)now)
                .SetProperty(s => s.EffectiveUntil, (DateTime?)now));
        if (retired != activeSchedules.Count)
            return Conflict(new { message = "Schedules changed. Refresh and try again." });

        foreach (var schedule in activeSchedules)
            _context.MedicineSchedules.Add(new MedicineSchedule
            {
                MedicineId = replacement.Id, Time = schedule.Time,
                Frequency = schedule.Frequency, WeekdaysMask = schedule.WeekdaysMask,
                IntervalDays = schedule.IntervalDays,
                RecurrenceAnchorDate = schedule.RecurrenceAnchorDate,
                SpecificDate = schedule.SpecificDate, CourseStartDate = schedule.CourseStartDate,
                CourseEndDate = schedule.CourseEndDate,
                IsPaused = schedule.IsPaused, PausedAtUtc = schedule.PausedAtUtc,
                CreatedAt = now,
                EffectiveFrom = schedule.EffectiveFrom.HasValue && schedule.EffectiveFrom.Value > now
                    ? schedule.EffectiveFrom : now
            });

        await _context.MedicineLogs.Where(l => l.MedicineId == id && l.TakenTime == null &&
                (l.Status == "Pending" || l.Status == "Snoozed") &&
                l.OriginalScheduledTimeUtc >= now)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(l => l.Status, "Cancelled")
                .SetProperty(l => l.CancelledAt, (DateTime?)now)
                .SetProperty(l => l.CancellationReason, "PrescriptionReplaced"));

        var changed = await _context.Medicines.Where(m => m.Id == id && !m.IsDeleted &&
                m.Version == dto.Version.Value && m.Stock == dto.Stock)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(m => m.IsDeleted, true)
                .SetProperty(m => m.DeletedAt, (DateTime?)now)
                .SetProperty(m => m.Version, m => m.Version + 1));
        if (changed != 1)
            return Conflict(new { message = "Medicine changed. Refresh and try again." });

        await _context.SaveChangesAsync();
        await transaction.CommitAsync();
        return Ok(replacement);
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id)
    {
        if (GetCurrentUserId() <= 0)
            return Unauthorized();

        if (id <= 0)
            return BadRequest("A valid medicine ID is required.");
        var medicine = await _service.GetByIdAsync(id);

        if (medicine == null)
        {
            return NotFound("Medicine not found.");
        }

        if (!await CanAccessPatientAsync(medicine.PatientId))
        {
            return Forbid();
        }

        try
        {
            var deleted = await _service.DeleteAsync(id);
            if (!deleted)
                return NotFound("Medicine not found.");

            return Ok("Medicine deleted successfully.");
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { message = "Medicine changed or was deleted. Refresh and try again." });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    [HttpGet("{id:int}/stock-transactions")]
    public async Task<IActionResult> GetStockTransactions(int id,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 25)
    {
        if (GetCurrentUserId() <= 0) return Unauthorized();
        if (id <= 0 || page <= 0 || pageSize is < 1 or > 100)
            return BadRequest("Valid medicine, page and page size values are required.");
        var medicine = await _context.Medicines.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == id && !item.IsDeleted);
        if (medicine == null) return NotFound("Medicine not found.");
        if (!await CanAccessPatientAsync(medicine.PatientId)) return Forbid();

        var query = _context.MedicineStockTransactions.AsNoTracking()
            .Where(item => item.MedicineId == id &&
                item.PatientId == medicine.PatientId);
        var total = await query.CountAsync();
        var items = await query.OrderByDescending(item => item.OccurredAtUtc)
            .ThenByDescending(item => item.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
        return Ok(new { items, page, pageSize, total });
    }

    [HttpPost("{id:int}/stock-adjustments")]
    public async Task<IActionResult> AdjustStock(int id,
        MedicineStockAdjustmentDto dto)
    {
        var actorUserId = GetCurrentUserId();
        if (actorUserId <= 0) return Unauthorized();
        if (id <= 0) return BadRequest("A valid medicine ID is required.");
        if (dto.QuantityDelta == 0)
            return BadRequest("Stock adjustment must not be zero.");
        var reason = dto.Reason?.Trim() ?? string.Empty;
        var idempotencyKey = dto.IdempotencyKey?.Trim() ?? string.Empty;
        if (reason.Length is < 2 or > 200 || idempotencyKey.Length is < 8 or > 80)
            return BadRequest("A reason and valid idempotency key are required.");

        var medicine = await _context.Medicines.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == id && !item.IsDeleted);
        if (medicine == null) return NotFound("Medicine not found.");
        if (!await CanAccessPatientAsync(medicine.PatientId)) return Forbid();

        await using var transaction = await _context.Database.BeginTransactionAsync();
        var existing = await _context.MedicineStockTransactions.AsNoTracking()
            .FirstOrDefaultAsync(item => item.PatientId == medicine.PatientId &&
                item.IdempotencyKey == idempotencyKey);
        if (existing != null)
        {
            if (existing.MedicineId != id)
                return Conflict(new { message = "The idempotency key was already used for another medicine." });
            return Ok(existing);
        }

        var update = _context.Medicines.Where(item => item.Id == id &&
            item.PatientId == medicine.PatientId && !item.IsDeleted &&
            item.Version == dto.Version && item.Version < long.MaxValue);
        update = dto.QuantityDelta > 0
            ? update.Where(item => item.Stock <= int.MaxValue - dto.QuantityDelta)
            : update.Where(item => item.Stock >= -dto.QuantityDelta);
        var changed = await update.ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.Stock,
                item => item.Stock + dto.QuantityDelta)
            .SetProperty(item => item.ExpiryDate,
                dto.ExpiryDate.HasValue ? dto.ExpiryDate.Value.Date : medicine.ExpiryDate)
            .SetProperty(item => item.Version, item => item.Version + 1));
        if (changed != 1)
            return Conflict(new { message = "Stock changed or the adjustment would create an invalid balance. Refresh and try again." });

        var balance = await _context.Medicines.AsNoTracking()
            .Where(item => item.Id == id)
            .Select(item => item.Stock).SingleAsync();
        var entry = new MedicineStockTransaction
        {
            MedicineId = id,
            PatientId = medicine.PatientId,
            ActorUserId = actorUserId,
            QuantityDelta = dto.QuantityDelta,
            BalanceAfter = balance,
            Type = dto.QuantityDelta > 0 ? "AdjustmentIn" : "AdjustmentOut",
            Reason = reason,
            IdempotencyKey = idempotencyKey,
            ExpiryDate = dto.ExpiryDate?.Date ?? medicine.ExpiryDate,
            OccurredAtUtc = _timeProvider.GetUtcNow().UtcDateTime
        };
        _context.MedicineStockTransactions.Add(entry);
        try
        {
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        catch (DbUpdateException ex) when
            (ex.InnerException is MySqlException { Number: 1062 })
        {
            await transaction.RollbackAsync();
            _context.Entry(entry).State = EntityState.Detached;
            var replay = await _context.MedicineStockTransactions.AsNoTracking()
                .FirstOrDefaultAsync(item => item.PatientId == medicine.PatientId &&
                    item.IdempotencyKey == idempotencyKey);
            if (replay?.MedicineId == id) return Ok(replay);
            return Conflict(new { message = "The stock adjustment conflicts with an existing inventory operation." });
        }
        return Ok(entry);
    }

    // GET: api/medicine/low-stock
    [HttpGet("low-stock")]
    public async Task<IActionResult> GetLowStockMedicines([FromQuery] int? threshold = null)
    {
        var currentUserId = GetCurrentUserId();
        var role = GetCurrentRole();

        if (currentUserId <= 0)
            return Unauthorized();

        if (threshold < 0)
            return BadRequest("Stock threshold cannot be negative.");

        if (role == "ADMIN")
        {
            var adminLowStock = await _context.Medicines.AsNoTracking()
                .Include(m => m.Patient)
                    .ThenInclude(p => p.User)
                .Where(m => !m.IsDeleted &&
                    m.Stock <= (threshold ?? m.RefillThreshold))
                .OrderBy(m => m.Stock)
                .ToListAsync();
            return Ok(adminLowStock);
        }

        if (role == "PATIENT")
        {
            var patient = await _context.Patients.AsNoTracking()
                .FirstOrDefaultAsync(p => p.UserId == currentUserId);

            if (patient == null)
                return NotFound("Patient profile not found.");

            var patientLowStock = await _context.Medicines.AsNoTracking()
                .Where(m => !m.IsDeleted && m.PatientId == patient.Id &&
                    m.Stock <= (threshold ?? m.RefillThreshold))
                .OrderBy(m => m.Stock)
                .ToListAsync();

            return Ok(patientLowStock);
        }

        if (role == "CAREGIVER")
        {
            var caregiver = await _context.Caregivers.AsNoTracking()
                .FirstOrDefaultAsync(c => c.UserId == currentUserId);

            if (caregiver == null)
                return NotFound("Caregiver profile not found.");

            var caregiverLowStock = await _context.Medicines.AsNoTracking()
                .Include(m => m.Patient)
                    .ThenInclude(p => p.User)
                .Where(m => !m.IsDeleted && _context.CaregiverPatients
                    .Any(cp =>
                        cp.CaregiverId == caregiver.Id &&
                        cp.PatientId == m.PatientId &&
                        cp.Status == "APPROVED") &&
                    m.Stock <= (threshold ?? m.RefillThreshold))
                .OrderBy(m => m.Stock)
                .ToListAsync();

            return Ok(caregiverLowStock);
        }

        return Forbid();
    }
}
