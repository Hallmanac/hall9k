using System.ComponentModel;
using Hall9k.Cli.Infrastructure;
using Hall9k.Cli.Orchestrator;
using Hall9k.Domain.Features.Connection;
using Hall9k.Domain.Features.Owner;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Features.Project.Queries;
using Hall9k.Domain.Features.Tasks.Queries;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Infrastructure.Persistence;
using Hall9k.Domain.Shared.ValueObjects;
using Marten;
using Spectre.Console;
using Spectre.Console.Cli;
using Spectre.Console.Rendering;

namespace Hall9k.Cli.Commands;

public sealed class ProjectShowCommand : Hall9kAsyncCommand<ProjectShowCommand.Settings>
{
    /// <summary>How many of the project's tasks the pane lists before pointing at h9k task list.</summary>
    private const int RecentTasks = 5;

    public sealed class Settings : CommandSettings
    {
        [CommandArgument(0, "<PROJECT>")]
        [Description("Project name, an unambiguous fragment of it, or the full id (h9k project list shows them all)")]
        public string Project { get; init; } = string.Empty;
    }

    protected override async Task<int> ExecuteAsync(Settings settings, CancellationToken cancellationToken)
    {
        using var store = CliStore.Open();
        await using IQuerySession session = store.QuerySession();

        ProjectDetails project = await ProjectResolver.ResolveAsync(session, settings.Project, cancellationToken);
        ConnectionDetails? connection = await session.LoadAsync<ConnectionDetails>(project.ConnectionId, cancellationToken);
        ConnectionDetails? claudeCodeConnection = project.ClaudeCodeConnectionId is { } claudeCodeConnectionId
            ? await session.LoadAsync<ConnectionDetails>(claudeCodeConnectionId, cancellationToken)
            : null;
        OwnerDetails? owner = await session.LoadAsync<OwnerDetails>(project.OwnerId, cancellationToken);
        bool notJoined = ProjectJoinStatus.NotJoined(project, owner?.RootFingerprint);
        OperatingSettings operatingSettings = (await PlatformConfigFile.TryReadOperatingSettingsAsync(cancellationToken)).Settings;

        AnsiConsole.Write(Registration(project, connection, claudeCodeConnection, owner, notJoined));
        AnsiConsole.MarkupLine("\n[bold]Settings[/] [dim](change them with h9k project set "
            + $"{project.Name.EscapeMarkup()} …)[/]");
        ProjectSettingsHistory history = await ProjectSettingsHistory.ReadAsync(session, project.Id, cancellationToken);
        ProjectRepositoryVisibility? visibility = await session.LoadAsync<ProjectRepositoryVisibility>(project.Id, cancellationToken);
        AnsiConsole.Write(SettingsPane(project, operatingSettings, history, visibility));

        DateTimeOffset now = DateTimeOffset.UtcNow;
        IReadOnlyList<TaskStatusRow> rows = await TaskStatusComposer.ComposeAllAsync(session, now, cancellationToken);
        WriteTasks(project, [.. rows.Where(row => row.ProjectId == project.Id)]);

        await WriteThroughputAsync(session, project, now, cancellationToken);
        return ExitCodes.Ok;
    }

