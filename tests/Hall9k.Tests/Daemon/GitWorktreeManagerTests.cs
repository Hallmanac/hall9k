using System.Diagnostics;
using FluentAssertions;
using Hall9k.Connectors.Worktrees;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hall9k.Tests.Daemon;

/// <summary>
/// <c>[Collection("RealProcessSpawn")]</c> (Decisions Log PLACEHOLDER-f70cc244): this class's real
/// <c>git</c> subprocess spawns (worktree create, clone, fetch — dozens per test) ran concurrently
/// with <see cref="Hall9k.Tests.Daemon.ProcessManagerParityTests"/> in xUnit's default parallel
/// collections on windows-latest and starved its own nested process spawn/teardown; see that
/// class's own doc comment for the evidence and the shared collection this joins.
/// </summary>
[Collection("RealProcessSpawn")]
[Trait("Category", "RealProcessSpawn")]
public sealed class GitWorktreeManagerTests : IDisposable
{
    private readonly string _root;
    private readonly string _originPath;
    private readonly string _seedPath;
    private readonly string _repositoryPath;
    private readonly GitWorktreeManager _manager = new(NullLogger<GitWorktreeManager>.Instance);

    public GitWorktreeManagerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"hall9k-wt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);

        // A bare "origin" with one commit on main, cloned locally — so origin/main exists,
        // mirroring the real layout (bare repo + sibling worktrees).
        _originPath = Path.Combine(_root, "origin.git");
        _seedPath = Path.Combine(_root, "seed");
        Git(_root, $"init --bare -b main \"{_originPath}\"");
        Git(_root, $"clone \"{_originPath}\" \"{_seedPath}\"");
        File.WriteAllText(Path.Combine(_seedPath, "README.md"), "# seed\n");
        Git(_seedPath, "add -A");
        Git(_seedPath, "-c user.name=Test -c user.email=test@test commit -m init");
        Git(_seedPath, "push origin main");

        _repositoryPath = Path.Combine(_root, "repo");
        Git(_root, $"clone \"{_originPath}\" \"{_repositoryPath}\"");

