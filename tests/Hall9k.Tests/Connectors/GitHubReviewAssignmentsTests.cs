using FluentAssertions;
using Hall9k.Connectors.Processes;
using Hall9k.Connectors.WorkItems;
using Hall9k.Tests.Fakes;
using Xunit;

namespace Hall9k.Tests.Connectors;

/// <summary>
/// The auto-pr-review feature's own GitHub discovery seam (idea e5e98a33): reading back this
/// install's own authenticated login fresh, listing which open pull requests currently
/// review-request it, and attributing the most recent request or withdrawal to an actor and a
/// moment — the one read nothing in this codebase already does, since every existing GitHub read
/// starts from a pull request the platform already knows the number of.
/// </summary>
public sealed class GitHubReviewAssignmentsTests
{
    [Fact]
    public async Task CurrentLoginAsync_reads_the_login_gh_reports_right_now()
    {
        RecordingProcessRunner gh = RecordingProcessRunner.Succeeding("brian\n");

        string? login = await new GitHubReviewAssignments(gh.Runner).CurrentLoginAsync("/repos/hall9k", CancellationToken.None);

        login.Should().Be("brian");
        gh.Calls.Single().Arguments.Should().ContainInOrder("api", "user", "-q", ".login");
    }

    [Fact]
    public async Task CurrentLoginAsync_reads_null_rather_than_throwing_when_gh_cannot_answer()
    {
        RecordingProcessRunner gh = RecordingProcessRunner.Failing("gh: not authenticated");

        string? login = await new GitHubReviewAssignments(gh.Runner).CurrentLoginAsync("/repos/hall9k", CancellationToken.None);

        login.Should().BeNull("a poll that cannot read the login counts as a failed inspection, never a crash");
    }

    private const string ReviewRequestedJson = """
        [
          {
            "number": 42,
            "url": "https://github.com/acme/widgets/pull/42",
            "title": "Add rate limiting to auth endpoints",
            "body": "Fixes #17."
          },
          {
            "number": 7,
            "url": "https://github.com/acme/widgets/pull/7",
            "title": "Tighten CORS headers",
            "body": null
          }
        ]
        """;

    [Fact]
    public void ParseReviewRequested_maps_every_open_pull_request_gh_reported()
    {
        IReadOnlyList<ReviewRequestedPullRequest> found = GitHubReviewAssignments.ParseReviewRequested(ReviewRequestedJson);

        found.Should().HaveCount(2);
        found[0].Number.Should().Be(42);
        found[0].Url.Should().Be("https://github.com/acme/widgets/pull/42");
        found[0].Title.Should().Be("Add rate limiting to auth endpoints");
        found[0].Body.Should().Be("Fixes #17.");
        found[1].Body.Should().BeNull("a null body is a fact, never guessed at as a summary of the title");
    }

    [Fact]
    public void ParseReviewRequested_reads_an_empty_array_as_no_matches()
    {
        GitHubReviewAssignments.ParseReviewRequested("[]").Should().BeEmpty();
    }

    /// <summary>
    /// gh's own default page is 30 (independent pre-PR review, cycle 1, conformance lens): a
    /// repository with more standing requests than that would silently truncate both this read
    /// and the withdrawal sweep's own comparison against it, reading a truncated candidate as
    /// recalled. An explicit --limit closes that off.
    /// </summary>
    [Fact]
    public async Task ListReviewRequestedAsync_asks_gh_for_more_than_its_own_default_page()
    {
        RecordingProcessRunner gh = RecordingProcessRunner.Succeeding("[]");

        await new GitHubReviewAssignments(gh.Runner).ListReviewRequestedAsync(
            "acme/widgets", "brian", "/repos/acme-widgets", CancellationToken.None);

        gh.Calls.Single().Arguments.Should().Contain("--limit");
    }

