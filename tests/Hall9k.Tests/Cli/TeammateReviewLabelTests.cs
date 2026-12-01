using FluentAssertions;
using Hall9k.Cli.Commands;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Trust;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Shared.Exceptions;
using Hall9k.Domain.Shared.ValueObjects;
using Xunit;

namespace Hall9k.Tests.Cli;

/// <summary>
/// The two names a review moving between members is read by: which node it is on
/// (<see cref="TaskNodeStanding"/>), never a guessed one, and which member a <c>--to</c> names
/// (<see cref="TeammateResolver"/>), never a guessed one either.
/// </summary>
public sealed class TeammateReviewLabelTests
{
    private static readonly Guid Holder = DomainId.New();
    private static readonly Guid Placed = DomainId.New();
    private static readonly string JordanRoot = new('2', 64);
    private static readonly string JordanaRoot = new('3', 64);

    private static readonly IReadOnlyList<ProjectMemberLabel> Members =
    [
        new(JordanRoot, [], DisplayName.Trusted("Jordan"), "jlee"),
        new(JordanaRoot, [], DisplayName.Trusted("Jordana"), "jordana-p"),
    ];

    [Fact]
    public void A_held_task_names_its_holder_even_while_placed_elsewhere()
    {
        TaskNodeStanding.Describe(Holder, isInteractiveClaim: false, TaskState.Claimed, null, Placed)
            .Should().Be($"held on node {DomainId.Short(Holder)}");
    }

    [Fact]
    public void A_now_speed_claim_names_the_node_its_run_is_on_or_says_it_names_none()
    {
        RunDetails run = new() { Id = DomainId.New(), NodeId = Guid.Empty, DispatchingNodeId = Holder, State = RunState.ReviewParked };

        TaskNodeStanding.Describe(null, isInteractiveClaim: true, TaskState.NeedsHuman, run, Placed)
            .Should().Be($"held on node {DomainId.Short(Holder)}, where its run is");
        TaskNodeStanding.Describe(null, isInteractiveClaim: true, TaskState.Claimed, null, Placed)
            .Should().Be("claimed, but its run names no node this node has heard of");
    }

    [Fact]
    public void A_queued_task_names_the_node_it_is_placed_on_and_otherwise_none()
    {
        TaskNodeStanding.Describe(null, isInteractiveClaim: false, TaskState.Queued, null, Placed)
            .Should().Be($"queued, placed on node {DomainId.Short(Placed)}");
        TaskNodeStanding.Describe(null, isInteractiveClaim: false, TaskState.Queued, null, null)
            .Should().Be("held by no node and placed on none");
    }

    // A review that moved past Queued keeps its placement, and a finished now-speed claim keeps its
    // marker; neither is read as "placed on none" or as a live claim.
    [Fact]
    public void A_task_past_queued_names_the_node_it_is_still_placed_on()
    {
        TaskNodeStanding.Describe(null, isInteractiveClaim: true, TaskState.Done, null, Placed)
            .Should().Be($"held by no node, still placed on node {DomainId.Short(Placed)}");
        TaskNodeStanding.Describe(null, isInteractiveClaim: true, TaskState.AwaitingAuthor, null, null)
            .Should().Be("held by no node and placed on none");
        TaskNodeStanding.IsLiveNowSpeedClaim(isInteractiveClaim: true, TaskState.Done).Should().BeFalse();
    }

    [Fact]
    public void A_member_is_named_by_fingerprint_or_a_name_or_login_that_names_only_them()
    {
        TeammateResolver.Match(Members, JordanRoot).RootFingerprint.Should().Be(JordanRoot);
        TeammateResolver.Match(Members, "JLEE").RootFingerprint.Should().Be(JordanRoot);
        TeammateResolver.Match(Members, "-p").RootFingerprint.Should().Be(JordanaRoot);
    }

    // Names are self-declared, so an exact name earns no preference: a member declaring another
    // member's short name must not win the offer meant for them.
    [Fact]
    public void An_exact_name_that_another_members_labels_also_contain_is_refused_as_ambiguous()
    {
        IReadOnlyList<ProjectMemberLabel> members =
        [
            new(JordanRoot, [], DisplayName.Trusted("Jordan Smith"), "jsmith"),
            new(JordanaRoot, [], DisplayName.Trusted("jordan"), "casey"),
        ];

        Action claimedName = () => TeammateResolver.Match(members, "jordan");

        claimedName.Should().Throw<DomainValidationException>().WithMessage($"*more than one member*{JordanRoot}*");
    }

    [Fact]
    public void An_ambiguous_or_unknown_member_is_refused_rather_than_guessed()
    {
        Action ambiguous = () => TeammateResolver.Match(Members, "jord");
        Action unknown = () => TeammateResolver.Match(Members, "casey");
        Action unknownRoot = () => TeammateResolver.Match(Members, new string('9', 64));

        ambiguous.Should().Throw<DomainValidationException>().WithMessage("*more than one member*");
        unknown.Should().Throw<DomainNotFoundException>();
        unknownRoot.Should().Throw<DomainNotFoundException>().WithMessage("*root fingerprint*");
    }
}
