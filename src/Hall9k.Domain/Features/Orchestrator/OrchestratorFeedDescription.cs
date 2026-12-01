using Hall9k.Domain.Features.Idea;
using Hall9k.Domain.Features.Invite;
using Hall9k.Domain.Features.Message;
using Hall9k.Domain.Features.Node;
using Hall9k.Domain.Features.Plan;
using Hall9k.Domain.Features.Plan.Events;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Events;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Trust;
using Hall9k.Domain.Infrastructure;
using Hall9k.Domain.Infrastructure.Ids;

namespace Hall9k.Domain.Features.Orchestrator;

/// <summary>
/// The one-line plain sentence an orchestrator reads for one event (idea 89471598, piece 2) —
/// the feed's whole vocabulary, one arm per event type <see cref="OrchestratorFeedInterest"/>
/// admits. Deterministic and model-free: the same record and the same <see cref="MemberLabelLookup"/>
/// always produce the same sentence, on every node, so a golden test can pin the output and piece
/// 3's courier can compare two drains without a judgment call. The lookup is an optional input
/// (task b7d8222e) that defaults to <see cref="MemberLabelLookup.Empty"/> — a node the caller has
/// no fresher labels for reads exactly as it always has, by short fingerprint or bare node id.
/// <para>
/// Every arm reads facts already on the record and nothing else. Where a record carries a reason
/// a person or an agent wrote, it is quoted rather than summarised — flattened to one line and
/// clipped by <see cref="Quote"/>, because a feed item that wraps for forty lines is not a feed
/// item. Nothing here says which task an item belongs to: the task is the group heading
/// (<see cref="OrchestratorFeedRenderer"/>), which is also the one layer that can name it by its
/// objective rather than by a bare id.
/// </para>
/// </summary>
public static class OrchestratorFeedDescription
{
    /// <summary>
    /// How much of a free-text reason, message body, or idea note one item carries. Long enough
    /// for the sentence a park or a failure actually records, short enough that a drain of fifty
    /// items still reads as a list.
    /// </summary>
    private const int MaximumQuotedLength = 160;

