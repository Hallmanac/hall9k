using System.Text.Json.Serialization;
using Hall9k.Domain.Features.Connection;
using Hall9k.Domain.Features.Run.Events;
using Hall9k.Domain.Infrastructure.Extensions;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Infrastructure.Storage;
using Hall9k.Domain.Shared.ValueObjects;
using JasperFx.Events;
using Marten.Events.Aggregation;

namespace Hall9k.Domain.Features.Run.Projections;

public sealed class RunDetails : IJsonOnDeserialized
{
    public Guid Id { get; set; }
    public Guid TaskId { get; set; }
    public Guid NodeId { get; set; }
    /// <summary>The physical daemon that actually dispatched this run. See <see cref="RunDispatched.DispatchingNodeId"/>'s own doc for why this can differ from <see cref="NodeId"/>.</summary>
    public Guid DispatchingNodeId { get; set; }
    public Guid OwnerId { get; set; }
    public int LeaseGeneration { get; set; }
    public Guid SessionId { get; set; }
    public string WorktreePath { get; set; } = string.Empty;
    public string Branch { get; set; } = string.Empty;
    /// <summary>
    /// The primary session's own recorded name, from <see cref="RunDispatched.SessionName"/>.
    /// Ordinarily a later <see cref="RunResumed"/> leaves this unchanged, since a resume
    /// re-enters the same session rather than starting a differently-named one — but a stream
    /// written before <see cref="RunDispatched.SessionName"/> existed carries no recorded name
    /// here, so the resuming spawn computes and records a fallback of its own
    /// (<see cref="RunResumed.SessionName"/>), which then updates this field to match the name
    /// the live process actually answers to. Blank on a stream written before either field
    /// existed and never since resumed.
    /// </summary>
    public string SessionName { get; set; } = string.Empty;
    /// <summary>
    /// Where this run's artifacts lived at dispatch, as recorded on <see cref="RunDispatched"/>.
    /// A task's directory can move across the <c>tasks</c>/<c>tasks/_archive</c> boundary and
    /// back after dispatch (backlog 51, PLAN.md §16 #84), so this is a dispatch-time record, not
    /// a live pointer — resolve it through <see cref="RunPaths.ResolveCurrentDirectory"/> before
    /// use rather than trusting it verbatim. A stream written before the field existed falls back
    /// to <see cref="RunPaths.GlobalDirectory"/> — the same place its files have always actually
    /// been.
    /// </summary>
    public string RunDirectory { get; set; } = string.Empty;
    /// <summary>The pull request's base branch as read at dispatch, for a pr-review run only. See <see cref="RunDispatched"/>'s own doc for why.</summary>
    public string? PrReviewBaseRefName { get; set; }
    /// <summary>Mirrors <see cref="RunAggregate.PrReviewMentionCommentId"/> — non-null marks this run as a bounded mention follow-up lap rather than an ordinary pr-review run.</summary>
    public string? PrReviewMentionCommentId { get; set; }
    /// <summary>Mirrors <see cref="RunAggregate.PrReviewPersonasRequested"/>.</summary>
    public List<ReviewPersona> PrReviewPersonasRequested { get; set; } = [];
    /// <summary>Mirrors <see cref="RunAggregate.PrReviewPersonasRan"/>.</summary>
    public List<ReviewPersona> PrReviewPersonasRan { get; set; } = [];
    /// <summary>Mirrors <see cref="RunAggregate.PrReviewPersonasSkipped"/>.</summary>
    public List<ReviewPersona> PrReviewPersonasSkipped { get; set; } = [];
    /// <summary>Mirrors <see cref="RunAggregate.PrReviewPersonasFellBackToEngineer"/>.</summary>
    public bool PrReviewPersonasFellBackToEngineer { get; set; }
    /// <summary>Mirrors <see cref="RunAggregate.PrReviewPersonasReported"/> — which personas' findings are in.</summary>
    public List<ReviewPersona> PrReviewPersonasReported { get; set; } = [];
    /// <summary>Mirrors <see cref="RunAggregate.PrReviewPersonaSessionFailures"/>, keyed by session slug.</summary>
    public Dictionary<string, ReviewPersonaSessionFailure> PrReviewPersonaSessionFailures { get; set; } = [];
    /// <summary>Mirrors <see cref="RunAggregate.PrReviewForkSkippedPersonas"/>.</summary>
    public List<ReviewPersona> PrReviewForkSkippedPersonas { get; set; } = [];
    /// <summary>Mirrors <see cref="RunAggregate.PrReviewForkSkipReason"/>.</summary>
    public string? PrReviewForkSkipReason { get; set; }
    /// <summary>Mirrors <see cref="RunAggregate.PrReviewDocsOnlySkippedPersonas"/>.</summary>
    public List<ReviewPersona> PrReviewDocsOnlySkippedPersonas { get; set; } = [];
    /// <summary>Mirrors <see cref="RunAggregate.PrReviewDocsOnlySkipReason"/>.</summary>
    public string? PrReviewDocsOnlySkipReason { get; set; }
    /// <summary>Mirrors <see cref="RunAggregate.PrReviewPermissionDenials"/>, keyed by session slug.</summary>
    public Dictionary<string, List<PermissionDenial>> PrReviewPermissionDenials { get; set; } = [];
    /// <summary>
    /// The branch this run's work sits on top of — its worktree's start point, its diff and review
    /// range, and the base its pull request targets. Blank for every run based on the project's own
    /// base branch, which is all of them but a stacked child's (task: a stacked pull-request edge
    /// exists as an explicit opt-in dependency). Read through <see cref="BaseBranchOr"/>.
    /// </summary>
    public string BaseBranch { get; set; } = string.Empty;
    /// <summary>See <see cref="Events.RunDispatched"/>'s own doc — this branch's fork point as observed, blank when nothing was.</summary>
    public string BaseCommit { get; set; } = string.Empty;
    /// <summary>
    /// The branch this run meant to resume and could not find on either side, so it was cut fresh
    /// from <see cref="BaseBranch"/> instead (<see cref="Events.RunStartedCleanAfterBranchGone"/>).
    /// Null for every run that resumed what it meant to and every run that never meant to resume
    /// anything, which is nearly all of them. Read with
    /// <see cref="StartedCleanAfterGoneBranchWasForeignNodes"/>, which says whether the lost work
    /// was another node's.
    /// </summary>
    public string? StartedCleanAfterGoneBranch { get; set; }
    /// <summary>
    /// The branch the fresh worktree was actually cut from instead, always spelled out — unlike
    /// <see cref="BaseBranch"/>, whose blank means "the project's own". Null whenever
    /// <see cref="StartedCleanAfterGoneBranch"/> is.
    /// </summary>
    public string? StartedCleanFromBaseBranch { get; set; }
    /// <summary>The worktree layer's own sentence for why that branch could not be resumed, carried verbatim. Null whenever <see cref="StartedCleanAfterGoneBranch"/> is.</summary>
    public string? StartedCleanAfterGoneBranchReason { get; set; }
    /// <summary>See <see cref="Events.RunStartedCleanAfterBranchGone.ResumedForeignNode"/>. Meaningless while <see cref="StartedCleanAfterGoneBranch"/> is null, and never cleared independently of it.</summary>
    public bool StartedCleanAfterGoneBranchWasForeignNodes { get; set; }
    public string ExecutorMode { get; set; } = string.Empty;
    /// <summary>The model the build session was spawned on (Decisions Log #33); Unknown for runs dispatched before the chain existed.</summary>
    public AgentModel Model { get; set; } = AgentModel.Unknown;
    /// <summary>The model of the latest review or fix session, so a tiered configuration stays visible per leg.</summary>
    public AgentModel ReviewModel { get; set; } = AgentModel.Unknown;
    /// <summary>
    /// Which pre-PR review stages this run got, resolved once at dispatch (see
    /// <see cref="RunDispatched.ReviewStageComposition"/>'s own doc). FullPipeline for a run
    /// dispatched before this field existed, the shape every run had then.
    /// </summary>
    public ReviewStageComposition ReviewStageComposition { get; set; } = ReviewStageComposition.FullPipeline;
    public RunState State { get; set; } = RunState.Unknown;
    /// <summary>
    /// Whether the park this run is in (<see cref="RunState.BudgetParked"/> or
    /// <see cref="RunState.LaunchHeld"/>, both shared by the build and the pipeline) was recorded by
    /// the daemon's pipeline rather than by the build. Each park decides it as it lands, through
    /// <see cref="RunState.DeliveredAfterPark"/>: <c>AgentSessionCompleted</c> sets it, but the
    /// daemon also appends that event when a build session exits on the usage limit, so it cannot be
    /// trusted on its own. <see cref="RunResumed"/> (a build session relaunched) clears it.
    /// </summary>
    public bool Delivered { get; set; }

    /// <summary>
    /// Whether the daemon's pipeline owns this run now: <see cref="RunState.IsPastBuild"/> read with
    /// <see cref="Delivered"/>. A method, not a property, so the document does not persist it.
    /// </summary>
    public bool IsPastBuild() => State.IsPastBuild(Delivered);

    /// <summary>
    /// Whether <paramref name="session"/> is one of the pipeline's own. Past the build the owner's
    /// driving session (<c>h9k task drive</c>, registered after deliver) is recorded beside them, and
    /// it is not something the daemon or <c>h9k run kill</c> may terminate, nor what a running gate or
    /// the stall clock is about. Before then the interactive session is the claim itself.
    /// </summary>
    public bool IsPipelineSession(ActiveSession session) => !IsPastBuild() || session.Role != AgentRole.Interactive;
    public int? ProcessId { get; set; }
    public DateTimeOffset? ProcessStartedAt { get; set; }
    /// <summary>
    /// Every agent session the run has in flight, as the stream last recorded it. Empty when the
    /// last thing recorded was a session ending, which is the honest reading of "nothing is
    /// running" — the run state alone cannot say (a run sits in UnderReview both while a pass
    /// reads and between passes).
    /// <para>
    /// A list rather than a slot, because a review cycle dispatches one pass per active track and
    /// both read at once (Decisions Log #59): each pass carries its own lens and its own process
    /// identity, so the phase line can say which track is still out and the display can observe
    /// each process rather than assert anything about it (Decisions Log #66). PID plus start time
    /// is a process identity (the reuse guard, log #2), and without both there is nothing safe to
    /// check. A document written before this shape existed carries no sessions and therefore reads
    /// as "no session observed", which is what it honestly is; a run still alive rewrites its
    /// document on its next event, so nothing needs backfilling. Origin incident (2026-08-22): the
    /// board said the lane was quiet while a fix agent was editing the worktree, and the
    /// orchestrator nearly rewrote history under it.
    /// </para>
    /// </summary>
    public List<ActiveSession> ActiveSessions { get; set; } = [];
    /// <summary>
    /// The gate actually running right now, when one is (task: a run whose verification gate is
    /// executing is reported as live work in progress, never as stalled with no session
    /// recorded). Null between gates and once the last configured gate has finished — see
    /// <see cref="Run.ActiveGate"/>'s own doc for why this is not simply another
    /// <see cref="ActiveSessions"/> entry: a gate is not an agent session, and nothing on this
    /// run's own stream ever writes to the agent stream file while one runs.
    /// </summary>
    public ActiveGate? ActiveGate { get; set; }
    /// <summary>
    /// The local launch a reviewer asked for on this run's own checkout, or null when none was
    /// ever started (idea b9b09779, piece 5). One slot rather than a list: a run has one worktree,
    /// two launches of it would race each other, and <c>h9k task run-local</c> refuses a second
    /// while this one is live — so the newest launch is the only one there is anything left to say
    /// about, and a stopped one stays here as the record that it ended and why.
    /// </summary>
    public LocalLaunchState? LocalLaunch { get; set; }
    /// <summary>
    /// When this run started waiting on the node-wide host-coupled-gate permit, or null when it
    /// is not waiting (task: at most one host-coupled gate runs on a node at a time —
    /// #225). Set by <see cref="Events.RunHostCoupledGateWaitStarted"/>, cleared
    /// by <see cref="Events.RunHostCoupledGateWaitEnded"/> — the identical start/clear shape
    /// <see cref="ActiveGate"/> already carries for a gate actually running, so
    /// <c>TaskPhaseComposer</c> can show the wait as this run's own phase rather than as silence.
    /// </summary>
    public DateTimeOffset? HostCoupledGateWaitStartedAt { get; set; }
    /// <summary>
    /// When this run started waiting because the fingerprint of the gates it captured at entry does
    /// not match what this node has accepted for the project (security review idea 6be68ee2,
    /// process-injection finding 1, the local half), or null when it is not waiting. Set by
    /// <see cref="Events.RunGateSetAcceptanceWaitStarted"/>, cleared by
    /// <see cref="Events.RunGateSetAcceptanceWaitEnded"/> — the identical start/clear shape
    /// <see cref="HostCoupledGateWaitStartedAt"/> carries, so <c>TaskPhaseComposer</c> shows this
    /// wait as the run's own phase too, and <c>AttentionComposer</c> shows it as needs-you, since
    /// unlike the host-coupled-gate permit wait nothing here resolves it but an operator.
    /// </summary>
    public DateTimeOffset? GateSetAcceptanceWaitStartedAt { get; set; }
    public string? PullRequestUrl { get; set; }
    public int? PullRequestNumber { get; set; }
    /// <summary>
    /// The base this run's pull request actually opened against, when that differs from
    /// <see cref="BaseBranch"/> — set only by <c>PullRequestOpener.ResolveOpenBaseAsync</c>'s own
    /// fallback: the parent branch this run recorded was already gone from origin at open time, so
    /// the pull request opened against the project's own base branch instead
    /// (<c>DaemonLogEvents.StackedParentBranchGoneAtPullRequestOpen</c>, the 2003 warning that
    /// fires alongside it). <see cref="BaseBranch"/> is left exactly as recorded either way — it is
    /// a declaration of what this branch was built on, not of where its pull request opened, and
    /// the replay that drops the parent's commits still reads it to know the parent's branch is the
    /// one going away. This field exists so a grandchild's own stacked checkpoint, reading this run
    /// as ITS parent's, can tell a genuinely merged-elsewhere parent from one GitHub already
    /// retargeted this same way — without needing a live GitHub call to learn it
    /// (<c>StackedParentWatch</c>'s own doc has the full account; task eec9096d, 2026-09-15). Blank
    /// on every ordinary run, and blank here even for an ordinary stacked child whose own retarget
    /// happens through the ordinary closeout path rather than this fallback.
    /// <para>
    /// Set here either by this run's own <c>PullRequestOpened</c> (the run that actually hit the
    /// fallback), or carried forward at dispatch from the run before this one when this run resumes
    /// an already-open branch instead — <c>RunDispatched.OpenedAgainstBaseBranch</c>, populated
    /// through <c>StackedBaseResolver.ResumedBase</c> exactly as <see cref="BaseBranch"/> and
    /// <see cref="BaseCommit"/> already are. Without that carry-forward the field lived only on the
    /// one run that appended <c>PullRequestOpened</c>, so it read blank on every later run of the
    /// same task — including a follow-up's own <c>PullRequestUpdated</c>, which never sets it — the
    /// moment the parent got so much as one follow-up (independent pre-PR review, cycle 1,
    /// conformance lens).
    /// </para>
    /// </summary>
    public string? OpenedAgainstBaseBranch { get; set; }
    /// <summary>
    /// When this run's own pull request was opened or, for a follow-up run, when its own push
    /// landed — from <see cref="Events.PullRequestOpened.OpenedAt"/> / <see cref="Events.PullRequestUpdated.UpdatedAt"/>.
    /// Not refreshed by a mechanical rebase's own force-push (<see cref="LastMechanicalRebaseAt"/>
    /// is that anchor instead) — this field names only this run's own opener call. Null for a run
    /// that never reached a push (still building, or one recorded before this field existed).
    /// </summary>
    public DateTimeOffset? PullRequestPushedAt { get; set; }
    public DateTimeOffset? PullRequestMergedAt { get; set; }

    /// <summary>
    /// When this run's pull request was recorded merged, using GitHub's own timestamp when it
    /// reported one (<see cref="PullRequestMergedAt"/>) and falling back to this node's own
    /// observation time when it did not — the same <c>MergedAt ?? ObservedAt</c> fallback
    /// <see cref="Hall9k.Domain.Features.Tasks.Queries.TaskPassageQuery"/> already uses. A
    /// pre-approved run's own automatic merge always appends <see cref="Events.PullRequestMerged"/>
    /// with a null <c>MergedAt</c> (nothing re-reads GitHub's timestamp after the merge call), so
    /// <see cref="PullRequestMergedAt"/> alone cannot answer "did this run's pull request merge" —
    /// only "did GitHub report when". This field always gets a value the moment a
    /// <see cref="Events.PullRequestMerged"/> event lands, which is what lets a display that only
    /// needs to know a merge happened, not GitHub's exact timestamp for it, find the case this
    /// pane exists for (independent pre-PR review, cycle 3, both lenses).
    /// </summary>
    public DateTimeOffset? PullRequestMergeObservedAt { get; set; }

    /// <summary>The cycle the review loop was in when <see cref="Events.ReviewEndedByMerge"/> observed the pull request already merged — null for every run that never short-circuited this way.</summary>
    public int? ReviewEndedByMergeAtCycle { get; set; }

    /// <summary><see cref="Events.ReviewEndedByMerge"/>'s own draft task naming the stranded delta, when this run's worktree carried commits the merge never included.</summary>
    public Guid? ReLandDraftTaskId { get; set; }

