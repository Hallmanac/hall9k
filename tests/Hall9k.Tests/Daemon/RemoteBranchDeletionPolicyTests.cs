using FluentAssertions;
using Hall9k.Connectors.Processes;
using Hall9k.Connectors.Worktrees;
using Hall9k.Daemon.Closeout;
using Hall9k.Tests.Fakes;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Hall9k.Tests.Daemon;

/// <summary>
/// Whether a merged branch may be deleted from origin, read through the real gh inspector over a fake
/// process runner, so the arguments handed to gh are part of what is asserted. The two cleanup sites
/// that act on the answer are covered by <c>CloseoutEngineTests</c> and <c>RunLauncherTests</c>.
/// </summary>
public sealed class RemoteBranchDeletionPolicyTests
{
    private const string Branch = "task/7228d4c7-merged-parent";

    private readonly ListLogger<CloseoutEngine> _logger = new();
    private readonly List<IReadOnlyList<string>> _lists = [];

    [Fact]
    public async Task The_branch_reaches_gh_as_one_argument_and_an_empty_list_allows_the_deletion()
    {
        RemoteBranchDeletionOwner owner = await PolicyListing("[]").OwnerForBranchAsync("/repo", Branch, default);

        owner.Should().Be(RemoteBranchDeletionOwner.Daemon);
        _lists.Should().ContainSingle().Which.Should().Equal(
            "pr", "list", "--repo", "github.com/x/y", "--base", Branch, "--state", "open", "--limit", "100",
            "--json", "number,url");
        Warnings().Should().BeEmpty();
    }

    /// <summary>
    /// gh's own default can be <c>upstream</c>, so the fake answers with a child only when asked about
    /// origin's repository: a read of any other one would come back empty and allow the deletion.
    /// </summary>
    [Theory]
    [InlineData("https://github.com/me/fork.git\n", "github.com/me/fork")]
    [InlineData("git@github.com:me/fork.git\n", "github.com/me/fork")]
    [InlineData("https://token@github.example.com/me/fork\n", "github.example.com/me/fork")]
    public async Task The_list_is_read_from_the_repository_origin_pushes_to(string pushUrl, string repository)
    {
        RemoteBranchDeletionPolicy policy = Policy(
            new ProcessResult(0, pushUrl, string.Empty),
            arguments => new ProcessResult(
                0,
                arguments.SkipWhile(argument => argument != "--repo").Skip(1).FirstOrDefault() == repository
                    ? """[{"number":12,"url":"https://github.com/me/fork/pull/12"}]"""
                    : "[]",
                string.Empty));

        RemoteBranchDeletionOwner owner = await policy.OwnerForBranchAsync("/repo", Branch, default);

        owner.Should().Be(RemoteBranchDeletionOwner.WithheldForOpenPullRequest);
    }

    [Theory]
    [InlineData(2, "")]
    [InlineData(0, "")]
    [InlineData(0, "/srv/git/x/y.git\n")]
    [InlineData(0, "https://s3cret@github.com/y.git\n")]
    [InlineData(0, "https://s3cret@github.com/x/y.git\nhttps://github.com/me/fork.git\n")]
    public async Task An_origin_that_names_no_single_repository_withholds_the_deletion(int exitCode, string pushUrls)
    {
        RemoteBranchDeletionPolicy policy = Policy(
            new ProcessResult(exitCode, pushUrls, string.Empty), _ => new ProcessResult(0, "[]", string.Empty));

        RemoteBranchDeletionOwner owner = await policy.OwnerForBranchAsync("/repo", Branch, default);

        owner.Should().Be(RemoteBranchDeletionOwner.WithheldForUnreadPullRequests);
        _lists.Should().BeEmpty();
        Warnings().Should().ContainSingle().Which.Should().Contain("could not be read").And.NotContain("s3cret");
    }

