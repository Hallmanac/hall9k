using Hall9k.Domain.Features.Connection;
using Hall9k.Domain.Features.Courier;
using Hall9k.Domain.Features.Decision;
using Hall9k.Domain.Features.Epic;
using Hall9k.Domain.Features.Idea;
using Hall9k.Domain.Features.Invite;
using Hall9k.Domain.Features.Learning;
using Hall9k.Domain.Features.Message;
using Hall9k.Domain.Features.Node;
using Hall9k.Domain.Features.Orchestrator;
using Hall9k.Domain.Features.Owner;
using Hall9k.Domain.Features.Plan.Events;
using Hall9k.Domain.Features.PrReviewPreflight;
using Hall9k.Domain.Features.Project.Events;
using Hall9k.Domain.Features.Run.Events;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Trust;

namespace Hall9k.Domain.Infrastructure.Persistence;

/// <summary>
/// Every event type this platform appends, classified <see cref="EventScope.ProjectScoped"/>,
/// <see cref="EventScope.NodeScoped"/>, or <see cref="EventScope.OwnerScoped"/> (idea 202383dc,
/// ruled 2026-09-12 and 2026-09-13) — the decision log's own classification table, PLAN.md §16.
/// A plain list, not a policy engine: the M2 replication task reads it to decide which events an
/// outbox carries and which never leave the node that appended them. <see cref="ClassificationOf"/>
/// throws for any type this list has not named — <c>EventScopeRegistryTests</c> fails the build
/// the moment a new event type ships without an entry here, so a new type can never be forgotten.
/// <para>
/// The run event types are classified per the 2026-09-13 ruling verbatim: facts about the work
/// travel (dispatched, pull request opened, updated and merged, review dispatched, completed,
/// parked, fixes, verification, tokens recorded, failed, handoff recorded); machine mechanics
/// stay (process started, launch held, gate retried, session error retried, interactive session
/// started and ended, recovery attempts). Every other Run event is classified by the same
/// question the ruling asks of the named ones: a team-visible fact about the pull request, the
/// review, or the run's own outcome travels; this node's own process, session, or local-repair
/// mechanics stays. <see cref="RunRecordReconstructed"/> travels for that identical reason even
/// though it is minted by a local repair (CloseoutEngine's orphan sweep, RunLauncher's
/// declined-dispatch path): which run exists for which task and pull request is the fact, not the
/// sweep that noticed it, and the event itself carries none of the machine-local detail (worktree,
/// run directory, session or process id) the mechanics around it stay home for.
/// </para>
/// </summary>
public static class EventScopeRegistry
{
    private static readonly IReadOnlyDictionary<Type, EventScope> Classifications = new Dictionary<Type, EventScope>
    {
        // Hall9k.Domain.Features.Tasks.Events — every task event travels (idea 202383dc: "task
        // and idea streams travel, drafts included").
        [typeof(AnswerProvided)] = EventScope.ProjectScoped,
        [typeof(JiraMergeNoticeAttempted)] = EventScope.ProjectScoped,
        [typeof(JiraMergeNoticeQueued)] = EventScope.ProjectScoped,
        [typeof(JiraWriteFailed)] = EventScope.ProjectScoped,
        [typeof(JiraWriteRequested)] = EventScope.ProjectScoped,
        [typeof(JiraWriteSucceeded)] = EventScope.ProjectScoped,
        // The task's one lesson pick: lesson ids and counts, no session text. It travels so a node that
        // picks up the task's later laps composes with the same set, and an older peer skips the type.
        [typeof(LessonPickRecorded)] = EventScope.ProjectScoped,
        // The closeout step's one record of which of a task's notes became a lesson: ids and closed
        // words, no note text, and it travels as far as the task and its notes do.
        [typeof(NotePromotionRecorded)] = EventScope.ProjectScoped,
        // A short note a task's sessions leave each other: it travels exactly as far as its task.
        [typeof(TaskNoteRecorded)] = EventScope.ProjectScoped,
        // The closeout triage of a driven task's unresolved threads (task: analysis-only closeout): the
        // dispatch and the counts of its outcome are team-visible facts about the task, like the
        // evaluator's; the report's prose stays in a file on the running node.
        [typeof(CloseoutTriageDispatched)] = EventScope.ProjectScoped,
        [typeof(CloseoutTriageRecorded)] = EventScope.ProjectScoped,
        // Non-member feedback held for the owner's go (task: feedback from outside the roster never
        // dispatches a lap): a team-visible fact about the task, so a fleet node shows the same item.
        [typeof(NonMemberFeedbackAdmitted)] = EventScope.ProjectScoped,
        [typeof(NonMemberFeedbackDeclined)] = EventScope.ProjectScoped,
        [typeof(NonMemberFeedbackEvaluationRecorded)] = EventScope.ProjectScoped,
        [typeof(NonMemberFeedbackEvaluatorDispatched)] = EventScope.ProjectScoped,
        [typeof(NonMemberFeedbackHeld)] = EventScope.ProjectScoped,
        [typeof(NonMemberFeedbackWithdrawn)] = EventScope.ProjectScoped,
        [typeof(PublicationTokensRecorded)] = EventScope.ProjectScoped,
        // The pull-request review pre-flight's own park (idea 6be68ee2, finding 1, phase one): a
        // team-visible fact about the task's own outcome, the same tier every other task-stream
        // event here travels at — any fleet node must be able to see why this task sits parked.
        [typeof(PrReviewPreflightParked)] = EventScope.ProjectScoped,
        [typeof(PullRequestReviewAssignmentObserved)] = EventScope.ProjectScoped,
        [typeof(PullRequestReviewAssignmentRecalled)] = EventScope.ProjectScoped,
        [typeof(PullRequestReviewAuthorResponded)] = EventScope.ProjectScoped,
        [typeof(PullRequestReviewFollowThroughObserved)] = EventScope.ProjectScoped,
        [typeof(PullRequestReviewFollowThroughOpened)] = EventScope.ProjectScoped,
        [typeof(PullRequestReviewGateParked)] = EventScope.ProjectScoped,
        [typeof(PullRequestReviewLapOpened)] = EventScope.ProjectScoped,
        [typeof(PullRequestReviewMentionFollowUpSkipped)] = EventScope.ProjectScoped,
        [typeof(PullRequestReviewMentionObserved)] = EventScope.ProjectScoped,
        [typeof(PullRequestReviewVerdictDelivered)] = EventScope.ProjectScoped,
        [typeof(QuestionAsked)] = EventScope.ProjectScoped,
        [typeof(RemoteStackedParentObserved)] = EventScope.ProjectScoped,
        // A spike's own verdict (task: a spike is a run, not a walk) — a team-visible fact about
        // the task's own outcome, the same tier every other task-stream event here travels at.
        [typeof(SpikeConcluded)] = EventScope.ProjectScoped,
        [typeof(StackedCheckpointRebased)] = EventScope.ProjectScoped,
        [typeof(TaskAbandoned)] = EventScope.ProjectScoped,
        [typeof(TaskAdded)] = EventScope.ProjectScoped,
        [typeof(TaskAssigned)] = EventScope.ProjectScoped,
        [typeof(TaskAssigneeCleared)] = EventScope.ProjectScoped,
        [typeof(TaskAssigneeSet)] = EventScope.ProjectScoped,
        [typeof(TaskBranchPushed)] = EventScope.ProjectScoped,
        [typeof(TaskClaimed)] = EventScope.ProjectScoped,
        [typeof(TaskCompleted)] = EventScope.ProjectScoped,
        [typeof(TaskDependencyCompleted)] = EventScope.ProjectScoped,
        [typeof(TaskDependencyFailed)] = EventScope.ProjectScoped,
        [typeof(TaskDependencyRecovered)] = EventScope.ProjectScoped,
        [typeof(TaskFailed)] = EventScope.ProjectScoped,
        [typeof(TaskHandedBack)] = EventScope.ProjectScoped,
        [typeof(TaskHandoffNoted)] = EventScope.ProjectScoped,
        [typeof(TaskHolderReleased)] = EventScope.ProjectScoped,
        [typeof(TaskHolderTakenOver)] = EventScope.ProjectScoped,
        [typeof(TaskTakeRequested)] = EventScope.ProjectScoped,
        [typeof(TaskTakeRefused)] = EventScope.ProjectScoped,
        [typeof(TaskOffered)] = EventScope.ProjectScoped,
        [typeof(InteractiveClaimReturnedToPullRequest)] = EventScope.ProjectScoped,
        [typeof(TaskInteractiveClaimUnassigned)] = EventScope.ProjectScoped,
        [typeof(TaskMechanicalResolutionAttempted)] = EventScope.ProjectScoped,
        [typeof(TaskPlacementChanged)] = EventScope.ProjectScoped,
        [typeof(TaskPreApprovedSet)] = EventScope.ProjectScoped,
        [typeof(TaskPublished)] = EventScope.ProjectScoped,
        [typeof(TaskReopened)] = EventScope.ProjectScoped,
        [typeof(TaskRequeued)] = EventScope.ProjectScoped,
        [typeof(TaskResolved)] = EventScope.ProjectScoped,
        [typeof(TaskRetried)] = EventScope.ProjectScoped,
        [typeof(TaskReturnedToDraft)] = EventScope.ProjectScoped,
        [typeof(TaskReviewCapsOverridden)] = EventScope.ProjectScoped,
        [typeof(TaskPrivacySet)] = EventScope.ProjectScoped,
        // idea 8c5993c5: supersedes TaskPrivacySet for every write going forward — see its own doc.
        [typeof(TaskScopeSet)] = EventScope.ProjectScoped,
        [typeof(TaskRevised)] = EventScope.ProjectScoped,
        [typeof(TaskSessionCapOverridden)] = EventScope.ProjectScoped,
        [typeof(TaskUnassigned)] = EventScope.ProjectScoped,
        [typeof(TrackerAssignmentObserved)] = EventScope.ProjectScoped,
        [typeof(TrackerAssignmentReassigned)] = EventScope.ProjectScoped,
        [typeof(TrackerAssignmentWritten)] = EventScope.ProjectScoped,
        [typeof(WorkItemLinked)] = EventScope.ProjectScoped,
        [typeof(WorkItemPublicationCompleted)] = EventScope.ProjectScoped,
        [typeof(WorkItemPublicationDispatched)] = EventScope.ProjectScoped,
        [typeof(WorkItemPublicationRequested)] = EventScope.ProjectScoped,

        // The independent challenge of a draft (h9k task challenge). The request never leaves the node it was
        // made on, so the daemon of no other node can start a session for it and one that arrived by
        // replication would start nothing: node-scoped like the publication session marker below, and it
        // names no node because there is no other node to name. The dispatch and the recorded outcome are
        // team-visible facts about the task (a node can say where a challenge runs, and a verdict opens the
        // publish gate everywhere); the report's prose stays in a file on the running node.
        [typeof(DraftChallengeRequested)] = EventScope.NodeScoped,
        [typeof(DraftChallengeDispatched)] = EventScope.ProjectScoped,
        [typeof(DraftChallengeRecorded)] = EventScope.ProjectScoped,

        // A plan's refinement session (h9k plan start) on the task it refines, the DraftChallenge pair's shape: the
        // dispatch lets any node say where a session runs and end one that stood past the foreign-session ceiling, and
        // the outcome is a team-visible fact about the task whose prose stays in a file on the running node. Neither
        // names a plan, because a plan's own records never leave the node.
        [typeof(DraftRefinementDispatched)] = EventScope.ProjectScoped,
        [typeof(DraftRefinementRecorded)] = EventScope.ProjectScoped,

        // The feedback step: replicated, because the hold itself travels on the door events and every node of the owner must
        // read the same step state (a node that never saw the step begin would hold the task a second time).
        [typeof(FeedbackStepStarted)] = EventScope.ProjectScoped,
        [typeof(FeedbackCheckDispatched)] = EventScope.ProjectScoped,
        [typeof(FeedbackCheckRecorded)] = EventScope.ProjectScoped,
        [typeof(FeedbackStepRefinementBegun)] = EventScope.ProjectScoped,
        [typeof(FeedbackStepOutcomeRecorded)] = EventScope.ProjectScoped,

        // Hall9k.Domain.Features.Plan: a plan is a fact about one node's daemon and the drafts it is driving, and
        // it holds ids, phases, rounds, and closed outcomes only. Every plan event is node-scoped, so the outbox never
        // carries one and the inbox refuses one that arrives: that is what makes "no other node starts a session for a
        // plan" a fact of the registry rather than a rule a sweep has to keep.
        [typeof(PlanStarted)] = EventScope.NodeScoped,
        [typeof(PlanRefinementDispatched)] = EventScope.NodeScoped,
        [typeof(PlanChallengeRequested)] = EventScope.NodeScoped,
        [typeof(PlanDraftMoved)] = EventScope.NodeScoped,
        [typeof(PlanParked)] = EventScope.NodeScoped,
        [typeof(PlanResumed)] = EventScope.NodeScoped,
        [typeof(PlanDraftPublished)] = EventScope.NodeScoped,
        [typeof(PlanDraftAbandoned)] = EventScope.NodeScoped,
        [typeof(PlanPublished)] = EventScope.NodeScoped,
        [typeof(PlanCancelled)] = EventScope.NodeScoped,
        [typeof(PlanDiscoveryDispatched)] = EventScope.NodeScoped,
        [typeof(PlanDiscoveryParked)] = EventScope.NodeScoped,
        [typeof(PlanDraftsCut)] = EventScope.NodeScoped,
        [typeof(PlanSplitAccepted)] = EventScope.NodeScoped,
        [typeof(PlanStopped)] = EventScope.NodeScoped,
        [typeof(PlanTokensRecorded)] = EventScope.NodeScoped,

        // Records this process's own pid and start time (session/mechanics bookkeeping, the
        // same shape as RunProcessStarted below), not a team-visible work fact, so it stays
        // node-scoped rather than following the rest of this stream's own "every task event
        // travels" default (idea 202383dc's "drafts included" ruling is about which tasks
        // travel, not about a liveness marker no other node has any use for).
        [typeof(WorkItemPublicationSessionStarted)] = EventScope.NodeScoped,

        // Hall9k.Domain.Features.Run.Events — facts about the work (project-scoped) vs machine
        // mechanics (node-scoped), per the 2026-09-13 ruling.
        [typeof(AdvisoryReviewThreadsObserved)] = EventScope.ProjectScoped,
        // What analysis-only closeout reported on the pull request (task: while the interactive flag is on):
        // a team-visible observation, check names and counts only.
        [typeof(CloseoutReportRecorded)] = EventScope.ProjectScoped,
        [typeof(AgentSessionCompleted)] = EventScope.NodeScoped,
        [typeof(ChangesRequestedReviewerRerequested)] = EventScope.ProjectScoped,
        [typeof(CloseoutBudgetGranted)] = EventScope.ProjectScoped,
        [typeof(CloseoutParked)] = EventScope.ProjectScoped,
        [typeof(ContextSynthesisCompleted)] = EventScope.ProjectScoped,
        [typeof(ContextSynthesisDispatched)] = EventScope.ProjectScoped,
        [typeof(CopilotReviewUnavailable)] = EventScope.ProjectScoped,
        [typeof(ExternalInteractionLogged)] = EventScope.ProjectScoped,
        [typeof(ExternalReviewObserved)] = EventScope.ProjectScoped,
        // A gate's own process identity, the identical liveness-marker shape RunProcessStarted
        // and GateRetried already stay node-scoped for: no other node has any use for which pid
        // this node's own build or test process is running under.
        [typeof(GateEnded)] = EventScope.NodeScoped,
        [typeof(GateRetried)] = EventScope.NodeScoped,
        [typeof(GateStarted)] = EventScope.NodeScoped,
        [typeof(HumanThreadReplyParked)] = EventScope.ProjectScoped,
        [typeof(InteractiveSessionEnded)] = EventScope.NodeScoped,
        [typeof(InteractiveSessionStarted)] = EventScope.NodeScoped,
        // A reviewer's own local launch (idea b9b09779, piece 5), node-scoped for the same reason
        // the liveness markers above are and then some: every field on these is about one machine
        // — a pid, a port bound on that machine's loopback, a worktree path under that machine's
        // own home. Replicating them would put one member's filesystem layout on everybody else's
        // disk to describe a process nobody else can see, let alone end.
        [typeof(LocalLaunchFailed)] = EventScope.NodeScoped,
        [typeof(LocalLaunchPausedForHuman)] = EventScope.NodeScoped,
        [typeof(LocalLaunchResumed)] = EventScope.NodeScoped,
        [typeof(LocalLaunchRunning)] = EventScope.NodeScoped,
        [typeof(LocalLaunchStarted)] = EventScope.NodeScoped,
        [typeof(LocalLaunchStopped)] = EventScope.NodeScoped,
        [typeof(PreFinalPassRebaseRecoveryCompleted)] = EventScope.NodeScoped,
        [typeof(PreFinalPassRebaseRecoveryDispatched)] = EventScope.NodeScoped,
        [typeof(PrReviewConformanceCompleted)] = EventScope.ProjectScoped,
        [typeof(PrReviewConformanceDispatched)] = EventScope.ProjectScoped,
        [typeof(PrReviewDelivered)] = EventScope.ProjectScoped,
        [typeof(PrReviewPersonaReported)] = EventScope.ProjectScoped,
        [typeof(PrReviewPersonaSessionFailed)] = EventScope.ProjectScoped,
        [typeof(PrReviewPersonasSelected)] = EventScope.ProjectScoped,
        [typeof(PullRequestAutoMergeAttempted)] = EventScope.ProjectScoped,
        [typeof(PullRequestChangesRequested)] = EventScope.ProjectScoped,
        [typeof(PullRequestChecksFailed)] = EventScope.ProjectScoped,
        [typeof(PullRequestClosed)] = EventScope.ProjectScoped,
        [typeof(PullRequestConflictObserved)] = EventScope.ProjectScoped,
        [typeof(PullRequestMechanicalRebaseAttempted)] = EventScope.NodeScoped,
        [typeof(PullRequestMerged)] = EventScope.ProjectScoped,
        [typeof(PullRequestOpened)] = EventScope.ProjectScoped,
        [typeof(PullRequestRecordedOnFailedRun)] = EventScope.ProjectScoped,
        [typeof(PullRequestUpdated)] = EventScope.ProjectScoped,
        [typeof(ReviewBoundaryApproved)] = EventScope.ProjectScoped,
        [typeof(ReviewCompleted)] = EventScope.ProjectScoped,
        [typeof(ReviewDisagreementParked)] = EventScope.ProjectScoped,
        [typeof(ReviewDisagreementReplyDirected)] = EventScope.ProjectScoped,
        [typeof(ReviewDispatched)] = EventScope.ProjectScoped,
        [typeof(ReviewEndedByMerge)] = EventScope.ProjectScoped,
        [typeof(ReviewErrored)] = EventScope.ProjectScoped,
        [typeof(ReviewFeedbackReceived)] = EventScope.ProjectScoped,
        [typeof(ReviewFindingRouted)] = EventScope.ProjectScoped,
        [typeof(ReviewFixCompleted)] = EventScope.ProjectScoped,
        [typeof(ReviewFixDispatched)] = EventScope.ProjectScoped,
        [typeof(ReviewHumanFixApplied)] = EventScope.ProjectScoped,
        [typeof(ReviewParked)] = EventScope.ProjectScoped,
        [typeof(ReviewParkResolved)] = EventScope.ProjectScoped,
        [typeof(ReviewPassCompleted)] = EventScope.ProjectScoped,
        [typeof(ReviewRerequested)] = EventScope.ProjectScoped,
        [typeof(ReviewRerequestedAfterFixes)] = EventScope.ProjectScoped,
        [typeof(ReviewSettled)] = EventScope.ProjectScoped,
        [typeof(ReviewSkippedToPullRequest)] = EventScope.ProjectScoped,
        [typeof(ReviewBodyReplyPosted)] = EventScope.ProjectScoped,
        [typeof(ReviewBodyReplyRefused)] = EventScope.ProjectScoped,
        [typeof(ReviewThreadReplyPosted)] = EventScope.ProjectScoped,
        [typeof(ReviewThreadReplyRefused)] = EventScope.ProjectScoped,
        [typeof(ReviewReplyHeld)] = EventScope.ProjectScoped,
        [typeof(ReviewReplyWithheld)] = EventScope.ProjectScoped,
        [typeof(RunBranchPushed)] = EventScope.ProjectScoped,
        [typeof(ReviewThreadsTriaged)] = EventScope.ProjectScoped,
        [typeof(ReviewTrackConcluded)] = EventScope.ProjectScoped,
        [typeof(ReviewTrackReactivated)] = EventScope.ProjectScoped,
        [typeof(ReviewVerdictReprompted)] = EventScope.ProjectScoped,
        [typeof(RunBudgetExhausted)] = EventScope.ProjectScoped,
        [typeof(RunCompleted)] = EventScope.ProjectScoped,
        [typeof(RunDeliveredAutomatically)] = EventScope.ProjectScoped,
        [typeof(RunDispatched)] = EventScope.ProjectScoped,
        [typeof(RunFailed)] = EventScope.ProjectScoped,
        [typeof(RunHandoffRecorded)] = EventScope.ProjectScoped,
        // The host-coupled-gate permit's own start/clear, the identical liveness-marker shape
        // GateStarted/GateEnded already stay node-scoped for: no other node has any use for
        // which run on THIS node is waiting on, or holding, this node's own permit file
        // (#225).
        [typeof(RunHostCoupledGateWaitEnded)] = EventScope.NodeScoped,
        [typeof(RunHostCoupledGateWaitStarted)] = EventScope.NodeScoped,
        // The gate-set-acceptance wait's own start/clear (security review idea 6be68ee2,
        // process-injection finding 1), the identical liveness-marker shape the host-coupled-gate
        // wait pair immediately above stays node-scoped for: no other node has any use for which
        // run on THIS node is waiting on THIS node's own acceptance of a gate set.
        [typeof(RunGateSetAcceptanceWaitEnded)] = EventScope.NodeScoped,
        [typeof(RunGateSetAcceptanceWaitStarted)] = EventScope.NodeScoped,
        [typeof(RunKilled)] = EventScope.ProjectScoped,
        [typeof(RunLaunchHeld)] = EventScope.NodeScoped,
        // The account a run froze at dispatch, the hold its refusal put the run in, and that hold's resume all name a
        // connection that exists on this node alone; RunDispatched replicates, so none of them rides on it.
        [typeof(RunClaudeCodeAccountRecorded)] = EventScope.NodeScoped,
        [typeof(RunAccountHeld)] = EventScope.NodeScoped,
        [typeof(RunAccountHoldResumed)] = EventScope.NodeScoped,
        [typeof(RunPermissionDenialsRecorded)] = EventScope.ProjectScoped,
        [typeof(RunPhaseDelegated)] = EventScope.ProjectScoped,
        [typeof(RunProcessStarted)] = EventScope.NodeScoped,
        [typeof(RunRebasedOntoBase)] = EventScope.ProjectScoped,
        // Travels, as the Run aggregate's own second genesis (AggregateGenesisEventTypes.IsGenesis):
        // which run exists for which task and pull request is a fact about the work, the same
        // tier RunDispatched already travels at, not this node's own process or repair mechanics.
        // The event carries Id, TaskId, NodeId, OwnerId, PullRequestUrl, PullRequestNumber and
        // ReconstructedAt — no worktree, run directory, session or process id — so nothing here is
        // the kind of machine-local detail the node-scoped mechanics around it exist to keep home.
        // Two nodes can each independently mint one for the identical run id — CloseoutEngine's own
        // missing-run sweep is deliberately fleet-wide, not node-scoped — so EventReplicationInbox
        // refuses a genesis-classified event whose target stream already exists here rather than
        // appending a second genesis into an existing stream's own middle (independent pre-PR
        // review, cycle 1, adversarial lens, medium).
        [typeof(RunRecordReconstructed)] = EventScope.ProjectScoped,
        [typeof(RunResumed)] = EventScope.NodeScoped,
        [typeof(RunSessionErrorRetried)] = EventScope.NodeScoped,
        // Travels, unlike the local-repair mechanics around it: "the branch your run built is
        // gone and this run started over without it" is a fact about the work itself, and the
        // node most likely to care is the one whose own run left the branch behind
        // (#234).
        [typeof(RunStartedCleanAfterBranchGone)] = EventScope.ProjectScoped,
        [typeof(RunSuperseded)] = EventScope.ProjectScoped,
        [typeof(RunUnattendedExitFlagged)] = EventScope.NodeScoped,
        [typeof(RunUncommittedWorkRecoveryAttempted)] = EventScope.NodeScoped,
        [typeof(RunUncommittedWorkRecoveryCompleted)] = EventScope.NodeScoped,
        [typeof(SettlingGateRepairCapReached)] = EventScope.NodeScoped,
        [typeof(SettlingGateRepairCompleted)] = EventScope.NodeScoped,
        [typeof(SettlingGateRepairDispatched)] = EventScope.NodeScoped,
        [typeof(StackAssessmentCompleted)] = EventScope.NodeScoped,
        [typeof(StackAssessmentDispatched)] = EventScope.NodeScoped,
        [typeof(StackedPullRequestRetargeted)] = EventScope.ProjectScoped,
        [typeof(TokensRecorded)] = EventScope.ProjectScoped,
        [typeof(VerificationFailed)] = EventScope.ProjectScoped,
        [typeof(VerificationPassed)] = EventScope.ProjectScoped,
        // Recorded in place of VerificationPassed (task: a delivered diff that touches no
        // buildable or testable source skips the build and test gates) — the identical
        // team-visible fact about the run's own verification outcome, travelling at the same tier.
        [typeof(VerificationSkipped)] = EventScope.ProjectScoped,

        // Hall9k.Domain.Features.Project.Events — the project's own identity travels; its
        // settings split at M2a (idea 202383dc): ProjectSettingsChanged keeps every field for
        // replay but is node-scoped from here on (parallel caps, model choices, orchestrator
        // model, and this install's own filesystem paths — never leaked to another node), and the
        // new ProjectTeamSettingsChanged (the claim gate, branch template, backlog policy, review
        // settings, writing conventions) is what actually travels.
        [typeof(ProjectArchived)] = EventScope.ProjectScoped,
        [typeof(ProjectPurgeCancelled)] = EventScope.ProjectScoped,
        [typeof(ProjectPurgeScheduled)] = EventScope.ProjectScoped,
        [typeof(ProjectReactivated)] = EventScope.ProjectScoped,
        [typeof(ProjectRegistered)] = EventScope.ProjectScoped,
        [typeof(ProjectRenamed)] = EventScope.ProjectScoped,
        [typeof(ProjectSettingsChanged)] = EventScope.NodeScoped,
        [typeof(ProjectTeamSettingsChanged)] = EventScope.ProjectScoped,
        // This node's own vetting of a gate set (security review idea 6be68ee2, process-injection
        // finding 1): a fact about this install alone, never a team decision — a teammate's node
        // accepting a set says nothing about whether THIS node's operator has looked at it.
        [typeof(ProjectGateSetAccepted)] = EventScope.NodeScoped,
        // idea 202383dc, M2, Brian's ruling 2026-09-17: this install's own local mirror of the
        // project's ledger-derived key — a fact every install re-derives from the identical ledger
        // itself (h9k project join, h9k project assign-key), never a team decision to replicate.
        [typeof(ProjectKeyAssigned)] = EventScope.NodeScoped,

        // idea b9b09779, piece 6: a project's own prompt addenda are team-visible guidance, the
        // same tier as ProjectTeamSettingsChanged — travels once the distributed-team chain
        // replicates it, even though today the ledger (never this event) is what actually carries
        // an addendum to a fellow member's node.
        [typeof(ProjectPromptAddendumSet)] = EventScope.ProjectScoped,
        [typeof(ProjectPromptAddendumRemoved)] = EventScope.ProjectScoped,

        // idea b9b09779, piece 4: the run skill itself is the team-visible fact — one composed
        // document about a repository every member shares — so it travels at the same tier the
        // addenda above do. The two events around it do not: a request is one node's own ask for
        // work its own daemon will do, and a dispatch is that node's own session mechanics, both
        // the "this node's own process" side of the 2026-09-13 ruling. A failure stays with them:
        // it is a fact about one node's session, not about the repository (a peer whose own
        // discovery succeeded must not have its board read as failed).
        [typeof(ProjectRunSkillRecorded)] = EventScope.ProjectScoped,
        [typeof(ProjectRunSkillDiscoveryRequested)] = EventScope.NodeScoped,
        [typeof(ProjectRunSkillDiscoveryDispatched)] = EventScope.NodeScoped,
        [typeof(ProjectRunSkillDiscoveryFailed)] = EventScope.NodeScoped,
        // This node's own approval of exactly one run skill's parsed command steps (security
        // review idea 6be68ee2, process-injection finding 3) — a fact about this install alone,
        // the identical reasoning ProjectGateSetAccepted above already carries: an approval given
        // on one of an owner's nodes never silently covers another.
        [typeof(ProjectRunSkillStepsApproved)] = EventScope.NodeScoped,

        // GitHub access observed through this install's own connected account (idea 202383dc,
        // A2b): both are what THIS node's own gh call saw, through THIS node's own registered
        // credential, never a canonical team fact another node's differently-connected account
        // would reproduce identically — the same reasoning that keeps every Connection event
        // below node-scoped, applied to the project-stream events that ride on the identical gh
        // round trip.
        [typeof(ProjectGitHubAccessObserved)] = EventScope.NodeScoped,
        [typeof(ProjectGitHubCollaboratorsObserved)] = EventScope.NodeScoped,

        // idea 202383dc, T1: project membership is team-facing (the a2-team-half-walk-2026-09-13
        // ruling's own words), so it travels with this project's other project-scoped streams.
        [typeof(MemberVouched)] = EventScope.ProjectScoped,
        [typeof(MemberRemoved)] = EventScope.ProjectScoped,

        // Hall9k.Domain.Features.Owner — an owner's own cross-node identity.
        [typeof(OwnerRegistered)] = EventScope.OwnerScoped,
        [typeof(OwnerRootClaimed)] = EventScope.OwnerScoped,
        // task f53fecfd, criterion 4: reconciled locally from a live chain read, never from another
        // node's own event — the identical reasoning OwnerRootClaimed's own scope already carries.
        [typeof(OwnerRootVerified)] = EventScope.OwnerScoped,
        [typeof(OwnerSettingsChanged)] = EventScope.OwnerScoped,
        // idea 202383dc, T1: node vouches are owner-scoped — "other nodes learn them from the
        // files" (the ruling's own words), never from this event.
        [typeof(NodeVouched)] = EventScope.OwnerScoped,
        [typeof(NodeRevoked)] = EventScope.OwnerScoped,

        // Hall9k.Domain.Features.Node — this node's own identity, key, and holds ("holds" is
        // named node-scoped in idea 202383dc's own list).
        [typeof(NodeKeyRegistered)] = EventScope.NodeScoped,
        [typeof(NodeLaunchHoldCleared)] = EventScope.NodeScoped,
        [typeof(NodeLaunchHoldProbed)] = EventScope.NodeScoped,
        [typeof(NodeLaunchHoldRaised)] = EventScope.NodeScoped,
        [typeof(NodeLaunchHoldRunHeld)] = EventScope.NodeScoped,
        [typeof(NodeOwnerClaimed)] = EventScope.NodeScoped,
        [typeof(NodeRegistered)] = EventScope.NodeScoped,
        // idea 202383dc, M2b, task 9408d525: this node's own record of who invited it in — a fact
        // about this install alone, never a team fact, and meaningless read from another node.
        [typeof(NodeInviterRecorded)] = EventScope.NodeScoped,
        // idea 202383dc, M2a: this node's own switch-on point — never a team fact, and reading it
        // from another node would be meaningless (each node's own global sequence is local).
        [typeof(ReplicationSwitchedOn)] = EventScope.NodeScoped,
        // This node's own one-time gate-set-acceptance baseline marker (security review idea
        // 6be68ee2, process-injection finding 1) — the identical "never a team fact" reasoning
        // ReplicationSwitchedOn states immediately above.
        [typeof(ProjectGateAcceptanceBaselined)] = EventScope.NodeScoped,
        // Idea 93c1d24d, card 2: this node's own record that its daemon told its person a newer
        // release exists. Whether a release is newer depends on the version this node runs, so it is
        // never a team fact, and another node reading it would be told about a release it may
        // already have installed.
        [typeof(ReleaseNoticeIssued)] = EventScope.NodeScoped,

        // Hall9k.Domain.Features.Orchestrator — idea 89471598, piece 1: whether an orchestrator
        // window is up for a project is a fact about one machine's own process table, and no
        // other node can check it or act on it. The identical reasoning InteractiveSessionStarted
        // and RunProcessStarted already stay node-scoped for, applied to the window over the
        // project rather than to a run's own session.
        [typeof(OrchestratorLaunched)] = EventScope.NodeScoped,
        [typeof(OrchestratorShutDown)] = EventScope.NodeScoped,
        [typeof(OrchestratorLost)] = EventScope.NodeScoped,

        // Hall9k.Domain.Features.Courier — idea 89471598, piece 3: a courier only ever delivers
        // to an orchestrator window on the machine it was spawned on (piece 1's presence is
        // itself unreplicated for the identical reason), so a courier run is a fact about this
        // node alone.
        [typeof(CourierRunDispatched)] = EventScope.NodeScoped,
        [typeof(CourierRunCompleted)] = EventScope.NodeScoped,
        [typeof(CourierTokensRecorded)] = EventScope.NodeScoped,

        // Hall9k.Domain.Features.PrReviewPreflight — idea 6be68ee2: a verdict is read back only by
        // the gate on the node that ran the pre-flight. These were once project-scoped, but
        // PrReviewPreflightDispatched was never a genesis, so every receiver held them and none
        // ever read a peer's verdict; a node that claims the task runs its own pre-flight.
        [typeof(PrReviewPreflightDispatched)] = EventScope.NodeScoped,
        [typeof(PrReviewPreflightCompleted)] = EventScope.NodeScoped,
        [typeof(PrReviewPreflightAbandoned)] = EventScope.NodeScoped,
        [typeof(PrReviewPreflightReclaimed)] = EventScope.NodeScoped,
        [typeof(PrReviewPreflightProcessStarted)] = EventScope.NodeScoped,

        // Hall9k.Domain.Features.Message — idea 202383dc, M1a: messages are ephemeral, ruled
        // 2026-09-13 ("read receipts and bookmark announcements are dead ... messages are
        // ephemeral"). Every message and inbox event stays on the node that appended it; only
        // project-scoped facts (the task or idea a message is about) ever travel, and never
        // through a message itself.
        [typeof(MessageQueued)] = EventScope.NodeScoped,
        [typeof(MessageSent)] = EventScope.NodeScoped,
        [typeof(MessageSendFailed)] = EventScope.NodeScoped,
        [typeof(MessageResent)] = EventScope.NodeScoped,
        [typeof(MessageReceived)] = EventScope.NodeScoped,
        [typeof(MessageHandled)] = EventScope.NodeScoped,
        [typeof(InboxCursorAdvanced)] = EventScope.NodeScoped,
        [typeof(InboxSenderIgnored)] = EventScope.NodeScoped,
        [typeof(InboxSenderVouched)] = EventScope.NodeScoped,

        // This install's own permanent legacy-adoption decision (LegacyMessageAdoptionAssigned's
        // own doc) — a purely local migration bookkeeping fact about which of THIS node's own
        // projects claimed the pre-M2 backlog, never a team-visible fact another node's own sweep
        // would reach identically, the identical reasoning every other message event above already
        // carries.
        [typeof(LegacyMessageAdoptionAssigned)] = EventScope.NodeScoped,

        // Hall9k.Domain.Features.Trust — this node's own message sweep's own sighting of a
        // writer its ledger chain read could not verify (idea 202383dc, T1 criterion 3). The
        // identical reasoning the message events just above already carry: this is a local
        // observation the sweep persists so h9k status can name the writer without a live
        // ledger walk, never a team-visible fact replicated from here — every other node's own
        // sweep reaches the identical conclusion by reading the ledger itself.
        [typeof(UnverifiedLedgerWriteObserved)] = EventScope.NodeScoped,
        [typeof(UnverifiedLedgerWriteResolved)] = EventScope.NodeScoped,
        // idea 6be68ee2, PR B of the succession chain: this node's own message sweep's own
        // sighting of a root-key rotation live in a project's own ledger, and of one no longer
        // live once an earlier-ranked key voids it — the identical reasoning
        // UnverifiedLedgerWriteObserved above already carries, never a team-visible fact
        // replicated from here, since every other node's own sweep reaches the identical
        // conclusion by reading the ledger itself.
        [typeof(RootRotationObserved)] = EventScope.NodeScoped,
        [typeof(RootRotationRevoked)] = EventScope.NodeScoped,
        // task b7d8222e: this node's own copy of one project's trust-chain labels, recomputed by
        // this node's own message sweep — the identical "this node's own local read" reasoning
        // UnverifiedLedgerWriteObserved above already carries, never a team fact another node's
        // differently-timed sweep would reproduce identically.
        [typeof(ProjectMemberLabelsObserved)] = EventScope.NodeScoped,

        // Hall9k.Domain.Features.Invite — idea 202383dc, T2: an invite's own plaintext secret is
        // kept only in the minting node's own store, never the ledger and never replicated; the
        // ledger's owners/<root>/invites/<id>.yaml file (hash, claim, role, expiry, spent) is the
        // team-visible fact, written and updated directly by ILedger, never through this stream.
        [typeof(InviteMinted)] = EventScope.NodeScoped,
        [typeof(InviteSpent)] = EventScope.NodeScoped,

        // The sweep's own record of which projects an invite's vouch write already landed into —
        // this node's sole "already mine" signal (independent pre-PR review, cycle 6, adversarial
        // lens, high), never replicated for the same reason as the other two.
        [typeof(InviteProjectVouched)] = EventScope.NodeScoped,

        // The sweep's own record of which losing nodes it already sent a spent-invite notice to
        // (idea 6be68ee2) — this node's sole dedup signal, never replicated for the same reason as
        // the rest of this stream.
        [typeof(InviteLossNotified)] = EventScope.NodeScoped,

        // idea 6be68ee2, companion 1bb803e1: an owner-act hold is the root's own local record of an
        // owner-role member write it is holding for its own human to approve — keyed by the
        // owner-act-request message's own stream id, this root's alone, never replicated (the
        // identical "this node's own local read" reasoning the rest of this stream already carries).
        [typeof(OwnerActHeld)] = EventScope.NodeScoped,
        [typeof(OwnerActApproved)] = EventScope.NodeScoped,
        [typeof(OwnerActHoldExpired)] = EventScope.NodeScoped,

        // Hall9k.Domain.Features.Connection — a node's own registered credential; never
        // replicated (Guid tokens and gh CLI logins are inherently local to the machine).
        [typeof(ConnectionRegistered)] = EventScope.NodeScoped,
        [typeof(ConnectionReregistered)] = EventScope.NodeScoped,
        [typeof(ConnectionTrackerIdentityObserved)] = EventScope.NodeScoped,
        [typeof(ConnectionGitHubIdentityObserved)] = EventScope.NodeScoped,
        // A claude-code connection's observed email and its refused state name a directory and an account
        // on this machine alone (task d5c94f15), so they stay here with the rest of the stream.
        [typeof(ConnectionClaudeCodeAccountObserved)] = EventScope.NodeScoped,
        [typeof(ConnectionClaudeCodeAccountRefused)] = EventScope.NodeScoped,
        [typeof(ConnectionClaudeCodeAccountCleared)] = EventScope.NodeScoped,

        // Hall9k.Domain.Features.Epic — a work-organization concept over tasks; team-visible.
        [typeof(EpicAdded)] = EventScope.ProjectScoped,
        [typeof(EpicClosed)] = EventScope.ProjectScoped,
        [typeof(EpicLinkedToJira)] = EventScope.ProjectScoped,

        // Hall9k.Domain.Features.Idea — idea 202383dc: "task and idea streams travel, drafts
        // included", each with a private flag that stops travel until cleared (an M2 concern,
        // not a different scope).
        [typeof(IdeaArchived)] = EventScope.ProjectScoped,
        [typeof(IdeaAssignedToProject)] = EventScope.ProjectScoped,
        // Who holds an idea (card D of idea 8d0b724b): travels with the idea, so every node that
        // holds a copy judges a conclude or archive by the same assignee.
        [typeof(IdeaAssigneeCleared)] = EventScope.ProjectScoped,
        [typeof(IdeaAssigneeSet)] = EventScope.ProjectScoped,
        [typeof(IdeaCaptured)] = EventScope.ProjectScoped,
        [typeof(IdeaConcluded)] = EventScope.ProjectScoped,
        [typeof(IdeaDiscarded)] = EventScope.ProjectScoped,
        [typeof(IdeaPrivacySet)] = EventScope.ProjectScoped,
        // idea 8c5993c5: supersedes IdeaPrivacySet for every write going forward — see its own doc.
        [typeof(IdeaScopeSet)] = EventScope.ProjectScoped,
        [typeof(IdeaPromoted)] = EventScope.ProjectScoped,
        [typeof(IdeaRevised)] = EventScope.ProjectScoped,
        [typeof(IdeaTaskCut)] = EventScope.ProjectScoped,
        // The tracker item an idea was captured from: travels with the idea at the idea's own scope,
        // so every node that holds a copy shows the same link and judges the one-item-one-idea guard alike.
        [typeof(IdeaWorkItemLinked)] = EventScope.ProjectScoped,
        // The idea-side half of a spike's own verdict (task: a spike is a run, not a walk) —
        // provenance of a team-visible fact, the same tier IdeaTaskCut already travels at.
        [typeof(IdeaSpikeConcluded)] = EventScope.ProjectScoped,

        // Hall9k.Domain.Features.Decision and .Learning — idea d805fd8b, piece 1: a binding
        // decision and a run-earned lesson are team-visible knowledge about the work, the same
        // tier the Task and Idea streams already travel at, so the TYPE is project-scoped and
        // M2a's outbound flush carries it. The per-record half of the same rule is not spelled
        // here and cannot be: this registry classifies a type, and each record carries its own
        // KnowledgeScope. An owner-scoped one names no project at all, so
        // ReplicationProjectResolver resolves it to a null ProjectId, which never equals the
        // project any outbox is flushing for — it stays on the node that recorded it, which is
        // exactly what this piece's own acceptance criterion asks for. Widening an owner-scoped
        // record to the rest of that owner's fleet is backlog 55's work, not this piece's.
        [typeof(DecisionRecorded)] = EventScope.ProjectScoped,
        [typeof(DecisionSuperseded)] = EventScope.ProjectScoped,
        [typeof(LearningRecorded)] = EventScope.ProjectScoped,
        [typeof(LearningRetired)] = EventScope.ProjectScoped,
    };

    /// <summary>The classified event types, for a completeness test to enumerate against.</summary>
    public static IReadOnlyCollection<Type> KnownEventTypes => [.. Classifications.Keys];

    public static EventScope ClassificationOf(Type eventType) =>
        Classifications.TryGetValue(eventType, out EventScope scope)
            ? scope
            : throw new InvalidOperationException(
                $"Event type {eventType.FullName} is not classified in {nameof(EventScopeRegistry)}. " +
                "Every event type travels project-scoped, stays node-scoped, or stays owner-scoped " +
                "(idea 202383dc) — add it there before it ships.");
}