    private const string TimelineJson = """
        {
          "data": {
            "repository": {
              "pullRequest": {
                "timelineItems": {
                  "nodes": [
                    {
                      "__typename": "ReviewRequestedEvent",
                      "createdAt": "2026-09-01T10:00:00Z",
                      "actor": { "login": "reviewer-a" },
                      "requestedReviewer": { "__typename": "User", "login": "brian" }
                    },
                    {
                      "__typename": "ReviewRequestedEvent",
                      "createdAt": "2026-09-02T14:30:00Z",
                      "actor": { "login": "someone-else" },
                      "requestedReviewer": { "__typename": "User", "login": "not-brian" }
                    },
                    {
                      "__typename": "ReviewRequestedEvent",
                      "createdAt": "2026-09-03T09:15:00Z",
                      "actor": { "login": "reviewer-a" },
                      "requestedReviewer": { "__typename": "User", "login": "brian" }
                    }
                  ]
                }
              }
            }
          }
        }
        """;

    [Fact]
    public void ParseMostRecentRequestActor_walks_backward_to_the_newest_matching_entry()
    {
        // The middle node names a different reviewer entirely and must not win just because it
        // sits closer to some naive midpoint — only the login this call actually asked about
        // ever counts, and among those the most recent (last, since timelineItems' own `last:`
        // ordering is oldest-first) is the one returned.
        ReviewRequestActor actor = GitHubReviewAssignments.ParseMostRecentRequestActor(
            TimelineJson, "brian", ReviewTimelineEventKind.Requested);

        actor.Found.Should().BeTrue();
        actor.Login.Should().Be("reviewer-a");
        actor.RequestedAt.Should().Be(new DateTimeOffset(2026, 9, 3, 9, 15, 0, TimeSpan.Zero));
    }

    [Fact]
    public void ParseMostRecentRequestActor_is_honestly_null_when_the_login_never_appears()
    {
        ReviewRequestActor actor = GitHubReviewAssignments.ParseMostRecentRequestActor(
            TimelineJson, "nobody-ever-requested", ReviewTimelineEventKind.Requested);

        actor.Found.Should().BeFalse("no matching event exists to have found");
        actor.Login.Should().BeNull();
        actor.RequestedAt.Should().BeNull();
    }

    private const string RequestWithNoRemovalJson = """
        {
          "data": {
            "repository": {
              "pullRequest": {
                "timelineItems": {
                  "nodes": [
                    {
                      "__typename": "ReviewRequestedEvent",
                      "createdAt": "2026-09-01T10:00:00Z",
                      "actor": { "login": "alice" },
                      "requestedReviewer": { "__typename": "User", "login": "brian" }
                    }
                  ]
                }
              }
            }
          }
        }
        """;

    /// <summary>
    /// The misattribution the independent pre-PR review found (adversarial lens, cycle 1): asking
    /// for the most recent event of either kind used to hand the requester's own name back as the
    /// "recaller" whenever a pull request carried no removal event at all. Restricting the walk to
    /// <see cref="ReviewTimelineEventKind.Removed"/> must come back honestly empty instead.
    /// </summary>
    [Fact]
    public void ParseMostRecentRequestActor_never_attributes_a_request_as_its_own_recall()
    {
        ReviewRequestActor actor = GitHubReviewAssignments.ParseMostRecentRequestActor(
            RequestWithNoRemovalJson, "brian", ReviewTimelineEventKind.Removed);

        actor.Found.Should().BeFalse("no removal event exists on this timeline at all");
        actor.Login.Should().BeNull("alice requested; nobody has recalled anything");
        actor.RequestedAt.Should().BeNull();
    }

    private const string RequestThenRemovalJson = """
        {
          "data": {
            "repository": {
              "pullRequest": {
                "timelineItems": {
                  "nodes": [
                    {
                      "__typename": "ReviewRequestedEvent",
                      "createdAt": "2026-09-01T10:00:00Z",
                      "actor": { "login": "alice" },
                      "requestedReviewer": { "__typename": "User", "login": "brian" }
                    },
                    {
                      "__typename": "ReviewRequestRemovedEvent",
                      "createdAt": "2026-09-02T11:00:00Z",
                      "actor": { "login": "carol" },
                      "requestedReviewer": { "__typename": "User", "login": "brian" }
                    }
                  ]
                }
              }
            }
          }
        }
        """;

