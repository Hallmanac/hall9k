using FluentAssertions;
using Hall9k.Cli.Commands;
using Hall9k.Domain.Features.AutoPrReview;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Infrastructure.Ids;
using Spectre.Console;
using Xunit;

namespace Hall9k.Tests.Cli;

/// <summary>
/// The two rows Decisions Log #161 requires of <c>h9k status</c>, in the words an operator
/// actually reads: a needs-you row wherever nothing started and the operator has to act, and an
/// informational row wherever the daemon is already doing the work — never needs-you there,
/// because a busy login must not be nagged for a review a task is already running. Also the
/// always-printed per-project setting line, and <c>h9k project show</c>'s own row, both of which
/// exist because the origin incident (2026-09-08) was an invisible state rather than a wrong one.
/// </summary>
public sealed class ReviewRequestRowTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 8, 16, 0, 0, TimeSpan.Zero);

    [Fact]
    public void An_off_project_asks_the_operator_and_names_both_commands()
    {
        ReviewRequestRow row = ReviewRequestPane.Compose(
            Observed(ReviewRequestOutcome.HeldSettingOff, Now.AddMinutes(-5)),
            "sample-project",
            new AutoPrReviewSetting(AutoPrReviewSpeed.Off, Recorded: true),
            covering: null,
            Now);

        row.NeedsYou.Should().BeTrue("the operator is the only one who can act on it");
        row.Markup.Should().Contain("a review of acme/widgets#2033 was requested of brian");
        row.Markup.Should().Contain("auto pr-review is off here");
        row.Markup.Should().Contain("h9k task add --project sample-project --from-pr 2033");
        row.Markup.Should().Contain("h9k project set sample-project --auto-pr-review normal");
    }

    private static readonly AutoPrReviewSetting OffOnThisNode =
        new(AutoPrReviewSpeed.Normal, Recorded: false, OnHere: false, HereRecorded: true);

    [Fact]
    public void A_request_held_off_on_this_node_asks_the_operator_and_names_the_switch_not_the_team_speed()
    {
        ReviewRequestRow row = ReviewRequestPane.Compose(
            Observed(ReviewRequestOutcome.HeldOffOnThisNode, Now.AddMinutes(-5)),
            "sample-project", OffOnThisNode, covering: null, Now);

        row.NeedsYou.Should().BeTrue();
        row.Markup.Should().Contain("auto pr-review is off on this node");
        row.Markup.Should().Contain("h9k task add --project sample-project --from-pr 2033");
        row.Markup.Should().Contain("h9k project set sample-project --auto-pr-review-here on");
        row.Markup.Should().NotContain("--auto-pr-review normal", "the team speed is already on");
    }

    /// <summary>Re-graded at render: a row recorded while the node was on reads off once the switch is turned off.</summary>
    [Fact]
    public void A_row_recorded_while_on_reads_off_on_this_node_once_the_switch_is_off()
    {
        ReviewRequestRow row = ReviewRequestPane.Compose(
            Observed(ReviewRequestOutcome.HeldMintCapReached, Now.AddMinutes(-5)),
            "sample-project", OffOnThisNode, covering: null, Now);

        row.NeedsYou.Should().BeTrue();
        row.Markup.Should().Contain("auto pr-review is off on this node");
    }

    [Fact]
    public void A_closed_covering_task_says_nothing_new_starts_here_while_the_node_is_off()
    {
        ReviewRequestRow row = ReviewRequestPane.Compose(
            Observed(ReviewRequestOutcome.AlreadyCovered, Now.AddMinutes(-5)), "sample-project", OffOnThisNode,
            new CoveringReview(DomainId.New(), Live: false, "Done", AutoCreated: false, GateParked: false), Now);

        row.Markup.Should().Contain("nothing new starts on its own here: auto pr-review is off on this node");
    }

    [Fact]
    public void A_mention_held_off_on_this_node_asks_the_operator_and_says_it_is_never_retried()
    {
        ReviewRequestRow row = ReviewRequestPane.ComposeMentionRow(
            ObservedMention("HeldOffOnThisNode"), "sample-project", covering: null);

        row.NeedsYou.Should().BeTrue();
        row.Markup.Should().Contain("while auto pr-review was off on this node");
        row.Markup.Should().Contain("never retried");
        row.Markup.Should().Contain("h9k task add --project sample-project --from-pr 2033");
    }

    [Fact]
    public void The_status_setting_line_reads_off_on_this_node_beside_the_team_speed()
    {
        IReadOnlyList<string> lines = ReviewRequestPane.SettingLines([("sample-project", OffOnThisNode)]);

        lines.Should().ContainSingle().Which.Should().Contain("off on this node")
            .And.Contain("team normal (default); this node off (explicit)")
            .And.Contain("h9k project set sample-project --auto-pr-review-here on")
            .And.NotContain("--auto-pr-review normal");
        ReviewRequestPane.SettingLines([("sample-project", AutoPrReviewSetting.Unrecorded)]).Single()
            .Should().Contain("team normal (default); this node on (default)");
    }

    [Fact]
    public void The_project_show_row_states_the_team_speed_and_this_nodes_switch_side_by_side()
    {
        string onByDefault = ProjectShowCommand.AutoPrReviewRow(Project(), AutoPrReviewSetting.Unrecorded);
        onByDefault.Should().Contain("team normal").And.Contain("this node on")
            .And.Contain("h9k project set sample-project --auto-pr-review-here off");

        string offHere = ProjectShowCommand.AutoPrReviewRow(Project(), OffOnThisNode);
        offHere.Should().Contain("team normal").And.Contain("this node off").And.Contain("explicit")
            .And.Contain("off here").And.Contain("h9k project set sample-project --auto-pr-review-here on");

        Rendered(offHere).Should().Contain("this node off");
        Rendered(onByDefault).Should().Contain("this node on");
        Rendered(ProjectShowCommand.AutoPrReviewRow(
            Project(), new AutoPrReviewSetting(AutoPrReviewSpeed.Off, Recorded: true))).Should().Contain("team off");
        Rendered(ReviewRequestPane.SettingLines([("sample-project [beta]", OffOnThisNode)]).Single())
            .Should().Contain("off on this node");
        Rendered(ReviewRequestPane.Compose(
            Observed(ReviewRequestOutcome.HeldOffOnThisNode, Now.AddMinutes(-5)),
            "sample-project [beta]", OffOnThisNode, covering: null, Now).Markup).Should().Contain("off on this node");
        Rendered(ReviewRequestPane.ComposeMentionRow(
            ObservedMention("HeldOffOnThisNode"), "sample-project [beta]", covering: null).Markup)
            .Should().Contain("off on this node");
    }

    [Fact]
    public void A_request_held_for_a_fleet_peer_is_informational_and_names_the_leader_and_when_the_hold_ends()
    {
        Guid leader = Guid.Parse("01a00d41-0000-7000-8000-000000000001");
        DateTimeOffset endsAt = Now.AddMinutes(4);
        ObservedReviewRequest held = Observed(ReviewRequestOutcome.HeldForPeer, Now.AddMinutes(-1));
        held.HoldLeaderNodeId = leader;
        held.HoldEndsAt = endsAt;

        ReviewRequestRow row = ReviewRequestPane.Compose(
            held, "sample-project", AutoPrReviewSetting.Unrecorded, covering: null, Now, holdLeaderName: "the-mac");

        row.NeedsYou.Should().BeFalse("the daemon is handling it and nothing is asked of the operator");
        row.Markup.Should().Contain("a review of acme/widgets#2033 was requested of brian");
        row.Markup.Should().Contain($"held for node the-mac ({DomainId.Short(leader)})");
        row.Markup.Should().Contain($"this node mints at {endsAt.ToLocalTime():HH:mm} only if nothing covers it by then");
        row.Markup.Should().NotContain("h9k task add");
    }

    [Fact]
    public void A_held_request_whose_leader_is_not_registered_here_names_the_node_by_its_short_id_alone()
    {
        Guid leader = Guid.Parse("01a00d41-0000-7000-8000-000000000001");
        ObservedReviewRequest held = Observed(ReviewRequestOutcome.HeldForPeer, Now.AddMinutes(-1));
        held.HoldLeaderNodeId = leader;
        held.HoldEndsAt = Now.AddMinutes(4);

        ReviewRequestRow row = ReviewRequestPane.Compose(
            held, "sample-project", AutoPrReviewSetting.Unrecorded, covering: null, Now);

        row.Markup.Should().Contain($"held for node {DomainId.Short(leader)},");
    }

    /// <summary>
    /// A request whose review was handed to a teammate is answered: the row says who holds it now
    /// and that only a later request mints again, and asks nothing of the giver.
    /// </summary>
    [Fact]
    public void A_request_whose_review_was_handed_to_a_teammate_names_the_receiver_and_asks_nothing()
    {
        Guid moved = Guid.Parse("01a00d41-0000-7000-8000-0000000000aa");
        ObservedReviewRequest handed = Observed(ReviewRequestOutcome.HandedToTeammate, Now.AddMinutes(-1), moved);
        handed.OutcomeDetail = "Jordan";

        ReviewRequestRow row = ReviewRequestPane.Compose(
            handed, "sample-project", AutoPrReviewSetting.Unrecorded, covering: null, Now);

        row.NeedsYou.Should().BeFalse("the handed review still answers the request");
        row.Markup.Should().Contain($"the review was handed to Jordan: task {DomainId.Short(moved)} is theirs now");
        row.Markup.Should().Contain("a later request of this login mints a fresh one");
        row.Markup.Should().NotContain("h9k task add");
        ReviewRequestOutcome.FromInput("HandedToTeammate").Should().Be(ReviewRequestOutcome.HandedToTeammate);
    }

    /// <summary>Task 7ae690f5: the per-repository hourly mint cap is informational, never needs-you, the identical reason HeldForPeer is — the operator is only told why nothing started yet, never handed a lever the cap would swallow.</summary>
    [Fact]
    public void A_request_held_by_the_hourly_mint_cap_is_informational_and_names_the_window()
    {
        ReviewRequestRow row = ReviewRequestPane.Compose(
            Observed(ReviewRequestOutcome.HeldMintCapReached, Now.AddMinutes(-1)),
            "sample-project", AutoPrReviewSetting.Unrecorded, covering: null, Now);

        row.NeedsYou.Should().BeFalse("the cap is re-graded every sweep and resolves itself once the window rolls");
        row.Markup.Should().Contain("hourly auto-pr-review mint cap is reached");
        row.Markup.Should().NotContain("h9k task add");
    }

    [Fact]
    public void A_task_covering_a_held_request_outranks_the_hold()
    {
        Guid taskId = DomainId.New();
        ObservedReviewRequest held = Observed(ReviewRequestOutcome.HeldForPeer, Now.AddMinutes(-1));
        held.HoldLeaderNodeId = Guid.NewGuid();
        held.HoldEndsAt = Now.AddMinutes(4);

        ReviewRequestRow row = ReviewRequestPane.Compose(
            held, "sample-project", AutoPrReviewSetting.Unrecorded,
            new CoveringReview(taskId, Live: true, "Queued", AutoCreated: true, GateParked: false), Now);

        row.Markup.Should().Contain($"task {DomainId.Short(taskId)} is created and reviewing").And.NotContain("held for");
    }

    [Fact]
    public void An_on_project_with_a_live_task_is_informational_and_names_the_task()
    {
        Guid taskId = DomainId.New();

        ReviewRequestRow row = ReviewRequestPane.Compose(
            Observed(ReviewRequestOutcome.TaskCreated, Now.AddMinutes(-5), taskId),
            "sample-project",
            AutoPrReviewSetting.Unrecorded,
            new CoveringReview(taskId, Live: true, "Working", AutoCreated: true, GateParked: false),
            Now);

        row.NeedsYou.Should().BeFalse("a busy login is not nagged for work the daemon is already doing");
        row.Markup.Should().Contain("a review of acme/widgets#2033 was requested of brian");
        row.Markup.Should().Contain($"task {DomainId.Short(taskId)} is created and reviewing (Working)");
    }

    [Theory]
    [InlineData("Delivered")]
    [InlineData("Done")]
    public void The_row_follows_the_task_it_created(string stateWord)
    {
        Guid taskId = DomainId.New();

        ReviewRequestRow row = ReviewRequestPane.Compose(
            Observed(ReviewRequestOutcome.TaskCreated, Now.AddMinutes(-5), taskId),
            "sample-project",
            AutoPrReviewSetting.Unrecorded,
            new CoveringReview(taskId, Live: stateWord != "Done", stateWord, AutoCreated: true, GateParked: false),
            Now);

        row.NeedsYou.Should().BeFalse();
        row.Markup.Should().Contain(stateWord);
    }

    [Fact]
    public void A_task_that_adopted_the_request_by_hand_clears_the_off_projects_needs_you_row()
    {
        Guid taskId = DomainId.New();

        ReviewRequestRow row = ReviewRequestPane.Compose(
            Observed(ReviewRequestOutcome.HeldSettingOff, Now.AddMinutes(-5)),
            "sample-project",
            new AutoPrReviewSetting(AutoPrReviewSpeed.Off, Recorded: true),
            new CoveringReview(taskId, Live: true, "Working", AutoCreated: false, GateParked: false),
            Now);

        row.NeedsYou.Should().BeFalse("a task adopting the request is one of the four ways the row clears");
        row.Markup.Should().Contain(DomainId.Short(taskId));
    }

    /// <summary>
    /// A closed covering task holds back only what the engine's own re-mint guard actually holds
    /// back (independent pre-PR review, cycle 1, conformance lens): that guard matches on
    /// <c>WasAutoPrReviewCreated</c>, so a hand-adopted <c>--from-pr</c> task closed while the
    /// request still stands holds nothing at all on an on-by-default project — and a flat
    /// "nothing new starts on its own" there is the row overstating its own hold.
    /// </summary>
    [Theory]
    [InlineData(true, true, "nothing new starts on its own unless GitHub requests the review again")]
    [InlineData(true, false, "may start one of its own on the next sweep")]
    [InlineData(false, false, "nothing new starts on its own: auto pr-review is off here")]
    [InlineData(false, true, "nothing new starts on its own: auto pr-review is off here")]
    public void A_closed_covering_task_promises_only_the_hold_the_engines_own_guard_gives(
        bool settingOn, bool autoCreated, string expected)
    {
        Guid taskId = DomainId.New();

        ReviewRequestRow row = ReviewRequestPane.Compose(
            Observed(ReviewRequestOutcome.AlreadyCovered, Now.AddMinutes(-5), taskId),
            "sample-project",
            settingOn
                ? AutoPrReviewSetting.Unrecorded
                : new AutoPrReviewSetting(AutoPrReviewSpeed.Off, Recorded: true),
            new CoveringReview(taskId, Live: false, "Done", autoCreated, GateParked: false),
            Now);

        row.NeedsYou.Should().BeFalse("nothing is being asked of the operator either way");
        row.Markup.Should().Contain($"task {DomainId.Short(taskId)} already covered it (Done)");
        row.Markup.Should().Contain(expected);
    }

    /// <summary>
    /// The row names the login GitHub made the request of rather than asserting it is the
    /// reader's (independent pre-PR review, cycle 1, adversarial lens): rows are keyed per
    /// reviewer login because two installs with two <c>gh</c> authentications can share one
    /// database, and this pane has no observation of which login is reading it.
    /// </summary>
    [Fact]
    public void The_row_names_the_login_the_review_was_requested_of_rather_than_claiming_it_is_yours()
    {
        ObservedReviewRequest request = Observed(ReviewRequestOutcome.HeldSettingOff, Now.AddMinutes(-5));
        request.ReviewerLogin = "otherbot";

        ReviewRequestRow row = ReviewRequestPane.Compose(
            request, "sample-project", new AutoPrReviewSetting(AutoPrReviewSpeed.Off, Recorded: true), null, Now);

        row.Markup.Should().Contain("was requested of otherbot");
        row.Markup.Should().NotContain("requested of you",
            "on a shared database that would read as the reader's own request and invite a duplicate adoption");
    }

    [Fact]
    public void A_row_that_records_no_reviewer_login_says_so_rather_than_naming_one()
    {
        ObservedReviewRequest request = Observed(ReviewRequestOutcome.HeldSettingOff, Now.AddMinutes(-5));
        request.ReviewerLogin = string.Empty;

        ReviewRequestRow row = ReviewRequestPane.Compose(
            request, "sample-project", new AutoPrReviewSetting(AutoPrReviewSpeed.Off, Recorded: true), null, Now);

        row.Markup.Should().Contain("a login this row does not record");
    }

    /// <summary>
    /// A recorded login is a value off GitHub, so it goes through the same escaping every other
    /// recorded value in this pane does: Spectre reads '[' as markup, and an unescaped one is a
    /// rendering crash on the surface that has to still print when something else is wrong.
    /// </summary>
    [Fact]
    public void A_reviewer_login_carrying_markup_still_renders()
    {
        ObservedReviewRequest request = Observed(ReviewRequestOutcome.HeldSettingOff, Now.AddMinutes(-5));
        request.ReviewerLogin = "brian[bot]";

        ReviewRequestRow row = ReviewRequestPane.Compose(
            request, "sample-project", new AutoPrReviewSetting(AutoPrReviewSpeed.Off, Recorded: true), null, Now);

        Rendered(row.Markup).Should().Contain("was requested of brian[bot]");
    }

    [Fact]
    public void An_off_project_turned_on_stops_asking_before_the_next_sweep_even_mints()
    {
        ReviewRequestRow row = ReviewRequestPane.Compose(
            Observed(ReviewRequestOutcome.HeldSettingOff, Now.AddMinutes(-5)),
            "sample-project",
            AutoPrReviewSetting.Unrecorded,
            covering: null,
            Now);

        row.NeedsYou.Should().BeFalse("the setting is resolved at render time, so turning it on clears the row");
        row.Markup.Should().Contain("auto pr-review is on here (normal)");
        row.Markup.Should().Contain("starts on the next sweep");
    }

    [Fact]
    public void A_request_older_than_the_cutoff_asks_the_operator_and_names_its_age_even_with_the_setting_on()
    {
        ReviewRequestRow row = ReviewRequestPane.Compose(
            Observed(ReviewRequestOutcome.HeldBeforeCutoff, Now.AddDays(-14)),
            "sample-project",
            AutoPrReviewSetting.Unrecorded,
            covering: null,
            Now);

        row.NeedsYou.Should().BeTrue();
        row.Markup.Should().Contain("14d ago", "the age is what tells an operator this is one of the stale ones");
        row.Markup.Should().Contain("predates auto pr-review's start on this install");
        row.Markup.Should().Contain("h9k task add --project sample-project --from-pr 2033");
        row.Markup.Should().NotContain("--auto-pr-review normal",
            "turning the setting on would not start a stale request, so the row must not offer it as a lever");
    }

    [Fact]
    public void A_request_whose_own_time_could_not_be_read_asks_the_operator_and_says_why()
    {
        ObservedReviewRequest request = Observed(ReviewRequestOutcome.HeldRequestTimeUnknown, requestedAt: null);

        ReviewRequestRow row = ReviewRequestPane.Compose(
            request, "sample-project", AutoPrReviewSetting.Unrecorded, covering: null, Now);

        row.NeedsYou.Should().BeTrue();
        row.Markup.Should().Contain("requested-at time could not be read");
    }

    [Fact]
    public void A_refused_mint_asks_the_operator_and_quotes_what_was_recorded()
    {
        ObservedReviewRequest request = Observed(ReviewRequestOutcome.MintFailed, Now.AddMinutes(-5));
        request.OutcomeDetail = "gh pr view exited 1";

        ReviewRequestRow row = ReviewRequestPane.Compose(
            request, "sample-project", AutoPrReviewSetting.Unrecorded, covering: null, Now);

        row.NeedsYou.Should().BeTrue();
        row.Markup.Should().Contain("could not adopt it (gh pr view exited 1)");
    }

    [Fact]
    public void An_outcome_a_newer_build_recorded_asks_the_operator_rather_than_reading_as_handled()
    {
        ObservedReviewRequest request = Observed(ReviewRequestOutcome.TaskCreated, Now.AddMinutes(-5));
        request.Outcome = "SomethingElseEntirely";

        ReviewRequestRow row = ReviewRequestPane.Compose(
            request, "sample-project", AutoPrReviewSetting.Unrecorded, covering: null, Now);

        row.NeedsYou.Should().BeTrue();
        row.Markup.Should().Contain("recorded by a newer build");
    }

    /// <summary>
    /// A held mention had nowhere to surface at all before this row existed (independent pre-PR
    /// review, cycle 1, adversarial lens, medium): <see cref="ObservedReviewMention"/> is permanent
    /// dedupe with no CLI reader, so the comment was silently lost to the operator forever, whether
    /// the hold was the project's own setting or the no-backfill cutoff.
    /// </summary>
    [Theory]
    [InlineData("HeldSettingOff", "while auto pr-review was off here")]
    [InlineData("HeldBeforeCutoff", "before auto pr-review's start on this install")]
    public void A_held_mention_asks_the_operator_and_names_who_tagged_it(string outcome, string expectedCause)
    {
        ReviewRequestRow row = ReviewRequestPane.ComposeMentionRow(
            ObservedMention(outcome), "sample-project", covering: null);

        row.NeedsYou.Should().BeTrue("a held mention is never retried, so it is only ever the operator's to take");
        row.Markup.Should().Contain("a comment from reviewer-a mentioned brian on acme/widgets#2033");
        row.Markup.Should().Contain(expectedCause);
        row.Markup.Should().Contain("a mention already seen is never retried");
        row.Markup.Should().Contain("h9k task add --project sample-project --from-pr 2033");
    }

    [Fact]
    public void A_refused_mention_mint_asks_the_operator_and_quotes_what_was_recorded()
    {
        ObservedReviewMention mention = ObservedMention("MintFailed");
        mention.OutcomeDetail = "gh pr view exited 1";

        ReviewRequestRow row = ReviewRequestPane.ComposeMentionRow(mention, "sample-project", covering: null);

        row.NeedsYou.Should().BeTrue();
        row.Markup.Should().Contain("could not adopt it (gh pr view exited 1)");
    }

    [Fact]
    public void A_held_mention_covered_by_a_task_is_informational_and_names_the_task()
    {
        Guid taskId = DomainId.New();

        ReviewRequestRow row = ReviewRequestPane.ComposeMentionRow(
            ObservedMention("HeldSettingOff"), "sample-project",
            new CoveringReview(taskId, Live: true, "Working", AutoCreated: true, GateParked: false));

        row.NeedsYou.Should().BeFalse("a task already covering the pull request is nothing to ask the operator");
        row.Markup.Should().Contain($"task {DomainId.Short(taskId)} already covers it (Working)");
    }

    /// <summary>
    /// A parked mint's own mention must not read as already resolved (independent pre-PR review,
    /// cycle 1, conformance lens): the task genuinely exists for this pull request, but the
    /// membership gate never assigned it, so the row still has to send the operator to
    /// h9k task assign rather than the "already covers it" line every other covering task gets.
    /// </summary>
    [Fact]
    public void A_mention_covered_by_a_still_parked_task_asks_the_operator_to_assign_it()
    {
        Guid taskId = DomainId.New();

        ReviewRequestRow row = ReviewRequestPane.ComposeMentionRow(
            ObservedMention("TaskCreatedParked"), "sample-project",
            new CoveringReview(taskId, Live: true, "Working", AutoCreated: true, GateParked: true));

        row.NeedsYou.Should().BeTrue("the membership gate parked it; nothing has run yet");
        row.Markup.Should().Contain($"task {DomainId.Short(taskId)} was minted but not queued");
        row.Markup.Should().Contain($"h9k task queue {DomainId.Short(taskId)}");
    }

    [Fact]
    public void A_held_mention_with_no_recorded_author_says_so_rather_than_naming_one()
    {
        ObservedReviewMention mention = ObservedMention("HeldSettingOff");
        mention.CommentAuthorLogin = string.Empty;

        ReviewRequestRow row = ReviewRequestPane.ComposeMentionRow(mention, "sample-project", covering: null);

        row.Markup.Should().Contain("a comment mentioned brian");
    }

    /// <summary>
    /// The login actually mentioned, not the reader's own (independent pre-PR review, cycle 1,
    /// conformance lens): two installs with two <c>gh</c> authentications can share one database,
    /// and this row has no observation of which login is reading it.
    /// </summary>
    [Fact]
    public void A_mention_row_with_no_recorded_login_says_so_rather_than_naming_one()
    {
        ObservedReviewMention mention = ObservedMention("HeldSettingOff");
        mention.MentionedLogin = string.Empty;

        ReviewRequestRow row = ReviewRequestPane.ComposeMentionRow(mention, "sample-project", covering: null);

        row.Markup.Should().Contain("a login this row does not record");
    }

    /// <summary>
    /// The core loss the origin incident named (independent pre-PR review, cycle 1, both lenses):
    /// a mention that attached to a covering task with no follow-up dispatched used to render as
    /// though the task already answered it — the covering-task branch fires for every other
    /// outcome, but must not swallow this one.
    /// </summary>
    [Fact]
    public void An_attached_mention_with_no_follow_up_asks_the_operator_despite_the_covering_task()
    {
        Guid taskId = DomainId.New();
        ObservedReviewMention mention = ObservedMention("AttachedNoFollowUp");
        mention.TaskId = taskId;
        mention.OutcomeDetail = "recorded; auto-pr-review is off here, so no follow-up was dispatched";

        ReviewRequestRow row = ReviewRequestPane.ComposeMentionRow(
            mention, "sample-project", new CoveringReview(taskId, Live: true, "Working", AutoCreated: true, GateParked: false));

        row.NeedsYou.Should().BeTrue(
            "the task covers the pull request in general, but nothing ever answered this exact comment");
        row.Markup.Should().Contain($"attached to task {DomainId.Short(taskId)}");
        row.Markup.Should().Contain("no follow-up was dispatched");
        row.Markup.Should().Contain("h9k pr review acme/widgets#2033 --since-my-review");
    }

    /// <summary>
    /// The origin case: a teammate mentioned this viewer's login on a
    /// pull request only another owner's task covers. The daemon touched nothing, so the row is the
    /// whole answer, and the covering teammate's task must not turn it into the informational line.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_mention_a_teammates_task_covered_is_a_needs_you_row_with_no_lever_and_a_link_to_the_comment(bool covered)
    {
        CoveringReview? covering = covered
            ? new CoveringReview(DomainId.New(), Live: true, "Parked", AutoCreated: false, GateParked: false, Own: false)
            : null;

        ReviewRequestRow row = ReviewRequestPane.ComposeMentionRow(
            ObservedMention("CoveredByTeammate"), "sample-project", covering);

        row.NeedsYou.Should().BeTrue("a person asked this viewer something, and no task of theirs is answering it");
        row.Markup.Should().Contain("a comment from reviewer-a mentioned brian on acme/widgets#2033");
        row.Markup.Should().Contain("this pull request is a teammate's review, so the reply happens on GitHub");
        row.Markup.Should().Contain("[link=https://github.com/acme/widgets/pull/2033#issuecomment-1]the comment[/]");
        row.Markup.Should().NotContain("Take it with", "every by-hand lever that exists is blind to whose task covers the pull request");
        row.Markup.Should().NotContain("already covers it");
    }

    [Fact]
    public void A_teammate_covered_mention_the_viewer_has_since_taken_a_task_for_is_informational()
    {
        Guid taskId = DomainId.New();

        ReviewRequestRow row = ReviewRequestPane.ComposeMentionRow(
            ObservedMention("CoveredByTeammate"), "sample-project",
            new CoveringReview(taskId, Live: true, "Working", AutoCreated: false, GateParked: false));

        row.NeedsYou.Should().BeFalse();
        row.Markup.Should().Contain($"task {DomainId.Short(taskId)} already covers it (Working)");
    }

    [Fact]
    public void A_teammate_covered_mention_whose_teammate_task_has_closed_is_informational()
    {
        ReviewRequestRow row = ReviewRequestPane.ComposeMentionRow(
            ObservedMention("CoveredByTeammate"), "sample-project",
            new CoveringReview(DomainId.New(), Live: false, "Done", AutoCreated: false, GateParked: false, Own: false));

        row.NeedsYou.Should().BeFalse("nothing is left running that the reply could be waiting on, and a recorded mention is never deleted");
        row.Markup.Should().Contain("a teammate's task already covered it and is closed");
    }

    /// <summary>
    /// The engine answers a request only with a task of this viewer's own, so a teammate's task
    /// beside a held or off request never hides the lever: nothing will review it for this viewer.
    /// </summary>
    [Theory]
    [InlineData("HeldSettingOff", "auto pr-review is off here")]
    [InlineData("HeldBeforeCutoff", "predates auto pr-review's start on this install")]
    public void A_request_a_teammates_task_covers_is_still_a_needs_you_row_when_the_engine_held_it(
        string outcome, string cause)
    {
        ReviewRequestRow row = ReviewRequestPane.Compose(
            Observed(ReviewRequestOutcome.FromInput(outcome), Now.AddMinutes(-5)),
            "sample-project",
            new AutoPrReviewSetting(AutoPrReviewSpeed.Off, Recorded: true),
            new CoveringReview(DomainId.New(), Live: true, "Working", AutoCreated: true, GateParked: false, Own: false),
            Now);

        row.NeedsYou.Should().BeTrue();
        row.Markup.Should().Contain(cause).And.Contain("h9k task add --project sample-project --from-pr 2033");
        row.Markup.Should().NotContain("teammate's");
    }

    /// <summary>
    /// Never dropped the way this outcome used to be (independent pre-PR review, cycle 1,
    /// adversarial lens): the identical treatment <see cref="ReviewRequestOutcome.Unknown"/> gets
    /// on the request side, rather than the row silently vanishing.
    /// </summary>
    [Fact]
    public void A_mention_outcome_a_newer_build_recorded_asks_the_operator_rather_than_vanishing()
    {
        ObservedReviewMention mention = ObservedMention("AttachedNoFollowUp");
        mention.Outcome = "SomethingElseEntirely";

        ReviewRequestRow row = ReviewRequestPane.ComposeMentionRow(mention, "sample-project", covering: null);

        row.NeedsYou.Should().BeTrue();
        row.Markup.Should().Contain("recorded by a newer build");
    }

    /// <summary>
    /// The pull request's author answering the owner's review on a task following it through: the
    /// row says so, shows who replied and the reply's opening lines, links the comment, and offers
    /// the re-review lever. It is read from what the mention already records.
    /// </summary>
    [Fact]
    public void An_author_reply_is_a_needs_you_row_with_the_reply_the_link_and_the_re_review_lever()
    {
        ObservedReviewMention mention = ObservedMention("AuthorReplied");
        mention.CommentAuthorLogin = "reviewer-b";
        mention.CommentBody = "@brian fixed in abc123\n\n  \nplease look again\n\nthird line\nfourth line is not shown";

        ReviewRequestRow row = ReviewRequestPane.ComposeMentionRow(mention, "sample-project", covering: null);

        row.NeedsYou.Should().BeTrue();
        row.Markup.Should().Contain("the pull request's author answered your review on acme/widgets#2033");
        row.Markup.Should().Contain("reviewer-b replied");
        row.Markup.Should().Contain("[link=https://github.com/acme/widgets/pull/2033#issuecomment-1]the comment[/]");
        row.Markup.Should().Contain("fixed in abc123").And.Contain("please look again").And.Contain("third line");
        row.Markup.Should().NotContain("fourth line");
        row.Markup.Should().Contain("h9k pr review acme/widgets#2033 --since-my-review");
        row.Markup.Should().NotContain("already covers it");
    }

    [Fact]
    public void An_author_reply_is_quoted_as_data_with_markup_escaped_and_control_characters_removed()
    {
        ObservedReviewMention mention = ObservedMention("AuthorReplied");
        mention.CommentBody = "[red]loud[/] \u001b[2Jcleared \u202Ereversed";

        ReviewRequestRow row = ReviewRequestPane.ComposeMentionRow(mention, "sample-project", covering: null);

        row.Markup.Should().Contain("[[red]]loud[[/]]", "a commenter's brackets are text, never markup");
        row.Markup.Should().NotContain("\u001b").And.NotContain("\u202E");
        Action render = () => Rendered(row.Markup);
        render.Should().NotThrow("the whole row must still be valid markup");
    }

    [Fact]
    public void An_author_reply_on_a_teammates_task_is_informational_and_offers_no_lever()
    {
        ObservedReviewMention mention = ObservedMention("AuthorReplied");

        ReviewRequestRow row = ReviewRequestPane.ComposeMentionRow(
            mention, "sample-project", covering: null, attachedToTeammate: true);

        row.NeedsYou.Should().BeFalse();
        row.Markup.Should().Contain("to a teammate's review");
        row.Markup.Should().NotContain("answered your review").And.NotContain("--since-my-review");
    }

    [Fact]
    public void An_author_replys_excerpt_is_the_first_three_non_blank_lines_and_at_most_three_hundred_characters()
    {
        string longLine = new('x', 400);

        IReadOnlyList<string> lines = ReviewRequestPane.AuthorReplyExcerpt($"one\r\n\r\n  two  \n\t\nthree\nfour");
        IReadOnlyList<string> cut = ReviewRequestPane.AuthorReplyExcerpt(longLine);

        lines.Should().Equal("one", "two", "three");
        string.Concat(cut).Length.Should().BeLessThanOrEqualTo(ReviewRequestPane.AuthorReplyExcerptMaxLength);
        cut.Single().Should().EndWith("…");
    }

    [Fact]
    public void An_author_reply_with_no_text_still_offers_the_row()
    {
        ObservedReviewMention mention = ObservedMention("AuthorReplied");
        mention.CommentBody = string.Empty;

        ReviewRequestRow row = ReviewRequestPane.ComposeMentionRow(mention, "sample-project", covering: null);

        row.NeedsYou.Should().BeTrue();
        row.Markup.Should().Contain("--since-my-review");
    }

    /// <summary>
    /// The row leaves the board with the task that was following the pull request through, and no
    /// earlier: a lap running on it (Claimed) or a task waiting on the author does not remove it.
    /// </summary>
    [Theory]
    [InlineData("AwaitingAuthor", true)]
    [InlineData("NeedsHuman", true)]
    [InlineData("Claimed", true)]
    [InlineData("Done", false)]
    [InlineData("Abandoned", false)]
    public void An_author_reply_stays_on_the_board_only_while_its_task_is_still_open(string state, bool shown)
    {
        TaskState taskState = state;

        ReviewRequestPane.IsFollowingThrough(taskState).Should().Be(shown);
    }

    [Fact]
    public void An_author_reply_whose_task_cannot_be_found_leaves_the_board()
    {
        ReviewRequestPane.IsFollowingThrough(null).Should().BeFalse();
    }

    private static ObservedReviewMention ObservedMention(string outcome)
    {
        Guid nodeId = DomainId.New();
        Guid projectId = DomainId.New();
        return new ObservedReviewMention
        {
            Id = ObservedReviewMention.ComputeId(nodeId, projectId, "acme/widgets", 2033, "brian", "IC_1"),
            ObservingNodeId = nodeId,
            ProjectId = projectId,
            Repository = "acme/widgets",
            Number = 2033,
            PullRequestUrl = "https://github.com/acme/widgets/pull/2033",
            MentionedLogin = "brian",
            CommentId = "IC_1",
            CommentAuthorLogin = "reviewer-a",
            CommentBody = "@brian what do you think?",
            CommentUrl = "https://github.com/acme/widgets/pull/2033#issuecomment-1",
            CommentCreatedAt = Now.AddMinutes(-5),
            ObservedAt = Now,
            Outcome = outcome,
        };
    }

    [Fact]
    public void The_status_setting_line_is_printed_for_every_project_including_the_default()
    {
        // The lines sort by project name, so the stand-in has to sort ahead of "hall9k" as the original did.
        IReadOnlyList<string> lines = ReviewRequestPane.SettingLines(
        [
            ("hall9k", AutoPrReviewSetting.Unrecorded),
            ("alpha-project", new AutoPrReviewSetting(AutoPrReviewSpeed.Off, Recorded: true)),
        ]);

        lines.Should().HaveCount(2);
        lines[0].Should().Contain("alpha-project").And.Contain("off").And.Contain("explicit")
            .And.Contain("h9k project set alpha-project --auto-pr-review normal");
        lines[1].Should().Contain("hall9k").And.Contain("on").And.Contain("normal").And.Contain("default");
    }

    [Fact]
    public void The_project_show_row_names_the_effective_value_and_its_origin_at_the_default()
    {
        string row = ProjectShowCommand.AutoPrReviewRow(Project(), AutoPrReviewSetting.Unrecorded);

        row.Should().Contain("normal");
        row.Should().Contain("default");
        row.Should().Contain("nothing recorded here");
        row.Should().Contain("h9k project set sample-project --auto-pr-review off");
    }

    [Fact]
    public void The_project_show_row_names_an_explicit_opt_out_as_explicit()
    {
        string row = ProjectShowCommand.AutoPrReviewRow(
            Project(), new AutoPrReviewSetting(AutoPrReviewSpeed.Off, Recorded: true));

        row.Should().Contain("off");
        row.Should().Contain("explicit");
        row.Should().NotContain("nothing recorded here");
        row.Should().Contain("h9k project set sample-project --auto-pr-review normal");
    }

    /// <summary>
    /// Every row and line this pane composes, put through a real Spectre console rather than
    /// only inspected as a string: the assertions above read the markup, and markup that reads
    /// correctly can still throw the moment it is actually rendered — an unbalanced tag, or a
    /// recorded value carrying a bracket that was not escaped. <c>h9k status</c> would take the
    /// whole pane down with it, which is the one surface that must still print when something
    /// else is wrong.
    /// </summary>
    [Fact]
    public void Every_row_and_setting_line_renders_through_a_real_console()
    {
        ObservedReviewRequest failed = Observed(ReviewRequestOutcome.MintFailed, Now.AddMinutes(-5));
        // A recorded reason that came off gh's own stderr, brackets and all: Spectre reads '['
        // as markup, so an unescaped detail is a rendering crash rather than an ugly line.
        failed.OutcomeDetail = "gh pr view exited 1 [see the daemon log]";

        (ObservedReviewRequest Request, AutoPrReviewSetting Setting, CoveringReview? Covering)[] shapes =
        [
            (Observed(ReviewRequestOutcome.HeldSettingOff, Now.AddMinutes(-5)),
                new AutoPrReviewSetting(AutoPrReviewSpeed.Off, Recorded: true), null),
            (Observed(ReviewRequestOutcome.HeldBeforeCutoff, Now.AddDays(-14)),
                AutoPrReviewSetting.Unrecorded, null),
            (Observed(ReviewRequestOutcome.HeldRequestTimeUnknown, null),
                AutoPrReviewSetting.Unrecorded, null),
            (failed, AutoPrReviewSetting.Unrecorded, null),
            (Observed(ReviewRequestOutcome.TaskCreated, Now.AddMinutes(-5)),
                AutoPrReviewSetting.Unrecorded,
                new CoveringReview(DomainId.New(), Live: true, "Working", AutoCreated: true, GateParked: false)),
            (Observed(ReviewRequestOutcome.AlreadyCovered, Now.AddMinutes(-5)),
                AutoPrReviewSetting.Unrecorded,
                new CoveringReview(DomainId.New(), Live: false, "Done", AutoCreated: true, GateParked: false)),
            (Observed(ReviewRequestOutcome.AlreadyCovered, Now.AddMinutes(-5)),
                AutoPrReviewSetting.Unrecorded,
                new CoveringReview(DomainId.New(), Live: false, "Done", AutoCreated: false, GateParked: false)),
            (Observed(ReviewRequestOutcome.AlreadyCovered, Now.AddMinutes(-5)),
                new AutoPrReviewSetting(AutoPrReviewSpeed.Off, Recorded: true),
                new CoveringReview(DomainId.New(), Live: false, "Abandoned", AutoCreated: false, GateParked: false)),
            (Observed(ReviewRequestOutcome.TaskCreated, Now.AddMinutes(-5)),
                AutoPrReviewSetting.Unrecorded, null),
        ];

        foreach ((ObservedReviewRequest request, AutoPrReviewSetting setting, CoveringReview? covering) in shapes)
        {
            ReviewRequestRow row = ReviewRequestPane.Compose(
                request, "sample-project [beta]", setting, covering, Now);

            Rendered(row.Markup).Should().Contain("a review of acme/widgets#2033 was requested of brian")
                .And.NotContain("[dim]", "the markup was rendered, not printed as text");
        }

        foreach (string line in ReviewRequestPane.SettingLines(
        [
            ("sample-project [beta]", AutoPrReviewSetting.Unrecorded),
            ("hall9k", new AutoPrReviewSetting(AutoPrReviewSpeed.Off, Recorded: true)),
        ]))
        {
            Rendered(line).Should().Contain("auto pr-review:");
        }

        Rendered(ProjectShowCommand.AutoPrReviewRow(Project(), AutoPrReviewSetting.Unrecorded))
            .Should().Contain("normal");
        Rendered(ProjectShowCommand.ClaimGateRow(Project(), recorded: false)).Should().Contain("off");
        Rendered(ProjectShowCommand.CiPolicyRow(Project(), recorded: false)).Should().Contain("required");
        Rendered(ProjectShowCommand.SkipPermissionsRow(Project(), recorded: false)).Should().Contain("no (default");
        Rendered(ProjectShowCommand.BacklogPolicyRow(Project(), recorded: false)).Should().Contain("none (default");
        Rendered(ProjectShowCommand.CloseLinkedIssueRow(Project(), recorded: false))
            .Should().Contain("when-all-tasks-close (default");
    }

    /// <summary>The plain text a real console makes of one markup string — it throws on markup a terminal could not render.</summary>
    private static string Rendered(string markup)
    {
        StringWriter writer = new();
        IAnsiConsole console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            // Spectre's default profile enrichers turn ANSI back on whenever they recognise the
            // host CI (GitHub Actions among them), whatever AnsiSupport.No asked for. Left on, the
            // styling Spectre itself emits would put escape sequences in the rendered string and
            // these assertions would be reading the harness rather than the value.
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
            Out = new AnsiConsoleOutput(writer),
        });
        console.Profile.Width = 400;
        console.Write(new Markup(markup));
        return writer.ToString();
    }

    [Theory]
    [InlineData(true, "explicit")]
    [InlineData(false, "default — nothing recorded here")]
    public void The_claim_gate_row_names_its_origin_too_rather_than_a_bare_off(bool recorded, string expectedOrigin)
    {
        string row = ProjectShowCommand.ClaimGateRow(Project(), recorded);

        row.Should().Contain($"off ({expectedOrigin})");
        row.Should().Contain("h9k project set sample-project --claim-gate tracker-assignee");
    }

    /// <summary>
    /// The same always-printed origin rule, on the pane's other rows whose effective value reads
    /// identically whichever way it got there (independent pre-PR review, cycle 1, conformance
    /// lens): "no", "none" and "when-all-tasks-close" are each both the platform's untouched
    /// default and a value an operator can type, and a row rendering the two the same way is the
    /// indistinguishability Decisions Log #161 ended for auto pr-review beside them.
    /// </summary>
    [Theory]
    [InlineData(true, "explicit")]
    [InlineData(false, "default — nothing recorded here")]
    public void The_panes_other_default_driven_rows_name_their_origin_too(bool recorded, string expectedOrigin)
    {
        ProjectShowCommand.SkipPermissionsRow(Project(), recorded)
            .Should().Contain($"no ({expectedOrigin})");
        ProjectShowCommand.BacklogPolicyRow(Project(), recorded)
            .Should().Contain($"none ({expectedOrigin})");
        ProjectShowCommand.CloseLinkedIssueRow(Project(), recorded)
            .Should().Contain($"when-all-tasks-close ({expectedOrigin})");
    }

    /// <summary>
    /// A value that can only have been recorded says nothing about origin: there is no default it
    /// could be confused with, and a parenthetical on every row is how the ones that need it stop
    /// being read. SkipPermissions no longer belongs to this group — registration is a second way
    /// to reach "yes" now (Decisions Log #181), so its "yes" row does name an origin; that
    /// behaviour has its own test below.
    /// </summary>
    [Fact]
    public void A_row_whose_value_could_only_have_been_chosen_says_nothing_about_origin()
    {
        ProjectDetails project = Project();
        project.BacklogPolicy = BacklogPolicy.Jira;
        project.CloseLinkedIssue = CloseLinkedIssueRule.Never;

        ProjectShowCommand.BacklogPolicyRow(project, recorded: true).Should().NotContain("explicit");
        ProjectShowCommand.CloseLinkedIssueRow(project, recorded: true).Should().NotContain("explicit");
    }

    /// <summary>
    /// "yes" now has two possible origins (Decisions Log #181): a project <c>h9k project add</c>
    /// registered, which never went through <c>h9k project set</c> at all, and a project whose
    /// operator typed <c>--skip-permissions true</c> explicitly. The row names which one it is
    /// instead of collapsing them into a bare "yes" the way it did before registration could
    /// produce one.
    /// </summary>
    [Theory]
    [InlineData(true, "explicit")]
    [InlineData(false, "recorded at registration")]
    public void The_skip_permissions_row_names_which_of_two_origins_produced_yes(bool recorded, string expectedOrigin)
    {
        ProjectDetails project = Project();
        project.SkipPermissions = true;

        Rendered(ProjectShowCommand.SkipPermissionsRow(project, recorded)).Should().Contain($"yes ({expectedOrigin})");
    }

    [Fact]
    public void The_claim_gate_row_says_what_the_gate_does_once_it_is_on()
    {
        ProjectDetails project = Project();
        project.ClaimGate = ClaimGate.TrackerAssignee;

        ProjectShowCommand.ClaimGateRow(project, recorded: true)
            .Should().StartWith("tracker-assignee").And.Contain("h9k task queue <id> --take");
    }

    private static ProjectDetails Project() => new() { Id = DomainId.New(), Name = "sample-project" };

    private static ObservedReviewRequest Observed(
        ReviewRequestOutcome outcome, DateTimeOffset? requestedAt, Guid? taskId = null)
    {
        Guid nodeId = DomainId.New();
        Guid projectId = DomainId.New();
        return new ObservedReviewRequest
        {
            Id = ObservedReviewRequest.ComputeId(nodeId, projectId, "acme/widgets", 2033, "brian"),
            ObservingNodeId = nodeId,
            ProjectId = projectId,
            Repository = "acme/widgets",
            Number = 2033,
            PullRequestUrl = "https://github.com/acme/widgets/pull/2033",
            ReviewerLogin = "brian",
            RequesterLogin = "alice",
            RequestedAt = requestedAt,
            FirstObservedAt = Now,
            LastObservedAt = Now,
            Outcome = outcome,
            TaskId = taskId,
        };
    }
}
