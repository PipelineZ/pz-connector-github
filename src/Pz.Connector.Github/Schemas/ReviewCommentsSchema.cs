using System.Text.Json.Serialization;
using Apache.Arrow;
using Apache.Arrow.Types;
using Pz.Connectors.Abstractions;

namespace Pz.Connector.Github;

/// <summary>One item off GitHub's review-comments endpoint: a comment on a line of a pull request's diff.</summary>
internal sealed record ReviewCommentDto(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("pull_request_url")] string? PullRequestUrl,
    [property: JsonPropertyName("pull_request_review_id")] long? ReviewId,
    [property: JsonPropertyName("in_reply_to_id")] long? InReplyToId,
    [property: JsonPropertyName("user")] GithubUserDto? User,
    [property: JsonPropertyName("body")] string? Body,
    [property: JsonPropertyName("path")] string? Path,
    [property: JsonPropertyName("line")] int? Line,
    [property: JsonPropertyName("commit_id")] string? CommitId,
    [property: JsonPropertyName("created_at")] string? CreatedAt,
    [property: JsonPropertyName("updated_at")] string? UpdatedAt,
    [property: JsonPropertyName("html_url")] string? HtmlUrl);

/// <summary>Arrow shape and row mapping of the `pulls/comments` entity. `line` is null once the diff the
/// comment sits on is outdated, and for a comment on a whole file.</summary>
internal static class ReviewCommentsSchema
{
    public static readonly Schema Schema = new(
    [
        new Field("id", Int64Type.Default, nullable: true),
        new Field("pull_number", Int32Type.Default, nullable: true),
        new Field("review_id", Int64Type.Default, nullable: true),
        new Field("in_reply_to_id", Int64Type.Default, nullable: true),
        new Field("author", StringType.Default, nullable: true),
        new Field("body", StringType.Default, nullable: true),
        new Field("path", StringType.Default, nullable: true),
        new Field("line", Int32Type.Default, nullable: true),
        new Field("commit_id", StringType.Default, nullable: true),
        new Field("created_at", new TimestampType(TimeUnit.Microsecond, "UTC"), nullable: true),
        new Field("updated_at", new TimestampType(TimeUnit.Microsecond, "UTC"), nullable: true),
        new Field("html_url", StringType.Default, nullable: true),
    ], null);

    public static object?[] ToRow(ReviewCommentDto dto) =>
    [
        dto.Id,
        ParsePullNumber(dto),
        dto.ReviewId,
        dto.InReplyToId,
        dto.User?.Login,
        dto.Body,
        dto.Path,
        dto.Line,
        dto.CommitId,
        GithubTimestamps.Parse(dto.CreatedAt),
        GithubTimestamps.Parse(dto.UpdatedAt),
        dto.HtmlUrl,
    ];

    private static int ParsePullNumber(ReviewCommentDto dto) =>
        int.TryParse(dto.PullRequestUrl?.Split('/').LastOrDefault(), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var number)
            ? number
            : throw new PzConnectorException(
                $"github: review comment '{dto.Id}': cannot parse the pull request number from pull_request_url '{dto.PullRequestUrl}'",
                isTransient: false);
}
