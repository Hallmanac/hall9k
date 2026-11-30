using FluentAssertions;
using Hall9k.Cli.Commands;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Projections;
using Hall9k.Domain.Infrastructure.Ids;
using Xunit;

namespace Hall9k.Tests.Cli;

/// <summary>
/// The second surface (Decisions Log #66): what the machinery is doing right now, from the run's
/// records plus one observation of the recorded process. The rule the whole surface rests on is
/// that a phase never claims a session is doing something without observing the process.
/// </summary>
public sealed class TaskPhaseSurfaceTests
{
    [Fact]
    public void A_driving_session_registered_beside_the_review_does_not_rename_the_leg_the_run_is_on()
    {
        // h9k task drive's session stays registered through the review loop; it is the person's
        // session, not a stage of the pipeline, so it must not hide the review pass the run waits on.
        Guid runId = DomainId.New();
        RunDetails reviewing = StatusFixtures.Run(runId, RunState.UnderReview, sessionProcessId: null);
        reviewing.ReviewCycle = 1;
        reviewing.ActiveSessions =
        [
            StatusFixtures.Session(AgentRole.Interactive, 9001),
            StatusFixtures.Session(AgentRole.Review, 4711, ReviewLens.Conformance),
        ];

        TaskStatusRow row = StatusFixtures.Compose(StatusFixtures.Task(TaskState.Claimed, runId), reviewing);

        row.Phase.Text.Should().Be("review cycle 1");
        row.Phase.Detail.Should().Be("conformance pending");
    }

