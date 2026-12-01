using Hall9k.Cli.Infrastructure;
using Hall9k.Connectors.Text;
using Hall9k.Connectors.WorkItems;
using Hall9k.Domain.Features.Node;
using Hall9k.Domain.Features.Owner;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Features.Replication;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Documents;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Documents;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Features.Tasks.Projections;
using Hall9k.Domain.Features.Tasks.Queries;
using Hall9k.Domain.Features.Trust;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Infrastructure.Persistence;
using Marten;

namespace Hall9k.Cli.Commands;

/// <summary>
/// Everything a display row is composed from, gathered once per command. Bundled rather than
/// passed as eight parameters because the set grew with the three surfaces (Decisions Log #66)
/// and will grow again when ranking facts arrive.
/// </summary>
/// <param name="Runs">Run documents by run id — the phase line's material.</param>
/// <param name="Activity">Stream telemetry by run id, which is how silence is measured.</param>
/// <param name="Projects">Project names by id.</param>
/// <param name="Owners">Owner names by id.</param>
/// <param name="NodeMachines">
/// Each node's machine name by node id. A run's session pid names a process in its own node's
/// process table, so this is what decides whether liveness is observable here at all.
/// </param>
/// <param name="Sessions">How liveness is observed; swapped in tests, which cannot spawn processes.</param>
/// <param name="MachineName">This machine's name, compared against <paramref name="NodeMachines"/>.</param>
/// <param name="Pressure">
/// What this node's dispatch sweep last measured about its own capacity (Decisions Log #64), or
/// null when nothing current was measured. The only thing that can say a queued row is waiting on
/// a slot rather than simply waiting: with no measurement, no surface claims one.
/// </param>
/// <param name="BudgetParkedRuns">
/// How many rows each project is holding on the same exhausted subscription window (backlog 40),
/// keyed by project id. Counted once for the set rather than recomputed per row, because that is
/// what the count is for: several budget parks are one condition, and a row that says so is a row
/// a human can read once and consciously leave alone.
/// <para>
/// Scoped to the project rather than to the whole board, because the count is read on a row and
/// a reader looking at one project must not be told about waits in another they cannot see —
/// h9k task list --project and h9k project show compose their rows from exactly this.
/// </para>
/// </param>
/// <param name="TrackerHolds">
/// Why this machine's own dispatch sweep last left a gated task Queued (idea 64c75e43), keyed by
/// task id and freshness-gated exactly as <paramref name="Pressure"/> is. Absent for every task
/// nothing is holding — which is the whole board on a project whose claim gate is off — so a row
/// with no entry says nothing about a tracker rather than inventing a wait nobody observed
/// (AGENTS.md, the never-guess rule).
/// </param>
/// <param name="HolderClaimHolds">
/// Why this machine's own dispatch sweep last stood a claim down at the ledger record's own
/// holder lock (idea 202383dc, A3b) — a stand-down naming another node, or a fail-closed hold
/// naming a write that could not complete — keyed by task id and freshness-gated exactly as
/// <paramref name="Pressure"/> and <paramref name="TrackerHolds"/> are. Absent for every task
/// nothing is holding, the same never-guess reasoning <paramref name="TrackerHolds"/> already
/// documents.
/// </param>
/// <param name="OwnersByFingerprint">
/// Owner names by root fingerprint (idea f72138e1) — the assignee lookup a row falls back to when
/// <see cref="Hall9k.Domain.Features.Tasks.Projections.TaskListItem.AssignedOwnerFingerprint"/> is
/// set, since the assigning node's local owner id (<see cref="Owners"/>'s own key) means nothing on
/// a peer node that never registered it: Owner events are OwnerScoped and never replicate. Null on
/// every construction that never bothered to compute one, the same optional-and-absent shape
/// <paramref name="BudgetParkedRuns"/> and the two hold dictionaries already use.
/// </param>
/// <param name="GateSetUnaccepted">
/// Whether each project's current verify gate set differs from what this node has accepted
/// (security review idea 6be68ee2, process-injection finding 1, the local half) —
/// <see cref="Hall9k.Domain.Features.Project.GateSetAcceptance.Decide"/> against that project's own
/// <c>VerifyCommands</c>/<c>AcceptedVerifyCommands</c>, computed once for every project rather than
/// per row. A project absent from it (or the whole dictionary being null, on a construction that
/// never bothered) reads as accepted — false, never a guessed hold — which is always the safe
/// direction to default: an absent entry never grants a claim the dispatcher's own check would
/// refuse.
/// </param>
/// <param name="ProjectMemberLabelsById">
/// Each row's own project's current member labels (task 21c8f2f3), keyed by
/// <see cref="Hall9k.Domain.Features.Tasks.Projections.TaskListItem.ProjectId"/> — what
/// <see cref="OwnersByFingerprint"/> falls back to for a foreign fingerprint no local owner record
/// answers, rather than the fingerprint's own bare short prefix. Null on every construction that
/// never bothered to compute one, the same optional-and-absent shape the fields above use.
/// </param>
/// <param name="ViewerRoot">
/// The owner root fingerprint of the node this command runs on, which is who "the viewer" is when a
/// task is judged theirs or a teammate's (<see cref="TaskViewerRule"/>). Null when this node's owner
/// has claimed no root yet, which mirrors <c>TaskOwnerGuard</c>: with no root there is nothing a
/// teammate could be told apart from, so no row is a teammate's.
/// </param>
/// <param name="OwnerRootsById">
/// The root each local owner record currently claims, keyed by owner id, so an assignment recorded
/// by owner id alone resolves the way <see cref="OwnerRootFingerprintResolver"/> resolves it for the
/// commands. An owner absent from it reads as one this node has never heard of.
/// </param>
/// <param name="UnknownBlockers">
/// For each Blocked task with at least one, the unmet blockers this node has no task for
/// (<see cref="UnknownBlocker"/>), keyed by task id. The dependency sweep records nothing for such a
/// blocker, so this is how the board says the node does not know it.
/// </param>
/// <param name="CreatorFacts">
/// The creator fact of each task whose creator decides ownership (no holder, no assignee), keyed by
/// task id, read the way the commands read it (<see cref="TaskOwnerFactsReader.ReadCreatorsAsync"/>):
/// the verified <see cref="TaskCreatorRootRecord"/> of a replicated task, else the root a task this
/// node wrote was stamped with. It is not on the row because no projection can carry the stamp, and
/// it is what keeps a fleet sibling's unassigned task from reading as a teammate's.
/// </param>
internal sealed record TaskStatusContext(
    IReadOnlyDictionary<Guid, RunDetails> Runs,
    IReadOnlyDictionary<Guid, RunActivity> Activity,
    IReadOnlyDictionary<Guid, string> Projects,
    IReadOnlyDictionary<Guid, string> Owners,
    IReadOnlyDictionary<Guid, string> NodeMachines,
    ISessionObserver Sessions,
    string MachineName,
    DispatchPressure? Pressure = null,
    IReadOnlyDictionary<Guid, int>? BudgetParkedRuns = null,
    IReadOnlyDictionary<Guid, TrackerClaimHold>? TrackerHolds = null,
    int InteractiveClaimStaleAfterDays = OperatingSettings.DefaultInteractiveClaimStaleAfterDays,
    IReadOnlyDictionary<Guid, TaskHolderClaimHold>? HolderClaimHolds = null,
    IReadOnlyDictionary<string, string>? OwnersByFingerprint = null,
    IReadOnlyDictionary<Guid, bool>? GateSetUnaccepted = null,
    IReadOnlyDictionary<Guid, ProjectMemberLabels>? ProjectMemberLabelsById = null,
    string? ViewerRoot = null,
    IReadOnlyDictionary<Guid, string>? OwnerRootsById = null,
    IReadOnlyDictionary<Guid, OwnerRootFact>? CreatorFacts = null,
    IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>? UnknownBlockers = null);

