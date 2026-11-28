using System.ComponentModel;
using Hall9k.Cli.Infrastructure;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Events;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Infrastructure.Bootstrap;
using Hall9k.Domain.Shared.Exceptions;
using Hall9k.Domain.Shared.ValueObjects;
using JasperFx.Events;
using Marten;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Hall9k.Cli.Commands;

/// <summary>
/// The on-demand PR-closeout trigger (Decisions Log #20): reopen a done task so the daemon
/// dispatches a follow-up run on the task's existing pull-request branch to resolve review
/// feedback. The automatic monitor (backlog 04) drives this same reopen path.
/// </summary>
public sealed class PullRequestResolveCommand : Hall9kAsyncCommand<PullRequestResolveCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandArgument(0, "<TASK>")]
        [Description("Task id (full, or an unambiguous fragment)")]
        public string Task { get; init; } = string.Empty;

        [CommandOption("--reason <REASON>")]
        [Description("Why the follow-up is needed (defaults to a message matching the prompt: review comments, failing checks with --checks, or a base branch the PR conflicts with or, under the semi-linear merge method, is behind with --rebase)")]
        public string? Reason { get; init; }

        [CommandOption("--checks")]
        [Description("Dispatch the fix-the-CI prompt (the PR's checks are failing) instead of the resolve-review-comments prompt")]
        public bool Checks { get; init; }

        [CommandOption("--rebase")]
        [Description(
            "Dispatch the rebase-onto-main prompt instead of the resolve-review-comments prompt: the PR's "
            + "branch conflicts with its base, or, on a project whose merge method is semi-linear, is behind "
            + "it, which parks the pre-approved merge until the branch contains the base branch's tip. Use it "
            + "when you see the conflict before the closeout monitor's next inspection does (backlog 44), or "
            + "when a semi-linear project's task parks as behind its base")]
        public bool Rebase { get; init; }

        public override ValidationResult Validate() =>
            Checks && Rebase
                ? ValidationResult.Error("Pass at most one of --checks and --rebase — they dispatch different follow-up prompts.")
                : ValidationResult.Success();
    }

    protected override async Task<int> ExecuteAsync(Settings settings, CancellationToken cancellationToken)
    {
        using var store = CliStore.Open();
        await using IDocumentSession session = store.LightweightSession();

        Guid taskId = await TaskIdResolver.ResolveAsync(session, settings.Task, cancellationToken);
        BootstrapContext context = await NodeBootstrap.EnsureAsync(session, cancellationToken);

        Resolution resolved = await ResolveAsync(
            session, taskId, settings.Checks, settings.Rebase, settings.Reason, context.OwnerId, cancellationToken);
        TaskAggregate task = resolved.Task;
        RunDetails previousRun = resolved.PreviousRun;
        bool handsBack = resolved.HandedBack;
        await Doorbell.RingAsync($"pr-resolve:{taskId}", cancellationToken);

        if (handsBack)
        {
            AnsiConsole.MarkupLineInterpolated(
                $"[dim]Task {taskId} was being driven by hand: its interactive flag is cleared, so this follow-up and closeout from here run fully automatically, a pre-approved merge included.[/]");
        }

        // TaskAggregate.Apply(TaskReopened) never touches _unmetDependencies, only Assign does —
        // so a deliberately-claimed Blocked task (h9k task start --acknowledge-unmet-dependencies)
        // that reached Done while still naming an open blocker lands back on Blocked here, not
        // Queued, and no follow-up run dispatches until that blocker closes out — the task sits
        // Blocked rather than silently re-running (conformance review, cycle 4). Apply(TaskReopened)
        // keeps CurrentRunId pointing at previousRunId in this one case rather than nulling it the
        // way every other branch does, so this run stays watched (CloseoutEngine keeps reading its
        // pull request for a merge or close) instead of being superseded and orphaned
        // (adversarial review, cycle 1, on h9k task start).
        int unmetDependencyCount = task.UnmetDependencies.Count;
        if (unmetDependencyCount > 0)
        {
            string dependencyNoun = unmetDependencyCount == 1 ? "dependency" : "dependencies";
            AnsiConsole.MarkupLineInterpolated(
                $"[dim]Task {taskId} reopened, but {unmetDependencyCount} unmet {dependencyNoun} still name it Blocked — no follow-up run resumes branch {previousRun.Branch} until those close out.[/]");
        }
        else
        {
            AnsiConsole.MarkupLineInterpolated(
                $"[dim]Task {taskId} reopened — a follow-up run will resume branch {previousRun.Branch} for {task.PullRequestUrl}.[/]");
        }

        return ExitCodes.Ok;
    }

    /// <summary>What <see cref="ResolveAsync"/> recorded: the task as it stood, the run it followed up, and whether it handed a driven task back.</summary>
    internal sealed record Resolution(TaskAggregate Task, RunDetails PreviousRun, bool HandedBack);

    /// <summary>
    /// The whole of the reopen, over a session in hand so it is testable against a store: the append that
    /// reopens the task (and, on a task being driven by hand, clears its interactive flag in the same
    /// append, ahead of the reopen) and the budget grant on the run the human resolved. The caller owns
    /// the doorbell and the words printed.
    /// </summary>
    internal static async Task<Resolution> ResolveAsync(
        IDocumentSession session, Guid taskId, bool checks, bool rebase, string? reasonOverride, Guid ownerId,
        CancellationToken cancellationToken)
    {
        // Fence before aggregating: the closeout monitor also writes TaskReopened, so
        // the append below carries expectedVersion and loses loudly instead of stacking
        // a second reopen (and a second budget reset) on a concurrently reopened task.
        StreamState? fence = await session.Events.FetchStreamStateAsync(taskId, cancellationToken)
            ?? throw new DomainNotFoundException($"No task {taskId}.");
        TaskAggregate task = await session.Events.AggregateStreamAsync<TaskAggregate>(
                taskId, version: fence.Version, token: cancellationToken)
            ?? throw new DomainNotFoundException($"No task {taskId}.");

        Guid previousRunId = task.CurrentRunId
            ?? throw new DomainConflictException($"Task {taskId} has no recorded run to follow up on.");
        RunDetails previousRun = await session.LoadAsync<RunDetails>(previousRunId, cancellationToken)
            ?? throw new DomainNotFoundException(MissingRunRecordMessage(taskId, previousRunId, task.PullRequestUrl));

        await RefuseIfArchivedAsync(session, task.ProjectId, cancellationToken);

        DateTimeOffset resolvedAt = DateTimeOffset.UtcNow;
        string reason = reasonOverride ?? (checks, rebase) switch
        {
            (true, false) => "CI checks failing on the pull request.",
            (false, true) => "The pull request's branch needs rebasing onto its base branch: it conflicts with "
                + "the base, or is behind it on a project that merges with the semi-linear method.",
            _ => "Unresolved review comments on the pull request.",
        };
        FollowUpKind kind = (checks, rebase) switch
        {
            (true, false) => FollowUpKind.FailingChecks,
            (false, true) => FollowUpKind.Rebase,
            _ => FollowUpKind.ReviewFeedback,
        };

        // A human-initiated reopen (Automatic: false) also resets the closeout monitor's
        // automatic follow-up budget — the human asking is a fresh grant (log #22). The
        // grant is recorded twice: the reset itself lands here on the task stream, and
        // CloseoutBudgetGranted below records the same grant on the run the human
        // resolved, so the run's own history shows a human touched it (log #80, backlog 45).
        List<object> appended = [];

        // The go on a driven task (task: analysis-only closeout) hands it back to automation. The flag
        // comes off in the same append as the reopen, recorded as h9k task revise --clear-interactive-mode
        // records it, so the follow-up run and closeout behave fully automatically, a pre-approved merge
        // included, and no poll can read the reopened task with the flag still on.
        bool handsBack = task.InteractiveModeEnabled;
        if (handsBack)
        {
            appended.Add(ClearInteractiveMode(task, resolvedAt, ownerId));
        }

        appended.Add(TaskDecider.Reopen(
            task, previousRunId, previousRun.Branch, reason, kind,
            automatic: false,
            resolvedAt, ownerId,
            // Carried forward rather than wiped, unlike the obstruction counters a manual grant
            // deliberately resets (task: a review-feedback follow-up never answers a human
            // reviewer in the owner's name on its own). This command makes no provider read, so
            // it observes nothing of its own — and the reopen REPLACES whatever the last
            // dispatch recorded, so passing nothing here would blind the posting path's
            // whose-thread check for the lap this command is about to start, on the one route an
            // operator reaches for by hand. A thread the reviewer has since resolved only ever
            // makes that check refuse more, never less, and nothing here is fabricated: every
            // entry is an observation closeout actually made.
            humanReviewThreads: [.. task.KnownHumanReviewThreads],
            // Carried forward for the same reason, and with the same limit: this command makes no
            // provider read and holds no roster, so it can say only what the last closeout poll
            // vetted as readable. A task closeout never dispatched has none, and then the one thing
            // this command can still know is that the gate is off for the repository, by the last
            // visibility the daemon observed and the project's own setting; anything else the
            // follow-up's prompt reads as nothing readable, never as everything.
            //
            // An unrestricted scope is carried only while the gate is still off: one recorded while it
            // was off must not outlive the gate turning on, or the new lap would read a stranger's
            // thread under it. It is asked again here, and reads as nothing readable if the gate is on.
            reviewReadScope: await CarriedReadScopeAsync(
                task.ReviewReadScope, session, task.ProjectId, cancellationToken),
            // The analysis closeout made while the owner drove, handed to the lap this reopen dispatches
            // so its session starts from the triage instead of from nothing.
            triageReportPath: task.UnreadTriageReportPath));
        session.Events.Append(taskId, expectedVersion: fence.Version + appended.Count, [.. appended]);
        session.Events.Append(previousRunId, new CloseoutBudgetGranted(previousRunId, reason, resolvedAt));
        try
        {
            await session.SaveChangesAsync(cancellationToken);
        }
        catch (EventStreamUnexpectedMaxEventIdException)
        {
            throw new DomainConflictException(
                $"Task {taskId} changed while reopening: the closeout monitor likely just dispatched a " +
                "follow-up itself, or, on a task whose interactive flag is on, recorded a closeout triage. " +
                "Check h9k status; re-run this command if the follow-up you wanted is not already in flight.");
        }

        return new Resolution(task, previousRun, handsBack);
    }

    /// <summary>
    /// The revision <c>h9k task revise --clear-interactive-mode</c> records, built through the same decider
    /// path so the two cannot drift: nothing but the flag changes.
    /// </summary>
    internal static TaskRevised ClearInteractiveMode(TaskAggregate task, DateTimeOffset at, Guid ownerId) =>
        TaskDecider.Revise(
            task,
            Optional<string>.None,
            Optional<IReadOnlyList<string>>.None,
            Optional<string>.None,
            Optional<IReadOnlyList<Guid>>.None,
            Optional<TaskType>.None,
            Optional<AgentModel>.None,
            at,
            ownerId,
            clearInteractiveMode: true);

    /// <summary>
    /// The scope this command's reopen records: what the last closeout poll recorded when it vetted
    /// anything, and otherwise what <see cref="UnrestrictedScopeIfGateOffAsync"/> can say now. A recorded
    /// scope that is itself unrestricted is asked again rather than trusted, because the gate may have
    /// turned on since it was recorded, and a stranger's thread would then be read under it.
    /// </summary>
    internal static async Task<ReviewReadScope?> CarriedReadScopeAsync(
        ReviewReadScope? recorded, IQuerySession session, Guid projectId, CancellationToken cancellationToken) =>
        recorded is { Unrestricted: false }
            ? recorded
            : await UnrestrictedScopeIfGateOffAsync(session, projectId, cancellationToken);

    /// <summary>
    /// <see cref="ReviewReadScope.AllThreads"/> when the membership gate is off for this project's
    /// repository (a private or internal one by the last visibility the daemon observed, or an explicit
    /// <c>--review-requires-membership off</c>), and null otherwise, including when no visibility has
    /// ever been observed, which is the gate's own fail-closed reading.
    /// </summary>
    internal static async Task<ReviewReadScope?> UnrestrictedScopeIfGateOffAsync(
        IQuerySession session, Guid projectId, CancellationToken cancellationToken)
    {
        ReviewMembershipGateSetting setting =
            await ReviewMembershipGateSetting.ResolveAsync(session, projectId, cancellationToken);
        ProjectRepositoryVisibility? visibility =
            await session.LoadAsync<ProjectRepositoryVisibility>(projectId, cancellationToken);
        return ReviewMembershipGateSetting.GateIsOn(visibility?.IsPrivate, setting.ExplicitValue)
            ? null
            : ReviewReadScope.AllThreads;
    }

    /// <summary>
    /// The same archived-project refusal <c>TaskAssignCommand.AppendAsync</c> gives h9k task queue
    /// and h9k task publish --queue, and TaskStartCommand/TaskDriveCommand give their own claim
    /// paths (task: a project can be archived, listed as archived, reactivated, and renamed) —
    /// this command reopens a Done task straight to Queued, which DispatchEngine.ReadQueueAsync
    /// then filters out for an archived project, stranding it invisibly rather than dispatching
    /// a follow-up (independent pre-PR review, cycle 1, adversarial lens). Extracted so it can be
    /// exercised directly against a real session, the same seam <c>TaskAssignCommand.AppendAsync</c>
    /// gives its own equivalent guard, rather than through this command's own <c>ExecuteAsync</c>,
    /// which opens its own store against the install's real database.
    /// </summary>
    internal static async Task RefuseIfArchivedAsync(
        IDocumentSession session, Guid projectId, CancellationToken cancellationToken)
    {
        if (await session.LoadAsync<ProjectDetails>(projectId, cancellationToken) is { IsArchived: true } project)
        {
            throw new DomainValidationException(
                $"Project '{project.Name}' is archived, so its tasks cannot be reopened for a follow-up "
                + $"run. Reactivate it first: h9k project reactivate {project.Name}");
        }
    }

    /// <summary>
    /// A task can reach here with no pull request at all — a Claimed task whose run stream has
    /// not started yet (the launcher is still checking out a worktree) hits the same missing-run
    /// record this command refuses on. The advice about the closeout sweep, and the URL it names,
    /// only make sense once a pull request exists (independent pre-PR review, cycle 1, ride-along).
    /// </summary>
    private static string MissingRunRecordMessage(Guid taskId, Guid runId, string? pullRequestUrl)
    {
        string baseMessage =
            $"Task {taskId}'s run {runId} has no run record, so there is no branch to resume — " +
            "pr resolve cannot dispatch a follow-up here.";
        return pullRequestUrl.IsNotBlank()
            ? $"{baseMessage} If the pull request has since merged, the closeout sweep will complete the " +
              $"task on its own; otherwise check {pullRequestUrl} directly."
            : $"{baseMessage} This task has no pull request yet, so it is likely still dispatching its run — " +
              "check h9k status and retry once it does.";
    }
}
