using System.Collections.Concurrent;
using System.Diagnostics;
using Hall9k.Connectors.Processes;
using Hall9k.Connectors.Verification;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Infrastructure.Processes;
using Hall9k.Domain.Shared.ValueObjects;
using Microsoft.Extensions.Logging;

namespace Hall9k.Connectors.Worktrees;

public sealed class GitWorktreeManager(ILogger<GitWorktreeManager> logger) : IWorktreeManager
{
    // Parallel worktree add/fetch against one repo hits git's internal locks; a per-repo
    // mutex is cleaner than retry loops (Decisions Log #4). In-process only — it used to
    // be enough because the daemon's DI singleton was the only thing in the platform that
    // ever touched a worktree. h9k task drive (adversarial review, cycle 4) now runs a
    // second GitWorktreeManager in the CLI process against the same repository, so the
    // cross-process lock below is what actually serializes the two.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _repositoryLocks = new();

    /// <summary>
    /// How long <see cref="RefreshReadingCheckoutAsync"/>'s own nested checkout-lock acquisition
    /// waits before giving up on the fast-forward — deliberately much shorter than
    /// <see cref="AdHocGateRunner.CleanBaseCheckTimeoutCap"/>, and not derived from it, because this
    /// wait sits *inside* the repository lock that method already holds (independent pre-PR review,
    /// cycle 1, adversarial lens, medium): the checkout lock's other holder is typically a
    /// clean-base comparison's own gate spawn, budgeted off the gate's own recorded duration and
    /// able to run for up to VerifyGateTimeout (30 minutes by default), so waiting the full five
    /// minutes of CleanBaseCheckTimeoutCap here would still pin the repository lock — and every
    /// other CreateAsync/CheckoutExistingAsync/RemoveAsync/PruneAsync on the project — for that
    /// whole span to reach the identical "skip the comparison, honestly" outcome a much shorter wait
    /// already reaches.
    /// </summary>
    private static readonly TimeSpan CheckoutLockWaitDuringRefresh = TimeSpan.FromSeconds(5);

    public async Task<Worktree> CreateAsync(WorktreeRequest request, CancellationToken cancellationToken)
    {
        RefuseIllegalBranch(
            request.BaseBranch, request.TaskId,
            "the base branch this worktree is cut from — the project's own base, or a stacked parent's branch "
            + "carried onto this request through StackedBaseResolver's own resolution of RunDispatched.Branch");

        string repositoryPath = Path.GetFullPath(request.RepositoryPath);
        await using RepositoryLock repositoryLock = await AcquireRepositoryLockCoreAsync(repositoryPath, cancellationToken);
        {
            await BestEffortFetchAsync(repositoryPath, cancellationToken);

            string startPoint = await ResolveStartPointAsync(repositoryPath, request.BaseBranch, cancellationToken);
            string branch = await ResolveBranchNameAsync(repositoryPath, request, cancellationToken);
            string worktreePath = WorktreePathFor(repositoryPath, request);

            // `worktree add -b` writes no reflog entry for the branch's creation unless
            // core.logAllRefUpdates is set on this repository — a config the platform only
            // sets on a repo it clones itself (RepoMaterialiser.CloneAsync), never on a
            // hand-cut bare clone a project was pointed at. For a fresh branch this rarely
            // bites on its own: a linked worktree is not bare, so log_all_ref_updates defaults
            // on there regardless of the shared bare repo's setting, and the checkpoint-recompose
            // protocol's own fork-point reset lands back on exactly this creation tip anyway,
            // which logs it independently of this line (verified empirically; adversarial
            // review, cycle 1). The real hazard is CheckoutExistingAsync's remoteExists arm
            // below, which recreates a local branch ref from origin's tip after the ref itself
            // was deleted while origin still held it — no later fork-point reset ever revisits
            // that exact tip again, so an unlogged recreation there is invisible to both
            // WasEverLocalHeadAsync below and its twin in PullRequestOpener.PushBranchAsync,
            // reading a resumed recompose as someone else's rewrite. Materialise the ref
            // explicitly here too, the same way that arm does, so both creation paths behave
            // identically — this copy costs nothing even though only the other one is
            // load-bearing. The trailing empty <oldvalue> makes this a create-only
            // compare-and-swap — `worktree add -b` refused outright when the branch already
            // existed, and a plain update-ref would silently force-move it instead, which is
            // unsafe when ResolveBranchNameAsync's run-suffixed retry name collides with
            // another retry's (independent pre-PR review, cycle 8).
            await RunGitAsync(
                repositoryPath,
                $"update-ref --create-reflog refs/heads/{branch} {startPoint} \"\" " +
                $"-m \"branch: Created from {startPoint} by CreateAsync\"",
                cancellationToken);
            await RunGitAsync(
                repositoryPath,
                $"worktree add \"{worktreePath}\" {branch}",
                cancellationToken);

            // The start point resolved to a commit, recorded because the ref will not keep naming
            // this point (Worktree.StartPointCommit's own doc). Best-effort: a rev-parse that
            // cannot be read records nothing rather than a guess, and the one consumer refuses to
            // act without it.
            (int startPointExit, string startPointCommit, _) = await TryRunGitAsync(
                repositoryPath, $"rev-parse \"{startPoint}^{{commit}}\"", cancellationToken);

            logger.LogInformation(
                "Worktree {Path} created on branch {Branch} from {StartPoint}",
                worktreePath, branch, startPoint);
            return new Worktree(
                worktreePath, branch, startPoint,
                startPointExit == 0 ? startPointCommit.Trim() : string.Empty);
        }
    }

    public async Task<Worktree> CheckoutExistingAsync(FollowUpWorktreeRequest request, CancellationToken cancellationToken)
    {
        RefuseIllegalBranch(
            request.Branch, request.TaskId,
            "the branch this checkout is asked to resume — this task's own RetryBranch, last set by "
            + "TaskClaimed.ResumesBranch, TaskRetried.Branch or TaskHandedBack.Branch");

        string repositoryPath = Path.GetFullPath(request.RepositoryPath);
        await using RepositoryLock repositoryLock = await AcquireRepositoryLockCoreAsync(repositoryPath, cancellationToken);
        {
            string? originUnreadable = await BestEffortFetchAsync(repositoryPath, cancellationToken);

            string branch = request.Branch;

            // Worktrees are retained through closeout (Decisions Log #21), so the branch
            // is usually still checked out in the previous run's worktree — reuse it (it
            // IS the follow-up workspace; git also refuses to check the branch out twice).
            if (await FindWorktreeHoldingBranchAsync(repositoryPath, branch, cancellationToken) is { } retained)
            {
                if (Directory.Exists(retained))
                {
                    await SyncToOriginBestEffortAsync(repositoryPath, retained, branch, cancellationToken);
                    logger.LogInformation(
                        "Reusing retained worktree {Path} for follow-up on branch {Branch}", retained, branch);
                    return new Worktree(retained, branch, branch);
                }

                // Registered but purged from disk — collect the stale record and recreate.
                await RunGitAsync(repositoryPath, "worktree prune", cancellationToken);
            }

            string worktreePath = WorktreePathFor(repositoryPath, request.TaskId, request.RunId);
            bool localExists = await RefExistsAsync(repositoryPath, $"refs/heads/{branch}", cancellationToken);
            bool remoteExists = await RefExistsAsync(repositoryPath, $"refs/remotes/origin/{branch}", cancellationToken);

            if (localExists)
            {
                await RunGitAsync(repositoryPath, $"worktree add \"{worktreePath}\" {branch}", cancellationToken);
                await SyncToOriginBestEffortAsync(repositoryPath, worktreePath, branch, cancellationToken);
            }
            else if (remoteExists)
            {
                // `worktree add -b` writes no reflog entry for the branch's creation unless
                // core.logAllRefUpdates is set on this repository — a config the platform
                // only sets on a repo it clones itself (RepoMaterialiser.CloneAsync), never
                // on a hand-cut bare clone a project was pointed at. Without that entry,
                // origin's tip at creation time never appears in the branch reflog, so a
                // later checkpoint recompose that diverges from it looks indistinguishable
                // from someone else rewriting the branch to both WasEverLocalHeadAsync below
                // and its twin in PullRequestOpener.PushBranchAsync — refusing a legitimate
                // push, or hard-resetting a real recompose away, on a false "rewrite" read.
                // Materialise the ref explicitly so the creation point is always recorded,
                // regardless of repo config. The trailing empty <oldvalue> keeps this
                // create-only, matching CreateAsync's own guard above.
                await RunGitAsync(
                    repositoryPath,
                    $"update-ref --create-reflog refs/heads/{branch} refs/remotes/origin/{branch} \"\" " +
                    $"-m \"branch: Created from origin/{branch} by CheckoutExistingAsync\"",
                    cancellationToken);
                await RunGitAsync(repositoryPath, $"worktree add \"{worktreePath}\" {branch}", cancellationToken);
            }
            else if (originUnreadable is { } fetchFailure)
            {
                // Never a BranchGoneException, deliberately: the branch is not here, but the fetch
                // above failed, so refs/remotes/origin/* is whatever the last successful fetch
                // left — on a node that never fetched this branch, nothing. Declaring it gone
                // would turn an unreachable origin into "there is no work left anywhere" and let
                // the callers below cut fresh over a branch another node really did push
                // (adversarial review, cycle 1). This is a machine that could not do the job; the
                // typed exception lets the launcher wait out a passing network error rather than
                // fail the task, and any other fetch failure still fails the run loudly.
                throw new OriginUnreachableException(
                    fetchFailure,
                    $"Branch {branch} is not in {repositoryPath} locally and origin could not be read " +
                    $"(git fetch origin failed: {fetchFailure}), so whether origin still holds it is " +
                    $"unknown — cannot resume it.");
            }
            else
            {
                // BranchGoneException, not a plain WorktreeException: this is the one failure here
                // that says "there is nothing left to resume" rather than "this machine could not
                // do the job", and the callers that fall back to a fresh cut key off exactly that
                // distinction (the type's own doc carries the origin incident). Reached only when
                // origin was actually consulted — the arm above holds the case where it was not.
                throw new BranchGoneException(
                    branch,
                    $"Branch {branch} exists neither locally nor on origin in {repositoryPath} — cannot resume it.");
            }

            logger.LogInformation(
                "Worktree {Path} checked out on existing branch {Branch}", worktreePath, branch);
            return new Worktree(worktreePath, branch, localExists ? branch : $"origin/{branch}");
        }
    }

