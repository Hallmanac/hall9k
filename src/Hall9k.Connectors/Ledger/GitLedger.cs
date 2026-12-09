using System.Diagnostics;
using System.Text;
using Hall9k.Connectors.Processes;
using Hall9k.Domain.Infrastructure.Processes;
using Hall9k.Domain.Shared.Exceptions;
using Microsoft.Extensions.Logging;

namespace Hall9k.Connectors.Ledger;

/// <summary>
/// <see cref="ILedger"/> over the project's bare repository, by git plumbing alone. Every
/// operation fetches with an explicit, one-off refspec (never the project's own configured
/// <c>remote.origin.fetch</c>) and builds each commit through a private <c>GIT_INDEX_FILE</c> —
/// never a working tree, never touched by anything else running against the same bare repository.
/// </summary>
public sealed class GitLedger(ILogger<GitLedger> logger) : ILedger
{
    /// <summary>
    /// How many times a rejected push retries before <see cref="LedgerPushRejectedException"/>.
    /// Bounded rather than unbounded: two writers racing the same ref converge within a round or
    /// two in practice (each round costs one fetch and one push), so a push still losing after
    /// this many is fighting something a retry loop cannot fix on its own.
    /// </summary>
    private const int MaxPushAttempts = 5;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Test-only seam: when set, invoked once per retry attempt immediately before the push, so a
    /// test can land a second writer's real commit on the shared origin at a precise moment and
    /// force a genuine git-level rejection deterministically, rather than racing real processes
    /// and hoping the scheduler cooperates. Never set outside a test.
    /// </summary>
    internal Func<int, CancellationToken, Task>? BeforePushForTesting { get; set; }

    public async Task<LedgerFile> ReadAsync(
        string repositoryPath, string refName, string path, CancellationToken cancellationToken)
    {
        RequireRegistered(refName);
        (string? tip, bool fetchFailed) = await FetchAppendOnlyRefAsync(repositoryPath, refName, cancellationToken);
        LedgerFile file = await ReadAtTipAsync(repositoryPath, tip, path, cancellationToken);
        return fetchFailed ? file with { FetchFailed = true } : file;
    }

    public async Task<LedgerWriteOutcome> WriteAsync(LedgerWriteRequest request, CancellationToken cancellationToken)
    {
        RequireRegistered(request.RefName);
        RequireSigningKey(request.SigningKey);
        (string? tip, _) = await FetchAppendOnlyRefAsync(request.RepositoryPath, request.RefName, cancellationToken);

        string lastError = string.Empty;
        for (int attempt = 1; attempt <= MaxPushAttempts; attempt++)
        {
            LedgerFile current = await ReadAtTipAsync(request.RepositoryPath, tip, request.Path, cancellationToken);
            if (current.BlobId != request.ExpectedBlobId)
            {
                return LedgerWriteOutcome.Conflict(current);
            }

            // Checked against this same fresh tip, in this same retry attempt, right before the
            // commit that will be pushed is even built: a rival genesis write that already landed
            // under a different path this attempt's own fetch just picked up fails this check
            // before ever reaching the fast-forward push, closing the gap a separate, earlier
            // "is the prefix empty" call could never see (independent review finding).
            if (request.RequireEmptyPrefix is { } prefix
                && tip is not null
                && await HasAnyAtTipAsync(request.RepositoryPath, tip, prefix, cancellationToken))
            {
                return LedgerWriteOutcome.Conflict(current);
            }

            string commitId = await BuildCommitAsync(request, tip, cancellationToken);

            if (BeforePushForTesting is { } beforePush)
            {
                await beforePush(attempt, cancellationToken);
            }

            // Pushed by commit id, never by ref name: what lands on origin is exactly the commit
            // this attempt just built, regardless of what the local ref happens to point to at
            // this instant (a concurrent ReadAsync/WriteAsync's own forced fetch can move it at
            // any time). git still enforces the ordinary fast-forward check against origin's own
            // current tip for refName, so a real race is still caught and rejected exactly as
            // before — only the source of the push is no longer a shared mutable local ref.
            (int pushExit, _, string pushError) = await RunGitAsync(
                request.RepositoryPath,
                ["push", "origin", $"{commitId}:{request.RefName}"],
                environment: null,
                standardInput: null,
                cancellationToken);
            if (pushExit == 0)
            {
                // Only now, once origin genuinely holds this commit, is the local ref moved onto
                // it — unconditionally, since the push itself was the compare-and-swap against
                // origin's tip. Moving it any earlier is what let a lost race or a rejected push
                // leave the local ref pointing at a commit that never left this machine.
                await SetLocalRefAsync(request.RepositoryPath, request.RefName, commitId, cancellationToken);

                // And the verified tip moves right along with it: the fetch-side check alone
                // leaves this node's own writer blind to a rewind of the very commit it just
                // pushed, since it never re-fetches before building the next thing on top of what
                // it wrote (independent pre-PR review, cycle 2, both lenses, high).
                await AdvanceVerifiedRefAfterOwnWriteAsync(request.RepositoryPath, request.RefName, tip, commitId, cancellationToken);
                return LedgerWriteOutcome.Written(commitId);
            }

            lastError = pushError;
            logger.LogInformation(
                "Push to {RefName} was rejected on attempt {Attempt}/{MaxAttempts} ({Error}); re-fetching to retry",
                request.RefName, attempt, MaxPushAttempts, pushError.Trim());

            // The local ref was never moved by this attempt, so this fetch only ever advances it
            // toward origin's real tip — it cannot lose or corrupt anything this call itself owns.
            (tip, _) = await FetchAppendOnlyRefAsync(request.RepositoryPath, request.RefName, cancellationToken);
        }

        throw new LedgerPushRejectedException(request.RefName, MaxPushAttempts, lastError);
    }

