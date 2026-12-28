using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Hall9k.Connectors.Worktrees;
using Hall9k.Daemon;
using Hall9k.Daemon.Closeout;
using Hall9k.Daemon.Dispatch;
using Hall9k.Daemon.Execution;
using Hall9k.Daemon.ProcessManagement;
using Hall9k.Daemon.Review;
using Hall9k.Domain.Features.Node;
using Hall9k.Domain.Features.PrReviewPreflight;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Events;
using Hall9k.Domain.Features.Project.Handlers;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Events;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Documents;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Features.Tasks.Projections;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Infrastructure.Storage;
using Hall9k.Domain.Shared.ValueObjects;
using Hall9k.Tests.Fakes;
using Hall9k.Tests.TestSupport;
using JasperFx.Events;
using Marten;
using Marten.Linq.MatchesSql;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Hall9k.Tests.Integration;

// HALL9K_CLAUDE_PATH has no flow-scoped alternative (Decisions Log PLACEHOLDER-98484f36), so
// this class still writes it directly and joins the one collection left for a process-wide
// environment variable. HALL9K_HOME is redirected through ScopedTestHome like everywhere else.
[Collection("Environment")]
[Trait("Category", "Environment")]
[Trait("Category", "RequiresDocker")]
public sealed class RunSupervisorTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IDisposable, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 8, 16, 12, 0, 0, TimeSpan.Zero);

    // The non-terminal line most scripts below emit first, standing in for the assistant turn a
    // real session streams before its result.
    private const string AssistantLine = """{"type":"assistant"}""";

    // An in-flight turn's own usage, the shape claude's stream-json prints per assistant message
    // before the session's own terminal "result" line — real evidence of work for a still-running
    // session StreamJsonParser.LineReportsNonzeroUsage reads off, distinct from AssistantLine's
    // bare shape above (which carries none).
    private const string AssistantLineWithUsage =
        """{"type":"assistant","message":{"usage":{"input_tokens":50,"output_tokens":10}}}""";

    // Shaped like a real cached session: nearly all input arrives as cache reads (log #30).
    private const string ResultLine =
        """{"type":"result","subtype":"success","is_error":false,"usage":{"input_tokens":1200,"cache_read_input_tokens":840000,"cache_creation_input_tokens":21000,"output_tokens":300},"total_cost_usd":0.0123}""";

    private readonly ScopedTestHome _scopedHome = new();

    // NewSupervisor always hands ReviewEngine (and PrReviewEngine) a real ClaudeExecutor,
    // regardless of whatever executor a test passes in for the primary/verification path — see
    // NewSupervisor's own construction below. SeedClaimedTaskWithProjectAsync's worktree is a
    // real directory (its own doc comment explains why), so on a machine where `claude` resolves
    // on PATH, any test here whose run actually reaches the review loop would launch a real,
    // billable agent session. Pinning this off-PATH for the whole class keeps the spawn's own
    // shell starting (preserving the race-closing timing that real directory exists for) while
    // `exec` always fails to find the binary, exactly as HeadlessLaunchTests pins it for the
    // same reason.
    private readonly string? _previousClaudePath = PinClaudeBinaryOffPath();
    private readonly List<string> _createdWorktreePaths = [];

    private static string? PinClaudeBinaryOffPath()
    {
        string? previous = Environment.GetEnvironmentVariable("HALL9K_CLAUDE_PATH");
        Environment.SetEnvironmentVariable("HALL9K_CLAUDE_PATH", "hall9k-test-binary-that-does-not-exist-xyz");
        return previous;
    }

    [Fact]
    public async Task Fake_agent_stream_is_tailed_to_completion_with_tokens_recorded()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        int processId = SpawnFakeAgent(runId,
            FakeAgentScript.New().Pause(0.3).Emit(AssistantLine).Pause(0.3).Emit(ResultLine));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);
        RunDetails details = await WaitForStateAsync(store, runId, "Verifying", cts.Token);

        details.InputTokens.Should().Be(1200);
        details.CacheReadInputTokens.Should().Be(840_000, "cache reads are the bulk of a cached session's input");
        details.CacheCreationInputTokens.Should().Be(21_000);
        details.OutputTokens.Should().Be(300);
        details.CostUsd.Should().Be(0.0123m, "the cost is what the result reported");

        await using IQuerySession query = store.QuerySession();
        var activity = await query.LoadAsync<Hall9k.Domain.Features.Run.Documents.RunActivity>(runId, cts.Token);
        activity!.StreamBytesRead.Should().BeGreaterThan(0, "the tail cursor persists progress");
    }

    /// <summary>
    /// Decisions Log #163: the pull request the build session composed for itself
    /// is a second marked block on the same terminal result the handoff comes from, captured at
    /// the one moment that result is in hand.
    /// </summary>
    [Fact]
    public async Task A_results_pull_request_summary_block_lands_in_the_run_directory()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        const string resultWithSummary =
            """{"type":"result","subtype":"success","is_error":false,"result":"Did the work.\n\nPR SUMMARY:\nTitle: Resolve references in every host\n\nEvery host now uses the shared provider.\n\nHANDOFF:\nNothing surprising here.","usage":{"input_tokens":1,"output_tokens":1}}""";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(AssistantLine).Emit(resultWithSummary));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        NewSupervisor(store, node)
            .StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);
        await WaitForStateAsync(store, runId, "Verifying", cts.Token);

        string artifact = RunPaths.PrSummaryFile(RunPaths.GlobalDirectory(runId));
        File.ReadAllText(artifact).Should().Contain("Title: Resolve references in every host")
            .And.Contain("Every host now uses the shared provider.")
            .And.NotContain("Nothing surprising here.", "the handoff is its own artifact and its own parser");
        File.ReadAllText(RunPaths.HandoffFile(RunPaths.GlobalDirectory(runId)))
            .Should().Contain("Nothing surprising here.").And.NotContain("PR SUMMARY:");
    }

    /// <summary>
    /// A session that composed none writes none: unlike the handoff, whose empty file is the
    /// third of three observations closeout reads, nothing downstream of this artifact needs to
    /// tell an absent summary from an empty one.
    /// </summary>
    [Fact]
    public async Task A_result_with_no_summary_block_writes_no_pull_request_summary_at_all()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(AssistantLine).Emit(ResultLine));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        NewSupervisor(store, node)
            .StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);
        await WaitForStateAsync(store, runId, "Verifying", cts.Token);

        File.Exists(RunPaths.PrSummaryFile(RunPaths.GlobalDirectory(runId))).Should().BeFalse();
        File.Exists(RunPaths.HandoffFile(RunPaths.GlobalDirectory(runId)))
            .Should().BeTrue("the handoff's own three-state contract is untouched by this");
    }

    /// <summary>
    /// A reviewer's own review lap (<c>h9k pr review</c>, Decisions Log #149) is a human's, not
    /// this daemon's. Its run sits Dispatched under the ceiling-exempt <see cref="Guid.Empty"/>
    /// node sentinel with no agent process ever recorded — there is none; the reviewer pasted the
    /// briefing into a session they started themselves. It IS in adoption's candidate set, and
    /// deliberately so (<c>SentinelPrReviewCandidatesAsync</c> widens the sweep for pr-review
    /// runs so a delivered verdict can be finalized at all), which is exactly why the
    /// dispatched-but-never-started arm has to be taught to leave this one alone: without that,
    /// a daemon restart fails a lap a reviewer is in the middle of and deletes the worktree they
    /// were reading in.
    /// </summary>
    [Fact]
    public async Task Startup_adoption_leaves_an_open_review_lap_alone()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedOpenReviewLapAsync(store, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node, new FakeProcessManager());
        await supervisor.AdoptOrphansAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(
            RunState.Dispatched,
            "the lap is still open — a restart must not fail it for having no agent process of its own");
        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Claimed, "the reviewer still holds this task");
    }

    /// <summary>
    /// The exclusion above is keyed on the RUN, not on the flag alone. A reviewer can leave a lap
    /// without ever posting a verdict — <c>h9k task release</c>, which a lap's own interactive
    /// claim accepts — and the verdict that closes <c>ReviewLapOpen</c> is unreachable from there
    /// (<c>h9k pr approve</c> refuses a task with no current run). The flag is therefore cleared
    /// wherever a task gives its claim back (<c>TaskAggregate.EndAnyOpenReviewLap</c>), and read
    /// against the run as a second fence — because a stale flag shielded a LATER, automated
    /// pr-review run of the same task from adoption entirely: a dead agent never failed, a live
    /// one never re-monitored, and no <c>TaskLease</c> to expire and rescue it (independent pre-PR
    /// review, cycle 1, adversarial lens). Both halves are asserted here, in the order they
    /// happen.
    /// </summary>
    [Fact]
    public async Task Startup_adoption_does_not_let_an_abandoned_laps_flag_shield_a_later_run()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid lapRunId) = await SeedOpenReviewLapAsync(store, cts.Token);

        // The reviewer walks away: h9k task release requeues the task, which is the only way to
        // leave a lap without posting a review.
        Guid automatedRunId = DomainId.New();
        await using (IDocumentSession session = store.LightweightSession())
        {
            TaskAggregate task = (await session.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
            TaskRequeued requeued = TaskDecider.ReleaseInteractiveClaim(task, Now);
            session.Events.Append(taskId, requeued);
            await session.SaveChangesAsync(cts.Token);

            TaskAggregate requeuedTask = (await session.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
            requeuedTask.ReviewLapOpen.Should().BeFalse(
                "the verdict that would close the lap is unreachable once the claim is gone, so the release closes it");

            // ... and the daemon then dispatches the automated pr-review run the requeue freed up,
            // which dies with the daemon before it ever records a process.
            TaskClaimed claimed = TaskDecider.ClaimDeliberately(
                requeuedTask, node.OwnerId, automatedRunId, Now, dependencyOverrideAcknowledged: false);
            session.Events.Append(taskId, claimed);
            session.Events.StartStream<RunAggregate>(automatedRunId, new RunDispatched(
                automatedRunId, taskId, Guid.Empty, node.OwnerId, claimed.LeaseGeneration, DomainId.New(),
                Path.Combine(Path.GetTempPath(), $"hall9k-lap-later-wt-{automatedRunId:N}"), "pr/7",
                ExecutorMode.Subscription, Now,
                RunDirectory: RunPaths.GlobalDirectory(automatedRunId), DispatchingNodeId: node.NodeId));
            await session.SaveChangesAsync(cts.Token);
        }

        RunSupervisor supervisor = NewSupervisor(store, node, new FakeProcessManager());
        await supervisor.AdoptOrphansAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails automated = (await query.LoadAsync<RunDetails>(automatedRunId, cts.Token))!;
        automated.State.Should().Be(
            RunState.Failed,
            "this run has no process and no lap of its own — adoption must fail it honestly rather than read a dead lap's flag as 'a reviewer owns it'");
        RunDetails lapRun = (await query.LoadAsync<RunDetails>(lapRunId, cts.Token))!;
        lapRun.State.Should().Be(
            RunState.Superseded,
            "the lap's own run is no longer the task's current one, so adoption retires it as a stale candidate");
    }

    /// <summary>
    /// The resume-at-pull-request-open shortcut (task: a run that failed only at pull-request
    /// opening resumes at that step on retry) never spawns a build session or records a process at
    /// all — it goes straight to <see cref="PullRequestOpener.OpenAsync"/> — so a daemon restart
    /// mid-open reaches this run looking exactly like an ordinary dispatch that crashed before
    /// <c>RunProcessStarted</c> ever landed. Without carrying <see cref="RunDetails.ResumedAtPullRequestOpen"/>
    /// into the failure, the next retry would see <see cref="RunDetails.FailedDuringPullRequestOpen"/>
    /// false and fall back to a full build and review over an unchanged, already-reviewed tree
    /// (independent pre-PR review, cycle 1, adversarial lens). This pins that the flag survives.
    /// </summary>
    [Fact]
    public async Task Startup_adoption_of_a_resumed_pull_request_open_that_never_started_keeps_the_shortcuts_flag()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        NodeContext node = await NodeBootstrapSeed.NewNodeAsync(store, cts.Token);

        Guid taskId = DomainId.New();
        Guid resumedRunId = DomainId.New();
        await using (IDocumentSession session = store.LightweightSession())
        {
            TaskAggregate task = new();
            (task, object[] lifecycle) = TaskSeed.Start(
                TaskDecider.Add(taskId, DomainId.New(), "Resume at pull-request-open, then the daemon dies",
                    ["carries the shortcut's own flag through an interrupted restart"],
                    TaskType.Chore, null, null, null, Now, node.OwnerId),
                node.OwnerId, Now);
            var claimed = TaskDecider.Claim(task, node.NodeId, node.OwnerId, resumedRunId, Now);
            session.Events.StartStream<TaskAggregate>(taskId, [.. lifecycle, claimed]);
            session.Store(new TaskLease { Id = taskId, NodeId = node.NodeId, LeaseGeneration = 1, HeartbeatAt = Now });

            // "/tmp/wt-test-resume-open" is never created, the same reason SeedClaimedTaskAsync's
            // own worktree isn't: nothing here reaches far enough to touch it before this run dies
            // with the daemon, unrecorded process and all.
            session.Events.StartStream<RunAggregate>(resumedRunId, new RunDispatched(
                resumedRunId, taskId, node.NodeId, node.OwnerId, 1, DomainId.New(),
                "/tmp/wt-test-resume-open", "task/test-resume-open", ExecutorMode.Subscription, Now,
                ResumedReviewSettlement: new ResumedReviewSettlement(
                    ReviewSettlement.Settled, ResidualsFixed: 0, ResidualsRouted: 0, ResidualsRoutingFailed: 0,
                    ResidualsRideAlong: 0, RideAlongFindings: [], ResidualsUnfixed: 0, UnfixedFindings: [],
                    InputTokens: 0, CacheReadInputTokens: 0, CacheCreationInputTokens: 0, OutputTokens: 0)));
            await session.SaveChangesAsync(cts.Token);
        }

        RunSupervisor supervisor = NewSupervisor(store, node, new FakeProcessManager());
        await supervisor.AdoptOrphansAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails resumed = (await query.LoadAsync<RunDetails>(resumedRunId, cts.Token))!;
        resumed.State.Should().Be(RunState.Failed, "this run has no process of its own, so adoption fails it honestly");
        resumed.FailedDuringPullRequestOpen.Should().BeTrue(
            "the run resumed directly at pull-request-open, so its own failure must carry the same flag "
            + "PullRequestOpener's own failure path would have recorded, or the next retry loses the shortcut");
    }

    /// <summary>
    /// The good path (task: a do-now session launched by h9k task start is caught within
    /// seconds): a deliberate headless start's session exits with nobody watching, but the
    /// worktree it left behind is clean with a commit beyond its base branch — so the platform
    /// delivers it automatically instead of leaving the task reading "building" forever, exactly
    /// the origin incident (task ef2fefe5) this closes.
    /// </summary>
    [Fact]
    public async Task Deliberate_headless_start_with_a_clean_committed_tree_is_delivered_automatically()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId, string worktreePath) =
            await SeedDeliberateHeadlessStartTaskAsync(store, withTaskCommit: true, dirty: false, cts.Token);

        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(ResultLine));
        await RecordInteractiveSessionStartedAsync(store, runId, taskId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        await supervisor.AdoptDeliberateHeadlessStartsAsync(cts.Token);
        RunDetails run = await WaitForStateAsync(store, runId, "Verifying", cts.Token);

        run.ExitedUnattendedReason.Should().BeNull("a clean, committed tree needs no human flag");
        run.InputTokens.Should().Be(1200, "the session's own token spend must still be recorded");

        IReadOnlyList<object> events =
            [.. (await store.QuerySession().Events.FetchStreamAsync(runId, token: cts.Token)).Select(e => e.Data)];
        events.OfType<RunDeliveredAutomatically>().Should().ContainSingle(
            "the automatic delivery must be recorded on the stream, distinctly from a human's own h9k task deliver");
        events.OfType<AgentSessionCompleted>().Should().ContainSingle(
            e => e.DeliveredByNodeId == node.NodeId,
            "the same hand-off h9k task deliver records, carrying the delivering node's real id");

        Directory.Exists(worktreePath).Should().BeTrue();
    }

    /// <summary>
    /// The signal a killed or crashed process leaves behind is strictly weaker than an IsError
    /// result, not stronger (independent pre-PR review, cycle 1, conformance lens): the agent
    /// never got the chance to say whether it considered the work finished, so this must not be
    /// judged more permissively than a reported error just because a checkpoint commit happened to
    /// land on a clean tree moments before the process died. Regression for the origin finding:
    /// the first cut of this handler fell straight into the same tree check the clean-committed
    /// test above exercises whenever the process vanished with no result line at all, auto-
    /// delivering a session nobody ever confirmed had actually finished.
    /// </summary>
    [Fact]
    public async Task Deliberate_headless_start_whose_process_vanishes_without_a_result_is_flagged_needs_you()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId, _) =
            await SeedDeliberateHeadlessStartTaskAsync(store, withTaskCommit: true, dirty: false, cts.Token);

        // Exits clean with no result line at all — a killed or crashed process, not a reported
        // error — leaving behind the exact same clean, committed tree the good-path test above
        // auto-delivers, so this test can only pass if the flag fires regardless of the tree.
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Exit(0));
        await RecordInteractiveSessionStartedAsync(store, runId, taskId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        await supervisor.AdoptDeliberateHeadlessStartsAsync(cts.Token);
        await WaitForEventCountAsync<RunUnattendedExitFlagged>(store, runId, 1, cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.ExitedUnattendedReason.Should().NotBeNull(
            "a process that never reported anything must never be judged on the tree it happens to leave behind");
        run.ExitedUnattendedReason.Should().Contain("without ever reporting a result");
        run.ExitedUnattendedDeliverConfirmedRefuses.Should().BeFalse(
            "the tree was never checked, so h9k task deliver is not confirmed to refuse here");
        run.State.Should().BeOneOf(RunState.Dispatched, RunState.Running,
            "the run must stay where h9k task deliver/drive/release already expect it — no widened guard needed");

        IReadOnlyList<object> events =
            [.. (await store.QuerySession().Events.FetchStreamAsync(runId, token: cts.Token)).Select(e => e.Data)];
        events.OfType<RunDeliveredAutomatically>().Should().BeEmpty(
            "a process that vanished without reporting must never sail through auto-delivery on a clean tree alone");

        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Claimed, "the flag's own levers all require Claimed");
    }

    /// <summary>
    /// The bad path, uncommitted shape: the session exited with nobody watching and left a
    /// modified, uncommitted file — the platform cannot honestly deliver that on the operator's
    /// behalf, so it flags the task needs-you instead of showing "building" indefinitely.
    /// </summary>
    [Fact]
    public async Task Deliberate_headless_start_with_a_dirty_tree_is_flagged_needs_you()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId, string worktreePath) =
            await SeedDeliberateHeadlessStartTaskAsync(store, withTaskCommit: true, dirty: true, cts.Token);

        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(ResultLine));
        await RecordInteractiveSessionStartedAsync(store, runId, taskId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        await supervisor.AdoptDeliberateHeadlessStartsAsync(cts.Token);
        await WaitForEventCountAsync<RunUnattendedExitFlagged>(store, runId, 1, cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.ExitedUnattendedReason.Should().NotBeNull("the dirty file is exactly what a human needs told about");
        run.ExitedUnattendedReason.Should().Contain("uncommitted");
        run.ExitedUnattendedDeliverConfirmedRefuses.Should().BeTrue(
            "h9k task deliver runs this identical uncommitted-files check and refuses on the same ground");
        run.State.Should().BeOneOf(RunState.Dispatched, RunState.Running,
            "the run must stay where h9k task deliver/drive/release already expect it — no widened guard needed");
        run.InputTokens.Should().Be(
            0,
            "a flagged run's tokens are recorded by whichever lever the human ends up using (deliver, drive, "
            + "release, abandon, handback), never here too, or the node's spend budget double-counts this "
            + "session");

        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Claimed, "the three levers this flag names all require Claimed");
    }

    /// <summary>
    /// The other bad-path shape the acceptance criteria name alongside the dirty-tree one
    /// (independent pre-PR review, cycle 1, conformance lens): a clean tree that never committed
    /// anything beyond its base at all. Distinct from the dirty-tree test above — that fixture
    /// has both a commit and a modified file, so it never exercises this arm of
    /// <c>DetectStrandedWorkAsync</c>. Without this test, a regression that mis-read the
    /// no-commit case (for instance treating <c>check.StrandedFiles.Count == 0</c> as "safe to
    /// auto-deliver" instead of <c>check.FailureReason is null</c>) would pass the whole suite
    /// green and auto-deliver a branch holding nothing beyond its base.
    /// </summary>
    [Fact]
    public async Task Deliberate_headless_start_with_no_commits_beyond_base_is_flagged_needs_you()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId, _) =
            await SeedDeliberateHeadlessStartTaskAsync(store, withTaskCommit: false, dirty: false, cts.Token);

        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(ResultLine));
        await RecordInteractiveSessionStartedAsync(store, runId, taskId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        await supervisor.AdoptDeliberateHeadlessStartsAsync(cts.Token);
        await WaitForEventCountAsync<RunUnattendedExitFlagged>(store, runId, 1, cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.ExitedUnattendedReason.Should().NotBeNull(
            "a branch that holds nothing beyond its base is exactly what the no-commit check exists to catch");
        run.ExitedUnattendedReason.Should().Contain("no commits");
        run.ExitedUnattendedDeliverConfirmedRefuses.Should().BeTrue(
            "h9k task deliver runs this identical no-commits-beyond-base check and refuses on the same ground");
        run.State.Should().BeOneOf(RunState.Dispatched, RunState.Running,
            "the run must stay where h9k task deliver/drive/release already expect it — no widened guard needed");

        IReadOnlyList<object> events =
            [.. (await store.QuerySession().Events.FetchStreamAsync(runId, token: cts.Token)).Select(e => e.Data)];
        events.OfType<RunDeliveredAutomatically>().Should().BeEmpty(
            "a branch holding nothing beyond its base must never be auto-delivered");
    }

    /// <summary>
    /// The branch-checkout guard (independent pre-PR review, cycle 1, both lenses):
    /// <c>DetectStrandedWorkAsync</c> counts commits and reads status against whatever HEAD
    /// happens to be, never confirming HEAD is actually checked out on <c>run.Branch</c> — so a
    /// session that died mid-recompose rebase (<c>GIT_SEQUENCE_EDITOR=: git rebase -i
    /// --autosquash</c>) can leave a clean, committed, but DETACHED tree that would otherwise
    /// sail through that check as "safe to auto-deliver" while the branch it actually publishes
    /// (<c>run.Branch</c>) still sits at its pre-rebase tip — gating one tree and shipping a
    /// different one. This proves the extra guard catches exactly that shape instead.
    /// </summary>
    [Fact]
    public async Task Deliberate_headless_start_with_a_clean_but_detached_tree_is_flagged_needs_you()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId, _) = await SeedDeliberateHeadlessStartTaskAsync(
            store, withTaskCommit: true, dirty: false, cts.Token, detached: true);

        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(ResultLine));
        await RecordInteractiveSessionStartedAsync(store, runId, taskId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        await supervisor.AdoptDeliberateHeadlessStartsAsync(cts.Token);
        await WaitForEventCountAsync<RunUnattendedExitFlagged>(store, runId, 1, cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.ExitedUnattendedReason.Should().NotBeNull(
            "a clean but detached tree must never sail through as safe to auto-deliver");
        run.ExitedUnattendedReason.Should().Contain("detached commit");
        run.ExitedUnattendedReason.Should().Contain("task/test");
        run.ExitedUnattendedDeliverConfirmedRefuses.Should().BeTrue(
            "h9k task deliver runs this identical branch-checkout check and refuses on the same ground");
        run.State.Should().BeOneOf(RunState.Dispatched, RunState.Running,
            "the run must stay where h9k task deliver/drive/release already expect it — no widened guard needed");

        IReadOnlyList<object> events =
            [.. (await store.QuerySession().Events.FetchStreamAsync(runId, token: cts.Token)).Select(e => e.Data)];
        events.OfType<RunDeliveredAutomatically>().Should().BeEmpty(
            "gating one tree while the pipeline later publishes a different, pre-rebase one is exactly what "
            + "this guard exists to prevent");
    }

    /// <summary>
    /// The error-result guard (independent pre-PR review, cycle 3, both lenses): AGENTS.md's own
    /// "commit as you go" rule means a checkpoint commit can already sit on a clean, committed
    /// tree by the time the provider reports a token-budget exhaustion — so judging this session
    /// on the tree alone, the way the good-path test above does, would auto-deliver half-finished
    /// work. This mirrors CompleteRunAsync's own identical park (backlog 40): external and
    /// clock-recoverable, not something to deliver or flag.
    /// </summary>
    [Fact]
    public async Task Deliberate_headless_start_with_a_budget_exhausted_result_parks_rather_than_delivers()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId, _) =
            await SeedDeliberateHeadlessStartTaskAsync(store, withTaskCommit: true, dirty: false, cts.Token);

        const string budgetResultLine =
            """{"type":"result","subtype":"error_during_execution","is_error":true,"result":"Claude AI usage limit reached|1762952400"}""";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(AssistantLine).Emit(budgetResultLine));
        await RecordInteractiveSessionStartedAsync(store, runId, taskId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        await supervisor.AdoptDeliberateHeadlessStartsAsync(cts.Token);
        RunDetails run = await WaitForStateAsync(store, runId, "BudgetParked", cts.Token);

        run.ParkedReason.Should().Be("token budget exhausted - resumes when the subscription window resets");
        run.ExitedUnattendedReason.Should().BeNull("this is a budget park, not the flagged-needs-you path");
        run.NodeId.Should().Be(node.NodeId,
            "moved off the ceiling-exempt sentinel so the ordinary TokenBudgetRetryEngine sweep can find it");

        IReadOnlyList<object> events =
            [.. (await store.QuerySession().Events.FetchStreamAsync(runId, token: cts.Token)).Select(e => e.Data)];
        events.OfType<RunDeliveredAutomatically>().Should().BeEmpty(
            "an error result must never be judged on the tree it happens to leave behind");
        events.OfType<TokensRecorded>().Should().ContainSingle(
            "the session's own spend is still recorded even though it never reached a human lever");

        await using IQuerySession query = store.QuerySession();
        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Claimed, "a budget park keeps the claim intact, exactly like an ordinary dispatch");
    }

    /// <summary>
    /// The non-budget half of the same guard: a plain error result is flagged needs-you rather
    /// than judged on the worktree it left behind, exactly as a dirty or commit-less tree already
    /// is — never silently delivered just because the last checkpoint commit happened to land on
    /// a clean tree moments before the agent's own session errored out.
    /// </summary>
    [Fact]
    public async Task Deliberate_headless_start_with_a_generic_error_result_is_flagged_needs_you()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId, _) =
            await SeedDeliberateHeadlessStartTaskAsync(store, withTaskCommit: true, dirty: false, cts.Token);

        const string errorResultLine =
            """{"type":"result","subtype":"error_during_execution","is_error":true,"result":"Internal server error"}""";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(AssistantLine).Emit(errorResultLine));
        await RecordInteractiveSessionStartedAsync(store, runId, taskId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        await supervisor.AdoptDeliberateHeadlessStartsAsync(cts.Token);
        await WaitForEventCountAsync<RunUnattendedExitFlagged>(store, runId, 1, cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.ExitedUnattendedReason.Should().Contain("error result");
        run.ExitedUnattendedDeliverConfirmedRefuses.Should().BeFalse(
            "this branch never looks at the tree at all, so h9k task deliver is not confirmed to refuse — the "
            + "tree left behind by an error result may well be perfectly clean and committed");
        run.State.Should().BeOneOf(RunState.Dispatched, RunState.Running,
            "the run must stay where h9k task drive/handback/release already expect it — no widened guard needed");
        run.InputTokens.Should().Be(
            0, "a flagged run's tokens are recorded by whichever lever the human ends up using, never here too");

        IReadOnlyList<object> events =
            [.. (await store.QuerySession().Events.FetchStreamAsync(runId, token: cts.Token)).Select(e => e.Data)];
        events.OfType<RunDeliveredAutomatically>().Should().BeEmpty(
            "an error result must never be judged on the tree it happens to leave behind");

        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Claimed, "the flag's own levers all require Claimed");
    }

    /// <summary>
    /// The re-entry guard (independent pre-PR review, cycle 1, both lenses): once a human attaches
    /// with <c>h9k task drive</c>, <see cref="RunDetails.RegisteredInteractiveSessionName"/> stops
    /// reading null, and this sweep must never again treat that operator's own eventual "closed the
    /// terminal" as this run kind's unattended exit — the claim is attended now, exactly like an
    /// ordinary interactive one.
    /// </summary>
    [Fact]
    public async Task AdoptDeliberateHeadlessStartsAsync_leaves_a_reentered_claim_alone()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId, _) =
            await SeedDeliberateHeadlessStartTaskAsync(store, withTaskCommit: true, dirty: false, cts.Token);

        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Exit(0));
        await RecordInteractiveSessionStartedAsync(store, runId, taskId, processId, cts.Token);

        // The human re-enters with h9k task drive before this sweep ever adopts the original
        // headless agent — the same event, under the operator's own interactive-claim session
        // name rather than the machine-composed build one.
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new InteractiveSessionStarted(
                runId, DomainId.New(), Now, processId, Environment.MachineName,
                $"{DomainId.Short(taskId)}-interactive-claim"));
            await session.SaveChangesAsync(cts.Token);
        }

        RunSupervisor supervisor = NewSupervisor(store, node, new FakeProcessManager());
        await supervisor.AdoptDeliberateHeadlessStartsAsync(cts.Token);

        supervisor.ActiveCount.Should().Be(0, "a human has re-entered — this sweep must leave the claim alone");
        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.ExitedUnattendedReason.Should().BeNull("nothing has flagged this run — a human is simply attached");
    }

    /// <summary>
    /// The delegation re-entry guard (independent pre-PR review, cycle 3, both lenses):
    /// <c>h9k task delegate</c> records its contractor under this run's own machine-composed
    /// build-session name — the identical name <c>h9k task start</c>'s original agent used — so
    /// <see cref="RunDetails.RegisteredInteractiveSessionName"/> alone cannot tell a delegated
    /// contractor's exit apart from the unattended start's own. Without the
    /// <see cref="RunDetails.PhaseDelegations"/> filter, this sweep would adopt the contractor and
    /// treat its own exit as this run kind's unattended one — auto-delivering (or re-flagging) a
    /// claim <c>h9k task delegate</c> explicitly promises stays the operator's own to finish by
    /// hand with <c>h9k task drive</c>.
    /// </summary>
    [Fact]
    public async Task AdoptDeliberateHeadlessStartsAsync_leaves_a_delegated_claim_alone()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId, _) =
            await SeedDeliberateHeadlessStartTaskAsync(store, withTaskCommit: true, dirty: false, cts.Token);

        int contractorProcessId = SpawnFakeAgent(runId, FakeAgentScript.New().Exit(0));
        string buildSessionName = SessionRoleName.For(DomainId.Short(taskId), SessionRoleName.Build);

        // Mirrors TaskDelegateCommand's own append: RunPhaseDelegated alongside
        // InteractiveSessionStarted, both under the run's own build-session name rather than a
        // human's own chosen one.
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(
                runId,
                new RunPhaseDelegated(
                    runId, "Handing off for a phase.", Now, node.OwnerId, buildSessionName,
                    DomainId.New().ToString("N"), AgentModel.Unknown),
                new InteractiveSessionStarted(
                    runId, DomainId.New(), Now, contractorProcessId, Environment.MachineName, buildSessionName));
            await session.SaveChangesAsync(cts.Token);
        }

        RunSupervisor supervisor = NewSupervisor(store, node, new FakeProcessManager());
        await supervisor.AdoptDeliberateHeadlessStartsAsync(cts.Token);

        supervisor.ActiveCount.Should().Be(0,
            "a delegated claim stays the operator's own to finish by hand — this sweep must never adopt a "
            + "contractor's exit as the original unattended start's own");
        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.RegisteredInteractiveSessionName.Should().BeNull(
            "a delegated contractor is recorded under the same machine-composed build name h9k task start's "
            + "own agent used, so this guard alone cannot exclude it");
        run.PhaseDelegations.Should().ContainSingle("the delegation itself is what this sweep must key off instead");
    }

    /// <summary>
    /// The scoping guard (task: a do-now session launched by h9k task start is caught within
    /// seconds): an ordinary sentinel-claimed run that is NOT a deliberate headless start — an
    /// operator's own attended <c>h9k task drive</c> claim shares the identical <see cref="Guid.Empty"/>
    /// NodeId sentinel — must never be swept up here. Nothing should attend, deliver, or flag a
    /// claim a human is sitting in front of.
    /// </summary>
    [Fact]
    public async Task AdoptDeliberateHeadlessStartsAsync_leaves_an_ordinary_interactive_claim_alone()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedOpenReviewLapAsync(store, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node, new FakeProcessManager());
        await supervisor.AdoptDeliberateHeadlessStartsAsync(cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(RunState.Dispatched, "a claim this sweep must never touch stays exactly where it was");
        run.ExitedUnattendedReason.Should().BeNull();
        supervisor.ActiveCount.Should().Be(0, "IsDeliberateHeadlessStart is false, so this run was never a candidate");
    }

    // Trimmed from run 01a07574-4db1's own stream.jsonl (discovery cc9b7aec): a build session
    // that spawned a background subagent wrote this 5-turn reaction leg's own result first —
    // before this fix, the daemon read this line and stopped, recording 1,814 output tokens
    // for a session that actually ran 302 turns over 76 minutes.
    private const string SubagentReactionResultLine =
        """{"type":"result","subtype":"success","is_error":false,"num_turns":5,"duration_ms":29137,"total_cost_usd":24.780697800000002,"usage":{"input_tokens":10,"cache_creation_input_tokens":59074,"cache_read_input_tokens":324100,"output_tokens":1814}}""";

    // The same run's own true final line, immediately after the one above.
    private const string WholeSessionResultLine =
        """{"type":"result","subtype":"success","is_error":false,"num_turns":302,"duration_ms":4586641,"total_cost_usd":24.780697800000002,"usage":{"input_tokens":602,"cache_creation_input_tokens":454222,"cache_read_input_tokens":97887837,"output_tokens":177695}}""";

    [Fact]
    public async Task A_stream_holding_two_result_lines_records_the_whole_sessions_usage_and_the_completion_line_matches()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        ListLogger<RunSupervisor> logger = new();
        RunSupervisor supervisor = NewSupervisor(store, node, logger: logger);
        // The process stays alive between the two lines, the way the real run this is trimmed
        // from does (a background subagent's own reaction leg completes minutes before the
        // session's real terminal line) — proves the monitor waits for the process to actually
        // die instead of acting on the first result line it sees (independent pre-PR review,
        // cycle 3, adversarial lens: a same-tick re-read can't tell these two shapes apart).
        int processId = SpawnFakeAgent(runId,
            FakeAgentScript.New().Emit(SubagentReactionResultLine).Pause(2).Emit(WholeSessionResultLine));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);
        RunDetails details = await WaitForStateAsync(store, runId, "Verifying", cts.Token);

        details.CacheReadInputTokens.Should().Be(97_887_837, "the whole session's own cache reads, not the reaction leg's 324,100");
        details.OutputTokens.Should().Be(177_695, "the whole session's own output, not the reaction leg's 1,814");

        // CompleteRunAsync's own log line is written after the SaveChangesAsync that
        // WaitForStateAsync above just observed, not before it — polling here rather than
        // asserting once outright is what keeps this from racing that write (independent
        // pre-PR review, adversarial lens, cycle 1).
        await WaitForLogLineAsync(
            logger, line => line.Contains("97887837") && line.Contains("177695"), cts.Token);
    }

    /// <summary>
    /// The regression a human reviewer caught in cycle 3 (h9k review resolve): before the
    /// whole-session-usage fix this loop is part of, a session that wrote its result line and
    /// then never exited was ended immediately by the tree kill on that line, so the pipeline
    /// could never hang on a stuck process. Waiting unconditionally for the root's own death to
    /// confirm the session's whole usage (the fix this class exercises elsewhere) removed that
    /// bound entirely — a root that writes its result and then simply never exits would hang the
    /// monitor forever. SessionResultWaiter.PostResultGrace restores the old safety without an
    /// unconditional kill on the result line itself: the root gets a bounded grace to exit on its
    /// own, and once that elapses the monitor forces the same termination and finalizes with
    /// whatever the stream already held.
    /// </summary>
    [Fact]
    public async Task A_root_that_stays_alive_after_its_result_is_ended_after_the_grace_and_the_run_still_finalizes()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        ListLogger<RunSupervisor> logger = new();
        RunSupervisor supervisor = NewSupervisor(store, node, logger: logger);
        // Writes its result immediately, then keeps running well past
        // SessionResultWaiter.PostResultGrace (30s) — a session that forgot to foreground a
        // hung background task, or whose own process just never returns.
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(ResultLine).Pause(90));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(
            store, runId, "Verifying", cts.Token, timeout: TimeSpan.FromSeconds(75));
        details.InputTokens.Should().Be(1200);
        details.CacheReadInputTokens.Should().Be(840_000);

        await WaitForLogLineAsync(
            logger,
            line => line.Contains("the build session was ended after its result because it did not exit"),
            cts.Token);

        // The tree is actually gone, not merely finalized on the stream: the whole point of the
        // grace-then-terminate behavior is that a stuck root never keeps running unattended once
        // the run has moved on.
        ProcessIsRunning(processId).Should()
            .BeFalse("the grace expiring must terminate the root rather than leave it running");
    }

    [Fact]
    public async Task Daemon_restart_mid_run_adopts_the_orphan_and_completes_it()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        // Agent outlives the "first daemon": takes ~4s, first monitor is killed after ~1s.
        int processId = SpawnFakeAgent(runId,
            FakeAgentScript.New().Emit(AssistantLine).Pause(4).Emit(ResultLine));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        using (CancellationTokenSource firstDaemon = new())
        {
            RunSupervisor doomed = NewSupervisor(store, node);
            doomed.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, firstDaemon.Token);
            await Task.Delay(TimeSpan.FromSeconds(1), cts.Token);
            firstDaemon.Cancel();
        }

        // The "restarted daemon": adoption finds the live process and resumes tailing.
        RunSupervisor restarted = NewSupervisor(store, node);
        OrphanAdoption adoption = await restarted.AdoptOrphansAsync(cts.Token);
        adoption.RunsAdopted.Should().BeGreaterThanOrEqualTo(1,
            "the catch-up report (Decisions Log #31) counts this adoption");
        // GreaterThanOrEqualTo: this node is shared across the class's tests (node identity
        // is per machine name), so adoption may also resume another test's Verifying stray
        // as a background pipeline; the tail assertions below pin down THIS run's adoption.
        restarted.ActiveCount.Should().BeGreaterThanOrEqualTo(1, "the live orphan must be adopted, not killed (log #7)");

        RunDetails details = await WaitForStateAsync(store, runId, "Verifying", cts.Token);
        details.InputTokens.Should().Be(1200);
        details.CacheReadInputTokens.Should().Be(840_000);
    }

    /// <summary>
    /// Startup adoption finding a run mid-gate: the previous daemon lifetime's own GateStarted
    /// is still on the stream, and the process it named is still alive by this test's own
    /// <see cref="FakeProcessManager"/> — adoption must end that tree with
    /// <see cref="ProcessManagerBase.TerminateTree"/> (never race it with a freshly re-run
    /// gate), log the pids, and append GateEnded before the pipeline resumes (task: a daemon
    /// restart that adopts a run mid-gate ends that gate's orphaned process tree instead of
    /// racing it). <see cref="SeedClaimedTaskAsync"/>'s unregistered project keeps the resumed
    /// pipeline inert (no gates configured, no real agent spawn) — this test only cares what
    /// <see cref="RunSupervisor.AdoptOrphansAsync"/> itself does before that pipeline ever runs.
    /// </summary>
    [Fact]
    public async Task AdoptOrphansAsync_ends_a_recorded_live_gate_process_tree_before_resuming()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid _, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        const int gateProcessId = 424242;
        const int gateDescendantId = 424243;
        DateTimeOffset gateStartedAt = Now;

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new RunProcessStarted(runId, 111111, Now));
            session.Events.Append(runId, new AgentSessionCompleted(runId, Now));
            session.Events.Append(runId, new GateStarted(runId, "test", gateProcessId, gateStartedAt, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        FakeProcessManager processManager = new();
        processManager.MarkAlive(gateProcessId);
        processManager.MarkDescendant(gateProcessId, gateDescendantId);

        RunSupervisor supervisor = NewSupervisor(store, node, processManager: processManager);
        await supervisor.AdoptOrphansAsync(cts.Token);

        processManager.TreeTerminations.Should().ContainSingle(termination =>
            termination.ProcessId == gateProcessId && termination.StartedAt == gateStartedAt
            && termination.Lingering.Contains(gateDescendantId));

        await using IQuerySession query = store.QuerySession();
        RunDetails? details = await query.LoadAsync<RunDetails>(runId, cts.Token);
        details.Should().NotBeNull();
        details!.ActiveGate.Should().BeNull(
            "GateEnded must be appended before the resumed pipeline re-runs the gate from the start");
    }

    /// <summary>
    /// The other half: a recorded ActiveGate whose process this test's own
    /// <see cref="FakeProcessManager"/> reports dead is left exactly as the stream has it —
    /// nothing to end, and the resumed pipeline's own fresh GateStarted overwrites it the
    /// moment it starts the gate again.
    /// </summary>
    [Fact]
    public async Task AdoptOrphansAsync_leaves_a_stale_gate_record_for_the_resumed_pipeline()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid _, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        const int gateProcessId = 434343;
        DateTimeOffset gateStartedAt = Now;

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new RunProcessStarted(runId, 111112, Now));
            session.Events.Append(runId, new AgentSessionCompleted(runId, Now));
            session.Events.Append(runId, new GateStarted(runId, "test", gateProcessId, gateStartedAt, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        // Never marked alive: this fake's default is "nothing is alive".
        FakeProcessManager processManager = new();

        RunSupervisor supervisor = NewSupervisor(store, node, processManager: processManager);
        await supervisor.AdoptOrphansAsync(cts.Token);

        processManager.TreeTerminations.Should().BeEmpty(
            "a stale ActiveGate whose process is already gone is left alone, not raced with a kill that has nothing to find");
        processManager.LivenessQueries.Should().Contain((gateProcessId, gateStartedAt));

        await using IQuerySession query = store.QuerySession();
        RunDetails? details = await query.LoadAsync<RunDetails>(runId, cts.Token);
        details.Should().NotBeNull();
        details!.ActiveGate.Should().NotBeNull(
            "a stale record is left for the resumed pipeline's own fresh GateStarted to overwrite, not cleared here");
    }

    /// <summary>
    /// A host restart while a run sat between gates or between review passes stops it for a person
    /// instead of re-running the stage that may have taken the host down, and the dispatch loop's
    /// stranded-pipeline sweep leaves the stopped run alone afterwards.
    /// </summary>
    [Theory]
    [InlineData("Verifying")]
    [InlineData("UnderReview")]
    public async Task A_host_restart_after_the_stage_began_stops_the_run_for_a_person(string stage)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedRunBetweenStepsAsync(store, stage, cts.Token);
        DateTimeOffset stageRecordedAt = await LatestRecordedAtAsync(store, runId, cts.Token);

        ListLogger<RunSupervisor> logger = new();
        RunSupervisor supervisor = NewSupervisor(
            store, node, new FakeProcessManager(), logger,
            hostStartClock: new FakeHostStartClock(stageRecordedAt.AddMilliseconds(1), stageRecordedAt.AddSeconds(1)));
        int factsBefore = (await FetchRunStreamAsync(store, runId, cts.Token)).Count;
        await supervisor.AdoptOrphansAsync(cts.Token);

        string stageName = stage == "Verifying" ? "verification" : "the review loop";
        await AssertStoppedForAPersonAsync(store, taskId, runId, $"The host restarted while the run was in {stageName}.", cts.Token);
        logger.Lines.Should().NotContain(line => line.Contains($"Adopting run {runId} stranded"));
        IReadOnlyList<IEvent> afterAdoption = await FetchRunStreamAsync(store, runId, cts.Token);
        afterAdoption.Skip(factsBefore).Select(fact => fact.Data).Should().ContainSingle()
            .Which.Should().BeOfType<RunFailed>("nothing but the stop is recorded: no gate, no review pass, no session");

        await supervisor.ResumeStrandedPipelinesAsync(cts.Token);

        (await FetchRunStreamAsync(store, runId, cts.Token)).Should().HaveCount(
            afterAdoption.Count, "a stopped run is no longer stranded mid-pipeline, so the sweep has nothing to resume");
        (await store.QuerySession().LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(RunState.Failed);
    }

    [Theory]
    [InlineData("Verifying")]
    [InlineData("UnderReview")]
    public async Task A_host_that_did_not_restart_resumes_the_stage_as_before(string stage)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid _, Guid runId) = await SeedRunBetweenStepsAsync(store, stage, cts.Token);
        DateTimeOffset stageRecordedAt = await LatestRecordedAtAsync(store, runId, cts.Token);

        ListLogger<RunSupervisor> logger = new();
        RunSupervisor supervisor = NewSupervisor(
            store, node, new FakeProcessManager(), logger,
            hostStartClock: new FakeHostStartClock(stageRecordedAt.AddHours(-1), stageRecordedAt.AddSeconds(1)));
        await supervisor.AdoptOrphansAsync(cts.Token);

        logger.Lines.Should().Contain(line => line.Contains($"Adopting run {runId} stranded in {stage}"));
        RunDetails details = (await store.QuerySession().LoadAsync<RunDetails>(runId, cts.Token))!;
        (details.FailureReason ?? "").Should().NotContain("host");
    }

    [Theory]
    [InlineData("Verifying")]
    [InlineData("UnderReview")]
    public async Task An_unreadable_host_start_time_stops_the_run_for_a_person(string stage)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedRunBetweenStepsAsync(store, stage, cts.Token);
        DateTimeOffset stageRecordedAt = await LatestRecordedAtAsync(store, runId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(
            store, node, new FakeProcessManager(),
            hostStartClock: new FakeHostStartClock(null, stageRecordedAt.AddSeconds(1)));
        await supervisor.AdoptOrphansAsync(cts.Token);

        await AssertStoppedForAPersonAsync(store, taskId, runId, "The host's start time could not be read", cts.Token);
    }

    /// <summary>
    /// A fact appended after this daemon started (the local-launch sweep runs alongside startup) is
    /// not evidence the stage survived the host, so it does not move the stage's start past the boot.
    /// </summary>
    [Theory]
    [InlineData("Verifying")]
    [InlineData("UnderReview")]
    public async Task A_fact_recorded_after_the_daemon_started_does_not_hide_a_host_restart(string stage)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedRunBetweenStepsAsync(store, stage, cts.Token);
        DateTimeOffset stageRecordedAt = await LatestRecordedAtAsync(store, runId, cts.Token);

        await Task.Delay(TimeSpan.FromMilliseconds(100), cts.Token);
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new LocalLaunchStopped(
                runId, DomainId.New(), LocalLaunchStopReason.WorktreeRemoved, [], DateTimeOffset.UtcNow));
            await session.SaveChangesAsync(cts.Token);
        }

        DateTimeOffset lateFactRecordedAt = await LatestRecordedAtAsync(store, runId, cts.Token);
        TimeSpan gap = lateFactRecordedAt - stageRecordedAt;
        gap.Should().BePositive("the late fact must be recorded after the stage's own facts for this test to prove anything");

        RunSupervisor supervisor = NewSupervisor(
            store, node, new FakeProcessManager(),
            hostStartClock: new FakeHostStartClock(stageRecordedAt + (gap / 4), stageRecordedAt + (gap / 2)));
        await supervisor.AdoptOrphansAsync(cts.Token);

        await AssertStoppedForAPersonAsync(store, taskId, runId, "The host restarted while the run was in", cts.Token);
    }

    [Fact]
    public async Task A_host_restart_mid_gate_names_the_gate_and_starts_nothing()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new RunProcessStarted(runId, 111113, Now));
            session.Events.Append(runId, new AgentSessionCompleted(runId, Now));
            session.Events.Append(runId, new GateStarted(runId, "test", 444444, Now, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        FakeProcessManager processManager = new();
        RunSupervisor supervisor = NewSupervisor(
            store, node, processManager,
            hostStartClock: new FakeHostStartClock(Now.AddMinutes(5), DateTimeOffset.UtcNow.AddYears(1)));
        await supervisor.AdoptOrphansAsync(cts.Token);

        await AssertStoppedForAPersonAsync(
            store, taskId, runId, "The host restarted while the run was in its 'test' gate.", cts.Token);
        processManager.TreeTerminations.Should().BeEmpty("the gate's process died with the host");
    }

    [Fact]
    public async Task A_host_restart_mid_review_pass_stops_the_run_for_a_person()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new RunProcessStarted(runId, 111114, Now));
            session.Events.Append(runId, new AgentSessionCompleted(runId, Now));
            session.Events.Append(runId, new ReviewDispatched(
                runId, DomainId.New(), 1, 555555, Now, Now, Lens: ReviewLens.Conformance));
            await session.SaveChangesAsync(cts.Token);
        }

        RunSupervisor supervisor = NewSupervisor(
            store, node, new FakeProcessManager(),
            hostStartClock: new FakeHostStartClock(Now.AddMinutes(5), DateTimeOffset.UtcNow.AddYears(1)));
        await supervisor.AdoptOrphansAsync(cts.Token);

        await AssertStoppedForAPersonAsync(
            store, taskId, runId, "The host restarted while the run was in the review loop.", cts.Token);
    }

    /// <summary>
    /// A daemon shutdown mid-gate never writes GateEnded, so a run resumed into review keeps the old
    /// gate's record. The review work recorded after the host started is what the stage began with, not
    /// that gate, so a later daemon-only restart resumes the run.
    /// </summary>
    [Fact]
    public async Task A_gate_record_left_from_before_the_host_restart_does_not_stop_a_run_that_moved_on()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid _, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new RunProcessStarted(runId, 111117, Now));
            session.Events.Append(runId, new AgentSessionCompleted(runId, Now));
            session.Events.Append(runId, new GateStarted(runId, "test", 444445, Now, Now));
            session.Events.Append(runId, new ReviewDispatched(
                runId, DomainId.New(), 1, 555556, Now, Now, Lens: ReviewLens.Conformance));
            session.Events.Append(runId, new ReviewPassCompleted(
                runId, 1, ReviewLens.Conformance, ReviewVerdict.NeedsFixes, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        (await store.QuerySession().LoadAsync<RunDetails>(runId, cts.Token))!.ActiveGate.Should().NotBeNull(
            "the stale gate record is the shape under test");
        DateTimeOffset reviewRecordedAt = await LatestRecordedAtAsync(store, runId, cts.Token);
        ListLogger<RunSupervisor> logger = new();
        RunSupervisor supervisor = NewSupervisor(
            store, node, new FakeProcessManager(), logger,
            hostStartClock: new FakeHostStartClock(Now.AddMinutes(5), reviewRecordedAt.AddSeconds(1)));
        await supervisor.AdoptOrphansAsync(cts.Token);

        logger.Lines.Should().Contain(line => line.Contains($"Adopting run {runId} stranded in UnderReview"));
        RunDetails details = (await store.QuerySession().LoadAsync<RunDetails>(runId, cts.Token))!;
        (details.FailureReason ?? "").Should().NotContain("host");
    }

    /// <summary>
    /// A run waiting for the operator to accept its gate set, or for the node's host-coupled gate
    /// permit, has nothing of its own running, so a host restart during the wait sends it back to
    /// waiting rather than stopping it. The wait's end is written on the way down, before the boot.
    /// </summary>
    [Theory]
    [InlineData("gate-set acceptance")]
    [InlineData("host-coupled permit")]
    public async Task A_host_restart_during_a_wait_resumes_the_run(string wait)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid _, Guid runId) = await SeedRunBetweenStepsAsync(store, "Verifying", cts.Token);
        await using (IDocumentSession session = store.LightweightSession())
        {
            if (wait == "gate-set acceptance")
            {
                session.Events.Append(runId, new RunGateSetAcceptanceWaitStarted(runId, Now));
                session.Events.Append(runId, new RunGateSetAcceptanceWaitEnded(runId, Now));
            }
            else
            {
                session.Events.Append(runId, new RunHostCoupledGateWaitStarted(runId, Now));
                session.Events.Append(runId, new RunHostCoupledGateWaitEnded(runId, Now));
            }

            await session.SaveChangesAsync(cts.Token);
        }

        DateTimeOffset waitEndedAt = await LatestRecordedAtAsync(store, runId, cts.Token);
        ListLogger<RunSupervisor> logger = new();
        RunSupervisor supervisor = NewSupervisor(
            store, node, new FakeProcessManager(), logger,
            hostStartClock: new FakeHostStartClock(waitEndedAt.AddMilliseconds(1), waitEndedAt.AddSeconds(1)));
        await supervisor.AdoptOrphansAsync(cts.Token);

        logger.Lines.Should().Contain(line => line.Contains($"Adopting run {runId} stranded in Verifying"));
        RunDetails details = (await store.QuerySession().LoadAsync<RunDetails>(runId, cts.Token))!;
        (details.FailureReason ?? "").Should().NotContain("host");
    }

    /// <summary>
    /// The pending build-session error retry is stopped before the launch-hold join could take it
    /// over, since a held run is later resumed with no person involved.
    /// </summary>
    [Fact]
    public async Task A_host_restart_stops_a_pending_build_session_retry_before_a_standing_launch_hold_takes_it()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskWithProjectAsync(store, cts.Token);
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new AgentSessionCompleted(runId, Now));
            session.Events.Append(runId, new RunSessionErrorRetried(
                runId, RunSessionLeg.Build, Cycle: null, Lens: null, "Internal server error", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        DateTimeOffset stageRecordedAt = await LatestRecordedAtAsync(store, runId, cts.Token);
        LaunchHoldEngine launchHold = new(store, NullLogger<LaunchHoldEngine>.Instance);
        await launchHold.RaiseOrJoinAsync(node.NodeId, DomainId.New(), "Failed to authenticate", cts.Token);

        ScriptedResumeExecutor resumeExecutor = new(ResultLine);
        RunSupervisor restarted = NewSupervisor(
            store, node, executor: resumeExecutor,
            hostStartClock: new FakeHostStartClock(stageRecordedAt.AddMilliseconds(1), stageRecordedAt.AddSeconds(1)));
        await restarted.AdoptOrphansAsync(cts.Token);

        resumeExecutor.Spawns.Should().BeEmpty();
        await AssertStoppedForAPersonAsync(
            store, taskId, runId, "The host restarted while the run was in verification.", cts.Token);
        NodeDetails? hold = await launchHold.CurrentHoldAsync(node.NodeId, cts.Token);
        hold!.LaunchHoldRunIds.Should().NotContain(runId);
    }

    [Theory]
    [InlineData(true, "Agent process died without a result: the host restarted while the run was in its agent session.")]
    [InlineData(false, "Agent process died without a result while the daemon was down.")]
    public async Task A_dead_agent_session_names_the_host_restart_only_when_the_host_restarted(bool hostRestarted, string reason)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new RunProcessStarted(runId, 111115, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        DateTimeOffset hostStartedAt = hostRestarted ? Now.AddMinutes(5) : Now.AddMinutes(-5);
        RunSupervisor supervisor = NewSupervisor(
            store, node, new FakeProcessManager(),
            hostStartClock: new FakeHostStartClock(hostStartedAt, DateTimeOffset.UtcNow.AddYears(1)));
        await supervisor.AdoptOrphansAsync(cts.Token);

        RunDetails details = (await store.QuerySession().LoadAsync<RunDetails>(runId, cts.Token))!;
        details.State.Should().Be(RunState.Failed);
        details.FailureReason.Should().Be(reason);
    }

    /// <summary>
    /// A claimed run moved to Verifying, or on to UnderReview with its one review pass finished, so it
    /// sits between steps with no gate and no session recorded as running.
    /// </summary>
    private async Task<(NodeContext Node, Guid TaskId, Guid RunId)> SeedRunBetweenStepsAsync(
        DocumentStore store, string stage, CancellationToken cancellationToken)
    {
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cancellationToken);
        await using IDocumentSession session = store.LightweightSession();
        session.Events.Append(runId, new RunProcessStarted(runId, 111116, Now));
        session.Events.Append(runId, new AgentSessionCompleted(runId, Now));
        if (stage == "UnderReview")
        {
            session.Events.Append(runId, new ReviewDispatched(
                runId, DomainId.New(), 1, 666666, Now, Now, Lens: ReviewLens.Conformance));
            session.Events.Append(runId, new ReviewPassCompleted(
                runId, 1, ReviewLens.Conformance, ReviewVerdict.NeedsFixes, Now));
        }

        await session.SaveChangesAsync(cancellationToken);
        return (node, taskId, runId);
    }

    private static async Task<IReadOnlyList<IEvent>> FetchRunStreamAsync(
        DocumentStore store, Guid runId, CancellationToken cancellationToken)
    {
        await using IQuerySession query = store.QuerySession();
        return await query.Events.FetchStreamAsync(runId, token: cancellationToken);
    }

    /// <summary>When the store recorded the run stream's latest fact, the clock adoption compares against.</summary>
    private static async Task<DateTimeOffset> LatestRecordedAtAsync(
        DocumentStore store, Guid runId, CancellationToken cancellationToken) =>
        (await FetchRunStreamAsync(store, runId, cancellationToken)).Max(fact => fact.Timestamp);

    private static async Task AssertStoppedForAPersonAsync(
        DocumentStore store, Guid taskId, Guid runId, string reasonStart, CancellationToken cancellationToken)
    {
        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cancellationToken))!;
        run.State.Should().Be(RunState.Failed, "only a person leaves Failed");
        run.FailureReason.Should().StartWith(reasonStart);
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cancellationToken))!;
        task.State.Should().Be(TaskState.Failed, "the task waits for a person rather than returning to the queue");
        task.FailureReason.Should().StartWith(reasonStart);
    }

    /// <summary>
    /// The regression an independent pre-PR review (cycle 3, adversarial lens) caught: the
    /// process's own death, not the result line, is what confirms a session's completion (task:
    /// a leg's recorded token usage), so the tail's cursor can advance past that line — and get
    /// persisted — well before the process it was tailing actually exits. If a daemon restart
    /// lands in that window, the restarted monitor resumes from the saved cursor with nothing
    /// left unread to re-signal "a result was already seen", so a persisted flag has to carry
    /// that fact across the restart instead — otherwise the run would end up failed even though
    /// its one and only result line was on disk the whole time.
    /// </summary>
    [Fact]
    public async Task Daemon_restart_after_the_only_result_line_still_completes_once_the_process_later_dies()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        // Prints its only result line immediately, then keeps running for ~10s — the shape a
        // session leaves when it forgets to foreground a background task before its own process
        // exits on its own. The pause is sized so the whole staged restart still fits inside it
        // when the child's own shell was slow to start, not for the tail's poll alone.
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(ResultLine).Pause(10));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        using (CancellationTokenSource firstDaemon = new())
        {
            RunSupervisor doomed = NewSupervisor(store, node);
            doomed.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, firstDaemon.Token);
            // Waited for, not slept past: the tail persists the flag within a poll of the result
            // line landing, but the line itself only lands once the scripted child's own shell
            // has started, and that startup is the slowest, most load-sensitive step here. The
            // fixed 1.2s sleep this once was covered it on an idle host and did not under a full
            // suite's load — the tail had read nothing at all, so no RunActivity document existed
            // and the assertion that followed dereferenced null (gate run, 2026-09-17).
            await WaitForResultSeenAsync(store, runId, cts.Token);
            firstDaemon.Cancel();
        }

        // The window this test exists to cover is a restart between that save and the tailed
        // process's own later death, so the child has to still be running right here.
        ProcessIsRunning(processId).Should().BeTrue(
            "the restart this test stages must land while the tailed process is still alive");

        // The "restarted daemon": adoption finds the still-live process and resumes tailing from
        // the persisted cursor, with nothing left unread past it.
        RunSupervisor restarted = NewSupervisor(store, node);
        await restarted.AdoptOrphansAsync(cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "Verifying", cts.Token);
        details.State.Should().Be(
            RunState.Verifying,
            "the restarted daemon must complete the run off the persisted SawResult flag once the process finally dies, not fail it as though nothing was ever reported");
        details.InputTokens.Should().Be(1200);
        details.CacheReadInputTokens.Should().Be(840_000);
    }

    /// <summary>
    /// The regression an independent pre-PR review (cycle 4, adversarial lens) caught:
    /// RunActivity.ResultSeenAt did not exist yet, so a restarted daemon's MonitorAsync always
    /// initialized its own in-memory resultSeenAt to null even when the persisted SawResult flag
    /// was already true — restarting SessionResultWaiter.PostResultGrace's 30-second clock from
    /// the moment the restarted daemon resumed tailing rather than from when the result was
    /// actually first seen, silently widening the bound the same task's own PostResultGrace fix
    /// exists to hold exact. This proves the clock survives the restart: a result line lands, the
    /// first daemon is stopped roughly 20 seconds later (well inside the 30-second grace), and the
    /// restarted daemon must still force the root's termination close to 30 seconds after the
    /// result was first seen rather than close to 30 seconds after the restart.
    /// </summary>
    [Fact]
    public async Task Daemon_restart_mid_grace_still_bounds_the_wait_from_when_the_result_was_first_seen()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        // Writes its result immediately, then keeps running well past PostResultGrace (30s) even
        // measured from the very start of the test — a root that never exits.
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(ResultLine).Pause(90));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        Stopwatch elapsed = Stopwatch.StartNew();

        using (CancellationTokenSource firstDaemon = new())
        {
            RunSupervisor doomed = NewSupervisor(store, node);
            doomed.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, firstDaemon.Token);
            // Long enough that the first daemon has already read the result line and persisted
            // ResultSeenAt well before it is stopped, short enough to stay inside the 30s grace.
            await Task.Delay(TimeSpan.FromSeconds(20), cts.Token);
            firstDaemon.Cancel();
        }

        await using (IQuerySession query = store.QuerySession())
        {
            Hall9k.Domain.Features.Run.Documents.RunActivity? activity =
                await query.LoadAsync<Hall9k.Domain.Features.Run.Documents.RunActivity>(runId, cts.Token);
            activity!.SawResult.Should().BeTrue("the first daemon already read the run's only result line");
            activity.ResultSeenAt.Should().NotBeNull(
                "the persisted timestamp is what lets the restarted daemon resume the grace clock instead of restarting it");
        }

        // The "restarted daemon": adoption finds the still-live process and resumes tailing with
        // the persisted ResultSeenAt, not a fresh one.
        RunSupervisor restarted = NewSupervisor(store, node);
        await restarted.AdoptOrphansAsync(cts.Token);

        RunDetails details = await WaitForStateAsync(
            store, runId, "Verifying", cts.Token, timeout: TimeSpan.FromSeconds(40));

        // Bug behavior would restart the 30s grace clock at the ~20s mark, forcing termination
        // around 50s total; the fix keeps the original clock, forcing it around 30s total. 42s
        // sits well below the buggy bound and with margin above the fixed one.
        elapsed.Elapsed.Should().BeLessThan(
            TimeSpan.FromSeconds(42),
            "the grace clock must run from when the result was first seen, not from when the restarted daemon resumed monitoring");

        details.InputTokens.Should().Be(1200);
        details.CacheReadInputTokens.Should().Be(840_000);
    }

    /// <summary>
    /// h9k task deliver pushes the branch and appends AgentSessionCompleted on an interactive
    /// run's stream with the delivering node's own id (Decisions Log #103), moving it to
    /// Verifying with no monitor. This proves the pickup half of that hand-off:
    /// ResumeStrandedPipelinesAsync notices the stranded run and starts driving it through the
    /// same pipeline a headless run's own completion would — matched here by the delivering
    /// node's own id, the ordinary <c>NodeId == nodeId</c> branch, exactly as
    /// <c>NodeLoad</c> counts it against that node's own ceiling from this point on.
    /// </summary>
    [Fact]
    public async Task Resume_stranded_pipelines_adopts_an_interactively_delivered_run_by_its_delivering_node()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        DocumentStore store = postgres.Store;

        NodeContext node = await NodeBootstrapSeed.NewNodeAsync(store, cts.Token);

        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();
        await using (IDocumentSession session = store.LightweightSession())
        {
            TaskAggregate task = new();
            (task, object[] lifecycle) = TaskSeed.Start(
                TaskDecider.Add(taskId, DomainId.New(), "Interactive delivery test task", ["it completes"],
                    TaskType.Chore, null, null, null, Now, node.OwnerId),
                node.OwnerId, Now);
            TaskClaimed claimed = TaskDecider.ClaimInteractively(task, node.OwnerId, runId, Now);
            session.Events.StartStream<TaskAggregate>(taskId, [.. lifecycle, claimed]);
            // Deliberately no TaskLease: an interactive claim holds no liveness lease.

            session.Events.StartStream<RunAggregate>(runId, new RunDispatched(
                runId, taskId, Guid.Empty, node.OwnerId, claimed.LeaseGeneration, DomainId.New(),
                "/tmp/wt-interactive-test", "task/interactive-test", ExecutorMode.Subscription, Now));
            // The production shape: h9k task deliver stamps its own node id, not the sentinel.
            session.Events.Append(runId, new AgentSessionCompleted(runId, Now, DeliveredByNodeId: node.NodeId));
            await session.SaveChangesAsync(cts.Token);
        }

        RunSupervisor supervisor = NewSupervisor(store, node);

        await supervisor.ResumeStrandedPipelinesAsync(cts.Token);

        // GreaterThanOrEqualTo, not equal to (same reasoning as
        // Daemon_restart_mid_run_adopts_the_orphan_and_completes_it above): this node identity
        // is shared across the class's tests, so the sweep may also pick up another test's own
        // stranded Verifying/UnderReview run in the same pass. What this test pins down is that
        // OUR run — now carrying this node's own real id, not the interactive sentinel — was
        // among them, matched by ordinary node ownership.
        supervisor.ActiveCount.Should().BeGreaterThanOrEqualTo(1,
            "delivery stamped this node's own id on the run, so the ordinary NodeId == nodeId match picks it up");

        await using IQuerySession query = store.QuerySession();
        RunDetails details = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        details.NodeId.Should().Be(node.NodeId,
            "the delivering node's id replaces the interactive sentinel from AgentSessionCompleted onward");
    }

    /// <summary>
    /// <c>h9k task skip-to-pr</c> records <see cref="ReviewSkippedToPullRequest"/> and rings the
    /// doorbell (idea 6e6d0200, Card 3); the daemon's stranded-pipeline sweep then has to hand the run
    /// to <see cref="PullRequestOpener"/> with no gate, no review or fix session, and no further
    /// interactive park. Proven from both doors: straight from the build (delivered and skipped in one
    /// step, the run never having passed a gate) and from an interactive park. There is no git
    /// repository and no GitHub here, so the real opener fails the run at its first push, and that
    /// failure (<see cref="RunDetails.FailedDuringPullRequestOpen"/>) is the observable proof it was
    /// reached at all.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_skipped_run_reaches_the_opener_with_no_gate_no_review_session_and_no_further_park(bool fromPark)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(60));
        DocumentStore store = postgres.Store;
        NodeContext node = await NodeBootstrapSeed.NewNodeAsync(store, cts.Token);

        Guid projectId = DomainId.New();
        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();
        string repositoryPath = Path.Combine(Path.GetTempPath(), $"hall9k-skip-to-pr-repo-{taskId:N}");
        string worktreePath = Path.Combine(Path.GetTempPath(), $"hall9k-skip-to-pr-worktree-{taskId:N}");
        Directory.CreateDirectory(worktreePath);
        _createdWorktreePaths.Add(worktreePath);

        await using (IDocumentSession session = store.LightweightSession())
        {
            ProjectRegistered registered = ProjectDecider.Register(
                projectId, node.OwnerId, DomainId.New(), $"skip-to-pr-{taskId:N}", repositoryPath,
                new Uri("https://github.com/acme/web"), "main", Now);
            session.Events.StartStream<ProjectAggregate>(registered.Id, registered);

            TaskAggregate task = new();
            (task, object[] lifecycle) = TaskSeed.Start(
                TaskDecider.Add(taskId, projectId, "Skip straight to the pull request", ["it opens"],
                    TaskType.Chore, null, null, null, Now, node.OwnerId),
                node.OwnerId, Now);
            TaskClaimed claimed = TaskDecider.ClaimInteractively(task, node.OwnerId, runId, Now);
            session.Events.StartStream<TaskAggregate>(taskId, [.. lifecycle, claimed]);

            session.Events.StartStream<RunAggregate>(runId, new RunDispatched(
                runId, taskId, Guid.Empty, node.OwnerId, claimed.LeaseGeneration, DomainId.New(),
                worktreePath, "task/skip-to-pr", ExecutorMode.Subscription, Now));
            session.Events.Append(runId, new AgentSessionCompleted(runId, Now, DeliveredByNodeId: node.NodeId));
            if (fromPark)
            {
                session.Events.Append(runId, new VerificationPassed(runId, Now));
                session.Events.Append(runId, new ReviewParked(
                    runId, "Interactive mode is on for this task.", Now, IsInteractiveGate: true));
            }

            await session.SaveChangesAsync(cts.Token);
        }

        // What the verb itself would compute and record, through the same aggregate fold.
        RunAggregate before;
        await using (IQuerySession query = store.QuerySession())
        {
            before = (await query.Events.AggregateStreamAsync<RunAggregate>(runId, token: cts.Token))!;
        }

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new ReviewSkippedToPullRequest(
                runId, node.OwnerId, Now, "docs only", false, ReviewSkipPlan.Compute(before)));
            await session.SaveChangesAsync(cts.Token);
        }

        RunSupervisor supervisor = NewSupervisor(store, node);
        await supervisor.ResumeStrandedPipelinesAsync(cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "Failed", cts.Token);
        details.FailedDuringPullRequestOpen.Should().BeTrue(
            "the real opener was reached and failed at its first push, there being no repository here");

        IReadOnlyList<object> events =
            [.. (await store.QuerySession().Events.FetchStreamAsync(runId, token: cts.Token)).Select(e => e.Data)];
        events.OfType<GateStarted>().Should().BeEmpty("no gate ran for a skipped run");
        events.OfType<VerificationFailed>().Should().BeEmpty();
        events.OfType<VerificationPassed>().Should().HaveCount(fromPark ? 1 : 0, "only the one seeded before the skip");
        events.OfType<ReviewDispatched>().Should().BeEmpty("no review session was dispatched");
        events.OfType<ReviewFixDispatched>().Should().BeEmpty("no fix session was dispatched");
        events.OfType<ReviewParked>().Should().HaveCount(fromPark ? 1 : 0, "no further interactive park was raised");
        events.OfType<ReviewSettled>().Should().BeEmpty("the override is the run's settlement");
    }

    [Fact]
    public async Task An_unmonitored_running_run_whose_session_wrote_its_result_is_reattached_and_reaches_verification()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(AssistantLine).Emit(ResultLine).Exit(0));
        await RecordProcessStartedAsync(store, runId, processId, cts.Token);
        while (ProcessIsRunning(processId))
        {
            await Task.Delay(100, cts.Token);
        }

        ListLogger<RunSupervisor> logger = new();
        RunSupervisor supervisor = NewSupervisor(store, node, logger: logger);
        await supervisor.ReattachUnmonitoredRunsAsync(cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "Verifying", cts.Token);
        details.InputTokens.Should().Be(1200, "the re-attached monitor completed the run from its result");
        logger.Lines.Count(line => line.Contains(runId.ToString()) && line.Contains("re-attached"))
            .Should().Be(1, "the daemon log names the run as re-attached once");
    }

    [Fact]
    public async Task An_unmonitored_running_run_whose_session_died_without_a_result_is_failed_with_its_stderr_tail()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        string runDirectory = RunPaths.GlobalDirectory(runId);
        Directory.CreateDirectory(runDirectory);
        await File.WriteAllTextAsync(RunPaths.StandardErrorFile(runDirectory), "fatal: the agent fell over", cts.Token);
        int processId = 910_000 + Random.Shared.Next(10_000);
        await AppendRunProcessStartedAsync(store, runId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node, new FakeProcessManager());
        await supervisor.ReattachUnmonitoredRunsAsync(cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "Failed", cts.Token);
        details.FailureReason.Should().Contain("without a result").And.Contain("fatal: the agent fell over");
        TaskDetails task = await WaitForTaskStateAsync(store, taskId, TaskState.Failed, cts.Token);
        task.State.Should().Be(TaskState.Failed, "h9k task retry takes a Failed task");
    }

    [Theory]
    [InlineData("not-current")]
    [InlineData("open-review-lap")]
    [InlineData("no-process")]
    [InlineData("deliberate-headless-start")]
    public async Task The_reattach_sweep_leaves_runs_outside_its_scope_alone(string shape)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        int processId = 920_000 + Random.Shared.Next(10_000);
        (NodeContext node, Guid runId) = shape switch
        {
            "not-current" => await SeedSupersededRunningRunAsync(store, processId, cts.Token),
            "open-review-lap" => await SeedRunningReviewLapAsync(store, processId, cts.Token),
            "no-process" => await SeedRunningRunWithoutProcessAsync(store, processId, cts.Token),
            _ => await SeedRunningDeliberateHeadlessStartAsync(store, processId, cts.Token),
        };

        FakeProcessManager processes = new();
        processes.MarkAlive(processId);
        ListLogger<RunSupervisor> logger = new();
        RunSupervisor supervisor = NewSupervisor(store, node, processes, logger);
        try
        {
            await supervisor.ReattachUnmonitoredRunsAsync(cts.Token);

            supervisor.IsMonitoring(runId).Should().BeFalse("the sweep must not monitor a {0} run", shape);
            logger.Lines.Should().NotContain(line => line.Contains(runId.ToString()));
            await Task.Delay(TimeSpan.FromSeconds(1.5), cts.Token);
            processes.LivenessQueries.Should().NotContain(
                query => query.ProcessId == processId, "nothing started watching the {0} run's process", shape);
            await using IQuerySession query = store.QuerySession();
            RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
            run.State.Should().Be(RunState.Running);
        }
        finally
        {
            await RetireLeftoverRunAsync(store, runId, cts.Token);
        }
    }

    [Fact]
    public async Task A_second_monitor_request_for_a_monitored_run_starts_nothing()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);
        int processId = 930_000 + Random.Shared.Next(10_000);
        int duplicateProcessId = processId + 1;
        DateTimeOffset startedAt = await AppendRunProcessStartedAsync(store, runId, processId, cts.Token);

        FakeProcessManager processes = new();
        processes.MarkAlive(processId);
        processes.MarkAlive(duplicateProcessId);
        using CancellationTokenSource monitors = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        RunSupervisor supervisor = NewSupervisor(store, node, processes);
        try
        {
            supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, monitors.Token)
                .Should().BeTrue();

            // A second request names a different pid, so a duplicate monitor would be visible as a
            // liveness check for it; the sweep is asked too, and must see the run as monitored.
            supervisor.StartMonitoring(
                    runId, RunPaths.GlobalDirectory(runId), taskId, duplicateProcessId, startedAt, monitors.Token)
                .Should().BeFalse("the run already has a monitor");
            await supervisor.ReattachUnmonitoredRunsAsync(monitors.Token);

            await WaitUntilAsync(() => processes.LivenessQueries.Count(q => q.ProcessId == processId) >= 2, cts.Token);
            processes.LivenessQueries.Should().NotContain(
                query => query.ProcessId == duplicateProcessId, "no second monitor was started");
        }
        finally
        {
            monitors.Cancel();
            await RetireLeftoverRunAsync(store, runId, cts.Token);
        }
    }

    [Fact]
    public async Task A_run_whose_monitor_crashed_fewer_times_than_the_limit_is_reattached()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);
        int processId = 940_000 + Random.Shared.Next(10_000);
        DateTimeOffset startedAt = await AppendRunProcessStartedAsync(store, runId, processId, cts.Token);

        FakeProcessManager processes = new();
        processes.MarkAlive(processId);
        CrashingProcessManager crashing = new(processes, processId, RunSupervisor.MaxMonitorCrashes - 1);
        ListLogger<RunSupervisor> logger = new();
        using CancellationTokenSource monitors = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        RunSupervisor supervisor = NewSupervisor(store, node, crashing, logger);
        try
        {
            supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, monitors.Token);
            await WaitForCrashedMonitorAsync(supervisor, crashing, runId, 1, cts.Token);
            for (int crash = 2; crash < RunSupervisor.MaxMonitorCrashes; crash++)
            {
                await supervisor.ReattachUnmonitoredRunsAsync(monitors.Token);
                await WaitForCrashedMonitorAsync(supervisor, crashing, runId, crash, cts.Token);
            }

            await supervisor.ReattachUnmonitoredRunsAsync(monitors.Token);

            supervisor.IsMonitoring(runId).Should().BeTrue(
                $"{RunSupervisor.MaxMonitorCrashes - 1} crashes is under the limit, so the run is re-attached");
            await using IQuerySession query = store.QuerySession();
            (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(RunState.Running);
            logger.Lines.Count(line => line.Contains(runId.ToString()) && line.Contains("re-attached"))
                .Should().Be(RunSupervisor.MaxMonitorCrashes - 1);
            processes.TreeTerminations.Should().NotContain(termination => termination.ProcessId == processId);
        }
        finally
        {
            monitors.Cancel();
            await RetireLeftoverRunAsync(store, runId, cts.Token);
        }
    }

    [Fact]
    public async Task A_run_whose_monitor_crashed_the_limit_number_of_times_is_failed_after_its_live_session_is_ended()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);
        int processId = 950_000 + Random.Shared.Next(10_000);
        DateTimeOffset startedAt = await AppendRunProcessStartedAsync(store, runId, processId, cts.Token);

        FakeProcessManager processes = new();
        processes.MarkAlive(processId);
        CrashingProcessManager crashing = new(processes, processId, RunSupervisor.MaxMonitorCrashes);
        RunSupervisor supervisor = NewSupervisor(store, node, crashing);

        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);
        await WaitForCrashedMonitorAsync(supervisor, crashing, runId, 1, cts.Token);
        for (int crash = 2; crash <= RunSupervisor.MaxMonitorCrashes; crash++)
        {
            await supervisor.ReattachUnmonitoredRunsAsync(cts.Token);
            await WaitForCrashedMonitorAsync(supervisor, crashing, runId, crash, cts.Token);
        }

        await supervisor.ReattachUnmonitoredRunsAsync(cts.Token);

        supervisor.IsMonitoring(runId).Should().BeFalse("a run at the limit is failed, not re-attached");
        processes.TreeTerminations.Should().ContainSingle(termination => termination.ProcessId == processId)
            .Which.Lingering.Should().Contain(processId, "the still-alive session is ended before the run is failed");
        RunDetails details = await WaitForStateAsync(store, runId, "Failed", cts.Token);
        details.FailureReason.Should().Contain("monitor kept crashing")
            .And.Contain(CrashingProcessManager.MessageFor(RunSupervisor.MaxMonitorCrashes));
        await WaitForTaskStateAsync(store, taskId, TaskState.Failed, cts.Token);
    }

    [Fact]
    public async Task A_run_at_the_crash_limit_whose_latest_monitor_did_not_crash_is_reattached_rather_than_failed()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);
        int processId = 960_000 + Random.Shared.Next(10_000);
        DateTimeOffset startedAt = await AppendRunProcessStartedAsync(store, runId, processId, cts.Token);

        FakeProcessManager processes = new();
        processes.MarkAlive(processId);
        CrashingProcessManager crashing = new(processes, processId, RunSupervisor.MaxMonitorCrashes);
        ListLogger<RunSupervisor> logger = new();
        using CancellationTokenSource monitors = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        RunSupervisor supervisor = NewSupervisor(store, node, crashing, logger);
        try
        {
            supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, monitors.Token);
            await WaitForCrashedMonitorAsync(supervisor, crashing, runId, 1, cts.Token);
            for (int crash = 2; crash <= RunSupervisor.MaxMonitorCrashes; crash++)
            {
                await supervisor.ReattachUnmonitoredRunsAsync(monitors.Token);
                await WaitForCrashedMonitorAsync(supervisor, crashing, runId, crash, cts.Token);
            }

            // What a budget retry or a launch-hold resume does: start the run's monitor again. This
            // one ends without crashing, which is what the limit reads, not the count.
            using (CancellationTokenSource resumed = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
            {
                supervisor.StartMonitoring(
                    runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, resumed.Token).Should().BeTrue();
                await WaitUntilAsync(() => processes.LivenessQueries.Any(q => q.ProcessId == processId), cts.Token);
                resumed.Cancel();
                await WaitUntilAsync(() => !supervisor.IsMonitoring(runId), cts.Token);
            }

            await supervisor.ReattachUnmonitoredRunsAsync(monitors.Token);

            supervisor.IsMonitoring(runId).Should().BeTrue("the latest monitor did not crash, so the run is re-attached");
            processes.TreeTerminations.Should().NotContain(termination => termination.ProcessId == processId);
            await using IQuerySession query = store.QuerySession();
            (await query.LoadAsync<RunDetails>(runId, cts.Token))!.State.Should().Be(RunState.Running);
        }
        finally
        {
            monitors.Cancel();
            await RetireLeftoverRunAsync(store, runId, cts.Token);
        }
    }

    [Fact]
    public async Task A_run_whose_monitor_completes_polls_between_crashes_is_still_failed_at_the_limit()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);
        int processId = 970_000 + Random.Shared.Next(10_000);
        DateTimeOffset startedAt = await AppendRunProcessStartedAsync(store, runId, processId, cts.Token);

        FakeProcessManager processes = new();
        processes.MarkAlive(processId);
        CrashingProcessManager crashing = new(
            processes, processId, RunSupervisor.MaxMonitorCrashes, healthyPollBetweenCrashes: true);
        using CancellationTokenSource monitors = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        RunSupervisor supervisor = NewSupervisor(store, node, crashing);
        try
        {
            supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, monitors.Token);
            await WaitForCrashedMonitorAsync(supervisor, crashing, runId, 1, cts.Token);
            for (int crash = 2; crash <= RunSupervisor.MaxMonitorCrashes; crash++)
            {
                await supervisor.ReattachUnmonitoredRunsAsync(monitors.Token);
                await WaitForCrashedMonitorAsync(supervisor, crashing, runId, crash, cts.Token);
            }

            await supervisor.ReattachUnmonitoredRunsAsync(monitors.Token);

            supervisor.IsMonitoring(runId).Should().BeFalse(
                "every crash counts toward the limit, even one from a monitor that completed a poll first");
            processes.TreeTerminations.Should().ContainSingle(termination => termination.ProcessId == processId);
            RunDetails details = await WaitForStateAsync(store, runId, "Failed", cts.Token);
            details.FailureReason.Should().Contain("monitor kept crashing")
                .And.Contain(CrashingProcessManager.MessageFor(RunSupervisor.MaxMonitorCrashes));
        }
        finally
        {
            monitors.Cancel();
        }
    }

    /// <summary>
    /// Every test in this class shares one node, so a run a test leaves Running would be picked up by
    /// a later test's sweep or adoption and skew what that test counts.
    /// </summary>
    private static async Task RetireLeftoverRunAsync(DocumentStore store, Guid runId, CancellationToken cancellationToken)
    {
        await using IDocumentSession session = store.LightweightSession();
        session.Events.Append(runId, new RunFailed(runId, "test cleanup", DateTimeOffset.UtcNow));
        await session.SaveChangesAsync(cancellationToken);
    }

    private static async Task<DateTimeOffset> AppendRunProcessStartedAsync(
        DocumentStore store, Guid runId, int processId, CancellationToken cancellationToken)
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        await using IDocumentSession session = store.LightweightSession();
        session.Events.Append(runId, new RunProcessStarted(runId, processId, startedAt));
        await session.SaveChangesAsync(cancellationToken);
        return startedAt;
    }

    private async Task<(NodeContext Node, Guid RunId)> SeedSupersededRunningRunAsync(
        DocumentStore store, int processId, CancellationToken cancellationToken)
    {
        (NodeContext node, Guid taskId, Guid staleRunId) = await SeedClaimedTaskAsync(store, cancellationToken);
        await AppendRunProcessStartedAsync(store, staleRunId, processId, cancellationToken);

        await using IDocumentSession session = store.LightweightSession();
        TaskAggregate task = (await session.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cancellationToken))!;
        TaskRequeued requeued = TaskDecider.Requeue(task, RequeueReason.LeaseExpired, Now);
        task.Apply(requeued);
        TaskClaimed reclaimed = TaskDecider.Claim(task, node.NodeId, node.OwnerId, DomainId.New(), Now);
        session.Events.Append(taskId, requeued, reclaimed);
        await session.SaveChangesAsync(cancellationToken);
        return (node, staleRunId);
    }

    private async Task<(NodeContext Node, Guid RunId)> SeedRunningReviewLapAsync(
        DocumentStore store, int processId, CancellationToken cancellationToken)
    {
        (NodeContext node, _, Guid runId) = await SeedOpenReviewLapAsync(store, cancellationToken);
        await AppendRunProcessStartedAsync(store, runId, processId, cancellationToken);
        return (node, runId);
    }

    private async Task<(NodeContext Node, Guid RunId)> SeedRunningRunWithoutProcessAsync(
        DocumentStore store, int processId, CancellationToken cancellationToken)
    {
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cancellationToken);
        await using IDocumentSession session = store.LightweightSession();
        session.Events.Append(runId, new InteractiveSessionStarted(
            runId, DomainId.New(), DateTimeOffset.UtcNow, processId, Environment.MachineName,
            SessionRoleName.For(DomainId.Short(taskId), SessionRoleName.Build)));
        await session.SaveChangesAsync(cancellationToken);
        return (node, runId);
    }

    /// <summary>
    /// Flagged a deliberate headless start, but recorded on this node with a process of its own, so
    /// it is a candidate the sweep selects and only the deliberate-start check keeps it away.
    /// </summary>
    private async Task<(NodeContext Node, Guid RunId)> SeedRunningDeliberateHeadlessStartAsync(
        DocumentStore store, int processId, CancellationToken cancellationToken)
    {
        (NodeContext node, _, Guid runId) =
            await SeedClaimedTaskAsync(store, cancellationToken, isDeliberateHeadlessStart: true);
        await AppendRunProcessStartedAsync(store, runId, processId, cancellationToken);
        return (node, runId);
    }

    private static async Task WaitForCrashedMonitorAsync(
        RunSupervisor supervisor, CrashingProcessManager crashing, Guid runId, int crashes,
        CancellationToken cancellationToken) =>
        await WaitUntilAsync(() => crashing.Crashes >= crashes && !supervisor.IsMonitoring(runId), cancellationToken);

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException("The awaited condition never held.");
            }

            await Task.Delay(50, cancellationToken);
        }
    }

    /// <summary>
    /// Throws from <see cref="IsAlive"/> for one pid a set number of times, standing in for the
    /// database timeout that crashes a real monitor mid-tail; every other call goes to the inner fake.
    /// With <paramref name="healthyPollBetweenCrashes"/>, every other check for that pid succeeds
    /// first, so each monitor after the first completes one poll before it crashes.
    /// </summary>
    private sealed class CrashingProcessManager(
        FakeProcessManager inner, int crashingProcessId, int crashLimit, bool healthyPollBetweenCrashes = false)
        : IProcessManager
    {
        private int _crashes;
        private int _checks;

        public int Crashes => Volatile.Read(ref _crashes);

        public static string MessageFor(int crash) => $"simulated monitor crash {crash}";

        public SpawnedProcess Spawn(ProcessSpawnRequest request) => inner.Spawn(request);

        public bool IsAlive(int processId, DateTimeOffset startedAt)
        {
            bool healthyTurn = processId == crashingProcessId && healthyPollBetweenCrashes
                && Interlocked.Increment(ref _checks) % 2 == 0;
            if (processId == crashingProcessId && !healthyTurn && Volatile.Read(ref _crashes) < crashLimit)
            {
                throw new InvalidOperationException(MessageFor(Interlocked.Increment(ref _crashes)));
            }

            return inner.IsAlive(processId, startedAt);
        }

        public void Terminate(int processId, DateTimeOffset startedAt) => inner.Terminate(processId, startedAt);

        public IReadOnlyList<int> TerminateTree(int processId, DateTimeOffset startedAt) =>
            inner.TerminateTree(processId, startedAt);

        public IReadOnlyList<(int ProcessId, DateTimeOffset StartedAt)> SnapshotDescendants(
            int processId, DateTimeOffset startedAt) =>
            inner.SnapshotDescendants(processId, startedAt);
    }

    [Fact]
    public async Task Agent_dying_without_a_result_fails_run_and_task_and_releases_the_lease()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(AssistantLine).Exit(1));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "Failed", cts.Token);
        details.FailureReason.Should().Contain("without a result");

        await using IQuerySession query = store.QuerySession();
        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Value.Should().Be("Failed");
        (await query.LoadAsync<TaskLease>(taskId, cts.Token)).Should().BeNull("failure releases the lease");
    }

    /// <summary>
    /// Regression for the race h9k run kill introduces (task: a run can be killed without
    /// killing its task): ending a monitored run's process directly leaves behind exactly the
    /// "died without a result" shape the test above exercises, landing squarely inside this
    /// monitor's own <c>DeadProcessGrace</c> window. Without <c>FailRunAsync</c>'s own
    /// already-terminal guard, the monitor would win that race once its grace period expired and
    /// silently overwrite a human's own <see cref="RunKilled"/> with <see cref="RunFailed"/>.
    /// </summary>
    [Fact]
    public async Task A_run_already_killed_before_its_dead_process_is_confirmed_is_never_also_failed()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(AssistantLine).Exit(1));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        // h9k run kill lands its own RunKilled the moment it ends the process — well before this
        // monitor's own DeadProcessGrace (5s) even confirms the process is gone, let alone before
        // FailRunAsync would otherwise run.
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new RunKilled(runId, KillReason.HumanRequested, node.OwnerId, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        // Long enough for the monitor to have reached FailRunAsync if the guard were missing.
        await Task.Delay(TimeSpan.FromSeconds(8), cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(
            RunState.Killed, "a human's own kill record must never be overwritten by the monitor's own dead-process handling");

        IReadOnlyList<object> events =
            [.. (await store.QuerySession().Events.FetchStreamAsync(runId, token: cts.Token)).Select(e => e.Data)];
        events.OfType<RunFailed>().Should().BeEmpty("a run already recorded as killed must never also be recorded as failed");
    }

    /// <summary>
    /// The sibling race, through the sawAnyResult branch instead of the no-result one (task: a
    /// run can be killed without killing its task; independent pre-PR review, cycle 2,
    /// adversarial lens): a session that DID write a terminal result line before h9k run kill
    /// ended its process still has that result read once the process actually exits —
    /// <c>CompleteRunAsync</c>'s own already-terminal guard, checked against the run AGGREGATE
    /// rather than the RunDetails projection (so nothing here needs to race a later event's own
    /// projection Apply the way the review-loop guards do), must find the run already Killed and
    /// record only this session's real spend, never a completion over the human's own kill.
    /// </summary>
    [Fact]
    public async Task A_run_killed_after_its_terminal_result_lands_still_records_its_tokens_but_never_a_completion()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        // Writes its result, then keeps running for 2s before exiting on its own — long enough
        // for this test to land RunKilled well before the process actually dies and
        // CompleteRunAsync reads the run fresh.
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(AssistantLine).Emit(ResultLine).Pause(2));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        // h9k run kill lands here, right after the result line is on disk but well before the
        // scripted process's own 2s pause elapses — mirroring FailRunAsync's sibling test above,
        // just through the branch that already has a real result to read.
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new RunKilled(runId, KillReason.HumanRequested, node.OwnerId, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        // Long enough for the process to actually exit and CompleteRunAsync to have run if the
        // guard were missing.
        await Task.Delay(TimeSpan.FromSeconds(5), cts.Token);

        await using IQuerySession query = store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        run.State.Should().Be(
            RunState.Killed,
            "a human's own kill record must never be overwritten by a completion arriving after it");

        IReadOnlyList<object> events =
            [.. (await store.QuerySession().Events.FetchStreamAsync(runId, token: cts.Token)).Select(e => e.Data)];
        events.OfType<TokensRecorded>().Should().ContainSingle(
            "the session still spent real tokens even though its own completion lost the race to the kill — "
            + "nothing else ever reads this dead session's stream.jsonl back once the run has retired");
        events.OfType<AgentSessionCompleted>().Should().BeEmpty("a run already recorded as killed must never also record a completion");
        events.OfType<VerificationPassed>().Should().BeEmpty("a run already recorded as killed must never also record a completion");
    }

    /// <summary>
    /// Catch-up's defect (backlog 39, origin incident 2026-08-21): every adopted case except
    /// ReviewParked used to skip the lease refresh, so the expiry sweep that runs one line
    /// later in startup order requeued the very task adoption had just reattached — two
    /// generations, one worktree, a full review cycle each. Adoption must win outright: the
    /// lease is refreshed before the sweep ever looks, so the same task is never both adopted
    /// and requeued.
    /// </summary>
    [Fact]
    public async Task Catch_up_adoption_of_a_live_process_refreshes_the_lease_so_the_sweep_never_requeues_it()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        // Long-running agent; by the time the "restarted daemon" adopts it the heartbeat
        // already reads as expired — exactly the sleep-through-restart shape.
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(AssistantLine).Pause(30));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Store(new TaskLease
            {
                Id = taskId, NodeId = node.NodeId, LeaseGeneration = 1,
                HeartbeatAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            });
            await session.SaveChangesAsync(cts.Token);
        }

        RunSupervisor supervisor = NewSupervisor(store, node);
        OrphanAdoption adoption = await supervisor.AdoptOrphansAsync(cts.Token);
        adoption.RunsAdopted.Should().BeGreaterThanOrEqualTo(1);

        // The sweep gets a process manager that reports every pid dead (Copilot review, PR
        // #30): SweepExpiredLeasesAsync has its own local-liveness check
        // (DispatchEngine.LocalRunProcessIsAlive), and a real UnixProcessManager here would
        // see the still-sleeping agent alive and refresh the lease on that basis alone — the
        // assertions below would pass even with AdoptOrphansAsync's own
        // RefreshAdoptedLeaseAsync deleted. Denying the sweep that signal means the only
        // thing that can keep the lease fresh by the time it runs is adoption's own refresh.
        DaemonOptions options = new() { MaxConcurrentTaskRuns = 500, LeaseTimeout = TimeSpan.FromSeconds(60) };
        DispatchEngine engine = new(
            store, node, new DaemonConnection(postgres.ConnectionString), new FakeProcessManager(),
            new LaunchHoldEngine(store, NullLogger<LaunchHoldEngine>.Instance),
            Options.Create(options), NullLogger<DispatchEngine>.Instance);
        await engine.SweepExpiredLeasesAsync(cts.Token);

        await using (IQuerySession query = store.QuerySession())
        {
            TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
            task.State.Value.Should().Be(
                "Claimed", "adoption already reattached this run — the sweep must not also requeue it");

            TaskLease lease = (await query.LoadAsync<TaskLease>(taskId, cts.Token))!;
            lease.HeartbeatAt.Should().BeAfter(
                DateTimeOffset.UtcNow.AddMinutes(-1), "adoption refreshed the heartbeat before the sweep ran");
        }

        try
        {
            Process.GetProcessById(processId).Kill(entireProcessTree: true);
        }
        catch (ArgumentException)
        {
        }
    }

    /// <summary>
    /// The generation fence (backlog 39): a stale generation's run — one a requeue-and-
    /// reclaim already superseded — must not fail the task the live generation is working,
    /// nor take that generation's lease with it. Origin incident (2026-08-21 evening): this
    /// exact path wrote the task Failed while the live generation's fix session was
    /// mid-flight, and a dependent's crying-wolf hold re-armed off the lie.
    /// </summary>
    [Fact]
    public async Task A_stale_generations_run_dying_does_not_fail_the_live_generations_task_or_lease()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid staleRunId) = await SeedClaimedTaskAsync(store, cts.Token);

        // A requeue-and-reclaim moved the task on to generation 2 under a fresh run while
        // the stale run (generation 1) is still the one this test's fake agent is attached to.
        Guid liveRunId = DomainId.New();
        await using (IDocumentSession session = store.LightweightSession())
        {
            TaskAggregate task = (await session.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
            var requeued = TaskDecider.Requeue(task, RequeueReason.LeaseExpired, Now);
            task.Apply(requeued);
            var reclaimed = TaskDecider.Claim(task, node.NodeId, node.OwnerId, liveRunId, Now);
            session.Events.Append(taskId, requeued, reclaimed);
            session.Store(new TaskLease { Id = taskId, NodeId = node.NodeId, LeaseGeneration = 2, HeartbeatAt = Now });
            await session.SaveChangesAsync(cts.Token);
        }

        int processId = SpawnFakeAgent(staleRunId, FakeAgentScript.New().Emit(AssistantLine).Exit(1));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, staleRunId, processId, cts.Token);

        ListLogger<RunSupervisor> logger = new();
        RunSupervisor supervisor = NewSupervisor(store, node, logger: logger);
        supervisor.StartMonitoring(staleRunId, RunPaths.GlobalDirectory(staleRunId), taskId, processId, startedAt, cts.Token);

        RunDetails staleDetails = await WaitForStateAsync(store, staleRunId, "Failed", cts.Token);
        staleDetails.FailureReason.Should().Contain("without a result");

        await using IQuerySession query = store.QuerySession();
        TaskListItem task2 = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task2.State.Value.Should().Be("Claimed", "the live generation's claim must survive the stale run's failure");
        task2.LeaseGeneration.Should().Be(2);

        (await query.LoadAsync<TaskLease>(taskId, cts.Token)).Should().NotBeNull(
            "the stale run's failure must not release the live generation's lease");

        logger.Lines.Should().Contain(line =>
            line.Contains("run at generation 1") && line.Contains("at generation 2 - rejected"));
    }

    /// <summary>
    /// The startup-adoption grouping fix itself (backlog 39, this task's headline acceptance
    /// criterion): a requeue-and-reclaim that landed while the daemon was down leaves one task
    /// with two non-terminal runs on this node — the stale generation this daemon was still
    /// tailing, and the fresh claim the live generation holds. AdoptOrphansAsync must adopt
    /// only the live one and retire the stale one, never both — adopting both double-books the
    /// task exactly like the live-process check a few lines above already exists to prevent.
    /// </summary>
    [Fact]
    public async Task Two_non_terminal_runs_on_one_task_adopt_the_live_generation_and_retire_the_stale_one()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid staleRunId) = await SeedClaimedTaskAsync(store, cts.Token);

        // A requeue-and-reclaim moved the task on to generation 2 under a fresh run while the
        // stale run (generation 1) is still recorded non-terminal for this node — exactly the
        // shape a catch-up running during downtime leaves behind.
        Guid liveRunId = DomainId.New();
        await using (IDocumentSession session = store.LightweightSession())
        {
            TaskAggregate task = (await session.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
            var requeued = TaskDecider.Requeue(task, RequeueReason.LeaseExpired, Now);
            task.Apply(requeued);
            var reclaimed = TaskDecider.Claim(task, node.NodeId, node.OwnerId, liveRunId, Now);
            session.Events.Append(taskId, requeued, reclaimed);
            session.Store(new TaskLease { Id = taskId, NodeId = node.NodeId, LeaseGeneration = 2, HeartbeatAt = Now });

            // "/tmp/wt-test-live" is left non-existent for the same reason
            // SeedClaimedTaskAsync's own "/tmp/wt-test" is (see the inline comment above that
            // method's own RunDispatched call): this task
            // still carries the unregistered project id SeedClaimedTaskAsync seeded above, so
            // nothing along AdoptOrphansAsync's path here ever loads real ProjectDetails and
            // reaches a spawn into this worktree — the live run stays a still-sleeping fake
            // agent for the whole test, never far enough along to try.
            session.Events.StartStream<RunAggregate>(liveRunId, new RunDispatched(
                liveRunId, taskId, node.NodeId, node.OwnerId, 2, DomainId.New(),
                "/tmp/wt-test-live", "task/test-live", ExecutorMode.Subscription, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        int staleProcessId = SpawnFakeAgent(staleRunId, FakeAgentScript.New().Emit(AssistantLine).Pause(30));
        await RecordProcessStartedAsync(store, staleRunId, staleProcessId, cts.Token);
        int liveProcessId = SpawnFakeAgent(liveRunId, FakeAgentScript.New().Emit(AssistantLine).Pause(30));
        await RecordProcessStartedAsync(store, liveRunId, liveProcessId, cts.Token);

        ListLogger<RunSupervisor> logger = new();
        RunSupervisor supervisor = NewSupervisor(store, node, logger: logger);
        try
        {
            await supervisor.AdoptOrphansAsync(cts.Token);

            await using IQuerySession query = store.QuerySession();
            RunDetails staleDetails = (await query.LoadAsync<RunDetails>(staleRunId, cts.Token))!;
            staleDetails.State.Should().Be(RunState.Superseded,
                "the stale generation's run must be retired, not adopted alongside the live one");

            RunDetails liveDetails = (await query.LoadAsync<RunDetails>(liveRunId, cts.Token))!;
            liveDetails.State.IsLive.Should().BeTrue(
                "the live generation's own run is adopted and left running, not retired alongside its stale sibling");

            TaskListItem task2 = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
            task2.State.Value.Should().Be("Claimed", "the live generation's claim is untouched");
            task2.LeaseGeneration.Should().Be(2);
            (await query.LoadAsync<TaskLease>(taskId, cts.Token)).Should().NotBeNull(
                "the stale run's retirement must not release the live generation's lease");

            logger.Lines.Should().Contain(line =>
                line.Contains(staleRunId.ToString()) && line.Contains("retired instead of adopted"),
                "the grouping check must name the stale run it chose not to adopt");
        }
        finally
        {
            try { Process.GetProcessById(staleProcessId).Kill(entireProcessTree: true); } catch (ArgumentException) { }
            try { Process.GetProcessById(liveProcessId).Kill(entireProcessTree: true); } catch (ArgumentException) { }
        }
    }

    /// <summary>
    /// The usage-limit shape parks rather than fails (backlog 40): the run stream
    /// records what was observed, but the task stays Claimed — worktree and lease intact —
    /// instead of going through TaskDecider.Fail and releasing them.
    /// </summary>
    [Fact]
    public async Task A_budget_exhausted_result_parks_the_run_and_leaves_the_task_claimed()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        const string budgetResultLine =
            """{"type":"result","subtype":"error_during_execution","is_error":true,"result":"Claude AI usage limit reached|1762952400"}""";
        int processId = SpawnFakeAgent(runId,
            FakeAgentScript.New().Emit(AssistantLine).Emit(budgetResultLine));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "BudgetParked", cts.Token);
        details.ParkedReason.Should().Be("token budget exhausted - resumes when the subscription window resets");
        details.FailureReason.Should().BeNull("this is a wait, not a failure");

        await using IQuerySession query = store.QuerySession();
        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Value.Should().Be("Claimed", "the work is intact; nothing here demands a human retry");
        (await query.LoadAsync<TaskLease>(taskId, cts.Token)).Should().NotBeNull(
            "a budget park keeps the lease exactly the way a review park does");
    }

    /// <summary>
    /// A spike's own declared turn budget doing its job (task: TaskConstraints gains its first
    /// consumer): the build session's terminal result carries Claude Code's own
    /// <c>error_max_turns</c> subtype and no result text, which the generic error path would
    /// otherwise retry once and then fail outright, discarding whatever findings the session had
    /// already written. This must instead read the same as a wall-clock or live-token kill: the
    /// task closes out Done with a BudgetExhausted verdict, never Failed (independent pre-PR
    /// review, cycle 1, adversarial lens, high).
    /// </summary>
    [Fact]
    public async Task A_build_sessions_own_max_turns_cutoff_closes_a_spike_out_budget_exhausted_never_failed()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedSpikeWithBudgetAsync(store, maxTurns: 5, cts.Token);

        const string maxTurnsResultLine =
            """{"type":"result","subtype":"error_max_turns","is_error":true,"num_turns":5,"usage":{"input_tokens":500,"output_tokens":200}}""";
        int processId = SpawnFakeAgent(runId,
            FakeAgentScript.New().Emit(AssistantLine).Emit(maxTurnsResultLine));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "Completed", cts.Token);
        details.FailureReason.Should().BeNull("a declared turn budget doing its job is not this run failing");

        await using IQuerySession query = store.QuerySession();
        TaskDetails task = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        task.State.Should().Be(TaskState.Done, "a budget-ended spike closes out normally");
        task.SpikeVerdict.Should().Be(SpikeVerdict.BudgetExhausted);

        List<object> runEvents = [.. (await query.Events.FetchStreamAsync(runId, token: cts.Token)).Select(e => e.Data)];
        runEvents.OfType<RunFailed>().Should().BeEmpty("the generic error path must never also fail this run");
        runEvents.OfType<RunSessionErrorRetried>().Should().BeEmpty(
            "a declared turn cap doing its job is not the ordinary one-shot in-place retry's business either");
    }

    /// <summary>
    /// A pr-review mention follow-up's own hard turn cap (task 7ae690f5,
    /// <c>PrReviewMentionFollowUpMaxTurns</c>) must end the run outright rather than spend the
    /// ordinary one-shot error-result retry on it: that retry resumes through
    /// <c>PrimarySessionResumer</c> with <c>task.Constraints?.MaxTurns</c>, which is null for
    /// every mention-minted task, so letting this fall through to the generic retry branch would
    /// spend the cap once and then run the resumed session with no turn limit at all (independent
    /// pre-PR review, cycle 1, both lenses).
    /// </summary>
    [Fact]
    public async Task A_mention_follow_ups_own_max_turns_cutoff_fails_the_task_outright_never_retried_unbounded()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedPrReviewMentionFollowUpAsync(store, cts.Token);

        const string maxTurnsResultLine =
            """{"type":"result","subtype":"error_max_turns","is_error":true,"num_turns":40,"usage":{"input_tokens":500,"output_tokens":200}}""";
        int processId = SpawnFakeAgent(runId,
            FakeAgentScript.New().Emit(AssistantLine).Emit(maxTurnsResultLine));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "Failed", cts.Token);
        details.FailureReason.Should().Be(RunDetails.MentionFollowUpTurnBudgetExhausted);

        await using IQuerySession query = store.QuerySession();
        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Value.Should().Be("Failed", "a follow-up that never gets to finish must not be left claimed forever");

        List<object> runEvents = [.. (await query.Events.FetchStreamAsync(runId, token: cts.Token)).Select(e => e.Data)];
        runEvents.OfType<RunSessionErrorRetried>().Should().BeEmpty(
            "the ordinary one-shot in-place retry must never be spent on a capped follow-up: its own resume "
            + "carries no turn cap of its own for a mention-minted task");
        runEvents.OfType<RunFailed>().Should().ContainSingle().Which.Reason.Should().Be(
            RunDetails.MentionFollowUpTurnBudgetExhausted);
    }

    /// <summary>
    /// The zero-work shape (task: a session that exits at once with no work done is treated as
    /// the node failing to launch sessions) — one turn, zero tokens, sub-second, exactly the
    /// 2026-09-07 outage's own signature — holds the run and raises the node-wide launch hold,
    /// rather than spending the ordinary in-place retry or failing outright.
    /// </summary>
    [Fact]
    public async Task A_zero_work_error_result_holds_the_run_and_raises_the_node_wide_launch_hold()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        const string zeroWorkResultLine =
            """{"type":"result","subtype":"error_during_execution","is_error":true,"num_turns":1,"duration_ms":150,"usage":{"input_tokens":0,"cache_read_input_tokens":0,"cache_creation_input_tokens":0,"output_tokens":0},"result":"Failed to authenticate: OAuth session expired and could not be refreshed"}""";
        int processId = SpawnFakeAgent(runId,
            FakeAgentScript.New().Emit(AssistantLine).Emit(zeroWorkResultLine));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "LaunchHeld", cts.Token);
        details.ParkedReason.Should().Contain("waiting on the node");
        details.FailureReason.Should().BeNull("this is a hold, not a failure");
        details.ActiveSessions.Should().BeEmpty(
            "the process this hold caught has already exited; h9k status must not still read it as a live session (Copilot review, PR #317)");

        await using IQuerySession query = store.QuerySession();
        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Value.Should().Be("Claimed", "the work is intact; the node, not this task, is what's waiting");

        List<object> events = [.. (await query.Events.FetchStreamAsync(runId, token: cts.Token)).Select(e => e.Data)];
        events.OfType<RunLaunchHeld>().Should().ContainSingle();
        events.OfType<RunFailed>().Should().BeEmpty("a launch failure never fails its run");
        events.OfType<RunSessionErrorRetried>().Should().BeEmpty(
            "a launch failure never spends the ordinary one-shot in-place retry budget either");

        NodeDetails? nodeDetails = await query.LoadAsync<NodeDetails>(node.NodeId, cts.Token);
        nodeDetails.Should().NotBeNull();
        nodeDetails!.LaunchHoldActive.Should().BeTrue();
        nodeDetails.LaunchHoldCauseText.Should().Be("Failed to authenticate: OAuth session expired and could not be refreshed");
        nodeDetails.LaunchHoldRunCount.Should().Be(1);
    }

    /// <summary>
    /// The "two shapes are told apart" proof at the caller level (task: a session that exits at
    /// once with no work done is treated as the node failing to launch sessions): a result that
    /// numerically matches the zero-work shape exactly — one turn, zero tokens, sub-second — but
    /// carries the recognizable usage-limit text must still park for the budget, never raise the
    /// node-wide hold, because <c>BudgetExhaustionParser</c> is checked first. Classification is
    /// on the shape everywhere else, but this one text is still what routes to the existing
    /// hourly-clock recovery rather than the node-wide one.
    /// </summary>
    [Fact]
    public async Task A_result_shaped_like_a_launch_failure_but_carrying_the_usage_limit_text_still_parks_for_budget()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        const string budgetShapedLikeLaunchFailure =
            """{"type":"result","subtype":"error_during_execution","is_error":true,"num_turns":1,"duration_ms":150,"usage":{"input_tokens":0,"cache_read_input_tokens":0,"cache_creation_input_tokens":0,"output_tokens":0},"result":"Claude AI usage limit reached|1762952400"}""";
        int processId = SpawnFakeAgent(runId,
            FakeAgentScript.New().Emit(AssistantLine).Emit(budgetShapedLikeLaunchFailure));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "BudgetParked", cts.Token);
        details.ParkedReason.Should().Be("token budget exhausted - resumes when the subscription window resets");

        await using IQuerySession query = store.QuerySession();
        List<object> events = [.. (await query.Events.FetchStreamAsync(runId, token: cts.Token)).Select(e => e.Data)];
        events.OfType<RunLaunchHeld>().Should().BeEmpty("the budget-exhausted text must win even though the shape also matches a launch failure");

        NodeDetails? nodeDetails = await query.LoadAsync<NodeDetails>(node.NodeId, cts.Token);
        (nodeDetails is null || !nodeDetails.LaunchHoldActive).Should().BeTrue(
            "the node-wide launch hold must never be raised for a result the budget park already explains");
    }

    /// <summary>
    /// The probe's own resume path (task: a session that exits at once with no work done is
    /// treated as the node failing to launch sessions) — <c>RunSupervisor.ResumeLaunchHeldRunAsync</c>
    /// is exactly the call <c>LaunchHoldMonitor</c> makes, whether it is relaunching the oldest
    /// held run or resuming every other one once the hold clears. A relaunch that records real
    /// tokens is what clears the node-wide hold, the same evidence a fresh, unrelated session
    /// completing would give.
    /// </summary>
    [Fact]
    public async Task A_launch_held_runs_relaunch_that_records_real_tokens_clears_the_node_wide_hold()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskWithProjectAsync(store, cts.Token);

        const string zeroWorkResultLine =
            """{"type":"result","subtype":"error_during_execution","is_error":true,"num_turns":1,"duration_ms":150,"usage":{"input_tokens":0,"cache_read_input_tokens":0,"cache_creation_input_tokens":0,"output_tokens":0},"result":"Failed to authenticate"}""";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(AssistantLine).Emit(zeroWorkResultLine));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        ScriptedResumeExecutor resumeExecutor = new(ResultLine);
        RunSupervisor supervisor = NewSupervisor(store, node, executor: resumeExecutor);
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails held = await WaitForStateAsync(store, runId, "LaunchHeld", cts.Token);

        // The probe: relaunch the held run directly, the same call LaunchHoldMonitor makes.
        (await supervisor.ResumeLaunchHeldRunAsync(held, cts.Token)).Should().BeTrue();

        await WaitForEventCountAsync<AgentSessionCompleted>(store, runId, 2, cts.Token);
        resumeExecutor.Spawns.Should().ContainSingle("exactly one relaunch spawn");

        await using IQuerySession query = store.QuerySession();
        NodeDetails? nodeDetails = await query.LoadAsync<NodeDetails>(node.NodeId, cts.Token);
        nodeDetails!.LaunchHoldActive.Should().BeFalse(
            "the relaunch recorded real tokens, which is what clears the node-wide hold");
    }

    /// <summary>
    /// "a daemon restart resumes the hold rather than relaunching held sessions at startup"
    /// (acceptance) — mirrors <c>ReviewParked</c>/<c>BudgetParked</c>'s own adoption branch
    /// exactly: the lease is refreshed so the expiry sweep never requeues the task out from
    /// under it, and nothing is spawned. <c>LaunchHoldMonitor</c>'s own probe, on its own
    /// backoff, is what eventually resumes it — never adoption itself.
    /// </summary>
    [Fact]
    public async Task A_daemon_restart_refreshes_a_launch_helds_lease_without_relaunching_it()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new AgentSessionCompleted(runId, Now));
            session.Events.Append(runId, new RunLaunchHeld(runId, "Failed to authenticate", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        // As stale as a real gap of daemon downtime would leave it.
        await using (IDocumentSession session = store.LightweightSession())
        {
            TaskLease lease = (await session.LoadAsync<TaskLease>(taskId, cts.Token))!;
            lease.HeartbeatAt = Now.AddHours(-1);
            session.Store(lease);
            await session.SaveChangesAsync(cts.Token);
        }

        ScriptedResumeExecutor resumeExecutor = new(ResultLine);
        RunSupervisor restarted = NewSupervisor(store, node, executor: resumeExecutor);
        OrphanAdoption adoption = await restarted.AdoptOrphansAsync(cts.Token);

        resumeExecutor.Spawns.Should().BeEmpty(
            "a daemon restart resumes the hold rather than relaunching held sessions at startup");
        adoption.RunsAdopted.Should().BeGreaterThanOrEqualTo(1);

        await using IQuerySession query = store.QuerySession();
        RunDetails details = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        details.State.Value.Should().Be("LaunchHeld", "adoption never touches a held run's own state");
        TaskLease refreshed = (await query.LoadAsync<TaskLease>(taskId, cts.Token))!;
        refreshed.HeartbeatAt.Should().BeAfter(
            Now.AddHours(-1), "the lease is refreshed so the expiry sweep never requeues the task out from under it");
    }

    /// <summary>
    /// The claim-moved-on guard in <c>ResumeLaunchHeldRunAsync</c> must retire the run rather than
    /// leave it <c>LaunchHeld</c> forever (independent pre-PR review, cycle 1, both lenses): an
    /// operator abandoning the oldest held task during an outage — the exact way out
    /// <c>PrReviewSentinelClaim</c>'s own text points to — leaves <c>TaskAbandoned.CurrentRunId</c>
    /// untouched, so without retiring here this run would keep winning
    /// <c>LaunchHoldEngine.OldestHeldRunAsync</c>'s own sort (it sorts by <c>LaunchHeldAt</c>,
    /// which nothing else here ever touches) and starve every other held run's own probe, wedging
    /// the node-wide hold open for good.
    /// </summary>
    [Fact]
    public async Task A_launch_held_runs_abandoned_task_is_retired_instead_of_left_wedged()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new AgentSessionCompleted(runId, Now));
            session.Events.Append(runId, new RunLaunchHeld(runId, "Failed to authenticate", Now));

            TaskAggregate task = (await session.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
            session.Events.Append(taskId, TaskDecider.Abandon(task, "not needed any more", Now, node.OwnerId));
            session.Delete<TaskLease>(taskId);
            await session.SaveChangesAsync(cts.Token);
        }

        RunDetails held = (await store.QuerySession().LoadAsync<RunDetails>(runId, cts.Token))!;
        held.State.Should().Be(RunState.LaunchHeld);

        RunSupervisor supervisor = NewSupervisor(store, node);
        (await supervisor.ResumeLaunchHeldRunAsync(held, cts.Token)).Should().BeFalse(
            "the task's claim moved on (abandoned) while this run sat held — nothing here left to resume");

        await using IQuerySession query = store.QuerySession();
        RunDetails retired = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        retired.State.Should().Be(
            RunState.Superseded,
            "a run whose claim moved on while launch-held must be retired, not left LaunchHeld forever wedging the oldest-held sort");
    }

    /// <summary>
    /// A launch-held run whose own resumed spawn keeps failing — a removed worktree, for one —
    /// must not stay LaunchHeld forever: its own LaunchHeldAt never moves, so it would keep
    /// winning OldestHeldRunAsync's oldest-first sort and starve every other held run's own probe,
    /// wedging the node's claim gate shut for good (independent pre-PR review, cycle 1,
    /// adversarial lens). A handful of consecutive spawn failures gives up and fails the run
    /// instead, exactly as an ordinary session-error retry's own SpawnFailed already does.
    /// <see cref="SeedClaimedTaskAsync"/>'s own unregistered project id is what makes every
    /// resume attempt here fail to spawn, deterministically, without a real process or a custom
    /// throwing executor.
    /// </summary>
    [Fact]
    public async Task A_launch_held_runs_resume_that_keeps_failing_to_spawn_is_eventually_failed_instead_of_wedged_forever()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new AgentSessionCompleted(runId, Now));
            session.Events.Append(runId, new RunLaunchHeld(runId, "Failed to authenticate", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        RunSupervisor supervisor = NewSupervisor(store, node);

        for (int attempt = 1; attempt <= 4; attempt++)
        {
            RunDetails held = (await store.QuerySession().LoadAsync<RunDetails>(runId, cts.Token))!;
            (await supervisor.ResumeLaunchHeldRunAsync(held, cts.Token)).Should().BeFalse();
            RunDetails afterAttempt = (await store.QuerySession().LoadAsync<RunDetails>(runId, cts.Token))!;
            afterAttempt.State.Should().Be(
                RunState.LaunchHeld, $"attempt {attempt} of 4 has not yet reached the consecutive-failure cap");
        }

        RunDetails stillHeld = (await store.QuerySession().LoadAsync<RunDetails>(runId, cts.Token))!;
        (await supervisor.ResumeLaunchHeldRunAsync(stillHeld, cts.Token)).Should().BeFalse();

        RunDetails final = (await store.QuerySession().LoadAsync<RunDetails>(runId, cts.Token))!;
        final.State.Should().Be(
            RunState.Failed,
            "five consecutive spawn failures give up rather than wedging every other held run behind this one forever");
        final.FailureReason.Should().Contain("Launch-hold resume spawn failed");

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Value.Should().Be("Failed");
    }

    /// <summary>
    /// A session that was already running before the node-wide hold was ever raised proves
    /// nothing about whether a fresh launch works right now — only that something already in
    /// flight eventually finished for its own, unrelated reason (independent pre-PR review, cycle
    /// 1, adversarial lens: the 2026-09-07 outage's own shape, where several sessions were mid-run
    /// when the credential expired, and each one's own next API call later failed for real).
    /// <see cref="RunSupervisor.CompleteRunAsync"/> must not treat that completion as fresh
    /// evidence.
    /// </summary>
    [Fact]
    public async Task A_normal_completion_from_a_session_that_predates_the_hold_does_not_clear_it()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(AssistantLine).Emit(ResultLine));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        // A real gap, well past LaunchHoldEngine's own clock-skew grace for an OS-reported
        // process start time (ProcessManagerBase.StartTimeTolerance's identical 2-second
        // tolerance) — otherwise this process's own start time and the raise below could land
        // within that grace window and this test would stop proving what it claims to.
        await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);

        // Raised only after this session's own process already started — an unrelated launch
        // failure the same outage caught elsewhere on this node.
        LaunchHoldEngine launchHold = new(store, NullLogger<LaunchHoldEngine>.Instance);
        await launchHold.RaiseOrJoinAsync(node.NodeId, DomainId.New(), "Failed to authenticate", cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);
        await WaitForStateAsync(store, runId, "Verifying", cts.Token);

        NodeDetails? nodeDetails = await launchHold.CurrentHoldAsync(node.NodeId, cts.Token);
        nodeDetails!.LaunchHoldActive.Should().BeTrue(
            "this session's own process started before the hold was raised, so its completion is not fresh evidence a launch works now");
    }

    /// <summary>
    /// A probe's own relaunch that spawned fine, has survived well past the zero-work window, and
    /// has actually printed evidence of real work to its own stream file is already real evidence
    /// the node can launch, even before it finishes (independent pre-PR review, cycle 1, both
    /// lenses, low) — without this, a probe that resumes a long build session keeps the whole node
    /// blocked from new claims, and the NEEDS YOU banner up, for that session's entire length,
    /// which can run for an hour or more. "Still Running" alone is not this evidence (criterion 3,
    /// "the first launch that records tokens clears the hold") — the companion test below,
    /// <see cref="A_still_running_probe_with_no_recorded_usage_does_not_clear_the_hold"/>, proves
    /// a hung process gets none of this early clear (independent pre-PR review, cycle 1,
    /// conformance lens).
    /// </summary>
    [Fact]
    public async Task A_still_running_probe_past_the_zero_work_window_clears_the_hold_before_it_finishes()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        await using (IDocumentSession session = store.LightweightSession())
        {
            // The probe's own resumed spawn: the run leaves LaunchHeld for Running, exactly as
            // RunResumed/RunProcessStarted already does, without needing a real live process
            // (ClearIfLastProbeIsStillRunningAsync reads RunDetails.State, never process
            // liveness).
            session.Events.Append(runId, new RunProcessStarted(runId, 4484, Now));
            session.Events.Append(node.NodeId, new NodeLaunchHoldRaised(node.NodeId, "Failed to authenticate", Now));
            session.Events.Append(node.NodeId, new NodeLaunchHoldRunHeld(node.NodeId, runId, Now));
            session.Events.Append(node.NodeId, new NodeLaunchHoldProbed(node.NodeId, runId, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        RunDetails running = (await store.QuerySession().LoadAsync<RunDetails>(runId, cts.Token))!;
        running.State.Should().Be(RunState.Running, "the probe's own resume already spawned; the run is no longer LaunchHeld");

        // Real work in flight: an assistant turn carrying nonzero usage, the evidence
        // ClearIfLastProbeIsStillRunningAsync now reads off the stream file rather than trusting
        // "still Running" alone.
        string runDirectory = RunPaths.GlobalDirectory(runId);
        Directory.CreateDirectory(runDirectory);
        await File.WriteAllTextAsync(RunPaths.StreamFile(runDirectory), AssistantLineWithUsage + "\n", cts.Token);

        LaunchHoldEngine launchHold = new(store, NullLogger<LaunchHoldEngine>.Instance);
        RunSupervisor supervisor = NewSupervisor(store, node);
        LaunchHoldMonitor monitor = new(
            launchHold, supervisor, node, store, Options.Create(new DaemonOptions()), NullLogger<LaunchHoldMonitor>.Instance);

        // Now (2026-08-16) is real wall-clock weeks in the past, so LaunchFailureMaxDuration's
        // default 2-second window has long since elapsed without any test-visible sleep.
        await monitor.SweepOnceAsync(cts.Token);

        NodeDetails? nodeDetails = await launchHold.CurrentHoldAsync(node.NodeId, cts.Token);
        nodeDetails!.LaunchHoldActive.Should().BeFalse(
            "the last-probed run left LaunchHeld for Running, has survived well past the zero-work window, and has actually recorded usage");
    }

    /// <summary>
    /// The companion to the test above: a probe that spawned fine and has stayed alive well past
    /// the zero-work window — but never printed a single line of real work, the shape of a process
    /// stuck retrying a failing API call — must NOT clear the hold on "still Running" alone
    /// (independent pre-PR review, cycle 1, conformance lens, criterion 3: "the first launch that
    /// records tokens clears the hold"). Before this fix, ClearIfLastProbeIsStillRunningAsync
    /// cleared on RunDetails.State alone and logged "a relaunch recorded tokens" even though none
    /// were ever observed.
    /// </summary>
    [Fact]
    public async Task A_still_running_probe_with_no_recorded_usage_does_not_clear_the_hold()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new RunProcessStarted(runId, 4484, Now));
            session.Events.Append(node.NodeId, new NodeLaunchHoldRaised(node.NodeId, "Failed to authenticate", Now));
            session.Events.Append(node.NodeId, new NodeLaunchHoldRunHeld(node.NodeId, runId, Now));
            session.Events.Append(node.NodeId, new NodeLaunchHoldProbed(node.NodeId, runId, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        // No stream file at all — exactly what a resumed process that has not printed a single
        // line yet leaves behind.
        LaunchHoldEngine launchHold = new(store, NullLogger<LaunchHoldEngine>.Instance);
        RunSupervisor supervisor = NewSupervisor(store, node);
        LaunchHoldMonitor monitor = new(
            launchHold, supervisor, node, store, Options.Create(new DaemonOptions()), NullLogger<LaunchHoldMonitor>.Instance);

        await monitor.SweepOnceAsync(cts.Token);

        NodeDetails? nodeDetails = await launchHold.CurrentHoldAsync(node.NodeId, cts.Token);
        nodeDetails!.LaunchHoldActive.Should().BeTrue(
            "the last-probed run has survived past the zero-work window but never printed any evidence of real work");
    }

    /// <summary>
    /// The sweep's own half of the wedge-open fix (independent pre-PR review, cycle 3, both
    /// lenses): a hold whose only held run was retired while it sat held (an abandon, a
    /// lease-expiry requeue-and-reclaim) has nothing left to probe and nothing that could ever
    /// supply evidence, so <see cref="LaunchHoldMonitor.SweepOnceAsync"/> must clear it rather
    /// than leave the dispatcher's claim gate shut for good.
    /// </summary>
    [Fact]
    public async Task A_sweep_clears_a_standing_hold_once_every_held_run_moved_on()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid _, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);
        LaunchHoldEngine launchHold = new(store, NullLogger<LaunchHoldEngine>.Instance);
        await RetireLeftoverLaunchHeldRunsAsync(store, launchHold, node, cts.Token);

        await using (IDocumentSession session = store.LightweightSession())
        {
            // Held, then retired as stale exactly the way ResumeLaunchHeldRunAsync's own
            // claim-moved-on guard retires it. The hold is raised at the fixed historical Now, so
            // its probe backoff has long since elapsed without any test-visible sleep.
            session.Events.Append(runId, new AgentSessionCompleted(runId, Now));
            session.Events.Append(runId, new RunLaunchHeld(runId, "Failed to authenticate", Now));
            session.Events.Append(runId, new RunSuperseded(runId, 2, Now));
            session.Events.Append(node.NodeId, new NodeLaunchHoldRaised(node.NodeId, "Failed to authenticate", Now));
            session.Events.Append(node.NodeId, new NodeLaunchHoldRunHeld(node.NodeId, runId, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        LaunchHoldMonitor monitor = new(
            launchHold, NewSupervisor(store, node), node, store, Options.Create(new DaemonOptions()),
            NullLogger<LaunchHoldMonitor>.Instance);
        await monitor.SweepOnceAsync(cts.Token);

        (await launchHold.CurrentHoldAsync(node.NodeId, cts.Token))!.LaunchHoldActive.Should().BeFalse(
            "the only held run's claim moved on, so the sweep must clear the hold instead of leaving it standing forever");
    }

    /// <summary>
    /// The race the sweep's force-clear must not lose (independent pre-PR review, cycle 4,
    /// adversarial lens): a run that has joined the hold but whose own <see cref="RunLaunchHeld"/>
    /// has not landed yet is invisible to <c>OldestHeldRunAsync</c>, so the sweep reads "nothing
    /// left held". The clear must still see that the hold names a live run and leave it standing.
    /// </summary>
    [Fact]
    public async Task A_sweep_keeps_the_hold_standing_while_a_run_it_names_is_still_live()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid _, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);
        LaunchHoldEngine launchHold = new(store, NullLogger<LaunchHoldEngine>.Instance);
        await RetireLeftoverLaunchHeldRunsAsync(store, launchHold, node, cts.Token);

        await using (IDocumentSession session = store.LightweightSession())
        {
            // Joined on the node stream, still Running on its own: RunSupervisor.CompleteRunAsync's
            // node-stream step has committed and its run-stream step has not.
            session.Events.Append(runId, new RunProcessStarted(runId, 4486, Now));
            session.Events.Append(node.NodeId, new NodeLaunchHoldRaised(node.NodeId, "Failed to authenticate", Now));
            session.Events.Append(node.NodeId, new NodeLaunchHoldRunHeld(node.NodeId, runId, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        LaunchHoldMonitor monitor = new(
            launchHold, NewSupervisor(store, node), node, store, Options.Create(new DaemonOptions()),
            NullLogger<LaunchHoldMonitor>.Instance);
        await monitor.SweepOnceAsync(cts.Token);

        NodeDetails? hold = await launchHold.CurrentHoldAsync(node.NodeId, cts.Token);
        hold!.LaunchHoldActive.Should().BeTrue(
            "the hold names a run that is still live, so clearing it would discard a join that is still landing");
        hold.LaunchHoldProbeCount.Should().Be(0, "nothing is LaunchHeld yet, so there was nothing to probe either");
    }

    /// <summary>
    /// The sweep's own inactive-branch loop resumes every leftover LaunchHeld run once the hold
    /// clears, without ever checking the node's own concurrency ceiling — the dispatcher's claim
    /// gate reopens the instant the hold clears too, and may already be filling the same slots this
    /// loop's own earlier resumes just occupied (independent pre-PR review, cycle 1, adversarial
    /// lens, low). A ceiling of one must admit exactly one of two held runs per tick, leaving the
    /// other LaunchHeld for a later tick rather than putting more live session trees on this node
    /// than it is configured to carry.
    /// </summary>
    [Fact]
    public async Task A_sweep_resuming_every_held_run_stops_at_the_nodes_own_concurrency_ceiling()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;

        // A node minted just for this test (NodeBootstrapSeed.NewIsolatedNodeAsync), not the one
        // class-shared node every other test in this file resolves and reuses: the ceiling below
        // is measured, then relied on again moments later inside SweepOnceAsync's own independent
        // re-count, so nothing outside this test's own two seeded runs may be able to move it in
        // between. A_hold_probe_stops_at_the_nodes_own_concurrency_ceiling names the concrete
        // failure this closes for both of this pair's tests.
        NodeContext node = await NodeBootstrapSeed.NewIsolatedNodeAsync(store, cts.Token);
        (NodeContext _, Guid _, Guid runIdA) = await SeedClaimedTaskWithProjectAsync(store, node, cts.Token);
        (NodeContext _, Guid _, Guid runIdB) = await SeedClaimedTaskWithProjectAsync(store, node, cts.Token);
        LaunchHoldEngine launchHold = new(store, NullLogger<LaunchHoldEngine>.Instance);

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runIdA, new AgentSessionCompleted(runIdA, Now));
            session.Events.Append(runIdA, new RunLaunchHeld(runIdA, "Failed to authenticate", Now));
            session.Events.Append(runIdB, new AgentSessionCompleted(runIdB, Now));
            session.Events.Append(runIdB, new RunLaunchHeld(runIdB, "Failed to authenticate", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        // With A and B already LaunchHeld rather than counted while still Dispatched, this node's
        // own live count is zero — it carries nothing but this test's own two runs, both now held
        // — so the ceiling this test sets admits exactly one slot.
        int liveBeforeThisTest = await CountLiveRunsAsync(store, node.NodeId, cts.Token);

        ScriptedResumeExecutor resumeExecutor = new(ResultLine);
        DaemonOptions options = new() { MaxConcurrentTaskRuns = liveBeforeThisTest + 1 };
        RunSupervisor supervisor = NewSupervisor(store, node, executor: resumeExecutor, options: options);
        LaunchHoldMonitor monitor = new(
            launchHold, supervisor, node, store, Options.Create(options), NullLogger<LaunchHoldMonitor>.Instance);

        // The hold itself is inactive throughout this test (never raised): SweepOnceAsync's own
        // inactive branch is what resumes every leftover LaunchHeld run.
        await monitor.SweepOnceAsync(cts.Token);

        resumeExecutor.Spawns.Should().ContainSingle(
            "the ceiling admits one run this tick; the sweep must not resume both in the same burst");

        RunDetails runA = (await store.QuerySession().LoadAsync<RunDetails>(runIdA, cts.Token))!;
        RunDetails runB = (await store.QuerySession().LoadAsync<RunDetails>(runIdB, cts.Token))!;
        new[] { runA.State, runB.State }.Should().Contain(RunState.Running).And.Contain(
            RunState.LaunchHeld, "exactly one resumes now; the other stays held for a later tick once a slot frees");
    }

    /// <summary>
    /// The active-hold probe branch's own side of the ceiling check above (independent pre-PR
    /// review, cycle 1, adversarial lens, low): the hold blocks the dispatcher's claim gate while
    /// it stands, but a run that was already live before this hold was ever raised still occupies
    /// a slot, so probing the oldest held run on top of it must wait for that slot to free rather
    /// than putting more live session trees on this node than it is configured to carry.
    /// </summary>
    [Fact]
    public async Task A_hold_probe_stops_at_the_nodes_own_concurrency_ceiling()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;

        // Evidence (task d697f76a, run 01a0a9c2-73b9-76ec-99a0-4f30ab1daa76, 2026-09-16 06:55 EDT):
        // this test failed once under three concurrent test gates on this machine, with
        // resumeExecutor.Spawns holding an unexpected AgentSpawnRequest even though nothing this
        // test itself did should have opened a slot. Root cause, confirmed by reading the
        // production and test code rather than assumed: this whole class shares one
        // machine-name-keyed node across every test in it (NodeBootstrapSeed.NewNodeAsync's own
        // doc), and several sibling tests deliberately leave a fire-and-forget
        // RunSupervisor.StartMonitoring loop running past their own return, joined by nothing and
        // cancelled only cooperatively (a simulated daemon crash/restart, not a real process
        // death). Under enough machine contention, one of those orphaned loops can still land a
        // state-changing write against the shared node between this test's own live-run snapshot
        // below and LaunchHoldMonitor.SweepOnceAsync's own independent re-count moments later,
        // dropping the live count out from under the ceiling this test configured and opening the
        // very slot the assertion below says must stay closed. A node minted just for this test
        // (NodeBootstrapSeed.NewIsolatedNodeAsync) carries no run any other test could ever have
        // touched, so nothing but this test's own two seeded runs can move the count between the
        // snapshot and the sweep. A_sweep_resuming_every_held_run_stops_at_the_nodes_own_concurrency_ceiling
        // is the one sibling with the same shape (a live count sizing a ceiling this class's shared
        // node could move) and gets the same treatment.
        NodeContext node = await NodeBootstrapSeed.NewIsolatedNodeAsync(store, cts.Token);
        (NodeContext _, Guid _, Guid heldRunId) = await SeedClaimedTaskWithProjectAsync(store, node, cts.Token);
        (NodeContext _, Guid _, Guid liveRunId) = await SeedClaimedTaskWithProjectAsync(store, node, cts.Token);
        LaunchHoldEngine launchHold = new(store, NullLogger<LaunchHoldEngine>.Instance);

        await using (IDocumentSession session = store.LightweightSession())
        {
            // heldRunId is the hold's own single held run; liveRunId stays Dispatched — a run
            // already occupying a slot before this hold was ever raised, exactly the shape that
            // must not be joined by a probe on top of it.
            session.Events.Append(heldRunId, new AgentSessionCompleted(heldRunId, Now));
            session.Events.Append(heldRunId, new RunLaunchHeld(heldRunId, "Failed to authenticate", Now));
            session.Events.Append(node.NodeId, new NodeLaunchHoldRaised(node.NodeId, "Failed to authenticate", Now));
            session.Events.Append(node.NodeId, new NodeLaunchHoldRunHeld(node.NodeId, heldRunId, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        int liveBeforeThisTest = await CountLiveRunsAsync(store, node.NodeId, cts.Token);

        ScriptedResumeExecutor resumeExecutor = new(ResultLine);
        DaemonOptions options = new() { MaxConcurrentTaskRuns = liveBeforeThisTest };
        RunSupervisor supervisor = NewSupervisor(store, node, executor: resumeExecutor, options: options);
        LaunchHoldMonitor monitor = new(
            launchHold, supervisor, node, store, Options.Create(options), NullLogger<LaunchHoldMonitor>.Instance);

        // Now (2026-08-16) is real wall-clock weeks in the past, so the probe's own doubling
        // backoff has long since elapsed without any test-visible sleep.
        await monitor.SweepOnceAsync(cts.Token);

        resumeExecutor.Spawns.Should().BeEmpty(
            "the ceiling is already met by the run that was live before the hold was raised, so the probe must wait for a slot");

        NodeDetails? hold = await launchHold.CurrentHoldAsync(node.NodeId, cts.Token);
        hold!.LaunchHoldProbeCount.Should().Be(0, "a probe blocked by the ceiling is not recorded as spent");

        RunDetails heldRun = (await store.QuerySession().LoadAsync<RunDetails>(heldRunId, cts.Token))!;
        heldRun.State.Should().Be(RunState.LaunchHeld, "the probe never ran, so the held run stays held for a later tick");

        // liveRunId's own state is untouched by this sweep; it only exists to occupy the slot the
        // ceiling check reads.
        RunDetails liveRun = (await store.QuerySession().LoadAsync<RunDetails>(liveRunId, cts.Token))!;
        liveRun.State.Should().Be(RunState.Dispatched);
    }

    /// <summary>
    /// Two cycle-3 fixes on one completion (independent pre-PR review, cycle 3): a zero-token
    /// error that misses the narrow zero-work shape (here, a slow credential refresh) is not
    /// evidence the node can launch, so it must leave a standing hold alone, and since a
    /// different run's launch failure already holds this node, it must join that hold rather
    /// than spend its one in-place retry on a resume that would fail the same way.
    /// </summary>
    [Fact]
    public async Task A_zero_token_error_outside_the_launch_failure_shape_joins_a_standing_hold_instead_of_clearing_it_or_retrying()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskWithProjectAsync(store, cts.Token);

        // Raised before this run's own session starts, so a regression back to "anything but the
        // zero-work shape is evidence" would find this session fresh enough to clear it.
        LaunchHoldEngine launchHold = new(store, NullLogger<LaunchHoldEngine>.Instance);
        await launchHold.RaiseOrJoinAsync(node.NodeId, DomainId.New(), "Failed to authenticate", cts.Token);

        const string slowZeroTokenError =
            """{"type":"result","subtype":"error_during_execution","is_error":true,"num_turns":1,"duration_ms":5000,"usage":{"input_tokens":0,"cache_read_input_tokens":0,"cache_creation_input_tokens":0,"output_tokens":0},"result":"Failed to authenticate: token refresh timed out"}""";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(AssistantLine).Emit(slowZeroTokenError));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        ScriptedResumeExecutor resumeExecutor = new(ResultLine);
        RunSupervisor supervisor = NewSupervisor(
            store, node, executor: resumeExecutor,
            options: new DaemonOptions { SessionErrorRetryBackoff = TimeSpan.FromMilliseconds(1) });
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        await WaitForStateAsync(store, runId, "LaunchHeld", cts.Token);
        resumeExecutor.Spawns.Should().BeEmpty("the standing hold, not this run's own retry, decides when it relaunches");

        await using IQuerySession query = store.QuerySession();
        List<object> events = [.. (await query.Events.FetchStreamAsync(runId, token: cts.Token)).Select(e => e.Data)];
        events.OfType<RunSessionErrorRetried>().Should().BeEmpty("the one in-place retry is kept for a genuine error later");

        NodeDetails? hold = await launchHold.CurrentHoldAsync(node.NodeId, cts.Token);
        hold!.LaunchHoldActive.Should().BeTrue("a zero-token completion is not evidence this node can launch a working session");
        hold.LaunchHoldRunIds.Should().Contain(runId, "the run joined the hold it is now waiting on");
    }

    /// <summary>
    /// The double-dispatch guard (independent pre-PR review, cycle 3, adversarial lens): a run
    /// still reads LaunchHeld until the pipeline already resuming it moves it off, so
    /// <see cref="LaunchHoldMonitor"/>'s next tick can hand the same run back in. A run this
    /// supervisor is already driving must not get a second, untracked pipeline over the same
    /// worktree.
    /// </summary>
    [Fact]
    public async Task A_launch_held_run_already_being_driven_is_not_resumed_a_second_time()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskWithProjectAsync(store, cts.Token);

        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(AssistantLine).Pause(30));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        ScriptedResumeExecutor resumeExecutor = new(ResultLine);
        RunSupervisor supervisor = NewSupervisor(store, node, executor: resumeExecutor);
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        // The stale read the next sweep tick would hand back in: the run stream still says
        // LaunchHeld while a pipeline for it is already registered and running.
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new RunLaunchHeld(runId, "Failed to authenticate", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        RunDetails stale = (await store.QuerySession().LoadAsync<RunDetails>(runId, cts.Token))!;
        stale.State.Should().Be(RunState.LaunchHeld);

        (await supervisor.ResumeLaunchHeldRunAsync(stale, cts.Token)).Should().BeFalse(
            "a pipeline is already driving this run; a second resume would put two sessions in one worktree");
        resumeExecutor.Spawns.Should().BeEmpty("nothing is spawned for a run this supervisor is already driving");

        await cts.CancelAsync();
    }

    /// <summary>
    /// The pr-review conformance lens's own resume routing (independent pre-PR review, cycle 3,
    /// conformance lens): a pr-review run never touches <c>ReviewPhase</c>, so a hold that caught
    /// its conformance lens must still route back into the review loop, which redispatches that
    /// lens fresh, rather than "--resume" the primary adversarial session that already finished.
    /// </summary>
    [Fact]
    public async Task A_launch_held_pr_review_conformance_lens_resumes_through_the_review_loop()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        NodeContext node = await NodeBootstrapSeed.NewNodeAsync(store, cts.Token);

        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();
        await using (IDocumentSession session = store.LightweightSession())
        {
            // No project registered: the resumed review loop finds none and returns at once, so
            // this test observes only the routing decision itself, never a real conformance spawn.
            (TaskAggregate task, object[] lifecycle) = TaskSeed.Start(
                TaskDecider.Add(
                    taskId, DomainId.New(), "Review pull request acme/web#42", ["every finding names a file and line"],
                    TaskType.PrReview, null, null,
                    new ExternalReference(WorkItemProvider.GitHubPullRequest, "acme/web#42"), Now, node.OwnerId),
                node.OwnerId, Now);
            TaskClaimed claimed = TaskDecider.Claim(task, node.NodeId, node.OwnerId, runId, Now);
            session.Events.StartStream<TaskAggregate>(taskId, [.. lifecycle, claimed]);
            session.Store(new TaskLease { Id = taskId, NodeId = node.NodeId, LeaseGeneration = 1, HeartbeatAt = Now });
            session.Events.StartStream<RunAggregate>(runId, new RunDispatched(
                runId, taskId, node.NodeId, node.OwnerId, 1, DomainId.New(),
                "/tmp/wt-pr-review-held", "pr/42", ExecutorMode.Subscription, Now));
            session.Events.Append(runId, new AgentSessionCompleted(runId, Now));
            session.Events.Append(runId, new PrReviewConformanceDispatched(runId, DomainId.New(), 5501, Now, Now, AgentModel.Unknown));
            session.Events.Append(runId, new RunLaunchHeld(runId, "Failed to authenticate", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        RunDetails held = (await store.QuerySession().LoadAsync<RunDetails>(runId, cts.Token))!;
        ScriptedResumeExecutor resumeExecutor = new(ResultLine);
        RunSupervisor supervisor = NewSupervisor(store, node, executor: resumeExecutor);

        (await supervisor.ResumeLaunchHeldRunAsync(held, cts.Token)).Should().BeTrue(
            "the held leg was the conformance lens, which the review loop redispatches");
        resumeExecutor.Spawns.Should().BeEmpty(
            "the primary adversarial session already finished; resuming it would review the pull request a second time instead of running the conformance lens");
    }

    /// <summary>
    /// This class's tests all share one reused node (<see cref="DisposeAsync"/>'s own doc), and
    /// several leave a run LaunchHeld on purpose. A test asserting what the sweep does when
    /// nothing is left held retires those first, rather than depending on which siblings xUnit
    /// happened to run before it (and probing them with a real resume).
    /// </summary>
    private static async Task RetireLeftoverLaunchHeldRunsAsync(
        DocumentStore store, LaunchHoldEngine launchHold, NodeContext node, CancellationToken cancellationToken)
    {
        IReadOnlyList<RunDetails> leftovers = await launchHold.HeldRunsAsync(node.NodeId, cancellationToken);
        if (leftovers.Count == 0)
        {
            return;
        }

        await using IDocumentSession session = store.LightweightSession();
        foreach (RunDetails leftover in leftovers)
        {
            session.Events.Append(leftover.Id, new RunSuperseded(leftover.Id, 2, DateTimeOffset.UtcNow));
        }

        await session.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Mirrors <see cref="LaunchHoldMonitor"/>'s own <c>AtOrOverCeilingAsync</c> counting rule —
    /// the same four live states <c>NodeLoad</c>'s counting rule uses — so a test measuring this
    /// node's own concurrency ceiling reads the identical shape the production code decides on.
    /// </summary>
    private static async Task<int> CountLiveRunsAsync(DocumentStore store, Guid nodeId, CancellationToken cancellationToken)
    {
        await using IQuerySession session = store.QuerySession();
        return await session.Query<RunDetails>()
            .Where(run => run.NodeId == nodeId)
            .Where(run => run.MatchesSql(
                "d.data ->> 'state' in (?, ?, ?, ?)",
                RunState.Dispatched.Value, RunState.Running.Value,
                RunState.Verifying.Value, RunState.UnderReview.Value))
            .CountAsync(cancellationToken);
    }

    /// <summary>
    /// The primary-session half of error-result retry (task: a session that reports an error
    /// result is retried once in place, measured 2026-09-05: bursty across only 18 distinct
    /// hours, the shape of a provider-side burst rather than a code defect): a generic error —
    /// distinct from the recognizable usage-limit shape the budget-park test above answers —
    /// is retried once, in the same worktree, rather than failing the run outright.
    /// </summary>
    [Fact]
    public async Task A_primary_sessions_error_result_is_retried_once_and_then_succeeds()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskWithProjectAsync(store, cts.Token);

        const string errorResultLine =
            """{"type":"result","subtype":"error_during_execution","is_error":true,"result":"Internal server error"}""";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(AssistantLine).Emit(errorResultLine));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        ScriptedResumeExecutor resumeExecutor = new(ResultLine);
        RunSupervisor supervisor = NewSupervisor(
            store, node, executor: resumeExecutor,
            options: new DaemonOptions { SessionErrorRetryBackoff = TimeSpan.FromMilliseconds(1) });
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        // Not WaitForStateAsync(..., "Verifying", ...): AgentSessionCompleted moves the run to
        // Verifying at the FIRST (errored) session's own completion, before the retry even
        // spawns — polling for that state alone races the retry and can pass without ever
        // observing it complete (adversarial pre-PR review, cycle 1). Waiting for the second
        // AgentSessionCompleted — the resumed session's own — is what actually proves the
        // retry ran to a clean result, regardless of whatever state the run moves to next.
        await WaitForEventCountAsync<AgentSessionCompleted>(store, runId, 2, cts.Token);
        resumeExecutor.Spawns.Should().ContainSingle("exactly one retry spawn for the primary session");

        await using IQuerySession query = store.QuerySession();
        List<object> events = [.. (await query.Events.FetchStreamAsync(runId, token: cts.Token)).Select(e => e.Data)];
        RunSessionErrorRetried retry = events.OfType<RunSessionErrorRetried>().Single();
        retry.Leg.Should().Be(RunSessionLeg.Build);
        events.OfType<AgentSessionCompleted>().Should().HaveCount(
            2, "the original errored session and its resumed retry both completed");
        RunDetails details = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        details.FailureReason.Should().BeNull("the transient error was retried, not failed");
        TaskListItem task = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task.State.Value.Should().Be("Claimed", "the retried session is still doing the work");
    }

    /// <summary>
    /// The residue this task exists to narrow the failures down to: a second consecutive error
    /// on the primary session's own retry spends the one retry and fails the run exactly as
    /// before, with the identical reason text a genuinely broken session always got.
    /// </summary>
    [Fact]
    public async Task A_second_consecutive_error_on_the_primary_session_fails_the_run()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskWithProjectAsync(store, cts.Token);

        const string errorResultLine =
            """{"type":"result","subtype":"error_during_execution","is_error":true,"result":"Internal server error"}""";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(AssistantLine).Emit(errorResultLine));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        ScriptedResumeExecutor resumeExecutor = new(errorResultLine);
        RunSupervisor supervisor = NewSupervisor(
            store, node, executor: resumeExecutor,
            options: new DaemonOptions { SessionErrorRetryBackoff = TimeSpan.FromMilliseconds(1) });
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "Failed", cts.Token);
        details.FailureReason.Should().Be(
            "Agent reported an error result.", "the second consecutive error fails the run with today's reason text unchanged");
        resumeExecutor.Spawns.Should().ContainSingle("only the one retry is spent before the run fails");

        await using IQuerySession query = store.QuerySession();
        List<object> events = [.. (await query.Events.FetchStreamAsync(runId, token: cts.Token)).Select(e => e.Data)];
        events.OfType<RunSessionErrorRetried>().Should().ContainSingle(
            "only the first error earns a retry; the run fails outright on the second");
        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Value.Should().Be("Failed");
    }

    /// <summary>
    /// Criterion 2 ("every in-place error retry waits on the hold instead of its own
    /// SessionErrorRetryBackoff timer"): a DIFFERENT run's own launch failure can raise the
    /// node-wide hold while this leg's own backoff is still counting down. RetryBuildSessionAsync
    /// must check for that once the backoff wakes up, rather than relaunching into a node that has
    /// meanwhile gone bad and spending the one retry on a resume that cannot work yet (independent
    /// pre-PR review, cycle 1, conformance lens).
    /// <para>
    /// Root cause of the 2026-09-16 flake (task 27cdde8e run 01a0aa6d, three concurrent test
    /// gates on the Mac): the previous version raced a real 300ms backoff against polling for
    /// <see cref="RunSessionErrorRetried"/> every 250ms and then writing the hold — a window thin
    /// enough that ordinary host contention could let the backoff wake and find no hold yet,
    /// resuming the scripted session for real. That resumed "success" then reached
    /// <see cref="ReviewEngine"/>'s own conformance lens through the real <c>ClaudeExecutor</c>
    /// this class's factory wires it with, against the <c>HALL9K_CLAUDE_PATH</c> pin this class
    /// deliberately points at a binary that does not exist — hence "the conformance review
    /// session (cycle 1) died without a result", a failure that names a lens this test never
    /// intends to reach. <see cref="RunSupervisor.RetryBackoffDelay"/> replaces that race with
    /// explicit sequencing: the backoff wait itself blocks on a gate this test controls, so the
    /// hold is always written before the wait is ever allowed to resolve, regardless of host load.
    /// </para>
    /// </summary>
    [Fact]
    public async Task A_hold_raised_during_the_primary_sessions_retry_backoff_holds_it_instead_of_resuming()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskWithProjectAsync(store, cts.Token);

        const string errorResultLine =
            """{"type":"result","subtype":"error_during_execution","is_error":true,"result":"Internal server error"}""";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(AssistantLine).Emit(errorResultLine));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        ScriptedResumeExecutor resumeExecutor = new(ResultLine);
        RunSupervisor supervisor = NewSupervisor(store, node, executor: resumeExecutor);

        // RetryBuildSessionAsync only reaches its backoff wait once RunSessionErrorRetried is
        // already durably saved (its own doc comment), so awaiting backoffEntered is exactly as
        // reliable a synchronization point as polling for that event — without a wall-clock
        // window between observing it and raising the hold below.
        TaskCompletionSource backoffEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseBackoff = new(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisor.RetryBackoffDelay = (_, _) =>
        {
            backoffEntered.TrySetResult();
            return releaseBackoff.Task;
        };
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        await backoffEntered.Task.WaitAsync(cts.Token);
        LaunchHoldEngine launchHold = new(store, NullLogger<LaunchHoldEngine>.Instance);
        await launchHold.RaiseOrJoinAsync(node.NodeId, DomainId.New(), "Failed to authenticate", cts.Token);
        releaseBackoff.TrySetResult();

        RunDetails details = await WaitForStateAsync(store, runId, "LaunchHeld", cts.Token);
        resumeExecutor.Spawns.Should().BeEmpty(
            "the backoff found the hold standing once it woke up, so this leg joined it instead of spending its retry on a resume that could not work yet");
        details.ParkedReason.Should().Contain("waiting on the node");

        await using IQuerySession query = store.QuerySession();
        List<object> events = [.. (await query.Events.FetchStreamAsync(runId, token: cts.Token)).Select(e => e.Data)];
        events.OfType<RunSessionErrorRetried>().Should().ContainSingle();
        events.OfType<RunLaunchHeld>().Should().ContainSingle();
    }

    /// <summary>
    /// The same hold check applies at startup adoption (task: a session that exits at once with
    /// no work done is treated as the node failing to launch sessions, criterion 2): a build
    /// session's error-result retry that a crash left durably recorded but never resumed must not
    /// be spawned into a node-wide hold a different run's own launch failure raised while the
    /// daemon was down.
    /// </summary>
    [Fact]
    public async Task Startup_adoption_holds_a_pending_build_session_retry_when_the_launch_hold_already_stands()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskWithProjectAsync(store, cts.Token);

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new AgentSessionCompleted(runId, Now));
            session.Events.Append(runId, new RunSessionErrorRetried(
                runId, RunSessionLeg.Build, Cycle: null, Lens: null, "Internal server error", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        LaunchHoldEngine launchHold = new(store, NullLogger<LaunchHoldEngine>.Instance);
        await launchHold.RaiseOrJoinAsync(node.NodeId, DomainId.New(), "Failed to authenticate", cts.Token);

        ScriptedResumeExecutor resumeExecutor = new(ResultLine);
        RunSupervisor restarted = NewSupervisor(store, node, executor: resumeExecutor);
        OrphanAdoption adoption = await restarted.AdoptOrphansAsync(cts.Token);

        resumeExecutor.Spawns.Should().BeEmpty(
            "the node-wide hold was already standing at adoption time; resuming would spend the retry on a resume that cannot work yet");
        adoption.RunsAdopted.Should().BeGreaterThanOrEqualTo(1, "held is still adopted, not left to expire");

        RunDetails details = (await store.QuerySession().LoadAsync<RunDetails>(runId, cts.Token))!;
        details.State.Should().Be(RunState.LaunchHeld);
    }

    /// <summary>
    /// Criterion 5 ("the ordinary failure path stays unchanged"): the build leg's own second
    /// consecutive error must still fail the run outright even while an unrelated hold stands —
    /// this leg's one retry is already spent, so joining would give it a resume it was never going
    /// to get and misattribute its own genuine error to the node (independent pre-PR review, cycle
    /// 1, conformance lens).
    /// </summary>
    [Fact]
    public async Task A_second_consecutive_primary_session_error_fails_even_while_a_hold_stands()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskWithProjectAsync(store, cts.Token);

        // This leg's one retry is already spent, exactly as it would be after a first error's own
        // retry ran — seeded directly rather than waiting out a real retry cycle.
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new RunSessionErrorRetried(
                runId, RunSessionLeg.Build, Cycle: null, Lens: null, "Internal server error", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        LaunchHoldEngine launchHold = new(store, NullLogger<LaunchHoldEngine>.Instance);
        await launchHold.RaiseOrJoinAsync(node.NodeId, DomainId.New(), "Failed to authenticate", cts.Token);

        const string errorResultLine =
            """{"type":"result","subtype":"error_during_execution","is_error":true,"result":"Internal server error"}""";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(AssistantLine).Emit(errorResultLine));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "Failed", cts.Token);
        details.FailureReason.Should().Be(
            "Agent reported an error result.",
            "this leg's retry is already spent, so a standing hold must not turn a genuine second error into a launch hold");

        NodeDetails? hold = await launchHold.CurrentHoldAsync(node.NodeId, cts.Token);
        hold!.LaunchHoldRunIds.Should().NotContain(runId, "a leg with no retry left to protect never joins the hold");
    }

    /// <summary>
    /// AgentSessionCompleted moves the run to Verifying, and the retry decision
    /// (RunSessionErrorRetried) is durably saved, before the resumed spawn itself ever happens
    /// (RunSupervisor.RetryBuildSessionAsync's own doc comment) — so a daemon that dies in that
    /// gap and restarts must not read Verifying as "the work is done" and hand an unresumed
    /// build to the review loop. AdoptOrphansAsync has to finish the retry itself instead
    /// (independent pre-PR review, cycle 1, conformance finding).
    /// </summary>
    [Fact]
    public async Task Daemon_restart_mid_backoff_finishes_the_pending_build_session_retry_instead_of_treating_it_as_done()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskWithProjectAsync(store, cts.Token);

        // The exact durable commit CompleteRunAsync makes before the backoff wait even starts —
        // simulating a crash landing right after it, before RetryBuildSessionAsync's own resumed
        // spawn ever ran.
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new AgentSessionCompleted(runId, Now));
            session.Events.Append(runId, new RunSessionErrorRetried(
                runId, RunSessionLeg.Build, Cycle: null, Lens: null, "Internal server error", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        ScriptedResumeExecutor resumeExecutor = new(ResultLine);
        RunSupervisor restarted = NewSupervisor(store, node, executor: resumeExecutor);
        OrphanAdoption adoption = await restarted.AdoptOrphansAsync(cts.Token);

        resumeExecutor.Spawns.Should().ContainSingle(
            "the crash-stranded retry must be finished on restart, not silently dropped as already done");
        adoption.RunsAdopted.Should().BeGreaterThanOrEqualTo(1);

        await using IQuerySession query = store.QuerySession();
        List<object> events = [.. (await query.Events.FetchStreamAsync(runId, token: cts.Token)).Select(e => e.Data)];
        events.OfType<RunResumed>().Should().ContainSingle("the pending retry's own resumed spawn landed on restart");
        RunDetails details = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        details.PendingBuildSessionErrorRetry.Should().BeFalse("the resumed session actually spawned");
    }

    /// <summary>
    /// If the claim moved on during the backoff (an abandon, a lease-expiry requeue-and-reclaim,
    /// or any other release) there is nothing left here to resume — the same guard
    /// TokenBudgetRetryEngine.RetryOneAsync already applies before its own resume spawn. The run
    /// must be retired with RunSuperseded rather than left live at Verifying with no monitor
    /// (which would pin a NodeLoad slot forever) or failed with a reason implying the agent
    /// erred twice when it never got the chance to run again at all.
    /// </summary>
    [Fact]
    public async Task A_claim_that_moved_on_during_the_backoff_retires_the_run_instead_of_resuming_or_failing_it()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskWithProjectAsync(store, cts.Token);

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new AgentSessionCompleted(runId, Now));
            session.Events.Append(runId, new RunSessionErrorRetried(
                runId, RunSessionLeg.Build, Cycle: null, Lens: null, "Internal server error", Now));
            await session.SaveChangesAsync(cts.Token);

            // The claim moved on before the retry's own resumed spawn ran: a second generation
            // reclaimed the task under a different run.
            TaskAggregate task = (await session.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
            var requeued = TaskDecider.Requeue(task, RequeueReason.LeaseExpired, Now);
            task.Apply(requeued);
            var reclaimed = TaskDecider.Claim(task, node.NodeId, node.OwnerId, DomainId.New(), Now);
            session.Events.Append(taskId, requeued, reclaimed);
            session.Store(new TaskLease { Id = taskId, NodeId = node.NodeId, LeaseGeneration = 2, HeartbeatAt = Now });
            await session.SaveChangesAsync(cts.Token);
        }

        ScriptedResumeExecutor resumeExecutor = new(ResultLine);
        RunSupervisor restarted = NewSupervisor(store, node, executor: resumeExecutor);
        await restarted.AdoptOrphansAsync(cts.Token);

        resumeExecutor.Spawns.Should().BeEmpty("the claim moved on; there is nothing left here to resume");

        await using IQuerySession query = store.QuerySession();
        RunDetails details = (await query.LoadAsync<RunDetails>(runId, cts.Token))!;
        details.State.Value.Should().Be("Superseded", "retired explicitly rather than left live or reported as a second agent error");
        details.FailureReason.Should().BeNull("a superseded run was never actually failed");
        TaskListItem task2 = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task2.State.Value.Should().Be("Claimed", "the live generation's own claim is untouched");
        task2.LeaseGeneration.Should().Be(2);
    }

    /// <summary>
    /// A follow-up that met a review thread it could not honestly judge parks for the human
    /// instead of pushing (Decisions Log #62): the never-loop rule the pre-PR fix session runs
    /// on, applied to a reviewer's thread. Both positions land beside the run, and the pipeline
    /// stops where it stands.
    /// </summary>
    [Fact]
    public async Task A_follow_up_that_disputes_a_review_thread_parks_instead_of_pushing()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token, asFollowUp: true);

        const string disputed =
            "Answered three threads. The fourth asks for a different projection shape.\n"
            + "RESOLUTION: disputed";
        // The script writes the line verbatim: the JSON carries an escaped newline, and any
        // spelling that expanded it would split the result line in half and leave nothing
        // parseable (sh's own `echo` does exactly that, which is why FakeAgentScript uses
        // `printf` there).
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(disputed)));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "ReviewParked", cts.Token);
        details.ParkedReason.Should().Contain("disputed a review thread");
        details.ParkedReason.Should().Contain("h9k review resolve", "a park names the human's way back in");
        details.FailureReason.Should().BeNull("a park is a waiting state, not a failure");

        File.ReadAllText(RunPaths.ReviewThreadDisputeFile(RunPaths.GlobalDirectory(runId))).Should().Contain(
            "different projection shape", "the human reads the agent's position, not just the marker");
    }

    /// <summary>
    /// Every review thread on a pull request gets a triage disposition before any fix work (task:
    /// every review thread on a pull request gets a triage disposition before any fix work). A
    /// triage that also disputed one genuinely undecidable thread still records every other
    /// thread's disposition on the run stream — the triage and the park are independent facts,
    /// and <c>RecordThreadTriageAsync</c> runs ahead of <c>ParkedOnThreadDisputeAsync</c> for
    /// exactly that reason.
    /// </summary>
    [Fact]
    public async Task A_follow_ups_thread_triage_lands_on_the_stream_even_when_it_also_parks()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token, asFollowUp: true);

        const string summary =
            "THREAD DISPOSITION: thread=PRRC_1; disposition=decline; kind=bot; author=copilot\n"
            + "Reproduced in a scratch repo: git push does update the remote-tracking ref.\n"
            + "THREAD DISPOSITION: thread=PRRC_2; disposition=fix; kind=human; author=brianhallmanac\n"
            + "Renamed the limiter per the reviewer's suggestion.\n\n"
            + "A third thread asks for a different projection shape entirely.\n"
            + "RESOLUTION: disputed";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(summary)));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "ReviewParked", cts.Token);
        details.ReviewThreadOutcomes.Should().HaveCount(2);
        details.ReviewThreadOutcomes[0].ThreadId.Should().Be("PRRC_1");
        details.ReviewThreadOutcomes[0].Disposition.Should().Be(ReviewThreadDisposition.Decline);
        details.ReviewThreadOutcomes[0].IsHuman.Should().BeFalse("copilot's own kind tag says bot");
        details.ReviewThreadOutcomes[1].ThreadId.Should().Be("PRRC_2");
        details.ReviewThreadOutcomes[1].Disposition.Should().Be(ReviewThreadDisposition.Fix);
        details.ReviewThreadOutcomes[1].IsHuman.Should().BeTrue();
    }

    /// <summary>
    /// The rebase counterpart of the review-thread dispute above (backlog 44,
    /// AgentPromptBuilder.AppendRebaseDisputeRules): a rebase follow-up that hits a conflict it
    /// cannot honestly resolve parks the same way, but with its own artifact and reason text —
    /// pointing the human at <c>--needs-fixes</c> rather than the generic message, since a
    /// rebase dispute has no diff to sign off as merge-ready.
    /// </summary>
    [Fact]
    public async Task A_follow_up_that_disputes_a_rebase_conflict_parks_with_its_own_artifact_and_reason()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(
            store, cts.Token, asFollowUp: true, followUpKind: FollowUpKind.Rebase);

        const string disputed =
            "Rebased cleanly except one file: both branches rewrote the same retry policy.\n"
            + "RESOLUTION: disputed";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(disputed)));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        RunSupervisor supervisor = NewSupervisor(store, node);
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "ReviewParked", cts.Token);
        details.ParkedReason.Should().Contain("rebase conflict");
        details.ParkedReason.Should().Contain(
            "--needs-fixes", "merge-ready has no meaning here — nothing has been rebased yet");
        details.FailureReason.Should().BeNull("a park is a waiting state, not a failure");

        File.ReadAllText(RunPaths.RebaseConflictDisputeFile(RunPaths.GlobalDirectory(runId))).Should().Contain(
            "retry policy", "the human reads the agent's position, not just the marker");
        File.Exists(RunPaths.ReviewThreadDisputeFile(RunPaths.GlobalDirectory(runId))).Should().BeFalse(
            "a rebase dispute writes its own artifact, not the review-thread one");
    }

    /// <summary>
    /// The generation fence on the thread-dispute park (adversarial review, cycle 3): a
    /// requeue-and-reclaim moved the task on to generation 2 while this follow-up — still
    /// generation 1, the exact double-booking shape backlog 39 exists to close — was mid-run.
    /// Its agent session ends with a disputed verdict, so <c>ParkedOnThreadDisputeAsync</c>'s
    /// fence check rejects it; the rejection must retire the run with RunSuperseded, the same
    /// as every other fence rejection in this diff, rather than leaving it live in Verifying
    /// with no monitor watching it and a NodeLoad slot pinned until the next restart's orphan
    /// adoption sweep.
    /// </summary>
    [Fact]
    public async Task A_stale_generations_thread_dispute_park_retires_the_run_instead_of_leaving_it_live()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token, asFollowUp: true);

        // A requeue-and-reclaim moved the task on to generation 2 under a different run while
        // this follow-up's agent session is still in flight — the same shape as backlog 39's
        // other stale-generation tests, applied to the thread-dispute park.
        await using (IDocumentSession session = store.LightweightSession())
        {
            TaskAggregate task = (await session.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
            var requeued = TaskDecider.Requeue(task, RequeueReason.LeaseExpired, Now);
            task.Apply(requeued);
            var reclaimed = TaskDecider.Claim(task, node.NodeId, node.OwnerId, DomainId.New(), Now);
            session.Events.Append(taskId, requeued, reclaimed);
            session.Store(new TaskLease { Id = taskId, NodeId = node.NodeId, LeaseGeneration = 2, HeartbeatAt = Now });
            await session.SaveChangesAsync(cts.Token);
        }

        const string disputed =
            "Answered three threads. The fourth asks for a different projection shape.\n"
            + "RESOLUTION: disputed";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(disputed)));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        ListLogger<RunSupervisor> logger = new();
        RunSupervisor supervisor = NewSupervisor(store, node, logger: logger);
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "Superseded", cts.Token);
        details.ParkedReason.Should().BeNull("the stale generation's dispute is never actually parked");

        await using IQuerySession query = store.QuerySession();
        TaskListItem task2 = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        task2.State.Value.Should().Be("Claimed", "the live generation's claim is untouched by the stale run's park");
        task2.LeaseGeneration.Should().Be(2);
        (await query.LoadAsync<TaskLease>(taskId, cts.Token)).Should().NotBeNull(
            "the stale run's retirement must not release the live generation's lease");

        logger.Lines.Should().Contain(line =>
            line.Contains(runId.ToString()) && line.Contains("retired as superseded"),
            "the fence rejection must name the run it retired instead of parked");
    }

    /// <summary>
    /// Abandoning a task halts its in-flight run entirely (task: abandoning a task halts its
    /// in-flight run entirely; origin incident 2026-08-27, task ab484e89): a human walks away
    /// from a review-feedback follow-up while its fix session is still running, and that
    /// session's own verdict comes back disputed. Neither <c>TaskAggregate.Apply(TaskAbandoned)</c>
    /// nor <c>TaskDetails.Apply</c> clears <c>CurrentRunId</c>, so identity alone would still say
    /// yes and hand the human a park whose only lever (abandon the task) they already pulled —
    /// <c>refuseAbandonedTask: true</c> on this call site's fence is what closes that gap
    /// (independent pre-PR review, cycle 1, both lenses).
    /// </summary>
    [Fact]
    public async Task An_abandoned_tasks_thread_dispute_park_retires_the_run_instead_of_parking_it()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token, asFollowUp: true);

        await using (IDocumentSession session = store.LightweightSession())
        {
            TaskAggregate task = (await session.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
            session.Events.Append(taskId, TaskDecider.Abandon(task, "walked away", Now, task.AddedByOwnerId));
            await session.SaveChangesAsync(cts.Token);
        }

        const string disputed =
            "Answered three threads. The fourth asks for a different projection shape.\n"
            + "RESOLUTION: disputed";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(disputed)));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        ListLogger<RunSupervisor> logger = new();
        RunSupervisor supervisor = NewSupervisor(store, node, logger: logger);
        supervisor.StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "Superseded", cts.Token);
        details.ParkedReason.Should().BeNull("an abandoned task's dispute is never actually parked");

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!.State.Value.Should().Be("Abandoned");

        logger.Lines.Should().Contain(line => line.Contains("task is Abandoned - rejected"));
        logger.Lines.Should().Contain(line =>
            line.Contains(runId.ToString()) && line.Contains("retired as superseded"),
            "the fence rejection must name the run it retired instead of parked");
    }

    /// <summary>The same marker from a first run is text, not an answer: only a follow-up was asked.</summary>
    [Fact]
    public async Task The_dispute_marker_is_read_only_from_follow_up_runs()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(
            DisputedResultLine("Quoting the rules: RESOLUTION: disputed is how a follow-up parks.")));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        NewSupervisor(store, node).StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        // Verifying is where a build run goes next; the gates then fail it on the missing
        // worktree, which is fine — what matters is that it was never parked.
        await WaitForStateAsync(store, runId, "Verifying", cts.Token);
        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.ParkedReason.Should().BeNull();
    }

    /// <summary>
    /// The marker is only an answer where the question was asked (Decisions Log #62). A CI-fix
    /// follow-up was never taught this vocabulary, so a summary of its own that happens to
    /// quote the line — the skill file is in the repo it is working in — is text, and parking
    /// on it would hand a human a "disputed review thread" whose position is about CI.
    /// </summary>
    [Fact]
    public async Task A_checks_follow_up_quoting_the_marker_is_not_read_as_a_dispute()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(
            store, cts.Token, asFollowUp: true, followUpKind: FollowUpKind.FailingChecks);

        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(
            "Fixed the flaky test. The skill file's park line reads RESOLUTION: disputed.")));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        NewSupervisor(store, node).StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        // Verifying is where the run goes instead; the gates then fail it on the missing
        // worktree, which is fine — what matters is that it was never parked.
        await WaitForStateAsync(store, runId, "Verifying", cts.Token);
        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.ParkedReason.Should().BeNull();
        File.Exists(RunPaths.ReviewThreadDisputeFile(RunPaths.GlobalDirectory(runId))).Should().BeFalse(
            "nothing was disputed, so no position was written");
    }

    /// <summary>
    /// The triage marker contract is taught only to <c>BuildFollowUp</c>'s own prompt (Decisions
    /// Log #159): a CI-fix follow-up's summary that happens to quote it — the skill file lives in
    /// the repo it is working in — must not be read as this run's own triage.
    /// </summary>
    [Fact]
    public async Task A_checks_follow_ups_own_summary_quoting_the_triage_marker_is_not_recorded_as_a_triage()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(
            store, cts.Token, asFollowUp: true, followUpKind: FollowUpKind.FailingChecks);

        const string summary =
            "Fixed the flaky test. The skill file's own triage line reads:\n"
            + "THREAD DISPOSITION: thread=PRRC_1; disposition=fix; kind=bot; author=copilot";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(summary)));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        NewSupervisor(store, node).StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        await WaitForStateAsync(store, runId, "Verifying", cts.Token);
        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.ReviewThreadOutcomes.Should().BeEmpty();
    }

    /// <summary>
    /// The same guard as above, for the fourth follow-up kind the deny-list this replaced once
    /// missed (cycle-1 pre-PR review, adversarial finding): a stacked replay's prompt never
    /// teaches the triage marker either, so a summary quoting it — the skill file that teaches it
    /// lives in the same repo a replay works in — must not be recorded as this run's own triage.
    /// </summary>
    [Fact]
    public async Task A_stack_replay_follow_ups_own_summary_quoting_the_triage_marker_is_not_recorded_as_a_triage()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(
            store, cts.Token, asFollowUp: true, followUpKind: FollowUpKind.StackReplay);

        const string summary =
            "Replayed the stacked commits onto the new parent head. The skill file's own triage line reads:\n"
            + "THREAD DISPOSITION: thread=PRRC_1; disposition=fix; kind=bot; author=copilot";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(summary)));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        NewSupervisor(store, node).StartMonitoring(runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        await WaitForStateAsync(store, runId, "Verifying", cts.Token);
        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<RunDetails>(runId, cts.Token))!.ReviewThreadOutcomes.Should().BeEmpty();
    }

    /// <summary>
    /// The reply park (task: a review-feedback follow-up never answers a human reviewer in the
    /// owner's name on its own). The lap declined a thread a person opened, drafted the answer,
    /// and stopped: nothing was posted, nothing was pushed, and what the owner reads on the board
    /// is the thread's link, the disposition, and the words themselves.
    /// </summary>
    [Fact]
    public async Task A_follow_up_that_declines_a_human_thread_parks_with_the_drafted_reply()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(
            store, cts.Token, asFollowUp: true, followUpKind: FollowUpKind.ReviewFeedback,
            humanReviewThreads:
            [
                new ReviewThreadReference(
                    "PRRT_human", "reviewer-c", "https://github.com/x/y/pull/1#discussion_r9"),
            ]);

        const string summary =
            "THREAD DISPOSITION: thread=PRRT_human; disposition=decline; kind=human; author=reviewer-c\n"
            + "The sentinel is load-bearing elsewhere; the canary is deliberately distinct.\n"
            + "SUMMARY:\n"
            + "DISAGREEMENT: thread=PRRT_human; disposition=decline; at=src/Limiter.cs:42\n"
            + "REVIEWER ASKED: why a canary value rather than reusing the sentinel\n"
            + "MY REASONING: the sentinel already means 'unset' in this projection\n"
            + "PROPOSED REPLY: The sentinel already means unset here, so a distinct canary is what "
            + "keeps the two apart.\n"
            + "RESOLUTION: disputed";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(summary)));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        NewSupervisor(store, node).StartMonitoring(
            runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "ReviewParked", cts.Token);
        details.ParkedOnReviewDisagreement.Should().BeTrue(
            "the park takes the same three posting choices the changes-requested one does");
        ReviewDisagreement draft = details.HumanThreadReplyDrafts.Should().ContainSingle().Subject;
        draft.ThreadId.Should().Be("PRRT_human");
        draft.Disposition.Should().Be(ReviewThreadDisposition.Decline);
        draft.ThreadUrl.Should().Be(
            "https://github.com/x/y/pull/1#discussion_r9",
            "the url comes from closeout's own observation, matched by id, not from the session's summary");
        draft.ProposedReply.Should().Contain("a distinct canary is what keeps the two apart");
        details.ChangesRequestedDisagreements.Should().BeEmpty(
            "these answer no changes-requested review, and filing them under one would say a review existed");

        details.ParkedReason.Should().Contain("https://github.com/x/y/pull/1#discussion_r9");
        details.ParkedReason.Should().Contain("decline");
        details.ParkedReason.Should().Contain("a distinct canary is what keeps the two apart");
        details.ParkedReason.Should().Contain("h9k review resolve");
        details.ParkedReason.Should().Contain("--post-nothing");
    }

    /// <summary>
    /// The park is keyed on what the PLATFORM observed, never on the session's own <c>kind=</c>
    /// tag: a block naming a thread closeout never read as human-authored takes the ordinary
    /// undecidable-dispute park (Decisions Log #62) with no posting choices attached, because
    /// there is nobody this install can say is waiting on those words.
    /// </summary>
    [Fact]
    public async Task A_disagreement_naming_an_unobserved_thread_takes_the_ordinary_dispute_park()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(
            store, cts.Token, asFollowUp: true, followUpKind: FollowUpKind.ReviewFeedback,
            humanReviewThreads: [new ReviewThreadReference("PRRT_real", "reviewer-c", "https://x/1")]);

        const string summary =
            "SUMMARY:\n"
            + "DISAGREEMENT: thread=PRRT_invented; disposition=decline\n"
            + "MY REASONING: the claim does not hold\n"
            + "PROPOSED REPLY: It already handles that case.\n"
            + "RESOLUTION: disputed";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(summary)));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        NewSupervisor(store, node).StartMonitoring(
            runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "ReviewParked", cts.Token);
        details.HumanThreadReplyDrafts.Should().BeEmpty();
        details.ParkedOnReviewDisagreement.Should().BeFalse(
            "a reply park asks the owner to send words to a person, and this install cannot say who");
        details.ParkedReason.Should().Contain("disputed a review thread");
    }

    /// <summary>
    /// The park does not depend on the session closing correctly (independent pre-PR review,
    /// cycle 1, conformance lens). This lap wrote an honest triage — it declined a thread a
    /// person opened — and then closed <c>RESOLUTION: resolved</c> with no dispute block at all.
    /// It used to park nothing and post nothing, and closeout's own already-answered exclusion
    /// then dropped the thread from every later dispatch decision, so the person was answered by
    /// nobody with nothing on the board saying a reply was owed. Now the daemon reads the debt off
    /// the triage and parks, with a draft that honestly carries no words.
    /// </summary>
    [Fact]
    public async Task A_declined_human_thread_parks_even_when_the_lap_closed_as_resolved()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(
            store, cts.Token, asFollowUp: true, followUpKind: FollowUpKind.ReviewFeedback,
            humanReviewThreads:
            [
                new ReviewThreadReference(
                    "PRRT_human", "reviewer-c", "https://github.com/x/y/pull/1#discussion_r9"),
            ]);

        const string summary =
            "THREAD DISPOSITION: thread=PRRT_human; disposition=decline; kind=human; author=reviewer-c\n"
            + "The sentinel is load-bearing elsewhere; the canary is deliberately distinct.\n"
            + "SUMMARY:\n"
            + "Everything else on the pull request was already fine.\n"
            + "RESOLUTION: resolved";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(summary)));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        NewSupervisor(store, node).StartMonitoring(
            runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "ReviewParked", cts.Token);
        details.ParkedOnReviewDisagreement.Should().BeTrue();
        ReviewDisagreement draft = details.HumanThreadReplyDrafts.Should().ContainSingle().Subject;
        draft.ThreadId.Should().Be("PRRT_human");
        draft.Disposition.Should().Be(ReviewThreadDisposition.Decline);
        draft.ThreadUrl.Should().Be("https://github.com/x/y/pull/1#discussion_r9");
        draft.ProposedReply.Should().BeEmpty("the lap drafted none, and none is invented for it");
        draft.Reasoning.Should().Contain("the canary is deliberately distinct");
        details.ParkedReason.Should().Contain("drafted no answer");
        details.ParkedReason.Should().Contain("--post-reply");
        details.ReviewThreadOutcomes.Should().ContainSingle(
            "the triage still lands on the stream whether or not the run goes on to park");
    }

    private const string BodyReviewUrl = "https://github.com/x/y/pull/1#pullrequestreview-345";

    /// <summary>
    /// What <c>h9k pr reply --review</c> leaves behind when it refuses a decline on a person's
    /// review body: GitHub's own report of the review, on the run's stream.
    /// </summary>
    private static async Task RecordBodyRefusalAsync(
        DocumentStore store, Guid runId, CancellationToken cancellationToken, string reviewUrl = BodyReviewUrl)
    {
        await using IDocumentSession session = store.LightweightSession();
        session.Events.Append(runId, new ReviewBodyReplyRefused(
            runId, reviewUrl, "reviewer-c", ReviewThreadDisposition.Decline, "refused", Now));
        await session.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// The review-body half of the reply park (task: a dispatched session never speaks to a person
    /// at the top level of a pull request on its own). The posting path refused a decline on a
    /// person's review body and the lap drafted the answer into a block naming that review: the run
    /// parks with the words, and the review url is the one GitHub reported.
    /// </summary>
    [Fact]
    public async Task A_refused_decline_on_a_persons_review_body_parks_with_the_drafted_reply()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(
            store, cts.Token, asFollowUp: true, followUpKind: FollowUpKind.ReviewFeedback);
        await RecordBodyRefusalAsync(store, runId, cts.Token);

        string summary =
            $"DISAGREEMENT: review={BodyReviewUrl}; disposition=decline\n"
            + "REVIEWER ASKED: why a canary value rather than reusing the sentinel\n"
            + "MY REASONING: the sentinel already means 'unset' in this projection\n"
            + "PROPOSED REPLY: The sentinel already means unset here, so a distinct canary keeps the two apart.\n"
            + "RESOLUTION: disputed";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(summary)));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        NewSupervisor(store, node).StartMonitoring(
            runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "ReviewParked", cts.Token);
        details.ParkedOnReviewDisagreement.Should().BeTrue("the park takes the three posting choices");
        ReviewDisagreement draft = details.HumanThreadReplyDrafts.Should().ContainSingle().Subject;
        draft.ThreadId.Should().BeNull("a review body has no thread");
        draft.ReviewUrl.Should().Be(BodyReviewUrl);
        draft.Disposition.Should().Be(ReviewThreadDisposition.Decline);
        draft.ProposedReply.Should().Contain("a distinct canary keeps the two apart");
        details.ParkedReason.Should().Contain("a review a person wrote");
        details.ParkedReason.Should().Contain(BodyReviewUrl);
        details.ParkedReason.Should().Contain("--post-reply-as-written");
    }

    /// <summary>
    /// The refusal record is the debt, so the park does not depend on the session writing a block
    /// or closing disputed: this lap was refused, wrote nothing, and closed resolved.
    /// </summary>
    [Fact]
    public async Task A_refused_review_body_decline_parks_with_a_blank_draft_when_the_lap_wrote_no_block()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(
            store, cts.Token, asFollowUp: true, followUpKind: FollowUpKind.ReviewFeedback);
        await RecordBodyRefusalAsync(store, runId, cts.Token);

        const string summary = "SUMMARY:\nEverything else on the pull request was already fine.\nRESOLUTION: resolved";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(summary)));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        NewSupervisor(store, node).StartMonitoring(
            runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "ReviewParked", cts.Token);
        details.ParkedOnReviewDisagreement.Should().BeTrue();
        ReviewDisagreement draft = details.HumanThreadReplyDrafts.Should().ContainSingle().Subject;
        draft.ReviewUrl.Should().Be(BodyReviewUrl);
        draft.ProposedReply.Should().BeEmpty("the lap drafted none, and none is invented for it");
        details.ParkedReason.Should().Contain("drafted no answer");
    }

    /// <summary>
    /// The same debt on a changes-requested lap, whose park is a different event: the refusal
    /// rides in as a blank draft beside whatever blocks the session wrote.
    /// </summary>
    [Fact]
    public async Task A_refused_review_body_decline_parks_a_changes_requested_lap_too()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(
            store, cts.Token, asFollowUp: true, followUpKind: FollowUpKind.ReviewRequestedChanges,
            changesRequestedReviews:
            [
                new ChangesRequestedReview("reviewer-c", BodyReviewUrl, Now, [new ChangesRequestedFinding("Rename it.")]),
            ]);
        await RecordBodyRefusalAsync(store, runId, cts.Token);

        const string summary = "SUMMARY:\nFixed the rename.\nRESOLUTION: resolved";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(summary)));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        NewSupervisor(store, node).StartMonitoring(
            runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "ReviewParked", cts.Token);
        details.ParkedOnReviewDisagreement.Should().BeTrue();
        ReviewDisagreement draft = details.ChangesRequestedDisagreements.Should().ContainSingle().Subject;
        draft.ReviewUrl.Should().Be(BodyReviewUrl);
        draft.ProposedReply.Should().BeEmpty();
    }

    /// <summary>
    /// A review body can make several points, and a lap that declines more than one drafts one
    /// block per point. The park carries every one of them, on both lap kinds, so
    /// <c>--post-reply-as-written</c> answers each point rather than only the first.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_review_body_decline_parks_every_block_that_names_the_review(bool changesRequestedLap)
    {
        FollowUpKind kind = changesRequestedLap ? FollowUpKind.ReviewRequestedChanges : FollowUpKind.ReviewFeedback;
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(
            store, cts.Token, asFollowUp: true, followUpKind: kind,
            changesRequestedReviews: changesRequestedLap
                ? [new ChangesRequestedReview("reviewer-c", BodyReviewUrl, Now, [new ChangesRequestedFinding("Rename it.")])]
                : null);
        await RecordBodyRefusalAsync(store, runId, cts.Token);

        string summary =
            $"DISAGREEMENT: review={BodyReviewUrl}; disposition=decline\n"
            + "REVIEWER ASKED: why a canary value\n"
            + "MY REASONING: the sentinel already means 'unset'\n"
            + "PROPOSED REPLY: First point answered.\n"
            + $"DISAGREEMENT: review={BodyReviewUrl}; disposition=decline\n"
            + "REVIEWER ASKED: why not a record\n"
            + "MY REASONING: the type is closed\n"
            + "PROPOSED REPLY: Second point answered.\n"
            + "RESOLUTION: disputed";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(summary)));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        NewSupervisor(store, node).StartMonitoring(
            runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "ReviewParked", cts.Token);
        IReadOnlyList<ReviewDisagreement> drafts = changesRequestedLap
            ? details.ChangesRequestedDisagreements
            : details.HumanThreadReplyDrafts;
        drafts.Select(draft => draft.ProposedReply).Should().Equal("First point answered.", "Second point answered.");
        drafts.Should().OnlyContain(draft => draft.ReviewUrl == BodyReviewUrl);
    }

    /// <summary>
    /// A block naming a review url the posting path never read is the session's word and nothing
    /// else, so it takes the plain dispute park with no reply choices attached.
    /// </summary>
    [Fact]
    public async Task A_disagreement_naming_a_review_url_with_no_refusal_record_takes_the_plain_park()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(
            store, cts.Token, asFollowUp: true, followUpKind: FollowUpKind.ReviewFeedback);

        string summary =
            $"DISAGREEMENT: review={BodyReviewUrl}; disposition=decline\n"
            + "MY REASONING: the claim does not hold\n"
            + "PROPOSED REPLY: It already handles that case.\n"
            + "RESOLUTION: disputed";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(summary)));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        NewSupervisor(store, node).StartMonitoring(
            runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "ReviewParked", cts.Token);
        details.HumanThreadReplyDrafts.Should().BeEmpty();
        details.ParkedOnReviewDisagreement.Should().BeFalse("no review GitHub reported stands behind this url");
        details.ParkedReason.Should().Contain("disputed a review thread");
    }

    /// <summary>
    /// A review body that makes several points can be answered in pieces: a fix posted for one
    /// point does not answer a decline of another, whichever came first. The refused decline still
    /// parks, with its drafted words, on both lap kinds (independent pre-PR review, cycle 1, both
    /// lenses).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_review_body_decline_still_parks_beside_a_fix_posted_for_another_point(
        bool changesRequestedLap)
    {
        FollowUpKind kind = changesRequestedLap ? FollowUpKind.ReviewRequestedChanges : FollowUpKind.ReviewFeedback;
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(
            store, cts.Token, asFollowUp: true, followUpKind: kind,
            changesRequestedReviews: changesRequestedLap
                ? [new ChangesRequestedReview("reviewer-c", BodyReviewUrl, Now, [new ChangesRequestedFinding("Rename it.")])]
                : null);
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new ReviewBodyReplyPosted(
                runId, BodyReviewUrl, ReviewThreadDisposition.Fix, true, Now.AddMinutes(-5)));
            await session.SaveChangesAsync(cts.Token);
        }

        await RecordBodyRefusalAsync(store, runId, cts.Token);

        string summary =
            $"DISAGREEMENT: review={BodyReviewUrl}; disposition=decline\n"
            + "REVIEWER ASKED: why a canary value\n"
            + "MY REASONING: the sentinel already means 'unset'\n"
            + "PROPOSED REPLY: The sentinel already means unset here.\n"
            + "RESOLUTION: resolved";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(summary)));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        NewSupervisor(store, node).StartMonitoring(
            runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "ReviewParked", cts.Token);
        IReadOnlyList<ReviewDisagreement> drafts = changesRequestedLap
            ? details.ChangesRequestedDisagreements
            : details.HumanThreadReplyDrafts;
        ReviewDisagreement draft = drafts.Should().ContainSingle().Subject;
        draft.ReviewUrl.Should().Be(BodyReviewUrl);
        draft.ProposedReply.Should().Be("The sentinel already means unset here.");
    }

    /// <summary>A review this run later answered with a posted comment owes nothing.</summary>
    [Fact]
    public async Task A_refused_review_body_decline_later_answered_by_a_fix_parks_nothing()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(
            store, cts.Token, asFollowUp: true, followUpKind: FollowUpKind.ReviewFeedback);
        await RecordBodyRefusalAsync(store, runId, cts.Token);
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new ReviewBodyReplyPosted(
                runId, BodyReviewUrl, ReviewThreadDisposition.Fix, true, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        const string summary = "SUMMARY:\nFixed it after all.\nRESOLUTION: resolved";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(summary)));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        NewSupervisor(store, node).StartMonitoring(
            runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "Verifying", cts.Token);
        details.HumanThreadReplyDrafts.Should().BeEmpty();
    }

    /// <summary>
    /// The same triage read, keyed on what the platform observed: a decline of a BOT's thread is
    /// the ordinary case and buys no park at all, so the run goes on to its gates exactly as it
    /// always did.
    /// </summary>
    [Fact]
    public async Task A_declined_bot_thread_parks_nothing()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(
            store, cts.Token, asFollowUp: true, followUpKind: FollowUpKind.ReviewFeedback,
            humanReviewThreads: [new ReviewThreadReference("PRRT_human", "reviewer-c", "https://x/1")]);

        const string summary =
            "THREAD DISPOSITION: thread=PRRT_copilot; disposition=decline; kind=bot; author=copilot\n"
            + "Disproved in a scratch repo: the path already handles it.\n"
            + "SUMMARY:\n"
            + "RESOLUTION: resolved";
        int processId = SpawnFakeAgent(runId, FakeAgentScript.New().Emit(DisputedResultLine(summary)));
        DateTimeOffset startedAt = await RecordProcessStartedAsync(store, runId, processId, cts.Token);

        NewSupervisor(store, node).StartMonitoring(
            runId, RunPaths.GlobalDirectory(runId), taskId, processId, startedAt, cts.Token);

        RunDetails details = await WaitForStateAsync(store, runId, "Verifying", cts.Token);
        details.HumanThreadReplyDrafts.Should().BeEmpty();
        details.ParkedOnReviewDisagreement.Should().BeFalse();
    }

    /// <summary>
    /// Idea 6be68ee2, finding 1, phase one, mention follow-up half (independent pre-PR review,
    /// cycle 1, both lenses): a pre-flight dispatched to gate a mention follow-up's own checkout
    /// must release the task through <see cref="RequeueReason.PrReviewPreflightSafeMentionFollowUp"/>,
    /// never the ordinary <see cref="RequeueReason.PrReviewPreflightSafe"/> — otherwise the ordinary
    /// dispatch loop's own <c>RunLauncher.LaunchAsync</c> claims the task straight into a full
    /// review and the mentioning comment this follow-up existed to answer is never answered.
    /// <see cref="RunLauncher.LaunchAsync"/>'s own redirect (a separate, deterministic test in
    /// <c>RunLauncherTests</c>) reads exactly this reason back through
    /// <see cref="TaskDetails.PendingMentionFollowUpAfterPreflight"/>; this test proves
    /// <c>CompletePreflightAsync</c> is what actually writes it.
    /// </summary>
    [Fact]
    public async Task A_safe_verdict_for_a_mention_follow_ups_own_preflight_requeues_through_its_own_reason()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        NodeContext node = await NodeBootstrapSeed.NewNodeAsync(store, cts.Token);

        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();
        await using (IDocumentSession session = store.LightweightSession())
        {
            (TaskAggregate task, object[] lifecycle) = TaskSeed.Start(
                TaskDecider.Add(
                    taskId, DomainId.New(), "Review pull request acme/web#7", ["the verdict is submitted"],
                    TaskType.PrReview, null, constraints: null,
                    new ExternalReference(WorkItemProvider.GitHubPullRequest, "acme/web#7"), Now, node.OwnerId),
                node.OwnerId, Now);
            TaskClaimed claimed = TaskDecider.Claim(task, node.NodeId, node.OwnerId, runId, Now);
            session.Events.StartStream<TaskAggregate>(taskId, [.. lifecycle, claimed]);
            session.Store(new TaskLease { Id = taskId, NodeId = node.NodeId, LeaseGeneration = 1, HeartbeatAt = Now });
            await session.SaveChangesAsync(cts.Token);
        }

        Guid preflightRunId = DomainId.New();
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.StartStream(preflightRunId, new PrReviewPreflightDispatched(
                preflightRunId, taskId, runId, node.NodeId, "claude-opus-5-5", string.Empty, [], Now,
                IsMentionFollowUp: true));
            await session.SaveChangesAsync(cts.Token);
        }

        int processId = SpawnFakeAgent(preflightRunId, FakeAgentScript.New().Emit(AssistantLine).Emit(
            """{"type":"result","subtype":"success","is_error":false,"result":"Looks fine.\n\nPREFLIGHT: safe - no risky surfaces touched","usage":{"input_tokens":1,"output_tokens":1}}"""));
        DateTimeOffset startedAt;
        try
        {
            using Process process = Process.GetProcessById(processId);
            startedAt = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
        {
            startedAt = DateTimeOffset.UtcNow;
        }

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(preflightRunId, new PrReviewPreflightProcessStarted(preflightRunId, processId, startedAt));
            await session.SaveChangesAsync(cts.Token);
        }

        NewSupervisor(store, node).StartPreflightMonitoring(preflightRunId, taskId, processId, startedAt, cts.Token);

        TaskDetails requeued = await WaitForTaskStateAsync(store, taskId, TaskState.Queued, cts.Token);
        requeued.PendingMentionFollowUpAfterPreflight.Should().BeTrue(
            "a safe verdict for a mention follow-up's own pre-flight must release the task through its own "
            + "requeue reason, not the ordinary PrReviewPreflightSafe one, or the next claim runs an "
            + "unrequested full review instead of answering the comment");
    }

    /// <summary>
    /// Independent pre-PR review, cycle 3, conformance lens: the only pre-flight monitor-path test
    /// on record before this one drove the safe branch of <c>CompletePreflightAsync</c>; nothing
    /// drove its unsafe branch (<see cref="TaskDecider.ParkPrReviewPreflight"/>, the lease delete,
    /// the return to Published) from an actual session result. A regression narrowing that branch
    /// would pass the suite without this.
    /// </summary>
    [Fact]
    public async Task A_genuine_unsafe_verdict_parks_the_task_with_nothing_checked_out()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        NodeContext node = await NodeBootstrapSeed.NewNodeAsync(store, cts.Token);

        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();
        await using (IDocumentSession session = store.LightweightSession())
        {
            (TaskAggregate task, object[] lifecycle) = TaskSeed.Start(
                TaskDecider.Add(
                    taskId, DomainId.New(), "Review pull request acme/web#8", ["the verdict is submitted"],
                    TaskType.PrReview, null, constraints: null,
                    new ExternalReference(WorkItemProvider.GitHubPullRequest, "acme/web#8"), Now, node.OwnerId),
                node.OwnerId, Now);
            TaskClaimed claimed = TaskDecider.Claim(task, node.NodeId, node.OwnerId, runId, Now);
            session.Events.StartStream<TaskAggregate>(taskId, [.. lifecycle, claimed]);
            session.Store(new TaskLease { Id = taskId, NodeId = node.NodeId, LeaseGeneration = 1, HeartbeatAt = Now });
            await session.SaveChangesAsync(cts.Token);
        }

        Guid preflightRunId = DomainId.New();
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.StartStream(preflightRunId, new PrReviewPreflightDispatched(
                preflightRunId, taskId, runId, node.NodeId, "claude-opus-5-5", "abc123", ["src/Auth/Login.cs"], Now));
            await session.SaveChangesAsync(cts.Token);
        }

        int processId = SpawnFakeAgent(preflightRunId, FakeAgentScript.New().Emit(AssistantLine).Emit(
            """{"type":"result","subtype":"success","is_error":false,"result":"Looks risky.\n\nPREFLIGHT: unsafe - the workflow file grants secrets to a forked pull request.","usage":{"input_tokens":1,"output_tokens":1}}"""));
        DateTimeOffset startedAt;
        try
        {
            using Process process = Process.GetProcessById(processId);
            startedAt = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
        {
            startedAt = DateTimeOffset.UtcNow;
        }

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(preflightRunId, new PrReviewPreflightProcessStarted(preflightRunId, processId, startedAt));
            await session.SaveChangesAsync(cts.Token);
        }

        NewSupervisor(store, node).StartPreflightMonitoring(preflightRunId, taskId, processId, startedAt, cts.Token);

        TaskDetails parked = await WaitForTaskStateAsync(store, taskId, TaskState.Published, cts.Token);
        parked.ClaimedByNodeId.Should().BeNull("an unsafe verdict gives the claim back in the same write");

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<TaskLease>(taskId, cts.Token)).Should().BeNull("an unsafe park deletes the lease");
        (await query.LoadAsync<RunDetails>(runId, cts.Token)).Should().BeNull(
            "nothing was ever checked out — the pre-flight parked before any worktree was cut");

        TaskListItem listItem = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        listItem.PrReviewPreflightUnsafe.Should().BeTrue();
        listItem.PrReviewPreflightParkedVerdict.Should().Be("unsafe");
        listItem.PrReviewPreflightParkedReason.Should().Contain("the workflow file grants secrets to a forked pull request.");
        listItem.PrReviewPreflightParkedSurfaces.Should().Contain("src/Auth/Login.cs");
    }

    /// <summary>
    /// The other two ways a pre-flight session's own result reads as unsafe by construction
    /// (<see cref="PrReviewPreflightVerdictParser"/>): a marker value that is neither exactly
    /// "safe" nor "unsafe" (unparseable), and a bare "unsafe" with no reason at all — "unsafe"
    /// contains "safe" as a substring, the hazard the parser exists to avoid. Both must still park,
    /// end to end, from an actual session result rather than only through the parser's own unit
    /// tests.
    /// </summary>
    [Theory]
    [InlineData(
        "Not sure either way.\n\nPREFLIGHT: maybe - not sure honestly",
        "neither 'safe' nor 'unsafe'")]
    [InlineData(
        "PREFLIGHT: unsafe",
        "")]
    public async Task A_malformed_marker_and_a_bare_unsafe_marker_both_park(string result, string expectedReasonSubstring)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        NodeContext node = await NodeBootstrapSeed.NewNodeAsync(store, cts.Token);

        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();
        await using (IDocumentSession session = store.LightweightSession())
        {
            (TaskAggregate task, object[] lifecycle) = TaskSeed.Start(
                TaskDecider.Add(
                    taskId, DomainId.New(), "Review pull request acme/web#9", ["the verdict is submitted"],
                    TaskType.PrReview, null, constraints: null,
                    new ExternalReference(WorkItemProvider.GitHubPullRequest, "acme/web#9"), Now, node.OwnerId),
                node.OwnerId, Now);
            TaskClaimed claimed = TaskDecider.Claim(task, node.NodeId, node.OwnerId, runId, Now);
            session.Events.StartStream<TaskAggregate>(taskId, [.. lifecycle, claimed]);
            session.Store(new TaskLease { Id = taskId, NodeId = node.NodeId, LeaseGeneration = 1, HeartbeatAt = Now });
            await session.SaveChangesAsync(cts.Token);
        }

        Guid preflightRunId = DomainId.New();
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.StartStream(preflightRunId, new PrReviewPreflightDispatched(
                preflightRunId, taskId, runId, node.NodeId, "claude-opus-5-5", "def456", [], Now));
            await session.SaveChangesAsync(cts.Token);
        }

        int processId = SpawnFakeAgent(preflightRunId, FakeAgentScript.New().Emit(AssistantLine).Emit(
            JsonSerializer.Serialize(new
            {
                type = "result",
                subtype = "success",
                is_error = false,
                result,
                usage = new { input_tokens = 1, output_tokens = 1 },
            })));
        DateTimeOffset startedAt;
        try
        {
            using Process process = Process.GetProcessById(processId);
            startedAt = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
        {
            startedAt = DateTimeOffset.UtcNow;
        }

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(preflightRunId, new PrReviewPreflightProcessStarted(preflightRunId, processId, startedAt));
            await session.SaveChangesAsync(cts.Token);
        }

        NewSupervisor(store, node).StartPreflightMonitoring(preflightRunId, taskId, processId, startedAt, cts.Token);

        await WaitForTaskStateAsync(store, taskId, TaskState.Published, cts.Token);

        await using IQuerySession query = store.QuerySession();
        (await query.LoadAsync<TaskLease>(taskId, cts.Token)).Should().BeNull();
        TaskListItem listItem = (await query.LoadAsync<TaskListItem>(taskId, cts.Token))!;
        listItem.PrReviewPreflightUnsafe.Should().BeTrue("neither a malformed marker nor a bare 'unsafe' is ever read as safe");
        if (!string.IsNullOrEmpty(expectedReasonSubstring))
        {
            listItem.PrReviewPreflightParkedReason.Should().Contain(expectedReasonSubstring);
        }
    }

    /// <summary>
    /// Independent pre-PR review, cycle 1, both lenses (RunSupervisor.cs:227): a usage-limit
    /// result never reaches a real verdict, so the row is abandoned and the task requeued exactly
    /// as before — but without a node-wide launch hold standing in the way too, the ordinary
    /// dispatch loop reclaims this same task every PollInterval and spends a fresh gh fetch and a
    /// fresh pre-flight session into the same usage limit every few seconds, with nothing to slow
    /// it down until an operator notices by hand.
    /// </summary>
    [Fact]
    public async Task A_budget_exhausted_preflight_result_raises_the_launch_hold_before_requeuing()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        NodeContext node = await NodeBootstrapSeed.NewNodeAsync(store, cts.Token);

        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();
        await using (IDocumentSession session = store.LightweightSession())
        {
            (TaskAggregate task, object[] lifecycle) = TaskSeed.Start(
                TaskDecider.Add(
                    taskId, DomainId.New(), "Review pull request acme/web#31", ["the verdict is submitted"],
                    TaskType.PrReview, null, constraints: null,
                    new ExternalReference(WorkItemProvider.GitHubPullRequest, "acme/web#31"), Now, node.OwnerId),
                node.OwnerId, Now);
            TaskClaimed claimed = TaskDecider.Claim(task, node.NodeId, node.OwnerId, runId, Now);
            session.Events.StartStream<TaskAggregate>(taskId, [.. lifecycle, claimed]);
            session.Store(new TaskLease { Id = taskId, NodeId = node.NodeId, LeaseGeneration = 1, HeartbeatAt = Now });
            await session.SaveChangesAsync(cts.Token);
        }

        Guid preflightRunId = DomainId.New();
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.StartStream(preflightRunId, new PrReviewPreflightDispatched(
                preflightRunId, taskId, runId, node.NodeId, "claude-opus-5-5", "abc123", [], Now));
            await session.SaveChangesAsync(cts.Token);
        }

        const string budgetResultLine =
            """{"type":"result","subtype":"error_during_execution","is_error":true,"result":"Claude AI usage limit reached|1762952400"}""";
        int processId = SpawnFakeAgent(preflightRunId, FakeAgentScript.New().Emit(AssistantLine).Emit(budgetResultLine));
        DateTimeOffset startedAt;
        try
        {
            using Process process = Process.GetProcessById(processId);
            startedAt = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
        {
            startedAt = DateTimeOffset.UtcNow;
        }

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(preflightRunId, new PrReviewPreflightProcessStarted(preflightRunId, processId, startedAt));
            await session.SaveChangesAsync(cts.Token);
        }

        NewSupervisor(store, node).StartPreflightMonitoring(preflightRunId, taskId, processId, startedAt, cts.Token);

        await WaitForTaskStateAsync(store, taskId, TaskState.Queued, cts.Token);

        await using IQuerySession query = store.QuerySession();
        NodeDetails? nodeDetails = await query.LoadAsync<NodeDetails>(node.NodeId, cts.Token);
        nodeDetails.Should().NotBeNull();
        nodeDetails!.LaunchHoldActive.Should().BeTrue(
            "without the hold, the dispatch loop reclaims this requeued task every PollInterval and spends a "
            + "fresh gh fetch and a fresh pre-flight session into the same usage limit every few seconds");
        nodeDetails.LaunchHoldCauseText.Should().Contain("Claude AI usage limit reached");

        List<object> preflightEvents =
            [.. (await query.Events.FetchStreamAsync(preflightRunId, token: cts.Token)).Select(e => e.Data)];
        preflightEvents.OfType<PrReviewPreflightAbandoned>().Should().ContainSingle(
            "a budget exhaustion never reaches a real verdict, so the row is abandoned exactly as before");
    }

    /// <summary>
    /// Independent pre-PR review, cycle 5, adversarial lens (RunSupervisor.cs:275): a pre-flight
    /// that outlives the claim it was dispatched to gate — here, the task was reclaimed under a
    /// fresh run while the first pre-flight was still in flight — must never touch the state of the
    /// claim that now owns the task, even with a safe verdict. Before
    /// <see cref="Hall9k.Domain.Features.PrReviewPreflight.PrReviewPreflightDispatched.DispatchingRunId"/>,
    /// <c>CompletePreflightAsync</c> only checked the task was still <c>Claimed</c>, not which
    /// claim — a safe verdict for the stale run would have requeued the task out from under
    /// whatever the fresh claim was already doing.
    /// </summary>
    [Fact]
    public async Task A_safe_verdict_for_a_reclaimed_tasks_stale_preflight_never_touches_the_fresh_claim()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        NodeContext node = await NodeBootstrapSeed.NewNodeAsync(store, cts.Token);

        Guid taskId = DomainId.New();
        Guid staleRunId = DomainId.New();
        Guid freshRunId = DomainId.New();
        await using (IDocumentSession session = store.LightweightSession())
        {
            (TaskAggregate aggregate, object[] lifecycle) = TaskSeed.Start(
                TaskDecider.Add(
                    taskId, DomainId.New(), "Review pull request acme/web#21", ["the verdict is submitted"],
                    TaskType.PrReview, null, constraints: null,
                    new ExternalReference(WorkItemProvider.GitHubPullRequest, "acme/web#21"), Now, node.OwnerId),
                node.OwnerId, Now);
            TaskClaimed claimed1 = TaskDecider.Claim(aggregate, node.NodeId, node.OwnerId, staleRunId, Now);
            aggregate.Apply(claimed1);
            // The reclaim a long daemon restart or a human release can produce while a pre-flight
            // is still mid-flight (RunSupervisor.cs:275's own doc): the task is requeued and
            // reclaimed under a fresh run before the earlier pre-flight ever reaches a verdict.
            TaskRequeued requeued = TaskDecider.Requeue(aggregate, RequeueReason.PrReviewPreflightRetry, Now);
            aggregate.Apply(requeued);
            TaskClaimed claimed2 = TaskDecider.Claim(aggregate, node.NodeId, node.OwnerId, freshRunId, Now);
            aggregate.Apply(claimed2);
            session.Events.StartStream<TaskAggregate>(taskId, [.. lifecycle, claimed1, requeued, claimed2]);
            session.Store(new TaskLease
            {
                Id = taskId, NodeId = node.NodeId, LeaseGeneration = claimed2.LeaseGeneration, HeartbeatAt = Now,
            });
            await session.SaveChangesAsync(cts.Token);
        }

        Guid preflightRunId = DomainId.New();
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.StartStream(preflightRunId, new PrReviewPreflightDispatched(
                preflightRunId, taskId, staleRunId, node.NodeId, "claude-opus-5-5", string.Empty, [], Now));
            await session.SaveChangesAsync(cts.Token);
        }

        int processId = SpawnFakeAgent(preflightRunId, FakeAgentScript.New().Emit(AssistantLine).Emit(
            """{"type":"result","subtype":"success","is_error":false,"result":"Looks fine.\n\nPREFLIGHT: safe - no risky surfaces touched","usage":{"input_tokens":1,"output_tokens":1}}"""));
        DateTimeOffset startedAt;
        try
        {
            using Process process = Process.GetProcessById(processId);
            startedAt = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
        {
            startedAt = DateTimeOffset.UtcNow;
        }

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(preflightRunId, new PrReviewPreflightProcessStarted(preflightRunId, processId, startedAt));
            await session.SaveChangesAsync(cts.Token);
        }

        NewSupervisor(store, node).StartPreflightMonitoring(preflightRunId, taskId, processId, startedAt, cts.Token);

        await WaitForEventCountAsync<PrReviewPreflightCompleted>(store, preflightRunId, 1, cts.Token);

        await using IQuerySession query = store.QuerySession();
        TaskDetails details = (await query.LoadAsync<TaskDetails>(taskId, cts.Token))!;
        details.State.Value.Should().Be(
            "Claimed", "the stale pre-flight's own safe verdict must never requeue a task a fresh claim already owns");
        details.CurrentRunId.Should().Be(
            freshRunId, "the fresh claim's own run must stay untouched by a verdict dispatched for a different, stale one");
        (await query.LoadAsync<TaskLease>(taskId, cts.Token)).Should().NotBeNull(
            "the stale pre-flight's completion must never delete the fresh claim's own lease");
    }

    private static string DisputedResultLine(string summary) =>
        JsonSerializer.Serialize(new
        {
            type = "result",
            subtype = "success",
            is_error = false,
            result = summary,
            usage = new { input_tokens = 10, output_tokens = 10 },
        });

    /// <summary>
    /// Item 4's own edge case, Brian's 2026-09-13 ruling: "a live run on the previous holder's
    /// node stops on receipt of the override." <see cref="TaskHolderTakenOver"/> is appended
    /// directly to this task's own stream (idea 202383dc's replication never runs a decider —
    /// <c>EventReplicationInbox.ApplyAsync</c> is a bare replay — so appending it here is exactly
    /// what this node's own database looks like the instant the real event has replicated in), and
    /// <see cref="RunSupervisor.StopRunsSupersededByTakeoverAsync"/> is what this node's next sweep
    /// runs against it: it terminates the process tree, ends the run <see cref="RunKilled"/> with
    /// <see cref="KillReason.Superseded"/> — never <see cref="RunFailed"/> — and never touches the
    /// task stream, since the takeover event already moved the task on.
    /// </summary>
    [Fact]
    public async Task A_live_run_on_the_previous_holders_node_stops_and_is_recorded_superseded_by_takeover()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        const int fakePid = 424242;
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(runId, new RunProcessStarted(runId, fakePid, Now));

            Guid newHolderNodeId = DomainId.New();
            Guid newHolderOwnerId = DomainId.New();
            var fence = await session.Events.FetchStreamStateAsync(taskId, cts.Token);
            TaskAggregate task = (await session.Events.AggregateStreamAsync<TaskAggregate>(taskId, version: fence!.Version, token: cts.Token))!;
            session.Events.Append(
                taskId, expectedVersion: fence.Version + 1,
                TaskDecider.TakeOver(
                    task, newHolderNodeId, newHolderOwnerId, "new-owner-fingerprint",
                    "Offline for six hours.", newHolderOwnerId, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        RunDetails beforeSweep = (await store.QuerySession().LoadAsync<RunDetails>(runId, cts.Token))!;
        beforeSweep.ActiveSessions.Should().ContainSingle(s => s.ProcessId == fakePid, "the run carries a live agent session before the sweep runs");

        FakeProcessManager processManager = new();
        processManager.MarkAlive(fakePid);
        RunSupervisor supervisor = NewSupervisor(store, node, processManager);

        await supervisor.StopRunsSupersededByTakeoverAsync(cts.Token);

        processManager.TreeTerminations.Should().Contain(t => t.ProcessId == fakePid, "the live agent process is actually terminated");

        RunDetails afterSweep = (await store.QuerySession().LoadAsync<RunDetails>(runId, cts.Token))!;
        afterSweep.State.Should().Be(RunState.Killed, "not RunFailed — a takeover is not a failure");
        afterSweep.FailureReason.Should().Be(KillReason.Superseded.Value);

        (await store.QuerySession().Query<TaskLease>().Where(l => l.Id == taskId).ToListAsync(cts.Token))
            .Should().BeEmpty("the previous holder's own stale lease is cleared alongside the run it belonged to");

        TaskAggregate finalTask = (await store.QuerySession().Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cts.Token))!;
        finalTask.State.Should().Be(
            TaskState.Queued, "the task itself already moved on through TaskHolderTakenOver — this sweep never touches the task stream");
    }


    /// <summary>
    /// After <c>h9k task deliver</c> the owner's driving session is recorded beside the pipeline's
    /// own sessions on the same run. A takeover sweep ends the pipeline's processes, but the driving
    /// session is the owner's own Claude Code process and is never one of them.
    /// </summary>
    [Fact]
    public async Task A_takeover_sweep_terminates_the_pipelines_sessions_but_never_the_owners_driving_session()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        DocumentStore store = postgres.Store;
        (NodeContext node, Guid taskId, Guid runId) = await SeedClaimedTaskAsync(store, cts.Token);

        const int reviewPid = 424243;
        const int drivingPid = 424244;
        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(
                runId,
                new AgentSessionCompleted(runId, Now),
                new ReviewDispatched(runId, DomainId.New(), 1, reviewPid, Now, Now, Lens: ReviewLens.Conformance),
                new InteractiveSessionStarted(runId, DomainId.New(), Now, drivingPid, "operator-mac", "drive"));

            Guid newHolderOwnerId = DomainId.New();
            var fence = await session.Events.FetchStreamStateAsync(taskId, cts.Token);
            TaskAggregate task = (await session.Events.AggregateStreamAsync<TaskAggregate>(taskId, version: fence!.Version, token: cts.Token))!;
            session.Events.Append(
                taskId, expectedVersion: fence.Version + 1,
                TaskDecider.TakeOver(
                    task, DomainId.New(), newHolderOwnerId, "new-owner-fingerprint",
                    "Offline for six hours.", newHolderOwnerId, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        FakeProcessManager processManager = new();
        processManager.MarkAlive(reviewPid);
        processManager.MarkAlive(drivingPid);

        await NewSupervisor(store, node, processManager).StopRunsSupersededByTakeoverAsync(cts.Token);

        processManager.TreeTerminations.Should().Contain(t => t.ProcessId == reviewPid);
        processManager.TreeTerminations.Should().NotContain(t => t.ProcessId == drivingPid);
        RunDetails afterSweep = (await store.QuerySession().LoadAsync<RunDetails>(runId, cts.Token))!;
        afterSweep.State.Should().Be(RunState.Killed);
    }


    /// <param name="humanReviewThreads">
    /// The human-authored threads closeout observed when it dispatched this follow-up (task: a
    /// review-feedback follow-up never answers a human reviewer in the owner's name on its own).
    /// Only a reopen carries them, so this is ignored without <paramref name="followUpKind"/> —
    /// which is itself the point: a lap with no observation behind it parks nothing on the
    /// strength of a session's own claim about whose thread it answered.
    /// </param>
    private async Task<(NodeContext Node, Guid TaskId, Guid RunId)> SeedClaimedTaskAsync(
        DocumentStore store, CancellationToken cancellationToken,
        bool asFollowUp = false, FollowUpKind? followUpKind = null,
        IReadOnlyList<ReviewThreadReference>? humanReviewThreads = null,
        IReadOnlyList<ChangesRequestedReview>? changesRequestedReviews = null,
        bool isDeliberateHeadlessStart = false)
    {
        NodeContext node = await NodeBootstrapSeed.NewNodeAsync(store, cancellationToken);

        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();
        await using IDocumentSession session = store.LightweightSession();

        TaskAggregate task = new();
        (task, object[] lifecycle) = TaskSeed.Start(
            TaskDecider.Add(taskId, DomainId.New(), "Executor test task", ["it completes"],
                TaskType.Chore, null, null, null, Now, node.OwnerId),
            node.OwnerId, Now);
        // A follow-up's kind lives on the task, recorded by the reopen that dispatched it, so
        // a run that has one is seeded through the real edges: claim, complete, reopen, claim.
        object[] reopen = [];
        if (followUpKind is not null)
        {
            var firstClaim = TaskDecider.Claim(task, node.NodeId, node.OwnerId, DomainId.New(), Now);
            task.Apply(firstClaim);
            var completed = TaskDecider.Complete(task, DomainId.New(), "https://github.com/x/y/pull/1", Now);
            task.Apply(completed);
            var reopened = TaskDecider.Reopen(
                task, DomainId.New(), "task/test", "CI checks failing on the pull request.",
                followUpKind, automatic: true, Now, node.OwnerId,
                stackReplayUpstreamCommit: followUpKind == FollowUpKind.StackReplay ? "0000000000000000000000000000000000000a" : null,
                stackReplayOntoCommit: followUpKind == FollowUpKind.StackReplay ? "0000000000000000000000000000000000000b" : null,
                humanReviewThreads: humanReviewThreads,
                changesRequestedReviews: changesRequestedReviews);
            task.Apply(reopened);
            reopen = [firstClaim, completed, reopened];
        }

        var claimed = TaskDecider.Claim(task, node.NodeId, node.OwnerId, runId, Now);
        session.Events.StartStream<TaskAggregate>(taskId, [.. lifecycle, .. reopen, claimed]);
        session.Store(new TaskLease { Id = taskId, NodeId = node.NodeId, LeaseGeneration = 1, HeartbeatAt = Now });

        // "/tmp/wt-test" is deliberately never created: this task's project id (above) is never
        // registered, so ReviewEngine.LoadContextAsync always finds no ProjectDetails and bails
        // out before ever spawning a real agent into this path — unlike
        // SeedClaimedTaskWithProjectAsync's own worktree, which a registered project lets the
        // review loop actually reach (see that method's own doc for the race that forces it to
        // be a real directory).
        session.Events.StartStream<RunAggregate>(runId, new RunDispatched(
            runId, taskId, node.NodeId, node.OwnerId, 1, DomainId.New(),
            "/tmp/wt-test", "task/test", ExecutorMode.Subscription, Now, IsFollowUp: asFollowUp,
            IsDeliberateHeadlessStart: isDeliberateHeadlessStart));
        await session.SaveChangesAsync(cancellationToken);

        return (node, taskId, runId);
    }

    /// <summary>
    /// A pr-review task with a reviewer's own lap open on it: claimed interactively (the
    /// <see cref="Guid.Empty"/> sentinel node id), a run dispatched with no process of its own,
    /// and <c>PullRequestReviewLapOpened</c> on the task stream — which is the fact adoption
    /// reads. <c>DispatchingNodeId</c> is this node's, because that is what puts the run in
    /// adoption's candidate set in the first place.
    /// </summary>
    private async Task<(NodeContext Node, Guid TaskId, Guid RunId)> SeedOpenReviewLapAsync(
        DocumentStore store, CancellationToken cancellationToken)
    {
        NodeContext node = await NodeBootstrapSeed.NewNodeAsync(store, cancellationToken);
        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();
        string worktreePath = Path.Combine(Path.GetTempPath(), $"hall9k-lap-adopt-wt-{runId:N}");

        await using IDocumentSession session = store.LightweightSession();
        (TaskAggregate task, object[] lifecycle) = TaskSeed.Start(
            TaskDecider.Add(
                taskId, DomainId.New(), "Review pull request acme/web#7", ["the verdict is submitted"],
                TaskType.PrReview, null, null,
                new ExternalReference(WorkItemProvider.GitHubPullRequest, "acme/web#7"), Now, node.OwnerId),
            node.OwnerId, Now);
        TaskClaimed claimed = TaskDecider.ClaimInteractively(task, node.OwnerId, runId, Now);
        session.Events.StartStream<TaskAggregate>(
            taskId,
            [
                .. lifecycle,
                claimed,
                new PullRequestReviewLapOpened(
                    taskId, runId, worktreePath, "https://github.com/acme/web/pull/7", Now, node.OwnerId),
            ]);
        session.Events.StartStream<RunAggregate>(runId, new RunDispatched(
            runId, taskId, Guid.Empty, node.OwnerId, claimed.LeaseGeneration, DomainId.New(),
            worktreePath, "pr/7", ExecutorMode.Subscription, Now,
            RunDirectory: RunPaths.GlobalDirectory(runId), DispatchingNodeId: node.NodeId));
        await session.SaveChangesAsync(cancellationToken);

        return (node, taskId, runId);
    }

    /// <summary>
    /// A <c>h9k task start</c> claim, exactly as <c>TaskStartCommand</c> itself records one:
    /// claimed deliberately under the ceiling-exempt <see cref="Guid.Empty"/> NodeId sentinel,
    /// <see cref="RunDispatched.IsDeliberateHeadlessStart"/> true, and
    /// <see cref="RunDispatched.DispatchingNodeId"/> this node's own — the field
    /// <see cref="RunSupervisor.AdoptDeliberateHeadlessStartsAsync"/> scopes its sweep by. The
    /// worktree is a REAL git repository (base branch <c>main</c>, task branch <c>task/test</c>
    /// checked out), because <c>VerificationRunner.DetectStrandedWorkAsync</c> runs actual `git
    /// status`/`git rev-list` against it — a plain empty directory (most other seeds in this file)
    /// would read as "git status unobservable" for every scenario alike, which is a real, distinct
    /// case of its own but not the one these tests exist to exercise.
    /// </summary>
    /// <param name="detached">
    /// When true, leaves the worktree's HEAD detached at the same commit <c>task/test</c> points
    /// to — exactly the shape a session that died mid-recompose rebase
    /// (<c>GIT_SEQUENCE_EDITOR=: git rebase -i --autosquash</c>) can leave behind between applied
    /// picks: clean, committed, but checked out to no branch at all rather than its claim branch
    /// (independent pre-PR review, cycle 1, both lenses).
    /// </param>
    private async Task<(NodeContext Node, Guid TaskId, Guid RunId, string WorktreePath)> SeedDeliberateHeadlessStartTaskAsync(
        DocumentStore store, bool withTaskCommit, bool dirty, CancellationToken cancellationToken, bool detached = false)
    {
        NodeContext node = await NodeBootstrapSeed.NewNodeAsync(store, cancellationToken);

        Guid projectId = DomainId.New();
        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();
        string repositoryPath = Path.Combine(Path.GetTempPath(), $"hall9k-headless-start-repo-{taskId:N}");
        string worktreePath = Path.Combine(Path.GetTempPath(), $"hall9k-headless-start-wt-{taskId:N}");
        _createdWorktreePaths.Add(worktreePath);

        Directory.CreateDirectory(worktreePath);
        await TestGit.RunAsync(worktreePath, ["init", "-q", "-b", "main"], cancellationToken);
        await TestGit.RunAsync(
            worktreePath, TestGit.CommitAs("commit", "--allow-empty", "-m", "init", "-q"), cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(worktreePath, "tracked.txt"), "original\n", cancellationToken);
        await TestGit.RunAsync(worktreePath, ["add", "tracked.txt"], cancellationToken);
        await TestGit.RunAsync(worktreePath, TestGit.CommitAs("commit", "-q", "-m", "seed"), cancellationToken);
        await TestGit.RunAsync(worktreePath, ["checkout", "-q", "-b", "task/test"], cancellationToken);
        if (withTaskCommit)
        {
            await TestGit.RunAsync(
                worktreePath, TestGit.CommitAs("commit", "--allow-empty", "-m", "work", "-q"), cancellationToken);
        }

        if (dirty)
        {
            await File.WriteAllTextAsync(Path.Combine(worktreePath, "tracked.txt"), "changed\n", cancellationToken);
        }

        if (detached)
        {
            await TestGit.RunAsync(worktreePath, ["checkout", "-q", "--detach", "HEAD"], cancellationToken);
        }

        await using IDocumentSession session = store.LightweightSession();
        ProjectRegistered registered = ProjectDecider.Register(
            projectId, node.OwnerId, DomainId.New(), $"headless-start-{taskId:N}", repositoryPath,
            new Uri("https://github.com/acme/web"), "main", Now);
        session.Events.StartStream<ProjectAggregate>(registered.Id, registered);

        (TaskAggregate task, object[] lifecycle) = TaskSeed.Start(
            TaskDecider.Add(taskId, projectId, "Headless start test task", ["it completes"],
                TaskType.Chore, null, null, null, Now, node.OwnerId),
            node.OwnerId, Now);
        TaskClaimed claimed = TaskDecider.ClaimDeliberately(
            task, node.OwnerId, runId, Now, dependencyOverrideAcknowledged: false, interactiveMode: false);
        session.Events.StartStream<TaskAggregate>(taskId, [.. lifecycle, claimed]);

        session.Events.StartStream<RunAggregate>(runId, new RunDispatched(
            runId, taskId, Guid.Empty, node.OwnerId, claimed.LeaseGeneration, DomainId.New(),
            worktreePath, "task/test", ExecutorMode.Subscription, Now,
            RunDirectory: RunPaths.GlobalDirectory(runId), SessionName: $"{DomainId.Short(taskId)}-build",
            DispatchingNodeId: node.NodeId, IsDeliberateHeadlessStart: true));
        await session.SaveChangesAsync(cancellationToken);

        return (node, taskId, runId, worktreePath);
    }

    /// <summary>
    /// <see cref="SeedClaimedTaskAsync"/>'s task carries a project id that was never actually
    /// registered — fine for every other test here, since nothing along their paths ever loads
    /// <c>ProjectDetails</c> back. The error-result retry path does (<c>PrimarySessionResumer</c>
    /// needs the project's own <c>SkipPermissions</c>), so this variant registers a real project
    /// first and points the task at it.
    /// <para>
    /// A registered project also means <c>ReviewEngine.LoadContextAsync</c> can build a real
    /// <c>ReviewContext</c> once the primary session completes clean — where
    /// <see cref="SeedClaimedTaskAsync"/>'s unregistered project makes it bail out first. From
    /// there the review loop reaches <c>ClaudeExecutor.SpawnAsync</c> and, through it,
    /// <c>UnixProcessManager.Spawn</c>, which always sets this process's own working directory
    /// on the <c>ProcessStartInfo</c> it hands <c>Process.Start</c> — and unlike every git call
    /// this file's own gates make (all wrapped in a try/catch that degrades a missing directory
    /// to "unobservable"), that spawn's own <c>Process.Start</c> throws outright when its working
    /// directory does not exist. Origin incident (PR #235/#236, 2026-09-05): that throw raced
    /// A_primary_sessions_error_result_is_retried_once_and_then_succeeds's own post-retry
    /// assertions on Ubuntu CI, landing "Review loop failed: ... No such file or directory" and
    /// a task Failed under a test that never meant to exercise the review loop at all — confirmed
    /// by timing this worktree existing (safe for 2+ seconds) against it missing (fails within
    /// 100-250ms, well inside this method's callers' own assertion window). The worktree is
    /// therefore a real, task-unique temp directory, not just a plausible-looking path.
    /// </para>
    /// <para>
    /// A real working directory is exactly what makes that spawn's own shell start rather than throw —
    /// on a machine where <c>claude</c> resolves on <c>PATH</c>, that is a real agent session,
    /// not a race-closing no-op. This class's own <c>HALL9K_CLAUDE_PATH</c> pin (see the field
    /// above) is what keeps it inert: the shell still starts, exactly preserving the timing this
    /// method exists for, but its own <c>exec</c> can never find the pinned, nonexistent binary,
    /// so nothing this file's tests do ever launches a real, billable <c>claude</c> process.
    /// </para>
    /// </summary>
    private Task<(NodeContext Node, Guid TaskId, Guid RunId)> SeedClaimedTaskWithProjectAsync(
        DocumentStore store, CancellationToken cancellationToken) =>
        SeedClaimedTaskWithProjectAsync(store, node: null, cancellationToken);

    /// <summary>
    /// <paramref name="node"/> lets a caller pin every seeded task onto one node it already
    /// minted itself — an isolated one from <see cref="NodeBootstrapSeed.NewIsolatedNodeAsync"/>,
    /// for a test whose own concurrency ceiling must rest on runs it alone owns — rather than the
    /// class-shared node <see langword="null"/> resolves via <see cref="NodeBootstrapSeed.NewNodeAsync"/>.
    /// </summary>
    private async Task<(NodeContext Node, Guid TaskId, Guid RunId)> SeedClaimedTaskWithProjectAsync(
        DocumentStore store, NodeContext? node, CancellationToken cancellationToken)
    {
        node ??= await NodeBootstrapSeed.NewNodeAsync(store, cancellationToken);

        Guid projectId = DomainId.New();
        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();
        string repositoryPath = Path.Combine(Path.GetTempPath(), $"hall9k-session-error-retry-repo-{taskId:N}");
        string worktreePath = Path.Combine(Path.GetTempPath(), $"hall9k-session-error-retry-worktree-{taskId:N}");
        Directory.CreateDirectory(worktreePath);
        _createdWorktreePaths.Add(worktreePath);
        await using IDocumentSession session = store.LightweightSession();

        ProjectRegistered registered = ProjectDecider.Register(
            projectId, node.OwnerId, DomainId.New(), $"session-error-retry-{taskId:N}", repositoryPath,
            new Uri("https://github.com/acme/web"), "main", Now);
        session.Events.StartStream<ProjectAggregate>(registered.Id, registered);

        TaskAggregate task = new();
        (task, object[] lifecycle) = TaskSeed.Start(
            TaskDecider.Add(taskId, projectId, "Executor test task", ["it completes"],
                TaskType.Chore, null, null, null, Now, node.OwnerId),
            node.OwnerId, Now);
        var claimed = TaskDecider.Claim(task, node.NodeId, node.OwnerId, runId, Now);
        session.Events.StartStream<TaskAggregate>(taskId, [.. lifecycle, claimed]);
        session.Store(new TaskLease { Id = taskId, NodeId = node.NodeId, LeaseGeneration = 1, HeartbeatAt = Now });

        session.Events.StartStream<RunAggregate>(runId, new RunDispatched(
            runId, taskId, node.NodeId, node.OwnerId, 1, DomainId.New(),
            worktreePath, "task/test", ExecutorMode.Subscription, Now));
        await session.SaveChangesAsync(cancellationToken);

        return (node, taskId, runId);
    }

    /// <summary>
    /// A Claimed spike task carrying its own declared turn budget, with a real registered project
    /// and a real (empty) worktree directory — <see cref="SeedClaimedTaskWithProjectAsync"/>'s
    /// identical shape, needed here because <c>SpikeEngine.EndOverBudgetAsync</c> bails out
    /// silently the moment it cannot load a <c>ProjectDetails</c> for the task, unlike
    /// <see cref="SeedClaimedTaskAsync"/>'s deliberately unregistered project.
    /// </summary>
    private async Task<(NodeContext Node, Guid TaskId, Guid RunId)> SeedClaimedSpikeWithBudgetAsync(
        DocumentStore store, int maxTurns, CancellationToken cancellationToken)
    {
        NodeContext node = await NodeBootstrapSeed.NewNodeAsync(store, cancellationToken);

        Guid projectId = DomainId.New();
        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();
        string repositoryPath = Path.Combine(Path.GetTempPath(), $"hall9k-spike-turn-budget-repo-{taskId:N}");
        string worktreePath = Path.Combine(Path.GetTempPath(), $"hall9k-spike-turn-budget-worktree-{taskId:N}");
        Directory.CreateDirectory(worktreePath);
        _createdWorktreePaths.Add(worktreePath);
        await using IDocumentSession session = store.LightweightSession();

        ProjectRegistered registered = ProjectDecider.Register(
            projectId, node.OwnerId, DomainId.New(), $"spike-turn-budget-{taskId:N}", repositoryPath,
            new Uri("https://github.com/acme/web"), "main", Now);
        session.Events.StartStream<ProjectAggregate>(registered.Id, registered);

        TaskAggregate task = new();
        (task, object[] lifecycle) = TaskSeed.Start(
            TaskDecider.Add(
                taskId, projectId, "Spike whether the approach holds", ["the exit criterion is judged"],
                TaskType.Spike, agentContext: null, constraints: new TaskConstraints(maxTurns, null, null),
                externalReference: null, addedAt: Now, addedByOwnerId: node.OwnerId,
                spikeKind: SpikeKind.Research, exitCriterion: "The findings answer the stated question."),
            node.OwnerId, Now);
        var claimed = TaskDecider.Claim(task, node.NodeId, node.OwnerId, runId, Now);
        session.Events.StartStream<TaskAggregate>(taskId, [.. lifecycle, claimed]);
        session.Store(new TaskLease { Id = taskId, NodeId = node.NodeId, LeaseGeneration = 1, HeartbeatAt = Now });

        // RunDirectory is recorded explicitly here, unlike SeedClaimedTaskWithProjectAsync's own
        // blank default: SpikeEngine.EndOverBudgetAsync (unlike the ordinary IsError path) reads
        // RunDetails.RunDirectory itself to find the session's own stream file, rather than
        // trusting the runDirectory parameter CompleteRunAsync was called with — and it has to
        // resolve to the exact directory SpawnFakeAgent below actually writes the stream file
        // into.
        session.Events.StartStream<RunAggregate>(runId, new RunDispatched(
            runId, taskId, node.NodeId, node.OwnerId, 1, DomainId.New(),
            worktreePath, "task/test", ExecutorMode.Subscription, Now, RunDirectory: RunPaths.GlobalDirectory(runId)));
        await session.SaveChangesAsync(cancellationToken);

        return (node, taskId, runId);
    }

    /// <summary>
    /// A pr-review task's own bounded mention follow-up lap (task 7ae690f5): a claimed pr-review
    /// task, with the run's own <see cref="RunDispatched.PrReviewMentionCommentId"/> set exactly as
    /// <c>RunLauncher.LaunchPrReviewMentionFollowUpAsync</c> sets it, and <c>Constraints</c> left
    /// null — every mention-minted task's own real shape (<c>TaskDecider.Add</c> is always called
    /// with <c>constraints: null</c> from <c>AutoPrReviewEngine.CreateFromMentionAsync</c>), so a
    /// resumed session reading <c>task.Constraints?.MaxTurns</c> finds nothing to bound it with —
    /// the exact gap the mention follow-up's own hard turn cap must never fall through to.
    /// </summary>
    private async Task<(NodeContext Node, Guid TaskId, Guid RunId)> SeedClaimedPrReviewMentionFollowUpAsync(
        DocumentStore store, CancellationToken cancellationToken)
    {
        NodeContext node = await NodeBootstrapSeed.NewNodeAsync(store, cancellationToken);

        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();
        await using IDocumentSession session = store.LightweightSession();

        TaskAggregate task = new();
        (task, object[] lifecycle) = TaskSeed.Start(
            TaskDecider.Add(
                taskId, DomainId.New(), "Review pull request acme/web#7", ["the verdict is submitted"],
                TaskType.PrReview, null, constraints: null,
                new ExternalReference(WorkItemProvider.GitHubPullRequest, "acme/web#7"), Now, node.OwnerId),
            node.OwnerId, Now);
        var claimed = TaskDecider.Claim(task, node.NodeId, node.OwnerId, runId, Now);
        session.Events.StartStream<TaskAggregate>(taskId, [.. lifecycle, claimed]);
        session.Store(new TaskLease { Id = taskId, NodeId = node.NodeId, LeaseGeneration = 1, HeartbeatAt = Now });

        // "/tmp/wt-test" is deliberately never created, the same reason SeedClaimedTaskAsync's own
        // is: this task's project id is never registered, so nothing here ever needs a real
        // worktree or spawns a real review pipeline.
        session.Events.StartStream<RunAggregate>(runId, new RunDispatched(
            runId, taskId, node.NodeId, node.OwnerId, 1, DomainId.New(),
            "/tmp/wt-test", "task/test", ExecutorMode.Subscription, Now,
            PrReviewMentionCommentId: "IC_1"));
        await session.SaveChangesAsync(cancellationToken);

        return (node, taskId, runId);
    }

    /// <summary>
    /// Scripted stand-in for the resumed process an error-result retry spawns (task: a session
    /// that reports an error result is retried once in place): writes the given result line
    /// straight into the run's main stream file, the same file a real `--resume` spawn's stdout
    /// redirect would truncate and rewrite.
    /// </summary>
    private sealed class ScriptedResumeExecutor(string resultLine) : IExecutor
    {
        private int _nextProcessId = 7_000;

        public List<AgentSpawnRequest> Spawns { get; } = [];

        public async Task<SpawnedAgent> SpawnAsync(AgentSpawnRequest request, CancellationToken cancellationToken)
        {
            Spawns.Add(request);
            Directory.CreateDirectory(request.RunDirectory);
            await File.WriteAllTextAsync(RunPaths.StreamFile(request.RunDirectory), resultLine + "\n", cancellationToken);
            // The real wall clock, not the fixed historical Now: this spawn genuinely happens
            // during test execution, and LaunchHoldEngine.ClearIfEvidencedAsync's own
            // session-predates-the-raise check (independent pre-PR review, cycle 1, adversarial
            // lens) reads this timestamp against a hold raised with the real DateTimeOffset.UtcNow
            // — Now (weeks in the test's own fixed past) would always read as stale evidence.
            return new SpawnedAgent(_nextProcessId++, DateTimeOffset.UtcNow);
        }
    }

    /// <summary>
    /// Every run this file's <c>ReviewEngine</c> factory drives is a fresh, non-follow-up run, so
    /// <c>ReviewEngine</c>'s own already-merged guard (<see cref="RunAggregate.IsFollowUp"/>)
    /// always returns before ever reaching this — it exists solely to satisfy the constructor.
    /// </summary>
    private sealed class NeverInvokedPullRequestInspector : IPullRequestInspector
    {
        private static InvalidOperationException NeverInvoked([System.Runtime.CompilerServices.CallerMemberName] string member = "") =>
            new($"This file's review loop never drives a follow-up run, so {member} must never be called.");

        public Task<PullRequestSnapshot> InspectAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, CancellationToken cancellationToken) =>
            throw NeverInvoked();

        public Task<PullRequestStateSnapshot> InspectStateAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, CancellationToken cancellationToken) =>
            throw NeverInvoked();

        public Task RerequestReviewAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, PullRequestReviewer reviewer,
            CancellationToken cancellationToken) =>
            throw NeverInvoked();

        public Task<bool> HeadContainsBaseTipAsync(
            string repositoryPath, string pullRequestUrl, string baseBranch, string headCommit,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("the semi-linear merge method is not exercised by these tests");

        public Task MergeWithMergeCommitAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, string expectedHeadCommit,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("the semi-linear merge method is not exercised by these tests");

        public Task SquashMergeAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, string expectedHeadCommit,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("the squash merge method is not exercised by these tests");

        public Task MergeAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, string? expectedHeadCommit,
            CancellationToken cancellationToken) =>
            throw NeverInvoked();

        public Task<bool> DeletesHeadBranchOnMergeAsync(
            string repositoryPath, CancellationToken cancellationToken) =>
            throw NeverInvoked();

        public Task<IReadOnlyList<OpenPullRequestOnBranch>> ListOpenPullRequestsBasedOnAsync(
            string repositoryPath, string baseBranch, CancellationToken cancellationToken) =>
            throw NeverInvoked();

        public Task RetargetAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, string baseBranch,
            CancellationToken cancellationToken) =>
            throw NeverInvoked();
    }

    private static int SpawnFakeAgent(Guid runId, FakeAgentScript script)
    {
        string runDirectory = RunPaths.GlobalDirectory(runId);
        Directory.CreateDirectory(runDirectory);
        // Disposed, as UnixProcessManager.Spawn does: on .NET 11 a child whose undisposed
        // Process is garbage-collected is never reaped, so a killed root lingers as a zombie
        // that Process.HasExited still reports as running.
        using Process process = script.Start(
            RunPaths.StreamFile(runDirectory), RunPaths.StandardErrorFile(runDirectory));
        return process.Id;
    }

    private static async Task<DateTimeOffset> RecordProcessStartedAsync(
        DocumentStore store, Guid runId, int processId, CancellationToken cancellationToken)
    {
        DateTimeOffset startedAt;
        try
        {
            using Process process = Process.GetProcessById(processId);
            startedAt = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // Very fast scripts can exit before we look them up; a nominal start time still
            // exercises the result-on-disk paths. Win32Exception is the zombie window the
            // production probes already guard (UnixProcessManager, DaemonProcess): the pid
            // still resolves after the child exits, but StartTime is no longer readable.
            startedAt = DateTimeOffset.UtcNow;
        }

        await using IDocumentSession session = store.LightweightSession();
        session.Events.Append(runId, new RunProcessStarted(runId, processId, startedAt));
        await session.SaveChangesAsync(cancellationToken);
        return startedAt;
    }

    /// <summary>
    /// A deliberate headless start's own claim never appends <see cref="RunProcessStarted"/> — it
    /// records its agent with <see cref="InteractiveSessionStarted"/> instead, exactly as
    /// <c>TaskStartCommand.RunDeliberateStartAsync</c> does under the machine-composed build
    /// session name (independent pre-PR review, cycle 1, both lenses: a test seeded with
    /// <see cref="RecordProcessStartedAsync"/> here exercised a shape production never produces,
    /// since <see cref="RunDetails.ProcessId"/> is never set for this claim shape at all).
    /// </summary>
    private static async Task<DateTimeOffset> RecordInteractiveSessionStartedAsync(
        DocumentStore store, Guid runId, Guid taskId, int processId, CancellationToken cancellationToken)
    {
        DateTimeOffset startedAt;
        try
        {
            using Process process = Process.GetProcessById(processId);
            startedAt = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
        {
            startedAt = DateTimeOffset.UtcNow;
        }

        await using IDocumentSession session = store.LightweightSession();
        session.Events.Append(runId, new InteractiveSessionStarted(
            runId, DomainId.New(), startedAt, processId, Environment.MachineName,
            SessionRoleName.For(DomainId.Short(taskId), SessionRoleName.Build)));
        await session.SaveChangesAsync(cancellationToken);
        return startedAt;
    }

    private static async Task<RunDetails> WaitForStateAsync(
        DocumentStore store, Guid runId, string state, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.Add(timeout ?? TimeSpan.FromSeconds(30));
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using IQuerySession query = store.QuerySession();
            RunDetails? details = await query.LoadAsync<RunDetails>(runId, cancellationToken);
            if (details?.State.Value == state)
            {
                return details;
            }

            await Task.Delay(250, cancellationToken);
        }

        await using IQuerySession final = store.QuerySession();
        RunDetails? reached = await final.LoadAsync<RunDetails>(runId, cancellationToken);
        throw new TimeoutException(
            $"Run {runId} never reached state {state}; it is {reached?.State.Value ?? "(no projection)"} "
            + $"(failure: {reached?.FailureReason ?? "none"}, park: {reached?.ParkedReason ?? "none"}).");
    }

    /// <summary>The task-projection equivalent of <see cref="WaitForStateAsync"/> — waits for the pre-flight monitor's own background completion to land on <see cref="TaskDetails"/> rather than <see cref="RunDetails"/>.</summary>
    private static async Task<TaskDetails> WaitForTaskStateAsync(
        DocumentStore store, Guid taskId, TaskState state, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.Add(timeout ?? TimeSpan.FromSeconds(30));
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using IQuerySession query = store.QuerySession();
            TaskDetails? details = await query.LoadAsync<TaskDetails>(taskId, cancellationToken);
            if (details?.State == state)
            {
                return details;
            }

            await Task.Delay(250, cancellationToken);
        }

        await using IQuerySession final = store.QuerySession();
        TaskDetails? reached = await final.LoadAsync<TaskDetails>(taskId, cancellationToken);
        throw new TimeoutException($"Task {taskId} never reached state {state}; it is {reached?.State}.");
    }

    /// <summary>
    /// Polls the run's own <c>RunActivity</c> until the tail has persisted a seen result line,
    /// rather than sleeping a fixed span and loading the document once: the line the tail is
    /// waiting on only appears after the scripted child's own shell has started, so what a caller
    /// actually wants to wait for is the flag, not a wall-clock span that happens to cover that
    /// startup on an unloaded host.
    /// </summary>
    private static async Task WaitForResultSeenAsync(
        DocumentStore store, Guid runId, CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using IQuerySession query = store.QuerySession();
            Hall9k.Domain.Features.Run.Documents.RunActivity? activity =
                await query.LoadAsync<Hall9k.Domain.Features.Run.Documents.RunActivity>(runId, cancellationToken);
            if (activity is { SawResult: true })
            {
                return;
            }

            await Task.Delay(100, cancellationToken);
        }

        throw new TimeoutException(
            $"Run {runId}'s tail never persisted a seen result line; its RunActivity document is "
            + "either missing entirely or still reports SawResult false.");
    }

    /// <summary>Whether the operating system still has a live process under this pid.</summary>
    private static bool ProcessIsRunning(int processId)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Polls the run's own stream, rather than its projected state, for at least
    /// <paramref name="count"/> events of type <typeparamref name="T"/> — a stable wait for a
    /// milestone that may not correspond to any single stable state (a resumed session's own
    /// completion, for instance, immediately hands off into whatever the pipeline does next).
    /// </summary>
    private static async Task WaitForEventCountAsync<T>(
        DocumentStore store, Guid runId, int count, CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using IQuerySession query = store.QuerySession();
            int actual = (await query.Events.FetchStreamAsync(runId, token: cancellationToken))
                .Count(e => e.Data is T);
            if (actual >= count)
            {
                return;
            }

            await Task.Delay(250, cancellationToken);
        }

        throw new TimeoutException($"Run {runId} never recorded {count} {typeof(T).Name} event(s).");
    }

    /// <summary>
    /// Polls a <see cref="ListLogger{T}"/> for a line matching <paramref name="predicate"/>,
    /// rather than reading <see cref="ListLogger{T}.Lines"/> exactly once: a caller that has
    /// just observed the projection's own committed state cannot assume every log line the
    /// same method call goes on to write has landed yet.
    /// </summary>
    private static async Task WaitForLogLineAsync<T>(
        ListLogger<T> logger, Func<string, bool> predicate, CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (logger.Lines.Any(predicate))
            {
                return;
            }

            await Task.Delay(100, cancellationToken);
        }

        throw new TimeoutException(
            $"No log line matched within the wait; lines were: {string.Join(" | ", logger.Lines)}");
    }

    private static RunSupervisor NewSupervisor(
        DocumentStore store, NodeContext node, IProcessManager? processManager = null, ILogger<RunSupervisor>? logger = null,
        IExecutor? executor = null, DaemonOptions? options = null, IHostStartClock? hostStartClock = null)
    {
        processManager ??= ProcessManagers.ForCurrentPlatform();
        options ??= new DaemonOptions();
        IOptions<DaemonOptions> resolvedOptions = Options.Create(options);
        IExecutor resolvedExecutor =
            executor ?? new ClaudeExecutor(NullLogger<ClaudeExecutor>.Instance, processManager, resolvedOptions, SessionContainment.Off);
        VerificationRunner verification = new(
            store, resolvedOptions, NullLogger<VerificationRunner>.Instance,
            new GitWorktreeManager(NullLogger<GitWorktreeManager>.Instance), resolvedExecutor, processManager);
        LaunchHoldEngine launchHold = new(store, NullLogger<LaunchHoldEngine>.Instance);
        // Every run this factory's ReviewEngine drives is a fresh, non-follow-up run, so its own
        // already-merged guard (RunAggregate.IsFollowUp) always returns before ever reaching
        // either dependency below — both exist solely to satisfy the constructor.
        NeverInvokedPullRequestInspector reviewInspector = new();
        CloseoutEngine unusedCloseout = new(
            store, node, new DaemonConnection("unused"), reviewInspector,
            new GitWorktreeManager(NullLogger<GitWorktreeManager>.Instance),
            new Hall9k.Daemon.Closeout.StackedParentWatch(
                new GitWorktreeManager(NullLogger<GitWorktreeManager>.Instance), new NoOpRemoteParentReader(),
                NullLogger<Hall9k.Daemon.Closeout.StackedParentWatch>.Instance),
            RecordingProcessRunner.NeverInvoked(), FakeJiraRequester.NeverInvoked(),
            resolvedOptions, NullLogger<CloseoutEngine>.Instance);
        ReviewEngine review = new(
            store, new ClaudeExecutor(NullLogger<ClaudeExecutor>.Instance, processManager, resolvedOptions, SessionContainment.Off), processManager, verification,
            resolvedOptions, NullLogger<ReviewEngine>.Instance,
            new GitWorktreeManager(NullLogger<GitWorktreeManager>.Instance), RecordingProcessRunner.NeverInvoked(),
            RecordingProcessRunner.NeverInvoked(),
            new Hall9k.Daemon.Closeout.StackedParentWatch(
                new GitWorktreeManager(NullLogger<GitWorktreeManager>.Instance), new NoOpRemoteParentReader(),
                NullLogger<Hall9k.Daemon.Closeout.StackedParentWatch>.Instance),
            launchHold, reviewInspector, unusedCloseout);
        PrReviewEngine prReview = new(
            store, new ClaudeExecutor(NullLogger<ClaudeExecutor>.Instance, processManager, resolvedOptions, SessionContainment.Off), processManager,
            new GitWorktreeManager(NullLogger<GitWorktreeManager>.Instance), launchHold,
            resolvedOptions, NullLogger<PrReviewEngine>.Instance);
        SpikeEngine spike = new(
            store, new ClaudeExecutor(NullLogger<ClaudeExecutor>.Instance, processManager, resolvedOptions, SessionContainment.Off), processManager,
            new GitWorktreeManager(NullLogger<GitWorktreeManager>.Instance), node,
            resolvedOptions, NullLogger<SpikeEngine>.Instance);
        PrimarySessionResumer primarySessionResumer = new(resolvedExecutor, resolvedOptions);
        return new RunSupervisor(store, node, processManager, verification, review, prReview, spike,
            new PullRequestOpener(store, NullLogger<PullRequestOpener>.Instance),
            primarySessionResumer, launchHold, hostStartClock ?? FakeHostStartClock.NeverRestarted(), resolvedOptions,
            logger ?? NullLogger<RunSupervisor>.Instance);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>
    /// This class's every test shares one reused node (<c>NodeBootstrapSeed.NewNodeAsync</c>'s
    /// own doc: bootstrap finds the one existing node row for this machine name rather than
    /// minting a fresh one), and the node-wide launch hold is genuinely node-scoped, durable
    /// state with no per-test discriminator that isolates it — unlike a task or run's own fresh
    /// id. A test that raises the hold and does not itself clear it (proving the raised shape is
    /// the point of some of them) would otherwise leak into whichever sibling xUnit's own
    /// test-case orderer schedules next. Runs after every test, pass or fail.
    /// </summary>
    public async Task DisposeAsync()
    {
        NodeContext node = await NodeBootstrapSeed.NewNodeAsync(postgres.Store, CancellationToken.None);
        await new LaunchHoldEngine(postgres.Store, NullLogger<LaunchHoldEngine>.Instance)
            .ClearIfActiveAsync(node.NodeId, CancellationToken.None);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HALL9K_CLAUDE_PATH", _previousClaudePath);
        _scopedHome.Dispose();

        foreach (string worktreePath in _createdWorktreePaths)
        {
            TemporaryTree.TryDelete(worktreePath);
        }
    }
}