/// <summary>
/// The one truth about how a task reads. Every surface that shows a task — h9k status,
/// h9k task list, h9k project list's rollups, h9k project show, h9k task show — composes its
/// rows here rather than re-deriving the rules.
/// <para>
/// The board answers four questions with three surfaces (Decisions Log #66): the lifecycle
/// <see cref="LifecycleState"/>, the live <see cref="TaskPhase"/>, and the composed
/// <see cref="TaskAttention"/>, with a Published row's derived facts beside them. This type owns
/// the first and delegates the rest to <see cref="TaskPhaseComposer"/>,
/// <see cref="AttentionComposer"/>, and <see cref="PublishedFacts"/>.
/// </para>
/// </summary>
internal static class TaskStatusComposer
{
    private static readonly TimeSpan StallThreshold = TimeSpan.FromHours(1);

    /// <summary>
    /// Loads every task and composes its display row. The whole table is read because the
    /// rollups count across it; when task volume outgrows that, the bounding that list
    /// commands apply to their output is where server-side paging goes.
    /// </summary>
    public static async Task<IReadOnlyList<TaskStatusRow>> ComposeAllAsync(
        IQuerySession session, DateTimeOffset now, CancellationToken cancellationToken)
    {
        IReadOnlyList<TaskListItem> tasks = await session.Query<TaskListItem>().ToListAsync(cancellationToken);
        if (tasks.Count == 0)
        {
            return [];
        }

        TaskStatusContext context = await LoadContextAsync(session, tasks, now, cancellationToken);
        return [.. tasks.Select(task => Compose(task, context, now))];
    }

    /// <summary>
    /// One task's row, for the surfaces that show exactly one (h9k task show). The caller's
    /// detail document comes in with it because it can answer something the lean row cannot:
    /// see <see cref="RecordedFailureReason"/>. This is the one caller that asks
    /// <see cref="Compose"/> to keep the short fingerprint beside a HeldElsewhere row's owner
    /// label — <see cref="ComposeAllAsync"/>'s board surfaces stay bare (independent pre-PR
    /// review, cycle 2, conformance lens).
    /// </summary>
    public static async Task<TaskStatusRow?> ComposeOneAsync(
        IQuerySession session, TaskDetails details, DateTimeOffset now, CancellationToken cancellationToken)
    {
        TaskListItem? task = await session.LoadAsync<TaskListItem>(details.Id, cancellationToken);
        if (task is null)
        {
            return null;
        }

        task.FailureReason = RecordedFailureReason(task, details);
        return Compose(
            task, await LoadContextAsync(session, [task], now, cancellationToken), now,
            keepFingerprintBesideHeldByOwnerLabel: true);
    }

    /// <summary>
    /// The failure reason this task actually recorded, taken from the detail document when the
    /// lean row cannot answer. <see cref="TaskListItem.FailureReason"/> arrived with the three
    /// surfaces (Decisions Log #66), so a row last written before that has no key for it and the
    /// attention line composes "the failure was recorded without a reason" — while
    /// <see cref="TaskDetails.FailureReason"/> has carried the text all along, including on the
    /// launch-failure path, which fails a task before the run stream exists and so leaves no run
    /// document to read it off either. <c>TaskLifecycleProjectionBackfill</c> repairs both at the
    /// next daemon start; until it runs, the reader is exactly the person inspecting a launch
    /// failure with no daemon up, and stating an absence the records contradict is the
    /// never-guess rule pointed the wrong way.
    /// <para>
    /// Both documents are projections of the same stream, so the substituted text is the reason
    /// the same <c>TaskFailed</c> would have written on the lean row, never a different one. The
    /// row is written to in memory only: this is a query session, which persists nothing.
    /// </para>
    /// </summary>
    private static string? RecordedFailureReason(TaskListItem task, TaskDetails details) =>
        task.State == TaskState.Failed && task.FailureReason.IsBlank()
            ? details.FailureReason
            : task.FailureReason;

    /// <summary>
    /// Everything the given rows read, in one pass. RunDetails rather than the leaner
    /// RunListItem because the phase line is composed from the run's records — its cycle, its
    /// failing checks, its unresolved threads, and above all the session it has in flight.
    /// <para>
    /// The run documents are loaded by id rather than swept, because RunDetails is the heaviest
    /// document the platform keeps and only the tasks' <em>current</em> runs compose anything;
    /// every other run a task has ever had is history that no row reads. The reference tables
    /// (projects, owners, nodes) are small and swept whole.
    /// </para>
    /// </summary>
    private static async Task<TaskStatusContext> LoadContextAsync(
        IQuerySession session,
        IReadOnlyList<TaskListItem> tasks,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        Guid[] runIds = [.. tasks.Select(task => task.CurrentRunId).OfType<Guid>().Distinct()];
        IReadOnlyList<ProjectDetails> projectDetails = await session.Query<ProjectDetails>().ToListAsync(cancellationToken);
        Dictionary<Guid, string> projects = projectDetails.ToDictionary(p => p.Id, p => p.Name);
        // security review idea 6be68ee2, process-injection finding 1: computed for every project
        // from the same read, never per row — the identical "one measurement, every reader" shape
        // the other reference tables in this method already follow.
        Dictionary<Guid, bool> gateSetUnaccepted = projectDetails.ToDictionary(
            p => p.Id, p => !GateSetAcceptance.Decide(p.AcceptedVerifyCommands, p.VerifyCommands).Proceed);
        IReadOnlyList<OwnerDetails> ownerDetails = await session.Query<OwnerDetails>().ToListAsync(cancellationToken);
        Dictionary<Guid, string> owners = ownerDetails.ToDictionary(o => o.Id, o => o.Name);
        Dictionary<Guid, string> ownerRootsById = ownerDetails
            .Where(o => o.RootFingerprint.IsNotBlank())
            .ToDictionary(o => o.Id, o => o.RootFingerprint!);
        Dictionary<string, string> ownersByFingerprint = ownerDetails
            .Where(o => o.RootFingerprint is not null)
            .GroupBy(o => o.RootFingerprint!)
            .ToDictionary(group => group.Key, group => group.First().Name);
        Dictionary<Guid, string> nodes = (await session.Query<NodeDetails>().ToListAsync(cancellationToken))
            .ToDictionary(n => n.Id, n => n.MachineName);
        Dictionary<Guid, RunDetails> runs = runIds.Length == 0
            ? []
            : (await session.LoadManyAsync<RunDetails>(cancellationToken, runIds)).ToDictionary(r => r.Id);
        Dictionary<Guid, RunActivity> activity = runIds.Length == 0
            ? []
            : (await session.LoadManyAsync<RunActivity>(cancellationToken, runIds)).ToDictionary(a => a.Id);
        Guid[] projectIds = [.. tasks.Select(task => task.ProjectId).Distinct()];
        Dictionary<Guid, ProjectMemberLabels> projectMemberLabelsById = projectIds.Length == 0
            ? []
            : (await session.LoadManyAsync<ProjectMemberLabels>(cancellationToken, projectIds)).ToDictionary(l => l.Id);
        // Every other describe-only caller (OperatingSettingsResolver, and through it
        // h9k config show and h9k daemon status) deliberately reads through the non-throwing
        // TryReadOperatingSettingsAsync so a malformed config file degrades to the built-in
        // default instead of taking the caller down. A board render is exactly such a caller —
        // ReadOperatingSettingsAsync is the write path's throwing variant, reserved for a merge
        // write that genuinely cannot proceed until the file parses — so h9k status, task list,
        // task show, project list/show and epic list/show must not die on a config-file value
        // this render does not even write (independent pre-PR review, cycle 1).
        OperatingSettings operatingSettings =
            (await PlatformConfigFile.TryReadOperatingSettingsAsync(cancellationToken)).Settings;

        // Who the viewer is, found the way every other pane finds this machine's own node
        // (StatusCommand.WriteIdentityLineAsync) and the way TaskOwnerGuard finds its acting owner:
        // this machine's node, its owner, that owner's root.
        string machineName = Environment.MachineName;
        Guid? viewerOwnerId = (await session.Query<NodeDetails>()
            .Where(n => n.MachineName == machineName)
            .Take(1).ToListAsync(cancellationToken)).FirstOrDefault()?.OwnerId;
        string? viewerRoot = viewerOwnerId is { } ownerId
            ? ownerRootsById.GetValueOrDefault(ownerId)
            : null;
        Guid[] creatorTaskIds = [.. tasks.Where(TaskListItemOwnerFacts.NeedsCreator).Select(task => task.Id)];
        IReadOnlyDictionary<Guid, OwnerRootFact> creatorFacts = viewerRoot is null
            ? new Dictionary<Guid, OwnerRootFact>()
            : await TaskOwnerFactsReader.ReadCreatorsAsync(
                session, creatorTaskIds, ownerId => ownerRootsById.GetValueOrDefault(ownerId), cancellationToken);

        return new TaskStatusContext(
            runs,
            activity,
            projects,
            owners,
            nodes,
            ProcessSessionObserver.Instance,
            Environment.MachineName,
            await DispatchPressure.ReadAsync(session, now, cancellationToken),
            BudgetParkedByProject(tasks, runs),
            await ReadTrackerHoldsAsync(session, tasks, now, cancellationToken),
            operatingSettings.InteractiveClaimStaleAfterDays ?? OperatingSettings.DefaultInteractiveClaimStaleAfterDays,
            await ReadHolderClaimHoldsAsync(session, tasks, now, cancellationToken),
            ownersByFingerprint,
            gateSetUnaccepted,
            projectMemberLabelsById,
            viewerRoot,
            ownerRootsById,
            creatorFacts,
            await ReadUnknownBlockersAsync(session, tasks, cancellationToken));
    }

