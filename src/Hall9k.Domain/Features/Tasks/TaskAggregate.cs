using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Feedback;
using Hall9k.Domain.Shared.ValueObjects;

namespace Hall9k.Domain.Features.Tasks;

public sealed class TaskAggregate
{
    public Guid Id { get; private set; }
    public Guid ProjectId { get; private set; }
    public string Objective { get; private set; } = string.Empty;
    public TaskType Type { get; private set; } = TaskType.Unknown;
    public TaskState State { get; private set; } = TaskState.Unknown;
    public string? AgentContext { get; private set; }
    public TaskConstraints? Constraints { get; private set; }
    public ExternalReference? ExternalReference { get; private set; }

    /// <summary>A spike's own kind (task: a spike is a run, not a walk); <see cref="SpikeKind.Unknown"/> on every non-spike task.</summary>
    public SpikeKind SpikeKind { get; private set; } = Hall9k.Domain.Features.Tasks.SpikeKind.Unknown;

    /// <summary>A spike's own exit criterion, one checkable sentence the review cycle judges the findings and the branch against; null on every non-spike task.</summary>
    public string? ExitCriterion { get; private set; }

    /// <summary>A spike's own recorded verdict, set once its review cycle concludes; <see cref="SpikeVerdict.Unknown"/> until then.</summary>
    public SpikeVerdict SpikeVerdict { get; private set; } = Hall9k.Domain.Features.Tasks.SpikeVerdict.Unknown;

    /// <summary>The reviewer's own reason for the verdict, or the budget-exhaustion reason.</summary>
    public string? SpikeVerdictReason { get; private set; }

    /// <summary>Where the spike's findings document landed, set alongside the verdict.</summary>
    public string? SpikeFindingsPath { get; private set; }

    /// <summary>
    /// A second external item, shown and linked but never gating or written to (task: a task may
    /// link to both a GitHub issue and a Jira card). <see cref="ExternalReference"/> is the primary
    /// and does every job — the claim gate, the branch key, publish, closeout close, and every
    /// tracker write — so every reader of this field is display-only.
    /// </summary>
    public ExternalReference? SecondaryExternalReference { get; private set; }

    /// <summary>
    /// The system a publication session is outstanding for, or null when none is (backlog 18).
    /// Set by the request and cleared when the session ends, so the daemon's publication loop
    /// can tell work still to do from work already done without a second document.
    /// </summary>
    public WorkItemProvider? PendingPublicationProvider { get; private set; }

    /// <summary>The board the outstanding publication was asked to file under; None when nothing was bound.</summary>
    public JiraProjectKey PendingPublicationProjectKey { get; private set; } = JiraProjectKey.None;

    /// <summary>
    /// True once the daemon has actually spawned the pending publication's session. It is what
    /// stops the next sweep dispatching a second agent to create a second card for the same
    /// task — the one failure of this feature that costs a human cleanup in Jira rather than a
    /// retry here.
    /// </summary>
    public bool PublicationSessionDispatched { get; private set; }

    /// <summary>The write hall9k has outstanding against Jira for this task, or null when none is (Brian's design, 2026-08-28).</summary>
    public Guid? PendingJiraWriteId { get; private set; }

    /// <summary>Which of create, update, or comment the outstanding write is.</summary>
    public JiraWriteOperation PendingJiraWriteOperation { get; private set; } = JiraWriteOperation.Unknown;

    /// <summary>The item the outstanding write targets; null for a create, which has none yet.</summary>
    public string? PendingJiraWriteIssueKey { get; private set; }

    /// <summary>The composed payload exactly as requested — what the retry sweep re-attempts with, unread and unmirrored.</summary>
    public string? PendingJiraWritePayloadJson { get; private set; }

    public Guid PendingJiraWriteRequestedByOwnerId { get; private set; }

    /// <summary>
    /// When the first create request ever recorded on this task was made, or null when none has
    /// been. Kept for the life of the task, unlike the pending-write fields above: every submit
    /// mints a fresh <see cref="JiraWriteRequested.RequestedAt"/>, so the window a create's
    /// duplicate check has to cover (a card an earlier, failed attempt may have made) starts at
    /// this moment, not at the attempt in hand.
    /// </summary>
    public DateTimeOffset? FirstJiraCreateRequestedAt { get; private set; }

    /// <summary>What the most recent failed attempt reported, kept only while the write is still pending.</summary>
    public string? PendingJiraWriteFailureReason { get; private set; }

    /// <summary>
    /// True when the most recent failed attempt was a rejected credential — the one failure that
    /// keeps the write pending rather than ending it, and what the attention pane and the
    /// daemon's retry sweep both key on.
    /// </summary>
    public bool PendingJiraWriteIsAuthFailure { get; private set; }

    /// <summary>
    /// True when closeout's own merge notice could not be submitted because another Jira write
    /// was already outstanding on this task, and is waiting for that write to clear so the
    /// daemon's retry sweep can attempt it (Brian's design, 2026-08-28).
    /// </summary>
    public bool HasQueuedJiraMergeNotice { get; private set; }

    /// <summary>The task's model override, the most specific link in the resolution chain (Decisions Log #33).</summary>
    public AgentModel Model { get; private set; } = AgentModel.Unknown;

    /// <summary>The task's reasoning effort override, the most specific link in the effort chain; Unknown means the project, node role, and node-wide levels decide.</summary>
    public AgentEffort Effort { get; private set; } = AgentEffort.Unknown;

    /// <summary>
    /// The owner's standing pre-approval (task: a task can be published pre-approved), three-valued
    /// since the mode that waits for human review landed. Anything other than
    /// <see cref="PreApprovalMode.Off"/> means the daemon merges this task's pull request on its
    /// own, deterministically, the moment GitHub's own gates read satisfied — CI green, the review
    /// decision satisfied, no outstanding requested reviewer, every review thread resolved, and no
    /// follow-up live or queued — with <see cref="PreApprovalMode.AfterHumanReview"/> holding one
    /// gate longer: until a human reviewer has actually been requested and every requested reviewer
    /// has approved the current head. Every existing human waypoint (Failed, a review park, a
    /// severity-bar failure, a cap trip) still stops the pipeline exactly as it does for an
    /// unflagged task; pre-approval only removes the owner as a SYNCHRONOUS gate at the pull
    /// request, never any of those. Granted at creation
    /// (<see cref="Events.TaskAdded.PreApproval"/>) or at publish
    /// (<see cref="Events.TaskPublished.PreApproval"/>), defaulting off at both, and flippable
    /// afterward on any live non-terminal task via <see cref="Events.TaskPreApprovedSet"/>.
    /// </summary>
    public PreApprovalMode PreApproval { get; private set; } = PreApprovalMode.Off;

    /// <summary>
    /// How far this task's own events travel (idea 8c5993c5): <see cref="ReplicationScope.Private"/>
    /// never leaves this node, <see cref="ReplicationScope.Fleet"/> reaches every node this same
    /// owner runs, <see cref="ReplicationScope.Team"/> reaches every project member's own fleet.
    /// Defaults to <see cref="ReplicationScope.Team"/> — every task added before this field existed
    /// replays at the scope it already had under the old private/not-private flag, since a
    /// not-private task was already fully team-visible. <see cref="Apply(Events.TaskAdded)"/> reads a
    /// fresh add's own <see cref="Events.TaskAdded.InitialScope"/> instead, which every add from here
    /// on names <see cref="ReplicationScope.Fleet"/>, and <see cref="Apply(Events.TaskPublished)"/>
    /// always moves a task to <see cref="ReplicationScope.Team"/> unconditionally.
    /// </summary>
    private ReplicationScope? scope;

    public ReplicationScope Scope
    {
        get => scope ?? ReplicationScope.Team;
        private set => scope = value;
    }

    /// <summary>The pre-8c5993c5 two-valued read of <see cref="Scope"/>, kept for callers that only ever asked "private or not".</summary>
    public bool IsPrivate => Scope == ReplicationScope.Private;

    /// <summary>
    /// Which install published the work this task mirrors, or null when it is local work — see
    /// <see cref="Tasks.TaskOrigin"/>. Set once at creation and never again: a mirror's origin is a
    /// fact about where the copy came from, not a link that is maintained afterwards (Decisions Log
    /// #60 — the record is read once at adoption and never re-checked).
    /// </summary>
    public TaskOrigin? Origin { get; private set; }

    /// <summary>
    /// This pre-approved task's own mechanical-resolution budget spend — see
    /// <see cref="Events.TaskMechanicalResolutionAttempted"/>'s own doc for the shape and why it
    /// is a single pool. Meaningless on an unflagged task, which never spends it.
    /// </summary>
    public int MechanicalResolutionAttempts { get; private set; }

    /// <summary>
    /// This task's own override of how many agent sessions its run may hold simultaneously; null
    /// means the node's global <c>SessionCapPerRun</c> default decides (Decisions Log #111).
    /// Unlike <see cref="Model"/>, settable at any time — including mid-run — via
    /// <see cref="TaskSessionCapOverridden"/> rather than <see cref="TaskRevised"/>.
    /// </summary>
    public int? SessionCap { get; private set; }

    /// <summary>This task's own override of the conformance review track's cycle cap; null defers to the project or node (task: review cycle caps become settable).</summary>
    public int? MaxComplianceReviewCycles { get; private set; }
    /// <summary>This task's own override of the adversarial review track's cycle cap; null defers to the project or node.</summary>
    public int? MaxAdversarialReviewCycles { get; private set; }
    /// <summary>This task's own override of the mandatory final-full-pass round cap; null defers to the project or node.</summary>
    public int? MaxFinalFullPassRounds { get; private set; }
    /// <summary>This task's own override of the task-lifetime review-cycle budget; null defers to the project or node.</summary>
    public int? LifetimeReviewCycleBudget { get; private set; }
    /// <summary>
    /// This task's own override of which pre-PR review stages a run gets (task: the review
    /// pipeline's stage composition becomes configuration recorded per run); null defers to the
    /// project or node. Draft-only, set at <c>h9k task add</c> or revised at <c>h9k task revise</c>
    /// — unlike the review-cycle caps above, deliberately not settable mid-run: see
    /// <c>Hall9k.Domain.Features.Run.ReviewStageComposition</c>'s own doc for why.
    /// </summary>
    public ReviewStageComposition? ReviewStageComposition { get; private set; }
    /// <summary>
    /// This task's own override of whether true closeout closes its linked GitHub issue; null
    /// defers to the project's own close-linked-issue setting, live (task: a task's linked GitHub
    /// issue is closed at true closeout under a configurable rule). Set at
    /// <see cref="Events.TaskPublished"/> or revised at <see cref="Events.TaskRevised"/>.
    /// </summary>
    public CloseLinkedIssueRule? CloseLinkedIssue { get; private set; }
    public int LeaseGeneration { get; private set; }

    /// <summary>
    /// How many consecutive launches have failed because git could not reach origin, as of the
    /// latest <see cref="Events.TaskRequeued"/> with <see cref="RequeueReason.LaunchNetworkRetry"/>;
    /// zero when none. Survives the claim that follows (the next failure needs it to count on), so
    /// it is only meaningful together with <see cref="LaunchNetworkRetryLeaseGeneration"/>: see
    /// <see cref="Handlers.TaskDecider.NextLaunchNetworkAttempt"/>.
    /// </summary>
    public int LaunchNetworkRetryAttempt { get; private set; }

    /// <summary>The lease generation of the claim whose launch failed, so a later failure counts as consecutive only when it is the very next claim.</summary>
    public int LaunchNetworkRetryLeaseGeneration { get; private set; }

    /// <summary>
    /// The earliest moment any node may claim this task, while it waits out a launch network
    /// backoff; null otherwise. Cleared by the claim that ends the wait. The one thing
    /// <see cref="Handlers.TaskDecider.Claim"/> and the dispatcher's queue read both decide from,
    /// through <see cref="Handlers.TaskDecider.IsPastLaunchNetworkBackoff"/>.
    /// </summary>
    public DateTimeOffset? LaunchNetworkRetryNotBefore { get; private set; }

    public Guid? ClaimedByNodeId { get; private set; }

    /// <summary>
    /// The ledger record's own holder (idea 202383dc, A3b) — the node currently responsible for
    /// shepherding this task, mirrored locally from whatever <see cref="TaskClaimed"/> most
    /// recently landed (this node's own claim, or a replicated one from another node, applied
    /// identically). Unlike <see cref="ClaimedByNodeId"/>, this is never cleared by
    /// <see cref="Apply(TaskRequeued)"/> or any other give-back that merely returns the task to
    /// the queue for another lap of its own follow-up cycle: it survives past <see cref="TaskState.Claimed"/>
    /// into <see cref="TaskState.Done"/>/<see cref="TaskState.Blocked"/>, which is exactly the
    /// window closeout, review re-request, merge and follow-up dispatch need a durable "is this
    /// still ours" answer for. Cleared only by <see cref="Apply(Events.TaskHolderReleased)"/> —
    /// true completion, <c>h9k task abandon</c>, or the sweep that finds this node's own run gone;
    /// never <c>h9k task release</c>, which stays scoped to an interactive claim and never writes
    /// this field in the first place.
    /// </summary>
    public Guid? HolderNodeId { get; private set; }

    /// <summary>Mirrors <see cref="TaskClaimed.OwnerRootFingerprint"/> for whichever node <see cref="HolderNodeId"/> names.</summary>
    public string? HolderOwnerRootFingerprint { get; private set; }

    /// <summary>When the current holder took over — <see cref="TaskClaimed.ClaimedAt"/> of the claim that set <see cref="HolderNodeId"/>.</summary>
    public DateTimeOffset? HolderSince { get; private set; }

    /// <summary>
    /// Who <see cref="HolderNodeId"/> named immediately before the most recent
    /// <see cref="Apply(Events.TaskHolderReleased)"/> cleared it — never itself cleared by a
    /// release, only consumed and reset by the next <see cref="Apply(TaskClaimed)"/>. On the
    /// platform's own handoff path (a lease expiry appends <c>TaskRequeued</c> and
    /// <c>TaskHolderReleased</c> together, ahead of any other node's claim), <see cref="HolderNodeId"/>
    /// is already null by the time that claim lands, so the handoff-reset check in
    /// <see cref="Apply(TaskClaimed)"/> reads this field instead — the one place that still
    /// remembers who held the task a moment before it did (adversarial review, this branch's fix
    /// cycle: the reset keyed on the live <see cref="HolderNodeId"/> alone never fired on that
    /// path, since the release always lands first).
    /// </summary>
    private Guid? _lastReleasedHolderNodeId;

    /// <summary>
    /// Whether the current claim is an operator working the task interactively (h9k task drive)
    /// rather than a node's headless dispatch. An interactive claim carries no <c>TaskLease</c>
    /// document — no liveness lease, no heartbeat reclaim (AGENTS.md) — and is represented on the
    /// SAME <see cref="TaskState.Claimed"/> state and <see cref="TaskClaimed"/> event a node's
    /// claim uses, discriminated only by <see cref="ClaimedByNodeId"/> carrying the sentinel
    /// <see cref="Guid.Empty"/> ("a human, not a machine") rather than a real registered node's
    /// id — chosen deliberately so the whole existing claim/complete/fail/requeue state machine,
    /// and the generation fence built on <see cref="LeaseGeneration"/>, apply unchanged, and so
    /// <see cref="Guid.Empty"/> never collides with a node id a real node registers with
    /// (<c>NodeBootstrap</c> always mints one via <c>DomainId.New()</c>, never the empty guid).
    /// </summary>
    public bool IsInteractiveClaim => ClaimedByNodeId == Guid.Empty;

    /// <summary>
    /// A recorded, task-level fact (task: interactive mode becomes a recorded property of the
    /// task, design ruling R2 — "interactive mode is a property of the task, not of the claim")
    /// distinct from <see cref="IsInteractiveClaim"/>: that reads true only while the CURRENT
    /// claim carries the sentinel node id, and reverts on any give-back including
    /// <see cref="Apply(TaskRequeued)"/>/<see cref="Apply(TaskRetried)"/>/<see cref="Apply(TaskReopened)"/>;
    /// this stays true across <see cref="Apply(TaskRetried)"/>, <see cref="Apply(TaskReopened)"/>,
    /// and a <see cref="Apply(TaskRequeued)"/> given <c>--keep-interactive</c>, surviving exactly
    /// as long as the human who turned it on has not explicitly turned it off. Set true by
    /// <see cref="Apply(TaskClaimed)"/> whenever <see cref="TaskClaimed.InteractiveMode"/> says so
    /// (h9k task drive's claim always does, and so does a direct h9k task start, which is the human's
    /// own deliberate kick-off even though it launches headless; only the redispatch inside h9k task
    /// handback --now claims with the flag false) and never unset by any other claim — a plain node
    /// claim or an ordinary reclaim carries the flag false and leaves this alone rather than clearing
    /// it. Closeout reads it: while it is on, a pull request is reported on and left alone, and a
    /// pre-approved merge waits for the human (<see cref="Events.CloseoutReportRecorded"/>). The clearing acts are
    /// <see cref="Apply(TaskHandedBack)"/> (h9k task handback), a default
    /// <see cref="Apply(TaskRequeued)"/> (h9k task release, design ruling R6 amended 2026-09-05),
    /// and a default <see cref="Apply(TaskInteractiveClaimUnassigned)"/> (h9k task release
    /// --unassign, the same release ruling): all three are the human's own explicit act of
    /// returning the task to the machine, so headless dispatch stops gating phase boundaries for a
    /// human who walked away — <c>--keep-interactive</c> is the one stated exception on either
    /// form of release. Delivering
    /// (h9k task deliver) never touches this field at all — that command appends no
    /// <see cref="TaskAggregate"/> event of its own — which is exactly what lets a delivered run's
    /// review/fix/re-review/pull-request boundaries keep parking for the human under this flag.
    /// </summary>
    public bool InteractiveModeEnabled { get; private set; }

    /// <summary>
    /// Whether this task's run stops once, after automated review has settled and before its GitHub
    /// pull request opens, for its owner to read a short briefing, walk and run the branch, and then
    /// approve, change, or discard it (<c>h9k task add --human-gate</c>). Deliberately not
    /// <see cref="InteractiveModeEnabled"/>: that flag parks at every phase boundary and changes
    /// prompts and closeout, while this one wants exactly one stop. Settable and clearable on any
    /// live task whose pull request has not opened; no project or node default exists, because a
    /// default that is on is the bottleneck the gate is built to avoid.
    /// </summary>
    public bool HumanGate { get; private set; }

    /// <summary>The task this one was minted from by <c>h9k task add --evolved-from</c>, or null.</summary>
    public Guid? EvolvedFromTaskId { get; private set; }

    /// <summary>
    /// This task's own override of whether it takes the feedback step: true or false overrides the project's setting
    /// either way, null follows it. A scheduling fact like <see cref="QueuePriorityMarked"/>, outside the readiness contract.
    /// </summary>
    public bool? FeedbackStepOverride { get; private set; }

    /// <summary>
    /// Whether the task is held at its release point for its feedback step: Blocked with nothing left to wait for, until the
    /// step has ended. The one fact the claim doors, the dependency sweep, and the surfaces ask. Cleared by any outcome and by a
    /// dequeue, so a person taking the task out of the queue ends the hold.
    /// </summary>
    public bool FeedbackStepHeld { get; private set; }

    /// <summary>
    /// Whether the feedback step has begun for this task, which stays true for good: nothing starts a second step, whether
    /// the first released, requeued, or parked the task, and whether the task is queued again by the step or by a person.
    /// </summary>
    public bool FeedbackStepBegun { get; private set; }

    /// <summary>What the step recorded when it began: who the task was queued for and where it was placed, which the requeue restores. Null before it begins.</summary>
    public FeedbackStepStarted? FeedbackStep { get; private set; }

    /// <summary>The check session dispatched and not yet recorded, or null.</summary>
    public Guid? RunningFeedbackCheckSessionId { get; private set; }

    /// <summary>The check's newest dispatch, which says where and on what it ran.</summary>
    public FeedbackCheckDispatched? LatestFeedbackCheckDispatch { get; private set; }

    /// <summary>The check's newest recorded outcome, or null when none has ended.</summary>
    public FeedbackCheckRecorded? LatestFeedbackCheck { get; private set; }

    /// <summary>The plan that refines the task for the step, or null when the check released it or the step has not got that far.</summary>
    public Guid? FeedbackStepPlanId { get; private set; }

    /// <summary>How the step ended, or null while it has not.</summary>
    public FeedbackStepOutcomeRecorded? FeedbackStepResult { get; private set; }

    /// <summary>Whether the step is running: begun, and no outcome recorded.</summary>
    public bool FeedbackStepRunning => FeedbackStepBegun && FeedbackStepResult is null;

    /// <summary>
    /// Whether leaving the hold now would be the go the task's release point owes it: Blocked, with no unmet dependency and no
    /// remote stacked parent still to wait for. The question every door asks, kept in one place.
    /// </summary>
    private bool NothingLeftToWaitFor => _unmetDependencies.Count == 0 && !AwaitsRemoteStackedParent;

    /// <summary>
    /// Lands a task at its release point: held for the step when the step applies and has not begun (or is already holding
    /// it), Queued otherwise. The three doors that move a task from Blocked to Queued, <see cref="Apply(TaskAssigned)"/>,
    /// <see cref="Apply(TaskDependencyCompleted)"/>, and <see cref="Apply(RemoteStackedParentObserved)"/>, all end here, so a
    /// hold cannot be bypassed by whichever of them happens to be last.
    /// </summary>
    private void ReleaseOrHold(bool holdForFeedbackStep)
    {
        if (FeedbackStepHeld || (holdForFeedbackStep && !FeedbackStepBegun))
        {
            FeedbackStepHeld = true;
            State = TaskState.Blocked;
            return;
        }

        State = TaskState.Queued;
    }

