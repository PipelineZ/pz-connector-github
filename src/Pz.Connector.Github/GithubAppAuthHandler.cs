using System.Buffers.Text;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pz.Connectors.Abstractions;

namespace Pz.Connector.Github;

/// <summary>A GitHub App installation: the app signs in with its private key and gets a token that lasts
/// an hour.</summary>
internal sealed record GithubApp(string AppId, long InstallationId, string PrivateKeyPem);

internal sealed record InstallationTokenDto(
    [property: JsonPropertyName("token")] string? Token,
    [property: JsonPropertyName("expires_at")] string? ExpiresAt);

/// <summary>Puts an installation token on every request and replaces it before it expires, so a read may
/// outlast the hour one token lives. The app's own signed assertion only ever goes to the token
/// endpoint.</summary>
internal sealed class GithubAppAuthHandler(
    HttpMessageHandler inner, GithubApp app, Uri baseUri, GithubRedactor redactor, TimeProvider time) : DelegatingHandler(inner)
{
    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expiresAt;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(request, ct).ConfigureAwait(false));
        return await base.SendAsync(request, ct).ConfigureAwait(false);
    }

    private async Task<string> TokenAsync(HttpRequestMessage original, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_token is not null && time.GetUtcNow() < _expiresAt - RenewBefore)
            {
                return _token;
            }

            const string Context = "signing in as a GitHub App";
            var url = new Uri(baseUri, $"app/installations/{app.InstallationId.ToString(CultureInfo.InvariantCulture)}/access_tokens");
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            foreach (var header in original.Headers.Where(h => h.Key != "Authorization"))
            {
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Assertion(app, time.GetUtcNow()));
            using var response = await base.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw await GithubErrors.FromResponseAsync(response, redactor, time, Context).ConfigureAwait(false);
            }

            var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var dto = await JsonSerializer.DeserializeAsync(body, GithubJsonContext.Default.InstallationTokenDto, ct).ConfigureAwait(false);
            if (dto?.Token is not { Length: > 0 } token || GithubTimestamps.Parse(dto.ExpiresAt) is not { } expiresAt)
            {
                throw new PzConnectorException($"github: {Context}: the response carries no token", isTransient: false);
            }

            redactor.Add(token);
            (_token, _expiresAt) = (token, expiresAt);
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The app's assertion: RS256, issued a minute in the past for clock drift, and short of the
    /// ten minutes GitHub allows.</summary>
    internal static string Assertion(GithubApp app, DateTimeOffset now)
    {
        var issued = (now.ToUnixTimeSeconds() - 60).ToString(CultureInfo.InvariantCulture);
        var expires = (now.ToUnixTimeSeconds() + 540).ToString(CultureInfo.InvariantCulture);
        var issuer = JsonSerializer.Serialize(app.AppId, GithubJsonContext.Default.String);
        var signed = Encode("""{"alg":"RS256","typ":"JWT"}""") + "." +
            Encode($$"""{"iat":{{issued}},"exp":{{expires}},"iss":{{issuer}}}""");
        using var rsa = RSA.Create();
        rsa.ImportFromPem(app.PrivateKeyPem);
        return signed + "." + Base64Url.EncodeToString(
            rsa.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    private static string Encode(string json) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json));

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _gate.Dispose(); }
        base.Dispose(disposing);
    }
}
