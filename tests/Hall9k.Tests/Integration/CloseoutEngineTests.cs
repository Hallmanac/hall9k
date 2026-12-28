using System.Diagnostics;
using FluentAssertions;
using Hall9k.Connectors.Processes;
using Hall9k.Connectors.WorkItems;
using Hall9k.Connectors.Worktrees;
using Hall9k.Daemon;
using Hall9k.Cli.Commands;
using Hall9k.Daemon.AutoPrReview;
using Hall9k.Daemon.Closeout;
using Hall9k.Daemon.Execution;
using Hall9k.Domain.Features.Connection;
using Hall9k.Domain.Features.Orchestrator;
using Hall9k.Domain.Features.Owner;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Events;
using Hall9k.Domain.Features.Project.Handlers;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Events;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Features.Tasks.Projections;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Infrastructure.Storage;
using Hall9k.Domain.Shared.ValueObjects;
using Hall9k.Tests.Fakes;
using Hall9k.Tests.TestSupport;
using Marten;
using Marten.Linq.MatchesSql;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using JasperFx.Events;
using TaskEvents = Hall9k.Domain.Features.Tasks.Events;

namespace Hall9k.Tests.Integration;

/// <summary>
/// The closeout monitor's decision table against a real store and a real repo, with the
/// gh seam faked: merge completes the run and cleans the workspace, failing checks and
/// review feedback dispatch follow-ups through the reopen pipeline, an errored Copilot
/// review holds at ReviewPending and re-requests through the API, a spent budget parks,
/// and a closed PR fails the run but keeps the branch.
/// </summary>
// The handoff that lands at true closeout is read from the run directory, so this class
// redirects PlatformPaths.Home for its own async flow (Decisions Log #36,
// PLACEHOLDER-98484f36) through the shared ScopedTestHome helper rather than the retired
// Hall9kHome serial collection.
[Trait("Category", "RequiresDocker")]
public sealed class CloseoutEngineTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 8, 17, 12, 0, 0, TimeSpan.Zero);

    private const string PullRequestUrl = "https://github.com/x/y/pull/7";

    // Class-unique rather than the production "JIRA_TOKEN" name (Decisions Log
    // PLACEHOLDER-98484f36): the seam has no flow-scoped alternative for an arbitrary
    // credential variable, so a fixed name would still race any other test's own Jira token —
    // the same reasoning TrackerAssignmentTests' own token variable now follows.
    private const string JiraTokenVariable = "HALL9K_TEST_CLOSEOUT_JIRA_TOKEN";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"hall9k-closeout-{Guid.NewGuid():N}");

    private readonly ScopedTestHome _scopedHome = new();

    // SeedJiraConnectionAsync records this as the registered connection's credential reference,
    // which is exactly what TellJiraAsync's own JiraAccount now resolves through CredentialVault
    // before it can build the executor a merge comment writes through — unlike the twg-process
    // era, where the credential itself never mattered to a fake process runner.
    private readonly bool _jiraTokenSet = SetJiraToken();

    private static bool SetJiraToken()
    {
        Environment.SetEnvironmentVariable(JiraTokenVariable, "a-token");
        return true;
    }

    private sealed class FakeInspector : IPullRequestInspector
    {
        /// <summary>Every provider call by method name, in order. Share the list with <see cref="RecordingWorktrees"/> to see the order across both.</summary>
        public List<string> Calls { get; init; } = [];

        public PullRequestSnapshot Snapshot { get; set; } = Quiet();

        /// <summary>Full (InspectAsync) reads — the watched path, which needs reviews and checks too.</summary>
        public int Inspections { get; private set; }

        /// <summary>
        /// State-only (InspectStateAsync) reads — the orphan sweep's own, cheaper path
        /// (Decisions Log #72's read count). Counted separately so a test can assert that an
        /// orphan candidate never falls back to the full, reviews-and-checks read.
        /// </summary>
        public int StateInspections { get; private set; }

        /// <summary>Reviewer logins passed to RerequestReviewAsync, in call order.</summary>
        public List<string> ReviewRerequests { get; } = [];

        /// <summary>Runs inside the inspection — the seam for writes landing mid-gh-call.</summary>
        public Func<Task>? OnInspect { get; set; }

        public async Task<PullRequestSnapshot> InspectAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, CancellationToken cancellationToken)
        {
            Calls.Add(nameof(InspectAsync));
            Inspections++;
            if (OnInspect is { } hook)
            {
                OnInspect = null;
                await hook();
            }

            return Snapshot;
        }

        public async Task<PullRequestStateSnapshot> InspectStateAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, CancellationToken cancellationToken)
        {
            Calls.Add(nameof(InspectStateAsync));
            StateInspections++;
            if (OnInspect is { } hook)
            {
                OnInspect = null;
                await hook();
            }

            return new PullRequestStateSnapshot(Snapshot.IsMerged, Snapshot.IsClosed, Snapshot.MergedAt, Snapshot.ClosedAt);
        }

        /// <summary>Logins the provider refuses, as GitHub refuses a non-collaborator.</summary>
        public HashSet<string> RefusedReviewers { get; } = [];

        public Task RerequestReviewAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, PullRequestReviewer reviewer,
            CancellationToken cancellationToken)
        {
            Calls.Add(nameof(RerequestReviewAsync));
            ReviewRerequests.Add(reviewer.Login);
            RerequestedBots.Add(reviewer.IsBot);
            return RefusedReviewers.Contains(reviewer.Login)
                ? Task.FromException(new InvalidOperationException(
                    $"gh api ... exited 1: Reviews may only be requested from collaborators ({reviewer.Login})."))
                : Task.CompletedTask;
        }

        /// <summary>Whether each re-request addressed a bot — the [bot]-suffix decision downstream.</summary>
        public List<bool> RerequestedBots { get; } = [];

        /// <summary>How many times MergeAsync was called — a pre-approved task's own auto-merge attempt.</summary>
        public int MergeAttempts { get; private set; }

        /// <summary>The head commit MergeAsync was told to match on each call, in call order.</summary>
        public List<string?> MergeAttemptedHeadCommits { get; } = [];

        /// <summary>Set to make MergeAsync fail mechanically, as GitHub itself would refuse a stale or blocked merge.</summary>
        public string? MergeFailureMessage { get; set; }

        public Task MergeAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, string? expectedHeadCommit,
            CancellationToken cancellationToken)
        {
            Calls.Add(nameof(MergeAsync));
            MergeAttempts++;
            MergeAttemptedHeadCommits.Add(expectedHeadCommit);
            return MergeFailureMessage is { } message
                ? Task.FromException(new InvalidOperationException(message))
                : Task.CompletedTask;
        }

        /// <summary>What HeadContainsBaseTipAsync answers; null makes it throw, as a failed compare read would.</summary>
        public bool? HeadContainsBaseTip { get; set; } = true;

        /// <summary>The (base branch, head commit) pairs HeadContainsBaseTipAsync was asked about, in call order.</summary>
        public List<(string BaseBranch, string HeadCommit)> BaseTipReads { get; } = [];

        public Task<bool> HeadContainsBaseTipAsync(
            string repositoryPath, string pullRequestUrl, string baseBranch, string headCommit,
            CancellationToken cancellationToken)
        {
            Calls.Add(nameof(HeadContainsBaseTipAsync));
            BaseTipReads.Add((baseBranch, headCommit));
            return HeadContainsBaseTip is { } contains
                ? Task.FromResult(contains)
                : Task.FromException<bool>(new InvalidOperationException("gh api compare exited 1: Not Found"));
        }

        /// <summary>The head commit each MergeWithMergeCommitAsync call was pinned to, in call order.</summary>
        public List<string> MergeCommitHeadCommits { get; } = [];

        /// <summary>Set to make MergeWithMergeCommitAsync fail, as a failed title read or a refused merge would.</summary>
        public string? MergeCommitFailureMessage { get; set; }

        public Task MergeWithMergeCommitAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, string expectedHeadCommit,
            CancellationToken cancellationToken)
        {
            Calls.Add(nameof(MergeWithMergeCommitAsync));
            MergeCommitHeadCommits.Add(expectedHeadCommit);
            return MergeCommitFailureMessage is { } message
                ? Task.FromException(new InvalidOperationException(message))
                : Task.CompletedTask;
        }

        /// <summary>The head commit each SquashMergeAsync call was pinned to, in call order.</summary>
        public List<string> SquashHeadCommits { get; } = [];

        /// <summary>Set to make SquashMergeAsync fail, as a failed title read or a refused merge would.</summary>
        public string? SquashFailureMessage { get; set; }

        public Task SquashMergeAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, string expectedHeadCommit,
            CancellationToken cancellationToken)
        {
            Calls.Add(nameof(SquashMergeAsync));
            SquashHeadCommits.Add(expectedHeadCommit);
            return SquashFailureMessage is { } message
                ? Task.FromException(new InvalidOperationException(message))
                : Task.CompletedTask;
        }

        /// <summary>The base branch each RetargetAsync call was told to move a pull request onto, in call order.</summary>
        public List<string> Retargets { get; } = [];

        /// <summary>Set to make RetargetAsync throw, as the provider seam's own convention says a refused write does.</summary>
        public string? RetargetFailureMessage { get; set; }

        /// <summary>The repository's own delete_branch_on_merge setting: true leaves the deletion on origin to GitHub.</summary>
        public bool DeletesHeadBranchOnMerge { get; init; }

        public Task<bool> DeletesHeadBranchOnMergeAsync(string repositoryPath, CancellationToken cancellationToken)
        {
            Calls.Add(nameof(DeletesHeadBranchOnMergeAsync));
            return Task.FromResult(DeletesHeadBranchOnMerge);
        }

        /// <summary>What the provider lists as open and based on the branch it is asked about.</summary>
        public IReadOnlyList<OpenPullRequestOnBranch> OpenPullRequestsOnBranch { get; init; } = [];

        /// <summary>Set to make the list read throw this instead of answering.</summary>
        public Exception? ListFailure { get; init; }

        /// <summary>The branch each list read asked about, in call order.</summary>
        public List<string> ListedBases { get; } = [];

        public Task<IReadOnlyList<OpenPullRequestOnBranch>> ListOpenPullRequestsBasedOnAsync(
            string repositoryPath, string baseBranch, CancellationToken cancellationToken)
        {
            Calls.Add(nameof(ListOpenPullRequestsBasedOnAsync));
            ListedBases.Add(baseBranch);
            return ListFailure is { } failure
                ? Task.FromException<IReadOnlyList<OpenPullRequestOnBranch>>(failure)
                : Task.FromResult(OpenPullRequestsOnBranch);
        }

        public Task RetargetAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, string baseBranch,
            CancellationToken cancellationToken)
        {
            Calls.Add(nameof(RetargetAsync));
            if (RetargetFailureMessage is { } message)
            {
                return Task.FromException(new InvalidOperationException(message));
            }

            Retargets.Add(baseBranch);
            return Task.CompletedTask;
        }

        public static PullRequestSnapshot Quiet() => new(
            IsMerged: false, IsClosed: false, MergedAt: null, ClosedAt: null,
            FailingChecks: [], HasPendingChecks: false, UnresolvedReviewThreadCount: 0,
            UnresolvedHumanThreadCount: 0, Reviewers: [], ErroredReview: null,
            CopilotReviewState: ExternalReviewState.None, CopilotReviewThreadCount: 0,
            // A private repository, where the membership gate is off and every review keeps the flow it
            // always had; the gate's own cases set this false and say who is on the roster.
            RepositoryIsPrivate: true);

        /// <summary>
        /// A quiet pull request with a known head and a review history on it — what the
        /// after-human-review merge gate actually reads (task: the people a pull request is
        /// waiting on are named, and pre-approval gains a mode that waits for human review). The
        /// head is named because an approval is only an approval OF a commit: leaving it null is
        /// the "cannot tell" reading, which holds the gate rather than opening it.
        /// </summary>
        public static PullRequestSnapshot Reviewed(
            IEnumerable<string> everRequested,
            IEnumerable<PullRequestReviewer>? reviewers = null,
            IEnumerable<string>? outstanding = null,
            string head = ReviewedHead) =>
            Quiet() with
            {
                HeadCommit = head,
                RequestedHumanReviewerLogins = [.. everRequested],
                Reviewers = [.. reviewers ?? []],
                OutstandingReviewerLogins = [.. outstanding ?? []],
            };

        /// <summary>The head every <see cref="Reviewed"/> snapshot names, so a test's approvals and its merge call agree.</summary>
        public const string ReviewedHead = "cafe123";

        /// <summary>
        /// One human reviewer whose standing verdict approves <see cref="ReviewedHead"/>. The head
        /// appears twice because the two fields answer different questions — the commit their
        /// latest review of any kind sits on, and the commit their standing verdict sits on — and
        /// this reviewer's answers coincide.
        /// </summary>
        public static PullRequestReviewer Approved(string login) =>
            new(login, ReviewerKind.Human, ReviewedHead, "APPROVED", ReviewedHead);

        /// <summary>
        /// One human reviewer who answered <see cref="ReviewedHead"/> without approving it: a
        /// comment-only review is not a verdict, so it leaves no standing verdict at all.
        /// </summary>
        public static PullRequestReviewer Commented(string login) =>
            new(login, ReviewerKind.Human, ReviewedHead);
    }

    /// <summary>
    /// The landing half of the capture-then-land split (Decisions Log #36): the handoff was
    /// written to the run directory at session end, and the event carrying it appends here,
    /// with RunCompleted, on the merge observation that unblocks the dependents who read it.
    /// </summary>
    [Fact]
    public async Task Merge_lands_the_handoff_captured_at_session_end()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (_, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);
        WriteHandoffArtifact(runId, "The column is named Canonical; the rename is deliberate.");

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Completed);
        run.HandoffOutcome.Should().Be(HandoffOutcome.Captured);
        run.HandoffSummary.Should().Be("The column is named Canonical; the rename is deliberate.");
    }

    /// <summary>
    /// A run whose pull request never merges hands nothing down, because the only event that
    /// carries a handoff is appended on the merge path. The artifact still exists on disk —
    /// that is the point of splitting capture from landing.
    /// </summary>
    [Fact]
    public async Task A_pull_request_closed_unmerged_never_lands_its_handoff()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (_, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);
        WriteHandoffArtifact(runId, "Work that never landed on main.");

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsClosed = true, ClosedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Failed);
        run.HandoffOutcome.Should().Be(HandoffOutcome.Unknown, "nothing was handed down, so nothing was recorded");
        run.HandoffSummary.Should().BeNull();
        File.Exists(RunPaths.HandoffFile(RunPaths.GlobalDirectory(runId))).Should().BeTrue(
            "the capture happened at session end; only the landing is withheld");
    }

    /// <summary>
    /// The post-PR review watcher's own read (origin: PR #50 sat Delivered for 23 minutes with
    /// a landed Copilot review nobody had read before the merge) lands on the run without
    /// moving its state, and a quiet pull request does not grow a same-state event every sweep.
    /// </summary>
    [Fact]
    public async Task External_review_state_is_recorded_and_only_appends_when_it_changes()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (_, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                CopilotReviewState = ExternalReviewState.Landed,
                CopilotReviewThreadCount = 2,
            },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        await engine.PollOnceAsync(cts.Token);
        await engine.PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.ExternalReviewState.Should().Be(ExternalReviewState.Landed);
        run.ExternalReviewThreadCount.Should().Be(2);
        run.State.Should().Be(RunState.AwaitingReview, "the observation is informational only");

        (await query.Events.FetchStreamAsync(runId, token: cts.Token))
            .Count(e => e.Data is ExternalReviewObserved)
            .Should().Be(1, "a quiet pull request does not grow a same-state event every sweep");

        await RetireWatchAsync(store, runId, cts.Token);
    }

    /// <summary>
    /// A landed review observed while the CI picture is still incomplete must not read as the
    /// clean, human's-turn state the Delivered surfaces render once checks settle (independent
    /// pre-PR review, cycle 3) — the CI picture completing with nothing else changing is its own
    /// axis of change, so it gets its own event rather than being swallowed by the review-state
    /// dedup.
    /// </summary>
    [Fact]
    public async Task Checks_still_pending_is_recorded_and_clearing_it_alone_still_appends()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (_, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                CopilotReviewState = ExternalReviewState.Landed,
                CopilotReviewThreadCount = 2,
                HasPendingChecks = true,
            },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        await engine.PollOnceAsync(cts.Token);

        await using IQuerySession firstQuery = store.QuerySession();
        RunDetails afterPending = (await firstQuery.LoadAsync<RunDetails>(runId, cts.Token))!;
        afterPending.ExternalReviewState.Should().Be(ExternalReviewState.Landed);
        afterPending.ExternalReviewChecksPending.Should().BeTrue(
            "the provider's CI picture was incomplete as of this observation");
        afterPending.ExternalReviewChecksPendingSince.Should().NotBeNull(
            "the wait's own start is the anchor every Delivered surface measures its length from "
            + "(Decisions Log #164)");
        afterPending.State.Should().Be(RunState.AwaitingReview);

        // A second sweep that only confirms the same pending picture must not re-anchor it: a
        // duration measured from the most recent confirming sweep would read as minutes however
        // long the check had really been stuck, which is the nine-hour blind spot the anchor exists
        // to close.
        await engine.PollOnceAsync(cts.Token);
        await using (IQuerySession confirmingQuery = store.QuerySession())
        {
            (await confirmingQuery.LoadAsync<RunDetails>(runId, cts.Token))!
                .ExternalReviewChecksPendingSince.Should().Be(afterPending.ExternalReviewChecksPendingSince);
        }

        inspector.Snapshot = inspector.Snapshot with { HasPendingChecks = false };
        await engine.PollOnceAsync(cts.Token);

        await using IQuerySession secondQuery = store.QuerySession();
        RunDetails afterSettled = (await secondQuery.LoadAsync<RunDetails>(runId, cts.Token))!;
        afterSettled.ExternalReviewChecksPending.Should().BeFalse(
            "checks completed and no failure or unresolved thread moved the run off AwaitingReview");
        afterSettled.ExternalReviewChecksPendingSince.Should().BeNull(
            "there is no pending wait left to measure");

        (await secondQuery.Events.FetchStreamAsync(runId, token: cts.Token))
            .Count(e => e.Data is ExternalReviewObserved)
            .Should().Be(2, "the CI picture completing is its own change even though the review state did not move");

        await RetireWatchAsync(store, runId, cts.Token);
    }

    /// <summary>
    /// A gh failure on one run's inspection is caught and logged per run (the existing
    /// try/catch in <c>PollOnceAsync</c>) so one bad pull request never stops the sweep from
    /// reaching the rest — but the sweep's own result must still say a failure happened, since
    /// that is the signal <c>PullRequestMonitor</c> needs to widen its poll interval instead of
    /// re-hitting a failing gh every tick forever (independent pre-PR review, cycle 3).
    /// </summary>
    [Fact]
    public async Task A_gh_failure_is_caught_and_reported_on_the_sweep_result()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (_, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            OnInspect = () => throw new InvalidOperationException(
                "gh pr view exited 1: API rate limit exceeded"),
        };
        CloseoutSweepResult sweep = await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        sweep.Should().Be(new CloseoutSweepResult(RunsInspected: 0, MergesObserved: 0, Failures: 1),
            "the one watched run's inspection threw and never reached a recorded outcome");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.AwaitingReview, "a failed inspection changes nothing; the next sweep retries it");

        // This run stays AwaitingReview by design, so it would otherwise keep matching every
        // later test's watched-run query on this shared node/database (see RetireWatchAsync's
        // own note).
        await RetireWatchAsync(store, runId, cts.Token);
    }

    /// <summary>
    /// The three artifact states are three observations, and each closes out honestly: an
    /// empty file means the session's result was read and carried no handoff, an absent file
    /// means there was no session-end capture at all (a park resolved by hand, a historical
    /// stream). Neither is an error, and neither is silently empty.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_run_with_no_usable_handoff_closes_out_with_the_absence_recorded(bool artifactExists)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);
        if (artifactExists)
        {
            WriteHandoffArtifact(runId, string.Empty);
        }

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Completed, "a run with no handoff closes out like any other");
        run.HandoffOutcome.Should().Be(
            artifactExists ? HandoffOutcome.NotAuthored : HandoffOutcome.NotCaptured,
            "the absence says which absence it is rather than collapsing both into one");
        run.HandoffSummary.Should().BeNull();
        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);
    }

    /// <summary>
    /// The handoff a dependent inherits is the task's, not the completing run's. Decision #22
    /// makes review follow-ups automatic, so a merged pull request is normally the original
    /// run (retired with RunSuperseded) plus a follow-up that resolved the review threads and
    /// reached Completed — and the original is the run that wrote the feature. Both handoffs
    /// land, in dispatch order, so the description of the work leads and the thread resolution
    /// follows it.
    /// </summary>
    [Fact]
    public async Task A_superseded_run_hands_down_its_work_ahead_of_the_follow_up_that_merged()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, priorAutomaticReopens: 1);
        Guid originalRunId = await OnlyOtherRunAsync(store, taskId, runId, cts.Token);

        WriteHandoffArtifact(originalRunId, "The column is named Canonical; the rename is deliberate.");
        WriteHandoffArtifact(runId, "Resolved three review threads; no behaviour changed.");

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Completed);
        run.HandoffOutcome.Should().Be(HandoffOutcome.Captured);
        run.HandoffSummary.Should().Contain("The column is named Canonical")
            .And.Contain("Resolved three review threads",
                "the merge is the work of every run that carried the pull request");
        run.HandoffSummary!.IndexOf("The column is named Canonical", StringComparison.Ordinal)
            .Should().BeLessThan(
                run.HandoffSummary.IndexOf("Resolved three review threads", StringComparison.Ordinal),
                "dispatch order puts the run that built the thing first");
    }

    /// <summary>
    /// The sharp edge of the same rule: a follow-up that resolves review threads often has
    /// nothing of its own to say, and selecting the completing run alone would have handed the
    /// dependent a recorded absence while the description of the work sat unread in the
    /// superseded run's directory.
    /// </summary>
    [Fact]
    public async Task A_follow_up_with_nothing_to_say_still_hands_down_the_original_runs_handoff()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, priorAutomaticReopens: 1);
        Guid originalRunId = await OnlyOtherRunAsync(store, taskId, runId, cts.Token);

        WriteHandoffArtifact(originalRunId, "The lifecycle split is why publish and assign are separate.");
        WriteHandoffArtifact(runId, string.Empty);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.HandoffOutcome.Should().Be(HandoffOutcome.Captured);
        run.HandoffSummary.Should().Be("The lifecycle split is why publish and assign are separate.",
            "one contributor renders as its own text, whichever run authored it");
    }

    /// <summary>The task's other run, which the seed leaves superseded on the same pull request.</summary>
    private static async Task<Guid> OnlyOtherRunAsync(
        DocumentStore store, Guid taskId, Guid watchedRunId, CancellationToken cancellationToken)
    {
        await using IQuerySession query = store.QuerySession();
        IReadOnlyList<RunDetails> runs = await query.Query<RunDetails>()
            .Where(run => run.TaskId == taskId)
            .ToListAsync(cancellationToken);
        return runs.Single(run => run.Id != watchedRunId).Id;
    }

    private static void WriteHandoffArtifact(Guid runId, string handoff)
    {
        string runDirectory = RunPaths.GlobalDirectory(runId);
        Directory.CreateDirectory(runDirectory);
        File.WriteAllText(RunPaths.HandoffFile(runDirectory), handoff);
    }

    [Fact]
    public async Task Merge_completes_the_run_removes_the_worktree_and_deletes_the_branch_everywhere()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, string originPath, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) =
            await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        RecordingWorktrees recording = new(worktrees, inspector.Calls);
        CloseoutEngine engine = NewEngine(store, node, inspector, recording);
        CloseoutSweepResult sweep = await engine.PollOnceAsync(cts.Token);
        sweep.Should().Be(new CloseoutSweepResult(RunsInspected: 1, MergesObserved: 1),
            "the sweep tally feeds the startup catch-up report (Decisions Log #31)");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Completed, "the observed merge finally gives RunCompleted its meaning");
        run.PullRequestMergedAt.Should().Be(Now.AddHours(2));

        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done);

        Directory.Exists(worktree.Path).Should().BeFalse("closeout completion removes the retained worktree");
        TryGit(repoPath, $"rev-parse --verify refs/heads/{worktree.Branch}")
            .ExitCode.Should().NotBe(0, "the local branch is deleted (git branch -D, rebase-merge safe)");
        TryGit(originPath, $"rev-parse --verify refs/heads/{worktree.Branch}")
            .ExitCode.Should().NotBe(0, "the remote branch is deleted");
        TryGit(repoPath, $"rev-parse --verify refs/remotes/origin/{worktree.Branch}")
            .ExitCode.Should().NotBe(0, "stale remote-tracking refs are pruned");
        inspector.ListedBases.Should().Equal(
            [worktree.Branch, worktree.Branch],
            "the push would close any pull request based on the branch, so closeout asks before the cleanup and "
            + "the cleanup asks again once it holds the repository lock");
        inspector.Calls.Should().ContainInConsecutiveOrder(
            nameof(IPullRequestInspector.ListOpenPullRequestsBasedOnAsync),
            nameof(IWorktreeManager.DeleteBranchEverywhereAsync),
            nameof(IPullRequestInspector.ListOpenPullRequestsBasedOnAsync));
        recording.RemoteDeletions.Should().Equal(RemoteBranchDeletionOwner.Daemon);
        inspector.Retargets.Should().BeEmpty("cleanup never changes a pull request's base");

        // A completed run leaves the watch set: the next sweep inspects nothing.
        int before = inspector.Inspections;
        await engine.PollOnceAsync(cts.Token);
        inspector.Inspections.Should().Be(before, "a merged PR is never polled again");
    }

    /// <summary>
    /// The whole feature in its simplest case (task: a task can be published pre-approved, design
    /// ruling 1): no branch rules, no Copilot, every gate clean — the daemon merges on its own,
    /// deterministically, with no agent session, the moment it observes GitHub's own gates
    /// satisfied.
    /// </summary>
    [Fact]
    public async Task A_pre_approved_task_with_every_gate_clean_merges_itself()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, string originPath, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On);

        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { HeadCommit = "cafe123" } };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        CloseoutSweepResult sweep = await engine.PollOnceAsync(cts.Token);

        sweep.Should().Be(new CloseoutSweepResult(RunsInspected: 1, MergesObserved: 1),
            "every gate read clean, so the daemon merges it in the same sweep that observed that");
        inspector.MergeAttempts.Should().Be(1, "the merge is deterministic daemon code, never an agent (design ruling 8)");
        inspector.MergeAttemptedHeadCommits.Should().Equal(
            ["cafe123"], "the merge call is told to match the head this sweep actually inspected");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Completed);
        run.LastAutoMergeSucceeded.Should().BeTrue();
        run.PullRequestMergedAt.Should().BeNull(
            "nothing here re-reads GitHub's own merge timestamp after the merge call — the ObservedAt "
            + "on PullRequestMerged is what records when this node noticed, not a guessed MergedAt "
            + "(independent pre-PR review, cycle 1, adversarial finding)");

        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done, "Done on the observed merge, exactly as for an operator's own merge");

        Directory.Exists(worktree.Path).Should().BeFalse("the same worktree/branch reclaim an observed merge always triggers");
    }

    /// <summary>
    /// A rebase project's pre-approved merge is the rebase call it always was: the semi-linear
    /// method's reads (whether the head contains the base tip, the title and description) are never made.
    /// </summary>
    [Fact]
    public async Task A_pre_approved_task_on_a_rebase_project_makes_none_of_the_semi_linear_reads()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (_, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On);

        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { HeadCommit = "cafe123" } };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        inspector.MergeAttemptedHeadCommits.Should().Equal(["cafe123"]);
        inspector.BaseTipReads.Should().BeEmpty("a rebase project never asks whether its head contains the base tip");
        inspector.MergeCommitHeadCommits.Should().BeEmpty();

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(RunState.Completed);
    }

    /// <summary>
    /// A semi-linear project's pre-approved pull request whose head already contains the base tip is
    /// merged by GitHub with a merge commit pinned to that head, and never through the rebase call.
    /// </summary>
    [Fact]
    public async Task A_pre_approved_task_on_a_semi_linear_project_merges_with_a_merge_commit_once_its_head_contains_the_base_tip()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);
        Guid projectId = await SeedSemiLinearProjectAsync(store, node, repoPath, cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On, existingProjectId: projectId);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { HeadCommit = "cafe123", BaseRefName = "main" },
        };
        CloseoutSweepResult sweep = await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        sweep.MergesObserved.Should().Be(1);
        inspector.BaseTipReads.Should().Equal([("main", "cafe123")]);
        inspector.MergeCommitHeadCommits.Should().Equal(["cafe123"], "the merge commit is pinned to the inspected head");
        inspector.MergeAttempts.Should().Be(0, "a semi-linear project never rebase-merges");

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(RunState.Completed);
        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);
    }

    /// <summary>
    /// GitHub reads the branch as behind, but the retained worktree already holds the base tip, so
    /// the daemon's own rebase makes no change: the pull request parks naming the hand rebase, worded
    /// for a branch that is behind rather than conflicting, and spends no attempt.
    /// </summary>
    [Fact]
    public async Task A_behind_base_rebase_that_makes_no_change_parks_without_spending_an_attempt()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);
        Guid projectId = await SeedSemiLinearProjectAsync(store, node, repoPath, cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On, existingProjectId: projectId);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { HeadCommit = "cafe123" },
            HeadContainsBaseTip = false,
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        inspector.MergeCommitHeadCommits.Should().BeEmpty();
        inspector.MergeAttempts.Should().Be(0);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.ParkedReason.Should().Contain("behind its base main")
            .And.Contain("made no change")
            .And.Contain("already contains the base tip")
            .And.NotContain("conflict")
            .And.Contain($"h9k pr resolve {DomainId.Short(taskId)} --rebase");
        run.LastAutoMergeSucceeded.Should().BeNull("no merge was attempted");
        run.LastMechanicalRebaseSucceeded.Should().BeFalse();
        run.LastMechanicalRebaseFallback.Should().Be(MechanicalRebaseFallback.Parked);

        TaskAggregate task = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        task.MechanicalResolutionAttempts.Should().Be(0, "a behind branch spends no mechanical-resolution attempt");
    }

    /// <summary>
    /// Behind its base with a clean rebase available, a semi-linear project's pre-approved pull
    /// request is rebased onto the base tip in its retained worktree and force-pushed by the daemon:
    /// no park, no reopen, no conflict observed, no budget spent, and the task's recorded tip moves.
    /// The merge then waits for the new head: a stale read of the old head, then pending checks,
    /// hold it, and the eventual merge commit is pinned to the rebased head.
    /// </summary>
    [Fact]
    public async Task A_behind_base_pull_request_is_rebased_and_pushed_then_merged_on_its_new_heads_checks()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);
        Guid projectId = await SeedSemiLinearProjectAsync(store, node, repoPath, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On, existingProjectId: projectId);
        string oldHead = TryGit(worktree.Path, "rev-parse HEAD").Output.Trim();
        MoveMainWithoutOverlap(repoPath, "first");

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { HeadCommit = oldHead, BaseRefName = "main" },
            HeadContainsBaseTip = false,
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        await engine.PollOnceAsync(cts.Token);

        inspector.MergeCommitHeadCommits.Should().BeEmpty("nothing merges on the checks of the pre-rebase head");

        await using (IQuerySession query = store.QuerySession())
        {
            RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
            run.State.Should().Be(RunState.AwaitingReview);
            run.ParkedReason.Should().BeNull();
            run.LastMechanicalRebaseSucceeded.Should().BeTrue();
            run.LastMechanicalRebaseFallback.Should().BeNull();
            run.LastMechanicalRebaseDetail.Should().Contain("force-pushed cleanly");
            string pushed = run.LastMechanicalRebasePushedCommit!;
            pushed.Should().NotBe(oldHead);
            TryGit(repoPath, $"ls-remote origin refs/heads/{worktree.Branch}").Output.Trim().Split('\t')[0]
                .Should().Be(pushed, "origin's branch tip is the rebased head");

            TaskAggregate task = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
            task.MechanicalResolutionAttempts.Should().Be(0, "a clean behind-base rebase spends no merge attempt");
            task.CloseoutAttempts.Should().Be(0, "the task is not reopened");
            task.LastPushedBranchTip.Should().Be(pushed);
            (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);

            IReadOnlyList<IEvent> runEvents = await query.Events.FetchStreamAsync(runId, token: cts.Token);
            runEvents.Should().NotContain(e => e.Data is PullRequestConflictObserved);
            runEvents.Should().NotContain(e => e.Data is RunSuperseded, "no follow-up session is dispatched");

            // GitHub still reporting the old head is its own lag, not a branch to rebase again.
            await engine.PollOnceAsync(cts.Token);
            RunDetails afterStaleRead = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
            afterStaleRead.State.Should().Be(RunState.AwaitingReview);
            afterStaleRead.LastMechanicalRebaseAt.Should().Be(run.LastMechanicalRebaseAt, "no second rebase was attempted");

            inspector.Snapshot = FakeInspector.Quiet() with { HeadCommit = pushed, BaseRefName = "main", HasPendingChecks = true };
            inspector.HeadContainsBaseTip = true;
            await engine.PollOnceAsync(cts.Token);
            inspector.MergeCommitHeadCommits.Should().BeEmpty("the merge waits while the new head's checks are pending");

            inspector.Snapshot = FakeInspector.Quiet() with { HeadCommit = pushed, BaseRefName = "main" };
            await engine.PollOnceAsync(cts.Token);
            inspector.MergeCommitHeadCommits.Should().Equal([pushed], "the merge is pinned to the rebased head");
        }

        await using IQuerySession final = store.QuerySession();
        (await final.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(RunState.Completed);
    }

    /// <summary>A failing check on the rebased head takes the ordinary failing-checks path, as on any freshly pushed head.</summary>
    [Fact]
    public async Task A_failing_check_on_a_behind_base_rebased_head_takes_the_ordinary_failing_checks_path()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);
        Guid projectId = await SeedSemiLinearProjectAsync(store, node, repoPath, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On, existingProjectId: projectId);
        MoveMainWithoutOverlap(repoPath, "first");

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { HeadCommit = TryGit(worktree.Path, "rev-parse HEAD").Output.Trim() },
            HeadContainsBaseTip = false,
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        await engine.PollOnceAsync(cts.Token);

        string pushed = (await LoadRunAsync(runId, cts.Token)).LastMechanicalRebasePushedCommit!;
        inspector.Snapshot = FakeInspector.Quiet() with { HeadCommit = pushed, FailingChecks = ["build"] };
        await engine.PollOnceAsync(cts.Token);

        inspector.MergeCommitHeadCommits.Should().BeEmpty();
        await using IQuerySession query = store.QuerySession();
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued);
        task.FollowUpKind.Should().Be(FollowUpKind.FailingChecks);
    }

    /// <summary>
    /// With no check registered, the settle window measures from the rebase push rather than the
    /// pull request's original push, so a project whose CI policy is <c>none</c> merges the rebased
    /// head only once that window has elapsed since the rebase.
    /// </summary>
    [Fact]
    public async Task A_ci_less_semi_linear_project_merges_a_rebased_head_only_after_the_settle_window_from_the_rebase_push()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);
        Guid projectId = await SeedSemiLinearProjectAsync(store, node, repoPath, cts.Token, CiPolicy.None);

        (_, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On, existingProjectId: projectId);
        MoveMainWithoutOverlap(repoPath, "first");

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                HeadCommit = TryGit(worktree.Path, "rev-parse HEAD").Output.Trim(),
                HasObservedChecks = false,
            },
            HeadContainsBaseTip = false,
        };
        // The seeded pull request was pushed long ago, so only the rebase push can still be inside the window.
        await NewEngine(store, node, inspector, worktrees, checksRegistrationSettleWindow: TimeSpan.FromMinutes(15))
            .PollOnceAsync(cts.Token);
        string pushed = (await LoadRunAsync(runId, cts.Token)).LastMechanicalRebasePushedCommit!;

        inspector.Snapshot = FakeInspector.Quiet() with { HeadCommit = pushed, HasObservedChecks = false };
        inspector.HeadContainsBaseTip = true;
        await NewEngine(store, node, inspector, worktrees, checksRegistrationSettleWindow: TimeSpan.FromMinutes(15))
            .PollOnceAsync(cts.Token);
        inspector.MergeCommitHeadCommits.Should().BeEmpty("the window measures from the rebase push");

        await NewEngine(store, node, inspector, worktrees, checksRegistrationSettleWindow: TimeSpan.Zero)
            .PollOnceAsync(cts.Token);
        inspector.MergeCommitHeadCommits.Should().Equal([pushed]);
        (await LoadRunAsync(runId, cts.Token)).State.Should().Be(RunState.Completed);
    }

    /// <summary>
    /// A queue of pre-approved pull requests merging one after another leaves this one behind again
    /// each time. Every rebase is clean progress and spends nothing, so even a budget of one never parks it.
    /// </summary>
    [Fact]
    public async Task Repeated_behind_base_rebases_never_spend_the_merge_attempt_budget()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);
        Guid projectId = await SeedSemiLinearProjectAsync(store, node, repoPath, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On, existingProjectId: projectId);
        FakeInspector inspector = new() { HeadContainsBaseTip = false };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees, maxMechanicalResolutionAttempts: 1);

        string head = TryGit(worktree.Path, "rev-parse HEAD").Output.Trim();
        List<string> pushes = [];
        foreach (string landed in new[] { "first", "second", "third" })
        {
            MoveMainWithoutOverlap(repoPath, landed);
            inspector.Snapshot = FakeInspector.Quiet() with { HeadCommit = head };
            await engine.PollOnceAsync(cts.Token);

            RunDetails run = await LoadRunAsync(runId, cts.Token);
            run.State.Should().Be(RunState.AwaitingReview, $"the rebase after {landed} is progress, not a park");
            run.LastMechanicalRebaseSucceeded.Should().BeTrue();
            head = run.LastMechanicalRebasePushedCommit!;
            pushes.Add(head);
        }

        pushes.Should().OnlyHaveUniqueItems();
        await using IQuerySession query = store.QuerySession();
        TaskAggregate task = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        task.MechanicalResolutionAttempts.Should().Be(0);

        inspector.Snapshot = FakeInspector.Quiet() with { HeadCommit = head };
        inspector.HeadContainsBaseTip = true;
        await engine.PollOnceAsync(cts.Token);
        inspector.MergeCommitHeadCommits.Should().Equal([head]);
    }

    /// <summary>
    /// A behind-base rebase that cannot be completed leaves the branch on GitHub and the worktree as
    /// they were and parks naming the hand rebase, with the rebase's own reason and no review lap.
    /// One that stops on a conflict takes the rebase follow-up instead
    /// (<see cref="A_semi_linear_behind_base_rebase_that_stops_on_a_conflict_dispatches_the_rebase_follow_up"/>).
    /// </summary>
    [Theory]
    [InlineData("missing-worktree")]
    [InlineData("other-base")]
    public async Task A_behind_base_rebase_that_cannot_be_completed_parks_and_leaves_the_branch_as_it_was(string shape)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);
        Guid projectId = await SeedSemiLinearProjectAsync(store, node, repoPath, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On, existingProjectId: projectId);
        string oldHead = TryGit(worktree.Path, "rev-parse HEAD").Output.Trim();
        SeedGenuineConflictOnMain(repoPath);
        string expectedDetail = shape switch
        {
            "missing-worktree" => "retained worktree is missing",
            _ => "actual base is release",
        };
        if (shape == "missing-worktree")
        {
            Directory.Delete(worktree.Path, recursive: true);
        }

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                HeadCommit = oldHead,
                BaseRefName = shape == "other-base" ? "release" : "main",
            },
            HeadContainsBaseTip = false,
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        inspector.MergeCommitHeadCommits.Should().BeEmpty();
        TryGit(repoPath, $"ls-remote origin refs/heads/{worktree.Branch}").Output.Trim().Split('\t')[0]
            .Should().Be(oldHead, "nothing was pushed");
        if (shape != "missing-worktree")
        {
            TryGit(worktree.Path, "rev-parse HEAD").Output.Trim().Should().Be(oldHead);
            TryGit(worktree.Path, "status --porcelain").Output.Trim().Should().BeEmpty();
        }

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        string behindBranch = shape == "other-base" ? "release" : "main";
        run.ParkedReason.Should().Contain($"behind its base {behindBranch}")
            .And.Contain(expectedDetail)
            .And.Contain($"h9k pr resolve {DomainId.Short(taskId)} --rebase");
        run.LastMechanicalRebaseFallback.Should().Be(MechanicalRebaseFallback.Parked);
        run.LastMechanicalRebaseDetail.Should().Contain(expectedDetail);

        (await query.Events.FetchStreamAsync(runId, token: cts.Token))
            .Should().NotContain(e => e.Data is PullRequestConflictObserved);
        TaskAggregate task = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        task.CloseoutAttempts.Should().Be(0, "a behind-base fallback parks; it takes no review lap");
        task.MechanicalResolutionAttempts.Should().Be(0);
    }

    /// <summary>
    /// A semi-linear behind-base rebase that stops on a conflict, though GitHub reads the branch as
    /// mergeable, is a replay conflict: it takes the rebase follow-up an openly conflicting branch
    /// takes, keyed on the inspected head, rather than parking, and leaves the branch as it was.
    /// </summary>
    [Fact]
    public async Task A_semi_linear_behind_base_rebase_that_stops_on_a_conflict_dispatches_the_rebase_follow_up()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);
        Guid projectId = await SeedSemiLinearProjectAsync(store, node, repoPath, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On, existingProjectId: projectId);
        string oldHead = TryGit(worktree.Path, "rev-parse HEAD").Output.Trim();
        SeedGenuineConflictOnMain(repoPath);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { HeadCommit = oldHead, BaseRefName = "main" },
            HeadContainsBaseTip = false,
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        inspector.MergeCommitHeadCommits.Should().BeEmpty();
        TryGit(repoPath, $"ls-remote origin refs/heads/{worktree.Branch}").Output.Trim().Split('\t')[0]
            .Should().Be(oldHead, "nothing was pushed");
        TryGit(worktree.Path, "rev-parse HEAD").Output.Trim().Should().Be(oldHead);
        TryGit(worktree.Path, "status --porcelain").Output.Trim().Should().BeEmpty();

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Superseded, "the follow-up hands the pull request to a successor");
        run.LastMechanicalRebaseFallback.Should().Be(MechanicalRebaseFallback.ReviewLap);
        run.LastMechanicalRebaseDetail.Should().Contain("did not apply cleanly");
        run.LastConflictWasReplay.Should().BeTrue();

        (await query.Events.FetchStreamAsync(runId, token: cts.Token))
            .Should().ContainSingle(e => e.Data is PullRequestConflictObserved)
            .Which.Data.Should().BeOfType<PullRequestConflictObserved>()
            .Which.ReplayConflict.Should().BeTrue();

        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued);
        task.FollowUpKind.Should().Be(FollowUpKind.Rebase);
        task.FollowUpReason.Should().Contain("could not be replayed commit by commit onto its base")
            .And.Contain("behind-base rebase stopped on a conflict")
            .And.Contain($"h9k pr resolve {DomainId.Short(taskId)} --rebase")
            .And.NotContain("conflicts with its base");

        TaskAggregate aggregate = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        aggregate.LastAutomaticObstructionKey.Should().Be($"Rebase:{oldHead}");
        aggregate.CloseoutAttempts.Should().Be(1);
        aggregate.MechanicalResolutionAttempts.Should().Be(0);
    }

    /// <summary>
    /// On the rebase method, GitHub's "This branch can't be rebased" refusal of a branch it reads as
    /// mergeable (origin: PR #810) spends no merge attempt. The mechanical rebase that fails sends it
    /// down the openly conflicting path's rebase follow-up, keyed on the inspected head.
    /// </summary>
    [Fact]
    public async Task A_rebase_refusal_whose_mechanical_rebase_fails_dispatches_the_rebase_follow_up_without_spending_a_merge_attempt()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On);
        string head = TryGit(worktree.Path, "rev-parse HEAD").Output.Trim();
        SeedGenuineConflictOnMain(repoPath);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { HeadCommit = head },
            MergeFailureMessage = RebaseRefusal,
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        inspector.MergeAttempts.Should().Be(1);
        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Superseded);
        run.LastAutoMergeSucceeded.Should().BeFalse();
        run.LastAutoMergeFailureReason.Should().Contain("can't be rebased");
        run.LastMechanicalRebaseFallback.Should().Be(MechanicalRebaseFallback.ReviewLap);
        run.LastConflictWasReplay.Should().BeTrue();

        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued);
        task.FollowUpKind.Should().Be(FollowUpKind.Rebase);
        task.FollowUpReason.Should().Contain("could not be replayed commit by commit onto its base")
            .And.Contain("GitHub refused the rebase merge")
            .And.Contain($"h9k pr resolve {DomainId.Short(taskId)} --rebase");

        IReadOnlyList<IEvent> taskEvents = await query.Events.FetchStreamAsync(taskId, token: cts.Token);
        taskEvents.Should().NotContain(e => e.Data is TaskEvents.TaskMechanicalResolutionAttempted);
        TaskAggregate aggregate = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        aggregate.MechanicalResolutionAttempts.Should().Be(0, "a refusal another attempt would meet again spends none");
        aggregate.LastAutomaticObstructionKey.Should().Be($"Rebase:{head}");
    }

    /// <summary>
    /// GitHub's rebase refusal whose mechanical rebase applies cleanly force-pushes the rebased
    /// branch and leaves the run watching it, with no reopen and no merge attempt spent.
    /// </summary>
    [Fact]
    public async Task A_rebase_refusal_whose_mechanical_rebase_applies_cleanly_force_pushes_without_a_reopen()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On);
        string head = TryGit(worktree.Path, "rev-parse HEAD").Output.Trim();
        MoveMainWithoutOverlap(repoPath, "refused");

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { HeadCommit = head },
            MergeFailureMessage = RebaseRefusal,
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.AwaitingReview);
        run.LastMechanicalRebaseSucceeded.Should().BeTrue();
        TryGit(repoPath, $"ls-remote origin refs/heads/{worktree.Branch}").Output.Trim().Split('\t')[0]
            .Should().Be(run.LastMechanicalRebasePushedCommit);

        (await query.Events.FetchStreamAsync(runId, token: cts.Token))
            .Should().NotContain(e => e.Data is PullRequestConflictObserved);
        TaskAggregate aggregate = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        aggregate.State.Should().Be(TaskState.Done, "a clean force-push is never reopened for");
        aggregate.MechanicalResolutionAttempts.Should().Be(0);
        aggregate.CloseoutAttempts.Should().Be(0);

        await RetireWatchAsync(store, runId, cts.Token);
    }

    /// <summary>
    /// A replay conflict repeating on the same head parks on the existing per-obstruction cap, with
    /// the replay reason at the head of the park reason rather than the branch conflicting with its base.
    /// </summary>
    [Fact]
    public async Task A_replay_conflict_on_the_same_head_parks_on_the_per_obstruction_cap_with_the_replay_reason()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On,
            priorAutomaticReopens: 2, priorObstructionKey: "Rebase:deadbeef");
        SeedGenuineConflictOnMain(repoPath);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { HeadCommit = "deadbeef" },
            MergeFailureMessage = RebaseRefusal,
        };
        await NewEngine(
            store, node, inspector, worktrees,
            maxAutomaticCloseoutRuns: 10, maxCloseoutLapsPerObstruction: 2).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.ParkedReason.Should().StartWith(
                "The pull request's branch could not be replayed commit by commit onto its base, although GitHub "
                + "reports it mergeable")
            .And.Contain("survived 2 automatic lap(s)")
            .And.Contain($"h9k pr resolve {DomainId.Short(taskId)} --rebase")
            .And.NotContain("conflicting with its base");

        TaskAggregate aggregate = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        aggregate.MechanicalResolutionAttempts.Should().Be(0);
        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);
    }

    /// <summary>A merge failure that is not GitHub's rebase refusal still spends a merge attempt, and takes no rebase path.</summary>
    [Fact]
    public async Task An_unrecognised_merge_failure_still_spends_a_merge_attempt()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet(),
            MergeFailureMessage = "gh pr merge exited 1: Pull Request is not mergeable",
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.AwaitingReview);
        run.LastMechanicalRebaseAt.Should().BeNull("no rebase path is taken");
        (await query.Events.FetchStreamAsync(runId, token: cts.Token))
            .Should().NotContain(e => e.Data is PullRequestConflictObserved);
        TaskAggregate aggregate = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        aggregate.MechanicalResolutionAttempts.Should().Be(1);

        await RetireWatchAsync(store, runId, cts.Token);
    }

    /// <summary>GitHub's GraphQL refusal of a rebase merge it cannot replay, as <c>gh pr merge --rebase</c> reports it.</summary>
    private const string RebaseRefusal =
        "gh pr merge exited 1: GraphQL: This branch can't be rebased (mergePullRequest)";

    /// <summary>
    /// The task advancing while the behind-base rebase waits for the repository lock abandons the
    /// attempt before it touches anything: nothing is pushed, the run does not park (a park appends
    /// unfenced over whatever moved the task), and the attempt is on the record as abandoned.
    /// </summary>
    [Fact]
    public async Task A_behind_base_rebase_abandoned_on_a_stale_fence_neither_pushes_nor_parks()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);
        Guid projectId = await SeedSemiLinearProjectAsync(store, node, repoPath, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On, existingProjectId: projectId);
        string oldHead = TryGit(worktree.Path, "rev-parse HEAD").Output.Trim();
        MoveMainWithoutOverlap(repoPath, "first");

        LockRacingWorktrees racing = new(worktrees, async () =>
        {
            await using IDocumentSession session = store.LightweightSession();
            session.Events.Append(taskId, new TaskEvents.TaskBranchPushed(taskId, worktree.Branch, oldHead, Now));
            await session.SaveChangesAsync(cts.Token);
        });
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { HeadCommit = oldHead },
            HeadContainsBaseTip = false,
        };
        await NewEngine(store, node, inspector, racing).PollOnceAsync(cts.Token);

        TryGit(repoPath, $"ls-remote origin refs/heads/{worktree.Branch}").Output.Trim().Split('\t')[0]
            .Should().Be(oldHead, "nothing is pushed");
        TryGit(worktree.Path, "rev-parse HEAD").Output.Trim().Should().Be(oldHead);

        RunDetails run = await LoadRunAsync(runId, cts.Token);
        run.State.Should().Be(RunState.AwaitingReview, "an abandoned attempt does not park; the next sweep decides");
        run.ParkedReason.Should().BeNull();
        run.LastMechanicalRebaseSucceeded.Should().BeFalse();
        run.LastMechanicalRebaseFallback.Should().Be(MechanicalRebaseFallback.Abandoned);
        run.LastMechanicalRebaseDetail.Should().Contain("advanced while this attempt waited");

        await RetireWatchAsync(store, runId, cts.Token);
    }

    /// <summary>Runs a hook once, ahead of the first repository-lock acquisition, so a test can move the task while the lock is awaited.</summary>
    private sealed class LockRacingWorktrees(IWorktreeManager inner, Func<Task> beforeLock) : IWorktreeManager
    {
        private Func<Task>? _beforeLock = beforeLock;

        public Task<Worktree> CreateAsync(WorktreeRequest request, CancellationToken cancellationToken) =>
            inner.CreateAsync(request, cancellationToken);

        public Task<Worktree> CheckoutExistingAsync(FollowUpWorktreeRequest request, CancellationToken cancellationToken) =>
            inner.CheckoutExistingAsync(request, cancellationToken);

        public Task<Worktree> CreatePrReviewCheckoutAsync(PrReviewWorktreeRequest request, CancellationToken cancellationToken) =>
            inner.CreatePrReviewCheckoutAsync(request, cancellationToken);

        public Task RemoveAsync(string repositoryPath, string worktreePath, CancellationToken cancellationToken) =>
            inner.RemoveAsync(repositoryPath, worktreePath, cancellationToken);

        public Task DeletePrReviewTrackingRefAsync(string repositoryPath, int pullRequestNumber, CancellationToken cancellationToken) =>
            inner.DeletePrReviewTrackingRefAsync(repositoryPath, pullRequestNumber, cancellationToken);

        public Task DeleteBranchEverywhereAsync(
            string repositoryPath, string branch, Func<CancellationToken, Task<RemoteBranchDeletionOwner>> readRemoteDeletion,
            CancellationToken cancellationToken) =>
            inner.DeleteBranchEverywhereAsync(repositoryPath, branch, readRemoteDeletion, cancellationToken);

        public Task PruneAsync(string repositoryPath, CancellationToken cancellationToken) =>
            inner.PruneAsync(repositoryPath, cancellationToken);

        public Task<CheckoutRefresh> RefreshReadingCheckoutAsync(
            string checkoutPath, string branch, CancellationToken cancellationToken) =>
            inner.RefreshReadingCheckoutAsync(checkoutPath, branch, cancellationToken);

        public async Task<IAsyncDisposable> AcquireRepositoryLockAsync(string repositoryPath, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _beforeLock, null) is { } hook)
            {
                await hook();
            }

            return await inner.AcquireRepositoryLockAsync(repositoryPath, cancellationToken);
        }

        public Task<IAsyncDisposable> AcquireCheckoutLockAsync(string checkoutPath, CancellationToken cancellationToken) =>
            inner.AcquireCheckoutLockAsync(checkoutPath, cancellationToken);
    }

    /// <summary>Pushes a commit to origin/main touching a file no task branch does, so a rebase onto it is clean.</summary>
    private static void MoveMainWithoutOverlap(string repoPath, string label)
    {
        File.WriteAllText(Path.Combine(repoPath, $"OTHER-{label}.md"), $"{label} change on main\n");
        Git(repoPath, "add -A");
        Git(repoPath, $"-c user.name=Test -c user.email=t@t commit -qm \"main moved: {label}\"");
        Git(repoPath, "push -q origin main");
    }

    /// <summary>
    /// A semi-linear read that cannot answer (the compare call failing, or no head commit to ask
    /// about) is a failed attempt, so a persistent failure ends in the budget-spent park, worded for
    /// a merge commit, rather than retrying forever.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_semi_linear_read_that_cannot_answer_is_counted_until_the_budget_parks_it(bool headKnown)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);
        Guid projectId = await SeedSemiLinearProjectAsync(store, node, repoPath, cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On, existingProjectId: projectId);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { HeadCommit = headKnown ? "cafe123" : null },
            HeadContainsBaseTip = null,
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees, maxMechanicalResolutionAttempts: 2);
        await engine.PollOnceAsync(cts.Token);
        await engine.PollOnceAsync(cts.Token);
        await engine.PollOnceAsync(cts.Token);

        inspector.MergeCommitHeadCommits.Should().BeEmpty("nothing merges on a sweep that could not read the base tip");
        inspector.MergeAttempts.Should().Be(0);
        inspector.BaseTipReads.Should().HaveCount(headKnown ? 2 : 0);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.ParkedReason.Should().Contain("2/2")
            .And.Contain(headKnown ? "Not Found" : "no head commit")
            .And.Contain("Rebase this pull request onto main and merge it by hand with a merge commit");

        TaskAggregate task = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        task.MechanicalResolutionAttempts.Should().Be(2);
    }

    /// <summary>
    /// A merge-commit call that fails, as a failed title read does inside it, is counted exactly
    /// the way a refused rebase merge is.
    /// </summary>
    [Fact]
    public async Task A_failed_merge_commit_call_is_counted_as_a_merge_attempt()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);
        Guid projectId = await SeedSemiLinearProjectAsync(store, node, repoPath, cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On, existingProjectId: projectId);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { HeadCommit = "cafe123" },
            MergeCommitFailureMessage = "gh pr view 7 --json title,body exited 1: HTTP 502",
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.AwaitingReview);
        run.LastAutoMergeSucceeded.Should().BeFalse();
        run.LastAutoMergeFailureReason.Should().Contain("HTTP 502");
        TaskAggregate task = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        task.MechanicalResolutionAttempts.Should().Be(1);

        await RetireWatchAsync(store, runId, cts.Token);
    }

    /// <summary>
    /// A squash project's pre-approved pull request is squash-merged pinned to the inspected head,
    /// with no behind-base read at all, and even when the head is behind its base: GitHub writes the
    /// squashed commit onto the base's current tip, so being behind is never a park.
    /// </summary>
    [Fact]
    public async Task A_pre_approved_task_on_a_squash_project_squash_merges_without_reading_the_base_tip()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);
        Guid projectId = await SeedProjectWithMergeMethodAsync(store, node, repoPath, MergeMethod.Squash, cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On, existingProjectId: projectId);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { HeadCommit = "cafe123", BaseRefName = "main" },
            HeadContainsBaseTip = false,
        };
        CloseoutSweepResult sweep = await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        sweep.MergesObserved.Should().Be(1);
        inspector.SquashHeadCommits.Should().Equal(["cafe123"], "the squash merge is pinned to the inspected head");
        inspector.BaseTipReads.Should().BeEmpty("a squash project never asks whether its head contains the base tip");
        inspector.MergeAttempts.Should().Be(0, "a squash project never rebase-merges");
        inspector.MergeCommitHeadCommits.Should().BeEmpty();

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(RunState.Completed);
        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);
    }

    /// <summary>
    /// A squash project whose snapshot carries no head commit, or whose squash call fails (as a
    /// failed title read does inside it), sends no merge that sweep: each is a counted attempt, and
    /// the spent budget parks telling a person to squash-merge it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_squash_merge_that_cannot_be_sent_is_counted_until_the_budget_parks_it(bool headKnown)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);
        Guid projectId = await SeedProjectWithMergeMethodAsync(store, node, repoPath, MergeMethod.Squash, cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On, existingProjectId: projectId);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { HeadCommit = headKnown ? "cafe123" : null },
            SquashFailureMessage = "gh pr view 7 --json title,body exited 1: HTTP 502",
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees, maxMechanicalResolutionAttempts: 2);
        await engine.PollOnceAsync(cts.Token);
        await engine.PollOnceAsync(cts.Token);
        await engine.PollOnceAsync(cts.Token);

        inspector.SquashHeadCommits.Should().HaveCount(
            headKnown ? 2 : 0, "a squash merge is never sent without a head to pin it to");
        inspector.MergeAttempts.Should().Be(0, "the unpinned rebase call is never a fallback");
        inspector.BaseTipReads.Should().BeEmpty();

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.LastAutoMergeSucceeded.Should().BeFalse();
        run.ParkedReason.Should().Contain("2/2")
            .And.Contain(headKnown ? "HTTP 502" : "no head commit")
            .And.Contain("Squash-merge it by hand");

        TaskAggregate task = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        task.MechanicalResolutionAttempts.Should().Be(2);
    }

    /// <summary>
    /// The three park reasons that tell a person to merge before any attempt is made (no check past
    /// the settle window, more threads than the read sees, Copilot's review never arriving) say to
    /// squash-merge on a squash project, so the hand merge they ask for matches the project's method.
    /// </summary>
    [Theory]
    [InlineData("no-checks", "squash-merge this pull request by hand")]
    [InlineData("truncated-threads", "squash-merge it by hand")]
    [InlineData("copilot-pending", "squash-merge without it")]
    public async Task A_squash_project_s_park_reasons_tell_a_person_to_squash_merge(string obstruction, string advice)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);
        Guid projectId = await SeedProjectWithMergeMethodAsync(store, node, repoPath, MergeMethod.Squash, cts.Token);

        (_, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On, existingProjectId: projectId);

        PullRequestSnapshot snapshot = obstruction switch
        {
            "no-checks" => FakeInspector.Quiet() with { HasObservedChecks = false },
            "truncated-threads" => FakeInspector.Quiet() with { ReviewThreadsTruncated = true },
            _ => FakeInspector.Quiet() with { CopilotReviewState = ExternalReviewState.RequestedPending },
        };
        FakeInspector inspector = new() { Snapshot = snapshot };
        await NewEngine(
            store, node, inspector, worktrees,
            copilotReviewSettleWindow: TimeSpan.Zero, checksRegistrationSettleWindow: TimeSpan.Zero)
            .PollOnceAsync(cts.Token);

        inspector.SquashHeadCommits.Should().BeEmpty();

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.ParkedReason.Should().Contain(advice);
    }

    private static Task<Guid> SeedSemiLinearProjectAsync(
        DocumentStore store, NodeContext node, string repoPath, CancellationToken cancellationToken,
        CiPolicy? ciPolicy = null) =>
        SeedProjectWithMergeMethodAsync(store, node, repoPath, MergeMethod.SemiLinear, cancellationToken, ciPolicy);

    private static async Task<Guid> SeedProjectWithMergeMethodAsync(
        DocumentStore store, NodeContext node, string repoPath, MergeMethod mergeMethod,
        CancellationToken cancellationToken, CiPolicy? ciPolicy = null)
    {
        Guid projectId = DomainId.New();
        await using IDocumentSession projectSession = store.LightweightSession();
        ProjectAggregate project = new();
        ProjectRegistered registered = ProjectDecider.Register(
            projectId, node.OwnerId, DomainId.New(), $"{mergeMethod.Word}-{projectId:N}", repoPath, null, "main", Now);
        project.Apply(registered);
        projectSession.Events.StartStream<ProjectAggregate>(
            projectId, registered,
            ProjectDecider.ChangeSettings(
                project,
                verifyCommands: Optional<IReadOnlyList<VerifyCommand>>.None,
                skipPermissions: Optional<bool>.None,
                contextLinks: Optional<IReadOnlyList<ContextLink>>.None,
                Now, node.OwnerId,
                ciPolicy: ciPolicy is null ? Optional<CiPolicy>.None : Optional<CiPolicy>.Of(ciPolicy),
                mergeMethod: Optional<MergeMethod>.Of(mergeMethod)));
        await projectSession.SaveChangesAsync(cancellationToken);
        return projectId;
    }

    /// <summary>
    /// GitHub not having reported a single check run yet (an empty statusCheckRollup, indistinguishable
    /// from a repository with no CI configured at all) is a visible wait within the settle window —
    /// not "CI green", so the daemon neither merges nor parks (independent pre-PR review, cycle 1,
    /// adversarial finding). A generous window next to the seeded pull request's own already-elapsed
    /// age keeps this deterministic without needing to fake wall-clock time.
    /// </summary>
    [Fact]
    public async Task A_pre_approved_task_neither_merges_nor_parks_while_checks_have_not_registered_yet()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On);

        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { HasObservedChecks = false } };
        CloseoutEngine engine = NewEngine(
            store, node, inspector, worktrees, checksRegistrationSettleWindow: TimeSpan.FromDays(3650));

        await engine.PollOnceAsync(cts.Token);

        inspector.MergeAttempts.Should().Be(0, "an empty rollup is not yet distinguishable from CI that hasn't registered");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.AwaitingReview, "still within the checks-registration settle window");
        run.ParkedReason.Should().BeNull("a transient registration lag is a wait, not a park");

        await RetireWatchAsync(store, runId, cts.Token);
    }

    /// <summary>
    /// Once the checks-registration settle window elapses with still no check observed, an empty
    /// rollup is STILL indistinguishable from a repository with no CI configured at all — trusting
    /// the silence used to be this gate's whole answer, but that reversed a prior ruling (security
    /// review idea 6be68ee2, daemon-consumers finding A): only a project that has said so out loud
    /// (<c>h9k project set --ci none</c>) gets that trust; every other project parks instead, naming
    /// the command. A zero-width window makes the very first observation already overdue, without
    /// needing to fake elapsed wall-clock time (mirrors the Copilot settle-window pair immediately
    /// below).
    /// </summary>
    [Fact]
    public async Task A_pre_approved_task_parks_once_the_checks_registration_settle_window_elapses_with_still_nothing_observed()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On);

        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { HasObservedChecks = false } };
        CloseoutEngine engine = NewEngine(
            store, node, inspector, worktrees, checksRegistrationSettleWindow: TimeSpan.Zero);

        await engine.PollOnceAsync(cts.Token);

        inspector.MergeAttempts.Should().Be(0, "an empty rollup is never trusted as \"no CI\" without the project saying so");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.ParkedReason.Should().Contain("h9k project set");
        run.ParkedReason.Should().Contain("--ci none");
    }

    /// <summary>
    /// The other side of the same gate: a project that has explicitly declared it runs no CI
    /// (<c>h9k project set --ci none</c>) gets the pre-setting behavior back — the continued
    /// silence past the settle window is trusted, and the merge proceeds exactly as it always did.
    /// </summary>
    [Fact]
    public async Task A_pre_approved_task_on_a_ci_less_project_merges_once_the_checks_registration_settle_window_elapses()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        Guid projectId = DomainId.New();
        await using (IDocumentSession projectSession = store.LightweightSession())
        {
            ProjectAggregate project = new();
            ProjectRegistered registered = ProjectDecider.Register(
                projectId, node.OwnerId, DomainId.New(), $"ci-less-{projectId:N}", repoPath, null, "main", Now);
            project.Apply(registered);
            projectSession.Events.StartStream<ProjectAggregate>(
                projectId, registered,
                ProjectDecider.ChangeSettings(
                    project,
                    verifyCommands: Optional<IReadOnlyList<VerifyCommand>>.None,
                    skipPermissions: Optional<bool>.None,
                    contextLinks: Optional<IReadOnlyList<ContextLink>>.None,
                    Now, node.OwnerId,
                    ciPolicy: Optional<CiPolicy>.Of(CiPolicy.None)));
            await projectSession.SaveChangesAsync(cts.Token);
        }

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On, existingProjectId: projectId);

        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { HasObservedChecks = false } };
        CloseoutEngine engine = NewEngine(
            store, node, inspector, worktrees, checksRegistrationSettleWindow: TimeSpan.Zero);

        await engine.PollOnceAsync(cts.Token);

        inspector.MergeAttempts.Should().Be(1, "the project declared it runs no CI, so the continued silence is trusted");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Completed);
    }

    /// <summary>
    /// GitHub's own 100-thread page cap can leave real unresolved threads unread, so
    /// UnresolvedReviewThreadCount reading zero is not the same claim as "every thread is
    /// resolved" — a permanent condition (the pull request will never carry fewer than 100
    /// threads), so this parks immediately rather than waiting out a clock that would never run
    /// out (independent pre-PR review, cycle 1, adversarial finding).
    /// </summary>
    [Fact]
    public async Task A_pre_approved_task_parks_when_the_review_thread_list_was_truncated()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On);

        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { ReviewThreadsTruncated = true } };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);

        await engine.PollOnceAsync(cts.Token);

        inspector.MergeAttempts.Should().Be(0, "a truncated thread read can never be trusted as fully resolved");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.ParkedReason.Should().Contain("100-thread page cap");
    }

    /// <summary>
    /// A required human approval, or an outstanding requested reviewer, is a visible waiting
    /// state, never a park (design ruling 3) — the daemon does nothing, and the run stays exactly
    /// where it was, watched, for the next sweep to check again.
    /// </summary>
    [Fact]
    public async Task A_pre_approved_task_waiting_on_human_approval_neither_merges_nor_parks()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { ReviewDecision = "REVIEW_REQUIRED" },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        await engine.PollOnceAsync(cts.Token);

        inspector.MergeAttempts.Should().Be(0, "nothing merges while a required approval is still outstanding");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.AwaitingReview, "waiting on human approval is visible, never a park");
        run.ExternalReviewDecision.Should().Be("REVIEW_REQUIRED");

        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done, "the task itself is untouched by the wait");

        await RetireWatchAsync(store, runId, cts.Token);
    }

    /// <summary>
    /// The first of after-human-review's two extra gates (task: the people a pull request is
    /// waiting on are named, and pre-approval gains a mode that waits for human review): every
    /// gate a plain pre-approved task merges on reads clean here, and it still does not merge,
    /// because no human reviewer has ever been requested on the pull request. A visible wait with
    /// no clock, not a park — the owner adds a reviewer, or flips the mode.
    /// </summary>
    [Fact]
    public async Task An_after_human_review_task_holds_while_no_human_reviewer_has_been_requested()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.AfterHumanReview);

        FakeInspector inspector = new() { Snapshot = FakeInspector.Reviewed(everRequested: []) };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);

        await engine.PollOnceAsync(cts.Token);

        inspector.MergeAttempts.Should().Be(0,
            "plain pre-approval would have merged this — waiting for a person to be asked at all is the "
            + "whole of what this mode adds");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.AwaitingReview);
        run.ParkedReason.Should().BeNull("nothing is wrong; a person simply has not been asked yet");
        run.ExternalHumanReviewEverRequested.Should().BeFalse(
            "the observation is recorded so h9k task show and h9k status can say which gate is holding it");

        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done, "the task itself is untouched by the wait");

        await RetireWatchAsync(store, runId, cts.Token);
    }

    /// <summary>
    /// The second gate clearing: the one reviewer who was requested has approved the current head,
    /// so the daemon merges on its own exactly as plain pre-approval would.
    /// </summary>
    [Fact]
    public async Task An_after_human_review_task_merges_once_its_one_requested_reviewer_approves()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.AfterHumanReview);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Reviewed(
                everRequested: ["alice"], reviewers: [FakeInspector.Approved("alice")]),
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);

        CloseoutSweepResult sweep = await engine.PollOnceAsync(cts.Token);

        sweep.Should().Be(new CloseoutSweepResult(RunsInspected: 1, MergesObserved: 1));
        inspector.MergeAttempts.Should().Be(1);
        inspector.MergeAttemptedHeadCommits.Should().Equal([FakeInspector.ReviewedHead],
            "the merge is told to match the head the approval itself was left on");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Completed);
        run.ExternalHumanReviewEverRequested.Should().BeTrue();

        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done);
    }

    /// <summary>
    /// Two requested reviewers, one of them not yet satisfied — in either of the two shapes that
    /// produces. A request still pending is refused by the gate every automatic merge already
    /// checks; a request GitHub retired when its reviewer answered WITHOUT approving is the shape
    /// only this mode catches, and the one a plain pre-approved task would have merged straight
    /// past (a repository with no branch rule reports no reviewDecision at all, so a comment reads
    /// as satisfied there).
    /// </summary>
    [Fact]
    public async Task An_after_human_review_task_holds_while_one_of_two_requested_reviewers_is_outstanding()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (_, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.AfterHumanReview);

        // Shape one: bob's request is still pending.
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Reviewed(
                everRequested: ["alice", "bob"],
                reviewers: [FakeInspector.Approved("alice")],
                outstanding: ["bob"]),
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        await engine.PollOnceAsync(cts.Token);

        inspector.MergeAttempts.Should().Be(0, "bob is still asked to look");

        // Shape two: bob answered, but with a comment rather than an approval, so GitHub retired
        // his pending request and every gate a plain pre-approved task reads is now clean.
        inspector.Snapshot = FakeInspector.Reviewed(
            everRequested: ["alice", "bob"],
            reviewers: [FakeInspector.Approved("alice"), FakeInspector.Commented("bob")]);
        await engine.PollOnceAsync(cts.Token);

        inspector.MergeAttempts.Should().Be(0, "a comment is not an approval of the head");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.AwaitingReview);
        run.ParkedReason.Should().BeNull();
        run.ExternalHumanReviewersAwaitingApprovalLogins.Should().Equal(["bob"],
            "the display names the same person the gate is holding for, never a second answer of its own");

        await RetireWatchAsync(store, runId, cts.Token);
    }

    /// <summary>
    /// The same shape one step further out, where the only reviewer ever requested is a TEAM
    /// (independent pre-PR review, cycle 1, both lenses). A member's comment-only review retires
    /// GitHub's pending team request, so the outstanding-reviewer gate goes quiet and every gate a
    /// plain pre-approved task reads is clean — and the slug itself can never carry an approval. So
    /// the team's requirement is answered by a standing approval of the head from anybody: while
    /// there is none, the merge waits and names the team; once a member approves, it merges.
    /// </summary>
    [Fact]
    public async Task An_after_human_review_task_holds_while_a_requested_team_has_answered_without_approving()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (_, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.AfterHumanReview);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Reviewed(
                everRequested: ["team:platform"], reviewers: [FakeInspector.Commented("member")]),
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        await engine.PollOnceAsync(cts.Token);

        inspector.MergeAttempts.Should().Be(0, "nobody has approved the head the team was asked to look at");

        await using (IQuerySession query = store.QuerySession())
        {
            RunDetails held = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
            held.State.Should().Be(RunState.AwaitingReview);
            held.ParkedReason.Should().BeNull("nothing is wrong; a person simply has not approved yet");
            held.ExternalHumanReviewersAwaitingApprovalLogins.Should().Equal(["team:platform"],
                "the display names the team, since it is who was asked and no login can be invented for it");
        }

        // The member approves, which is the only thing a team's request ever produces.
        inspector.Snapshot = FakeInspector.Reviewed(
            everRequested: ["team:platform"], reviewers: [FakeInspector.Approved("member")]);
        await engine.PollOnceAsync(cts.Token);

        inspector.MergeAttempts.Should().Be(1, "a member's approval is what answers for the slug");

        await using IQuerySession merged = store.QuerySession();
        RunDetails run = (await merged.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Completed);
    }

    /// <summary>
    /// The emergency path (task: ... and pre-approval gains a mode that waits for human review):
    /// the owner flips after-human-review to on, and the next sweep merges on GitHub's own gates
    /// alone, with the reviewer wait gone rather than waived case by case.
    /// </summary>
    [Fact]
    public async Task Flipping_after_human_review_to_on_merges_on_the_next_sweep()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.AfterHumanReview);

        FakeInspector inspector = new() { Snapshot = FakeInspector.Reviewed(everRequested: []) };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);

        await engine.PollOnceAsync(cts.Token);
        inspector.MergeAttempts.Should().Be(0, "no reviewer has been requested, so the mode holds");

        await using (IDocumentSession flip = store.LightweightSession())
        {
            TaskAggregate task = (await flip.Events.AggregateStreamAsync<TaskAggregate>(
                taskId, token: cts.Token))!;
            flip.Events.Append(taskId, TaskDecider.SetPreApproved(
                task, PreApprovalMode.On, Now, node.OwnerId, taskClosedOut: false));
            await flip.SaveChangesAsync(cts.Token);
        }

        CloseoutSweepResult afterFlip = await engine.PollOnceAsync(cts.Token);

        afterFlip.Should().Be(new CloseoutSweepResult(RunsInspected: 1, MergesObserved: 1));
        inspector.MergeAttempts.Should().Be(1, "GitHub's own gates read satisfied and nothing else is owed");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Completed);
    }

    /// <summary>
    /// Exhausting the pre-approved task's own mechanical-resolution budget parks the run with an
    /// itemized reason, the same "matching the existing pr-resolve retry-budget pattern" shape
    /// the acceptance criteria call for (design ruling 6).
    /// </summary>
    [Fact]
    public async Task A_pre_approved_merge_that_keeps_failing_mechanically_parks_once_the_budget_is_spent()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet(),
            MergeFailureMessage = "gh pr merge exited 1: Pull Request is not mergeable",
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees, maxMechanicalResolutionAttempts: 2);

        await engine.PollOnceAsync(cts.Token);
        await engine.PollOnceAsync(cts.Token);
        CloseoutSweepResult third = await engine.PollOnceAsync(cts.Token);

        inspector.MergeAttempts.Should().Be(2, "the third sweep parks instead of spending a fourth attempt");
        third.Should().Be(new CloseoutSweepResult(RunsInspected: 1, MergesObserved: 0));

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.ParkedReason.Should().Contain("2/2").And.Contain("Pull Request is not mergeable");

        TaskAggregate task = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        task.MechanicalResolutionAttempts.Should().Be(2);
    }

    /// <summary>
    /// A requested Copilot review still within the bounded settle window is a visible wait, not a
    /// park — <see cref="RunDetails.CopilotReviewRequestPendingSince"/> anchors to the sweep that
    /// first observed it pending (design ruling 2).
    /// </summary>
    [Fact]
    public async Task A_freshly_requested_copilot_review_waits_within_the_settle_window_without_parking()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { CopilotReviewState = ExternalReviewState.RequestedPending },
        };
        CloseoutEngine engine = NewEngine(
            store, node, inspector, worktrees, copilotReviewSettleWindow: TimeSpan.FromHours(24));

        await engine.PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.AwaitingReview, "still within the settle window");
        run.CopilotReviewRequestPendingSince.Should().NotBeNull(
            "the anchor is set the moment the request is first observed pending");

        await RetireWatchAsync(store, runId, cts.Token);
    }

    /// <summary>
    /// A requested Copilot review that never arrives within the bounded settle window parks the
    /// task with that reason instead of waiting forever (design ruling 2) — a zero-width window
    /// makes the very first observation already overdue, without needing to fake elapsed wall-clock
    /// time.
    /// </summary>
    [Fact]
    public async Task A_pre_approved_task_parks_once_a_requested_copilot_review_outlasts_the_settle_window()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { CopilotReviewState = ExternalReviewState.RequestedPending },
        };
        CloseoutEngine engine = NewEngine(
            store, node, inspector, worktrees, copilotReviewSettleWindow: TimeSpan.Zero);

        await engine.PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails parked = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        parked.State.Should().Be(RunState.CloseoutParked);
        parked.ParkedReason.Should().Contain("Copilot").And.Contain("settle window");
    }

    /// <summary>
    /// True closeout is the only completion signal a dependency chain accepts (Decisions Log
    /// #34), so the node that observes the merge is the node that unblocks the dependents.
    /// </summary>
    [Fact]
    public async Task An_observed_merge_unblocks_the_tasks_that_were_waiting_on_it()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, _, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);
        Guid dependentId = await SeedBlockedDependentAsync(store, node.OwnerId, taskId, cts.Token);

        await using (IQuerySession before = store.QuerySession())
        {
            TaskListItem blocked = (await before.LoadAsync<TaskListItem>(dependentId, cts.Token))!;
            blocked.State.Should().Be(TaskState.Blocked, "a Done-but-unmerged dependency still blocks");
        }

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        TaskListItem dependent = (await query.LoadAsync<TaskListItem>(dependentId, cts.Token))!;
        dependent.State.Should().Be(TaskState.Queued, "its last blocker reached true closeout");
        dependent.UnmetDependencies.Should().BeEmpty();
        dependent.AssignedOwnerId.Should().Be(node.OwnerId, "unblocking never changes whose work it is");
    }

    /// <summary>
    /// Where this platform pushes a merged branch's deletion itself, the push closes every open pull
    /// request based on the branch, so closeout asks the provider first and pushes nothing when one is
    /// there or the list cannot be read. Where GitHub owns the deletion it neither asks nor pushes. The
    /// rest of closeout is the same in every case. The pull requests listed here belong to no task in
    /// the store: only the provider's answer counts. The empty list, which does push, is
    /// <see cref="Merge_completes_the_run_removes_the_worktree_and_deletes_the_branch_everywhere"/>.
    /// </summary>
    [Theory]
    [InlineData("one")]
    [InlineData("several")]
    [InlineData("unreadable")]
    [InlineData("github")]
    public async Task Closeout_pushes_no_branch_deletion_that_could_close_a_pull_request(string scenario)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, string originPath, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);
        (Guid taskId, Guid runId, Worktree worktree) =
            await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);
        Guid dependentId = await SeedBlockedDependentAsync(store, node.OwnerId, taskId, cts.Token);

        List<string> calls = [];
        FakeInspector inspector = new()
        {
            Calls = calls,
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
            DeletesHeadBranchOnMerge = scenario == "github",
            ListFailure = scenario == "unreadable" ? new TimeoutException("gh pr list outran its deadline") : null,
            OpenPullRequestsOnBranch = scenario == "several"
                ? [new(901, "https://github.com/x/y/pull/901"), new(902, "https://github.com/x/y/pull/902")]
                : [new(901, "https://github.com/x/y/pull/901")],
        };
        RecordingWorktrees recording = new(worktrees, calls);
        ListLogger<CloseoutEngine> logger = new();

        await NewEngine(store, node, inspector, recording, logger: logger).PollOnceAsync(cts.Token);

        const string list = nameof(IPullRequestInspector.ListOpenPullRequestsBasedOnAsync);
        const string cleanup = nameof(IWorktreeManager.DeleteBranchEverywhereAsync);
        if (scenario == "github")
        {
            calls.Should().NotContain(list, "GitHub's own deletion retargets the pull requests, so nothing needs listing");
        }
        else
        {
            inspector.ListedBases.Should().Equal([worktree.Branch], "an answer that blocks the push is final");
            calls.IndexOf(list).Should().Be(calls.IndexOf(cleanup) - 1, "the read is the last step before the cleanup");
            calls.IndexOf(nameof(IWorktreeManager.RemoveAsync)).Should().BeInRange(0, calls.IndexOf(list) - 1);
        }

        recording.RemoteDeletions.Should().Equal(scenario switch
        {
            "github" => RemoteBranchDeletionOwner.GitHub,
            "unreadable" => RemoteBranchDeletionOwner.WithheldForUnreadPullRequests,
            _ => RemoteBranchDeletionOwner.WithheldForOpenPullRequest,
        });
        inspector.Retargets.Should().BeEmpty("cleanup never changes a pull request's base");

        TryGit(originPath, $"rev-parse --verify refs/heads/{worktree.Branch}").ExitCode
            .Should().Be(0, "this platform pushes no deletion");
        TryGit(repoPath, $"rev-parse --verify refs/heads/{worktree.Branch}").ExitCode
            .Should().NotBe(0, "the local branch goes in every case");
        Directory.Exists(worktree.Path).Should().BeFalse();

        string[] warnings =
        [
            .. logger.Entries.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message)
                .Where(message => message.Contains(worktree.Branch, StringComparison.Ordinal)),
        ];
        if (scenario == "github")
        {
            warnings.Should().BeEmpty();
        }
        else
        {
            string warning = warnings.Should().ContainSingle().Subject;
            warning.Should().Contain("safe to delete by hand once no open pull request is based on it");
            string[] named = scenario == "unreadable"
                ? ["gh pr list outran its deadline"]
                : [.. inspector.OpenPullRequestsOnBranch.Select(pullRequest => pullRequest.Url)];
            warning.Should().ContainAll(named);
        }

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(RunState.Completed);
        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);
        (await query.LoadAsync<TaskListItem>(dependentId, cts.Token))!.State.Should().Be(TaskState.Queued);
        (await query.Query<RunDetails>().Where(run => run.PullRequestNumber == 901 || run.PullRequestNumber == 902)
            .CountAsync(cts.Token)).Should().Be(0, "no run on this node owns a listed pull request");
    }

    /// <summary>Records each call by method name into a shared list, then passes it to the real manager.</summary>
    private sealed class RecordingWorktrees(IWorktreeManager inner, List<string> calls) : IWorktreeManager
    {
        /// <summary>What each branch cleanup read about the deletion on origin, in call order.</summary>
        public List<RemoteBranchDeletionOwner> RemoteDeletions { get; } = [];

        public Task<Worktree> CreateAsync(WorktreeRequest request, CancellationToken cancellationToken) =>
            Recorded(nameof(CreateAsync)).CreateAsync(request, cancellationToken);

        public Task<Worktree> CheckoutExistingAsync(FollowUpWorktreeRequest request, CancellationToken cancellationToken) =>
            Recorded(nameof(CheckoutExistingAsync)).CheckoutExistingAsync(request, cancellationToken);

        public Task<Worktree> CreatePrReviewCheckoutAsync(PrReviewWorktreeRequest request, CancellationToken cancellationToken) =>
            Recorded(nameof(CreatePrReviewCheckoutAsync)).CreatePrReviewCheckoutAsync(request, cancellationToken);

        public Task RemoveAsync(string repositoryPath, string worktreePath, CancellationToken cancellationToken) =>
            Recorded(nameof(RemoveAsync)).RemoveAsync(repositoryPath, worktreePath, cancellationToken);

        public Task DeletePrReviewTrackingRefAsync(string repositoryPath, int pullRequestNumber, CancellationToken cancellationToken) =>
            Recorded(nameof(DeletePrReviewTrackingRefAsync))
                .DeletePrReviewTrackingRefAsync(repositoryPath, pullRequestNumber, cancellationToken);

        public Task DeleteBranchEverywhereAsync(
            string repositoryPath, string branch, Func<CancellationToken, Task<RemoteBranchDeletionOwner>> readRemoteDeletion,
            CancellationToken cancellationToken)
        {
            return Recorded(nameof(DeleteBranchEverywhereAsync)).DeleteBranchEverywhereAsync(
                repositoryPath,
                branch,
                async token =>
                {
                    RemoteBranchDeletionOwner owner = await readRemoteDeletion(token);
                    RemoteDeletions.Add(owner);
                    return owner;
                },
                cancellationToken);
        }

        public Task PruneAsync(string repositoryPath, CancellationToken cancellationToken) =>
            Recorded(nameof(PruneAsync)).PruneAsync(repositoryPath, cancellationToken);

        public Task<CheckoutRefresh> RefreshReadingCheckoutAsync(
            string checkoutPath, string branch, CancellationToken cancellationToken) =>
            Recorded(nameof(RefreshReadingCheckoutAsync)).RefreshReadingCheckoutAsync(checkoutPath, branch, cancellationToken);

        public Task<IAsyncDisposable> AcquireRepositoryLockAsync(string repositoryPath, CancellationToken cancellationToken) =>
            Recorded(nameof(AcquireRepositoryLockAsync)).AcquireRepositoryLockAsync(repositoryPath, cancellationToken);

        public Task<IAsyncDisposable> AcquireCheckoutLockAsync(string checkoutPath, CancellationToken cancellationToken) =>
            Recorded(nameof(AcquireCheckoutLockAsync)).AcquireCheckoutLockAsync(checkoutPath, cancellationToken);

        private IWorktreeManager Recorded(string method)
        {
            calls.Add(method);
            return inner;
        }
    }

    /// <summary>A published, assigned task waiting on <paramref name="dependencyId"/> and nothing else.</summary>
    internal static async Task<Guid> SeedBlockedDependentAsync(
        DocumentStore store, Guid ownerId, Guid dependencyId, CancellationToken cancellationToken)
    {
        Guid dependentId = DomainId.New();
        await using IDocumentSession session = store.LightweightSession();

        TaskAggregate dependent = new();
        Hall9k.Domain.Features.Tasks.Events.TaskAdded added = TaskDecider.Add(
            dependentId, DomainId.New(), "Wait for the merge", ["it runs after"], TaskType.Chore,
            null, null, null, Now, ownerId, blockedBy: [dependencyId]);
        dependent.Apply(added);

        TaskDependency blocker = new(
            dependencyId, "Close me out", TaskState.Done, IsClosedOut: false, CurrentRunState: null,
            PullRequestUrl: null, TaskType.Chore, []);
        Hall9k.Domain.Features.Tasks.Events.TaskPublished published =
            TaskDecider.Publish(dependent, new TaskDependencyGraph([blocker]), Now, ownerId);
        dependent.Apply(published);

        Hall9k.Domain.Features.Tasks.Events.TaskAssigned assigned =
            TaskDecider.Assign(dependent, ownerId, [blocker], Now, ownerId);

        session.Events.StartStream<TaskAggregate>(dependentId, added, published, assigned);
        await session.SaveChangesAsync(cancellationToken);
        return dependentId;
    }

    /// <summary>
    /// The orphan sweep (Decisions Log #72): a Delivered row whose run left the watch set by
    /// failing rather than merging — the pre-monitor-era shape (a crash, a stream from before
    /// the closeout monitor existed) that leaves a pull request nobody will ever watch again
    /// unless something looks a second time.
    /// </summary>
    [Fact]
    public async Task An_orphaned_failed_runs_actually_merged_pull_request_reaches_true_closeout()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, string originPath, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) =
            await SeedOrphanedFailedRunAsync(store, node, worktrees, repoPath, cts.Token);
        Guid dependentId = await SeedBlockedDependentAsync(store, node.OwnerId, taskId, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddDays(-3) },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        CloseoutSweepResult sweep = await engine.PollOnceAsync(cts.Token);
        sweep.Should().Be(new CloseoutSweepResult(RunsInspected: 1, MergesObserved: 1),
            "the orphan pass's own read counts toward the same tally a watched merge does");
        inspector.StateInspections.Should().Be(1, "one state-only API read for the one unwatched row");
        inspector.Inspections.Should().Be(0,
            "the orphan sweep never spends the reviews-and-checks read; it only asks for merge/close state");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Completed,
            "a merge GitHub reports closes the run out exactly as a watched merge does");
        run.PullRequestMergedAt.Should().Be(Now.AddDays(-3), "GitHub's own merge timestamp is recorded honestly");

        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done);

        TaskListItem dependent = (await query.LoadAsync<TaskListItem>(dependentId, cts.Token))!;
        dependent.State.Should().Be(TaskState.Queued, "true closeout unblocks dependents exactly as a watched merge does");

        Directory.Exists(worktree.Path).Should().BeFalse("closeout completion removes the retained worktree");
        TryGit(repoPath, $"rev-parse --verify refs/heads/{worktree.Branch}")
            .ExitCode.Should().NotBe(0, "the local branch is deleted, exactly as a watched merge's is");
        TryGit(originPath, $"rev-parse --verify refs/heads/{worktree.Branch}")
            .ExitCode.Should().NotBe(0, "the remote branch is deleted");
    }

    /// <summary>
    /// A killed run reaches the identical Delivered row a failed one does — TaskStatusComposer
    /// renders a Done task's current run as Delivered for either (Copilot review, PR 33): the
    /// candidate query must admit RunState.Killed alongside RunState.Failed, or a Done task
    /// whose run was killed rather than failed sits unwatched forever, contrary to the
    /// acceptance criterion this sweep exists to satisfy.
    /// </summary>
    [Fact]
    public async Task An_orphaned_killed_runs_actually_merged_pull_request_reaches_true_closeout()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, _) =
            await SeedOrphanedFailedRunAsync(store, node, worktrees, repoPath, cts.Token, killed: true);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddDays(-3) },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        CloseoutSweepResult sweep = await engine.PollOnceAsync(cts.Token);
        sweep.Should().Be(new CloseoutSweepResult(RunsInspected: 1, MergesObserved: 1),
            "a killed run is exactly as much an orphan candidate as a failed one");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Completed,
            "a merge GitHub reports closes out a killed run exactly as it does a failed one");

        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done);
    }

    /// <summary>
    /// The other half of the never-guess rule (AGENTS.md): recording GitHub's own merge
    /// timestamp honestly is not the same as dating the platform's own completion record to
    /// it. A normally-watched merge is observed minutes after it happens, so the two times
    /// are indistinguishable; the orphan sweep can observe a merge that happened days ago, and
    /// that is exactly the case where reusing the historical timestamp would silently backdate
    /// a record of what this sweep just did.
    /// </summary>
    [Fact]
    public async Task The_orphan_sweeps_completion_is_dated_when_observed_not_backdated_to_the_merge()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (_, Guid runId, _) = await SeedOrphanedFailedRunAsync(store, node, worktrees, repoPath, cts.Token);

        DateTimeOffset historicalMerge = DateTimeOffset.UtcNow.AddDays(-5);
        DateTimeOffset beforeSweep = DateTimeOffset.UtcNow.AddSeconds(-1);
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = historicalMerge },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.PullRequestMergedAt.Should().Be(historicalMerge, "GitHub's own merge fact is recorded honestly, however old");
        run.FinishedAt.Should().BeAfter(beforeSweep,
            "RunCompleted is dated when this sweep observed the merge, never backdated to when GitHub says it merged");
    }

    /// <summary>
    /// A pull request GitHub still reports open is left exactly as the row already renders
    /// it: the run's own recorded failure reason, and the "nothing is watching this pull
    /// request any more" attention line it already produces. The orphan sweep exists to
    /// complete an incomplete record, not to invent one — there is no run left to dispatch a
    /// follow-up onto, and a still-open answer settles nothing yet.
    /// </summary>
    [Fact]
    public async Task An_orphaned_failed_runs_still_open_pull_request_is_left_exactly_as_it_was()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (_, Guid runId, _) = await SeedOrphanedFailedRunAsync(
            store, node, worktrees, repoPath, cts.Token, failureReason: "the daemon crashed mid-review");

        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        CloseoutSweepResult sweep = await engine.PollOnceAsync(cts.Token);
        sweep.Should().Be(new CloseoutSweepResult(RunsInspected: 1, MergesObserved: 0),
            "the read happened, but a still-open answer records nothing");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Failed, "nothing is invented for an answer that settles nothing");
        run.FailureReason.Should().Be("the daemon crashed mid-review",
            "the run's own recorded reason stands untouched — the row's existing needs-you rendering is correct already");
        run.PullRequestMergedAt.Should().BeNull();

        // This run stays Failed with an open PR by design — exactly what makes the assertion
        // above meaningful — so it would otherwise keep matching every later test's orphan
        // query on this shared node/database (see RetireWatchAsync's own note).
        await RetireWatchAsync(store, runId, cts.Token);
    }

    /// <summary>
    /// A pull request GitHub reports closed without a merge is recorded exactly as the
    /// watched path records it (adversarial pre-PR review, cycle 2): FailureReason becomes
    /// <see cref="RunDetails.PullRequestClosedWithoutMerge"/>, which is the fact
    /// <c>AttentionComposer.UnwatchedRemedy</c> reads to stop sending the human to
    /// <c>h9k pr resolve</c> for a pull request nobody can merge, and it is also the fact the
    /// orphan query's own exclusion filter watches for, so the row leaves the candidate set on
    /// its own — no manual retirement needed.
    /// </summary>
    [Fact]
    public async Task An_orphaned_failed_runs_pull_request_closed_without_merge_is_recorded()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (_, Guid runId, _) = await SeedOrphanedFailedRunAsync(
            store, node, worktrees, repoPath, cts.Token, failureReason: "the daemon crashed mid-review");

        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { IsClosed = true, ClosedAt = Now } };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        CloseoutSweepResult sweep = await engine.PollOnceAsync(cts.Token);
        sweep.Should().Be(new CloseoutSweepResult(RunsInspected: 1, MergesObserved: 0),
            "a close is recorded, but it is not a merge");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Failed);
        run.FailureReason.Should().Be(RunDetails.PullRequestClosedWithoutMerge,
            "the close overwrites the run's original failure reason with the fact that now decides its remedy");
        run.PullRequestMergedAt.Should().BeNull();

        CloseoutSweepResult secondSweep = await engine.PollOnceAsync(cts.Token);
        secondSweep.Should().Be(new CloseoutSweepResult(RunsInspected: 0, MergesObserved: 0),
            "a run recorded closed without merge leaves the orphan query's candidate set on its own");
        inspector.StateInspections.Should().Be(1,
            "the second sweep never re-reads a pull request whose fate is already recorded");
    }

    /// <summary>
    /// A Failed run the closeout monitor itself already watched close (the ordinary, watched
    /// path) has nothing left for the orphan sweep to learn — FailureReason already names it —
    /// so it is never re-inspected. Bounding the sweep to rows that could actually still be
    /// open or unknown is what keeps "one API read per unwatched row" honest.
    /// </summary>
    [Fact]
    public async Task A_run_already_recorded_closed_without_merge_is_never_reinspected()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        await SeedOrphanedFailedRunAsync(
            store, node, worktrees, repoPath, cts.Token, recordAsClosedWithoutMerge: true);

        FakeInspector inspector = new();
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        CloseoutSweepResult sweep = await engine.PollOnceAsync(cts.Token);
        sweep.Should().Be(new CloseoutSweepResult(RunsInspected: 0, MergesObserved: 0));
        inspector.StateInspections.Should().Be(0, "the run already recorded why it will never merge; asking again spends a read to relearn it");
    }

    /// <summary>
    /// A superseded orphan retires the same way the watched path already does (adversarial
    /// pre-PR review, cycle 1): once <c>h9k pr resolve</c> hands the pull request to a
    /// successor run, the old Failed run's own predicates (Failed, PullRequestNumber set,
    /// not recorded closed) never stop matching the orphan query on their own — nothing
    /// about the run itself changes when a follow-up takes over. Left unretired it would pay
    /// a stream fetch and a full aggregate replay every sweep forever. Appending
    /// <see cref="RunSuperseded"/> the moment the mismatch is seen, exactly as
    /// <c>InspectAndActAsync</c> already does for the watched runs it retires, is what keeps
    /// the orphan set — like the watched one — bounded.
    /// </summary>
    [Fact]
    public async Task An_orphan_superseded_by_a_follow_up_run_retires_instead_of_being_reinspected_forever()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, _) = await SeedOrphanedFailedRunAsync(store, node, worktrees, repoPath, cts.Token);

        // Model "h9k pr resolve" followed by the daemon claiming the follow-up: the task
        // stream moves CurrentRunId off the orphaned run without ever touching the orphaned
        // run's own stream — the exact gap the adversarial finding describes.
        await using (IDocumentSession session = store.LightweightSession())
        {
            TaskAggregate task = (await session.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
            TaskDetails details = (await session.LoadAsync<TaskDetails>(taskId, cts.Token))!;
            Hall9k.Domain.Features.Tasks.Events.TaskReopened reopened = TaskDecider.Reopen(
                task, runId, details.FollowUpBranch ?? "task/x", "Unresolved review comments.",
                FollowUpKind.ReviewFeedback, automatic: false, Now, node.OwnerId);
            task.Apply(reopened);
            session.Events.Append(taskId, reopened);

            Guid followUpRunId = DomainId.New();
            Hall9k.Domain.Features.Tasks.Events.TaskClaimed claimed =
                TaskDecider.Claim(task, node.NodeId, node.OwnerId, followUpRunId, Now);
            session.Events.Append(taskId, claimed);
            await session.SaveChangesAsync(cts.Token);
        }

        FakeInspector inspector = new();
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        CloseoutSweepResult firstSweep = await engine.PollOnceAsync(cts.Token);
        firstSweep.Should().Be(new CloseoutSweepResult(RunsInspected: 0, MergesObserved: 0, Skipped: 1),
            "a superseded orphan is skipped, not inspected — its pull request belongs to a successor now");
        inspector.StateInspections.Should().Be(0, "the successor owns this pull request; the old run's own state has nothing left to learn");

        await using IQuerySession query = store.QuerySession();
        RunDetails retired = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        retired.State.Should().Be(RunState.Superseded,
            "the orphan sweep retires a run whose task moved on, exactly as the watched path already does");

        // The retirement is what keeps the candidate set bounded: a second sweep does not
        // even find this row any more, because it no longer matches state = Failed.
        CloseoutSweepResult secondSweep = await engine.PollOnceAsync(cts.Token);
        secondSweep.Should().Be(new CloseoutSweepResult(RunsInspected: 0, MergesObserved: 0));
        inspector.StateInspections.Should().Be(0, "a superseded run has left the orphan query's candidate set entirely");
    }

    /// <summary>
    /// A task Done with a pull request whose run crashed before the closeout monitor ever
    /// watched it — the shape the orphan sweep exists for (Decisions Log #72):
    /// <see cref="PullRequestOpened"/> landed and the run then failed directly, the same way a
    /// pre-monitor-era stream or a daemon crash leaves one, rather than being retired by a
    /// follow-up or observed merged.
    /// </summary>
    private static async Task<(Guid TaskId, Guid RunId, Worktree Worktree)> SeedOrphanedFailedRunAsync(
        DocumentStore store,
        NodeContext node,
        GitWorktreeManager worktrees,
        string repoPath,
        CancellationToken cancellationToken,
        string failureReason = "the daemon crashed mid-review",
        bool recordAsClosedWithoutMerge = false,
        bool killed = false)
    {
        Guid taskId = DomainId.New();
        Guid ownerId = node.OwnerId;
        Guid projectId = DomainId.New();

        Worktree worktree = await worktrees.CreateAsync(
            new WorktreeRequest(repoPath, "main", taskId, DomainId.New(), "Close me out", BranchNameTemplate.Default, ExternalReference: null), cancellationToken);
        File.WriteAllText(Path.Combine(worktree.Path, "WORK.md"), "agent output\n");
        Git(worktree.Path, "add -A");
        Git(worktree.Path, "-c user.name=Test -c user.email=t@t commit -qm work");
        Git(worktree.Path, $"push -q origin {worktree.Branch}");

        await using IDocumentSession session = store.LightweightSession();

        (TaskAggregate task, object[] lifecycle) = TaskSeed.Start(
            TaskDecider.Add(
                taskId, projectId, "Close me out", ["merged"], TaskType.Chore, null, null,
                null, Now, ownerId),
            ownerId, Now);
        List<object> taskEvents = [.. lifecycle];
        Hall9k.Domain.Features.Tasks.Events.TaskClaimed claimed =
            TaskDecider.Claim(task, node.NodeId, ownerId, DomainId.New(), Now);
        task.Apply(claimed);
        taskEvents.Add(claimed);
        Hall9k.Domain.Features.Tasks.Events.TaskCompleted completed =
            TaskDecider.Complete(task, task.CurrentRunId!.Value, PullRequestUrl, Now);
        task.Apply(completed);
        taskEvents.Add(completed);

        Guid runId = task.CurrentRunId!.Value;
        session.Events.StartStream<TaskAggregate>(taskId, [.. taskEvents]);

        session.Events.StartStream<RunAggregate>(runId,
            new RunDispatched(runId, taskId, node.NodeId, ownerId, task.LeaseGeneration, DomainId.New(),
                worktree.Path, worktree.Branch, ExecutorMode.Subscription, Now),
            new AgentSessionCompleted(runId, Now),
            new VerificationPassed(runId, Now),
            new PullRequestOpened(runId, PullRequestUrl, 7, Now));

        if (recordAsClosedWithoutMerge)
        {
            session.Events.Append(runId, new PullRequestClosed(runId, Now, Now));
        }
        else if (killed)
        {
            session.Events.Append(runId, new RunKilled(runId, KillReason.HumanRequested, node.OwnerId, Now));
        }
        else
        {
            session.Events.Append(runId, new RunFailed(runId, failureReason, Now));
        }

        var registered = Hall9k.Domain.Features.Project.Handlers.ProjectDecider.Register(
            projectId, ownerId, DomainId.New(), $"closeout-{taskId:N}", repoPath, null, "main", Now);
        session.Events.StartStream<Hall9k.Domain.Features.Project.ProjectAggregate>(registered.Id, registered);

        await session.SaveChangesAsync(cancellationToken);
        return (taskId, runId, worktree);
    }

    /// <summary>
    /// The run-side counterpart to h9k task resolve --pr (backlog: a pull request recorded by
    /// h9k task resolve --pr is observed to merge like every other pull request the platform
    /// knows about): a task a human resolved from Failed onto a pull request, with the run never
    /// having recorded one through the ordinary PullRequestOpened path, now lands in the orphan
    /// sweep's candidate set — PullRequestRecordedOnFailedRun is what puts it there without ever
    /// moving the run out of Failed (the LOAD-BEARING TRAP: PullRequestOpened/Updated would move
    /// it to AwaitingReview and misroute it into the watched sweep instead).
    /// </summary>
    [Fact]
    public async Task A_pull_request_recorded_by_task_resolve_pr_reaches_true_closeout_when_it_merges()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) =
            await SeedResolvedFailedRunWithPullRequestAsync(store, node, worktrees, repoPath, cts.Token);
        Guid dependentId = await SeedBlockedDependentAsync(store, node.OwnerId, taskId, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddDays(-1) },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        CloseoutSweepResult sweep = await engine.PollOnceAsync(cts.Token);
        sweep.Should().Be(new CloseoutSweepResult(RunsInspected: 1, MergesObserved: 1),
            "h9k task resolve --pr's recorded pull request is an orphan candidate exactly like any other");
        inspector.StateInspections.Should().Be(1);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Completed,
            "the observed merge completes the run exactly as any other closeout does");

        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done);

        TaskListItem dependent = (await query.LoadAsync<TaskListItem>(dependentId, cts.Token))!;
        dependent.State.Should().Be(TaskState.Queued,
            "true closeout unblocks dependents exactly as any other observed merge does");

        Directory.Exists(worktree.Path).Should().BeFalse("closeout completion removes the retained worktree");
    }

    /// <summary>
    /// The negative half of the acceptance criteria: a resolve with no --pr appends nothing to
    /// the run stream (<c>TaskResolveCommand.BuildFailedRunPullRequestEvent</c> returns null), so
    /// <see cref="RunDetails.PullRequestNumber"/> stays null and the orphan query's own filter —
    /// <c>r.PullRequestNumber != null</c> — never matches this row at all.
    /// </summary>
    [Fact]
    public async Task A_resolve_without_a_pull_request_never_enters_the_orphan_sweep()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, _) = await SeedResolvedFailedRunWithPullRequestAsync(
            store, node, worktrees, repoPath, cts.Token, pullRequestUrl: null);

        FakeInspector inspector = new();
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        CloseoutSweepResult sweep = await engine.PollOnceAsync(cts.Token);
        sweep.Should().Be(new CloseoutSweepResult(RunsInspected: 0, MergesObserved: 0),
            "no pull request was ever recorded on the run stream, so the orphan query's own filter excludes this row");
        inspector.StateInspections.Should().Be(0, "there is nothing here for the sweep to read");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.PullRequestNumber.Should().BeNull("a resolve with no --pr never touches the run stream");

        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done, "the resolution itself still lands regardless of --pr");
    }

    /// <summary>
    /// The intact-record shape the proactive sweep used to miss entirely, mirroring task
    /// 1735bffc's own final state: this run genuinely dispatched and failed — a real,
    /// intact RunDetails row, not a missing one — but the pull request that eventually merged
    /// was never recorded onto ITS OWN stream, only onto the task's. The orphan query
    /// (Failed/Killed AND PullRequestNumber != null) never matches it, and
    /// TasksWithMissingRunRecordsAsync's original "no record at all" reading did not either — it
    /// took NeedsMissingRunSweep widening that candidate set to a run that IS terminal AND
    /// carries no pull-request number of its own before this shape could ever be closed out
    /// without a human hand-completing it.
    /// </summary>
    [Fact]
    public async Task A_tasks_intact_but_terminal_run_with_no_pull_request_of_its_own_still_reaches_true_closeout()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, _) = await SeedResolvedFailedRunWithPullRequestAsync(
            store, node, worktrees, repoPath, cts.Token, recordOnRun: false);
        Guid dependentId = await SeedBlockedDependentAsync(store, node.OwnerId, taskId, cts.Token);

        await using (IQuerySession before = store.QuerySession())
        {
            RunDetails beforeRun = (await before.LoadAsync<RunDetails>(runId, cts.Token))!;
            beforeRun.State.Should().Be(RunState.Failed,
                "the run genuinely dispatched and failed — the record is intact, not missing");
            beforeRun.PullRequestNumber.Should().BeNull(
                "this generation never recorded the pull request onto its own run stream");
        }

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddDays(-2) },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        CloseoutSweepResult sweep = await engine.PollOnceAsync(cts.Token);
        sweep.MergesObserved.Should().Be(1,
            "an intact but terminal run with no pull-request number of its own is still this sweep's to complete");
        inspector.StateInspections.Should().Be(1);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Completed,
            "the existing, intact run record is carried straight to true closeout — never reconstructed");
        run.PullRequestMergedAt.Should().Be(Now.AddDays(-2));
        run.WorktreePath.Should().NotBeEmpty("unlike the missing-record shape, this run genuinely dispatched");

        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done);

        TaskListItem dependent = (await query.LoadAsync<TaskListItem>(dependentId, cts.Token))!;
        dependent.State.Should().Be(TaskState.Queued, "true closeout unblocks dependents exactly as any other merge does");
    }

    /// <summary>
    /// The closed-without-merge twin of the test above (independent pre-PR review, cycle 1,
    /// adversarial): an intact-but-terminal run's own pull request is closed rather than merged.
    /// Unlike the wholly-missing-run shape below, this run's own stream already exists, so the
    /// close is recorded onto it — the same way <c>InspectOrphanAsync</c>'s own
    /// <c>RecordClosedAsync</c> call records an orphan's close — rather than leaving this row a
    /// candidate that pays a full task-stream replay and a live pull-request read every sweep
    /// forever.
    /// </summary>
    [Fact]
    public async Task A_tasks_intact_but_terminal_runs_pull_request_closed_without_merge_is_recorded()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (_, Guid runId, _) = await SeedResolvedFailedRunWithPullRequestAsync(
            store, node, worktrees, repoPath, cts.Token, recordOnRun: false);

        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { IsClosed = true, ClosedAt = Now } };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        CloseoutSweepResult sweep = await engine.PollOnceAsync(cts.Token);
        sweep.Should().Be(new CloseoutSweepResult(RunsInspected: 1, MergesObserved: 0),
            "a close is recorded onto the run's own stream, but it is not a merge");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Failed);
        run.FailureReason.Should().Be(RunDetails.PullRequestClosedWithoutMerge,
            "the close overwrites the run's original failure reason with the fact that now decides its remedy");
        run.PullRequestMergedAt.Should().BeNull();

        CloseoutSweepResult secondSweep = await engine.PollOnceAsync(cts.Token);
        secondSweep.Should().Be(new CloseoutSweepResult(RunsInspected: 0, MergesObserved: 0),
            "a run recorded closed without merge leaves the missing-run candidate query on its own");
        inspector.StateInspections.Should().Be(1,
            "the second sweep never re-reads a pull request whose fate is already recorded");
    }

    /// <summary>
    /// Two sweeps racing the same intact-but-terminal run through the missing-run path
    /// (independent pre-PR review, cycle 1, both lenses): the whole second sweep lands inside
    /// the first one's own pull-request read and commits the merge first — exactly the same
    /// overlap shape <see cref="Overlapping_sweeps_issue_one_countersign_between_them"/> already
    /// exercises for the review-rerequest path. By the time the first sweep's own
    /// <c>ReconstructAndCompleteAsync</c> reloads this run it is already <see
    /// cref="RunState.Completed"/>, so that call must report it never committed anything —
    /// otherwise the first sweep's own <c>InspectMissingRunAsync</c> reports
    /// <c>MergeObserved</c> for a merge only the second sweep actually observed, double-counting
    /// it in <see cref="CloseoutSweepResult.MergesObserved"/> and the daemon's own sweep log.
    /// </summary>
    [Fact]
    public async Task A_missing_run_race_the_loser_does_not_double_count_the_merge()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (_, Guid runId, _) = await SeedResolvedFailedRunWithPullRequestAsync(
            store, node, worktrees, repoPath, cts.Token, recordOnRun: false);

        PullRequestSnapshot merged = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddDays(-2) };
        FakeInspector second = new() { Snapshot = merged };
        CloseoutEngine secondSweep = NewEngine(store, node, second, worktrees);
        FakeInspector first = new()
        {
            Snapshot = merged,
            // The whole second sweep lands inside the first one's own state-only read and
            // commits first, exactly like Overlapping_sweeps_issue_one_countersign_between_them.
            OnInspect = () => secondSweep.PollOnceAsync(cts.Token),
        };

        CloseoutSweepResult sweep = await NewEngine(store, node, first, worktrees).PollOnceAsync(cts.Token);

        sweep.MergesObserved.Should().Be(0,
            "the second sweep already committed this merge; the first sweep's own attempt lost the race "
            + "and must not claim a merge it did not itself observe");

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(
            RunState.Completed, "the second sweep's own commit is the one that actually landed");
    }

    /// <summary>
    /// Mirrors what <c>h9k task resolve --pr</c> itself appends (TaskFailed then TaskResolved on
    /// the task stream, RunFailed then, when a pull request was named, PullRequestRecordedOnFailedRun
    /// on the run stream) — the run never passes through PullRequestOpened at all, the same shape
    /// a gate failure or a crash before any pull request existed leaves behind.
    /// <paramref name="recordOnRun"/> is <c>true</c> for that ordinary shape; <c>false</c> mirrors
    /// task 1735bffc's own real history instead — a resolve that named a pull request that never
    /// made it onto this run's own stream (the still-unguarded write site the run-record
    /// reconstruction work found but left for a later task), leaving the run's own
    /// <see cref="RunDetails.PullRequestNumber"/> null despite the task carrying the real,
    /// eventually-merged URL.
    /// </summary>
    private static async Task<(Guid TaskId, Guid RunId, Worktree Worktree)> SeedResolvedFailedRunWithPullRequestAsync(
        DocumentStore store,
        NodeContext node,
        GitWorktreeManager worktrees,
        string repoPath,
        CancellationToken cancellationToken,
        string? pullRequestUrl = PullRequestUrl,
        bool recordOnRun = true)
    {
        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();
        Guid ownerId = node.OwnerId;
        Guid projectId = DomainId.New();

        Worktree worktree = await worktrees.CreateAsync(
            new WorktreeRequest(repoPath, "main", taskId, DomainId.New(), "Close me out", BranchNameTemplate.Default, ExternalReference: null), cancellationToken);
        File.WriteAllText(Path.Combine(worktree.Path, "WORK.md"), "agent output\n");
        Git(worktree.Path, "add -A");
        Git(worktree.Path, "-c user.name=Test -c user.email=t@t commit -qm work");
        Git(worktree.Path, $"push -q origin {worktree.Branch}");

        await using IDocumentSession session = store.LightweightSession();

        (TaskAggregate task, object[] lifecycle) = TaskSeed.Start(
            TaskDecider.Add(
                taskId, projectId, "Close me out", ["merged"], TaskType.Chore, null, null,
                null, Now, ownerId),
            ownerId, Now);
        List<object> taskEvents = [.. lifecycle];

        Hall9k.Domain.Features.Tasks.Events.TaskClaimed claimed =
            TaskDecider.Claim(task, node.NodeId, ownerId, runId, Now);
        task.Apply(claimed);
        taskEvents.Add(claimed);

        Hall9k.Domain.Features.Tasks.Events.TaskFailed taskFailed =
            TaskDecider.Fail(task, runId, "the gates never went green", Now);
        task.Apply(taskFailed);
        taskEvents.Add(taskFailed);

        Hall9k.Domain.Features.Tasks.Events.TaskResolved resolved = TaskDecider.Resolve(
            task, "the work merged; only the gate failed", pullRequestUrl, Now, ownerId);
        task.Apply(resolved);
        taskEvents.Add(resolved);

        session.Events.StartStream<TaskAggregate>(taskId, [.. taskEvents]);

        List<object> runEvents =
        [
            new RunDispatched(runId, taskId, node.NodeId, ownerId, task.LeaseGeneration, DomainId.New(),
                worktree.Path, worktree.Branch, ExecutorMode.Subscription, Now),
            new AgentSessionCompleted(runId, Now),
            new VerificationFailed(runId, ["test"], Now),
            new RunFailed(runId, "the gates never went green", Now),
        ];
        if (pullRequestUrl is not null && recordOnRun)
        {
            runEvents.Add(new PullRequestRecordedOnFailedRun(runId, pullRequestUrl, 7, Now));
        }

        session.Events.StartStream<RunAggregate>(runId, [.. runEvents]);

        var registered = Hall9k.Domain.Features.Project.Handlers.ProjectDecider.Register(
            projectId, ownerId, DomainId.New(), $"closeout-{taskId:N}", repoPath, null, "main", Now);
        session.Events.StartStream<Hall9k.Domain.Features.Project.ProjectAggregate>(registered.Id, registered);

        await session.SaveChangesAsync(cancellationToken);
        return (taskId, runId, worktree);
    }

    /// <summary>
    /// The other orphan shape (origin: 2026-08-28 needs-you cleanup, task 98ac05ef): a task
    /// completed Claimed -> Done naming a run id that never had its own stream started at all,
    /// because RunLauncher's declined-dispatch path discovered the pull request was already
    /// merged before ever spawning. No RunAggregate stream means no RunDetails row, so
    /// <see cref="SeedOrphanedFailedRunAsync"/>'s RunDetails-driven orphan query has nothing to
    /// find here — this is read from the task side instead.
    /// </summary>
    [Fact]
    public async Task A_task_whose_completed_run_has_no_run_record_reconstructs_it_and_reaches_true_closeout()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId) = await SeedTaskWithMissingRunRecordAsync(store, node, repoPath, cts.Token);
        Guid dependentId = await SeedBlockedDependentAsync(store, node.OwnerId, taskId, cts.Token);

        await using (IQuerySession before = store.QuerySession())
        {
            (await before.Events.FetchStreamStateAsync(runId, cts.Token)).Should().BeNull(
                "the declined-dispatch shape never started this run's stream at all");
        }

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddDays(-2) },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        CloseoutSweepResult sweep = await engine.PollOnceAsync(cts.Token);
        sweep.MergesObserved.Should().Be(1, "the missing-run sweep completes the merge exactly like any other orphan");
        inspector.StateInspections.Should().Be(1, "the missing-run sweep spends the same cheap merge/close-only read");
        inspector.Inspections.Should().Be(0, "it never spends the reviews-and-checks read either");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Completed,
            "a minimal run record is reconstructed and carried straight to true closeout");
        run.PullRequestMergedAt.Should().Be(Now.AddDays(-2));
        run.WorktreePath.Should().BeEmpty("nothing was ever checked out for a run that never dispatched");
        run.Branch.Should().BeEmpty("nothing was ever branched for a run that never dispatched");

        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done);

        TaskListItem dependent = (await query.LoadAsync<TaskListItem>(dependentId, cts.Token))!;
        dependent.State.Should().Be(TaskState.Queued, "true closeout unblocks dependents exactly as any other merge does");
    }

    /// <summary>
    /// Archiving a project (task: a project can be archived, listed as archived, reactivated, and
    /// renamed) stops this sweep from touching it, the same skip the render and auto-pr-review
    /// sweeps already had — before this fix, this exact shape (a Done task with a missing run
    /// record) kept reaching a live <c>gh</c> merge inspection, and could reach a real merge, for
    /// a project the operator had just said this install no longer maintains (independent pre-PR
    /// review, cycle 1, adversarial lens).
    /// </summary>
    [Fact]
    public async Task A_missing_run_under_an_archived_project_is_never_inspected()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId) = await SeedTaskWithMissingRunRecordAsync(
            store, node, repoPath, cts.Token, archiveProject: true);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddDays(-2) },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        CloseoutSweepResult sweep = await engine.PollOnceAsync(cts.Token);
        sweep.MergesObserved.Should().Be(0, "an archived project's own task is never merged, however mergeable gh reports it");
        sweep.Skipped.Should().Be(1);
        inspector.StateInspections.Should().Be(0, "the archived check is hit before gh is ever called");

        await using IQuerySession query = store.QuerySession();
        (await query.Events.FetchStreamStateAsync(runId, cts.Token)).Should().BeNull(
            "nothing is reconstructed for a project this install no longer maintains");
        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done);

        await RetireMissingRunTaskAsync(store, taskId, node.OwnerId, cts.Token);
    }

    /// <summary>
    /// The still-open twin of
    /// <see cref="A_task_whose_completed_run_has_no_run_record_reconstructs_it_and_reaches_true_closeout"/>:
    /// nothing here to close out yet, and — unlike the RunDetails-driven orphan path — nothing
    /// here to record a close-without-merge against either, since there is still no run stream to
    /// append one onto. The row stays exactly as unwatched as it was.
    /// </summary>
    [Fact]
    public async Task A_task_whose_completed_run_has_no_run_record_and_an_open_pull_request_is_left_alone()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId) = await SeedTaskWithMissingRunRecordAsync(store, node, repoPath, cts.Token);

        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        CloseoutSweepResult sweep = await engine.PollOnceAsync(cts.Token);
        sweep.MergesObserved.Should().Be(0, "the read happened, but a still-open answer records nothing");
        inspector.StateInspections.Should().Be(1);

        await using IQuerySession query = store.QuerySession();
        (await query.Events.FetchStreamStateAsync(runId, cts.Token)).Should().BeNull(
            "nothing is invented for an answer that settles nothing — the run stream stays unstarted");
        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done, "still Done, still carrying the pull request, still unwatched");

        // This task stays Done with an unrecorded run by design — exactly what makes the
        // assertion above meaningful — so it would otherwise keep matching every later test's
        // missing-run-record query on this shared node/database (see RetireWatchAsync's own note).
        await RetireMissingRunTaskAsync(store, taskId, node.OwnerId, cts.Token);
    }

    /// <summary>
    /// The regression this class was missing (independent pre-PR review, cycle 6, conformance
    /// lens): <see cref="TasksWithMissingRunRecordsAsync"/>'s <c>AssignedOwnerId == ownerId</c>
    /// fence, added alongside the identical one in <c>JiraWriteRetryEngine</c> (Decisions Log
    /// #34's own precedent, <see cref="DispatchEngine"/>'s queued-task query), had no test
    /// seeding a foreign-owner task and asserting it stays untouched — every other test in this
    /// class seeds only under this node's own owner, so a reintroduced or inverted fence would
    /// pass every one of them. A teammate's own completed-but-unrecorded run replicates onto this
    /// node's database exactly like this shape (a Done task, its own pull request, a
    /// <c>CurrentRunId</c> with no matching <c>RunDetails</c> row) — without the fence, this
    /// sweep would reconstruct and complete a run this node never produced or holds.
    /// </summary>
    [Fact]
    public async Task A_missing_runs_task_assigned_to_a_different_owner_is_never_inspected()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        Guid foreignOwnerId = DomainId.New();
        (Guid taskId, Guid runId) = await SeedTaskWithMissingRunRecordAsync(
            store, node, repoPath, cts.Token, foreignOwnerId: foreignOwnerId);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddDays(-2) },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        CloseoutSweepResult sweep = await engine.PollOnceAsync(cts.Token);
        sweep.MergesObserved.Should().Be(0, "a task assigned to a different owner is never this node's own to close out");
        inspector.StateInspections.Should().Be(0, "the ownership mismatch excludes it from the candidate set before gh is ever called");

        await using IQuerySession query = store.QuerySession();
        (await query.Events.FetchStreamStateAsync(runId, cts.Token)).Should().BeNull(
            "nothing is reconstructed for a run this node never produced or holds");
        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done);
        task.AssignedOwnerId.Should().Be(foreignOwnerId);

        await RetireMissingRunTaskAsync(store, taskId, node.OwnerId, cts.Token);
    }

    /// <summary>See the two tests above: RunLauncher's declined-dispatch shape, seeded directly on the task stream.</summary>
    private static async Task<(Guid TaskId, Guid RunId)> SeedTaskWithMissingRunRecordAsync(
        DocumentStore store, NodeContext node, string repoPath, CancellationToken cancellationToken,
        TaskType? taskType = null, string? pullRequestUrl = null, Uri? projectRepositoryUrl = null,
        bool archiveProject = false, Guid? foreignOwnerId = null)
    {
        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();
        Guid ownerId = foreignOwnerId ?? node.OwnerId;
        Guid projectId = DomainId.New();

        await using IDocumentSession session = store.LightweightSession();

        (TaskAggregate task, object[] lifecycle) = TaskSeed.Start(
            TaskDecider.Add(
                taskId, projectId, "Close me out", ["merged"], taskType ?? TaskType.Chore, null, null,
                null, Now, ownerId),
            ownerId, Now);
        List<object> taskEvents = [.. lifecycle];
        Hall9k.Domain.Features.Tasks.Events.TaskClaimed claimed =
            TaskDecider.Claim(task, node.NodeId, ownerId, runId, Now);
        task.Apply(claimed);
        taskEvents.Add(claimed);
        Hall9k.Domain.Features.Tasks.Events.TaskCompleted completed =
            TaskDecider.Complete(task, runId, pullRequestUrl ?? PullRequestUrl, Now);
        task.Apply(completed);
        taskEvents.Add(completed);

        session.Events.StartStream<TaskAggregate>(taskId, [.. taskEvents]);

        var registered = Hall9k.Domain.Features.Project.Handlers.ProjectDecider.Register(
            projectId, ownerId, DomainId.New(), $"closeout-missing-run-{taskId:N}", repoPath,
            projectRepositoryUrl, "main", Now);
        session.Events.StartStream<Hall9k.Domain.Features.Project.ProjectAggregate>(registered.Id, registered);

        await session.SaveChangesAsync(cancellationToken);

        if (archiveProject)
        {
            await using IDocumentSession archiveSession = store.LightweightSession();
            Hall9k.Domain.Features.Project.ProjectAggregate project =
                (await archiveSession.Events.AggregateStreamAsync<Hall9k.Domain.Features.Project.ProjectAggregate>(
                    projectId, token: cancellationToken))!;
            archiveSession.Events.Append(
                projectId, Hall9k.Domain.Features.Project.Handlers.ProjectDecider.Archive(project, null, Now, ownerId));
            await archiveSession.SaveChangesAsync(cancellationToken);
        }

        return (taskId, runId);
    }

    /// <summary>
    /// The defect this guards against (routed pre-PR review finding, adversarial cycle 1,
    /// medium): with no run stream to protect it, a foreign pull-request URL recorded on the
    /// task stream by <c>h9k task resolve --pr</c> used to reach a live <c>gh pr view</c> call
    /// here anyway, so that foreign pull request's own merge could complete this task's
    /// closeout. The sweep now applies the same repository-match guard
    /// <c>TaskResolveCommand</c> already enforces before ever calling the inspector.
    /// </summary>
    [Fact]
    public async Task A_missing_runs_pull_request_naming_a_foreign_repository_is_never_inspected()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId) = await SeedTaskWithMissingRunRecordAsync(
            store, node, repoPath, cts.Token,
            pullRequestUrl: "https://github.com/other-org/other-repo/pull/24",
            projectRepositoryUrl: new Uri("https://github.com/x/y"));

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddDays(-2) },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        CloseoutSweepResult sweep = await engine.PollOnceAsync(cts.Token);
        sweep.MergesObserved.Should().Be(0, "a foreign repository's pull request must never become this task's merge signal");
        sweep.Skipped.Should().Be(1);
        inspector.StateInspections.Should().Be(0, "the repository mismatch is caught before gh is ever called");

        await using IQuerySession query = store.QuerySession();
        (await query.Events.FetchStreamStateAsync(runId, cts.Token)).Should().BeNull(
            "nothing is reconstructed off a pull request that was never this task's own");
        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done);

        await RetireMissingRunTaskAsync(store, taskId, node.OwnerId, cts.Token);
    }

    /// <summary>
    /// The other half of the same defect: a pr-review task's <c>PullRequestUrl</c> names the
    /// pull request it reviewed, never one of its own (<c>TaskResolveCommand</c>'s own
    /// pr-review guard), so this sweep must never watch it for a merge either.
    /// </summary>
    [Fact]
    public async Task A_pr_review_tasks_missing_run_pull_request_is_never_inspected()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId) = await SeedTaskWithMissingRunRecordAsync(
            store, node, repoPath, cts.Token, taskType: TaskType.PrReview);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddDays(-2) },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        CloseoutSweepResult sweep = await engine.PollOnceAsync(cts.Token);
        sweep.MergesObserved.Should().Be(0, "a pr-review task's PullRequestUrl names the pull request it reviewed, not its own");
        sweep.Skipped.Should().Be(1);
        inspector.StateInspections.Should().Be(0, "the pr-review type is caught before gh is ever called");

        await using IQuerySession query = store.QuerySession();
        (await query.Events.FetchStreamStateAsync(runId, cts.Token)).Should().BeNull();
        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done);

        // Unlike every other missing-run shape this class retires with RetireMissingRunTaskAsync,
        // a pr-review task's Done state genuinely has no domain lever back out — TaskDecider.Reopen
        // refuses the type outright (its PullRequestUrl names the pull request it reviewed, not one
        // to reopen), which is exactly the behavior under test here. With this sweep now skipping
        // it forever (the same "sits in the watch set returning Skipped forever" shape the sweep
        // already documents for a reopened-then-unassigned task), the only way to keep this shared
        // fixture's later tests honest is a direct document delete — never a lever a real deployment
        // has, purely test isolation.
        await using IDocumentSession cleanup = store.LightweightSession();
        cleanup.Delete<TaskListItem>(taskId);
        await cleanup.SaveChangesAsync(cts.Token);
    }

    [Fact]
    public async Task Failing_checks_dispatch_an_automatic_fix_follow_up_through_the_reopen_pipeline()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) =
            await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { FailingChecks = ["build (windows-latest)"] },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Superseded,
            "the reopen hands the PR to a successor, so the observed run retires in the same transaction");
        run.FailingChecks.Should().Equal("build (windows-latest)");

        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued, "the follow-up flows through the standard dispatch pipeline");
        task.FollowUpBranch.Should().Be(worktree.Branch);
        task.FollowUpKind.Should().Be(FollowUpKind.FailingChecks, "the launcher picks the fix-the-CI prompt from it");
        task.FollowUpReason.Should().Contain("build (windows-latest)");

        TaskAggregate aggregate = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        aggregate.CloseoutAttempts.Should().Be(1, "automatic reopens spend the bounded budget");

        Directory.Exists(worktree.Path).Should().BeTrue("the worktree is the follow-up workspace — never removed here");
    }

    /// <summary>
    /// The seed for the follow-up run's own opening Discovery cycle (task: a lap reviews only what
    /// it changed): a FailingChecks reopen carries the pull request head this sweep's own inspection
    /// just observed, so a later run's ReviewEngine can scope its opening cycle to it.
    /// </summary>
    [Fact]
    public async Task Failing_checks_reopen_carries_the_observed_pull_request_head_as_the_review_scope_seed()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, _, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { FailingChecks = ["build (windows-latest)"], HeadCommit = "cafe999" },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        TaskAggregate aggregate = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        aggregate.FollowUpPullRequestHeadSha.Should().Be(
            "cafe999", "the launcher carries this onto the follow-up run's own RunDispatched");
    }

    /// <summary>
    /// The Rebase follow-up is excluded from the opening-cycle review scope seed (Brian's
    /// 2026-09-04 triage ruling governs that path unchanged): a conflicting pull request's own
    /// reopen never records a pull request head for a later Discovery cycle to scope against.
    /// </summary>
    [Fact]
    public async Task A_rebase_reopen_never_carries_a_review_scope_seed()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, _, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);
        SeedGenuineConflictOnMain(repoPath);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsConflicting = true, HeadCommit = "deadbeef" },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        TaskAggregate aggregate = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        aggregate.FollowUpKind.Should().Be(FollowUpKind.Rebase);
        aggregate.FollowUpPullRequestHeadSha.Should().BeNull(
            "Rebase is excluded from the opening-cycle review scope seed — unchanged");
    }

    /// <summary>
    /// A task claimed with <c>h9k task start --acknowledge-unmet-dependencies</c> can reach
    /// Done while its blocker is still open; <c>TaskAggregate.Apply(TaskReopened)</c> lands such
    /// a task Blocked, not Queued, on the very same reopen this monitor is about to dispatch.
    /// Dispatching it anyway would supersede the only run watching the pull request while
    /// nothing ever claims the now-Blocked task to pick up a follow-up — this asserts the fix:
    /// the monitor parks instead, and the run stays watched (independent pre-PR review, cycle 1,
    /// conformance lens).
    /// </summary>
    [Fact]
    public async Task Failing_checks_on_a_task_with_an_unmet_dependency_park_instead_of_dispatching_a_follow_up()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, Worktree worktree, _) =
            await SeedAwaitingReviewWithUnmetDependencyAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { FailingChecks = ["build (windows-latest)"] },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked,
            "a reopen here would supersede the run without anything ever claiming the resulting Blocked task");

        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done, "the reopen never actually appended — the task never left Done");

        TaskAggregate aggregate = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        aggregate.CloseoutAttempts.Should().Be(0, "no automatic action actually dispatched, so nothing is spent");

        // The next sweep still finds this run in the watched set (CloseoutParked is included
        // there) and can still observe a merge — the whole point of parking instead of
        // superseding.
        FakeInspector mergedInspector = new() { Snapshot = FakeInspector.Quiet() with { IsMerged = true } };
        await NewEngine(store, node, mergedInspector, worktrees).PollOnceAsync(cts.Token);
        RunDetails runAfterMerge = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        runAfterMerge.State.Should().Be(RunState.Completed, "a parked run is still watched for the merge");
    }

    /// <summary>
    /// h9k pr resolve's own reopen (unlike the automatic path above) does not park behind an
    /// unmet dependency — it reopens anyway, landing the task Blocked while keeping CurrentRunId
    /// pointing at the run it just reopened (Apply(TaskReopened), Decisions Log #125). Before this
    /// fix, a merge observed while Blocked completed the run but never touched the task, so a
    /// dependency clearing later would flip Blocked straight back to Queued
    /// (Apply(TaskDependencyCompleted)) and a fresh dispatch would run this whole closeout a
    /// second time for a brand-new run id (independent pre-PR review, cycle 3, adversarial lens,
    /// on h9k task start).
    /// </summary>
    [Fact]
    public async Task A_merge_observed_while_blocked_finalizes_the_task_and_a_later_dependency_clearing_never_reruns_closeout()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, Worktree worktree, Guid blockerId) =
            await SeedAwaitingReviewWithUnmetDependencyAsync(store, node, worktrees, repoPath, cts.Token);

        await using (IDocumentSession reopenSession = store.LightweightSession())
        {
            StreamState reopenFence = (await reopenSession.Events.FetchStreamStateAsync(taskId, cts.Token))!;
            TaskAggregate taskToReopen = (await reopenSession.Events.AggregateStreamAsync<TaskAggregate>(
                taskId, version: reopenFence.Version, token: cts.Token))!;
            Hall9k.Domain.Features.Tasks.Events.TaskReopened reopened = TaskDecider.Reopen(
                taskToReopen, runId, worktree.Branch, "Unresolved review comments",
                FollowUpKind.ReviewFeedback, automatic: false, Now, node.OwnerId);
            reopenSession.Events.Append(taskId, expectedVersion: reopenFence.Version + 1, reopened);
            await reopenSession.SaveChangesAsync(cts.Token);
        }

        await using (IQuerySession afterReopen = store.QuerySession())
        {
            TaskListItem blocked = (await afterReopen.LoadAsync<TaskListItem>(taskId, cts.Token))!;
            blocked.State.Should().Be(TaskState.Blocked, "the dependency is still unmet — h9k pr resolve reopens anyway");
            blocked.CurrentRunId.Should().Be(runId, "Apply(TaskReopened) keeps this run watched rather than nulling it");
        }

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Completed, "the merge closeout ran exactly as it does for a Done task");

        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done,
            "the follow-up this reopen parked behind is moot now — the pull request already merged");

        // The dependency finally clears. Without the fix, this would flip the task straight back
        // to Queued and a later dispatch would rerun the whole closeout for a new run id.
        await using (IDocumentSession dependencySession = store.LightweightSession())
        {
            StreamState dependencyFence = (await dependencySession.Events.FetchStreamStateAsync(taskId, cts.Token))!;
            dependencySession.Events.Append(
                taskId, expectedVersion: dependencyFence.Version + 1,
                new Hall9k.Domain.Features.Tasks.Events.TaskDependencyCompleted(taskId, blockerId, [], Now));
            await dependencySession.SaveChangesAsync(cts.Token);
        }

        TaskDetails afterDependencyClears = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        afterDependencyClears.State.Should().Be(TaskState.Done,
            "a dependency clearing late must never resurrect a task whose closeout already finished");
    }

    /// <summary>
    /// Idea 202383dc, A3b: closeout, review re-request, merge, and follow-up dispatch act on a
    /// run only while this node is the task's ledger holder. A produced run whose task's holder
    /// has moved elsewhere is skipped before the network call, with the run record left exactly
    /// as it was — nothing supersedes it, nothing completes it, and no gh call is ever made.
    /// </summary>
    [Fact]
    public async Task A_produced_run_whose_task_is_held_elsewhere_is_skipped_before_any_network_call()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, Guid foreignHolderNodeId) =
            await SeedAwaitingReviewHeldByForeignNodeAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { IsMerged = true } };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        await engine.PollOnceAsync(cts.Token);

        inspector.Inspections.Should().Be(0, "the holder gate skips before this node ever asks gh anything");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.AwaitingReview, "the run record stays open for whichever node holds the task");

        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done, "nothing here completes, supersedes, or otherwise touches the task");

        TaskAggregate aggregate = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        aggregate.HolderNodeId.Should().Be(foreignHolderNodeId, "this sweep never claimed anything from the other node");

        await RetireWatchAsync(store, runId, cts.Token);
    }

    /// <summary>
    /// The scenario <see cref="A_produced_run_whose_task_is_held_elsewhere_is_skipped_before_any_network_call"/>
    /// manufactures directly rather than reaches: a genuine cross-node handoff, where
    /// <see cref="TaskAggregate.CurrentRunId"/> names the foreign node's own follow-up run rather
    /// than the run this node's own sweep is watching (independent pre-PR review, this branch's
    /// fix cycle). Before the holder check ran ahead of the CurrentRunId check, this exact shape
    /// tripped the "a newer run owns this task's PR now" branch instead, appending RunSuperseded
    /// onto a run this node no longer holds the task to conclude — the very thing the criterion
    /// says must not happen.
    /// </summary>
    [Fact]
    public async Task A_genuine_cross_node_handoff_never_supersedes_the_run_it_leaves_behind()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid originalRunId, Guid foreignHolderNodeId) =
            await SeedAwaitingReviewSupersededByForeignFollowUpClaimAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { IsMerged = true } };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        await engine.PollOnceAsync(cts.Token);

        inspector.Inspections.Should().Be(0, "the holder gate skips before this node ever asks gh anything");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(originalRunId, cts.Token))!;
        run.State.Should().Be(RunState.AwaitingReview,
            "the original run stays open for whichever node now holds the task — it must not read Superseded");

        TaskAggregate aggregate = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        aggregate.HolderNodeId.Should().Be(foreignHolderNodeId, "this sweep never claimed anything from the other node");
        aggregate.CurrentRunId.Should().NotBe(originalRunId, "the foreign node's own follow-up claim owns a fresh run id");

        await RetireWatchAsync(store, originalRunId, cts.Token);
    }

    /// <summary>
    /// Backlog 44's whole point: GitHub's own CONFLICTING read dispatches a rebase follow-up
    /// through the same reopen pipeline as a failing check or unresolved thread, spending the
    /// same budget — once the mechanical fast path (task fc85f609 recommendation 3) has tried and
    /// genuinely failed to apply cleanly, which is why origin/main is moved forward here with a
    /// real conflicting change rather than only faked through the inspector.
    /// </summary>
    [Fact]
    public async Task A_conflicting_pull_request_dispatches_an_automatic_rebase_follow_up_through_the_reopen_pipeline()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) =
            await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);
        SeedGenuineConflictOnMain(repoPath);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsConflicting = true },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Superseded,
            "the reopen hands the PR to a successor, so the observed run retires in the same transaction");
        run.LastMechanicalRebaseSucceeded.Should().BeFalse(
            "origin/main genuinely moved with a conflicting change, so the mechanical rebase itself failed to apply");
        run.LastMechanicalRebaseDetail.Should().Contain("did not apply cleanly");
        run.LastMechanicalRebaseFallback.Should().Be(MechanicalRebaseFallback.ReviewLap,
            "a conflict-path fallback still reads as the review lap it is");

        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued, "the follow-up flows through the standard dispatch pipeline");
        task.FollowUpBranch.Should().Be(worktree.Branch);
        task.FollowUpKind.Should().Be(FollowUpKind.Rebase, "the launcher picks the rebase-onto-main prompt from it");
        task.FollowUpReason.Should().Contain("conflicts with its base branch");
        task.FollowUpReason.Should().Contain("mechanical rebase fell back", "the fallback and why are on the record too");

        TaskAggregate aggregate = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        aggregate.CloseoutAttempts.Should().Be(1, "automatic reopens spend the bounded budget");

        Directory.Exists(worktree.Path).Should().BeTrue("the worktree is the follow-up workspace — never removed here");
        TryGit(worktree.Path, "status --porcelain").Output.Trim().Should().BeEmpty(
            "a failed mechanical rebase aborts, leaving the worktree exactly as the follow-up expects to find it");
    }

    /// <summary>
    /// A conflict is checked ahead of checks and threads: both readings are moot against a
    /// diff about to be superseded by a rebase (backlog 44). Origin/main carries a real
    /// conflicting change so the mechanical fast path genuinely falls back rather than clearing
    /// the obstruction outright.
    /// </summary>
    [Fact]
    public async Task A_conflicting_pull_request_is_dispatched_ahead_of_failing_checks_and_unresolved_threads()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, _, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);
        SeedGenuineConflictOnMain(repoPath);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                IsConflicting = true,
                FailingChecks = ["build"],
                UnresolvedReviewThreadCount = 2,
            },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.FollowUpKind.Should().Be(FollowUpKind.Rebase, "the conflict wins priority over checks and threads");
    }

    /// <summary>
    /// Task fc85f609 recommendation 3: a clean mechanical rebase (real git fetch + rebase +
    /// force-with-lease push in the retained worktree, no model session, no local gates) clears
    /// the obstruction outright — the task is never reopened, the run stays exactly where it was
    /// for the very next sweep to re-inspect GitHub's own check result on the new head, and the
    /// attempt is recorded on the run either way.
    /// </summary>
    [Fact]
    public async Task A_conflicting_pull_request_that_rebases_cleanly_is_pushed_mechanically_without_reopening()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) =
            await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        // origin/main moves forward with a change to a file the task branch never touched —
        // a real, cleanly-rebasable divergence, not merely a faked CONFLICTING read.
        File.WriteAllText(Path.Combine(repoPath, "OTHER.md"), "unrelated change on main\n");
        Git(repoPath, "add -A");
        Git(repoPath, "-c user.name=Test -c user.email=t@t commit -qm \"main moved, no overlap\"");
        Git(repoPath, "push -q origin main");

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsConflicting = true },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.AwaitingReview,
            "a clean mechanical rebase leaves the run exactly where it was for the next sweep to re-inspect");
        run.LastMechanicalRebaseSucceeded.Should().BeTrue();
        run.LastMechanicalRebaseDetail.Should().Contain("force-pushed cleanly");
        run.LastMechanicalRebasePushedCommit.Should().NotBeNullOrEmpty();

        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done, "the task is never reopened for a clean mechanical rebase");

        (int exitCode, string output) = TryGit(repoPath, $"ls-remote origin refs/heads/{worktree.Branch}");
        exitCode.Should().Be(0);
        output.Trim().Split('\t')[0].Should().Be(run.LastMechanicalRebasePushedCommit,
            "origin's branch tip is the mechanical rebase's own new head");

        // The rebased branch now contains main's own new commit — proof this actually rebased
        // rather than merely reporting success.
        (int logExitCode, string logOutput) = TryGit(worktree.Path, $"log --format=%s origin/{worktree.Branch}");
        logExitCode.Should().Be(0);
        logOutput.Should().Contain("main moved, no overlap");

        // Independent pre-PR review, cycle 1 (both lenses): this fast path used to hand
        // ForceWithLeasePusher an empty recordedPushedTips set and never wrote its own push back
        // to the task, so the task's recorded tip went stale the moment this path ran. Both halves
        // of the fix are asserted here: the tip this push just landed at is recorded on the task's
        // own durable stream, the same as PullRequestOpener's own push already was.
        task.LastPushedBranch.Should().Be(worktree.Branch);
        task.LastPushedBranchTip.Should().Be(run.LastMechanicalRebasePushedCommit,
            "the mechanical rebase path must record its own push the same way PullRequestOpener's does");
    }

    /// <summary>
    /// Closes the medium defect an independent pre-PR review found (cycle 1, both lenses): this
    /// fast path read no recorded tip before this fix, so after a sibling session's history
    /// surgery wiped the branch's own reflog (the 2026-09-15 origin incident's exact mechanism),
    /// the guard's ancestor and reflog doors both refused a tip this same task had already
    /// legitimately pushed, and the mechanical attempt fell back to a full review lap it did not
    /// need. A task-stream <c>TaskBranchPushed</c> record for the tip already on origin — exactly
    /// what a prior sweep's own successful push would have left behind — is now enough on its own.
    /// </summary>
    [Fact]
    public async Task A_conflicting_pull_request_still_rebases_mechanically_after_its_own_recorded_tips_reflog_is_wiped()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) =
            await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        (_, string originalTip) = TryGit(worktree.Path, "rev-parse HEAD");
        originalTip = originalTip.Trim();

        // The recorded tip a prior successful push would have left on the task's own durable
        // stream — TaskBranchPushed is appended directly here rather than through a real push,
        // since SeedAwaitingReviewAsync's own push predates this fix and never recorded one.
        await using (IDocumentSession recordSession = store.LightweightSession())
        {
            recordSession.Events.Append(
                taskId,
                new Hall9k.Domain.Features.Tasks.Events.TaskBranchPushed(taskId, worktree.Branch, originalTip, Now));
            await recordSession.SaveChangesAsync(cts.Token);
        }

        // origin/main moves forward with a change to a file the task branch never touched — a
        // real, cleanly-rebasable divergence, the same shape the sibling test above sets up.
        File.WriteAllText(Path.Combine(repoPath, "OTHER.md"), "unrelated change on main\n");
        Git(repoPath, "add -A");
        Git(repoPath, "-c user.name=Test -c user.email=t@t commit -qm \"main moved, no overlap\"");
        Git(repoPath, "push -q origin main");

        // Reproduce the origin incident directly in the retained worktree: rewrite the branch's
        // own local history (an amend, the narrative-history shape a follow-up lap performs) and
        // then wipe its reflog, so neither the ancestor nor the reflog door can call originalTip
        // safe on its own — only the TaskBranchPushed record just appended above can.
        File.WriteAllText(Path.Combine(worktree.Path, "WORK.md"), "agent output, absorbed\n");
        Git(worktree.Path, "add -A");
        Git(worktree.Path, "-c user.name=Test -c user.email=t@t commit -q --amend -m \"work, absorbed\"");
        Git(worktree.Path, "reflog expire --expire=now --all");
        Git(worktree.Path, "gc --prune=now --quiet");

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsConflicting = true },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.LastMechanicalRebaseSucceeded.Should().BeTrue(
            "the recorded tip must have let this land even though the ancestor and reflog doors both refuse it");
        run.LastMechanicalRebaseDetail.Should().Contain("force-pushed cleanly");

        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done, "the task is never reopened for a clean mechanical rebase");
        task.LastPushedBranchTip.Should().Be(run.LastMechanicalRebasePushedCommit,
            "this push's own tip replaces the earlier recorded one on the task's stream");

        (int exitCode, string output) = TryGit(repoPath, $"ls-remote origin refs/heads/{worktree.Branch}");
        exitCode.Should().Be(0);
        output.Trim().Split('\t')[0].Should().Be(run.LastMechanicalRebasePushedCommit);

        (int logExitCode, string logOutput) = TryGit(worktree.Path, $"log --format=%s origin/{worktree.Branch}");
        logExitCode.Should().Be(0);
        logOutput.Should().Contain("main moved, no overlap");
        logOutput.Should().Contain("work, absorbed");
    }

    /// <summary>
    /// A missing retained worktree is one of the two named fallback triggers (task fc85f609
    /// recommendation 3, alongside a rebase that does not apply cleanly): the mechanical attempt
    /// cannot even start, and the engine falls back byte-for-byte to the full reopen-and-review
    /// lap exactly as it would for a genuine conflict.
    /// </summary>
    [Fact]
    public async Task A_conflicting_pull_request_whose_retained_worktree_is_gone_falls_back_to_the_reopen_pipeline()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) =
            await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);
        TemporaryTree.Delete(worktree.Path);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsConflicting = true },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.LastMechanicalRebaseSucceeded.Should().BeFalse();
        run.LastMechanicalRebaseDetail.Should().Contain("worktree is missing");

        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued, "a missing worktree falls back to the ordinary reopen pipeline");
        task.FollowUpKind.Should().Be(FollowUpKind.Rebase);
    }

    /// <summary>
    /// GitHub's own <c>mergeable</c> read can say CONFLICTING against something other than
    /// <c>project.BaseBranch</c> — a human retargeted the pull request onto a different base on
    /// GitHub itself, the recurring stacked-PR shape AGENTS.md already documents as practice here
    /// — while a rebase onto <c>project.BaseBranch</c> is a genuine no-op because the branch
    /// already contains its tip. Without the progress check this would force-push the identical
    /// no-op every sweep, forever, spending no budget and never parking (independent pre-PR
    /// review, cycle 1, both lenses). Main is deliberately left untouched here, unlike every
    /// sibling mechanical-rebase test, so the rebase genuinely has nothing to do.
    /// </summary>
    [Fact]
    public async Task A_conflicting_pull_request_whose_rebase_makes_no_progress_falls_back_to_the_reopen_pipeline()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) =
            await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsConflicting = true },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.LastMechanicalRebaseSucceeded.Should().BeFalse(
            "a no-op rebase never actually addressed whatever GitHub reads as conflicting");
        run.LastMechanicalRebaseDetail.Should().Contain("made no change");

        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued, "a no-progress rebase falls back to the ordinary reopen pipeline");
        task.FollowUpKind.Should().Be(FollowUpKind.Rebase);

        TaskAggregate aggregate = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        aggregate.CloseoutAttempts.Should().Be(1,
            "the fallback spends the ordinary automatic budget, unlike a bare success would have");
    }

    /// <summary>
    /// GitHub's own CONFLICTING read can be against a base the pull request was retargeted to on
    /// GitHub itself, never project.BaseBranch (the stacked-PR shape AGENTS.md documents as current
    /// practice). Rebasing onto project.BaseBranch there would not address what GitHub reads as
    /// conflicting, and could still "make progress" and force-push the branch onto a base it was
    /// never meant to be on, so the mechanical attempt must be skipped outright — without ever
    /// fetching or rebasing — whenever the observed base disagrees with the project's own
    /// (independent pre-PR review, cycle 1, adversarial lens). Main is deliberately moved forward
    /// with a change the branch could rebase onto cleanly, so a passing test here is proof the skip
    /// fired on the base mismatch rather than on some other reason a clean rebase would not.
    /// </summary>
    [Fact]
    public async Task A_conflicting_pull_request_retargeted_to_a_different_base_skips_the_mechanical_rebase()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) =
            await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        File.WriteAllText(Path.Combine(repoPath, "OTHER.md"), "unrelated change on main\n");
        Git(repoPath, "add -A");
        Git(repoPath, "-c user.name=Test -c user.email=t@t commit -qm \"main moved, no overlap\"");
        Git(repoPath, "push -q origin main");

        string branchTipBeforeSweep = TryGit(worktree.Path, "rev-parse HEAD").Output.Trim();

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsConflicting = true, BaseRefName = "release" },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.LastMechanicalRebaseSucceeded.Should().BeFalse(
            "the pull request's actual base is not this project's own — a mechanical rebase must not run at all");
        run.LastMechanicalRebaseDetail.Should().Contain("actual base is release");

        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued, "a base mismatch falls back to the ordinary reopen pipeline");
        task.FollowUpKind.Should().Be(FollowUpKind.Rebase);

        TryGit(worktree.Path, "rev-parse HEAD").Output.Trim().Should().Be(branchTipBeforeSweep,
            "the skip must never fetch or rebase — the worktree's own branch tip is untouched");
    }

    /// <summary>Pushes a commit to origin/main that touches the same file the task branch's own seed commit did, so a real rebase genuinely conflicts.</summary>
    private static void SeedGenuineConflictOnMain(string repoPath)
    {
        File.WriteAllText(Path.Combine(repoPath, "WORK.md"), "a conflicting change from main\n");
        Git(repoPath, "add -A");
        Git(repoPath, "-c user.name=Test -c user.email=t@t commit -qm \"main moved, conflicting\"");
        Git(repoPath, "push -q origin main");
    }

    [Fact]
    public async Task Unresolved_copilot_threads_dispatch_a_review_follow_up()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { UnresolvedReviewThreadCount = 2 },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(RunState.Superseded);
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued);
        task.FollowUpKind.Should().Be(FollowUpKind.ReviewFeedback);
    }

    /// <summary>
    /// The reason the whole feature exists (Decisions Log #62, origin incident 2026-08-20): a
    /// human's unresolved thread was invisible while the inspector counted only Copilot's.
    /// Same dispatch, same budget, and the human count reaches the follow-up's prompt.
    /// </summary>
    [Fact]
    public async Task A_human_reviewers_unresolved_thread_dispatches_the_same_follow_up()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                UnresolvedReviewThreadCount = 1,
                UnresolvedHumanThreadCount = 1,
            },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.UnresolvedHumanReviewThreads.Should().Be(
            1, "who is waiting on an answer is part of the observation, not only how many threads there are");
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued);
        task.FollowUpKind.Should().Be(FollowUpKind.ReviewFeedback);
        task.FollowUpReason.Should().Contain("started by a human reviewer",
            "the prompt's care rules key off a person waiting");
    }

    /// <summary>
    /// A human-authored thread this exact run already declined and discharged stays open by
    /// design (Decisions Log #159: "a human-authored one stays open"), so it keeps reading as
    /// unresolved on every sweep after this one — but a second dispatch on it can only repeat
    /// "never re-litigate a point a previous run already answered" and push nothing, wasting a
    /// full follow-up on the way to the same eventual park (independent pre-PR review, cycle 1,
    /// adversarial lens). Once every unresolved thread is accounted for this way, the sweep must
    /// not dispatch — but the observation the closeout gate itself reads still gates a
    /// pre-approved merge, so this must read as a visible wait, not a silent all-clear.
    /// <para>
    /// "Discharged" is the drafted reply parked for the owner, which is what a decline of a
    /// person's thread now produces — the in-thread reply this test once seeded is refused
    /// outright (task: a review-feedback follow-up never answers a human reviewer in the owner's
    /// name on its own).
    /// </para>
    /// </summary>
    [Fact]
    public async Task A_thread_already_declined_and_answered_by_this_run_does_not_buy_a_second_dispatch()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        await using (IDocumentSession triageSession = store.LightweightSession())
        {
            triageSession.Events.Append(runId, new ReviewThreadsTriaged(
                runId,
                [new ReviewThreadOutcome("PRRC_1", ReviewThreadDisposition.Decline, "scratch-repo demonstration", "brianhallmanac", IsHuman: true)],
                Now));
            triageSession.Events.Append(runId, new HumanThreadReplyParked(
                runId,
                [
                    new ReviewDisagreement(
                        "the canary is wrong", "the sentinel already means unset here",
                        "The sentinel already means unset here.",
                        ThreadId: "PRRC_1", Disposition: ReviewThreadDisposition.Decline),
                ],
                Now));
            await triageSession.SaveChangesAsync(cts.Token);
        }

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                UnresolvedReviewThreadCount = 1,
                UnresolvedHumanThreadCount = 1,
                UnresolvedReviewThreadIds = ["PRRC_1"],
                UnresolvedHumanThreadIds = ["PRRC_1"],
            },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(
            RunState.AwaitingReview, "nothing outstanding remains to dispatch a follow-up onto — a visible wait, not a park");
        (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!.State.Should().Be(
            TaskState.Done, "no reopen was appended; the task's own state is untouched");
    }

    /// <summary>
    /// The exclusion above needs evidence that the run actually discharged what it owed, not just
    /// the disposition (independent pre-PR review, cycle 1, conformance lens). A decline used to
    /// imply an answer, because the lap posted its evidence in the thread; that reply is now
    /// forbidden, so a decline with no posted reply and no parked draft means the person heard
    /// nothing at all. Excluding it on the disposition alone dropped the thread from every later
    /// dispatch decision and left them answered by nobody — so with neither record it stays
    /// outstanding and keeps buying a lap, the same fallback a bot thread whose resolve mutation
    /// never landed already takes.
    /// </summary>
    [Fact]
    public async Task A_declined_human_thread_this_run_never_answered_or_parked_still_dispatches()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        await using (IDocumentSession triageSession = store.LightweightSession())
        {
            triageSession.Events.Append(runId, new ReviewThreadsTriaged(
                runId,
                [new ReviewThreadOutcome("PRRC_1", ReviewThreadDisposition.Decline, "does not hold", "brianhallmanac", IsHuman: true)],
                Now));
            await triageSession.SaveChangesAsync(cts.Token);
        }

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                UnresolvedReviewThreadCount = 1,
                UnresolvedHumanThreadCount = 1,
                UnresolvedReviewThreadIds = ["PRRC_1"],
                UnresolvedHumanThreadIds = ["PRRC_1"],
                UnresolvedHumanThreadDetails =
                [
                    new UnresolvedHumanThread(
                        "PRRC_1", "brianhallmanac", "https://x/1", "This throws when the list is empty."),
                ],
            },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(RunState.Superseded);
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued);
        task.FollowUpKind.Should().Be(FollowUpKind.ReviewFeedback);
    }

    /// <summary>
    /// The already-answered exclusion above is scoped to a HUMAN-authored thread on purpose
    /// (Decisions Log #159: only a human-authored thread stays open by design — a bot-authored one
    /// is resolved by the follow-up itself). A bot thread that is still unresolved despite an
    /// earlier decline — its resolveReviewThread mutation never landed, say — must keep buying a
    /// follow-up (and eventually the per-obstruction cap's own park) rather than stalling this run
    /// forever with no dispatch, no park, and no merge (independent pre-PR review, cycle 3,
    /// adversarial lens).
    /// </summary>
    [Fact]
    public async Task A_thread_already_declined_but_bot_authored_still_dispatches_when_still_unresolved()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        await using (IDocumentSession triageSession = store.LightweightSession())
        {
            triageSession.Events.Append(runId, new ReviewThreadsTriaged(
                runId,
                [new ReviewThreadOutcome("PRRC_1", ReviewThreadDisposition.Decline, "scratch-repo demonstration", "copilot-pull-request-reviewer", IsHuman: false)],
                Now));
            await triageSession.SaveChangesAsync(cts.Token);
        }

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                UnresolvedReviewThreadCount = 1,
                UnresolvedHumanThreadCount = 0,
                UnresolvedReviewThreadIds = ["PRRC_1"],
                UnresolvedHumanThreadIds = [],
            },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(
            RunState.Superseded, "a bot thread still unresolved after a decline is not left open by design — it must keep buying a follow-up");
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued);
        task.FollowUpKind.Should().Be(FollowUpKind.ReviewFeedback);
    }

    /// <summary>
    /// The FYI beside an approval (task: a review-feedback follow-up never answers a human
    /// reviewer in the owner's name on its own). Origin incident, a teammate's project on
    /// 2026-09-09: a teammate approved and opened one thread saying their own pull request needed
    /// the same pattern; three minutes later closeout reopened the task on it and the lap
    /// answered them under Brian's login. Nothing here was ever asked of this pull request, so
    /// nothing should have been dispatched.
    /// </summary>
    [Fact]
    public async Task An_approval_and_an_fyi_thread_dispatch_nothing_and_say_so_on_the_run()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                UnresolvedReviewThreadCount = 1,
                UnresolvedHumanThreadCount = 1,
                UnresolvedReviewThreadIds = ["PRRT_fyi"],
                UnresolvedHumanThreadIds = ["PRRT_fyi"],
                UnresolvedHumanThreadDetails =
                [
                    new UnresolvedHumanThread(
                        "PRRT_fyi", "reviewer-c", "https://github.com/x/y/pull/7#discussion_r1",
                        "Nice, my own PR needs the same pattern."),
                ],
                Reviewers = [FakeInspector.Approved("reviewer-c")],
            },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(
            RunState.AwaitingReview, "an FYI beside an approval buys no lap — a visible wait, not a dispatch");
        run.AdvisoryHumanReviewThreadIds.Should().ContainSingle(
            "the board must be able to say the remark was read and deliberately not acted on")
            .Which.Should().Be("PRRT_fyi");
        (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!.State.Should().Be(
            TaskState.Done, "no reopen was appended; the task's own state is untouched");
    }

    /// <summary>
    /// The FYI exception is narrow on purpose: the same approval, the same person, and a thread
    /// that asks something dispatches exactly as it always has (task: a review-feedback follow-up
    /// never answers a human reviewer in the owner's name on its own). Origin incident,
    /// a teammate's project on 2026-09-15: a teammate approved and asked why a canary value
    /// rather than the sentinel. That question deserved a drafted answer, and this is the sweep
    /// that buys the lap to write one.
    /// </summary>
    [Theory]
    [InlineData("Why a canary value here rather than reusing the sentinel?", "a question")]
    [InlineData("This should be the sentinel, not a canary value.", "a request for a change")]
    public async Task An_approval_and_a_thread_that_asks_something_still_dispatches(string body, string because)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                UnresolvedReviewThreadCount = 1,
                UnresolvedHumanThreadCount = 1,
                UnresolvedReviewThreadIds = ["PRRT_asks"],
                UnresolvedHumanThreadIds = ["PRRT_asks"],
                UnresolvedHumanThreadDetails =
                [
                    new UnresolvedHumanThread(
                        "PRRT_asks", "reviewer-c", "https://github.com/x/y/pull/7#discussion_r2", body),
                ],
                Reviewers = [FakeInspector.Approved("reviewer-c")],
            },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.AdvisoryHumanReviewThreadIds.Should().BeEmpty(
            $"{because} beside an approval is not an FYI");
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued);
        task.FollowUpKind.Should().Be(FollowUpKind.ReviewFeedback);
        task.HumanReviewThreads.Should().ContainSingle().Which.Url.Should().Be(
            "https://github.com/x/y/pull/7#discussion_r2",
            "the lap's own park needs the link and the author, which only the dispatch observation carries");
    }

    /// <summary>
    /// A thread beside a STANDING changes-requested verdict is never advisory, however mildly it
    /// is worded (task: a review-feedback follow-up never answers a human reviewer in the owner's
    /// name on its own). The reviewer is still blocking the merge, and reading their next remark
    /// as an FYI would leave the pull request waiting on a person nobody dispatched a lap for.
    /// </summary>
    [Fact]
    public async Task A_thread_beside_a_standing_changes_requested_verdict_is_never_advisory()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (_, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                UnresolvedReviewThreadCount = 1,
                UnresolvedHumanThreadCount = 1,
                UnresolvedReviewThreadIds = ["PRRT_blocking"],
                UnresolvedHumanThreadIds = ["PRRT_blocking"],
                UnresolvedHumanThreadDetails =
                [
                    new UnresolvedHumanThread(
                        "PRRT_blocking", "teammate", "https://github.com/x/y/pull/7#discussion_r3",
                        "Noting this for later."),
                ],
                Reviewers =
                [
                    new PullRequestReviewer(
                        "teammate", ReviewerKind.Human, FakeInspector.ReviewedHead, "CHANGES_REQUESTED",
                        FakeInspector.ReviewedHead),
                ],
            },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.AdvisoryHumanReviewThreadIds.Should().BeEmpty(
            "a person whose verdict still blocks the merge is not someone whose threads are FYIs");
    }

    /// <summary>
    /// The countersign is off unless someone said otherwise: nothing about a quiet pull
    /// request should spend review quota by default (Decisions Log #62).
    /// </summary>
    [Fact]
    public async Task A_quiet_pull_request_is_never_rerequested_by_default()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (_, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, priorAutomaticReopens: 1, asFollowUp: true);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { Reviewers = [new PullRequestReviewer("teammate", ReviewerKind.Human)] },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        inspector.ReviewRerequests.Should().BeEmpty("the option is off until an owner or a project turns it on");
        await using (IQuerySession query = store.QuerySession())
        {
            RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
            run.ReviewRerequestsAfterFixes.Should().Be(0);
            run.State.Should().Be(RunState.AwaitingReview);
        }

        await RetireWatchAsync(store, runId, cts.Token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_opted_in_owner_or_project_rerequests_review_once_the_fixes_are_pushed(bool onTheOwner)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, priorAutomaticReopens: 1, asFollowUp: true);
        await EnableReviewRerequestAsync(
            store,
            onTheOwner ? node.OwnerId : await ProjectIdAsync(store, taskId, cts.Token),
            onTheOwner,
            cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                Reviewers = [new PullRequestReviewer("copilot-pull-request-reviewer", ReviewerKind.Bot)],
            },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        await engine.PollOnceAsync(cts.Token);

        inspector.ReviewRerequests.Should().Equal("copilot-pull-request-reviewer");
        inspector.RerequestedBots.Should().Equal([true],
            "the [bot]-suffix decision is the provider's actor type, not a guess from the login");

        await using (IQuerySession query = store.QuerySession())
        {
            RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
            run.ReviewRerequestsAfterFixes.Should().Be(1);
            run.State.Should().Be(RunState.AwaitingReview,
                "asking for a countersignature is a question, not a finding — the watch continues");
        }

        // The next sweep must not ask again: this run pushed its fixes once, so it
        // countersigns them once.
        await engine.PollOnceAsync(cts.Token);
        inspector.ReviewRerequests.Should().HaveCount(1);

        await RetireWatchAsync(store, runId, cts.Token);
        if (onTheOwner)
        {
            await ClearOwnerReviewRerequestAsync(store, node.OwnerId, cts.Token);
        }
    }

    /// <summary>
    /// A pre-approved task's merge gate runs in the same sweep as the countersign re-request, and
    /// against the snapshot read BEFORE that re-request was issued: merging on that stale reading
    /// would let the daemon ask a reviewer to look again and then merge out from under them
    /// milliseconds later, on a repository with no branch protection to catch it (independent
    /// pre-PR review, cycle 1, both lenses). The fix defers the merge to the next sweep, which
    /// reads the countersign as already spent (ReviewRerequestsAfterFixes > 0) and proceeds.
    /// </summary>
    [Fact]
    public async Task A_pre_approved_merge_defers_to_the_sweep_after_a_countersign_it_just_issued()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (_, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, priorAutomaticReopens: 1, asFollowUp: true,
            preApproval: PreApprovalMode.On);
        await EnableReviewRerequestAsync(store, node.OwnerId, onTheOwner: true, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                Reviewers = [new PullRequestReviewer("teammate", ReviewerKind.Human)],
            },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        await engine.PollOnceAsync(cts.Token);

        inspector.ReviewRerequests.Should().Equal(["teammate"], "the countersign this sweep is real");
        inspector.MergeAttempts.Should().Be(0,
            "the countersign was just issued against this exact snapshot — merging on it now would "
            + "merge past the very review this sweep just asked for");

        await using (IQuerySession query = store.QuerySession())
        {
            RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
            run.State.Should().Be(RunState.AwaitingReview, "the run stays watched for the next sweep");
        }

        // The next sweep reads the countersign as already spent (the fake provider's snapshot is
        // unchanged, but ReviewRerequestsAfterFixes > 0 now short-circuits a second request) and
        // decides the merge fresh.
        await engine.PollOnceAsync(cts.Token);

        inspector.ReviewRerequests.Should().HaveCount(1, "one countersign per run, not one per sweep");
        inspector.MergeAttempts.Should().Be(1, "nothing else is outstanding on the next sweep's own read");

        await RetireWatchAsync(store, runId, cts.Token);
        await ClearOwnerReviewRerequestAsync(store, node.OwnerId, cts.Token);
    }

    /// <summary>
    /// A countersign asks the reviewers who have not seen the head. A reviewer whose latest
    /// review already sits on the pushed commit — a Copilot pass that recovered, a human who
    /// re-approved — has nothing left to countersign, and asking anyway would spend a pass,
    /// reset a standing verdict to pending, and buy a redundant bot pass whose new threads
    /// spend the OTHER budget (Decisions Log #62).
    /// </summary>
    [Fact]
    public async Task The_countersign_skips_reviewers_whose_latest_review_already_covers_the_head()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, priorAutomaticReopens: 1, asFollowUp: true);
        await EnableReviewRerequestAsync(store, node.OwnerId, onTheOwner: true, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                HeadCommit = "cafe1",
                Reviewers =
                [
                    new PullRequestReviewer("copilot", ReviewerKind.Bot, LastReviewedCommit: "cafe1"),
                    new PullRequestReviewer("teammate", ReviewerKind.Human, LastReviewedCommit: "cafe1"),
                ],
            },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        await engine.PollOnceAsync(cts.Token);

        inspector.ReviewRerequests.Should().BeEmpty("every reviewer has already read these commits");
        await using (IQuerySession query = store.QuerySession())
        {
            (await query.LoadAsync<RunDetails>(runId, cts.Token))!.ReviewRerequestsAfterFixes.Should().Be(
                0, "a pass nobody needed must not be charged against the cap");
        }

        // The teammate's review is now behind the head; only they are asked.
        inspector.Snapshot = inspector.Snapshot with
        {
            HeadCommit = "cafe2",
            Reviewers =
            [
                new PullRequestReviewer("copilot", ReviewerKind.Bot, LastReviewedCommit: "cafe2"),
                new PullRequestReviewer("teammate", ReviewerKind.Human, LastReviewedCommit: "cafe1"),
            ],
        };
        await engine.PollOnceAsync(cts.Token);

        inspector.ReviewRerequests.Should().Equal("teammate");
        await using (IQuerySession query = store.QuerySession())
        {
            (await query.LoadAsync<RunDetails>(runId, cts.Token))!.ReviewRerequestsAfterFixes.Should().Be(1);
        }

        await RetireWatchAsync(store, runId, cts.Token);
        await ClearOwnerReviewRerequestAsync(store, node.OwnerId, cts.Token);
    }

    /// <summary>
    /// One reviewer the provider refuses is that reviewer's answer, not the pass's. The pass
    /// is recorded before the requests go out and a refusal is stepped over, because the
    /// alternative — append only after all N succeeded — left a rejected reviewer throwing
    /// with earlier requests already landed and no pass recorded, so every sweep did it all
    /// again with the cap never binding (Decisions Log #62).
    /// </summary>
    [Fact]
    public async Task A_reviewer_the_provider_refuses_neither_stops_the_pass_nor_repeats_it()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, priorAutomaticReopens: 1, asFollowUp: true);
        await EnableReviewRerequestAsync(store, node.OwnerId, onTheOwner: true, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                Reviewers =
                [
                    new PullRequestReviewer("departed", ReviewerKind.Human),
                    new PullRequestReviewer("copilot", ReviewerKind.Bot),
                ],
            },
        };
        inspector.RefusedReviewers.Add("departed");

        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        await engine.PollOnceAsync(cts.Token);

        inspector.ReviewRerequests.Should().Equal(
            ["departed", "copilot"], "the refusal is stepped over, not allowed to abort the pass");
        await using (IQuerySession query = store.QuerySession())
        {
            (await query.LoadAsync<RunDetails>(runId, cts.Token))!.ReviewRerequestsAfterFixes.Should().Be(
                1, "the pass is spent whether or not every provider accepted it");
        }

        await engine.PollOnceAsync(cts.Token);
        inspector.ReviewRerequests.Should().HaveCount(2, "a spent pass is not retried every sweep, forever");

        await RetireWatchAsync(store, runId, cts.Token);
        await ClearOwnerReviewRerequestAsync(store, node.OwnerId, cts.Token);
    }

    /// <summary>
    /// Two sweeps overlapping — the startup catch-up and the monitor's timer both reach this
    /// pull request — spend one pass between them, not two. The inspection is the slow call
    /// they overlap inside, so the second sweep is run from inside the first one's, which is
    /// exactly the window the fence has to cover.
    /// </summary>
    [Fact]
    public async Task Overlapping_sweeps_issue_one_countersign_between_them()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, priorAutomaticReopens: 1, asFollowUp: true);
        await EnableReviewRerequestAsync(store, node.OwnerId, onTheOwner: true, cts.Token);

        PullRequestSnapshot quiet = FakeInspector.Quiet() with
        {
            Reviewers = [new PullRequestReviewer("copilot", ReviewerKind.Bot)],
        };
        FakeInspector second = new() { Snapshot = quiet };
        CloseoutEngine secondSweep = NewEngine(store, node, second, worktrees);
        FakeInspector first = new()
        {
            Snapshot = quiet,
            // The whole second sweep lands inside the first one's gh call and commits first.
            OnInspect = () => secondSweep.PollOnceAsync(cts.Token),
        };

        await NewEngine(store, node, first, worktrees).PollOnceAsync(cts.Token);

        second.ReviewRerequests.Should().Equal("copilot");
        first.ReviewRerequests.Should().BeEmpty(
            "the run had already spent its one pass by the time this sweep came back from gh");
        await using (IQuerySession query = store.QuerySession())
        {
            (await query.LoadAsync<RunDetails>(runId, cts.Token))!.ReviewRerequestsAfterFixes.Should().Be(1);
        }

        await RetireWatchAsync(store, runId, cts.Token);
        await ClearOwnerReviewRerequestAsync(store, node.OwnerId, cts.Token);
    }

    /// <summary>
    /// The bound against the doom loop (Decisions Log #62): passes are counted across the
    /// task's runs, so a fresh follow-up run does not hand the loop a fresh budget.
    /// </summary>
    [Fact]
    public async Task The_rerequest_cap_is_summed_across_the_tasks_runs()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, priorAutomaticReopens: 1, asFollowUp: true);
        await EnableReviewRerequestAsync(store, node.OwnerId, onTheOwner: true, cts.Token);

        // A previous run of this task already spent the single allowed pass.
        await using (IDocumentSession spent = store.LightweightSession())
        {
            Guid earlier = (await spent.Query<RunDetails>()
                .Where(candidate => candidate.TaskId == taskId)
                .ToListAsync(cts.Token))
                .First(candidate => candidate.Id != runId).Id;
            spent.Events.Append(earlier, new ReviewRerequestedAfterFixes(earlier, ["copilot"], 1, Now));
            await spent.SaveChangesAsync(cts.Token);
        }

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { Reviewers = [new PullRequestReviewer("copilot", ReviewerKind.Bot)] },
        };
        await NewEngine(store, node, inspector, worktrees, maxReviewRerequests: 1).PollOnceAsync(cts.Token);

        inspector.ReviewRerequests.Should().BeEmpty(
            "at the cap the pull request settles on the internal review, the thread replies, and CI");
        await using (IQuerySession query = store.QuerySession())
        {
            (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(RunState.AwaitingReview);
        }

        await RetireWatchAsync(store, runId, cts.Token);
        await ClearOwnerReviewRerequestAsync(store, node.OwnerId, cts.Token);
    }

    [Fact]
    public async Task An_errored_copilot_review_holds_the_run_at_review_pending_and_rerequests_once()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        ErroredReview errored = new("copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-1");
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { ErroredReview = errored },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        await engine.PollOnceAsync(cts.Token);

        await using (IQuerySession query = store.QuerySession())
        {
            RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
            run.State.Should().Be(RunState.ReviewPending,
                "an errored review produced zero threads — that must never read as review-clean");
            run.ErroredReviewUrl.Should().Be(errored.Url);
            run.ReviewRerequestCount.Should().Be(1);

            (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(
                TaskState.Done, "a re-request needs no agent, so no reopen is dispatched");
            inspector.ReviewRerequests.Should().Equal("copilot-pull-request-reviewer");
        }

        // The same errored review on the next sweep is never re-requested again — the
        // reviewer just hasn't answered yet.
        await engine.PollOnceAsync(cts.Token);
        await using (IQuerySession query = store.QuerySession())
        {
            inspector.ReviewRerequests.Should().HaveCount(1, "one re-request per errored review, not per sweep");
            (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(RunState.ReviewPending);
        }
    }

    [Fact]
    public async Task A_repeatedly_erroring_review_parks_the_run_naming_the_errored_review()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        // Each re-request is answered by another errored review (a fresh review URL each
        // time). Budget of 2: two re-requests, then the third errored review parks.
        FakeInspector inspector = new();
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            inspector.Snapshot = FakeInspector.Quiet() with
            {
                ErroredReview = new ErroredReview(
                    "copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-{attempt}"),
            };
            await engine.PollOnceAsync(cts.Token);
        }

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.ParkedReason.Should().Contain("copilot-pull-request-reviewer")
            .And.Contain("#pullrequestreview-3", "the park reason names the errored review the human should look at")
            .And.Contain("budget spent (2/2 action(s))").And.Contain("h9k pr resolve")
            .And.Contain(
                "no automatic lap recorded an obstruction (2 further automatic action(s) not itemized above)",
                "the whole spend was review re-requests, never an automatic TaskReopened, so the history says so " +
                "honestly rather than guessing a cause for the gap")
            .And.NotContain("stream older than this budget shape", "never assert an unobserved cause for the gap");
        run.ReviewRerequestCount.Should().Be(2, "the budget bounds re-requests exactly like other closeout actions");
        inspector.ReviewRerequests.Should().HaveCount(2);

        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(
            TaskState.Done, "parking lives on the run; h9k pr resolve remains the human's retry lever");
    }

    /// <summary>
    /// Independent pre-PR review, cycle 4: the lifetime sum of ReviewRerequestCount across
    /// every run the task ever carried never shrank, so a human grant (h9k pr resolve,
    /// CloseoutBudgetGranted) restored none of it — only CloseoutAttempts. A re-request spent
    /// on a run dispatched BEFORE the grant must stop counting once the grant lands; a
    /// re-request spent on a run dispatched AFTER it still counts, exactly like CloseoutAttempts
    /// already does for reopens.
    /// </summary>
    [Fact]
    public async Task A_human_grant_stops_counting_review_rerequests_spent_before_it()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, priorAutomaticReopens: 1);

        await using (IDocumentSession spent = store.LightweightSession())
        {
            Guid earlier = (await spent.Query<RunDetails>()
                .Where(candidate => candidate.TaskId == taskId)
                .ToListAsync(cts.Token))
                .First(candidate => candidate.Id != runId).Id;

            // Two re-requests spent on the earlier, now-superseded run, then a human grant
            // dispatched strictly after that spend but strictly before the run under watch
            // (SeedAwaitingReviewAsync dispatches the superseded run 10 minutes before Now
            // and the watched run at Now).
            spent.Events.Append(earlier, new ReviewRerequested(earlier, "copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-1", Now));
            spent.Events.Append(earlier, new ReviewRerequested(earlier, "copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-2", Now));
            spent.Events.Append(earlier, new CloseoutBudgetGranted(earlier, "Unresolved review comments on the pull request.", Now.AddMinutes(-5)));
            await spent.SaveChangesAsync(cts.Token);
        }

        // Budget of 2: CloseoutAttempts already holds 1 from the prior automatic reopen. If
        // the two pre-grant re-requests still counted, this sweep's own re-request would push
        // the lifetime spend to 4/2 and park instead of proceeding.
        ErroredReview errored = new("copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-9");
        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { ErroredReview = errored } };
        await NewEngine(store, node, inspector, worktrees, maxAutomaticCloseoutRuns: 2).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.ReviewPending,
            "the grant wiped the pre-grant re-request spend, so this run's own first re-request still fits the budget");
        run.ReviewRerequestCount.Should().Be(1);
        inspector.ReviewRerequests.Should().Equal("copilot-pull-request-reviewer");
    }

    [Fact]
    public async Task A_spent_reopen_budget_parks_an_errored_review_without_rerequesting()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (_, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, priorAutomaticReopens: 2);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                ErroredReview = new ErroredReview(
                    "copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-9"),
            },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(
            RunState.CloseoutParked, "re-requests draw on the same automatic budget the reopens already spent");
        inspector.ReviewRerequests.Should().BeEmpty();
    }

    [Fact]
    public async Task An_errored_review_answered_by_a_successful_rereview_flows_through_thread_resolution()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                ErroredReview = new ErroredReview(
                    "copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-1"),
            },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        await engine.PollOnceAsync(cts.Token);

        // The re-requested review succeeds and leaves real feedback: latestReviews no
        // longer matches as errored, unresolved threads appear.
        inspector.Snapshot = FakeInspector.Quiet() with { UnresolvedReviewThreadCount = 2 };
        await engine.PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(
            RunState.Superseded, "the ReviewPending run is still watched, so the re-review dispatches normally");
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued);
        task.FollowUpKind.Should().Be(FollowUpKind.ReviewFeedback);
    }

    /// <summary>
    /// The refusal path (task: a Copilot review refused for quota is treated as review
    /// unavailable; Brian's ruling, 2026-09-16 morning): a quota-refused errored review is
    /// accepted rather than re-requested, so a pre-approved task with every other gate clean —
    /// CI green, no threads, no outstanding human reviewer — merges exactly as it would with a
    /// landed review, never re-requesting and never parking.
    /// </summary>
    [Fact]
    public async Task A_quota_refused_Copilot_review_merges_a_pre_approved_task_on_the_remaining_gates()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On);

        ErroredReview quotaRefused = new(
            "copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-1", IsQuotaRefusal: true,
            Body: "Copilot was unable to review this pull request because the user who requested the "
                + "review has reached their quota limit.");
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { ErroredReview = quotaRefused, HeadCommit = "cafe123" },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        await engine.PollOnceAsync(cts.Token);

        inspector.ReviewRerequests.Should().BeEmpty("a quota refusal is accepted, never re-requested");
        inspector.MergeAttempts.Should().Be(1, "every other gate read clean, so the daemon merges exactly as it would with a landed review");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Completed);
        run.CopilotReviewUnavailableUrl.Should().Be(quotaRefused.Url);
        run.CopilotReviewUnavailableReason.Should().Be(quotaRefused.Body);

        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done, "merged without Copilot review, exactly as it would with a landed one");

        Directory.Exists(worktree.Path).Should().BeFalse();
    }

    /// <summary>
    /// The other half of the refusal path: a task with no pre-approval never merges on its own,
    /// so the same quota-refused review is read sweep after sweep. It must be recorded once, not
    /// once per sweep, and never re-requested at all — the ordinary errored-review budget never
    /// even starts spending.
    /// </summary>
    [Fact]
    public async Task A_quota_refused_Copilot_review_is_recorded_once_across_repeated_sweeps_and_never_rerequested()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        ErroredReview quotaRefused = new(
            "copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-1", IsQuotaRefusal: true,
            Body: "Copilot was unable to review this pull request because the user who requested the "
                + "review has reached their quota limit.");
        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { ErroredReview = quotaRefused } };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees, maxAutomaticCloseoutRuns: 2);

        for (int sweep = 1; sweep <= 3; sweep++)
        {
            await engine.PollOnceAsync(cts.Token);
        }

        inspector.ReviewRerequests.Should().BeEmpty("a quota refusal is accepted, never re-requested");

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(
            RunState.AwaitingReview, "nothing here holds the run at ReviewPending or parks it — no automatic budget is ever spent");
        run.ParkedReason.Should().BeNull();
        run.CopilotReviewUnavailableUrl.Should().Be(quotaRefused.Url);

        (await query.Events.FetchStreamAsync(runId, token: cts.Token))
            .Count(e => e.Data is CopilotReviewUnavailable)
            .Should().Be(1, "the same errored review url is recorded once, not once per sweep");

        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(
            TaskState.Done, "no automatic action was ever dispatched or spent");

        await RetireWatchAsync(store, runId, cts.Token);
    }

    /// <summary>
    /// The adversarial half of the refusal path's own regression (independent pre-PR review,
    /// cycle 1): the quota-refused review sits in <c>latestReviews</c> under Copilot's own login,
    /// so a follow-up run's countersign (<see cref="CloseoutEngine"/>'s own
    /// <c>RerequestReviewAfterFixesAsync</c>, driven by <c>ReviewersBehindTheHead</c>) must not
    /// read that stale commit as Copilot still owing an answer — that would re-request the exact
    /// review this ruling exists to stop.
    /// </summary>
    [Fact]
    public async Task A_quota_refused_Copilot_review_is_never_countersigned_by_a_follow_up_s_own_review_rerequest()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, asFollowUp: true);
        await EnableReviewRerequestAsync(store, node.OwnerId, onTheOwner: true, cts.Token);

        ErroredReview quotaRefused = new(
            "copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-1", IsQuotaRefusal: true,
            Body: "Copilot was unable to review this pull request because the user who requested the "
                + "review has reached their quota limit.");
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                ErroredReview = quotaRefused,
                HeadCommit = "cafe123",
                Reviewers = [new PullRequestReviewer(
                    "copilot-pull-request-reviewer", ReviewerKind.Bot, LastReviewedCommit: "stale-head")],
            },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        await engine.PollOnceAsync(cts.Token);

        inspector.ReviewRerequests.Should().BeEmpty(
            "the quota refusal was just accepted, not re-answered, so the countersign has nothing "
            + "left to ask Copilot for");

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.ReviewRerequestsAfterFixes.Should().Be(
            0, "no countersign pass was spent chasing a reviewer the refusal already answered for");

        await RetireWatchAsync(store, runId, cts.Token);
        await ClearOwnerReviewRerequestAsync(store, node.OwnerId, cts.Token);
    }

    [Fact]
    public async Task A_spent_automatic_budget_parks_the_closeout_instead_of_looping()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, priorAutomaticReopens: 2);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { FailingChecks = ["build"] },
        };
        CloseoutEngine engine = NewEngine(store, node, inspector, worktrees);
        await engine.PollOnceAsync(cts.Token);

        await using (IQuerySession query = store.QuerySession())
        {
            RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
            run.State.Should().Be(RunState.CloseoutParked);
            run.ParkedReason.Should().Contain("budget spent").And.Contain("h9k pr resolve");

            (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(
                TaskState.Done, "parking lives on the run; the task stays Done so h9k pr resolve still works");
        }

        // A parked run still gets merge detection — and only merge detection.
        await engine.PollOnceAsync(cts.Token);
        await using (IQuerySession query = store.QuerySession())
        {
            (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(
                TaskState.Done, "no further automatic dispatch once parked");
        }

        inspector.Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddDays(1) };
        await engine.PollOnceAsync(cts.Token);
        await using (IQuerySession afterMerge = store.QuerySession())
        {
            (await afterMerge.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(
                RunState.Completed, "a human merging a parked PR still completes the closeout");
        }
    }

    /// <summary>
    /// Backlog 45: the cap counts repetition on the SAME obstruction, not the raw lap count.
    /// Two prior laps already spent against "the failing check(s) build" (the per-obstruction
    /// cap), but the lifetime ceiling is wide open — so a third lap on the identical check
    /// parks for the progress cap alone, never touching the lifetime budget's own message.
    /// </summary>
    [Fact]
    public async Task Repeating_the_same_failing_check_parks_at_the_per_obstruction_cap_with_lifetime_room_to_spare()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            priorAutomaticReopens: 2, priorObstructionKey: "FailingChecks:build");

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { FailingChecks = ["build"] },
        };
        await NewEngine(
            store, node, inspector, worktrees,
            maxAutomaticCloseoutRuns: 10, maxCloseoutLapsPerObstruction: 2).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.ParkedReason.Should().Contain("build")
            .And.Contain("survived 2 automatic lap(s)")
            .And.Contain("cap 2 per obstruction")
            .And.Contain("h9k pr resolve")
            .And.NotContain("lifetime automatic closeout budget spent",
                "the lifetime ceiling has plenty of room — this park is the progress cap's own");

        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);
    }

    /// <summary>
    /// A per-obstruction cap of 0 leaves no room for even a first lap, so the very first
    /// obstruction a task ever hits exceeds it (lapsIfDispatched is always at least 1). That
    /// obstruction is not the same one <see cref="TaskAggregate.ConsecutiveObstructionLaps"/>
    /// counts — there is no prior obstruction at all here — so the park message must not
    /// claim this new obstruction "survived" laps it never ran (AGENTS.md: never guess at
    /// unobserved facts; adversarial pre-PR review, cycle 2).
    /// </summary>
    [Fact]
    public async Task A_zero_lap_cap_parks_a_brand_new_obstruction_without_asserting_unobserved_history()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { FailingChecks = ["build"] },
        };
        await NewEngine(
            store, node, inspector, worktrees,
            maxAutomaticCloseoutRuns: 10, maxCloseoutLapsPerObstruction: 0).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.ParkedReason.Should().Contain("build")
            .And.Contain("cap 0 per obstruction")
            .And.NotContain("survived", "this obstruction has never been dispatched before — there is no history to report");

        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);

        await RetireWatchAsync(store, runId, cts.Token);
    }

    /// <summary>
    /// Backlog 44's stated goal: a branch that keeps re-conflicting parks for a human instead
    /// of looping, on the same progress cap every other obstruction already uses. The identity
    /// keys on the branch's head commit (adversarial pre-PR review, cycle 2): the seeded prior
    /// obstruction and this poll's snapshot share the same un-pushed head, so this is genuinely
    /// the same conflict surviving another lap, not a fresh one against a moved main.
    /// </summary>
    [Fact]
    public async Task A_pull_request_that_keeps_re_conflicting_parks_at_the_per_obstruction_cap()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            priorAutomaticReopens: 2, priorObstructionKey: "Rebase:deadbeef");
        SeedGenuineConflictOnMain(repoPath);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsConflicting = true, HeadCommit = "deadbeef" },
        };
        await NewEngine(
            store, node, inspector, worktrees,
            maxAutomaticCloseoutRuns: 10, maxCloseoutLapsPerObstruction: 2).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.ParkedReason.Should().Contain("conflicting with its base branch")
            .And.Contain("survived 2 automatic lap(s)")
            .And.Contain("cap 2 per obstruction")
            .And.Contain("h9k pr resolve");

        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);
    }

    /// <summary>
    /// A conflict against a head commit no prior lap ever saw is, mechanically, a new
    /// obstruction — even though the per-obstruction cap was already fully spent on an earlier
    /// conflict, a conflict discovered after that lap's own rebase pushed a new head gets its
    /// own first lap and dispatches normally, exactly as a different failing check does below.
    /// A fixed identity that never varied with the head commit would instead read this as the
    /// same conflict "surviving" a lap that actually cleared it (adversarial pre-PR review,
    /// cycle 2, backlog 44).
    /// </summary>
    [Fact]
    public async Task A_conflict_against_a_new_head_commit_is_a_different_obstruction_and_dispatches_normally()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            priorAutomaticReopens: 2, priorObstructionKey: "Rebase:deadbeef");
        SeedGenuineConflictOnMain(repoPath);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsConflicting = true, HeadCommit = "cafef00d" },
        };
        await NewEngine(
            store, node, inspector, worktrees,
            maxAutomaticCloseoutRuns: 10, maxCloseoutLapsPerObstruction: 2).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(
            RunState.Superseded, "a conflict against a different head is a different obstruction — the lap dispatches, it does not park");
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued);
        task.FollowUpBranch.Should().Be(worktree.Branch);

        TaskAggregate aggregate = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        aggregate.LastAutomaticObstructionKey.Should().Be("Rebase:cafef00d");
        aggregate.ConsecutiveObstructionLaps.Should().Be(
            1, "the head commit changed, so this is its first lap regardless of how many the old one survived");
    }

    /// <summary>
    /// A lap that clears its obstruction resets the progress counter (backlog 45): a
    /// different check failing is, mechanically, a different obstruction — even though the
    /// per-obstruction cap was already fully spent on "build", a fresh check gets its own
    /// first lap and dispatches normally.
    /// </summary>
    [Fact]
    public async Task A_different_failing_check_is_a_different_obstruction_and_dispatches_normally()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            priorAutomaticReopens: 2, priorObstructionKey: "FailingChecks:build");

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { FailingChecks = ["lint"] },
        };
        await NewEngine(
            store, node, inspector, worktrees,
            maxAutomaticCloseoutRuns: 10, maxCloseoutLapsPerObstruction: 2).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(
            RunState.Superseded, "a different check is a different obstruction — the lap dispatches, it does not park");
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued);
        task.FollowUpBranch.Should().Be(worktree.Branch);

        TaskAggregate aggregate = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        aggregate.LastAutomaticObstructionKey.Should().Be("FailingChecks:lint");
        aggregate.ConsecutiveObstructionLaps.Should().Be(
            1, "the obstruction changed, so this is its first lap regardless of how many the old one survived");
    }

    /// <summary>
    /// Backlog 45's origin incident (2026-08-22, PR 26): a human re-engaging with the pull
    /// request is proof the loop is not running away, so it grants one more automatic lap
    /// despite the per-obstruction cap already being spent — a newly opened human review
    /// thread is one of the two mechanical signals. The lap still counts toward the
    /// obstruction's own running total; the grant buys one exception, not a reset.
    /// <para>
    /// The obstruction that repeats here is the thread set's own. It used to be a failing check's,
    /// with a newly opened human thread arriving on top of it — a shape review feedback now claims
    /// for its own lap (Decisions Log #164), which is a *different* obstruction and
    /// so gets a fresh lap budget rather than needing this grant at all. What still needs the grant
    /// is the identical thread set repeating while the task's own record has never seen its human
    /// thread id: the same obstruction, the same spent cap, the same human-engagement signal.
    /// </para>
    /// </summary>
    [Fact]
    public async Task A_newly_opened_human_thread_grants_a_lap_despite_the_spent_progress_cap()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            priorAutomaticReopens: 2, priorObstructionKey: "ReviewFeedback:thread-new");

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                UnresolvedReviewThreadCount = 1,
                UnresolvedHumanThreadCount = 1,
                UnresolvedReviewThreadIds = ["thread-new"],
                UnresolvedHumanThreadIds = ["thread-new"],
            },
        };
        await NewEngine(
            store, node, inspector, worktrees,
            maxAutomaticCloseoutRuns: 10, maxCloseoutLapsPerObstruction: 2).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(
            RunState.Superseded, "the human-opened thread grants the lap instead of parking");
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued);
        task.FollowUpBranch.Should().Be(worktree.Branch);
        task.FollowUpReason.Should().Contain("human engaged")
            .And.Contain("new review thread(s) opened by a human");

        TaskAggregate aggregate = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        aggregate.ConsecutiveObstructionLaps.Should().Be(
            3, "the grant buys this lap through the cap — it does not reset the obstruction's own count");
    }

    /// <summary>
    /// The lifetime ceiling is the absolute backstop (backlog 45): it is checked before any
    /// human-engagement grant is even consulted, so a human re-engaging cannot buy a lap past
    /// it. Only h9k pr resolve does.
    /// </summary>
    [Fact]
    public async Task A_human_engagement_never_bypasses_the_lifetime_ceiling()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            priorAutomaticReopens: 3, priorObstructionKey: "FailingChecks:build");

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                FailingChecks = ["build"],
                UnresolvedReviewThreadCount = 1,
                UnresolvedHumanThreadCount = 1,
                UnresolvedReviewThreadIds = ["thread-new"],
                UnresolvedHumanThreadIds = ["thread-new"],
            },
        };
        await NewEngine(
            store, node, inspector, worktrees,
            maxAutomaticCloseoutRuns: 3, maxCloseoutLapsPerObstruction: 2).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked, "the lifetime ceiling is spent, and nothing bypasses it");
        run.ParkedReason.Should().Contain("lifetime automatic closeout budget spent").And.Contain("h9k pr resolve");

        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);
    }

    /// <summary>
    /// The lifetime-ceiling park reads back the full lap history (backlog 45), but
    /// AutomaticLapHistory only ever grows from an automatic TaskReopened that carried an
    /// ObstructionSummary, so budget spent on this run's own errored-review re-requests
    /// (RunDetails.ReviewRerequestCount) never lands an entry there — and neither would an
    /// older-shape automatic reopen recorded before this obstruction vocabulary existed. The
    /// park message must say so as a bare number rather than guess which one it never
    /// observed (AGENTS.md's never-guess rule).
    /// </summary>
    [Fact]
    public async Task A_lifetime_ceiling_park_names_the_unitemized_actions_honestly()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            priorAutomaticReopens: 1, priorObstructionKey: "FailingChecks:build");

        // Two more actions are spent on THIS run's own errored-review re-requests — never an
        // automatic TaskReopened, so they never reach AutomaticLapHistory.
        await using (IDocumentSession spent = store.LightweightSession())
        {
            spent.Events.Append(runId, new ReviewRerequested(runId, "copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-1", Now));
            spent.Events.Append(runId, new ReviewRerequested(runId, "copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-2", Now));
            await spent.SaveChangesAsync(cts.Token);
        }

        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { FailingChecks = ["build"] } };
        await NewEngine(
            store, node, inspector, worktrees,
            maxAutomaticCloseoutRuns: 3, maxCloseoutLapsPerObstruction: 10).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.ParkedReason.Should()
            .Contain("lifetime automatic closeout budget spent (3/3 action(s))")
            .And.Contain("lap 1:", "the one automatic reopen is itemized")
            .And.Contain(
                "(2 further automatic action(s) not itemized above)",
                "the other two actions were this run's own errored-review re-requests, named as a count rather than guessed at")
            .And.NotContain("stream older than this budget shape", "never assert an unobserved cause for the gap");

        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);
    }

    /// <summary>
    /// A newly pending review request is one of the two mechanical human-engagement signals
    /// (backlog 45): a login neither the task nor this run already knew about grants the lap
    /// despite the spent progress cap, symmetrically with a newly opened human thread.
    /// </summary>
    [Fact]
    public async Task A_newly_pending_review_request_grants_a_lap_despite_the_spent_progress_cap()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            priorAutomaticReopens: 2, priorObstructionKey: "FailingChecks:build");

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                FailingChecks = ["build"],
                PendingReviewRequestLogins = ["teammate"],
            },
        };
        await NewEngine(
            store, node, inspector, worktrees,
            maxAutomaticCloseoutRuns: 10, maxCloseoutLapsPerObstruction: 2).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(
            RunState.Superseded, "the newly pending review request grants the lap instead of parking");
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued);
        task.FollowUpBranch.Should().Be(worktree.Branch);
        task.FollowUpReason.Should().Contain("human engaged").And.Contain("a review re-request for teammate");
    }

    /// <summary>
    /// A review request the platform itself issued between two automatic decisions must not
    /// read back as a human's own engagement — that would let the monitor grant its own laps
    /// past the progress cap it exists to enforce (independent pre-PR review, 2026-08-23:
    /// KnownPendingReviewRequestLogins only travels forward on TaskReopened, so a re-request
    /// this run issued after its last automatic decision was invisible to the comparison
    /// until RunAggregate.RequestedReviewerLogins closed the gap).
    /// </summary>
    [Fact]
    public async Task The_platforms_own_review_rerequest_does_not_read_back_as_human_engagement()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            priorAutomaticReopens: 2, priorObstructionKey: "FailingChecks:build");

        // This run already asked "copilot-pull-request-reviewer" for a review (an errored-review
        // re-request between two automatic decisions) — recorded on the run's own stream, never
        // on the task's KnownPendingReviewRequestLogins.
        await using (IDocumentSession spent = store.LightweightSession())
        {
            spent.Events.Append(
                runId, new ReviewRerequested(runId, "copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-1", Now));
            await spent.SaveChangesAsync(cts.Token);
        }

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                FailingChecks = ["build"],
                PendingReviewRequestLogins = ["copilot-pull-request-reviewer"],
            },
        };
        await NewEngine(
            store, node, inspector, worktrees,
            maxAutomaticCloseoutRuns: 10, maxCloseoutLapsPerObstruction: 2).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(
            RunState.CloseoutParked, "the pending request is this run's own, so it must not grant a lap");
        run.ParkedReason.Should().NotContain("review re-request for copilot-pull-request-reviewer");

        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);
    }

    /// <summary>
    /// A reviewer the platform once asked for stops being read as "still ours" once they have
    /// actually answered that request (a review sitting on the current head): a LATER pending
    /// request for the same login is then free to read as a human's own re-request, the same as
    /// any other newly pending login (independent pre-PR review, cycle 4: RequestedReviewerLogins
    /// only ever grew, so a reviewer this run asked for once stayed excluded for the run's whole
    /// life even after they answered and a human separately re-requested them).
    /// </summary>
    [Fact]
    public async Task A_human_re_request_for_a_reviewer_this_run_already_asked_still_grants_a_lap_once_that_ask_was_answered()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            priorAutomaticReopens: 2, priorObstructionKey: "FailingChecks:build");

        // This run already asked "copilot-pull-request-reviewer" for a review, and that
        // specific ask has since been answered — its latest review already sits on the current
        // head, so nothing about it is still outstanding.
        await using (IDocumentSession spent = store.LightweightSession())
        {
            spent.Events.Append(
                runId, new ReviewRerequested(runId, "copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-1", Now));
            await spent.SaveChangesAsync(cts.Token);
        }

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                FailingChecks = ["build"],
                HeadCommit = "cafe1",
                Reviewers = [new PullRequestReviewer("copilot-pull-request-reviewer", ReviewerKind.Bot, LastReviewedCommit: "cafe1")],
                PendingReviewRequestLogins = ["copilot-pull-request-reviewer"],
            },
        };
        await NewEngine(
            store, node, inspector, worktrees,
            maxAutomaticCloseoutRuns: 10, maxCloseoutLapsPerObstruction: 2).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(
            RunState.Superseded, "the reviewer's earlier automatic ask was already answered, so this pending request reads as a human's");
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued);
        task.FollowUpBranch.Should().Be(worktree.Branch);
        task.FollowUpReason.Should().Contain("human engaged").And.Contain("a review re-request for copilot-pull-request-reviewer");
    }

    [Fact]
    public async Task A_closed_pull_request_fails_the_run_removes_the_worktree_and_keeps_the_branch()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, string originPath, string repoPath) =
            await SetUpAsync(cts.Token);

        (_, Guid runId, Worktree worktree) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsClosed = true, ClosedAt = Now.AddHours(3) },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Failed);
        run.FailureReason.Should().Contain("closed without merge");

        Directory.Exists(worktree.Path).Should().BeFalse("a completed (closed) PR releases its worktree");
        TryGit(originPath, $"rev-parse --verify refs/heads/{worktree.Branch}")
            .ExitCode.Should().Be(0, "an unmerged branch still holds work and is never deleted");
    }

    /// <summary>
    /// The pending-checks short-circuit, on the one reading it still owns: an incomplete CI picture
    /// with no review feedback waiting behind it defers the checks read to the next sweep, because
    /// acting now would hand a follow-up a partial failure list — and the merge stays held, which is
    /// what a pre-approved task proves here. Unchanged by Decisions Log
    /// #164: that ruling only stops this gate short-circuiting REVIEW feedback,
    /// and there is none on this pull request.
    /// </summary>
    [Fact]
    public async Task Pending_checks_with_no_review_feedback_dispatch_nothing_and_still_hold_the_merge()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, preApproval: PreApprovalMode.On);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { FailingChecks = ["build"], HasPendingChecks = true },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(
            RunState.AwaitingReview, "an incomplete CI picture defers the checks read to the next sweep");
        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);
        inspector.MergeAttempts.Should().Be(0, "a pending check holds the merge — the bar is unchanged");
        (await query.Events.FetchStreamAsync(taskId, token: cts.Token))
            .Count(e => e.Data is Hall9k.Domain.Features.Tasks.Events.TaskReopened)
            .Should().Be(0, "nothing was dispatched");
    }

    /// <summary>
    /// The ruling this branch implements (Brian, 2026-09-09 about 09:25 EDT; Decisions Log
    /// #164): a broken CI may be what the review found, so a lap that addresses
    /// review feedback is never held behind a pending check. Origin incident: a pull request in a teammate's project
    /// (task 52634952, PROJ-4861), whose .NET Framework build stage lost its hosted Azure DevOps
    /// agent at 00:10 and whose GitHub check never received a final status, so it read pending for
    /// nine hours while four Copilot threads sat unaddressed and every sweep stopped at that gate.
    /// </summary>
    [Fact]
    public async Task Unresolved_threads_dispatch_their_lap_even_while_a_check_is_still_pending()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                HasPendingChecks = true,
                UnresolvedReviewThreadCount = 4,
                UnresolvedReviewThreadIds = ["PRRT_1", "PRRT_2", "PRRT_3", "PRRT_4"],
            },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(
            RunState.Superseded, "the lap dispatched, so this run's watch ended with it");
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued);
        task.FollowUpKind.Should().Be(FollowUpKind.ReviewFeedback);

        TaskListItem row = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        row.FollowUpChecksPendingSince.Should().NotBeNull(
            "the queued row carries how long the check has been pending — its own run document is "
            + "unreachable from here, so nothing else on the row could say it");
    }

    /// <summary>
    /// One sweep, one lap: failing checks observed alongside review feedback ride in the review
    /// lap's own reason — and so its prompt — instead of buying a second lap for the same push. The
    /// obstruction identity deliberately stays the threads' own, so a check flipping between
    /// failing and pending can never mint a fresh obstruction with a fresh progress budget.
    /// </summary>
    [Fact]
    public async Task Failing_checks_and_unresolved_threads_on_one_sweep_dispatch_exactly_one_lap_naming_both()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                FailingChecks = ["build (windows-latest)"],
                UnresolvedReviewThreadCount = 2,
                UnresolvedReviewThreadIds = ["PRRT_1", "PRRT_2"],
            },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.Events.FetchStreamAsync(taskId, token: cts.Token))
            .Count(e => e.Data is Hall9k.Domain.Features.Tasks.Events.TaskReopened)
            .Should().Be(1, "both obstructions ride in one lap — the second sweep is what this ruling removes");

        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.FollowUpKind.Should().Be(
            FollowUpKind.ReviewFeedback, "the review feedback is the lap; the checks ride in its prompt");
        task.FollowUpReason.Should().Contain("2 unresolved review thread(s)")
            .And.Contain("build (windows-latest)", "the prompt names both, or the lap only knows half its job")
            .And.NotContain(
                "may be incomplete",
                "the CI picture was complete on this sweep, so the failure list is the whole of it");

        // The sweep observed them failing, so the record says so even though the lap it dispatched
        // is the review feedback's.
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.FailingChecks.Should().Equal("build (windows-latest)");

        TaskAggregate aggregate = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        aggregate.LastAutomaticObstructionKey.Should().Be(
            "ReviewFeedback:PRRT_1␟PRRT_2",
            "the identity is the threads', never the check names — a check flipping red-to-pending "
            + "must not read as a fresh obstruction with its own lap budget");
    }

    /// <summary>
    /// The incident's exact shape, end to end: threads unaddressed, one check failed, another still
    /// pending. One lap dispatches, it names both, and nothing waits for the pending check to
    /// resolve first.
    /// </summary>
    [Fact]
    public async Task Threads_with_both_a_failing_and_a_pending_check_still_ride_in_the_one_lap()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, _, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                FailingChecks = ["build (ubuntu-latest)"],
                HasPendingChecks = true,
                UnresolvedReviewThreadCount = 1,
                UnresolvedReviewThreadIds = ["PRRT_1"],
            },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.Events.FetchStreamAsync(taskId, token: cts.Token))
            .Count(e => e.Data is Hall9k.Domain.Features.Tasks.Events.TaskReopened)
            .Should().Be(1);
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.FollowUpKind.Should().Be(FollowUpKind.ReviewFeedback);
        task.FollowUpReason.Should().Contain("1 unresolved review thread(s)")
            .And.Contain("build (ubuntu-latest)")
            // The partial-failure-list concern the pending short-circuit encodes has not gone away
            // — it has stopped being a reason to withhold the lap. The prompt says the list may be
            // short rather than presenting it as the whole CI picture (AGENTS.md, never guess at
            // unobserved facts).
            .And.Contain("may be incomplete");
    }

    /// <summary>
    /// The same ruling read against the narrower fact: a human's changes-requested review is a lap
    /// of its own (Decisions Log #159's asymmetry, and the 2026-09-06 ruling behind it), and it too
    /// dispatches while a check is still pending rather than waiting for CI to settle first.
    /// </summary>
    [Fact]
    public async Task A_changes_requested_review_dispatches_its_lap_even_while_a_check_is_still_pending()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new() { Snapshot = ChangesRequested() with { HasPendingChecks = true } };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(RunState.Superseded);
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued);
        task.FollowUpKind.Should().Be(FollowUpKind.ReviewRequestedChanges);
        task.FollowUpReason.Should().Contain("@teammate");
    }

    /// <summary>
    /// The blast radius of moving the failing-checks branch behind the thread branch: a run resting
    /// on threads it has already declined and answered (Decisions Log #159 — a visible wait, not a
    /// dispatch) still owes a lap for a check that failed. Before this ordering the checks branch
    /// ran first and always caught it; the visible-wait return now has to sit behind that branch
    /// rather than in front of it, or the failure would be swallowed every sweep.
    /// </summary>
    [Fact]
    public async Task A_failing_check_still_dispatches_behind_threads_this_run_already_answered()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        await using (IDocumentSession triageSession = store.LightweightSession())
        {
            triageSession.Events.Append(runId, new ReviewThreadsTriaged(
                runId,
                [new ReviewThreadOutcome("PRRC_1", ReviewThreadDisposition.Decline, "already addressed", "brianhallmanac", IsHuman: true)],
                Now));
            triageSession.Events.Append(runId, new HumanThreadReplyParked(
                runId,
                [
                    new ReviewDisagreement(
                        "already addressed", "the commit above does it",
                        "That is what the commit above does.",
                        ThreadId: "PRRC_1", Disposition: ReviewThreadDisposition.Decline),
                ],
                Now));
            await triageSession.SaveChangesAsync(cts.Token);
        }

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                FailingChecks = ["build"],
                UnresolvedReviewThreadCount = 1,
                UnresolvedHumanThreadCount = 1,
                UnresolvedReviewThreadIds = ["PRRC_1"],
                UnresolvedHumanThreadIds = ["PRRC_1"],
            },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.FollowUpKind.Should().Be(
            FollowUpKind.FailingChecks,
            "no review feedback a lap could act on remains, so the failing check is what is left");
        task.FollowUpReason.Should().Contain("build");
    }

    [Fact]
    public async Task A_reopen_landing_mid_inspection_defers_the_sweep_instead_of_double_dispatching()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) =
            await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        // h9k pr resolve fires while the monitor's gh call is in flight — the exact
        // window the fence protects. Without it the monitor commits a second reopen.
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { FailingChecks = ["build"] },
            OnInspect = () => ReopenManuallyAsync(store, node, taskId, worktree.Branch, cts.Token),
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(
            RunState.AwaitingReview, "the deferred sweep leaves the run untouched — no observation, no retirement");
        TaskAggregate task = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        task.CloseoutAttempts.Should().Be(0, "only the human's reopen landed; the automatic one never committed");
        (await query.Events.FetchStreamAsync(taskId, token: cts.Token))
            .Count(e => e.Data is Hall9k.Domain.Features.Tasks.Events.TaskReopened)
            .Should().Be(1, "exactly one follow-up dispatches, not one per writer");
    }

    [Fact]
    public async Task A_merge_observed_while_a_reopen_landed_never_cleans_up_under_the_follow_up()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, Worktree worktree) =
            await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        // The merged path removes the worktree and deletes the branch — filesystem acts
        // no expectedVersion can roll back. A reopen mid-call means a follow-up agent
        // may already be working in that reused worktree; the sweep must defer.
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
            OnInspect = () => ReopenManuallyAsync(store, node, taskId, worktree.Branch, cts.Token),
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(
            RunState.AwaitingReview, "completion defers to the next sweep, which re-reads the reopened task");
        Directory.Exists(worktree.Path).Should().BeTrue("the follow-up workspace survives");
        TryGit(repoPath, $"rev-parse --verify refs/heads/{worktree.Branch}")
            .ExitCode.Should().Be(0, "the branch the follow-up resumes is untouched");
    }

    private static async Task ReopenManuallyAsync(
        DocumentStore store, NodeContext node, Guid taskId, string branch, CancellationToken cancellationToken)
    {
        await using IDocumentSession concurrent = store.LightweightSession();
        TaskAggregate task =
            (await concurrent.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cancellationToken))!;
        concurrent.Events.Append(taskId, TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, branch,
            "Human asked first.", FollowUpKind.ReviewFeedback, automatic: false, Now, node.OwnerId));
        await concurrent.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Closeout tells the card what happened (backlog 18). A comment and not a transition:
    /// which status a merge should move a card to is one team's workflow rather than a fact
    /// about software, so moving somebody's board on the platform's opinion is exactly the guess
    /// this repo refuses to make.
    /// </summary>
    [Fact]
    public async Task A_merge_comments_the_pull_request_on_the_card_the_task_carries()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        await SeedJiraConnectionAsync(store, node.OwnerId, cts.Token);
        (Guid taskId, _, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            externalReference: new ExternalReference(WorkItemProvider.Jira, "PROJ-123"));

        RecordingJiraRequester jira = JiraRequesterFor("PROJ-123");
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees, jira: jira).PollOnceAsync(cts.Token);

        // The write goes through the same surface an operator's own h9k task write-jira uses
        // (Brian's design, 2026-08-28; Decisions Log #114): Jira's REST API carries out the
        // comment, then a direct-by-key GET reads the card back to verify it landed before hall9k
        // records the outcome.
        JiraRequest commentCall = jira.Requests.Should()
            .ContainSingle(request => request.Url.ToString().EndsWith("/comment", StringComparison.Ordinal)).Subject;
        commentCall.Method.Should().Be(HttpMethod.Post);
        commentCall.Url.ToString().Should().Contain("/rest/api/2/issue/PROJ-123/comment");
        string comment = commentCall.JsonBody!;
        comment.Should().Contain($"The pull request for this work has merged: {PullRequestUrl}")
            .And.NotContain(taskId.ToString(), "the note is posted under the owner's login and cites no task id")
            .And.NotContain("closed alongside", "a Jira card is only ever commented, never closed");

        jira.Requests.Should().Contain(
            request => request.Method == HttpMethod.Get, "the write is read back and verified before it is recorded");
    }

    /// <summary>
    /// A GitHub-adopted task is told through gh, not Jira's REST API: GitHub already
    /// cross-references the merge on the issue's own timeline the moment the pull request body
    /// mentions it, but this platform comment exists anyway, for parity with Jira (PLAN.md #60,
    /// backlog: every published task is tracked automatically). The write goes through
    /// <c>CloseoutEngine</c>'s injected <c>ProcessRunner</c> seam rather than a live gh — a
    /// sibling of the injected <c>JiraRequester</c> seam a Jira reference's write reuses.
    /// <para>
    /// Close-linked-issue is pinned to never here so this test's own single-call assertion keeps
    /// meaning what it always meant — the platform's own default is when-all-tasks-close (task: a
    /// task's linked GitHub issue is closed at true closeout under a configurable rule), which
    /// reads the issue before deciding whether to close it; CloseoutEngineTests's own
    /// close-linked-issue tests cover that read and the close it sometimes leads to.
    /// </para>
    /// </summary>
    [Fact]
    public async Task A_merge_with_a_github_reference_comments_the_issue_and_says_nothing_to_jira()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, _, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            externalReference: new ExternalReference(WorkItemProvider.GitHub, "o/r#42"));
        Guid projectId = await ProjectIdAsync(store, taskId, cts.Token);
        await SetCloseLinkedIssueSettingsAsync(store, projectId, CloseLinkedIssueRule.Never, null, cts.Token);

        RecordingProcessRunner github = RecordingProcessRunner.Succeeding(string.Empty);
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees, github: github).PollOnceAsync(cts.Token);

        (string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory) call =
            github.Calls.Should().ContainSingle(
                c => c.Arguments.Contains("comment"),
                "a GitHub reference is told through gh, not Jira's REST API").Subject;
        call.FileName.Should().Be("gh");
        call.Arguments.Should().ContainInOrder("issue", "comment", "42", "--repo", "o/r", "--body");
        call.Arguments[^1].Should().Be(
            $"The pull request for this work has merged: {PullRequestUrl}",
            "the note names the pull request and nothing else, in particular no task id");

        // A finished item keeps its assignee, so closeout neither reads this install's gh login
        // nor clears it; the merge comment is the only gh call.
        github.Calls.Should().HaveCount(1, "closeout makes no assignee read or write on a GitHub issue");
    }

    /// <summary>
    /// Under on-closeout (task: a task's linked GitHub issue is closed at true closeout under a
    /// configurable rule), closeout closes the issue in the same step that posts the merge note —
    /// every time, with no sibling to wait for.
    /// </summary>
    [Fact]
    public async Task On_closeout_closes_the_issue_in_the_same_step_as_the_merge_note()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, _, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            externalReference: new ExternalReference(WorkItemProvider.GitHub, "o/r#1"));
        Guid projectId = await ProjectIdAsync(store, taskId, cts.Token);
        await SetCloseLinkedIssueSettingsAsync(store, projectId, CloseLinkedIssueRule.OnCloseout, null, cts.Token);

        RecordingProcessRunner github = GitHubCloseoutRunner(isOpen: true);
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees, github: github).PollOnceAsync(cts.Token);

        (string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory) commentCall =
            github.Calls.Should().ContainSingle(call => call.Arguments.Contains("comment")).Subject;
        commentCall.Arguments.Should().ContainInOrder("issue", "comment", "1", "--repo", "o/r", "--body");

        (string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory) closeCall =
            github.Calls.Should().ContainSingle(
                call => call.Arguments.Contains("close"), "on-closeout closes the issue every time").Subject;
        closeCall.Arguments.Should().ContainInOrder("issue", "close", "1", "--repo", "o/r");
    }

    /// <summary>
    /// Closeout tells only the primary's own card (task: a task may link to both a GitHub issue
    /// and a Jira card) — the same rule <see cref="TrackerClaimGate"/> and
    /// <see cref="Hall9k.Domain.Features.Project.BranchNameTemplate.Render"/> hold for their own
    /// doors, this being closeout's own share of it. The task seeded here carries a Jira card as
    /// its secondary, and the engine's own Jira requester here throws on any request at all — a
    /// regression that started telling the secondary's own card too could not pass this test.
    /// </summary>
    [Fact]
    public async Task Closeout_tells_only_the_primary_and_never_reads_the_secondary()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, _, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            externalReference: new ExternalReference(WorkItemProvider.GitHub, "o/r#1"),
            secondaryExternalReference: new ExternalReference(WorkItemProvider.Jira, "POISON-1"));
        Guid projectId = await ProjectIdAsync(store, taskId, cts.Token);
        await SetCloseLinkedIssueSettingsAsync(store, projectId, CloseLinkedIssueRule.OnCloseout, null, cts.Token);

        RecordingProcessRunner github = GitHubCloseoutRunner(isOpen: true);
        RecordingJiraRequester mustNotRun = RecordingJiraRequester.RespondingTo(
            _ => throw new InvalidOperationException("closeout must never reach for the secondary's own card"));
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees, github: github, jira: mustNotRun).PollOnceAsync(cts.Token);

        mustNotRun.Requests.Should().BeEmpty("the secondary is never told, whatever its own provider");
        github.Calls.Should().ContainSingle(call => call.Arguments.Contains("comment"),
            "the primary still gets its merge note");
        github.Calls.Should().ContainSingle(call => call.Arguments.Contains("close"),
            "the primary still closes under on-closeout");

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);
    }

    /// <summary>
    /// Changing a project's tracker later stays possible, and a link already on a task is history:
    /// a GitHub issue linked before the project bound a Linear team is still told through gh at
    /// closeout, by its own provider, whatever the project's tracker is now.
    /// </summary>
    [Fact]
    public async Task A_github_link_on_a_project_bound_to_Linear_is_still_told_by_its_own_provider()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, _, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            // An issue number no other test in this class links: the store is shared, and a sibling task
            // on the same issue changes which gh calls the close-linked-issue rule makes.
            externalReference: new ExternalReference(WorkItemProvider.GitHub, "o/r#4217"));
        Guid projectId = await ProjectIdAsync(store, taskId, cts.Token);
        await SetCloseLinkedIssueSettingsAsync(store, projectId, CloseLinkedIssueRule.Never, null, cts.Token);
        await BindLinearTeamAsync(store, projectId, "ENG", cts.Token);

        RecordingProcessRunner github = RecordingProcessRunner.Succeeding(string.Empty);
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees, github: github).PollOnceAsync(cts.Token);

        github.Calls.Should().ContainSingle(
            call => call.Arguments.Contains("comment"),
            "the issue linked before the project moved to Linear is history, and is told as a GitHub issue");

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);
    }

    /// <summary>
    /// The mirror image: a Linear link on a project with no Linear team bound (the team was cleared
    /// after the task was linked) is treated at closeout by its own provider, which today means it
    /// is told to neither GitHub nor Jira, and the closeout still completes.
    /// </summary>
    [Fact]
    public async Task A_linear_link_on_a_project_with_no_team_is_told_to_neither_github_nor_jira()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, _, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            externalReference: new ExternalReference(WorkItemProvider.Linear, "ENG-123"));

        RecordingProcessRunner github = RecordingProcessRunner.Succeeding(string.Empty);
        RecordingJiraRequester jira = RecordingJiraRequester.RespondingTo(
            _ => throw new InvalidOperationException("a Linear link must never be told through Jira"));
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees, github: github, jira: jira).PollOnceAsync(cts.Token);

        jira.Requests.Should().BeEmpty();
        github.Calls.Should().NotContain(
            call => call.Arguments.Contains("comment"), "a Linear issue is not a GitHub issue to comment on");

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);
    }

    /// <summary>
    /// Under on-closeout, when the close write itself fails (gh rejects it, a permissions error,
    /// a transient network failure), the merge note must say so honestly rather than claim a
    /// closure that never happened — the close is attempted before the comment is composed for
    /// exactly this reason (independent pre-PR review, cycle 1).
    /// </summary>
    [Fact]
    public async Task A_failed_close_leaves_the_merge_note_saying_the_issue_was_not_closed()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, _, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            externalReference: new ExternalReference(WorkItemProvider.GitHub, "o/r#7"));
        Guid projectId = await ProjectIdAsync(store, taskId, cts.Token);
        await SetCloseLinkedIssueSettingsAsync(store, projectId, CloseLinkedIssueRule.OnCloseout, null, cts.Token);

        RecordingProcessRunner github = new(arguments => arguments.Contains("close")
            ? new ProcessResult(1, string.Empty, "HTTP 403: Resource not accessible by integration")
            : arguments.Contains("view")
                ? new ProcessResult(0, """{"state":"OPEN","labels":[]}""", string.Empty)
                : new ProcessResult(0, string.Empty, string.Empty));
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees, github: github).PollOnceAsync(cts.Token);

        github.Calls.Should().ContainSingle(call => call.Arguments.Contains("close"),
            "the close is still attempted even though it will fail");

        (string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory) commentCall =
            github.Calls.Should().ContainSingle(call => call.Arguments.Contains("comment")).Subject;
        string body = commentCall.Arguments[^1];
        body.Should().NotContain("was closed alongside", "the close failed, so the note must not claim it happened");
        body.Should().Be(
            $"The pull request for this work has merged: {PullRequestUrl}",
            "a failed close falls back to the same wording an unclosed merge always gets");
    }

    /// <summary>
    /// Under never, closeout posts the merge note and never closes the issue — the right choice
    /// for an epic, a PRD, or an ADR (task: a task's linked GitHub issue is closed at true
    /// closeout under a configurable rule).
    /// </summary>
    [Fact]
    public async Task Never_posts_the_note_and_never_closes_the_issue()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, _, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            externalReference: new ExternalReference(WorkItemProvider.GitHub, "o/r#2"));
        Guid projectId = await ProjectIdAsync(store, taskId, cts.Token);
        await SetCloseLinkedIssueSettingsAsync(store, projectId, CloseLinkedIssueRule.Never, null, cts.Token);

        RecordingProcessRunner github = GitHubCloseoutRunner(isOpen: true);
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees, github: github).PollOnceAsync(cts.Token);

        github.Calls.Should().Contain(call => call.Arguments.Contains("comment"), "the merge note is still posted");
        github.Calls.Should().NotContain(call => call.Arguments.Contains("close"));
    }

    /// <summary>
    /// The default: when-all-tasks-close posts the note every time, and closes the issue only
    /// once every task linked to it has itself reached true closeout or been abandoned — decided
    /// fresh at the last one (task: a task's linked GitHub issue is closed at true closeout under
    /// a configurable rule; origin walk 2026-09-06: the many-tasks-one-issue case is knowable from
    /// the store, so this needs no configuration of its own).
    /// </summary>
    [Fact]
    public async Task When_all_tasks_close_closes_only_at_the_second_of_two_linked_tasks()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        ExternalReference reference = new(WorkItemProvider.GitHub, "o/r#3");
        (Guid task1Id, _, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, externalReference: reference);
        Guid projectId = await ProjectIdAsync(store, task1Id, cts.Token);
        // when-all-tasks-close is already the default a new project starts in; set explicitly so
        // the test documents the value it depends on rather than relying on an unstated default.
        await SetCloseLinkedIssueSettingsAsync(store, projectId, CloseLinkedIssueRule.WhenAllTasksClose, null, cts.Token);

        Guid task2Id = await SeedLinkedButNotStartedTaskAsync(store, projectId, node.OwnerId, reference, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        RecordingProcessRunner github1 = GitHubCloseoutRunner(isOpen: true);
        await NewEngine(store, node, inspector, worktrees, github: github1).PollOnceAsync(cts.Token);

        github1.Calls.Should().Contain(call => call.Arguments.Contains("comment"));
        github1.Calls.Should().NotContain(call => call.Arguments.Contains("close"),
            "task2 is still linked to the same issue and has not itself reached true closeout");

        await ClaimCompleteAndOpenPullRequestAsync(store, node, worktrees, repoPath, task2Id, cts.Token);

        RecordingProcessRunner github2 = GitHubCloseoutRunner(isOpen: true);
        await NewEngine(store, node, inspector, worktrees, github: github2).PollOnceAsync(cts.Token);

        github2.Calls.Should().Contain(call => call.Arguments.Contains("close"),
            "task2 is the last task linked to the issue to reach true closeout");
    }

    /// <summary>
    /// When the last linked task closes out, the rule is decided across every task linked to the
    /// issue: an explicit close-flavoured override on any one of them closes it even though every
    /// other task only ever inherited the project's own never default (task: a task's linked
    /// GitHub issue is closed at true closeout under a configurable rule).
    /// </summary>
    [Fact]
    public async Task An_explicit_close_value_on_one_sibling_beats_an_inherited_never_on_the_others()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        ExternalReference reference = new(WorkItemProvider.GitHub, "o/r#4");
        (Guid task1Id, _, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, externalReference: reference);
        Guid projectId = await ProjectIdAsync(store, task1Id, cts.Token);
        await SetCloseLinkedIssueSettingsAsync(store, projectId, CloseLinkedIssueRule.Never, null, cts.Token);

        Guid task2Id = await SeedLinkedButNotStartedTaskAsync(
            store, projectId, node.OwnerId, reference, cts.Token, closeLinkedIssueOverride: "when-all-tasks-close");

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };

        // task1 carries no override of its own, so it inherits the project's never default and
        // closes out immediately with no sibling wait — the issue stays open.
        RecordingProcessRunner github1 = GitHubCloseoutRunner(isOpen: true);
        await NewEngine(store, node, inspector, worktrees, github: github1).PollOnceAsync(cts.Token);
        github1.Calls.Should().NotContain(call => call.Arguments.Contains("close"));

        // task2's own explicit when-all-tasks-close override waits for every linked task, and
        // when it becomes the last one to close, the cross-task scan closes the issue: no linked
        // task ever recorded an explicit never, and one of them (task2 itself) explicitly said a
        // close-flavoured rule.
        await ClaimCompleteAndOpenPullRequestAsync(store, node, worktrees, repoPath, task2Id, cts.Token);
        RecordingProcessRunner github2 = GitHubCloseoutRunner(isOpen: true);
        await NewEngine(store, node, inspector, worktrees, github: github2).PollOnceAsync(cts.Token);

        github2.Calls.Should().Contain(call => call.Arguments.Contains("close"),
            "task2's explicit when-all-tasks-close override is decided across every linked task at "
            + "the last closeout, and no linked task recorded an explicit never");
    }

    /// <summary>
    /// The reverse ordering of the test above: the outcome must not depend on which task happens
    /// to close last (Decisions Log #154) — a sibling's explicit close-flavoured override still
    /// closes the issue even when the LAST task to close is the one that only ever inherited the
    /// project's never default, whose own rule alone would leave the issue open (task: a task's
    /// linked GitHub issue is closed at true closeout under a configurable rule).
    /// </summary>
    [Fact]
    public async Task An_explicit_close_value_on_one_sibling_beats_an_inherited_never_however_the_closeouts_are_ordered()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        ExternalReference reference = new(WorkItemProvider.GitHub, "o/r#6");
        (Guid task2Id, _, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, externalReference: reference,
            closeLinkedIssueOverride: "when-all-tasks-close");
        Guid projectId = await ProjectIdAsync(store, task2Id, cts.Token);
        await SetCloseLinkedIssueSettingsAsync(store, projectId, CloseLinkedIssueRule.Never, null, cts.Token);

        Guid task1Id = await SeedLinkedButNotStartedTaskAsync(store, projectId, node.OwnerId, reference, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };

        // task2's own explicit when-all-tasks-close override closes out first, but task1 is still
        // open, so the cross-task scan finds a sibling not yet closed and waits.
        RecordingProcessRunner github2 = GitHubCloseoutRunner(isOpen: true);
        await NewEngine(store, node, inspector, worktrees, github: github2).PollOnceAsync(cts.Token);
        github2.Calls.Should().NotContain(call => call.Arguments.Contains("close"));

        // task1 carries no override, so it inherits the project's never default and becomes the
        // LAST linked task to close — its own rule alone would leave the issue open, but task2's
        // explicit close-flavoured override still settles it once every linked task has closed.
        await ClaimCompleteAndOpenPullRequestAsync(store, node, worktrees, repoPath, task1Id, cts.Token);
        RecordingProcessRunner github1 = GitHubCloseoutRunner(isOpen: true);
        await NewEngine(store, node, inspector, worktrees, github: github1).PollOnceAsync(cts.Token);

        github1.Calls.Should().Contain(call => call.Arguments.Contains("close"),
            "task2's explicit when-all-tasks-close override closes the issue regardless of which "
            + "task happens to close last");
    }

    /// <summary>
    /// The mirror of the test above: an explicit never recorded on ANY linked task keeps the
    /// issue open even when the task actually reaching the last closeout only ever inherited the
    /// project's when-all-tasks-close default (task: a task's linked GitHub issue is closed at
    /// true closeout under a configurable rule).
    /// </summary>
    [Fact]
    public async Task An_explicit_never_on_one_sibling_keeps_the_issue_open_under_a_default_of_when_all_tasks_close()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        ExternalReference reference = new(WorkItemProvider.GitHub, "o/r#5");
        (Guid task2Id, _, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, externalReference: reference,
            closeLinkedIssueOverride: "never");
        Guid projectId = await ProjectIdAsync(store, task2Id, cts.Token);
        await SetCloseLinkedIssueSettingsAsync(store, projectId, CloseLinkedIssueRule.WhenAllTasksClose, null, cts.Token);

        Guid task1Id = await SeedLinkedButNotStartedTaskAsync(store, projectId, node.OwnerId, reference, cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };

        // task2's own explicit never closes out immediately with no sibling wait.
        RecordingProcessRunner github2 = GitHubCloseoutRunner(isOpen: true);
        await NewEngine(store, node, inspector, worktrees, github: github2).PollOnceAsync(cts.Token);
        github2.Calls.Should().NotContain(call => call.Arguments.Contains("close"));

        // task1 carries no override, so it inherits when-all-tasks-close and becomes the last
        // linked task to close — but the cross-task scan finds task2's own explicit never and
        // keeps the issue open regardless of task1's own inherited default.
        await ClaimCompleteAndOpenPullRequestAsync(store, node, worktrees, repoPath, task1Id, cts.Token);
        RecordingProcessRunner github1 = GitHubCloseoutRunner(isOpen: true);
        await NewEngine(store, node, inspector, worktrees, github: github1).PollOnceAsync(cts.Token);

        github1.Calls.Should().Contain(call => call.Arguments.Contains("comment"));
        github1.Calls.Should().NotContain(call => call.Arguments.Contains("close"),
            "task2's explicit never wins over task1's inherited when-all-tasks-close default");
    }

    /// <summary>
    /// on-closeout has no sibling to wait for, but it is not exempt from the cross-task scan
    /// itself — an explicit never recorded on any linked task still keeps the issue open even
    /// though this task's own rule alone would have closed it immediately (independent pre-PR
    /// review, cycle 1, adversarial lens: the on-closeout short-circuit used to return before ever
    /// consulting a sibling).
    /// </summary>
    [Fact]
    public async Task On_closeout_still_loses_to_a_siblings_explicit_never()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        ExternalReference reference = new(WorkItemProvider.GitHub, "o/r#8");
        (Guid task1Id, _, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, externalReference: reference);
        Guid projectId = await ProjectIdAsync(store, task1Id, cts.Token);
        await SetCloseLinkedIssueSettingsAsync(store, projectId, CloseLinkedIssueRule.OnCloseout, null, cts.Token);

        await SeedLinkedButNotStartedTaskAsync(
            store, projectId, node.OwnerId, reference, cts.Token, closeLinkedIssueOverride: "never");

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        RecordingProcessRunner github = GitHubCloseoutRunner(isOpen: true);
        await NewEngine(store, node, inspector, worktrees, github: github).PollOnceAsync(cts.Token);

        github.Calls.Should().Contain(call => call.Arguments.Contains("comment"));
        github.Calls.Should().NotContain(call => call.Arguments.Contains("close"),
            "task2's explicit never keeps the issue open even though task1's own rule resolves to "
            + "on-closeout, which has no sibling to wait for but still runs the cross-task scan");
    }

    /// <summary>
    /// A task-level override this build cannot recognize — a rule a newer build wrote, or a
    /// hand-edited stream — is read the same as an explicit never by the cross-task scan, so it
    /// fails toward leaving the issue open instead of falling through to the project default
    /// (independent pre-PR review, cycle 1, conformance and adversarial lenses;
    /// <see cref="CloseLinkedIssueRule.Unknown"/>'s own contract).
    /// </summary>
    [Fact]
    public async Task An_unrecognized_task_override_fails_toward_leaving_the_issue_open()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, _, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            externalReference: new ExternalReference(WorkItemProvider.GitHub, "o/r#9"),
            rawCloseLinkedIssueOverride: "CloseAtEpicClose");
        Guid projectId = await ProjectIdAsync(store, taskId, cts.Token);
        // The project default is the close-flavoured one deliberately: were the unrecognized
        // task override not honored, the project default alone would close the issue, masking
        // the defect this test exists to catch.
        await SetCloseLinkedIssueSettingsAsync(store, projectId, CloseLinkedIssueRule.WhenAllTasksClose, null, cts.Token);

        RecordingProcessRunner github = GitHubCloseoutRunner(isOpen: true);
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees, github: github).PollOnceAsync(cts.Token);

        github.Calls.Should().Contain(call => call.Arguments.Contains("comment"));
        github.Calls.Should().NotContain(call => call.Arguments.Contains("close"),
            "an unrecognized task override is read as never, not as falling through to the "
            + "project's own when-all-tasks-close default");
    }

    /// <summary>
    /// A never-close label forces never for an issue carrying it, regardless of the project's own
    /// default — but a task's own explicit override still wins over the label (task: a task's
    /// linked GitHub issue is closed at true closeout under a configurable rule).
    /// </summary>
    [Fact]
    public async Task A_never_close_label_overrides_the_project_default_and_loses_to_a_task_override()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };

        // The label beats the project's own on-closeout default.
        (Guid labeledTaskId, _, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            externalReference: new ExternalReference(WorkItemProvider.GitHub, "o/r#6"));
        Guid labeledProjectId = await ProjectIdAsync(store, labeledTaskId, cts.Token);
        await SetCloseLinkedIssueSettingsAsync(
            store, labeledProjectId, CloseLinkedIssueRule.OnCloseout, ["epic", "prd"], cts.Token);

        RecordingProcessRunner labeledGithub = GitHubCloseoutRunner(isOpen: true, "epic");
        await NewEngine(store, node, inspector, worktrees, github: labeledGithub).PollOnceAsync(cts.Token);
        labeledGithub.Calls.Should().NotContain(call => call.Arguments.Contains("close"),
            "the issue carries a never-close label, which forces never over the project's on-closeout default");

        // A task's own override still beats the label.
        (Guid overriddenTaskId, _, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            externalReference: new ExternalReference(WorkItemProvider.GitHub, "o/r#7"),
            closeLinkedIssueOverride: "on-closeout");
        Guid overriddenProjectId = await ProjectIdAsync(store, overriddenTaskId, cts.Token);
        await SetCloseLinkedIssueSettingsAsync(
            store, overriddenProjectId, CloseLinkedIssueRule.Never, ["epic", "prd"], cts.Token);

        RecordingProcessRunner overriddenGithub = GitHubCloseoutRunner(isOpen: true, "epic");
        await NewEngine(store, node, inspector, worktrees, github: overriddenGithub).PollOnceAsync(cts.Token);
        overriddenGithub.Calls.Should().Contain(call => call.Arguments.Contains("close"),
            "a task's explicit override wins over a never-close label, and the project's own never "
            + "default never gets consulted");
    }

    /// <summary>
    /// Abandoning a task never closes its issue and posts no merge note (task: a task's linked
    /// GitHub issue is closed at true closeout under a configurable rule) — CloseoutEngine never
    /// dispatches follow-ups or watches for a merge on an abandoned task's behalf at all, so an
    /// abandoned task's GitHub reference is never touched.
    /// </summary>
    [Fact]
    public async Task Abandoning_a_task_posts_no_merge_note_and_never_closes_its_issue()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        Guid projectId = DomainId.New();
        Guid taskId = DomainId.New();
        ExternalReference reference = new(WorkItemProvider.GitHub, "o/r#8");

        await using (IDocumentSession session = store.LightweightSession())
        {
            Hall9k.Domain.Features.Tasks.Events.TaskAdded added = TaskDecider.Add(
                taskId, projectId, "Never gets there", ["merged"], TaskType.Chore, null, null,
                reference, Now, node.OwnerId);
            (TaskAggregate task, object[] lifecycle) = TaskSeed.Start(added, node.OwnerId, Now);
            List<object> events = [.. lifecycle];
            Hall9k.Domain.Features.Tasks.Events.TaskAbandoned abandoned =
                TaskDecider.Abandon(task, "changed my mind", Now, node.OwnerId);
            events.Add(abandoned);
            session.Events.StartStream<TaskAggregate>(taskId, [.. events]);

            var registered = Hall9k.Domain.Features.Project.Handlers.ProjectDecider.Register(
                projectId, node.OwnerId, DomainId.New(), $"closeout-{taskId:N}", repoPath, null, "main", Now);
            session.Events.StartStream<Hall9k.Domain.Features.Project.ProjectAggregate>(registered.Id, registered);
            await session.SaveChangesAsync(cts.Token);
        }

        RecordingProcessRunner github = RecordingProcessRunner.Succeeding(string.Empty);
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees, github: github).PollOnceAsync(cts.Token);

        github.Calls.Should().BeEmpty("an abandoned task has no watched run and no merge note to post");

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Abandoned);
    }

    /// <summary>
    /// An issue GitHub itself reports already closed is left alone with a warning naming the
    /// reference, and closeout never fails or retries on account of it (task: a task's linked
    /// GitHub issue is closed at true closeout under a configurable rule) — the merge note is
    /// still posted, and the run and task still reach their ordinary Completed/Done state.
    /// </summary>
    [Fact]
    public async Task An_already_closed_issue_is_left_alone_with_a_warning()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            externalReference: new ExternalReference(WorkItemProvider.GitHub, "o/r#9"));
        Guid projectId = await ProjectIdAsync(store, taskId, cts.Token);
        await SetCloseLinkedIssueSettingsAsync(store, projectId, CloseLinkedIssueRule.OnCloseout, null, cts.Token);

        RecordingProcessRunner github = GitHubCloseoutRunner(isOpen: false);
        ListLogger<CloseoutEngine> logger = new();
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees, github: github, logger: logger).PollOnceAsync(cts.Token);

        github.Calls.Should().NotContain(call => call.Arguments.Contains("close"),
            "an issue already closed is left alone rather than re-closed or retried");
        github.Calls.Should().Contain(call => call.Arguments.Contains("comment"),
            "the merge note is still posted regardless of the issue's own state");
        logger.Lines.Should().Contain(line => line.Contains("o/r#9") && line.Contains("already closed"));

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(RunState.Completed);
        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);
    }

    /// <summary>
    /// The merge is already recorded and the dependents already unblocked by the time the card is
    /// told, so a Jira refusal costs the note and nothing else — and it is not retried, because a
    /// retry loop around an unwatched write is how one card ends up with four identical comments.
    /// The refused write is still recorded on the task's stream (JiraWriteFailed), which is the
    /// write-audit-only discipline this whole surface is built on.
    /// </summary>
    [Fact]
    public async Task A_jira_that_refuses_the_comment_does_not_undo_the_closeout()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        await SeedJiraConnectionAsync(store, node.OwnerId, cts.Token);
        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            externalReference: new ExternalReference(WorkItemProvider.Jira, "PROJ-123"));

        RecordingJiraRequester jira = RecordingJiraRequester.Succeeding(403, """{"errorMessages":["No permission"]}""");
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees, jira: jira).PollOnceAsync(cts.Token);

        jira.Requests.Should().ContainSingle(
            request => request.Method == HttpMethod.Post, "the write is attempted once and never retried blind");

        // A finished item keeps its assignee, so closeout makes no Jira read of the assignee.
        jira.Requests.Should().NotContain(
            request => request.Method == HttpMethod.Get,
            "closeout makes no assignee read or write on a Jira card");

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(RunState.Completed);
        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);

        TaskAggregate task = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        task.PendingJiraWriteId.Should().BeNull("a non-auth failure ends the write rather than leaving it pending");
    }

    /// <summary>
    /// A write already outstanding on the task when the merge is observed — an operator's own
    /// <c>write-jira</c>, say — must not cost the merge comment: two writes in flight could race
    /// each other, so <see cref="JiraWriteCoordinator.SubmitAsync"/> refuses the comment
    /// with a <see cref="Hall9k.Domain.Shared.Exceptions.DomainConflictException"/>, and closeout
    /// queues it instead of dropping it (Brian's design, 2026-08-28). The queued notice is not
    /// this test's job to drain — <c>TrackerAssignmentTests</c> covers that — only that
    /// closeout itself never loses it.
    /// </summary>
    [Fact]
    public async Task A_write_already_outstanding_queues_the_merge_comment_instead_of_losing_it()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        await SeedJiraConnectionAsync(store, node.OwnerId, cts.Token);
        (Guid taskId, _, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token,
            externalReference: new ExternalReference(WorkItemProvider.Jira, "PROJ-123"));

        JiraWriteExecutor stuckExecutor = new(
            JiraAccount.WithTokenInHand(new Uri("https://hall9k.atlassian.net"), "brian@hallmanac.com", "token"),
            RecordingJiraRequester.Succeeding(401, """{"errorMessages":["denied"]}""").Requester);
        await using (IDocumentSession session = store.LightweightSession())
        {
            JiraWriteAttemptResult outstanding = await JiraWriteCoordinator.SubmitAsync(
                session, taskId, JiraWriteOperation.Comment, issueKey: "PROJ-123",
                new JiraWritePayload(null, null, "An operator's own note."), JiraProjectKey.None,
                node.OwnerId, stuckExecutor, cts.Token);
            outstanding.Outcome.Should().Be(JiraWriteOutcome.PendingAuthentication);
        }

        RecordingJiraRequester mustNotWrite = RecordingJiraRequester.RespondingTo(request =>
            throw new InvalidOperationException(
                "closeout makes no Jira call while the first write is outstanding: a second write would race "
                + "Jira against itself, and a finished item keeps its assignee, so there is no read either"));
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };
        await NewEngine(store, node, inspector, worktrees, jira: mustNotWrite).PollOnceAsync(cts.Token);

        mustNotWrite.Requests.Should().BeEmpty(
            "Jira is not written to again while the first write is still outstanding, and closeout makes no assignee read");

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(
            TaskState.Done, "the merge itself is not held up by the queued notice");

        TaskAggregate task = (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        task.HasQueuedJiraMergeNotice.Should().BeTrue("the merge comment was queued rather than lost");
        task.PendingJiraWriteId.Should().NotBeNull("the earlier write is still the one outstanding");
    }

    /// <summary>
    /// Closeout never waits on the note promotion: with a session that starts and never answers, the
    /// merge still completes the run and the task and removes the worktree and the branch exactly as it
    /// does for a task with no notes, and the session was started in the background. What a daemon that
    /// stops leaves behind is proved by the sessions' own tests.
    /// </summary>
    [Fact]
    public async Task A_merge_of_a_task_holding_a_note_closes_out_whole_while_the_promotion_session_never_answers()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, string originPath, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);
        (Guid taskId, Guid runId, Worktree worktree) =
            await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);
        await AddNoteForPromotionAsync(store, node, taskId, runId, "a note nobody has decided on", cts.Token);

        FakeProcessManager processes = new();
        NeverAnswers executor = new(processes);
        NotePromotionSessions promotions = NewPromotions(store, node, executor, processes);
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };

        CloseoutSweepResult sweep = await NewEngine(store, node, inspector, worktrees, notePromotions: promotions)
            .PollOnceAsync(cts.Token);

        sweep.Should().Be(new CloseoutSweepResult(RunsInspected: 1, MergesObserved: 1));
        await using (IQuerySession query = store.QuerySession())
        {
            (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(RunState.Completed);
            (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Should().Be(TaskState.Done);
        }

        Directory.Exists(worktree.Path).Should().BeFalse("the worktree is removed whether or not the promotion has answered");
        TryGit(repoPath, $"rev-parse --verify refs/heads/{worktree.Branch}").ExitCode.Should().NotBe(0);
        TryGit(originPath, $"rev-parse --verify refs/heads/{worktree.Branch}").ExitCode.Should().NotBe(0);

        await WaitForAsync(() => executor.Spawns.Count == 1, cts.Token);
        executor.Spawns.Single().TaskId.Should().Be(taskId);
        executor.Spawns.Single().RunId.Should().Be(runId);

        promotions.Dispose();
        await promotions.WhenIdleAsync().WaitAsync(cts.Token);
    }

    [Fact]
    public async Task A_merge_of_a_task_holding_a_note_promotes_it_after_closeout_has_finished()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);
        await DrainPriorSweepStateAsync(store, node, cts.Token);
        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);
        Guid noteId = await AddNoteForPromotionAsync(store, node, taskId, runId, "Force the board projection to rebuild before asserting on it.", cts.Token);

        FakeProcessManager processes = new();
        AnswersWith executor = new($"KEEP {DomainId.Short(noteId)}: Force the board projection to rebuild before asserting on it.");
        NotePromotionSessions promotions = NewPromotions(store, node, executor, processes);
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(2) },
        };

        await NewEngine(store, node, inspector, worktrees, notePromotions: promotions).PollOnceAsync(cts.Token);
        await promotions.WhenIdleAsync().WaitAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.NotePromotion!.Outcome.Should().Be(Hall9k.Domain.Features.Tasks.Notes.NotePromotionOutcome.Kept);
        task.NotePromotion.RunId.Should().Be(runId);
        Guid lessonId = task.NotePromotion.Decisions.Single().LessonId!.Value;
        (await query.LoadAsync<Hall9k.Domain.Features.Learning.LearningDetails>(lessonId, cts.Token))!.PromotedFromNote
            .Should().Be(noteId);
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(RunState.Completed);
    }

    /// <summary>
    /// Every merged path goes through <c>CompleteCloseoutAsync</c>, so the one call that starts the
    /// promotion sits there: after the card is told and before the kept-worktree and preserved-workspace
    /// early returns, which would otherwise skip it. Read as text because the property is a position.
    /// </summary>
    [Fact]
    public void The_promotion_is_started_by_one_call_after_the_card_is_told_and_before_the_early_returns()
    {
        string source = File.ReadAllText(Path.Combine(
            Hall9k.Tests.Cli.PublishTestSupport.FindRepositoryRoot(), "src", "Hall9k.Daemon", "Closeout", "CloseoutEngine.cs"));

        System.Text.RegularExpressions.Regex.Matches(source, @"notePromotions\??\.Start\(").Should().ContainSingle();
        int told = source.IndexOf("await TellTheCardAsync(run.TaskId, project, task, cancellationToken);", StringComparison.Ordinal);
        int start = source.IndexOf("notePromotions?.Start(", StringComparison.Ordinal);
        int keptReturn = source.IndexOf("if (keptWorktreePath is not null)", start, StringComparison.Ordinal);
        int preserved = source.IndexOf("if (preserveWorkspaceOnCaptureFailure)", start, StringComparison.Ordinal);
        told.Should().BeGreaterThan(0);
        start.Should().BeGreaterThan(told);
        keptReturn.Should().BeGreaterThan(start);
        preserved.Should().BeGreaterThan(start);
    }

    private NotePromotionSessions NewPromotions(
        DocumentStore store, NodeContext node, IExecutor executor, FakeProcessManager processes) =>
        new(store, node, executor, processes, Options.Create(new DaemonOptions { NotePromotionTimeout = TimeSpan.FromMinutes(5) }),
            NullLogger<NotePromotionSessions>.Instance);

    /// <summary>Records a note on the task as the merged run's own dispatched agent would have.</summary>
    private static async Task<Guid> AddNoteForPromotionAsync(
        DocumentStore store, NodeContext node, Guid taskId, Guid runId, string text, CancellationToken cancellationToken)
    {
        Guid noteId = DomainId.New();
        await using IDocumentSession session = store.LightweightSession();
        StreamAction stream = session.Events.Append(taskId, new TaskEvents.TaskNoteRecorded(
            taskId, noteId, text, new RecordedProvenance(node.OwnerId, runId, taskId, HumanAttendance.Unattended),
            Hall9k.Domain.Features.Tasks.Notes.TaskNoteSource.ClosingBlock, Now));
        Hall9k.Domain.Infrastructure.Persistence.EventRecordingNode.StampAtAppend(stream, node.NodeId);
        await session.SaveChangesAsync(cancellationToken);
        return noteId;
    }

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(20, cancellationToken);
        }
    }

    /// <summary>A promotion session that starts and never writes a result.</summary>
    private sealed class NeverAnswers(FakeProcessManager processes) : IExecutor
    {
        private readonly object _gate = new();
        private readonly List<AgentSpawnRequest> _spawns = [];

        public IReadOnlyList<AgentSpawnRequest> Spawns
        {
            get { lock (_gate) { return [.. _spawns]; } }
        }

        public Task<SpawnedAgent> SpawnAsync(AgentSpawnRequest request, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                _spawns.Add(request);
            }

            processes.MarkAlive(9300);
            return Task.FromResult(new SpawnedAgent(9300, Now));
        }
    }

    /// <summary>A promotion session that answers at once with a fixed result.</summary>
    private sealed class AnswersWith(string summary) : IExecutor
    {
        private readonly object _gate = new();
        private readonly List<AgentSpawnRequest> _spawns = [];

        public IReadOnlyList<AgentSpawnRequest> Spawns
        {
            get { lock (_gate) { return [.. _spawns]; } }
        }

        public async Task<SpawnedAgent> SpawnAsync(AgentSpawnRequest request, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                _spawns.Add(request);
            }

            Directory.CreateDirectory(request.RunDirectory);
            string line = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["type"] = "result",
                ["subtype"] = "success",
                ["is_error"] = false,
                ["usage"] = new Dictionary<string, long> { ["input_tokens"] = 10, ["output_tokens"] = 20 },
                ["result"] = summary,
            });
            await File.WriteAllTextAsync(
                RunPaths.SessionStreamFile(request.RunDirectory, request.SessionArtifactName!), line + "\n", cancellationToken);
            return new SpawnedAgent(9400, Now);
        }
    }

    private async Task<(DocumentStore Store, NodeContext Node, GitWorktreeManager Worktrees, string OriginPath, string RepoPath)>
        SetUpAsync(CancellationToken cancellationToken)
    {
        DocumentStore store = postgres.Store;
        NodeContext node = await NodeBootstrapSeed.NewNodeAsync(store, cancellationToken);

        Directory.CreateDirectory(_root);
        string originPath = Path.Combine(_root, $"origin-{Guid.NewGuid():N}.git");
        string repoPath = Path.Combine(_root, $"repo-{Guid.NewGuid():N}");
        Git(_root, $"init --bare -b main \"{originPath}\"");
        Git(_root, $"clone \"{originPath}\" \"{repoPath}\"");
        File.WriteAllText(Path.Combine(repoPath, "README.md"), "# closeout test\n");
        Git(repoPath, "add -A");
        Git(repoPath, "-c user.name=Test -c user.email=t@t commit -qm init");
        Git(repoPath, "push -q origin main");

        return (store, node, new GitWorktreeManager(NullLogger<GitWorktreeManager>.Instance), originPath, repoPath);
    }

    /// <summary>
    /// A task at the top of the closeout phase: done with a PR, its run AwaitingReview,
    /// the branch pushed, the worktree retained. priorAutomaticReopens seeds already-spent
    /// budget (each one is a full automatic reopen → claim → complete cycle on the stream).
    /// </summary>
    private static async Task<(Guid TaskId, Guid RunId, Worktree Worktree)> SeedAwaitingReviewAsync(
        DocumentStore store,
        NodeContext node,
        GitWorktreeManager worktrees,
        string repoPath,
        CancellationToken cancellationToken,
        int priorAutomaticReopens = 0,
        bool asFollowUp = false,
        ExternalReference? externalReference = null,
        string? priorObstructionKey = null,
        string? priorObstructionSummary = null,
        PreApprovalMode? preApproval = null,
        Guid? existingProjectId = null,
        string? closeLinkedIssueOverride = null,
        string? rawCloseLinkedIssueOverride = null,
        ExternalReference? secondaryExternalReference = null)
    {
        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();
        Guid ownerId = node.OwnerId;
        Guid projectId = existingProjectId ?? DomainId.New();

        Worktree worktree = await worktrees.CreateAsync(
            new WorktreeRequest(repoPath, "main", taskId, DomainId.New(), "Close me out", BranchNameTemplate.Default, ExternalReference: null), cancellationToken);
        File.WriteAllText(Path.Combine(worktree.Path, "WORK.md"), "agent output\n");
        Git(worktree.Path, "add -A");
        Git(worktree.Path, "-c user.name=Test -c user.email=t@t commit -qm work");
        Git(worktree.Path, $"push -q origin {worktree.Branch}");

        await using IDocumentSession session = store.LightweightSession();

        // TaskSeed.Start's own Publish carries no close-linked-issue override, so a test needing
        // one builds the same three-event lifecycle by hand rather than widening a helper every
        // other integration test in this repo also calls. rawCloseLinkedIssueOverride is the
        // narrower sibling of closeLinkedIssueOverride: it patches the recorded value in after
        // TaskDecider.Publish runs, the only way to put a value ParseOverride would refuse on the
        // stream at all — the same shape a newer build or a hand-edited stream could leave behind.
        Hall9k.Domain.Features.Tasks.Events.TaskAdded added = TaskDecider.Add(
            taskId, projectId, "Close me out", ["merged"], TaskType.Chore, null, null,
            externalReference, Now, ownerId, secondaryExternalReference: secondaryExternalReference);
        (TaskAggregate task, object[] lifecycle) = rawCloseLinkedIssueOverride is not null
            ? StartWithRawCloseLinkedIssueOverride(added, ownerId, Now, rawCloseLinkedIssueOverride)
            : closeLinkedIssueOverride is null
                ? TaskSeed.Start(added, ownerId, Now)
                : StartWithCloseLinkedIssueOverride(added, ownerId, Now, closeLinkedIssueOverride);
        List<object> taskEvents = [.. lifecycle];

        if (preApproval is not null)
        {
            Hall9k.Domain.Features.Tasks.Events.TaskPreApprovedSet set =
                TaskDecider.SetPreApproved(task, preApproval, Now, ownerId, taskClosedOut: false);
            task.Apply(set);
            taskEvents.Add(set);
        }

        Hall9k.Domain.Features.Tasks.Events.TaskClaimed claimed =
            TaskDecider.Claim(task, node.NodeId, ownerId, DomainId.New(), Now);
        task.Apply(claimed);
        taskEvents.Add(claimed);
        Hall9k.Domain.Features.Tasks.Events.TaskCompleted completed =
            TaskDecider.Complete(task, task.CurrentRunId!.Value, PullRequestUrl, Now);
        task.Apply(completed);
        taskEvents.Add(completed);

        // Each reopen retires the run that held the pull request and claims a follow-up onto
        // the same branch — the ordinary shape since decision #22, and the shape the composed
        // handoff is about, so the superseded runs get real streams rather than bare ids.
        List<Guid> superseded = [];
        for (int i = 0; i < priorAutomaticReopens; i++)
        {
            superseded.Add(task.CurrentRunId!.Value);
            Hall9k.Domain.Features.Tasks.Events.TaskReopened reopened = TaskDecider.Reopen(
                task, task.CurrentRunId!.Value, worktree.Branch,
                "CI checks failing.", FollowUpKind.FailingChecks, automatic: true, Now, ownerId,
                obstructionKey: priorObstructionKey,
                obstructionSummary: priorObstructionSummary ?? priorObstructionKey);
            task.Apply(reopened);
            taskEvents.Add(reopened);
            Hall9k.Domain.Features.Tasks.Events.TaskClaimed reclaimed =
                TaskDecider.Claim(task, node.NodeId, ownerId, DomainId.New(), Now);
            task.Apply(reclaimed);
            taskEvents.Add(reclaimed);
            Hall9k.Domain.Features.Tasks.Events.TaskCompleted recompleted =
                TaskDecider.Complete(task, task.CurrentRunId!.Value, PullRequestUrl, Now);
            task.Apply(recompleted);
            taskEvents.Add(recompleted);
        }

        // The run under watch is the task's current run — rewrite the last claim's run id.
        Guid lastClaimRunId = task.CurrentRunId!.Value;
        session.Events.StartStream<TaskAggregate>(taskId, [.. taskEvents]);

        for (int i = 0; i < superseded.Count; i++)
        {
            // Dispatched strictly before the run under watch, so composition order is the
            // dispatch order it claims to be rather than an accident of id generation.
            DateTimeOffset dispatchedAt = Now.AddMinutes(-10 * (superseded.Count - i));
            session.Events.StartStream<RunAggregate>(superseded[i],
                new RunDispatched(superseded[i], taskId, node.NodeId, ownerId, i + 1, DomainId.New(),
                    worktree.Path, worktree.Branch, ExecutorMode.Subscription, dispatchedAt),
                new AgentSessionCompleted(superseded[i], dispatchedAt),
                new VerificationPassed(superseded[i], dispatchedAt),
                new PullRequestOpened(superseded[i], PullRequestUrl, 7, dispatchedAt),
                new RunSuperseded(superseded[i], i + 2, dispatchedAt));
        }

        session.Events.StartStream<RunAggregate>(lastClaimRunId,
            new RunDispatched(lastClaimRunId, taskId, node.NodeId, ownerId, task.LeaseGeneration, DomainId.New(),
                worktree.Path, worktree.Branch, ExecutorMode.Subscription, Now, IsFollowUp: asFollowUp),
            new AgentSessionCompleted(lastClaimRunId, Now),
            new VerificationPassed(lastClaimRunId, Now),
            new PullRequestOpened(lastClaimRunId, PullRequestUrl, 7, Now));

        // A caller passing existingProjectId already registered that project — a second linked
        // task joining the same one for the when-all-tasks-close tests below — so registering it
        // again here would start a second event on a stream that already exists.
        if (existingProjectId is null)
        {
            var registered = Hall9k.Domain.Features.Project.Handlers.ProjectDecider.Register(
                projectId, ownerId, DomainId.New(), $"closeout-{taskId:N}", repoPath, null, "main", Now);
            session.Events.StartStream<Hall9k.Domain.Features.Project.ProjectAggregate>(registered.Id, registered);
        }

        await session.SaveChangesAsync(cancellationToken);
        return (taskId, lastClaimRunId, worktree);
    }

    /// <summary>
    /// <see cref="TaskSeed.Start"/>'s own three-event lifecycle (Add, Publish, Assign), with a
    /// close-linked-issue override recorded at the Publish step — the one thing that shared
    /// helper has no parameter for, since publishing pre-approved or with a review-stage override
    /// are the only Publish-time facts any existing seed needed before this task.
    /// </summary>
    private static (TaskAggregate Task, object[] Events) StartWithCloseLinkedIssueOverride(
        Hall9k.Domain.Features.Tasks.Events.TaskAdded added, Guid ownerId, DateTimeOffset at, string closeLinkedIssueOverride)
    {
        TaskAggregate task = new();
        task.Apply(added);

        Hall9k.Domain.Features.Tasks.Events.TaskPublished published = TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, at, ownerId,
            closeLinkedIssue: Optional<string?>.Of(closeLinkedIssueOverride));
        task.Apply(published);

        Hall9k.Domain.Features.Tasks.Events.TaskAssigned assigned = TaskDecider.Assign(
            task, ownerId, TaskDependencyGraph.Empty.Resolve(task.BlockedBy), at, ownerId);
        task.Apply(assigned);

        return (task, [added, published, assigned]);
    }

    /// <summary>
    /// <see cref="StartWithCloseLinkedIssueOverride"/>'s unchecked twin: records a
    /// close-linked-issue value <see cref="CloseLinkedIssueRule.ParseOverride"/> would refuse
    /// outright — <see cref="TaskDecider.Publish"/> has no way to produce this, so the event is
    /// patched after the fact with the raw implicit string conversion <see cref="CloseLinkedIssueRule"/>
    /// exposes for reading whatever a stream actually carries, the same shape a newer build or a
    /// hand-edited stream could leave behind (<see cref="CloseLinkedIssueRule.Unknown"/>'s own contract).
    /// </summary>
    private static (TaskAggregate Task, object[] Events) StartWithRawCloseLinkedIssueOverride(
        Hall9k.Domain.Features.Tasks.Events.TaskAdded added, Guid ownerId, DateTimeOffset at, string rawCloseLinkedIssueValue)
    {
        TaskAggregate task = new();
        task.Apply(added);

        Hall9k.Domain.Features.Tasks.Events.TaskPublished published = TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, at, ownerId) with
        {
            CloseLinkedIssue = Optional<CloseLinkedIssueRule?>.Of((CloseLinkedIssueRule)rawCloseLinkedIssueValue),
        };
        task.Apply(published);

        Hall9k.Domain.Features.Tasks.Events.TaskAssigned assigned = TaskDecider.Assign(
            task, ownerId, TaskDependencyGraph.Empty.Resolve(task.BlockedBy), at, ownerId);
        task.Apply(assigned);

        return (task, [added, published, assigned]);
    }

    /// <summary>
    /// A second task linked to the same issue as a first, left Queued — assigned but never
    /// claimed or run — so the when-all-tasks-close tests below can seed a sibling that is
    /// "linked but not yet closed out" without giving it a pull request of its own until the
    /// test is ready to merge it (<see cref="ClaimCompleteAndOpenPullRequestAsync"/>).
    /// </summary>
    private static async Task<Guid> SeedLinkedButNotStartedTaskAsync(
        DocumentStore store,
        Guid existingProjectId,
        Guid ownerId,
        ExternalReference externalReference,
        CancellationToken cancellationToken,
        string? closeLinkedIssueOverride = null)
    {
        Guid taskId = DomainId.New();
        Hall9k.Domain.Features.Tasks.Events.TaskAdded added = TaskDecider.Add(
            taskId, existingProjectId, "A second task on the same issue", ["merged"], TaskType.Chore, null, null,
            externalReference, Now, ownerId);
        (_, object[] lifecycle) = closeLinkedIssueOverride is null
            ? TaskSeed.Start(added, ownerId, Now)
            : StartWithCloseLinkedIssueOverride(added, ownerId, Now, closeLinkedIssueOverride);

        await using IDocumentSession session = store.LightweightSession();
        session.Events.StartStream<TaskAggregate>(taskId, lifecycle);
        await session.SaveChangesAsync(cancellationToken);
        return taskId;
    }

    /// <summary>
    /// Grows an already-Queued task (<see cref="SeedLinkedButNotStartedTaskAsync"/>) into one
    /// whose pull request is open and awaiting review — the tail of
    /// <see cref="SeedAwaitingReviewAsync"/>, run on demand rather than at seed time, so a
    /// when-all-tasks-close test can control exactly when a sibling starts competing for "am I
    /// the last one" rather than having every linked task race to AwaitingReview together.
    /// </summary>
    private static async Task<Guid> ClaimCompleteAndOpenPullRequestAsync(
        DocumentStore store, NodeContext node, GitWorktreeManager worktrees, string repoPath, Guid taskId, CancellationToken cancellationToken)
    {
        Worktree worktree = await worktrees.CreateAsync(
            new WorktreeRequest(repoPath, "main", taskId, DomainId.New(), "second task", BranchNameTemplate.Default, ExternalReference: null),
            cancellationToken);
        File.WriteAllText(Path.Combine(worktree.Path, "WORK2.md"), "agent output\n");
        Git(worktree.Path, "add -A");
        Git(worktree.Path, "-c user.name=Test -c user.email=t@t commit -qm work2");
        Git(worktree.Path, $"push -q origin {worktree.Branch}");

        await using IDocumentSession session = store.LightweightSession();
        StreamState fence = (await session.Events.FetchStreamStateAsync(taskId, cancellationToken))!;
        TaskAggregate task = (await session.Events.AggregateStreamAsync<TaskAggregate>(
            taskId, version: fence.Version, token: cancellationToken))!;

        Hall9k.Domain.Features.Tasks.Events.TaskClaimed claimed =
            TaskDecider.Claim(task, node.NodeId, node.OwnerId, DomainId.New(), Now);
        task.Apply(claimed);
        Hall9k.Domain.Features.Tasks.Events.TaskCompleted completed =
            TaskDecider.Complete(task, task.CurrentRunId!.Value, PullRequestUrl, Now);
        task.Apply(completed);
        session.Events.Append(taskId, expectedVersion: fence.Version + 2, claimed, completed);

        Guid runId = task.CurrentRunId!.Value;
        session.Events.StartStream<RunAggregate>(runId,
            new RunDispatched(runId, taskId, node.NodeId, node.OwnerId, task.LeaseGeneration, DomainId.New(),
                worktree.Path, worktree.Branch, ExecutorMode.Subscription, Now),
            new AgentSessionCompleted(runId, Now),
            new VerificationPassed(runId, Now),
            new PullRequestOpened(runId, PullRequestUrl, 7, Now));

        await session.SaveChangesAsync(cancellationToken);
        return runId;
    }

    /// <summary>
    /// A gh fake shaped for the closeout-time GitHub issue reads and writes this feature adds
    /// (task: a task's linked GitHub issue is closed at true closeout under a configurable
    /// rule): <c>gh issue view --json state,labels</c> answers with the state and labels this
    /// test declares, and every other call (the merge comment, the close) succeeds with nothing
    /// to parse — the same "answer the read, succeed the write" shape <see cref="JiraRequesterFor"/>
    /// gives the Jira side.
    /// </summary>
    private static RecordingProcessRunner GitHubCloseoutRunner(bool isOpen, params string[] labels)
    {
        string labelsJson = string.Join(",", labels.Select(label => $$"""{"name":"{{label}}"}"""));
        string stateJson = $$"""{"state":"{{(isOpen ? "OPEN" : "CLOSED")}}","labels":[{{labelsJson}}]}""";
        return new RecordingProcessRunner(arguments => arguments.Contains("view")
            ? new ProcessResult(0, stateJson, string.Empty)
            : new ProcessResult(0, string.Empty, string.Empty));
    }

    /// <summary>
    /// The same shape as <see cref="SeedAwaitingReviewAsync"/>, but claimed deliberately
    /// (<c>h9k task start --acknowledge-unmet-dependencies</c>) behind a blocker that never
    /// closes out, then completed anyway — the exact fact pattern
    /// <c>Reopen_of_a_deliberately_claimed_blocked_task_that_completed_returns_to_blocked_not_queued</c>
    /// covers at the aggregate level, seeded here so the closeout monitor can be exercised
    /// against it end to end.
    /// </summary>
    private static async Task<(Guid TaskId, Guid RunId, Worktree Worktree, Guid BlockerId)> SeedAwaitingReviewWithUnmetDependencyAsync(
        DocumentStore store,
        NodeContext node,
        GitWorktreeManager worktrees,
        string repoPath,
        CancellationToken cancellationToken)
    {
        Guid taskId = DomainId.New();
        Guid ownerId = node.OwnerId;
        Guid projectId = DomainId.New();
        Guid blockerId = DomainId.New();

        Worktree worktree = await worktrees.CreateAsync(
            new WorktreeRequest(repoPath, "main", taskId, DomainId.New(), "Close me out", BranchNameTemplate.Default, ExternalReference: null), cancellationToken);
        File.WriteAllText(Path.Combine(worktree.Path, "WORK.md"), "agent output\n");
        Git(worktree.Path, "add -A");
        Git(worktree.Path, "-c user.name=Test -c user.email=t@t commit -qm work");
        Git(worktree.Path, $"push -q origin {worktree.Branch}");

        await using IDocumentSession session = store.LightweightSession();

        TaskDependency blocker = new(
            blockerId, "A blocker still running", TaskState.Claimed, IsClosedOut: false,
            CurrentRunState: null, PullRequestUrl: null, TaskType.Chore, []);
        TaskDependencyGraph graph = new([blocker]);

        Hall9k.Domain.Features.Tasks.Events.TaskAdded added = TaskDecider.Add(
            taskId, projectId, "Close me out", ["merged"], TaskType.Chore, null, null,
            externalReference: null, Now, ownerId, blockedBy: [blockerId]);
        (TaskAggregate task, object[] lifecycle) = TaskSeed.Start(added, ownerId, Now, graph);
        List<object> taskEvents = [.. lifecycle];

        Hall9k.Domain.Features.Tasks.Events.TaskClaimed claimed =
            TaskDecider.ClaimDeliberately(task, ownerId, DomainId.New(), Now, dependencyOverrideAcknowledged: true);
        task.Apply(claimed);
        taskEvents.Add(claimed);
        Hall9k.Domain.Features.Tasks.Events.TaskCompleted completed =
            TaskDecider.Complete(task, task.CurrentRunId!.Value, PullRequestUrl, Now);
        task.Apply(completed);
        taskEvents.Add(completed);

        task.UnmetDependencies.Should().ContainSingle().Which.Should().Be(blockerId,
            "the seed's whole point is a task that reached Done with a dependency still open");

        Guid lastClaimRunId = task.CurrentRunId!.Value;
        session.Events.StartStream<TaskAggregate>(taskId, [.. taskEvents]);

        session.Events.StartStream<RunAggregate>(lastClaimRunId,
            new RunDispatched(lastClaimRunId, taskId, node.NodeId, ownerId, task.LeaseGeneration, DomainId.New(),
                worktree.Path, worktree.Branch, ExecutorMode.Subscription, Now),
            new AgentSessionCompleted(lastClaimRunId, Now),
            new VerificationPassed(lastClaimRunId, Now),
            new PullRequestOpened(lastClaimRunId, PullRequestUrl, 7, Now));

        var registered = Hall9k.Domain.Features.Project.Handlers.ProjectDecider.Register(
            projectId, ownerId, DomainId.New(), $"closeout-{taskId:N}", repoPath, null, "main", Now);
        session.Events.StartStream<Hall9k.Domain.Features.Project.ProjectAggregate>(registered.Id, registered);

        await session.SaveChangesAsync(cancellationToken);
        return (taskId, lastClaimRunId, worktree, blockerId);
    }

    /// <summary>
    /// The same shape <see cref="SeedAwaitingReviewAsync"/> leaves behind, except the original
    /// claim (idea 202383dc, A3b) named a different, foreign node as holder rather than this
    /// test's own seeded <paramref name="node"/> — <see cref="TaskAggregate.HolderNodeId"/> stays
    /// that foreign id even though the run itself dispatched under this node (a real
    /// <c>DispatchEngine</c> claim never produces that combination; this manufactures the end
    /// state directly, the same way <see cref="SeedAwaitingReviewWithUnmetDependencyAsync"/>
    /// manufactures a Blocked-with-CurrentRunId-preserved task no ordinary decider call reaches
    /// either) so the gate has something concrete to skip.
    /// </summary>
    private static async Task<(Guid TaskId, Guid RunId, Guid ForeignHolderNodeId)> SeedAwaitingReviewHeldByForeignNodeAsync(
        DocumentStore store, NodeContext node, GitWorktreeManager worktrees, string repoPath, CancellationToken cancellationToken)
    {
        Guid taskId = DomainId.New();
        Guid ownerId = node.OwnerId;
        Guid projectId = DomainId.New();
        Guid foreignNodeId = DomainId.New();

        Worktree worktree = await worktrees.CreateAsync(
            new WorktreeRequest(repoPath, "main", taskId, DomainId.New(), "Close me out", BranchNameTemplate.Default, ExternalReference: null), cancellationToken);
        File.WriteAllText(Path.Combine(worktree.Path, "WORK.md"), "agent output\n");
        Git(worktree.Path, "add -A");
        Git(worktree.Path, "-c user.name=Test -c user.email=t@t commit -qm work");
        Git(worktree.Path, $"push -q origin {worktree.Branch}");

        await using IDocumentSession session = store.LightweightSession();

        Hall9k.Domain.Features.Tasks.Events.TaskAdded added = TaskDecider.Add(
            taskId, projectId, "Close me out", ["merged"], TaskType.Chore, null, null, null, Now, ownerId);
        (TaskAggregate task, object[] lifecycle) = TaskSeed.Start(added, ownerId, Now);
        List<object> taskEvents = [.. lifecycle];

        Hall9k.Domain.Features.Tasks.Events.TaskClaimed claimed =
            TaskDecider.Claim(task, foreignNodeId, ownerId, DomainId.New(), Now, "owner-b-fingerprint");
        task.Apply(claimed);
        taskEvents.Add(claimed);
        Hall9k.Domain.Features.Tasks.Events.TaskCompleted completed =
            TaskDecider.Complete(task, task.CurrentRunId!.Value, PullRequestUrl, Now);
        task.Apply(completed);
        taskEvents.Add(completed);

        Guid runId = task.CurrentRunId!.Value;
        session.Events.StartStream<TaskAggregate>(taskId, [.. taskEvents]);
        session.Events.StartStream<RunAggregate>(runId,
            new RunDispatched(runId, taskId, node.NodeId, ownerId, task.LeaseGeneration, DomainId.New(),
                worktree.Path, worktree.Branch, ExecutorMode.Subscription, Now),
            new AgentSessionCompleted(runId, Now),
            new VerificationPassed(runId, Now),
            new PullRequestOpened(runId, PullRequestUrl, 7, Now));

        var registered = Hall9k.Domain.Features.Project.Handlers.ProjectDecider.Register(
            projectId, ownerId, DomainId.New(), $"closeout-{taskId:N}", repoPath, null, "main", Now);
        session.Events.StartStream<Hall9k.Domain.Features.Project.ProjectAggregate>(registered.Id, registered);

        await session.SaveChangesAsync(cancellationToken);
        return (taskId, runId, foreignNodeId);
    }

    /// <summary>
    /// The shape a real cross-node handoff actually produces, unlike
    /// <see cref="SeedAwaitingReviewHeldByForeignNodeAsync"/>, which manufactures HolderNodeId and
    /// CurrentRunId disagreeing with each other by construction (that method's own doc comment says
    /// so). This one dispatches a genuine local run, reopens it the ordinary way
    /// (<see cref="TaskDecider.Reopen"/>), releases this node's own ledger holder the same shape the
    /// platform's own handoff path always gives it (<see cref="TaskDecider.Requeue"/>'s own sibling
    /// event, <see cref="TaskDecider.ReleaseHolder"/> — a lease expiring on the now-Queued task,
    /// say), and only then lets a different node claim the follow-up. <c>Apply(TaskClaimed)</c>
    /// writes <see cref="TaskAggregate.HolderNodeId"/> and <see cref="TaskAggregate.CurrentRunId"/>
    /// from that one event together, so the resulting <c>CurrentRunId</c> names the foreign node's
    /// own follow-up run — never the original run this node's own sweep still watches, exactly the
    /// disagreement a real handoff leaves behind.
    /// </summary>
    private static async Task<(Guid TaskId, Guid OriginalRunId, Guid ForeignHolderNodeId)> SeedAwaitingReviewSupersededByForeignFollowUpClaimAsync(
        DocumentStore store, NodeContext node, GitWorktreeManager worktrees, string repoPath, CancellationToken cancellationToken)
    {
        Guid taskId = DomainId.New();
        Guid ownerId = node.OwnerId;
        Guid projectId = DomainId.New();
        Guid foreignNodeId = DomainId.New();

        Worktree worktree = await worktrees.CreateAsync(
            new WorktreeRequest(repoPath, "main", taskId, DomainId.New(), "Close me out", BranchNameTemplate.Default, ExternalReference: null), cancellationToken);
        File.WriteAllText(Path.Combine(worktree.Path, "WORK.md"), "agent output\n");
        Git(worktree.Path, "add -A");
        Git(worktree.Path, "-c user.name=Test -c user.email=t@t commit -qm work");
        Git(worktree.Path, $"push -q origin {worktree.Branch}");

        await using IDocumentSession session = store.LightweightSession();

        Hall9k.Domain.Features.Tasks.Events.TaskAdded added = TaskDecider.Add(
            taskId, projectId, "Close me out", ["merged"], TaskType.Chore, null, null, null, Now, ownerId);
        (TaskAggregate task, object[] lifecycle) = TaskSeed.Start(added, ownerId, Now);
        List<object> taskEvents = [.. lifecycle];

        Hall9k.Domain.Features.Tasks.Events.TaskClaimed claimed =
            TaskDecider.Claim(task, node.NodeId, ownerId, DomainId.New(), Now);
        task.Apply(claimed);
        taskEvents.Add(claimed);
        Guid originalRunId = task.CurrentRunId!.Value;
        int originalLeaseGeneration = task.LeaseGeneration;

        Hall9k.Domain.Features.Tasks.Events.TaskCompleted completed =
            TaskDecider.Complete(task, originalRunId, PullRequestUrl, Now);
        task.Apply(completed);
        taskEvents.Add(completed);

        Hall9k.Domain.Features.Tasks.Events.TaskReopened reopened = TaskDecider.Reopen(
            task, originalRunId, worktree.Branch, "CI checks failing.", FollowUpKind.FailingChecks,
            automatic: true, Now, ownerId);
        task.Apply(reopened);
        taskEvents.Add(reopened);

        Hall9k.Domain.Features.Tasks.Events.TaskHolderReleased released = TaskDecider.ReleaseHolder(task, Now);
        task.Apply(released);
        taskEvents.Add(released);

        Hall9k.Domain.Features.Tasks.Events.TaskClaimed foreignClaimed =
            TaskDecider.Claim(task, foreignNodeId, ownerId, DomainId.New(), Now, "owner-b-fingerprint");
        task.Apply(foreignClaimed);
        taskEvents.Add(foreignClaimed);

        session.Events.StartStream<TaskAggregate>(taskId, [.. taskEvents]);
        session.Events.StartStream<RunAggregate>(originalRunId,
            new RunDispatched(originalRunId, taskId, node.NodeId, ownerId, originalLeaseGeneration, DomainId.New(),
                worktree.Path, worktree.Branch, ExecutorMode.Subscription, Now),
            new AgentSessionCompleted(originalRunId, Now),
            new VerificationPassed(originalRunId, Now),
            new PullRequestOpened(originalRunId, PullRequestUrl, 7, Now));

        var registered = Hall9k.Domain.Features.Project.Handlers.ProjectDecider.Register(
            projectId, ownerId, DomainId.New(), $"closeout-{taskId:N}", repoPath, null, "main", Now);
        session.Events.StartStream<Hall9k.Domain.Features.Project.ProjectAggregate>(registered.Id, registered);

        await session.SaveChangesAsync(cancellationToken);
        return (taskId, originalRunId, foreignNodeId);
    }

    /// <summary>
    /// A registered Jira connection with a site, the same shape <c>TrackerAssignmentTests</c>
    /// seeds: <c>TellJiraAsync</c> now refuses to comment a merged pull request on a card at all
    /// without one (independent pre-PR review, adversarial lens, cycle 3), the same guard every
    /// other Jira write surface already holds to, so every test exercising that comment needs one
    /// registered first.
    /// <para>
    /// Once per database, not once per test: every test in this class shares the fixture's
    /// Postgres, and a second registered Jira connection is a state the connector refuses on
    /// purpose (nothing says which account a project uses) — which would make these tests assert
    /// the refusal rather than the comment.
    /// </para>
    /// </summary>
    private static async Task SeedJiraConnectionAsync(DocumentStore store, Guid ownerId, CancellationToken cancellationToken)
    {
        await using IDocumentSession session = store.LightweightSession();
        if (await WorkItemConnections.FindJiraConnectionAsync(session, cancellationToken) is not null)
        {
            return;
        }

        Guid connectionId = DomainId.New();
        session.Events.StartStream<ConnectionAggregate>(connectionId, ConnectionDecider.Register(
            connectionId, ownerId, WorkItemProvider.Jira, "brian@hallmanac.com",
            CredentialReference.EnvironmentVariable(JiraTokenVariable), Now, new Uri("https://hall9k.atlassian.net")));
        await session.SaveChangesAsync(cancellationToken);
    }

    private CloseoutEngine NewEngine(
        DocumentStore store,
        NodeContext node,
        IPullRequestInspector inspector,
        IWorktreeManager worktrees,
        int maxReviewRerequests = 2,
        RecordingProcessRunner? github = null,
        RecordingJiraRequester? jira = null,
        int maxAutomaticCloseoutRuns = 2,
        int maxCloseoutLapsPerObstruction = 2,
        int maxMechanicalResolutionAttempts = 3,
        TimeSpan? copilotReviewSettleWindow = null,
        TimeSpan? checksRegistrationSettleWindow = null,
        ILogger<CloseoutEngine>? logger = null,
        NotePromotionSessions? notePromotions = null) =>
        new(store, node, new DaemonConnection(postgres.ConnectionString), inspector, worktrees,
            new StackedParentWatch(worktrees, new NoOpRemoteParentReader(), NullLogger<StackedParentWatch>.Instance),
            (github ?? RecordingProcessRunner.Succeeding(string.Empty)).Runner,
            (jira ?? RecordingJiraRequester.Succeeding(200, "{}")).Requester,
            Options.Create(new DaemonOptions
            {
                MaxAutomaticCloseoutRuns = maxAutomaticCloseoutRuns,
                MaxCloseoutLapsPerObstruction = maxCloseoutLapsPerObstruction,
                MaxReviewRerequestsAfterFixes = maxReviewRerequests,
                MaxMechanicalResolutionAttempts = maxMechanicalResolutionAttempts,
                CopilotReviewSettleWindow = copilotReviewSettleWindow ?? TimeSpan.FromHours(24),
                ChecksRegistrationSettleWindow = checksRegistrationSettleWindow ?? TimeSpan.FromMinutes(15),
            }),
            logger ?? NullLogger<CloseoutEngine>.Instance,
            notePromotions: notePromotions);

    /// <summary>
    /// A Jira fake whose GET calls (the write's own mandatory read-back verification) answer with
    /// the card this test cares about, and whose every other call (a create, an update, a comment)
    /// answers success with nothing to parse — the same JSON-shape distinction
    /// <see cref="JiraWriteExecutor"/> itself makes between a write and its own read-back.
    /// </summary>
    private static RecordingJiraRequester JiraRequesterFor(string key) => RecordingJiraRequester.RespondingTo(
        request => new JiraResponse(
            request.Method == HttpMethod.Get ? 200 : 201,
            request.Method == HttpMethod.Get ? $$"""{"key":"{{key}}"}""" : "{}"));

    /// <summary>
    /// Leaves the watch set as the test found it. One node and one database back this whole
    /// class, and CloseoutEngine sweeps every watched run the node owns, so a run left
    /// AwaitingReview on a Done task is inspected by every later test's sweep — one test's
    /// leftovers become another's tally. Tests whose run legitimately stays watched retire it
    /// here, exactly as a real follow-up dispatch would.
    /// </summary>
    private static async Task RetireWatchAsync(DocumentStore store, Guid runId, CancellationToken cancellationToken)
    {
        await using IDocumentSession session = store.LightweightSession();
        session.Events.Append(runId, new RunSuperseded(runId, 99, Now));
        await session.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// The missing-run-record twin of <see cref="RetireWatchAsync"/>: there is no run stream to
    /// append a retirement onto, so instead the task itself is moved off Done — a reopen (as a
    /// real <c>h9k pr resolve</c> would do) clears CurrentRunId and drops it out of
    /// <see cref="TasksWithMissingRunRecordsAsync"/>'s own Done-state filter.
    /// </summary>
    private static async Task RetireMissingRunTaskAsync(
        DocumentStore store, Guid taskId, Guid ownerId, CancellationToken cancellationToken)
    {
        await using IDocumentSession session = store.LightweightSession();
        StreamState fence = (await session.Events.FetchStreamStateAsync(taskId, cancellationToken))!;
        TaskAggregate task = (await session.Events.AggregateStreamAsync<TaskAggregate>(
            taskId, version: fence.Version, token: cancellationToken))!;
        Hall9k.Domain.Features.Tasks.Events.TaskReopened reopened = TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/retire-missing-run", "test cleanup",
            FollowUpKind.ReviewFeedback, automatic: false, Now, ownerId);
        session.Events.Append(taskId, expectedVersion: fence.Version + 1, reopened);
        await session.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Retires whatever is already sitting in the watch set or the orphan set for this node
    /// before a test seeds its own scenario, for the same reason <see cref="RetireWatchAsync"/>
    /// exists: this class's tests share one node and one database, so a leftover row from an
    /// earlier test that runs before it inflates <see cref="CloseoutSweepResult"/>'s exact
    /// count regardless of which test left it. Called by tests that assert that exact count,
    /// so their pass/fail cannot depend on execution order.
    /// </summary>
    private static async Task DrainPriorSweepStateAsync(
        DocumentStore store, NodeContext node, CancellationToken cancellationToken)
    {
        await using IQuerySession query = store.QuerySession();
        Guid nodeId = node.NodeId;
        IReadOnlyList<RunDetails> watched = await query.Query<RunDetails>()
            .Where(r => r.NodeId == nodeId)
            .Where(r => r.MatchesSql(
                "d.data ->> 'state' in (?, ?, ?)",
                RunState.AwaitingReview.Value, RunState.ReviewPending.Value, RunState.CloseoutParked.Value))
            .ToListAsync(cancellationToken);
        IReadOnlyList<RunDetails> orphaned = await query.Query<RunDetails>()
            .Where(r => r.NodeId == nodeId)
            .Where(r => r.MatchesSql(
                "d.data ->> 'state' in (?, ?)", RunState.Failed.Value, RunState.Killed.Value))
            .Where(r => r.PullRequestNumber != null)
            .Where(r => r.FailureReason != RunDetails.PullRequestClosedWithoutMerge)
            .ToListAsync(cancellationToken);

        // The missing-run-record shape's own leftover (not node-scoped, matching
        // TasksWithMissingRunRecordsAsync's own scope — there is no RunDetails row to read a
        // NodeId from): a Done task with a pull request whose CurrentRunId has no run record.
        IReadOnlyList<TaskListItem> doneWithPullRequest = await query.Query<TaskListItem>()
            .Where(t => t.MatchesSql("d.data ->> 'state' = ?", TaskState.Done.Value))
            .Where(t => t.PullRequestUrl != null && t.CurrentRunId != null)
            .ToListAsync(cancellationToken);
        Guid[] candidateRunIds = [.. doneWithPullRequest.Select(t => t.CurrentRunId!.Value)];
        HashSet<Guid> recordedRunIds = candidateRunIds.Length == 0
            ? []
            : [.. await query.Query<RunDetails>()
                .Where(r => candidateRunIds.Contains(r.Id))
                .Select(r => r.Id)
                .ToListAsync(cancellationToken)];
        IReadOnlyList<Guid> missingRunTasks =
            [.. doneWithPullRequest.Where(t => !recordedRunIds.Contains(t.CurrentRunId!.Value)).Select(t => t.Id)];

        if (watched.Count == 0 && orphaned.Count == 0 && missingRunTasks.Count == 0)
        {
            return;
        }

        await using IDocumentSession session = store.LightweightSession();
        foreach (Guid runId in watched.Concat(orphaned).Select(r => r.Id))
        {
            session.Events.Append(runId, new RunSuperseded(runId, 999, Now));
        }

        await session.SaveChangesAsync(cancellationToken);

        foreach (Guid taskId in missingRunTasks)
        {
            await RetireMissingRunTaskAsync(store, taskId, node.OwnerId, cancellationToken);
        }
    }

    /// <summary>Turns the countersign on at the level under test, leaving the others unset.</summary>
    private static async Task EnableReviewRerequestAsync(
        DocumentStore store, Guid streamId, bool onTheOwner, CancellationToken cancellationToken)
    {
        await using IDocumentSession session = store.LightweightSession();
        if (onTheOwner)
        {
            session.Events.Append(streamId, new OwnerSettingsChanged(
                streamId, Optional<ReviewRerequestPolicy>.Of(ReviewRerequestPolicy.Enabled), Now));
        }
        else
        {
            session.Events.Append(streamId, new ProjectSettingsChanged(
                streamId,
                Optional<IReadOnlyList<VerifyCommand>>.None,
                Optional<bool>.None,
                // The retired session-denominated ceiling: still on the event for replay, never
                // written by anything again (Decisions Log #140).
                Optional<int>.None,
                Optional<IReadOnlyList<ContextLink>>.None,
                Now,
                Guid.Empty,
                ReviewRerequest: Optional<ReviewRerequestPolicy>.Of(ReviewRerequestPolicy.Enabled)));
        }

        await session.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Records a project's own close-linked-issue rule and never-close-labels list (task: a
    /// task's linked GitHub issue is closed at true closeout under a configurable rule), the
    /// <see cref="EnableReviewRerequestAsync"/> shape applied to the setting this task adds.
    /// </summary>
    private static async Task SetCloseLinkedIssueSettingsAsync(
        DocumentStore store,
        Guid projectId,
        CloseLinkedIssueRule? closeLinkedIssue,
        IReadOnlyList<string>? neverCloseLabels,
        CancellationToken cancellationToken)
    {
        await using IDocumentSession session = store.LightweightSession();
        session.Events.Append(projectId, new ProjectSettingsChanged(
            projectId,
            Optional<IReadOnlyList<VerifyCommand>>.None,
            Optional<bool>.None,
            Optional<int>.None,
            Optional<IReadOnlyList<ContextLink>>.None,
            Now,
            Guid.Empty,
            CloseLinkedIssue: closeLinkedIssue is { } rule ? Optional<CloseLinkedIssueRule>.Of(rule) : Optional<CloseLinkedIssueRule>.None,
            NeverCloseLabels: neverCloseLabels is { } labels ? Optional<IReadOnlyList<string>>.Of(labels) : Optional<IReadOnlyList<string>>.None));
        await session.SaveChangesAsync(cancellationToken);
    }

    /// <summary>The project's Linear team, recorded the way the settings command records it.</summary>
    private static async Task BindLinearTeamAsync(
        DocumentStore store, Guid projectId, string team, CancellationToken cancellationToken)
    {
        await using IDocumentSession session = store.LightweightSession();
        session.Events.Append(projectId, new ProjectSettingsChanged(
            projectId,
            Optional<IReadOnlyList<VerifyCommand>>.None,
            Optional<bool>.None,
            Optional<int>.None,
            Optional<IReadOnlyList<ContextLink>>.None,
            Now,
            Guid.Empty,
            LinearTeam: Optional<LinearTeamKey>.Of(LinearTeamKey.Parse(team))));
        await session.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Puts the owner's preference back to unset. The owner is per machine, so it is shared by
    /// every test in this class: an opt-in left behind would silently opt the others in too.
    /// </summary>
    private static async Task ClearOwnerReviewRerequestAsync(
        DocumentStore store, Guid ownerId, CancellationToken cancellationToken)
    {
        await using IDocumentSession session = store.LightweightSession();
        session.Events.Append(ownerId, new OwnerSettingsChanged(
            ownerId, Optional<ReviewRerequestPolicy>.Of(ReviewRerequestPolicy.Unknown), Now));
        await session.SaveChangesAsync(cancellationToken);
    }

    /// <summary>The project the seeded task belongs to — the stream the project-level setting lands on.</summary>
    private static async Task<Guid> ProjectIdAsync(DocumentStore store, Guid taskId, CancellationToken cancellationToken)
    {
        await using IQuerySession query = store.QuerySession();
        return (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cancellationToken))!.ProjectId;
    }


    private static void Git(string workingDirectory, string arguments)
    {
        (int exitCode, string output) = TryGit(workingDirectory, arguments);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"git {arguments} failed: {output}");
        }
    }

    private static (int ExitCode, string Output) TryGit(string workingDirectory, string arguments)
    {
        using Process process = new();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = "git",
            Arguments = $"-C \"{workingDirectory}\" {arguments}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        process.Start();
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(JiraTokenVariable, null);
        _scopedHome.Dispose();

        // Through TemporaryTree: this root holds real git repositories, whose loose objects git
        // leaves read-only, and a bare Directory.Delete refuses one outright on Windows.
        TemporaryTree.TryDelete(_root);
    }

    /// <summary>
    /// A changes-requested review from a person is its own lap (task: a changes-requested
    /// pull-request review from a human becomes a fix lap): the reopen carries the review's body
    /// and every inline comment as findings, each with the file and line the comment had, and the
    /// reason names and links the review.
    /// </summary>
    [Fact]
    public async Task A_human_changes_requested_review_reopens_the_task_carrying_its_findings()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new() { Snapshot = ChangesRequested() };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(RunState.Superseded);

        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Queued);
        task.FollowUpKind.Should().Be(
            FollowUpKind.ReviewRequestedChanges,
            "a person's verdict is not the automated thread lap — a disagreement here is theirs to hear");
        task.FollowUpReason.Should().Contain("@teammate").And.Contain(ChangesRequestedReviewUrl);

        ChangesRequestedReview carried = task.ChangesRequestedReviews.Should().ContainSingle().Subject;
        carried.Findings.Should().HaveCount(2);
        carried.Findings[0].Location.Should().BeNull("the review's own body has no file or line");
        carried.Findings[1].Location.Should().Be("src/Limiter.cs:42");
        carried.Findings[1].ThreadId.Should().Be("PRRT_abc");

        RunDetails observed = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        ChangesRequestedReviewObservation observation =
            observed.ChangesRequestedReviewObservations.Should().ContainSingle().Subject;
        observation.Reviewer.Should().Be("teammate");
        observation.FindingCount.Should().Be(2);
        observation.ReviewUrl.Should().Be(ChangesRequestedReviewUrl);
    }

    /// <summary>
    /// The boundary that keeps this feature from swallowing every review: threads with no
    /// changes-requested verdict behind them still take the thread-based follow-up, which replies
    /// and resolves on its own.
    /// </summary>
    [Fact]
    public async Task Threads_left_without_a_changes_requested_verdict_still_take_the_review_feedback_lap()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new()
        {
            // A comment-only review's threads: unresolved, human-started, no verdict on the head.
            Snapshot = FakeInspector.Quiet() with
            {
                UnresolvedReviewThreadCount = 1,
                UnresolvedHumanThreadCount = 1,
                UnresolvedReviewThreadIds = ["PRRT_comment"],
                UnresolvedHumanThreadIds = ["PRRT_comment"],
            },
        };
        await NewEngine(store, node, inspector, worktrees).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.FollowUpKind.Should().Be(FollowUpKind.ReviewFeedback);
        task.ChangesRequestedReviews.Should().BeEmpty();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!
            .ChangesRequestedReviewObservations.Should().BeEmpty();
    }

    /// <summary>
    /// A changes-requested lap spends the same lifetime reopen budget every other closeout
    /// follow-up does, and the park at exhaustion names and links the review rather than counting
    /// it — the operator has to be able to open the thing they are being asked about.
    /// </summary>
    [Fact]
    public async Task A_changes_requested_lap_spends_the_lifetime_budget_and_parks_naming_the_review()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        (DocumentStore store, NodeContext node, GitWorktreeManager worktrees, _, string repoPath) =
            await SetUpAsync(cts.Token);

        (Guid firstTaskId, Guid firstRunId, _) =
            await SeedAwaitingReviewAsync(store, node, worktrees, repoPath, cts.Token);

        FakeInspector inspector = new() { Snapshot = ChangesRequested() };
        await NewEngine(store, node, inspector, worktrees, maxAutomaticCloseoutRuns: 1)
            .PollOnceAsync(cts.Token);

        await using (IQuerySession afterFirst = store.QuerySession())
        {
            TaskAggregate task = (await afterFirst.Events.AggregateStreamAsync<TaskAggregate>(
                firstTaskId, token: cts.Token))!;
            task.CloseoutAttempts.Should().Be(
                1, "the lap is an automatic reopen like any other and draws on the shared ceiling");
        }

        await RetireWatchAsync(store, firstRunId, cts.Token);

        // A second task whose ceiling is already spent: the identical observation must park.
        (Guid taskId, Guid runId, _) = await SeedAwaitingReviewAsync(
            store, node, worktrees, repoPath, cts.Token, priorAutomaticReopens: 1);
        FakeInspector spent = new() { Snapshot = ChangesRequested() };
        await NewEngine(store, node, spent, worktrees, maxAutomaticCloseoutRuns: 1).PollOnceAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.ParkedReason.Should().Contain("budget spent")
            .And.Contain("@teammate", "the park names the reviewer who is waiting")
            .And.Contain(ChangesRequestedReviewUrl, "and links the review, so it can actually be opened");
        (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!.FollowUpKind.Should().Be(
            FollowUpKind.Unknown, "nothing was dispatched — the run parked instead");
    }

    private const string ChangesRequestedReviewUrl = $"{PullRequestUrl}#pullrequestreview-42";

    /// <summary>
    /// One person's changes-requested review on the head, body plus one inline comment — the
    /// shape <c>GitHubPullRequestInspector.ReadChangesRequestedReviews</c> produces, asserted
    /// against a real payload in <c>GitHubPullRequestInspectorTests</c>.
    /// </summary>
    private static PullRequestSnapshot ChangesRequested() => FakeInspector.Quiet() with
    {
        HeadCommit = "cafe1",
        // A real changes-requested review's inline comments are unresolved threads too, which is
        // exactly why the changes-requested branch has to be checked ahead of the thread branch.
        UnresolvedReviewThreadCount = 1,
        UnresolvedHumanThreadCount = 1,
        UnresolvedReviewThreadIds = ["PRRT_abc"],
        UnresolvedHumanThreadIds = ["PRRT_abc"],
        ChangesRequestedReviews =
        [
            new ChangesRequestedReview(
                "teammate", ChangesRequestedReviewUrl, Now.AddMinutes(-5),
                [
                    new ChangesRequestedFinding("Two things before this ships."),
                    new ChangesRequestedFinding(
                        "This limiter never resets.", "src/Limiter.cs:42", "PRRT_abc"),
                ]),
        ],
    };

    // ─── Analysis-only closeout: a task whose interactive flag is on ─────────────────────────────
    //
    // None of these creates a git repository or a branch. The task, its run and its project are
    // seeded straight onto the streams, the worktree path names nothing on disk, GitHub is the
    // scripted inspector, and the one git read a stacked child makes goes through a scripted runner.

    private const string DrivenBranch = "task/limiter";
    private const string ParentSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string BaseTipSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string ProseThatMustStayInTheFile = "This is the triage prose that must never reach a status row or the stream.";

    private sealed record DrivenSeed(Guid TaskId, Guid RunId, NodeContext Node, Guid ProjectId);

    private static string DrivenRunDirectory(Guid runId) =>
        Path.Combine(Path.GetTempPath(), $"hall9k-closeout-driven-run-{runId:N}");

    /// <summary>
    /// A Done task with its pull request open and its run awaiting review, on a node of its own so the
    /// shared database's other tests never sweep it. <paramref name="interactive"/> is the claim's own
    /// flag; <paramref name="stackedOnPullRequest"/> declares a remote parent and records the run as
    /// opened against <paramref name="runBaseBranch"/>.
    /// </summary>
    private async Task<DrivenSeed> SeedDrivenAsync(
        CancellationToken cancellationToken,
        bool interactive = true,
        PreApprovalMode? preApproval = null,
        string? runBaseBranch = null,
        int? stackedOnPullRequest = null,
        RemoteParentState? parentState = null,
        bool asFollowUp = false,
        MergeMethod? mergeMethod = null)
    {
        // A node of its own, so a sibling test's leftover run is never swept into this test's tally.
        NodeContext node = await NodeBootstrapSeed.NewIsolatedNodeAsync(postgres.Store, cancellationToken);
        Guid taskId = DomainId.New();
        Guid projectId = DomainId.New();
        await using IDocumentSession session = postgres.Store.LightweightSession();

        TaskEvents.TaskAdded added = TaskDecider.Add(
            taskId, projectId, "Bound the limiter", ["the limiter resets per window"], TaskType.Feature,
            null, null, null, Now, node.OwnerId, stackedOnPullRequestNumber: stackedOnPullRequest);
        (TaskAggregate task, object[] lifecycle) = TaskSeed.Start(added, node.OwnerId, Now);
        List<object> taskEvents = [.. lifecycle];
        if (stackedOnPullRequest is { } parentNumber)
        {
            // A child stacked on a pull request waits Blocked until the parent has been observed once.
            TaskEvents.RemoteStackedParentObserved opened = new(
                taskId, parentNumber, RemoteParentState.Open, "parent-branch", ParentSha, "main",
                "https://github.com/x/y/pull/5", null, "observed open", Now);
            task.Apply(opened);
            taskEvents.Add(opened);
        }

        if (preApproval is not null)
        {
            TaskEvents.TaskPreApprovedSet set = TaskDecider.SetPreApproved(task, preApproval, Now, node.OwnerId, taskClosedOut: false);
            task.Apply(set);
            taskEvents.Add(set);
        }

        TaskEvents.TaskClaimed claimed = TaskDecider.Claim(task, node.NodeId, node.OwnerId, DomainId.New(), Now) with
        {
            InteractiveMode = interactive,
        };
        task.Apply(claimed);
        taskEvents.Add(claimed);
        TaskEvents.TaskCompleted completed = TaskDecider.Complete(task, claimed.RunId, PullRequestUrl, Now);
        task.Apply(completed);
        taskEvents.Add(completed);
        if (stackedOnPullRequest is { } observedNumber && parentState is not null)
        {
            taskEvents.Add(new TaskEvents.RemoteStackedParentObserved(
                taskId, observedNumber, parentState, "parent-branch", ParentSha, "main",
                "https://github.com/x/y/pull/5", null, "observed", Now));
        }

        session.Events.StartStream<TaskAggregate>(taskId, [.. taskEvents]);

        session.Events.StartStream<RunAggregate>(claimed.RunId,
            new RunDispatched(
                claimed.RunId, taskId, node.NodeId, node.OwnerId, claimed.LeaseGeneration, DomainId.New(),
                Path.Combine(Path.GetTempPath(), $"hall9k-closeout-driven-{claimed.RunId:N}"), DrivenBranch,
                ExecutorMode.Subscription, Now, RunDirectory: DrivenRunDirectory(claimed.RunId),
                BaseBranch: runBaseBranch ?? string.Empty, BaseCommit: runBaseBranch is null ? string.Empty : BaseTipSha,
                IsFollowUp: asFollowUp),
            new AgentSessionCompleted(claimed.RunId, Now),
            new VerificationPassed(claimed.RunId, Now),
            new PullRequestOpened(claimed.RunId, PullRequestUrl, 7, Now));

        ProjectRegistered registered = ProjectDecider.Register(
            projectId, node.OwnerId, DomainId.New(), $"driven-{taskId:N}", "/tmp/closeout-driven-repo", null, "main", Now);
        if (mergeMethod is null)
        {
            session.Events.StartStream<ProjectAggregate>(registered.Id, registered);
        }
        else
        {
            ProjectAggregate project = new();
            project.Apply(registered);
            session.Events.StartStream<ProjectAggregate>(
                registered.Id, registered,
                ProjectDecider.ChangeSettings(
                    project,
                    verifyCommands: Optional<IReadOnlyList<VerifyCommand>>.None,
                    skipPermissions: Optional<bool>.None,
                    contextLinks: Optional<IReadOnlyList<ContextLink>>.None,
                    Now, node.OwnerId,
                    mergeMethod: Optional<MergeMethod>.Of(mergeMethod)));
        }

        await session.SaveChangesAsync(cancellationToken);
        return new DrivenSeed(taskId, claimed.RunId, node, projectId);
    }

    /// <summary>A closeout engine over no repository at all: every worktree and git door is a stub.</summary>
    private CloseoutEngine NewDrivenEngine(
        DrivenSeed seed,
        FakeInspector inspector,
        CloseoutTriageSessions? triage = null,
        RecordingProcessRunner? git = null,
        int maxAutomaticCloseoutRuns = 4,
        NoRepositoryWorktrees? worktreeManager = null,
        RecordingProcessRunner? engineProcess = null)
    {
        NoRepositoryWorktrees worktrees = worktreeManager ?? new();
        return new CloseoutEngine(
            postgres.Store, seed.Node, new DaemonConnection(postgres.ConnectionString), inspector, worktrees,
            new StackedParentWatch(
                worktrees, new NoOpRemoteParentReader(), NullLogger<StackedParentWatch>.Instance, git?.Runner),
            (engineProcess ?? RecordingProcessRunner.Succeeding(string.Empty)).Runner,
            RecordingJiraRequester.Succeeding(200, "{}").Requester,
            Options.Create(new DaemonOptions
            {
                MaxAutomaticCloseoutRuns = maxAutomaticCloseoutRuns,
                MaxCloseoutLapsPerObstruction = 2,
                CopilotReviewSettleWindow = TimeSpan.FromHours(24),
                ChecksRegistrationSettleWindow = TimeSpan.FromMinutes(15),
            }),
            NullLogger<CloseoutEngine>.Instance,
            triageSessions: triage);
    }

    private const string TriageCannedDiff = "diff --git a/src/Limiter.cs b/src/Limiter.cs\n+canned\n";

    private CloseoutTriageSessions NewTriage(
        TriageExecutor executor, FakeProcessManager processes, Action<DaemonOptions>? configure = null)
    {
        DaemonOptions daemon = new() { CloseoutTriageTimeout = TimeSpan.FromSeconds(30) };
        configure?.Invoke(daemon);
        return new CloseoutTriageSessions(
            postgres.Store, executor, processes, Options.Create(daemon), NullLogger<CloseoutTriageSessions>.Instance,
            (_, _, _, _) => Task.FromResult(new ProcessResult(0, TriageCannedDiff, string.Empty)));
    }

    private async Task<int> CountStreamEventsAsync<T>(Guid streamId, CancellationToken cancellationToken)
    {
        await using IQuerySession query = postgres.Store.QuerySession();
        return (await query.Events.FetchStreamAsync(streamId, token: cancellationToken)).Count(e => e.Data is T);
    }

    private async Task<RunDetails> LoadRunAsync(Guid runId, CancellationToken cancellationToken)
    {
        await using IQuerySession query = postgres.Store.QuerySession();
        return (await query.LoadAsync<RunDetails>(runId, cancellationToken))!;
    }

    // ─── An interactive claim on the open pull request (h9k task drive at the PR stage) ──────────

    /// <summary>
    /// Takes the seeded task's open pull request back into an interactive claim exactly as
    /// <c>h9k task drive</c> records it: the manual reopen and the claim in one append, and the claim's own
    /// run, dispatched as a follow-up under the sentinel node.
    /// </summary>
    private async Task<(Guid ClaimRunId, string Worktree)> ClaimAtPullRequestStageAsync(
        DrivenSeed seed, CancellationToken cancellationToken, bool createWorktree = false,
        IEnumerable<object>? claimRunEvents = null)
    {
        await using IDocumentSession session = postgres.Store.LightweightSession();
        StreamState fence = (await session.Events.FetchStreamStateAsync(seed.TaskId, cancellationToken))!;
        TaskAggregate task = (await session.Events.AggregateStreamAsync<TaskAggregate>(
            seed.TaskId, token: cancellationToken))!;
        Guid claimRunId = DomainId.New();
        (TaskEvents.TaskReopened? reopened, TaskEvents.TaskClaimed claimed) = TaskDecider.ClaimPullRequestInteractively(
            task, task.PullRequestRunId!.Value, DrivenBranch, pullRequestIsOpen: true, liveHeadlessSession: null,
            claimRunId, Now, seed.Node.OwnerId);
        session.Events.Append(seed.TaskId, expectedVersion: fence.Version + 2, reopened!, claimed);

        string worktree = Path.Combine(Path.GetTempPath(), $"hall9k-pr-stage-{claimRunId:N}");
        if (createWorktree)
        {
            Directory.CreateDirectory(worktree);
        }

        session.Events.StartStream<RunAggregate>(
            claimRunId,
            [
                new RunDispatched(
                    claimRunId, seed.TaskId, Guid.Empty, seed.Node.OwnerId, claimed.LeaseGeneration, DomainId.New(),
                    worktree, DrivenBranch, ExecutorMode.Subscription, Now, IsFollowUp: true,
                    RunDirectory: DrivenRunDirectory(claimRunId)),
                .. claimRunEvents ?? [],
            ]);
        await session.SaveChangesAsync(cancellationToken);
        return (claimRunId, worktree);
    }

    [Fact]
    public async Task A_pull_request_held_by_an_interactive_claim_gets_only_the_state_check_and_its_run_is_not_superseded()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed seed = await SeedDrivenAsync(cts.Token, interactive: false, preApproval: PreApprovalMode.On);
        await ClaimAtPullRequestStageAsync(seed, cts.Token);

        // Everything a task without the claim would act on: a finding on every axis, and a pre-approved merge.
        FakeInspector inspector = new() { Snapshot = DrivenSnapshot("failing-checks") with { UnresolvedReviewThreadCount = 2 } };
        await NewDrivenEngine(seed, inspector).PollOnceAsync(cts.Token);

        inspector.StateInspections.Should().Be(1, "one state read per sweep, as the orphan sweep makes");
        inspector.Inspections.Should().Be(0, "no reviews-and-checks read");
        inspector.MergeAttempts.Should().Be(0, "no auto-merge while the owner holds the claim");
        (await LoadRunAsync(seed.RunId, cts.Token)).State.Should().Be(RunState.AwaitingReview, "not superseded");
        (await CountStreamEventsAsync<RunSuperseded>(seed.RunId, cts.Token)).Should().Be(0);
        (await CountStreamEventsAsync<TaskEvents.TaskReopened>(seed.TaskId, cts.Token)).Should().Be(1, "only the claim's own reopen; no lap");
        TaskAggregate task = await LoadTaskAggregateAsync(seed.TaskId, cts.Token);
        task.State.Should().Be(TaskState.Claimed);

        await CleanUpDrivenAsync(seed, cts.Token);
    }

    [Fact]
    public async Task A_merge_completes_the_claims_run_and_the_task_together_and_retires_the_earlier_run()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed seed = await SeedDrivenAsync(cts.Token, interactive: false);
        (Guid claimRunId, _) = await ClaimAtPullRequestStageAsync(seed, cts.Token);

        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(1) } };
        NoRepositoryWorktrees worktrees = new();
        CloseoutSweepResult result = await NewDrivenEngine(seed, inspector, worktreeManager: worktrees).PollOnceAsync(cts.Token);

        result.MergesObserved.Should().Be(1);
        RunDetails claimRun = await LoadRunAsync(claimRunId, cts.Token);
        claimRun.State.Should().Be(RunState.Completed, "the merge is recorded on the claim's own run");
        (await CountStreamEventsAsync<PullRequestMerged>(claimRunId, cts.Token)).Should().Be(1);
        (await CountStreamEventsAsync<PullRequestMerged>(seed.RunId, cts.Token)).Should().Be(0);
        TaskAggregate task = await LoadTaskAggregateAsync(seed.TaskId, cts.Token);
        task.State.Should().Be(TaskState.Done, "the claim ends with the merge");
        (await LoadRunAsync(seed.RunId, cts.Token)).State.Should().Be(RunState.Superseded, "the earlier run is retired in the same sweep");
        worktrees.BranchesDeleted.Should().Contain(DrivenBranch, "nothing is live and no work is at risk, so cleanup goes ahead");

        await using IQuerySession query = postgres.Store.QuerySession();
        IReadOnlyList<JasperFx.Events.IEvent> events = await query.Events.FetchStreamAsync(seed.TaskId, token: cts.Token);
        events.Select(e => e.Data).OfType<TaskEvents.TaskCompleted>().Last().RunId.Should().Be(claimRunId);
    }

    [Fact]
    public async Task A_merge_leaves_the_worktree_and_branch_when_the_tree_holds_uncommitted_work_and_the_event_names_the_path()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed seed = await SeedDrivenAsync(cts.Token, interactive: false);
        (Guid claimRunId, string worktree) = await ClaimAtPullRequestStageAsync(seed, cts.Token, createWorktree: true);

        try
        {
            FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(1) } };
            NoRepositoryWorktrees worktrees = new();
            await NewDrivenEngine(
                seed, inspector, worktreeManager: worktrees,
                engineProcess: RecordingProcessRunner.Succeeding(" M src/Limiter.cs\n")).PollOnceAsync(cts.Token);

            worktrees.Removed.Should().BeEmpty();
            worktrees.BranchesDeleted.Should().BeEmpty();
            await using IQuerySession query = postgres.Store.QuerySession();
            PullRequestMerged merged = (await query.Events.FetchStreamAsync(claimRunId, token: cts.Token))
                .Select(e => e.Data).OfType<PullRequestMerged>().Single();
            merged.KeptWorktreePath.Should().Be(worktree);
            OrchestratorFeedDescription.Of(merged).Should().Contain(worktree);
        }
        finally
        {
            Directory.Delete(worktree, recursive: true);
        }
    }

    [Fact]
    public async Task A_merge_leaves_the_worktree_while_a_session_is_still_live_in_it()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed seed = await SeedDrivenAsync(cts.Token, interactive: false);
        using Process self = Process.GetCurrentProcess();
        (Guid claimRunId, string worktree) = await ClaimAtPullRequestStageAsync(
            seed, cts.Token, createWorktree: true,
            claimRunEvents:
            [
                new InteractiveSessionStarted(
                    Guid.Empty, DomainId.New(), new DateTimeOffset(self.StartTime.ToUniversalTime(), TimeSpan.Zero),
                    self.Id, Environment.MachineName, "limiter-drive"),
            ]);

        try
        {
            NoRepositoryWorktrees worktrees = new();
            FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(1) } };
            await NewDrivenEngine(seed, inspector, worktreeManager: worktrees).PollOnceAsync(cts.Token);

            worktrees.Removed.Should().BeEmpty("a live session is standing in it");
            await using IQuerySession query = postgres.Store.QuerySession();
            (await query.Events.FetchStreamAsync(claimRunId, token: cts.Token))
                .Select(e => e.Data).OfType<PullRequestMerged>().Single().KeptWorktreePath.Should().Be(worktree);
        }
        finally
        {
            Directory.Delete(worktree, recursive: true);
        }
    }

    [Fact]
    public async Task A_merge_leaves_the_worktree_and_branch_when_the_branch_holds_commits_the_pull_request_never_carried()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed seed = await SeedDrivenAsync(cts.Token, interactive: false);
        (Guid claimRunId, string worktree) = await ClaimAtPullRequestStageAsync(seed, cts.Token, createWorktree: true);

        try
        {
            FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(1) } };
            NoRepositoryWorktrees worktrees = new();
            // A clean tree and no live session, but two local commits past every boundary the pull request has.
            RecordingProcessRunner git = new(arguments => arguments[0] == "rev-list"
                ? new ProcessResult(0, "2\n", string.Empty)
                : new ProcessResult(0, string.Empty, string.Empty));
            await NewDrivenEngine(seed, inspector, worktreeManager: worktrees, engineProcess: git).PollOnceAsync(cts.Token);

            worktrees.Removed.Should().BeEmpty("the commits exist nowhere else");
            worktrees.BranchesDeleted.Should().BeEmpty();
            await using IQuerySession query = postgres.Store.QuerySession();
            (await query.Events.FetchStreamAsync(claimRunId, token: cts.Token))
                .Select(e => e.Data).OfType<PullRequestMerged>().Single().KeptWorktreePath.Should().Be(worktree);
        }
        finally
        {
            Directory.Delete(worktree, recursive: true);
        }
    }

    [Fact]
    public async Task A_pull_request_whose_run_an_automatic_reopen_already_retired_is_still_watched_while_the_claim_is_held()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed seed = await SeedDrivenAsync(cts.Token, interactive: false);
        (Guid claimRunId, _) = await ClaimAtPullRequestStageAsync(seed, cts.Token);
        await using (IDocumentSession session = postgres.Store.LightweightSession())
        {
            session.Events.Append(seed.RunId, new RunSuperseded(seed.RunId, 1, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(1) } };
        CloseoutSweepResult result = await NewDrivenEngine(seed, inspector).PollOnceAsync(cts.Token);

        result.MergesObserved.Should().Be(1, "a superseded run is no reason to stop looking at a held pull request");
        (await LoadRunAsync(claimRunId, cts.Token)).State.Should().Be(RunState.Completed);
        (await LoadTaskAggregateAsync(seed.TaskId, cts.Token)).State.Should().Be(TaskState.Done);
        (await CountStreamEventsAsync<RunSuperseded>(seed.RunId, cts.Token)).Should().Be(1, "retired once, not again");
    }

    [Fact]
    public async Task A_pull_request_run_that_failed_is_not_retired_by_the_orphan_sweep_while_the_claim_is_held()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed seed = await SeedDrivenAsync(cts.Token, interactive: false);
        await using (IDocumentSession session = postgres.Store.LightweightSession())
        {
            session.Events.Append(seed.RunId, new RunFailed(seed.RunId, "agent crashed after the pull request opened", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        (Guid claimRunId, _) = await ClaimAtPullRequestStageAsync(seed, cts.Token);
        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() };
        await NewDrivenEngine(seed, inspector).PollOnceAsync(cts.Token);

        (await CountStreamEventsAsync<RunSuperseded>(seed.RunId, cts.Token)).Should().Be(0, "it is the only watcher of the pull request");
        inspector.StateInspections.Should().Be(1);

        inspector.Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(1) };
        CloseoutSweepResult result = await NewDrivenEngine(seed, inspector).PollOnceAsync(cts.Token);

        result.MergesObserved.Should().Be(1);
        (await LoadRunAsync(claimRunId, cts.Token)).State.Should().Be(RunState.Completed);
    }

    [Fact]
    public async Task A_close_without_a_merge_is_recorded_and_shown_while_the_claim_stays()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed seed = await SeedDrivenAsync(cts.Token, interactive: false);
        (Guid claimRunId, _) = await ClaimAtPullRequestStageAsync(seed, cts.Token);

        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { IsClosed = true, ClosedAt = Now.AddHours(1) } };
        NoRepositoryWorktrees worktrees = new();
        await NewDrivenEngine(seed, inspector, worktreeManager: worktrees).PollOnceAsync(cts.Token);

        RunDetails earlier = await LoadRunAsync(seed.RunId, cts.Token);
        earlier.State.Should().Be(RunState.Failed);
        earlier.FailureReason.Should().Be(RunDetails.PullRequestClosedWithoutMerge);
        (await CountStreamEventsAsync<PullRequestClosed>(seed.RunId, cts.Token)).Should().Be(1);
        TaskAggregate task = await LoadTaskAggregateAsync(seed.TaskId, cts.Token);
        task.State.Should().Be(TaskState.Claimed, "the claim stays");
        task.CurrentRunId.Should().Be(claimRunId);
        worktrees.Removed.Should().BeEmpty("the owner is standing in the worktree");

        // A second sweep has nothing left to say about it.
        await NewDrivenEngine(seed, inspector, worktreeManager: worktrees).PollOnceAsync(cts.Token);
        (await CountStreamEventsAsync<PullRequestClosed>(seed.RunId, cts.Token)).Should().Be(1);
    }

    private async Task<TaskAggregate> LoadTaskAggregateAsync(Guid taskId, CancellationToken cancellationToken)
    {
        await using IQuerySession query = postgres.Store.QuerySession();
        return (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cancellationToken))!;
    }

    /// <summary>The needs-you row <c>h9k status</c> and <c>h9k task show</c> both compose for this task.</summary>
    private async Task<TaskStatusRow> ComposeRowAsync(Guid taskId, CancellationToken cancellationToken)
    {
        await using IQuerySession query = postgres.Store.QuerySession();
        TaskDetails details = (await query.LoadAsync<TaskDetails>(taskId, cancellationToken))!;
        return (await TaskStatusComposer.ComposeOneAsync(query, details, Now.AddMinutes(30), cancellationToken))!;
    }

    private async Task ClearTheFlagAsync(DrivenSeed seed, CancellationToken cancellationToken)
    {
        await using IDocumentSession session = postgres.Store.LightweightSession();
        TaskAggregate task = (await session.Events.AggregateStreamAsync<TaskAggregate>(seed.TaskId, token: cancellationToken))!;
        session.Events.Append(seed.TaskId, PullRequestResolveCommand.ClearInteractiveMode(task, Now, seed.Node.OwnerId));
        await session.SaveChangesAsync(cancellationToken);
    }

    private static string Short(Guid id) => DomainId.Short(id);

    /// <summary>Leaves the watch set as the test found it, and removes the run directory a triage wrote into.</summary>
    private async Task CleanUpDrivenAsync(DrivenSeed seed, CancellationToken cancellationToken)
    {
        await RetireWatchAsync(postgres.Store, seed.RunId, cancellationToken);
        string directory = DrivenRunDirectory(seed.RunId);
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>A scripted GitHub snapshot per kind of finding, the same shapes the dispatching sweeps read.</summary>
    private static PullRequestSnapshot DrivenSnapshot(string finding) => finding switch
    {
        "review-feedback" => FakeInspector.Quiet() with
        {
            HeadCommit = "cafe1",
            UnresolvedReviewThreadCount = 2,
            UnresolvedHumanThreadCount = 1,
            UnresolvedReviewThreadIds = ["PRRT_a", "PRRT_b"],
            UnresolvedHumanThreadIds = ["PRRT_a"],
        },
        "changes-requested" => ChangesRequested(),
        "failing-checks" => FakeInspector.Quiet() with { HeadCommit = "cafe1", FailingChecks = ["build", "lint"] },
        "conflict" => FakeInspector.Quiet() with { HeadCommit = "cafe1", IsConflicting = true },
        _ => throw new ArgumentOutOfRangeException(nameof(finding), finding, "not a scripted finding"),
    };

    private static FollowUpKind DrivenKind(string finding) => finding switch
    {
        "review-feedback" => FollowUpKind.ReviewFeedback,
        "changes-requested" => FollowUpKind.ReviewRequestedChanges,
        "failing-checks" => FollowUpKind.FailingChecks,
        _ => FollowUpKind.Rebase,
    };

    /// <summary>
    /// A scripted triage session: it records every spawn (and what the task stream already held at that
    /// moment), writes the report file the request names, and can be held open to stand for a session
    /// still running when the daemon restarts.
    /// </summary>
    private sealed class TriageExecutor(FakeProcessManager processes) : IExecutor
    {
        private readonly object _gate = new();
        private readonly List<(AgentSpawnRequest Request, int ProcessId)> _held = [];
        private readonly List<AgentSpawnRequest> _requests = [];
        private int _nextProcessId = 51_000;

        public IReadOnlyList<AgentSpawnRequest> Requests
        {
            get { lock (_gate) { return [.. _requests]; } }
        }

        /// <summary>The report the session writes, or null for a session that writes none.</summary>
        public string? Report { get; set; } =
            "THREAD DISPOSITION: thread=PRRT_a; disposition=fix; kind=human; author=teammate\n"
            + $"{ProseThatMustStayInTheFile}\n"
            + "THREAD DISPOSITION: thread=PRRT_b; disposition=decline; kind=bot; author=copilot\n"
            + "It already handles that.\n\nSUMMARY:\nOne fix and one decline.\n";

        public bool HoldOpen { get; set; }

        /// <summary>Runs inside the spawn, before the session starts: what a test uses to look at the stream at that instant.</summary>
        public Func<AgentSpawnRequest, Task>? OnSpawn { get; set; }

        /// <summary>What the diff file the prompt names held at the instant the session was spawned.</summary>
        public List<string?> DiffAtSpawn { get; } = [];

        public async Task<SpawnedAgent> SpawnAsync(AgentSpawnRequest request, CancellationToken cancellationToken)
        {
            if (OnSpawn is { } hook)
            {
                await hook(request);
            }

            int processId;
            lock (_gate)
            {
                _requests.Add(request);
                string diffPath = System.Text.RegularExpressions.Regex.Match(request.Prompt, @"`([^`]+\.diff)`").Groups[1].Value;
                DiffAtSpawn.Add(diffPath.Length > 0 && File.Exists(diffPath) ? File.ReadAllText(diffPath) : null);
                processId = _nextProcessId++;
                if (HoldOpen)
                {
                    processes.MarkAlive(processId);
                    _held.Add((request, processId));
                }
            }

            if (!HoldOpen)
            {
                await FinishAsync(request, cancellationToken);
            }

            return new SpawnedAgent(processId, DateTimeOffset.UtcNow);
        }

        public async Task ReleaseAsync()
        {
            (AgentSpawnRequest Request, int ProcessId)[] held;
            lock (_gate)
            {
                held = [.. _held];
                _held.Clear();
            }

            foreach ((AgentSpawnRequest request, int processId) in held)
            {
                await FinishAsync(request, CancellationToken.None);
                processes.MarkDead(processId);
            }
        }

        private async Task FinishAsync(AgentSpawnRequest request, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(request.RunDirectory);
            if (Report is not null)
            {
                await File.WriteAllTextAsync(request.AssessmentFile!, Report, cancellationToken);
            }

            string line = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["type"] = "result",
                ["subtype"] = "success",
                ["is_error"] = false,
                ["usage"] = new Dictionary<string, long> { ["input_tokens"] = 100, ["output_tokens"] = 20 },
                ["total_cost_usd"] = 0.01,
                ["num_turns"] = 4,
                ["result"] = "Triage written.",
            });
            await File.WriteAllTextAsync(
                RunPaths.SessionStreamFile(request.RunDirectory, request.SessionArtifactName!), line + "\n", cancellationToken);
        }
    }

    /// <summary>A worktree manager for an engine with no repository behind it: nothing here is ever reached.</summary>
    internal sealed class NoRepositoryWorktrees : IWorktreeManager
    {
        private sealed class Released : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        /// <summary>The worktree paths the engine asked to remove, in order.</summary>
        public List<string> Removed { get; } = [];

        /// <summary>The branches the engine asked to delete everywhere, in order.</summary>
        public List<string> BranchesDeleted { get; } = [];

        public Task<Worktree> CreateAsync(WorktreeRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Not reached by these tests.");

        public Task<Worktree> CheckoutExistingAsync(FollowUpWorktreeRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Not reached by these tests.");

        public Task<Worktree> CreatePrReviewCheckoutAsync(PrReviewWorktreeRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Not reached by these tests.");

        public Task RemoveAsync(string repositoryPath, string worktreePath, CancellationToken cancellationToken)
        {
            Removed.Add(worktreePath);
            return Task.CompletedTask;
        }

        public Task DeletePrReviewTrackingRefAsync(string repositoryPath, int pullRequestNumber, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task DeleteBranchEverywhereAsync(
            string repositoryPath, string branch, Func<CancellationToken, Task<RemoteBranchDeletionOwner>> readRemoteDeletion,
            CancellationToken cancellationToken)
        {
            BranchesDeleted.Add(branch);
            return Task.CompletedTask;
        }

        public Task PruneAsync(string repositoryPath, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<CheckoutRefresh> RefreshReadingCheckoutAsync(
            string checkoutPath, string branch, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Not reached by these tests.");

        public Task<IAsyncDisposable> AcquireRepositoryLockAsync(string repositoryPath, CancellationToken cancellationToken) =>
            Task.FromResult<IAsyncDisposable>(new Released());

        public Task<IAsyncDisposable> AcquireCheckoutLockAsync(string checkoutPath, CancellationToken cancellationToken) =>
            Task.FromResult<IAsyncDisposable>(new Released());
    }

    // ─── The laps held under the flag, and taken without it ──────────────────────────────────────

    [Theory]
    [InlineData("review-feedback")]
    [InlineData("changes-requested")]
    [InlineData("failing-checks")]
    [InlineData("conflict")]
    public async Task A_driven_task_dispatches_no_lap_for_a_finding_that_a_task_without_the_flag_dispatches(string finding)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));

        // Without the flag, today's closeout: the lap is dispatched and the task is reopened for it.
        DrivenSeed automatic = await SeedDrivenAsync(cts.Token, interactive: false);
        FakeInspector automaticInspector = new() { Snapshot = DrivenSnapshot(finding) };
        await NewDrivenEngine(automatic, automaticInspector).PollOnceAsync(cts.Token);
        TaskDetails reopened = await LoadDetailsAsync(automatic.TaskId, cts.Token);
        reopened.FollowUpKind.Should().Be(DrivenKind(finding), "a task without the flag is closed out exactly as before");
        (await CountStreamEventsAsync<TaskEvents.TaskReopened>(automatic.TaskId, cts.Token)).Should().Be(1);
        (await LoadRunAsync(automatic.RunId, cts.Token)).CloseoutReport.Should().BeNull();
        (await CountStreamEventsAsync<CloseoutReportRecorded>(automatic.RunId, cts.Token)).Should().Be(0);

        // With it, nothing is dispatched, nothing is written to the branch or the pull request, and the
        // finding is recorded on the run instead.
        DrivenSeed driven = await SeedDrivenAsync(cts.Token);
        FakeInspector drivenInspector = new() { Snapshot = DrivenSnapshot(finding) };
        await NewDrivenEngine(driven, drivenInspector).PollOnceAsync(cts.Token);

        (await CountStreamEventsAsync<TaskEvents.TaskReopened>(driven.TaskId, cts.Token)).Should().Be(0);
        RunDetails run = await LoadRunAsync(driven.RunId, cts.Token);
        run.State.Should().Be(RunState.AwaitingReview, "the run stays watched, and is not superseded by a lap");
        (await CountStreamEventsAsync<PullRequestMechanicalRebaseAttempted>(driven.RunId, cts.Token)).Should().Be(0,
            "not even the mechanical rebase, which force-pushes the branch, is attempted");
        (await CountStreamEventsAsync<PullRequestChecksFailed>(driven.RunId, cts.Token)).Should().Be(0);
        (await CountStreamEventsAsync<PullRequestChangesRequested>(driven.RunId, cts.Token)).Should().Be(0);
        (await CountStreamEventsAsync<ReviewFeedbackReceived>(driven.RunId, cts.Token)).Should().Be(0);
        (await CountStreamEventsAsync<PullRequestConflictObserved>(driven.RunId, cts.Token)).Should().Be(0);
        drivenInspector.MergeAttempts.Should().Be(0);
        run.CloseoutReport.Should().NotBeNull();
        switch (finding)
        {
            case "failing-checks":
                run.CloseoutReport!.FailingChecks.Should().Equal("build", "lint");
                break;
            case "conflict":
                run.CloseoutReport!.Conflicting.Should().BeTrue();
                break;
            case "changes-requested":
                run.CloseoutReport!.ChangesRequestedReviews.Should().Equal(ChangesRequestedReviewUrl);
                break;
            default:
                run.CloseoutReport!.Threads.Should().NotBeNull();
                run.CloseoutReport.Threads!.ThreadCount.Should().Be(2);
                break;
        }

        await CleanUpDrivenAsync(driven, cts.Token);
        await CleanUpDrivenAsync(automatic, cts.Token);
    }

    private async Task<TaskDetails> LoadDetailsAsync(Guid taskId, CancellationToken cancellationToken)
    {
        await using IQuerySession query = postgres.Store.QuerySession();
        return (await query.LoadAsync<TaskDetails>(taskId, cancellationToken))!;
    }

    /// <summary>
    /// The git answers a stacked child's observation reads, scripted: the parent branch resolves to
    /// <see cref="ParentSha"/>, the base to <see cref="BaseTipSha"/>, the child holds the parent's head
    /// and not the base tip, and the parent's head is not on the base (a squash merge).
    /// </summary>
    private static RecordingProcessRunner StackedGit() => new(arguments => arguments switch
    {
        ["rev-parse", ..] => new ProcessResult(
            0, arguments.Any(argument => argument.Contains("origin/main", StringComparison.Ordinal)) ? BaseTipSha : ParentSha, string.Empty),
        ["merge-base", "--is-ancestor", var ancestor, var descendant] =>
            new ProcessResult(
                ancestor == ParentSha && descendant.StartsWith("refs/heads/", StringComparison.Ordinal) ? 0 : 1,
                string.Empty, string.Empty),
        ["merge-base", ..] => new ProcessResult(0, BaseTipSha, string.Empty),
        _ => new ProcessResult(0, string.Empty, string.Empty),
    });

    [Fact]
    public async Task A_driven_stacked_child_whose_parent_merged_is_not_retargeted_or_replayed_and_a_task_without_the_flag_is()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));

        DrivenSeed automatic = await SeedDrivenAsync(
            cts.Token, interactive: false, runBaseBranch: "parent-branch", stackedOnPullRequest: 5,
            parentState: RemoteParentState.Merged);
        FakeInspector automaticInspector = new() { Snapshot = FakeInspector.Quiet() with { BaseRefName = "parent-branch" } };
        await NewDrivenEngine(automatic, automaticInspector, git: StackedGit()).PollOnceAsync(cts.Token);
        automaticInspector.Retargets.Should().Equal(["main"], "without the flag the child moves onto the base");
        (await LoadDetailsAsync(automatic.TaskId, cts.Token)).FollowUpKind.Should().Be(FollowUpKind.StackReplay);

        DrivenSeed driven = await SeedDrivenAsync(
            cts.Token, runBaseBranch: "parent-branch", stackedOnPullRequest: 5, parentState: RemoteParentState.Merged);
        FakeInspector drivenInspector = new() { Snapshot = FakeInspector.Quiet() with { BaseRefName = "parent-branch" } };
        await NewDrivenEngine(driven, drivenInspector, git: StackedGit()).PollOnceAsync(cts.Token);

        drivenInspector.Retargets.Should().BeEmpty("a retarget is a write to the pull request, and none is made while a human drives");
        (await CountStreamEventsAsync<TaskEvents.TaskReopened>(driven.TaskId, cts.Token)).Should().Be(0, "no replay lap is dispatched");
        (await CountStreamEventsAsync<StackedPullRequestRetargeted>(driven.RunId, cts.Token)).Should().Be(0);
        RunDetails run = await LoadRunAsync(driven.RunId, cts.Token);
        run.State.Should().Be(RunState.AwaitingReview);
        run.CloseoutReport!.StackedParent.Should().Contain("merged");
        TaskStatusRow row = await ComposeRowAsync(driven.TaskId, cts.Token);
        row.Attention.NeedsYou.Should().BeTrue();
        row.Attention.Lever.Should().StartWith($"h9k task revise {Short(driven.TaskId)} --clear-interactive-mode",
            "no pr resolve form dispatches a replay lap, so the way back is to hand the task to automation");

        await CleanUpDrivenAsync(driven, cts.Token);
        await CleanUpDrivenAsync(automatic, cts.Token);
    }

    [Fact]
    public async Task A_driven_stacked_child_whose_parent_moved_is_reported_and_not_replayed()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(
            cts.Token, runBaseBranch: "parent-branch", stackedOnPullRequest: 5, parentState: RemoteParentState.Open);
        RecordingProcessRunner moved = new(arguments => arguments switch
        {
            ["rev-parse", ..] => new ProcessResult(0, ParentSha, string.Empty),
            // The child does not contain the parent's current head, but does contain its own fork point.
            ["merge-base", "--is-ancestor", var ancestor, _] => new ProcessResult(ancestor == ParentSha ? 1 : 0, string.Empty, string.Empty),
            _ => new ProcessResult(0, string.Empty, string.Empty),
        });
        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { BaseRefName = "parent-branch" } };
        await NewDrivenEngine(driven, inspector, git: moved).PollOnceAsync(cts.Token);

        (await CountStreamEventsAsync<TaskEvents.TaskReopened>(driven.TaskId, cts.Token)).Should().Be(0);
        RunDetails run = await LoadRunAsync(driven.RunId, cts.Token);
        run.CloseoutReport!.StackedParent.Should().Contain("moved");

        // The same parent move without the flag is today's replay lap.
        DrivenSeed automatic = await SeedDrivenAsync(
            cts.Token, interactive: false, runBaseBranch: "parent-branch", stackedOnPullRequest: 5,
            parentState: RemoteParentState.Open);
        await NewDrivenEngine(automatic, new FakeInspector { Snapshot = FakeInspector.Quiet() with { BaseRefName = "parent-branch" } }, git: moved)
            .PollOnceAsync(cts.Token);
        (await LoadDetailsAsync(automatic.TaskId, cts.Token)).FollowUpKind.Should().Be(FollowUpKind.StackReplay);

        await CleanUpDrivenAsync(driven, cts.Token);
        await CleanUpDrivenAsync(automatic, cts.Token);
    }

    [Fact]
    public async Task A_driven_task_still_parks_for_a_stacked_parent_that_closed_unmerged()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(
            cts.Token, runBaseBranch: "parent-branch", stackedOnPullRequest: 5, parentState: RemoteParentState.ClosedUnmerged);
        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { BaseRefName = "parent-branch" } };
        await NewDrivenEngine(driven, inspector, git: StackedGit()).PollOnceAsync(cts.Token);

        RunDetails run = await LoadRunAsync(driven.RunId, cts.Token);
        run.State.Should().Be(RunState.CloseoutParked, "the park for a dead parent is not a lap, and the flag does not hold it");
        run.ParkedReason.Should().Contain("closed without merging");
        (await CountStreamEventsAsync<TaskEvents.TaskReopened>(driven.TaskId, cts.Token)).Should().Be(0);
    }

    // ─── What still runs under the flag ──────────────────────────────────────────────────────────

    [Fact]
    public async Task A_driven_task_still_records_the_external_review_and_still_detects_a_merge()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token);
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { CopilotReviewState = ExternalReviewState.Landed },
        };
        await NewDrivenEngine(driven, inspector).PollOnceAsync(cts.Token);
        (await LoadRunAsync(driven.RunId, cts.Token)).ExternalReviewState.Should().Be(ExternalReviewState.Landed);

        inspector.Snapshot = FakeInspector.Quiet() with { IsMerged = true, MergedAt = Now.AddHours(1) };
        CloseoutSweepResult sweep = await NewDrivenEngine(driven, inspector).PollOnceAsync(cts.Token);
        sweep.MergesObserved.Should().Be(1);
        (await LoadRunAsync(driven.RunId, cts.Token)).State.Should().Be(RunState.Completed);
    }

    [Fact]
    public async Task A_driven_task_still_re_requests_an_errored_copilot_review()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token);
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                ErroredReview = new ErroredReview("copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-1"),
            },
        };
        await NewDrivenEngine(driven, inspector).PollOnceAsync(cts.Token);

        inspector.ReviewRerequests.Should().Equal("copilot-pull-request-reviewer");
        (await LoadRunAsync(driven.RunId, cts.Token)).State.Should().Be(RunState.ReviewPending);
        await CleanUpDrivenAsync(driven, cts.Token);
    }

    [Fact]
    public async Task A_driven_task_still_holds_a_non_members_review_through_the_gate_and_does_not_report_it()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token);
        EnrolledNodeSnapshots roster = new();
        roster.Set(driven.ProjectId, new EnrolledFleetSnapshot([driven.Node.NodeId], [1001L], []));
        PullRequestSnapshot strangers = FakeInspector.Quiet() with
        {
            RepositoryIsPrivate = false,
            HeadCommit = "cafe1",
            ChangesRequestedReviews =
            [
                new ChangesRequestedReview(
                    "stranger", ChangesRequestedReviewUrl, Now.AddMinutes(-5),
                    [new ChangesRequestedFinding("A stranger's finding.", "src/Limiter.cs:42", "PRRT_9")], 2001L),
            ],
        };
        CloseoutEngine engine = new(
            postgres.Store, driven.Node, new DaemonConnection(postgres.ConnectionString),
            new FakeInspector { Snapshot = strangers }, new NoRepositoryWorktrees(),
            new StackedParentWatch(new NoRepositoryWorktrees(), new NoOpRemoteParentReader(), NullLogger<StackedParentWatch>.Instance),
            RecordingProcessRunner.Succeeding(string.Empty).Runner, RecordingJiraRequester.Succeeding(200, "{}").Requester,
            Options.Create(new DaemonOptions()), NullLogger<CloseoutEngine>.Instance, enrolledNodes: roster);
        await engine.PollOnceAsync(cts.Token);

        TaskDetails details = await LoadDetailsAsync(driven.TaskId, cts.Token);
        details.NonMemberFeedback.Should().ContainSingle("the gate raised its needs-you item exactly as it does for any task");
        (await LoadRunAsync(driven.RunId, cts.Token)).CloseoutReport.Should().BeNull(
            "a non-member's review is taken out of the snapshot before anything is reported");
        await CleanUpDrivenAsync(driven, cts.Token);
    }

    // ─── The report: once per change, and the row names the go that matches it ───────────────────

    [Fact]
    public async Task Several_polls_of_an_unchanged_finding_record_one_report_and_a_change_records_another()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token);
        FakeInspector inspector = new() { Snapshot = DrivenSnapshot("failing-checks") };
        CloseoutEngine engine = NewDrivenEngine(driven, inspector);

        await engine.PollOnceAsync(cts.Token);
        await engine.PollOnceAsync(cts.Token);
        await engine.PollOnceAsync(cts.Token);
        (await CountStreamEventsAsync<CloseoutReportRecorded>(driven.RunId, cts.Token)).Should().Be(1,
            "three polls of the same failing checks are one fact");

        inspector.Snapshot = FakeInspector.Quiet() with { HeadCommit = "cafe1", FailingChecks = ["build"] };
        await engine.PollOnceAsync(cts.Token);
        (await CountStreamEventsAsync<CloseoutReportRecorded>(driven.RunId, cts.Token)).Should().Be(2, "a check cleared is a change");

        inspector.Snapshot = FakeInspector.Quiet() with { HeadCommit = "cafe2" };
        await engine.PollOnceAsync(cts.Token);
        await engine.PollOnceAsync(cts.Token);
        (await CountStreamEventsAsync<CloseoutReportRecorded>(driven.RunId, cts.Token)).Should().Be(3, "all clear is recorded once, and clears the row");
        (await LoadRunAsync(driven.RunId, cts.Token)).CloseoutReport.Should().BeNull();

        inspector.Snapshot = DrivenSnapshot("conflict");
        await engine.PollOnceAsync(cts.Token);
        inspector.Snapshot = FakeInspector.Quiet() with { HeadCommit = "cafe3" };
        await engine.PollOnceAsync(cts.Token);
        (await CountStreamEventsAsync<CloseoutReportRecorded>(driven.RunId, cts.Token)).Should().Be(5,
            "a conflict appearing and then clearing are two more");
        await CleanUpDrivenAsync(driven, cts.Token);
    }

    [Theory]
    [InlineData("review-feedback", "h9k pr resolve {0}")]
    [InlineData("failing-checks", "h9k pr resolve {0} --checks")]
    [InlineData("conflict", "h9k pr resolve {0} --rebase")]
    [InlineData("changes-requested", "h9k task revise {0} --clear-interactive-mode")]
    public async Task The_needs_you_row_names_the_report_and_the_go_that_matches_it(string finding, string leverFormat)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token);
        await NewDrivenEngine(driven, new FakeInspector { Snapshot = DrivenSnapshot(finding) }).PollOnceAsync(cts.Token);

        TaskStatusRow row = await ComposeRowAsync(driven.TaskId, cts.Token);
        row.Attention.NeedsYou.Should().BeTrue();
        row.Attention.Lever.Should().StartWith(string.Format(leverFormat, Short(driven.TaskId)))
            .And.Contain($"h9k task drive {Short(driven.TaskId)}", "the row names driving it by hand beside the go");
        row.Attention.Cause.Should().Contain("left alone while you drive this task").And.Contain("hands the task back to automation");
        row.Attention.Cause.Should().Contain(finding switch
        {
            "failing-checks" => "build, lint",
            "conflict" => "conflicts with its base",
            "changes-requested" => ChangesRequestedReviewUrl,
            _ => "2 unresolved review threads",
        });
        await CleanUpDrivenAsync(driven, cts.Token);
    }

    // ─── The merge waits while a human drives ────────────────────────────────────────────────────

    [Theory]
    [InlineData("On")]
    [InlineData("AfterHumanReview")]
    public async Task A_pre_approved_driven_task_does_not_merge_and_shows_the_row_that_names_both_ways_out(string mode)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token, preApproval: PreApprovalMode.FromInput(mode));
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Reviewed(["alice"], [FakeInspector.Approved("alice")]),
        };
        await NewDrivenEngine(driven, inspector).PollOnceAsync(cts.Token);
        await NewDrivenEngine(driven, inspector).PollOnceAsync(cts.Token);

        inspector.MergeAttempts.Should().Be(0, "pre-approval belongs to the automated workflow");
        (await LoadRunAsync(driven.RunId, cts.Token)).State.Should().Be(RunState.AwaitingReview);
        (await CountStreamEventsAsync<CloseoutReportRecorded>(driven.RunId, cts.Token)).Should().Be(1);
        TaskStatusRow row = await ComposeRowAsync(driven.TaskId, cts.Token);
        row.Attention.NeedsYou.Should().BeTrue();
        string id = Short(driven.TaskId);
        row.Attention.Cause.Should().Be(
            $"pre-approved; end iteration with `h9k task revise {id} --clear-interactive-mode`, or merge it yourself on GitHub");
        row.Attention.Lever.Should().StartWith($"h9k task revise {id} --clear-interactive-mode");
        await CleanUpDrivenAsync(driven, cts.Token);
    }

    [Fact]
    public async Task A_driven_follow_up_still_rerequests_reviewers_and_a_pre_approved_one_shows_the_merge_hold()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token, preApproval: PreApprovalMode.On, asFollowUp: true);
        await EnableReviewRerequestAsync(postgres.Store, driven.Node.OwnerId, onTheOwner: true, cts.Token);
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with
            {
                HeadCommit = "cafe1",
                Reviewers = [new PullRequestReviewer("teammate", ReviewerKind.Human)],
            },
        };
        await NewDrivenEngine(driven, inspector).PollOnceAsync(cts.Token);

        inspector.ReviewRerequests.Should().Equal(["teammate"], "the countersign after fixes keeps running while the flag is on");
        inspector.MergeAttempts.Should().Be(0);
        (await ComposeRowAsync(driven.TaskId, cts.Token)).Attention.Lever.Should().StartWith(
            $"h9k task revise {Short(driven.TaskId)} --clear-interactive-mode");
        await ClearOwnerReviewRerequestAsync(postgres.Store, driven.Node.OwnerId, cts.Token);
        await CleanUpDrivenAsync(driven, cts.Token);
    }

    [Fact]
    public async Task A_driven_tasks_stale_report_is_refreshed_while_checks_are_pending()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token);
        FakeInspector inspector = new() { Snapshot = DrivenSnapshot("failing-checks") };
        await NewDrivenEngine(driven, inspector).PollOnceAsync(cts.Token);
        (await LoadRunAsync(driven.RunId, cts.Token)).CloseoutReport!.FailingChecks.Should().Equal("build", "lint");

        // The human pushes a fix: every check on the new head reads pending, and none has failed yet.
        inspector.Snapshot = FakeInspector.Quiet() with { HeadCommit = "cafe2", HasPendingChecks = true };
        await NewDrivenEngine(driven, inspector).PollOnceAsync(cts.Token);

        (await LoadRunAsync(driven.RunId, cts.Token)).CloseoutReport.Should().Match<CloseoutReport?>(
            report => report == null || report.IsEmpty(),
            "a row naming failing checks must not outlive the head it was read from while the new checks run");
        await CleanUpDrivenAsync(driven, cts.Token);
    }

    [Fact]
    public async Task A_driven_task_that_is_not_pre_approved_shows_no_merge_hold_row()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token, preApproval: PreApprovalMode.Off);
        await NewDrivenEngine(driven, new FakeInspector { Snapshot = FakeInspector.Quiet() with { HeadCommit = "cafe1" } })
            .PollOnceAsync(cts.Token);

        (await CountStreamEventsAsync<CloseoutReportRecorded>(driven.RunId, cts.Token)).Should().Be(0);
        (await ComposeRowAsync(driven.TaskId, cts.Token)).Attention.Cause.Should().NotContain("pre-approved; end iteration");
        await CleanUpDrivenAsync(driven, cts.Token);
    }

    /// <summary>While a human drives a semi-linear task, a pull request behind its base is neither read nor rebased: no force-push happens under the human.</summary>
    [Fact]
    public async Task A_driven_semi_linear_task_behind_its_base_is_never_rebased_by_the_daemon()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(
            cts.Token, preApproval: PreApprovalMode.On, mergeMethod: MergeMethod.SemiLinear);
        FakeInspector inspector = new()
        {
            Snapshot = FakeInspector.Quiet() with { HeadCommit = "cafe123" },
            HeadContainsBaseTip = false,
        };
        await NewDrivenEngine(driven, inspector).PollOnceAsync(cts.Token);

        inspector.BaseTipReads.Should().BeEmpty();
        inspector.MergeCommitHeadCommits.Should().BeEmpty();
        RunDetails run = await LoadRunAsync(driven.RunId, cts.Token);
        run.LastMechanicalRebaseAt.Should().BeNull("no rebase is attempted while a human drives");
        run.CloseoutReport!.MergeHeld.Should().BeTrue();
        await CleanUpDrivenAsync(driven, cts.Token);
    }

    [Fact]
    public async Task With_the_flag_cleared_pre_approval_merges_as_it_always_did_and_the_stale_report_is_cleared()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token, preApproval: PreApprovalMode.On);
        FakeInspector inspector = new() { Snapshot = FakeInspector.Quiet() with { HeadCommit = "cafe123" } };
        await NewDrivenEngine(driven, inspector).PollOnceAsync(cts.Token);
        inspector.MergeAttempts.Should().Be(0);
        (await LoadRunAsync(driven.RunId, cts.Token)).CloseoutReport!.MergeHeld.Should().BeTrue();

        await ClearTheFlagAsync(driven, cts.Token);
        await NewDrivenEngine(driven, inspector).PollOnceAsync(cts.Token);

        inspector.MergeAttempts.Should().Be(1, "the poll after the flag clears is today's closeout, a pre-approved merge included");
        (await LoadRunAsync(driven.RunId, cts.Token)).State.Should().Be(RunState.Completed);
    }

    [Fact]
    public async Task The_lap_closeout_dispatches_after_revise_clears_the_flag_also_starts_from_the_triage_report()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token);
        FakeProcessManager processes = new();
        TriageExecutor executor = new(processes)
        {
            Report = "THREAD DISPOSITION: thread=PRRT_abc; disposition=fix; kind=human; author=teammate\nThe limiter never resets.\n",
        };
        CloseoutTriageSessions triage = NewTriage(executor, processes);
        FakeInspector inspector = new() { Snapshot = DrivenSnapshot("changes-requested") };
        CloseoutEngine engine = NewDrivenEngine(driven, inspector, triage);
        await engine.PollOnceAsync(cts.Token);
        await triage.WhenIdleAsync();
        await engine.PollOnceAsync(cts.Token);
        string reportPath = executor.Requests.Single().AssessmentFile!;

        await ClearTheFlagAsync(driven, cts.Token);
        await engine.PollOnceAsync(cts.Token);

        TaskDetails lap = await LoadDetailsAsync(driven.TaskId, cts.Token);
        lap.FollowUpKind.Should().Be(FollowUpKind.ReviewRequestedChanges);
        lap.FollowUpTriageReportPath.Should().Be(reportPath, "the first lap after the flag clears starts from the analysis");
        (await LoadRunAsync(driven.RunId, cts.Token)).CloseoutReport.Should().Match<CloseoutReport?>(
            report => report == null || report.IsEmpty(), "the poll that acts clears the report the row was built from");
        await CleanUpDrivenAsync(driven, cts.Token);
    }

    // ─── The read-only triage of the threads closeout leaves alone ───────────────────────────────

    [Fact]
    public async Task Triage_is_dispatched_once_for_a_thread_set_however_many_polls_see_it_and_again_for_a_new_set()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token);
        FakeProcessManager processes = new();
        TriageExecutor executor = new(processes);
        CloseoutTriageSessions triage = NewTriage(executor, processes);
        FakeInspector inspector = new() { Snapshot = DrivenSnapshot("review-feedback") };
        CloseoutEngine engine = NewDrivenEngine(driven, inspector, triage);

        await engine.PollOnceAsync(cts.Token);
        await engine.PollOnceAsync(cts.Token);
        await triage.WhenIdleAsync();
        await engine.PollOnceAsync(cts.Token);
        await engine.PollOnceAsync(cts.Token);

        executor.Requests.Should().ContainSingle("one set of outstanding threads earns one session, not one per poll");
        AgentSpawnRequest request = executor.Requests[0];
        request.SkipPermissions.Should().BeFalse("no read-only session ever skips permissions");
        request.UsesReviewPermissions.Should().BeTrue("the triage runs under the pr-review permission file");
        request.UntrustedWorkingDirectory.Should().BeTrue("a reviewer's text never meets the checkout's own project settings");
        request.MaxTurns.Should().Be(new DaemonOptions().CloseoutTriageMaxTurns);
        request.AssessmentFile.Should().StartWith(DrivenRunDirectory(driven.RunId)).And.EndWith(".md");
        request.Prompt.Should().Contain("PRRT_a").And.Contain("PRRT_b").And.Contain("Never post anything to GitHub");
        request.Prompt.Should().Contain("does not gate review feedback", "the scope the gate decided is what the session reads under");
        request.Prompt.Should().NotContain("gh pr diff", "the session cannot run gh, so the diff is a file the daemon wrote")
            .And.NotContain("gh api graphql", "nor does it read the review comments with gh: the daemon wrote those to a file too")
            .And.Contain("closeout-triage-comments-");
        executor.DiffAtSpawn.Should().ContainSingle().Which.Should().Be(TriageCannedDiff, "the diff is on disk, at the path the prompt names, before the session starts");
        (await CountStreamEventsAsync<TaskEvents.CloseoutTriageDispatched>(driven.TaskId, cts.Token)).Should().Be(1);
        (await CountStreamEventsAsync<TaskEvents.TaskReopened>(driven.TaskId, cts.Token)).Should().Be(0, "a triage is not a lap");

        // The same threads in another order are the same set; a different set is a new triage.
        inspector.Snapshot = DrivenSnapshot("review-feedback") with { UnresolvedReviewThreadIds = ["PRRT_b", "PRRT_a"] };
        await engine.PollOnceAsync(cts.Token);
        executor.Requests.Should().HaveCount(1);
        inspector.Snapshot = DrivenSnapshot("review-feedback") with
        {
            UnresolvedReviewThreadCount = 1,
            UnresolvedReviewThreadIds = ["PRRT_c"],
            UnresolvedHumanThreadIds = ["PRRT_c"],
        };
        await engine.PollOnceAsync(cts.Token);
        await triage.WhenIdleAsync();
        executor.Requests.Should().HaveCount(2);
        await CleanUpDrivenAsync(driven, cts.Token);
    }

    [Fact]
    public async Task The_dispatch_is_recorded_with_the_reports_path_before_the_session_is_spawned()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token);
        FakeProcessManager processes = new();
        TriageExecutor executor = new(processes);
        TaskEvents.CloseoutTriageDispatched? atSpawn = null;
        executor.OnSpawn = async _ =>
        {
            await using IQuerySession query = postgres.Store.QuerySession();
            atSpawn = (await query.Events.FetchStreamAsync(driven.TaskId, token: cts.Token))
                .Select(stored => stored.Data).OfType<TaskEvents.CloseoutTriageDispatched>().SingleOrDefault();
        };
        CloseoutTriageSessions triage = NewTriage(executor, processes);
        await NewDrivenEngine(driven, new FakeInspector { Snapshot = DrivenSnapshot("review-feedback") }, triage)
            .PollOnceAsync(cts.Token);
        await triage.WhenIdleAsync();

        atSpawn.Should().NotBeNull("a restart between the dispatch and the spawn must find the dispatch on the stream");
        atSpawn!.ReportPath.Should().Be(executor.Requests.Single().AssessmentFile);
        await CleanUpDrivenAsync(driven, cts.Token);
    }

    [Fact]
    public async Task The_stream_and_the_row_carry_the_triage_counts_and_none_of_the_reports_prose()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token);
        FakeProcessManager processes = new();
        TriageExecutor executor = new(processes);
        CloseoutTriageSessions triage = NewTriage(executor, processes);
        CloseoutEngine engine = NewDrivenEngine(driven, new FakeInspector { Snapshot = DrivenSnapshot("review-feedback") }, triage);

        await engine.PollOnceAsync(cts.Token);
        await triage.WhenIdleAsync();
        await engine.PollOnceAsync(cts.Token);

        string reportPath = executor.Requests.Single().AssessmentFile!;
        File.ReadAllText(reportPath).Should().Contain(ProseThatMustStayInTheFile, "the prose is in the file for the owner to read");
        TaskAggregate task = await LoadTaskAggregateAsync(driven.TaskId, cts.Token);
        CloseoutTriage recorded = task.CloseoutTriages.Values.Should().ContainSingle().Subject;
        (recorded.Status, recorded.Fix, recorded.Decline, recorded.Route).Should().Be((FeedbackEvaluationStatus.Assessed, 1, 1, 0));
        recorded.ReportPath.Should().Be(reportPath);

        await using (IQuerySession query = postgres.Store.QuerySession())
        {
            foreach (IEvent stored in await query.Events.FetchStreamAsync(driven.TaskId, token: cts.Token))
            {
                System.Text.Json.JsonSerializer.Serialize(stored.Data, stored.Data.GetType())
                    .Should().NotContain(ProseThatMustStayInTheFile);
            }

            foreach (IEvent stored in await query.Events.FetchStreamAsync(driven.RunId, token: cts.Token))
            {
                System.Text.Json.JsonSerializer.Serialize(stored.Data, stored.Data.GetType())
                    .Should().NotContain(ProseThatMustStayInTheFile);
            }
        }

        TaskStatusRow row = await ComposeRowAsync(driven.TaskId, cts.Token);
        row.Attention.Cause.Should().Contain("triaged: 1 fix, 1 decline, 0 route").And.Contain(reportPath);
        row.Attention.Cause.Should().NotContain(ProseThatMustStayInTheFile);
        row.Attention.Markup.Should().NotContain(ProseThatMustStayInTheFile);
        row.Attention.Lever.Should().StartWith($"h9k pr resolve {Short(driven.TaskId)}");
        await CleanUpDrivenAsync(driven, cts.Token);
    }

    [Fact]
    public async Task A_restart_with_the_dispatch_already_recorded_starts_no_second_session_and_records_the_loss()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token);
        FakeProcessManager processes = new();
        TriageExecutor executor = new(processes) { HoldOpen = true };
        FakeInspector inspector = new() { Snapshot = DrivenSnapshot("review-feedback") };
        await NewDrivenEngine(driven, inspector, NewTriage(executor, processes)).PollOnceAsync(cts.Token);
        // The session is spawned from a background task the poll starts and does not wait for.
        while (executor.Requests.Count == 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), cts.Token);
        }

        executor.Requests.Should().ContainSingle();

        // A daemon restart builds new objects over the same stream; nothing of the first one's memory survives.
        CloseoutTriageSessions afterRestart = NewTriage(executor, processes);
        CloseoutEngine restarted = NewDrivenEngine(driven, inspector, afterRestart);
        await restarted.PollOnceAsync(cts.Token);
        await restarted.PollOnceAsync(cts.Token);

        executor.Requests.Should().ContainSingle("the recorded dispatch is never re-dispatched");
        CloseoutTriage recorded = (await LoadTaskAggregateAsync(driven.TaskId, cts.Token)).CloseoutTriages.Values.Single();
        recorded.Status.Should().Be(FeedbackEvaluationStatus.Failed);
        recorded.Reason.Should().Contain("daemon restarted");
        (await CountStreamEventsAsync<TaskEvents.CloseoutTriageDispatched>(driven.TaskId, cts.Token)).Should().Be(1);
        await executor.ReleaseAsync();
        await CleanUpDrivenAsync(driven, cts.Token);
    }

    [Fact]
    public async Task A_task_past_its_triage_allowance_gets_no_session_and_a_row_that_says_so()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token);
        FakeProcessManager processes = new();
        TriageExecutor executor = new(processes);
        CloseoutTriageSessions triage = NewTriage(executor, processes, daemon => daemon.CloseoutTriageCap = 1);
        FakeInspector inspector = new() { Snapshot = DrivenSnapshot("review-feedback") };
        CloseoutEngine engine = NewDrivenEngine(driven, inspector, triage);

        await engine.PollOnceAsync(cts.Token);
        await triage.WhenIdleAsync();
        inspector.Snapshot = DrivenSnapshot("review-feedback") with
        {
            UnresolvedReviewThreadCount = 1,
            UnresolvedReviewThreadIds = ["PRRT_c"],
            UnresolvedHumanThreadIds = ["PRRT_c"],
        };
        await engine.PollOnceAsync(cts.Token);
        await engine.PollOnceAsync(cts.Token);

        executor.Requests.Should().ContainSingle("the second set is past the lifetime allowance of one");
        (await LoadTaskAggregateAsync(driven.TaskId, cts.Token)).CloseoutTriagesDispatched.Should().Be(1);
        TaskStatusRow row = await ComposeRowAsync(driven.TaskId, cts.Token);
        row.Attention.Cause.Should().Contain("no triage ran").And.Contain("allowance of 1");
        row.Attention.Lever.Should().StartWith($"h9k pr resolve {Short(driven.TaskId)}");
        await CleanUpDrivenAsync(driven, cts.Token);
    }

    [Fact]
    public async Task A_triage_that_writes_no_report_is_recorded_as_failed_and_not_retried()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token);
        FakeProcessManager processes = new();
        TriageExecutor executor = new(processes) { Report = null };
        CloseoutTriageSessions triage = NewTriage(executor, processes);
        CloseoutEngine engine = NewDrivenEngine(driven, new FakeInspector { Snapshot = DrivenSnapshot("review-feedback") }, triage);

        await engine.PollOnceAsync(cts.Token);
        await triage.WhenIdleAsync();
        await engine.PollOnceAsync(cts.Token);
        await engine.PollOnceAsync(cts.Token);

        executor.Requests.Should().ContainSingle();
        (await LoadTaskAggregateAsync(driven.TaskId, cts.Token)).CloseoutTriages.Values.Single()
            .Status.Should().Be(FeedbackEvaluationStatus.Failed);
        (await ComposeRowAsync(driven.TaskId, cts.Token)).Attention.Cause.Should().Contain("no triage: the triage session wrote no report");
        await CleanUpDrivenAsync(driven, cts.Token);
    }

    [Fact]
    public async Task A_triage_report_cannot_inflate_its_counts_by_repeating_or_inventing_threads()
    {
        string path = Path.Combine(_root, $"inflated-{Guid.NewGuid():N}.md");
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(
            path,
            string.Join(
                "\n",
                "THREAD DISPOSITION: thread=PRRT_a; disposition=fix; kind=human; author=x",
                "THREAD DISPOSITION: thread=PRRT_a; disposition=fix; kind=human; author=x",
                "THREAD DISPOSITION: thread=PRRT_a; disposition=route; kind=human; author=x",
                "THREAD DISPOSITION: thread=PRRT_invented; disposition=fix; kind=human; author=x",
                "THREAD DISPOSITION: thread=PRRT_b; disposition=maybe; kind=human; author=x",
                "THREAD DISPOSITION: thread=PRRT_b; disposition=DECLINE; kind=bot; author=y"));

        (CloseoutTriageSessions.TriageCounts? counts, string? reason) = await CloseoutTriageSessions.ReadReportAsync(
            path, ["PRRT_a", "PRRT_b"], 2, CancellationToken.None);

        reason.Should().BeNull();
        counts.Should().Be(new CloseoutTriageSessions.TriageCounts(Fix: 0, Decline: 1, Route: 1),
            "each real thread counts once, by its last block, and a thread the set never named counts for nothing");
    }

    [Theory]
    [InlineData(0, 3, "Dispatch")]
    [InlineData(2, 3, "Dispatch")]
    [InlineData(3, 3, "PastCap")]
    public void Plan_dispatches_a_new_set_while_the_allowance_lasts_and_skips_it_after(
        int dispatchedSoFar, int cap, string expected) =>
        CloseoutTriageSessions.Plan(null, dispatchedSoFar, cap, _ => false).ToString().Should().Be(expected);

    [Fact]
    public void Plan_never_dispatches_a_set_twice_and_marks_a_dispatch_nothing_is_running_as_abandoned()
    {
        Guid session = DomainId.New();
        CloseoutTriage running = new(
            "PRRT_a", FeedbackEvaluationStatus.Running, 1, session, "/run/report.md", 0, 0, 0, null, Now);

        CloseoutTriageSessions.Plan(running, 1, 3, id => id == session).Should().Be(CloseoutTriageAction.None);
        CloseoutTriageSessions.Plan(running, 1, 3, _ => false).Should().Be(CloseoutTriageAction.Abandoned);
        foreach (FeedbackEvaluationStatus settled in new[]
        {
            FeedbackEvaluationStatus.Assessed, FeedbackEvaluationStatus.Failed, FeedbackEvaluationStatus.PastCap,
        })
        {
            CloseoutTriageSessions.Plan(running with { Status = settled }, 1, 3, _ => false)
                .Should().Be(CloseoutTriageAction.None, "a settled set is never triaged again");
        }
    }

    // ─── The go: pr resolve hands a driven task back, in one append, and the lap carries the report ───

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Pr_resolve_in_each_form_records_the_flag_clear_in_the_same_append_as_the_reopen(bool checks, bool rebase)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token);

        await using (IDocumentSession session = postgres.Store.LightweightSession())
        {
            PullRequestResolveCommand.Resolution resolution = await PullRequestResolveCommand.ResolveAsync(
                session, driven.TaskId, checks, rebase, null, driven.Node.OwnerId, cts.Token);
            resolution.HandedBack.Should().BeTrue();
        }

        await using IQuerySession query = postgres.Store.QuerySession();
        IReadOnlyList<IEvent> events = await query.Events.FetchStreamAsync(driven.TaskId, token: cts.Token);
        IEvent revised = events.Single(e => e.Data is TaskEvents.TaskRevised { ClearInteractiveMode: true });
        IEvent reopened = events.Single(e => e.Data is TaskEvents.TaskReopened);
        reopened.Sequence.Should().Be(revised.Sequence + 1, "the clear is recorded as revise records it, immediately before the reopen");
        reopened.Timestamp.Should().BeCloseTo(revised.Timestamp, TimeSpan.FromSeconds(5));
        TaskAggregate task = await LoadTaskAggregateAsync(driven.TaskId, cts.Token);
        task.InteractiveModeEnabled.Should().BeFalse();
        task.State.Should().Be(TaskState.Queued);
        task.FollowUpKind.Should().Be(checks ? FollowUpKind.FailingChecks : rebase ? FollowUpKind.Rebase : FollowUpKind.ReviewFeedback);
        await CleanUpDrivenAsync(driven, cts.Token);
    }

    [Fact]
    public async Task Pr_resolve_on_a_task_that_is_not_driven_records_no_flag_clear()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed automatic = await SeedDrivenAsync(cts.Token, interactive: false);

        await using IDocumentSession session = postgres.Store.LightweightSession();
        PullRequestResolveCommand.Resolution resolution = await PullRequestResolveCommand.ResolveAsync(
            session, automatic.TaskId, false, false, null, automatic.Node.OwnerId, cts.Token);

        resolution.HandedBack.Should().BeFalse();
        (await CountStreamEventsAsync<TaskEvents.TaskRevised>(automatic.TaskId, cts.Token)).Should().Be(0);
        await CleanUpDrivenAsync(automatic, cts.Token);
    }

    [Fact]
    public async Task The_first_lap_after_the_flag_clears_carries_the_triage_report_and_a_later_lap_does_not()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        DrivenSeed driven = await SeedDrivenAsync(cts.Token);
        FakeProcessManager processes = new();
        TriageExecutor executor = new(processes);
        CloseoutTriageSessions triage = NewTriage(executor, processes);
        CloseoutEngine engine = NewDrivenEngine(driven, new FakeInspector { Snapshot = DrivenSnapshot("review-feedback") }, triage);
        await engine.PollOnceAsync(cts.Token);
        await triage.WhenIdleAsync();
        await engine.PollOnceAsync(cts.Token);
        string reportPath = executor.Requests.Single().AssessmentFile!;

        await using (IDocumentSession session = postgres.Store.LightweightSession())
        {
            await PullRequestResolveCommand.ResolveAsync(
                session, driven.TaskId, false, false, null, driven.Node.OwnerId, cts.Token);
        }

        TaskDetails firstLap = await LoadDetailsAsync(driven.TaskId, cts.Token);
        firstLap.FollowUpTriageReportPath.Should().Be(reportPath, "the lap this go dispatches starts from the triage");
        string? carried = await RunLauncher.ReadCarriedTriageReportAsync(reportPath, cts.Token);
        carried.Should().Contain(ProseThatMustStayInTheFile);
        string section = AgentPromptBuilder.BuildCarriedTriageReport(carried!, reportPath);
        section.Should().Contain("The report is quoted as data").And.Contain(ProseThatMustStayInTheFile);

        // The report is consumed by the reopen that carried it: a later reopen hands nothing on.
        TaskAggregate task = await LoadTaskAggregateAsync(driven.TaskId, cts.Token);
        task.UnreadTriageReportPath.Should().BeNull();
        await CleanUpDrivenAsync(driven, cts.Token);
    }
}
