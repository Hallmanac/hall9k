using FluentAssertions;
using Hall9k.Connectors.Processes;
using Hall9k.Daemon.Closeout;
using Xunit;

namespace Hall9k.Tests.Daemon;

/// <summary>
/// The arguments the pre-approved merge hands gh, asserted at the process-runner seam: a rebase
/// project's merge is exactly the call it always was, and a semi-linear project's merge commit and a
/// squash project's squashed commit are pinned to the inspected head with a crafted subject and a
/// body that never rides the command line.
/// </summary>
public sealed class GitHubPullRequestInspectorMergeTests
{
    private const string PullRequestUrl = "https://github.com/acme/widgets/pull/42";

    private sealed class RecordingGh
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        /// <summary>The body file's contents at the moment the merge was called, before it is deleted.</summary>
        public string? BodyFileContents { get; private set; }

        public string ViewJson { get; set; } = """{"title":"Add widgets","body":"Body"}""";

        public ProcessResult? ViewFailure { get; set; }

        public string BehindBy { get; set; } = "0\n";

        public Task<ProcessResult> RunAsync(
            string fileName, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken cancellationToken)
        {
            Calls.Add([.. arguments]);
            int bodyFileIndex = arguments.ToList().IndexOf("--body-file");
            if (bodyFileIndex >= 0)
            {
                BodyFileContents = File.ReadAllText(arguments[bodyFileIndex + 1]);
            }

            ProcessResult result = arguments switch
            {
                ["pr", "view", ..] => ViewFailure ?? new ProcessResult(0, ViewJson, string.Empty),
                ["api", ..] => new ProcessResult(0, BehindBy, string.Empty),
                _ => new ProcessResult(0, string.Empty, string.Empty),
            };
            return Task.FromResult(result);
        }
    }

    [Fact]
    public async Task A_rebase_merge_runs_exactly_the_rebase_call_and_nothing_else()
    {
        RecordingGh gh = new();
        GitHubPullRequestInspector inspector = new(gh.RunAsync);

        await inspector.MergeAsync("/repo", PullRequestUrl, 42, "cafe123", CancellationToken.None);

        gh.Calls.Should().ContainSingle()
            .Which.Should().Equal("pr", "merge", "42", "--rebase", "--match-head-commit", "cafe123");
    }

    [Fact]
    public async Task A_semi_linear_merge_is_a_merge_commit_pinned_to_the_head_with_the_title_and_number_as_its_subject()
    {
        RecordingGh gh = new()
        {
            ViewJson = """{"title":"Add widgets","body":"Why it matters.\n\n![diagram](https://img.example/a.png)\n\n<img width=\"300\" src=\"https://img.example/b.png\" />"}""",
        };
        GitHubPullRequestInspector inspector = new(gh.RunAsync);

        await inspector.MergeWithMergeCommitAsync("/repo", PullRequestUrl, 42, "cafe123", CancellationToken.None);

        gh.Calls.Should().HaveCount(2);
        gh.Calls[0].Should().Equal("pr", "view", "42", "--json", "title,body");
        IReadOnlyList<string> merge = gh.Calls[1];
        merge.Take(8).Should().Equal(
            "pr", "merge", "42", "--merge", "--match-head-commit", "cafe123", "--subject", "Add widgets (#42)");
        merge[8].Should().Be("--body-file");
        merge.Should().HaveCount(10, "the description travels in a file, never as an argument");
        gh.BodyFileContents.Should().Be(
            "Why it matters.\n\n[diagram](https://img.example/a.png)\n\nhttps://img.example/b.png");
        File.Exists(merge[9]).Should().BeFalse("the temporary body file is removed once the merge returns");
    }

    [Fact]
    public async Task A_semi_linear_merge_with_an_empty_description_merges_with_an_empty_body()
    {
        RecordingGh gh = new() { ViewJson = """{"title":"Add widgets","body":""}""" };
        GitHubPullRequestInspector inspector = new(gh.RunAsync);

        await inspector.MergeWithMergeCommitAsync("/repo", PullRequestUrl, 42, "cafe123", CancellationToken.None);

        gh.Calls[1].Should().Contain("Add widgets (#42)");
        gh.BodyFileContents.Should().BeEmpty();
    }

    [Fact]
    public async Task A_semi_linear_merge_whose_title_read_fails_sends_no_merge()
    {
        RecordingGh gh = new() { ViewFailure = new ProcessResult(1, string.Empty, "HTTP 502") };
        GitHubPullRequestInspector inspector = new(gh.RunAsync);

        Func<Task> merge = () =>
            inspector.MergeWithMergeCommitAsync("/repo", PullRequestUrl, 42, "cafe123", CancellationToken.None);

        await merge.Should().ThrowAsync<InvalidOperationException>().WithMessage("*HTTP 502*");
        gh.Calls.Should().ContainSingle("nothing is merged once the title and description cannot be read");
    }

    [Fact]
    public async Task A_semi_linear_merge_is_never_sent_without_a_head_to_match()
    {
        RecordingGh gh = new();
        GitHubPullRequestInspector inspector = new(gh.RunAsync);

        Func<Task> merge = () =>
            inspector.MergeWithMergeCommitAsync("/repo", PullRequestUrl, 42, "", CancellationToken.None);

        await merge.Should().ThrowAsync<InvalidOperationException>().WithMessage("*--match-head-commit*");
        gh.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_squash_merge_is_pinned_to_the_head_with_the_semi_linear_subject_and_body()
    {
        RecordingGh gh = new()
        {
            ViewJson = """{"title":"Add widgets","body":"Why it matters.\n\n![diagram](https://img.example/a.png)"}""",
        };
        GitHubPullRequestInspector inspector = new(gh.RunAsync);

        await inspector.SquashMergeAsync("/repo", PullRequestUrl, 42, "cafe123", CancellationToken.None);

        gh.Calls.Should().HaveCount(2, "a squash merge makes no compare call, only the title read and the merge");
        gh.Calls[0].Should().Equal("pr", "view", "42", "--json", "title,body");
        IReadOnlyList<string> merge = gh.Calls[1];
        merge.Take(8).Should().Equal(
            "pr", "merge", "42", "--squash", "--match-head-commit", "cafe123", "--subject", "Add widgets (#42)");
        merge[8].Should().Be("--body-file");
        merge.Should().HaveCount(10, "the description travels in a file, never as an argument");
        gh.BodyFileContents.Should().Be("Why it matters.\n\n[diagram](https://img.example/a.png)");
        File.Exists(merge[9]).Should().BeFalse("the temporary body file is removed once the merge returns");
    }

    [Fact]
    public async Task A_squash_merge_whose_title_read_fails_sends_no_merge()
    {
        RecordingGh gh = new() { ViewFailure = new ProcessResult(1, string.Empty, "HTTP 502") };
        GitHubPullRequestInspector inspector = new(gh.RunAsync);

        Func<Task> merge = () =>
            inspector.SquashMergeAsync("/repo", PullRequestUrl, 42, "cafe123", CancellationToken.None);

        await merge.Should().ThrowAsync<InvalidOperationException>().WithMessage("*HTTP 502*");
        gh.Calls.Should().ContainSingle("nothing is merged once the title and description cannot be read");
    }

    [Fact]
    public async Task A_squash_merge_is_never_sent_without_a_head_to_match()
    {
        RecordingGh gh = new();
        GitHubPullRequestInspector inspector = new(gh.RunAsync);

        Func<Task> merge = () =>
            inspector.SquashMergeAsync("/repo", PullRequestUrl, 42, "", CancellationToken.None);

        await merge.Should().ThrowAsync<InvalidOperationException>().WithMessage("*--match-head-commit*");
        gh.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData("0\n", true)]
    [InlineData("3\n", false)]
    public async Task The_behind_read_is_one_compare_call_read_off_behind_by(string behindBy, bool expected)
    {
        RecordingGh gh = new() { BehindBy = behindBy };
        GitHubPullRequestInspector inspector = new(gh.RunAsync);

        bool contains = await inspector.HeadContainsBaseTipAsync(
            "/repo", PullRequestUrl, "main", "cafe123", CancellationToken.None);

        contains.Should().Be(expected);
        gh.Calls.Should().ContainSingle()
            .Which.Should().Equal("api", "repos/acme/widgets/compare/main...cafe123", "--jq", ".behind_by");
    }

    [Fact]
    public async Task A_behind_read_that_answers_no_count_throws_rather_than_guessing()
    {
        RecordingGh gh = new() { BehindBy = "null\n" };
        GitHubPullRequestInspector inspector = new(gh.RunAsync);

        Func<Task> read = () =>
            inspector.HeadContainsBaseTipAsync("/repo", PullRequestUrl, "main", "cafe123", CancellationToken.None);

        await read.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData("See ![a screenshot](https://x.example/s.png).", "See [a screenshot](https://x.example/s.png).")]
    [InlineData("<IMG SRC='https://x.example/s.png'>", "https://x.example/s.png")]
    [InlineData("<img alt=\"x\" src=https://x.example/s.png>", "https://x.example/s.png")]
    [InlineData("A [plain link](https://x.example) stays, and so does `!` and <b>bold</b>.",
        "A [plain link](https://x.example) stays, and so does `!` and <b>bold</b>.")]
    public void The_merge_commit_body_reduces_each_image_to_a_link_and_leaves_all_other_text(string description, string body) =>
        MergeCommitMessage.Body(description).Should().Be(body);
}
