using System.ComponentModel;
using Hall9k.Cli.Infrastructure;
using Hall9k.Connectors.Identity;
using Hall9k.Connectors.Ledger;
using Hall9k.Connectors.Text;
using Hall9k.Connectors.WorkItems;
using Hall9k.Domain.Features.Owner;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Features.Trust;
using Hall9k.Domain.Infrastructure.Bootstrap;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Shared.Exceptions;
using JasperFx.Events;
using Marten;
using Marten.Events;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Hall9k.Cli.Commands;

/// <summary>
/// h9k task grant: the holder's own human answers a parked cooperative take request (idea
/// 202383dc, item 5, "a member can ask a holder for a task", <c>take-policy ask</c>) by granting
/// it — through <see cref="ClaimRequestEngine.GrantAsync"/>, the identical method a
/// <c>take-policy auto</c> grant runs on receipt ("grant runs the auto release").
/// <para>
/// With <c>--to &lt;member&gt;</c> it grants ahead of any request instead: the member a pr-review
/// task is assigned to offers it to one named teammate (<see cref="TaskOffered"/>), and the node that
/// answers that teammate's later <c>h9k task take</c> grants it under either take policy.
/// </para>
/// </summary>
public sealed class TaskGrantCommand : Hall9kAsyncCommand<TaskGrantCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandArgument(0, "<ID>")]
        [Description("Task id (full, or an unambiguous fragment)")]
        public string Id { get; init; } = string.Empty;

        [CommandOption("--to <MEMBER>")]
        [Description(
            "Offer your own pr-review task to this teammate before they ask: their display name, GitHub "
            + "login, or owner root fingerprint (h9k project members lists them). Names are self-declared, so "
            + "one that any other member's name or login also contains is refused as ambiguous; name them by "
            + "fingerprint then. The offer is recorded "
            + "against their root fingerprint, and when they run h9k task take on the review it moves to "
            + "them under either take policy without you granting it again. Needs --reason.")]
        public string? To { get; init; }

        [CommandOption("--reason <REASON>")]
        [Description("Why the review is being offered (with --to); shown to the teammate in their h9k status.")]
        public string? Reason { get; init; }
    }

    protected override async Task<int> ExecuteAsync(Settings settings, CancellationToken cancellationToken)
    {
        using var store = CliStore.Open();
        await using IDocumentSession session = store.LightweightSession();
        return await RunAsync(
            store, session, settings, new GitLedger(new ConsoleWorktreeLogger<GitLedger>()), take: null,
            new NodeKeyStore(), TimeProvider.System, cancellationToken);
    }

    internal static async Task<int> RunAsync(
        IDocumentStore store,
        IDocumentSession session,
        Settings settings,
        ILedger ledger,
        TrackerAssignmentTake? take,
        NodeKeyStore keyStore,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        Guid taskId = await TaskIdResolver.ResolveAsync(session, settings.Id, cancellationToken);
        StreamState? fence = await session.Events.FetchStreamStateAsync(taskId, cancellationToken)
            ?? throw new DomainNotFoundException($"No task {taskId}.");
        TaskAggregate task = await session.Events.AggregateStreamAsync<TaskAggregate>(
                taskId, version: fence.Version, token: cancellationToken)
            ?? throw new DomainNotFoundException($"No task {taskId}.");

        BootstrapContext context = await NodeBootstrap.EnsureAsync(session, cancellationToken);
        await session.SaveChangesAsync(cancellationToken);

        if (settings.To.IsNotBlank())
        {
            return await OfferAsync(
                session, task, fence, context, settings.To, settings.Reason, timeProvider.GetUtcNow(), cancellationToken);
        }

        if (settings.Reason.IsNotBlank())
        {
            throw new DomainValidationException(
                "--reason belongs to an offer (--to <member>); answering a parked take request needs no reason.");
        }

        string? myRoot = await OwnerRootFingerprintResolver.ResolveAsync(session, context.OwnerId, cancellationToken);
        if (await ClaimRequestEngine.FindTakeAddresseeAsync(session, task, myRoot, cancellationToken) != context.NodeId)
        {
            throw new DomainConflictException(
                $"Task {taskId} is not held by this node — only the current holder can grant a "
                + "cooperative take request.");
        }

        if (task.PendingTakeRequestedByNodeId is not { } requesterNodeId
            || task.PendingTakeRequestedByOwnerId is not { } requesterOwnerId)
        {
            throw new DomainConflictException($"Task {taskId} carries no pending take request to grant.");
        }

        ProjectDetails project = await session.LoadAsync<ProjectDetails>(task.ProjectId, cancellationToken)
            ?? throw new DomainNotFoundException($"No project {task.ProjectId}.");
        (LedgerCommitter committer, LedgerSigningKey signingKey, string ownerFingerprint) =
            await TaskRecordPublication.ResolveIdentityAsync(session, context, cancellationToken);

        // A review moving to a teammate waits for every run of it to end, on any node: once it is
        // theirs nothing on this fleet would stop a run still going here or on a sibling.
        if (TaskDecider.IsMoveBetweenMembers(task, task.PendingTakeRequestedByOwnerFingerprint, ownerFingerprint))
        {
            RunDetails? anyLiveRun = await ClaimRequestEngine.FindLiveRunOnAnyNodeAsync(session, taskId, cancellationToken);
            if (anyLiveRun is not null)
            {
                throw new DomainConflictException(
                    $"Task {taskId} cannot be granted: {ClaimRequestEngine.LiveRunOnAnyNodeReason(anyLiveRun)} "
                    + "Grant it once that run has ended.");
            }
        }

        // The automatic take-policy-auto path refuses a grant while a run is live for this task on
        // this node (ClaimRequestEngine.ReceiveRequestAsync's own FindLiveRunAsync check) rather
        // than release the ledger holder out from under it — this human-driven door has to make the
        // identical check itself, since GrantAsync carries no such guard of its own: releasing the
        // holder here would land the task Queued while this node's own agent process is still
        // working the branch, and the requester's next dispatch sweep would launch a second run
        // against it (conformance review, cycle 5, high).
        RunDetails? liveRun = await ClaimRequestEngine.FindLiveRunAsync(session, taskId, context.NodeId, cancellationToken);
        if (liveRun is not null)
        {
            throw new DomainConflictException(
                $"Task {taskId} has a run live on this node, started at {liveRun.DispatchedAt:u} — granting now "
                + "would release the ledger holder while that run is still working the branch, and the "
                + "requester's own next dispatch sweep would launch a second run against it. Stop it first with "
                + $"h9k run kill {taskId}, then retry h9k task grant.");
        }

        ClaimRequestOutcome outcome = await ClaimRequestEngine.GrantAsync(
            store, session, project, taskId, requesterNodeId, requesterOwnerId,
            task.PendingTakeRequesterTrackerIdentity, ledger, committer, signingKey, take, context.NodeId,
            ownerFingerprint, timeProvider.GetUtcNow(), checkedVersion: fence.Version, cancellationToken);

        MemberLabelLookup labels = await MemberLabelling.LoadAsync(session, project.Id, ownerFingerprint, cancellationToken);
        AnsiConsole.MarkupLine($"[green]Granted[/] task {taskId} to {MemberLabelling.NodeMarkup(requesterNodeId, labels)}.");
        if (outcome.TrackerFailureReason is { } trackerFailure)
        {
            AnsiConsole.MarkupLine($"[yellow]Warning:[/] {trackerFailure.EscapeMarkup()}");
        }

        // TaskAggregate.Apply(TaskHolderReleased) lands a grant on Queued only when no unmet
        // dependency remains, Blocked otherwise — and the dispatch sweep's own queue query
        // (DispatchEngine.cs's own ReadQueueAsync) reads State == Queued, so a grant on a task
        // still carrying one leaves nothing for that sweep to claim yet (class sweep, independent
        // pre-PR review, cycle 3, adversarial lens: the same "promises a claim the dispatch sweep
        // will not make" shape the no-holder path's own message was fixed for). UnmetDependencies
        // itself is untouched by the grant, so the pre-grant aggregate already answers this.
        AnsiConsole.MarkupLine(task.UnmetDependencies.Count == 0
            ? "[dim]The requester's own node claims it through the ordinary lock on its next dispatch sweep.[/]"
            : "[yellow]The requester's own node cannot claim it yet[/] — it still carries an unmet dependency, "
                + "so it lands Blocked rather than Queued until that clears.");
        return ExitCodes.Ok;
    }

    /// <summary>
    /// Offers this member's own pr-review task to one named teammate. Refused, before anything is
    /// recorded, when the review is not this member's, when no node of theirs answers for it, while a
    /// review lap or any run of it is live on any node (naming the run's start time), and when the
    /// teammate already has a live review of the same pull request. A later offer replaces this one.
    /// </summary>
    private static async Task<int> OfferAsync(
        IDocumentSession session, TaskAggregate task, StreamState fence, BootstrapContext context, string to,
        string? reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (reason.IsBlank())
        {
            throw new DomainValidationException("An offer needs --reason: why this review is being handed to the teammate.");
        }

        string myRoot = await OwnerRootFingerprintResolver.ResolveAsync(session, context.OwnerId, cancellationToken)
            ?? throw new DomainValidationException(
                "This node's owner has not claimed a root fingerprint yet, so an offer has no member to come from. "
                + "Run h9k project join first.");

        if (!TaskDecider.IsGrantedToThisOwner(task.AssignedOwnerId, task.AssignedOwnerFingerprint, context.OwnerId, myRoot))
        {
            throw new DomainConflictException(
                $"Task {task.Id} is not assigned to you, so it is not yours to offer. Only the member a review is "
                + "assigned to can offer it to a teammate.");
        }

        ProjectMemberLabel teammate = await TeammateResolver.ResolveAsync(session, task.ProjectId, to, cancellationToken);
        string teammateLabel = ExternalText.OneLine(RelayedText.Truncate(
            MemberLabelResolver.LabelForFingerprint(
                await session.LoadAsync<ProjectMemberLabels>(task.ProjectId, cancellationToken), teammate.RootFingerprint),
            MemberLabelResolver.RenderLimit));

        if (task.ReviewLapOpen)
        {
            throw new DomainConflictException(
                $"Task {task.Id} cannot be offered: a review lap (h9k pr review) is open on it, riding run "
                + $"{task.ReviewLapRunId}. Offer it once the reviewer has delivered a verdict.");
        }

        if (await ClaimRequestEngine.FindLiveRunOnAnyNodeAsync(session, task.Id, cancellationToken) is { } liveRun)
        {
            throw new DomainConflictException(
                $"Task {task.Id} cannot be offered: {ClaimRequestEngine.LiveRunOnAnyNodeReason(liveRun)} "
                + "Offer it once that run has ended.");
        }

        Guid? answeringNodeId = await ClaimRequestEngine.FindTakeAddresseeAsync(
            session, task, requesterIsAnotherOwner: true, cancellationToken);
        TaskOffered offered = TaskDecider.Offer(
            task, teammate.RootFingerprint, context.OwnerId, myRoot, answeringNodeId, reason, now);

        await TeammateReviewDuplicate.RefuseIfReceiverHasOneAsync(
            session, task, teammate.RootFingerprint, teammateLabel, cancellationToken);

        session.Events.Append(task.Id, expectedVersion: fence.Version + 1, offered);
        try
        {
            await session.SaveChangesAsync(cancellationToken);
        }
        catch (EventStreamUnexpectedMaxEventIdException)
        {
            throw new DomainConflictException(
                $"Task {task.Id} changed while this offer was being recorded, so nothing was offered. Check h9k task "
                + $"show {DomainId.Short(task.Id)} and offer it again once that settles.");
        }

        string replaced = task.HasOpenOffer && task.OfferedToOwnerFingerprint != teammate.RootFingerprint
            ? " It replaces the earlier offer of this review."
            : string.Empty;
        AnsiConsole.MarkupLine(
            $"[green]Offered[/] task {task.Id} to {teammateLabel.EscapeMarkup()} (root fingerprint "
            + $"{teammate.RootFingerprint}), with the reason: "
            + $"{reason.Trim().EscapeMarkup()}.{replaced}");
        AnsiConsole.MarkupLine(
            $"[dim]They see it in h9k status. When they run h9k task take {DomainId.Short(task.Id)}, it moves to "
            + "them without you granting it again. The offer ends when they take it, when the review moves to "
            + "anyone else or closes, or when you offer it again.[/]");
        return ExitCodes.Ok;
    }
}
