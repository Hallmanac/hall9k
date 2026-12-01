using System.ComponentModel;
using System.Globalization;
using Hall9k.Cli.DaemonControl;
using Hall9k.Cli.Infrastructure;
using Hall9k.Cli.Orchestrator;
using Hall9k.Connectors.Replication;
using Hall9k.Connectors.Text;
using Hall9k.Connectors.WorkItems;
using Hall9k.Domain.Features.Learning;
using Hall9k.Domain.Features.Learning.Queries;
using Hall9k.Domain.Features.Courier;
using Hall9k.Domain.Features.Invite;
using Hall9k.Domain.Features.Message;
using Hall9k.Domain.Features.Node;
using Hall9k.Domain.Features.Orchestrator;
using Hall9k.Domain.Features.Owner;
using Hall9k.Domain.Features.Plan;
using Hall9k.Domain.Features.Plan.Projections;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Features.Replication;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Projections;
using Hall9k.Domain.Features.Tasks.Queries;
using Hall9k.Domain.Features.Trust;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Infrastructure.Persistence;
using Hall9k.Domain.Shared.ValueObjects;
using Marten;
using Spectre.Console;
using Spectre.Console.Cli;
using Spectre.Console.Rendering;

namespace Hall9k.Cli.Commands;

/// <summary>
/// The attention pane, not a browse surface: what needs you, what has gone quiet, what is
/// moving. Everything else is a count in the header — browsing lives under the nouns
/// (h9k task list, h9k project list).
/// <para>
/// Every row is up to two lines (Decisions Log #66). The first carries the three surfaces side
/// by side: the lifecycle STATE, the objective, and the ATTENTION column's yes-or-no. The second
/// carries the words — the PHASE line for live work, the derived facts for a Published row, and
/// the attention cause with its lever. A settled row has no second line at all, so a quiet board
/// stays one line per task.
/// </para>
/// </summary>
public sealed class StatusCommand : Hall9kAsyncCommand<StatusCommand.Settings>
{
    /// <summary>Rows per section before the pane stops listing and points at the browse surface.</summary>
    private const int PerSection = 8;

    public sealed class Settings : CommandSettings
    {
        [CommandOption("--everyone")]
        [Description(TeammateRows.EveryoneDescription)]
        public bool Everyone { get; init; }
    }