    /// <summary>
    /// The latest handoff note the holding node left for whoever holds this task next (idea
    /// 202383dc, item 3) — the note's own source of truth, mirrored from
    /// <see cref="Events.TaskHandoffNoted"/>. Only ever the most recent one: a new note replaces
    /// the fields below wholesale rather than accumulating a history, since the record writer
    /// (<c>TaskRecordPublication.ComposeAsync</c>) composes the ledger's own field from exactly
    /// these four, the same way every other record field is composed fresh on every write.
    /// </summary>
    public string? HandoffNote { get; private set; }

    /// <summary>The claiming owner's cross-node root fingerprint of whoever left <see cref="HandoffNote"/>.</summary>
    public string? HandoffNoteAuthorOwnerRootFingerprint { get; private set; }

    /// <summary>The node id of whoever left <see cref="HandoffNote"/> — always this task's own holder at the moment it was left.</summary>
    public Guid? HandoffNoteAuthorNodeId { get; private set; }

    /// <summary>When <see cref="HandoffNote"/> was left.</summary>
    public DateTimeOffset? HandoffNoteAt { get; private set; }

    /// <summary>
    /// The node an owner-role member's forced <c>h9k task take --force</c> most recently overrode
    /// (idea 202383dc, item 4), or null when this task has never been taken over. Set by
    /// <see cref="Apply(Events.TaskHolderTakenOver)"/> from that event's own
    /// <see cref="Events.TaskHolderTakenOver.PreviousHolderNodeId"/> and never cleared afterward —
    /// unlike <see cref="HolderNodeId"/> itself, this is provenance about what happened, not a live
    /// lock, so <c>h9k task show</c>/<c>h9k status</c> can keep naming it long after the new holder
    /// has claimed, run, and finished.
    /// </summary>
    public Guid? TakenOverFromNodeId { get; private set; }

    /// <summary>The reason the operator gave for the most recent forced takeover; see <see cref="TakenOverFromNodeId"/>.</summary>
    public string? TakenOverReason { get; private set; }

    /// <summary>Who ran the most recent forced takeover; see <see cref="TakenOverFromNodeId"/>.</summary>
    public Guid? TakenOverByOwnerId { get; private set; }

    /// <summary>When the most recent forced takeover landed; see <see cref="TakenOverFromNodeId"/>.</summary>
    public DateTimeOffset? TakenOverAt { get; private set; }

    /// <summary>
    /// A member's outstanding cooperative claim request (idea 202383dc, item 5), or null when
    /// nothing is currently asked of this task's own holder. Set by
    /// <see cref="Apply(Events.TaskTakeRequested)"/>; cleared the moment it is answered, one way
    /// or the other — by <see cref="Apply(Events.TaskHolderReleased)"/> on a grant, or by
    /// <see cref="Apply(Events.TaskTakeRefused)"/> on a refusal.
    /// </summary>
    public Guid? PendingTakeRequestedByNodeId { get; private set; }

    /// <summary>See <see cref="PendingTakeRequestedByNodeId"/>'s own doc.</summary>
    public Guid? PendingTakeRequestedByOwnerId { get; private set; }

    /// <summary>See <see cref="PendingTakeRequestedByNodeId"/>'s own doc.</summary>
    public string? PendingTakeRequestedByOwnerFingerprint { get; private set; }

    /// <summary>The requester's own stated reason; see <see cref="PendingTakeRequestedByNodeId"/>'s own doc.</summary>
    public string? PendingTakeReason { get; private set; }

    /// <summary>See <see cref="Events.TaskTakeRequested.RequesterTrackerIdentity"/>'s own doc — carried here so it survives until whichever grant answers this request.</summary>
    public string? PendingTakeRequesterTrackerIdentity { get; private set; }

    /// <summary>When the request landed; see <see cref="PendingTakeRequestedByNodeId"/>'s own doc — <c>h9k task show</c>/<c>status</c> measure the take-timeout from this.</summary>
    public DateTimeOffset? PendingTakeRequestedAt { get; private set; }

    /// <summary>
    /// The teammate this review was last offered to (<see cref="Events.TaskOffered"/>), by owner
    /// root fingerprint, or null when no offer was made or the last one ended. A grant, a forced
    /// takeover, or the assignee changing clears it; a closed task keeps it recorded but
    /// <see cref="HasOpenOffer"/> reads false.
    /// </summary>
    public string? OfferedToOwnerFingerprint { get; private set; }

    /// <summary>Who made the offer in <see cref="OfferedToOwnerFingerprint"/>, by owner root fingerprint.</summary>
    public string? OfferedByOwnerFingerprint { get; private set; }

    /// <summary>The offering member's stated reason for the offer in <see cref="OfferedToOwnerFingerprint"/>.</summary>
    public string? OfferReason { get; private set; }

    /// <summary>When the offer in <see cref="OfferedToOwnerFingerprint"/> was made.</summary>
    public DateTimeOffset? OfferedAt { get; private set; }

    /// <summary>Whether an offer stands: one was made, nothing has ended it, and the review is not Done or Abandoned.</summary>
    public bool HasOpenOffer => OfferedToOwnerFingerprint is not null && !State.IsTerminal;

    /// <summary>
    /// Who a cooperative grant most recently released this task's ledger holder for (idea
    /// 202383dc, item 5) — provenance, like <see cref="TakenOverFromNodeId"/>, never cleared
    /// afterward so <c>h9k task show</c> can keep naming it once the requester has claimed.
    /// </summary>
    public Guid? LastGrantedToOwnerId { get; private set; }

    /// <summary>When the most recent cooperative grant landed; see <see cref="LastGrantedToOwnerId"/>.</summary>
    public DateTimeOffset? LastGrantedAt { get; private set; }

    /// <summary>The requester a cooperative refusal most recently answered; provenance, never cleared, see <see cref="LastGrantedToOwnerId"/>'s own doc.</summary>
    public Guid? LastTakeRefusedRequesterOwnerId { get; private set; }

    /// <summary>Why the most recent cooperative take request was refused; see <see cref="LastTakeRefusedRequesterOwnerId"/>.</summary>
    public string? LastTakeRefusedReason { get; private set; }

    /// <summary>When the most recent cooperative refusal landed; see <see cref="LastTakeRefusedRequesterOwnerId"/>.</summary>
    public DateTimeOffset? LastTakeRefusedAt { get; private set; }

    public Guid? CurrentRunId { get; private set; }
    public Guid? PendingQuestionId { get; private set; }
    public string? PullRequestUrl { get; private set; }
    /// <summary>Set while a follow-up run is pending: the next claim resumes this branch instead of cutting a new one.</summary>
    public string? FollowUpBranch { get; private set; }
    /// <summary>Why the pending follow-up run exists; the launcher picks the agent prompt from it.</summary>
    public FollowUpKind FollowUpKind { get; private set; } = FollowUpKind.Unknown;
    /// <summary>
    /// The pull request head closeout observed when it reopened this task for a ReviewFeedback or
    /// FailingChecks follow-up (task: a lap reviews only what it changed) — the launcher carries
    /// this onto the follow-up run's own RunDispatched as the seed for its opening Discovery
    /// cycle's diff instruction. Null for a Rebase follow-up, a manual reopen, or a task never
    /// reopened at all; see <see cref="TaskReopened.PullRequestHeadSha"/>'s own doc.
    /// </summary>
    public string? FollowUpPullRequestHeadSha { get; private set; }
    /// <summary>
    /// The commit a pending <see cref="FollowUpKind.StackReplay"/> follow-up must replay this
    /// branch <em>from</em> — see <see cref="TaskReopened.StackReplayUpstreamCommit"/>'s own doc.
    /// Null for every other follow-up kind and for a task never reopened at all.
    /// </summary>
    public string? StackReplayUpstreamCommit { get; private set; }
    /// <summary>
    /// The commit a pending <see cref="FollowUpKind.StackReplay"/> follow-up must replay this
    /// branch <em>onto</em> — see <see cref="TaskReopened.StackReplayOntoCommit"/>'s own doc.
    /// Null for every other follow-up kind and for a task never reopened at all.
    /// </summary>
    public string? StackReplayOntoCommit { get; private set; }
    /// <summary>
    /// The human CHANGES_REQUESTED reviews a pending
    /// <see cref="FollowUpKind.ReviewRequestedChanges"/> follow-up is answering — see
    /// <see cref="TaskReopened.ChangesRequestedReviews"/>'s own doc. Empty for every other
    /// follow-up kind and for a task never reopened at all.
    /// </summary>
    public IReadOnlyList<ChangesRequestedReview> ChangesRequestedReviews { get; private set; } = [];
    /// <summary>
    /// Set while a human-requested retry of a failed task is pending (Decisions Log #25):
    /// the failed run's branch, resumed by the next claim when it still exists — the
    /// launcher starts clean from the base branch when it is gone (or when this is null).
    /// </summary>
    public string? RetryBranch { get; private set; }

    /// <summary>
    /// True exactly when <see cref="RetryBranch"/> was set because a claim resumed this task's
    /// latest run from a NODE OTHER than the one that dispatched it — never for an ordinary
    /// human-requested retry or handback on the same node (idea 202383dc, piece C's residual: "a
    /// node that claims a task whose latest run was on another node resumes that run's branch").
    /// <see cref="Handlers.TaskDecider.Claim"/>'s own <c>resumesBranch</c> parameter is the only
    /// writer. The one consumer, <c>RunLauncher.CheckoutFreshOrRetryAsync</c>, reads this to
    /// decide whether a branch missing both locally and on origin fails the run loudly by name
    /// (this case) or falls back to a clean cut the way an ordinary retry's missing branch always
    /// has (every other case) — silently starting over would quietly abandon a foreign node's own
    /// work instead of surfacing that it is gone. Cleared everywhere <see cref="RetryBranch"/>
    /// itself is.
    /// </summary>
    public bool RetryBranchResumesForeignNode { get; private set; }

    /// <summary>
    /// True once a claim lands on this task from a node other than the one that held it a moment
    /// before, while a run was still in flight for it (idea 202383dc, piece C's residual,
    /// criterion 3) — the same cross-node handoff <see cref="Apply(TaskClaimed)"/> already detects
    /// to reset this task's obstruction bookkeeping, recorded here as its own durable fact so
    /// <c>CloseoutEngine.TryReplayStackedChildAsync</c> can read it: a stacked child taken over
    /// this way parks instead of auto-replaying, trigger "a stacked in-flight task changes
    /// holder" — the new holder's own node has none of the review or build context the previous
    /// node's agent built up, so a mechanical replay run here would be reasoning about a stack it
    /// never watched. Cleared explicitly by a human's own manual reopen (<see cref="Apply(TaskReopened)"/>'s
    /// non-automatic branch, which is what h9k pr resolve triggers) and by <see cref="Apply(TaskResolved)"/>
    /// (h9k task resolve) — both call <see cref="ResetAutomaticCloseoutState"/> too, but that shared
    /// reset does not clear this flag itself, because an ordinary automatic <see cref="Apply(TaskCompleted)"/>
    /// calls it too, whenever a run lands on a fresh pull request, and must not disarm the park by
    /// that route.
    /// </summary>
    public bool ResumedAfterHolderChange { get; private set; }

    /// <summary>
    /// The branch this node most recently force-with-lease pushed for this task, or null before its
    /// first push — the durable half of the force-with-lease push guard fix (origin incident,
    /// 2026-09-15; see <see cref="Events.TaskBranchPushed"/>'s own doc). Read back by
    /// <c>PullRequestOpener</c> before its own next push and compared against origin's current tip
    /// so a branch reflog wiped by an unrelated session's history surgery in the shared repository
    /// cannot make the guard refuse a tip this node itself already pushed.
    /// </summary>
    public string? LastPushedBranch { get; private set; }

    /// <summary>See <see cref="LastPushedBranch"/> — the commit that push landed at.</summary>
    public string? LastPushedBranchTip { get; private set; }

    /// <summary>
    /// The run whose completion put <see cref="PullRequestUrl"/> on the task: the run closeout
    /// watches the pull request through. Unlike <see cref="CurrentRunId"/>, it survives a reopen and
    /// the interactive claim that follows one (<c>h9k task drive</c> at the PR stage), which is how
    /// closeout tells the run it must keep watching, and not retire, from a run that has been
    /// superseded, and how <see cref="Events.InteractiveClaimReturnedToPullRequest"/> names the run
    /// that becomes current again. Null until a completion carries a pull request.
    /// </summary>
    public Guid? PullRequestRunId { get; private set; }

    /// <summary>
    /// Automatic (monitor-driven) reopens since the last human-initiated one — the
    /// lifetime-ceiling counter for PR closeout (Decisions Log #22, backlog 45). A manual
    /// reopen resets it: the human asking for another attempt restores the automatic budget.
    /// </summary>
    public int CloseoutAttempts { get; private set; }

    /// <summary>
    /// Automatic stacked rebases spent since the last human-initiated reopen — the rebase
    /// budget for a stacked child (task: a stacked pull-request edge exists as an explicit opt-in
    /// dependency), bounded by <c>DaemonOptions.MaxStackReplayRuns</c> and reset by a manual reopen
    /// exactly as <see cref="CloseoutAttempts"/> is.
    /// <para>
    /// Two things spend it, and one budget covers both because both answer the same cause — the
    /// parent's branch moving, which this task neither caused nor can prevent. A replay follow-up
    /// run closeout dispatches once the child's pull request is open
    /// (<see cref="Events.TaskReopened"/> with <see cref="FollowUpKind.StackReplay"/>), and a
    /// checkpoint rebase the review loop performs inside a run that has not opened one yet
    /// (<see cref="Events.StackedCheckpointRebased"/>, task: a stacked child absorbs its parent's
    /// post-delivery churn safely). The name still says "replays" because that is what the
    /// dispatched half is and what <c>DaemonOptions.MaxStackReplayRuns</c> is named for; a park
    /// message past the cap says "rebase(s)", which is the honest word for the mixture.
    /// </para>
    /// <para>
    /// Counted separately, and deliberately NOT added to <see cref="CloseoutAttempts"/>: a replay
    /// is not a lap on an obstruction of this task's own — it is the parent's branch moving, which
    /// this task neither caused nor can prevent. Folding it into the lifetime ceiling would let a
    /// parent that force-pushes half a dozen times spend the child's whole review budget before a
    /// single one of the child's own review laps ever ran.
    /// </para>
    /// </summary>
    public int StackReplaysDispatched { get; private set; }

    /// <summary>
    /// This task's most recent automatic reopen's obstruction identity — the failing check
    /// name, or the exact set of unresolved review-thread ids, at the moment of dispatch
    /// (Decisions Log #80, backlog 45). Compared against the NEXT automatic decision's own
    /// obstruction: the same key means the lap made no progress and counts against
    /// <see cref="ConsecutiveObstructionLaps"/>; a different key means something cleared, so
    /// the count restarts at the new obstruction's first lap. Null before any automatic
    /// reopen, and after a manual one wipes the slate.
    /// </summary>
    public string? LastAutomaticObstructionKey { get; private set; }

    /// <summary>
    /// Consecutive automatic laps spent on <see cref="LastAutomaticObstructionKey"/> without
    /// clearing it — the progress-based cap (DaemonOptions.MaxCloseoutLapsPerObstruction),
    /// deliberately separate from the lifetime ceiling <see cref="CloseoutAttempts"/> already
    /// tracks (Decisions Log #80, backlog 45).
    /// </summary>
    public int ConsecutiveObstructionLaps { get; private set; }

    /// <summary>
    /// Every lap's obstruction summary, oldest first — the lap history a lifetime-ceiling
    /// park names, so the human sees what the machine already tried before spending their
    /// own attention (Decisions Log #80, backlog 45). Cleared on a manual reopen along with
    /// the counter it explains.
    /// </summary>
    private readonly List<string> _automaticLapHistory = [];
    public IReadOnlyList<string> AutomaticLapHistory => _automaticLapHistory;

    /// <summary>
    /// Human-started unresolved review-thread ids observed at the most recent automatic
    /// dispatch decision — what the next decision diffs against to recognize a newly opened
    /// human thread, one of the two mechanical human-engagement signals that grants a lap
    /// regardless of the progress cap (Decisions Log #80, backlog 45).
    /// </summary>
    private readonly List<string> _knownHumanReviewThreadIds = [];
    public IReadOnlyList<string> KnownHumanReviewThreadIds => _knownHumanReviewThreadIds;

    /// <summary>
    /// The same threads <see cref="KnownHumanReviewThreadIds"/> names, with the opener's login and
    /// the link to each (task: a review-feedback follow-up never answers a human reviewer in the
    /// owner's name on its own). This is the provider-observed answer to "did a PERSON open this
    /// thread", which is what <c>h9k pr reply</c> refuses on and what a park shows the operator so
    /// they can read the thread before approving a reply to it.
    /// <para>
    /// Empty wherever the dispatch recorded no detail — a manual reopen, or a reopen recorded
    /// before the field existed. Empty is read as "nothing observed", so the posting path refuses
    /// nothing on its strength: absence of an observation is never an observation of absence, and
    /// the prompt's own rule still stands over the session either way.
    /// </para>
    /// </summary>
    private readonly List<ReviewThreadReference> _knownHumanReviewThreads = [];
    public IReadOnlyList<ReviewThreadReference> KnownHumanReviewThreads => _knownHumanReviewThreads;

    /// <summary>
    /// Every piece of non-member feedback closeout has held for the owner, by its key (a review's url
    /// or a thread's node id), in whatever status the owner and GitHub have since left it (task: a
    /// changes-requested review or an unresolved review thread from someone outside the roster never
    /// dispatches a build lap). Kept for the life of the task rather than cleared on a reopen: the
    /// entry is what makes a poll raise one item per piece of feedback, however many polls observe it.
    /// </summary>
    private readonly Dictionary<string, NonMemberFeedbackItem> _nonMemberFeedback = [];
    public IReadOnlyDictionary<string, NonMemberFeedbackItem> NonMemberFeedback => _nonMemberFeedback;

    /// <summary>
    /// How many read-only feedback evaluators this task has ever dispatched, across every item and
    /// every re-raise of one. Closeout compares it with the daemon's per-task allowance, so a stranger
    /// opening fifty threads buys at most that many billed sessions; it is derived from the stream, so
    /// a restart cannot reset it.
    /// </summary>
    public int NonMemberEvaluatorsDispatched { get; private set; }

    /// <summary>
    /// How many read-only closeout triage sessions this task has ever dispatched, across every thread
    /// set. Closeout compares it with the daemon's per-task allowance, and it is derived from the
    /// stream, so a restart cannot reset it.
    /// </summary>
    public int CloseoutTriagesDispatched { get; private set; }

    private readonly Dictionary<string, CloseoutTriage> _closeoutTriages = [];

    /// <summary>Where the triage of each set of unresolved threads closeout has seen stands, by the set's key.</summary>
    public IReadOnlyDictionary<string, CloseoutTriage> CloseoutTriages => _closeoutTriages;

    /// <summary>
    /// The newest assessed triage report no lap has been handed yet. The first reopen after it lands
    /// carries it (<see cref="TaskReopened.TriageReportPath"/>) and clears it, so the lap an
    /// <c>h9k pr resolve</c> dispatches reads what the analysis found, and a later lap does not
    /// re-read a report about threads it was not dispatched for. A report that lands after the task
    /// has been handed back (the interactive flag already off) is recorded on its thread set but is
    /// never held here, for the same reason.
    /// </summary>
    public string? UnreadTriageReportPath { get; private set; }

    /// <summary>
    /// The triage report the latest reopen handed its lap (<see cref="TaskReopened.TriageReportPath"/>). A
    /// reopen consumes <see cref="UnreadTriageReportPath"/>, so this is what lets an interactive claim
    /// taken on the pull request and returned without delivering (<see cref="Events.InteractiveClaimReturnedToPullRequest"/>)
    /// put the report back: nobody acted on it.
    /// </summary>
    public string? FollowUpTriageReportPath { get; private set; }

    public void Apply(CloseoutTriageDispatched @event)
    {
        CloseoutTriagesDispatched++;
        _closeoutTriages[@event.ThreadSetKey] = new CloseoutTriage(
            @event.ThreadSetKey, FeedbackEvaluationStatus.Running, @event.ThreadCount, @event.SessionId,
            @event.ReportPath, 0, 0, 0, null, @event.DispatchedAt);
    }

    public void Apply(CloseoutTriageRecorded @event)
    {
        _closeoutTriages.TryGetValue(@event.ThreadSetKey, out CloseoutTriage? current);
        bool lands = @event.Outcome == FeedbackEvaluationStatus.PastCap
            ? current is null
            : current is { Status.Value: "Running" } && current.SessionId == @event.SessionId;
        if (!lands)
        {
            return;
        }

        _closeoutTriages[@event.ThreadSetKey] = (current ?? new CloseoutTriage(
            @event.ThreadSetKey, FeedbackEvaluationStatus.Unknown, 0, null, null, 0, 0, 0, null, @event.RecordedAt)) with
        {
            Status = @event.Outcome,
            Fix = @event.Fix,
            Decline = @event.Decline,
            Route = @event.Route,
            Reason = @event.Reason,
            ReportPath = @event.ReportPath ?? current?.ReportPath,
            RecordedAt = @event.RecordedAt,
        };
        // Kept as the unread report only while a human still drives the task: a triage that finishes after
        // the go (a reopen or a cleared flag) is about threads the lap that go dispatched has already been
        // handed, and parking it here would seed a later, unrelated lap with it.
        if (@event.Outcome == FeedbackEvaluationStatus.Assessed && InteractiveModeEnabled)
        {
            UnreadTriageReportPath = @event.ReportPath ?? current?.ReportPath;
        }
    }

