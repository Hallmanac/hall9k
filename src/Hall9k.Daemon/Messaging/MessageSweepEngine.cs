using Hall9k.Connectors.Ledger;
using Hall9k.Connectors.Messaging;
using Hall9k.Connectors.Processes;
using Hall9k.Connectors.Replication;
using Hall9k.Connectors.Trust;
using Hall9k.Daemon.AutoPrReview;
using Hall9k.Domain.Features.Idea;
using Hall9k.Domain.Features.Message;
using Hall9k.Domain.Features.Node;
using Hall9k.Domain.Features.Owner;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Features.Replication;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks.Projections;
using Hall9k.Domain.Features.Trust;
using Marten;
using Marten.Linq.MatchesSql;
using Microsoft.Extensions.Options;

namespace Hall9k.Daemon.Messaging;

/// <summary>One sweep's own outcome, for the loop's own cadence decision: whether the fast
/// interval applies for the NEXT tick, and whether this sweep itself pushed something — the
/// signal for the loop's own "immediate probe on the tick after this node's own push". And whether a
/// peer's catch-up answer stopped at its per-round page limit in a project whose push did not fail,
/// so the loop starts the next round at once rather than spreading the answer one slice per poll
/// interval.</summary>
public sealed record MessageSweepResult(bool ActiveCadence, bool JustPushed, bool AnswerInProgress = false);