    protected override async Task<int> ExecuteAsync(Settings settings, CancellationToken cancellationToken)
    {
        // A quiet queue must never be a mystery (Decisions Log #31): say up front when
        // nothing is dispatching and what to do about it. A daemon that h9k daemon start
        // just spawned and that is still booting (assembly resolution and JIT for the
        // entry point, before it ever reaches its own single-instance guard, has taken up
        // to ~15s on at least one real machine, task 92da629d) is not "not running" — that
        // reading is exactly what invited a second h9k daemon start into the first spawn's
        // own singleton lock.
        DaemonBootState daemonState = DaemonProcess.ProbeBootStatus().State;
        switch (daemonState)
        {
            case DaemonBootState.Running:
                break;
            case DaemonBootState.Starting:
                AnsiConsole.MarkupLine(
                    "[yellow]daemon starting[/] — a marker recorded moments ago says a spawn is in "
                    + "flight, though whether it is still booting isn't known here; tasks queue and "
                    + "will dispatch once it is up. Check h9k daemon status shortly.");
                break;
            default:
                AnsiConsole.MarkupLine(
                    "[red]daemon not running[/] — tasks queue but do not dispatch; start it with [bold]h9k daemon start[/]");
                break;
        }

        using var store = CliStore.Open();
        await using IQuerySession session = store.QuerySession();

        await WriteIdentityLineAsync(session, cancellationToken);
        await WriteProjectsNeedingInviteAsync(session, cancellationToken);
        await WriteOwnerLabelNudgesAsync(session, cancellationToken);
        await WriteOrchestratorLineAsync(session, cancellationToken);
        await WriteMessagesLineAsync(session, cancellationToken);
        await WriteReplicatedEventsIgnoredSendersAsync(session, cancellationToken);
        await WriteEventCatchUpRequestsAsync(session, cancellationToken);
        await WriteFleetReconcilesAsync(session, cancellationToken);
        await WriteUnverifiedLedgerWritesAsync(session, cancellationToken);
        await WriteRootRotationsAsync(session, cancellationToken);
        await WriteMergedWithoutCopilotReviewAsync(session, cancellationToken);
        await WriteLessonsOverCapAsync(session, cancellationToken);

        // A headless TaskListItem — its own genesis event never arrived, so Marten auto-vivified
        // it from a tail event with no project, no objective, and a default added time — is never
        // shown here: h9k status carries no --all to ask for it back (TaskListCommand's own
        // ApplyPartialHistoryDefault is where that ask lives), so this pane simply never has one.
        IReadOnlyList<TaskStatusRow> everyoneRows = (await TaskStatusComposer.ComposeAllAsync(
                session, DateTimeOffset.UtcNow, cancellationToken))
            .Where(row => !row.PartialHistoryHeld)
            .ToList();

        // The pane is the viewer's own work: a teammate's row is composed into its own group, so
        // dropping it here keeps it out of every band and every count below, and the header says
        // once how many it is holding back.
        (IReadOnlyList<TaskStatusRow> rows, int hiddenTeammates) = TeammateRows.Apply(everyoneRows, settings.Everyone);
        if (everyoneRows.Count == 0)
        {
            // Printed before the "nothing tracked" line rather than after the header below,
            // because an install with no tasks at all is exactly where this feature's state is
            // load-bearing (Decisions Log #161): a review request GitHub has made of this login
            // that nothing minted a task for leaves a board with no rows on it and a request
            // waiting, which is the origin incident's own shape.
            await WriteAutoPrReviewAsync(session, everyoneRows, DateTimeOffset.UtcNow, cancellationToken);
            await WriteReleaseNoticeAsync(session, daemonState, cancellationToken);

            // A plan started from an idea parks at its gate before any task exists, so a board with no rows can still have
            // something that needs the viewer; the line saying nothing is tracked is only true when nothing is parked either.
            if (await WriteParkedPlansAsync(session, cancellationToken) == 0)
            {
                AnsiConsole.MarkupLine("[dim]Nothing tracked yet. Draft some work with h9k task add.[/]");
            }

            return ExitCodes.Ok;
        }

        string summary = rows.Count == 0
            ? "[dim]no tasks of yours[/]"
            : TaskRollup.From(rows).Summary();
        AnsiConsole.MarkupLine($"[bold]h9k status[/] · {summary}");
        if (hiddenTeammates > 0)
        {
            AnsiConsole.MarkupLine($"[dim]{TeammateRows.HiddenNote(hiddenTeammates, "h9k status")}[/]");
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;

        // Observability precedes enforcement (backlog: spend-governor step three): shown whether
        // or not a budget is set, so the calibration loop (run, observe a week's real burn, set
        // the budget under it, adjust) starts the day this merges rather than the day a number is
        // chosen. Degraded rather than fatal on a DB hiccup — the daemon-not-running banner above
        // already covers the "nothing is reachable" case, and this pane's whole job is to still
        // say something useful when part of the picture is missing.
        SpendPressure? spend = null;
        // Hoisted out of the try below so the queued section's own heading (further down) can
        // scope its period total to the identical window, rather than reparsing spend.Period a
        // second time and risking the two ever reading a different period (task: h9k status
        // reports throughput beside spend).
        SpendPeriod? period = null;
        try
        {
            OperatingSettingsReport spendReport = await OperatingSettingsResolver.ResolveAsync(cancellationToken);
            spend = await SpendPressure.ReadAsync(session, spendReport, now, cancellationToken);
            period = SpendPeriod.FromInput(spend.Period);
            AnsiConsole.MarkupLineInterpolated($"[dim]{spend.SummaryLine}[/]");
            foreach (string line in spend.ByModelLines)
            {
                AnsiConsole.MarkupLineInterpolated($"[dim]{line}[/]");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]spend this period: unavailable ({exception.Message})[/]");
        }

        // Throughput beside spend (task: h9k status reports throughput beside spend, discovery
        // session for idea cc9b7aec): the same period spend was just read for, so the two blocks
        // can never name different windows. Skipped, not degraded to its own error line, when
        // spend itself could not be read — there is no period to scope it to, and the line above
        // already said the picture is incomplete.
        if (period is { } resolvedPeriod)
        {
            try
            {
                DateTimeOffset periodStart = resolvedPeriod.StartOf(now);
                ThroughputSummary throughput = await ThroughputQuery.ReadAsync(
                    session, periodStart, now, now, projectId: null, cancellationToken);
                string? viewerOwnerKey = await ThroughputViewer.ReadOwnerKeyAsync(session, cancellationToken);
                foreach (string line in ThroughputPane.ComposeLines(throughput, resolvedPeriod.Value, viewerOwnerKey))
                {
                    AnsiConsole.MarkupLineInterpolated($"[dim]{line}[/]");
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                AnsiConsole.MarkupLineInterpolated($"[dim]throughput this period: unavailable ({exception.Message})[/]");
            }
        }

        // A project paused at a cap of 0 while the machine sits idle is the one queue state that
        // looks exactly like a fault (Decisions Log #140): the deliberate pause and the forgotten
        // one are the same setting, so the pane says out loud what is held, how much of it, and
        // the one lever that releases it. Nothing raises a cap on its own — the footgun is
        // answered with visibility, not automation — which is precisely why this line has to be
        // unmissable rather than tucked under a section heading.
        //
        // Read from this machine's own last sweep, not re-derived: a cap set a moment ago with no
        // sweep since is not yet a cap the dispatcher enforced, and claiming otherwise would have
        // the pane and the dispatcher disagree.
        DispatchPressure? pressure = null;
        try
        {
            pressure = await DispatchPressure.ReadAsync(session, now, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]node capacity: unavailable ({exception.Message})[/]");
        }

        foreach (string line in PausedProjectLines(rows, pressure))
        {
            AnsiConsole.MarkupLine(line);
        }

        // One unmissable line while a node-wide launch hold stands (task: a session that exits
        // at once with no work done is treated as the node failing to launch sessions) — every
        // held task's own row still reads waiting-but-handled (AttentionComposer), so this is the
        // one place the episode itself, and the fix, is said out loud.
        try
        {
            LaunchHoldStatus? launchHold = await LaunchHoldStatus.ReadAsync(session, cancellationToken);
            if (launchHold is { Active: true })
            {
                AnsiConsole.MarkupLine(launchHold.NeedsYouLine);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]launch hold: unavailable ({exception.Message})[/]");
        }

        // One line per refused Claude Code account: its projects' tasks stay queued and their held runs read
        // waiting, so this is where the refusal and its fix are said out loud.
        try
        {
            foreach (ClaudeAccountRefusalStatus refusal in await ClaudeAccountRefusalStatus.ReadAsync(session, cancellationToken))
            {
                AnsiConsole.MarkupLine(refusal.NeedsYouLine);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]claude code accounts: unavailable ({exception.Message})[/]");
        }

        await WriteReleaseNoticeAsync(session, daemonState, cancellationToken);

        // The unfiltered rows, because the review-request pane names a task covering a request only
        // when that task is the viewer's own, and can only tell that from the row's own group.
        await WriteAutoPrReviewAsync(session, everyoneRows, now, cancellationToken);
        await WriteNonMemberFeedbackAsync(session, everyoneRows, cancellationToken);
        await WriteCooperativeTakeAsync(session, now, cancellationToken);
        await WriteOwnerActAsync(session, now, cancellationToken);

        // A parked plan is something that needs the viewer, so it counts toward `listed`: a pane that printed the park
        // line must never go on to say nothing needs you.
        int listed = await WriteParkedPlansAsync(session, cancellationToken);
        listed += Section(rows, AttentionBucket.NeedsYou, "needs-you", "[red bold]Needs you[/]", now);
        listed += Section(rows, AttentionBucket.Stalled, "stalled",
            "[red]Stalled[/] [dim]— live work whose stream has gone silent, or whose process is gone[/]", now);
        listed += Section(rows, AttentionBucket.Working, "attention-working",
            "[yellow]Working[/] [dim]— a run owns it and has not pushed yet[/]", now);
        // Delivered work is where "is it my turn?" gets answered, so the pane lists it rather
        // than counting it in the header: the phase line says whether a follow-up is driving the
        // pull request or the merge is the only thing left (origin incident, 2026-08-22, PR 24).
        listed += Section(rows, AttentionBucket.Delivered, "attention-delivered",
            "[magenta]Delivered[/] [dim]— pushed; the merge has not been observed[/]", now);
        // A posted review waiting on its author is listed rather than counted for the same reason
        // Delivered work is: it is where "is it my turn yet?" gets answered, and the origin
        // incident this feature exists for (2026-09-08, a teammate's project) was a review that
        // went Done and left nothing on the board watching the pull request at all. Each row's
        // phase line names the pull request and how many of the reviewer's threads are still open.
        listed += Section(rows, AttentionBucket.Waiting, "attention-waiting",
            "[cyan]Waiting[/] [dim]— your review is posted; its author has not answered yet[/]", now);
        // The queue is normally a count in the header — it needs nothing from anyone. It earns a
        // section when the node is at its concurrency ceiling (Decisions Log #64), when a project
        // is at its own cap or paused (#140), or when this node's spend budget for the period is
        // spent (backlog: spend-governor step three), because those are the cases where a board
        // with nothing dispatching is working exactly as designed, and a human who cannot see
        // that goes looking for the fault.
        bool atCeiling = rows.Any(row => row.Held?.Kind == QueueHoldKind.NodeCeiling);
        bool atProjectCap = rows.Any(row => row.Held is
            { Kind: QueueHoldKind.ProjectCap or QueueHoldKind.ProjectPaused });
        bool atSpendBudget = spend is { AtBudget: true };
        // A fourth cause with the same shape (idea 64c75e43): a project's claim gate is holding a
        // linked task because the tracker does not show its card assigned to this install. Its own
        // trigger rather than a fold into the counted limits', because the lever is per task and
        // lives on the row itself — assign yourself that card — not in one setting for the node or
        // the project, so the heading says only that the rows explain themselves.
        bool heldByTracker = rows.Any(row => row.WaitingForTracker);
        if (atCeiling || atProjectCap || atSpendBudget || heldByTracker)
        {
            int queuedProjects = rows
                .Where(row => row.Group == AttentionBucket.Queued)
                .Select(row => row.ProjectId)
                .Distinct()
                .Count();

            // How long each queued row has actually waited right now — TaskPassageQuery's own
            // current-segment fold (task: h9k status reports throughput beside spend), the same
            // reading h9k task show would give this task's own current queue stay. Read for every
            // row the section is holding, not only the ones it prints: PerSection's own "… and N
            // more" is a display cutoff, not a scope on what this figure counts.
            IReadOnlyList<TaskStatusRow> queuedRows = SectionRows(rows, AttentionBucket.Queued, inServiceOrder: true);
            Dictionary<Guid, PassagePhase> queuedWaits = [];
            foreach (TaskStatusRow queuedRow in queuedRows)
            {
                queuedWaits[queuedRow.TaskId] = await TaskPassageQuery.ReadQueuedAsync(
                    session, queuedRow.TaskId, now, cancellationToken);
            }

            // The heading's own total is a different figure from any one row's current wait: how
            // much of this spend period every task actually spent queued, including a task that
            // queued during the period and has since been claimed — QueuedPeriodTotal's own doc
            // explains why that is not simply the sum of the waits just read above. Zero when the
            // period itself could not be resolved (spend was unavailable this run): there is no
            // window to scope the total to, the same "skip rather than guess" call the throughput
            // block above already makes.
            TimeSpan totalQueueTime = period is { } queuedPeriod
                ? await QueuedPeriodTotal.ReadAsync(
                    session, [.. queuedRows.Select(row => row.TaskId)], queuedPeriod.StartOf(now), now, cancellationToken)
                : TimeSpan.Zero;

            IReadOnlyList<TaskStatusRow> rowsWithWait =
            [
                .. rows.Select(row => row.Group == AttentionBucket.Queued && queuedWaits.TryGetValue(row.TaskId, out PassagePhase wait)
                    ? row with { Facts = [.. row.Facts, WaitedForSlotFact(wait)] }
                    : row),
            ];

            listed += Section(
                rowsWithWait, AttentionBucket.Queued, "queued",
                QueuedHeading(atCeiling, atProjectCap, atSpendBudget, spend, totalQueueTime, queuedProjects, heldByTracker), now,
                inServiceOrder: true);
        }

        // Blocked work is neither running nor waiting on you, but the wait has a cause worth
        // seeing: each row names the dependencies it is still waiting to close out (log #34).
        listed += Section(rows, AttentionBucket.Blocked, "blocked",
            "[cyan]Blocked[/] [dim]— assigned, waiting on dependencies to close out[/]", now);

        if (listed == 0)
        {
            AnsiConsole.MarkupLine("\n[green]Nothing needs you and nothing is running.[/]");
            if (TaskRollup.From(rows) is { Draft: > 0 } or { Ready: > 0 })
            {
                AnsiConsole.MarkupLine(
                    "[dim]Drafts and published tasks are counted above; neither dispatches until you "
                    + "publish and queue:[/] h9k task list --state draft [dim]·[/] h9k task list --state ready");
            }
        }

        // Not counted in `listed`: another owner's work never makes this pane say something needs
        // the viewer, and it prints below the "nothing needs you" line above, never above it.
        Section(rows, AttentionBucket.Teammates, "teammates",
            "[grey]Teammates[/] [dim](other owners' work, shown because you asked; none of it is yours to act on)[/]",
            now, flags: " --everyone");

        AnsiConsole.MarkupLine(
            "\n[dim]Browse it all:[/] h9k task list --include-archived "
            + "[dim](--project <name>, --state <state>) · per project:[/] h9k project list");
        return ExitCodes.Ok;
    }

    /// <summary>
    /// A newer release this node's daemon has already noticed (idea 93c1d24d, card 2), read from the
    /// node's own record with no network call. Shown every time while this CLI is behind it, with no
    /// daily limit: the once-a-day cadence belongs to the pushed feed notice, not to this line.
    /// </summary>
    private static async Task WriteReleaseNoticeAsync(
        IQuerySession session, DaemonBootState daemonState, CancellationToken cancellationToken)
    {
        try
        {
            string? noticedTag = await ReleaseNoticeStatus.ReadNoticedTagAsync(session, cancellationToken);
            if (ReleaseNoticeStatus.Line(noticedTag, CliVersion.Current, daemonState) is { } line)
            {
                AnsiConsole.MarkupLine(line);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]release notice: unavailable ({exception.Message})[/]");
        }
    }

    /// <summary>
    /// This machine's own node identity (idea 202383dc, A2a): its key fingerprint, once
    /// h9k project join has generated one, and the owner root that fingerprint currently claims.
    /// Degraded rather than fatal on a database hiccup, exactly as the other panes below are.
    /// </summary>
    private static async Task WriteIdentityLineAsync(IQuerySession session, CancellationToken cancellationToken)
    {
        try
        {
            string machineName = Environment.MachineName;
            NodeDetails? node = (await session.Query<NodeDetails>()
                .Where(n => n.MachineName == machineName)
                .Take(1).ToListAsync(cancellationToken)).FirstOrDefault();
            if (node is null)
            {
                return;
            }

            OwnerDetails? owner = await session.LoadAsync<OwnerDetails>(node.OwnerId, cancellationToken);
            string key = node.KeyFingerprint ?? "not generated — h9k project join";
            string root = owner?.RootFingerprint is { } fingerprint
                ? fingerprint + (owner.RootFingerprintVerified ? string.Empty : " (unverified)")
                : "not claimed — h9k project join";
            string? successionState = owner?.RootFingerprint is not null
                ? await SuccessionStateAsync(session, node.Id, cancellationToken)
                : null;
            string suffix = successionState is null ? string.Empty : $" · {successionState}";
            if (node.PublicKey is { } publicKeyLine)
            {
                AnsiConsole.MarkupLineInterpolated(
                    $"[dim]node {DomainId.Short(node.Id)} · key {key} · public key {publicKeyLine} · owner root {root}{suffix}[/]");
            }
            else
            {
                AnsiConsole.MarkupLineInterpolated($"[dim]node {DomainId.Short(node.Id)} · key {key} · owner root {root}{suffix}[/]");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]identity: unavailable ({exception.Message})[/]");
        }
    }

    /// <summary>
    /// This node's own succession state (idea 6be68ee2): "root key", "successor", "no successor"
    /// for a one-node fleet, or null for an ordinary fleet node with neither and more than one node
    /// around it — read from the standing record the daemon's own message sweep persists
    /// (<c>Hall9k.Connectors.Trust.NodeSuccessionStateReconciler</c>, off the same trust chain that
    /// sweep already computes once per tick), never a live ledger chain walk from here: this pane
    /// reads only what this machine's own store already has, the same "no git or network work in
    /// h9k status itself" rule every other pane in this command follows (independent pre-PR review,
    /// cycle 1, conformance lens, medium — a live <c>ILedgerChainReader.ComputeAsync</c> call from
    /// here ran an unbounded git fetch and ledger replay on every status check, and could collide
    /// with the daemon's own concurrent ref writes against the identical repository).
    /// </summary>
    private static async Task<string?> SuccessionStateAsync(IQuerySession session, Guid nodeId, CancellationToken cancellationToken)
    {
        try
        {
            NodeSuccessionStateDetails? details = await session.LoadAsync<NodeSuccessionStateDetails>(nodeId, cancellationToken);
            return details?.State;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Names the distillation lever for each project whose active lessons have outgrown what a
    /// prompt carries (idea d805fd8b, piece 5; backlog 55). This is as far as the platform goes on
    /// its own: it says the inventory passed the cap and leaves the call to a person, because
    /// merging two claims into one is a judgment about meaning and nothing here is in a position
    /// to make it.
    /// <para>
    /// Compared against the count cap alone, never the character cap: the count is a property of
    /// the project's inventory and answers the same way whoever asks, while whether a particular
    /// lesson fitted inside the character budget depends on what else was live at the moment some
    /// prompt was composed. A line here about the second would be a claim about a past
    /// composition, and the section in that prompt already announced its own truncation.
    /// </para>
    /// <para>
    /// Counts every live project-scoped lesson whatever its provenance, including the ones held
    /// out of prompts: an inventory that has outgrown the cap has outgrown it for a reader of
    /// <c>lessons.md</c> too, and distillation is what shrinks it either way.
    /// </para>
    /// </summary>
    private static async Task WriteLessonsOverCapAsync(IQuerySession session, CancellationToken cancellationToken)
    {
        try
        {
            OperatingSettings configured =
                (await PlatformConfigFile.TryReadOperatingSettingsAsync(cancellationToken)).Settings;
            LessonInjectionCaps caps = LessonInjectionCaps.Resolve(
                configured.LessonPromptMaxLessons, configured.LessonPromptMaxCharacters);
            IReadOnlyList<ProjectDetails> projects = await session.Query<ProjectDetails>()
                .Where(project => !project.IsArchived)
                .ToListAsync(cancellationToken);
            foreach (ProjectDetails project in projects.OrderBy(project => project.Name, StringComparer.OrdinalIgnoreCase))
            {
                int active = await LessonPromptFeed.CountActiveProjectLessonsAsync(
                    session, project.Id, cancellationToken);
                if (LessonsOverCapLine(project.Name, active, caps.MaxLessons) is { } line)
                {
                    AnsiConsole.MarkupLine(line);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]lesson inventory: unavailable ({exception.Message})[/]");
        }
    }

    /// <summary>
    /// The one line, or null when this project's lessons still fit. Separated from the query above
    /// so the threshold and the wording are provable without a database, the same split
    /// <see cref="FleetReconcileLine"/> already uses.
    /// </summary>
    internal static string? LessonsOverCapLine(string projectName, int activeLessons, int maxLessons) =>
        activeLessons <= maxLessons
            ? null
            : $"[yellow]{projectName.EscapeMarkup()}[/] [dim]{activeLessons} active lessons, over the "
              + $"{maxLessons} a prompt carries, so {activeLessons - maxLessons} never reach one. "
              + $"h9k learn distill --project {projectName.EscapeMarkup()} (or retire what is done: "
              + "h9k learn list)[/]";

    /// <summary>
    /// One line per registered, non-archived project this install has no recognized membership on
    /// yet (task: "a newcomer who registers a project whose ledger already has an owner is told so
    /// and asked for their invite token") — the join deferred to an existing owner, never ran
    /// because the repository was not reachable yet, an explicit --owner claim is still unverified,
    /// or an --invite already pasted is still waiting on its own vouch. This local mirror cannot
    /// tell an invite is actually needed from "this install owns this project and simply has not
    /// joined it yet" (independent pre-PR review, cycle 1, conformance and adversarial lenses,
    /// ProjectJoinStatus's own doc), so this names the plain join command rather than presupposing
    /// --invite <token>. Silent when every project reads joined, the same "a quiet pane says
    /// nothing" posture the rest of this command holds.
    /// </summary>
    private static async Task WriteProjectsNeedingInviteAsync(IQuerySession session, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<ProjectDetails> projects = await session.Query<ProjectDetails>()
                .Where(project => !project.IsArchived)
                .ToListAsync(cancellationToken);
            foreach (ProjectDetails project in projects.OrderBy(project => project.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (!await ProjectJoinStatus.NotJoinedAsync(session, project, cancellationToken))
                {
                    continue;
                }

                AnsiConsole.MarkupLineInterpolated(
                    $"[yellow]{project.Name}[/] [dim]not joined yet — h9k project join {project.Name}[/]");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]join status: unavailable ({exception.Message})[/]");
        }
    }

    /// <summary>
    /// One line per project where this node's own owner is a bare fingerprint to everyone else: their
    /// own entry in the project's member labels has neither a display name nor a declared GitHub
    /// login, and the project has at least one other member to read it. A teammate's pane names this
    /// owner's tasks through the same labels (<see cref="MemberLabelResolver"/>), so without a name
    /// they read as a string of hex.
    /// Silent for a project the labels have not been swept for yet, for one this owner is the only
    /// member of, and for an owner with no root claimed.
    /// </summary>
    private static async Task WriteOwnerLabelNudgesAsync(IQuerySession session, CancellationToken cancellationToken)
    {
        try
        {
            string machineName = Environment.MachineName;
            NodeDetails? node = (await session.Query<NodeDetails>()
                .Where(n => n.MachineName == machineName)
                .Take(1).ToListAsync(cancellationToken)).FirstOrDefault();
            OwnerDetails? owner = node is null
                ? null
                : await session.LoadAsync<OwnerDetails>(node.OwnerId, cancellationToken);
            if (owner?.RootFingerprint is not { Length: > 0 } ownRoot)
            {
                return;
            }

            IReadOnlyList<ProjectDetails> projects = await session.Query<ProjectDetails>()
                .Where(project => !project.IsArchived)
                .ToListAsync(cancellationToken);
            List<(string ProjectName, ProjectMemberLabels? Labels)> labelled = [];
            foreach (ProjectDetails project in projects.OrderBy(project => project.Name, StringComparer.OrdinalIgnoreCase))
            {
                labelled.Add((project.Name, await session.LoadAsync<ProjectMemberLabels>(project.Id, cancellationToken)));
            }

            foreach (string line in OwnerLabelNudgeLines(labelled, ownRoot))
            {
                AnsiConsole.MarkupLine(line);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]member labels: unavailable ({exception.Message})[/]");
        }
    }

    /// <summary>
    /// The nudge lines themselves, apart from the database so the condition and the wording are
    /// provable without one: a project earns a line only when the owner's own entry exists and names
    /// nobody, and another member's entry sits beside it.
    /// </summary>
    internal static IReadOnlyList<string> OwnerLabelNudgeLines(
        IEnumerable<(string ProjectName, ProjectMemberLabels? Labels)> projects, string ownRootFingerprint)
    {
        List<string> lines = [];
        foreach ((string projectName, ProjectMemberLabels? labels) in projects)
        {
            ProjectMemberLabel? own = labels?.Labels.FirstOrDefault(label => label.RootFingerprint == ownRootFingerprint);
            if (labels is null
                || own is null
                || own.DisplayName.HasValue
                || own.DeclaredLogin.IsNotBlank()
                || !labels.Labels.Any(label => label.RootFingerprint != ownRootFingerprint))
            {
                continue;
            }

            string seenAs = ExternalText.OneLine(MemberLabelResolver.LabelForFingerprint(labels, ownRootFingerprint));
            lines.Add(
                $"[yellow]{projectName.EscapeMarkup()}[/] [dim]teammates see this owner as a fingerprint "
                + $"({seenAs.EscapeMarkup()}): no display name or GitHub login is declared here. Name yourself "
                + $"with:[/] h9k owner set --display-name \"<name>\" --project {projectName.EscapeMarkup()}");
        }

        return lines;
    }

    /// <summary>
    /// Which orchestrator window, if any, is live on this machine (idea 89471598, piece 1) — one
    /// line per project that has ever had one registered here, in the same words
    /// <c>h9k orchestrator status</c> prints, because both read
    /// <see cref="OrchestratorPresenceLine.Describe"/>.
    /// <para>
    /// Silent for a project nothing has ever registered against on this machine, the same "a quiet
    /// pane says nothing" posture the rest of this command holds: an install where no window has
    /// ever registered would otherwise gain a permanent line about a feature it does not use. A
    /// project that HAS had one still prints its "none live" line, because there the absence is
    /// the news.
    /// </para>
    /// </summary>
    private static async Task WriteOrchestratorLineAsync(IQuerySession session, CancellationToken cancellationToken)
    {
        try
        {
            if (await OrchestratorStatusCommand.ThisNodeIdAsync(session, cancellationToken) is not { } nodeId)
            {
                return;
            }

            IReadOnlyList<OrchestratorPresenceDetails> presences = await session.Query<OrchestratorPresenceDetails>()
                .Where(presence => presence.NodeId == nodeId)
                .ToListAsync(cancellationToken);
            if (presences.Count == 0)
            {
                return;
            }

            OrchestratorProcessTableProbe probe = new();
            IProcessElevationReader elevationReader = ProcessElevationReader.ForCurrentPlatform();
            ProcessElevation? daemonElevation = CourierElevationCheck.DaemonElevation(elevationReader, DaemonProcess.Probe());
            Lazy<bool> autostartRegistered = new(() => DaemonAutostart.ForCurrentPlatform().IsEnabled);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            foreach (OrchestratorPresenceDetails presence in presences.OrderBy(presence => presence.ProjectId))
            {
                ProjectDetails? project = await session.LoadAsync<ProjectDetails>(presence.ProjectId, cancellationToken);
                string presenceLine = OrchestratorPresenceLine.Describe(presence, probe, now);
                bool windowLive = presence.Registered
                    && OrchestratorLiveness.IsStillRunning(presence.ProcessId, presence.ProcessStartedAt, probe);
                bool elevationBlocked = CourierElevationCheck.Blocks(
                    daemonElevation, windowLive, presence.ProcessId, elevationReader);

                CourierRunDetails? inFlight = await session.Query<CourierRunDetails>()
                    .Where(run => run.ProjectId == presence.ProjectId && run.CompletedAt == null)
                    .OrderByDescending(run => run.DispatchedAt)
                    .FirstOrDefaultAsync(cancellationToken);
                CourierRunDetails? lastDelivered = await session.Query<CourierRunDetails>()
                    .Where(run => run.ProjectId == presence.ProjectId && run.Delivered)
                    .OrderByDescending(run => run.CompletedAt)
                    .FirstOrDefaultAsync(cancellationToken);
                DateTimeOffset? lastDeliveredAt = lastDelivered?.CompletedAt;
                CourierStatusFacts courierFacts = new(
                    inFlight,
                    lastDeliveredAt,
                    await session.LoadAsync<CourierFailureStreak>(presence.ProjectId, cancellationToken),
                    await session.LoadAsync<CourierDaySpawnCounter>(presence.ProjectId, cancellationToken),
                    presence.Registered,
                    presence.LaunchedAt,
                    elevationBlocked);
                foreach (string line in OrchestratorLines(
                    project?.Name ?? "unknown project",
                    presenceLine,
                    CourierStatusLine.Describe(courierFacts, now),
                    elevationBlocked ? CourierElevationFix.For(autostartRegistered.Value) : null))
                {
                    AnsiConsole.MarkupLineInterpolated($"[dim]{line}[/]");
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]orchestrator: unavailable ({exception.Message})[/]");
        }
    }

    /// <summary>
    /// One project's orchestrator lines, in print order: the presence sentence, the courier line,
    /// and the elevation fix under a blocked courier line. The blocked state is the courier line's
    /// alone; the presence sentence <c>h9k orchestrator status</c> shares never carries it, so it
    /// prints once here.
    /// </summary>
    internal static IReadOnlyList<string> OrchestratorLines(
        string projectName, string presenceLine, string? courierLine, string? elevationFix)
    {
        List<string> lines = [$"{projectName} {presenceLine}"];
        if (courierLine is not null)
        {
            lines.Add($"{projectName} {courierLine}");
        }

        if (elevationFix is not null)
        {
            lines.Add($"{projectName} courier {elevationFix}");
        }

        return lines;
    }

    /// <summary>
    /// The message transport's own state (idea 202383dc, M1b): how many received messages are
    /// still unhandled, and any sender this node's inbox has had to ignore because that sender's
    /// node file does not vouch for their outbox (idea 202383dc's sender-verification rule).
    /// Silent when there is nothing to say — no unread messages and no ignored sender — the same
    /// "a quiet pane says nothing" posture the rest of this command already follows.
    /// </summary>
    private static async Task WriteMessagesLineAsync(IQuerySession session, CancellationToken cancellationToken)
    {
        try
        {
            // MessageKind.MechanicalKindValues' own three kinds (idea 202383dc, item 5) are a
            // daemon reactor's own payload, never something a human is meant to read or handle —
            // ClaimRequestWatchLoop marks them handled itself the moment it acts, but excluding
            // them here too keeps this count honest even in the brief window before it does.
            IReadOnlyList<string> mechanicalKinds = MessageKind.MechanicalKindValues;
            int unread = await session.Query<MessageDetails>()
                .Where(message => message.ReceivedAt != null && message.HandledAt == null
                    && !mechanicalKinds.Contains(message.Kind))
                .CountAsync(cancellationToken);
            // ProjectId == Guid.Empty excludes a mark left on the pre-M2, unscoped inbox stream: M2's
            // per-project stream ids mean nothing ever writes to that old stream again, so a mark
            // there can never clear the way every other one does once the sender is vouched again —
            // showing it forever, unlabeled as to which project it even belongs to, would be actively
            // misleading rather than merely stale (independent pre-PR review, cycle 1, conformance
            // lens, low).
            IReadOnlyList<MessageInboxDetails> ignored = await session.Query<MessageInboxDetails>()
                .Where(inbox => inbox.SenderIgnored && inbox.ProjectId != Guid.Empty)
                .ToListAsync(cancellationToken);

            if (unread > 0)
            {
                AnsiConsole.MarkupLineInterpolated(
                    $"[dim]{unread} unread message{(unread == 1 ? string.Empty : "s")} — see them:[/] h9k messages");
            }

            foreach (MessageInboxDetails sender in ignored)
            {
                AnsiConsole.MarkupLineInterpolated(
                    $"[yellow]sender {DomainId.Short(sender.SenderNodeId)} ignored[/] — {sender.IgnoredReason}");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]messages: unavailable ({exception.Message})[/]");
        }
    }

    /// <summary>
    /// Every sender this node's own event-replication inbox has had to ignore because that
    /// sender's node file does not vouch for their outbox (idea 202383dc, M2a: "an events envelope
    /// from an unverified sender is ignored and named in status") — read from
    /// <see cref="EventReplicationInboxCursor"/>, the events-replication analogue of
    /// <see cref="MessageInboxDetails"/> above. A sender already named by the notes-inbox pane can
    /// be named again here too: the two are independent reads of the same outbox ref and either one
    /// failing to vouch is worth its own line, since a sender fixed for one need not yet be fixed
    /// for the other.
    /// </summary>
    private static async Task WriteReplicatedEventsIgnoredSendersAsync(IQuerySession session, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<EventReplicationInboxCursor> ignored = await session.Query<EventReplicationInboxCursor>()
                .Where(cursor => cursor.SenderIgnored)
                .ToListAsync(cancellationToken);

            foreach (EventReplicationInboxCursor sender in ignored)
            {
                AnsiConsole.MarkupLineInterpolated(
                    $"[yellow]sender {DomainId.Short(sender.SenderNodeId)}'s replicated events ignored[/] — {sender.IgnoredReason}");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]replicated events: unavailable ({exception.Message})[/]");
        }
    }

    /// <summary>
    /// Every outstanding catch-up request this node currently has open (idea 202383dc, M2b, task
    /// 9408d525: "h9k status shows outstanding gaps and requests") — a gap-fill for one origin
    /// node's own missing history, a brand-new node's own "everything" bootstrap, a broadcast for
    /// one specific stream (a ledger-record adoption, or <c>h9k task pull</c>), a whole-project
    /// history pull (<c>h9k project pull --since</c>, task a56cf16e), or a fleet reconcile addressed
    /// to one sibling by node id (task 252bc5cf). Silent when there is nothing outstanding, the same
    /// "a quiet pane says nothing" posture the rest of this command follows.
    /// </summary>
    private static async Task WriteEventCatchUpRequestsAsync(IQuerySession session, CancellationToken cancellationToken)
    {
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            IReadOnlyList<EventCatchUpRequest> outstanding = await session.Query<EventCatchUpRequest>()
                .Where(request => request.AnsweredAt == null && request.SupersededAt == null && !request.Exhausted)
                .ToListAsync(cancellationToken);

            // Coarsely narrowed here and finely judged in the pane: this query asks only for
            // requests that ended recently enough to be worth a line, and EventCatchUpPane decides
            // which of those a DECLINE ended. A pre-v0.10.5 request that closed some other way
            // comes back here and prints nothing, which is the honest outcome — its own document
            // records no declining node, and this pane never fills one in.
            //
            // Both ways a request can END, not just the one: a broadcast closed by a decline
            // carries AnsweredAt, and a candidate cascade whose LAST candidate declined carries
            // Exhausted with AnsweredAt still null. Querying only the first left the cascade's own
            // decline recorded on the document and never printed anywhere (self-review, round one).
            // Exhausted is bounded by SentAt rather than left open because AdvanceToNextCandidateAsync
            // moves SentAt on every advance, so for an exhausted request it IS the time of the
            // decline that exhausted it.
            DateTimeOffset closedSince = now - EventCatchUpPane.DeclineWindow;
            IReadOnlyList<EventCatchUpRequest> closed = await session.Query<EventCatchUpRequest>()
                .Where(request => (request.AnsweredAt != null && request.AnsweredAt >= closedSince)
                    || (request.Exhausted && request.SentAt >= closedSince))
                .ToListAsync(cancellationToken);

            HeldTailSummary heldTail = await HeldTailStreams.SummarizeAsync(session, cancellationToken);

            Guid[] projectIds = [.. outstanding.Concat(closed).Select(request => request.ProjectId).Distinct()];
            Dictionary<Guid, MemberLabelLookup> labelsByProject = [];
            foreach (Guid projectId in projectIds)
            {
                labelsByProject[projectId] = await MemberLabelling.LoadAsync(session, projectId, cancellationToken);
            }

            foreach (string line in EventCatchUpPane.ComposeLines(outstanding, closed, heldTail, now, labelsByProject))
            {
                AnsiConsole.MarkupLineInterpolated($"[yellow]{line}[/]");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]catch-up requests: unavailable ({exception.Message})[/]");
        }
    }

    /// <summary>
    /// Every fleet reconcile this node has a record for, in progress or complete (task 252bc5cf) —
    /// one line per (peer, project), read from the standing record the sweep and the two inboxes
    /// maintain, never from a live ledger walk, the same "no git or network work in h9k status
    /// itself" rule every other pane here follows. Unlike the outstanding-requests pane above this
    /// one also shows a COMPLETED reconcile: "this node and that sibling hold the same history for
    /// this project" is the fact a human actually wants before inviting a teammate off either node,
    /// and a pane that only ever spoke up about trouble could never say it.
    /// </summary>
    private static async Task WriteFleetReconcilesAsync(
        IQuerySession session, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<FleetProjectReconcile> reconciles = await session.Query<FleetProjectReconcile>()
                .ToListAsync(cancellationToken);
            if (reconciles.Count == 0)
            {
                return;
            }

            foreach (FleetProjectReconcile reconcile in reconciles
                .OrderBy(record => record.ProjectId)
                .ThenBy(record => record.AskedAt))
            {
                ProjectDetails? project = await session.LoadAsync<ProjectDetails>(reconcile.ProjectId, cancellationToken);
                string projectName = project?.Name ?? reconcile.ProjectId.ToString();
                string colour = reconcile switch
                {
                    { StalledAt: not null } => "yellow",
                    { CompletedAt: not null } => "green",
                    { PeerLeftFleetAt: not null } => "dim",
                    _ => "blue",
                };
                AnsiConsole.MarkupLineInterpolated(
                    $"[{colour}]fleet reconcile[/] {FleetReconcileLine(reconcile, projectName).EscapeMarkup()}");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]fleet reconciles: unavailable ({exception.Message})[/]");
        }
    }

    /// <summary>
    /// One reconcile's whole line, pure so its wording is checkable without a store. Five states,
    /// and each one says something different: a peer that holds nothing for the project answered so
    /// in its own words; a peer that is no longer part of this owner's fleet ended its exchange
    /// unanswered and there is nothing for a human to run, which is exactly why that line must not
    /// read as stalled; a stalled reconcile is one whose single automatic re-ask also went
    /// unanswered past the outbox squash window, which is the point a human has to act; a complete
    /// one carries the peer's own envelope count beside the number this node actually read, because
    /// the two disagreeing is what an answer partly lost to a squash looks like; and one in progress
    /// says whether anything has arrived yet at all.
    /// <para>
    /// The held-tail-only count is appended to whichever of those applies: those streams are a tail
    /// whose genesis no answer carried, and no reconcile can fix them, since a replicated event is
    /// appended and history older than what is already here cannot be put in front of it. Naming
    /// them is the point — they are the one thing a completed reconcile has NOT settled.
    /// </para>
    /// </summary>
    internal static string FleetReconcileLine(FleetProjectReconcile record, string projectName)
    {
        string peer = DomainId.Short(record.PeerNodeId);
        string state = record switch
        {
            { UnavailableReason: { } reason } =>
                $"with {peer} for {projectName}: that peer holds nothing for this project ({reason})",
            // Before the stall arm, and reported as an ending rather than as trouble: a node that
            // left this owner's fleet mid-exchange will never answer, and h9k project reconcile
            // walks the CURRENT fleet, so naming that command here would send a human at something
            // that cannot touch this record (independent pre-PR review, cycle 1, adversarial lens,
            // medium). h9k node vouch is the one thing that revives it, and it does so by itself.
            { PeerLeftFleetAt: { } leftAt, CompletedAt: null } =>
                $"with {peer} for {projectName} closed unanswered — that node is no longer part of this owner's "
                + $"fleet (observed {leftAt:u}), so nothing further was asked of it; vouching it back in starts "
                + "the exchange over",
            { StalledAt: { } stalledAt } =>
                $"with {peer} for {projectName} STALLED — asked {record.AskedAt:u}, re-asked once, and no answer "
                + $"has completed since (observed {stalledAt:u}); run h9k project reconcile {projectName}",
            // Matched on CompletedAt alone, never on CompletedAt AND a claimed count: today only
            // the terminal envelope sets one and it always carries the other, but a record that
            // somehow held a completion with no count would otherwise fall through to the in-progress
            // arm below and report a finished reconcile as still running. An unobserved count reads
            // as unstated rather than as a number nobody sent.
            { CompletedAt: { } completedAt } =>
                $"with {peer} for {projectName} complete — {record.EnvelopesRead} of "
                + $"{record.AnswerEnvelopeCount?.ToString(CultureInfo.InvariantCulture) ?? "an unstated number of"} "
                + $"answering envelope(s) read, {record.RecordsApplied} record(s) applied, finished {completedAt:u}",
            { FirstAnswerAt: { } firstAnswerAt } =>
                $"with {peer} for {projectName} in progress — {record.EnvelopesRead} answering envelope(s) read, "
                + $"{record.RecordsApplied} record(s) applied since {firstAnswerAt:u}, still waiting on that "
                + "peer's own answer-complete",
            _ => $"with {peer} for {projectName} in progress — asked {record.AskedAt:u}, nothing has arrived yet",
        };

        return record.HeldTailOnlyStreams == 0
            ? state
            : $"{state}; {record.HeldTailOnlyStreams} stream(s) held tail-only (a tail whose genesis no answer "
                + "carried, which needs the held-tail ask rather than another reconcile)";
    }

    /// <summary>
    /// Every writer this node's own message sweep has seen but could not verify against a
    /// project's ledger chain (idea 202383dc, T1 criterion 3: "an unverifiable writer's files and
    /// envelopes are ignored and the writer is named"), read from the standing record the sweep
    /// itself persists (<c>Hall9k.Daemon.Messaging.MessageSweepEngine.PersistUnverifiedWritesAsync</c>,
    /// off the same <c>TrustChain.UnverifiedWrites</c> that sweep already computes once per tick)
    /// — never a live ledger chain walk from here: this pane reads only what this machine's own
    /// store already has, the same "no git or network work in h9k status itself" rule every other
    /// pane in this command follows (independent pre-PR review, cycle 1, human resolution
    /// 2026-09-15). Silent when there is nothing to say, the same "a quiet pane says nothing"
    /// posture the rest of this command already follows. Resolved records — a writer this project
    /// once had a standing record for but whose write became verifiable again — are never queried
    /// here at all, the same "the sweep clears it, this pane just reads current state" reasoning
    /// <c>MessageSweepEngine.PersistUnverifiedWritesAsync</c>'s own doc describes.
    /// <para>
    /// Bounded per project the same way <see cref="Section"/> bounds a task section: a hostile
    /// pusher who floods a members or owner ref with many distinctly-identified forged writes opens
    /// one standing record per identifier (each keyed by its own stream id), so nothing above this
    /// caps how many of them exist — capping how many print here is what keeps this pane glanceable
    /// regardless (independent pre-PR review, cycle 3, adversarial lens, medium). The full,
    /// live-read list — including whatever this cap holds back — is always available via
    /// <c>h9k project members</c>.
    /// </para>
    /// </summary>
    private const int MaxUnverifiedWritesPerProject = 10;

    internal static async Task WriteUnverifiedLedgerWritesAsync(IQuerySession session, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<UnverifiedLedgerWriteDetails> writes = await session.Query<UnverifiedLedgerWriteDetails>()
                .Where(write => !write.Resolved)
                .ToListAsync(cancellationToken);
            if (writes.Count == 0)
            {
                return;
            }

            foreach (IGrouping<Guid, UnverifiedLedgerWriteDetails> byProject in writes
                .GroupBy(write => write.ProjectId)
                .OrderBy(group => group.Key))
            {
                ProjectDetails? project = await session.LoadAsync<ProjectDetails>(byProject.Key, cancellationToken);
                string projectName = project?.Name ?? byProject.Key.ToString();

                IReadOnlyList<UnverifiedLedgerWriteDetails> ordered =
                    [.. byProject.OrderByDescending(write => write.LastSeenAt)];
                foreach (UnverifiedLedgerWriteDetails write in ordered.Take(MaxUnverifiedWritesPerProject))
                {
                    AnsiConsole.MarkupLineInterpolated(
                        $"[yellow]unverifiable {write.Kind} by {write.Identifier.EscapeMarkup()}[/] in project '{projectName.EscapeMarkup()}' (under {write.RootFingerprint.EscapeMarkup()}) — {write.Reason.EscapeMarkup()} [dim](last seen {write.LastSeenAt:u})[/]");
                }

                int held = ordered.Count - Math.Min(ordered.Count, MaxUnverifiedWritesPerProject);
                if (held > 0)
                {
                    AnsiConsole.MarkupLineInterpolated(
                        $"[dim]  … and {held} more for '{projectName.EscapeMarkup()}' — see them all with:[/] h9k project members {projectName.EscapeMarkup()}");
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]unverifiable ledger writes: unavailable ({exception.Message})[/]");
        }
    }

    /// <summary>
    /// Renders every project's own standing root-key rotations (idea 6be68ee2, PR B of the
    /// succession chain), off the daemon's own message sweep record (<c>RootRotationDetails</c>),
    /// never a live ledger walk — the same "no git or network work in h9k status itself" rule
    /// <see cref="WriteUnverifiedLedgerWritesAsync"/> already follows. A live rotation reads "root
    /// key rotated by node &lt;id&gt;"; one an earlier key has since voided reads "rotation by node
    /// &lt;id&gt; revoked by an earlier root key (node &lt;id&gt;)". Then, on this machine's own
    /// node alone, "rotation missing in &lt;project&gt;" for every project whose own copy has not
    /// yet caught up with a rotation this node's key already holds somewhere else — the visible,
    /// safe half of a partial <c>h9k owner promote</c> fan-out, with the exact re-run command.
    /// </summary>
    internal static async Task WriteRootRotationsAsync(IQuerySession session, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<RootRotationDetails> rotations = await session.Query<RootRotationDetails>()
                .ToListAsync(cancellationToken);
            foreach (RootRotationDetails rotation in rotations.OrderBy(rotation => rotation.FirstObservedAt))
            {
                ProjectDetails? project = await session.LoadAsync<ProjectDetails>(rotation.ProjectId, cancellationToken);
                if (project is null || project.IsArchived)
                {
                    // An archived project's sweep stops refreshing this record the moment it is
                    // archived, so its own last-known state has no further news to report — the
                    // same reason h9k owner promote itself skips an archived project outright
                    // (independent pre-PR review, cycle 1, adversarial lens, medium).
                    continue;
                }

                string projectName = project.Name.EscapeMarkup();
                if (rotation.Revoked)
                {
                    string revokedBy = rotation.RevokedByNodeId is { } revokedByNodeId
                        ? $"node {DomainId.Short(revokedByNodeId)}"
                        : "the root's own key";
                    AnsiConsole.MarkupLineInterpolated(
                        $"[yellow]rotation by node {DomainId.Short(rotation.PromotedNodeId)} revoked by an earlier root key ({revokedBy})[/] in project '{projectName}'");
                }
                else
                {
                    AnsiConsole.MarkupLineInterpolated(
                        $"[green]root key rotated by node {DomainId.Short(rotation.PromotedNodeId)}[/] in project '{projectName}'");
                }
            }

            string machineName = Environment.MachineName;
            NodeDetails? myNode = (await session.Query<NodeDetails>()
                .Where(node => node.MachineName == machineName)
                .Take(1).ToListAsync(cancellationToken)).FirstOrDefault();
            if (myNode is null)
            {
                return;
            }

            IReadOnlyList<NodeRootKeyProjectDetails> gaps = await session.Query<NodeRootKeyProjectDetails>()
                .Where(gap => gap.NodeId == myNode.Id)
                .ToListAsync(cancellationToken);
            if (!gaps.Any(gap => gap.IsLiveRootKey))
            {
                // Never promoted anywhere at all — an ordinary node, not a partial fan-out to name.
                return;
            }

            foreach (NodeRootKeyProjectDetails gap in gaps.Where(gap => !gap.IsLiveRootKey))
            {
                ProjectDetails? project = await session.LoadAsync<ProjectDetails>(gap.Id, cancellationToken);
                if (project is null || project.IsArchived)
                {
                    // The sweep stops refreshing this document once the project is archived, and
                    // h9k owner promote itself skips an archived project outright — the re-run this
                    // line would otherwise recommend can never actually clear it (independent pre-PR
                    // review, cycle 1, both lenses, medium).
                    continue;
                }

                string projectName = project.Name.EscapeMarkup();
                AnsiConsole.MarkupLineInterpolated(
                    $"[yellow]rotation missing in '{projectName}'[/] — [dim]re-run:[/] h9k owner promote");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]root rotations: unavailable ({exception.Message})[/]");
        }
    }

    /// <summary>Rows this pane shows before it points at the run that merged more of them.</summary>
    private const int MaxMergedWithoutCopilotReviewShown = 10;

    /// <summary>
    /// A pull request that merged while Copilot's review sat unavailable (task: a Copilot review
    /// refused for quota is treated as review unavailable) — printed here because a task that
    /// merged this way is Done, and a Done task earns no row of its own in the sections below by
    /// this pane's own design (Decisions Log #66: the pane is what needs you, not a browse
    /// surface). <see cref="RunDetails.CopilotReviewUnavailableAt"/> is the durable, never-cleared
    /// record that makes this readable after the row that carried it is gone.
    /// <para>
    /// Read across every run of a task, not one row: the run that observed the refusal need not
    /// be the run whose own <c>PullRequestMerged</c> event landed (the same reason
    /// <c>h9k task show</c>'s own <c>WriteCopilotReviewUnavailableOutcome</c> selection reads
    /// across every run instead of one), and <see cref="RunDetails.PullRequestMergeObservedAt"/>
    /// rather than <see cref="RunDetails.PullRequestMergedAt"/> is what answers "did this task's
    /// pull request actually merge" — the daemon's own pre-approved auto-merge always appends
    /// that event with a null GitHub timestamp, and
    /// <see cref="RunDetails.PullRequestMergedAt"/> alone would silently drop the exact case this
    /// pane exists for (independent pre-PR review, cycle 3, both lenses, high). A task where any
    /// run's <see cref="RunDetails.ExternalReviewState"/> ever read
    /// <see cref="ExternalReviewState.Landed"/> is excluded even when a refusal and a merge both
    /// happened, because a landed review means Copilot did in fact review it before it merged
    /// (independent pre-PR review, cycle 3, adversarial lens, medium). That exclusion is read
    /// from a second query over every run of the candidate tasks, not from the first, refusal-or-
    /// merge-filtered query alone: a run that observed <see cref="ExternalReviewState.Landed"/>
    /// on an ordinary pass, with neither a refusal nor a merge of its own, never matches the first
    /// query's filter, and the daemon's closeout engine returns from its merged-run branch before
    /// ever recording a landed observation on the run that does the merging — so reading the
    /// exclusion off the first query's own rows would miss exactly the run this pane most needs to
    /// see (independent pre-PR review, cycle 4, adversarial lens, medium). Degraded rather than
    /// fatal on a database hiccup, the same as the panes above.
    /// </para>
    /// </summary>
    internal static async Task WriteMergedWithoutCopilotReviewAsync(
        IQuerySession session, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<RunDetails> candidates = await session.Query<RunDetails>()
                .Where(run => run.CopilotReviewUnavailableAt != null || run.PullRequestMergeObservedAt != null)
                .ToListAsync(cancellationToken);
            if (candidates.Count == 0)
            {
                return;
            }

            Guid[] candidateTaskIds = [.. candidates.Select(run => run.TaskId).Distinct()];
            IReadOnlyList<RunDetails> everyRunOfCandidateTasks = await session.Query<RunDetails>()
                .Where(run => candidateTaskIds.Contains(run.TaskId))
                .ToListAsync(cancellationToken);

            List<(Guid TaskId, DateTimeOffset MergedAt, int? PullRequestNumber)> merged = [];
            foreach (IGrouping<Guid, RunDetails> byTask in everyRunOfCandidateTasks.GroupBy(run => run.TaskId))
            {
                bool everRefused = byTask.Any(run => run.CopilotReviewUnavailableAt != null);
                bool everLanded = byTask.Any(run => run.ExternalReviewState == ExternalReviewState.Landed);
                DateTimeOffset? mergedAt = byTask.Max(run => run.PullRequestMergeObservedAt);
                if (!everRefused || everLanded || mergedAt is not { } resolvedMergedAt)
                {
                    continue;
                }

                int? pullRequestNumber = byTask
                    .Where(run => run.PullRequestNumber is not null)
                    .OrderByDescending(run => run.PullRequestMergeObservedAt ?? DateTimeOffset.MinValue)
                    .Select(run => run.PullRequestNumber)
                    .FirstOrDefault();
                merged.Add((byTask.Key, resolvedMergedAt, pullRequestNumber));
            }

            if (merged.Count == 0)
            {
                return;
            }

            List<(Guid TaskId, DateTimeOffset MergedAt, int? PullRequestNumber)> ordered =
                [.. merged.OrderByDescending(entry => entry.MergedAt)];
            foreach ((Guid taskId, DateTimeOffset mergedAt, int? pullRequestNumber) in ordered.Take(MaxMergedWithoutCopilotReviewShown))
            {
                TaskListItem? task = await session.LoadAsync<TaskListItem>(taskId, cancellationToken);
                string label = task is null
                    ? TaskListCommand.ShortId(taskId)
                    : $"{TaskListCommand.ShortId(task.Id)} {ExternalText.OneLineMarkup(task.Objective)}";
                string pullRequest = pullRequestNumber is { } number ? $"PR #{number}" : "its pull request";
                AnsiConsole.MarkupLine(
                    $"[yellow]merged without Copilot review[/] — {label} [dim]({pullRequest}, "
                    + $"{mergedAt.ToLocalTime().ToString("g").EscapeMarkup()})[/]");
            }

            int held = ordered.Count - Math.Min(ordered.Count, MaxMergedWithoutCopilotReviewShown);
            if (held > 0)
            {
                AnsiConsole.MarkupLine(
                    $"[dim]  … and {held} more; browse every done task, these included, with:[/] h9k task list --state done");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]merged without Copilot review: unavailable ({exception.Message})[/]");
        }
    }

    /// <summary>
    /// Auto pr-review's own state, printed on every run of this pane (Decisions Log #161): one
    /// line per project saying whether a review GitHub requests of this install's own login there
    /// mints a task, and one row per request GitHub is currently making — needs-you where nothing
    /// started and the operator has to act, informational where the daemon is already on it.
    /// <para>
    /// Always printed, at the default as much as at an explicit setting, because the origin
    /// incident was an invisible state rather than a wrong one. Degraded rather than fatal on a
    /// database hiccup, exactly as the spend and capacity lines above are: this pane's job is to
    /// still say something useful when part of the picture is missing.
    /// </para>
    /// </summary>
    private static async Task WriteAutoPrReviewAsync(
        IQuerySession session, IReadOnlyList<TaskStatusRow> rows, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ReviewRequestPaneContents pane;
        try
        {
            pane = await ReviewRequestPane.ComposeAllAsync(session, rows, now, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]auto pr-review: unavailable ({exception.Message})[/]");
            return;
        }

        foreach (string line in pane.SettingLines)
        {
            AnsiConsole.MarkupLine(line);
        }

        foreach (ReviewRequestRow request in pane.InReadingOrder)
        {
            AnsiConsole.MarkupLine(request.Markup);
        }
    }

    /// <summary>
    /// Feedback from someone outside the project's roster, held for the owner's go
    /// (<see cref="NonMemberFeedbackPane"/>): one line per review or thread, in a list of its own
    /// because a task row carries one attention cause and a running lap's state replaces it.
    /// Degraded to a dim line on a failure, like every other section here.
    /// </summary>
    private static async Task WriteNonMemberFeedbackAsync(
        IQuerySession session, IReadOnlyList<TaskStatusRow> rows, CancellationToken cancellationToken)
    {
        try
        {
            foreach (string line in await NonMemberFeedbackPane.ComposeAllAsync(session, rows, cancellationToken))
            {
                AnsiConsole.MarkupLine(line);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]non-member feedback: unavailable ({exception.Message})[/]");
        }
    }

    /// <summary>
    /// Every outstanding cooperative take request THIS node can actually act on (idea 202383dc,
    /// item 5, "a member can ask a holder for a task") — a task parked for this node's own human
    /// to grant/refuse (<c>take-policy ask</c>), and a task this node itself asked for that has
    /// not been answered. Scoped to the node the request is addressed to (the holder, or the node a
    /// now-speed review's run is on, as <c>h9k task grant</c> reads it) and the requester alone,
    /// never a third node that merely replicated the identical <c>TaskTakeRequested</c> (independent
    /// pre-PR review, cycle 1, adversarial lens): an uninvolved node has neither the grant/refuse lever nor the
    /// <c>--force</c> one, and printing either would tell it to run a command
    /// <c>ClaimRequestEngine</c> will refuse. A standalone section rather than a fold into
    /// <c>AttentionComposer</c>'s own six-armed NeedsYou classification (that composer's own doc:
    /// every arm is read off a carefully ordered precedence a new arm risks disturbing) — a task
    /// carrying a pending request otherwise appears in whichever bucket its own lifecycle state
    /// already puts it in.
    /// </summary>
    internal static async Task WriteCooperativeTakeAsync(
        IQuerySession session, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            await WriteCooperativeTakeUnguardedAsync(session, now, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Every other section writer in this pane degrades to a dim line instead of aborting
            // the whole command (WriteMessagesLineAsync, WriteEventCatchUpRequestsAsync, and the
            // rest) — this one carried no such guard, so a stale projection or a transient database
            // hiccup mid-query took down every attention bucket printed after it, not just this one
            // (independent pre-PR review, cycle 5, adversarial lens, low).
            AnsiConsole.MarkupLineInterpolated($"[dim]cooperative take requests: unavailable ({exception.Message})[/]");
        }
    }

    private static async Task WriteCooperativeTakeUnguardedAsync(
        IQuerySession session, DateTimeOffset now, CancellationToken cancellationToken)
    {
        IReadOnlyList<TaskListItem> pending = await session.Query<TaskListItem>()
            .Where(task => task.PendingTakeRequestedByNodeId != null)
            .ToListAsync(cancellationToken);

        string machineName = Environment.MachineName;
        NodeDetails? myNode = (await session.Query<NodeDetails>()
            .Where(n => n.MachineName == machineName)
            .Take(1).ToListAsync(cancellationToken)).FirstOrDefault();
        if (myNode is null)
        {
            return;
        }

        await WriteOffersToThisOwnerAsync(session, myNode.OwnerId, cancellationToken);

        string? myRoot = await OwnerRootFingerprintResolver.ResolveAsync(session, myNode.OwnerId, cancellationToken);
        HashSet<Guid> shown = [];
        foreach (TaskListItem task in pending)
        {
            TaskAggregate? aggregate = await session.Events.AggregateStreamAsync<TaskAggregate>(
                task.Id, token: cancellationToken);
            // A teammate's request for a queued review is answered by the node it is placed on.
            Guid? addressee = aggregate is null
                ? null
                : await ClaimRequestEngine.FindTakeAddresseeAsync(session, aggregate, myRoot, cancellationToken);
            bool isHolder = addressee == myNode.Id;
            bool isRequester = task.PendingTakeRequestedByNodeId == myNode.Id;
            if (!isHolder && !isRequester)
            {
                continue;
            }

            shown.Add(task.Id);
            ProjectDetails? project = await session.LoadAsync<ProjectDetails>(task.ProjectId, cancellationToken);
            int timeoutMinutes = project?.TakeTimeoutMinutes ?? TaskTakeCommand.DefaultTakeTimeoutMinutes;
            bool overdue = task.PendingTakeRequestedAt is { } requestedAt
                && CooperativeTakeAttention.IsOverdue(requestedAt, timeoutMinutes, now);
            string id = TaskListCommand.ShortId(task.Id);
            MemberLabelLookup labels = await MemberLabelling.LoadAsync(session, task.ProjectId, cancellationToken);
            string counterpart = isHolder
                ? MemberLabelling.NodeMarkup(task.PendingTakeRequestedByNodeId!.Value, labels)
                : addressee is { } addresseeNodeId
                    ? MemberLabelling.NodeMarkup(addresseeNodeId, labels)
                    : "the node asked";
            AnsiConsole.MarkupLine(CooperativeTakeAttention.ComposeStatusLine(
                id, task.Objective.EscapeMarkup(), counterpart, task.PendingTakeReason.EscapeMarkup(), isHolder,
                overdue, timeoutMinutes, forceApplies: aggregate is not null && CooperativeTakeAttention.ForceApplies(aggregate)));
        }

        // A holder that never received or never processed the request at all — offline, or its own
        // daemon not running — never appends TaskTakeRequested anywhere, so the loop above, which
        // depends entirely on that event having replicated back to this node, never fires for
        // exactly the case the take-timeout wording exists for hardest (independent pre-PR review,
        // cycle 5, adversarial lens, medium). PendingOwnAskLookup reads this node's own outbox
        // instead, which needs no reply from anyone.
        IReadOnlyList<PendingOwnAskLookup.PendingOwnAsk> ownAsks =
            await PendingOwnAskLookup.FindUnansweredAsync(session, myNode.Id, cancellationToken);
        foreach (PendingOwnAskLookup.PendingOwnAsk ask in ownAsks)
        {
            if (shown.Contains(ask.TaskId))
            {
                continue;
            }

            TaskDetails? task = await session.LoadAsync<TaskDetails>(ask.TaskId, cancellationToken);
            if (task is null || task.PendingTakeRequestedByNodeId is not null
                || CooperativeTakeAttention.IsResolvedByDomainStream(task.LastGrantedAt, task.LastTakeRefusedAt, ask.RequestedAt))
            {
                // Either gone, the ordinary replicated record has since caught up (the loop above
                // already covers it), or the domain stream's own grant/refusal has replicated even
                // though the message-layer reply this node's own outbox is watching for has not —
                // two independent replication paths that carry no ordering guarantee relative to
                // each other, so PendingOwnAskLookup's own "no reply yet" alone is not enough to
                // call this still outstanding (self-review, this branch: without this check, a
                // request already granted or refused on the domain stream would still print as
                // waiting for as long as the reply message itself lagged behind).
                continue;
            }

            ProjectDetails? project = await session.LoadAsync<ProjectDetails>(task.ProjectId, cancellationToken);
            int timeoutMinutes = project?.TakeTimeoutMinutes ?? TaskTakeCommand.DefaultTakeTimeoutMinutes;
            bool overdue = CooperativeTakeAttention.IsOverdue(ask.RequestedAt, timeoutMinutes, now);
            string id = TaskListCommand.ShortId(ask.TaskId);
            TaskAggregate? aggregate = await session.Events.AggregateStreamAsync<TaskAggregate>(
                task.Id, token: cancellationToken);
            Guid? addressee = aggregate is null
                ? null
                : await ClaimRequestEngine.FindTakeAddresseeAsync(session, aggregate, myRoot, cancellationToken);
            string counterpart = addressee is { } addresseeNodeId
                ? MemberLabelling.NodeMarkup(
                    addresseeNodeId, await MemberLabelling.LoadAsync(session, task.ProjectId, cancellationToken))
                : "the node asked";
            AnsiConsole.MarkupLine(CooperativeTakeAttention.ComposeStatusLine(
                id, task.Objective.EscapeMarkup(), counterpart, ask.Reason.EscapeMarkup(), isHolder: false, overdue,
                timeoutMinutes, forceApplies: aggregate is not null && CooperativeTakeAttention.ForceApplies(aggregate)));
        }
    }

    /// <summary>
    /// Every review a teammate has offered to this node's owner and that offer still stands, one line
    /// each: the task, who offered it, their reason, and the take that accepts it. An ended offer (the
    /// review moved, closed, or was offered again to someone else) is no longer an open offer and is
    /// not shown.
    /// </summary>
    private static async Task WriteOffersToThisOwnerAsync(
        IQuerySession session, Guid ownerId, CancellationToken cancellationToken)
    {
        string? myRoot = await OwnerRootFingerprintResolver.ResolveAsync(session, ownerId, cancellationToken);
        if (myRoot is null)
        {
            return;
        }

        IReadOnlyList<TaskListItem> offered = await session.Query<TaskListItem>()
            .Where(task => task.OfferedToOwnerFingerprint == myRoot)
            .ToListAsync(cancellationToken);
        foreach (TaskListItem task in offered.Where(task => task.HasOpenOffer).OrderBy(task => task.OfferedAt))
        {
            ProjectMemberLabels? labels = await session.LoadAsync<ProjectMemberLabels>(task.ProjectId, cancellationToken);
            string offeredBy = task.OfferedByOwnerFingerprint is { } byRoot
                ? ExternalText.OneLineMarkup(RelayedText.Truncate(
                    MemberLabelResolver.LabelForFingerprint(labels, byRoot), MemberLabelResolver.RenderLimit))
                : "a teammate";
            string id = TaskListCommand.ShortId(task.Id);
            AnsiConsole.MarkupLine(
                $"[blue bold]Offered to you[/] {id} {ExternalText.OneLineMarkup(task.Objective)}[dim]. {offeredBy} offers it to you: "
                + $"{ExternalText.OneLineMarkup(task.OfferReason ?? string.Empty)}[/] [dim]→[/] h9k task take {id} --reason \"<why>\"");
        }
    }

    /// <summary>
    /// A plan on this node that is parked for a person (<c>h9k plan start</c>), one line each under Needs you, with its
    /// reason from the closed list and the verb that answers it. Plans never leave their node, so these are this node's only.
    /// Reads the plan projection alone; a node that has never started a plan has none.
    /// </summary>
    private static async Task<int> WriteParkedPlansAsync(IQuerySession session, CancellationToken cancellationToken)
    {
        IReadOnlyList<PlanDetails> plans = [.. (await session.Query<PlanDetails>().ToListAsync(cancellationToken))
            .Where(plan => plan.IsLive && plan.IsParked)
            .OrderBy(plan => plan.StartedAt)];
        int printed = 0;
        foreach (PlanDetails plan in plans)
        {
            string shortId = TaskListCommand.ShortId(plan.Id);
            if (plan.Discovery is { IsParked: true } discovery && plan.Drafts.Count == 0)
            {
                string idea = TaskListCommand.ShortId(discovery.IdeaId);
                string answers = plan.AtGate
                    ? $"h9k plan pursue {shortId} or h9k plan stop {shortId} --reason \"<why>\""
                    : $"h9k plan resume {shortId}";
                AnsiConsole.MarkupLine(
                    $"[red bold]Needs you[/] plan {shortId} parked in discovery of idea {idea}: "
                    + $"{discovery.ParkReason.Description.EscapeMarkup()}; h9k plan show {shortId}, then {answers.EscapeMarkup()}");
                printed++;
            }

            foreach (PlanDraftState draft in plan.Drafts.Where(draft => draft.IsParked))
            {
                string answers = draft.ParkReason == PlanParkReason.SplitProposed
                    ? $"h9k plan split accept {shortId}, or h9k plan resume {shortId} to keep it as one task"
                    : $"h9k plan resume {shortId}";
                AnsiConsole.MarkupLine(
                    $"[red bold]Needs you[/] plan {shortId} parked on draft {TaskListCommand.ShortId(draft.DraftId)}: "
                    + $"{draft.ParkReason.Description.EscapeMarkup()} — h9k plan show {shortId}, then {answers}");
                printed++;
            }
        }

        return printed;
    }

    /// <summary>
    /// Every owner-act request touching this node (idea 6be68ee2, companion 1bb803e1): an owner-role
    /// member write this node itself is holding for its own human to approve
    /// (<c>h9k project member approve</c>), and any owner-act request this node itself sent whose
    /// invite sweep has not yet completed (<see cref="OwnerActAskLookup"/>, "a view copied from
    /// PendingOwnAskLookup"). A standalone section, the same reasoning
    /// <see cref="WriteCooperativeTakeAsync"/>'s own doc gives for not folding a message-layer ask
    /// into <c>AttentionComposer</c>'s own six-armed classification.
    /// </summary>
    internal static async Task WriteOwnerActAsync(IQuerySession session, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            await WriteOwnerActUnguardedAsync(session, now, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]owner-act requests: unavailable ({exception.Message})[/]");
        }
    }