    /// <summary>
    /// The sentence for this record, or null when the feed has no arm for it — which is the same
    /// answer <see cref="OrchestratorFeedInterest.BandOf"/> gives for a type it does not name, so
    /// a reader that filters first never sees a null here.
    /// </summary>
    public static string? Of(object eventData, MemberLabelLookup? lookup = null)
    {
        MemberLabelLookup labels = lookup ?? MemberLabelLookup.Empty;
        return eventData switch
        {
            // ─── Parks and disputes ────────────────────────────────────────────────────────────────
            ReviewParked parked => $"the review loop parked for a human: {Quote(parked.Reason)}",
            CloseoutParked parked => $"closeout parked for a human: {Quote(parked.Reason)}",
            ReviewDisagreementParked parked =>
                $"a fix lap disagreed with {Count(parked.Disagreements.Count, "finding")} and drafted a reply "
                + "nobody has sent",
            HumanThreadReplyParked parked =>
                $"a follow-up drafted {Count(parked.Drafts.Count, "reply", "replies")} to a person's own review "
                + "thread and stopped rather than posting",
            ReviewThreadReplyRefused refused =>
                $"a session tried to {DispositionWord(refused.Disposition)} a person's own review thread and was "
                + $"refused: {Quote(refused.Reason)}",
            ReviewBodyReplyRefused refused =>
                $"a session tried to {DispositionWord(refused.Disposition)} a person's own review body and was "
                + $"refused: {Quote(refused.Reason)}",
            ReviewFindingRouted routed when routed.DraftTaskId is null =>
                $"a {routed.Severity.Value} review finding at {Field(routed.Location, 60)} could not be routed out "
                + $"of the pull request: {Quote(routed.FailureReason)}",
            ReviewFindingRouted routed =>
                $"a {routed.Severity.Value} review finding at {Field(routed.Location, 60)} was routed onto a draft "
                + "task nobody has published",
            QuestionAsked asked => $"an agent asked and stopped: {Quote(asked.Question)}",
            // Only who, what kind and where: none of the stranger's own text is ever on the event's
            // description, however much of it the event carries for the owner's go to pin.
            NonMemberFeedbackHeld held =>
                $"{held.Kind.Noun} from {Field(held.Reviewer, 40)}, who is not in the project's roster, is held for "
                + $"the owner's go and dispatches nothing: {Field(held.Url, 120)} (h9k pr feedback)",
            NonMemberFeedbackEvaluationRecorded recorded => EvaluationLine(recorded),
            OwnerActHeld held =>
                $"{NodeLine(held.RequesterNodeId, labels)}'s own invite match asked this root for an owner-role "
                + $"member write; it is held for approval (h9k project member approve … {held.InviteId})",

            // ─── A pull request the owner reviewed was answered ────────────────────────────────────
            // The event's own Summary, the sentence h9k status shows. Daemon-composed from counts and
            // the repository and number (no author text reaches it), so it is flattened but never
            // clipped: the clip is for free text, and this line's tail names what is still unresolved.
            PullRequestReviewAuthorResponded responded => Field(responded.Summary, int.MaxValue),

            // ─── Gate and run failures ─────────────────────────────────────────────────────────────
            VerificationFailed failed => $"the verification gates failed: {Join(failed.FailedGates)}",
            SettlingGateRepairCapReached => "the settling-gate repair rounds are spent and the run parked",
            PullRequestChecksFailed failed => $"the pull request's CI checks failed: {Join(failed.FailedChecks)}",
            RunFailed failed => $"the run failed: {Quote(failed.Reason)}",
            RunKilled killed => $"the run was killed ({KillWord(killed.Reason)})",
            RunBudgetExhausted => "the token budget ran dry mid-run; the run parked until the window resets",
            ReviewErrored errored =>
                $"{Field(errored.Reviewer, 40)}'s review came back as an error placeholder rather than a real review",

            // ─── A merge that stays failed ─────────────────────────────────────────────────────────
            PullRequestAutoMergeAttempted attempted =>
                $"the daemon's own merge of the pull request was refused: {Quote(attempted.FailureReason)}",

            // ─── Daemon trouble ────────────────────────────────────────────────────────────────────
            RunSessionErrorRetried retried =>
                $"the {LegWord(retried.Leg)} session errored and the daemon retried it once: "
                + Quote(retried.ObservedMessage),
            RunUncommittedWorkRecoveryAttempted recovery =>
                $"a session ended leaving {Count(recovery.StrandedFiles.Count, "file")} uncommitted; the daemon is "
                + $"recovering the work: {Quote(recovery.Reason)}",
            RunUnattendedExitFlagged flagged =>
                $"a headless start exited with nobody watching: {Quote(flagged.Reason)}",
            RunRecordReconstructed => "the daemon rebuilt a run record for a run that never dispatched",
            RunLaunchHeld => "this node failed to launch a session; the run is held until the launch hold clears",

            // ─── A message from a person or another node's window ──────────────────────────────────
            MessageReceived received => MessageLine(received, labels),

            // ─── A newer release exists ────────────────────────────────────────────────────────────
            ReleaseNoticeIssued notice => ReleaseNoticeLine(notice),

            // ─── A root-key rotation landed on, or was voided from, a project's own ledger ──────────
            RootRotationObserved observed => $"root key rotated by {NodeLine(observed.PromotedNodeId, labels)}",
            RootRotationRevoked revoked when revoked.RevokedByNodeId is { } revokedBy =>
                $"rotation by {NodeLine(revoked.PromotedNodeId, labels)} revoked by an earlier root key "
                + $"({NodeLine(revokedBy, labels)})",
            RootRotationRevoked revoked =>
                $"rotation by {NodeLine(revoked.PromotedNodeId, labels)} revoked by an earlier root key",

            // ─── Task state changes ────────────────────────────────────────────────────────────────
            TaskPublished => "published and ready to assign",
            DraftChallengeRecorded challenged => ChallengeLine(challenged),
            PlanParked parked => PlanParkLine(parked),
            PlanDiscoveryParked discoveryParked => PlanDiscoveryParkLine(discoveryParked),
            PlanStopped stopped =>
                $"plan {DomainId.Short(stopped.Id)} ended stopped at discovery's gate; the idea {DomainId.Short(stopped.IdeaId)} was left as it was, and "
                + "concluding or archiving it stays yours",
            PlanPublished published => PlanPublishedLine(published),
            PlanCancelled cancelled =>
                $"plan {DomainId.Short(cancelled.Id)} ended cancelled; any drafts it had cut that were neither published nor abandoned are Drafts again "
                + "(a plan cancelled in discovery had cut none)",
            // A claim a person made by hand (h9k task drive, h9k task start) carries Guid.Empty as its
            // node id — the sentinel TaskAggregate.IsInteractiveClaim reads, deliberately naming no
            // node at all — so these two arms come first: shortening that sentinel would print
            // "node 00000000" as though a node had been observed (AGENTS.md, never guess at unobserved
            // facts). The owner's own root fingerprint is what the record actually names there, and
            // "this install" is not available to say instead: TaskClaimed travels, so a teammate's own
            // hand-made claim reaches this node's log carrying the identical sentinel.
            TaskClaimed claimed when claimed.NodeId == Guid.Empty && claimed.InteractiveMode =>
                $"claimed interactively by {Claimant(claimed, labels)}; a human has the wheel",
            TaskClaimed claimed when claimed.NodeId == Guid.Empty =>
                $"claimed by {Claimant(claimed, labels)} as a deliberate kick-off; a run is starting",
            TaskClaimed claimed when claimed.InteractiveMode =>
                $"claimed interactively by {NodeLine(claimed.NodeId, labels)}",
            TaskClaimed claimed => $"claimed by {NodeLine(claimed.NodeId, labels)}; a run is starting",
            PullRequestOpened opened => $"delivered: pull request #{opened.PullRequestNumber} opened",
            TaskCompleted completed when completed.PullRequestUrl.IsBlank() =>
                "the run finished with no pull request to watch",
            // The record holds a URL, not a push: only the opener's completion follows one, and a fresh
            // pull request already has its own PullRequestOpened line, so this names the URL and no more.
            TaskCompleted completed => $"the run finished; the pull request on record is {Field(completed.PullRequestUrl, 80)}",
            PullRequestMerged { KeptWorktreePath: { Length: > 0 } kept } =>
                $"done: the pull request merged; the worktree at {Field(kept, 120)} was left in place because a session is "
                + "live there or it holds uncommitted work",
            PullRequestMerged => "done: the pull request merged",
            TaskResolved resolved => $"closed as done by hand: {Quote(resolved.Reason)}",
            TaskFailed failed => $"the task failed: {Quote(failed.Reason)}",
            // The feed admits only the network requeue (OrchestratorFeedInterest.Admits); the plain
            // sentence for any other reason is what a reader of the raw log would get, never a feed item.
            TaskRequeued requeued => requeued.Reason == RequeueReason.LaunchNetworkRetry
                ? $"the launch could not reach origin (attempt {requeued.LaunchNetworkRetryAttempt} of "
                    + $"{requeued.LaunchNetworkRetryBound}) and will retry after "
                    + $"{requeued.LaunchNetworkRetryNotBefore?.UtcDateTime:u}: {Quote(requeued.LaunchNetworkRetryError)}"
                : "the task went back to the queue",
            TaskAbandoned abandoned when abandoned.Reason.IsBlank() => "abandoned",
            TaskAbandoned abandoned => $"abandoned: {Quote(abandoned.Reason)}",

            // ─── Ideas logged or updated ───────────────────────────────────────────────────────────
            IdeaCaptured captured => $"idea logged: {Quote(captured.Text)}",
            IdeaRevised revised => $"idea revised: {Quote(revised.Text)}",
            IdeaAssignedToProject => "an idea was assigned to this project",
            IdeaTaskCut cut => $"a task was cut from an idea: {Quote(cut.Objective)}",
            IdeaWorkItemLinked linked => $"an idea was linked to {Field(linked.Reference.ToString(), 80)}",
            IdeaConcluded concluded => $"idea concluded: {Quote(concluded.Reason)}",
            IdeaArchived archived => $"idea archived: {Quote(archived.Reason)}",
            IdeaSpikeConcluded spike =>
                $"a spike cut from an idea concluded {spike.Verdict.Value}: {Quote(spike.Reason)}",
            IdeaDiscarded discarded => $"idea discarded: {Quote(discarded.Reason)}",
            IdeaPromoted promoted => $"an idea was promoted into a task: {Quote(promoted.Objective)}",

            // ─── Claims and takeovers involving another node ───────────────────────────────────────
            TaskHolderTakenOver taken =>
                $"{NodeLine(taken.NewHolderNodeId, labels)} took the task over from "
                + (taken.PreviousHolderNodeId is { } previous
                    ? NodeLine(previous, labels)
                    : "an unrecorded holder")
                + $": {Quote(taken.Reason)}",
            TaskTakeRequested requested =>
                $"{NodeLine(requested.RequesterNodeId, labels)} asked for this task: {Quote(requested.Reason)}",
            TaskTakeRefused refused =>
                $"{NodeLine(refused.RequesterNodeId, labels)}'s request for this task was refused: "
                + Quote(refused.Reason),
            TaskOffered offered =>
                $"the review was offered to {labels.LabelForFingerprint(offered.OfferedToOwnerFingerprint)}: "
                + Quote(offered.Reason),
            TaskHolderReleased released when released.GrantedToNodeId is { } grantee =>
                $"the holder released the task to {NodeLine(grantee, labels)}",
            TaskHolderReleased => "the holder released the task",

            // ─── A run's phase changes ─────────────────────────────────────────────────────────────
            RunDispatched dispatched =>
                $"a {(dispatched.IsFollowUp ? "follow-up run" : "run")} was dispatched on branch "
                + Field(dispatched.Branch, 60),
            RunProcessStarted => "the run's session process started",
            RunResumed => "the run resumed",
            AgentSessionCompleted => "the agent session finished; the gates are next",
            GateStarted started => $"the gate {Field(started.GateName, 60)} started",
            GateEnded => "the gate finished",
            VerificationPassed => "the verification gates passed",
            VerificationSkipped skipped =>
                $"the verification gates were skipped: every changed path "
                + $"({Count(skipped.ChangedPaths.Count, "path")}) matched the non-executable-path set",
            ReviewDispatched review => $"review cycle {review.Cycle} dispatched ({LensWord(review.Lens)})",
            ReviewPassCompleted pass =>
                $"review cycle {pass.Cycle}'s {LensWord(pass.Lens)} pass returned {VerdictWord(pass.Verdict)}",
            ReviewCompleted completed =>
                $"review cycle {completed.Cycle} concluded {VerdictWord(completed.Verdict)}",
            ReviewFixDispatched fix =>
                $"a fix session was dispatched over review cycle {fix.Cycle}'s findings"
                + (fix.Escalated ? ", escalated to the stronger model" : string.Empty),
            ReviewFixCompleted fix =>
                $"the fix session for review cycle {fix.Cycle} finished {OutcomeWord(fix.Outcome)}",
            ReviewParkResolved resolved => $"a human resolved the review park with {VerdictWord(resolved.Verdict)}",
            ReviewBoundaryApproved => "a human approved the review boundary",
            ReviewSettled settled =>
                $"review cycle {settled.Cycle} settled as {settled.Settlement.Value} "
                + $"({settled.ResidualsFixed} fixed, {settled.ResidualsRouted} routed)",
            ReviewSkippedToPullRequest skipped => SkipLine(skipped, labels),
            ReviewFeedbackReceived feedback =>
                $"{Count(feedback.UnresolvedThreadCount, "unresolved review thread")} observed on the pull request",
            PullRequestUpdated updated => $"pull request #{updated.PullRequestNumber} updated with new commits",
            PullRequestConflictObserved { ReplayConflict: true } =>
                "the pull request's branch could not be replayed commit by commit onto its base, though GitHub reports it mergeable",
            PullRequestConflictObserved => "the pull request conflicts with its base branch",
            PullRequestClosed => "the pull request was closed without merging",
            RunPhaseDelegated delegated =>
                $"the operator delegated this phase to a contractor session: {Quote(delegated.Note)}",
            RunSuperseded superseded =>
                $"the run was superseded by claim generation {superseded.SupersededByGeneration}",
            RunCompleted => "the run completed",

            _ => null,
        };
    }