    /// <summary>
    /// What the review-feedback lap may read of the pull request's unresolved threads — see
    /// <see cref="TaskReopened.ReviewReadScope"/>'s own doc. Set by the latest reopen and kept across
    /// the lap's own completion, the way <see cref="KnownHumanReviewThreads"/> is: a manual
    /// <c>h9k pr resolve</c> reads it from a task that is Done by then. Null for a task never reopened,
    /// which reads as a scope with nothing in it.
    /// </summary>
    public ReviewReadScope? ReviewReadScope { get; private set; }

    /// <summary>Reviewers with a pending review request, observed at the most recent automatic dispatch decision.</summary>
    private readonly List<string> _knownPendingReviewRequestLogins = [];
    public IReadOnlyList<string> KnownPendingReviewRequestLogins => _knownPendingReviewRequestLogins;
    public DateTimeOffset AddedAt { get; private set; }
    public Guid AddedByOwnerId { get; private set; }

    /// <summary>The idea this task was promoted from; null when it was written directly (Decisions Log #35).</summary>
    public Guid? SourceIdeaId { get; private set; }

    /// <summary>
    /// The epic this task belongs to, or null when ungrouped (Decisions Log #100).
    /// Independent of <see cref="SourceIdeaId"/>: membership and provenance are separate
    /// records, and a task belongs to at most one epic at a time.
    /// </summary>
    public Guid? EpicId { get; private set; }

    /// <summary>
    /// Whose work this is. Set by the explicit human act of assignment and read by the claim
    /// guard: a node claims only its own owner's tasks (Decisions Log #34). Null until
    /// assigned, and null again after unassign.
    /// </summary>
    public Guid? AssignedOwnerId { get; private set; }

    /// <summary>
    /// <see cref="AssignedOwnerId"/>'s own cross-node root fingerprint, set by a cooperative grant
    /// (<see cref="Apply(Events.TaskHolderReleased)"/>) and, since idea f72138e1, by an ordinary
    /// assignment too (<see cref="Apply(Events.TaskAssigned)"/>, mirroring
    /// <see cref="TaskAssigned.AssignedOwnerRootFingerprint"/>) — both are the assigning node's own
    /// statement of who it means, and a task assigned on one node of an owner must be claimable by
    /// every other node of that same owner (idea f72138e1: <c>h9k task queue</c> on one node left
    /// the free slot on a second node of the same owner silently unclaimed for ten minutes). Cleared
    /// by every other door onto <see cref="AssignedOwnerId"/> — an unassign, a forced takeover — so
    /// a stale fingerprint from an earlier assignment never survives to misdescribe a later,
    /// unrelated one. Never itself the security decision: this aggregate has no way to look up
    /// whether <see cref="AssignedOwnerId"/> is an owner any given reading node actually knows
    /// locally (Owner events are OwnerScoped and never replicate), so <see cref="AssignedOwnerId"/>
    /// stays exactly what the event self-declared even when this field is set. The daemon's own
    /// dispatch claim gate is where the two are actually compared, with the one piece of local
    /// knowledge only it has: this node's own owner root fingerprint. Null for every event written
    /// before this field existed, in which case the claim gate falls back to comparing
    /// <see cref="AssignedOwnerId"/> against the claiming node's own local owner id.
    /// <para>
    /// Mirroring the fingerprint on every ordinary assignment, not only a grant, widens a known,
    /// accepted blast radius (independent pre-PR review, idea f72138e1's own fix cycle, conformance
    /// and adversarial lenses): a node that rewrites its own owner root — <c>h9k project join</c>
    /// onto a real owner after standalone bring-up self-created one, the platform's own onboarding
    /// path — strands every task it queued for itself under the old root, since the claim gate
    /// compares the fingerprint alone once one is recorded and the recorded value is now stale. This
    /// is deliberate, not an oversight: the fingerprint deciding unconditionally once present is
    /// exactly what keeps a forged Guid from bypassing it (idea 20723ef8, Decisions Log #231) —
    /// falling back to <see cref="AssignedOwnerId"/> whenever it matches this node's own would
    /// reopen that hole, since a hostile peer can already observe another owner's real
    /// <see cref="AssignedOwnerId"/> off a replicated <see cref="TaskAssigned"/> event and replay it
    /// with a fingerprint of its own choosing. The remedy is the same one a mismatched cooperative
    /// grant already had: unassign and reassign under the new root. This only ever bites once per
    /// node, at the standalone-to-joined transition, not in steady-state use.
    /// </para>
    /// </summary>
    public string? AssignedOwnerFingerprint { get; private set; }

    /// <summary>
    /// Who holds this task at any stage, separate from the go signal: a member lays hold of a Draft
    /// or Published task (<see cref="Events.TaskAssigneeSet"/>) without dispatching it.
    /// <see cref="AssignedOwnerId"/> keeps meaning "queued for", which dispatch, closeout and the
    /// Jira retry sweep read, so whenever <see cref="AssignedOwnerId"/> is set this equals it:
    /// every door that sets or clears <see cref="AssignedOwnerId"/> sets or clears the assignee the
    /// same way, which is what makes a stream written before this field existed project the same
    /// owner it always did. Null means nobody has laid hold of the task, and
    /// <see cref="Handlers.TaskOwnerRule"/> falls back to the creator. Read by every surface that
    /// asks whose a task is (the CLI guard, the board, the orchestrator feed, auto-pr-review
    /// coverage, and the receive gate).
    /// </summary>
    public Guid? AssigneeOwnerId { get; private set; }

    /// <summary>
    /// <see cref="AssigneeOwnerId"/>'s own cross-node root fingerprint, mirroring
    /// <see cref="AssignedOwnerFingerprint"/> exactly wherever <see cref="AssignedOwnerId"/> is set
    /// (a legacy add and a forced takeover record none, an ordinary assignment and a cooperative
    /// grant record the event's own), and the fingerprint <see cref="Events.TaskAssigneeSet"/>
    /// carries otherwise.
    /// </summary>
    public string? AssigneeOwnerFingerprint { get; private set; }

    /// <summary>
    /// Advisory dispatch placement narrower than <see cref="AssignedOwnerId"/> (idea 202383dc: an
    /// owner can place a task on one of their own nodes rather than leaving it to whichever of
    /// their nodes' dispatchers gets there first). Null means unplaced — every node of the granted
    /// owner may claim it, exactly as dispatch behaved before this feature existed. Set by
    /// <see cref="Apply(TaskAssigned)"/> from <see cref="TaskAssigned.PlacedOnNodeId"/>; retargeted
    /// to the taker's own node by <see cref="Apply(Events.TaskHolderTakenOver)"/> and a cooperative
    /// grant's own <see cref="Apply(TaskHolderReleased)"/>, but only when a placement already
    /// named some node — so a takeover or a grant retires an existing placement without a second
    /// command, while a task nobody ever placed stays unplaced and keeps every node of the granted
    /// owner able to claim it. The one exception is a grant between two nodes of one owner, which
    /// records its own <see cref="TaskPlacementChanged"/> naming the grantee
    /// (<see cref="Handlers.TaskDecider.PlaceGrantWithinOwner"/>) so the granting node never claims
    /// it back; cleared by
    /// <see cref="Apply(TaskUnassigned)"/> and <see cref="Apply(TaskInteractiveClaimUnassigned)"/>,
    /// the same two doors that clear <see cref="AssignedOwnerFingerprint"/>. Never itself the
    /// security decision: <see cref="AssignedOwnerFingerprint"/> (or, absent one,
    /// <see cref="AssignedOwnerId"/>) already decided whose work this is — this only narrows which
    /// of that owner's own nodes claims it, so an interactive claim (<c>h9k task drive</c>,
    /// <c>h9k task start</c>) and a forced takeover are never gated on it, only the daemon's own
    /// headless dispatch claim is (<see cref="Handlers.TaskDecider.Claim"/>).
    /// </summary>
    public Guid? PlacedOnNodeId { get; private set; }

    private readonly List<string> _acceptanceCriteria = [];
    public IReadOnlyList<string> AcceptanceCriteria => _acceptanceCriteria;

    /// <summary>The tasks this one waits on; declared at creation or revised in Draft.</summary>
    private readonly List<Guid> _blockedBy = [];
    public IReadOnlyList<Guid> BlockedBy => _blockedBy;

    /// <summary>
    /// The one blocker this task is <em>stacked on</em>, or null when it is stacked on nothing —
    /// which is every task's default (task: a stacked pull-request edge exists as an explicit
    /// opt-in dependency). Always a member of <see cref="BlockedBy"/>, an invariant
    /// <see cref="Handlers.TaskDecider.Add"/> and <see cref="Handlers.TaskDecider.Revise"/> enforce
    /// rather than repair, so a stacked edge is always <em>also</em> a dependency edge and the
    /// cycle detection at publish sees it without knowing it is stacked.
    /// <para>
    /// Null is never a stand-in for "probably stacked": the tool never infers a stacked edge from
    /// an ordinary blocked-by (Brian's cohesion ruling, 2026-08-28 — a stacked edge is reserved for
    /// tasks cohesive in feature set, and the declaration is always a human's).
    /// </para>
    /// </summary>
    public Guid? StackedOnTaskId { get; private set; }

    /// <summary>
    /// Whether <paramref name="dependencyId"/> is the blocker this task is stacked on, rather than
    /// one it is merely blocked by. The single question every stacked-aware rule asks.
    /// </summary>
    public bool IsStackedOn(Guid dependencyId) =>
        StackedOnTaskId is { } parentId && parentId == dependencyId;

    /// <summary>
    /// The pull request this task is stacked on when its parent lives on GitHub rather than in this
    /// install's records, or null when it is not stacked that way — which is every task's default
    /// (task: a stacked child can stand on a pull request another install owns).
    /// <see cref="StackedOnTaskId"/>'s alternative, never its companion: exactly one of the two can
    /// be set, an invariant <see cref="Handlers.TaskDecider.VetStackedEdge"/> enforces rather than
    /// repairs.
    /// <para>
    /// It carries no <see cref="BlockedBy"/> edge, and cannot: there is no local task to name, so
    /// there is nothing for the publish-time cycle walk or the unmet-dependency bookkeeping to see.
    /// What holds the child instead is <see cref="RemoteStackedParentState"/> — the last thing the
    /// closeout watcher's sweep actually observed about that pull request.
    /// </para>
    /// </summary>
    public int? StackedOnPullRequestNumber { get; private set; }

    /// <summary>Whether this task's parent is a pull request on GitHub rather than a local task.</summary>
    public bool IsStackedOnRemotePullRequest => StackedOnPullRequestNumber is > 0;

    /// <summary>
    /// The last state the sweep observed that pull request in, or <see cref="RemoteParentState.Unknown"/>
    /// when it has never been looked at (or every look so far failed). Never a guess: an unobserved
    /// parent reads as unknown, and the child waits.
    /// </summary>
    public RemoteParentState RemoteStackedParentState { get; private set; } = RemoteParentState.Unknown;

    /// <summary>The branch that pull request opens FROM, as last observed — what this child's own branch is cut from.</summary>
    public string RemoteStackedParentHeadBranch { get; private set; } = string.Empty;

    /// <summary>That head branch's commit, as last observed; blank when none was reported.</summary>
    public string RemoteStackedParentHeadCommit { get; private set; } = string.Empty;

    /// <summary>The branch that pull request opens INTO, as last observed — read, never assumed to be the project's own.</summary>
    public string RemoteStackedParentBaseBranch { get; private set; } = string.Empty;

    /// <summary>That pull request's own URL, as last observed; blank when none was reported.</summary>
    public string RemoteStackedParentUrl { get; private set; } = string.Empty;

    /// <summary>
    /// The issue or tracker item that pull request says it closes, or null when it names none —
    /// which is an ordinary shape, not a gap. <c>h9k task show</c> names a local task carrying the
    /// same reference when one exists, and says nothing when none does.
    /// </summary>
    public ExternalReference? RemoteStackedParentWorkItem { get; private set; }

    /// <summary>
    /// When the reading above was taken, or null when the parent has never been observed at all.
    /// The honest half of "last observed state" — and honest about its own limit: a sweep that
    /// re-reads an unchanged pull request appends nothing
    /// (<see cref="Events.RemoteStackedParentObserved"/>'s own doc), so this is when the reading
    /// last CHANGED, not when the sweep last looked. A parent stable all afternoon carries this
    /// morning's timestamp with nothing wrong.
    /// </summary>
    public DateTimeOffset? RemoteStackedParentObservedAt { get; private set; }

    /// <summary>What that look saw, in a sentence — the log's account and the task surface's.</summary>
    public string? RemoteStackedParentDetail { get; private set; }

    /// <summary>
    /// Why a human is needed rather than more patience, or null when nothing here needs one. Set
    /// only where the parent pull request can no longer become a base this child builds on — it
    /// closed unmerged — which is slice two's dead-parent rule one pull request over. A pull
    /// request that simply is not open yet is ordinary waiting and sets nothing.
    /// </summary>
    public string? RemoteStackedParentHoldReason { get; private set; }

    /// <summary>
    /// Whether the declared remote parent still holds this task back — the remote half of what
    /// <see cref="UnmetDependencies"/> answers for local blockers. False for every task that
    /// declared no remote parent, which is the unchanged rule.
    /// <para>
    /// Asked at exactly three doors — <see cref="Apply(TaskAssigned)"/>,
    /// <see cref="Apply(TaskDependencyCompleted)"/> and
    /// <see cref="Apply(Events.RemoteStackedParentObserved)"/>, the last of which asks it in both
    /// directions because it is the one door where the answer itself changes — and deliberately NOT
    /// at the four give-the-claim-back doors that share their shape (<see cref="Apply(TaskRequeued)"/>,
    /// <see cref="Apply(TaskReopened)"/>, <see cref="Apply(TaskHandedBack)"/>,
    /// <see cref="Apply(TaskRetried)"/>). Those four restore a snapshot frozen at assignment and
    /// never re-evaluate the parent, so asking a LIVE question there would be a stricter rule than
    /// the local edge's, not parity with it — and it would land a follow-up reopened for an
    /// unrelated cause (failing checks) in Blocked whenever the parent's pull request happened to
    /// read absent. A remote parent that dies after the child has delivered is answered by
    /// closeout's own ParentDead park, which is the designed path.
    /// </para>
    /// </summary>
    public bool AwaitsRemoteStackedParent =>
        IsStackedOnRemotePullRequest && !RemoteStackedParentState.ReleasesChild;

    /// <summary>
    /// The subset of <see cref="BlockedBy"/> that had not reached true closeout when this task
    /// was assigned, minus each one since observed complete. Empty on a Queued task by
    /// construction: emptying it is what moves Blocked -> Queued.
    /// </summary>
    private readonly List<Guid> _unmetDependencies = [];
    public IReadOnlyList<Guid> UnmetDependencies => _unmetDependencies;

    /// <summary>
    /// Blockers observed dead: they will never close out on their own. Oldest first, so the
    /// last entry is the newest observation — which is the one <see cref="DependencyFailureReason"/>
    /// carries.
    /// </summary>
    private readonly List<Guid> _deadDependencies = [];
    public IReadOnlyList<Guid> DeadDependencies => _deadDependencies;

    /// <summary>
    /// What was recorded about each dead blocker, kept per dependency rather than only as the
    /// newest one. The resolver reads it to answer two questions it cannot otherwise answer
    /// honestly: what reason survives when one of several dead blockers recovers, and whether
    /// a blocker that is still dead died a <em>different</em> death since it was last recorded
    /// (Decisions Log #61).
    /// </summary>
    private readonly Dictionary<Guid, string> _deadDependencyReasons = [];

    /// <summary>Why the newest dead dependency died, as observed — the reason the human reads.</summary>
    public string? DependencyFailureReason { get; private set; }

    /// <summary>
    /// What this task currently records about that blocker's death, or null when it records
    /// none. Null is "nothing recorded", never a stand-in for a death nobody observed.
    /// </summary>
    public string? RecordedDependencyFailure(Guid dependencyId) =>
        _deadDependencyReasons.GetValueOrDefault(dependencyId);

    private readonly List<Guid> _runIds = [];
    public IReadOnlyList<Guid> RunIds => _runIds;

    /// <summary>
    /// Whether a human has marked this task to take the next free dispatch slot regardless of
    /// assignment age (task 45136b29, idea fcaded0b's R7 ruling) — a recorded task-level fact,
    /// not a handback-only flag: <c>h9k task revise --queue-first</c> sets it directly, and
    /// <c>h9k task handback --first</c> sets it as part of handing a claim back. Cleared the
    /// moment the run it earned actually dispatches (<see cref="Apply(TaskClaimed)"/>), so it
    /// never outlives the turn it bought — and cleared the same way when the turn it was waiting
    /// for never comes: a task that reaches Done (<see cref="Apply(TaskCompleted)"/>,
    /// <see cref="Apply(TaskResolved)"/>) or Abandoned (<see cref="Apply(TaskAbandoned)"/>)
    /// without ever routing back through another claim would otherwise carry a marker set
    /// earlier in its life straight into a state nothing will ever dispatch again.
    /// </summary>
    public bool QueuePriorityMarked { get; private set; }

    /// <summary>
    /// The GitHub login this task's own auto-created reviewer assignment currently believes is
    /// requested (idea e5e98a33), or null when no assignment is currently on record — either
    /// because this task was never auto-created, or because the assignment was recalled. This is
    /// the poll's own comparison point (the <see cref="TaskReopened.KnownPendingReviewRequestLogins"/>
    /// pattern applied here): set by <see cref="Apply(Events.PullRequestReviewAssignmentObserved)"/>,
    /// cleared by <see cref="Apply(Events.PullRequestReviewAssignmentRecalled)"/>, so a withdrawn
    /// assignment is never re-observed as a fresh recall on every later poll.
    /// </summary>
    public string? AutoPrReviewAssigneeLogin { get; private set; }

    /// <summary>
    /// Whether this pr-review task's own mint was parked by the membership gate rather than
    /// assigned (security review idea 6be68ee2, finding 1): true the moment
    /// <see cref="Apply(Events.PullRequestReviewGateParked)"/> lands, alongside the deterministic
    /// facts <see cref="PrReviewGateParkedAuthorLogin"/> through <see cref="PrReviewGateParkedChangedFileCount"/>
    /// the park card names — never cleared afterward, since <c>h9k task queue</c> is the human go
    /// that ends the park and the fact that it once was one still explains why the task sat
    /// unassigned in the meantime.
    /// </summary>
    public bool PrReviewGateParked { get; private set; }

    /// <summary>GitHub's own reading of the pull request author's login at park time — the gate never matches on this, only <see cref="PrReviewGateParkedAuthorAccountId"/>.</summary>
    public string? PrReviewGateParkedAuthorLogin { get; private set; }

    /// <summary>
    /// The pull request's own author account id, matched against the project's own declared
    /// member ids. For a review-requested park this is the only signal the gate reads, so it is
    /// always what the gate actually matched against; for a mention-triggered park it is one of
    /// two signals the gate combines with the mentioning comment's own author (never recorded on
    /// this card — see <c>PullRequestReviewMentionObserved</c> and <c>h9k task show</c>'s own
    /// "Comment by" and "Tagged login" rows), so a park this field reads as a declared member can still have been
    /// caused by the comment's own author failing the gate instead.
    /// </summary>
    public long? PrReviewGateParkedAuthorAccountId { get; private set; }

    /// <summary>GitHub's own <c>authorAssociation</c> for the pull request at park time.</summary>
    public string? PrReviewGateParkedAuthorAssociation { get; private set; }

    /// <summary>The pull request's own head repository owner at park time.</summary>
    public string? PrReviewGateParkedHeadOwner { get; private set; }

    /// <summary>Whether the pull request's head is a fork of the base repository.</summary>
    public bool PrReviewGateParkedIsCrossRepository { get; private set; }

    /// <summary>Whether the repository read as private (or internal) at park time, or null when that read itself failed.</summary>
    public bool? PrReviewGateParkedIsPrivate { get; private set; }

    /// <summary>The pull request's own changed-file count at park time, when it was readable.</summary>
    public int? PrReviewGateParkedChangedFileCount { get; private set; }

    /// <summary>The project's own declared member account ids exactly as the gate read them at park time, beside <see cref="PrReviewGateParkedAuthorAccountId"/> for diagnosing a deleted-and-recreated account.</summary>
    public IReadOnlyList<long> PrReviewGateParkedMemberAccountIds { get; private set; } = [];

    /// <summary>Every current project member none of whose nodes had declared a GitHub account at park time.</summary>
    public IReadOnlyList<string> PrReviewGateParkedMembersWithoutDeclaredAccount { get; private set; } = [];

    /// <summary>The pull request's own title at park time, never the task's platform-authored <see cref="Objective"/> — see <see cref="Events.PullRequestReviewGateParked.Title"/>.</summary>
    public string? PrReviewGateParkedTitle { get; private set; }

    /// <summary>
    /// Whether this pr-review task's own pre-flight (idea 6be68ee2, finding 1, phase one) came
    /// back unsafe for its current head — true the moment
    /// <see cref="Apply(Events.PrReviewPreflightParked)"/> lands, alongside
    /// <see cref="PrReviewPreflightParkedSurfaces"/> through <see cref="PrReviewPreflightParkedReason"/>
    /// the park card names. Cleared by <see cref="Apply(TaskAssigned)"/>, the human go that ends
    /// the park (<c>h9k task queue</c>): that assignment's own next dispatch always runs a fresh
    /// pre-flight (<c>RunLauncher.EnsurePrReviewPreflightSafeAsync</c> never trusts a stale unsafe
    /// verdict), which either records a new, safe verdict or parks again — leaving this flag set
    /// past that point would show a stale "unsafe" card if the task later returned to
    /// <see cref="TaskState.Published"/> for an unrelated reason (independent pre-PR review, cycle
    /// 1, conformance lens).
    /// </summary>
    public bool PrReviewPreflightUnsafe { get; private set; }

    /// <summary>The executable surfaces the pre-flight's own diff read touched — see <see cref="PrReviewPreflightSurfaceMatcher"/>.</summary>
    public IReadOnlyList<string> PrReviewPreflightParkedSurfaces { get; private set; } = [];