    private static async Task WriteOwnerActUnguardedAsync(IQuerySession session, DateTimeOffset now, CancellationToken cancellationToken)
    {
        string machineName = Environment.MachineName;
        NodeDetails? myNode = (await session.Query<NodeDetails>()
            .Where(n => n.MachineName == machineName)
            .Take(1).ToListAsync(cancellationToken)).FirstOrDefault();
        if (myNode is null)
        {
            return;
        }

        // The root's own side: every owner-role write this node is itself holding for its own human
        // to approve. Every OwnerActHoldDetails row this node's own database holds was created by
        // this same node acting as root (each node's own event store is local-first, never shared),
        // so there is nothing here to filter by node id.
        IReadOnlyList<OwnerActHoldDetails> holds = await session.Query<OwnerActHoldDetails>()
            .Where(hold => !hold.Approved && !hold.Expired)
            .ToListAsync(cancellationToken);
        foreach (OwnerActHoldDetails hold in holds)
        {
            ProjectDetails? project = await session.LoadAsync<ProjectDetails>(hold.ProjectId, cancellationToken);
            string projectLabel = (project?.Name ?? hold.ProjectId.ToString()).EscapeMarkup();
            AnsiConsole.MarkupLine(
                $"[red bold]Needs you[/] an owner-role member write is held for invite [dim]{hold.InviteId}[/] in "
                + $"'{projectLabel}' — h9k project member approve {projectLabel} {hold.InviteId} "
                + $"(held until {hold.WaitEndsAt:u})");
        }

        // This node's own side: every owner-act request this node itself sent that has not yet
        // resolved into the invite's own local spend.
        IReadOnlyList<OwnerActAskLookup.PendingOwnerAct> ownAsks =
            await OwnerActAskLookup.FindUnansweredAsync(session, myNode.Id, now, cancellationToken);
        foreach (OwnerActAskLookup.PendingOwnerAct ask in ownAsks)
        {
            string sentTo = ask.TargetNodeId is { } target ? $"node {target}" : "the root node";
            AnsiConsole.MarkupLine(ask.Verdict switch
            {
                OwnerActEnvelopeCodec.OwnerActVerdict.Held =>
                    $"[yellow]Waiting[/] invite {ask.InviteId}'s own member write is held for approval on {sentTo}, "
                    + $"until {ask.WaitEndsAt:u}.",
                OwnerActEnvelopeCodec.OwnerActVerdict.Refused =>
                    $"[red]Refused[/] invite {ask.InviteId}'s own member write: {(ask.Reason ?? string.Empty).EscapeMarkup()}",
                OwnerActEnvelopeCodec.OwnerActVerdict.Expired =>
                    $"[red]Expired[/] invite {ask.InviteId}'s own member write — re-mint the invite.",
                _ =>
                    $"[dim]Waiting[/] on invite {ask.InviteId}'s own member write, requested {ask.RequestedAt:u} "
                    + $"from {sentTo}, waiting until {ask.WaitEndsAt:u} — "
                    + "if this sits for a while with no answer, the root node may need h9k update (an older "
                    + "build stores the unknown kind unanswered).",
            });
        }
    }