    /// <summary>
    /// A release notice, worded as information. The feed is read by a window with permissions
    /// bypassed, so the line states a fact and names the command that installs the release rather
    /// than telling the reader to run it: nothing here ever updates the node by itself.
    /// </summary>
    private static string ReleaseNoticeLine(ReleaseNoticeIssued notice) =>
        $"hall9k {Field(ReleaseTagVersion.Bare(notice.Tag), 40)} is {(notice.IsReminder ? "still " : string.Empty)}available "
        + $"(this node runs {Field(notice.RunningVersion, 40)}); h9k update --restart installs it";

    /// <summary>
    /// The sentence for another owner ending this node's owner's task: who did it, named through the
    /// project's member labels by the root the event was recorded under, and why. A reason the event
    /// carries wins, then the override reason an owner-role member must give to act on another
    /// owner's task, and a task ended with neither says so plainly. Null for any other event.
    /// </summary>
    public static string? EndedByAnotherRoot(object eventData, string originRootFingerprint, MemberLabelLookup? lookup = null)
    {
        string actor = (lookup ?? MemberLabelLookup.Empty).LabelForFingerprint(originRootFingerprint);
        return eventData switch
        {
            TaskAbandoned abandoned => EndLine(actor, "abandoned this task", abandoned.Reason, abandoned.OverrideReason),
            TaskResolved resolved =>
                EndLine(actor, "closed this task as done by hand", resolved.Reason, resolved.OverrideReason),
            _ => null,
        };
    }

