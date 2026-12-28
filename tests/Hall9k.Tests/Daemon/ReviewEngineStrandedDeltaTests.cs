using FluentAssertions;
using Hall9k.Connectors.Processes;
using Hall9k.Connectors.Worktrees;
using Hall9k.Daemon;
using Hall9k.Daemon.Closeout;
using Hall9k.Daemon.Review;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Projections;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Hall9k.Tests.Daemon;

/// <summary>
/// <see cref="ReviewEngine.CaptureStrandedDeltaAsync(ReviewEngine.ReviewContext, string?, CancellationToken)"/>
/// splitting a merged branch at the head GitHub reported as merged, proven over a fake git
/// <see cref="ProcessRunner"/> that models a branch as an ordered list of commits, and a fake
/// <c>gh</c> runner behind <see cref="GitHubPullRequestInspector"/> for where that head comes from.
/// No real repository and no GitHub call: the fake answers <c>git cherry</c> the way a squash
/// merge makes it answer (every branch commit reads as unmatched), so any test that wrongly falls
/// through to the patch-id comparison sees the whole branch come back stranded.
/// </summary>
public sealed class ReviewEngineStrandedDeltaTests : IDisposable
{
    private static readonly string Commit1 = new('1', 40);
    private static readonly string Commit2 = new('2', 40);
    private static readonly string Commit3 = new('3', 40);
    private static readonly string Commit4 = new('4', 40);

    private readonly string _worktreePath = Directory.CreateTempSubdirectory("hall9k-stranded-delta-").FullName;

    public void Dispose() => Directory.Delete(_worktreePath, recursive: true);

    public static TheoryData<string> MergeMethods() =>
        [MergeMethod.Rebase.Value, MergeMethod.SemiLinear.Value, MergeMethod.Squash.Value];

    /// <summary>
    /// A branch of commits beyond the base, oldest first, the last being HEAD, answering every git
    /// call the capture makes and recording each one so a test can assert the issued sequence.
    /// </summary>
    private sealed class FakeBranch(params string[] commits)
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public int? RevListExitCode { get; init; }

        /// <summary>Branch commits the fetched <c>origin/main</c> already reaches, which a listing that excludes it leaves out.</summary>
        public IReadOnlyCollection<string> OnUpstream { get; init; } = [];

        public Task<ProcessResult> Run(
            string fileName, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken cancellationToken)
        {
            Calls.Add(arguments);
            fileName.Should().Be("git");
            return Task.FromResult(arguments[0] switch
            {
                "fetch" => Ok(string.Empty),
                "merge-base" => new ProcessResult(IsAncestorExitCode(arguments[2]), string.Empty, string.Empty),
                "rev-list" => RevListExitCode is { } exitCode
                    ? new ProcessResult(exitCode, string.Empty, "rev-list failed")
                    : Ok(string.Join('\n', Listed(arguments))),
                "cherry" => Ok(string.Join('\n', commits.Select(commit => $"+ {commit} subject {commit[..1]}"))),
                "log" => Ok($"{arguments[3][..7]} subject {arguments[3][..1]}\n"),
                "format-patch" => Ok($"patch for {arguments[3]}\n"),
                _ => throw new InvalidOperationException($"unexpected git subcommand: {arguments[0]}"),
            });
        }

        public IEnumerable<string> Subcommands => Calls.Select(call => call[0]);

        private int IsAncestorExitCode(string commit) => commits.Contains(commit) ? 0 : 1;

        /// <summary><c>rev-list HEAD ^merged ^origin/main</c>: after the merged head, less what the upstream reaches only when the listing excludes it.</summary>
        private IEnumerable<string> Listed(IReadOnlyList<string> arguments)
        {
            string mergedHead = arguments.Single(argument => argument.StartsWith('^') && argument != "^origin/main")[1..];
            bool excludesUpstream = arguments.Contains("^origin/main");
            return commits.SkipWhile(c => c != mergedHead).Skip(1)
                .Where(commit => !excludesUpstream || !OnUpstream.Contains(commit));
        }