    public List<string> FailingChecks { get; set; } = [];
    public int UnresolvedReviewThreads { get; set; }
    /// <summary>
    /// How many of <see cref="UnresolvedReviewThreads"/> a human started (Decisions Log #62).
    /// Null when the observation predates counting reviewers other than Copilot — an
    /// unrecorded breakdown, never a claimed zero.
    /// </summary>
    public int? UnresolvedHumanReviewThreads { get; set; }
    /// <summary>The last errored review observed — the monitor's dedup key: one re-request per errored review.</summary>
    public string? ErroredReviewUrl { get; set; }
    /// <summary>
    /// The last quota-refused Copilot review observed — the monitor's dedup key: recorded once,
    /// never re-requested (Brian's ruling, 2026-09-16 morning). <c>ExternalReviewState.Unavailable</c>
    /// is the self-correcting live read for the Delivered phase and attention lines; this field is
    /// the durable one <c>h9k task show</c> names on the run, and never clears once set, exactly
    /// like <see cref="ErroredReviewUrl"/> never does.
    /// </summary>
    public string? CopilotReviewUnavailableUrl { get; set; }
    /// <summary>Copilot's own reason text for the refusal named by <see cref="CopilotReviewUnavailableUrl"/>.</summary>
    public string? CopilotReviewUnavailableReason { get; set; }
    /// <summary>When the refusal named by <see cref="CopilotReviewUnavailableUrl"/> was first recorded; null until one is.</summary>
    public DateTimeOffset? CopilotReviewUnavailableAt { get; set; }
    /// <summary>
    /// The post-PR review watcher's latest read of Copilot's review state (Landed,
    /// RequestedPending, Stale, None, or Unknown) — what the Delivered phase line names as
    /// "awaiting Copilot review", "Copilot review landed", "Copilot reviewed an earlier
    /// commit", or "awaiting human review". Unknown covers a run recorded before this
    /// observation existed, a sweep that has not landed yet, and a sweep that read a Copilot
    /// review it could not compare against the head commit — none of which the phase treats
    /// as different from a quiet pull request.
    /// </summary>
    public ExternalReviewState ExternalReviewState { get; set; } = ExternalReviewState.Unknown;
    /// <summary>Every review thread Copilot's review opened, resolved or not, as of the last observation.</summary>
    public int ExternalReviewThreadCount { get; set; }
    /// <summary>
    /// Whether the provider's CI picture was still incomplete as of the last observation
    /// (Decisions Log #89, pre-PR review cycle 3). False means only that the provider had a
    /// complete CI answer at that moment (pre-PR review, cycle 4) — not that the sweep went on to
    /// read past failing checks or unresolved threads, or that none were found: a parked run
    /// records this and returns before ever reaching those reads.
    /// <para>
    /// True no longer implies the review-feedback reads were skipped either, which it did when this
    /// field's first readers were written: the pending-checks short-circuit used to sit ahead of
    /// them, and since Decisions Log #164 it yields to them. A run resting in
    /// AwaitingReview with this true has had its unresolved threads read; what is still unread is
    /// the CI result, and <see cref="ExternalReviewChecksPendingSince"/> is how long that has been
    /// the case.
    /// </para>
    /// </summary>
    public bool ExternalReviewChecksPending { get; set; }
    /// <summary>
    /// When the provider's CI picture was FIRST observed still incomplete on the current run, and
    /// null the moment an observation reads it complete — how long a check has been pending, which
    /// is what the Delivered surfaces say instead of offering the pendingness itself as the reason
    /// nothing is happening (Decisions Log #164; origin: a teammate's project, whose
    /// .NET Framework check sat pending for nine hours after its hosted agent died, and the phase
    /// line all night said only that its checks may still be reporting). Set on the transition INTO
    /// pending and never refreshed by a later sweep that merely confirms the same still-pending
    /// picture — the same anchoring <see cref="CopilotReviewRequestPendingSince"/> uses, and for the
    /// same reason: a duration measured from the most recent confirming sweep would always read as
    /// minutes however long the check had really been stuck.
    /// </summary>
    public DateTimeOffset? ExternalReviewChecksPendingSince { get; set; }
    /// <summary>
    /// GitHub's own review-decision verdict as last observed (task: a task can be published
    /// pre-approved) — display only, see <see cref="Events.ExternalReviewObserved.ReviewDecision"/>'s
    /// own doc for why the merge gate itself never reads this copy.
    /// </summary>
    public string? ExternalReviewDecision { get; set; }
    /// <summary>Every login with a review request outstanding as last observed, Copilot included — display only, same reasoning as <see cref="ExternalReviewDecision"/>.</summary>
    public List<string> ExternalOutstandingReviewerLogins { get; set; } = [];
    /// <summary>
    /// The subset of <see cref="ExternalOutstandingReviewerLogins"/> that is not Copilot, as last
    /// observed — the display-side twin of <c>PullRequestSnapshot.HasOutstandingHumanReviewer</c>
    /// (task: a task can be published pre-approved), folded here because the Copilot-detection
    /// table lives only in the daemon (<c>GitHubPullRequestInspector.IsCopilotLogin</c>) and the
    /// CLI cannot reference it: filtering once, when the observation is recorded, keeps the CLI's
    /// own "waiting on human approval" read consistent with the daemon's actual merge gate rather
    /// than duplicating (and risking diverging from) the classification (independent pre-PR
    /// review, cycle 1, both lenses).
    /// </summary>
    public List<string> ExternalOutstandingHumanReviewerLogins { get; set; } = [];
    /// <summary>
    /// The human reviewers whose standing verdict requests changes, as last observed (task: the
    /// people a pull request is waiting on are named, and pre-approval gains a mode that waits for
    /// human review) — display only, same reasoning as <see cref="ExternalReviewDecision"/>. Empty
    /// covers both "nobody requested changes" and an observation recorded before this was
    /// collected, so it is read alongside <see cref="ExternalReviewDecision"/> rather than as a
    /// standalone claim: a decision of <c>CHANGES_REQUESTED</c> with nothing here means the
    /// verdict was observed but its author was not.
    /// </summary>
    public List<string> ExternalChangesRequestedByLogins { get; set; } = [];
    /// <summary>
    /// Whether a human review had ever been requested on the pull request as of the last
    /// observation — the fact <see cref="Hall9k.Domain.Features.Tasks.PreApprovalMode.AfterHumanReview"/>
    /// holds the merge on, and what <c>h9k task show</c> renders under that mode. Null before any
    /// sweep recorded it, and on a stream written before it was collected: unknown, never "nobody
    /// was ever asked".
    /// </summary>
    public bool? ExternalHumanReviewEverRequested { get; set; }
    /// <summary>
    /// The ever-requested human reviewers whose standing verdict is not an approval of the pull
    /// request's current head, as last observed — exactly who the after-human-review merge gate is
    /// still waiting on, recorded so the display names the same people the daemon's own gate holds
    /// for. An entry may be a requested TEAM (<c>team:&lt;slug&gt;</c>), which GitHub exposes by
    /// slug and no login; it is the team that was asked, and a standing approval of the head from
    /// anybody is what clears it. Display only, same reasoning as
    /// <see cref="ExternalReviewDecision"/>.
    /// </summary>
    public List<string> ExternalHumanReviewersAwaitingApprovalLogins { get; set; } = [];
    /// <summary>
    /// When Copilot's review request was first observed still pending, null once it lands, goes
    /// stale, or clears — the bounded settle-window anchor (task: a task can be published
    /// pre-approved): a requested review that never arrives within
    /// <c>Hall9k.Daemon.DaemonOptions.CopilotReviewSettleWindow</c> of this timestamp parks
    /// the run instead of waiting forever. Set the moment <see cref="ExternalReviewState"/> first
    /// transitions TO <see cref="ExternalReviewState.RequestedPending"/>, so a run whose Copilot
    /// review has sat pending across many quiet sweeps still measures from the original ask, not
    /// the most recent sweep that merely confirmed it.
    /// </summary>
    public DateTimeOffset? CopilotReviewRequestPendingSince { get; set; }
    /// <summary>Whether the daemon's own last merge attempt (task: a task can be published pre-approved) succeeded; null until one is tried.</summary>
    public bool? LastAutoMergeSucceeded { get; set; }
    /// <summary>Why the last automatic merge attempt failed; null on a clean attempt or before one is tried.</summary>
    public string? LastAutoMergeFailureReason { get; set; }
    /// <summary>When the last automatic merge attempt was made; null until one is.</summary>
    public DateTimeOffset? LastAutoMergeAttemptedAt { get; set; }
    /// <summary>Whether closeout's mechanical rebase-before-reopen fast path last applied cleanly and pushed; null until one is attempted.</summary>
    public bool? LastMechanicalRebaseSucceeded { get; set; }
    /// <summary>Whether the last stacked retarget attempt actually moved the pull request's base; null until one is tried. See <see cref="Events.StackedPullRequestRetargeted"/>.</summary>
    public bool? LastStackedRetargetSucceeded { get; set; }
    /// <summary>What that retarget attempt did, or why it could not — the sentence h9k task show reads back.</summary>
    public string? LastStackedRetargetDetail { get; set; }
    /// <summary>When the last stacked retarget was attempted; null until one is.</summary>
    public DateTimeOffset? LastStackedRetargetAt { get; set; }
    /// <summary>What the last mechanical rebase attempt actually did or why it fell back — see <see cref="Events.PullRequestMechanicalRebaseAttempted"/>.</summary>
    public string? LastMechanicalRebaseDetail { get; set; }
    /// <summary>The branch's new head after the last mechanical rebase's clean push; null on a fallback.</summary>
    public string? LastMechanicalRebasePushedCommit { get; set; }
    /// <summary>When the last mechanical rebase attempt was made; null until one is.</summary>
    public DateTimeOffset? LastMechanicalRebaseAt { get; set; }
    /// <summary>What followed the last mechanical rebase's fallback; null on a clean push or an attempt recorded before the fact existed. See <see cref="MechanicalRebaseFallback"/>.</summary>
    public MechanicalRebaseFallback? LastMechanicalRebaseFallback { get; set; }
    /// <summary>Whether the last conflict observed was a replay conflict rather than GitHub's CONFLICTING read. See <see cref="PullRequestConflictObserved.ReplayConflict"/>.</summary>
    public bool LastConflictWasReplay { get; set; }
    /// <summary>Whether the mandatory final full pass's own pre-flight rebase last found nothing to do (task: a run rebases its branch onto the current base branch); null until one is attempted. See <see cref="Events.RunRebasedOntoBase"/>.</summary>
    public bool? LastPreFinalPassRebaseWasNoOp { get; set; }
    /// <summary>Whether the last non-no-op pre-final-pass rebase needed the recovery session rather than applying cleanly on its own.</summary>
    public bool LastPreFinalPassRebaseRecovered { get; set; }
    /// <summary>The base commit the branch was rebased from, as of the last pre-final-pass rebase attempt.</summary>
    public string? LastPreFinalPassRebaseFromCommit { get; set; }
    /// <summary>The base commit the branch was rebased onto, as of the last pre-final-pass rebase attempt.</summary>
    public string? LastPreFinalPassRebaseOntoCommit { get; set; }
    /// <summary>What the last pre-final-pass rebase attempt actually did.</summary>
    public string? LastPreFinalPassRebaseDetail { get; set; }
    /// <summary>When the last pre-final-pass rebase attempt was made; null until one is.</summary>
    public DateTimeOffset? LastPreFinalPassRebaseAt { get; set; }
    /// <summary>
    /// Whether the run's current park (if any) is a disputed pre-final-pass rebase conflict
    /// (task: a run rebases its branch onto the current base branch) — the discriminator
    /// <c>AttentionComposer</c> and <c>ReviewResolveCommand</c> need to route the lever
    /// (`--needs-fixes`, never `--merge-ready`) to this park rather than the ordinary one, since
    /// unlike <see cref="Hall9k.Domain.Features.Tasks.FollowUpKind.Rebase"/>'s cycle-0 dispute
    /// this one carries no task-level fact to key on. Set when the recovery session disputes, and
    /// cleared once the park resolves.
    /// </summary>
    public bool ParkedOnRebaseRecoveryDispute { get; set; }
    /// <summary>
    /// Whether the run's current park (if any) is a spent Settling-gate repair round cap (task: a
    /// pre-final-pass rebase that applies cleanly but breaks the mandatory gate gets a repair lap
    /// inside the same run instead of failing it) — mirrors <see cref="ParkedOnRebaseRecoveryDispute"/>
    /// for the identical reason: this park rules on a gate failure, not a review finding, so it
    /// must not ride into a later review prompt as a settled ruling on the diff the way
    /// <see cref="ReviewParkResolutions"/> otherwise records every park. Set when the cap is
    /// reached, cleared once the park resolves.
    /// </summary>
    public bool ParkedOnSettlingGateRepairCap { get; set; }
    /// <summary>True once this run has dispatched its one read-only stack-assessment session. See <see cref="RunAggregate.HasDispatchedStackAssessment"/>'s own doc.</summary>
    public bool HasDispatchedStackAssessment { get; set; }
    /// <summary>Which git-shape park the one stack assessment this run ever dispatches was raised for. See <see cref="Events.StackAssessmentDispatched"/>.</summary>
    public string? LastStackAssessmentParkKind { get; set; }
    /// <summary>The verdict the assessment reached: aligned, replay, or undecidable. See <see cref="Events.StackAssessmentCompleted"/>.</summary>
    public string? LastStackAssessmentVerdict { get; set; }
    /// <summary>The assessment's own evidence block, attached to a second park's reason text on the same run rather than a second dispatch.</summary>
    public string? LastStackAssessmentEvidence { get; set; }
    /// <summary>
    /// Whether the current park is a changes-requested lap's disagreement park (task: a
    /// changes-requested pull-request review from a human becomes a fix lap) — mirrors
    /// <see cref="RunAggregate.ParkedOnReviewDisagreement"/> so <c>AttentionComposer</c> can lead
    /// with the lever that actually applies here: the three reply choices, which is the question
    /// this park is asking and which no other park takes. Set when a lap disagrees, cleared once
    /// the park resolves.
    /// </summary>
    public bool ParkedOnReviewDisagreement { get; set; }
    /// <summary>When a human last granted this run's task a fresh closeout budget (h9k pr resolve, Decisions Log #80, backlog 45); null until one lands.</summary>
    public DateTimeOffset? HumanGrantedAt { get; set; }
    /// <summary>Errored-review re-requests issued for this run; adds to the task's CloseoutAttempts against the shared budget.</summary>
    public int ReviewRerequestCount { get; set; }
    /// <summary>
    /// Countersign re-requests issued after this run pushed its fixes (Decisions Log #62).
    /// Its own counter, deliberately beside the closeout budget rather than inside it: the
    /// cap is summed across the task's runs, and at most one is ever issued per run.
    /// </summary>
    public int ReviewRerequestsAfterFixes { get; set; }
    /// <summary>
    /// Logins the platform itself has asked to review this run's pull request (Decisions Log
    /// #80, backlog 45) — excluded from CloseoutEngine.HasHumanEngagement's pending-review-
    /// request signal so the platform's own re-request is never read back as a human's.
    /// </summary>
    public List<string> RequestedReviewerLogins { get; set; } = [];
    public long InputTokens { get; set; }
    /// <summary>Input served from the prompt cache — priced apart from fresh input, so counted apart.</summary>
    public long CacheReadInputTokens { get; set; }
    /// <summary>Input written into the prompt cache — priced apart from fresh input, so counted apart.</summary>
    public long CacheCreationInputTokens { get; set; }
    public long OutputTokens { get; set; }
    /// <summary>As reported by the agent result, never recomputed from the token counts.</summary>
    public decimal? CostUsd { get; set; }
    public List<string> FailedGates { get; set; } = [];
    /// <summary>
    /// The gate whose one infrastructure-classified retry is in flight, from the last
    /// <see cref="GateRetried"/> the stream carries — null once the run's verification
    /// resolves. Read back on adoption (backlog 53, Copilot review on PR #36): the retry
    /// budget lives only in <c>VerificationRunner.VerifyAsync</c>'s local state, so a daemon
    /// that dies between the retry's <see cref="GateRetried"/> commit and the gate's
    /// resolution would otherwise resume with no memory of the retry already spent, and the
    /// daemon's startup adoption sweep could grant the same gate a second one.
    /// </summary>
    public string? PendingGateRetry { get; set; }
    /// <summary>Pre-PR review loop (log #24): which round of review the run is on, from 1.</summary>
    public int ReviewCycle { get; set; }
    /// <summary>
    /// The shape <see cref="ReviewCycle"/>'s dispatch took (task: review cycles after the first) —
    /// <see cref="ReviewMode.Discovery"/> by default, including for every run recorded before this
    /// field existed. What <c>h9k task show</c> and the daemon log read to tell the story of why a
    /// cycle dispatched one reviewer instead of two, or why the loop kept running past the point it
    /// looked converged.
    /// </summary>
    public ReviewMode ReviewCycleMode { get; set; } = ReviewMode.Discovery;
    public ReviewVerdict LastReviewVerdict { get; set; } = ReviewVerdict.Unknown;
    /// <summary>
    /// Every human verdict this run's review park has ever taken, oldest first — kept as history
    /// rather than overwritten the way <see cref="LastReviewVerdict"/> is, so a later review pass
    /// can be handed what was already settled instead of re-raising it fresh (task: review
    /// prompts carry prior rulings). A run can park and resolve more than once.
    /// </summary>
    public List<ReviewParkResolution> ReviewParkResolutions { get; set; } = [];
    /// <summary>
    /// Every human CHANGES_REQUESTED review this run's closeout has observed on its pull request,
    /// oldest first (task: a changes-requested pull-request review from a human becomes a fix
    /// lap) — the reviewer, when they submitted, how many findings they left, and the review's own
    /// link. One entry per read, not per review: closeout re-reads a review its last lap did not
    /// satisfy, so the same url can land here more than once, and <c>h9k task show</c> renders one
    /// row per review with the later reads counted on it rather than one row per entry.
    /// </summary>
    public List<ChangesRequestedReviewObservation> ChangesRequestedReviewObservations { get; set; } = [];
    /// <summary>
    /// Every disagreement a changes-requested fix lap on this run parked rather than answering
    /// itself, oldest first and never cleared: this is history, not the live park (that is
    /// <see cref="RunAggregate.ParkedDisagreements"/>, which the resolve command reads and which
    /// empties the moment the park is resolved). <c>h9k task show</c> renders these under the
    /// review each one names.
    /// </summary>
    public List<ReviewDisagreement> ChangesRequestedDisagreements { get; set; } = [];
    /// <summary>
    /// What the implementer directed be said back, one entry per <c>h9k review resolve</c> that
    /// answered a disagreement park, oldest first. Paired with
    /// <see cref="ChangesRequestedDisagreements"/> by nothing but order and time — deliberately,
    /// since one resolve directs whatever the park held rather than a single finding.
    /// </summary>
    public List<ReviewDisagreementReplyDirection> ChangesRequestedReplyDirections { get; set; } = [];
    /// <summary>
    /// Every reply a review-feedback lap on this run drafted for a thread a PERSON opened and
    /// parked rather than posting (task: a review-feedback follow-up never answers a human
    /// reviewer in the owner's name on its own), oldest first and never cleared — history, the
    /// same way <see cref="ChangesRequestedDisagreements"/> is, while the live park lives on
    /// <see cref="RunAggregate.ParkedDisagreements"/>. Kept apart from that list so
    /// <c>h9k task show</c> can render these under a heading that is true of them: they answer no
    /// changes-requested review, because there was none.
    /// </summary>
    public List<ReviewDisagreement> HumanThreadReplyDrafts { get; set; } = [];
    /// <summary>
    /// Every in-thread reply a session on this run put through <c>h9k pr reply</c>, oldest first.
    /// The audit trail that makes the posting path's one self-reported input checkable: the
    /// disposition each reply claimed, against the thread's provider-observed author kind.
    /// </summary>
    public List<ReviewThreadReplyRecord> ReviewThreadRepliesPosted { get; set; } = [];
    /// <summary>
    /// Every reply the posting path refused because it was aimed at a human's thread on a decline
    /// or a route with no resolved park behind it, oldest first. Non-empty means a session tried
    /// to answer a person in the owner's name and the platform stopped it — worth seeing on the
    /// board, not only in the run log.
    /// </summary>
    public List<RefusedThreadReplyRecord> RefusedHumanThreadReplies { get; set; } = [];
    /// <summary>
    /// Every top-level comment a session on this run put through <c>h9k pr reply --review</c>
    /// to answer a review body, oldest first: the review-body sibling of
    /// <see cref="ReviewThreadRepliesPosted"/>.
    /// </summary>
    public List<ReviewBodyReplyRecord> ReviewBodyRepliesPosted { get; set; } = [];
    /// <summary>
    /// Every decline or route the posting path refused to send onto a person's review body,
    /// oldest first. Each is GitHub's own report of a review, taken by the command when it ran, so
    /// the park draws its reply choices from these and never from a review url a session wrote.
    /// </summary>
    public List<RefusedReviewBodyReplyRecord> RefusedReviewBodyReplies { get; set; } = [];
    /// <summary>
    /// Every fix reply the posting path held for the daemon to post after its push, oldest first,
    /// with what became of each (task: a review-feedback lap's fix reply posts only after the
    /// platform's push has moved the pull request's head). A reply still waiting here has reached
    /// nobody; <c>h9k task show</c> lists the ones that never posted so the owner can read what
    /// the lap would have claimed.
    /// </summary>
    public List<HeldReplyRecord> HeldReplies { get; set; } = [];
    /// <summary>
    /// Origin's tip for the branch just before the platform's push, from the first
    /// <see cref="Events.RunBranchPushed"/>; null until a push step has recorded one. The held fix
    /// replies judge whether the push moved the pull request's head against it.
    /// </summary>
    public string? PushStartedFromSha { get; set; }
    /// <summary>The tip that push left, from the same <see cref="Events.RunBranchPushed"/>.</summary>
    public string? PushedTipSha { get; set; }
    /// <summary>
    /// The unresolved threads a person opened that closeout read as asking nothing, beside a
    /// review from that same person requesting no change — the FYI beside an approval, which buys
    /// no follow-up lap (task: a review-feedback follow-up never answers a human reviewer in the
    /// owner's name on its own). Replaced, not appended, on each
    /// <see cref="Events.AdvisoryReviewThreadsObserved"/>: it is the latest read's answer, not a
    /// running total, and a thread whose next comment does ask something drops out of it on the
    /// sweep that reads it. Empty for every run whose pull request has none.
    /// </summary>
    public List<string> AdvisoryHumanReviewThreadIds { get; set; } = [];