    private static string EndLine(string actor, string verb, string? reason, string? overrideReason)
    {
        string? recorded = reason.IsNotBlank()
            ? reason
            : overrideReason;
        return recorded.IsNotBlank()
            ? $"{actor} {verb}: {Quote(recorded)}"
            : $"{actor} {verb}; no reason was recorded";
    }

    /// <summary>
    /// A received message, named by who sent it and what kind it is. A handoff carries no body of
    /// its own — the note travels on the task's stream and this envelope is only the nudge (see
    /// <see cref="MessageKind.Handoff"/>) — so quoting a body there would quote nothing.
    /// <para>
    /// A note's line is the one place the feed does open with an id, against the rule the rest of
    /// this table keeps: the clip below is all a feed item has room for, and the id is what
    /// <c>h9k message show</c> takes to print the rest. Everything else here is about a task the
    /// group heading already names, so it has somewhere to send a reader and a note does not.
    /// </para>
    /// <para>
    /// The sender is named by fingerprint (task b7d8222e): the projection's own label when one is
    /// known, else the fingerprint's own short form. A message that arrived with no fingerprint at
    /// all falls back to naming the sending node instead, the one node-id line this table shows
    /// its label in parentheses rather than replacing outright.
    /// </para>
    /// </summary>
    private static string MessageLine(MessageReceived received, MemberLabelLookup labels)
    {
        string from = received.FromOwnerFingerprint.IsNotBlank()
            ? labels.LabelForFingerprint(received.FromOwnerFingerprint)
            : NodeLine(received.FromNodeId, labels);
        if (MessageKind.Parse(received.Kind) == MessageKind.Handoff)
        {
            return $"{from} says a task's handoff note changed";
        }

        // Recomputed rather than read off the stream: Of() is handed the event's data alone and
        // never the stream it came from, and MessageStreamId.ForMessage is a pure function of
        // exactly these three fields, all of which this event carries. So this is the note's own
        // id rather than a second one that resembles it.
        string shortId = DomainId.Short(
            MessageStreamId.ForMessage(received.FromNodeId, received.ProjectId, received.Seq));
        return $"{shortId} a message from {from}: {Quote(received.Body)}";
    }

