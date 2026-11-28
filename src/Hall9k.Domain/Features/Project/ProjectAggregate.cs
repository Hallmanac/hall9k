using Hall9k.Domain.Features.Orchestrator;
using Hall9k.Domain.Features.Project.Events;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Shared.ValueObjects;

namespace Hall9k.Domain.Features.Project;

public sealed class ProjectAggregate
{
    /// <summary>
    /// What an untouched project's <see cref="CourierMaxWaitSeconds"/> reads as (idea 89471598,
    /// piece 3, Brian's ruling 2026-09-19): sixty seconds, the ceiling the courier's own batching
    /// wait ramps toward the busier the feed gets. Public so the daemon's own courier sweep, the
    /// projection, and <c>h9k project set</c>'s own description all read the identical number.
    /// </summary>
    public const int DefaultCourierMaxWaitSeconds = 60;

    public Guid Id { get; private set; }
    public Guid OwnerId { get; private set; }
    public Guid ConnectionId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string RepositoryPath { get; private set; } = string.Empty;
    public Uri? RepositoryUrl { get; private set; }
    public string BaseBranch { get; private set; } = string.Empty;
    public bool SkipPermissions { get; private set; }
    /// <summary>
    /// The retired session-denominated per-project ceiling (Decisions Log #140), replayed off
    /// streams that recorded one so <c>h9k project show</c>/<c>h9k project set</c> can name the
    /// retirement to whoever set it. Nothing appends it any more and nothing enforces it;
    /// <see cref="MaxParallelTasks"/> is the setting the dispatcher reads.
    /// <see cref="LegacyMaxParallelAgentsDefault"/> is what an untouched project reads, and the
    /// one value a recorded setting is indistinguishable from.
    /// </summary>
    public int MaxParallelAgents { get; private set; } = LegacyMaxParallelAgentsDefault;
    /// <summary>
    /// This project's own run ceiling in task runs (Decisions Log #140): how many of its runs the
    /// dispatcher may hold live at once. Null is uncapped — the node ceiling alone decides, the
    /// behaviour every project had before this setting existed — and 0 is the deliberate pause.
    /// <see cref="ProjectRunCeiling"/> owns what those values mean.
    /// </summary>
    public int? MaxParallelTasks { get; private set; }

    /// <summary>
    /// Which tier this project's ready work competes in for a free dispatch slot (Decisions Log
    /// #141). <see cref="ProjectPriority.Normal"/> on every project that never set one — the tier
    /// the whole rotation runs in by default — and <see cref="ProjectPriority"/> owns what a higher
    /// tier means and why it releases itself.
    /// </summary>
    public ProjectPriority Priority { get; private set; } = ProjectPriority.Normal;

    /// <summary>
    /// What <see cref="MaxParallelAgents"/> reads on a project that never recorded one. A
    /// recorded 3 is indistinguishable from this default — deliberately not worked around,
    /// because retiring a 3 and retiring an absence come to the same enforced behaviour
    /// (uncapped), so the notice that would tell them apart has nothing to add.
    /// </summary>
    public const int LegacyMaxParallelAgentsDefault = 3;
    public CommitStyle CommitStyle { get; private set; } = CommitStyle.Unknown;
    /// <summary>The project's model default; Unknown defers to the platform chain (Decisions Log #33).</summary>
    public AgentModel Model { get; private set; } = AgentModel.Unknown;
    /// <summary>The project's reasoning effort override; Unknown defers to the node's per-role and node-wide levels, then the model's own default.</summary>
    public AgentEffort Effort { get; private set; } = AgentEffort.Unknown;
    /// <summary>
    /// This project's orchestrator-window override (task: an operator starts a lean node or
    /// project orchestrator window) — outranks <see cref="Model"/> for the project's
    /// <c>recipes/settings.json</c> alone. Unknown defers to <see cref="Model"/>, then the node's
    /// resolution.
    /// </summary>
    public AgentModel OrchestratorModel { get; private set; } = AgentModel.Unknown;
    /// <summary>
    /// This project's orchestrator-window effort override (task: the orchestrator window's effort
    /// becomes a rendered project and node setting) — outranks <see cref="Effort"/> for the
    /// project's <c>recipes/settings.json</c> alone. Unknown defers to the node's own
    /// <c>--orchestrator-effort</c>, then the model's own default.
    /// </summary>
    public AgentEffort OrchestratorEffort { get; private set; } = AgentEffort.Unknown;
    /// <summary>The claude-code connection this project's spawns run under on this node; null is the default login.</summary>
    public Guid? ClaudeCodeConnectionId { get; private set; }
    /// <summary>
    /// Whether closeout asks this project's reviewers for another pass after a fix follow-up
    /// pushed (Decisions Log #62). Outranks the owner's preference; Unknown defers to it.
    /// </summary>
    public ReviewRerequestPolicy ReviewRerequest { get; private set; } = ReviewRerequestPolicy.Unknown;
    /// <summary>The Jira board this project's cards live on; None when nothing is bound (backlog 18).</summary>
    public JiraProjectKey JiraProjectKey { get; private set; } = JiraProjectKey.None;