    [Fact]
    public async Task An_open_pull_request_on_the_branch_withholds_the_deletion_and_one_warning_names_it()
    {
        RemoteBranchDeletionOwner owner = await PolicyListing(
                """[{"number":12,"url":"https://github.com/x/y/pull/12"},{"number":13,"url":"https://github.com/x/y/pull/13"}]""")
            .OwnerForBranchAsync("/repo", Branch, default);

        owner.Should().Be(RemoteBranchDeletionOwner.WithheldForOpenPullRequest);
        Warnings().Should().ContainSingle().Which.Should().ContainAll(
            Branch, "#12 https://github.com/x/y/pull/12", "#13 https://github.com/x/y/pull/13", "safe to delete by hand");
    }

    /// <summary>An answer that cannot be parsed is as unread as a call that failed: neither is an empty list.</summary>
    [Theory]
    [InlineData(1, "")]
    [InlineData(0, "")]
    [InlineData(0, """{"message":"Not Found"}""")]
    [InlineData(0, """[{"url":"https://github.com/x/y/pull/12"}]""")]
    public async Task A_list_that_could_not_be_read_withholds_the_deletion(int exitCode, string output)
    {
        RemoteBranchDeletionOwner owner =
            await PolicyListing(output, exitCode).OwnerForBranchAsync("/repo", Branch, default);

        owner.Should().Be(RemoteBranchDeletionOwner.WithheldForUnreadPullRequests);
        Warnings().Should().ContainSingle().Which.Should().ContainAll(Branch, "could not be read", "safe to delete by hand");
    }

    [Theory]
    [InlineData("--web")]
    [InlineData("task/one two")]
    public async Task A_name_that_is_not_a_legal_branch_never_reaches_the_provider(string branch)
    {
        RemoteBranchDeletionOwner owner = await PolicyListing("[]").OwnerForBranchAsync("/repo", branch, default);

        owner.Should().Be(RemoteBranchDeletionOwner.WithheldForUnreadPullRequests);
        _lists.Should().BeEmpty();
    }

    /// <summary>
    /// The setting is cached for a sweep; the list is not, since a child can be opened at any moment,
    /// including while the cleanup waits for the repository lock with an answer that allowed the deletion.
    /// </summary>
    [Fact]
    public async Task A_pull_request_opened_after_the_first_read_is_seen_when_the_cleanup_reads_again()
    {
        RemoteBranchDeletionPolicy policy = Policy(
            new ProcessResult(0, "https://github.com/x/y.git\n", string.Empty),
            _ => new ProcessResult(
                0,
                _lists.Count == 1 ? "[]" : """[{"number":12,"url":"https://github.com/x/y/pull/12"}]""",
                string.Empty));

        Func<CancellationToken, Task<RemoteBranchDeletionOwner>> read =
            await policy.ReadForCleanupAsync("/repo", Branch, default);
        _lists.Should().ContainSingle("the caller reads before the cleanup call");
        RemoteBranchDeletionOwner owner = await read(default);

        owner.Should().Be(RemoteBranchDeletionOwner.WithheldForOpenPullRequest);
        _lists.Should().HaveCount(2);
        Warnings().Should().ContainSingle();
    }

    private IEnumerable<string> Warnings() =>
        _logger.Entries.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message);

    /// <summary>A repository that leaves the deletion to this platform and answers the list read as given.</summary>
    private RemoteBranchDeletionPolicy PolicyListing(string output, int exitCode = 0) =>
        Policy(
            new ProcessResult(0, "https://github.com/x/y.git\n", string.Empty),
            _ => new ProcessResult(exitCode, output, exitCode == 0 ? string.Empty : "HTTP 502"));

    private RemoteBranchDeletionPolicy Policy(
        ProcessResult originPushUrls, Func<IReadOnlyList<string>, ProcessResult> list) =>
        new(new GitHubPullRequestInspector((fileName, arguments, _, _) =>
        {
            if (fileName == "git")
            {
                arguments.Should().Equal("remote", "get-url", "--push", "--all", "origin");
                return Task.FromResult(originPushUrls);
            }

            if (arguments[0] == "api")
            {
                return Task.FromResult(new ProcessResult(0, "false\n", string.Empty));
            }

            _lists.Add([.. arguments]);
            return Task.FromResult(list(arguments));
        }), _logger);
}