    /// <summary>
    /// What closeout last reported on this run's pull request while the task's interactive flag was on
    /// (<see cref="CloseoutReportRecorded"/>), or null when it reported nothing or the report was cleared.
    /// The status row and <c>h9k task show</c> read it; it is the latest read's answer, not a history.
    /// </summary>
    public CloseoutReport? CloseoutReport { get; set; }
    /// <summary>
    /// Every thread a resolve-review-threads follow-up on this run has triaged, oldest first
    /// (task: every review thread on a pull request gets a triage disposition before any fix
    /// work): fix, decline (with the session's own evidence), or route. One entry per thread per
    /// follow-up run — a thread left open after a decline can be triaged again on a later
    /// follow-up, and both entries stay, since this is history rather than a live park. Kept for
    /// measurement (the decline rate across the run's whole life); <c>h9k task show</c> instead
    /// renders <see cref="LastReviewThreadOutcomes"/>, since the phase line answers "what happened
    /// last time", not a running total.
    /// </summary>
    public List<ReviewThreadOutcome> ReviewThreadOutcomes { get; set; } = [];
    /// <summary>
    /// Only the most recent follow-up's own triage — replaced, not appended, on each
    /// <see cref="Events.ReviewThreadsTriaged"/> — because <c>h9k task show</c>'s phase line labels
    /// this "last triage" and a running total across every follow-up this run has ever had would
    /// make that label false the moment a second triage lands. <see cref="ReviewThreadOutcomes"/>
    /// is where the full history still lives. Also read by <c>CloseoutEngine</c>, which is not a
    /// display concern: a later sweep excludes a thread from its dispatch decision when it is both
    /// still unresolved and named here (among the human-authored subset) with a Decline or Route
    /// disposition, so this field decides whether a follow-up is dispatched at all, not only what
    /// a phase line prints (Decisions Log #159's dispatch-suppression clause).
    /// </summary>
    public List<ReviewThreadOutcome> LastReviewThreadOutcomes { get; set; } = [];
    /// <summary>
    /// Every <see cref="Events.ExternalInteractionLogged"/> this run's agents have recorded,
    /// oldest first (the escape-hatch invariant, idea fcaded0b's design rulings 4 and 5): whatever
    /// outside interaction an agent had, logged unconditionally through <c>h9k task log-interaction</c>
    /// rather than left to transcript prose. A human-directed entry here is what
    /// <see cref="Hall9k.Daemon.Review.ReviewEngine"/> hands forward into a later review pass
    /// through the same settled-rulings surface <see cref="ReviewParkResolutions"/> already rides
    /// in on (Decisions Log #88).
    /// </summary>
    public List<ExternalInteractionRecord> ExternalInteractions { get; set; } = [];
    /// <summary>
    /// Every <see cref="Events.RunPhaseDelegated"/> this run has recorded, oldest first (design
    /// ruling R6, idea fcaded0b's design rulings, Take the Wheel epic 9272e514's slice 10): an
    /// operator holding this task interactively dispatched a contractor build agent for one
    /// phase rather than leaving the wheel. A task can be delegated more than once across a
    /// single interactive claim's lifetime — delegate, re-enter, delegate again — so this is a
    /// history, the same shape <see cref="ExternalInteractions"/> already is.
    /// </summary>
    public List<PhaseDelegation> PhaseDelegations { get; set; } = [];
    /// <summary>
    /// How the review loop ended (Decisions Log #63): Clean when a reviewer read the final tip
    /// and found nothing, Settled when the severity gate, scope routing, or a human's park
    /// resolution ended it. Unknown while the loop runs, and Unknown forever for a run whose
    /// review was already in flight before tracks existed — that is an honest gap, not a
    /// clean bill of health.
    /// </summary>
    public ReviewSettlement ReviewSettlement { get; set; } = ReviewSettlement.Unknown;
    /// <summary>
    /// The manual override that sent this run straight to its pull request (<c>h9k task skip-to-pr</c>),
    /// or null when none was recorded, which is every run on a stream that predates the event. Scoped
    /// to this run: a later run of the same task has its own view and starts with null.
    /// </summary>
    public ReviewSkipRecord? ReviewSkip { get; set; }
    /// <summary>Residual findings the loop fixed without a reviewer ever reading the fix (log #63).</summary>
    public int ReviewResidualsFixed { get; set; }
    /// <summary>Residual findings routed to draft bug tasks instead of fixed in this pull request (log #63).</summary>
    public int ReviewResidualsRouted { get; set; }
    /// <summary>Residual findings meant for a draft bug task that could not be created — no draft exists for these (log #63).</summary>
    public int ReviewResidualsRoutingFailed { get; set; }
    /// <summary>Ride-alongs never folded into a fix session the run dispatched for another reason (Decisions Log #87).</summary>
    public int ReviewResidualsRideAlong { get; set; }
    /// <summary>
    /// <see cref="ReviewResidualsRideAlong"/> named rather than merely counted (independent pre-PR
    /// review, cycle 2, conformance finding): each entry's severity and location, so a reader of
    /// the pull request body or <c>h9k task show</c> can identify what actually rode along. Empty
    /// for a run settled before this field existed even when the count above is non-zero — an
    /// honest gap, not a reconstruction of history nobody recorded.
    /// </summary>
    public List<ReviewRideAlongFinding> ReviewRideAlongFindings { get; set; } = [];
    /// <summary>
    /// Fix-dispositioned findings never handed to a fix session at all — the opposite fact from
    /// <see cref="ReviewResidualsRideAlong"/> (Decisions Log #87, adversarial review, the routed
    /// finding that opened this task): the platform had already decided one of these had to be
    /// fixed here, but the track carrying it was still active when the run settled, typically a
    /// human resolving a capped park with <c>h9k review resolve --merge-ready</c>.
    /// </summary>
    public int ReviewResidualsUnfixed { get; set; }
    /// <summary>
    /// <see cref="ReviewResidualsUnfixed"/> named rather than merely counted, the same reason
    /// <see cref="ReviewRideAlongFindings"/> names its own tally: each entry's severity and
    /// location, so a reader of the pull request body or <c>h9k task show</c> can identify what
    /// was left unfixed rather than learning only how many findings were. Empty for a run settled
    /// before this field existed even when the count above is non-zero — an honest gap, not a
    /// reconstruction of history nobody recorded.
    /// </summary>
    public List<ReviewUnfixedFinding> ReviewUnfixedFindings { get; set; } = [];
    /// <summary>
    /// Whether the most recently dispatched fix session ran on the review role's model instead
    /// of the fix role's, because it repeated an earlier fix round's own findings
    /// (task: a second fix round over the same findings). Automatic once the repeated findings
    /// clear: the next fix round's own comparison simply stops matching, so this reads false
    /// again with no separate reset.
    /// </summary>
    public bool LastFixSessionEscalated { get; set; }
    /// <summary>Non-null exactly when <see cref="LastFixSessionEscalated"/> is true.</summary>
    public string? LastFixSessionEscalationReason { get; set; }
    /// <summary>
    /// The review cycle the escalated fix session actually dispatched in — recorded separately
    /// from <see cref="ReviewCycle"/> because that field advances on the next review pass while
    /// this one must keep naming the dispatch it was observed on.
    /// </summary>
    public int LastFixSessionEscalationCycle { get; set; }
    public string? FailureReason { get; set; }

    /// <summary>
    /// Mirrors <see cref="Events.RunFailed.FailedDuringPullRequestOpen"/> — whether THIS run's own
    /// failure was <c>PullRequestOpener</c>'s own (task: a run that
    /// failed only at pull-request opening resumes at that step on retry). <c>RunLauncher</c> reads
    /// it, on the run <see cref="Hall9k.Domain.Features.Tasks.Projections.TaskDetails.FailedRunId"/>
    /// names, to decide whether a retry can skip straight to re-opening the pull request instead of
    /// dispatching a fresh build and review pipeline over an unchanged, already-reviewed tree.
    /// </summary>
    public bool FailedDuringPullRequestOpen { get; set; }

    /// <summary>
    /// True when THIS run itself is the shortcut dispatch <see cref="Events.RunDispatched.ResumedReviewSettlement"/>
    /// marks (task: a run that failed only at pull-request opening resumes at that step on retry) —
    /// a run that never spawns a build session at all and goes straight to
    /// <see cref="Hall9k.Daemon.Execution.PullRequestOpener"/>. <c>RunSupervisor.AdoptOrphansAsync</c>
    /// reads it to tell this shape apart from an ordinary dispatch that crashed before
    /// <c>RunProcessStarted</c> ever recorded a process: both read as
    /// <see cref="RunState.Dispatched"/> with a null <see cref="ProcessId"/>, but only the ordinary
    /// shape actually needs the full build-and-review pipeline redone — this one needs the same
    /// <see cref="FailedDuringPullRequestOpen"/> flag its own failure would have carried had
    /// <c>OpenAsync</c> itself recorded it, so the next retry can still take the shortcut instead of
    /// losing it to a daemon restart (independent pre-PR review, cycle 1, adversarial lens). False
    /// for every other dispatch shape, including a stream written before this field existed.
    /// </summary>
    public bool ResumedAtPullRequestOpen { get; set; }

    /// <summary>
    /// True when this run is a resume at pull-request-open whose failed predecessor had an answer at the
    /// human gate on its record (<see cref="ResumedReviewSettlement.HumanGateAnswered"/>). Such a run runs no
    /// review pass and so records no answer of its own; this is how a later retry still sees the approval.
    /// </summary>
    public bool ResumedHumanGateAnswered { get; set; }

    /// <summary>
    /// The reason recorded when the closeout monitor observed this run's pull request closed
    /// without a merge. Named rather than written twice, because a reader has to be able to tell
    /// that case apart from every other way a run reaches <see cref="RunState.Failed"/>: it is the
    /// one where putting the pull request back under watch achieves nothing, and the attention
    /// line composes a different lever for it.
    /// </summary>
    public const string PullRequestClosedWithoutMerge = "Pull request closed without merge.";

    /// <summary>
    /// The reason recorded when a build-session error-result retry's own resumed spawn could
    /// not happen (missing task/project docs, or the resume itself throwing) — named apart from
    /// the plain <c>"Agent reported an error result."</c> a genuine second consecutive agent
    /// error still uses, so a reader (<c>h9k task show</c>'s session-error-retries line among
    /// them) does not have to guess which one happened from indistinguishable text (independent
    /// pre-PR review, cycle 1, adversarial finding: AGENTS.md's "never guess at unobserved
    /// facts" applies to a reader inferring an agent's own second failure from a machinery
    /// failure that never gave the agent a chance to run at all).
    /// </summary>
    public const string ErrorResultRetryCouldNotResume = "The error-result retry could not be resumed.";

    /// <summary>
    /// The reason recorded when a pull request mention's own follow-up session crossed its hard
    /// turn cap (<c>PrReviewMentionFollowUpMaxTurns</c>) before finishing — named apart from the
    /// plain <c>"Agent reported an error result."</c> a genuine agent error still uses, and
    /// recorded directly rather than through the ordinary error-result retry, because that
    /// retry's own resume carries no turn cap for a mention-minted task (its
    /// <c>TaskConstraints</c> is always null), so letting it fall through would spend the cap
    /// once and then run the resumed session with no limit at all.
    /// </summary>
    public const string MentionFollowUpTurnBudgetExhausted =
        "The mention follow-up's own turn budget was crossed before it could finish. Retry the task to dispatch a fresh follow-up.";

    /// <summary>Why closeout was handed to the human — parked is a waiting state, not a failure.</summary>
    public string? ParkedReason { get; set; }
    /// <summary>
    /// When this run last entered <see cref="RunState.LaunchHeld"/> (task: a session that exits
    /// at once with no work done is treated as the node failing to launch sessions) — the sort
    /// key <c>LaunchHoldEngine</c> reads to find the oldest held run to probe next, mirroring how
    /// a budget-parked run needs no such field because <c>TokenBudgetRetryEngine</c> retries
    /// every one of them each sweep rather than picking just one.
    /// </summary>
    public DateTimeOffset? LaunchHeldAt { get; set; }

    /// <summary>
    /// Whether this run recorded its Claude Code account at dispatch (<see cref="RunClaudeCodeAccountRecorded"/>).
    /// False for a run dispatched before the binding existed, which runs under the default login.
    /// </summary>
    public bool ClaudeCodeAccountRecorded { get; set; }

    /// <summary>The claude-code connection this run is frozen to, or null for the default login.</summary>
    public Guid? ClaudeCodeConnectionId { get; set; }

    /// <summary>
    /// The claude-code connection whose refusal is holding this run (<see cref="RunAccountHeld"/>), or null when
    /// it is not held for an account. Read only together with <see cref="RunState.LaunchHeld"/>: the node-wide
    /// hold skips a run this names, and the account monitor resumes it once that connection is cleared.
    /// </summary>
    public Guid? AccountHeldConnectionId { get; set; }

    /// <summary>
    /// The state this run was in when its account's refusal first held it, so the resume re-enters there: the
    /// gates for a run held while <see cref="RunState.Verifying"/>, the review loop for one held while
    /// <see cref="RunState.UnderReview"/>, and the primary session otherwise. A second refusal while still held
    /// keeps the first value.
    /// </summary>
    public RunState? AccountHeldFromState { get; set; }
    /// <summary>
    /// Whether the review park just recorded in <see cref="ParkedReason"/> is one where granting
    /// <c>--needs-fixes</c> cannot clear the park (a per-track cap-0 takeover park, a
    /// final-full-pass cap-0 park, or the lifetime-budget park) — mirrors
    /// <see cref="ReviewParked.NeedsFixesOffersNoProgress"/> so <c>h9k status</c>'s lever agrees
    /// with the park text instead of offering a verdict that cannot actually resolve this park,
    /// whether or not it dispatches a fix session on the way to re-parking.
    /// </summary>
    public bool ParkedNeedsFixesOffersNoProgress { get; set; }
    /// <summary>
    /// Whether the park just recorded in <see cref="ParkedReason"/> is interactive mode's own
    /// routine boundary gate rather than a disputed finding or a cap/budget park (task: interactive
    /// mode becomes a recorded property of the task) — mirrors
    /// <see cref="RunAggregate.ParkedIsInteractiveGate"/> so <c>h9k status</c>'s lever can lead with
    /// <c>h9k review proceed</c> instead of only <c>h9k review resolve</c>.
    /// </summary>
    public bool ParkedIsInteractiveGate { get; set; }

    /// <summary>
    /// Whether the park in <see cref="ParkedReason"/> is the task's human gate
    /// (<see cref="RunAggregate.ParkedIsHumanGate"/>), so <c>h9k status</c> and <c>h9k task next</c>
    /// offer the gate's choices rather than an interactive-mode boundary's.
    /// </summary>
    public bool ParkedIsHumanGate { get; set; }

    /// <summary>
    /// When the human gate was last answered on this run and by whom
    /// (<see cref="RunAggregate.HumanGateAnsweredAt"/>), for <c>h9k task show</c> to name. Null when it
    /// was never answered, and also after a skip to the pull request, which is recorded on
    /// <see cref="ReviewSkip"/> instead and never sets this.
    /// </summary>
    public DateTimeOffset? HumanGateAnsweredAt { get; set; }