    /// <summary>
    /// A manual override, worded from the same <see cref="ReviewSkipRecord"/> every other surface renders
    /// from: who skipped, what, and the reason (marked when the driving session wrote it) or the plain
    /// statement that none was given.
    /// </summary>
    private static string SkipLine(ReviewSkippedToPullRequest skipped, MemberLabelLookup labels)
    {
        ReviewSkipRecord record = new(
            skipped.SkippedByOwnerId, skipped.OwnerRootFingerprint, skipped.SkippedAt, skipped.Reason,
            skipped.ReasonByAgent, skipped.Skipped);
        string reason = !record.HasReason
            ? ReviewSkipRecord.NoReasonGiven
            : record.ReasonByAgent
                ? $"reason ({ReviewSkipRecord.AgentWrittenMarker}): {Quote(record.Reason)}"
                : $"reason: {Quote(record.Reason)}";
        return $"{Field(record.Who(labels), 64)} skipped the rest of review and sent the run straight to its pull "
            + $"request, bypassing {Field(record.SkippedText, MaximumQuotedLength)}; {reason}";
    }

    /// <summary>
    /// Who made a claim that names no node — the projection's own label for the owner's own
    /// cross-node root fingerprint (task b7d8222e), or the honest absence of a name when the claim
    /// predates that field.
    /// </summary>
    private static string Claimant(TaskClaimed claimed, MemberLabelLookup labels) =>
        claimed.OwnerRootFingerprint.IsNotBlank()
            ? labels.LabelForFingerprint(claimed.OwnerRootFingerprint)
            : "somebody the claim does not name";