    /// <summary>The exact pull-request head commit the pre-flight judged — see <see cref="Events.PrReviewPreflightParked.HeadRefOid"/>.</summary>
    public string PrReviewPreflightParkedHeadRefOid { get; private set; } = string.Empty;

    /// <summary>The pre-flight session's own marker verdict, verbatim.</summary>
    public string PrReviewPreflightParkedVerdict { get; private set; } = string.Empty;

    /// <summary>The pre-flight session's own stated reason, verbatim.</summary>
    public string PrReviewPreflightParkedReason { get; private set; } = string.Empty;

    /// <summary>
    /// True for exactly the one dispatch cycle after a pull-request review pre-flight (idea
    /// 6be68ee2, finding 1, phase one) dispatched to gate a mention follow-up's own checkout either
    /// comes back safe (<see cref="RequeueReason.PrReviewPreflightSafeMentionFollowUp"/>) or never
    /// reaches a verdict at all (<see cref="RequeueReason.PrReviewPreflightRetryMentionFollowUp"/>)
    /// — the signal <c>RunLauncher.LaunchAsync</c> reads, through its own
    /// <see cref="Projections.TaskDetails"/> mirror, to route back through
    /// <c>LaunchPrReviewMentionFollowUpAsync</c> instead of dispatching an ordinary full review; that
    /// method itself dispatches a fresh mention-flagged pre-flight when the retry reason means no
    /// safe verdict exists yet. Recomputed fresh on every <see cref="Apply(Events.TaskRequeued)"/>
    /// from that event's own reason alone, never accumulated, so any other requeue (a lease expiry,
    /// a run failure, an ordinary safe or retried pre-flight verdict) clears it the same way it was
    /// set. The one other way to set it is a <see cref="RequeueReason.LaunchNetworkRetry"/> that
    /// says the failed launch was a mention follow-up's own checkout
    /// (<see cref="Events.TaskRequeued.LaunchNetworkRetryMentionFollowUp"/>).
    /// </summary>
    public bool PendingMentionFollowUpAfterPreflight { get; private set; }

    /// <summary>
    /// The most recent GitHub comment that mentioned the install's login on this task's own pull
    /// request (idea 2f079bcd: a mention is auto-pr-review's second trigger), or null when none
    /// has ever been observed. Set by <see cref="Apply(Events.PullRequestReviewMentionObserved)"/>
    /// and never cleared afterward — a mention is provenance about a comment that was written,
    /// not a live condition a later event retracts the way a review-request assignment can be
    /// recalled. <c>h9k task show</c> reads these four fields to name the comment's id, author,
    /// body and time; the dedupe that stops the SAME comment id firing twice lives outside the
    /// stream, on <c>ObservedReviewMention</c>, since a fresh sweep has to answer "have I already
    /// acted on this" before it ever reads this task's stream at all.
    /// </summary>
    public string? LatestMentionCommentId { get; private set; }

    /// <summary>See <see cref="LatestMentionCommentId"/> — who WROTE the comment, never who it tagged; that is <see cref="LatestMentionTaggedLogin"/>.</summary>
    public string? LatestMentionAuthorLogin { get; private set; }

    /// <summary>
    /// See <see cref="LatestMentionCommentId"/> — the login the comment tagged, as the observing
    /// install derived it; null on a mention an older node recorded before the event carried it,
    /// which a reader must treat as unknown rather than as this install's own login.
    /// </summary>
    public string? LatestMentionTaggedLogin { get; private set; }

    /// <summary>See <see cref="LatestMentionCommentId"/>.</summary>
    public string? LatestMentionBody { get; private set; }

    /// <summary>See <see cref="LatestMentionCommentId"/>.</summary>
    public string? LatestMentionUrl { get; private set; }

    /// <summary>See <see cref="LatestMentionCommentId"/> — GitHub's own timestamp for the comment, not this install's poll time.</summary>
    public DateTimeOffset? LatestMentionCreatedAt { get; private set; }

    /// <summary>See <see cref="LatestMentionCommentId"/> — the numeric REST id, set only for an inline review-comment-thread reply, the one shape the REST reply endpoint's own <c>in_reply_to</c> accepts; null for every other comment shape, or a mention observed before this field existed.</summary>
    public long? LatestMentionCommentDatabaseId { get; private set; }

    /// <summary>
    /// Whether this task was minted to answer one GitHub comment on a pull request the install's own
    /// login authored (decision dce39370), rather than to review that pull request: set by the minting
    /// <see cref="Events.PullRequestReviewMentionObserved"/> and never cleared. Every dispatch of such
    /// a task, a retry and the one after a skipped or deferred launch included, is the bounded mention
    /// answer lap or nothing; it never runs the two-lens review.
    /// </summary>
    public bool AnswersMentionOnly { get; private set; }

    /// <summary>
    /// The state this task held immediately before the claim that started the current mention
    /// follow-up attempt, kept so <see cref="Events.PullRequestReviewMentionFollowUpSkipped"/> can
    /// give the claim back. A claim made while a pre-flight's own requeue was pending
    /// (<see cref="PendingMentionFollowUpAfterPreflight"/>) leaves it alone: that requeue is a
    /// stop on the way to the same follow-up, not the state the task held before it.
    /// </summary>
    public TaskState? StateBeforeLatestClaim { get; private set; }

    /// <summary>See <see cref="StateBeforeLatestClaim"/> — the run the task named as current before that claim.</summary>
    public Guid? CurrentRunIdBeforeLatestClaim { get; private set; }

    /// <summary>See <see cref="StateBeforeLatestClaim"/> — the node the task named as claiming it before that claim.</summary>
    public Guid? ClaimedByNodeIdBeforeLatestClaim { get; private set; }

    /// <summary>
    /// The run a human reviewer's own review lap is riding on (<c>h9k pr review</c>, Decisions
    /// Log #149), or null when no lap has ever been opened on this task. Never cleared by
    /// <see cref="Apply(Events.PullRequestReviewVerdictDelivered)"/>: the verdict ends the lap,
    /// and the pair of facts a reader wants afterwards is "a lap ran, on this run, and it ended
    /// with this verdict" — clearing the run would leave the verdict attributed to nothing.
    /// <para>
    /// <see cref="ReviewLapOpen"/> is the half that does close, and it is what the daemon's own
    /// startup adoption reads: a lap-dispatched run has no agent process of its own to check for
    /// liveness, so adoption must leave it alone rather than fail it as "dispatched but never
    /// started".
    /// </para>
    /// </summary>
    public Guid? ReviewLapRunId { get; private set; }

    /// <summary>Whether a review lap is open right now — true from <see cref="Apply(Events.PullRequestReviewLapOpened)"/> until the reviewer's verdict lands.</summary>
    public bool ReviewLapOpen { get; private set; }

    /// <summary>
    /// The read-only checkout THIS entry into the lap opened with, or null when it passed
    /// <c>--no-worktree</c> and read no code locally at all. Provenance of what the reviewer
    /// asked for, and deliberately never what anything releases:
    /// <c>RunDetails.WorktreePath</c> is the single place a checkout is named for every consumer
    /// that acts on one (<c>PrReviewEngine.FinalizeAsync</c>,
    /// <c>RunLauncher.CleanUpPreviousPrReviewWorktreesAsync</c>). The two can therefore disagree
    /// in exactly one direction, and harmlessly: a re-entry passing <c>--no-worktree</c> over a
    /// run that does have a checkout nulls this while the run keeps naming it, so the checkout is
    /// still released. The other direction cannot happen — <c>h9k pr review</c> refuses to cut a
    /// checkout for a run that records none, precisely so nothing is ever left named only here.
    /// </summary>
    public string? ReviewLapWorktreePath { get; private set; }

    /// <summary>
    /// The verdict the reviewer submitted to GitHub at the end of their lap, or
    /// <see cref="ReviewerVerdict.Unknown"/> when no lap has ever delivered one — including on
    /// a pr-review task closed the older way, with <c>h9k review resolve --merge-ready</c> and
    /// nothing posted to the pull request at all.
    /// </summary>
    public ReviewerVerdict ReviewerVerdict { get; private set; } = ReviewerVerdict.Unknown;

    /// <summary>
    /// Whether this pr-review task's posted review is being followed through — true from
    /// <see cref="Apply(Events.PullRequestReviewFollowThroughOpened)"/> until the task reaches
    /// Done or a human walks away from it (task: a pr-review task stays open while the pull
    /// request's review threads are unresolved). It is what the closeout watcher's own
    /// follow-through sweep selects on, alongside the state: a NeedsHuman pr-review task with
    /// this flag clear is an ordinary findings park waiting to be walked, and polling GitHub for
    /// it would be a read nobody asked for.
    /// </summary>
    public bool PrReviewFollowThroughOpen { get; private set; }

    /// <summary>
    /// The pull request the follow-through is watching, as the review was posted against it —
    /// kept separately from <see cref="PullRequestUrl"/>, which stays null on a pr-review task
    /// until its own <see cref="Apply(TaskCompleted)"/> records it, precisely so a waiting task
    /// can be read for the number without borrowing a field that means "the pull request this
    /// task's own work opened" everywhere else.
    /// </summary>
    public string? PrReviewFollowThroughPullRequestUrl { get; private set; }

    /// <summary>
    /// The run whose posted review this follow-through belongs to — the run that had just completed
    /// when the wait began. Read rather than <see cref="CurrentRunId"/> by everything that has to
    /// name a run while the task waits, so a follow-through's own completion is attributed to the
    /// run that produced the review even if something later nulls the current one.
    /// </summary>
    public Guid? PrReviewFollowThroughRunId { get; private set; }

    /// <summary>
    /// Whether the follow-through poll has looked at the pull request at least once since the wait
    /// began. It is what tells "no threads outstanding" from "not looked at yet" — two different
    /// facts, and only one of them is Done's business — so every surface that would otherwise
    /// print a count of zero says "not looked at yet" instead.
    /// <para>
    /// It is deliberately NOT a gate on notifying. The first look counts replies like any other,
    /// because a reviewer's own comments are not replies to them and so there is no self-wake to
    /// suppress — where suppressing that whole first look lost every answer that beat it to the
    /// pull request (independent pre-PR review, cycle 1, both lenses).
    /// </para>
    /// </summary>
    public bool PrReviewFollowThroughObserved { get; private set; }

    /// <summary>
    /// The GitHub login whose review threads this follow-through is about, as the last poll read
    /// it back from <c>gh</c>, or null before the first poll has looked. Never a configured name
    /// (the same discipline <c>AutoPrReviewEngine</c> keeps): it is re-read every sweep, and this
    /// is only the record of what the last one saw.
    /// </summary>
    public string? PrReviewReviewerLogin { get; private set; }

    /// <summary>
    /// The reviewer's own threads on the watched pull request as the last poll counted them —
    /// the comparison point that tells the next poll "somebody answered" from "nothing has
    /// happened since". Empty before the first poll, and empty afterwards for a pull request where
    /// the reviewer opened no threads at all (an approval with only a note, a review posted by
    /// hand as a plain comment).
    /// </summary>
    private readonly List<PrReviewThreadWatermark> _prReviewThreads = [];
    public IReadOnlyList<PrReviewThreadWatermark> PrReviewThreads => _prReviewThreads;

    /// <summary>How many of <see cref="PrReviewThreads"/> the last poll found still unresolved — what holds the follow-through open.</summary>
    public int PrReviewOpenThreadCount => _prReviewThreads.Count(thread => !thread.IsResolved);

    /// <summary>
    /// The reviewer's threads as the FIRST poll of this follow-through counted them, and the one
    /// thing here that does not move (self-review, round one) — which is what makes it the record
    /// <c>h9k pr review --since-my-review</c> reads a thread's own RESOLUTION against: resolved
    /// since your review is news even on a thread that gained no comment, and
    /// <see cref="PrReviewThreads"/> cannot say it, because it advances with every poll.
    /// <para>
    /// The COMMENTS a scoped lap shows are not diffed against it — those are the thread's own
    /// comments after the reviewer's last word in it, read live
    /// (<c>ReviewThread.FirstReplyIndexFor</c>). This anchor could not answer that half honestly:
    /// it is taken a poll interval after the review was posted, so a reply that beat the first
    /// poll there is already inside it, and skipping past it hid exactly that reply (independent
    /// pre-PR review, cycle 1, adversarial lens).
    /// </para>
    /// <para>
    /// The first poll rather than the review itself, because that is the earliest thread state
    /// this platform actually observed: the verdict is posted through GitHub and the response
    /// carries no thread ids, so nothing at delivery time knows what the review left behind. A
    /// scoped lap opened before any poll has run finds this empty, which reads as "no resolution
    /// change observed" — the honest answer rather than a guess.
    /// </para>
    /// </summary>
    private readonly List<PrReviewThreadWatermark> _prReviewReviewedThreads = [];
    public IReadOnlyList<PrReviewThreadWatermark> PrReviewReviewedThreads => _prReviewReviewedThreads;

    /// <summary>
    /// The head the review itself was posted against, as <see cref="Events.PullRequestReviewFollowThroughOpened"/>
    /// recorded it, or null when no verdict recorded one (a review closed the older way, with
    /// nothing posted from here). The fixed half of the same pair as
    /// <see cref="PrReviewReviewedThreads"/>: <see cref="PrReviewObservedHeadSha"/> advances with
    /// every poll, so a scoped lap diffing the code half against THAT would ask git for
    /// <c>head..head</c> and report no commits at all right after a push was announced.
    /// </summary>
    public string? PrReviewReviewedHeadSha { get; private set; }

    /// <summary>Whether the last poll found a review request outstanding for <see cref="PrReviewReviewerLogin"/> — the second reason a follow-through stays open.</summary>
    public bool PrReviewReReviewRequested { get; private set; }

    /// <summary>The watched pull request's head as the last poll read it, or null before the first poll — what a moved head is compared against.</summary>
    public string? PrReviewObservedHeadSha { get; private set; }

    /// <summary>
    /// How many commits the watched pull request carried at the last poll, or null when the
    /// provider reported no count — an honest absence that costs the next poll its "new commits"
    /// number and nothing else.
    /// </summary>
    public int? PrReviewObservedCommitCount { get; private set; }

    /// <summary>
    /// The id of the reviewer's own latest submitted review as the last baselined observation
    /// recorded it, or null when that observation found them with none. Only meaningful while
    /// <see cref="PrReviewReviewBaselined"/> is true: the poll compares the review it reads now
    /// against this to tell a review the reviewer posted by hand from the one the watch opened on.
    /// </summary>
    public string? PrReviewReviewerReviewId { get; private set; }

    /// <summary>
    /// Whether the latest observation recorded the reviewer's review at all. False from
    /// <see cref="Apply(Events.PullRequestReviewFollowThroughOpened)"/> until the first poll
    /// after it, and false for a stream whose observations predate the field, so that "not yet
    /// baselined" is never read as "the reviewer has no review".
    /// </summary>
    public bool PrReviewReviewBaselined { get; private set; }

    /// <summary>
    /// What the most recent <see cref="Apply(Events.PullRequestReviewAuthorResponded)"/> said the
    /// author had done, or null when the author has not answered since the review was posted.
    /// The one line every surface shows for a follow-through that needs the reviewer back.
    /// </summary>
    public string? PrReviewAuthorActivitySummary { get; private set; }

    /// <summary>
    /// Blocker ids a human has already acknowledged as open and chosen to claim across anyway
    /// (<see cref="Handlers.TaskDecider.ClaimDeliberately"/>'s or
    /// <see cref="Handlers.TaskDecider.ClaimInteractively"/>'s own Blocked-entry branch,
    /// <c>h9k task start</c>/<c>h9k task drive --acknowledge-unmet-dependencies</c>) — what lets a
    /// later deliberate claim on the SAME still-open blockers proceed without asking again (idea
    /// fcaded0b's R7 ruling: "an acknowledgment already given at claim time carries forward
    /// without re-asking"; <c>h9k task handback --now</c> is one consumer, a reclaim through
    /// <c>h9k task drive</c> is another). Reset by a fresh assignment
    /// (<see cref="Apply(TaskAssigned)"/>, <see cref="Apply(TaskUnassigned)"/>): a new assignment
    /// cycle's blockers are a new set of facts to warn about, even when some ids happen to repeat.
    /// </summary>
    private readonly List<Guid> _acknowledgedUnmetDependencyIds = [];
    public IReadOnlyList<Guid> AcknowledgedUnmetDependencyIds => _acknowledgedUnmetDependencyIds;

    /// <summary>
    /// Whether every dependency still blocking this task was already acknowledged by an earlier
    /// claim — what a later claim attempt (a reclaim of a Blocked task after a handback or a
    /// retry) checks before asking a human to pass <c>--acknowledge-unmet-dependencies</c> again.
    /// </summary>
    public bool UnmetDependenciesAlreadyAcknowledged =>
        _unmetDependencies.Count > 0 && _unmetDependencies.All(_acknowledgedUnmetDependencyIds.Contains);

    public void Apply(TaskAdded @event)
    {
        Id = @event.Id;
        ProjectId = @event.ProjectId;
        Objective = @event.Objective;
        _acceptanceCriteria.Clear();
        _acceptanceCriteria.AddRange(@event.AcceptanceCriteria);
        Type = @event.Type;
        AgentContext = @event.AgentContext;
        Constraints = @event.Constraints;
        ExternalReference = @event.ExternalReference;
        SecondaryExternalReference = @event.SecondaryExternalReference;
        Model = @event.Model ?? AgentModel.Unknown;
        AddedAt = @event.AddedAt;
        AddedByOwnerId = @event.AddedByOwnerId;
        SourceIdeaId = @event.SourceIdeaId;
        EpicId = @event.EpicId;
        ReviewStageComposition = @event.ReviewStageComposition;
        _blockedBy.Clear();
        _blockedBy.AddRange(@event.BlockedBy ?? []);
        StackedOnTaskId = @event.StackedOnTaskId;
        PreApproval = @event.EffectivePreApproval;
        Origin = @event.Origin;
        StackedOnPullRequestNumber = @event.StackedOnPullRequestNumber;
        SpikeKind = @event.SpikeKind ?? Hall9k.Domain.Features.Tasks.SpikeKind.Unknown;
        ExitCriterion = @event.ExitCriterion;
        HumanGate = @event.HumanGate;
        EvolvedFromTaskId = @event.EvolvedFromTaskId;

        // Non-narrowing: a replicated stream can apply this event after a scope-widening event
        // for the same task already landed (independent pre-PR review, idea 19489eff, cycle 11,
        // conformance, high — the widen and the add can arrive at a node in either order once more
        // than one node relays the same stream). InitialScope must never undo a widen that was
        // already applied, only ever supply the starting point when nothing has raised it yet.
        ReplicationScope proposedScope = @event.InitialScope ?? ReplicationScope.Team;
        Scope = scope is null || proposedScope.IsAtLeast(scope) ? proposedScope : Scope;

        if (@event.StartsAsDraft)
        {
            State = TaskState.Draft;
            return;
        }

        // A stream written before the lifecycle split (Decisions Log #34) replays as it
        // behaved: queued on arrival, assigned to the owner who added it. That owner is the
        // sole owner of a v0 install, so this reads an observed fact rather than inventing
        // provenance for a historical task.
        AssignedOwnerId = @event.AddedByOwnerId;
        AssigneeOwnerId = @event.AddedByOwnerId;
        State = TaskState.Queued;
    }

    public void Apply(TaskPublished @event)
    {
        State = TaskState.Published;
        PreApproval = @event.EffectivePreApproval;
        if (@event.CloseLinkedIssue.HasValue)
        {
            CloseLinkedIssue = @event.CloseLinkedIssue.Value;
        }

        // idea 8c5993c5: publishing always sets team, unconditionally — a published task is the
        // one door a task reaches team scope through with no separate share command, the task-side
        // parallel to h9k idea share.
        Scope = ReplicationScope.Team;
    }

    public void Apply(TaskPreApprovedSet @event) => PreApproval = @event.EffectivePreApproval;

    /// <summary>
    /// Historical replay only — every write from idea 8c5993c5 on appends
    /// <see cref="Events.TaskScopeSet"/> instead. A cleared flag reads as
    /// <see cref="ReplicationScope.Team"/>, never <see cref="ReplicationScope.Fleet"/>: before fleet
    /// scope existed, "not private" already meant fully team-visible, and an existing task keeps
    /// that effective scope rather than being quietly narrowed by a field it never asked for.
    /// </summary>
    public void Apply(TaskPrivacySet @event) => Scope = @event.IsPrivate ? ReplicationScope.Private : ReplicationScope.Team;

    public void Apply(TaskScopeSet @event) => Scope = @event.Scope;

    public void Apply(TaskMechanicalResolutionAttempted @event) => MechanicalResolutionAttempts++;

    // The in-run half of the rebase budget Apply(TaskReopened)'s StackReplay arm spends the
    // dispatched half of — see StackedCheckpointRebased's own doc for why one budget covers both.
    public void Apply(StackedCheckpointRebased @event) => StackReplaysDispatched++;

    // The durable record the force-with-lease push guard reads back — see TaskBranchPushed's own
    // doc. Overwritten on every push rather than accumulated: only the most recent tip is ever
    // relevant, because a push that lands makes origin's tip that value until something else moves it.
    public void Apply(TaskBranchPushed @event)
    {
        LastPushedBranch = @event.Branch;
        LastPushedBranchTip = @event.Tip;
    }