    /// <summary>See <see cref="HumanGateAnsweredAt"/>.</summary>
    public Guid? HumanGateAnsweredByOwnerId { get; set; }
    /// <summary>
    /// Every human <c>h9k review proceed</c> this run has ever recorded, oldest first — the
    /// settled-rulings surface's (#88) third source, alongside <see cref="ReviewParkResolutions"/>
    /// and <see cref="ExternalInteractions"/> (task: interactive mode becomes a recorded property
    /// of the task).
    /// </summary>
    public List<BoundaryApprovalRecord> BoundaryApprovals { get; set; } = [];
    /// <summary>
    /// Every fix the human applied by hand at interactive mode's review-verdict-to-fix boundary on
    /// this run (<c>h9k review fixed</c>, task: a human at the wheel takes the fix role herself),
    /// oldest first — the settled-rulings surface's (#88) fourth source, alongside
    /// <see cref="ReviewParkResolutions"/>, <see cref="ExternalInteractions"/> and
    /// <see cref="BoundaryApprovals"/>. An entry with a <see cref="HumanFixRecord.NoChangeReason"/>
    /// is the one that carries text a later review pass is told to treat as settled; an ordinary
    /// entry says only that a human, not a fix session, wrote the commits this cycle re-reads.
    /// </summary>
    public List<HumanFixRecord> HumanFixes { get; set; } = [];
    /// <summary>
    /// Whether this run handed anything down at true closeout, and when not, why (Decisions Log
    /// #36). Unknown on every run that has not closed out yet, and on streams written before
    /// handoffs existed — those replay as Unknown rather than as a reconstruction.
    /// </summary>
    public HandoffOutcome HandoffOutcome { get; set; } = HandoffOutcome.Unknown;
    /// <summary>The bounded handoff text a dependent's context is built from; null when the outcome records an absence.</summary>
    public string? HandoffSummary { get; set; }
    /// <summary>Synthesis sessions dispatched to condense this run's own blockers' handoffs (log #36).</summary>
    public int ContextSynthesisSessions { get; set; }
    /// <summary>
    /// Whether the last synthesis pass produced a usable document. Read alongside
    /// <see cref="ContextSynthesisSessions"/>: zero sessions means the fan-in never warranted
    /// one, while a session with this false means the pass could not deliver and the run
    /// started on the raw handoffs instead.
    /// </summary>
    public bool ContextSynthesized { get; set; }
    public DateTimeOffset DispatchedAt { get; set; }
    public bool IsFollowUp { get; set; }
    /// <summary>See <see cref="RunDispatched"/>'s own doc — true only for <c>h9k task start</c>'s own claim.</summary>
    public bool IsDeliberateHeadlessStart { get; set; }
    /// <summary>
    /// Set by <see cref="Events.RunUnattendedExitFlagged"/> when a deliberate headless start
    /// exited with nobody watching and what the platform found was not something it could
    /// honestly deliver on the operator's behalf (task: a do-now session launched by h9k task
    /// start is caught within seconds) — names the state found: uncommitted files, no commits
    /// beyond the base branch, the wrong branch checked out, git itself unobservable, the process
    /// vanishing without ever reporting a result, or the agent reporting a plain error — for
    /// <c>TaskPhaseComposer</c> and <c>AttentionComposer</c> to surface, alongside
    /// <see cref="ExitedUnattendedDeliverConfirmedRefuses"/> for whether <c>h9k task deliver</c> is
    /// worth advising for that particular variant. Null otherwise: cleared directly by a fresh
    /// <see cref="Events.InteractiveSessionStarted"/> (<c>h9k task register-session</c>, or
    /// <c>h9k task drive --direct-launch</c>, re-entering the claim), or made moot once
    /// <c>h9k task handback</c> or <c>h9k task release</c> moves <see cref="State"/> off
    /// Dispatched/Running — both composers only ever read this while the run still sits in one of
    /// those two states, so a stale value left behind is never surfaced.
    /// </summary>
    public string? ExitedUnattendedReason { get; set; }
    /// <summary>
    /// <see cref="Events.RunUnattendedExitFlagged.DeliverConfirmedRefuses"/>, read alongside
    /// <see cref="ExitedUnattendedReason"/> — meaningless while that field is null, and never
    /// independently cleared for the same reason it is not: both are written and read together.
    /// True only for a definitively bad tree or a confirmed branch mismatch, the two variants
    /// <c>h9k task deliver</c>'s own checks are guaranteed to refuse on; false whenever deliver is
    /// not guaranteed to refuse outright, so <c>AttentionComposer</c> and <c>TaskPhaseComposer</c>
    /// can offer it as a lever instead of excluding it on a rationale that does not hold for that
    /// variant (independent pre-PR review, cycle 1, both lenses).
    /// </summary>
    public bool ExitedUnattendedDeliverConfirmedRefuses { get; set; }
    /// <summary>See <see cref="RunDispatched"/>'s own doc — the seed for this run's opening Discovery cycle's diff instruction, rendered by <c>h9k task show</c>.</summary>
    public string? OpeningReviewSinceSha { get; set; }
    /// <summary>
    /// What the opening Discovery cycle's diff instruction actually scoped to (independent pre-PR
    /// review, cycle 1 conformance and adversarial findings): recorded from the first cycle-1
    /// <see cref="Events.ReviewDispatched.SinceSha"/> rather than trusted from
    /// <see cref="OpeningReviewSinceSha"/> alone, since <c>ReviewEngine.ResolveOpeningDiscoverySinceShaAsync</c>
    /// re-verifies the seed against the worktree at dispatch time and degrades it to a full read
    /// when a history rewrite (the mandated fixup-and-autosquash rebase among them) leaves it no
    /// longer an ancestor of HEAD. Null whenever cycle 1 read the full branch — whether because no
    /// seed was ever recorded or because the seed failed to resolve — so <c>h9k task show</c> never
    /// asserts a scoping that was only seeded, never applied.
    /// </summary>
    public string? OpeningReviewSinceShaApplied { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    /// <summary>The operator's Claude Code session id, from the most recent <see cref="InteractiveSessionStarted"/>; null for a headless run.</summary>
    public Guid? InteractiveClaudeSessionId { get; set; }
    /// <summary>
    /// The human's registered interactive session name for this run (task: agents on an
    /// interactive-mode task report outbound), when one exists — the address a dispatched
    /// agent's own outbound milestone messages (<see cref="OutboundMilestone"/>) reach. A
    /// dedicated field rather than a read off <see cref="SessionName"/>: that field's own
    /// <c>Apply(InteractiveSessionStarted)</c> writer only overwrites it when the event's
    /// <see cref="Events.InteractiveSessionStarted.SessionName"/> is non-blank (a guard aimed at a
    /// pre-field stream, <see cref="SessionName"/>'s own doc), so a live registration whose own
    /// session genuinely carries no display name would otherwise leave <see cref="SessionName"/>
    /// holding whatever agent name preceded it — the build session's own name, silently
    /// masquerading as the human's address. This field mirrors the event's own
    /// <see cref="Events.InteractiveSessionStarted.SessionName"/>, blank included, for every
    /// <em>attended</em> registration, so it stays the human's own name (or honestly blank)
    /// through the headless review/fix loop that follows a live `h9k task deliver`, not only
    /// during the build itself — except the one <see cref="InteractiveSessionStarted"/> that is
    /// never a human's: <c>h9k task start</c> appends this same event carrying its own headless
    /// build agent's machine-composed session name, and that write is skipped rather than mirrored
    /// (independent pre-PR review, cycle 1, both lenses). Matched by exact equality against THIS
    /// run's own task's <see cref="SessionRoleName.Build"/> name, not by a "-build" suffix
    /// (independent pre-PR review, cycle 1, adversarial lens): unlike the dispatch-time
    /// <c>RunDispatched.SessionName</c> a bare suffix check safely discriminates on elsewhere
    /// (<c>TaskPhaseComposer</c>, entirely platform-composed), this event's own
    /// <see cref="Events.InteractiveSessionStarted.SessionName"/> can also carry a human's freely
    /// chosen Claude Code session name (<c>TaskRegisterSessionCommand.ReadClaudeSessionName</c>),
    /// and a mere suffix match silently discarded a genuine registration whenever that name
    /// happened to end the same way.
    /// <para>
    /// Null when nobody has ever run <c>h9k task register-session</c> against this run — every
    /// fresh headless dispatch under interactive mode starts this way (<c>h9k task start</c>, an
    /// ordinary dispatch carrying the flag forward from an earlier <c>h9k task release
    /// --keep-interactive</c>, or a retry, reopen, or follow-up redispatch, each a new run with no
    /// registration carried forward from an earlier one) — the honest "no registered session" case
    /// a dispatched agent's outbound milestone rules degrade against. A handback is never one of
    /// these cases: it clears the interactive-mode flag unconditionally, so a handback-dispatched
    /// run never reaches those rules at all. Empty when a human did register but their
    /// own session carried no display name to send to
    /// (<c>TaskRegisterSessionCommand.ReadClaudeSessionName</c> returning null) — a second,
    /// equally honest "nothing to address" case, told apart from the first only by a caller that
    /// cares to (both read as "skip sending" to a dispatched prompt). Also null, indistinguishably
    /// from "nobody has registered yet", on a document written before this field existed even when
    /// a live registration is on the stream: <see cref="RunDetailsProjection"/> is registered
    /// Inline with no backfill for this field, a narrower version of the gap
    /// <see cref="LastInteractiveActivityAt"/>'s own doc describes for itself — self-healing only
    /// on the next attach, since <c>Apply(IEvent{InteractiveSessionEnded}, RunDetails)</c> never
    /// touches this field the way it touches <see cref="LastInteractiveActivityAt"/>, so a detach
    /// alone leaves this field exactly as stale as it was — but stating an unobserved fact rather
    /// than avoiding one until then.
    /// </para>
    /// </summary>
    public string? RegisteredInteractiveSessionName { get; set; }

    /// <summary>
    /// The Claude Code conversation id of the same human registration <see cref="RegisteredInteractiveSessionName"/>
    /// names, set under the same guard. <see cref="InteractiveClaudeSessionId"/> cannot stand in for it:
    /// that field moves with every started session, so a contractor <c>h9k task delegate</c> dispatches
    /// overwrites it, and resuming that id would put the person in the contractor's conversation. Null
    /// until a human's session registers, and on a run recorded before this field existed.
    /// </summary>
    public Guid? RegisteredInteractiveClaudeSessionId { get; set; }

    /// <summary>
    /// The Claude Code account the registration <see cref="RegisteredInteractiveClaudeSessionId"/> names runs
    /// under, set beside it. A registration written before the account was recorded counts as the default, as
    /// does a document written before this field existed. <c>h9k task drive</c> offers a resume only when this
    /// matches the project's current binding.
    /// </summary>
    public ClaudeCodeSessionAccount RegisteredInteractiveClaudeAccount { get; set; } = ClaudeCodeSessionAccount.Default;
    /// <summary>How many interactive attach/detach cycles this run has recorded (h9k task drive, held and re-entered).</summary>
    public int InteractiveSessionCount { get; set; }
    /// <summary>
    /// The last time an interactive claim was actually touched — a session attaching or
    /// detaching, whichever happened most recently — which is what the staleness nudge (h9k
    /// status) measures a configured number of days against. Null until the claim's first
    /// <see cref="InteractiveSessionStarted"/>, so a caller falls back to <see cref="DispatchedAt"/>
    /// (the claim's own start) rather than guessing at an unobserved touch. Set from each event's
    /// own append <c>Timestamp</c>, not <see cref="InteractiveSessionStarted.StartedAt"/> (the
    /// claude process's own start time): under the prompt-handoff default a session can be pasted
    /// into a process that has been running for a while already, so that process's start time is
    /// not when the claim was touched.
    /// <para>
    /// Also null on a document written before this field existed, even one whose claim has since
    /// been touched (independent pre-PR review, cycle 1): <see cref="RunDetailsProjection"/> is
    /// registered Inline with no backfill for this field the way
    /// <see cref="Hall9k.Domain.Infrastructure.Persistence.TaskLifecycleProjectionBackfill"/>
    /// rebuilds <c>TaskListItem</c>/<c>TaskDetails</c> for their own late-added fields, so the
    /// <see cref="DispatchedAt"/> fallback can understate a real recent touch until the next
    /// attach or detach rewrites the document for real. Self-healing, but the fallback is stating
    /// an unobserved fact rather than avoiding one until it does.
    /// </para>
    /// </summary>
    public DateTimeOffset? LastInteractiveActivityAt { get; set; }

    /// <summary>
    /// Every session-error retry this run has recorded (task: a session that reports an error
    /// result is retried once in place), in the order it happened. Whether a given retry
    /// succeeded or failed a second consecutive time is not tracked separately here — it is
    /// queryable by correlating a record's own <see cref="SessionErrorRetryRecord.Leg"/>/
    /// <see cref="SessionErrorRetryRecord.Cycle"/>/<see cref="SessionErrorRetryRecord.Lens"/>
    /// against whatever the run's own <see cref="State"/> and <see cref="FailureReason"/>
    /// eventually settled on, the same way the platform's own event-store measurements
    /// (AGENTS.md's background section on this task) are taken directly from the stream rather
    /// than a second, parallel counter that could disagree with it.
    /// </summary>
    public List<SessionErrorRetryRecord> SessionErrorRetries { get; set; } = [];

    /// <summary>
    /// True from the moment a build-session error-result retry is recorded until its resumed
    /// spawn actually lands (<see cref="RunResumed"/>) or the run leaves the picture some other
    /// way. <see cref="RunDetailsProjection.Apply(IEvent{Events.AgentSessionCompleted}, RunDetails)"/>
    /// moves <see cref="State"/> to <see cref="RunState.Verifying"/> unconditionally the moment
    /// the errored session's own completion is recorded — before <c>RunSupervisor</c> has even
    /// decided whether to retry, let alone spawned the resumed process — so for the whole
    /// backoff wait a retry-in-flight run and a genuinely finished one read identically
    /// (independent pre-PR review, cycle 1, conformance finding). A daemon restart during that
    /// window must not read Verifying as "the work is done" the way <c>AdoptOrphansAsync</c>
    /// ordinarily does; this is what lets it tell the two apart and finish the retry instead.
    /// </summary>
    public bool PendingBuildSessionErrorRetry { get; set; }

    /// <summary>
    /// Every automatic commit-only recovery this run has been given (task: when a session ends
    /// with finished work uncommitted, the daemon recovers on its own), one per
    /// <see cref="UncommittedWorkRecoveryRecord.Leg"/> the pre-gate uncommitted-files check ever
    /// triggered one for — empty when the check never has. Per-leg, not per-run (task: a headless
    /// build, fix, or recovery session never ends its turn while a gate it started is still
    /// running in the background): a run's build leg spending its own automatic recovery must not
    /// leave a later human-resolved-fix leg, or any other leg, on the same run with none of its
    /// own — origin incidents 2026-09-07/08 failed exactly that way, before gates, costing a human
    /// retry. Never cleared once appended to: a leg whose recovery session ALSO ended dirty still
    /// shows the attempt here, which is what stops <see cref="HasUncommittedWorkRecoveryAttempt"/>
    /// from ever granting that same leg a second one.
    /// </summary>
    public List<UncommittedWorkRecoveryRecord> UncommittedWorkRecoveries { get; set; } = [];

    /// <summary>
    /// Back-compat record for a document written before this field was a list (independent pre-PR
    /// review, cycle 1, adversarial lens): this projection is registered
    /// <c>ProjectionLifecycle.Inline</c> (<c>MartenConfiguration.cs</c>), so a stored document is
    /// never rebuilt from its full event history — only the one new event just appended gets
    /// applied to whatever shape the document already has on disk. A run already mid-flight when
    /// this field was renamed from the old singular <c>uncommittedWorkRecovery</c> would otherwise
    /// deserialize straight into an empty <see cref="UncommittedWorkRecoveries"/>, silently losing
    /// the one recovery attempt recorded under the old shape.
    /// <see cref="IJsonOnDeserialized.OnDeserialized"/> below folds this in once, tagged
    /// <see cref="RunSessionLeg.Unknown"/> because the old shape never recorded which leg it was
    /// for — the same sentinel <see cref="Events.RunUncommittedWorkRecoveryAttempted"/>'s own
    /// nullable <c>Leg</c> already falls back to for a stream written before that field existed.
    /// <see cref="HasUncommittedWorkRecoveryAttempt"/> checks by leg, so a folded
    /// <see cref="RunSessionLeg.Unknown"/> entry never matches <c>Build</c>, <c>Fix</c>, or
    /// <c>RebaseRecovery</c> and, on its own, does not stop the run's real leg from earning a
    /// fresh per-leg recovery — folding this in preserves the historical record rather than
    /// granting eligibility protection, which only a per-leg <see cref="UncommittedWorkRecoveries"/>
    /// entry recorded from this point forward provides. <c>[JsonInclude]</c> means this legacy
    /// property still serializes as well as deserializes, but <c>OnDeserialized</c> clears it back
    /// to null once folded, so the next save this document makes stops writing
    /// <c>uncommittedWorkRecovery</c> alongside <c>uncommittedWorkRecoveries</c> — an upgraded
    /// document self-heals on its own next write instead of carrying the fold's source data
    /// forever. Reading the already-folded record back out of <see cref="UncommittedWorkRecoveries"/>
    /// is the read path from that point on; nothing depends on this property surviving the fold.
    /// </summary>
    [JsonInclude]
    [JsonPropertyName("uncommittedWorkRecovery")]
    internal LegacyUncommittedWorkRecoveryShape? LegacyUncommittedWorkRecovery { get; set; }

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (LegacyUncommittedWorkRecovery is { } legacy && UncommittedWorkRecoveries.Count == 0)
        {
            UncommittedWorkRecoveries.Add(new UncommittedWorkRecoveryRecord(
                legacy.StrandedFiles, legacy.Reason, legacy.AttemptedAt, legacy.RecoveredCleanly,
                legacy.DiscardedFiles, RunSessionLeg.Unknown, legacy.CompletedAt));
            LegacyUncommittedWorkRecovery = null;
        }
    }

    /// <summary>
    /// Whether this run has already spent its one automatic uncommitted-work recovery on
    /// <paramref name="leg"/> — the per-leg eligibility check <c>VerificationRunner.VerifyAsync</c>
    /// reads before offering a fresh one, mirroring <see cref="RunAggregate.HasRetriedSessionError"/>'s
    /// own per-leg shape for the unrelated session-error-retry mechanism.
    /// </summary>
    public bool HasUncommittedWorkRecoveryAttempt(RunSessionLeg leg) =>
        UncommittedWorkRecoveries.Any(recovery => recovery.Leg == leg);

    /// <summary>
    /// Whether the most recent fix session to complete on this run ended naming a pending
    /// background task (<see cref="ReviewFixOutcome.WaitingOnBackgroundGate"/>) rather than
    /// declaring a resolution (task: a headless build, fix, or recovery session never ends its
    /// turn while a gate it started is still running in the background). Read by the automatic
    /// uncommitted-work recovery dispatch so the recovery session's own prompt can name what its
    /// predecessor said, rather than the recovery session discovering the same dead end on its
    /// own — the background task that session was waiting on is never coming back; the recovery
    /// session's only job is committing whatever is on disk right now.
    /// </summary>
    public bool LastFixEndedWaitingOnBackgroundGate { get; set; }

    /// <summary>
    /// This run's base branch, resolving blank to <paramref name="projectBaseBranch"/> — the
    /// mirror of <see cref="RunAggregate.BaseBranchOr"/>, and the only way <see cref="BaseBranch"/>
    /// should be read: blank means "the project's own", never an empty ref to hand git.
    /// </summary>
    public string BaseBranchOr(string projectBaseBranch) =>
        BaseBranch.IsNotBlank() ? BaseBranch : projectBaseBranch;

    /// <summary>
    /// The parent branch this run's pull request is still stacked on, or null when it targets the
    /// project's own base branch — which is every ordinary run, and a stacked child from the moment
    /// closeout retargets it (task: a stacked pull-request edge exists as an explicit opt-in
    /// dependency).
    /// <para>
    /// Blank-means-the-project's-own is <see cref="BaseBranch"/>'s own invariant, held at both
    /// ends: <c>RunLauncher</c> records blank whenever the resolved base equals the project's, and
    /// <see cref="Events.StackedPullRequestRetargeted"/>'s apply clears it back to blank rather
    /// than writing the project's base into it. That invariant is what lets a caller holding no
    /// <c>ProjectDetails</c> — the CLI's own attention and phase composers — read the same answer
    /// the daemon reads, without threading the project through every surface that renders a row.
    /// </para>
    /// </summary>
    public string? StackedOnBranch => BaseBranch.IsNotBlank() ? BaseBranch : null;

    /// <summary>
    /// Whether this run's pull request is still aimed somewhere other than the project's own base
    /// branch — the mechanical reading of "a stacked child whose parent has not merged yet", and
    /// the one gate that keeps such a pull request away from the merge bar (task: the bar machinery
    /// treats an un-retargeted stacked PR as not at the bar). The project comparison is
    /// belt-and-braces over <see cref="StackedOnBranch"/>'s own invariant: a pull request a human
    /// retargeted by hand, or a project whose base branch was changed under a live run, can leave a
    /// recorded base that happens to equal the project's, and there is nothing stacked about that.
    /// </summary>
    public bool AwaitsStackedRetarget(string projectBaseBranch) =>
        StackedOnBranch is { } stacked && stacked != projectBaseBranch;