    /// <summary>
    /// The queued section's heading: every limit currently holding rows back, and the lever for
    /// each. Named once for the whole section rather than repeated on every row, because each is
    /// a setting rather than a per-task action — while each row's own second line still names
    /// which of the two <em>counted</em> limits holds that row, in that limit's numbers, so a
    /// mixed queue is never ambiguous (Decisions Log #64, #111, #140).
    /// <para>
    /// The spend budget is the exception, and the heading says so rather than promising a line
    /// that is not there: it is the node's own single figure with no per-task denominator, so
    /// <see cref="QueueHold"/> knows nothing of it and a row it holds names no limit of its own.
    /// The unconditional promise sent a reader hunting a cause that was never rendered, on the
    /// one surface whose whole job is that a queue state never has to be reconstructed
    /// (independent pre-PR review, cycle 1, adversarial lens).
    /// </para>
    /// <para>
    /// The node's two levers write the daemon's durable operating settings
    /// (<c>~/.hall9k/config.json</c>, read by absolute path regardless of the daemon's working
    /// directory) and bind at startup, hence the restart. A project's cap is read from the
    /// project's own stream on every sweep, so it needs none — which is worth saying here, since
    /// the two sit side by side in the same heading.
    /// </para>
    /// <para>
    /// <paramref name="queuedProjects"/> is how many projects the section's rows span, and it
    /// exists to keep one sentence honest (Decisions Log #141). The rows are listed in the claim
    /// query's own order, which is service order <em>within</em> a project — but across projects
    /// the daemon rotates, and its rotation memory is in-process, so no CLI can see whose turn it
    /// is. With more than one project queued the heading says that outright and points at the
    /// daemon log, where every claim names the project that won and why, rather than letting the
    /// top row read as a promise the pane cannot keep.
    /// </para>
    /// <para>
    /// <paramref name="heldByTracker"/> is the one cause here that is not a setting (idea
    /// 64c75e43): a project's claim gate is holding a linked task because the tracker does not
    /// show its card assigned to this install. It contributes a cause and a note pointing at the
    /// rows — each names its own card and who holds it — but no lever, because the fix is done in
    /// the tracker per card, so a queue the gate alone is holding renders no "raise one with"
    /// clause at all.
    /// </para>
    /// <para>
    /// <paramref name="totalQueueTime"/> is the current spend period's own total queue time
    /// (<see cref="QueuedPeriodTotal"/>) — every task that queued during the period, whether it is
    /// still queued now or has since been claimed, clipped to the period window (task: h9k status
    /// reports throughput beside spend). Not the sum of the rows below's own current waits: a
    /// row's own wait can run back to well before this period started, and a task the period
    /// caught mid-queue but which has since been claimed prints no row here at all. Zero renders
    /// nothing extra: a period with nothing queued in it yet, or one this run could not resolve a
    /// window for, has nothing worth adding to a heading already full of causes.
    /// </para>
    /// </summary>
    internal static string QueuedHeading(
        bool atCeiling,
        bool atProjectCap,
        bool atSpendBudget,
        SpendPressure? spend,
        TimeSpan totalQueueTime = default,
        int queuedProjects = 1,
        bool heldByTracker = false)
    {
        List<string> causes = [];
        List<string> levers = [];
        if (atCeiling)
        {
            causes.Add("the node is at its concurrency ceiling");
            levers.Add("h9k config set --max-concurrent-task-runs <n> [dim](restart the daemon after)[/]");
        }

        if (atProjectCap)
        {
            causes.Add("a project is at its own cap, or paused at 0");
            levers.Add("h9k project set <project> --max-parallel-tasks <n> [dim](next dispatch cycle, no restart)[/]");
        }

        if (atSpendBudget)
        {
            causes.Add($"this node's {spend!.ReasonLine}");
            levers.Add("h9k config set --spend-budget <n> [dim](restart the daemon after, or wait for the period to roll)[/]");
        }

        // Not a lever like the other three (idea 64c75e43): the claim gate's fix is per task and
        // lives in the tracker, not in any h9k setting, so it earns a cause and a note about what
        // the rows say rather than a line in the levers list — which is also why the levers list
        // can be empty here, on a queue the gate alone is holding.
        if (heldByTracker)
        {
            causes.Add("a project's claim gate is holding a linked task — the tracker does not show its card "
                + "assigned to this install");
        }

        // What the rows themselves can be relied on to say, which depends on whether the spend
        // budget is one of the causes: the two counted limits render their own numbers on the
        // held row, and the budget renders nothing there at all. Null when neither counted limit
        // nor the budget is a cause at all — a queue only the claim gate is holding, where a
        // promise that every row names a limit would send a reader hunting one nothing rendered.
        string? countedNote = (atSpendBudget, atCeiling || atProjectCap) switch
        {
            (true, true) => "Each row below held by one of the two counted limits names it, in that limit's own "
                + "numbers; a row naming none is waiting on the budget, which is this node's alone and has no "
                + "per-task number.",
            (true, false) => "No row below names a limit of its own: the budget is this node's alone and holds "
                + "the whole queue.",
            (false, true) => "Each row below names which limit holds it, in that limit's own numbers.",
            _ => null,
        };

        // Said only when it is true: on a single-project queue the listed order IS the order the
        // dispatcher serves, and a note about a rotation with one member would be noise. Joined
        // rather than interpolated with a space of its own, so the quiet case renders exactly the
        // heading it always did rather than one carrying a stray double space.
        string[] notes =
        [
            .. totalQueueTime > TimeSpan.Zero
                ? (string[])[$"This backlog has waited {DurationFormat.Short(totalQueueTime)} total so far."]
                : [],
            .. countedNote is not null ? (string[])[countedNote] : [],
            .. heldByTracker
                ? (string[])
                [
                    "Each row the claim gate holds names its own card and who holds it; assign it to yourself "
                    + "there and the claim proceeds on its own.",
                ]
                : [],
            .. queuedProjects > 1
                ? (string[])
                [
                    $"Rows are ranked, then oldest, first within each project; which of these {queuedProjects} "
                    + "projects takes the next free slot is the daemon's own rotation (longest unserved first, "
                    + "or a --priority tier), and its log names the winner and why on every claim.",
                ]
                : [],
        ];

        // The levers clause is dropped rather than left empty when the claim gate is the only
        // cause: "Raise one with:" followed by nothing reads as a rendering fault, and there is
        // no h9k setting to raise.
        string leverClause = levers.Count > 0
            ? $" Raise one with:[/] {string.Join(" [dim]·[/] ", levers)}"
            : "[/]";
        return $"[blue]Queued[/] [dim]— {string.Join("; ", causes)}. {string.Join(" ", notes)}{leverClause}";
    }

