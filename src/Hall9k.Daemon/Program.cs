using Hall9k.Daemon;
using Hall9k.Connectors.ClaudeCode;
using Hall9k.Connectors.Identity;
using Hall9k.Connectors.Ledger;
using Hall9k.Connectors.Messaging;
using Hall9k.Connectors.Replication;
using Hall9k.Connectors.Trust;
using Hall9k.Connectors.Processes;
using Hall9k.Connectors.Releases;
using Hall9k.Connectors.WorkItems;
using Hall9k.Daemon.AutoPrReview;
using Hall9k.Daemon.Challenge;
using Hall9k.Daemon.ClaudeAccounts;
using Hall9k.Daemon.Closeout;
using Hall9k.Daemon.Courier;
using Hall9k.Daemon.Dispatch;
using Hall9k.Daemon.Execution;
using Hall9k.Daemon.Feedback;
using Hall9k.Daemon.Invites;
using Hall9k.Daemon.Orchestrators;
using Hall9k.Daemon.Plan;
using Hall9k.Daemon.PromptAddenda;
using Hall9k.Daemon.LocalLaunches;
using Hall9k.Daemon.RunSkills;
using Hall9k.Daemon.JiraWrites;
using Hall9k.Daemon.Messaging;
using Hall9k.Daemon.ProcessManagement;
using Hall9k.Daemon.ProjectHomes;
using Hall9k.Daemon.Purge;
using Hall9k.Daemon.Releases;
using Hall9k.Daemon.Publication;
using Hall9k.Daemon.Review;
using Hall9k.Connectors.Worktrees;
using Hall9k.Domain;
using Hall9k.Domain.Features.Orchestrator;
using Hall9k.Domain.Infrastructure.Persistence;
using Hall9k.Domain.Infrastructure.Processes;
using Hall9k.Domain.Infrastructure.Storage;
using JasperFx;
using JasperFx.CodeGeneration;
using Marten;
using Microsoft.Extensions.Options;
using Wolverine;
using Wolverine.Marten;

// Single-instance guard before anything expensive. The refusal exits 0 on purpose: an
// autostart LaunchAgent with KeepAlive that loses this race must not be thrash-restarted
// by launchd every throttle interval (Decisions Log #31); the log carries the refusal.
using SingleInstanceGuard? instance = SingleInstanceGuard.TryAcquire(DaemonRuntime.LockFile, DaemonRuntime.PidFile);
if (instance is null)
{
    DaemonProcessDescriptor? running = DaemonPidFile.TryRead(DaemonRuntime.PidFile);
    Console.Error.WriteLine(running is null
        ? "h9kd is already running (another instance holds the lock). Refusing to start a second."
        : $"h9kd is already running (pid {running.ProcessId}, started {running.StartedAt:u}). Refusing to start a second.");
    return 0;
}