    /// <summary>
    /// The commit this branch was cut from, for a run whose base is another task's branch — and
    /// null for every ordinary run, and for a stacked run whose fork point was never observed.
    /// The one reading of "this run's own boundary" every git range about a stacked child has to
    /// use in place of <c>origin/&lt;parent&gt;</c>: that ref is rewritten out from under a range
    /// whenever the parent takes an ordinary review lap (a force-push folding its own fixes), which
    /// collapses a three-dot merge base below this branch's real fork point and makes a two-dot
    /// count include this branch's copies of the parent's rewritten-away commits. Null is the
    /// honest answer rather than a fallback: an ordinary run's base branch is not rewritten under
    /// it, so its ref is a stable boundary, and a stacked run with no recorded fork point has no
    /// boundary to name at all (<see cref="BaseCommit"/>'s own doc, and
    /// <c>Hall9k.Connectors.Prompts.WorkPromptBuilder.StackedForkPoint</c>, which is this same rule
    /// for a caller holding loose strings rather than a run).
    /// </summary>
    public string? StackedForkPoint(string projectBaseBranch) =>
        AwaitsStackedRetarget(projectBaseBranch) && BaseCommit.IsNotBlank() ? BaseCommit : null;
}

/// <summary>One retry <see cref="RunDetailsProjection.Apply(IEvent{RunSessionErrorRetried}, RunDetails)"/> recorded on <see cref="RunDetails.SessionErrorRetries"/>.</summary>
public sealed record SessionErrorRetryRecord(
    RunSessionLeg Leg, int? Cycle, ReviewLens? Lens, string ObservedMessage, DateTimeOffset RetriedAt);

/// <summary>
/// One automatic uncommitted-work recovery attempt <see cref="RunDetailsProjection.Apply(IEvent{RunUncommittedWorkRecoveryAttempted}, RunDetails)"/>
/// appended to <see cref="RunDetails.UncommittedWorkRecoveries"/> — at most one per
/// <see cref="Leg"/> (that list's own doc). <see cref="RecoveredCleanly"/> is
/// null until <see cref="RunDetailsProjection.Apply(IEvent{RunUncommittedWorkRecoveryCompleted}, RunDetails)"/>
/// records a fresh re-detection's own verdict — never guessed from the run's own later state, which is
/// what a downstream gate failure unrelated to the recovery would otherwise be mistaken for — and stays
/// null after that append too when the re-detection itself could not read the worktree (independent
/// pre-PR review, cycle 1, conformance finding: an unobserved tree is not the same fact as an observed
/// clean one). <see cref="DiscardedFiles"/> names every originally-stranded file the recovery session
/// made vanish from `git status` without ever landing it in a commit — empty on a recovery that either
/// has not completed yet or genuinely preserved everything. <see cref="CompletedAt"/> is null until
/// <see cref="RunDetailsProjection.Apply(IEvent{RunUncommittedWorkRecoveryCompleted}, RunDetails)"/>
/// applies, and is what lets a reader tell "the recovery has not finished yet" apart from "the
/// recovery finished, but its own re-detection could not read the worktree" — both read as a null
/// <see cref="RecoveredCleanly"/> otherwise (independent pre-PR review, cycle 3, conformance finding).
/// <see cref="Leg"/> reads <see cref="RunSessionLeg.Unknown"/> for a stream written before the field
/// existed (<see cref="Events.RunUncommittedWorkRecoveryAttempted"/>'s own doc) — the one leg no live
/// eligibility check ever asks about.
/// </summary>
public sealed record UncommittedWorkRecoveryRecord(
    IReadOnlyList<string> StrandedFiles, string Reason, DateTimeOffset AttemptedAt, bool? RecoveredCleanly,
    IReadOnlyList<string> DiscardedFiles, RunSessionLeg Leg, DateTimeOffset? CompletedAt = null);

/// <summary>
/// The exact shape <see cref="UncommittedWorkRecoveryRecord"/> had before <see cref="RunSessionLeg"/>
/// Leg was added to it — what a document written under the old
/// <see cref="RunDetails.LegacyUncommittedWorkRecovery"/> field actually holds on disk. Kept
/// solely so that field has something to deserialize into; nothing constructs this directly.
/// </summary>
public sealed record LegacyUncommittedWorkRecoveryShape(
    IReadOnlyList<string> StrandedFiles, string Reason, DateTimeOffset AttemptedAt, bool? RecoveredCleanly,
    IReadOnlyList<string> DiscardedFiles, DateTimeOffset? CompletedAt = null);

public sealed partial class RunDetailsProjection : SingleStreamProjection<RunDetails, Guid>
{
    public RunDetails Create(IEvent<RunDispatched> @event) => new()
    {
        Id = @event.Data.Id,
        TaskId = @event.Data.TaskId,
        NodeId = @event.Data.NodeId,
        DispatchingNodeId = @event.Data.DispatchingNodeId,
        OwnerId = @event.Data.OwnerId,
        LeaseGeneration = @event.Data.LeaseGeneration,
        SessionId = @event.Data.SessionId,
        WorktreePath = @event.Data.WorktreePath,
        Branch = @event.Data.Branch,
        SessionName = @event.Data.SessionName,
        RunDirectory = @event.Data.RunDirectory.IsNotBlank()
            ? @event.Data.RunDirectory
            : RunPaths.GlobalDirectory(@event.Data.Id),
        PrReviewBaseRefName = @event.Data.PrReviewBaseRefName,
        PrReviewMentionCommentId = @event.Data.PrReviewMentionCommentId,
        BaseBranch = @event.Data.BaseBranch,
        BaseCommit = @event.Data.BaseCommit,
        OpenedAgainstBaseBranch = @event.Data.OpenedAgainstBaseBranch,
        ExecutorMode = @event.Data.ExecutorMode,
        Model = @event.Data.Model ?? AgentModel.Unknown,
        ReviewStageComposition = @event.Data.ReviewStageComposition ?? ReviewStageComposition.FullPipeline,
        State = RunState.Dispatched,
        DispatchedAt = @event.Data.DispatchedAt,
        IsFollowUp = @event.Data.IsFollowUp,
        IsDeliberateHeadlessStart = @event.Data.IsDeliberateHeadlessStart,
        OpeningReviewSinceSha = @event.Data.OpeningReviewSinceSha,
        // A run resumed straight at pull-request-open never settles a review of its own — see
        // RunDispatched.ResumedReviewSettlement's own doc. Every field below stays at its
        // ordinary default (Unknown/0/empty) for every other dispatch shape, exactly as it did
        // before this field existed. LastReviewVerdict is carried as MergeReady alongside it —
        // ResumedReviewSettlement.Settlement is Clean or Settled when the failed run's own review
        // concluded merge-ready, or Overridden when a skip-to-pr bypassed that review and the
        // branch went straight to the pull request — so `h9k task show` (WriteReviewOutcome)
        // reports the carried settlement instead of silently dropping the outcome line for this run.
        LastReviewVerdict = @event.Data.ResumedReviewSettlement is null
            ? ReviewVerdict.Unknown
            : ReviewVerdict.MergeReady,
        ReviewSettlement = @event.Data.ResumedReviewSettlement?.Settlement ?? ReviewSettlement.Unknown,
        ReviewResidualsFixed = @event.Data.ResumedReviewSettlement?.ResidualsFixed ?? 0,
        ReviewResidualsRouted = @event.Data.ResumedReviewSettlement?.ResidualsRouted ?? 0,
        ReviewResidualsRoutingFailed = @event.Data.ResumedReviewSettlement?.ResidualsRoutingFailed ?? 0,
        ReviewResidualsRideAlong = @event.Data.ResumedReviewSettlement?.ResidualsRideAlong ?? 0,
        ReviewRideAlongFindings = [.. @event.Data.ResumedReviewSettlement?.RideAlongFindings ?? []],
        ReviewResidualsUnfixed = @event.Data.ResumedReviewSettlement?.ResidualsUnfixed ?? 0,
        ReviewUnfixedFindings = [.. @event.Data.ResumedReviewSettlement?.UnfixedFindings ?? []],
        InputTokens = @event.Data.ResumedReviewSettlement?.InputTokens ?? 0,
        CacheReadInputTokens = @event.Data.ResumedReviewSettlement?.CacheReadInputTokens ?? 0,
        CacheCreationInputTokens = @event.Data.ResumedReviewSettlement?.CacheCreationInputTokens ?? 0,
        OutputTokens = @event.Data.ResumedReviewSettlement?.OutputTokens ?? 0,
        ResumedAtPullRequestOpen = @event.Data.ResumedReviewSettlement is not null,
        ResumedHumanGateAnswered = @event.Data.ResumedReviewSettlement?.HumanGateAnswered ?? false,
    };

    /// <summary>See the event's own doc: a reconstructed stream for a run that never actually dispatched.</summary>
    public RunDetails Create(IEvent<RunRecordReconstructed> @event) => new()
    {
        Id = @event.Data.Id,
        TaskId = @event.Data.TaskId,
        NodeId = @event.Data.NodeId,
        OwnerId = @event.Data.OwnerId,
        RunDirectory = RunPaths.GlobalDirectory(@event.Data.Id),
        State = RunState.Dispatched,
        DispatchedAt = @event.Data.ReconstructedAt,
        PullRequestUrl = @event.Data.PullRequestUrl,
        PullRequestNumber = @event.Data.PullRequestNumber,
    };

    public void Apply(IEvent<RunProcessStarted> @event, RunDetails view)
    {
        view.ProcessId = @event.Data.ProcessId;
        view.ProcessStartedAt = @event.Data.ProcessStartedAt;
        StartSession(
            view, AgentRole.Build, ReviewLens.Unknown, @event.Data.ProcessId, @event.Data.ProcessStartedAt,
            name: view.SessionName);
        view.State = RunState.Running;
    }

    // RunDeliveredAutomatically carries no state of its own to apply (see the event's own doc):
    // AgentSessionCompleted, appended right alongside it, is what actually moves State into the
    // standard pipeline — the same transition h9k task deliver's own hand-off already relies on.
    // Marten skips an event with no matching Apply/Create on this projection, the same as
    // ReviewFindingRouted and friends already do here.
    public void Apply(IEvent<RunUnattendedExitFlagged> @event, RunDetails view)
    {
        view.ExitedUnattendedReason = @event.Data.Reason;
        view.ExitedUnattendedDeliverConfirmedRefuses = @event.Data.DeliverConfirmedRefuses;
    }

    public void Apply(IEvent<RunStartedCleanAfterBranchGone> @event, RunDetails view)
    {
        view.StartedCleanAfterGoneBranch = @event.Data.GoneBranch;
        view.StartedCleanFromBaseBranch = @event.Data.BaseBranch;
        view.StartedCleanAfterGoneBranchReason = @event.Data.Reason;
        view.StartedCleanAfterGoneBranchWasForeignNodes = @event.Data.ResumedForeignNode;
    }

    // A resume records the new process whole — pid plus start time (log #2's identity) — since
    // the budget retry became a real resume path (backlog 40). It used to carry only a pid
    // (log #5's exit-and-resume), which left the session half-identified and its liveness
    // unobservable; the spawn already knows when it started, so recording it is the honest
    // reading rather than a guess.
    public void Apply(IEvent<RunResumed> @event, RunDetails view)
    {
        view.ProcessId = @event.Data.ProcessId;
        view.ProcessStartedAt = @event.Data.ProcessStartedAt;
        // The resumed spawn this event records is what a pending build-session error-result
        // retry was waiting on — whether this resume is that retry's own spawn (the ordinary
        // case) or a later budget retry that superseded it, either way there is no longer an
        // unresumed retry for AdoptOrphansAsync to finish.
        view.PendingBuildSessionErrorRetry = false;
        // The resumed spawn's own recorded name wins when a stream predates RunDispatched's
        // own SessionName field: TokenBudgetRetryEngine computes and spawns under a fallback
        // name in that case, and the live process answers to that name, not to view.SessionName's
        // blank.
        if (@event.Data.SessionName.IsNotBlank())
        {
            view.SessionName = @event.Data.SessionName;
        }
        StartSession(
            view, AgentRole.Build, ReviewLens.Unknown, @event.Data.ProcessId, @event.Data.ProcessStartedAt,
            name: view.SessionName);
        // A budget park or a launch-hold park are the only parks RunResumed clears (backlog 40;
        // task: a session that exits at once with no work done is treated as the node failing
        // to launch sessions); a review park's ParkedReason is only ever cleared by
        // ReviewParkResolved, a human's own act.
        view.ParkedReason = null;
        view.State = RunState.Running;
        view.Delivered = false;
    }

    public void Apply(IEvent<AgentSessionCompleted> @event, RunDetails view)
    {
        EndSessions(view);
        view.State = RunState.Verifying;
        view.Delivered = true;
        if (@event.Data.DeliveredByNodeId is { } deliveredByNodeId)
        {
            view.NodeId = deliveredByNodeId;
        }
    }

    public void Apply(IEvent<TokensRecorded> @event, RunDetails view)
    {
        view.InputTokens += @event.Data.InputTokens;
        view.CacheReadInputTokens += @event.Data.CacheReadInputTokens;
        view.CacheCreationInputTokens += @event.Data.CacheCreationInputTokens;
        view.OutputTokens += @event.Data.OutputTokens;
        if (@event.Data.CostUsd is not null)
        {
            view.CostUsd = (view.CostUsd ?? 0m) + @event.Data.CostUsd.Value;
        }
    }

    public void Apply(IEvent<VerificationFailed> @event, RunDetails view)
    {
        view.FailedGates = [.. @event.Data.FailedGates];
        view.PendingGateRetry = null;
    }

    public void Apply(IEvent<VerificationPassed> @event, RunDetails view)
    {
        view.FailedGates = [];
        view.PendingGateRetry = null;
    }

    // Mirrors VerificationPassed just above: a skip means nothing is currently failing, the same
    // as a real pass, for whatever reads FailedGates/PendingGateRetry off this projection.
    public void Apply(IEvent<VerificationSkipped> @event, RunDetails view)
    {
        view.FailedGates = [];
        view.PendingGateRetry = null;
    }

    // The gate's own retry going in, not the run's terminal outcome: cleared only by
    // VerificationFailed/VerificationPassed above, since a gate that resolves this event's
    // retry still leaves later gates in the same VerifyAsync call to run.
    public void Apply(IEvent<GateRetried> @event, RunDetails view) => view.PendingGateRetry = @event.Data.Gate;

    public void Apply(IEvent<GateStarted> @event, RunDetails view)
    {
        view.ActiveGate = new ActiveGate(@event.Data.GateName, @event.Data.ProcessId, @event.Data.StartedAt);

        // A gate cannot start spawning until any pending host-coupled-permit acquisition for
        // THIS run has already returned — VerificationRunner.RunGateAsync always awaits
        // AcquireHostCoupledGatePermitAsync before it ever records GateStarted — so this event
        // is concrete, observed proof any stranded HostCoupledGateWaitStartedAt already ended in
        // fact, exactly like the ActiveGate/ActiveSessions read-time checks TaskPhaseComposer
        // already applies (independent pre-PR review, cycle 3, adversarial lens, low: those
        // checks close the mask only while this run's own ActiveGate or a session is still live;
        // once GateEnded clears ActiveGate and the run sits between review sessions with no
        // session recorded either, a wait a shutdown mid-poll stranded — RunHostCoupledGateWaitEnded
        // never appended, see AcquireHostCoupledGatePermitAsync's own doc comment — stayed set
        // forever and masked the "review cycle N" line for the rest of the run's life). Clearing
        // it here, in the projection, makes the fact permanent rather than a read-time bypass
        // that only holds as long as this exact gate is still active.
        view.HostCoupledGateWaitStartedAt = null;

        // A gate cannot start spawning until a pending gate-set-acceptance wait for THIS run has
        // already resolved either — VerificationRunner waits at gate entry, before any gate in the
        // loop ever runs — so GateStarted is the identical concrete proof for this wait that it
        // already is for HostCoupledGateWaitStartedAt just above, for the identical reason.
        view.GateSetAcceptanceWaitStartedAt = null;
    }

    public void Apply(IEvent<GateEnded> @event, RunDetails view) => view.ActiveGate = null;

    public void Apply(IEvent<RunHostCoupledGateWaitStarted> @event, RunDetails view) =>
        view.HostCoupledGateWaitStartedAt = @event.Data.StartedAt;

    public void Apply(IEvent<RunHostCoupledGateWaitEnded> @event, RunDetails view) =>
        view.HostCoupledGateWaitStartedAt = null;

    public void Apply(IEvent<RunGateSetAcceptanceWaitStarted> @event, RunDetails view) =>
        view.GateSetAcceptanceWaitStartedAt = @event.Data.StartedAt;

    public void Apply(IEvent<RunGateSetAcceptanceWaitEnded> @event, RunDetails view) =>
        view.GateSetAcceptanceWaitStartedAt = null;

    public void Apply(IEvent<ReviewDispatched> @event, RunDetails view)
    {
        if (@event.Data.Cycle != view.ReviewCycle)
        {
            // A new cycle starts with nothing in flight from the last one; a second dispatch
            // inside the same cycle is the other lens joining it (log #59), and joining is
            // exactly what it does — the first lens's pass keeps its own record.
            EndPipelineSessions(view);
        }

        view.ReviewCycle = @event.Data.Cycle;
        view.ReviewCycleMode = @event.Data.Mode ?? ReviewMode.Discovery;
        view.ReviewModel = @event.Data.Model ?? AgentModel.Unknown;
        if (@event.Data.Cycle == 1 && (@event.Data.Mode ?? ReviewMode.Discovery) == ReviewMode.Discovery)
        {
            view.OpeningReviewSinceShaApplied = @event.Data.SinceSha;
        }
        StartSession(
            view, AgentRole.Review, @event.Data.Lens, @event.Data.ProcessId, @event.Data.ProcessStartedAt,
            name: @event.Data.SessionName);
        // Mirrors RunResumed and ReviewFixDispatched: a redispatched review pass over a
        // budget park (backlog 40) is live work again, so the stale park reason must go too.
        view.ParkedReason = null;
        view.State = RunState.UnderReview;
    }

    public void Apply(IEvent<ReviewFixDispatched> @event, RunDetails view)
    {
        view.ReviewModel = @event.Data.Model ?? AgentModel.Unknown;
        // The branch is being reworked, so an approval given at the gate is spent (mirrors RunAggregate).
        view.HumanGateAnsweredAt = null;
        view.HumanGateAnsweredByOwnerId = null;
        view.LastFixSessionEscalated = @event.Data.Escalated;
        view.LastFixSessionEscalationReason = @event.Data.EscalationReason;
        view.LastFixSessionEscalationCycle = @event.Data.Cycle;
        StartSession(
            view, AgentRole.Fix, ReviewLens.Unknown, @event.Data.ProcessId, @event.Data.ProcessStartedAt,
            name: @event.Data.SessionName);
        // Mirrors RunAggregate: a fix session redispatched over a budget park (backlog 40)
        // is the one path that needs this stated, since nothing else moves State off BudgetParked.
        view.ParkedReason = null;
        view.State = RunState.UnderReview;
    }