    /// <summary>
    /// One queued row's own current wait, appended to its fact line (task: h9k status reports
    /// throughput beside spend): the row already says it is "waiting for a slot" or "held" — this
    /// says for how long it has waited in the segment it is queued in right now, off
    /// <see cref="TaskPassageQuery.ReadQueuedAsync"/>'s own current-segment fold, not the lifetime
    /// total across every lap this task has ever taken. Unknown rather than a guessed zero for a
    /// stream whose own queued boundary could not be found (<see cref="PassagePhase.IsUnknown"/>)
    /// — the same honesty <see cref="PassagePhase"/>'s own doc asks of every other reader of this
    /// fold.
    /// </summary>
    private static string WaitedForSlotFact(PassagePhase queued) => queued.Elapsed is { } elapsed
        ? $"waited {DurationFormat.Short(elapsed)} for a slot"
        : "waited an unknown time for a slot";

    /// <summary>
    /// The unmissable line a project paused at a cap of 0 earns while this node sits idle
    /// (Decisions Log #140): the project, how many queued tasks it is holding, the free slots
    /// they could be using, and the one lever that releases them. One line per paused project,
    /// so a second paused project is never folded into the first's count.
    /// <para>
    /// Silent when the node has no free slots — work held on a full node is the node ceiling
    /// doing its job, and the queued section below already explains that — and silent when no
    /// measurement is current, since a cap nothing has swept against is not yet a cap the
    /// dispatcher enforced (AGENTS.md: never guess at unobserved facts).
    /// </para>
    /// </summary>
    internal static IReadOnlyList<string> PausedProjectLines(
        IReadOnlyList<TaskStatusRow> rows, DispatchPressure? pressure)
    {
        if (pressure is null || pressure.IdleRuns == 0)
        {
            return [];
        }

        return
        [
            .. rows.Where(row => row.Held?.Kind == QueueHoldKind.ProjectPaused)
                .GroupBy(row => row.Project)
                .OrderBy(project => project.Key, StringComparer.OrdinalIgnoreCase)
                .Select(project =>
                    $"[red bold]PAUSED[/] [red]project '{project.Key.EscapeMarkup()}' is holding "
                    + $"{project.Count()} queued task(s) behind a cap of 0 while this node has "
                    + $"{pressure.IdleRuns} free slot(s).[/] [dim]Nothing of this project's starts, and "
                    + "nothing raises the cap on its own:[/] "
                    + $"h9k project set {project.Key.EscapeMarkup()} --max-parallel-tasks <n>"),
        ];
    }

