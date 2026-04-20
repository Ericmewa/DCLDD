using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Hosting;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using System.Text;
using System.Text.Json;
using System.IO;
using System.Net.Http.Headers;

namespace NCBA.DCL.Services;

public class EmailService : IEmailService
{
    private sealed class ResendDeliveryException : Exception
    {
        public int StatusCode { get; }
        public bool IsPermanent { get; }

        public ResendDeliveryException(int statusCode, string message)
            : base(message)
        {
            StatusCode = statusCode;
            IsPermanent = statusCode is 400 or 401 or 403 or 422;
        }
    }

    private const int SmtpAttemptTimeoutMilliseconds = 30000;  // Increased to 30 seconds for slow connections
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ILogger<EmailService> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IWebHostEnvironment? _environment;
    private readonly string? _emailProvider;
    private readonly string? _resendApiKey;
    private readonly string _resendBaseUrl;
    private readonly string _genericEmailBaseUrl;
    private readonly string? _genericEmailAppId;
    private readonly string? _genericEmailApiToken;
    private readonly string[] _genericEmailInternalDomains;
    private readonly string? _smtpHost;
    private readonly int _smtpPort;
    private readonly string? _smtpUser;
    private readonly string? _smtpPass;
    private readonly bool _smtpSecure;
    private readonly string? _emailFrom;
    private readonly string _loginUrl;
    private readonly bool _logOnlyInDevelopment;

