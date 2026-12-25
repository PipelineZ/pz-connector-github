using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Apache.Arrow;
using Pz.Connectors.Abstractions;
using Pz.Connectors.Abstractions.Batches;

namespace Pz.Connector.Github;

/// <summary>Reads one GitHub entity kind to completion: builds the first request URL from
/// <paramref name="config"/>/<paramref name="spec"/>'s watermark, follows
/// <see cref="LinkHeaderPaginator.NextUrl"/> page by page, and stops early -- without requesting a
/// further page -- once a page's rows fall at or before the watermark, for the two kinds
/// (pulls, releases) whose list endpoint accepts no server-side `since`-style filter. Every row goes
/// through <see cref="ArrowBatchBuilder"/>; this type never touches an Arrow array builder directly.</summary>
internal sealed class GithubPartition(
    HttpClient client, GithubDatasetConfig config, string? resolvedRef, DatasetSpec spec,
    GithubRedactor redactor, TimeProvider timeProvider) : IDatasetPartition
{
    private readonly DateTimeOffset? _watermark = ParseWatermark(spec, config.Entity.Kind, redactor);

    public async IAsyncEnumerable<RecordBatch> ReadAsync(BatchOptions options, [EnumeratorCancellation] CancellationToken ct)
    {
        var watermarkIso = _watermark?.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var schema = GithubSchemaSelector.For(config.Entity.Kind);
        var builder = new ArrowBatchBuilder(schema, options.TargetBatchBytes, maxRowsPerBatch: options.MaxRowsPerBatch);
        var url = BuildInitialUrl(watermarkIso);
        var stop = false;
        // Captured here: the ambient handle is not guaranteed on whichever thread resumes the iterator.
        var stats = ConnectorStats.Current;

        if (config.Entity.Kind is GithubEntityKind.Reviews or GithubEntityKind.ActionsJobs)
        {
            await foreach (var row in ReadChildRowsAsync(stats, ct).ConfigureAwait(false))
            {
                builder.AppendRow(row);
                if (builder.TryTakeBatch(out var batch))
                {
                    yield return batch!;
                }
            }

            url = null;
        }

        while (url is not null && !stop)
        {
            ct.ThrowIfCancellationRequested();
            using var response = await GetPageAsync(url, stats, ct).ConfigureAwait(false);
            GithubRateLimit.ReportSuccess(stats);

            switch (config.Entity.Kind)
            {
                case GithubEntityKind.Issues:
                {
                    var items = await DeserializePageAsync(response, GithubJsonContext.Default.IssueDtoArray, ct).ConfigureAwait(false);
                    foreach (var item in items)
                    {
                        if (!IssuesSchema.TryToRow(item, out var row))
                        {
                            continue; // pull-request-shaped item: skip, never a stop
                        }

                        builder.AppendRow(row!);
                        if (builder.TryTakeBatch(out var batch))
                        {
                            yield return batch!;
                        }
                    }

                    break;
                }

                case GithubEntityKind.Pulls:
                {
                    var items = await DeserializePageAsync(response, GithubJsonContext.Default.PullDtoArray, ct).ConfigureAwait(false);
                    var sawAtOrBefore = false;
                    foreach (var item in items)
                    {
                        if (IsAtOrBefore(item.UpdatedAt, _watermark))
                        {
                            sawAtOrBefore = true;
                            continue;
                        }

                        builder.AppendRow(PullsSchema.ToRow(item));
                        if (builder.TryTakeBatch(out var batch))
                        {
                            yield return batch!;
                        }
                    }

                    if (sawAtOrBefore)
                    {
                        stop = true;
                    }

                    break;
                }

                case GithubEntityKind.IssueComments:
                {
                    var items = await DeserializePageAsync(response, GithubJsonContext.Default.IssueCommentDtoArray, ct).ConfigureAwait(false);
                    foreach (var item in items)
                    {
                        builder.AppendRow(IssueCommentsSchema.ToRow(item));
                        if (builder.TryTakeBatch(out var batch))
                        {
                            yield return batch!;
                        }
                    }

                    break;
                }

                case GithubEntityKind.Commits:
                {
                    var items = await DeserializePageAsync(response, GithubJsonContext.Default.CommitDtoArray, ct).ConfigureAwait(false);
                    foreach (var item in items)
                    {
                        builder.AppendRow(CommitsSchema.ToRow(item));
                        if (builder.TryTakeBatch(out var batch))
                        {
                            yield return batch!;
                        }
                    }

                    break;
                }

                case GithubEntityKind.Releases:
                {
                    var items = await DeserializePageAsync(response, GithubJsonContext.Default.ReleaseDtoArray, ct).ConfigureAwait(false);
                    var sawAtOrBefore = false;
                    foreach (var item in items)
                    {
                        if (IsAtOrBefore(item.CreatedAt, _watermark))
                        {
                            sawAtOrBefore = true;
                            continue;
                        }

                        builder.AppendRow(ReleasesSchema.ToRow(item));
                        if (builder.TryTakeBatch(out var batch))
                        {
                            yield return batch!;
                        }
                    }

                    if (sawAtOrBefore)
                    {
                        stop = true;
                    }

                    break;
                }

                case GithubEntityKind.ActionsRuns:
                {
                    // Unlike the other list endpoints, workflow runs come wrapped in a
                    // {total_count, workflow_runs} envelope rather than as a bare array.
                    var envelope = await DeserializePageAsync(response, GithubJsonContext.Default.ActionsRunsPageDto, ct).ConfigureAwait(false);
                    foreach (var item in envelope?.WorkflowRuns ?? [])
                    {
                        if (IsBeforeRunFloor(item))
                        {
                            stop = true;
                            break;
                        }

                        if (IsBefore(item.UpdatedAt, _watermark))
                        {
                            continue; // unchanged since the last read, not a stop: the list is by creation
                        }

                        builder.AppendRow(ActionsRunsSchema.ToRow(item));
                        if (builder.TryTakeBatch(out var batch))
                        {
                            yield return batch!;
                        }
                    }

                    break;
                }

                case GithubEntityKind.ReviewComments:
                {
                    var items = await DeserializePageAsync(response, GithubJsonContext.Default.ReviewCommentDtoArray, ct).ConfigureAwait(false);
                    foreach (var item in items)
                    {
                        builder.AppendRow(ReviewCommentsSchema.ToRow(item));
                        if (builder.TryTakeBatch(out var batch))
                        {
                            yield return batch!;
                        }
                    }

                    break;
                }

                case GithubEntityKind.Repos:
                {
                    var items = await DeserializePageAsync(response, GithubJsonContext.Default.RepoListItemDtoArray, ct).ConfigureAwait(false);
                    foreach (var item in items)
                    {
                        builder.AppendRow(ReposSchema.ToRow(item));
                        if (builder.TryTakeBatch(out var batch))
                        {
                            yield return batch!;
                        }
                    }

                    break;
                }

                default:
                    throw new NotSupportedException($"unknown entity kind {config.Entity.Kind}");
            }

            url = stop ? null : LinkHeaderPaginator.NextUrl(response);
        }

        var last = builder.Flush();
        if (last is not null)
        {
            yield return last;
        }
    }

    /// <summary>Reviews and jobs have no list of their own: GitHub serves them per pull request and per
    /// workflow run. So the parents that changed since the watermark are listed first, then each one's
    /// children are read.
    ///
    /// The read ends at the moment it began, by GitHub's clock. The next run starts from the newest
    /// timestamp seen here, so a child that lands on one parent while another is being read would push
    /// that point past siblings nobody has looked at. Such a child is left for the next run.</summary>
    private async IAsyncEnumerable<object?[]> ReadChildRowsAsync(IConnectorStats stats, [EnumeratorCancellation] CancellationToken ct)
    {
        var repo = $"repos/{config.Entity.Owner}/{config.Entity.Repo}";
        if (config.Entity.Kind == GithubEntityKind.Reviews)
        {
            var (pulls, startedAt) = await ChangedPullsAsync(repo, stats, ct).ConfigureAwait(false);
            foreach (var number in pulls)
            {
                await foreach (var page in PagesAsync($"{repo}/pulls/{number}/reviews?per_page={config.PerPage}",
                    GithubJsonContext.Default.ReviewDtoArray, stats, ct).ConfigureAwait(false))
                {
                    foreach (var review in page.Items.Where(r => InWindow(r.SubmittedAt, startedAt)))
                    {
                        yield return ReviewsSchema.ToRow(number, review);
                    }
                }
            }
        }
        else
        {
            var (runs, startedAt) = await ChangedRunsAsync(repo, stats, ct).ConfigureAwait(false);
            foreach (var run in runs)
            {
                // filter=all: a re-run adds an attempt, and the earlier attempts' jobs are rows too.
                await foreach (var page in PagesAsync($"{repo}/actions/runs/{run}/jobs?filter=all&per_page={config.PerPage}",
                    GithubJsonContext.Default.ActionsJobsPageDto, stats, ct, missingIsEmpty: true).ConfigureAwait(false))
                {
                    foreach (var job in (page.Items.Jobs ?? []).Where(j => InWindow(j.CompletedAt, startedAt)))
                    {
                        yield return ActionsJobsSchema.ToRow(job);
                    }
                }
            }
        }
    }

    /// <summary>Pull requests updated since the watermark; a review updates its pull request. An update
    /// during the walk moves a pull request to the front of the list, behind the page being read, so the
    /// front is read again at the end for anything that moved there unseen.</summary>
    private async Task<(IReadOnlyCollection<int> Numbers, DateTimeOffset StartedAt)> ChangedPullsAsync(
        string repo, IConnectorStats stats, CancellationToken ct)
    {
        var url = $"{repo}/pulls?state=all&sort=updated&direction=desc&per_page={config.PerPage}";
        var numbers = new HashSet<int>();
        var startedAt = await WalkAsync(_watermark).ConfigureAwait(false);
        await WalkAsync(startedAt.AddSeconds(-1)).ConfigureAwait(false);
        return (numbers, startedAt);

        async Task<DateTimeOffset> WalkAsync(DateTimeOffset? downTo)
        {
            DateTimeOffset? first = null;
            await foreach (var page in PagesAsync(url, GithubJsonContext.Default.PullDtoArray, stats, ct).ConfigureAwait(false))
            {
                first ??= page.ServedAt;
                foreach (var pull in page.Items)
                {
                    if (IsAtOrBefore(pull.UpdatedAt, downTo))
                    {
                        return first.Value;
                    }

                    numbers.Add(pull.Number);
                }
            }

            return first ?? timeProvider.GetUtcNow();
        }
    }

    /// <summary>Runs that changed since the watermark, and every unfinished one: a job that finishes does
    /// not have to touch its run until the whole run is done.</summary>
    private async Task<(IReadOnlyCollection<long> Runs, DateTimeOffset StartedAt)> ChangedRunsAsync(
        string repo, IConnectorStats stats, CancellationToken ct)
    {
        var ids = new HashSet<long>();
        DateTimeOffset? startedAt = null;
        await foreach (var page in PagesAsync($"{repo}/actions/runs?per_page={config.PerPage}",
            GithubJsonContext.Default.ActionsRunsPageDto, stats, ct).ConfigureAwait(false))
        {
            startedAt ??= page.ServedAt;
            foreach (var run in page.Items.WorkflowRuns ?? [])
            {
                if (IsBeforeRunFloor(run))
                {
                    return (ids, startedAt.Value);
                }

                if (run.Status != "completed" || !IsBefore(run.UpdatedAt, _watermark))
                {
                    ids.Add(run.Id);
                }
            }
        }

        return (ids, startedAt ?? timeProvider.GetUtcNow());
    }

    private async IAsyncEnumerable<(T Items, DateTimeOffset ServedAt)> PagesAsync<T>(string firstUrl, JsonTypeInfo<T> typeInfo,
        IConnectorStats stats, [EnumeratorCancellation] CancellationToken ct, bool missingIsEmpty = false)
        where T : class
    {
        string? url = firstUrl;
        while (url is not null)
        {
            ct.ThrowIfCancellationRequested();
            using var response = await GetPageAsync(url, stats, ct, missingIsEmpty).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                yield break;
            }

            GithubRateLimit.ReportSuccess(stats);
            if (await DeserializePageAsync(response, typeInfo, ct).ConfigureAwait(false) is { } items)
            {
                yield return (items, response.Headers.Date ?? timeProvider.GetUtcNow());
            }

            url = LinkHeaderPaginator.NextUrl(response);
        }
    }

    /// <summary>After the watermark and before the read began. A child with no timestamp yet (a job still
    /// running) is kept: it moves no watermark.</summary>
    private bool InWindow(string? timestamp, DateTimeOffset startedAt) =>
        GithubTimestamps.Parse(timestamp) is not { } at || (at < startedAt && !(at <= _watermark));

    /// <summary>The runs list is newest-created-first and has no "updated since" filter, so an incremental
    /// read walks back <c>lookback_days</c> past the watermark to find runs that finished after it. The
    /// list's own <c>created</c> filter is not used: with it GitHub returns at most 1,000 runs.</summary>
    private bool IsBeforeRunFloor(ActionsRunDto run) =>
        IsBefore(run.CreatedAt, _watermark?.AddDays(-config.LookbackDays));

    private static bool IsBefore(string? itemTimestamp, DateTimeOffset? bound) =>
        GithubTimestamps.Parse(itemTimestamp) < bound;

    private string BuildInitialUrl(string? watermarkIso)
    {
        var owner = config.Entity.Owner;
        var repo = config.Entity.Repo;
        var perPage = config.PerPage;

        return config.Entity.Kind switch
        {
            GithubEntityKind.Issues =>
                $"repos/{owner}/{repo}/issues?state=all&sort=updated&direction=asc&per_page={perPage}"
                + (watermarkIso is null ? "" : $"&since={watermarkIso}"),
            GithubEntityKind.Pulls =>
                $"repos/{owner}/{repo}/pulls?state=all&sort=updated&direction=desc&per_page={perPage}",
            GithubEntityKind.IssueComments =>
                $"repos/{owner}/{repo}/issues/comments?sort=updated&direction=asc&per_page={perPage}"
                + (watermarkIso is null ? "" : $"&since={watermarkIso}"),
            GithubEntityKind.Commits =>
                $"repos/{owner}/{repo}/commits?sha={Uri.EscapeDataString(resolvedRef!)}&per_page={perPage}"
                + (watermarkIso is null ? "" : $"&since={watermarkIso}"),
            GithubEntityKind.Releases =>
                $"repos/{owner}/{repo}/releases?per_page={perPage}",
            GithubEntityKind.ActionsRuns =>
                $"repos/{owner}/{repo}/actions/runs?per_page={perPage}",
            GithubEntityKind.ReviewComments =>
                $"repos/{owner}/{repo}/pulls/comments?sort=updated&direction=asc&per_page={perPage}"
                + (watermarkIso is null ? "" : $"&since={watermarkIso}"),
            GithubEntityKind.Repos =>
                $"{resolvedRef}/repos?sort=full_name&direction=asc&per_page={perPage}",
            GithubEntityKind.Reviews or GithubEntityKind.ActionsJobs => "", // read per parent
            _ => throw new NotSupportedException($"unknown entity kind {config.Entity.Kind}"),
        };
    }

    /// <summary>Issues the page request, classifying every failure the same way as every other GitHub
    /// call in this connector: a non-success response becomes the classified exception from
    /// <see cref="GithubErrors.FromResponseAsync"/>; a transport failure (no HTTP answer at all) is
    /// wrapped via <see cref="GithubErrors.Wrap"/> so the engine can tell it apart from a genuine
    /// application error. The caller's own cancellation is never wrapped.</summary>
    private async Task<HttpResponseMessage> GetPageAsync(string url, IConnectorStats stats, CancellationToken ct,
        bool missingIsEmpty = false)
    {
        HttpResponseMessage response;
        try
        {
            response = await client.GetAsync(url, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw GithubErrors.Wrap(ex, redactor, Context());
        }

        // A workflow run can be deleted between being listed and being read.
        if (!response.IsSuccessStatusCode && !(missingIsEmpty && response.StatusCode == HttpStatusCode.NotFound))
        {
            using (response)
            {
                GithubRateLimit.ReportFailure(response, stats);
                throw await GithubErrors.FromResponseAsync(response, redactor, timeProvider, Context())
                    .ConfigureAwait(false);
            }
        }

        return response;
    }

    /// <summary>Reads and deserializes one page's body, classifying a truncated/malformed body the
    /// same way as a transport failure -- both mean the caller got no usable rows for this page.</summary>
    private async Task<T[]> DeserializePageAsync<T>(HttpResponseMessage response, JsonTypeInfo<T[]> typeInfo, CancellationToken ct) =>
        await DeserializePageAsync<T[]>(response, typeInfo, ct).ConfigureAwait(false) ?? [];

    private async Task<T?> DeserializePageAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> typeInfo, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await JsonSerializer.DeserializeAsync(body, typeInfo, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw GithubErrors.Wrap(ex, redactor, Context());
        }
    }

    private string Context() =>
        config.Entity.Kind == GithubEntityKind.Repos
            ? $"reading {config.Entity.Owner}/repos"
            : $"reading {config.Entity.Owner}/{config.Entity.Repo}/{GithubDatasetConfig.KindName(config.Entity.Kind)}";

    /// <summary>Compares one row's timestamp column against the watermark for the client-side early
    /// stop (pulls/releases, on `updated_at`/`created_at` respectively). A missing watermark or an
    /// unparseable item timestamp is never "at or before" -- the row is kept rather than silently
    /// dropped.</summary>
    private static bool IsAtOrBefore(string? itemTimestamp, DateTimeOffset? watermark)
    {
        if (watermark is null)
        {
            return false;
        }

        var parsed = GithubTimestamps.Parse(itemTimestamp);
        return parsed is not null && parsed <= watermark;
    }

    /// <summary>Validates the pipeline SQL's declared watermark cursor against this kind's actual
    /// cursor column (a mismatch is a clear, non-transient error rather than silent wrong behavior --
    /// this connector always filters on its own hardcoded per-kind column, so a mismatched
    /// <see cref="DatasetSpec.WatermarkCursor"/> would otherwise be silently ignored) and parses the
    /// watermark value. The value arrives in whatever canonical form the pipeline's declared cursor
    /// type produces (e.g. a bare integer like <c>"42"</c> for `where number > {{ watermark(s, e) }}`
    /// on an issues dataset's `number` column) -- not necessarily a timestamp, since this connector's
    /// watermark support is SQL-declared, not `columns:`-contracted. A value that isn't a valid
    /// timestamp is refused with the same clear-error shape as a cursor mismatch, never a raw
    /// unclassified <see cref="FormatException"/>.</summary>
    private static DateTimeOffset? ParseWatermark(DatasetSpec spec, GithubEntityKind kind, GithubRedactor redactor)
    {
        // A push does not change a repository's updated_at, and a new description does not change its
        // pushed_at, so stopping at either would miss the other. The list is one request per hundred
        // repositories: it is read whole, and the pipeline's own predicate applies whichever it names.
        if (kind == GithubEntityKind.Repos && (spec.WatermarkCursor is null or "updated_at" or "pushed_at"))
        {
            return null;
        }

        var cursorColumn = WatermarkColumn(kind);

        if (spec.WatermarkCursor is not null
            && !string.Equals(spec.WatermarkCursor, cursorColumn, StringComparison.Ordinal))
        {
            throw new PzConnectorException(redactor.Redact(
                $"github: dataset '{spec.Dataset}': watermark cursor '{spec.WatermarkCursor}' does not match " +
                $"the '{GithubDatasetConfig.KindName(kind)}' entity's cursor column '{cursorColumn}'"),
                isTransient: false);
        }

        if (spec.WatermarkValue is null)
        {
            return null;
        }

        if (!DateTimeOffset.TryParse(spec.WatermarkValue, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            throw new PzConnectorException(redactor.Redact(
                $"github: dataset '{spec.Dataset}': watermark value '{spec.WatermarkValue}' is not a valid " +
                $"timestamp for cursor '{cursorColumn}'"),
                isTransient: false);
        }

        return parsed;
    }

    /// <summary>The column this kind's watermark is actually applied against -- see the per-kind
    /// tables in the README/design spec §6. Kept alongside <see cref="ParseWatermark"/> rather than
    /// in <c>GithubDatasetConfig</c>: it describes read-loop behavior, not a config shape.</summary>
    private static string WatermarkColumn(GithubEntityKind kind) => kind switch
    {
        GithubEntityKind.Issues => "updated_at",
        GithubEntityKind.Pulls => "updated_at",
        GithubEntityKind.IssueComments => "updated_at",
        GithubEntityKind.Commits => "committed_at",
        GithubEntityKind.Releases => "created_at",
        GithubEntityKind.ActionsRuns => "updated_at",
        GithubEntityKind.ReviewComments => "updated_at",
        GithubEntityKind.Reviews => "submitted_at",
        GithubEntityKind.ActionsJobs => "completed_at",
        GithubEntityKind.Repos => "updated_at",
        _ => throw new NotSupportedException($"unknown entity kind {kind}"),
    };
}