// Before anything logs a single line, so the encoding is the same from the first line: a
// redirected Console on Windows writes in the console code page, and every line in h9kd.log
// has always been UTF-8 with no byte-order mark (WindowsAppendOnlyLog). The handle h9kd
// inherits is already a rotation-safe append handle its launcher opened (WindowsDaemonLaunch),
// so this is no longer what saves the log from a truncation — it is what keeps its bytes
// readable. Gated on the marker that launcher sets
// (DaemonRuntime.AppendOnlyLogEnvironmentVariable), not on OperatingSystem.IsWindows() alone:
// h9kd started any other way on Windows — a bare terminal invocation, or the AppHost dev loop —
// has its own real console/pipe, and taking it over here would silently vanish every line
// (including this process's own unconfigured-connection-string refusal below) into the
// installed daemon's log instead.
if (OperatingSystem.IsWindows()
    && Environment.GetEnvironmentVariable(DaemonRuntime.AppendOnlyLogEnvironmentVariable) == "1")
{
    try
    {
        WindowsAppendOnlyLog.TakeOverConsoleOutput(DaemonRuntime.LogFile);
    }
    catch (IOException exception)
    {
        // Losing the replacement handles costs the encoding above, and — on a node still being
        // launched the pre-PLACEHOLDER-d4e64dfa way, through cmd.exe's `>>` redirect — the log's size budget too,
        // since that launcher's share mode refuses DaemonLogRotation's own ReadWrite open just as
        // flatly (the exception's own message names that case and its remedy; see
        // WindowsAppendOnlyLog's doc comment). Either way it is strictly better than letting this
        // throw unhandled above the host builder and above DaemonLogging.Configure: nothing would
        // catch it, the process would exit before logging its own diagnosis, and an autostarted
        // daemon would burn its whole RestartOnFailure budget leaving the machine with no daemon
        // at all. The inherited handles still work for this fallback line itself.
        //
        // The second sentence is there because both reports on mailbox issue #1 read this
        // fallback as a blinding — the Windows project window concluded the node's
        // orchestrator window had lost sight of its own daemon log. It never had: the
        // inherited handles are handles onto this very file, so every subsequent line still
        // lands in h9kd.log and every reader following it still sees them.
        Console.Error.WriteLine(
            $"Could not open {DaemonRuntime.LogFile} for append-only logging ({exception.Message}); "
            + "continuing on the inherited console handles. Every line still lands in this same log, "
            + "and a reader following that log still sees them all.");
    }

    // Cleared from this process's own environment the moment it has been acted on: a
    // child process spawned later (an agent session, a verify-gate command) inherits
    // this process's environment by default, and without clearing it here that child's
    // own h9kd — the dev loop, a bare terminal invocation, run to check on this very
    // change — would see the marker and wrongly take over its console output too.
    Environment.SetEnvironmentVariable(DaemonRuntime.AppendOnlyLogEnvironmentVariable, null);
}

// On Windows, when the first git on PATH is Git for Windows' launcher, every process this one
// starts (agent sessions, gate shells, gh) gets the real git's directory on its PATH just before
// the launcher's. The launcher leaves one kernel access token allocated until reboot for every
// git call it makes; the real git does not. Done here, at run time, rather than in the PATH
// captured at autostart enable time, so a daemon started by `h9k daemon start` is covered too.
GitForWindowsLauncher.Shared.ApplyToCurrentProcess();

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);
builder.AddServiceDefaults();

// Ahead of the environment variables source Host.CreateApplicationBuilder already added, so an
// env var still outranks a config-file setting (backlog 59): env, then config file, then default.
PlatformConfigFileSource.Insert(builder.Configuration);

// Stdout IS the log file when the CLI starts the daemon detached, so how this reads is
// part of the lifecycle contract, not a preference (Decisions Log #31).
DaemonLogging.Configure(builder.Logging);

ConnectionStringResolution resolution = Hall9kDatabase.Resolve(builder.Configuration.GetConnectionString("hall9k"));
if (!resolution.IsConfigured)
{
    // h9k daemon start probes reachability before it ever spawns this process (Decisions
    // Log #73), so reaching here unconfigured means h9kd was started some other way —
    // launchd autostart, or the binary run by hand. Either way this is the daemon's own
    // log, not a terminal a human is watching, so the teaching is brief and points at the
    // command that gives the full diagnosis.
    Console.Error.WriteLine(
        "No Hall9k connection string is configured (checked HALL9K_CONNECTION_STRING, then "
        + $"{Hall9kDatabase.ConfigFile}, then a {Hall9kDatabase.ProjectOverrideFileName} file walking up "
        + $"from {Directory.GetCurrentDirectory()}). Run h9k doctor for the full diagnosis and the fix.");
    return 1;
}

string connectionString = resolution.Value;

