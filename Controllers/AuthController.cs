using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NCBA.DCL.Data;
using NCBA.DCL.DTOs;
using NCBA.DCL.Helpers;
using NCBA.DCL.Models;
using NCBA.DCL.Services;
using System.Security.Claims;
using System.Text.RegularExpressions;

namespace NCBA.DCL.Controllers;

[ApiController]
[Route("api/admin/auth")]
public class AuthController : ControllerBase
{
    private readonly IAuthService _authService;
    private readonly ApplicationDbContext _context;
    private readonly JwtTokenGenerator _tokenGenerator;
    private readonly IHostEnvironment _hostEnvironment;
    private readonly IMFAService _mfaService;
    private readonly IEmailService _emailService;
    private readonly UserSessionService _userSessionService;
    private readonly ILogger<AuthController> _logger;
    private readonly IADService _adService;

    public AuthController(
        IAuthService authService,
        ApplicationDbContext context,
        JwtTokenGenerator tokenGenerator,
        IHostEnvironment hostEnvironment,
        IMFAService mfaService,
        IEmailService emailService,
        UserSessionService userSessionService,
        ILogger<AuthController> logger,
        IADService adService
        )
    {
        _authService = authService;
        _context = context;
        _tokenGenerator = tokenGenerator;
        _hostEnvironment = hostEnvironment;
        _mfaService = mfaService;
        _emailService = emailService;
        _userSessionService = userSessionService;
        _logger = logger;
        _adService = adService;
    }