    public async Task<LedgerWriteOutcome> WriteManyAsync(LedgerManyWriteRequest request, CancellationToken cancellationToken)
    {
        RequireRegistered(request.RefName);
        RequireSigningKey(request.SigningKey);
        (string? tip, _) = await FetchAppendOnlyRefAsync(request.RepositoryPath, request.RefName, cancellationToken);

        string lastError = string.Empty;
        for (int attempt = 1; attempt <= MaxPushAttempts; attempt++)
        {
            LedgerFile? conflicting = null;
            foreach (LedgerFileWrite file in request.Files)
            {
                LedgerFile current = await ReadAtTipAsync(request.RepositoryPath, tip, file.Path, cancellationToken);
                if (current.BlobId != file.ExpectedBlobId)
                {
                    conflicting = current;
                    break;
                }
            }

            if (conflicting is { } current2)
            {
                return LedgerWriteOutcome.Conflict(current2);
            }

            string commitId = await BuildManyCommitAsync(request, tip, cancellationToken);

            (int pushExit, _, string pushError) = await RunGitAsync(
                request.RepositoryPath,
                ["push", "origin", $"{commitId}:{request.RefName}"],
                environment: null,
                standardInput: null,
                cancellationToken);
            if (pushExit == 0)
            {
                await SetLocalRefAsync(request.RepositoryPath, request.RefName, commitId, cancellationToken);
                await AdvanceVerifiedRefAfterOwnWriteAsync(request.RepositoryPath, request.RefName, tip, commitId, cancellationToken);
                return LedgerWriteOutcome.Written(commitId);
            }

            lastError = pushError;
            logger.LogInformation(
                "Push to {RefName} was rejected on attempt {Attempt}/{MaxAttempts} ({Error}); re-fetching to retry",
                request.RefName, attempt, MaxPushAttempts, pushError.Trim());

            (tip, _) = await FetchAppendOnlyRefAsync(request.RepositoryPath, request.RefName, cancellationToken);
        }

        throw new LedgerPushRejectedException(request.RefName, MaxPushAttempts, lastError);
    }

