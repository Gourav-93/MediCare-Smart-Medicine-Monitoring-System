
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using MediCare.Data;
using MediCare.DTOs;
using MediCare.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MediCare.Services.Interfaces;

namespace MediCare.Controllers;

[ApiController]
[Route("api/user")]
[Authorize]
[ResponseCache(
    NoStore = true,
    Location = ResponseCacheLocation.None)]
public class UserController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly ILogger<UserController> _logger;
    private readonly ITimeZoneConversionService _timeZones;

    private static readonly HashSet<string> ValidBloodGroups =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "A+", "A-", "B+", "B-",
            "AB+", "AB-", "O+", "O-",
            "Unknown"
        };

    public UserController(
        AppDbContext context,
        ILogger<UserController> logger,
        ITimeZoneConversionService timeZones)
    {
        _context = context;
        _logger = logger;
        _timeZones = timeZones;
    }

    // Validate authenticated user identity.
    private int GetCurrentUserId()
    {
        var claim = User.FindFirstValue(
            ClaimTypes.NameIdentifier);

        return int.TryParse(claim, out var id) && id > 0
            ? id
            : 0;
    }

    private static int? CalculateAge(DateTime? dob, DateTime today)
    {
        if (!dob.HasValue ||
            dob.Value == DateTime.MinValue)
        {
            return null;
        }

        today = today.Date;
        var birthDate = dob.Value.Date;

        if (birthDate > today)
            return null;

        var age = today.Year - birthDate.Year;

        if (birthDate > today.AddYears(-age))
            age--;

        return age >= 0 ? age : 0;
    }

    // Calculate adherence using finalized, due occurrences only.
    // No finalized history means no adherence score.
    private async Task<double?> CalculateAdherenceAsync(
        int patientId,
        string? timeZoneId)
    {
        var localNow = _timeZones.GetLocalNow(timeZoneId);
        var now = localNow.DateTime;
        var nowUtc = localNow.UtcDateTime;

        var counts = await _context.MedicineLogs
            .AsNoTracking()
            .Where(l =>
                l.PatientId == patientId &&

                (l.Status == "Taken" ||
                 l.Status == "Missed") &&

                ((((l.OriginalScheduledTimeUtc ?? l.ScheduledTimeUtc).HasValue) &&
                  (l.OriginalScheduledTimeUtc ?? l.ScheduledTimeUtc) <= nowUtc) ||
                 (!(l.OriginalScheduledTimeUtc ?? l.ScheduledTimeUtc).HasValue &&
                  (l.OriginalScheduledTime ?? l.ScheduledTime) <= now)))
            .GroupBy(l => l.Status)
            .Select(group => new
            {
                Status = group.Key,
                Count = group.Count()
            })
            .ToListAsync();

        var total = counts.Sum(x => x.Count);

        var taken = counts
            .Where(x => x.Status == "Taken")
            .Sum(x => x.Count);

        return total == 0
            ? (double?)null
            : Math.Round(
                (double)taken / total * 100,
                2);
    }

    // Shared profile response mapping for GET and PUT.
    // Never return the raw User database entity.
    private async Task<UserProfileDto> BuildProfileAsync(
        User user)
    {
        double? adherenceScore = null;

        int activeMedCount = 0;
        var today = user.Patient == null
            ? _timeZones.GetLocalNow("UTC").Date
            : _timeZones.GetLocalNow(user.Patient.TimeZoneId).Date;

        if (user.Patient != null)
        {
            var patientId = user.Patient.Id;

            activeMedCount = await _context.Medicines
                .AsNoTracking()
                .CountAsync(m =>
                    m.PatientId == patientId &&
                    !m.IsDeleted);

            adherenceScore =
                await CalculateAdherenceAsync(
                    patientId, user.Patient.TimeZoneId);
        }

        return new UserProfileDto
        {
            Id = user.Id,

            Name = user.Name,

            Email = user.Email,

            PhoneNumber =
                !string.IsNullOrWhiteSpace(user.PhoneNumber)
                    ? user.PhoneNumber
                    : (user.Patient?.EmergencyContact ??
                       string.Empty),

            Role = user.Role,

            DateOfBirth = user.Patient?.DateOfBirth,

            Age = CalculateAge(
                user.Patient?.DateOfBirth, today),

            Gender = user.Gender,

            Address = user.Address,

            City = user.City,

            ProfilePhotoUrl = user.ProfilePhotoUrl,

            BloodGroup =
                user.Patient?.BloodGroup ??
                string.Empty,

            EmergencyContact =
                user.Patient?.EmergencyContact ??
                string.Empty,

            Relationship =
                user.Caregiver?.Relationship ??
                string.Empty,

            AdherencePercentage = adherenceScore,

            ActiveMedicineCount = activeMedCount
        };
    }

    // Default notification preferences.
    // Keep defaults consistent with ProfileService.
    private static UserNotificationPreference
        CreateDefaultPreferences(int userId)
    {
        return new UserNotificationPreference
        {
            UserId = userId,

            DoseReminders = true,

            WhatsAppReminders = false,

            CaregiverAlerts = true,

            RefillAlerts = true,

            LowStockAlerts = true,

            EmailNotifications = true,

            InAppNotifications = true,

            EmergencyAlerts = true,

            MissedDoseAlerts = true,

            UpdatedAt = DateTime.UtcNow
        };
    }

    // Map preference entity to the existing response DTO.
    private static UserNotificationPreferenceDto
        MapPreferences(UserNotificationPreference pref)
    {
        return new UserNotificationPreferenceDto
        {
            DoseReminders = pref.DoseReminders,

            WhatsAppReminders = pref.WhatsAppReminders,

            CaregiverAlerts = pref.CaregiverAlerts,

            RefillAlerts = pref.RefillAlerts,

            LowStockAlerts = pref.LowStockAlerts,

            EmailNotifications = pref.EmailNotifications,

            InAppNotifications = pref.InAppNotifications,

            EmergencyAlerts = pref.EmergencyAlerts,

            MissedDoseAlerts = pref.MissedDoseAlerts
        };
    }

    // ==========================================
    // GET USER PROFILE
    // ==========================================

    // GET: api/user/profile
    [HttpGet("profile")]
    public async Task<IActionResult> GetProfile()
    {
        var userId = GetCurrentUserId();

        if (userId <= 0)
        {
            return Unauthorized(new
            {
                message =
                    "User identity claim not found in token."
            });
        }

        // Read-only query scoped to authenticated user.
        var user = await _context.Users
            .AsNoTracking()
            .Include(u => u.Patient)
            .Include(u => u.Caregiver)
            .FirstOrDefaultAsync(u =>
                u.Id == userId);

        if (user == null)
        {
            return NotFound(new
            {
                message = "User record not found."
            });
        }

        var profile = await BuildProfileAsync(user);

        return Ok(profile);
    }

    // ==========================================
    // UPDATE USER PROFILE
    // ==========================================

    // PUT: api/user/profile
    [HttpPut("profile")]
    public async Task<IActionResult> UpdateProfile(
        [FromBody] UpdateProfileDto dto)
    {
        var userId = GetCurrentUserId();

        if (userId <= 0)
        {
            return Unauthorized(new
            {
                message =
                    "User identity claim not found in token."
            });
        }

        if (dto == null)
        {
            return BadRequest(new
            {
                message = "Profile data is required."
            });
        }

        if (string.IsNullOrWhiteSpace(dto.FullName))
        {
            return BadRequest(new
            {
                message = "Full Name is required."
            });
        }

        // Reject the invalid sentinel before loading tracked data.
        if (dto.DateOfBirth.HasValue &&
            dto.DateOfBirth.Value.Date == DateTime.MinValue.Date)
        {
            return BadRequest(new
            {
                message =
                    "Date of Birth must be a valid date " +
                    "and cannot be in the future."
            });
        }

        // Validate blood group before changing tracked data.
        if (!string.IsNullOrWhiteSpace(dto.BloodGroup) &&
            !ValidBloodGroups.Contains(
                dto.BloodGroup.Trim()))
        {
            return BadRequest(new
            {
                message =
                    "Invalid blood group. Accepted values: " +
                    "A+, A-, B+, B-, AB+, AB-, O+, O-, Unknown."
            });
        }

        // Tracked query because this endpoint modifies data.
        var user = await _context.Users
            .Include(u => u.Patient)
            .Include(u => u.Caregiver)
            .FirstOrDefaultAsync(u =>
                u.Id == userId);

        if (user == null)
        {
            return NotFound(new
            {
                message = "User record not found."
            });
        }

        var today = user.Patient == null
            ? _timeZones.GetLocalNow("UTC").Date
            : _timeZones.GetLocalNow(user.Patient.TimeZoneId).Date;
        if (dto.DateOfBirth.HasValue &&
            dto.DateOfBirth.Value.Date > today)
        {
            return BadRequest(new
            {
                message = "Date of Birth cannot be in the future."
            });
        }

        // Update explicitly permitted user fields.
        user.Name = dto.FullName.Trim();

        if (!string.IsNullOrWhiteSpace(dto.PhoneNumber))
        {
            user.PhoneNumber =
                dto.PhoneNumber.Trim();
        }

        if (dto.Gender != null)
        {
            user.Gender = dto.Gender.Trim();
        }

        if (dto.Address != null)
        {
            user.Address = dto.Address.Trim();
        }

        if (dto.City != null)
        {
            user.City = dto.City.Trim();
        }

        // Update patient-specific fields only.
        if (user.Role == "PATIENT" &&
            user.Patient != null)
        {
            if (dto.DateOfBirth.HasValue)
            {
                user.Patient.DateOfBirth =
                    dto.DateOfBirth.Value.Date;
            }

            if (!string.IsNullOrWhiteSpace(dto.BloodGroup))
            {
                var bloodGroup =
                    dto.BloodGroup.Trim();

                user.Patient.BloodGroup =
                    string.Equals(
                        bloodGroup,
                        "Unknown",
                        StringComparison.OrdinalIgnoreCase)

                        ? "Unknown"

                        : bloodGroup.ToUpperInvariant();
            }
        }

        // Update caregiver-specific fields only.
        if (user.Role == "CAREGIVER" &&
            user.Caregiver != null)
        {
            if (!string.IsNullOrWhiteSpace(dto.Relationship))
            {
                user.Caregiver.Relationship =
                    dto.Relationship.Trim();
            }
        }

        await _context.SaveChangesAsync();

        // Return the same profile fields as GET,
        // including adherence and medicine count.
        var profile = await BuildProfileAsync(user);

        return Ok(new
        {
            message = "Profile updated successfully.",
            profile
        });
    }

    // ==========================================
    // GET NOTIFICATION PREFERENCES
    // ==========================================

    // GET: api/user/preferences
    [HttpGet("preferences")]
    public async Task<IActionResult> GetPreferences()
    {
        var userId = GetCurrentUserId();

        if (userId <= 0)
        {
            return Unauthorized(new
            {
                message =
                    "User identity claim not found in token."
            });
        }

        var userExists = await _context.Users
            .AsNoTracking()
            .AnyAsync(u => u.Id == userId);

        if (!userExists)
        {
            return NotFound(new
            {
                message = "User record not found."
            });
        }

        var pref = await _context
            .UserNotificationPreferences
            .AsNoTracking()
            .FirstOrDefaultAsync(p =>
                p.UserId == userId);

        // GET must not create a database record.
        // Return default values if preferences do not exist.
        pref ??= CreateDefaultPreferences(userId);

        return Ok(MapPreferences(pref));
    }

    // ==========================================
    // UPDATE NOTIFICATION PREFERENCES
    // ==========================================

    // PUT: api/user/preferences
    [HttpPut("preferences")]
    public async Task<IActionResult> UpdatePreferences(
        [FromBody] UserNotificationPreferenceDto dto)
    {
        var userId = GetCurrentUserId();

        if (userId <= 0)
        {
            return Unauthorized(new
            {
                message =
                    "User identity claim not found in token."
            });
        }

        if (dto == null)
        {
            return BadRequest(new
            {
                message =
                    "Notification preference data is required."
            });
        }

        var userExists = await _context.Users
            .AsNoTracking()
            .AnyAsync(u => u.Id == userId);

        if (!userExists)
        {
            return NotFound(new
            {
                message = "User record not found."
            });
        }

        var pref = await _context
            .UserNotificationPreferences
            .FirstOrDefaultAsync(p =>
                p.UserId == userId);

        if (pref == null)
        {
            pref = CreateDefaultPreferences(userId);

            _context.UserNotificationPreferences.Add(pref);
        }

        pref.DoseReminders =
            dto.DoseReminders;

        pref.WhatsAppReminders =
            dto.WhatsAppReminders;

        pref.CaregiverAlerts =
            dto.CaregiverAlerts;

        pref.RefillAlerts =
            dto.RefillAlerts;

        pref.LowStockAlerts =
            dto.LowStockAlerts;

        pref.EmailNotifications =
            dto.EmailNotifications;

        pref.InAppNotifications =
            dto.InAppNotifications;

        pref.EmergencyAlerts =
            dto.EmergencyAlerts;

        pref.MissedDoseAlerts =
            dto.MissedDoseAlerts;

        pref.UpdatedAt =
            DateTime.UtcNow;

        await _context.SaveChangesAsync();

        return Ok(new
        {
            message =
                "Notification preferences updated successfully.",

            preferences = MapPreferences(pref)
        });
    }
}