    [Fact]
    public void ParseMostRecentRequestActor_finds_the_removal_when_one_exists()
    {
        ReviewRequestActor actor = GitHubReviewAssignments.ParseMostRecentRequestActor(
            RequestThenRemovalJson, "brian", ReviewTimelineEventKind.Removed);

        actor.Found.Should().BeTrue();
        actor.Login.Should().Be("carol");
    }

    [Fact]
    public void ParseMostRecentRequestActor_asked_for_the_request_ignores_a_later_removal()
    {
        ReviewRequestActor actor = GitHubReviewAssignments.ParseMostRecentRequestActor(
            RequestThenRemovalJson, "brian", ReviewTimelineEventKind.Requested);

        actor.Found.Should().BeTrue();
        actor.Login.Should().Be("alice");
    }

    [Fact]
    public void ParseMostRecentRequestActor_reads_a_pull_request_GraphQL_cannot_resolve_as_unattributed()
    {
        const string nullPullRequestJson = """{"data":{"repository":{"pullRequest":null}}}""";

        ReviewRequestActor actor = GitHubReviewAssignments.ParseMostRecentRequestActor(
            nullPullRequestJson, "brian", ReviewTimelineEventKind.Requested);

        actor.Found.Should().BeFalse("gh could not even resolve the pull request");
        actor.Login.Should().BeNull();
        actor.RequestedAt.Should().BeNull();
        actor.PullRequestMergedOrClosed.Should().BeFalse("an unresolved pull request is never read as finished");
    }

    [Theory]
    [InlineData("MERGED", true)]
    [InlineData("CLOSED", true)]
    [InlineData("OPEN", false)]
    [InlineData("SOMETHING_NEW", false)]
    public void ParseMostRecentRequestActor_reads_the_pull_requests_state_off_the_same_response(
        string state, bool mergedOrClosed)
    {
        string json = $$$$$$"""
            {"data":{"repository":{"pullRequest":{"state":"{{{{{{state}}}}}}","timelineItems":{"nodes":[
              {"__typename":"ReviewRequestRemovedEvent","createdAt":"2026-09-02T11:00:00Z",
               "actor":{"login":"carol"},"requestedReviewer":{"__typename":"User","login":"brian"}}
            ]}}}}}
            """;

        ReviewRequestActor removal = GitHubReviewAssignments.ParseMostRecentRequestActor(
            json, "brian", ReviewTimelineEventKind.Removed);
        ReviewRequestActor noMatch = GitHubReviewAssignments.ParseMostRecentRequestActor(
            json, "brian", ReviewTimelineEventKind.Requested);

        removal.Found.Should().BeTrue();
        removal.PullRequestMergedOrClosed.Should().Be(mergedOrClosed);
        noMatch.Found.Should().BeFalse();
        noMatch.PullRequestMergedOrClosed.Should().Be(mergedOrClosed, "the state is read whether or not an event matched");
    }

    [Fact]
    public void ParseMostRecentRequestActor_reads_a_response_without_a_state_as_not_finished()
    {
        ReviewRequestActor actor = GitHubReviewAssignments.ParseMostRecentRequestActor(
            RequestThenRemovalJson, "brian", ReviewTimelineEventKind.Removed);

        actor.PullRequestMergedOrClosed.Should().BeFalse();
    }

    [Fact]
    public async Task FindMostRecentRequestActorAsync_asks_for_the_pull_requests_state_and_never_reads_a_failure_as_finished()
    {
        RecordingProcessRunner gh = RecordingProcessRunner.Failing("HTTP 502");

        ReviewRequestActor actor = await new GitHubReviewAssignments(gh.Runner).FindMostRecentRequestActorAsync(
            "acme", "widgets", 42, "brian", ReviewTimelineEventKind.Removed, "/repos/acme-widgets", CancellationToken.None);

        gh.Calls.Should().ContainSingle().Which.Arguments.Should().Contain(argument =>
            argument.StartsWith("query=", StringComparison.Ordinal)
            && argument.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains("state"));
        actor.PullRequestMergedOrClosed.Should().BeFalse();
    }

    // -------------------------------------------------------------------------------------
    // The recall check's batched timeline read: one gh call per TimelineBatchSize pull requests.
    // -------------------------------------------------------------------------------------

