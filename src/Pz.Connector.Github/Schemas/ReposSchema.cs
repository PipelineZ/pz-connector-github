using System.Text.Json.Serialization;
using Apache.Arrow;
using Apache.Arrow.Types;

namespace Pz.Connector.Github;

/// <summary>Whether an owner is an organization: the two list their repositories at different paths.</summary>
internal sealed record OwnerDto([property: JsonPropertyName("type")] string? Type);

/// <summary>One item off an owner's repository list.</summary>
internal sealed record RepoListItemDto(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("full_name")] string? FullName,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("private")] bool Private,
    [property: JsonPropertyName("fork")] bool Fork,
    [property: JsonPropertyName("archived")] bool Archived,
    [property: JsonPropertyName("default_branch")] string? DefaultBranch,
    [property: JsonPropertyName("language")] string? Language,
    [property: JsonPropertyName("stargazers_count")] int Stars,
    [property: JsonPropertyName("forks_count")] int Forks,
    [property: JsonPropertyName("open_issues_count")] int OpenIssues,
    [property: JsonPropertyName("size")] long SizeKb,
    [property: JsonPropertyName("created_at")] string? CreatedAt,
    [property: JsonPropertyName("updated_at")] string? UpdatedAt,
    [property: JsonPropertyName("pushed_at")] string? PushedAt,
    [property: JsonPropertyName("html_url")] string? HtmlUrl);

/// <summary>Arrow shape and row mapping of the `{owner}/repos` entity.</summary>
internal static class ReposSchema
{
    public static readonly Schema Schema = new(
    [
        new Field("id", Int64Type.Default, nullable: true),
        new Field("name", StringType.Default, nullable: true),
        new Field("full_name", StringType.Default, nullable: true),
        new Field("description", StringType.Default, nullable: true),
        new Field("private", BooleanType.Default, nullable: true),
        new Field("fork", BooleanType.Default, nullable: true),
        new Field("archived", BooleanType.Default, nullable: true),
        new Field("default_branch", StringType.Default, nullable: true),
        new Field("language", StringType.Default, nullable: true),
        new Field("stars", Int32Type.Default, nullable: true),
        new Field("forks", Int32Type.Default, nullable: true),
        new Field("open_issues", Int32Type.Default, nullable: true),
        new Field("size_kb", Int64Type.Default, nullable: true),
        new Field("created_at", new TimestampType(TimeUnit.Microsecond, "UTC"), nullable: true),
        new Field("updated_at", new TimestampType(TimeUnit.Microsecond, "UTC"), nullable: true),
        new Field("pushed_at", new TimestampType(TimeUnit.Microsecond, "UTC"), nullable: true),
        new Field("html_url", StringType.Default, nullable: true),
    ], null);

    public static object?[] ToRow(RepoListItemDto dto) =>
    [
        dto.Id,
        dto.Name,
        dto.FullName,
        dto.Description,
        dto.Private,
        dto.Fork,
        dto.Archived,
        dto.DefaultBranch,
        dto.Language,
        dto.Stars,
        dto.Forks,
        dto.OpenIssues,
        dto.SizeKb,
        GithubTimestamps.Parse(dto.CreatedAt),
        GithubTimestamps.Parse(dto.UpdatedAt),
        GithubTimestamps.Parse(dto.PushedAt),
        dto.HtmlUrl,
    ];
}
