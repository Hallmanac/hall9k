using FluentAssertions;
using Hall9k.Cli.Commands;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Projections;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Tests.Cli;
using Xunit;

namespace Hall9k.Tests.Domain;

/// <summary>
/// The attention surface: whether a row wants a human, why, and what to type (Decisions Log
/// #66, absorbing backlog 28). Grouped here with the ordering the pane reads rows in, because
/// the two answer the same question at different resolutions.
/// </summary>
public sealed class AttentionSurfaceTests
{
    private static readonly DateTimeOffset Now = StatusFixtures.Now;

    /// <summary>
    /// A deliberate headless start (h9k task start) whose session exited unattended and could
    /// not be delivered automatically (task: a do-now session launched by h9k task start is
    /// caught within seconds): flagged needs-you naming the recorded state and the three levers
    /// that can actually clear it, rather than the misleading days-later "still yours, or ready
    /// to hand off?" nudge every other Guid.Empty-claimed, session-gone row eventually earns.
    /// Never h9k task deliver for THIS reason (a confirmed no-commits tree,
    /// RunUnattendedExitFlagged.DeliverConfirmedRefuses true, independent pre-PR review, cycle 1):
    /// deliver runs the identical clean-tree-and-commits check this reason already failed, so it
    /// would refuse here too. The sibling test below covers a reason where deliver is offered.
    /// </summary>
    [Fact]
    public void An_unattended_exit_flag_names_the_recorded_state_and_the_three_levers()
    {
        Guid runId = DomainId.New();
        RunDetails run = StatusFixtures.Run(runId, RunState.Running, sessionProcessId: null);
        run.SessionName = "abcd1234-build";
        run.ExitedUnattendedReason =
            "Agent produced no commits: branch 'task/28b19893-x' holds nothing beyond 'main'.";
        run.ExitedUnattendedDeliverConfirmedRefuses = true;

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty), run);

        row.Attention.NeedsYou.Should().BeTrue();
        row.Attention.Cause.Should().Be(run.ExitedUnattendedReason, "the recorded state is quoted, never re-guessed");
        row.Attention.Lever.Should().NotContain("h9k task deliver", "deliver refuses the same check this reason already failed");
        row.Attention.Lever.Should().Contain("h9k task drive");
        row.Attention.Lever.Should().Contain("h9k task handback");
        row.Attention.Lever.Should().Contain("h9k task release");
    }

    /// <summary>
    /// The other side of the guard above (independent pre-PR review, cycle 1, both lenses): a
    /// plain error result never even checks the worktree, so RunSupervisor records
    /// DeliverConfirmedRefuses false, and h9k task deliver — which re-checks the tree fresh — is
    /// offered alongside the other three levers instead of being withheld on a rationale that does
    /// not hold for this variant.
    /// </summary>
    [Fact]
    public void An_unattended_exit_flag_offers_deliver_when_the_tree_was_never_confirmed_bad()
    {
        Guid runId = DomainId.New();
        RunDetails run = StatusFixtures.Run(runId, RunState.Running, sessionProcessId: null);
        run.SessionName = "abcd1234-build";
        run.ExitedUnattendedReason =
            "a deliberate headless start launched this session unattended; it exited with an error "
            + "result rather than completing normally, so the platform could not confirm the work "
            + "was safe to deliver automatically.";
        run.ExitedUnattendedDeliverConfirmedRefuses = false;

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId, claimedByNodeId: Guid.Empty), run);

        row.Attention.NeedsYou.Should().BeTrue();
        row.Attention.Lever.Should().Contain("h9k task deliver", "the tree was never checked, so deliver may well succeed");
        row.Attention.Lever.Should().Contain("h9k task drive");
        row.Attention.Lever.Should().Contain("h9k task handback");
        row.Attention.Lever.Should().Contain("h9k task release");
    }

    [Fact]
    public void A_review_parked_run_names_the_recorded_reason_and_the_command_that_clears_it()
    {
        Guid runId = DomainId.New();
        RunDetails parked = StatusFixtures.Run(runId, RunState.ReviewParked, sessionProcessId: null);
        parked.ParkedReason = "Automatic fix budget spent at cycle 3; findings in review-3-findings.md.";

        TaskStatusRow row = StatusFixtures.Compose(StatusFixtures.Task(TaskState.Claimed, runId), parked);

        row.Attention.NeedsYou.Should().BeTrue();
        row.Attention.Cause.Should().Be(parked.ParkedReason, "the reason is quoted, never re-guessed");
        row.Attention.Lever.Should().StartWith("h9k review resolve",
            "a reason without a next action is not done (backlog 28)");
        row.Group.Should().Be(AttentionBucket.NeedsYou);
        row.Priority.Should().Be(0);
    }

    [Fact]
    public void A_review_parked_run_offers_merge_ready_when_the_park_is_not_a_pre_gate_rebase_dispute()
    {
        Guid runId = DomainId.New();
        RunDetails parked = StatusFixtures.Run(runId, RunState.ReviewParked, sessionProcessId: null);
        parked.ParkedReason = "Automatic fix budget spent at cycle 3; findings in review-3-findings.md.";
        parked.ReviewCycle = 3;

        TaskListItem task = StatusFixtures.Task(TaskState.Claimed, runId);
        task.FollowUpKind = FollowUpKind.Rebase;

        TaskStatusRow row = StatusFixtures.Compose(task, parked);

        row.Attention.Lever.Should().Contain("--merge-ready",
            "a review cycle has already run, so ReviewResolveCommand's refusal does not apply here");
    }

    [Fact]
    public void A_rebase_dispute_park_never_advises_the_merge_ready_form_the_platform_refuses()
    {
        // Mirrors ReviewResolveCommand's own refusal guard: task.FollowUpKind == Rebase &&
        // run.ReviewCycle == 0 is exactly the park where --merge-ready throws a
        // DomainConflictException, because nothing has been rebased yet. The pane must never
        // advise a lever the platform will refuse.
        Guid runId = DomainId.New();
        RunDetails parked = StatusFixtures.Run(runId, RunState.ReviewParked, sessionProcessId: null);
        parked.ParkedReason = "A follow-up could not honestly resolve a rebase conflict.";
        parked.ReviewCycle = 0;

        TaskListItem task = StatusFixtures.Task(TaskState.Claimed, runId);
        task.FollowUpKind = FollowUpKind.Rebase;

        TaskStatusRow row = StatusFixtures.Compose(task, parked);

        row.Attention.Lever.Should().NotContain("--merge-ready");
        row.Attention.Lever.Should().Contain("--needs-fixes");
    }

    [Fact]
    public void An_interactive_gate_park_on_a_rebase_follow_up_still_advises_merge_ready()
    {
        // The interactive-gate discriminator (ParkedIsInteractiveGate) is set only by interactive
        // mode's own routine boundary park, never by a genuine thread/rebase dispute (task:
        // interactive mode becomes a recorded property of the task) — so it is never really the
        // rebase-dispute park the FollowUpKind.Rebase && ReviewCycle == 0 shape otherwise matches.
        // ReviewResolveCommand now excludes an interactive-gate park from that refusal, so the pane
        // must not withhold --merge-ready here the way it rightly does for a genuine dispute above
        // (independent pre-PR review, cycle 1, both lenses).
        Guid runId = DomainId.New();
        RunDetails parked = StatusFixtures.Run(runId, RunState.ReviewParked, sessionProcessId: null);
        parked.ParkedReason = "Interactive mode is on for this task: the verification gates just " +
            "passed and cycle 1's review is ready to dispatch.";
        parked.ReviewCycle = 0;
        parked.ParkedIsInteractiveGate = true;

        TaskListItem task = StatusFixtures.Task(TaskState.Claimed, runId);
        task.FollowUpKind = FollowUpKind.Rebase;

        TaskStatusRow row = StatusFixtures.Compose(task, parked);

        row.Attention.Lever.Should().StartWith("h9k review proceed");
        row.Attention.Lever.Should().Contain("--merge-ready");
    }

    [Fact]
    public void A_human_gate_park_leads_with_the_briefing_and_offers_every_outcome_without_naming_interactive_mode()
    {
        Guid runId = DomainId.New();
        RunDetails parked = StatusFixtures.Run(runId, RunState.ReviewParked, sessionProcessId: null);
        parked.ParkedReason = "This task has a human gate: automated review has settled.";
        parked.ParkedIsInteractiveGate = true;
        parked.ParkedIsHumanGate = true;
        TaskListItem task = StatusFixtures.Task(TaskState.Claimed, runId);

        TaskStatusRow row = StatusFixtures.Compose(task, parked);

        string id = Hall9k.Cli.Commands.TaskListCommand.ShortId(task.Id);
        row.Attention.Lever.Should().StartWith($"h9k review brief {id}")
            .And.Contain($"h9k review proceed {id}").And.Contain($"h9k review fixed {id}")
            .And.Contain($"h9k task add --evolved-from {id}")
            .And.NotContain("clear-interactive-mode").And.NotContainEquivalentOf("interactive mode");
    }

    [Fact]
    public void A_pr_review_tasks_park_never_advises_the_needs_fixes_form_the_platform_refuses()
    {
        // Mirrors ReviewResolveCommand's own refusal guard for a pr-review task: it reviews
        // someone else's pull request read-only, so there is no diff of this task's own for a
        // fix session to apply, and --needs-fixes throws a DomainValidationException. The pane
        // must never advise a lever the platform will refuse.
        Guid runId = DomainId.New();
        RunDetails parked = StatusFixtures.Run(runId, RunState.ReviewParked, sessionProcessId: null);
        parked.ParkedReason = "Pull request review complete. Findings: review-1-findings.md.";

        TaskListItem task = StatusFixtures.Task(TaskState.Claimed, runId);
        task.Type = TaskType.PrReview;

        TaskStatusRow row = StatusFixtures.Compose(task, parked);

        row.Attention.Lever.Should().Contain("--merge-ready");
        row.Attention.Lever.Should().NotContain("--needs-fixes");
    }

    [Fact]
    public void A_parked_closeout_names_its_reason_and_its_own_lever()
    {
        Guid runId = DomainId.New();
        RunDetails parked = StatusFixtures.Run(runId, RunState.CloseoutParked, sessionProcessId: null, pullRequestNumber: 24);
        parked.ParkedReason = "Automatic closeout attempts spent (2 of 2).";

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, "https://github.com/x/y/pull/24"), parked);

        row.Attention.NeedsYou.Should().BeTrue();
        row.Attention.Cause.Should().Be(parked.ParkedReason);
        row.Attention.Lever.Should().StartWith("h9k pr resolve");
    }

    [Fact]
    public void A_row_waiting_on_a_human_is_never_reported_as_a_run_that_went_quiet()
    {
        // Nothing writes to a run's stream while a human holds the worktree, so a park's last
        // activity stamp freezes at the park and every parked row crosses the stall threshold an
        // hour later. Counting that as a stall renames a wait for a human as a machine failure
        // and files the row out of the Needs-you count into Stalled, which is where a reader
        // looks for the opposite problem.
        Guid parkedRunId = DomainId.New();
        RunDetails parked = StatusFixtures.Run(parkedRunId, RunState.ReviewParked, sessionProcessId: null);
        parked.ParkedReason = "The fix run disputed a review finding (cycle 2).";

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, parkedRunId), parked, silentSince: Now.AddHours(-9));

        row.Stalled.Should().BeFalse("a parked run is quiet by design");
        row.Group.Should().Be(AttentionBucket.NeedsYou);
        row.Attention.Cause.Should().Be(parked.ParkedReason);

        // The same holds for an agent that asked a question: its session exited to wait, so the
        // stream stops, and the ask is what the row is about.
        Guid askedRunId = DomainId.New();
        TaskStatusRow asked = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.NeedsHuman, askedRunId),
            StatusFixtures.Run(askedRunId, RunState.Running, sessionProcessId: null),
            silentSince: Now.AddHours(-9));

        asked.Stalled.Should().BeFalse();
        asked.Group.Should().Be(AttentionBucket.NeedsYou);
        asked.Attention.Cause.Should().Contain("asked a question");
    }

    [Fact]
    public void An_abandoned_task_stops_asking_even_though_its_run_is_still_parked()
    {
        // h9k task abandon appends to the task's stream and deletes its lease; it writes nothing
        // to the run, so the park outlives the task that owned it. Nothing else reaches that run
        // either — the dispatch sweep iterates leases and the closeout monitor watches open pull
        // requests — so a row composed from the run's state alone would sit in Needs-you forever,
        // offering h9k review resolve for work a human deliberately dropped.
        Guid runId = DomainId.New();
        RunDetails parked = StatusFixtures.Run(runId, RunState.ReviewParked, sessionProcessId: null);
        parked.ParkedReason = "Automatic fix budget spent at cycle 3.";

        TaskStatusRow row = StatusFixtures.Compose(StatusFixtures.Task(TaskState.Abandoned, runId), parked);

        row.State.Should().Be(LifecycleState.Archived);
        row.Attention.NeedsYou.Should().BeFalse("the human already answered this row by walking away");
        row.Attention.Cause.Should().BeEmpty();
        row.Attention.Lever.Should().BeEmpty("a lever that resumes an abandoned task is worse than none");
        row.Group.Should().Be(AttentionBucket.Closed);
    }

    /// <summary>
    /// A budget-parked run is waiting on the clock, not on a human (backlog 40): the
    /// three surfaces all have to say that, distinctly from the two parks beside it that do want
    /// a person. The origin incident was three rows that read as three unrelated Failed rows for
    /// what was really one condition, so the cause names the condition once and counts the rows
    /// it caught, and the level is the one a reader is meant to be able to ignore.
    /// </summary>
    [Fact]
    public void A_budget_parked_run_waits_on_the_clock_rather_than_on_a_human()
    {
        Guid runId = DomainId.New();
        RunDetails parked = StatusFixtures.Run(runId, RunState.BudgetParked, sessionProcessId: null);
        parked.ParkedReason = "token budget exhausted - resumes when the subscription window resets";

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId), parked, budgetParkedRuns: 3);

        row.Attention.Level.Should().Be(AttentionLevel.WaitingHandled,
            "the daemon retries hourly and clears this itself — a human can read it once and leave it be");
        row.Attention.Cause.Should().Be(
            "token budget exhausted - resumes when the subscription window resets (3 runs waiting)",
            "several parked runs read as one shared condition, not N unrelated failures");
        row.Attention.Lever.Should().BeEmpty("there is nothing for anyone to type");
        row.Phase.Text.Should().Be("waiting on the budget window");
        row.Phase.Detail.Should().Be("the daemon retries hourly; nothing is running");
        row.Phase.Liveness.Should().Be(SessionLiveness.NotApplicable,
            "the session that hit the limit has already exited");
        row.State.Should().Be(LifecycleState.Working, "the run still owns the task and has not pushed");
        row.Group.Should().Be(AttentionBucket.Working,
            "the wait is the run's, so it is counted with the work it belongs to rather than as a group of its own");
        row.Stalled.Should().BeFalse("parked is a wait, not a silence the stall threshold should flag");
    }

    /// <summary>
    /// One row held on the window is one row, and "(1 run waiting)" beside it is noise: the count
    /// exists to say "this is one condition, not N failures", which only means something at N > 1.
    /// </summary>
    [Fact]
    public void A_board_holding_one_budget_parked_run_states_the_condition_without_a_count()
    {
        Guid runId = DomainId.New();
        RunDetails parked = StatusFixtures.Run(runId, RunState.BudgetParked, sessionProcessId: null);
        parked.ParkedReason = "token budget exhausted - resumes when the subscription window resets";

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId), parked, budgetParkedRuns: 1);

        row.Attention.Cause.Should().Be("token budget exhausted - resumes when the subscription window resets");
    }

    /// <summary>
    /// The count is the project's, not the board's (backlog 40). Every browse surface can be
    /// filtered to one project, so a row that quoted a board-wide total would tell a human that
    /// runs they cannot see on this screen are waiting — a number with nothing to check it
    /// against, which is the opposite of what the shared count was added to do.
    /// </summary>
    [Fact]
    public void The_shared_wait_count_never_borrows_runs_from_a_project_this_row_cannot_see()
    {
        Guid runId = DomainId.New();
        Guid otherProject = DomainId.New();
        RunDetails parked = StatusFixtures.Run(runId, RunState.BudgetParked, sessionProcessId: null);
        parked.ParkedReason = "token budget exhausted - resumes when the subscription window resets";
        TaskListItem task = StatusFixtures.Task(TaskState.Claimed, runId);

        TaskStatusRow row = StatusFixtures.Compose(
            task,
            parked,
            budgetParkedByProject: new Dictionary<Guid, int> { [task.ProjectId] = 2, [otherProject] = 5 });

        row.Attention.Cause.Should().Be(
            "token budget exhausted - resumes when the subscription window resets (2 runs waiting)",
            "the five parked runs in the other project are not this row's condition to report");
    }

    [Fact]
    public void A_park_that_recorded_no_reason_says_so_rather_than_showing_a_bare_word()
    {
        Guid runId = DomainId.New();

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId),
            StatusFixtures.Run(runId, RunState.ReviewParked, sessionProcessId: null));

        row.Attention.Cause.Should().Contain("without recording a reason",
            "an unrecorded reason is a fact about the record, not licence to invent one");
    }

    [Fact]
    public void A_failed_row_composes_its_cause_from_what_was_recorded()
    {
        Guid runId = DomainId.New();
        TaskListItem failed = StatusFixtures.Task(TaskState.Failed, runId);
        failed.FailureReason = "Verification failed: test";
        RunDetails run = StatusFixtures.Run(runId, RunState.Failed, sessionProcessId: null);
        run.FailedGates = ["test"];

        TaskStatusRow row = StatusFixtures.Compose(failed, run);

        row.State.Should().Be(LifecycleState.Failed);
        row.Attention.Cause.Should().Be("gate failure (test): Verification failed: test");
        row.Attention.Lever.Should().StartWith("h9k task retry");
    }

    [Fact]
    public void A_park_outranks_a_failure_inside_the_needs_you_section()
    {
        Guid parkedRunId = DomainId.New();
        RunDetails parked = StatusFixtures.Run(parkedRunId, RunState.ReviewParked, sessionProcessId: null);
        parked.ParkedReason = "Automatic fix budget spent at cycle 3.";
        TaskStatusRow park = StatusFixtures.Compose(StatusFixtures.Task(TaskState.Claimed, parkedRunId), parked);

        Guid failedRunId = DomainId.New();
        TaskListItem failedTask = StatusFixtures.Task(TaskState.Failed, failedRunId);
        failedTask.FailureReason = "Verification failed: test";
        RunDetails failedRun = StatusFixtures.Run(failedRunId, RunState.Failed, sessionProcessId: null);
        TaskStatusRow failure = StatusFixtures.Compose(failedTask, failedRun);

        park.Group.Should().Be(AttentionBucket.NeedsYou);
        failure.Group.Should().Be(AttentionBucket.NeedsYou);
        // The pane sorts inside one section, so a rank composed from the group alone would be
        // the same number here and leave these two ordered by age: a park that has held a
        // worktree all week would print under a task that failed a minute ago.
        park.Priority.Should().BeLessThan(failure.Priority,
            "a park has a worktree stopped behind it; a failure is a decision that can wait its turn");
    }

    [Fact]
    public void The_deferred_queue_is_listed_in_the_order_the_dispatcher_will_serve_it()
    {
        // The section tells a human that each of its rows starts as a run finishes, so its top
        // row has to be the one that starts next: oldest assignment first, ties broken by when
        // the task was added, which is the claim query's ordering exactly (Decisions Log #64).
        // Every other section lists newest first, which here showed the tasks that run last
        // (pre-PR review, 2026-08-22).
        DispatchPressure full = new(LiveRuns: 1, MaxConcurrentRuns: 1);
        const string OldAssignment = "Drafted in January, assigned last week";
        const string NewAssignment = "Drafted last week, assigned this morning";
        TaskStatusRow[] rows =
        [
            StatusFixtures.Compose(
                StatusFixtures.Task(
                    TaskState.Queued, objective: OldAssignment, addedAt: Now, assignedAt: Now.AddHours(1)),
                pressure: full),
            StatusFixtures.Compose(
                StatusFixtures.Task(
                    TaskState.Queued,
                    objective: NewAssignment,
                    addedAt: Now.AddHours(5),
                    assignedAt: Now.AddHours(10)),
                pressure: full),
        ];

        rows.Should().OnlyContain(row => row.Group == AttentionBucket.Queued);
        StatusCommand.SectionRows(rows, AttentionBucket.Queued, inServiceOrder: true)
            .Select(row => row.Objective).Should().Equal([OldAssignment, NewAssignment],
                "the older assignment is claimed first, so it is listed first — even though the "
                + "other task was drafted more recently");

        StatusCommand.SectionRows(rows, AttentionBucket.Queued, inServiceOrder: false)
            .Select(row => row.Objective).Should().Equal([NewAssignment, OldAssignment],
                "the pane's default is newest arrival first, which is the reverse of the order "
                + "the dispatcher serves these in");
    }

    [Fact]
    public void Two_queue_first_marked_rows_list_in_assignment_order_never_by_rank()
    {
        // ProjectRotation.FirstQueueFirstMarked takes the oldest marked candidate outright and
        // never consults rank once the marker alone has decided the winner (Decisions Log #188):
        // a section that still sorted marked rows by rank would silently disagree with the
        // daemon whenever two marked tasks carry different ranks (independent pre-PR review,
        // adversarial lens).
        const string FirstClaimAssignedFirst = "Marked first claim, assigned an hour ago";
        const string RetryAssignedSecond = "Marked pending retry, assigned a minute ago";

        TaskListItem firstClaim = StatusFixtures.Task(
            TaskState.Queued, objective: FirstClaimAssignedFirst, assignedAt: Now.AddHours(-1));
        firstClaim.QueuePriorityMarked = true;

        TaskListItem retry = StatusFixtures.Task(
            TaskState.Queued, objective: RetryAssignedSecond, assignedAt: Now.AddMinutes(-1));
        retry.QueuePriorityMarked = true;
        retry.RetryPending = true;

        TaskStatusRow[] rows = [StatusFixtures.Compose(retry), StatusFixtures.Compose(firstClaim)];

        rows.Should().OnlyContain(row => row.QueuePriorityMarked, "both rows carry the marker");
        rows.First(row => row.Objective == RetryAssignedSecond).Rank.Should().Be(
            TaskRank.RetryOrHandback, "the pending retry outranks a plain first claim on its own");

        StatusCommand.SectionRows(rows, AttentionBucket.Queued, inServiceOrder: true)
            .Select(row => row.Objective).Should().Equal([FirstClaimAssignedFirst, RetryAssignedSecond],
                "the daemon's own marker path takes the oldest marked candidate outright and never "
                + "consults rank, so the section must list marked rows in assignment order too, not "
                + "the retry's better rank ahead of the older first claim");
    }

    [Fact]
    public void A_kill_and_an_unexplained_failure_read_as_the_different_things_they_are()
    {
        Guid killedRunId = DomainId.New();
        TaskListItem killedTask = StatusFixtures.Task(TaskState.Failed, killedRunId);
        killedTask.FailureReason = "BudgetExceeded";
        RunDetails killed = StatusFixtures.Run(killedRunId, RunState.Killed, sessionProcessId: null);

        StatusFixtures.Compose(killedTask, killed).Attention.Cause
            .Should().Be("the run was killed: BudgetExceeded");

        // Nothing recorded a cause at all — the display says exactly that. Token exhaustion
        // arrives here as whatever text the machinery wrote until backlog 40 records it
        // distinctly, and is shown verbatim rather than sorted into a category nobody observed.
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Failed)).Attention.Cause
            .Should().Be("the failure was recorded without a reason");
    }

    [Fact]
    public void A_dead_blocker_needs_you_and_a_live_one_is_a_hold_you_can_ignore()
    {
        Guid blocker = DomainId.New();
        TaskListItem dead = StatusFixtures.Task(TaskState.Blocked);
        dead.UnmetDependencies = [blocker];
        dead.DependencyFailureReason = "Dependency 3f2a91b2 will never close out; h9k pr resolve 3f2a91b2.";

        TaskStatusRow held = StatusFixtures.Compose(dead);
        held.Attention.NeedsYou.Should().BeTrue();
        held.Attention.Cause.Should().Be(dead.DependencyFailureReason,
            "the recorded reason already names the lever the platform will honour (log #61)");

        // The mirror: the blocker was retried, the recorded death is gone, and the row goes back
        // to a wait the reader is meant to be able to ignore. Origin incident (2026-08-21): two
        // such rows read as red NeedsHuman for hours after their blocker was already rebuilding.
        TaskListItem waiting = StatusFixtures.Task(TaskState.Blocked);
        waiting.UnmetDependencies = [blocker];

        TaskStatusRow recovered = StatusFixtures.Compose(waiting);
        recovered.Attention.Level.Should().Be(AttentionLevel.WaitingHandled);
        recovered.Attention.Marker.Should().NotContain("needs you", "it is consciously ignorable, not an ask");
        recovered.Attention.Cause.Should().Contain("nothing for you to do");
        recovered.Group.Should().Be(AttentionBucket.Blocked);
    }

    [Fact]
    public void An_open_pull_request_with_nothing_recorded_against_it_says_the_merge_is_yours()
    {
        // Origin incident (2026-08-22, PR 24): watching-and-dispatching-follow-ups and
        // watching-with-nothing-left-but-your-merge rendered identically, and "is it my turn?"
        // took a log dive.
        Guid runId = DomainId.New();

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, "https://github.com/x/y/pull/24"),
            StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24));

        row.State.Should().Be(LifecycleState.Delivered);
        row.Attention.NeedsYou.Should().BeTrue();
        row.Attention.Cause.Should().Contain("the merge is yours");

        // The monitor records findings and records nothing at all while a check is still
        // reporting, so this row is what an absence of records looks like — not an observation
        // that the pull request is clean. Saying "observed" here would claim a look nobody took
        // on every pull request the platform opens, since CI is pending the moment one does.
        row.Attention.Cause.Should().NotContain("observed");
        row.Phase.Text.Should().Be("watching PR #24");
        row.Phase.Detail.Should().Be("no confirmed review observation recorded; its checks may still be reporting");
    }

    /// <summary>
    /// The post-PR review watcher's own read of Copilot (Decisions Log #89) splits this same
    /// AwaitingReview row three ways, matching the phase line above it exactly (pre-PR review,
    /// cycle 2: the two used to disagree — the phase said "awaiting Copilot review" while the
    /// cause right under it still claimed "read its checks, then the merge is yours").
    /// </summary>
    [Fact]
    public void A_pending_Copilot_review_is_not_the_human_s_turn_and_a_landed_one_is()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/24";

        RunDetails pending = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        pending.ExternalReviewState = ExternalReviewState.RequestedPending;
        TaskStatusRow awaitingCopilot = StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), pending);

        awaitingCopilot.Attention.Level.Should().Be(AttentionLevel.WaitingHandled,
            "Copilot has not answered yet, so it is not the human's turn");
        awaitingCopilot.Attention.NeedsYou.Should().BeFalse();

        RunDetails landed = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        landed.ExternalReviewState = ExternalReviewState.Landed;
        TaskStatusRow reviewLanded = StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), landed);

        reviewLanded.Attention.NeedsYou.Should().BeTrue("Copilot has weighed in; nothing else will read it");
        reviewLanded.Attention.Cause.Should().Contain("Copilot's review landed");
        reviewLanded.Attention.Cause.Should().Contain("the merge is yours");

        // Recorded while the CI picture was still incomplete: a pending check holds the merge on
        // its own, so the cause must not claim the merge is the only thing left (independent pre-PR
        // review, cycle 3) — and what it says about that check is how long it has been pending, not
        // that it might be (Decisions Log #164). It no longer claims the threads
        // went unread either: review feedback is now detected whatever the checks are doing.
        RunDetails landedChecksPending = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        landedChecksPending.ExternalReviewState = ExternalReviewState.Landed;
        landedChecksPending.ExternalReviewChecksPending = true;
        landedChecksPending.ExternalReviewChecksPendingSince = StatusFixtures.Now.AddHours(-9);
        TaskStatusRow reviewLandedChecksPending = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, pullRequest), landedChecksPending);

        reviewLandedChecksPending.Attention.NeedsYou.Should().BeTrue("Copilot has weighed in even though checks are still out");
        reviewLandedChecksPending.Attention.Cause.Should().Contain("Copilot's review landed");
        reviewLandedChecksPending.Attention.Cause.Should().Contain("a check has been pending 9h");
        reviewLandedChecksPending.Attention.Cause.Should().NotContain(
            "checks may still be reporting",
            "the pendingness alone was the reason nothing happened for nine hours");
        reviewLandedChecksPending.Attention.Cause.Should().NotContain(
            "not yet confirmed resolved", "the sweep does read the threads now, pending checks or not");
        reviewLandedChecksPending.Attention.Cause.Should().NotContain(
            "landed — read it, then the merge is yours", "checks pending must not read as the unconditional all-clear");

        // A stale review is review activity that happened, just against a commit that is no
        // longer the head — the cause must say that, with its thread count, never fall back to
        // the "nothing has been recorded" text the None/Unknown arm renders (independent pre-PR
        // review, cycle 6).
        RunDetails stale = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        stale.ExternalReviewState = ExternalReviewState.Stale;
        stale.ExternalReviewThreadCount = 1;
        TaskStatusRow reviewStale = StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), stale);

        reviewStale.Attention.NeedsYou.Should().BeTrue("a stale review still leaves the checks and merge for a human to read");
        reviewStale.Attention.Cause.Should().Contain("Copilot reviewed an earlier commit and the review is stale");
        reviewStale.Attention.Cause.Should().Contain("1 comment thread");
        reviewStale.Attention.Cause.Should().NotContain("no confirmed review activity recorded");

        // A sweep that looked and found no external review activity at all (ExternalReviewState
        // None) is a stronger observation than Unknown's "no sweep, or nothing classifiable" —
        // once that same sweep's checks read was also complete, the cause must say the merge is
        // the only thing left rather than sending the reader back to checks the phase line above
        // it just said were done (independent pre-PR review, cycle 4).
        RunDetails none = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        none.ExternalReviewState = ExternalReviewState.None;
        TaskStatusRow reviewNone = StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), none);

        reviewNone.Attention.NeedsYou.Should().BeTrue();
        reviewNone.Attention.Cause.Should().Contain("no external review activity recorded");
        reviewNone.Attention.Cause.Should().Contain("the merge is yours");
        reviewNone.Attention.Cause.Should().NotContain("read its checks");

        RunDetails noneChecksPending = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        noneChecksPending.ExternalReviewState = ExternalReviewState.None;
        noneChecksPending.ExternalReviewChecksPending = true;
        noneChecksPending.ExternalReviewChecksPendingSince = StatusFixtures.Now.AddMinutes(-12);
        TaskStatusRow reviewNoneChecksPending = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, pullRequest), noneChecksPending);

        reviewNoneChecksPending.Attention.NeedsYou.Should().BeTrue();
        reviewNoneChecksPending.Attention.Cause.Should().Contain("no external review activity recorded");
        reviewNoneChecksPending.Attention.Cause.Should().Contain("a check has been pending 12m");

        // An observation recorded before the anchor was collected says the length is unknown rather
        // than measuring from now, which would report a nine-hour wait as a fresh one (AGENTS.md,
        // never guess at unobserved facts).
        RunDetails noneChecksPendingUnanchored = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        noneChecksPendingUnanchored.ExternalReviewState = ExternalReviewState.None;
        noneChecksPendingUnanchored.ExternalReviewChecksPending = true;
        StatusFixtures.Compose(
                StatusFixtures.Task(TaskState.Done, runId, pullRequest), noneChecksPendingUnanchored)
            .Attention.Cause.Should().Contain("when it started was not recorded");
    }

    /// <summary>
    /// A quota refusal (task: a Copilot review refused for quota is treated as review
    /// unavailable) reads as "your merge" only once the CI picture is settled — the same hedge
    /// the "Landed"/"None" pair above already carries, and one the "Unavailable" arm did not
    /// (independent pre-PR review, cycle 1, both lenses).
    /// </summary>
    [Fact]
    public void A_quota_refusal_hedges_on_a_still_pending_check_the_same_as_landed_and_none()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/24";

        RunDetails unavailable = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        unavailable.ExternalReviewState = ExternalReviewState.Unavailable;
        TaskStatusRow reviewUnavailable = StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), unavailable);

        reviewUnavailable.Attention.NeedsYou.Should().BeTrue("the refusal was accepted; nothing else is going to answer for Copilot");
        reviewUnavailable.Attention.Cause.Should().Contain("refused for quota");
        reviewUnavailable.Attention.Cause.Should().Contain("the merge is yours without it");

        RunDetails unavailableChecksPending = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        unavailableChecksPending.ExternalReviewState = ExternalReviewState.Unavailable;
        unavailableChecksPending.ExternalReviewChecksPending = true;
        unavailableChecksPending.ExternalReviewChecksPendingSince = StatusFixtures.Now.AddMinutes(-12);
        TaskStatusRow reviewUnavailableChecksPending = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, pullRequest), unavailableChecksPending);

        reviewUnavailableChecksPending.Attention.NeedsYou.Should().BeTrue();
        reviewUnavailableChecksPending.Attention.Cause.Should().Contain("refused for quota");
        reviewUnavailableChecksPending.Attention.Cause.Should().Contain("a check has been pending 12m");
        reviewUnavailableChecksPending.Attention.Cause.Should().NotContain(
            "the merge is yours without it", "a check still reporting means the merge is not actually the reader's yet");
    }

    /// <summary>
    /// The unflagged (non-pre-approved) arm shares CloseoutEngine's own dispatch-suppression
    /// branch (CloseoutEngine.cs, the alreadyAnsweredThreadIds skip): a human-authored thread this
    /// run's own last triage declined or routed on purpose (Decisions Log #159) can leave this run
    /// resting in AwaitingReview indefinitely with no external review activity otherwise recorded.
    /// Before this fix, that state read as "no external review activity recorded — the merge is
    /// yours", naming nothing AGENTS.md calls a real merge gate (independent pre-PR review, cycle
    /// 1, conformance finding).
    /// </summary>
    [Fact]
    public void A_non_pre_approved_task_names_a_human_authored_thread_the_last_triage_left_open()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/44";

        RunDetails run = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 44);
        run.ExternalReviewState = ExternalReviewState.None;
        run.LastReviewThreadOutcomes =
        [
            new ReviewThreadOutcome(
                "PRRC_1", ReviewThreadDisposition.Decline, "scratch-repo demonstration", "brianhallmanac", IsHuman: true),
        ];

        TaskStatusRow row = StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId, pullRequest), run);

        row.Attention.NeedsYou.Should().BeTrue();
        row.Attention.Cause.Should().Contain("1 review thread(s) (1 from a human) declined or routed and open on purpose");
        row.Attention.Cause.Should().Contain("no external review activity recorded",
            "the base cause still carries real information; the thread clause is folded onto it, not a replacement for it");
    }

    /// <summary>
    /// A pre-approved task's own AwaitingReview arm never reads NeedsYou (task: a task can be
    /// published pre-approved, design ruling 3): waiting on a required human approval, or an
    /// outstanding requested reviewer, is a visible, self-resuming wait, never a park and never a
    /// nudge — the opposite of the unflagged "the merge is yours" arm this same run state gives
    /// above.
    /// </summary>
    [Fact]
    public void A_pre_approved_task_waiting_on_human_approval_reads_as_a_visible_wait_not_needs_you()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/24";
        TaskListItem preApproved = StatusFixtures.Task(TaskState.Done, runId, pullRequest, preApproved: true);

        RunDetails reviewRequired = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        reviewRequired.ExternalReviewDecision = "REVIEW_REQUIRED";
        TaskStatusRow waitingOnApproval = StatusFixtures.Compose(preApproved, reviewRequired);

        waitingOnApproval.Attention.Level.Should().Be(AttentionLevel.WaitingHandled);
        waitingOnApproval.Attention.NeedsYou.Should().BeFalse("pre-approval removed the owner as a synchronous gate");
        waitingOnApproval.Attention.Cause.Should().Contain("pre-approved");
        waitingOnApproval.Attention.Cause.Should().Contain("human approval");

        RunDetails copilotRequested = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        copilotRequested.ExternalReviewState = ExternalReviewState.RequestedPending;
        copilotRequested.ExternalReviewDecision = "REVIEW_REQUIRED";
        TaskStatusRow waitingOnBoth = StatusFixtures.Compose(preApproved, copilotRequested);

        waitingOnBoth.Attention.NeedsYou.Should().BeFalse();
        waitingOnBoth.Attention.Cause.Should().Contain("copilot review");
        waitingOnBoth.Attention.Cause.Should().Contain("human approval");

        RunDetails outstandingHumanReviewer = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        outstandingHumanReviewer.ExternalOutstandingReviewerLogins = ["teammate"];
        outstandingHumanReviewer.ExternalOutstandingHumanReviewerLogins = ["teammate"];
        TaskStatusRow waitingOnReviewer = StatusFixtures.Compose(preApproved, outstandingHumanReviewer);

        waitingOnReviewer.Attention.NeedsYou.Should().BeFalse();
        waitingOnReviewer.Attention.Cause.Should().Contain("review from `teammate`",
            "an outstanding reviewer is named now that the last observation records who (task: the "
            + "people a pull request is waiting on are named)");

        RunDetails clean = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 24);
        TaskStatusRow gatesSatisfied = StatusFixtures.Compose(preApproved, clean);

        gatesSatisfied.Attention.NeedsYou.Should().BeFalse();
        gatesSatisfied.Attention.Cause.Should().Contain("pre-approved");
        gatesSatisfied.Attention.Cause.Should().Contain("merges it on its own");
    }

    /// <summary>
    /// CloseoutEngine's own unresolved-thread gate sits ahead of the auto-merge read this composer
    /// draws on, and refuses to merge while any thread is still unresolved — including one this
    /// run's own follow-up already declined and is deliberately leaving open for the human to close
    /// (Decisions Log #159). The run sitting here in AwaitingReview is always the follow-up that did
    /// the triage, not the run that first discovered the threads — RunDetails.UnresolvedReviewThreads
    /// only ever lands on the latter (independent pre-PR review, cycle 4, both lenses: the field is
    /// dead in this exact scenario), so the composer instead reads this run's own
    /// LastReviewThreadOutcomes, which the triage itself wrote.
    /// </summary>
    [Fact]
    public void A_pre_approved_task_with_an_unresolved_review_thread_does_not_claim_gates_are_satisfied()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/40";
        TaskListItem preApproved = StatusFixtures.Task(TaskState.Done, runId, pullRequest, preApproved: true);

        RunDetails threadStillOpen = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 40);
        threadStillOpen.LastReviewThreadOutcomes =
        [
            new ReviewThreadOutcome(
                "PRRC_1", ReviewThreadDisposition.Decline, "scratch-repo demonstration", "brianhallmanac", IsHuman: true),
        ];

        TaskStatusRow row = StatusFixtures.Compose(preApproved, threadStillOpen);

        row.Attention.NeedsYou.Should().BeFalse("design ruling 3: nothing on a pre-approved task's arm is ever NeedsYou");
        row.Attention.Cause.Should().NotContain("merges it on its own",
            "a thread left open on purpose still blocks the daemon's own auto-merge gate");
        row.Attention.Cause.Should().Contain("1 unresolved review thread(s) (1 from a human) to close");
    }

    /// <summary>
    /// A bot-authored (Copilot or another agent) Decline/Route thread is resolved by the same
    /// triage run before it ever pushes (resolve-review-threads skill step 9: "decline or route,
    /// bot-authored: resolve it"), so it stops being genuinely unresolved the moment this run
    /// reaches AwaitingReview — but LastReviewThreadOutcomes is never revisited after that point
    /// and would otherwise keep counting it forever. Only the human-authored thread this run left
    /// open on purpose (Decisions Log #159) may still be genuinely unresolved (independent pre-PR
    /// review, cycle 6, adversarial finding).
    /// </summary>
    [Fact]
    public void A_pre_approved_task_only_counts_the_human_authored_thread_from_a_mixed_triage()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/42";
        TaskListItem preApproved = StatusFixtures.Task(TaskState.Done, runId, pullRequest, preApproved: true);

        RunDetails mixedTriage = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 42);
        mixedTriage.LastReviewThreadOutcomes =
        [
            new ReviewThreadOutcome(
                "PRRC_1", ReviewThreadDisposition.Decline, "already resolved on GitHub", "copilot", IsHuman: false),
            new ReviewThreadOutcome(
                "PRRC_2", ReviewThreadDisposition.Decline, "left open for the human", "brianhallmanac", IsHuman: true),
        ];

        TaskStatusRow row = StatusFixtures.Compose(preApproved, mixedTriage);

        row.Attention.Cause.Should().Contain("1 unresolved review thread(s) (1 from a human) to close",
            "the bot thread was already resolved by this same triage run and must not be counted forever");
    }

    /// <summary>
    /// A triage that declined or routed a human-authored thread but never recorded a usable
    /// kind= tag (a Mannequin author, or a session that never fetched the typename at all —
    /// AppendThreadTriageRules tells the agent to leave kind= off in both cases) must not read as
    /// already resolved: ReviewThreadOutcome.IsHuman's own doc calls null an unobserved fact, not
    /// a claimed "bot", and CloseoutEngine's own live-classification exclusion still treats the
    /// thread as human and refuses to dispatch a follow-up for it — so counting it as closed here
    /// would claim the daemon merges automatically while the daemon is in fact never going to
    /// touch this thread again (independent pre-PR review, cycle 1, adversarial finding).
    /// </summary>
    [Fact]
    public void A_pre_approved_task_treats_a_null_kind_declined_thread_as_still_open()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/43";
        TaskListItem preApproved = StatusFixtures.Task(TaskState.Done, runId, pullRequest, preApproved: true);

        RunDetails nullKind = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 43);
        nullKind.LastReviewThreadOutcomes =
        [
            new ReviewThreadOutcome(
                "PRRC_1", ReviewThreadDisposition.Decline, "scratch-repo demonstration", "alice", IsHuman: null),
        ];

        TaskStatusRow row = StatusFixtures.Compose(preApproved, nullKind);

        row.Attention.NeedsYou.Should().BeFalse("design ruling 3: nothing on a pre-approved task's arm is ever NeedsYou");
        row.Attention.Cause.Should().NotContain("merges it on its own",
            "an unrecorded author kind is an unobserved fact, not a claimed bot, so the thread must still count as open");
        row.Attention.Cause.Should().Contain("1 unresolved review thread(s) (0 from a human) to close",
            "the parenthetical only counts outcomes this run's own triage could confirm a human wrote");
    }

    /// <summary>
    /// A stale, monotonic RunDetails.UnresolvedReviewThreads left over from a park-resolve-and-push
    /// round trip must not out-live the fix: once the run's own last triage shows nothing left
    /// Declined or Routed (everything Fixed instead), the pre-approved arm reads that, not the
    /// old counter, and claims the merge is the daemon's to make (independent pre-PR review,
    /// cycle 4, adversarial lens, part two).
    /// </summary>
    [Fact]
    public void A_pre_approved_task_whose_last_triage_fixed_every_thread_claims_gates_are_satisfied()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/41";
        TaskListItem preApproved = StatusFixtures.Task(TaskState.Done, runId, pullRequest, preApproved: true);

        RunDetails allFixed = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 41);
        allFixed.LastReviewThreadOutcomes =
        [
            new ReviewThreadOutcome(
                "PRRC_1", ReviewThreadDisposition.Fix, "addressed in the resumed session", "brianhallmanac", IsHuman: true),
        ];

        TaskStatusRow row = StatusFixtures.Compose(preApproved, allFixed);

        row.Attention.NeedsYou.Should().BeFalse("design ruling 3: nothing on a pre-approved task's arm is ever NeedsYou");
        row.Attention.Cause.Should().Contain("merges it on its own",
            "every thread this run last triaged was Fixed, not left open on purpose");
    }

    /// <summary>
    /// RunDetails.ExternalOutstandingReviewerLogins is deliberately Copilot-inclusive and
    /// unfiltered (display of the raw provider read); the pre-approved arm must read the
    /// Copilot-filtered twin, ExternalOutstandingHumanReviewerLogins, or it tells the owner a
    /// human approval is outstanding when only Copilot's review is pending — contradicting the
    /// daemon's own merge gate, which never treats Copilot as a human reviewer
    /// (PullRequestSnapshot.HasOutstandingHumanReviewer) and merges the moment Copilot answers and
    /// threads resolve (independent pre-PR review, cycle 1, both lenses).
    /// </summary>
    [Fact]
    public void A_pre_approved_task_with_only_copilot_outstanding_does_not_claim_human_approval_is_needed()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/25";
        TaskListItem preApproved = StatusFixtures.Task(TaskState.Done, runId, pullRequest, preApproved: true);

        RunDetails copilotOnly = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 25);
        copilotOnly.ExternalOutstandingReviewerLogins = ["copilot-pull-request-reviewer"];
        // ExternalOutstandingHumanReviewerLogins is deliberately left empty here: the daemon
        // filters Copilot out before ever recording it, which is the fact under test.

        TaskStatusRow row = StatusFixtures.Compose(preApproved, copilotOnly);

        row.Attention.NeedsYou.Should().BeFalse();
        row.Attention.Cause.Should().NotContain("human approval",
            "no human review is outstanding — only Copilot's, which the daemon's own merge gate "
            + "never counts as a human reviewer");
    }

    /// <summary>
    /// The pre-approved "GitHub's own gates read satisfied" claim must not fire while CI is still
    /// reporting: CloseoutEngine's own HasPendingChecks short-circuit runs ahead of the
    /// review-decision and outstanding-reviewer reads this composer draws on, so a quiet-looking
    /// RunDetails with checks still pending is not actually a merged-or-about-to-merge state
    /// (independent pre-PR review, cycle 1, conformance lens).
    /// </summary>
    [Fact]
    public void A_pre_approved_task_with_checks_still_pending_does_not_claim_gates_are_satisfied()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/26";
        TaskListItem preApproved = StatusFixtures.Task(TaskState.Done, runId, pullRequest, preApproved: true);

        RunDetails checksPending = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 26);
        checksPending.ExternalReviewChecksPending = true;

        TaskStatusRow row = StatusFixtures.Compose(preApproved, checksPending);

        row.Attention.NeedsYou.Should().BeFalse();
        row.Attention.Cause.Should().NotContain("gates read satisfied",
            "CI is still reporting, so nothing has actually merged and nothing is guaranteed to");
        row.Attention.Cause.Should().Contain("CI checks");
    }

    /// <summary>
    /// One outstanding reviewer, named, on both paths (task: the people a pull request is waiting
    /// on are named). "Waiting on human approval" told the owner nothing they could act on: their
    /// only lever here is social, and a social lever needs a name.
    /// </summary>
    [Fact]
    public void One_outstanding_human_reviewer_is_named_on_both_paths()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/30";
        RunDetails run = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 30);
        run.ExternalOutstandingReviewerLogins = ["alice"];
        run.ExternalOutstandingHumanReviewerLogins = ["alice"];

        TaskStatusRow preApproved = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, pullRequest, preApproval: PreApprovalMode.On), run);

        preApproved.Attention.Level.Should().Be(AttentionLevel.WaitingHandled,
            "pre-approval removed the owner as a synchronous gate; this stays a waiting state");
        preApproved.Attention.Cause.Should().Contain("review from `alice`");
        preApproved.Attention.Cause.Should().NotContain("needs you");

        TaskStatusRow unflagged = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, pullRequest), run);

        unflagged.Attention.Cause.Should().Contain("awaiting review from `alice`");
        unflagged.Attention.Cause.Should().NotContain("the merge is yours",
            "the merge is not the owner's while a requested reviewer is still outstanding");
        unflagged.Attention.Level.Should().Be(AttentionLevel.WaitingHandled,
            "somebody was asked and has not answered, so it is not the owner's turn — the same reading "
            + "the Copilot arm already gives its own pending request, and pairing an 'awaiting review' "
            + "sentence with a red needs-you marker would be the word-versus-marker contradiction");
    }

    /// <summary>
    /// The named wait pre-empts the Copilot arms below it, which is what drops "the merge is yours"
    /// — so it has to carry the checks-pending hedge those arms carry, or a reader who settles the
    /// review side would merge against a CI result nobody has read (the same correction the Landed
    /// and None arms each already took), and it names the wait's length on the same terms they do
    /// (Decisions Log #164).
    /// </summary>
    [Fact]
    public void A_named_review_wait_still_says_how_long_a_check_has_been_pending()
    {
        Guid runId = DomainId.New();
        RunDetails run = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 35);
        run.ExternalOutstandingReviewerLogins = ["alice"];
        run.ExternalOutstandingHumanReviewerLogins = ["alice"];
        run.ExternalReviewChecksPending = true;
        run.ExternalReviewChecksPendingSince = StatusFixtures.Now.AddHours(-9);

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, "https://github.com/x/y/pull/35"), run);

        row.Attention.Cause.Should().Contain("awaiting review from `alice`");
        row.Attention.Cause.Should().Contain("a check has been pending 9h");
        row.Attention.Cause.Should().NotContain("checks may still be reporting");
    }

    /// <summary>
    /// The other half of the level split: a CHANGES_REQUESTED verdict that survived thread triage
    /// IS the owner's turn — the reviewer has spoken, and nothing in the platform will answer them.
    /// </summary>
    [Fact]
    public void Changes_requested_with_nobody_outstanding_is_the_owners_turn()
    {
        Guid runId = DomainId.New();
        RunDetails run = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 36);
        run.ExternalReviewDecision = "CHANGES_REQUESTED";
        run.ExternalChangesRequestedByLogins = ["carol"];

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, "https://github.com/x/y/pull/36"), run);

        row.Attention.Level.Should().Be(AttentionLevel.NeedsYou);
        row.Attention.Cause.Should().Contain("awaiting review from `carol`");
    }

    [Fact]
    public void Two_outstanding_human_reviewers_are_both_named()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/31";
        RunDetails run = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 31);
        run.ExternalOutstandingReviewerLogins = ["alice", "bob"];
        run.ExternalOutstandingHumanReviewerLogins = ["alice", "bob"];

        TaskStatusRow preApproved = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, pullRequest, preApproval: PreApprovalMode.On), run);

        preApproved.Attention.Cause.Should().Contain("review from `alice`, `bob`");

        TaskStatusRow unflagged = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, pullRequest), run);

        unflagged.Attention.Cause.Should().Contain("awaiting review from `alice`, `bob`");
        unflagged.Attention.Cause.Should().NotContain("the merge is yours");
        unflagged.Attention.Level.Should().Be(AttentionLevel.WaitingHandled);
    }

    /// <summary>
    /// GitHub's <c>reviewDecision</c> is a verdict about the pull request and says nothing on its
    /// own about whose verdict it is, so the login that requested changes is named beside it —
    /// and when the last observation did not record that author, the verdict is stated without a
    /// login, or a reason for its absence, being invented for it (AGENTS.md, never guess at
    /// unobserved facts).
    /// </summary>
    [Fact]
    public void Changes_requested_names_the_login_that_requested_them()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/32";
        RunDetails run = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 32);
        run.ExternalReviewDecision = "CHANGES_REQUESTED";
        run.ExternalChangesRequestedByLogins = ["carol"];

        TaskStatusRow preApproved = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, pullRequest, preApproval: PreApprovalMode.On), run);

        preApproved.Attention.Level.Should().Be(AttentionLevel.WaitingHandled);
        preApproved.Attention.Cause.Should().Contain("the changes `carol` requested");
        preApproved.Attention.Cause.Should().NotContain("human approval",
            "the anonymous wording is the fallback for a verdict with nobody to name, not this");

        TaskStatusRow unflagged = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, pullRequest), run);

        unflagged.Attention.Cause.Should().Contain("awaiting review from `carol`");
        unflagged.Attention.Cause.Should().NotContain("the merge is yours");

        RunDetails authorNotRecorded = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 32);
        authorNotRecorded.ExternalReviewDecision = "CHANGES_REQUESTED";

        TaskStatusRow unnamed = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, pullRequest), authorNotRecorded);

        unnamed.Attention.Cause.Should().Contain("does not name whose verdict");
        unnamed.Attention.Cause.Should().NotContain("the merge is yours");
    }

    /// <summary>
    /// The other half of the contract: with nothing human outstanding, both paths read exactly as
    /// they did before anybody was nameable. A hedge left behind on a quiet pull request would be
    /// the same defect in the other direction.
    /// </summary>
    [Fact]
    public void No_outstanding_human_reviewer_restores_the_original_wording_on_both_paths()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/33";
        RunDetails quiet = StatusFixtures.Run(runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 33);
        quiet.ExternalReviewState = ExternalReviewState.None;

        TaskStatusRow unflagged = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, pullRequest), quiet);

        unflagged.Attention.NeedsYou.Should().BeTrue();
        unflagged.Attention.Cause.Should().Contain("no external review activity recorded");
        unflagged.Attention.Cause.Should().Contain("the merge is yours");
        unflagged.Attention.Cause.Should().NotContain("awaiting review from");

        TaskStatusRow preApproved = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, pullRequest, preApproval: PreApprovalMode.On), quiet);

        preApproved.Attention.Cause.Should().Be(
            "pre-approved — GitHub's own gates read satisfied; the daemon merges it on its own");

        // Copilot outstanding is not a person: the daemon's own gate never counts it as one, so
        // neither path may name it as a human review the merge is waiting on.
        RunDetails copilotOnly = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 33);
        copilotOnly.ExternalReviewState = ExternalReviewState.None;
        copilotOnly.ExternalOutstandingReviewerLogins = ["copilot-pull-request-reviewer"];

        TaskStatusRow copilotRow = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, pullRequest), copilotOnly);

        copilotRow.Attention.Cause.Should().Contain("the merge is yours");
        copilotRow.Attention.Cause.Should().NotContain("awaiting review from");
    }

    /// <summary>
    /// The after-human-review mode's own two gates on the board (task: ... and pre-approval gains
    /// a mode that waits for human review). Three readings, never two: never observed, observed as
    /// nobody-asked, and observed with somebody asked who has not approved the head. The middle
    /// one is the only one that names the owner as the person who acts, because it is the only one
    /// where they can.
    /// </summary>
    [Fact]
    public void After_human_review_says_which_of_its_two_gates_is_holding_the_merge()
    {
        Guid runId = DomainId.New();
        string pullRequest = "https://github.com/x/y/pull/34";
        TaskListItem task = StatusFixtures.Task(
            TaskState.Done, runId, pullRequest, preApproval: PreApprovalMode.AfterHumanReview);

        RunDetails notObserved = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 34);
        TaskStatusRow unobserved = StatusFixtures.Compose(task, notObserved);

        unobserved.Attention.Level.Should().Be(AttentionLevel.WaitingHandled);
        unobserved.Attention.Cause.Should().Contain("a closeout sweep to observe whether a human review");

        RunDetails nobodyAsked = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 34);
        nobodyAsked.ExternalHumanReviewEverRequested = false;
        TaskStatusRow waitingForAReviewer = StatusFixtures.Compose(task, nobodyAsked);

        waitingForAReviewer.Attention.Level.Should().Be(AttentionLevel.WaitingHandled,
            "the mode is the owner's own standing instruction, so it is a wait, not a park or a nudge");
        waitingForAReviewer.Attention.Cause.Should().Contain("a human reviewer to be requested at all");
        waitingForAReviewer.Attention.Cause.Should().Contain(
            $"h9k task set-pre-approved {TaskListCommand.ShortId(task.Id)} on",
            "the owner is the one who adds a reviewer or flips the mode, so the line says how");
        waitingForAReviewer.Attention.Cause.Should().NotContain("nothing for you to do here",
            "this is the one wait on that list only the owner can clear — telling them otherwise is "
            + "the sentence that leaves the pull request sitting forever");

        RunDetails asked = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 34);
        asked.ExternalHumanReviewEverRequested = true;
        asked.ExternalHumanReviewersAwaitingApprovalLogins = ["alice"];
        TaskStatusRow waitingForApproval = StatusFixtures.Compose(task, asked);

        waitingForApproval.Attention.Cause.Should().Contain("approval of the current head from `alice`");

        // A reviewer whose request is still outstanding is, by construction, also awaiting
        // approval, so the two lists overlap and the line has to name them once rather than twice
        // (conformance review, cycle 1). Someone awaiting approval who is NOT outstanding — the
        // reviewer GitHub retired the request for when they answered without approving — is still
        // named by the second clause, which is the only place they appear at all.
        RunDetails overlapping = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 34);
        overlapping.ExternalHumanReviewEverRequested = true;
        overlapping.ExternalOutstandingHumanReviewerLogins = ["alice"];
        overlapping.ExternalHumanReviewersAwaitingApprovalLogins = ["alice"];
        TaskStatusRow namedOnce = StatusFixtures.Compose(task, overlapping);

        namedOnce.Attention.Cause.Should().Contain("review from `alice`");
        namedOnce.Attention.Cause.Should().NotContain("approval of the current head",
            "alice is already named as the person the review is waiting on, and saying her again in a "
            + "second clause of the same sentence names one person twice");

        overlapping.ExternalHumanReviewersAwaitingApprovalLogins = ["alice", "bob"];
        TaskStatusRow bothNamed = StatusFixtures.Compose(task, overlapping);

        bothNamed.Attention.Cause.Should().Contain("review from `alice`");
        bothNamed.Attention.Cause.Should().Contain("approval of the current head from `bob`");
        bothNamed.Attention.Cause.Should().NotContain("`alice`, `bob`",
            "only bob is left to name by the second clause");

        // The same overlap through the other clause: a reviewer whose verdict requests changes has
        // not approved the head either, so they are in both lists and named once.
        RunDetails blocked = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 34);
        blocked.ExternalHumanReviewEverRequested = true;
        blocked.ExternalReviewDecision = "CHANGES_REQUESTED";
        blocked.ExternalChangesRequestedByLogins = ["carol"];
        blocked.ExternalHumanReviewersAwaitingApprovalLogins = ["carol"];
        TaskStatusRow blockedRow = StatusFixtures.Compose(task, blocked);

        blockedRow.Attention.Cause.Should().Contain("the changes `carol` requested");
        blockedRow.Attention.Cause.Should().NotContain("approval of the current head",
            "carol's verdict is already the named wait; her missing approval is the same fact");

        // A branch rule wanting an approval with nobody outstanding is the shape the anonymous
        // "human approval" wording exists for — but under this mode somebody IS named, so the
        // fallback is retired rather than stated beside the named clause.
        RunDetails ruleAndName = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 34);
        ruleAndName.ExternalHumanReviewEverRequested = true;
        ruleAndName.ExternalReviewDecision = "REVIEW_REQUIRED";
        ruleAndName.ExternalHumanReviewersAwaitingApprovalLogins = ["dave"];
        TaskStatusRow namedNotAnonymous = StatusFixtures.Compose(task, ruleAndName);

        namedNotAnonymous.Attention.Cause.Should().Contain("approval of the current head from `dave`");
        namedNotAnonymous.Attention.Cause.Should().NotContain("human approval",
            "the anonymous fallback is for a wait with nobody to name, and dave is named");

        RunDetails approved = StatusFixtures.Run(
            runId, RunState.AwaitingReview, sessionProcessId: null, pullRequestNumber: 34);
        approved.ExternalHumanReviewEverRequested = true;
        TaskStatusRow clear = StatusFixtures.Compose(task, approved);

        clear.Attention.Cause.Should().Be(
            "pre-approved after-human-review — GitHub's own gates read satisfied and every requested "
            + "reviewer has approved the current head; the daemon merges it on its own");
    }

    /// <summary>
    /// Delivered work nobody is assigned to. h9k pr resolve reopens a done task to Queued and
    /// keeps its pull request; h9k task unassign then takes it to Published, which leaves an open
    /// pull request with no run watching it and no owner whose nodes could claim the follow-up.
    /// Origin incident (pre-PR review, 2026-08-22): every non-Done Delivered row was reported as
    /// waiting-and-handled, so this one said "waiting" while its own phase line said nothing was
    /// watching it and nothing was ever going to move it.
    /// </summary>
    [Fact]
    public void A_delivered_task_nobody_is_assigned_to_asks_for_the_assignment()
    {
        TaskListItem unassigned = StatusFixtures.Task(
            TaskState.Published, pullRequest: "https://github.com/x/y/pull/24");

        TaskStatusRow row = StatusFixtures.Compose(unassigned);

        row.State.Should().Be(LifecycleState.Delivered);
        row.Attention.NeedsYou.Should().BeTrue("nothing clears this on its own");
        row.Attention.Cause.Should().Contain("not queued");
        row.Attention.Lever.Should().Be($"h9k task queue {TaskListCommand.ShortId(unassigned.Id)}");
        row.Group.Should().Be(AttentionBucket.NeedsYou);
        row.Phase.Detail.Should().Contain("no run record is watching it",
            "the phase and the attention line tell the same story about this row");
    }

    [Fact]
    public void A_pull_request_the_monitor_is_still_working_is_not_an_ask()
    {
        Guid runId = DomainId.New();
        RunDetails failing = StatusFixtures.Run(runId, RunState.ChecksFailing, sessionProcessId: null, pullRequestNumber: 24);
        failing.FailingChecks = ["build (ubuntu)"];

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, "https://github.com/x/y/pull/24"), failing);

        row.Attention.Level.Should().Be(AttentionLevel.WaitingHandled);
        row.Attention.Cause.Should().Contain("closeout monitor owns the next move");
        row.Phase.Detail.Should().Contain("build (ubuntu)", "the phase names what was observed failing");
    }

    /// <summary>
    /// A conflicting pull request is being handled by the closeout monitor's rebase follow-up
    /// exactly like a failing check or an unresolved thread, so it wants the same marker as
    /// those two — not the silent <see cref="AttentionLevel.None"/> a missing switch arm falls
    /// through to (adversarial pre-PR review, cycle 2).
    /// </summary>
    [Fact]
    public void A_pull_request_conflicting_with_its_base_is_not_an_ask()
    {
        Guid runId = DomainId.New();
        RunDetails conflicting = StatusFixtures.Run(runId, RunState.Conflicting, sessionProcessId: null, pullRequestNumber: 24);

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, "https://github.com/x/y/pull/24"), conflicting);

        row.Attention.Level.Should().Be(AttentionLevel.WaitingHandled);
        row.Attention.Cause.Should().Contain("closeout monitor owns the next move");
    }

    [Fact]
    public void A_pull_request_closed_without_merging_is_never_reported_as_done()
    {
        Guid runId = DomainId.New();
        RunDetails closed = StatusFixtures.Run(
            runId, RunState.Failed, sessionProcessId: null, pullRequestNumber: 24);
        closed.FailureReason = RunDetails.PullRequestClosedWithoutMerge;
        closed.PullRequestUrl = "https://github.com/x/y/pull/24";

        TaskListItem task = StatusFixtures.Task(TaskState.Done, runId, "https://github.com/x/y/pull/24");

        TaskStatusRow row = StatusFixtures.Compose(task, closed);

        row.State.Should().Be(LifecycleState.Delivered, "closeout ended, but not the way Done claims");
        row.Attention.NeedsYou.Should().BeTrue();
        row.Attention.Cause.Should().Contain("without a merge being observed").And.Contain(closed.FailureReason,
            "the closure is quoted from the record that observed it, not inferred from the run state");
        row.Attention.Lever.Should().Be($"h9k task abandon {TaskListCommand.ShortId(task.Id)} --reason \"…\"",
            "a follow-up run onto a closed pull request's branch rejoins no watch, and the closed pull "
            + "request moves nothing, so walking away is what clears the row");
    }

    /// <summary>
    /// The closed-unmerged lever is the one TaskDecider.Abandon accepts for a Done task, and a
    /// pr-review task reaches it the same way, so its type does not send it back to the URL.
    /// </summary>
    [Fact]
    public void A_pr_review_task_whose_pull_request_closed_without_merging_is_also_walked_away_from()
    {
        Guid runId = DomainId.New();
        RunDetails closed = StatusFixtures.Run(runId, RunState.Failed, sessionProcessId: null, pullRequestNumber: 24);
        closed.FailureReason = RunDetails.PullRequestClosedWithoutMerge;
        closed.PullRequestUrl = "https://github.com/x/y/pull/24";
        TaskListItem task = StatusFixtures.Task(
            TaskState.Done, runId, "https://github.com/x/y/pull/24", type: TaskType.PrReview);

        TaskStatusRow row = StatusFixtures.Compose(task, closed);

        row.Attention.Lever.Should().Be($"h9k task abandon {TaskListCommand.ShortId(task.Id)} --reason \"…\"");
    }

    /// <summary>
    /// The missing-run sweep's own arm of IsOrphanSweepCandidate (AttentionComposer.cs) admits a
    /// run that recorded no pull-request number of its own, because CloseoutEngine's missing-run
    /// sweep watches that shape too — but only until the sweep's own InspectMissingRunAsync finds
    /// the pull request closed rather than merged and appends PullRequestClosed onto this run's
    /// own stream (RecordClosedAsync). From that point NeedsMissingRunSweep excludes the row
    /// permanently, exactly as it already does for the recorded-number case above, so the second
    /// arm must carry the identical FailureReason exclusion the first arm always has (independent
    /// pre-PR review, cycle 1, both lenses) — otherwise this row keeps claiming to be watched for
    /// a merge that will never come.
    /// </summary>
    [Fact]
    public void A_missing_run_records_pull_request_closed_without_merging_is_never_reported_as_still_watched()
    {
        Guid runId = DomainId.New();
        RunDetails closed = StatusFixtures.Run(runId, RunState.Failed, sessionProcessId: null);
        closed.FailureReason = RunDetails.PullRequestClosedWithoutMerge;
        closed.PullRequestUrl = "https://github.com/x/y/pull/24";

        TaskListItem task = StatusFixtures.Task(TaskState.Done, runId, "https://github.com/x/y/pull/24");

        TaskStatusRow row = StatusFixtures.Compose(task, closed);

        row.Attention.Cause.Should().Contain("nothing is watching this pull request any more")
            .And.NotContain("still eligible for closeout's merge observation");
        row.Attention.Lever.Should().Be($"h9k task abandon {TaskListCommand.ShortId(task.Id)} --reason \"…\"");
    }

    /// <summary>
    /// RunState.Failed is what every run failure records, and only one of the ways to reach it is
    /// a pull request closed without merging. Origin incident (pre-PR review, 2026-08-22): both
    /// the phase and the attention line read that state as a closure, so a task whose gates had
    /// failed and which a human then resolved onto a pull request was described, permanently and
    /// in red, by an event nobody had observed.
    /// </summary>
    [Fact]
    public void A_run_that_failed_on_its_gates_is_never_described_as_a_pull_request_that_closed()
    {
        Guid runId = DomainId.New();
        RunDetails failed = StatusFixtures.Run(runId, RunState.Failed, sessionProcessId: null);
        failed.FailureReason = "Verification failed: test";
        failed.FailedGates = ["test"];

        // Resolved onto a pull request the human says the work landed in, so the row is Delivered.
        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, "https://github.com/x/y/pull/24"), failed);

        row.State.Should().Be(LifecycleState.Delivered);
        row.Attention.Cause.Should().Contain("Verification failed: test").And.NotContain("closed without merging");
        row.Phase.Text.Should().NotContain("closed without merging");
        row.Phase.Text.Should().Contain("the run ended without a merge");
    }

    /// <summary>
    /// The run-side counterpart to h9k task resolve --pr (backlog: a pull request recorded by
    /// h9k task resolve --pr is observed to merge like every other pull request the platform
    /// knows about): once RunDetails.PullRequestNumber is recorded, CloseoutEngine's orphan
    /// sweep actually watches this row for a merge, so the cause must not claim nothing is
    /// watching — that would contradict the very sweep the recording exists to reach.
    /// </summary>
    [Fact]
    public void A_failed_runs_recorded_pull_request_is_described_as_watched_by_the_orphan_sweep()
    {
        Guid runId = DomainId.New();
        RunDetails failed = StatusFixtures.Run(runId, RunState.Failed, sessionProcessId: null, pullRequestNumber: 24);
        failed.FailureReason = "Verification failed: test";
        failed.PullRequestUrl = "https://github.com/x/y/pull/24";

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, "https://github.com/x/y/pull/24"), failed);

        row.Attention.NeedsYou.Should().BeTrue();
        row.Attention.Cause.Should().Contain("this pull request is still eligible for closeout's merge observation")
            .And.NotContain("nothing is watching this pull request any more");
    }

    /// <summary>
    /// The pull request in the test above is still open, and h9k pr resolve is exactly what puts
    /// it back under the closeout monitor's watch — TaskDecider.Reopen accepts a done task with a
    /// pull request, a recorded run and a branch, which is this row precisely. Origin incident
    /// (pre-PR review, 2026-08-22): the row offered a bare URL instead, on the false premise that
    /// pr resolve does not apply to a task the stream records as Done, which left it permanently
    /// red with nothing that clears it.
    /// </summary>
    [Fact]
    public void An_open_pull_request_nothing_is_watching_is_put_back_under_watch_by_pr_resolve()
    {
        Guid runId = DomainId.New();
        TaskListItem task = StatusFixtures.Task(TaskState.Done, runId, "https://github.com/x/y/pull/24");
        RunDetails failed = StatusFixtures.Run(runId, RunState.Failed, sessionProcessId: null);
        failed.FailureReason = "Verification failed: test";

        TaskStatusRow row = StatusFixtures.Compose(task, failed);

        row.Attention.NeedsYou.Should().BeTrue();
        row.Attention.Lever.Should().Be($"h9k pr resolve {TaskListCommand.ShortId(task.Id)}",
            "the follow-up run rejoins the watch set, and its merge is observed — the same remedy "
            + "a dependent blocked on this task is given");
    }

    /// <summary>
    /// The one thing that would make that advice a lie: TaskDecider.Reopen refuses a follow-up
    /// with no branch to resume, so a run document that recorded none gets the pull request rather
    /// than a command the platform will turn down (the never-advise-a-refused-lever rule).
    /// </summary>
    [Fact]
    public void A_run_with_no_branch_recorded_is_never_sent_to_pr_resolve()
    {
        Guid runId = DomainId.New();
        RunDetails failed = StatusFixtures.Run(
            runId, RunState.Failed, sessionProcessId: null, branch: string.Empty);
        failed.FailureReason = "Verification failed: test";

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Done, runId, "https://github.com/x/y/pull/24"), failed);

        row.Attention.Lever.Should().Be("https://github.com/x/y/pull/24",
            "there is no branch to resume, so the reopen would be refused");
    }

    /// <summary>
    /// A task closed by hand keeps the run document it was closed on top of, because TaskResolved
    /// does not clear CurrentRunId. Origin incident (pre-PR review, 2026-08-22): the closeout
    /// composition read that leftover run before asking whether anything had been pushed, so
    /// h9k task resolve with no --pr rendered as Delivered — a claim that work was pushed and a
    /// merge was pending, for a task that never pushed anything and never would again.
    /// </summary>
    [Fact]
    public void A_task_closed_by_hand_with_nothing_pushed_is_done_whatever_its_last_run_recorded()
    {
        Guid runId = DomainId.New();
        RunDetails failed = StatusFixtures.Run(runId, RunState.Failed, sessionProcessId: null);
        failed.FailureReason = "Verification failed: test";

        TaskStatusRow row = StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done, runId), failed);

        row.State.Should().Be(LifecycleState.Done, "nothing was pushed, so there is no merge to wait for");
        row.Group.Should().Be(AttentionBucket.Done);
        row.Attention.NeedsYou.Should().BeFalse("a row nothing will ever move again must not sit in red");
        row.Attention.Cause.Should().BeEmpty();
    }

    [Fact]
    public void A_question_asked_names_the_only_command_the_platform_actually_has()
    {
        TaskStatusRow row = StatusFixtures.Compose(StatusFixtures.Task(TaskState.NeedsHuman));

        row.Attention.NeedsYou.Should().BeTrue();
        row.Attention.Cause.Should().Contain("no command answers it yet",
            "never advise a lever the platform will refuse");
        row.Attention.Lever.Should().StartWith("h9k task show");
        row.Priority.Should().Be(0, "needs-you outranks everything");
    }

    [Fact]
    public void A_session_the_machine_says_is_gone_stalls_the_row_and_says_which_silence_it_is()
    {
        Guid runId = DomainId.New();

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId),
            StatusFixtures.Run(runId, RunState.Running),
            liveness: SessionLiveness.Gone);

        row.Stalled.Should().BeTrue();
        row.Group.Should().Be(AttentionBucket.Stalled);
        row.Attention.Cause.Should().Contain("process is gone");
        row.Attention.Lever.Should().StartWith("h9k logs");
    }

    [Fact]
    public void A_live_session_whose_stream_went_quiet_stalls_for_the_other_reason()
    {
        Guid runId = DomainId.New();

        TaskStatusRow row = StatusFixtures.Compose(
            StatusFixtures.Task(TaskState.Claimed, runId),
            StatusFixtures.Run(runId, RunState.Running),
            silentSince: Now.AddHours(-2));

        row.Stalled.Should().BeTrue();
        row.Attention.Cause.Should().Contain("alive but its stream has been silent");
    }

    [Fact]
    public void Working_and_settled_rows_ask_for_nothing()
    {
        Guid runId = DomainId.New();

        StatusFixtures.Compose(
                StatusFixtures.Task(TaskState.Claimed, runId),
                StatusFixtures.Run(runId, RunState.Running),
                silentSince: Now.AddMinutes(-2))
            .Attention.Level.Should().Be(AttentionLevel.None);
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Draft)).Attention.Level.Should().Be(AttentionLevel.None);
        StatusFixtures.Compose(StatusFixtures.Task(TaskState.Done)).Attention.Level.Should().Be(AttentionLevel.None);
    }

    [Fact]
    public void Stream_renderer_shows_text_tools_and_outcome_without_duplicating_the_summary()
    {
        string[] lines =
        [
            """{"type":"system","subtype":"init","model":"claude-fable-5"}""",
            """{"type":"assistant","message":{"content":[{"type":"text","text":"Working on it."},{"type":"tool_use","name":"Write"}]}}""",
            """{"type":"user","message":{"content":[{"type":"tool_result"}]}}""",
            """{"type":"assistant","message":{"content":[{"type":"text","text":"All done, summary here."}]}}""",
            """{"type":"result","subtype":"success","is_error":false,"result":"All done, summary here.","usage":{"output_tokens":42}}""",
        ];

        string rendered = string.Join("\n", StreamRenderer.Render(lines));

        rendered.Should().Contain("claude-fable-5");
        rendered.Should().Contain("Working on it.");
        rendered.Should().Contain("⚙ Write");
        rendered.Should().Contain("agent finished (42 output tokens)");
        rendered.Split("All done, summary here.").Should().HaveCount(2, "the result's duplicate of the final message is suppressed");
    }

    [Fact]
    public void Malformed_lines_render_dimmed_rather_than_failing()
    {
        string rendered = string.Join("\n", StreamRenderer.Render(["not json at all"]));

        rendered.Should().Contain("not json at all");
    }
}