    private static string RemovalNode(string state) => $$$"""
        {"state":"{{{state}}}","author":{"login":"dana","databaseId":7},"authorAssociation":"MEMBER",
         "timelineItems":{"nodes":[
          {"__typename":"ReviewRequestRemovedEvent","createdAt":"2026-09-02T11:00:00Z",
           "actor":{"login":"carol"},"requestedReviewer":{"__typename":"User","login":"brian"}}
        ]}}
        """;

    [Fact]
    public void BatchedTimelineQuery_aliases_every_pull_request_and_asks_for_its_state()
    {
        string query = GitHubReviewAssignments.BatchedTimelineQuery([42, 7]);

        query.Should().Contain("pr42: pullRequest(number: 42) { ...ReviewTimeline }");
        query.Should().Contain("pr7: pullRequest(number: 7) { ...ReviewTimeline }");
        query.Should().Contain("fragment ReviewTimeline on PullRequest");
        query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Should().Contain("state");
    }

    [Fact]
    public async Task FindMostRecentRequestActorsAsync_splits_only_past_the_per_call_cap()
    {
        const int cap = GitHubReviewAssignments.TimelineBatchSize;
        int[] numbers = [.. Enumerable.Range(1, (2 * cap) + 1)];
        RecordingProcessRunner gh = RecordingProcessRunner.Succeeding("""{"data":{"repository":{}}}""");

        await new GitHubReviewAssignments(gh.Runner).FindMostRecentRequestActorsAsync(
            "acme", "widgets", numbers, "brian", ReviewTimelineEventKind.Removed, "/repos/acme-widgets", CancellationToken.None);

        gh.Calls.Should().HaveCount((numbers.Length + cap - 1) / cap);
        gh.Calls.Select(call => call.Arguments.Single(argument => argument.StartsWith("query=", StringComparison.Ordinal))
                .Split(": pullRequest(number: ").Length - 1)
            .Should().Equal(cap, cap, 1);
    }

    [Fact]
    public async Task FindMostRecentRequestActorsAsync_makes_one_call_for_a_batch_within_the_cap()
    {
        RecordingProcessRunner gh = RecordingProcessRunner.Succeeding("""{"data":{"repository":{}}}""");

        await new GitHubReviewAssignments(gh.Runner).FindMostRecentRequestActorsAsync(
            "acme", "widgets", [.. Enumerable.Range(1, GitHubReviewAssignments.TimelineBatchSize)], "brian",
            ReviewTimelineEventKind.Removed, "/repos/acme-widgets", CancellationToken.None);

        gh.Calls.Should().ContainSingle().Which.Arguments.Should().Contain(["owner=acme", "name=widgets"]);
    }

    private const string MalformedNode = """{"state":"OPEN","timelineItems":{"nodes":["not a node"]}}""";

    private const string UntypedMergedNode = """{"state":"MERGED","timelineItems":{"nodes":[{}]}}""";

    private static string StatelessRemovalNode => RemovalNode("OPEN").Replace("\"state\":\"OPEN\",", string.Empty, StringComparison.Ordinal);