    // Absent means "left alone" — a revision that reworded the objective must not also claim
    // the criteria were retyped identically (Optional carries that distinction).
    public void Apply(TaskRevised @event)
    {
        if (@event.ChangesWhatChallengeReads())
        {
            // A session another node's expiry ended is still awaited: its own outcome applies when it arrives, so a
            // revision made meanwhile is one it never read, the same as a revision made while it ran.
            Guid? awaitedChallenge = DraftSessionOutcomeRule.AwaitedSession(
                RunningChallengeSessionId, LatestChallengeOutcome?.SessionId,
                LatestChallengeOutcome?.Failure == ChallengeFailureReason.DispatchExpired);
            Guid? awaitedRefinement = DraftSessionOutcomeRule.AwaitedSession(
                RunningRefinementSessionId, LatestRefinementOutcome?.SessionId,
                LatestRefinementOutcome?.Failure == RefinementFailureReason.DispatchExpired);
            RevisedSinceChallengeVerdict |= LatestChallengeVerdict is not null;
            RevisedWhileChallengeRan |= awaitedChallenge is not null;

            // A revision made on a running session's behalf is the session's own work, not a change it never read.
            if (@event.RefinementSessionId is null || @event.RefinementSessionId != awaitedRefinement)
            {
                RevisedWhileRefinementRan |= awaitedRefinement is not null;
                RevisedSinceLastDraftSession = true;
            }
        }

        if (@event.Objective.HasValue)
        {
            Objective = @event.Objective.Value ?? string.Empty;
        }

        if (@event.AcceptanceCriteria.HasValue)
        {
            _acceptanceCriteria.Clear();
            _acceptanceCriteria.AddRange(@event.AcceptanceCriteria.Value ?? []);
        }

        if (@event.AgentContext.HasValue)
        {
            AgentContext = @event.AgentContext.Value;
        }

        if (@event.BlockedBy.HasValue)
        {
            _blockedBy.Clear();
            _blockedBy.AddRange(@event.BlockedBy.Value ?? []);
        }

        // Applied after BlockedBy on purpose: a revision that rewrites both must land the new
        // dependency set before the edge that has to be a member of it, so the invariant the
        // decider enforced (StackedOnTaskId is one of BlockedBy) is what this aggregate ends up
        // holding rather than the edge being checked against the previous set.
        if (@event.StackedOnTaskId.HasValue)
        {
            StackedOnTaskId = @event.StackedOnTaskId.Value;
        }

        // The remote form of the same declaration, applied beside its twin and for the same reason
        // it sits after BlockedBy. Repointing the edge discards what was observed about the parent
        // that is no longer declared: the recorded state, head branch and hold all describe a
        // DIFFERENT pull request, and carrying them onto the new one would let a child dispatch on
        // its predecessor's Open (adversarial reading of the revise path).
        if (@event.StackedOnPullRequestNumber.HasValue)
        {
            StackedOnPullRequestNumber = @event.StackedOnPullRequestNumber.Value;
            ForgetRemoteStackedParentObservation();
        }

        if (@event.Type.HasValue)
        {
            Type = @event.Type.Value ?? TaskType.Unknown;
        }

        if (@event.Model.HasValue)
        {
            Model = @event.Model.Value ?? AgentModel.Unknown;
        }

        if (@event.Effort.HasValue)
        {
            Effort = @event.Effort.Value ?? AgentEffort.Unknown;
        }

        if (@event.EpicId.HasValue)
        {
            EpicId = @event.EpicId.Value;
        }

        if (@event.QueuePriority.HasValue)
        {
            QueuePriorityMarked = @event.QueuePriority.Value;
        }

        if (@event.HumanGate.HasValue)
        {
            HumanGate = @event.HumanGate.Value;
        }

        if (@event.FeedbackStep.HasValue)
        {
            FeedbackStepOverride = @event.FeedbackStep.Value;
        }

        if (@event.ReviewStageComposition.HasValue)
        {
            ReviewStageComposition = @event.ReviewStageComposition.Value;
        }

        if (@event.CloseLinkedIssue.HasValue)
        {
            CloseLinkedIssue = @event.CloseLinkedIssue.Value;
        }

        if (@event.SpikeKind.HasValue)
        {
            SpikeKind = @event.SpikeKind.Value ?? Hall9k.Domain.Features.Tasks.SpikeKind.Unknown;
        }

        if (@event.ExitCriterion.HasValue)
        {
            ExitCriterion = @event.ExitCriterion.Value;
        }

        if (@event.Constraints.HasValue)
        {
            Constraints = @event.Constraints.Value;
        }

        // The fourth clearing act alongside Apply(TaskHandedBack), a default Apply(TaskRequeued),
        // and a default Apply(TaskInteractiveClaimUnassigned) — the one that needs no active
        // interactive claim at all (task: interactive mode becomes a recorded property of the
        // task, the gap independent pre-PR review, cycle 1, found in h9k task start).
        if (@event.ClearInteractiveMode)
        {
            InteractiveModeEnabled = false;
        }
    }

    public void Apply(TaskSessionCapOverridden @event) => SessionCap = @event.SessionCap;

    // State-agnostic, unlike Apply(TaskRevised): each cap is independent, so a call naming only
    // one leaves the other three untouched (absent means "leave alone").
    public void Apply(TaskReviewCapsOverridden @event)
    {
        if (@event.MaxComplianceReviewCycles.HasValue)
        {
            MaxComplianceReviewCycles = @event.MaxComplianceReviewCycles.Value;
        }

        if (@event.MaxAdversarialReviewCycles.HasValue)
        {
            MaxAdversarialReviewCycles = @event.MaxAdversarialReviewCycles.Value;
        }

        if (@event.MaxFinalFullPassRounds.HasValue)
        {
            MaxFinalFullPassRounds = @event.MaxFinalFullPassRounds.Value;
        }

        if (@event.LifetimeReviewCycleBudget.HasValue)
        {
            LifetimeReviewCycleBudget = @event.LifetimeReviewCycleBudget.Value;
        }
    }

    public void Apply(TaskReturnedToDraft @event) => State = TaskState.Draft;

    public void Apply(TaskAssigned @event)
    {
        AssignedOwnerId = @event.AssignedOwnerId;
        // A fresh assignment supersedes whatever a prior cooperative grant recorded here — carrying
        // it forward would let a stale fingerprint from an unrelated earlier grant misdescribe this
        // one — but it is not simply cleared: this assignment's own fingerprint (idea f72138e1)
        // takes its place, null only when the event itself predates the field.
        AssignedOwnerFingerprint = @event.AssignedOwnerRootFingerprint;
        // The go signal also lays hold of the task, so the assignee equals queued-for from here on.
        AssigneeOwnerId = @event.AssignedOwnerId;
        AssigneeOwnerFingerprint = @event.AssignedOwnerRootFingerprint;
        EndOfferUnlessStillTheOfferers();
        // Absent (Optional.None) leaves whatever placement this task already carried alone — the
        // ordinary case, an owner or a --take reassignment that never mentioned --node; present
        // with null clears it, present with a value pins it (idea 202383dc).
        if (@event.PlacedOnNodeId.HasValue)
        {
            PlacedOnNodeId = @event.PlacedOnNodeId.Value;
        }

        _unmetDependencies.Clear();
        _unmetDependencies.AddRange(@event.UnmetDependencies);
        _deadDependencies.Clear();
        _deadDependencyReasons.Clear();
        DependencyFailureReason = null;
        // A fresh assignment recomputes the blocker set from scratch, so any acknowledgment
        // recorded against the previous set no longer means anything — carrying it forward here
        // would let a stale acknowledgment silently cover a blocker nobody actually warned about
        // (task 45136b29, R7).
        _acknowledgedUnmetDependencyIds.Clear();
        // A declared remote parent that has not been observed open (or merged) lands the
        // assignment Blocked exactly as an unmet local blocker does, so an assignment can never
        // hand a stacked child to the dispatcher ahead of the pull request it stands on. What is
        // deliberately NOT reset alongside the dependency bookkeeping above is the observation
        // itself: the unmet set is a fact about this assignment and is recomputed per assignment,
        // while what GitHub last said about that pull request is a fact about the world, and
        // discarding it here would re-block a child whose parent is demonstrably open until the
        // next sweep looked again.
        FeedbackStepHeld = false;
        if (NothingLeftToWaitFor)
        {
            ReleaseOrHold(@event.HoldForFeedbackStep);
        }
        else
        {
            State = TaskState.Blocked;
        }

        // A fresh assignment answers the pre-flight's own park card (PrReviewPreflightUnsafe's own
        // doc): the next dispatch always runs a fresh pre-flight rather than trusting the stale
        // verdict this assignment is answering, so nothing here should keep reading as the reason
        // a later, unrelated Published state needs a human (independent pre-PR review, cycle 1,
        // conformance lens).
        PrReviewPreflightUnsafe = false;
    }

    /// <summary>
    /// Lays hold of the task without queueing it: only the assignee moves. Ignored while the task is
    /// queued for someone (<see cref="AssignedOwnerId"/> set), because the assignee must equal the
    /// owner it is queued for, and the decider already refuses a hand-off there; the receive gate
    /// refuses one a peer sends, and this keeps a stream that somehow carries one from splitting the
    /// two fields.
    /// </summary>
    public void Apply(TaskAssigneeSet @event)
    {
        if (AssignedOwnerId is not null)
        {
            return;
        }

        AssigneeOwnerId = @event.AssigneeOwnerId;
        AssigneeOwnerFingerprint = @event.AssigneeOwnerRootFingerprint;
        EndOfferUnlessStillTheOfferers();
    }

    /// <summary>
    /// Lets go of the task: nobody holds it, so it falls back to its creator. Ignored while the task
    /// is queued for someone, for the reason <see cref="Apply(TaskAssigneeSet)"/> gives: a queued
    /// task releases its assignee through <see cref="Apply(TaskUnassigned)"/>.
    /// </summary>
    public void Apply(TaskAssigneeCleared @event)
    {
        if (AssignedOwnerId is not null)
        {
            return;
        }

        AssigneeOwnerId = null;
        AssigneeOwnerFingerprint = null;
        EndOffer();
    }

    /// <summary>
    /// Changes placement in place — nothing else about the task moves (Handlers.TaskDecider.SetPlacement's
    /// own doc): unlike <see cref="Apply(TaskAssigned)"/>'s <c>Optional</c> field, a plain nullable
    /// is unconditional here, since this event's whole reason to exist is changing the placement.
    /// </summary>
    public void Apply(TaskPlacementChanged @event) => PlacedOnNodeId = @event.PlacedOnNodeId;

    // A dequeue, an interactive release and a pre-flight park stop the go and keep the hold: the
    // assignee fields stay as TaskAssigned set them. Every event written before those markers existed
    // carries none, replays as false, and clears the assignee with the queued-for owner as it always did.
    private void ReleaseAssigneeUnlessKept(bool keepsAssignee)
    {
        if (keepsAssignee)
        {
            return;
        }

        AssigneeOwnerId = null;
        AssigneeOwnerFingerprint = null;
        EndOffer();
    }

    // Unassigning returns the task to the state it was assigned from, dependency bookkeeping
    // and all: the unmet set is only meaningful for an assigned task, and the next assignment
    // recomputes it against the dependencies as they stand then.
    public void Apply(TaskUnassigned @event)
    {
        AssignedOwnerId = null;
        AssignedOwnerFingerprint = null;
        ReleaseAssigneeUnlessKept(@event.KeepsAssignee);
        PlacedOnNodeId = null;
        _unmetDependencies.Clear();
        _deadDependencies.Clear();
        _deadDependencyReasons.Clear();
        DependencyFailureReason = null;
        _acknowledgedUnmetDependencyIds.Clear();
        // Taking the task out of the queue ends the hold: a held task is Blocked with nothing to wait for, and a person who
        // dequeues it (or the daemon, for a revision) is the one who decides what happens to it next.
        FeedbackStepHeld = false;
        State = TaskState.Published;
    }

    // Dependency bookkeeping only means anything while the task is Blocked, and the decider
    // only ever emits these three events from that state. Anything else on the stream is a lost
    // race — a human unassigned or abandoned the task between a resolver's read and its append
    // — and a lost race replays as a no-op rather than smearing dependency state across a
    // lifecycle that has already moved on.
    public void Apply(TaskDependencyCompleted @event)
    {
        if (State != TaskState.Blocked)
        {
            return;
        }

        _unmetDependencies.Remove(@event.DependencyId);
        if (_deadDependencies.Remove(@event.DependencyId))
        {
            // The blocker that died was retried and finished after all, so what it said stops
            // counting. Closeout is the ordinary unblocking path and carries no surviving
            // reason on the event the way a recovery does, so the display falls back to the
            // newest death this task still records: a reason it observed and kept, never a
            // stand-in for one nobody saw. Null when no blocker is left dead.
            _deadDependencyReasons.Remove(@event.DependencyId);
            DependencyFailureReason = _deadDependencies.Count == 0
                ? null
                : _deadDependencyReasons.GetValueOrDefault(_deadDependencies[^1]);
        }

        // A remote stacked parent holds the task exactly as an unmet local blocker does, so the
        // last local blocker clearing is not on its own enough to release one (task: a stacked
        // child can stand on a pull request another install owns). The two halves are asked
        // together here and in Apply(TaskAssigned) and Apply(RemoteStackedParentObserved), which
        // are the only three places the Blocked -> Queued door exists.
        if (NothingLeftToWaitFor)
        {
            ReleaseOrHold(@event.HoldForFeedbackStep);
        }
    }

    /// <summary>
    /// One look at the pull request this task is stacked on (task: a stacked child can stand on a
    /// pull request another install owns). Recorded whatever the task's state — the surface says
    /// "last observed" and means it, so a delivered child's record stays current too — while the
    /// Blocked &lt;-> Queued door below is the one thing gated on state.
    /// <para>
    /// An observation naming a pull request this task no longer declares is dropped rather than
    /// recorded: a revision can repoint the edge between a sweep's read and its append, and letting
    /// the late write land would attribute another pull request's state to the declared parent.
    /// </para>
    /// </summary>
    public void Apply(RemoteStackedParentObserved @event)
    {
        if (StackedOnPullRequestNumber != @event.PullRequestNumber)
        {
            return;
        }

        RemoteStackedParentState = @event.State;
        RemoteStackedParentHeadBranch = @event.HeadBranch;
        RemoteStackedParentHeadCommit = @event.HeadCommit;
        RemoteStackedParentBaseBranch = @event.BaseBranch;
        RemoteStackedParentUrl = @event.Url;
        RemoteStackedParentWorkItem = @event.LinkedWorkItem;
        RemoteStackedParentObservedAt = @event.ObservedAt;
        RemoteStackedParentDetail = @event.Detail;

        // Derived from the state through the one rule both projections also ask, rather than
        // carried on the event: which observations need a human is a standing rule, not something
        // the sweep saw (RemoteStackedParentHold's own doc).
        RemoteStackedParentHoldReason = RemoteStackedParentHold.ReasonFor(
            @event.State, @event.PullRequestNumber);

        // The one door that swings both ways, because it is the one door where the answer can
        // change under a task that is not moving. A release is the Blocked -> Queued half every
        // other door also asks; the Queued -> Blocked half takes that release back when the same
        // question turns the other way, and it is not symmetry for its own sake. A Queued task has
        // no live run, so the release has not been spent: for a child that never dispatched a fresh
        // cut is still ahead of it, and StackedBaseResolver.ResolveRemote answers every state but
        // Open with the project's own base — a run carrying none of the parent's work, which is the
        // hazard this whole feature exists to prevent. Blocked is where the platform holds work
        // whose premise is in question, and with the hold reason recorded it is also what makes
        // h9k status read a dead parent as NeedsHuman, the same shape a dead local blocker uses
        // (log #22). Found undispatched-but-queued by the independent pre-PR review, cycle 1
        // (adversarial lens): the parent closed unmerged while the child sat in the queue waiting
        // for dispatch capacity, and nothing took the release back.
        //
        // A child BETWEEN runs (reopened, requeued, handed back, retried) sits Queued too, and it
        // is re-blocked here as well, deliberately: its branch does hold the parent's work already,
        // so nothing would be dropped by dispatching, but a follow-up on a parent that closed
        // without merging is a lap spent on a pull request that has nowhere to merge — which is the
        // same call closeout's own ParentDead park makes for its delivered sibling. This is not the
        // live question the four give-back doors are documented for refusing: those ask on every
        // give-back regardless of whether anything moved, while this fires only when an observation
        // actually changed the answer.
        if (State == TaskState.Blocked && NothingLeftToWaitFor)
        {
            ReleaseOrHold(@event.HoldForFeedbackStep);
        }
        else if (State == TaskState.Queued && AwaitsRemoteStackedParent)
        {
            State = TaskState.Blocked;
        }
    }

    /// <summary>
    /// Drops everything recorded about a remote parent, because it describes a pull request this
    /// task no longer declares. Never a way to say "unobserved" about a parent still declared: that
    /// would be a guess dressed as a gap.
    /// </summary>
    private void ForgetRemoteStackedParentObservation()
    {
        RemoteStackedParentState = RemoteParentState.Unknown;
        RemoteStackedParentHeadBranch = string.Empty;
        RemoteStackedParentHeadCommit = string.Empty;
        RemoteStackedParentBaseBranch = string.Empty;
        RemoteStackedParentUrl = string.Empty;
        RemoteStackedParentWorkItem = null;
        RemoteStackedParentObservedAt = null;
        RemoteStackedParentDetail = null;
        RemoteStackedParentHoldReason = null;
    }

    // A dead blocker leaves the task Blocked on purpose: h9k status reads it as NeedsHuman
    // (the closeout park does the same, log #22), so the human sees it without the platform
    // either dispatching work whose premise died or stranding it in silence.
    public void Apply(TaskDependencyFailed @event)
    {
        if (State != TaskState.Blocked)
        {
            return;
        }

        // Oldest first, newest observation last, re-observations included: a blocker whose
        // death changed shape was seen just now, so it takes the newest slot rather than
        // keeping the one it held when it first died. Everything that reads this list
        // backwards for "the newest blocker still dead" depends on that staying true.
        _deadDependencies.Remove(@event.DependencyId);
        _deadDependencies.Add(@event.DependencyId);
        _deadDependencyReasons[@event.DependencyId] = @event.Reason;
        DependencyFailureReason = @event.Reason;
    }

    // The mirror of the hold: a blocker recorded dead was seen alive again, so the record that
    // held this task stops counting and the display returns to what the remaining blockers
    // actually say. Removing nothing means the recovery lost a race with a Completed or an
    // Unassign that already cleared the record, and a lost race is a no-op rather than a
    // reason wiped off a task that still has a dead blocker.
    public void Apply(TaskDependencyRecovered @event)
    {
        if (State != TaskState.Blocked || !_deadDependencies.Remove(@event.DependencyId))
        {
            return;
        }

        // Derived here rather than read off the event, exactly as the closeout path derives it.
        // A pass computes what survives from the world it read, and a death appended between
        // that read and this commit is invisible to it — trusting the snapshot would silence a
        // hold for a blocker that is still dead, and silence it for good, because every later
        // sweep compares against these records and finds the death already recorded.
        _deadDependencyReasons.Remove(@event.DependencyId);
        DependencyFailureReason = _deadDependencies.Count == 0
            ? null
            : _deadDependencyReasons.GetValueOrDefault(_deadDependencies[^1]);
    }