    /// <summary>
    /// One attention group, attention-first inside it (the rows asking for something, then the
    /// rest, newest first), bounded — a pane that scrolls has stopped being glanceable.
    /// </summary>
    /// <param name="stateWord">
    /// How --state spells this group, for the hint under a bounded section. It has to be the
    /// group's own spelling rather than the lifecycle word beside it in the heading: a bare
    /// Status-column word selects the column now (Brian's ruling, 2026-08-22), which would send
    /// a reader who was promised "N more of these" to a different set of rows.
    /// </param>
    /// <param name="flags">Any further flag the hint needs for that command to reach the same rows, such as <c>--everyone</c> for the Teammates group.</param>
    private static int Section(
        IReadOnlyList<TaskStatusRow> rows, AttentionBucket bucket, string stateWord, string heading,
        DateTimeOffset now, bool inServiceOrder = false, string flags = "")
    {
        IReadOnlyList<TaskStatusRow> matching = SectionRows(rows, bucket, inServiceOrder);
        if (matching.Count == 0)
        {
            return 0;
        }

        AnsiConsole.MarkupLine($"\n{heading}");
        AnsiConsole.Write(SectionRows([.. matching.Take(PerSection)], AnsiConsole.Profile.Width, now));

        int held = matching.Count - Math.Min(matching.Count, PerSection);
        if (held > 0)
        {
            AnsiConsole.MarkupLine($"[dim]  … and {held} more — see them with:[/] h9k task list --state {stateWord}{flags}");
        }

        return matching.Count;
    }

