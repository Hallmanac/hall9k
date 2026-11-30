using Hall9k.Domain.Features.Orchestrator;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Shared.ValueObjects;

namespace Hall9k.Domain.Features.Project.Events;

/// <summary>
/// JiraProjectKey is the project's binding to a board (backlog 18): the key new cards are
/// created under and the key an agent-reported card is checked against. Optional like every
/// other setting here — absent means left alone, and present-but-empty clears the binding.
/// Appended with a default so streams written before Jira existed replay unchanged.
/// <para>
/// HomeDirectory is where the project lives on disk (backlog 47). It is a setting like the
/// rest, because the location is the owner's call while the shape inside it is the platform's;
/// <see cref="ProjectHome.None"/> clears it, which is what a project that no longer has a home
/// on this machine reads as. RepositoryPath moves with it: a home whose repo/ was materialised
/// is the repository the daemon cuts worktrees from, and a recorded path still naming the old
/// clone would leave the two disagreeing about where this project's code is.
/// </para>
/// <para>
/// BacklogPolicy declares where a published task's work becomes visible outside Hall9k;
/// <see cref="Project.BacklogPolicy.None"/> is both the default and the explicit "don't", the
/// same clearing idiom as everything else here. BacklogRoutingGuidance is free text handed
/// verbatim to the Jira publication agent and, for github-issues, treated as a comma-separated
/// label list — nothing more, because a deterministic issue author cannot interpret prose.
/// </para>
/// <para>
/// BranchNameTemplate is the name a task's branch is cut under, so a team whose convention keys on
/// its tracker (PROJ-14-short-slug) states that convention here instead of forking the platform;
/// <see cref="Project.BranchNameTemplate.Default"/> is both the untouched default and what 'none'
/// restores, and it renders exactly the name the platform cut before this setting existed.
/// </para>
/// </summary>
public sealed record ProjectSettingsChanged(
    Guid Id,
    Optional<IReadOnlyList<VerifyCommand>> VerifyCommands,
    Optional<bool> SkipPermissions,
    /// <summary>
    /// Retired (Decisions Log #140): the session-denominated per-project ceiling
    /// <c>h9k project set --max-parallel</c> used to record. Nothing writes it any more —
    /// <c>Handlers.ProjectDecider.ChangeSettings</c> has no parameter for it, so every event
    /// appended from here on carries <c>Optional&lt;int&gt;.None</c> — and nothing ever enforced
    /// it. The field stays because streams written before the retirement carry it and must replay
    /// unchanged; <see cref="MaxParallelTasks"/> is the runs-denominated setting that replaced it,
    /// and <c>h9k project show</c>/<c>h9k project set</c> name the retirement whenever a project
    /// still carries a recorded value here.
    /// </summary>
    Optional<int> MaxParallelAgents,
    Optional<IReadOnlyList<ContextLink>> ContextLinks,
    DateTimeOffset ChangedAt,
    Guid ChangedByOwnerId,
    Optional<CommitStyle> CommitStyle = default,
    Optional<AgentModel> Model = default,
    Optional<ReviewRerequestPolicy> ReviewRerequest = default,
    Optional<JiraProjectKey> JiraProjectKey = default,
    Optional<ProjectHome> HomeDirectory = default,
    Optional<string> RepositoryPath = default,
    Optional<BacklogPolicy> BacklogPolicy = default,
    Optional<string> BacklogRoutingGuidance = default,
    /// <summary>
    /// This project's override of the conformance review track's cycle cap (Decisions Log #63,
    /// task: review cycle caps become settable): present-with-null clears the override, so the
    /// node's own setting (or the compiled default) decides again — the same idiom
    /// <see cref="Tasks.Events.TaskRevised.EpicId"/> already uses for a clearable value. Task
    /// overrides this project value; this project value overrides the node.
    /// </summary>
    Optional<int?> MaxComplianceReviewCycles = default,
    /// <summary>This project's override of the adversarial review track's cycle cap; present-with-null clears it.</summary>
    Optional<int?> MaxAdversarialReviewCycles = default,
    /// <summary>This project's override of the mandatory final-full-pass round cap; present-with-null clears it.</summary>
    Optional<int?> MaxFinalFullPassRounds = default,
    /// <summary>
    /// This project's override of the task-lifetime review-cycle budget (cycles summed across
    /// every run and follow-up a task has had, immune to per-run resets); present-with-null
    /// clears it.
    /// </summary>
    Optional<int?> LifetimeReviewCycleBudget = default,
    Optional<BranchNameTemplate> BranchNameTemplate = default,
    /// <summary>
    /// This project's override of which pre-PR review stages a run gets (task: the review
    /// pipeline's stage composition becomes configuration recorded per run); present-with-null
    /// clears the override so the node decides again. A composition that removes a load-bearing
    /// guarantee is refused by <c>Handlers.ProjectDecider.ChangeSettings</c> unless
    /// <see cref="ReviewStageCompositionAcknowledged"/> says the consequence was accepted — see
    /// <c>Hall9k.Domain.Features.Run.ReviewStageCompositionValidation</c>.
    /// </summary>
    Optional<ReviewStageComposition?> ReviewStageComposition = default,
    /// <summary>
    /// Whether removing a load-bearing review guarantee was acknowledged at set time (the
    /// <c>TaskPublished.UntrackedAttested</c> attestation idiom); clamped to false by the decider
    /// on any change that never actually needed the acknowledgment, so the stream never asserts
    /// an unobserved fact.
    /// </summary>
    bool ReviewStageCompositionAcknowledged = false,
    /// <summary>
    /// Whether a pull request GitHub assigns to this install's own login, in this project's
    /// repo, automatically mints and starts a pr-review task, and at what speed (idea e5e98a33).
    /// Present at all is the whole point since Decisions Log #161: the default is
    /// <see cref="Project.AutoPrReviewSpeed.Normal"/>, so this field being recorded on any event
    /// in a project's stream is what makes that project's setting explicit — <c>Off</c> included,
    /// which is now an opt-out a human typed rather than the platform's own initial state.
    /// <see cref="Project.AutoPrReviewSetting"/> reads exactly that (the projection cannot: it
    /// stores a field's initialised default indistinguishably from a chosen one). Trailing and
    /// optional so every stream written before this feature existed replays byte-for-byte
    /// unchanged — and one written before the flip, carrying nothing here, correctly reads as a
    /// project that never chose.
    /// </summary>
    Optional<AutoPrReviewSpeed> AutoPrReview = default,
    /// <summary>
    /// Whether this change recorded a <c>--verify</c> gate that fails when run once against a
    /// clean checkout of the base branch anyway (<c>--accept-broken-gate</c>), the same
    /// acknowledged-override idiom <see cref="ReviewStageCompositionAcknowledged"/> already uses —
    /// clamped to false by <see cref="Handlers.ProjectDecider.ChangeSettings"/> itself on any
    /// change that carries no <c>VerifyCommands</c> at all, so the stream never asserts an
    /// unobserved acceptance regardless of what a caller passes (independent pre-PR review, cycle
    /// 1, conformance lens: this override used to leave no durable record at all; a later cycle's
    /// own conformance lens found the clamp itself lived only in the CLI caller, not here).
    /// </summary>
    bool AcceptedBrokenGate = false,
    /// <summary>
    /// This project's own run ceiling (Decisions Log #140), denominated in task runs to match the
    /// node's <c>DaemonOptions.MaxConcurrentTaskRuns</c> (#111): how many of this project's runs
    /// the dispatcher may hold live at once. Present-with-null clears the cap so the node ceiling
    /// alone decides again — the same idiom <see cref="MaxComplianceReviewCycles"/> uses — and 0
    /// is the deliberate pause (<see cref="ProjectRunCeiling"/> carries the semantics).
    /// <para>
    /// It replaces the retired, session-denominated <see cref="MaxParallelAgents"/> rather than
    /// converting it: that value was recorded and displayed only, never enforced by anything, so
    /// carrying its number into a setting that IS enforced would newly throttle a project on a
    /// number nobody chose under enforcement — the same reasoning that dropped the node's own
    /// retired <c>MaxConcurrentRuns</c> key out loud instead of binding it quietly (AGENTS.md:
    /// never guess at unobserved facts). Trailing and optional so every stream written before
    /// this setting existed replays byte-for-byte unchanged.
    /// </para>
    /// </summary>
    Optional<int?> MaxParallelTasks = default,
    /// <summary>
    /// Which tier this project's ready work competes in for a free dispatch slot (Decisions Log
    /// #141): <see cref="ProjectPriority.High"/> outranks the rotation while this project has
    /// eligible work and releases itself the moment its queue drains, and
    /// <see cref="ProjectPriority.Normal"/> — what present-with-null records, the
    /// <see cref="JiraProjectKey"/> clearing idiom — is the tier the rotation itself runs in.
    /// A tier is not a cap: it decides who receives the next free slot, never how many slots a
    /// project may hold (<see cref="MaxParallelTasks"/>) and never anything about a run already
    /// live. Trailing and optional so every stream written before this setting existed replays
    /// byte-for-byte unchanged.
    /// </summary>
    Optional<ProjectPriority> Priority = default,
    /// <summary>
    /// What has to be true on this install before a task linked to a Jira card, a GitHub issue, or a Linear issue
    /// may be claimed here (idea 64c75e43). <see cref="Project.ClaimGate.Off"/> is both the
    /// default and the explicit "don't" — the <see cref="Project.BacklogPolicy.None"/> idiom
    /// again — and reproduces the platform's pre-setting behaviour byte-for-byte. Trailing and
    /// optional so every stream written before this feature existed replays unchanged.
    /// </summary>
    Optional<ClaimGate> ClaimGate = default,
    /// <summary>
    /// Who answers a cooperative claim request for a task in this project (idea 202383dc, item 5,
    /// "a member can ask a holder for a task"). <see cref="Project.TakePolicy.Auto"/> is both the
    /// default and the platform's original behaviour byte-for-byte before this setting existed —
    /// the same <see cref="ClaimGate"/> idiom. Optional, and defaulted for the same reason every
    /// other setting here is (System.Text.Json binds by name, not by position), so every stream
    /// written before this feature existed still replays unchanged.
    /// </summary>
    Optional<TakePolicy> TakePolicy = default,
    /// <summary>
    /// How long a cooperative take request waits for an answer before <c>h9k task take</c>'s own
    /// display names <c>--force</c> as the way on (idea 202383dc, item 5). Present-with-null
    /// clears an override back to the platform default (30 minutes) — the same clearing idiom
    /// <see cref="MaxParallelTasks"/> uses. Optional, and defaulted for the same reason every other
    /// setting here is (System.Text.Json binds by name, not by position), so every stream written
    /// before this feature existed still replays unchanged.
    /// </summary>
    Optional<int?> TakeTimeoutMinutes = default,
    /// <summary>
    /// This project's launch text, one <see cref="LaunchText"/> per agent CLI (task: an operator
    /// starts a lean node or project orchestrator window) — the exact command line
    /// <c>h9k orchestrator project &lt;PROJECT&gt;</c> prints for a project window. Present replaces
    /// the whole list, the <see cref="ContextLinks"/> idiom: the CLI reads the current list, upserts
    /// the one entry a <c>launch-text set</c> or <c>measure</c> touched, and records the result.
    /// </summary>
    Optional<IReadOnlyList<LaunchText>> LaunchTexts = default,
    /// <summary>
    /// This project's orchestrator-window model override (task: an operator starts a lean node
    /// or project orchestrator window) — outranks <see cref="Model"/> for the project's
    /// <c>recipes/settings.json</c> alone, so the model dispatched agents run on and the model
    /// the operator's own window runs on can be raised or lowered independently. Present-with-null
    /// (Unknown) clears the override so <see cref="Model"/>, then the node's resolution, decides
    /// again — the same clearing idiom <see cref="Model"/> itself already uses.
    /// </summary>
    Optional<AgentModel> OrchestratorModel = default,
    /// <summary>
    /// Whether true closeout closes this project's tasks' linked GitHub issues, and when (task: a
    /// task's linked GitHub issue is closed at true closeout under a configurable rule).
    /// <see cref="Project.CloseLinkedIssueRule.WhenAllTasksClose"/> is what a new project starts
    /// with, and present-with-null restores it — the same clearing idiom
    /// <see cref="Priority"/> uses for <see cref="ProjectPriority.Normal"/>. Trailing and optional
    /// so every stream written before this feature existed replays unchanged.
    /// </summary>
    Optional<CloseLinkedIssueRule> CloseLinkedIssue = default,
    /// <summary>
    /// A label list that forces <see cref="Project.CloseLinkedIssueRule.Never"/> for an issue
    /// carrying any of them at closeout time — an epic, a PRD, an ADR — regardless of this
    /// project's own default; a task's explicit override still wins over the label. Empty is both
    /// the default and the explicit "no labels force never"; present-with-empty clears a
    /// previously recorded list, the same idiom <see cref="VerifyCommands"/> and
    /// <see cref="ContextLinks"/> already use for "replace the whole list."
    /// </summary>
    Optional<IReadOnlyList<string>> NeverCloseLabels = default,
    /// <summary>
    /// How prose an agent composes for people has to read on this project (task: every piece of
    /// prose the daemon posts to GitHub under the owner's login obeys the project's writing
    /// conventions). <see cref="Project.WritingConventions.Default"/> is both the untouched
    /// default and what present-with-blank restores, the same clearing idiom
    /// <see cref="BranchNameTemplate"/> uses, and <see cref="Project.WritingConventions"/> carries
    /// the origin incident. Trailing and optional so every stream written before this setting
    /// existed replays byte-for-byte unchanged.
    /// </summary>
    Optional<WritingConventions> WritingConventions = default,
    /// <summary>
    /// Which tracker becomes a task's primary reference by default when <c>h9k task add</c> adopts
    /// both a GitHub issue and a Jira card (task: a task may link to both a GitHub issue and a
    /// Jira card). <see cref="WorkItemProvider.Unknown"/> is both the default and the explicit "no
    /// default" — the <see cref="BacklogPolicy"/> clearing idiom — and a task adopting both then
    /// needs its own <c>--primary-tracker</c> to say which wins. Trailing and optional so every
    /// stream written before this setting existed replays byte-for-byte unchanged.
    /// </summary>
    Optional<WorkItemProvider> PrimaryTracker = default,
    /// <summary>
    /// How much of this project's own event history the orchestrator feed hands a window
    /// (idea 89471598, piece 2). <see cref="Orchestrator.OrchestratorFeedLevel.Transitions"/> is
    /// both the default and an explicit choice, the <see cref="Project.ClaimGate.Off"/> idiom:
    /// nothing behaves differently for a project that never chose, so the platform has no use for
    /// telling the two apart. Node-scoped like every other field on this event — a feed level is
    /// this operator's own reading preference on this machine, never a team decision.
    /// Trailing and optional so every stream written before this setting existed replays
    /// byte-for-byte unchanged.
    /// </summary>
    Optional<OrchestratorFeedLevel> OrchestratorFeed = default,
    /// <summary>
    /// This project's own ceiling on the feed courier's batching wait (idea 89471598, piece 3,
    /// Brian's ruling 2026-09-19: sixty seconds by default, configurable per project): the
    /// longest a courier for this project ever waits since the last one before dispatching again,
    /// however busy the feed gets — the quieter the feed, the shorter the actual wait, down to
    /// immediate, but this number is the ceiling that ramp climbs toward.
    /// Present-with-null clears the override back to the platform default — the same idiom
    /// <see cref="TakeTimeoutMinutes"/> uses for its own timeout. A team's own reading cadence
    /// preference, node-scoped like <see cref="OrchestratorFeed"/> beside it, never a team
    /// decision: an operator's own terminal is what a courier interrupts.
    /// </summary>
    Optional<int?> CourierMaxWaitSeconds = default,
    /// <summary>
    /// Whether the designer persona's review may stand this project's product up and drive it
    /// through browser automation, or reads the diff and the design files alone (idea b9b09779,
    /// piece 3). Default on, which is why <see cref="Project.ReviewDriveSetting"/> rather than
    /// the projection is what resolves the effective value: a projection cannot tell a recorded
    /// "off" from the field's own initialised state, the same reason <see cref="AutoPrReview"/>
    /// has a resolver of its own (Decisions Log #161). Trailing and optional so every stream
    /// written before this setting existed replays byte-for-byte unchanged, and reads as a
    /// project that never chose.
    /// <para>
    /// The QA persona's own <see cref="QaReviewDrive"/> sits beside this one as its own field
    /// with its own default, off; there is deliberately no single field keyed by persona, since a
    /// reader of one persona's setting must never have to parse another's out of the same value.
    /// </para>
    /// </summary>
    Optional<bool> DesignReviewDrive = default,
    /// <summary>
    /// Whether a QA-persona review of a pull request in this project may launch the running
    /// product and drive it through browser automation (idea b9b09779, piece 2). Off is the
    /// default and what nothing-recorded resolves to, so a project that never chose gets a QA
    /// review that reads the diff and runs the end-to-end suite and never starts the
    /// application. <see cref="Project.ReviewDriveSetting"/> is the resolution every reader goes
    /// through, for the reason <see cref="AutoPrReview"/> states: the projection cannot tell a
    /// recorded value apart from a field's own initialised default — and the designer's
    /// <see cref="DesignReviewDrive"/> beside it has the same shape and the opposite default,
    /// which is where that distinction stops being cosmetic. Trailing and optional so every
    /// stream written before this setting existed replays byte-for-byte unchanged.
    /// </summary>
    Optional<bool> QaReviewDrive = default,
    /// <summary>
    /// This project's own additions to the compiled non-executable-path rule set (task: a
    /// delivered diff that touches no buildable or testable source skips the build and test
    /// gates), set by <c>h9k project set --non-executable-path &lt;glob&gt;</c>. Present replaces
    /// the whole list of additions, the <see cref="VerifyCommands"/>/<see cref="ContextLinks"/>
    /// idiom — present-with-empty is how the CLI's own 'default' sentinel clears every addition
    /// back to just <see cref="Project.NonExecutablePathDefaults"/>'s own compiled rules, which
    /// this list is always layered on top of and never replaces; a leading '!' is refused here,
    /// since exclusion syntax stays reserved for that compiled set (<c>ProjectDecider</c> is the
    /// one place that enforces it). Trailing and optional so every stream written before this
    /// setting existed replays byte-for-byte unchanged.
    /// </summary>
    Optional<IReadOnlyList<string>> NonExecutablePaths = default,
    /// <summary>
    /// This project's reasoning effort, stored beside <see cref="Model"/> because it is the same kind
    /// of fact: node-scoped, so it is local to the node that set it and never replicates. It outranks
    /// the node's per-role and node-wide values and is outranked only by a task's own. Absent leaves it
    /// alone; present with <see cref="AgentEffort.Unknown"/> clears it.
    /// </summary>
    Optional<AgentEffort> Effort = default,
    /// <summary>
    /// This project's orchestrator-window effort override (task: the orchestrator window's effort
    /// becomes a rendered project and node setting) — outranks <see cref="Effort"/> for the
    /// project's <c>recipes/settings.json</c> alone, the same independence
    /// <see cref="OrchestratorModel"/> has from <see cref="Model"/>. Unlike <see cref="Model"/>'s
    /// own orchestrator override, there is no legacy "fall through to the project's dispatch value"
    /// step here: this window setting has no history predating it to preserve, so its chain is
    /// this override, then the node's own <c>--orchestrator-effort</c>, then the model's default.
    /// Present-with-null (Unknown) clears the override, the same clearing idiom <see cref="Effort"/>
    /// itself already uses. Node-scoped like <see cref="Effort"/>: it never replicates to a
    /// teammate's node.
    /// </summary>
    Optional<AgentEffort> OrchestratorEffort = default,
    /// <summary>
    /// This project's own override of the auto-pr-review membership gate (security review idea
    /// 6be68ee2, finding 1), set by <c>h9k project set --review-requires-membership on|off|default</c>.
    /// Present-with-<see cref="ReviewMembershipPolicy.Unknown"/> is how <c>default</c> clears a
    /// previous choice back to the daemon's own fresh <c>gh repo view --json isPrivate</c> read for
    /// this project, exactly as <see cref="ReviewRerequestPolicy.Unknown"/> already clears that
    /// setting. Node-scoped, not team-scoped, unlike <see cref="ReviewRerequest"/>: this override
    /// is this node's own convenience and does not replicate to a teammate's node, since the
    /// visibility-computed default it falls back to is already fleet-consistent on its own. Trailing
    /// and optional so every stream written before this setting existed replays byte-for-byte
    /// unchanged.
    /// </summary>
    Optional<ReviewMembershipPolicy> ReviewRequiresMembership = default,
    /// <summary>
    /// Whether the Security persona's own review (idea 6be68ee2, phase two) is appended to every
    /// pr-review's persona plan for this project, whatever the assignee declared. Default on,
    /// unlike <see cref="DesignReviewDrive"/> and <see cref="QaReviewDrive"/>: this is not a "may
    /// this persona drive the product" question — Security never drives — it is whether the
    /// persona runs at all, so <see cref="Project.SecurityReviewSetting"/> rather than the
    /// projection resolves the effective value, the same reason <see cref="AutoPrReview"/> has a
    /// resolver of its own (Decisions Log #161). Trailing and optional so every stream written
    /// before this setting existed replays byte-for-byte unchanged, and reads as a project that
    /// never chose.
    /// </summary>
    Optional<bool> SecurityReview = default,
    /// <summary>
    /// Whether the pre-approved merge gate may trust an empty check rollup as "this project has
    /// no CI" once the checks-registration settle window elapses (security review idea 6be68ee2,
    /// daemon-consumers finding A). <see cref="Project.CiPolicy.Required"/> is both the default
    /// and the explicit "this project has CI" — the <see cref="ClaimGate"/> clearing idiom.
    /// Team-scoped alongside <see cref="ClaimGate"/> (see <see cref="ProjectTeamSettingsChanged.CiPolicy"/>):
    /// every node closing out this project's pre-approved tasks has to read the same declaration.
    /// Trailing and optional so every stream written before this setting existed replays
    /// byte-for-byte unchanged.
    /// </summary>
    Optional<CiPolicy> CiPolicy = default,
    /// <summary>
    /// The solution this project belongs to (a team field: every node holding any member of the
    /// solution reads the same name, state, close reason, and member list from it). Present with a
    /// value rewrites the whole record, the <see cref="ContextLinks"/> idiom; present with null
    /// clears it, which is how <c>h9k solution unlink</c> takes a project out. A project belongs to
    /// at most one open solution, enforced in <see cref="Handlers.ProjectDecider.ChangeSettings"/>.
    /// Trailing and optional so every stream written before this setting existed replays
    /// byte-for-byte unchanged.
    /// </summary>
    Optional<SolutionMembership?> Solution = default,
    /// <summary>
    /// The Linear team bound to this project, and, once bound, the fact that Linear is
    /// this project's one tracker (see <see cref="Project.ProjectTracker"/>). A team field beside
    /// <see cref="JiraProjectKey"/>, which it mirrors: every node of the project reads the same
    /// binding. Present-with-<see cref="LinearTeamKey.None"/> clears it. Trailing and optional so
    /// every stream written before this setting existed replays byte-for-byte unchanged.
    /// </summary>
    Optional<LinearTeamKey> LinearTeam = default,
    /// <summary>
    /// Whether <c>h9k task publish</c> on this project refuses a draft with no usable challenge verdict on
    /// record unless a person states why (<c>--skip-challenge</c>). Absent means the project recorded no
    /// value, which reads on (<see cref="Project.ChallengeRequirement"/>), so a project registered before this
    /// setting existed is covered by the default rather than by a migration. Trailing and optional so every
    /// stream written before it replays byte-for-byte unchanged. A node setting like the rest of this
    /// event's untagged fields: it is not mirrored into <see cref="ProjectTeamSettingsChanged"/>.
    /// </summary>
    Optional<bool> RequireChallenge = default,
    /// <summary>
    /// Whether this project's tasks take the feedback step: held at the moment they would be released until the daemon has
    /// checked the notes their blockers left against them (<see cref="Tasks.Feedback.FeedbackStepOutcome"/>). Off when nothing
    /// is recorded, and a task's own override outranks it either way. A team field, mirrored on
    /// <see cref="ProjectTeamSettingsChanged.TakesFeedbackStep"/>, because the dependency sweep runs on every node and each must
    /// decide the hold the same way. Trailing and optional so every stream written before it replays unchanged.
    /// </summary>
    Optional<bool> TakesFeedbackStep = default,
    /// <summary>
    /// The claude-code connection every claude process Hall9k starts for this project runs under on this
    /// node; present-with-null clears it back to the default login (<c>h9k project set --claude-code-account
    /// default</c>). A node field and never a team one: the connection names a directory on this machine
    /// alone, so <see cref="ProjectTeamSettingsChanged.From"/> never carries it. Trailing and optional so every
    /// stream written before it replays unchanged.
    /// </summary>
    Optional<Guid?> ClaudeCodeConnectionId = default,
    /// <summary>
    /// How the daemon's pre-approved merge lands this project's pull requests (<see cref="Project.MergeMethod"/>).
    /// A team field, mirrored on <see cref="ProjectTeamSettingsChanged.MergeMethod"/>, because every node
    /// closing out this project's pre-approved tasks has to merge them the same way. Absent reads as
    /// <see cref="Project.MergeMethod.Rebase"/>. Trailing and optional so every stream written before it
    /// replays unchanged.
    /// </summary>
    Optional<MergeMethod> MergeMethod = default,
    /// <summary>
    /// Whether this node mints auto pr-review tasks and dispatches mention follow-up laps for this project,
    /// set by <c>h9k project set --auto-pr-review-here on|off</c>. A node field and never a team one: it is
    /// not mirrored into <see cref="ProjectTeamSettingsChanged"/>, so it never replicates, and a peer node of
    /// the same fleet resolves its own. Absent reads on. The team <see cref="AutoPrReview"/> speed still
    /// governs every node; this only takes this node out (<see cref="Project.AutoPrReviewSetting"/>).
    /// Trailing and optional so every stream written before it replays unchanged.
    /// </summary>
    Optional<bool> AutoPrReviewHere = default);
