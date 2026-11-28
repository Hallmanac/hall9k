using System.Text.Json;
using FluentAssertions;
using Hall9k.Cli.Commands;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Events;
using Hall9k.Domain.Features.Project.Handlers;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Shared.Exceptions;
using Hall9k.Domain.Shared.ValueObjects;
using Hall9k.Tests.Fakes;
using Xunit;

namespace Hall9k.Tests.Domain;

/// <summary>
/// The project's merge method as a value object and a team setting: the closed set a human may
/// type, the rebase reading of everything recorded before the field existed, and the team companion
/// that carries it to every node.
/// </summary>
public sealed class MergeMethodTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Owner = DomainId.New();

    [Theory]
    [InlineData("rebase", "Rebase")]
    [InlineData(" Semi-Linear ", "SemiLinear")]
    [InlineData("SQUASH", "Squash")]
    public void Parse_accepts_the_three_methods(string input, string expected) =>
        MergeMethod.Parse(input).Value.Should().Be(expected);

    [Theory]
    [InlineData("merge")]
    [InlineData("fast-forward")]
    [InlineData("")]
    public void Parse_refuses_anything_else_naming_the_accepted_values(string input)
    {
        Action act = () => MergeMethod.Parse(input);

        act.Should().Throw<DomainValidationException>().WithMessage("*rebase, semi-linear, or squash*");
    }

    [Fact]
    public void The_decider_refuses_a_method_outside_the_closed_set()
    {
        ProjectAggregate project = Registered();

        Action act = () => ProjectDecider.ChangeSettings(
            project, default, default, default, Now, Owner, mergeMethod: Optional<MergeMethod>.Of("Merge"));

        act.Should().Throw<DomainValidationException>().WithMessage("*rebase, semi-linear, or squash*");
    }

    [Fact]
    public void A_project_that_never_set_a_method_reads_as_rebase()
    {
        new ProjectAggregate().MergeMethod.Should().Be(MergeMethod.Rebase);
        new ProjectDetails().MergeMethod.Should().Be(MergeMethod.Rebase);
        Registered().MergeMethod.Should().Be(MergeMethod.Rebase);
    }

    [Fact]
    public void A_team_settings_event_that_carries_no_merge_method_leaves_the_project_on_rebase()
    {
        ProjectTeamSettingsChanged older = new(DomainId.New(), Now, Owner, ClaimGate: Optional<ClaimGate>.Of(ClaimGate.Off));

        ProjectAggregate project = Registered();
        project.Apply(older);
        project.MergeMethod.Should().Be(MergeMethod.Rebase);
    }

    [Fact]
    public void An_unrecognized_recorded_value_reads_as_rebase() =>
        MergeMethod.Resolve("Merge").Should().Be(MergeMethod.Rebase);

    [Fact]
    public void The_setting_is_a_team_field_that_the_aggregate_and_the_projection_read_alike()
    {
        ProjectAggregate project = Registered();
        ProjectSettingsChanged changed = ProjectDecider.ChangeSettings(
            project, default, default, default, Now, Owner, mergeMethod: Optional<MergeMethod>.Of(MergeMethod.SemiLinear));

        ProjectTeamSettingsChanged? team = ProjectTeamSettingsChanged.From(changed);

        team.Should().NotBeNull("the setting travels to every teammate's node");
        team!.MergeMethod.Should().Be(Optional<MergeMethod>.Of(MergeMethod.SemiLinear));
        project.Apply(changed);
        project.MergeMethod.Should().Be(MergeMethod.SemiLinear);

        ProjectDetails details = new();
        new ProjectDetailsProjection().Apply(new FakeEvent<ProjectTeamSettingsChanged>(team), details);
        details.MergeMethod.Should().Be(MergeMethod.SemiLinear);
    }

    [Fact]
    public void A_recorded_squash_reaches_every_node_and_reads_back_as_squash_not_the_unknown_sentinel()
    {
        ProjectAggregate project = Registered();
        ProjectSettingsChanged changed = ProjectDecider.ChangeSettings(
            project, default, default, default, Now, Owner, mergeMethod: Optional<MergeMethod>.Of(MergeMethod.Squash));

        ProjectTeamSettingsChanged? team = ProjectTeamSettingsChanged.From(changed);

        team.Should().NotBeNull("the setting travels to every teammate's node");
        string json = JsonSerializer.Serialize(team!.MergeMethod.Value);
        json.Should().Be("\"Squash\"");
        MergeMethod.Resolve(JsonSerializer.Deserialize<MergeMethod>(json)).Should().Be(MergeMethod.Squash);

        ProjectDetails details = new();
        new ProjectDetailsProjection().Apply(new FakeEvent<ProjectTeamSettingsChanged>(team), details);
        details.MergeMethod.Should().Be(MergeMethod.Squash);
        details.MergeMethod.Should().NotBe(MergeMethod.Unknown);
        project.Apply(changed);
        project.MergeMethod.Should().Be(MergeMethod.Squash);
    }

    [Fact]
    public void The_value_serializes_as_its_bare_string_and_round_trips()
    {
        string json = JsonSerializer.Serialize(MergeMethod.SemiLinear);

        json.Should().Be("\"SemiLinear\"");
        JsonSerializer.Deserialize<MergeMethod>(json).Should().Be(MergeMethod.SemiLinear);
    }

    [Fact]
    public void Project_show_names_the_method_and_where_it_came_from()
    {
        ProjectDetails project = new() { Name = "demo" };
        ProjectShowCommand.MergeMethodRow(project, recorded: false).Should().StartWith("rebase").And.Contain("default");

        project.MergeMethod = MergeMethod.SemiLinear;
        ProjectShowCommand.MergeMethodRow(project, recorded: true).Should().StartWith("semi-linear")
            .And.Contain("--rebase");

        project.MergeMethod = MergeMethod.Squash;
        ProjectShowCommand.MergeMethodRow(project, recorded: true).Should().StartWith("squash")
            .And.Contain("one commit");
    }

    private static ProjectAggregate Registered()
    {
        ProjectAggregate project = new();
        project.Apply(ProjectDecider.Register(DomainId.New(), Owner, DomainId.New(), "demo", "/tmp/demo", null, "main", Now));
        return project;
    }
}