    /// <summary>
    /// The fix session ended, whatever it decided. The gates run next (or a park does), and
    /// neither is a session, so nothing is left for the phase line to claim is running.
    /// </summary>
    public void Apply(IEvent<ReviewFixCompleted> @event, RunDetails view)
    {
        EndPipelineSessions(view);
        view.LastFixEndedWaitingOnBackgroundGate = @event.Data.Outcome == ReviewFixOutcome.WaitingOnBackgroundGate;
    }

    // A resumed session keeps the model it started with, so this records rather than replaces.
    public void Apply(IEvent<ReviewVerdictReprompted> @event, RunDetails view)
    {
        view.ReviewModel = @event.Data.Model ?? AgentModel.Unknown;
        StartSession(
            view, AgentRole.Review, @event.Data.Lens, @event.Data.ProcessId, @event.Data.ProcessStartedAt,
            name: @event.Data.SessionName);
    }

    /// <summary>
    /// One lens finished reading. Only that pass's session is cleared: the pass left in flight is
    /// the fact the phase line needs — a cycle with the adversarial track still out is not a cycle
    /// nobody is working on — and its process is what the display observes for liveness. Clearing
    /// the sibling here (or holding a single slot for both) is how a healthy cycle came to read as
    /// a dead one, since the passes finish in whichever order their diffs allow.
    /// </summary>
    public void Apply(IEvent<ReviewPassCompleted> @event, RunDetails view)
    {
        ReviewLens lens = @event.Data.Lens ?? ReviewLens.Unknown;
        view.ActiveSessions.RemoveAll(session => session.Role == AgentRole.Review && session.Lens == lens);
    }

    public void Apply(IEvent<ReviewCompleted> @event, RunDetails view)
    {
        view.LastReviewVerdict = @event.Data.Verdict;
        // A run whose passes predate per-lens milestones records no ReviewPassCompleted at all,
        // so the cycle's own conclusion is where its sessions are known to have ended.
        EndPipelineSessions(view);
    }

    /// <summary>
    /// The terminal verdict is MergeReady however the loop got here; the settlement beside it
    /// is what keeps a settled ending from reading like a clean one (log #63).
    /// <para>
    /// The residual counts are read off this event rather than tallied from the
    /// <see cref="ReviewTrackConcluded"/> and <see cref="ReviewFindingRouted"/> events the
    /// stream carries, so the number this view reports and the number the terminal event
    /// states are the same number rather than two derivations that agree until they do not — an unrecognized disposition, say, that a
    /// tally here would have to guess a column for.
    /// </para>
    /// </summary>
    public void Apply(IEvent<ReviewSettled> @event, RunDetails view)
    {
        EndPipelineSessions(view);
        view.LastReviewVerdict = ReviewVerdict.MergeReady;
        view.ReviewSettlement = @event.Data.Settlement;
        view.ReviewResidualsFixed = @event.Data.ResidualsFixed;
        view.ReviewResidualsRouted = @event.Data.ResidualsRouted;
        view.ReviewResidualsRoutingFailed = @event.Data.ResidualsRoutingFailed;
        view.ReviewResidualsRideAlong = @event.Data.ResidualsRideAlong;
        view.ReviewRideAlongFindings = [.. @event.Data.RideAlongFindings ?? []];
        view.ReviewResidualsUnfixed = @event.Data.ResidualsUnfixed;
        view.ReviewUnfixedFindings = [.. @event.Data.UnfixedFindings ?? []];
        // Mirrors RunAggregate.Apply(ReviewSettled): composition none reaches this event having
        // never dispatched a reviewer, so State would otherwise still read Verifying from the
        // AgentSessionCompleted that preceded the gate, and RunSupervisor.ResumePipeline reads
        // this same view's State to decide whether a resumed run still owes itself a gate run
        // (independent pre-PR review, cycle 1, adversarial finding).
        view.State = RunState.UnderReview;
    }

    public void Apply(IEvent<PrReviewConformanceDispatched> @event, RunDetails view)
    {
        view.ReviewModel = @event.Data.Model ?? AgentModel.Unknown;
        StartSession(
            view, AgentRole.Review, TrackOf(@event.Data.Slug), @event.Data.ProcessId, @event.Data.ProcessStartedAt,
            name: @event.Data.SessionName);
        view.State = RunState.UnderReview;
    }

    public void Apply(IEvent<PrReviewConformanceCompleted> @event, RunDetails view) => EndSessions(view);

    /// <summary>Normalized on the way in, exactly as <see cref="RunAggregate.Apply(PrReviewPersonasSelected)"/> does and for the same reason.</summary>
    public void Apply(IEvent<PrReviewPersonasSelected> @event, RunDetails view)
    {
        view.PrReviewPersonasRequested = [.. ReviewPersona.Declared(@event.Data.Requested)];
        view.PrReviewPersonasRan = [.. ReviewPersona.Declared(@event.Data.Ran)];
        view.PrReviewPersonasSkipped = [.. ReviewPersona.Declared(@event.Data.Skipped)];
        view.PrReviewPersonasFellBackToEngineer = @event.Data.FellBackToEngineer;
        view.PrReviewForkSkippedPersonas = [.. ReviewPersona.Declared(@event.Data.ForkSkipped)];
        view.PrReviewForkSkipReason = @event.Data.ForkSkipReason;
        view.PrReviewDocsOnlySkippedPersonas = [.. ReviewPersona.Declared(@event.Data.DocsOnlySkipped)];
        view.PrReviewDocsOnlySkipReason = @event.Data.DocsOnlySkipReason;
    }

    /// <summary>Accumulates rather than replaces — mirrors <see cref="RunAggregate.Apply(RunPermissionDenialsRecorded)"/>'s own doc and for the identical reason.</summary>
    public void Apply(IEvent<RunPermissionDenialsRecorded> @event, RunDetails view)
    {
        List<PermissionDenial> existing =
            view.PrReviewPermissionDenials.TryGetValue(@event.Data.SessionSlug, out List<PermissionDenial>? prior)
                ? prior
                : [];
        view.PrReviewPermissionDenials[@event.Data.SessionSlug] =
            [.. existing, .. @event.Data.Denials.Where(denial => !existing.Contains(denial))];
    }

    public void Apply(IEvent<PrReviewPersonaReported> @event, RunDetails view)
    {
        if (!view.PrReviewPersonasReported.Contains(@event.Data.Persona))
        {
            view.PrReviewPersonasReported.Add(@event.Data.Persona);
        }
    }

    public void Apply(IEvent<PrReviewPersonaSessionFailed> @event, RunDetails view)
    {
        view.PrReviewPersonaSessionFailures[@event.Data.Slug] =
            new ReviewPersonaSessionFailure(@event.Data.Persona, @event.Data.Reason, @event.Data.FailedAt);
        EndSessions(view);
    }

    /// <summary>
    /// Which review track an active follow-on pr-review session shows under. Only the engineer's
    /// two sessions are lenses at all; a persona whose review is not a lens shows as
    /// <see cref="ReviewLens.Unknown"/> rather than being labelled with a lens it never ran, which
    /// is safe because follow-on sessions run one after another over the single shared worktree
    /// and so never collide on the track key. A blank slug is the engineer's conformance lens —
    /// the only follow-on session a stream written before review personas ever recorded.
    /// </summary>
    private static ReviewLens TrackOf(string? slug) => slug.IsBlank() || slug == ReviewLens.Conformance.Slug
        ? ReviewLens.Conformance
        : slug == ReviewLens.Adversarial.Slug
            ? ReviewLens.Adversarial
            : ReviewLens.Unknown;

    public void Apply(IEvent<PrReviewDelivered> @event, RunDetails view)
    {
        view.ParkedReason = null;
        EndSessions(view);
        view.State = RunState.UnderReview;
    }

    // History, appended and never cleared — the run stays AwaitingReview here, exactly as it does
    // for every other closeout observation: the reopen this same sweep appends to the TASK stream
    // is what dispatches the fix lap, and this event only records what was read.
    public void Apply(IEvent<PullRequestChangesRequested> @event, RunDetails view)
    {
        foreach (ChangesRequestedReview review in @event.Data.Reviews)
        {
            view.ChangesRequestedReviewObservations.Add(new ChangesRequestedReviewObservation(
                review.Reviewer, review.ReviewUrl, review.SubmittedAt, review.Findings.Count,
                @event.Data.ObservedAt));
        }
    }

    // No state move and no EndSessions: the ReviewParked appended immediately after this one owns
    // both (RunAggregate.Apply(ReviewDisagreementParked) says the same). Splitting them keeps one
    // event responsible for parking and this one responsible only for the positions.
    public void Apply(IEvent<ReviewDisagreementParked> @event, RunDetails view)
    {
        view.ChangesRequestedDisagreements.AddRange(@event.Data.Disagreements);
        view.ParkedOnReviewDisagreement = true;
    }

    // Same split, same reason as the changes-requested park above: the ReviewParked right behind
    // this one owns the state move, this one owns only the drafts.
    public void Apply(IEvent<HumanThreadReplyParked> @event, RunDetails view)
    {
        view.HumanThreadReplyDrafts.AddRange(@event.Data.Drafts);
        view.ParkedOnReviewDisagreement = true;
    }

    public void Apply(IEvent<ReviewThreadReplyPosted> @event, RunDetails view)
    {
        view.ReviewThreadRepliesPosted.Add(new ReviewThreadReplyRecord(
            @event.Data.ThreadId, @event.Data.Disposition, @event.Data.ThreadIsHumanAuthored,
            @event.Data.PostedAt));
        MarkHeldReplyPosted(view, @event.Data.HeldReplyId, @event.Data.PostedAt);
    }

    public void Apply(IEvent<ReviewThreadReplyRefused> @event, RunDetails view) =>
        view.RefusedHumanThreadReplies.Add(new RefusedThreadReplyRecord(
            @event.Data.ThreadId, @event.Data.Disposition, @event.Data.Reason, @event.Data.RefusedAt));

    public void Apply(IEvent<ReviewBodyReplyPosted> @event, RunDetails view)
    {
        view.ReviewBodyRepliesPosted.Add(new ReviewBodyReplyRecord(
            @event.Data.ReviewUrl, @event.Data.Disposition, @event.Data.ReviewIsHumanAuthored,
            @event.Data.PostedAt));
        MarkHeldReplyPosted(view, @event.Data.HeldReplyId, @event.Data.PostedAt);
    }

    public void Apply(IEvent<ReviewReplyHeld> @event, RunDetails view)
    {
        // A second hold for the same point replaces one still waiting: the resumed session's later
        // word is the one the owner would want posted. One already decided stays as history.
        view.HeldReplies.RemoveAll(held =>
            held.IsWaiting && held.Answers(@event.Data.ThreadId, @event.Data.ReviewUrl));
        view.HeldReplies.Add(new HeldReplyRecord(
            @event.Data.ReplyId, @event.Data.ThreadId, @event.Data.ReviewUrl, @event.Data.Disposition,
            @event.Data.TargetIsHumanAuthored, @event.Data.Body, @event.Data.HeldAt));
    }

    public void Apply(IEvent<RunBranchPushed> @event, RunDetails view)
    {
        // The first push's pair stands: a re-run of the push step reads origin at the tip that
        // first push left, which would turn a push that moved the head into one that did not.
        if (view.PushStartedFromSha is null)
        {
            view.PushStartedFromSha = @event.Data.StartedFrom;
            view.PushedTipSha = @event.Data.PushedTip;
        }
    }

    public void Apply(IEvent<ReviewReplyWithheld> @event, RunDetails view)
    {
        int index = view.HeldReplies.FindIndex(held => held.ReplyId == @event.Data.ReplyId);
        // A reply already posted is never un-posted by a later withheld record.
        if (index >= 0 && view.HeldReplies[index].PostedAt is null)
        {
            view.HeldReplies[index] = view.HeldReplies[index] with
            {
                WithheldReason = @event.Data.Reason,
                WithheldAt = @event.Data.WithheldAt,
            };
        }
    }

    private static void MarkHeldReplyPosted(RunDetails view, Guid? heldReplyId, DateTimeOffset postedAt)
    {
        int index = heldReplyId is { } id ? view.HeldReplies.FindIndex(held => held.ReplyId == id) : -1;
        if (index >= 0)
        {
            view.HeldReplies[index] = view.HeldReplies[index] with
            {
                PostedAt = postedAt,
                WithheldReason = null,
                WithheldAt = null,
            };
        }
    }

    public void Apply(IEvent<ReviewBodyReplyRefused> @event, RunDetails view) =>
        view.RefusedReviewBodyReplies.Add(new RefusedReviewBodyReplyRecord(
            @event.Data.ReviewUrl, @event.Data.Author, @event.Data.Disposition, @event.Data.Reason,
            @event.Data.RefusedAt));

    public void Apply(IEvent<CloseoutReportRecorded> @event, RunDetails view) =>
        view.CloseoutReport = @event.Data.Report.IsEmpty() ? null : @event.Data.Report;

    public void Apply(IEvent<AdvisoryReviewThreadsObserved> @event, RunDetails view) =>
        view.AdvisoryHumanReviewThreadIds = [.. @event.Data.ThreadIds];

    public void Apply(IEvent<ReviewDisagreementReplyDirected> @event, RunDetails view) =>
        view.ChangesRequestedReplyDirections.Add(new ReviewDisagreementReplyDirection(
            @event.Data.Choice, @event.Data.PostedBody, @event.Data.PostedTarget, @event.Data.DirectedAt));

    public void Apply(IEvent<ReviewThreadsTriaged> @event, RunDetails view)
    {
        view.ReviewThreadOutcomes.AddRange(@event.Data.Threads);
        view.LastReviewThreadOutcomes = [.. @event.Data.Threads];
    }

    public void Apply(IEvent<ReviewParked> @event, RunDetails view)
    {
        view.ParkedReason = @event.Data.Reason;
        view.ParkedNeedsFixesOffersNoProgress = @event.Data.NeedsFixesOffersNoProgress;
        view.ParkedIsInteractiveGate = @event.Data.IsInteractiveGate;
        view.ParkedIsHumanGate = @event.Data.IsHumanGate;
        if (@event.Data.IsHumanGate)
        {
            // A fresh gate park withdraws any earlier answer, so task show never says a stop is approved
            // while the run is parked at it again.
            view.HumanGateAnsweredAt = null;
            view.HumanGateAnsweredByOwnerId = null;
        }

        EndPipelineSessions(view);
        view.State = RunState.ReviewParked;
    }

    public void Apply(IEvent<ReviewBoundaryApproved> @event, RunDetails view)
    {
        view.BoundaryApprovals.Add(new BoundaryApprovalRecord(@event.Data.ApprovedAt));
        if (view.ParkedIsHumanGate)
        {
            view.HumanGateAnsweredAt = @event.Data.ApprovedAt;
            view.HumanGateAnsweredByOwnerId = @event.Data.ApprovedByOwnerId;
        }

        view.ParkedIsHumanGate = false;
        view.ParkedReason = null;
        view.ParkedNeedsFixesOffersNoProgress = false;
        view.ParkedIsInteractiveGate = false;
        // The resume sweep re-dispatches; until it does, nothing is running.
        EndPipelineSessions(view);
        view.State = RunState.UnderReview;
    }

    /// <summary>
    /// The human fixed the findings by hand (<c>h9k review fixed</c>, task: a human at the wheel
    /// takes the fix role herself). Mirrors <c>Apply(IEvent&lt;ReviewBoundaryApproved&gt;)</c>'s
    /// park bookkeeping — the park is over, so its reason and flags go — and
    /// <c>Apply(IEvent&lt;ReviewFixCompleted&gt;)</c>'s session bookkeeping: the gates run next and
    /// they are not a session, so nothing is left for the phase line to claim is running. Unlike
    /// either, it also accumulates the fix itself for the settled-rulings surface.
    /// <para>
    /// <see cref="LastReviewVerdict"/> is deliberately left exactly as the cycle's own reviewers
    /// left it: the findings were fixed, not overruled, so overwriting the reviewers' verdict
    /// here would report a judgment nobody made.
    /// </para>
    /// </summary>
    public void Apply(IEvent<ReviewHumanFixApplied> @event, RunDetails view)
    {
        view.HumanFixes.Add(new HumanFixRecord(
            @event.Data.Cycle, @event.Data.NoChangeReason, @event.Data.AppliedAt));
        // The aggregate reopens the verdict at the pull-request boundary, which is the human gate or interactive
        // mode's own park there. The view keeps no park phase, but a hand fix is accepted only at the
        // review-verdict-to-fix park (which holds a NeedsFixes verdict) and at this boundary, so an interactive
        // park over a merge-ready verdict that receives one is the boundary.
        if (view.ParkedIsHumanGate
            || (view.ParkedIsInteractiveGate && view.LastReviewVerdict == ReviewVerdict.MergeReady))
        {
            // Review had settled merge-ready; the person's commits reopen it, as they do on the aggregate.
            view.LastReviewVerdict = ReviewVerdict.NeedsFixes;
        }

        view.HumanGateAnsweredAt = null;
        view.HumanGateAnsweredByOwnerId = null;

        view.ParkedIsHumanGate = false;
        view.ParkedReason = null;
        view.ParkedNeedsFixesOffersNoProgress = false;
        view.ParkedIsInteractiveGate = false;
        EndPipelineSessions(view);
        view.State = RunState.UnderReview;
    }