    public EmailService(ILogger<EmailService> logger, IConfiguration configuration, IHttpClientFactory httpClientFactory, IWebHostEnvironment? environment = null)
    {
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _environment = environment;

        _emailProvider = FirstNonEmpty(
            configuration["EmailSettings:Provider"],
            Environment.GetEnvironmentVariable("EMAIL_PROVIDER"));

        _resendApiKey = FirstNonEmpty(
            configuration["EmailSettings:ResendApiKey"],
            Environment.GetEnvironmentVariable("RESEND_API_KEY"));

        _resendBaseUrl = FirstNonEmpty(
            configuration["EmailSettings:ResendBaseUrl"],
            Environment.GetEnvironmentVariable("RESEND_BASE_URL"))
            ?? "https://api.resend.com";

        _genericEmailBaseUrl = FirstNonEmpty(
            configuration["GenericEmailAlerts:BaseUrl"],
            Environment.GetEnvironmentVariable("GENERIC_EMAIL_ALERTS_BASE_URL"))
            ?? "https://uatintegrationsistio.ncbagroup.com/generic-email-alerts";

        _genericEmailAppId = FirstNonEmpty(
            configuration["GenericEmailAlerts:AppId"],
            Environment.GetEnvironmentVariable("GENERIC_EMAIL_ALERTS_APP_ID"));

        _genericEmailApiToken = FirstNonEmpty(
            configuration["GenericEmailAlerts:ApiToken"],
            Environment.GetEnvironmentVariable("GENERIC_EMAIL_ALERTS_API_TOKEN"));

        _genericEmailInternalDomains = configuration
            .GetSection("GenericEmailAlerts:InternalDomains")
            .Get<string[]>()?
            .Where(domain => !string.IsNullOrWhiteSpace(domain))
            .Select(domain => domain.Trim().TrimStart('@').ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray()
            ?? ["ncbagroup.com"];

        // Read SMTP configuration from environment or appsettings
        _smtpHost = FirstNonEmpty(
            configuration["EmailSettings:SmtpHost"],
            Environment.GetEnvironmentVariable("SMTP_HOST"),
            Environment.GetEnvironmentVariable("EMAIL_HOST"));

        var smtpPortRaw =
            configuration["EmailSettings:SmtpPort"]
            ?? Environment.GetEnvironmentVariable("SMTP_PORT")
            ?? Environment.GetEnvironmentVariable("EMAIL_PORT");
        _smtpPort = int.TryParse(smtpPortRaw, out var port) ? port : 587;

        _smtpUser = FirstNonEmpty(
            configuration["EmailSettings:SmtpUser"],
            Environment.GetEnvironmentVariable("SMTP_USER"),
            Environment.GetEnvironmentVariable("EMAIL_USER"));

        _smtpPass = FirstNonEmpty(
            configuration["EmailSettings:SmtpPass"],
            Environment.GetEnvironmentVariable("SMTP_PASS"),
            Environment.GetEnvironmentVariable("EMAIL_PASS"));

        var smtpSecureRaw =
            configuration["EmailSettings:SmtpSecure"]
            ?? Environment.GetEnvironmentVariable("SMTP_SECURE");
        if (!string.IsNullOrWhiteSpace(smtpSecureRaw))
        {
            _smtpSecure = smtpSecureRaw.Equals("true", StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            _smtpSecure = _smtpPort == 465 || _smtpPort == 587;
        }

        _emailFrom = FirstNonEmpty(
            configuration["EmailSettings:EmailFrom"],
            Environment.GetEnvironmentVariable("EMAIL_FROM"),
            _smtpUser);

        _loginUrl = FirstNonEmpty(
            configuration["EmailSettings:LoginUrl"],
            configuration["Frontend:LoginUrl"],
            Environment.GetEnvironmentVariable("APP_LOGIN_URL"),
            Environment.GetEnvironmentVariable("APP_URL"))
            ?? "http://localhost:5173/login";

        var logOnlyInDevelopmentRaw =
            configuration["EmailSettings:LogOnlyInDevelopment"]
            ?? Environment.GetEnvironmentVariable("EMAIL_LOG_ONLY_IN_DEVELOPMENT");
        _logOnlyInDevelopment = string.IsNullOrWhiteSpace(logOnlyInDevelopmentRaw)
            || logOnlyInDevelopmentRaw.Equals("true", StringComparison.OrdinalIgnoreCase);

        // Log configuration status
        LogEmailConfig();
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private void LogEmailConfig()
    {
        _logger.LogInformation("📧 Email Service Config: " +
            $"PROVIDER: {(!string.IsNullOrWhiteSpace(_emailProvider) ? _emailProvider : "SMTP")}, " +
            $"GENERIC_EMAIL_ALERTS: {(CanUseGenericEmailAlerts() ? "✅ configured" : "❌ missing")}, " +
            $"RESEND_API_KEY: {(!string.IsNullOrWhiteSpace(_resendApiKey) ? "✅ set" : "❌ missing")}, " +
            $"SMTP_HOST: {(!string.IsNullOrWhiteSpace(_smtpHost) ? "✅ set" : "❌ missing")}, " +
            $"SMTP_PORT: {(_smtpPort > 0 ? "✅ set" : "❌ missing")}, " +
            $"SMTP_USER: {(!string.IsNullOrWhiteSpace(_smtpUser) ? "✅ set" : "❌ missing")}, " +
            $"SMTP_SECURE: {(_smtpSecure ? "✅ true" : "❌ false")}, " +
            $"EMAIL_FROM: {(!string.IsNullOrWhiteSpace(_emailFrom) ? $"✅ {_emailFrom}" : "❌ missing")}, " +
            $"LOGIN_URL: {(!string.IsNullOrWhiteSpace(_loginUrl) ? $"✅ {_loginUrl}" : "❌ missing")}, " +
            $"LOG_ONLY_IN_DEVELOPMENT: {(_logOnlyInDevelopment ? "✅ true" : "❌ false")}");
    }

    private bool CanUseGenericEmailAlerts()
    {
        return !string.IsNullOrWhiteSpace(_genericEmailAppId)
            && !string.IsNullOrWhiteSpace(_genericEmailApiToken)
            && !string.IsNullOrWhiteSpace(_genericEmailBaseUrl);
    }

    private bool IsBankEmailRecipient(string to)
    {
        if (string.IsNullOrWhiteSpace(to))
        {
            return false;
        }

        var atIndex = to.LastIndexOf('@');
        if (atIndex < 0 || atIndex == to.Length - 1)
        {
            return false;
        }

        var domain = to[(atIndex + 1)..].Trim().ToLowerInvariant();
        return _genericEmailInternalDomains.Contains(domain, StringComparer.OrdinalIgnoreCase);
    }

    private bool ShouldUseGenericEmailAlerts(string to)
    {
        return CanUseGenericEmailAlerts() && IsBankEmailRecipient(to);
    }

    private bool CanUseResend()
    {
        return !string.IsNullOrWhiteSpace(_resendApiKey);
    }

    private async Task<bool> SendViaResendAsync(string to, string subject, string htmlBody)
    {
        var sender = FirstNonEmpty(_emailFrom, _smtpUser);
        if (string.IsNullOrWhiteSpace(sender))
        {
            throw new InvalidOperationException("Email sender address is required for Resend delivery.");
        }

        using var client = _httpClientFactory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_resendBaseUrl.TrimEnd('/')}/emails");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _resendApiKey);
        request.Content = new StringContent(
            JsonSerializer.Serialize(new
            {
                from = sender,
                to = new[] { to },
                subject,
                html = htmlBody,
                text = StripHtml(htmlBody)
            }, JsonOptions),
            Encoding.UTF8,
            "application/json");

        using var response = await client.SendAsync(request);
        var responseBody = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            throw new ResendDeliveryException((int)response.StatusCode, $"Resend API returned {(int)response.StatusCode}: {responseBody}");
        }

        _logger.LogInformation("✅ [EMAIL SENT VIA RESEND] To: {To} | Subject: {Subject}", to, subject);
        return true;
    }

    private async Task<bool> SendViaGenericEmailAlertsAsync(string to, string subject, string htmlBody)
    {
        using var client = _httpClientFactory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_genericEmailBaseUrl.TrimEnd('/')}/api/Email/send-simple");
        request.Headers.Add("X-App-Id", _genericEmailAppId);
        request.Headers.Add("X-Api-Token", _genericEmailApiToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(
            JsonSerializer.Serialize(new
            {
                to,
                subject,
                body = htmlBody,
                isHtml = true
            }, JsonOptions),
            Encoding.UTF8,
            "application/json");

        using var response = await client.SendAsync(request);
        var responseBody = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Generic Email Alerts API returned {(int)response.StatusCode}: {responseBody}");
        }

        _logger.LogInformation("✅ [EMAIL SENT VIA GENERIC EMAIL ALERTS] To: {To} | Subject: {Subject}", to, subject);
        return true;
    }

