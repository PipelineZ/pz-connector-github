using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Pz.Connectors.Abstractions;

namespace Pz.Connector.Github.Tests;

public sealed class GithubAppAuthTests
{
    private const string TokenPath = "/api/v3/app/installations/77/access_tokens";
    private static readonly RSA Key = RSA.Create(2048);
    private static readonly string Pem = Key.ExportPkcs8PrivateKeyPem();

    private static GithubConnectionConfig? Parse(List<string> errors, params (string Key, object? Value)[] values) =>
        GithubConnectionConfig.Parse(new ConnectorConfig(values.ToDictionary(v => v.Key, v => v.Value)), errors);

    private static GithubConnectionConfig App(string? pem = null) =>
        Parse([], ("url", "https://ghe.example.com/api/v3"), ("app_id", 12345), ("installation_id", 77), ("private_key", pem ?? Pem))!;

    private static HttpResponseMessage Token(string token, DateTimeOffset expires) =>
        FakeHandler.Json(HttpStatusCode.Created, JsonSerializer.Serialize(new { token, expires_at = expires.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ") }));

    [Fact]
    public async Task One_installation_token_serves_every_request_until_it_is_about_to_expire()
    {
        var handler = new FakeHandler();
        var tokens = new Queue<HttpResponseMessage>(
        [
            Token("ghs_first", DateTimeOffset.UtcNow.AddMinutes(4)), // inside the renewal margin already
            Token("ghs_second", DateTimeOffset.UtcNow.AddHours(1)),
        ]);
        var assertions = new List<string>();
        var used = new List<string>();
        handler.Map(TokenPath, r =>
        {
            Assert.Equal(HttpMethod.Post, r.Method);
            Assert.NotEmpty(r.Headers.UserAgent);
            assertions.Add(r.Headers.Authorization!.Parameter!);
            return tokens.Dequeue();
        });
        handler.Map("/api/v3/x", r =>
        {
            used.Add(r.Headers.Authorization!.Parameter!);
            return FakeHandler.Json(HttpStatusCode.OK, "{}");
        });

        using var client = GithubHttpClientFactory.Create(App(), remote: null, transport: handler);
        for (var i = 0; i < 3; i++)
        {
            (await client.GetAsync("x")).Dispose();
        }

        Assert.Equal(["ghs_first", "ghs_second", "ghs_second"], used);
        var parts = assertions[0].Split('.');
        Assert.True(Key.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Base64Url.DecodeFromChars(parts[2]),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1])).RootElement;
        Assert.Equal("12345", claims.GetProperty("iss").GetString());
        Assert.InRange(claims.GetProperty("exp").GetInt64() - claims.GetProperty("iat").GetInt64(), 1, 600);
    }

    [Fact]
    public async Task A_refused_app_fails_the_read_without_the_key_or_a_retry()
    {
        var handler = new FakeHandler();
        handler.Map(TokenPath, FakeHandler.Json(HttpStatusCode.Unauthorized, """{"message":"A JSON web token could not be decoded"}"""));
        var connection = App();
        await using var source = new GithubSource(connection, GithubHttpClientFactory.Create(connection, null, handler), NullLogger.Instance);

        var ex = await Assert.ThrowsAsync<PzConnectorException>(async () => await source.PlanReadAsync(
            new DatasetSpec("github", "acme/widgets/commits", new Dictionary<string, object?>()), ReadHints.None, CancellationToken.None));

        Assert.False(ex.IsTransient);
        Assert.Contains("GitHub App", ex.Message);
        Assert.DoesNotContain("PRIVATE KEY", ex.Message);
    }

    [Fact]
    public async Task A_minted_token_is_redacted_from_later_errors()
    {
        var handler = new FakeHandler();
        handler.Map(TokenPath, Token("ghs_minted", DateTimeOffset.UtcNow.AddHours(1)));
        handler.Map("/api/v3/x", FakeHandler.Json(HttpStatusCode.OK, "{}"));
        var connection = App();
        using var client = GithubHttpClientFactory.Create(connection, null, handler);
        (await client.GetAsync("x")).Dispose();

        Assert.Equal("echo ***", connection.Redactor.Redact("echo ghs_minted"));
    }

    [Fact]
    public void A_key_whose_line_breaks_are_written_as_backslash_n_is_read() =>
        Assert.Equal(Pem, App(Pem.Replace("\n", "\\n")).App!.PrivateKeyPem);

    [Fact]
    public void Half_an_app_a_token_beside_one_and_a_broken_key_are_refused()
    {
        var errors = new List<string>();
        Assert.Null(Parse(errors, ("app_id", 1), ("private_key", Pem)));
        Assert.Contains("missing: installation_id", Assert.Single(errors));

        errors.Clear();
        Assert.Null(Parse(errors, ("app_id", 1), ("installation_id", 2), ("private_key", Pem), ("token", "t0k")));
        Assert.Contains("not both", Assert.Single(errors));

        errors.Clear();
        Assert.Null(Parse(errors, ("app_id", 1), ("installation_id", 2), ("private_key", "not-a-key")));
        Assert.DoesNotContain("not-a-key", Assert.Single(errors));
    }
}