// h9k daemon start already runs this repair through DatabaseDoctor, interactively or via
// --yes, before it ever spawns this process — but an OS autostart manager (a launchd
// LaunchAgent's RunAtLoad, a Windows logon scheduled task) execs h9kd directly after a
// reboot, bypassing that entirely, and AddMartenEventStore below opens with
// AutoCreate.CreateOnly, which refuses outright to alter an object already there. Without
// this, an install whose schema predates a change like enabling event metadata headers
// (idea 202383dc) would crash raw on its first event append and keep crashing on every
// autostart-driven restart until a human happened to run h9k doctor --yes by hand.
try
{
    await EventStoreSchemaGuard.EnsureCurrentAsync(connectionString, CancellationToken.None);
}
catch (Exception exception) when (exception is not OperationCanceledException)
{
    Console.Error.WriteLine(
        $"Could not confirm Hall9k's schema is current at startup ({exception.Message}). "
        + "Run h9k doctor for the full diagnosis and the fix.");
    return 1;
}

// DaemonOptionsBinding.ResolverOwnedKeys — MaxConcurrentTaskRuns, SessionCapPerRun,
// MaxConcurrentAgentSessions, SpendBudgetTokens, SpendPeriod and SessionContainment — are excluded from this generic
// Bind() and resolved separately (DaemonOptionsBinding's own doc explains why an internal setter
// alone does not keep ConfigurationBinder away from a key). The retired-key conversion (Decisions
// Log #111) needs the same per-precedence-level walk h9k config show and h9k daemon status already
// perform, which IConfiguration's own merged view of env, the config file, and appsettings.json
// cannot express: whether a level's own answer came from max-concurrent-task-runs directly or from
// converting max-concurrent-agent-sessions has to be decided per level, not from one flattened key.
IConfiguration bindableDaemonSection = DaemonOptionsBinding.ExcludingKeys(
    builder.Configuration.GetSection(DaemonOptions.SectionName), DaemonOptionsBinding.ResolverOwnedKeys);
builder.Services.AddOptions<DaemonOptions>().Bind(bindableDaemonSection);

// Resolved before the host is even built, so this is a one-time read no different in cost from
// the connection-string resolution just above it.
OperatingSettingsReport concurrencyReport = await OperatingSettingsResolver.ResolveAsync(CancellationToken.None);
builder.Services.AddSingleton(concurrencyReport);
builder.Services.PostConfigure<DaemonOptions>(options =>
{
    options.MaxConcurrentTaskRuns = concurrencyReport.MaxConcurrentTaskRuns.Value;
    options.SessionCapPerRun = concurrencyReport.SessionCapPerRun.Value;
    options.SpendBudgetTokens = concurrencyReport.SpendBudgetTokens.Value;
    options.SpendPeriod = concurrencyReport.SpendPeriod.Value;
    options.SessionContainment = concurrencyReport.SessionContainment.Value;
});

// bindableDaemonSection above already has these keys stripped out, so this walks the
// un-excluded section instead — appsettings.json, a command-line argument, or any other source
// PostConfigure just overrode without saying so (independent pre-PR review, cycle 1, adversarial
// lens).
foreach (string message in DaemonOptionsBinding.DescribeConfigurationSourcesTheResolverIgnores(
    builder.Configuration.GetSection(DaemonOptions.SectionName), concurrencyReport))
{
    Console.Error.WriteLine(message);
}
builder.Services.AddSingleton(new DaemonConnection(connectionString));
builder.Services.AddSingleton<NodeContext>();
builder.Services.AddSingleton(ProcessManagers.ForCurrentPlatform());
builder.Services.AddSingleton<IHostStartClock, OperatingSystemHostStartClock>();
builder.Services.AddSingleton<IWorktreeManager, GitWorktreeManager>();
builder.Services.AddSingleton<ILedger, GitLedger>();
builder.Services.AddSingleton<ILedgerChainReader, GitLedgerChainReader>();
builder.Services.AddSingleton<ILedgerCommitReader, GitLedgerCommitReader>();
builder.Services.AddSingleton(services => new TrackerClaimGate(
    services.GetRequiredService<ProcessRunner>(), services.GetRequiredService<JiraRequester>()));