    private string BuildLoginButtonHtml()
    {
        var loginHref = string.IsNullOrWhiteSpace(_loginUrl)
            ? "http://localhost:5173/login"
            : _loginUrl.Trim();

        return $@"
            <div style=""margin: 20px 0;"">
                <a href=""{loginHref}"" data-login-button=""true"" style=""
                    display: inline-block;
                    background-color: #164679;
                    color: #ffffff;
                    text-decoration: none;
                    padding: 10px 18px;
                    border-radius: 6px;
                    font-weight: 600;
                    font-family: Arial, sans-serif;
                "">Login to DCL System</a>
            </div>";
    }

    private string EnsureLoginButtonInEmail(string htmlBody)
    {
        if (string.IsNullOrWhiteSpace(htmlBody))
        {
            return htmlBody;
        }

        if (htmlBody.Contains("data-login-button=\"true\"", StringComparison.OrdinalIgnoreCase))
        {
            return htmlBody;
        }

        var loginButtonHtml = BuildLoginButtonHtml();
        var bodyClosingTag = "</body>";
        var closingIndex = htmlBody.LastIndexOf(bodyClosingTag, StringComparison.OrdinalIgnoreCase);

        if (closingIndex >= 0)
        {
            return htmlBody.Insert(closingIndex, loginButtonHtml + Environment.NewLine);
        }

        return htmlBody + Environment.NewLine + loginButtonHtml;
    }