    public void Apply(IEvent<ReviewParkResolved> @event, RunDetails view)
    {
        view.LastReviewVerdict = @event.Data.Verdict;
        // A thread-dispute park (Decisions Log #62) lands before any reviewer read the diff — the
        // human decided the disputed thread, not a review finding, so it is not a settled ruling a
        // later review prompt should be handed. Keyed on ReviewCycle == 0 rather than State-at-
        // park-time (cycle-6 human triage): ReviewCycle stays 0 for the entire dispute-and-resolve
        // round trip no matter how many times the resumed session disputes again (cycle numbers
        // start at 1, at the first ordinary ReviewDispatched), while State-at-park-time reads
        // UnderReview, not Verifying, on every dispute past the first — ReviewFixDispatched moves
        // State to UnderReview before the resumed session ever parks again, so a second-or-later
        // resolve keyed on that would wrongly record the resolution as a settled ruling.
        // ReviewResolveCommand.cs keys its rebase-conflict refusal on the same ReviewCycle == 0
        // fact, though its guard is narrower (MergeReady on a Rebase follow-up); the shared
        // precedent is only that cycle 0 is the reliable "before any reviewer read the diff"
        // discriminator, not the surrounding condition. (This mirrors RunAggregate.Apply, which still keys its own
        // Reverify-vs-ordinary-resolution branch on its own ParkedFromState field — a pre-existing
        // divergence this task did not introduce and is not fixing here; see the deferred draft
        // 5cd7917e.)
        // ReviewCycle == 0 alone over-excludes, though (independent pre-PR review, cycle 1,
        // conformance lens): interactive mode's own "build done to review" boundary also parks at
        // cycle 0 with nothing disputed, and AGENTS.md's carry-forward rule (Decisions Log #88)
        // names exactly one exception — a thread-dispute park (#62) — which an interactive-gate
        // park is not. view.ParkedIsInteractiveGate (still true here; cleared just below) is what
        // tells the two cycle-0 parks apart, the same discriminator ReviewResolveCommand.cs's own
        // rebase-conflict refusal already uses for the identical collision.
        //
        // A disputed pre-final-pass rebase conflict (task: a run rebases its branch onto the
        // current base branch, independent pre-PR review, cycle 2, adversarial lens) is the
        // identical case for the identical reason, but ReviewCycle alone cannot discriminate it:
        // this dispute can land at any review cycle, mid-run, not only at cycle 0 the way a
        // thread dispute always does. view.ParkedOnRebaseRecoveryDispute is still the value this
        // park's own PreFinalPassRebaseRecoveryCompleted set (the reset below runs after this
        // check), so it is what the ReviewCycle == 0 check is for thread disputes here — the
        // human decided the conflict, not a review finding, so it must not ride into a later
        // review prompt as a settled ruling on the diff either.
        //
        // A spent Settling-gate repair round cap (task: a pre-final-pass rebase that applies
        // cleanly but breaks the mandatory gate gets a repair lap inside the same run instead of
        // failing it) is the identical case for the identical reason: the human is ruling on a
        // gate failure, not a review finding, so ParkedOnSettlingGateRepairCap excludes it here too
        // (independent pre-PR review, cycle 1, adversarial lens).
        if ((view.ReviewCycle != 0 || view.ParkedIsInteractiveGate)
            && !view.ParkedOnRebaseRecoveryDispute && !view.ParkedOnSettlingGateRepairCap)
        {
            view.ReviewParkResolutions.Add(new ReviewParkResolution(
                view.ReviewCycle, @event.Data.Verdict, @event.Data.Reason, @event.Data.ResolvedAt));
        }

        if (view.ParkedIsHumanGate)
        {
            // Only a merge-ready resolve answers the gate; a redirect withdraws any earlier answer.
            bool answered = @event.Data.Verdict == ReviewVerdict.MergeReady;
            view.HumanGateAnsweredAt = answered ? @event.Data.ResolvedAt : null;
            view.HumanGateAnsweredByOwnerId = answered ? @event.Data.ResolvedByOwnerId : null;
        }

        view.ParkedIsHumanGate = false;
        view.ParkedReason = null;
        view.ParkedNeedsFixesOffersNoProgress = false;
        view.ParkedIsInteractiveGate = false;
        view.ParkedOnRebaseRecoveryDispute = false;
        view.ParkedOnSettlingGateRepairCap = false;
        view.ParkedOnReviewDisagreement = false;
        // The resume sweep re-dispatches; until it does, nothing is running.
        EndPipelineSessions(view);
        view.State = RunState.UnderReview;
    }

    /// <summary>
    /// <c>h9k task skip-to-pr</c> (idea 6e6d0200, Card 3). Mirrors <c>RunAggregate.Apply(ReviewSkippedToPullRequest)</c>:
    /// the run is merge-ready as far as the pipeline is concerned, whatever park or build state the
    /// skip was recorded from, so the resume sweep reads it as UnderReview and goes straight to
    /// the opener. Nothing is running until it does.
    /// </summary>
    public void Apply(IEvent<ReviewSkippedToPullRequest> @event, RunDetails view)
    {
        view.ReviewSkip = new ReviewSkipRecord(
            @event.Data.SkippedByOwnerId, @event.Data.OwnerRootFingerprint, @event.Data.SkippedAt,
            @event.Data.Reason, @event.Data.ReasonByAgent, [.. @event.Data.Skipped]);
        view.LastReviewVerdict = ReviewVerdict.MergeReady;
        view.ReviewSettlement = ReviewSettlement.Overridden;
        view.ParkedIsHumanGate = false;
        view.ParkedReason = null;
        view.ParkedNeedsFixesOffersNoProgress = false;
        view.ParkedIsInteractiveGate = false;
        view.ParkedOnRebaseRecoveryDispute = false;
        view.ParkedOnSettlingGateRepairCap = false;
        view.ParkedOnReviewDisagreement = false;
        EndPipelineSessions(view);
        view.State = RunState.UnderReview;
    }

    public void Apply(IEvent<ExternalInteractionLogged> @event, RunDetails view) =>
        view.ExternalInteractions.Add(new ExternalInteractionRecord(
            @event.Data.LoggedAt, @event.Data.Party, @event.Data.Summary, @event.Data.HumanDirected,
            @event.Data.Reason));

    public void Apply(IEvent<LocalLaunchStarted> @event, RunDetails view) =>
        view.LocalLaunch = new LocalLaunchState(
            @event.Data.LaunchId, @event.Data.TaskId, @event.Data.NodeId, @event.Data.WorktreePath,
            @event.Data.Steps,
            NextStepNumber: 1, AwaitingHumanAtStep: null, Processes: [], @event.Data.Walker,
            Port: null, Address: string.Empty,
            @event.Data.StartedAt, StoppedReason: null, StoppedAt: null, FailedAtStep: null, FailedReason: null);

    public void Apply(IEvent<LocalLaunchPausedForHuman> @event, RunDetails view) =>
        view.LocalLaunch = Launch(view, @event.Data.LaunchId) is { } launch
            ? launch with
            {
                NextStepNumber = @event.Data.StepNumber,
                AwaitingHumanAtStep = @event.Data.StepNumber,
                Walker = null,
            }
            : view.LocalLaunch;

    public void Apply(IEvent<LocalLaunchResumed> @event, RunDetails view) =>
        view.LocalLaunch = Launch(view, @event.Data.LaunchId) is { } launch
            ? launch with
            {
                NextStepNumber = @event.Data.FromStepNumber,
                AwaitingHumanAtStep = null,
                Walker = @event.Data.Walker,
            }
            : view.LocalLaunch;

    public void Apply(IEvent<LocalLaunchRunning> @event, RunDetails view) =>
        view.LocalLaunch = Launch(view, @event.Data.LaunchId) is { } launch
            ? launch with
            {
                NextStepNumber = @event.Data.NextStepNumber,
                AwaitingHumanAtStep = null,
                Processes = @event.Data.Processes,
                // The pass that recorded this is over: it walked to the end of the plan or to the
                // step it is about to pause at, and the h9k process that did it exits moments
                // later. Leaving it set would have the next reader take a dead pid for a walk
                // still in flight.
                Walker = null,
                Port = @event.Data.Port,
                Address = @event.Data.Address,
            }
            : view.LocalLaunch;

    public void Apply(IEvent<LocalLaunchFailed> @event, RunDetails view) =>
        view.LocalLaunch = Launch(view, @event.Data.LaunchId) is { } launch
            ? launch with
            {
                AwaitingHumanAtStep = null,
                Processes = [],
                Walker = null,
                FailedAtStep = @event.Data.StepNumber,
                FailedReason = @event.Data.Reason,
            }
            : view.LocalLaunch;

    public void Apply(IEvent<LocalLaunchStopped> @event, RunDetails view) =>
        view.LocalLaunch = Launch(view, @event.Data.LaunchId) is { } launch
            ? launch with
            {
                AwaitingHumanAtStep = null,
                Processes = [],
                Walker = null,
                StoppedReason = @event.Data.Reason,
                StoppedAt = @event.Data.StoppedAt,
            }
            : view.LocalLaunch;

    /// <summary>
    /// The recorded launch, but only when the event names the same one. A launch event for some
    /// other launch id is one this document has already been superseded past — a stop arriving
    /// after a fresh launch started, say — and applying it would move the live launch's state on a
    /// fact observed about a dead one.
    /// </summary>
    private static LocalLaunchState? Launch(RunDetails view, Guid launchId) =>
        view.LocalLaunch is { } launch && launch.LaunchId == launchId ? launch : null;

    public void Apply(IEvent<RunPhaseDelegated> @event, RunDetails view) =>
        view.PhaseDelegations.Add(new PhaseDelegation(
            @event.Data.DelegatedAt, @event.Data.Note, @event.Data.DelegatedByOwnerId, @event.Data.SessionName,
            @event.Data.SessionFileKey, @event.Data.Model));

    public void Apply(IEvent<PullRequestOpened> @event, RunDetails view)
    {
        view.PullRequestUrl = @event.Data.PullRequestUrl;
        view.PullRequestNumber = @event.Data.PullRequestNumber;
        view.PullRequestPushedAt = @event.Data.OpenedAt;
        view.OpenedAgainstBaseBranch = @event.Data.OpenedAgainstBaseBranch;
        EndSessions(view);
        view.State = RunState.AwaitingReview;
    }

    public void Apply(IEvent<PullRequestUpdated> @event, RunDetails view)
    {
        view.PullRequestUrl = @event.Data.PullRequestUrl;
        view.PullRequestNumber = @event.Data.PullRequestNumber;
        view.PullRequestPushedAt = @event.Data.UpdatedAt;
        EndSessions(view);
        view.State = RunState.AwaitingReview;
    }

    /// <summary>
    /// State-free by design (see the event's own doc): a Failed run stays Failed so it lands in
    /// the orphan sweep's candidate set rather than the watched one.
    /// </summary>
    public void Apply(IEvent<PullRequestRecordedOnFailedRun> @event, RunDetails view)
    {
        view.PullRequestUrl = @event.Data.PullRequestUrl;
        view.PullRequestNumber = @event.Data.PullRequestNumber;
    }

    public void Apply(IEvent<PullRequestChecksFailed> @event, RunDetails view)
    {
        view.FailingChecks = [.. @event.Data.FailedChecks];
        view.State = RunState.ChecksFailing;
    }

    public void Apply(IEvent<ReviewFeedbackReceived> @event, RunDetails view)
    {
        view.UnresolvedReviewThreads = @event.Data.UnresolvedThreadCount;
        view.UnresolvedHumanReviewThreads = @event.Data.UnresolvedHumanThreadCount;
        view.State = RunState.ReviewPending;
    }

    public void Apply(IEvent<ReviewErrored> @event, RunDetails view)
    {
        view.ErroredReviewUrl = @event.Data.ReviewUrl;
        view.State = RunState.ReviewPending;
    }

    // State-free by design — see RunAggregate.Apply(CopilotReviewUnavailable).
    public void Apply(IEvent<CopilotReviewUnavailable> @event, RunDetails view)
    {
        view.CopilotReviewUnavailableUrl = @event.Data.ReviewUrl;
        view.CopilotReviewUnavailableReason = @event.Data.Reason;
        view.CopilotReviewUnavailableAt = @event.Data.ObservedAt;
    }

    // Informational only — see RunAggregate.Apply(ExternalReviewObserved).
    public void Apply(IEvent<ExternalReviewObserved> @event, RunDetails view)
    {
        // The settle-window anchor: set only on the transition INTO RequestedPending (read off
        // the view's own prior value before it is overwritten below), never refreshed on every
        // sweep that merely confirms the same still-pending request — otherwise a review that has
        // sat pending for the whole settle window would never actually trip it.
        if (@event.Data.State == ExternalReviewState.RequestedPending)
        {
            view.CopilotReviewRequestPendingSince ??= @event.Data.ObservedAt;
        }
        else
        {
            view.CopilotReviewRequestPendingSince = null;
        }

        // The checks-pending anchor, read off the view's own prior value before it is overwritten
        // below, and on exactly the terms the Copilot anchor above uses: set on the transition INTO
        // a pending CI picture, cleared the moment one reads complete, and never refreshed by a
        // sweep that only confirms the same pending picture again. The dedup in
        // CloseoutEngine.RecordExternalReviewObservationAsync compares ChecksPending as its own
        // axis, so both transitions always land an event of their own to be read here.
        if (@event.Data.ChecksPending)
        {
            view.ExternalReviewChecksPendingSince ??= @event.Data.ObservedAt;
        }
        else
        {
            view.ExternalReviewChecksPendingSince = null;
        }

        view.ExternalReviewState = @event.Data.State;
        view.ExternalReviewThreadCount = @event.Data.ThreadCount;
        view.ExternalReviewChecksPending = @event.Data.ChecksPending;
        view.ExternalReviewDecision = @event.Data.ReviewDecision;
        view.ExternalOutstandingReviewerLogins = [.. @event.Data.OutstandingReviewerLogins ?? []];
        view.ExternalOutstandingHumanReviewerLogins = [.. @event.Data.OutstandingHumanReviewerLogins ?? []];
        view.ExternalChangesRequestedByLogins = [.. @event.Data.ChangesRequestedByLogins ?? []];
        view.ExternalHumanReviewersAwaitingApprovalLogins =
            [.. @event.Data.HumanReviewersAwaitingApprovalLogins ?? []];
        // Deliberately not coalesced to false: an observation recorded before this was collected
        // says nothing about whether a reviewer was ever asked, and writing false would turn that
        // silence into the one claim the after-human-review mode acts on (AGENTS.md, never guess
        // at unobserved facts). A later sweep on the current build fills it in.
        view.ExternalHumanReviewEverRequested =
            @event.Data.HumanReviewEverRequested ?? view.ExternalHumanReviewEverRequested;
    }

    public void Apply(IEvent<PullRequestAutoMergeAttempted> @event, RunDetails view)
    {
        view.LastAutoMergeSucceeded = @event.Data.Succeeded;
        view.LastAutoMergeFailureReason = @event.Data.FailureReason;
        view.LastAutoMergeAttemptedAt = @event.Data.AttemptedAt;
    }

    public void Apply(IEvent<PullRequestConflictObserved> @event, RunDetails view)
    {
        view.State = RunState.Conflicting;
        view.LastConflictWasReplay = @event.Data.ReplayConflict;
    }

    // Informational only — see RunAggregate.Apply(PullRequestMechanicalRebaseAttempted).
    public void Apply(IEvent<PullRequestMechanicalRebaseAttempted> @event, RunDetails view)
    {
        view.LastMechanicalRebaseSucceeded = @event.Data.Succeeded;
        view.LastMechanicalRebaseDetail = @event.Data.Detail;
        view.LastMechanicalRebasePushedCommit = @event.Data.PushedCommit;
        view.LastMechanicalRebaseAt = @event.Data.AttemptedAt;
        view.LastMechanicalRebaseFallback = @event.Data.Fallback;
    }

    // Informational only — see RunAggregate.Apply(StackedPullRequestRetargeted), including why
    // BaseBranch is cleared only on a successful attempt and cleared to blank rather than written.
    public void Apply(IEvent<StackedPullRequestRetargeted> @event, RunDetails view)
    {
        view.LastStackedRetargetSucceeded = @event.Data.Succeeded;
        view.LastStackedRetargetDetail = @event.Data.Detail;
        view.LastStackedRetargetAt = @event.Data.RetargetedAt;
        if (@event.Data.Succeeded)
        {
            view.BaseBranch = string.Empty;
        }
    }

    // Informational only — see RunAggregate.Apply(RunRebasedOntoBase). The pre-final-pass check
    // re-runs on every Settling entry (task: a run rebases its branch onto the current base
    // branch), so a real rebase or a recovery is routinely followed, moments later, by a no-op
    // re-check that finds nothing left to do — that later no-op carries no new information and
    // must not clobber the meaningful outcome already on record (independent pre-PR review,
    // cycle 1, both lenses: without this guard, `h9k task show` reported the last *check* rather
    // than the last *rebase*, including overwriting `recovered by a narrow session` the instant
    // the loop re-entered Settling after the recovery completed).
    public void Apply(IEvent<RunRebasedOntoBase> @event, RunDetails view)
    {
        // BaseCommit's own update below is deliberately outside this guard, mirroring
        // RunAggregate.Apply(RunRebasedOntoBase): a trailing no-op after a real rebase carries no
        // new information for the Last* display fields, but a ParentMergedAligned no-op
        // (ForkPointAdvanced true) still has to move the recorded fork point even when it happens
        // to land right after one — the two guards diverging here would leave this read model
        // stuck on a stale BaseCommit the aggregate itself already moved past.
        if (!(@event.Data.WasNoOp && view.LastPreFinalPassRebaseAt is not null && view.LastPreFinalPassRebaseWasNoOp == false))
        {
            view.LastPreFinalPassRebaseWasNoOp = @event.Data.WasNoOp;
            view.LastPreFinalPassRebaseRecovered = @event.Data.RecoveredByAgentSession;
            view.LastPreFinalPassRebaseFromCommit = @event.Data.RebasedFromCommit;
            view.LastPreFinalPassRebaseOntoCommit = @event.Data.RebasedOntoCommit;
            view.LastPreFinalPassRebaseDetail = @event.Data.Detail;
            view.LastPreFinalPassRebaseAt = @event.Data.RebasedAt;
        }

        // See RunAggregate.Apply(RunRebasedOntoBase): a real rebase moves this branch's fork point,
        // so the recorded one has to move with it or a later replay reads an upstream the branch may
        // no longer contain — and so does a ParentMergedAligned no-op (ForkPointAdvanced true), whose
        // own WasNoOp stays true because nothing here moved HEAD, only the recorded fork point.
        if ((!@event.Data.WasNoOp || @event.Data.ForkPointAdvanced) && @event.Data.OntoCommitObserved)
        {
            view.BaseCommit = @event.Data.RebasedOntoCommit;
        }
    }

    public void Apply(IEvent<StackAssessmentDispatched> @event, RunDetails view)
    {
        view.HasDispatchedStackAssessment = true;
        view.LastStackAssessmentParkKind = @event.Data.ParkKind;
    }

    public void Apply(IEvent<StackAssessmentCompleted> @event, RunDetails view)
    {
        view.LastStackAssessmentVerdict = @event.Data.Verdict;
        view.LastStackAssessmentEvidence = @event.Data.Evidence;

        // Mirrors RunAggregate.Apply(StackAssessmentCompleted): undecidable names nothing worth
        // trusting over what this run already had, so only aligned and replay move the recorded
        // fork point and base.
        if ((StackAssessmentVerdictKind)@event.Data.Verdict == StackAssessmentVerdictKind.Undecidable)
        {
            return;
        }

        if (@event.Data.BoundaryCommit.IsNotBlank())
        {
            view.BaseCommit = @event.Data.BoundaryCommit;
        }

        // OntoIsProjectBaseBranch clears unconditionally — see RunAggregate.Apply(StackAssessmentCompleted)'s
        // own comment for why ResolvedBaseBranchName's blank cannot also mean "clear it".
        if (@event.Data.OntoIsProjectBaseBranch)
        {
            view.BaseBranch = string.Empty;
        }
        else if (@event.Data.ResolvedBaseBranchName.IsNotBlank())
        {
            view.BaseBranch = @event.Data.ResolvedBaseBranchName;
        }
    }

    public void Apply(IEvent<PreFinalPassRebaseRecoveryDispatched> @event, RunDetails view)
    {
        // The branch is about to gain an agent's commits, so an approval given at the gate is spent (mirrors RunAggregate).
        view.HumanGateAnsweredAt = null;
        view.HumanGateAnsweredByOwnerId = null;
        StartSession(
            view, AgentRole.Fix, ReviewLens.Unknown, @event.Data.ProcessId, @event.Data.ProcessStartedAt,
            name: @event.Data.SessionName);
        view.State = RunState.UnderReview;
    }