    /// <summary>
    /// The unmet blockers each Blocked task names that this node has no task for. Tasks already in
    /// hand answer for themselves, so the board costs no query at all when every blocker is among
    /// the rows it is showing; one row (h9k task show) asks the store about only the ids it cannot
    /// place.
    /// </summary>
    private static async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> ReadUnknownBlockersAsync(
        IQuerySession session, IReadOnlyList<TaskListItem> tasks, CancellationToken cancellationToken)
    {
        HashSet<Guid> known = [.. tasks.Select(task => task.Id)];
        Guid[] unplaced =
        [
            .. tasks
                .Where(task => task.State == TaskState.Blocked)
                .SelectMany(task => task.UnmetDependencies)
                .Distinct()
                .Where(id => !known.Contains(id)),
        ];
        if (unplaced.Length > 0)
        {
            known.UnionWith(await session.Query<TaskListItem>()
                .Where(task => task.Id.IsOneOf(unplaced))
                .Select(task => task.Id)
                .ToListAsync(cancellationToken));
        }

        return tasks
            .Where(task => task.State == TaskState.Blocked)
            .Select(task => (task.Id, Unknown: UnknownBlocker.Among(task.UnmetDependencies, known, task.DeadDependencies)))
            .Where(entry => entry.Unknown.Count > 0)
            .ToDictionary(entry => entry.Id, entry => entry.Unknown);
    }

    /// <summary>
    /// Why this machine's own dispatch sweep last left each of these tasks Queued behind its
    /// project's claim gate (idea 64c75e43), loaded by id for the tasks actually on screen rather
    /// than swept whole — the same reasoning the run documents above are loaded by id.
    /// <para>
    /// Only holds this machine published are read, and only ones fresh enough to describe now
    /// (<see cref="DispatchPressure.Freshness"/>). Another machine's node has its own tracker
    /// identity, so its hold says nothing about whether the queue here is moving; and a hold left
    /// behind by a daemon that has since stopped, or by a task that has since been claimed
    /// elsewhere, would otherwise go on explaining a wait that has already ended.
    /// </para>
    /// <para>
    /// Queried by task rather than loaded by key, because the key carries the node as well as the
    /// task (<see cref="TrackerClaimHold.KeyFor"/>) and a reader knows only the machine it is on.
    /// The newest per task wins for the reason <see cref="DispatchPressure.ReadAsync"/> orders its
    /// own read that way: one machine re-registering as a new node leaves the retired node's row
    /// behind under this same machine name, and there is nothing to be learned from a sweep that
    /// node is no longer making.
    /// </para>
    /// </summary>
    private static async Task<IReadOnlyDictionary<Guid, TrackerClaimHold>> ReadTrackerHoldsAsync(
        IQuerySession session,
        IReadOnlyList<TaskListItem> tasks,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        Guid[] queued = [.. tasks.Where(task => task.State == TaskState.Queued).Select(task => task.Id)];
        if (queued.Length == 0)
        {
            return new Dictionary<Guid, TrackerClaimHold>();
        }

        string machineName = Environment.MachineName;
        return (await session.Query<TrackerClaimHold>()
                .Where(hold => hold.MachineName == machineName && hold.TaskId.IsOneOf(queued))
                .ToListAsync(cancellationToken))
            .Where(hold => now - hold.ObservedAt <= DispatchPressure.Freshness)
            .GroupBy(hold => hold.TaskId)
            .ToDictionary(
                holds => holds.Key,
                holds => holds.OrderByDescending(hold => hold.ObservedAt).First());
    }

    /// <summary>
    /// Why this machine's own dispatch sweep last stood a claim down at the ledger record's own
    /// holder lock (idea 202383dc, A3b), loaded by id for the tasks actually on screen — the same
    /// reasoning and the same freshness gate <see cref="ReadTrackerHoldsAsync"/> gives the
    /// tracker-assignee gate's own hold, and for the identical reason: a stand-down left behind by
    /// a daemon that has since stopped, or by a task claimed elsewhere since, must not go on
    /// explaining a wait that has already ended.
    /// </summary>
    private static async Task<IReadOnlyDictionary<Guid, TaskHolderClaimHold>> ReadHolderClaimHoldsAsync(
        IQuerySession session,
        IReadOnlyList<TaskListItem> tasks,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        Guid[] queued = [.. tasks.Where(task => task.State == TaskState.Queued).Select(task => task.Id)];
        if (queued.Length == 0)
        {
            return new Dictionary<Guid, TaskHolderClaimHold>();
        }

        string machineName = Environment.MachineName;
        return (await session.Query<TaskHolderClaimHold>()
                .Where(hold => hold.MachineName == machineName && hold.TaskId.IsOneOf(queued))
                .ToListAsync(cancellationToken))
            .Where(hold => now - hold.ObservedAt <= DispatchPressure.Freshness)
            .GroupBy(hold => hold.TaskId)
            .ToDictionary(
                holds => holds.Key,
                holds => holds.OrderByDescending(hold => hold.ObservedAt).First());
    }