        // Every worktree GitWorktreeManager cuts shares this repo's config, and content
        // assertions below compare exact bytes written with File.WriteAllText — a Windows
        // runner's default core.autocrlf=true would rewrite LF to CRLF on the checkouts that
        // exercise the recompose-recreate paths, failing those assertions on content git never
        // actually changed.
        Git(_repositoryPath, "config core.autocrlf false");
    }

    [Fact]
    public async Task Creates_worktree_on_a_no_track_branch_from_origin_main()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        WorktreeRequest request = Request("Add rate limiting to auth endpoints");

        Worktree worktree = await _manager.CreateAsync(request, cts.Token);

        worktree.StartPoint.Should().Be("origin/main");
        worktree.Branch.Should().StartWith("task/").And.Contain("add-rate-limiting");
        Directory.Exists(worktree.Path).Should().BeTrue();
        Path.GetFileName(worktree.Path).Should().StartWith("wt-");

        // --no-track: the branch must have no upstream configured.
        (int exitCode, string _) = TryGit(worktree.Path, $"config branch.{worktree.Branch}.remote");
        exitCode.Should().NotBe(0, "the task branch must not track origin/main");

        (_, string current) = TryGit(worktree.Path, "branch --show-current");
        current.Trim().Should().Be(worktree.Branch);
    }

    [Fact]
    public async Task Five_parallel_creations_against_one_repo_all_succeed()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));

        Worktree[] worktrees = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(i => _manager.CreateAsync(Request($"Parallel task {i}"), cts.Token)));

        worktrees.Select(w => w.Path).Distinct().Should().HaveCount(5);
        worktrees.Should().OnlyContain(w => Directory.Exists(w.Path));
    }

    /// <summary>
    /// h9k task drive runs a second, unsynchronized GitWorktreeManager in the CLI process
    /// against the same repository the daemon's own singleton touches (adversarial review,
    /// cycle 4) — the in-process semaphore alone cannot serialize two separate instances, so
    /// this proves the cross-process file lock does.
    /// </summary>
    [Fact]
    public async Task Five_parallel_creations_from_two_unsynchronized_manager_instances_all_succeed()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        GitWorktreeManager other = new(NullLogger<GitWorktreeManager>.Instance);

        Worktree[] worktrees = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(i => (i % 2 == 0 ? _manager : other).CreateAsync(Request($"Cross process task {i}"), cts.Token)));

        worktrees.Select(w => w.Path).Distinct().Should().HaveCount(5);
        worktrees.Should().OnlyContain(w => Directory.Exists(w.Path));
    }

    [Fact]
    public async Task Retry_of_the_same_task_gets_a_run_suffixed_branch()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        Guid taskId = DomainId.New();

        Worktree first = await _manager.CreateAsync(
            new WorktreeRequest(_repositoryPath, "main", taskId, DomainId.New(), "Same task twice", BranchNameTemplate.Default, ExternalReference: null), cts.Token);
        Worktree second = await _manager.CreateAsync(
            new WorktreeRequest(_repositoryPath, "main", taskId, DomainId.New(), "Same task twice", BranchNameTemplate.Default, ExternalReference: null), cts.Token);

        second.Branch.Should().NotBe(first.Branch);
        second.Branch.Should().StartWith(first.Branch + "-r");
    }

    /// <summary>
    /// The team convention the Windows field report asked for (item 9, ruled 2026-09-01): a
    /// project states it once and the branch git actually gets is the one the team names.
    /// </summary>
    [Fact]
    public async Task A_project_template_names_the_branch_git_actually_gets()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        WorktreeRequest request = Request(
            "Add rate limiting to the auth endpoints",
            BranchNameTemplate.Parse("{key}-{slug}"),
            externalReference: "jira:PROJ-14");

        Worktree worktree = await _manager.CreateAsync(request, cts.Token);

        worktree.Branch.Should().Be("PROJ-14-add-rate-limiting-to-the-auth");
        (_, string current) = TryGit(worktree.Path, "branch --show-current");
        current.Trim().Should().Be(worktree.Branch, "git took the templated name as a real ref");
    }

    /// <summary>
    /// The collision handling is template-agnostic: a retried task whose retained worktree still
    /// holds the branch gets the same run-suffixed name it always did, over whatever the template
    /// rendered — and git takes that one too.
    /// </summary>
    [Fact]
    public async Task Retry_under_a_template_gets_the_same_run_suffixed_branch()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        Guid taskId = DomainId.New();
        BranchNameTemplate template = BranchNameTemplate.Parse("{key}-{slug}");

        Worktree first = await _manager.CreateAsync(
            new WorktreeRequest(
                _repositoryPath, "main", taskId, DomainId.New(), "Same task twice", template, "jira:PROJ-14"),
            cts.Token);
        Worktree second = await _manager.CreateAsync(
            new WorktreeRequest(
                _repositoryPath, "main", taskId, DomainId.New(), "Same task twice", template, "jira:PROJ-14"),
            cts.Token);

        first.Branch.Should().Be("PROJ-14-same-task-twice");
        second.Branch.Should().StartWith(first.Branch + "-r");
        (_, string current) = TryGit(second.Path, "branch --show-current");
        current.Trim().Should().Be(second.Branch);
    }

    /// <summary>
    /// A task carrying no external item still cuts a legal branch, and one that says out loud
    /// that no key was observed rather than eliding the segment or inventing a number.
    /// </summary>
    [Fact]
    public async Task A_task_with_no_external_reference_cuts_a_branch_saying_so()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        WorktreeRequest request = Request(
            "Add rate limiting", BranchNameTemplate.Parse("{key}-{slug}"), externalReference: null);

        Worktree worktree = await _manager.CreateAsync(request, cts.Token);

        worktree.Branch.Should().Be("no-key-add-rate-limiting");
        (_, string current) = TryGit(worktree.Path, "branch --show-current");
        current.Trim().Should().Be(worktree.Branch);
    }

    /// <summary>
    /// A project template need not contain <c>{shortid}</c>, so a rendered name can collide with a
    /// branch that already exists on origin without ever having existed locally — the shape a
    /// tracker-keyed template produces whenever someone else already pushed their own branch under
    /// the same key. Before the fix, <c>ResolveBranchNameAsync</c> checked only
    /// <c>refs/heads/&lt;branch&gt;</c>; the fetch this method already runs lands another node's
    /// branch at <c>refs/remotes/origin/&lt;branch&gt;</c> instead (adversarial pre-PR review,
    /// cycle 3), so the old code would have built the whole run on a name that collides with
    /// origin's history and only discovered it when the eventual push was refused.
    /// </summary>
    [Fact]
    public async Task A_name_that_only_exists_on_origin_still_gets_a_run_suffixed_branch()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));

        // Someone else's own branch, pushed straight to origin — never fetched into this
        // repository's refs/heads at all.
        string developer = Path.Combine(_root, "developer");
        Git(_root, $"clone \"{_originPath}\" \"{developer}\"");
        Git(developer, "checkout -q -b PROJ-14");
        File.WriteAllText(Path.Combine(developer, "UNRELATED.md"), "someone else's work\n");
        Git(developer, "add -A");
        Git(developer, "-c user.name=Dev -c user.email=d@d commit -qm unrelated");
        Git(developer, "push -q origin PROJ-14");

        WorktreeRequest request = Request(
            "Add rate limiting", BranchNameTemplate.Parse("{key}"), externalReference: "jira:PROJ-14");

        Worktree worktree = await _manager.CreateAsync(request, cts.Token);

        worktree.Branch.Should().NotBe("PROJ-14", "that name already exists on origin");
        worktree.Branch.Should().StartWith("PROJ-14-r");
        (_, string current) = TryGit(worktree.Path, "branch --show-current");
        current.Trim().Should().Be(worktree.Branch);
    }

    [Fact]
    public async Task Checkout_existing_resumes_the_local_branch_and_fast_forwards_to_origin()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        Guid taskId = DomainId.New();

        // First run: branch created, work committed and pushed, worktree removed (the
        // PullRequestOpener lifecycle).
        Worktree first = await _manager.CreateAsync(
            new WorktreeRequest(_repositoryPath, "main", taskId, DomainId.New(), "Follow up on me", BranchNameTemplate.Default, ExternalReference: null), cts.Token);
        File.WriteAllText(Path.Combine(first.Path, "WORK.md"), "first run\n");
        Git(first.Path, "add -A");
        Git(first.Path, "-c user.name=Test -c user.email=t@t commit -qm work");
        Git(first.Path, $"push -q origin {first.Branch}");
        await _manager.RemoveAsync(_repositoryPath, first.Path, cts.Token);

        // Review feedback lands as a commit on the PR branch remotely (web-applied suggestion).
        string reviewer = Path.Combine(_root, "reviewer");
        Git(_root, $"clone \"{Path.Combine(_root, "origin.git")}\" \"{reviewer}\"");
        Git(reviewer, $"checkout -q {first.Branch}");
        File.WriteAllText(Path.Combine(reviewer, "SUGGESTION.md"), "applied suggestion\n");
        Git(reviewer, "add -A");
        Git(reviewer, "-c user.name=Rev -c user.email=r@r commit -qm suggestion");
        Git(reviewer, $"push -q origin {first.Branch}");

        Worktree followUp = await _manager.CheckoutExistingAsync(
            new FollowUpWorktreeRequest(_repositoryPath, first.Branch, taskId, DomainId.New()), cts.Token);

        followUp.Branch.Should().Be(first.Branch, "a follow-up resumes the PR branch, never cuts a new one");
        followUp.Path.Should().NotBe(first.Path, "each run gets its own worktree");
        (_, string current) = TryGit(followUp.Path, "branch --show-current");
        current.Trim().Should().Be(first.Branch);
        File.Exists(Path.Combine(followUp.Path, "WORK.md")).Should().BeTrue("the first run's commits are present");
        File.Exists(Path.Combine(followUp.Path, "SUGGESTION.md")).Should().BeTrue(
            "commits landed on the PR remotely fast-forward into the follow-up worktree");
    }

    [Fact]
    public async Task Checkout_existing_reuses_the_retained_worktree_still_holding_the_branch()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        Guid taskId = DomainId.New();

        // First run's worktree is retained through closeout (log #21) — the branch is
        // still checked out there, so a fresh worktree add would be refused by git anyway.
        Worktree first = await _manager.CreateAsync(
            new WorktreeRequest(_repositoryPath, "main", taskId, DomainId.New(), "Reuse my worktree", BranchNameTemplate.Default, ExternalReference: null), cts.Token);
        File.WriteAllText(Path.Combine(first.Path, "WORK.md"), "first run\n");
        Git(first.Path, "add -A");
        Git(first.Path, "-c user.name=Test -c user.email=t@t commit -qm work");
        Git(first.Path, $"push -q origin {first.Branch}");

        // Review feedback lands as a commit on the PR branch remotely (web-applied suggestion).
        string reviewer = Path.Combine(_root, "reviewer-reuse");
        Git(_root, $"clone \"{Path.Combine(_root, "origin.git")}\" \"{reviewer}\"");
        Git(reviewer, $"checkout -q {first.Branch}");
        File.WriteAllText(Path.Combine(reviewer, "SUGGESTION.md"), "applied suggestion\n");
        Git(reviewer, "add -A");
        Git(reviewer, "-c user.name=Rev -c user.email=r@r commit -qm suggestion");
        Git(reviewer, $"push -q origin {first.Branch}");

        Worktree followUp = await _manager.CheckoutExistingAsync(
            new FollowUpWorktreeRequest(_repositoryPath, first.Branch, taskId, DomainId.New()), cts.Token);

        // Path equality is by name: on macOS git resolves /var through the /private symlink.
        Path.GetFileName(followUp.Path).Should().Be(
            Path.GetFileName(first.Path), "the retained worktree IS the follow-up workspace");
        followUp.Branch.Should().Be(first.Branch);
        (_, string list) = TryGit(_repositoryPath, "worktree list");
        list.Trim().Split('\n').Should().HaveCount(2, "no second worktree is created for the follow-up");
        File.Exists(Path.Combine(followUp.Path, "SUGGESTION.md")).Should().BeTrue(
            "the reused worktree fast-forwards to commits landed on the PR remotely");
    }

    [Fact]
    public async Task Checkout_existing_resets_a_retained_worktree_to_a_rewritten_remote_tip()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        Guid taskId = DomainId.New();

        Worktree first = await _manager.CreateAsync(
            new WorktreeRequest(_repositoryPath, "main", taskId, DomainId.New(), "Rewrite me remotely", BranchNameTemplate.Default, ExternalReference: null), cts.Token);
        File.WriteAllText(Path.Combine(first.Path, "WORK.md"), "first run\n");
        Git(first.Path, "add -A");
        Git(first.Path, "-c user.name=Test -c user.email=t@t commit -qm work");
        Git(first.Path, $"push -q origin {first.Branch}");

        // Another node's narrative follow-up rebased the branch and force-pushed the
        // rewritten history (Decisions Log #26) — the retained worktree's tip is stale.
        string rewriter = Path.Combine(_root, "rewriter");
        Git(_root, $"clone \"{Path.Combine(_root, "origin.git")}\" \"{rewriter}\"");
        Git(rewriter, $"checkout -q {first.Branch}");
        File.WriteAllText(Path.Combine(rewriter, "WORK.md"), "first run, review fix folded in\n");
        Git(rewriter, "add -A");
        Git(rewriter, "-c user.name=Rev -c user.email=r@r commit -q --amend -m \"work, absorbed\"");
        Git(rewriter, $"push -q --force origin {first.Branch}");

        Worktree followUp = await _manager.CheckoutExistingAsync(
            new FollowUpWorktreeRequest(_repositoryPath, first.Branch, taskId, DomainId.New()), cts.Token);

        Path.GetFileName(followUp.Path).Should().Be(Path.GetFileName(first.Path), "the retained worktree is reused");
        (_, string localTip) = TryGit(followUp.Path, "rev-parse HEAD");
        (_, string remoteTip) = TryGit(followUp.Path, $"rev-parse origin/{first.Branch}");
        localTip.Trim().Should().Be(remoteTip.Trim(),
            "a diverged branch was rewritten on origin, and the remote tip is the pull request's truth");
        File.ReadAllText(Path.Combine(followUp.Path, "WORK.md")).Should().Contain("folded in");
    }

    /// <summary>
    /// Task: build sessions stop stranding finished work uncommitted. The end-of-work checkpoint
    /// recompose resets a resumed build session to the branch's fork point and composes fresh
    /// history over it, which can leave the worktree diverged from a tip it already pushed itself
    /// (the retry-after-a-failed-`gh pr create` shape). Before this fix, the sync's diverged-plus-
    /// clean-tree check could not tell that apart from an external rewrite and hard-reset the
    /// recompose away (independent pre-PR review, cycle 1, both lenses); it must keep the local
    /// tip instead, exactly as it keeps a strictly-ahead tip.
    /// </summary>
    [Fact]
    public async Task Checkout_existing_keeps_a_local_recompose_that_diverged_from_its_own_earlier_push()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        Guid taskId = DomainId.New();

        // Run 1: a checkpoint commit, pushed — the exact tip PullRequestOpener pushes before a
        // later `gh pr create` failure leaves the task to retry.
        Worktree first = await _manager.CreateAsync(
            new WorktreeRequest(_repositoryPath, "main", taskId, DomainId.New(), "Recompose then retry", BranchNameTemplate.Default, ExternalReference: null), cts.Token);
        File.WriteAllText(Path.Combine(first.Path, "WORK.md"), "checkpoint\n");
        Git(first.Path, "add -A");
        Git(first.Path, "-c user.name=Test -c user.email=t@t commit -qm checkpoint");
        Git(first.Path, $"push -q origin {first.Branch}");

        // Run 2 resumes the SAME worktree (still checked out — never removed) and follows the
        // recompose protocol: reset to the fork point, then compose fresh history over it. The
        // new tip shares no ancestry with the tip already on origin, and run 2's own push never
        // lands in this scenario (it fails before that point).
        Git(first.Path, "reset --mixed HEAD~1");
        File.WriteAllText(Path.Combine(first.Path, "WORK.md"), "recomposed\n");
        Git(first.Path, "add -A");
        Git(first.Path, "-c user.name=Test -c user.email=t@t commit -qm recomposed");

        Worktree followUp = await _manager.CheckoutExistingAsync(
            new FollowUpWorktreeRequest(_repositoryPath, first.Branch, taskId, DomainId.New()), cts.Token);

        Path.GetFileName(followUp.Path).Should().Be(Path.GetFileName(first.Path), "the retained worktree is reused");
        File.ReadAllText(Path.Combine(followUp.Path, "WORK.md")).Should().Be("recomposed\n",
            "the divergence originated in this worktree's own recompose, so it must not be discarded " +
            "as if origin had rewritten the branch out from under it");
    }

    /// <summary>
    /// The reflog check in <c>SyncToOriginBestEffortAsync</c> used to read the worktree's own
    /// private <c>logs/HEAD</c>, which starts empty in a brand-new worktree even when the branch
    /// it checks out is the very one that recomposed and diverged. That shape is reachable when
    /// the worktree directory disappears outside the platform's own remove-then-delete-branch
    /// paths (an operator, a temp cleaner) and a later resume prunes the stale registration and
    /// adds a fresh worktree on the surviving local branch (independent pre-PR review, cycle 2,
    /// adversarial). Reading the branch ref's own reflog instead survives this, because that
    /// reflog lives in the shared repository rather than under any one worktree's private gitdir.
    /// </summary>
    [Fact]
    public async Task Checkout_existing_keeps_a_local_recompose_after_its_worktree_was_removed_and_readded()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        Guid taskId = DomainId.New();

        Worktree first = await _manager.CreateAsync(
            new WorktreeRequest(_repositoryPath, "main", taskId, DomainId.New(), "Recompose then vanish", BranchNameTemplate.Default, ExternalReference: null), cts.Token);
        File.WriteAllText(Path.Combine(first.Path, "WORK.md"), "checkpoint\n");
        Git(first.Path, "add -A");
        Git(first.Path, "-c user.name=Test -c user.email=t@t commit -qm checkpoint");
        Git(first.Path, $"push -q origin {first.Branch}");

        // The recompose: reset to the fork point and compose fresh history over it, diverging
        // from the tip already pushed to origin, exactly as the checkpoint protocol does.
        Git(first.Path, "reset --mixed HEAD~1");
        File.WriteAllText(Path.Combine(first.Path, "WORK.md"), "recomposed\n");
        Git(first.Path, "add -A");
        Git(first.Path, "-c user.name=Test -c user.email=t@t commit -qm recomposed");

        // The worktree directory vanishes outside the platform (an operator, a temp cleaner) —
        // NOT through GitWorktreeManager.RemoveAsync, which would also delete the branch.
        TemporaryTree.Delete(first.Path);

        Worktree followUp = await _manager.CheckoutExistingAsync(
            new FollowUpWorktreeRequest(_repositoryPath, first.Branch, taskId, DomainId.New()), cts.Token);

        Path.GetFileName(followUp.Path).Should().NotBe(Path.GetFileName(first.Path),
            "the original worktree directory is gone, so this is a fresh worktree on the same branch");
        File.ReadAllText(Path.Combine(followUp.Path, "WORK.md")).Should().Be("recomposed\n",
            "the branch's own reflog remembers the recompose even though this worktree never made it, " +
            "so the fresh worktree must not be hard-reset to the stale origin tip");
    }

    [Fact]
    public async Task Checkout_existing_never_touches_a_worktree_holding_uncommitted_work()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        Guid taskId = DomainId.New();

        Worktree first = await _manager.CreateAsync(
            new WorktreeRequest(_repositoryPath, "main", taskId, DomainId.New(), "Rescue my stranded work", BranchNameTemplate.Default, ExternalReference: null), cts.Token);
        File.WriteAllText(Path.Combine(first.Path, "WORK.md"), "first run\n");
        Git(first.Path, "add -A");
        Git(first.Path, "-c user.name=Test -c user.email=t@t commit -qm work");
        Git(first.Path, $"push -q origin {first.Branch}");

        // The branch was rewritten on origin, AND the retained worktree holds a stranded
        // attempt's uncommitted work (the retry-rescue case). A reset here would destroy
        // exactly what the resume came back for — uncommitted work vetoes every
        // destructive path (PR #10 review finding).
        string rewriter = Path.Combine(_root, $"rewriter-{Guid.NewGuid():N}");
        Git(_root, $"clone \"{Path.Combine(_root, "origin.git")}\" \"{rewriter}\"");
        Git(rewriter, $"checkout -q {first.Branch}");
        File.WriteAllText(Path.Combine(rewriter, "WORK.md"), "rewritten remotely\n");
        Git(rewriter, "add -A");
        Git(rewriter, "-c user.name=Rev -c user.email=r@r commit -q --amend -m \"work, absorbed\"");
        Git(rewriter, $"push -q --force origin {first.Branch}");

        File.WriteAllText(Path.Combine(first.Path, "STRANDED.md"), "uncommitted rescue target\n");

        Worktree followUp = await _manager.CheckoutExistingAsync(
            new FollowUpWorktreeRequest(_repositoryPath, first.Branch, taskId, DomainId.New()), cts.Token);

        File.Exists(Path.Combine(followUp.Path, "STRANDED.md")).Should().BeTrue(
            "uncommitted work is never discarded silently, whatever origin did");
        File.ReadAllText(Path.Combine(followUp.Path, "WORK.md")).Should().Be("first run\n",
            "a dirty worktree is kept untouched — no reset, no fast-forward");
    }

    [Fact]
    public async Task Checkout_existing_keeps_local_commits_that_never_reached_origin()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        Guid taskId = DomainId.New();

        Worktree first = await _manager.CreateAsync(
            new WorktreeRequest(_repositoryPath, "main", taskId, DomainId.New(), "Strand my work", BranchNameTemplate.Default, ExternalReference: null), cts.Token);
        File.WriteAllText(Path.Combine(first.Path, "WORK.md"), "first run\n");
        Git(first.Path, "add -A");
        Git(first.Path, "-c user.name=Test -c user.email=t@t commit -qm work");
        Git(first.Path, $"push -q origin {first.Branch}");

        // A follow-up committed a fix but its push never landed (the 2026-08-17 stranded-
        // work incident): the local tip is strictly ahead of origin, not diverged.
        File.WriteAllText(Path.Combine(first.Path, "FIX.md"), "unpushed fix\n");
        Git(first.Path, "add -A");
        Git(first.Path, "-c user.name=Test -c user.email=t@t commit -qm fix");

        Worktree followUp = await _manager.CheckoutExistingAsync(
            new FollowUpWorktreeRequest(_repositoryPath, first.Branch, taskId, DomainId.New()), cts.Token);

        File.Exists(Path.Combine(followUp.Path, "FIX.md")).Should().BeTrue(
            "a local tip strictly ahead of origin holds unpushed work; resetting would destroy it");
    }

    [Fact]
    public async Task Delete_branch_everywhere_removes_local_remote_and_tracking_refs()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        Guid taskId = DomainId.New();

        Worktree worktree = await _manager.CreateAsync(
            new WorktreeRequest(_repositoryPath, "main", taskId, DomainId.New(), "Delete me everywhere", BranchNameTemplate.Default, ExternalReference: null), cts.Token);
        File.WriteAllText(Path.Combine(worktree.Path, "WORK.md"), "merged work\n");
        Git(worktree.Path, "add -A");
        Git(worktree.Path, "-c user.name=Test -c user.email=t@t commit -qm work");
        Git(worktree.Path, $"push -q origin {worktree.Branch}");
        Git(_repositoryPath, "fetch -q origin");

        // Closeout order: worktree first (a checked-out branch cannot be deleted), then branches.
        await _manager.RemoveAsync(_repositoryPath, worktree.Path, cts.Token);
        // Daemon: the repository does not delete head branches on merge, so the remote deletion is
        // this platform's to make — the sequence MergedBranchCleanupTests covers under that owner.
        // The answer is read under the repository lock, so no wait for it can make the answer stale.
        int reads = 0;
        await _manager.DeleteBranchEverywhereAsync(
            _repositoryPath,
            worktree.Branch,
            async token =>
            {
                reads++;
                using CancellationTokenSource lockWait = CancellationTokenSource.CreateLinkedTokenSource(token);
                lockWait.CancelAfter(TimeSpan.FromMilliseconds(200));
                Func<Task> takeTheLock = async () =>
                {
                    await using IAsyncDisposable taken =
                        await _manager.AcquireRepositoryLockAsync(_repositoryPath, lockWait.Token);
                };
                await takeTheLock.Should().ThrowAsync<OperationCanceledException>("the cleanup already holds the lock");
                TryGit(Path.Combine(_root, "origin.git"), $"rev-parse --verify refs/heads/{worktree.Branch}")
                    .ExitCode.Should().Be(0, "nothing is pushed before the answer is read");
                return RemoteBranchDeletionOwner.Daemon;
            },
            cts.Token);
        reads.Should().Be(1);

        TryGit(_repositoryPath, $"rev-parse --verify refs/heads/{worktree.Branch}")
            .ExitCode.Should().NotBe(0, "the local branch is deleted");
        TryGit(_repositoryPath, $"rev-parse --verify refs/remotes/origin/{worktree.Branch}")
            .ExitCode.Should().NotBe(0, "the remote-tracking ref is pruned");
        TryGit(Path.Combine(_root, "origin.git"), $"rev-parse --verify refs/heads/{worktree.Branch}")
            .ExitCode.Should().NotBe(0, "the remote branch is deleted");
    }

    [Fact]
    public async Task Checkout_existing_recreates_from_origin_when_only_the_remote_has_the_branch()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        Guid taskId = DomainId.New();

        Worktree first = await _manager.CreateAsync(
            new WorktreeRequest(_repositoryPath, "main", taskId, DomainId.New(), "Remote only branch", BranchNameTemplate.Default, ExternalReference: null), cts.Token);
        File.WriteAllText(Path.Combine(first.Path, "WORK.md"), "first run\n");
        Git(first.Path, "add -A");
        Git(first.Path, "-c user.name=Test -c user.email=t@t commit -qm work");
        Git(first.Path, $"push -q origin {first.Branch}");
        await _manager.RemoveAsync(_repositoryPath, first.Path, cts.Token);
        Git(_repositoryPath, $"branch -D {first.Branch}");

        Worktree followUp = await _manager.CheckoutExistingAsync(
            new FollowUpWorktreeRequest(_repositoryPath, first.Branch, taskId, DomainId.New()), cts.Token);

        followUp.StartPoint.Should().Be($"origin/{first.Branch}");
        (_, string current) = TryGit(followUp.Path, "branch --show-current");
        current.Trim().Should().Be(first.Branch);
        File.Exists(Path.Combine(followUp.Path, "WORK.md")).Should().BeTrue();
    }

    /// <summary>
    /// `worktree add -b` writes no reflog entry for a branch's creation unless
    /// core.logAllRefUpdates is set — true by default for an ordinary clone (what every other
    /// test in this file uses) but not guaranteed for a hand-cut bare clone a project was
    /// pointed at rather than materialised by the platform's own <c>RepoMaterialiser</c>.
    /// Without an explicit reflog entry recorded at creation, origin's tip at that moment
    /// never appears in the branch reflog, so a later recompose diverging from it reads as an
    /// external rewrite and gets hard-reset away (independent pre-PR review, cycle 5,
    /// conformance and adversarial).
    /// </summary>
    [Fact]
    public async Task Checkout_existing_records_the_origin_tip_it_recreated_from_even_without_reflog_config()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        Guid taskId = DomainId.New();

        Worktree first = await _manager.CreateAsync(
            new WorktreeRequest(_repositoryPath, "main", taskId, DomainId.New(), "Recreate without reflog config", BranchNameTemplate.Default, ExternalReference: null), cts.Token);
        File.WriteAllText(Path.Combine(first.Path, "WORK.md"), "checkpoint\n");
        Git(first.Path, "add -A");
        Git(first.Path, "-c user.name=Test -c user.email=t@t commit -qm checkpoint");
        Git(first.Path, $"push -q origin {first.Branch}");
        await _manager.RemoveAsync(_repositoryPath, first.Path, cts.Token);
        Git(_repositoryPath, $"branch -D {first.Branch}");

        // A hand-cut bare clone never gets core.logAllRefUpdates set (only
        // RepoMaterialiser.CloneAsync does) — disable it explicitly to reproduce that shape.
        Git(_repositoryPath, "config core.logAllRefUpdates false");

        Worktree recreated = await _manager.CheckoutExistingAsync(
            new FollowUpWorktreeRequest(_repositoryPath, first.Branch, taskId, DomainId.New()), cts.Token);

        // Recompose: reset to the fork point and compose fresh history, diverging from the
        // tip this worktree was JUST recreated from — the checkpoint protocol's normal shape.
        Git(recreated.Path, "reset --mixed HEAD~1");
        File.WriteAllText(Path.Combine(recreated.Path, "WORK.md"), "recomposed\n");
        Git(recreated.Path, "add -A");
        Git(recreated.Path, "-c user.name=Test -c user.email=t@t commit -qm recomposed");
        TemporaryTree.Delete(recreated.Path);

        Worktree followUp = await _manager.CheckoutExistingAsync(
            new FollowUpWorktreeRequest(_repositoryPath, first.Branch, taskId, DomainId.New()), cts.Token);

        File.ReadAllText(Path.Combine(followUp.Path, "WORK.md")).Should().Be("recomposed\n",
            "the branch's creation tip must be recorded in its reflog even when core.logAllRefUpdates " +
            "is off, or this recompose reads as an external rewrite and gets hard-reset away");
    }

    /// <summary>
    /// The prior regression test above only disables <c>core.logAllRefUpdates</c> after
    /// <see cref="GitWorktreeManager.CreateAsync"/> already ran under a reflog-enabled clone, so it
    /// exercised <see cref="GitWorktreeManager.CheckoutExistingAsync"/>'s recreate arm alone. This
    /// test sets the config to an explicit <c>false</c> before the branch is ever created, which is
    /// stronger than the real hand-cut-bare-clone shape (the config simply absent, not set false):
    /// an explicit <c>false</c> disables logging everywhere including inside this linked, non-bare
    /// worktree, whereas an absent config defaults per-directory (off in the bare repository, on in
    /// the worktree per git's own bare-repository default), so a real hand-cut clone's checkpoint
    /// commit would still log itself even without <c>CreateAsync</c>'s own reflog entry. This test's
    /// explicit-false shape genuinely needs that entry — without it, git never creates the log file
    /// at all, and the checkpoint commit that follows has nothing to append to (independent pre-PR
    /// review, cycle 6 conformance; cycle 1 adversarial, correcting cycle 6's premise about the real
    /// hand-cut-bare-clone shape, which does not hit this failure — see the code comment at
    /// <see cref="GitWorktreeManager.CreateAsync"/> and Decisions Log #104 for the corrected story).
    /// </summary>
    [Fact]
    public async Task Create_records_a_reflog_entry_even_without_reflog_config_so_a_later_recompose_survives()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        Guid taskId = DomainId.New();

        // Explicit false, not merely absent — see the summary above for why that distinction
        // is what makes this test's shape (rather than a real hand-cut bare clone's) actually
        // depend on CreateAsync's own reflog entry.
        Git(_repositoryPath, "config core.logAllRefUpdates false");

        Worktree first = await _manager.CreateAsync(
            new WorktreeRequest(_repositoryPath, "main", taskId, DomainId.New(), "Create without reflog config", BranchNameTemplate.Default, ExternalReference: null), cts.Token);

        (_, string createdReflog) = TryGit(first.Path, $"reflog show {first.Branch} --format=%H");
        createdReflog.Trim().Should().NotBeEmpty(
            "CreateAsync must record its own creation tip in the branch reflog even when " +
            "core.logAllRefUpdates is explicitly off, or git never creates the log file for the " +
            "checkpoint commit that follows to append to");

        // Checkpoint, push, then recompose in place — the exact shape a build session's
        // checkpoint-and-reset protocol produces on a retry.
        File.WriteAllText(Path.Combine(first.Path, "WORK.md"), "checkpoint\n");
        Git(first.Path, "add -A");
        Git(first.Path, "-c user.name=Test -c user.email=t@t commit -qm checkpoint");
        Git(first.Path, $"push -q origin {first.Branch}");

        Git(first.Path, "reset --mixed HEAD~1");
        File.WriteAllText(Path.Combine(first.Path, "WORK.md"), "recomposed\n");
        Git(first.Path, "add -A");
        Git(first.Path, "-c user.name=Test -c user.email=t@t commit -qm recomposed");

        Worktree followUp = await _manager.CheckoutExistingAsync(
            new FollowUpWorktreeRequest(_repositoryPath, first.Branch, taskId, DomainId.New()), cts.Token);

        Path.GetFileName(followUp.Path).Should().Be(Path.GetFileName(first.Path), "the retained worktree is reused");
        File.ReadAllText(Path.Combine(followUp.Path, "WORK.md")).Should().Be("recomposed\n",
            "the divergence originated in this worktree's own recompose, so it must not be discarded " +
            "as if origin had rewritten the branch out from under it");
    }

    /// <summary>
    /// The branch-on-neither-side failure is its own exception type, not a plain
    /// <see cref="WorktreeException"/> (#234): it is the one failure here that means
    /// "there is nothing left to resume", and both dispatch doors fall back to a fresh cut on
    /// exactly that type while still failing loudly on every other worktree failure. The branch is
    /// carried on the exception apart from the message so a caller can name it without parsing prose.
    /// </summary>
    [Fact]
    public async Task Checkout_existing_of_an_unknown_branch_throws_branch_gone()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));

        Func<Task> act = () => _manager.CheckoutExistingAsync(
            new FollowUpWorktreeRequest(_repositoryPath, "task/never-existed", DomainId.New(), DomainId.New()), cts.Token);

        (await act.Should().ThrowAsync<BranchGoneException>().WithMessage("*neither locally nor on origin*"))
            .Which.Branch.Should().Be("task/never-existed");
    }

    /// <summary>
    /// An origin this node could not read is a machine that could not do the job, not a branch
    /// that is gone (adversarial review, cycle 1): the fetch fails, <c>refs/remotes/origin/*</c>
    /// stays at whatever the last successful fetch left, and on a branch this node never fetched
    /// that is nothing at all — so origin's silence is no evidence. The plain base type is what
    /// the dispatch doors fail loudly on, which is how a branch another node really did push
    /// survives this node being offline instead of being quietly cut over.
    /// </summary>
    [Fact]
    public async Task Checkout_existing_refuses_to_call_a_branch_gone_when_origin_could_not_be_read()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        // A remote that resolves (so the fetch is attempted) and cannot answer (so it fails),
        // with no network reached either way.
        Git(_repositoryPath, $"remote set-url origin \"{Path.Combine(_root, "origin-that-was-never-there.git")}\"");

        Func<Task> act = () => _manager.CheckoutExistingAsync(
            new FollowUpWorktreeRequest(
                _repositoryPath, "task/pushed-from-another-node", DomainId.New(), DomainId.New()),
            cts.Token);

        OriginUnreachableException thrown = (await act.Should().ThrowAsync<OriginUnreachableException>()
            .WithMessage("*origin could not be read*")).Which;
        thrown.Should().NotBeOfType<BranchGoneException>(
            "a branch declared gone on refs this node never fetched is a fresh cut over work "
            + "that may be sitting on origin");
        thrown.GitError.Should().NotBeNullOrWhiteSpace("the launch network backoff classifies on git's own error");
    }

    /// <summary>
    /// The other throw site the launch network backoff keys on: a pull-request checkout whose fetch of
    /// the head ref cannot read origin raises the typed exception carrying git's own error, rather
    /// than a bare <see cref="WorktreeException"/> the launcher would have to parse prose to classify.
    /// </summary>
    [Fact]
    public async Task A_pull_request_checkout_whose_fetch_cannot_read_origin_raises_the_typed_exception()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        Git(_repositoryPath, $"remote set-url origin \"{Path.Combine(_root, "origin-that-was-never-there.git")}\"");

        Func<Task> act = () => _manager.CreatePrReviewCheckoutAsync(
            new PrReviewWorktreeRequest(_repositoryPath, 12, DomainId.New(), DomainId.New(), string.Empty), cts.Token);

        OriginUnreachableException thrown = (await act.Should().ThrowAsync<OriginUnreachableException>()).Which;
        thrown.GitError.Should().NotBeNullOrWhiteSpace();
        thrown.Message.Should().Contain(thrown.GitError);
    }

    [Fact]
    public async Task Remove_and_prune_leave_the_repository_clean()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        Worktree worktree = await _manager.CreateAsync(Request("Short lived"), cts.Token);

        // Debris in the worktree must not block removal (done worktrees hold build output).
        File.WriteAllText(Path.Combine(worktree.Path, "debris.tmp"), "x");

        await _manager.RemoveAsync(_repositoryPath, worktree.Path, cts.Token);
        Directory.Exists(worktree.Path).Should().BeFalse();

        await _manager.PruneAsync(_repositoryPath, cts.Token);
        (_, string list) = TryGit(_repositoryPath, "worktree list");
        list.Trim().Split('\n').Should().HaveCount(1, "only the repo itself remains after remove + prune");
    }

    /// <summary>
    /// A repository that has already been removed from disk (a stale watched run whose project
    /// was cleaned up elsewhere) must fail fast rather than retry the cross-process lock's
    /// open-or-create until the caller's own cancellation fires — no process can ever release a
    /// lock for a directory that no longer exists.
    /// </summary>
    [Fact]
    public async Task Pruning_a_repository_that_no_longer_exists_fails_fast_instead_of_retrying_until_cancelled()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
        string goneRepositoryPath = Path.Combine(_root, "gone-repo");

        Func<Task> act = () => _manager.PruneAsync(goneRepositoryPath, cts.Token);

        await act.Should().ThrowAsync<WorktreeException>().WithMessage("*no longer exists*");
    }

    /// <summary>
    /// No test at all covered this before (cycle-1 conformance finding, `PrReviewEngine.cs:50`):
    /// the fetch reads GitHub's own synthetic <c>refs/pull/&lt;n&gt;/head</c>, simulated here by
    /// writing that ref directly into the bare origin, exactly as GitHub itself maintains it.
    /// </summary>
    [Fact]
    public async Task Creates_a_detached_read_only_checkout_of_the_pull_requests_head()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        string sha = SeedHeadSha();
        Git(_originPath, $"update-ref refs/pull/7/head {sha}");

        Worktree worktree = await _manager.CreatePrReviewCheckoutAsync(
            new PrReviewWorktreeRequest(_repositoryPath, 7, DomainId.New(), DomainId.New()), cts.Token);

        worktree.Branch.Should().Be("pr/7");
        Directory.Exists(worktree.Path).Should().BeTrue();
        (_, string headSha) = TryGit(worktree.Path, "rev-parse HEAD");
        headSha.Trim().Should().Be(sha);

        (int exitCode, _) = TryGit(worktree.Path, "symbolic-ref -q HEAD");
        exitCode.Should().NotBe(0, "the checkout must be detached, never on a branch a session could commit onto");

        (_, string refs) = TryGit(_repositoryPath, "for-each-ref refs/remotes/origin/pr-review");
        refs.Should().Contain("refs/remotes/origin/pr-review/7", "the fetch names its own tracking ref, never a local branch");
    }

    /// <summary>
    /// The ref-leak fix (adversarial review, cycle 1, `GitWorktreeManager.cs:117`): nothing used
    /// to delete this ref at all, so a project used for routine pr-review work accumulated one
    /// per pull request ever reviewed. Deleting one leaves an unrelated pull request's own ref
    /// alone.
    /// </summary>
    [Fact]
    public async Task Deleting_a_pr_reviews_tracking_ref_leaves_every_other_one_alone()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        string sha = SeedHeadSha();
        Git(_originPath, $"update-ref refs/pull/7/head {sha}");
        Git(_originPath, $"update-ref refs/pull/9/head {sha}");
        await _manager.CreatePrReviewCheckoutAsync(
            new PrReviewWorktreeRequest(_repositoryPath, 7, DomainId.New(), DomainId.New()), cts.Token);
        await _manager.CreatePrReviewCheckoutAsync(
            new PrReviewWorktreeRequest(_repositoryPath, 9, DomainId.New(), DomainId.New()), cts.Token);

        await _manager.DeletePrReviewTrackingRefAsync(_repositoryPath, 7, cts.Token);

        (_, string refs) = TryGit(_repositoryPath, "for-each-ref refs/remotes/origin/pr-review");
        refs.Should().NotContain("refs/remotes/origin/pr-review/7");
        refs.Should().Contain("refs/remotes/origin/pr-review/9", "only the named pull request's ref is deleted");
    }

    private string SeedHeadSha() => TryGit(_seedPath, "rev-parse HEAD").Output.Trim();

    /// <summary>
    /// The reading checkout is fetched through the repository it actually resolves refs through,
    /// which is the home's bare clone for a <c>repo/dev</c> cut from one — never whatever
    /// repository path the project happens to record, since <c>--keep-repo-path</c> and
    /// <c>h9k project set --repo</c> both leave those two naming different clones. Origin incident
    /// (2026-08-23): the third cycle of the project-home branch's pre-PR review found the fetch
    /// going to the recorded path, so the freshness reported for repo/dev was computed from refs
    /// nothing had updated and logged as current.
    /// </summary>
    [Fact]
    public async Task Refreshing_a_reading_checkout_fetches_the_repository_that_checkout_reads()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        string bare = Path.Combine(_root, "home", "repo", "project.git");
        Git(_root, $"clone --bare \"{_originPath}\" \"{bare}\"");
        Git(bare, "config remote.origin.fetch +refs/heads/*:refs/remotes/origin/*");
        Git(bare, "fetch origin");
        string dev = Path.Combine(_root, "home", "repo", "dev");
        Git(bare, $"worktree add \"{dev}\" main");

        PushToOrigin("RULES.md", "# the card rules, as of today\n");

        CheckoutRefresh refresh = await _manager.RefreshReadingCheckoutAsync(dev, "main", cts.Token);

        refresh.UpToDate.Should().BeTrue();
        refresh.Detail.Should().Contain("fast-forwarded 1 commit(s) to origin/main");
        File.Exists(Path.Combine(dev, "RULES.md")).Should().BeTrue();

        // The unrelated clone a project may still record as its repository path. Nothing here
        // touched it, which is the point: fetching there is what left the reading checkout stale.
        (_, string elsewhere) = TryGit(_repositoryPath, "rev-list --count HEAD..origin/main");
        elsewhere.Trim().Should().Be("0", "that clone was never fetched, so it still sees the old tip");
    }

    /// <summary>
    /// The nested checkout-lock wait inside <see cref="GitWorktreeManager.RefreshReadingCheckoutAsync"/>
    /// must give up quickly rather than waiting anywhere near
    /// <see cref="Hall9k.Connectors.Verification.AdHocGateRunner.CleanBaseCheckTimeoutCap"/>'s own
    /// five minutes — that wait sits *inside* the outer repository lock this method already holds,
    /// and the checkout lock's other holder is typically a clean-base comparison's own gate spawn
    /// that can now run for up to VerifyGateTimeout, so pinning the repository lock for anywhere
    /// near that long behind a best-effort refresh would block every other worktree operation on
    /// the project for the same span, to reach an outcome ("skip the comparison, honestly") a fast
    /// failure already reaches just as well (independent pre-PR review, cycle 1, adversarial lens,
    /// medium).
    /// </summary>
    [Fact]
    public async Task Refreshing_a_reading_checkout_gives_up_quickly_when_its_checkout_lock_is_already_held()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        string bare = Path.Combine(_root, "home", "repo", "project.git");
        Git(_root, $"clone --bare \"{_originPath}\" \"{bare}\"");
        Git(bare, "config remote.origin.fetch +refs/heads/*:refs/remotes/origin/*");
        Git(bare, "fetch origin");
        string dev = Path.Combine(_root, "home", "repo", "dev");
        Git(bare, $"worktree add \"{dev}\" main");

        PushToOrigin("RULES.md", "# the card rules, as of today\n");

        await using IAsyncDisposable checkoutLock = await _manager.AcquireCheckoutLockAsync(dev, cts.Token);

        Stopwatch stopwatch = Stopwatch.StartNew();
        CheckoutRefresh refresh = await _manager.RefreshReadingCheckoutAsync(dev, "main", cts.Token);
        stopwatch.Stop();

        refresh.UpToDate.Should().BeFalse();
        refresh.Detail.Should().Contain("checkout lock");
        stopwatch.Elapsed.Should().BeLessThan(
            TimeSpan.FromSeconds(30), "the nested wait must give up well under the old five-minute cap");
    }

    /// <summary>
    /// The same, for the ordinary clone a project registered before homes existed points at. Its
    /// repository is its own root rather than the <c>.git</c> directory inside it, so the lock
    /// taken here is the one every other method takes for the same repository.
    /// </summary>
    [Fact]
    public async Task Refreshing_an_ordinary_clone_fast_forwards_it_too()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        PushToOrigin("RULES.md", "# the card rules, as of today\n");

        CheckoutRefresh refresh = await _manager.RefreshReadingCheckoutAsync(_repositoryPath, "main", cts.Token);

        refresh.UpToDate.Should().BeTrue();
        File.Exists(Path.Combine(_repositoryPath, "RULES.md")).Should().BeTrue();
    }

    /// <summary>
    /// A project registered against an ordinary (non-bare) clone has its repository path point
    /// straight at that clone's own working-tree root, so the cross-process lock file must not
    /// land there: a routine `git status` would report it untracked forever, and a routine
    /// `git add -A` would sweep it into the user's own history (conformance review, cycle 1).
    /// </summary>
    [Fact]
    public async Task Locking_an_ordinary_clone_leaves_no_file_in_its_working_tree()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));

        await _manager.CreateAsync(Request("Lock file placement"), cts.Token);

        File.Exists(Path.Combine(_repositoryPath, ".h9k-worktree.lock")).Should().BeFalse(
            "the lock belongs inside .git, not the working tree it guards");
        File.Exists(Path.Combine(_repositoryPath, ".git", ".h9k-worktree.lock")).Should().BeTrue(
            "the lock should still land somewhere git already owns for this clone");
    }

    /// <summary>
    /// The whole reason <see cref="GitWorktreeManager.AcquireCheckoutLockAsync"/> exists rather
    /// than every gate-spawning caller reusing <see cref="GitWorktreeManager.AcquireRepositoryLockAsync"/>
    /// (independent pre-PR review, cycle 1, adversarial lens, medium): a clean-base comparison's
    /// own budget is now derived from the gate's own recorded duration, so it can hold a lock for
    /// far longer than the old fixed five-minute cap, and the repository-wide lock would have held
    /// that same span against every other run's own <c>git worktree add</c> on this project. A
    /// checkout-scoped lock held on one linked worktree must never block creating a sibling one.
    /// </summary>
    [Fact]
    public async Task Holding_a_checkout_lock_on_one_worktree_does_not_block_creating_another()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        Worktree first = await _manager.CreateAsync(Request("Hold the checkout lock"), cts.Token);

        await using IAsyncDisposable checkoutLock = await _manager.AcquireCheckoutLockAsync(first.Path, cts.Token);

        // Bounded well under the test's own cancellation budget: if CreateAsync were still
        // serialized against this checkout lock the way it used to be against the repository-wide
        // one, this would hang until cts fires instead of completing promptly.
        using CancellationTokenSource createBudget = new(TimeSpan.FromSeconds(10));
        Worktree second = await _manager.CreateAsync(
            Request("Second worktree while checkout locked"), createBudget.Token);

        Directory.Exists(second.Path).Should().BeTrue();
    }

    /// <summary>
    /// The narrower scope must not cost the mutual exclusion the lock still owes every other
    /// caller of the identical checkout (h9k task verify, h9k project set --verify, a sibling run's
    /// own clean-base comparison) — two acquisitions against the same checkout still serialize.
    /// </summary>
    [Fact]
    public async Task A_checkout_lock_still_serializes_a_second_acquisition_on_the_same_checkout()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        Worktree first = await _manager.CreateAsync(Request("Serialize the checkout lock"), cts.Token);

        IAsyncDisposable held = await _manager.AcquireCheckoutLockAsync(first.Path, cts.Token);
        try
        {
            using CancellationTokenSource secondBudget = new(TimeSpan.FromMilliseconds(300));
            Func<Task> act = () => _manager.AcquireCheckoutLockAsync(first.Path, secondBudget.Token);

            await act.Should().ThrowAsync<OperationCanceledException>("the first acquisition still holds the lock");
        }
        finally
        {
            await held.DisposeAsync();
        }
    }

    /// <summary>
    /// A path that is not a checkout at all is reported as unobserved rather than answered for:
    /// the caller logs what came back, and "up to date" would be a claim nothing here can make.
    /// </summary>
    [Fact]
    public async Task Refreshing_something_that_is_not_a_checkout_says_so()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(1));
        string notARepository = Path.Combine(_root, "not-a-repository");
        Directory.CreateDirectory(notARepository);

        CheckoutRefresh refresh = await _manager.RefreshReadingCheckoutAsync(notARepository, "main", cts.Token);

        refresh.UpToDate.Should().BeFalse();
        refresh.Detail.Should().Contain("unobserved");
    }

    /// <summary>Moves the remote's primary branch on, the way anybody else's merge would.</summary>
    private void PushToOrigin(string fileName, string content)
    {
        File.WriteAllText(Path.Combine(_seedPath, fileName), content);
        Git(_seedPath, "add -A");
        Git(_seedPath, "-c user.name=Test -c user.email=test@test commit -m \"rules moved on\"");
        Git(_seedPath, "push origin main");
    }

    private WorktreeRequest Request(
        string objective, BranchNameTemplate? template = null, string? externalReference = null) =>
        new(_repositoryPath, "main", DomainId.New(), DomainId.New(), objective,
            template ?? BranchNameTemplate.Default, externalReference);

    private static void Git(string workingDirectory, string arguments)
    {
        (int exitCode, string output) = TryGit(workingDirectory, arguments);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"git {arguments} failed: {output}");
        }
    }

    private static (int ExitCode, string Output) TryGit(string workingDirectory, string arguments)
    {
        using Process process = new();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = "git",
            Arguments = $"-C \"{workingDirectory}\" {arguments}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        process.Start();
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    // Through TemporaryTree: git marks object/pack files read-only, and Windows refuses to
    // recursively delete them until the attribute is cleared. Cleanup stays best-effort either way.
    public void Dispose() => TemporaryTree.TryDelete(_root);
}
