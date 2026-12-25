# Pz.Connector.Github

GitHub source for [PipelineZ](https://pipelinez.dev) (`pz`), served out of process. One connection
is one GitHub host (github.com or a GHES instance); a dataset is one repository's issues, pull
requests, reviews, comments, commits, releases, or Actions workflow runs and jobs, addressed the way
GitHub itself addresses them, or an owner's list of repositories. Source only: there is no write side.

## Installation

```yaml
# project.yml
connectors:
  - package: Pz.Connector.Github
    version: 0.1.0
```

`pz restore` installs the Native AOT binary for your platform (linux-x64, linux-arm64, osx-arm64,
win-x64) and `pz run` spawns it. Needs pz 0.6.0 or newer. Talks to the REST API via a raw HTTP
client, not Octokit.

| RID | status |
|---|---|
| `linux-x64` | the platform every test and the packaging proof run on |
| `linux-arm64`, `osx-arm64`, `win-x64` | shipped, never exercised by this connector's own CI |

No self-contained fallback: every RID above ships Native AOT only.

## Connection

```yaml
# connections.yml
gh:
  connector: github
  url: https://api.github.com     # optional; default shown. GHES: https://ghe.example.com/api/v3
  token: ${GITHUB_TOKEN}          # optional; omit for unauthenticated public-repo reads (60 req/hr)
```

Or sign in as a GitHub App, which has its own rate limit and belongs to no person:

```yaml
gh:
  connector: github
  app_id: 123456
  installation_id: 78901234       # the number at the end of the installation's settings URL
  private_key: ${GITHUB_APP_KEY}  # the whole .pem text; line breaks may be written as \n
```

The three keys go together and never beside `token`. The connector trades the key for an installation
token and renews it before it expires, so a read may run longer than the hour one token lasts. The app
needs read access to what you read: issues, pull requests, contents, actions, metadata.

`url`, if present, must be an absolute `http`/`https` URI with no trailing slash (normalized if one
is given). `token`, if present, must be non-empty. Unknown keys are refused, naming the known ones.

Every request carries `Accept: application/vnd.github+json`, `X-GitHub-Api-Version: 2022-11-28`,
`User-Agent: pz-connector-github/<version>`, and (when configured) `Authorization: Bearer <token>`.
`pz connector check` runs `GET /rate_limit` (and, when a token is set, `GET /user`) and reports
`authenticated as <login>, <remaining>/<limit> requests remaining` or the unauthenticated
equivalent. `token` is redacted from every error, including `Authorization: Bearer …` header echoes.

## Entity addressing

An entity name is `{owner}/{repo}/{kind}`, split on `/`: the first two segments are `owner` and
`repo`; every remaining segment, rejoined with `/`, is matched case-sensitively against the kinds
below, some of which are themselves two segments. `{owner}/repos` is the one entity without a repo. Any other kind string is
refused at compile time.

| kind | what it reads |
|---|---|
| `issues` | the repo's issues (pull requests are filtered out of this feed; see `pulls`) |
| `pulls` | the repo's pull requests |
| `pulls/reviews` | reviews of the repo's pull requests |
| `pulls/comments` | review comments: the ones on a line of a pull request's diff |
| `issues/comments` | comments on any issue or pull request in the repo |
| `commits` | commit history of one ref (default: the repo's default branch) |
| `releases` | the repo's releases |
| `actions/runs` | Actions workflow runs |
| `actions/jobs` | the jobs of those runs, every attempt included |

| entity | what it reads |
|---|---|
| `{owner}/repos` | the repositories of an organization or a user. Private ones are listed only for an organization |

```yaml
  entities:
    open_issues:
      read:
        entity: PipelineZ/pz/issues   # optional; defaults to the pz entity name itself
        per_page: 100                 # optional; 1..100 (GitHub's own cap), default 100
    pz_commits:
      read:
        entity: PipelineZ/pz/commits
        ref: main                     # commits only; optional, defaults to the repo's default branch
    pz_runs:
      read:
        entity: PipelineZ/pz/actions/runs
        lookback_days: 7              # actions/runs and actions/jobs only; optional, 0..400, default 7
```

`entity:` lets the pz entity name differ from the GitHub path. `ref:` is only valid on a `commits`
entity. No column pruning or predicate pushdown beyond the watermark: schemas are fixed and small.
GitHub's REST filters (`since`, `created`) are driven internally from the watermark; `state` is
always `all` (fixed, not a read option) so both open and closed items are always read. There is no
`query:` escape hatch and no `state:` read option.

## Schemas

Every column is nullable String/Int32/Int64/Boolean/Timestamp(µs, UTC) unless noted; GitHub's
`created_at`/`updated_at`/etc. are always `Z`-suffixed ISO-8601 UTC. A field GitHub can return `null`
(e.g. `merged_at` on an open PR, `closed_at` on an open issue) is null in that row.

### `issues`

| column | source | type |
|---|---|---|
| `id` | `id` | Int64 |
| `number` | `number` | Int32 |
| `title` | `title` | String |
| `state` | `state` (`open`/`closed`) | String |
| `author` | `user.login` | String |
| `body` | `body` | String |
| `labels` | `labels[].name`, JSON array text | String (JSON) |
| `assignees` | `assignees[].login`, JSON array text | String (JSON) |
| `milestone` | `milestone.title` | String |
| `comments` | `comments` | Int32 |
| `created_at` / `updated_at` / `closed_at` | same | Timestamp |
| `html_url` | `html_url` | String |

The issues endpoint also returns pull requests; any item carrying a `pull_request` field is skipped
(it belongs to `pulls`).

### `pulls`

| column | source | type |
|---|---|---|
| `id` | `id` | Int64 |
| `number` | `number` | Int32 |
| `title` | `title` | String |
| `state` | `state` | String |
| `author` | `user.login` | String |
| `body` | `body` | String |
| `draft` | `draft` | Boolean |
| `base_ref` / `head_ref` | `base.ref` / `head.ref` | String |
| `merged_at` | `merged_at` | Timestamp |
| `created_at` / `updated_at` / `closed_at` | same | Timestamp |
| `html_url` | `html_url` | String |

Diff stats (`additions`/`deletions`/`changed_files`) are not on the list response, only the
single-PR `GET`; fetching them per row would be an N+1 call per PR and is out of scope for v1.

### `issues/comments`

| column | source | type |
|---|---|---|
| `id` | `id` | Int64 |
| `issue_number` | parsed from the trailing path segment of `issue_url` | Int32 |
| `author` | `user.login` | String |
| `body` | `body` | String |
| `created_at` / `updated_at` | same | Timestamp |
| `html_url` | `html_url` | String |

### `commits`

Always in the topological history of the configured `ref` (default: the repo's default branch,
resolved once via `GET /repos/{o}/{r}` at plan-read time, i.e. inside `PlanReadAsync`, not
`GetSchemaAsync`).

| column | source | type |
|---|---|---|
| `sha` | `sha` | String |
| `author_name` / `author_email` | `commit.author.name` / `.email` | String |
| `author_login` | `author.login` (the GitHub account, if the commit email matches one; else null) | String |
| `committed_at` | `commit.committer.date` | Timestamp |
| `message` | `commit.message` | String |
| `html_url` | `html_url` | String |

### `releases`

| column | source | type |
|---|---|---|
| `id` | `id` | Int64 |
| `tag_name` | `tag_name` | String |
| `name` | `name` | String |
| `body` | `body` | String |
| `draft` / `prerelease` | same | Boolean |
| `author` | `author.login` | String |
| `created_at` / `published_at` | same | Timestamp |
| `html_url` | `html_url` | String |

### `actions/runs`

| column | source | type |
|---|---|---|
| `id` | `id` | Int64 |
| `name` | `name` | String |
| `run_number` | `run_number` | Int32 |
| `head_branch` | `head_branch` | String |
| `head_sha` | `head_sha` | String |
| `event` | `event` | String |
| `status` | `status` | String |
| `conclusion` | `conclusion` | String |
| `created_at` / `updated_at` / `run_started_at` | same | Timestamp |
| `html_url` | `html_url` | String |

### `pulls/reviews`

| column | source | type |
|---|---|---|
| `id` | `id` | Int64 |
| `pull_number` | the pull request the review was read from | Int32 |
| `author` | `user.login` | String |
| `state` | `state` (`APPROVED`, `CHANGES_REQUESTED`, `COMMENTED`, `DISMISSED`) | String |
| `body` / `commit_id` | same | String |
| `submitted_at` | `submitted_at` | Timestamp |
| `html_url` | `html_url` | String |

### `pulls/comments`

| column | source | type |
|---|---|---|
| `id` | `id` | Int64 |
| `pull_number` | parsed from the trailing path segment of `pull_request_url` | Int32 |
| `review_id` / `in_reply_to_id` | `pull_request_review_id` / `in_reply_to_id` | Int64 |
| `author` | `user.login` | String |
| `body` / `path` / `commit_id` | same | String |
| `line` | `line`; null once the diff is outdated | Int32 |
| `created_at` / `updated_at` | same | Timestamp |
| `html_url` | `html_url` | String |

### `actions/jobs`

| column | source | type |
|---|---|---|
| `id` / `run_id` | same | Int64 |
| `run_attempt` | `run_attempt` | Int32 |
| `workflow_name` / `name` / `status` / `conclusion` | same | String |
| `head_branch` / `head_sha` / `runner_name` | same | String |
| `created_at` / `started_at` / `completed_at` | same | Timestamp |
| `html_url` | `html_url` | String |

### `{owner}/repos`

| column | source | type |
|---|---|---|
| `id` | `id` | Int64 |
| `name` / `full_name` / `description` / `default_branch` / `language` | same | String |
| `private` / `fork` / `archived` | same | Boolean |
| `stars` / `forks` / `open_issues` | `stargazers_count` / `forks_count` / `open_issues_count` | Int32 |
| `size_kb` | `size` | Int64 |
| `created_at` / `updated_at` / `pushed_at` | same | Timestamp |
| `html_url` | `html_url` | String |

## Watermarks

Every watermark below is a lower bound only (`where <col> > {{ watermark(s, e) }}`); no `BoundedWindow`
capability, no `ColumnPruning`.

| kind | watermark column | how it's applied |
|---|---|---|
| `issues` | `updated_at` | server-side `since` filter |
| `pulls` | `updated_at` | **no server-side filter** -- paged newest-updated-first, stops requesting further pages once a page's last row falls at or before the watermark (rows at or before it are still dropped individually within that page) |
| `issues/comments` | `updated_at` | server-side `since` filter |
| `commits` | `committed_at` | server-side `since` filter against `commit.committer.date`; commits are immutable once landed, so this is a safe append-oriented cursor |
| `releases` | `created_at` | **no filter param at all** -- paged newest-`created_at`-first, same early-stop as `pulls` |
| `pulls/comments` | `updated_at` | server-side `since` filter |
| `{owner}/repos` | `updated_at` or `pushed_at` | the whole list is read each time (one request per 100 repositories) and the pipeline's predicate filters it. A push moves only `pushed_at` |
| `actions/runs` | `updated_at` | paged newest-created-first, back to `lookback_days` before the watermark; runs not updated since the watermark are dropped |
| `pulls/reviews` | `submitted_at` | read per pull request updated since the watermark |
| `actions/jobs` | `completed_at` | read per run that changed since the watermark or is unfinished, over the same range as `actions/runs` |

**Runs that finish late.** A run is listed by when it was created, and its `status` and `conclusion` change
after that. `lookback_days` is how far behind the watermark an incremental read still looks for such
runs. One that takes longer than that to finish, or is re-run later than that, is not seen again; raise
the number if yours do. Merge on `id`, because a run is read again each time it changes.

**Reviews and jobs cost requests.** GitHub has no list of either, so each changed pull request or run is
one more request (more if it has over `per_page` children). A first read of a repository with 5,000
pull requests makes over 5,000 requests, which is a whole hour's limit for a token. Every such read
ends at the moment it began: a review or a job that lands while it runs is left for the next run, so
the watermark never passes one that was not read.

## Rate limiting

Every list request is paged via the standard `Link: <url>; rel="next"` response header (RFC 8288);
a partition follows `rel="next"` until it is absent or an early-stop rule (above) fires first.
`per_page` from the read config is passed on every request.

Every response's `x-ratelimit-remaining` / `x-ratelimit-reset` headers are read. `remaining == "0"`
becomes a transient failure with `RetryAfter` set from `reset_unix - now`, checked before even
looking at the status code (a `403` with a fresh reset always accompanies this, but the header pair
is unambiguous on its own). A `403` carrying a `Retry-After` header (GitHub's secondary rate limit,
independent of the primary counter) is transient with that `Retry-After` value. Neither case is
retried inside the connector -- pz's engine drives the retry from these signals.

## Errors

Every failure becomes a connector exception whose message is `github: <context>: …`, with `token`
redacted.

- No HTTP response (connection failure, a timeout not from pz's own cancellation) -- transient.
- `500`, `502`, `503`, `504` -- transient.
- Rate limit (above) -- transient, with `RetryAfter`.
- `401` -- non-transient, hint `check token`.
- `403` without rate-limit headers (e.g. token lacks a required scope) -- non-transient, hint `check
  token scopes (private repos need the repo scope)`.
- `404` -- non-transient, hint `check owner/repo and that the token can see it`.
- `422` (e.g. an unresolvable `ref:`) -- non-transient, GitHub's `message` field verbatim.
- Everything else -- non-transient, with the response body's `message` field, or the status line
  when the body isn't JSON.
- Cancellation propagates as `OperationCanceledException`, never wrapped.

## Development

```bash
dotnet build Pz.Connector.Github.slnx -c Release
dotnet test Pz.Connector.Github.slnx -c Release --no-build              # in-process fake server, no docker needed
dotnet restore src/Pz.Connector.Github -r linux-x64                     # once, on a cold cache
dotnet publish src/Pz.Connector.Github -c Release -r linux-x64 --no-restore
dotnet pack src/Pz.Connector.Github -c Release -o packages              # nupkg with pz.connector.json
```

`tests/fixtures/FakeGithubServer` is a standalone ASP.NET Core app that seeds one fixture repo
(`fixture/repo`, default branch `main`, 30 rows per kind) and requires
`Authorization: Bearer fixture-test-token` when an `Authorization` header is present at all (no
header is a valid unauthenticated call). The acceptance suite drives it in-process via
`WebApplicationFactory<Program>` -- no docker, no OS-specific test exclusions, every test runs on
both Linux and Windows CI runners. To point a real `pz` project at it for manual testing:

```bash
dotnet run --project tests/fixtures/FakeGithubServer --urls http://localhost:5099
```

then set `url: http://localhost:5099` and `token: fixture-test-token` (or omit `token:` entirely)
in `connections.yml`. `tests/e2e/` is the pz project CI runs against a packed nupkg and this fake
server. Releases are tag-triggered (`v*`) and publish to nuget.org through trusted publishing.
