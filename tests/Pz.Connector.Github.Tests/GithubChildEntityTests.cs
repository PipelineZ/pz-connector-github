using System.Net;
using System.Text.Json;
using Apache.Arrow;
using Pz.Connectors.Abstractions;

namespace Pz.Connector.Github.Tests;

/// <summary>Reviews and jobs, which are read per pull request and per workflow run, and the runs list's
/// own lookback.</summary>
public sealed class GithubChildEntityTests
{
    private const string Repo = "/repos/acme/widgets";
    private static readonly DateTimeOffset Now = new(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);

    private static HttpResponseMessage At(DateTimeOffset servedAt, object body, string? next = null)
    {
        var response = FakeHandler.Json(HttpStatusCode.OK, JsonSerializer.Serialize(body),
            next is null ? null : $"<https://api.github.com{next}>; rel=\"next\"");
        response.Headers.Date = servedAt;
        return response;
    }

    private static object Pull(int number, string updatedAt) => new { id = number, number, draft = false, updated_at = updatedAt };

    private static object Review(long id, string? submittedAt) => new { id, state = "APPROVED", submitted_at = submittedAt };

    private static object Run(long id, string status, string createdAt, string updatedAt) =>
        new { id, run_number = 1, status, created_at = createdAt, updated_at = updatedAt };

    private static object Job(long id, long runId, string? completedAt) => new { id, run_id = runId, completed_at = completedAt };

    private static object Runs(params object[] runs) => new { total_count = runs.Length, workflow_runs = runs };

    private static object Jobs(params object[] jobs) => new { total_count = jobs.Length, jobs };

    private static async Task<List<long>> IdsAsync(FakeHandler handler, GithubEntityKind kind, string? watermark, int lookback = 7)
    {
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com") };
        var spec = new DatasetSpec("github", "x", new Dictionary<string, object?>()) { WatermarkValue = watermark };
        var partition = new GithubPartition(client, new GithubDatasetConfig(new EntityRef("acme", "widgets", kind), 100, null, lookback),
            null, spec, GithubRedactor.None, TimeProvider.System);
        var ids = new List<long>();
        await foreach (var batch in partition.ReadAsync(BatchOptions.Default, CancellationToken.None))
        {
            ids.AddRange(((Int64Array)batch.Column(0)).Values.ToArray());
            batch.Dispose();
        }

        return ids;
    }

    private const string PullsUrl = Repo + "/pulls?state=all&sort=updated&direction=desc&per_page=100";

    [Fact]
    public async Task Reviews_come_only_from_pull_requests_updated_since_the_watermark()
    {
        var handler = new FakeHandler();
        handler.Map(PullsUrl, _ => At(Now, new[] { Pull(3, "2026-06-09T00:00:00Z"), Pull(2, "2026-06-08T00:00:00Z"), Pull(1, "2026-06-01T00:00:00Z") }));
        handler.Map($"{Repo}/pulls/3/reviews?per_page=100", _ => At(Now, new[] { Review(30, "2026-06-01T00:00:00Z"), Review(31, "2026-06-09T00:00:00Z") }));
        handler.Map($"{Repo}/pulls/2/reviews?per_page=100", _ => At(Now, new[] { Review(20, "2026-06-08T00:00:00Z") }));

        // Pull 1 is not asked for (an unmapped URL throws), and review 30 is older than the watermark.
        Assert.Equal([31, 20], await IdsAsync(handler, GithubEntityKind.Reviews, "2026-06-05T00:00:00"));
    }

    [Fact]
    public async Task A_review_submitted_after_the_read_began_is_left_for_the_next_run()
    {
        var handler = new FakeHandler();
        handler.Map(PullsUrl, _ => At(Now, new[] { Pull(1, "2026-06-09T00:00:00Z") }));
        handler.Map($"{Repo}/pulls/1/reviews?per_page=100", _ => At(Now, new[] { Review(10, "2026-06-09T00:00:00Z"), Review(11, "2026-06-10T12:00:00Z") }));

        Assert.Equal([10], await IdsAsync(handler, GithubEntityKind.Reviews, null));
    }

    [Fact]
    public async Task A_pull_request_that_moves_to_the_front_during_the_walk_is_still_read()
    {
        var handler = new FakeHandler();
        var walks = 0;
        handler.Map(PullsUrl, _ => walks++ == 0
            ? At(Now, new[] { Pull(2, "2026-06-09T00:00:00Z") })
            : At(Now.AddSeconds(5), new[] { Pull(1, "2026-06-10T12:00:03Z"), Pull(2, "2026-06-09T00:00:00Z") }));
        handler.Map($"{Repo}/pulls/2/reviews?per_page=100", _ => At(Now, new[] { Review(20, "2026-06-09T00:00:00Z") }));
        handler.Map($"{Repo}/pulls/1/reviews?per_page=100", _ => At(Now, new[] { Review(10, "2026-06-08T00:00:00Z") }));

        Assert.Equal([20, 10], await IdsAsync(handler, GithubEntityKind.Reviews, "2026-06-05T00:00:00"));
    }

    private const string RunsUrl = Repo + "/actions/runs?per_page=100";