    [HttpPost("register")]
    public async Task<IActionResult> RegisterAdmin([FromBody] RegisterAdminRequest request)
    {
        try
        {
            var exists = await _context.Users.AnyAsync(u => u.Email == request.Email);
            if (exists)
            {
                return BadRequest(new { message = "Admin already exists" });
            }

            var admin = new User
            {
                Id = Guid.NewGuid(),
                Name = request.Name,
                Email = request.Email,
                Password = PasswordHasher.HashPassword(request.Password),
                Role = UserRole.Admin,
                Active = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            _context.Users.Add(admin);
            await _context.SaveChangesAsync();

            return StatusCode(201, new
            {
                message = "Admin registered successfully",
                user = new UserResponse
                {
                    Id = admin.Id,
                    Name = admin.Name,
                    Email = admin.Email,
                    Role = admin.Role.ToString(),
                    IsMFAEnabled = false
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error registering admin");
            return StatusCode(500, new { message = "Internal server error" });
        }
    }

    // [HttpPost("login")]
    // public async Task<IActionResult> Login([FromBody] LoginRequest request)
    // {
    //     var result = await _authService.LoginAsync(
    //         request,
    //         GetClientIp(),
    //         Request.Headers["User-Agent"].ToString(),
    //         _hostEnvironment.IsDevelopment());

    //     foreach (var header in result.ResponseHeaders)
    //     {
    //         Response.Headers.Append(header.Key, header.Value);
    //     }

    //     return StatusCode(result.StatusCode, result.ResponseBody);
    // }
    [HttpPost("login")]
    public async Task<IActionResult> ApiADlogin([FromBody] UserLogin userLoginRequest)
    {
        var serviceResult = await _adService.ApiADlogin(userLoginRequest);
        
        if (serviceResult.response_code != "200")
        {
            return Unauthorized(new
            {
                message = serviceResult.response_message ?? "AD Login failed. Invalid credentials or server error."
            });
        }

        string? accountDetailsString = serviceResult.account_details;
        string? adCnRaw = null;
        if (!string.IsNullOrEmpty(accountDetailsString))
        {
            var cnSegment = accountDetailsString
                .Split(',')
                .FirstOrDefault(s => s.StartsWith("CN=", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(cnSegment) && cnSegment.Length > 3)
            {
                adCnRaw = cnSegment.Substring(3).Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(adCnRaw))
        {
            return BadRequest(new { message = "Could not extract user identifier (CN) from AD response." });
        }

        string cleansedAdCn = Regex.Replace(adCnRaw, "[^a-zA-Z0-9]", "");

        // Look up the user in your local DB — AD authenticates, but your app still needs
        // a local User record to attach roles, sessions, logs, and JWT claims to.
        var user = await _context.Users
            .FirstOrDefaultAsync(u => u.Email == userLoginRequest.Username && !u.IsArchived);

        if (user == null)
        {
            return Unauthorized(new { message = "User is not provisioned in the system. Contact an administrator." });
        }

        if (!user.Active)
        {
            return Unauthorized(new { message = "User account is inactive." });
        }

        var now = DateTime.UtcNow;
        
        // Begin session (same as your MFA flow)
        _userSessionService.BeginSession(user, now);

        // Generate JWT token
        var token = _tokenGenerator.GenerateToken(user);

        // Log the successful login
        var log = new UserLog
        {
            Id = Guid.NewGuid(),
            Action = "LOGIN",
            TargetUserId = user.Id,
            TargetEmail = user.Email,
            PerformedById = user.Id,
            PerformedByEmail = user.Email,
            Timestamp = now
        };
        _context.UserLogs.Add(log);
        await _context.SaveChangesAsync();

        _logger.LogInformation($"✅ User {user.Email} successfully logged in via AD");

        return Ok(new LoginResponse
        {
            Token = token,
            IsMFARequired = false,
            MFAMethod = null,
            User = new UserResponse
            {
                Id = user.Id,
                Name = user.Name,
                Email = user.Email,
                Role = user.Role.ToString(),
                IsMFAEnabled = user.IsMFAEnabled
            }
        });
    }
 
    /// <summary>
    /// Verify email MFA code during login
    /// </summary>
    [HttpPost("verify-email-mfa")]
    public async Task<IActionResult> VerifyEmailMFA([FromBody] VerifyEmailMFARequest request)
    {
        var result = await _authService.VerifyEmailMFAAsync(request, GetClientIp());
        return StatusCode(result.StatusCode, result.ResponseBody);
    }

    /// <summary>
    /// Resend MFA code via email
    /// </summary>
    [HttpPost("resend-mfa-code")]
    public async Task<IActionResult> ResendMFACode([FromBody] ResendMFACodeRequest request)
    {
        var result = await _authService.ResendMFACodeAsync(request, _hostEnvironment.IsDevelopment());
        return StatusCode(result.StatusCode, result.ResponseBody);
    }

    // ==================== MFA Endpoints ====================

    [Authorize]
    [HttpPost("mfa/setup")]
    public async Task<IActionResult> SetupMFA([FromBody] SetupMFARequest request)
    {
        try
        {
            var userId = GetCurrentUserId();
            var user = await _context.Users.FindAsync(userId);

            if (user == null)
                return NotFound(new { message = "User not found" });

            // Generate TOTP secret
            var (secret, qrCodeUrl) = await _mfaService.GenerateTotpSecretAsync(user);

            // Generate session token for verification
            var sessionToken = GenerateMFASessionToken(userId);

            return Ok(new SetupMFAResponse
            {
                QRCodeUrl = qrCodeUrl,
                Secret = secret,
                SessionToken = sessionToken,
                Instructions = "Use an authenticator app (Google Authenticator, Authy, Microsoft Authenticator) to scan the QR code or enter the secret manually."
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error setting up MFA");
            return StatusCode(500, new { message = "Error setting up MFA" });
        }
    }

    [Authorize]
    [HttpPost("mfa/verify-setup")]
    public async Task<IActionResult> VerifyMFASetup([FromBody] VerifyMFASetupRequest request)
    {
        try
        {
            var userId = GetCurrentUserId();

            // Verify the TOTP code against the session token
            var (isValid, backupCodes) = await _mfaService.VerifyAndEnableMFAAsync(userId, request.TOTPCode, request.SessionToken);

            if (!isValid)
            {
                await _mfaService.LogMFAAttemptAsync(userId, "SETUP", false, "Invalid TOTP code", GetClientIp());
                return BadRequest(new { message = "Invalid TOTP code. Please try again." });
            }

            await _mfaService.LogMFAAttemptAsync(userId, "SETUP", true, null, GetClientIp());

            return Ok(new VerifyMFAResponse
            {
                IsVerified = true,
                BackupCodes = backupCodes,
                Message = "MFA has been successfully enabled. Save your backup codes in a secure location."
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error verifying MFA setup");
            return StatusCode(500, new { message = "Error verifying MFA setup" });
        }
    }

    [Authorize]
    [HttpPost("mfa/disable")]
    public async Task<IActionResult> DisableMFA([FromBody] DisableMFARequest request)
    {
        try
        {
            var userId = GetCurrentUserId();
            var user = await _context.Users.FindAsync(userId);

            if (user == null)
                return NotFound(new { message = "User not found" });

            // Verify password before disabling MFA
            if (!PasswordHasher.VerifyPassword(request.Password, user.Password))
            {
                return Unauthorized(new { message = "Invalid password" });
            }

            var success = await _mfaService.DisableMFAAsync(userId);

            if (!success)
                return BadRequest(new { message = "Failed to disable MFA" });

            return Ok(new { message = "MFA has been disabled" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error disabling MFA");
            return StatusCode(500, new { message = "Error disabling MFA" });
        }
    }

    [Authorize]
    [HttpPost("mfa/backup-codes")]
    public async Task<IActionResult> GenerateBackupCodes([FromBody] GenerateBackupCodesRequest request)
    {
        try
        {
            var userId = GetCurrentUserId();
            var codes = await _mfaService.GenerateBackupCodesAsync(userId);

            return Ok(new GenerateBackupCodesResponse { BackupCodes = codes });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error generating backup codes");
            return StatusCode(500, new { message = "Error generating backup codes" });
        }
    }

    [Authorize]
    [HttpGet("mfa/status")]
    public async Task<IActionResult> GetMFAStatus()
    {
        try
        {
            var userId = GetCurrentUserId();
            var mfaSetup = await _context.MFASetups.FindAsync(userId);
            var trustedDevices = await _mfaService.GetTrustedDevicesAsync(userId);

            return Ok(new MFAStatusResponse
            {
                IsMFAEnabled = mfaSetup?.IsActive ?? false,
                IsTotpEnabled = mfaSetup?.IsTotpEnabled ?? false,
                IsBackupCodesEnabled = mfaSetup?.IsBackupCodesEnabled ?? false,
                EnabledAt = mfaSetup?.EnabledAt,
                LastTestedAt = mfaSetup?.LastTestedAt,
                TrustedDevices = trustedDevices.Select(td => new TrustedDeviceResponse
                {
                    Id = td.Id,
                    DeviceName = td.DeviceName ?? "Unknown Device",
                    DeviceType = td.DeviceType ?? "Unknown",
                    LastUsedAt = td.LastUsedAt,
                    IsActive = td.IsActive
                }).ToList()
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting MFA status");
            return StatusCode(500, new { message = "Error getting MFA status" });
        }
    }

    [Authorize]
    [HttpPost("mfa/trust-device")]
    public async Task<IActionResult> TrustDevice([FromBody] TrustedDeviceRequest request)
    {
        try
        {
            var userId = GetCurrentUserId();
            var device = await _mfaService.AddTrustedDeviceAsync(userId, request.DeviceFingerprint, request.DeviceName);

            return Ok(new TrustedDeviceResponse
            {
                Id = device.Id,
                DeviceName = device.DeviceName ?? "Unknown",
                DeviceType = device.DeviceType ?? "Unknown",
                LastUsedAt = device.LastUsedAt,
                IsActive = device.IsActive
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error trusting device");
            return StatusCode(500, new { message = "Error trusting device" });
        }
    }

    // ==================== Helper Methods ====================

    private Guid GetCurrentUserId()
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier) ?? User.FindFirst("id");
        return Guid.Parse(userIdClaim?.Value ?? Guid.Empty.ToString());
    }

    private string GetClientIp()
    {
        var forwardedFor = Request.Headers["X-Forwarded-For"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(forwardedFor))
        {
            return forwardedFor.Split(',')[0].Trim();
        }

        return Request.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "Unknown";
    }

    private string GenerateMFASessionToken(Guid userId)
    {
        // Create a temporary session token that includes user ID and expiry
        var tokenString = $"{userId}:{DateTime.UtcNow.AddMinutes(15).Ticks}";
        return Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(tokenString));
    }

    // ==================== Enhanced Security Endpoints ====================

    /// <summary>
    /// Logout endpoint with email verification
    /// Sends verification code to user's email and logs the action
    /// </summary>
    [Authorize]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        try
        {
            var userId = GetCurrentUserId();
            var user = await _context.Users.FindAsync(userId);

            if (user == null)
                return NotFound(new { message = "User not found" });

            var now = DateTime.UtcNow;
            _userSessionService.EndSession(user, now);

            // Immediate logout: record the action and return success.
            var userLog = new UserLog
            {
                Id = Guid.NewGuid(),
                Action = "LOGOUT",
                TargetUserId = userId,
                TargetEmail = user.Email,
                PerformedById = userId,
                PerformedByEmail = user.Email,
                Timestamp = now
            };
            _context.UserLogs.Add(userLog);

            await _context.SaveChangesAsync();

            _logger.LogInformation($"User {user.Email} logged out");

            return Ok(new { message = "Logout successful" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during logout");
            return StatusCode(500, new { message = "Error during logout" });
        }
    }

    /// <summary>
    /// Verify logout with email code
    /// Completes the logout process after email verification
    /// </summary>
    [HttpPost("verify-logout")]
    public async Task<IActionResult> VerifyLogout([FromBody] VerifyLogoutRequest request)
    {
        // Logout verification has been removed. Clients should call POST /api/admin/auth/logout
        return BadRequest(new { message = "Logout verification removed. Call POST /api/admin/auth/logout to logout immediately." });
    }

    /// <summary>
    /// Send email verification code
    /// Used during registration or email change
    /// </summary>
    [HttpPost("send-email-verification")]
    public async Task<IActionResult> SendEmailVerificationCode([FromBody] SendEmailVerificationRequest request)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(request.Email))
                return BadRequest(new { message = "Email is required" });

            // Check if email is already verified
            var existingUser = await _context.Users.FirstOrDefaultAsync(u => u.Email == request.Email);
            if (existingUser?.EmailVerified == true)
                return BadRequest(new { message = "Email is already verified" });

            // Generate 6-digit verification code
            var verificationCode = GenerateSecureCode(6);
            var verificationCodeHash = HashCode(verificationCode);

            // Create email verification record
            var emailVerification = new EmailVerification
            {
                Id = Guid.NewGuid(),
                Email = request.Email,
                Code = verificationCodeHash,
                ExpiresAt = DateTime.UtcNow.AddMinutes(15),
                IsUsed = false,
                CreatedAt = DateTime.UtcNow,
                UserId = existingUser?.Id
            };

            _context.EmailVerifications.Add(emailVerification);
            await _context.SaveChangesAsync();

            // Send verification email
            var emailSent = await _emailService.SendEmailVerificationCodeAsync(request.Email, verificationCode, expiryMinutes: 15);

            if (!emailSent)
            {
                _logger.LogWarning("⚠️ Email verification dispatch failed for {Email}", request.Email);
                return StatusCode(502, new { message = "Verification code could not be delivered. Check email transport settings and try again." });
            }

            _logger.LogInformation($"Email verification code sent to {request.Email}");

            return Ok(new
            {
                message = "Verification code sent to your email",
                expiresIn = 900 // 15 minutes in seconds
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending email verification");
            return StatusCode(500, new { message = "Error sending verification code" });
        }
    }

    /// <summary>
    /// Verify email with code
    /// Completes email verification process
    /// </summary>
    [HttpPost("verify-email")]
    public async Task<IActionResult> VerifyEmail([FromBody] VerifyEmailRequest request)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.Code))
                return BadRequest(new { message = "Email and code are required" });

            // Find the verification record
            var emailVerification = await _context.EmailVerifications
                .FirstOrDefaultAsync(ev =>
                    ev.Email == request.Email &&
                    !ev.IsUsed &&
                    ev.ExpiresAt > DateTime.UtcNow);

            if (emailVerification == null)
                return BadRequest(new { message = "No active verification found for this email" });

            // Verify the code
            var isValidCode = VerifyCode(request.Code, emailVerification.Code);
            if (!isValidCode)
            {
                _logger.LogWarning($"Invalid email verification code for {request.Email}");
                return BadRequest(new { message = "Incorrect verification code" });
            }

            // Mark email as verified
            var user = emailVerification.UserId.HasValue
                ? await _context.Users.FindAsync(emailVerification.UserId.Value)
                : await _context.Users.FirstOrDefaultAsync(u => u.Email == request.Email);

            if (user != null)
            {
                user.EmailVerified = true;
                user.EmailVerifiedAt = DateTime.UtcNow;
            }

            // Mark verification as used
            emailVerification.IsUsed = true;
            emailVerification.VerifiedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            _logger.LogInformation($"Email verified for {request.Email}");

            return Ok(new
            {
                message = "Email verified successfully",
                verifiedAt = DateTime.UtcNow
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error verifying email");
            return StatusCode(500, new { message = "Error verifying email" });
        }
    }

    // ==================== Helper Methods ====================

    /// <summary>
    /// Generate a secure random code (e.g., 6-digit number)
    /// </summary>
    private string GenerateSecureCode(int length = 6)
    {
        using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
        {
            var tokenData = new byte[length];
            rng.GetBytes(tokenData);

            if (length == 6)
            {
                // Generate 6-digit code (000000-999999)
                var code = Math.Abs(BitConverter.ToInt32(tokenData, 0)) % 1000000;
                return code.ToString("D6");
            }

            // Fallback: Base64
            return Convert.ToBase64String(tokenData).Substring(0, length).Replace("/", "0").Replace("+", "1");
        }
    }

    /// <summary>
    /// Hash a code using SHA256 for secure storage
    /// </summary>
    private string HashCode(string code)
    {
        using (var sha256 = System.Security.Cryptography.SHA256.Create())
        {
            var hashedBytes = sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(code));
            return Convert.ToBase64String(hashedBytes);
        }
    }

    /// <summary>
    /// Verify a code against its hash
    /// </summary>
    private bool VerifyCode(string code, string hash)
    {
        try
        {
            var codeHash = HashCode(code);
            return codeHash == hash;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// DTOs for logout and email verification
/// </summary>
public class LogoutSessionDto
{
    public Guid Id { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool IsVerified { get; set; }
}

public class VerifyLogoutRequest
{
    public Guid SessionId { get; set; }
    public string Code { get; set; } = string.Empty;
}

public class SendEmailVerificationRequest
{
    public string Email { get; set; } = string.Empty;
}

public class VerifyEmailRequest
{
    public string Email { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
}