    public async Task<Worktree> CreatePrReviewCheckoutAsync(
        PrReviewWorktreeRequest request, CancellationToken cancellationToken)
    {
        string repositoryPath = Path.GetFullPath(request.RepositoryPath);
        await using RepositoryLock repositoryLock = await AcquireRepositoryLockCoreAsync(repositoryPath, cancellationToken);
        {
            // A plain `git fetch origin <refspec>` on the command line replaces the
            // configured `+refs/heads/*:refs/remotes/origin/*` for that invocation, so the
            // base branch's remote-tracking ref never advances on its own — refresh it first,
            // the same way CreateAsync and CheckoutExistingAsync do, so the diff every
            // downstream consumer runs against `origin/<base>` is not stale or missing.
            await BestEffortFetchAsync(repositoryPath, cancellationToken);

            string trackingRef = PrReviewTrackingRef(request.PullRequestNumber);
            string fetchArguments = $"fetch origin \"+refs/pull/{request.PullRequestNumber}/head:{trackingRef}\"";
            (int fetchExit, _, string fetchError) = await TryRunGitAsync(repositoryPath, fetchArguments, cancellationToken);
            if (fetchExit != 0)
            {
                throw new OriginUnreachableException(
                    fetchError.Trim(), $"git {fetchArguments} failed in {repositoryPath}: {fetchError.Trim()}");
            }

            // A safe pre-flight verdict is bound to one judged oid (idea 6be68ee2, finding 1,
            // phase two): GitHub's own read at pre-flight time and this fetch are two separate
            // observations of the same pull request, and they can disagree if the head moved in
            // the interval between them. Checked here, immediately after the fetch that could
            // have observed a moved head, rather than trusted because a caller already read one
            // fact about it earlier — the caller runs a fresh pre-flight against the oid actually
            // observed here instead of proceeding with a checkout the verdict was never about.
            if (request.ExpectedHeadOid.IsNotBlank())
            {
                (int revParseExit, string revParseOutput, _) = await TryRunGitAsync(
                    repositoryPath, $"rev-parse {trackingRef}", cancellationToken);
                string observedHeadOid = revParseOutput.Trim();
                if (revParseExit != 0
                    || !string.Equals(observedHeadOid, request.ExpectedHeadOid, StringComparison.OrdinalIgnoreCase))
                {
                    throw new PullRequestHeadMovedException(
                        request.ExpectedHeadOid, observedHeadOid,
                        $"Pull request #{request.PullRequestNumber}'s head moved: the pre-flight verdict was "
                        + $"judged against {request.ExpectedHeadOid}, but this checkout's own fetch observed "
                        + $"{(observedHeadOid.IsBlank() ? "no readable commit" : observedHeadOid)} instead.");
                }
            }

            string checkoutPath = WorktreePathFor(repositoryPath, request.TaskId, request.RunId);
            await CutStandaloneCheckoutAsync(
                repositoryPath, checkoutPath, trackingRef, request.BaseBranch, cancellationToken);

            logger.LogInformation(
                "Read-only standalone checkout {Path} detached at pull request #{Number}'s head",
                checkoutPath, request.PullRequestNumber);
            return new Worktree(checkoutPath, $"pr/{request.PullRequestNumber}", trackingRef);
        }
    }

    /// <summary>
    /// Cuts <paramref name="checkoutPath"/> as a standalone clone of <paramref name="repositoryPath"/>
    /// (<see cref="PrReviewCheckoutPlan"/>'s own doc has the shape and the reason). A creation that
    /// fails partway, cancellation included, removes what it made, so no half-built directory is
    /// left for a later cleanup that records nothing about it to miss.
    /// </summary>
    private async Task CutStandaloneCheckoutAsync(
        string repositoryPath, string checkoutPath, string trackingRef, string? baseBranch,
        CancellationToken cancellationToken)
    {
        // Refused rather than reused or cleared: the failure cleanup below deletes the directory,
        // so it must only ever delete one this call made.
        if (Path.Exists(checkoutPath))
        {
            throw new WorktreeException($"{checkoutPath} already exists, so a review checkout cannot be cut there.");
        }

        // The object directory is resolved the way the lock directory is, from git's own
        // common-dir answer, so a bare clone and an ordinary clone's .git both work.
        string objectsDirectory = Path.Combine(
            await ResolveCommonDirectoryAsync(repositoryPath, cancellationToken) ?? repositoryPath, "objects");

        string pinDirectory = PrReviewCheckoutPlan.PinRefDirectory(checkoutPath);
        try
        {
            // Pinned first, while the tracking ref still names the head, so the commit is never
            // reachable only through a ref the next `fetch --prune origin` can remove.
            await RunGitAsync(
                repositoryPath, $"update-ref {PrReviewCheckoutPlan.HeadPinRef(checkoutPath)} {trackingRef}", cancellationToken);

            bool mapLocalBranches = !await HoldsOriginTrackingRefsAsync(repositoryPath, cancellationToken);
            IReadOnlyList<PrReviewCheckoutStep> steps = PrReviewCheckoutPlan.Steps(
                checkoutPath, repositoryPath, trackingRef, mapLocalBranches);
            await RunGitAsync(steps[0].WorkingDirectory, steps[0].Arguments, endGitOnCancel: true, cancellationToken);

            string alternatesFile = PrReviewCheckoutPlan.AlternatesFile(checkoutPath);
            Directory.CreateDirectory(Path.GetDirectoryName(alternatesFile)
                ?? throw new WorktreeException($"{alternatesFile} has no parent directory."));
            await File.WriteAllTextAsync(alternatesFile, objectsDirectory + "\n", cancellationToken);

            foreach (PrReviewCheckoutStep step in steps.Skip(1))
            {
                await RunGitAsync(step.WorkingDirectory, step.Arguments, endGitOnCancel: true, cancellationToken);
            }

            // The base is pinned from what the checkout itself now holds, not from a second read of
            // the project's repository, so the pin is exactly the commit `origin/<base>` names there.
            // A base the checkout does not hold (a blank name, or a branch that is not there) is
            // simply not pinned: the diff against it could not have worked either.
            if (baseBranch.IsNotBlank())
            {
                (int baseExit, string baseCommit, _) = await TryRunGitAsync(
                    checkoutPath, $"rev-parse --verify --quiet \"refs/remotes/origin/{baseBranch}^{{commit}}\"", cancellationToken);
                if (baseExit == 0 && baseCommit.Trim() is { Length: > 0 } baseOid)
                {
                    await RunGitAsync(
                        repositoryPath, $"update-ref {PrReviewCheckoutPlan.BasePinRef(checkoutPath)} {baseOid}", cancellationToken);
                }
            }
        }
        catch
        {
            // Cleanup never takes the caller's token: a cancelled cut is exactly when it has to run.
            // By here a cancelled cut step's git has been killed (endGitOnCancel), so nothing is
            // still writing into the directory.
            DeleteDirectoryBestEffort(checkoutPath);
            await DeletePinRefsBestEffortAsync(repositoryPath, pinDirectory, CancellationToken.None);
            throw;
        }
    }

