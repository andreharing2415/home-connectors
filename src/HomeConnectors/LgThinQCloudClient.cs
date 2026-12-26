using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using HomeConnectors;

namespace HomeConnectors.Adapters;

/// <summary>
/// Talks to LG's official ThinQ Connect API with a personal access token. Knows
/// nothing about air conditioners: <see cref="LgThinQHomeGateway"/> does.
/// <para>
/// The headers and the public API key are those of LG's own SDK
/// (github.com/thinq-connect/pythinqconnect). The host is the Americas region's.
/// Nothing here logs a header or a token.
/// </para>
/// </summary>
public sealed class LgThinQCloudClient(HttpClient http, IHomeCredentialStore credentials)
{
    public static readonly Uri BaseUri = new("https://api-aic.lgthinq.com/");

    // Published in LG's SDK, the same for every user; the token is the secret.
    private const string ApiKey = "v6GFvkweNo7DK7yD3ylIZ9w52aKBU0eJ7wLXkSR3";

    private readonly HttpClient _http = http ?? throw new ArgumentNullException(nameof(http));
    private readonly IHomeCredentialStore _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));

    public bool IsConfigured => _credentials.Read(HomeProvider.LgThinQ) is { IsComplete: true };

    /// <summary>A GET of <paramref name="path"/>; the reply's <c>response</c>, cloned.</summary>
    public Task<HomeReply<JsonElement>> GetAsync(string path, CancellationToken cancellationToken) =>
        CallAsync(HttpMethod.Get, path, null, cancellationToken);

    /// <summary>One control order to a device. The API takes one resource per call.</summary>
    public Task<HomeReply<JsonElement>> ControlAsync(string deviceId, object order, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentNullException.ThrowIfNull(order);

        return CallAsync(HttpMethod.Post, "devices/" + Uri.EscapeDataString(deviceId) + "/control", order, cancellationToken);
    }

    private async Task<HomeReply<JsonElement>> CallAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        if (_credentials.Read(HomeProvider.LgThinQ) is not { IsComplete: true } stored)
        {
            return Fail(HomeReplyCodes.NotConfigured, "Sem o token da LG ThinQ.");
        }

        using var request = new HttpRequestMessage(method, new Uri(BaseUri, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", stored.Secret.Trim());
        request.Headers.Add("x-api-key", ApiKey);
        request.Headers.Add("x-client-id", stored.AccessId.Trim());
        request.Headers.Add("x-country", stored.Region.Trim().ToUpperInvariant());
        request.Headers.Add("x-message-id", MessageId());
        request.Headers.Add("x-service-phase", "OP");

        if (body is not null)
        {
            request.Headers.Add("x-conditional-control", "true");
            request.Content = JsonContent.Create(body);
        }

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                using var document = JsonDocument.Parse(text);
                return HomeReply.Success(document.RootElement.TryGetProperty("response", out var result) ? result.Clone() : default);
            }

            return Refused(response.StatusCode, text);
        }
        catch (HttpRequestException failure)
        {
            return Fail(HomeReplyCodes.Unreachable, failure.Message);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Fail(HomeReplyCodes.Unreachable, "A LG não respondeu a tempo.");
        }
        catch (JsonException)
        {
            return Fail(HomeReplyCodes.Unreachable, "A LG respondeu algo que não é JSON.");
        }
    }

    /// <summary>LG puts the reason in <c>error.code</c>; the HTTP status alone does not tell a bad token from a sleeping device.</summary>
    private static HomeReply<JsonElement> Refused(HttpStatusCode status, string text)
    {
        var (code, message) = (string.Empty, string.Empty);

        try
        {
            using var document = JsonDocument.Parse(text);

            if (document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                code = error.TryGetProperty("code", out var c) ? c.ToString() : string.Empty;
                message = error.TryGetProperty("message", out var m) ? m.ToString() : string.Empty;
            }
        }
        catch (JsonException)
        {
            // A gateway error page: the status below is all there is.
        }

        return code switch
        {
            "1103" or "1218" or "1302" or "1303" => Fail(HomeReplyCodes.Unauthorized, "A LG recusou o token; crie outro em connect-pat.lgthinq.com."),
            "1222" => Fail(HomeReplyCodes.Unreachable, "O aparelho LG está sem conexão."),
            "1306" => Fail(HomeReplyCodes.Unreachable, "A LG limitou as chamadas; tente daqui a pouco."),
            { Length: > 0 } => Fail(HomeReplyCodes.Rejected, string.Create(CultureInfo.InvariantCulture, $"A LG recusou: {message} ({code}).")),
            _ when status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => Fail(HomeReplyCodes.Unauthorized, "A LG recusou o token."),
            _ => Fail(HomeReplyCodes.Unreachable, string.Create(CultureInfo.InvariantCulture, $"A LG respondeu {(int)status}.")),
        };
    }

    /// <summary>A UUID in URL-safe base64 without padding: 22 characters, as the API demands.</summary>
    private static string MessageId() =>
        Convert.ToBase64String(Guid.NewGuid().ToByteArray())[..22].Replace('+', '-').Replace('/', '_');

    private static HomeReply<JsonElement> Fail(string code, string message) => HomeReply.Failure<JsonElement>(code, message);
}