    /// <summary>The Linear team bound to this project; when set, Linear is its one tracker (<see cref="ProjectTracker"/>).</summary>
    public LinearTeamKey LinearTeam { get; private set; } = LinearTeamKey.None;

    /// <summary>
    /// Whether a Linear team was ever bound to this project, even if it has since been cleared. It is what
    /// lets the first binding set the branch convention once, so an operator's later undo stays undone
    /// through a clear and a rebind.
    /// </summary>
    public bool LinearTeamEverBound { get; private set; }

    /// <summary>
    /// Where this project lives on disk (backlog 47): the directory holding the generated
    /// AGENTS.md, repo/, ideas/, tasks/ and skills/. None for a project registered before homes
    /// existed, or one whose home has not been created on this machine — h9k project init is
    /// what ends that state.
    /// </summary>
    public ProjectHome HomeDirectory { get; private set; } = ProjectHome.None;
    /// <summary>Where a published task's work becomes visible outside Hall9k; None is the platform's original behavior.</summary>
    public BacklogPolicy BacklogPolicy { get; private set; } = BacklogPolicy.None;
    /// <summary>
    /// Which tracker becomes a task's primary reference by default when <c>h9k task add</c> is
    /// handed both a GitHub issue and a Jira card to adopt (task: a task may link to both a GitHub
    /// issue and a Jira card): the primary keeps the claim gate, the branch key, publish, closeout
    /// close, and every tracker write, and the other becomes the secondary — shown and linked only.
    /// Unknown, the platform's original behavior, means no default is set; a task adopting both
    /// then needs its own <c>--primary-tracker</c> to say which wins.
    /// </summary>
    public WorkItemProvider PrimaryTracker { get; private set; } = WorkItemProvider.Unknown;
    /// <summary>Free-text routing guidance handed verbatim to the Jira agent; a label list for github-issues.</summary>
    public string? BacklogRoutingGuidance { get; private set; }
    /// <summary>This project's override of the conformance review track's cycle cap; null defers to the node (Decisions Log #63).</summary>
    public int? MaxComplianceReviewCycles { get; private set; }
    /// <summary>This project's override of the adversarial review track's cycle cap; null defers to the node.</summary>
    public int? MaxAdversarialReviewCycles { get; private set; }
    /// <summary>This project's override of the mandatory final-full-pass round cap; null defers to the node.</summary>
    public int? MaxFinalFullPassRounds { get; private set; }
    /// <summary>This project's override of the task-lifetime review-cycle budget; null defers to the node.</summary>
    public int? LifetimeReviewCycleBudget { get; private set; }
    /// <summary>
    /// This project's override of which pre-PR review stages a run gets (task: the review
    /// pipeline's stage composition becomes configuration recorded per run); null defers to the
    /// node. Task overrides this project value; this project value overrides the node.
    /// </summary>
    public ReviewStageComposition? ReviewStageComposition { get; private set; }
    /// <summary>
    /// The name this project's task branches are cut under; the default renders exactly the
    /// <c>task/&lt;shortid&gt;-&lt;slug&gt;</c> name the platform cut before templates existed.
    /// </summary>
    public BranchNameTemplate BranchNameTemplate { get; private set; } = BranchNameTemplate.Default;
    /// <summary>
    /// The last auto-pr-review speed this project's stream recorded (idea e5e98a33). Off here is
    /// the replay of a stream that recorded nothing as much as one that recorded an opt-out, so
    /// this is not the effective setting: <see cref="AutoPrReviewSetting"/> resolves that, and
    /// Decisions Log #161 says why the difference matters.
    /// </summary>
    public AutoPrReviewSpeed AutoPrReview { get; private set; } = AutoPrReviewSpeed.Off;
    /// <summary>
    /// The last design-review-drive choice this project's stream recorded (idea b9b09779, piece
    /// 3) — not the effective setting, on the same terms <see cref="AutoPrReview"/> above states:
    /// <see cref="ReviewDriveSetting"/> resolves that, and it is the only thing that can tell a
    /// recorded choice from a replay that recorded nothing.
    /// </summary>
    public bool DesignReviewDrive { get; private set; } = ReviewDriveSetting.DefaultFor(ReviewPersona.Designer);
    /// <summary>
    /// The last qa-review-drive choice this project's stream recorded (idea b9b09779, piece 2),
    /// never the effective setting — <see cref="DesignReviewDrive"/> above states the terms, and
    /// they are the same ones here.
    /// </summary>
    public bool QaReviewDrive { get; private set; } = ReviewDriveSetting.DefaultFor(ReviewPersona.Qa);
    /// <summary>
    /// The last security-review choice this project's stream recorded (idea 6be68ee2, phase two),
    /// never the effective setting — <see cref="AutoPrReview"/> above states the terms, and
    /// <see cref="SecurityReviewSetting"/> resolves the effective on/off, default on.
    /// </summary>
    public bool SecurityReview { get; private set; } = SecurityReviewSetting.Default;

