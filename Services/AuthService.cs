using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using NCBA.DCL.Data;
using NCBA.DCL.DTOs;
using NCBA.DCL.Helpers;
using NCBA.DCL.Models;

namespace NCBA.DCL.Services;

public class AuthService : IAuthService
{
    private const int MFACodeExpiryMinutes = 10;

    private readonly ApplicationDbContext _db;
    private readonly JwtTokenGenerator _jwtTokenGenerator;
    private readonly IMFAService _mfaService;
    private readonly IEmailService _emailService;
    private readonly IADService _adService;
    private readonly UserSessionService _userSessionService;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AuthService> _logger;

    public AuthService(
        ApplicationDbContext db,
        JwtTokenGenerator jwtTokenGenerator,
        IMFAService mfaService,
        IEmailService emailService,
        IADService adService,
        UserSessionService userSessionService,
        IConfiguration configuration,
        ILogger<AuthService> logger)
    {
        _db = db;
        _jwtTokenGenerator = jwtTokenGenerator;
        _mfaService = mfaService;
        _emailService = emailService;
        _adService = adService;
        _userSessionService = userSessionService;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<(int StatusCode, object Body)> RegisterAdminAsync(RegisterAuthDto dto)
    {
        var exists = await _db.Users.FirstOrDefaultAsync(u => u.Email == dto.Email);
        if (exists != null)
        {
            return (400, new { message = "Admin already exists" });
        }

        var admin = new User
        {
            Name = dto.Name,
            Email = dto.Email,
            Password = PasswordHasher.HashPassword(dto.Password),
            Role = UserRole.Admin,
            Active = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _db.Users.Add(admin);
        await _db.SaveChangesAsync();
        return (201, new { message = "Admin registered", admin });
    }

    public async Task<AuthServiceResult> LoginAsync(LoginRequest request, string clientIp, string userAgent, bool isDevelopment)
    {
        try
        {
            var adResult = await _adService.AuthenticateAsync(request.Email, request.Password);
            if (!adResult.Authenticated)
            {
                return HandleFailedADAuthentication(adResult);
            }

            var user = await _db.Users
                .Include(u => u.MFASetup)
                .FirstOrDefaultAsync(u => u.Email == request.Email);

            if (user == null)
            {
                if (!IsAutoProvisionEnabled())
                {
                    return Result(403, new
                    {
                        message = "Authentication succeeded, but no local application profile exists for this email. Contact an administrator."
                    });
                }

                user = await AutoProvisionUserAsync(request.Email);
            }

            if (!user.Active)
            {
                return Result(403, new { message = "Account deactivated. Contact an administrator." });
            }

            if (user.FailedLoginAttempts > 0 || user.IsPasswordLocked || user.PasswordLockedAt.HasValue)
            {
                user.FailedLoginAttempts = 0;
                user.IsPasswordLocked = false;
                user.PasswordLockedAt = null;
                user.UpdatedAt = DateTime.UtcNow;
            }

            return await IssueMFACodeAsync(user, clientIp, userAgent, isDevelopment);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during AD-backed login for {Email}", request.Email);
            return Result(500, new { message = "An unexpected error occurred during login." });
        }
    }

    public async Task<AuthServiceResult> VerifyEmailMFAAsync(VerifyEmailMFARequest request, string clientIp)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(request.SessionToken) || string.IsNullOrWhiteSpace(request.Code))
            {
                return Result(400, new { message = "Session token and code are required" });
            }

            var mfaRecord = await _db.EmailMFACodes
                .Include(e => e.User)
                .FirstOrDefaultAsync(e =>
                    e.SessionToken == request.SessionToken &&
                    !e.IsUsed &&
                    e.ExpiresAt > DateTime.UtcNow);

            if (mfaRecord == null)
            {
                _logger.LogWarning("Invalid or expired MFA session: {SessionToken}", request.SessionToken);
                return Result(400, new { message = "Invalid or expired MFA session" });
            }

            if (!VerifyCode(request.Code, mfaRecord.Code))
            {
                await _mfaService.LogMFAAttemptAsync(mfaRecord.UserId, "EMAIL_MFA", false, "Invalid code", clientIp);
                return Result(401, new { message = "Invalid MFA code" });
            }

            mfaRecord.IsUsed = true;
            mfaRecord.VerifiedAt = DateTime.UtcNow;

            var user = mfaRecord.User;
            if (user == null)
            {
                return Result(400, new { message = "User not found for this MFA session" });
            }

            var now = DateTime.UtcNow;
            _userSessionService.BeginSession(user, now);

            var token = _jwtTokenGenerator.GenerateToken(user);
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

            _db.UserLogs.Add(log);
            await _mfaService.LogMFAAttemptAsync(user.Id, "EMAIL_MFA", true, null, clientIp);
            await _db.SaveChangesAsync();

            return Result(200, new LoginResponse
            {
                Token = token,
                IsMFARequired = false,
                MFAMethod = "EMAIL",
                User = MapUser(user)
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error verifying email MFA");
            return Result(500, new { message = "Error verifying MFA code" });
        }
    }

    public async Task<AuthServiceResult> ResendMFACodeAsync(ResendMFACodeRequest request, bool isDevelopment)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(request.SessionToken))
            {
                return Result(400, new { message = "Session token is required" });
            }