    /// <summary>
    /// A node named by its short id, with the owning member's own label appended in parentheses
    /// when the projection knows one (task b7d8222e, Brian's 2026-09-26 ruling) — never for this
    /// machine's own owner, which reads as "me" already, and never for a node the projection has
    /// no member on record for (an unknown node, or one revoked out of every fleet it still knows).
    /// </summary>
    private static string NodeLine(Guid nodeId, MemberLabelLookup labels)
    {
        string id = $"node {DomainId.Short(nodeId)}";
        return labels.LabelForNodeId(nodeId) is { } label ? $"{id} ({label})" : id;
    }

    /// <summary>
    /// A plan's end, with the drafts that got no tracker item named by id when there are any: the platform never creates
    /// one by itself past the publish, so a person hears it here rather than from a missing card.
    /// </summary>
    private static string PlanPublishedLine(PlanPublished published) =>
        $"plan {DomainId.Short(published.Id)} ended: each draft is published or was abandoned; assigning and queueing stay yours"
        + (published.WithoutTrackerItem.Count == 0
            ? string.Empty
            : $"; no tracker item exists or is on its way for {string.Join(", ", published.WithoutTrackerItem.Select(DomainId.Short))}");

    /// <summary>
    /// A plan's park: the plan, the draft, and the reason from the closed list, with the verbs that read and answer it.
    /// Ids and the reason alone, because a session's words never reach the feed.
    /// </summary>
    private static string PlanParkLine(PlanParked parked)
    {
        string plan = DomainId.Short(parked.Id);
        string answer = parked.Reason == PlanParkReason.SplitProposed
            ? $"then answer it with h9k plan split accept {plan}, or h9k plan resume {plan} to keep the draft as one task"
            : $"then answer it with h9k plan resume {plan} or by hand";
        return $"plan {plan} parked on draft {DomainId.Short(parked.DraftId)}: {parked.Reason.Description}; "
            + $"read it with h9k plan show {plan}, {answer}";
    }

    /// <summary>
    /// A plan's park in discovery: the plan, the idea, and the reason from the closed list, with the verbs that read and answer
    /// it. Ids and the reason alone, because the report's words never reach the feed. At the gate the answers are pursue and
    /// stop; resume is refused there, so it is not offered.
    /// </summary>
    private static string PlanDiscoveryParkLine(PlanDiscoveryParked parked)
    {
        string plan = DomainId.Short(parked.Id);
        string answer = parked.Reason == PlanParkReason.Gate
            ? $"then answer it with h9k plan pursue {plan} or h9k plan stop {plan} --reason \"<why>\""
            : $"then answer it with h9k plan resume {plan}";
        string why = parked.Reason == PlanParkReason.SessionFailed && parked.Failure.IsFailure
            ? $" ({parked.Failure.Description})"
            : string.Empty;
        return $"plan {plan} parked in discovery of idea {DomainId.Short(parked.IdeaId)}: {parked.Reason.Description}{why}; "
            + $"read it with h9k plan show {plan}, {answer}";
    }