    /// <summary>
    /// One row's three surfaces. The lifecycle state is composed first because it decides
    /// whether a phase applies at all; the session is observed once and shared by the phase and
    /// the attention line, so the two cannot disagree about whether anything is running.
    /// </summary>
    public static TaskStatusRow Compose(
        TaskListItem task, TaskStatusContext context, DateTimeOffset now,
        bool keepFingerprintBesideHeldByOwnerLabel = false)
    {
        RunDetails? run = task.CurrentRunId is { } runId ? context.Runs.GetValueOrDefault(runId) : null;
        LifecycleState state = State(task, run, context);

        // A teammate's task is told apart before anything else is composed: its stored cause, phase
        // and lever are written in its owner's voice ("your review", "needs you") and replicate to
        // every node, so composing them here would hand this viewer a line addressed to somebody else.
        if (ViewerCheck(task, context) is { IsViewers: false } teammate)
        {
            return ComposeTeammate(task, run, state, context, teammate.Owner);
        }

        bool onThisMachine = run is not null
            && context.NodeMachines.GetValueOrDefault(run.NodeId) == context.MachineName;
        SessionLiveness session = Observe(run, onThisMachine, context.Sessions, context.MachineName);
        string project = context.Projects.GetValueOrDefault(task.ProjectId) ?? "?";

        // Which measured limit is holding this row back, if either is (Decisions Log #64, #140).
        // Null covers "the node and the project both have room" and "nothing current was
        // measured" alike, and every surface reading it then says nothing about slots rather
        // than inventing a contention nobody observed (AGENTS.md, the never-guess rule).
        // gateSetUnaccepted (security review idea 6be68ee2, process-injection finding 1) is read
        // straight off the project's own current and accepted gate sets, never off a published
        // sweep measurement, so it applies to a Queued row whether or not this node has swept
        // recently.
        QueueHold? held = QueueHold.For(
            task, project, context.Pressure, context.GateSetUnaccepted?.GetValueOrDefault(task.ProjectId) ?? false);
        TrackerClaimDecision? heldByTracker = HeldByTracker(task, context);
        TaskHolderClaimHold? heldByLedgerHolder = HeldByLedgerHolder(task, context);

        TaskPhase phase = TaskPhaseComposer.Compose(task, run, state, session, now, held, heldByTracker);
        (bool stalled, string activity) = Silence(task, run, state, session, context, now);
        TaskAttention attention = AttentionComposer.Compose(
            task, run, state, phase, stalled, now,
            context.BudgetParkedRuns?.GetValueOrDefault(task.ProjectId) ?? 0,
            context.InteractiveClaimStaleAfterDays,
            context.MachineName,
            held,
            project);
        AttentionBucket group = Group(task, run, state, attention, stalled, teammates: false);

        // idea 202383dc: an owner can place a task on one of their own nodes — advisory to
        // dispatch only, so it rides beside the assignee's own name rather than replacing it.
        string assigneeDisplay = task.AssigneeOwnerId is { } assigneeOwnerId
            ? AssigneeDisplay(assigneeOwnerId, task.AssigneeOwnerFingerprint, context, task.ProjectId)
            : string.Empty;
        if (assigneeDisplay.IsNotBlank() && task.State.IsPreDispatch)
        {
            assigneeDisplay = $"{assigneeDisplay} · not queued";
        }

        if (task.PlacedOnNodeId is { } placedOnNodeId)
        {
            assigneeDisplay = assigneeDisplay.IsBlank()
                ? $"placed: {DomainId.Short(placedOnNodeId)}"
                : $"{assigneeDisplay} (placed: {DomainId.Short(placedOnNodeId)})";
        }

        return new TaskStatusRow(
            task.Id,
            task.ProjectId,
            task.EpicId,
            state,
            run?.State ?? RunState.Unknown,
            phase,
            attention,
            group,
            PublishedFacts.Compose(
                task, state, held, heldByTracker, now, heldByLedgerHolder, context.OwnersByFingerprint,
                context.ProjectMemberLabelsById?.GetValueOrDefault(task.ProjectId),
                keepFingerprintBesideHeldByOwnerLabel,
                context.UnknownBlockers?.GetValueOrDefault(task.Id)),
            project,
            task.Objective,
            task.Type.Value,
            activity,
            task.PullRequestUrl ?? string.Empty,
            stalled,
            Priority(group, state),
            task.AddedAt,
            assigneeDisplay,
            task.UnmetDependencies,
            // Whichever hold this row carries, so a stacked child whose parent pull request closed
            // unmerged reads the same as one whose local blocker died (TaskListItem.BlockingHoldReason).
            task.BlockingHoldReason,
            held,
            task.AssignedAt,
            task.QueuePriorityMarked,
            task.Rank,
            heldByTracker is not null,
            ExternalReference: task.ExternalReference ?? string.Empty,
            SecondaryExternalReference: task.SecondaryExternalReference ?? string.Empty,
            PartialHistoryHeld: IsPartialHistoryHeld(task));
    }

    /// <summary>
    /// Whether the viewer may call this task their own, by <see cref="TaskViewerRule"/> over the
    /// facts the row carries: the identical ownership rule the task commands ask, so the board and
    /// the commands cannot disagree about whose task it is. Null when this node's owner has no root
    /// to compare against, which reads as the viewer's (<see cref="TaskStatusContext.ViewerRoot"/>).
    /// </summary>
    private static TaskViewerCheck? ViewerCheck(TaskListItem task, TaskStatusContext context)
    {
        if (context.ViewerRoot is not { Length: > 0 } viewerRoot)
        {
            return null;
        }

        TaskOwnerFacts facts = TaskListItemOwnerFacts.From(
            task,
            ownerId => context.OwnerRootsById?.GetValueOrDefault(ownerId),
            context.CreatorFacts?.GetValueOrDefault(task.Id));
        return TaskViewerRule.Decide(viewerRoot, facts, task.PendingTakeRequestedByOwnerRootFingerprint);
    }