            var mfaRecord = await _db.EmailMFACodes
                .Include(e => e.User)
                .FirstOrDefaultAsync(e =>
                    e.SessionToken == request.SessionToken &&
                    !e.IsUsed &&
                    e.ExpiresAt > DateTime.UtcNow);

            if (mfaRecord == null)
            {
                return Result(400, new { message = "Invalid or expired MFA session" });
            }

            var newCode = GenerateSecureCode(6);
            mfaRecord.Code = HashCode(newCode);
            mfaRecord.CreatedAt = DateTime.UtcNow;
            mfaRecord.ExpiresAt = DateTime.UtcNow.AddMinutes(MFACodeExpiryMinutes);

            var emailSent = await SendMFAEmailAsync(mfaRecord.User!.Email, newCode, mfaRecord, isDevelopment);
            if (!emailSent && !isDevelopment)
            {
                return Result(502, new
                {
                    message = "MFA code resend could not be delivered. Check email transport settings and try again."
                });
            }

            LogSMSIntent(mfaRecord.User);
            await _db.SaveChangesAsync();

            return Result(200, new
            {
                message = isDevelopment
                    ? "MFA code regenerated. SMTP delivery is unavailable, so use the development code shown in the UI."
                    : "MFA code resent successfully",
                expiresIn = MFACodeExpiryMinutes * 60,
                devTestCode = isDevelopment ? newCode : null
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error resending MFA code");
            return Result(500, new { message = "Error resending MFA code" });
        }
    }

    private AuthServiceResult HandleFailedADAuthentication(ADAuthenticationResult adResult)
    {
        if (adResult.IsServiceUnavailable)
        {
            _logger.LogError("AD service unavailable: {Message}", adResult.Message);
            return Result(503, new
            {
                message = "Authentication service is temporarily unavailable. Please try again later."
            });
        }

        if (adResult.IsGroupDenied)
        {
            return Result(403, new
            {
                message = "You do not have permission to access this application. Contact your administrator."
            });
        }

        return Result(401, new
        {
            message = "Invalid credentials. Please check your username and password."
        });
    }

    private async Task<AuthServiceResult> IssueMFACodeAsync(User user, string clientIp, string userAgent, bool isDevelopment)
    {
        var mfaCode = GenerateSecureCode(6);
        var mfaCodeHash = HashCode(mfaCode);
        var mfaSessionToken = GenerateMFASessionToken(user.Id);

        var emailMFARecord = new EmailMFACode
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Code = mfaCodeHash,
            SessionToken = mfaSessionToken,
            IsUsed = false,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddMinutes(MFACodeExpiryMinutes),
            IpAddress = clientIp,
            UserAgent = userAgent
        };

        _db.EmailMFACodes.Add(emailMFARecord);
        await _db.SaveChangesAsync();

        var emailSent = await SendMFAEmailAsync(user.Email, mfaCode, emailMFARecord, isDevelopment);
        if (!emailSent && !isDevelopment)
        {
            return Result(502, new
            {
                message = "MFA code could not be delivered. Check email transport settings and try again."
            });
        }

        LogSMSIntent(user);