    public void Apply(TaskClaimed @event)
    {
        bool isMentionFollowUpRequeueStop = PendingMentionFollowUpAfterPreflight
            && (State == TaskState.Queued || State == TaskState.Blocked);
        if (!isMentionFollowUpRequeueStop)
        {
            StateBeforeLatestClaim = State;
            CurrentRunIdBeforeLatestClaim = CurrentRunId;
            ClaimedByNodeIdBeforeLatestClaim = ClaimedByNodeId;
        }

        LeaseGeneration = @event.LeaseGeneration;
        // The wait is over once someone claims; the attempt count stays, because the launch this
        // claim starts may fail the same way and has to count on from it.
        LaunchNetworkRetryNotBefore = null;
        ClaimedByNodeId = @event.NodeId;
        CurrentRunId = @event.RunId;
        _runIds.Add(@event.RunId);
        State = TaskState.Claimed;
        // The marker earned its turn the moment a run actually dispatches for it — cleared
        // regardless of which decider produced this claim (a node's ordinary Claim, an
        // operator's ClaimInteractively, or a deliberate ClaimDeliberately), so it never
        // outlives the dispatch it bought (task 45136b29, R7).
        QueuePriorityMarked = false;

        // A genuine cross-node handoff — this claim's own node id names a different node than
        // whoever held it before — starts this task's obstruction bookkeeping fresh (idea
        // 202383dc, A3b): the new holder's own progress cap should not be spent by laps a
        // different node already burned before handing the task off. Keyed on the bare node id,
        // never the owner root fingerprint: the fingerprint is one value per *owner*, shared by
        // every node that owner runs, so it can never tell apart a same-owner handoff between two
        // of that owner's own nodes — the only topology this reset exists for (window ruling,
        // this branch's fix cycle, upholding Brian's 2026-09-12/2026-09-13 rulings; a build
        // session's own PLAN.md entry cannot ratify keying this on the fingerprint instead). Only
        // an actually different node id resets, and only against a real node's own claim
        // (@event.NodeId != Guid.Empty) — the interactive/deliberate sentinel never updates
        // HolderNodeId below either, so it must not look like a handoff here.
        //
        // Reads HolderNodeId when it is still live (a same-node reclaim that never went through
        // a release) or, failing that, _lastReleasedHolderNodeId: the platform's own handoff path
        // always appends TaskRequeued and TaskHolderReleased together ahead of the next claim, so
        // by the time that claim lands HolderNodeId has already gone null and this is the only
        // place left that still remembers who held the task a moment before (adversarial review,
        // this branch's fix cycle — the reset keyed on the live HolderNodeId alone never fired on
        // that path, since the release always lands first).
        if ((HolderNodeId ?? _lastReleasedHolderNodeId) is { } previousHolderNodeId
            && @event.NodeId != Guid.Empty
            && previousHolderNodeId != @event.NodeId)
        {
            ConsecutiveObstructionLaps = 0;
            LastAutomaticObstructionKey = null;
            _automaticLapHistory.Clear();
            // Recorded as its own durable fact (criterion 3 above), read by
            // CloseoutEngine.TryReplayStackedChildAsync to park a taken-over stacked child rather
            // than auto-replay it — see ResumedAfterHolderChange's own doc.
            ResumedAfterHolderChange = true;
        }

        _lastReleasedHolderNodeId = null;

        // The branch a foreign node's own latest run for this task left behind (idea 202383dc,
        // piece C's residual, criterion 1) — resumed through the same RetryBranch path a
        // human-requested retry or handback already uses, so RunLauncher needs no branch of its
        // own for this. RetryBranchResumesForeignNode is recorded alongside it so
        // CheckoutFreshOrRetryAsync can tell this apart from an ordinary retry's own branch (see
        // that field's own doc for why the two fail differently when the branch is gone).
        if (@event.ResumesBranch.IsNotBlank())
        {
            RetryBranch = @event.ResumesBranch;
            RetryBranchResumesForeignNode = true;
        }
        else
        {
            // A same-node reclaim after an earlier foreign-node resume (idea 202383dc, piece C's
            // residual): ForeignResumeBranchResolver sees this claim's own node already named the
            // latest run and leaves ResumesBranch blank, but without this the flag set true by
            // that earlier foreign claim would never clear, misreporting every later same-node
            // reclaim as a fresh foreign handoff (independent pre-PR review, cycle 2, verify pass).
            // RetryBranch itself is left untouched — it still names the branch this task's work
            // actually lives on, foreign-resumed or not, and only the classification for gating
            // (WorkPromptBuilder's handoff-note section, RunLauncher's loud-vs-fallback choice)
            // is scoped to this one claim.
            RetryBranchResumesForeignNode = false;
        }

        // The ledger record's own holder mirrors only a real node's claim (idea 202383dc, A3b):
        // an interactive or deliberate claim (h9k task drive, h9k task start) carries the
        // Guid.Empty sentinel (IsInteractiveClaim's own discriminator) and never writes the
        // ledger at all — DispatchEngine.TryClaimAsync's own TryClaimLedgerHolderAsync is the
        // only writer. Applying that sentinel here would sever this aggregate from a ledger
        // record that still names the node that actually holds it, after which nothing could
        // ever release it: every release path (lease expiry, closeout, h9k task abandon) keys on
        // HolderNodeId == node.NodeId, and a sentinel-stamped Guid.Empty never equals a real
        // node's id.
        if (@event.NodeId != Guid.Empty)
        {
            HolderNodeId = @event.NodeId;
            HolderOwnerRootFingerprint = @event.OwnerRootFingerprint;
            HolderSince = @event.ClaimedAt;
        }

        // Whether this claim's own acknowledgment was freshly given or carried forward from an
        // earlier one, the still-open blockers it covered are now on record acknowledged, so a
        // later reclaim of the same still-open set (after a handback or a retry) does not ask
        // again (design ruling R7).
        if (@event.DependencyOverrideAcknowledged)
        {
            _acknowledgedUnmetDependencyIds.Clear();
            _acknowledgedUnmetDependencyIds.AddRange(_unmetDependencies);
        }

        if (@event.InteractiveMode)
        {
            InteractiveModeEnabled = true;
        }
    }

    /// <summary>
    /// The ledger holder gave this task back (idea 202383dc, A3b) — true completion,
    /// <c>h9k task abandon</c>, or the sweep that found the holding node's own run gone; never
    /// <c>h9k task release</c>, which stays scoped to an interactive claim and never wrote a
    /// ledger holder to begin with. Deliberately independent of <see cref="TaskState"/>: this fires on a task already
    /// Done (the ordinary case — the holder is released once closeout genuinely finishes, not at
    /// the earlier <see cref="TaskCompleted"/> that only opens the pull request) as readily as on
    /// one still Claimed or already Abandoned.
    /// </summary>
    public void Apply(TaskHolderReleased @event)
    {
        // Remembered, not merely dropped: Apply(TaskClaimed)'s own handoff-reset check reads this
        // back, since the platform's own handoff path appends this event immediately ahead of the
        // next claim, leaving HolderNodeId already null by the time that claim lands.
        _lastReleasedHolderNodeId = HolderNodeId;
        HolderNodeId = null;
        HolderOwnerRootFingerprint = null;
        HolderSince = null;

        // A cooperative grant (idea 202383dc, item 5) is a release with a destination: reassign
        // AssignedOwnerId and land the task back on Queued/Blocked, the identical
        // give-the-claim-back-and-reassign shape Apply(TaskHolderTakenOver) performs for a forced
        // takeover — so the requester's own node (or a sibling node under the same owner) picks
        // this up through its ordinary dispatch sweep, no second claim mechanism needed. An
        // ordinary release (true completion, h9k task abandon, a lease-gone sweep) carries neither
        // field and leaves everything below exactly as it always has.
        if (@event.GrantedToNodeId is not null)
        {
            LastGrantedToOwnerId = @event.GrantedToOwnerId;
            LastGrantedAt = @event.ReleasedAt;

            AssignedOwnerId = @event.GrantedToOwnerId;
            AssignedOwnerFingerprint = @event.GrantedToOwnerFingerprint;
            AssigneeOwnerId = @event.GrantedToOwnerId;
            AssigneeOwnerFingerprint = @event.GrantedToOwnerFingerprint;
            // Only when a placement already named some node: retargets it to the grant's own
            // destination, the same way a takeover retargets one below — the old placement would
            // otherwise strand the very requester this grant just released the task for. A task
            // nobody ever placed stays unplaced, so any of the granted owner's nodes may still
            // claim it through the ordinary dispatch sweep (independent pre-PR review, cycle 1,
            // conformance lens: an unconditional write here pinned even a never-placed task to
            // the granting node, narrowing dispatch it never had before this feature existed).
            if (PlacedOnNodeId is not null)
            {
                PlacedOnNodeId = @event.GrantedToNodeId;
            }
            ClaimedByNodeId = null;
            CurrentRunId = null;
            PendingQuestionId = null;
            EndAnyOpenReviewLap();
            InteractiveModeEnabled = false;
            EndOffer();
            State = _unmetDependencies.Count == 0 ? TaskState.Queued : TaskState.Blocked;
        }

        // Answered either way: a grant clears it above the same as a refusal does below, since
        // the request this task was carrying no longer describes anything outstanding.
        PendingTakeRequestedByNodeId = null;
        PendingTakeRequestedByOwnerId = null;
        PendingTakeRequestedByOwnerFingerprint = null;
        PendingTakeReason = null;
        PendingTakeRequestedAt = null;
        PendingTakeRequesterTrackerIdentity = null;
    }

    /// <summary>
    /// A member asked this task's own holder for it (idea 202383dc, item 5) — parks the request
    /// whether or not it is about to be answered automatically in the same batch (an auto-grant or
    /// auto-refusal appends this event immediately ahead of its own answer), so <c>h9k task show</c>
    /// always has a record of who asked, why, and when.
    /// </summary>
    public void Apply(Events.TaskTakeRequested @event)
    {
        PendingTakeRequestedByNodeId = @event.RequesterNodeId;
        PendingTakeRequestedByOwnerId = @event.RequesterOwnerId;
        PendingTakeRequestedByOwnerFingerprint = @event.RequesterOwnerFingerprint;
        PendingTakeReason = @event.Reason;
        PendingTakeRequestedAt = @event.RequestedAt;
        PendingTakeRequesterTrackerIdentity = @event.RequesterTrackerIdentity;
    }

    /// <summary>The holder refused a cooperative take request (idea 202383dc, item 5) — see <see cref="Events.TaskTakeRefused"/>'s own doc.</summary>
    public void Apply(Events.TaskTakeRefused @event)
    {
        LastTakeRefusedRequesterOwnerId = @event.RequesterOwnerId;
        LastTakeRefusedReason = @event.Reason;
        LastTakeRefusedAt = @event.RefusedAt;

        PendingTakeRequestedByNodeId = null;
        PendingTakeRequestedByOwnerId = null;
        PendingTakeRequestedByOwnerFingerprint = null;
        PendingTakeReason = null;
        PendingTakeRequestedAt = null;
        PendingTakeRequesterTrackerIdentity = null;
    }

    /// <summary>A later offer replaces an earlier one outright; see <see cref="OfferedToOwnerFingerprint"/>.</summary>
    public void Apply(Events.TaskOffered @event)
    {
        OfferedToOwnerFingerprint = @event.OfferedToOwnerFingerprint;
        OfferedByOwnerFingerprint = @event.OfferedByOwnerFingerprint;
        OfferReason = @event.Reason;
        OfferedAt = @event.OfferedAt;
    }

    private void EndOffer()
    {
        OfferedToOwnerFingerprint = null;
        OfferedByOwnerFingerprint = null;
        OfferReason = null;
        OfferedAt = null;
    }

    /// <summary>An offer is the assignee's to make, so it ends once the task is someone else's.</summary>
    private void EndOfferUnlessStillTheOfferers()
    {
        if (OfferedByOwnerFingerprint is not null && OfferedByOwnerFingerprint != AssigneeOwnerFingerprint)
        {
            EndOffer();
        }
    }

    /// <summary>Replaces the whole note wholesale (idea 202383dc, item 3) — see <see cref="HandoffNote"/>'s own doc.</summary>
    public void Apply(Events.TaskHandoffNoted @event)
    {
        HandoffNote = @event.Note;
        HandoffNoteAuthorOwnerRootFingerprint = @event.AuthorOwnerRootFingerprint;
        HandoffNoteAuthorNodeId = @event.AuthorNodeId;
        HandoffNoteAt = @event.NotedAt;
    }

    /// <summary>
    /// An owner-role member's forced takeover (idea 202383dc, item 4) — see
    /// <see cref="Events.TaskHolderTakenOver"/>'s own doc for the whole shape. Both halves land
    /// together: the audit trail (<see cref="TakenOverFromNodeId"/> and friends) and the same
    /// give-the-claim-back-and-reassign transition <see cref="Apply(TaskRequeued)"/> and
    /// <see cref="Apply(TaskAssigned)"/> perform separately for their own ordinary doors, folded
    /// into one event here because neither of those deciders' own guards accepts a task that is
    /// still mid-claim the way this one always is.
    /// </summary>
    public void Apply(Events.TaskHolderTakenOver @event)
    {
        TakenOverFromNodeId = @event.PreviousHolderNodeId;
        TakenOverReason = @event.Reason;
        TakenOverByOwnerId = @event.TakenByOwnerId;
        TakenOverAt = @event.TakenAt;

        // The identical cross-node obstruction reset Apply(TaskClaimed) performs for an ordinary
        // handoff (idea 202383dc, A3b) — computed here instead, from the event's own recorded
        // PreviousHolderNodeId, because this event (not the taker's later TaskClaimed) is what
        // actually moves HolderNodeId: by the time the new node's own claim lands, HolderNodeId
        // already names it, and Apply(TaskClaimed)'s own "previousHolderNodeId != event.NodeId"
        // check would read that as no handoff at all.
        if (@event.PreviousHolderNodeId is { } previousHolderNodeId && previousHolderNodeId != @event.NewHolderNodeId)
        {
            ConsecutiveObstructionLaps = 0;
            LastAutomaticObstructionKey = null;
            _automaticLapHistory.Clear();
            ResumedAfterHolderChange = true;
        }

        _lastReleasedHolderNodeId = null;
        HolderNodeId = @event.NewHolderNodeId;
        HolderOwnerRootFingerprint = @event.NewHolderOwnerRootFingerprint;
        HolderSince = @event.TakenAt;

        // Reassigned to the taker's own owner — Decisions Log #34's claim guard ("a node claims
        // only its own owner's work") would otherwise strand this task, since the overrider's own
        // node never enumerates work assigned to somebody else's owner id.
        AssignedOwnerId = @event.NewHolderOwnerId;
        // A forced takeover is an owner-role member's own local act, not a cross-node grant this
        // aggregate has any reason to distrust — it carries no fingerprint of its own, and clears
        // whatever a prior cooperative grant recorded here (idea 20723ef8).
        AssignedOwnerFingerprint = null;
        AssigneeOwnerId = @event.NewHolderOwnerId;
        AssigneeOwnerFingerprint = null;
        // Only when a placement already named some node: retargets it to the taker's own node,
        // the same way a cooperative grant retargets one above — the old node stands down without
        // a second command, since its own dispatch sweep now reads a placement naming somebody
        // else. A task nobody ever placed stays unplaced rather than becoming pinned to the taking
        // node, so it keeps the automatic cross-node recovery it had before this feature existed:
        // any of the owner's live nodes may still pick it up through the ordinary requeue-and-claim
        // sweep (independent pre-PR review, cycle 1, conformance lens).
        if (PlacedOnNodeId is not null)
        {
            PlacedOnNodeId = @event.NewHolderNodeId;
        }

        ClaimedByNodeId = null;
        CurrentRunId = null;
        PendingQuestionId = null;
        EndAnyOpenReviewLap();

        // An explicit human override of who runs this task at all is the same "returning it to
        // the machine" act h9k task handback and a default h9k task release already clear
        // interactive mode for (R6) — the previous holder's own human, if any, is no longer in
        // the loop, so headless dispatch on the new node must not keep parking at boundaries
        // waiting for them.
        InteractiveModeEnabled = false;

        // A forced takeover answers any outstanding cooperative-take request the same way a grant
        // or a refusal does: the taker is now the holder, so a request against the previous holder
        // no longer describes anything outstanding, and leaving it set would let the requester's
        // own node offer itself the grant lever against its own now-satisfied ask (adversarial
        // pre-PR review, cycle 3).
        PendingTakeRequestedByNodeId = null;
        PendingTakeRequestedByOwnerId = null;
        PendingTakeRequestedByOwnerFingerprint = null;
        PendingTakeReason = null;
        PendingTakeRequestedAt = null;
        PendingTakeRequesterTrackerIdentity = null;
        EndOffer();

        State = _unmetDependencies.Count == 0 ? TaskState.Queued : TaskState.Blocked;
    }

    public void Apply(TaskRequeued @event)
    {
        ClaimedByNodeId = null;
        PendingQuestionId = null;
        EndAnyOpenReviewLap();
        // A deliberate start-it-mine claim (h9k task start --acknowledge-unmet-dependencies) can
        // give the claim back while its dependency snapshot still names an open blocker — Claim
        // never clears _unmetDependencies, only Assign does — and Queued is only reachable with
        // every dependency closed out (TaskDecider.Claim's own doc). Landing back on Blocked
        // instead preserves that invariant and lets TaskDependencyResolver's ordinary Blocked
        // sweep pick the task back up once the blocker actually clears.
        State = _unmetDependencies.Count == 0 ? TaskState.Queued : TaskState.Blocked;
        // Only a Blocked landing keeps a current run, and only the one a PR-stage claim's give-back names:
        // see TaskRequeued.RestoredCurrentRunId and Apply(TaskReopened), which keeps it the same way.
        CurrentRunId = State == TaskState.Blocked ? @event.RestoredCurrentRunId : null;
        // Recomputed fresh from this event's own reason alone every time (PendingMentionFollowUpAfterPreflight's
        // own doc) — never OR-accumulated, so any requeue reason other than one of the two mention
        // follow-up's own pre-flight uses clears it the same way it was set. The retry reason keeps
        // this true (never reached a verdict, so the mention still has no answer) the same way the
        // safe reason sets it (independent pre-PR review, cycle 3, conformance lens): without it, a
        // pre-flight abandoned — timeout, budget exhaustion, launch failure, or a dead process at
        // restart — while gating a mention follow-up lost the mention for good, because the very
        // next claim ran an unrequested full review instead of retrying the follow-up.
        // A launch network retry of a mention follow-up's own checkout keeps it true for the same
        // reason: the comment still has no answer, and the next claim must be the follow-up again.
        PendingMentionFollowUpAfterPreflight = @event.Reason == RequeueReason.PrReviewPreflightSafeMentionFollowUp
            || @event.Reason == RequeueReason.PrReviewPreflightRetryMentionFollowUp
            || (@event.Reason == RequeueReason.LaunchNetworkRetry && @event.LaunchNetworkRetryMentionFollowUp);
        // Every requeue states the launch network backoff afresh: a network requeue starts or
        // extends it, any other reason ends the run of consecutive failures (the count starts again
        // at one for the next network failure), and nothing else about the requeue differs.
        bool isLaunchNetworkRetry = @event.Reason == RequeueReason.LaunchNetworkRetry;
        LaunchNetworkRetryAttempt = isLaunchNetworkRetry ? @event.LaunchNetworkRetryAttempt ?? 0 : 0;
        LaunchNetworkRetryLeaseGeneration = isLaunchNetworkRetry ? LeaseGeneration : 0;
        LaunchNetworkRetryNotBefore = isLaunchNetworkRetry ? @event.LaunchNetworkRetryNotBefore : null;
        // The second exit door alongside Apply(TaskHandedBack) (design ruling R6, amended
        // 2026-09-05): a default h9k task release is the human's own explicit act of returning
        // the task to the machine, so it clears the flag exactly as handback does. Every other
        // requeue caller — a node's lease expiring, or a release given --keep-interactive — leaves
        // the flag alone by construction (TaskRequeued.ClearInteractiveMode's own doc).
        if (@event.ClearInteractiveMode)
        {
            InteractiveModeEnabled = false;
        }
    }

    // The atomic union of Apply(TaskRequeued) and Apply(TaskUnassigned): everything the first
    // clears about the claim itself, everything the second clears about the assignment, landing
    // unconditionally on Published rather than deriving Queued/Blocked from the unmet set — the
    // task is leaving assignment altogether, so there is no unmet set left for that derivation to
    // matter to (Apply(TaskUnassigned)'s own reasoning). RetryBranch is deliberately untouched,
    // exactly as neither event it replaces touches it: release is only for a claim nothing has
    // been done in yet, so it is already null in the ordinary case, and where it is not — this
    // claim resumed an earlier handback or retry — a plain release followed by a plain unassign
    // would not have cleared it either.
    public void Apply(TaskInteractiveClaimUnassigned @event)
    {
        ClaimedByNodeId = null;
        CurrentRunId = null;
        PendingQuestionId = null;
        EndAnyOpenReviewLap();

        AssignedOwnerId = null;
        AssignedOwnerFingerprint = null;
        ReleaseAssigneeUnlessKept(@event.KeepsAssignee);
        PlacedOnNodeId = null;
        _unmetDependencies.Clear();
        _deadDependencies.Clear();
        _deadDependencyReasons.Clear();
        DependencyFailureReason = null;
        _acknowledgedUnmetDependencyIds.Clear();
        State = TaskState.Published;

        if (@event.ClearInteractiveMode)
        {
            InteractiveModeEnabled = false;
        }
    }

    public void Apply(QuestionAsked @event)
    {
        PendingQuestionId = @event.QuestionId;
        State = TaskState.NeedsHuman;
    }

    public void Apply(AnswerProvided @event)
    {
        PendingQuestionId = null;
        State = TaskState.Claimed;
    }

    public void Apply(TaskCompleted @event)
    {
        if (@event.PullRequestUrl is not null && @event.PullRequestUrl != PullRequestUrl)
        {
            ResetAutomaticCloseoutState();
        }

        PullRequestUrl = @event.PullRequestUrl;
        if (@event.PullRequestUrl.IsNotBlank())
        {
            PullRequestRunId = @event.RunId;
        }

        FollowUpBranch = null;
        FollowUpKind = FollowUpKind.Unknown;
        FollowUpPullRequestHeadSha = null;
        StackReplayUpstreamCommit = null;
        StackReplayOntoCommit = null;
        ChangesRequestedReviews = [];
        RetryBranch = null;
        RetryBranchResumesForeignNode = false;
        State = TaskState.Done;
        // A marker set while this same claim was live (h9k task revise --queue-first on a
        // Claimed task) never goes through Apply(TaskClaimed) again, so nothing else clears it —
        // without this it would survive Done and misreport a finished task as still buying a
        // future dispatch turn (independent pre-PR review, cycle 1, adversarial lens).
        QueuePriorityMarked = false;
        // Ordinarily already closed by the verdict that got the task here — but a pr-review task
        // a reviewer opened a lap on and then closed the older way (h9k review resolve
        // --merge-ready, no verdict posted) reaches Done with the flag still true, and h9k task
        // show would report an open lap on a finished task.
        EndAnyOpenReviewLap();
        // Done is where every follow-through ends: only the pull request merging or closing, or a
        // human's own h9k task abandon, ends the wait now (Decisions Log #178 removed the
        // thread-resolution ending, so a task with nothing left to watch stays open for a later
        // mention to attach to). Leaving the flag standing would keep the closeout watcher
        // spending a gh read per interval on a task nothing will act on again.
        EndAnyPrReviewFollowThrough();
    }

    // The reverse of a PR-stage reopen-and-claim (h9k task release on a claim taken with
    // h9k task drive at the PR stage): everything the claim and the reopen under it set is cleared
    // the way Apply(TaskCompleted) clears it, but without its reset of the closeout counters, since
    // the pull request has not changed, and with the pull request's own run made current again so
    // closeout's watch picks up where the claim paused it.
    public void Apply(InteractiveClaimReturnedToPullRequest @event)
    {
        // The reopen under the claim consumed the unread triage report and the claim did nothing with it, so
        // it is unread again; a report parked after the reopen is newer and wins.
        UnreadTriageReportPath ??= FollowUpTriageReportPath;
        FollowUpTriageReportPath = null;
        ClaimedByNodeId = null;
        CurrentRunId = @event.PullRequestRunId;
        PendingQuestionId = null;
        FollowUpBranch = null;
        FollowUpKind = FollowUpKind.Unknown;
        FollowUpPullRequestHeadSha = null;
        StackReplayUpstreamCommit = null;
        StackReplayOntoCommit = null;
        ChangesRequestedReviews = [];
        RetryBranch = null;
        RetryBranchResumesForeignNode = false;
        State = TaskState.Done;
        QueuePriorityMarked = false;
        EndAnyOpenReviewLap();
        if (@event.ClearInteractiveMode)
        {
            InteractiveModeEnabled = false;
        }
    }

