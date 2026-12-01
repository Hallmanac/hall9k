using FluentAssertions;
using Hall9k.Cli.Commands;
using Hall9k.Cli.Infrastructure;
using Hall9k.Connectors.Identity;
using Hall9k.Connectors.Ledger;
using Hall9k.Connectors.Trust;
using Hall9k.Connectors.WorkItems;
using Hall9k.Domain.Features.Message;
using Hall9k.Domain.Features.Owner;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Features.Tasks.Projections;
using Hall9k.Domain.Features.Tasks.Queries;
using Hall9k.Domain.Features.Trust;
using Hall9k.Domain.Infrastructure.Bootstrap;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Shared.Exceptions;
using Hall9k.Domain.Shared.ValueObjects;
using Hall9k.Tests.Fakes;
using Hall9k.Tests.TestSupport;
using Marten;
using Xunit;

namespace Hall9k.Tests.Integration;

/// <summary>
/// A pr-review task changing hands between two members of one project: asked for with
/// <c>h9k task take</c> through the node that answers for it, or offered first with
/// <c>h9k task grant --to</c>. After a move the review is the receiving member's alone. The giving
/// side's node answers on this store (<see cref="ClaimRequestEngine.ReceiveRequestAsync"/>), and the
/// asking side's take runs on the same store against a review seeded as the teammate's, since each
/// side's decision reads only its own stream, the ledger, and its own member labels. Real
/// Marten/Postgres, a <see cref="FakeLedger"/> for the ledger.
/// </summary>
[Trait("Category", "RequiresDocker")]
public sealed class MemberReviewMoveTests : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private const string RepositoryPath = "/does/not/matter/on/a/fake/ledger";
    private static readonly string TeammateRoot = new('2', 64);
    private static readonly string ThirdMemberRoot = new('3', 64);
    private static readonly string ForgedRoot = new('9', 64);

    private readonly PostgresFixture _postgres;
    private readonly ScopedTestHome _scopedHome = new();
    private int _pullRequestNumber = 100;

    public MemberReviewMoveTests(PostgresFixture postgres) => _postgres = postgres;

    public async Task InitializeAsync() => await _postgres.Store.Advanced.Clean.CompletelyRemoveAllAsync();

    public Task DisposeAsync()
    {
        _scopedHome.Dispose();
        return Task.CompletedTask;
    }

    // Criterion 1, 7: the giving node grants a held review; the review is the teammate's alone.
    [Fact]
    public async Task Auto_grants_a_held_review_to_a_teammate_who_alone_then_owns_and_claims_it()
    {
        Team team = await SetUpAsync(TakePolicy.Auto);
        Guid reviewId = await SeedMyHeldReviewAsync(team);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, reviewId, new TaskRecordHolder(team.Root, team.Context.NodeId, "ME", Now.AddHours(-1)));

        ClaimRequestOutcome outcome = await ReceiveAsync(team, reviewId, team.TeammateNodeId, TeammateRoot, ledger);

        outcome.Verdict.Should().Be(ClaimRequestVerdict.Granted);
        TaskAggregate task = await LoadAsync(reviewId);
        task.State.Should().Be(TaskState.Queued);
        task.AssigneeOwnerFingerprint.Should().Be(TeammateRoot);
        task.AssignedOwnerFingerprint.Should().Be(TeammateRoot);
        task.HolderNodeId.Should().BeNull();
        task.PlacedOnNodeId.Should().Be(team.TeammateNodeId, "a placement on the giver's node never survives the move");

        Action mine = () => TaskDecider.Claim(task, team.Context.NodeId, team.Context.OwnerId, DomainId.New(), Now, team.Root);
        mine.Should().Throw<DomainException>("no node of the giver's fleet claims the moved review");
        Action theirs = () => TaskDecider.Claim(task, team.TeammateNodeId, team.TeammateOwnerId, DomainId.New(), Now, TeammateRoot);
        theirs.Should().NotThrow();

        await using IDocumentSession session = _postgres.Store.LightweightSession();
        (await TaskOwnerGuard.MayActAsync(session, task, team.Context, CancellationToken.None))
            .Should().BeFalse("the task-acting commands refuse the giver on the moved review");
        Func<Task> act = () => TaskOwnerGuard.AssertMayActAsync(session, task, team.Context, CancellationToken.None);
        await act.Should().ThrowAsync<DomainBusinessRuleException>();
    }

    // Criterion 2: the placed node answers for a queued review no node holds, under ask.
    [Fact]
    public async Task The_placed_node_answers_a_teammates_request_for_a_queued_review_under_ask()
    {
        Team team = await SetUpAsync(TakePolicy.Ask);
        Guid granted = await SeedMyQueuedReviewAsync(team, placedOn: team.Context.NodeId);
        Guid refused = await SeedMyQueuedReviewAsync(team, placedOn: team.Context.NodeId);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, granted, holder: null);
        await SeedRecordAsync(ledger, refused, holder: null);

        (await ReceiveAsync(team, granted, team.TeammateNodeId, TeammateRoot, ledger)).Verdict
            .Should().Be(ClaimRequestVerdict.Parked);
        (await ReceiveAsync(team, refused, team.TeammateNodeId, TeammateRoot, ledger)).Verdict
            .Should().Be(ClaimRequestVerdict.Parked);

        await GrantAsync(granted, ledger);
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await TaskRefuseCommand.RunAsync(
                _postgres.Store, session, new TaskRefuseCommand.Settings { Id = refused.ToString(), Reason = "Mine for now." },
                CancellationToken.None);
        }

        TaskAggregate grantedTask = await LoadAsync(granted);
        grantedTask.State.Should().Be(TaskState.Queued);
        grantedTask.AssigneeOwnerFingerprint.Should().Be(TeammateRoot);
        grantedTask.PlacedOnNodeId.Should().Be(team.TeammateNodeId);
        TaskAggregate refusedTask = await LoadAsync(refused);
        refusedTask.AssigneeOwnerFingerprint.Should().Be(team.Root);
        refusedTask.LastTakeRefusedReason.Should().Be("Mine for now.");
    }

    // A grant of a queued review no node holds never touches the ledger: a holder there naming this
    // node is this node's own dispatch claim landing at the same moment, and clearing it would leave
    // that claim's run with an empty ledger holder.
    [Fact]
    public async Task Granting_an_unheld_queued_review_leaves_the_ledger_holder_alone()
    {
        Team team = await SetUpAsync(TakePolicy.Auto);
        Guid reviewId = await SeedMyQueuedReviewAsync(team, placedOn: team.Context.NodeId);
        FakeLedger ledger = new();
        TaskRecordHolder racingClaim = new(team.Root, team.Context.NodeId, "ME", Now);
        await SeedRecordAsync(ledger, reviewId, racingClaim);

        ClaimRequestOutcome outcome = await ReceiveAsync(team, reviewId, team.TeammateNodeId, TeammateRoot, ledger);

        outcome.Verdict.Should().Be(ClaimRequestVerdict.Granted);
        LedgerFile record = await ledger.ReadAsync(
            RepositoryPath, LedgerRefRegistry.Records.RefspecSource, LedgerRefRegistry.RecordPath(reviewId), CancellationToken.None);
        TaskRecord.TryParse(record.Content).Should().NotBeNull().And.Subject.As<TaskRecord>().Holder.Should().Be(racingClaim);
    }

    // Criterion 2: the placed node claimed the review first, so it answers as its holder.
    [Fact]
    public async Task A_queued_review_the_placed_node_claimed_first_is_answered_as_a_holder_request()
    {
        Team team = await SetUpAsync(TakePolicy.Auto);
        Guid reviewId = await SeedMyQueuedReviewAsync(team, placedOn: team.Context.NodeId);
        TaskAggregate queued = await LoadAsync(reviewId);
        await AppendAsync(reviewId, TaskDecider.Claim(
            queued, team.Context.NodeId, team.Context.OwnerId, DomainId.New(), Now.AddMinutes(-5), team.Root));
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, reviewId, new TaskRecordHolder(team.Root, team.Context.NodeId, "ME", Now.AddMinutes(-5)));

        ClaimRequestOutcome outcome = await ReceiveAsync(team, reviewId, team.TeammateNodeId, TeammateRoot, ledger);

        outcome.Verdict.Should().Be(ClaimRequestVerdict.Granted);
        TaskAggregate task = await LoadAsync(reviewId);
        task.HolderNodeId.Should().BeNull();
        task.AssigneeOwnerFingerprint.Should().Be(TeammateRoot);
    }

    // Criterion 1, asking side: a teammate's held review is asked for from its holder.
    [Fact]
    public async Task Taking_a_teammates_held_review_asks_its_holder_node()
    {
        Team team = await SetUpAsync(TakePolicy.Auto);
        Guid reviewId = await SeedTeammatesReviewAsync(team, held: true, placedOn: null);

        (int result, string output) = await TakeAsync(reviewId);

        result.Should().Be(ExitCodes.Ok);
        output.Should().Contain("Asked");
        await ClaimRequestQueuedToAsync(team.TeammateNodeId);
    }

    // Criterion 2, asking side: a teammate's queued review is asked for from the node it is placed on.
    [Fact]
    public async Task Taking_a_teammates_queued_review_asks_the_node_it_is_placed_on()
    {
        Team team = await SetUpAsync(TakePolicy.Auto);
        Guid reviewId = await SeedTeammatesReviewAsync(team, held: false, placedOn: team.TeammateNodeId);

        (int result, string output) = await TakeAsync(reviewId);

        result.Should().Be(ExitCodes.Ok);
        output.Should().Contain("Asked");
        await ClaimRequestQueuedToAsync(team.TeammateNodeId);
        (await LoadAsync(reviewId)).PlacedOnNodeId.Should().Be(team.TeammateNodeId, "nothing moves until that node grants it");
    }

    // Criterion 2: placed on no node, there is no node to ask.
    [Fact]
    public async Task Taking_a_teammates_queued_review_placed_on_no_node_sends_nothing()
    {
        Team team = await SetUpAsync(TakePolicy.Auto);
        Guid reviewId = await SeedTeammatesReviewAsync(team, held: false, placedOn: null);

        (int result, string output) = await TakeAsync(reviewId);

        result.Should().Be(ExitCodes.Ok);
        output.Should().Contain("no node to ask").And.Contain("Nothing was sent");
        await NoClaimRequestQueuedAsync();
    }

    // Criterion 5, asking side.
    [Fact]
    public async Task Taking_a_teammates_review_of_a_pull_request_already_reviewed_here_is_refused_before_sending()
    {
        Team team = await SetUpAsync(TakePolicy.Auto);
        string reference = NextReference();
        Guid mine = await SeedMyQueuedReviewAsync(team, placedOn: null, reference);
        Guid theirs = await SeedTeammatesReviewAsync(team, held: true, placedOn: null, reference);

        Func<Task> take = () => TakeAsync(theirs);

        (await take.Should().ThrowAsync<DomainConflictException>())
            .WithMessage($"*You already have a live review of *{reference}*{DomainId.Short(mine)}*");
        await NoClaimRequestQueuedAsync();
    }

    // Criterion 3: an offer is recorded, shown to the teammate, and honoured under ask.
    [Fact]
    public async Task An_offer_names_the_teammate_and_their_request_is_granted_under_ask()
    {
        Team team = await SetUpAsync(TakePolicy.Ask);
        Guid reviewId = await SeedMyHeldReviewAsync(team);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, reviewId, new TaskRecordHolder(team.Root, team.Context.NodeId, "ME", Now.AddHours(-1)));

        string output = await OfferAsync(reviewId, "jordan", "Jordan knows this code.");

        output.Should().Contain("Offered").And.Contain("Jordan");
        TaskAggregate offered = await LoadAsync(reviewId);
        offered.OfferedToOwnerFingerprint.Should().Be(TeammateRoot);
        offered.OfferedByOwnerFingerprint.Should().Be(team.Root);
        offered.OfferReason.Should().Be("Jordan knows this code.");
        TaskListItem item = await LoadListItemAsync(reviewId);
        item.HasOpenOffer.Should().BeTrue();

        ClaimRequestOutcome outcome = await ReceiveAsync(team, reviewId, team.TeammateNodeId, TeammateRoot, ledger);

        outcome.Verdict.Should().Be(ClaimRequestVerdict.Granted, "the offer is a standing grant for its teammate");
        TaskAggregate moved = await LoadAsync(reviewId);
        moved.AssigneeOwnerFingerprint.Should().Be(TeammateRoot);
        moved.HasOpenOffer.Should().BeFalse("a take ends the offer");
        (await LoadListItemAsync(reviewId)).HasOpenOffer.Should().BeFalse();
    }

    // Criterion 3, the forged case: the teammate's owner id under another root gets nothing from the offer.
    [Fact]
    public async Task A_request_declaring_the_teammates_owner_id_under_another_root_gets_no_effect_from_the_offer()
    {
        Team team = await SetUpAsync(TakePolicy.Ask);
        Guid reviewId = await SeedMyHeldReviewAsync(team);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, reviewId, new TaskRecordHolder(team.Root, team.Context.NodeId, "ME", Now.AddHours(-1)));
        await OfferAsync(reviewId, "Jordan", "Jordan knows this code.");

        ClaimRequestOutcome outcome = await ReceiveAsync(
            team, reviewId, DomainId.New(), ForgedRoot, ledger, requesterOwnerId: team.TeammateOwnerId);

        outcome.Verdict.Should().Be(ClaimRequestVerdict.Parked, "under ask, a request the offer does not name waits for a person");
        TaskAggregate task = await LoadAsync(reviewId);
        task.AssigneeOwnerFingerprint.Should().Be(team.Root);
        task.HasOpenOffer.Should().BeTrue("the offer still stands for the root it names");
        task.OfferedToOwnerFingerprint.Should().Be(TeammateRoot);
    }

    // Criterion 3: the offer shows in the teammate's h9k status with the task, who offered it, and why.
    [Fact]
    public async Task An_offer_to_this_member_shows_in_their_status_with_the_task_the_offerer_and_the_reason()
    {
        Team team = await SetUpAsync(TakePolicy.Auto);
        Guid reviewId = await SeedTeammatesReviewAsync(team, held: true, placedOn: null);
        await AppendAsync(reviewId, new TaskOffered(
            reviewId, team.Root, team.TeammateOwnerId, TeammateRoot, "You wrote this module.", Now));

        string output = await ScopedAnsiConsoleCapture.CaptureAsync(async () =>
        {
            await using IQuerySession session = _postgres.Store.QuerySession();
            await StatusCommand.WriteCooperativeTakeAsync(session, Now, CancellationToken.None);
        });

        output.Should().Contain("Offered to you").And.Contain(TaskListCommand.ShortId(reviewId))
            .And.Contain("Jordan").And.Contain("You wrote this module.");

        (int result, string takeOutput) = await TakeAsync(reviewId);
        result.Should().Be(ExitCodes.Ok);
        takeOutput.Should().Contain("It was offered to you");
    }

    // Criterion 3: a later offer replaces the earlier one.
    [Fact]
    public async Task A_later_offer_replaces_the_earlier_one()
    {
        Team team = await SetUpAsync(TakePolicy.Ask);
        Guid reviewId = await SeedMyHeldReviewAsync(team);
        await OfferAsync(reviewId, "Jordan", "First thought.");

        string output = await OfferAsync(reviewId, "Casey", "Second thought.");

        output.Should().Contain("replaces the earlier offer");
        TaskAggregate task = await LoadAsync(reviewId);
        task.OfferedToOwnerFingerprint.Should().Be(ThirdMemberRoot);
        task.OfferReason.Should().Be("Second thought.");
    }

    // Criterion 3: an offer of a review that is not this member's, or with no reason, records nothing.
    [Fact]
    public async Task An_offer_is_refused_for_a_review_that_is_not_this_members_and_without_a_reason()
    {
        Team team = await SetUpAsync(TakePolicy.Auto);
        Guid theirs = await SeedTeammatesReviewAsync(team, held: true, placedOn: null);
        Guid mine = await SeedMyHeldReviewAsync(team);

        Func<Task> notMine = () => OfferAsync(theirs, "Casey", "Not mine to give.");
        Func<Task> noReason = () => OfferAsync(mine, "Jordan", " ");

        await notMine.Should().ThrowAsync<DomainConflictException>().WithMessage("*not assigned to you*");
        await noReason.Should().ThrowAsync<DomainValidationException>().WithMessage("*needs --reason*");
        (await LoadAsync(theirs)).HasOpenOffer.Should().BeFalse();
        (await LoadAsync(mine)).HasOpenOffer.Should().BeFalse();
    }

    // Criterion 4: a run live on any node refuses the auto answer, the offer and the grant, naming its start.
    [Fact]
    public async Task A_run_live_on_a_sibling_refuses_the_auto_answer_and_the_offer_naming_its_start_time()
    {
        Team team = await SetUpAsync(TakePolicy.Auto);
        Guid reviewId = await SeedMyHeldReviewAsync(team);
        DateTimeOffset started = Now.AddMinutes(-4);
        await StoreRunAsync(reviewId, nodeId: DomainId.New(), RunState.Running, started);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, reviewId, new TaskRecordHolder(team.Root, team.Context.NodeId, "ME", Now.AddHours(-1)));

        ClaimRequestOutcome outcome = await ReceiveAsync(team, reviewId, team.TeammateNodeId, TeammateRoot, ledger);
        Func<Task> offer = () => OfferAsync(reviewId, "Jordan", "Too busy.");

        outcome.Verdict.Should().Be(ClaimRequestVerdict.Refused);
        outcome.RefusalReason.Should().Contain($"{started:u}");
        await offer.Should().ThrowAsync<DomainConflictException>().WithMessage($"*{started:u}*");
        TaskAggregate task = await LoadAsync(reviewId);
        task.AssigneeOwnerFingerprint.Should().Be(team.Root);
        task.HasOpenOffer.Should().BeFalse();
    }

    // Criterion 4: under ask, a grant is refused while a run is live on a sibling.
    [Fact]
    public async Task Grant_to_a_teammate_is_refused_while_a_run_is_live_on_a_sibling()
    {
        Team team = await SetUpAsync(TakePolicy.Ask);
        Guid reviewId = await SeedMyHeldReviewAsync(team);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, reviewId, new TaskRecordHolder(team.Root, team.Context.NodeId, "ME", Now.AddHours(-1)));
        (await ReceiveAsync(team, reviewId, team.TeammateNodeId, TeammateRoot, ledger)).Verdict
            .Should().Be(ClaimRequestVerdict.Parked);
        DateTimeOffset started = Now.AddMinutes(-2);
        await StoreRunAsync(reviewId, nodeId: DomainId.New(), RunState.Running, started);

        Func<Task> grant = () => GrantAsync(reviewId, ledger);

        await grant.Should().ThrowAsync<DomainConflictException>().WithMessage($"*{started:u}*");
        (await LoadAsync(reviewId)).AssigneeOwnerFingerprint.Should().Be(team.Root);
    }

    // A dispatch claim that lands between the live-run check and the grant refuses the grant: the
    // review stays this member's and claimed, and the ledger is never touched.
    [Fact]
    public async Task A_grant_fenced_on_a_checked_version_is_refused_when_a_claim_lands_after_that_check()
    {
        Team team = await SetUpAsync(TakePolicy.Ask);
        Guid reviewId = await SeedMyQueuedReviewAsync(team, placedOn: team.Context.NodeId);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, reviewId, holder: null);
        (await ReceiveAsync(team, reviewId, team.TeammateNodeId, TeammateRoot, ledger)).Verdict
            .Should().Be(ClaimRequestVerdict.Parked);

        await using IDocumentSession session = _postgres.Store.LightweightSession();
        StreamState checkedState = (await session.Events.FetchStreamStateAsync(reviewId, CancellationToken.None))!;
        TaskAggregate checkedTask = await LoadAsync(reviewId);
        session.Events.Append(
            reviewId,
            TaskDecider.Claim(checkedTask, team.Context.NodeId, team.Context.OwnerId, DomainId.New(), Now, team.Root));
        await session.SaveChangesAsync(CancellationToken.None);
        int ledgerWritesBefore = ledger.Writes.Count;

        (LedgerCommitter committer, LedgerSigningKey signingKey, string ownerFingerprint) =
            await TaskRecordPublication.ResolveIdentityAsync(session, team.Context, CancellationToken.None);
        ProjectDetails project = (await session.LoadAsync<ProjectDetails>(team.Project.Id, CancellationToken.None))!;
        Func<Task> grant = () => ClaimRequestEngine.GrantAsync(
            _postgres.Store, session, project, reviewId, team.TeammateNodeId, team.TeammateOwnerId, null, ledger,
            committer, signingKey, take: null, team.Context.NodeId, ownerFingerprint, Now,
            checkedVersion: checkedState.Version, CancellationToken.None);

        await grant.Should().ThrowAsync<DomainConflictException>().WithMessage("*changed after it was checked*");
        TaskAggregate task = await LoadAsync(reviewId);
        task.State.Should().Be(TaskState.Claimed);
        task.AssigneeOwnerFingerprint.Should().Be(team.Root);
        ledger.Writes.Should().HaveCount(ledgerWritesBefore);
    }

    // The automatic answer never leaves a request pending when a claim lands between its live-run
    // check and its grant: it is refused, naming when the claim landed, and the review stays claimed.
    [Fact]
    public async Task An_automatic_answer_raced_by_a_claim_refuses_the_request_rather_than_leaving_it_pending()
    {
        Team team = await SetUpAsync(TakePolicy.Ask);
        Guid reviewId = await SeedMyQueuedReviewAsync(team, placedOn: team.Context.NodeId);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, reviewId, holder: null);
        (await ReceiveAsync(team, reviewId, team.TeammateNodeId, TeammateRoot, ledger)).Verdict
            .Should().Be(ClaimRequestVerdict.Parked);

        await using IDocumentSession session = _postgres.Store.LightweightSession();
        StreamState checkedState = (await session.Events.FetchStreamStateAsync(reviewId, CancellationToken.None))!;
        TaskAggregate checkedTask = await LoadAsync(reviewId);
        DateTimeOffset claimedAt = Now.AddSeconds(1);
        session.Events.Append(
            reviewId,
            TaskDecider.Claim(checkedTask, team.Context.NodeId, team.Context.OwnerId, DomainId.New(), claimedAt, team.Root));
        await session.SaveChangesAsync(CancellationToken.None);
        int ledgerWritesBefore = ledger.Writes.Count;

        (LedgerCommitter committer, LedgerSigningKey signingKey, string ownerFingerprint) =
            await TaskRecordPublication.ResolveIdentityAsync(session, team.Context, CancellationToken.None);
        ProjectDetails project = (await session.LoadAsync<ProjectDetails>(team.Project.Id, CancellationToken.None))!;
        ClaimEnvelopeCodec.ClaimRequestRecord request = new(
            reviewId, team.TeammateNodeId, team.TeammateOwnerId, TeammateRoot, "I know this code.", null);
        ClaimRequestOutcome outcome = await ClaimRequestEngine.AnswerUnparkedRequestAsync(
            _postgres.Store, session, project, checkedTask, request, ledger, committer, signingKey, take: null,
            team.Context.NodeId, ownerFingerprint, Now, checkedVersion: checkedState.Version, CancellationToken.None);

        outcome.Verdict.Should().Be(ClaimRequestVerdict.Refused);
        outcome.RefusalReason.Should().Contain($"{claimedAt:u}");
        TaskAggregate task = await LoadAsync(reviewId);
        task.State.Should().Be(TaskState.Claimed);
        task.AssigneeOwnerFingerprint.Should().Be(team.Root);
        task.PendingTakeRequestedByNodeId.Should().BeNull();
        ledger.Writes.Should().HaveCount(ledgerWritesBefore);
    }

    // Criterion 5, offering side.
    [Fact]
    public async Task An_offer_to_a_teammate_who_already_reviews_the_pull_request_is_refused_naming_their_task()
    {
        Team team = await SetUpAsync(TakePolicy.Auto);
        string reference = NextReference();
        Guid theirs = await SeedTeammatesReviewAsync(team, held: true, placedOn: null, reference);
        Guid mine = await SeedMyHeldReviewAsync(team, reference);

        Func<Task> offer = () => OfferAsync(mine, "Jordan", "Yours anyway.");

        await offer.Should().ThrowAsync<DomainConflictException>()
            .WithMessage($"*Jordan already has a live review of *{reference}*{DomainId.Short(theirs)}*");
        (await LoadAsync(mine)).HasOpenOffer.Should().BeFalse();
    }

    // Criterion 9: a request within one owner is answered exactly as before; a sibling's root is not a teammate.
    [Fact]
    public async Task A_request_from_a_sibling_of_the_same_owner_is_not_a_move_between_members()
    {
        Team team = await SetUpAsync(TakePolicy.Auto);
        Guid reviewId = await SeedMyHeldReviewAsync(team);
        DateTimeOffset started = Now.AddMinutes(-4);
        Guid sibling = DomainId.New();
        await StoreRunAsync(reviewId, nodeId: DomainId.New(), RunState.Running, started);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, reviewId, new TaskRecordHolder(team.Root, team.Context.NodeId, "ME", Now.AddHours(-1)));

        ClaimRequestOutcome outcome = await ReceiveAsync(team, reviewId, sibling, team.Root, ledger);

        outcome.Verdict.Should().Be(ClaimRequestVerdict.Granted, "within one owner only a run on the answering node holds a grant off");
        TaskAggregate task = await LoadAsync(reviewId);
        task.AssigneeOwnerFingerprint.Should().Be(team.Root);
        task.PlacedOnNodeId.Should().Be(sibling);
    }

    // Criterion 8: h9k task show names the member and the node holding a teammate's review.
    [Fact]
    public async Task Task_details_name_the_node_holding_a_teammates_review_and_the_node_a_queued_one_is_placed_on()
    {
        Team team = await SetUpAsync(TakePolicy.Auto);
        Guid held = await SeedTeammatesReviewAsync(team, held: true, placedOn: null);
        Guid placed = await SeedTeammatesReviewAsync(team, held: false, placedOn: team.TeammateNodeId);
        Guid neither = await SeedTeammatesReviewAsync(team, held: false, placedOn: null);

        // h9k task show's Node row reads TaskDetails through TaskNodeStanding, the same as the board.
        (await NodeStandingAsync(held)).Should().Be($"held on node {DomainId.Short(team.TeammateNodeId)}");
        (await NodeStandingAsync(placed)).Should().Be($"queued, placed on node {DomainId.Short(team.TeammateNodeId)}");
        (await NodeStandingAsync(neither)).Should().Be("held by no node and placed on none");
    }

    // Criterion 8: h9k status --everyone names the node on the teammate's row.
    [Fact]
    public async Task The_everyone_board_names_the_node_holding_a_teammates_review()
    {
        Team team = await SetUpAsync(TakePolicy.Auto);
        Guid held = await SeedTeammatesReviewAsync(team, held: true, placedOn: null);
        Guid neither = await SeedTeammatesReviewAsync(team, held: false, placedOn: null);

        await using IDocumentSession session = _postgres.Store.LightweightSession();
        IReadOnlyList<TaskStatusRow> rows = await TaskStatusComposer.ComposeAllAsync(session, Now, CancellationToken.None);

        rows.Single(row => row.TaskId == held).TeammateNode
            .Should().Be($"held on node {DomainId.Short(team.TeammateNodeId)}");
        rows.Single(row => row.TaskId == neither).TeammateNode.Should().Be("held by no node and placed on none");
    }

    private sealed record Team(
        ProjectDetails Project, BootstrapContext Context, string Root, Guid TeammateOwnerId, Guid TeammateNodeId);

    private async Task<Team> SetUpAsync(TakePolicy policy)
    {
        await using IDocumentSession session = _postgres.Store.LightweightSession();
        BootstrapContext context = await NodeBootstrap.EnsureAsync(session, CancellationToken.None);
        await session.SaveChangesAsync(CancellationToken.None);
        NodeSigningKey key = await new NodeKeyStore().EnsureAsync(context.NodeId, CancellationToken.None);
        OwnerAggregate owner = (await session.Events.AggregateStreamAsync<OwnerAggregate>(
            context.OwnerId, token: CancellationToken.None))!;
        if (owner.RootFingerprint is null)
        {
            session.Events.Append(context.OwnerId, OwnerDecider.ClaimRoot(owner, key.Fingerprint, verified: true, Now));
        }

        string root = owner.RootFingerprint ?? key.Fingerprint;
        Guid teammateNodeId = DomainId.New();
        Guid projectId = DomainId.New();
        ProjectDetails project = new()
        {
            Id = projectId, Name = $"team-{projectId:N}"[..12], RepositoryPath = RepositoryPath, BaseBranch = "main",
            TakePolicy = policy, BranchNameTemplate = BranchNameTemplate.Default,
        };
        session.Store(project);
        session.Store(new ProjectMemberLabels
        {
            Id = projectId,
            Labels =
            [
                new ProjectMemberLabel(root, [context.NodeId], DisplayName.Trusted("Me"), "me-login"),
                new ProjectMemberLabel(TeammateRoot, [teammateNodeId], DisplayName.Trusted("Jordan"), "jordan-login"),
                new ProjectMemberLabel(ThirdMemberRoot, [DomainId.New()], DisplayName.Trusted("Casey"), "casey-login"),
            ],
        });
        await session.SaveChangesAsync(CancellationToken.None);

        return new Team(project, context, root, DomainId.New(), teammateNodeId);
    }

    private string NextReference() => $"acme/web#{Interlocked.Increment(ref _pullRequestNumber)}";

    private async Task<Guid> SeedMyHeldReviewAsync(Team team, string? reference = null)
    {
        Guid taskId = DomainId.New();
        (TaskAggregate task, object[] lifecycle) = Start(team, taskId, team.Context.OwnerId, team.Root, reference);
        TaskClaimed claimed = TaskDecider.Claim(
            task, team.Context.NodeId, team.Context.OwnerId, DomainId.New(), Now.AddHours(-1), team.Root);
        task.Apply(claimed);
        TaskPlacementChanged placement = TaskDecider.SetPlacement(task, team.Context.NodeId, Now, team.Context.OwnerId);
        await StartStreamAsync(taskId, [.. lifecycle, claimed, placement]);
        return taskId;
    }

    private async Task<Guid> SeedMyQueuedReviewAsync(Team team, Guid? placedOn, string? reference = null)
    {
        Guid taskId = DomainId.New();
        (TaskAggregate task, object[] lifecycle) = Start(team, taskId, team.Context.OwnerId, team.Root, reference);
        object[] events = placedOn is { } node
            ? [.. lifecycle, TaskDecider.SetPlacement(task, node, Now, team.Context.OwnerId)]
            : lifecycle;
        await StartStreamAsync(taskId, events);
        return taskId;
    }

    /// <summary>A review assigned to the teammate's root, held by their node or queued and optionally placed on it.</summary>
    private async Task<Guid> SeedTeammatesReviewAsync(Team team, bool held, Guid? placedOn, string? reference = null)
    {
        Guid taskId = DomainId.New();
        (TaskAggregate task, object[] lifecycle) = Start(team, taskId, team.TeammateOwnerId, TeammateRoot, reference);
        List<object> events = [.. lifecycle];
        if (held)
        {
            TaskClaimed claimed = TaskDecider.Claim(
                task, team.TeammateNodeId, team.TeammateOwnerId, DomainId.New(), Now.AddHours(-1), TeammateRoot);
            task.Apply(claimed);
            events.Add(claimed);
        }

        if (placedOn is { } node)
        {
            events.Add(TaskDecider.SetPlacement(task, node, Now, team.TeammateOwnerId));
        }

        await StartStreamAsync(taskId, [.. events]);
        return taskId;
    }

    private (TaskAggregate Task, object[] Events) Start(
        Team team, Guid taskId, Guid ownerId, string ownerRoot, string? reference)
    {
        string pullRequest = reference ?? NextReference();
        TaskAdded added = TaskDecider.Add(
            taskId, team.Project.Id, $"Review {pullRequest}", ["done"], TaskType.PrReview, null, null,
            new ExternalReference(WorkItemProvider.GitHubPullRequest, pullRequest), Now, ownerId);
        TaskAggregate task = new();
        task.Apply(added);
        TaskPublished published = TaskDecider.Publish(task, TaskDependencyGraph.Empty, Now, ownerId);
        task.Apply(published);
        TaskAssigned assigned = TaskDecider.Assign(task, ownerId, [], Now, ownerId, ownerRoot);
        task.Apply(assigned);
        return (task, [added, published, assigned]);
    }

    private async Task StartStreamAsync(Guid taskId, object[] events)
    {
        await using IDocumentSession session = _postgres.Store.LightweightSession();
        session.Events.StartStream<TaskAggregate>(taskId, events);
        await session.SaveChangesAsync(CancellationToken.None);
    }

    private async Task AppendAsync(Guid taskId, object @event)
    {
        await using IDocumentSession session = _postgres.Store.LightweightSession();
        session.Events.Append(taskId, @event);
        await session.SaveChangesAsync(CancellationToken.None);
    }

    private async Task StoreRunAsync(
        Guid taskId, Guid nodeId, RunState state, DateTimeOffset dispatchedAt, Guid? runId = null,
        Guid? dispatchingNodeId = null)
    {
        await using IDocumentSession session = _postgres.Store.LightweightSession();
        session.Store(new RunDetails
        {
            Id = runId ?? DomainId.New(), TaskId = taskId, NodeId = nodeId, DispatchingNodeId = dispatchingNodeId ?? nodeId,
            State = state, DispatchedAt = dispatchedAt,
        });
        await session.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<(int Result, string Output)> TakeAsync(Guid taskId)
    {
        int result = 0;
        using ScopedConnectionString connection = new(_postgres.ConnectionString);
        string output = await ScopedAnsiConsoleCapture.CaptureAsync(async () =>
        {
            await using IDocumentSession session = _postgres.Store.LightweightSession();
            result = await TaskTakeCommand.RunAsync(
                _postgres.Store, session, new TaskTakeCommand.Settings { Id = taskId.ToString(), Reason = "I know this code." },
                new FakeLedger(), new FakeLedgerChainReader(new TrustChain(new Dictionary<string, TrustedOwner>(), [])),
                take: null, new NodeKeyStore(), new FixedClock(Now), CancellationToken.None);
        });
        return (result, output);
    }

    private async Task<string> OfferAsync(Guid taskId, string to, string reason) =>
        await ScopedAnsiConsoleCapture.CaptureAsync(async () =>
        {
            await using IDocumentSession session = _postgres.Store.LightweightSession();
            await TaskGrantCommand.RunAsync(
                _postgres.Store, session, new TaskGrantCommand.Settings { Id = taskId.ToString(), To = to, Reason = reason },
                new FakeLedger(), take: null, new NodeKeyStore(), new FixedClock(Now), CancellationToken.None);
        });

    private async Task GrantAsync(Guid taskId, ILedger ledger)
    {
        await using IDocumentSession session = _postgres.Store.LightweightSession();
        await TaskGrantCommand.RunAsync(
            _postgres.Store, session, new TaskGrantCommand.Settings { Id = taskId.ToString() }, ledger, take: null,
            new NodeKeyStore(), new FixedClock(Now), CancellationToken.None);
    }

    private async Task<string> NodeStandingAsync(Guid taskId)
    {
        await using IQuerySession session = _postgres.Store.QuerySession();
        TaskDetails details = (await session.LoadAsync<TaskDetails>(taskId, CancellationToken.None))!;
        return TaskNodeStanding.Describe(
            details.HolderNodeId, details.IsInteractiveClaim, details.State, currentRun: null, details.PlacedOnNodeId);
    }

    private async Task<ClaimRequestOutcome> ReceiveAsync(
        Team team, Guid taskId, Guid askerNodeId, string askerRoot, ILedger ledger, Guid? requesterOwnerId = null)
    {
        await using IDocumentSession session = _postgres.Store.LightweightSession();
        (LedgerCommitter committer, LedgerSigningKey signingKey, string ownerFingerprint) =
            await TaskRecordPublication.ResolveIdentityAsync(session, team.Context, CancellationToken.None);
        ProjectDetails project = (await session.LoadAsync<ProjectDetails>(team.Project.Id, CancellationToken.None))!;
        Guid declaredOwnerId = requesterOwnerId
            ?? (askerRoot == TeammateRoot ? team.TeammateOwnerId : DomainId.New());
        ClaimEnvelopeCodec.ClaimRequestRecord request = new(
            taskId, askerNodeId, declaredOwnerId, askerRoot, "I know this code.", null);
        return await ClaimRequestEngine.ReceiveRequestAsync(
            _postgres.Store, session, project, taskId, request, ledger, committer, signingKey, take: null,
            team.Context.NodeId, ownerFingerprint, Now, CancellationToken.None);
    }

    private async Task<TaskAggregate> LoadAsync(Guid taskId)
    {
        await using IQuerySession session = _postgres.Store.QuerySession();
        return (await session.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: CancellationToken.None))!;
    }

    private async Task<TaskListItem> LoadListItemAsync(Guid taskId)
    {
        await using IQuerySession session = _postgres.Store.QuerySession();
        return (await session.LoadAsync<TaskListItem>(taskId, CancellationToken.None))!;
    }

    private async Task NoClaimRequestQueuedAsync()
    {
        await using IQuerySession session = _postgres.Store.QuerySession();
        (await session.Query<MessageDetails>().ToListAsync(CancellationToken.None))
            .Should().NotContain(message => message.Kind == MessageKind.ClaimRequest.Value);
    }

    private async Task ClaimRequestQueuedToAsync(Guid nodeId)
    {
        await using IQuerySession session = _postgres.Store.QuerySession();
        (await session.Query<MessageDetails>().ToListAsync(CancellationToken.None)).Should().ContainSingle(message =>
            message.Kind == MessageKind.ClaimRequest.Value && message.To == MessageAudience.Node(nodeId).Value);
    }

    private static async Task SeedRecordAsync(FakeLedger ledger, Guid taskId, TaskRecordHolder? holder)
    {
        TaskRecord record = new(
            taskId, "team-test", "pr-review", "Review acme/web", ["done"], null, null,
            PreApprovalMode.Off, null, [], null, null, TaskRecordCaps.None, "owner-a-fingerprint",
            new TaskOrigin(DomainId.New(), "ORIGIN-NODE", taskId, "task/review", Now), holder);
        await ledger.WriteAsync(
            new LedgerWriteRequest(
                RepositoryPath, LedgerRefRegistry.Records.RefspecSource, LedgerRefRegistry.RecordPath(taskId),
                record.ToYaml(), null, "seed", new LedgerCommitter("Test", "test@hall9k.local"),
                new LedgerSigningKey("/does/not/matter/key")),
            CancellationToken.None);
    }
}