        var headers = new Dictionary<string, string>();
        if (isDevelopment)
        {
            headers["X-MFA-Code-Dev"] = mfaCode;
            headers["X-MFA-SessionToken-Dev"] = mfaSessionToken;
            _logger.LogInformation(
                "[MFA CODE FOR TESTING] Code: {Code} | Email: {Email} | SessionToken: {SessionToken}",
                mfaCode,
                user.Email,
                mfaSessionToken);
        }

        return new AuthServiceResult
        {
            Success = true,
            StatusCode = 200,
            ResponseHeaders = headers,
            ResponseBody = new LoginResponse
            {
                IsMFARequired = true,
                MFASessionToken = mfaSessionToken,
                MFAMethod = "EMAIL",
                Token = null,
                User = null,
                DevTestCode = isDevelopment ? mfaCode : null
            }
        };
    }

    private async Task<bool> SendMFAEmailAsync(string email, string mfaCode, EmailMFACode record, bool isDevelopment)
    {
        try
        {
            var emailSent = await _emailService.SendEmailVerificationCodeAsync(email, mfaCode, expiryMinutes: MFACodeExpiryMinutes);
            if (emailSent)
            {
                _logger.LogInformation("MFA code sent to email: {Email}", email);
                return true;
            }

            _logger.LogWarning("MFA email dispatch failed for {Email}", email);
            if (!isDevelopment)
            {
                _db.EmailMFACodes.Remove(record);
                await _db.SaveChangesAsync();
                return false;
            }

            _logger.LogWarning("Development fallback enabled for {Email}; returning MFA test code because SMTP delivery is unavailable.", email);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send MFA code to {Email}", email);
            if (!isDevelopment)
            {
                _db.EmailMFACodes.Remove(record);
                await _db.SaveChangesAsync();
                return false;
            }

            _logger.LogWarning("Development fallback enabled for {Email}; returning MFA test code after SMTP exception.", email);
            return true;
        }
    }

    private void LogSMSIntent(User user)
    {
        try
        {
            _logger.LogInformation("MFA code would be sent via SMS for user {UserId}", user.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to log SMS MFA intent");
        }
    }

    private async Task<User> AutoProvisionUserAsync(string email)
    {
        var defaultRole = ParseDefaultRole(_configuration["ActiveDirectory:AutoProvisionDefaultRole"]);
        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = email,
            Name = email.Split('@')[0],
            Password = PasswordHasher.HashPassword(Guid.NewGuid().ToString("N")),
            Role = defaultRole,
            Active = true,
            EmailVerified = true,
            EmailVerifiedAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Auto-provisioned local user for AD account {Email} with role {Role}", email, defaultRole);
        return user;
    }

    private bool IsAutoProvisionEnabled()
    {
        return _configuration.GetValue<bool>("ActiveDirectory:AutoProvisionEnabled");
    }

    private static UserRole ParseDefaultRole(string? configuredRole)
    {
        return Enum.TryParse<UserRole>(configuredRole, true, out var role)
            ? role
            : UserRole.Admin;
    }

    private static string GenerateSecureCode(int length)
    {
        using var random = RandomNumberGenerator.Create();
        var bytes = new byte[4];
        random.GetBytes(bytes);
        return (BitConverter.ToUInt32(bytes, 0) % (uint)Math.Pow(10, length))
            .ToString()
            .PadLeft(length, '0');
    }

    private static string HashCode(string code)
    {
        using var sha256 = SHA256.Create();
        var hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(code));
        return Convert.ToBase64String(hash);
    }

    private static bool VerifyCode(string code, string hash)
    {
        return HashCode(code) == hash;
    }

    private static string GenerateMFASessionToken(Guid userId)
    {
        var tokenBytes = new byte[32];
        RandomNumberGenerator.Fill(tokenBytes);
        return $"{userId}:{Convert.ToBase64String(tokenBytes)}";
    }

    private static UserResponse MapUser(User user)
    {
        return new UserResponse
        {
            Id = user.Id,
            Name = user.Name,
            Email = user.Email,
            Role = user.Role.ToString(),
            IsMFAEnabled = user.IsMFAEnabled
        };
    }

    private static AuthServiceResult Result(int statusCode, object body)
    {
        return new AuthServiceResult
        {
            Success = statusCode is >= 200 and < 300,
            StatusCode = statusCode,
            ResponseBody = body
        };
    }
}