    [Fact]
    public void A_phase_that_names_a_session_says_what_was_observed_of_it()
    {
        // Origin incident (2026-08-22): the board said the lane was quiet while a fix agent was
        // editing the worktree, and the orchestrator nearly rewrote history under it. Both
        // readings are on the phase line now, and neither is inferred from the run state.
        Guid runId = DomainId.New();
        RunDetails fixing = StatusFixtures.Run(runId, RunState.UnderReview, sessionRole: AgentRole.Fix);
        fixing.ReviewCycle = 2;

        TaskStatusRow alive = StatusFixtures.Compose(StatusFixtures.Task(TaskState.Claimed, runId), fixing);
        alive.Phase.Text.Should().Be("review cycle 2");
        alive.Phase.Detail.Should().Be("fix session running");
        alive.Phase.Liveness.Should().Be(SessionLiveness.Alive);
        alive.Phase.Markup.Should().Contain("session alive");

        TaskStatusRow gone = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId), fixing, liveness: SessionLiveness.Gone);
        gone.Phase.Liveness.Should().Be(SessionLiveness.Gone);
        gone.Phase.Markup.Should().Contain("recorded process is gone");
    }

    /// <summary>
    /// The blocker-context session runs inside the launch itself, before the run's own process
    /// starts, so the run is still Dispatched while it reads. Origin incident (pre-PR review,
    /// 2026-08-22): the phase was composed from the run state alone, so a live condensing pass
    /// was described as worktree preparation and the branch written to name it correctly sat in
    /// the review leg, where the role can never appear.
    /// </summary>
    [Fact]
    public void A_condensing_pass_is_named_by_its_role_rather_than_by_the_launch_it_runs_inside()
    {
        Guid runId = DomainId.New();

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId),
            StatusFixtures.Run(runId, RunState.Dispatched, sessionRole: AgentRole.Synthesis));

        row.Phase.Text.Should().Be("condensing blocker context");
        row.Phase.Detail.Should().Be("context synthesis running");
        row.Phase.Liveness.Should().Be(SessionLiveness.Alive);
    }

    [Fact]
    public void A_dispatch_with_no_condensing_pass_still_reads_as_the_launch_it_is()
    {
        Guid runId = DomainId.New();

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId),
            StatusFixtures.Run(runId, RunState.Dispatched, sessionProcessId: null));

        row.Phase.Text.Should().Be("starting up");
        row.Phase.Detail.Should().Be("worktree and prompt being prepared");
    }

    /// <summary>
    /// An interactive claim's own Dispatched window is no longer necessarily brief (Decisions Log
    /// #126): by default h9k task drive returns as soon as it prints the prompt, before anyone has
    /// pasted it anywhere, so a claim can sit Dispatched — with no session ever having registered —
    /// for as long as the operator takes to get to it. The generic "worktree and prompt being
    /// prepared" wording above describes a headless run's own brief pre-launch window, not this
    /// one, so an interactive claim gets its own honest phase instead.
    /// </summary>
    [Fact]
    public void An_interactive_claim_awaiting_its_pasted_session_reads_honestly_rather_than_as_still_being_prepared()
    {
        Guid runId = DomainId.New();

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty),
            StatusFixtures.Run(runId, RunState.Dispatched, sessionProcessId: null));

        row.Phase.Text.Should().Be("awaiting a pasted session");
        row.Phase.Detail.Should().Contain("self-registers");
        row.Phase.Liveness.Should().Be(SessionLiveness.NotApplicable);
    }

    /// <summary>
    /// A deliberate h9k task start claim carries the identical Guid.Empty sentinel and can sit
    /// Dispatched indefinitely too, when its own HeadlessLaunch.SpawnDetached throws before
    /// InteractiveSessionStarted ever lands (claude missing from PATH, a stale
    /// HALL9K_CLAUDE_PATH) — but no prompt was ever printed for anyone to paste anywhere, so it
    /// must not share the prompt-handoff claim's own wording (adversarial review, cycle 1).
    /// </summary>
    [Fact]
    public void A_start_it_mine_claim_stuck_at_dispatched_never_claims_a_prompt_was_printed()
    {
        Guid runId = DomainId.New();
        RunDetails run = StatusFixtures.Run(runId, RunState.Dispatched, sessionProcessId: null);
        run.SessionName = "abcd1234-build";

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty), run);

        row.Phase.Text.Should().Be("awaiting launch");
        row.Phase.Detail.Should().NotContain("self-registers", "no prompt was ever printed for h9k task start");
        row.Phase.Detail.Should().Contain("h9k task drive");
        row.Phase.Liveness.Should().Be(SessionLiveness.NotApplicable);
    }

    /// <summary>
    /// A deliberate headless start (h9k task start) whose session exited unattended and could
    /// not be delivered automatically (task: a do-now session launched by h9k task start is
    /// caught within seconds): the origin incident this closes (task ef2fefe5) is exactly this
    /// row reading "building" indefinitely instead.
    /// </summary>
    [Fact]
    public void An_unattended_exit_flag_replaces_building_with_needs_your_input()
    {
        Guid runId = DomainId.New();
        RunDetails run = StatusFixtures.Run(runId, RunState.Running, sessionProcessId: null);
        run.SessionName = "abcd1234-build";
        run.ExitedUnattendedReason =
            "The session ended with uncommitted files still sitting in the worktree: tracked.txt.";

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty), run);

        row.Phase.Text.Should().Be("needs your input");
        row.Phase.Detail.Should().Be(run.ExitedUnattendedReason);
        row.Phase.Liveness.Should().Be(SessionLiveness.NotApplicable);
    }

    /// <summary>
    /// The reason an unattended-exit flag records is never cleared, so once one of the three
    /// levers it names moves the run past Dispatched/Running — h9k task deliver into Verifying,
    /// chief among them — the phase line must stop reading "needs your input" over a run that has
    /// in fact moved on into the gates. Regression for a self-review finding: the first cut of this
    /// check fired on the reason alone, with no state guard, so a delivered run's phase line stayed
    /// stuck on "needs your input" forever after.
    /// </summary>
    [Fact]
    public void An_unattended_exit_flag_stops_reading_needs_your_input_once_the_run_moves_on()
    {
        Guid runId = DomainId.New();
        RunDetails run = StatusFixtures.Run(runId, RunState.Verifying, sessionProcessId: null);
        run.SessionName = "abcd1234-build";
        run.ExitedUnattendedReason = "Agent produced no commits: branch holds nothing beyond 'main'.";

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty), run);

        row.Phase.Text.Should().Be("gates", "h9k task deliver already moved this run past the flag");
        row.Phase.Text.Should().NotBe("needs your input");
    }

    [Fact]
    public void A_run_that_records_no_session_never_reads_as_one_that_is_running()
    {
        Guid runId = DomainId.New();

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId),
            StatusFixtures.Run(runId, RunState.Running, sessionProcessId: null));

        row.Phase.Text.Should().Be("building");
        row.Phase.Liveness.Should().Be(SessionLiveness.NotApplicable);
        row.Phase.Detail.Should().Be("no session recorded");
        row.Phase.Markup.Should().NotContain("session alive");
    }

    [Fact]
    public void A_session_on_another_machine_is_unobserved_rather_than_assumed_either_way()
    {
        Guid runId = DomainId.New();
        RunDetails elsewhere = StatusFixtures.Run(runId, RunState.Running);
        elsewhere.NodeId = DomainId.New();

        TaskStatusContext context = StatusFixtures.Context(elsewhere) with
        {
            // The node the run belongs to is not this one, so its pid names a process in a
            // process table this machine cannot see. The real observer is used here on purpose:
            // this is its rule, not the composer's.
            NodeMachines = new Dictionary<Guid, string> { [elsewhere.NodeId] = "some-other-node" },
            Sessions = ProcessSessionObserver.Instance,
        };

        TaskStatusRow row = TaskStatusComposer.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId), context, StatusFixtures.Now);

        row.Phase.Liveness.Should().Be(SessionLiveness.Unobserved);
        row.Phase.Markup.Should().Contain("not observed here");
    }

    [Fact]
    public void An_interactive_sessions_own_machine_name_is_observable_even_though_its_run_carries_no_node()
    {
        // An interactive claim's RunDispatched records NodeId as the Guid.Empty sentinel, which
        // is never a key in NodeMachines (no NodeDetails document is ever written for it) — so
        // the run-level onThisMachine lookup reads false for every interactive session, however
        // real the process is. ActiveSession.MachineName is what InteractiveSessionLiveness
        // already reads instead (adversarial review, cycle 2); the phase line must agree with it
        // rather than calling the very session that guard can see "not observed here"
        // (adversarial review, cycle 3).
        Guid runId = DomainId.New();
        RunDetails interactive = StatusFixtures.Run(runId, RunState.Running, sessionProcessId: null);
        interactive.ActiveSessions =
        [
            new ActiveSession(AgentRole.Interactive, ReviewLens.Unknown, Environment.ProcessId,
                StatusFixtures.Now, StatusFixtures.ThisMachine),
        ];

        TaskStatusContext context = StatusFixtures.Context(interactive) with
        {
            // Empty rather than the fixture's usual [run.NodeId -> ThisMachine]: a real
            // NodeMachines table never carries an entry for the Guid.Empty sentinel, so the
            // run-level lookup must read false here for the test to mean anything.
            NodeMachines = new Dictionary<Guid, string>(),
            Sessions = ProcessSessionObserver.Instance,
        };

        TaskStatusRow row = TaskStatusComposer.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId), context, StatusFixtures.Now);

        row.Phase.Liveness.Should().NotBe(SessionLiveness.Unobserved,
            "the session's own machine name says this machine can check it");
    }

    [Fact]
    public void A_resumed_session_records_only_a_pid_so_liveness_stays_unobserved()
    {
        // RunResumed carries no process start time (log #5's exit-and-resume), and a bare pid is
        // a lie waiting to happen (log #2). The real observer is the one enforcing this.
        ProcessSessionObserver.Instance.Observe(4711, startedAt: null, onThisMachine: true)
            .Should().Be(SessionLiveness.Unobserved);
        ProcessSessionObserver.Instance.Observe(processId: null, startedAt: null, onThisMachine: true)
            .Should().Be(SessionLiveness.NotApplicable);
    }

    [Fact]
    public void The_review_loop_says_which_leg_and_which_lens_is_still_reading()
    {
        Guid runId = DomainId.New();
        RunDetails reviewing = StatusFixtures.Run(runId, RunState.UnderReview, sessionProcessId: null);
        reviewing.ReviewCycle = 2;
        reviewing.ActiveSessions = [StatusFixtures.Session(AgentRole.Review, 5002, ReviewLens.Adversarial)];

        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Claimed, runId), reviewing)
            .Phase.Detail.Should().Be("adversarial pending");

        // Between passes: the run is still UnderReview and nothing is running, which is exactly
        // the ambiguity the run state alone could never resolve.
        RunDetails between = StatusFixtures.Run(runId, RunState.UnderReview, sessionProcessId: null);
        between.ReviewCycle = 3;
        TaskStatusRow idle = StatusFixtures.Compose(StatusFixtures.Task(TaskState.Claimed, runId), between);
        idle.Phase.Text.Should().Be("review cycle 3");
        idle.Phase.Detail.Should().Be("no session recorded as running");
    }

    [Fact]
    public void The_cycle_is_named_without_a_cap_the_cli_cannot_read()
    {
        // The caps live in DaemonOptions, which the CLI has no access to; "cycle 2 of 3" would
        // be a number nobody here observed (the never-guess rule).
        Guid runId = DomainId.New();
        RunDetails reviewing = StatusFixtures.Run(runId, RunState.UnderReview, sessionRole: AgentRole.Review);
        reviewing.ReviewCycle = 2;

        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Claimed, runId), reviewing)
            .Phase.Text.Should().Be("review cycle 2").And.NotContain(" of ");
    }

    [Fact]
    public void A_cycle_whose_faster_pass_has_exited_is_not_a_run_that_lost_its_process()
    {
        // The cycle's passes are dispatched together and exit in whichever order their diffs
        // allow, so a pass that has already finished sits beside one still reading until the
        // engine collects it. Reading that as "the recorded process is gone" turns a healthy run
        // red and files it under Stalled — the inverse of the incident this surface exists for.
        Guid runId = DomainId.New();
        RunDetails cycle = StatusFixtures.Run(runId, RunState.UnderReview, sessionProcessId: null);
        cycle.ReviewCycle = 1;
        cycle.ActiveSessions =
        [
            StatusFixtures.Session(AgentRole.Review, 5001, ReviewLens.Conformance),
            StatusFixtures.Session(AgentRole.Review, 5002, ReviewLens.Adversarial),
        ];

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId),
            cycle,
            livenessByProcess: new Dictionary<int, SessionLiveness>
            {
                [5001] = SessionLiveness.Alive,
                [5002] = SessionLiveness.Gone,
            });

        row.Phase.Liveness.Should().Be(SessionLiveness.Alive, "a pass is still reading");
        row.Phase.Detail.Should().Be("conformance and adversarial pending");
        row.Stalled.Should().BeFalse();
        row.Group.Should().Be(AttentionBucket.Working);

        // Both gone is the honest Gone: nothing the run believes in is there any more.
        StatusFixtures.Compose(
                StatusFixtures.Task(TaskState.Claimed, runId), cycle, liveness: SessionLiveness.Gone)
            .Phase.Liveness.Should().Be(SessionLiveness.Gone);
    }

    [Fact]
    public void A_gone_interactive_session_is_not_reported_as_a_stalled_process()
    {
        // An interactive claim has no lease or heartbeat (Decisions Log #103): closing the
        // terminal is a normal way to leave, and h9k task drive re-enters the same claim. The
        // dead pid it leaves behind must not misfile the row as a stalled machine failure —
        // the lever that finding would print (h9k logs) is unusable, since an interactive
        // session runs attached to the tty and never writes a stream file (adversarial
        // review, cycle 4).
        Guid runId = DomainId.New();
        RunDetails interactive = StatusFixtures.Run(runId, RunState.Running, sessionProcessId: null);
        interactive.ActiveSessions =
        [
            new ActiveSession(
                AgentRole.Interactive, ReviewLens.Unknown, 4711, StatusFixtures.Now, StatusFixtures.ThisMachine),
        ];

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty),
            interactive,
            liveness: SessionLiveness.Gone);

        row.Stalled.Should().BeFalse();
        row.Attention.NeedsYou.Should().BeFalse();
        row.Group.Should().Be(AttentionBucket.Working);

        // The phase line is what an operator actually reads, and it drew the identical
        // misfiling one field over: "building · the recorded process is gone" in red reports a
        // normal terminal close as a machine failure, for a state PLAN.md #103 defines as normal
        // and re-enterable with h9k task drive (adversarial review, cycle 1).
        row.Phase.Text.Should().Be("building");
        row.Phase.Liveness.Should().Be(SessionLiveness.NotApplicable);
        row.Phase.Markup.Should().NotContain("recorded process is gone");
        row.Phase.Markup.Should().Contain("h9k task drive re-enters this claim");
    }

    [Fact]
    public void An_interactive_claim_unobserved_on_another_machine_is_not_read_as_reenterable()
    {
        // Unobserved (a session recorded live on another machine this one cannot check) must not
        // fall into the same branch as Gone/NotApplicable: telling this machine's reader "closing
        // the terminal is a normal way to leave" about a claim that, as far as anyone here can
        // honestly say, is still attached would invite exactly the collision h9k task drive
        // --force exists to gate behind a human attestation (adversarial review, cycle 1).
        Guid runId = DomainId.New();
        RunDetails interactive = StatusFixtures.Run(runId, RunState.Running);

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty),
            interactive,
            liveness: SessionLiveness.Unobserved);

        row.Phase.Liveness.Should().Be(SessionLiveness.Unobserved);
        row.Phase.Markup.Should().Contain("not observed here");
        row.Phase.Markup.Should().NotContain("h9k task drive re-enters this claim");
    }

    [Fact]
    public void An_interactive_claim_that_exited_normally_still_reads_as_reenterable()
    {
        // InteractiveSessionEnded (a normal /exit or Ctrl+D) clears ActiveSessions entirely, so
        // ActiveRole(run) reads Unknown and the observed session reads NotApplicable rather than
        // Gone — neither of which the old guard (session == Gone && ActiveRole == Interactive)
        // could ever see, so the row fell through to the ordinary Running case and read as an
        // unattended headless run with no session recorded (adversarial review, cycle 4). The
        // discriminator has to be task.ClaimedByNodeId, the Guid.Empty sentinel every other
        // command on this surface reads, because it is the only thing that survives the session
        // ending.
        Guid runId = DomainId.New();
        RunDetails interactive = StatusFixtures.Run(runId, RunState.Running, sessionProcessId: null);

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty), interactive);

        row.Phase.Text.Should().Be("building");
        row.Phase.Liveness.Should().Be(SessionLiveness.NotApplicable);
        row.Phase.Markup.Should().NotContain("no session recorded");
        row.Phase.Markup.Should().Contain("h9k task drive re-enters this claim");
    }

    [Fact]
    public void An_interactive_claim_untouched_past_the_configured_days_nudges_needs_you()
    {
        // A human-held claim has no lease or heartbeat by design (Decisions Log #103), so the
        // only remedy for a forgotten one is the attention pane asking about it — never an
        // automatic reclaim (idea 3ba186b6).
        Guid runId = DomainId.New();
        RunDetails interactive = StatusFixtures.Run(runId, RunState.Running, sessionProcessId: null);
        interactive.LastInteractiveActivityAt = StatusFixtures.Now.AddDays(-4);

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty),
            interactive,
            interactiveClaimStaleAfterDays: 3);

        row.Attention.NeedsYou.Should().BeTrue();
        row.Group.Should().Be(AttentionBucket.NeedsYou);
        row.Attention.Cause.Should().Contain("last recorded activity").And.NotContain("untouched for");
        row.Attention.Lever.Should().Contain("h9k task drive").And.Contain("h9k task handback");
    }

    /// <summary>
    /// The run-state guard alone (Dispatched/Running) is not enough: a claim's interactive
    /// session this machine can see is genuinely alive right now still read run.State ==
    /// Running, so the nudge fired anyway (conformance review, cycle 2) and advertised two
    /// levers that both refuse — <c>InteractiveSessionLiveness.EnsureNotAttachedElsewhere</c>
    /// refuses <c>h9k task drive</c> re-entry and <c>h9k task handback</c> alike for a session it
    /// observes alive, and does not honour <c>--force</c> for that case. Gating on
    /// <c>phase.Liveness</c> — which is what that guard itself would observe — closes it.
    /// </summary>
    [Fact]
    public void An_interactive_claim_with_a_session_observed_alive_right_now_does_not_nudge()
    {
        Guid runId = DomainId.New();
        RunDetails interactive = StatusFixtures.Run(runId, RunState.Running, sessionProcessId: null);
        interactive.LastInteractiveActivityAt = StatusFixtures.Now.AddDays(-4);
        interactive.ActiveSessions =
        [
            new ActiveSession(
                AgentRole.Interactive, ReviewLens.Unknown, 4711, StatusFixtures.Now, StatusFixtures.ThisMachine),
        ];

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty),
            interactive,
            liveness: SessionLiveness.Alive,
            interactiveClaimStaleAfterDays: 3);

        row.Phase.Liveness.Should().Be(SessionLiveness.Alive);
        row.Attention.Cause.Should().NotContain("last recorded activity").And.NotContain("was claimed");
        row.Attention.NeedsYou.Should().BeFalse();
    }

    /// <summary>
    /// Unobserved (a session recorded on another machine this one cannot check) must not nudge
    /// either, for the identical reason Alive does not: the phase line above already reads
    /// "liveness not observed here" rather than claiming the claim is re-enterable
    /// (<c>TaskPhaseComposer</c>'s own interactive branch admits only Gone or NotApplicable), and
    /// <c>InteractiveSessionLiveness.EnsureNotAttachedElsewhere</c> refuses both
    /// <c>h9k task drive</c> and <c>h9k task handback</c> for exactly this observation without
    /// <c>--force</c> — advertising them free would be the same "never advise a lever the
    /// platform will refuse" defect the Alive guard above exists to prevent (conformance and
    /// adversarial review, cycle 4).
    /// </summary>
    [Fact]
    public void An_interactive_claim_unobserved_on_another_machine_does_not_nudge()
    {
        Guid runId = DomainId.New();
        RunDetails interactive = StatusFixtures.Run(runId, RunState.Running, sessionProcessId: null);
        interactive.LastInteractiveActivityAt = StatusFixtures.Now.AddDays(-4);
        interactive.ActiveSessions =
        [
            new ActiveSession(AgentRole.Interactive, ReviewLens.Unknown, 4711, StatusFixtures.Now, "machine-a"),
        ];

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty),
            interactive,
            liveness: SessionLiveness.Unobserved,
            interactiveClaimStaleAfterDays: 3);

        row.Phase.Liveness.Should().Be(SessionLiveness.Unobserved);
        row.Attention.Cause.Should().NotContain("last recorded activity").And.NotContain("was claimed");
        row.Attention.NeedsYou.Should().BeFalse();
    }

    /// <summary>
    /// A blank <c>MachineName</c> (a stream written before the field existed) is not the same
    /// unobservable fact as a name that names a real other machine: it also reads Unobserved here
    /// (<c>SessionOnThisMachine</c> falls back to the run-level answer, which is always false for
    /// an interactive claim's <see cref="Guid.Empty"/> sentinel node), but
    /// <c>InteractiveSessionLiveness.EnsureNotAttachedElsewhere</c> proceeds without <c>--force</c>
    /// for exactly this claim, so both advertised levers would actually work — the nudge has to
    /// reach it too, or the oldest claims (the population it exists for) could never be nudged
    /// (adversarial review, cycle 6).
    /// <para>
    /// <see cref="RunDetails.LastInteractiveActivityAt"/> is null here rather than set, and
    /// <see cref="RunDetails.InteractiveSessionCount"/> is positive: that is the only shape a real
    /// blank-<c>MachineName</c> document can actually have (conformance review, cycle 7) —
    /// <c>RunDetailsProjection.StartSession</c> writes <c>MachineName</c> and
    /// <c>LastInteractiveActivityAt</c> together on every <c>InteractiveSessionStarted</c>/
    /// <c>Ended</c>, so a still-blank name is itself proof no touch has landed since machine-name
    /// tracking began, while <c>InteractiveSessionCount</c> was already being incremented before
    /// that tracking existed. A non-null timestamp beside a blank name cannot occur on a real
    /// projection and would silently hide a regression where the guard below (correctly) still
    /// suppresses the nudge because it saw a timestamp, not because this arm actually worked.
    /// </para>
    /// </summary>
    [Fact]
    public void An_interactive_claim_unobserved_with_a_blank_machine_name_still_nudges()
    {
        Guid runId = DomainId.New();
        RunDetails interactive = StatusFixtures.Run(
            runId, RunState.Running, sessionProcessId: null, dispatchedAt: StatusFixtures.Now.AddDays(-4));
        interactive.InteractiveSessionCount = 1;
        interactive.ActiveSessions =
        [
            new ActiveSession(AgentRole.Interactive, ReviewLens.Unknown, 4711, StatusFixtures.Now),
        ];

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty),
            interactive,
            liveness: SessionLiveness.Unobserved,
            interactiveClaimStaleAfterDays: 3);

        row.Phase.Liveness.Should().Be(SessionLiveness.Unobserved);
        row.Attention.NeedsYou.Should().BeTrue();
        // InteractiveSessionCount is positive here, so the wording must not claim no touch was ever
        // recorded (conformance review, cycle 1 following cycle 7's own reading of that field) — it
        // says a touch happened before this machine tracked exact touch times instead.
        row.Attention.Cause.Should().Contain("was claimed")
            .And.Contain("activity recorded before this machine tracked exact touch times")
            .And.NotContain("has not recorded a touch since");
    }

    /// <summary>
    /// Once <c>h9k task deliver</c> hands the run to the standard pipeline, the task can still
    /// read Claimed+interactive for the whole review loop — <c>TaskHandbackCommand</c> and
    /// <c>TaskDriveCommand</c> both refuse once <c>run.State</c> is past Dispatched/Running
    /// (adversarial pre-PR review, cycle 1) — so the nudge must not fire there either: both levers
    /// it would advertise are ones the platform refuses.
    /// </summary>
    [Fact]
    public void A_delivered_interactive_claim_does_not_nudge_even_when_long_untouched()
    {
        Guid runId = DomainId.New();
        RunDetails delivered = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null);
        delivered.LastInteractiveActivityAt = StatusFixtures.Now.AddDays(-4);

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty),
            delivered,
            interactiveClaimStaleAfterDays: 3);

        row.Attention.Cause.Should().NotContain("last recorded activity");
    }

    [Fact]
    public void An_interactive_claim_touched_within_the_configured_days_does_not_nudge()
    {
        Guid runId = DomainId.New();
        RunDetails interactive = StatusFixtures.Run(runId, RunState.Running, sessionProcessId: null);
        interactive.LastInteractiveActivityAt = StatusFixtures.Now.AddDays(-1);

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty),
            interactive,
            interactiveClaimStaleAfterDays: 3);

        row.Attention.NeedsYou.Should().BeFalse();
    }

    [Fact]
    public void An_interactive_claim_with_no_recorded_touch_falls_back_to_when_it_was_claimed()
    {
        // LastInteractiveActivityAt is null until the claim's first InteractiveSessionStarted —
        // never guessed at as more recent than the claim's own DispatchedAt.
        Guid runId = DomainId.New();
        RunDetails interactive = StatusFixtures.Run(
            runId, RunState.Running, sessionProcessId: null, dispatchedAt: StatusFixtures.Now.AddDays(-4));

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty),
            interactive,
            interactiveClaimStaleAfterDays: 3);

        row.Attention.NeedsYou.Should().BeTrue();
        row.Attention.Cause.Should().Contain("was claimed").And.NotContain("last recorded activity");
    }

    /// <summary>
    /// AutoPrReviewEngine's Now speed (independent pre-PR review, cycle 1, both lenses) launches a
    /// headless pr-review run under the identical Guid.Empty sentinel an attended h9k task drive
    /// claim uses, but its session name (SessionRoleName.ReviewAdversarial) carries neither the
    /// -build nor the -interactive-claim suffix the phase's own discrimination used to rely on, so
    /// it used to fall into the "closing the terminal is normal" branch built for an attended
    /// claim — a branch TaskDriveCommand refuses outright for a pr-review task, so nobody could
    /// ever act on the lever it printed. Excluding the type lets it fall through to the ordinary
    /// state-based phase instead, which reports a genuinely gone headless process honestly.
    /// </summary>
    [Fact]
    public void A_gone_auto_pr_review_headless_session_is_not_misread_as_an_attended_claim()
    {
        Guid runId = DomainId.New();
        RunDetails run = StatusFixtures.Run(runId, RunState.Running);
        run.SessionName = "abcd1234-review-adversarial-1";

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty, type: TaskType.PrReview),
            run,
            liveness: SessionLiveness.Gone);

        row.Phase.Text.Should().Be("building");
        row.Phase.Liveness.Should().Be(SessionLiveness.Gone);
        row.Phase.Markup.Should().Contain("recorded process is gone");
        row.Phase.Markup.Should().NotContain("h9k task drive re-enters this claim");
        row.Stalled.Should().BeTrue("a headless run's own dead process is a genuine failure, unlike an interactive claim's expected-gone one");
        row.Attention.Lever.Should().NotContain("h9k task drive");
    }

    /// <summary>
    /// The identical exclusion for the Dispatched leg (independent pre-PR review, cycle 1, both
    /// lenses): nothing was ever printed for a human to paste for a headless pr-review launch, so
    /// the "awaiting a pasted session" wording built for an attended claim must not describe it.
    /// </summary>
    [Fact]
    public void An_auto_pr_review_headless_claim_stuck_at_dispatched_is_not_misread_as_awaiting_a_pasted_session()
    {
        Guid runId = DomainId.New();
        RunDetails run = StatusFixtures.Run(runId, RunState.Dispatched, sessionProcessId: null);
        run.SessionName = "abcd1234-review-adversarial-1";

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty, type: TaskType.PrReview), run);

        row.Phase.Text.Should().Be("starting up");
        row.Phase.Markup.Should().NotContain("h9k task drive");
    }

    /// <summary>
    /// The mirror of <see cref="An_interactive_claim_unobserved_with_a_blank_machine_name_still_nudges"/>:
    /// the identical shape (Unobserved, a positive InteractiveSessionCount) fires that nudge for a
    /// real h9k task drive claim, but a pr-review task can never carry one — TaskDriveCommand and
    /// TaskStartCommand both refuse a pr-review task outright, so every Guid.Empty-claimed
    /// pr-review task reached this state only through AutoPrReviewEngine's Now speed. Nudging
    /// toward h9k task drive here would advise a lever the platform refuses — the exact rule this
    /// arm's own comment states.
    /// </summary>
    [Fact]
    public void An_auto_pr_review_headless_claim_never_gets_the_interactive_claim_nudge()
    {
        Guid runId = DomainId.New();
        RunDetails run = StatusFixtures.Run(
            runId, RunState.Running, sessionProcessId: 4711, dispatchedAt: StatusFixtures.Now.AddDays(-4));
        run.SessionName = "abcd1234-review-adversarial-1";
        run.InteractiveSessionCount = 1;

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty, type: TaskType.PrReview),
            run,
            liveness: SessionLiveness.Unobserved,
            interactiveClaimStaleAfterDays: 3);

        row.Attention.NeedsYou.Should().BeFalse();
        row.Attention.Lever.Should().NotContain("h9k task drive");
    }

    /// <summary>
    /// <c>LastInteractiveActivityAt</c> null does not by itself mean never touched: a document
    /// written before the field existed reads that way forever, until its claim's next attach or
    /// detach rewrites it for real (<c>RunDetails.cs</c>'s own doc comment). A positive
    /// <c>InteractiveSessionCount</c> is the tell that touches did happen, and
    /// <c>DispatchedAt</c> — the claim's own start, not a fallback for its last touch — can
    /// understate the real last touch by however long the claim has been open. Asserting
    /// staleness off it would be the exact unobserved-fact guess this nudge otherwise refuses to
    /// make, so it stays silent on this claim rather than risk telling an operator who was here
    /// recently that they have not been seen in days (conformance review, cycle 6).
    /// </summary>
    [Fact]
    public void An_interactive_claim_touched_before_the_timestamp_field_existed_does_not_nudge()
    {
        Guid runId = DomainId.New();
        RunDetails interactive = StatusFixtures.Run(
            runId, RunState.Running, sessionProcessId: null, dispatchedAt: StatusFixtures.Now.AddDays(-10));
        interactive.InteractiveSessionCount = 2;

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty),
            interactive,
            interactiveClaimStaleAfterDays: 3);

        row.Attention.NeedsYou.Should().BeFalse();
    }

    [Fact]
    public void A_check_name_from_github_cannot_repaint_the_board_it_is_printed_on()
    {
        // FailingChecks is read off gh pr view, so a workflow job is named by whoever named it.
        // EscapeMarkup alone neutralises Spectre's syntax and not the terminal's, and a newline
        // in the detail would break the one-line guarantee the layout tests measure.
        Guid runId = DomainId.New();
        RunDetails failing = StatusFixtures.Run(
            runId, RunState.ChecksFailing, sessionProcessId: null, pullRequestNumber: 24);
        failing.FailingChecks = ["build\u001b[31m (ubuntu)\nfake row"];

        string markup = StatusFixtures.Compose(
                StatusFixtures.Task(TaskState.Done, runId, "https://github.com/x/y/pull/24"), failing)
            .Phase.Markup;

        markup.Should().NotContain("\u001b", "an escape sequence would repaint the rows above this one");
        markup.Should().NotContain("\n", "a newline would break the one-line guarantee the layout is measured against");
        markup.Should().Contain("build[[31m (ubuntu) fake row",
            "the escape is dropped, the newline folds to a space, and Spectre's syntax is escaped");
    }

    [Fact]
    public void The_two_meanings_of_the_old_closing_out_read_differently()
    {
        // Origin incident (2026-08-22, PR 24). Same lifecycle state, opposite answers to
        // "is it my turn?", and the phase line is what separates them.
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/24";

        TaskStatusRow followUp = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, pullRequest),
            StatusFixtures.Run(runId, RunState.Running, pullRequestNumber: 24));
        TaskStatusRow yours = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, pullRequest),
            StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24));

        followUp.State.Should().Be(yours.State, "both are Delivered — the state is not what tells them apart");
        followUp.Phase.Text.Should().Be("follow-up on PR #24: building");
        followUp.Phase.Liveness.Should().Be(SessionLiveness.Alive);
        yours.Phase.Text.Should().Be("watching PR #24");
        yours.Phase.Liveness.Should().Be(SessionLiveness.NotApplicable, "nothing is running, so nothing is claimed");
    }

    [Fact]
    public void A_follow_up_that_has_not_started_says_that_rather_than_nothing()
    {
        Guid runId = DomainId.New();

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Queued, runId, "https://github.com/x/y/pull/24"),
            StatusFixtures.Run(runId, RunState.Completed, sessionProcessId: null, pullRequestNumber: 24));

        row.State.Should().Be(LifecycleState.Delivered);
        row.Phase.Text.Should().Contain("follow-up queued");
        row.Phase.Detail.Should().Be("not claimed yet",
            "why it has not been claimed is a question only a measurement answers");
    }

    [Fact]
    public void A_follow_up_a_full_node_is_holding_back_names_the_ceiling_holding_it()
    {
        // The closeout monitor reopens a task for a failing check or a review thread: Queued
        // again, its run superseded, its pull request still on it. The dispatcher sees an
        // ordinary queued task and defers it at the ceiling, so the phase line has to say so —
        // the row is Delivered work whose follow-up is not running, and a line that said only
        // "follow-up queued" left a human hunting for a fault that was not there.
        Guid runId = DomainId.New();
        TaskListItem reopened = StatusFixtures.Task(TaskState.Queued, runId, "https://github.com/x/y/pull/24");
        RunDetails superseded = StatusFixtures.Run(
            runId, RunState.Superseded, sessionProcessId: null, pullRequestNumber: 24);

        TaskStatusRow held = StatusFixtures.Compose(
            reopened, superseded, pressure: new DispatchPressure(LiveRuns: 3, MaxConcurrentRuns: 3));

        held.State.Should().Be(LifecycleState.Delivered, "the work is pushed; only the follow-up is queued");
        held.Phase.Detail.Should().Be("waiting for a slot — node 3 of 3 running");
        held.WaitingForSlot.Should().BeTrue();

        // A node past its ceiling is holding the queue harder, not less, and says what it is
        // rather than reading as broken arithmetic (Decisions Log #64).
        StatusFixtures.Compose(reopened, superseded, pressure: new DispatchPressure(LiveRuns: 4, MaxConcurrentRuns: 3))
            .Phase.Detail.Should().Be("waiting for a slot — node 4 running, over a ceiling of 3");
    }

    [Fact]
    public void A_follow_up_held_by_a_dependency_says_that_rather_than_claiming_a_dispatch()
    {
        // A task reopened onto its pull request, then unassigned, drafted, given a blocker and
        // assigned again, lands Blocked while still carrying the URL — so it composes Delivered
        // with no run. Read as one of the claimed states it printed the dispatch-handoff line,
        // which asserts a handoff the platform never made on a row it is not dispatching at all.
        TaskListItem held = StatusFixtures.Task(TaskState.Blocked, pullRequest: "https://github.com/x/y/pull/24");
        held.UnmetDependencies = [DomainId.New(), DomainId.New()];

        TaskStatusRow row = StatusFixtures.Compose(held);

        row.State.Should().Be(LifecycleState.Delivered);
        row.Phase.Text.Should().Be("follow-up blocked for PR #24");
        row.Phase.Detail.Should().Be("waiting on 2 dependencies to close out");
        row.Phase.Liveness.Should().Be(SessionLiveness.NotApplicable, "nothing is running, so nothing is claimed");
        row.Attention.NeedsYou.Should().BeFalse("its blockers are alive, so it queues itself");

        // A blocker observed dead is the difference between waiting and stuck, which is what the
        // reader is on this line for; the recorded death itself is quoted on the attention line.
        held.DependencyFailureReason = "blocker 0190a: the run ended without a merge";
        TaskStatusRow stuck = StatusFixtures.Compose(held);
        stuck.Phase.Detail.Should().Be("a blocker will not close out on its own");
        stuck.Attention.Cause.Should().Be("blocker 0190a: the run ended without a merge");
    }

    [Fact]
    public void A_follow_up_names_the_pull_request_before_its_own_run_has_recorded_the_number()
    {
        // A follow-up run records its number only when it pushes (PullRequestUpdated, at the very
        // end), and a follow-up merely queued has no current run at all. Both read the number off
        // the task's URL, exactly as the row's own PR column does — otherwise the whole of a
        // follow-up says "the pull request" while the column beside it says #24.
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/24";

        StatusFixtures.Compose(
                StatusFixtures.Task(TaskState.Claimed, runId, pullRequest),
                StatusFixtures.Run(runId, RunState.Running))
            .Phase.Text.Should().Be("follow-up on PR #24: building");

        TaskListItem queuedWithNumber = StatusFixtures.Task(TaskState.Queued, null, pullRequest);
        queuedWithNumber.FollowUpBranch = "task/follow-up";
        StatusFixtures.Compose(queuedWithNumber)
            .Phase.Text.Should().Be(
                "follow-up queued for PR #24, ready as a follow-up lap on a task past its first pull request");

        // A URL whose shape the parser does not recognize yields no number, so the line names the
        // pull request without one rather than printing a guess.
        TaskListItem queuedNoNumber = StatusFixtures.Task(TaskState.Queued, null, "https://example.test/nope");
        queuedNoNumber.FollowUpBranch = "task/follow-up";
        StatusFixtures.Compose(queuedNoNumber)
            .Phase.Text.Should().Be(
                "follow-up queued for the pull request, ready as a follow-up lap on a task past its first "
                + "pull request");
    }

    /// <summary>
    /// A lap addressing review feedback is dispatched whatever the checks are doing (Decisions Log
    /// #164), so a pull request with unresolved threads and a check still pending
    /// is routinely a queued or claimed follow-up now. The phase line says both halves: that the
    /// lap is dispatched or queued, and how long the check the merge is still waiting on has been
    /// pending — never the pendingness on its own as the reason nothing is happening, which is what
    /// a pull request in a teammate's project read for nine hours.
    /// </summary>
    [Fact]
    public void A_follow_up_row_says_how_long_a_check_has_been_pending_behind_it()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/2042";

        TaskListItem queued = StatusFixtures.Task(TaskState.Queued, null, pullRequest);
        queued.FollowUpChecksPendingSince = StatusFixtures.Now.AddHours(-9);
        queued.FollowUpBranch = "task/follow-up";
        TaskPhase queuedPhase = StatusFixtures.Compose(queued).Phase;
        queuedPhase.Text.Should().Be(
            "follow-up queued for PR #2042, ready as a follow-up lap on a task past its first pull request");
        queuedPhase.Detail.Should().Be("not claimed yet; a check has been pending 9h");

        TaskListItem claimed = StatusFixtures.Task(TaskState.Claimed, runId, pullRequest);
        claimed.FollowUpChecksPendingSince = StatusFixtures.Now.AddHours(-9);
        TaskPhase claimedPhase = StatusFixtures.Compose(claimed, StatusFixtures.Run(runId, RunState.Running)).Phase;
        claimedPhase.Text.Should().Be("follow-up on PR #2042: building");
        claimedPhase.Detail.Should().Contain("a check has been pending 9h");

        // The third follow-up-in-flight arm gets the identical treatment, so no one of the three
        // silently drops the clause. Closeout parks rather than reopening a task with an unmet
        // dependency, so only a manual h9k pr resolve lands a follow-up here today — and that path
        // records no anchor — but the arm is wired the same way as its siblings regardless.
        TaskListItem blocked = StatusFixtures.Task(TaskState.Blocked, null, pullRequest);
        blocked.FollowUpChecksPendingSince = StatusFixtures.Now.AddHours(-9);
        TaskPhase blockedPhase = StatusFixtures.Compose(blocked).Phase;
        blockedPhase.Text.Should().Be("follow-up blocked for PR #2042");
        blockedPhase.Detail.Should().Contain("a check has been pending 9h");

        // Checks complete at dispatch record no anchor, and the line stays exactly as it was before
        // this clause existed rather than reporting a wait nobody observed.
        TaskListItem noPendingCheck = StatusFixtures.Task(TaskState.Queued, null, pullRequest);
        StatusFixtures.Compose(noPendingCheck).Phase.Detail.Should().Be("not claimed yet");
    }

    /// <summary>
    /// Every review thread on a pull request gets a triage disposition before any fix work
    /// (task: every review thread on a pull request gets a triage disposition before any fix
    /// work). Once a follow-up has triaged, the count is folded into the watching phase's own
    /// detail rather than replacing it — the unresolved count still answers "how many", the
    /// triage answers "what happened to them last time". <see cref="RunDetails.ReviewThreadOutcomes"/>
    /// is seeded with an earlier follow-up's own entry too, so this also proves the label reads
    /// <see cref="RunDetails.LastReviewThreadOutcomes"/> rather than the cumulative history — a
    /// second, smaller triage must not make "last triage" report the running total.
    /// </summary>
    [Fact]
    public void A_watched_pull_requests_phase_names_its_last_triage()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/24";
        RunDetails watching = StatusFixtures.Run(runId, RunState.ReviewPending, sessionProcessId: null, pullRequestNumber: 24);
        watching.UnresolvedReviewThreads = 2;
        watching.UnresolvedHumanReviewThreads = 1;
        watching.ReviewThreadOutcomes =
        [
            new ReviewThreadOutcome("PRRC_0", ReviewThreadDisposition.Fix, "an earlier follow-up's own triage", "copilot", IsHuman: false),
            new ReviewThreadOutcome("PRRC_1", ReviewThreadDisposition.Decline, "scratch-repo demonstration", "copilot", IsHuman: false),
            new ReviewThreadOutcome("PRRC_2", ReviewThreadDisposition.Route, "filed as idea abc123", "brianhallmanac", IsHuman: true),
        ];
        watching.LastReviewThreadOutcomes =
        [
            new ReviewThreadOutcome("PRRC_1", ReviewThreadDisposition.Decline, "scratch-repo demonstration", "copilot", IsHuman: false),
            new ReviewThreadOutcome("PRRC_2", ReviewThreadDisposition.Route, "filed as idea abc123", "brianhallmanac", IsHuman: true),
        ];

        TaskStatusRow row = StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), watching);

        row.Phase.Text.Should().Be("watching PR #24");
        row.Phase.Detail.Should().Be("2 unresolved review thread(s), 1 from a human; last triage: 1 decline, 1 route");
    }

    /// <summary>A follow-up's own triage is visible while it is still the live claim, not only once it lands.</summary>
    [Fact]
    public void A_follow_up_in_flight_names_its_own_triage_alongside_its_ordinary_phase()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/24";
        RunDetails triaging = StatusFixtures.Run(runId, RunState.Running, pullRequestNumber: 24);
        triaging.ReviewThreadOutcomes = [new ReviewThreadOutcome("PRRC_1", ReviewThreadDisposition.Fix, "applied the suggested fix")];
        triaging.LastReviewThreadOutcomes = [new ReviewThreadOutcome("PRRC_1", ReviewThreadDisposition.Fix, "applied the suggested fix")];

        TaskStatusRow row = StatusFixtures.Compose(StatusFixtures.Task(TaskState.Claimed, runId, pullRequest), triaging);

        row.Phase.Text.Should().Be("follow-up on PR #24: building");
        row.Phase.Detail.Should().Be("last triage: 1 fix");
    }

    /// <summary>
    /// A run that lands AwaitingReview the moment a follow-up pushes nothing — every triaged
    /// thread declined or routed, none of them fixed — still names its own triage, the same as the
    /// ReviewPending and Claimed/NeedsHuman arms above (independent pre-PR review, cycle 1,
    /// conformance lens: this arm previously dropped the detail at exactly the point a reader asks
    /// "why did that lap push nothing?").
    /// </summary>
    [Fact]
    public void A_follow_up_that_lands_awaiting_review_still_names_its_own_triage()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/24";
        RunDetails awaitingReview = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        awaitingReview.ExternalReviewState = ExternalReviewState.None;
        awaitingReview.LastReviewThreadOutcomes =
        [
            new ReviewThreadOutcome("PRRC_1", ReviewThreadDisposition.Decline, "scratch-repo demonstration", "copilot", IsHuman: false),
            new ReviewThreadOutcome("PRRC_2", ReviewThreadDisposition.Route, "filed as idea abc123", "brianhallmanac", IsHuman: true),
        ];

        TaskStatusRow row = StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), awaitingReview);

        row.Phase.Text.Should().Be("watching PR #24 — awaiting human review");
        row.Phase.Detail.Should().Be("no external review activity observed; last triage: 1 decline, 1 route");
    }

    /// <summary>
    /// A thread a person opened that asked nothing buys no lap (task: a review-feedback follow-up
    /// never answers a human reviewer in the owner's name on its own), so the run rests here with
    /// an unanswered-looking human thread on the pull request and no activity beside it. Without
    /// this clause the board reads as the machinery having missed a person, which is exactly the
    /// impression the FYI exception must not create.
    /// </summary>
    [Fact]
    public void An_advisory_human_thread_is_named_on_the_phase_line_of_a_watched_pull_request()
    {
        Guid runId = DomainId.New();
        RunDetails awaitingReview = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        awaitingReview.ExternalReviewState = ExternalReviewState.None;
        awaitingReview.AdvisoryHumanReviewThreadIds = ["PRRT_fyi"];

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, "https://github.com/x/y/pull/24"), awaitingReview);

        row.Phase.Detail.Should().Be(
            "no external review activity observed (1 human thread asks nothing, not dispatched)");
    }

    /// <summary>The same clause on the other arm, where a lap's own unresolved-thread count is what the line names.</summary>
    [Fact]
    public void An_advisory_human_thread_is_named_beside_the_unresolved_thread_count()
    {
        Guid runId = DomainId.New();
        RunDetails reviewPending = StatusFixtures.Run(
            runId, RunState.ReviewPending, sessionProcessId: null, pullRequestNumber: 24);
        reviewPending.UnresolvedReviewThreads = 2;
        reviewPending.UnresolvedHumanReviewThreads = 2;
        reviewPending.AdvisoryHumanReviewThreadIds = ["PRRT_fyi", "PRRT_nice"];

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, "https://github.com/x/y/pull/24"), reviewPending);

        row.Phase.Detail.Should().Be(
            "2 unresolved review thread(s), 2 from a human (2 human threads ask nothing, not dispatched)");
    }

    [Fact]
    public void Gates_claim_no_session_because_they_run_in_the_daemon()
    {
        Guid runId = DomainId.New();

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId),
            StatusFixtures.Run(runId, RunState.Verifying, sessionProcessId: null));

        row.Phase.Text.Should().Be("gates");
        row.Phase.Liveness.Should().Be(SessionLiveness.NotApplicable);
    }

    [Fact]
    public void A_claim_whose_run_document_has_not_appeared_says_so_and_stays_live_work()
    {
        // TaskClaimed commits in its own transaction and the run document only appears once the
        // launcher has checked a worktree out, so every dispatch spends seconds here. A daemon
        // that dies inside that window leaves the task there until a human moves it, which is
        // exactly when an operator goes looking for it.
        TaskStatusRow row = StatusFixtures.Compose(StatusFixtures.Task(TaskState.Claimed, DomainId.New()));

        row.State.Should().Be(LifecycleState.Working);
        row.Group.Should().Be(AttentionBucket.Working);
        row.Phase.Text.Should().Be("dispatch handoff");
        row.Phase.Detail.Should().Contain("has not appeared yet");
    }

    [Fact]
    public void A_finished_run_under_a_still_claimed_task_says_the_lane_is_empty()
    {
        Guid runId = DomainId.New();

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId),
            StatusFixtures.Run(runId, RunState.Completed, sessionProcessId: null));

        row.Group.Should().Be(AttentionBucket.Working, "the platform still holds the claim");
        row.Phase.Text.Should().Be("run completed");
        row.Phase.Detail.Should().Contain("has not landed yet");
    }

    /// <summary>
    /// A replay conflict, a branch GitHub reads as mergeable that cannot be replayed commit by
    /// commit onto its base, is never described as conflicting with its base.
    /// </summary>
    [Fact]
    public void A_replay_conflict_is_not_described_as_conflicting_with_its_base()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/24";
        RunDetails open = StatusFixtures.Run(runId, RunState.Conflicting, sessionProcessId: null, pullRequestNumber: 24);
        RunDetails replay = StatusFixtures.Run(runId, RunState.Conflicting, sessionProcessId: null, pullRequestNumber: 24);
        replay.LastConflictWasReplay = true;

        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), open)
            .Phase.Detail.Should().Be("conflicts with its base branch; a rebase follow-up is on the way");
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), replay)
            .Phase.Detail.Should().Be(
                "cannot be replayed commit by commit onto its base, though GitHub reports it mergeable; "
                + "a rebase follow-up is on the way");
    }

    /// <summary>
    /// The post-PR review watcher's own readings (origin: PR #50 sat Delivered for 23
    /// minutes with a landed Copilot review nobody had read before the merge), each rendered on
    /// the Delivered phase line — never as a new task lifecycle status. AttentionComposer draws
    /// the identical distinction on its own cause line (Decisions Log #89), covered separately.
    /// </summary>
    [Fact]
    public void The_post_PR_review_watcher_s_readings_are_the_delivered_phase()
    {
        Guid runId = DomainId.New();
        RunDetails landed = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        landed.ExternalReviewState = ExternalReviewState.Landed;
        landed.ExternalReviewThreadCount = 2;

        string pullRequest = "https://github.com/x/y/pull/24";

        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), landed)
            .Phase.Text.Should().Be("watching PR #24 — Copilot review landed");
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), landed)
            .Phase.Detail.Should().Be("2 comment threads");

        // A landed review recorded while the CI picture was still incomplete must not read as the
        // all-clear the case above renders once checks settle (independent pre-PR review, cycle 3)
        // — but what it says about the checks is how long one has been pending, not that they might
        // be (Decisions Log #164; origin: a teammate's project's dead .NET
        // Framework check read pending for nine hours). It no longer hedges the thread count
        // either: the sweep reads unresolved threads whatever the checks are doing now, so
        // "not yet confirmed resolved" would report a gap that is closed.
        RunDetails landedChecksPending = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        landedChecksPending.ExternalReviewState = ExternalReviewState.Landed;
        landedChecksPending.ExternalReviewThreadCount = 2;
        landedChecksPending.ExternalReviewChecksPending = true;
        landedChecksPending.ExternalReviewChecksPendingSince = StatusFixtures.Now.AddHours(-9);
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), landedChecksPending)
            .Phase.Text.Should().Be("watching PR #24 — Copilot review landed");
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), landedChecksPending)
            .Phase.Detail.Should().Be("2 comment threads; a check has been pending 9h");

        // An observation from before the anchor was collected says the length is unknown rather
        // than measuring from now, which would report that nine-hour wait as a fresh one
        // (AGENTS.md, never guess at unobserved facts).
        RunDetails landedChecksPendingUnanchored = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        landedChecksPendingUnanchored.ExternalReviewState = ExternalReviewState.Landed;
        landedChecksPendingUnanchored.ExternalReviewThreadCount = 2;
        landedChecksPendingUnanchored.ExternalReviewChecksPending = true;
        StatusFixtures.Compose(
                StatusFixtures.Task(TaskState.Done, runId, pullRequest), landedChecksPendingUnanchored)
            .Phase.Detail.Should().Be(
                "2 comment threads; a check is still pending, and when it started was not recorded");

        RunDetails pending = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        pending.ExternalReviewState = ExternalReviewState.RequestedPending;
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), pending)
            .Phase.Text.Should().Be("watching PR #24 — awaiting Copilot review");

        // A stale review is review activity that happened, just against a commit that is no
        // longer the head — it must render honestly as that, with its own thread count, never
        // collapsed into the "no external review activity observed" text the None arm below
        // renders for a pull request Copilot has genuinely never looked at (independent pre-PR
        // review, cycle 6).
        RunDetails stale = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        stale.ExternalReviewState = ExternalReviewState.Stale;
        stale.ExternalReviewThreadCount = 1;
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), stale)
            .Phase.Text.Should().Be("watching PR #24 — Copilot reviewed an earlier commit");
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), stale)
            .Phase.Detail.Should().Be("the review is stale; 1 comment thread");

        // No external review activity while a check is still pending is not the same as "only a
        // human's merge is left": a pending check holds the merge on its own, so the line stops
        // short of naming the human as the last gate (the same distinction the
        // landed/landedChecksPending pair above draws, independent pre-PR review, cycle 7) and says
        // how long that check has been pending (Decisions Log #164).
        RunDetails noneChecksPending = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        noneChecksPending.ExternalReviewState = ExternalReviewState.None;
        noneChecksPending.ExternalReviewChecksPending = true;
        noneChecksPending.ExternalReviewChecksPendingSince = StatusFixtures.Now.AddMinutes(-12);
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), noneChecksPending)
            .Phase.Text.Should().Be("watching PR #24");
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), noneChecksPending)
            .Phase.Detail.Should().Be("no external review activity observed; a check has been pending 12m");

        // Once the provider's CI picture is complete and still no external review activity is
        // recorded, nothing is left unresolved on this row but the human's own merge, so the
        // phase says that instead of repeating the checks-pending hedge on a row where checks
        // are not, in fact, still pending (independent pre-PR review, cycle 7).
        RunDetails none = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        none.ExternalReviewState = ExternalReviewState.None;
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), none)
            .Phase.Text.Should().Be("watching PR #24 — awaiting human review");
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), none)
            .Phase.Detail.Should().Be("no external review activity observed");

        // A run recorded before this observation existed (or a sweep that has not run yet, or
        // a sweep that read a Copilot review it could not compare against the head commit)
        // carries even less information than "None" (a sweep that looked and found nothing),
        // so it must not claim more than None does either — the never-guess rule.
        RunDetails unobserved = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), unobserved)
            .Phase.Text.Should().Be("watching PR #24");
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), unobserved)
            .Phase.Detail.Should().Be("no confirmed review observation recorded; its checks may still be reporting");
    }

    /// <summary>
    /// The quota-refusal arm (task: a Copilot review refused for quota is treated as review
    /// unavailable). Two things distinguish it from the "Landed"/"None" pair above: whether the
    /// platform itself proceeds depends on the task's own pre-approval (only
    /// <c>CloseoutEngine.TryAutoMergeAsync</c> ever runs on its own, and only for a pre-approved
    /// task), and it hedges on <see cref="RunDetails.ExternalReviewChecksPending"/> the same way
    /// the "None" arm does — neither claim is true while a check is still reporting (independent
    /// pre-PR review, cycle 1, both lenses).
    /// </summary>
    [Fact]
    public void A_quota_refusal_names_whose_hand_the_remaining_gates_are_in()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/24";

        RunDetails unavailable = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        unavailable.ExternalReviewState = ExternalReviewState.Unavailable;

        // Not pre-approved: the daemon never merges on its own, so the human's own merge is what
        // is left, the same as the "None" arm's own wording for that case.
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), unavailable)
            .Phase.Text.Should().Be("watching PR #24 — Copilot review unavailable");
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), unavailable)
            .Phase.Detail.Should().Be("refused for quota; accepted, and the merge is yours without it");

        // Pre-approved: CloseoutEngine.TryAutoMergeAsync is the one path that actually proceeds
        // on its own here, so this is the one case the "proceeding on the remaining gates"
        // wording is true for.
        StatusFixtures.Compose(
                StatusFixtures.Task(TaskState.Done, runId, pullRequest, preApproval: PreApprovalMode.On), unavailable)
            .Phase.Detail.Should().Be("refused for quota; accepted, and proceeding on the remaining gates without it");

        // A check still reporting means neither claim is true yet, whichever hand the gates end
        // up in once it settles — the same hedge the "None" arm gives a quiet pull request.
        RunDetails unavailableChecksPending = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        unavailableChecksPending.ExternalReviewState = ExternalReviewState.Unavailable;
        unavailableChecksPending.ExternalReviewChecksPending = true;
        unavailableChecksPending.ExternalReviewChecksPendingSince = StatusFixtures.Now.AddMinutes(-12);
        StatusFixtures.Compose(
                StatusFixtures.Task(TaskState.Done, runId, pullRequest, preApproval: PreApprovalMode.On),
                unavailableChecksPending)
            .Phase.Detail.Should().Be("refused for quota; accepted, and a check has been pending 12m");
    }

    [Fact]
    public void Rows_with_no_live_machinery_carry_no_phase_at_all()
    {
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Draft)).Phase.HasPhase.Should().BeFalse();
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Queued)).Phase.HasPhase.Should().BeFalse();
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done)).Phase.HasPhase.Should().BeFalse();
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Abandoned)).Phase.HasPhase.Should().BeFalse();
    }

    /// <summary>
    /// The run-side counterpart to h9k task resolve --pr (backlog: a pull request recorded by
    /// h9k task resolve --pr is observed to merge like every other pull request the platform
    /// knows about): once RunDetails.PullRequestNumber is recorded, CloseoutEngine's orphan
    /// sweep actually watches this row for a merge, so this phase line must not say the same
    /// thing it says for a run whose pull request truly is unwatched — that would contradict
    /// the attention line printed directly under it (AttentionComposer.IsOrphanSweepCandidate).
    /// A run recording no pull-request number of its own is ALSO watched, by the missing-run
    /// sweep rather than the orphan one, as long as the owning task itself carries the
    /// PullRequestUrl (independent pre-PR review, cycle 1, adversarial) — the only shape left
    /// that is genuinely unwatched is a pr-review task, whose own PullRequestUrl names the pull
    /// request it reviewed rather than one of its own and is never enrolled in either sweep.
    /// </summary>
    [Fact]
    public void A_failed_runs_pull_request_is_watched_whether_or_not_the_run_recorded_its_own_number()
    {
        Guid unwatchedRunId = DomainId.New();
        RunDetails unwatched = StatusFixtures.Run(unwatchedRunId, RunState.Failed, sessionProcessId: null);
        StatusFixtures.Compose(
                StatusFixtures.Task(
                    TaskState.Done, unwatchedRunId, "https://github.com/x/y/pull/24", type: TaskType.PrReview),
                unwatched)
            .Phase.Detail.Should().Be("nothing is watching it any more");

        Guid missingNumberRunId = DomainId.New();
        RunDetails missingNumber = StatusFixtures.Run(missingNumberRunId, RunState.Failed, sessionProcessId: null);
        StatusFixtures.Compose(
                StatusFixtures.Task(TaskState.Done, missingNumberRunId, "https://github.com/x/y/pull/24"),
                missingNumber)
            .Phase.Detail.Should().Be("still eligible for closeout's merge observation");

        Guid watchedRunId = DomainId.New();
        RunDetails watched = StatusFixtures.Run(
            watchedRunId, RunState.Failed, sessionProcessId: null, pullRequestNumber: 24);
        StatusFixtures.Compose(
                StatusFixtures.Task(TaskState.Done, watchedRunId, "https://github.com/x/y/pull/24"), watched)
            .Phase.Detail.Should().Be("still eligible for closeout's merge observation");
    }

    /// <summary>
    /// The "Failed" arm above previously had no "Killed" counterpart, so a Killed run fell to the
    /// generic "watching" default while the attention line printed directly under it already gave
    /// Killed the same rich treatment as Failed (independent pre-PR review, cycle 3, low). Killed
    /// gets the identical readings Failed does, for the identical reason — including the
    /// missing-run sweep's own watch over a run that never recorded its own pull-request number.
    /// </summary>
    [Fact]
    public void A_killed_runs_pull_request_is_watched_whether_or_not_the_run_recorded_its_own_number()
    {
        Guid unwatchedRunId = DomainId.New();
        RunDetails unwatched = StatusFixtures.Run(unwatchedRunId, RunState.Killed, sessionProcessId: null);
        StatusFixtures.Compose(
                StatusFixtures.Task(
                    TaskState.Done, unwatchedRunId, "https://github.com/x/y/pull/24", type: TaskType.PrReview),
                unwatched)
            .Phase.Detail.Should().Be("nothing is watching it any more");

        Guid missingNumberRunId = DomainId.New();
        RunDetails missingNumber = StatusFixtures.Run(missingNumberRunId, RunState.Killed, sessionProcessId: null);
        StatusFixtures.Compose(
                StatusFixtures.Task(TaskState.Done, missingNumberRunId, "https://github.com/x/y/pull/24"),
                missingNumber)
            .Phase.Detail.Should().Be("still eligible for closeout's merge observation");

        Guid watchedRunId = DomainId.New();
        RunDetails watched = StatusFixtures.Run(
            watchedRunId, RunState.Killed, sessionProcessId: null, pullRequestNumber: 24);
        StatusFixtures.Compose(
                StatusFixtures.Task(TaskState.Done, watchedRunId, "https://github.com/x/y/pull/24"), watched)
            .Phase.Detail.Should().Be("still eligible for closeout's merge observation");
    }

    /// <summary>
    /// Origin incident (2026-09-16 12:38 EDT, task b7c78678, run 01a0aa6c): the mandatory
    /// final-pass test gate had been running for 13 minutes (ps still showed the live `dotnet
    /// test` process) while h9k status read the row Stalled — "no session recorded as running"
    /// and "the agent stream has been silent past the stall threshold" — because a gate writes
    /// nothing to the agent stream the silence clock measures, and that clock had been ticking
    /// since the agent session that dispatched the gate ended. The gate's own recorded process
    /// is what the fix checks instead, so a live gate reads Working with the gate named and
    /// timed, whatever the frozen agent stream says.
    /// </summary>
    [Fact]
    public void A_running_gate_process_is_reported_as_working_with_the_gate_named_and_timed()
    {
        Guid runId = DomainId.New();
        RunDetails run = StatusFixtures.Run(runId, RunState.Verifying, sessionProcessId: null);
        run.ActiveGate = new ActiveGate("test", 9001, StatusFixtures.Now.AddMinutes(-97));

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId),
            run,
            // The agent stream itself has been frozen for three hours — well past the stall
            // threshold — which is exactly the shape that misfiled the origin incident: this
            // proves the gate's own liveness is what the fix reads instead of that frozen clock.
            silentSince: StatusFixtures.Now.AddHours(-3),
            livenessByProcess: new Dictionary<int, SessionLiveness> { [9001] = SessionLiveness.Alive });

        row.Group.Should().Be(AttentionBucket.Working);
        row.Stalled.Should().BeFalse();
        row.Phase.Text.Should().Be("gate 'test'");
        row.Phase.Detail.Should().Be("running 1h37m");
        row.Phase.Liveness.Should().Be(SessionLiveness.Alive);
        row.Attention.NeedsYou.Should().BeFalse();
    }

    /// <summary>
    /// The sibling live shape (task: a run whose verification gate is executing is reported as
    /// live work in progress, never as stalled with no session recorded, criterion 2): an agent
    /// session still answers exactly as it always has, unaffected by folding the gate's own
    /// liveness into the same observation.
    /// </summary>
    [Fact]
    public void A_running_agent_session_is_reported_as_working_not_stalled()
    {
        Guid runId = DomainId.New();
        RunDetails run = StatusFixtures.Run(runId, RunState.Running);

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId), run, silentSince: StatusFixtures.Now.AddMinutes(-5));

        row.Group.Should().Be(AttentionBucket.Working);
        row.Stalled.Should().BeFalse();
        row.Phase.Liveness.Should().Be(SessionLiveness.Alive);
    }

    /// <summary>
    /// The threshold clock starts only once neither an agent session nor a gate process is
    /// attached to the run (task: a run whose verification gate is executing is reported as live
    /// work in progress, never as stalled with no session recorded, criterion 2) — a run recorded
    /// between two gates, or on a stream written before this field existed, has nothing left to
    /// explain a frozen agent stream away, and stays measured against it exactly as before.
    /// </summary>
    [Fact]
    public void Neither_a_gate_nor_an_agent_session_running_past_the_threshold_is_stalled()
    {
        Guid runId = DomainId.New();
        RunDetails run = StatusFixtures.Run(runId, RunState.Verifying, sessionProcessId: null);

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId), run, silentSince: StatusFixtures.Now.AddHours(-2));

        row.Group.Should().Be(AttentionBucket.Stalled);
        row.Stalled.Should().BeTrue();
        row.Attention.Cause.Should().Contain("silent past the stall threshold");
    }

    /// <summary>
    /// The other half of the fix (task: a run whose verification gate is executing is reported as
    /// live work in progress, never as stalled with no session recorded, criterion 3): a gate
    /// process that has actually died — the daemon crashing mid-gate, or between the gate exiting
    /// and the daemon recording its result — is still reported stalled, immediately rather than
    /// after an hour, with the gate itself named in the needs-you line rather than the generic
    /// "a session" wording an agent's own dead process gets.
    /// </summary>
    [Fact]
    public void A_gate_process_that_has_actually_exited_is_reported_as_stalled_naming_the_gate()
    {
        Guid runId = DomainId.New();
        RunDetails run = StatusFixtures.Run(runId, RunState.Verifying, sessionProcessId: null);
        run.ActiveGate = new ActiveGate("test", 9002, StatusFixtures.Now.AddHours(-3));

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId),
            run,
            livenessByProcess: new Dictionary<int, SessionLiveness> { [9002] = SessionLiveness.Gone });

        row.Group.Should().Be(AttentionBucket.Stalled);
        row.Stalled.Should().BeTrue();
        row.Phase.Text.Should().Be("gate 'test'");
        row.Phase.Liveness.Should().Be(SessionLiveness.Gone);
        row.Attention.Cause.Should().Contain("gate 'test'").And.Contain("process is gone");
        row.Attention.Cause.Should().NotContain("silent");
        row.Attention.Lever.Should().Be($"h9k logs {TaskListCommand.ShortId(row.TaskId)}");
    }

    /// <summary>
    /// The same origin incident's own shape (task: a run whose verification gate is executing is
    /// reported as live work in progress, never as stalled with no session recorded), but for the
    /// gate that actually caused it: the mandatory final-full-pass gate and the fix-lap reverify
    /// gate both run while the run is UnderReview, between one review session ending and the next
    /// one starting (<c>ReviewEngine.VerifyForSettlingAsync</c> and its reverify sibling) — not
    /// only while Verifying. Before the fix, <c>Review()</c> never looked at
    /// <c>RunDetails.ActiveGate</c> at all, so this exact run read "review cycle N (final full
    /// pass) · no session recorded as running" whatever the gate's own process was doing
    /// (independent pre-PR review, cycle 1, both lenses).
    /// </summary>
    [Fact]
    public void A_running_gate_between_review_passes_is_reported_as_working_with_the_gate_named_and_timed()
    {
        Guid runId = DomainId.New();
        RunDetails run = StatusFixtures.Run(runId, RunState.UnderReview, sessionProcessId: null);
        run.ReviewCycle = 3;
        run.ReviewCycleMode = ReviewMode.FinalFullPass;
        run.ActiveGate = new ActiveGate("test", 9101, StatusFixtures.Now.AddHours(-1).AddMinutes(-13));

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId),
            run,
            // The agent stream froze the moment the last review session ended, which is exactly
            // the shape that misfiled the origin incident: this proves the gate's own liveness is
            // read instead of that frozen clock, the same as VerifyingPhase's own test above.
            silentSince: StatusFixtures.Now.AddHours(-3),
            livenessByProcess: new Dictionary<int, SessionLiveness> { [9101] = SessionLiveness.Alive });

        row.Group.Should().Be(AttentionBucket.Working);
        row.Stalled.Should().BeFalse();
        row.Phase.Text.Should().Be("gate 'test'");
        row.Phase.Detail.Should().Be("running 1h13m");
        row.Phase.Liveness.Should().Be(SessionLiveness.Alive);
        row.Attention.NeedsYou.Should().BeFalse();
    }

    /// <summary>
    /// The dead-process half of the same UnderReview gap (task: a run whose verification gate is
    /// executing is reported as live work in progress, never as stalled with no session recorded,
    /// criterion 3): before the fix, <c>Review()</c>'s fallback forced <c>Liveness</c> to
    /// <see cref="SessionLiveness.NotApplicable"/>, so <c>AttentionComposer.StallCause</c>'s
    /// <c>(SessionLiveness.Gone, {gate})</c> arm could never match here and the row read the
    /// generic "the agent stream has been silent past the stall threshold" instead of naming the
    /// gate.
    /// </summary>
    [Fact]
    public void A_gate_process_that_died_between_review_passes_is_reported_as_stalled_naming_the_gate()
    {
        Guid runId = DomainId.New();
        RunDetails run = StatusFixtures.Run(runId, RunState.UnderReview, sessionProcessId: null);
        run.ReviewCycle = 3;
        run.ActiveGate = new ActiveGate("test", 9102, StatusFixtures.Now.AddHours(-3));

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId),
            run,
            livenessByProcess: new Dictionary<int, SessionLiveness> { [9102] = SessionLiveness.Gone });

        row.Group.Should().Be(AttentionBucket.Stalled);
        row.Stalled.Should().BeTrue();
        row.Phase.Text.Should().Be("gate 'test'");
        row.Phase.Liveness.Should().Be(SessionLiveness.Gone);
        row.Attention.Cause.Should().Contain("gate 'test'").And.Contain("process is gone");
        row.Attention.Cause.Should().NotContain("silent");
    }

    /// <summary>
    /// The ride-along fix to <c>Silence</c>'s own gate bypass (adversarial review, cycle 1, low):
    /// the daemon deliberately never writes <c>GateEnded</c> across its own shutdown mid-gate
    /// (<c>VerificationRunner.RunGateAsync</c>'s own doc), so a run can carry a stale
    /// <see cref="RunDetails.ActiveGate"/> for the rest of its life once the pipeline moves on to
    /// a session instead of another gate. Before the fix, the bypass fired unconditionally on that
    /// stale record and hid a later agent session that is genuinely alive but has gone silent past
    /// the stall threshold — exactly the silence this clock exists to catch.
    /// </summary>
    [Fact]
    public void A_stale_active_gate_no_longer_hides_a_live_but_silent_agent_session()
    {
        Guid runId = DomainId.New();
        RunDetails run = StatusFixtures.Run(runId, RunState.UnderReview, sessionRole: AgentRole.Review);
        run.ActiveGate = new ActiveGate("test", 9103, StatusFixtures.Now.AddHours(-5));

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId),
            run,
            silentSince: StatusFixtures.Now.AddHours(-2));

        row.Group.Should().Be(AttentionBucket.Stalled);
        row.Stalled.Should().BeTrue();
        row.Attention.Cause.Should().Contain("silent past the stall threshold");
    }

    /// <summary>
    /// <c>Review()</c>'s own twin of the fix just above (independent pre-PR review, cycle 2,
    /// adversarial lens): in the identical stale-gate-after-shutdown shape, a resumed fix session
    /// is recorded instead of another gate, but before this fix <c>Review()</c> read
    /// <see cref="RunDetails.ActiveGate"/> unconditionally and showed the stale gate's name and
    /// elapsed time over the fix session actually running. The row's bucket was already correct —
    /// this is the phase text lying about what is running, not a Working/Stalled misclassification.
    /// </summary>
    [Fact]
    public void A_stale_active_gate_no_longer_hides_the_fix_session_actually_running()
    {
        Guid runId = DomainId.New();
        RunDetails run = StatusFixtures.Run(runId, RunState.UnderReview, sessionRole: AgentRole.Fix);
        run.ReviewCycle = 2;
        run.ActiveGate = new ActiveGate("test", 9104, StatusFixtures.Now.AddHours(-5));

        TaskStatusRow row = StatusFixtures.Compose(StatusFixtures.Task(TaskState.Claimed, runId), run);

        row.Phase.Text.Should().Be("review cycle 2");
        row.Phase.Detail.Should().Be("fix session running");
    }

    private static TaskListItem WaitingReview(bool recordsNoSubmittedReview, bool reReviewRequested)
    {
        TaskListItem task = StatusFixtures.Task(
            TaskState.AwaitingAuthor, DomainId.New(), type: TaskType.PrReview,
            externalReference: "github-pr:acme/widgets#7");
        task.PrReviewFollowThroughOpen = true;
        task.PrReviewFollowThroughPullRequestUrl = "https://github.com/acme/widgets/pull/7";
        task.PrReviewFollowThroughObserved = true;
        task.PrReviewOpenThreadCount = 0;
        task.PrReviewRecordsNoSubmittedReview = recordsNoSubmittedReview;
        task.PrReviewReReviewRequested = reReviewRequested;
        return task;
    }

    /// <summary>
    /// Origin incident (task 0b2e0457): the owner never submitted a review, yet the Waiting row
    /// read "waiting on the pull request's author" with a re-review suffix, as though a review of theirs
    /// were being answered. Once the latest observation records no submitted review the line says so and
    /// claims nothing about a request.
    /// </summary>
    [Fact]
    public void A_waiting_row_whose_observation_records_no_review_says_no_review_is_on_the_pull_request_yet()
    {
        TaskStatusRow row = StatusFixtures.Compose(WaitingReview(recordsNoSubmittedReview: true, reReviewRequested: true));

        row.State.Should().Be(LifecycleState.Waiting);
        row.Phase.Text.Should().Be("no review of yours is on acme/widgets#7 yet");
        row.Phase.Detail.Should().NotContain("re-review").And.NotContain("author");
        row.Phase.Text.Should().NotContain("author");
    }

    [Fact]
    public void A_waiting_row_with_a_recorded_review_still_waits_on_the_author()
    {
        TaskStatusRow row = StatusFixtures.Compose(WaitingReview(recordsNoSubmittedReview: false, reReviewRequested: false));

        row.Phase.Text.Should().Be("waiting on acme/widgets#7's author");
    }
}
