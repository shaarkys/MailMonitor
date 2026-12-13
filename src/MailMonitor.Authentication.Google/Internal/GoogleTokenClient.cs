using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using MailMonitor.Core.Authentication;

namespace MailMonitor.Authentication.Google.Internal;

/// <summary>Successful token-endpoint response. Token values are secrets and are redacted from <see cref="ToString"/>.</summary>
internal sealed record TokenResponse(
    string AccessToken,
    TimeSpan ExpiresIn,
    string? RefreshToken,
    IReadOnlyList<string>? GrantedScopes,
    string? IdToken,
    TimeSpan? RefreshTokenExpiresIn)
{
    public override string ToString() =>
        $"TokenResponse(expiresIn={ExpiresIn}, refreshToken={(RefreshToken is null ? "none" : "[REDACTED]")}, idToken={(IdToken is null ? "none" : "[REDACTED]")})";
}

/// <summary>OAuth error returned by the token or revocation endpoint (RFC 6749 §5.2). Only the error code is kept.</summary>
internal sealed class OAuthEndpointException : Exception
{
    public OAuthEndpointException(string errorCode, HttpStatusCode statusCode)
        : base($"The token endpoint returned '{errorCode}' (HTTP {(int)statusCode}).")
    {
        ErrorCode = errorCode;
        StatusCode = statusCode;
    }

    public OAuthEndpointException() : this("unknown", HttpStatusCode.BadRequest) { }

    public OAuthEndpointException(string message) : this(message, HttpStatusCode.BadRequest) { }

    public OAuthEndpointException(string message, Exception innerException) : base(message, innerException) => ErrorCode = "unknown";

    /// <summary>Sanitized OAuth error code (ASCII letters, digits and '_' only), or "unknown".</summary>
    public string ErrorCode { get; }

    public HttpStatusCode StatusCode { get; }
}

/// <summary>The endpoint could not be reached or answered with a malformed or oversized response.</summary>
internal sealed class TokenTransportException : Exception
{
    public TokenTransportException(string message) : base(message) { }

    public TokenTransportException(string message, Exception innerException) : base(message, innerException) { }

    public TokenTransportException() { }
}

/// <summary>
/// HTTPS calls to Google's token and revocation endpoints (google.md §2.3–2.5). Requests are
/// form-encoded; responses are size-limited and parsed strictly. Nothing here logs request or
/// response content.
/// </summary>
internal sealed class GoogleTokenClient
{
    private const int MaxJsonDepth = 8;
    private const int MaxStringLength = 16 * 1024;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly GoogleOAuthOptions _options;
    private readonly TimeProvider _timeProvider;