    [Fact]
    public async Task A_run_created_before_the_watermark_and_finished_after_it_is_read_again()
    {
        var handler = new FakeHandler();
        handler.Map(RunsUrl, _ => At(Now, Runs(
            Run(4, "completed", "2026-06-09T00:00:00Z", "2026-06-09T01:00:00Z"),
            Run(3, "completed", "2026-06-04T00:00:00Z", "2026-06-06T00:00:00Z"),
            Run(2, "completed", "2026-06-03T00:00:00Z", "2026-06-03T01:00:00Z"),
            Run(1, "completed", "2026-05-01T00:00:00Z", "2026-06-07T00:00:00Z")), next: "/never-asked-for"));

        // 2 has not changed. 1 is further back than the lookback, which also ends the paging.
        Assert.Equal([4, 3], await IdsAsync(handler, GithubEntityKind.ActionsRuns, "2026-06-05T00:00:00"));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Lookback_zero_reads_only_runs_created_since_the_watermark()
    {
        var handler = new FakeHandler();
        handler.Map(RunsUrl, _ => At(Now, Runs(
            Run(4, "completed", "2026-06-09T00:00:00Z", "2026-06-09T01:00:00Z"),
            Run(3, "completed", "2026-06-04T00:00:00Z", "2026-06-06T00:00:00Z"))));

        Assert.Equal([4], await IdsAsync(handler, GithubEntityKind.ActionsRuns, "2026-06-05T00:00:00", lookback: 0));
    }

    [Fact]
    public async Task Jobs_come_from_changed_and_from_unfinished_runs()
    {
        var handler = new FakeHandler();
        handler.Map(RunsUrl, _ => At(Now, Runs(
            Run(3, "completed", "2026-06-09T00:00:00Z", "2026-06-09T01:00:00Z"),
            Run(2, "in_progress", "2026-06-04T00:00:00Z", "2026-06-04T00:00:00Z"),
            Run(1, "completed", "2026-06-03T00:00:00Z", "2026-06-03T01:00:00Z"))));
        handler.Map($"{Repo}/actions/runs/3/jobs?filter=all&per_page=100", _ => At(Now, Jobs(Job(30, 3, "2026-06-09T01:00:00Z"))));
        handler.Map($"{Repo}/actions/runs/2/jobs?filter=all&per_page=100", _ => At(Now,
            Jobs(Job(20, 2, "2026-06-04T01:00:00Z"), Job(21, 2, "2026-06-06T00:00:00Z"), Job(22, 2, null))));

        Assert.Equal([30, 21, 22], await IdsAsync(handler, GithubEntityKind.ActionsJobs, "2026-06-05T00:00:00"));
    }

    [Fact]
    public async Task A_run_deleted_after_it_was_listed_has_no_jobs()
    {
        var handler = new FakeHandler();
        handler.Map(RunsUrl, _ => At(Now, Runs(
            Run(2, "completed", "2026-06-09T00:00:00Z", "2026-06-09T00:00:00Z"),
            Run(1, "completed", "2026-06-08T00:00:00Z", "2026-06-08T00:00:00Z"))));
        handler.Map($"{Repo}/actions/runs/2/jobs?filter=all&per_page=100", FakeHandler.Json(HttpStatusCode.NotFound, """{"message":"Not Found"}"""));
        handler.Map($"{Repo}/actions/runs/1/jobs?filter=all&per_page=100", _ => At(Now, Jobs(Job(10, 1, "2026-06-08T00:00:00Z"))));

        Assert.Equal([10], await IdsAsync(handler, GithubEntityKind.ActionsJobs, null));
    }

    [Fact]
    public async Task Review_comments_filter_on_the_server_and_carry_the_pull_request_number()
    {
        var handler = new FakeHandler();
        handler.Map($"{Repo}/pulls/comments?sort=updated&direction=asc&per_page=100&since=2026-06-05T00:00:00Z", _ => At(Now, new[]
        {
            new { id = 7L, pull_request_url = "https://api.github.com/repos/acme/widgets/pulls/42", path = "a.cs", line = (int?)null },
        }));

        Assert.Equal([7], await IdsAsync(handler, GithubEntityKind.ReviewComments, "2026-06-05T00:00:00"));
        Assert.Equal(42, ReviewCommentsSchema.ToRow(new ReviewCommentDto(7, "https://x/pulls/42", null, null, null, null, null, null, null, null, null, null))[1]);
    }

    [Theory]
    [InlineData("Organization", "/orgs/acme/repos")]
    [InlineData("User", "/users/acme/repos")]
    public async Task Repos_are_listed_whole_at_the_owners_own_path(string type, string path)
    {
        var handler = new FakeHandler();
        handler.Map("/users/acme", _ => At(Now, new { type }));
        handler.Map($"{path}?sort=full_name&direction=asc&per_page=100", _ => At(Now, new[]
        {
            new { id = 2L, name = "b", updated_at = "2026-06-09T00:00:00Z" }, new { id = 1L, name = "a", updated_at = "2026-06-01T00:00:00Z" },
        }));
        var connection = GithubConnectionConfig.Parse(new ConnectorConfig(new Dictionary<string, object?>()), [])!;
        await using var source = new GithubSource(connection, new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com") },
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var spec = new DatasetSpec("github", "acme/repos", new Dictionary<string, object?>()) { WatermarkCursor = "pushed_at", WatermarkValue = "2026-06-05T00:00:00" };

        var rows = 0;
        await foreach (var batch in (await source.PlanReadAsync(spec, ReadHints.None, CancellationToken.None)).Single()
            .ReadAsync(BatchOptions.Default, CancellationToken.None))
        {
            rows += batch.Length;
            batch.Dispose();
        }

        Assert.Equal(2, rows); // a push does not touch updated_at, so nothing is dropped here
    }

    [Theory]
    [InlineData("acme/widgets/issues", 3)]
    [InlineData("acme/widgets/actions/runs", -1)]
    [InlineData("acme/widgets/actions/runs", "soon")]
    public void Lookback_is_refused_where_it_means_nothing(string entity, object value)
    {
        var errors = new List<string>();
        Assert.Null(GithubDatasetConfig.Parse(new DatasetSpec("github", entity,
            new Dictionary<string, object?> { ["lookback_days"] = value }), errors));
        Assert.Contains("lookback_days", Assert.Single(errors));
    }
}