    /// <summary>The challenge requirement the stream last recorded, or null when none was, which reads on (<see cref="ChallengeRequirement"/>).</summary>
    public bool? RequireChallengeRecorded { get; private set; }

    /// <summary>Whether this project's tasks take the feedback step; off until a person turns it on. See <see cref="Events.ProjectSettingsChanged.TakesFeedbackStep"/>.</summary>
    public bool TakesFeedbackStep { get; private set; }
    /// <summary>
    /// What has to be true on this install before a task linked to a Jira card, a GitHub issue, or a Linear issue
    /// may be claimed here (idea 64c75e43); Off is the platform's original behavior.
    /// </summary>
    public ClaimGate ClaimGate { get; private set; } = ClaimGate.Off;

    /// <summary>
    /// Whether the pre-approved merge gate may trust an empty check rollup as "this project has
    /// no CI" (security review idea 6be68ee2, daemon-consumers finding A); Required is the
    /// platform's default — see <see cref="Events.ProjectSettingsChanged.CiPolicy"/>'s own doc.
    /// </summary>
    public CiPolicy CiPolicy { get; private set; } = CiPolicy.Required;

    /// <summary>
    /// How the daemon's pre-approved merge lands this project's pull requests; Rebase until a
    /// person records otherwise. See <see cref="Events.ProjectSettingsChanged.MergeMethod"/>.
    /// </summary>
    public MergeMethod MergeMethod { get; private set; } = MergeMethod.Rebase;

    /// <summary>
    /// How much of this project's own history the orchestrator feed hands a window (idea
    /// 89471598, piece 2) — see <see cref="Events.ProjectSettingsChanged.OrchestratorFeed"/>'s
    /// own doc.
    /// </summary>
    public OrchestratorFeedLevel OrchestratorFeed { get; private set; } = OrchestratorFeedLevel.Default;

    /// <summary>
    /// This project's own ceiling on the feed courier's batching wait, in seconds; null defers to
    /// the platform default (idea 89471598, piece 3, sixty seconds). See
    /// <see cref="Events.ProjectSettingsChanged.CourierMaxWaitSeconds"/>'s own doc.
    /// </summary>
    public int? CourierMaxWaitSeconds { get; private set; }

    /// <summary>Who answers a cooperative claim request (idea 202383dc, item 5) — see <see cref="Events.ProjectSettingsChanged.TakePolicy"/>'s own doc.</summary>
    public TakePolicy TakePolicy { get; private set; } = TakePolicy.Auto;