builder.Services.AddSingleton<DispatchEngine>();
builder.Services.AddSingleton(SessionContainment.ForCurrentPlatform());
builder.Services.AddSingleton<IClaudeAuthStatusProbe, ClaudeAuthStatusProbe>(_ => new ClaudeAuthStatusProbe());
builder.Services.AddSingleton(provider => new ClaudeAccountChecker(provider.GetRequiredService<IClaudeAuthStatusProbe>()));
builder.Services.AddSingleton<IClaudeAccountRefusalLedger, MartenClaudeAccountRefusalLedger>();
builder.Services.AddSingleton<ClaudeAccountGate>();
builder.Services.AddSingleton<IExecutor, ClaudeExecutor>();
builder.Services.AddSingleton<VerificationRunner>();
// A factory rather than plain AddSingleton<ReviewEngine>(): its constructor takes TWO
// ProcessRunner-typed parameters — the short-deadline processRunner every gh read uses, and
// gitProcessRunner, bound here to ExternalProcess.RunnerWithDeadline(ReviewEngine.GitDeadline) for
// the assessment-driven mechanical git calls that actually mutate the worktree (a fetch, a
// rebase), the same ten-minute deadline the engine's own non-assessment rebases already get
// (independent pre-PR review, cycle 1, both lenses: giving those calls the short gh-read deadline
// was a test-seam convenience, not a production-cost decision). Plain constructor injection cannot
// tell the two apart by type alone.
builder.Services.AddSingleton(services => new ReviewEngine(
    services.GetRequiredService<IDocumentStore>(),
    services.GetRequiredService<IExecutor>(),
    services.GetRequiredService<IProcessManager>(),
    services.GetRequiredService<VerificationRunner>(),
    services.GetRequiredService<IOptions<DaemonOptions>>(),
    services.GetRequiredService<ILogger<ReviewEngine>>(),
    services.GetRequiredService<IWorktreeManager>(),
    services.GetRequiredService<ProcessRunner>(),
    ExternalProcess.RunnerWithDeadline(ReviewEngine.GitDeadline),
    services.GetRequiredService<StackedParentWatch>(),
    services.GetRequiredService<LaunchHoldEngine>(),
    services.GetRequiredService<IPullRequestInspector>(),
    services.GetRequiredService<CloseoutEngine>(),
    services.GetRequiredService<LocalFleetProvider>()));
builder.Services.AddSingleton<PrReviewEngine>();
builder.Services.AddSingleton<SpikeEngine>();
builder.Services.AddSingleton<PullRequestOpener>();
builder.Services.AddSingleton<BlockerContextAssembler>();
builder.Services.AddSingleton<LessonPicker>();
builder.Services.AddSingleton<PrimarySessionResumer>();
builder.Services.AddSingleton<LaunchHoldEngine>();
builder.Services.AddSingleton<RunSupervisor>();
builder.Services.AddSingleton<RunLauncher>();
builder.Services.AddSingleton<TokenBudgetRetryEngine>();
builder.Services.AddSingleton<IPullRequestInspector>(services =>
    new GitHubPullRequestInspector(services.GetRequiredService<ProcessRunner>()));
// The one process-spawning seam GitHub's own writes go through, registered rather than let
// GitHubWorkItemProvider default to ExternalProcess.Runner, so CloseoutEngine's GitHub writes are
// testable against a recorded process instead of a real, machine-authenticated gh. Bound to
// ProjectScopedGitHubRunner rather than ExternalProcess.Runner directly (idea 202383dc, A2b item
// 4): every gh call this singleton reaches — CloseoutEngine, RunLauncher, ReviewEngine,
// AutoPrReviewEngine, TrackerClaimGate, and the IPullRequestInspector/IRemoteParentReader/
// IReviewConversationReader implementations below, all of which already thread this same
// ProcessRunner through — now pins the project whose repository lives at the working directory
// it is given to that project's own GitHub account, rather than whichever account the machine's
// own gh happens to be logged into. git spawns pass straight through unchanged.
builder.Services.AddSingleton<ProcessRunner>(services =>
    new ProjectScopedGitHubRunner(
        services.GetRequiredService<IDocumentStore>(), services.GetRequiredService<ProjectGitHubClient>()).Runner);