    /// <summary>The recovery session ended — see Apply(IEvent&lt;ReviewFixCompleted&gt;) above for why nothing is left running either way.</summary>
    public void Apply(IEvent<PreFinalPassRebaseRecoveryCompleted> @event, RunDetails view)
    {
        EndPipelineSessions(view);
        view.ParkedOnRebaseRecoveryDispute = @event.Data.Outcome == ReviewFixOutcome.Disputed;
    }

    /// <summary>
    /// The Settling-gate repair session's own mirror of <see cref="Apply(IEvent{PreFinalPassRebaseRecoveryDispatched}, RunDetails)"/>
    /// (task: a pre-final-pass rebase that applies cleanly but breaks the mandatory gate gets a
    /// repair lap inside the same run instead of failing it) — without this, <c>h9k task show</c>
    /// would read no session as running at all while this one is in flight, the same
    /// "nothing observed" gap a stream written before session recording existed already reads as.
    /// </summary>
    public void Apply(IEvent<SettlingGateRepairDispatched> @event, RunDetails view)
    {
        // Spent for the same reason as a rebase-recovery session's (mirrors RunAggregate).
        view.HumanGateAnsweredAt = null;
        view.HumanGateAnsweredByOwnerId = null;
        StartSession(
            view, AgentRole.Fix, ReviewLens.Unknown, @event.Data.ProcessId, @event.Data.ProcessStartedAt,
            name: @event.Data.SessionName);
        view.State = RunState.UnderReview;
    }

    /// <summary>The repair session ended — see Apply(IEvent&lt;PreFinalPassRebaseRecoveryCompleted&gt;) above for the identical shape.</summary>
    public void Apply(IEvent<SettlingGateRepairCompleted> @event, RunDetails view) => EndPipelineSessions(view);

    /// <summary>
    /// The Settling-gate repair round cap is spent and the run parked (task: a pre-final-pass
    /// rebase that applies cleanly but breaks the mandatory gate gets a repair lap inside the same
    /// run instead of failing it) — sets <see cref="ParkedOnSettlingGateRepairCap"/> so
    /// <c>Apply(IEvent&lt;ReviewParkResolved&gt;)</c> knows this park rules on a gate failure, not a
    /// review finding, the same discriminator <see cref="ParkedOnRebaseRecoveryDispute"/> already
    /// gives that park (independent pre-PR review, cycle 1, adversarial lens: without a handler
    /// here, this park had no way to tell itself apart from an ordinary review park, so its
    /// resolution rode into every later review prompt as a settled ruling on the diff).
    /// </summary>
    public void Apply(IEvent<SettlingGateRepairCapReached> @event, RunDetails view) =>
        view.ParkedOnSettlingGateRepairCap = true;

    public void Apply(IEvent<ReviewRerequested> @event, RunDetails view)
    {
        view.ReviewRerequestCount++;
        view.RequestedReviewerLogins.Add(@event.Data.Reviewer);
    }

    // The run stays AwaitingReview: a countersign request is a question asked, not a
    // finding received, and the monitor must keep watching this pull request for the answer.
    public void Apply(IEvent<ReviewRerequestedAfterFixes> @event, RunDetails view)
    {
        view.ReviewRerequestsAfterFixes++;
        view.RequestedReviewerLogins.AddRange(@event.Data.Reviewers);
    }

    // The login is recorded so closeout's human-engagement check knows this pending request is
    // the platform's own, not a person re-requesting (HasHumanEngagement/StillAwaitingOwnRequest).
    // ReviewRerequestsAfterFixes is deliberately NOT incremented: this re-request is unconditional
    // and is bounded by the lifetime reopen budget, not by the countersign pass cap, and spending
    // that cap here would silence a later genuine countersign on the same pull request.
    public void Apply(IEvent<ChangesRequestedReviewerRerequested> @event, RunDetails view) =>
        view.RequestedReviewerLogins.Add(@event.Data.Reviewer);

    public void Apply(IEvent<CloseoutParked> @event, RunDetails view)
    {
        view.ParkedReason = @event.Data.Reason;
        EndSessions(view);
        view.State = RunState.CloseoutParked;
    }

    public void Apply(IEvent<CloseoutBudgetGranted> @event, RunDetails view) =>
        view.HumanGrantedAt = @event.Data.GrantedAt;

    public void Apply(IEvent<PullRequestMerged> @event, RunDetails view)
    {
        view.PullRequestMergedAt = @event.Data.MergedAt;
        view.PullRequestMergeObservedAt = @event.Data.MergedAt ?? @event.Data.ObservedAt;
    }

    public void Apply(IEvent<ReviewEndedByMerge> @event, RunDetails view)
    {
        view.ReviewEndedByMergeAtCycle = @event.Data.Cycle;
        view.ReLandDraftTaskId = @event.Data.ReLandDraftTaskId;
    }

    public void Apply(IEvent<PullRequestClosed> @event, RunDetails view)
    {
        view.FailureReason = RunDetails.PullRequestClosedWithoutMerge;
        EndSessions(view);
        view.State = RunState.Failed;
        view.FinishedAt = @event.Data.ObservedAt;
    }

    public void Apply(IEvent<RunHandoffRecorded> @event, RunDetails view)
    {
        view.HandoffOutcome = @event.Data.Outcome ?? HandoffOutcome.Unknown;
        view.HandoffSummary = @event.Data.Summary;
    }

    public void Apply(IEvent<ContextSynthesisDispatched> @event, RunDetails view)
    {
        view.ContextSynthesisSessions++;
        StartSession(
            view, AgentRole.Synthesis, ReviewLens.Unknown, @event.Data.ProcessId, @event.Data.ProcessStartedAt,
            name: @event.Data.SessionName);
    }

    public void Apply(IEvent<ContextSynthesisCompleted> @event, RunDetails view)
    {
        view.ContextSynthesized = @event.Data.Synthesized;
        EndSessions(view);
    }

    public void Apply(IEvent<RunCompleted> @event, RunDetails view)
    {
        EndSessions(view);
        view.State = RunState.Completed;
        view.FinishedAt = @event.Data.CompletedAt;
    }

    public void Apply(IEvent<RunBudgetExhausted> @event, RunDetails view)
    {
        view.ParkedReason =
            "token budget exhausted - resumes when the subscription window resets";
        view.Delivered = view.State.DeliveredAfterPark(view.Delivered);
        view.State = RunState.BudgetParked;
    }

    public void Apply(IEvent<RunClaudeCodeAccountRecorded> @event, RunDetails view)
    {
        view.ClaudeCodeAccountRecorded = true;
        view.ClaudeCodeConnectionId = @event.Data.ConnectionId;
    }

    public void Apply(IEvent<RunAccountHeld> @event, RunDetails view)
    {
        // Where the resume re-enters: nowhere special for a primary session (it starts again), the state the
        // run was in for a pipeline leg, and unchanged for a second refusal of a run that was already held.
        if (@event.Data.PrimarySession)
        {
            view.AccountHeldFromState = null;
        }
        else if (view.State != RunState.LaunchHeld)
        {
            view.AccountHeldFromState = view.State;
        }

        EndPipelineSessions(view);
        view.ParkedReason = $"waiting on its Claude Code account - {@event.Data.Reason}";
        view.Delivered = view.State.DeliveredAfterPark(view.Delivered);
        view.State = RunState.LaunchHeld;
        view.LaunchHeldAt = @event.Data.HeldAt;
        view.AccountHeldConnectionId = @event.Data.ConnectionId;
        // Mirrors RunAggregate: a refused stack assessment never ran, so the run's one assessment is given back.
        if (view.HasDispatchedStackAssessment && view.LastStackAssessmentVerdict is null)
        {
            view.HasDispatchedStackAssessment = false;
            view.LastStackAssessmentParkKind = null;
        }
    }

    // The account's check passed and the run went back to the stage it was held at, so it reads as live again
    // (and counts against the node's ceiling) while the resumed gates or review run.
    public void Apply(IEvent<RunAccountHoldResumed> @event, RunDetails view)
    {
        view.ParkedReason = null;
        view.State = @event.Data.ResumedState;
        view.AccountHeldConnectionId = null;
        view.AccountHeldFromState = null;
    }

    public void Apply(IEvent<RunLaunchHeld> @event, RunDetails view)
    {
        view.AccountHeldConnectionId = null;
        view.AccountHeldFromState = null;
        // Sessions cleared here too, matching RunCompleted and ContextSynthesisCompleted above
        // (Copilot review, PR #317): this event can land directly after a review, fix,
        // rebase-recovery, or pr-review dispatch event with no generic leg-completed event first,
        // so without this ActiveSessions would still name the process that just exited, and
        // h9k status/task show would read a launch-held run as though a session were still live.
        // Past the build the owner's driving session is recorded beside the pipeline's and is not
        // the process that failed to launch, so it stays (EndPipelineSessions).
        EndPipelineSessions(view);
        view.ParkedReason = $"waiting on the node to relaunch sessions - {@event.Data.ObservedMessage}";
        view.Delivered = view.State.DeliveredAfterPark(view.Delivered);
        view.State = RunState.LaunchHeld;
        view.LaunchHeldAt = @event.Data.HeldAt;
    }

    public void Apply(IEvent<RunSessionErrorRetried> @event, RunDetails view)
    {
        view.SessionErrorRetries.Add(new SessionErrorRetryRecord(
            @event.Data.Leg, @event.Data.Cycle, @event.Data.Lens, @event.Data.ObservedMessage, @event.Data.RetriedAt));
        if (@event.Data.Leg == RunSessionLeg.Build)
        {
            view.PendingBuildSessionErrorRetry = true;
        }
    }

    public void Apply(IEvent<RunUncommittedWorkRecoveryAttempted> @event, RunDetails view)
    {
        view.UncommittedWorkRecoveries.Add(new UncommittedWorkRecoveryRecord(
            @event.Data.StrandedFiles, @event.Data.Reason, @event.Data.AttemptedAt, RecoveredCleanly: null,
            DiscardedFiles: [], @event.Data.Leg ?? RunSessionLeg.Unknown));
    }

    public void Apply(IEvent<RunUncommittedWorkRecoveryCompleted> @event, RunDetails view)
    {
        // The completion always answers the most recently attempted recovery: a leg's own
        // attempt is recorded before its recovery session is even spawned, and the next
        // VerifyAsync call for this run never offers a second one on the same leg while this
        // one's own completion is still unrecorded, so attempts and completions interleave
        // one at a time rather than racing.
        if (view.UncommittedWorkRecoveries.Count > 0)
        {
            int lastIndex = view.UncommittedWorkRecoveries.Count - 1;
            UncommittedWorkRecoveryRecord recovery = view.UncommittedWorkRecoveries[lastIndex];
            view.UncommittedWorkRecoveries[lastIndex] = recovery with
            {
                RecoveredCleanly = @event.Data.RecoveredCleanly,
                DiscardedFiles = @event.Data.DiscardedFiles,
                CompletedAt = @event.Data.CompletedAt,
            };
        }
    }

    public void Apply(IEvent<RunFailed> @event, RunDetails view)
    {
        EndSessions(view);
        view.State = RunState.Failed;
        view.FailureReason = @event.Data.Reason;
        view.FailedDuringPullRequestOpen = @event.Data.FailedDuringPullRequestOpen;
        view.FinishedAt = @event.Data.FailedAt;
    }

    public void Apply(IEvent<RunKilled> @event, RunDetails view)
    {
        EndSessions(view);
        view.State = RunState.Killed;
        view.FailureReason = @event.Data.Reason;
        view.FinishedAt = @event.Data.KilledAt;
    }

    public void Apply(IEvent<RunSuperseded> @event, RunDetails view)
    {
        EndSessions(view);
        view.State = RunState.Superseded;
        view.FinishedAt = @event.Data.SupersededAt;
    }

    public void Apply(IEvent<InteractiveSessionStarted> @event, RunDetails view)
    {
        view.InteractiveClaudeSessionId = @event.Data.ClaudeSessionId;
        // Guarded, unlike the unconditional InteractiveClaudeSessionId write above: h9k task
        // start appends this identical event for its own headless build agent (SessionRoleName.Build),
        // not for a human, and mirroring that verbatim here told every later review/fix prompt that
        // agent's own exited session was "the human's own registered session" (independent pre-PR
        // review, cycle 1, both lenses). Matched against THIS run's own task's machine-composed
        // build-session name exactly, not merely a "-build" suffix (independent pre-PR review,
        // cycle 1, adversarial lens): a bare suffix check also caught a human's own chosen Claude
        // Code session name whenever it happened to end that way (e.g. "nightly-build"), silently
        // dropping a genuine `h9k task register-session` registration and leaving every later
        // review/fix prompt claiming nobody had ever registered. Only this exact name is
        // machine-composed and unavailable to a human choosing their own.
        string buildSessionName = SessionRoleName.For(DomainId.Short(view.TaskId), SessionRoleName.Build);
        if (!string.Equals(@event.Data.SessionName, buildSessionName, StringComparison.Ordinal))
        {
            view.RegisteredInteractiveSessionName = @event.Data.SessionName;
            view.RegisteredInteractiveClaudeSessionId = @event.Data.ClaudeSessionId;
            view.RegisteredInteractiveClaudeAccount = @event.Data.ClaudeCodeAccount ?? ClaudeCodeSessionAccount.Default;
        }
        view.InteractiveSessionCount++;
        // A live session is now actually recorded against this run, whether this append is
        // h9k task start's own original launch (already null, a no-op) or a human re-entering
        // after the unattended sweep flagged it needs-you — h9k task drive is one of the three
        // levers RunUnattendedExitFlagged's own doc advises for that, but only once this exact
        // event lands: the default h9k task drive re-entry prints a prompt and appends nothing on
        // its own, so what actually clears this field is the pasted session's own first act,
        // h9k task register-session (or, on the legacy --direct-launch path, the launch itself)
        // (independent pre-PR review, cycle 3, adversarial lens — the field stayed stale, and the
        // row kept reading needs-you, for as long as an operator sat at the printed prompt without
        // yet running register-session). Nothing else ever clears this field (independent pre-PR
        // review, cycle 1, both lenses: leaving it set once a session is genuinely attached left
        // AttentionComposer and TaskPhaseComposer reporting needs-you with a stale cause for as
        // long as the human was actually attached and working the claim).
        view.ExitedUnattendedReason = null;
        // @event.Timestamp (when this event was actually appended), not @event.Data.StartedAt
        // (the claude process's own start time): a direct launch's StartedAt is ~milliseconds
        // behind the append, but a self-registered session's is the pid's real start time, which
        // can predate the register-session call — and this claim's touch — by however long that
        // process was already running before the prompt was pasted into it (independent pre-PR
        // review, conformance lens, cycle 1). LastInteractiveActivityAt means "the claim was
        // touched", not "the process began existing".
        view.LastInteractiveActivityAt = @event.Timestamp;
        // Mirrors RunResumed's own update: a start-it-mine claim re-entered with h9k task drive
        // spawns under a different recorded name (the interactive-claim suffix, not build), and
        // without this the headless-versus-attended discriminator in TaskPhaseComposer keeps
        // reading the pre-re-entry build name forever (conformance and adversarial review, cycle
        // 3, on h9k task start). Blank only on a stream written before this field existed, the
        // same case RunResumed guards against.
        if (@event.Data.SessionName.IsNotBlank())
        {
            view.SessionName = @event.Data.SessionName;
        }
        // Once the pipeline owns the run, the driving session joins whatever review or fix session
        // is already recorded rather than clearing it, and the pipeline's state stays where it is.
        bool pipelineOwnsRun = view.IsPastBuild();
        StartSession(
            view, AgentRole.Interactive, ReviewLens.Unknown, @event.Data.ProcessId, @event.Data.StartedAt,
            @event.Data.MachineName, @event.Data.SessionName, joinsPipelineSessions: pipelineOwnsRun);
        if (!pipelineOwnsRun)
        {
            view.State = RunState.Running;
        }
    }

    public void Apply(IEvent<InteractiveSessionEnded> @event, RunDetails view)
    {
        if (@event.Data.InputTokens is { } input)
        {
            view.InputTokens += input;
        }

        if (@event.Data.OutputTokens is { } output)
        {
            view.OutputTokens += output;
        }

        if (@event.Data.CostUsd is { } cost)
        {
            view.CostUsd = (view.CostUsd ?? 0m) + cost;
        }

        view.LastInteractiveActivityAt = @event.Data.EndedAt;
        // Past the build the interactive session that ends is the owner's driving session, and the
        // review and fix sessions the pipeline recorded beside it are still running.
        if (view.IsPastBuild())
        {
            view.ActiveSessions.RemoveAll(session => session.Role == AgentRole.Interactive);
        }
        else
        {
            EndSessions(view);
        }
    }

    /// <summary>
    /// Records the session the run just spawned, so a reader can ask the operating system
    /// whether it is still there instead of inferring it from the run state.
    /// <para>
    /// A review pass joins whatever else the cycle already has out and replaces only its own
    /// track's record, which is what a verdict re-prompt is: the same lens, resumed under a new
    /// process. Every other role runs alone, so it replaces the lot — a build, fix or synthesis
    /// session starting is proof that whatever came before it is over.
    /// </para>
    /// </summary>
    private static void StartSession(
        RunDetails view, AgentRole role, ReviewLens? lens, int processId, DateTimeOffset? startedAt,
        string machineName = "", string name = "", bool joinsPipelineSessions = false)
    {
        ReviewLens track = lens ?? ReviewLens.Unknown;
        if (role == AgentRole.Review)
        {
            view.ActiveSessions.RemoveAll(session => session.Role == AgentRole.Review && session.Lens == track);
        }
        else if (joinsPipelineSessions)
        {
            // Only a previous driving session gives way; the review and fix sessions the daemon
            // recorded on this run stay recorded.
            view.ActiveSessions.RemoveAll(session => session.Role == AgentRole.Interactive);
        }
        else if (role != AgentRole.Build && view.IsPastBuild())
        {
            // A fix or recovery session replaces whatever else the pipeline had out, but not the
            // owner's driving session, which is recorded beside the pipeline and not part of it.
            EndPipelineSessions(view);
        }
        else
        {
            view.ActiveSessions.Clear();
        }

        view.ActiveSessions.Add(new ActiveSession(role, track, processId, startedAt, machineName, name));
    }

    /// <summary>
    /// Every session ended: the run may well still be busy (gates run in the daemon's own
    /// process), but no agent process is recorded as running, and saying so is the point.
    /// </summary>
    private static void EndSessions(RunDetails view) => view.ActiveSessions.Clear();

    /// <summary>
    /// Every session the pipeline had out is over, for the events that close a stage of the loop
    /// before the pull request opens. While the run is past the build, the owner's driving session
    /// (<c>h9k task drive</c>, registered after deliver) is recorded beside the pipeline's and is
    /// not one of them, so it stays; its own end, or the run's, is what removes it. Before then the
    /// interactive session is the build itself and goes with the rest.
    /// </summary>
    private static void EndPipelineSessions(RunDetails view)
    {
        if (view.IsPastBuild())
        {
            view.ActiveSessions.RemoveAll(session => session.Role != AgentRole.Interactive);
        }
        else
        {
            EndSessions(view);
        }
    }
}