    /// <summary>Override of how long a cooperative take request waits for an answer, in minutes; null defers to the platform default (30). See <see cref="Events.ProjectSettingsChanged.TakeTimeoutMinutes"/>'s own doc.</summary>
    public int? TakeTimeoutMinutes { get; private set; }
    /// <summary>
    /// Whether true closeout closes this project's tasks' linked GitHub issues, and when (task: a
    /// task's linked GitHub issue is closed at true closeout under a configurable rule);
    /// <see cref="CloseLinkedIssueRule.WhenAllTasksClose"/> is what a new project starts with.
    /// </summary>
    public CloseLinkedIssueRule CloseLinkedIssue { get; private set; } = CloseLinkedIssueRule.WhenAllTasksClose;
    /// <summary>
    /// How prose an agent composes for people has to read on this project; the platform default
    /// until an operator states their own (<see cref="Project.WritingConventions"/>).
    /// </summary>
    public WritingConventions WritingConventions { get; private set; } = WritingConventions.Default;
    /// <summary>
    /// This install's own local mirror of the project's ledger-derived key (idea 202383dc, M2,
    /// Brian's ruling 2026-09-17) — null until <see cref="ProjectKeyAssigned"/> lands, which never
    /// happens until <c>h9k project join</c> or <c>h9k project assign-key</c> can actually read one
    /// back from the ledger.
    /// </summary>
    public string? ProjectKey { get; private set; }
    public DateTimeOffset RegisteredAt { get; private set; }
    /// <summary>
    /// Whether this project is archived on this install (task: a project can be archived, listed
    /// as archived, reactivated, and renamed). Archiving is reversible and per-install — it never
    /// touches the home directory on disk, never deletes anything, and says nothing about whether
    /// the same repository is registered on another node.
    /// </summary>
    public bool IsArchived { get; private set; }
    /// <summary>When this project was archived; null while it never has been or after reactivation clears it.</summary>
    public DateTimeOffset? ArchivedAt { get; private set; }
    /// <summary>Why this project was archived; left unknown when omitted, never inferred (the same discipline TaskAbandoned's own Reason follows).</summary>
    public string? ArchivedReason { get; private set; }
    /// <summary>
    /// When a scheduled purge (task: an archived project can be purged) will fire; null while
    /// none is pending or after <see cref="ProjectPurgeCancelled"/> clears it. A daemon sweep
    /// checks this deadline each tick and on start, and it is what makes the schedule durable —
    /// nothing else on this project survives a purge that actually fires.
    /// </summary>
    public DateTimeOffset? PurgeAt { get; private set; }

    /// <summary>This install's own last-observed GitHub role on the repository; Unknown while never observed (idea 202383dc, A2b).</summary>
    public GitHubRepositoryRole GitHubOwnRole { get; private set; } = GitHubRepositoryRole.Unknown;
    /// <summary>The account <see cref="GitHubOwnRole"/> was observed for.</summary>
    public long? GitHubOwnAccountId { get; private set; }
    /// <summary>The login <see cref="GitHubOwnAccountId"/> was observed under.</summary>
    public string? GitHubOwnLogin { get; private set; }
    /// <summary>When the own-role observation above was last made; null while never observed.</summary>
    public DateTimeOffset? GitHubOwnRoleObservedAt { get; private set; }

    private IReadOnlyList<GitHubCollaboratorRole> _gitHubCollaborators = [];
    /// <summary>The repository's collaborator list as last observed, or empty while never observed or never readable.</summary>
    public IReadOnlyList<GitHubCollaboratorRole> GitHubCollaborators => _gitHubCollaborators;
    /// <summary>When <see cref="GitHubCollaborators"/> was last observed; null while never observed.</summary>
    public DateTimeOffset? GitHubCollaboratorsObservedAt { get; private set; }

    private readonly List<VerifyCommand> _verifyCommands = [];
    public IReadOnlyList<VerifyCommand> VerifyCommands => _verifyCommands;

    private readonly List<ContextLink> _contextLinks = [];
    public IReadOnlyList<ContextLink> ContextLinks => _contextLinks;

    /// <summary>The solution this project belongs to, or null while it belongs to none; see <see cref="SolutionMembership"/>.</summary>
    public SolutionMembership? Solution { get; private set; }

    /// <summary>The <c>ChangedAt</c> of the change that last wrote <see cref="Solution"/>, so a catch-up delivery that sits out of order never overwrites a newer record (the same last-writer-by-stamp gate <c>ProjectDetails.TryStampTeamSetting</c> applies).</summary>
    private DateTimeOffset? _solutionStamp;

    private readonly List<LaunchText> _launchTexts = [];
    public IReadOnlyList<LaunchText> LaunchTexts => _launchTexts;

    private readonly List<string> _neverCloseLabels = [];
    /// <summary>A label list that forces <see cref="CloseLinkedIssueRule.Never"/> for an issue carrying any of them at closeout time.</summary>
    public IReadOnlyList<string> NeverCloseLabels => _neverCloseLabels;

    private readonly List<string> _nonExecutablePaths = [];
    /// <summary>This project's own additions to <see cref="Project.NonExecutablePathDefaults"/>'s compiled rules — see <see cref="Events.ProjectSettingsChanged.NonExecutablePaths"/>'s own doc.</summary>
    public IReadOnlyList<string> NonExecutablePaths => _nonExecutablePaths;

