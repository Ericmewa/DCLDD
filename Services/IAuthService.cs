using NCBA.DCL.DTOs;

namespace NCBA.DCL.Services;

public class AuthServiceResult
{
    public bool Success { get; set; }
    public int StatusCode { get; set; }
    public object ResponseBody { get; set; } = new { };
    public Dictionary<string, string> ResponseHeaders { get; set; } = new();
}

public interface IAuthService
{
    Task<(int StatusCode, object Body)> RegisterAdminAsync(RegisterAuthDto dto);
    Task<AuthServiceResult> LoginAsync(LoginRequest request, string clientIp, string userAgent, bool isDevelopment);
    Task<AuthServiceResult> VerifyEmailMFAAsync(VerifyEmailMFARequest request, string clientIp);
    Task<AuthServiceResult> ResendMFACodeAsync(ResendMFACodeRequest request, bool isDevelopment);
}