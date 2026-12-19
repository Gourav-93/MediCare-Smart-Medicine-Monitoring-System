using System.Security.Claims;
using MediCare.DTOs;
using MediCare.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MediCare.Controllers;

[ApiController]
[Route("api/profile")]
[Authorize]
public class ProfileController : ControllerBase
{
    private readonly IProfileService _profileService;
    private readonly IProfileImageStore _profileImageStore;

    private static readonly HashSet<string> AllowedImageContentTypes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "image/jpeg", "image/png", "image/webp"
        };

    public ProfileController(
        IProfileService profileService,
        IProfileImageStore profileImageStore)
    {
        _profileService = profileService;
        _profileImageStore = profileImageStore;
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

    // ==========================================
    // PATIENT ENDPOINTS
    // ==========================================

    // GET: api/profile/patient
    [HttpGet("patient")]
    [Authorize(Roles = "PATIENT,CAREGIVER,ADMIN")]
    public async Task<IActionResult> GetPatientProfile([FromQuery] int? patientId)
    {
        var userId = GetCurrentUserId();
        var role = GetCurrentRole();
        if (userId <= 0)
            return Unauthorized();

        if (patientId.HasValue && patientId.Value <= 0)
            return BadRequest(new { message = "Valid PatientId is required." });

        try
        {
            var profile = await _profileService.GetPatientProfileAsync(userId, patientId, role);
            if (profile == null)
                return NotFound(new { message = "Patient profile not found." });

            return Ok(profile);
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message });
        }
    }

    // PUT: api/profile/patient
    [HttpPut("patient")]
    [Authorize(Roles = "PATIENT")]
    public async Task<IActionResult> UpdatePatientProfile([FromBody] UpdatePatientProfileDto dto)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var userId = GetCurrentUserId();
        if (userId <= 0)
            return Unauthorized();

        try
        {
            var updated = await _profileService.UpdatePatientProfileAsync(userId, dto);
            return Ok(new
            {
                message = "Patient profile updated successfully.",
                profile = updated
            });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
    }

    // GET: api/profile/patient/medical
    [HttpGet("patient/medical")]
    [Authorize(Roles = "PATIENT,CAREGIVER,ADMIN")]
    public async Task<IActionResult> GetPatientMedical([FromQuery] int? patientId)
    {
        var userId = GetCurrentUserId();
        var role = GetCurrentRole();
        if (userId <= 0)
            return Unauthorized();

        if (patientId.HasValue && patientId.Value <= 0)
            return BadRequest(new { message = "Valid PatientId is required." });

        try
        {
            var medical = await _profileService.GetPatientMedicalAsync(userId, patientId, role);
            if (medical == null)
                return NotFound(new { message = "Medical details not found." });

            return Ok(medical);
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message });
        }
    }

    // PUT: api/profile/patient/medical
    [HttpPut("patient/medical")]
    [Authorize(Roles = "PATIENT")]
    public async Task<IActionResult> UpdatePatientMedical([FromBody] UpdatePatientMedicalDto dto)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var userId = GetCurrentUserId();
        if (userId <= 0)
            return Unauthorized();

        try
        {
            var updated = await _profileService.UpdatePatientMedicalAsync(userId, dto);
            return Ok(new
            {
                message = "Medical information updated successfully.",
                medical = updated
            });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
    }

    // GET: api/profile/patient/emergency-contacts
    [HttpGet("patient/emergency-contacts")]
    [Authorize(Roles = "PATIENT,CAREGIVER,ADMIN")]
    public async Task<IActionResult> GetPatientEmergencyContacts([FromQuery] int? patientId)
    {
        var userId = GetCurrentUserId();
        var role = GetCurrentRole();
        if (userId <= 0)
            return Unauthorized();

        if (patientId.HasValue && patientId.Value <= 0)
            return BadRequest(new { message = "Valid PatientId is required." });

        try
        {
            var contacts = await _profileService.GetPatientEmergencyContactsAsync(userId, patientId, role);
            return Ok(contacts);
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message });
        }
    }

    // POST: api/profile/patient/emergency-contacts
    [HttpPost("patient/emergency-contacts")]
    [Authorize(Roles = "PATIENT")]
    public async Task<IActionResult> AddEmergencyContact([FromBody] CreateEmergencyContactDto dto)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var userId = GetCurrentUserId();
        if (userId <= 0)
            return Unauthorized();

        try
        {
            var contact = await _profileService.AddEmergencyContactAsync(userId, dto);
            return CreatedAtAction(nameof(GetPatientEmergencyContacts), new { id = contact.Id }, contact);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
    }

    // PUT: api/profile/patient/emergency-contacts/{id}
    [HttpPut("patient/emergency-contacts/{id:int}")]
    [Authorize(Roles = "PATIENT")]
    public async Task<IActionResult> UpdateEmergencyContact(int id, [FromBody] UpdateEmergencyContactDto dto)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var userId = GetCurrentUserId();
        if (userId <= 0)
            return Unauthorized();

        try
        {
            var updated = await _profileService.UpdateEmergencyContactAsync(userId, id, dto);
            return Ok(new
            {
                message = "Emergency contact updated successfully.",
                contact = updated
            });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
    }

    // DELETE: api/profile/patient/emergency-contacts/{id}
    [HttpDelete("patient/emergency-contacts/{id:int}")]
    [Authorize(Roles = "PATIENT")]
    public async Task<IActionResult> DeleteEmergencyContact(int id)
    {
        var userId = GetCurrentUserId();
        if (userId <= 0)
            return Unauthorized();

        try
        {
            var deleted = await _profileService.DeleteEmergencyContactAsync(userId, id);
            if (!deleted)
                return NotFound(new { message = "Emergency contact not found." });

            return Ok(new { message = "Emergency contact deleted successfully." });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
    }

    // GET: api/profile/patient/summary
    [HttpGet("patient/summary")]
    [Authorize(Roles = "PATIENT,CAREGIVER,ADMIN")]
    public async Task<IActionResult> GetPatientProfileSummary([FromQuery] int? patientId)
    {
        var userId = GetCurrentUserId();
        var role = GetCurrentRole();
        if (userId <= 0)
            return Unauthorized();

        if (patientId.HasValue && patientId.Value <= 0)
            return BadRequest(new { message = "Valid PatientId is required." });

        try
        {
            var summary = await _profileService.GetPatientProfileSummaryAsync(userId, patientId, role);
            if (summary == null)
                return NotFound(new { message = "Patient summary could not be loaded." });

            return Ok(summary);
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message });
        }
    }

    // GET: api/profile/patient/caregivers
    [HttpGet("patient/caregivers")]
    [Authorize(Roles = "PATIENT,ADMIN")]
    public async Task<IActionResult> GetPatientLinkedCaregivers()
    {
        var userId = GetCurrentUserId();
        if (userId <= 0)
            return Unauthorized();

        var caregivers = await _profileService.GetPatientLinkedCaregiversAsync(userId);
        return Ok(caregivers);
    }

    // ==========================================
    // CAREGIVER ENDPOINTS
    // ==========================================

    // GET: api/profile/caregiver
    [HttpGet("caregiver")]
    [Authorize(Roles = "CAREGIVER,ADMIN")]
    public async Task<IActionResult> GetCaregiverProfile()
    {
        var userId = GetCurrentUserId();
        if (userId <= 0)
            return Unauthorized();

        var profile = await _profileService.GetCaregiverProfileAsync(userId);
        if (profile == null)
            return NotFound(new { message = "Caregiver profile not found." });

        return Ok(profile);
    }

    // PUT: api/profile/caregiver
    [HttpPut("caregiver")]
    [Authorize(Roles = "CAREGIVER")]
    public async Task<IActionResult> UpdateCaregiverProfile([FromBody] UpdateCaregiverProfileDto dto)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var userId = GetCurrentUserId();
        if (userId <= 0)
            return Unauthorized();

        try
        {
            var updated = await _profileService.UpdateCaregiverProfileAsync(userId, dto);
            return Ok(new
            {
                message = "Caregiver profile updated successfully.",
                profile = updated
            });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
    }

    // GET: api/profile/caregiver/patients
    [HttpGet("caregiver/patients")]
    [Authorize(Roles = "CAREGIVER,ADMIN")]
    public async Task<IActionResult> GetCaregiverLinkedPatients()
    {
        var userId = GetCurrentUserId();
        if (userId <= 0)
            return Unauthorized();

        var patients = await _profileService.GetCaregiverLinkedPatientsAsync(userId);
        return Ok(patients);
    }

    // PUT: api/profile/caregiver/patients/{caregiverPatientId}
    [HttpPut("caregiver/patients/{caregiverPatientId:int}")]
    [Authorize(Roles = "CAREGIVER")]
    public async Task<IActionResult> UpdateCaregiverPatientLink(int caregiverPatientId, [FromBody] UpdateCaregiverPatientLinkDto dto)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var userId = GetCurrentUserId();
        if (userId <= 0)
            return Unauthorized();

        try
        {
            var updated = await _profileService.UpdateCaregiverPatientLinkAsync(userId, caregiverPatientId, dto);
            return Ok(new
            {
                message = "Patient link updated successfully.",
                link = updated
            });
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
    }

    // GET: api/profile/caregiver/notification-preferences
    [HttpGet("caregiver/notification-preferences")]
    [Authorize(Roles = "CAREGIVER,PATIENT,ADMIN")]
    public async Task<IActionResult> GetNotificationPreferences()
    {
        var userId = GetCurrentUserId();
        if (userId <= 0)
            return Unauthorized();

        var preferences = await _profileService.GetNotificationPreferencesAsync(userId);
        return Ok(preferences);
    }

    // PUT: api/profile/caregiver/notification-preferences
    [HttpPut("caregiver/notification-preferences")]
    [Authorize(Roles = "CAREGIVER,PATIENT,ADMIN")]
    public async Task<IActionResult> UpdateNotificationPreferences([FromBody] CaregiverNotificationPreferencesDto dto)
    {
        var userId = GetCurrentUserId();
        if (userId <= 0)
            return Unauthorized();

        var updated = await _profileService.UpdateNotificationPreferencesAsync(userId, dto);
        return Ok(new
        {
            message = "Notification preferences updated successfully.",
            preferences = updated
        });
    }

    // ==========================================
    // PROFILE PHOTO
    // ==========================================

    // POST: api/profile/photo
    [HttpPost("photo")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(6 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 6 * 1024 * 1024)]
    public async Task<IActionResult> UploadProfilePhoto(
        IFormFile? file,
        CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();
        if (userId <= 0)
            return Unauthorized();

        if (file == null || file.Length == 0)
            return BadRequest(new { message = "Please select an image file to upload." });

        if (file.Length > _profileImageStore.MaximumUploadBytes)
            return BadRequest(new { message = "Image size exceeds the maximum limit of 5 MB." });
        if (!AllowedImageContentTypes.Contains(file.ContentType ?? string.Empty))
            return BadRequest(new { message = "Only JPEG, PNG, or WebP images are supported." });

        StoredProfileImage stored;
        await using (var input = file.OpenReadStream())
        {
            stored = await _profileImageStore.SaveAsync(
                input, file.Length, cancellationToken);
        }

        var relativeUrl = $"/api/profile/photo/{userId}/{stored.StorageKey}";
        ProfilePhotoUpdateResult update;
        try
        {
            update = await _profileService.UpdateProfilePhotoAsync(
                userId, relativeUrl);
        }
        catch
        {
            await _profileImageStore.DeleteAsync(
                stored.StorageKey, CancellationToken.None);
            throw;
        }

        if (_profileImageStore.TryGetManagedStorageKey(
                update.PreviousProfilePhotoUrl, out var previousKey) &&
            !string.Equals(previousKey, stored.StorageKey,
                StringComparison.Ordinal))
        {
            await _profileImageStore.DeleteAsync(
                previousKey, CancellationToken.None);
        }

        return Ok(new
        {
            message = "Profile photo uploaded successfully.",
            photoUrl = relativeUrl
        });
    }

    // GET: api/profile/photo/{userId}/{storageKey}
    [HttpGet("photo/{userId:int}/{storageKey}")]
    public async Task<IActionResult> GetProfilePhoto(
        int userId,
        string storageKey,
        CancellationToken cancellationToken)
    {
        var currentUserId = GetCurrentUserId();
        if (currentUserId <= 0)
            return Unauthorized();

        var storedUrl = await _profileService.GetAuthorizedProfilePhotoUrlAsync(
            currentUserId, userId, GetCurrentRole());
        var requestedUrl = $"/api/profile/photo/{userId}/{storageKey}";
        if (!string.Equals(storedUrl, requestedUrl, StringComparison.Ordinal))
            return NotFound();

        var stream = await _profileImageStore.OpenReadAsync(
            storageKey, cancellationToken);
        return stream == null
            ? NotFound()
            : File(stream, "image/webp", enableRangeProcessing: false);
    }
}