    public async Task<LedgerWriteOutcome> DeleteAsync(LedgerDeleteRequest request, CancellationToken cancellationToken)
    {
        RequireRegistered(request.RefName);
        RequireSigningKey(request.SigningKey);
        (string? tip, _) = await FetchAppendOnlyRefAsync(request.RepositoryPath, request.RefName, cancellationToken);

        string lastError = string.Empty;
        for (int attempt = 1; attempt <= MaxPushAttempts; attempt++)
        {
            LedgerFile current = await ReadAtTipAsync(request.RepositoryPath, tip, request.Path, cancellationToken);
            if (current.BlobId != request.ExpectedBlobId)
            {
                return LedgerWriteOutcome.Conflict(current);
            }

            string commitId = await BuildDeleteCommitAsync(request, tip, cancellationToken);

            (int pushExit, _, string pushError) = await RunGitAsync(
                request.RepositoryPath,
                ["push", "origin", $"{commitId}:{request.RefName}"],
                environment: null,
                standardInput: null,
                cancellationToken);
            if (pushExit == 0)
            {
                await SetLocalRefAsync(request.RepositoryPath, request.RefName, commitId, cancellationToken);
                await AdvanceVerifiedRefAfterOwnWriteAsync(request.RepositoryPath, request.RefName, tip, commitId, cancellationToken);
                return LedgerWriteOutcome.Written(commitId);
            }

            lastError = pushError;
            logger.LogInformation(
                "Push to {RefName} was rejected on attempt {Attempt}/{MaxAttempts} ({Error}); re-fetching to retry",
                request.RefName, attempt, MaxPushAttempts, pushError.Trim());

            (tip, _) = await FetchAppendOnlyRefAsync(request.RepositoryPath, request.RefName, cancellationToken);
        }

        throw new LedgerPushRejectedException(request.RefName, MaxPushAttempts, lastError);
    }

    public async Task<bool> HasAnyAsync(string repositoryPath, string refName, string pathPrefix, CancellationToken cancellationToken)
    {
        RequireRegistered(refName);
        (string? tip, _) = await FetchAppendOnlyRefAsync(repositoryPath, refName, cancellationToken);
        return tip is not null && await HasAnyAtTipAsync(repositoryPath, tip, pathPrefix, cancellationToken);
    }