    public void Apply(ProjectRegistered @event)
    {
        Id = @event.Id;
        OwnerId = @event.OwnerId;
        ConnectionId = @event.ConnectionId;
        Name = @event.Name;
        RepositoryPath = @event.RepositoryPath;
        RepositoryUrl = @event.RepositoryUrl;
        BaseBranch = @event.BaseBranch;
        HomeDirectory = @event.HomeDirectory ?? ProjectHome.None;
        SkipPermissions = @event.SkipPermissions;
        RegisteredAt = @event.RegisteredAt;
    }

    public void Apply(ProjectSettingsChanged @event)
    {
        if (@event.VerifyCommands.HasValue)
        {
            _verifyCommands.Clear();
            _verifyCommands.AddRange(@event.VerifyCommands.Value ?? []);
        }

        if (@event.SkipPermissions.HasValue)
        {
            SkipPermissions = @event.SkipPermissions.Value;
        }

        if (@event.MaxParallelAgents.HasValue)
        {
            MaxParallelAgents = @event.MaxParallelAgents.Value;
        }

        if (@event.MaxParallelTasks.HasValue)
        {
            MaxParallelTasks = @event.MaxParallelTasks.Value;
        }

        if (@event.Solution.HasValue && (_solutionStamp is not { } applied || @event.ChangedAt >= applied))
        {
            Solution = @event.Solution.Value;
            _solutionStamp = @event.ChangedAt;
        }

        if (@event.ContextLinks.HasValue)
        {
            _contextLinks.Clear();
            _contextLinks.AddRange(@event.ContextLinks.Value ?? []);
        }

        if (@event.CommitStyle.HasValue)
        {
            CommitStyle = @event.CommitStyle.Value ?? CommitStyle.Unknown;
        }

        if (@event.Model.HasValue)
        {
            Model = @event.Model.Value ?? AgentModel.Unknown;
        }

        if (@event.Effort.HasValue)
        {
            Effort = @event.Effort.Value ?? AgentEffort.Unknown;
        }

        if (@event.OrchestratorModel.HasValue)
        {
            OrchestratorModel = @event.OrchestratorModel.Value ?? AgentModel.Unknown;
        }

        if (@event.OrchestratorEffort.HasValue)
        {
            OrchestratorEffort = @event.OrchestratorEffort.Value ?? AgentEffort.Unknown;
        }

        if (@event.ClaudeCodeConnectionId.HasValue)
        {
            ClaudeCodeConnectionId = @event.ClaudeCodeConnectionId.Value;
        }

        if (@event.ReviewRerequest.HasValue)
        {
            ReviewRerequest = @event.ReviewRerequest.Value ?? ReviewRerequestPolicy.Unknown;
        }

        if (@event.JiraProjectKey.HasValue)
        {
            JiraProjectKey = @event.JiraProjectKey.Value ?? JiraProjectKey.None;
        }

        if (@event.LinearTeam.HasValue)
        {
            LinearTeam = @event.LinearTeam.Value ?? LinearTeamKey.None;
            LinearTeamEverBound |= LinearTeam.HasValue;
        }

        if (@event.RequireChallenge.HasValue)
        {
            RequireChallengeRecorded = @event.RequireChallenge.Value;
        }

        if (@event.HomeDirectory.HasValue)
        {
            HomeDirectory = @event.HomeDirectory.Value ?? ProjectHome.None;
        }

        if (@event.RepositoryPath.HasValue && @event.RepositoryPath.Value.IsNotBlank())
        {
            RepositoryPath = @event.RepositoryPath.Value;
        }

        if (@event.BacklogPolicy.HasValue)
        {
            BacklogPolicy = @event.BacklogPolicy.Value ?? BacklogPolicy.None;
        }

        if (@event.PrimaryTracker.HasValue)
        {
            PrimaryTracker = @event.PrimaryTracker.Value ?? WorkItemProvider.Unknown;
        }

        if (@event.BacklogRoutingGuidance.HasValue)
        {
            BacklogRoutingGuidance = @event.BacklogRoutingGuidance.Value.IsBlank() ? null : @event.BacklogRoutingGuidance.Value;
        }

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

        if (@event.BranchNameTemplate.HasValue)
        {
            BranchNameTemplate = @event.BranchNameTemplate.Value ?? BranchNameTemplate.Default;
        }

        if (@event.ReviewStageComposition.HasValue)
        {
            ReviewStageComposition = @event.ReviewStageComposition.Value;
        }

        if (@event.AutoPrReview.HasValue)
        {
            AutoPrReview = @event.AutoPrReview.Value ?? AutoPrReviewSpeed.Off;
        }

        if (@event.DesignReviewDrive.HasValue)
        {
            DesignReviewDrive = @event.DesignReviewDrive.Value;
        }

        if (@event.QaReviewDrive.HasValue)
        {
            QaReviewDrive = @event.QaReviewDrive.Value;
        }

        if (@event.SecurityReview.HasValue)
        {
            SecurityReview = @event.SecurityReview.Value;
        }

        if (@event.Priority.HasValue)
        {
            Priority = @event.Priority.Value ?? ProjectPriority.Normal;
        }

        if (@event.ClaimGate.HasValue)
        {
            ClaimGate = @event.ClaimGate.Value ?? ClaimGate.Off;
        }

        if (@event.CiPolicy.HasValue)
        {
            CiPolicy = @event.CiPolicy.Value ?? CiPolicy.Required;
        }

        if (@event.MergeMethod.HasValue)
        {
            MergeMethod = MergeMethod.Resolve(@event.MergeMethod.Value);
        }

        if (@event.TakesFeedbackStep.HasValue)
        {
            TakesFeedbackStep = @event.TakesFeedbackStep.Value;
        }

        // Only here, never on ProjectTeamSettingsChanged: an orchestrator feed level is this
        // operator's own reading preference on this machine, so it stays on the node-scoped
        // event exactly as the models and the local paths beside it do.
        if (@event.OrchestratorFeed.HasValue)
        {
            OrchestratorFeed = @event.OrchestratorFeed.Value ?? OrchestratorFeedLevel.Default;
        }

        // The identical "this operator's own reading preference on this machine" reasoning as
        // OrchestratorFeed just above: never on ProjectTeamSettingsChanged.
        if (@event.CourierMaxWaitSeconds.HasValue)
        {
            CourierMaxWaitSeconds = @event.CourierMaxWaitSeconds.Value;
        }

        if (@event.TakePolicy.HasValue)
        {
            TakePolicy = @event.TakePolicy.Value ?? TakePolicy.Auto;
        }

        if (@event.TakeTimeoutMinutes.HasValue)
        {
            TakeTimeoutMinutes = @event.TakeTimeoutMinutes.Value;
        }

        if (@event.LaunchTexts.HasValue)
        {
            _launchTexts.Clear();
            _launchTexts.AddRange(@event.LaunchTexts.Value ?? []);
        }

        if (@event.CloseLinkedIssue.HasValue)
        {
            CloseLinkedIssue = @event.CloseLinkedIssue.Value ?? CloseLinkedIssueRule.WhenAllTasksClose;
        }

        if (@event.NeverCloseLabels.HasValue)
        {
            _neverCloseLabels.Clear();
            _neverCloseLabels.AddRange(@event.NeverCloseLabels.Value ?? []);
        }

        if (@event.WritingConventions.HasValue)
        {
            WritingConventions = @event.WritingConventions.Value ?? WritingConventions.Default;
        }

        if (@event.NonExecutablePaths.HasValue)
        {
            _nonExecutablePaths.Clear();
            _nonExecutablePaths.AddRange(@event.NonExecutablePaths.Value ?? []);
        }
    }