    /// <summary>
    /// Whether the project's repository holds any <c>refs/remotes/origin/*</c> ref beyond the
    /// pull-request tracking refs this manager writes itself, which is what <c>remote.origin.fetch</c>
    /// being configured leaves behind. A hand-cut <c>git clone --bare</c> has none: its branches
    /// are under <c>refs/heads/</c> and <c>git fetch origin</c> never maps them, so the checkout's
    /// cut has to map them (<see cref="PrReviewCheckoutPlan.Steps"/>). An unreadable listing counts
    /// as "holds some", so a git failure never adds a refspec that could collide with real refs.
    /// </summary>
    private async Task<bool> HoldsOriginTrackingRefsAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        (int exitCode, string refs, _) = await TryRunGitAsync(
            repositoryPath, "for-each-ref --format=%(refname) refs/remotes/origin/", cancellationToken);
        return exitCode != 0
            || refs.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(name => !name.StartsWith(PrReviewTrackingRefPrefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// Deletes the pins under <paramref name="pinDirectory"/> (<see cref="PrReviewCheckoutPlan.PinRefDirectory"/>),
    /// the head's and the base's. <c>update-ref -d</c> of a ref that is not there succeeds, so this is
    /// safe to call whether or not the cut got as far as making either. A failure is logged, not thrown: a stray pin costs a few bytes and a held object,
    /// and <see cref="PruneAsync"/> sweeps any whose checkout is gone. The failed-cut cleanup passes
    /// <see cref="CancellationToken.None"/> because a cancelled cut is exactly when it must still run.
    /// </summary>
    private async Task DeletePinRefsBestEffortAsync(
        string repositoryPath, string pinDirectory, CancellationToken cancellationToken)
    {
        foreach (string pinRef in new[] { $"{pinDirectory}/head", $"{pinDirectory}/base" })
        {
            (int exitCode, _, string error) = await TryRunGitAsync(
                repositoryPath, $"update-ref -d {pinRef}", cancellationToken);
            if (exitCode != 0)
            {
                logger.LogWarning("Review checkout pin {PinRef} could not be deleted: {Error}", pinRef, error.Trim());
            }
        }
    }

    public async Task RemoveAsync(string repositoryPath, string worktreePath, CancellationToken cancellationToken)
    {
        repositoryPath = Path.GetFullPath(repositoryPath);
        await using RepositoryLock repositoryLock = await AcquireRepositoryLockCoreAsync(repositoryPath, cancellationToken);
        {
            // A review checkout cut as a standalone clone is not registered with the repository, so
            // `git worktree remove` cannot take it down; it is deleted as a directory instead, and
            // only when it is provably one this manager cut (IsOwnStandaloneCheckoutAsync). Anything
            // else, linked worktrees included, goes to git, which refuses a path that is not a
            // linked worktree, so no other directory is ever deleted from here.
            if (await IsOwnStandaloneCheckoutAsync(repositoryPath, worktreePath, cancellationToken))
            {
                DeleteDirectory(Path.GetFullPath(worktreePath));
                await DeletePinRefsBestEffortAsync(repositoryPath, PrReviewCheckoutPlan.PinRefDirectory(worktreePath), cancellationToken);
                logger.LogInformation("Standalone review checkout {Path} removed", worktreePath);
                return;
            }

            await RunGitAsync(repositoryPath, $"worktree remove --force \"{worktreePath}\"", cancellationToken);
            logger.LogInformation("Worktree {Path} removed", worktreePath);
        }
    }

    public async Task DeletePrReviewTrackingRefAsync(
        string repositoryPath, int pullRequestNumber, CancellationToken cancellationToken)
    {
        repositoryPath = Path.GetFullPath(repositoryPath);
        await using RepositoryLock repositoryLock = await AcquireRepositoryLockCoreAsync(repositoryPath, cancellationToken);
        {
            // update-ref -d, not fetch --prune: nothing on origin ever named this ref (it
            // was fetched from refs/pull/<n>/head, a synthetic ref GitHub serves, into a
            // name of this platform's own choosing), so there is no remote-side deletion
            // for a prune to observe — only the local record this fetch created.
            await RunGitAsync(
                repositoryPath, $"update-ref -d {PrReviewTrackingRef(pullRequestNumber)}", cancellationToken);
            logger.LogInformation(
                "Pr-review tracking ref for pull request #{Number} deleted", pullRequestNumber);
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> is a standalone review checkout this manager cut for
    /// <paramref name="repositoryPath"/>, which is the only thing <see cref="RemoveAsync"/> deletes as
    /// a directory. Every condition has to hold: the path is not the repository, it sits directly
    /// beside it (where <see cref="WorktreePathFor(string, Guid, Guid)"/> puts every checkout) under the
    /// <c>wt-</c> name, it is not a link, its <c>.git</c> is a real directory rather than the file a
    /// linked worktree has, its alternates file names this repository's object directory, and this
    /// repository holds the head pin <see cref="PrReviewCheckoutPlan.HeadPinRef"/> names for it. The
    /// alternates entry ties the directory to this project, but a sibling made by hand with
    /// <c>git clone --shared</c> has the same one; only a checkout this manager cut has a pin, so the
    /// pin is what keeps someone else's clone, and its local work, from being deleted.
    /// </summary>
    private static async Task<bool> IsOwnStandaloneCheckoutAsync(
        string repositoryPath, string path, CancellationToken cancellationToken)
    {
        string checkout = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string repository = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryPath));
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(checkout, repository, comparison)
            || !string.Equals(Path.GetDirectoryName(checkout), Path.GetDirectoryName(repository), comparison)
            || !Path.GetFileName(checkout).StartsWith("wt-", StringComparison.Ordinal))
        {
            return false;
        }

        DirectoryInfo directory = new(checkout);
        DirectoryInfo gitDirectory = new(Path.Combine(checkout, ".git"));
        if (!directory.Exists || directory.LinkTarget is not null || !gitDirectory.Exists || gitDirectory.LinkTarget is not null)
        {
            return false;
        }

        string alternatesFile = PrReviewCheckoutPlan.AlternatesFile(checkout);
        if (!File.Exists(alternatesFile)
            || await ResolveCommonDirectoryAsync(repositoryPath, cancellationToken) is not { } commonDirectory)
        {
            return false;
        }

        string objectsDirectory = Path.TrimEndingDirectorySeparator(Path.Combine(commonDirectory, "objects"));
        string[] alternates = await File.ReadAllLinesAsync(alternatesFile, cancellationToken);
        if (!alternates.Any(line => string.Equals(
                Path.TrimEndingDirectorySeparator(line.Trim()), objectsDirectory, comparison)))
        {
            return false;
        }

        (int pinExit, _, _) = await TryRunGitAsync(
            repositoryPath, $"rev-parse --verify --quiet {PrReviewCheckoutPlan.HeadPinRef(checkout)}", cancellationToken);
        return pinExit == 0;
    }

    /// <summary>
    /// Recursive delete. On Windows it first clears the read-only attribute git puts on object
    /// files, which that platform otherwise refuses to delete; elsewhere a read-only file in a
    /// writable directory deletes as it is, and attributes are not touched at all, because setting
    /// one on a symbolic link a pull request committed would change the file it points at.
    /// </summary>
    private static void DeleteDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            // Reparse points are skipped, files and directories alike: a junction inside the
            // checkout is never walked (the walk would clear read-only flags on files outside it),
            // and a link's own attributes are never set, which would change its target's.
            EnumerationOptions options = new()
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            foreach (FileInfo file in new DirectoryInfo(path).EnumerateFiles("*", options))
            {
                if (file.Attributes.HasFlag(FileAttributes.ReadOnly))
                {
                    file.Attributes &= ~FileAttributes.ReadOnly;
                }
            }
        }

