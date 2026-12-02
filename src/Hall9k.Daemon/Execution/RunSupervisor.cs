using Hall9k.Domain.Infrastructure.Storage;
using System.Collections.Concurrent;
using System.Text;
using Hall9k.Connectors.Prompts;
using Hall9k.Daemon.ClaudeAccounts;
using Hall9k.Daemon.ProcessManagement;
using Hall9k.Daemon.Review;
using Hall9k.Domain.Features.PrReviewPreflight;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Documents;
using Hall9k.Domain.Features.Run.Events;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Documents;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Features.Tasks.Projections;
using Hall9k.Domain.Shared.ValueObjects;
using JasperFx.Events;
using Marten;
using Marten.Events;
using Marten.Linq.MatchesSql;
using Microsoft.Extensions.Options;

namespace Hall9k.Daemon.Execution;

/// <summary>
/// What startup adoption found: runs picked back up (reattached, pipeline-resumed, or
/// park-refreshed) versus runs whose agent died without a result while the daemon was
/// down. Feeds the catch-up report (Decisions Log #31).
/// </summary>
public sealed record OrphanAdoption(int RunsAdopted, int RunsFailed);

/// <summary>
/// Owns every live run: tails its stream file (cursor persisted in RunActivity, so a
/// restarted daemon resumes where it left off), detects the terminal result event, and
/// adopts orphans at startup — reattach before declaring anything dead (log #7).
/// </summary>
public sealed class RunSupervisor(
    IDocumentStore store,
    NodeContext node,
    IProcessManager processManager,
    VerificationRunner verification,
    ReviewEngine review,
    PrReviewEngine prReview,
    SpikeEngine spike,
    PullRequestOpener pullRequests,
    PrimarySessionResumer primarySessionResumer,
    LaunchHoldEngine launchHold,
    IHostStartClock hostStartClock,
    IOptions<DaemonOptions> options,
    ILogger<RunSupervisor> logger)
{
    private static readonly TimeSpan TailInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DeadProcessGrace = TimeSpan.FromSeconds(5);

    private readonly DaemonOptions _options = options.Value;

    /// <summary>
    /// This run's very first gate pass, before any review cycle has dispatched — not a
    /// review-loop fix cycle (task: a fix cycle's verification gate), so there is no reviewed
    /// cycle head to scope a fix's commits against and it always runs at full scope.
    /// </summary>
    private const string InitialVerificationScopeReason = "initial verification: no review cycle has run yet";

    private readonly ConcurrentDictionary<Guid, Task> _monitors = new();

    /// <summary>
    /// How many consecutive times <see cref="ResumeLaunchHeldRunAsync"/>'s own resumed spawn has
    /// failed for a given run, in-memory only (task: a session that exits at once with no work
    /// done is treated as the node failing to launch sessions) — a run left <c>LaunchHeld</c> with
    /// its own <c>LaunchHeldAt</c> untouched keeps winning <see cref="LaunchHoldEngine.OldestHeldRunAsync"/>'s
    /// oldest-first sort forever (that method's own doc names the identical shape for an open
    /// review lap and skips it; a spawn failure has no such skip), so nothing else this node holds
    /// is ever probed again and the dispatcher's claim gate stays shut for good (independent
    /// pre-PR review, cycle 1, adversarial lens). Reset on a restart deliberately — a fresh daemon
    /// gives a run's own environment (a since-fixed worktree, for one) a clean slate rather than
    /// carrying a stale count across a restart that may have already fixed the underlying cause.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, int> _launchHeldSpawnFailures = new();

    /// <summary>
    /// A handful of consecutive spawn failures is enough to tell "this run's own environment is
    /// broken" (a removed worktree, for one) apart from ordinary transient contention, without
    /// waiting so long that the wedge <see cref="_launchHeldSpawnFailures"/> exists to close sits
    /// open for hours first.
    /// </summary>
    private const int MaxLaunchHeldSpawnFailures = 5;

    /// <summary>
    /// How many times in a row each run's monitor has crashed, with the last crash's exception
    /// message. A run has an entry only while its streak is unbroken: a monitor that completes a
    /// full poll, or ends without crashing, removes it, so transient crashes hours apart never add
    /// up to the limit. <see cref="ReattachUnmonitoredRunsAsync"/> drops the entry of a run that is
    /// no longer Running. In memory only, like <see cref="_launchHeldSpawnFailures"/>, so a restart
    /// starts every count over.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, MonitorCrashes> _monitorCrashes = new();

    /// <summary>
    /// The crashes in a row after which <see cref="ReattachUnmonitoredRunsAsync"/> fails a run
    /// instead of re-attaching it, so a monitor that crashes on every attempt cannot loop forever.
    /// </summary>
    internal const int MaxMonitorCrashes = 3;

    private sealed record MonitorCrashes(int Count, string LastMessage);

    /// <summary>
    /// Bounds the reread-and-redecide retry <see cref="CompletePreflightAsync"/> and
    /// <see cref="AbandonPreflightAsync"/> both take on a concurrency conflict against
    /// <see cref="RunLauncher"/>'s own <c>PrReviewPreflightReclaimed</c> append (independent
    /// pre-PR review, cycle 1, adversarial lens, RunSupervisor.cs:284): a handful of attempts is
    /// enough to ride out genuine contention on this one stream, the same bound
    /// <see cref="LaunchHoldEngine"/>'s own <c>MaxConcurrentAppendAttempts</c> uses for the
    /// identical shape.
    /// </summary>
    private const int MaxPreflightTerminalRetries = 5;

    /// <summary>
    /// The wait <see cref="RetryBuildSessionAsync"/> takes between recording the in-place error
    /// retry and its own post-wait hold check — real <see cref="Task.Delay(TimeSpan, CancellationToken)"/>
    /// for every daemon, and the one seam a test has to pin exactly when that check runs without
    /// racing a concurrent hold-raise against real elapsed time (RunSupervisorTests:
    /// A_hold_raised_during_the_primary_sessions_retry_backoff_holds_it_instead_of_resuming —
    /// that race, lost under three concurrent test gates, is what let a retry it should have held
    /// resume for real and reach ReviewEngine's own conformance lens against this test class's
    /// deliberately broken Claude binary path, task 27cdde8e run 01a0aa6d). Never set outside a
    /// test.
    /// </summary>
    internal Func<TimeSpan, CancellationToken, Task> RetryBackoffDelay { get; set; } = Task.Delay;

    public int ActiveCount => _monitors.Count;

    internal bool IsMonitoring(Guid runId) => _monitors.ContainsKey(runId);

    /// <summary>
    /// The chokepoint for this whole chain (backlog 51 cycle 6): <paramref name="runDirectory"/>
    /// is resolved exactly once, here, and the resolved value is what <see cref="MonitorAsync"/>,
    /// <see cref="CompleteRunAsync"/>, <see cref="CaptureHandoffAsync"/> and
    /// <see cref="ReadStandardErrorTail"/> all actually use — none of them re-resolves on its
    /// own. A caller may pass the value <c>RunDispatched</c> recorded once at dispatch (stale for
    /// a resumed or adopted run whose task has since crossed the <c>tasks/_archive/</c> boundary)
    /// without thinking about it, exactly like every other reader documented in
    /// <see cref="Hall9k.Domain.Infrastructure.Storage.RunPaths.ResolveCurrentDirectory"/>'s own
    /// doc comment and PLAN.md §16 #84.
    /// </summary>
    /// <param name="isDeliberateHeadlessStart">
    /// True only for a run <see cref="AdoptDeliberateHeadlessStartsAsync"/> is picking up (task: a
    /// do-now session launched by h9k task start is caught within seconds) — every other caller
    /// leaves this at its default false, which keeps the daemon's own ordinary dispatch path
    /// (<see cref="RunLauncher"/>, and every other <see cref="StartMonitoring"/> caller in this
    /// file) byte-for-byte unchanged: <see cref="MonitorAsync"/> only branches on it at the two
    /// points below where the two shapes actually diverge.
    /// </param>
    /// <returns>
    /// Whether a monitor was started. False when the run already has one: the slot is reserved
    /// before the monitor task starts, so a second request (the re-attach sweep racing a budget
    /// retry, a launch-hold resume or an auto-pr-review launch) never puts two monitors on one process.
    /// </returns>
    public bool StartMonitoring(
        Guid runId, string runDirectory, Guid taskId, int processId, DateTimeOffset processStartedAt,
        CancellationToken cancellationToken, bool isDeliberateHeadlessStart = false)
    {
        Task<Task> monitor = CreateMonitor(
            runId, runDirectory, taskId, processId, processStartedAt, cancellationToken, isDeliberateHeadlessStart);
        if (!_monitors.TryAdd(runId, monitor.Unwrap()))
        {
            return false;
        }

        monitor.Start(TaskScheduler.Default);
        return true;
    }

    /// <summary>
    /// Builds a run's monitor unstarted, so a caller can put it in its <see cref="_monitors"/> slot
    /// before it runs: <see cref="StartMonitoring"/> by reserving the slot with it, and
    /// <see cref="ReattachUnmonitoredRunsAsync"/> by replacing the placeholder it already holds.
    /// </summary>
    private Task<Task> CreateMonitor(
        Guid runId, string runDirectory, Guid taskId, int processId, DateTimeOffset processStartedAt,
        CancellationToken cancellationToken, bool isDeliberateHeadlessStart = false)
    {
        string resolvedRunDirectory = RunPaths.ResolveCurrentDirectory(runDirectory);
        return new Task<Task>(
            () => HoldOnAccountRefusalAsync(
                runId,
                () => MonitorAsync(
                    runId, resolvedRunDirectory, taskId, processId, processStartedAt, cancellationToken,
                    isDeliberateHeadlessStart),
                cancellationToken));
    }

    /// <summary>
    /// Holds the run when a session spawned for it after the primary one (a verify or final pass, a
    /// recovery session, or anything the review loop starts) was refused for the run's Claude Code
    /// account and the refusal reached this far: held, never failed, and resumed by the account monitor.
    /// </summary>
    private async Task HoldOnAccountRefusalAsync(Guid runId, Func<Task> work, CancellationToken cancellationToken)
    {
        try
        {
            await work();
        }
        catch (ClaudeAccountRefusedException refusal)
        {
            logger.LogWarning("Run {RunId} held: its Claude Code account was refused: {Reason}", runId, refusal.Message);
            await ClaudeAccountHolds.HoldRunAsync(store, runId, refusal, primarySession: false, cancellationToken);
        }
    }

    /// <summary>
    /// Reserves this pre-flight's own <see cref="_monitors"/> slot BEFORE its own
    /// <see cref="PrReviewPreflightDispatched"/> even commits, not after (independent pre-PR
    /// review, cycle 1, adversarial lens): <see cref="ResumeStrandedPreflightsAsync"/> runs
    /// concurrently, off the dispatch loop, and excludes anything already in
    /// <see cref="_monitors"/> from its own "no process recorded, so this must be dead" read.
    /// Reserving only after that commit returned left a window in which the row was already
    /// visible to that sweep's own query but not yet excluded — landing in exactly that gap, the
    /// sweep saw no <see cref="PrReviewPreflightDetails.ProcessId"/> and no monitor either, and
    /// abandoned a row a session was actively being started for, requeuing the task out from under
    /// the spawn in progress and letting the dispatch loop reclaim it into a second, duplicate
    /// pre-flight (independent pre-PR review, cycle 3, both lenses). Reserving first, before the
    /// row can ever become visible, closes that window outright rather than merely narrowing it.
    /// <see cref="StartPreflightMonitoring"/> (spawn succeeded) and <see cref="ReleasePreflightSpawnReservation"/>
    /// (spawn failed) both resolve this same reservation rather than adding a second one.
    /// </summary>
    public void ReservePreflightSpawn(Guid preflightRunId) => _monitors.TryAdd(preflightRunId, Task.CompletedTask);

    /// <summary>
    /// Releases a <see cref="ReservePreflightSpawn"/> reservation when the spawn it was held for
    /// never happened — <see cref="RunLauncher.DispatchPrReviewPreflightAsync"/>'s own catch for a
    /// spawn failure, which already appends <see cref="PrReviewPreflightAbandoned"/> directly to
    /// the pre-flight's own stream. Without this, every failed spawn would leave its reservation in
    /// <see cref="_monitors"/> forever — harmless to <see cref="ResumeStrandedPreflightsAsync"/>'s
    /// own query, which already excludes an abandoned row by <see cref="PrReviewPreflightDetails.AbandonedAt"/>,
    /// but an unbounded leak of dictionary entries over the node's own lifetime otherwise.
    /// </summary>
    public void ReleasePreflightSpawnReservation(Guid preflightRunId) => _monitors.TryRemove(preflightRunId, out _);

    /// <summary>
    /// Fires the pull-request review pre-flight's own monitor (idea 6be68ee2, finding 1, phase
    /// one) — <see cref="RunLauncher"/> calls this right after spawning the pre-flight and returns
    /// at once, without cutting a worktree or waiting on the session: the dispatch loop that
    /// called it must not stall behind a session it does not need to wait on
    /// (<c>DispatchLoop</c>'s own claim and lease sweeps run every cycle, not once per task). The
    /// same <see cref="_monitors"/> dictionary <see cref="StartMonitoring"/> uses, keyed by the
    /// pre-flight's own stream id rather than an ordinary run's — the two id spaces never collide,
    /// since both are freshly minted <c>DomainId.New()</c> values. Always overwrites rather than
    /// <c>TryAdd</c>ing: the successful-spawn caller already holds this slot from
    /// <see cref="ReservePreflightSpawn"/>, and the restart-adoption caller in
    /// <see cref="ResumeStrandedPreflightsAsync"/> only ever reaches here for a row its own query
    /// just proved is not in <see cref="_monitors"/> yet. A bare <c>TryAdd</c> here previously left
    /// the reservation in place and started the real monitor task regardless of whether the add
    /// succeeded — <c>Task.Run</c> schedules before <c>TryAdd</c> is even evaluated — so a row this
    /// sweep raced into after the reservation already ran through this method would spawn a second,
    /// untracked <see cref="MonitorPreflightAsync"/> that no one could ever cancel or deduplicate
    /// against (independent pre-PR review, cycle 3, adversarial lens).
    /// </summary>
    public void StartPreflightMonitoring(
        Guid preflightRunId, Guid taskId, int processId, DateTimeOffset processStartedAt,
        CancellationToken cancellationToken)
    {
        _monitors[preflightRunId] = Task.Run(
            () => MonitorPreflightAsync(preflightRunId, taskId, processId, processStartedAt, cancellationToken),
            cancellationToken);
    }

    private async Task MonitorPreflightAsync(
        Guid preflightRunId, Guid taskId, int processId, DateTimeOffset processStartedAt,
        CancellationToken cancellationToken)
    {
        try
        {
            string runDirectory = RunPaths.GlobalDirectory(preflightRunId);
            AgentResult? result = null;
            bool timedOut = false;
            using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(_options.SecurityPreflightTimeout);
            try
            {
                result = (await SessionResultWaiter.WaitAsync(
                    RunPaths.StreamFile(runDirectory), processId, processStartedAt, processManager, onOutput: null,
                    budget.Token)).Result;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(
                    "Task {TaskId}: the pull-request review pre-flight exceeded {Timeout} — terminating it",
                    taskId, _options.SecurityPreflightTimeout);
                try
                {
                    processManager.Terminate(processId, processStartedAt);
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Task {TaskId}: could not terminate the timed-out pre-flight", taskId);
                }

                timedOut = true;
            }

            // Budget exhaustion and a launch failure are both non-fatal and redispatchable, the
            // identical shape PrReviewEngine's own AwaitFollowOnSessionAsync gives its own
            // follow-on sessions (idea 6be68ee2, finding 1's own acceptance criterion) — never
            // read as an unsafe verdict, since no real verdict was ever reached.
            bool budgetExhausted = result is { IsError: true }
                && BudgetExhaustionParser.IsBudgetExhausted(result.Summary);
            bool launchFailure = result is { IsError: true }
                && LaunchFailureClassifier.IsLaunchFailure(result, _options.LaunchFailureMaxDuration);
            bool abandon = timedOut || result is null || budgetExhausted || launchFailure;

            if (abandon)
            {
                if (budgetExhausted || launchFailure)
                {
                    // Mirrors PrReviewEngine.AwaitFollowOnSessionAsync's own identical branch for
                    // its follow-on sessions: without this, the abandon-and-requeue below was
                    // reclaimed by this node's own dispatch loop every PollInterval, spawning a
                    // fresh gh fetch and a fresh pre-flight session into the same usage limit or
                    // the same broken launch every few seconds until an operator fixed it by hand
                    // (independent pre-PR review, cycle 1, both lenses). Raising or joining the
                    // node-wide hold here shuts DispatchEngine's own claim gate for every queued
                    // task on this node, not only this one, until a probe finds the node can
                    // launch again.
                    string observedMessage = result?.Summary ?? "the pre-flight exceeded its own timeout without a result";
                    // A launch failure under a bound account is that account's to answer for: a failing
                    // re-check refuses it (so the dispatcher claims none of its work) and the node-wide
                    // hold stays down; the abandon-and-requeue below then waits on the account instead.
                    if (!launchFailure
                        || await launchHold.RefusedPreflightAccountOnLaunchFailureAsync(preflightRunId, cancellationToken) is null)
                    {
                        await launchHold.RaiseOrJoinAsync(node.NodeId, preflightRunId, observedMessage, cancellationToken);
                    }
                }

                await AbandonPreflightAsync(preflightRunId, taskId, cancellationToken);
                return;
            }

            PrReviewPreflightVerdict verdict = PrReviewPreflightVerdictParser.Parse(result!.Summary);
            await CompletePreflightAsync(preflightRunId, taskId, verdict, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The daemon is stopping — the row stays incomplete, and ResumeStrandedPreflightsAsync
            // either reattaches or abandons it once this node starts back up, never silently
            // skipping it (idea 6be68ee2, finding 1's own acceptance criterion).
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception, "Task {TaskId}: the pull-request review pre-flight could not be seen through to a verdict",
                taskId);
        }
        finally
        {
            _monitors.TryRemove(preflightRunId, out _);
        }
    }

    /// <summary>
    /// A pre-flight reached a real parse (idea 6be68ee2, finding 1, phase one): records the
    /// verdict on the pre-flight's own stream, then either releases the task (safe — the next
    /// claim finds this verdict and cuts the worktree) or parks it as needs-you (unsafe, including
    /// an unparseable marker, which is unsafe by construction) — nothing is checked out either
    /// way. Guarded on the task still being <see cref="TaskState.Claimed"/> under the SAME claim
    /// this pre-flight was dispatched to gate (independent pre-PR review, cycle 5, adversarial
    /// lens, RunSupervisor.cs:275): a human could have abandoned it while the pre-flight ran, in
    /// which case there is nothing left here to requeue or park and the recorded verdict alone is
    /// enough for the next dispatch to read — and a pre-flight that outlives its own claim (a long
    /// daemon restart gave the lease sweep time to requeue it, or a human released it) must never
    /// requeue or park a task whose live claim now belongs to a later dispatch, possibly one
    /// already mid-review under a fresh, already-safe verdict of its own.
    /// <para>
    /// The terminal append is fenced to the stream version read alongside <c>DispatchingRunId</c>,
    /// and a version conflict rereads everything from scratch rather than trusting either read
    /// (independent pre-PR review, cycle 1, adversarial lens, RunSupervisor.cs:284):
    /// <see cref="RunLauncher"/>'s own gate can retarget <c>DispatchingRunId</c> with
    /// <c>PrReviewPreflightReclaimed</c> at any point up to its own commit, and an unfenced append
    /// here could either clobber that retarget or, reading it a moment too early, permanently miss
    /// the reclaim and decide "nothing to release or park" against a run this task has already
    /// moved past — wedging the task Claimed with a verdict recorded but nothing left to act on
    /// it. Retrying against fresh data resolves both directions: whichever side's commit lands
    /// second finds the row already changed and redecides against what actually landed instead of
    /// what it read.
    /// </para>
    /// </summary>
    private async Task CompletePreflightAsync(
        Guid preflightRunId, Guid taskId, PrReviewPreflightVerdict verdict, CancellationToken cancellationToken,
        int attempt = 0)
    {
        await using IDocumentSession session = store.LightweightSession();

        PrReviewPreflightDetails? preflight = await session.LoadAsync<PrReviewPreflightDetails>(
            preflightRunId, cancellationToken);
        StreamState? preflightFence = await session.Events.FetchStreamStateAsync(preflightRunId, cancellationToken);
        if (preflightFence is null)
        {
            return;
        }

        session.Events.Append(
            preflightRunId, expectedVersion: preflightFence.Version + 1, new PrReviewPreflightCompleted(
                preflightRunId, verdict.Safe, verdict.Verdict, verdict.Reason, DateTimeOffset.UtcNow));

        TaskAggregate? task = await session.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cancellationToken);
        bool released;
        if (task is null || task.State != TaskState.Claimed || task.CurrentRunId != preflight?.DispatchingRunId)
        {
            released = false;
            logger.LogInformation(
                "Task {TaskId}: the pull-request review pre-flight finished ({Verdict}) but the task is no "
                + "longer claimed under the run this pre-flight was dispatched for — nothing to release or "
                + "park", taskId, verdict.Safe ? "safe" : "unsafe");
        }
        else
        {
            released = true;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (verdict.Safe)
            {
                // A pre-flight dispatched to gate a mention follow-up's own checkout releases the
                // task through its own requeue reason, so the next claim answers the mentioning
                // comment (RunLauncher.LaunchAsync's own PendingMentionFollowUpAfterPreflight branch)
                // instead of running an ordinary full review (independent pre-PR review, cycle 1, both
                // lenses).
                RequeueReason reason = preflight?.IsMentionFollowUp == true
                    ? RequeueReason.PrReviewPreflightSafeMentionFollowUp
                    : RequeueReason.PrReviewPreflightSafe;
                session.Events.Append(taskId, TaskDecider.Requeue(task, reason, now));
            }
            else
            {
                session.Events.Append(taskId, TaskDecider.ParkPrReviewPreflight(
                    task, preflight?.Surfaces ?? [], preflight?.HeadRefOid ?? string.Empty, verdict.Verdict,
                    verdict.Reason, now, preflight?.IsMentionFollowUp == true));
            }

            session.Delete<TaskLease>(taskId);
        }

        try
        {
            await session.SaveChangesAsync(cancellationToken);
        }
        catch (EventStreamUnexpectedMaxEventIdException) when (attempt < MaxPreflightTerminalRetries)
        {
            logger.LogDebug(
                "Task {TaskId}: the pull-request review pre-flight's own verdict commit lost a race with a "
                + "concurrent reclaim — rereading and retrying (attempt {Attempt})", taskId, attempt + 1);
            await CompletePreflightAsync(preflightRunId, taskId, verdict, cancellationToken, attempt + 1);
            return;
        }

        if (released)
        {
            logger.LogInformation(
                "Task {TaskId}: pull-request review pre-flight {Outcome}", taskId, verdict.Safe ? "safe" : "unsafe");
        }
    }

    /// <summary>
    /// A pre-flight never reached a real verdict — a timeout, a budget exhaustion, a launch
    /// failure, or (from <see cref="ResumeStrandedPreflightsAsync"/>) a daemon restart that found
    /// the process dead. Requeues the task so a fresh pre-flight is dispatched on the next claim,
    /// exactly the redispatch (never a park) the acceptance criterion gives budget exhaustion and
    /// a launch hold. <see cref="PrReviewPreflightAbandoned"/> is appended to the pre-flight's own
    /// stream alongside the requeue, so the row stays permanently incomplete AND permanently
    /// marked as abandoned — <c>RunLauncher.EnsurePrReviewPreflightSafeAsync</c> reads the marker
    /// to tell this row apart from one still genuinely in flight, and this method's own caller in
    /// <see cref="ResumeStrandedPreflightsAsync"/> excludes an already-abandoned row from its own
    /// query, so a row already marked here is never re-abandoned (independent pre-PR review, cycle
    /// 1, both lenses: without either half of this, a fresh pre-flight was never actually
    /// dispatched again, and this same row was requeued in an unbroken loop instead). Also guarded
    /// on the task's live claim still being the one this pre-flight was dispatched for
    /// (independent pre-PR review, cycle 5, adversarial lens, RunSupervisor.cs:275): an abandon
    /// this stale reaching the task at all means a later dispatch has already reclaimed it —
    /// possibly into a live review under its own, unrelated verdict — and this row's own timeout
    /// has nothing left here to requeue.
    /// <para>
    /// Fenced and retried on a concurrency conflict the same way <see cref="CompletePreflightAsync"/>
    /// is (independent pre-PR review, cycle 1, adversarial lens, RunSupervisor.cs:284): the
    /// abandon can race <see cref="RunLauncher"/>'s own <c>PrReviewPreflightReclaimed</c> append
    /// exactly as a completion can, and an unfenced append here is the identical trap.
    /// </para>
    /// </summary>
    internal async Task AbandonPreflightAsync(
        Guid preflightRunId, Guid taskId, CancellationToken cancellationToken, int attempt = 0)
    {
        await using IDocumentSession session = store.LightweightSession();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        // The retry reason must match whether this abandoned row was gating a mention follow-up's
        // own checkout: a bare PrReviewPreflightRetry here cleared PendingMentionFollowUpAfterPreflight
        // the same way an ordinary safe verdict does, so the next claim ran an unrequested full
        // review through LaunchAsync's own isPrReview branch instead of retrying the follow-up
        // through LaunchPrReviewMentionFollowUpAsync — and since ObservedReviewMention dedups the
        // mentioning comment permanently, that follow-up was lost for good (independent pre-PR
        // review, cycle 3, conformance lens).
        PrReviewPreflightDetails? preflight = await session.LoadAsync<PrReviewPreflightDetails>(
            preflightRunId, cancellationToken);
        StreamState? preflightFence = await session.Events.FetchStreamStateAsync(preflightRunId, cancellationToken);
        if (preflightFence is null)
        {
            return;
        }

        session.Events.Append(
            preflightRunId, expectedVersion: preflightFence.Version + 1,
            new PrReviewPreflightAbandoned(preflightRunId, now));

        TaskAggregate? task = await session.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cancellationToken);
        bool requeued;
        if (task is null || task.State != TaskState.Claimed || task.CurrentRunId != preflight?.DispatchingRunId)
        {
            requeued = false;
            logger.LogInformation(
                "Task {TaskId}: the pull-request review pre-flight {PreflightRunId} never reached a verdict, but "
                + "the task is no longer claimed under the run it was dispatched for — nothing to requeue",
                taskId, preflightRunId);
        }
        else
        {
            requeued = true;
            RequeueReason reason = preflight?.IsMentionFollowUp == true
                ? RequeueReason.PrReviewPreflightRetryMentionFollowUp
                : RequeueReason.PrReviewPreflightRetry;
            session.Events.Append(taskId, TaskDecider.Requeue(task, reason, now));
            session.Delete<TaskLease>(taskId);
        }

        try
        {
            await session.SaveChangesAsync(cancellationToken);
        }
        catch (EventStreamUnexpectedMaxEventIdException) when (attempt < MaxPreflightTerminalRetries)
        {
            logger.LogDebug(
                "Task {TaskId}: the pull-request review pre-flight's own abandon commit lost a race with a "
                + "concurrent reclaim — rereading and retrying (attempt {Attempt})", taskId, attempt + 1);
            await AbandonPreflightAsync(preflightRunId, taskId, cancellationToken, attempt + 1);
            return;
        }

        if (requeued)
        {
            logger.LogInformation(
                "Task {TaskId}: pull-request review pre-flight {PreflightRunId} never reached a verdict — requeued "
                + "for a fresh one", taskId, preflightRunId);
        }
    }

    /// <summary>
    /// The pre-flight's own sibling to <see cref="ResumeStrandedPipelinesAsync"/> (idea 6be68ee2,
    /// finding 1's own acceptance criterion: "a daemon restart mid-pre-flight re-runs or adopts
    /// it, never skips it") — called every dispatch loop cycle, the identical "detached spawn,
    /// independent sweep notices completion via projection state" shape, never inline on the call
    /// stack that spawned the pre-flight. A pre-flight still alive is reattached (tailing its own
    /// stream file is idempotent — nothing here consumes or mutates it); one whose process died is
    /// abandoned, so the task's next claim dispatches a fresh one instead of waiting on a process
    /// that no longer exists. A pre-flight this node's own <c>RunLauncher.DispatchPrReviewPreflightAsync</c>
    /// is still actively spawning is neither of those — its <see cref="ReservePreflightSpawn"/>
    /// reservation keeps it out of the <c>incomplete.Where</c> filter below for the entire spawn
    /// window, so this sweep never mistakes a session still starting for one whose process never
    /// existed (independent pre-PR review, cycle 3, both lenses).
    /// </summary>
    public async Task ResumeStrandedPreflightsAsync(CancellationToken cancellationToken)
    {
        Guid nodeId = node.NodeId;
        IReadOnlyList<PrReviewPreflightDetails> incomplete;
        await using (IQuerySession query = store.QuerySession())
        {
            incomplete = await query.Query<PrReviewPreflightDetails>()
                .Where(preflight => preflight.NodeId == nodeId && preflight.CompletedAt == null
                    && preflight.AbandonedAt == null)
                .ToListAsync(cancellationToken);
        }

        foreach (PrReviewPreflightDetails preflight in incomplete.Where(preflight => !_monitors.ContainsKey(preflight.Id)))
        {
            if (preflight.ProcessId is { } processId && preflight.ProcessStartedAt is { } processStartedAt
                && processManager.IsAlive(processId, processStartedAt))
            {
                logger.LogInformation(
                    "Task {TaskId}: reattaching to the pull-request review pre-flight {PreflightRunId} found "
                    + "still running at startup", preflight.TaskId, preflight.Id);
                StartPreflightMonitoring(preflight.Id, preflight.TaskId, processId, processStartedAt, cancellationToken);
            }
            else
            {
                logger.LogInformation(
                    "Task {TaskId}: the pull-request review pre-flight {PreflightRunId} never recorded a "
                    + "process, or that process is gone — requeuing for a fresh one", preflight.TaskId, preflight.Id);
                await AbandonPreflightAsync(preflight.Id, preflight.TaskId, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Re-enters the review loop for a run whose budget park caught a review pass or the fix
    /// session rather than the primary agent session (backlog 40). <c>TokenBudgetRetryEngine</c>
    /// calls this instead of resuming the primary session: <c>RunAggregate.Apply(RunBudgetExhausted)</c>
    /// already cleared the exhausted leg, so re-entering here is the same "pick the phase back
    /// up" adoption already uses for a run stranded UnderReview — the loop redispatches
    /// whatever the park left missing.
    /// </summary>
    public void ResumeReviewLoop(RunDetails run, CancellationToken cancellationToken) =>
        ResumePipeline(run, cancellationToken);

    /// <summary>
    /// <see cref="LaunchHoldMonitor"/>'s own re-entry point for a run the node-wide launch hold
    /// is holding (task: a session that exits at once with no work done is treated as the node
    /// failing to launch sessions) — whether this is the probe relaunching the oldest one, or the
    /// sweep resuming every other one once the hold clears. Deliberately the same two branches
    /// <c>TokenBudgetRetryEngine.RetryOneAsync</c> already draws for a budget
    /// park, and the SAME re-entry methods an ordinary in-place session-error retry already uses
    /// — <see cref="ResumeReviewLoop"/> for a review pass, the fix session, or rebase recovery
    /// (<see cref="RunAggregate.Apply(RunLaunchHeld)"/> already cleared the held leg, so
    /// there is no process left to resume, only the phase to redispatch fresh), and
    /// <see cref="ResumeBuildSessionErrorRetryAsync"/>'s own guard-and-spawn for the primary
    /// session — never a third copy of either dispatch path. Returns whether a resume attempt was
    /// actually made; a run whose claim moved on, or whose worktree a human reviewer is reading
    /// (<c>h9k pr review</c>), is left held for the caller to skip over rather than resumed.
    /// </summary>
    public async Task<bool> ResumeLaunchHeldRunAsync(RunDetails run, CancellationToken cancellationToken)
    {
        if (_monitors.ContainsKey(run.Id))
        {
            // Already being resumed: LaunchHoldMonitor's own inactive-branch sweep re-reads every
            // held run each PollInterval, and a run stays LaunchHeld in RunDetails until the
            // pipeline THIS resume already started appends the event that finally moves it off —
            // which, for a mid-review or mid-pr-review-conformance resume, can easily outlast one
            // poll tick (a repository-lock-gated git fetch, for one). Without this guard, the next
            // tick calls back in and starts a second, untracked pipeline over the same run and
            // worktree before the first one's own ResumePipeline even records itself in _monitors
            // (independent pre-PR review, cycle 3, adversarial lens) — ResumeStrandedPipelinesAsync
            // and the crash-recovery top-up already de-duplicate the identical way before calling
            // into ResumePipeline/StartMonitoring; this is that same de-duplication, applied here.
            return false;
        }

        await using IQuerySession query = store.QuerySession();
        TaskDetails? task = await query.LoadAsync<TaskDetails>(run.TaskId, cancellationToken);
        if (task is null || task.State != TaskState.Claimed || task.CurrentRunId != run.Id)
        {
            // The claim moved on while this run sat held (an abandon, a lease-expiry
            // requeue-and-reclaim, or any other release) — retired explicitly rather than left
            // LaunchHeld, the identical guard ResumeBuildSessionErrorRetryAsync already applies
            // for this exact shape (independent pre-PR review, cycle 1, both lenses): a bare
            // return would otherwise leave this run LaunchHeld forever, and since
            // OldestHeldRunAsync sorts by LaunchHeldAt — which nothing here ever touches again —
            // this run would keep winning that sort and starve every other held run's own probe,
            // wedging the node-wide hold open for good.
            await RetireStaleAdoptionCandidateAsync(run, cancellationToken);
            return false;
        }

        if (task.ReviewLapOpen && task.ReviewLapRunId == run.Id)
        {
            // Mirrors TokenBudgetRetryEngine.IsUnderOpenReviewLap: a human reviewer's own review
            // lap (h9k pr review) is attached to this held run and reuses its checkout — resuming
            // the automated pipeline here would put a second session in the checkout the reviewer
            // is reading. Left held; the next probe or clear-sweep tries again.
            logger.LogInformation(
                "Run {RunId} is launch-held under task {TaskId}'s open review lap — not resumed; a reviewer is reading in that checkout",
                run.Id, run.TaskId);
            return false;
        }

        RunAggregate? aggregate = await query.Events.AggregateStreamAsync<RunAggregate>(run.Id, token: cancellationToken);
        if (aggregate is null)
        {
            return false;
        }

        // A run its account's refusal held past its primary session goes back to where it was held: the
        // gates for one held while verifying, the review loop (or the pr-review or spike loop) otherwise.
        // RunAccountHoldResumed is recorded first, so the run counts against the node's ceiling again (in
        // RunListItem and RunDetails both) for the whole resumed stage, not only once its own first event lands.
        if (run.AccountHeldConnectionId is { } heldConnectionId
            && run.AccountHeldFromState is { } heldFrom
            && (heldFrom == RunState.Verifying || heldFrom == RunState.UnderReview))
        {
            await using (IDocumentSession session = store.LightweightSession())
            {
                session.Events.Append(
                    run.Id, new RunAccountHoldResumed(run.Id, heldConnectionId, heldFrom, DateTimeOffset.UtcNow));
                await session.SaveChangesAsync(cancellationToken);
            }

            run.State = heldFrom;
            ResumePipeline(run, cancellationToken);
            logger.LogInformation("Run {RunId}: account hold resumed from {State}", run.Id, heldFrom.Value);
            return true;
        }

        if (aggregate.ReviewPhase != ReviewPhase.None
            || (task.Type == TaskType.PrReview && aggregate.PrReviewConformanceLaunchHeld))
        {
            // The pr-review task's own loop never touches ReviewPhase (PrReviewEngine's class doc
            // comment explains why), so the second clause is its equivalent of the first: the hold
            // caught the conformance lens, not the primary adversarial session, and there is no
            // process left to "--resume" — PrReviewEngine.ReviewAsync redispatches it fresh, the
            // same routing TokenBudgetRetryEngine.RetryOneAsync already gives its own identical
            // budget-exhaustion case.
            ResumeReviewLoop(run, cancellationToken);
            logger.LogInformation("Run {RunId}: launch hold resumed mid-review — resuming the review loop", run.Id);
            return true;
        }

        (BuildSessionRetryOutcome outcome, int processId, DateTimeOffset processStartedAt) =
            await ResumeBuildSessionErrorRetryAsync(run.Id, run.TaskId, cancellationToken);
        switch (outcome)
        {
            case BuildSessionRetryOutcome.Resumed:
                _launchHeldSpawnFailures.TryRemove(run.Id, out _);
                StartMonitoring(run.Id, run.RunDirectory, run.TaskId, processId, processStartedAt, cancellationToken);
                logger.LogInformation("Run {RunId}: launch hold resumed (pid {ProcessId})", run.Id, processId);
                return true;
            case BuildSessionRetryOutcome.ClaimMovedOn:
                _launchHeldSpawnFailures.TryRemove(run.Id, out _);
                return false;
            case BuildSessionRetryOutcome.Held:
                // Its account was refused, so the run is held for that account instead (RunAccountHeld)
                // and the account monitor resumes it; this is no spawn failure of the run's own.
                _launchHeldSpawnFailures.TryRemove(run.Id, out _);
                return false;
            case BuildSessionRetryOutcome.SpawnFailed:
            default:
                // Left held rather than failed on an ordinary attempt, unlike an ordinary
                // session-error retry's own SpawnFailed handling: the whole point of this feature
                // is that launch trouble never fails a run, and the next probe tries again. But a
                // spawn that keeps failing the same way run after run is this run's own problem,
                // not the node's — its own LaunchHeldAt never moves, so left held forever it would
                // keep winning OldestHeldRunAsync's oldest-first sort and starve every other held
                // run's own probe (independent pre-PR review, cycle 1, adversarial lens). Failed
                // outright once a handful of consecutive attempts have all failed the same way,
                // exactly as the ordinary retry path already does for its own SpawnFailed.
                int failures = _launchHeldSpawnFailures.AddOrUpdate(run.Id, 1, (_, count) => count + 1);
                if (failures >= MaxLaunchHeldSpawnFailures)
                {
                    _launchHeldSpawnFailures.TryRemove(run.Id, out _);
                    await FailRunAsync(
                        run.Id, run.TaskId,
                        $"Launch-hold resume spawn failed {failures} times in a row; failing rather than wedging every other held run behind it.",
                        cancellationToken);
                    logger.LogWarning(
                        "Run {RunId}: launch-hold resume spawn failed {Count} times in a row — failed rather than left held forever",
                        run.Id, failures);
                    return false;
                }

                logger.LogInformation(
                    "Run {RunId}: launch-hold resume spawn failed ({Count}/{Max}) — left held; the next probe retries",
                    run.Id, failures, MaxLaunchHeldSpawnFailures);
                return false;
        }
    }

    private static readonly string[] AdoptableRunStates =
    [
        RunState.Dispatched.Value, RunState.Running.Value, RunState.Verifying.Value,
        RunState.UnderReview.Value, RunState.ReviewParked.Value, RunState.BudgetParked.Value,
        RunState.LaunchHeld.Value,
    ];

    /// <summary>
    /// Startup adoption: every non-terminal run recorded for this node either gets its
    /// monitor back (process alive, or result already on disk) or is failed honestly.
    /// Returns the tally for the startup catch-up report.
    /// </summary>
    public async Task<OrphanAdoption> AdoptOrphansAsync(CancellationToken cancellationToken)
    {
        await using IQuerySession query = store.QuerySession();
        Guid nodeId = node.NodeId;
        IReadOnlyList<RunDetails> ownNode = await query.Query<RunDetails>()
            .Where(r => r.NodeId == nodeId)
            .Where(r => r.MatchesSql(
                "d.data ->> 'state' in (?, ?, ?, ?, ?, ?, ?)",
                AdoptableRunStates[0], AdoptableRunStates[1], AdoptableRunStates[2],
                AdoptableRunStates[3], AdoptableRunStates[4], AdoptableRunStates[5],
                AdoptableRunStates[6]))
            .ToListAsync(cancellationToken);
        IReadOnlyList<RunDetails> sentinelPrReview = await SentinelPrReviewCandidatesAsync(
            query, nodeId, AdoptableRunStates, cancellationToken);
        List<RunDetails> candidates = [.. ownNode, .. sentinelPrReview];

        int adopted = 0;
        int failed = 0;
        foreach (RunDetails run in candidates)
        {
            TaskDetails? owningTask = await query.LoadAsync<TaskDetails>(run.TaskId, cancellationToken);
            if (owningTask is null || owningTask.CurrentRunId != run.Id)
            {
                // Every non-terminal candidate for this node, not grouped by task (Copilot
                // review, PR #30): a requeue-and-reclaim that landed while the daemon was
                // down can leave one task with two non-terminal runs here, and adopting
                // both — resuming or restarting an agent for each — double-books the task
                // exactly like the live-process check above exists to prevent. This run is
                // not the task's current one, so it is retired rather than adopted.
                await RetireStaleAdoptionCandidateAsync(run, cancellationToken);
                continue;
            }

            if (run.State == RunState.Verifying && run.PendingBuildSessionErrorRetry)
            {
                // Ahead of the launch-hold join and the account hold below: both hand the run to a
                // monitor that later resumes the build session with no person involved.
                if (await StopIfHostRestartedDuringStageAsync(query, run, "verification", cancellationToken))
                {
                    failed++;
                    continue;
                }

                // AgentSessionCompleted moved this run to Verifying the instant the errored
                // build session's own completion was recorded — before the retry's resumed
                // spawn ever happened, let alone landed — so reading Verifying here as "the
                // work is done" would hand the review loop a build the agent never actually
                // resumed (adversarial pre-PR review, cycle 1). Finish what CompleteRunAsync
                // started instead of adopting it into the pre-PR pipeline. No second backoff:
                // the elapsed downtime already stands in for it.
                logger.LogInformation(
                    "Adopting run {RunId}: a build-session error-result retry was recorded but never resumed — spawning it now",
                    run.Id);

                // The same hold check RetryBuildSessionAsync's own backoff wait applies (task: a
                // session that exits at once with no work done is treated as the node failing to
                // launch sessions, criterion 2) — a different run's own launch failure could have
                // raised the node-wide hold while the daemon was down, and resuming this one
                // anyway would spend its one retry on a resume that cannot work yet (independent
                // pre-PR review, cycle 1, conformance lens).
                if (await JoinLaunchHoldIfActiveAsync(run.Id, cancellationToken))
                {
                    logger.LogInformation(
                        "Run {RunId}: startup adoption found the node-wide launch hold standing — held instead of resuming the error retry",
                        run.Id);
                    await RefreshAdoptedLeaseAsync(run, cancellationToken);
                    adopted++;
                    continue;
                }

                (BuildSessionRetryOutcome Outcome, int ProcessId, DateTimeOffset ProcessStartedAt) retried =
                    await ResumeBuildSessionErrorRetryAsync(run.Id, run.TaskId, cancellationToken);
                switch (retried.Outcome)
                {
                    case BuildSessionRetryOutcome.Resumed:
                        StartMonitoring(
                            run.Id, run.RunDirectory, run.TaskId, retried.ProcessId, retried.ProcessStartedAt,
                            cancellationToken);
                        await RefreshAdoptedLeaseAsync(run, cancellationToken);
                        adopted++;
                        break;
                    case BuildSessionRetryOutcome.ClaimMovedOn:
                        // Already retired with RunSuperseded — not counted either way, the
                        // same convention RetireStaleAdoptionCandidateAsync's callers use above.
                        break;
                    case BuildSessionRetryOutcome.Held:
                        // Held for its refused Claude Code account; the account monitor resumes it.
                        await RefreshAdoptedLeaseAsync(run, cancellationToken);
                        adopted++;
                        break;
                    case BuildSessionRetryOutcome.SpawnFailed:
                    default:
                        await FailRunAsync(run.Id, run.TaskId, RunDetails.ErrorResultRetryCouldNotResume, cancellationToken);
                        failed++;
                        break;
                }

                continue;
            }

            if (run.State == RunState.Verifying || run.State == RunState.UnderReview)
            {
                // A host restart mid-stage is what a run that took the machine down looks like, so
                // re-running the same gate or review pass could take it down again on every boot.
                string stage = run.State == RunState.Verifying ? "verification" : "the review loop";
                if (await StopIfHostRestartedDuringStageAsync(query, run, stage, cancellationToken))
                {
                    failed++;
                    continue;
                }

                // A gate the previous daemon lifetime left mid-flight is ended here, never
                // raced with a freshly re-run one: adopting this run and letting the resumed
                // pipeline re-run the SAME gate from the start while the old daemon's own
                // process tree is still out there is exactly the Windows incident this closes
                // (2026-09-19: an orphaned `dotnet test` tree still held verify-test.log
                // locked, and the resumed pipeline crash-looped reopening it every dispatch
                // cycle until an operator killed the orphan by hand). A stale ActiveGate whose
                // process is already gone is left alone — GateStarted's own Apply overwrites
                // it unconditionally the moment the resumed pipeline starts the gate fresh, so
                // there is nothing here to clean up.
                ActiveGate? killedGate = null;
                if (run.ActiveGate is { } activeGate
                    && processManager.IsAlive(activeGate.ProcessId, activeGate.StartedAt))
                {
                    IReadOnlyList<int> endedPids = processManager.TerminateTree(activeGate.ProcessId, activeGate.StartedAt);
                    logger.LogWarning(
                        "Adopting run {RunId}: ended the orphaned '{Gate}' gate process tree the previous " +
                        "daemon left running (pid(s) {Pids}) before resuming the pipeline",
                        run.Id, activeGate.GateName, endedPids.Count == 0 ? "none" : string.Join(", ", endedPids));

                    await using IDocumentSession gateEndedSession = store.LightweightSession();
                    gateEndedSession.Events.Append(run.Id, new GateEnded(run.Id, DateTimeOffset.UtcNow));
                    await gateEndedSession.SaveChangesAsync(cancellationToken);
                    killedGate = activeGate;
                }

                // Daemon died between the agent's result and the PR: the work is done,
                // re-enter the pipeline where the run stream left off (gates from
                // Verifying; the review loop resumes its own phase from UnderReview).
                // Backgrounded — gates and review sessions run for minutes and startup
                // must not wait on them.
                logger.LogInformation(
                    "Adopting run {RunId} stranded in {State} — resuming the pre-PR pipeline", run.Id, run.State.Value);
                ResumePipeline(run, cancellationToken, killedGate);
                await RefreshAdoptedLeaseAsync(run, cancellationToken);
                adopted++;
                continue;
            }

            if (run.State == RunState.ReviewParked || run.State == RunState.BudgetParked
                || run.State == RunState.LaunchHeld)
            {
                // Parked means waiting on a human, waiting on the clock, or waiting on the node,
                // not abandoned: refresh the lease so the expiry sweep never requeues the task
                // out from under its worktree. A budget park is cleared by the hourly retry sweep
                // (TokenBudgetRetryEngine); a launch hold is cleared by LaunchHoldMonitor's own
                // probe (task: a session that exits at once with no work done is treated as the
                // node failing to launch sessions) — a daemon restart resumes the hold rather than
                // relaunching every held run at startup, exactly as it never relaunches a budget
                // park here either.
                await RefreshAdoptedLeaseAsync(run, cancellationToken);
                adopted++;
                continue;
            }

            // A human reviewer's own review lap (h9k pr review, Decisions Log #149) reaches here
            // as a Dispatched sentinel run with no agent process of its own ever recorded —
            // there is none: the lap is a briefing the reviewer pasted into a session they
            // started themselves, exactly as an interactive claim's prompt-handoff default is
            // (PLAN.md §16 #126). Without this, the "dispatched but never started" arm below
            // would fail a lap a reviewer is sitting in the middle of, purely because the daemon
            // restarted — and would delete the lease and the worktree they were reading in. An
            // interactive BUILD claim never needs this exclusion, because its NodeId sentinel
            // keeps it out of the ownNode filter entirely; a pr-review lap is deliberately
            // widened INTO this sweep (SentinelPrReviewCandidatesAsync) so its verdict can be
            // finalized, which is precisely what makes the exclusion necessary here instead.
            // Keyed on the run as well as the flag: the flag alone shielded a LATER, automated
            // run of the same task from adoption entirely — a dead agent never failed and a live
            // one never re-monitored (independent pre-PR review, cycle 1, adversarial lens). That
            // needed a stale flag to be reachable at all, which the claim-ending events no longer
            // leave behind (TaskAggregate.EndAnyOpenReviewLap), so this is the second of the two
            // fences rather than the only one.
            if (owningTask.ReviewLapOpen && owningTask.ReviewLapRunId == run.Id)
            {
                logger.LogInformation(
                    "Run {RunId} belongs to task {TaskId}'s open review lap — left alone; a reviewer owns it, not this daemon",
                    run.Id, run.TaskId);
                continue;
            }

            if (run.ProcessId is null || run.ProcessStartedAt is null)
            {
                // A run that resumes directly at pull-request-open (task: a run that failed only at
                // pull-request opening resumes at that step on retry) never spawns a build session
                // or records a process at all — it goes straight to PullRequestOpener.OpenAsync — so
                // it reaches here looking exactly like an ordinary dispatch that crashed before
                // RunProcessStarted landed. Failing it without FailedDuringPullRequestOpen would
                // silently drop the shortcut this run existed to take: the next retry would see a
                // failed run with the flag unset and fall through to a full build and review over an
                // unchanged, already-reviewed tree (independent pre-PR review, cycle 1, adversarial
                // lens). Carrying the flag here keeps that retry's shortcut alive instead.
                await FailRunAsync(
                    run.Id, run.TaskId, "Dispatched but never started before the daemon stopped.", cancellationToken,
                    failedDuringPullRequestOpen: run.ResumedAtPullRequestOpen);
                failed++;
                continue;
            }

            bool alive = processManager.IsAlive(run.ProcessId.Value, run.ProcessStartedAt.Value);
            bool resultOnDisk = await RunResultFile.AlreadyWrittenAsync(
                RunPaths.ResolveCurrentDirectory(run.RunDirectory), cancellationToken);
            if (alive || resultOnDisk)
            {
                logger.LogInformation(
                    "Adopting run {RunId} (pid {ProcessId}, alive: {Alive}, result on disk: {Result})",
                    run.Id, run.ProcessId, alive, resultOnDisk);
                StartMonitoring(
                    run.Id, run.RunDirectory, run.TaskId, run.ProcessId.Value, run.ProcessStartedAt.Value,
                    cancellationToken);
                await RefreshAdoptedLeaseAsync(run, cancellationToken);
                adopted++;
            }
            else
            {
                string reason = hostStartClock.ReadHostStartedAt() > run.ProcessStartedAt.Value
                    ? "Agent process died without a result: the host restarted while the run was in its agent session."
                    : "Agent process died without a result while the daemon was down.";
                await FailRunAsync(run.Id, run.TaskId, reason, cancellationToken);
                failed++;
            }
        }

        return new OrphanAdoption(adopted, failed);
    }

    /// <summary>
    /// Startup adoption's host-restart stop for a run found in Verifying or UnderReview: when the host
    /// started after the run's current stage began, or its start time cannot be read, the run is failed
    /// for a person rather than re-run, ending whatever gate or pipeline session of it is still alive.
    /// A retry resumes the surviving branch. Returns whether the run was stopped.
    /// </summary>
    private async Task<bool> StopIfHostRestartedDuringStageAsync(
        IQuerySession query, RunDetails run, string stage, CancellationToken cancellationToken)
    {
        (HostRestartVerdict verdict, ActiveGate? interruptedGate) =
            await HostRestartVerdictForStageAsync(query, run, cancellationToken);
        if (verdict == HostRestartVerdict.NotRestarted)
        {
            return false;
        }

        foreach ((int processId, DateTimeOffset startedAt) in LivePipelineProcesses(run))
        {
            IReadOnlyList<int> endedPids = processManager.TerminateTree(processId, startedAt);
            logger.LogWarning(
                "Run {RunId}: ended pid(s) {Pids} before stopping it for a person",
                run.Id, endedPids.Count == 0 ? "none" : string.Join(", ", endedPids));
        }

        string interrupted = interruptedGate is { } gate ? $"its '{gate.GateName}' gate" : stage;
        string reason = verdict == HostRestartVerdict.Restarted
            ? $"The host restarted while the run was in {interrupted}. Stopped for a person instead of re-running it, "
                + "in case the run is what took the host down; h9k task retry resumes its branch."
            : $"The host's start time could not be read, so the run, found in {interrupted}, is treated as interrupted "
                + "by a host restart and stopped for a person instead of re-running it; h9k task retry resumes its branch.";
        logger.LogWarning("Run {RunId}: {Reason}", run.Id, reason);
        await FailRunAsync(run.Id, run.TaskId, reason, cancellationToken);
        return true;
    }

    private IEnumerable<(int ProcessId, DateTimeOffset StartedAt)> LivePipelineProcesses(RunDetails run)
    {
        if (run.ActiveGate is { } gate && processManager.IsAlive(gate.ProcessId, gate.StartedAt))
        {
            yield return (gate.ProcessId, gate.StartedAt);
        }

        foreach (ActiveSession session in run.ActiveSessions)
        {
            if (run.IsPipelineSession(session) && session.StartedAt is { } startedAt
                && processManager.IsAlive(session.ProcessId, startedAt))
            {
                yield return (session.ProcessId, startedAt);
            }
        }
    }

    private enum HostRestartVerdict
    {
        NotRestarted,
        Restarted,
        Unreadable,
    }

    /// <summary>
    /// Whether the host started after the run's current stage began, and the gate that stage was, when
    /// it was one. Only facts recorded before this daemon started count: one recorded after it (a
    /// local-launch sweep's, for example) says nothing about whether the stage survived the host, and a
    /// stage that began under this daemon was never interrupted by a host restart.
    /// </summary>
    private async Task<(HostRestartVerdict Verdict, ActiveGate? InterruptedGate)> HostRestartVerdictForStageAsync(
        IQuerySession query, RunDetails run, CancellationToken cancellationToken)
    {
        DateTimeOffset daemonStartedAt = hostStartClock.DaemonStartedAt;
        IReadOnlyList<IEvent> stream = await query.Events.FetchStreamAsync(run.Id, token: cancellationToken);
        IEvent? latestFact = stream.LastOrDefault(fact => fact.Timestamp < daemonStartedAt);
        (DateTimeOffset? stageStartedAt, ActiveGate? interruptedGate) = StageStart(run, latestFact);
        if (stageStartedAt is not { } anchor || anchor >= daemonStartedAt)
        {
            return (HostRestartVerdict.NotRestarted, null);
        }

        HostRestartVerdict verdict = hostStartClock.ReadHostStartedAt() switch
        {
            null => HostRestartVerdict.Unreadable,
            { } hostStartedAt when hostStartedAt > anchor => HostRestartVerdict.Restarted,
            _ => HostRestartVerdict.NotRestarted,
        };
        return (verdict, interruptedGate);
    }

    /// <summary>
    /// When the run's current stage began, read in this order:
    /// <list type="bullet">
    /// <item>A pipeline session recorded as running: the latest such session's start. Every stage-closing
    /// event clears these, so one recorded is current.</item>
    /// <item>A recorded gate whose own start is the latest fact before this daemon started: the gate's
    /// start. The record alone is not enough, because a daemon shutdown mid-gate never writes
    /// <see cref="GateEnded"/>, and a run resumed into review afterwards keeps the old gate's record for
    /// the rest of its life (the same narrowing TaskPhaseComposer applies before naming a gate).</item>
    /// <item>A wait on the operator's gate-set acceptance or on the node's host-coupled gate permit as
    /// the latest fact: no stage at all. The run was holding its slot with nothing of its own running,
    /// so it cannot be what took the host down, and it goes back to waiting.</item>
    /// <item>Otherwise the latest fact itself: the run sat between steps, and nothing recorded since
    /// says it moved on.</item>
    /// </list>
    /// </summary>
    private static (DateTimeOffset? StartedAt, ActiveGate? Gate) StageStart(RunDetails run, IEvent? latestFact)
    {
        DateTimeOffset? sessionStartedAt = run.ActiveSessions
            .Where(run.IsPipelineSession)
            .Max(session => session.StartedAt);
        if (sessionStartedAt is not null)
        {
            return (sessionStartedAt, null);
        }

        return latestFact?.Data switch
        {
            null => (null, null),
            GateStarted started when run.ActiveGate is { } gate
                && started.ProcessId == gate.ProcessId && started.StartedAt == gate.StartedAt => (gate.StartedAt, gate),
            RunGateSetAcceptanceWaitStarted or RunGateSetAcceptanceWaitEnded
                or RunHostCoupledGateWaitStarted or RunHostCoupledGateWaitEnded => (null, null),
            _ => (latestFact.Timestamp, null),
        };
    }

    private static readonly string[] StrandedRunStates = [RunState.UnderReview.Value, RunState.Verifying.Value];

    /// <summary>
    /// The running-daemon counterpart of adoption for two cases where a run sits mid-pipeline
    /// with no monitor watching it: a resolved review park (a resolved park moves the run back
    /// to UnderReview; the resolve rings the doorbell) and an interactive delivery
    /// (h9k task deliver pushes the branch and appends AgentSessionCompleted, moving the run to
    /// Verifying, then rings the doorbell). Both land here rather than in
    /// <see cref="AdoptOrphansAsync"/> because that method runs once, at startup — this sweep
    /// runs every dispatch cycle, which is what lets a live daemon notice either case without a
    /// restart. <see cref="RunState.Verifying"/> versus <see cref="RunState.UnderReview"/> is
    /// what tells the two apart below, the same discriminator <see cref="ResumePipeline"/> already
    /// uses to decide whether to verify-then-review or just review. An interactive run's NodeId
    /// is the sentinel <see cref="Guid.Empty"/> (<c>TaskAggregate.IsInteractiveClaim</c>'s own
    /// discriminator) only up to the point it is delivered: <c>h9k task deliver</c> records the
    /// delivering node's own id on <c>AgentSessionCompleted</c>, so <c>NodeLoad</c> counts it
    /// against that node's concurrency ceiling from Verifying onward (Decisions Log #103's own
    /// fix — a delivered run must count, or the ceiling undercounts). No widening for a build
    /// task's own interactive <c>NodeId == Guid.Empty</c> here: <c>DeliveredByNodeId</c> is new
    /// alongside this feature, so no stream predating it exists, and every build-task run reaching
    /// Verifying or UnderReview has already been delivered and therefore already carries a real
    /// node id — a widening would only ever let another node's daemon match and drive this run
    /// concurrently, exactly the cross-node isolation <see cref="AdoptOrphansAsync"/>'s own
    /// <c>NodeId == nodeId</c> filter is careful to preserve (conformance review, cycle 4). Runs
    /// already being driven are in the monitor set and are never double-entered.
    /// <para>
    /// A pr-review task's own park resolution is the one case that IS widened
    /// (<see cref="SentinelPrReviewCandidatesAsync"/>): it never goes through <c>h9k task
    /// deliver</c>, so it never gains a <c>DeliveredByNodeId</c> to graduate off the sentinel —
    /// without the widening, a resolved pr-review park would sit UnderReview forever with nothing
    /// ever finalizing it Done (independent pre-PR review, cycle 1, both lenses).
    /// </para>
    /// </summary>
    public async Task ResumeStrandedPipelinesAsync(CancellationToken cancellationToken)
    {
        await using IQuerySession query = store.QuerySession();
        Guid nodeId = node.NodeId;
        IReadOnlyList<RunDetails> ownNode = await query.Query<RunDetails>()
            .Where(r => r.NodeId == nodeId)
            .Where(r => r.MatchesSql(
                "d.data ->> 'state' in (?, ?)", StrandedRunStates[0], StrandedRunStates[1]))
            .ToListAsync(cancellationToken);
        // A pr-review "now"-speed run's own park resolution (h9k review resolve --merge-ready)
        // moves it to UnderReview through PrReviewDelivered, never through h9k task deliver, so
        // it never gains the real DeliveredByNodeId the doc comment above relies on to make
        // widening unnecessary for the interactive-build-task case: without this, such a run
        // would sit UnderReview with its resolve verdict on the stream and nothing ever finalizing
        // it Done (independent pre-PR review, cycle 1, both lenses — the restart-stranding finding
        // applies here too, since the daemon never even needs to restart for this path to matter).
        IReadOnlyList<RunDetails> sentinelPrReview = await SentinelPrReviewCandidatesAsync(
            query, nodeId, StrandedRunStates, cancellationToken);
        IReadOnlyList<RunDetails> stranded = [.. ownNode, .. sentinelPrReview];

        foreach (RunDetails run in stranded.Where(r => !_monitors.ContainsKey(r.Id)))
        {
            logger.LogInformation(
                run.State == RunState.Verifying
                    ? "Run {RunId} is {State} with no monitor (interactive delivery) — resuming the pipeline"
                    : "Run {RunId} is {State} with no monitor (review park resolved) — resuming the pipeline",
                run.Id, run.State.Value);
            ResumePipeline(run, cancellationToken);
        }
    }

    private static readonly string[] ReattachableRunStates = [RunState.Running.Value];

    /// <summary>
    /// The running daemon's counterpart of <see cref="AdoptOrphansAsync"/>'s Running arm: a Running
    /// run whose monitor crashed (a database timeout in <see cref="SaveActivityAsync"/>, for one)
    /// gets a new monitor on the next dispatch cycle instead of sitting unwatched until a restart.
    /// The candidates are the ones startup adoption re-attaches: this node's own runs and the
    /// sentinel pr-review runs it dispatched, each its task's current run, not under its task's open
    /// review lap, and with a recorded process. Alive, dead or finished is left to
    /// <see cref="MonitorAsync"/>, which already decides it from the persisted cursor. A run whose
    /// monitor has crashed <see cref="MaxMonitorCrashes"/> times in a row, with no monitor between
    /// those crashes completing a poll or ending normally, is failed instead so
    /// <c>h9k task retry</c> can take it.
    /// </summary>
    public async Task ReattachUnmonitoredRunsAsync(CancellationToken cancellationToken)
    {
        await using IQuerySession query = store.QuerySession();
        Guid nodeId = node.NodeId;
        IReadOnlyList<RunDetails> ownNode = await query.Query<RunDetails>()
            .Where(r => r.NodeId == nodeId)
            .Where(r => r.MatchesSql("d.data ->> 'state' = ?", RunState.Running.Value))
            .ToListAsync(cancellationToken);
        IReadOnlyList<RunDetails> sentinelPrReview = await SentinelPrReviewCandidatesAsync(
            query, nodeId, ReattachableRunStates, cancellationToken);

        IReadOnlyList<RunDetails> candidates = [.. ownNode, .. sentinelPrReview];

        // A run that left Running by any other path (superseded, taken over, cancelled) is never
        // re-attached again, so its crash streak is dropped here rather than kept for the daemon's life.
        HashSet<Guid> runningIds = [.. candidates.Select(r => r.Id)];
        foreach (Guid crashedRunId in _monitorCrashes.Keys)
        {
            if (!runningIds.Contains(crashedRunId))
            {
                _monitorCrashes.TryRemove(crashedRunId, out _);
            }
        }

        foreach (RunDetails run in candidates)
        {
            // A deliberate headless start is AdoptDeliberateHeadlessStartsAsync's to watch.
            if (_monitors.ContainsKey(run.Id) || run.IsDeliberateHeadlessStart
                || run.ProcessId is null || run.ProcessStartedAt is null)
            {
                continue;
            }

            // The slot is reserved before anything is re-checked and held through the start or
            // fail decision. Checked and started separately, a launcher's monitor could start after
            // the check, park the run and release its slot after the reread below, and this sweep
            // would then start a monitor from a stale Running snapshot and complete the parked
            // session's result a second time.
            if (!_monitors.TryAdd(run.Id, Task.CompletedTask))
            {
                continue;
            }

            bool handedToMonitor = false;
            try
            {
                handedToMonitor = await ReattachReservedRunAsync(query, run.Id, run.TaskId, cancellationToken);
            }
            finally
            {
                if (!handedToMonitor)
                {
                    _monitors.TryRemove(run.Id, out _);
                }
            }
        }
    }

    /// <summary>
    /// Decides, with the run's <see cref="_monitors"/> slot already held, whether
    /// <see cref="ReattachUnmonitoredRunsAsync"/> re-attaches the run, fails it, or leaves it, from
    /// state read after the slot was reserved. Returns true only when a monitor now owns the slot.
    /// </summary>
    private async Task<bool> ReattachReservedRunAsync(
        IQuerySession query, Guid runId, Guid taskId, CancellationToken cancellationToken)
    {
        TaskDetails? owningTask = await query.LoadAsync<TaskDetails>(taskId, cancellationToken);
        if (owningTask is null || owningTask.CurrentRunId != runId
            || (owningTask.ReviewLapOpen && owningTask.ReviewLapRunId == runId))
        {
            return false;
        }

        // Read again with the slot held: a monitor that ended since the query above has already
        // committed where it left the run (Failed or parked, say), and no monitor can start or end
        // on it from here on, so this read is the one the decision below acts on.
        RunDetails? current = await query.LoadAsync<RunDetails>(runId, cancellationToken);
        if (current is null || current.State != RunState.Running
            || current.IsDeliberateHeadlessStart
            || current.ProcessId is not { } processId || current.ProcessStartedAt is not { } processStartedAt)
        {
            return false;
        }

        if (_monitorCrashes.TryGetValue(runId, out MonitorCrashes? crashes)
            && crashes.Count >= MaxMonitorCrashes)
        {
            await FailRunWhoseMonitorKeepsCrashingAsync(current, processId, processStartedAt, crashes, cancellationToken);
            return false;
        }

        Task<Task> monitor = CreateMonitor(
            runId, current.RunDirectory, current.TaskId, processId, processStartedAt, cancellationToken);
        _monitors[runId] = monitor.Unwrap();
        monitor.Start(TaskScheduler.Default);
        logger.LogInformation(
            "Run {RunId} is Running with no monitor: re-attached (pid {ProcessId})", runId, processId);
        return true;
    }

    /// <summary>
    /// Ends the session's process tree first, since repeated crashes can come from a live session,
    /// and a retry must not start a second agent in a worktree the first is still writing to. The
    /// caller holds the run's monitor slot throughout, so nothing else starts a monitor on the run meanwhile.
    /// </summary>
    private async Task FailRunWhoseMonitorKeepsCrashingAsync(
        RunDetails run, int processId, DateTimeOffset processStartedAt, MonitorCrashes crashes,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<int> endedPids = processManager.TerminateTree(processId, processStartedAt);
        if (endedPids.Count > 0)
        {
            logger.LogWarning(
                "Run {RunId}: ended its still-running session (pid(s) {Pids}) before failing it",
                run.Id, string.Join(", ", endedPids));
        }

        string reason = $"The run's monitor kept crashing ({crashes.Count} times in a row); the last crash was: {crashes.LastMessage}";
        await FailRunAsync(run.Id, run.TaskId, reason, cancellationToken);
        _monitorCrashes.TryRemove(run.Id, out _);
    }

    /// <summary>
    /// The previous holder's own half of a forced takeover (idea 202383dc, item 4; Brian's
    /// 2026-09-13 ruling: "a live run on the previous holder's node stops on receipt of the
    /// override" — the edge case, an agent's uncommitted work, acknowledged and accepted). There is
    /// no push-based reaction to landing a replicated <c>TaskHolderTakenOver</c>:
    /// <c>EventReplicationInbox.ApplyAsync</c> is a bare replay with no side effect of its own
    /// (idea 202383dc, M2a), so this sweep is what notices the consequence, the next time it runs,
    /// exactly the "eventually consistent, next sweep" shape every other cross-node reaction on this
    /// platform already has (<c>CloseoutEngine</c>'s own A3b criterion 9 skip is the read-only
    /// sibling of this one — acting instead of skipping, because a live agent process does not stop
    /// itself just because closeout stops watching it).
    /// <para>
    /// Scoped to a run this node actually dispatched and is still supervising — carrying a live
    /// agent session (<see cref="ActiveSession.StartedAt"/> recorded, the identical liveness
    /// <c>RunKillCommand</c>'s own kill requires) — whose task's ledger holder
    /// (<see cref="TaskAggregate.HolderNodeId"/>, rehydrated fresh rather than read off a projection
    /// that never mirrors it) now names someone else. Ends the run with <see cref="RunKilled"/>
    /// carrying <see cref="KillReason.Superseded"/> — never <see cref="RunFailed"/>, and never a
    /// task-stream event of any kind: the task itself already moved on, reassigned and requeued by
    /// the very <c>TaskHolderTakenOver</c> this sweep is reacting to, and no pull request action
    /// ever follows from here. The transcript file itself is left exactly where it sits.
    /// </para>
    /// </summary>
    public async Task StopRunsSupersededByTakeoverAsync(CancellationToken cancellationToken)
    {
        Guid nodeId = node.NodeId;
        await using IQuerySession query = store.QuerySession();
        IReadOnlyList<RunDetails> candidates = await query.Query<RunDetails>()
            .Where(run => run.NodeId == nodeId)
            .Where(run => run.MatchesSql(
                "d.data ->> 'state' in (?, ?, ?, ?)",
                RunState.Dispatched.Value, RunState.Running.Value,
                RunState.Verifying.Value, RunState.UnderReview.Value))
            .ToListAsync(cancellationToken);

        foreach (RunDetails run in candidates)
        {
            // Not the owner's driving session, which sits beside the pipeline's after deliver: it is
            // the owner's own Claude Code process, not one of this run's, and no sweep may kill it. A
            // run with only that recorded is as sessionless as it was before it could be.
            List<ActiveSession> pipelineSessions = [.. run.ActiveSessions.Where(run.IsPipelineSession)];
            if (pipelineSessions.Count == 0)
            {
                continue;
            }

            // A session of its own per candidate (adversarial pre-PR review, cycle 1): Marten's
            // own DocumentSessionBase.SaveChangesAsync clears the unit of work only on success, so
            // a session shared across this whole loop would replay an earlier iteration's own
            // failed append on every later save — silently dropping every kill behind the first
            // conflict this sweep hits. AdoptOrphansAsync's own RetireStaleAdoptionCandidateAsync
            // and CardPublicationEngine.PollOnceAsync already give each loop item this same
            // isolation.
            await using IDocumentSession session = store.LightweightSession();

            StreamState? taskFence = await session.Events.FetchStreamStateAsync(run.TaskId, cancellationToken);
            if (taskFence is null)
            {
                continue;
            }

            TaskAggregate? task = await session.Events.AggregateStreamAsync<TaskAggregate>(
                run.TaskId, version: taskFence.Version, token: cancellationToken);
            if (task is null || task.HolderNodeId is not { } holderNodeId || holderNodeId == nodeId)
            {
                continue;
            }

            foreach (ActiveSession activeSession in pipelineSessions)
            {
                if (activeSession.StartedAt is { } startedAt)
                {
                    processManager.TerminateTree(activeSession.ProcessId, startedAt);
                }
            }

            StreamState? runFence = await session.Events.FetchStreamStateAsync(run.Id, cancellationToken);
            if (runFence is null)
            {
                continue;
            }

            session.Events.Append(
                run.Id, expectedVersion: runFence.Version + 1,
                new RunKilled(run.Id, KillReason.Superseded, task.TakenOverByOwnerId, DateTimeOffset.UtcNow));
            session.Delete<TaskLease>(run.TaskId);

            try
            {
                await session.SaveChangesAsync(cancellationToken);
                logger.LogInformation(
                    "Run {RunId}: task {TaskId} was taken over by node {HolderNodeId} — this node's own "
                    + "live run was stopped and recorded as superseded by takeover",
                    run.Id, run.TaskId, holderNodeId);
            }
            catch (EventStreamUnexpectedMaxEventIdException)
            {
                // This run's own monitor (or a review/verification pass already in flight) drove
                // it forward in the gap between the reads above and this append — the process is
                // already terminated regardless, and the next tick re-checks whatever the run and
                // task now actually say, the identical race h9k run kill's own fencing already
                // tolerates.
                logger.LogDebug(
                    "Run {RunId} or task {TaskId} moved while recording a takeover stop — retried next tick",
                    run.Id, run.TaskId);
            }
        }
    }

    /// <summary>
    /// Every run carrying the ceiling-exempt <see cref="Guid.Empty"/> sentinel (Decisions Log
    /// #103, #125) whose owning task is a pr-review task and whose own
    /// <see cref="RunDetails.DispatchingNodeId"/> names THIS node, in one of
    /// <paramref name="states"/>. The sentinel ordinarily means "a human owns this claim, not a
    /// daemon" — and for a pr-review task it means one of exactly two things, both of which this
    /// sweep must see:
    /// <list type="bullet">
    /// <item>
    /// This daemon's own auto-pr-review "now" speed (idea e5e98a33, PLAN.md §16 #128,
    /// <c>AutoPrReviewEngine.CreateOneAsync</c>, via <c>RunLauncher.LaunchAsync</c>), which has a
    /// real agent process behind it.
    /// </item>
    /// <item>
    /// A human reviewer's own review lap (<c>h9k pr review</c>, §16 #149), which has none — it is
    /// a briefing the reviewer pasted into a session they started themselves. That one IS a
    /// human's claim, so the "dispatched but never started" arm in
    /// <see cref="AdoptOrphansAsync"/> excludes it explicitly rather than failing it; the
    /// exclusion is not optional bookkeeping, it is what keeps a daemon restart from deleting the
    /// checkout a reviewer is reading in.
    /// </item>
    /// </list>
    /// <c>h9k task drive</c> and <c>h9k task start</c> do both refuse a pr-review task outright
    /// (<c>TaskDriveCommand.cs</c>, <c>TaskStartCommand.cs</c>: "it has no diff of its own... it
    /// dispatches headlessly against the pull request instead") — which is why this comment once
    /// said a pr-review task was never a human's claim at all, true until <c>h9k pr review</c>
    /// existed (independent pre-PR review, cycle 1, adversarial lens: the comment predated that
    /// command, and reasoning from it would tell a maintainer every sentinel pr-review run has a
    /// process to check for liveness). Either way the run is spawned or opened by whichever
    /// node's daemon or reviewer produced it — recorded as that side's own <c>NodeContext.NodeId</c> on
    /// <see cref="Hall9k.Domain.Features.Run.Events.RunDispatched.DispatchingNodeId"/>, since
    /// <c>NodeId</c> itself carries only the ceiling-exempt sentinel and cannot say which physical
    /// daemon this is. Filtering on it here closes the gap neither the ordinary
    /// <c>NodeId == nodeId</c> filter above nor the lease-expiry sweep (no
    /// <see cref="Domain.Features.Tasks.Documents.TaskLease"/> is ever written for a deliberate
    /// claim) would otherwise ever see again, on a single-daemon install exactly as before — and,
    /// on a genuine multi-node install sharing one database, without ever adopting (and failing) a
    /// sentinel run a different node's own daemon is still driving (independent pre-PR review,
    /// cycle 1, conformance lens: filtering on <c>NodeId == Guid.Empty</c> alone let any node
    /// adopt any other node's sentinel run, since the sentinel itself carries no node identity).
    /// </summary>
    private async Task<IReadOnlyList<RunDetails>> SentinelPrReviewCandidatesAsync(
        IQuerySession query, Guid nodeId, string[] states, CancellationToken cancellationToken)
    {
        string placeholders = string.Join(", ", states.Select(_ => "?"));
        IReadOnlyList<RunDetails> sentinel = await query.Query<RunDetails>()
            .Where(r => r.NodeId == Guid.Empty)
            .Where(r => r.DispatchingNodeId == nodeId)
            .Where(r => r.MatchesSql($"d.data ->> 'state' in ({placeholders})", states))
            .ToListAsync(cancellationToken);
        if (sentinel.Count == 0)
        {
            return [];
        }

        List<RunDetails> prReview = [];
        foreach (RunDetails run in sentinel)
        {
            TaskDetails? owner = await query.LoadAsync<TaskDetails>(run.TaskId, cancellationToken);
            if (owner?.Type == TaskType.PrReview)
            {
                prReview.Add(run);
            }
        }

        return prReview;
    }

    private async Task MonitorAsync(
        Guid runId, string runDirectory, Guid taskId, int processId, DateTimeOffset processStartedAt,
        CancellationToken cancellationToken, bool isDeliberateHeadlessStart = false)
    {
        bool crashed = false;
        bool completedAPoll = false;
        try
        {
            string streamFile = RunPaths.StreamFile(runDirectory);
            (long cursor, bool sawAnyResult, DateTimeOffset? resultSeenAt) =
                await LoadMonitorStateAsync(runId, cancellationToken);
            DateTimeOffset? deadSince = null;
            IReadOnlyList<(int Id, DateTimeOffset StartedAt)> lastKnownDescendants = [];
            StringBuilder partialLine = new();

            while (!cancellationToken.IsCancellationRequested)
            {
                (long newCursor, bool sawResult) =
                    await StreamTailReader.ReadNewLinesAsync(streamFile, cursor, partialLine, cancellationToken);

                // The line this poll found only signals a leg is done — a stream can hold more
                // than one result line, and in the common shape the process keeps running for
                // seconds to minutes after the first one (a background subagent's reaction leg,
                // or a resumed-in-place leg) before the session's real terminal line lands. Acting
                // on the first line the instant it appears would read that still-running session
                // as finished, so this only remembers a result was seen and keeps tailing; the
                // process's own death — checked below, on every poll from here on — is what
                // confirms no further leg is coming (independent pre-PR review, cycle 3,
                // adversarial lens).
                sawAnyResult |= sawResult;
                if (sawAnyResult)
                {
                    resultSeenAt ??= DateTimeOffset.UtcNow;
                }

                if (newCursor > cursor)
                {
                    cursor = newCursor;
                    // Persisted together, not the cursor alone (independent pre-PR review, cycle
                    // 3, adversarial lens): the cursor can advance past the run's only result line
                    // on this very poll, and a daemon restart between this save and the process
                    // later dying would otherwise resume tailing from a cursor with nothing left
                    // unread to re-set the in-memory flag this once was. resultSeenAt travels with
                    // them for the same reason (independent pre-PR review, cycle 4, adversarial
                    // lens): without it, a restart or orphan adoption mid-grace restarts
                    // PostResultGrace's clock from the moment monitoring resumes instead of from
                    // when the result was actually first seen.
                    await SaveActivityAsync(runId, cursor, sawAnyResult, resultSeenAt, cancellationToken);
                }

                bool alive = processManager.IsAlive(processId, processStartedAt);
                bool endedAfterResultGrace = false;
                if (alive)
                {
                    deadSince = null;
                    if (sawAnyResult)
                    {
                        // Refreshed every poll rather than taken once the root is confirmed dead
                        // below: a descendant reparents away from its dying parent essentially
                        // atomically with the parent's own exit (IProcessManager.SnapshotDescendants'
                        // own doc), so only the most recent pre-death snapshot can still name what
                        // a since-dead root left running (independent pre-PR review, cycle 3,
                        // conformance + adversarial lenses).
                        lastKnownDescendants = processManager.SnapshotDescendants(processId, processStartedAt);

                        // Waiting for the root's own death is bounded once a result is already on
                        // disk (independent pre-PR review, cycle 3, human verdict): before the
                        // whole-session-usage fix this loop is part of, a session that wrote its
                        // result and then never exited was ended immediately by the tree kill on
                        // the result line, so the pipeline could never hang on a stuck process.
                        // SessionResultWaiter.PostResultGrace restores that bound here too — the
                        // root gets the same short window to exit on its own before this forces
                        // the same finalization the death branch below takes.
                        endedAfterResultGrace = resultSeenAt is { } seenAt
                            && DateTimeOffset.UtcNow - seenAt > SessionResultWaiter.PostResultGrace;
                    }
                }

                if ((!alive && sawAnyResult) || endedAfterResultGrace)
                {
                    // Only a re-read of the whole file finds the line that accounts for the whole
                    // session (StreamTailReader.ReadFinalResultAsync's own doc comment; discovery
                    // cc9b7aec) — safe to do now that the process dying (or the post-result grace
                    // expiring on a root that would not) confirms this is the last one there will
                    // be.
                    AgentResult result = await StreamTailReader.ReadFinalResultAsync(streamFile, cancellationToken);

                    if (endedAfterResultGrace)
                    {
                        logger.LogWarning(
                            "Run {RunId}: the build session was ended after its result because it did not exit",
                            runId);
                    }

                    // The daemon terminates a completed session's process tree before it starts
                    // any gate or another session in the same worktree (task: the daemon
                    // terminates a completed session's process tree before it starts any gate or
                    // another session in the same worktree) — the root process dying, confirmed
                    // above, is not proof every process it backgrounded has actually exited too.
                    // TerminateTree no-ops for free on the root once it already has, so the last
                    // pre-death descendant snapshot above covers what it can no longer find
                    // (independent pre-PR review, cycle 3, conformance + adversarial lenses).
                    IReadOnlyList<int> lingering = SessionResultWaiter.TerminateLingering(
                        processManager, processId, processStartedAt, lastKnownDescendants);
                    if (lingering.Count > 0)
                    {
                        logger.LogWarning(
                            "Run {RunId}: the build session left {Count} process(es) still running after its terminal result arrived — terminated pid(s) {Pids}",
                            runId, lingering.Count, string.Join(", ", lingering));
                    }

                    // A deliberate headless start (h9k task start) never goes through the ordinary
                    // dispatched-build pipeline below (task: a do-now session launched by h9k task
                    // start is caught within seconds) — nothing attends it to run h9k task deliver,
                    // so the platform decides for itself whether to deliver or flag it, instead of
                    // CompleteRunAsync's error/budget/pr-review/verify-review-PR machinery, none of
                    // which this unattended shape was ever meant to enter.
                    if (isDeliberateHeadlessStart)
                    {
                        await HandleDeliberateHeadlessStartExitAsync(runId, taskId, runDirectory, result, cancellationToken);
                        return;
                    }

                    (int ProcessId, DateTimeOffset ProcessStartedAt)? retried =
                        await CompleteRunAsync(runId, runDirectory, taskId, processStartedAt, result, cancellationToken);
                    if (retried is { } resumed)
                    {
                        // A session that reports an error result is retried once in place
                        // (task: a session that reports an error result is retried once in
                        // place): the retry's stdout redirect truncated the stream file fresh
                        // (log #2), so this same tracked monitor task just keeps tailing it
                        // from byte zero rather than being torn down and re-registered —
                        // re-adding this run's id to _monitors here would race this very
                        // task's own finally block below and remove the entry it just added.
                        processId = resumed.ProcessId;
                        processStartedAt = resumed.ProcessStartedAt;
                        cursor = 0;
                        deadSince = null;
                        resultSeenAt = null;
                        sawAnyResult = false;
                        lastKnownDescendants = [];
                        partialLine.Clear();
                        continue;
                    }

                    return;
                }
                else if (!alive)
                {
                    // Give buffered output a moment to land before declaring death.
                    deadSince ??= DateTimeOffset.UtcNow;
                    if (DateTimeOffset.UtcNow - deadSince > DeadProcessGrace)
                    {
                        if (isDeliberateHeadlessStart)
                        {
                            // Same reasoning as the sawAnyResult branch above: a process that died
                            // without ever writing a result line is not this run kind's ordinary
                            // FailRunAsync case either. Unlike that branch, though, this signal is
                            // strictly weaker than a reported error, not stronger — the agent never
                            // got the chance to say whether it considered the work finished — so
                            // HandleDeliberateHeadlessStartExitAsync treats a null result with at
                            // least as much suspicion as an IsError one, flagging needs-you
                            // unconditionally rather than trusting whatever the worktree happens to
                            // hold (independent pre-PR review, cycle 1, conformance lens: a
                            // killed/crashed process whose last checkpoint commit landed on a clean
                            // tree must never sail through auto-delivery just because nothing was
                            // left dirty).
                            await HandleDeliberateHeadlessStartExitAsync(runId, taskId, runDirectory, result: null, cancellationToken);
                            return;
                        }

                        await FailRunAsync(runId, taskId, ReadStandardErrorTail(runDirectory), cancellationToken);
                        return;
                    }
                }

                // A full poll without a crash ends the run's crash streak: the limit is for a
                // monitor that crashes on every attempt, not for transient crashes hours apart.
                if (!completedAPoll)
                {
                    completedAPoll = true;
                    _monitorCrashes.TryRemove(runId, out _);
                }

                await Task.Delay(TailInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Daemon shutdown: the agent keeps running; adoption picks this run back up.
        }
        catch (Exception exception) when (exception is not ClaudeAccountRefusedException)
        {
            crashed = true;
            MonitorCrashes crashes = _monitorCrashes.AddOrUpdate(
                runId,
                _ => new MonitorCrashes(1, exception.Message),
                (_, previous) => new MonitorCrashes(previous.Count + 1, exception.Message));
            logger.LogError(
                exception, "Monitor for run {RunId} crashed ({Count}/{Max} in a row)",
                runId, crashes.Count, MaxMonitorCrashes);
        }
        finally
        {
            // Ending without a crash breaks the streak too, and drops the entry so a finished run
            // leaves nothing behind.
            if (!crashed)
            {
                _monitorCrashes.TryRemove(runId, out _);
            }

            _monitors.TryRemove(runId, out _);
        }
    }

    /// <summary>
    /// Which session slug a completing primary session's own permission denials (security review
    /// idea 6be68ee2, process-injection finding 1) are recorded under — this run's persona plan's
    /// own primary slug for a pr-review run, the mention follow-up's own constant slug for a
    /// mention follow-up, or a plain fallback for every other primary session (an ordinary
    /// build's, which never launches under a real permission file and so never actually reports
    /// one). Read from the same run aggregate this method already loaded, never re-queried.
    /// </summary>
    private static string PrimarySessionSlugFor(RunAggregate? run) =>
        run is { PrReviewMentionCommentId: not null } ? PrReviewEngine.MentionFollowUpSlug
        : run is { PrReviewPersonasRequested.Count: > 0 }
            ? ReviewPersonaRegistry.Recorded(
                run.PrReviewPersonasRequested, run.PrReviewPersonasRan, run.PrReviewPersonasSkipped,
                run.PrReviewPersonasFellBackToEngineer, run.PrReviewDriveDecisions,
                run.PrReviewForkSkippedPersonas, run.PrReviewForkSkipReason).Sessions[0].Slug
        : "primary";

    /// <summary>
    /// Non-null means the primary session's own error result was retried in place (task: a
    /// session that reports an error result is retried once in place) — the new process
    /// <see cref="MonitorAsync"/> should keep tailing instead of treating this as the run's
    /// terminal completion.
    /// </summary>
    /// <param name="processStartedAt">
    /// When the primary session whose result this is actually started — carried through to the
    /// node-wide launch hold's own evidence check (task: a session that exits at once with no
    /// work done is treated as the node failing to launch sessions): a session already running
    /// before the hold's own raise is not proof a fresh launch works right now, only that
    /// something already in flight eventually finished for its own, unrelated reason
    /// (independent pre-PR review, cycle 1, adversarial lens).
    /// </param>
    private async Task<(int ProcessId, DateTimeOffset ProcessStartedAt)?> CompleteRunAsync(
        Guid runId, string runDirectory, Guid taskId, DateTimeOffset processStartedAt, AgentResult result,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        // The closing notes block, if a work session wrote one, is recorded and removed here, where
        // the final message enters, so the handoff, the pull request summary, the park and failure
        // reasons and the dispute and reply paths below all read text that never carried it. A review,
        // pr-review or spike primary is returned untouched (TaskNoteCapture).
        result = await TaskNoteCapture.ExtractAndRecordAsync(
            store, logger, node.NodeId, runId, taskId, result, sessionId: null, sessionName: null, cancellationToken);
        await CaptureHandoffAsync(runId, runDirectory, result, cancellationToken);

        // Loaded here, ahead of the launch-hold decisions below, rather than inside the
        // document session further down where it used to live (independent pre-PR review, cycle
        // 1, conformance lens): whether this leg has already spent its one retry has to be known
        // BEFORE deciding whether to join a standing hold (see holdAlreadyStanding below), and
        // nothing writes to this run's own stream between this read and that decision.
        RunAggregate? run;
        await using (IQuerySession earlyQuery = store.QuerySession())
        {
            run = await earlyQuery.Events.AggregateStreamAsync<RunAggregate>(runId, token: cancellationToken);
        }

        // Mirrors FailRunAsync's own guard (task: a run can be killed without killing its task):
        // a result line landing on the stream right as h9k run kill ends the process is the same
        // race, just through the sawAnyResult branch instead of the no-result one — this run's own
        // terminal record, once one stands, must never be overwritten by a completion arriving
        // after it.
        if (run is { State.IsTerminal: true })
        {
            logger.LogInformation(
                "Run {RunId}: already {State} by the time its terminal result was read — not recording a completion over it",
                runId, run.State.Value);

            // The session still spent real tokens even though its own completion lost the race
            // to a kill (independent pre-PR review, cycle 2, adversarial lens): recording them
            // here, on their own, is the only chance this run's own enforced-spend accounting
            // ever gets at that observed cost — nothing else reads this dead session's
            // stream.jsonl back once the run has retired.
            await using IDocumentSession tokenSession = store.LightweightSession();
            tokenSession.Events.Append(runId, result.ToTokensRecorded(runId, now, run.Model));
            if (result.PermissionDenials is { Count: > 0 } lateDenials)
            {
                tokenSession.Events.Append(
                    runId, new RunPermissionDenialsRecorded(runId, PrimarySessionSlugFor(run), lateDenials, now));
            }

            await tokenSession.SaveChangesAsync(cancellationToken);
            return null;
        }

        // Budget-exhaustion is checked FIRST and excluded here, even though this classifies on
        // the zero-work SHAPE and never on message text otherwise (the 2026-09-07 outage's own
        // two causes, an expired credential and a GitHub fetch timeout, were already two
        // different strings, and the next cause will be a third): a usage-limit result can
        // itself carry this exact numeric shape, and the budget park below is the one place text
        // still wins, so isLaunchFailure has to already agree with that before the node-wide
        // hold below ever reads it (task: a session that exits at once with no work done is
        // treated as the node failing to launch sessions).
        bool isBudgetExhausted = result.IsError
            && result.Summary is { } observedSummary && BudgetExhaustionParser.IsBudgetExhausted(observedSummary);

        // A spike's own declared turn budget (task: TaskConstraints gains its first consumer),
        // read off the terminal result's own "subtype" rather than inferred from Turns crossing
        // the declared limit — the honest signal Claude Code itself reports, never guessed at
        // (independent pre-PR review, cycle 1, adversarial lens): without this, a build session
        // that hit its own --max-turns cap fell through to the generic error path below exactly
        // like an unrelated agent failure, discarded whatever findings it had written, and failed
        // the task outright — the opposite of SpikeVerdict.BudgetExhausted's own promise that a
        // budget-ended spike closes out normally. Loaded once, here, ahead of the session
        // transaction below, and reused rather than re-queried once more at the spike branch
        // further down.
        TaskDetails? spikeTask = await LoadSpikeTaskAsync(taskId, cancellationToken);
        bool isSpikeTurnBudgetExhausted = result is { IsError: true, Subtype: StreamJsonParser.MaxTurnsResultSubtype }
            && spikeTask is not null;

        // A mention follow-up's own hard turn cap (task 7ae690f5, PrReviewMentionFollowUpMaxTurns)
        // read back the identical honest way the spike branch above already reads its own budget:
        // off the terminal result's "error_max_turns" subtype, never inferred from Turns crossing
        // the declared limit. Checked ahead of the ordinary error-result retry branch below
        // (independent pre-PR review, cycle 1, both lenses): without this, the first max-turns
        // result fell through to that branch exactly like an unrelated agent error, and
        // PrimarySessionResumer.ResumeAsync resumed the session with Constraints?.MaxTurns — null
        // for every mention-minted task — so the retried session ran with no turn limit at all,
        // the cap doing nothing past its own first spend.
        bool isMentionFollowUpTurnBudgetExhausted = result is { IsError: true, Subtype: StreamJsonParser.MaxTurnsResultSubtype }
            && run is { PrReviewMentionCommentId: not null };
        bool isLaunchFailure = !isBudgetExhausted && !isSpikeTurnBudgetExhausted && !isMentionFollowUpTurnBudgetExhausted
            && result.IsError && LaunchFailureClassifier.IsLaunchFailure(result, _options.LaunchFailureMaxDuration);

        // Node-stream bookkeeping, deliberately BEFORE the run-stream transaction below (a
        // different stream) rather than after it: a crash between the two must never leave
        // RunDetails reading LaunchHeld while the node-wide hold itself is not yet standing —
        // that would let the dispatcher keep claiming new work into the same broken node, the
        // exact failure this feature exists to close. The reverse gap (the hold clears, or never
        // even needed to, and then the process dies before the run's own event lands) is the safe
        // direction: the run resumes into whatever it was doing and reports its own outcome fresh
        // (task: a session that exits at once with no work done is treated as the node failing to
        // launch sessions).
        // A launch failure under a bound account may be that account's own login, not the node: re-checked
        // first, and a failing check holds this run for the account and leaves the node-wide hold down.
        ClaudeAccountRefusedException? accountRefusal = isLaunchFailure
            ? await launchHold.RefusedAccountOnLaunchFailureAsync(runId, cancellationToken)
            : null;
        if (isLaunchFailure && accountRefusal is null)
        {
            await launchHold.RaiseOrJoinAsync(node.NodeId, runId, result.Summary ?? "(no message)", cancellationToken);
        }
        else if (LaunchFailureClassifier.RecordedTokens(result))
        {
            // Evidence is "this launch spent tokens", not merely "this launch did not match the
            // narrow zero-work shape" (independent pre-PR review, cycle 3, conformance lens,
            // criterion 3): a zero-token result that missed IsLaunchFailure for some other reason
            // — a slow credential refresh past LaunchFailureMaxDuration, or DurationMs recorded as
            // null — is not proof this node can launch a working session, and must leave a
            // standing hold alone rather than clear it on nothing.
            await launchHold.ClearIfEvidencedAsync(node.NodeId, processStartedAt, cancellationToken);
        }

        // A genuine error that is not itself the zero-work shape must still not spend this run's
        // one in-place retry resuming into a node a DIFFERENT run's own launch failure already
        // holds (independent pre-PR review, cycle 3, both lenses) — the resume would almost
        // certainly fail the identical way, and by the time it does, the one retry this run gets
        // is already gone, leaving its next genuine error nothing left to retry with. Decided
        // AFTER the raise/clear decision above so a clear this exact result just earned
        // (RecordedTokens) is reflected here too: only a hold that is STILL standing after that
        // decision counts. JoinIfActiveAsync checks and joins in one save, never raising, so a
        // clear landing in between leaves this an ordinary error rather than turning a genuine
        // error into a fresh hold's cause.
        //
        // Also excluded: a leg that has already spent its one retry (independent pre-PR review,
        // cycle 1, conformance lens, criterion 5, "the ordinary failure path stays unchanged") —
        // without this, a second consecutive error that would otherwise fail the run outright
        // joins a standing hold instead, parks rather than fails, and is later resumed with a
        // third attempt this leg was never supposed to get, misattributing its own genuine error
        // to the node.
        bool alreadyRetriedBuildLeg = run?.HasRetriedSessionError(RunSessionLeg.Build, cycle: null, lens: null) ?? false;
        bool holdAlreadyStanding = !isBudgetExhausted && !isSpikeTurnBudgetExhausted && !isMentionFollowUpTurnBudgetExhausted
            && !isLaunchFailure && result.IsError && !alreadyRetriedBuildLeg
            && await launchHold.JoinIfActiveAsync(node.NodeId, runId, cancellationToken);

        bool willRetryBuildSession;
        bool abandonedDuringCompletion = false;
        await using (IDocumentSession session = store.LightweightSession())
        {
            // The build session's own resolved model, as RunDispatched recorded it — read back
            // from the stream itself rather than re-resolved, since a re-resolution could
            // disagree with what this session actually ran on if the node's model configuration
            // changed mid-run.
            AgentModel model = run?.Model ?? AgentModel.Unknown;

            session.Events.Append(runId, new AgentSessionCompleted(runId, now));
            session.Events.Append(runId, result.ToTokensRecorded(runId, now, model));
            if (result.PermissionDenials is { Count: > 0 } denials)
            {
                session.Events.Append(runId, new RunPermissionDenialsRecorded(runId, PrimarySessionSlugFor(run), denials, now));
            }

            // Checked here, immediately after the tokens this session actually spent are
            // recorded above like any other completion, rather than before either append the
            // way an earlier version of this fix did (independent pre-PR review, cycle 1, both
            // lenses): the earlier placement discarded a completed session's entire observed
            // token spend, since nothing else ever reads this run's stream.jsonl back for a
            // daemon-dispatched run once it retires. An abandon landing after this run's
            // dispatch but before its completion must still win over every branch below — a
            // park invites an hourly retry sweep to relaunch a session, a retry spends this
            // leg's one resume on walked-away work, and a plain RunFailed leaves the run in a
            // state nothing here ever revisits — so this task's own abandonment retires the run
            // outright instead, now that its tokens are already accounted for.
            int? abandonedAtGeneration = run is null
                ? null
                : await GenerationFence.AllowsAsync(
                    session, logger, taskId, runId, run.LeaseGeneration, "to complete", cancellationToken,
                    refuseAbandonedTask: true)
                    ? null
                    : run.LeaseGeneration;

            willRetryBuildSession = false;
            if (abandonedAtGeneration is { } generation)
            {
                abandonedDuringCompletion = true;
                session.Events.Append(runId, new RunSuperseded(runId, generation, now));
            }
            else if (result.IsError && result.Summary is { } summary && BudgetExhaustionParser.IsBudgetExhausted(summary))
            {
                // External and clock-recoverable, not a machine or code fault (backlog 40): the
                // run parks with the task still Claimed — worktree and lease intact — instead of
                // failing. TokenBudgetRetryEngine's hourly sweep is what clears this.
                session.Events.Append(runId, new RunBudgetExhausted(runId, summary, now));
                logger.LogWarning(
                    "Run {RunId}: token budget exhausted — parked rather than failed; the daemon retries hourly. {Message}",
                    runId, summary);
            }
            else if (isSpikeTurnBudgetExhausted)
            {
                // Nothing further appended here on the run stream: this run's own
                // AgentSessionCompleted/TokensRecorded above already stand, and once this session
                // commits, the caller below hands off to SpikeEngine.EndOverBudgetAsync — the
                // identical finalize a wall-clock or live-token kill already reaches — which
                // records the task-level BudgetExhausted verdict and appends this run's own
                // RunCompleted itself. Recording a generic RunFailed/TaskFailed here first, the
                // way the ordinary error path below does, would be the exact defect this branch
                // exists to close: a declared turn cap doing its job read back as the task simply
                // failing.
            }
            else if (accountRefusal is not null)
            {
                // The primary session itself was refused; the AgentSessionCompleted above already moved the run to
                // Verifying, so the hold says so and the resume starts the session again rather than the gates.
                session.Events.Append(runId, new RunAccountHeld(
                    runId, accountRefusal.ConnectionId, accountRefusal.Message, now, PrimarySession: true));
            }
            else if (isLaunchFailure || holdAlreadyStanding)
            {
                // The node never actually launched a working session — not this run's own fault,
                // so it holds rather than failing or spending its one in-place retry. A node-wide
                // launch hold's own probe is what clears this, never a per-run timer. Reached
                // either because THIS session itself was the zero-work shape, or because a
                // DIFFERENT run's own launch failure already holds this node and resuming here
                // would only strand this run's one retry on a resume that cannot work yet.
                session.Events.Append(runId, new RunLaunchHeld(runId, result.Summary ?? "(no message)", now));
            }
            else if (isMentionFollowUpTurnBudgetExhausted)
            {
                // Ends the run outright rather than spending the ordinary error-result retry on
                // it: that retry's own resume carries no turn cap of its own for a mention-minted
                // task (Constraints is null), so letting this fall through would spend the cap
                // once and then run the resumed session unbounded — the exact defect this branch
                // exists to close. A capped run ending visibly, not a silent hang or an unbounded
                // resume, is what RunLauncher's own follow-up dispatch promises.
                session.Events.Append(runId, new RunFailed(runId, RunDetails.MentionFollowUpTurnBudgetExhausted, now));
                await AppendFencedTaskFailureAsync(
                    session, runId, taskId, RunDetails.MentionFollowUpTurnBudgetExhausted, now, cancellationToken);
            }
            else if (result.IsError && run is not null && !alreadyRetriedBuildLeg)
            {
                // The first error for the build session (task: a session that reports an error
                // result is retried once in place — measured 2026-09-05: bursty across only 18
                // distinct hours, the shape of a provider-side burst, not a code defect). Recorded
                // and saved below, in this same block, before the backoff wait even starts —
                // RetryBuildSessionAsync does the actual spawn afterward, in its own session —
                // so a crash mid-backoff leaves a run that already remembers its one retry was
                // spent, rather than events sitting unsaved in memory across a real-time wait.
                session.Events.Append(
                    runId, new RunSessionErrorRetried(runId, RunSessionLeg.Build, Cycle: null, Lens: null, result.Summary ?? "(no message)", now));
                willRetryBuildSession = true;
            }
            else if (result.IsError)
            {
                session.Events.Append(runId, new RunFailed(runId, "Agent reported an error result.", now));
                // One transaction with the run-stream events above (Copilot review, PR #30's
                // expectedVersion fix, kept atomic with them on purpose): splitting the
                // task-level write into its own session opened a window where a poller could
                // observe this run Failed while its task still read Claimed. Losing the
                // run-stream facts too on the rare lost generation race is the smaller cost.
                await AppendFencedTaskFailureAsync(session, runId, taskId, "Agent reported an error result.", now, cancellationToken);
            }

            try
            {
                await session.SaveChangesAsync(cancellationToken);
            }
            catch (EventStreamUnexpectedMaxEventIdException)
            {
                logger.LogInformation(
                    "Task {TaskId}: lost the generation race recording {Transition} for run {RunId} — a newer claim committed first",
                    taskId, nameof(TaskFailed), runId);
                return null;
            }
        }

        logger.LogInformation(
            "Run {RunId} agent session completed ({Input} input tokens = {Fresh} fresh + {CacheRead} cache-read + {CacheWrite} cache-write, {Output} output, error: {IsError})",
            runId,
            result.TotalInputTokens,
            result.InputTokens,
            result.CacheReadInputTokens,
            result.CacheCreationInputTokens,
            result.OutputTokens,
            result.IsError);

        if (abandonedDuringCompletion)
        {
            logger.LogInformation(
                "Run {RunId}: retired as superseded — task {TaskId} was abandoned before this session's "
                + "completion could be recorded",
                runId, taskId);
            return null;
        }

        if (isSpikeTurnBudgetExhausted)
        {
            // EndOverBudgetAsync recovers whatever the session had already written into its own
            // findings document (EnsureFindingsRecordedAsync's own job) before finalizing with
            // SpikeVerdict.BudgetExhausted — the identical path a wall-clock or live-token kill
            // reaches through KillOverBudgetRunAsync, just entered from this run's own natural
            // completion instead of a still-running process being torn down.
            logger.LogWarning(
                "Run {RunId}: the spike's own turn budget ({MaxTurns}) was crossed before it could finish — "
                + "recorded budget-exhausted rather than failed",
                runId, spikeTask!.Constraints?.MaxTurns);
            await spike.EndOverBudgetAsync(
                runId, taskId,
                $"the build session's own turn budget ({spikeTask.Constraints?.MaxTurns}) was crossed before "
                + "it could finish",
                cancellationToken);
            return null;
        }

        if (willRetryBuildSession)
        {
            (BuildSessionRetryOutcome Outcome, int ProcessId, DateTimeOffset ProcessStartedAt) retried =
                await RetryBuildSessionAsync(runId, taskId, cancellationToken);
            switch (retried.Outcome)
            {
                case BuildSessionRetryOutcome.Resumed:
                    logger.LogWarning(
                        "Run {RunId}: the primary session reported an error result — retried once in place (pid {ProcessId})",
                        runId, retried.ProcessId);
                    return (retried.ProcessId, retried.ProcessStartedAt);
                case BuildSessionRetryOutcome.ClaimMovedOn:
                    // Already retired with RunSuperseded inside ResumeBuildSessionErrorRetryAsync.
                    return null;
                case BuildSessionRetryOutcome.Held:
                    // Already held inside ResumeBuildSessionErrorRetryAsync, one of two ways: RunLaunchHeld from
                    // JoinLaunchHoldIfActiveAsync, because a different run's own launch failure raised the node-wide
                    // hold during this backoff, or RunAccountHeld, because the retry's spawn was refused for this
                    // run's Claude Code account. Either way the run waits instead of spending its one retry on a
                    // resume that could not work yet.
                    logger.LogInformation(
                        "Run {RunId}: the primary session's error retry was held instead of resumed after its backoff, for the node-wide launch hold or for its Claude Code account (the run's parked reason says which)",
                        runId);
                    return null;
                case BuildSessionRetryOutcome.SpawnFailed:
                default:
                    // The retry was already recorded as spent above; only the spawn itself
                    // failed (missing task/project docs, or the resumed spawn throwing) — a
                    // distinct reason from the plain agent error, so a reader can tell "the
                    // agent errored twice" apart from "the machinery never gave it a second
                    // chance" (RunDetails.ErrorResultRetryCouldNotResume's own doc).
                    await FailRunAsync(runId, taskId, RunDetails.ErrorResultRetryCouldNotResume, cancellationToken);
                    return null;
            }
        }

        // A pr-review task's primary session IS the adversarial review lens: there is no
        // diff of its own to gate, re-review, or open a pull request over, so it never
        // reaches the pre-PR pipeline below — PrReviewEngine takes over completely, and an
        // error result is already fully handled by the generic RunFailed/TaskFailed above.
        if (await IsPrReviewTaskAsync(taskId, cancellationToken))
        {
            if (!result.IsError)
            {
                // A mention follow-up's own single session is never the adversarial lens (idea
                // 2f079bcd): recording it there would leave a file DriveMentionFollowUpAsync never
                // reads sitting beside the addendum it actually writes, naming nothing real.
                if (await IsPrReviewMentionFollowUpAsync(runId, cancellationToken))
                {
                    await prReview.RecordMentionFollowUpResultAsync(runDirectory, result.Summary ?? string.Empty, cancellationToken);
                }
                else
                {
                    await prReview.RecordPrimarySessionResultAsync(runId, runDirectory, result.Summary ?? string.Empty, cancellationToken);
                }

                await prReview.ReviewAsync(runId, taskId, cancellationToken);
            }

            return null;
        }

        // A spike's own build session (task: a spike is a run, not a walk): gates run only for a
        // prototype (it must actually build and run); research and experiment run no gates at
        // all. Either way, SpikeEngine takes over from here — never ReviewEngine, never
        // PullRequestOpener — for its own fixed one-cycle-one-fix-lap review against the exit
        // criterion alone. A generic error result (any subtype but the turn-budget one already
        // handled above) is already fully handled by the RunFailed/TaskFailed path further up,
        // exactly as the pr-review branch's own comment says — spikeTask was loaded once, ahead
        // of that path, rather than re-queried here.
        if (spikeTask is not null)
        {
            if (!result.IsError)
            {
                await spike.RecordFindingsAsync(runDirectory, result.Summary ?? string.Empty, cancellationToken);

                bool gatesOk = !spikeTask.SpikeKind.RunsGates
                    || await verification.VerifyAsync(
                        runId, taskId, scopeSinceSha: null, InitialVerificationScopeReason, RunSessionLeg.Build,
                        cancellationToken);
                if (gatesOk)
                {
                    await spike.ReviewAsync(runId, taskId, cancellationToken);
                }
            }

            return null;
        }

        if (!result.IsError)
        {
            // Ahead of the dispute park below on purpose: a triage that also disputed one
            // genuinely undecidable thread still triaged every other thread first, and those
            // dispositions must land on the stream whether or not this run goes on to park.
            await RecordThreadTriageAsync(runId, taskId, result, cancellationToken);
            switch (await ParkedOnThreadDisputeAsync(runId, taskId, result, cancellationToken))
            {
                case ThreadDisputeOutcome.Parked:
                    return null;
                case ThreadDisputeOutcome.Stale:
                    // The fence already rejected this lane (Copilot review, PR #30):
                    // stopping here instead of falling through saves a verification cycle
                    // the review loop's own fence would only reject one step later anyway.
                    return null;
                case ThreadDisputeOutcome.NoDispute:
                    break;
            }
        }

        // The pre-PR pipeline (log #24): gates, then the independent review loop, and
        // only a merge-ready verdict lets the pull request open.
        if (!result.IsError
            && await verification.VerifyAsync(runId, taskId, scopeSinceSha: null, InitialVerificationScopeReason, RunSessionLeg.Build, cancellationToken)
            && await review.ReviewAsync(runId, taskId, cancellationToken))
        {
            await pullRequests.OpenAsync(runId, taskId, cancellationToken);
        }

        return null;
    }

    private static readonly string[] AdoptableDeliberateHeadlessStartStates =
        [RunState.Dispatched.Value, RunState.Running.Value];

    /// <summary>
    /// The running-daemon counterpart of <see cref="AdoptOrphansAsync"/> for a shape that sweep
    /// never sees at all (task: a do-now session launched by h9k task start is caught within
    /// seconds): a <c>h9k task start</c> claim's own run carries the same ceiling-exempt
    /// <see cref="Guid.Empty"/> NodeId an operator's own interactive claim does, so it is
    /// deliberately invisible to every ordinary <c>NodeId == nodeId</c> query — the whole point of
    /// that sentinel is "a human owns this, not a daemon". But unlike an interactive claim, nothing
    /// actually attends this one: the CLI process that launched it exits the moment the detached
    /// agent is confirmed alive (<c>HeadlessLaunch.SpawnDetached</c>'s own doc), so its session can
    /// finish and exit with no daemon and no human ever noticing — the origin incident this run
    /// closes (task ef2fefe5: a clean, one-commit session sat undelivered for an hour). Scoped to
    /// <see cref="RunDetails.DispatchingNodeId"/> rather than <see cref="RunDetails.NodeId"/>, the
    /// identical reasoning <see cref="SentinelPrReviewCandidatesAsync"/> already applies to its own
    /// sentinel widening: the sentinel itself carries no node identity, so without this a
    /// multi-node install sharing one database would let every node's daemon race to adopt the
    /// same claim.
    /// <para>
    /// Called every dispatch cycle, the same cadence <see cref="ResumeStrandedPipelinesAsync"/>
    /// already runs at (<c>DispatchLoop</c>'s own per-cycle loop) — not only at startup, since a
    /// session <c>h9k task start</c> just launched can finish and exit while this daemon is
    /// already running, and nothing else would ever notice. <see cref="RunDetails.ExitedUnattendedReason"/>
    /// being null is what keeps this from re-adopting (and re-checking the worktree of) a run this
    /// sweep already flagged on an earlier cycle — once one of the three levers the flag names
    /// moves <see cref="RunState"/> off Dispatched/Running, the state filter below stops matching
    /// it anyway, so this condition only ever matters for the brief window between flagging and
    /// that.
    /// </para>
    /// <para>
    /// This kind of claim never appends <see cref="RunProcessStarted"/> — <c>TaskStartCommand</c>
    /// records its own agent with <see cref="InteractiveSessionStarted"/> instead, the same event
    /// <c>h9k task drive</c> uses, so <see cref="RunDetails.ProcessId"/> is never set for it and a
    /// filter on that field matched nothing here in production (independent pre-PR review, cycle
    /// 1, both lenses). The pid instead comes off <see cref="RunDetails.ActiveSessions"/>'s own
    /// <see cref="AgentRole.Interactive"/> entry, exactly as <c>TaskPhaseComposer</c> already reads
    /// it. <see cref="RunDetails.RegisteredInteractiveSessionName"/> being null is the re-entry
    /// guard that decision needed: it stays null only while the run's own build-named session (the
    /// one <c>TaskStartCommand</c> launched) is the only one ever recorded, and flips the moment a
    /// human re-enters with <c>h9k task drive</c> under their own session name — a claim a human has
    /// since attached to must never have its own later, ordinary "closed the terminal" treated as
    /// this run kind's unattended exit (independent pre-PR review, cycle 1, adversarial lens: doing
    /// so would auto-deliver or flag the moment that operator's terminal closed, over a worktree
    /// they were still working, not one an unattended agent walked away from).
    /// </para>
    /// <para>
    /// That guard alone is not enough for a claim <c>h9k task delegate</c> has ever touched
    /// (independent pre-PR review, cycle 3, both lenses): a delegated contractor is recorded under
    /// this exact same machine-composed build-session name (<c>TaskDelegateCommand</c>'s own
    /// <see cref="SessionRoleName.Build"/> dispatch), so <see cref="RunDetails.RegisteredInteractiveSessionName"/>
    /// stays null for it too, and <see cref="RunDetails.ExitedUnattendedReason"/> is cleared the
    /// same way a human's own re-entry clears it. Without the <see cref="RunDetails.PhaseDelegations"/>
    /// filter below, a contractor's own exit would be adopted and treated as this run kind's own
    /// unattended exit, auto-delivering (or re-flagging) a claim <c>h9k task delegate</c> explicitly
    /// promises stays the operator's own to finish by hand with <c>h9k task drive</c>. Once a run has
    /// ever been delegated it is permanently out of this sweep's reach — the operator, not the
    /// platform, is the one who decides what a delegated phase's own exit means.
    /// </para>
    /// </summary>
    public async Task AdoptDeliberateHeadlessStartsAsync(CancellationToken cancellationToken)
    {
        await using IQuerySession query = store.QuerySession();
        Guid nodeId = node.NodeId;
        IReadOnlyList<RunDetails> candidates = await query.Query<RunDetails>()
            .Where(r => r.NodeId == Guid.Empty)
            .Where(r => r.DispatchingNodeId == nodeId)
            .Where(r => r.IsDeliberateHeadlessStart)
            .Where(r => r.ExitedUnattendedReason == null)
            .Where(r => r.RegisteredInteractiveSessionName == null)
            .Where(r => r.MatchesSql(
                "d.data ->> 'state' in (?, ?)",
                AdoptableDeliberateHeadlessStartStates[0], AdoptableDeliberateHeadlessStartStates[1]))
            .ToListAsync(cancellationToken);

        foreach (RunDetails run in candidates.Where(
            r => !_monitors.ContainsKey(r.Id) && r.PhaseDelegations.Count == 0))
        {
            ActiveSession? agentSession = run.ActiveSessions.SingleOrDefault(
                activeSession => activeSession.Role == AgentRole.Interactive);
            if (agentSession is not { StartedAt: { } startedAt })
            {
                // Nothing recorded to watch yet, or a bare pid with no start time to pair it
                // with (ActiveSession.StartedAt's own doc: never guessed at) — leave it for a
                // later cycle rather than monitoring a pid this sweep cannot honestly check.
                continue;
            }

            logger.LogInformation(
                "Run {RunId}: a deliberate headless start (h9k task start) with no monitor — watching for its "
                + "session to exit",
                run.Id);
            StartMonitoring(
                run.Id, run.RunDirectory, run.TaskId, agentSession.ProcessId, startedAt,
                cancellationToken, isDeliberateHeadlessStart: true);
        }
    }

    /// <summary>
    /// What a deliberate headless start's session actually left behind, decided the moment
    /// <see cref="MonitorAsync"/> observes it is over — a result line, or the process simply gone
    /// (task: a do-now session launched by h9k task start is caught within seconds). A null
    /// <paramref name="result"/> (the process vanished without ever writing one) is flagged
    /// needs-you unconditionally, before the tree is ever read — that signal is strictly weaker
    /// than an <c>IsError</c> result, not stronger, so it gets at least the same suspicion rather
    /// than being judged on whatever the worktree happens to hold (independent pre-PR review,
    /// cycle 1, conformance lens). Otherwise reuses <see cref="VerificationRunner.DetectStrandedWorkAsync"/>
    /// whole: the identical clean-tree-with-commits question <c>h9k task deliver</c> already
    /// answers by hand, rather than a second, independently maintained copy of the same git status
    /// and commit-count reads. Also confirms the worktree is actually checked out on
    /// <c>run.Branch</c> (<see cref="VerificationRunner.GetCurrentBranchAsync"/>), the same guard
    /// <c>h9k task deliver</c> runs by hand before it ever pushes — without it, a session that died
    /// mid-recompose rebase could leave a clean, committed, but DETACHED tree, which would gate one
    /// tree while the pipeline later pushes and opens a pull request over a different one
    /// (independent pre-PR review, cycle 1, both lenses). A clean tree on its claim branch, with
    /// commits beyond its base, is handed straight into the standard pipeline (gates, review, then
    /// push and pull request — this handler itself never pushes) via the same
    /// <see cref="AgentSessionCompleted"/> hand-off <c>h9k task deliver</c> itself uses, recorded as
    /// an automatic delivery with <see cref="RunDeliveredAutomatically"/>. Anything else —
    /// uncommitted files, no commits at all, the wrong branch checked out, a worktree this check
    /// could not even read, a process that vanished without reporting, or a plain error result —
    /// flags the task needs-you instead (<see cref="RunUnattendedExitFlagged"/>), naming what was
    /// found and whether <c>h9k task deliver</c> is confirmed to refuse on that same ground
    /// (<see cref="RunUnattendedExitFlagged.DeliverConfirmedRefuses"/>) rather than showing
    /// "building" indefinitely.
    /// </summary>
    private async Task HandleDeliberateHeadlessStartExitAsync(
        Guid runId, Guid taskId, string runDirectory, AgentResult? result, CancellationToken cancellationToken)
    {
        // The same split CompleteRunAsync makes, for the same reason: this is where a deliberate
        // headless start's (h9k task start) final message enters.
        if (result is not null)
        {
            result = await TaskNoteCapture.ExtractAndRecordAsync(
                store, logger, node.NodeId, runId, taskId, result, sessionId: null, sessionName: null, cancellationToken);
        }

        await using IDocumentSession session = store.LightweightSession();
        RunDetails? run = await session.LoadAsync<RunDetails>(runId, cancellationToken);
        TaskDetails? task = await session.LoadAsync<TaskDetails>(taskId, cancellationToken);
        if (run is null || task is null
            || (run.State != RunState.Dispatched && run.State != RunState.Running)
            || task.CurrentRunId != runId)
        {
            // Already moved on — delivered, released, handed back, or re-entered by a human
            // between this run's own dispatch and this moment. Nothing here is this sweep's to
            // decide any more.
            return;
        }

        ProjectDetails? project = await session.LoadAsync<ProjectDetails>(task.ProjectId, cancellationToken);
        if (project is null)
        {
            return;
        }

        // refuseAbandonedTask: true (Copilot review, PR #334): this is the h9k task
        // start/handback --now entry point VerificationRunner.VerifyCoreAsync's own Abandoned
        // check never sees — an ordinary headless dispatch always reaches that check through
        // CompleteRunAsync's non-error path, but a deliberate headless start's own exit is
        // routed here instead. Without this, identity alone still says yes (abandon never
        // clears CurrentRunId) and this run can go on to park on RunBudgetExhausted, flag
        // RunUnattendedExitFlagged, or even auto-deliver — every one of them leaving the run
        // live instead of ending it Superseded. A rejection here must retire the run itself,
        // the same reasoning ParkedOnThreadDisputeAsync's own rejection already documents:
        // returning bare would leave it pinned in Dispatched/Running with no monitor watching.
        if (!await GenerationFence.AllowsAsync(
            session, logger, taskId, runId, run.LeaseGeneration, "unattended-exit handling", cancellationToken,
            refuseAbandonedTask: true))
        {
            // Tokens are recorded here, unlike the plain error-result flagged branch further
            // down (whose own comment explains it defers to whichever human lever eventually
            // reads this run's stream.jsonl back): an abandoned task's run retires immediately,
            // right here, and none of deliver/release/abandon/handback ever follows to read it
            // (independent pre-PR review, cycle 1, both lenses) — this is the only chance this
            // session's own spend is ever recorded.
            object[] retireEvents =
            [
                .. result is not null ? (object[])[result.ToTokensRecorded(runId, DateTimeOffset.UtcNow, run.Model)] : [],
                new RunSuperseded(runId, task.LeaseGeneration, DateTimeOffset.UtcNow),
            ];
            session.Events.Append(runId, retireEvents);
            await session.SaveChangesAsync(cancellationToken);
            logger.LogInformation(
                "Run {RunId}: retired as superseded — task {TaskId} is Abandoned, so its deliberate headless "
                + "start's unattended exit is never flagged, parked, or auto-delivered",
                runId, taskId);
            return;
        }

        // Deferred until every "is this run still mine" guard above has passed (independent
        // pre-PR review, cycle 3, adversarial lens): writing the handoff artifact unconditionally
        // at the top of this method could overwrite one a concurrent h9k task deliver had just
        // written for the very same run — deliver's own WriteHandoffAsync landing between this
        // handler starting and its guards running would otherwise have its human-typed handoff
        // silently replaced by the agent's own parsed one, or by an empty file when the agent's
        // final message carried no handoff block at all. Still not fully race-free — a deliver
        // landing in the narrow window between the checks above and this write can still lose —
        // but every guard this handler has to offer runs first, rather than none of them.
        if (result is not null)
        {
            await CaptureHandoffAsync(runId, runDirectory, result, cancellationToken);
        }

        // The write-time half of the fence (GenerationFence.LoadFencedAsync's own doc), applied
        // to the RUN's own stream rather than the task's: this handler never writes the task
        // stream itself, so LoadFencedAsync's task-level expectedVersion has nothing to pin here,
        // but the race is just as real one level down. DetectStrandedWorkAsync below shells out to
        // git for up to a couple of seconds — long enough for a concurrent h9k task release,
        // abandon, or handback to land RunSuperseded on this exact run stream in that window.
        // Pinning the version observed right now and appending with expectedVersion makes that
        // race lose the write, the same "lost the generation race" outcome AllowsAsync above
        // already logs, instead of silently landing AgentSessionCompleted on top of a run the task
        // had already moved on from (independent pre-PR review, cycle 1, both lenses: the two
        // catch blocks below were unreachable before this, since every append here was
        // unversioned).
        StreamState? runStreamState = await session.Events.FetchStreamStateAsync(runId, cancellationToken);
        if (runStreamState is null)
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;

        // Checked before the tree is ever read (independent pre-PR review, cycle 3, both lenses):
        // AGENTS.md's own "commit as you go" rule means a checkpoint commit can already sit on a
        // clean tree by the time the provider reports an error — a budget exhaustion chief among
        // them — so an error result and a deliverable-looking worktree are not mutually exclusive.
        // CompleteRunAsync branches on IsError for exactly this reason before it ever looks at the
        // tree; this unattended shape has to as well, rather than judge solely on what the tree
        // happened to hold at the moment the agent died.
        if (result is { IsError: true })
        {
            if (result.Summary is { } summary && BudgetExhaustionParser.IsBudgetExhausted(summary))
            {
                // Mirrors CompleteRunAsync's own identical park: external and clock-recoverable
                // (backlog 40), not a reason to auto-deliver or flag needs-you. AgentSessionCompleted's
                // DeliveredByNodeId moves this run's NodeId off the ceiling-exempt sentinel onto the
                // dispatching node's own real id, the same convention the clean-tree branch below
                // uses — from there TokenBudgetRetryEngine's own plain NodeId == nodeId sweep already
                // finds and resumes it hourly like any other daemon-owned parked run, so no sentinel
                // widening of that sweep is needed for this shape.
                object[] budgetEvents =
                [
                    new AgentSessionCompleted(runId, now, run.DispatchingNodeId),
                    result.ToTokensRecorded(runId, now, run.Model),
                    new RunBudgetExhausted(runId, summary, now),
                ];
                session.Events.Append(runId, expectedVersion: runStreamState.Version + budgetEvents.Length, budgetEvents);
                try
                {
                    await session.SaveChangesAsync(cancellationToken);
                }
                catch (EventStreamUnexpectedMaxEventIdException)
                {
                    logger.LogInformation(
                        "Task {TaskId}: lost the generation race parking run {RunId} on token-budget exhaustion "
                        + "— a newer claim committed first",
                        taskId, runId);
                    return;
                }

                logger.LogWarning(
                    "Run {RunId}: a deliberate headless start's session hit a token budget exhaustion — parked "
                    + "rather than delivered; the daemon retries hourly. {Message}",
                    runId, summary);
                return;
            }

            // Every other error result: left exactly where it is and flagged needs-you, the same
            // as an unreadable or undeliverable tree below — tokens are deliberately not recorded
            // here, mirroring the flagged branch's own reasoning, since whichever of the human
            // levers this flag names ends up retiring the run will read this same stream.jsonl
            // back exactly once.
            string errorReason =
                "a deliberate headless start (h9k task start, or h9k task handback --now) launched this "
                + "session unattended; it exited with an error result rather than completing normally, so the "
                + "platform could not confirm the work was safe to deliver automatically."
                + (result.Summary.IsNotBlank() ? $" The agent reported: {result.Summary}" : string.Empty);
            // DeliverConfirmedRefuses: false — this branch never looks at the worktree at all, so
            // there is no ground on which h9k task deliver's own tree check is confirmed to refuse;
            // the tree left behind by an error result may well be perfectly clean and committed
            // (independent pre-PR review, cycle 3, adversarial lens).
            session.Events.Append(
                runId, expectedVersion: runStreamState.Version + 1,
                new RunUnattendedExitFlagged(runId, errorReason, now, DeliverConfirmedRefuses: false));
            try
            {
                await session.SaveChangesAsync(cancellationToken);
            }
            catch (EventStreamUnexpectedMaxEventIdException)
            {
                logger.LogInformation(
                    "Task {TaskId}: lost the generation race flagging run {RunId}'s unattended exit — a newer "
                    + "claim committed first",
                    taskId, runId);
                return;
            }

            logger.LogWarning(
                "Run {RunId}: a deliberate headless start's session exited with an error result — flagged "
                + "needs-you rather than delivered automatically",
                runId);
            return;
        }

        if (result is null)
        {
            // The process itself vanished without ever writing a result line — killed, crashed, or
            // the machine went down. Strictly weaker than an IsError result above (the agent never
            // even got the chance to say it considered the work finished), so this is flagged
            // unconditionally rather than judged on the tree it happens to leave behind: a
            // checkpoint commit landing moments before the process died can leave a perfectly
            // clean, committed tree that was never actually finished (independent pre-PR review,
            // cycle 1, conformance lens).
            string deadProcessReason =
                "a deliberate headless start (h9k task start, or h9k task handback --now) launched this "
                + "session unattended; its process ended without ever reporting a result — killed, crashed, "
                + "or the machine went down before it had the chance — so the platform could not confirm the "
                + "work was actually finished on purpose, and left it flagged rather than judging automatic "
                + "delivery on the worktree alone.";
            session.Events.Append(
                runId, expectedVersion: runStreamState.Version + 1,
                new RunUnattendedExitFlagged(runId, deadProcessReason, now, DeliverConfirmedRefuses: false));
            try
            {
                await session.SaveChangesAsync(cancellationToken);
            }
            catch (EventStreamUnexpectedMaxEventIdException)
            {
                logger.LogInformation(
                    "Task {TaskId}: lost the generation race flagging run {RunId}'s unattended exit — a newer "
                    + "claim committed first",
                    taskId, runId);
                return;
            }

            logger.LogWarning(
                "Run {RunId}: a deliberate headless start's process ended without ever reporting a result — "
                + "flagged needs-you rather than judged on the worktree alone",
                runId);
            return;
        }

        VerificationRunner.StrandedWorkCheck check =
            await verification.DetectStrandedWorkAsync(run, task, project, cancellationToken);

        // DetectStrandedWorkAsync counts commits and reads status against whatever HEAD happens
        // to be — it never confirms HEAD is actually run.Branch. h9k task deliver runs this exact
        // extra guard by hand before it ever pushes (TaskDeliverCommand.cs), because a clean,
        // committed, but DETACHED tree — a session that died mid-recompose rebase, between
        // applied picks — would otherwise sail through the check above and let the pipeline gate
        // one tree while PullRequestOpener pushes and opens a pull request over a different,
        // pre-rebase one (independent pre-PR review, cycle 1, both lenses). Null — git could not
        // answer at all — is never treated as a confirmed match: a `git branch --show-current`
        // that fails on its own (a separate subprocess invocation from DetectStrandedWorkAsync's
        // own reads, not part of the same atomic check) leaves which branch is checked out
        // genuinely unobserved, and auto-delivering on an unobserved branch reopens the exact
        // gate-one-tree/ship-another race this guard exists to close (independent pre-PR review,
        // cycle 2, adversarial lens). Only an actual reported value equal to run.Branch counts as
        // on-claim-branch, the same "never guess" convention DetectStrandedWorkAsync's own reads
        // already follow.
        string? currentBranch = await VerificationRunner.GetCurrentBranchAsync(run.WorktreePath, cancellationToken);
        bool onClaimBranch = currentBranch == run.Branch;

        if (check.Observed && check.FailureReason is null && onClaimBranch)
        {
            string reason =
                "a deliberate headless start (h9k task start, or h9k task handback --now) launched this "
                + "session unattended; it exited with a clean, committed tree, so the platform delivered it "
                + "automatically rather than leaving it undelivered.";
            // Only on this path: an automatic delivery skips every one of the four human levers
            // (deliver, release, abandon, handback) that would otherwise read this run's own
            // stream.jsonl back through HeadlessTokenRecovery/TaskDeliverCommand.ReadHeadlessResult
            // — this is the only chance anything ever gets to record its token spend, mirroring
            // TaskDeliverCommand's own identical pairing of these two events for an attended
            // delivery. The flagged path below deliberately leaves this to whichever of those four
            // levers the human ends up using instead: every one of them already reads the same
            // file, and recording it here too would double it (independent pre-PR review, cycle 1,
            // adversarial lens).
            object[] events =
            [
                .. result is not null ? (object[])[result.ToTokensRecorded(runId, now, run.Model)] : [],
                new RunDeliveredAutomatically(runId, now, reason),
                // The delivering node's own id, exactly as h9k task deliver's own hand-off records
                // it (AgentSessionCompleted.DeliveredByNodeId's own doc): from here the run travels
                // the identical daemon-driven pipeline a headless dispatch's own completion hands
                // into, and NodeLoad's own ceiling measurement counts strictly by NodeId.
                new AgentSessionCompleted(runId, now, run.DispatchingNodeId),
            ];
            session.Events.Append(runId, expectedVersion: runStreamState.Version + events.Length, events);
            try
            {
                await session.SaveChangesAsync(cancellationToken);
            }
            catch (EventStreamUnexpectedMaxEventIdException)
            {
                logger.LogInformation(
                    "Task {TaskId}: lost the generation race delivering run {RunId} automatically — a newer "
                    + "claim committed first",
                    taskId, runId);
                return;
            }

            logger.LogInformation(
                "Run {RunId}: a deliberate headless start's session exited unattended with a clean, committed "
                + "tree — delivered automatically",
                runId);
            return;
        }

        // Whether h9k task deliver, run against this exact tree right now, is confirmed to refuse
        // on the same ground this flag just found — the composers (AttentionComposer,
        // TaskPhaseComposer) read this to decide whether deliver belongs in the levers they advise
        // (independent pre-PR review, cycle 1, both lenses: a blanket "never deliver" contradicted
        // the two variants below where deliver does not refuse outright). True only for the two
        // variants TaskDeliverCommand's own checks are guaranteed to reject: a confirmed branch
        // mismatch (TaskDeliverCommand.cs's own currentBranch != run.Branch check) and a
        // definitively bad tree (uncommitted files or no commits beyond base — the same
        // DetectStrandedWorkAsync check deliver itself runs). False for a branch git could not
        // observe, or a git status it could not read either — both cases where TaskDeliverCommand
        // only warns and proceeds rather than refusing, so deliver may in fact succeed there.
        bool deliverConfirmedRefuses = currentBranch is not null
            && (!onClaimBranch || (check.Observed && check.FailureReason is not null));
        string flaggedReason = currentBranch is null
            ? "a deliberate headless start (h9k task start, or h9k task handback --now) launched this "
              + "session unattended; the platform could not read which branch the worktree was left checked "
              + "out to, so it could not confirm the tree it would gate and open a pull request over is the "
              + $"tree the session actually left behind. Check out '{run.Branch}' in the worktree, then use "
              + "whichever of h9k task deliver, handback, or release fits."
            : !onClaimBranch
            ? "a deliberate headless start (h9k task start, or h9k task handback --now) launched this "
              + "session unattended; the worktree was left checked out to "
              + (currentBranch.Length == 0 ? "a detached commit" : $"'{currentBranch}'")
              + $", not its claim branch '{run.Branch}', so the platform could not confirm the tree it would "
              + "gate and open a pull request over is the tree the session actually left behind. Check out "
              + $"'{run.Branch}' in the worktree, then use whichever of h9k task deliver, handback, or "
              + "release fits."
            : check.Observed
                ? check.FailureReason!
                : "the platform could not read the worktree's git status after the session exited, so it could "
                  + "not confirm the tree was safe to deliver automatically";
        session.Events.Append(
            runId, expectedVersion: runStreamState.Version + 1,
            new RunUnattendedExitFlagged(runId, flaggedReason, now, deliverConfirmedRefuses));
        try
        {
            await session.SaveChangesAsync(cancellationToken);
        }
        catch (EventStreamUnexpectedMaxEventIdException)
        {
            logger.LogInformation(
                "Task {TaskId}: lost the generation race flagging run {RunId}'s unattended exit — a newer "
                + "claim committed first",
                taskId, runId);
            return;
        }

        logger.LogWarning(
            "Run {RunId}: a deliberate headless start's session exited unattended and could not be delivered "
            + "automatically — flagged needs-you. {Reason}",
            runId, flaggedReason);
    }

    /// <summary>
    /// What the build session's error-result retry attempt produced, once its guard-and-spawn
    /// leg (<see cref="ResumeBuildSessionErrorRetryAsync"/>) has run.
    /// </summary>
    private enum BuildSessionRetryOutcome
    {
        /// <summary>The resumed session spawned; the caller keeps tailing it under the new process identity.</summary>
        Resumed,
        /// <summary>
        /// The task's claim moved on before the spawn (an abandon, a lease-expiry
        /// requeue-and-reclaim, or any other release) — nothing here was left to resume, and
        /// the run has already been retired with <see cref="RunSuperseded"/> rather than
        /// failed, since the agent's own error is not what ended this run's lifecycle.
        /// </summary>
        ClaimMovedOn,
        /// <summary>The spawn itself could not happen (missing docs, or the resume threw) — the caller fails the run exactly as before.</summary>
        SpawnFailed,
        /// <summary>
        /// Held rather than resumed: its Claude Code account was refused (the run is now
        /// <see cref="RunAccountHeld"/>), or a different run's launch failure raised the node-wide hold while this leg's own backoff
        /// was still waiting (task: a session that exits at once with no work done is treated as
        /// the node failing to launch sessions, criterion 2) — this run joined the hold instead of
        /// spending its one retry on a resume that could not work yet.
        /// </summary>
        Held,
    }

    /// <summary>
    /// The actual "--resume" spawn for the build session's error-result retry, split out from
    /// the event append above so the "this leg's one retry is spent" fact is durably saved
    /// BEFORE the backoff wait even starts: a crash during the wait then resumes into a run
    /// that already remembers the retry happened, rather than one where it and the primary
    /// session's own completion facts sat unsaved in memory across a real-time delay.
    /// </summary>
    private async Task<(BuildSessionRetryOutcome Outcome, int ProcessId, DateTimeOffset ProcessStartedAt)> RetryBuildSessionAsync(
        Guid runId, Guid taskId, CancellationToken cancellationToken)
    {
        await RetryBackoffDelay(_options.SessionErrorRetryBackoff, cancellationToken);
        if (await JoinLaunchHoldIfActiveAsync(runId, cancellationToken))
        {
            return (BuildSessionRetryOutcome.Held, 0, default);
        }

        return await ResumeBuildSessionErrorRetryAsync(runId, taskId, cancellationToken);
    }

    /// <summary>
    /// Checked immediately after an in-place error retry's own backoff wait, before the resumed
    /// spawn (task: a session that exits at once with no work done is treated as the node failing
    /// to launch sessions, criterion 2: "every in-place error retry waits on the hold instead of
    /// its own SessionErrorRetryBackoff timer") — a DIFFERENT run's launch failure can raise the
    /// node-wide hold at any point during this run's own wait, and relaunching into it anyway
    /// would spend this run's one retry on a resume that cannot work yet (independent pre-PR
    /// review, cycle 1, conformance lens). Deliberately never called from inside
    /// <see cref="ResumeBuildSessionErrorRetryAsync"/> itself: that method is also
    /// <see cref="ResumeLaunchHeldRunAsync"/>'s own resume path, which must be allowed to spawn
    /// precisely because the hold IS standing — a blanket check there would refuse its own probe.
    /// Tokens were already recorded before the backoff wait started (this same leg's own
    /// <see cref="RunSessionErrorRetried"/> append), so only <see cref="RunLaunchHeld"/> is
    /// appended here, never a second <see cref="TokensRecorded"/> for a session that spent none.
    /// </summary>
    private async Task<bool> JoinLaunchHoldIfActiveAsync(Guid runId, CancellationToken cancellationToken)
    {
        if (!await launchHold.JoinIfActiveAsync(node.NodeId, runId, cancellationToken))
        {
            return false;
        }

        await using IDocumentSession session = store.LightweightSession();
        session.Events.Append(
            runId,
            new RunLaunchHeld(
                runId,
                "a different run's own launch failure raised the node-wide launch hold during this run's error-retry backoff",
                DateTimeOffset.UtcNow));
        await session.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// The guard-and-spawn core of the build session's error-result retry, apart from the
    /// backoff wait itself: <see cref="AdoptOrphansAsync"/> calls this directly, with no second
    /// backoff, for a run whose retry was durably recorded (<see cref="RunDetails.PendingBuildSessionErrorRetry"/>)
    /// but never actually resumed before the daemon restarted — the elapsed downtime already
    /// stands in for the wait, and adoption must not block startup behind another full backoff.
    /// </summary>
    private async Task<(BuildSessionRetryOutcome Outcome, int ProcessId, DateTimeOffset ProcessStartedAt)> ResumeBuildSessionErrorRetryAsync(
        Guid runId, Guid taskId, CancellationToken cancellationToken)
    {
        await using IDocumentSession session = store.LightweightSession();
        RunDetails? runDetails = await session.LoadAsync<RunDetails>(runId, cancellationToken);
        TaskDetails? task = await session.LoadAsync<TaskDetails>(taskId, cancellationToken);
        ProjectDetails? project = task is null
            ? null
            : await session.LoadAsync<ProjectDetails>(task.ProjectId, cancellationToken);
        if (runDetails is null || task is null || project is null)
        {
            return (BuildSessionRetryOutcome.SpawnFailed, 0, default);
        }

        if (task.State != TaskState.Claimed || task.CurrentRunId != runId)
        {
            // The claim moved on during the backoff wait — h9k task abandon, a lease-expiry
            // requeue-and-reclaim, or any other release — the same guard
            // TokenBudgetRetryEngine.RetryOneAsync already applies before its own resume spawn
            // (adversarial pre-PR review, cycle 1): there is nothing here left to resume, and
            // spawning anyway would double-book a worktree this task no longer owns. Retiring
            // the run explicitly, rather than returning and leaving it live at Verifying with
            // no monitor, mirrors every other generation-fence rejection in this file
            // (ParkedOnThreadDisputeAsync, RetireStaleAdoptionCandidateAsync) — a bare return
            // would otherwise pin a NodeLoad slot and an AdoptOrphansAsync candidate forever,
            // since Verifying with the retry already spent reads as "the work is done" to
            // every reader that does not separately check PendingBuildSessionErrorRetry.
            session.Events.Append(runId, new RunSuperseded(runId, task.LeaseGeneration, DateTimeOffset.UtcNow));
            await session.SaveChangesAsync(cancellationToken);
            logger.LogInformation(
                "Run {RunId}: retired as superseded — the error-result retry found it was no longer task {TaskId}'s current generation",
                runId, taskId);
            return (BuildSessionRetryOutcome.ClaimMovedOn, 0, default);
        }

        try
        {
            SpawnedAgent agent = await primarySessionResumer.ResumeAsync(
                session, runDetails, task, project, AgentPromptBuilder.BuildSessionErrorRetry(task), cancellationToken);
            await session.SaveChangesAsync(cancellationToken);
            return (BuildSessionRetryOutcome.Resumed, agent.ProcessId, agent.StartedAt);
        }
        catch (ClaudeAccountRefusedException refusal)
        {
            // Held, never failed and never moved onto another login: the account monitor resumes the
            // run through ResumeLaunchHeldRunAsync once the account's check passes.
            logger.LogWarning("Run {RunId}: primary session held, its Claude Code account was refused: {Reason}", runId, refusal.Message);
            await ClaudeAccountHolds.HoldRunAsync(store, runId, refusal, primarySession: true, cancellationToken);
            return (BuildSessionRetryOutcome.Held, 0, default);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Run {RunId}: error-result retry spawn failed — failing the run instead", runId);
            return (BuildSessionRetryOutcome.SpawnFailed, 0, default);
        }
    }

    /// <summary>
    /// Distinguishes "nothing to park" from "would have parked, but this generation is
    /// stale" (Copilot review, PR #30): <see cref="CompleteRunAsync"/> treated both as the
    /// same false and fell through to a verification cycle a stale lane has no business
    /// spending — the later review-loop fence would only reject it one step further in.
    /// </summary>
    private enum ThreadDisputeOutcome { NoDispute, Parked, Stale }

    /// <summary>
    /// Reads the follow-up's own triage off its closing summary and appends
    /// <see cref="ReviewThreadsTriaged"/> when it triaged anything — the after-the-fact answer to
    /// what closeout only asked as a count (task: every review thread on a pull request gets a
    /// triage disposition before any fix work).
    /// <para>
    /// Gated on the same prompt-selection condition <see cref="ParkedOnThreadDisputeAsync"/>'s own
    /// doc reads back from <c>RunLauncher</c>, but as an allow-list rather than a deny-list: only
    /// <c>BuildFollowUp</c> teaches the <c>THREAD DISPOSITION:</c> marker, and
    /// <c>RunLauncher</c>'s own prompt-selection condition routes every kind other than
    /// <see cref="FollowUpKind.ReviewFeedback"/> and <see cref="FollowUpKind.Unknown"/> (reopens
    /// recorded before this vocabulary existed, treated the same as <c>ReviewFeedback</c>) to a
    /// different prompt — so this is a no-op for a CI-fix, a rebase, a stacked replay, or a
    /// changes-requested-review lap. A deny-list here would silently miss a future follow-up kind
    /// the same way one already missed <see cref="FollowUpKind.StackReplay"/> (cycle-1 pre-PR
    /// review, adversarial finding); an allow-list fails closed instead of open the next time
    /// <c>RunLauncher</c> grows a kind. Reading a marker-less summary for the marker would either
    /// never match (nobody taught it) or, for a changes-requested lap, misread its own differently
    /// shaped <c>DISAGREEMENT:</c> blocks as thread triage they are not. A run that carries no
    /// marker at all — a plain build, or a follow-up whose triage genuinely found nothing to say —
    /// appends nothing, which is the same "no moving parts on the happy path" shape every other
    /// marker parser in this file already keeps.
    /// </para>
    /// </summary>
    private async Task RecordThreadTriageAsync(
        Guid runId, Guid taskId, AgentResult result, CancellationToken cancellationToken)
    {
        IReadOnlyList<ReviewThreadOutcome> outcomes = ReviewResultParser.ParseThreadDispositions(result.Summary);
        if (outcomes.Count == 0)
        {
            return;
        }

        await using IDocumentSession session = store.LightweightSession();
        RunDetails? run = await session.LoadAsync<RunDetails>(runId, cancellationToken);
        if (run is null || !run.IsFollowUp)
        {
            return;
        }

        TaskDetails? task = await session.LoadAsync<TaskDetails>(taskId, cancellationToken);
        if (task is null
            || (task.FollowUpKind != FollowUpKind.ReviewFeedback && task.FollowUpKind != FollowUpKind.Unknown))
        {
            return;
        }

        if (!await GenerationFence.AllowsAsync(
            session, logger, taskId, runId, run.LeaseGeneration, nameof(ReviewThreadsTriaged), cancellationToken))
        {
            // Stale lane: the run itself is already being retired by whichever caller lost the
            // race (ParkedOnThreadDisputeAsync's own rejection, or the fenced completion above),
            // so there is nothing for this purely informational append to do but skip.
            return;
        }

        session.Events.Append(runId, new ReviewThreadsTriaged(runId, outcomes, DateTimeOffset.UtcNow));
        // A fix reply into a person's thread that the session's own triage calls a decline or a
        // route is withheld as the triage lands, in the same write: the push step re-judges it on
        // the same evidence, so it stays withheld if the run parks and later resumes to push.
        IReadOnlyList<(HeldReplyRecord Held, ReviewThreadDisposition Triaged)> contradicted =
            HeldReplyPoster.ContradictedByTriage(run, outcomes);
        foreach ((HeldReplyRecord held, ReviewThreadDisposition triaged) in contradicted)
        {
            session.Events.Append(runId, new ReviewReplyWithheld(
                runId, held.ReplyId, HeldReplyPoster.ContradictionReason(triaged), DateTimeOffset.UtcNow));
        }

        await session.SaveChangesAsync(cancellationToken);
        WarnOnContradictedReplyClaims(run, outcomes, contradicted);
        logger.LogInformation(
            "Run {RunId}: triaged {Count} review thread(s) ({Fix} fix, {Decline} decline, {Route} route)",
            runId, outcomes.Count,
            outcomes.Count(outcome => outcome.Disposition == ReviewThreadDisposition.Fix),
            outcomes.Count(outcome => outcome.Disposition == ReviewThreadDisposition.Decline),
            outcomes.Count(outcome => outcome.Disposition == ReviewThreadDisposition.Route));
    }

    /// <summary>
    /// The one check that makes the posting path's self-reported half observable (task: a
    /// review-feedback follow-up never answers a human reviewer in the owner's name on its own).
    /// <c>h9k pr reply</c> refuses a human-authored thread on a decline or a route, so a session
    /// set on answering one anyway has to claim <c>--disposition fix</c> — and then, minutes
    /// later, write the honest <c>THREAD DISPOSITION:</c> block for the same thread. Comparing
    /// the two is what turns that into something a person can find.
    /// <para>
    /// A fix reply now waits for the platform's push (task: a review-feedback lap's fix reply posts
    /// only after the platform's push has moved the pull request's head), so this check runs
    /// BEFORE the reply is posted and can act on it: a held fix reply into a person's thread that
    /// the triage calls a decline or a route is withheld, and the log names the thread and says
    /// so. The push step re-judges every held reply against the same triage, so a withheld reply
    /// stays withheld if the run parks and later resumes to push. The warning for a reply already
    /// posted is all that is left to do about one: failing the run would punish the pull request
    /// for what the session did and would still not unsay the words.
    /// </para>
    /// </summary>
    private void WarnOnContradictedReplyClaims(
        RunDetails run, IReadOnlyList<ReviewThreadOutcome> outcomes,
        IReadOnlyList<(HeldReplyRecord Held, ReviewThreadDisposition Triaged)> withheld)
    {
        // A fix reply into a person's thread now waits for the push, so the common contradiction is
        // caught before anything reaches GitHub: the reply is withheld, and the log says so.
        foreach ((HeldReplyRecord held, ReviewThreadDisposition triaged) in withheld)
        {
            logger.LogWarning(
                "Run {RunId}: a fix reply held for human-authored thread {ThreadId} claimed disposition fix, "
                + "and the session's own closing triage recorded it as {Disposition} — the reply was withheld "
                + "and will not post, because it should have been drafted and parked under the owner's eye",
                run.Id, held.ThreadId, triaged.Value);
        }

        // A reply recorded as posted before holds existed, or one the daemon posted on an earlier
        // pass of this run, can still contradict a later triage; there is nothing left to
        // withhold, so it stays the warning it always was.
        foreach (ReviewThreadReplyRecord posted in run.ReviewThreadRepliesPosted.Where(
            reply => reply.ThreadIsHumanAuthored && reply.Disposition == ReviewThreadDisposition.Fix))
        {
            ReviewThreadOutcome? triaged = outcomes.FirstOrDefault(outcome =>
                string.Equals(outcome.ThreadId, posted.ThreadId, StringComparison.Ordinal));
            if (triaged is not null
                && (triaged.Disposition == ReviewThreadDisposition.Decline
                    || triaged.Disposition == ReviewThreadDisposition.Route))
            {
                logger.LogWarning(
                    "Run {RunId}: a reply posted into human-authored thread {ThreadId} claimed disposition "
                    + "fix, and the session's own closing triage recorded it as {Disposition} — a reply that "
                    + "should have been drafted and parked reached the reviewer under the owner's login",
                    run.Id, posted.ThreadId, triaged.Disposition.Value);
            }
        }
    }

    /// <summary>
    /// A follow-up that met a review thread it could not honestly judge parks the run for
    /// the human instead of pushing (Decisions Log #62). The never-loop rule the pre-PR fix
    /// session already runs on, applied to a reviewer's thread: one honest attempt, and a
    /// design disagreement goes to a person with both positions recorded rather than being
    /// settled by whichever side the agent found more persuasive.
    /// <para>
    /// Read only from the follow-up runs that were ASKED the question, because a marker in
    /// any other session's summary is text, not an answer. That is narrower than "this is a
    /// follow-up": the closeout monitor dispatches two kinds, and only the review-feedback
    /// prompt teaches this vocabulary, so a CI-fix session quoting the skill file's marker
    /// line would otherwise park a run with a dispute reason pointing at a CI narrative. The
    /// gate is <c>RunLauncher</c>'s own prompt-selection condition read back — FailingChecks
    /// got BuildFixChecks, Rebase got BuildRebase, ReviewRequestedChanges got
    /// BuildReviewRequestedChanges, and everything else (including the Unknown
    /// of reopens recorded before the vocabulary existed) got BuildFollowUp — so the runs that
    /// may park are exactly the runs that were taught how, off the same field that chose the
    /// prompt. Three of those four teach the marker and may park; only the CI-fix prompt does
    /// not.
    /// </para>
    /// <para>
    /// The dispute marker is the entry condition for three of the four questions below, and NOT
    /// the only one: a lap that owes a person an answer is read off its <c>THREAD DISPOSITION:</c>
    /// triage as well, because that debt exists whether or not the session also remembered to
    /// close <c>RESOLUTION: disputed</c>. That is what makes this half of the park the daemon's
    /// enforcement rather than a rule the prompt asks for and nothing checks — see
    /// <see cref="HumanThreadReplyDrafts"/> for the two sources and what each carries.
    /// </para>
    /// <para>
    /// The park reuses <see cref="ReviewParked"/> whole: it already surfaces as NeedsHuman,
    /// keeps the lease refreshed through adoption, and is resolved with h9k review resolve.
    /// It lands from Verifying rather than UnderReview, which is what tells that resolution
    /// to re-enter at the gates instead of reporting merge-ready (RunAggregate.ParkedFromState).
    /// </para>
    /// </summary>
    private async Task<ThreadDisputeOutcome> ParkedOnThreadDisputeAsync(
        Guid runId, Guid taskId, AgentResult result, CancellationToken cancellationToken)
    {
        bool disputed = ReviewResultParser.ParseFixOutcome(result.Summary) == ReviewFixOutcome.Disputed;

        // The park's second entry condition, and the half that does not rest on the session
        // closing correctly (independent pre-PR review, cycle 1, conformance lens): a triage that
        // recorded decline or route on a thread a person opened owes that person an answer the
        // posting path will not let it send, so the park is owed whether or not the summary also
        // carried RESOLUTION: disputed. Without this, a lap that wrote an honest THREAD
        // DISPOSITION block and closed "resolved" parked nothing, posted nothing, and had the
        // thread excluded from every later dispatch decision — the person answered by nobody,
        // with nothing on the board saying a reply was owed. Parsed here, before either document
        // load, so a run that triaged nothing of the kind still costs what it always did.
        bool mayOweAnAnswer = ReviewResultParser.ParseThreadDispositions(result.Summary).Any(outcome =>
            outcome.Disposition == ReviewThreadDisposition.Decline
            || outcome.Disposition == ReviewThreadDisposition.Route);

        await using IDocumentSession session = store.LightweightSession();
        RunDetails? run = await session.LoadAsync<RunDetails>(runId, cancellationToken);
        if (run is null || !run.IsFollowUp)
        {
            return ThreadDisputeOutcome.NoDispute;
        }

        // The third entry condition, and the one only the run itself can answer (task: a dispatched
        // session never speaks to a person at the top level of a pull request on its own): the
        // posting path refused to send a decline or a route onto a person's review body and
        // recorded it. That refusal is a debt exactly as a THREAD DISPOSITION triage is, and it
        // exists whether or not the session also closed RESOLUTION: disputed or wrote a block.
        if (!disputed && !mayOweAnAnswer && run.RefusedReviewBodyReplies.Count == 0)
        {
            return ThreadDisputeOutcome.NoDispute;
        }

        TaskDetails? task = await session.LoadAsync<TaskDetails>(taskId, cancellationToken);
        if (task is null || task.FollowUpKind == FollowUpKind.FailingChecks)
        {
            if (disputed)
            {
                logger.LogInformation(
                    "Run {RunId} carried the dispute marker but was dispatched to fix CI, which never asked "
                    + "the question — reading it as a verdict would park on a narrative about checks", runId);
            }

            return ThreadDisputeOutcome.NoDispute;
        }

        // Rebase follow-ups teach the same RESOLUTION vocabulary for a different question
        // (backlog 44, AgentPromptBuilder.AppendRebaseDisputeRules): a merge conflict neither
        // side of which is honestly resolvable, rather than a review thread neither side of
        // which is honestly judgeable. Same marker, same mechanism, different reason text and
        // artifact so the human reads a park about the actual obstruction.
        bool isRebaseDispute = task.FollowUpKind == FollowUpKind.Rebase;

        // The third question the same RESOLUTION vocabulary now asks (task: a changes-requested
        // pull-request review from a human becomes a fix lap): not "which side of this thread is
        // right" and not "how do these conflicting changes reconcile", but "should this reply
        // reach the reviewer at all" — which is not an agent's call to make, so the park carries a
        // drafted reply nobody has sent and h9k review resolve is what sends, edits, or drops it.
        bool isChangesRequestedDisagreement = task.FollowUpKind == FollowUpKind.ReviewRequestedChanges;

        // The fourth question, and the one this park exists for since 2026-09-15 (task: a
        // review-feedback follow-up never answers a human reviewer in the owner's name on its
        // own): an ordinary thread lap disposed a thread a PERSON opened as decline or route and
        // drafted its answer. Not "which side is right" — the session may well be right, and both
        // origin incidents were — but "who says it". A colleague addressed the owner, so the owner
        // sends the reply, edits it, or drops it.
        IReadOnlyList<ReviewDisagreement> humanThreadDrafts = HumanThreadReplyDrafts(task, run, result.Summary);

        // The same question asked of a person's review BODY, on every lap kind that was taught the
        // form (task: a dispatched session never speaks to a person at the top level of a pull
        // request on its own): drafted from the posting path's own refusal records, which are
        // GitHub's report of the review, never from a review url the session wrote.
        IReadOnlyList<ReviewDisagreement> reviewBodyDrafts = isChangesRequestedDisagreement
            || task.FollowUpKind == FollowUpKind.ReviewFeedback
            || task.FollowUpKind == FollowUpKind.Unknown
                ? RefusedReviewBodyDrafts(run, ReviewResultParser.ParseDisagreements(result.Summary))
                : [];
        if (!isChangesRequestedDisagreement)
        {
            humanThreadDrafts = [.. humanThreadDrafts, .. reviewBodyDrafts];
        }

        // The non-disputed lap only parks because it owes a person an answer, so if none of its
        // declines or routes turned out to name a thread closeout observed a PERSON opening — a
        // bot's thread, which is the ordinary case, or a thread nobody read — or a review body the
        // posting path refused for a person, there is nothing here and the run goes on to its
        // gates exactly as it always did.
        if (!disputed && humanThreadDrafts.Count == 0 && reviewBodyDrafts.Count == 0)
        {
            return ThreadDisputeOutcome.NoDispute;
        }

        if (!await GenerationFence.AllowsAsync(
            session, logger, taskId, runId, run.LeaseGeneration, nameof(ReviewParked), cancellationToken,
            refuseAbandonedTask: true))
        {
            // A reclaim can land between CompleteRunAsync's earlier fenced append and this
            // check, so the rejection here must retire the run with RunSuperseded like every
            // other fence rejection in this diff (ReviewEngine.EnsureCurrentGenerationAsync,
            // ReviewEngine.ParkAsync): returning bare leaves the run live in the non-terminal
            // Verifying state with no monitor watching it, permanently pinning a NodeLoad
            // concurrency slot until the next daemon restart's orphan adoption sweep finds it
            // (adversarial review, cycle 3). refuseAbandonedTask: true also closes the park this
            // check would otherwise still create for a task the human already walked away from
            // (independent pre-PR review, cycle 1, conformance lens) — this is a park-creating
            // caller, exactly the shape the fence's own doc says must opt in.
            session.Events.Append(
                runId, new RunSuperseded(runId, task?.LeaseGeneration ?? run.LeaseGeneration, DateTimeOffset.UtcNow));
            await session.SaveChangesAsync(cancellationToken);
            logger.LogInformation(
                "Run {RunId}: retired as superseded — the thread-dispute park found it was no longer task {TaskId}'s current generation",
                runId, taskId);
            return ThreadDisputeOutcome.Stale;
        }

        string runDirectory = RunPaths.ResolveCurrentDirectory(run.RunDirectory);
        string disputeFilePath = RunPaths.FollowUpDisputeFile(runDirectory, task.FollowUpKind);
        await WriteDisputePositionAsync(disputeFilePath, result.Summary, cancellationToken);

        // The ReviewParked appended below is itself what ends this run's liveness, which
        // releases the reopen guard and lets the next render sweep un-archive the task
        // directory — so the path named in the reason must be where the sweep leaves it,
        // not where it sits the instant before (ReviewEngine.ParkedRunDirectory does the
        // same anticipation for the identical dispute file; adversarial review, cycle 3).
        string parkedRunDirectory = RunPaths.AnticipateDirectoryAfterSweep(runDirectory, willArchive: false);
        string parkedDisputeFilePath = RunPaths.FollowUpDisputeFile(parkedRunDirectory, task.FollowUpKind);

        // Appended ahead of the ReviewParked below, deliberately: that event is the one that moves
        // the run's state, and by the time anything reads the parked run these positions are
        // already on the stream (RunAggregate.Apply(ReviewDisagreementParked) says the same).
        // Recorded even when the parse found no block at all — the marker still says a
        // disagreement exists, and h9k review resolve must still ask the implementer what the
        // reviewer hears rather than reading an unparseable park as an ordinary one.
        if (isChangesRequestedDisagreement)
        {
            // A block naming a review the posting path refused is replaced by its refusal-backed
            // draft, and a refusal with no block rides in as a blank one: the park is owed either way.
            IReadOnlyList<ReviewDisagreement> blocks = ReviewResultParser.ParseDisagreements(result.Summary);
            session.Events.Append(runId, new ReviewDisagreementParked(
                runId,
                [
                    .. blocks.Where(block => !NamesRefusedReview(run, block)),
                    .. reviewBodyDrafts,
                ],
                DateTimeOffset.UtcNow));
        }
        else if (humanThreadDrafts.Count > 0)
        {
            // Same position ahead of the ReviewParked, same reason: the drafts are on the stream
            // before anything reads the parked run. Appended only when at least one draft names a
            // thread closeout ITSELF observed as human-authored — a session's own claim about
            // whose thread it is never reaches here, so a dispute over a bot's thread, or over a
            // thread nobody observed, still takes the ordinary #62 park below with no reply
            // choices attached to it.
            session.Events.Append(runId, new HumanThreadReplyParked(
                runId, humanThreadDrafts, DateTimeOffset.UtcNow));
        }

        string reason = isChangesRequestedDisagreement
            ? "A changes-requested fix lap disagreed with one of the reviewer's findings and posted "
              + $"nothing about it — that reply is yours to send. Its three positions: {parkedDisputeFilePath}. "
              + "Resolve with h9k review resolve, which offers to post the drafted reply as written "
              + "(--post-reply-as-written), post your own text instead (--post-reply \"<text>\"), or post "
              + "nothing (--post-nothing). Nothing has been pushed, and the reviewer has heard nothing."
            : humanThreadDrafts.Count > 0
            ? HumanThreadParkReason(humanThreadDrafts, parkedDisputeFilePath)
            : isRebaseDispute
            ? "A follow-up could not honestly resolve a rebase conflict — both sides changed the same "
              + $"behavior, not just the same lines. Conflicting files and both positions: {parkedDisputeFilePath}. "
              + "Decide between them, then resolve with h9k review resolve --needs-fixes \"<your resolution>\" "
              + "— nothing has been pushed. (--merge-ready is refused here: nothing has been rebased yet.)"
            : "A follow-up disputed a review thread as a design call it cannot honestly make. "
              + $"Both positions: {parkedDisputeFilePath}. "
              + "Decide between them, then resolve with h9k review resolve — nothing has been pushed.";
        session.Events.Append(runId, new ReviewParked(runId, reason, DateTimeOffset.UtcNow));
        await session.SaveChangesAsync(cancellationToken);

        logger.LogWarning(
            isChangesRequestedDisagreement
                ? "Run {RunId}: disagreed with a reviewer's finding and posted nothing about it — parked for the human. {Reason}"
                : humanThreadDrafts.Count > 0
                    ? "Run {RunId}: owes a human reviewer's thread an answer and posted nothing — parked for the human. {Reason}"
                    : isRebaseDispute
                        ? "Run {RunId}: rebase conflict disputed — parked for the human. {Reason}"
                        : "Run {RunId}: review thread disputed — parked for the human. {Reason}",
            runId, reason);
        return ThreadDisputeOutcome.Parked;
    }

    /// <summary>
    /// The drafts a review-feedback lap owes a human reviewer, read off its closing summary
    /// (task: a review-feedback follow-up never answers a human reviewer in the owner's name on
    /// its own). Three filters, and each one is what keeps this park from claiming more than the
    /// platform actually knows:
    /// <list type="bullet">
    /// <item>the lap has to be an ordinary thread lap — the kinds <c>RunLauncher</c> routes to
    /// <c>BuildFollowUp</c>, which is the only prompt that teaches the disposition tag, read as
    /// an allow-list for the reason <see cref="RecordThreadTriageAsync"/>'s own doc gives;</item>
    /// <item>the block has to name <c>disposition=decline</c> or <c>route</c>, since a block with
    /// no disposition is the older undecidable-design-call dispute (Decisions Log #62) and keeps
    /// its own park, which asks for a verdict rather than for words to send;</item>
    /// <item>the thread has to be one CLOSEOUT observed as human-authored
    /// (<c>TaskDetails.HumanReviewThreads</c>, off the provider's own actor type). The session's
    /// own <c>kind=</c> self-report decides nothing here — <see cref="ReviewThreadOutcome.IsHuman"/>'s
    /// doc says why that tag is a record and not a gate — so a session cannot park a run, or
    /// avoid parking one, by mislabelling whose thread it answered.</item>
    /// </list>
    /// The thread's url comes from the same observation, matched by id, so the operator opens the
    /// thread this platform read rather than a link the session composed.
    /// <para>
    /// <b>Two sources, because the block is the session's to write and the debt is not.</b> The
    /// <c>DISAGREEMENT:</c> blocks above are the good path: the lap decided, drafted the words,
    /// and closed <c>RESOLUTION: disputed</c>. The <c>THREAD DISPOSITION:</c> triage is read as a
    /// second source for the lap that did neither — an honest decline of a person's thread, closed
    /// "resolved", with no block and no words. Before that second read, such a lap parked nothing
    /// and posted nothing, and closeout's own already-answered exclusion then dropped the thread
    /// from every later dispatch decision, so the person was never answered and nothing said a
    /// reply was owed (independent pre-PR review, cycle 1, conformance lens). Those drafts carry
    /// no proposed reply, which is the honest record of what happened: <c>h9k review resolve</c>
    /// refuses <c>--post-reply-as-written</c> on a blank draft and the operator writes the reply
    /// or drops it, rather than a sentence being invented for them.
    /// </para>
    /// <para>
    /// The second source skips a thread this run already REPLIED into. The words have reached the
    /// reviewer by then, so there is nothing left to park over; what that reply claimed against
    /// what the triage recorded is <see cref="WarnOnContradictedReplyClaims"/>'s question, and it
    /// answers it in the run log rather than by parking a run over a post it cannot unsay.
    /// </para>
    /// </summary>
    private static IReadOnlyList<ReviewDisagreement> HumanThreadReplyDrafts(
        TaskDetails task, RunDetails run, string? summary)
    {
        if (task.FollowUpKind != FollowUpKind.ReviewFeedback && task.FollowUpKind != FollowUpKind.Unknown)
        {
            return [];
        }

        List<ReviewDisagreement> drafts = [];
        foreach (ReviewDisagreement disagreement in ReviewResultParser.ParseDisagreements(summary))
        {
            if (disagreement.Disposition != ReviewThreadDisposition.Decline
                && disagreement.Disposition != ReviewThreadDisposition.Route)
            {
                continue;
            }

            if (ObservedHumanThread(task, disagreement.ThreadId) is not { } observed)
            {
                continue;
            }

            drafts.Add(disagreement with { ThreadUrl = observed.Url.IsNotBlank() ? observed.Url : null });
        }

        foreach (ReviewThreadOutcome outcome in ReviewResultParser.ParseThreadDispositions(summary))
        {
            if (outcome.Disposition != ReviewThreadDisposition.Decline
                && outcome.Disposition != ReviewThreadDisposition.Route)
            {
                continue;
            }

            if (drafts.Any(draft => string.Equals(draft.ThreadId, outcome.ThreadId, StringComparison.Ordinal))
                || run.ReviewThreadRepliesPosted.Any(reply =>
                    string.Equals(reply.ThreadId, outcome.ThreadId, StringComparison.Ordinal))
                || ObservedHumanThread(task, outcome.ThreadId) is not { } observed)
            {
                continue;
            }

            drafts.Add(new ReviewDisagreement(
                // Blank rather than filled in, both of them: the session restated no finding of
                // the reviewer's and drafted no reply, and those are the two things the operator
                // is about to be told are missing (AGENTS.md: never guess at unobserved facts).
                Finding: string.Empty,
                Reasoning: outcome.Reasoning,
                ProposedReply: string.Empty,
                ThreadId: outcome.ThreadId,
                Disposition: outcome.Disposition,
                ThreadUrl: observed.Url.IsNotBlank() ? observed.Url : null));
        }

        return drafts;
    }

    /// <summary>
    /// The thread closeout itself observed a PERSON opening, by id, or null when it observed none
    /// with that id. Ordinal: a GraphQL node id is opaque and case-significant, so a near-match
    /// names a different thread rather than the same one spelled differently — the same comparison
    /// <c>ReviewResolveCommand</c>'s own vet of this id uses.
    /// </summary>
    private static ReviewThreadReference? ObservedHumanThread(TaskDetails task, string? threadId) =>
        threadId.IsBlank()
            ? null
            : task.HumanReviewThreads.Find(thread =>
                string.Equals(thread.ThreadId, threadId, StringComparison.Ordinal));

    /// <summary>
    /// The drafts a lap owes for review BODIES the posting path refused to answer for a person
    /// (task: a dispatched session never speaks to a person at the top level of a pull request on
    /// its own), one per refused review. The refusal record is GitHub's own report of the review,
    /// taken by <c>h9k pr reply --review</c> when it ran, so the draft carries that url and the
    /// disposition the session claimed; a <c>DISAGREEMENT:</c> block naming the same review lends
    /// its words (every block naming it, one draft each), and a refusal with no block becomes a
    /// blank draft, the honest record of a lap that decided against a person and composed nothing,
    /// exactly as a declined thread read off the triage alone does. A refusal is skipped when the run
    /// posted a comment on the review at or after it and no block names the review: the decline became a
    /// fix, the words reached the reviewer, and there is nothing left to send. A comment posted before the
    /// refusal, or beside a block, answered a different point of the same review body, so the refused
    /// point is still owed.
    /// <para>
    /// A <c>DISAGREEMENT:</c> block naming a review url with no refusal record produces nothing
    /// here, and that is the point: the url is the session's word, and the park offers reply
    /// choices only for a review GitHub itself reported.
    /// </para>
    /// </summary>
    private static IReadOnlyList<ReviewDisagreement> RefusedReviewBodyDrafts(
        RunDetails run, IReadOnlyList<ReviewDisagreement> blocks)
    {
        List<ReviewDisagreement> drafts = [];
        List<string> handled = [];
        foreach (RefusedReviewBodyReplyRecord refused in run.RefusedReviewBodyReplies)
        {
            // Tracked apart from the drafts, because one review can carry several drafts (one per
            // block) and a second refusal record for the same review must not draft it again.
            if (handled.Exists(url => SameReview(url, refused.ReviewUrl))
                // A park this run already raised for the review, resolved since: a resumed session
                // reading the same refusal must not ask the owner the same question twice.
                || run.HumanThreadReplyDrafts.Any(parked => SameReview(parked.ReviewUrl, refused.ReviewUrl))
                || run.ChangesRequestedDisagreements.Any(parked => SameReview(parked.ReviewUrl, refused.ReviewUrl)))
            {
                continue;
            }

            // Every block naming the review, not the first: a review body can make several points
            // and the lap drafted one block per point, so the park carries each of them and
            // --post-reply-as-written answers each of them.
            ReviewDisagreement[] named =
            [
                .. blocks
                    .Where(candidate => candidate.ThreadId.IsBlank() && SameReview(candidate.ReviewUrl, refused.ReviewUrl))
                    .Select(block => block with
                    {
                        ReviewUrl = refused.ReviewUrl,
                        Disposition = block.Disposition ?? refused.Disposition,
                    }),
            ];

            // A comment posted on the review AFTER the refusal, from a lap that kept no block for
            // it, is the session having reconsidered: the decline became a fix and the words
            // reached the reviewer. A comment posted BEFORE it, or beside a drafted block, answers
            // a different point of the same review body, so the declined one is still owed
            // (independent pre-PR review, cycle 1, both lenses): a review body that makes three
            // points, two fixed and one declined, must not lose the declined one. A fix answer held
            // for the platform's push does not count here: the push step can still withhold it (an
            // unmoved head, a failed post), and this check runs before that, so skipping the draft
            // on its account could leave the reviewer with neither the comment nor a draft.
            if (named.Length == 0
                && run.ReviewBodyRepliesPosted.Any(posted =>
                    SameReview(posted.ReviewUrl, refused.ReviewUrl) && posted.PostedAt >= refused.RefusedAt))
            {
                continue;
            }

            handled.Add(refused.ReviewUrl);

            if (named.Length > 0)
            {
                drafts.AddRange(named);
                continue;
            }

            // Blank rather than filled in: the session restated no finding and drafted no
            // reply, and those are the two things the operator is about to be told are missing
            // (AGENTS.md: never guess at unobserved facts).
            drafts.Add(new ReviewDisagreement(
                Finding: string.Empty,
                Reasoning: string.Empty,
                ProposedReply: string.Empty,
                ReviewUrl: refused.ReviewUrl,
                Disposition: refused.Disposition));
        }

        return drafts;
    }

    private static bool NamesRefusedReview(RunDetails run, ReviewDisagreement block) =>
        block.ThreadId.IsBlank()
        && run.RefusedReviewBodyReplies.Any(refused => SameReview(block.ReviewUrl, refused.ReviewUrl));

    /// <summary>
    /// Whether two review urls name the same review: OrdinalIgnoreCase, the comparison this
    /// codebase uses for provider-supplied urls, and blind to a trailing slash a session may add.
    /// </summary>
    private static bool SameReview(string? left, string? right) =>
        left.IsNotBlank()
        && right.IsNotBlank()
        && string.Equals(left.Trim().TrimEnd('/'), right.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What the operator reads on the board when a lap parks with a reply nobody has sent. It
    /// names all three things the decision needs — which thread, what the lap decided, and the
    /// exact words it would send — because the alternative is a park that says "go and look",
    /// which is the friction that makes an operator wave a reply through unread.
    /// <para>
    /// The drafted text is quoted up to <see cref="DraftedReplyExcerpt"/> characters and then
    /// cut, with the cut said out loud: this string is one line on the attention pane
    /// (<c>TaskAttention.Markup</c> collapses it), and the five-paragraph reply of the second
    /// origin incident would make that row unreadable. <c>h9k task show</c> prints every draft
    /// whole, and the sentence says so rather than leaving the reader to wonder what was cut.
    /// </para>
    /// </summary>
    private const int DraftedReplyExcerpt = 400;

    private static string HumanThreadParkReason(
        IReadOnlyList<ReviewDisagreement> drafts, string disputeFilePath)
    {
        // "Drafted no answer" rather than "answered" where the lap wrote no reply at all, which is
        // the shape read off the triage alone: it decided against the thread and never composed
        // the words, so the park has a decision to show and nothing to send.
        bool anyDrafted = drafts.Any(draft => draft.ProposedReply.IsNotBlank());
        // What the drafts answer, so a body draft is never called a thread: a review GitHub reported
        // is "a review a person wrote", and a lap holding both kinds says so.
        bool anyReview = drafts.Any(draft => draft.ThreadId.IsBlank() && draft.ReviewUrl.IsNotBlank());
        bool anyThread = drafts.Any(draft => draft.ThreadId.IsNotBlank() || draft.ReviewUrl.IsBlank());
        (string one, string many) = (anyThread, anyReview) switch
        {
            (true, true) => ("a thread or review", "threads and reviews people opened or wrote"),
            (false, true) => ("a review a person wrote", "reviews people wrote"),
            _ => ("a thread a person opened", "threads people opened"),
        };
        string lead = (drafts.Count == 1, anyDrafted) switch
        {
            (true, true) => $"A review-feedback follow-up answered {one} and posted nothing: ",
            (true, false) =>
                $"A review-feedback follow-up decided against {one} and drafted no answer to it: ",
            (false, true) =>
                $"A review-feedback follow-up answered {drafts.Count} {many} and posted nothing: ",
            (false, false) =>
                $"A review-feedback follow-up decided against {drafts.Count} {many} and "
                + "drafted no answer to them: ",
        };
        string threads = string.Join(" ", drafts.Select(draft =>
            $"[{draft.ThreadUrl ?? draft.ThreadId ?? draft.ReviewUrl ?? "thread not identified"} — "
            + $"{(draft.Disposition?.Value ?? "no disposition stated").ToLowerInvariant()}] "
            + $"drafted reply: {Excerpt(draft.ProposedReply)}"));
        string undrafted = drafts.All(draft => draft.ProposedReply.IsNotBlank())
            ? string.Empty
            : " A draft with no drafted reply cannot be posted as written — write the answer with "
              + "--post-reply \"<text>\" or resolve with --post-nothing and reply by hand.";
        return lead
            + "telling a colleague their point does not hold is yours to send, not an agent's. "
            + threads
            + $" Both positions in full: {disputeFilePath}. Resolve with h9k review resolve, which offers to "
            + "post each drafted reply as written (--post-reply-as-written), post your own text instead "
            + "(--post-reply \"<text>\"), or post nothing (--post-nothing)."
            + undrafted
            + " Nothing has been pushed, and the reviewer has heard nothing.";

        static string Excerpt(string reply)
        {
            if (reply.IsBlank())
            {
                return "none drafted";
            }

            if (reply.Length <= DraftedReplyExcerpt)
            {
                return $"\"{reply}\"";
            }

            // Backed off one char when the cut would land between a surrogate pair's halves — an
            // emoji or any astral character in a reviewer's own words — which would otherwise put
            // a lone surrogate on the stream for every later reader to serialize and render.
            int cut = char.IsHighSurrogate(reply[DraftedReplyExcerpt - 1])
                ? DraftedReplyExcerpt - 1
                : DraftedReplyExcerpt;
            return $"\"{reply[..cut]}\" … (cut here; h9k task show prints it whole)";
        }
    }

    /// <summary>
    /// The agent's closing summary, saved as the second position a human reads. Appended rather
    /// than overwritten (<see cref="RunPaths.AppendDisputePositionAsync"/>): a resumed dispute
    /// parks on this same well-known path again, and a plain overwrite would erase the first
    /// position the moment the second one lands. Written best-effort for the same reason the
    /// handoff artifact is: losing the file must not turn a park into a failure, and the park
    /// reason names the path either way.
    /// </summary>
    private async Task WriteDisputePositionAsync(string filePath, string? summary, CancellationToken cancellationToken)
    {
        Exception? failure = await RunPaths.AppendDisputePositionAsync(filePath, summary, "Dispute position", cancellationToken);
        if (failure is not null)
        {
            logger.LogWarning(failure, "Could not write the dispute position to {FilePath}", filePath);
        }
    }

    /// <summary>
    /// The capture half of the handoff's capture-then-land split (Decisions Log #36). The
    /// agent's own session-end result is the only place a handoff comes from, and this is
    /// the moment it exists — but the run has no merge yet, so nothing may travel: the text
    /// goes to the run directory as an artifact and waits there for CloseoutEngine to land
    /// RunHandoffRecorded at true closeout. Two moments, one fact, honestly ordered.
    /// <para>
    /// The file is written even when the result carried no handoff, empty, because the three
    /// file states are the three observations closeout reads: non-blank means the agent
    /// authored one, empty means the result was read and carried none, and absent means
    /// there was no session-end capture at all. Writing nothing would collapse the middle
    /// case into the last and lose a fact the platform actually observed.
    /// </para>
    /// <para>
    /// The same result carries a second marked block, the pull request the session composed for
    /// itself, and <see cref="PrSummaryArtifact"/> takes it from here — a sibling call rather than
    /// a second read of the same text somewhere else in the pipeline, since this is the one moment
    /// the terminal result is in hand. It writes nothing when the result carried no block, which is
    /// the whole difference from the handoff above: nothing downstream needs to tell an absent
    /// summary from an empty one, so there is no third state worth recording.
    /// </para>
    /// </summary>
    private async Task CaptureHandoffAsync(
        Guid runId, string runDirectory, AgentResult result, CancellationToken cancellationToken)
    {
        try
        {
            string? handoff = HandoffParser.Parse(result.Summary);
            Directory.CreateDirectory(runDirectory);
            await File.WriteAllTextAsync(RunPaths.HandoffFile(runDirectory), handoff ?? string.Empty, cancellationToken);
            if (handoff is null)
            {
                logger.LogInformation(
                    "Run {RunId}: the agent's result carried no handoff block — recorded as authored-none, not as empty",
                    runId);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The run itself succeeded; losing the artifact must not fail it. Closeout then
            // reads an absent file and records NotCaptured, which is exactly what happened.
            logger.LogWarning(exception, "Could not write the handoff artifact for run {RunId}", runId);
        }

        await PrSummaryArtifact.CaptureAsync(logger, runId, runDirectory, result.Summary, cancellationToken);
    }

    /// <summary>
    /// Adoption re-entry for the post-agent pipeline, tracked in the monitor set so
    /// ActiveCount stays honest while gates and review sessions run.
    /// </summary>
    /// <param name="recentlyEndedGate">
    /// The orphaned gate process <see cref="AdoptOrphansAsync"/> itself just killed and recorded
    /// <see cref="GateEnded"/> for, immediately before this call — null from every other caller
    /// (<see cref="ResumeReviewLoop"/>, <see cref="ResumeStrandedPipelinesAsync"/>), which never
    /// kill anything on the way in. Passed through to <see cref="VerificationRunner.VerifyAsync(Guid,Guid,string?,string,RunSessionLeg,ActiveGate?,CancellationToken)"/>
    /// so a residual-lock <see cref="IOException"/> on this resumed pass's own first gate can
    /// still name the process most likely still holding it, even though the GateEnded append
    /// already cleared <see cref="RunDetails.ActiveGate"/> before this method's fresh load runs.
    /// </param>
    private void ResumePipeline(RunDetails run, CancellationToken cancellationToken, ActiveGate? recentlyEndedGate = null)
    {
        // Built unstarted and started only once the slot is reserved, as StartMonitoring does, so a
        // run already being driven never gets a second pipeline whose finally frees the first one's slot.
        Task<Task> pipeline = new(async () =>
        {
            try
            {
                if (await IsPrReviewTaskAsync(run.TaskId, cancellationToken))
                {
                    // Reached either mid-conformance-dispatch (RunState.Verifying, the same
                    // AgentSessionCompleted-driven transition every primary session gets) or
                    // after h9k review resolve --merge-ready recorded PrReviewDelivered
                    // (RunState.UnderReview) — PrReviewEngine.ReviewAsync tells the two apart
                    // and either resumes the report or finalizes the task. Never gates, never
                    // opens a pull request.
                    await prReview.ReviewAsync(run.Id, run.TaskId, cancellationToken);
                    return;
                }

                // A spike resumed after a daemon restart (task: a spike is a run, not a walk):
                // gates run first only when this run is still Verifying and its own kind runs
                // them at all; SpikeEngine.ReviewAsync always runs its whole review cycle again
                // from its first pass regardless of how far a prior process got, which wastes a
                // session or two on a restart mid-cycle but never double-completes the task —
                // FinalizeAsync's own generation fence and Claimed-state check see to that. Never
                // ReviewEngine, never PullRequestOpener, for the identical reason the pr-review
                // branch above never reaches them either.
                if (await LoadSpikeTaskAsync(run.TaskId, cancellationToken) is { } spikeTask)
                {
                    bool spikeGatesOk = run.State != RunState.Verifying || !spikeTask.SpikeKind.RunsGates
                        || await verification.VerifyAsync(
                            run.Id, run.TaskId, scopeSinceSha: null, InitialVerificationScopeReason,
                            RunSessionLeg.Build, recentlyEndedGate, cancellationToken);
                    if (spikeGatesOk)
                    {
                        await spike.ReviewAsync(run.Id, run.TaskId, cancellationToken);
                    }

                    return;
                }

                bool mergeReady = run.State == RunState.Verifying
                    ? await verification.VerifyAsync(run.Id, run.TaskId, scopeSinceSha: null, InitialVerificationScopeReason, RunSessionLeg.Build, recentlyEndedGate, cancellationToken)
                        && await review.ReviewAsync(run.Id, run.TaskId, cancellationToken)
                    : await review.ReviewAsync(run.Id, run.TaskId, cancellationToken);
                if (mergeReady)
                {
                    await pullRequests.OpenAsync(run.Id, run.TaskId, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                // Daemon shutdown: the run stream holds the phase; the next adoption resumes it.
            }
            catch (ClaudeAccountRefusedException refusal)
            {
                logger.LogWarning("Resumed pipeline for run {RunId} held: its Claude Code account was refused: {Reason}", run.Id, refusal.Message);
                await ClaudeAccountHolds.HoldRunAsync(store, run.Id, refusal, primarySession: false, cancellationToken);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Resumed pipeline for run {RunId} crashed", run.Id);
            }
            finally
            {
                _monitors.TryRemove(run.Id, out _);
            }
        });
        if (_monitors.TryAdd(run.Id, pipeline.Unwrap()))
        {
            pipeline.Start(TaskScheduler.Default);
        }
    }

    /// <summary>
    /// The retirement half of the AdoptOrphansAsync grouping fix: a run this node still has
    /// non-terminal but its task has moved past — a fresh claim, a requeue, a retry, or a
    /// reopen already superseded it. Terminates the agent process if the OS still reports it
    /// alive (a requeue racing dispatch can leave one running even though its lease expired)
    /// and appends <see cref="RunSuperseded"/> so this run drops out of every later
    /// non-terminal query — AdoptOrphansAsync's own next sweep included — instead of being
    /// rediscovered as "recoverable" forever.
    /// </summary>
    private async Task RetireStaleAdoptionCandidateAsync(RunDetails run, CancellationToken cancellationToken)
    {
        if (run.ProcessId is { } processId && run.ProcessStartedAt is { } startedAt
            && processManager.IsAlive(processId, startedAt))
        {
            processManager.Terminate(processId, startedAt);
        }

        await using IDocumentSession session = store.LightweightSession();
        if (await session.Events.FetchStreamStateAsync(run.Id, cancellationToken) is null)
        {
            return;
        }

        TaskDetails? task = await session.LoadAsync<TaskDetails>(run.TaskId, cancellationToken);
        session.Events.Append(run.Id, new RunSuperseded(run.Id, task?.LeaseGeneration ?? run.LeaseGeneration, DateTimeOffset.UtcNow));
        await session.SaveChangesAsync(cancellationToken);
        logger.LogInformation(
            "Run {RunId} left stranded in {State} is not task {TaskId}'s current run — retired instead of adopted",
            run.Id, run.State.Value, run.TaskId);
    }

    /// <summary>
    /// An adopted run — reattached mid-pipeline, resumed in review, or review-parked —
    /// holds its task Claimed on purpose: the worktree is either a live session's or the
    /// human's workspace. Refreshing the heartbeat at adoption, before the expiry sweep
    /// runs one line later in the startup order (Decisions Log #7), is what makes adoption
    /// win outright: a task the sweep would otherwise see as stale-by-heartbeat is no
    /// longer stale by the time it looks (backlog 39). Origin incident (2026-08-21
    /// evening, twice observed): every adopted case except ReviewParked skipped this, so
    /// the sweep requeued the very tasks adoption had just reattached, and both
    /// generations ran a full review cycle in parallel.
    /// <para>
    /// A sentinel-claimed run (<see cref="RunDetails.NodeId"/> is <see cref="Guid.Empty"/>,
    /// Decisions Log #103, #125) never had a <see cref="TaskLease"/> written for it in the first
    /// place — <see cref="LeaseHeartbeatService"/> only ever refreshes a lease whose
    /// <c>NodeId</c> matches this node's own real id, so writing one here for the sentinel would
    /// go stale and never be touched again, and <see cref="DispatchEngine.SweepExpiredLeasesAsync"/>
    /// would requeue the still-live run out from under itself. Skipping the write here leaves the
    /// task exactly as lease-free as a deliberate claim already is, which is what keeps the sweep
    /// from ever seeing it at all (independent pre-PR review, cycle 1, conformance lens).
    /// </para>
    /// </summary>
    private async Task RefreshAdoptedLeaseAsync(RunDetails run, CancellationToken cancellationToken)
    {
        if (run.NodeId == Guid.Empty)
        {
            logger.LogInformation(
                "Run {RunId} adopted in {State} under the sentinel claim — no lease to refresh",
                run.Id, run.State.Value);
            return;
        }

        await using IDocumentSession session = store.LightweightSession();
        TaskAggregate? task = await session.Events.AggregateStreamAsync<TaskAggregate>(run.TaskId, token: cancellationToken);
        if (task is null || task.State != TaskState.Claimed || task.CurrentRunId != run.Id)
        {
            return;
        }

        session.Store(new TaskLease
        {
            Id = run.TaskId,
            NodeId = run.NodeId,
            LeaseGeneration = run.LeaseGeneration,
            HeartbeatAt = DateTimeOffset.UtcNow,
        });
        await session.SaveChangesAsync(cancellationToken);
        logger.LogInformation(
            "Run {RunId} adopted in {State} — lease refreshed so catch-up's sweep never requeues it out from under its worktree",
            run.Id, run.State.Value);
    }

    private async Task FailRunAsync(
        Guid runId, Guid taskId, string reason, CancellationToken cancellationToken,
        bool failedDuringPullRequestOpen = false)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await using IDocumentSession session = store.LightweightSession();

        // A process this monitor is watching die without ever writing a result is exactly the
        // shape h9k run kill leaves behind (task: a run can be killed without killing its task):
        // the process is gone before this loop's own DeadProcessGrace expires, landing here right
        // behind a human's own RunKilled. Reload rather than trust anything cached: this run's
        // own terminal record, if one already stands, must never be overwritten by a RunFailed
        // arriving after it and silently rewriting an honest kill into a failure.
        RunDetails? current = await session.LoadAsync<RunDetails>(runId, cancellationToken);
        if (current is { State.IsTerminal: true })
        {
            logger.LogInformation(
                "Run {RunId}: already {State} by the time its dead process was confirmed — not recording a failure over it",
                runId, current.State.Value);
            return;
        }

        session.Events.Append(runId, new RunFailed(runId, reason, now, failedDuringPullRequestOpen));
        await AppendFencedTaskFailureAsync(session, runId, taskId, reason, now, cancellationToken);
        try
        {
            await session.SaveChangesAsync(cancellationToken);
        }
        catch (EventStreamUnexpectedMaxEventIdException)
        {
            logger.LogInformation(
                "Task {TaskId}: lost the generation race recording {Transition} for run {RunId} — a newer claim committed first",
                taskId, nameof(TaskFailed), runId);
            return;
        }

        logger.LogWarning("Run {RunId} failed: {Reason}", runId, reason);
    }

    /// <summary>
    /// The task-level half of a run failure, fenced on generation (backlog 39): a run
    /// whose generation no longer matches its task's current one is a lane a
    /// requeue-and-reclaim already superseded, and its failure must not fail the task a
    /// live generation is still working — nor take that generation's lease with it. Queues
    /// its append onto the CALLER's session rather than committing its own (Copilot review,
    /// PR #30): an earlier version ran this in its own transaction so a lost race would
    /// never roll back the run-stream facts the caller already saved, but that opened a
    /// window where a reader could observe the run Failed while its task still read
    /// Claimed — worse than the rare cost of losing this run's own failure record too when
    /// the generation race is actually lost. The caller's single SaveChangesAsync is what
    /// reserves the version <see cref="GenerationFence.LoadFencedAsync"/> read: a claim that
    /// lands in the gap loses the whole commit rather than silently absorbing this write.
    /// </summary>
    private async Task AppendFencedTaskFailureAsync(
        IDocumentSession session, Guid runId, Guid taskId, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        (TaskAggregate Task, long Version)? fenced = await GenerationFence.LoadFencedAsync(session, taskId, cancellationToken);
        if (fenced is not { } current)
        {
            return;
        }

        RunDetails? run = await session.LoadAsync<RunDetails>(runId, cancellationToken);
        if (run is not null
            && !await GenerationFence.AllowsAsync(
                session, logger, taskId, runId, run.LeaseGeneration, nameof(TaskFailed), cancellationToken))
        {
            return;
        }

        if (!TaskDecider.CanFail(current.Task))
        {
            session.Delete<TaskLease>(taskId);
            return;
        }

        session.Events.Append(taskId, expectedVersion: current.Version + 1, TaskDecider.Fail(current.Task, runId, reason, now));
        session.Delete<TaskLease>(taskId);
    }

    /// <summary>Whether this run belongs to a pr-review task, the one type PrReviewEngine drives instead of the pre-PR pipeline.</summary>
    private async Task<bool> IsPrReviewTaskAsync(Guid taskId, CancellationToken cancellationToken)
    {
        await using IQuerySession query = store.QuerySession();
        TaskDetails? task = await query.LoadAsync<TaskDetails>(taskId, cancellationToken);
        return task?.Type == TaskType.PrReview;
    }

    /// <summary>The task's own details when it is a spike (task: a spike is a run, not a walk), the one type SpikeEngine drives instead of the pre-PR pipeline; null for every other type.</summary>
    private async Task<TaskDetails?> LoadSpikeTaskAsync(Guid taskId, CancellationToken cancellationToken)
    {
        await using IQuerySession query = store.QuerySession();
        TaskDetails? task = await query.LoadAsync<TaskDetails>(taskId, cancellationToken);
        return task?.Type == TaskType.Spike ? task : null;
    }

    /// <summary>
    /// Whether this run is a bounded mention follow-up lap (idea 2f079bcd) rather than an ordinary
    /// pr-review run — the discriminator that keeps its single completed session from being
    /// recorded as the adversarial lens, which is a file <c>PrReviewEngine.DriveMentionFollowUpAsync</c>
    /// never reads and would otherwise leave stranded beside the addendum it actually writes.
    /// </summary>
    private async Task<bool> IsPrReviewMentionFollowUpAsync(Guid runId, CancellationToken cancellationToken)
    {
        await using IQuerySession query = store.QuerySession();
        RunDetails? run = await query.LoadAsync<RunDetails>(runId, cancellationToken);
        return run?.PrReviewMentionCommentId is not null;
    }

    private async Task<(long Cursor, bool SawResult, DateTimeOffset? ResultSeenAt)> LoadMonitorStateAsync(Guid runId, CancellationToken cancellationToken)
    {
        await using IQuerySession query = store.QuerySession();
        RunActivity? activity = await query.LoadAsync<RunActivity>(runId, cancellationToken);
        return (activity?.StreamBytesRead ?? 0, activity?.SawResult ?? false, activity?.ResultSeenAt);
    }

    private async Task SaveActivityAsync(
        Guid runId, long cursor, bool sawResult, DateTimeOffset? resultSeenAt, CancellationToken cancellationToken)
    {
        await using IDocumentSession session = store.LightweightSession();
        session.Store(new RunActivity
        {
            Id = runId,
            LastActivityAt = DateTimeOffset.UtcNow,
            StreamBytesRead = cursor,
            SawResult = sawResult,
            ResultSeenAt = resultSeenAt,
        });
        await session.SaveChangesAsync(cancellationToken);
    }

    private static string ReadStandardErrorTail(string runDirectory)
    {
        try
        {
            string stderrFile = RunPaths.StandardErrorFile(runDirectory);
            if (File.Exists(stderrFile))
            {
                string content = File.ReadAllText(stderrFile).Trim();
                if (content.IsNotBlank())
                {
                    return $"Agent process died without a result. stderr: {Truncate(content, 500)}";
                }
            }
        }
        catch (IOException)
        {
        }

        return "Agent process died without a result.";
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[^max..];
}