/// <summary>
/// One tick of the message sweep (idea 202383dc, M1b; project-scoped M2): flush this node's own
/// queued envelopes, probe for moved outboxes and read the ones that moved, flush again whatever that
/// read queued (catch-up answers and asks included), then squash this node's
/// own outbox by age — for EVERY eligible project this node is registered to (not archived, with a
/// repository — <see cref="ProjectEligibilityExtensions.IsEligibleForMessaging"/>), each one through
/// its own repository, never just the first one found. The message domain's own seq allocation, the
/// per-sender cursor, and <c>SentAt</c> are all scoped by local project id (M1a/M1b's own schema,
/// extended by M2), so a project's own flush, read, and squash never touch another project's pending
/// messages, cursors, or outbox ref — a failure in one project's own repository this tick never
/// blocks or corrupts any other project's own sweep.
/// </summary>
public sealed class MessageSweepEngine(
    IDocumentStore store,
    NodeContext node,
    MessageOutbox outbox,
    MessageInbox inbox,
    IMessageTransport transport,
    ILedgerChainReader chainReader,
    MessageNodeIdentityResolver identityResolver,
    IOptions<DaemonOptions> options,
    ILogger<MessageSweepEngine> logger,
    EventReplicationOutbox eventOutbox,
    EventReplicationInbox eventInbox,
    EventCatchUpInbox eventCatchUpInbox,
    EventCatchUpCoordinator eventCatchUpCoordinator,
    PullRequestReviewDuplicateConvergence? duplicateConvergence = null,
    EnrolledNodeSnapshots? enrolledNodes = null,
    NodeGitHubDeclarationOneShot? githubDeclaration = null,
    NodeSuccessorBackfillReconciler? successorBackfill = null,
    ProcessRunner? runner = null)
{
    private readonly ProcessRunner runner = runner ?? ExternalProcess.Runner;

    /// <summary>Every sender outbox's tip as of this node's last probe, so a sweep that finds an
    /// unmoved tip skips reading it entirely. In-memory and per-process by design: a restart just
    /// re-reads every sender once, which is cheap and correct, never lossy.</summary>
    private readonly Dictionary<(string RepositoryPath, Guid SenderNodeId), string> _lastKnownTips = [];

    public async Task<MessageSweepResult> SweepOnceAsync(CancellationToken cancellationToken)
    {
        Guid nodeId = node.NodeId;
        DateTimeOffset now = DateTimeOffset.UtcNow;

        MessageNodeIdentity? identity;
        List<ProjectDetails> eligibleProjects;
        bool hasAlreadySentLegacyHistory;
        await using (IDocumentSession lookupSession = store.LightweightSession())
        {
            identity = await identityResolver.ResolveAsync(lookupSession, nodeId, node.OwnerId, cancellationToken);
            if (identity is null)
            {
                // No owner root fingerprint yet (h9k project join never ran) — nothing to stamp an
                // envelope with, so there is nothing this sweep can send or receive as.
                return new MessageSweepResult(ActiveCadence: false, JustPushed: false);
            }

            IReadOnlyList<ProjectDetails> allProjects =
                await lookupSession.Query<ProjectDetails>().ToListAsync(cancellationToken);
            eligibleProjects = [.. allProjects
                .Where(candidate => candidate.IsEligibleForMessaging())
                .OrderBy(candidate => candidate.Id)];

            if (eligibleProjects.Count == 0)
            {
                return new MessageSweepResult(ActiveCadence: false, JustPushed: false);
            }

            // Whether ANY legacy envelope from before idea 202383dc's M2 shipped has already landed
            // on the wire, under whichever project the old, single-project sweep physically wrote it
            // to (see the doc below on hasAlreadySentLegacyHistory's own use).
            hasAlreadySentLegacyHistory = await lookupSession.Query<MessageDetails>()
                .Where(message => message.FromNodeId == nodeId && message.ProjectId == Guid.Empty && message.SentAt != null)
                .AnyAsync(cancellationToken);
        }

        // The one project a still-pending message queued before idea 202383dc's M2 shipped (still
        // carrying Guid.Empty as its own ProjectId, SentAt still null) is adopted into, the first
        // time this sweep actually flushes it — in principle the lowest eligible project id
        // (LegacyMessageAdoption's own rule, the identical one the old, single-project sweep always
        // picked by), so nothing already queued before this change is lost. When no legacy envelope
        // has ever actually landed on the wire yet (hasAlreadySentLegacyHistory false — nothing
        // physically holds pre-M2 history anywhere), whichever eligible project's own flush is the
        // first to actually include one of those still-pending legacy envelopes in its batch claims
        // the adoption instead of that fixed choice: if the lowest-id project's own trust chain read
        // or genesis check keeps failing, pinning adoption to it forever would leave every legacy
        // message pending forever too, even though a healthier eligible project sits right behind it
        // in the loop (independent pre-PR review, cycle 1, both lenses, medium — "the old sweep
        // flushed without needing either"), and redirecting costs nothing since there is no existing
        // ref content anywhere else it could ever collide with or gap against.
        //
        // But once even one legacy envelope HAS already landed — physically, permanently, in
        // whatever project's ref the old sweep used — that project is the only one this backlog may
        // ever adopt into: the still-pending envelopes share that same node-wide, pre-M2 seq space
        // (idea 202383dc, M1a's own global-per-node counter, before M2 ever scoped it per project),
        // so flushing them through a DIFFERENT project would leave that different project's own ref
        // permanently missing every seq below the batch's lowest one — an unfillable gap
        // GitLedgerMessageTransport.ReadSinceAsync's own gap-stop rule stalls every reader on forever
        // — while the project that actually holds the earlier history keeps no record it was ever
        // reserved, so its own next NextSeqAsync-allocated send silently reuses and overwrites one of
        // those already-landed paths instead (independent pre-PR review, cycle 6, conformance and
        // adversarial lenses, medium and high). No fallback can make that split safe, so this case
        // never redirects: adoption stays pinned to the lowest-id eligible project, the one the old
        // sweep actually used, even on a tick where that project's own trust chain read or genesis
        // check fails — the backlog simply stays pending and is retried next sweep, the same as any
        // other flush failure, rather than risking either an overwrite or a permanent gap.
        Guid lowestEligibleProjectId = eligibleProjects[0].Id;
        bool legacyAlreadyClaimedThisTick = false;

        bool anyJustPushed = false;
        bool anyAnswerInProgress = false;
        foreach (ProjectDetails project in eligibleProjects)
        {
            TrustChain trustChain;
            try
            {
                trustChain = await chainReader.ComputeAsync(project.RepositoryPath, cancellationToken);
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception, "Computing the trust chain failed for project {ProjectId}; this project's sweep "
                    + "is skipped this tick and retried next sweep", project.Id);
                continue;
            }

            // Handed to auto-pr-review in process, so its mint rank never costs a fetch of its own.
            enrolledNodes?.Record(project.Id, trustChain, identity.OwnerRootFingerprint);

            // Once per process and project, for a node file that predates the GitHub declaration.
            if (githubDeclaration is not null)
            {
                await githubDeclaration.RunOnceAsync(project, identity, cancellationToken);
            }

            // Every tick, self-healing, for a root whose fleet has a node with no counting
            // successor record yet (idea 6be68ee2) — off the trust chain this tick already computed.
            if (successorBackfill is not null)
            {
                await successorBackfill.ReconcileAsync(project, identity, trustChain, cancellationToken);
            }

            (TrustChain chainWithRefIntegrity, IReadOnlyList<string> unresolvedRefNames) =
                await WithAppendOnlyExactRefIntegrityAsync(project, trustChain, cancellationToken);
            await PersistUnverifiedWritesAsync(project, chainWithRefIntegrity, unresolvedRefNames, now, cancellationToken);
            await PersistMemberLabelsAsync(project, trustChain, now, cancellationToken);
            await PersistRootRotationsAsync(project, trustChain, now, cancellationToken);
            await ReconcileRootVerificationAsync(project.Id, trustChain, now, cancellationToken);
            await ReconcileSuccessionStateAsync(project.Id, nodeId, identity.OwnerRootFingerprint, trustChain, now, cancellationToken);

            // The project's own generated wire key (idea 202383dc, M2; Brian's ruling 2026-09-17) —
            // never a local project id (differs per install for the identical shared project) and
            // never the genesis owner's own root fingerprint (two projects sharing one genesis owner
            // would share that too). Null either when this project's own ledger has never had a
            // member written into it (h9k project join never ran there) or when genesis predates
            // this piece and h9k project assign-key has not yet backfilled one: nothing meaningful to
            // flush or read as yet, so this project's sweep is skipped rather than stamping envelopes
            // with a key that would never match what any other node on the same repository
            // eventually computes.
            if (trustChain.ProjectKey is not { } projectKey)
            {
                logger.LogWarning(
                    "Project {ProjectId}'s own ledger has no key yet (h9k project join never ran there, or "
                    + "its genesis predates this piece and h9k project assign-key has not run); this "
                    + "project's sweep is skipped this tick and retried next sweep", project.Id);
                continue;
            }

            bool adoptUnassigned = !legacyAlreadyClaimedThisTick
                && (!hasAlreadySentLegacyHistory || project.Id == lowestEligibleProjectId);
            legacyAlreadyClaimedThisTick = true;

            // idea 202383dc, M2a: queues this project's own pending replicated events as ordinary
            // "events"-kind mail, in its own session, before the flush below — so the same tick's
            // FlushAsync call lands them in the identical commit as any other pending mail this
            // project has queued.
            await QueueReplicatedEventsAsync(project, nodeId, identity, now, cancellationToken);

            FlushOutcome firstFlush = await FlushAsync(project, nodeId, identity, projectKey, adoptUnassigned, cancellationToken);
            anyJustPushed |= firstFlush == FlushOutcome.Pushed;

            bool answerInProgress = await ProbeAndReadAsync(project, nodeId, identity, trustChain, now, cancellationToken);

            // Whatever the read queued (a catch-up answer, a gap-fill or bootstrap ask) leaves before
            // the sweep moves on rather than waiting a whole round. Skipped after a failed push: that
            // batch is still pending, so a second try would only double the failed pushes in an outage.
            FlushOutcome secondFlush = firstFlush == FlushOutcome.Failed
                ? FlushOutcome.Failed
                : await FlushAsync(project, nodeId, identity, projectKey, adoptUnassigned, cancellationToken);
            anyJustPushed |= secondFlush == FlushOutcome.Pushed;

            // An answer left in progress continues next round at once, unless this project's push
            // failed: hurrying more slices into a push that is failing only grows the backlog.
            anyAnswerInProgress |= answerInProgress && secondFlush != FlushOutcome.Failed;

            await SquashAsync(project, nodeId, identity, projectKey, now, cancellationToken);
        }

        await using IDocumentSession finalSession = store.LightweightSession();
        IReadOnlyList<Guid> eligibleProjectIds = [.. eligibleProjects.Select(project => project.Id)];
        bool hasUnflushedOrUnread = await HasUnflushedOrUnreadAsync(finalSession, nodeId, eligibleProjectIds, cancellationToken);
        bool hasActiveRun = await HasActiveRunAsync(finalSession, nodeId, cancellationToken);
        bool activeCadence = ComputeActiveCadence(hasUnflushedOrUnread, hasActiveRun);
        return new MessageSweepResult(activeCadence, anyJustPushed, anyAnswerInProgress);
    }

    private enum FlushOutcome
    {
        NothingPending,
        Pushed,
        Failed,
    }

    /// <summary>Stamps the clock reading taken as it makes the flush call as each pushed message's
    /// <c>SentAt</c>, not the round's start, so squash retention measures from when the push happened.</summary>
    private async Task<FlushOutcome> FlushAsync(
        ProjectDetails project, Guid nodeId, MessageNodeIdentity identity, string projectKey, bool adoptUnassigned,
        CancellationToken cancellationToken)
    {
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            await using IDocumentSession session = store.LightweightSession();
            MessageFlushResult flush = await outbox.FlushAsync(
                session, project.RepositoryPath, nodeId, project.Id, projectKey, adoptUnassigned, identity.Committer,
                identity.SigningKey, now, cancellationToken);

            // Only reached once this exact flush call is known to have actually succeeded AND
            // actually adopted something — a chain read that succeeded but a push that then failed
            // must never pin this project as the permanent legacy adopter
            // (LegacyMessageAdoption.AssignAsync's own doc), and neither must a flush that succeeded
            // but never touched a still-Guid.Empty envelope at all: an eligible project with nothing
            // pending but its own, already-project-scoped mail still reaches this line with
            // adoptUnassigned true on whichever tick it happens to flush first, and pinning it as
            // the legacy adopter would permanently misdirect NextSeqAsync's and ReadFromAsync's own
            // legacy fold onto a project that never actually held any legacy content — nothing ties
            // that choice to the repository that physically holds this node's already-sent legacy
            // envelopes, which is what MessageFlushResult.AdoptedLegacyBacklog guards against
            // (independent pre-PR review, cycle 4, adversarial lens, high). An already-sent legacy
            // envelope (SentAt already set before this flush ever ran) is never in this batch either
            // way — pending only ever holds SentAt-null rows — so this correctly leaves the static
            // lowest-id guess standing for that history instead of handing it to whichever healthy
            // project happened to flush its own unrelated mail first, which is what the old
            // unconditional-on-adoptUnassigned check let happen.
            if (flush.AdoptedLegacyBacklog)
            {
                await LegacyMessageAdoption.AssignAsync(session, project.Id, now, cancellationToken);
                await session.SaveChangesAsync(cancellationToken);
            }

            return flush.EnvelopesFlushed > 0
                ? FlushOutcome.Pushed
                : FlushOutcome.NothingPending;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Message flush failed for project {ProjectId}; will retry next sweep", project.Id);
            return FlushOutcome.Failed;
        }
    }

    /// <summary>Probes and reads the project's moved senders, returning true when a peer's catch-up
    /// answer stopped at its per-round page limit and continues next round.</summary>
    private async Task<bool> ProbeAndReadAsync(
        ProjectDetails project, Guid nodeId, MessageNodeIdentity identity, TrustChain trustChain, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<MessageOutboxTip> tips;
        try
        {
            tips = await transport.ProbeAsync(project.RepositoryPath, cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Message probe failed for project {ProjectId}; will retry next sweep", project.Id);
            return false;
        }

        // Snapshotted before this tick's own peer reads apply anything below: AdvanceCatchUpAsync's
        // bootstrap check reads this back at the END of this method, and on an active project's very
        // first sweep the read loop below applies every peer's outbox within MessageRetention before
        // that check would otherwise run — reading "has local history" only then always found some
        // (whatever the retention window just supplied), so the bootstrap request that exists
        // precisely for "no local history at all" never fired, and this node silently kept only the
        // retention window's own history forever (independent pre-PR review, cycle 1, adversarial
        // lens, high).
        bool hasAnyLocalHistoryBeforeThisTick = true;
        try
        {
            hasAnyLocalHistoryBeforeThisTick = await HasAnyLocalHistoryAsync(project.Id, cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception, "Checking for existing local history failed for project {ProjectId}; bootstrap check "
                + "deferred to next sweep", project.Id);
        }

        IReadOnlyList<MessageOutboxTip> toRead = SendersToRead(tips, nodeId, project.RepositoryPath, _lastKnownTips);
        if (toRead.Count == 0)
        {
            // Still worth a look even when nothing moved: a candidate cascade's own per-candidate
            // timeout (idea 202383dc, M2b) elapses on the wall clock, never on some other sender's
            // outbox moving, so it must be checked every tick regardless.
            await AdvanceCatchUpAsync(
                project, nodeId, identity, trustChain, tips, movedThisTick: [], hasAnyLocalHistoryBeforeThisTick, now,
                cancellationToken);
            return false;
        }

        bool appliedReplicatedEvents = false;
        bool anyAnswerInProgress = false;
        foreach (MessageOutboxTip tip in toRead)
        {
            // Never recorded below on either read coming back not-vouched, stalled, ignored, or
            // thrown: none of those actually finished looking at the sender's content, so caching
            // the tip here would make this sweep skip the sender on every later tick until it
            // pushes again or this process restarts, even though a plain re-read next sweep would
            // succeed — the sender joining the project after already sending, or a transient git
            // failure, are both read.StalledAtSeq's own doc promises a retry for (independent
            // pre-PR review, cycle 1, both lenses). The two reads below share this one flag rather
            // than each caching independently: caching after the notes read alone, before the
            // events read even runs, previously meant a notes success followed by an events
            // failure cached the tip anyway — leaving that sender's events batch stalled until it
            // pushed again, in spite of the warning below actually promising a retry next sweep
            // (independent pre-PR review, cycle 1, adversarial lens).
            bool notesReadComplete = false;

            try
            {
                // Its own session per sender: MessageInbox.ReadFromAsync is only self-contained
                // (calls its own SaveChangesAsync) on the path that reaches the end of its own
                // method — a mid-loop failure (a dropped connection between two envelopes in the
                // same read) can leave earlier-in-that-call appends still pending, unsaved, on
                // whatever session it was handed. Sharing one session across every sender in this
                // loop would let a LATER sender's own successful SaveChangesAsync silently flush
                // that stale partial state alongside its own — a sender this sweep just logged as
                // failed would still land some of its envelopes. A session scoped to one sender's
                // own read call means a failure here throws its session away, pending appends and
                // all, and costs this sender nothing but a retry next sweep.
                await using IDocumentSession session = store.LightweightSession();
                MessageInboxSweepResult read = await inbox.ReadFromAsync(
                    session, project.RepositoryPath, tip.SenderNodeId, project.Id, nodeId, identity.OwnerRootFingerprint,
                    now, trustChain: trustChain, cancellationToken: cancellationToken);

                notesReadComplete = read is { SenderNotVouched: false, StalledAtSeq: null };
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception, "Reading sender {SenderNodeId}'s outbox failed for project {ProjectId}; will retry next sweep",
                    tip.SenderNodeId, project.Id);
            }

            // idea 202383dc, M2a: a second, independent read of the identical outbox ref, looking
            // only at events-kind envelopes, in its own session for the identical reason the notes
            // read above uses one — never folded into MessageInbox.ReadFromAsync itself, so this
            // never risks that class's own delicate, heavily-tested flow.
            bool eventsReadComplete = false;
            try
            {
                await using IDocumentSession eventsSession = store.LightweightSession();
                EventReplicationReadResult read = await eventInbox.ReadFromAsync(
                    eventsSession, project.RepositoryPath, tip.SenderNodeId, project.Id, nodeId, identity.OwnerRootFingerprint,
                    now, trustChain, cancellationToken);

                eventsReadComplete = !read.SenderIgnored;
                appliedReplicatedEvents |= read.EventsApplied > 0;

                if (read.StalledAtSeq is not null)
                {
                    // idea 202383dc, M2b, task 9408d525: this sender's own outbox has content past
                    // a numeric gap this read could not reach at all — a squash on the sender's own
                    // side, or a lost push, may have aged the missing envelopes out of its ref
                    // entirely. The stalled sender itself is deliberately never passed as the
                    // voucher tier here: any answer it queues still rides its OWN outbox ref, behind
                    // the identical permanent hole this read just failed to cross, so asking it to
                    // fill its own gap can never actually help — this node has no tracked "who
                    // vouched me in" relationship to supply a real voucher instead, so ranked
                    // candidates fall straight to owner-role members, then any other member, most
                    // recently moved outbox first within a rank (a sender in this tick's own toRead
                    // — a tip that actually moved since the last probe — ranks ahead of one that
                    // did not; recency finer than "moved this tick or not" is not tracked today,
                    // independent pre-PR review, cycle 1, conformance lens, medium); the stalled
                    // sender still appears in the "any member" tier rather than being excluded
                    // outright, since a truly transient stall (not yet pushed, rather than genuinely
                    // lost) does resolve if asked again.
                    IReadOnlyList<Guid> knownNodeIds = OrderByRecency(tips, toRead);
                    IReadOnlyList<Guid> candidates = EventCatchUpCoordinator.RankCandidates(
                        knownNodeIds, nodeId, voucherNodeId: null, trustChain);
                    await using IDocumentSession catchUpSession = store.LightweightSession();
                    await eventCatchUpCoordinator.RequestGapFillAsync(
                        catchUpSession, project.Id, tip.SenderNodeId, nodeId, identity.OwnerRootFingerprint,
                        candidates, options.Value.EventCatchUpRequestTimeout, now, cancellationToken);
                }
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception, "Reading sender {SenderNodeId}'s replicated events failed for project {ProjectId}; "
                    + "will retry next sweep", tip.SenderNodeId, project.Id);
            }

            // Shares the identical "only ever caches on a read that actually finished looking" rule
            // the notes and events reads above already apply, for the identical reason: a read that
            // threw never actually inspected this sender's catch-up envelopes, so caching the tip
            // here would skip re-reading them until the sender pushes again — silently stranding an
            // outstanding events-request this node was addressed by (independent pre-PR review,
            // cycle 1, conformance lens, medium).
            // A request whose answer stopped at its per-round page limit is not finished either: the
            // tip stays unrecorded so the next round reads this sender again, even though it pushed
            // nothing, and the answer continues from its recorded progress.
            bool catchUpReadComplete = false;
            try
            {
                await using IDocumentSession catchUpSession = store.LightweightSession();
                EventCatchUpInboxReadResult read = await eventCatchUpInbox.ReadFromAsync(
                    catchUpSession, project.RepositoryPath, tip.SenderNodeId, project.Id, nodeId,
                    identity.OwnerRootFingerprint, now, trustChain, cancellationToken);
                catchUpReadComplete = !read.AnswerInProgress;
                anyAnswerInProgress |= read.AnswerInProgress;
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception, "Reading sender {SenderNodeId}'s catch-up requests failed for project {ProjectId}; "
                    + "will retry next sweep", tip.SenderNodeId, project.Id);
            }

            if (notesReadComplete && eventsReadComplete && catchUpReadComplete)
            {
                _lastKnownTips[(project.RepositoryPath, tip.SenderNodeId)] = tip.Tip;
            }
        }

        // Right after a read that applied events rather than waiting for the auto-pr-review sweep's
        // own interval: a peer's twin of a review task this node already holds arrives in exactly
        // such a read, and the abandon should land within seconds of it, not minutes.
        if (appliedReplicatedEvents && duplicateConvergence is not null)
        {
            try
            {
                await duplicateConvergence.ConvergeAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(
                    exception, "Duplicate review convergence after replicated events failed for project {ProjectId}; "
                    + "the auto-pr-review sweep runs it again", project.Id);
            }
        }

        await AdvanceCatchUpAsync(
            project, nodeId, identity, trustChain, tips, toRead, hasAnyLocalHistoryBeforeThisTick, now, cancellationToken);
        return anyAnswerInProgress;
    }

    /// <summary>Whether this project shows any applied history at all — no replicated event ever
    /// landed, and this node has produced no Task or Idea of its own either — the "brand-new node"
    /// gate <see cref="AdvanceCatchUpAsync"/>'s own bootstrap check reads. Must be read BEFORE this
    /// tick's own peer reads apply anything (<see cref="ProbeAndReadAsync"/>'s own doc explains why):
    /// this query alone is what a mid-tick read would otherwise see already answered.</summary>
    private async Task<bool> HasAnyLocalHistoryAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using IDocumentSession session = store.LightweightSession();
        return await session.Query<ReplicatedEventRecord>()
                .Where(record => record.ProjectId == projectId && record.Applied).AnyAsync(cancellationToken)
            || await session.Query<TaskListItem>().Where(task => task.ProjectId == projectId).AnyAsync(cancellationToken)
            || await session.Query<IdeaDetails>().Where(idea => idea.ProjectId == projectId).AnyAsync(cancellationToken);
    }

    /// <summary>
    /// A brand-new node's own bootstrap (idea 202383dc, M2b: "a brand-new node requests everything
    /// and bootstraps its project from the answer"), started once this project showed no applied
    /// history at all as of the START of this tick (<paramref name="hasAnyLocalHistoryBeforeThisTick"/>,
    /// <see cref="HasAnyLocalHistoryAsync"/>'s own snapshot) — no replicated event ever landed, and
    /// this node has produced no Task of its own either — and cascades every outstanding catch-up
    /// request past its per-candidate timeout to the next ranked candidate.
    /// <para>
    /// Also where this node's own fleet reconcile is triggered (task 252bc5cf): one ask per fleet
    /// sibling with no reconcile record for this project yet, plus the one automatic re-ask and the
    /// stall mark, all through <see cref="EventCatchUpCoordinator.RequestFleetReconcilesAsync"/>.
    /// One sweep-time rule rather than three triggers, because none of the three arrivals it has to
    /// cover has an event of its own to fire off: a node newly vouched into the fleet, a project
    /// registered on a fleet node later, and a project's very first replication switch-on, which is
    /// recorded per node (<c>NodeAggregate.ReplicationSwitchOnSequence</c>) rather than per project.
    /// Unlike the bootstrap above it does not read probed tips at all — the fleet comes from this
    /// project's own ledger, and a sibling that has never pushed an outbox here is exactly the one
    /// most likely to be missing history.
    /// </para>
    /// </summary>
    private async Task AdvanceCatchUpAsync(
        ProjectDetails project, Guid nodeId, MessageNodeIdentity identity, TrustChain trustChain,
        IReadOnlyList<MessageOutboxTip> tips, IReadOnlyList<MessageOutboxTip> movedThisTick,
        bool hasAnyLocalHistoryBeforeThisTick, DateTimeOffset now, CancellationToken cancellationToken)
    {
        IReadOnlyList<Guid> knownNodeIds = OrderByRecency(tips, movedThisTick);
        if (knownNodeIds.Count > 0 && !hasAnyLocalHistoryBeforeThisTick)
        {
            try
            {
                await using IDocumentSession bootstrapCheckSession = store.LightweightSession();
                // The joining node's own invite-minting owner, when this node was actually invited
                // in rather than establishing genesis itself — the voucher tier RankCandidates
                // already implements but which is otherwise unreachable in production, since a
                // brand-new node is brand-new precisely because it just joined on someone's invite
                // (independent pre-PR review, cycle 1, conformance lens, medium).
                NodeDetails? nodeDetails = await bootstrapCheckSession.LoadAsync<NodeDetails>(nodeId, cancellationToken);
                Guid? voucherNodeId = ResolveVoucherNodeId(nodeDetails, trustChain);
                IReadOnlyList<Guid> candidates = EventCatchUpCoordinator.RankCandidates(
                    knownNodeIds, nodeId, voucherNodeId, trustChain);
                await eventCatchUpCoordinator.RequestBootstrapAsync(
                    bootstrapCheckSession, project.Id, nodeId, identity.OwnerRootFingerprint, candidates,
                    options.Value.EventCatchUpRequestTimeout, now, cancellationToken);
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception, "Checking for a brand-new bootstrap failed for project {ProjectId}; will retry next sweep",
                    project.Id);
            }
        }

        try
        {
            await using IDocumentSession reconcileSession = store.LightweightSession();
            await EventCatchUpCoordinator.RequestFleetReconcilesAsync(
                reconcileSession, project.Id, nodeId, identity.OwnerRootFingerprint, trustChain,
                options.Value.MessageRetention, now, cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception, "Reconciling this owner's fleet failed for project {ProjectId}; will retry next sweep",
                project.Id);
        }

        try
        {
            await using IDocumentSession timeoutSession = store.LightweightSession();
            await eventCatchUpCoordinator.AdvanceOverdueRequestsAsync(
                timeoutSession, project.Id, nodeId, identity.OwnerRootFingerprint, options.Value.EventCatchUpRequestTimeout,
                now, cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception, "Advancing overdue catch-up requests failed for project {ProjectId}; will retry next sweep",
                project.Id);
        }

        // The held-tail ask: a stream this node holds only the post-switch-on tail of, whose own
        // genesis never arrived, completes on its own rather than waiting for a human to notice the
        // task missing from the board and run h9k task pull for work the fleet already holds. Run
        // after the reads above rather than before them, so a genesis that arrived THIS tick has
        // already replayed its held tail and deleted the records — a stream the ordinary flow just
        // fixed is never asked about at all.
        //
        // Its own session, the same per-concern isolation every other block in this method uses.
        try
        {
            await using IDocumentSession heldTailSession = store.LightweightSession();
            HeldTailSweepResult heldTail = await eventCatchUpCoordinator.RequestHeldTailStreamsAsync(
                heldTailSession, project.Id, nodeId, identity.OwnerRootFingerprint, DaemonVersion.Current,
                HeldTailSettleWindow(options.Value), options.Value.EventCatchUpRequestTimeout,
                EventCatchUpCoordinator.MaxHeldTailAsksPerSweep, now, cancellationToken);

            // A held record whose own stream already exists here is waiting on nothing but the
            // replay a failed read never got to — asking the fleet for a stream this node already
            // holds would answer a question nobody has. Replayed here, one stream at a time, so a
            // failure on one leaves the rest to the next sweep rather than to nothing.
            foreach (Guid streamId in heldTail.StreamsToReplay)
            {
                try
                {
                    int replayed = await eventInbox.ReplayHeldTailAsync(
                        heldTailSession, project.Id, streamId, nodeId, identity.OwnerRootFingerprint, now, trustChain,
                        cancellationToken);
                    logger.LogInformation(
                        "Replayed {Replayed} held record(s) for stream {StreamId} in project {ProjectId}, whose "
                        + "own local stream already exists — the genesis was never what they were waiting on",
                        replayed, streamId, project.Id);
                }
                catch (Exception exception)
                {
                    // Whatever this stream staged and never committed is dropped before the next
                    // one runs: the session is shared across the loop, and a half-staged append
                    // left pending would otherwise ride the NEXT stream's own save into the store,
                    // out of order and unaccounted for.
                    heldTailSession.EjectAllPendingChanges();
                    logger.LogWarning(
                        exception,
                        "Replaying the held tail of stream {StreamId} in project {ProjectId} failed; will retry "
                        + "next sweep", streamId, project.Id);
                }
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception, "Asking for held-tail streams failed for project {ProjectId}; will retry next sweep",
                project.Id);
        }
    }

    /// <summary>
    /// How long a held record must have sat before its stream earns an ask: one sweep interval,
    /// read off the idle cadence's own ceiling (<see cref="DaemonOptions.MessageIdlePollMaxSeconds"/>)
    /// because that is the longest this sweep ever waits between ticks, so a hold that outlives it
    /// is a hold at least one full sweep failed to resolve. The ceiling rather than the active
    /// cadence or the minimum, deliberately: erring long costs one extra sweep of patience before
    /// a stream nobody is completing gets asked about, and erring short asks the project for
    /// history it is in the middle of sending — which is the bootstrap case, where hundreds of
    /// tails are held for seconds at a time while their own genesis events are still in flight.
    /// </summary>
    private static TimeSpan HeldTailSettleWindow(DaemonOptions options) =>
        TimeSpan.FromSeconds(Math.Max(options.MessageIdlePollMaxSeconds, 1));

    private async Task QueueReplicatedEventsAsync(
        ProjectDetails project, Guid nodeId, MessageNodeIdentity identity, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            await using IDocumentSession session = store.LightweightSession();
            await eventOutbox.QueuePendingAsync(
                session, nodeId, project.Id, identity.OwnerRootFingerprint, now, cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception, "Queuing replicated events failed for project {ProjectId}; will retry next sweep", project.Id);
        }
    }

    /// <summary>How stale <see cref="UnverifiedLedgerWriteAggregate.LastSeenAt"/> is allowed to get
    /// before an otherwise-unchanged sighting still refreshes it — long enough that a project with
    /// one standing bad write appends on the order of tens of events a year, not thousands a day,
    /// while <c>h9k status</c> still shows a recent-enough "last seen" for an operator to trust it
    /// reflects the current sweep, not a stale one from hours ago.</summary>
    private static readonly TimeSpan UnverifiedWriteRefreshAge = TimeSpan.FromHours(1);

    /// <summary>
    /// Checks every registered append-only <see cref="LedgerRefKind.Exact"/> ref
    /// (<see cref="LedgerRefRegistry.AppendOnlyExactRefs"/>) once this tick, through the identical
    /// <see cref="LedgerAppendOnlyRefFetcher"/> every ledger read and write already runs, and folds
    /// any refusal it finds into <paramref name="trustChain"/>'s own <see cref="TrustChain.UnverifiedWrites"/>
    /// (idea 6be68ee2, trust finding 8). <c>owners/*</c> and <c>nodes/*</c> are prefix-shaped and
    /// already get this check every tick as part of <see cref="ILedgerChainReader.ComputeAsync"/>
    /// itself; this is what gives the tip-read-only refs (records, prompt-addenda, run-skill) and
    /// members the identical standing coverage, since nothing else here reads those first three on
    /// every tick the way a message read or a trust-chain replay reads the rest — without this, a
    /// <see cref="GitLedger"/> or <see cref="GitLedgerCommitReader"/> refusal on one of them would
    /// never reach <c>h9k status</c> at all. Best-effort per ref, the same as
    /// every other per-project step in this sweep: a failure checking one ref is logged and retried
    /// next tick, and never blocks the rest — and, critically, never itself resolves a standing
    /// refusal this tick simply failed to re-observe: <see cref="UnresolvedRefNames"/> names every ref
    /// this tick could not check at all, so <see cref="PersistUnverifiedWritesAsync"/> can tell "this
    /// tick observed the ref was fine" apart from "this tick never actually looked" (independent
    /// pre-PR review, cycle 1, adversarial lens, medium — a failed check used to fall out of the
    /// returned chain exactly like a genuinely resolved ref, so a transient blip here appended a
    /// false <c>UnverifiedLedgerWriteResolved</c> for a rewind that was still standing).
    /// </summary>
    private async Task<(TrustChain Chain, IReadOnlyList<string> UnresolvedRefNames)> WithAppendOnlyExactRefIntegrityAsync(
        ProjectDetails project, TrustChain trustChain, CancellationToken cancellationToken)
    {
        List<UnverifiedLedgerWrite> extraRefusals = [];
        List<string> unresolvedRefNames = [];
        foreach (LedgerRefEntry entry in LedgerRefRegistry.AppendOnlyExactRefs)
        {
            try
            {
                LedgerAppendOnlyFetchResult result = await LedgerAppendOnlyRefFetcher.FetchAsync(
                    runner, project.RepositoryPath, entry.RefspecSource, cancellationToken);
                if (result.WasRefused)
                {
                    extraRefusals.Add(new UnverifiedLedgerWrite("ref", entry.RefspecSource, string.Empty, result.RefusalReason!));
                }
            }
            catch (Exception exception)
            {
                unresolvedRefNames.Add(entry.RefspecSource);
                logger.LogWarning(
                    exception, "Checking {RefName} for an append-only integrity refusal failed for project "
                    + "{ProjectId}; will retry next sweep", entry.RefspecSource, project.Id);
            }
        }

        TrustChain chain = extraRefusals.Count == 0
            ? trustChain
            : trustChain with { UnverifiedWrites = [.. trustChain.UnverifiedWrites, .. extraRefusals] };
        return (chain, unresolvedRefNames);
    }

    /// <summary>
    /// Persists every writer this sweep's own trust chain read found it could not verify
    /// (<see cref="TrustChain.UnverifiedWrites"/>) as a standing, per-project record
    /// (<see cref="UnverifiedLedgerWriteDetails"/>) — the acceptance criterion "the writer is
    /// named in h9k status" (idea 202383dc, T1 criterion 3) is settled by that pane reading this
    /// record, never by a live ledger walk from h9k status itself.
    /// <para>
    /// Folded by <see cref="UnverifiedLedgerWriteStreamId.For"/> into one standing fact per
    /// (kind, identifier, root) rather than one row per sweep tick that observed it, two ways:
    /// first, <paramref name="trustChain"/> itself can name the identical writer more than once in
    /// a single tick (a revoked node pushing a correction over its own earlier bad commit, say),
    /// collapsed here to the last-observed one <em>before</em> the store is ever touched — an
    /// earlier version called <c>AggregateStreamAsync</c> then <c>StartStream</c> per element with
    /// no such de-duplication, so two entries sharing a stream id in the same tick called
    /// <c>StartStream</c> twice for the same id in one session and <c>SaveChangesAsync</c> failed
    /// the whole batch, silently dropping every writer that tick was supposed to persist, including
    /// the distinct ones (independent pre-PR review, cycle 1, adversarial lens, medium). Second,
    /// nothing is appended at all when the sighting has not meaningfully changed — the offending
    /// ledger commit never goes away on its own, so a project with one bad write would otherwise
    /// grow this stream by one identical event every tick, forever, with <c>AggregateStreamAsync</c>
    /// replaying the whole thing again on every single one of them (independent pre-PR review,
    /// cycle 1, both lenses, medium). A changed <c>Reason</c> (a different offending commit now)
    /// or a <c>LastSeenAt</c> older than <see cref="UnverifiedWriteRefreshAge"/> still refreshes it.
    /// </para>
    /// <para>
    /// Also the only place a standing record ever clears: a writer this project has a live,
    /// unresolved record for but that this sweep's own trust chain read no longer names among
    /// <see cref="TrustChain.UnverifiedWrites"/> gets a <see cref="UnverifiedLedgerWriteResolved"/>
    /// appended to its own stream, the identical "cleared on the read that stops naming it" rule
    /// the envelope half of this same criterion already applies
    /// (<see cref="Hall9k.Domain.Features.Message.InboxSenderVouched"/>) — without this, a resolved
    /// writer (the offending node re-vouched, or a later commit correcting the bad write) would
    /// stay in <c>h9k status</c> forever with no way to clear (independent pre-PR review, cycle 3,
    /// conformance lens, medium). <paramref name="unresolvedRefNames"/> is the exact-ref sweep's own
    /// list of refs it could not check at all this tick: a standing record for one of those never
    /// clears here either, since "not observed among this tick's writes" only ever means "resolved"
    /// when this tick actually looked (independent pre-PR review, cycle 1, adversarial lens, medium).
    /// </para>
    /// </summary>
    private async Task PersistUnverifiedWritesAsync(
        ProjectDetails project, TrustChain trustChain, IReadOnlyList<string> unresolvedRefNames, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        Dictionary<Guid, UnverifiedLedgerWrite> distinctWrites = [];
        foreach (UnverifiedLedgerWrite write in trustChain.UnverifiedWrites)
        {
            Guid streamId = UnverifiedLedgerWriteStreamId.For(project.Id, write.Kind, write.Identifier, write.RootFingerprint);
            distinctWrites[streamId] = write;
        }

        HashSet<Guid> unresolvedStreamIds = [.. unresolvedRefNames.Select(
            refName => UnverifiedLedgerWriteStreamId.For(project.Id, "ref", refName, string.Empty))];

        try
        {
            await using IDocumentSession session = store.LightweightSession();

            IReadOnlyList<UnverifiedLedgerWriteDetails> standing = await session.Query<UnverifiedLedgerWriteDetails>()
                .Where(details => details.ProjectId == project.Id && !details.Resolved)
                .ToListAsync(cancellationToken);
            foreach (UnverifiedLedgerWriteDetails record in standing)
            {
                if (!distinctWrites.ContainsKey(record.Id) && !unresolvedStreamIds.Contains(record.Id))
                {
                    session.Events.Append(record.Id, UnverifiedLedgerWriteDecider.Resolve(now));
                }
            }

            foreach ((Guid streamId, UnverifiedLedgerWrite write) in distinctWrites)
            {
                UnverifiedLedgerWriteAggregate? existing = await session.Events
                    .AggregateStreamAsync<UnverifiedLedgerWriteAggregate>(streamId, token: cancellationToken);
                if (existing is not null
                    && !existing.Resolved
                    && existing.Reason == write.Reason
                    && now - existing.LastSeenAt < UnverifiedWriteRefreshAge)
                {
                    continue;
                }

                UnverifiedLedgerWriteObserved observed = UnverifiedLedgerWriteDecider.Observe(
                    project.Id, write.Kind, write.Identifier, write.RootFingerprint, write.Reason, now);
                if (existing is null)
                {
                    session.Events.StartStream<UnverifiedLedgerWriteAggregate>(streamId, observed);
                }
                else
                {
                    session.Events.Append(streamId, observed);
                }
            }

            await session.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception, "Persisting this sweep's unverifiable ledger writers failed for project {ProjectId}; "
                + "will retry next sweep", project.Id);
        }
    }

    /// <summary>
    /// Persists this project's own current trust-chain labels (task b7d8222e) — every registered
    /// project, including one whose own project key is not assigned yet, since this runs before the
    /// no-project-key skip a few lines up in <see cref="SweepOnceAsync"/>. One label per current
    /// project member: their root fingerprint, their current fleet's node ids (a revoked node
    /// already excluded by <c>TrustedOwner.FleetNodeIds</c>), their newest display name
    /// (<see cref="TrustChain.DisplayNameOf"/>), and the login of their newest declared account
    /// (<see cref="TrustChain.NewestDeclaredAccountOf"/>). Appended only when this sweep's own
    /// labels differ from what the stream already holds (<see cref="ProjectMemberLabelsDecider.Observe"/>),
    /// so a project with a settled team appends nothing tick after tick.
    /// </summary>
    private async Task PersistMemberLabelsAsync(
        ProjectDetails project, TrustChain trustChain, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<ProjectMemberLabel> labels = BuildMemberLabels(trustChain);

            await using IDocumentSession session = store.LightweightSession();
            ProjectMemberLabels? existing = await session.LoadAsync<ProjectMemberLabels>(project.Id, cancellationToken);
            if (ProjectMemberLabelsDecider.Observe(existing, project.Id, labels, now) is not { } observed)
            {
                return;
            }

            // Always an append, never a StartStream: this rides the project's own existing
            // aggregate stream (started at genesis by ProjectRegistered), the identical shape
            // ProjectGitHubAccessMirror already uses for ProjectGitHubCollaboratorsObserved — a
            // registered project's own stream always already exists by the time this runs.
            session.Events.Append(project.Id, observed);
            await session.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception, "Persisting this sweep's member labels failed for project {ProjectId}; will retry "
                + "next sweep", project.Id);
        }
    }

    /// <summary>
    /// This project's own current member labels, one per current project member, built from the
    /// trust chain alone (task b7d8222e) — pure and side-effect-free, the same reason
    /// <see cref="SendersToRead"/> is its own static method: unit-testable without a document
    /// store. Sorted by root fingerprint (and each member's own fleet by node id) so two builds off
    /// an identical chain compare equal regardless of the ledger's own iteration order.
    /// </summary>
    internal static IReadOnlyList<ProjectMemberLabel> BuildMemberLabels(TrustChain trustChain) =>
        [.. trustChain.Members
            .Select(member => new ProjectMemberLabel(
                member.RootFingerprint,
                trustChain.OwnerChains.TryGetValue(member.RootFingerprint, out TrustedOwner? owner)
                    ? [.. owner.FleetNodeIds().Order()]
                    : [],
                trustChain.DisplayNameOf(member.RootFingerprint),
                trustChain.NewestDeclaredAccountOf(member.RootFingerprint)?.Login))
            .OrderBy(label => label.RootFingerprint, StringComparer.Ordinal)];

    /// <summary>
    /// Persists this project's own root-key rotations (idea 6be68ee2, PR B of the succession
    /// chain), for every member root this project's trust chain currently knows about — never only
    /// this node's own owner, since a teammate's fleet rotating its own root key is exactly as loud
    /// as this owner's own (the journal's own finding 7: "every node reading that project's ledger,
    /// once it runs this version"). The identical "observed and resolved" shape
    /// <see cref="PersistUnverifiedWritesAsync"/> already uses for the sibling trust fact: a live
    /// rotation (a <see cref="LiveRootKey"/> whose <see cref="LiveRootKey.IntroducedByNodeId"/> is
    /// not K0's own null) gets a standing <see cref="RootRotationObserved"/> the first time this
    /// sweep sees it, and a standing, not-yet-revoked record whose own rotation no longer appears
    /// among this tick's live root keys — an earlier-ranked key voided it — gets
    /// <see cref="RootRotationRevoked"/>, naming whichever key is now the chain's own current top
    /// (null when that is the root's own K0).
    /// </summary>
    private async Task PersistRootRotationsAsync(
        ProjectDetails project, TrustChain trustChain, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            Dictionary<Guid, (string RootFingerprint, Guid PromotedNodeId)> live = [];
            foreach (ProjectMember member in trustChain.Members)
            {
                if (!trustChain.OwnerChains.TryGetValue(member.RootFingerprint, out TrustedOwner? owner))
                {
                    continue;
                }

                foreach (LiveRootKey rootKey in owner.RootKeys)
                {
                    if (rootKey.IntroducedByNodeId is not { } introducedBy || !Guid.TryParse(introducedBy, out Guid promotedNodeId))
                    {
                        continue;
                    }

                    Guid streamId = RootRotationStreamId.For(project.Id, member.RootFingerprint, promotedNodeId);
                    live[streamId] = (member.RootFingerprint, promotedNodeId);
                }
            }

            await using IDocumentSession session = store.LightweightSession();

            HashSet<string> currentMemberRoots = [.. trustChain.Members.Select(member => member.RootFingerprint)];
            IReadOnlyList<RootRotationDetails> standing = await session.Query<RootRotationDetails>()
                .Where(details => details.ProjectId == project.Id && !details.Revoked)
                .ToListAsync(cancellationToken);
            foreach (RootRotationDetails record in standing)
            {
                if (live.ContainsKey(record.Id))
                {
                    continue;
                }

                // A standing rotation missing from `live` for two entirely different reasons, only
                // one of which is an actual revocation: an earlier-ranked root key genuinely voided
                // it in the ledger (the case this event exists to report), or its own root simply
                // left this project's membership — `trustChain.OwnerChains` discovers every root
                // the ledger has ever seen regardless of membership, so that lookup alone cannot
                // tell the two apart, and the second case is nothing this project's own ledger ever
                // revoked (independent pre-PR review, cycle 1, both lenses). Reporting the second
                // shape as a revocation named `revokedByNodeId` — usually the very node this record
                // already names as promoted — pages every orchestrator window over an ordinary
                // membership change. Left standing instead: a member re-added later still reads its
                // own rotation as live, exactly as if nothing had happened.
                if (!currentMemberRoots.Contains(record.RootFingerprint))
                {
                    continue;
                }

                Guid? revokedByNodeId = trustChain.OwnerChains.TryGetValue(record.RootFingerprint, out TrustedOwner? owner)
                    && owner.RootKeys.Count > 0 && owner.RootKeys[^1].IntroducedByNodeId is { } currentTopNodeId
                    && Guid.TryParse(currentTopNodeId, out Guid parsed)
                        ? parsed
                        : null;
                session.Events.Append(
                    record.Id, RootRotationDecider.Revoke(project.Id, record.RootFingerprint, record.PromotedNodeId, revokedByNodeId, now));
            }

            HashSet<Guid> standingIds = [.. standing.Select(record => record.Id)];
            foreach ((Guid streamId, (string rootFingerprint, Guid promotedNodeId)) in live)
            {
                if (standingIds.Contains(streamId))
                {
                    continue;
                }

                RootRotationObserved observed = RootRotationDecider.Observe(project.Id, rootFingerprint, promotedNodeId, now);
                if (await session.Events.AggregateStreamAsync<RootRotationAggregate>(streamId, token: cancellationToken) is null)
                {
                    session.Events.StartStream<RootRotationAggregate>(streamId, observed);
                }
                else
                {
                    // A revoked rotation this tick's own live set has restored (a later
                    // re-promotion of the identical node, the same "re-vouch after a bad
                    // revocation" shape an ordinary fleet revoke already allows).
                    session.Events.Append(streamId, observed);
                }
            }

            await session.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception, "Persisting this sweep's root-key rotations failed for project {ProjectId}; will "
                + "retry next sweep", project.Id);
        }
    }

    /// <summary>
    /// Reconciles this node's own owner's <c>RootFingerprintVerified</c> from the trust chain this
    /// tick already computed for <paramref name="projectId"/> (task f53fecfd, criterion 4 — the gap
    /// draft f245371d found): the daemon's own message sweep is one of the two places this runs, the
    /// other being <c>h9k project join</c> itself, so an owner claimed with <c>--owner</c> and later
    /// vouched in by someone else on the ledger self-heals within one sweep interval rather than
    /// staying "claimed, unverified" in <c>h9k owner show</c> and <c>h9k status</c> forever.
    /// Best-effort, the same as every other per-project step in this sweep: a failure here is logged
    /// and retried next tick, never allowed to fail the sweep itself.
    /// </summary>
    private async Task ReconcileRootVerificationAsync(
        Guid projectId, TrustChain trustChain, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            await using IDocumentSession session = store.LightweightSession();
            OwnerAggregate? owner = await session.Events.AggregateStreamAsync<OwnerAggregate>(node.OwnerId, token: cancellationToken);
            NodeDetails? nodeDetails = await session.LoadAsync<NodeDetails>(node.NodeId, cancellationToken);
            if (owner is null || nodeDetails?.KeyFingerprint is not { } myFingerprint)
            {
                return;
            }

            if (OwnerRootVerificationReconciler.Reconcile(session, owner, myFingerprint, trustChain, now))
            {
                await session.SaveChangesAsync(cancellationToken);
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception, "Reconciling this owner's root verification failed for project {ProjectId}; will retry next sweep",
                projectId);
        }
    }

    /// <summary>
    /// Reconciles this node's own <see cref="Hall9k.Domain.Features.Trust.NodeSuccessionStateDetails"/>
    /// from the trust chain this tick already computed for <paramref name="projectId"/> —
    /// <c>h9k status</c> reads only this standing record, never a live ledger walk of its own
    /// (<see cref="NodeSuccessionStateReconciler"/>'s own doc). Best-effort, the same as every other
    /// per-project step in this sweep: a failure here is logged and retried next tick.
    /// </summary>
    private async Task ReconcileSuccessionStateAsync(
        Guid projectId, Guid nodeId, string ownerRootFingerprint, TrustChain trustChain, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!trustChain.OwnerChains.TryGetValue(ownerRootFingerprint, out TrustedOwner? owner))
            {
                return;
            }

            await using IDocumentSession session = store.LightweightSession();
            NodeSuccessionStateReconciler.Reconcile(session, nodeId, owner, now);

            // Idea 6be68ee2, PR B: this node's own per-project root-key status, so h9k status can
            // name "rotation missing in <project>" on the promoting node while an h9k owner promote
            // fan-out is still partial — this node's own key already lives in SOME project's copy
            // of the chain but not this one's. Keyed by project, unlike NodeSuccessionStateDetails
            // above (keyed by node id alone, last-project-wins), because the gap this exists to
            // surface is exactly a difference between projects.
            NodeDetails? nodeDetails = await session.LoadAsync<NodeDetails>(nodeId, cancellationToken);
            if (nodeDetails?.KeyFingerprint is { } myFingerprint)
            {
                session.Store(new NodeRootKeyProjectDetails
                {
                    Id = projectId,
                    NodeId = nodeId,
                    RootFingerprint = ownerRootFingerprint,
                    IsLiveRootKey = owner.IsLiveRootKey(myFingerprint),
                    UpdatedAt = now,
                });
            }

            await session.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception, "Reconciling this node's own succession state failed for project {ProjectId}; will retry next sweep",
                projectId);
        }
    }

    /// <summary>
    /// <see cref="EventCatchUpCoordinator.RankCandidates"/>'s own voucher tier, resolved from the
    /// invite-minting owner recorded on this node's own <see cref="NodeDetails.InviterOwnerRootFingerprint"/>
    /// (<c>ProjectJoinCommand</c>) to one of that owner's own current node ids, via the live trust
    /// chain — the only local source of "which node ids belong to this root" a receiver has, the
    /// identical source <see cref="EventCatchUpCoordinator"/>'s own <c>ResolveMemberRole</c> reads.
    /// Null when this node was never invited (it established its own genesis root), or when the
    /// inviting root is not a chain this project's own trust chain currently recognizes at all (a
    /// revoked owner, say) — RankCandidates already treats a null voucher as "no voucher tier", so
    /// no caller needs its own fallback. Pure and side-effect-free, the same reason
    /// <see cref="SendersToRead"/> is its own static method: unit-testable without a document store.
    /// </summary>
    internal static Guid? ResolveVoucherNodeId(NodeDetails? nodeDetails, TrustChain trustChain)
    {
        if (nodeDetails?.InviterOwnerRootFingerprint is not { } inviterRoot
            || !trustChain.OwnerChains.TryGetValue(inviterRoot, out TrustedOwner? inviter))
        {
            return null;
        }

        return inviter.FleetNodeIds().Select(id => (Guid?)id).FirstOrDefault();
    }

    /// <summary>
    /// Which of the probe's own tips are actually worth a <see cref="MessageInbox.ReadFromAsync"/>
    /// call: never this node's own outbox (a "project"-addressed broadcast is not something the
    /// sender itself needs to mark unread and handle), and never a sender whose tip is identical to
    /// what the last sweep already saw — the probe's whole point, one <c>ls-remote</c> deciding
    /// which senders are worth a real fetch at all. Pure and side-effect-free so it is unit-testable
    /// without a document store, a transport, or a sweep — <see cref="_lastKnownTips"/> is passed in
    /// rather than read directly, and the caller is the one that actually records a new tip once its
    /// own read succeeds, never this method.
    /// </summary>
    internal static IReadOnlyList<MessageOutboxTip> SendersToRead(
        IReadOnlyList<MessageOutboxTip> tips, Guid myNodeId, string repositoryPath,
        IReadOnlyDictionary<(string RepositoryPath, Guid SenderNodeId), string> lastKnownTips) =>
        [.. tips.Where(tip =>
            tip.SenderNodeId != myNodeId
            && (!lastKnownTips.TryGetValue((repositoryPath, tip.SenderNodeId), out string? knownTip)
                || knownTip != tip.Tip))];

    /// <summary>
    /// <see cref="EventCatchUpCoordinator.RankCandidates"/>'s own precondition on its own
    /// <c>knownNodeIds</c> parameter: "expected already sorted by recency (most recently moved
    /// first) by the caller". <paramref name="movedThisTick"/> — <see cref="SendersToRead"/>'s own
    /// result, the senders whose tip actually changed since the last probe — is the only recency
    /// signal a probe tick actually carries; a tip that moved this tick ranks ahead of one that
    /// merely sits in the wider <paramref name="allTips"/> probe unmoved, with every group's own
    /// internal order left exactly as the transport returned it (independent pre-PR review, cycle 1,
    /// conformance lens, medium: an earlier build here passed the transport's own raw probe order
    /// straight through, so an owner-role member offline for a week could rank ahead of one that
    /// pushed ten seconds ago).
    /// </summary>
    internal static IReadOnlyList<Guid> OrderByRecency(
        IReadOnlyList<MessageOutboxTip> allTips, IReadOnlyList<MessageOutboxTip> movedThisTick)
    {
        HashSet<Guid> moved = [.. movedThisTick.Select(tip => tip.SenderNodeId)];
        return [
            .. allTips.Where(tip => moved.Contains(tip.SenderNodeId)).Select(tip => tip.SenderNodeId),
            .. allTips.Where(tip => !moved.Contains(tip.SenderNodeId)).Select(tip => tip.SenderNodeId),
        ];
    }

    private async Task SquashAsync(
        ProjectDetails project, Guid nodeId, MessageNodeIdentity identity, string projectKey, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            await using IDocumentSession session = store.LightweightSession();
            await outbox.SquashAsync(
                session, project.RepositoryPath, nodeId, project.Id, projectKey, options.Value.MessageRetention,
                identity.Committer, identity.SigningKey, now, cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Message squash failed for project {ProjectId}; will retry next sweep", project.Id);
        }
    }

    /// <summary>
    /// Whether the loop's NEXT tick should use the fast cadence: this node has something
    /// unflushed or unread, or this node holds or is running work right now.
    /// <paramref name="hasActiveRun"/> is <see cref="HasActiveRunAsync"/>'s own result — this node's
    /// own <see cref="RunState.IsLive"/> runs — rather than <see cref="NodeDetails.LaunchHoldActive"/>:
    /// that flag names a node stuck failing to launch sessions at all (a failure state), which is
    /// neither "holds work" nor "running" the ruled criterion actually names, and mapping the two
    /// together left a node busy with live runs but nothing unflushed or unread reading idle, while a
    /// node stuck launch-held read active (independent pre-PR review, cycle 1, both lenses). A true
    /// holder-lock reading of "holds work" is not built yet (noted elsewhere); this is the honest
    /// proxy available today, the same one <c>DispatchEngine.MeasureLoadAsync</c> already reads for
    /// this node's own live slots. Pure and side-effect-free, the same reason <see cref="SendersToRead"/>
    /// is its own static method: unit-testable without a document store.
    /// </summary>
    internal static bool ComputeActiveCadence(bool hasUnflushedOrUnread, bool hasActiveRun) =>
        hasUnflushedOrUnread || hasActiveRun;

    /// <summary>Driven by whether ANY of this node's eligible projects has something unflushed or
    /// unread (idea 202383dc, M2), not just the one this tick happened to look at last — but an
    /// unflushed message pending for a project this node is NOT currently eligible to sweep through
    /// (archived, or dropped its repository) is excluded from the unflushed half: the sweep can never
    /// actually flush it, so counting it here would pin this node on the faster active cadence
    /// forever, even though nothing this node can do moves that message (independent pre-PR review,
    /// cycle 4, conformance lens, low — <c>h9k message send --project</c>'s own explicit-project path
    /// lets a message queue for an ineligible project). A still-Guid.Empty legacy message is kept in
    /// regardless of <paramref name="eligibleProjectIds"/>: it always has somewhere eligible left to
    /// land, or this method is never reached at all (<see cref="SweepOnceAsync"/> returns early the
    /// moment <c>eligibleProjects</c> is empty). The unread half is left unscoped, since
    /// <see cref="MessageInbox.ReadFromAsync"/> only ever stores a received message under an eligible
    /// project's own id in the first place.</summary>
    private static Task<bool> HasUnflushedOrUnreadAsync(
        IDocumentSession session, Guid nodeId, IReadOnlyList<Guid> eligibleProjectIds, CancellationToken cancellationToken) =>
        session.Query<MessageDetails>()
            .Where(message =>
                (message.FromNodeId == nodeId && message.SentAt == null
                    && (message.ProjectId == Guid.Empty || eligibleProjectIds.Contains(message.ProjectId)))
                || (message.ReceivedAt != null && message.HandledAt == null))
            .AnyAsync(cancellationToken);

    /// <summary>Whether this node currently has any run in a live state (mirrors
    /// <c>DispatchEngine.MeasureLoadAsync</c>'s own per-node live-slot read) — the proxy for "this
    /// node holds or is running work" <see cref="ComputeActiveCadence"/>'s own doc explains.</summary>
    private static Task<bool> HasActiveRunAsync(
        IQuerySession session, Guid nodeId, CancellationToken cancellationToken) =>
        session.Query<RunListItem>()
            .Where(run => run.NodeId == nodeId)
            .Where(run => run.MatchesSql(
                "d.data ->> 'state' in (?, ?, ?, ?)",
                RunState.Dispatched.Value, RunState.Running.Value, RunState.Verifying.Value, RunState.UnderReview.Value))
            .AnyAsync(cancellationToken);
}