    /// <summary>
    /// The team half of a settings change (idea 202383dc, M2a) — sets exactly the properties
    /// <see cref="Apply(ProjectSettingsChanged)"/> already sets for these same fields, so a
    /// replicated copy of this event (received from another node, or this node's own local
    /// companion event, <see cref="ProjectTeamSettingsChanged.From"/>) updates project state the
    /// identical way.
    /// </summary>
    public void Apply(ProjectTeamSettingsChanged @event)
    {
        if (@event.VerifyCommands.HasValue)
        {
            _verifyCommands.Clear();
            _verifyCommands.AddRange(@event.VerifyCommands.Value ?? []);
        }

        if (@event.ReviewRerequest.HasValue)
        {
            ReviewRerequest = @event.ReviewRerequest.Value ?? ReviewRerequestPolicy.Unknown;
        }

        if (@event.JiraProjectKey.HasValue)
        {
            JiraProjectKey = @event.JiraProjectKey.Value ?? JiraProjectKey.None;
        }

        if (@event.LinearTeam.HasValue)
        {
            LinearTeam = @event.LinearTeam.Value ?? LinearTeamKey.None;
            LinearTeamEverBound |= LinearTeam.HasValue;
        }

        if (@event.BacklogPolicy.HasValue)
        {
            BacklogPolicy = @event.BacklogPolicy.Value ?? BacklogPolicy.None;
        }

        if (@event.BacklogRoutingGuidance.HasValue)
        {
            BacklogRoutingGuidance = @event.BacklogRoutingGuidance.Value.IsBlank() ? null : @event.BacklogRoutingGuidance.Value;
        }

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

        if (@event.BranchNameTemplate.HasValue)
        {
            BranchNameTemplate = @event.BranchNameTemplate.Value ?? BranchNameTemplate.Default;
        }

        if (@event.ReviewStageComposition.HasValue)
        {
            ReviewStageComposition = @event.ReviewStageComposition.Value;
        }

        if (@event.AutoPrReview.HasValue)
        {
            AutoPrReview = @event.AutoPrReview.Value ?? AutoPrReviewSpeed.Off;
        }

        if (@event.DesignReviewDrive.HasValue)
        {
            DesignReviewDrive = @event.DesignReviewDrive.Value;
        }

        if (@event.QaReviewDrive.HasValue)
        {
            QaReviewDrive = @event.QaReviewDrive.Value;
        }

        if (@event.SecurityReview.HasValue)
        {
            SecurityReview = @event.SecurityReview.Value;
        }

        if (@event.ClaimGate.HasValue)
        {
            ClaimGate = @event.ClaimGate.Value ?? ClaimGate.Off;
        }

        if (@event.CiPolicy.HasValue)
        {
            CiPolicy = @event.CiPolicy.Value ?? CiPolicy.Required;
        }

        if (@event.MergeMethod.HasValue)
        {
            MergeMethod = MergeMethod.Resolve(@event.MergeMethod.Value);
        }

        if (@event.TakesFeedbackStep.HasValue)
        {
            TakesFeedbackStep = @event.TakesFeedbackStep.Value;
        }

        if (@event.TakePolicy.HasValue)
        {
            TakePolicy = @event.TakePolicy.Value ?? TakePolicy.Auto;
        }

        if (@event.TakeTimeoutMinutes.HasValue)
        {
            TakeTimeoutMinutes = @event.TakeTimeoutMinutes.Value;
        }

        if (@event.CloseLinkedIssue.HasValue)
        {
            CloseLinkedIssue = @event.CloseLinkedIssue.Value ?? CloseLinkedIssueRule.WhenAllTasksClose;
        }

        if (@event.NeverCloseLabels.HasValue)
        {
            _neverCloseLabels.Clear();
            _neverCloseLabels.AddRange(@event.NeverCloseLabels.Value ?? []);
        }

        if (@event.WritingConventions.HasValue)
        {
            WritingConventions = @event.WritingConventions.Value ?? WritingConventions.Default;
        }

        if (@event.Solution.HasValue && (_solutionStamp is not { } applied || @event.ChangedAt >= applied))
        {
            Solution = @event.Solution.Value;
            _solutionStamp = @event.ChangedAt;
        }

        if (@event.ContextLinks.HasValue)
        {
            _contextLinks.Clear();
            _contextLinks.AddRange(@event.ContextLinks.Value ?? []);
        }

        if (@event.CommitStyle.HasValue)
        {
            CommitStyle = @event.CommitStyle.Value ?? CommitStyle.Unknown;
        }

        if (@event.NonExecutablePaths.HasValue)
        {
            _nonExecutablePaths.Clear();
            _nonExecutablePaths.AddRange(@event.NonExecutablePaths.Value ?? []);
        }
    }