    /// <summary>Shared with <see cref="HasAnyAsync"/>'s own public "is this prefix ever
    /// touched" check, but taken here against a tip a caller already resolved — <see cref="WriteAsync"/>'s
    /// own <see cref="LedgerWriteRequest.RequireEmptyPrefix"/> check needs this evaluated against
    /// the exact tip its own retry attempt just fetched, not a second, independently fetched one.</summary>
    private async Task<bool> HasAnyAtTipAsync(string repositoryPath, string tip, string pathPrefix, CancellationToken cancellationToken)
    {
        (int exitCode, string output, string error) = await RunGitAsync(
            repositoryPath, ["ls-tree", "-r", "--name-only", tip, "--", pathPrefix], null, null, cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"git ls-tree -r {tip} -- {pathPrefix} failed in {repositoryPath}: {error.Trim()}");
        }

        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length > 0;
    }

    public async Task<IReadOnlyList<LedgerRef>> ListRefsAsync(string repositoryPath, string refPrefix, CancellationToken cancellationToken)
    {
        RequireRegistered(refPrefix);

        (int exitCode, string output, string error) = await RunGitAsync(
            repositoryPath, ["ls-remote", "origin", $"{refPrefix}*"], null, null, cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"git ls-remote origin {refPrefix}* failed in {repositoryPath}: {error.Trim()}");
        }

        List<LedgerRef> refs = [];
        foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Split('\t', 2);
            if (parts.Length == 2 && parts[1].Trim().StartsWith(refPrefix, StringComparison.Ordinal))
            {
                refs.Add(new LedgerRef(parts[1].Trim(), parts[0].Trim()));
            }
        }

        return refs;
    }

    public async Task<IReadOnlyList<LedgerEntry>> ReadAllAsync(
        string repositoryPath, string refName, string pathPrefix, CancellationToken cancellationToken)
    {
        RequireRegistered(refName);
        (string? tip, _) = await FetchAppendOnlyRefAsync(repositoryPath, refName, cancellationToken);
        if (tip is null)
        {
            return [];
        }

        (int exitCode, string output, string error) = await RunGitAsync(
            repositoryPath, ["ls-tree", "-r", "--name-only", tip, "--", pathPrefix], null, null, cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"git ls-tree -r {tip} -- {pathPrefix} failed in {repositoryPath}: {error.Trim()}");
        }

        List<LedgerEntry> entries = [];
        foreach (string path in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            LedgerFile file = await ReadAtTipAsync(repositoryPath, tip, path, cancellationToken);
            if (file.Exists)
            {
                entries.Add(new LedgerEntry(path, file.Content ?? string.Empty, file.BlobId!));
            }
        }

        return entries;
    }

    private static void RequireRegistered(string refName)
    {
        if (!LedgerRefRegistry.IsRegistered(refName))
        {
            throw new ArgumentException(
                $"{refName} is not registered in {nameof(LedgerRefRegistry)} — every ref a caller "
                + "uses must be registered there first, so an ordinary fetch never brings it down "
                + "and nothing else ever touches it.",
                nameof(refName));
        }
    }

    /// <summary>
    /// Signing is mandatory, not merely supported: every node has its own key by the time it can
    /// reach a ledger write at all (idea 202383dc, A2a), so a caller with none is refused here
    /// rather than landing an unsigned commit nothing downstream can attribute to a node.
    /// </summary>
    private static void RequireSigningKey(LedgerSigningKey? signingKey)
    {
        if (signingKey is null)
        {
            throw new DomainValidationException(
                "A ledger write needs the writing node's own signing key — signing is mandatory for "
                + "every ledger commit, not optional. Pass a LedgerSigningKey for this node: "
                + "h9k project join generates and registers one.");
        }
    }

    /// <summary>
    /// The one place <see cref="GitLedger"/> fetches an append-only ref, through
    /// <see cref="LedgerAppendOnlyRefFetcher"/> — a private staging name, checked against the last
    /// verified tip before either the live or the verified ref ever moves (idea 6be68ee2, trust
    /// finding 8), rather than the plain <c>+refName:refName</c> fetch every method here used to run
    /// directly against the shared local ref. A genuine fetch failure (never the expected "nothing
    /// to bring down yet") is caught here and reported through <see cref="LedgerFile.FetchFailed"/>
    /// exactly as before (idea 202383dc, A3b): a claim's own existence guard has to tell "confirmed
    /// nothing here" apart from "could not confirm either way", which a bare
    /// <see cref="LedgerFile.Absent"/> cannot. A refusal (a rewind, a side merge, or a confirmed-gone
    /// remote ref this node still holds a verified tip for) never throws either — the returned tip is
    /// simply the verified one, which every caller here already builds reads and writes on without
    /// having to know a refusal happened at all; <c>MessageSweepEngine</c> is what actually surfaces
    /// it, by running this identical check against every append-only exact ref once a tick.
    /// </summary>
    private async Task<(string? Tip, bool FetchFailed)> FetchAppendOnlyRefAsync(
        string repositoryPath, string refName, CancellationToken cancellationToken)
    {
        try
        {
            LedgerAppendOnlyFetchResult result = await LedgerAppendOnlyRefFetcher.FetchAsync(
                GitProcessRunner, repositoryPath, refName, cancellationToken);
            if (result.WasRefused)
            {
                logger.LogWarning(
                    "Fetch of {RefName} from origin in {Repository} was refused: {Reason}",
                    refName, repositoryPath, result.RefusalReason);
            }

            return (result.Tip, false);
        }
        catch (LedgerFetchFailedException exception)
        {
            logger.LogWarning(
                "Fetch of {RefName} from origin in {Repository} failed ({Error}) — proceeding "
                + "with whatever this node last had locally for that ref",
                refName, repositoryPath, exception.GitError.Trim());
            return (await ResolveTipAsync(repositoryPath, refName, cancellationToken), true);
        }
    }

    /// <summary>
    /// Advances the verified tip to a commit this node's own write just landed on origin,
    /// compare-and-swapped from the tip that write was built on — the one move the fetch-side
    /// check alone can never make on this node's own behalf, since the node that just wrote a
    /// commit is the one node that never re-fetches before building the next thing on top of it.
    /// Without this, a rewind of this node's own last write reads back as an ordinary no-change
    /// fetch the next time anything on this node touches the ref (independent pre-PR review,
    /// cycle 2, both lenses, high). Skipped entirely for a registered but non-append-only ref
    /// (<see cref="LedgerRefRegistry.MessagesPrefix"/>): that ref shape has no verified tip to
    /// advance at all — <see cref="LedgerAppendOnlyRefFetcher"/> refuses outright to be asked.
    /// </summary>
    private static async Task AdvanceVerifiedRefAfterOwnWriteAsync(
        string repositoryPath, string refName, string? previousTip, string newCommit, CancellationToken cancellationToken)
    {
        if (LedgerRefRegistry.TryGetEntry(refName) is { AppendOnly: true })
        {
            await LedgerAppendOnlyRefFetcher.AdvanceVerifiedRefAfterOwnWriteAsync(
                GitProcessRunner, repositoryPath, refName, previousTip, newCommit, cancellationToken);
        }
    }

    /// <summary>Adapts <see cref="RunGitAsync"/>'s own environment/stdin-capable signature down to
    /// the plain <see cref="ProcessRunner"/> shape <see cref="LedgerAppendOnlyRefFetcher"/> takes —
    /// every call that class makes on this repository's behalf is a bare fetch, rev-parse, rev-list,
    /// show-ref, for-each-ref, or update-ref, none of which ever need either.</summary>
    private static readonly ProcessRunner GitProcessRunner = async (_, arguments, workingDirectory, cancellationToken) =>
    {
        (int exitCode, string standardOutput, string standardError) =
            await RunGitAsync(workingDirectory, arguments, environment: null, standardInput: null, cancellationToken);
        return new ProcessResult(exitCode, standardOutput, standardError);
    };

    private static async Task<string?> ResolveTipAsync(
        string repositoryPath, string refName, CancellationToken cancellationToken)
    {
        (int exitCode, string output, _) = await RunGitAsync(
            repositoryPath, ["rev-parse", "--verify", "--quiet", $"{refName}^{{commit}}"], null, null, cancellationToken);
        return exitCode == 0 ? output.Trim() : null;
    }

    private static async Task<LedgerFile> ReadAtTipAsync(
        string repositoryPath, string? tip, string path, CancellationToken cancellationToken)
    {
        if (tip is null)
        {
            return LedgerFile.Absent;
        }

        (int blobExit, string blobOutput, _) = await RunGitAsync(
            repositoryPath, ["rev-parse", "--verify", "--quiet", $"{tip}:{path}"], null, null, cancellationToken);
        if (blobExit != 0)
        {
            return LedgerFile.Absent;
        }

        string blobId = blobOutput.Trim();
        (int catExit, string content, string catError) = await RunGitAsync(
            repositoryPath, ["cat-file", "-p", blobId], null, null, cancellationToken);
        if (catExit != 0)
        {
            throw new InvalidOperationException($"git cat-file -p {blobId} failed in {repositoryPath}: {catError.Trim()}");
        }

        return new LedgerFile(content, blobId);
    }

    /// <summary>
    /// Mirrors <see cref="BuildCommitAsync"/> for <see cref="WriteManyAsync"/>: the new tree carries
    /// every one of <see cref="LedgerManyWriteRequest.Files"/> rather than a single path, built by
    /// <see cref="BuildTreeAsync"/>'s own multi-file overload; everything else (parent, signing,
    /// config isolation) is identical.
    /// </summary>
    private static async Task<string> BuildManyCommitAsync(
        LedgerManyWriteRequest request, string? parentTip, CancellationToken cancellationToken)
    {
        string treeId = await BuildTreeAsync(
            request.RepositoryPath, [.. request.Files.Select(file => (file.Path, file.Content))], parentTip, cancellationToken);

        List<string> arguments =
        [
            "-c", $"user.name={request.Committer.Name}",
            "-c", $"user.email={request.Committer.Email}",
        ];
        if (request.SigningKey is { } signingKey)
        {
            arguments.Add("-c");
            arguments.Add("gpg.format=ssh");
            arguments.Add("-c");
            arguments.Add($"user.signingkey={signingKey.PrivateKeyPath}");
        }

        arguments.Add("commit-tree");
        arguments.Add(treeId);
        if (parentTip is not null)
        {
            arguments.Add("-p");
            arguments.Add(parentTip);
        }

        if (request.SigningKey is not null)
        {
            arguments.Add("-S");
        }

        arguments.Add("-m");
        arguments.Add(LedgerCommitPathTrailer.Compose(request.CommitMessage, request.Files.Select(file => file.Path)));

        (int exitCode, string output, string error) = await RunGitAsync(
            request.RepositoryPath, arguments, null, null, cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"git commit-tree failed in {request.RepositoryPath}: {error.Trim()}");
        }

        return output.Trim();
    }

    /// <summary>
    /// Builds the new tree (<see cref="BuildTreeAsync"/>) and commits it as a child of
    /// <paramref name="parentTip"/> (or a root commit when the ref does not exist yet), signed
    /// per invocation when <see cref="LedgerWriteRequest.SigningKey"/> is present. Every config
    /// override — identity, signing format, signing key — is passed as its own <c>-c</c> on this
    /// one command line rather than written anywhere, so it never touches this repository's or
    /// this machine's git config and never outlives this single process.
    /// </summary>
    private static async Task<string> BuildCommitAsync(
        LedgerWriteRequest request, string? parentTip, CancellationToken cancellationToken)
    {
        string treeId = await BuildTreeAsync(request.RepositoryPath, [(request.Path, request.Content)], parentTip, cancellationToken);

        List<string> arguments =
        [
            "-c", $"user.name={request.Committer.Name}",
            "-c", $"user.email={request.Committer.Email}",
        ];
        if (request.SigningKey is { } signingKey)
        {
            arguments.Add("-c");
            arguments.Add("gpg.format=ssh");
            arguments.Add("-c");
            arguments.Add($"user.signingkey={signingKey.PrivateKeyPath}");
        }

        arguments.Add("commit-tree");
        arguments.Add(treeId);
        if (parentTip is not null)
        {
            arguments.Add("-p");
            arguments.Add(parentTip);
        }

        if (request.SigningKey is not null)
        {
            arguments.Add("-S");
        }

        arguments.Add("-m");
        arguments.Add(LedgerCommitPathTrailer.Compose(request.CommitMessage, [request.Path]));

        (int exitCode, string output, string error) = await RunGitAsync(
            request.RepositoryPath, arguments, null, null, cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"git commit-tree failed in {request.RepositoryPath}: {error.Trim()}");
        }

        return output.Trim();
    }

    /// <summary>
    /// The new tree, built through a private index this call owns start to finish — never the
    /// repository's own (a bare repository has none) and never shared with any other concurrent
    /// call, so two writers building trees for the same ref at once never see each other's
    /// half-built state. <paramref name="parentTip"/>'s own tree is loaded first when it exists, so
    /// every path other than <paramref name="files"/>' own survives into the new tree unchanged —
    /// what lets two writers on two different paths both land without either clobbering the other.
    /// A single-file write (<see cref="WriteAsync"/>) and a multi-file one
    /// (<see cref="WriteManyAsync"/>) share this one builder: every file in <paramref name="files"/>
    /// is staged into the same private index before <c>write-tree</c> runs once, so a multi-file
    /// caller gets exactly one tree — and, once <see cref="BuildManyCommitAsync"/> commits it, one
    /// commit — for every path it named, not one tree per path.
    /// </summary>
    private static async Task<string> BuildTreeAsync(
        string repositoryPath, IReadOnlyList<(string Path, string Content)> files, string? parentTip,
        CancellationToken cancellationToken)
    {
        string tempIndex = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"h9k-ledger-index-{Guid.NewGuid():N}");
        Dictionary<string, string> indexEnvironment = new() { ["GIT_INDEX_FILE"] = tempIndex };
        try
        {
            if (parentTip is not null)
            {
                (int readExit, _, string readError) = await RunGitAsync(
                    repositoryPath, ["read-tree", parentTip], indexEnvironment, null, cancellationToken);
                if (readExit != 0)
                {
                    throw new InvalidOperationException($"git read-tree {parentTip} failed in {repositoryPath}: {readError.Trim()}");
                }
            }

            foreach ((string path, string content) in files)
            {
                (int hashExit, string blobOutput, string hashError) = await RunGitAsync(
                    repositoryPath, ["hash-object", "-w", "--stdin"], null, content, cancellationToken);
                if (hashExit != 0)
                {
                    throw new InvalidOperationException($"git hash-object failed in {repositoryPath}: {hashError.Trim()}");
                }

                string blobId = blobOutput.Trim();
                (int addExit, _, string addError) = await RunGitAsync(
                    repositoryPath,
                    ["update-index", "--add", "--cacheinfo", $"100644,{blobId},{path}"],
                    indexEnvironment, null, cancellationToken);
                if (addExit != 0)
                {
                    throw new InvalidOperationException($"git update-index failed in {repositoryPath}: {addError.Trim()}");
                }
            }

            (int writeExit, string treeOutput, string writeError) = await RunGitAsync(
                repositoryPath, ["write-tree"], indexEnvironment, null, cancellationToken);
            if (writeExit != 0)
            {
                throw new InvalidOperationException($"git write-tree failed in {repositoryPath}: {writeError.Trim()}");
            }

            return treeOutput.Trim();
        }
        finally
        {
            try
            {
                File.Delete(tempIndex);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of a temp file; nothing downstream reads it again. Caught
                // narrowly (not bare Exception) so this finally block can never turn a successful
                // BuildTreeAsync into a failure over cleanup alone, while still letting a genuine
                // defect elsewhere in this method surface.
            }
        }
    }

    /// <summary>
    /// Mirrors <see cref="BuildCommitAsync"/> for a deletion: the new tree drops
    /// <see cref="LedgerDeleteRequest.Path"/> instead of adding one, everything else (parent,
    /// signing, config isolation) identical.
    /// </summary>
    private static async Task<string> BuildDeleteCommitAsync(
        LedgerDeleteRequest request, string? parentTip, CancellationToken cancellationToken)
    {
        string treeId = await BuildDeleteTreeAsync(request.RepositoryPath, request.Path, parentTip, cancellationToken);

        List<string> arguments =
        [
            "-c", $"user.name={request.Committer.Name}",
            "-c", $"user.email={request.Committer.Email}",
        ];
        if (request.SigningKey is { } signingKey)
        {
            arguments.Add("-c");
            arguments.Add("gpg.format=ssh");
            arguments.Add("-c");
            arguments.Add($"user.signingkey={signingKey.PrivateKeyPath}");
        }

        arguments.Add("commit-tree");
        arguments.Add(treeId);
        if (parentTip is not null)
        {
            arguments.Add("-p");
            arguments.Add(parentTip);
        }

        if (request.SigningKey is not null)
        {
            arguments.Add("-S");
        }

        arguments.Add("-m");
        arguments.Add(LedgerCommitPathTrailer.Compose(request.CommitMessage, [request.Path]));

        (int exitCode, string output, string error) = await RunGitAsync(
            request.RepositoryPath, arguments, null, null, cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"git commit-tree failed in {request.RepositoryPath}: {error.Trim()}");
        }

        return output.Trim();
    }

    /// <summary>
    /// Mirrors <see cref="BuildTreeAsync"/> for a deletion: rebuilds the index directly from
    /// <paramref name="parentTip"/>'s own flat tree listing (<c>git ls-tree -r</c>), omitting
    /// <paramref name="path"/>, via <c>update-index --index-info</c> — never
    /// <c>read-tree</c> plus <c>update-index --force-remove</c>, which git refuses outright in a
    /// bare repository ("this operation must be run in a work tree") even though nothing about it
    /// touches a working tree's own files: <c>--force-remove</c> still insists on one to stat
    /// against, where <c>--index-info</c> takes the mode and blob id it is given and never looks
    /// at disk at all. A no-op tree (identical to the parent's) when the path was already absent
    /// there, which <see cref="DeleteAsync"/>'s own optimistic-concurrency read already made sure
    /// matches the caller's expectation.
    /// </summary>
    private static async Task<string> BuildDeleteTreeAsync(
        string repositoryPath, string path, string? parentTip, CancellationToken cancellationToken)
    {
        string tempIndex = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"h9k-ledger-index-{Guid.NewGuid():N}");
        Dictionary<string, string> indexEnvironment = new() { ["GIT_INDEX_FILE"] = tempIndex };
        try
        {
            if (parentTip is not null)
            {
                (int lsExit, string lsOutput, string lsError) = await RunGitAsync(
                    repositoryPath, ["ls-tree", "-r", parentTip], null, null, cancellationToken);
                if (lsExit != 0)
                {
                    throw new InvalidOperationException($"git ls-tree -r {parentTip} failed in {repositoryPath}: {lsError.Trim()}");
                }

                StringBuilder indexInfo = new();
                foreach (string line in lsOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    // "<mode> <type> <sha>\t<path>" — reformatted as "<mode> <sha> 0\t<path>",
                    // the shape --index-info reads on stdin.
                    int tab = line.IndexOf('\t');
                    string entryPath = line[(tab + 1)..];
                    if (entryPath == path)
                    {
                        continue;
                    }

                    string[] metadata = line[..tab].Split(' ', 3);
                    indexInfo.Append(metadata[0]).Append(' ').Append(metadata[2]).Append(" 0\t").Append(entryPath).Append('\n');
                }

                (int indexExit, _, string indexError) = await RunGitAsync(
                    repositoryPath, ["update-index", "--index-info"], indexEnvironment, indexInfo.ToString(), cancellationToken);
                if (indexExit != 0)
                {
                    throw new InvalidOperationException($"git update-index --index-info failed in {repositoryPath}: {indexError.Trim()}");
                }
            }

            (int writeExit, string treeOutput, string writeError) = await RunGitAsync(
                repositoryPath, ["write-tree"], indexEnvironment, null, cancellationToken);
            if (writeExit != 0)
            {
                throw new InvalidOperationException($"git write-tree failed in {repositoryPath}: {writeError.Trim()}");
            }

            return treeOutput.Trim();
        }
        finally
        {
            try
            {
                File.Delete(tempIndex);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of a temp file; nothing downstream reads it again.
            }
        }
    }

    /// <summary>
    /// Points the local ref at a commit <see cref="WriteAsync"/> just confirmed origin holds.
    /// Unconditional — no old-value compare-and-swap — because the push that ran immediately
    /// before this call already was the compare-and-swap, against origin's own current tip; by
    /// the time this runs there is nothing left locally worth comparing against, only a local
    /// cache pointer to bring into line with what origin now has.
    /// </summary>
    private static async Task SetLocalRefAsync(
        string repositoryPath, string refName, string newCommit, CancellationToken cancellationToken)
    {
        (int exitCode, _, string error) = await RunGitAsync(
            repositoryPath, ["update-ref", refName, newCommit], null, null, cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"git update-ref {refName} failed in {repositoryPath}: {error.Trim()}");
        }
    }

    private static Task<(int ExitCode, string StandardOutput, string StandardError)> RunGitAsync(
        string repositoryPath,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment,
        string? standardInput,
        CancellationToken cancellationToken) =>
        GitRemoteAuthentication.RunExplainingCredentialFailureAsync(
            "git", arguments, repositoryPath,
            remote => RunGitOnceAsync(repositoryPath, arguments, environment, standardInput, remote, cancellationToken),
            result => (result.ExitCode, result.StandardError),
            (result, standardError) => (result.ExitCode, result.StandardOutput, standardError),
            cancellationToken);

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunGitOnceAsync(
        string repositoryPath,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment,
        string? standardInput,
        GitRemoteAuthorization? remote,
        CancellationToken cancellationToken)
    {
        using Process process = new();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = "git",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
            StandardInputEncoding = standardInput is not null ? Utf8NoBom : null,
            UseShellExecute = false,
        };
        process.StartInfo.ArgumentList.Add("-C");
        process.StartInfo.ArgumentList.Add(repositoryPath);
        foreach (string argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        NonInteractiveGit.Apply(process.StartInfo);
        if (environment is not null)
        {
            foreach ((string key, string value) in environment)
            {
                process.StartInfo.Environment[key] = value;
            }
        }

        if (remote is not null)
        {
            GitRemoteAuthentication.Apply(process.StartInfo, remote);
        }

        GitForWindowsLauncher.Shared.Apply(process.StartInfo);
        process.Start();
        if (standardInput is not null)
        {
            await process.StandardInput.WriteAsync(standardInput);
            process.StandardInput.Close();
        }

        try
        {
            Task<string> standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> standardError = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);

            return (process.ExitCode, await standardOutput, await standardError);
        }
        catch
        {
            // Cancelling the wait above only stops Hall9k waiting: git is a real operating-system
            // process and keeps running past it, so a cancelled fetch or push could otherwise still
            // land on origin or hold a repository lock after this method has already returned to a
            // caller that believes it was cancelled. Ended here, the same way ExternalProcess's own
            // runner ends a tool it stopped waiting on, before the exception — cancellation or any
            // other failure — is let through.
            await TerminateAsync(process);
            throw;
        }
        finally
        {
            // Process.Dispose leaves a pipe open once its property has been read, and on .NET 11
            // nothing else ever closes it (see RedirectedPipes). A pipe whose property was never
            // read, as when the write to standard input above threw, is still closed by Dispose.
            RedirectedPipes.Close(process);
        }
    }

    private static async Task TerminateAsync(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            using CancellationTokenSource grace = new(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(grace.Token);
        }
        catch (Exception)
        {
            // Nothing here is recoverable and nothing here is the caller's problem.
        }
    }
}