    public void Apply(NonMemberFeedbackHeld @event)
    {
        // A key already held (or admitted, or declined) is never re-raised: the engine checks before
        // it appends. Only a withdrawn key comes back, as a fresh item, when the same thread is
        // reopened on GitHub after the owner saw it go away.
        if (_nonMemberFeedback.TryGetValue(@event.FeedbackKey, out NonMemberFeedbackItem? existing)
            && existing.Status != NonMemberFeedbackStatus.Withdrawn)
        {
            return;
        }

        _nonMemberFeedback[@event.FeedbackKey] = new NonMemberFeedbackItem(
            @event.FeedbackKey, @event.Kind, @event.Reviewer, @event.Url, @event.ObservedAt,
            NonMemberFeedbackStatus.Undecided, @event.Review, CommentCopies: @event.CommentCopies);
    }

    public void Apply(NonMemberFeedbackEvaluatorDispatched @event)
    {
        NonMemberEvaluatorsDispatched++;
        if (_nonMemberFeedback.TryGetValue(@event.FeedbackKey, out NonMemberFeedbackItem? item))
        {
            _nonMemberFeedback[@event.FeedbackKey] = item.WithEvaluatorDispatched(@event.SessionId, @event.AssessmentPath);
        }
    }

    public void Apply(NonMemberFeedbackEvaluationRecorded @event)
    {
        if (_nonMemberFeedback.TryGetValue(@event.FeedbackKey, out NonMemberFeedbackItem? item))
        {
            _nonMemberFeedback[@event.FeedbackKey] =
                item.WithEvaluationRecorded(@event.Outcome, @event.SessionId, @event.Recommendation, @event.Reason);
        }
    }

    public void Apply(NonMemberFeedbackAdmitted @event) =>
        SetNonMemberFeedbackStatus(@event.FeedbackKey, NonMemberFeedbackStatus.Admitted);

    public void Apply(NonMemberFeedbackDeclined @event) =>
        SetNonMemberFeedbackStatus(@event.FeedbackKey, NonMemberFeedbackStatus.Declined);

    public void Apply(NonMemberFeedbackWithdrawn @event) =>
        SetNonMemberFeedbackStatus(@event.FeedbackKey, NonMemberFeedbackStatus.Withdrawn);

    private void SetNonMemberFeedbackStatus(string key, NonMemberFeedbackStatus status)
    {
        if (_nonMemberFeedback.TryGetValue(key, out NonMemberFeedbackItem? item))
        {
            _nonMemberFeedback[key] = item with { Status = status };
        }
    }

    public void Apply(TaskReopened @event)
    {
        FollowUpBranch = @event.Branch;
        FollowUpKind = @event.Kind ?? FollowUpKind.Unknown;
        FollowUpPullRequestHeadSha = @event.PullRequestHeadSha;
        StackReplayUpstreamCommit = @event.StackReplayUpstreamCommit;
        StackReplayOntoCommit = @event.StackReplayOntoCommit;
        ChangesRequestedReviews = @event.ChangesRequestedReviews ?? [];
        ReviewReadScope = @event.ReviewReadScope;
        UnreadTriageReportPath = null;
        FollowUpTriageReportPath = @event.TriageReportPath;
        foreach (ChangesRequestedReview carried in @event.ChangesRequestedReviews ?? [])
        {
            // The owner's go dispatches ONE lap for a review: marking it carried is what stops a
            // later poll, with the head moved on, from dispatching it a second time.
            if (_nonMemberFeedback.TryGetValue(carried.ReviewUrl, out NonMemberFeedbackItem? item))
            {
                _nonMemberFeedback[carried.ReviewUrl] = item with { Dispatched = true };
            }
        }

        // Copied out before ANYTHING here clears a list, because a caller is allowed to hand the
        // reopen this aggregate's own exposed list straight back — h9k pr resolve does exactly
        // that with the thread detail, having made no provider read of its own — and clearing
        // first would empty the source it is about to read from (self-review, this task: it did).
        // Above the branch below rather than just above the assignments, because the manual arm of
        // it calls ResetAutomaticCloseoutState, which clears both of these too: the same alias
        // emptied one step earlier (independent pre-PR review, cycle 1, fix session's own sweep).
        string[] knownThreadIds = [.. @event.KnownHumanReviewThreadIds ?? []];
        ReviewThreadReference[] knownThreads = [.. @event.HumanReviewThreads ?? []];
        string[] knownRequestLogins = [.. @event.KnownPendingReviewRequestLogins ?? []];

        if (@event.Automatic && @event.Kind == FollowUpKind.StackReplay)
        {
            // A replay spends its own budget and nothing else's — see StackReplaysDispatched's own
            // doc for why the lifetime ceiling is deliberately left alone here. The obstruction
            // bookkeeping is left alone too: this lap cleared no obstruction of this task's own, so
            // touching LastAutomaticObstructionKey would tell the NEXT decision that whatever it
            // was working on had changed, restarting a progress count that should have kept
            // climbing.
            StackReplaysDispatched++;
        }
        else if (@event.Automatic)
        {
            CloseoutAttempts++;
            ConsecutiveObstructionLaps = @event.ObstructionKey is not null
                    && @event.ObstructionKey == LastAutomaticObstructionKey
                ? ConsecutiveObstructionLaps + 1
                : 1;
            LastAutomaticObstructionKey = @event.ObstructionKey;
            if (@event.ObstructionSummary is not null)
            {
                _automaticLapHistory.Add(@event.ObstructionSummary);
            }
        }
        else
        {
            ResetAutomaticCloseoutState();
            // A human's own manual reopen is exactly the "a human has looked" event that lets
            // automatic stack replay resume for a taken-over child (ResumedAfterHolderChange's own
            // doc) — cleared here rather than inside the shared reset, which an ordinary automatic
            // TaskCompleted also runs whenever a run lands on a fresh pull request and must not
            // disarm this flag by that route (independent pre-PR review, cycle 1, adversarial lens).
            ResumedAfterHolderChange = false;
        }

        _knownHumanReviewThreadIds.Clear();
        _knownHumanReviewThreadIds.AddRange(knownThreadIds);
        _knownHumanReviewThreads.Clear();
        _knownHumanReviewThreads.AddRange(knownThreads);
        _knownPendingReviewRequestLogins.Clear();
        _knownPendingReviewRequestLogins.AddRange(knownRequestLogins);

        ClaimedByNodeId = null;
        PendingQuestionId = null;
        // Same invariant Apply(TaskRequeued) restores: a deliberately-claimed Blocked task
        // (h9k task start --acknowledge-unmet-dependencies) that reached Done/Reopened while
        // still carrying an unmet dependency — Claim never clears _unmetDependencies, only
        // Assign does — must not resurface as Queued while that dependency is still on record
        // unmet, or a closeout-dispatched follow-up runs headless behind the still-open blocker.
        State = _unmetDependencies.Count == 0 ? TaskState.Queued : TaskState.Blocked;
        // Landing on Blocked leaves no new run to take over this one's watch — nulling
        // CurrentRunId unconditionally, the way every other give-the-claim-back event does,
        // would silently drop CloseoutEngine's own merge/close detection for the pull request
        // this reopen just parked behind an open dependency, and would leave a later
        // h9k pr resolve (once the blocker clears) with no recorded run to follow up on at all
        // (adversarial review, cycle 1, on h9k task start). Landing on Queued still nulls it:
        // the next claim (TaskClaimed) overwrites it with the follow-up's own fresh run id
        // moments later, same as every sibling event.
        CurrentRunId = State == TaskState.Blocked ? @event.PreviousRunId : null;
        EndAnyOpenReviewLap();
        // TaskDecider.Reopen refuses a pr-review task outright, so this is defence rather than a
        // reachable path today — but a reopen lands the task Queued or Blocked, and a
        // follow-through flag surviving into either would advertise a watch nothing is doing.
        EndAnyPrReviewFollowThrough();
    }

    /// <summary>
    /// Closes <see cref="ReviewLapOpen"/> wherever a task gives its claim back, because a lap
    /// cannot outlive the claim it rides on: <c>h9k pr approve</c> / <c>h9k pr request-changes</c>
    /// refuse a task with no <see cref="CurrentRunId"/> ("no run to record the verdict against"),
    /// so once one of these events lands the verdict that would otherwise close the lap is
    /// unreachable and the flag can only ever be wrong from then on.
    /// <para>
    /// The flag was previously cleared by <see cref="Apply(Events.PullRequestReviewVerdictDelivered)"/>
    /// alone, which left exactly one honest way to leave a lap — <c>h9k task release</c>, accepted
    /// because a lap's claim carries the interactive <see cref="Guid.Empty"/> sentinel — with the
    /// flag stuck true forever. The daemon then read it on a LATER, automated run of the same task
    /// and skipped that run's adoption as "a reviewer owns it": a dead agent never failed, a live
    /// one never re-monitored, and the task Claimed indefinitely with no lease to expire
    /// (independent pre-PR review, cycle 1, adversarial lens).
    /// </para>
    /// <para>
    /// <see cref="ReviewLapRunId"/> and <see cref="ReviewLapWorktreePath"/> are deliberately left
    /// alone, the same choice the verdict makes: they are provenance of a lap that happened, and
    /// the pair a reader wants afterwards is "a lap ran, on this run" whether it ended in a
    /// verdict or in the reviewer walking away.
    /// </para>
    /// </summary>
    private void EndAnyOpenReviewLap() => ReviewLapOpen = false;

    /// <summary>
    /// Zeroes every automatic-closeout counter — the progress cap
    /// (<see cref="ConsecutiveObstructionLaps"/>, <see cref="LastAutomaticObstructionKey"/>,
    /// <see cref="AutomaticLapHistory"/>) and the lifetime ceiling (<see cref="CloseoutAttempts"/>)
    /// — along with the human-engagement watermarks, so closeout starts unencumbered whenever a
    /// human grants a fresh attempt (a manual <c>TaskReopened</c>) or the task lands on a pull
    /// request its spend was never scoped to (a <c>h9k task retry</c> that opens a second pull
    /// request; independent pre-PR review, 2026-08-23). Without the latter case, a task retried
    /// onto PR#2 would start pre-debited and pre-capped by PR#1's spend, and a lifetime-ceiling
    /// park would misattribute PR#1's lap history to a pull request that no longer exists — the
    /// unobserved-fact attribution AGENTS.md's never-guess rule forbids.
    /// </summary>
    private void ResetAutomaticCloseoutState()
    {
        CloseoutAttempts = 0;
        StackReplaysDispatched = 0;
        ConsecutiveObstructionLaps = 0;
        LastAutomaticObstructionKey = null;
        _automaticLapHistory.Clear();
        _knownHumanReviewThreadIds.Clear();
        // Cleared beside the ids, never apart from them: the two lists name the same threads, and
        // a reset that wiped one and kept the other would carry a PREVIOUS pull request's thread
        // references onto a new one — so a retry onto PR#2 would hand h9k pr resolve PR#1's
        // thread ids, authors, and links as observations about PR#2, and h9k task show would link
        // an operator to a thread on a closed pull request (independent pre-PR review, cycle 1,
        // adversarial lens).
        _knownHumanReviewThreads.Clear();
        _knownPendingReviewRequestLogins.Clear();
        // A human grant (a manual h9k pr resolve) or a fresh pull request (a retry that opens a
        // second one) restarts the pre-approved auto-merge budget alongside the ordinary closeout
        // one, the same "matching the existing pr-resolve retry-budget pattern" the feature's own
        // acceptance criteria calls for.
        MechanicalResolutionAttempts = 0;
    }

    // The mirror of TaskRetried, from Claimed (interactive) rather than Failed: the branch an
    // operator cut interactively is what the next claim — headless dispatch, through the
    // ordinary Queued path — resumes via RetryBranch, exactly like a human-requested retry's
    // surviving branch (Decisions Log #25).
    public void Apply(TaskHandedBack @event)
    {
        RetryBranch = @event.Branch;
        // A human's own explicit handback names the branch to resume — never a stale carry-over
        // from an earlier foreign-node claim this task may have passed through before failing
        // (self-review finding: RunLauncher's loud-by-name failure is for that shape only, and an
        // ordinary handback's own missing branch keeps its long-standing fallback to a fresh cut).
        RetryBranchResumesForeignNode = false;
        ClaimedByNodeId = null;
        CurrentRunId = null;
        PendingQuestionId = null;
        EndAnyOpenReviewLap();
        // The one explicit human act that clears interactive mode (design ruling R9): the task
        // goes back to the machine, headless from here, and every later boundary this run's
        // engines own goes back to advancing on its own.
        InteractiveModeEnabled = false;
        // Same invariant Apply(TaskRequeued) restores: a handback out of a deliberately-claimed
        // Blocked task must not resurface as Queued while a dependency is still on record unmet.
        State = _unmetDependencies.Count == 0 ? TaskState.Queued : TaskState.Blocked;
    }

    public void Apply(TaskFailed @event) => State = TaskState.Failed;

    /// <summary>
    /// Records a spike's own verdict (task: a spike is a run, not a walk). Never changes
    /// <see cref="State"/> itself — this is always appended alongside a <see cref="TaskCompleted"/>
    /// in the same batch, which is what actually reaches Done, exactly as
    /// <see cref="Apply(PullRequestReviewFollowThroughOpened)"/>'s sibling event does for its own
    /// finalize.
    /// </summary>
    public void Apply(SpikeConcluded @event)
    {
        SpikeVerdict = @event.Verdict;
        SpikeVerdictReason = @event.Reason;
        SpikeFindingsPath = @event.FindingsPath;
    }

    // The failure stays on the stream; resolve only moves the state and records where the
    // work landed. A resolved task is Done like any other — reopenable when it has a PR.
    public void Apply(TaskResolved @event)
    {
        if (@event.PullRequestUrl is not null && @event.PullRequestUrl != PullRequestUrl)
        {
            ResetAutomaticCloseoutState();
            // h9k task resolve is a human's own explicit call on where the work landed — the same
            // "a human has looked" event a manual TaskReopened clears this flag for (see that
            // branch's own comment) — never reached by an automatic engine the way TaskCompleted is.
            ResumedAfterHolderChange = false;
        }

        PullRequestUrl = @event.PullRequestUrl ?? PullRequestUrl;
        FollowUpBranch = null;
        FollowUpKind = FollowUpKind.Unknown;
        FollowUpPullRequestHeadSha = null;
        StackReplayUpstreamCommit = null;
        StackReplayOntoCommit = null;
        ChangesRequestedReviews = [];
        RetryBranch = null;
        RetryBranchResumesForeignNode = false;
        State = TaskState.Done;
        // Same reasoning as Apply(TaskCompleted): a resolved task reaches Done without ever
        // routing back through Apply(TaskClaimed), so a marker set earlier in its life would
        // otherwise survive it.
        QueuePriorityMarked = false;
        // Same case as Apply(TaskCompleted): a lap left open on a task closed the older way.
        EndAnyOpenReviewLap();
        // Same case again, reached the one way Resolve can reach it: a waiting review's own later
        // run failed — a scoped lap that died — leaving the follow-through flag standing on a
        // FAILED task, which is the only state TaskDecider.Resolve accepts (Decisions Log #27).
        // Resolve is therefore never the reviewer's lever for ending a live follow-through, and
        // nothing on this feature advertises it as one (independent pre-PR review, cycle 1, both
        // lenses); it is the attestation exit from that failure, and Done ends the watch on the
        // way through.
        EndAnyPrReviewFollowThrough();
    }

    public void Apply(TaskRetried @event)
    {
        RetryBranch = @event.Branch;
        // Same reasoning as Apply(TaskHandedBack): a human-requested retry names its own branch,
        // so any RetryBranchResumesForeignNode left true by an earlier foreign-node claim must not
        // survive onto it.
        RetryBranchResumesForeignNode = false;
        ClaimedByNodeId = null;
        CurrentRunId = null;
        PendingQuestionId = null;
        EndAnyOpenReviewLap();
        // Same invariant Apply(TaskRequeued) restores: Retry runs from Failed, and a deliberately-
        // claimed Blocked task whose worktree cut failed can still carry an unmet dependency here.
        State = _unmetDependencies.Count == 0 ? TaskState.Queued : TaskState.Blocked;
    }

    // Publication is a side errand rather than a lifecycle move: the task's state is untouched
    // by all three of these, because asking for a card, spawning the session, and the session
    // ending say nothing about whether the work is drafted, queued, or done. What they move is
    // the pending marker the daemon's loop reads.
    public void Apply(WorkItemPublicationRequested @event)
    {
        PendingPublicationProvider = @event.Provider;
        PendingPublicationProjectKey = @event.ProjectKey;
        PublicationSessionDispatched = false;
    }

    // Dispatched is the whole of what this aggregate needs: it is the guard that stops a second
    // session, and it is true from the moment the dispatch is committed — before the process
    // exists. Which process it turned out to be (WorkItemPublicationSessionStarted) is a question
    // only the daemon's adoption asks, so it is projected onto TaskDetails and deliberately not
    // applied here.
    public void Apply(WorkItemPublicationDispatched @event) => PublicationSessionDispatched = true;

    /// <summary>
    /// True from the moment <c>h9k task challenge</c> was run on this node until the daemon dispatches the
    /// session or records the challenge as failed. The request is node-scoped, so on any other node this stays
    /// false and its <c>h9k task show</c> says nothing about it.
    /// </summary>
    public bool ChallengeRequested { get; private set; }

    /// <summary>The session of a challenge dispatched and not yet recorded, or null when none is running.</summary>
    public Guid? RunningChallengeSessionId { get; private set; }

    /// <summary>The newest recorded challenge outcome, verdict or failure: what <c>h9k task show</c> prints.</summary>
    public DraftChallengeRecorded? LatestChallengeOutcome { get; private set; }

    /// <summary>
    /// The newest recorded challenge that produced a verdict, which is all the publish gate reads: a newer verdict
    /// replaces an older one, and a failure replaces nothing.
    /// </summary>
    public DraftChallengeRecorded? LatestChallengeVerdict { get; private set; }

    /// <summary>
    /// Whether the draft was revised after <see cref="LatestChallengeVerdict"/> landed, in stream order: the one
    /// fact the publish gate reads. Revising is how a verdict gets applied, so it is what lets a
    /// <c>publish as revised</c> holding a must through, and only a revision made once the verdict exists can have
    /// applied it: a revision made while the session ran never counts here.
    /// </summary>
    public bool RevisedSinceChallengeVerdict { get; private set; }

    /// <summary>
    /// Whether a feedback step's judging session (<see cref="RefinementPurpose.JudgeVerdict"/>) ended with a readable
    /// outcome after <see cref="LatestChallengeVerdict"/> landed, in stream order. That session applies the changes it
    /// accepts and records a reason for each it declines, so its ending is the verdict applied even when it revised
    /// nothing, and the publish gate reads it beside <see cref="RevisedSinceChallengeVerdict"/>.
    /// </summary>
    public bool JudgedSinceChallengeVerdict { get; private set; }

    /// <summary>
    /// Whether <see cref="LatestChallengeVerdict"/> judged an older draft than the one now on record, because the
    /// draft was revised while its session ran. The session's prompt was built at dispatch and the session runs for
    /// up to half an hour, so such a verdict is about text that has since changed. A display fact only
    /// (<c>h9k task show</c> says so): the gate never reads it, because that revision could not have applied a
    /// change the verdict had not yet made.
    /// </summary>
    public bool LatestChallengeVerdictJudgedOlderDraft { get; private set; }

    /// <summary>Whether the draft was revised after the running challenge was dispatched; see <see cref="LatestChallengeVerdictJudgedOlderDraft"/>.</summary>
    public bool RevisedWhileChallengeRan { get; private set; }

    /// <summary>
    /// Whether the draft was revised, in a way a challenge reads, since the last challenge verdict or refinement outcome
    /// was recorded for it. Unlike <see cref="RevisedSinceChallengeVerdict"/> a refinement's outcome clears it, because the
    /// plan's own revision is applied before that outcome is recorded: what is left standing is a person's revision made
    /// after the plan declared the draft ready, or while a session ran, which no session has read. A plan reads it before it publishes.
    /// </summary>
    public bool RevisedSinceLastDraftSession { get; private set; }

    public void Apply(DraftChallengeRequested @event) => ChallengeRequested = true;

    public void Apply(DraftChallengeDispatched @event)
    {
        ChallengeRequested = false;
        RunningChallengeSessionId = @event.SessionId;
        RevisedWhileChallengeRan = false;
    }

    public void Apply(DraftChallengeRecorded @event)
    {
        bool expiry = @event.Failure == ChallengeFailureReason.DispatchExpired;
        if (!DraftSessionOutcomeRule.Applies(
            @event.SessionId, expiry, RunningChallengeSessionId, LatestChallengeOutcome?.SessionId,
            LatestChallengeOutcome?.Failure == ChallengeFailureReason.DispatchExpired))
        {
            return;
        }

        // An outcome arriving after another node's expiry ended its session leaves a request filed since then standing:
        // that request is for a later session, and this outcome says nothing about it.
        if (@event.SessionId is null || RunningChallengeSessionId is not null)
        {
            ChallengeRequested = false;
        }

        RunningChallengeSessionId = null;
        LatestChallengeOutcome = @event;
        if (expiry)
        {
            // The expired session read nothing this node knows of, so the revision facts wait for its own outcome.
            return;
        }

        if (@event.IsVerdict)
        {
            LatestChallengeVerdict = @event;
            RevisedSinceChallengeVerdict = false;
            JudgedSinceChallengeVerdict = false;
            LatestChallengeVerdictJudgedOlderDraft = RevisedWhileChallengeRan;

            // A revision made while this challenge ran is text the verdict never read, so it is still unread.
            RevisedSinceLastDraftSession &= RevisedWhileChallengeRan;
        }

        RevisedWhileChallengeRan = false;
    }

