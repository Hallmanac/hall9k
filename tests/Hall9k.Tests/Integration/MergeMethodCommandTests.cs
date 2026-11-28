using FluentAssertions;
using Hall9k.Cli.Infrastructure;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Handlers;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Infrastructure.Bootstrap;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Shared.Exceptions;
using Hall9k.Tests.Fakes;
using Hall9k.Tests.TestSupport;
using JasperFx.Events;
using Marten;
using Spectre.Console.Cli;
using Xunit;

namespace Hall9k.Tests.Integration;

/// <summary>
/// <c>h9k project set --merge-method</c> through the real command tree against a real store: it
/// records either method, <c>h9k project show</c> runs over it, and a value outside the closed set
/// is refused with nothing recorded.
/// </summary>
[Trait("Category", "RequiresDocker")]
public sealed class MergeMethodCommandTests : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 9, 0, 0, TimeSpan.Zero);

    private readonly PostgresFixture _postgres;
    private readonly ScopedTestHome _scopedHome = new();
    private Guid _projectId;
    private string _projectName = string.Empty;

    public MergeMethodCommandTests(PostgresFixture postgres) => _postgres = postgres;

    public async Task InitializeAsync()
    {
        await _postgres.Store.Advanced.Clean.CompletelyRemoveAllAsync();
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        await NodeBootstrapSeed.SeedGitHubConnectionAsync(_postgres.Store, cts.Token);
        await using IDocumentSession session = _postgres.Store.LightweightSession();
        BootstrapContext me = await NodeBootstrap.EnsureAsync(session, cts.Token);
        await session.SaveChangesAsync(cts.Token);

        _projectId = DomainId.New();
        _projectName = $"merge-{_projectId:N}"[..20];
        await using IDocumentSession register = _postgres.Store.LightweightSession();
        register.Events.StartStream<ProjectAggregate>(_projectId, ProjectDecider.Register(
            _projectId, me.OwnerId, DomainId.New(), _projectName,
            Directory.CreateTempSubdirectory("h9k-merge-method-").FullName, null, "main", Now));
        await register.SaveChangesAsync(cts.Token);
    }

    public Task DisposeAsync()
    {
        _scopedHome.Dispose();
        return Task.CompletedTask;
    }

    private async Task<Exception?> RunCliAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        using ScopedConnectionString connection = new(_postgres.ConnectionString);
        CommandApp app = new();
        app.Configure(config => CliCommandTree.Configure(config, _ => null));
        try
        {
            await app.RunAsync(arguments, cancellationToken);
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return exception is CommandRuntimeException { InnerException: { } inner } ? inner : exception;
        }
    }

    private async Task<ProjectDetails> ProjectAsync(CancellationToken cancellationToken)
    {
        await using IQuerySession query = _postgres.Store.QuerySession();
        return (await query.LoadAsync<ProjectDetails>(_projectId, cancellationToken))!;
    }

    private async Task<int> StreamLengthAsync(CancellationToken cancellationToken)
    {
        await using IQuerySession query = _postgres.Store.QuerySession();
        IReadOnlyList<IEvent> events = await query.Events.FetchStreamAsync(_projectId, token: cancellationToken);
        return events.Count;
    }

    [Fact]
    public async Task The_merge_method_is_rebase_by_default_records_each_method_and_refuses_any_other()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        (await ProjectAsync(cts.Token)).MergeMethod.Should().Be(MergeMethod.Rebase);
        (await RunCliAsync(cts.Token, "project", "show", _projectName)).Should().BeNull();

        (await RunCliAsync(cts.Token, "project", "set", _projectName, "--merge-method", "semi-linear")).Should().BeNull();
        (await ProjectAsync(cts.Token)).MergeMethod.Should().Be(MergeMethod.SemiLinear);
        (await RunCliAsync(cts.Token, "project", "show", _projectName)).Should().BeNull();

        (await RunCliAsync(cts.Token, "project", "set", _projectName, "--merge-method", "squash")).Should().BeNull();
        (await ProjectAsync(cts.Token)).MergeMethod.Should().Be(MergeMethod.Squash);
        (await RunCliAsync(cts.Token, "project", "show", _projectName)).Should().BeNull();

        (await RunCliAsync(cts.Token, "project", "set", _projectName, "--merge-method", "rebase")).Should().BeNull();
        (await ProjectAsync(cts.Token)).MergeMethod.Should().Be(MergeMethod.Rebase);

        int before = await StreamLengthAsync(cts.Token);
        Exception? refused = await RunCliAsync(cts.Token, "project", "set", _projectName, "--merge-method", "fast-forward");
        refused.Should().BeOfType<DomainValidationException>()
            .Which.Message.Should().Contain("rebase").And.Contain("semi-linear").And.Contain("squash");
        (await StreamLengthAsync(cts.Token)).Should().Be(before, "a refused merge method records nothing");
        (await ProjectAsync(cts.Token)).MergeMethod.Should().Be(MergeMethod.Rebase);
    }
}
