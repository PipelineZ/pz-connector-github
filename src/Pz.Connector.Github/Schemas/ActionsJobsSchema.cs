using System.Text.Json.Serialization;
using Apache.Arrow;
using Apache.Arrow.Types;

namespace Pz.Connector.Github;

/// <summary>One job of one workflow run attempt.</summary>
internal sealed record ActionsJobDto(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("run_id")] long RunId,
    [property: JsonPropertyName("run_attempt")] int? RunAttempt,
    [property: JsonPropertyName("workflow_name")] string? WorkflowName,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("conclusion")] string? Conclusion,
    [property: JsonPropertyName("head_branch")] string? HeadBranch,
    [property: JsonPropertyName("head_sha")] string? HeadSha,
    [property: JsonPropertyName("runner_name")] string? RunnerName,
    [property: JsonPropertyName("created_at")] string? CreatedAt,
    [property: JsonPropertyName("started_at")] string? StartedAt,
    [property: JsonPropertyName("completed_at")] string? CompletedAt,
    [property: JsonPropertyName("html_url")] string? HtmlUrl);

/// <summary>The jobs list comes in an envelope, like the workflow-runs list.</summary>
internal sealed record ActionsJobsPageDto(
    [property: JsonPropertyName("total_count")] int TotalCount,
    [property: JsonPropertyName("jobs")] ActionsJobDto[]? Jobs);

/// <summary>Arrow shape and row mapping of the `actions/jobs` entity.</summary>
internal static class ActionsJobsSchema
{
    public static readonly Schema Schema = new(
    [
        new Field("id", Int64Type.Default, nullable: true),
        new Field("run_id", Int64Type.Default, nullable: true),
        new Field("run_attempt", Int32Type.Default, nullable: true),
        new Field("workflow_name", StringType.Default, nullable: true),
        new Field("name", StringType.Default, nullable: true),
        new Field("status", StringType.Default, nullable: true),
        new Field("conclusion", StringType.Default, nullable: true),
        new Field("head_branch", StringType.Default, nullable: true),
        new Field("head_sha", StringType.Default, nullable: true),
        new Field("runner_name", StringType.Default, nullable: true),
        new Field("created_at", new TimestampType(TimeUnit.Microsecond, "UTC"), nullable: true),
        new Field("started_at", new TimestampType(TimeUnit.Microsecond, "UTC"), nullable: true),
        new Field("completed_at", new TimestampType(TimeUnit.Microsecond, "UTC"), nullable: true),
        new Field("html_url", StringType.Default, nullable: true),
    ], null);

    public static object?[] ToRow(ActionsJobDto dto) =>
    [
        dto.Id,
        dto.RunId,
        dto.RunAttempt,
        dto.WorkflowName,
        dto.Name,
        dto.Status,
        dto.Conclusion,
        dto.HeadBranch,
        dto.HeadSha,
        dto.RunnerName,
        GithubTimestamps.Parse(dto.CreatedAt),
        GithubTimestamps.Parse(dto.StartedAt),
        GithubTimestamps.Parse(dto.CompletedAt),
        dto.HtmlUrl,
    ];
}