    /// <summary>The shape gh 2.108.0 actually printed for one resolvable and one unresolvable alias, with exit code 1.</summary>
    [Fact]
    public async Task FindMostRecentRequestActorsAsync_reads_the_resolved_entries_of_a_partial_response_whatever_the_exit_code()
    {
        string partial = $$$"""
            {"data":{"repository":{"pr1":{{{RemovalNode("MERGED")}}},"pr2":null,"pr3":{{{RemovalNode("OPEN")}}},"pr4":{"state":"OPEN"},"pr5":{{{RemovalNode("OPEN")}}},"pr6":{{{MalformedNode}}},"pr7":{{{StatelessRemovalNode}}},"pr8":{{{UntypedMergedNode}}}}},
             "errors":[
              {"type":"NOT_FOUND","path":["repository","pr2"],"message":"Could not resolve to a PullRequest with the number of 2."},
              {"type":"FORBIDDEN","path":["repository","pr5","author"],"message":"Resource not accessible."}]}
            """;
        RecordingProcessRunner gh = new(() => new ProcessResult(1, partial, "GraphQL: Could not resolve to a PullRequest with the number of 2."));

        IReadOnlyDictionary<int, ReviewRequestActor> found = await new GitHubReviewAssignments(gh.Runner).FindMostRecentRequestActorsAsync(
            "acme", "widgets", [1, 2, 3, 4, 5, 6, 7, 8], "brian", ReviewTimelineEventKind.Removed, "/repos/acme-widgets", CancellationToken.None);

        found.Keys.Should().BeEquivalentTo([1, 3], "a null entry, a missing field (state included), a malformed or untyped timeline node, and an entry an error names are not observed");
        found[1].Should().Be(new ReviewRequestActor(
            true, "carol", DateTimeOffset.Parse("2026-09-02T11:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
            new PullRequestAuthor("dana", 7, "MEMBER"), PullRequestMergedOrClosed: true));
        found[3].PullRequestMergedOrClosed.Should().BeFalse();
    }

    public static TheoryData<string> UnusableOutputs => ["", "not json", """{"message":"Bad credentials"}""", """{"data":null}"""];

    [Theory]
    [MemberData(nameof(UnusableOutputs))]
    public async Task FindMostRecentRequestActorsAsync_observes_nothing_from_output_with_no_usable_data(string output)
    {
        RecordingProcessRunner gh = new(() => new ProcessResult(1, output, "HTTP 502"));

        IReadOnlyDictionary<int, ReviewRequestActor> found = await new GitHubReviewAssignments(gh.Runner).FindMostRecentRequestActorsAsync(
            "acme", "widgets", [1, 2], "brian", ReviewTimelineEventKind.Removed, "/repos/acme-widgets", CancellationToken.None);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task FindMostRecentRequestActorsAsync_observes_nothing_when_gh_cannot_run()
    {
        RecordingProcessRunner gh = RecordingProcessRunner.Unstartable(new InvalidOperationException("no gh"));

        IReadOnlyDictionary<int, ReviewRequestActor> found = await new GitHubReviewAssignments(gh.Runner).FindMostRecentRequestActorsAsync(
            "acme", "widgets", [1], "brian", ReviewTimelineEventKind.Removed, "/repos/acme-widgets", CancellationToken.None);

        found.Should().BeEmpty();
    }

    // -------------------------------------------------------------------------------------
    // Mentions (idea 2f079bcd, auto-pr-review's second trigger): the second search, and the
    // per-comment read that finds which comment actually carried the mention.
    // -------------------------------------------------------------------------------------

    [Fact]
    public async Task ListMentionedAsync_searches_gh_for_a_direct_mention_of_the_login()
    {
        RecordingProcessRunner gh = RecordingProcessRunner.Succeeding("[]");

        await new GitHubReviewAssignments(gh.Runner).ListMentionedAsync(
            "acme/widgets", "brian", "/repos/acme-widgets", CancellationToken.None);

        gh.Calls.Single().Arguments.Should().ContainInOrder("--search", "mentions:brian");
    }

    private const string MentionCommentsJson = """
        {
          "data": {
            "repository": {
              "pullRequest": {
                "comments": {
                  "nodes": [
                    {
                      "id": "IC_1",
                      "author": { "login": "reviewer-a" },
                      "body": "@brian what do you think about this approach?",
                      "url": "https://github.com/acme/widgets/pull/42#issuecomment-1",
                      "createdAt": "2026-09-10T10:00:00Z"
                    },
                    {
                      "id": "IC_2",
                      "author": { "login": "carol" },
                      "body": "no mention here at all",
                      "url": "https://github.com/acme/widgets/pull/42#issuecomment-2",
                      "createdAt": "2026-09-10T11:00:00Z"
                    },
                    {
                      "id": "IC_3",
                      "author": { "login": "brian" },
                      "body": "replying to my own thread, @brian noted for the record",
                      "url": "https://github.com/acme/widgets/pull/42#issuecomment-3",
                      "createdAt": "2026-09-10T12:00:00Z"
                    }
                  ]
                },
                "reviewThreads": {
                  "nodes": [
                    {
                      "comments": {
                        "nodes": [
                          {
                            "id": "PRRC_1",
                            "author": { "login": "alice" },
                            "body": "cc @brian, is this thread-safe?",
                            "url": "https://github.com/acme/widgets/pull/42#discussion_r1",
                            "createdAt": "2026-09-09T09:00:00Z"
                          }
                        ]
                      }
                    }
                  ]
                },
                "reviews": {
                  "nodes": [
                    {
                      "id": "PRR_1",
                      "author": { "login": "dana" },
                      "body": "Overall fine, but @brian should weigh in on the migration.",
                      "url": "https://github.com/acme/widgets/pull/42#pullrequestreview-1",
                      "submittedAt": "2026-09-08T08:00:00Z"
                    }
                  ]
                }
              }
            }
          }
        }
        """;

    [Fact]
    public void ParseMentionComments_finds_every_direct_mention_across_comments_threads_and_reviews()
    {
        IReadOnlyList<PullRequestMentionComment> found =
            GitHubReviewAssignments.ParseMentionComments(MentionCommentsJson, "brian");

        found.Should().HaveCount(3, "one issue comment, one review-thread comment, and one review body — the fourth carries no mention and the fifth is the login's own");
        found.Select(comment => comment.CommentId).Should().Contain(["IC_1", "PRRC_1", "PRR_1"]);
    }

    [Fact]
    public void ParseMentionComments_never_counts_a_comment_the_mentioned_login_wrote_itself()
    {
        IReadOnlyList<PullRequestMentionComment> found =
            GitHubReviewAssignments.ParseMentionComments(MentionCommentsJson, "brian");

        found.Should().NotContain(comment => comment.CommentId == "IC_3", "the install's own comment never counts as a trigger");
    }

    [Fact]
    public void ParseMentionComments_orders_findings_oldest_first()
    {
        IReadOnlyList<PullRequestMentionComment> found =
            GitHubReviewAssignments.ParseMentionComments(MentionCommentsJson, "brian");

        found.Select(comment => comment.CommentId).Should().ContainInOrder("PRR_1", "PRRC_1", "IC_1");
    }

    [Fact]
    public void ParseMentionComments_never_matches_a_team_handle_mention()
    {
        const string teamMentionJson = """
            {
              "data": {
                "repository": {
                  "pullRequest": {
                    "comments": {
                      "nodes": [
                        {
                          "id": "IC_1",
                          "author": { "login": "reviewer-a" },
                          "body": "cc @acme/reviewers, can someone take a look?",
                          "url": "https://github.com/acme/widgets/pull/42#issuecomment-1",
                          "createdAt": "2026-09-10T10:00:00Z"
                        }
                      ]
                    },
                    "reviewThreads": { "nodes": [] },
                    "reviews": { "nodes": [] }
                  }
                }
              }
            }
            """;

        GitHubReviewAssignments.ParseMentionComments(teamMentionJson, "reviewers").Should().BeEmpty(
            "@acme/reviewers is a team handle, a different string entirely from @reviewers");
    }

    /// <summary>
    /// A plain substring check would read "@brianhall99" or "@brian-two" as a mention of "brian" —
    /// a real GitHub username sharing a prefix, not a mention of the shorter one at all
    /// (independent pre-PR review, cycle 1, adversarial lens).
    /// </summary>
    [Fact]
    public void ParseMentionComments_never_matches_a_longer_username_sharing_the_same_prefix()
    {
        const string longerUsernameJson = """
            {
              "data": {
                "repository": {
                  "pullRequest": {
                    "comments": {
                      "nodes": [
                        {
                          "id": "IC_1",
                          "author": { "login": "reviewer-a" },
                          "body": "@brianhall99, does this look right to you?",
                          "url": "https://github.com/acme/widgets/pull/42#issuecomment-1",
                          "createdAt": "2026-09-10T10:00:00Z"
                        },
                        {
                          "id": "IC_2",
                          "author": { "login": "reviewer-a" },
                          "body": "@brian, does this look right to you?",
                          "url": "https://github.com/acme/widgets/pull/42#issuecomment-2",
                          "createdAt": "2026-09-10T11:00:00Z"
                        }
                      ]
                    },
                    "reviewThreads": { "nodes": [] },
                    "reviews": { "nodes": [] }
                  }
                }
              }
            }
            """;

        IReadOnlyList<PullRequestMentionComment> found =
            GitHubReviewAssignments.ParseMentionComments(longerUsernameJson, "brian");

        found.Select(comment => comment.CommentId).Should().ContainSingle().Which.Should().Be(
            "IC_2", "@brianhall99 is a different, real username — never a mention of the shorter \"brian\"");
    }

    [Fact]
    public void ParseMentionComments_reads_a_pull_request_GraphQL_cannot_resolve_as_no_matches()
    {
        const string nullPullRequestJson = """{"data":{"repository":{"pullRequest":null}}}""";

        GitHubReviewAssignments.ParseMentionComments(nullPullRequestJson, "brian").Should().BeEmpty();
    }

    [Fact]
    public void ParseMentionComments_finds_a_mention_in_the_pull_requests_own_description()
    {
        // GitHub's own mentions: search matches a description just as it matches a comment — a
        // description-only mention would otherwise be found by ListMentionedAsync's search and then
        // never matched by any node here, repeating every sweep with nothing ever recorded
        // (independent pre-PR review, cycle 1, conformance lens, low).
        const string descriptionMentionJson = """
            {
              "data": {
                "repository": {
                  "pullRequest": {
                    "id": "PR_kwABC",
                    "author": { "login": "carol" },
                    "body": "@brian can you check the retry logic?",
                    "url": "https://github.com/acme/widgets/pull/42",
                    "createdAt": "2026-09-07T07:00:00Z",
                    "comments": { "nodes": [] },
                    "reviewThreads": { "nodes": [] },
                    "reviews": { "nodes": [] }
                  }
                }
              }
            }
            """;

        IReadOnlyList<PullRequestMentionComment> found =
            GitHubReviewAssignments.ParseMentionComments(descriptionMentionJson, "brian");

        PullRequestMentionComment match = found.Should().ContainSingle().Subject;
        match.CommentId.Should().Be("PR_kwABC");
        match.AuthorLogin.Should().Be("carol");
        match.DatabaseId.Should().BeNull("a description is not a thread the REST reply endpoint can reply into");
    }

    [Fact]
    public void ParseMentionComments_never_counts_a_description_the_mentioned_login_wrote_itself()
    {
        const string ownDescriptionJson = """
            {
              "data": {
                "repository": {
                  "pullRequest": {
                    "id": "PR_kwABC",
                    "author": { "login": "brian" },
                    "body": "@brian's own pull request, mentioning themselves in the description",
                    "url": "https://github.com/acme/widgets/pull/42",
                    "createdAt": "2026-09-07T07:00:00Z",
                    "comments": { "nodes": [] },
                    "reviewThreads": { "nodes": [] },
                    "reviews": { "nodes": [] }
                  }
                }
              }
            }
            """;

        GitHubReviewAssignments.ParseMentionComments(ownDescriptionJson, "brian").Should().BeEmpty();
    }

    [Fact]
    public void ParseMentionComments_reads_the_review_thread_comments_own_numeric_database_id()
    {
        // The REST reply endpoint's in_reply_to takes the numeric databaseId, never the GraphQL
        // node id (resolve-review-threads' own doc: "Sending a node id to the REST endpoint
        // 404s") — read only for a review-comment-thread reply, the one shape that endpoint
        // actually accepts.
        IReadOnlyList<PullRequestMentionComment> found =
            GitHubReviewAssignments.ParseMentionComments(
                MentionCommentsJson.Replace(
                    "\"id\": \"PRRC_1\",", "\"id\": \"PRRC_1\", \"databaseId\": 123456,"),
                "brian");

        PullRequestMentionComment threadComment = found.Should().ContainSingle(comment => comment.CommentId == "PRRC_1").Subject;
        threadComment.DatabaseId.Should().Be(123456);

        found.Where(comment => comment.CommentId != "PRRC_1").Should().OnlyContain(
            comment => comment.DatabaseId == null, "only a review-comment-thread reply carries a reply-capable numeric id");
    }
}