    private IEnumerable<(string Host, int Port, bool Secure)> GetSmtpDeliveryAttempts()
    {
        if (string.IsNullOrWhiteSpace(_smtpHost) || string.IsNullOrWhiteSpace(_smtpUser))
        {
            yield break;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool TryRegister(string host, int port, bool secure)
        {
            if (string.IsNullOrWhiteSpace(host) || port <= 0)
            {
                return false;
            }

            return seen.Add($"{host}:{port}:{secure}");
        }

        if (TryRegister(_smtpHost, _smtpPort, _smtpSecure))
        {
            yield return (_smtpHost, _smtpPort, _smtpSecure);
        }

        if (_smtpHost.Equals("smtp.gmail.com", StringComparison.OrdinalIgnoreCase))
        {
            if (TryRegister(_smtpHost, 465, true))
            {
                yield return (_smtpHost, 465, true);
            }

            if (TryRegister(_smtpHost, 587, true))
            {
                yield return (_smtpHost, 587, true);
            }
        }
    }

    private static SecureSocketOptions GetSecureSocketOptions(int port, bool secure)
    {
        if (!secure)
        {
            return SecureSocketOptions.None;
        }

        return port switch
        {
            465 => SecureSocketOptions.SslOnConnect,
            587 => SecureSocketOptions.StartTls,
            _ => SecureSocketOptions.Auto
        };
    }

    // ✅ Generic email sending method (aligns with Node.js sendEmail)
    private async Task<bool> SendEmailAsync(string to, string subject, string htmlBody)
    {
        if (string.IsNullOrWhiteSpace(to) || string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(htmlBody))
        {
            throw new ArgumentException("Email parameters: to, subject, and htmlBody are required");
        }

        htmlBody = EnsureLoginButtonInEmail(htmlBody);

        // In development, keep a local copy of the rendered email for inspection.
        if (_environment?.IsDevelopment() == true)
        {
            try
            {
                var logDir = Path.Combine(Directory.GetCurrentDirectory(), "logs", "emails");
                Directory.CreateDirectory(logDir);
                var timestamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff");
                var filename = Path.Combine(logDir, $"email_{timestamp}_{Guid.NewGuid().ToString().Substring(0, 8)}_.html");
               
                var emailLog = $@"<!DOCTYPE html>
<html>
<head>
    <meta charset='utf-8'>
    <style>body {{ font-family: monospace; margin: 20px; }} .header {{ background: #f0f0f0; padding: 10px; margin-bottom: 15px; }} .field {{ margin: 8px 0; }} strong {{ display: inline-block; width: 100px; }}</style>
</head>
<body>
    <div class='header'>
        <h2>📧 Email Log (Development Mode)</h2>
        <div class='field'><strong>Timestamp:</strong> {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss UTC}</div>
    </div>
    <div class='field'><strong>To:</strong> {to}</div>
    <div class='field'><strong>Subject:</strong> {subject}</div>
    <div class='field'><strong>From:</strong> {_emailFrom}</div>
    <hr>
    <h3>Email Body:</h3>
    {htmlBody}
    <hr>
    <p style='color: #666; font-size: 0.9em;'>This file was generated because the application is running in Development mode. No actual email was sent.</p>
</body>
</html>";
               
                await File.WriteAllTextAsync(filename, emailLog, Encoding.UTF8);
                _logger.LogInformation("💾 [DEVELOPMENT MODE] Email logged to file: {File} | To: {To} | Subject: {Subject}", filename, to, subject);
                if (_logOnlyInDevelopment)
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "⚠️ Failed to write development email log");
            }
        }

        if (ShouldUseGenericEmailAlerts(to))
        {
            try
            {
                return await SendViaGenericEmailAlertsAsync(to, subject, htmlBody);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "❌ Generic Email Alerts delivery failed for {To}.", to);
                return false;
            }
        }

        if (CanUseResend())
        {
            try
            {
                return await SendViaResendAsync(to, subject, htmlBody);
            }
            catch (ResendDeliveryException ex) when (ex.IsPermanent)
            {
                _logger.LogError(ex, "❌ Resend email delivery failed permanently for {To}. SMTP fallback skipped because the Resend configuration must be fixed.", to);
                return false;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "⚠️ Resend email delivery failed for {To}. Falling back to SMTP if available.", to);
            }
        }

        Exception? smtpException = null;
        var attemptSummaries = new List<string>();

        _logger.LogInformation(
            "📨 Email dispatch requested. To: {To} | Subject: {Subject} | SMTP: {Host}:{Port} | Secure: {Secure}",
            to,
            subject,
            _smtpHost ?? "<none>",
            _smtpPort,
            _smtpSecure);

        foreach (var attempt in GetSmtpDeliveryAttempts())
        {
            try
            {
                using var client = new SmtpClient();
                var socketOptions = GetSecureSocketOptions(attempt.Port, attempt.Secure);
                client.Timeout = SmtpAttemptTimeoutMilliseconds;

                await client.ConnectAsync(attempt.Host, attempt.Port, socketOptions);

                if (!string.IsNullOrWhiteSpace(_smtpUser) && !string.IsNullOrWhiteSpace(_smtpPass))
                {
                    await client.AuthenticateAsync(_smtpUser, _smtpPass);
                }

                var message = new MimeMessage();
                message.From.Add(MailboxAddress.Parse(_emailFrom ?? _smtpUser));
                message.To.Add(MailboxAddress.Parse(to));
                message.Subject = subject;
                message.Body = new BodyBuilder
                {
                    HtmlBody = htmlBody,
                    TextBody = StripHtml(htmlBody)
                }.ToMessageBody();

                await client.SendAsync(message);
                await client.DisconnectAsync(true);

                _logger.LogInformation(
                    "✅ [EMAIL SENT VIA SMTP] To: {To} | Subject: {Subject} | Transport: {Host}:{Port} | SocketOptions: {SocketOptions}",
                    to,
                    subject,
                    attempt.Host,
                    attempt.Port,
                    socketOptions);
                return true;
            }
            catch (Exception ex)
            {
                smtpException = ex;
                attemptSummaries.Add($"{attempt.Host}:{attempt.Port} ({GetSecureSocketOptions(attempt.Port, attempt.Secure)}) => {ex.GetType().Name}: {ex.Message}");
                _logger.LogWarning(ex,
                    "⚠️ SMTP email delivery failed for {To} via {Host}:{Port} (Secure: {Secure}).",
                    to,
                    attempt.Host,
                    attempt.Port,
                    attempt.Secure);
            }
        }

        if (smtpException != null)
        {
            _logger.LogError(
                smtpException,
                "❌ Failed to send email to {To}. Subject: {Subject}. Attempted transports: {Attempts}",
                to,
                subject,
                attemptSummaries.Count > 0 ? string.Join(" | ", attemptSummaries) : "none");
        }
        else
        {
            _logger.LogWarning("⚠️ No SMTP transport configured for {To}.", to);
        }

        return false;
    }