// The one client every project-scoped gh call and every git call that reaches a remote reads its
// token through, so its cache holds and gh auth token is not started once per call. The git calls
// reach it through GitRemoteAuthentication, configured right after the host is built.
builder.Services.AddSingleton(_ => new ProjectGitHubClient());
// Jira's write transport moved off a spawned process (twg) onto hall9k's own REST client
// (Decisions Log #114), so its seam is the same JiraRequester delegate the read-side provider
// already uses — registered here, generically, so CloseoutEngine's and JiraWriteRetryEngine's own
// Jira writes are testable against a fake HTTP response instead of a real tenant.
builder.Services.AddSingleton<JiraRequester>(_ => JiraHttp.Requester);
// Reads the parent branch a stacked child's pull request is built on (task: a stacked pull-request
// edge exists as an explicit opt-in dependency) — its own seam so CloseoutEngine's stacked path is
// testable against an observation rather than a real repository. A factory rather than plain
// AddSingleton<StackedParentWatch>(), mirroring ReviewEngine's own gitProcessRunner registration
// above: a plain constructor-injected ProcessRunner would resolve to the single short-deadline
// instance registered below, not the ten-minute one this class's own fetches need. The project-scoped
// runner goes in as its separate GitHub seam, which observes the repository host a parent task's own
// pull request link is checked against.
builder.Services.AddSingleton(services => new StackedParentWatch(
    services.GetRequiredService<IWorktreeManager>(),
    services.GetRequiredService<IRemoteParentReader>(),
    services.GetRequiredService<ILogger<StackedParentWatch>>(),
    ExternalProcess.RunnerWithDeadline(StackedParentWatch.GitDeadline),
    services.GetRequiredService<ProcessRunner>()));
// The single reader of a stacked child's REMOTE parent — the pull request another install owns
// (task: a stacked child can stand on a pull request another install owns). Its own seam for the
// same reason the watch has one, and one implementation behind it so nothing else in the daemon
// reaches that pull request on its own.
builder.Services.AddSingleton<IRemoteParentReader>(services =>
    new GitHubRemoteParentReader(services.GetRequiredService<ProcessRunner>()));
builder.Services.AddSingleton<RemoteStackedParentSweep>();
// The read a posted review's follow-through polls with (task: a pr-review task stays open while
// the pull request's review threads are unresolved). Its own seam, in Connectors rather than
// beside IPullRequestInspector, because h9k pr review --since-my-review needs the identical read
// from the CLI process — see IReviewConversationReader's own doc.
builder.Services.AddSingleton<IReviewConversationReader>(services =>
    new GitHubReviewThreads(services.GetRequiredService<ProcessRunner>()));
