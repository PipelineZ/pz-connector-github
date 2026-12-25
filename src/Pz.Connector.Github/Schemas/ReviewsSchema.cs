using System.Text.Json.Serialization;
using Apache.Arrow;
using Apache.Arrow.Types;

namespace Pz.Connector.Github;

/// <summary>One review of one pull request. The payload does not carry the pull request's number; the
/// caller knows it.</summary>
internal sealed record ReviewDto(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("user")] GithubUserDto? User,
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("body")] string? Body,
    [property: JsonPropertyName("commit_id")] string? CommitId,
    [property: JsonPropertyName("submitted_at")] string? SubmittedAt,
    [property: JsonPropertyName("html_url")] string? HtmlUrl);

/// <summary>Arrow shape and row mapping of the `pulls/reviews` entity.</summary>
internal static class ReviewsSchema
{
    public static readonly Schema Schema = new(
    [
        new Field("id", Int64Type.Default, nullable: true),
        new Field("pull_number", Int32Type.Default, nullable: true),
        new Field("author", StringType.Default, nullable: true),
        new Field("state", StringType.Default, nullable: true),
        new Field("body", StringType.Default, nullable: true),
        new Field("commit_id", StringType.Default, nullable: true),
        new Field("submitted_at", new TimestampType(TimeUnit.Microsecond, "UTC"), nullable: true),
        new Field("html_url", StringType.Default, nullable: true),
    ], null);

    public static object?[] ToRow(int pullNumber, ReviewDto dto) =>
    [
        dto.Id,
        pullNumber,
        dto.User?.Login,
        dto.State,
        dto.Body,
        dto.CommitId,
        GithubTimestamps.Parse(dto.SubmittedAt),
        dto.HtmlUrl,
    ];
}