    /// <summary>
    /// A teammate's row: its state word, its objective and who owns it, and nothing the owner's own
    /// voice wrote. No phase, no attention cause or lever, no derived facts and no queue hold are
    /// composed, because every one of them either quotes a summary stored once in the owner's
    /// words or names an act only the owner may take. The owner is named through
    /// <see cref="MemberLabelResolver"/>, so a teammate with no declared name keeps their
    /// fingerprint label, and an owner this node cannot resolve is said to be unknown rather than
    /// guessed at.
    /// </summary>
    private static TaskStatusRow ComposeTeammate(
        TaskListItem task, RunDetails? run, LifecycleState state, TaskStatusContext context, TaskOwnerCheck owner)
    {
        AttentionBucket group = Group(task, run, state, TaskAttention.None, stalled: false, teammates: true);
        string ownerLabel = owner.OwnerRootFingerprint is { } fingerprint
            ? ExternalText.OneLine(RelayedText.Truncate(
                MemberLabelResolver.LabelForFingerprint(
                    context.ProjectMemberLabelsById?.GetValueOrDefault(task.ProjectId), fingerprint),
                MemberLabelResolver.RenderLimit))
            : string.Empty;
        return new TaskStatusRow(
            task.Id,
            task.ProjectId,
            task.EpicId,
            state,
            run?.State ?? RunState.Unknown,
            TaskPhase.None,
            TaskAttention.None,
            group,
            [],
            context.Projects.GetValueOrDefault(task.ProjectId) ?? "?",
            task.Objective,
            task.Type.Value,
            string.Empty,
            task.PullRequestUrl ?? string.Empty,
            Stalled: false,
            Priority(group, state),
            task.AddedAt,
            Assignee: ownerLabel,
            PartialHistoryHeld: IsPartialHistoryHeld(task),
            TeammateOwner: ownerLabel,
            TeammateNode: TaskNodeStanding.Describe(
                task.HolderNodeId, task.IsInteractiveClaim, task.State, run, task.PlacedOnNodeId));
    }

    /// <summary>
    /// Whether <paramref name="task"/>'s own <c>TaskListItem</c> is headless — see
    /// <see cref="TaskStatusRow.PartialHistoryHeld"/>'s own doc. Two independent tells rather than
    /// one, because either field alone is authoritative: a stream that ever ran <c>TaskAdded</c>
    /// through <c>Create</c> has a real project and a real added time together, always, so either
    /// one reading as its own type's default already proves neither ever did.
    /// </summary>
    private static bool IsPartialHistoryHeld(TaskListItem task) =>
        task.ProjectId == Guid.Empty || task.AddedAt == default;

    /// <summary>
    /// The assignee's own name, resolved by fingerprint first (idea f72138e1) when the assignment
    /// carries one: <paramref name="ownerId"/> is the assigning node's own local Guid for that
    /// owner, which means nothing on a peer node that never registered it (Owner events are
    /// OwnerScoped and never replicate), while the fingerprint is the one fact every node of the
    /// same owner can recognize. The plain id lookup is used only when the assignment carries no
    /// fingerprint at all (an event written before the field existed) — once a fingerprint is
    /// recorded, the id is never trusted on its own: a fingerprint matching this machine's own
    /// owner keeps that owner's local name, exactly as before; any other fingerprint resolves to
    /// this project's own member label (task 21c8f2f3) — the display name, else the declared
    /// login, else the fingerprint's own short prefix, bare here since this column stays terse;
    /// <c>h9k task show</c>'s own <c>AssigneeMarkupAsync</c> resolves the identical fallback but
    /// keeps the short fingerprint beside it, since a detail row does not.
    /// "?" is reachable only on the no-fingerprint path, when the id resolves nothing either.
    /// </summary>
    private static string AssigneeDisplay(
        Guid ownerId, string? ownerFingerprint, TaskStatusContext context, Guid projectId)
    {
        if (ownerFingerprint is not { } fingerprint)
        {
            return context.Owners.GetValueOrDefault(ownerId) ?? "?";
        }

        if (context.OwnersByFingerprint?.GetValueOrDefault(fingerprint) is { } localName)
        {
            return localName;
        }

        string label = MemberLabelResolver.LabelForFingerprint(
            context.ProjectMemberLabelsById?.GetValueOrDefault(projectId), fingerprint);
        return ExternalText.OneLine(RelayedText.Truncate(label, MemberLabelResolver.RenderLimit));
    }

    /// <summary>
    /// How many of the loaded rows each project is holding on the exhausted subscription window
    /// (backlog 40). Grouped by project rather than totalled for the board, because a row states
    /// this count and every browse surface can be filtered to one project: a board-wide total
    /// read on a project-filtered screen tells a human that runs they cannot see are waiting,
    /// which is a number they have no way to check.
    /// </summary>
    private static Dictionary<Guid, int> BudgetParkedByProject(
        IReadOnlyList<TaskListItem> tasks, IReadOnlyDictionary<Guid, RunDetails> runs) =>
        tasks
            .Where(task => task.CurrentRunId is { } runId
                && runs.GetValueOrDefault(runId)?.State == RunState.BudgetParked)
            .GroupBy(task => task.ProjectId)
            .ToDictionary(project => project.Key, project => project.Count());

    /// <summary>
    /// Whether this project's claim gate is what this task is waiting on (idea 64c75e43), read
    /// off the measurement the dispatcher published rather than by asking the tracker here: a
    /// board render must never make a network call, and the board and the dispatcher must not
    /// disagree about why a queue is not moving. Null covers every task nothing is holding, which
    /// includes the whole board on a project whose gate is off.
    /// <para>
    /// Gated on Queued for the same reason <see cref="QueueHold.For"/> is: a hold only ever
    /// describes a task the dispatcher passed over, and a task that has since been claimed —
    /// interactively, or on another machine — is not waiting for anything.
    /// </para>
    /// </summary>
    private static TrackerClaimDecision? HeldByTracker(TaskListItem task, TaskStatusContext context) =>
        task.State == TaskState.Queued && context.TrackerHolds?.GetValueOrDefault(task.Id) is { } hold
            ? TrackerClaimDecision.FromHold(hold)
            : null;

    /// <summary>
    /// Whether this claim last stood down at the ledger record's own holder lock (idea 202383dc,
    /// A3b), read off the measurement the dispatcher published rather than by reading the ledger
    /// here — the identical reasoning <see cref="HeldByTracker"/> gives its own hold, and for the
    /// same reason: a board render must never touch the ledger itself, and the board and the
    /// dispatcher must not disagree about why a queue is not moving. Null covers every task
    /// nothing is holding this way.
    /// </summary>
    private static TaskHolderClaimHold? HeldByLedgerHolder(TaskListItem task, TaskStatusContext context) =>
        task.State == TaskState.Queued ? context.HolderClaimHolds?.GetValueOrDefault(task.Id) : null;

    /// <summary>
    /// What can honestly be said about the sessions a run has in flight — plural, because a
    /// review cycle dispatches one pass per active track and both read at once (Decisions Log
    /// #59). A run is only reported as having lost its process when every process it records is
    /// gone: a cycle whose adversarial pass has already exited while its conformance pass reads
    /// on is a healthy run, and calling it a dead one is the incident this surface exists to
    /// prevent, told backwards. Where the passes disagree the more cautious reading wins —
    /// unobserved outranks gone, because a pid this machine cannot answer for is not evidence
    /// of a death.
    /// <para>
    /// A running gate (task: a run whose verification gate is executing is reported as live work
    /// in progress, never as stalled with no session recorded) is folded in on the same terms:
    /// it is not an agent session, but it is exactly as real a process, and a Verifying run's own
    /// <see cref="RunDetails.ActiveSessions"/> is always empty by the time a gate runs (the agent
    /// session that dispatched it has already completed), so there is never a conflict between
    /// the two to resolve — only ever one or the other actually recorded at a time.
    /// </para>
    /// </summary>
    private static SessionLiveness Observe(RunDetails? run, bool onThisMachine, ISessionObserver observer, string machineName)
    {
        if (run is null)
        {
            return SessionLiveness.NotApplicable;
        }

        List<SessionLiveness> observed = [.. run.ActiveSessions.Where(run.IsPipelineSession).Select(
            session => observer.Observe(
                session.ProcessId, session.StartedAt, SessionOnThisMachine(session, onThisMachine, machineName)))];
        if (run.ActiveGate is { } gate)
        {
            observed.Add(observer.Observe(gate.ProcessId, gate.StartedAt, onThisMachine));
        }

        if (observed.Count == 0)
        {
            return SessionLiveness.NotApplicable;
        }

        if (observed.Contains(SessionLiveness.Alive))
        {
            return SessionLiveness.Alive;
        }

        // Every recorded session or gate answered, and none of them is there. NotApplicable
        // cannot reach here: a recorded session or gate always carries a pid, so the observer
        // only ever returns it for the nothing-recorded case handled above.
        return observed.Contains(SessionLiveness.Unobserved)
            ? SessionLiveness.Unobserved
            : SessionLiveness.Gone;
    }

