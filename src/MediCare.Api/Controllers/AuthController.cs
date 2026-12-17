using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using MySqlConnector;
using MediCare.Data;
using MediCare.DTOs;
using MediCare.Models;
using MediCare.Services.Interfaces;
using MediCare.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace MediCare.Controllers;

[ApiController]
[Route("api/auth")]
[Route("api/AuthController")]
public class AuthController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly IJwtService _jwtService;
    private readonly IEmailService _emailService;
    private readonly ILogger<AuthController> _logger;
    private readonly PasswordHasher<User> _passwordHasher;
    private readonly TimeProvider _timeProvider;

    private const string RefreshCookie = "medicare.refresh";
    private const string CsrfCookie = "medicare.csrf";
    private const int AbsoluteSessionLifetimeDays = 90;

    public AuthController(
        AppDbContext context,
        IJwtService jwtService,
        IEmailService emailService,
        ILogger<AuthController> logger,
        TimeProvider timeProvider)
    {
        _context = context;
        _jwtService = jwtService;
        _emailService = emailService;
        _logger = logger;
        _timeProvider = timeProvider;
        _passwordHasher = new PasswordHasher<User>();
    }

    // POST: api/Auth/register
    [AllowAnonymous]
    [HttpPost("register")]
    [EnableRateLimiting("RegisterPolicy")]
    public async Task<IActionResult> Register(RegisterDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Name) ||
            string.IsNullOrWhiteSpace(dto.Email) ||
            string.IsNullOrWhiteSpace(dto.Password) ||
            string.IsNullOrWhiteSpace(dto.Role))
        {
            return BadRequest(new { message = "Name, Email, Password and Role are required." });
        }

        if (dto.Password.Length < 6)
        {
            return BadRequest(new { message = "Password must be at least 6 characters long." });
        }


        var email = dto.Email.Trim().ToLowerInvariant();

        var existingUser = await _context.Users
            .FirstOrDefaultAsync(u =>
                u.Email.ToLower() == email);

        if (existingUser != null)
        {
            return BadRequest(new { message = "Email already exists." });
        }

        var role = dto.Role.Trim().ToUpperInvariant();

        // ADMIN cannot register publicly
        if (role != "PATIENT" && role != "CAREGIVER")
        {
            return BadRequest(new { message = "Only PATIENT or CAREGIVER registration is allowed." });
        }

        var timeZoneId = string.IsNullOrWhiteSpace(dto.TimeZoneId)
            ? "UTC"
            : dto.TimeZoneId.Trim();

        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            return BadRequest(new { message = "The supplied timezone is not supported." });
        }
        catch (InvalidTimeZoneException)
        {
            return BadRequest(new { message = "The supplied timezone is invalid." });
        }

        var user = new User
        {
            Name = dto.Name.Trim(),
            Email = email,
            Role = role,
            PhoneNumber = dto.PhoneNumber?.Trim() ?? string.Empty
        };

        user.PasswordHash =
            _passwordHasher.HashPassword(
                user,
                dto.Password
            );

        _context.Users.Add(user);

        if (role == "PATIENT")
        {
            var patient = new Patient
            {
                User = user,
                DateOfBirth = null,
                TimeZoneId = timeZoneId,
                EmergencyContact = string.Empty
            };
            _context.Patients.Add(patient);
        }
        else if (role == "CAREGIVER")
        {
            var caregiver = new Caregiver
            {
                User = user,
                Relationship = ""
            };
            _context.Caregivers.Add(caregiver);
        }

        var (session, refreshToken, csrfToken) = AddSession(user);
        // Keep account creation and token generation in one transaction.
        await using var transaction = await _context.Database.BeginTransactionAsync();
        string token;
        try
        {
            await _context.SaveChangesAsync();
            token = _jwtService.GenerateToken(
                user.Id, user.Email, user.Role, user.TokenVersion, session.Id);
            await transaction.CommitAsync();
        }
        catch (DbUpdateException ex) when
            (ex.InnerException is MySqlException { Number: 1062 })
        {
            await transaction.RollbackAsync();
            if (await _context.Users.AnyAsync(u => u.Email.ToLower() == email))
            {
                return BadRequest(new { message = "Email already exists." });
            }

            throw;
        }

        SetSessionCookies(refreshToken, csrfToken, session.ExpiresAtUtc);

        return Ok(new
        {
            message = "User registered successfully.",
            token = token,
            userId = user.Id,
            name = user.Name,
            email = user.Email,
            role = user.Role
        });
    }

    // POST: api/Auth/login
    [AllowAnonymous]
    [HttpPost("login")]
    [EnableRateLimiting("LoginPolicy")]
    public async Task<IActionResult> Login(LoginDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Email) ||
            string.IsNullOrWhiteSpace(dto.Password))
        {
            return BadRequest(new { message = "Email and Password are required." });
        }

        var email = dto.Email.Trim().ToLowerInvariant();

        var user = await _context.Users
            .FirstOrDefaultAsync(u =>
                u.Email.ToLower() == email);

        if (user == null)
        {
            return Unauthorized(new { message = "Invalid email or password." });
        }

        var result = _passwordHasher.VerifyHashedPassword(
            user,
            user.PasswordHash,
            dto.Password
        );

        if (result == PasswordVerificationResult.Failed)
        {
            return Unauthorized(new { message = "Invalid email or password." });
        }

        if (result == PasswordVerificationResult.SuccessRehashNeeded)
        {
            var oldHash = user.PasswordHash;
            var upgradedHash = _passwordHasher.HashPassword(user, dto.Password);

            var updated = await _context.Users
                .Where(u => u.Id == user.Id && u.PasswordHash == oldHash)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(u => u.PasswordHash, upgradedHash));

            if (updated == 0)
            {
                return Unauthorized(new { message = "Invalid email or password." });
            }
        }

        var session = await CreateSessionAsync(user);
        var token = _jwtService.GenerateToken(
            user.Id,
            user.Email,
            user.Role,
            user.TokenVersion,
            session.Id
        );

        return Ok(new
        {
            message = "Login successful.",
            token = token,
            userId = user.Id,
            name = user.Name,
            email = user.Email,
            role = user.Role
        });
    }

    private int GetCurrentUserId()
    {
        var claim = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return int.TryParse(claim, out var id) ? id : 0;
    }

    // POST: api/auth/change-password
    [Authorize]
    [HttpPost("change-password")]
    [EnableRateLimiting("ChangePasswordPolicy")]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordDto dto)
    {
        var userId = GetCurrentUserId();
        if (userId <= 0)
        {
            return Unauthorized(new { message = "User not identified." });
        }

        if (string.IsNullOrWhiteSpace(dto.CurrentPassword) ||
            string.IsNullOrWhiteSpace(dto.NewPassword) ||
            string.IsNullOrWhiteSpace(dto.ConfirmPassword))
        {
            return BadRequest(new { message = "All password fields are required." });
        }

        if (dto.NewPassword != dto.ConfirmPassword)
        {
            return BadRequest(new { message = "New password and confirmation password do not match." });
        }

        if (dto.NewPassword.Length < 6)
        {
            return BadRequest(new { message = "New password must be at least 6 characters long." });
        }

        var user = await _context.Users.FindAsync(userId);
        if (user == null)
        {
            return NotFound(new { message = "User record not found." });
        }

        var verification = _passwordHasher.VerifyHashedPassword(
            user,
            user.PasswordHash,
            dto.CurrentPassword
        );

        if (verification == PasswordVerificationResult.Failed)
        {
            return BadRequest(new { message = "Current password is incorrect." });
        }

        var oldHash = user.PasswordHash;
        var newHash = _passwordHasher.HashPassword(user, dto.NewPassword);

        var updated = await _context.Users
            .Where(u => u.Id == userId && u.PasswordHash == oldHash)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(u => u.PasswordHash, newHash)
                .SetProperty(u => u.TokenVersion, u => u.TokenVersion + 1)
                .SetProperty(u => u.PasswordResetToken, (string?)null)
                .SetProperty(u => u.PasswordResetTokenExpiry, (DateTime?)null));

        if (updated == 0)
        {
            return BadRequest(new { message = "Current password is incorrect." });
        }

        await RevokeAllSessionsAsync(userId, "PasswordChanged");

        _logger.LogInformation("Password successfully changed for user {UserId}", user.Id);

        return Ok(new { message = "Password changed successfully." });
    }

    // POST: api/auth/forgot-password
    [AllowAnonymous]
    [HttpPost("forgot-password")]
    [EnableRateLimiting("ForgotPasswordPolicy")]
    public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Email))
        {
            return BadRequest(new { message = "Email address is required." });
        }

        var email = dto.Email.Trim().ToLowerInvariant();
        var user = await _context.Users.FirstOrDefaultAsync(u => u.Email.ToLower() == email);

        if (user != null)
        {
            var resetToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            user.PasswordResetToken = HashResetToken(resetToken);
            user.PasswordResetTokenExpiry = DateTime.UtcNow.AddHours(1);
            await _context.SaveChangesAsync();

            try
            {
                var emailBody = $@"Hello {user.Name},

We received a request to reset your MediCare account password.
Your password reset token is:

{resetToken}

This token will expire in 1 hour. If you did not request this, please ignore this email.

Best regards,
The MediCare Health Team";

                await _emailService.SendEmailAsync(
                    user.Email,
                    "MediCare Password Reset Request",
                    emailBody
                );
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send password reset email for user {UserId}", user.Id);
            }
        }

        return Ok(new
        {
            message = "If your email is registered, you will receive password reset instructions shortly."
        });
    }

    // POST: api/auth/reset-password
    [AllowAnonymous]
    [HttpPost("reset-password")]
    [EnableRateLimiting("ResetPasswordPolicy")]
    public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Email) ||
            string.IsNullOrWhiteSpace(dto.Token) ||
            string.IsNullOrWhiteSpace(dto.NewPassword) ||
            string.IsNullOrWhiteSpace(dto.ConfirmPassword))
        {
            return BadRequest(new { message = "Email, token, and both password fields are required." });
        }

        if (dto.NewPassword != dto.ConfirmPassword)
        {
            return BadRequest(new { message = "New password and confirmation do not match." });
        }

        if (dto.NewPassword.Length < 6)
        {
            return BadRequest(new { message = "New password must be at least 6 characters long." });
        }

        var email = dto.Email.Trim().ToLowerInvariant();
        var tokenHash = HashResetToken(dto.Token);
        var now = DateTime.UtcNow;
        var user = await _context.Users.FirstOrDefaultAsync(u =>
            u.Email.ToLower() == email &&
            u.PasswordResetToken == tokenHash &&
            u.PasswordResetTokenExpiry > now);

        if (user == null)
        {
            return BadRequest(new { message = "Invalid or expired password reset token." });
        }

        var newHash = _passwordHasher.HashPassword(user, dto.NewPassword);
        now = DateTime.UtcNow;

        // Consume the token atomically so it cannot be used twice.
        var updated = await _context.Users
            .Where(u => u.Id == user.Id &&
                u.PasswordResetToken == tokenHash &&
                u.PasswordResetTokenExpiry > now)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(u => u.PasswordHash, newHash)
                .SetProperty(u => u.TokenVersion, u => u.TokenVersion + 1)
                .SetProperty(u => u.PasswordResetToken, (string?)null)
                .SetProperty(u => u.PasswordResetTokenExpiry, (DateTime?)null));

        if (updated == 0)
        {
            return BadRequest(new { message = "Invalid or expired password reset token." });
        }

        await RevokeAllSessionsAsync(user.Id, "PasswordReset");

        _logger.LogInformation("Password reset successfully for user {UserId}", user.Id);

        return Ok(new
        {
            message = "Password has been reset successfully. You can now log in with your new password."
        });
    }
    [AllowAnonymous]
    [HttpPost("refresh")]
    [EnableRateLimiting("LoginPolicy")]
    public async Task<IActionResult> RefreshSession()
    {
        var refreshToken = Request.Cookies[RefreshCookie];
        var csrfCookie = Request.Cookies[CsrfCookie];
        var csrfHeader = Request.Headers["X-CSRF-Token"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(refreshToken) ||
            string.IsNullOrWhiteSpace(csrfCookie) ||
            string.IsNullOrWhiteSpace(csrfHeader) ||
            !FixedTimeEquals(csrfCookie, csrfHeader))
        {
            ClearSessionCookies();
            return Unauthorized(new { message = "Refresh session is unavailable." });
        }

        var refreshHash = HashToken(refreshToken);
        var sessionId = await _context.UserSessions
            .Where(item => item.RefreshTokenHash == refreshHash ||
                item.PreviousRefreshTokenHash == refreshHash)
            .Select(item => (Guid?)item.Id)
            .FirstOrDefaultAsync();
        sessionId ??= await _context.UserSessionRefreshTokens
            .Where(token => token.TokenHash == refreshHash)
            .Select(token => (Guid?)token.UserSessionId)
            .FirstOrDefaultAsync();

        if (!sessionId.HasValue)
        {
            ClearSessionCookies();
            return Unauthorized(new { message = "Refresh session is unavailable." });
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        await using var transaction = await _context.Database
            .BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        var session = await _context.UserSessions
            .FromSqlInterpolated(
                $"SELECT * FROM UserSessions WHERE Id = {sessionId.Value} FOR UPDATE")
            .Include(item => item.User)
            .SingleOrDefaultAsync();
        if (session == null)
        {
            ClearSessionCookies();
            return Unauthorized(new { message = "Refresh session is unavailable." });
        }

        var rotatedHashes = await _context.UserSessionRefreshTokens
            .Where(token => token.UserSessionId == session.Id &&
                token.ExpiresAtUtc > now)
            .Select(token => token.TokenHash)
            .ToListAsync();
        var match = RefreshTokenReusePolicy.Classify(
            refreshHash,
            session.RefreshTokenHash,
            rotatedHashes,
            session.PreviousRefreshTokenHash);
        if (match == RefreshTokenMatch.Reused)
        {
            await _context.UserSessions
                .Where(item => item.UserId == session.UserId && item.RevokedAtUtc == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.RevokedAtUtc, now)
                    .SetProperty(item => item.RevocationReason, "RefreshTokenReuse"));
            await _context.Users
                .Where(user => user.Id == session.UserId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(user => user.TokenVersion, user => user.TokenVersion + 1));
            await transaction.CommitAsync();
            ClearSessionCookies();
            _logger.LogWarning(
                "Refresh-token reuse detected for user {UserId}; all sessions revoked.",
                session.UserId);
            return Unauthorized(new { message = "Session reuse was detected. Sign in again." });
        }

        var absoluteExpiry = session.CreatedAtUtc.AddDays(
            AbsoluteSessionLifetimeDays);
        if (match != RefreshTokenMatch.Current ||
            session.RevokedAtUtc.HasValue || session.ExpiresAtUtc <= now ||
            absoluteExpiry <= now ||
            !FixedTimeEquals(session.CsrfTokenHash, HashToken(csrfHeader)))
        {
            ClearSessionCookies();
            return Unauthorized(new { message = "Refresh session has expired or was revoked." });
        }

        var nextRefreshToken = NewToken();
        var nextCsrfToken = NewToken();
        _context.UserSessionRefreshTokens.Add(new UserSessionRefreshToken
        {
            UserSessionId = session.Id,
            TokenHash = session.RefreshTokenHash,
            RotatedAtUtc = now,
            ExpiresAtUtc = absoluteExpiry
        });
        session.PreviousRefreshTokenHash = null;
        session.RefreshTokenHash = HashToken(nextRefreshToken);
        session.CsrfTokenHash = HashToken(nextCsrfToken);
        session.LastSeenAtUtc = now;
        session.ExpiresAtUtc = now.AddDays(30) < absoluteExpiry
            ? now.AddDays(30)
            : absoluteExpiry;
        await _context.UserSessionRefreshTokens
            .Where(token => token.ExpiresAtUtc <= now)
            .ExecuteDeleteAsync();
        await _context.SaveChangesAsync();
        await transaction.CommitAsync();
        SetSessionCookies(nextRefreshToken, nextCsrfToken, session.ExpiresAtUtc);

        var accessToken = _jwtService.GenerateToken(
            session.User.Id,
            session.User.Email,
            session.User.Role,
            session.User.TokenVersion,
            session.Id);

        return Ok(new
        {
            token = accessToken,
            userId = session.User.Id,
            name = session.User.Name,
            email = session.User.Email,
            role = session.User.Role
        });
    }

    [AllowAnonymous]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        var sessionClaim = User.FindFirstValue("sid");
        if (Guid.TryParse(sessionClaim, out var sessionId))
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            await _context.UserSessions
                .Where(session =>
                    session.Id == sessionId &&
                    session.UserId == GetCurrentUserId() &&
                    session.RevokedAtUtc == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(session => session.RevokedAtUtc, now)
                    .SetProperty(session => session.RevocationReason, "Logout"));
        }
        else
        {
            var refreshToken = Request.Cookies[RefreshCookie];
            var csrfCookie = Request.Cookies[CsrfCookie];
            var csrfHeader = Request.Headers["X-CSRF-Token"].FirstOrDefault();
            if (!string.IsNullOrEmpty(refreshToken))
            {
                if (string.IsNullOrEmpty(csrfHeader) ||
                    string.IsNullOrEmpty(csrfCookie) ||
                    !FixedTimeEquals(csrfCookie, csrfHeader))
                    return Unauthorized();

                var refreshHash = HashToken(refreshToken);
                var csrfHash = HashToken(csrfHeader);
                var now = _timeProvider.GetUtcNow().UtcDateTime;
                var revoked = await _context.UserSessions
                    .Where(session => session.RefreshTokenHash == refreshHash &&
                        session.CsrfTokenHash == csrfHash && session.RevokedAtUtc == null)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(session => session.RevokedAtUtc, now)
                        .SetProperty(session => session.RevocationReason, "Logout"));
                if (revoked == 0 && await _context.UserSessions.AnyAsync(session =>
                    session.RevokedAtUtc == null &&
                    (session.RefreshTokenHash == refreshHash ||
                     session.PreviousRefreshTokenHash == refreshHash ||
                     session.RefreshTokenHistory.Any(token => token.TokenHash == refreshHash))))
                    return Unauthorized();
            }
            else if (User.Identity?.IsAuthenticated != true)
            {
                return Unauthorized();
            }
        }

        ClearSessionCookies();
        return NoContent();
    }

    [Authorize]
    [HttpPost("logout-all")]
    public async Task<IActionResult> LogoutAll()
    {
        var userId = GetCurrentUserId();
        if (userId <= 0)
            return Unauthorized();

        await RevokeAllSessionsAsync(userId, "LogoutAll");
        await _context.Users
            .Where(user => user.Id == userId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(user => user.TokenVersion, user => user.TokenVersion + 1));
        ClearSessionCookies();
        return NoContent();
    }

    [Authorize]
    [HttpGet("sessions")]
    public async Task<IActionResult> GetSessions()
    {
        var userId = GetCurrentUserId();
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var currentSession = User.FindFirstValue("sid");
        var sessions = await _context.UserSessions
            .AsNoTracking()
            .Where(session =>
                session.UserId == userId &&
                session.RevokedAtUtc == null &&
                session.ExpiresAtUtc > now)
            .OrderByDescending(session => session.LastSeenAtUtc)
            .Select(session => new
            {
                session.Id,
                session.DeviceName,
                session.CreatedAtUtc,
                session.LastSeenAtUtc,
                session.ExpiresAtUtc,
                IsCurrent = currentSession == session.Id.ToString()
            })
            .ToListAsync();
        return Ok(sessions);
    }

    [Authorize]
    [HttpDelete("sessions/{sessionId:guid}")]
    public async Task<IActionResult> RevokeSession(Guid sessionId)
    {
        var userId = GetCurrentUserId();
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var updated = await _context.UserSessions
            .Where(session =>
                session.Id == sessionId &&
                session.UserId == userId &&
                session.RevokedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(session => session.RevokedAtUtc, now)
                .SetProperty(session => session.RevocationReason, "UserRevoked"));
        return updated == 0 ? NotFound() : NoContent();
    }

    private async Task<UserSession> CreateSessionAsync(User user)
    {
        var (session, refreshToken, csrfToken) = AddSession(user);
        await _context.SaveChangesAsync();
        SetSessionCookies(refreshToken, csrfToken, session.ExpiresAtUtc);
        return session;
    }

    private (UserSession Session, string RefreshToken, string CsrfToken) AddSession(User user)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var refreshToken = NewToken();
        var csrfToken = NewToken();
        var device = Request.Headers.UserAgent.ToString().Trim();
        if (device.Length > 200)
            device = device[..200];

        var session = new UserSession
        {
            User = user,
            RefreshTokenHash = HashToken(refreshToken),
            CsrfTokenHash = HashToken(csrfToken),
            DeviceName = string.IsNullOrWhiteSpace(device) ? "Unknown device" : device,
            CreatedAtUtc = now,
            LastSeenAtUtc = now,
            ExpiresAtUtc = now.AddDays(30)
        };
        _context.UserSessions.Add(session);
        return (session, refreshToken, csrfToken);
    }

    private async Task RevokeAllSessionsAsync(int userId, string reason)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        await _context.UserSessions
            .Where(session => session.UserId == userId && session.RevokedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(session => session.RevokedAtUtc, now)
                .SetProperty(session => session.RevocationReason, reason));
    }

    private void SetSessionCookies(
        string refreshToken,
        string csrfToken,
        DateTime expiresAtUtc)
    {
        var common = new CookieOptions
        {
            Secure = true,
            SameSite = SameSiteMode.Strict,
            Path = "/api/auth",
            Expires = new DateTimeOffset(expiresAtUtc, TimeSpan.Zero),
            IsEssential = true
        };
        Response.Cookies.Append(RefreshCookie, refreshToken, new CookieOptions
        {
            HttpOnly = true,
            Secure = common.Secure,
            SameSite = common.SameSite,
            Path = common.Path,
            Expires = common.Expires,
            IsEssential = true
        });
        common.HttpOnly = false;
        common.Path = "/";
        Response.Cookies.Append(CsrfCookie, csrfToken, common);
    }

    private void ClearSessionCookies()
    {
        Response.Cookies.Delete(RefreshCookie, new CookieOptions
        {
            Secure = true,
            SameSite = SameSiteMode.Strict,
            Path = "/api/auth"
        });
        Response.Cookies.Delete(CsrfCookie, new CookieOptions
        {
            Secure = true,
            SameSite = SameSiteMode.Strict,
            Path = "/"
        });
    }

    private static string NewToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static bool FixedTimeEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(left),
            Encoding.UTF8.GetBytes(right));

    private static string HashResetToken(string token)
    {
        return Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim())));
    }
}