        Directory.Delete(path, recursive: true);
    }

    private void DeleteDirectoryBestEffort(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                DeleteDirectory(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Half-built review checkout {Path} could not be removed (safe to delete by hand)", path);
        }
    }

    private const string PrReviewTrackingRefPrefix = "refs/remotes/origin/pr-review/";

    private static string PrReviewTrackingRef(int pullRequestNumber) => $"{PrReviewTrackingRefPrefix}{pullRequestNumber}";

    public async Task PruneAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        repositoryPath = Path.GetFullPath(repositoryPath);
        await using RepositoryLock repositoryLock = await AcquireRepositoryLockCoreAsync(repositoryPath, cancellationToken);
        {
            await RunGitAsync(repositoryPath, "worktree prune", cancellationToken);
            await SweepOrphanedPinRefsAsync(repositoryPath, cancellationToken);
        }
    }

    /// <summary>
    /// Deletes the review-checkout pins whose checkout directory no longer exists, which is what a
    /// directory removed by hand, or a process killed between the cut and its cleanup, leaves
    /// behind. Runs under the repository lock the cut also holds, so a pin is never seen in the
    /// instant between its creation and the directory it belongs to.
    /// </summary>
    private async Task SweepOrphanedPinRefsAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        (int exitCode, string refs, _) = await TryRunGitAsync(
            repositoryPath, $"for-each-ref --format=%(refname) {PrReviewCheckoutPlan.PinRefPrefix}", cancellationToken);
        if (exitCode != 0)
        {
            return;
        }

        string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(repositoryPath));
        foreach (string pinRef in refs.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // A pin is <prefix><checkout directory name>/head or /base; the first segment is the directory.
            string remainder = pinRef[PrReviewCheckoutPlan.PinRefPrefix.Length..];
            string name = remainder.Split('/')[0];
            if (parent is not null && !Directory.Exists(Path.Combine(parent, name)))
            {
                await DeletePinRefsBestEffortAsync(
                    repositoryPath, PrReviewCheckoutPlan.PinRefPrefix + name, cancellationToken);
            }
        }
    }

    public async Task<CheckoutRefresh> RefreshReadingCheckoutAsync(
        string checkoutPath, string branch, CancellationToken cancellationToken)
    {
        // Fetch into, and lock, the repository this checkout actually resolves refs through, which
        // is not reliably the project's recorded repository path: repo/dev is a worktree of the
        // home's bare clone, and both --keep-repo-path and h9k project set --repo leave a project
        // pointing at some other clone. Fetching there would update refs nothing here reads, and
        // the behind-count below — taken in the checkout, against the refs its own repository
        // holds — would then be computed from refs nobody moved and logged as up to date. Asking
        // git is also the only answer that stays true for a checkout cut some other way.
        if (await ResolveRepositoryAsync(checkoutPath, cancellationToken) is not { } repositoryPath)
        {
            return new CheckoutRefresh(
                UpToDate: false,
                "is not a git checkout this node can read, so whether it holds current code is unobserved");
        }

        await using RepositoryLock repositoryLock = await AcquireRepositoryLockCoreAsync(repositoryPath, cancellationToken);
        {
            await BestEffortFetchAsync(repositoryPath, cancellationToken);

            // The fetch above only needs the repository lock (it writes refs shared across every
            // worktree, never checkoutPath's own working tree), but the rev-list and merge below
            // read and mutate checkoutPath itself — the identical checkout AcquireCheckoutLockAsync
            // guards for a gate spawn (VerificationRunner.DescribeCleanBaseComparisonAsync, `h9k
            // task verify`, `h9k project set --verify`). Before this lock existed here, those two
            // locks resolved to different files for a linked worktree (this one's own git-dir vs.
            // the shared repository's git-common-dir), so a gate command running under the checkout
            // lock and this fast-forward could interleave freely — the merge could rewrite the tree
            // out from under a build already reading it, and the resulting failure would be recorded
            // (and cached) as an observation of a commit whose tree was never actually what ran
            // (independent pre-PR review, cycle 3, conformance and adversarial lenses, both high).
            // Acquired nested inside the repository lock, never the other way around, so the two
            // locks always acquire in the same order across every caller and cannot deadlock against
            // each other. Skipped when the checkout IS the repository (a bare clone, or an ordinary
            // non-worktree checkout — the two paths this method's own two tests exercise fresh
            // clones through) — AcquireCheckoutLockCoreAsync would resolve to the identical
            // git-common-dir and the identical semaphore key as the repository lock already held
            // above, and re-entering a non-reentrant SemaphoreSlim on the exact same instance is a
            // guaranteed self-deadlock, not exclusion.
            //
            // The wait to acquire it is bounded to CheckoutLockWaitDuringRefresh — deliberately NOT
            // AdHocGateRunner.CleanBaseCheckTimeoutCap, even though every other checkout-lock waiter
            // in the codebase uses that constant (independent pre-PR review, cycle 1, adversarial
            // lens, medium): this wait sits *inside* the repository lock acquired above, and the
            // checkout lock's other holder is typically a clean-base comparison's own gate spawn,
            // now budgeted off the gate's own recorded duration rather than a fixed cap, so it can
            // run for up to VerifyGateTimeout (30 minutes by default) — pinning CleanBaseCheckTimeoutCap's
            // own five minutes here would still block the repository lock, and with it every other
            // CreateAsync/CheckoutExistingAsync/RemoveAsync/PruneAsync on the project (including the
            // daemon's own dispatch loop), for five minutes to reach the exact same outcome a much
            // shorter wait already reaches: timing out here means only that this refresh cannot
            // confirm the checkout is current right now, and the caller already treats !UpToDate as
            // "skip the comparison, honestly" — the same honest skip whether this wait was five
            // seconds or five minutes, so only the shorter one is worth paying for.
            string fullCheckoutPath = Path.GetFullPath(checkoutPath);
            IAsyncDisposable? checkoutLock;
            if (fullCheckoutPath == repositoryPath)
            {
                checkoutLock = null;
            }
            else
            {
                using CancellationTokenSource lockBudget =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                lockBudget.CancelAfter(CheckoutLockWaitDuringRefresh);
                try
                {
                    checkoutLock = await AcquireCheckoutLockCoreAsync(fullCheckoutPath, lockBudget.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return new CheckoutRefresh(
                        UpToDate: false,
                        "could not acquire its checkout lock within "
                        + $"{CheckoutLockWaitDuringRefresh.TotalSeconds:0} seconds, so whether it "
                        + "holds current code is unobserved");
                }
            }

            await using (checkoutLock)
            {
                (int behindExit, string counted, string countError) = await TryRunGitAsync(
                    checkoutPath, $"rev-list --count HEAD..origin/{branch}", cancellationToken);
                if (behindExit != 0 || !int.TryParse(counted.Trim(), out int behind))
                {
                    return new CheckoutRefresh(
                        UpToDate: false,
                        $"could not be compared against origin/{branch} ({countError.Trim()}), so whether it "
                        + "holds current code is unobserved");
                }

                if (behind == 0)
                {
                    return new CheckoutRefresh(UpToDate: true, $"already at origin/{branch}");
                }

                // Fast-forward only. Whatever is uncommitted or committed locally under a reading
                // checkout is somebody's, and this is not the place that gets to decide it was not
                // wanted — SyncToOriginBestEffortAsync resets, but that one owns a run's own worktree.
                (int mergeExit, _, string mergeError) = await TryRunGitAsync(
                    checkoutPath, $"merge --ff-only origin/{branch}", cancellationToken);
                (_, string head, _) = await TryRunGitAsync(checkoutPath, "rev-parse --short HEAD", cancellationToken);

                return mergeExit == 0
                    ? new CheckoutRefresh(UpToDate: true, $"fast-forwarded {behind} commit(s) to origin/{branch}")
                    : new CheckoutRefresh(
                        UpToDate: false,
                        $"is {behind} commit(s) behind origin/{branch} at {head.Trim()} and could not be "
                        + $"fast-forwarded ({mergeError.Trim()}); it was left exactly as it is");
            }
        }
    }

    public async Task DeleteBranchEverywhereAsync(
        string repositoryPath,
        string branch,
        Func<CancellationToken, Task<RemoteBranchDeletionOwner>> readRemoteDeletion,
        CancellationToken cancellationToken)
    {
        repositoryPath = Path.GetFullPath(repositoryPath);
        await using RepositoryLock repositoryLock = await AcquireRepositoryLockCoreAsync(repositoryPath, cancellationToken);

        // Read only once the lock is held: an answer from before that wait could be stale by the push.
        RemoteBranchDeletionOwner remoteDeletion = await readRemoteDeletion(cancellationToken);

        // The sequence itself is decided by MergedBranchCleanup, not here: which steps run is the
        // one thing about this method worth reading (and testing) on its own, and running the plan
        // is what is left. A nonzero exit on the origin probe leaves originPresent false, which
        // skips every remaining step — all of them are about origin.
        bool originPresent = true;
        bool localDeleted = false;
        bool remoteDeleteAttempted = false;
        foreach (MergedBranchCleanupStep step in MergedBranchCleanup.Plan(branch, remoteDeletion))
        {
            if (!originPresent && step.Stage != MergedBranchCleanupStage.DeleteLocalBranch)
            {
                continue;
            }

            (int exitCode, _, string error) = await TryRunGitAsync(repositoryPath, step.Arguments, cancellationToken);
            switch (step.Stage)
            {
                case MergedBranchCleanupStage.DeleteLocalBranch:
                    localDeleted = exitCode == 0;
                    if (!localDeleted)
                    {
                        logger.LogDebug("Local branch {Branch} not deleted ({Error})", branch, error.Trim());
                    }

                    break;

                case MergedBranchCleanupStage.ReadOriginUrl:
                    originPresent = exitCode == 0;
                    break;

                case MergedBranchCleanupStage.DeleteRemoteBranch:
                    remoteDeleteAttempted = true;

                    // The merge often deletes the remote branch already; a failure here is expected.
                    if (exitCode != 0)
                    {
                        logger.LogDebug("Remote branch {Branch} not deleted ({Error})", branch, error.Trim());
                    }

                    break;

                case MergedBranchCleanupStage.PruneRemoteRefs:
                    if (exitCode != 0)
                    {
                        logger.LogWarning(
                            "git fetch --prune failed for {Repository} ({Error})", repositoryPath, error.Trim());
                    }

                    break;
            }
        }

        // Best effort by design: local/remote deletion failures are logged above and
        // are often expected (the merge may have deleted the remote branch already).
        logger.LogInformation(
            "Branch {Branch} cleanup pass finished for {Repository} (local {LocalOutcome}, remote push {RemoteOutcome})",
            branch, repositoryPath,
            localDeleted ? "deleted" : "not deleted",
            DescribeRemoteDeletion(originPresent, remoteDeleteAttempted, remoteDeletion));
    }

    /// <summary>
    /// What the cleanup's own log line says about the remote half. "GitHub owns the deletion" is
    /// the line a human reads when a merged branch is still on origin after a closeout and wants
    /// to know whether this platform decided not to touch it (Decisions Log #186)
    /// or simply failed to.
    /// <para>
    /// Every arm reports what this pass actually did, the owner included: "GitHub owns it" is said
    /// only where that owner is what left the step out, so a plan that one day omits the step for
    /// some other reason reads as the honest gap it would be rather than inheriting this sentence.
    /// </para>
    /// </summary>
    internal static string DescribeRemoteDeletion(
        bool originPresent, bool remoteDeleteAttempted, RemoteBranchDeletionOwner remoteDeletion) =>
        (originPresent, remoteDeleteAttempted, remoteDeletion) switch
        {
            (false, _, _) => "skipped (no origin remote)",
            (_, true, _) => "attempted",
            (_, false, RemoteBranchDeletionOwner.GitHub) =>
                "skipped (GitHub owns the deletion: this repository deletes head branches on merge, "
                + "and only its own deletion retargets stacked children instead of closing them)",
            (_, false, RemoteBranchDeletionOwner.WithheldForOpenPullRequest) =>
                "withheld (an open pull request is based on the branch, and deleting it would close that "
                + "pull request)",
            (_, false, RemoteBranchDeletionOwner.WithheldForUnreadPullRequests) =>
                "withheld (the list of open pull requests based on the branch could not be read)",
            _ => "skipped (nothing in this cleanup's plan pushed a deletion)",
        };

    /// <summary>Scans git worktree list for the worktree (other than the repo itself) holding the branch.</summary>
    private static async Task<string?> FindWorktreeHoldingBranchAsync(
        string repositoryPath, string branch, CancellationToken cancellationToken)
    {
        (int exitCode, string output, _) = await TryRunGitAsync(
            repositoryPath, "worktree list --porcelain", cancellationToken);
        if (exitCode != 0)
        {
            return null;
        }

        string? currentPath = null;
        foreach (string line in output.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("worktree ", StringComparison.Ordinal))
            {
                currentPath = line["worktree ".Length..];
            }
            else if (line == $"branch refs/heads/{branch}"
                && currentPath is not null
                && Path.GetFullPath(currentPath) != repositoryPath)
            {
                return currentPath;
            }
        }

        return null;
    }

    /// <summary>
    /// Brings a resumed branch up to date with origin before the follow-up run starts.
    /// Review feedback may have landed as commits on the PR itself (web-applied
    /// suggestions); a clean fast-forward picks them up, and a local tip strictly ahead
    /// of origin is kept as-is (unpushed work — a follow-up whose push never landed —
    /// that a reset would destroy), and a worktree holding uncommitted work is never
    /// touched at all (a retried run may be rescuing a stranded attempt). Diverged clean
    /// tips are ambiguous, though, since the build-session checkpoint-and-recompose
    /// protocol (task: build sessions stop stranding finished work uncommitted) can make
    /// THIS worktree's own history diverge from a tip it pushed itself: a resumed run
    /// resets to the branch's fork point and recomposes fresh commits over it, so a later
    /// resume whose recompose never got pushed sees a local tip that shares no ancestry
    /// with origin, exactly what an external rewrite looks like. <see cref="WasEverLocalHeadAsync"/>
    /// picks a side rather than proving one: if origin's tip ever WAS this local branch's own
    /// tip (recorded in the branch ref's own reflog, which every worktree that ever moved it
    /// shares — not just this one), the local tip is kept, the same as the strictly-ahead case.
    /// This is chosen, not entailed — the reflog condition cannot distinguish "this local
    /// checkpoint recompose never reached origin" from "origin was deliberately rolled back
    /// (a human force-pushing over a bad automated tip) to a commit this branch once held", and
    /// picking the local tip is wrong in the second case: nothing downstream re-checks the
    /// human's intent, so a subsequent push can silently force the discarded tip back onto
    /// origin. It is the chosen default anyway because the first case is the routine one this
    /// task adds and the second is a deliberate, comparatively rare operator intervention. Only
    /// a tip this branch
    /// never held anywhere is treated as a genuine rewrite on origin (narrative follow-ups
    /// force-push rebased history, Decisions Log #26), where the remote tip is the pull
    /// request's truth and the worktree resets to it. Checking the branch's own reflog rather
    /// than this worktree's private HEAD reflog matters because a worktree can be removed and
    /// re-added on a surviving local branch (an operator or a temp cleaner deleting the
    /// directory outside the platform's own remove-then-delete-branch paths): the new
    /// worktree's HEAD reflog starts empty even though the branch itself still remembers every
    /// tip it ever held (independent pre-PR review, cycle 2). The old tip stays reachable via
    /// the reflog either way.
    /// </summary>
    private async Task SyncToOriginBestEffortAsync(
        string repositoryPath, string worktreePath, string branch, CancellationToken cancellationToken)
    {
        if (!await RefExistsAsync(repositoryPath, $"refs/remotes/origin/{branch}", cancellationToken))
        {
            return;
        }

        // Ancestry decides, not merge exit codes: --ff-only also fails on a dirty
        // worktree it would overwrite, which is not divergence (review finding, PR #10).
        (int aheadExit, _, _) = await TryRunGitAsync(
            worktreePath, $"merge-base --is-ancestor origin/{branch} HEAD", cancellationToken);
        if (aheadExit == 0)
        {
            // Equal or strictly ahead: unpushed work a sync must not touch.
            return;
        }

        // Behind or diverged from here on. Uncommitted work vetoes every destructive
        // path — a retried run may be resuming a worktree holding a stranded attempt,
        // and rescuing that work is the point of resuming.
        (int statusExit, string status, _) = await TryRunGitAsync(worktreePath, "status --porcelain", cancellationToken);
        if (statusExit != 0 || status.Trim().Length > 0)
        {
            logger.LogWarning(
                "Branch {Branch} is behind or diverged from origin, but the worktree holds uncommitted work — keeping it untouched",
                branch);
            return;
        }

        (int behindExit, _, _) = await TryRunGitAsync(
            worktreePath, $"merge-base --is-ancestor HEAD origin/{branch}", cancellationToken);
        if (behindExit == 0)
        {
            // Strictly behind with a clean tree: a fast-forward picks up commits that
            // landed on the PR itself (web-applied suggestions).
            await TryRunGitAsync(worktreePath, $"merge --ff-only origin/{branch}", cancellationToken);
            return;
        }

        (_, string originTip, _) = await TryRunGitAsync(worktreePath, $"rev-parse origin/{branch}", cancellationToken);
        if (await WasEverLocalHeadAsync(worktreePath, branch, originTip.Trim(), cancellationToken))
        {
            logger.LogInformation(
                "Branch {Branch} diverged from a tip this branch held itself — treating it as a local " +
                "checkpoint recompose that never reached origin rather than a rewrite — keeping the " +
                "local tip",
                branch);
            return;
        }

        (_, string staleTip, _) = await TryRunGitAsync(worktreePath, "rev-parse HEAD", cancellationToken);
        (int resetExit, _, string resetError) = await TryRunGitAsync(
            worktreePath, $"reset --hard origin/{branch}", cancellationToken);
        if (resetExit == 0)
        {
            logger.LogInformation(
                "Branch {Branch} was rewritten on origin; worktree reset from stale tip {StaleTip} to the remote tip",
                branch, staleTip.Trim());
        }
        else
        {
            logger.LogWarning(
                "Branch {Branch} diverged from origin and could not reset ({Error}); continuing from the local tip",
                branch, resetError.Trim());
        }
    }

    /// <summary>
    /// Whether <paramref name="commit"/> was ever <paramref name="branch"/>'s own tip, per the
    /// branch ref's <c>logs/refs/heads/&lt;branch&gt;</c> reflog. Unlike <c>logs/HEAD</c> (which
    /// <c>git worktree</c> support gives every linked worktree separately, under its own gitdir),
    /// a branch ref and its reflog live in the shared repository and are visible from any
    /// worktree that has the branch checked out, so this survives the worktree that made the
    /// commit being removed and re-added elsewhere on the same branch. A commit that shows up
    /// here is one this branch was reset through or committed to, in any worktree; a commit that
    /// never appears here came from somewhere else entirely.
    /// </summary>
    private static async Task<bool> WasEverLocalHeadAsync(
        string worktreePath, string branch, string commit, CancellationToken cancellationToken)
    {
        (int exitCode, string output, _) = await TryRunGitAsync(
            worktreePath, $"reflog show {branch} --format=%H", cancellationToken);
        if (exitCode != 0)
        {
            return false;
        }

        return output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(commit, StringComparer.Ordinal);
    }

    private SemaphoreSlim LockFor(string repositoryPath) =>
        _repositoryLocks.GetOrAdd(repositoryPath, _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// Serializes worktree/fetch operations against one repository both within this process
    /// (the semaphore) and across processes (a lock file dropped in the repository itself):
    /// h9k task drive now runs a second GitWorktreeManager in the CLI process against the same
    /// repository the daemon's own DI singleton touches, so the in-process semaphore alone no
    /// longer covers every writer (adversarial review, cycle 4).
    /// </summary>
    private async Task<RepositoryLock> AcquireRepositoryLockCoreAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        SemaphoreSlim mutex = LockFor(repositoryPath);
        await mutex.WaitAsync(cancellationToken);
        try
        {
            FileStream crossProcessLock = await AcquireCrossProcessLockAsync(repositoryPath, cancellationToken);
            return new RepositoryLock(mutex, crossProcessLock);
        }
        catch
        {
            mutex.Release();
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<IAsyncDisposable> AcquireRepositoryLockAsync(string repositoryPath, CancellationToken cancellationToken) =>
        // Normalized exactly like every method above, so a caller's relative or differently
        // formatted path still keys the same in-process semaphore (_repositoryLocks) as the
        // fully-qualified path CreateAsync/CheckoutExistingAsync/etc. already normalize to —
        // otherwise two equivalent paths would take two different in-process locks and this
        // method would fail to serialize against them at all.
        await AcquireRepositoryLockCoreAsync(Path.GetFullPath(repositoryPath), cancellationToken);

    /// <inheritdoc/>
    public async Task<IAsyncDisposable> AcquireCheckoutLockAsync(string checkoutPath, CancellationToken cancellationToken) =>
        await AcquireCheckoutLockCoreAsync(Path.GetFullPath(checkoutPath), cancellationToken);

    /// <summary>
    /// Shared by the public <see cref="AcquireCheckoutLockAsync"/> and by
    /// <see cref="RefreshReadingCheckoutAsync"/>'s own internal use of the identical lock around
    /// the rev-list/merge it runs against a checkout it does not own exclusively. <paramref
    /// name="fullCheckoutPath"/> must already be normalized (<see cref="Path.GetFullPath(string)"/>)
    /// — both callers normalize before calling in, so this does not repeat it.
    /// </summary>
    private async Task<IAsyncDisposable> AcquireCheckoutLockCoreAsync(string fullCheckoutPath, CancellationToken cancellationToken)
    {
        SemaphoreSlim mutex = LockFor(fullCheckoutPath);
        await mutex.WaitAsync(cancellationToken);
        try
        {
            string lockDirectory = await ResolveCheckoutLockDirectoryAsync(fullCheckoutPath, cancellationToken);
            FileStream crossProcessLock = await AcquireLockFileAsync(lockDirectory, cancellationToken);
            return new RepositoryLock(mutex, crossProcessLock);
        }
        catch
        {
            mutex.Release();
            throw;
        }
    }

    /// <summary>
    /// FileShare.None maps to an exclusive advisory lock on Unix (the same mechanism
    /// SingleInstanceGuard already uses for the daemon's own single-instance check) and to a
    /// real exclusive lock on Windows: whichever process's FileStream opens it first holds it
    /// until disposed, so a second process racing the same repository waits here instead of
    /// losing a `git worktree add` / `git fetch` to a locked ref file.
    /// </summary>
    private async Task<FileStream> AcquireCrossProcessLockAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        string lockDirectory = await ResolveLockDirectoryAsync(repositoryPath, cancellationToken);
        return await AcquireLockFileAsync(lockDirectory, cancellationToken);
    }

    /// <summary>
    /// The retry loop shared by <see cref="AcquireCrossProcessLockAsync"/> and
    /// <see cref="AcquireCheckoutLockAsync"/> — identical mechanics, differing only in which
    /// directory <paramref name="lockDirectory"/> resolved to (the repository's shared
    /// git-common-dir for the former, one checkout's own private git-dir for the latter).
    /// </summary>
    private async Task<FileStream> AcquireLockFileAsync(string lockDirectory, CancellationToken cancellationToken)
    {
        string lockFilePath = Path.Combine(lockDirectory, ".h9k-worktree.lock");
        DateTimeOffset waitStarted = DateTimeOffset.UtcNow;
        DateTimeOffset nextLogAt = waitStarted.AddSeconds(1);
        while (true)
        {
            try
            {
                return new FileStream(lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (DirectoryNotFoundException)
            {
                // lockDirectory's own repository or checkout no longer exists (removed
                // out-of-band, or pruned by an earlier step in the same call chain) — no process
                // can ever release a lock for a directory that is gone, so retrying here would
                // spin until the caller's own cancellation fires instead of failing honestly
                // right away. CloseoutEngine.RemoveWorktreeBestEffortAsync's own best-effort catch
                // already treats any non-cancellation exception as "safe to log and continue",
                // which is exactly the right outcome for a repository that has already vanished.
                throw new WorktreeException($"Repository or checkout lock directory {lockDirectory} no longer exists on disk.");
            }
            catch (IOException)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Unbounded on purpose (a holder wedged on a hung fetch still has to release
                // eventually, and there is no safe value to time this out to), but silent for
                // the whole wait was the actual defect: before this lock existed, the CLI never
                // contended for anything the daemon held, so an operator running h9k task drive
                // against a repository the daemon's own GitWorktreeManager was mid-fetch on saw
                // nothing at all print until they gave up and interrupted it (adversarial
                // review, cycle 4). A periodic line naming the lock file is the minimum needed
                // to tell "waiting on another h9k process" apart from "hung".
                DateTimeOffset now = DateTimeOffset.UtcNow;
                if (now >= nextLogAt)
                {
                    logger.LogInformation(
                        "Waiting on cross-process worktree lock {LockFile} ({Elapsed:0}s elapsed) — another h9k process is using this repository",
                        lockFilePath, (now - waitStarted).TotalSeconds);
                    nextLogAt = now.AddSeconds(5);
                }

                await Task.Delay(50, cancellationToken);
            }
        }
    }

    /// <summary>
    /// git's own directory — the bare clone itself, or an ordinary checkout's <c>.git</c> — so
    /// the lock file lands somewhere git already owns rather than in a working tree a human
    /// might `git add -A` and commit by accident: a project registered against an ordinary
    /// (non-bare) clone has <c>repositoryPath</c> pointing straight at that clone's root, same
    /// as <see cref="ResolveRepositoryAsync"/> resolves for it, and the hall9k project's own bare
    /// clone hid this because a bare repository's git-common-dir already is its root (conformance
    /// review, cycle 1). Falls back to <paramref name="repositoryPath"/> itself — the previous,
    /// working-tree-visible location — when git cannot answer (the checkout doesn't exist yet, or
    /// has already vanished), so the DirectoryNotFoundException case above still behaves exactly
    /// as it did before this method existed.
    /// </summary>
    private static async Task<string> ResolveLockDirectoryAsync(string repositoryPath, CancellationToken cancellationToken) =>
        await ResolveCommonDirectoryAsync(repositoryPath, cancellationToken) ?? repositoryPath;

    /// <summary>
    /// <c>git rev-parse --git-common-dir</c> as an absolute path, or null when git cannot answer.
    /// The one place the repository's shared git directory is read, for the lock directory and for
    /// the object directory a review checkout borrows from.
    /// </summary>
    private static async Task<string?> ResolveCommonDirectoryAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        (int exitCode, string commonDirectory, _) = await TryRunGitAsync(
            repositoryPath, "rev-parse --git-common-dir", cancellationToken);
        return exitCode != 0 || commonDirectory.Trim() is not { Length: > 0 } answer
            ? null
            : Path.GetFullPath(answer, Path.GetFullPath(repositoryPath));
    }

    /// <summary>
    /// <paramref name="checkoutPath"/>'s own git-dir — <c>--git-dir</c>, deliberately not
    /// <see cref="ResolveLockDirectoryAsync"/>'s <c>--git-common-dir</c> — so
    /// <see cref="AcquireCheckoutLockAsync"/>'s lock file lands somewhere private to this one
    /// checkout: a linked worktree's git-dir is its own subdirectory of the repository's shared
    /// administrative area (<c>&lt;common&gt;/worktrees/&lt;name&gt;</c>), never the shared area
    /// itself, so this resolves to a different directory than <see cref="ResolveLockDirectoryAsync"/>
    /// would for the identical checkout — exactly the decoupling <see cref="AcquireCheckoutLockAsync"/>
    /// exists for. Falls back to <paramref name="checkoutPath"/> itself when git cannot answer, the
    /// same convention <see cref="ResolveLockDirectoryAsync"/> follows for the identical reason.
    /// </summary>
    private static async Task<string> ResolveCheckoutLockDirectoryAsync(string checkoutPath, CancellationToken cancellationToken)
    {
        (int exitCode, string gitDirectory, _) = await TryRunGitAsync(
            checkoutPath, "rev-parse --git-dir", cancellationToken);
        if (exitCode != 0 || gitDirectory.Trim() is not { Length: > 0 } answer)
        {
            return checkoutPath;
        }

        return Path.GetFullPath(answer, Path.GetFullPath(checkoutPath));
    }

    private sealed class RepositoryLock(SemaphoreSlim mutex, FileStream crossProcessLock) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            crossProcessLock.Dispose();
            mutex.Release();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// The repository a working tree resolves its refs through, in the same terms every other
    /// method here uses: the bare clone for a worktree cut from one, and the clone's own root
    /// (not its <c>.git</c>) for an ordinary checkout, so a lock taken on it is the same lock
    /// CreateAsync and the rest take. Null when the path is not a checkout git will answer for.
    /// </summary>
    private static async Task<string?> ResolveRepositoryAsync(string checkoutPath, CancellationToken cancellationToken)
    {
        (int exitCode, string commonDirectory, _) = await TryRunGitAsync(
            checkoutPath, "rev-parse --git-common-dir", cancellationToken);
        if (exitCode != 0 || commonDirectory.Trim() is not { Length: > 0 } answer)
        {
            return null;
        }

        // git answers relative to the directory it ran in for an ordinary checkout (".git") and
        // absolute for a linked worktree; both resolve against the checkout.
        string resolved = Path.GetFullPath(answer, Path.GetFullPath(checkoutPath));
        return Path.GetFileName(Path.TrimEndingDirectorySeparator(resolved)) == ".git"
            ? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(resolved)) ?? resolved
            : resolved;
    }

    /// <summary>
    /// Refreshes this repository's view of origin, and carries on regardless when it cannot —
    /// every caller here would rather work from local refs than not work at all.
    /// </summary>
    /// <returns>
    /// Null when this repository's view of origin is current enough to conclude something from:
    /// the fetch succeeded, or there is no origin configured at all, in which case a branch
    /// missing from <c>refs/remotes/origin/*</c> really is missing from origin. The fetch's own
    /// error when it is not, so a caller about to declare a branch gone can refuse to instead
    /// (adversarial review, cycle 1 — the remote-tracking refs behind that call are whatever the
    /// last successful fetch left, which on a node that has never fetched this branch is nothing).
    /// </returns>
    private async Task<string?> BestEffortFetchAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        (int exitCode, _, _) = await TryRunGitAsync(repositoryPath, "remote get-url origin", cancellationToken);
        if (exitCode != 0)
        {
            return null;
        }

        (int fetchExit, _, string fetchError) = await TryRunGitAsync(repositoryPath, "fetch origin", cancellationToken);
        if (fetchExit == 0)
        {
            return null;
        }

        logger.LogWarning("git fetch failed for {Repository} ({Error}); using local refs", repositoryPath, fetchError.Trim());
        return fetchError.Trim() is { Length: > 0 } detail ? detail : $"git fetch origin exited {fetchExit}";
    }

    private async Task<string> ResolveStartPointAsync(string repositoryPath, string baseBranch, CancellationToken cancellationToken)
    {
        // Prefer the remote-tracking ref (log #4); fall back to the local branch for
        // repos with no origin (tests, purely local projects).
        foreach (string candidate in new[] { $"origin/{baseBranch}", baseBranch })
        {
            (int exitCode, _, _) = await TryRunGitAsync(
                repositoryPath, $"rev-parse --verify --quiet \"{candidate}^{{commit}}\"", cancellationToken);
            if (exitCode == 0)
            {
                return candidate;
            }
        }

        throw new WorktreeException(
            $"Neither origin/{baseBranch} nor {baseBranch} resolves to a commit in {repositoryPath}.");
    }

    /// <summary>
    /// The one place a task branch is ever named. The project's template decides the shape (the
    /// default renders the same <c>task/&lt;shortid&gt;-&lt;slug&gt;</c> this method hard-coded
    /// before projects could state a convention), and the result is handed straight back to the
    /// caller, which records it on <c>RunDispatched</c> — nothing re-renders it later, which is
    /// what keeps <c>PullRequestOpener</c>'s much-later verbatim push pointed at a ref that exists.
    /// <para>
    /// The collision retry is unchanged and template-agnostic: whatever the template rendered gets
    /// the same run suffix. It cannot make a legal name illegal, because
    /// <see cref="BranchNameTemplate.Render"/> guarantees a name ending in a character git allows
    /// and the suffix adds only <c>-r</c> and four hex digits.
    /// </para>
    /// <para>
    /// The collision check itself has to look at <c>refs/remotes/origin/*</c> as well as
    /// <c>refs/heads/*</c> — a guarantee the hard-coded name used to get for free, since it always
    /// embedded the task's own unique short id, but a project's template need not contain
    /// <c>{shortid}</c> at all. A tracker-keyed template such as <c>{key}</c> can render a name
    /// someone already pushed to origin under their own local branch of the same name, in which
    /// case only the local check would miss it: <c>CreateAsync</c>'s fetch lands that branch at
    /// <c>refs/remotes/origin/&lt;branch&gt;</c>, never at <c>refs/heads/&lt;branch&gt;</c>
    /// (<c>RepoMaterialiser</c> maps the bare clone's refspec that way), so a local-only check
    /// would create a fresh local branch that shares no history with origin's tip under that name
    /// and let the run build its whole change there — only for the eventual push to be refused
    /// once the run has already done all its work. <see cref="CheckoutExistingAsync"/> already
    /// checks both refs for the same reason (adversarial pre-PR review, cycle 3).
    /// </para>
    /// </summary>
    private async Task<string> ResolveBranchNameAsync(string repositoryPath, WorktreeRequest request, CancellationToken cancellationToken)
    {
        // Parse answers an empty reference for a task carrying none, and Render turns that into a
        // stated "no key" rather than an empty segment — so there is no null case to special-case.
        string branch = request.BranchNameTemplate.Render(
            request.TaskId, request.Objective, ExternalReference.Parse(request.ExternalReference).Key);

        // Branch per task — but a retried task's failed worktree is retained (cleanup policy, log
        // #4) and still holds the branch, so retries get a run-suffixed name. A name that already
        // exists on origin, but never locally, needs the same suffix: nothing else notices until
        // the eventual push is refused for a branch this node never accounted for.
        bool collides =
            await RefExistsAsync(repositoryPath, $"refs/heads/{branch}", cancellationToken)
            || await RefExistsAsync(repositoryPath, $"refs/remotes/origin/{branch}", cancellationToken);

        return collides
            ? $"{branch}-r{Short(request.RunId)[..4]}"
            : branch;
    }

    private static async Task<bool> RefExistsAsync(string repositoryPath, string reference, CancellationToken cancellationToken)
    {
        (int exitCode, _, _) = await TryRunGitAsync(
            repositoryPath, $"rev-parse --verify --quiet \"{reference}^{{commit}}\"", cancellationToken);
        return exitCode == 0;
    }

    private static string WorktreePathFor(string repositoryPath, WorktreeRequest request) =>
        WorktreePathFor(repositoryPath, request.TaskId, request.RunId);

    private static string WorktreePathFor(string repositoryPath, Guid taskId, Guid runId)
    {
        string parent = Path.GetDirectoryName(repositoryPath.TrimEnd(Path.DirectorySeparatorChar))
            ?? throw new WorktreeException($"Repository path {repositoryPath} has no parent directory.");
        return Path.Combine(parent, $"wt-{Short(taskId)}-{Short(runId)}");
    }

    // UUIDv7 front-loads the timestamp — same-instant ids share their FIRST chars, so a
    // short id must come from the random tail, never the head.
    private static string Short(Guid id) => id.ToString("N")[^8..];

    /// <summary>
    /// Refuses <paramref name="branch"/> before it becomes a git argument, whether it names the
    /// base a fresh worktree is cut from (<see cref="CreateAsync"/>) or the branch an existing one
    /// is asked to resume (<see cref="CheckoutExistingAsync"/>) — the one choke point every carrier
    /// of a branch string this platform ever hands to git passes through here, whatever event
    /// replicated it in (security review idea 6be68ee2, process-injection finding 2): a rendered
    /// template is already vetted by <c>BranchNameTemplate.Render</c> by the time it reaches this
    /// class, but <see cref="WorktreeRequest.BaseBranch"/> and <see cref="FollowUpWorktreeRequest.Branch"/>
    /// never pass through that renderer at all — they are a stacked parent's own branch, or a task's
    /// own <c>RetryBranch</c>/<c>FollowUpBranch</c>, read straight off task or run state that can
    /// have replicated from another fleet node.
    /// </summary>
    private void RefuseIllegalBranch(string branch, Guid taskId, string role)
    {
        if (GitArgumentValidation.IsLegalBranchName(branch, out string? refusalReason))
        {
            return;
        }

        string printable = GitArgumentValidation.Printable(branch);
        logger.LogWarning(
            "Task {TaskId}: refusing to run git against {Role} '{Branch}' — {Reason}",
            taskId, role, printable, refusalReason);
        throw new WorktreeException(
            $"'{printable}' is not a legal branch name for {role}: {refusalReason}");
    }

    private Task RunGitAsync(string repositoryPath, string arguments, CancellationToken cancellationToken) =>
        RunGitAsync(repositoryPath, arguments, endGitOnCancel: false, cancellationToken);

    /// <param name="endGitOnCancel">
    /// Whether a cancellation ends the git process rather than abandoning it. Only the review
    /// checkout's cut steps ask for it: they write a throwaway directory nothing else reads, and the
    /// cleanup that follows a cancellation must not race them. Every other call keeps the old
    /// behaviour, because a killed git skips its own lock cleanup and would leave an
    /// <c>index.lock</c> or a ref lock behind in a repository or worktree that outlives the call.
    /// </param>
    private async Task RunGitAsync(
        string repositoryPath, string arguments, bool endGitOnCancel, CancellationToken cancellationToken)
    {
        (int exitCode, _, string standardError) = await TryRunGitAsync(
            repositoryPath, arguments, endGitOnCancel, cancellationToken);
        if (exitCode != 0)
        {
            throw new WorktreeException($"git {arguments} failed in {repositoryPath}: {standardError.Trim()}");
        }
    }

    private static Task<(int ExitCode, string StandardOutput, string StandardError)> TryRunGitAsync(
        string repositoryPath, string arguments, CancellationToken cancellationToken) =>
        TryRunGitAsync(repositoryPath, arguments, endGitOnCancel: false, cancellationToken);

    private static Task<(int ExitCode, string StandardOutput, string StandardError)> TryRunGitAsync(
        string repositoryPath, string arguments, bool endGitOnCancel, CancellationToken cancellationToken) =>
        GitRemoteAuthentication.RunExplainingCredentialFailureAsync(
            "git", arguments, repositoryPath,
            remote => TryRunGitOnceAsync(repositoryPath, arguments, endGitOnCancel, remote, cancellationToken),
            result => (result.ExitCode, result.StandardError),
            (result, standardError) => (result.ExitCode, result.StandardOutput, standardError),
            cancellationToken);

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> TryRunGitOnceAsync(
        string repositoryPath, string arguments, bool endGitOnCancel, GitRemoteAuthorization? remote,
        CancellationToken cancellationToken)
    {
        using Process process = new();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = "git",
            Arguments = $"-C \"{repositoryPath}\" {arguments}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        NonInteractiveGit.Apply(process.StartInfo);
        if (remote is not null)
        {
            GitRemoteAuthentication.Apply(process.StartInfo, remote);
        }

        GitForWindowsLauncher.Shared.Apply(process.StartInfo);
        process.Start();

        try
        {
            Task<string> standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> standardError = process.StandardError.ReadToEndAsync(cancellationToken);
            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (endGitOnCancel)
            {
                // Abandoning the wait does not end git: it keeps writing, and a caller cleaning up after
                // the cancellation would race it. Ended, with its helpers (index-pack, upload-pack),
                // and waited on, so the caller's cleanup runs against a directory nothing is writing.
                await TerminateAsync(process);
                throw;
            }

            return (process.ExitCode, await standardOutput, await standardError);
        }
        finally
        {
            // Process.Dispose leaves a pipe open once its property has been read, and on .NET 11
            // nothing else ever closes it (see RedirectedPipes).
            RedirectedPipes.Close(process);
        }
    }

    private static async Task TerminateAsync(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            using CancellationTokenSource grace = new(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(grace.Token);
        }
        catch (Exception)
        {
            // The process exited on its own between the cancellation and the kill, or the system
            // refused; the cancellation already in flight is the exception worth propagating.
        }
    }
}