    /// <summary>
    /// A session's own machine identity when it carries one, ahead of the run-level lookup: an
    /// interactive claim's <c>RunDispatched</c> records <c>NodeId</c> as the sentinel
    /// <see cref="Guid.Empty"/> (never in <c>NodeMachines</c>), so <paramref name="onThisMachine"/>
    /// reads false for it even while running right here — the same disagreement
    /// <c>InteractiveSessionLiveness.EnsureNotAttachedElsewhere</c> already resolves by reading
    /// <see cref="ActiveSession.MachineName"/> directly (adversarial review, cycle 3, following
    /// cycle 2's finding). A daemon-dispatched session carries no <c>MachineName</c> of its own —
    /// blank, never assumed to be this machine — so it falls back to the run-level answer exactly
    /// as before.
    /// </summary>
    private static bool SessionOnThisMachine(ActiveSession session, bool onThisMachine, string machineName) =>
        session.MachineName.IsNotBlank()
            ? session.MachineName == machineName
            : onThisMachine;

    /// <summary>
    /// Where the work is, in the seven words a human reads (Decisions Log #66). Nothing here is
    /// persisted: Queued, Blocked and Claimed keep their streams untouched and are shown as the
    /// lifecycle state they amount to, with the distinction moved onto the derived-facts line
    /// (<see cref="PublishedFacts"/>) or the phase line.
    /// <para>
    /// The one rule worth stating out loud is Done. It renders only at <em>true</em> closeout —
    /// the merge observed — which is exactly the bar the dependency rule uses (TASK-MODEL.md
    /// §2.3). Everything between the push and that observation is Delivered, including the
    /// window the old display called Done while the pull request was still open and follow-up
    /// runs were still going (the origin confusion, task 17).
    /// </para>
    /// </summary>
    private static LifecycleState State(TaskListItem task, RunDetails? run, TaskStatusContext context)
    {
        if (HeldElsewhere(task, context))
        {
            return LifecycleState.HeldElsewhere;
        }

        bool pushed = task.PullRequestUrl.IsNotBlank();
        return State(task.State, pushed, Closed(run, pushed));
    }

    /// <summary>
    /// Whether a Claimed task's holder is a node this install has never registered locally (idea
    /// 202383dc, M2a) — the rendering test for a replicated claim. <see cref="TaskListItem.ClaimedByNodeId"/>
    /// is preserved verbatim on a replicated <c>TaskClaimed</c> fact, but a foreign node's own
    /// <c>NodeDetails</c> never replicates (node identity is node-scoped), so a claimant absent
    /// from <see cref="TaskStatusContext.NodeMachines"/> — which only ever holds nodes THIS
    /// install's own database has a <c>NodeRegistered</c> stream for — can only be a node this
    /// claim traveled in from. The interactive-claim sentinel (<see cref="TaskListItem.IsInteractiveClaim"/>,
    /// <see cref="Guid.Empty"/>) is never a foreign node and is excluded explicitly rather than
    /// relying on it also being absent from <c>NodeMachines</c>.
    /// </summary>
    private static bool HeldElsewhere(TaskListItem task, TaskStatusContext context) =>
        task.State == TaskState.Claimed
        && task.ClaimedByNodeId is { } claimedByNodeId
        && claimedByNodeId != Guid.Empty
        && !context.NodeMachines.ContainsKey(claimedByNodeId);

    /// <summary>
    /// The same word for a task seen from a dependent's side, so the blocker list on
    /// <c>h9k task show</c> and <c>h9k task queue</c> spells a blocker exactly as that blocker's
    /// own row does. Closeout is read from the dependency rule itself
    /// (<see cref="TaskDependency.IsClosedOut"/>, the merge the closeout monitor observed), which
    /// is the point: a blocker whose pull request is open reads Delivered on both screens instead
    /// of claiming Done beside the mark that says it is still holding the dependent back.
    /// <para>
    /// A blocker that never pushed is closed out for display purposes for the reason
    /// <see cref="Closed"/> gives — there was never a merge to observe — even though the
    /// dependency rule still refuses it. That disagreement is the dependency rule's, not the
    /// display's, and the mark beside the word plus the recorded death reason are what say so.
    /// </para>
    /// </summary>
    public static LifecycleState State(TaskDependency dependency)
    {
        bool pushed = dependency.PullRequestUrl.IsNotBlank();
        return State(dependency.State, pushed, !pushed || dependency.IsClosedOut);
    }

    /// <summary>
    /// The mark the word above depends on, three answers rather than two: a blocker that will
    /// never close out reads differently from one that simply has not yet, because only one of
    /// them needs a human (Decisions Log #34). It lives beside <see cref="State(TaskDependency)"/>
    /// because that method's honesty rests on it — a blocker that never pushed is spelt Done there
    /// while the dependency rule still refuses it, and the mark is the whole of what says so, so a
    /// screen that prints the word without the mark prints a contradiction. Origin incident
    /// (2026-08-22, pre-PR review cycle 4): <c>h9k task queue</c> listed a hand-resolved blocker
    /// as "(Done)" directly under the sentence saying it had not closed out.
    /// <para>
    /// Four answers rather than three once a stacked edge is in play, for the same reason: the
    /// stacked bar is met at Delivered, and a blocker met there has not closed out — its pull
    /// request is still open. Printing the closeout word for it would contradict the Delivered this
    /// row's own state word carries, and the sentence above it that says the stacked edge is met at
    /// Delivered, which is the same 2026-08-22 contradiction one bar further down (independent
    /// pre-PR review, 2026-09-07, adversarial lens).
    /// </para>
    /// </summary>
    /// <param name="stackedOnTaskId">
    /// The dependent's own declared stacked edge (<c>TaskDetails.StackedOnTaskId</c>), null on every
    /// unstacked task — what decides whether this blocker is met at Delivered or only at true
    /// closeout (task: a stacked pull-request edge exists as an explicit opt-in dependency). Read
    /// through <see cref="StackedEdgeRules"/> rather than off the dependency alone, so this mark and
    /// the dispatcher's own reading of the same edge can never disagree.
    /// </param>
    public static string DependencyMark(TaskDependency dependency, Guid? stackedOnTaskId = null) =>
        !StackedEdgeRules.Blocks(stackedOnTaskId, dependency)
            ? dependency.IsClosedOut ? "[green]closed out[/]" : "[green]met at Delivered[/]"
        : StackedEdgeRules.IsDead(stackedOnTaskId, dependency) ? "[red]never closes out[/]"
        : stackedOnTaskId == dependency.Id ? "[yellow]waiting (stacked: met at Delivered)[/]"
        : "[yellow]waiting[/]";