    /// <summary>
    /// One section's rows in the order it lists them: attention-first (NeedsHuman, then stalled,
    /// then the rest, newest first inside each), or — for the deferred queue — the order the
    /// dispatcher will actually serve them in.
    /// </summary>
    /// <param name="inServiceOrder">
    /// Marker first — and never re-ranked among themselves, matching
    /// <c>Hall9k.Daemon.Dispatch.ProjectRotation.FirstQueueFirstMarked</c>, which takes the oldest
    /// marked candidate outright and never consults rank once the marker alone has decided the
    /// winner — then, among the unmarked rows, rank, then oldest assignment, ties broken by when
    /// the task was added (Decisions Log #64, the queue-first marker, task 45136b29, idea
    /// fcaded0b's R7 ruling, and the rank a follow-up lap, a retry or hand-back, and a first claim
    /// take relative to each other, Decisions Log #188) — exactly what decides the winner once
    /// <c>Hall9k.Daemon.Dispatch.ProjectRotation</c> has already picked a project, but not exactly
    /// the claim query's own SQL, which orders by marker, then assignment, then added and leaves
    /// rank to that later, in-process step. So this order is service order within one project, and
    /// only the honest approximation of it across several: which project takes the next free slot
    /// is the daemon's rotation (Decisions Log #141), whose memory is in-process and so invisible
    /// to any CLI — <see cref="QueuedHeading"/> says so in the section's own words rather than
    /// leaving the top row to imply otherwise — and rank itself never reaches across projects
    /// either: the daemon applies it only inside the project the rotation already chose, so a
    /// rank-ordered row from a different project than the rotation's own pick can still list above
    /// the row the daemon actually serves next. A follow-up lap with an open pull request is a
    /// further honest gap, not only a cross-project one: it reads Delivered, not Queued, while its
    /// pull request is open (<see cref="AttentionBucket.Delivered"/>'s own doc: "an open pull
    /// request being watched, and any follow-up run driving it"), so it never appears in this
    /// section at all, and a project whose oldest queued row does list here can still lose its
    /// slot to a follow-up lap this section cannot show; that lap's own rank is instead named on
    /// its Delivered phase line (<see cref="TaskPhaseComposer"/>). The queue section tells a human
    /// that each of its rows starts as a run finishes, so its top row has to be the one that starts
    /// next among the rows this section can show; listed newest-first, the pane's default
    /// everywhere else, it showed the eight tasks that run last and collapsed the imminent ones
    /// into "… and N more" (pre-PR review, 2026-08-22). A row with nothing assigned cannot be in
    /// that section — the dispatcher cannot see an unassigned task — but it sorts last rather than
    /// first if one ever is.
    /// </param>
    internal static IReadOnlyList<TaskStatusRow> SectionRows(
        IReadOnlyList<TaskStatusRow> rows, AttentionBucket bucket, bool inServiceOrder)
    {
        IEnumerable<TaskStatusRow> inGroup = rows.Where(row => row.Group == bucket);
        return [.. inServiceOrder
            ? inGroup
                .OrderByDescending(row => row.QueuePriorityMarked)
                // A marked row's own slot is decided by the marker alone (ProjectRotation.
                // FirstQueueFirstMarked never consults rank once it has found one), so every marked
                // row sorts here under the identical constant rank — leaving AssignedAt, next, to
                // reproduce the daemon's own marker-then-assignment order instead of a rank order
                // the dispatcher never applies to a marked task.
                .ThenBy(row => row.QueuePriorityMarked ? TaskRank.FirstClaim : row.Rank)
                .ThenBy(row => row.AssignedAt ?? DateTimeOffset.MaxValue)
                .ThenBy(row => row.AddedAt)
            : inGroup
                .OrderBy(row => row.Priority)
                .ThenByDescending(row => row.Attention.Level)
                .ThenByDescending(row => row.AddedAt)];
    }