    public void Apply(ProjectArchived @event)
    {
        IsArchived = true;
        ArchivedAt = @event.ArchivedAt;
        ArchivedReason = @event.Reason;
    }

    public void Apply(ProjectReactivated @event)
    {
        IsArchived = false;
        ArchivedAt = null;
        ArchivedReason = null;
    }

    public void Apply(ProjectRenamed @event)
    {
        Name = @event.NewName;
    }

    public void Apply(ProjectPurgeScheduled @event)
    {
        PurgeAt = @event.PurgeAt;
    }

    public void Apply(ProjectPurgeCancelled @event)
    {
        PurgeAt = null;
    }

    public void Apply(ProjectGitHubAccessObserved @event)
    {
        GitHubOwnAccountId = @event.AccountId;
        GitHubOwnLogin = @event.Login;
        GitHubOwnRole = @event.Role;
        GitHubOwnRoleObservedAt = @event.ObservedAt;
    }

    public void Apply(ProjectGitHubCollaboratorsObserved @event)
    {
        _gitHubCollaborators = @event.Collaborators;
        GitHubCollaboratorsObservedAt = @event.ObservedAt;
    }

    /// <summary>
    /// This node's own audit trail of who it vouched or removed as a project member, keyed by
    /// root fingerprint (idea 202383dc, T1). The ledger's own <c>members/&lt;root&gt;.yaml</c>
    /// files, chain-verified fresh on every read, are what actually decides membership; nothing
    /// here is consulted for that.
    /// </summary>
    public IReadOnlyDictionary<string, ProjectMemberRole> Members => _members;