    /// <summary>
    /// The throughput block, scoped to this project, current period beside the previous one (task:
    /// h9k status reports throughput beside spend). The previous period is shown for the same
    /// reason Brian's own framing names comparing week over week as the one number that matters
    /// (idea fc85f609's <c>measurement-recipes.md</c>): a single period's figure says nothing about
    /// direction on its own. Degraded rather than fatal on a DB hiccup, the same posture every
    /// other best-effort pane on this command and <c>h9k status</c> already take.
    /// <para>
    /// The period comes from <see cref="SpendPressure.ReadAsync"/>, the exact call <c>h9k status</c>
    /// reads its own period through — never a bare <see cref="OperatingSettingsResolver.ResolveAsync"/>,
    /// which only ever sees the freshly-resolved config and does not know a daemon is currently
    /// enforcing a different one. <see cref="SpendPressure"/> prefers the published, confirmed-live
    /// <c>NodeDispatchLoad.SpendPeriod</c> over the freshly-resolved value whenever a budget is
    /// confirmed enforced, so a config-file edit an operator makes without restarting the daemon is
    /// not reported here as though it were already in force (independent pre-PR review, cycle 2,
    /// conformance lens: this project's own throughput could otherwise disagree with <c>h9k
    /// status</c> about which period is even current whenever a budget is actually enforced by a
    /// live daemon). It also never reads the raw config-file settings <see cref="SettingsPane"/>
    /// renders above, which skips the <c>Hall9k__SpendPeriod</c> environment variable entirely and
    /// never validates the value it does read: a hand-written <c>spend-period = "weekly"</c> in the
    /// config file reads back as <see cref="SpendPeriod.Unknown"/>, whose blank <see
    /// cref="SpendPeriod.Value"/> would print an empty period name, and <see
    /// cref="SpendPeriod.StartOf"/> quietly treats it as a week regardless (independent pre-PR
    /// review, cycle 1, adversarial lens).
    /// </para>
    /// </summary>
    private static async Task WriteThroughputAsync(
        IQuerySession session, ProjectDetails project, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            OperatingSettingsReport settingsReport = await OperatingSettingsResolver.ResolveAsync(cancellationToken);
            SpendPressure spendPressure = await SpendPressure.ReadAsync(session, settingsReport, now, cancellationToken);
            SpendPeriod period = SpendPeriod.FromInput(spendPressure.Period);
            DateTimeOffset periodStart = period.StartOf(now);
            DateTimeOffset previousPeriodStart = period == SpendPeriod.Day ? periodStart.AddDays(-1) : periodStart.AddDays(-7);

            ThroughputSummary current = await ThroughputQuery.ReadAsync(
                session, periodStart, now, now, project.Id, cancellationToken);
            ThroughputSummary previous = await ThroughputQuery.ReadAsync(
                session, previousPeriodStart, periodStart, now, project.Id, cancellationToken);

            string? viewerOwnerKey = await ThroughputViewer.ReadOwnerKeyAsync(session, cancellationToken);
            AnsiConsole.MarkupLine("\n[bold]Throughput[/]");
            foreach (string line in ThroughputPane.ComposeLines(current, previous, period.Value, viewerOwnerKey))
            {
                AnsiConsole.MarkupLineInterpolated($"[dim]{line}[/]");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"\n[dim]throughput: unavailable ({exception.Message})[/]");
        }
    }

    private static Table Registration(
        ProjectDetails project, ConnectionDetails? connection, ConnectionDetails? claudeCodeConnection, OwnerDetails? owner,
        bool notJoined)
    {
        Table table = new Table().Border(TableBorder.None).HideHeaders();
        table.AddColumns("k", "v");
        table.AddRow("[bold]Project[/]", $"[bold]{project.Name.EscapeMarkup()}[/]");
        table.AddRow("Id", $"[dim]{project.Id}[/]");
        if (notJoined)
        {
            // Registered, but this install has no recognized membership on this project's own
            // ledger yet (task: "a newcomer who registers a project whose ledger already has an
            // owner..."): the join deferred to an existing owner, never ran because the
            // repository was not reachable yet, an explicit --owner claim is still unverified, or
            // an --invite already pasted is still waiting on its own vouch. This local mirror
            // cannot tell an invite is actually needed from "this install owns this project and
            // simply has not joined it yet" (independent pre-PR review, cycle 1, conformance and
            // adversarial lenses, ProjectJoinStatus's own doc), so this names the plain join
            // command rather than presupposing --invite <token>. Named here, not folded into the
            // Owner row below, since it is the first thing a newcomer reading this pane after
            // registering actually needs to act on.
            table.AddRow("Joined", $"[yellow]not joined yet[/] [dim]— h9k project join "
                + $"{project.Name.EscapeMarkup()}[/]");
        }

        if (project.IsArchived)
        {
            // While a purge is pending, ProjectDecider.Reactivate refuses it outright — offering
            // that command here would send the operator straight into that refusal. The cancel
            // command is the one that actually works, so it leads here too, not only in the Purge
            // row below (independent pre-PR review, cycle 1, conformance lens, low).
            string archivedAction = project.PurgeAt is { } pendingPurgeAt
                ? $"cancel the purge first: h9k project cancel-purge {project.Name.EscapeMarkup()}"
                : $"reactivate: h9k project reactivate {project.Name.EscapeMarkup()}";
            table.AddRow("Status", project.ArchivedAt is { } archivedAt
                ? $"[yellow]archived since {archivedAt.ToLocalTime():g}[/] [dim]"
                  + (project.ArchivedReason.IsNotBlank() ? $"({project.ArchivedReason.EscapeMarkup()}) " : string.Empty)
                  + $"— {archivedAction}[/]"
                : "[yellow]archived[/]");
            if (project.PurgeAt is { } purgeAt)
            {
                table.AddRow("Purge", $"[red]scheduled for {purgeAt.ToLocalTime():g}[/] [dim]— cancel: "
                    + $"h9k project cancel-purge {project.Name.EscapeMarkup()}[/]");
            }
        }

        // The home leads, because it is the answer to "where do I go to work on this" — the
        // repository path is one thing inside it. A project with none says so and names the
        // command that ends that state, rather than leaving a blank row to interpret.
        table.AddRow("Home", project.HomeDirectory.HasValue
            ? project.HomeDirectory.Value.EscapeMarkup()
              + (Directory.Exists(project.HomeDirectory.Value)
                  ? string.Empty
                  : $" [yellow](not created here — h9k project init {project.Name.EscapeMarkup()})[/]")
            : $"[dim]none recorded — create one: h9k project init {project.Name.EscapeMarkup()}[/]");
        table.AddRow("Repository", project.RepositoryPath.EscapeMarkup());
        table.AddRow("Remote", project.RepositoryUrl is { } url
            ? url.ToString().EscapeMarkup()
            : "[dim]none recorded[/]");
        table.AddRow("Base branch", project.BaseBranch.EscapeMarkup());

        // A project binds to a connection, never to "the machine's GitHub" (PLAN.md §10),
        // so name the binding — and say plainly when the connection is not readable here
        // rather than dressing the id up as an account.
        table.AddRow("Connection", connection is null
            ? $"[dim]id {project.ConnectionId} (no connection document found)[/]"
            : $"{connection.Provider.Value.EscapeMarkup()} · {connection.ExternalAccountId.EscapeMarkup()} "
              + $"[dim]({connection.CredentialReference.EscapeMarkup()})[/]");
        table.AddRow("Claude Code account", ClaudeCodeAccountRow(project, claudeCodeConnection));
        table.AddRow("Owner", owner is null
            ? $"[dim]id {project.OwnerId} (no owner document found)[/]"
            : owner.Name.EscapeMarkup());
        table.AddRow("Project key", project.ProjectKey is { } key
            ? $"[dim]{key.EscapeMarkup()}[/]"
            : $"[dim]not recorded yet — h9k project join {project.Name.EscapeMarkup()} reads it back once "
              + $"the ledger has one, or, for a ledger whose genesis predates it, h9k project assign-key "
              + $"{project.Name.EscapeMarkup()} mints it[/]");
        table.AddRow("Solution", SolutionRow(project));
        table.AddRow("Registered", $"[dim]{project.RegisteredAt.ToLocalTime():g}[/]");
        return table;
    }

    /// <summary>
    /// The Claude Code account this project's sessions run under on this node: the bound connection's directory
    /// and observed email, or the default login. Said to be this node's alone because the binding never leaves
    /// it, so another node of the same project may run it under a different account or the default.
    /// </summary>
    internal static string ClaudeCodeAccountRow(ProjectDetails project, ConnectionDetails? connection) =>
        (project.ClaudeCodeConnectionId, connection) switch
        {
            (null, _) => "default login [dim](recorded on this node only; bind one: h9k project set "
                + $"{project.Name.EscapeMarkup()} --claude-code-account <connection>)[/]",
            ({ } id, null) => $"[red]connection {DomainId.Short(id)} is not recorded on this node[/] [dim](its sessions "
                + $"are refused until it is bound again: h9k project set {project.Name.EscapeMarkup()} "
                + "--claude-code-account <connection|default>)[/]",
            (_, { } bound) => $"{(bound.ClaudeCodeEmail ?? "no account observed").EscapeMarkup()} "
                + $"[dim]· {bound.ExternalAccountId.EscapeMarkup()} · connection {DomainId.Short(bound.Id)}"
                + (bound.ClaudeCodeRefused ? $" · [/][red]refused: {(bound.ClaudeCodeRefusedReason ?? string.Empty).EscapeMarkup()}[/][dim]" : string.Empty)
                + " (recorded on this node only)[/]",
        };

    /// <summary>
    /// The Linear team bound to this project, which makes Linear its one tracker, or how to bind one.
    /// </summary>
    internal static string LinearTeamRow(ProjectDetails project) => project.LinearTeam.HasValue
        ? $"{project.LinearTeam.Value.EscapeMarkup()} [dim](Linear is this project's one tracker, "
          + "so Jira and GitHub-issue links are refused)[/]"
        : $"[dim]none bound — bind one: h9k project set {project.Name.EscapeMarkup()} --linear ENG[/]";

    /// <summary>
    /// The solution this project belongs to, the rung above it on the ladder solution, project, epic,
    /// task. A closed solution is named as closed with its reason, since it no longer holds the project.
    /// </summary>
    internal static string SolutionRow(ProjectDetails project) => project.Solution switch
    {
        null => "[dim]none, group it with others: h9k solution add <name> --project "
            + $"{project.Name.EscapeMarkup()} --project <other>[/]",
        { State: var state } solution when state == SolutionState.Closed =>
            $"{solution.Name.EscapeMarkup()} [yellow]closed[/] [dim]({solution.CloseReason.EscapeMarkup()}), see "
            + $"h9k solution show \"{solution.Name.EscapeMarkup()}\"[/]",
        var solution =>
            $"{solution.Name.EscapeMarkup()} [dim]({solution.Members.Count} projects), see "
            + $"h9k solution show \"{solution.Name.EscapeMarkup()}\"[/]",
    };

    /// <summary>
    /// The settings pane. <paramref name="history"/> is this project's own recorded settings
    /// changes, which is the only thing that can tell an explicitly chosen value apart from an
    /// initialised default (Decisions Log #161, <see cref="ProjectSettingsHistory"/>): a row
    /// whose effective value would read identically either way prints its origin too — auto
    /// pr-review, the claim gate, skip permissions, the backlog policy and the close-linked-issue
    /// rule — rather than omitting the row, printing a bare "off" that could mean either, or
    /// calling a value "the default" when somebody may have typed it.
    /// <para>
    /// The rows that carry no origin are the ones where it would change nothing a reader does
    /// next: a setting whose untouched state is the absence of configuration, with the node or
    /// nothing at all deciding in its place and a lever printed either way (verify gates, context
    /// links, never-close labels, the Jira board, the four review caps, the stage composition,
    /// the run ceiling), and one that prints a value only <c>h9k project set</c> could have
    /// recorded (commit style, re-request review, the orchestrator model, which names its own
    /// resolution chain outright).
    /// </para>
    /// <para>
    /// Two rows below still name a value "the default" without reading the stream for it — the
    /// dispatch tier and the branch template, both of which have a <c>set</c> spelling that
    /// records exactly their default value. Neither is this change's (independent pre-PR review,
    /// cycle 1, conformance lens: named rather than fixed here, since they are pre-existing and
    /// this branch's diff does not touch them), and both would take the same
    /// <see cref="OriginNote"/> a row above uses.
    /// </para>
    /// </summary>
    private static Table SettingsPane(
        ProjectDetails project, OperatingSettings operatingSettings, ProjectSettingsHistory history,
        ProjectRepositoryVisibility? visibility)
    {
        AutoPrReviewSetting autoPrReview = AutoPrReviewSetting.From(history);
        ReviewMembershipGateSetting membershipGate = ReviewMembershipGateSetting.From(history);
        bool claimGateRecorded = history.WasRecorded(change => change.ClaimGate);
        bool ciPolicyRecorded = history.WasRecorded(change => change.CiPolicy);
        Table table = new Table().Border(TableBorder.None).HideHeaders();
        table.AddColumns("k", "v");
        table.AddRow("Orchestrator model", OrchestratorModelRow(project, operatingSettings));
        table.AddRow("Orchestrator effort", OrchestratorEffortRow(project, operatingSettings));
        if (project.Effort.IsWellFormed)
        {
            table.AddRow("Effort", $"{project.Effort.Value} [dim](project override, wins over the node's; a task's own wins over it)[/]");
        }

        table.AddRow("Skip permissions", SkipPermissionsRow(
            project, history.WasRecorded(change => change.SkipPermissions)));
        table.AddRow("Max parallel tasks", MaxParallelTasksRow(project));
        if (RetiredMaxParallelAgentsRow(project) is { } retired)
        {
            table.AddRow("Max parallel agents", retired);
        }

        table.AddRow("Priority", PriorityRow(project));

        table.AddRow("Commit style", project.CommitStyle == CommitStyle.Unknown
            ? "[dim]platform default — DaemonOptions.DefaultCommitStyle, narrative unless configured otherwise (log #26)[/]"
            : project.CommitStyle.Value.EscapeMarkup());
        table.AddRow("Re-request review", ReviewRerequestOption.Describe(
            project.ReviewRerequest,
            "after a fix follow-up pushes, closeout asks this pull request's reviewers for another pass, "
            + "capped by DaemonOptions.MaxReviewRerequestsAfterFixes (log #62)",
            "the owner preference decides (h9k owner show), else the node default "
            + "(DaemonOptions.DefaultReviewRerequest, off)"));
        table.AddRow("Verify gates", VerifyGatesRow(project));
        table.AddRow("Non-executable paths", NonExecutablePathsRow(project));
        table.AddRow("Jira board", project.JiraProjectKey.HasValue
            ? $"{project.JiraProjectKey.Value.EscapeMarkup()} [dim]— new cards are filed here; a reported "
              + "card key is checked against it[/]"
            : $"[dim]none bound — bind one: h9k project set {project.Name.EscapeMarkup()} --jira PROJ[/]");
        table.AddRow("Linear team", LinearTeamRow(project));
        table.AddRow("Backlog policy", BacklogPolicyRow(
            project, history.WasRecorded(change => change.BacklogPolicy)));
        table.AddRow("Primary tracker", PrimaryTrackerRow(
            project, history.WasRecorded(change => change.PrimaryTracker)));
        table.AddRow("Branch template", project.BranchNameTemplate == BranchNameTemplate.Default
            ? $"[dim]{BranchNameTemplate.Default.Value.EscapeMarkup()} — the platform default; state a "
              + $"convention: h9k project set {project.Name.EscapeMarkup()} --branch-template \"{{key}}-{{slug}}\"[/]"
            : $"{project.BranchNameTemplate.Value.EscapeMarkup()} [dim]— the name this project's task "
              + "branches are cut under[/]");
        table.AddRow("Context links", project.ContextLinks.Count == 0
            ? $"[dim]none — add one: h9k project set {project.Name.EscapeMarkup()} --link \"jira=https://…\"[/]"
            : string.Join("\n", project.ContextLinks.Select(link =>
                $"{link.Name.EscapeMarkup()} [dim]→[/] {link.Url.ToString().EscapeMarkup()}")));
        table.AddRow("Max compliance review cycles", ReviewCapRow(project, project.MaxComplianceReviewCycles, "max-compliance-review-cycles"));
        table.AddRow("Max adversarial review cycles", ReviewCapRow(project, project.MaxAdversarialReviewCycles, "max-adversarial-review-cycles"));
        table.AddRow("Max final-full-pass rounds", ReviewCapRow(project, project.MaxFinalFullPassRounds, "max-final-full-pass-rounds"));
        table.AddRow("Lifetime review-cycle budget", ReviewCapRow(project, project.LifetimeReviewCycleBudget, "lifetime-review-cycle-budget"));
        table.AddRow("Review stage composition", ReviewStageCompositionRow(project));
        table.AddRow("Auto pr-review", AutoPrReviewRow(project, autoPrReview));
        table.AddRow("Review requires membership", ReviewMembershipOption.Describe(
            membershipGate.Policy, visibility?.IsPrivate,
            "a hall9k team member's own request or mention is required before auto-pr-review runs it "
            + "unattended; a non-member's still mints the pr-review task, published and held but not queued — "
            + "h9k task queue is the human go",
            "the daemon decides fresh every sweep from the repository's own visibility — required on "
            + "a public repository, not required on a private or internal one"));
        table.AddRow("Repository visibility observed", RepositoryVisibilityRow(visibility));
        table.AddRow("Design review drive", DesignReviewDriveRow(
            project, ReviewDriveSetting.From(ReviewPersona.Designer, history)));
        table.AddRow("QA review drive", QaReviewDriveRow(
            project, ReviewDriveSetting.From(ReviewPersona.Qa, history)));
        table.AddRow("Security review", SecurityReviewRow(project, SecurityReviewSetting.From(history)));
        table.AddRow("Claim gate", ClaimGateRow(project, claimGateRecorded));
        table.AddRow("CI policy", CiPolicyRow(project, ciPolicyRecorded));
        table.AddRow("Merge method", MergeMethodRow(
            project, history.LastRecordedTeamField(change => change.MergeMethod, change => change.MergeMethod).HasValue));
        table.AddRow("Orchestrator feed", OrchestratorFeedRow(project));
        table.AddRow("Courier max wait", CourierMaxWaitRow(
            project, history.WasRecorded(change => change.CourierMaxWaitSeconds)));
        table.AddRow("Take policy", TakePolicyRow(project, history.WasRecorded(change => change.TakePolicy)));
        table.AddRow("Take timeout", TakeTimeoutRow(project, history.WasRecorded(change => change.TakeTimeoutMinutes)));
        table.AddRow("Close linked issue", CloseLinkedIssueRow(
            project, history.WasRecorded(change => change.CloseLinkedIssue)));
        table.AddRow("Require challenge", RequireChallengeRow(project));
        table.AddRow("Feedback step", FeedbackStepRow(project));
        table.AddRow("Never-close labels", project.NeverCloseLabels.Count == 0
            ? $"[dim]none — an issue's own labels never force never; add one: h9k project set "
              + $"{project.Name.EscapeMarkup()} --never-close-labels epic,prd,adr[/]"
            : string.Join(", ", project.NeverCloseLabels.Select(label => label.EscapeMarkup()))
              + " [dim]— an issue carrying any of these never closes at closeout time, regardless of "
              + "the close-linked-issue default; a task's own override still wins over the label[/]");
        table.AddRow("Writing conventions", WritingConventionsRow(
            project, history.WasRecorded(change => change.WritingConventions)));
        table.AddRow("Run skill", RunSkillRow(project));
        table.AddRow("Settings changed", project.SettingsChangedAt is { } changedAt
            ? $"[dim]{changedAt.ToLocalTime():g}[/]"
            : "[dim]never — still the registration defaults[/]");
        return table;
    }

    /// <summary>
    /// The words every origin-carrying row in this pane says about where its effective value came
    /// from (Decisions Log #161), in one place so two rows cannot describe the same fact
    /// differently: a value this project recorded is "explicit", and one nobody ever chose names
    /// the absence itself rather than only the word "default", which a reader could take for a
    /// choice of the default.
    /// </summary>
    private static string OriginNote(bool recorded) => recorded ? "explicit" : "default — nothing recorded here";

    /// <summary>
    /// The house style every composition prompt pastes verbatim, printed whole rather than
    /// summarized: it is the one setting whose exact wording is the setting, so a row that only
    /// said "customized" would tell a reader nothing they could act on. Its origin is always
    /// named, the always-printed rule auto pr-review and the claim gate already follow (Decisions
    /// Log #161) — the platform's default text and the identical text typed by hand are different
    /// facts, and only the second one survives a change to the default.
    /// </summary>
    internal static string WritingConventionsRow(ProjectDetails project, bool recorded)
    {
        string text = project.WritingConventions.Value.EscapeMarkup();
        return recorded
            ? $"{text} [dim]— explicit; restore the platform's: h9k project set "
              + $"{project.Name.EscapeMarkup()} --writing-conventions default[/]"
            : $"[dim]{text} ({OriginNote(recorded)}); state your own: h9k project set "
              + $"{project.Name.EscapeMarkup()} --writing-conventions \"<how prose has to read>\"[/]";
    }

    /// <summary>
    /// The project's current verify gates, marked rather than hidden when this node has not
    /// accepted them (security review idea 6be68ee2, process-injection finding 1, the local
    /// half): an unaccepted set is still a fact about the project worth showing, and
    /// <c>h9k project accept-gates</c> is where an operator reviews the actual command list for
    /// vetting, not this row (task: the project home's generated AGENTS.md never lists an
    /// unaccepted gate).
    /// </summary>
    internal static string VerifyGatesRow(ProjectDetails project)
    {
        if (project.VerifyCommands.Count == 0)
        {
            return $"[dim]none — add one: h9k project set {project.Name.EscapeMarkup()} --verify \"test=dotnet test\"[/]";
        }

        string list = string.Join("\n", project.VerifyCommands.Select(gate =>
            $"{gate.Name.EscapeMarkup()} [dim]→[/] {gate.Command.EscapeMarkup()}"
            + (gate.HostCoupledFilter is { } filter
                ? $" [dim](host-coupled, filter: {filter.EscapeMarkup()})[/]"
                : string.Empty)
            + (gate.IsPathScoped
                ? $" [dim](runs only when the diff touches: {string.Join(", ", gate.PathSet.Select(glob => glob.EscapeMarkup()))})[/]"
                : string.Empty)));

        return GateSetAcceptance.Decide(project.AcceptedVerifyCommands, project.VerifyCommands).Proceed
            ? list
            : $"[yellow]not accepted on this node[/] — vet and accept with h9k project accept-gates "
              + $"{project.Name.EscapeMarkup()}\n{list}";
    }

    /// <summary>
    /// The compiled defaults (never removable, so always shown, dimmed) plus this project's
    /// own additions (task: a delivered diff that touches no buildable or testable source skips
    /// the build and test gates) — together the whole set <c>VerificationRunner</c> classifies a
    /// changed path against before any gate runs.
    /// </summary>
    internal static string NonExecutablePathsRow(ProjectDetails project)
    {
        string defaults = string.Join(", ", NonExecutablePathDefaults.Rules.Select(rule => rule.EscapeMarkup()));
        string additions = project.NonExecutablePaths.Count == 0
            ? $"[dim]no additions — add one: h9k project set {project.Name.EscapeMarkup()} "
              + "--non-executable-path \"assets/**\"[/]"
            : string.Join(", ", project.NonExecutablePaths.Select(rule => rule.EscapeMarkup()));
        return $"[dim]{defaults} (compiled default, never removable)[/]\n{additions}";
    }

    /// <summary>
    /// Whether this project has a run skill on the ledger, and which shape it is (idea b9b09779,
    /// piece 4). The four absences are told apart rather than collapsed into one blank, which is
    /// the whole point of the row: a repository genuinely without a discoverable way to run it
    /// reads "none discoverable" — a real finding somebody established — while one nobody has
    /// asked about, one with a discovery still in flight, and one whose discovery failed each say
    /// so in their own words, because acting on them differs.
    /// <para>
    /// A failure is reported beside a skill that already exists, not only in place of one that
    /// does not: a re-discovery over a project whose launch story changed leaves the OLD skill
    /// standing, and a row that printed it with no trailer had the owner reading a stale document
    /// as current and waiting for a replacement nothing was going to send (independent pre-PR
    /// review, cycle 1, adversarial lens). The two trailers are mutually exclusive by
    /// construction, since asking again clears the last failure.
    /// </para>
    /// </summary>
    internal static string RunSkillRow(ProjectDetails project)
    {
        if (project.RunSkill is { } skill)
        {
            string trailer = project switch
            {
                { RunSkillDiscoveryOutstanding: true } => " [dim]— a fresh discovery is outstanding[/]",
                { RunSkillDiscoveryFailure: { } failed } =>
                    $" [yellow]— the last discovery failed and this is the skill it did not replace:[/] "
                    + $"[dim]{RenderedDiscoveryFailure(failed)} Ask again: h9k project set "
                    + $"{project.Name.EscapeMarkup()} --discover-run-skill[/]",
                _ => string.Empty,
            };
            return skill.Shape == RunSkillShape.NoneDiscoverable
                ? $"none discoverable [dim]— nothing in this repository says how to run it, as of "
                  + $"{skill.RecordedAt.ToLocalTime():g}; read it: h9k project run-skill show "
                  + $"{project.Name.EscapeMarkup()}[/]{trailer}"
                : $"{skill.Shape.Value} [dim]— composed by {skill.Author.Value} "
                  + $"{skill.RecordedAt.ToLocalTime():g}; read it: h9k project run-skill show "
                  + $"{project.Name.EscapeMarkup()}[/]{trailer}";
        }

        if (project.RunSkillDiscoveryFailure is { } failure)
        {
            return $"[yellow]discovery failed[/] [dim]— {RenderedDiscoveryFailure(failure)} Ask again: h9k project set "
                + $"{project.Name.EscapeMarkup()} --discover-run-skill[/]";
        }

        return project.RunSkillDiscoveryRequestedAt is { } requestedAt
            ? $"[dim]{RunSkillPendingState(project, requestedAt)}[/]"
            : $"[dim]none — ask for one: h9k project set {project.Name.EscapeMarkup()} --discover-run-skill[/]";
    }

    /// <summary>
    /// A discovery-failure reason, recorded verbatim from the discovery session's own declared
    /// <c>RUN SKILL SHAPE:</c> value (<c>RunSkillResultParser</c>), so it is outside text like a
    /// run skill's own content — framed inside a single line of markup rather than printed as a
    /// block, since a stray line break here could print lines of its own choosing underneath the
    /// row it trails. The same guarantee <c>ProjectRunSkillShowCommand.RenderedDiscoveryFailure</c>
    /// puts this same value through wherever it prints there.
    /// </summary>
    internal static string RenderedDiscoveryFailure(string failure) => ExternalText.OneLineMarkup(failure);

    /// <summary>
    /// An asked-for discovery that has produced nothing yet, told apart from one that has been
    /// dispatched. The daemon's sweep answers an outstanding request, so that one is genuinely on
    /// its way. A request already dispatched, with no skill and no failure behind it, is two
    /// states the timestamps cannot tell apart: a session composing right now (the sweep spawns
    /// and waits inline, for as long as RunSkillDiscoveryTimeout allows) and one lost mid-wait to
    /// a daemon restart. Both are named rather than one asserted, because which it is has not
    /// been observed — and only the second is ever worth asking again for, since a lost one is
    /// never redispatched on its own, the same one-shot discipline the stack assessment keeps.
    /// </summary>
    private static string RunSkillPendingState(ProjectDetails project, DateTimeOffset requestedAt) =>
        project.RunSkillDiscoveryOutstanding
            ? $"being discovered — asked for {requestedAt.ToLocalTime():g}, and the daemon answers it on its "
              + "next run-skill sweep"
            : $"a discovery session was dispatched {project.RunSkillDiscoveryDispatchedAt?.ToLocalTime():g} and "
              + "has recorded nothing since — it is either still composing or was lost mid-wait, and a lost "
              + $"one is never redispatched on its own, so ask again if it stays this way: h9k project set "
              + $"{project.Name.EscapeMarkup()} --discover-run-skill";

    /// <summary>
    /// Whether dispatched agents run with <c>--dangerously-skip-permissions</c>, and whether that
    /// is this project's own recorded choice — the same always-printed origin rule auto pr-review
    /// and the claim gate follow (Decisions Log #161). "no" is both the platform's untouched
    /// default and what <c>--skip-permissions false</c> records, and the two are different facts:
    /// a project nobody has configured is one command away from running unattended, while one
    /// that chose "no" has an operator's answer standing behind every prompt a detached run
    /// cannot answer.
    /// <para>
    /// "yes" used to say nothing about origin, because it could not be anything but a choice: only
    /// <c>h9k project set</c> ever recorded it. Registration became a second, silent way to reach
    /// "yes" (Decisions Log #181) — every project <c>h9k project add</c> creates records it on
    /// <c>ProjectRegistered</c> itself, with no <c>h9k project set</c> step in between — so "yes"
    /// now names which of the two it is: <c>recorded</c> tells this row a later <c>project set</c>
    /// touched the field at all; when it has not, and the value still reads true, the only place
    /// that could have come from is registration.
    /// </para>
    /// </summary>
    internal static string SkipPermissionsRow(ProjectDetails project, bool recorded)
    {
        string name = project.Name.EscapeMarkup();
        if (project.SkipPermissions)
        {
            string origin = recorded ? "explicit" : "recorded at registration";
            return $"[yellow]yes[/] [dim]({origin}) — agents run with --dangerously-skip-permissions "
                + "(log #9, log #181)[/]";
        }

        return $"[dim]no ({OriginNote(recorded)}) — agents stop for every permission prompt, which a "
            + $"detached run cannot answer (log #9). Let them run unattended: h9k project set {name} "
            + "--skip-permissions true[/]";
    }

    /// <summary>
    /// Auto pr-review's effective value and its origin, printed always (Decisions Log #161) —
    /// the row this feature's three-day silence on both nodes was invisible behind. A project
    /// with nothing recorded reads "normal (default)", not a bare "off" that a reader could take
    /// for a choice somebody made; an explicit opt-out reads "off (explicit)" and names the
    /// command that reverses it, since off is now the setting a human has to have typed.
    /// </summary>
    internal static string AutoPrReviewRow(ProjectDetails project, AutoPrReviewSetting setting)
    {
        string name = project.Name.EscapeMarkup();
        string value = $"team {setting.Speed.Value.ToLowerInvariant().EscapeMarkup()} "
            + $"[dim]({OriginNote(setting.Recorded)})[/]; this node {setting.HereOnOff} "
            + $"[dim]({setting.HereOrigin})[/]";
        string hereSwitch = $"This node's own switch is recorded here only and never replicates:[/] "
            + $"h9k project set {name} --auto-pr-review-here {(setting.OnHere ? "off" : "on")}";
        return setting switch
        {
            { RunsHere: true } =>
                $"{value} [dim]— a pull request GitHub assigns to this install's own login here mints, "
                + "publishes, and starts a pr-review task automatically (idea e5e98a33); a request GitHub "
                + "recorded before this project's own cutoff never starts on its own (no backfill). Turn it "
                + $"off for the team:[/] h9k project set {name} --auto-pr-review off[dim]. {hereSwitch}",
            { IsOffOnThisNodeOnly: true } =>
                $"{value} [dim]— off here: this node mints no pr-review task and dispatches no follow-up lap "
                + "for this project, while the team speed still governs every other node; every request and "
                + "mention is still recorded and shown in h9k status. Turn it back on here:[/] "
                + $"h9k project set {name} --auto-pr-review-here on",
            _ =>
                $"{value} [dim]— a GitHub reviewer assignment mints nothing here; every request GitHub makes "
                + "of this install's own login is still recorded and shown as a needs-you row in h9k status. "
                + $"Turn it on:[/] h9k project set {name} --auto-pr-review normal[dim]. {hereSwitch}",
        };
    }

    /// <summary>
    /// The daemon's own last <c>gh repo view --json isPrivate</c> read for this project (security
    /// review idea 6be68ee2, finding 1) — read back from a row only the daemon's own auto-pr-review
    /// sweep writes; this command never calls <c>gh</c> itself. Null before the first sweep has run
    /// against this project at all.
    /// </summary>
    internal static string RepositoryVisibilityRow(ProjectRepositoryVisibility? visibility) =>
        visibility is null
            ? "[dim]not yet observed — the membership gate fails closed (on) until a successful read lands[/]"
            : $"{(visibility.IsPrivate ? "private or internal" : "public")} "
              + $"[dim](observed {visibility.ObservedAt:yyyy-MM-dd HH:mm:ss}Z; a failed read on a later sweep "
              + "still fails the membership gate closed (on), whatever this row shows)[/]";

    /// <summary>
    /// How much of this project's history <c>h9k orchestrator feed</c> hands a window (idea
    /// 89471598, piece 2). No recorded-versus-default distinction here, unlike
    /// <see cref="ClaimGateRow"/>: the three bands behave identically whether a human chose one
    /// or the project simply never did, so a row separating the two would draw a line the
    /// platform itself does not.
    /// </summary>
    internal static string OrchestratorFeedRow(ProjectDetails project)
    {
        string name = project.Name.EscapeMarkup();
        string what = project.OrchestratorFeed.Value switch
        {
            "Actionable" => "parks and disputes, gate and run failures, a merge that stays failed, daemon "
                + "trouble, a reply to a pull request review you left, and any message from a person or another "
                + "node's window",
            "Transitions" => "the actionable band, plus task state changes, ideas logged or updated, and "
                + "claims or takeovers involving another node",
            "Everything" => "the transitions band, plus a run's own phase changes",
            _ => "a band this build does not recognize; it reads as wide as transitions",
        };
        return $"{project.OrchestratorFeed.Value.ToLowerInvariant().EscapeMarkup()} [dim]— {what}. Read it: "
            + $"h9k orchestrator feed --project {name}; change the band: h9k project set {name} "
            + "--orchestrator-feed actionable|transitions|everything[/]";
    }

    /// <summary>
    /// Whether the designer persona's review drives this project's running product, and where
    /// that answer came from (idea b9b09779, piece 3) — printed always, and on the same terms
    /// auto pr-review's row above is: this setting defaults to ON, so a bare "off" a reader could
    /// take for the platform's own initial state is exactly the confusion Decisions Log #161
    /// names. The row says which of the two it is and names the command that reverses it.
    /// </summary>
    internal static string DesignReviewDriveRow(ProjectDetails project, ReviewDriveSetting setting)
    {
        string name = project.Name.EscapeMarkup();
        string value = $"{setting.OnOff} [dim]({OriginNote(setting.Recorded)})[/]";
        return setting.Enabled
            ? $"{value} [dim]— a design review here stands the product up on the review checkout, walks the "
              + "changed user-facing flows, and cites a screenshot beside each finding it drove out. It "
              + "still needs a run skill on this project's ledger; with none the review is "
              + $"code-and-design-file only and says so. Turn it off:[/] h9k project set {name} "
              + "--design-review-drive off"
            : $"{value} [dim]— every design review here is code-and-design-file only: nothing starts this "
              + "project's app, and the report states that rather than leaving it assumed. Turn it on:[/] "
              + $"h9k project set {name} --design-review-drive on";
    }

    /// <summary>
    /// Whether a QA-persona review here may launch and drive the product (idea b9b09779, piece
    /// 2), with its origin printed the same way auto pr-review's row above prints one: "off" as
    /// the persona's own default and "off" as a choice somebody made are different facts. Off is
    /// the default, so this row is mostly reassurance — nothing on this machine gets started by a
    /// review unless somebody said so.
    /// </summary>
    internal static string QaReviewDriveRow(ProjectDetails project, ReviewDriveSetting setting)
    {
        string name = project.Name.EscapeMarkup();
        return setting.Enabled
            ? $"on [dim]({OriginNote(setting.Recorded)}) — a QA review may start this project's product "
              + "from its run skill on an ephemeral port, drive the changed flows through browser "
              + "automation, and put a screenshot beside each finding it supports. A project with no run "
              + $"skill drives nothing regardless. Turn it off:[/] h9k project set {name} --qa-review-drive off"
            : $"[dim]off ({OriginNote(setting.Recorded)}) — a QA review reads the diff and runs the "
              + "end-to-end tests and never launches the product; a verdict that needs the running "
              + "product comes back as a human walk-through instead. Let it drive: "
              + $"h9k project set {name} --qa-review-drive on[/]";
    }

    /// <summary>
    /// Whether this project's reviews read for the six security areas (idea 6be68ee2, phase two;
    /// idea b2a6f46c): the Security persona's own review appended to every pr-review's persona plan,
    /// and the same areas in the pre-PR Adversarial lens. Printed always on the same "off as a
    /// default and off as a choice are different facts" terms <see cref="AutoPrReviewRow"/> and
    /// <see cref="DesignReviewDriveRow"/> already state: this setting defaults to ON, so a bare
    /// "off" a reader could take for the platform's own initial state is exactly the confusion
    /// Decisions Log #161 names. Unlike those two, there is no "needs a run skill" caveat here —
    /// this persona never drives the product.
    /// </summary>
    internal static string SecurityReviewRow(ProjectDetails project, SecurityReviewSetting setting)
    {
        string name = project.Name.EscapeMarkup();
        string value = $"{setting.OnOff} [dim]({OriginNote(setting.Recorded)})[/]";
        return setting.IsOn
            ? $"{value} [dim]— every pr-review here is also reviewed for injection, secrets handling, "
              + "authentication and authorization, unsafe process, file, or network use, dependency "
              + "changes, and CI or release workflow changes, whatever the assignee declared, and every "
              + "pre-PR Adversarial review reads the diff for the same six areas (a review stage "
              + "composition with no Adversarial pass, ConformanceOnly or None, does no pre-PR security "
              + $"reading). Turn it off:[/] h9k project set {name} --security-review off"
            : $"{value} [dim]— pr-review here runs only the personas the assignee declared, and the "
              + "pre-PR Adversarial review does not read for the six security areas; nothing "
              + $"reviews for the classes of defect the Security persona hunts for. Turn it on:[/] "
              + $"h9k project set {name} --security-review on";
    }

    /// <summary>
    /// The challenge requirement's effective value and whether it is the default, printed always for the reason
    /// the rows around it print theirs: "on" as the platform's untouched default and "on" as a choice somebody
    /// made are different facts.
    /// </summary>
    internal static string RequireChallengeRow(ProjectDetails project)
    {
        ChallengeRequirement setting = project.ChallengeRequirementSetting;
        string name = project.Name.EscapeMarkup();
        string value = $"{setting.OnOff} [dim]({OriginNote(setting.Recorded)})[/]";
        return setting.IsOn
            ? $"{value}: [dim]h9k task publish refuses a draft with no usable challenge verdict on record "
              + "(run h9k task challenge <id> and read the verdict), unless the publisher states why with "
              + "--skip-challenge \"<reason>\". A pr-review task and a spike are never gated. Turn it off:[/] "
              + $"h9k project set {name} --require-challenge off"
            : $"{value}: [dim]h9k task publish asks for no challenge verdict here, and h9k task challenge still "
              + $"works. Turn it on:[/] h9k project set {name} --require-challenge on";
    }

    /// <summary>The feedback step setting, printed always: off is the platform's default and a task's own override outranks either value.</summary>
    internal static string FeedbackStepRow(ProjectDetails project)
    {
        string name = project.Name.EscapeMarkup();
        return project.TakesFeedbackStep
            ? "on: [dim]a task with blockers is held at its release point while the daemon checks the notes its blockers left against it, "
              + "released if they do not affect it, and refined, challenged once, and queued again if they do (parked for a person when "
              + "that cannot finish). A task overrides this with h9k task revise --feedback-step off. Turn it off:[/] "
              + $"h9k project set {name} --feedback-step off"
            : "off [dim](the default)[/]: [dim]tasks are released the moment their blockers finish. Turn it on:[/] "
              + $"h9k project set {name} --feedback-step on";
    }

    /// <summary>
    /// The claim gate's effective value and its origin, printed always — the same rule auto
    /// pr-review's row above follows, and for the same reason (Decisions Log #161): "off" as the
    /// platform's untouched default and "off" as a choice somebody made are different facts, and
    /// a row that renders them identically is how a setting goes unnoticed. Its default does not
    /// change here; only whether the row says which of the two it is.
    /// </summary>
    internal static string ClaimGateRow(ProjectDetails project, bool recorded)
    {
        string name = project.Name.EscapeMarkup();
        return project.ClaimGate == ClaimGate.Off
            ? $"[dim]off ({OriginNote(recorded)}) — assignment "
              + "inside Hall9k is the only claim rule; make the tracker's own assignment the go signal: "
              + $"h9k project set {name} --claim-gate tracker-assignee[/]"
            : "tracker-assignee [dim]— a task linked to a Jira card, a GitHub issue, or a Linear issue is claimed on this "
              + "install only while the tracker shows that item assigned to this install's own tracker "
              + "identity, so two teammates' installs cannot both run the same card (idea 64c75e43). "
              + "Satisfy it in one command with h9k task queue <id> --take, which takes an item nobody "
              + "holds; the gate itself is read-only, has no override flag, and a tracker that cannot be "
              + "read holds the claim[/]";
    }

    /// <summary>
    /// Whether the pre-approved merge gate may trust an empty check rollup as "this project has no
    /// CI" (security review idea 6be68ee2, daemon-consumers finding A), printed with its origin —
    /// the same "default and a chosen value read identically otherwise" reasoning
    /// <see cref="ClaimGateRow"/> states just above.
    /// </summary>
    internal static string CiPolicyRow(ProjectDetails project, bool recorded)
    {
        string name = project.Name.EscapeMarkup();
        return project.CiPolicy == CiPolicy.None
            ? "none [dim]— an empty check rollup, still empty past the checks-registration settle "
              + "window, is trusted and a pre-approved task merges past it, exactly as before this "
              + $"setting existed. Declare CI instead:[/] h9k project set {name} --ci required"
            : $"[dim]required ({OriginNote(recorded)}) — past the settle window, an empty check "
              + "rollup is never trusted as \"no CI\" on its own: a pre-approved task parks instead, "
              + "naming this command. Setting it does not by itself unpark an already-parked task; "
              + "merge that pull request by hand, or grant it another attempt with h9k pr resolve. If "
              + $"this project genuinely runs no CI:[/] h9k project set {name} --ci none";
    }

    /// <summary>
    /// How the daemon's pre-approved merge lands this project's pull requests, printed with its
    /// origin; read from either half of a settings change because it is a team field.
    /// </summary>
    internal static string MergeMethodRow(ProjectDetails project, bool recorded)
    {
        string name = project.Name.EscapeMarkup();
        return project.MergeMethod switch
        {
            { IsSemiLinear: true } =>
                "semi-linear [dim]: GitHub merges a pre-approved pull request with a merge commit, only once "
                + "its head contains the base branch's tip; the daemon rebases a branch behind its base itself, "
                + $"and parks naming h9k pr resolve <task> --rebase only when it cannot. Rebase-merge instead:[/] h9k project set {name} --merge-method rebase",
            { IsSquash: true } =>
                "squash [dim]: GitHub squash-merges a pre-approved pull request into one commit on the base, "
                + "titled with the pull request's title and number. Rebase-merge instead:[/] "
                + $"h9k project set {name} --merge-method rebase",
            _ =>
                $"rebase [dim]({OriginNote(recorded)}): GitHub rebase-merges a pre-approved pull request. "
                + $"To close each branch with a merge commit:[/] h9k project set {name} --merge-method semi-linear",
        };
    }

    /// <summary>
    /// Who answers a cooperative claim request (idea 202383dc, item 5) — the setting <c>h9k task
    /// take</c>'s own waiting message and <c>CooperativeTakeAttention</c>'s overdue line both quote
    /// implicitly, with no other CLI surface to check it against before this row (independent
    /// pre-PR review, cycle 5, adversarial lens, medium). <paramref name="recorded"/> carries the
    /// same "was this ever recorded" distinction <see cref="ClaimGateRow"/>'s own doc explains
    /// (Decisions Log #161): a project nobody has ever run <c>h9k project set --take-policy</c> on
    /// and one an operator explicitly set back to <c>auto</c> are different facts, and a row that
    /// renders them identically is how the choice goes unnoticed (independent pre-PR review,
    /// cycle 6, conformance lens, low).
    /// </summary>
    internal static string TakePolicyRow(ProjectDetails project, bool recorded) =>
        project.TakePolicy == TakePolicy.Ask
            ? "ask [dim]— every cooperative take request parks for this node's own human; answer with "
              + "h9k task grant / h9k task refuse --reason[/]"
            : $"[dim]auto ({OriginNote(recorded)}) — the holder's own node grants a cooperative take request "
              + $"on receipt when no run is live for the task, refuses otherwise; park it for a human "
              + $"instead: h9k project set {project.Name.EscapeMarkup()} --take-policy ask[/]";

    /// <summary>
    /// See <see cref="TakePolicyRow"/>'s own doc — the number of minutes that setting's own overdue
    /// wording actually means, and the identical "was this ever recorded" distinction
    /// <paramref name="recorded"/> carries: <c>TakeTimeoutMinutes</c> is an
    /// <c>Optional&lt;int?&gt;</c>, so an operator can explicitly reset it back to null the same
    /// way <c>TakePolicy</c> can be explicitly re-affirmed to <c>auto</c>, and a null read here
    /// must not silently collapse that into "nobody ever touched this" (class sweep off the
    /// TakePolicy fix, independent pre-PR review, cycle 6, conformance lens).
    /// </summary>
    internal static string TakeTimeoutRow(ProjectDetails project, bool recorded) =>
        project.TakeTimeoutMinutes is { } minutes
            ? $"{minutes} minute(s)"
            : $"[dim]{TaskTakeCommand.DefaultTakeTimeoutMinutes} minute(s) ({OriginNote(recorded)}) — override: "
              + $"h9k project set {project.Name.EscapeMarkup()} --take-timeout <minutes>[/]";

    /// <summary>
    /// The feed courier's own batching-wait ceiling for this project (idea 89471598, piece 3), the
    /// identical "was this ever recorded" distinction <see cref="TakeTimeoutRow"/> carries for its
    /// own nullable override.
    /// </summary>
    internal static string CourierMaxWaitRow(ProjectDetails project, bool recorded) =>
        project.CourierMaxWaitSeconds is { } seconds
            ? $"{seconds} second(s)"
            : $"[dim]{ProjectAggregate.DefaultCourierMaxWaitSeconds} second(s) ({OriginNote(recorded)}) — override: "
              + $"h9k project set {project.Name.EscapeMarkup()} --courier-max-wait <seconds>[/]";

    /// <summary>
    /// The model an orchestrator window for this project actually resolves to right now
    /// (<see cref="OrchestratorModel.ForProject"/>'s own chain), and which override in that chain
    /// is the one deciding it. Before this row existed, the only way to see the effective value
    /// was to cat the project's own recipes/settings.json or re-read config.json by hand
    /// (independent pre-PR review, cycle 3, conformance lens).
    /// </summary>
    internal static string OrchestratorModelRow(ProjectDetails project, OperatingSettings operatingSettings)
    {
        string resolved = OrchestratorModel.ForProject(project.OrchestratorModel, project.Model, operatingSettings);
        string origin = project.OrchestratorModel != AgentModel.Unknown
            ? "this project's own override"
            : project.Model != AgentModel.Unknown
                ? "this project's agent-dispatch model (h9k project set --model)"
                : "the node's own resolution (h9k config show)";
        return $"{resolved.EscapeMarkup()} [dim]— {origin}. Override: h9k project set "
            + $"{project.Name.EscapeMarkup()} --orchestrator-model <tier>[/]";
    }

    /// <summary>
    /// The effort an orchestrator window for this project actually resolves to right now
    /// (<see cref="OrchestratorEffort.ForProject"/>'s own chain), and which override in that chain
    /// is the one deciding it (task: the orchestrator window's effort becomes a rendered project
    /// and node setting). Unlike <see cref="OrchestratorModelRow"/>, there is no "project's own
    /// dispatch value" rung on this chain — see <see cref="OrchestratorEffort"/>'s own doc for why.
    /// </summary>
    internal static string OrchestratorEffortRow(ProjectDetails project, OperatingSettings operatingSettings)
    {
        AgentEffort resolved = OrchestratorEffort.ForProject(project.OrchestratorEffort, operatingSettings);
        string origin = project.OrchestratorEffort.IsWellFormed
            ? "this project's own override"
            : "the node's own resolution (h9k config show)";
        string resolvedDisplay = resolved.IsWellFormed ? resolved.Value : "(unset — the model's own default decides)";
        return $"{resolvedDisplay.EscapeMarkup()} [dim]— {origin}. Override: h9k project set "
            + $"{project.Name.EscapeMarkup()} --orchestrator-effort <level>[/]";
    }

    /// <summary>
    /// What the policy means today, said in the same words the option's own help does — a
    /// project bound to a policy nobody has looked at in months should not require re-reading
    /// h9k project set --help to remember what publishing a task will do. <c>none</c> carries its
    /// origin for the same reason auto pr-review's row does (Decisions Log #161): it is both the
    /// untouched default and the explicit "publish nothing externally", and a reader deciding
    /// whether to bind a board needs to know which of the two they are looking at.
    /// </summary>
    internal static string BacklogPolicyRow(ProjectDetails project, bool recorded)
    {
        string routing = project.BacklogRoutingGuidance.IsNotBlank()
            ? $" [dim](routing: {project.BacklogRoutingGuidance.EscapeMarkup()})[/]"
            : string.Empty;

        if (project.BacklogPolicy == BacklogPolicy.GitHubIssues)
        {
            return "github-issues [dim]— publishing authors a GitHub issue and links it, verified "
                + $"read-back included[/]{routing}";
        }

        if (project.BacklogPolicy == BacklogPolicy.Jira)
        {
            return "jira [dim]— publishing dispatches the same agent-mediated push h9k task "
                + $"push-to-jira does[/]{routing}";
        }

        if (project.BacklogPolicy == BacklogPolicy.Linear)
        {
            // Routing text is shown as the dead letter it is under this policy, not as guidance.
            string ignoredRouting = project.BacklogRoutingGuidance.IsNotBlank()
                ? $" [dim](routing ignored: {project.BacklogRoutingGuidance.EscapeMarkup()})[/]"
                : string.Empty;
            return "linear [dim](publishing creates the issue in the project's Linear team from this "
                + $"install and links it, verified read-back included)[/]{ignoredRouting}";
        }

        return $"[dim]none ({OriginNote(recorded)}) — publishing tracks nothing externally; set one: "
            + $"h9k project set {project.Name.EscapeMarkup()} --backlog github-issues|jira|linear[/]{routing}";
    }

    /// <summary>
    /// Which tracker wins by default when h9k task add is handed both a GitHub issue and a Jira
    /// card to adopt (task: a task may link to both a GitHub issue and a Jira card). Unknown
    /// carries its origin for the same reason the backlog policy's row does: it is both the
    /// untouched default and a deliberate "no default", and a reader deciding whether to set one
    /// needs to know which of the two they are looking at.
    /// </summary>
    internal static string PrimaryTrackerRow(ProjectDetails project, bool recorded)
    {
        string name = project.Name.EscapeMarkup();
        if (project.PrimaryTracker == WorkItemProvider.GitHub)
        {
            return "github [dim]— a task adopting both a GitHub issue and a Jira card makes the "
                + "issue primary by default: it alone keeps the claim gate, the branch key, publish, "
                + "closeout close, and every tracker write; the Jira card is shown and linked only[/]";
        }

        if (project.PrimaryTracker == WorkItemProvider.Jira)
        {
            return "jira [dim]— a task adopting both a GitHub issue and a Jira card makes the card "
                + "primary by default: it alone keeps the claim gate, the branch key, publish, "
                + "closeout close, and every tracker write; the GitHub issue is shown and linked only[/]";
        }

        return $"[dim]none ({OriginNote(recorded)}) — a task adopting both a GitHub issue and a "
            + "Jira card needs its own h9k task add --primary-tracker to say which wins; set a "
            + $"default: h9k project set {name} --primary-tracker github|jira[/]";
    }

    /// <summary>
    /// This project's own run ceiling (Decisions Log #140), labelled for what it counts — task
    /// runs, the node ceiling's own denomination (#111) — and stating the one thing a reader
    /// would otherwise have to work out: a run's review sessions are that run's own, so they do
    /// not count separately against this number. The pause reads as a pause, not as a zero.
    /// </summary>
    internal static string MaxParallelTasksRow(ProjectDetails project) => project.MaxParallelTasks switch
    {
        null => "[dim]not capped — this project fills whatever the node ceiling "
            + "(h9k config show) and other projects' activity leave free. Cap it: "
            + $"h9k project set {project.Name.EscapeMarkup()} --max-parallel-tasks 1[/]",
        0 => "[yellow]0 — paused[/] [dim]— its ready tasks are held even while this node sits idle, and "
            + "nothing raises the cap on its own. Runs already live finish normally. Resume it: "
            + $"h9k project set {project.Name.EscapeMarkup()} --max-parallel-tasks <n>[/]",
        int cap => $"{cap} [dim]— at most {cap} of this project's task runs are live at once; a ceiling, never a "
            + "reservation, so nothing is held free for it. A run's own review sessions do not count "
            + "separately (they are that run's, bounded by h9k config show's session cap per run)[/]",
    };

    /// <summary>
    /// Which tier this project's ready work competes in for a free dispatch slot (Decisions Log
    /// #141), stating the one thing a reader would otherwise have to work out: the default tier is
    /// not a lack of scheduling — it is the rotation, which is starvation-proof on its own — and a
    /// higher tier releases itself, unlike the cap of 0 immediately above it in this pane.
    /// </summary>
    internal static string PriorityRow(ProjectDetails project) => project.Priority switch
    {
        { } tier when tier == ProjectPriority.High =>
            "[yellow]high — focus[/] [dim]— this project wins every free slot over lower tiers while it has "
            + "ready work, and releases itself the moment its queue drains: nothing to remember, unlike a "
            + "pause. Nothing preempts — runs already live finish regardless[/]",
        { } tier when tier == ProjectPriority.Low =>
            "[yellow]low — background[/] [dim]— this project takes a free slot only when no normal- or "
            + "high-tier project has ready work, so a standing queue elsewhere can hold it indefinitely: "
            + $"h9k project set {project.Name.EscapeMarkup()} --priority normal[/]",
        { } tier when tier == ProjectPriority.Normal =>
            "[dim]normal — the default. Free slots rotate: whichever eligible project has gone longest "
            + "without a dispatch takes the next one; which of its own tasks takes it is decided by rank "
            + "then oldest assignment. Focus on this project "
            + $"instead: h9k project set {project.Name.EscapeMarkup()} --priority high[/]",
        var tier =>
            $"[yellow]{tier.Value.EscapeMarkup()} — unrecognized[/] [dim]— recorded by a build that knew a "
            + "tier this one does not, so it is scheduled as normal rather than guessed at. Set one this "
            + $"build knows: h9k project set {project.Name.EscapeMarkup()} --priority normal[/]",
    };

    /// <summary>
    /// Whether true closeout closes a task's linked GitHub issue, and when (task: a task's linked
    /// GitHub issue is closed at true closeout under a configurable rule), stating the one thing a
    /// reader would otherwise have to work out: the default waits for every linked task, not just
    /// this one, and an explicit override on any single one of them decides it at the last one.
    /// <c>when-all-tasks-close</c> carries its origin rather than being labelled "the default"
    /// flatly (Decisions Log #161): <c>--close-linked-issue default</c> records exactly that value
    /// as a choice, and a row that calls a typed answer the default is guessing at provenance
    /// (AGENTS.md). The other rules can only have been recorded, so they say nothing about origin.
    /// </summary>
    internal static string CloseLinkedIssueRow(ProjectDetails project, bool recorded) => project.CloseLinkedIssue switch
    {
        { } rule when rule == CloseLinkedIssueRule.OnCloseout =>
            "on-closeout [dim]— every task's linked GitHub issue closes in the same step as its own "
            + "merge note, unconditionally. A never-close label or a task's own --close-linked-issue "
            + "override still applies[/]",
        { } rule when rule == CloseLinkedIssueRule.Never =>
            "[dim]never — the merge note is posted, and the issue is never closed here (the right "
            + "choice for an epic, a PRD, or an ADR). Close automatically on merge: h9k project set "
            + $"{project.Name.EscapeMarkup()} --close-linked-issue on-closeout[/]",
        { } rule when rule == CloseLinkedIssueRule.WhenAllTasksClose =>
            $"[dim]when-all-tasks-close ({OriginNote(recorded)}). The merge note is posted every time; the issue "
            + "closes only once every task linked to it has itself reached true closeout or been "
            + "abandoned, decided fresh at the last one across every linked task's own recorded rule[/]",
        var rule =>
            $"[yellow]{rule.Value.EscapeMarkup()} — unrecognized[/] [dim]— recorded by a build that knew a "
            + "rule this one does not, so the issue is left open rather than guessed at. Set one this "
            + $"build knows: h9k project set {project.Name.EscapeMarkup()} --close-linked-issue default[/]",
    };

    /// <summary>
    /// The retired session-denominated ceiling, shown only where there is a retirement to name:
    /// a project that recorded a value under the old <c>--max-parallel</c> and has not set the
    /// runs-denominated cap since. The old value is not carried over — nothing ever enforced it —
    /// so this row is the migration, said where the operator who set it will read it.
    /// </summary>
    internal static string? RetiredMaxParallelAgentsRow(ProjectDetails project) =>
        project.MaxParallelTasks is null
        && project.MaxParallelAgents != ProjectAggregate.LegacyMaxParallelAgentsDefault
            ? $"[yellow]{project.MaxParallelAgents} — retired[/] [dim]— recorded in agent sessions by the old "
                + "--max-parallel, which nothing ever enforced. It is retired rather than converted, so this "
                + "project is uncapped until you set the runs-denominated ceiling: "
                + $"h9k project set {project.Name.EscapeMarkup()} --max-parallel-tasks <n>[/]"
            : null;

    /// <summary>
    /// One of the four review-cycle caps (task: the review cycle caps become settable at three
    /// levels): this project's own override when set, else the resolution chain underneath it —
    /// this project outranks the node, and a task override outranks this project in turn.
    /// </summary>
    private static string ReviewCapRow(ProjectDetails project, int? projectOverride, string optionName) => projectOverride is { } value
        ? value.ToString()
        : $"[dim]not set — the node decides (h9k config show), unless a task overrides it. Set one: "
          + $"h9k project set {project.Name.EscapeMarkup()} --{optionName} <N>[/]";

    /// <summary>
    /// This project's own review stage composition override when set, else the resolution chain
    /// underneath it (task: the review pipeline's stage composition becomes configuration
    /// recorded per run) — this project outranks the node, and a task override outranks this
    /// project in turn. The <c>ReviewCapRow</c> shape, applied to the closed-set string instead
    /// of an int.
    /// </summary>
    private static string ReviewStageCompositionRow(ProjectDetails project) => project.ReviewStageComposition is { } value
        ? value.Value.EscapeMarkup()
        : $"[dim]not set — the node decides (h9k config show), unless a task overrides it. Set one: "
          + $"h9k project set {project.Name.EscapeMarkup()} --review-stage-composition <COMPOSITION>[/]";

    private static void WriteTasks(ProjectDetails project, IReadOnlyList<TaskStatusRow> rows)
    {
        string name = project.Name.EscapeMarkup();
        if (rows.Count == 0)
        {
            AnsiConsole.MarkupLine(
                $"\n[bold]Tasks[/] [dim]none yet. Queue one:[/] h9k task add --project {name} "
                + "--objective \"…\" --criteria \"…\"");
            return;
        }

        AnsiConsole.MarkupLine($"\n[bold]Tasks[/] {TaskRollup.From(rows).Summary()}");

        // Newest first: h9k project show is an orientation pane, and the freshest tasks
        // are what the person asking "what is this project up to" wants first.
        List<TaskStatusRow> newest = [.. rows.OrderByDescending(row => row.AddedAt).Take(RecentTasks)];

        AnsiConsole.Write(TaskTable(newest, AnsiConsole.Profile.Width, DateTimeOffset.UtcNow));

        int held = rows.Count - newest.Count;
        AnsiConsole.MarkupLine(held > 0
            ? $"[dim]Showing the {newest.Count} newest of {rows.Count}; {held} held back — all of them:[/] "
              + $"h9k task list --project {name} --all --include-archived"
            : $"[dim]All {rows.Count} of this project's tasks. Filter them with:[/] "
              + $"h9k task list --project {name} --state <state>");
    }

    /// <summary>
    /// The pane's task list: the same columns h9k task list shows for one project, with the
    /// objective truncated to exactly the width the fixed columns leave it so a row never wraps,
    /// and each row's summary line underneath it. Built apart from the query so the layout can be
    /// rendered and measured.
    /// </summary>
    internal static IRenderable TaskTable(IReadOnlyList<TaskStatusRow> rows, int consoleWidth, DateTimeOffset now)
    {
        string[] ages = [.. rows.Select(row => $"[dim]{row.AgeMarkup(now)}[/]")];
        return TaskRowLayout.Render(
            rows,
            [
                new TaskColumn("Id", [.. rows.Select(row => row.IdMarkup)]),
                new TaskColumn("Status", [.. rows.Select(row => row.StateMarkup)]),
                new TaskColumn("Type", [.. rows.Select(row => row.TypeMarkup)]),
            ],
            [
                new TaskColumn("Attention", [.. rows.Select(row => row.AttentionMarkup)]),
                new TaskColumn("Added", ages),
                new TaskColumn("PR", [.. rows.Select(row => row.PullRequestMarkup)]),
            ],
            [.. rows.Select(row => row.SummaryMarkup)],
            consoleWidth,
            headers: true);
    }
}
