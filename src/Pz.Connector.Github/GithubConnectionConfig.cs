using System.Globalization;
using System.Security.Cryptography;
using Pz.Connectors.Abstractions;

namespace Pz.Connector.Github;

/// <summary>The typed connection surface: a base API URL (github.com by default, an enterprise
/// server's own host otherwise) and an optional personal-access/installation token. Follows
/// <c>KafkaConnectionConfig</c>'s parse-and-aggregate discipline -- every field is validated before
/// returning, and a single <see cref="List{T}"/> collects every error rather than failing fast.</summary>
internal sealed record GithubConnectionConfig(Uri Url, string? Token, GithubRedactor Redactor, GithubApp? App = null)
{
    private static readonly string[] KnownKeys = ["url", "token", "app_id", "installation_id", "private_key"];
    private static readonly Uri DefaultUrl = new("https://api.github.com");

    public static GithubConnectionConfig? Parse(ConnectorConfig config, List<string> errors)
    {
        var start = errors.Count;

        foreach (var key in config.Values.Keys.Where(k => !KnownKeys.Contains(k, StringComparer.Ordinal)))
        {
            errors.Add($"unknown connection key '{key}'; known keys: {string.Join(", ", KnownKeys)}");
        }

        var url = DefaultUrl;
        var rawUrl = config.GetString("url");
        if (!string.IsNullOrEmpty(rawUrl))
        {
            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var parsed)
                || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
            {
                errors.Add("'url' must be an absolute http/https URL");
            }
            else
            {
                var trimmed = rawUrl.EndsWith('/') ? rawUrl[..^1] : rawUrl;
                url = new Uri(trimmed);
            }
        }

        string? token = null;
        var secrets = new List<string>();
        if (config.Values.TryGetValue("token", out var rawToken) && rawToken is not null)
        {
            var tokenValue = config.GetString("token");
            if (string.IsNullOrWhiteSpace(tokenValue))
            {
                errors.Add("'token' must not be empty");
            }
            else
            {
                token = tokenValue;
                secrets.Add(tokenValue);
            }
        }

        var app = ParseApp(config, token is not null, secrets, errors);
        return errors.Count == start
            ? new GithubConnectionConfig(url, token, new GithubRedactor(secrets), app)
            : null;
    }

    /// <summary>The three keys of a GitHub App, all or none, and never beside a token.</summary>
    private static GithubApp? ParseApp(ConnectorConfig config, bool hasToken, List<string> secrets, List<string> errors)
    {
        string[] keys = ["app_id", "installation_id", "private_key"];
        var set = keys.Where(k => Text(config, k).Length > 0).ToArray();
        if (set.Length == 0)
        {
            return null;
        }

        if (hasToken)
        {
            errors.Add($"set either 'token' or a GitHub App ({string.Join(", ", keys)}), not both");
        }

        if (set.Length < keys.Length)
        {
            errors.Add($"a GitHub App needs {string.Join(", ", keys)}; missing: {string.Join(", ", keys.Except(set))}");
            return null;
        }

        // A key in an environment variable often has its line breaks written as \n.
        var pem = Text(config, "private_key").Replace("\\n", "\n", StringComparison.Ordinal);
        secrets.Add(pem);
        secrets.Add(Text(config, "private_key"));
        if (!long.TryParse(Text(config, "installation_id"), NumberStyles.None, CultureInfo.InvariantCulture, out var installation))
        {
            errors.Add("'installation_id' must be a whole number");
        }

        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(pem);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            // The parser's own message is left out: it may quote the text it could not read.
            errors.Add("'private_key' is not a readable PEM private key; paste the whole .pem file GitHub gave you");
        }

        return new GithubApp(Text(config, "app_id"), installation, pem);
    }

    /// <summary>YAML reads an id as a number; both spellings are the same id.</summary>
    private static string Text(ConnectorConfig config, string key) =>
        config.Values.TryGetValue(key, out var value) ? Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? "" : "";
}