        private static ProcessResult Ok(string output) => new(0, output, string.Empty);
    }

    private sealed class LockOnlyWorktreeManager : IWorktreeManager
    {
        public Task<IAsyncDisposable> AcquireRepositoryLockAsync(string repositoryPath, CancellationToken cancellationToken) =>
            Task.FromResult<IAsyncDisposable>(NoOpLock.Instance);

        public Task<Worktree> CreateAsync(WorktreeRequest request, CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<Worktree> CheckoutExistingAsync(FollowUpWorktreeRequest request, CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<Worktree> CreatePrReviewCheckoutAsync(PrReviewWorktreeRequest request, CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task RemoveAsync(string repositoryPath, string worktreePath, CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task DeletePrReviewTrackingRefAsync(string repositoryPath, int pullRequestNumber, CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task DeleteBranchEverywhereAsync(
            string repositoryPath, string branch, Func<CancellationToken, Task<RemoteBranchDeletionOwner>> readRemoteDeletion, CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task PruneAsync(string repositoryPath, CancellationToken cancellationToken) => throw new NotImplementedException();

        public Task<CheckoutRefresh> RefreshReadingCheckoutAsync(
            string checkoutPath, string branch, CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<IAsyncDisposable> AcquireCheckoutLockAsync(string checkoutPath, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
    }

    private sealed class NoOpLock : IAsyncDisposable
    {
        public static readonly NoOpLock Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static ReviewEngine NewEngine(FakeBranch branch) => new(
        store: null!,
        executor: null!,
        processManager: null!,
        verification: null!,
        Options.Create(new DaemonOptions()),
        NullLogger<ReviewEngine>.Instance,
        new LockOnlyWorktreeManager(),
        processRunner: null!,
        branch.Run,
        stackedParents: null!,
        launchHold: null!,
        inspector: null!,
        closeout: null!);

    private ReviewEngine.ReviewContext NewContext(MergeMethod mergeMethod) => new(
        RunId: Guid.NewGuid(),
        TaskId: Guid.NewGuid(),
        Run: new RunDetails { WorktreePath = _worktreePath, BaseBranch = "main" },
        Task: new TaskDetails(),
        Project: new ProjectDetails { RepositoryPath = "/repo", BaseBranch = "main", MergeMethod = mergeMethod },
        PriorRulings: [],
        PriorHumanDirectedInteractions: [],
        PriorBoundaryApprovals: [],
        PriorHumanFixes: []);

    /// <summary>The head the capture is handed, read the way production reads it: GitHub's own headRefOid from the one state call.</summary>
    private static async Task<string?> MergedHeadReportedByGitHubAsync(string headRefOidJson)
    {
        List<IReadOnlyList<string>> ghCalls = [];
        GitHubPullRequestInspector inspector = new((fileName, arguments, _, _) =>
        {
            fileName.Should().Be("gh");
            ghCalls.Add(arguments);
            return Task.FromResult(new ProcessResult(
                0,
                $$"""{"state":"MERGED","mergedAt":"2026-11-28T10:00:00Z","closedAt":"2026-11-28T10:00:00Z"{{headRefOidJson}}}""",
                string.Empty));
        });

        PullRequestStateSnapshot snapshot = await inspector.InspectStateAsync(
            "/repo", "https://github.com/owner/repo/pull/7", 7, CancellationToken.None);

        snapshot.IsMerged.Should().BeTrue();
        ghCalls.Should().ContainSingle("the merged head rides the merge check's own state call, never a second remote read");
        return snapshot.HeadCommit;
    }

    [Fact]
    public async Task The_state_read_asks_GitHub_for_the_head_in_the_same_call_and_carries_it()
    {
        List<IReadOnlyList<string>> ghCalls = [];
        GitHubPullRequestInspector inspector = new((_, arguments, _, _) =>
        {
            ghCalls.Add(arguments);
            return Task.FromResult(new ProcessResult(
                0, $$"""{"state":"MERGED","mergedAt":null,"closedAt":null,"headRefOid":"{{Commit3}}"}""", string.Empty));
        });

        PullRequestStateSnapshot snapshot = await inspector.InspectStateAsync(
            "/repo", "https://github.com/owner/repo/pull/7", 7, CancellationToken.None);

        snapshot.HeadCommit.Should().Be(Commit3);
        ghCalls.Should().ContainSingle().Subject.Should().Equal(
            "pr", "view", "7", "--json", "state,mergedAt,closedAt,headRefOid");
    }

    [Fact]
    public async Task A_squash_merge_at_HEAD_of_a_three_commit_branch_is_confirmed_empty()
    {
        FakeBranch branch = new(Commit1, Commit2, Commit3);
        string? mergedHead = await MergedHeadReportedByGitHubAsync($$""","headRefOid":"{{Commit3}}" """);

        ReviewEngine.StrandedDeltaCapture capture = await NewEngine(branch).CaptureStrandedDeltaAsync(
            NewContext(MergeMethod.Squash), mergedHead, CancellationToken.None);

        capture.Should().Be(ReviewEngine.StrandedDeltaCapture.ConfirmedEmpty,
            "every commit up to the head GitHub squash-merged landed, so there is nothing to re-land");
        branch.Subcommands.Should().Equal("fetch", "merge-base", "rev-list");
        branch.Calls[1].Should().Equal("merge-base", "--is-ancestor", Commit3, "HEAD");
        branch.Calls[2].Should().Equal("rev-list", "--reverse", "--no-merges", "HEAD", $"^{Commit3}", "^origin/main");
    }

    [Theory]
    [MemberData(nameof(MergeMethods))]
    public async Task A_commit_pushed_after_the_merged_head_is_the_only_one_stranded(string mergeMethod)
    {
        FakeBranch branch = new(Commit1, Commit2, Commit3, Commit4);
        string? mergedHead = await MergedHeadReportedByGitHubAsync($$""","headRefOid":"{{Commit3}}" """);

        ReviewEngine.StrandedDeltaCapture capture = await NewEngine(branch).CaptureStrandedDeltaAsync(
            NewContext(MergeMethod.Resolve(mergeMethod)), mergedHead, CancellationToken.None);

        capture.CaptureFailed.Should().BeFalse();
        capture.Delta.Should().NotBeNull();
        ReviewEngine.StrandedDelta delta = capture.Delta.GetValueOrDefault();
        delta.CommitSummaries.Should().Equal($"{Commit4[..7]} subject 4");
        delta.Patch.Should().Be($"patch for {Commit4}\n");
        delta.ComparedByPatchContent.Should().BeFalse();
        branch.Subcommands.Should().NotContain("cherry");
        branch.Calls.Where(call => call[0] is "log" or "format-patch").Should().OnlyContain(call => call[3] == Commit4,
            "no commit at or before the merged head is read into the delta");
    }

    [Theory]
    [MemberData(nameof(MergeMethods))]
    public async Task A_commit_the_base_already_reaches_after_the_merged_head_is_not_stranded(string mergeMethod)
    {
        // HEAD moved onto the base after the merge (a merge of origin/main, or the pre-final-pass
        // rebase fast-forwarding it), bringing in Commit4, which is already on main.
        FakeBranch branch = new(Commit1, Commit2, Commit3, Commit4) { OnUpstream = [Commit4] };

        ReviewEngine.StrandedDeltaCapture capture = await NewEngine(branch).CaptureStrandedDeltaAsync(
            NewContext(MergeMethod.Resolve(mergeMethod)), Commit3, CancellationToken.None);

        capture.Should().Be(ReviewEngine.StrandedDeltaCapture.ConfirmedEmpty,
            "a commit the base already reaches landed, the same as the patch-id comparison reads it");
        branch.Subcommands.Should().NotContain("cherry");
    }

    [Theory]
    [InlineData("")]
    [InlineData(""","headRefOid":"" """)]
    [InlineData(""","headRefOid":"   " """)]
    [InlineData(""","headRefOid":null """)]
    public async Task An_unreported_merged_head_falls_back_to_the_patch_id_comparison(string headRefOidJson)
    {
        FakeBranch branch = new(Commit1, Commit2, Commit3);
        string? mergedHead = await MergedHeadReportedByGitHubAsync(headRefOidJson);

        ReviewEngine.StrandedDeltaCapture capture = await NewEngine(branch).CaptureStrandedDeltaAsync(
            NewContext(MergeMethod.Squash), mergedHead, CancellationToken.None);

        AssertFellBackToCherry(branch, capture);
        branch.Subcommands.Should().NotContain("merge-base", "a blank head is never handed to git");
    }

    [Fact]
    public async Task A_merged_head_HEAD_does_not_contain_falls_back_to_the_patch_id_comparison()
    {
        FakeBranch branch = new(Commit1, Commit2, Commit3);
        string? mergedHead = await MergedHeadReportedByGitHubAsync($$""","headRefOid":"{{Commit4}}" """);

        ReviewEngine.StrandedDeltaCapture capture = await NewEngine(branch).CaptureStrandedDeltaAsync(
            NewContext(MergeMethod.Squash), mergedHead, CancellationToken.None);

        AssertFellBackToCherry(branch, capture);
        branch.Subcommands.Should().Contain("merge-base").And.NotContain("rev-list");
    }

    [Fact]
    public async Task A_merged_head_not_shaped_like_a_commit_id_is_never_handed_to_git()
    {
        FakeBranch branch = new(Commit1, Commit2, Commit3);

        ReviewEngine.StrandedDeltaCapture capture = await NewEngine(branch).CaptureStrandedDeltaAsync(
            NewContext(MergeMethod.Squash), "--output=/tmp/x", CancellationToken.None);

        AssertFellBackToCherry(branch, capture);
        branch.Subcommands.Should().NotContain("merge-base");
    }

    [Fact]
    public async Task A_failed_listing_after_the_merged_head_falls_back_to_the_patch_id_comparison()
    {
        FakeBranch branch = new(Commit1, Commit2, Commit3) { RevListExitCode = 128 };

        ReviewEngine.StrandedDeltaCapture capture = await NewEngine(branch).CaptureStrandedDeltaAsync(
            NewContext(MergeMethod.Squash), Commit3, CancellationToken.None);

        AssertFellBackToCherry(branch, capture);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_re_land_draft_carries_the_squash_caveat_only_for_a_patch_content_comparison(bool comparedByPatchContent)
    {
        TaskAggregate originatingTask = new();
        originatingTask.Apply(new TaskAdded(
            Guid.NewGuid(), Guid.NewGuid(), "Ship the feature", ["it ships"], TaskType.Feature, AgentContext: null,
            Constraints: null, ExternalReference: null, DateTimeOffset.UtcNow, Guid.NewGuid()));

        TaskAdded added = ReLandDraftTask.Compose(
            Guid.NewGuid(), originatingTask, Guid.NewGuid(), "task/some-branch", "https://github.com/owner/repo/pull/7",
            "/home/re-land.patch", "/home/re-land-commits.txt", ["abc1234 subject"], comparedByPatchContent,
            DateTimeOffset.UtcNow, Guid.NewGuid());

        if (comparedByPatchContent)
        {
            added.AgentContext.Should().Contain("cannot recognise a squash merge");
        }
        else
        {
            added.AgentContext.Should().NotContain("squash");
        }
    }

    /// <summary>The fallback ran: cherry was asked, and its squash-shaped answer (every commit unmatched) came back as the delta, marked as such.</summary>
    private static void AssertFellBackToCherry(FakeBranch branch, ReviewEngine.StrandedDeltaCapture capture)
    {
        capture.CaptureFailed.Should().BeFalse("a head the capture cannot use is a reason to fall back, never a failed capture");
        branch.Subcommands.Should().Contain("cherry");
        capture.Delta.Should().NotBeNull("the fallback neither reports nothing stranded nor fails");
        ReviewEngine.StrandedDelta delta = capture.Delta.GetValueOrDefault();
        delta.CommitSummaries.Should().HaveCount(3);
        delta.ComparedByPatchContent.Should().BeTrue();
    }
}
