using System.ComponentModel;
using Hall9k.Cli.Infrastructure;
using Hall9k.Cli.Orchestrator;
using Hall9k.Cli.ProjectHomes;
using Hall9k.Connectors.Identity;
using Hall9k.Connectors.Ledger;
using Hall9k.Connectors.Trust;
using Hall9k.Connectors.WorkItems;
using Hall9k.Connectors.Worktrees;
using Hall9k.Domain.Infrastructure.Bootstrap;
using Hall9k.Domain.Features.Connection;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Events;
using Hall9k.Domain.Features.Project.Handlers;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Infrastructure.Storage;
using Hall9k.Domain.Shared.Exceptions;
using JasperFx.Events;
using Marten;
using Marten.Events;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Hall9k.Cli.Commands;

public sealed class ProjectAddCommand : Hall9kAsyncCommand<ProjectAddCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandOption("--name <NAME>")]
        [Description("Project name (used to reference the project in task commands)")]
        public string Name { get; init; } = string.Empty;

        [CommandOption("--repo <PATH>")]
        [Description(
            "Local repository path the daemon creates worktrees from. Optional, and rarely what you "
            + "want: with --repo-url the project's home materialises its own bare clone and records "
            + "that. Pass this only to register against a repository that already exists here, which "
            + "leaves the home's repo/ unmaterialised.")]
        public string? RepositoryPath { get; init; }

        [CommandOption("--repo-url <URL>")]
        [Description("Remote git URL (provider-agnostic). The home's repo/ is bare-cloned from it.")]
        public string? RepositoryUrl { get; init; }

        [CommandOption("--base-branch <BRANCH>")]
        [Description("Branch task branches are created from, and the branch repo/dev is checked out on (default: main)")]
        public string? BaseBranch { get; init; }

        [CommandOption("--home <PATH>")]
        [Description(
            "Where this project lives on disk — the directory holding the generated AGENTS.md, "
            + "repo/, ideas/, tasks/ and skills/ (default: ~/.hall9k/projects/<name>). The location "
            + "is yours to choose; the shape inside it is the platform's and is identical on every "
            + "machine, which is what lets a session started in it bootstrap itself.")]
        public string? Home { get; init; }

        [CommandOption("--no-home")]
        [Description(
            "Register the project without creating a home directory. For a project whose files are "
            + "somewhere this recipe should not touch, so it requires --repo: with no home there is "
            + "nowhere for a bare clone to go, and nothing to cut worktrees from. h9k project init "
            + "gives the project a home later.")]
        public bool NoHome { get; init; }

        [CommandOption("--reactivate-archived")]
        [Description(
            "When --name already names an archived project (h9k project remove), reactivate it in "
            + "place instead of registering a new one — same id, settings, tasks, ideas, and home; "
            + "the daemon's sweeps resume for it. Selects the 'yes' answer to the interactive prompt "
            + "this collision otherwise asks, so a non-interactive run never hangs on it.")]
        public bool ReactivateArchived { get; init; }

        [CommandOption("--rename-archived-to <NEW_NAME>")]
        [Description(
            "When --name already names an archived project, rename the archived one to NEW_NAME "
            + "first — freeing --name for this registration — then register as normal. Selects the "
            + "'rename' answer to the interactive prompt this collision otherwise asks.")]
        public string? RenameArchivedTo { get; init; }

        [CommandOption("--invite <TOKEN>")]
        [Description(
            "A single-use secret from h9k node invite or h9k project invite, handed straight to the "
            + "join this command runs right after registering — one command both registers and "
            + "joins. Only needed on a project someone else already owns: registering, then being "
            + "told the owner, then pasting their invite here (or later with h9k project join <name> "
            + "--invite <token>) is the flow a newcomer meets. The first owner of a brand-new project "
            + "needs none of this — that join still just establishes its own root. Pass '-' to read "
            + "the secret from stdin instead of argv; passing it directly still works but prints a "
            + "one-line warning.")]
        public string? Invite { get; init; }
    }

    protected override async Task<int> ExecuteAsync(Settings settings, CancellationToken cancellationToken)
    {
        RequireExclusiveArchivedCollisionFlags(settings);

        string? invite = await InviteTokenInput.ResolveAsync(settings.Invite, cancellationToken);

        using var store = CliStore.Open();
        await using IDocumentSession session = store.LightweightSession();

        string name = settings.Name;
        // Case-insensitive, matching ProjectResolver's own OrdinalIgnoreCase name matching: an
        // archived 'Hall9k' must be found by --name hall9k the same way h9k project reactivate
        // Hall9k would find it, or this collision silently registers a second, ambiguous project
        // instead of offering reactivation or rename.
        IReadOnlyList<ProjectDetails> allProjects = await session.Query<ProjectDetails>().ToListAsync(cancellationToken);
        ProjectDetails? existing = allProjects.FirstOrDefault(
            p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        string? homeOverride = null;
        string? pendingRenameMessage = null;

        RequireArchivedCollisionTargetExists(existing, settings, name);

        if (existing is not null)
        {
            if (!existing.IsArchived)
            {
                throw new DomainConflictException($"A project named '{name}' already exists.");
            }

            ArchivedCollisionOutcome outcome = await HandleArchivedCollisionAsync(session, existing, settings, cancellationToken);
            if (outcome.ExitCode is { } exitCode)
            {
                return exitCode;
            }

            homeOverride = outcome.HomeOverride;
            pendingRenameMessage = outcome.PendingMessage;
        }

        Registration registration = await RegisterAsync(
            session, settings, homeOverride, pendingRenameMessage, invite, unattended: false, cancellationToken);
        return registration.ExitCode;
    }

    /// <summary>What registering one project produced: the exit code h9k project add returns, the project's id and the
    /// repository path it was registered against, the join that ran right behind it, and, when building the home
    /// failed, what each failed step said (null when none did).</summary>
    internal sealed record Registration(int ExitCode, Guid ProjectId, string RepositoryPath, JoinAttempt Join, string? HomeFailure = null);

    /// <summary>
    /// Registers the project <paramref name="settings"/> describes, builds its home, asks for its run
    /// skill, and attempts its join, the part of <c>h9k project add</c> after any archived-name collision
    /// is resolved. <paramref name="unattended"/> is the batch caller's (<c>h9k solution join</c>) mode:
    /// it never prompts for an invite token and leaves the join's report, and the orchestrator hint a
    /// single add ends with, to the caller, who has the whole batch to report.
    /// </summary>
    internal static async Task<Registration> RegisterAsync(
        IDocumentSession session, Settings settings, string? homeOverride, string? pendingRenameMessage,
        string? invite, bool unattended, CancellationToken cancellationToken)
    {
        string name = settings.Name;

        if (settings.RepositoryPath.IsBlank() && settings.RepositoryUrl.IsBlank())
        {
            throw new DomainValidationException(
                "A project needs somewhere to get its code from: pass --repo-url so the home can "
                + "bare-clone it, or --repo to register against a repository that already exists here.");
        }

        // Without a home there is no repo/ for a clone to land in, so the repository path can only
        // come from --repo. Left unchecked, the path would be composed from an empty home and
        // recorded as the relative 'repo/<name>.git', which the daemon resolves against its own
        // working directory rather than against anything that exists.
        if (settings.NoHome && settings.RepositoryPath.IsBlank())
        {
            throw new DomainValidationException(
                "--no-home leaves this project no directory of its own, so there is nowhere for the "
                + "home's repo/ to be cloned into and nothing for the daemon to cut worktrees from. "
                + "Pass --repo <path> to register against a repository that already exists here, or "
                + "drop --no-home and let the home hold the clone.");
        }

        // Ambient (no account pinned): no GitHub connection is confirmed yet at genesis, so there
        // is no account for ProjectGitHubClient to resolve and run this as — the identical reason
        // DispatchLoop's own daemon-start bootstrap uses the same ambient reader.
        GhIdentityReader ghIdentityReader = ProjectGitHubClient.AmbientIdentityReader(Environment.CurrentDirectory);
        BootstrapContext context = await NodeBootstrap.EnsureAsync(session, cancellationToken, ghIdentityReader);

        // Read again right here rather than trusting whatever this connection carried from an
        // earlier bootstrap: an install that only just ran 'gh auth login' since its genesis
        // bootstrap should not stay refused forever over a stale unconfirmed identity (idea
        // 202383dc, A2b, item 1). The live read's own return value is what actually gates below,
        // not a re-read of the connection afterward — on a brand-new install this is the very same
        // call that just started the connection's stream a moment ago, unsaved, and a re-read would
        // find nothing there yet (the identical reason ProjectJoinCommand.RunAsync flushes before
        // aggregating), which would misread a fully-authenticated gh as unconfirmed. Falling back
        // to whatever the connection already carries covers the opposite case: gh being briefly
        // unreachable must not un-confirm an install that already has a real account on file.
        bool confirmedLive = await NodeBootstrap.RefreshGitHubIdentityAsync(session, context.ConnectionId, cancellationToken, ghIdentityReader);
        ConnectionDetails? githubConnection = await session.LoadAsync<ConnectionDetails>(context.ConnectionId, cancellationToken);
        RequireConfirmedGitHubAccount(confirmedLive || githubConnection?.GitHubAccountId is not null);

        // The home is resolved before registration because the repository path may come out of
        // it: with a remote and no --repo, the repository the daemon cuts worktrees from IS the
        // bare clone inside the home, and recording anything else would leave the two disagreeing.
        string? homeSetting = homeOverride ?? settings.Home;
        ProjectHome home = settings.NoHome
            ? ProjectHome.None
            : ProjectHome.Parse(homeSetting.IsNotBlank()
                ? Path.GetFullPath(homeSetting)
                : ProjectHomePaths.DefaultFor(name));

        string repositoryPath = settings.RepositoryPath.IsNotBlank()
            ? Path.GetFullPath(settings.RepositoryPath)
            : ProjectHomePaths.BareRepository(home.Value, name);

        await ProjectHomeClaims.EnsureUnclaimedAsync(
            session, projectId: Guid.Empty, home.Value, repositoryPath, cancellationToken);

        Guid projectId = DomainId.New();

        // Every newly registered project skips permission prompts from its very first run (Windows
        // field report, 2026-08-31: a project that started with prompts live killed every headless
        // dispatch on it, diagnosable only from the transcript). There is deliberately no flag to
        // register with prompts left live — an operator who wants that reverts it the normal way,
        // h9k project set <name> --skip-permissions false, after registration. Amends Decisions Log
        // #9's per-project opt-in to a per-project opt-out at registration (log #181).
        ProjectRegistered registered = ProjectDecider.Register(
            projectId,
            context.OwnerId,
            context.ConnectionId,
            name,
            repositoryPath,
            settings.RepositoryUrl.IsBlank() ? null : GitRemoteUrl.Parse(settings.RepositoryUrl),
            settings.BaseBranch,
            DateTimeOffset.UtcNow,
            home,
            skipPermissions: true);
        session.Events.StartStream<ProjectAggregate>(projectId, registered);

        try
        {
            await session.SaveChangesAsync(cancellationToken);
        }
        catch (EventStreamUnexpectedMaxEventIdException)
        {
            throw new DomainConflictException(
                $"'{name}'s archived collision changed while registering — check h9k project list "
                + "--include-archived and retry.");
        }

        await Doorbell.RingAsync($"project-added:{projectId}", cancellationToken);

        // Printed only now, after the rename and this registration committed together in the one
        // SaveChangesAsync above — printing it the moment it was appended (as an earlier version of
        // this method did) reported a rename as done while it was still an uncommitted, discardable
        // in-memory event, which is exactly the outcome this method had not yet observed (independent
        // pre-PR review, cycle 1, conformance lens).
        if (pendingRenameMessage is not null)
        {
            AnsiConsole.MarkupLine(pendingRenameMessage);
        }

        AnsiConsole.MarkupLine($"[green]Project '{name.EscapeMarkup()}' registered.[/] Id: [dim]{projectId}[/]");

        if (!home.HasValue)
        {
            AnsiConsole.MarkupLine(
                $"[dim]No home created (--no-home). Give it one later:[/] h9k project init {name.EscapeMarkup()}");
            await AskForRunSkillAsync(session, projectId, name, context.OwnerId, cancellationToken);
            JoinAttempt noHomeJoin = await JoinRegisteredAsync(
                session, projectId, name, repositoryPath, invite, unattended, cancellationToken);
            return new Registration(ExitCodes.Ok, projectId, repositoryPath, noHomeJoin);
        }

        // The home is built after the registration lands rather than before it, so a half-made
        // directory never outlives a registration that failed — and so the recipe renders
        // AGENTS.md from the project as recorded rather than from the command line as typed.
        //
        // --repo says the repository to dispatch from already exists elsewhere, and the option
        // promises the home's repo/ is left unmaterialised. A clone made here anyway would be a
        // second copy nothing ever cuts a worktree from, which is the decoration project init
        // exists to avoid leaving behind.
        ProjectDetails project = (await session.LoadAsync<ProjectDetails>(projectId, cancellationToken))!;
        IReadOnlyList<ProjectHomeStep> steps = await ProjectHomeRecipe.BuildAsync(
            home.Value, project, cancellationToken, materialiseRepository: settings.RepositoryPath.IsBlank());
        bool ok = ProjectHomeRecipe.Report(steps);

        await AskForRunSkillAsync(session, projectId, name, context.OwnerId, cancellationToken);
        JoinAttempt join = await JoinRegisteredAsync(
            session, projectId, name, repositoryPath, invite, unattended, cancellationToken);

        if (!unattended)
        {
            AnsiConsole.MarkupLine(OrchestratorPointer.ForProject(name));
        }

        string? homeFailure = ok
            ? null
            : string.Join("; ", steps.Where(step => step.Outcome == ProjectHomeOutcome.Failed).Select(step => step.Message));
        return new Registration(ok ? ExitCodes.Ok : ExitCodes.Error, projectId, repositoryPath, join, homeFailure);
    }

    /// <summary>
    /// Asks for this project's run skill (idea b9b09779, piece 4), so registration gets one
    /// without anybody having to know the command. Only the ask is recorded: composing the skill
    /// means reading the repository, and that is the daemon's sweep's job.
    /// <para>
    /// Appended AFTER the home has been built, not alongside the registration itself. A request
    /// committed before the bare clone and repo/dev exist is a request the sweep can land on
    /// mid-clone, where an absent or half-checked-out tree is indistinguishable from a broken
    /// home: the tick either consumed the request with a failure telling the operator to repair a
    /// home that finished fine a minute later, or surveyed a partly-written tree and recorded a
    /// finding about files that simply had not landed yet (independent pre-PR review, cycle 1,
    /// both lenses). The daemon's own <c>RunSkillCheckoutGrace</c> covers what this ordering
    /// cannot, which is every other way a checkout can be briefly absent.
    /// </para>
    /// <para>
    /// A home-less registration (--no-home) still asks, and the sweep records the honest "no
    /// checkout to read" failure naming h9k project init rather than this command guessing at
    /// whether the operator will ever give it one.
    /// </para>
    /// <para>
    /// Best-effort and never fatal, the same reasoning <see cref="TryJoinAsync"/> records for
    /// itself: the registration above already committed, so reporting the whole of h9k project
    /// add as failed over an ask that one command re-makes would misdescribe what happened. It
    /// says so instead, and names that command.
    /// </para>
    /// </summary>
    private static async Task AskForRunSkillAsync(
        IDocumentSession session, Guid projectId, string name, Guid ownerId, CancellationToken cancellationToken)
    {
        try
        {
            session.Events.Append(
                projectId, ProjectDecider.RequestRunSkillDiscovery(projectId, ownerId, DateTimeOffset.UtcNow));
            await session.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AnsiConsole.MarkupLine(
                $"[yellow]Registered, but could not ask for a run skill:[/] {exception.Message.EscapeMarkup()} "
                + $"Ask with: h9k project set {name.EscapeMarkup()} --discover-run-skill");
        }
    }

    /// <summary>
    /// Joins the freshly registered project the way the caller's mode asks: an attended
    /// <c>h9k project add</c> reports the join as <see cref="TryJoinAsync(IDocumentSession,Guid,string,string,string?,CancellationToken)"/>
    /// does; an unattended batch caller gets the attempt back to report itself, with no prompt.
    /// </summary>
    private static async Task<JoinAttempt> JoinRegisteredAsync(
        IDocumentSession session, Guid projectId, string name, string repositoryPath, string? invite, bool unattended,
        CancellationToken cancellationToken)
    {
        if (unattended)
        {
            return await AttemptJoinAsync(
                session, projectId, name, repositoryPath, invite,
                new GitLedger(new ConsoleWorktreeLogger<GitLedger>()), new NodeKeyStore(), new ProjectGitHubAccessMirror(),
                new GitLedgerChainReader(), promptForInviteToken: null, cancellationToken);
        }

        await TryJoinAsync(session, projectId, name, repositoryPath, invite, cancellationToken);
        return JoinAttempt.Reported;
    }

    /// <summary>
    /// Runs h9k project join on the freshly registered project, once its repository actually
    /// exists locally for A1 to fetch and push against (idea 202383dc, A2a: "project add runs join
    /// when the repository is reachable and says so when it could not"). Best-effort and never
    /// fatal to this command: the project registration above already committed, and a join that
    /// fails here (ssh-keygen unavailable, the repository not yet pushable) is exactly the
    /// "says so when it could not" case, not a reason to report the whole registration as failed.
    /// <paramref name="invite"/> (task: "a newcomer who registers a project whose ledger already
    /// has an owner...") is handed straight to that join: with one, this call runs exactly the
    /// --invite path; with none, a ledger that already has a real owner defers rather than minting
    /// this install a second one, the identical decision h9k project join makes on its own.
    /// </summary>
    private static Task TryJoinAsync(
        IDocumentSession session, Guid projectId, string name, string repositoryPath, string? invite,
        CancellationToken cancellationToken) =>
        TryJoinAsync(
            session, projectId, name, repositoryPath, invite,
            new GitLedger(new ConsoleWorktreeLogger<GitLedger>()), new NodeKeyStore(), new ProjectGitHubAccessMirror(),
            new GitLedgerChainReader(),
            AnsiConsole.Profile.Capabilities.Interactive ? ProjectJoinCommand.PromptForInviteTokenFromConsole : null,
            cancellationToken);

    /// <summary>The ledger-seamed overload, so a test can prove --invite actually reaches
    /// ProjectJoinCommand.RunAsync without touching git or a network (Brian's 2026-09-13 testing
    /// rule) — the identical seam ProjectJoinCommand.RunAsync's own overloads already use. Opts out
    /// of the chain reader and the console prompt, the same way ProjectJoinCommand.RunAsync's own
    /// ledger-seamed overload does for every pre-existing test above it.</summary>
    internal static Task TryJoinAsync(
        IDocumentSession session, Guid projectId, string name, string repositoryPath, string? invite,
        ILedger ledger, NodeKeyStore keyStore, ProjectGitHubAccessMirror githubAccess, CancellationToken cancellationToken) =>
        TryJoinAsync(
            session, projectId, name, repositoryPath, invite, ledger, keyStore, githubAccess,
            chainReader: null, promptForInviteToken: null, cancellationToken);

    /// <summary>The full overload, wiring a real <see cref="ILedgerChainReader"/> and the console
    /// prompt through to <see cref="ProjectJoinCommand.RunAsync(IDocumentSession,ProjectDetails,string?,string?,string?,ILedger,NodeKeyStore,ProjectGitHubAccessMirror,ILedgerChainReader?,ILedgerCommitReader?,Func{string?}?,CancellationToken)"/>
    /// so h9k project add's own join asks for the invite token on the spot exactly as a standalone
    /// h9k project join does, and records the project key the same way too (independent pre-PR
    /// review, cycle 1, conformance and adversarial lenses, both medium).</summary>
    internal static async Task TryJoinAsync(
        IDocumentSession session, Guid projectId, string name, string repositoryPath, string? invite,
        ILedger ledger, NodeKeyStore keyStore, ProjectGitHubAccessMirror githubAccess,
        ILedgerChainReader? chainReader, Func<string?>? promptForInviteToken, CancellationToken cancellationToken)
    {
        JoinAttempt attempt = await AttemptJoinAsync(
            session, projectId, name, repositoryPath, invite, ledger, keyStore, githubAccess, chainReader,
            promptForInviteToken, cancellationToken);

        switch (attempt)
        {
            case { RepositoryUnreachable: true }:
                AnsiConsole.MarkupLine(
                    $"[dim]Not joined yet — {repositoryPath.EscapeMarkup()} is not reachable. Once it is: "
                    + $"h9k project join {name.EscapeMarkup()}"
                    + (invite.IsNotBlank() ? " --invite <secret>" : string.Empty) + "[/]");
                break;
            case { Failure: { } failure }:
                AnsiConsole.MarkupLine(
                    $"[yellow]Registered, but could not join yet:[/] {failure.EscapeMarkup()} Retry with: "
                    + $"h9k project join {name.EscapeMarkup()}"
                    + (invite.IsNotBlank() ? " --invite <secret>" : string.Empty));
                break;
            case { Project: { } project, Outcome: { } outcome }:
                ProjectJoinCommand.Report(project, outcome);
                break;
        }
    }

    /// <summary>
    /// The join <see cref="TryJoinAsync(IDocumentSession,Guid,string,string,string?,ILedger,NodeKeyStore,ProjectGitHubAccessMirror,ILedgerChainReader?,Func{string?}?,CancellationToken)"/>
    /// runs, with its outcome returned instead of printed or swallowed, so a caller that joins many
    /// projects can report each one itself. Never throws for a join that did not finish.
    /// </summary>
    internal static async Task<JoinAttempt> AttemptJoinAsync(
        IDocumentSession session, Guid projectId, string name, string repositoryPath, string? invite,
        ILedger ledger, NodeKeyStore keyStore, ProjectGitHubAccessMirror githubAccess,
        ILedgerChainReader? chainReader, Func<string?>? promptForInviteToken, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(repositoryPath))
        {
            return JoinAttempt.Unreachable;
        }

        try
        {
            ProjectDetails project = (await session.LoadAsync<ProjectDetails>(projectId, cancellationToken))!;
            ProjectJoinCommand.JoinOutcome outcome = await ProjectJoinCommand.RunAsync(
                session, project, claimedOwnerOverride: null, invite, fromProject: null, ledger, keyStore, githubAccess,
                chainReader, commitReader: null, promptForInviteToken, cancellationToken);
            return new JoinAttempt(project, outcome, Failure: null, RepositoryUnreachable: false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new JoinAttempt(Project: null, Outcome: null, exception.Message, RepositoryUnreachable: false);
        }
    }

    /// <summary>
    /// What one attempt to join a freshly registered project came to. <see cref="Reported"/> is the
    /// attended caller's, whose own printing already said everything there is to say.
    /// </summary>
    internal sealed record JoinAttempt(
        ProjectDetails? Project, ProjectJoinCommand.JoinOutcome? Outcome, string? Failure, bool RepositoryUnreachable)
    {
        public static readonly JoinAttempt Reported = new(null, null, null, false);

        public static readonly JoinAttempt Unreachable = new(null, null, null, true);

        /// <summary>Whether the join wrote this node's claim: it finished and was not deferred for want of an invite.</summary>
        public bool Joined => Outcome is { Deferred: false };
    }

    /// <summary>
    /// What resolving a collision with an archived project's name decided. <see cref="ExitCode"/>
    /// set means the caller should stop right here (reactivation registers nothing new); unset
    /// means the collision is resolved (a rename has been appended, unsaved, onto the archived
    /// project's own stream) and the caller should carry on registering the new project under the
    /// originally requested name — <see cref="HomeOverride"/> is the home path that registration
    /// must use instead of <c>Settings.Home</c> when the rename could not free the default one (see
    /// <see cref="RequireHomeAwayFromArchivedDefault"/>), and <see cref="PendingMessage"/> is the
    /// rename's own success line, printed by the caller only once the new registration's own
    /// <c>SaveChangesAsync</c> — which is what actually commits this rename — has succeeded.
    /// </summary>
    private sealed record ArchivedCollisionOutcome(int? ExitCode, string? HomeOverride, string? PendingMessage);

    /// <summary>
    /// A collision with an archived project's name: reactivate it in place, rename it to free the
    /// name, or refuse and name the three choices — a flag selects one non-interactively, and an
    /// interactive session with neither flag is asked (task: a project can be archived, listed as
    /// archived, reactivated, and renamed).
    /// </summary>
    private static async Task<ArchivedCollisionOutcome> HandleArchivedCollisionAsync(
        IDocumentSession session, ProjectDetails existing, Settings settings, CancellationToken cancellationToken)
    {
        // Fenced against this read (independent pre-PR review, cycle 1: conformance and adversarial
        // lenses, both high): the interactive prompt below can sit open for as long as an operator
        // takes to answer it, and a purge scheduled in that window must not be silently reactivated
        // past — the same hazard ProjectReactivateCommand's own fence closes, open here too because
        // SchedulePurge is a second writer on this same stream.
        StreamState? fence = await session.Events.FetchStreamStateAsync(existing.Id, cancellationToken)
            ?? throw new DomainNotFoundException($"No project {existing.Id}.");
        ProjectAggregate archived = await session.Events.AggregateStreamAsync<ProjectAggregate>(
                existing.Id, version: fence.Version, token: cancellationToken)
            ?? throw new DomainNotFoundException($"No project {existing.Id}.");

        if (settings.ReactivateArchived)
        {
            return new ArchivedCollisionOutcome(await ReactivateInPlaceAsync(session, archived, existing, fence, settings, cancellationToken), null, null);
        }

        if (settings.RenameArchivedTo.IsNotBlank())
        {
            // Fails loudly before anything is appended or printed, rather than letting the rename
            // and the new registration both discover the dead end downstream (EnsureUnclaimedAsync,
            // naming the archived project by a name it no longer has because the rename that would
            // have changed it was never saved) after this method already reported the rename as
            // done.
            RequireHomeAwayFromArchivedDefault(existing, settings);
            string message = await RenameArchivedInPlaceAsync(
                session, archived, existing, fence, settings.RenameArchivedTo, cancellationToken);
            return new ArchivedCollisionOutcome(null, null, message);
        }

        if (!AnsiConsole.Profile.Capabilities.Interactive)
        {
            throw new DomainValidationException(ArchivedCollisionChoices(existing));
        }

        AnsiConsole.MarkupLine(
            $"[yellow]A project named '{existing.Name.EscapeMarkup()}' is archived[/] "
            + $"(since {existing.ArchivedAt:g}).");
        if (AnsiConsole.Confirm("Reactivate it instead of registering a new one?", defaultValue: false))
        {
            return new ArchivedCollisionOutcome(await ReactivateInPlaceAsync(session, archived, existing, fence, settings, cancellationToken), null, null);
        }

        if (AnsiConsole.Confirm("Rename the archived project so this name is free for the new one?", defaultValue: false))
        {
            string newName = AnsiConsole.Ask<string>("New name for the archived project:");

            // The rename frees the *name*, not the home directory a rename never moves — asked here,
            // alongside the name it is already asking for, rather than left for the operator to
            // discover only after being told the rename succeeded (independent pre-PR review, cycle
            // 1, conformance lens: "the interactive prompt never asks where the new project should
            // live").
            string? homeOverride = null;
            if (!settings.NoHome && settings.Home.IsBlank() && DefaultHomeCollidesWithArchived(existing, settings.Name))
            {
                AnsiConsole.MarkupLine(
                    $"[yellow]'{existing.Name.EscapeMarkup()}' still occupies the default home directory[/] "
                    + $"{ProjectHomePaths.DefaultFor(settings.Name).EscapeMarkup()} — renaming it frees the "
                    + "name, not that path, since a rename never moves a home directory on disk.");
                homeOverride = Path.GetFullPath(AnsiConsole.Ask<string>("Home directory for the new project:"));
            }

            string message = await RenameArchivedInPlaceAsync(session, archived, existing, fence, newName, cancellationToken);
            return new ArchivedCollisionOutcome(null, homeOverride, message);
        }

        throw new DomainValidationException(
            $"Register the new project under a different --name than '{existing.Name}'.");
    }

    /// <summary>
    /// Whether <paramref name="newProjectName"/>'s default home
    /// (<see cref="ProjectHomePaths.DefaultFor"/>) is the exact directory the archived project's
    /// own <c>HomeDirectory</c> still names — the collision a rename can never resolve on its own,
    /// because renaming a project changes its name without ever moving its home on disk
    /// (<c>ProjectRenameCommand</c>'s own contract).
    /// </summary>
    internal static bool DefaultHomeCollidesWithArchived(ProjectDetails existing, string newProjectName) =>
        existing.HomeDirectory.HasValue
        && ProjectHomePaths.SameDirectory(existing.HomeDirectory.Value, ProjectHomePaths.DefaultFor(newProjectName));

    /// <summary>
    /// A project needs a real, confirmed GitHub account to check push access on its repository
    /// (h9k project join) and to mirror repository roles (idea 202383dc, A2b, item 1) — never the
    /// <c>Environment.UserName</c> placeholder <c>NodeBootstrap.EnsureAsync</c> falls back to when
    /// <c>gh</c> could not answer at genesis bootstrap. An install with only Jira connected is
    /// exactly this case in practice, hence the rule's own name for it.
    /// </summary>
    internal static void RequireConfirmedGitHubAccount(bool confirmed)
    {
        if (!confirmed)
        {
            throw new DomainValidationException(
                "A project needs a confirmed GitHub account to check push access on its repository and "
                + "mirror repository roles (idea 202383dc); this install's GitHub connection has none "
                + "confirmed — gh reported no login. Run 'gh auth login', then retry h9k project add. "
                + "A Jira connection alone (h9k connection add jira) tracks cards, not repository access, "
                + "so it is not enough on its own.");
        }
    }

    /// <summary>
    /// Refuses --reactivate-archived and --rename-archived-to together, before either mutates
    /// anything: they answer the same archived-name collision two different ways, and the
    /// interactive prompt only ever offers one at a time. Left
    /// unchecked, ExecuteAsync's own ReactivateArchived branch runs first and silently discards
    /// --rename-archived-to, leaving a non-interactive caller believing the rename it asked for
    /// happened.
    /// </summary>
    internal static void RequireExclusiveArchivedCollisionFlags(Settings settings)
    {
        if (settings.ReactivateArchived && settings.RenameArchivedTo.IsNotBlank())
        {
            throw new DomainValidationException(
                "--reactivate-archived and --rename-archived-to answer the same collision two "
                + "different ways — pass only one.");
        }
    }

    /// <summary>
    /// Both --reactivate-archived and --rename-archived-to answer a collision with an archived
    /// project's name — with no project by that name at all, live or archived, there is nothing
    /// to reactivate or rename, and silently falling through to an ordinary registration reads to
    /// the operator as the flag having been honoured, when the registration it produces is not
    /// what either flag asked for.
    /// </summary>
    internal static void RequireArchivedCollisionTargetExists(ProjectDetails? existing, Settings settings, string name)
    {
        if (existing is not null || (!settings.ReactivateArchived && settings.RenameArchivedTo.IsBlank()))
        {
            return;
        }

        string flag = settings.ReactivateArchived ? "--reactivate-archived" : "--rename-archived-to";
        throw new DomainValidationException(
            $"{flag} was passed, but no project named '{name}' — live or archived — exists on this "
            + $"install. Check h9k project list --include-archived, or drop {flag} to register a "
            + "plain new project under this name.");
    }

    /// <summary>
    /// The non-interactive half of the same check the interactive path asks about: refuses up
    /// front, before the rename is even appended, when <c>--rename-archived-to</c> is the only
    /// flag given and the new registration would default to the exact home the archived project
    /// still holds. There is no flag this can silently pick a different home from — the operator
    /// must say where the new project goes — so this throws rather than inventing one.
    /// </summary>
    internal static void RequireHomeAwayFromArchivedDefault(ProjectDetails existing, Settings settings)
    {
        if (settings.NoHome || settings.Home.IsNotBlank() || !DefaultHomeCollidesWithArchived(existing, settings.Name))
        {
            return;
        }

        string defaultHome = ProjectHomePaths.DefaultFor(settings.Name);
        throw new DomainValidationException(
            $"Renaming '{existing.Name}' to '{settings.RenameArchivedTo}' frees the name, not the home "
            + $"directory: a rename never moves a home on disk, and the archived project still holds "
            + $"{defaultHome}, exactly where '{settings.Name}' would default to as well. Pass --home "
            + "<path> for the new project (or --no-home if it needs no home at all), then retry with "
            + "--rename-archived-to.");
    }

    private static string ArchivedCollisionChoices(ProjectDetails existing)
    {
        // Reactivating is one of three choices here, and ProjectDecider.Reactivate refuses it
        // outright while a purge is pending — the same reason ProjectShowCommand's own Status row
        // leads with the cancel command instead while one is pending (independent pre-PR review,
        // cycle 1, conformance lens, low, on that sibling site). Naming it here too rather than
        // sending an operator into that refusal after already choosing it.
        string reactivateChoice = existing.PurgeAt is { } pendingPurgeAt
            ? $"cancel its pending purge first (h9k project cancel-purge {existing.Name}, scheduled "
              + $"for {pendingPurgeAt.ToLocalTime():g}) before reactivating it"
            : $"reactivate it (h9k project add --name {existing.Name} --reactivate-archived, or "
              + $"h9k project reactivate {existing.Name})";
        return $"A project named '{existing.Name}' is archived (since {existing.ArchivedAt:g}). Choose one: "
            + $"{reactivateChoice}, rename the archived one to free this name "
            + $"(h9k project add --name {existing.Name} --rename-archived-to <NEW_NAME>, or "
            + $"h9k project rename {existing.Name} <NEW_NAME>), or register the new project under a "
            + "different --name.";
    }

    private static async Task<int> ReactivateInPlaceAsync(
        IDocumentSession session, ProjectAggregate archived, ProjectDetails existing, StreamState fence,
        Settings settings, CancellationToken cancellationToken)
    {
        BootstrapContext context = await NodeBootstrap.EnsureAsync(session, cancellationToken);
        // Fenced against the version read when the collision was first seen — see the comment on
        // that read in HandleArchivedCollisionAsync. A purge scheduled while this collision's
        // prompt sat open lands as a version mismatch here rather than a silent reactivation past it.
        session.Events.Append(
            existing.Id, expectedVersion: fence.Version + 1,
            ProjectDecider.Reactivate(archived, DateTimeOffset.UtcNow, context.OwnerId));
        try
        {
            await session.SaveChangesAsync(cancellationToken);
        }
        catch (EventStreamUnexpectedMaxEventIdException)
        {
            throw new DomainConflictException(
                $"Project '{existing.Name}' changed while reactivating — a purge may have just been "
                + "scheduled. Check h9k project show and try again.");
        }

        await Doorbell.RingAsync($"project-reactivated:{existing.Id}", cancellationToken);

        AnsiConsole.MarkupLine(
            $"[green]Project '{existing.Name.EscapeMarkup()}' reactivated.[/] Same id, settings, tasks, "
            + "ideas, and home; the daemon's sweeps resume for it. This is this install's own record — "
            + "a registration of the same repository on another node is unaffected.");
        ProjectHomeDirectoryStatus.Report(existing);

        // Reactivation restores the project exactly as it was archived — none of these settings
        // apply to an existing registration, so an operator re-running an install script with
        // --repo-url (or --home, --base-branch, --repo) must be told they were not recorded,
        // rather than left to assume a flag that did nothing was honoured.
        IReadOnlyList<string> discarded = DiscardedRegistrationFlags(settings);
        if (discarded.Count > 0)
        {
            AnsiConsole.MarkupLine(
                $"[dim]Ignored, since reactivation changes nothing about an existing registration: "
                + $"{string.Join(", ", discarded)}. Change them with h9k project set "
                + $"{existing.Name.EscapeMarkup()} instead.[/]");
        }

        return ExitCodes.Ok;
    }

    /// <summary>
    /// Every registration-only flag the operator passed alongside --reactivate-archived, named so
    /// the discard is reported rather than silent.
    /// </summary>
    internal static IReadOnlyList<string> DiscardedRegistrationFlags(Settings settings)
    {
        (bool Passed, string Flag)[] candidates =
        [
            (settings.RepositoryUrl.IsNotBlank(), "--repo-url"),
            (settings.RepositoryPath.IsNotBlank(), "--repo"),
            (settings.Home.IsNotBlank(), "--home"),
            (settings.NoHome, "--no-home"),
            (settings.BaseBranch.IsNotBlank(), "--base-branch"),
        ];
        return [.. candidates.Where(candidate => candidate.Passed).Select(candidate => candidate.Flag)];
    }

    /// <summary>
    /// Appends the rename, unsaved — the caller's own <c>SaveChangesAsync</c> is what actually
    /// commits it, atomically with the registration it is freeing this name for — and returns the
    /// success line rather than printing it, so nothing claims the rename happened before it truly
    /// has.
    /// </summary>
    private static async Task<string> RenameArchivedInPlaceAsync(
        IDocumentSession session, ProjectAggregate archived, ProjectDetails existing, StreamState fence,
        string newName, CancellationToken cancellationToken)
    {
        await ProjectNameUniqueness.CheckAsync(session, newName, excludingProjectId: existing.Id, cancellationToken);
        BootstrapContext context = await NodeBootstrap.EnsureAsync(session, cancellationToken);
        session.Events.Append(
            existing.Id, expectedVersion: fence.Version + 1,
            ProjectDecider.Rename(archived, newName, DateTimeOffset.UtcNow, context.OwnerId));

        // Names the recorded path, or its absence, the same way h9k project rename's own success
        // line does — this inline rename left the operator to guess
        // where the archived project's files actually are.
        return $"[dim]Archived project '{existing.Name.EscapeMarkup()}' renamed to '{newName.EscapeMarkup()}' "
            + "— the home directory on disk keeps its old folder name"
            + (existing.HomeDirectory.HasValue ? $": {existing.HomeDirectory.Value.EscapeMarkup()}" : " (none recorded)")
            + ".[/]";
    }

}