    /// <summary>
    /// How a draft challenge ended: the verdict with its counts, or the failure reason from the closed list.
    /// Nothing the session wrote is on the event, so nothing of it can be here.
    /// </summary>
    private static string ChallengeLine(DraftChallengeRecorded recorded) =>
        recorded.IsVerdict
            ? $"challenge verdict: {recorded.Verdict.Phrase} ({recorded.MustCount} must, {recorded.ShouldCount} should, "
              + $"{recorded.ParkCount} park); read it with h9k task show"
            : $"challenge ended with no verdict: {recorded.Failure.Description}; challenge again with h9k task challenge";

    /// <summary>
    /// How an evaluation ended, in the recommendation word and the assessment's path alone: the
    /// assessment's prose was steered by a stranger's text and stays in its file.
    /// </summary>
    private static string EvaluationLine(NonMemberFeedbackEvaluationRecorded recorded) =>
        recorded.Outcome == FeedbackEvaluationStatus.Assessed && recorded.Recommendation is { IsRecognized: true } recommendation
            ? $"the evaluator recommends {recommendation.Value} for held feedback; read its assessment at "
                + Field(recorded.AssessmentPath, 200)
            : recorded.Outcome == FeedbackEvaluationStatus.PastCap
                ? "held feedback has no evaluator assessment: the task is past its evaluator allowance"
                : "held feedback has no evaluator assessment: the evaluator did not produce one";

    /// <summary>
    /// A leg's own word in a sentence, with the honest fallback for the value a stream written
    /// before the leg was recorded reads back as.
    /// </summary>
    private static string LegWord(RunSessionLeg leg) =>
        leg == RunSessionLeg.Unknown ? "agent" : leg.Value.ToLowerInvariant();

    private static string LensWord(ReviewLens? lens) =>
        lens is null || lens == ReviewLens.Unknown ? "lens not recorded" : lens.Value.ToLowerInvariant();

    private static string VerdictWord(ReviewVerdict verdict) =>
        verdict == ReviewVerdict.Unknown ? "no parseable verdict" : verdict.Value;

    private static string OutcomeWord(ReviewFixOutcome outcome) =>
        outcome == ReviewFixOutcome.Unknown ? "with no declared outcome" : outcome.Value;

    private static string DispositionWord(ReviewThreadDisposition disposition) =>
        disposition == ReviewThreadDisposition.Unknown
            ? "reply in"
            : disposition.Value.ToLowerInvariant();

    private static string KillWord(KillReason reason) =>
        reason == KillReason.Unknown ? "no reason recorded" : reason.Value;

    /// <summary>A count with its noun pluralised, so no line reads "1 files".</summary>
    private static string Count(int count, string singular, string? plural = null) =>
        count == 1 ? $"1 {singular}" : $"{count} {plural ?? singular + "s"}";

    /// <summary>A recorded list, or the honest empty rather than a trailing colon with nothing
    /// after it — a gate list can be empty on a stream that recorded no names.</summary>
    private static string Join(IReadOnlyList<string> values) =>
        values.Count == 0 ? "none named" : Field(string.Join(", ", values), MaximumQuotedLength);

    /// <summary>
    /// Free text a person or an agent wrote. Blank says so plainly rather than leaving a sentence
    /// ending in a colon.
    /// </summary>
    private static string Quote(string? value) =>
        value.IsBlank() ? "no reason recorded" : Field(value, MaximumQuotedLength);

    /// <summary>
    /// A recorded value that is not prose — a branch, a gate name, a url, a reviewer. Flattened
    /// to one line and clipped: every newline, carriage return and tab becomes a single space so
    /// a multi-line value cannot break the one-item-per-line shape the whole feed is read by, and
    /// the ellipsis says plainly that there is more rather than the line simply stopping. A blank
    /// reads as not recorded, never as an empty gap the reader has to interpret.
    /// </summary>
    private static string Field(string? value, int maximum)
    {
        if (value.IsBlank())
        {
            return "(not recorded)";
        }

        string flattened = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flattened.Length <= maximum ? flattened : flattened[..maximum].TrimEnd() + "…";
    }
}