builder.Services.AddSingleton<PrReviewFollowThroughEngine>();
builder.Services.AddSingleton<FeedbackEvaluators>();
builder.Services.AddSingleton<CloseoutTriageSessions>();
builder.Services.AddSingleton<NotePromotionSessions>();
builder.Services.AddSingleton<CloseoutEngine>();
builder.Services.AddSingleton<PullRequestReviewDuplicateConvergence>();
builder.Services.AddSingleton<EnrolledNodeSnapshots>();
builder.Services.AddSingleton<LocalFleetProvider>();
builder.Services.AddSingleton<AutoPrReviewEngine>();
builder.Services.AddSingleton<CardPublicationEngine>();
builder.Services.AddSingleton<ReadingCheckoutLeases>();
builder.Services.AddSingleton<RunningChallengeSessions>();
builder.Services.AddSingleton<DraftChallengeEngine>();
builder.Services.AddSingleton<IPlanTaskCommands, InstalledCliTaskCommands>();
builder.Services.AddSingleton<PlanEngine>();
builder.Services.AddSingleton<FeedbackStepEngine>();
builder.Services.AddSingleton<JiraWriteRetryEngine>();
builder.Services.AddSingleton<ProjectHomeRenderEngine>();
builder.Services.AddSingleton<ProjectPurgeEngine>();
builder.Services.AddSingleton<NodeKeyStore>();
builder.Services.AddSingleton<IMessageTransport, GitLedgerMessageTransport>();
builder.Services.AddSingleton<MessageOutbox>();
builder.Services.AddSingleton<MessageInbox>();
builder.Services.AddSingleton<MessageNodeIdentityResolver>();
builder.Services.AddSingleton<ReplicationProjectResolver>();
builder.Services.AddSingleton<EventReplicationOutbox>();
builder.Services.AddSingleton<EventReplicationInbox>();
builder.Services.AddSingleton<EventCatchUpResponder>();
builder.Services.AddSingleton<EventCatchUpInbox>();
builder.Services.AddSingleton<EventCatchUpCoordinator>();
builder.Services.AddSingleton<NodeGitHubDeclarationOneShot>();
builder.Services.AddSingleton<NodeSuccessorBackfillReconciler>();
builder.Services.AddSingleton<MessageSweepEngine>();
builder.Services.AddSingleton<InviteSweepEngine>();
builder.Services.AddSingleton<PromptAddendaSweepEngine>();
builder.Services.AddSingleton<IOrchestratorProcessProbe, OrchestratorProcessTableProbe>();
builder.Services.AddSingleton(ProcessElevationReader.ForCurrentPlatform());
builder.Services.AddSingleton<OrchestratorPresenceSweepEngine>();
builder.Services.AddSingleton<CourierEngine>();
builder.Services.AddSingleton<RunSkillSweepEngine>();
builder.Services.AddSingleton<LocalLaunchSweepEngine>();
// The release notice (idea 93c1d24d, card 2): the shared lookup through gh's ambient account (the
// release is Hall9k's own repository, never a registered project's), the node stream as its memory,
// and this daemon's own build as the version it compares against. It only informs.
builder.Services.AddSingleton<IReleaseNoticeStore>(services =>
    new MartenReleaseNoticeStore(services.GetRequiredService<IDocumentStore>()));
builder.Services.AddSingleton(services => new ReleaseNoticeEngine(
    LiveReleaseCheck.Create(new ProjectGitHubClient().AmbientProcessRunner, PlatformPaths.Home),
    services.GetRequiredService<IReleaseNoticeStore>(),
    DaemonVersion.Current,
    TimeProvider.System,
    services.GetRequiredService<ILogger<ReleaseNoticeEngine>>()));

// Wolverine 6 (task 29b0ca1a, Marten 9 security upgrade): the message tables
// (wolverine_outgoing_envelopes, wolverine_incoming_envelopes, wolverine_dead_letters, ...)
// inherit AutoCreate from AddMartenEventStore above, which is CreateOnly for the same reason
// EventStoreSchemaGuard exists — an install whose schema predates this table set must not have
// them altered by every ordinary command. IntegrateWithWolverine's own AutoCreate override is
// what migrates them at daemon start instead, the one place that is allowed to.
builder.Services.AddMartenEventStore(connectionString, AutoCreate.CreateOnly)
    .IntegrateWithWolverine(x => x.AutoCreate = AutoCreate.CreateOrUpdate);

builder.UseWolverine(opts =>
{
    opts.Discovery.IncludeAssembly(typeof(IDomainAssemblyMarker).Assembly);
    opts.Policies.AutoApplyTransactions();
    opts.Durability.Mode = DurabilityMode.Solo;

    // Wolverine 6 moved runtime code generation to the opt-in WolverineFx.RuntimeCompilation
    // package (not referenced here) and refuses to start in the default TypeLoadMode.Dynamic
    // without it. Static boots cleanly because the daemon defines no handlers (Wolverine logs
    // "found no handlers" at start) — there is nothing for it to generate code for — and it
    // drops the Microsoft.CodeAnalysis (Roslyn) DLLs from the install.
    opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;
});