    public GoogleTokenClient(IHttpClientFactory httpClientFactory, GoogleOAuthOptions options, TimeProvider timeProvider)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
        _timeProvider = timeProvider;
    }

    public Task<TokenResponse> ExchangeCodeAsync(
        OAuthProviderRegistration registration,
        string code,
        string codeVerifier,
        Uri redirectUri,
        CancellationToken cancellationToken)
    {
        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"),
            new("code", code),
            new("code_verifier", codeVerifier),
            new("redirect_uri", redirectUri.AbsoluteUri),
        };
        AddClientCredentials(form, registration);
        return PostTokenRequestAsync(registration, form, cancellationToken);
    }

    public Task<TokenResponse> RefreshAsync(OAuthProviderRegistration registration, string refreshToken, CancellationToken cancellationToken)
    {
        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "refresh_token"),
            new("refresh_token", refreshToken),
        };
        AddClientCredentials(form, registration);
        return PostTokenRequestAsync(registration, form, cancellationToken);
    }

    /// <summary>
    /// Revokes the grant (RFC 7009 / Google <c>/revoke</c>). Returns true when Google confirmed the
    /// revocation or reported the token as already invalid.
    /// </summary>
    public async Task<bool> RevokeAsync(OAuthProviderRegistration registration, string token, CancellationToken cancellationToken)
    {
        var endpoint = RequireHttps(registration.RevocationEndpoint, "revocation");
        var form = new List<KeyValuePair<string, string>> { new("token", token) };
        using var response = await SendAsync(endpoint, form, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            return true;
        }

        var error = await TryReadErrorAsync(response, cancellationToken).ConfigureAwait(false);

        // Google answers 400 invalid_token for an already revoked or expired token: nothing is left to revoke.
        if (string.Equals(error, "invalid_token", StringComparison.Ordinal) || string.Equals(error, "invalid_grant", StringComparison.Ordinal))
        {
            return true;
        }

        if ((int)response.StatusCode >= 500)
        {
            throw new TokenTransportException($"The revocation endpoint answered HTTP {(int)response.StatusCode}.");
        }

        throw new OAuthEndpointException(error ?? "unknown", response.StatusCode);
    }

    private static void AddClientCredentials(List<KeyValuePair<string, string>> form, OAuthProviderRegistration registration)
    {
        form.Add(new("client_id", registration.ClientId!));

        // Google Desktop clients: non-confidential installed-app secret, sent when configured (google.md §2.4).
        if (!string.IsNullOrEmpty(registration.ClientSecret))
        {
            form.Add(new("client_secret", registration.ClientSecret));
        }
    }

    internal static Uri RequireHttps(Uri? endpoint, string name)
    {
        if (endpoint is null || !endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(endpoint.UserInfo))
        {
            throw new TokenAcquisitionException(TokenFailureKind.NotConfigured, $"The {name} endpoint of the registration is missing or not an https URL.");
        }

        return endpoint;
    }

    private async Task<TokenResponse> PostTokenRequestAsync(
        OAuthProviderRegistration registration,
        List<KeyValuePair<string, string>> form,
        CancellationToken cancellationToken)
    {
        var endpoint = RequireHttps(registration.TokenEndpoint, "token");
        using var response = await SendAsync(endpoint, form, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = await TryReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
            if (error is null && (int)response.StatusCode >= 500)
            {
                throw new TokenTransportException($"The token endpoint answered HTTP {(int)response.StatusCode}.");
            }

            throw new OAuthEndpointException(error ?? "unknown", response.StatusCode);
        }

        var body = await ReadLimitedAsync(response, cancellationToken).ConfigureAwait(false);
        return ParseTokenResponse(body);
    }

    private async Task<HttpResponseMessage> SendAsync(Uri endpoint, List<KeyValuePair<string, string>> form, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(_options.HttpTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var client = _httpClientFactory.CreateClient(GoogleOAuthConstants.HttpClientName);
        try
        {
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                // Redirects are never followed: a token request must not be re-sent anywhere else.
                response.Dispose();
                throw new TokenTransportException($"The endpoint answered with a redirect (HTTP {(int)response.StatusCode}).");
            }

            return response;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TokenTransportException("The request to the identity provider timed out.", ex);
        }
        catch (HttpRequestException ex)
        {
            // HttpRequestException messages contain no request content; keep only the category.
            throw new TokenTransportException($"The identity provider could not be reached ({ex.HttpRequestError}).", ex);
        }
    }

    private async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is long declared && declared > _options.MaxResponseBytes)
        {
            throw new TokenTransportException("The identity provider's response is too large.");
        }

        using var timeout = new CancellationTokenSource(_options.HttpTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                var buffer = new byte[_options.MaxResponseBytes + 1];
                var total = 0;
                while (total < buffer.Length)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(total), linked.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                }

                if (total > _options.MaxResponseBytes)
                {
                    throw new TokenTransportException("The identity provider's response is too large.");
                }

                return buffer[..total];
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TokenTransportException("Reading the identity provider's response timed out.", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new TokenTransportException("Reading the identity provider's response failed.", ex);
        }
    }

    /// <summary>Reads the RFC 6749 §5.2 <c>error</c> code from an error response; null when absent or malformed.</summary>
    private async Task<string?> TryReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        byte[] body;
        try
        {
            body = await ReadLimitedAsync(response, cancellationToken).ConfigureAwait(false);
        }
        catch (TokenTransportException)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String)
            {
                return SanitizeErrorCode(error.GetString());
            }
        }
        catch (JsonException)
        {
            // Not JSON (e.g. an HTML error page from a proxy): no OAuth error code available.
        }

        return null;
    }

    /// <summary>Keeps OAuth error codes (RFC 6749 allows %x20-21 / %x23-5B / %x5D-7E) to a safe, short subset.</summary>
    internal static string? SanitizeErrorCode(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64)
        {
            return null;
        }

        foreach (var c in value)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
            {
                return null;
            }
        }

        return value;
    }

    internal static TokenResponse ParseTokenResponse(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new TokenTransportException("The token response is not a JSON object.");
            }

            var accessToken = GetString(root, "access_token", required: true)!;
            var tokenType = GetString(root, "token_type", required: true)!;
            if (!string.Equals(tokenType, "Bearer", StringComparison.OrdinalIgnoreCase))
            {
                throw new TokenTransportException("The token response has an unsupported token type.");
            }

            if (!root.TryGetProperty("expires_in", out var expiresElement) || !TryGetSeconds(expiresElement, out var expiresIn) || expiresIn <= 0)
            {
                throw new TokenTransportException("The token response has no valid expires_in.");
            }

            TimeSpan? refreshExpiry = null;
            if (root.TryGetProperty("refresh_token_expires_in", out var refreshExpiresElement))
            {
                refreshExpiry = TryGetSeconds(refreshExpiresElement, out var seconds) && seconds > 0
                    ? TimeSpan.FromSeconds(seconds)
                    : throw new TokenTransportException("The token response has an invalid refresh_token_expires_in.");
            }

            var scope = GetString(root, "scope", required: false);
            var scopes = scope is null
                ? null
                : (IReadOnlyList<string>)scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToArray();

            return new TokenResponse(
                accessToken,
                TimeSpan.FromSeconds(expiresIn),
                GetString(root, "refresh_token", required: false),
                scopes,
                GetString(root, "id_token", required: false),
                refreshExpiry);
        }
        catch (JsonException ex)
        {
            throw new TokenTransportException("The token response is not valid JSON.", ex);
        }
    }

    private static bool TryGetSeconds(JsonElement element, out long seconds)
    {
        seconds = 0;
        return element.ValueKind switch
        {
            JsonValueKind.Number => element.TryGetInt64(out seconds) && seconds <= int.MaxValue,
            JsonValueKind.String => long.TryParse(element.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out seconds) && seconds <= int.MaxValue,
            _ => false,
        };
    }

    private static string? GetString(JsonElement root, string name, bool required)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return required ? throw new TokenTransportException($"The token response has no {name}.") : null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new TokenTransportException($"The token response field {name} is not a string.");
        }

        var value = element.GetString();
        if (value is { Length: > MaxStringLength })
        {
            throw new TokenTransportException($"The token response field {name} is too long.");
        }

        if (string.IsNullOrEmpty(value))
        {
            return required ? throw new TokenTransportException($"The token response field {name} is empty.") : null;
        }

        return value;
    }
}