    /// <summary>
    /// The mapping itself, over the two facts every caller can answer: whether the work was
    /// pushed, and whether its closeout was actually observed.
    /// </summary>
    private static LifecycleState State(TaskState state, bool pushed, bool closedOut)
    {
        return state.Value switch
        {
            "Draft" => LifecycleState.Draft,
            // The three pre-dispatch states are one word on screen; which of them it is, is a
            // fact on the line below. A reopened task carrying a pull request is a follow-up in
            // flight, which is Delivered work rather than work waiting to start.
            "Published" or "Queued" or "Blocked" => pushed ? LifecycleState.Delivered : LifecycleState.Published,
            "Claimed" or "NeedsHuman" => pushed ? LifecycleState.Delivered : LifecycleState.Working,
            // A posted review waiting on its author (task: a pr-review task stays open while the
            // pull request's review threads are unresolved). Only one state ever reads as this
            // word: NeedsHuman is deliberately NOT folded in here even while a follow-through is
            // open on it, because the whole point of that transition is that the row goes red and
            // asks for the reviewer — showing it as Waiting would hide exactly the moment this
            // feature exists to surface.
            "AwaitingAuthor" => LifecycleState.Waiting,
            // Merged, or closed with nothing to watch: the story is over either way. A pull
            // request closed without merging is deliberately NOT Done — closeout ended, but not
            // the way Done claims, and the attention line says so.
            "Done" => closedOut ? LifecycleState.Done : LifecycleState.Delivered,
            "Failed" => LifecycleState.Failed,
            // Backlog 33 renames the persisted word; until then both spellings show as Archived,
            // and after it lands nothing here has to change.
            "Abandoned" or "Archived" => LifecycleState.Archived,
            _ => LifecycleState.Unknown,
        };
    }

    /// <summary>
    /// Whether the closeout the task claims is actually over. A merge observation is what counts
    /// (log #34's dependency rule, the same bar); a run that reached Completed carries that
    /// observation, and a task closed with no pull request at all had nothing to observe.
    /// <para>
    /// The no-pull-request answer is given before the run is read at all, because a task closed
    /// by hand keeps the run document it was closed on top of: <c>TaskResolved</c> does not clear
    /// <c>CurrentRunId</c>, so <c>h9k task resolve &lt;id&gt; --reason "…"</c> with no --pr leaves
    /// the failed run's document in place. Reading that run's state would render a task that never
    /// pushed anything as Delivered, which claims a push and a pending merge that never existed.
    /// </para>
    /// </summary>
    private static bool Closed(RunDetails? run, bool pushed) => (run, pushed) switch
    {
        (_, false) => true,
        ({ PullRequestMergedAt: not null }, _) => true,
        ({ State.Value: "Completed" }, _) => true,
        _ => false,
    };

    /// <summary>
    /// Whether live work has gone quiet, and the age string the pane prints beside it. Two
    /// different silences count: a stream that stopped producing, and a session the machine says
    /// is gone while the run still believes in it — the second is the one that would have caught
    /// the 2026-08-22 incident from the other side.
    /// </summary>
    private static (bool Stalled, string Activity) Silence(
        TaskListItem task,
        RunDetails? run,
        LifecycleState state,
        SessionLiveness session,
        TaskStatusContext context,
        DateTimeOffset now)
    {
        if (run is null || !Live(task, run, state))
        {
            return (false, string.Empty);
        }

        if (session == SessionLiveness.Gone)
        {
            // An interactive claim has no lease or heartbeat (Decisions Log #103): closing the
            // terminal is a normal way to leave, and h9k task drive re-enters the same claim.
            // Reporting the gone process as a stall renames that wait for the operator as a
            // machine failure, the same misfiling Live's own doc comment argues against for a
            // parked run — and the lever it would print (h9k logs) is unusable here, since an
            // interactive session runs attached to the tty and never writes a stream file
            // (adversarial review, cycle 4).
            //
            // Past the build the recorded interactive session is the owner's driving session, not
            // the claim being waited on, so it explains nothing about a pipeline process that is
            // gone (RunDetails.IsPipelineSession, the filter Observe applies on the same ground).
            return run.ActiveSessions.Any(activeSession => activeSession.Role == AgentRole.Interactive && run.IsPipelineSession(activeSession))
                ? (false, string.Empty)
                : (true, "process gone");
        }

        // A gate (build or test) runs inside the daemon's own process and never writes to the
        // agent stream at all (task: a run whose verification gate is executing is reported as
        // live work in progress, never as stalled with no session recorded) — so the
        // stream-silence clock below, which measures exactly that, would otherwise start ticking
        // the moment the agent session that dispatched the gate ended and keep ticking for the
        // gate's whole run, eventually reporting a live gate as a silent stream. Its own process
        // (already folded into `session` above by Observe) is the liveness that matters here
        // instead: Gone is handled by the branch just above — with nothing else running for it
        // to explain away, it always reports the gate itself gone — so reaching this line with a
        // gate still recorded means the clock never starts at all.
        //
        // Gated on no agent session also being recorded (adversarial review, cycle 1, low): the
        // daemon deliberately never writes GateEnded across its own shutdown mid-gate, so a
        // restart that leaves no further gate for this run can strand ActiveGate set for the
        // rest of the run's life. Bypassing the clock unconditionally on that stale record would
        // hide a later agent session — recovery or review — that is genuinely alive but has gone
        // quiet, exactly the silence this clock exists to catch. A gate actually running never
        // has an agent session recorded alongside it (VerifyingPhase's own doc), so this narrows
        // nothing for the live case the fix above was written for.
        if (run.ActiveGate is not null && !run.ActiveSessions.Exists(run.IsPipelineSession))
        {
            return (false, string.Empty);
        }

        if (!context.Activity.TryGetValue(run.Id, out RunActivity? activity))
        {
            return (false, string.Empty);
        }

        TimeSpan silence = now - activity.LastActivityAt;
        return (silence > StallThreshold, RelativeAge(silence));
    }

    /// <summary>
    /// Whether silence means anything on this row. It only does where the platform owns the next
    /// move: a run the daemon believes is executing right now. A parked run and an agent that
    /// asked a question are quiet <em>by design</em> — their last activity stamp freezes at the
    /// park, because nothing writes to the stream while a human holds the worktree — so measuring
    /// them against the stall threshold turns every such row red-and-then-Stalled an hour later,
    /// which both misfiles it out of the Needs-you count and renames a wait for a human as a
    /// machine failure.
    /// </summary>
    private static bool Live(TaskListItem task, RunDetails run, LifecycleState state) =>
        (state == LifecycleState.Working || state == LifecycleState.Delivered)
        && task.State == TaskState.Claimed
        && run.State != RunState.ReviewParked
        && run.State != RunState.CloseoutParked
        // A budget park is quiet by design for the same reason (backlog 40): the session
        // that hit the limit has exited and nothing writes to the stream until the retry sweep
        // resumes it, so measuring it against the stall threshold would rename an automatic wait
        // as a machine failure an hour later.
        && run.State != RunState.BudgetParked
        // A node-wide launch hold is quiet by design for the identical reason (task: a session
        // that exits at once with no work done is treated as the node failing to launch
        // sessions), and can stand far longer than the stall threshold during a real outage —
        // without this, every held row would eventually misreport as Stalled (a machine
        // failure) ahead of AttentionComposer's own WaitingHandled branch for it, which checks
        // stalled first and would never be reached.
        && run.State != RunState.LaunchHeld;

