using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Feedback;
using Hall9k.Domain.Shared.ValueObjects;
using JasperFx.Events;
using Marten.Events.Aggregation;

namespace Hall9k.Domain.Features.Tasks.Projections;

/// <summary>
/// Lean row for h9k status and the daemon's queue query, which stays the cheap filter it
/// always was: State == Queued plus AssignedOwnerId == the node's owner (Decisions Log #34).
/// </summary>
public sealed class TaskListItem
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }
    /// <summary>The epic this task belongs to, or null when ungrouped (Decisions Log #100).</summary>
    public Guid? EpicId { get; set; }
    public string Objective { get; set; } = string.Empty;
    public TaskType Type { get; set; } = TaskType.Unknown;
    public TaskState State { get; set; } = TaskState.Unknown;
    public int LeaseGeneration { get; set; }
    public Guid? ClaimedByNodeId { get; set; }
    /// <summary>Mirrors <see cref="TaskDetails.ClaimedByOwnerRootFingerprint"/> — idea 202383dc, M2a.</summary>
    public string? ClaimedByOwnerRootFingerprint { get; set; }
    /// <summary>Mirrors <see cref="TaskDetails.ClaimedAt"/>.</summary>
    public DateTimeOffset? ClaimedAt { get; set; }
    /// <summary>
    /// Mirrors <see cref="TaskAggregate.HolderOwnerRootFingerprint"/>: the owner root of the node that
    /// holds this task now, which is what <see cref="Handlers.TaskOwnerRule"/> reads first. Not
    /// <see cref="ClaimedByOwnerRootFingerprint"/>, which an interactive claim sets too while the
    /// aggregate deliberately records no holder for it, and which a release never clears. Carried here
    /// so the board asks the receive gate's own question of a row without loading the stream.
    /// </summary>
    public string? HolderOwnerRootFingerprint { get; set; }
    /// <summary>The h9k task drive claim's own tell (<see cref="TaskAggregate.IsInteractiveClaim"/>'s mirror): the sentinel node id an operator's claim records rather than a real node's.</summary>
    public bool IsInteractiveClaim => ClaimedByNodeId == Guid.Empty;
    private ReplicationScope? _scope;
    private bool _legacyIsPrivate;

    /// <summary>
    /// Mirrors <see cref="TaskAggregate.Scope"/>. Falls back to <see cref="IsPrivate"/>'s own legacy
    /// value when no 'scope' key was ever recorded — see <see cref="TaskDetails.Scope"/>'s own doc
    /// for why the fallback lives on the getter rather than relying on the backfill alone.
    /// </summary>
    public ReplicationScope Scope
    {
        get => _scope ?? (_legacyIsPrivate ? ReplicationScope.Private : ReplicationScope.Team);
        set => _scope = value;
    }

    /// <summary>
    /// Raises <see cref="Scope"/> to <paramref name="proposed"/> unless it already sits at or
    /// above that rank — the one-way merge <see cref="ReplicationScope.IsAtLeast"/> encodes,
    /// used where a value already recorded on this document must never be narrowed back down by
    /// a later-processed event that happens to carry an older fact (independent pre-PR review,
    /// idea 19489eff, cycle 11, conformance, high).
    /// </summary>
    internal void RaiseScope(ReplicationScope proposed) =>
        _scope = _scope is null || proposed.IsAtLeast(_scope) ? proposed : _scope;

    /// <summary>Mirrors <see cref="TaskAggregate.IsPrivate"/>. See <see cref="TaskDetails.IsPrivate"/>'s own doc: no current write sets this, but the setter stays public for legacy deserialization.</summary>
    public bool IsPrivate
    {
        get => Scope == ReplicationScope.Private;
        set => _legacyIsPrivate = value;
    }
    public Guid? CurrentRunId { get; set; }
    public string? ExternalReference { get; set; }
    /// <summary>
    /// A second external item, shown and linked but never gating or written to (task: a task may
    /// link to both a GitHub issue and a Jira card). <see cref="ExternalReference"/> is the primary
    /// and does every job; this field is display-only.
    /// </summary>
    public string? SecondaryExternalReference { get; set; }
    /// <summary>
    /// This task's own override of whether true closeout closes its linked GitHub issue; null
    /// defers to the project's own close-linked-issue setting, live (task: a task's linked GitHub
    /// issue is closed at true closeout under a configurable rule). Kept on this lean row because
    /// CloseoutEngine's own cross-task decision — several tasks carrying the same
    /// <see cref="ExternalReference"/> — needs every linked task's own override, not only the one
    /// currently closing out.
    /// </summary>
    public CloseLinkedIssueRule? CloseLinkedIssue { get; set; }
    public string? PullRequestUrl { get; set; }
    /// <summary>
    /// What a pending Jira write's most recent failed attempt reported — set only while it is a
    /// rejected credential, since that is the one failure the attention pane surfaces (Brian's
    /// design, 2026-08-28): a terminal, non-auth failure clears the pending write rather than
    /// leaving it here for a row that has nothing left to retry.
    /// </summary>
    public string? PendingJiraWriteFailureReason { get; set; }
    /// <summary>True while the outstanding Jira write is stuck on a rejected credential.</summary>
    public bool PendingJiraWriteIsAuthFailure { get; set; }
    /// <summary>Whose work this is; null until an explicit assignment says (Decisions Log #34).</summary>
    public Guid? AssignedOwnerId { get; set; }
    /// <summary>
    /// Mirrors <see cref="TaskAggregate.AssignedOwnerFingerprint"/> — carried on this lean row too,
    /// and not merely on <see cref="TaskDetails"/>, because the daemon's own queue read (this
    /// class's own doc) is the one place this matters most: filtering on <see cref="AssignedOwnerId"/>
    /// alone would exclude a row from the queue of the node whose own fingerprint an ordinary
    /// cross-node assignment (idea f72138e1) or a cooperative grant (idea 20723ef8) actually named,
    /// whenever that id is a local Guid this node never registered.
    /// </summary>
    public string? AssignedOwnerFingerprint { get; set; }
    /// <summary>
    /// Mirrors <see cref="TaskAggregate.AssigneeOwnerId"/>: who holds the task at any stage, equal to
    /// <see cref="AssignedOwnerId"/> whenever that is set. Read by every surface that asks whose a
    /// task is; <see cref="AssignedOwnerId"/> stays "queued for" for dispatch.
    /// </summary>
    public Guid? AssigneeOwnerId { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.AssigneeOwnerFingerprint"/>; see its own doc.</summary>
    public string? AssigneeOwnerFingerprint { get; set; }
    /// <summary>
    /// Advisory dispatch placement mirroring <see cref="TaskAggregate.PlacedOnNodeId"/> (idea
    /// 202383dc: an owner can place a task on one of their own nodes). Carried on this lean row
    /// because the daemon's own queue read (this class's own doc) is where it actually gates: null
    /// admits every node of the granted owner, a value admits only the node it names.
    /// </summary>
    public Guid? PlacedOnNodeId { get; set; }
    /// <summary>
    /// Mirrors <see cref="TaskAggregate.LaunchNetworkRetryNotBefore"/>: carried on this lean row
    /// because the daemon's own queue read is where it gates, through the same predicate
    /// (<see cref="Handlers.TaskDecider.IsPastLaunchNetworkBackoff"/>) <see cref="Handlers.TaskDecider.Claim"/>
    /// applies. Null when the task is not waiting out a launch network backoff.
    /// </summary>
    public DateTimeOffset? LaunchNetworkRetryNotBefore { get; set; }
    /// <summary>
    /// When a human said "do this" — the moment that made the task claimable, and so the key
    /// the dispatcher queues on (Decisions Log #64). It is deliberately not <see cref="AddedAt"/>:
    /// a task drafted in January and assigned today is newer work than one drafted and assigned
    /// last week, and once the concurrency ceiling makes the queue's tail wait, that difference
    /// decides who goes first. Null only while nothing is assigned, which is a state the claim
    /// filter cannot see anyway; an unassign clears it, so a reassignment joins the back of the
    /// queue, which is what unassigning and assigning again means.
    /// </summary>
    public DateTimeOffset? AssignedAt { get; set; }
    /// <summary>
    /// Whether a human has marked this task to take the next free dispatch slot regardless of
    /// assignment age (task 45136b29, idea fcaded0b's R7 ruling) — what the daemon's claim
    /// query orders on ahead of <see cref="AssignedAt"/>. Cleared the moment a run actually
    /// dispatches for this task, mirroring <see cref="TaskAggregate.QueuePriorityMarked"/>.
    /// </summary>
    public bool QueuePriorityMarked { get; set; }

    /// <summary>Mirrors <see cref="TaskAggregate.FeedbackStepHeld"/>: Blocked at its release point until the feedback step ends.</summary>
    public bool FeedbackStepHeld { get; set; }

    /// <summary>Mirrors <see cref="TaskAggregate.FeedbackStepBegun"/>.</summary>
    public bool FeedbackStepBegun { get; set; }

    /// <summary>How the step ended, or <see cref="FeedbackStepOutcome.Unknown"/> while it has not (mirrors <see cref="TaskAggregate.FeedbackStepResult"/>).</summary>
    public FeedbackStepOutcome FeedbackStepOutcome { get; set; } = FeedbackStepOutcome.Unknown;

    /// <summary>The sentence the step recorded with its outcome, a parked step's reason among them.</summary>
    public string? FeedbackStepOutcomeReason { get; set; }
    /// <summary>
    /// The owner's standing pre-approval as a plain boolean — <see cref="PreApprovalMode.LegacyPreApproved"/>
    /// (<c>mode == On</c>), kept for the same reason the events keep it: it is the only record a
    /// document written before the mode existed carries, and <see cref="EffectivePreApproval"/>
    /// falls back to it. Read that property, not this one.
    /// </summary>
    public bool PreApproved { get; set; }
    /// <summary>
    /// The owner's standing pre-approval mode, mirrored from <see cref="TaskAggregate.PreApproval"/>
    /// (task: the people a pull request is waiting on are named, and pre-approval gains a mode that
    /// waits for human review). <see cref="PreApprovalMode.Unknown"/> on a document written before
    /// the mode existed, which is what <see cref="EffectivePreApproval"/> resolves.
    /// </summary>
    public PreApprovalMode PreApproval { get; set; } = PreApprovalMode.Unknown;
    /// <summary>
    /// The pre-approval this row actually means — what <see cref="PublishedFacts"/> and
    /// <see cref="AttentionComposer"/> read to render it on the board. Resolved rather than read
    /// straight off <see cref="PreApproval"/> so a document last written before the mode existed
    /// still renders the truth its stream recorded, without waiting on
    /// <c>TaskLifecycleProjectionBackfill</c> to come round to it.
    /// </summary>
    public PreApprovalMode EffectivePreApproval => PreApprovalMode.Resolve(PreApproval, PreApproved);
    /// <summary>
    /// Mirrors <see cref="TaskAggregate.AutoPrReviewAssigneeLogin"/>: the login this task's own
    /// auto-created reviewer assignment currently believes is requested, or null when none is on
    /// record. What the auto-pr-review poll's unassignment check reads to tell an auto-created
    /// task apart from one a human minted by hand with h9k task add --from-pr — only the former
    /// is this feature's to recall (idea e5e98a33). Transient by design: a recall nulls it even
    /// for a task whose run keeps going (<see cref="PullRequestReviewAssignmentRecalled.Concluded"/>
    /// false), because its only reader (<c>ConcludeWithdrawnAsync</c>'s watched-task query) asks
    /// "is this still worth polling for a recall", which a task already recalled once answers no
    /// to regardless of how it later finishes. <see cref="WasAutoPrReviewCreated"/> is the
    /// permanent sibling for "was this task ever genuinely auto-created" — do not repurpose this
    /// field for that question (independent pre-PR review, cycle 2, adversarial lens: reusing it
    /// for both lifetimes let a "work continues" recall permanently erase the re-review provenance
    /// <c>CreateOneAsync</c>'s own previousReview lookup depends on).
    /// </summary>
    public string? AutoPrReviewAssigneeLogin { get; set; }
    /// <summary>
    /// Whether this task was ever genuinely auto-created by the auto-pr-review poll — set once,
    /// permanently, the moment <see cref="PullRequestReviewAssignmentObserved"/> lands (the
    /// review-requested trigger) or <see cref="PullRequestReviewMentionObserved.MintedTask"/> reads
    /// true (the mention trigger), and never cleared by a later
    /// <see cref="PullRequestReviewAssignmentRecalled"/> the way <see cref="AutoPrReviewAssigneeLogin"/>
    /// is. What <c>CreateOneAsync</c>'s own previousReview lookup reads instead of that transient
    /// field, so a task recalled mid-run with "the work continues"
    /// (<see cref="PullRequestReviewAssignmentRecalled.Concluded"/> false) still answers a later
    /// genuine re-request with its own re-review note once it reaches Done or Abandoned, rather
    /// than reading as if auto-pr-review never touched it at all. A mention that only attaches to
    /// an already-live task — including one a human adopted by hand with <c>h9k task add --from-pr</c>
    /// — never sets this, because <c>PullRequestReviewMentionObserved</c> is appended on every
    /// attach and only <c>MintedTask</c> tells the two apart.
    /// </summary>
    public bool WasAutoPrReviewCreated { get; set; }
    /// <summary>
    /// Mirrors <see cref="TaskAggregate.PrReviewGateParked"/> and its sibling deterministic-fact
    /// fields (security review idea 6be68ee2, finding 1): whether this pr-review task's own mint
    /// was parked by the membership gate rather than assigned, and the pull request facts the
    /// park card names. <c>AttentionComposer</c> reads these to render the needs-you row; never
    /// cleared once set, since <c>h9k task queue</c> is the human go that ends the park.
    /// </summary>
    public bool PrReviewGateParked { get; set; }
    public string? PrReviewGateParkedAuthorLogin { get; set; }
    public long? PrReviewGateParkedAuthorAccountId { get; set; }
    public string? PrReviewGateParkedAuthorAssociation { get; set; }
    public string? PrReviewGateParkedHeadOwner { get; set; }
    public bool PrReviewGateParkedIsCrossRepository { get; set; }
    public bool? PrReviewGateParkedIsPrivate { get; set; }
    public int? PrReviewGateParkedChangedFileCount { get; set; }
    public IReadOnlyList<long> PrReviewGateParkedMemberAccountIds { get; set; } = [];
    public IReadOnlyList<string> PrReviewGateParkedMembersWithoutDeclaredAccount { get; set; } = [];
    /// <summary>The pull request's own title at park time — see <see cref="TaskAggregate.PrReviewGateParkedTitle"/>.</summary>
    public string? PrReviewGateParkedTitle { get; set; }

    /// <summary>
    /// Mirrors <see cref="TaskAggregate.PrReviewPreflightUnsafe"/> and its sibling fields (idea
    /// 6be68ee2, finding 1, phase one): whether this pr-review task's own pre-flight came back
    /// unsafe for its current head, and the facts the park card names. <c>AttentionComposer</c>
    /// reads these to render the needs-you row.
    /// </summary>
    public bool PrReviewPreflightUnsafe { get; set; }
    public IReadOnlyList<string> PrReviewPreflightParkedSurfaces { get; set; } = [];
    public string PrReviewPreflightParkedHeadRefOid { get; set; } = string.Empty;
    public string PrReviewPreflightParkedVerdict { get; set; } = string.Empty;
    public string PrReviewPreflightParkedReason { get; set; } = string.Empty;

    /// <summary>
    /// Mirrors <see cref="TaskAggregate.PrReviewFollowThroughOpen"/>: whether this pr-review
    /// task's posted review is still being followed through (task: a pr-review task stays open
    /// while the pull request's review threads are unresolved). The closeout watcher's own
    /// follow-through sweep selects on this field and the state, so a NeedsHuman pr-review task
    /// that is merely parked on an unwalked findings report is never polled.
    /// </summary>
    public bool PrReviewFollowThroughOpen { get; set; }
    /// <summary>The pull request the follow-through watches, kept off <see cref="PullRequestUrl"/> for the reason <see cref="TaskAggregate.PrReviewFollowThroughPullRequestUrl"/> gives.</summary>
    public string? PrReviewFollowThroughPullRequestUrl { get; set; }
    /// <summary>How many of the reviewer's own threads the last poll found unresolved — the count <c>h9k status</c> shows beside a waiting row.</summary>
    public int PrReviewOpenThreadCount { get; set; }
    /// <summary>Whether the last poll found a re-review requested of the reviewer — the second reason a follow-through stays open.</summary>
    public bool PrReviewReReviewRequested { get; set; }
    /// <summary>Whether any poll has looked at the watched pull request yet: what tells "no threads outstanding" from "not looked at".</summary>
    public bool PrReviewFollowThroughObserved { get; set; }
    /// <summary>
    /// True when the latest observation recorded that the reviewer has no submitted review on the
    /// watched pull request (<see cref="TaskAggregate.PrReviewReviewBaselined"/> with no
    /// <see cref="TaskAggregate.PrReviewReviewerReviewId"/>). False before any baselining, which is
    /// "not known yet" and never "no review".
    /// </summary>
    public bool PrReviewRecordsNoSubmittedReview { get; set; }
    /// <summary>What the author did, as the last <see cref="PullRequestReviewAuthorResponded"/> put it, or null while they have said nothing.</summary>
    public string? PrReviewAuthorActivitySummary { get; set; }
    /// <summary>The registered interactive session the most recent author-response line was addressed to, or null when none was registered.</summary>
    public string? PrReviewAuthorActivitySessionAddress { get; set; }
    /// <summary>
    /// Mirrors <see cref="TaskAggregate.LatestMentionCommentId"/> — provenance only, exactly like
    /// the aggregate's own copy. The needs-you line a mention earns is composed by
    /// <c>PrReviewEngine</c> off the run's own <c>ParkedReason</c>, from <c>TaskDetails</c> and the
    /// <c>ObservedReviewMention</c> row a task was minted from, never from this field — nothing in
    /// this build reads it back (independent pre-PR review, cycle 1, conformance lens).
    /// </summary>
    public string? LatestMentionCommentId { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.LatestMentionAuthorLogin"/> — provenance only; see <see cref="LatestMentionCommentId"/>.</summary>
    public string? LatestMentionAuthorLogin { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.LatestMentionBody"/> — provenance only; see <see cref="LatestMentionCommentId"/>.</summary>
    public string? LatestMentionBody { get; set; }
    /// <summary>
    /// The <c>owner/repo#42</c> this task adopted, or null when its reference names something else
    /// (an issue, a card) or nothing at all. Derived here rather than in each surface that needs
    /// it, the same way <see cref="EffectivePreApproval"/> is: every lever naming
    /// <c>h9k pr review</c> has to spell the pull request rather than a task id — that command's
    /// argument is the pull request, and a numeric task-id fragment there would be silently read
    /// as a pull-request number — so the board's attention line and its phase line both need this
    /// and must not word it two ways.
    /// </summary>
    public string? AdoptedPullRequestReference =>
        ExternalReference is { } reference
        && Tasks.ExternalReference.Parse(reference) is
            { Provider: var provider, Reference: { Length: > 0 } canonical }
        && provider == WorkItemProvider.GitHubPullRequest
            ? canonical
            : null;
    /// <summary>Declared dependency edges — the cheap re-evaluation query filters on this.</summary>
    public List<Guid> BlockedBy { get; set; } = [];
    /// <summary>Blockers not yet at true closeout; empty on anything but a Blocked task.</summary>
    public List<Guid> UnmetDependencies { get; set; } = [];
    /// <summary>
    /// The one blocker this task is stacked on, or null when it is stacked on nothing — mirrors
    /// <see cref="TaskAggregate.StackedOnTaskId"/> (task: a stacked pull-request edge exists as an
    /// explicit opt-in dependency). Kept here as well as on <see cref="TaskDetails"/> because this
    /// row is what a reader holding only a task id can load: <c>StackedBaseResolver</c> reads a
    /// PARENT's row through it when resolving a child's base, and the CLI's board composers
    /// (<c>PublishedFacts</c>, <c>TaskPhaseComposer</c>) read a child's own to say it is stacked.
    /// <para>
    /// Nothing queries BY this key, and the retarget does not need one to (both lenses, cycle 6 —
    /// this comment used to claim closeout finds children by it): closeout reaches a stacked child
    /// from the child's own closeout sweep, which recognises it from its run's recorded base
    /// (<c>StackedParentWatch.IsStackedChild</c> over <c>RunDetails.BaseBranch</c>) and only then
    /// reads the parent it declares. A parent-driven children-by-parent query is not how any of it
    /// works, so do not go looking for one.
    /// </para>
    /// </summary>
    public Guid? StackedOnTaskId { get; set; }
    /// <summary>
    /// The pull request on GitHub this task is stacked on, or null — mirrors
    /// <see cref="TaskAggregate.StackedOnPullRequestNumber"/> (task: a stacked child can stand on a
    /// pull request another install owns). This IS a key something queries by: the closeout
    /// watcher's own remote-parent sweep finds the children to look at by it, because an
    /// undispatched child has no run whose recorded base could give it away the way
    /// <c>StackedParentWatch.IsStackedChild</c> recognises a delivered one.
    /// </summary>
    public int? StackedOnPullRequestNumber { get; set; }
    /// <summary>The last state that pull request was observed in; Unknown when it never has been.</summary>
    public RemoteParentState RemoteStackedParentState { get; set; } = RemoteParentState.Unknown;
    /// <summary>The branch that pull request opens FROM, as last observed — what a fresh cut starts from.</summary>
    public string RemoteStackedParentHeadBranch { get; set; } = string.Empty;
    /// <summary>Why the remote parent needs a human rather than more patience, or null.</summary>
    public string? RemoteStackedParentHoldReason { get; set; }
    /// <summary>
    /// Blockers observed dead: they will never close out on their own. Oldest first, so the
    /// last entry is the newest observation — the one <see cref="DependencyFailureReason"/> carries.
    /// </summary>
    public List<Guid> DeadDependencies { get; set; } = [];
    /// <summary>Why the newest dead blocker died: what makes h9k status read this task as NeedsHuman.</summary>
    public string? DependencyFailureReason { get; set; }
    /// <summary>See <see cref="TaskAggregate.TakenOverFromNodeId"/>'s own doc — mirrored here so h9k status can name a forced takeover (idea 202383dc, item 4).</summary>
    public Guid? TakenOverFromNodeId { get; set; }
    /// <summary>See <see cref="TaskAggregate.TakenOverReason"/>'s own doc.</summary>
    public string? TakenOverReason { get; set; }
    /// <summary>See <see cref="TaskAggregate.TakenOverAt"/>'s own doc.</summary>
    public DateTimeOffset? TakenOverAt { get; set; }
    /// <summary>See <see cref="TaskAggregate.PendingTakeRequestedByNodeId"/>'s own doc — mirrored so h9k status can surface a parked ask (idea 202383dc, item 5).</summary>
    public Guid? PendingTakeRequestedByNodeId { get; set; }
    /// <summary>See <see cref="TaskAggregate.PendingTakeRequestedByOwnerId"/>'s own doc.</summary>
    public Guid? PendingTakeRequestedByOwnerId { get; set; }
    /// <summary>See <see cref="TaskAggregate.PendingTakeRequestedByOwnerFingerprint"/>'s own doc: the one fact about who asked that a peer verified, which the board compares with its own owner root.</summary>
    public string? PendingTakeRequestedByOwnerRootFingerprint { get; set; }
    /// <summary>See <see cref="TaskAggregate.PendingTakeReason"/>'s own doc.</summary>
    public string? PendingTakeReason { get; set; }
    /// <summary>See <see cref="TaskAggregate.PendingTakeRequestedAt"/>'s own doc — h9k status measures the take-timeout from this.</summary>
    public DateTimeOffset? PendingTakeRequestedAt { get; set; }
    /// <summary>
    /// Mirrors <see cref="TaskAggregate.HolderNodeId"/>: the node whose claim holds this task now,
    /// null when none does. Not <see cref="ClaimedByNodeId"/>, which only a grant clears and which an
    /// interactive claim sets to the sentinel. Read where a teammate's review names the node that holds it.
    /// </summary>
    public Guid? HolderNodeId { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.OfferedToOwnerFingerprint"/>: the teammate this review is offered to.</summary>
    public string? OfferedToOwnerFingerprint { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.OfferedByOwnerFingerprint"/>.</summary>
    public string? OfferedByOwnerFingerprint { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.OfferReason"/>.</summary>
    public string? OfferReason { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.OfferedAt"/>.</summary>
    public DateTimeOffset? OfferedAt { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.HasOpenOffer"/>.</summary>
    public bool HasOpenOffer => OfferedToOwnerFingerprint is not null && !State.IsTerminal;
    /// <summary>
    /// Every member a grant moved this task away from, by owner root fingerprint, oldest first. Auto
    /// pr-review reads it so a review minted for one member's request and handed to a teammate still
    /// covers that member's standing request.
    /// </summary>
    public List<string> HandedFromOwnerFingerprints { get; set; } = [];
    /// <summary>
    /// Why this Blocked task needs a human, whichever of the two holds produced it — the twin of
    /// <see cref="TaskDetails.BlockingHoldReason"/>, so the board and the task surface read the
    /// same one.
    /// </summary>
    public string? BlockingHoldReason => DependencyFailureReason ?? RemoteStackedParentHoldReason;
    /// <summary>
    /// What was recorded about the failure, so a Failed row on the board can say why rather
    /// than showing a bare word (Decisions Log #66). It rides here beside
    /// <see cref="DependencyFailureReason"/> for the same reason that one does: the attention
    /// surface composes from this row, and the launch-failure path can fail a task before the
    /// run stream exists at all, so the run's own records are not always there to read.
    /// Null until something fails, and null again once a retry sends the task back to work.
    /// A document written before this field existed has no key for it and is rebuilt by
    /// <see cref="Hall9k.Domain.Infrastructure.Persistence.TaskLifecycleProjectionBackfill"/>,
    /// which is what keeps an already-Failed task from reading as a failure nobody explained.
    /// </summary>
    public string? FailureReason { get; set; }
    /// <summary>
    /// What was recorded about each dead blocker, kept per dependency the way the aggregate
    /// keeps it, so this read model answers "which reason survives" from the same records and
    /// replays to the same state. A document written before Decisions Log #61 has no such map
    /// while still listing dead blockers, and would answer that question with silence about a
    /// blocker the stream does record as dead — which is why the field is a staleness marker in
    /// <see cref="Hall9k.Domain.Infrastructure.Persistence.TaskLifecycleProjectionBackfill"/>
    /// and every such document is rebuilt from its events before anything reads it.
    /// </summary>
    public Dictionary<Guid, string> DeadDependencyReasons { get; set; } = [];
    public DateTimeOffset AddedAt { get; set; }
    /// <summary>
    /// Why the pending follow-up exists, mirrored from <see cref="TaskAggregate.FollowUpKind"/>
    /// (Decisions Log #81): the attention line reads it to tell a rebase-dispute park, which
    /// refuses --merge-ready, apart from an ordinary review park, which takes it.
    /// </summary>
    public FollowUpKind FollowUpKind { get; set; } = FollowUpKind.Unknown;
    /// <summary>
    /// When the pull request's CI picture was first observed still incomplete, as of the sweep that
    /// dispatched the pending follow-up (<see cref="Events.TaskReopened.ChecksPendingSince"/>) —
    /// how long a check had been pending when this lap was dispatched. Null when the checks were
    /// complete then, when no follow-up is pending, and on a reopen recorded before the field
    /// existed: unknown, never a claimed "the checks were done". The Delivered phase line reads it
    /// so a queued or claimed follow-up on a pull request whose check is still pending names the
    /// wait's age rather than leaving the pendingness to read as the reason nothing is happening
    /// (Decisions Log #164).
    /// </summary>
    public DateTimeOffset? FollowUpChecksPendingSince { get; set; }
    /// <summary>
    /// The branch a pending follow-up lap resumes, mirrored from <see cref="TaskAggregate.FollowUpBranch"/>
    /// (task: the dispatcher ranks the ready queue by lifecycle position before age) — set by
    /// <see cref="TaskReopened"/>, cleared by <see cref="TaskCompleted"/> and
    /// <see cref="TaskResolved"/> so it never survives past the lap it belongs to. This and
    /// <see cref="RetryPending"/>, alongside <see cref="PullRequestUrl"/>, are what <see cref="Rank"/>
    /// resolves the dispatch order from; the daemon's queue read widens for exactly this trio, not
    /// to grow this row's own display duties.
    /// </summary>
    public string? FollowUpBranch { get; set; }
    /// <summary>
    /// The branch a pending retry or hand-back resumes, mirrored from <see cref="TaskAggregate.RetryBranch"/>
    /// — set by <see cref="TaskRetried"/> and <see cref="TaskHandedBack"/>, cleared by
    /// <see cref="TaskCompleted"/> and <see cref="TaskResolved"/>. Carried for parity with
    /// <see cref="TaskAggregate.RetryBranch"/> alone; unlike <see cref="FollowUpBranch"/>, nothing
    /// reads this back off <see cref="TaskListItem"/> — <see cref="Rank"/> resolves a pending retry
    /// or hand-back from <see cref="RetryPending"/> instead, since this field alone cannot tell a
    /// clean-start retry (no run to resume, so the branch is null) from no retry pending at all.
    /// </summary>
    public string? RetryBranch { get; set; }
    /// <summary>
    /// Whether a retry or hand-back is pending, mirrored from <see cref="TaskDetails.RetryPending"/>
    /// for the identical reason that projection carries it: <see cref="RetryBranch"/> is null both
    /// when nothing is pending and when a retry was recorded with no run to resume (the failure
    /// predated any run record — <see cref="Events.TaskRetried.Branch"/> is nullable for exactly
    /// this), so <see cref="Rank"/> cannot tell a clean-start retry from a first claim off the
    /// branch alone. Set alongside <see cref="RetryBranch"/> by <see cref="TaskRetried"/> and
    /// <see cref="TaskHandedBack"/>; cleared alongside it by <see cref="TaskCompleted"/>,
    /// <see cref="TaskResolved"/> and <see cref="TaskAbandoned"/> (Copilot review, PR #346).
    /// </summary>
    public bool RetryPending { get; set; }
    /// <summary>
    /// How far along this queued task is toward merging (Decisions Log #188),
    /// resolved the same way on every reader: a follow-up lap on a task already past its first
    /// pull request (<see cref="FollowUpBranch"/> set, and <see cref="PullRequestUrl"/> non-blank)
    /// outranks a retry or hand-back before any pull request (<see cref="RetryPending"/> set), which
    /// outranks a plain first claim. Computed rather than stored, so the two documents this reads
    /// from can never drift out of step with it the way a third, persisted copy could.
    /// </summary>
    public TaskRank Rank => TaskRankResolution.Resolve(FollowUpBranch, PullRequestUrl, RetryPending);
}

public sealed partial class TaskListItemProjection : SingleStreamProjection<TaskListItem, Guid>
{
    public TaskListItem Create(IEvent<TaskAdded> @event) => new()
    {
        Id = @event.Data.Id,
        ProjectId = @event.Data.ProjectId,
        EpicId = @event.Data.EpicId,
        Objective = @event.Data.Objective,
        Type = @event.Data.Type,
        // Pre-lifecycle streams replay as they behaved: queued and assigned to the owner who
        // added them, which is the sole owner of a v0 install (Decisions Log #34).
        State = @event.Data.StartsAsDraft ? TaskState.Draft : TaskState.Queued,
        AssignedOwnerId = @event.Data.StartsAsDraft ? null : @event.Data.AddedByOwnerId,
        AssigneeOwnerId = @event.Data.StartsAsDraft ? null : @event.Data.AddedByOwnerId,
        // A pre-lifecycle stream was assigned by the act of being added, so that is the moment
        // it queued on — the same reading the line above already makes of its owner.
        AssignedAt = @event.Data.StartsAsDraft ? null : @event.Data.AddedAt,
        BlockedBy = [.. @event.Data.BlockedBy ?? []],
        StackedOnTaskId = @event.Data.StackedOnTaskId,
        StackedOnPullRequestNumber = @event.Data.StackedOnPullRequestNumber,
        ExternalReference = @event.Data.ExternalReference?.ToString(),
        SecondaryExternalReference = @event.Data.SecondaryExternalReference?.ToString(),
        AddedAt = @event.Data.AddedAt,
        PreApproval = @event.Data.EffectivePreApproval,
        PreApproved = @event.Data.EffectivePreApproval.LegacyPreApproved,
        Scope = @event.Data.InitialScope ?? ReplicationScope.Team,
    };

    /// <summary>
    /// Only reached when a document for this stream already exists by the time the add event is
    /// processed — never true in normal causal order, since <see cref="Create"/> above always
    /// claims this event first. It happens when a scope-widening event for this same task is
    /// received and applied before the true origin's own history catches up (idea 8c5993c5,
    /// independent pre-PR review, cycle 11, conformance, high): the out-of-order event still
    /// materializes a document (Marten always starts one, even with no matching Create), and this
    /// event then finds it already there. Repopulates every field the add is authoritative for
    /// exactly as <see cref="Create"/> would, and raises rather than sets <see cref="TaskListItem.Scope"/>
    /// so the earlier-processed widen is never narrowed back down.
    /// </summary>
    public void Apply(IEvent<TaskAdded> @event, TaskListItem view)
    {
        view.Id = @event.Data.Id;
        view.ProjectId = @event.Data.ProjectId;
        view.EpicId = @event.Data.EpicId;
        view.Objective = @event.Data.Objective;
        view.Type = @event.Data.Type;
        view.State = @event.Data.StartsAsDraft ? TaskState.Draft : TaskState.Queued;
        view.AssignedOwnerId = @event.Data.StartsAsDraft ? null : @event.Data.AddedByOwnerId;
        view.AssigneeOwnerId = @event.Data.StartsAsDraft ? null : @event.Data.AddedByOwnerId;
        view.AssignedAt = @event.Data.StartsAsDraft ? null : @event.Data.AddedAt;
        view.BlockedBy = [.. @event.Data.BlockedBy ?? []];
        view.StackedOnTaskId = @event.Data.StackedOnTaskId;
        view.StackedOnPullRequestNumber = @event.Data.StackedOnPullRequestNumber;
        view.ExternalReference = @event.Data.ExternalReference?.ToString();
        view.SecondaryExternalReference = @event.Data.SecondaryExternalReference?.ToString();
        view.AddedAt = @event.Data.AddedAt;
        view.PreApproval = @event.Data.EffectivePreApproval;
        view.PreApproved = @event.Data.EffectivePreApproval.LegacyPreApproved;
        view.RaiseScope(@event.Data.InitialScope ?? ReplicationScope.Team);
    }

    public void Apply(IEvent<TaskPublished> @event, TaskListItem view)
    {
        view.State = TaskState.Published;
        view.PreApproval = @event.Data.EffectivePreApproval;
        view.PreApproved = @event.Data.EffectivePreApproval.LegacyPreApproved;
        if (@event.Data.CloseLinkedIssue.HasValue)
        {
            view.CloseLinkedIssue = @event.Data.CloseLinkedIssue.Value;
        }

        // idea 8c5993c5: publishing always sets team, unconditionally — see TaskAggregate.Apply(TaskPublished)'s own doc.
        view.Scope = ReplicationScope.Team;
    }

    public void Apply(IEvent<TaskPreApprovedSet> @event, TaskListItem view)
    {
        view.PreApproval = @event.Data.EffectivePreApproval;
        view.PreApproved = @event.Data.EffectivePreApproval.LegacyPreApproved;
    }

    /// <summary>Historical replay only — see <see cref="TaskAggregate.Apply(TaskPrivacySet)"/>'s own doc.</summary>
    public void Apply(IEvent<TaskPrivacySet> @event, TaskListItem view) =>
        view.Scope = @event.Data.IsPrivate ? ReplicationScope.Private : ReplicationScope.Team;

    public void Apply(IEvent<TaskScopeSet> @event, TaskListItem view) => view.Scope = @event.Data.Scope;

    public void Apply(IEvent<TaskRevised> @event, TaskListItem view)
    {
        if (@event.Data.Objective.HasValue)
        {
            view.Objective = @event.Data.Objective.Value ?? string.Empty;
        }

        if (@event.Data.BlockedBy.HasValue)
        {
            view.BlockedBy = [.. @event.Data.BlockedBy.Value ?? []];
        }

        if (@event.Data.StackedOnTaskId.HasValue)
        {
            view.StackedOnTaskId = @event.Data.StackedOnTaskId.Value;
        }

        // Repointing the remote edge discards what was observed about the parent it no longer
        // names, for the reason TaskAggregate.Apply(TaskRevised) gives.
        if (@event.Data.StackedOnPullRequestNumber.HasValue)
        {
            view.StackedOnPullRequestNumber = @event.Data.StackedOnPullRequestNumber.Value;
            view.RemoteStackedParentState = RemoteParentState.Unknown;
            view.RemoteStackedParentHeadBranch = string.Empty;
            view.RemoteStackedParentHoldReason = null;
        }

        if (@event.Data.Type.HasValue)
        {
            view.Type = @event.Data.Type.Value ?? TaskType.Unknown;
        }

        if (@event.Data.EpicId.HasValue)
        {
            view.EpicId = @event.Data.EpicId.Value;
        }

        if (@event.Data.QueuePriority.HasValue)
        {
            view.QueuePriorityMarked = @event.Data.QueuePriority.Value;
        }

        if (@event.Data.CloseLinkedIssue.HasValue)
        {
            view.CloseLinkedIssue = @event.Data.CloseLinkedIssue.Value;
        }
    }

    public void Apply(IEvent<TaskReturnedToDraft> @event, TaskListItem view) => view.State = TaskState.Draft;

    public void Apply(IEvent<TaskAssigned> @event, TaskListItem view)
    {
        view.AssignedOwnerId = @event.Data.AssignedOwnerId;
        view.AssignedOwnerFingerprint = @event.Data.AssignedOwnerRootFingerprint;
        view.AssigneeOwnerId = @event.Data.AssignedOwnerId;
        view.AssigneeOwnerFingerprint = @event.Data.AssignedOwnerRootFingerprint;
        ClearOfferUnlessStillTheOfferers(view);
        if (@event.Data.PlacedOnNodeId.HasValue)
        {
            view.PlacedOnNodeId = @event.Data.PlacedOnNodeId.Value;
        }

        view.AssignedAt = @event.Data.AssignedAt;
        view.UnmetDependencies = [.. @event.Data.UnmetDependencies];
        view.DeadDependencies = [];
        view.DeadDependencyReasons = [];
        view.DependencyFailureReason = null;
        // Both halves of the hold, exactly as TaskAggregate.Apply(TaskAssigned) asks them.
        view.FeedbackStepHeld = false;
        if (view.UnmetDependencies.Count == 0 && !AwaitsRemoteStackedParent(view))
        {
            ReleaseOrHold(view, @event.Data.HoldForFeedbackStep);
        }
        else
        {
            view.State = TaskState.Blocked;
        }

        // Mirrors TaskAggregate.Apply(TaskAssigned) — see PrReviewPreflightUnsafe's own doc.
        view.PrReviewPreflightUnsafe = false;
    }

    /// <summary>The twin of <see cref="TaskAggregate"/>'s own release-or-hold, asked at the same three doors.</summary>
    private static void ReleaseOrHold(TaskListItem view, bool holdForFeedbackStep)
    {
        if (view.FeedbackStepHeld || (holdForFeedbackStep && !view.FeedbackStepBegun))
        {
            view.FeedbackStepHeld = true;
            view.State = TaskState.Blocked;
            return;
        }

        view.State = TaskState.Queued;
    }

    /// <summary>
    /// Mirrors <see cref="TaskAggregate.Apply(Events.TaskAssigneeSet)"/>, including its guard: a task
    /// queued for someone keeps its assignee equal to that owner.
    /// </summary>
    public void Apply(IEvent<TaskAssigneeSet> @event, TaskListItem view)
    {
        if (view.AssignedOwnerId is not null)
        {
            return;
        }

        view.AssigneeOwnerId = @event.Data.AssigneeOwnerId;
        view.AssigneeOwnerFingerprint = @event.Data.AssigneeOwnerRootFingerprint;
        ClearOfferUnlessStillTheOfferers(view);
    }

    /// <summary>Mirrors <see cref="TaskAggregate.Apply(Events.TaskAssigneeCleared)"/>, including its guard.</summary>
    public void Apply(IEvent<TaskAssigneeCleared> @event, TaskListItem view)
    {
        if (view.AssignedOwnerId is not null)
        {
            return;
        }

        view.AssigneeOwnerId = null;
        view.AssigneeOwnerFingerprint = null;
        ClearOffer(view);
    }

    /// <summary>Mirrors <see cref="TaskAggregate.Apply(Events.TaskPlacementChanged)"/> — see its own doc.</summary>
    public void Apply(IEvent<TaskPlacementChanged> @event, TaskListItem view) =>
        view.PlacedOnNodeId = @event.Data.PlacedOnNodeId;

    public void Apply(IEvent<TaskUnassigned> @event, TaskListItem view)
    {
        view.AssignedOwnerId = null;
        view.AssignedOwnerFingerprint = null;
        // A dequeue, a release and a park stop the go but keep the hold; an event with no marker clears it.
        if (!@event.Data.KeepsAssignee)
        {
            view.AssigneeOwnerId = null;
            view.AssigneeOwnerFingerprint = null;
            ClearOffer(view);
        }
        view.PlacedOnNodeId = null;
        view.AssignedAt = null;
        view.UnmetDependencies = [];
        view.DeadDependencies = [];
        view.DeadDependencyReasons = [];
        view.DependencyFailureReason = null;
        view.FeedbackStepHeld = false;
        view.State = TaskState.Published;
    }

    // The union of Apply(IEvent<TaskRequeued>) and Apply(IEvent<TaskUnassigned>) above, landing
    // unconditionally on Published — mirrors TaskAggregate.Apply(TaskInteractiveClaimUnassigned).
    public void Apply(IEvent<TaskInteractiveClaimUnassigned> @event, TaskListItem view)
    {
        view.ClaimedByNodeId = null;
        view.CurrentRunId = null;

        view.AssignedOwnerId = null;
        view.AssignedOwnerFingerprint = null;
        // A dequeue, a release and a park stop the go but keep the hold; an event with no marker clears it.
        if (!@event.Data.KeepsAssignee)
        {
            view.AssigneeOwnerId = null;
            view.AssigneeOwnerFingerprint = null;
            ClearOffer(view);
        }
        view.PlacedOnNodeId = null;
        view.AssignedAt = null;
        view.UnmetDependencies = [];
        view.DeadDependencies = [];
        view.DeadDependencyReasons = [];
        view.DependencyFailureReason = null;
        view.State = TaskState.Published;
    }

    // Dependency bookkeeping only means anything while the task is Blocked, and the decider
    // only ever emits these three events from that state. Anything else on the stream is a lost
    // race — a human unassigned or abandoned the task between a resolver's read and its append
    // — and a lost race replays as a no-op rather than smearing dependency state across a
    // lifecycle that has already moved on.
    public void Apply(IEvent<TaskDependencyCompleted> @event, TaskListItem view)
    {
        if (view.State != TaskState.Blocked)
        {
            return;
        }

        // Only the blocker that closed out is removed, the way the aggregate removes it, rather than the set replaced with the
        // snapshot the event carries: a task held for its feedback step stays Blocked with nothing left to wait for, so a late
        // completion that was decided before a sibling finished would otherwise put that sibling back.
        view.UnmetDependencies.Remove(@event.Data.DependencyId);

        // A blocker recorded as dead that finished anyway (someone retried it) stops being a
        // reason to hold the task for a human. What is left showing is the newest death this
        // row still records — the same fallback the aggregate makes, from the same records.
        if (view.DeadDependencies.Remove(@event.Data.DependencyId))
        {
            view.DeadDependencyReasons.Remove(@event.Data.DependencyId);
            view.DependencyFailureReason = SurvivingReason(view);
        }

        if (view.UnmetDependencies.Count == 0 && !AwaitsRemoteStackedParent(view))
        {
            ReleaseOrHold(view, @event.Data.HoldForFeedbackStep);
        }
    }

    /// <summary>The twin of <see cref="TaskAggregate.Apply(FeedbackStepStarted)"/>, carrying what a board row needs.</summary>
    public void Apply(IEvent<FeedbackStepStarted> @event, TaskListItem view)
    {
        view.FeedbackStepBegun = true;
        view.FeedbackStepOutcome = FeedbackStepOutcome.Unknown;
        view.FeedbackStepOutcomeReason = null;
    }

    public void Apply(IEvent<FeedbackStepOutcomeRecorded> @event, TaskListItem view)
    {
        view.FeedbackStepBegun = true;
        view.FeedbackStepOutcome = @event.Data.Outcome;
        view.FeedbackStepOutcomeReason = @event.Data.Reason;
        bool wasHeld = view.FeedbackStepHeld;
        view.FeedbackStepHeld = false;
        if (wasHeld && view.State == TaskState.Blocked
            && view.UnmetDependencies.Count == 0 && !AwaitsRemoteStackedParent(view))
        {
            view.State = TaskState.Queued;
        }
    }

    /// <summary>
    /// The mirror of <see cref="TaskAggregate.AwaitsRemoteStackedParent"/>, asked at every one of
    /// this row's Blocked -> Queued doors — and, at the observation door, in the Queued -> Blocked
    /// direction too — so the board and the aggregate can never disagree about whether a stacked
    /// child is free to dispatch.
    /// </summary>
    private static bool AwaitsRemoteStackedParent(TaskListItem view) =>
        view.StackedOnPullRequestNumber is > 0 && !view.RemoteStackedParentState.ReleasesChild;

    /// <summary>
    /// One look at the pull request this task is stacked on (task: a stacked child can stand on a
    /// pull request another install owns) — the row twin of
    /// <see cref="TaskAggregate.Apply(Events.RemoteStackedParentObserved)"/>, carrying only what a
    /// board row needs: the state, the head branch a fresh cut starts from, and the hold.
    /// </summary>
    public void Apply(IEvent<RemoteStackedParentObserved> @event, TaskListItem view)
    {
        if (view.StackedOnPullRequestNumber != @event.Data.PullRequestNumber)
        {
            return;
        }

        view.RemoteStackedParentState = @event.Data.State;
        view.RemoteStackedParentHeadBranch = @event.Data.HeadBranch;
        view.RemoteStackedParentHoldReason = RemoteStackedParentHold.ReasonFor(
            @event.Data.State, @event.Data.PullRequestNumber);

        // Both halves of the one door that swings both ways, exactly as the aggregate's own
        // Apply(RemoteStackedParentObserved) swings it and for the reason spelled out there — and
        // this row is the one the dispatcher's Queued query reads, so the half that takes a release
        // back is what actually keeps an undispatched child off a dead parent.
        if (view.State == TaskState.Blocked && view.UnmetDependencies.Count == 0
            && !AwaitsRemoteStackedParent(view))
        {
            ReleaseOrHold(view, @event.Data.HoldForFeedbackStep);
        }
        else if (view.State == TaskState.Queued && AwaitsRemoteStackedParent(view))
        {
            view.State = TaskState.Blocked;
        }
    }

    // The task stays Blocked; the reason is what makes h9k status read it as NeedsHuman —
    // the same shape the closeout park uses (log #22), for the same reason.
    public void Apply(IEvent<TaskDependencyFailed> @event, TaskListItem view)
    {
        if (view.State != TaskState.Blocked)
        {
            return;
        }

        // Oldest first, newest observation last, re-observations included: a blocker whose
        // death changed shape was seen just now, so it takes the newest slot rather than
        // keeping the one it held when it first died.
        view.DeadDependencies.Remove(@event.Data.DependencyId);
        view.DeadDependencies.Add(@event.Data.DependencyId);
        view.DeadDependencyReasons[@event.Data.DependencyId] = @event.Data.Reason;
        view.DependencyFailureReason = @event.Data.Reason;
    }

    // The mirror of the hold (Decisions Log #61): the blocker is back in the pipeline, so the
    // record that made h9k status read this row as NeedsHuman stops counting and the row goes
    // back to the ordinary waiting-on display. Removing nothing means a Completed or an
    // Unassign already cleared it, and that lost race is a no-op rather than a reason wiped
    // off a task that still has a dead blocker.
    public void Apply(IEvent<TaskDependencyRecovered> @event, TaskListItem view)
    {
        if (view.State != TaskState.Blocked || !view.DeadDependencies.Remove(@event.Data.DependencyId))
        {
            return;
        }

        view.DeadDependencyReasons.Remove(@event.Data.DependencyId);
        view.DependencyFailureReason = SurvivingReason(view);
    }

    /// <summary>
    /// What the human is left reading once a blocker stops counting: the newest death this row
    /// still records, and null when none is left. Derived from the records rather than from a
    /// reason carried on the event, because a pass computes its snapshot from the world it read
    /// and cannot see a death appended concurrently.
    /// </summary>
    private static string? SurvivingReason(TaskListItem view) =>
        view.DeadDependencies.Count == 0
            ? null
            : view.DeadDependencyReasons.GetValueOrDefault(view.DeadDependencies[^1]);

    public void Apply(IEvent<TaskClaimed> @event, TaskListItem view)
    {
        view.LeaseGeneration = @event.Data.LeaseGeneration;
        view.LaunchNetworkRetryNotBefore = null;
        view.ClaimedByNodeId = @event.Data.NodeId;
        view.ClaimedByOwnerRootFingerprint = @event.Data.OwnerRootFingerprint;
        // Mirrors TaskAggregate.Apply(TaskClaimed): an interactive claim carries the Guid.Empty
        // sentinel and records no holder, so it must not make this row's holder a root either.
        if (@event.Data.NodeId != Guid.Empty)
        {
            view.HolderOwnerRootFingerprint = @event.Data.OwnerRootFingerprint;
            view.HolderNodeId = @event.Data.NodeId;
        }

        view.ClaimedAt = @event.Data.ClaimedAt;
        view.CurrentRunId = @event.Data.RunId;
        view.State = TaskState.Claimed;
        // Mirrors TaskAggregate.Apply(TaskClaimed): the marker earned its turn the moment a run
        // actually dispatches for it, regardless of which claim kind produced this event.
        view.QueuePriorityMarked = false;

        // Mirrors TaskAggregate.Apply(TaskClaimed)'s own ResumesBranch handling, exactly as
        // RetryBranch's own doc promises — a foreign-node resume is carried on RetryBranch the
        // identical way a human-requested retry or handback already is, so this row must not
        // drift from the aggregate it mirrors (independent pre-PR review, cycle 1, conformance
        // lens).
        if (@event.Data.ResumesBranch.IsNotBlank())
        {
            view.RetryBranch = @event.Data.ResumesBranch;
        }
    }

    public void Apply(IEvent<TaskRequeued> @event, TaskListItem view)
    {
        view.ClaimedByNodeId = null;
        // A deliberate start-it-mine claim (h9k task start --acknowledge-unmet-dependencies) can
        // give the claim back while UnmetDependencies still names an open blocker — Claim never
        // clears it, only Assign does — and Queued is only ever reachable with every dependency
        // closed out. Landing back on Blocked instead keeps this view honest with the aggregate
        // it mirrors.
        view.State = view.UnmetDependencies.Count == 0 ? TaskState.Queued : TaskState.Blocked;
        // Mirrors TaskAggregate.Apply(TaskRequeued): only a Blocked landing keeps the run a PR-stage give-back names.
        view.CurrentRunId = view.State == TaskState.Blocked ? @event.Data.RestoredCurrentRunId : null;
        // Mirrors TaskAggregate.Apply(TaskRequeued): stated afresh by every requeue.
        view.LaunchNetworkRetryNotBefore = @event.Data.Reason == RequeueReason.LaunchNetworkRetry
            ? @event.Data.LaunchNetworkRetryNotBefore
            : null;
    }

    /// <summary>Mirrors <see cref="TaskAggregate.Apply(Events.TaskHolderTakenOver)"/> — see <see cref="TakenOverFromNodeId"/>'s own doc.</summary>
    public void Apply(IEvent<TaskHolderTakenOver> @event, TaskListItem view)
    {
        view.TakenOverFromNodeId = @event.Data.PreviousHolderNodeId;
        view.TakenOverReason = @event.Data.Reason;
        view.TakenOverAt = @event.Data.TakenAt;

        view.ClaimedByNodeId = null;
        view.CurrentRunId = null;
        view.HolderOwnerRootFingerprint = @event.Data.NewHolderOwnerRootFingerprint;
        view.HolderNodeId = @event.Data.NewHolderNodeId;
        ClearOffer(view);
        view.AssignedOwnerId = @event.Data.NewHolderOwnerId;
        view.AssignedOwnerFingerprint = null;
        view.AssigneeOwnerId = @event.Data.NewHolderOwnerId;
        view.AssigneeOwnerFingerprint = null;
        // Only when a placement already named some node — mirrors
        // TaskAggregate.Apply(Events.TaskHolderTakenOver)'s own guard (independent pre-PR review,
        // cycle 1, conformance lens): a never-placed task must stay unplaced rather than becoming
        // pinned to the taking node.
        if (view.PlacedOnNodeId is not null)
        {
            view.PlacedOnNodeId = @event.Data.NewHolderNodeId;
        }
        // Reassigned to the taker's own owner, the same "unassigning and assigning again" shape
        // AssignedAt's own doc gives a reassignment — mirrors TaskDetails.Apply(TaskHolderTakenOver),
        // which sets it to TakenAt for the identical reason (conformance pre-PR review, cycle 1:
        // the two projections must not disagree about when this task was last assigned).
        view.AssignedAt = @event.Data.TakenAt;
        // Left alone on purpose, unlike Apply(TaskClaimed)'s own clear: a takeover is not a
        // dispatch, and TaskAggregate.Apply(TaskHolderTakenOver) never clears its own copy either
        // — mirrors Apply(TaskRequeued) just above, the sibling transition this one is modelled on
        // (adversarial pre-PR review, cycle 1: this line previously cleared the marker here while
        // the aggregate kept it set, silently discarding a human's own queue-first instruction).
        view.State = view.UnmetDependencies.Count == 0 ? TaskState.Queued : TaskState.Blocked;

        // Mirrors the same clear TaskAggregate.Apply(Events.TaskHolderTakenOver) now performs
        // (adversarial pre-PR review, cycle 3): a forced takeover answers any outstanding
        // cooperative-take request, so this row must not keep offering a grant lever against a
        // request the taker itself just satisfied.
        view.PendingTakeRequestedByNodeId = null;
        view.PendingTakeRequestedByOwnerId = null;
        view.PendingTakeRequestedByOwnerRootFingerprint = null;
        view.PendingTakeReason = null;
        view.PendingTakeRequestedAt = null;
    }

    /// <summary>
    /// A cooperative grant (idea 202383dc, item 5) is a release naming a destination — mirrors
    /// <see cref="Apply(IEvent{TaskHolderTakenOver}, TaskListItem)"/>'s own reassign-and-requeue
    /// shape so this row (the daemon's own queue query reads State == Queued and AssignedOwnerId,
    /// this class's own doc) is what actually lets the requester's node claim it through the
    /// ordinary dispatch sweep. An ordinary release (true completion, h9k task abandon, a
    /// lease-gone sweep) carries neither field and this is a no-op, exactly as it was before this
    /// feature existed.
    /// </summary>
    public void Apply(IEvent<TaskHolderReleased> @event, TaskListItem view)
    {
        // Mirrors TaskAggregate.Apply(TaskHolderReleased): whatever the release was for, nobody holds
        // the task after it.
        view.HolderOwnerRootFingerprint = null;
        view.HolderNodeId = null;

        if (@event.Data.GrantedToNodeId is not null)
        {
            if ((view.AssigneeOwnerFingerprint ?? view.AssignedOwnerFingerprint) is { } givenBy
                && givenBy != @event.Data.GrantedToOwnerFingerprint
                && !view.HandedFromOwnerFingerprints.Contains(givenBy))
            {
                view.HandedFromOwnerFingerprints.Add(givenBy);
            }

            ClearOffer(view);
            view.ClaimedByNodeId = null;
            view.CurrentRunId = null;
            view.AssignedOwnerId = @event.Data.GrantedToOwnerId;
            view.AssignedOwnerFingerprint = @event.Data.GrantedToOwnerFingerprint;
            view.AssigneeOwnerId = @event.Data.GrantedToOwnerId;
            view.AssigneeOwnerFingerprint = @event.Data.GrantedToOwnerFingerprint;
            // Only when a placement already named some node — mirrors
            // TaskAggregate.Apply(Events.TaskHolderReleased)'s own guard (independent pre-PR
            // review, cycle 1, conformance lens): a never-placed task must stay unplaced rather
            // than becoming pinned to the grant's own destination.
            if (view.PlacedOnNodeId is not null)
            {
                view.PlacedOnNodeId = @event.Data.GrantedToNodeId;
            }

            view.AssignedAt = @event.Data.ReleasedAt;
            view.State = view.UnmetDependencies.Count == 0 ? TaskState.Queued : TaskState.Blocked;
        }

        view.PendingTakeRequestedByNodeId = null;
        view.PendingTakeRequestedByOwnerId = null;
        view.PendingTakeRequestedByOwnerRootFingerprint = null;
        view.PendingTakeReason = null;
        view.PendingTakeRequestedAt = null;
    }

    /// <summary>Mirrors <see cref="TaskAggregate.Apply(Events.TaskTakeRequested)"/> — see <see cref="PendingTakeRequestedByNodeId"/>'s own doc.</summary>
    public void Apply(IEvent<TaskTakeRequested> @event, TaskListItem view)
    {
        view.PendingTakeRequestedByNodeId = @event.Data.RequesterNodeId;
        view.PendingTakeRequestedByOwnerId = @event.Data.RequesterOwnerId;
        view.PendingTakeRequestedByOwnerRootFingerprint = @event.Data.RequesterOwnerFingerprint;
        view.PendingTakeReason = @event.Data.Reason;
        view.PendingTakeRequestedAt = @event.Data.RequestedAt;
    }

    /// <summary>Mirrors <see cref="TaskAggregate.Apply(Events.TaskTakeRefused)"/> — clears the pending ask the same way a grant does.</summary>
    public void Apply(IEvent<TaskTakeRefused> @event, TaskListItem view)
    {
        view.PendingTakeRequestedByNodeId = null;
        view.PendingTakeRequestedByOwnerId = null;
        view.PendingTakeRequestedByOwnerRootFingerprint = null;
        view.PendingTakeReason = null;
        view.PendingTakeRequestedAt = null;
    }

    /// <summary>Mirrors <see cref="TaskAggregate.Apply(Events.TaskOffered)"/>: a later offer replaces an earlier one.</summary>
    public void Apply(IEvent<TaskOffered> @event, TaskListItem view)
    {
        view.OfferedToOwnerFingerprint = @event.Data.OfferedToOwnerFingerprint;
        view.OfferedByOwnerFingerprint = @event.Data.OfferedByOwnerFingerprint;
        view.OfferReason = @event.Data.Reason;
        view.OfferedAt = @event.Data.OfferedAt;
    }

    private static void ClearOffer(TaskListItem view)
    {
        view.OfferedToOwnerFingerprint = null;
        view.OfferedByOwnerFingerprint = null;
        view.OfferReason = null;
        view.OfferedAt = null;
    }

    /// <summary>Mirrors the aggregate: an offer ends once the task is no longer the offering member's.</summary>
    private static void ClearOfferUnlessStillTheOfferers(TaskListItem view)
    {
        if (view.OfferedByOwnerFingerprint is not null && view.OfferedByOwnerFingerprint != view.AssigneeOwnerFingerprint)
        {
            ClearOffer(view);
        }
    }

    public void Apply(IEvent<QuestionAsked> @event, TaskListItem view) => view.State = TaskState.NeedsHuman;

    public void Apply(IEvent<AnswerProvided> @event, TaskListItem view) => view.State = TaskState.Claimed;

    public void Apply(IEvent<TaskCompleted> @event, TaskListItem view)
    {
        view.PullRequestUrl = @event.Data.PullRequestUrl;
        view.FollowUpKind = FollowUpKind.Unknown;
        // Cleared with the kind it belongs to: the follow-up has landed, so what closeout observed
        // of the checks at its dispatch describes a push that is no longer the head. The run's own
        // ExternalReviewChecksPendingSince takes over from here, re-anchored by the next sweep.
        view.FollowUpChecksPendingSince = null;
        // Both pending-lap markers clear here, the same terms TaskAggregate.Apply(TaskCompleted)
        // clears them on: nothing is left pending for a task that just reached Done, and a value
        // surviving into Done would misrank a task that no longer even queues.
        view.FollowUpBranch = null;
        view.RetryBranch = null;
        view.RetryPending = false;
        view.State = TaskState.Done;
        // Mirrors TaskAggregate.Apply(TaskCompleted): a marker set while this same claim was
        // live never routes back through Apply(TaskClaimed), so nothing else here clears it.
        view.QueuePriorityMarked = false;
        ForgetPrReviewFollowThrough(view);
    }

    public void Apply(IEvent<TaskReopened> @event, TaskListItem view)
    {
        view.ClaimedByNodeId = null;
        view.FollowUpKind = @event.Data.Kind ?? FollowUpKind.Unknown;
        view.FollowUpBranch = @event.Data.Branch;
        view.FollowUpChecksPendingSince = @event.Data.ChecksPendingSince;
        // Same invariant the TaskRequeued handler above restores: a deliberately-claimed Blocked
        // task can reach Done/Reopened while still carrying an unmet dependency, since Claim never
        // clears UnmetDependencies — only Assign does.
        view.State = view.UnmetDependencies.Count == 0 ? TaskState.Queued : TaskState.Blocked;
        // Mirrors TaskAggregate.Apply(TaskReopened)'s own reasoning: nulling this unconditionally
        // would drop CloseoutEngine's watch of the pull request a Blocked landing just parked
        // behind an open dependency (adversarial review, cycle 1, on h9k task start).
        view.CurrentRunId = view.State == TaskState.Blocked ? @event.Data.PreviousRunId : null;
        // TaskDecider.Reopen refuses a pr-review task, so this is defence rather than a reachable
        // path — but a reopen lands Queued or Blocked, and a flag surviving into either would
        // advertise a watch nothing is doing.
        ForgetPrReviewFollowThrough(view);
    }

    // Mirrors TaskAggregate.Apply(InteractiveClaimReturnedToPullRequest).
    public void Apply(IEvent<InteractiveClaimReturnedToPullRequest> @event, TaskListItem view)
    {
        view.ClaimedByNodeId = null;
        view.CurrentRunId = @event.Data.PullRequestRunId;
        view.FollowUpKind = FollowUpKind.Unknown;
        view.FollowUpChecksPendingSince = null;
        view.FollowUpBranch = null;
        view.RetryBranch = null;
        view.RetryPending = false;
        view.State = TaskState.Done;
        view.QueuePriorityMarked = false;
    }

    public void Apply(IEvent<TaskFailed> @event, TaskListItem view)
    {
        view.FailureReason = @event.Data.Reason;
        view.State = TaskState.Failed;
    }

    public void Apply(IEvent<TaskRetried> @event, TaskListItem view)
    {
        view.ClaimedByNodeId = null;
        view.CurrentRunId = null;
        view.RetryBranch = @event.Data.Branch;
        // Set on the marker directly rather than derived from RetryBranch: Branch is null both
        // here and when nothing is pending (a clean-start retry with no surviving run record),
        // so Rank needs this to tell the two apart (Copilot review, PR #346).
        view.RetryPending = true;
        // The retry answers the failure, so the board stops reporting it: what happened stays
        // on the stream and in h9k task show, which keeps the retry reason beside it.
        view.FailureReason = null;
        // Retry runs from Failed, and a deliberately-claimed Blocked task whose worktree cut
        // failed can still carry an unmet dependency here — Claim never clears UnmetDependencies,
        // only Assign does, and Queued is only ever reachable with every dependency closed out.
        view.State = view.UnmetDependencies.Count == 0 ? TaskState.Queued : TaskState.Blocked;
    }

    // The interactive mirror of TaskRetried (TaskDetails.Apply(IEvent<TaskHandedBack>) does the
    // same) — without this, the row this projection feeds the dispatcher's queue query and
    // h9k status from stays Claimed forever, and the task the handback exists to hand off never
    // reaches headless dispatch (independent pre-PR review, cycle 1).
    public void Apply(IEvent<TaskHandedBack> @event, TaskListItem view)
    {
        view.ClaimedByNodeId = null;
        view.CurrentRunId = null;
        view.RetryBranch = @event.Data.Branch;
        view.RetryPending = true;
        // Same invariant above: a handback out of a deliberately-claimed Blocked task must not
        // resurface as Queued while a dependency is still on record unmet.
        view.State = view.UnmetDependencies.Count == 0 ? TaskState.Queued : TaskState.Blocked;
    }

    public void Apply(IEvent<TaskResolved> @event, TaskListItem view)
    {
        view.PullRequestUrl = @event.Data.PullRequestUrl ?? view.PullRequestUrl;
        view.FollowUpKind = FollowUpKind.Unknown;
        // Cleared with the kind, on the same terms Apply(TaskCompleted) clears it: there is no
        // pending follow-up left for it to describe, and a value surviving into a state that
        // renders nothing from it is one a later reader can only misread.
        view.FollowUpChecksPendingSince = null;
        // Same reasoning as Apply(TaskCompleted): a resolved task reaches Done, and nothing is
        // left pending for either marker to describe.
        view.FollowUpBranch = null;
        view.RetryBranch = null;
        view.RetryPending = false;
        view.State = TaskState.Done;
        // Mirrors TaskAggregate.Apply(TaskResolved): same reasoning as Apply(TaskCompleted) above.
        view.QueuePriorityMarked = false;
        ForgetPrReviewFollowThrough(view);
    }

    public void Apply(IEvent<TaskAbandoned> @event, TaskListItem view)
    {
        view.FollowUpKind = FollowUpKind.Unknown;
        // Same reasoning as Apply(TaskResolved) above, and a dead end besides.
        view.FollowUpChecksPendingSince = null;
        view.FollowUpBranch = null;
        view.RetryBranch = null;
        view.RetryPending = false;
        view.FeedbackStepHeld = false;
        view.State = TaskState.Abandoned;
        // Mirrors TaskAggregate.Apply(TaskAbandoned): a dead end, so a marker set earlier in
        // this task's life must not survive to be read back.
        view.QueuePriorityMarked = false;
        ForgetPrReviewFollowThrough(view);
    }

    // Only the auth-failure flag and its reason matter to this row (AttentionComposer.Compose):
    // everything else about a pending write is h9k task show's business, not the board's.
    public void Apply(IEvent<JiraWriteRequested> @event, TaskListItem view)
    {
        view.PendingJiraWriteFailureReason = null;
        view.PendingJiraWriteIsAuthFailure = false;
    }

    public void Apply(IEvent<JiraWriteSucceeded> @event, TaskListItem view)
    {
        view.PendingJiraWriteFailureReason = null;
        view.PendingJiraWriteIsAuthFailure = false;
    }

    public void Apply(IEvent<JiraWriteFailed> @event, TaskListItem view)
    {
        if (!@event.Data.IsAuthFailure)
        {
            view.PendingJiraWriteFailureReason = null;
            view.PendingJiraWriteIsAuthFailure = false;
            return;
        }

        view.PendingJiraWriteFailureReason = @event.Data.Reason;
        view.PendingJiraWriteIsAuthFailure = true;
    }

    // The row carries the reference wherever it came from. This projection is what the
    // one-item-one-live-task check reads (TaskAddCommand.RefuseSecondAdoptionAsync), so a task
    // linked to a card it caused to exist has to block a later import of that same card exactly
    // as an adopted one does — the two funnel exits meet on this field (PLAN.md §3.1a).
    public void Apply(IEvent<WorkItemLinked> @event, TaskListItem view) =>
        view.ExternalReference = @event.Data.Reference.ToString();

    public void Apply(IEvent<PullRequestReviewAssignmentObserved> @event, TaskListItem view)
    {
        view.AutoPrReviewAssigneeLogin = @event.Data.AssigneeLogin;
        view.WasAutoPrReviewCreated = true;
    }

    public void Apply(IEvent<PullRequestReviewAssignmentRecalled> @event, TaskListItem view) =>
        view.AutoPrReviewAssigneeLogin = null;

    public void Apply(IEvent<PullRequestReviewGateParked> @event, TaskListItem view)
    {
        view.PrReviewGateParked = true;
        view.PrReviewGateParkedAuthorLogin = @event.Data.AuthorLogin;
        view.PrReviewGateParkedAuthorAccountId = @event.Data.AuthorAccountId;
        view.PrReviewGateParkedAuthorAssociation = @event.Data.AuthorAssociation;
        view.PrReviewGateParkedHeadOwner = @event.Data.HeadOwner;
        view.PrReviewGateParkedIsCrossRepository = @event.Data.IsCrossRepository;
        view.PrReviewGateParkedIsPrivate = @event.Data.IsPrivate;
        view.PrReviewGateParkedChangedFileCount = @event.Data.ChangedFileCount;
        view.PrReviewGateParkedMemberAccountIds = @event.Data.MemberAccountIds;
        view.PrReviewGateParkedMembersWithoutDeclaredAccount = @event.Data.MembersWithoutDeclaredAccount;
        view.PrReviewGateParkedTitle = @event.Data.Title;
    }

    // The identical union Apply(IEvent<TaskInteractiveClaimUnassigned>) mirrors, plus the
    // park card's own facts — mirrors TaskAggregate.Apply(PrReviewPreflightParked).
    public void Apply(IEvent<PrReviewPreflightParked> @event, TaskListItem view)
    {
        view.ClaimedByNodeId = null;
        view.CurrentRunId = null;

        view.AssignedOwnerId = null;
        view.AssignedOwnerFingerprint = null;
        // A dequeue, a release and a park stop the go but keep the hold; an event with no marker clears it.
        if (!@event.Data.KeepsAssignee)
        {
            view.AssigneeOwnerId = null;
            view.AssigneeOwnerFingerprint = null;
            ClearOffer(view);
        }
        view.PlacedOnNodeId = null;
        view.AssignedAt = null;
        view.UnmetDependencies = [];
        view.DeadDependencies = [];
        view.DeadDependencyReasons = [];
        view.DependencyFailureReason = null;
        view.State = TaskState.Published;

        view.PrReviewPreflightUnsafe = true;
        view.PrReviewPreflightParkedSurfaces = @event.Data.Surfaces;
        view.PrReviewPreflightParkedHeadRefOid = @event.Data.HeadRefOid;
        view.PrReviewPreflightParkedVerdict = @event.Data.Verdict;
        view.PrReviewPreflightParkedReason = @event.Data.Reason;
    }

    // Mirrors TaskAggregate.Apply(PullRequestReviewFollowThroughOpened): the pr-review task's own
    // ending is now a wait rather than Done, and this is the row the follow-through sweep and
    // h9k status both read it off.
    public void Apply(IEvent<PullRequestReviewFollowThroughOpened> @event, TaskListItem view)
    {
        view.PrReviewFollowThroughOpen = true;
        view.PrReviewFollowThroughPullRequestUrl = @event.Data.PullRequestUrl;
        view.PrReviewFollowThroughObserved = false;
        view.PrReviewOpenThreadCount = 0;
        view.PrReviewReReviewRequested = false;
        view.PrReviewRecordsNoSubmittedReview = false;
        view.PrReviewAuthorActivitySummary = null;
        view.PrReviewAuthorActivitySessionAddress = null;
        view.State = TaskState.AwaitingAuthor;
        view.QueuePriorityMarked = false;
    }

    public void Apply(IEvent<PullRequestReviewFollowThroughObserved> @event, TaskListItem view)
    {
        view.PrReviewFollowThroughObserved = true;
        view.PrReviewOpenThreadCount = @event.Data.Threads.Count(thread => !thread.IsResolved);
        view.PrReviewReReviewRequested = @event.Data.ReReviewRequested;
        view.PrReviewRecordsNoSubmittedReview = @event.Data is { ReviewerReviewBaselined: true, ReviewerReviewId: null };
    }

    public void Apply(IEvent<PullRequestReviewAuthorResponded> @event, TaskListItem view)
    {
        view.PrReviewAuthorActivitySummary = @event.Data.Summary;
        view.PrReviewAuthorActivitySessionAddress = @event.Data.InteractiveSessionAddress;
        view.State = TaskState.NeedsHuman;
    }

    // Mirrors TaskAggregate.Apply(PullRequestReviewMentionFollowUpSkipped): the claim is given back
    // with the facts the event carries.
    public void Apply(IEvent<PullRequestReviewMentionFollowUpSkipped> @event, TaskListItem view)
    {
        view.State = @event.Data.ReturnedToState;
        view.CurrentRunId = @event.Data.ReturnedToRunId;
        view.ClaimedByNodeId = @event.Data.ReturnedToNodeId;
    }

    // Mirrors TaskAggregate.Apply(PullRequestReviewMentionObserved) — state untouched, same reasoning.
    public void Apply(IEvent<PullRequestReviewMentionObserved> @event, TaskListItem view)
    {
        view.LatestMentionCommentId = @event.Data.CommentId;
        view.LatestMentionAuthorLogin = @event.Data.CommentAuthorLogin;
        view.LatestMentionBody = @event.Data.CommentBody;
        // Only when THIS event minted the task (see the event's own doc) — never unconditionally,
        // which is appended on every attach too and would mark a human-adopted --from-pr task as
        // auto-pr-review's own twin the moment a mention ever landed on it.
        if (@event.Data.MintedTask)
        {
            view.WasAutoPrReviewCreated = true;
        }
    }

    /// <summary>
    /// Mirrors <c>TaskAggregate.EndAnyPrReviewFollowThrough</c> — see that method for the whole
    /// reasoning. This is the copy that matters operationally: the closeout watcher's own
    /// follow-through sweep selects on THIS row, so a flag left standing here would keep spending
    /// a <c>gh</c> read per poll interval on a task whose story is over.
    /// </summary>
    private static void ForgetPrReviewFollowThrough(TaskListItem view)
    {
        view.PrReviewFollowThroughOpen = false;
        view.PrReviewReReviewRequested = false;
        view.PrReviewRecordsNoSubmittedReview = false;
        view.PrReviewOpenThreadCount = 0;
        view.PrReviewAuthorActivitySummary = null;
        view.PrReviewAuthorActivitySessionAddress = null;
    }
}
