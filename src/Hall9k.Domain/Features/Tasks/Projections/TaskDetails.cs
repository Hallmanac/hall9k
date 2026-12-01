using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Replication;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Feedback;
using Hall9k.Domain.Features.Tasks.Notes;
using Hall9k.Domain.Infrastructure.Persistence;
using Hall9k.Domain.Shared.ValueObjects;
using JasperFx.Events;
using Marten.Events.Aggregation;

namespace Hall9k.Domain.Features.Tasks.Projections;

public sealed class TaskQuestion
{
    public Guid QuestionId { get; set; }
    public Guid RunId { get; set; }
    public string Question { get; set; } = string.Empty;
    public DateTimeOffset AskedAt { get; set; }
    public string? Answer { get; set; }
    public DateTimeOffset? AnsweredAt { get; set; }
}

public sealed class TaskDetails
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }
    public string Objective { get; set; } = string.Empty;
    public List<string> AcceptanceCriteria { get; set; } = [];
    public TaskType Type { get; set; } = TaskType.Unknown;
    public TaskState State { get; set; } = TaskState.Unknown;
    public string? AgentContext { get; set; }
    public TaskConstraints? Constraints { get; set; }
    /// <summary>A spike's own kind (task: a spike is a run, not a walk); <see cref="Tasks.SpikeKind.Unknown"/> on every non-spike task.</summary>
    public SpikeKind SpikeKind { get; set; } = SpikeKind.Unknown;
    /// <summary>A spike's own exit criterion, one checkable sentence the review cycle judges the findings and the branch against.</summary>
    public string? ExitCriterion { get; set; }
    /// <summary>A spike's own recorded verdict, set once its review cycle concludes; <see cref="Tasks.SpikeVerdict.Unknown"/> until then.</summary>
    public SpikeVerdict SpikeVerdict { get; set; } = SpikeVerdict.Unknown;
    /// <summary>The reviewer's own reason for the verdict, or the budget-exhaustion reason.</summary>
    public string? SpikeVerdictReason { get; set; }
    /// <summary>Where the spike's findings document landed, set alongside the verdict.</summary>
    public string? SpikeFindingsPath { get; set; }
    public string? ExternalReference { get; set; }
    /// <summary>
    /// A second external item, shown and linked but never gating or written to (task: a task may
    /// link to both a GitHub issue and a Jira card). <see cref="ExternalReference"/> is the primary
    /// and does every job; this field is display-only.
    /// </summary>
    public string? SecondaryExternalReference { get; set; }
    /// <summary>What the external system said the item's status was when Hall9k last read it; never refreshed.</summary>
    public string? ExternalStatusObserved { get; set; }
    /// <summary>When that reading happened — the stamp that makes the status above history rather than a claim.</summary>
    public DateTimeOffset? ExternalObservedAt { get; set; }
    /// <summary>The system a publication session is outstanding for; null when none is (backlog 18).</summary>
    public string? PendingPublicationProvider { get; set; }
    /// <summary>The board that publication was asked to file under; None when the project bound no key.</summary>
    public JiraProjectKey PendingPublicationProjectKey { get; set; } = JiraProjectKey.None;
    /// <summary>True once the daemon spawned the pending publication's session: what stops a second card.</summary>
    public bool PublicationSessionDispatched { get; set; }
    /// <summary>The session writing the card, which also names the directory its prompt and transcript are in.</summary>
    public Guid? PublicationSessionId { get; set; }
    /// <summary>The node that spawned it: the only machine on which the process identity below means anything.</summary>
    public Guid? PublicationSessionNodeId { get; set; }
    /// <summary>
    /// When it was dispatched — the clock a node other than the one above has to judge it by, since
    /// that node's pid means nothing here and there is no heartbeat behind a publication.
    /// </summary>
    public DateTimeOffset? PublicationSessionDispatchedAt { get; set; }
    /// <summary>Pid and start time together — a process identity, so adoption can tell a live session from a reused pid.</summary>
    public int? PublicationSessionProcessId { get; set; }
    public DateTimeOffset? PublicationSessionStartedAt { get; set; }
    /// <summary>
    /// The resolved model the session was dispatched on, read back from
    /// <see cref="WorkItemPublicationDispatched"/> rather than re-resolved (the auxiliary-session
    /// pattern, Decisions Log #33): adoption has no other way to learn what a session it did not
    /// spawn was actually running on. Null for a stream written before this field existed.
    /// </summary>
    public AgentModel? PublicationSessionModel { get; set; }
    public DateTimeOffset? PublicationRequestedAt { get; set; }

    /// <summary>
    /// True from <c>h9k task challenge</c> until the daemon dispatches the session or records a failure. The
    /// request is node-scoped, so it is only ever true on the node where the verb ran.
    /// </summary>
    public bool ChallengeRequested { get; set; }

    /// <summary>When the request was made, or null when none is waiting.</summary>
    public DateTimeOffset? ChallengeRequestedAt { get; set; }

    /// <summary>The challenge session dispatched and not yet recorded, which also names the directory its report and transcript are in.</summary>
    public Guid? RunningChallengeSessionId { get; set; }

    /// <summary>The node that dispatched it.</summary>
    public Guid? RunningChallengeNodeId { get; set; }

    /// <summary>When it was dispatched.</summary>
    public DateTimeOffset? RunningChallengeDispatchedAt { get; set; }

    /// <summary>The model the running challenge was dispatched on.</summary>
    public AgentModel? RunningChallengeModel { get; set; }

    /// <summary>The effort the running challenge was dispatched at.</summary>
    public AgentEffort? RunningChallengeEffort { get; set; }

    /// <summary>The newest recorded challenge outcome, a verdict or a failure: what <c>h9k task show</c> prints.</summary>
    public DraftChallengeRecorded? LatestChallengeOutcome { get; set; }

    /// <summary>The newest recorded challenge that produced a verdict, the one the publish gate reads.</summary>
    public DraftChallengeRecorded? LatestChallengeVerdict { get; set; }

    /// <summary>Whether the draft was revised after <see cref="LatestChallengeVerdict"/> landed.</summary>
    public bool RevisedSinceChallengeVerdict { get; set; }

    /// <summary>Whether a feedback step's judging session ended after <see cref="LatestChallengeVerdict"/> landed; see <see cref="TaskAggregate.JudgedSinceChallengeVerdict"/>.</summary>
    public bool JudgedSinceChallengeVerdict { get; set; }

    /// <summary>
    /// Whether the newest publish was the one the daemon runs for a plan (<see cref="TaskPublished.ByPlan"/>). A plan that finds its
    /// draft no longer a Draft reads it to record its own publish as its own when the daemon stopped before it could.
    /// </summary>
    public bool LatestPublishByPlan { get; set; }

    /// <summary>Whether <see cref="LatestChallengeVerdict"/> judged an older draft than the current one; see <see cref="TaskAggregate.LatestChallengeVerdictJudgedOlderDraft"/>.</summary>
    public bool LatestChallengeVerdictJudgedOlderDraft { get; set; }

    /// <summary>Whether the draft was revised after the running challenge was dispatched; see <see cref="TaskAggregate.RevisedWhileChallengeRan"/>.</summary>
    public bool RevisedWhileChallengeRan { get; set; }

    /// <summary>Whether the draft was revised since the last challenge verdict or refinement outcome; see <see cref="TaskAggregate.RevisedSinceLastDraftSession"/>.</summary>
    public bool RevisedSinceLastDraftSession { get; set; }

    /// <summary>The refinement session of a plan dispatched and not yet recorded, which also names the directory its report is in.</summary>
    public Guid? RunningRefinementSessionId { get; set; }

    /// <summary>The node that dispatched it.</summary>
    public Guid? RunningRefinementNodeId { get; set; }

    /// <summary>When it was dispatched.</summary>
    public DateTimeOffset? RunningRefinementDispatchedAt { get; set; }

    /// <summary>The model the running refinement was dispatched on.</summary>
    public AgentModel? RunningRefinementModel { get; set; }

    /// <summary>The effort the running refinement was dispatched at.</summary>
    public AgentEffort? RunningRefinementEffort { get; set; }

    /// <summary>The newest recorded refinement outcome, applied or failed: what <c>h9k task show</c> prints.</summary>
    public DraftRefinementRecorded? LatestRefinementOutcome { get; set; }

    /// <summary>Whether the draft was revised, in a way the prompt carries, after the running refinement was dispatched.</summary>
    public bool RevisedWhileRefinementRan { get; set; }

    /// <summary>The reason the publisher gave for publishing past the challenge gate; null when the gate asked for nothing.</summary>
    public string? ChallengeSkipReason { get; set; }

    /// <summary>When the challenge was skipped (the publish itself).</summary>
    public DateTimeOffset? ChallengeSkippedAt { get; set; }

    /// <summary>Who gave the reason (the publisher).</summary>
    public Guid? ChallengeSkippedByOwnerId { get; set; }
    /// <summary>Who asked. It is what tells a node whether an outstanding publication is its owner's work to do.</summary>
    public Guid? PublicationRequestedByOwnerId { get; set; }
    /// <summary>How the last publication session ended, in words — kept because "no link" alone teaches nobody.</summary>
    public string? PublicationOutcome { get; set; }
    /// <summary>
    /// True when publish was attested --untracked: the tracking-policy gate was cleared by
    /// declaring this task deliberately exempt, rather than by linking an item or confirming
    /// none exists (backlog: a task can be published deliberately untracked under a tracking
    /// backlog policy). False for a task that predates the policy or was published under policy
    /// none — neither of those ever asked for this attestation, so this stays honestly false
    /// for them rather than defaulting to a look-alike state.
    /// </summary>
    public bool UntrackedAttested { get; set; }
    /// <summary>When the untracked attestation was made — the publish itself (see <see cref="Events.TaskPublished.PublishedAt"/>).</summary>
    public DateTimeOffset? UntrackedAttestedAt { get; set; }
    /// <summary>Who made it (see <see cref="Events.TaskPublished.PublishedByOwnerId"/>).</summary>
    public Guid? UntrackedAttestedByOwnerId { get; set; }
    /// <summary>
    /// The owner's standing pre-approval as a plain boolean — <see cref="PreApprovalMode.LegacyPreApproved"/>
    /// (<c>mode == On</c>), kept only so <see cref="EffectivePreApproval"/> has something to fall
    /// back on for a document written before the mode existed, and so a build that predates the
    /// mode reads this document without being told after-human-review is a merge it may perform.
    /// Read that property, not this one.
    /// </summary>
    public bool PreApproved { get; set; }
    /// <summary>
    /// The owner's standing pre-approval mode (task: the people a pull request is waiting on are
    /// named, and pre-approval gains a mode that waits for human review) — see
    /// <see cref="TaskAggregate.PreApproval"/>'s own doc for what each value does.
    /// <see cref="PreApprovalMode.Unknown"/> on a document written before the mode existed.
    /// </summary>
    public PreApprovalMode PreApproval { get; set; } = PreApprovalMode.Unknown;
    /// <summary>
    /// The pre-approval this task actually has — resolved rather than read straight off
    /// <see cref="PreApproval"/>, for the same reason as its
    /// <see cref="TaskListItem.EffectivePreApproval"/> twin.
    /// </summary>
    public PreApprovalMode EffectivePreApproval => PreApprovalMode.Resolve(PreApproval, PreApproved);
    /// <summary>
    /// Which install published the work this task mirrors, or null when it is local work — see
    /// <see cref="TaskOrigin"/>. What lets <c>h9k task show</c> tell a mirror apart from local work
    /// without anybody keeping a ledger.
    /// </summary>
    public TaskOrigin? Origin { get; set; }
    /// <summary>The write hall9k has outstanding against Jira for this task, or null when none is (Brian's design, 2026-08-28).</summary>
    public Guid? PendingJiraWriteId { get; set; }
    /// <summary>Which of create, update, or comment the outstanding write is.</summary>
    public JiraWriteOperation PendingJiraWriteOperation { get; set; } = JiraWriteOperation.Unknown;
    /// <summary>The item the outstanding write targets; null for a create, which has none yet.</summary>
    public string? PendingJiraWriteIssueKey { get; set; }
    /// <summary>The composed payload exactly as requested — what the retry sweep re-attempts with.</summary>
    public string? PendingJiraWritePayloadJson { get; set; }
    public DateTimeOffset? PendingJiraWriteRequestedAt { get; set; }
    public Guid? PendingJiraWriteRequestedByOwnerId { get; set; }
    /// <summary>What the most recent failed attempt reported, kept only while the write is still pending.</summary>
    public string? PendingJiraWriteFailureReason { get; set; }
    /// <summary>True when the most recent failed attempt was a rejected credential — the retry sweep's own filter.</summary>
    public bool PendingJiraWriteIsAuthFailure { get; set; }
    /// <summary>True when closeout's own merge notice is waiting on another Jira write to clear before the retry sweep can attempt it (Brian's design, 2026-08-28).</summary>
    public bool HasQueuedJiraMergeNotice { get; set; }
    /// <summary>Whose work this is; null until an explicit assignment says (Decisions Log #34).</summary>
    public Guid? AssignedOwnerId { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.AssignedOwnerFingerprint"/> — see its own doc (idea 20723ef8).</summary>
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
    /// Mirrors <see cref="TaskAggregate.PlacedOnNodeId"/> — see its own doc (idea 202383dc: an
    /// owner can place a task on one of their own nodes). Null means unplaced; <c>h9k task show</c>
    /// and <c>h9k status</c> name the node when it is set.
    /// </summary>
    public Guid? PlacedOnNodeId { get; set; }

    /// <summary>
    /// Set while the task waits out a launch network backoff (<see cref="RequeueReason.LaunchNetworkRetry"/>):
    /// how many consecutive launches git could not reach origin for, the bound at which the launch
    /// stops waiting, the earliest moment any node may claim it, and git's error. All null once the
    /// task is claimed again or requeued for any other reason, which is when <c>h9k task show</c>
    /// stops saying so. The bound is the one the event carried, because the CLI cannot read the
    /// daemon's options.
    /// </summary>
    public int? LaunchNetworkRetryAttempt { get; set; }
    public int? LaunchNetworkRetryBound { get; set; }
    public DateTimeOffset? LaunchNetworkRetryNotBefore { get; set; }
    public string? LaunchNetworkRetryError { get; set; }
    /// <summary>
    /// When a human said "do this": the moment that made the task claimable, and the key the
    /// dispatcher queues on once the concurrency ceiling makes the tail of the queue wait
    /// (Decisions Log #64). Kept here as well as on <see cref="TaskListItem"/> because the
    /// backfill's staleness markers are read against both documents.
    /// </summary>
    public DateTimeOffset? AssignedAt { get; set; }
    /// <summary>The tasks this one waits on, declared at creation or revised in Draft.</summary>
    public List<Guid> BlockedBy { get; set; } = [];
    /// <summary>Blockers not yet at true closeout; empty on anything but a Blocked task.</summary>
    public List<Guid> UnmetDependencies { get; set; } = [];
    /// <summary>
    /// The one blocker this task is stacked on, or null when it is stacked on nothing — mirrors
    /// <see cref="TaskAggregate.StackedOnTaskId"/> (task: a stacked pull-request edge exists as an
    /// explicit opt-in dependency). Always a member of <see cref="BlockedBy"/>. Null on every task
    /// that never declared one, which is also how a document written before this key existed reads.
    /// </summary>
    public Guid? StackedOnTaskId { get; set; }
    /// <summary>
    /// The pull request on GitHub this task is stacked on, or null — mirrors
    /// <see cref="TaskAggregate.StackedOnPullRequestNumber"/> (task: a stacked child can stand on a
    /// pull request another install owns). Never set alongside <see cref="StackedOnTaskId"/>, and
    /// deliberately NOT a member of <see cref="BlockedBy"/>: there is no local task to name.
    /// </summary>
    public int? StackedOnPullRequestNumber { get; set; }
    /// <summary>The last state the closeout watcher's sweep observed that pull request in; Unknown when it never has.</summary>
    public RemoteParentState RemoteStackedParentState { get; set; } = RemoteParentState.Unknown;
    /// <summary>The branch that pull request opens FROM, as last observed — what this child's branch was cut from.</summary>
    public string RemoteStackedParentHeadBranch { get; set; } = string.Empty;
    /// <summary>That head branch's commit, as last observed; blank when none was reported.</summary>
    public string RemoteStackedParentHeadCommit { get; set; } = string.Empty;
    /// <summary>The branch that pull request opens INTO, as last observed.</summary>
    public string RemoteStackedParentBaseBranch { get; set; } = string.Empty;
    /// <summary>That pull request's own URL, as last observed; blank when none was reported.</summary>
    public string RemoteStackedParentUrl { get; set; } = string.Empty;
    /// <summary>
    /// The issue or tracker item that pull request says it closes, in canonical
    /// <c>provider:reference</c> form, or null when it names none — an ordinary shape, not a gap.
    /// <c>h9k task show</c> names a local task carrying the same reference when one exists.
    /// </summary>
    public string? RemoteStackedParentWorkItem { get; set; }
    /// <summary>
    /// When the reading above was taken, or null when the parent has never been observed — when it
    /// last CHANGED, not when the sweep last looked, since an unchanged look appends nothing
    /// (mirrors <see cref="TaskAggregate.RemoteStackedParentObservedAt"/>).
    /// </summary>
    public DateTimeOffset? RemoteStackedParentObservedAt { get; set; }
    /// <summary>What that look saw, in a sentence.</summary>
    public string? RemoteStackedParentDetail { get; set; }
    /// <summary>Why the remote parent needs a human rather than more patience, or null — mirrors <see cref="TaskAggregate.RemoteStackedParentHoldReason"/>.</summary>
    public string? RemoteStackedParentHoldReason { get; set; }
    /// <summary>
    /// Blockers observed dead: they will never close out on their own. Oldest first, so the
    /// last entry is the newest observation — the one <see cref="DependencyFailureReason"/> carries.
    /// </summary>
    public List<Guid> DeadDependencies { get; set; } = [];
    /// <summary>Why the newest dead blocker died — the reason h9k task show puts in front of the human.</summary>
    public string? DependencyFailureReason { get; set; }
    /// <summary>
    /// Why this Blocked task needs a human, whichever of the two holds produced it — a dead local
    /// blocker or a stacked parent pull request that closed unmerged. One property so every
    /// surface that renders a hold reads the same one and cannot show a dead parent for one form
    /// and silence for the other. Null when nothing needs a human, which is every ordinarily
    /// waiting task.
    /// </summary>
    public string? BlockingHoldReason => DependencyFailureReason ?? RemoteStackedParentHoldReason;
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
    /// <summary>How many times the task has been revised; a draft's edit history at a glance.</summary>
    public int Revisions { get; set; }
    /// <summary>The task's model override; Unknown means the project, per-role, and platform links decide (Decisions Log #33).</summary>
    public AgentModel Model { get; set; } = AgentModel.Unknown;
    /// <summary>The task's reasoning effort override; Unknown means the project, node role, and node-wide levels decide.</summary>
    public AgentEffort Effort { get; set; } = AgentEffort.Unknown;
    /// <summary>This task's own session-cap override; null means the node's global default decides (Decisions Log #111).</summary>
    public int? SessionCap { get; set; }
    /// <summary>This task's own override of the conformance review track's cycle cap; null defers to the project or node (task: review cycle caps become settable).</summary>
    public int? MaxComplianceReviewCycles { get; set; }
    /// <summary>This task's own override of the adversarial review track's cycle cap; null defers to the project or node.</summary>
    public int? MaxAdversarialReviewCycles { get; set; }
    /// <summary>This task's own override of the mandatory final-full-pass round cap; null defers to the project or node.</summary>
    public int? MaxFinalFullPassRounds { get; set; }
    /// <summary>This task's own override of the task-lifetime review-cycle budget; null defers to the project or node.</summary>
    public int? LifetimeReviewCycleBudget { get; set; }
    /// <summary>This task's own override of which pre-PR review stages a run gets; null defers to the project or node (task: the review pipeline's stage composition becomes configuration recorded per run).</summary>
    public ReviewStageComposition? ReviewStageComposition { get; set; }
    /// <summary>This task's own override of whether true closeout closes its linked GitHub issue; null defers to the project's own close-linked-issue setting, live.</summary>
    public CloseLinkedIssueRule? CloseLinkedIssue { get; set; }
    public int LeaseGeneration { get; set; }
    public Guid? ClaimedByNodeId { get; set; }
    /// <summary>
    /// The claiming owner's cross-node root fingerprint, mirroring <see cref="Events.TaskClaimed.OwnerRootFingerprint"/>
    /// (idea 202383dc, M2a) — null on a claim recorded before the stamping task existed, or an
    /// interactive claim, which carries none. This is what a replicated <c>Claimed</c> task's
    /// HeldElsewhere rendering names when the claiming node itself has never replicated a friendly
    /// name to this install (<c>NodeDetails</c> never travels).
    /// </summary>
    public string? ClaimedByOwnerRootFingerprint { get; set; }
    /// <summary>When the current claim was recorded — idea 202383dc, M2a's own "holder and time" for a HeldElsewhere row.</summary>
    public DateTimeOffset? ClaimedAt { get; set; }
    /// <summary>See <see cref="TaskAggregate.IsInteractiveClaim"/>: same discriminator, read off this projection.</summary>
    public bool IsInteractiveClaim => ClaimedByNodeId == Guid.Empty;
    private ReplicationScope? _scope;
    private bool _legacyIsPrivate;

    /// <summary>
    /// Mirrors <see cref="TaskAggregate.Scope"/>. Falls back to <see cref="IsPrivate"/>'s own legacy
    /// value when no 'scope' key was ever recorded, so a document written before this field existed
    /// still reads its true scope even before <c>TaskLifecycleProjectionBackfill</c> re-projects it —
    /// the backfill repairs the document at rest, but this getter is what keeps every reader honest
    /// in the window before that repair runs (independent pre-PR review, cycle 7, conformance lens,
    /// high: <see cref="Hall9k.Connectors.Replication.ReplicationProjectResolver"/> reads this
    /// property directly, and a silent Team default there let a private task's history broadcast to
    /// the whole project on the very first sweep after this build ships).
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

    /// <summary>
    /// The pre-8c5993c5 stored flag (see <see cref="TaskAggregate.IsPrivate"/>). No current write
    /// ever sets this — every projection handler sets <see cref="Scope"/> directly — but the setter
    /// stays public so a document written before <see cref="Scope"/> existed still deserializes its
    /// own legacy value, which <see cref="Scope"/>'s own getter falls back to.
    /// </summary>
    public bool IsPrivate
    {
        get => Scope == ReplicationScope.Private;
        set => _legacyIsPrivate = value;
    }
    /// <summary>See <see cref="TaskAggregate.InteractiveModeEnabled"/>: same recorded, task-level fact, read off this projection.</summary>
    public bool InteractiveModeEnabled { get; set; }

    /// <summary>See <see cref="TaskAggregate.HumanGate"/>: same recorded, task-level fact, read off this projection.</summary>
    public bool HumanGate { get; set; }

    /// <summary>See <see cref="TaskAggregate.FeedbackStepOverride"/>.</summary>
    public bool? FeedbackStepOverride { get; set; }

    /// <summary>See <see cref="TaskAggregate.FeedbackStepHeld"/>: Blocked at its release point until the feedback step ends.</summary>
    public bool FeedbackStepHeld { get; set; }

    /// <summary>See <see cref="TaskAggregate.FeedbackStepBegun"/>.</summary>
    public bool FeedbackStepBegun { get; set; }

    /// <summary>See <see cref="TaskAggregate.FeedbackStepRunning"/>: begun, with no outcome recorded. Kept as a field so the daemon can query for it.</summary>
    public bool FeedbackStepRunning { get; set; }

    /// <summary>See <see cref="TaskAggregate.FeedbackStep"/>.</summary>
    public FeedbackStepStarted? FeedbackStep { get; set; }

    /// <summary>See <see cref="TaskAggregate.RunningFeedbackCheckSessionId"/>.</summary>
    public Guid? RunningFeedbackCheckSessionId { get; set; }

    /// <summary>See <see cref="TaskAggregate.LatestFeedbackCheckDispatch"/>.</summary>
    public FeedbackCheckDispatched? LatestFeedbackCheckDispatch { get; set; }

    /// <summary>See <see cref="TaskAggregate.LatestFeedbackCheck"/>.</summary>
    public FeedbackCheckRecorded? LatestFeedbackCheck { get; set; }

    /// <summary>See <see cref="TaskAggregate.FeedbackStepPlanId"/>.</summary>
    public Guid? FeedbackStepPlanId { get; set; }

    /// <summary>See <see cref="TaskAggregate.FeedbackStepResult"/>: how the step ended, or null.</summary>
    public FeedbackStepOutcomeRecorded? FeedbackStepResult { get; set; }

    /// <summary>See <see cref="TaskAggregate.EvolvedFromTaskId"/>.</summary>
    public Guid? EvolvedFromTaskId { get; set; }
    /// <summary>
    /// Whether the current claim's <see cref="Events.TaskClaimed"/> recorded a human's deliberate
    /// override of unmet dependency edges — <c>h9k task start --acknowledge-unmet-dependencies</c>
    /// (task 8a56af78-h9k) or <c>h9k task drive</c>'s own equivalent, freshly given or carried
    /// forward from an earlier claim (design ruling R7, task 0ac72cb8-h9k; see
    /// <see cref="DependencyOverrideCarriedForward"/>) — false for every ordinary claim that never
    /// crossed an unmet edge. Cleared when the claim is given back to run again (requeue, handback, retry, …), so a
    /// later, ordinary claim on the same task never inherits an earlier claim's override. Left set
    /// when the claim instead ends the task's story (complete, resolve, fail, abandon), since it
    /// stays a true fact about the run that just ended rather than something a later event
    /// retracts — <c>h9k task show</c> renders it beside <c>BlockedBy</c> regardless of the task's
    /// current state, so this can still read true on a Done, Failed, or Abandoned task; it is never
    /// a reliable signal of whether a claim is live (`TaskState.Claimed` already answers that).
    /// </summary>
    public bool DependencyOverrideAcknowledged { get; set; }
    /// <summary>
    /// Whether the current claim's acknowledgment above was carried forward from an earlier claim
    /// on this same task (design ruling R7) rather than freshly given right now — the stream's own
    /// answer to "which acknowledgment did this claim rely on": false means this claim's own
    /// <c>TaskClaimed</c> is the acknowledgment; true means an earlier one, still on the stream,
    /// covered these same still-open blockers already. Reset alongside
    /// <see cref="DependencyOverrideAcknowledged"/> whenever the claim is given back.
    /// </summary>
    public bool DependencyOverrideCarriedForward { get; set; }
    public Guid? CurrentRunId { get; set; }
    public List<Guid> RunIds { get; set; } = [];
    public List<TaskQuestion> Conversation { get; set; } = [];
    public string? PullRequestUrl { get; set; }
    public string? FollowUpBranch { get; set; }
    public FollowUpKind FollowUpKind { get; set; } = FollowUpKind.Unknown;
    /// <summary>See <see cref="TaskReopened.PullRequestHeadSha"/>'s own doc — mirrors <see cref="TaskAggregate.FollowUpPullRequestHeadSha"/>.</summary>
    public string? FollowUpPullRequestHeadSha { get; set; }
    /// <summary>See <see cref="TaskReopened.StackReplayUpstreamCommit"/>'s own doc — mirrors <see cref="TaskAggregate.StackReplayUpstreamCommit"/>.</summary>
    public string? StackReplayUpstreamCommit { get; set; }
    /// <summary>See <see cref="TaskReopened.StackReplayOntoCommit"/>'s own doc — mirrors <see cref="TaskAggregate.StackReplayOntoCommit"/>.</summary>
    public string? StackReplayOntoCommit { get; set; }
    /// <summary>See <see cref="TaskReopened.ChangesRequestedReviews"/>'s own doc — mirrors <see cref="TaskAggregate.ChangesRequestedReviews"/>.</summary>
    public List<ChangesRequestedReview> ChangesRequestedReviews { get; set; } = [];
    /// <summary>See <see cref="TaskReopened.HumanReviewThreads"/>'s own doc — mirrors <see cref="TaskAggregate.KnownHumanReviewThreads"/>.</summary>
    public List<ReviewThreadReference> HumanReviewThreads { get; set; } = [];
    /// <summary>See <see cref="TaskReopened.ReviewReadScope"/>'s own doc — mirrors <see cref="TaskAggregate.ReviewReadScope"/>.</summary>
    public ReviewReadScope? ReviewReadScope { get; set; }

    /// <summary>
    /// The closeout triage report the latest reopen hands its lap (<see cref="TaskReopened.TriageReportPath"/>),
    /// or null when that reopen carried none. Replaced by every reopen, so only the first lap after a driven
    /// task is handed back to automation reads the analysis.
    /// </summary>
    public string? FollowUpTriageReportPath { get; set; }
    /// <summary>
    /// Every piece of non-member feedback held for the owner, in the status the owner and GitHub have
    /// left it — mirrors <see cref="TaskAggregate.NonMemberFeedback"/>. What <c>h9k status</c> lists and
    /// <c>h9k pr feedback</c> resolves a key against.
    /// </summary>
    public List<NonMemberFeedbackItem> NonMemberFeedback { get; set; } = [];
    /// <summary>
    /// Whether any item in <see cref="NonMemberFeedback"/> still waits on the owner, kept as a plain
    /// flag because a stored list cannot be filtered in a query: it is how <c>h9k status</c> finds the
    /// tasks with something to show without loading every task.
    /// </summary>
    public bool HasUndecidedNonMemberFeedback { get; set; }
    public string? FollowUpReason { get; set; }
    public string? FailureReason { get; set; }
    /// <summary>
    /// The run <see cref="Events.TaskFailed"/> named. Kept apart from <see cref="FailureReason"/>,
    /// which survives a retry on purpose (see <c>Apply(TaskRetried)</c>), so a reader can still
    /// tell whether the standing reason belongs to the task's current run or an earlier, retried
    /// one — the daemon's project-home render sweep depends on that distinction for its
    /// Abandoned-with-a-dead-launch escape hatch (adversarial review, backlog 51 cycle 4).
    /// </summary>
    public Guid? FailedRunId { get; set; }
    /// <summary>The failed run's branch while a human-requested retry is pending: the launcher resumes it when it survives (Decisions Log #25).</summary>
    public string? RetryBranch { get; set; }
    /// <summary>See <see cref="TaskAggregate.RetryBranchResumesForeignNode"/>'s own doc.</summary>
    public bool RetryBranchResumesForeignNode { get; set; }
    /// <summary>
    /// True exactly when the claim this view just applied changed this task's holder — a wider
    /// signal than <see cref="RetryBranchResumesForeignNode"/>, which only fires when
    /// <see cref="Queries.ForeignResumeBranchResolver"/> found a branch to resume and is false on
    /// other reachable holder-change paths: a claim whose predecessor's latest run carried the
    /// interactive/deliberate <see cref="Guid.Empty"/> sentinel (an operator's own <c>h9k task drive</c>
    /// or <c>h9k task start</c> claim, never a foreign NODE's own run), and every
    /// <see cref="TaskType.PrReview"/> task, which that resolver refuses unconditionally
    /// (independent pre-PR review, cycle 1, conformance and adversarial lenses). Computed from
    /// <see cref="LastRealHolderNodeId"/> rather than mirroring
    /// <see cref="TaskAggregate.ResumedAfterHolderChange"/> directly: that aggregate field is
    /// deliberately sticky — cleared only by a human's manual reopen or a
    /// <see cref="Events.TaskResolved"/> naming a new pull request, so
    /// <c>CloseoutEngine.TryReplayStackedChildAsync</c> keeps parking a taken-over stacked child
    /// until a human has actually looked — which is the wrong lifetime for a per-run prompt gate
    /// (<c>WorkPromptBuilder.Build</c> is called once per fresh claim; this field answers "did THIS
    /// claim change the holder" and nothing longer).
    /// </summary>
    public bool ClaimedFromDifferentHolder { get; set; }
    /// <summary>
    /// The last real (non-<see cref="Guid.Empty"/>) node id to claim this task — bookkeeping for
    /// <see cref="ClaimedFromDifferentHolder"/> alone, never cleared, so an interactive or
    /// deliberate claim (which always carries the <see cref="Guid.Empty"/> sentinel) neither
    /// updates nor resets it. Not exposed by <c>h9k task show</c>.
    /// </summary>
    public Guid? LastRealHolderNodeId { get; set; }
    /// <summary>
    /// Mirrors <see cref="TaskAggregate.HolderNodeId"/>: the node whose claim holds this task now, null
    /// when none does. <c>h9k task show</c> names it; <see cref="ClaimedByNodeId"/> is not a holder,
    /// since only a grant clears it and an interactive claim sets it to the sentinel.
    /// </summary>
    public Guid? HolderNodeId { get; set; }
    /// <summary>See <see cref="TaskAggregate.HandoffNote"/>'s own doc — mirrored here for <c>h9k task show</c> and the resuming prompt alike.</summary>
    public string? HandoffNote { get; set; }
    /// <summary>See <see cref="TaskAggregate.HandoffNoteAuthorOwnerRootFingerprint"/>'s own doc.</summary>
    public string? HandoffNoteAuthorOwnerRootFingerprint { get; set; }
    /// <summary>See <see cref="TaskAggregate.HandoffNoteAuthorNodeId"/>'s own doc.</summary>
    public Guid? HandoffNoteAuthorNodeId { get; set; }
    /// <summary>See <see cref="TaskAggregate.HandoffNoteAt"/>'s own doc.</summary>
    public DateTimeOffset? HandoffNoteAt { get; set; }
    /// <summary>
    /// The verified sender of the event that wrote <see cref="HandoffNote"/>, read by
    /// <see cref="ReplicatedSender.Of"/>: null when this node wrote it itself, the sending node's id
    /// when replication delivered it, <see cref="Guid.Empty"/> when it was replicated and the sender
    /// was never recorded. A prompt fences the note when this names a node outside the local owner's
    /// fleet. Deliberately not <see cref="HandoffNoteAuthorNodeId"/>, which is a value the author
    /// wrote into the event's own payload.
    /// </summary>
    public Guid? HandoffNoteReceivedFromNodeId { get; set; }
    /// <summary>
    /// Where the sender said the event that wrote <see cref="HandoffNote"/> began
    /// (<see cref="ReplicatedSender.OriginOf"/>): it differs from <see cref="HandoffNoteReceivedFromNodeId"/>
    /// exactly when the note was forwarded. Only ever used to tighten, so a note counts as local only
    /// when the node that delivered it and the node it began on are both in the local fleet.
    /// </summary>
    public Guid? HandoffNoteOriginNodeId { get; set; }
    /// <summary>See <see cref="TaskAggregate.TakenOverFromNodeId"/>'s own doc — mirrored here for <c>h9k task show</c> and <c>h9k status</c> alike.</summary>
    public Guid? TakenOverFromNodeId { get; set; }
    /// <summary>See <see cref="TaskAggregate.TakenOverReason"/>'s own doc.</summary>
    public string? TakenOverReason { get; set; }
    /// <summary>See <see cref="TaskAggregate.TakenOverByOwnerId"/>'s own doc.</summary>
    public Guid? TakenOverByOwnerId { get; set; }
    /// <summary>
    /// The taking member's own cross-node root fingerprint (task 21c8f2f3), mirroring
    /// <see cref="Events.TaskHolderTakenOver.NewHolderOwnerRootFingerprint"/> — what <c>h9k task
    /// show</c>'s own "Taken over" line resolves a label from, since <see cref="TakenOverByOwnerId"/>
    /// is this node's own local Guid and means nothing to a peer that never registered it (Owner
    /// events never replicate). Null on a takeover projected before this field existed, which is
    /// what the line falls back to <see cref="TakenOverByOwnerId"/>'s own short id for.
    /// </summary>
    public string? TakenOverByOwnerRootFingerprint { get; set; }
    /// <summary>See <see cref="TaskAggregate.TakenOverAt"/>'s own doc.</summary>
    public DateTimeOffset? TakenOverAt { get; set; }
    /// <summary>
    /// Every time an operator at a terminal confirmed taking the linked tracker item from the people
    /// who held it, oldest first (<see cref="TrackerAssignmentReassigned"/>), for <c>h9k task show</c>
    /// to name who was replaced. The names are the tracker's own words and are relayed text wherever
    /// they are printed.
    /// </summary>
    public List<TrackerAssignmentReassigned> TrackerReassignments { get; set; } = [];
    /// <summary>
    /// The task's one lesson pick (<see cref="LessonPickRecorded"/>), or null while it has none. The
    /// first record wins, so a replicated duplicate or a racing second writer changes nothing. Every
    /// prompt composition reads it through <c>LessonPromptFeed</c>, which decides whether the set it
    /// names reaches that prompt.
    /// </summary>
    public LessonPickRecorded? LessonPick { get; set; }
    /// <summary>
    /// The task's one note promotion record (<see cref="NotePromotionRecorded"/>), or null while it
    /// has none. The first record wins, so a replicated duplicate or a racing second writer changes
    /// nothing. It holds ids, counts and closed words, never a note's text.
    /// </summary>
    public NotePromotionRecorded? NotePromotion { get; set; }
    /// <summary>
    /// Every note recorded on this task (<see cref="TaskNoteRecorded"/>), oldest first, one entry per
    /// note id. Read by nothing except the prompt read, <c>h9k task notes</c> and the project-home
    /// render sweep: no surface a review session reaches prints it.
    /// </summary>
    public List<TaskNoteEntry> Notes { get; set; } = [];
    /// <summary>See <see cref="TaskAggregate.PendingTakeRequestedByNodeId"/>'s own doc — mirrored for <c>h9k task show</c> and <c>h9k status</c> (idea 202383dc, item 5).</summary>
    public Guid? PendingTakeRequestedByNodeId { get; set; }
    /// <summary>See <see cref="TaskAggregate.PendingTakeRequestedByOwnerId"/>'s own doc.</summary>
    public Guid? PendingTakeRequestedByOwnerId { get; set; }
    /// <summary>See <see cref="TaskAggregate.PendingTakeRequestedByOwnerFingerprint"/>'s own doc.</summary>
    public string? PendingTakeRequestedByOwnerFingerprint { get; set; }
    /// <summary>See <see cref="TaskAggregate.PendingTakeReason"/>'s own doc.</summary>
    public string? PendingTakeReason { get; set; }
    /// <summary>See <see cref="TaskAggregate.PendingTakeRequestedAt"/>'s own doc — h9k task show/status measure the take-timeout from this.</summary>
    public DateTimeOffset? PendingTakeRequestedAt { get; set; }
    /// <summary>See <see cref="TaskAggregate.LastGrantedToOwnerId"/>'s own doc.</summary>
    public Guid? LastGrantedToOwnerId { get; set; }
    /// <summary>
    /// The granted-to member's own cross-node root fingerprint (task 21c8f2f3), mirroring
    /// <see cref="Events.TaskHolderReleased.GrantedToOwnerFingerprint"/> — what <c>h9k task show</c>'s
    /// own "Take granted ... to owner" line resolves a label from. Frozen at the grant, unlike
    /// <see cref="AssignedOwnerFingerprint"/>, which a later assignment or claim can overwrite; null
    /// on a grant projected before this field existed, which is what the line falls back to
    /// <see cref="LastGrantedToOwnerId"/>'s own short id for.
    /// </summary>
    public string? LastGrantedToOwnerFingerprint { get; set; }
    /// <summary>See <see cref="TaskAggregate.LastGrantedAt"/>'s own doc.</summary>
    public DateTimeOffset? LastGrantedAt { get; set; }
    /// <summary>See <see cref="TaskAggregate.LastTakeRefusedRequesterOwnerId"/>'s own doc.</summary>
    public Guid? LastTakeRefusedRequesterOwnerId { get; set; }
    /// <summary>See <see cref="TaskAggregate.LastTakeRefusedReason"/>'s own doc.</summary>
    public string? LastTakeRefusedReason { get; set; }
    /// <summary>See <see cref="TaskAggregate.LastTakeRefusedAt"/>'s own doc.</summary>
    public DateTimeOffset? LastTakeRefusedAt { get; set; }
    /// <summary>
    /// The branch this node most recently force-with-lease pushed for this task — the durable
    /// record <c>ForceWithLeasePusher</c> checks before refusing a push whose reflog was wiped by
    /// an unrelated session's history surgery in the shared repository (origin incident, 2026-09-15;
    /// see <see cref="Events.TaskBranchPushed"/>'s own doc). Null before this task's first push.
    /// </summary>
    public string? LastPushedBranch { get; set; }
    /// <summary>See <see cref="LastPushedBranch"/> — the commit that push landed at.</summary>
    public string? LastPushedBranchTip { get; set; }
    public string? RetryReason { get; set; }
    /// <summary>
    /// The verified sender of the <see cref="Events.TaskRetried"/> or <see cref="Events.TaskHandedBack"/>
    /// that wrote <see cref="RetryReason"/>, with the same three answers as
    /// <see cref="HandoffNoteReceivedFromNodeId"/> (null native, a node id, or <see cref="Guid.Empty"/>
    /// for a replicated event whose sender was never recorded). Deliberately not the event's own
    /// <c>RetriedByOwnerId</c> or <c>HandedBackByOwnerId</c>, which the author wrote themselves.
    /// </summary>
    public Guid? RetryReceivedFromNodeId { get; set; }
    /// <summary>See <see cref="HandoffNoteOriginNodeId"/>: the same reading for the event that wrote <see cref="RetryReason"/>.</summary>
    public Guid? RetryOriginNodeId { get; set; }
    /// <summary>
    /// Whether <see cref="RetryReason"/> was last set by <see cref="Events.TaskHandedBack"/>
    /// rather than <see cref="Events.TaskRetried"/> — the two share the field (both resume the
    /// same branch, WorkPromptBuilder wants the same causeless "why this resumes" text either
    /// way), but <c>h9k task show</c>'s fixed "Retried" row label must not attribute a
    /// never-failed handback to a retry that never happened (conformance review, cycle 4). Pure
    /// provenance of the text: unlike <see cref="ResumesFromHandback"/>, a requeue does not touch
    /// this — nothing re-sets <see cref="RetryReason"/> when a requeue happens, so nothing should
    /// re-label it either (conformance review, cycle 7, following cycle 6's finding: clearing
    /// this on <see cref="Events.TaskRequeued"/> fixed the prompt consumer below by breaking this
    /// one, mislabeling a handback's own text as "Retried" the moment its next headless attempt
    /// requeues).
    /// </summary>
    public bool RetryReasonIsHandback { get; set; }
    /// <summary>
    /// Whether <see cref="RetryReason"/> is still this task's live, unconsumed instruction —
    /// the discriminator a prompt has to ask before treating it as "what to prioritize for this
    /// run" rather than a stale note from an attempt that already finished.
    /// <see cref="RetryBranch"/> cannot answer this alone: it is null both when nothing is
    /// pending (an ended task's three exits clear it, same as this field) and when a retry was
    /// recorded with no branch to resume (the failure predated any run record) — two states this
    /// field tells apart by tracking "is a retry or handback pending" directly instead of
    /// piggybacking on whether a branch happened to survive. Set alongside
    /// <see cref="RetryReason"/> by <see cref="Events.TaskRetried"/> and
    /// <see cref="Events.TaskHandedBack"/>; cleared alongside <see cref="RetryBranch"/> by
    /// <see cref="Events.TaskCompleted"/>, <see cref="Events.TaskResolved"/> and
    /// <see cref="Events.TaskAbandoned"/> — an ended task has no retry pending, the same
    /// reasoning those handlers already give for <see cref="RetryBranch"/>. Left untouched by
    /// <see cref="Events.TaskRequeued"/> and <see cref="Events.TaskReopened"/> for the identical
    /// reason <see cref="RetryReasonIsHandback"/> survives them: neither event rewrites whether
    /// the standing reason is still pending.
    /// </summary>
    public bool RetryPending { get; set; }
    /// <summary>
    /// Whether the run about to claim this task next is resuming directly from a still-unbroken
    /// human handback — an observed fact <c>WorkPromptBuilder</c> states plainly, rather than the
    /// causeless "a previous attempt worked here" wording it falls back to otherwise (adversarial
    /// review, cycle 1). Answers a different question than <see cref="RetryReasonIsHandback"/>'s
    /// "which event last set the label text": this one is severed by <see cref="Events.TaskRequeued"/>
    /// (adversarial review, cycle 6) because a headless run claimed after a handback can itself
    /// die and requeue, and the abandoned, ungated work that run's own attempt left behind is not
    /// a human's finished work — while the label above must survive that same requeue so
    /// <c>h9k task show</c> still calls the text what it is.
    /// </summary>
    public bool ResumesFromHandback { get; set; }
    /// <summary>The human's attestation that the objective was met despite the run failure (Decisions Log #27); shown by h9k task show.</summary>
    public string? ResolvedReason { get; set; }
    /// <summary>
    /// The run <see cref="Events.TaskResolved"/> attested for. Kept apart from
    /// <see cref="ResolvedReason"/>, which survives a reopen on purpose (see
    /// <c>Apply(TaskReopened)</c>), so a reader can still tell whether the standing reason
    /// belongs to the task's current run or an earlier, superseded one — the same distinction
    /// <see cref="FailedRunId"/> gives <see cref="FailureReason"/>, and for the same consumer:
    /// the daemon's project-home render sweep's Done-archiving check.
    /// </summary>
    public Guid? ResolvedRunId { get; set; }
    /// <summary>The human's walk-away note; kept apart from FailureReason so the run's observed failure stays visible beside it.</summary>
    public string? AbandonedReason { get; set; }
    public DateTimeOffset AddedAt { get; set; }
    public Guid AddedByOwnerId { get; set; }
    /// <summary>The idea this draft was promoted from; null when the task was written directly (Decisions Log #35).</summary>
    public Guid? SourceIdeaId { get; set; }
    /// <summary>The epic this task belongs to, or null when ungrouped (Decisions Log #100).</summary>
    public Guid? EpicId { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.ReviewLapOpen"/> — a human reviewer's own lap is open on this pr-review task right now (Decisions Log #149).</summary>
    public bool ReviewLapOpen { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.ReviewLapRunId"/> — the run the lap rides on, and the run its verdict appends <c>PrReviewDelivered</c> to.</summary>
    public Guid? ReviewLapRunId { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.ReviewLapWorktreePath"/> — null when <c>--no-worktree</c> skipped the checkout.</summary>
    public string? ReviewLapWorktreePath { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.ReviewerVerdict"/> — the verdict the reviewer submitted to GitHub, Unknown until one is.</summary>
    public ReviewerVerdict ReviewerVerdict { get; set; } = ReviewerVerdict.Unknown;
    /// <summary>The note that went out as the GitHub review's body, kept so <c>h9k task show</c> can say what was actually posted; null until a verdict lands.</summary>
    public string? ReviewerVerdictNote { get; set; }
    /// <summary>The pull request head the review was submitted against, read live at post time: the tree GitHub attached the verdict to, which is not necessarily the one the reviewer read — a push landing mid-lap moves it — and which can have moved again since.</summary>
    public string? ReviewerVerdictHeadSha { get; set; }
    /// <summary>What GitHub answered with when the review was submitted; null when the post succeeded carrying no URL to record.</summary>
    public string? ReviewerVerdictReviewUrl { get; set; }
    /// <summary>The line comments posted with a changes-requested review, verbatim; empty for an approval.</summary>
    public List<string> ReviewerVerdictFindings { get; set; } = [];
    /// <summary>Mirrors <see cref="TaskAggregate.PrReviewFollowThroughOpen"/> — the posted review is still being followed through (task: a pr-review task stays open while the pull request's review threads are unresolved).</summary>
    public bool PrReviewFollowThroughOpen { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.PrReviewFollowThroughPullRequestUrl"/> — the pull request the follow-through watches.</summary>
    public string? PrReviewFollowThroughPullRequestUrl { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.PrReviewReviewerLogin"/> — the login whose threads are being watched, as the last poll read it back from gh; null before the first poll.</summary>
    public string? PrReviewReviewerLogin { get; set; }
    /// <summary>How many of the reviewer's own threads the last poll found unresolved.</summary>
    public int PrReviewOpenThreadCount { get; set; }
    /// <summary>How many of the reviewer's own threads the last poll found in total, resolved ones included.</summary>
    public int PrReviewThreadCount { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.PrReviewReReviewRequested"/> — a re-review is outstanding for the reviewer.</summary>
    public bool PrReviewReReviewRequested { get; set; }
    /// <summary>Whether any poll has looked at the watched pull request yet — what tells "no threads outstanding" from "not looked at yet".</summary>
    public bool PrReviewFollowThroughObserved { get; set; }
    /// <summary>When the last follow-through poll looked, or null before the first one did.</summary>
    public DateTimeOffset? PrReviewObservedAt { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.PrReviewAuthorActivitySummary"/> — what the author did, or null while they have said nothing.</summary>
    public string? PrReviewAuthorActivitySummary { get; set; }
    /// <summary>The registered interactive session the most recent author-response line was addressed to, or null when none was registered against the review's run.</summary>
    public string? PrReviewAuthorActivitySessionAddress { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.LatestMentionCommentId"/> — the most recent GitHub comment id that mentioned the install's login, or null when none has ever been observed.</summary>
    public string? LatestMentionCommentId { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.LatestMentionAuthorLogin"/> — who wrote the mentioning comment.</summary>
    public string? LatestMentionAuthorLogin { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.LatestMentionTaggedLogin"/> — the login the comment tagged; null when an older node recorded it.</summary>
    public string? LatestMentionTaggedLogin { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.LatestMentionBody"/> — the mentioning comment's own text, verbatim.</summary>
    public string? LatestMentionBody { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.LatestMentionUrl"/> — where the mentioning comment lives on GitHub.</summary>
    public string? LatestMentionUrl { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.LatestMentionCreatedAt"/> — GitHub's own timestamp for the mentioning comment.</summary>
    public DateTimeOffset? LatestMentionCreatedAt { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.LatestMentionCommentDatabaseId"/> — the numeric REST id, set only for an inline review-comment-thread reply.</summary>
    public long? LatestMentionCommentDatabaseId { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.AnswersMentionOnly"/> ; the task answers one comment on the owner's own pull request and never runs the two-lens review.</summary>
    public bool AnswersMentionOnly { get; set; }
    /// <summary>Mirrors <see cref="TaskAggregate.PendingMentionFollowUpAfterPreflight"/> — see its own doc.</summary>
    public bool PendingMentionFollowUpAfterPreflight { get; set; }
}

public sealed partial class TaskDetailsProjection : SingleStreamProjection<TaskDetails, Guid>
{
    public TaskDetails Create(IEvent<TaskAdded> @event) => new()
    {
        Id = @event.Data.Id,
        ProjectId = @event.Data.ProjectId,
        Objective = @event.Data.Objective,
        AcceptanceCriteria = [.. @event.Data.AcceptanceCriteria],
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
        AgentContext = @event.Data.AgentContext,
        Constraints = @event.Data.Constraints,
        SpikeKind = @event.Data.SpikeKind ?? SpikeKind.Unknown,
        ExitCriterion = @event.Data.ExitCriterion,
        ExternalReference = @event.Data.ExternalReference?.ToString(),
        SecondaryExternalReference = @event.Data.SecondaryExternalReference?.ToString(),
        Model = @event.Data.Model ?? AgentModel.Unknown,
        AddedAt = @event.Data.AddedAt,
        AddedByOwnerId = @event.Data.AddedByOwnerId,
        SourceIdeaId = @event.Data.SourceIdeaId,
        EpicId = @event.Data.EpicId,
        ReviewStageComposition = @event.Data.ReviewStageComposition,
        PreApproval = @event.Data.EffectivePreApproval,
        PreApproved = @event.Data.EffectivePreApproval.LegacyPreApproved,
        Origin = @event.Data.Origin,
        Scope = @event.Data.InitialScope ?? ReplicationScope.Team,
        HumanGate = @event.Data.HumanGate,
        EvolvedFromTaskId = @event.Data.EvolvedFromTaskId,
    };

    /// <summary>
    /// Only reached when a document for this stream already exists by the time the add event is
    /// processed — never true in normal causal order, since <see cref="Create"/> above always
    /// claims this event first. It happens when a scope-widening event for this same task is
    /// received and applied before the true origin's own history catches up (idea 8c5993c5,
    /// independent pre-PR review, cycle 11, conformance, high): the out-of-order event still
    /// materializes a document (Marten always starts one, even with no matching Create), and this
    /// event then finds it already there. Repopulates every field the add is authoritative for
    /// exactly as <see cref="Create"/> would, and raises rather than sets <see cref="TaskDetails.Scope"/>
    /// so the earlier-processed widen is never narrowed back down.
    /// </summary>
    public void Apply(IEvent<TaskAdded> @event, TaskDetails view)
    {
        view.Id = @event.Data.Id;
        view.ProjectId = @event.Data.ProjectId;
        view.Objective = @event.Data.Objective;
        view.AcceptanceCriteria = [.. @event.Data.AcceptanceCriteria];
        view.Type = @event.Data.Type;
        view.State = @event.Data.StartsAsDraft ? TaskState.Draft : TaskState.Queued;
        view.AssignedOwnerId = @event.Data.StartsAsDraft ? null : @event.Data.AddedByOwnerId;
        view.AssigneeOwnerId = @event.Data.StartsAsDraft ? null : @event.Data.AddedByOwnerId;
        view.AssignedAt = @event.Data.StartsAsDraft ? null : @event.Data.AddedAt;
        view.BlockedBy = [.. @event.Data.BlockedBy ?? []];
        view.StackedOnTaskId = @event.Data.StackedOnTaskId;
        view.StackedOnPullRequestNumber = @event.Data.StackedOnPullRequestNumber;
        view.AgentContext = @event.Data.AgentContext;
        view.Constraints = @event.Data.Constraints;
        view.SpikeKind = @event.Data.SpikeKind ?? SpikeKind.Unknown;
        view.ExitCriterion = @event.Data.ExitCriterion;
        view.ExternalReference = @event.Data.ExternalReference?.ToString();
        view.SecondaryExternalReference = @event.Data.SecondaryExternalReference?.ToString();
        view.Model = @event.Data.Model ?? AgentModel.Unknown;
        view.AddedAt = @event.Data.AddedAt;
        view.AddedByOwnerId = @event.Data.AddedByOwnerId;
        view.SourceIdeaId = @event.Data.SourceIdeaId;
        view.EpicId = @event.Data.EpicId;
        view.ReviewStageComposition = @event.Data.ReviewStageComposition;
        view.PreApproval = @event.Data.EffectivePreApproval;
        view.PreApproved = @event.Data.EffectivePreApproval.LegacyPreApproved;
        view.Origin = @event.Data.Origin;
        view.RaiseScope(@event.Data.InitialScope ?? ReplicationScope.Team);
    }

    public void Apply(IEvent<TaskPublished> @event, TaskDetails view)
    {
        view.State = TaskState.Published;
        view.LatestPublishByPlan = @event.Data.ByPlan;
        // Set unconditionally, not just when true: a task republished WITH tracking after an
        // earlier --untracked publish (unassign -> draft -> revise -> publish, or a fresh
        // --no-existing-item publish) must stop rendering the stale attestation from the first
        // one (adversarial review, backlog: a task can be published deliberately untracked).
        view.UntrackedAttested = @event.Data.UntrackedAttested;
        view.UntrackedAttestedAt = @event.Data.UntrackedAttested ? @event.Data.PublishedAt : null;
        view.UntrackedAttestedByOwnerId = @event.Data.UntrackedAttested ? @event.Data.PublishedByOwnerId : null;
        view.PreApproval = @event.Data.EffectivePreApproval;
        view.PreApproved = @event.Data.EffectivePreApproval.LegacyPreApproved;
        // Set unconditionally for the reason the untracked attestation above is: a task republished after a
        // skipped publish must stop rendering the first publish's reason.
        view.ChallengeSkipReason = @event.Data.ChallengeSkipReason;
        view.ChallengeSkippedAt = @event.Data.ChallengeSkipReason is null
            ? null
            : @event.Data.PublishedAt;
        view.ChallengeSkippedByOwnerId = @event.Data.ChallengeSkipReason is null
            ? null
            : @event.Data.PublishedByOwnerId;
        if (@event.Data.CloseLinkedIssue.HasValue)
        {
            view.CloseLinkedIssue = @event.Data.CloseLinkedIssue.Value;
        }

        // idea 8c5993c5: publishing always sets team, unconditionally — see TaskAggregate.Apply(TaskPublished)'s own doc.
        view.Scope = ReplicationScope.Team;
    }

    public void Apply(IEvent<TaskPreApprovedSet> @event, TaskDetails view)
    {
        view.PreApproval = @event.Data.EffectivePreApproval;
        view.PreApproved = @event.Data.EffectivePreApproval.LegacyPreApproved;
    }

    /// <summary>Historical replay only — see <see cref="TaskAggregate.Apply(TaskPrivacySet)"/>'s own doc.</summary>
    public void Apply(IEvent<TaskPrivacySet> @event, TaskDetails view) =>
        view.Scope = @event.Data.IsPrivate ? ReplicationScope.Private : ReplicationScope.Team;

    public void Apply(IEvent<TaskScopeSet> @event, TaskDetails view) => view.Scope = @event.Data.Scope;

    // Absent means "left alone": a revision that reworded the objective must not also claim
    // the criteria were retyped identically.
    public void Apply(IEvent<TaskRevised> @event, TaskDetails view)
    {
        if (@event.Data.ChangesWhatChallengeReads())
        {
            // The same awaited-session rule as TaskAggregate.Apply(TaskRevised): see DraftSessionOutcomeRule.AwaitedSession.
            Guid? awaitedChallenge = DraftSessionOutcomeRule.AwaitedSession(
                view.RunningChallengeSessionId, view.LatestChallengeOutcome?.SessionId,
                view.LatestChallengeOutcome?.Failure == ChallengeFailureReason.DispatchExpired);
            Guid? awaitedRefinement = DraftSessionOutcomeRule.AwaitedSession(
                view.RunningRefinementSessionId, view.LatestRefinementOutcome?.SessionId,
                view.LatestRefinementOutcome?.Failure == RefinementFailureReason.DispatchExpired);
            view.RevisedSinceChallengeVerdict |= view.LatestChallengeVerdict is not null;
            view.RevisedWhileChallengeRan |= awaitedChallenge is not null;

            if (@event.Data.RefinementSessionId is null || @event.Data.RefinementSessionId != awaitedRefinement)
            {
                view.RevisedWhileRefinementRan |= awaitedRefinement is not null;
                view.RevisedSinceLastDraftSession = true;
            }
        }

        if (@event.Data.Objective.HasValue)
        {
            view.Objective = @event.Data.Objective.Value ?? string.Empty;
        }

        if (@event.Data.AcceptanceCriteria.HasValue)
        {
            view.AcceptanceCriteria = [.. @event.Data.AcceptanceCriteria.Value ?? []];
        }

        if (@event.Data.AgentContext.HasValue)
        {
            view.AgentContext = @event.Data.AgentContext.Value;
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
        // names, for the reason TaskAggregate.Apply(TaskRevised) gives: those facts describe a
        // different pull request.
        if (@event.Data.StackedOnPullRequestNumber.HasValue)
        {
            view.StackedOnPullRequestNumber = @event.Data.StackedOnPullRequestNumber.Value;
            view.RemoteStackedParentState = RemoteParentState.Unknown;
            view.RemoteStackedParentHeadBranch = string.Empty;
            view.RemoteStackedParentHeadCommit = string.Empty;
            view.RemoteStackedParentBaseBranch = string.Empty;
            view.RemoteStackedParentUrl = string.Empty;
            view.RemoteStackedParentWorkItem = null;
            view.RemoteStackedParentObservedAt = null;
            view.RemoteStackedParentDetail = null;
            view.RemoteStackedParentHoldReason = null;
        }

        if (@event.Data.Type.HasValue)
        {
            view.Type = @event.Data.Type.Value ?? TaskType.Unknown;
        }

        if (@event.Data.Model.HasValue)
        {
            view.Model = @event.Data.Model.Value ?? AgentModel.Unknown;
        }

        if (@event.Data.Effort.HasValue)
        {
            view.Effort = @event.Data.Effort.Value ?? AgentEffort.Unknown;
        }

        if (@event.Data.EpicId.HasValue)
        {
            view.EpicId = @event.Data.EpicId.Value;
        }

        if (@event.Data.ReviewStageComposition.HasValue)
        {
            view.ReviewStageComposition = @event.Data.ReviewStageComposition.Value;
        }

        if (@event.Data.HumanGate.HasValue)
        {
            view.HumanGate = @event.Data.HumanGate.Value;
        }

        if (@event.Data.FeedbackStep.HasValue)
        {
            view.FeedbackStepOverride = @event.Data.FeedbackStep.Value;
        }

        if (@event.Data.CloseLinkedIssue.HasValue)
        {
            view.CloseLinkedIssue = @event.Data.CloseLinkedIssue.Value;
        }

        if (@event.Data.SpikeKind.HasValue)
        {
            view.SpikeKind = @event.Data.SpikeKind.Value ?? SpikeKind.Unknown;
        }

        if (@event.Data.ExitCriterion.HasValue)
        {
            view.ExitCriterion = @event.Data.ExitCriterion.Value;
        }

        if (@event.Data.Constraints.HasValue)
        {
            view.Constraints = @event.Data.Constraints.Value;
        }

        // Mirrors TaskAggregate.Apply(TaskRevised): the third clearing act alongside
        // Apply(IEvent<TaskHandedBack>) and a default Apply(IEvent<TaskRequeued>) above.
        if (@event.Data.ClearInteractiveMode)
        {
            view.InteractiveModeEnabled = false;
        }

        view.Revisions++;
    }

    public void Apply(IEvent<TaskSessionCapOverridden> @event, TaskDetails view) => view.SessionCap = @event.Data.SessionCap;

    // State-agnostic, unlike Apply(IEvent<TaskRevised>): each cap is independent, so a call
    // naming only one leaves the other three untouched (absent means "leave alone").
    public void Apply(IEvent<TaskReviewCapsOverridden> @event, TaskDetails view)
    {
        if (@event.Data.MaxComplianceReviewCycles.HasValue)
        {
            view.MaxComplianceReviewCycles = @event.Data.MaxComplianceReviewCycles.Value;
        }

        if (@event.Data.MaxAdversarialReviewCycles.HasValue)
        {
            view.MaxAdversarialReviewCycles = @event.Data.MaxAdversarialReviewCycles.Value;
        }

        if (@event.Data.MaxFinalFullPassRounds.HasValue)
        {
            view.MaxFinalFullPassRounds = @event.Data.MaxFinalFullPassRounds.Value;
        }

        if (@event.Data.LifetimeReviewCycleBudget.HasValue)
        {
            view.LifetimeReviewCycleBudget = @event.Data.LifetimeReviewCycleBudget.Value;
        }
    }

    public void Apply(IEvent<TaskReturnedToDraft> @event, TaskDetails view) => view.State = TaskState.Draft;

    public void Apply(IEvent<TaskAssigned> @event, TaskDetails view)
    {
        view.AssignedOwnerId = @event.Data.AssignedOwnerId;
        view.AssignedOwnerFingerprint = @event.Data.AssignedOwnerRootFingerprint;
        view.AssigneeOwnerId = @event.Data.AssignedOwnerId;
        view.AssigneeOwnerFingerprint = @event.Data.AssignedOwnerRootFingerprint;
        if (@event.Data.PlacedOnNodeId.HasValue)
        {
            view.PlacedOnNodeId = @event.Data.PlacedOnNodeId.Value;
        }

        view.AssignedAt = @event.Data.AssignedAt;
        view.UnmetDependencies = [.. @event.Data.UnmetDependencies];
        view.DeadDependencies = [];
        view.DeadDependencyReasons = [];
        view.DependencyFailureReason = null;
        // Both halves of the hold, exactly as TaskAggregate.Apply(TaskAssigned) asks them — and
        // the remote observation is deliberately left standing while the dependency bookkeeping
        // above is reset, for the reason that method's own comment gives.
        view.FeedbackStepHeld = false;
        if (view.UnmetDependencies.Count == 0 && !AwaitsRemoteStackedParent(view))
        {
            ReleaseOrHold(view, @event.Data.HoldForFeedbackStep);
        }
        else
        {
            view.State = TaskState.Blocked;
        }
    }

    /// <summary>The twin of <see cref="TaskAggregate"/>'s own release-or-hold, asked at the same three doors.</summary>
    private static void ReleaseOrHold(TaskDetails view, bool holdForFeedbackStep)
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
    public void Apply(IEvent<TaskAssigneeSet> @event, TaskDetails view)
    {
        if (view.AssignedOwnerId is not null)
        {
            return;
        }

        view.AssigneeOwnerId = @event.Data.AssigneeOwnerId;
        view.AssigneeOwnerFingerprint = @event.Data.AssigneeOwnerRootFingerprint;
    }

    /// <summary>Mirrors <see cref="TaskAggregate.Apply(Events.TaskAssigneeCleared)"/>, including its guard.</summary>
    public void Apply(IEvent<TaskAssigneeCleared> @event, TaskDetails view)
    {
        if (view.AssignedOwnerId is not null)
        {
            return;
        }

        view.AssigneeOwnerId = null;
        view.AssigneeOwnerFingerprint = null;
    }

    /// <summary>Mirrors <see cref="TaskAggregate.Apply(Events.TaskPlacementChanged)"/> — see its own doc.</summary>
    public void Apply(IEvent<TaskPlacementChanged> @event, TaskDetails view) =>
        view.PlacedOnNodeId = @event.Data.PlacedOnNodeId;

    public void Apply(IEvent<TaskUnassigned> @event, TaskDetails view)
    {
        view.AssignedOwnerId = null;
        view.AssignedOwnerFingerprint = null;
        // A dequeue, a release and a park stop the go but keep the hold; an event with no marker clears it.
        if (!@event.Data.KeepsAssignee)
        {
            view.AssigneeOwnerId = null;
            view.AssigneeOwnerFingerprint = null;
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
    // unconditionally on Published rather than deriving Queued/Blocked — mirrors
    // TaskAggregate.Apply(TaskInteractiveClaimUnassigned)'s own reasoning.
    public void Apply(IEvent<TaskInteractiveClaimUnassigned> @event, TaskDetails view)
    {
        view.ClaimedByNodeId = null;
        view.CurrentRunId = null;
        EndAnyOpenReviewLap(view);
        view.ResumesFromHandback = false;
        view.DependencyOverrideAcknowledged = false;
        view.DependencyOverrideCarriedForward = false;

        view.AssignedOwnerId = null;
        view.AssignedOwnerFingerprint = null;
        // A dequeue, a release and a park stop the go but keep the hold; an event with no marker clears it.
        if (!@event.Data.KeepsAssignee)
        {
            view.AssigneeOwnerId = null;
            view.AssigneeOwnerFingerprint = null;
        }
        view.PlacedOnNodeId = null;
        view.AssignedAt = null;
        view.UnmetDependencies = [];
        view.DeadDependencies = [];
        view.DeadDependencyReasons = [];
        view.DependencyFailureReason = null;
        view.State = TaskState.Published;

        if (@event.Data.ClearInteractiveMode)
        {
            view.InteractiveModeEnabled = false;
        }
    }

    // The identical union Apply(IEvent<TaskUnassigned>) above gives, plus the claim-clearing half
    // Apply(IEvent<TaskInteractiveClaimUnassigned>) also gives — mirrors
    // TaskAggregate.Apply(PrReviewPreflightParked) and TaskListItem.Apply(IEvent<PrReviewPreflightParked>),
    // both of which already land unconditionally on Published. Without this, an unsafe or unreadable
    // park left this view still reporting the task's old ClaimedByNodeId, CurrentRunId and
    // AssignedOwnerId as live: h9k task show and the project-home board both read this projection, not
    // the aggregate, so both kept showing a claim that no longer exists until some unrelated later
    // event happened to overwrite those fields (independent pre-PR review, cycle 3, conformance lens).
    public void Apply(IEvent<PrReviewPreflightParked> @event, TaskDetails view)
    {
        view.ClaimedByNodeId = null;
        view.CurrentRunId = null;
        EndAnyOpenReviewLap(view);

        view.AssignedOwnerId = null;
        view.AssignedOwnerFingerprint = null;
        // A dequeue, a release and a park stop the go but keep the hold; an event with no marker clears it.
        if (!@event.Data.KeepsAssignee)
        {
            view.AssigneeOwnerId = null;
            view.AssigneeOwnerFingerprint = null;
        }
        view.PlacedOnNodeId = null;
        view.AssignedAt = null;
        view.UnmetDependencies = [];
        view.DeadDependencies = [];
        view.DeadDependencyReasons = [];
        view.DependencyFailureReason = null;
        view.State = TaskState.Published;

        // Mirrors TaskAggregate.Apply(PrReviewPreflightParked) — see its own doc: RunLauncher reads
        // this field off THIS projection, not the aggregate, to decide whether the next claim
        // answers a mention follow-up or runs an ordinary full review.
        view.PendingMentionFollowUpAfterPreflight = @event.Data.IsMentionFollowUp;
    }

    // Dependency bookkeeping only means anything while the task is Blocked, and the decider
    // only ever emits these three events from that state. Anything else on the stream is a lost
    // race — a human unassigned or abandoned the task between a resolver's read and its append
    // — and a lost race replays as a no-op rather than smearing dependency state across a
    // lifecycle that has already moved on.
    public void Apply(IEvent<TaskDependencyCompleted> @event, TaskDetails view)
    {
        if (view.State != TaskState.Blocked)
        {
            return;
        }

        // Only the blocker that closed out is removed, the way the aggregate removes it, rather than the set replaced with the
        // snapshot the event carries: a task held for its feedback step stays Blocked with nothing left to wait for, so a late
        // completion that was decided before a sibling finished would otherwise put that sibling back.
        view.UnmetDependencies.Remove(@event.Data.DependencyId);
        if (view.DeadDependencies.Remove(@event.Data.DependencyId))
        {
            // The blocker that died was retried and finished after all, so what it said stops
            // counting. Closeout carries no surviving reason on the event, so the display falls
            // back to the newest death this task still records — the same records the aggregate
            // falls back to, so the two never replay to different advice.
            view.DeadDependencyReasons.Remove(@event.Data.DependencyId);
            view.DependencyFailureReason = SurvivingReason(view);
        }

        if (view.UnmetDependencies.Count == 0 && !AwaitsRemoteStackedParent(view))
        {
            ReleaseOrHold(view, @event.Data.HoldForFeedbackStep);
        }
    }

    /// <summary>
    /// The mirror of <see cref="TaskAggregate.AwaitsRemoteStackedParent"/>, asked at every one of
    /// this view's three Blocked -> Queued doors — and, at the observation door, in the
    /// Queued -> Blocked direction too — so the projection and the aggregate can never disagree
    /// about whether a stacked child is free to dispatch.
    /// </summary>
    private static bool AwaitsRemoteStackedParent(TaskDetails view) =>
        view.StackedOnPullRequestNumber is > 0 && !view.RemoteStackedParentState.ReleasesChild;

    /// <summary>
    /// One look at the pull request this task is stacked on (task: a stacked child can stand on a
    /// pull request another install owns) — the projection twin of
    /// <see cref="TaskAggregate.Apply(Events.RemoteStackedParentObserved)"/>, down to dropping an
    /// observation of a pull request this task no longer declares.
    /// </summary>
    public void Apply(IEvent<RemoteStackedParentObserved> @event, TaskDetails view)
    {
        if (view.StackedOnPullRequestNumber != @event.Data.PullRequestNumber)
        {
            return;
        }

        view.RemoteStackedParentState = @event.Data.State;
        view.RemoteStackedParentHeadBranch = @event.Data.HeadBranch;
        view.RemoteStackedParentHeadCommit = @event.Data.HeadCommit;
        view.RemoteStackedParentBaseBranch = @event.Data.BaseBranch;
        view.RemoteStackedParentUrl = @event.Data.Url;
        view.RemoteStackedParentWorkItem = @event.Data.LinkedWorkItem?.ToString();
        view.RemoteStackedParentObservedAt = @event.Data.ObservedAt;
        view.RemoteStackedParentDetail = @event.Data.Detail;
        view.RemoteStackedParentHoldReason = RemoteStackedParentHold.ReasonFor(
            @event.Data.State, @event.Data.PullRequestNumber);

        // Both halves of the one door that swings both ways, exactly as the aggregate's own
        // Apply(RemoteStackedParentObserved) swings it and for the reason spelled out there: a
        // Queued child has no live run, so the release has not been spent — and taking it back is a
        // run that never lands on the project's base carrying none of its parent's work.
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

    /// <summary>The twin of <see cref="TaskAggregate.Apply(FeedbackStepStarted)"/>.</summary>
    public void Apply(IEvent<FeedbackStepStarted> @event, TaskDetails view)
    {
        view.FeedbackStepBegun = true;
        view.FeedbackStepRunning = true;
        view.FeedbackStep = @event.Data;
        view.FeedbackStepResult = null;
        view.FeedbackStepPlanId = null;
        view.RunningFeedbackCheckSessionId = null;
    }

    public void Apply(IEvent<FeedbackCheckDispatched> @event, TaskDetails view)
    {
        view.RunningFeedbackCheckSessionId = @event.Data.SessionId;
        view.LatestFeedbackCheckDispatch = @event.Data;
    }

    public void Apply(IEvent<FeedbackCheckRecorded> @event, TaskDetails view)
    {
        if (@event.Data.SessionId is { } recorded && view.RunningFeedbackCheckSessionId is { } running && recorded != running)
        {
            return;
        }

        // A session ends once: see TaskAggregate.Apply(FeedbackCheckRecorded).
        if (@event.Data.SessionId is { } again && view.LatestFeedbackCheck?.SessionId == again)
        {
            return;
        }

        view.RunningFeedbackCheckSessionId = null;
        view.LatestFeedbackCheck = @event.Data;
    }

    public void Apply(IEvent<FeedbackStepRefinementBegun> @event, TaskDetails view) =>
        view.FeedbackStepPlanId = @event.Data.PlanId;

    public void Apply(IEvent<FeedbackStepOutcomeRecorded> @event, TaskDetails view)
    {
        view.FeedbackStepBegun = true;
        view.FeedbackStepRunning = false;
        view.FeedbackStepResult = @event.Data;
        view.RunningFeedbackCheckSessionId = null;
        bool wasHeld = view.FeedbackStepHeld;
        view.FeedbackStepHeld = false;
        if (wasHeld && view.State == TaskState.Blocked
            && view.UnmetDependencies.Count == 0 && !AwaitsRemoteStackedParent(view))
        {
            view.State = TaskState.Queued;
        }
    }

    // The projection twin of TaskAggregate.Apply(TaskBranchPushed) — overwritten on every push,
    // never accumulated, since only the most recent tip is ever relevant to the guard.
    public void Apply(IEvent<TaskBranchPushed> @event, TaskDetails view)
    {
        view.LastPushedBranch = @event.Data.Branch;
        view.LastPushedBranchTip = @event.Data.Tip;
    }

    // The task stays Blocked; the recorded reason is what makes h9k status read it as
    // NeedsHuman — the same shape the closeout park uses (log #22), for the same reason.
    public void Apply(IEvent<TaskDependencyFailed> @event, TaskDetails view)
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

    // The mirror of the hold (Decisions Log #61): the blocker can reach closeout again, so the
    // recorded death stops counting and h9k task show goes back to the ordinary waiting-on
    // display. Removing nothing means a Completed or an Unassign already cleared it, and that
    // lost race is a no-op rather than a reason wiped off a task that still has a dead blocker.
    public void Apply(IEvent<TaskDependencyRecovered> @event, TaskDetails view)
    {
        if (view.State != TaskState.Blocked || !view.DeadDependencies.Remove(@event.Data.DependencyId))
        {
            return;
        }

        view.DeadDependencyReasons.Remove(@event.Data.DependencyId);
        view.DependencyFailureReason = SurvivingReason(view);
    }

    /// <summary>
    /// What the human is left reading once a blocker stops counting: the newest death this view
    /// still records, and null when none is left. Derived from the records rather than from a
    /// reason carried on the event, because a pass computes its snapshot from the world it read
    /// and cannot see a death appended concurrently.
    /// </summary>
    private static string? SurvivingReason(TaskDetails view) =>
        view.DeadDependencies.Count == 0
            ? null
            : view.DeadDependencyReasons.GetValueOrDefault(view.DeadDependencies[^1]);

    public void Apply(IEvent<TaskClaimed> @event, TaskDetails view)
    {
        view.LeaseGeneration = @event.Data.LeaseGeneration;
        ClearLaunchNetworkRetry(view);
        view.ClaimedByNodeId = @event.Data.NodeId;
        if (@event.Data.NodeId != Guid.Empty)
        {
            view.HolderNodeId = @event.Data.NodeId;
        }

        view.ClaimedByOwnerRootFingerprint = @event.Data.OwnerRootFingerprint;
        view.ClaimedAt = @event.Data.ClaimedAt;
        view.CurrentRunId = @event.Data.RunId;
        view.RunIds.Add(@event.Data.RunId);
        view.DependencyOverrideAcknowledged = @event.Data.DependencyOverrideAcknowledged;
        view.DependencyOverrideCarriedForward = @event.Data.DependencyOverrideCarriedForward;
        if (@event.Data.InteractiveMode)
        {
            view.InteractiveModeEnabled = true;
        }

        if (@event.Data.ResumesBranch.IsNotBlank())
        {
            view.RetryBranch = @event.Data.ResumesBranch;
            view.RetryBranchResumesForeignNode = true;
        }
        else
        {
            // Mirrors TaskAggregate.Apply(TaskClaimed)'s own else branch (independent pre-PR
            // review, cycle 2, verify pass): without this, a same-node reclaim following an
            // earlier foreign-node resume would leave this view's own flag stuck true forever,
            // exactly the drift RetryBranch's own doc promises this view will never have.
            view.RetryBranchResumesForeignNode = false;
        }

        // Mirrors the same holder-changed condition TaskAggregate.Apply(TaskClaimed) computes off
        // its own HolderNodeId/_lastReleasedHolderNodeId — see ClaimedFromDifferentHolder's own
        // doc for why this view tracks it through LastRealHolderNodeId instead of mirroring the
        // aggregate's own (deliberately sticky) ResumedAfterHolderChange field.
        view.ClaimedFromDifferentHolder = view.LastRealHolderNodeId is { } previousHolderNodeId
            && @event.Data.NodeId != Guid.Empty
            && previousHolderNodeId != @event.Data.NodeId;
        if (@event.Data.NodeId != Guid.Empty)
        {
            view.LastRealHolderNodeId = @event.Data.NodeId;
        }

        view.State = TaskState.Claimed;
    }

    /// <summary>Mirrors <see cref="TaskAggregate.Apply(Events.TaskHandoffNoted)"/> — see <see cref="TaskDetails.HandoffNote"/>'s own doc.</summary>
    public void Apply(IEvent<TaskHandoffNoted> @event, TaskDetails view)
    {
        view.HandoffNote = @event.Data.Note;
        view.HandoffNoteAuthorOwnerRootFingerprint = @event.Data.AuthorOwnerRootFingerprint;
        view.HandoffNoteAuthorNodeId = @event.Data.AuthorNodeId;
        view.HandoffNoteAt = @event.Data.NotedAt;
        view.HandoffNoteReceivedFromNodeId = ReplicatedSender.Of(@event);
        view.HandoffNoteOriginNodeId = ReplicatedSender.OriginOf(@event);
    }

    /// <summary>Appends to <see cref="TaskDetails.TrackerReassignments"/>; the task aggregate itself has nothing to change, since no rule reads a tracker reassignment.</summary>
    public void Apply(IEvent<TrackerAssignmentReassigned> @event, TaskDetails view) =>
        view.TrackerReassignments.Add(@event.Data);

    /// <summary>
    /// Appends a note, once per note id: a replicated duplicate or a closing block read twice changes
    /// nothing. The recording node is read off the event here, so every append site pre-stamps it
    /// (this projection is Inline; <see cref="EventRecordingNode.StampAtAppend"/>). The task aggregate
    /// has nothing to change, since no rule reads a note.
    /// </summary>
    public void Apply(IEvent<TaskNoteRecorded> @event, TaskDetails view)
    {
        TaskNoteRecorded note = @event.Data;

        // A replicated event is deserialized without the checks the CLI's decider runs, so a member's
        // node can send one with a field omitted, and every reader of a note (the prompt read, the
        // terminal list, the project-home render) would fail on it for as long as the ledger keeps
        // it. A note with no text says nothing a reader could use, so it is left out of the
        // projection; one with no source or no provenance is kept, reads as an unknown source, and
        // (for provenance) is marked Unknown and held back from prompts rather than vanishing.
        if (string.IsNullOrWhiteSpace(note.Text))
        {
            return;
        }

        if (view.Notes.Any(entry => entry.Note.NoteId == note.NoteId))
        {
            return;
        }

        view.Notes.Add(new TaskNoteEntry(
            note.Source is null ? note with { Source = TaskNoteSource.Unknown } : note,
            EventRecordingNode.Of(@event), ReplicatedSender.Of(@event), ReplicatedSender.OriginOf(@event)));
    }

    /// <summary>Keeps the first <see cref="LessonPickRecorded"/> only; the task aggregate has nothing to change, since no rule reads a lesson pick.</summary>
    public void Apply(IEvent<LessonPickRecorded> @event, TaskDetails view) =>
        view.LessonPick ??= @event.Data;

    /// <summary>Keeps the first <see cref="NotePromotionRecorded"/> only; the task aggregate has nothing to change, since no rule reads a promotion record.</summary>
    public void Apply(IEvent<NotePromotionRecorded> @event, TaskDetails view) =>
        view.NotePromotion ??= @event.Data;

    /// <summary>Mirrors <see cref="TaskAggregate.Apply(Events.TaskHolderTakenOver)"/> — see <see cref="TaskDetails.TakenOverFromNodeId"/>'s own doc.</summary>
    public void Apply(IEvent<TaskHolderTakenOver> @event, TaskDetails view)
    {
        view.TakenOverFromNodeId = @event.Data.PreviousHolderNodeId;
        view.TakenOverReason = @event.Data.Reason;
        view.TakenOverByOwnerId = @event.Data.TakenByOwnerId;
        view.TakenOverByOwnerRootFingerprint = @event.Data.NewHolderOwnerRootFingerprint;
        view.TakenOverAt = @event.Data.TakenAt;
        view.HolderNodeId = @event.Data.NewHolderNodeId;

        view.ClaimedByNodeId = null;
        view.CurrentRunId = null;
        EndAnyOpenReviewLap(view);
        view.ResumesFromHandback = false;
        view.DependencyOverrideAcknowledged = false;
        view.DependencyOverrideCarriedForward = false;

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
        view.AssignedAt = @event.Data.TakenAt;

        view.InteractiveModeEnabled = false;
        view.State = view.UnmetDependencies.Count == 0 ? TaskState.Queued : TaskState.Blocked;

        // Mirrors the same clear TaskAggregate.Apply(Events.TaskHolderTakenOver) now performs
        // (adversarial pre-PR review, cycle 3): a forced takeover answers any outstanding
        // cooperative-take request, so this view must not keep offering a grant lever against a
        // request the taker itself just satisfied.
        view.PendingTakeRequestedByNodeId = null;
        view.PendingTakeRequestedByOwnerId = null;
        view.PendingTakeRequestedByOwnerFingerprint = null;
        view.PendingTakeReason = null;
        view.PendingTakeRequestedAt = null;
    }

    /// <summary>
    /// A cooperative grant (idea 202383dc, item 5) is a release naming a destination — mirrors
    /// <see cref="Apply(IEvent{TaskHolderTakenOver}, TaskDetails)"/>'s own reassign-and-requeue
    /// shape. An ordinary release (true completion, h9k task abandon, a lease-gone sweep) carries
    /// neither field and this is a no-op, exactly as before this feature existed — TaskDetails
    /// never reacted to TaskHolderReleased at all until this event gained a destination to react to.
    /// </summary>
    public void Apply(IEvent<TaskHolderReleased> @event, TaskDetails view)
    {
        view.HolderNodeId = null;
        if (@event.Data.GrantedToNodeId is not null)
        {
            view.LastGrantedToOwnerId = @event.Data.GrantedToOwnerId;
            view.LastGrantedToOwnerFingerprint = @event.Data.GrantedToOwnerFingerprint;
            view.LastGrantedAt = @event.Data.ReleasedAt;

            view.ClaimedByNodeId = null;
            view.CurrentRunId = null;
            EndAnyOpenReviewLap(view);
            view.ResumesFromHandback = false;
            view.DependencyOverrideAcknowledged = false;
            view.DependencyOverrideCarriedForward = false;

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

            view.InteractiveModeEnabled = false;
            view.State = view.UnmetDependencies.Count == 0 ? TaskState.Queued : TaskState.Blocked;
        }

        view.PendingTakeRequestedByNodeId = null;
        view.PendingTakeRequestedByOwnerId = null;
        view.PendingTakeRequestedByOwnerFingerprint = null;
        view.PendingTakeReason = null;
        view.PendingTakeRequestedAt = null;
    }

    /// <summary>Mirrors <see cref="TaskAggregate.Apply(Events.TaskTakeRequested)"/> — see <see cref="TaskDetails.PendingTakeRequestedByNodeId"/>'s own doc.</summary>
    public void Apply(IEvent<TaskTakeRequested> @event, TaskDetails view)
    {
        view.PendingTakeRequestedByNodeId = @event.Data.RequesterNodeId;
        view.PendingTakeRequestedByOwnerId = @event.Data.RequesterOwnerId;
        view.PendingTakeRequestedByOwnerFingerprint = @event.Data.RequesterOwnerFingerprint;
        view.PendingTakeReason = @event.Data.Reason;
        view.PendingTakeRequestedAt = @event.Data.RequestedAt;
    }

    /// <summary>Mirrors <see cref="TaskAggregate.Apply(Events.TaskTakeRefused)"/> — clears the pending ask the same way a grant does.</summary>
    public void Apply(IEvent<TaskTakeRefused> @event, TaskDetails view)
    {
        view.LastTakeRefusedRequesterOwnerId = @event.Data.RequesterOwnerId;
        view.LastTakeRefusedReason = @event.Data.Reason;
        view.LastTakeRefusedAt = @event.Data.RefusedAt;

        view.PendingTakeRequestedByNodeId = null;
        view.PendingTakeRequestedByOwnerId = null;
        view.PendingTakeRequestedByOwnerFingerprint = null;
        view.PendingTakeReason = null;
        view.PendingTakeRequestedAt = null;
    }

    // ResumesFromHandback survives a requeue's own state reset by default, but WorkPromptBuilder
    // reads it as "the run about to claim this task is resuming because of a handback", not "a
    // handback happened somewhere in this task's history" — and a lease expiry or a run failure is
    // this requeue's actual cause, not the handback that put a still-earlier run on this branch
    // (adversarial review, cycle 6: a headless run's lease expiring after a handback otherwise told
    // the next headless run that its own predecessor's abandoned, ungated work was a human's
    // finished work not to be redone). Clearing it here is honest either way: a genuine handback
    // sets it again through TaskHandedBack's own Apply below, immediately before the requeued task
    // is next claimed. RetryReasonIsHandback does NOT clear here (conformance review, cycle 7):
    // it answers a different question — which event last wrote RetryReason's text — and a requeue
    // rewrites neither the text nor which event wrote it, so h9k task show's label must not change
    // either. A genuine retry (TaskRetried, below) is the only other thing that can change it.
    public void Apply(IEvent<TaskRequeued> @event, TaskDetails view)
    {
        view.ClaimedByNodeId = null;
        EndAnyOpenReviewLap(view);
        view.ResumesFromHandback = false;
        view.DependencyOverrideAcknowledged = false;
        view.DependencyOverrideCarriedForward = false;
        // A deliberate start-it-mine claim (h9k task start --acknowledge-unmet-dependencies) can
        // give the claim back while UnmetDependencies still names an open blocker — Claim never
        // clears it, only Assign does — and Queued is only ever reachable with every dependency
        // closed out. Landing back on Blocked instead keeps this view honest with the aggregate
        // it mirrors and lets the ordinary Blocked-state dependency sweep pick it back up.
        view.State = view.UnmetDependencies.Count == 0 ? TaskState.Queued : TaskState.Blocked;
        // Mirrors TaskAggregate.Apply(TaskRequeued): only a Blocked landing keeps the run a PR-stage give-back names.
        view.CurrentRunId = view.State == TaskState.Blocked ? @event.Data.RestoredCurrentRunId : null;
        // Mirrors TaskAggregate.Apply(TaskRequeued): a network requeue states the wait, any other
        // reason ends it.
        if (@event.Data.Reason == RequeueReason.LaunchNetworkRetry)
        {
            view.LaunchNetworkRetryAttempt = @event.Data.LaunchNetworkRetryAttempt;
            view.LaunchNetworkRetryBound = @event.Data.LaunchNetworkRetryBound;
            view.LaunchNetworkRetryNotBefore = @event.Data.LaunchNetworkRetryNotBefore;
            view.LaunchNetworkRetryError = @event.Data.LaunchNetworkRetryError;
        }
        else
        {
            ClearLaunchNetworkRetry(view);
        }

        // Mirrors TaskAggregate.Apply(TaskRequeued) — see PendingMentionFollowUpAfterPreflight's own doc.
        view.PendingMentionFollowUpAfterPreflight =
            @event.Data.Reason == RequeueReason.PrReviewPreflightSafeMentionFollowUp
            || @event.Data.Reason == RequeueReason.PrReviewPreflightRetryMentionFollowUp
            || (@event.Data.Reason == RequeueReason.LaunchNetworkRetry && @event.Data.LaunchNetworkRetryMentionFollowUp);
        // The second exit door alongside Apply(TaskHandedBack) below and
        // Apply(IEvent<TaskInteractiveClaimUnassigned>) above — mirrors
        // TaskAggregate.Apply(TaskRequeued) (design ruling R6, amended 2026-09-05): a default
        // h9k task release clears interactive mode; --keep-interactive leaves it alone.
        if (@event.Data.ClearInteractiveMode)
        {
            view.InteractiveModeEnabled = false;
        }
    }

    private static void ClearLaunchNetworkRetry(TaskDetails view)
    {
        view.LaunchNetworkRetryAttempt = null;
        view.LaunchNetworkRetryBound = null;
        view.LaunchNetworkRetryNotBefore = null;
        view.LaunchNetworkRetryError = null;
    }

    public void Apply(IEvent<QuestionAsked> @event, TaskDetails view)
    {
        view.Conversation.Add(new TaskQuestion
        {
            QuestionId = @event.Data.QuestionId,
            RunId = @event.Data.RunId,
            Question = @event.Data.Question,
            AskedAt = @event.Data.AskedAt,
        });
        view.State = TaskState.NeedsHuman;
    }

    public void Apply(IEvent<AnswerProvided> @event, TaskDetails view)
    {
        TaskQuestion? question = view.Conversation.FirstOrDefault(q => q.QuestionId == @event.Data.QuestionId);
        if (question is not null)
        {
            question.Answer = @event.Data.Answer;
            question.AnsweredAt = @event.Data.AnsweredAt;
        }

        view.State = TaskState.Claimed;
    }

    /// <summary>Records a spike's own verdict; never touches <see cref="TaskDetails.State"/> — the sibling <see cref="TaskCompleted"/> appended in the same batch is what reaches Done.</summary>
    public void Apply(IEvent<SpikeConcluded> @event, TaskDetails view)
    {
        view.SpikeVerdict = @event.Data.Verdict;
        view.SpikeVerdictReason = @event.Data.Reason;
        view.SpikeFindingsPath = @event.Data.FindingsPath;
    }

    public void Apply(IEvent<TaskCompleted> @event, TaskDetails view)
    {
        view.PullRequestUrl = @event.Data.PullRequestUrl;
        view.FollowUpBranch = null;
        view.FollowUpKind = FollowUpKind.Unknown;
        view.FollowUpPullRequestHeadSha = null;
        view.StackReplayUpstreamCommit = null;
        view.StackReplayOntoCommit = null;
        view.ChangesRequestedReviews = [];
        view.HumanReviewThreads = [];
        view.FollowUpReason = null;
        view.RetryBranch = null;
        view.RetryBranchResumesForeignNode = false;
        view.RetryPending = false;
        view.State = TaskState.Done;
        view.FinishedAt = @event.Data.CompletedAt;
        EndAnyOpenReviewLap(view);
        ForgetPrReviewFollowThrough(view);
    }

    // ResolvedReason survives here on purpose (adversarial review, backlog 51 cycle 8): it is a
    // human's recorded attestation (Decisions Log #27), and erasing it on reopen would drop the
    // "Resolved: …" row h9k task show renders the moment a follow-up starts, with no way to
    // recover it short of reading the raw stream — the same doctrine Apply(TaskFailed)/
    // Apply(TaskRetried) already hold for FailureReason. What ProjectHomeRenderEngine.IsArchived
    // actually needs is not "was this task ever resolved" but "does the standing resolve
    // attestation belong to the task's CURRENT run" — exactly what ResolvedRunId (compared
    // against CurrentRunId) answers, the same way FailedRunId discriminates FailureReason.
    // Nulling CurrentRunId here is what makes that comparison correctly read "not this run"
    // until the follow-up's own TaskClaimed sets a fresh one.
    public void Apply(IEvent<TaskReopened> @event, TaskDetails view)
    {
        view.FollowUpBranch = @event.Data.Branch;
        view.FollowUpKind = @event.Data.Kind ?? FollowUpKind.Unknown;
        view.FollowUpPullRequestHeadSha = @event.Data.PullRequestHeadSha;
        view.StackReplayUpstreamCommit = @event.Data.StackReplayUpstreamCommit;
        view.StackReplayOntoCommit = @event.Data.StackReplayOntoCommit;
        view.ChangesRequestedReviews = [.. @event.Data.ChangesRequestedReviews ?? []];
        view.HumanReviewThreads = [.. @event.Data.HumanReviewThreads ?? []];
        view.ReviewReadScope = @event.Data.ReviewReadScope;
        view.FollowUpTriageReportPath = @event.Data.TriageReportPath;
        foreach (ChangesRequestedReview carried in @event.Data.ChangesRequestedReviews ?? [])
        {
            int at = view.NonMemberFeedback.FindIndex(item => item.Key == carried.ReviewUrl);
            if (at >= 0)
            {
                view.NonMemberFeedback[at] = view.NonMemberFeedback[at] with { Dispatched = true };
            }
        }
        view.FollowUpReason = @event.Data.Reason;
        view.ClaimedByNodeId = null;
        view.DependencyOverrideAcknowledged = false;
        view.DependencyOverrideCarriedForward = false;
        // Same invariant the TaskRequeued handler above restores: a deliberately-claimed Blocked
        // task can reach Done/Reopened while still carrying an unmet dependency, since Claim never
        // clears UnmetDependencies — only Assign does.
        view.State = view.UnmetDependencies.Count == 0 ? TaskState.Queued : TaskState.Blocked;
        // Mirrors TaskAggregate.Apply(TaskReopened)'s own reasoning: nulling this unconditionally
        // would drop CloseoutEngine's watch of the pull request a Blocked landing just parked
        // behind an open dependency (adversarial review, cycle 1, on h9k task start).
        view.CurrentRunId = view.State == TaskState.Blocked ? @event.Data.PreviousRunId : null;
        // TaskDecider.Reopen refuses a pr-review task, so this is defence rather than a reachable
        // path — but a reopen lands Queued or Blocked, and a follow-through flag surviving into
        // either would advertise a watch nothing is doing.
        ForgetPrReviewFollowThrough(view);
        view.FinishedAt = null;
        EndAnyOpenReviewLap(view);
    }

    public void Apply(IEvent<NonMemberFeedbackHeld> @event, TaskDetails view)
    {
        int at = view.NonMemberFeedback.FindIndex(item => item.Key == @event.Data.FeedbackKey);
        if (at >= 0 && view.NonMemberFeedback[at].Status != NonMemberFeedbackStatus.Withdrawn)
        {
            return;
        }

        NonMemberFeedbackItem held = new(
            @event.Data.FeedbackKey, @event.Data.Kind, @event.Data.Reviewer, @event.Data.Url,
            @event.Data.ObservedAt, NonMemberFeedbackStatus.Undecided, @event.Data.Review,
            CommentCopies: @event.Data.CommentCopies);
        if (at >= 0)
        {
            view.NonMemberFeedback[at] = held;
        }
        else
        {
            view.NonMemberFeedback.Add(held);
        }

        view.HasUndecidedNonMemberFeedback = true;
    }

    public void Apply(IEvent<NonMemberFeedbackEvaluatorDispatched> @event, TaskDetails view)
    {
        int at = view.NonMemberFeedback.FindIndex(item => item.Key == @event.Data.FeedbackKey);
        if (at >= 0)
        {
            view.NonMemberFeedback[at] =
                view.NonMemberFeedback[at].WithEvaluatorDispatched(@event.Data.SessionId, @event.Data.AssessmentPath);
        }
    }

    public void Apply(IEvent<NonMemberFeedbackEvaluationRecorded> @event, TaskDetails view)
    {
        int at = view.NonMemberFeedback.FindIndex(item => item.Key == @event.Data.FeedbackKey);
        if (at >= 0)
        {
            view.NonMemberFeedback[at] = view.NonMemberFeedback[at].WithEvaluationRecorded(
                @event.Data.Outcome, @event.Data.SessionId, @event.Data.Recommendation, @event.Data.Reason);
        }
    }

    public void Apply(IEvent<NonMemberFeedbackAdmitted> @event, TaskDetails view) =>
        SetNonMemberFeedbackStatus(view, @event.Data.FeedbackKey, NonMemberFeedbackStatus.Admitted);

    public void Apply(IEvent<NonMemberFeedbackDeclined> @event, TaskDetails view) =>
        SetNonMemberFeedbackStatus(view, @event.Data.FeedbackKey, NonMemberFeedbackStatus.Declined);

    public void Apply(IEvent<NonMemberFeedbackWithdrawn> @event, TaskDetails view) =>
        SetNonMemberFeedbackStatus(view, @event.Data.FeedbackKey, NonMemberFeedbackStatus.Withdrawn);

    private static void SetNonMemberFeedbackStatus(TaskDetails view, string key, NonMemberFeedbackStatus status)
    {
        int at = view.NonMemberFeedback.FindIndex(item => item.Key == key);
        if (at >= 0)
        {
            view.NonMemberFeedback[at] = view.NonMemberFeedback[at] with { Status = status };
        }

        view.HasUndecidedNonMemberFeedback = view.NonMemberFeedback.Exists(item => item.Status.NeedsOwner);
    }

    public void Apply(IEvent<TaskFailed> @event, TaskDetails view)
    {
        view.FailureReason = @event.Data.Reason;
        view.FailedRunId = @event.Data.RunId;
        view.State = TaskState.Failed;
        view.FinishedAt = @event.Data.FailedAt;
    }

    // FailureReason survives on purpose: the retry appends, it never erases why the task failed.
    public void Apply(IEvent<TaskRetried> @event, TaskDetails view)
    {
        view.RetryBranch = @event.Data.Branch;
        view.RetryBranchResumesForeignNode = false;
        EndAnyOpenReviewLap(view);
        view.RetryReason = @event.Data.Reason;
        view.RetryReceivedFromNodeId = ReplicatedSender.Of(@event);
        view.RetryOriginNodeId = ReplicatedSender.OriginOf(@event);
        view.RetryReasonIsHandback = false;
        view.RetryPending = true;
        view.ResumesFromHandback = false;
        view.ClaimedByNodeId = null;
        view.CurrentRunId = null;
        view.DependencyOverrideAcknowledged = false;
        view.DependencyOverrideCarriedForward = false;
        // Same invariant the TaskRequeued handler above restores: Retry runs from Failed, and a
        // deliberately-claimed Blocked task whose worktree cut failed can still carry an unmet
        // dependency here.
        view.State = view.UnmetDependencies.Count == 0 ? TaskState.Queued : TaskState.Blocked;
        view.FinishedAt = null;
    }

    // The interactive mirror of TaskRetried — same RetryBranch resume path, from a live
    // interactive claim rather than a failure.
    public void Apply(IEvent<TaskHandedBack> @event, TaskDetails view)
    {
        view.RetryBranch = @event.Data.Branch;
        view.RetryBranchResumesForeignNode = false;
        EndAnyOpenReviewLap(view);
        view.RetryReason = @event.Data.Reason;
        view.RetryReceivedFromNodeId = ReplicatedSender.Of(@event);
        view.RetryOriginNodeId = ReplicatedSender.OriginOf(@event);
        view.RetryReasonIsHandback = true;
        view.RetryPending = true;
        view.ResumesFromHandback = true;
        view.ClaimedByNodeId = null;
        view.CurrentRunId = null;
        view.DependencyOverrideAcknowledged = false;
        view.DependencyOverrideCarriedForward = false;
        // The one explicit human act that clears interactive mode — mirrors
        // TaskAggregate.Apply(TaskHandedBack) (design ruling R9).
        view.InteractiveModeEnabled = false;
        // Same invariant the TaskRequeued handler above restores: a handback out of a
        // deliberately-claimed Blocked task must not resurface as Queued while a dependency is
        // still on record unmet.
        view.State = view.UnmetDependencies.Count == 0 ? TaskState.Queued : TaskState.Blocked;
        view.FinishedAt = null;
    }

    // Mirrors TaskAggregate.Apply(InteractiveClaimReturnedToPullRequest): the claim and the reopen under
    // it are cleared the way Apply(IEvent<TaskCompleted>) clears them, and the pull request's own run is
    // current again.
    public void Apply(IEvent<InteractiveClaimReturnedToPullRequest> @event, TaskDetails view)
    {
        view.ClaimedByNodeId = null;
        view.CurrentRunId = @event.Data.PullRequestRunId;
        view.FollowUpBranch = null;
        view.FollowUpKind = FollowUpKind.Unknown;
        view.FollowUpPullRequestHeadSha = null;
        view.StackReplayUpstreamCommit = null;
        view.StackReplayOntoCommit = null;
        view.ChangesRequestedReviews = [];
        view.HumanReviewThreads = [];
        view.FollowUpReason = null;
        view.RetryBranch = null;
        view.RetryBranchResumesForeignNode = false;
        view.RetryPending = false;
        view.State = TaskState.Done;
        view.FinishedAt = @event.Data.ReturnedAt;
        EndAnyOpenReviewLap(view);
        if (@event.Data.ClearInteractiveMode)
        {
            view.InteractiveModeEnabled = false;
        }
    }

    // FailureReason survives here too: resolve records how the story actually ended
    // (Done, with the failure still visible) — it never rewrites or hides the failure.
    public void Apply(IEvent<TaskResolved> @event, TaskDetails view)
    {
        view.ResolvedReason = @event.Data.Reason;
        view.ResolvedRunId = view.CurrentRunId;
        view.PullRequestUrl = @event.Data.PullRequestUrl ?? view.PullRequestUrl;
        view.FollowUpBranch = null;
        view.FollowUpKind = FollowUpKind.Unknown;
        view.FollowUpPullRequestHeadSha = null;
        view.StackReplayUpstreamCommit = null;
        view.StackReplayOntoCommit = null;
        view.ChangesRequestedReviews = [];
        view.HumanReviewThreads = [];
        view.FollowUpReason = null;
        view.RetryBranch = null;
        view.RetryBranchResumesForeignNode = false;
        view.RetryPending = false;
        view.State = TaskState.Done;
        view.FinishedAt = @event.Data.ResolvedAt;
        EndAnyOpenReviewLap(view);
        ForgetPrReviewFollowThrough(view);
    }

    // FailureReason survives here as well: abandoning a Failed task records the walk-away
    // note beside the observed run failure — it never overwrites why the run failed. The
    // pending-work markers are consumed like Complete/Resolve consume them: an ended task
    // has no follow-up or retry pending.
    public void Apply(IEvent<TaskAbandoned> @event, TaskDetails view)
    {
        view.AbandonedReason = @event.Data.Reason;
        view.FeedbackStepHeld = false;
        view.FollowUpBranch = null;
        view.FollowUpKind = FollowUpKind.Unknown;
        view.FollowUpPullRequestHeadSha = null;
        view.StackReplayUpstreamCommit = null;
        view.StackReplayOntoCommit = null;
        view.ChangesRequestedReviews = [];
        view.ReviewReadScope = null;
        view.HumanReviewThreads = [];
        view.FollowUpReason = null;
        view.RetryBranch = null;
        view.RetryBranchResumesForeignNode = false;
        view.RetryPending = false;
        view.State = TaskState.Abandoned;
        view.FinishedAt = @event.Data.AbandonedAt;
        EndAnyOpenReviewLap(view);
        ForgetPrReviewFollowThrough(view);

        // The publication request goes with them when no session has been dispatched, which is
        // the aggregate's rule and matters most here: this view is what the daemon's sweep
        // queries, so a marker left standing on an abandoned task is a card filed for work
        // nobody intends to do. A dispatched one stays for adoption to finish (TaskAggregate).
        if (!view.PublicationSessionDispatched)
        {
            view.PendingPublicationProvider = null;
            view.PendingPublicationProjectKey = JiraProjectKey.None;
        }

        // A queued merge notice is the same kind of marker (TaskAggregate.Apply(TaskAbandoned)'s
        // own comment has the reasoning): nothing here is still owed once a human has walked away,
        // and this view is exactly what the retry sweep queries to decide whether to drain it.
        view.HasQueuedJiraMergeNotice = false;

        // A write stuck pending on a rejected credential is the same kind of marker again: the
        // retry sweeps already exclude an abandoned task (independent pre-PR review, adversarial
        // lens, cycle 5), so this write will never be retried, expired, or surfaced on the board —
        // leaving it standing here would have TaskShowCommand render a permanently dead
        // "the registered Jira credential was rejected" row as if it were still a live problem.
        // Cleared here, on the read
        // model, rather than on the aggregate (TaskAggregate.Apply(TaskAbandoned)'s own comment has
        // the reasoning): the aggregate's own marker has to survive so an in-flight write's outcome
        // stays recordable by writeId, and this view is what every reader — TaskShowCommand, the
        // retry sweep's stale-write query — actually consults (independent pre-PR review,
        // adversarial lens, cycle 6).
        ClearPendingJiraWrite(view);
    }

    // Publication is a side errand, so none of these touch State: what they move is the pending
    // marker the daemon's publication loop reads and what h9k task show tells the human.
    public void Apply(IEvent<WorkItemPublicationRequested> @event, TaskDetails view)
    {
        view.PendingPublicationProvider = @event.Data.Provider.Value;
        view.PendingPublicationProjectKey = @event.Data.ProjectKey;
        ForgetSession(view);
        view.PublicationRequestedAt = @event.Data.RequestedAt;
        view.PublicationRequestedByOwnerId = @event.Data.RequestedByOwnerId;
        view.PublicationOutcome = null;
    }

    // The session's identity is projected, not just the fact of it: it is what lets a restarted
    // daemon ask whether that session is still running rather than assume either way, and a
    // publication left dispatched with nothing watching it is a task stuck saying "a session is
    // writing the card" forever (origin incident: the pre-PR review of this branch, 2026-08-21).
    // It arrives in two parts because it is observed in two parts — the dispatch is committed
    // before anything is spawned, so that a crash in between cannot leave a live session with
    // nothing on the stream to stop the next sweep dispatching a second one.
    public void Apply(IEvent<WorkItemPublicationDispatched> @event, TaskDetails view)
    {
        view.PublicationSessionDispatched = true;
        view.PublicationSessionId = @event.Data.SessionId;
        view.PublicationSessionNodeId = @event.Data.NodeId;
        view.PublicationSessionDispatchedAt = @event.Data.DispatchedAt;
        view.PublicationSessionModel = @event.Data.Model;
    }

    // A draft challenge is a side errand like the publication above: it moves no state. What it moves is the
    // standing the daemon's challenge loop and the publish gate read, and what h9k task show tells the human.
    public void Apply(IEvent<DraftChallengeRequested> @event, TaskDetails view)
    {
        view.ChallengeRequested = true;
        view.ChallengeRequestedAt = @event.Data.RequestedAt;
    }

    public void Apply(IEvent<DraftChallengeDispatched> @event, TaskDetails view)
    {
        view.ChallengeRequested = false;
        view.ChallengeRequestedAt = null;
        view.RunningChallengeSessionId = @event.Data.SessionId;
        view.RevisedWhileChallengeRan = false;
        view.RunningChallengeNodeId = @event.Data.NodeId;
        view.RunningChallengeDispatchedAt = @event.Data.DispatchedAt;
        view.RunningChallengeModel = @event.Data.Model;
        view.RunningChallengeEffort = @event.Data.Effort;
    }

    public void Apply(IEvent<DraftChallengeRecorded> @event, TaskDetails view)
    {
        // The same rule as TaskAggregate.Apply(DraftChallengeRecorded): see DraftSessionOutcomeRule.
        bool expiry = @event.Data.Failure == ChallengeFailureReason.DispatchExpired;
        if (!DraftSessionOutcomeRule.Applies(
            @event.Data.SessionId, expiry, view.RunningChallengeSessionId, view.LatestChallengeOutcome?.SessionId,
            view.LatestChallengeOutcome?.Failure == ChallengeFailureReason.DispatchExpired))
        {
            return;
        }

        // An outcome arriving after another node's expiry ended its session leaves a request filed since then standing.
        if (@event.Data.SessionId is null || view.RunningChallengeSessionId is not null)
        {
            view.ChallengeRequested = false;
            view.ChallengeRequestedAt = null;
        }

        view.RunningChallengeSessionId = null;
        view.RunningChallengeNodeId = null;
        view.RunningChallengeDispatchedAt = null;
        view.RunningChallengeModel = null;
        view.RunningChallengeEffort = null;
        view.LatestChallengeOutcome = @event.Data;
        if (expiry)
        {
            return;
        }

        if (@event.Data.IsVerdict)
        {
            view.LatestChallengeVerdict = @event.Data;
            view.RevisedSinceChallengeVerdict = false;
            view.JudgedSinceChallengeVerdict = false;
            view.LatestChallengeVerdictJudgedOlderDraft = view.RevisedWhileChallengeRan;

            // A revision made while this challenge ran is text the verdict never read, so it is still unread.
            view.RevisedSinceLastDraftSession &= view.RevisedWhileChallengeRan;
        }

        view.RevisedWhileChallengeRan = false;
    }

    // A plan's refinement session is the same kind of side errand: it moves no state, only the standing the daemon's
    // plan loop and the plan-start checks read, and what h9k task show tells the human.
    public void Apply(IEvent<DraftRefinementDispatched> @event, TaskDetails view)
    {
        view.RunningRefinementSessionId = @event.Data.SessionId;
        view.RunningRefinementNodeId = @event.Data.NodeId;
        view.RunningRefinementDispatchedAt = @event.Data.DispatchedAt;
        view.RunningRefinementModel = @event.Data.Model;
        view.RunningRefinementEffort = @event.Data.Effort;
        view.RevisedWhileRefinementRan = false;
    }

    public void Apply(IEvent<DraftRefinementRecorded> @event, TaskDetails view)
    {
        // The same rule as TaskAggregate.Apply(DraftRefinementRecorded): see DraftSessionOutcomeRule.
        bool expiry = @event.Data.Failure == RefinementFailureReason.DispatchExpired;
        if (!DraftSessionOutcomeRule.Applies(
            @event.Data.SessionId, expiry, view.RunningRefinementSessionId, view.LatestRefinementOutcome?.SessionId,
            view.LatestRefinementOutcome?.Failure == RefinementFailureReason.DispatchExpired))
        {
            return;
        }

        view.RunningRefinementSessionId = null;
        view.RunningRefinementNodeId = null;
        view.RunningRefinementDispatchedAt = null;
        view.RunningRefinementModel = null;
        view.RunningRefinementEffort = null;
        view.LatestRefinementOutcome = @event.Data;
        view.JudgedSinceChallengeVerdict |= ChallengeGate.JudgedTheVerdict(@event.Data, view.LatestChallengeVerdict);
        if (expiry)
        {
            return;
        }

        // A dispatch refused before any session ran read nothing, so it leaves a revision no session has read standing.
        if (@event.Data.SessionId is not null)
        {
            view.RevisedSinceLastDraftSession = view.RevisedWhileRefinementRan;
            view.RevisedWhileRefinementRan = false;
        }
    }

    public void Apply(IEvent<WorkItemPublicationSessionStarted> @event, TaskDetails view)
    {
        view.PublicationSessionProcessId = @event.Data.ProcessId;
        view.PublicationSessionStartedAt = @event.Data.ProcessStartedAt;
    }

    public void Apply(IEvent<WorkItemPublicationCompleted> @event, TaskDetails view)
    {
        view.PendingPublicationProvider = null;
        view.PendingPublicationProjectKey = JiraProjectKey.None;
        ForgetSession(view);
        view.PublicationOutcome = @event.Data.Outcome;
    }

    // The observed fields travel with the reference deliberately. A status with no stamp reads
    // as the item's current state, which is exactly what this platform does not know: it took
    // one reading, at one moment, and never looked again (PLAN.md #60).
    public void Apply(IEvent<WorkItemLinked> @event, TaskDetails view)
    {
        view.ExternalReference = @event.Data.Reference.ToString();
        view.ExternalStatusObserved = @event.Data.ObservedStatus;
        view.ExternalObservedAt = @event.Data.ObservedAt;
        view.PendingPublicationProvider = null;
        view.PendingPublicationProjectKey = JiraProjectKey.None;
        // A task published --untracked can still be linked later by hand (link-jira, link-issue,
        // or push-to-jira); once it carries a real reference, "untracked by choice" is no longer
        // true of it and must stop rendering alongside the link it just gained (independent
        // pre-PR review, cycle 5, both lenses).
        view.UntrackedAttested = false;
        view.UntrackedAttestedAt = null;
        view.UntrackedAttestedByOwnerId = null;
        ForgetSession(view);
    }

    // Mirrors TaskAggregate.Apply(PullRequestReviewLapOpened): provenance only, no state change.
    // ForgetSession is deliberately NOT called — the lap does not end whatever session the task
    // already had recorded against it, and on the attach path (a machine review's parked run)
    // there is nothing of the lap's own to record either way.
    public void Apply(IEvent<PullRequestReviewLapOpened> @event, TaskDetails view)
    {
        view.ReviewLapOpen = true;
        view.ReviewLapRunId = @event.Data.RunId;
        view.ReviewLapWorktreePath = @event.Data.WorktreePath.IsNotBlank() ? @event.Data.WorktreePath : null;
    }

    public void Apply(IEvent<PullRequestReviewVerdictDelivered> @event, TaskDetails view)
    {
        view.ReviewLapOpen = false;
        view.ReviewerVerdict = @event.Data.Verdict;
        view.ReviewerVerdictNote = @event.Data.Note;
        view.ReviewerVerdictHeadSha = @event.Data.HeadSha;
        view.ReviewerVerdictReviewUrl = @event.Data.ReviewUrl;
        view.ReviewerVerdictFindings = [.. @event.Data.Findings];
    }

    /// <summary>
    /// Mirrors <c>TaskAggregate.EndAnyOpenReviewLap</c> — see that method for the whole reasoning.
    /// This is the copy that matters operationally: <see cref="ReviewLapOpen"/> on this view is
    /// what <c>RunSupervisor.AdoptOrphansAsync</c> reads to leave a reviewer's lap alone, so a
    /// flag left standing here after the claim it rode on ended is what shielded a later,
    /// automated run of the same task from adoption entirely (independent pre-PR review, cycle 1,
    /// adversarial lens). <see cref="ReviewLapRunId"/> and <see cref="ReviewLapWorktreePath"/> are
    /// left alone, as provenance of a lap that happened.
    /// </summary>
    private static void EndAnyOpenReviewLap(TaskDetails view) => view.ReviewLapOpen = false;

    // Mirrors TaskAggregate.Apply(PullRequestReviewFollowThroughOpened): the pr-review task's own
    // ending is a wait on the pull request now, not Done. FinishedAt is deliberately NOT set —
    // nothing has finished, and h9k task show renders it as the closeout stamp.
    public void Apply(IEvent<PullRequestReviewFollowThroughOpened> @event, TaskDetails view)
    {
        view.PrReviewFollowThroughOpen = true;
        view.PrReviewFollowThroughPullRequestUrl = @event.Data.PullRequestUrl;
        view.PrReviewFollowThroughObserved = false;
        view.PrReviewObservedAt = null;
        view.PrReviewReviewerLogin = null;
        view.PrReviewOpenThreadCount = 0;
        view.PrReviewThreadCount = 0;
        view.PrReviewReReviewRequested = false;
        view.PrReviewAuthorActivitySummary = null;
        view.PrReviewAuthorActivitySessionAddress = null;
        view.State = TaskState.AwaitingAuthor;
        EndAnyOpenReviewLap(view);
    }

    public void Apply(IEvent<PullRequestReviewFollowThroughObserved> @event, TaskDetails view)
    {
        view.PrReviewFollowThroughObserved = true;
        view.PrReviewObservedAt = @event.Data.ObservedAt;
        view.PrReviewReviewerLogin = @event.Data.ReviewerLogin;
        view.PrReviewThreadCount = @event.Data.Threads.Count;
        view.PrReviewOpenThreadCount = @event.Data.Threads.Count(thread => !thread.IsResolved);
        view.PrReviewReReviewRequested = @event.Data.ReReviewRequested;
    }

    public void Apply(IEvent<PullRequestReviewAuthorResponded> @event, TaskDetails view)
    {
        view.PrReviewAuthorActivitySummary = @event.Data.Summary;
        view.PrReviewAuthorActivitySessionAddress = @event.Data.InteractiveSessionAddress;
        view.State = TaskState.NeedsHuman;
    }

    // Mirrors TaskAggregate.Apply(PullRequestReviewMentionFollowUpSkipped) — the claim is given back
    // with the facts the event carries.
    public void Apply(IEvent<PullRequestReviewMentionFollowUpSkipped> @event, TaskDetails view)
    {
        view.State = @event.Data.ReturnedToState;
        view.CurrentRunId = @event.Data.ReturnedToRunId;
        view.ClaimedByNodeId = @event.Data.ReturnedToNodeId;
        view.RunIds.Remove(@event.Data.RunId);
        view.PendingMentionFollowUpAfterPreflight = false;
    }

    // Mirrors TaskAggregate.Apply(PullRequestReviewMentionObserved): state is never touched here,
    // for the identical reason — a mention attaches to whatever state the task is already in, and
    // whether it also earns a mint, a claim, or a dispatched follow-up is a separate decision the
    // sweep records with its own events.
    public void Apply(IEvent<PullRequestReviewMentionObserved> @event, TaskDetails view)
    {
        view.LatestMentionCommentId = @event.Data.CommentId;
        view.LatestMentionAuthorLogin = @event.Data.CommentAuthorLogin;
        view.LatestMentionTaggedLogin = @event.Data.MentionedLogin;
        view.LatestMentionBody = @event.Data.CommentBody;
        view.LatestMentionUrl = @event.Data.CommentUrl;
        view.LatestMentionCreatedAt = @event.Data.CommentCreatedAt;
        view.LatestMentionCommentDatabaseId = @event.Data.CommentDatabaseId;
        if (@event.Data.MintedTask && @event.Data.AnswerOnly)
        {
            view.AnswersMentionOnly = true;
        }
    }

    /// <summary>
    /// Mirrors <c>TaskAggregate.EndAnyPrReviewFollowThrough</c> — see that method for the
    /// reasoning. The pull request URL and the last observation's own facts stay as provenance of
    /// what was watched; what goes is everything that would advertise a watch still running.
    /// </summary>
    private static void ForgetPrReviewFollowThrough(TaskDetails view)
    {
        view.PrReviewFollowThroughOpen = false;
        view.PrReviewReReviewRequested = false;
        view.PrReviewAuthorActivitySummary = null;
        view.PrReviewAuthorActivitySessionAddress = null;
    }

    // Requested, then zero or more auth failures, then finally a success or a terminal failure —
    // the same shape the aggregate applies (TaskAggregate.Apply(JiraWriteFailed)'s own comment
    // has the reasoning): an auth failure leaves the pending marker standing so the identical
    // payload can be retried once the connection is fixed, instead of the write being lost.
    public void Apply(IEvent<JiraWriteRequested> @event, TaskDetails view)
    {
        view.PendingJiraWriteId = @event.Data.WriteId;
        view.PendingJiraWriteOperation = @event.Data.Operation;
        view.PendingJiraWriteIssueKey = @event.Data.IssueKey;
        view.PendingJiraWritePayloadJson = @event.Data.PayloadJson;
        view.PendingJiraWriteRequestedAt = @event.Data.RequestedAt;
        view.PendingJiraWriteRequestedByOwnerId = @event.Data.RequestedByOwnerId;
        view.PendingJiraWriteFailureReason = null;
        view.PendingJiraWriteIsAuthFailure = false;
    }

    public void Apply(IEvent<JiraWriteSucceeded> @event, TaskDetails view)
    {
        if (view.PendingJiraWriteId != @event.Data.WriteId)
        {
            return;
        }

        ClearPendingJiraWrite(view);
    }

    public void Apply(IEvent<JiraWriteFailed> @event, TaskDetails view)
    {
        if (view.PendingJiraWriteId != @event.Data.WriteId)
        {
            return;
        }

        if (@event.Data.IsAuthFailure)
        {
            view.PendingJiraWriteFailureReason = @event.Data.Reason;
            view.PendingJiraWriteIsAuthFailure = true;
        }
        else
        {
            ClearPendingJiraWrite(view);
        }
    }

    private static void ClearPendingJiraWrite(TaskDetails view)
    {
        view.PendingJiraWriteId = null;
        view.PendingJiraWriteOperation = JiraWriteOperation.Unknown;
        view.PendingJiraWriteIssueKey = null;
        view.PendingJiraWritePayloadJson = null;
        view.PendingJiraWriteRequestedAt = null;
        view.PendingJiraWriteRequestedByOwnerId = null;
        view.PendingJiraWriteFailureReason = null;
        view.PendingJiraWriteIsAuthFailure = false;
    }

    // Mirrors TaskAggregate.Apply for the same two events: this view is what the daemon's retry
    // sweep queries to find a merge notice worth draining, so it needs the identical marker.
    public void Apply(IEvent<JiraMergeNoticeQueued> @event, TaskDetails view) => view.HasQueuedJiraMergeNotice = true;

    public void Apply(IEvent<JiraMergeNoticeAttempted> @event, TaskDetails view) => view.HasQueuedJiraMergeNotice = false;

    /// <summary>
    /// The publication session's identity, dropped the moment it stops being the live one. Kept in
    /// one place because every event that ends or restarts a publication has to drop all of it:
    /// a stale pid left beside a fresh request is what would make adoption judge the wrong process.
    /// </summary>
    private static void ForgetSession(TaskDetails view)
    {
        view.PublicationSessionDispatched = false;
        view.PublicationSessionId = null;
        view.PublicationSessionNodeId = null;
        view.PublicationSessionDispatchedAt = null;
        view.PublicationSessionProcessId = null;
        view.PublicationSessionStartedAt = null;
        view.PublicationSessionModel = null;
    }
}