    /// <summary>The refinement session of a plan dispatched and not yet recorded, or null when none is running.</summary>
    public Guid? RunningRefinementSessionId { get; private set; }

    /// <summary>The newest recorded refinement outcome, applied or not: what <c>h9k task show</c> prints.</summary>
    public DraftRefinementRecorded? LatestRefinementOutcome { get; private set; }

    /// <summary>
    /// Whether the draft was revised, in a way the prompt carries, after the running refinement session was dispatched.
    /// The daemon's draft-changed check reads exactly this: a revision from that session is applied only to the draft
    /// the session read. The stream's version cannot answer it, because it moves for events that change nothing about
    /// the draft (a challenge's request, a spend record).
    /// </summary>
    public bool RevisedWhileRefinementRan { get; private set; }

    public void Apply(DraftRefinementDispatched @event)
    {
        RunningRefinementSessionId = @event.SessionId;
        RevisedWhileRefinementRan = false;
    }

    public void Apply(DraftRefinementRecorded @event)
    {
        bool expiry = @event.Failure == RefinementFailureReason.DispatchExpired;
        if (!DraftSessionOutcomeRule.Applies(
            @event.SessionId, expiry, RunningRefinementSessionId, LatestRefinementOutcome?.SessionId,
            LatestRefinementOutcome?.Failure == RefinementFailureReason.DispatchExpired))
        {
            return;
        }

        RunningRefinementSessionId = null;
        LatestRefinementOutcome = @event;
        JudgedSinceChallengeVerdict |= ChallengeGate.JudgedTheVerdict(@event, LatestChallengeVerdict);
        if (expiry)
        {
            // The expired session read nothing this node knows of, so the revision facts wait for its own outcome.
            return;
        }

        // The session read the draft as it stood at dispatch and its own revision does not count, so what a person changed
        // while it ran is the one thing left that no session has read. A dispatch refused before any session ran read
        // nothing, so it leaves a revision no session has read standing.
        if (@event.SessionId is not null)
        {
            RevisedSinceLastDraftSession = RevisedWhileRefinementRan;
            RevisedWhileRefinementRan = false;
        }
    }

    public void Apply(FeedbackStepStarted @event)
    {
        FeedbackStepBegun = true;
        FeedbackStep = @event;
        FeedbackStepResult = null;
        FeedbackStepPlanId = null;
        RunningFeedbackCheckSessionId = null;
    }

    public void Apply(FeedbackCheckDispatched @event)
    {
        RunningFeedbackCheckSessionId = @event.SessionId;
        LatestFeedbackCheckDispatch = @event;
    }

    public void Apply(FeedbackCheckRecorded @event)
    {
        // An outcome for a session that is not the one running arrived late and says nothing about the running one.
        if (@event.SessionId is { } recorded && RunningFeedbackCheckSessionId is { } running && recorded != running)
        {
            return;
        }

        // A session ends once: a second record for a session that already has one (a sweep that read the task a moment before the
        // check's own record landed, then recorded a restart) must not replace the answer the first one gave.
        if (@event.SessionId is { } again && LatestFeedbackCheck?.SessionId == again)
        {
            return;
        }

        RunningFeedbackCheckSessionId = null;
        LatestFeedbackCheck = @event;
    }

    public void Apply(FeedbackStepRefinementBegun @event) => FeedbackStepPlanId = @event.PlanId;

    public void Apply(FeedbackStepOutcomeRecorded @event)
    {
        FeedbackStepBegun = true;
        FeedbackStepResult = @event;
        RunningFeedbackCheckSessionId = null;

        // Any outcome recorded while the hold still stands ends it, and the task goes Blocked to Queued when nothing else still
        // holds it, so a step can never end with a Blocked task nothing is left to free. A remote parent that went back to waiting
        // while the step ran keeps it Blocked, and the ordinary door releases it later because the step has begun and no longer holds.
        bool wasHeld = FeedbackStepHeld;
        FeedbackStepHeld = false;
        if (wasHeld && State == TaskState.Blocked && NothingLeftToWaitFor)
        {
            State = TaskState.Queued;
        }
    }

    public void Apply(WorkItemPublicationCompleted @event)
    {
        PendingPublicationProvider = null;
        PendingPublicationProjectKey = JiraProjectKey.None;
        PublicationSessionDispatched = false;
    }

    // The link is the errand's real ending, whether or not the session that produced it has
    // exited yet: once the task carries a reference there is nothing left to publish, and a
    // pending marker left standing would let the next sweep dispatch a second card for a task
    // that already has one.
    public void Apply(WorkItemLinked @event)
    {
        ExternalReference = @event.Reference;
        PendingPublicationProvider = null;
        PendingPublicationProjectKey = JiraProjectKey.None;
        PublicationSessionDispatched = false;
    }

    // Requested, then zero or more auth failures, then finally a success or a terminal (non-auth)
    // failure: the shape that lets a rejected credential retry the identical payload rather than
    // losing it (Brian's design, 2026-08-28).
    public void Apply(JiraWriteRequested @event)
    {
        PendingJiraWriteId = @event.WriteId;
        PendingJiraWriteOperation = @event.Operation;
        PendingJiraWriteIssueKey = @event.IssueKey;
        PendingJiraWritePayloadJson = @event.PayloadJson;
        PendingJiraWriteRequestedByOwnerId = @event.RequestedByOwnerId;
        PendingJiraWriteFailureReason = null;
        PendingJiraWriteIsAuthFailure = false;
        if (@event.Operation == JiraWriteOperation.Create)
        {
            FirstJiraCreateRequestedAt ??= @event.RequestedAt;
        }
    }

    public void Apply(JiraWriteSucceeded @event)
    {
        if (PendingJiraWriteId != @event.WriteId)
        {
            return;
        }

        ClearPendingJiraWrite();
    }

    public void Apply(JiraWriteFailed @event)
    {
        if (PendingJiraWriteId != @event.WriteId)
        {
            return;
        }

        if (@event.IsAuthFailure)
        {
            // Kept pending on purpose: the payload that just failed is exactly what the retry
            // sweep re-attempts once the connection is fixed, so nothing about the request is forgotten.
            PendingJiraWriteFailureReason = @event.Reason;
            PendingJiraWriteIsAuthFailure = true;
        }
        else
        {
            ClearPendingJiraWrite();
        }
    }

    public void Apply(JiraMergeNoticeQueued @event) => HasQueuedJiraMergeNotice = true;

    public void Apply(JiraMergeNoticeAttempted @event) => HasQueuedJiraMergeNotice = false;

    public void Apply(PullRequestReviewAssignmentObserved @event) => AutoPrReviewAssigneeLogin = @event.AssigneeLogin;

    public void Apply(PullRequestReviewGateParked @event)
    {
        PrReviewGateParked = true;
        PrReviewGateParkedAuthorLogin = @event.AuthorLogin;
        PrReviewGateParkedAuthorAccountId = @event.AuthorAccountId;
        PrReviewGateParkedAuthorAssociation = @event.AuthorAssociation;
        PrReviewGateParkedHeadOwner = @event.HeadOwner;
        PrReviewGateParkedIsCrossRepository = @event.IsCrossRepository;
        PrReviewGateParkedIsPrivate = @event.IsPrivate;
        PrReviewGateParkedChangedFileCount = @event.ChangedFileCount;
        PrReviewGateParkedMemberAccountIds = @event.MemberAccountIds;
        PrReviewGateParkedMembersWithoutDeclaredAccount = @event.MembersWithoutDeclaredAccount;
        PrReviewGateParkedTitle = @event.Title;
    }

    // The atomic union of Apply(TaskRequeued) and Apply(TaskUnassigned), the identical shape
    // Apply(TaskInteractiveClaimUnassigned) gives an interactive release: everything the claim
    // owns is cleared and everything the assignment owns is cleared in the one write, landing
    // unconditionally on Published, so there is no intermediate Queued/Blocked state a dispatcher
    // could ever observe this task in before a human has looked at the pre-flight's own verdict.
    public void Apply(PrReviewPreflightParked @event)
    {
        ClaimedByNodeId = null;
        CurrentRunId = null;
        PendingQuestionId = null;
        EndAnyOpenReviewLap();

        AssignedOwnerId = null;
        AssignedOwnerFingerprint = null;
        ReleaseAssigneeUnlessKept(@event.KeepsAssignee);
        PlacedOnNodeId = null;
        _unmetDependencies.Clear();
        _deadDependencies.Clear();
        _deadDependencyReasons.Clear();
        DependencyFailureReason = null;
        _acknowledgedUnmetDependencyIds.Clear();
        State = TaskState.Published;

        PrReviewPreflightUnsafe = true;
        PrReviewPreflightParkedSurfaces = @event.Surfaces;
        PrReviewPreflightParkedHeadRefOid = @event.HeadRefOid;
        PrReviewPreflightParkedVerdict = @event.Verdict;
        PrReviewPreflightParkedReason = @event.Reason;

        // Recomputed fresh from this event's own flag, the identical "never OR-accumulated"
        // treatment Apply(TaskRequeued) gives it (that Apply's own doc): an unsafe verdict for a
        // pre-flight gating a mention follow-up's own checkout still owes that mention an answer,
        // so the next h9k task queue must reach LaunchPrReviewMentionFollowUpAsync rather than an
        // unrequested full review (independent pre-PR review, cycle 7, adversarial lens) — without
        // this, the flag stayed at whatever TaskRequeued last set it to (false on a first attempt),
        // Apply(TaskAssigned) never touches it either, and the mentioning comment was never
        // answered.
        PendingMentionFollowUpAfterPreflight = @event.IsMentionFollowUp;
    }

    // State is never touched here (see the event's own doc comment): the caller that appends
    // this decides Concluded from the state it read before appending, and a following
    // TaskAbandoned (never this Apply) is what actually moves State when it concluded the task.
    public void Apply(PullRequestReviewAssignmentRecalled @event) => AutoPrReviewAssigneeLogin = null;

    // State is never touched here: a mention attaches to whatever state the task is already in
    // (Queued, Claimed, AwaitingAuthor, NeedsHuman) — the caller that appends this is the one
    // that decides, separately, whether the mention also earns a mint, a claim, or a dispatched
    // follow-up, all of which carry their own events.
    public void Apply(PullRequestReviewMentionObserved @event)
    {
        LatestMentionCommentId = @event.CommentId;
        LatestMentionAuthorLogin = @event.CommentAuthorLogin;
        LatestMentionTaggedLogin = @event.MentionedLogin;
        LatestMentionBody = @event.CommentBody;
        LatestMentionUrl = @event.CommentUrl;
        LatestMentionCreatedAt = @event.CommentCreatedAt;
        LatestMentionCommentDatabaseId = @event.CommentDatabaseId;
        // Only the minting event can carry it (see the event's own doc), and nothing ever clears it:
        // every later dispatch of this task is still the answer lap, never the two-lens review.
        if (@event.MintedTask && @event.AnswerOnly)
        {
            AnswersMentionOnly = true;
        }
    }

    // The claim that started a mention follow-up is given back (see the event's own doc): the
    // pre-claim facts come from the event itself, so this fold never depends on what the claim
    // overwrote. The claim's own run id leaves the history too, since no run stream was ever
    // opened under it.
    public void Apply(PullRequestReviewMentionFollowUpSkipped @event)
    {
        State = @event.ReturnedToState;
        CurrentRunId = @event.ReturnedToRunId;
        ClaimedByNodeId = @event.ReturnedToNodeId;
        _runIds.Remove(@event.RunId);
        PendingMentionFollowUpAfterPreflight = false;
    }

    public void Apply(PullRequestReviewLapOpened @event)
    {
        ReviewLapOpen = true;
        ReviewLapRunId = @event.RunId;
        // Blank means --no-worktree skipped the checkout, which is an absence and is stored as
        // one rather than as an empty path a caller might hand to `git worktree remove`.
        ReviewLapWorktreePath = @event.WorktreePath.IsNotBlank() ? @event.WorktreePath : null;
    }

    // State is never touched here: the verdict is a GitHub review that already happened, and
    // what moves this task to Done is the run's own PrReviewDelivered reaching PrReviewEngine's
    // finalize — exactly as h9k review resolve --merge-ready already did before this feature.
    public void Apply(PullRequestReviewVerdictDelivered @event)
    {
        ReviewLapOpen = false;
        ReviewerVerdict = @event.Verdict;
    }

    // The one place a pr-review task's own finalize now lands instead of Done (task: a pr-review
    // task stays open while the pull request's review threads are unresolved). CurrentRunId is
    // deliberately kept: the run has ended, but it is what the scoped lap
    // (h9k pr review --since-my-review) reads the original findings report from, and clearing it
    // would leave a waiting task unable to name the review it is waiting on.
    public void Apply(PullRequestReviewFollowThroughOpened @event)
    {
        PrReviewFollowThroughOpen = true;
        PrReviewFollowThroughPullRequestUrl = @event.PullRequestUrl;
        PrReviewFollowThroughRunId = @event.RunId;
        PrReviewFollowThroughObserved = false;
        PrReviewReviewerLogin = null;
        PrReviewReReviewRequested = false;
        PrReviewAuthorActivitySummary = null;
        PrReviewObservedCommitCount = null;
        PrReviewReviewerReviewId = null;
        PrReviewReviewBaselined = false;
        _prReviewThreads.Clear();
        _prReviewReviewedThreads.Clear();
        PrReviewObservedHeadSha = @event.HeadSha;
        PrReviewReviewedHeadSha = @event.HeadSha;
        State = TaskState.AwaitingAuthor;
        // Same dead end Apply(TaskCompleted) reasons about: a marker bought for a dispatch slot
        // that a waiting task will not take must not survive into the state it waits in.
        QueuePriorityMarked = false;
        EndAnyOpenReviewLap();
    }

    // State is never touched here (see the event's own doc): this is the watermark a LATER poll
    // compares against, and what moves the task is the PullRequestReviewAuthorResponded appended
    // beside it, or an ordinary TaskCompleted.
    public void Apply(PullRequestReviewFollowThroughObserved @event)
    {
        // The FIRST observation of this follow-through fixes the review's own anchor and no later
        // one touches it again (see PrReviewReviewedThreads): that is what the scoped lap diffs
        // against, and advancing it with the poll would erase exactly the replies the needs-you
        // line was about.
        if (!PrReviewFollowThroughObserved)
        {
            _prReviewReviewedThreads.AddRange(@event.Threads);
        }

        PrReviewFollowThroughObserved = true;
        PrReviewReviewerLogin = @event.ReviewerLogin;
        _prReviewThreads.Clear();
        _prReviewThreads.AddRange(@event.Threads);
        PrReviewReReviewRequested = @event.ReReviewRequested;
        PrReviewObservedHeadSha = @event.HeadSha;
        PrReviewObservedCommitCount = @event.CommitCount;
        PrReviewReviewerReviewId = @event.ReviewerReviewId;
        PrReviewReviewBaselined = @event.ReviewerReviewBaselined;
    }

    // Ordered after the observation it rides with, which is why nothing about the watermark is
    // touched here: that event already re-baselined it, so the same replies cannot fire a second
    // notification on the next poll.
    public void Apply(PullRequestReviewAuthorResponded @event)
    {
        PrReviewAuthorActivitySummary = @event.Summary;
        State = TaskState.NeedsHuman;
    }

    /// <summary>
    /// Stops the follow-through, because whatever reaches here has ended it: Done
    /// (<see cref="Apply(TaskCompleted)"/>, <see cref="Apply(TaskResolved)"/>) or a human walking
    /// away (<see cref="Apply(TaskAbandoned)"/>). What it clears is everything that would go on
    /// speaking as if the watch were live — the open flag, an outstanding re-review request, the
    /// author-activity line, and the two thread watermarks a scoped lap diffs against. Left
    /// standing, the flag alone would keep the closeout watcher's follow-through sweep spending a
    /// <c>gh</c> read per interval, forever, on a task nothing will act on again — and the
    /// summary would keep a stale "the author replied" line on a row whose story is over.
    /// <para>
    /// The rest is deliberately left alone, the same choice <see cref="EndAnyOpenReviewLap"/>
    /// makes for the lap's own run and worktree: <see cref="PrReviewFollowThroughPullRequestUrl"/>,
    /// <see cref="PrReviewFollowThroughRunId"/>, <see cref="PrReviewFollowThroughObserved"/>,
    /// <see cref="PrReviewReviewerLogin"/>, <see cref="PrReviewReviewedHeadSha"/>,
    /// <see cref="PrReviewObservedHeadSha"/> and <see cref="PrReviewObservedCommitCount"/> are
    /// provenance — which pull request was followed through, on whose behalf, whether it was ever
    /// looked at, and what the last look actually saw — and a reader of a closed-out task wants
    /// those facts more than they want the fields blank. None of them can restart anything,
    /// because every reader of them gates on the follow-through being open first.
    /// </para>
    /// </summary>
    private void EndAnyPrReviewFollowThrough()
    {
        PrReviewFollowThroughOpen = false;
        PrReviewReReviewRequested = false;
        PrReviewAuthorActivitySummary = null;
        _prReviewThreads.Clear();
        _prReviewReviewedThreads.Clear();
    }

    /// <summary>
    /// Whether this task's own <c>--from-pr</c> adoption should be answered by naming THIS task
    /// rather than minting a second one (task: a pr-review task stays open while the pull
    /// request's review threads are unresolved). Both a waiting review and a completed one
    /// qualify: the waiting one is genuinely still live on that pull request, and the completed
    /// one is the record of a review whose findings and verdict a second adoption would abandon.
    /// </summary>
    public bool HoldsPullRequestForRepeatAdoption =>
        Type == TaskType.PrReview
        && (State == TaskState.AwaitingAuthor
            || State == TaskState.Done
            || (State == TaskState.NeedsHuman && PrReviewFollowThroughOpen));

    private void ClearPendingJiraWrite()
    {
        PendingJiraWriteId = null;
        PendingJiraWriteOperation = JiraWriteOperation.Unknown;
        PendingJiraWriteIssueKey = null;
        PendingJiraWritePayloadJson = null;
        PendingJiraWriteFailureReason = null;
        PendingJiraWriteIsAuthFailure = false;
    }

    // Abandoning consumes the pending-work markers like Complete and Resolve do — a dead
    // task must not advertise a resumable branch — and clears the pending question so a
    // late answer cannot flip an Abandoned task back to Claimed (Answer guards on
    // PendingQuestionId, not on state).
    public void Apply(TaskAbandoned @event)
    {
        PendingQuestionId = null;
        FollowUpBranch = null;
        FollowUpKind = FollowUpKind.Unknown;
        FollowUpPullRequestHeadSha = null;
        StackReplayUpstreamCommit = null;
        StackReplayOntoCommit = null;
        ChangesRequestedReviews = [];
        ReviewReadScope = null;
        RetryBranch = null;
        RetryBranchResumesForeignNode = false;
        // An abandoned task is no longer held: nothing is left to release, and a hold that outlived the task would read as live.
        FeedbackStepHeld = false;
        State = TaskState.Abandoned;
        // Same reasoning as Apply(TaskCompleted): a marker set earlier in this task's life is a
        // dead end here — Abandoned never reopens — so it must not survive to be read back.
        QueuePriorityMarked = false;
        // Same case, and the same dead end: an abandoned task has no lap open on it.
        EndAnyOpenReviewLap();
        // And the same dead end for the follow-through: abandoning a waiting pr-review task is
        // exactly how a reviewer says they are done watching that pull request, so the watch
        // must stop rather than outlive the task that owned it.
        EndAnyPrReviewFollowThrough();

        // A publication nobody has started yet is one of those markers, for the reason
        // TaskDecider.RequestWorkItemPublication refuses to make one: filing a card for abandoned
        // work puts it on somebody's board when nobody here intends to do it. That rule only held
        // at the moment of asking — the daemon's sweep reads the marker and never the state, so
        // abandoning between the request and the sweep still produced a card, and one nothing
        // could then record either, because linking an abandoned task is refused too. Origin
        // incident (2026-08-22): the pre-PR review of this branch traced it from push-to-jira with
        // the daemon stopped, then abandon, then the daemon starting.
        //
        // A dispatched publication keeps its markers. A session is already out there writing a
        // card, and those markers are how adoption finds it, waits for it and ends it honestly;
        // clearing them here would leave it detached with nothing watching.
        if (!PublicationSessionDispatched)
        {
            PendingPublicationProvider = null;
            PendingPublicationProjectKey = JiraProjectKey.None;
        }

        // A queued merge notice is the same kind of marker: nothing here is still owed once a
        // human has walked away from the task, and leaving it set would have the retry sweep
        // deliver a "the pull request merged" comment for work nobody intends to do the moment
        // whatever was blocking it happens to clear (independent pre-PR review, cycle 5).
        HasQueuedJiraMergeNotice = false;

        // Deliberately left standing here, unlike every other marker above: PendingJiraWriteId is
        // the key JiraWriteCoordinator re-reads by writeId to record an already-in-flight write's
        // outcome (RecordJiraWriteSuccess/RecordJiraWriteFailure both throw when it does not
        // match), and a create or update dispatched moments before this abandon can still be
        // executing against Jira when this event lands — clearing it here would make that write's
        // own outcome unrecordable even though Jira genuinely carried it out, stranding a real card
        // with a JiraWriteRequested on the stream and no JiraWriteSucceeded to match it
        // (independent pre-PR review, adversarial lens, cycle 6). TaskDetails — not this aggregate
        // — is what TaskShowCommand and the retry sweep's stale-write query actually read, so
        // clearing the equivalent marker there (TaskDetails.Apply(TaskAbandoned)) is what stops
        // the dead "the registered Jira credential was rejected" row and keeps this write's own
        // outcome recordable
        // at the same time.
    }
}
