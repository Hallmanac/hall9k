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
using Hall9k.Domain.Infrastructure.Bootstrap;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Shared.Exceptions;
using Hall9k.Domain.Shared.ValueObjects;
using Hall9k.Tests.Fakes;
using Hall9k.Tests.TestSupport;
using JasperFx.Events;
using Marten;
using Marten.Events;
using Marten.Services;
using Xunit;

namespace Hall9k.Tests.Integration;

/// <summary>
/// <c>h9k task take</c> between two nodes of one owner's fleet: a Queued task placed on a sibling
/// that no node holds moves at once, a ledger holder turns the take into a request, a review
/// parked on a sibling (queued or at the now speed) moves once that node grants it, and no grant
/// supersedes a live run of any kind. Real Marten/Postgres, a <see cref="FakeLedger"/> for the
/// ledger. The sibling is simulated by a second node id under this install's own owner root; the
/// requester's and the granter's sides are exercised on the one store, since each side's own
/// decision reads only its own stream and the ledger.
/// </summary>
[Trait("Category", "RequiresDocker")]
public sealed class FleetTakeTests : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private const string RepositoryPath = "/does/not/matter/on/a/fake/ledger";

    private readonly PostgresFixture _postgres;
    private readonly ScopedTestHome _scopedHome = new();

    public FleetTakeTests(PostgresFixture postgres) => _postgres = postgres;

    public async Task InitializeAsync() => await _postgres.Store.Advanced.Clean.CompletelyRemoveAllAsync();

    public Task DisposeAsync()
    {
        _scopedHome.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_queued_task_placed_on_a_sibling_that_no_node_holds_moves_to_the_asking_node()
    {
        Fleet fleet = await SetUpAsync(TakePolicy.Auto);
        Guid sibling = DomainId.New();
        Guid taskId = await SeedQueuedAsync(fleet, TaskType.Chore, placedOn: sibling);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, taskId, holder: null);

        (int result, string output) = await TakeAsync(taskId, ledger);

        result.Should().Be(ExitCodes.Ok);
        output.Should().Contain("moved to this node");
        TaskAggregate task = await LoadAsync(taskId);
        task.PlacedOnNodeId.Should().Be(fleet.Context.NodeId);
        task.State.Should().Be(TaskState.Queued);
        (await LoadListItemAsync(taskId)).PlacedOnNodeId.Should().Be(fleet.Context.NodeId);
        await NoClaimRequestQueuedAsync();

        // The asking node's dispatch claims it; the sibling's, once the placement reaches it, does not.
        Action mine = () => TaskDecider.Claim(task, fleet.Context.NodeId, fleet.Context.OwnerId, DomainId.New(), Now, fleet.Root);
        mine.Should().NotThrow();
        Action siblings = () => TaskDecider.Claim(task, sibling, fleet.Context.OwnerId, DomainId.New(), Now, fleet.Root);
        siblings.Should().Throw<DomainConflictException>().WithMessage("*placed on node*");
    }

    [Fact]
    public async Task A_queued_task_with_no_ledger_record_is_not_moved_here_but_asked_of_the_node_it_is_placed_on()
    {
        Fleet fleet = await SetUpAsync(TakePolicy.Auto);
        Guid sibling = DomainId.New();
        Guid taskId = await SeedQueuedAsync(fleet, TaskType.PrReview, placedOn: sibling);

        (int result, string output) = await TakeAsync(taskId, new FakeLedger());

        result.Should().Be(ExitCodes.Ok);
        output.Should().Contain("no ledger record").And.Contain("hand it over");
        output.Should().NotContain("--force is the way on", "a task no node holds has no holder for --force to override");
        output.Should().NotContain("next dispatch sweep", "the task stays placed on that node, so this node's sweep claims nothing yet");
        (await LoadAsync(taskId)).PlacedOnNodeId.Should().Be(
            sibling, "nothing here would stop that node's dispatch claiming it while a move made here replicated");
        await ClaimRequestQueuedToAsync(sibling);
    }

    [Fact]
    public async Task The_placed_node_hands_a_queued_task_with_no_record_to_a_sibling_under_either_policy_and_never_to_another_owner()
    {
        Fleet fleet = await SetUpAsync(TakePolicy.Ask);
        Guid taskId = await SeedQueuedAsync(fleet, TaskType.PrReview, placedOn: fleet.Context.NodeId);
        Guid asker = DomainId.New();

        // A teammate's request for a queued review placed here is answered by a grant instead
        // (MemberReviewMoveTests), so the hand-over's refusal of another owner is proved on a chore.
        Guid choreId = await SeedQueuedAsync(fleet, TaskType.Chore, placedOn: fleet.Context.NodeId);
        Func<Task> fromAnotherOwner = () => ReceiveAsync(fleet, choreId, asker, "another-owners-root", new FakeLedger());
        await fromAnotherOwner.Should().ThrowAsync<DomainConflictException>().WithMessage("*another owner*");
        (await LoadAsync(choreId)).PlacedOnNodeId.Should().Be(fleet.Context.NodeId);

        ClaimRequestOutcome outcome = await ReceiveAsync(fleet, taskId, asker, fleet.Root, new FakeLedger());

        outcome.Verdict.Should().Be(ClaimRequestVerdict.Granted, "nothing runs here to protect, so even take-policy ask hands it over");
        TaskAggregate task = await LoadAsync(taskId);
        task.State.Should().Be(TaskState.Queued);
        task.PlacedOnNodeId.Should().Be(asker);
        task.PendingTakeRequestedByNodeId.Should().BeNull("nothing is left pending for anyone to answer");
        Action askers = () => TaskDecider.Claim(task, asker, fleet.Context.OwnerId, DomainId.New(), Now, fleet.Root);
        askers.Should().NotThrow("the asking node's dispatch claims it next");
        Action mine = () => TaskDecider.Claim(task, fleet.Context.NodeId, fleet.Context.OwnerId, DomainId.New(), Now, fleet.Root);
        mine.Should().Throw<DomainConflictException>().WithMessage("*placed on node*", "the node that handed it over never claims it after");
        await using IQuerySession session = _postgres.Store.QuerySession();
        (await session.Query<MessageDetails>().ToListAsync(CancellationToken.None)).Should().ContainSingle(message =>
            message.Kind == MessageKind.ClaimGranted.Value && message.To == MessageAudience.Node(asker).Value);
    }

    [Fact]
    public async Task A_hand_over_whose_reply_cannot_be_queued_records_nothing()
    {
        Fleet fleet = await SetUpAsync(TakePolicy.Auto);
        Guid taskId = await SeedQueuedAsync(fleet, TaskType.Chore, placedOn: fleet.Context.NodeId);
        Guid asker = DomainId.New();

        // The reply takes this node's first seq, so a stream already started at that id, holding an
        // event that projects no MessageDetails, makes the reply's own write collide.
        await using (IDocumentSession blocker = _postgres.Store.LightweightSession())
        {
            blocker.Events.StartStream(
                MessageStreamId.ForMessage(fleet.Context.NodeId, fleet.Project.Id, 1),
                new ReplySeqTaken("occupies the reply's stream id"));
            await blocker.SaveChangesAsync(CancellationToken.None);
        }

        Func<Task> receive = () => ReceiveAsync(fleet, taskId, asker, fleet.Root, new FakeLedger());

        (await receive.Should().ThrowAsync<Exception>()).Which.Should().NotBeOfType<DomainConflictException>();
        (await LoadAsync(taskId)).PlacedOnNodeId.Should().Be(
            fleet.Context.NodeId, "a placement moved with no reply would leave the asker's ask unanswered");
        await NoClaimGrantedQueuedAsync();
    }

    [Fact]
    public async Task A_hand_over_that_loses_its_fence_to_a_claim_here_records_nothing_and_says_so()
    {
        Fleet fleet = await SetUpAsync(TakePolicy.Auto);
        Guid taskId = await SeedQueuedAsync(fleet, TaskType.Chore, placedOn: fleet.Context.NodeId);
        Guid asker = DomainId.New();
        ClaimLandsBeforeSave claimFirst = new(_postgres.Store, taskId, fleet);

        Func<Task> receive = () => ReceiveAsync(fleet, taskId, asker, fleet.Root, new FakeLedger(), claimFirst);

        await receive.Should().ThrowAsync<DomainConflictException>().WithMessage("*nothing was handed over*");
        claimFirst.Fired.Should().BeTrue("the competing claim must land between the fence read and the save");
        TaskAggregate task = await LoadAsync(taskId);
        task.PlacedOnNodeId.Should().Be(fleet.Context.NodeId);
        task.HolderNodeId.Should().Be(fleet.Context.NodeId, "this node's dispatch claim won the fence");
        await NoClaimGrantedQueuedAsync();
    }

    [Fact]
    public async Task A_ledger_holder_the_asking_node_has_not_heard_about_yet_moves_nothing_and_is_asked_instead()
    {
        Fleet fleet = await SetUpAsync(TakePolicy.Auto);
        Guid sibling = DomainId.New();
        Guid taskId = await SeedQueuedAsync(fleet, TaskType.Chore, placedOn: sibling);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, taskId, new TaskRecordHolder(fleet.Root, sibling, "SIBLING", Now.AddMinutes(-1)));

        (int result, string output) = await TakeAsync(taskId, ledger);

        result.Should().Be(ExitCodes.Ok);
        output.Should().Contain("is held by").And.Contain("nothing moved");
        output.Should().NotContain("next dispatch sweep claims it");
        TaskAggregate task = await LoadAsync(taskId);
        task.PlacedOnNodeId.Should().Be(sibling, "the take moves nothing once the ledger names a holder");
        await ClaimRequestQueuedToAsync(sibling);
    }

    [Fact]
    public async Task A_sibling_claim_landing_after_the_move_wins_the_ledger_and_the_asking_node_stands_down()
    {
        Fleet fleet = await SetUpAsync(TakePolicy.Auto);
        Guid sibling = DomainId.New();
        Guid taskId = await SeedQueuedAsync(fleet, TaskType.Chore, placedOn: sibling);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, taskId, holder: null);
        (await TakeAsync(taskId, ledger)).Result.Should().Be(ExitCodes.Ok);

        // The sibling, which has not seen the re-placement yet, claims first: its claim's ledger
        // write is the conditional one DispatchEngine.TryClaimAsync makes before any run launches.
        LedgerCommitter committer = new("Test", "test@hall9k.local");
        LedgerSigningKey key = new("/does/not/matter/key");
        HolderClaimResult siblingClaim = await TaskLedgerHolder.TryClaimAsync(
            ledger, RepositoryPath, taskId, new TaskRecordHolder(fleet.Root, sibling, "SIBLING", Now), committer, key,
            CancellationToken.None);
        siblingClaim.Verdict.Should().Be(HolderClaimVerdict.Claimed);

        HolderClaimResult myClaim = await TaskLedgerHolder.TryClaimAsync(
            ledger, RepositoryPath, taskId, new TaskRecordHolder(fleet.Root, fleet.Context.NodeId, "ME", Now), committer,
            key, CancellationToken.None);
        myClaim.Verdict.Should().Be(HolderClaimVerdict.HeldByOther, "the asking node stands down and launches no second run");
        (myClaim.Holder?.NodeId).Should().Be(sibling);
    }

    [Fact]
    public async Task A_now_speed_review_parked_on_a_sibling_is_asked_for_from_the_node_its_run_is_on()
    {
        Fleet fleet = await SetUpAsync(TakePolicy.Auto);
        Guid sibling = DomainId.New();
        Guid taskId = await SeedNowSpeedReviewAsync(fleet, placedOn: sibling);

        (int result, string output) = await TakeAsync(taskId, new FakeLedger());

        result.Should().Be(ExitCodes.Ok);
        output.Should().Contain("Asked").And.Contain("runs again from the start");
        output.Should().NotContain("next dispatch sweep");
        await ClaimRequestQueuedToAsync(sibling);
        (await LoadAsync(taskId)).PlacedOnNodeId.Should().Be(sibling, "nothing moves until the sibling grants it");
    }

    [Fact]
    public async Task A_review_whose_lap_runs_on_another_node_than_its_placement_is_asked_for_from_the_lap_node()
    {
        // h9k pr review claims a review placed on one node from a sibling and leaves the placement
        // where it was, so the placed node is not where the review is running.
        Fleet fleet = await SetUpAsync(TakePolicy.Auto);
        Guid placedOn = DomainId.New();
        Guid lapNode = DomainId.New();
        Guid taskId = await SeedNowSpeedReviewAsync(fleet, placedOn, runOn: lapNode, RunState.Running);

        (int result, string output) = await TakeAsync(taskId, new FakeLedger());

        result.Should().Be(ExitCodes.Ok);
        output.Should().Contain("Asked");
        await ClaimRequestQueuedToAsync(lapNode);
    }

    [Fact]
    public async Task The_placed_node_does_not_answer_for_a_review_whose_lap_runs_on_a_sibling()
    {
        Fleet fleet = await SetUpAsync(TakePolicy.Auto);
        Guid lapNode = DomainId.New();
        Guid taskId = await SeedNowSpeedReviewAsync(fleet, placedOn: fleet.Context.NodeId, runOn: lapNode, RunState.Running);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, taskId, holder: null);

        Func<Task> receive = () => ReceiveAsync(fleet, taskId, DomainId.New(), fleet.Root, ledger);

        await receive.Should().ThrowAsync<DomainConflictException>().WithMessage("*not held by this node*");
        TaskAggregate task = await LoadAsync(taskId);
        task.State.Should().Be(TaskState.Claimed, "the lap on the sibling is still live, so nothing here may grant it");
        task.PendingTakeRequestedByNodeId.Should().BeNull();
    }

    [Fact]
    public async Task Another_owners_take_of_a_now_speed_review_asks_its_run_node_which_grants_it_to_them()
    {
        Fleet fleet = await SetUpAsync(TakePolicy.Auto);
        Guid otherOwner = DomainId.New();
        Guid othersNode = DomainId.New();
        Guid othersReview = await SeedNowSpeedReviewAsync(fleet, placedOn: othersNode, ownerId: otherOwner);

        (int result, string output) = await TakeAsync(othersReview, new FakeLedger());

        result.Should().Be(ExitCodes.Ok);
        output.Should().Contain("Asked");
        await ClaimRequestQueuedToAsync(othersNode);

        Guid mine = await SeedNowSpeedReviewAsync(fleet, placedOn: fleet.Context.NodeId);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, mine, holder: null);
        Guid asker = DomainId.New();
        string anotherRoot = new('4', 64);

        ClaimRequestOutcome outcome = await ReceiveAsync(fleet, mine, asker, anotherRoot, ledger);

        outcome.Verdict.Should().Be(ClaimRequestVerdict.Granted);
        TaskAggregate task = await LoadAsync(mine);
        task.State.Should().Be(TaskState.Queued);
        task.AssigneeOwnerFingerprint.Should().Be(anotherRoot, "the review is the asking member's alone once granted");
        task.PlacedOnNodeId.Should().Be(asker);
    }

    [Fact]
    public async Task Auto_grants_a_parked_now_speed_review_to_a_sibling_and_places_it_there()
    {
        Fleet fleet = await SetUpAsync(TakePolicy.Auto);
        Guid taskId = await SeedNowSpeedReviewAsync(fleet, placedOn: fleet.Context.NodeId);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, taskId, holder: null);
        Guid asker = DomainId.New();

        ClaimRequestOutcome outcome = await ReceiveAsync(fleet, taskId, asker, fleet.Root, ledger);

        outcome.Verdict.Should().Be(ClaimRequestVerdict.Granted);
        TaskAggregate task = await LoadAsync(taskId);
        task.State.Should().Be(TaskState.Queued);
        task.PlacedOnNodeId.Should().Be(asker);
        Action askers = () => TaskDecider.Claim(task, asker, fleet.AskerOwnerId, DomainId.New(), Now, fleet.Root);
        askers.Should().NotThrow("the review runs next on the asking node");
        Action mine = () => TaskDecider.Claim(task, fleet.Context.NodeId, fleet.Context.OwnerId, DomainId.New(), Now, fleet.Root);
        mine.Should().Throw<DomainConflictException>("the granting node never claims it back");
    }

    [Fact]
    public async Task Ask_parks_a_now_speed_review_and_grant_places_it_on_the_asker_while_refuse_leaves_it()
    {
        Fleet fleet = await SetUpAsync(TakePolicy.Ask);
        Guid granted = await SeedNowSpeedReviewAsync(fleet, placedOn: fleet.Context.NodeId);
        Guid refused = await SeedNowSpeedReviewAsync(fleet, placedOn: fleet.Context.NodeId);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, granted, holder: null);
        Guid asker = DomainId.New();

        (await ReceiveAsync(fleet, granted, asker, fleet.Root, ledger)).Verdict.Should().Be(ClaimRequestVerdict.Parked);
        (await ReceiveAsync(fleet, refused, asker, fleet.Root, ledger)).Verdict.Should().Be(ClaimRequestVerdict.Parked);

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await TaskGrantCommand.RunAsync(
                _postgres.Store, session, new TaskGrantCommand.Settings { Id = granted.ToString() }, ledger, take: null,
                new NodeKeyStore(), TimeProvider.System, CancellationToken.None);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await TaskRefuseCommand.RunAsync(
                _postgres.Store, session, new TaskRefuseCommand.Settings { Id = refused.ToString(), Reason = "Mine for now." },
                CancellationToken.None);
        }

        TaskAggregate grantedTask = await LoadAsync(granted);
        grantedTask.State.Should().Be(TaskState.Queued);
        grantedTask.PlacedOnNodeId.Should().Be(asker);

        TaskAggregate refusedTask = await LoadAsync(refused);
        refusedTask.State.Should().Be(TaskState.Claimed, "a refusal leaves the review where it was");
        refusedTask.PlacedOnNodeId.Should().Be(fleet.Context.NodeId);
        refusedTask.LastTakeRefusedReason.Should().Be("Mine for now.");
    }

    [Fact]
    public async Task Auto_grants_a_parked_queue_dispatched_review_and_places_it_on_the_asker()
    {
        Fleet fleet = await SetUpAsync(TakePolicy.Auto);
        Guid taskId = await SeedHeldReviewAsync(fleet, placed: true);
        await StoreRunAsync(taskId, nodeId: fleet.Context.NodeId, dispatchingNodeId: fleet.Context.NodeId, RunState.ReviewParked);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, taskId, new TaskRecordHolder(fleet.Root, fleet.Context.NodeId, "ME", Now.AddHours(-1)));
        Guid asker = DomainId.New();

        ClaimRequestOutcome outcome = await ReceiveAsync(fleet, taskId, asker, fleet.Root, ledger);

        outcome.Verdict.Should().Be(ClaimRequestVerdict.Granted);
        TaskAggregate task = await LoadAsync(taskId);
        task.State.Should().Be(TaskState.Queued);
        task.HolderNodeId.Should().BeNull();
        task.PlacedOnNodeId.Should().Be(asker);
    }

    [Fact]
    public async Task A_grant_within_one_owner_places_an_unplaced_task_on_the_grantee_in_every_view()
    {
        Fleet fleet = await SetUpAsync(TakePolicy.Auto);
        Guid taskId = await SeedHeldReviewAsync(fleet, placed: false);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, taskId, new TaskRecordHolder(fleet.Root, fleet.Context.NodeId, "ME", Now.AddHours(-1)));
        Guid asker = DomainId.New();

        (await ReceiveAsync(fleet, taskId, asker, fleet.Root, ledger)).Verdict.Should().Be(ClaimRequestVerdict.Granted);

        (await LoadAsync(taskId)).PlacedOnNodeId.Should().Be(asker);
        (await LoadListItemAsync(taskId)).PlacedOnNodeId.Should().Be(asker);
        (await LoadDetailsAsync(taskId)).PlacedOnNodeId.Should().Be(asker);
        await using IQuerySession query = _postgres.Store.QuerySession();
        IReadOnlyList<IEvent> events = await query.Events.FetchStreamAsync(taskId, token: CancellationToken.None);
        events[^2].Data.Should().BeOfType<TaskHolderReleased>();
        events[^1].Data.Should().BeOfType<TaskPlacementChanged>("the placement is its own event, not a new reading of the release");
    }

    [Fact]
    public async Task A_grant_to_another_owner_leaves_an_unplaced_task_unplaced()
    {
        Fleet fleet = await SetUpAsync(TakePolicy.Auto);
        Guid taskId = await SeedHeldReviewAsync(fleet, placed: false);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, taskId, new TaskRecordHolder(fleet.Root, fleet.Context.NodeId, "ME", Now.AddHours(-1)));

        (await ReceiveAsync(fleet, taskId, DomainId.New(), "another-owners-root", ledger)).Verdict
            .Should().Be(ClaimRequestVerdict.Granted);

        (await LoadAsync(taskId)).PlacedOnNodeId.Should().BeNull();
        (await LoadListItemAsync(taskId)).PlacedOnNodeId.Should().BeNull();
    }

    [Fact]
    public async Task A_grant_recorded_before_this_change_replays_to_the_placement_it_produced_then()
    {
        Fleet fleet = await SetUpAsync(TakePolicy.Auto);
        Guid unplaced = await SeedHeldReviewAsync(fleet, placed: false);
        Guid placed = await SeedHeldReviewAsync(fleet, placed: true);
        Guid grantee = DomainId.New();

        // Exactly what a grant appended before this change: the release alone, even within one owner.
        foreach (Guid taskId in new[] { unplaced, placed })
        {
            await using IDocumentSession session = _postgres.Store.LightweightSession();
            session.Events.Append(taskId, new TaskHolderReleased(taskId, Now, grantee, fleet.AskerOwnerId, fleet.Root));
            await session.SaveChangesAsync(CancellationToken.None);
        }

        (await LoadAsync(unplaced)).PlacedOnNodeId.Should().BeNull();
        (await LoadListItemAsync(unplaced)).PlacedOnNodeId.Should().BeNull();
        (await LoadDetailsAsync(unplaced)).PlacedOnNodeId.Should().BeNull();
        (await LoadAsync(placed)).PlacedOnNodeId.Should().Be(grantee);
        (await LoadListItemAsync(placed)).PlacedOnNodeId.Should().Be(grantee);
        (await LoadDetailsAsync(placed)).PlacedOnNodeId.Should().Be(grantee);
    }

    [Fact]
    public async Task Auto_refuses_while_a_now_speed_run_is_live_naming_its_start_time()
    {
        Fleet fleet = await SetUpAsync(TakePolicy.Auto);
        DateTimeOffset started = Now.AddMinutes(-7);
        Guid taskId = await SeedNowSpeedReviewAsync(
            fleet, placedOn: fleet.Context.NodeId, runState: RunState.Running, dispatchedAt: started);

        ClaimRequestOutcome outcome = await ReceiveAsync(fleet, taskId, DomainId.New(), fleet.Root, new FakeLedger());

        outcome.Verdict.Should().Be(ClaimRequestVerdict.Refused);
        outcome.RefusalReason.Should().Contain($"{started:u}");
        (await LoadAsync(taskId)).State.Should().Be(TaskState.Claimed);
    }

    [Fact]
    public async Task Auto_refuses_another_owners_request_while_a_follow_up_lap_is_live_on_a_held_review()
    {
        // A mention follow-up lap and an h9k pr review lap both run as the sentinel on a review the
        // queue already dispatched, leaving its holder in place; before this change the live-run
        // check matched NodeId alone and granted under the lap. Applies across owners too.
        Fleet fleet = await SetUpAsync(TakePolicy.Auto);
        Guid taskId = await SeedHeldReviewAsync(fleet, placed: true);
        await StoreRunAsync(taskId, nodeId: fleet.Context.NodeId, dispatchingNodeId: fleet.Context.NodeId, RunState.ReviewParked);
        DateTimeOffset lapStarted = Now.AddMinutes(-3);
        await StoreRunAsync(taskId, nodeId: Guid.Empty, dispatchingNodeId: fleet.Context.NodeId, RunState.Running, lapStarted);
        FakeLedger ledger = new();
        await SeedRecordAsync(ledger, taskId, new TaskRecordHolder(fleet.Root, fleet.Context.NodeId, "ME", Now.AddHours(-1)));
        int writesBefore = ledger.Writes.Count;

        ClaimRequestOutcome outcome = await ReceiveAsync(fleet, taskId, DomainId.New(), "another-owners-root", ledger);

        outcome.Verdict.Should().Be(ClaimRequestVerdict.Refused);
        outcome.RefusalReason.Should().Contain($"{lapStarted:u}");
        ledger.Writes.Should().HaveCount(writesBefore);
        (await LoadAsync(taskId)).HolderNodeId.Should().Be(fleet.Context.NodeId);
    }

    [Fact]
    public async Task A_review_lap_attached_to_the_parked_run_holds_off_both_the_auto_answer_and_a_grant()
    {
        // h9k pr review attaching to an already-parked run records only the lap on the task: the
        // run stays ReviewParked on the node that dispatched it, so no live-run check sees the lap.
        Fleet autoFleet = await SetUpAsync(TakePolicy.Auto);
        Guid autoTask = await SeedNowSpeedReviewAsync(autoFleet, placedOn: autoFleet.Context.NodeId);
        Guid autoLapRun = await OpenLapOnCurrentRunAsync(autoTask);

        ClaimRequestOutcome outcome = await ReceiveAsync(autoFleet, autoTask, DomainId.New(), autoFleet.Root, new FakeLedger());

        outcome.Verdict.Should().Be(ClaimRequestVerdict.Refused);
        outcome.RefusalReason.Should().Contain("review lap").And.Contain(autoLapRun.ToString());
        TaskAggregate refused = await LoadAsync(autoTask);
        refused.State.Should().Be(TaskState.Claimed);
        refused.ReviewLapOpen.Should().BeTrue("the person's lap is left open");

        Fleet askFleet = await SetUpAsync(TakePolicy.Ask);
        Guid askTask = await SeedNowSpeedReviewAsync(askFleet, placedOn: askFleet.Context.NodeId);
        FakeLedger ledger = new();
        (await ReceiveAsync(askFleet, askTask, DomainId.New(), askFleet.Root, ledger)).Verdict
            .Should().Be(ClaimRequestVerdict.Parked);
        await OpenLapOnCurrentRunAsync(askTask);

        await using IDocumentSession session = _postgres.Store.LightweightSession();
        Func<Task> grant = () => TaskGrantCommand.RunAsync(
            _postgres.Store, session, new TaskGrantCommand.Settings { Id = askTask.ToString() }, ledger, take: null,
            new NodeKeyStore(), TimeProvider.System, CancellationToken.None);

        await grant.Should().ThrowAsync<DomainConflictException>().WithMessage("*review lap*");
        (await LoadAsync(askTask)).State.Should().Be(TaskState.Claimed);
    }

    [Fact]
    public async Task Grant_under_ask_refuses_while_a_sentinel_run_is_live_naming_its_start_time()
    {
        Fleet fleet = await SetUpAsync(TakePolicy.Ask);
        Guid taskId = await SeedNowSpeedReviewAsync(fleet, placedOn: fleet.Context.NodeId);
        FakeLedger ledger = new();
        (await ReceiveAsync(fleet, taskId, DomainId.New(), fleet.Root, ledger)).Verdict.Should().Be(ClaimRequestVerdict.Parked);
        DateTimeOffset started = Now.AddMinutes(-2);
        await StoreRunAsync(taskId, nodeId: Guid.Empty, dispatchingNodeId: fleet.Context.NodeId, RunState.Running, started);

        await using IDocumentSession session = _postgres.Store.LightweightSession();
        Func<Task> grant = () => TaskGrantCommand.RunAsync(
            _postgres.Store, session, new TaskGrantCommand.Settings { Id = taskId.ToString() }, ledger, take: null,
            new NodeKeyStore(), TimeProvider.System, CancellationToken.None);

        await grant.Should().ThrowAsync<DomainConflictException>().WithMessage($"*{started:u}*");
        (await LoadAsync(taskId)).State.Should().Be(TaskState.Claimed);
    }

    private sealed record Fleet(ProjectDetails Project, BootstrapContext Context, string Root, Guid AskerOwnerId);

    private async Task<Fleet> SetUpAsync(TakePolicy policy)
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

        Guid projectId = DomainId.New();
        ProjectDetails project = new()
        {
            Id = projectId, Name = $"fleet-{projectId:N}"[..12], RepositoryPath = RepositoryPath, BaseBranch = "main",
            TakePolicy = policy, BranchNameTemplate = BranchNameTemplate.Default,
        };
        session.Store(project);
        await session.SaveChangesAsync(CancellationToken.None);

        // Owner ids are minted per install; a sibling of the same owner shares only the root.
        return new Fleet(project, context, owner.RootFingerprint ?? key.Fingerprint, DomainId.New());
    }

    private async Task<Guid> SeedQueuedAsync(Fleet fleet, TaskType type, Guid placedOn)
    {
        Guid taskId = DomainId.New();
        (TaskAggregate task, object[] lifecycle) = Start(fleet, taskId, type);
        TaskPlacementChanged placement = TaskDecider.SetPlacement(task, placedOn, Now, fleet.Context.OwnerId);
        await StartStreamAsync(taskId, [.. lifecycle, placement]);
        return taskId;
    }

    /// <summary>
    /// A review claimed at the now speed with the sentinel, and the claim's own run record: a
    /// sentinel run whose dispatching node is <paramref name="runOn"/>, the placed node unless a
    /// test says otherwise. Another owner's review is seeded under <paramref name="ownerId"/>.
    /// </summary>
    private async Task<Guid> SeedNowSpeedReviewAsync(
        Fleet fleet, Guid placedOn, Guid? runOn = null, RunState? runState = null, DateTimeOffset? dispatchedAt = null,
        Guid? ownerId = null)
    {
        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();
        Guid owner = ownerId ?? fleet.Context.OwnerId;
        (TaskAggregate task, object[] lifecycle) = Start(fleet, taskId, TaskType.PrReview, owner);
        TaskPlacementChanged placement = TaskDecider.SetPlacement(task, placedOn, Now, owner);
        task.Apply(placement);
        TaskClaimed claimed = TaskDecider.ClaimDeliberately(
            task, owner, runId, Now.AddHours(-1), dependencyOverrideAcknowledged: false,
            ownerRootFingerprint: ownerId is null ? fleet.Root : null);
        await StartStreamAsync(taskId, [.. lifecycle, placement, claimed]);
        await StoreRunAsync(
            taskId, nodeId: Guid.Empty, dispatchingNodeId: runOn ?? placedOn, runState ?? RunState.ReviewParked,
            dispatchedAt, runId);
        return taskId;
    }

    private async Task<Guid> SeedHeldReviewAsync(Fleet fleet, bool placed)
    {
        // Seeded unplaced, claimed, then placed: Claim refuses a task placed on any other node.
        Guid taskId = DomainId.New();
        (TaskAggregate task, object[] lifecycle) = Start(fleet, taskId, TaskType.PrReview);
        TaskClaimed claimed = TaskDecider.Claim(
            task, fleet.Context.NodeId, fleet.Context.OwnerId, DomainId.New(), Now.AddHours(-1), fleet.Root);
        task.Apply(claimed);
        object[] events = placed
            ? [.. lifecycle, claimed, TaskDecider.SetPlacement(task, fleet.Context.NodeId, Now, fleet.Context.OwnerId)]
            : [.. lifecycle, claimed];
        await StartStreamAsync(taskId, events);
        return taskId;
    }

    private static (TaskAggregate Task, object[] Events) Start(Fleet fleet, Guid taskId, TaskType type) =>
        Start(fleet, taskId, type, fleet.Context.OwnerId);

    private static (TaskAggregate Task, object[] Events) Start(Fleet fleet, Guid taskId, TaskType type, Guid ownerId)
    {
        ExternalReference? reference = type == TaskType.PrReview
            ? new ExternalReference(WorkItemProvider.GitHubPullRequest, "acme/web#42")
            : null;
        return TaskSeed.Start(
            TaskDecider.Add(taskId, fleet.Project.Id, "Review acme/web#42", ["done"], type, null, null, reference, Now, ownerId),
            ownerId, Now);
    }

    private async Task StartStreamAsync(Guid taskId, object[] events)
    {
        await using IDocumentSession session = _postgres.Store.LightweightSession();
        session.Events.StartStream<TaskAggregate>(taskId, events);
        await session.SaveChangesAsync(CancellationToken.None);
    }

    private async Task StoreRunAsync(
        Guid taskId, Guid nodeId, Guid dispatchingNodeId, RunState state, DateTimeOffset? dispatchedAt = null,
        Guid? runId = null)
    {
        await using IDocumentSession session = _postgres.Store.LightweightSession();
        session.Store(new RunDetails
        {
            Id = runId ?? DomainId.New(), TaskId = taskId, NodeId = nodeId, DispatchingNodeId = dispatchingNodeId, State = state,
            DispatchedAt = dispatchedAt ?? Now.AddHours(-1),
        });
        await session.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Opens an h9k pr review lap on the task's current run, the attach path that leaves the run itself untouched.</summary>
    private async Task<Guid> OpenLapOnCurrentRunAsync(Guid taskId)
    {
        TaskAggregate task = await LoadAsync(taskId);
        Guid runId = task.CurrentRunId ?? throw new InvalidOperationException("The seeded review has no current run.");
        await using IDocumentSession session = _postgres.Store.LightweightSession();
        session.Events.Append(taskId, new PullRequestReviewLapOpened(
            DomainId.New(), runId, "/does/not/matter/lap", "https://github.com/acme/web/pull/42", Now, task.AssignedOwnerId ?? Guid.Empty));
        await session.SaveChangesAsync(CancellationToken.None);
        return runId;
    }

    private async Task<(int Result, string Output)> TakeAsync(Guid taskId, ILedger ledger)
    {
        int result = 0;
        // A move rings the doorbell, which resolves its own connection rather than this fixture's.
        using ScopedConnectionString connection = new(_postgres.ConnectionString);
        string output = await ScopedAnsiConsoleCapture.CaptureAsync(async () =>
        {
            await using IDocumentSession session = _postgres.Store.LightweightSession();
            result = await TaskTakeCommand.RunAsync(
                _postgres.Store, session, new TaskTakeCommand.Settings { Id = taskId.ToString(), Reason = "Room on this node." },
                ledger, new FakeLedgerChainReader(new TrustChain(new Dictionary<string, TrustedOwner>(), [])), take: null,
                new NodeKeyStore(), new FixedClock(Now), CancellationToken.None);
        });
        return (result, output);
    }

    private async Task<ClaimRequestOutcome> ReceiveAsync(
        Fleet fleet, Guid taskId, Guid askerNodeId, string askerRoot, ILedger ledger,
        IDocumentSessionListener? listener = null)
    {
        SessionOptions options = new() { Tracking = DocumentTracking.None };
        if (listener is not null)
        {
            options.Listeners.Add(listener);
        }

        await using IDocumentSession session = _postgres.Store.OpenSession(options);
        (LedgerCommitter committer, LedgerSigningKey signingKey, string ownerFingerprint) =
            await TaskRecordPublication.ResolveIdentityAsync(session, fleet.Context, CancellationToken.None);
        ProjectDetails project = (await session.LoadAsync<ProjectDetails>(fleet.Project.Id, CancellationToken.None))!;
        ClaimEnvelopeCodec.ClaimRequestRecord request = new(
            taskId, askerNodeId, fleet.AskerOwnerId, askerRoot, "Room on that node.", null);
        return await ClaimRequestEngine.ReceiveRequestAsync(
            _postgres.Store, session, project, taskId, request, ledger, committer, signingKey, take: null,
            fleet.Context.NodeId, ownerFingerprint, Now, CancellationToken.None);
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

    private async Task<TaskDetails> LoadDetailsAsync(Guid taskId)
    {
        await using IQuerySession session = _postgres.Store.QuerySession();
        return (await session.LoadAsync<TaskDetails>(taskId, CancellationToken.None))!;
    }

    private async Task NoClaimRequestQueuedAsync()
    {
        await using IQuerySession session = _postgres.Store.QuerySession();
        (await session.Query<MessageDetails>().ToListAsync(CancellationToken.None))
            .Should().NotContain(message => message.Kind == MessageKind.ClaimRequest.Value);
    }

    private async Task NoClaimGrantedQueuedAsync()
    {
        await using IQuerySession session = _postgres.Store.QuerySession();
        (await session.Query<MessageDetails>().ToListAsync(CancellationToken.None))
            .Should().NotContain(message => message.Kind == MessageKind.ClaimGranted.Value);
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
            taskId, "fleet-test", "chore", "Review acme/web#42", ["done"], null, null,
            PreApprovalMode.Off, null, [], null, null, TaskRecordCaps.None, "owner-a-fingerprint",
            new TaskOrigin(DomainId.New(), "ORIGIN-NODE", taskId, "task/review", Now), holder);
        await ledger.WriteAsync(
            new LedgerWriteRequest(
                RepositoryPath, LedgerRefRegistry.Records.RefspecSource, LedgerRefRegistry.RecordPath(taskId),
                record.ToYaml(), null, "seed", new LedgerCommitter("Test", "test@hall9k.local"),
                new LedgerSigningKey("/does/not/matter/key")),
            CancellationToken.None);
    }

    /// <summary>An event no projection reads, so a stream holding it has no MessageDetails for the outbox's seq to see.</summary>
    private sealed record ReplySeqTaken(string Why);

    /// <summary>
    /// Commits this node's dispatch claim through a second session the first time the engine's session
    /// saves: the one gap between the hand-over's fence read and its write that no caller can reach.
    /// </summary>
    private sealed class ClaimLandsBeforeSave(IDocumentStore store, Guid taskId, Fleet fleet) : DocumentSessionListenerBase
    {
        public bool Fired { get; private set; }

        public override async Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken token)
        {
            if (Fired)
            {
                return;
            }

            Fired = true;
            await using IDocumentSession competing = store.LightweightSession();
            TaskAggregate task = (await competing.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: token))!;
            competing.Events.Append(
                taskId, TaskDecider.Claim(task, fleet.Context.NodeId, fleet.Context.OwnerId, DomainId.New(), Now, fleet.Root));
            await competing.SaveChangesAsync(token);
        }
    }
}
