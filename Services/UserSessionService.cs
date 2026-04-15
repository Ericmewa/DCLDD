using NCBA.DCL.Models;

namespace NCBA.DCL.Services;

public class UserSessionService
{
    public const string SessionIdClaimType = "sid";
    public const string SessionExpiredCode = "SESSION_EXPIRED";
    public const string SessionReplacedCode = "SESSION_REPLACED";
    public const string SessionInvalidCode = "SESSION_INVALID";
    public const string UserInactiveCode = "USER_INACTIVE";
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(15);

    public string BeginSession(User user, DateTime now)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        user.ActiveSessionId = sessionId;
        user.IsOnline = true;
        user.LoginTime = now;
        user.LastSeen = now;
        user.UpdatedAt = now;
        return sessionId;
    }

    public void TouchSession(User user, DateTime now)
    {
        user.IsOnline = true;
        user.LoginTime ??= now;
        user.LastSeen = now;
        user.UpdatedAt = now;
    }

    public void EndSession(User user, DateTime now)
    {
        user.ActiveSessionId = null;
        user.IsOnline = false;
        user.LastSeen = now;
        user.UpdatedAt = now;
    }

    public string? GetValidationFailureCode(User? user, string? sessionId, DateTime now)
    {
        if (user == null)
        {
            return SessionInvalidCode;
        }

        if (!user.Active)
        {
            return UserInactiveCode;
        }

        if (string.IsNullOrWhiteSpace(user.ActiveSessionId)
            || string.IsNullOrWhiteSpace(sessionId)
            || !string.Equals(user.ActiveSessionId, sessionId, StringComparison.Ordinal))
        {
            return SessionReplacedCode;
        }

        if (now - user.LastSeen > IdleTimeout)
        {
            return SessionExpiredCode;
        }

        return null;
    }

    public string GetUnauthorizedMessage(string? failureCode)
    {
        return failureCode switch
        {
            SessionExpiredCode => "Your session expired after 15 minutes of inactivity.",
            SessionReplacedCode => "Your account was signed in from another session.",
            UserInactiveCode => "Your account is inactive.",
            SessionInvalidCode => "Your session is invalid. Please sign in again.",
            _ => "Unauthorized request. Please sign in again."
        };
    }
}