    private static string StripHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        return System.Text.RegularExpressions.Regex.Replace(html, "<.*?>", string.Empty);
    }

    // ✅ HTML template for checker status changed
    private string GetDeferralSubmittedHtml(string userName, string deferralNumber, string customerName, int daysSought, string recipientRole)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>Deferral Submitted</h2>
                    <p>Hello {userName},</p>
                    <p>A deferral request has been submitted with details below:</p>
                    <ul>
                        <li><strong>Deferral Number:</strong> {deferralNumber}</li>
                        <li><strong>Customer:</strong> {customerName}</li>
                        <li><strong>Days Sought:</strong> {daysSought}</li>
                    </ul>
                    <p><strong>Recipient:</strong> {recipientRole}</p>
                    <p>Please log in to the system to review.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    private string GetDeferralReminderHtml(string userName, string deferralNumber, string customerName)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>Deferral Reminder</h2>
                    <p>Hello {userName},</p>
                    <p>This is a reminder that deferral <strong>{deferralNumber}</strong> for customer <strong>{customerName}</strong> is awaiting your approval.</p>
                    <p>Please log in to the system and take action.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    private string GetDeferralApprovalConfirmationHtml(string userName, string deferralNumber, string customerName, string? nextApproverName, bool isFinalApproval)
    {
        var nextStep = isFinalApproval
            ? "This was the final approval step. The deferral is now fully approved."
            : $"The deferral has now moved to the next approver: <strong>{(string.IsNullOrWhiteSpace(nextApproverName) ? "Next Approver" : nextApproverName)}</strong>.";

        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>Approval Confirmation</h2>
                    <p>Hello {userName},</p>
                    <p>You have successfully approved deferral <strong>{deferralNumber}</strong> for customer <strong>{customerName}</strong>.</p>
                    <p>{nextStep}</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    private string GetDeferralApprovedToRmHtml(string userName, string deferralNumber, string customerName, string? nextApproverName, bool isFinalApproval)
    {
        var nextStep = isFinalApproval
            ? "This was the final approval step. The deferral is now fully approved and will proceed to completion."
            : $"The deferral has moved to the next approver: <strong>{(string.IsNullOrWhiteSpace(nextApproverName) ? "Next Approver" : nextApproverName)}</strong>.";

        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>Deferral Update</h2>
                    <p>Hello {userName},</p>
                    <p>An approver has recorded an approval for deferral <strong>{deferralNumber}</strong> for customer <strong>{customerName}</strong>.</p>
                    <p>{nextStep}</p>
                    <p>Please log in to the system to view details and next steps.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    private string GetDeferralRejectedToRmHtml(string userName, string deferralNumber, string customerName, string rejectionReason, string rejectedByName)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>Deferral Rejected</h2>
                    <p>Hello {userName},</p>
                    <p>Your deferral <strong>{deferralNumber}</strong> for customer <strong>{customerName}</strong> has been rejected by <strong>{rejectedByName}</strong>.</p>
                    <p><strong>Reason:</strong> {rejectionReason}</p>
                    <p>Please review and take the next action in the system.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    private string GetDeferralReturnedToRmHtml(string userName, string deferralNumber, string customerName, string reworkComment, string returnedByName)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>Deferral Returned for Rework</h2>
                    <p>Hello {userName},</p>
                    <p>Your deferral <strong>{deferralNumber}</strong> for customer <strong>{customerName}</strong> has been returned for rework by <strong>{returnedByName}</strong>.</p>
                    <p><strong>Rework instructions:</strong> {reworkComment}</p>
                    <p>Please review and update the deferral in the system.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    private string GetDeferralReturnConfirmationHtml(string userName, string deferralNumber, string customerName, string reworkComment)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>Return for Rework Recorded</h2>
                    <p>Hello {userName},</p>
                    <p>You have successfully returned deferral <strong>{deferralNumber}</strong> for customer <strong>{customerName}</strong> for rework.</p>
                    <p><strong>Instructions sent to RM:</strong> {reworkComment}</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    private string GetDeferralRejectConfirmationHtml(string userName, string deferralNumber, string customerName, string rejectionReason)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>Rejection Recorded</h2>
                    <p>Hello {userName},</p>
                    <p>You have successfully rejected deferral <strong>{deferralNumber}</strong> for customer <strong>{customerName}</strong>.</p>
                    <p><strong>Reason recorded:</strong> {rejectionReason}</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    private string GetDeferralClosedHtml(string userName, string deferralNumber, string customerName, string closedByName, string closeComment)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>Deferral Closed</h2>
                    <p>Hello {userName},</p>
                    <p>Deferral <strong>{deferralNumber}</strong> for customer <strong>{customerName}</strong> has been closed by <strong>{closedByName}</strong>.</p>
                    <p><strong>Comment:</strong> {closeComment}</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    // ✅ HTML template for checker status changed
    private string GetCheckerStatusChangedHtml(string userName, string dclNo, string status)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>DCL Status Update</h2>
                    <p>Hello {userName},</p>
                    <p>Your DCL <strong>{dclNo}</strong> status has been changed to <strong>{status}</strong>.</p>
                    <p>Please log in to the system to review the details.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    private string GetDclSubmittedToRmHtml(string userName, string dclNo, string submittedByName)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>DCL Submitted For RM Review</h2>
                    <p>Hello {userName},</p>
                    <p>DCL <strong>{dclNo}</strong> has been submitted to you for review by <strong>{submittedByName}</strong>.</p>
                    <p>Please log in to the system to review the checklist.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    private string GetDclSubmittedToCoCheckerHtml(string userName, string dclNo, string submittedByName)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>DCL Submitted For Co-Checker Approval</h2>
                    <p>Hello {userName},</p>
                    <p>DCL <strong>{dclNo}</strong> has been submitted to you for approval by <strong>{submittedByName}</strong>.</p>
                    <p>Please log in to the system to review and take action.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    private string GetDclReturnedToCoCreatorHtml(string userName, string dclNo, string submittedByName)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>DCL Returned To Co-Creator</h2>
                    <p>Hello {userName},</p>
                    <p>DCL <strong>{dclNo}</strong> has been sent back to you for review by <strong>{submittedByName}</strong>.</p>
                    <p>Please log in to the system to review the comments and continue processing.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    // ✅ HTML template for extension approval request
    private string GetExtensionApprovalRequestHtml(string userName, string deferralNumber, string requesterName)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>Extension Request</h2>
                    <p>Hello {userName},</p>
                    <p><strong>{requesterName}</strong> has requested an extension for Deferral <strong>{deferralNumber}</strong>.</p>
                    <p>Please review and take action in the system.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    // ✅ HTML template for extension status update
    private string GetExtensionStatusUpdateHtml(string userName, string deferralNumber, string status)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>Extension Request Update</h2>
                    <p>Hello {userName},</p>
                    <p>The extension request for Deferral <strong>{deferralNumber}</strong> has been <strong>{status}</strong>.</p>
                    <p>Please log in to the system to view the details.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    // ✅ HTML template for checker approval
    private string GetCheckerApprovedHtml(string userName, string dclNo, string checkerName)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>DCL Approved</h2>
                    <p>Hello {userName},</p>
                    <p>Your DCL <strong>{dclNo}</strong> has been <strong>approved</strong> by checker <strong>{checkerName}</strong>.</p>
                    <p>Thank you for your submission.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    // ✅ HTML template for checker returned
    private string GetCheckerReturnedHtml(string userName, string dclNo, string checkerName)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>DCL Returned for Revision</h2>
                    <p>Hello {userName},</p>
                    <p>Your DCL <strong>{dclNo}</strong> has been <strong>returned</strong> by checker <strong>{checkerName}</strong> for revision.</p>
                    <p>Please review the feedback and resubmit.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    private string GetFirstApproverReplacedHtml(string userName, string deferralNumber, string customerName, string replacementName)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>Approval Flow Updated</h2>
                    <p>Hello {userName},</p>
                    <p>You are no longer the first approver for deferral <strong>{deferralNumber}</strong> ({customerName}).</p>
                    <p><strong>New first approver:</strong> {replacementName}</p>
                    <p>If you have any questions, please contact the Relationship Manager.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    private string GetFirstApproverAssignedHtml(string userName, string deferralNumber, string customerName, string replacedName)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>New First Approver Assignment</h2>
                    <p>Hello {userName},</p>
                    <p>You have been assigned as the first approver for deferral <strong>{deferralNumber}</strong> ({customerName}).</p>
                    <p><strong>Previous first approver:</strong> {replacedName}</p>
                    <p>Please review and take action in the DCL system.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    private string GetApprovalFlowRemovedHtml(string userName, string deferralNumber, string customerName, string? currentApproverName)
    {
        var currentApproverText = string.IsNullOrWhiteSpace(currentApproverName)
            ? "The approval flow has changed and another approver will now handle the current step."
            : $"<strong>Current approver:</strong> {currentApproverName}";

        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>Approval Flow Updated</h2>
                    <p>Hello {userName},</p>
                    <p>You were removed from the approval flow for deferral <strong>{deferralNumber}</strong> ({customerName}).</p>
                    <p>{currentApproverText}</p>
                    <p>If this change is unexpected, please contact the Relationship Manager.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    private string GetApprovalFlowAddedHtml(string userName, string deferralNumber, string customerName, string assignedRole)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>Added To Approval Flow</h2>
                    <p>Hello {userName},</p>
                    <p>You were added to the approval flow for deferral <strong>{deferralNumber}</strong> ({customerName}).</p>
                    <p><strong>Your role:</strong> {assignedRole}</p>
                    <p>Please review the deferral in the DCL system when it reaches your step.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    private string GetApprovalFlowStepUpdatedHtml(string userName, string deferralNumber, string customerName, string roleLabel)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>Approval Step Updated</h2>
                    <p>Hello {userName},</p>
                    <p>Your approval step for deferral <strong>{deferralNumber}</strong> ({customerName}) was updated.</p>
                    <p><strong>Role:</strong> {roleLabel}</p>
                    <p>Please review the updated approval sequence in the DCL system.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    // ✅ NEW: Email verification code HTML helper
    private string GetEmailVerificationCodeHtml(string verificationCode, int expiryMinutes)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>Email Verification Code</h2>
                    <p>Your email verification code is:</p>
                    <p style=""font-size: 24px; font-weight: bold; color: #164679; letter-spacing: 2px;"">{verificationCode}</p>
                    <p>This code will expire in <strong>{expiryMinutes} minutes</strong>.</p>
                    <p>If you did not request this code, please ignore this email.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    // ✅ NEW: Logout verification HTML helper
    private string GetLogoutVerificationHtml(string userName, string verificationCode, string ipAddress, string userAgent)
    {
        return $@"
            <html>
                <body style=""font-family: Arial, sans-serif; color: #333;"">
                    <h2>Logout Verification Required</h2>
                    <p>Hello {userName},</p>
                    <p>A logout request has been initiated on your account.</p>
                    <p><strong>Verification Code:</strong></p>
                    <p style=""font-size: 20px; font-weight: bold; color: #164679;"">{verificationCode}</p>
                    <p><strong>Login Details:</strong></p>
                    <ul>
                        <li><strong>IP Address:</strong> {ipAddress}</li>
                        <li><strong>Device:</strong> {userAgent}</li>
                        <li><strong>Time:</strong> {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC</li>
                    </ul>
                    <p>If this logout request was not initiated by you, please contact support immediately.</p>
                    <hr>
                    <p>This is an automated email. Please do not reply.</p>
                </body>
            </html>";
    }

    public async Task<bool> SendCheckerStatusChangedAsync(string toEmail, string userName, string dclNo, string status)
    {
        var subject = $"DCL {dclNo} Status Update";
        var htmlBody = GetCheckerStatusChangedHtml(userName, dclNo, status);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendDclSubmittedToRmAsync(string toEmail, string userName, string dclNo, string submittedByName)
    {
        var subject = $"DCL {dclNo} Submitted For Review";
        var htmlBody = GetDclSubmittedToRmHtml(userName, dclNo, submittedByName);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendDclSubmittedToCoCheckerAsync(string toEmail, string userName, string dclNo, string submittedByName)
    {
        var subject = $"DCL {dclNo} Submitted For Approval";
        var htmlBody = GetDclSubmittedToCoCheckerHtml(userName, dclNo, submittedByName);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendDclReturnedToCoCreatorAsync(string toEmail, string userName, string dclNo, string submittedByName)
    {
        var subject = $"DCL {dclNo} Returned To You";
        var htmlBody = GetDclReturnedToCoCreatorHtml(userName, dclNo, submittedByName);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendDeferralSubmittedAsync(string toEmail, string userName, string deferralNumber, string customerName, int daysSought, string recipientRole)
    {
        var subject = $"Deferral Submitted: {deferralNumber}";
        var htmlBody = GetDeferralSubmittedHtml(userName, deferralNumber, customerName, daysSought, recipientRole);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendDeferralReminderAsync(string toEmail, string userName, string deferralNumber, string customerName)
    {
        var subject = $"Reminder: Deferral {deferralNumber} Awaiting Approval";
        var htmlBody = GetDeferralReminderHtml(userName, deferralNumber, customerName);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendDeferralApprovalConfirmationAsync(string toEmail, string userName, string deferralNumber, string customerName, string? nextApproverName, bool isFinalApproval)
    {
        var subject = isFinalApproval
            ? $"Confirmation: Final Approval Recorded for {deferralNumber}"
            : $"Confirmation: You Approved {deferralNumber}";
        var htmlBody = GetDeferralApprovalConfirmationHtml(userName, deferralNumber, customerName, nextApproverName, isFinalApproval);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendDeferralApprovedToRmAsync(string toEmail, string userName, string deferralNumber, string customerName, string? nextApproverName, bool isFinalApproval)
    {
        var subject = isFinalApproval
            ? $"Deferral Approved: Final Approval Recorded for {deferralNumber}"
            : $"Deferral Update: {deferralNumber} moved to next approver";

        var htmlBody = GetDeferralApprovedToRmHtml(userName, deferralNumber, customerName, nextApproverName, isFinalApproval);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendDeferralRejectedToRmAsync(string toEmail, string userName, string deferralNumber, string customerName, string rejectionReason, string rejectedByName)
    {
        var subject = $"Deferral Rejected: {deferralNumber}";
        var htmlBody = GetDeferralRejectedToRmHtml(userName, deferralNumber, customerName, rejectionReason, rejectedByName);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendDeferralReturnedToRmAsync(string toEmail, string userName, string deferralNumber, string customerName, string reworkComment, string returnedByName)
    {
        var subject = $"Deferral Returned for Rework: {deferralNumber}";
        var htmlBody = GetDeferralReturnedToRmHtml(userName, deferralNumber, customerName, reworkComment, returnedByName);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendDeferralReturnConfirmationAsync(string toEmail, string userName, string deferralNumber, string customerName, string reworkComment)
    {
        var subject = $"Confirmation: You Returned {deferralNumber} for Rework";
        var htmlBody = GetDeferralReturnConfirmationHtml(userName, deferralNumber, customerName, reworkComment);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendDeferralRejectConfirmationAsync(string toEmail, string userName, string deferralNumber, string customerName, string rejectionReason)
    {
        var subject = $"Confirmation: You Rejected {deferralNumber}";
        var htmlBody = GetDeferralRejectConfirmationHtml(userName, deferralNumber, customerName, rejectionReason);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendDeferralClosedAsync(string toEmail, string userName, string deferralNumber, string customerName, string closedByName, string closeComment)
    {
        var subject = $"Deferral Closed: {deferralNumber}";
        var htmlBody = GetDeferralClosedHtml(userName, deferralNumber, customerName, closedByName, closeComment);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendExtensionApprovalRequestAsync(string toEmail, string userName, string deferralNumber, string requesterName)
    {
        var subject = $"Extension Request for {deferralNumber}";
        var htmlBody = GetExtensionApprovalRequestHtml(userName, deferralNumber, requesterName);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendExtensionStatusUpdateAsync(string toEmail, string userName, string deferralNumber, string status)
    {
        var subject = $"Extension Update for {deferralNumber}";
        var htmlBody = GetExtensionStatusUpdateHtml(userName, deferralNumber, status);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    // ✅ NEW: Checker approval notification (aligns with Node.js sendCheckerApproved)
    public async Task<bool> SendCheckerApprovedAsync(string toEmail, string userName, string checklistId, string dclNo, string checkerName)
    {
        var subject = $"DCL {dclNo} Approved by Checker";
        var htmlBody = GetCheckerApprovedHtml(userName, dclNo, checkerName);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    // ✅ NEW: Checker returned notification (aligns with Node.js sendCheckerReturned)
    public async Task<bool> SendCheckerReturnedAsync(string toEmail, string userName, string checklistId, string dclNo, string checkerName)
    {
        var subject = $"DCL {dclNo} Returned by Checker";
        var htmlBody = GetCheckerReturnedHtml(userName, dclNo, checkerName);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendFirstApproverReplacedAsync(string toEmail, string userName, string deferralNumber, string customerName, string replacementName)
    {
        var subject = $"First Approver Replaced: {deferralNumber}";
        var htmlBody = GetFirstApproverReplacedHtml(userName, deferralNumber, customerName, replacementName);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendFirstApproverAssignedAsync(string toEmail, string userName, string deferralNumber, string customerName, string replacedName)
    {
        var subject = $"New First Approver Assignment: {deferralNumber}";
        var htmlBody = GetFirstApproverAssignedHtml(userName, deferralNumber, customerName, replacedName);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendApprovalFlowRemovedAsync(string toEmail, string userName, string deferralNumber, string customerName, string? currentApproverName)
    {
        var subject = $"Approval Flow Updated: {deferralNumber}";
        var htmlBody = GetApprovalFlowRemovedHtml(userName, deferralNumber, customerName, currentApproverName);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendApprovalFlowAddedAsync(string toEmail, string userName, string deferralNumber, string customerName, string assignedRole)
    {
        var subject = $"Added To Approval Flow: {deferralNumber}";
        var htmlBody = GetApprovalFlowAddedHtml(userName, deferralNumber, customerName, assignedRole);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    public async Task<bool> SendApprovalFlowStepUpdatedAsync(string toEmail, string userName, string deferralNumber, string customerName, string roleLabel)
    {
        var subject = $"Approval Step Updated: {deferralNumber}";
        var htmlBody = GetApprovalFlowStepUpdatedHtml(userName, deferralNumber, customerName, roleLabel);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    // ✅ NEW: Email verification code notification
    public async Task<bool> SendEmailVerificationCodeAsync(string toEmail, string verificationCode, int expiryMinutes)
    {
        var subject = "Email Verification Code";
        var htmlBody = GetEmailVerificationCodeHtml(verificationCode, expiryMinutes);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }

    // ✅ NEW: Logout verification email notification
    public async Task<bool> SendLogoutVerificationEmailAsync(string toEmail, string userName, string verificationCode, string ipAddress, string userAgent)
    {
        var subject = "Logout Verification Required";
        var htmlBody = GetLogoutVerificationHtml(userName, verificationCode, ipAddress, userAgent);
        return await SendEmailAsync(toEmail, subject, htmlBody);
    }
}
