using FluentAssertions;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Shared.Exceptions;
using Hall9k.Domain.Shared.ValueObjects;
using Xunit;

namespace Hall9k.Tests.Domain;

public sealed class TaskDeciderTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Add_without_objective_fails_the_readiness_contract()
    {
        Action act = () => TaskDecider.Add(
            DomainId.New(), DomainId.New(), objective: " ",
            acceptanceCriteria: ["it works"], TaskType.Feature,
            agentContext: null, constraints: null, externalReference: null,
            addedAt: Now, addedByOwnerId: DomainId.New());

        act.Should().Throw<DomainValidationException>().WithMessage("*objective*");
    }

    /// <summary>
    /// The task override is the most specific link in the model chain (Decisions Log #33).
    /// It is vetted here because the value ends up on the executor's /bin/sh command line.
    /// </summary>
    [Fact]
    public void Add_canonicalizes_a_model_override_and_leaves_it_unknown_when_unstated()
    {
        TaskAdded withOverride = TaskDecider.Add(
            DomainId.New(), DomainId.New(), objective: "Pin the model",
            acceptanceCriteria: ["it is recorded"], TaskType.Feature,
            agentContext: null, constraints: null, externalReference: null,
            addedAt: Now, addedByOwnerId: DomainId.New(), model: " OPUS ");

        withOverride.Model.Should().Be(AgentModel.Opus);

        TaskAdded withoutOverride = TaskDecider.Add(
            DomainId.New(), DomainId.New(), objective: "Let the chain decide",
            acceptanceCriteria: ["it is recorded"], TaskType.Feature,
            agentContext: null, constraints: null, externalReference: null,
            addedAt: Now, addedByOwnerId: DomainId.New());

        withoutOverride.Model.Should().Be(
            AgentModel.Unknown, "an unstated override defers to the role, project, and platform levels");
    }

    /// <summary>
    /// The word 'default' passes the shell charset check, so nothing but the value object
    /// stops it becoming a task override that spawns on the owner's personal setting.
    /// </summary>
    [Fact]
    public void Add_treats_a_model_of_default_as_no_override_rather_than_as_a_model_name()
    {
        TaskAdded added = TaskDecider.Add(
            DomainId.New(), DomainId.New(), objective: "Leave the model to the chain",
            acceptanceCriteria: ["It defers"], TaskType.Feature,
            agentContext: null, constraints: null, externalReference: null,
            addedAt: Now, addedByOwnerId: DomainId.New(), model: " Default ");

        added.Model.Should().Be(
            AgentModel.Unknown, "'default' states no preference; it is never the model a session ran on");
    }

    [Fact]
    public void Add_rejects_a_model_that_could_not_be_handed_to_the_executors_shell()
    {
        Action act = () => TaskDecider.Add(
            DomainId.New(), DomainId.New(), objective: "Smuggle a command",
            acceptanceCriteria: ["it is refused"], TaskType.Feature,
            agentContext: null, constraints: null, externalReference: null,
            addedAt: Now, addedByOwnerId: DomainId.New(), model: "opus; rm -rf /");

        act.Should().Throw<DomainValidationException>().WithMessage("*not a usable model name*");
    }

    /// <summary>
    /// Task: the review pipeline's stage composition becomes configuration recorded per run — a
    /// build that sets nothing anywhere must run the exact pipeline today's does, so a task that
    /// never names an override records none.
    /// </summary>
    [Fact]
    public void Add_leaves_the_review_stage_composition_unset_when_unstated()
    {
        TaskAdded added = TaskDecider.Add(
            DomainId.New(), DomainId.New(), objective: "Let the chain decide",
            acceptanceCriteria: ["it is recorded"], TaskType.Feature,
            agentContext: null, constraints: null, externalReference: null,
            addedAt: Now, addedByOwnerId: DomainId.New());

        added.ReviewStageComposition.Should().BeNull("nothing set anywhere is the unchanged-defaults case");
    }

    [Fact]
    public void Add_canonicalizes_a_review_stage_composition_override()
    {
        TaskAdded added = TaskDecider.Add(
            DomainId.New(), DomainId.New(), objective: "Prototype fast",
            acceptanceCriteria: ["it is recorded"], TaskType.Feature,
            agentContext: null, constraints: null, externalReference: null,
            addedAt: Now, addedByOwnerId: DomainId.New(),
            reviewStageComposition: "skip-final-pass", reviewStageCompositionAcknowledged: true);

        added.ReviewStageComposition?.Value.Should().Be("SkipFinalPass");
    }

    [Fact]
    public void Add_refuses_a_composition_that_drops_a_lens_without_acknowledgment()
    {
        Action act = () => TaskDecider.Add(
            DomainId.New(), DomainId.New(), objective: "Prototype fast",
            acceptanceCriteria: ["it is recorded"], TaskType.Feature,
            agentContext: null, constraints: null, externalReference: null,
            addedAt: Now, addedByOwnerId: DomainId.New(), reviewStageComposition: "adversarial-only");

        act.Should().Throw<DomainValidationException>()
            .WithMessage("*conformance lens*")
            .WithMessage("*--accept-reduced-review*");
    }

    [Fact]
    public void Add_treats_a_review_stage_composition_of_default_as_no_override()
    {
        TaskAdded added = TaskDecider.Add(
            DomainId.New(), DomainId.New(), objective: "Let the chain decide",
            acceptanceCriteria: ["it is recorded"], TaskType.Feature,
            agentContext: null, constraints: null, externalReference: null,
            addedAt: Now, addedByOwnerId: DomainId.New(), reviewStageComposition: " Default ");

        added.ReviewStageComposition.Should().BeNull("'default' states no preference, the AgentModel convention");
    }

    [Fact]
    public void OverrideReviewCaps_with_nothing_set_refuses()
    {
        TaskAggregate task = ClaimedTask();

        Action act = () => TaskDecider.OverrideReviewCaps(
            task, Optional<int?>.None, Optional<int?>.None, Optional<int?>.None, Optional<int?>.None, Now, Owner);

        act.Should().Throw<DomainValidationException>().WithMessage("*Nothing to change*");
    }

    [Fact]
    public void OverrideReviewCaps_accepts_zero_on_a_per_run_cap_as_the_takeover_lever()
    {
        TaskAggregate task = ClaimedTask();

        task.Apply(TaskDecider.OverrideReviewCaps(
            task, Optional<int?>.Of(0), Optional<int?>.None, Optional<int?>.None, Optional<int?>.None, Now, Owner));

        task.MaxComplianceReviewCycles.Should().Be(0, "0 always parks immediately, since cycles-since-grant can never be negative");
    }

    [Fact]
    public void OverrideReviewCaps_rejects_a_negative_per_run_cap()
    {
        TaskAggregate task = ClaimedTask();

        Action act = () => TaskDecider.OverrideReviewCaps(
            task, Optional<int?>.Of(-1), Optional<int?>.None, Optional<int?>.None, Optional<int?>.None, Now, Owner);

        act.Should().Throw<DomainValidationException>().WithMessage("*--max-compliance-review-cycles*");
    }

    [Fact]
    public void OverrideReviewCaps_rejects_a_lifetime_budget_below_one()
    {
        TaskAggregate task = ClaimedTask();

        Action act = () => TaskDecider.OverrideReviewCaps(
            task, Optional<int?>.None, Optional<int?>.None, Optional<int?>.None, Optional<int?>.Of(0), Now, Owner);

        act.Should().Throw<DomainValidationException>().WithMessage("*--lifetime-review-cycle-budget*");
    }

    /// <summary>
    /// Deliberately state-agnostic, unlike Revise (Decisions Log #34): the takeover lever needs
    /// to reach a task whose run is live right now, which is Claimed, not Draft. Each of the four
    /// caps is independent, so setting only one leaves the other three untouched.
    /// </summary>
    [Fact]
    public void OverrideReviewCaps_applies_on_a_claimed_task_and_leaves_the_other_three_caps_alone()
    {
        TaskAggregate task = ClaimedTask();

        task.Apply(TaskDecider.OverrideReviewCaps(
            task, Optional<int?>.Of(1), Optional<int?>.None, Optional<int?>.None, Optional<int?>.None, Now, Owner));

        task.MaxComplianceReviewCycles.Should().Be(1, "the takeover lever: at or below the track's current cycle count");
        task.MaxAdversarialReviewCycles.Should().BeNull("absent means left alone");
        task.MaxFinalFullPassRounds.Should().BeNull("absent means left alone");
        task.LifetimeReviewCycleBudget.Should().BeNull("absent means left alone");
    }

    [Fact]
    public void OverrideReviewCaps_clears_an_override_with_a_present_null()
    {
        TaskAggregate task = ClaimedTask();
        task.Apply(TaskDecider.OverrideReviewCaps(
            task, Optional<int?>.None, Optional<int?>.None, Optional<int?>.None, Optional<int?>.Of(40), Now, Owner));
        task.LifetimeReviewCycleBudget.Should().Be(40);

        task.Apply(TaskDecider.OverrideReviewCaps(
            task, Optional<int?>.None, Optional<int?>.None, Optional<int?>.None, Optional<int?>.Of(null), Now, Owner));

        task.LifetimeReviewCycleBudget.Should().BeNull("present-with-null clears the override back to the project or node");
    }

    /// <summary>
    /// Creation is identity, not readiness (Decisions Log #34): a draft exists in order to
    /// gather criteria, so demanding them at Add would put the gate in the wrong place. The
    /// gate is Publish, and the test below is the other half of this one.
    /// </summary>
    [Fact]
    public void Add_without_acceptance_criteria_produces_a_draft_rather_than_refusing()
    {
        TaskAdded added = TaskDecider.Add(
            DomainId.New(), DomainId.New(), objective: "Add rate limiting to auth endpoints",
            acceptanceCriteria: [" ", ""], TaskType.Feature,
            agentContext: null, constraints: null, externalReference: null,
            addedAt: Now, addedByOwnerId: DomainId.New());

        added.AcceptanceCriteria.Should().BeEmpty("blank criteria are no criteria");
        added.StartsAsDraft.Should().BeTrue("every task h9k creates now starts as a draft");

        TaskAggregate task = new();
        task.Apply(added);
        task.State.Should().Be(TaskState.Draft);
    }

    [Fact]
    public void Publish_without_acceptance_criteria_fails_the_readiness_contract()
    {
        TaskAggregate task = new();
        task.Apply(TaskDecider.Add(
            DomainId.New(), DomainId.New(), objective: "Add rate limiting to auth endpoints",
            acceptanceCriteria: [], TaskType.Feature,
            agentContext: null, constraints: null, externalReference: null,
            addedAt: Now, addedByOwnerId: Owner));

        Action act = () => TaskDecider.Publish(task, TaskDependencyGraph.Empty, Now, Owner);

        act.Should().Throw<DomainValidationException>().WithMessage("*acceptance criter*");
    }

    /// <summary>
    /// Backlog: publishing an untracked task under a tracking backlog policy. A project that
    /// tracks its backlog in GitHub issues is also a dedup gate: a draft with no linked item
    /// refuses to publish until a human or orchestrator either links what a search found, or
    /// attests none exists. The refusal states both resolutions verbatim.
    /// </summary>
    [Fact]
    public void Publish_under_a_github_issues_backlog_policy_refuses_an_unlinked_draft()
    {
        TaskAggregate task = DraftTask();

        Action act = () => TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, Now, Owner, BacklogPolicy.GitHubIssues);

        act.Should().Throw<DomainBusinessRuleException>()
            .WithMessage("*GitHub issues*")
            .WithMessage($"*h9k task link-issue {task.Id}*")
            .WithMessage($"*h9k task publish {task.Id} --no-existing-item*")
            .WithMessage($"*h9k task publish {task.Id} --untracked*");
    }

    [Fact]
    public void Publish_under_a_jira_backlog_policy_refuses_an_unlinked_draft()
    {
        TaskAggregate task = DraftTask();

        Action act = () => TaskDecider.Publish(task, TaskDependencyGraph.Empty, Now, Owner, BacklogPolicy.Jira);

        act.Should().Throw<DomainBusinessRuleException>()
            .WithMessage("*Jira*")
            .WithMessage($"*h9k task link-jira {task.Id}*")
            .WithMessage($"*h9k task publish {task.Id} --no-existing-item*")
            .WithMessage($"*h9k task publish {task.Id} --untracked*");
    }

    [Fact]
    public void Publish_under_a_linear_backlog_policy_refuses_an_unlinked_draft_with_the_three_choices()
    {
        TaskAggregate task = DraftTask();

        Action act = () => TaskDecider.Publish(task, TaskDependencyGraph.Empty, Now, Owner, BacklogPolicy.Linear);

        act.Should().Throw<DomainBusinessRuleException>()
            .WithMessage("*Linear*")
            .WithMessage($"*h9k task link-linear {task.Id}*")
            .WithMessage($"*h9k task publish {task.Id} --no-existing-item*")
            .WithMessage($"*h9k task publish {task.Id} --untracked*");
    }

    [Fact]
    public void Publish_under_a_linear_backlog_policy_records_the_attestation_that_will_create_an_issue()
    {
        TaskPublished published = TaskDecider.Publish(
            DraftTask(), TaskDependencyGraph.Empty, Now, Owner, BacklogPolicy.Linear, noExistingItemAttested: true);

        published.NoExistingItemAttested.Should().BeTrue();
        published.UntrackedAttested.Should().BeFalse();
    }

    [Fact]
    public void Publish_under_a_linear_backlog_policy_records_untracked_as_it_does_for_jira_and_github()
    {
        TaskPublished published = TaskDecider.Publish(
            DraftTask(), TaskDependencyGraph.Empty, Now, Owner, BacklogPolicy.Linear, untracked: true);

        published.UntrackedAttested.Should().BeTrue();
        published.NoExistingItemAttested.Should().BeFalse();
    }

    [Fact]
    public void Publish_under_a_linear_backlog_policy_asks_nothing_of_a_task_that_already_carries_an_issue()
    {
        TaskAggregate task = DraftTask();
        task.Apply(TaskDecider.LinkWorkItem(
            task, new ExternalReference(WorkItemProvider.Linear, "ENG-12"), "Existing", "Backlog", Now, Now, Owner));

        TaskPublished published = TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, Now, Owner, BacklogPolicy.Linear, noExistingItemAttested: true);

        published.NoExistingItemAttested.Should().BeFalse("nothing is created for a task that is already linked, so nothing is attested");
    }

    /// <summary>
    /// Backlog: a task can be published deliberately untracked under a tracking backlog policy.
    /// The third way forward the refusal above names — --untracked skips creating or linking any
    /// external item, and records who chose it and when as the attestation on the stream.
    /// </summary>
    [Fact]
    public void Publish_records_the_untracked_attestation_and_proceeds()
    {
        TaskAggregate task = DraftTask();

        TaskPublished published = TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, Now, Owner, BacklogPolicy.GitHubIssues,
            untracked: true);

        published.UntrackedAttested.Should().BeTrue();
        published.NoExistingItemAttested.Should().BeFalse();
        published.PublishedAt.Should().Be(Now, "the attestation's own when is the publish's when");
        published.PublishedByOwnerId.Should().Be(Owner, "the attestation's own who is the publisher");

        task.Apply(published);
        task.State.Should().Be(TaskState.Published);
    }

    [Fact]
    public void Publish_records_pre_approval_when_asked_and_defaults_off_when_not()
    {
        TaskAggregate preApprovedTask = DraftTask();
        TaskPublished published = TaskDecider.Publish(
            preApprovedTask, TaskDependencyGraph.Empty, Now, Owner, preApproval: PreApprovalMode.On);
        published.PreApproved.Should().BeTrue();
        published.EffectivePreApproval.Should().Be(PreApprovalMode.On);
        preApprovedTask.Apply(published);
        preApprovedTask.PreApproval.Should().Be(PreApprovalMode.On);

        TaskAggregate unflagged = DraftTask();
        TaskPublished ordinaryPublish = TaskDecider.Publish(unflagged, TaskDependencyGraph.Empty, Now, Owner);
        ordinaryPublish.PreApproved.Should().BeFalse("an unflagged task's behaviour is entirely unchanged");
        ordinaryPublish.EffectivePreApproval.Should().Be(PreApprovalMode.Off);
    }

    /// <summary>
    /// The third value (task: the people a pull request is waiting on are named, and pre-approval
    /// gains a mode that waits for human review). The legacy boolean rides along as
    /// <c>mode == On</c>, so after-human-review records it FALSE: the only reader of that boolean
    /// is a build older than the mode, which cannot carry out the human-review gate at all, and
    /// telling it the task is plainly pre-approved would invite its own closeout to merge straight
    /// past the gate the owner asked for (independent pre-PR review, cycle 1, adversarial lens).
    /// Losing the pre-approval on such a build hands the merge back to the owner, which is the safe
    /// direction; this build itself never reads the boolean when the mode is recorded.
    /// </summary>
    [Fact]
    public void Publish_records_after_human_review_and_withholds_the_legacy_flag()
    {
        TaskAggregate task = DraftTask();

        TaskPublished published = TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, Now, Owner, preApproval: PreApprovalMode.AfterHumanReview);

        published.EffectivePreApproval.Should().Be(PreApprovalMode.AfterHumanReview);
        published.PreApproved.Should().BeFalse(
            "the legacy boolean is mode == On — a build that cannot honour the human-review gate must "
            + "not read this task as one it may merge itself");
        task.Apply(published);
        task.PreApproval.WaitsForHumanReview.Should().BeTrue();
        task.PreApproval.MergesAutomatically.Should().BeTrue(
            "this build reads the recorded mode, never the legacy boolean beside it");
    }

    /// <summary>
    /// The same withholding on the after-publish door, so the two cannot drift: a stream where the
    /// owner set after-human-review carries the mode and a false boolean, whichever event recorded
    /// it.
    /// </summary>
    [Fact]
    public void SetPreApproved_records_after_human_review_and_withholds_the_legacy_flag()
    {
        TaskAggregate task = ClaimedTask();

        TaskPreApprovedSet set = TaskDecider.SetPreApproved(
            task, PreApprovalMode.AfterHumanReview, Now, Owner, taskClosedOut: false);

        set.EffectivePreApproval.Should().Be(PreApprovalMode.AfterHumanReview);
        set.PreApproved.Should().BeFalse("the same mapping the publish door records");
        task.Apply(set);
        task.PreApproval.WaitsForHumanReview.Should().BeTrue();
    }

    /// <summary>
    /// The whole point of keeping the boolean: a stream written before the mode existed carries
    /// only that, and both readers resolve it rather than reading the absent mode as off — which
    /// would silently disarm every pre-approved task in an existing database.
    /// </summary>
    [Fact]
    public void An_event_recorded_before_the_mode_existed_resolves_from_its_legacy_flag()
    {
        TaskPublished legacyPreApproved = new(DomainId.New(), Now, Owner, PreApproved: true);
        TaskPublished legacyUnflagged = new(DomainId.New(), Now, Owner);
        TaskPreApprovedSet legacySet = new(DomainId.New(), PreApproved: true, Now, Owner);

        legacyPreApproved.EffectivePreApproval.Should().Be(PreApprovalMode.On);
        legacyUnflagged.EffectivePreApproval.Should().Be(PreApprovalMode.Off);
        legacySet.EffectivePreApproval.Should().Be(PreApprovalMode.On);
    }

    [Fact]
    public void An_unrecognized_pre_approval_mode_is_refused_with_the_vocabulary_quoted()
    {
        TaskAggregate draft = DraftTask();
        Action publish = () => TaskDecider.Publish(
            draft, TaskDependencyGraph.Empty, Now, Owner, preApproval: "sometimes");

        publish.Should().Throw<DomainValidationException>().WithMessage("*after-human-review*");

        TaskAggregate claimed = ClaimedTask();
        Action set = () => TaskDecider.SetPreApproved(claimed, "sometimes", Now, Owner, taskClosedOut: false);

        set.Should().Throw<DomainValidationException>().WithMessage("*after-human-review*");
    }

    /// <summary>
    /// The emergency path (task: ... and pre-approval gains a mode that waits for human review):
    /// after-human-review to on is an ordinary set, so the next closeout sweep merges on GitHub's
    /// own gates alone with no reviewer wait left to clear.
    /// </summary>
    [Fact]
    public void SetPreApproved_flips_after_human_review_to_on_as_the_emergency_path()
    {
        TaskAggregate task = ClaimedTask();
        task.Apply(TaskDecider.SetPreApproved(task, PreApprovalMode.AfterHumanReview, Now, Owner, taskClosedOut: false));
        task.PreApproval.WaitsForHumanReview.Should().BeTrue();

        task.Apply(TaskDecider.SetPreApproved(task, PreApprovalMode.On, Now, Owner, taskClosedOut: false));

        task.PreApproval.Should().Be(PreApprovalMode.On);
        task.PreApproval.WaitsForHumanReview.Should().BeFalse("nothing is left waiting for a reviewer");
        task.PreApproval.MergesAutomatically.Should().BeTrue();
    }

    [Fact]
    public void SetPreApproved_applies_while_the_tasks_run_is_live_unlike_revise()
    {
        TaskAggregate task = ClaimedTask();

        TaskPreApprovedSet set = TaskDecider.SetPreApproved(task, PreApprovalMode.On, Now, Owner, taskClosedOut: false);
        task.Apply(set);

        task.PreApproval.MergesAutomatically.Should().BeTrue(
            "pre-approval is settable on any live non-terminal task, without the edit dance a "
            + "readiness-contract change would otherwise need");
    }

    [Fact]
    public void SetPreApproved_withdraws_pre_approval_when_flipped_back_off()
    {
        TaskAggregate task = ClaimedTask();
        task.Apply(TaskDecider.SetPreApproved(task, PreApprovalMode.On, Now, Owner, taskClosedOut: false));

        task.Apply(TaskDecider.SetPreApproved(task, PreApprovalMode.Off, Now, Owner, taskClosedOut: false));

        task.PreApproval.MergesAutomatically.Should().BeFalse();
    }

    /// <summary>
    /// TaskState.Done is also the entire window a task's pull request is open and CloseoutEngine
    /// is watching it (rendered as Delivered) — exactly the live window this flag governs, so Done
    /// alone must not refuse it (independent pre-PR review, cycle 1, both lenses: the previous
    /// guard refused every Done task unconditionally and made the flag unreachable for the one
    /// window it matters).
    /// </summary>
    [Fact]
    public void SetPreApproved_applies_to_a_done_task_whose_pull_request_is_still_open()
    {
        TaskAggregate task = DoneTask("https://github.com/acme/widgets/pull/9");

        TaskPreApprovedSet set = TaskDecider.SetPreApproved(task, PreApprovalMode.On, Now, Owner, taskClosedOut: false);
        task.Apply(set);

        task.PreApproval.MergesAutomatically.Should().BeTrue(
            "the pull request is still open and closeout is still watching it — this is the live "
            + "window the flag exists to govern");
    }

    [Fact]
    public void SetPreApproved_refuses_a_task_whose_pull_request_has_already_merged()
    {
        TaskAggregate task = DoneTask("https://github.com/acme/widgets/pull/9");

        Action act = () => TaskDecider.SetPreApproved(task, PreApprovalMode.On, Now, Owner, taskClosedOut: true);

        act.Should().Throw<DomainConflictException>().WithMessage("*merged*",
            "closeout already observed the merge — there is no future pull request left to govern");
    }

    [Fact]
    public void SetPreApproved_refuses_an_abandoned_task()
    {
        TaskAggregate task = ClaimedTask();
        task.Apply(TaskDecider.Abandon(task, "no longer needed", Now, Owner));

        Action act = () => TaskDecider.SetPreApproved(task, PreApprovalMode.On, Now, Owner, taskClosedOut: false);

        act.Should().Throw<DomainConflictException>().WithMessage("*Abandoned*");
    }

    /// <summary>
    /// A draft was once refused here, because Publish recorded TaskPublished's pre-approval
    /// unconditionally and would have clobbered a value set on a still-Draft task back to off.
    /// Publish now carries a standing grant forward instead, so the refusal's only reason is gone
    /// and the grant survives — which is what lets a task adopted from another install's record
    /// carry the adopting install's own answer across from Draft (task: a published task's GitHub
    /// issue carries the whole task record).
    /// </summary>
    [Fact]
    public void A_drafts_pre_approval_survives_an_ordinary_publish_that_omits_the_flag()
    {
        TaskAggregate task = DraftTask();

        task.Apply(TaskDecider.SetPreApproved(task, PreApprovalMode.On, Now, Owner, taskClosedOut: false));
        TaskPublished published = TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, Now, Owner);

        published.EffectivePreApproval.Should().Be(PreApprovalMode.On,
            "publish passed no mode at all, and a publish that says nothing about pre-approval leaves "
            + "a standing grant alone — h9k task set-pre-approved is the explicit change");
        published.PreApproved.Should().BeTrue("the legacy boolean carries forward with it");
    }

    /// <summary>
    /// The other half of the rule above: passing nothing carries a grant forward, but saying "off"
    /// out loud is a choice publish honours. The three-valued vocabulary can express that; the
    /// boolean it replaced could not tell it apart from omitting the flag, which is the whole
    /// reason the carry-forward keys on null rather than on falseness.
    /// </summary>
    [Fact]
    public void Publish_honours_an_explicit_off_over_a_standing_grant()
    {
        TaskAggregate task = DraftTask();
        task.Apply(TaskDecider.SetPreApproved(task, PreApprovalMode.On, Now, Owner, taskClosedOut: false));

        TaskPublished published = TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, Now, Owner, preApproval: PreApprovalMode.Off);

        published.EffectivePreApproval.Should().Be(PreApprovalMode.Off);
    }

    /// <summary>
    /// Creation is the third door onto pre-approval, and it carries the same three-valued
    /// vocabulary the other two do — the shape adoption needs, since a task adopted from another
    /// install's record arrives as a Draft (task: a published task's GitHub issue carries the whole
    /// task record).
    /// </summary>
    [Fact]
    public void Add_grants_the_pre_approval_mode_it_was_created_with()
    {
        TaskAdded added = TaskDecider.Add(
            DomainId.New(), DomainId.New(), objective: "Adopt the record's own answer",
            acceptanceCriteria: ["it is recorded"], TaskType.Feature,
            agentContext: null, constraints: null, externalReference: null,
            addedAt: Now, addedByOwnerId: DomainId.New(),
            preApproval: PreApprovalMode.AfterHumanReview);

        added.EffectivePreApproval.Should().Be(PreApprovalMode.AfterHumanReview);
        added.PreApproved.Should().BeFalse(
            "the legacy boolean is mode == On, so a build that predates the mode reads "
            + "after-human-review as not pre-approved rather than as a merge it may perform");
    }

    [Fact]
    public void Add_refuses_a_pre_approval_mode_outside_the_vocabulary()
    {
        Action act = () => TaskDecider.Add(
            DomainId.New(), DomainId.New(), objective: "Ask for a mode nobody defined",
            acceptanceCriteria: ["it is refused"], TaskType.Feature,
            agentContext: null, constraints: null, externalReference: null,
            addedAt: Now, addedByOwnerId: DomainId.New(), preApproval: "eventually");

        act.Should().Throw<DomainValidationException>().WithMessage("*after-human-review*");
    }

    [Fact]
    public void Publish_refuses_untracked_combined_with_no_existing_item_as_contradictory()
    {
        TaskAggregate task = DraftTask();

        Action act = () => TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, Now, Owner, BacklogPolicy.Jira,
            noExistingItemAttested: true, untracked: true);

        act.Should().Throw<DomainValidationException>()
            .WithMessage("*--untracked*")
            .WithMessage("*--no-existing-item*");
    }

    [Fact]
    public void Publish_refuses_untracked_under_backlog_policy_none_as_meaningless()
    {
        TaskAggregate task = DraftTask();

        Action act = () => TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, Now, Owner, BacklogPolicy.None, untracked: true);

        act.Should().Throw<DomainValidationException>()
            .WithMessage("*policy none*")
            .WithMessage($"*h9k task publish {task.Id}*");
    }

    /// <summary>
    /// The same "reads as no tracking" convention <see cref="Publish_under_an_unrecognized_backlog_policy_never_asks_for_an_attestation"/>
    /// pins for a defensively-passed --no-existing-item must also apply to --untracked, which
    /// asserts a deliberate choice rather than clamping quietly — refusing it here is what keeps
    /// the two flags symmetric under both policy none and an unrecognized policy alike.
    /// </summary>
    [Fact]
    public void Publish_refuses_untracked_under_an_unrecognized_backlog_policy_as_meaningless_too()
    {
        TaskAggregate task = DraftTask();
        BacklogPolicy unrecognized = "SomeFutureTracker";

        Action act = () => TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, Now, Owner, unrecognized, untracked: true);

        act.Should().Throw<DomainValidationException>()
            .WithMessage($"*h9k task publish {task.Id}*");
    }

    [Fact]
    public void Publish_never_records_an_untracked_attestation_the_gate_did_not_ask_for()
    {
        TaskAggregate task = new();
        task.Apply(TaskDecider.Add(
            DomainId.New(), DomainId.New(), "Add rate limiting to auth endpoints",
            ["429 returned past the limit"], TaskType.Feature,
            agentContext: null, constraints: null,
            externalReference: new ExternalReference(WorkItemProvider.GitHub, "Hallmanac/hall9k#42"),
            addedAt: Now, addedByOwnerId: Owner));

        TaskPublished published = TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, Now, Owner, BacklogPolicy.GitHubIssues, untracked: true);

        published.UntrackedAttested.Should().BeFalse(
            "a task that already carries a reference is never asked, so the flag is not recorded");
    }

    [Fact]
    public void Publish_records_the_no_existing_item_attestation_and_proceeds()
    {
        TaskAggregate task = DraftTask();

        TaskPublished published = TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, Now, Owner, BacklogPolicy.GitHubIssues,
            noExistingItemAttested: true);

        published.NoExistingItemAttested.Should().BeTrue();
        published.PublishedAt.Should().Be(Now, "the attestation's own when is the publish's when");
        published.PublishedByOwnerId.Should().Be(Owner, "the attestation's own who is the publisher");

        task.Apply(published);
        task.State.Should().Be(TaskState.Published);
    }

    [Fact]
    public void Publish_under_backlog_policy_none_never_asks_for_an_attestation()
    {
        TaskAggregate task = DraftTask();

        TaskPublished published = TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, Now, Owner, BacklogPolicy.None);

        published.NoExistingItemAttested.Should().BeFalse();
    }

    [Fact]
    public void Publish_of_an_already_linked_draft_needs_no_attestation()
    {
        TaskAggregate task = new();
        task.Apply(TaskDecider.Add(
            DomainId.New(), DomainId.New(), "Add rate limiting to auth endpoints",
            ["429 returned past the limit"], TaskType.Feature,
            agentContext: null, constraints: null,
            externalReference: new ExternalReference(WorkItemProvider.GitHub, "Hallmanac/hall9k#42"),
            addedAt: Now, addedByOwnerId: Owner));

        TaskPublished published = TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, Now, Owner, BacklogPolicy.GitHubIssues);

        published.NoExistingItemAttested.Should().BeFalse("a task that already carries a reference is never asked");
    }

    /// <summary>
    /// A draft with a publication already pending (h9k task push-to-jira, run while still a
    /// Draft) is already a session away from a card for this task — TrackInBacklogAsync already
    /// recognises and skips this exact state, so the gate must not refuse it too, and must not
    /// record an attestation it never asked for.
    /// </summary>
    [Fact]
    public void Publish_of_a_draft_with_a_pending_publication_needs_no_attestation()
    {
        TaskAggregate task = DraftTask();
        task.Apply(TaskDecider.RequestWorkItemPublication(
            task, WorkItemProvider.Jira, JiraProjectKey.Parse("PROJ"), Now, Owner));

        TaskPublished published = TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, Now, Owner, BacklogPolicy.Jira);

        published.NoExistingItemAttested.Should().BeFalse(
            "a publication already pending is never asked, the same as an already-linked task");
    }

    /// <summary>
    /// A publication already pending still runs to completion regardless of what publish does
    /// here, so clamping --untracked the way an already-linked task's flag clamps would let that
    /// in-flight session defeat the operator's choice without a word. Refused instead, with the
    /// same "teach rather than swallow" reasoning as the policy-none refusal above.
    /// </summary>
    [Fact]
    public void Publish_refuses_untracked_on_a_draft_with_a_pending_publication()
    {
        TaskAggregate task = DraftTask();
        task.Apply(TaskDecider.RequestWorkItemPublication(
            task, WorkItemProvider.Jira, JiraProjectKey.Parse("PROJ"), Now, Owner));

        Action act = () => TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, Now, Owner, BacklogPolicy.Jira, untracked: true);

        act.Should().Throw<DomainBusinessRuleException>()
            .WithMessage("*jira*")
            .WithMessage("*publication request outstanding*")
            .WithMessage($"*h9k task publish {task.Id}*");
    }

    [Fact]
    public void Publish_never_records_an_attestation_the_gate_did_not_ask_for()
    {
        TaskAggregate task = DraftTask();

        TaskPublished published = TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, Now, Owner, BacklogPolicy.None,
            noExistingItemAttested: true);

        published.NoExistingItemAttested.Should().BeFalse(
            "policy none never asked for the attestation, so a defensively-passed flag is not recorded");
    }

    /// <summary>
    /// The gate checks explicitly for Jira or GitHubIssues, the same convention
    /// TrackInBacklogAsync's own dispatch already uses, rather than "anything but None" — a
    /// persisted policy value the closed set no longer recognizes reads as "no tracking" there,
    /// and the dedup gate must read it identically rather than refuse to publish over it.
    /// </summary>
    [Fact]
    public void Publish_under_an_unrecognized_backlog_policy_never_asks_for_an_attestation()
    {
        TaskAggregate task = DraftTask();
        BacklogPolicy unrecognized = "SomeFutureTracker";

        TaskPublished published = TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, Now, Owner, unrecognized);

        published.NoExistingItemAttested.Should().BeFalse(
            "an unrecognized policy is not Jira or GitHubIssues, so the gate never fires");
    }

    [Fact]
    public void Claim_increments_generation_and_carries_the_minted_run_id()
    {
        TaskAggregate task = QueuedTask();
        Guid runId = DomainId.New();

        TaskClaimed claimed = TaskDecider.Claim(task, DomainId.New(), Owner, runId, Now);

        claimed.LeaseGeneration.Should().Be(1);
        claimed.RunId.Should().Be(runId);

        task.Apply(claimed);
        task.State.Should().Be(TaskState.Claimed);
        task.CurrentRunId.Should().Be(runId);
        task.RunIds.Should().ContainSingle();
    }

    [Fact]
    public void Claim_of_a_claimed_task_conflicts()
    {
        TaskAggregate task = ClaimedTask();

        Action act = () => TaskDecider.Claim(task, DomainId.New(), Owner, DomainId.New(), Now);

        act.Should().Throw<DomainConflictException>();
    }

    [Fact]
    public void Claim_of_a_cooperative_grant_succeeds_for_the_true_grantee_despite_the_forged_guid()
    {
        // Closes the defect an independent pre-PR review caught on this branch: the daemon's own
        // claim gate (DispatchEngine.IsGrantedToThisOwner, forwarding to
        // TaskDecider.IsGrantedToThisOwner) already admits this task once the recorded fingerprint
        // matches, but this decider's own guard — reached immediately after the gate, behind an
        // already-committed ledger holder write — refused the identical claim before this fix,
        // because it compared the self-declared (forged) Guid alone.
        TaskAggregate task = ClaimedTask();
        Guid requesterNodeId = DomainId.New();
        Guid forgedOwnerId = DomainId.New();
        task.Apply(TaskDecider.RequestTake(task, requesterNodeId, forgedOwnerId, "attacker-true-fingerprint", "Why", Now));
        task.Apply(TaskDecider.GrantTake(task, requesterNodeId, forgedOwnerId, Now));

        Guid trueGranteeOwnerId = DomainId.New();
        TaskClaimed claimed = TaskDecider.Claim(
            task, requesterNodeId, trueGranteeOwnerId, DomainId.New(), Now,
            ownerRootFingerprint: "attacker-true-fingerprint");

        claimed.OwnerId.Should().Be(trueGranteeOwnerId);
    }

    [Fact]
    public void Claim_of_a_cooperative_grant_refuses_the_named_owner_when_the_fingerprint_does_not_match()
    {
        // The other half of the same scenario: the named (forged) owner's own node cannot claim
        // through the Guid alone once a fingerprint is recorded — the fingerprint decides, and this
        // node's own does not match the recorded one.
        TaskAggregate task = ClaimedTask();
        Guid requesterNodeId = DomainId.New();
        Guid forgedOwnerId = DomainId.New();
        task.Apply(TaskDecider.RequestTake(task, requesterNodeId, forgedOwnerId, "attacker-true-fingerprint", "Why", Now));
        task.Apply(TaskDecider.GrantTake(task, requesterNodeId, forgedOwnerId, Now));

        Action act = () => TaskDecider.Claim(
            task, DomainId.New(), forgedOwnerId, DomainId.New(), Now,
            ownerRootFingerprint: "not-the-attackers-fingerprint");

        act.Should().Throw<DomainConflictException>();
    }

    /// <summary>
    /// Idea f72138e1: a task assigned on one node is claimable by every node of the same owner.
    /// <c>h9k task assign</c> on the Mac stamps the Mac's own local <c>OwnerDetails</c> Guid, which
    /// means nothing on Windows — Owner events are OwnerScoped and never replicate — so only the
    /// fingerprint <see cref="TaskAssigned.AssignedOwnerRootFingerprint"/> carries alongside it can
    /// name the same owner on both. Origin incident: 693ffe5d assigned on the Mac at 14:24 EDT
    /// replicated to Windows naming the Mac's own owner id, and Windows's dispatcher never claimed
    /// it despite a free slot for ten minutes.
    /// </summary>
    [Fact]
    public void Claim_of_an_ordinary_assignment_succeeds_for_a_different_node_of_the_same_owner_by_fingerprint()
    {
        TaskAggregate task = PublishedTask();
        Guid macLocalOwnerId = DomainId.New();
        task.Apply(TaskDecider.Assign(
            task, macLocalOwnerId, [], Now, Owner, assignedOwnerRootFingerprint: "owner-x-root-fingerprint"));

        Guid windowsLocalOwnerId = DomainId.New();
        TaskClaimed claimed = TaskDecider.Claim(
            task, DomainId.New(), windowsLocalOwnerId, DomainId.New(), Now,
            ownerRootFingerprint: "owner-x-root-fingerprint");

        claimed.OwnerId.Should().Be(
            windowsLocalOwnerId, "the fingerprint decides once the assignment carries one, not the assigning node's own local Guid");
    }

    /// <summary>
    /// The other half of the same scenario: a genuinely different owner's node — its own local id
    /// coincidentally never matches anyway, but its own root fingerprint never will either — is
    /// refused exactly as it always was.
    /// </summary>
    [Fact]
    public void Claim_of_an_ordinary_assignment_refuses_a_different_owners_node_despite_no_shared_guid_either()
    {
        TaskAggregate task = PublishedTask();
        Guid macLocalOwnerId = DomainId.New();
        task.Apply(TaskDecider.Assign(
            task, macLocalOwnerId, [], Now, Owner, assignedOwnerRootFingerprint: "owner-x-root-fingerprint"));

        Action act = () => TaskDecider.Claim(
            task, DomainId.New(), DomainId.New(), DomainId.New(), Now,
            ownerRootFingerprint: "owner-y-root-fingerprint");

        act.Should().Throw<DomainConflictException>();
    }

    // ── Node placement (idea 202383dc: an owner can place a task on one of their own nodes) ─────

    [Fact]
    public void Assign_with_no_node_named_leaves_the_task_unplaced()
    {
        TaskAggregate task = PublishedTask();

        task.Apply(TaskDecider.Assign(task, Owner, [], Now, Owner));

        task.PlacedOnNodeId.Should().BeNull("an unplaced task behaves exactly as it did before this feature existed");
    }

    [Fact]
    public void Assign_with_a_node_named_pins_the_placement()
    {
        TaskAggregate task = PublishedTask();
        Guid placedNodeId = DomainId.New();

        task.Apply(TaskDecider.Assign(task, Owner, [], Now, Owner, placedOnNodeId: Optional<Guid?>.Of(placedNodeId)));

        task.PlacedOnNodeId.Should().Be(placedNodeId);
    }

    [Fact]
    public void Unassign_clears_an_existing_placement()
    {
        TaskAggregate task = PublishedTask();
        Guid placedNodeId = DomainId.New();
        task.Apply(TaskDecider.Assign(task, Owner, [], Now, Owner, placedOnNodeId: Optional<Guid?>.Of(placedNodeId)));

        task.Apply(TaskDecider.Unassign(task, "reassigning", leaseHeld: false, Now, Owner));

        task.PlacedOnNodeId.Should().BeNull("an unassign clears placement the same way it clears the fingerprint");
    }

    [Fact]
    public void SetPlacement_pins_a_node_on_an_already_queued_task()
    {
        TaskAggregate task = QueuedTask();
        Guid placedNodeId = DomainId.New();

        task.Apply(TaskDecider.SetPlacement(task, placedNodeId, Now, Owner));

        task.PlacedOnNodeId.Should().Be(
            placedNodeId, "TaskDecider.Assign itself cannot run again on a task already Queued — SetPlacement is the door h9k task assign --node uses instead");
    }

    [Fact]
    public void SetPlacement_with_null_clears_an_existing_placement_on_an_already_assigned_task()
    {
        TaskAggregate task = PublishedTask();
        Guid placedNodeId = DomainId.New();
        task.Apply(TaskDecider.Assign(task, Owner, [], Now, Owner, placedOnNodeId: Optional<Guid?>.Of(placedNodeId)));

        task.Apply(TaskDecider.SetPlacement(task, null, Now, Owner));

        task.PlacedOnNodeId.Should().BeNull("present with null is the CLI's own --node-with-nothing-named clear");
    }

    [Fact]
    public void SetPlacement_refuses_a_task_nobody_is_queued_for()
    {
        TaskAggregate task = PublishedTask();

        Action act = () => TaskDecider.SetPlacement(task, DomainId.New(), Now, Owner);

        act.Should().Throw<DomainConflictException>().WithMessage("*not queued*");
    }

    [Fact]
    public void Claim_refuses_a_node_other_than_the_one_the_task_is_placed_on()
    {
        TaskAggregate task = PublishedTask();
        Guid placedNodeId = DomainId.New();
        task.Apply(TaskDecider.Assign(task, Owner, [], Now, Owner, placedOnNodeId: Optional<Guid?>.Of(placedNodeId)));

        Action act = () => TaskDecider.Claim(task, DomainId.New(), Owner, DomainId.New(), Now);

        act.Should().Throw<DomainConflictException>().WithMessage("*placed on node*");
    }

    [Fact]
    public void Claim_succeeds_on_the_node_the_task_is_placed_on()
    {
        TaskAggregate task = PublishedTask();
        Guid placedNodeId = DomainId.New();
        task.Apply(TaskDecider.Assign(task, Owner, [], Now, Owner, placedOnNodeId: Optional<Guid?>.Of(placedNodeId)));

        TaskClaimed claimed = TaskDecider.Claim(task, placedNodeId, Owner, DomainId.New(), Now);

        claimed.NodeId.Should().Be(placedNodeId);
    }

    [Fact]
    public void A_forced_takeover_rewrites_the_placement_to_the_new_holders_own_node()
    {
        // The placed node itself is what went dark and is being taken over from — the origin
        // incident's own resolution shape: a task placed and claimed on one node, forced away to
        // another once the placed node stopped answering.
        TaskAggregate task = PublishedTask();
        Guid staleNodeId = DomainId.New();
        task.Apply(TaskDecider.Assign(task, Owner, [], Now, Owner, placedOnNodeId: Optional<Guid?>.Of(staleNodeId)));
        task.Apply(TaskDecider.Claim(task, staleNodeId, Owner, DomainId.New(), Now));
        Guid newHolderNodeId = DomainId.New();
        Guid newHolderOwnerId = DomainId.New();

        task.Apply(TaskDecider.TakeOver(
            task, newHolderNodeId, newHolderOwnerId, "new-owner-fingerprint", "Absent for six hours.", newHolderOwnerId, Now));

        task.PlacedOnNodeId.Should().Be(
            newHolderNodeId, "the takeover itself names the new node, so the old node stands down without a second h9k task assign --node");
    }

    [Fact]
    public void A_cooperative_grant_rewrites_the_placement_to_the_requesters_own_node()
    {
        TaskAggregate task = PublishedTask();
        Guid staleNodeId = DomainId.New();
        task.Apply(TaskDecider.Assign(task, Owner, [], Now, Owner, placedOnNodeId: Optional<Guid?>.Of(staleNodeId)));
        task.Apply(TaskDecider.Claim(task, staleNodeId, Owner, DomainId.New(), Now));
        Guid requesterNodeId = DomainId.New();
        Guid requesterOwnerId = DomainId.New();
        task.Apply(TaskDecider.RequestTake(task, requesterNodeId, requesterOwnerId, "requester-fingerprint", "Why", Now));

        task.Apply(TaskDecider.GrantTake(task, requesterNodeId, requesterOwnerId, Now));

        task.PlacedOnNodeId.Should().Be(
            requesterNodeId, "a cooperative grant moves the task to the requester's own node, retiring whatever placement it carried before");
    }

    [Fact]
    public void A_forced_takeover_of_a_never_placed_task_leaves_it_unplaced()
    {
        // Independent pre-PR review, cycle 1, conformance lens: an unconditional rewrite here
        // used to pin even a never-placed task to the taking node, narrowing dispatch it never
        // had before this feature existed — a task nobody placed must keep the automatic
        // cross-node recovery a lease-gone requeue already gave it.
        TaskAggregate task = ClaimedTask();
        Guid newHolderNodeId = DomainId.New();
        Guid newHolderOwnerId = DomainId.New();

        task.Apply(TaskDecider.TakeOver(
            task, newHolderNodeId, newHolderOwnerId, "new-owner-fingerprint", "Absent for six hours.", newHolderOwnerId, Now));

        task.PlacedOnNodeId.Should().BeNull("this task was never placed, so a takeover must not pin it to the taking node");
    }

    [Fact]
    public void A_cooperative_grant_on_a_never_placed_task_leaves_it_unplaced()
    {
        TaskAggregate task = ClaimedTask();
        Guid requesterNodeId = DomainId.New();
        Guid requesterOwnerId = DomainId.New();
        task.Apply(TaskDecider.RequestTake(task, requesterNodeId, requesterOwnerId, "requester-fingerprint", "Why", Now));

        task.Apply(TaskDecider.GrantTake(task, requesterNodeId, requesterOwnerId, Now));

        task.PlacedOnNodeId.Should().BeNull("this task was never placed, so a grant must not pin it to the requester's own node");
    }

    [Fact]
    public void An_ordinary_release_with_no_grantee_never_touches_the_placement()
    {
        TaskAggregate task = PublishedTask();
        Guid placedNodeId = DomainId.New();
        task.Apply(TaskDecider.Assign(task, Owner, [], Now, Owner, placedOnNodeId: Optional<Guid?>.Of(placedNodeId)));
        task.Apply(TaskDecider.Claim(task, placedNodeId, Owner, DomainId.New(), Now));

        task.Apply(TaskDecider.ReleaseHolder(task, Now));

        task.PlacedOnNodeId.Should().Be(placedNodeId, "an ordinary release carries no destination and must not touch placement, the same as it must not reassign or requeue");
    }

    [Fact]
    public void Requeue_after_claim_returns_to_queued_and_a_reclaim_bumps_generation_again()
    {
        TaskAggregate task = ClaimedTask();
        task.Apply(TaskDecider.Requeue(task, RequeueReason.LeaseExpired, Now));
        task.State.Should().Be(TaskState.Queued);

        TaskClaimed second = TaskDecider.Claim(task, DomainId.New(), Owner, DomainId.New(), Now);
        second.LeaseGeneration.Should().Be(2, "every claim increments the fencing token");
    }

    [Fact]
    public void ClaimInteractively_uses_the_empty_guid_sentinel_and_the_same_generation_fence_as_a_node_claim()
    {
        TaskAggregate task = QueuedTask();
        Guid runId = DomainId.New();

        TaskClaimed claimed = TaskDecider.ClaimInteractively(task, Owner, runId, Now);

        claimed.NodeId.Should().Be(Guid.Empty, "h9k task drive holds no node — a human, not a machine");
        claimed.LeaseGeneration.Should().Be(1);
        claimed.RunId.Should().Be(runId);

        task.Apply(claimed);
        task.State.Should().Be(TaskState.Claimed);
        task.IsInteractiveClaim.Should().BeTrue();
        task.ClaimedByNodeId.Should().Be(Guid.Empty);
    }

    /// <summary>
    /// The ledger record's own holder (idea 202383dc, A3b) must survive an interactive reclaim
    /// unrelated to it: a node's own real claim is the only thing that ever writes
    /// <see cref="TaskAggregate.HolderNodeId"/> (<c>DispatchEngine.TryClaimLedgerHolderAsync</c> is
    /// the sole writer), so the sentinel <see cref="Guid.Empty"/> node id an interactive or
    /// deliberate claim's own <see cref="TaskClaimed"/> carries must never overwrite it — a fix
    /// that failed and was retried, then picked up with <c>h9k task drive</c> while the ledger
    /// still names the node that claimed it, would otherwise sever the aggregate from a holder
    /// nothing could ever release again (independent pre-PR review, this branch, conformance and
    /// adversarial lenses).
    /// </summary>
    [Fact]
    public void An_interactive_reclaim_never_overwrites_the_ledger_holder_a_real_node_claim_set()
    {
        Guid nodeA = DomainId.New();
        TaskAggregate task = QueuedTask();
        task.Apply(TaskDecider.Claim(task, nodeA, Owner, DomainId.New(), Now, ownerRootFingerprint: "owner-fingerprint"));
        task.HolderNodeId.Should().Be(nodeA);

        task.Apply(TaskDecider.Fail(task, task.CurrentRunId!.Value, "Follow-up push rejected.", Now));
        task.Apply(TaskDecider.Retry(task, task.CurrentRunId, "task/abc", "Rebuilding.", Now, DomainId.New()));
        task.State.Should().Be(TaskState.Queued);
        task.HolderNodeId.Should().Be(nodeA, "a retry never touches the ledger holder — only Apply(TaskHolderReleased) clears it");

        TaskClaimed interactive = TaskDecider.ClaimInteractively(task, Owner, DomainId.New(), Now);
        task.Apply(interactive);

        task.IsInteractiveClaim.Should().BeTrue("the interactive claim itself commits normally");
        task.HolderNodeId.Should().Be(
            nodeA, "the interactive claim's own Guid.Empty sentinel must never overwrite the ledger's real holder");
    }

    /// <summary>
    /// Task: interactive mode becomes a recorded property of the task, design ruling R2 — every
    /// h9k task drive claim is the human's own hands-on-the-wheel act, so ClaimInteractively always
    /// turns TaskAggregate.InteractiveModeEnabled on, with no parameter to opt out.
    /// </summary>
    [Fact]
    public void ClaimInteractively_always_enables_interactive_mode()
    {
        TaskAggregate task = QueuedTask();

        TaskClaimed claimed = TaskDecider.ClaimInteractively(task, Owner, DomainId.New(), Now);

        claimed.InteractiveMode.Should().BeTrue();
        task.Apply(claimed);
        task.InteractiveModeEnabled.Should().BeTrue();
    }

    [Fact]
    public void ClaimInteractively_of_a_task_assigned_to_a_different_owner_conflicts()
    {
        TaskAggregate task = QueuedTask();

        Action act = () => TaskDecider.ClaimInteractively(task, DomainId.New(), DomainId.New(), Now);

        act.Should().Throw<DomainConflictException>().WithMessage("*own owner*");
    }

    [Fact]
    public void ClaimInteractively_of_a_non_queued_task_conflicts()
    {
        TaskAggregate task = ClaimedTask();

        Action act = () => TaskDecider.ClaimInteractively(task, Owner, DomainId.New(), Now);

        act.Should().Throw<DomainConflictException>();
    }

    [Fact]
    public void ClaimDeliberately_of_a_queued_task_uses_the_empty_guid_sentinel_and_records_no_override()
    {
        TaskAggregate task = QueuedTask();
        Guid runId = DomainId.New();

        TaskClaimed claimed = TaskDecider.ClaimDeliberately(
            task, Owner, runId, Now, dependencyOverrideAcknowledged: false);

        claimed.NodeId.Should().Be(Guid.Empty, "h9k task start holds no node — a human, not a machine");
        claimed.LeaseGeneration.Should().Be(1);
        claimed.RunId.Should().Be(runId);
        claimed.DependencyOverrideAcknowledged.Should().BeFalse();

        task.Apply(claimed);
        task.State.Should().Be(TaskState.Claimed);
        task.IsInteractiveClaim.Should().BeTrue("the same ceiling-exempt sentinel an operator's own claim uses");
        task.InteractiveModeEnabled.Should().BeFalse(
            "interactiveMode defaults false — AutoPrReviewEngine's own automated claim on this method never asked for it");
    }

    /// <summary>
    /// Unlike ClaimInteractively, ClaimDeliberately has two callers with opposite answers to "is
    /// this the human's own act": h9k task start (interactiveMode: true) and AutoPrReviewEngine's
    /// automated "now"-speed claim (the default, false). Both remain the sentinel Guid.Empty
    /// ceiling-exempt claim either way — only InteractiveModeEnabled differs.
    /// </summary>
    [Fact]
    public void ClaimDeliberately_enables_interactive_mode_only_when_the_caller_asks_for_it()
    {
        TaskAggregate task = QueuedTask();

        TaskClaimed claimed = TaskDecider.ClaimDeliberately(
            task, Owner, DomainId.New(), Now, dependencyOverrideAcknowledged: false, interactiveMode: true);

        claimed.InteractiveMode.Should().BeTrue();
        task.Apply(claimed);
        task.InteractiveModeEnabled.Should().BeTrue();
    }

    [Fact]
    public void ClaimDeliberately_of_a_different_owners_queued_task_conflicts()
    {
        TaskAggregate task = QueuedTask();

        Action act = () => TaskDecider.ClaimDeliberately(
            task, DomainId.New(), DomainId.New(), Now, dependencyOverrideAcknowledged: false);

        act.Should().Throw<DomainConflictException>().WithMessage("*own owner*");
    }

    [Fact]
    public void ClaimDeliberately_of_an_already_claimed_task_conflicts()
    {
        TaskAggregate task = ClaimedTask();

        Action act = () => TaskDecider.ClaimDeliberately(
            task, Owner, DomainId.New(), Now, dependencyOverrideAcknowledged: false);

        act.Should().Throw<DomainConflictException>().WithMessage("*not Queued*");
    }

    /// <summary>
    /// <see cref="TaskDecider.ClaimInteractively"/> shares this same Blocked-entry shape (task
    /// 0ac72cb8-h9k): a Blocked task claims here too, but only with the acknowledgment — the
    /// defensive floor beneath h9k task start's own warn-then-ask flow, which is what actually
    /// decides whether to pass true (task 8a56af78-h9k).
    /// </summary>
    [Fact]
    public void ClaimDeliberately_of_a_blocked_task_without_acknowledgment_conflicts()
    {
        TaskAggregate task = BlockedTask();

        Action act = () => TaskDecider.ClaimDeliberately(
            task, Owner, DomainId.New(), Now, dependencyOverrideAcknowledged: false);

        act.Should().Throw<DomainConflictException>()
            .WithMessage("*Blocked*")
            .Where(exception => exception.Message.Contains("--acknowledge-unmet-dependencies"));
    }

    [Fact]
    public void ClaimDeliberately_of_a_blocked_task_with_acknowledgment_claims_and_records_it()
    {
        TaskAggregate task = BlockedTask();
        Guid runId = DomainId.New();

        TaskClaimed claimed = TaskDecider.ClaimDeliberately(
            task, Owner, runId, Now, dependencyOverrideAcknowledged: true);

        claimed.NodeId.Should().Be(Guid.Empty);
        claimed.DependencyOverrideAcknowledged.Should().BeTrue();
        claimed.DependencyOverrideCarriedForward.Should().BeFalse("a fresh acknowledgment was given, not carried forward from an earlier claim");

        task.Apply(claimed);
        task.State.Should().Be(TaskState.Claimed);
    }

    /// <summary>
    /// h9k task start shares h9k task drive's own carry-forward shape (task 0ac72cb8-h9k): closing
    /// the gap task 8a56af78-h9k deliberately left open by naming, in the caller's own advice,
    /// h9k task drive as the lever that carries an acknowledgment forward — that reasoning was about
    /// re-entering a live claim, which this decider still never does, not about a fresh claim on an
    /// already-Blocked task honoring a recorded acknowledgment.
    /// </summary>
    [Fact]
    public void ClaimDeliberately_of_a_blocked_task_records_a_carried_forward_acknowledgment()
    {
        TaskAggregate task = BlockedTask();
        Guid runId = DomainId.New();

        TaskClaimed claimed = TaskDecider.ClaimDeliberately(
            task, Owner, runId, Now, dependencyOverrideAcknowledged: true, dependencyOverrideCarriedForward: true);

        claimed.DependencyOverrideAcknowledged.Should().BeTrue();
        claimed.DependencyOverrideCarriedForward.Should().BeTrue();
    }

    /// <summary>
    /// DependencyOverrideCarriedForward is never true without DependencyOverrideAcknowledged also
    /// being true (TaskClaimed's own doc comment) — CarriedForward ⇒ Acknowledged is an invariant
    /// this decider enforces, not a promise left to the caller.
    /// </summary>
    [Fact]
    public void ClaimDeliberately_never_records_carried_forward_without_acknowledgment()
    {
        TaskAggregate task = QueuedTask();
        Guid runId = DomainId.New();

        TaskClaimed claimed = TaskDecider.ClaimDeliberately(
            task, Owner, runId, Now, dependencyOverrideAcknowledged: false, dependencyOverrideCarriedForward: true);

        claimed.DependencyOverrideAcknowledged.Should().BeFalse();
        claimed.DependencyOverrideCarriedForward.Should().BeFalse();
    }

    /// <summary>
    /// Claim never clears UnmetDependencies — only Assign does — so a deliberately-claimed
    /// Blocked task (h9k task start --acknowledge-unmet-dependencies) still carries its open
    /// blocker on record while Claimed. Giving that claim back must not resurface it as Queued:
    /// TaskDecider.Claim's own doc states Queued is only reachable with every dependency closed
    /// out, and DispatchEngine's queue query never re-checks dependencies itself (independent
    /// pre-PR review, cycle 1, both lenses).
    /// </summary>
    [Fact]
    public void Requeue_of_a_deliberately_claimed_blocked_task_returns_to_blocked_not_queued()
    {
        TaskAggregate task = DeliberatelyClaimedBlockedTask(out Guid blockerId);

        task.Apply(TaskDecider.Requeue(task, RequeueReason.HumanRequested, Now));

        task.State.Should().Be(TaskState.Blocked, "the open dependency is still on record unmet");
        task.UnmetDependencies.Should().ContainSingle().Which.Should().Be(blockerId);
    }

    /// <summary>
    /// Task: interactive mode becomes a recorded property of the task, design ruling R9 —
    /// handback is the one explicit human act that clears interactive mode: the task goes back to
    /// the machine, headless from here.
    /// </summary>
    [Fact]
    public void HandBack_clears_interactive_mode()
    {
        TaskAggregate task = QueuedTask();
        Guid runId = DomainId.New();
        task.Apply(TaskDecider.ClaimInteractively(task, Owner, runId, Now));
        task.InteractiveModeEnabled.Should().BeTrue();

        task.Apply(TaskDecider.HandBack(task, runId, "task/x", null, Now, Owner));

        task.InteractiveModeEnabled.Should().BeFalse();
    }

    /// <summary>
    /// The generic decider method underlies both a node's lease expiring (DispatchEngine,
    /// RequeueReason.LeaseExpired, no caller-supplied clearInteractiveMode) and, before design
    /// ruling R6 was amended, h9k task release itself: its own default must stay false, since a
    /// node's lease expiring is not a human decision about interactive mode and must never turn
    /// the flag off out from under the human who turned it on.
    /// </summary>
    [Fact]
    public void Requeue_does_not_clear_interactive_mode_by_default()
    {
        TaskAggregate task = QueuedTask();
        Guid runId = DomainId.New();
        task.Apply(TaskDecider.ClaimInteractively(task, Owner, runId, Now));

        task.Apply(TaskDecider.Requeue(task, RequeueReason.LeaseExpired, Now));

        task.InteractiveModeEnabled.Should().BeTrue();
    }

    /// <summary>
    /// Design ruling R6, amended 2026-09-05: releasing an interactive claim is itself the human's
    /// explicit act of returning the task to the machine, so by default it is a second exit door
    /// alongside handback — headless dispatch must not gate every phase boundary for a human who
    /// walked away.
    /// </summary>
    [Fact]
    public void ReleaseInteractiveClaim_clears_interactive_mode_by_default()
    {
        TaskAggregate task = QueuedTask();
        Guid runId = DomainId.New();
        task.Apply(TaskDecider.ClaimInteractively(task, Owner, runId, Now));

        task.Apply(TaskDecider.ReleaseInteractiveClaim(task, Now));

        task.InteractiveModeEnabled.Should().BeFalse();
    }

    /// <summary>
    /// --keep-interactive is the stated exception to R6's default: the operator who wants a
    /// headless run that still parks at each boundary asks for it explicitly.
    /// </summary>
    [Fact]
    public void ReleaseInteractiveClaim_with_keepInteractive_preserves_interactive_mode()
    {
        TaskAggregate task = QueuedTask();
        Guid runId = DomainId.New();
        task.Apply(TaskDecider.ClaimInteractively(task, Owner, runId, Now));

        task.Apply(TaskDecider.ReleaseInteractiveClaim(task, Now, keepInteractive: true));

        task.InteractiveModeEnabled.Should().BeTrue();
    }

    /// <summary>
    /// The fallback lever for the gap independent pre-PR review, cycle 1 of this task's own
    /// review-fix pass found in h9k task start: once a run leaves Dispatched/Running — a headless
    /// follow-up dispatched under a real node claim while the flag is still on, or the task has
    /// already reached Done with its pull request open — neither <c>HandBack</c> nor
    /// <c>ReleaseInteractiveClaim</c> has an active interactive claim left to act on. Exercised
    /// here on a task claimed by a plain node (never interactive at all), the sharpest version of
    /// that gap: <c>IsInteractiveClaim</c> is false throughout, so this is the only lever that
    /// still reaches the flag.
    /// </summary>
    [Fact]
    public void Revise_with_clearInteractiveMode_clears_the_flag_with_no_active_interactive_claim_required()
    {
        TaskAggregate task = QueuedTask();
        task.Apply(TaskDecider.ClaimInteractively(task, Owner, DomainId.New(), Now));
        task.Apply(TaskDecider.Requeue(task, RequeueReason.LeaseExpired, Now));
        task.InteractiveModeEnabled.Should().BeTrue("a lease expiring must never clear the flag out from under the human who set it");
        task.Apply(TaskDecider.Claim(task, DomainId.New(), Owner, DomainId.New(), Now));
        task.IsInteractiveClaim.Should().BeFalse("a plain node claim — no active interactive claim left for HandBack or ReleaseInteractiveClaim to act on");

        TaskRevised revised = TaskDecider.Revise(
            task, Optional<string>.None, Optional<IReadOnlyList<string>>.None, Optional<string>.None,
            Optional<IReadOnlyList<Guid>>.None, Optional<TaskType>.None, Optional<AgentModel>.None, Now, Owner,
            epicId: Optional<Guid?>.None, clearInteractiveMode: true);
        task.Apply(revised);

        task.InteractiveModeEnabled.Should().BeFalse();
    }

    /// <summary>Nothing to clear, nothing recorded false-positive: a plain revision leaves the flag alone.</summary>
    [Fact]
    public void Revise_without_clearInteractiveMode_leaves_the_flag_alone()
    {
        TaskAggregate task = QueuedTask();
        task.Apply(TaskDecider.ClaimInteractively(task, Owner, DomainId.New(), Now));
        task.Apply(TaskDecider.Requeue(task, RequeueReason.LeaseExpired, Now));

        TaskRevised revised = TaskDecider.Revise(
            task, Optional<string>.None, Optional<IReadOnlyList<string>>.None, Optional<string>.None,
            Optional<IReadOnlyList<Guid>>.None, Optional<TaskType>.None, Optional<AgentModel>.None, Now, Owner,
            epicId: Optional<Guid?>.None, queuePriority: Optional<bool>.Of(true));
        task.Apply(revised);

        task.InteractiveModeEnabled.Should().BeTrue();
    }

    /// <summary>Same invariant as the requeue case above, reached through h9k task handback instead.</summary>
    [Fact]
    public void HandBack_of_a_deliberately_claimed_blocked_task_returns_to_blocked_not_queued()
    {
        TaskAggregate task = DeliberatelyClaimedBlockedTask(out Guid blockerId);

        task.Apply(TaskDecider.HandBack(task, task.CurrentRunId!.Value, "task/x", null, Now, Owner));

        task.State.Should().Be(TaskState.Blocked, "the open dependency is still on record unmet");
        task.UnmetDependencies.Should().ContainSingle().Which.Should().Be(blockerId);
    }

    /// <summary>
    /// The carried-forward acknowledgment (task 45136b29, idea fcaded0b's R7 ruling) is what lets
    /// h9k task handback --now reclaim a Blocked task without asking again: the still-open
    /// blocker acknowledged at the original deliberate claim is still on record acknowledged once
    /// the claim is handed back, since a claim's own unmet-dependency set never changes between
    /// being acknowledged and being handed back.
    /// </summary>
    [Fact]
    public void HandBack_of_a_deliberately_claimed_blocked_task_carries_the_acknowledgment_forward()
    {
        TaskAggregate task = DeliberatelyClaimedBlockedTask(out Guid blockerId);
        task.AcknowledgedUnmetDependencyIds.Should().ContainSingle().Which.Should().Be(blockerId);

        task.Apply(TaskDecider.HandBack(task, task.CurrentRunId!.Value, "task/x", null, Now, Owner));

        task.AcknowledgedUnmetDependencyIds.Should().ContainSingle().Which.Should().Be(blockerId,
            "the same still-open blocker the original claim was warned about and acknowledged");
    }

    /// <summary>
    /// A fresh assignment cycle's blockers are a new set of facts to warn about, even when some
    /// ids happen to repeat — an acknowledgment from a prior cycle must not silently carry into
    /// this one.
    /// </summary>
    [Fact]
    public void Unassigning_a_task_clears_a_carried_forward_acknowledgment()
    {
        TaskAggregate task = DeliberatelyClaimedBlockedTask(out _);
        task.Apply(TaskDecider.HandBack(task, task.CurrentRunId!.Value, "task/x", null, Now, Owner));

        task.Apply(TaskDecider.Unassign(task, "Reconsidering", leaseHeld: false, Now, Owner));

        task.AcknowledgedUnmetDependencyIds.Should().BeEmpty();
    }

    /// <summary>An ordinary claim off a Queued task never has anything to carry forward.</summary>
    [Fact]
    public void ClaimDeliberately_of_a_queued_task_records_no_carried_forward_acknowledgment()
    {
        TaskAggregate task = QueuedTask();

        task.Apply(TaskDecider.ClaimDeliberately(
            task, Owner, DomainId.New(), Now, dependencyOverrideAcknowledged: false));

        task.AcknowledgedUnmetDependencyIds.Should().BeEmpty();
    }

    /// <summary>
    /// Same invariant, reached through h9k task retry: the worktree cut behind a deliberate claim
    /// can fail and record the task Failed without ever touching UnmetDependencies.
    /// </summary>
    [Fact]
    public void Retry_of_a_deliberately_claimed_blocked_task_returns_to_blocked_not_queued()
    {
        TaskAggregate task = DeliberatelyClaimedBlockedTask(out Guid blockerId);
        task.Apply(TaskDecider.Fail(task, task.CurrentRunId!.Value, "worktree cut failed", Now));

        task.Apply(TaskDecider.Retry(task, task.CurrentRunId, "task/x", "trying again", Now, Owner));

        task.State.Should().Be(TaskState.Blocked, "the open dependency is still on record unmet");
        task.UnmetDependencies.Should().ContainSingle().Which.Should().Be(blockerId);
    }

    /// <summary>
    /// Same invariant, reached through the fourth exit: a deliberately-claimed Blocked task that
    /// completes still carries its open blocker (Complete checks State == Claimed or Blocked —
    /// the latter only for CloseoutEngine's own merge-observed-while-Blocked case, see below), and
    /// Reopen only checks State == Done — neither ever touches UnmetDependencies — so a closeout-
    /// dispatched follow-up must not resurface the task as Queued while the blocker is still on
    /// record unmet (independent pre-PR review, cycle 2, verify pass).
    /// </summary>
    [Fact]
    public void Reopen_of_a_deliberately_claimed_blocked_task_that_completed_returns_to_blocked_not_queued()
    {
        TaskAggregate task = DeliberatelyClaimedBlockedTask(out Guid blockerId);
        Guid runId = task.CurrentRunId!.Value;
        task.Apply(TaskDecider.Complete(task, runId, "https://github.com/x/y/pull/7", Now));
        task.State.Should().Be(TaskState.Done);

        task.Apply(TaskDecider.Reopen(
            task, runId, "task/abc", "Unresolved review comments",
            FollowUpKind.ReviewFeedback, automatic: true, Now, DomainId.New()));

        task.State.Should().Be(TaskState.Blocked, "the open dependency is still on record unmet");
        task.UnmetDependencies.Should().ContainSingle().Which.Should().Be(blockerId);
    }

    /// <summary>
    /// CloseoutEngine's own one case: a task Apply(TaskReopened) landed Blocked behind a still-
    /// open dependency (h9k pr resolve, keeping CurrentRunId pointing at the reopened run per the
    /// test above) whose watched pull request then merged anyway. Completing it straight from
    /// Blocked is what stops a later TaskDependencyCompleted — which only ever acts on a task
    /// still reading Blocked — from re-queuing a task whose work already shipped, and dispatching
    /// a redundant closeout a second time (independent pre-PR review, cycle 3, adversarial lens,
    /// on h9k task start).
    /// </summary>
    [Fact]
    public void Complete_of_a_blocked_task_whose_watched_pull_request_merged_anyway_lands_done()
    {
        TaskAggregate task = DeliberatelyClaimedBlockedTask(out Guid blockerId);
        Guid runId = task.CurrentRunId!.Value;
        task.Apply(TaskDecider.Complete(task, runId, "https://github.com/x/y/pull/7", Now));
        task.Apply(TaskDecider.Reopen(
            task, runId, "task/abc", "Unresolved review comments",
            FollowUpKind.ReviewFeedback, automatic: false, Now, DomainId.New()));
        task.State.Should().Be(TaskState.Blocked, "sanity: the same setup the sibling test above verifies");

        task.Apply(TaskDecider.Complete(task, runId, "https://github.com/x/y/pull/7", Now));

        task.State.Should().Be(TaskState.Done, "the pull request already merged — there is no follow-up left to run");
        task.PullRequestUrl.Should().Be("https://github.com/x/y/pull/7");

        // Apply(TaskDependencyCompleted) only ever acts on a task still reading Blocked — this is
        // the guarantee that actually stops the re-queue.
        task.Apply(new TaskDependencyCompleted(task.Id, blockerId, [], Now));
        task.State.Should().Be(TaskState.Done, "a dependency clearing late must never resurrect a task closeout already finished");
    }

    /// <summary>Every other non-Claimed, non-Blocked state still refuses — the widened guard is narrow, not gone.</summary>
    [Fact]
    public void Complete_of_a_queued_task_refuses()
    {
        TaskAggregate task = QueuedTask();

        Action act = () => TaskDecider.Complete(task, DomainId.New(), "https://github.com/x/y/pull/7", Now);

        act.Should().Throw<DomainConflictException>().WithMessage("*only a claimed task, a Blocked one*");
    }

    /// <summary>
    /// The third arm the follow-through added (task: a pr-review task stays open while the pull
    /// request's review threads are unresolved): a waiting review completes, and an ordinary
    /// NeedsHuman task — an agent's unanswered question, a findings park nobody has walked — keeps
    /// the refusal it has always had. Both halves, because widening the arm without narrowing it
    /// to the follow-through flag would let any parked task be completed out from under its human.
    /// </summary>
    [Fact]
    public void Complete_of_a_waiting_pr_review_task_is_admitted_and_of_an_ordinary_parked_one_is_not()
    {
        TaskAggregate waiting = ClaimedPrReviewTask();
        waiting.Apply(TaskDecider.OpenPrReviewFollowThrough(
            waiting, waiting.CurrentRunId!.Value, "https://github.com/x/y/pull/7", "aaa", Now));
        waiting.State.Should().Be(TaskState.AwaitingAuthor);

        Action completeWaiting = () => TaskDecider.Complete(
            waiting, waiting.CurrentRunId!.Value, "https://github.com/x/y/pull/7", Now);
        completeWaiting.Should().NotThrow();

        TaskAggregate parked = ClaimedTask();
        parked.Apply(TaskDecider.Ask(parked, DomainId.New(), parked.CurrentRunId!.Value, "which way?", Now));
        parked.State.Should().Be(TaskState.NeedsHuman);

        Action completeParked = () => TaskDecider.Complete(parked, parked.CurrentRunId!.Value, null, Now);
        completeParked.Should().Throw<DomainConflictException>(
            "a task parked on an unanswered question is not a review being followed through");
    }

    private static TaskAggregate WaitingPrReviewTask()
    {
        TaskAggregate waiting = ClaimedPrReviewTask();
        waiting.Apply(TaskDecider.OpenPrReviewFollowThrough(
            waiting, waiting.CurrentRunId!.Value, "https://github.com/acme/widgets/pull/7", "aaa", Now));
        return waiting;
    }

    [Fact]
    public void Reopening_a_needs_you_watch_returns_it_to_waiting_under_the_same_run_and_clears_the_line()
    {
        TaskAggregate task = WaitingPrReviewTask();
        Guid runId = task.PrReviewFollowThroughRunId!.Value;
        task.Apply(TaskDecider.RecordPrReviewAuthorResponse(
            task, "acme/widgets#7 moved since your review: 1 reply in 1 thread.", 1, 1, null, false, false,
            null, Now));
        task.State.Should().Be(TaskState.NeedsHuman);

        PullRequestReviewFollowThroughOpened reopened = TaskDecider.ReopenPrReviewFollowThrough(task, "bbb", Now);
        task.Apply(reopened);

        reopened.RunId.Should().Be(runId, "the watch belongs to the run whose review it follows through on");
        reopened.PullRequestUrl.Should().Be("https://github.com/acme/widgets/pull/7");
        reopened.HeadSha.Should().Be("bbb");
        task.State.Should().Be(TaskState.AwaitingAuthor);
        task.PrReviewAuthorActivitySummary.Should().BeNull("the stale needs-you line goes with the reopen");
        task.PrReviewReviewBaselined.Should().BeFalse("the reopened watch baselines again on its first look");
    }

    [Fact]
    public void Reopening_is_refused_for_a_task_under_a_scoped_lap_and_for_one_not_following_through()
    {
        TaskAggregate underLap = WaitingPrReviewTask();
        underLap.Apply(TaskDecider.ClaimForScopedReviewLap(underLap, Owner, DomainId.New(), Now));
        underLap.State.Should().Be(TaskState.Claimed);

        Action reopenLap = () => TaskDecider.ReopenPrReviewFollowThrough(underLap, "bbb", Now);
        Action reopenUnwatched = () => TaskDecider.ReopenPrReviewFollowThrough(ClaimedPrReviewTask(), "bbb", Now);
        Action reopenDone = () =>
        {
            TaskAggregate done = WaitingPrReviewTask();
            done.Apply(TaskDecider.Complete(done, done.PrReviewFollowThroughRunId!.Value, null, Now));
            TaskDecider.ReopenPrReviewFollowThrough(done, "bbb", Now);
        };

        reopenLap.Should().Throw<DomainConflictException>("a lap's own session would lose its claim");
        reopenUnwatched.Should().Throw<DomainConflictException>();
        reopenDone.Should().Throw<DomainConflictException>();
    }

    [Fact]
    public void Opening_a_follow_through_keeps_its_claimed_only_guard_even_beside_the_reopen()
    {
        TaskAggregate waiting = WaitingPrReviewTask();

        Action openWaiting = () => TaskDecider.OpenPrReviewFollowThrough(
            waiting, waiting.PrReviewFollowThroughRunId!.Value, "https://github.com/acme/widgets/pull/7", "bbb", Now);

        openWaiting.Should().Throw<DomainConflictException>(
            "only the claim the review was delivered under opens a watch; a waiting one is reopened instead");
    }

    [Fact]
    public void An_observation_written_before_the_review_baseline_reads_as_not_yet_baselined()
    {
        TaskAggregate task = WaitingPrReviewTask();

        task.Apply(new PullRequestReviewFollowThroughObserved(
            task.Id, "brian", [], false, "aaa", 3, Now));

        task.PrReviewReviewBaselined.Should().BeFalse("a null review id beside a false flag is an absence of knowledge");
        task.PrReviewReviewerReviewId.Should().BeNull();

        task.Apply(TaskDecider.ObservePrReviewFollowThrough(task, "brian", [], false, "aaa", 3, Now, null, true));

        task.PrReviewReviewBaselined.Should().BeTrue();
        task.PrReviewReviewerReviewId.Should().BeNull("the reviewer had no review when it was baselined");
    }

    [Fact]
    public void ReleaseInteractiveClaim_returns_to_queued_and_a_reclaim_bumps_generation_again()
    {
        TaskAggregate task = InteractivelyClaimedTask();

        task.Apply(TaskDecider.ReleaseInteractiveClaim(task, Now));

        task.State.Should().Be(TaskState.Queued);
        task.IsInteractiveClaim.Should().BeFalse();

        TaskClaimed reclaimed = TaskDecider.Claim(task, DomainId.New(), Owner, DomainId.New(), Now);
        reclaimed.LeaseGeneration.Should().Be(2, "every claim increments the fencing token, interactive or not");
    }

    [Fact]
    public void ReleaseInteractiveClaim_of_a_node_claimed_task_refuses()
    {
        TaskAggregate task = ClaimedTask();

        Action act = () => TaskDecider.ReleaseInteractiveClaim(task, Now);

        act.Should().Throw<DomainConflictException>().WithMessage("*claimed by a node*");
    }

    [Fact]
    public void ReleaseInteractiveClaim_of_a_queued_task_refuses()
    {
        TaskAggregate task = QueuedTask();

        Action act = () => TaskDecider.ReleaseInteractiveClaim(task, Now);

        act.Should().Throw<DomainConflictException>();
    }

    /// <summary>
    /// h9k task release --unassign: the atomic form lands the task straight on Published, in one
    /// event, rather than Queued — never passing through the dispatcher-visible state a plain
    /// release followed by a separate h9k task unassign would (task: h9k task release gains an
    /// atomic --unassign option).
    /// </summary>
    [Fact]
    public void ReleaseInteractiveClaimUnassigned_lands_published_directly_and_clears_the_claim()
    {
        TaskAggregate task = InteractivelyClaimedTask();
        Guid ownerBeforeRelease = task.AssignedOwnerId!.Value;

        task.Apply(TaskDecider.ReleaseInteractiveClaimUnassigned(task, Now));

        task.State.Should().Be(TaskState.Published);
        task.AssignedOwnerId.Should().BeNull();
        task.IsInteractiveClaim.Should().BeFalse();
        task.ClaimedByNodeId.Should().BeNull();
        task.CurrentRunId.Should().BeNull();
        ownerBeforeRelease.Should().NotBeEmpty("sanity: the claim really was assigned before release");
    }

    /// <summary>
    /// The one-event union of ReleaseInteractiveClaim and Unassign: a claim taken from a Blocked
    /// task through the dependency override still carries its unmet dependency in
    /// UnmetDependencies (Claim never clears it, only Assign does) — this event clears it exactly
    /// as Apply(TaskUnassigned) already does, because the task is leaving assignment altogether.
    /// </summary>
    [Fact]
    public void ReleaseInteractiveClaimUnassigned_clears_unmet_dependencies_carried_from_a_blocked_claim()
    {
        TaskAggregate task = BlockedTask();
        TaskClaimed claimed = TaskDecider.ClaimInteractively(
            task, Owner, DomainId.New(), Now, dependencyOverrideAcknowledged: true);
        task.Apply(claimed);
        task.UnmetDependencies.Should().NotBeEmpty("sanity: the claim carried the blocker forward");

        task.Apply(TaskDecider.ReleaseInteractiveClaimUnassigned(task, Now));

        task.State.Should().Be(TaskState.Published);
        task.UnmetDependencies.Should().BeEmpty();
    }

    [Fact]
    public void ReleaseInteractiveClaimUnassigned_clears_interactive_mode_by_default()
    {
        TaskAggregate task = InteractivelyClaimedTask();

        task.Apply(TaskDecider.ReleaseInteractiveClaimUnassigned(task, Now));

        task.InteractiveModeEnabled.Should().BeFalse();
    }

    [Fact]
    public void ReleaseInteractiveClaimUnassigned_with_keepInteractive_preserves_interactive_mode()
    {
        TaskAggregate task = InteractivelyClaimedTask();

        task.Apply(TaskDecider.ReleaseInteractiveClaimUnassigned(task, Now, keepInteractive: true));

        task.InteractiveModeEnabled.Should().BeTrue();
    }

    [Fact]
    public void ReleaseInteractiveClaimUnassigned_of_a_node_claimed_task_refuses()
    {
        TaskAggregate task = ClaimedTask();

        Action act = () => TaskDecider.ReleaseInteractiveClaimUnassigned(task, Now);

        act.Should().Throw<DomainConflictException>().WithMessage("*claimed by a node*");
    }

    [Fact]
    public void ReleaseInteractiveClaimUnassigned_of_a_queued_task_refuses()
    {
        TaskAggregate task = QueuedTask();

        Action act = () => TaskDecider.ReleaseInteractiveClaimUnassigned(task, Now);

        act.Should().Throw<DomainConflictException>();
    }

    [Fact]
    public void HandBack_carries_the_branch_forward_as_a_retry_branch_the_next_headless_claim_resumes()
    {
        TaskAggregate task = InteractivelyClaimedTask();
        Guid runId = task.CurrentRunId!.Value;

        TaskHandedBack handedBack = TaskDecider.HandBack(
            task, runId, "task/28b19893-add-rate-limiting", "Stepping away mid-migration.", Now, Owner);
        task.Apply(handedBack);

        task.State.Should().Be(TaskState.Queued);
        task.IsInteractiveClaim.Should().BeFalse();
        task.RetryBranch.Should().Be("task/28b19893-add-rate-limiting");
        task.CurrentRunId.Should().BeNull();
    }

    [Fact]
    public void HandBack_without_a_branch_fails_validation()
    {
        TaskAggregate task = InteractivelyClaimedTask();

        Action act = () => TaskDecider.HandBack(task, task.CurrentRunId!.Value, " ", null, Now, Owner);

        act.Should().Throw<DomainValidationException>();
    }

    [Fact]
    public void HandBack_of_a_node_claimed_task_refuses()
    {
        TaskAggregate task = ClaimedTask();

        Action act = () => TaskDecider.HandBack(task, task.CurrentRunId!.Value, "task/x", null, Now, Owner);

        act.Should().Throw<DomainConflictException>();
    }

    [Fact]
    public void Ask_then_answer_walks_needs_human_and_back()
    {
        TaskAggregate task = ClaimedTask();
        Guid questionId = DomainId.New();

        task.Apply(TaskDecider.Ask(task, questionId, task.CurrentRunId!.Value, "Which config wins?", Now));
        task.State.Should().Be(TaskState.NeedsHuman);
        task.PendingQuestionId.Should().Be(questionId);

        task.Apply(TaskDecider.Answer(task, questionId, "The env var wins.", Now, DomainId.New()));
        task.State.Should().Be(TaskState.Claimed);
        task.PendingQuestionId.Should().BeNull();
    }

    [Fact]
    public void Answer_to_the_wrong_question_conflicts()
    {
        TaskAggregate task = ClaimedTask();
        task.Apply(TaskDecider.Ask(task, DomainId.New(), task.CurrentRunId!.Value, "A question", Now));

        Action act = () => TaskDecider.Answer(task, DomainId.New(), "answer", Now, DomainId.New());

        act.Should().Throw<DomainConflictException>();
    }

    [Fact]
    public void Complete_reaches_done_and_terminal_states_reject_further_decisions()
    {
        TaskAggregate task = ClaimedTask();
        task.Apply(TaskDecider.Complete(task, task.CurrentRunId!.Value, "https://github.com/x/y/pull/1", Now));

        task.State.Should().Be(TaskState.Done);
        task.State.IsTerminal.Should().BeTrue();

        Action act = () => TaskDecider.Abandon(task, "changed my mind", Now, DomainId.New());
        act.Should().Throw<DomainConflictException>();
    }

    [Fact]
    public void Abandon_accepts_a_done_task_whose_pull_request_closed_without_merging()
    {
        TaskAggregate task = DoneTask("https://github.com/x/y/pull/7");

        TaskAbandoned abandoned = TaskDecider.Abandon(
            task, "the change is not wanted", Now, Owner, pullRequestClosedUnmerged: true);
        task.Apply(abandoned);

        abandoned.Reason.Should().Be("the change is not wanted");
        task.State.Should().Be(TaskState.Abandoned);
    }

    [Fact]
    public void Abandon_of_a_closed_unmerged_done_task_leaves_the_reason_optional()
    {
        TaskAggregate task = DoneTask("https://github.com/x/y/pull/7");

        TaskAbandoned abandoned = TaskDecider.Abandon(task, null, Now, Owner, pullRequestClosedUnmerged: true);

        abandoned.Reason.Should().BeNull();
    }

    [Fact]
    public void Abandon_still_refuses_a_done_task_whose_pull_request_was_not_recorded_closed()
    {
        TaskAggregate task = DoneTask("https://github.com/x/y/pull/7");

        Action act = () => TaskDecider.Abandon(task, "walked away", Now, Owner, pullRequestClosedUnmerged: false);

        act.Should().Throw<DomainConflictException>().WithMessage("*already Done*");
    }

    [Fact]
    public void Abandon_still_refuses_an_abandoned_task_even_with_a_closed_pull_request()
    {
        TaskAggregate task = DoneTask("https://github.com/x/y/pull/7");
        task.Apply(TaskDecider.Abandon(task, "walked away", Now, Owner, pullRequestClosedUnmerged: true));

        Action act = () => TaskDecider.Abandon(task, "again", Now, Owner, pullRequestClosedUnmerged: true);

        act.Should().Throw<DomainConflictException>().WithMessage("*already Abandoned*");
    }

    [Fact]
    public void Reopen_of_done_task_queues_a_follow_up_on_the_pull_request_branch()
    {
        TaskAggregate task = DoneTask("https://github.com/x/y/pull/7");
        Guid previousRunId = task.CurrentRunId!.Value;

        TaskReopened reopened = TaskDecider.Reopen(
            task, previousRunId, "task/abc-branch", "Unresolved review comments",
            FollowUpKind.ReviewFeedback, automatic: false, Now, DomainId.New());
        task.Apply(reopened);

        task.State.Should().Be(TaskState.Queued);
        task.FollowUpBranch.Should().Be("task/abc-branch");
        task.PullRequestUrl.Should().Be("https://github.com/x/y/pull/7", "the follow-up updates the existing PR");
        task.ClaimedByNodeId.Should().BeNull("a reopened task is queued, and queued work is unclaimed");
        task.CurrentRunId.Should().BeNull();

        TaskClaimed claimed = TaskDecider.Claim(task, DomainId.New(), Owner, DomainId.New(), Now);
        claimed.LeaseGeneration.Should().Be(2, "a follow-up claim moves the fencing token like any other");

        task.Apply(claimed);
        task.Apply(TaskDecider.Complete(task, task.CurrentRunId!.Value, task.PullRequestUrl, Now));
        task.State.Should().Be(TaskState.Done);
        task.FollowUpBranch.Should().BeNull("completion consumes the follow-up marker");
    }

    /// <summary>
    /// The seed for a follow-up run's own opening Discovery cycle (task: a lap reviews only what it
    /// changed): a ReviewFeedback or FailingChecks reopen carries the pull request head closeout
    /// just observed, while a Rebase reopen and a reopen that supplies none both leave it null.
    /// </summary>
    [Fact]
    public void Reopen_carries_the_pull_request_head_sha_for_review_feedback_and_failing_checks()
    {
        TaskAggregate task = DoneTask("https://github.com/x/y/pull/7");

        TaskReopened reviewFeedback = TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc-branch", "Unresolved review comments",
            FollowUpKind.ReviewFeedback, automatic: true, Now, DomainId.New(),
            pullRequestHeadSha: "abc1234");
        reviewFeedback.PullRequestHeadSha.Should().Be("abc1234");
        task.Apply(reviewFeedback);
        task.FollowUpPullRequestHeadSha.Should().Be(
            "abc1234", "the launcher carries this onto the follow-up run's own opening Discovery cycle");

        CompleteFollowUp(task);
        task.FollowUpPullRequestHeadSha.Should().BeNull("completion consumes the follow-up marker like FollowUpKind");

        TaskReopened rebase = TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc-branch", "The pull request's branch conflicts with its base.",
            FollowUpKind.Rebase, automatic: true, Now, DomainId.New());
        rebase.PullRequestHeadSha.Should().BeNull(
            "Rebase is excluded from the opening-cycle review scope seed — unchanged, per Brian's "
                + "2026-09-04 triage ruling");
    }

    [Fact]
    public void Automatic_reopens_count_toward_the_closeout_budget_and_a_manual_reopen_resets_it()
    {
        TaskAggregate task = DoneTask("https://github.com/x/y/pull/7");

        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "CI checks failing.",
            FollowUpKind.FailingChecks, automatic: true, Now, DomainId.New()));
        task.CloseoutAttempts.Should().Be(1);
        task.FollowUpKind.Should().Be(FollowUpKind.FailingChecks, "the launcher picks the fix-the-CI prompt from it");

        CompleteFollowUp(task);
        task.FollowUpKind.Should().Be(FollowUpKind.Unknown, "completion consumes the follow-up marker");

        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "Unresolved Copilot threads.",
            FollowUpKind.ReviewFeedback, automatic: true, Now, DomainId.New()));
        task.CloseoutAttempts.Should().Be(2, "the budget spans the whole closeout, not a single reopen");

        CompleteFollowUp(task);
        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "Human asked for another attempt.",
            FollowUpKind.ReviewFeedback, automatic: false, Now, DomainId.New()));
        task.CloseoutAttempts.Should().Be(0, "a human-initiated reopen restores the automatic budget");
    }

    private static void CompleteFollowUp(TaskAggregate task)
    {
        task.Apply(TaskDecider.Claim(task, NodeA, Owner, DomainId.New(), Now));
        task.Apply(TaskDecider.Complete(task, task.CurrentRunId!.Value, task.PullRequestUrl, Now));
    }

    /// <summary>
    /// Backlog 45: the progress cap counts consecutive laps against the SAME obstruction, and a
    /// lap that clears its obstruction — a different check now fails — restarts the count at
    /// the new obstruction's first lap, even though the lifetime ceiling (CloseoutAttempts)
    /// keeps climbing across both. A manual reopen wipes the obstruction slate exactly as it
    /// already wipes the lifetime counter.
    /// </summary>
    [Fact]
    public void The_progress_counter_tracks_the_obstruction_separately_from_the_lifetime_ceiling()
    {
        TaskAggregate task = DoneTask("https://github.com/x/y/pull/7");

        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "CI checks failing: build.",
            FollowUpKind.FailingChecks, automatic: true, Now, DomainId.New(),
            obstructionKey: "FailingChecks:build", obstructionSummary: "the failing check(s) build",
            knownHumanReviewThreadIds: [], knownPendingReviewRequestLogins: []));
        task.CloseoutAttempts.Should().Be(1);
        task.LastAutomaticObstructionKey.Should().Be("FailingChecks:build");
        task.ConsecutiveObstructionLaps.Should().Be(1);
        task.AutomaticLapHistory.Should().Equal("the failing check(s) build");

        CompleteFollowUp(task);
        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "CI checks failing: build.",
            FollowUpKind.FailingChecks, automatic: true, Now, DomainId.New(),
            obstructionKey: "FailingChecks:build", obstructionSummary: "the failing check(s) build"));
        task.CloseoutAttempts.Should().Be(2, "the lifetime ceiling counts every automatic lap");
        task.ConsecutiveObstructionLaps.Should().Be(2, "the same obstruction repeated");

        CompleteFollowUp(task);
        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "CI checks failing: lint.",
            FollowUpKind.FailingChecks, automatic: true, Now, DomainId.New(),
            obstructionKey: "FailingChecks:lint", obstructionSummary: "the failing check(s) lint"));
        task.CloseoutAttempts.Should().Be(3, "still the lifetime ceiling, unaffected by which obstruction");
        task.LastAutomaticObstructionKey.Should().Be("FailingChecks:lint");
        task.ConsecutiveObstructionLaps.Should().Be(
            1, "a different check is a different obstruction — its own first lap");
        task.AutomaticLapHistory.Should().Equal(
            "the failing check(s) build", "the failing check(s) build", "the failing check(s) lint");

        CompleteFollowUp(task);
        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "Human asked for another attempt.",
            FollowUpKind.FailingChecks, automatic: false, Now, DomainId.New()));
        task.CloseoutAttempts.Should().Be(0);
        task.ConsecutiveObstructionLaps.Should().Be(0, "a manual reopen wipes the obstruction slate too");
        task.LastAutomaticObstructionKey.Should().BeNull();
        task.AutomaticLapHistory.Should().BeEmpty();
    }

    /// <summary>
    /// The platform's own real cross-node handoff (a lease expiring appends <see cref="TaskRequeued"/>
    /// and <see cref="TaskDecider.ReleaseHolder"/> together, in the same transaction, strictly
    /// before any other node's own claim can land — <c>DispatchEngine.SweepExpiredLeasesAsync</c>)
    /// clears <see cref="TaskAggregate.HolderNodeId"/> to null before the next claim ever
    /// applies — so the handoff-reset in <c>Apply(TaskClaimed)</c> keying only on the live
    /// <see cref="TaskAggregate.HolderNodeId"/> would never fire on this path, and a different
    /// node's own obstruction laps would carry straight into the new holder's progress cap
    /// (adversarial review, this branch's fix cycle).
    /// </summary>
    [Fact]
    public void A_handoff_through_the_platforms_own_lease_expiry_path_still_resets_the_progress_cap()
    {
        TaskAggregate task = DoneTask("https://github.com/x/y/pull/7");
        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "CI checks failing: build.",
            FollowUpKind.FailingChecks, automatic: true, Now, DomainId.New(),
            obstructionKey: "FailingChecks:build", obstructionSummary: "the failing check(s) build",
            knownHumanReviewThreadIds: [], knownPendingReviewRequestLogins: []));
        task.ConsecutiveObstructionLaps.Should().Be(1);

        // Back onto Claimed — still NodeA, an ordinary automatic reclaim, not the handoff under
        // test — so the lease-expiry sweep below has something Claimed to expire.
        task.Apply(TaskDecider.Claim(task, NodeA, Owner, DomainId.New(), Now));
        task.HolderNodeId.Should().Be(NodeA);
        task.ConsecutiveObstructionLaps.Should().Be(1, "a same-node reclaim carries the laps forward");

        task.Apply(TaskDecider.Requeue(task, RequeueReason.LeaseExpired, Now));
        task.Apply(TaskDecider.ReleaseHolder(task, Now));
        task.HolderNodeId.Should().BeNull("the release already landed, ahead of any other node's own claim");

        Guid nodeB = DomainId.New();
        task.Apply(TaskDecider.Claim(task, nodeB, Owner, DomainId.New(), Now));

        task.HolderNodeId.Should().Be(nodeB);
        task.ConsecutiveObstructionLaps.Should().Be(
            0, "a genuine cross-node handoff must not spend the new holder's own progress cap on "
                + "laps a different node already burned, even though HolderNodeId already reads "
                + "null by the time this claim lands");
        task.LastAutomaticObstructionKey.Should().BeNull();
        task.AutomaticLapHistory.Should().BeEmpty();
    }

    /// <summary>
    /// Idea 202383dc, piece C's residual, criterion 3: the same genuine cross-node handoff that
    /// resets the progress cap above also records its own durable fact,
    /// <see cref="TaskAggregate.ResumedAfterHolderChange"/> — read by
    /// <c>CloseoutEngine.TryReplayStackedChildAsync</c> to park a taken-over stacked child instead
    /// of auto-replaying it. A same-node reclaim never sets it; only a human's own manual reopen
    /// (through <see cref="TaskAggregate.ResetAutomaticCloseoutState"/>, the same reset the
    /// progress cap's own manual-reopen case above already exercises) clears it again.
    /// </summary>
    [Fact]
    public void A_genuine_cross_node_handoff_records_that_a_stacked_replay_should_park()
    {
        TaskAggregate task = DoneTask("https://github.com/x/y/pull/7");
        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "CI checks failing: build.",
            FollowUpKind.FailingChecks, automatic: true, Now, DomainId.New()));
        task.Apply(TaskDecider.Claim(task, NodeA, Owner, DomainId.New(), Now));
        task.ResumedAfterHolderChange.Should().BeFalse("the same node reclaiming its own work is not a handoff");

        task.Apply(TaskDecider.Requeue(task, RequeueReason.LeaseExpired, Now));
        task.Apply(TaskDecider.ReleaseHolder(task, Now));
        Guid nodeB = DomainId.New();
        task.Apply(TaskDecider.Claim(task, nodeB, Owner, DomainId.New(), Now));
        task.ResumedAfterHolderChange.Should().BeTrue(
            "a different node picked this in-flight task up — a stacked replay owed to it now parks "
            + "rather than firing against a stack this node never watched build");

        task.Apply(TaskDecider.Complete(task, task.CurrentRunId!.Value, task.PullRequestUrl, Now));
        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "Human asked for another attempt.",
            FollowUpKind.FailingChecks, automatic: false, Now, DomainId.New()));
        task.ResumedAfterHolderChange.Should().BeFalse(
            "a human's own manual reopen is the same look that lets automatic stack replay resume");
    }

    /// <summary>
    /// Independent pre-PR review, cycle 1, adversarial lens: an ordinary, automatic
    /// <see cref="TaskDecider.Complete"/> must not disarm <see cref="TaskAggregate.ResumedAfterHolderChange"/>
    /// just because it is the run that opens this task's very first pull request —
    /// <see cref="TaskAggregate.ResetAutomaticCloseoutState"/> runs for that shape too (a task
    /// retried onto a pull request its earlier spend was never scoped to), but only a human's own
    /// look — a manual reopen or <c>h9k task resolve</c> — is the "a human has looked" event this
    /// flag waits for. The scenario above only ever completes onto an UNCHANGED
    /// <see cref="TaskAggregate.PullRequestUrl"/>, which never runs the reset at all, so it cannot
    /// catch this: a takeover whose resumed run opens the task's first pull request is exactly the
    /// shape the reset's own "fresh pull request" branch touches.
    /// </summary>
    [Fact]
    public void An_automatic_completion_onto_a_fresh_pull_request_does_not_clear_a_taken_over_task_s_park()
    {
        TaskAggregate task = QueuedTask();
        task.Apply(TaskDecider.Claim(task, NodeA, Owner, DomainId.New(), Now));

        task.Apply(TaskDecider.Requeue(task, RequeueReason.LeaseExpired, Now));
        task.Apply(TaskDecider.ReleaseHolder(task, Now));
        Guid nodeB = DomainId.New();
        task.Apply(TaskDecider.Claim(task, nodeB, Owner, DomainId.New(), Now));
        task.ResumedAfterHolderChange.Should().BeTrue();

        task.Apply(TaskDecider.Complete(
            task, task.CurrentRunId!.Value, "https://github.com/x/y/pull/11", Now));

        task.ResumedAfterHolderChange.Should().BeTrue(
            "the run that just completed is the takeover's own first pull request, opened by an "
            + "automatic engine, not by a human looking this task over — the park criterion 3 exists "
            + "for must survive it");
    }

    /// <summary>
    /// Idea 202383dc, piece C's residual, criterion 1: <see cref="TaskDecider.Claim"/>'s own
    /// <c>resumesBranch</c> parameter applies onto <see cref="TaskAggregate.RetryBranch"/> exactly
    /// as <see cref="TaskDecider.Retry"/> and <see cref="TaskDecider.HandBack"/> already do, and
    /// marks it as a foreign-node resume so the launcher's own missing-branch handling can tell it
    /// apart from an ordinary retry's branch (<see cref="TaskAggregate.RetryBranchResumesForeignNode"/>'s
    /// own doc). An ordinary claim with no <c>resumesBranch</c> — every other claim in this file —
    /// leaves both untouched.
    /// </summary>
    [Fact]
    public void A_claims_own_resumes_branch_sets_retry_branch_as_a_foreign_node_resume()
    {
        TaskAggregate task = QueuedTask();

        task.Apply(TaskDecider.Claim(
            task, NodeA, Owner, DomainId.New(), Now, resumesBranch: "task/left-by-another-node"));

        task.RetryBranch.Should().Be("task/left-by-another-node");
        task.RetryBranchResumesForeignNode.Should().BeTrue();

        // Completing the task clears both, the same way it already clears an ordinary retry's own
        // RetryBranch.
        task.Apply(TaskDecider.Complete(task, task.CurrentRunId!.Value, "https://github.com/x/y/pull/9", Now));
        task.RetryBranch.Should().BeNull();
        task.RetryBranchResumesForeignNode.Should().BeFalse();
    }

    /// <summary>
    /// Self-review finding: a foreign-node resume's own flag must not survive onto a later,
    /// unrelated human-requested retry or handback for the same task — Apply(TaskRetried) and
    /// Apply(TaskHandedBack) each name their own branch explicitly, so RunLauncher's loud-by-name
    /// failure (reserved for a foreign-node resume's own missing branch) must not leak onto an
    /// ordinary retry's or handback's missing branch, which keeps its long-standing fallback to a
    /// fresh cut.
    /// </summary>
    [Fact]
    public void A_human_requested_retry_or_handback_clears_a_stale_foreign_node_resume_flag()
    {
        TaskAggregate retried = QueuedTask();
        retried.Apply(TaskDecider.Claim(
            retried, NodeA, Owner, DomainId.New(), Now, resumesBranch: "task/left-by-another-node"));
        retried.RetryBranchResumesForeignNode.Should().BeTrue();
        retried.Apply(TaskDecider.Fail(retried, retried.CurrentRunId!.Value, "Build failed.", Now));

        retried.Apply(TaskDecider.Retry(
            retried, retried.CurrentRunId, "task/left-by-another-node", "Trying again.", Now, DomainId.New()));

        retried.RetryBranchResumesForeignNode.Should().BeFalse(
            "a human-requested retry names its own branch to resume, not the earlier foreign-node claim");

        TaskAggregate handedBack = QueuedTask();
        handedBack.Apply(TaskDecider.Claim(
            handedBack, NodeA, Owner, DomainId.New(), Now, resumesBranch: "task/left-by-another-node"));
        handedBack.RetryBranchResumesForeignNode.Should().BeTrue();
        // Back to Queued without clearing the flag (Apply(TaskRequeued) leaves RetryBranch and its
        // own flag alone by construction), then picked up interactively — the shape that reaches
        // HandBack.
        handedBack.Apply(TaskDecider.Requeue(handedBack, RequeueReason.HumanRequested, Now));
        handedBack.Apply(TaskDecider.ClaimInteractively(handedBack, Owner, DomainId.New(), Now));

        handedBack.Apply(TaskDecider.HandBack(
            handedBack, handedBack.CurrentRunId!.Value, "task/left-by-another-node", null, Now, Owner));

        handedBack.RetryBranchResumesForeignNode.Should().BeFalse(
            "a human's own handback names its own branch to resume, not the earlier foreign-node claim");
    }

    /// <summary>
    /// Independent pre-PR review, cycle 2, verify pass: a same-node reclaim following an earlier
    /// foreign-node resume must also clear the flag, not just a later human-requested retry or
    /// handback. <see cref="Hall9k.Domain.Features.Tasks.Queries.ForeignResumeBranchResolver"/>
    /// leaves <c>resumesBranch</c> null once this same node already owns the task's latest run, so
    /// <see cref="TaskDecider.Claim"/>'s own caller passes null here exactly as it would in that
    /// case — without <see cref="TaskAggregate.Apply(TaskClaimed)"/> resetting the flag on that
    /// blank branch, it would stay stuck true from the earlier foreign claim on every later
    /// same-node reclaim.
    /// </summary>
    [Fact]
    public void A_same_node_reclaim_after_a_foreign_node_resume_clears_the_stale_flag()
    {
        TaskAggregate task = QueuedTask();
        task.Apply(TaskDecider.Claim(
            task, NodeA, Owner, DomainId.New(), Now, resumesBranch: "task/left-by-another-node"));
        task.RetryBranchResumesForeignNode.Should().BeTrue();

        task.Apply(TaskDecider.Requeue(task, RequeueReason.LeaseExpired, Now));
        task.Apply(TaskDecider.Claim(task, NodeA, Owner, DomainId.New(), Now, resumesBranch: null));

        task.RetryBranchResumesForeignNode.Should().BeFalse(
            "NodeA reclaiming its own prior run is not a foreign-node resume, even though an "
            + "earlier claim on this same task was");
        task.RetryBranch.Should().Be(
            "task/left-by-another-node",
            "the branch this task's work actually lives on does not change just because a later "
            + "claim's own classification does");
    }

    /// <summary>
    /// A `h9k task retry` that lands the work on a second pull request must not carry the
    /// first PR's closeout spend into the second — otherwise the second PR starts pre-debited
    /// and pre-capped, and a park message would misattribute the first PR's lap history to a
    /// pull request that no longer exists (independent pre-PR review, 2026-08-23).
    /// </summary>
    [Fact]
    public void A_retry_onto_a_new_pull_request_resets_the_closeout_counters()
    {
        TaskAggregate task = DoneTask("https://github.com/x/y/pull/7");

        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "CI checks failing: build.",
            FollowUpKind.FailingChecks, automatic: true, Now, DomainId.New(),
            obstructionKey: "FailingChecks:build", obstructionSummary: "the failing check(s) build",
            knownHumanReviewThreadIds: ["thread-1"], knownPendingReviewRequestLogins: ["teammate"]));
        CompleteFollowUp(task);
        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "CI checks failing: build.",
            FollowUpKind.FailingChecks, automatic: true, Now, DomainId.New(),
            obstructionKey: "FailingChecks:build", obstructionSummary: "the failing check(s) build"));
        task.CloseoutAttempts.Should().Be(2);
        task.ConsecutiveObstructionLaps.Should().Be(2);

        task.Apply(TaskDecider.Claim(task, DomainId.New(), Owner, DomainId.New(), Now));
        task.Apply(TaskDecider.Fail(task, task.CurrentRunId!.Value, "Follow-up push rejected.", Now));
        task.Apply(TaskDecider.Retry(
            task, task.CurrentRunId, "task/abc-branch", "Rebuilding on a fresh PR.", Now, DomainId.New()));
        task.Apply(TaskDecider.Claim(task, DomainId.New(), Owner, DomainId.New(), Now));
        task.Apply(TaskDecider.Complete(task, task.CurrentRunId!.Value, "https://github.com/x/y/pull/9", Now));

        task.PullRequestUrl.Should().Be("https://github.com/x/y/pull/9");
        task.CloseoutAttempts.Should().Be(0, "PR#9's closeout starts unencumbered by PR#7's spend");
        task.ConsecutiveObstructionLaps.Should().Be(0);
        task.LastAutomaticObstructionKey.Should().BeNull();
        task.AutomaticLapHistory.Should().BeEmpty();
        task.KnownHumanReviewThreadIds.Should().BeEmpty();
        task.KnownPendingReviewRequestLogins.Should().BeEmpty();
    }

    /// <summary>
    /// The human-engagement comparison points (unresolved human threads, pending review
    /// requests) travel forward on TaskReopened so the next automatic decision can tell a
    /// genuinely new one from something already accounted for (Decisions Log #80, backlog 45).
    /// </summary>
    [Fact]
    public void Known_human_engagement_sets_carry_forward_on_automatic_reopens_and_clear_on_manual_ones()
    {
        TaskAggregate task = DoneTask("https://github.com/x/y/pull/7");

        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "Unresolved review comments.",
            FollowUpKind.ReviewFeedback, automatic: true, Now, DomainId.New(),
            obstructionKey: "ReviewFeedback:thread-1", obstructionSummary: "the same 1 unresolved review thread(s)",
            knownHumanReviewThreadIds: ["thread-1"],
            knownPendingReviewRequestLogins: ["teammate"]));

        task.KnownHumanReviewThreadIds.Should().Equal("thread-1");
        task.KnownPendingReviewRequestLogins.Should().Equal("teammate");

        CompleteFollowUp(task);
        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "Human asked for another attempt.",
            FollowUpKind.ReviewFeedback, automatic: false, Now, DomainId.New()));

        task.KnownHumanReviewThreadIds.Should().BeEmpty("a manual reopen wipes the comparison points too");
        task.KnownPendingReviewRequestLogins.Should().BeEmpty();
    }

    /// <summary>
    /// The thread DETAIL beside those comparison points is a different fact and travels
    /// differently (task: a review-feedback follow-up never answers a human reviewer in the owner's
    /// name on its own): it is what the posting path refuses a decline on, so it survives the
    /// completion between two laps, and <c>h9k pr resolve</c> — which makes no provider read of its
    /// own — passes the aggregate's own copy back in rather than blinding the guard for the lap it
    /// is about to start. A reopen that genuinely carries nothing still records nothing.
    /// </summary>
    [Fact]
    public void Observed_human_thread_detail_survives_a_completion_and_a_manual_reopen_carries_it_back()
    {
        TaskAggregate task = DoneTask("https://github.com/x/y/pull/7");
        ReviewThreadReference[] observed =
            [new ReviewThreadReference("PRRT_1", "reviewer-c", "https://github.com/x/y/pull/7#discussion_r1")];

        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "Unresolved review comments.",
            FollowUpKind.ReviewFeedback, automatic: true, Now, DomainId.New(),
            knownHumanReviewThreadIds: ["PRRT_1"],
            humanReviewThreads: observed));

        task.KnownHumanReviewThreads.Should().BeEquivalentTo(observed);

        CompleteFollowUp(task);
        task.KnownHumanReviewThreads.Should().BeEquivalentTo(
            observed, "the observation outlives the lap it was made for — a thread's author does not change");

        // What PullRequestResolveCommand actually does: no provider read of its own, so it hands
        // the aggregate's own copy straight back.
        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "Human asked for another attempt.",
            FollowUpKind.ReviewFeedback, automatic: false, Now, DomainId.New(),
            humanReviewThreads: task.KnownHumanReviewThreads));

        task.KnownHumanReviewThreads.Should().BeEquivalentTo(
            observed, "the guard must not go dark on the one reopen route an operator drives by hand");

        CompleteFollowUp(task);
        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "Fix the checks.",
            FollowUpKind.FailingChecks, automatic: true, Now, DomainId.New()));

        task.KnownHumanReviewThreads.Should().BeEmpty(
            "a dispatch that observed no human thread records none — absence is not carried forward by accident");
    }

    /// <summary>
    /// The two lists name the same threads, so they clear together: a retry that opens a SECOND
    /// pull request resets the closeout state, and a reset that wiped the ids but kept the thread
    /// references carried PR#1's ids, authors, and links forward as observations about PR#2 —
    /// which <c>h9k pr resolve</c> would then hand to PR#2's own lap and <c>h9k task show</c>
    /// would link an operator to a thread on a closed pull request (independent pre-PR review,
    /// cycle 1, adversarial lens).
    /// </summary>
    [Fact]
    public void A_second_pull_request_resets_the_observed_thread_detail_with_its_ids()
    {
        TaskAggregate task = DoneTask("https://github.com/x/y/pull/7");

        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "Unresolved review comments.",
            FollowUpKind.ReviewFeedback, automatic: true, Now, DomainId.New(),
            knownHumanReviewThreadIds: ["PRRT_1"],
            humanReviewThreads:
            [
                new ReviewThreadReference("PRRT_1", "reviewer-c", "https://github.com/x/y/pull/7#discussion_r1"),
            ]));
        task.KnownHumanReviewThreads.Should().HaveCount(1);

        task.Apply(TaskDecider.Claim(task, DomainId.New(), Owner, DomainId.New(), Now));
        task.Apply(TaskDecider.Fail(task, task.CurrentRunId!.Value, "Follow-up push rejected.", Now));
        task.Apply(TaskDecider.Retry(
            task, task.CurrentRunId, "task/abc-branch", "Rebuilding on a fresh PR.", Now, DomainId.New()));
        task.Apply(TaskDecider.Claim(task, DomainId.New(), Owner, DomainId.New(), Now));
        task.Apply(TaskDecider.Complete(task, task.CurrentRunId!.Value, "https://github.com/x/y/pull/9", Now));

        task.KnownHumanReviewThreadIds.Should().BeEmpty();
        task.KnownHumanReviewThreads.Should().BeEmpty(
            "PR#7's threads are not observations about PR#9, and the two lists never diverge");
    }

    [Fact]
    public void Reopen_of_a_non_done_task_conflicts()
    {
        TaskAggregate task = ClaimedTask();

        Action act = () => TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", null,
            FollowUpKind.ReviewFeedback, automatic: false, Now, DomainId.New());

        act.Should().Throw<DomainConflictException>().WithMessage("*only a done task*");
    }

    [Fact]
    public void Reopen_without_a_pull_request_conflicts()
    {
        TaskAggregate task = DoneTask(pullRequestUrl: null);

        Action act = () => TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", null,
            FollowUpKind.ReviewFeedback, automatic: false, Now, DomainId.New());

        act.Should().Throw<DomainConflictException>().WithMessage("*no pull request*");
    }

    /// <summary>
    /// A pr-review task's PullRequestUrl names the pull request it reviewed, not one this
    /// platform ever opened or pushed to (AGENTS.md: it "never writes to the pull request or the
    /// remote in any form"). Reopening it would resume a `pr/&lt;n&gt;` branch that never existed
    /// and eventually run the remote branch-delete cleanup against that foreign number once it
    /// merges — h9k pr resolve's ordinary reach never applies here.
    /// </summary>
    [Fact]
    public void Reopen_of_a_done_pr_review_task_conflicts()
    {
        TaskAggregate task = DonePrReviewTask();

        Action act = () => TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", null,
            FollowUpKind.ReviewFeedback, automatic: false, Now, DomainId.New());

        act.Should().Throw<DomainConflictException>()
            .WithMessage("*no branch to resume*", "the task's PullRequestUrl names the PR it reviewed, not one it pushed to");
    }

    [Fact]
    public void Reopen_without_a_branch_fails_validation()
    {
        TaskAggregate task = DoneTask("https://github.com/x/y/pull/7");

        Action act = () => TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, branch: " ", null,
            FollowUpKind.ReviewFeedback, automatic: false, Now, DomainId.New());

        act.Should().Throw<DomainValidationException>().WithMessage("*branch*");
    }

    [Fact]
    public void Retry_of_a_failed_task_requeues_and_the_next_claim_moves_the_fencing_token()
    {
        TaskAggregate task = FailedTask();
        Guid failedRunId = task.CurrentRunId!.Value;

        TaskRetried retried = TaskDecider.Retry(
            task, failedRunId, "task/abc-branch", "Daemon push bug fixed; the work is intact.", Now, DomainId.New());
        task.Apply(retried);

        task.State.Should().Be(TaskState.Queued);
        task.RetryBranch.Should().Be("task/abc-branch", "the launcher resumes the failed run's branch when it survives");
        task.ClaimedByNodeId.Should().BeNull("a retried task is queued, and queued work is unclaimed");
        task.CurrentRunId.Should().BeNull();

        TaskClaimed claimed = TaskDecider.Claim(task, DomainId.New(), Owner, DomainId.New(), Now);
        claimed.LeaseGeneration.Should().Be(2, "a retry claim moves the fencing token like any other");

        task.Apply(claimed);
        task.Apply(TaskDecider.Complete(task, task.CurrentRunId!.Value, "https://github.com/x/y/pull/9", Now));
        task.RetryBranch.Should().BeNull("completion consumes the retry marker");
    }

    [Fact]
    public void Retry_without_a_run_record_carries_no_branch_so_the_run_starts_clean()
    {
        TaskAggregate task = FailedTask();

        task.Apply(TaskDecider.Retry(task, previousRunId: null, branch: null, "Retrying anyway.", Now, DomainId.New()));

        task.State.Should().Be(TaskState.Queued);
        task.RetryBranch.Should().BeNull("no observed branch means a clean start from the base branch");
    }

    [Fact]
    public void Retry_of_a_non_failed_task_conflicts()
    {
        TaskAggregate queued = QueuedTask();
        Action retryQueued = () => TaskDecider.Retry(queued, null, null, "reason", Now, DomainId.New());
        retryQueued.Should().Throw<DomainConflictException>().WithMessage("*only a failed task*");

        TaskAggregate abandoned = ClaimedTask();
        abandoned.Apply(TaskDecider.Abandon(abandoned, "not worth it", Now, DomainId.New()));
        Action retryAbandoned = () => TaskDecider.Retry(abandoned, null, null, "reason", Now, DomainId.New());
        retryAbandoned.Should().Throw<DomainConflictException>("Abandoned stays a dead end by design");
    }

    [Fact]
    public void Retry_without_a_reason_fails_validation()
    {
        TaskAggregate task = FailedTask();

        Action act = () => TaskDecider.Retry(task, task.CurrentRunId, "task/abc", reason: " ", Now, DomainId.New());

        act.Should().Throw<DomainValidationException>().WithMessage("*reason*");
    }

    [Fact]
    public void Failed_is_a_waypoint_and_only_done_and_abandoned_are_terminal()
    {
        FailedTask().State.IsTerminal.Should().BeFalse(
            "an unsolved problem is not an ending — Failed waits for a human (log #27)");
        TaskState.Done.IsTerminal.Should().BeTrue();
        TaskState.Abandoned.IsTerminal.Should().BeTrue();
    }

    [Fact]
    public void Fail_of_an_already_failed_task_stays_rejected()
    {
        TaskAggregate task = FailedTask();

        TaskDecider.CanFail(task).Should().BeFalse("the daemon's pre-check mirrors the guard");
        Action act = () => TaskDecider.Fail(task, DomainId.New(), "another failure", Now);
        act.Should().Throw<DomainConflictException>().WithMessage("*already Failed*");
    }

    [Fact]
    public void Fail_of_a_done_or_abandoned_task_still_conflicts()
    {
        TaskAggregate done = DoneTask("https://github.com/x/y/pull/7");
        Action failDone = () => TaskDecider.Fail(done, DomainId.New(), "too late", Now);
        failDone.Should().Throw<DomainConflictException>().WithMessage("*already Done*");

        TaskAggregate abandoned = ClaimedTask();
        abandoned.Apply(TaskDecider.Abandon(abandoned, "not worth it", Now, DomainId.New()));
        Action failAbandoned = () => TaskDecider.Fail(abandoned, DomainId.New(), "too late", Now);
        failAbandoned.Should().Throw<DomainConflictException>().WithMessage("*already Abandoned*");
    }

    [Fact]
    public void Resolve_of_a_failed_task_reaches_done_and_records_where_the_work_landed()
    {
        TaskAggregate task = FailedTask();

        TaskResolved resolved = TaskDecider.Resolve(
            task, "Work merged as PR #7; only the push step failed.",
            "https://github.com/x/y/pull/7", Now, DomainId.New());
        task.Apply(resolved);

        task.State.Should().Be(TaskState.Done);
        task.State.IsTerminal.Should().BeTrue("resolve is an explicit exit to an ending");
        task.PullRequestUrl.Should().Be("https://github.com/x/y/pull/7");
    }

    [Fact]
    public void Resolve_without_a_pull_request_keeps_the_one_already_on_the_stream()
    {
        TaskAggregate task = DoneTask("https://github.com/x/y/pull/7");
        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "CI checks failing.",
            FollowUpKind.FailingChecks, automatic: true, Now, DomainId.New()));
        task.Apply(TaskDecider.Claim(task, DomainId.New(), Owner, DomainId.New(), Now));
        task.Apply(TaskDecider.Fail(task, task.CurrentRunId!.Value, "Follow-up push rejected.", Now));

        task.Apply(TaskDecider.Resolve(task, "The follow-up's work is on the PR already.", null, Now, DomainId.New()));

        task.State.Should().Be(TaskState.Done);
        task.PullRequestUrl.Should().Be("https://github.com/x/y/pull/7", "resolve never erases what was observed");
        task.FollowUpBranch.Should().BeNull("resolution consumes the pending follow-up marker");
    }

    [Fact]
    public void Resolved_task_with_a_pull_request_can_reopen_for_closeout_like_any_done_task()
    {
        TaskAggregate task = FailedTask();
        task.Apply(TaskDecider.Resolve(
            task, "Merged by hand as PR #7.", "https://github.com/x/y/pull/7", Now, DomainId.New()));

        TaskReopened reopened = TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "Unresolved review comments",
            FollowUpKind.ReviewFeedback, automatic: false, Now, DomainId.New());

        reopened.Should().NotBeNull("a resolved task is Done like any other, PR levers included");
    }

    [Fact]
    public void Resolve_of_a_non_failed_task_conflicts()
    {
        TaskAggregate queued = QueuedTask();
        Action resolveQueued = () => TaskDecider.Resolve(queued, "reason", null, Now, DomainId.New());
        resolveQueued.Should().Throw<DomainConflictException>().WithMessage("*only a failed task*");

        TaskAggregate done = DoneTask("https://github.com/x/y/pull/7");
        Action resolveDone = () => TaskDecider.Resolve(done, "reason", null, Now, DomainId.New());
        resolveDone.Should().Throw<DomainConflictException>("a done task has nothing to resolve");

        TaskAggregate abandoned = ClaimedTask();
        abandoned.Apply(TaskDecider.Abandon(abandoned, "not worth it", Now, DomainId.New()));
        Action resolveAbandoned = () => TaskDecider.Resolve(abandoned, "reason", null, Now, DomainId.New());
        resolveAbandoned.Should().Throw<DomainConflictException>("Abandoned stays a dead end by design");
    }

    [Fact]
    public void Resolve_without_a_reason_fails_validation()
    {
        TaskAggregate task = FailedTask();

        Action act = () => TaskDecider.Resolve(task, reason: " ", null, Now, DomainId.New());

        act.Should().Throw<DomainValidationException>().WithMessage("*reason*");
    }

    [Fact]
    public void Abandon_of_a_failed_task_is_the_walk_away_exit()
    {
        TaskAggregate task = FailedTask();

        task.Apply(TaskDecider.Abandon(task, "not worth another run", Now, DomainId.New()));

        task.State.Should().Be(TaskState.Abandoned,
            "walking away from a failure is the human ending Abandoned exists for (log #27)");
    }

    [Fact]
    public void Abandon_consumes_the_pending_work_markers()
    {
        TaskAggregate task = DoneTask("https://github.com/x/y/pull/7");
        task.Apply(TaskDecider.Reopen(
            task, task.CurrentRunId!.Value, "task/abc", "CI checks failing.",
            FollowUpKind.FailingChecks, automatic: true, Now, DomainId.New()));

        task.Apply(TaskDecider.Abandon(task, "not worth fixing", Now, DomainId.New()));

        task.FollowUpBranch.Should().BeNull("an abandoned task has no follow-up run pending");
        task.FollowUpKind.Should().Be(FollowUpKind.Unknown);
    }

    [Fact]
    public void Abandon_after_a_retry_consumes_the_retry_marker()
    {
        TaskAggregate task = FailedTask();
        task.Apply(TaskDecider.Retry(
            task, task.CurrentRunId, "task/abc-branch", "One more attempt.", Now, DomainId.New()));

        task.Apply(TaskDecider.Abandon(task, "second thoughts", Now, DomainId.New()));

        task.RetryBranch.Should().BeNull("an abandoned task has no retry pending");
    }

    [Fact]
    public void Abandon_clears_the_pending_question_so_a_late_answer_cannot_resurrect_the_task()
    {
        TaskAggregate task = ClaimedTask();
        Guid questionId = DomainId.New();
        task.Apply(TaskDecider.Ask(task, questionId, task.CurrentRunId!.Value, "Which config wins?", Now));

        task.Apply(TaskDecider.Abandon(task, "no longer needed", Now, DomainId.New()));

        task.PendingQuestionId.Should().BeNull("Answer guards on the pending question, not on state");
        Action act = () => TaskDecider.Answer(task, questionId, "too late", Now, DomainId.New());
        act.Should().Throw<DomainConflictException>("Abandoned stays a dead end by design");
    }

    // Decisions Log #111, Brian's ruling 2026-08-30: h9k task set-session-cap is deliberately
    // state-agnostic, unlike Revise — it has to apply "even mid-run".

    [Fact]
    public void OverrideSessionCap_sets_the_cap_on_a_draft()
    {
        TaskAggregate task = DraftTask();

        TaskSessionCapOverridden overridden = TaskDecider.OverrideSessionCap(task, 1, Now, Owner);
        task.Apply(overridden);

        overridden.SessionCap.Should().Be(1);
        task.SessionCap.Should().Be(1);
    }

    [Fact]
    public void OverrideSessionCap_applies_while_the_tasks_run_is_live_unlike_revise()
    {
        TaskAggregate task = ClaimedTask();

        TaskSessionCapOverridden overridden = TaskDecider.OverrideSessionCap(task, 1, Now, Owner);
        task.Apply(overridden);

        task.SessionCap.Should().Be(1, "the cap can be set even while a run is live — a Draft-only "
            + "gate like Revise's would make h9k task set-session-cap useless for the case it exists for");
    }

    [Fact]
    public void OverrideSessionCap_refuses_a_cap_below_one()
    {
        TaskAggregate task = ClaimedTask();

        Action act = () => TaskDecider.OverrideSessionCap(task, 0, Now, Owner);

        act.Should().Throw<DomainValidationException>()
            .WithMessage("*at least 1*", "a cap of zero would dispatch nothing for the run's next session");
    }

    /// <summary>
    /// The public cap predicates exist for a caller holding a value that came from outside this
    /// install — a cap read off another install's task record — and they have to answer exactly
    /// what the setters enforce, or an adoption would degrade a cap the setter would have taken (or
    /// carry one it refuses, which is the wall this replaced: independent pre-PR review, cycle 1).
    /// </summary>
    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void IsUsableSessionCap_answers_exactly_what_OverrideSessionCap_enforces(int cap, bool usable)
    {
        TaskAggregate task = ClaimedTask();

        Action set = () => TaskDecider.OverrideSessionCap(task, cap, Now, Owner);

        TaskDecider.IsUsableSessionCap(cap).Should().Be(usable);
        if (usable)
        {
            set.Should().NotThrow();
        }
        else
        {
            set.Should().Throw<DomainValidationException>();
        }
    }

    [Theory]
    [InlineData(-1, false, false)]
    [InlineData(0, true, false)]
    [InlineData(1, true, true)]
    public void The_review_cap_predicates_answer_exactly_what_OverrideReviewCaps_enforces(
        int cap, bool usablePerRun, bool usableBudget)
    {
        TaskAggregate task = ClaimedTask();

        Action perRun = () => TaskDecider.OverrideReviewCaps(
            task, Optional<int?>.Of(cap), Optional<int?>.None, Optional<int?>.None, Optional<int?>.None,
            Now, Owner);
        Action budget = () => TaskDecider.OverrideReviewCaps(
            task, Optional<int?>.None, Optional<int?>.None, Optional<int?>.None, Optional<int?>.Of(cap),
            Now, Owner);

        TaskDecider.IsUsablePerRunReviewCap(cap).Should().Be(usablePerRun);
        TaskDecider.IsUsableLifetimeReviewCycleBudget(cap).Should().Be(usableBudget,
            "0 is a takeover lever on the three per-run caps and only an unreachable budget on this one");
        if (usablePerRun)
        {
            perRun.Should().NotThrow();
        }
        else
        {
            perRun.Should().Throw<DomainValidationException>();
        }

        if (usableBudget)
        {
            budget.Should().NotThrow();
        }
        else
        {
            budget.Should().Throw<DomainValidationException>();
        }
    }

    /// <summary>
    /// The recovery <c>TaskDetails.SessionCap</c>'s own doc already promised ("null means the
    /// node's global default decides") but no command could reach until this fix: once pinned, the
    /// override used to be permanent for the task's whole life (independent pre-PR review, cycle 1,
    /// adversarial lens).
    /// </summary>
    [Fact]
    public void OverrideSessionCap_can_be_cleared_back_to_the_nodes_global_default()
    {
        TaskAggregate task = ClaimedTask();
        task.Apply(TaskDecider.OverrideSessionCap(task, 1, Now, Owner));

        TaskSessionCapOverridden cleared = TaskDecider.OverrideSessionCap(task, null, Now, Owner);
        task.Apply(cleared);

        cleared.SessionCap.Should().BeNull();
        task.SessionCap.Should().BeNull("clearing the override returns the task to the node's global default");
    }

    [Fact]
    public void OverrideSessionCap_can_be_lowered_then_raised_and_the_latest_value_wins()
    {
        TaskAggregate task = ClaimedTask();

        task.Apply(TaskDecider.OverrideSessionCap(task, 1, Now, Owner));
        task.Apply(TaskDecider.OverrideSessionCap(task, 3, Now, Owner));

        task.SessionCap.Should().Be(3, "each override replaces the last, the same as a task's model override");
    }

    // idea 8c5993c5: replication scope — a fresh draft starts fleet, publishing sets team on its
    // own, share works on a draft as well as a published task, the pre-8c5993c5 set-private alias,
    // and the one-way rule once a task has reached team scope.

    [Fact]
    public void A_freshly_added_draft_starts_at_fleet_scope()
    {
        TaskAggregate task = DraftTask();

        task.Scope.Should().Be(ReplicationScope.Fleet, "the owner should be able to work a draft alone or within their fleet");
        task.IsPrivate.Should().BeFalse();
    }

    [Fact]
    public void A_draft_added_with_an_initial_scope_starts_there_so_an_evolved_private_task_stays_on_the_node()
    {
        TaskAdded privateDraft = TaskDecider.Add(
            DomainId.New(), DomainId.New(), objective: "Carry the words no further than they were allowed",
            acceptanceCriteria: ["it stays private"], TaskType.Feature,
            agentContext: null, constraints: null, externalReference: null,
            addedAt: Now, addedByOwnerId: DomainId.New(), initialScope: ReplicationScope.Private);

        privateDraft.InitialScope.Should().Be(ReplicationScope.Private);
    }

    [Fact]
    public void Publishing_sets_team_scope_unconditionally()
    {
        TaskAggregate task = PublishedTask();

        task.Scope.Should().Be(ReplicationScope.Team, "a published task is the door a task reaches team scope through");
    }

    [Fact]
    public void Publishing_sets_team_even_over_a_private_draft()
    {
        TaskAggregate task = DraftTask();
        task.Apply(TaskDecider.SetPrivate(task, isPrivate: true, Now, Owner));

        task.Apply(TaskDecider.Publish(task, TaskDependencyGraph.Empty, Now.AddMinutes(1), Owner));

        task.Scope.Should().Be(ReplicationScope.Team);
    }

    [Fact]
    public void Share_moves_a_draft_to_team_scope_without_publishing_it()
    {
        TaskAggregate task = DraftTask();

        task.Apply(TaskDecider.Share(task, Now, Owner)!);

        task.Scope.Should().Be(ReplicationScope.Team);
        task.State.Should().Be(TaskState.Draft, "sharing is not publishing — idea 18464daa's own use is sharing a draft for publish approval");
    }

    [Fact]
    public void Share_works_on_an_already_published_task_too_as_an_idempotent_no_op()
    {
        TaskAggregate task = PublishedTask();

        TaskScopeSet? set = TaskDecider.Share(task, Now, Owner);

        set.Should().BeNull("publish already set team, so sharing again is a no-op success rather than a refusal");
        task.Scope.Should().Be(ReplicationScope.Team);
    }

    [Fact]
    public void Set_private_on_is_sugar_for_private_scope_and_off_is_sugar_for_fleet_scope()
    {
        TaskAggregate task = DraftTask();

        task.Apply(TaskDecider.SetPrivate(task, isPrivate: true, Now, Owner));
        task.Scope.Should().Be(ReplicationScope.Private);
        task.IsPrivate.Should().BeTrue();

        task.Apply(TaskDecider.SetPrivate(task, isPrivate: false, Now.AddMinutes(1), Owner));
        task.Scope.Should().Be(ReplicationScope.Fleet, "off never jumps straight to team on its own");
    }

    [Fact]
    public void Team_scope_is_one_way_and_refuses_to_narrow_back_to_fleet_or_private()
    {
        TaskAggregate task = PublishedTask();

        Action toFleet = () => TaskDecider.SetScope(task, ReplicationScope.Fleet, Now, Owner);
        Action toPrivate = () => TaskDecider.SetPrivate(task, isPrivate: true, Now, Owner);

        toFleet.Should().Throw<DomainConflictException>().WithMessage("*one-way*");
        toPrivate.Should().Throw<DomainConflictException>().WithMessage("*one-way*");
    }

    [Fact]
    public void Setting_the_same_scope_again_is_refused_as_nothing_to_change()
    {
        TaskAggregate task = DraftTask();

        Action act = () => TaskDecider.SetScope(task, ReplicationScope.Fleet, Now, Owner);

        act.Should().Throw<DomainConflictException>().WithMessage("*already*");
    }

    [Fact]
    public void A_task_added_before_scope_existed_reads_team_when_not_private_and_private_when_it_was()
    {
        // idea 8c5993c5: existing items keep their current effective scope — a legacy add, with no
        // InitialScope recorded, was already fully team-visible under the old private flag alone.
        TaskAggregate neverPrivate = new();
        neverPrivate.Apply(new TaskAdded(
            DomainId.New(), DomainId.New(), "legacy task", ["it ships"], TaskType.Feature,
            AgentContext: null, Constraints: null, ExternalReference: null, AddedAt: Now, AddedByOwnerId: Owner));
        neverPrivate.Scope.Should().Be(ReplicationScope.Team);

        TaskAggregate onceMadePrivate = new();
        onceMadePrivate.Apply(new TaskAdded(
            DomainId.New(), DomainId.New(), "legacy private task", ["it ships"], TaskType.Feature,
            AgentContext: null, Constraints: null, ExternalReference: null, AddedAt: Now, AddedByOwnerId: Owner));
        onceMadePrivate.Apply(new TaskPrivacySet(onceMadePrivate.Id, IsPrivate: true, Now, Owner));
        onceMadePrivate.Scope.Should().Be(ReplicationScope.Private);
    }

    [Fact]
    public void A_scope_widen_applied_before_its_own_add_is_never_narrowed_back_down()
    {
        // independent pre-PR review, idea 19489eff, cycle 11, conformance, high: a replicated
        // stream can apply TaskAdded after TaskScopeSet for the same task when the two arrive at
        // a node through different relays. TaskAdded's own InitialScope must never undo a widen
        // that was already applied — it only ever supplies the starting point.
        Guid taskId = DomainId.New();
        TaskAggregate task = new();
        task.Apply(new TaskScopeSet(taskId, ReplicationScope.Team, Now, Owner));

        task.Apply(new TaskAdded(
            taskId, DomainId.New(), "out-of-order task", ["it ships"], TaskType.Feature,
            AgentContext: null, Constraints: null, ExternalReference: null, AddedAt: Now.AddSeconds(1),
            AddedByOwnerId: Owner, StartsAsDraft: true, InitialScope: ReplicationScope.Fleet));

        task.Scope.Should().Be(
            ReplicationScope.Team, "the earlier-applied widen must survive a later-processed add that only ever knew about Fleet");
    }

    private static TaskAggregate FailedTask()
    {
        TaskAggregate task = ClaimedTask();
        task.Apply(TaskDecider.Fail(task, task.CurrentRunId!.Value, "Push rejected: branch was rebased.", Now));
        return task;
    }

    private static TaskAggregate DoneTask(string? pullRequestUrl)
    {
        TaskAggregate task = ClaimedTask();
        task.Apply(TaskDecider.Complete(task, task.CurrentRunId!.Value, pullRequestUrl, Now));
        return task;
    }

    private static TaskAggregate DonePrReviewTask()
    {
        TaskAggregate task = ClaimedPrReviewTask();
        task.Apply(TaskDecider.Complete(task, task.CurrentRunId!.Value, "https://github.com/acme/widgets/pull/7", Now));
        return task;
    }

    /// <summary>A pr-review task claimed at generation 1 — where the automated review, or a reviewer's own lap, takes over.</summary>
    private static TaskAggregate ClaimedPrReviewTask()
    {
        TaskAggregate task = new();
        task.Apply(TaskDecider.Add(
            DomainId.New(), DomainId.New(), "Review the widgets PR", ["The findings report is accurate"],
            TaskType.PrReview, agentContext: null, constraints: null,
            externalReference: new ExternalReference(WorkItemProvider.GitHubPullRequest, "acme/widgets#7"),
            addedAt: Now, addedByOwnerId: Owner));
        task.Apply(TaskDecider.Publish(task, TaskDependencyGraph.Empty, Now, Owner));
        task.Apply(TaskDecider.Assign(task, Owner, [], Now, Owner));
        task.Apply(TaskDecider.Claim(task, DomainId.New(), Owner, DomainId.New(), Now));
        return task;
    }

    // ── LeaveHandoff (idea 202383dc, item 3) ────────────────────────────────────────────────────

    [Fact]
    public void LeaveHandoff_by_the_holder_appends_the_note_the_author_and_the_time()
    {
        TaskAggregate task = ClaimedTask();

        TaskHandoffNoted noted = TaskDecider.LeaveHandoff(
            task, "Migration script drafted but untested.", NodeA, "owner-fingerprint", Now);

        noted.Id.Should().Be(task.Id);
        noted.Note.Should().Be("Migration script drafted but untested.");
        noted.AuthorNodeId.Should().Be(NodeA);
        noted.AuthorOwnerRootFingerprint.Should().Be("owner-fingerprint");
        noted.NotedAt.Should().Be(Now);

        task.Apply(noted);
        task.HandoffNote.Should().Be("Migration script drafted but untested.");
        task.HandoffNoteAuthorNodeId.Should().Be(NodeA);
        task.HandoffNoteAuthorOwnerRootFingerprint.Should().Be("owner-fingerprint");
        task.HandoffNoteAt.Should().Be(Now);
    }

    [Fact]
    public void LeaveHandoff_refuses_a_node_that_is_not_the_holder_and_names_the_holder()
    {
        TaskAggregate task = ClaimedTask();
        Guid otherNode = DomainId.New();

        Action act = () => TaskDecider.LeaveHandoff(task, "Not yours to note.", otherNode, "other-fingerprint", Now);

        act.Should().Throw<DomainConflictException>()
            .WithMessage($"*{DomainId.Short(NodeA)}*", "the refusal names the actual holder");
    }

    [Fact]
    public void LeaveHandoff_refuses_when_nobody_holds_the_task()
    {
        TaskAggregate task = QueuedTask();

        Action act = () => TaskDecider.LeaveHandoff(task, "Nobody holds this yet.", NodeA, "owner-fingerprint", Now);

        act.Should().Throw<DomainConflictException>().WithMessage("*no node*");
    }

    [Fact]
    public void LeaveHandoff_bounds_an_over_long_note()
    {
        TaskAggregate task = ClaimedTask();
        string overLong = new('x', TaskDecider.MaxHandoffNoteLength + 500);

        TaskHandoffNoted noted = TaskDecider.LeaveHandoff(task, overLong, NodeA, "owner-fingerprint", Now);

        noted.Note.Length.Should().BeLessThan(overLong.Length);
        noted.Note.Should().Contain($"Truncated at {TaskDecider.MaxHandoffNoteLength} characters");
    }

    // ── TakeOver (idea 202383dc, item 4) ────────────────────────────────────────────────────────

    [Fact]
    public void TakeOver_records_the_previous_holder_the_new_one_the_reason_and_the_time()
    {
        TaskAggregate task = ClaimedTask();
        Guid newHolderNodeId = DomainId.New();
        Guid newHolderOwnerId = DomainId.New();

        TaskHolderTakenOver takenOver = TaskDecider.TakeOver(
            task, newHolderNodeId, newHolderOwnerId, "new-owner-fingerprint",
            "Node has been offline for six hours.", newHolderOwnerId, Now);

        takenOver.Id.Should().Be(task.Id);
        takenOver.PreviousHolderNodeId.Should().Be(NodeA);
        takenOver.NewHolderNodeId.Should().Be(newHolderNodeId);
        takenOver.NewHolderOwnerId.Should().Be(newHolderOwnerId);
        takenOver.NewHolderOwnerRootFingerprint.Should().Be("new-owner-fingerprint");
        takenOver.Reason.Should().Be("Node has been offline for six hours.");
        takenOver.TakenByOwnerId.Should().Be(newHolderOwnerId);
        takenOver.TakenAt.Should().Be(Now);
    }

    [Fact]
    public void TakeOver_refuses_a_reason_that_is_blank()
    {
        TaskAggregate task = ClaimedTask();

        Action act = () => TaskDecider.TakeOver(task, DomainId.New(), DomainId.New(), null, "   ", Owner, Now);

        act.Should().Throw<DomainValidationException>().WithMessage("*reason*");
    }

    [Fact]
    public void TakeOver_refuses_a_task_with_no_current_holder()
    {
        TaskAggregate task = QueuedTask();

        Action act = () => TaskDecider.TakeOver(task, DomainId.New(), DomainId.New(), null, "Absent.", Owner, Now);

        act.Should().Throw<DomainConflictException>().WithMessage("*no current holder*");
    }

    [Fact]
    public void Apply_TakeOver_moves_the_holder_reassigns_the_owner_and_lands_the_task_back_on_queued()
    {
        TaskAggregate task = ClaimedTask();
        Guid newHolderNodeId = DomainId.New();
        Guid newHolderOwnerId = DomainId.New();
        TaskHolderTakenOver takenOver = TaskDecider.TakeOver(
            task, newHolderNodeId, newHolderOwnerId, "new-owner-fingerprint", "Absent for six hours.", newHolderOwnerId, Now);

        task.Apply(takenOver);

        task.HolderNodeId.Should().Be(newHolderNodeId, "the forced write jumps straight to the new node, ahead of any claim on its side");
        task.HolderOwnerRootFingerprint.Should().Be("new-owner-fingerprint");
        task.HolderSince.Should().Be(Now);
        task.AssignedOwnerId.Should().Be(newHolderOwnerId, "the taker's own node claims only its own owner's work (Decisions Log #34)");
        task.State.Should().Be(TaskState.Queued, "cleared back to Queued so the taker's ordinary dispatch sweep can claim it");
        task.ClaimedByNodeId.Should().BeNull();
        task.CurrentRunId.Should().BeNull();
        task.InteractiveModeEnabled.Should().BeFalse("an explicit override is the human's own act of returning the task to the machine (R6)");
        task.TakenOverFromNodeId.Should().Be(NodeA);
        task.TakenOverReason.Should().Be("Absent for six hours.");
        task.TakenOverByOwnerId.Should().Be(newHolderOwnerId);
        task.TakenOverAt.Should().Be(Now);
        task.ResumedAfterHolderChange.Should().BeTrue("a takeover is always a cross-node handoff");
    }

    [Fact]
    public void Apply_TakeOver_clears_an_outstanding_take_request_against_the_previous_holder()
    {
        TaskAggregate task = ClaimedTask();
        Guid requesterNodeId = DomainId.New();
        Guid requesterOwnerId = DomainId.New();
        TaskTakeRequested requested = TaskDecider.RequestTake(
            task, requesterNodeId, requesterOwnerId, "requester-fingerprint", "Picking this back up.", Now);
        task.Apply(requested);

        Guid newHolderNodeId = DomainId.New();
        Guid newHolderOwnerId = DomainId.New();
        TaskHolderTakenOver takenOver = TaskDecider.TakeOver(
            task, newHolderNodeId, newHolderOwnerId, "new-owner-fingerprint", "Absent for six hours.", newHolderOwnerId, Now);

        task.Apply(takenOver);

        task.PendingTakeRequestedByNodeId.Should().BeNull("a forced takeover answers any outstanding cooperative-take request the same way a grant or refusal does");
        task.PendingTakeRequestedByOwnerId.Should().BeNull();
        task.PendingTakeRequestedByOwnerFingerprint.Should().BeNull();
        task.PendingTakeReason.Should().BeNull();
        task.PendingTakeRequestedAt.Should().BeNull();
    }

    // ── Cooperative take (idea 202383dc, item 5) ────────────────────────────────────────────────

    [Fact]
    public void RequestTake_records_the_requester_the_reason_and_the_time()
    {
        TaskAggregate task = ClaimedTask();
        Guid requesterNodeId = DomainId.New();
        Guid requesterOwnerId = DomainId.New();

        TaskTakeRequested requested = TaskDecider.RequestTake(
            task, requesterNodeId, requesterOwnerId, "requester-fingerprint", "Picking this back up.", Now,
            "requester-tracker-identity");

        requested.Id.Should().Be(task.Id);
        requested.RequesterNodeId.Should().Be(requesterNodeId);
        requested.RequesterOwnerId.Should().Be(requesterOwnerId);
        requested.RequesterOwnerFingerprint.Should().Be("requester-fingerprint");
        requested.Reason.Should().Be("Picking this back up.");
        requested.RequestedAt.Should().Be(Now);
        requested.RequesterTrackerIdentity.Should().Be("requester-tracker-identity");
    }

    [Fact]
    public void RequestTake_refuses_a_task_with_no_current_holder()
    {
        TaskAggregate task = QueuedTask();

        Action act = () => TaskDecider.RequestTake(task, DomainId.New(), DomainId.New(), null!, "Why", Now);

        act.Should().Throw<DomainConflictException>().WithMessage("*no ledger holder*");
    }

    [Fact]
    public void RequestTake_refuses_asking_the_node_that_already_holds_it()
    {
        TaskAggregate task = ClaimedTask();

        Action act = () => TaskDecider.RequestTake(task, NodeA, DomainId.New(), null!, "Why", Now);

        act.Should().Throw<DomainConflictException>().WithMessage("*already held by this node*");
    }

    [Fact]
    public void RequestTake_refuses_a_blank_reason()
    {
        TaskAggregate task = ClaimedTask();

        Action act = () => TaskDecider.RequestTake(task, DomainId.New(), DomainId.New(), null!, "   ", Now);

        act.Should().Throw<DomainValidationException>().WithMessage("*reason*");
    }

    [Fact]
    public void Apply_TaskTakeRequested_parks_the_request_on_the_aggregate()
    {
        TaskAggregate task = ClaimedTask();
        Guid requesterNodeId = DomainId.New();
        Guid requesterOwnerId = DomainId.New();
        TaskTakeRequested requested = TaskDecider.RequestTake(
            task, requesterNodeId, requesterOwnerId, "requester-fingerprint", "Picking this back up.", Now);

        task.Apply(requested);

        task.PendingTakeRequestedByNodeId.Should().Be(requesterNodeId);
        task.PendingTakeRequestedByOwnerId.Should().Be(requesterOwnerId);
        task.PendingTakeRequestedByOwnerFingerprint.Should().Be("requester-fingerprint");
        task.PendingTakeReason.Should().Be("Picking this back up.");
        task.PendingTakeRequestedAt.Should().Be(Now);
    }

    [Fact]
    public void GrantTake_releases_the_holder_naming_the_requester()
    {
        TaskAggregate task = ClaimedTask();
        Guid requesterNodeId = DomainId.New();
        Guid requesterOwnerId = DomainId.New();

        TaskHolderReleased granted = TaskDecider.GrantTake(task, requesterNodeId, requesterOwnerId, Now);

        granted.Id.Should().Be(task.Id);
        granted.ReleasedAt.Should().Be(Now);
        granted.GrantedToNodeId.Should().Be(requesterNodeId);
        granted.GrantedToOwnerId.Should().Be(requesterOwnerId);
        granted.GrantedToOwnerFingerprint.Should().BeNull("nothing was ever asked for on this aggregate, so there is no verified fingerprint to carry");
    }

    [Fact]
    public void GrantTake_carries_the_pending_requests_own_verified_fingerprint()
    {
        // idea 20723ef8: ClaimRequestWatchLoop.IsRequesterOwnerVerified already checked this exact
        // fingerprint against the ledger's own trust chain before TaskTakeRequested was ever
        // appended — GrantTake carries it forward rather than taking a fresh, re-trustable value.
        TaskAggregate task = ClaimedTask();
        Guid requesterNodeId = DomainId.New();
        Guid requesterOwnerId = DomainId.New();
        task.Apply(TaskDecider.RequestTake(task, requesterNodeId, requesterOwnerId, "requester-fingerprint", "Why", Now));

        TaskHolderReleased granted = TaskDecider.GrantTake(task, requesterNodeId, requesterOwnerId, Now);

        granted.GrantedToOwnerFingerprint.Should().Be("requester-fingerprint");
    }

    [Fact]
    public void GrantTake_refuses_a_task_with_no_current_holder()
    {
        TaskAggregate task = QueuedTask();

        Action act = () => TaskDecider.GrantTake(task, DomainId.New(), DomainId.New(), Now);

        act.Should().Throw<DomainConflictException>().WithMessage("*no current holder*");
    }

    [Fact]
    public void Apply_GrantTake_reassigns_the_owner_and_lands_the_task_back_on_queued()
    {
        TaskAggregate task = ClaimedTask();
        Guid requesterNodeId = DomainId.New();
        Guid requesterOwnerId = DomainId.New();
        TaskHolderReleased granted = TaskDecider.GrantTake(task, requesterNodeId, requesterOwnerId, Now);

        task.Apply(granted);

        task.HolderNodeId.Should().BeNull("a grant is an ordinary release — the requester claims through the ordinary lock");
        task.AssignedOwnerId.Should().Be(requesterOwnerId, "the requester's own node claims only its own owner's work (Decisions Log #34)");
        task.AssignedOwnerFingerprint.Should().BeNull(
            "nothing was ever asked for on this aggregate, so GrantTake carried no verified fingerprint forward — " +
            "the same shape an event built without the field (the pre-existing four-argument constructor) replays as");
        task.State.Should().Be(TaskState.Queued);
        task.ClaimedByNodeId.Should().BeNull();
        task.CurrentRunId.Should().BeNull();
        task.LastGrantedToOwnerId.Should().Be(requesterOwnerId);
        task.LastGrantedAt.Should().Be(Now);
    }

    [Fact]
    public void Apply_GrantTake_records_the_verified_fingerprint_separately_from_the_self_declared_guid()
    {
        // The adversarial scenario itself (idea 20723ef8, closing independent pre-PR review, cycle
        // 6, adversarial lens, medium): a vouched requester's own true, now-verified fingerprint
        // arrives alongside a self-declared Guid naming a different real owner entirely. This
        // aggregate has no way to verify a foreign owner's Guid on its own — Owner events never
        // replicate, so no node can check a Guid it does not itself own — so AssignedOwnerId still
        // reflects exactly what the event self-declared, the same as every other door onto it
        // (TaskAssigned, TaskHolderTakenOver). What actually decides whose task this is downstream
        // is AssignedOwnerFingerprint: DispatchEngine.IsGrantedToThisOwner compares it against each
        // reading node's own owner fingerprint, never the bare Guid.
        TaskAggregate task = ClaimedTask();
        Guid requesterNodeId = DomainId.New();
        Guid forgedOwnerId = DomainId.New();
        task.Apply(TaskDecider.RequestTake(task, requesterNodeId, forgedOwnerId, "attacker-true-fingerprint", "Why", Now));

        task.Apply(TaskDecider.GrantTake(task, requesterNodeId, forgedOwnerId, Now));

        task.AssignedOwnerId.Should().Be(forgedOwnerId, "the aggregate itself cannot verify a foreign owner's Guid");
        task.AssignedOwnerFingerprint.Should().Be(
            "attacker-true-fingerprint", "this is the fact DispatchEngine's own claim gate actually trusts");
    }

    [Fact]
    public void A_cooperative_grants_fingerprint_does_not_survive_a_later_ordinary_reassignment()
    {
        // Blast-radius check (idea 20723ef8, widened by idea f72138e1): once AssignedOwnerFingerprint
        // exists at all, every other door onto AssignedOwnerId must supersede it with its own value
        // rather than carry the old one forward, or a stale fingerprint from an earlier grant could
        // misdescribe a later, unrelated assignment DispatchEngine's own claim gate has no reason to
        // distrust. An ordinary reassignment carries its own fingerprint now (idea f72138e1), so the
        // realistic case is a fresh value landing, not merely a clear.
        TaskAggregate task = ClaimedTask();
        Guid requesterNodeId = DomainId.New();
        Guid requesterOwnerId = DomainId.New();
        task.Apply(TaskDecider.RequestTake(task, requesterNodeId, requesterOwnerId, "requester-fingerprint", "Why", Now));
        task.Apply(TaskDecider.GrantTake(task, requesterNodeId, requesterOwnerId, Now));
        task.AssignedOwnerFingerprint.Should().Be("requester-fingerprint", "sanity: the grant above must have recorded one");

        task.Apply(TaskDecider.Unassign(task, "reassigning", leaseHeld: false, Now, Owner));
        task.Apply(TaskDecider.Assign(
            task, Owner, [], Now, Owner, assignedOwnerRootFingerprint: "reassignment-fingerprint"));

        task.AssignedOwnerFingerprint.Should().Be(
            "reassignment-fingerprint",
            "a fresh assignment's own fingerprint replaces the previous grant's, never carrying the old one forward");
    }

    [Fact]
    public void Apply_GrantTake_clears_a_pending_request()
    {
        TaskAggregate task = ClaimedTask();
        Guid requesterNodeId = DomainId.New();
        Guid requesterOwnerId = DomainId.New();
        task.Apply(TaskDecider.RequestTake(task, requesterNodeId, requesterOwnerId, "fp", "Why", Now));

        task.Apply(TaskDecider.GrantTake(task, requesterNodeId, requesterOwnerId, Now));

        task.PendingTakeRequestedByNodeId.Should().BeNull();
        task.PendingTakeReason.Should().BeNull();
    }

    [Fact]
    public void Apply_TaskHolderReleased_with_no_grantee_never_touches_assignment_or_state()
    {
        TaskAggregate task = ClaimedTask();

        task.Apply(TaskDecider.ReleaseHolder(task, Now));

        task.HolderNodeId.Should().BeNull();
        task.AssignedOwnerId.Should().Be(Owner, "an ordinary release carries no destination and must not reassign or requeue");
        task.State.Should().Be(TaskState.Claimed, "an ordinary release is orthogonal to lifecycle state");
    }

    [Fact]
    public void RefuseTake_records_the_requester_and_the_reason()
    {
        TaskAggregate task = ClaimedTask();
        Guid requesterNodeId = DomainId.New();
        Guid requesterOwnerId = DomainId.New();

        TaskTakeRefused refused = TaskDecider.RefuseTake(
            task, requesterNodeId, requesterOwnerId, "A run is live for this task.", Now);

        refused.Id.Should().Be(task.Id);
        refused.RequesterNodeId.Should().Be(requesterNodeId);
        refused.RequesterOwnerId.Should().Be(requesterOwnerId);
        refused.Reason.Should().Be("A run is live for this task.");
        refused.RefusedAt.Should().Be(Now);
    }

    [Fact]
    public void RefuseTake_refuses_a_blank_reason()
    {
        TaskAggregate task = ClaimedTask();

        Action act = () => TaskDecider.RefuseTake(task, DomainId.New(), DomainId.New(), "   ", Now);

        act.Should().Throw<DomainValidationException>().WithMessage("*reason*");
    }

    [Fact]
    public void Apply_RefuseTake_leaves_the_holder_and_claim_untouched_but_clears_the_pending_request()
    {
        TaskAggregate task = ClaimedTask();
        Guid requesterNodeId = DomainId.New();
        Guid requesterOwnerId = DomainId.New();
        task.Apply(TaskDecider.RequestTake(task, requesterNodeId, requesterOwnerId, "fp", "Why", Now));

        task.Apply(TaskDecider.RefuseTake(task, requesterNodeId, requesterOwnerId, "A run is live.", Now));

        task.HolderNodeId.Should().Be(NodeA, "a refusal changes nothing about who holds the task");
        task.State.Should().Be(TaskState.Claimed);
        task.PendingTakeRequestedByNodeId.Should().BeNull();
        task.LastTakeRefusedRequesterOwnerId.Should().Be(requesterOwnerId);
        task.LastTakeRefusedReason.Should().Be("A run is live.");
        task.LastTakeRefusedAt.Should().Be(Now);
    }

    /// <summary>
    /// The owner these helpers assign to. Assignment is the dispatch trigger and the claim
    /// guard reads it (Decisions Log #34), so a task only reaches Queued through a named owner.
    /// </summary>
    private static readonly Guid Owner = DomainId.New();

    /// <summary>
    /// The claiming node <see cref="ClaimedTask"/> and <see cref="CompleteFollowUp"/> share — a
    /// stable id, not a fresh <see cref="DomainId.New"/> per call, because the obstruction-lap
    /// reset in <c>Apply(TaskClaimed)</c> now keys on <see cref="TaskAggregate.HolderNodeId"/>
    /// (idea 202383dc, A3b): a follow-up claim standing in for the SAME node's own automatic
    /// reclaim has to carry that node's own id forward, or every helper-driven follow-up in this
    /// file would misread as a cross-node handoff and reset counters these tests mean to keep
    /// accumulating (window ruling, this branch's fix cycle).
    /// </summary>
    private static readonly Guid NodeA = DomainId.New();

    private static TaskAggregate DraftTask(params Guid[] blockedBy)
    {
        TaskAggregate task = new();
        task.Apply(TaskDecider.Add(
            DomainId.New(), DomainId.New(), "Add rate limiting to auth endpoints",
            ["429 returned past the limit", "tests cover the limiter"], TaskType.Feature,
            agentContext: null, constraints: null, externalReference: null,
            addedAt: Now, addedByOwnerId: Owner, blockedBy: blockedBy));
        return task;
    }

    private static TaskAggregate PublishedTask(TaskDependencyGraph? graph = null)
    {
        TaskAggregate task = DraftTask();
        task.Apply(TaskDecider.Publish(task, graph ?? TaskDependencyGraph.Empty, Now, Owner));
        return task;
    }

    private static TaskAggregate QueuedTask()
    {
        TaskAggregate task = PublishedTask();
        task.Apply(TaskDecider.Assign(task, Owner, [], Now, Owner));
        return task;
    }

    private static TaskAggregate BlockedTask()
    {
        Guid blockerId = DomainId.New();
        TaskDependency blocker = new(
            blockerId, "A blocker still running", TaskState.Claimed, IsClosedOut: false,
            CurrentRunState: null, PullRequestUrl: null, TaskType.Chore, []);
        TaskAggregate task = DraftTask(blockerId);
        task.Apply(TaskDecider.Publish(task, new TaskDependencyGraph([blocker]), Now, Owner));
        task.Apply(TaskDecider.Assign(task, Owner, [blocker], Now, Owner));
        return task;
    }

    private static TaskAggregate ClaimedTask()
    {
        TaskAggregate task = QueuedTask();
        task.Apply(TaskDecider.Claim(task, NodeA, Owner, DomainId.New(), Now));
        return task;
    }

    /// <summary>
    /// A Blocked task claimed anyway through h9k task start's own override
    /// (--acknowledge-unmet-dependencies): Claimed, but still carrying its one open blocker in
    /// UnmetDependencies, because ClaimDeliberately never clears it — only Assign does.
    /// </summary>
    private static TaskAggregate DeliberatelyClaimedBlockedTask(out Guid blockerId)
    {
        TaskAggregate task = BlockedTask();
        blockerId = task.UnmetDependencies.Single();
        task.Apply(TaskDecider.ClaimDeliberately(
            task, Owner, DomainId.New(), Now, dependencyOverrideAcknowledged: true));
        return task;
    }

    private static TaskAggregate InteractivelyClaimedTask()
    {
        TaskAggregate task = QueuedTask();
        task.Apply(TaskDecider.ClaimInteractively(task, Owner, DomainId.New(), Now));
        return task;
    }
}