    /// <summary>
    /// One section's rows, in the layout every task surface shares (<see cref="TaskRowLayout"/>):
    /// the fixed columns, the objective, and every one of the row's detail lines underneath at
    /// full width. The pane prints all of them — it is a handful of rows by design, and the
    /// phase, the facts and the ask are the whole reason it exists.
    /// <para>
    /// Headerless on purpose: the pane is read by its section headings, and the width a header
    /// row would cost goes to the objective instead.
    /// </para>
    /// </summary>
    internal static IRenderable SectionRows(
        IReadOnlyList<TaskStatusRow> rows, int consoleWidth, DateTimeOffset now)
    {
        string[] activity = [.. rows.Select(row => row.Activity.IsNotBlank()
            ? $"[dim]{row.Activity}[/]"
            : $"[dim]added {row.AgeMarkup(now)}[/]")];
        // The owner column earns its width only where there is an assignee to show; on a
        // one-owner install it would otherwise repeat one name down the pane (log #34).
        bool assigned = rows.Any(row => row.Assignee.IsNotBlank());

        // The objective sits after the assignee and before the ask, where the eye reaches it
        // once it has the state and before it is told whether the row wants something.
        return TaskRowLayout.Render(
            rows,
            [
                new TaskColumn("Id", [.. rows.Select(row => row.IdMarkup)]),
                new TaskColumn("Status", [.. rows.Select(row => row.StateMarkup)]),
                new TaskColumn("Project", [.. rows.Select(row => row.ProjectMarkup)]),
                .. assigned
                    ? (TaskColumn[])[new TaskColumn("Owner", [.. rows.Select(row => row.AssigneeMarkup)])]
                    : [],
            ],
            [
                new TaskColumn("Attention", [.. rows.Select(row => row.AttentionMarkup)]),
                new TaskColumn("Activity", activity),
                new TaskColumn("PR", [.. rows.Select(row => row.PullRequestMarkup)]),
            ],
            // The linked reference(s), where a task carries any, ride along as the row's own extra
            // detail line rather than a fixed column: ReferenceDetailMarkup's own doc comment is
            // where that choice, and the wrap it replaced, are explained.
            [.. rows.Select(row => (IReadOnlyList<string>)
                [.. row.DetailMarkup, .. row.ReferenceDetailMarkup.IsNotBlank() ? (string[])[row.ReferenceDetailMarkup] : []])],
            consoleWidth,
            headers: false);
    }
}