builder.Services.AddHostedService<DispatchLoop>();
builder.Services.AddHostedService<LeaseHeartbeatService>();
builder.Services.AddHostedService<PullRequestMonitor>();
builder.Services.AddHostedService<AutoPrReviewMonitor>();
builder.Services.AddHostedService<TokenBudgetRetryMonitor>();
builder.Services.AddHostedService<LaunchHoldMonitor>();
builder.Services.AddHostedService<ClaudeAccountMonitor>();
builder.Services.AddHostedService<TakeoverWatchLoop>();
builder.Services.AddHostedService<SpikeBudgetWatchLoop>();
builder.Services.AddHostedService<ClaimRequestWatchLoop>();
builder.Services.AddHostedService<OwnerActRequestWatchLoop>();
builder.Services.AddHostedService<CardPublicationLoop>();
builder.Services.AddHostedService<DraftChallengeLoop>();
builder.Services.AddHostedService<PlanLoop>();
builder.Services.AddHostedService<FeedbackStepLoop>();
builder.Services.AddHostedService<JiraWriteRetryLoop>();
builder.Services.AddHostedService<ProjectHomeRenderLoop>();
builder.Services.AddHostedService<ProjectPurgeSweepLoop>();
builder.Services.AddHostedService<MessageSweepLoop>();
builder.Services.AddHostedService<InviteSweepLoop>();
builder.Services.AddHostedService<PromptAddendaSweepLoop>();
builder.Services.AddHostedService<OrchestratorPresenceSweepLoop>();
builder.Services.AddHostedService<CourierSweepLoop>();
builder.Services.AddHostedService<RunSkillSweepLoop>();
builder.Services.AddHostedService<LocalLaunchSweepLoop>();
builder.Services.AddHostedService(services =>
{
    NodeContext node = services.GetRequiredService<NodeContext>();
    return new ReleaseNoticeLoop(
        services.GetRequiredService<ReleaseNoticeEngine>(),
        async cancellationToken =>
        {
            await node.WaitForInitializationAsync(cancellationToken);
            return node.NodeId;
        },
        ReleaseCheckIntervalSetting.ReadAsync,
        TimeProvider.System,
        services.GetRequiredService<ILogger<ReleaseNoticeLoop>>());
});
builder.Services.AddHostedService<LogRotationService>();

// Windows has no SIGTERM h9k daemon stop can send to an arbitrary process (Decisions Log
// #3, S1-14); this watcher is the graceful-stop request in its place. Never registered on
// Unix, which keeps using a real signal, and the request file this watches for is never
// written there either.
if (OperatingSystem.IsWindows())
{
    builder.Services.AddHostedService<WindowsStopRequestWatcher>();
}

// h9k daemon stop sends SIGTERM; graceful shutdown means in-flight event appends get
// this long to finish. Agents are detached by design and keep running — adoption on
// the next start picks them back up (Decisions Log #2, #7).
builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(30));

IHost host = builder.Build();

// A git call that reaches github.com carries its project's token per call, never in this
// process's environment (DaemonGitRemoteAuthentication says why, and a test pins it).
DaemonGitRemoteAuthentication.Configure(host.Services, GitRemoteAuthentication.Configure);

// The one place h9kd states its own build identity (2026-09-04: a locally built install
// had no way to tell which commit it ran from, only the framework's own assembly-version
// noise) — logged through the host's own logger rather than Console.WriteLine so it lands
// in the same DaemonLogging-formatted, timestamped line every other startup diagnostic does.
host.Services.GetRequiredService<ILogger<Program>>()
    .LogInformation("Hall9k daemon starting: version {Version}", DaemonVersion.Current);

host.Run();
return 0;
