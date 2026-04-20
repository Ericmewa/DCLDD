using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NCBA.DCL.Services;

public interface IADService
{
    Task<ADResponse> ApiADlogin(UserLogin user);
    Task<ADAuthenticationResult> AuthenticateAsync(string email, string password, CancellationToken cancellationToken = default);
}

public sealed class ADService : IADService
{
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ADService> _logger;

    public ADService(HttpClient httpClient, IConfiguration configuration, ILogger<ADService> logger)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _logger = logger;
    }
    public async Task<ADResponse> ApiADlogin(UserLogin user)
        {
            string? url = _configuration["BaseURL:ADLogin"];
            ADResponse aDResponse = new ADResponse();

            if (string.IsNullOrEmpty(url))
            {
                _logger.LogError("AD Login URL is not configured in appsettings.json.");
                aDResponse.response_code = "500"; // Internal Server Error
                aDResponse.response_message = "AD Login service URL not configured.";
                return aDResponse;
            }

            try
            {
                var request = new HttpRequestMessage(HttpMethod.Post, url);

                var content = new
                {
                    username = user.Username,
                    password = user.Password,
                };

                var jsonContent = new StringContent(JsonSerializer.Serialize(content), Encoding.UTF8, "application/json");
                request.Content = jsonContent;

                string? subscriptionKey = _configuration["APIMSubscription:SubKey"];
                if (!string.IsNullOrEmpty(subscriptionKey))
                {
                    request.Headers.Add("Ocp-Apim-Subscription-Key", subscriptionKey);
                }

                var response = await _httpClient.SendAsync(request);

                if (response.IsSuccessStatusCode)
                {
                    string loginResponse = await response.Content.ReadAsStringAsync();

                    var options = new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true,
                    };

                    if (!string.IsNullOrEmpty(loginResponse))
                    {
                        aDResponse = JsonSerializer.Deserialize<ADResponse>(loginResponse, options) ?? new ADResponse();
                    }

                    if (!string.IsNullOrEmpty(loginResponse))
                    {
                        _logger.LogInformation($"User: {user.Username} :Login Response:" + loginResponse);
                        _logger.LogInformation($"AD Response token field: {(string.IsNullOrEmpty(aDResponse.token) ? "NULL/EMPTY" : "PRESENT")}");
                        if (aDResponse.response_code == "00")
                        {
                            _logger.LogInformation("AD authentication successful!");
                            bool isMemberOfRequiredGroup = false;


                            //if (aDResponse.account_membership.Contains("ncbabank"))
                            //{
                                _logger.LogInformation("User is a member of NCBA Bank and we're in Development ");

                                isMemberOfRequiredGroup = true;
                            //}
                            if (isMemberOfRequiredGroup)
                            {
                                aDResponse.response_code = "200";
                                aDResponse.response_message = "AD authentication and group access granted.";
                            }
                            else
                            {
                                aDResponse.response_code = "403";
                                aDResponse.response_message = "User authenticated but not authorized to access this application (not in required AD group).";
                                _logger.LogWarning($"User {user.Username} authenticated but denied access due to group membership.");
                            }
                        }
                        else
                        {
                            _logger.LogInformation($"AD authentication failed: {aDResponse.response_message}");

                        }
                    }
                    else
                    {
                        // Deserialization failed or ADResponse was null unexpectedly
                        _logger.LogError($"Failed to deserialize AD response for user {user.Username}. Response: {loginResponse}");
                        aDResponse.response_code = "500";
                        aDResponse.response_message = "Failed to process AD authentication response.";
                    }
                }
                else
                {
                    // HTTP request itself failed (non-success status code)
                    var errorContent = await response.Content.ReadAsStringAsync();
                    _logger.LogError($"AD authentication API call failed for user {user.Username} with status code: {response.StatusCode}. Error: {errorContent}");
                    aDResponse.response_code = ((int)response.StatusCode).ToString(); // Use actual HTTP status code
                    aDResponse.response_message = $"AD authentication API call failed: {errorContent}";
                }
            }
            catch (Exception ex)
            {
                _logger.LogError($"An exception occurred during AD login for user {user.Username}: {ex.Message}", ex);
                aDResponse.response_code = "500"; // Internal Server Error
                aDResponse.response_message = "An unexpected error occurred during AD authentication.";
            }
            return aDResponse;
        }

    public async Task<ADAuthenticationResult> AuthenticateAsync(string email, string password, CancellationToken cancellationToken = default)
    {
        var url = _configuration["BaseURL:ADLogin"];
        if (string.IsNullOrWhiteSpace(url))
        {
            _logger.LogError("BaseURL:ADLogin is not configured.");
            return ADAuthenticationResult.ServiceUnavailable("AD Login service URL not configured.");
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new ADLoginRequest
                    {
                        Username = email,
                        Password = password
                    }),
                    Encoding.UTF8,
                    "application/json")
            };

            var subscriptionKey = _configuration["APIMSubscription:SubKey"];
            if (!string.IsNullOrWhiteSpace(subscriptionKey))
            {
                request.Headers.Add("Ocp-Apim-Subscription-Key", subscriptionKey);
            }

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError(
                    "AD API call failed for {Email}. Url {Url}. Status {StatusCode}. Body: {Body}",
                    email,
                    url,
                    (int)response.StatusCode,
                    responseContent);

                if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                {
                    return ADAuthenticationResult.GroupDenied("You do not have permission to access this application.");
                }

                return ADAuthenticationResult.ServiceUnavailable(
                    $"AD authentication API call failed with status {(int)response.StatusCode}.");
            }

            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            };
            var payload = string.IsNullOrWhiteSpace(responseContent)
                ? new ADLoginResponse()
                : JsonSerializer.Deserialize<ADLoginResponse>(responseContent, options) ?? new ADLoginResponse();

            var normalizedCode = payload.ResponseCode?.Trim();
            if (string.Equals(normalizedCode, "00", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalizedCode, "200", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("AD authentication successful for {Email}", email);
                return ADAuthenticationResult.Success(payload.ResponseMessage);
            }

            if (string.Equals(normalizedCode, "403", StringComparison.OrdinalIgnoreCase))
            {
                return ADAuthenticationResult.GroupDenied(payload.ResponseMessage ?? "Access denied by directory policy.");
            }

            if (string.Equals(normalizedCode, "500", StringComparison.OrdinalIgnoreCase))
            {
                return ADAuthenticationResult.ServiceUnavailable(payload.ResponseMessage ?? "Directory authentication service is unavailable.");
            }

            return ADAuthenticationResult.FromFailure(
                normalizedCode ?? ((int)response.StatusCode).ToString(),
                payload.ResponseMessage ?? "AD authentication failed.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Exception during AD login for {Email}", email);
            return ADAuthenticationResult.ServiceUnavailable("AD authentication service is unavailable.");
        }
    }
}

public sealed class ADAuthenticationResult
{
    public bool Authenticated { get; init; }
    public bool IsGroupDenied { get; init; }
    public bool IsServiceUnavailable { get; init; }
    public string? ResponseCode { get; init; }
    public string? Message { get; init; }

    public static ADAuthenticationResult Success(string? message) => new()
    {
        Authenticated = true,
        ResponseCode = "200",
        Message = message ?? "Authenticated"
    };

    public static ADAuthenticationResult GroupDenied(string message) => new()
    {
        Authenticated = false,
        IsGroupDenied = true,
        ResponseCode = "403",
        Message = message
    };

    public static ADAuthenticationResult ServiceUnavailable(string message) => new()
    {
        Authenticated = false,
        IsServiceUnavailable = true,
        ResponseCode = "500",
        Message = message
    };

    public static ADAuthenticationResult FromFailure(string? responseCode, string message) => new()
    {
        Authenticated = false,
        ResponseCode = responseCode,
        Message = message
    };
}

internal sealed class ADLoginRequest
{
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

internal sealed class ADLoginResponse
{
    [JsonPropertyName("response_code")]
    public string? ResponseCode { get; set; }

    [JsonPropertyName("response_message")]
    public string? ResponseMessage { get; set; }
}