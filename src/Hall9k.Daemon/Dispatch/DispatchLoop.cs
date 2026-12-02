using Hall9k.Daemon.Closeout;
using Hall9k.Daemon.Execution;
using Hall9k.Connectors.Text;
using Hall9k.Connectors.Verification;
using Hall9k.Connectors.Worktrees;
using Hall9k.Connectors.WorkItems;
using Hall9k.Domain.Features.Node;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Events;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Features.Replication;
using Hall9k.Domain.Infrastructure.Bootstrap;
using Hall9k.Domain.Infrastructure.Persistence;
using Hall9k.Domain.Infrastructure.Storage;
using Marten;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Hall9k.Daemon.Dispatch;

/// <summary>
/// The daemon's main loop: wait for Postgres, then adopt → sweep → claim (log #7), then
/// react to the doorbell with a polling sweep as the safety net — NOTIFY is a doorbell,
/// never a payload (log #8).
/// </summary>
public sealed class DispatchLoop(
    IDocumentStore store,
    DaemonConnection connection,
    NodeContext node,
    DispatchEngine engine,
    RunSupervisor supervisor,
    RunLauncher launcher,
    IWorktreeManager worktrees,
    CloseoutEngine closeout,
    IOptions<DaemonOptions> options,
    OperatingSettingsReport concurrencySettings,
    IConfiguration configuration,
    ILogger<DispatchLoop> logger) : BackgroundService
{
    private readonly DaemonOptions _options = options.Value;
    private readonly SemaphoreSlim _doorbell = new(0);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await WaitForPostgresAsync(stoppingToken);
        // Ambient (no account pinned): the daemon's very first bootstrap ever runs before any
        // project — or any registered GitHub connection — exists, so there is no account yet to
        // resolve. Built here, in the daemon's own composition root, rather than inside
        // NodeBootstrap itself (Hall9k.Domain), which references neither ProjectGitHubClient nor
        // Hall9k.Connectors (independent pre-PR review, cycle 1, human verdict).
        await node.InitializeAsync(
            store, stoppingToken, ProjectGitHubClient.AmbientIdentityReader(Environment.CurrentDirectory));
        logger.LogInformation("Node {NodeId} (owner {OwnerId}) starting", node.NodeId, node.OwnerId);

        // The ceiling is stated up front because it is the answer to "why is my queue not
        // moving" (Decisions Log #64, #111), and because it is per-machine configuration: the
        // number this node carries is not the number the next one carries.
        logger.LogInformation(
            "Concurrency ceiling: at most {MaxConcurrentTaskRuns} task run(s) live on this node at once "
            + "(configure with {Section}:{Setting} or h9k config set --max-concurrent-task-runs <n>); the "
            + "per-run session cap defaults to {SessionCapPerRun} and is overridable per task with "
            + "h9k task set-session-cap",
            _options.MaxConcurrentTaskRuns, DaemonOptions.SectionName, nameof(DaemonOptions.MaxConcurrentTaskRuns),
            _options.SessionCapPerRun);
        if (concurrencySettings.MaxConcurrentTaskRunsConvertedFromLegacy)
        {
            // The remedy differs by where the conversion itself resolved, not by whether the
            // config file happens to already carry a max-concurrent-task-runs value: an
            // environment variable naming only the legacy key still outranks a config-file value
            // for the new one regardless of which key it names, so "set it in the file" only
            // works when the conversion resolved at the config-file level. Resolved at the
            // environment level, that remedy is a no-op whether or not the file already has a
            // value — MaxConcurrentTaskRunsShadowsConfigFileValue names only the narrower case
            // where it does, not the whole shape the remedy needs to avoid (independent pre-PR
            // review, cycle 1 and cycle 2, adversarial lens).
            string legacyOrigin = concurrencySettings.MaxConcurrentTaskRuns.DescribeOrigin();
            if (concurrencySettings.MaxConcurrentTaskRuns.Origin == SettingOrigin.EnvironmentVariable)
            {
                // The "unset" clause names the bare variable (Source, e.g. "Hall9k__MaxConcurrentAgentSessions"),
                // not the provenance string DescribeOrigin() builds for it (e.g. "env: Hall9k__MaxConcurrentAgentSessions")
                // — "Unset env: Hall9k__…" reads as an instruction to unset a thing called "env: Hall9k__…" rather
                // than naming the actual variable an operator's shell would recognize.
                string legacySource = concurrencySettings.MaxConcurrentTaskRuns.Source
                    ?? $"{OperatingSettingsResolver.EnvironmentPrefix}{nameof(DaemonOptions.MaxConcurrentAgentSessions)}";
                string newEnvironmentVariable =
                    $"{OperatingSettingsResolver.EnvironmentPrefix}{nameof(DaemonOptions.MaxConcurrentTaskRuns)}";
                string outranksClause = concurrencySettings.MaxConcurrentTaskRunsShadowsConfigFileValue
                    ? " — which outranks the {MaxConcurrentTaskRunsSetting} value already set in the platform config file, since an "
                        + "environment variable naming only the legacy key still outranks a config-file value for the new one"
                    : ". Setting {MaxConcurrentTaskRunsSetting} in the platform config file would not change this: an "
                        + "environment variable naming only the legacy key still outranks a config-file value for the new one";
                logger.LogInformation(
                    "This node's ceiling of {MaxConcurrentTaskRuns} run(s) was converted (floor(sessions/2), minimum "
                    + "1) from the retired {LegacySetting}, resolved from {LegacyOrigin}" + outranksClause
                    + ". Unset {LegacySource}, or export {NewEnvironmentVariable} directly, to use a ceiling you set "
                    + "yourself instead of the conversion",
                    _options.MaxConcurrentTaskRuns, nameof(DaemonOptions.MaxConcurrentAgentSessions), legacyOrigin,
                    nameof(DaemonOptions.MaxConcurrentTaskRuns), legacySource, newEnvironmentVariable);
            }
            else
            {
                logger.LogInformation(
                    "{MaxConcurrentTaskRunsSetting} is not set — this node's ceiling of {MaxConcurrentTaskRuns} run(s) "
                    + "was converted (floor(sessions/2), minimum 1) from the retired {LegacySetting}, resolved from "
                    + "{LegacyOrigin}. Set {MaxConcurrentTaskRunsSetting} directly "
                    + "(h9k config set --max-concurrent-task-runs <n>) to stop relying on the conversion",
                    nameof(DaemonOptions.MaxConcurrentTaskRuns), _options.MaxConcurrentTaskRuns,
                    nameof(DaemonOptions.MaxConcurrentAgentSessions), legacyOrigin,
                    nameof(DaemonOptions.MaxConcurrentTaskRuns));
            }
        }

        WarnAboutRetiredCeilingSetting();
        WarnAboutUnusableConcurrencySettings();

        // Before anything reads the task projections: bring documents written by an older
        // projection shape up to date, or the claim filter cannot see them (log #34).
        await BackfillLifecycleProjectionsAsync(stoppingToken);
        // Same reasoning, for ideas: the fan-out redesign (backlog 31) renamed the ending fields
        // an idea's document carries, and a finished idea never gets another event to trigger an
        // ordinary Inline rewrite.
        await BackfillIdeaProjectionsAsync(stoppingToken);
        // And for lessons: the prompt feed (idea d805fd8b, piece 5) added the recording node to
        // LearningDetails, and a lesson's only later event is its retirement, which never rewrites
        // that field — so an install's existing lessons keep a null node forever and are described
        // as recorded on a node nobody observed, which the events themselves contradict.
        await BackfillLearningProjectionsAsync(stoppingToken);
        // And for projects: the per-field stamps that let a pre-switch-on head arrive after the tail
        // without overwriting it live only on the stored ProjectDetails document, which an Inline
        // projection never rewrites, so an existing document has none and would accept the older
        // head over the newer tail.
        await BackfillProjectProjectionsAsync(stoppingToken);
        // A different repair than the two above, run right beside them for the identical reason:
        // a headless task or idea document an earlier build's own genesis-skip gap already
        // produced needs its own one-time fix the moment this build (carrying the guard that
        // refuses the shape going forward) actually starts running.
        await RepairHeadlessReplicatedStreamsAsync(stoppingToken);
        // The gate-set-acceptance baseline (security review idea 6be68ee2, process-injection
        // finding 1): at this node's first start after this feature shipped, every project already
        // here with nothing accepted yet is baselined once to its current set, so a node does not
        // hold its own tasks the moment it upgrades. Ordered after the backfills above and before
        // adoption below — the baseline reads ProjectDetails, which the project backfill just
        // finished repairing, and every claim/gate check that follows this startup sequence must
        // see the baseline already landed.
        await BaselineProjectGateAcceptanceAsync(stoppingToken);

        // Startup order matters: reattach before declaring anything dead, requeue the
        // genuinely abandoned, and only then take new work.
        OrphanAdoption adoption = await supervisor.AdoptOrphansAsync(stoppingToken);
        int requeued = await engine.SweepExpiredLeasesAsync(stoppingToken);
        await PruneRegisteredRepositoriesAsync(stoppingToken);
        await ReportCatchUpAsync(adoption, requeued, stoppingToken);

        Task listener = ListenForDoorbellAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Adopt-before-sweep in miniature: a review park resolved by the human
                // (h9k review resolve) or a branch an operator just delivered interactively
                // (h9k task deliver) re-enters the pipeline before anything else acts.
                await supervisor.ResumeStrandedPipelinesAsync(stoppingToken);
                // A Running run whose monitor crashed (a database timeout, say) is watched again
                // without a restart; one whose monitor keeps crashing is failed for a retry.
                await supervisor.ReattachUnmonitoredRunsAsync(stoppingToken);
                // The pre-flight's own sibling to the pipeline resume above (idea 6be68ee2,
                // finding 1, phase one): a daemon restart mid-pre-flight re-runs or adopts it,
                // never skips it — see ResumeStrandedPreflightsAsync's own doc.
                await supervisor.ResumeStrandedPreflightsAsync(stoppingToken);
                // A deliberate h9k task start claim carries no lease and no monitor of its own
                // (task: a do-now session launched by h9k task start is caught within seconds) —
                // this is what notices its session exiting and either delivers it automatically or
                // flags it needs-you, on the same cadence ResumeStrandedPipelinesAsync already runs.
                await supervisor.AdoptDeliberateHeadlessStartsAsync(stoppingToken);
                await engine.SweepExpiredLeasesAsync(stoppingToken);
                // Before claiming: whose dependencies have closed out (or died) since last time.
                await engine.ReevaluateBlockedTasksAsync(stoppingToken);
                IReadOnlyList<ClaimedWork> claimed = await engine.ClaimEligibleAsync(stoppingToken);
                foreach (ClaimedWork work in claimed)
                {
                    await launcher.LaunchAsync(
                        work.TaskId, work.RunId, node.NodeId, node.OwnerId, work.LeaseGeneration, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Dispatch cycle failed; continuing");
            }

            try
            {
                await _doorbell.WaitAsync(_options.PollInterval, stoppingToken);
                while (_doorbell.CurrentCount > 0)
                {
                    await _doorbell.WaitAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        await listener;
    }

    /// <summary>
    /// The startup catch-up report (Decisions Log #31): an immediate closeout sweep —
    /// not waiting for the monitor's first gentle tick — then one log line stating what
    /// happened while the daemon was down. h9k daemon start tails the log for the
    /// marker, so an on-demand daemon's cost is visibly latency, never correctness
    /// (the #29 lesson: down is not death).
    /// </summary>
    private async Task ReportCatchUpAsync(OrphanAdoption adoption, int requeuedLeases, CancellationToken cancellationToken)
    {
        string closeoutSummary;
        try
        {
            CloseoutSweepResult sweep = await closeout.PollOnceAsync(cancellationToken);
            closeoutSummary =
                $"closeout sweep inspected {sweep.RunsInspected} pull request(s) and observed {sweep.MergesObserved} merge(s)";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // The sweep needs gh and the network, both often absent right after a wake
            // or a boot; the monitor retries on its normal cadence.
            closeoutSummary = $"closeout sweep failed ({exception.Message}); the monitor retries on its normal cadence";
        }

        logger.LogInformation(
            "{Marker} — adopted {Adopted} run(s), failed {Failed} orphaned run(s), requeued {Requeued} expired lease(s); {Closeout}",
            DaemonRuntime.CatchUpMarker, adoption.RunsAdopted, adoption.RunsFailed, requeuedLeases, closeoutSummary);
    }

    /// <summary>
    /// Say out loud that a configured <c>MaxConcurrentRuns</c> — the original, pre-#64 key, not
    /// <see cref="DaemonOptions.MaxConcurrentAgentSessions"/> — is no longer read. Originally
    /// (Decisions Log #64) the ceiling moved from this run-denominated key to the session-
    /// denominated <c>MaxConcurrentAgentSessions</c>, so the old number could not be carried over
    /// as an alias without silently meaning something else — a tower told to run four would get
    /// four sessions, which is one or two runs. Decisions Log #111 has since moved the ceiling back
    /// to a run-denominated key, <see cref="DaemonOptions.MaxConcurrentTaskRuns"/>, which this
    /// retired key's own value would in fact carry over unchanged — but binding it quietly would
    /// still be a guess about intent (AGENTS.md: never guess at unobserved facts): the two
    /// denominations only coincide again today, and an operator who set this key and forgot about
    /// it should not have that guess made silently on a future re-denomination either. Binding it
    /// quietly would be a guess about intent, and dropping it quietly would leave an operator
    /// watching a ceiling they thought they had raised. So it is dropped out loud.
    /// </summary>
    private void WarnAboutRetiredCeilingSetting()
    {
        const string retired = "MaxConcurrentRuns";
        if (string.IsNullOrWhiteSpace(configuration.GetSection(DaemonOptions.SectionName)[retired]))
        {
            return;
        }

        logger.LogWarning(
            "{RetiredSetting} is set but is no longer read — the ceiling is now configured directly "
            + "in task runs as {Section}:{Setting} (h9k config set --max-concurrent-task-runs <n>), "
            + "so the old value is not carried over. This node runs on the ceiling logged above "
            + "until you set the new one",
            $"{DaemonOptions.SectionName}:{retired}",
            DaemonOptions.SectionName, nameof(DaemonOptions.MaxConcurrentTaskRuns));
    }

    /// <summary>
    /// Every mistake <see cref="OperatingSettingsReport"/> caught while resolving the ceiling and
    /// session cap logged above, now, so this node's own log carries the same diagnosis
    /// <c>h9k config show</c> and <c>h9k daemon status</c> already print — without this, a
    /// malformed config-file value or an unparseable environment variable is silently floored or
    /// defaulted with nothing in the daemon's own output naming the mistake (independent pre-PR
    /// review, cycle 1, adversarial lens: none of this was logged before, where every one of these
    /// used to be a loud <c>ConfigurationBinder</c> startup crash instead). The consequence sentence
    /// itself is <see cref="ConfigFileProblem.DescribeConsequence"/>, not a hand-copy of the CLI
    /// rendering — <c>Hall9k.Cli.Infrastructure.OperatingSettingsRendering</c> lives in
    /// <c>Hall9k.Cli</c>, which the reference graph forbids the daemon from referencing, so sharing
    /// the sentence means it has to live in Domain, where both projects can reach it (independent
    /// pre-PR review, cycle 2, adversarial lens: this used to interpolate the raw
    /// <see cref="ConfigFileProblemConsequence"/> enum member instead of prose).
    /// </summary>
    private void WarnAboutUnusableConcurrencySettings()
    {
        if (concurrencySettings.ConfigFileProblem is { } problem)
        {
            logger.LogWarning("{Message} {Consequence}", problem.Message, problem.DescribeConsequence());
        }

        foreach (string unusable in concurrencySettings.UnusableEnvironmentVariables)
        {
            logger.LogWarning("{Message}", unusable);
        }
    }

    private async Task WaitForPostgresAsync(CancellationToken cancellationToken)
    {
        TimeSpan delay = TimeSpan.FromSeconds(1);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using NpgsqlConnection connection = new(ConnectionString());
                await connection.OpenAsync(cancellationToken);
                logger.LogInformation("Postgres reachable");
                return;
            }
            catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
            {
                logger.LogWarning("Postgres not reachable yet ({Message}); retrying in {Delay}s",
                    exception.Message, delay.TotalSeconds);
                await Task.Delay(delay, cancellationToken);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
            }
        }
    }

    private async Task ListenForDoorbellAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using NpgsqlConnection connection = new(ConnectionString());
                await connection.OpenAsync(cancellationToken);
                connection.Notification += (_, args) =>
                {
                    logger.LogDebug("Doorbell: {Payload}", args.Payload);
                    _doorbell.Release();
                };

                await using (NpgsqlCommand listen = new("LISTEN hall9k", connection))
                {
                    await listen.ExecuteNonQueryAsync(cancellationToken);
                }

                logger.LogInformation("Listening on channel 'hall9k'");
                while (!cancellationToken.IsCancellationRequested)
                {
                    await connection.WaitAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Doorbell listener dropped; reconnecting in 5s");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>
    /// The migration every task-projection shape change needs (Decisions Log #34, #61), run at
    /// startup because the dispatcher and the attention pane are the things that break without
    /// it. A failure is logged rather than fatal: taking the daemon down would stop the tasks
    /// that are fine along with the ones that are stale, and the next start tries again.
    /// </summary>
    private async Task BackfillLifecycleProjectionsAsync(CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<Guid> rebuilt = await TaskLifecycleProjectionBackfill.RunAsync(store, cancellationToken);
            if (rebuilt.Count > 0)
            {
                logger.LogInformation(
                    "Re-projected {Count} task(s) whose documents were written before a projection "
                    + "shape change — an absent field reads as nothing recorded, which is how a task "
                    + "becomes unclaimable or loses the reason it is held for",
                    rebuilt.Count);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception,
                "Re-projecting out-of-date task documents failed. Tasks last projected before a "
                + "projection shape change will misread until this succeeds; the next daemon start "
                + "retries it");
        }
    }

    /// <summary>
    /// The migration the fan-out redesign's field rename needs (backlog 31), run at startup for
    /// the same reason <see cref="BackfillLifecycleProjectionsAsync"/> is: <c>h9k idea show</c>
    /// and the project-home render sweep both read the renamed fields straight off the document.
    /// A failure is logged rather than fatal, and the next start tries again.
    /// </summary>
    private async Task BackfillIdeaProjectionsAsync(CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<Guid> rebuilt = await IdeaDetailsProjectionBackfill.RunAsync(store, cancellationToken);
            if (rebuilt.Count > 0)
            {
                logger.LogInformation(
                    "Re-projected {Count} idea(s) whose documents were written before the fan-out "
                    + "redesign renamed the ending fields — an absent field reads as no reason, date, "
                    + "or task link ever recorded",
                    rebuilt.Count);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception,
                "Re-projecting out-of-date idea documents failed. Ideas last projected before the "
                + "fan-out redesign will misread their ending until this succeeds; the next daemon "
                + "start retries it");
        }
    }

    /// <summary>
    /// The migration the prompt feed's own projection change needs (idea d805fd8b, piece 5), run
    /// at startup for the same reason the two above are: a lesson row written before the
    /// recording node existed reads as an agent run on a node nobody observed, so it is held out
    /// of every prompt and described that way to a reader, when the event's own metadata says
    /// otherwise. A failure is logged rather than fatal, and the next start tries again.
    /// </summary>
    private async Task BackfillLearningProjectionsAsync(CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<Guid> rebuilt = await LearningDetailsProjectionBackfill.RunAsync(store, cancellationToken);
            if (rebuilt.Count > 0)
            {
                logger.LogInformation(
                    "Re-projected {Count} lesson(s) whose documents were written before the recording "
                    + "node was projected onto them — an absent node reads as one nobody observed, which "
                    + "holds this node's own agent-recorded lessons out of every prompt",
                    rebuilt.Count);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception,
                "Re-projecting out-of-date lesson documents failed. Lessons last projected before the "
                + "recording node landed will read as recorded on an unobserved node until this "
                + "succeeds; the next daemon start retries it");
        }
    }

    /// <summary>
    /// The migration the team-history catch-up needs, run at startup for the same reason the
    /// backfills above are: a project document written before its per-field stamps existed has
    /// none, so a pre-switch-on head delivered after the tail would overwrite newer team settings
    /// and prompt addenda. A failure is logged rather than fatal, and the next start tries again.
    /// </summary>
    private async Task BackfillProjectProjectionsAsync(CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<Guid> rebuilt = await ProjectDetailsProjectionBackfill.RunAsync(store, cancellationToken);
            if (rebuilt.Count > 0)
            {
                logger.LogInformation(
                    "Re-projected {Count} project(s) whose documents were written before per-field "
                    + "team stamps existed — without them an older replicated change would overwrite "
                    + "a newer team setting",
                    rebuilt.Count);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception,
                "Re-projecting out-of-date project documents failed. Projects last projected before "
                + "per-field team stamps existed can take an older replicated change over a newer one "
                + "until this succeeds; the next daemon start retries it");
        }
    }

    /// <summary>
    /// The fix for a task, idea, epic or run stream whose own genesis event never arrived before
    /// this build's replication guard existed; <see cref="HeadlessReplicatedStreamRepair"/>'s own
    /// doc. Run at startup, right beside the two backfills above, for the identical reason: nothing
    /// removes the partially-applied documents, frees the stream to receive a genuine genesis
    /// later, or releases the lease an abandoned claim left on one until this runs. Idempotent, so a
    /// start with nothing to fix says nothing; a failure is logged rather than fatal, and the next
    /// daemon start retries it.
    /// </summary>
    private async Task RepairHeadlessReplicatedStreamsAsync(CancellationToken cancellationToken)
    {
        try
        {
            HeadlessReplicatedStreamRepair.Report report =
                await HeadlessReplicatedStreamRepair.RunAsync(store, DateTimeOffset.UtcNow, cancellationToken);
            if (report.Repaired.Count > 0)
            {
                logger.LogInformation(
                    "Repaired {Count} partial replicated stream(s) whose own genesis event never arrived: the "
                    + "partially-applied documents are gone and every replicated record already received is "
                    + "held, ready to complete the moment a future pull or catch-up finally delivers the genesis",
                    report.Repaired.Count);
            }

            foreach (PartialReplicatedStreamRepairPlan plan in report.Repaired
                .Where(repaired => repaired.DroppedNativeEventTypes.Count > 0))
            {
                logger.LogWarning(
                    "Partial stream {StreamId}'s repair dropped this node's own native event(s) {DroppedEventTypes} "
                    + "rather than re-holding them, because replaying a claim after the genesis lands would leave "
                    + "the task Working with no run alive to conclude it. Run named by the claim among them: "
                    + "{ClaimedRunId}. Whatever TaskLease this stream carried was deleted in the same commit, so "
                    + "the dispatcher stops counting it as a live slot",
                    plan.StreamId,
                    string.Join(", ", plan.DroppedNativeEventTypes),
                    // Never a stand-in id: a stream whose dropped events carried no claim at all
                    // (a lone dependency-completed) has no run to name, and says so.
                    plan.ClaimedRunId?.ToString() ?? "none");
            }

            foreach (HeadlessReplicatedStreamRepair.Skipped skipped in report.Skipped)
            {
                logger.LogWarning(
                    "Partial replicated stream {StreamId} was left exactly as it is rather than repaired: {Reason}",
                    skipped.StreamId, skipped.Reason);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception,
                "Repairing a partial replicated stream failed. Its stream is not yet freed for a future genesis "
                + "to start, and a lease an abandoned claim left on it still counts against this node's run "
                + "ceiling; the next daemon start retries it");
        }
    }

    /// <summary>
    /// This node's own one-time gate-set-acceptance baseline (security review idea 6be68ee2,
    /// process-injection finding 1, the local half): guarded on <see cref="NodeDetails.GateAcceptanceBaselinedAt"/>,
    /// a NodeScoped marker rather than per-project state, so a project that joins after this sweep
    /// ever runs is never swept up in a LATER restart's own re-check — by then it also reads
    /// "nothing accepted yet", the identical shape the baseline exists to seed once and never again.
    /// The accepted weakness this baseline carries (named in the origin finding): a malicious gate
    /// set that arrived by replication before this node's first start after the feature shipped is
    /// baselined as accepted along with every genuine one, since nothing here yet distinguishes it
    /// from a set an operator actually vetted.
    /// </summary>
    private async Task BaselineProjectGateAcceptanceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using IDocumentSession session = store.LightweightSession();
            NodeDetails? self = await session.LoadAsync<NodeDetails>(node.NodeId, cancellationToken);
            if (self?.GateAcceptanceBaselinedAt is not null)
            {
                return;
            }

            IReadOnlyList<ProjectDetails> projects = await session.Query<ProjectDetails>().ToListAsync(cancellationToken);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            List<ProjectDetails> baselined = [];
            foreach (ProjectDetails project in projects.Where(project => project.AcceptedVerifyCommands is null))
            {
                session.Events.Append(
                    project.Id, new ProjectGateSetAccepted(project.Id, project.VerifyCommands, node.OwnerId, now));
                baselined.Add(project);
            }

            session.Events.Append(node.NodeId, new ProjectGateAcceptanceBaselined(node.NodeId, now));
            await session.SaveChangesAsync(cancellationToken);

            // Names each baselined project and the gate set it adopted, not just a count
            // (independent pre-PR review, cycle 1, conformance lens, medium): this printed record
            // is the only mitigation the origin finding attaches to the accepted weakness this
            // baseline carries — a malicious gate set already replicated in before this node's
            // first start after the feature shipped is baselined as accepted along with every
            // genuine one — so an operator auditing the upgrade needs to see exactly which
            // projects and which commands became trusted, not just how many. RelayedText.Printable
            // (via GateSetAcceptanceDisplay) because a project's own name is replicated
            // (ProjectRenamed is ProjectScoped) with no restriction on its characters.
            logger.LogInformation(
                "Gate-set-acceptance baseline: {Count} project(s) with nothing accepted yet were baselined "
                + "to their current verify gate set on this node",
                baselined.Count);
            foreach (ProjectDetails project in baselined)
            {
                logger.LogInformation(
                    "Gate-set-acceptance baseline: '{ProjectName}' baselined to: {GateList}",
                    RelayedText.Printable(project.Name),
                    project.VerifyCommands.Count == 0
                        ? "(no gates configured)"
                        : string.Join("; ", GateSetAcceptanceDisplay.FormatGateList(project.VerifyCommands)));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception,
                "Gate-set-acceptance baseline failed. This node's marker was not recorded, so it retries "
                + "at the next daemon start; until it succeeds, a project with nothing yet accepted holds "
                + "its own queue and every run's next gate entry here");
        }
    }

    private async Task PruneRegisteredRepositoriesAsync(CancellationToken cancellationToken)
    {
        await using Marten.IQuerySession query = store.QuerySession();
        IReadOnlyList<ProjectDetails> projects = await query.Query<ProjectDetails>().ToListAsync(cancellationToken);
        foreach (ProjectDetails project in projects)
        {
            try
            {
                await worktrees.PruneAsync(project.RepositoryPath, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Worktree prune failed for {Repository}", project.RepositoryPath);
            }
        }
    }

    private string ConnectionString() => connection.ConnectionString;
}