    private readonly Dictionary<string, ProjectMemberRole> _members = [];

    public void Apply(MemberVouched @event) => _members[@event.RootFingerprint] = @event.Role;

    public void Apply(MemberRemoved @event) => _members.Remove(@event.RootFingerprint);

    /// <summary>
    /// This node's own audit trail of this project's addenda, keyed by <see cref="PromptBuilderKey"/>
    /// value (idea b9b09779, piece 6). The ledger file the daemon writes from
    /// <see cref="ProjectPromptAddendumSet"/> is what every prompt builder actually reads; this is
    /// never consulted for that, only for <c>h9k project prompt-addendum show</c>/<c>list</c>.
    /// </summary>
    public IReadOnlyDictionary<string, ProjectPromptAddendum> PromptAddenda => _promptAddenda;

    private readonly Dictionary<string, ProjectPromptAddendum> _promptAddenda = [];

    public void Apply(ProjectPromptAddendumSet @event) =>
        _promptAddenda[@event.BuilderKey] = new ProjectPromptAddendum(
            @event.Content, @event.OverCap, @event.OverCapReason, @event.SetAt, @event.SetByOwnerId);

    public void Apply(ProjectPromptAddendumRemoved @event) => _promptAddenda.Remove(@event.BuilderKey);

    public void Apply(ProjectKeyAssigned @event) => ProjectKey = @event.ProjectKey;

    /// <summary>
    /// This node's own audit trail of the project's run skill (idea b9b09779, piece 4) — how to
    /// stand the project up locally. Null until one has been composed. The ledger file the daemon
    /// writes from <see cref="ProjectRunSkillRecorded"/> is what a member on another machine
    /// actually reads; this is never consulted for that, only for <c>h9k project run-skill show</c>
    /// and the line <c>h9k project show</c> prints.
    /// </summary>
    public ProjectRunSkill? RunSkill { get; private set; }

    /// <summary>When a discovery was last asked for and has not yet been answered; null otherwise.</summary>
    public DateTimeOffset? RunSkillDiscoveryRequestedAt { get; private set; }

    /// <summary>When the daemon last spawned a discovery session for this project; null before the first.</summary>
    public DateTimeOffset? RunSkillDiscoveryDispatchedAt { get; private set; }

    /// <summary>Why the last discovery produced nothing usable; null once a later one succeeds or a fresh one is asked for.</summary>
    public string? RunSkillDiscoveryFailure { get; private set; }

    public void Apply(ProjectRunSkillDiscoveryRequested @event)
    {
        RunSkillDiscoveryRequestedAt = @event.RequestedAt;
        RunSkillDiscoveryFailure = null;
    }

    public void Apply(ProjectRunSkillDiscoveryDispatched @event) => RunSkillDiscoveryDispatchedAt = @event.DispatchedAt;

    public void Apply(ProjectRunSkillRecorded @event)
    {
        RunSkill = new ProjectRunSkill(
            @event.Content, RunSkillShape.FromInput(@event.Shape), @event.ComposedAgainstCommit,
            RunSkillAuthor.FromInput(@event.Author), @event.RecordedAt, @event.RecordedByOwnerId);
        // A hand-set skill settles an outstanding request too: somebody answered the question the
        // request was asking, and leaving it outstanding would have the next sweep dispatch a
        // session to compose over what a human just wrote by hand.
        RunSkillDiscoveryRequestedAt = null;
        RunSkillDiscoveryFailure = null;
    }

    public void Apply(ProjectRunSkillDiscoveryFailed @event)
    {
        RunSkillDiscoveryRequestedAt = null;
        RunSkillDiscoveryFailure = @event.Reason;
    }
}