    /// <summary>
    /// The coarse bucket the rollups count and h9k status groups by. Single assignment on
    /// purpose: every task lands in exactly one, so a project's counts sum to its tasks.
    /// The groups follow the lifecycle vocabulary now, with the two that are really questions
    /// about attention — needs-you and stalled — taken first, because that is the order a human
    /// reads the board in.
    /// </summary>
    private static AttentionBucket Group(
        TaskListItem task, RunDetails? run, LifecycleState state, TaskAttention attention, bool stalled,
        bool teammates)
    {
        // Before every other group, including Stalled and NeedsYou: a teammate's task is neither
        // stalled nor waiting on this viewer whatever its recorded run says, so no count of those
        // groups may include it.
        if (teammates)
        {
            return AttentionBucket.Teammates;
        }

        if (stalled)
        {
            return AttentionBucket.Stalled;
        }

        // A Delivered row asking only for its merge is still Delivered work: the attention column
        // says it wants you, and moving every open pull request out of its lifecycle group would
        // empty that group on most boards. That is the whole of the exception — a park, an
        // unanswered question or a pull request nothing is watching any more has genuinely
        // stopped, and belongs in the group a reader scans for work that needs them.
        if (attention.NeedsYou && !AwaitingMerge(task, state, run))
        {
            return AttentionBucket.NeedsYou;
        }

        return state.Word switch
        {
            "Working" => AttentionBucket.Working,
            "Delivered" => AttentionBucket.Delivered,
            "Waiting" => AttentionBucket.Waiting,
            "HeldElsewhere" => AttentionBucket.HeldElsewhere,
            "Failed" => AttentionBucket.NeedsYou,
            "Done" => AttentionBucket.Done,
            "Draft" => AttentionBucket.Draft,
            "Published" => task.State.Value switch
            {
                "Queued" => AttentionBucket.Queued,
                "Blocked" => AttentionBucket.Blocked,
                _ => AttentionBucket.Ready,
            },
            _ => AttentionBucket.Closed,
        };
    }

    /// <summary>
    /// A Delivered row whose only outstanding ask is the merge itself: the pull request is open,
    /// the closeout monitor is still watching it, and nothing has been recorded against it. A
    /// pending Jira write stuck on a rejected credential carries no lifecycle state of
    /// its own (AGENTS.md's own needs-you relay table lists it as one of six reasons a row lands
    /// there), so it can stand on a Delivered, AwaitingReview row exactly as well as it can stand
    /// on any other — and it is never "the merge is yours", so this exception must not swallow it
    /// into the Delivered section, where a reader scanning for a merge decision would never look
    /// for it (independent pre-PR review, adversarial lens, cycle 11).
    /// </summary>
    private static bool AwaitingMerge(TaskListItem task, LifecycleState state, RunDetails? run) =>
        state == LifecycleState.Delivered
        && run?.State == RunState.AwaitingReview
        && !task.PendingJiraWriteIsAuthFailure;

    /// <summary>
    /// Attention-first ordering: what needs a human, then what has gone quiet, then what is
    /// working, then what is waiting on someone else, then the settled rows - and inside a
    /// group, whichever row is holding the most still.
    /// <para>
    /// The group is the major key and the row's own standing the minor one, because the pane
    /// sorts <em>inside</em> a single section: a rank read off the group alone is the same
    /// number for every row it is ever asked to compare, which is no ordering at all.
    /// </para>
    /// </summary>
    private static int Priority(AttentionBucket group, LifecycleState state) =>
        (GroupRank(group) * 10) + RankWithinGroup(group, state);

    /// <summary>
    /// Where a row sits among the others asking the same thing. Only Needs-you separates today:
    /// a park, an unanswered question or a held dependency has a worktree stopped behind it and
    /// nothing moves until it is answered, while a failed task is a decision a human can take
    /// whenever they reach it (Decisions Log #27). Every other group is one kind of wait, so its
    /// rows fall through to the attention level and then to age.
    /// </summary>
    private static int RankWithinGroup(AttentionBucket group, LifecycleState state) =>
        group == AttentionBucket.NeedsYou && state == LifecycleState.Failed ? 1 : 0;

    /// <summary>Which group of rows is read first, in the order the sections are printed.</summary>
    private static int GroupRank(AttentionBucket group) => group switch
    {
        AttentionBucket.NeedsYou => 0,
        AttentionBucket.Stalled => 1,
        AttentionBucket.Working => 2,
        AttentionBucket.Delivered => 3,
        // A posted review waiting on its author ranks just under Delivered work: both are an open
        // pull request being watched, and this one is the wait a reader can do least about.
        AttentionBucket.Waiting => 4,
        AttentionBucket.Queued => 5,
        // The development states rank below dispatched work: they are not waiting on the
        // platform, they are waiting on a human to finish thinking (Blocked is waiting on
        // another task, which is closer to running than either).
        AttentionBucket.Blocked => 6,
        AttentionBucket.Ready => 7,
        AttentionBucket.Draft => 8,
        AttentionBucket.Done => 9,
        // Below Closed: another owner's work is the last thing this viewer's board has to say.
        AttentionBucket.Teammates => 11,
        _ => 10,
    };

    /// <summary>How long ago, in the resolution a human actually reads at a glance.</summary>
    public static string RelativeAge(TimeSpan elapsed) => elapsed switch
    {
        { TotalSeconds: < 90 } => "just now",
        { TotalMinutes: < 90 } => $"{(int)elapsed.TotalMinutes}m ago",
        { TotalHours: < 36 } => $"{(int)elapsed.TotalHours}h ago",
        _ => $"{(int)elapsed.TotalDays}d ago",
    };

    /// <summary>
    /// How long something has been going on, in the same resolution <see cref="RelativeAge"/>
    /// reads at a glance — a span rather than a point, for the lines that say a wait's length
    /// ("a check has been pending 9h") rather than when it started.
    /// </summary>
    public static string RelativeDuration(TimeSpan elapsed) => elapsed switch
    {
        { TotalSeconds: < 90 } => "under a minute",
        { TotalMinutes: < 90 } => $"{(int)elapsed.TotalMinutes}m",
        { TotalHours: < 36 } => $"{(int)elapsed.TotalHours}h",
        _ => $"{(int)elapsed.TotalDays}d",
    };

    /// <summary>
    /// How long a check has been pending, said as a length rather than as a possibility (Decisions
    /// Log #164; origin: a pull request in a teammate's project, whose .NET Framework check lost its
    /// hosted Azure DevOps agent and never received a final status, so it read pending for nine
    /// hours while the only thing any surface said about it was that its checks may still be
    /// reporting). Lives here, beside <see cref="RelativeDuration"/>, because the phase line and
    /// the attention line directly under it both say it and must not drift apart on the wording.
    /// <para>
    /// A record with no anchor says the length is unknown rather than measuring from now, which
    /// would report every such row as a fresh wait — the honest reading of an observation that
    /// predates the anchor being collected is that the length was never recorded (AGENTS.md, never
    /// guess at unobserved facts).
    /// </para>
    /// </summary>
    public static string ChecksPendingClause(DateTimeOffset? pendingSince, DateTimeOffset now) =>
        pendingSince is { } since
            ? $"a check has been pending {RelativeDuration(now - since)}"
            : "a check is still pending, and when it started was not recorded";
}
