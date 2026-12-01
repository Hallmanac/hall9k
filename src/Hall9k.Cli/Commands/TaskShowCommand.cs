using System.ComponentModel;
using Hall9k.Cli.Infrastructure;
using Hall9k.Connectors.Prompts;
using Hall9k.Connectors.Text;
using Hall9k.Connectors.WorkItems;
using Hall9k.Domain.Features.AutoPrReview;
using Hall9k.Domain.Features.Epic;
using Hall9k.Domain.Features.Node;
using Hall9k.Domain.Features.Owner;
using Hall9k.Domain.Features.Plan;
using Hall9k.Domain.Features.Plan.Projections;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Run.Queries;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Feedback;
using Hall9k.Domain.Features.Tasks.Projections;
using Hall9k.Domain.Features.Tasks.Queries;
using Hall9k.Domain.Features.Trust;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Infrastructure.Storage;
using Hall9k.Domain.Shared.Exceptions;
using Hall9k.Domain.Shared.ValueObjects;
using Marten;
using Marten.Linq.MatchesSql;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Hall9k.Cli.Commands;

public sealed class TaskShowCommand : Hall9kAsyncCommand<TaskShowCommand.Settings>
{
    /// <summary>The mentioning comment's own body is externally authored and unbounded; this is what the "Comment by" row quotes of it.</summary>
    private const int MentionBodyMaxLength = 200;

    public sealed class Settings : CommandSettings
    {
        [CommandArgument(0, "<ID>")]
        [Description("Task id (full, or an unambiguous prefix)")]
        public string Id { get; init; } = string.Empty;
    }

    protected override async Task<int> ExecuteAsync(Settings settings, CancellationToken cancellationToken)
    {
        using var store = CliStore.Open();
        await using IQuerySession session = store.QuerySession();

        Guid taskId = await TaskIdResolver.ResolveAsync(session, settings.Id, cancellationToken);
        TaskDetails details = await session.LoadAsync<TaskDetails>(taskId, cancellationToken)
            ?? throw new DomainNotFoundException($"No task {taskId}.");
        ProjectDetails? project = await session.LoadAsync<ProjectDetails>(details.ProjectId, cancellationToken);
        MemberLabelLookup labels = await MemberLabelling.LoadAsync(session, details.ProjectId, cancellationToken);

        // One "now" for every still-open elapsed figure this command renders — the phase line's
        // own liveness and the passage section's own open phases below should never disagree
        // about what instant "so far" was measured against.
        DateTimeOffset now = DateTimeOffset.UtcNow;

        // State, phase, attention — the three surfaces, before the context mountain
        // (Decisions Log #66). Composed by the same composer h9k status reads, so the answer to
        // "why am I looking at this" is the same answer on both screens.
        TaskStatusRow? row = await TaskStatusComposer.ComposeOneAsync(session, details, now, cancellationToken);

        // Another owner's task is shown as theirs (see WriteTeammateTaskAsync), before any of the
        // sections below: nearly every one of them quotes a cause or names a command written for
        // whoever owns the task, and this viewer is not that person.
        if (row is { IsTeammates: true })
        {
            await WriteTeammateTaskAsync(session, details, row, labels, cancellationToken);
            return ExitCodes.Ok;
        }

        // Whether the task has truly closed out — the merge observed, or a task that never
        // pushed anything closed by hand — the same bar the header's own Draft/pre-approval row
        // below reads. Raw TaskState.IsTerminal is the wrong test for this: TaskCompleted sets
        // TaskState.Done the moment a pull request opens, so it already reads true for the whole
        // window the closeout monitor still watches the merge (independent pre-PR review, cycle 1,
        // both lenses: passing IsTerminal to TaskPassageQuery.ReadAsync below made every Delivered
        // task's merge wait and claim-to-merge render "unknown" instead of the live counter).
        bool trueCloseout = row is not null && row.State == LifecycleState.Done;

        // Whether the passage's merge-anchored rows have truly concluded — nothing further will
        // ever close an open merge wait. trueCloseout is the bar for an ordinary merge; Abandoned
        // is concluded too, since a walked-away task with an open pull request has nothing further
        // that will ever merge it.
        //
        // Deliberately NOT widened to every Done task whose composed row still reads Delivered
        // (independent pre-PR review, cycle 3, conformance finding): a pull request closed
        // without merging is exactly that shape, and TaskPassageQuery.FoldUntilMerged now reads
        // it directly off the owning run's own PullRequestClosed event rather than through this
        // flag, so it renders Unknown() regardless of what this bool says. A hand-resolved task
        // (h9k task resolve --pr <url> on a Failed run) is the other Done-but-Delivered shape
        // and is deliberately left reading Open "so far" here: CloseoutEngine.PollOnceAsync's own
        // orphaned-run sweep keeps polling that exact run (PullRequestRecordedOnFailedRun set its
        // PullRequestNumber, and its FailureReason is not PullRequestClosedWithoutMerge), so a
        // real merge can still land and close it — growing "so far" is the honest answer, not a
        // defect, for as long as that stays true.
        bool taskConcluded = trueCloseout || details.State == TaskState.Abandoned;

        // A task's passage in time (task: h9k task show tells a task's passage in time), read
        // from the same task and run streams h9k status and h9k project show can fold the
        // identical way through TaskPassageQuery.ReadAsync — no flag, and no gate on the task's
        // own state: an assigned-but-unclaimed task still has a queued phase worth showing, and
        // AppendPassage below says nothing at all when nothing on the task has happened yet.
        TaskPassage passage = await TaskPassageQuery.ReadAsync(
            session, details.Id, details.Type, taskConcluded, now, cancellationToken);
        WriteStanding(row, details, passage, labels);

        Table header = new Table().Border(TableBorder.None).HideHeaders();
        header.AddColumns("k", "v");
        header.AddRow("[bold]Objective[/]", ExternalText.OneLineMarkup(details.Objective));
        header.AddRow("Type", details.Type.Value.EscapeMarkup());
        if (details.Type == TaskType.Spike)
        {
            WriteSpikeRows(header, details);
        }

        header.AddRow("Id", $"[dim]{details.Id}[/]");
        header.AddRow("Scope", ScopeInput.Markup(details.Scope));
        header.AddRow("Assigned to", await AssigneeMarkupAsync(session, details, labels, cancellationToken));
        if (details.HolderNodeId is not null
            || (details.Type == TaskType.PrReview && TaskNodeStanding.IsLiveNowSpeedClaim(details.IsInteractiveClaim, details.State)))
        {
            header.AddRow("Node", (await NodeStandingAsync(session, details, cancellationToken)).EscapeMarkup());
        }

        if (details.PlacedOnNodeId is { } placedOnNodeId)
        {
            // idea 202383dc: an owner can place a task on one of their own nodes — advisory to
            // dispatch only, narrower than "Assigned to" above, never a second ownership fact.
            header.AddRow(
                "Placed on node",
                $"[dim]{DomainId.Short(placedOnNodeId)}[/] (only that node's own dispatcher claims it; "
                + $"h9k task assign {TaskListCommand.ShortId(details.Id)} --node clears it)");
        }

        if (details.InteractiveModeEnabled)
        {
            // Task: interactive mode becomes a recorded property of the task. Named plainly here
            // because it is the reason a task's review/fix/re-review/pull-request boundaries keep
            // parking for a routine h9k review proceed rather than advancing on their own — the
            // one recorded, task-level fact behind every one of those rows.
            header.AddRow("Interactive mode", "[blue]on[/] [dim](every review/fix/PR boundary parks for h9k review proceed; h9k task handback or a default h9k task release turns it off)[/]");
        }

        // Says whether the gate is on, either way, for every type that could have one: a pr-review task and a
        // spike open no pull request of their own, so the question does not arise for them.
        if (details.HumanGate)
        {
            header.AddRow(
                "Human gate",
                "[blue]on[/] [dim](the run stops once after automated review settles and before the pull "
                + "request opens; h9k review brief prints the briefing there, h9k task revise --clear-human-gate "
                + "takes the gate off)[/]");
        }
        else if (details.Type != TaskType.PrReview && details.Type != TaskType.Spike)
        {
            header.AddRow("Human gate", "[dim]off (h9k task revise --human-gate stops the run once before its pull request opens)[/]");
        }

        // The newest answer across every run of the task, not only the current run's: a follow-up that closeout
        // claims after the pull request opens becomes the current run and has answered nothing itself, but the
        // task still went through a person first. A run that is parked at the gate right now has withdrawn its
        // answer, and an older run's answer is not shown over that. A skip to the pull request records no answer
        // on the run (it has its own review-skip row), so it prints no row here.
        RunDetails? currentGatedRun = details.CurrentRunId is { } currentRunId
            ? await session.LoadAsync<RunDetails>(currentRunId, cancellationToken)
            : null;
        if (currentGatedRun is not { ParkedIsHumanGate: true })
        {
            RunDetails? answeredRun = (await session.Query<RunDetails>()
                .Where(r => r.TaskId == details.Id && r.HumanGateAnsweredAt != null)
                .OrderByDescending(r => r.HumanGateAnsweredAt)
                .Take(1)
                .ToListAsync(cancellationToken)).FirstOrDefault();
            if (answeredRun is { HumanGateAnsweredAt: { } answeredAt })
            {
                string who = answeredRun.HumanGateAnsweredByOwnerId is { } answeredBy
                    ? (await KnowledgeRecordRendering.OwnerLabelAsync(session, answeredBy, cancellationToken)).EscapeMarkup()
                    : "the owner";
                header.AddRow("Gate approved", $"by {who} at {answeredAt.ToLocalTime():g}");
            }
        }

        if (details.EvolvedFromTaskId is { } evolvedFromId)
        {
            header.AddRow(
                "Evolved from",
                $"[dim]{TaskListCommand.ShortId(evolvedFromId)}[/] [dim](h9k task show {TaskListCommand.ShortId(evolvedFromId)})[/]");
        }

        if (details.Model != AgentModel.Unknown)
        {
            header.AddRow("Model", $"{details.Model.Value.EscapeMarkup()} [dim](task override)[/]");
        }

        if (details.Effort.IsWellFormed)
        {
            header.AddRow("Effort", $"{details.Effort.Value} [dim](task override, wins over the project's and the node's)[/]");
        }

        if (details.SessionCap is { } sessionCap)
        {
            header.AddRow("Session cap", $"{sessionCap} [dim](task override — h9k task set-session-cap)[/]");
        }

        // A Draft is included now, and used not to be. The exclusion existed because
        // TaskDecider.Publish re-recorded the flag unconditionally (defaulting false), so stating
        // pre-approval on a draft claimed a promise one plain `h9k task publish` away from being
        // silently cleared (independent pre-PR review, cycle 1, conformance lens). Publish carries
        // a standing grant forward now (task: a published task's GitHub issue carries the whole
        // task record — an adopted task needs its own answer settable while still a Draft), so the
        // promise survives the republish and a draft that genuinely holds it must say so: the flag
        // removes the owner as a gate at the merge, and a surface that hides it is where somebody
        // finds out afterwards. A task at TRUE closeout (row.State == LifecycleState.Done — the
        // merge observed) is excluded the identical way: raw TaskState.Done alone does not say
        // so, since it is recorded the moment the pull request opens and never changes at the
        // later merge, so gating on it alone would claim a future merge for a pull request that
        // has already merged (independent pre-PR review, cycle 2, both lenses). An Abandoned task
        // is excluded too: TaskAggregate.Apply(TaskAbandoned) leaves the flag untouched as well,
        // but TaskDecider.SetPreApproved itself refuses to flip it on an abandoned task ("there is
        // no future pull request left for pre-approval to govern"), so a stale true surviving
        // abandonment must not go on claiming a merge the platform will never attempt (independent
        // pre-PR review, cycle 1, adversarial lens). A row that could not be composed carries no
        // closeout answer to gate on, so it falls back to the raw state's own Abandoned check
        // rather than guessing. (trueCloseout itself is computed once, above, alongside
        // taskConcluded — the passage section's own merge-anchored rows need the identical bar.)
        if (details.EffectivePreApproval.MergesAutomatically
            && details.State != TaskState.Abandoned
            && !trueCloseout)
        {
            header.AddRow("Pre-approved",
                $"[green]{PreApprovalInput.Word(details.EffectivePreApproval).EscapeMarkup()}[/] [dim]— "
                + $"{PreApprovalInput.Describe(details.EffectivePreApproval)} (h9k task set-pre-approved to "
                + "change)[/]");

            // Its own row rather than a second line inside the one above, matching every other
            // fact on this table: one row, one fact.
            if (await HumanReviewRequestedMarkupAsync(session, details, cancellationToken) is { } humanReview)
            {
                header.AddRow("Human review", humanReview);
            }
        }

        // One row per cap actually overridden (task: the review cycle caps become settable at
        // three levels) — an operator glancing at a task can see a one-off limit without having
        // to resolve the whole task > project > node > default chain by hand.
        if (details.MaxComplianceReviewCycles is { } maxComplianceReviewCycles)
        {
            header.AddRow("Max compliance review cycles", $"{maxComplianceReviewCycles} [dim](task override)[/]");
        }

        if (details.MaxAdversarialReviewCycles is { } maxAdversarialReviewCycles)
        {
            header.AddRow("Max adversarial review cycles", $"{maxAdversarialReviewCycles} [dim](task override)[/]");
        }

        if (details.MaxFinalFullPassRounds is { } maxFinalFullPassRounds)
        {
            header.AddRow("Max final-full-pass rounds", $"{maxFinalFullPassRounds} [dim](task override)[/]");
        }

        if (details.LifetimeReviewCycleBudget is { } lifetimeReviewCycleBudget)
        {
            header.AddRow("Lifetime review-cycle budget", $"{lifetimeReviewCycleBudget} [dim](task override)[/]");
        }

        if (details.ReviewStageComposition is { } taskReviewStageComposition)
        {
            header.AddRow(
                "Review stage composition", $"{taskReviewStageComposition.Value.EscapeMarkup()} [dim](task override)[/]");
        }

        if (details.SourceIdeaId is { } sourceIdeaId)
        {
            // The other half of promotion's two-way provenance (Decisions Log #35): the idea's
            // stream names this task, and this names the idea it came from.
            header.AddRow("From idea",
                $"[dim]{TaskListCommand.ShortId(sourceIdeaId)}[/] "
                + $"[dim](h9k idea show {TaskListCommand.ShortId(sourceIdeaId)})[/]");
        }

        if (details.EpicId is { } epicId)
        {
            // Membership, independent of provenance above (Decisions Log #100): a task
            // promoted from an idea and one hand-added with no lineage can sit in the same epic.
            EpicDetails? epic = await session.LoadAsync<EpicDetails>(epicId, cancellationToken);
            string shortEpicId = TaskListCommand.ShortId(epicId);
            header.AddRow("Epic", epic is null
                ? $"[dim]{shortEpicId}[/]"
                : $"{epic.Title.EscapeMarkup()} [dim]({shortEpicId}, h9k epic show {shortEpicId})[/]");
        }

        if (details.ExternalReference.IsNotBlank())
        {
            // The importer is built from the registered connections rather than the default one:
            // placing a Jira reference needs the site that connection carries, which is the one
            // asymmetry between the two sources (PLAN.md §10).
            WorkItemImporter importer = await WorkItemConnections.ImporterAsync(
                session, cancellationToken, processRunner: new ProjectScopedGitHubRunner(store).Runner);
            header.AddRow("External", ExternalMarkup(importer, details.ExternalReference));
            if (details.ExternalStatusObserved.IsNotBlank() && details.ExternalObservedAt is { } observedAt)
            {
                header.AddRow(string.Empty,
                    $"[dim]{ExternalText.OneLineMarkup(details.ExternalStatusObserved)} when read at "
                    + $"{observedAt.ToLocalTime():g}[/]");
            }

            // Effective value AND provenance, always — unlike the task-override rows above (Model,
            // review caps, review stage composition) that render only when this task set one, the
            // acceptance criteria for close-linked-issue (task: a task's linked GitHub issue is
            // closed at true closeout under a configurable rule) call for both states to be
            // legible without resolving the task > project chain by hand. GitHub only — Jira's
            // merge comment behaviour is unchanged, so the row would name a rule that can never
            // apply to a Jira card.
            if (details.ExternalReference.StartsWith("github:", StringComparison.OrdinalIgnoreCase))
            {
                header.AddRow("Close linked issue", CloseLinkedIssueMarkup(details, project));
            }

            if (details.SecondaryExternalReference.IsNotBlank())
            {
                // Shown and linked only (task: a task may link to both a GitHub issue and a Jira
                // card): the primary row above is the one that carries the observed status and the
                // close-linked-issue rule, because those are jobs only the primary does. The
                // secondary earns neither — it is a link, not a second copy of the primary's own
                // bookkeeping.
                header.AddRow("Secondary", ExternalMarkup(importer, details.SecondaryExternalReference));
            }
        }
        else if (details.CloseLinkedIssue is not null && project?.BacklogPolicy == BacklogPolicy.GitHubIssues)
        {
            // An override recorded at publish is real before the linked issue itself exists — the
            // daemon has not yet created it, so there is no ExternalReference to gate the row on
            // above. Shown only under a github-issues backlog policy, since that is the only
            // provider this rule ever applies to.
            header.AddRow("Close linked issue", CloseLinkedIssueMarkup(details, project));
        }

        // The mention the task's currently parked run actually answers, when one exists — never
        // details.LatestMention*, which always names the most recently OBSERVED mention, whatever
        // run it landed against. A second mention attaching while an earlier one's own follow-up
        // lap (or mint) is still running moves every LatestMention* field to itself
        // (TaskDetailsProjection.Apply(PullRequestReviewMentionObserved)), so a walker using this
        // row to correlate a reply's in_reply_to would post into the wrong thread — the exact hole
        // PrReviewEngine's own park reason already closes by reading ObservedReviewMention keyed on
        // run.PrReviewMentionCommentId (or, for a mint, the TaskCreated row) instead of task.Latest*
        // (independent pre-PR review, cycle 3, both lenses). Falls back to LatestMention* only when
        // no currently-parked run answers a mention at all, so a mention merely observed for the
        // record still shows here.
        ObservedReviewMention? answeredMention = await AnsweredMentionAsync(session, details, cancellationToken);
        string? mentionCommentId = answeredMention?.CommentId ?? details.LatestMentionCommentId;
        if (mentionCommentId is not null)
        {
            string? mentionAuthorLogin = answeredMention?.CommentAuthorLogin ?? details.LatestMentionAuthorLogin;
            string? mentionBody = answeredMention?.CommentBody ?? details.LatestMentionBody;
            DateTimeOffset? mentionCreatedAt = answeredMention is not null
                ? answeredMention.CommentCreatedAt
                : details.LatestMentionCreatedAt;
            long? mentionCommentDatabaseId = answeredMention is not null
                ? answeredMention.CommentDatabaseId
                : details.LatestMentionCommentDatabaseId;

            // idea 2f079bcd, auto-pr-review's second trigger: the triggering comment's own id,
            // author and time, exactly what a review request's own PullRequestReviewAssignmentObserved
            // lets the External row above name for a request — this is the mention's equivalent,
            // always shown once any mention has ever been observed on this task, even after a later
            // one has replaced it as the "latest".
            string when = mentionCreatedAt is { } createdAt
                ? createdAt.ToLocalTime().ToString("g")
                : "an unrecorded time";
            // The reply id is shown only when the tagged comment was an inline review-comment-thread
            // reply — the one shape the REST reply endpoint's own in_reply_to accepts. Its absence is
            // itself the signal walk-pr-review-findings reads to know a plain issue comment (or the
            // pull request's own description) needs an ordinary comment instead (independent pre-PR
            // review, cycle 1, conformance lens: sending the comment id shown here to that endpoint
            // 404s, since it is the GraphQL node id, not the numeric REST id).
            string replyIdSuffix = mentionCommentDatabaseId is { } databaseId
                ? $", reply id {databaseId}"
                : string.Empty;
            // Two rows, because the comment's author and the login it tagged are different people
            // (a teammate's comment that tags someone else can attach to this task): one row under
            // one label reads as the author tagging this install, which is a claim only the tagged
            // login can back. An older node's event records no tagged login, which is said as
            // unrecorded, never filled in with this install's own.
            string? mentionTaggedLogin = answeredMention?.MentionedLogin ?? details.LatestMentionTaggedLogin;
            header.AddRow(
                "Comment by",
                $"{(mentionAuthorLogin ?? "unknown").EscapeMarkup()} at {when} "
                + $"[dim](comment {mentionCommentId.EscapeMarkup()}{replyIdSuffix.EscapeMarkup()})[/]");
            // The comment's own link, so the reply (an author's answer to the review is shown as a
            // row and never run) is one click from here. Sanitised and escaped like the body below,
            // since the url is stored text a mention row recorded verbatim.
            string? mentionUrl = answeredMention?.CommentUrl ?? details.LatestMentionUrl;
            if (mentionUrl.IsNotBlank())
            {
                header.AddRow("Comment link", ExternalText.OneLineMarkup(mentionUrl));
            }

            if (details.AnswersMentionOnly)
            {
                // Said as its own row because the objective names the comment's author but not what
                // does and does not run: this task never reviews the owner's own pull request.
                header.AddRow(
                    "Answers",
                    "this comment on your own pull request; only the drafted reply runs, never a review "
                    + "of your own work");
            }

            header.AddRow(
                "Tagged login",
                mentionTaggedLogin.IsNotBlank()
                    ? mentionTaggedLogin.EscapeMarkup()
                    : "[dim]not recorded (the node that observed it predates this field)[/]");
            if (mentionBody.IsNotBlank())
            {
                // Bounded, unlike ExternalText.OneLineMarkup alone: a mentioning comment is
                // externally authored and free to carry no newline at all, and this row's own
                // sibling in PrReviewEngine's own park-reason quoting was found unbounded for the
                // identical reason (independent pre-PR review, cycle 1, adversarial lens) — the
                // class sweep for that finding, since this row quotes the same untrusted comment
                // body and was introduced by this same branch.
                string bounded = RelayedText.Truncate(mentionBody, MentionBodyMaxLength);
                header.AddRow(string.Empty, $"[dim]{ExternalText.OneLineMarkup(bounded)}[/]");
            }
        }

        if (details.Origin is { } origin)
        {
            // A mirror told apart from local work without anybody keeping a ledger (task: a
            // published task's GitHub issue carries the whole task record). Every value here is the
            // other install's, copied from the record once at adoption and never re-read, which the
            // row says outright — the ids mean nothing in this store and looking them up here would
            // find the wrong thing or nothing at all.
            header.AddRow("Origin", OriginMarkup(origin));
        }

        if (details.UntrackedAttested)
        {
            // Honest by construction: this row only ever appears when TaskPublished actually
            // carried the attestation, so a task that predates the policy or was published
            // under policy none — both of which leave the field false — never shows it.
            OwnerDetails? attester = details.UntrackedAttestedByOwnerId is { } attesterId
                ? await session.LoadAsync<OwnerDetails>(attesterId, cancellationToken)
                : null;
            string who = attester?.Name.EscapeMarkup() ?? "[dim]unknown[/]";
            string when = details.UntrackedAttestedAt is { } attestedAt
                ? attestedAt.ToLocalTime().ToString("g")
                : "an unrecorded time";
            header.AddRow("Backlog",
                $"[yellow]untracked by choice[/] [dim]— attested by {who} at {when}; no external item "
                + "was created for it at publish[/]");
        }
        else if (UnlinkedLinearRow(details, project) is { } unlinkedLinear)
        {
            header.AddRow("Backlog", unlinkedLinear);
        }

        if (details.PendingPublicationProvider is { } publishingTo)
        {
            header.AddRow("Publishing to", PublicationMarkup(details, publishingTo));
        }
        else if (details.PublicationOutcome.IsNotBlank() && details.ExternalReference.IsBlank())
        {
            // A publication that ended without a link is the case worth surfacing: the session
            // said something, and nothing came back through the gate, so the human is the one who
            // has to decide whether a card exists.
            header.AddRow("Publication", $"[yellow]{ExternalText.OneLineMarkup(details.PublicationOutcome)}[/]");
        }

        Guid? thisNodeId = details.LatestChallengeOutcome is not null || details.ChallengeRequested
            || details.RunningChallengeSessionId is not null
                ? await OrchestratorStatusCommand.ThisNodeIdAsync(session, cancellationToken)
                : null;
        OwnerDetails? challengeSkipper = details.ChallengeSkippedByOwnerId is { } skipperId
            ? await session.LoadAsync<OwnerDetails>(skipperId, cancellationToken)
            : null;
        // A plan on this node carrying the draft, and a plan's refinement sessions: the history of both is the task's own
        // record, so it prints on any node, while the plan itself exists only on the node it was started on.
        PlanDetails? livePlan = await TaskNextStep.LivePlanOfAsync(session, details.Id, cancellationToken);
        foreach ((string label, string markup) in ChallengeRows(
            details, project, thisNodeId, labels, challengeSkipper?.Name, carriedByLivePlan: livePlan is not null))
        {
            header.AddRow(label, markup);
        }

        if (livePlan is not null)
        {
            header.AddRow("Plan", PlanRowMarkup(livePlan, details.Id));
        }

        Guid? refinementNodeId = details.LatestRefinementOutcome is not null || details.RunningRefinementSessionId is not null
            ? thisNodeId ?? await OrchestratorStatusCommand.ThisNodeIdAsync(session, cancellationToken)
            : null;
        foreach ((string label, string markup) in RefinementRows(details, refinementNodeId, labels))
        {
            header.AddRow(label, markup);
        }

        foreach ((string label, string markup) in FeedbackStepRows(details, project))
        {
            header.AddRow(label, markup);
        }

        if (details.PendingJiraWriteId is not null)
        {
            header.AddRow("Jira write", JiraWriteMarkup(details));
        }

        if (details.PullRequestUrl.IsNotBlank())
        {
            header.AddRow("PR", $"[link]{details.PullRequestUrl.EscapeMarkup()}[/]");
        }

        if (details.DependencyFailureReason.IsNotBlank())
        {
            header.AddRow("Dependency", $"[red]{details.DependencyFailureReason.EscapeMarkup()}[/]");
        }

        if (LaunchNetworkRetryMarkup(details) is { } launchWait)
        {
            header.AddRow("Launch", launchWait);
        }

        // A reviewer's own lap (Decisions Log #149): open, or ended with the verdict it submitted.
        // Both rows are worth the space for the same reason: the whole deliverable of a pr-review
        // task is a review that lives on somebody else's pull request, so without this the task's
        // own screen could only say it closed, never what it said.
        if (details.ReviewLapOpen)
        {
            header.AddRow(
                "Review lap",
                "[blue]open[/] [dim]— " + (details.ReviewLapWorktreePath.IsNotBlank()
                    ? $"reading in {details.ReviewLapWorktreePath.EscapeMarkup()}; "
                    : "no checkout (--no-worktree); ")
                + $"ends at h9k pr approve {details.Id} or h9k pr request-changes {details.Id}[/]");
        }
        else if (details.ReviewerVerdict != ReviewerVerdict.Unknown)
        {
            header.AddRow("Review verdict", ReviewerVerdictMarkup(details));
        }

        if (details.RemoteStackedParentHoldReason.IsNotBlank())
        {
            header.AddRow("Stacked parent", $"[red]{details.RemoteStackedParentHoldReason.EscapeMarkup()}[/]");
        }

        // A failure the task has already moved on from — retried, resolved, or abandoned. While
        // it is still Failed the attention block above leads with the composed cause, so this
        // row exists for the history rather than for the ask. That suppression is only honest
        // because the cause is composed from this document's reason when the lifecycle row has
        // none (TaskStatusComposer.RecordedFailureReason); without it, hiding this row would
        // leave the screen claiming a failure nobody explained while holding the explanation.
        if (details.FailureReason.IsNotBlank() && details.State != TaskState.Failed)
        {
            header.AddRow("Earlier failure", $"[red]{details.FailureReason.EscapeMarkup()}[/]");
        }

        if (details.RetryReason.IsNotBlank())
        {
            string label = details.RetryReasonIsHandback ? "Handed back" : "Retried";
            header.AddRow(label, $"[yellow]{details.RetryReason.EscapeMarkup()}[/]");
        }

        if (details.ResolvedReason.IsNotBlank())
        {
            header.AddRow("Resolved", $"[green]{details.ResolvedReason.EscapeMarkup()}[/]");
        }

        if (details.AbandonedReason.IsNotBlank())
        {
            header.AddRow("Abandoned", $"[dim]{details.AbandonedReason.EscapeMarkup()}[/]");
        }

        AnsiConsole.Write(header);

        AnsiConsole.MarkupLine("\n[bold]Acceptance criteria[/]");
        if (details.AcceptanceCriteria.Count == 0)
        {
            AnsiConsole.MarkupLine(
                "  [dim]none yet — publishing requires at least one checkable criterion (PLAN.md §4)[/]");
        }

        foreach (string criterion in details.AcceptanceCriteria)
        {
            AnsiConsole.MarkupLine($"  • {criterion.EscapeMarkup()}");
        }

        bool hasOpenDependency = false;
        if (details.BlockedBy.Count > 0)
        {
            IReadOnlyList<TaskDependency> dependencies = await TaskDependencyQuery.LoadAsync(
                session, details.BlockedBy, cancellationToken);
            hasOpenDependency = TaskNextStep.HasOpenDependency(details, dependencies);
            // "Only at true closeout" is the whole rule for a plain edge (Decisions Log #34) and
            // stays the whole sentence on a task that declared no stack. A stacked task carries
            // exactly one edge that is met earlier, so keeping "only" there would contradict, in
            // the same breath, the mark this same screen prints beside that parent two lines down
            // ("waiting (stacked: met at Delivered)"). The exception is named as an exception
            // rather than appended to a rule that claims there are none.
            AnsiConsole.MarkupLine(details.StackedOnTaskId is null
                ? "\n[bold]Blocked by[/] [dim](met only at true closeout: the pull request merged)[/]"
                : "\n[bold]Blocked by[/] [dim](met at true closeout — the pull request merged — "
                  + "except the stacked edge below, which is met at Delivered)[/]");
            // Each blocker is named in the lifecycle vocabulary, not the persisted one
            // (Decisions Log #66). This is the one screen that explains the true-closeout rule,
            // so printing the raw state here would show a pushed-but-unmerged blocker as Done
            // beside the mark that says it is still holding this task back — the premature Done
            // the redesign exists to remove, on the screen least able to afford it.
            foreach (TaskDependency dependency in dependencies)
            {
                bool isStackParent = details.StackedOnTaskId == dependency.Id;
                AnsiConsole.MarkupLine(
                    $"  {TaskStatusComposer.DependencyMark(dependency, details.StackedOnTaskId)} "
                    + $"[dim]{TaskListCommand.ShortId(dependency.Id)}[/] "
                    + $"{ExternalText.OneLineMarkup(dependency.Objective)} "
                    + $"({TaskStatusComposer.State(dependency).Markup})"
                    + (isStackParent ? " [blue]— stacked on this[/]" : string.Empty));
            }

            // No unknown-blocker sentence here: this screen's "Waiting on" row already carries it
            // (PublishedFacts), and saying it under the list too printed it twice. The teammate
            // screen below has no such row, so it prints the sentence itself.

            // Recorded on the current claim's own TaskClaimed (task 8a56af78-h9k, extended by
            // task 0ac72cb8-h9k to h9k task drive's own claim too): a human warned about the
            // still-open blocker(s) above chose to claim this task anyway, either with
            // --acknowledge-unmet-dependencies or, per design ruling R7, relying on an
            // acknowledgment an earlier claim on this task already recorded (DependencyOverrideCarriedForward)
            // — the stream's own answer to "which acknowledgment did this claim rely on". Cleared
            // only when the claim is given back to run again (requeue, handback, retry, …) — left
            // set when the claim instead ends the task's story (complete, resolve, fail, abandon),
            // so this can still read true on a Done, Failed, or Abandoned task
            // (TaskDetails.DependencyOverrideAcknowledged's own doc comment).
            if (details.DependencyOverrideAcknowledged)
            {
                AnsiConsole.MarkupLine(details.DependencyOverrideCarriedForward
                    ? "  [yellow]Claimed deliberately despite the open blocker(s) above, relying on an "
                      + "acknowledgment an earlier claim on this task already recorded — nothing was asked "
                      + "again[/]"
                    : "  [yellow]Claimed deliberately despite the open blocker(s) above (h9k task drive or "
                      + "h9k task start --acknowledge-unmet-dependencies)[/]");
            }
        }

        await WriteRemoteStackedParentAsync(session, details, cancellationToken);

        if (details.HandoffNote.IsNotBlank())
        {
            // idea 202383dc, item 3: a note the holding node left for whoever holds this task next
            // — ahead of the agent context below, the same "ahead of the work prompt's own context"
            // placement the resuming prompt gives it (WorkPromptBuilder.Build).
            AnsiConsole.MarkupLine(
                "\n[bold]Handoff note[/] [dim](left by the previous holder for whoever holds this task next)[/]");
            AnsiConsole.WriteLine(ExternalText.ForTerminal(details.HandoffNote));
            string author = details.HandoffNoteAuthorNodeId is { } authorNodeId
                ? MemberLabelling.NodeText(authorNodeId, labels)
                : "an unrecorded node";
            string when = details.HandoffNoteAt is { } notedAt ? notedAt.ToLocalTime().ToString("g") : "an unrecorded time";
            AnsiConsole.MarkupLine($"  [dim]— {author.EscapeMarkup()} at {when}[/]");
        }

        if (details.TakenOverAt is { } takenOverAt)
        {
            // idea 202383dc, item 4: who, from whom, why, when — the whole point of the audit
            // trail a forced take leaves behind.
            string from = details.TakenOverFromNodeId is { } fromNodeId
                ? MemberLabelling.NodeText(fromNodeId, labels)
                : "no recorded previous holder";
            string by = TakenOverByLabel(details.TakenOverByOwnerId, details.TakenOverByOwnerRootFingerprint, labels);
            AnsiConsole.MarkupLine(
                $"\n[bold]Taken over[/] [dim](idea 202383dc, item 4 — a forced h9k task take --force)[/]");
            AnsiConsole.MarkupLine(
                $"  [yellow]From {from.EscapeMarkup()}, by {by.EscapeMarkup()}, at {takenOverAt.ToLocalTime():g}[/]");
            if (details.TakenOverReason.IsNotBlank())
            {
                AnsiConsole.MarkupLine($"  [dim]Reason: {details.TakenOverReason.EscapeMarkup()}[/]");
            }
        }

        foreach (TrackerAssignmentReassigned reassigned in details.TrackerReassignments)
        {
            AnsiConsole.MarkupLine($"\n[bold]Tracker item reassigned[/] [dim](confirmed at a terminal)[/]");
            AnsiConsole.MarkupLine(ReassignmentMarkup(reassigned));
        }

        if (details.LessonPick is { } lessonPick)
        {
            AnsiConsole.MarkupLine($"\n[bold]Lesson pick[/] [dim](the small session that chooses which lessons this task's prompts carry)[/]");
            foreach (string line in LessonPickLines(lessonPick))
            {
                AnsiConsole.MarkupLine(line.EscapeMarkup());
            }
        }

        if (details.NotePromotion is { } notePromotion)
        {
            AnsiConsole.MarkupLine($"\n[bold]Note promotion[/] [dim](the small closeout session that decides whether one of this task's notes becomes a lesson)[/]");
            foreach (string line in NotePromotionLines(notePromotion))
            {
                AnsiConsole.MarkupLine(line.EscapeMarkup());
            }
        }

        if (details.PendingTakeRequestedAt is { } pendingAt)
        {
            // idea 202383dc, item 5: a cooperative take request nothing has answered yet — either
            // parked for this node's own human (take-policy ask) or simply still queued for a
            // sweep to send/answer it. Neutral wording since h9k task show is read from either
            // side: the holder deciding whether to grant/refuse, or the requester checking whether
            // it is time to --force.
            int takeTimeoutMinutes = project?.TakeTimeoutMinutes ?? TaskTakeCommand.DefaultTakeTimeoutMinutes;
            bool overdue = CooperativeTakeAttention.IsOverdue(pendingAt, takeTimeoutMinutes, DateTimeOffset.UtcNow);
            AnsiConsole.MarkupLine("\n[bold]Take requested[/] [dim](idea 202383dc, item 5 — a cooperative h9k task take)[/]");
            AnsiConsole.MarkupLine(
                $"  [yellow]By {MemberLabelling.NodeMarkup(details.PendingTakeRequestedByNodeId!.Value, labels)}, "
                + $"at {pendingAt.ToLocalTime():g}[/]");
            AnsiConsole.MarkupLine($"  [dim]Reason: {details.PendingTakeReason.EscapeMarkup()}[/]");
            AnsiConsole.MarkupLine(CooperativeTakeAttention.ComposeTaskShowLine(
                details.Id.ToString(), overdue, takeTimeoutMinutes,
                forceApplies: await ForceTakeAppliesAsync(session, details.Id, cancellationToken)));
        }
        else if (await FindOwnUnansweredAskAsync(session, details.Id, cancellationToken) is { } ownAsk
            && !CooperativeTakeAttention.IsResolvedByDomainStream(details.LastGrantedAt, details.LastTakeRefusedAt, ownAsk.RequestedAt))
        {
            // A holder that never received or never processed the request at all leaves
            // PendingTakeRequestedAt null forever — TaskTakeRequested is only ever appended on the
            // holder's own stream, so this node has nothing to read back until the holder actually
            // acts. This node's own outbox already knows it asked, though, independent of any reply
            // (independent pre-PR review, cycle 5, adversarial lens, medium — the same gap
            // h9k status's own WriteCooperativeTakeAsync closes with PendingOwnAskLookup). The
            // domain-stream check alongside it (self-review, this branch) covers the case where a
            // grant or refusal already replicated onto this task's own stream even though the
            // separate message-layer reply this node is watching for has not — two independent
            // replication paths with no ordering guarantee relative to each other, so the message
            // layer alone answering "no reply yet" is not enough to call this still outstanding.
            int takeTimeoutMinutes = project?.TakeTimeoutMinutes ?? TaskTakeCommand.DefaultTakeTimeoutMinutes;
            bool overdue = CooperativeTakeAttention.IsOverdue(ownAsk.RequestedAt, takeTimeoutMinutes, DateTimeOffset.UtcNow);
            AnsiConsole.MarkupLine(
                "\n[bold]Take requested[/] [dim](idea 202383dc, item 5 — this node's own cooperative h9k task "
                + "take, not yet answered)[/]");
            AnsiConsole.MarkupLine(
                $"  [yellow]Asked at {ownAsk.RequestedAt.ToLocalTime():g} — no reply recorded on this node yet[/]");
            AnsiConsole.MarkupLine($"  [dim]Reason: {ownAsk.Reason.EscapeMarkup()}[/]");
            AnsiConsole.MarkupLine(CooperativeTakeAttention.ComposeTaskShowLine(
                details.Id.ToString(), overdue, takeTimeoutMinutes,
                forceApplies: await ForceTakeAppliesAsync(session, details.Id, cancellationToken)));
        }
        // Whichever of these two "last" provenance fields is actually the more recent answer:
        // neither is ever cleared once set, so an older grant would otherwise permanently hide a
        // newer refusal reached through a later request (independent pre-PR review, cycle 1,
        // conformance lens).
        else if (details.LastGrantedAt is { } grantedAt
            && grantedAt >= (details.LastTakeRefusedAt ?? DateTimeOffset.MinValue))
        {
            string to = GrantedToOwnerMarkup(details.LastGrantedToOwnerId, details.LastGrantedToOwnerFingerprint, labels);
            AnsiConsole.MarkupLine(
                $"\n[dim]Take granted (idea 202383dc, item 5) to owner {to} "
                + $"at {grantedAt.ToLocalTime():g}.[/]");
        }
        else if (details.LastTakeRefusedAt is { } refusedAt)
        {
            AnsiConsole.MarkupLine(
                $"\n[dim]Take refused (idea 202383dc, item 5) at {refusedAt.ToLocalTime():g} — "
                + $"{details.LastTakeRefusedReason.EscapeMarkup()}[/]");
        }

        if (details.AgentContext.IsNotBlank())
        {
            // Agent context is the one field on a task that can arrive from outside the machine:
            // since adoption (PLAN.md §3.1a) it may be an issue body written by anyone who can
            // file an issue. The agent reads that text out of a prompt, where an escape sequence
            // is inert; a human reads it out of a terminal, where it is not.
            AnsiConsole.MarkupLine("\n[bold]Agent context[/]");
            AnsiConsole.WriteLine(ExternalText.ForTerminal(details.AgentContext));
        }

        await WriteStartingContextAsync(session, details, cancellationToken);

        if (details.Conversation.Count > 0)
        {
            // A question is written by the agent, which has just read an issue body it was told
            // to treat as quoted source (WorkItemContext.Compose) and to quote back when it
            // summarises. Relaying is exactly how adopted text arrives here, so the same rule
            // covers it: escaping Spectre's syntax leaves the terminal's own untouched.
            AnsiConsole.MarkupLine("\n[bold]Conversation[/]");
            foreach (TaskQuestion question in details.Conversation)
            {
                AnsiConsole.MarkupLine(
                    $"  [yellow]Q[/] {ExternalText.OneLineMarkup(question.Question)} [dim]({question.AskedAt:g})[/]");
                if (question.Answer.IsNotBlank())
                {
                    AnsiConsole.MarkupLine(
                        $"  [green]A[/] {ExternalText.OneLineMarkup(question.Answer)} [dim]({question.AnsweredAt:g})[/]");
                }
            }
        }

        IReadOnlyList<RunListItem> runs = await session.Query<RunListItem>()
            .Where(r => r.TaskId == taskId)
            .OrderBy(r => r.DispatchedAt)
            .ToListAsync(cancellationToken);
        if (runs.Count > 0)
        {
            // Loaded once for every run, not just the newest (task: h9k task show surfaces each
            // run's coordinates): the worktree path and branch never change after dispatch, so
            // this is the one read that answers both the table's new columns and the sessions
            // block below, rather than a per-row LoadAsync each.
            Dictionary<Guid, RunDetails> runDetailsById = (await session.LoadManyAsync<RunDetails>(
                cancellationToken, [.. runs.Select(r => r.Id)])).ToDictionary(r => r.Id);

            AnsiConsole.MarkupLine("\n[bold]Runs[/]");
            Table runsTable = new Table().Border(TableBorder.Rounded);
            runsTable.AddColumns("Run", "Gen", "State", "Model", "Stages", "Dispatched", "PR", "Gates");
            foreach (RunListItem run in runs)
            {
                // A run dispatched before the model chain existed recorded none; "-" says
                // unknown rather than naming a model the run may never have used.
                runsTable.AddRow(
                    $"[dim]{TaskListCommand.ShortId(run.Id)}[/]",
                    run.LeaseGeneration.ToString(),
                    run.State.Value.EscapeMarkup(),
                    (run.Model == AgentModel.Unknown ? "-" : run.Model.Value).EscapeMarkup(),
                    ReviewStageCompositionMarkup(run.ReviewStageComposition),
                    run.DispatchedAt.ToLocalTime().ToString("g").EscapeMarkup(),
                    (run.PullRequestUrl ?? "-").EscapeMarkup(),
                    FormatGateColumn(run));
            }

            AnsiConsole.Write(runsTable);
            await WriteCoordinatesAsync(session, runs, runDetailsById, cancellationToken);
            RunDetails? newestRun = runDetailsById.GetValueOrDefault(runs[^1].Id);
            WriteStartedCleanAfterBranchGone(newestRun);
            WriteReviewPersonas(newestRun);
            WritePermissionDenials(newestRun);
            WriteReviewScopeSeed(newestRun);
            WriteReviewOutcome(newestRun, labels);
            WriteReviewEndedByMerge(newestRun);
            WriteUnfixedFindings(newestRun);
            WriteRideAlongFindings(newestRun);
            WriteFixEscalation(newestRun);
            WriteBackgroundGateWait(newestRun);
            WriteSessionErrorRetries(newestRun);
            WriteUncommittedWorkRecovery(newestRun);

            // Not necessarily newestRun: a fallback supersedes the run it recorded the outcome
            // on within the same sweep that dispatches the follow-up, so the newest run by
            // dispatch order is routinely a different one that never carries this field at all
            // (independent pre-PR review, cycle 1, adversarial lens).
            RunDetails? mechanicalRebaseRun = runDetailsById.Values
                .Where(r => r.LastMechanicalRebaseAt is not null)
                .OrderByDescending(r => r.LastMechanicalRebaseAt)
                .FirstOrDefault();
            // Across every run, not just the newest: closeout observes the review on the run that
            // was watching the pull request and the fix lap parks its disagreement on the run
            // dispatched to answer it, so a reader who only saw the newest run would see one half
            // of the story (task: a changes-requested pull-request review from a human becomes a
            // fix lap). Ordered by dispatch, which is the order the laps happened in.
            RunDetails[] everyRun = [.. runs.Select(r => runDetailsById.GetValueOrDefault(r.Id)).OfType<RunDetails>()];
            WriteChangesRequestedReviews(everyRun);
            // Feedback from outside the project's roster that closeout is holding for the owner's go,
            // named by reviewer, kind, link and status and never quoted.
            foreach (string line in NonMemberFeedbackPane.ComposeTaskShowLines(details))
            {
                AnsiConsole.MarkupLine(line);
            }

            // Its own block, across every run for the same reason: a thread lap's park is the one
            // place the drafted words live, and the run that drafted them is not the run watching
            // the pull request (task: a review-feedback follow-up never answers a human reviewer
            // in the owner's name on its own).
            foreach (string line in ComposeHumanThreadReplyDrafts(everyRun))
            {
                AnsiConsole.MarkupLine(line);
            }

            foreach (string line in ComposeHeldReplies(everyRun, details.State == TaskState.Abandoned))
            {
                AnsiConsole.MarkupLine(line);
            }

            // Selected across every run rather than from the newest, for the reason the mechanical
            // rebase above it is: the retarget is recorded on the run that was watching the pull
            // request, and the replay dispatched in the same sweep supersedes that run immediately.
            RunDetails? stackedRetargetRun = runDetailsById.Values
                .Where(r => r.LastStackedRetargetAt is not null)
                .OrderByDescending(r => r.LastStackedRetargetAt)
                .FirstOrDefault();
            WriteStackedRetargetOutcome(stackedRetargetRun);
            WriteMechanicalRebaseOutcome(mechanicalRebaseRun);
            RunDetails? preFinalPassRebaseRun = runDetailsById.Values
                .Where(r => r.LastPreFinalPassRebaseAt is not null)
                .OrderByDescending(r => r.LastPreFinalPassRebaseAt)
                .FirstOrDefault();
            WritePreFinalPassRebaseOutcome(preFinalPassRebaseRun);
            RunDetails? autoMergeRun = runDetailsById.Values
                .Where(r => r.LastAutoMergeAttemptedAt is not null)
                .OrderByDescending(r => r.LastAutoMergeAttemptedAt)
                .FirstOrDefault();
            WriteAutoMergeOutcome(autoMergeRun);
            // Selected across every run the same defensive way as the outcomes above: the run
            // that observed the refusal need not be the run that later merged (task: a Copilot
            // review refused for quota is treated as review unavailable).
            RunDetails? copilotReviewUnavailableRun = runDetailsById.Values
                .Where(r => r.CopilotReviewUnavailableAt is not null)
                .OrderByDescending(r => r.CopilotReviewUnavailableAt)
                .FirstOrDefault();
            WriteCopilotReviewUnavailableOutcome(copilotReviewUnavailableRun);
            await WriteSessionsAsync(session, runs, runDetailsById, cancellationToken);
            await WriteGateDurationAnomaliesAsync(session, details.ProjectId, runs[^1], cancellationToken);
        }

        await WriteHandoffAsync(session, details, runs, cancellationToken);

        foreach (string line in TaskNextStep.Lines(
            details, hasOpenDependency, (project?.ChallengeRequirementSetting ?? ChallengeRequirement.Unrecorded).IsOn,
            livePlan?.Id))
        {
            AnsiConsole.MarkupLine(line);
        }

        return ExitCodes.Ok;
    }

    /// <summary>Which node the task is on (<see cref="TaskNodeStanding"/>), with its current run read so a now-speed review names the node that run is on.</summary>
    private static async Task<string> NodeStandingAsync(
        IQuerySession session, TaskDetails details, CancellationToken cancellationToken)
    {
        RunDetails? currentRun = details.CurrentRunId is { } runId
            ? await session.LoadAsync<RunDetails>(runId, cancellationToken)
            : null;
        return TaskNodeStanding.Describe(
            details.HolderNodeId, details.IsInteractiveClaim, details.State, currentRun, details.PlacedOnNodeId);
    }

    /// <summary>
    /// A teammate's task, in the words that are true for a reader who does not own it: its state
    /// word, its objective, who owns it (through <see cref="MemberLabelResolver"/>), what it was
    /// asked to do and what it is waiting on, and its runs. Left out on purpose are the phase and
    /// attention lines, the derived facts, every "Next:" hint and every lever: the cause and the
    /// summary were composed once, in the owner's voice, and replicated here, so on this screen
    /// their "you" is somebody else, and a command named beside them is a command the owner
    /// guards. The task commands refuse this viewer anyway; not printing the lever keeps the
    /// screen from offering what will be refused.
    /// </summary>
    private static async Task WriteTeammateTaskAsync(
        IQuerySession session, TaskDetails details, TaskStatusRow row, MemberLabelLookup labels,
        CancellationToken cancellationToken)
    {
        Table standing = new Table().Border(TableBorder.None).HideHeaders();
        standing.AddColumns("k", "v");
        standing.AddRow("[bold]State[/]", $"{row.StateMarkup} {StateGloss(row)}");
        AnsiConsole.Write(standing);

        Table header = new Table().Border(TableBorder.None).HideHeaders();
        header.AddColumns("k", "v");
        header.AddRow("[bold]Objective[/]", ExternalText.OneLineMarkup(details.Objective));
        header.AddRow("Type", details.Type.Value.EscapeMarkup());
        header.AddRow("Id", $"[dim]{details.Id}[/]");
        header.AddRow("Owner", row.TeammateOwner.IsBlank()
            ? "[dim]a teammate; this node cannot resolve which one[/]"
            : $"{ExternalText.OneLineMarkup(row.TeammateOwner)} [dim](a teammate)[/]");
        header.AddRow("Assigned to", await AssigneeMarkupAsync(session, details, labels, cancellationToken));
        header.AddRow("Node", (await NodeStandingAsync(session, details, cancellationToken)).EscapeMarkup());
        if (details.PullRequestUrl.IsNotBlank())
        {
            header.AddRow("PR", $"[link]{details.PullRequestUrl.EscapeMarkup()}[/]");
        }

        AnsiConsole.Write(header);

        AnsiConsole.MarkupLine("\n[bold]Acceptance criteria[/]");
        if (details.AcceptanceCriteria.Count == 0)
        {
            AnsiConsole.MarkupLine("  [dim]none recorded[/]");
        }

        foreach (string criterion in details.AcceptanceCriteria)
        {
            AnsiConsole.MarkupLine($"  • {criterion.EscapeMarkup()}");
        }

        if (details.BlockedBy.Count > 0)
        {
            IReadOnlyList<TaskDependency> dependencies = await TaskDependencyQuery.LoadAsync(
                session, details.BlockedBy, cancellationToken);
            AnsiConsole.MarkupLine("\n[bold]Blocked by[/]");
            foreach (TaskDependency dependency in dependencies)
            {
                AnsiConsole.MarkupLine(
                    $"  {TaskStatusComposer.DependencyMark(dependency, details.StackedOnTaskId)} "
                    + $"[dim]{TaskListCommand.ShortId(dependency.Id)}[/] "
                    + $"{ExternalText.OneLineMarkup(dependency.Objective)} "
                    + $"({TaskStatusComposer.State(dependency).Markup})");
            }

            WriteUnknownBlockers(details, dependencies);
        }

        IReadOnlyList<RunListItem> runs = await session.Query<RunListItem>()
            .Where(r => r.TaskId == details.Id)
            .OrderBy(r => r.DispatchedAt)
            .ToListAsync(cancellationToken);
        if (runs.Count > 0)
        {
            AnsiConsole.MarkupLine("\n[bold]Runs[/]");
            Table runsTable = new Table().Border(TableBorder.Rounded);
            runsTable.AddColumns("Run", "State", "Dispatched", "PR");
            foreach (RunListItem run in runs)
            {
                runsTable.AddRow(
                    $"[dim]{TaskListCommand.ShortId(run.Id)}[/]",
                    run.State.Value.EscapeMarkup(),
                    run.DispatchedAt.ToLocalTime().ToString("g").EscapeMarkup(),
                    (run.PullRequestUrl ?? "-").EscapeMarkup());
            }

            AnsiConsole.Write(runsTable);
        }

        AnsiConsole.MarkupLine(
            "\n[dim]This is a teammate's task, so only what is recorded about it is shown here: what "
            + "happens next is its owner's call.[/]");
    }

    /// <summary>
    /// The still-unmet blockers of a Blocked task that this node has no task for, under the list
    /// that could not name them (<see cref="UnknownBlocker"/>). The list loads only tasks this node
    /// has, so without this line such a blocker would simply be missing from it.
    /// </summary>
    private static void WriteUnknownBlockers(TaskDetails details, IReadOnlyList<TaskDependency> dependencies)
    {
        if (details.State != TaskState.Blocked)
        {
            return;
        }

        HashSet<Guid> known = [.. dependencies.Select(dependency => dependency.Id)];
        if (UnknownBlocker.Line(UnknownBlocker.Among(details.UnmetDependencies, known, details.DeadDependencies)) is { } line)
        {
            AnsiConsole.MarkupLine($"  [yellow]{line.EscapeMarkup()}[/]");
        }
    }

    /// <summary>
    /// A spike's own fields (task: a spike is a run, not a walk): kind, exit criterion, budget,
    /// verdict, and findings path once one exists — added to the header table right after Type.
    /// </summary>
    private static void WriteSpikeRows(Table header, TaskDetails details)
    {
        header.AddRow("Kind", details.SpikeKind == SpikeKind.Unknown
            ? "[yellow]none yet[/] [dim](required to publish — h9k task revise --kind <research|experiment|prototype>)[/]"
            : details.SpikeKind.Value.EscapeMarkup());
        header.AddRow("Exit criterion", details.ExitCriterion.IsBlank()
            ? "[yellow]none yet[/] [dim](required to publish — h9k task revise --exit-criterion <sentence>)[/]"
            : ExternalText.OneLineMarkup(details.ExitCriterion));
        header.AddRow("Budget", details.Constraints is { } budget
            ? $"max turns {budget.MaxTurns?.ToString() ?? "none"}, max tokens {budget.MaxTokens?.ToString() ?? "none"}, "
              + $"max wall clock {budget.MaxWallClock?.ToString() ?? "none"}"
            : "[dim]none — nothing is ever auto-killed[/]");
        if (details.SpikeVerdict != SpikeVerdict.Unknown)
        {
            string verdictMarkup = details.SpikeVerdict.Value switch
            {
                "Met" => "[green]met[/]",
                "NotMet" => "[red]not-met[/]",
                _ => "[yellow]budget-exhausted[/]",
            };
            header.AddRow("Verdict", details.SpikeVerdictReason.IsNotBlank()
                ? $"{verdictMarkup} — {ExternalText.OneLineMarkup(details.SpikeVerdictReason)}"
                : verdictMarkup);
        }

        if (details.SpikeFindingsPath.IsNotBlank())
        {
            header.AddRow("Findings", $"[dim]{details.SpikeFindingsPath.EscapeMarkup()}[/]");
        }
    }

    /// <summary>
    /// The three surfaces, first, in the order a reader asks them: where the work is, what the
    /// machinery is doing right now, and whether any of it is waiting on them (Decisions Log
    /// #66). Everything below this is reference material; this is the answer.
    /// <para>
    /// Backlog 36's per-task token accounting composes in here, beside the phase line, when it
    /// lands: the block is a list of labelled rows for exactly that reason.
    /// </para>
    /// </summary>
    private static void WriteStanding(TaskStatusRow? row, TaskDetails details, TaskPassage passage, MemberLabelLookup labels)
    {
        Table standing = new Table().Border(TableBorder.None).HideHeaders();
        standing.AddColumns("k", "v");

        // A task whose lifecycle row could not be composed still has a persisted state worth
        // printing; it says what it read rather than nothing at all.
        standing.AddRow("[bold]State[/]", row is null
            ? $"[dim]{details.State.Value.EscapeMarkup()}[/] [dim](no lifecycle row composed)[/]"
            : $"{row.StateMarkup} {StateGloss(row)}");

        if (row?.Phase.HasPhase == true)
        {
            standing.AddRow("[bold]Phase[/]", row.Phase.Markup);
        }

        if (row is { Facts.Count: > 0 })
        {
            // PublishedFacts.Compose states the queue-first marker and the pre-approval marker
            // wherever either is set, Published row or not (Decisions Log #127; task: a task can
            // be published pre-approved), so a non-Published row's Facts is whichever of those
            // markers apply — never only "Queue priority", which named just the first of the two
            // and misdescribed the row once pre-approval could appear here too (independent pre-PR
            // review, cycle 1, both lenses). "Waiting on" would misdescribe a task that is running,
            // done, or otherwise not actually waiting on anything.
            string label = row.State == LifecycleState.Published ? "Waiting on" : "Facts";
            standing.AddRow($"[bold]{label}[/]",
                string.Join(" [dim]·[/] ", row.Facts.Select(fact => $"[dim]{fact.EscapeMarkup()}[/]")));
        }

        if (row is { Attention.HasCause: true })
        {
            standing.AddRow(row.Attention.NeedsYou ? "[red bold]Needs you[/]" : "[dim]Waiting[/]",
                row.Attention.Markup);
        }

        AppendPassage(standing, passage, labels);

        AnsiConsole.Write(standing);
    }

    /// <summary>
    /// A task's passage in time (task: h9k task show tells a task's passage in time), one row per
    /// line so a reader's eye lands on it right under the phase line rather than after the whole
    /// context mountain below. Prints nothing at all when <paramref name="passage"/> has nothing
    /// to say yet — a Draft or Published task that has never been queued has no queued phase,
    /// no runs, and nothing else this section could honestly report.
    /// </summary>
    private static void AppendPassage(Table standing, TaskPassage passage, MemberLabelLookup labels)
    {
        List<string> lines = ComposePassageLines(passage, labels);
        if (lines.Count == 0)
        {
            return;
        }

        standing.AddRow("[bold]Passage[/]", lines[0]);
        foreach (string line in lines.Skip(1))
        {
            standing.AddRow(string.Empty, line);
        }
    }

    /// <summary>
    /// The passage section's own lines, composed rather than printed directly (the same split
    /// <see cref="ComposeChangesRequestedReviews"/> already uses) so what a reader sees is
    /// assertable without a terminal. Empty exactly when every field on <paramref name="passage"/>
    /// is <see cref="PassagePhase.NotApplicable"/>/zero/empty — nothing on the task has happened
    /// yet worth reporting a passage over.
    /// </summary>
    internal static List<string> ComposePassageLines(TaskPassage passage, MemberLabelLookup? labels = null)
    {
        bool reviewHasAnything = passage.Review.Cycles > 0 || passage.Review.FixSessions > 0
            || passage.Review.StillOpen || passage.Review.FixStillOpen;
        bool hasAnything = passage.Queued.Applicable || passage.Building.Applicable || passage.Gates.Applicable
            || reviewHasAnything || passage.Delivery.Applicable
            || passage.MergeWait.Applicable || passage.HumanWaits.Count > 0 || passage.ClaimToMerge.Applicable
            || passage.Laps.Count > 0 || passage.Sessions > 0 || passage.ReviewSkips is { Count: > 0 };
        if (!hasAnything)
        {
            return [];
        }

        List<string> clock = [];
        AddClause(clock, "queued", passage.Queued);
        AddClause(clock, "build", passage.Building);
        AddClause(clock, "gates", passage.Gates);

        List<string> review = [];
        if (reviewHasAnything)
        {
            string cycles = $"review {passage.Review.Cycles} cycle{(passage.Review.Cycles == 1 ? "" : "s")} "
                + $"{DurationFormat.Short(passage.Review.Elapsed)}{(passage.Review.StillOpen ? " so far" : string.Empty)}";
            // FixStillOpen alongside the completed count, the same reasoning reviewHasAnything
            // above already applies: a fix session mid-flight before its first
            // ReviewFixCompleted has FixSessions still 0, and gating on the count alone would
            // silently drop its own elapsed-so-far from this clause (class sweep off the
            // Cycles/StillOpen finding above — independent pre-PR review, cycle 1, both lenses).
            string fix = passage.Review.FixSessions > 0 || passage.Review.FixStillOpen
                ? $" ({passage.Review.FixSessions} fix session{(passage.Review.FixSessions == 1 ? "" : "s")} "
                  + $"{DurationFormat.Short(passage.Review.FixElapsed)}{(passage.Review.FixStillOpen ? " so far" : string.Empty)})"
                : string.Empty;
            review.Add(cycles + fix);
        }

        List<string> delivery = [];
        AddClause(delivery, "delivery", passage.Delivery);
        AddClause(delivery, "merge wait", passage.MergeWait);

        List<string> humanWaits = [.. passage.HumanWaits.Select(wait =>
            $"{HumanWaitLabel(wait.Kind)} {FormatPhaseValue(wait.Elapsed)}")];

        List<string> summary = [];
        AddClause(summary, "claim to merge", passage.ClaimToMerge);
        summary.Add(FormatLaps(passage.Laps));
        summary.Add($"sessions {passage.Sessions}");

        List<string> lines = [];
        if (clock.Count > 0)
        {
            lines.Add(string.Join(" [dim]·[/] ", clock));
        }

        lines.AddRange(review);
        if (delivery.Count > 0)
        {
            lines.Add(string.Join(" [dim]·[/] ", delivery));
        }

        // Who ran each phase, in plain words (idea 6e6d0200, Card 6): one row, not one per phase. Absent for
        // a pr-review task, which is never classified, and for a task with no phase to classify yet.
        if (passage.Classification?.Describe() is { } classified)
        {
            lines.Add(classified.EscapeMarkup());
        }

        lines.AddRange(humanWaits);
        lines.AddRange((passage.ReviewSkips ?? []).Select(skip => ComposeSkipPassageLine(skip, labels ?? MemberLabelLookup.Empty)));
        lines.Add(string.Join(" [dim]·[/] ", summary));

        return lines;
    }

    /// <summary>
    /// The passage line for a manual override: who skipped, what, and the reason (marked when the
    /// driving session wrote it) or the plain statement that none was given. Everything the record
    /// carries is escaped, since the reason is free text from a person or a session.
    /// </summary>
    internal static string ComposeSkipPassageLine(ReviewSkipRecord skip, MemberLabelLookup labels) =>
        $"[yellow]skipped to PR[/] by {ExternalText.OneLineMarkup(skip.Who(labels))} at "
        + $"{skip.SkippedAt.ToLocalTime().ToString("g").EscapeMarkup()}: skipped {ExternalText.OneLineMarkup(skip.SkippedText)}; "
        + SkipReasonMarkup(skip);

    /// <summary>The reason clause shared by every task show rendering of an override.</summary>
    internal static string SkipReasonMarkup(ReviewSkipRecord skip) =>
        !skip.HasReason
            ? $"[dim]{ReviewSkipRecord.NoReasonGiven}[/]"
            : skip.ReasonByAgent
                ? $"reason ({ReviewSkipRecord.AgentWrittenMarker}): {ExternalText.OneLineMarkup(skip.Reason)}"
                : $"reason: {ExternalText.OneLineMarkup(skip.Reason)}";

    private static void AddClause(List<string> clauses, string label, PassagePhase phase)
    {
        string? value = FormatPhaseOrNull(phase);
        if (value is not null)
        {
            clauses.Add($"{label} {value}");
        }
    }

    private static string? FormatPhaseOrNull(PassagePhase phase) => phase.Applicable ? FormatPhaseValue(phase) : null;

    private static string FormatPhaseValue(PassagePhase phase) => phase.Elapsed is { } elapsed
        ? $"{DurationFormat.Short(elapsed)}{(phase.StillOpen ? " so far" : string.Empty)}"
        : "unknown";

    private static string HumanWaitLabel(HumanWaitKind kind) => kind switch
    {
        HumanWaitKind.ReviewPark => "parked for review",
        HumanWaitKind.CloseoutPark => "parked for closeout budget",
        HumanWaitKind.Question => "waited on your answer",
        HumanWaitKind.PendingExternalReview => "waited on the external review request",
        _ => "waited",
    };

    private static string FormatLaps(IReadOnlyList<LapKindCount> laps)
    {
        int total = laps.Sum(lap => lap.Count);
        if (total == 0)
        {
            return "laps 0";
        }

        string breakdown = string.Join(", ", laps.Select(lap => $"{LapKindLabel(lap.Kind)} {lap.Count}"));
        return $"laps {total} ({breakdown})";
    }

    private static string LapKindLabel(FollowUpKind kind) => kind switch
    {
        _ when kind == FollowUpKind.Rebase => "rebase",
        _ when kind == FollowUpKind.FailingChecks => "failing checks",
        _ when kind == FollowUpKind.ReviewRequestedChanges => "changes requested",
        _ when kind == FollowUpKind.StackReplay => "stack replay",
        _ => "review feedback",
    };

    /// <summary>
    /// What the lifecycle word means, spelled out once where there is room for it. The board has
    /// only the word; this screen can afford the sentence, and Delivered in particular is a new
    /// word that has to teach itself.
    /// </summary>
    internal static string StateGloss(TaskStatusRow row) => row.State.Word switch
    {
        "Draft" => "[dim](being developed; the dispatcher cannot see it)[/]",
        "Published" => "[dim](past the readiness gate; not working yet)[/]",
        "Working" => "[dim](a run owns it and has not pushed yet)[/]",
        "Delivered" => "[dim](pushed; the merge has not been observed)[/]",
        "Waiting" => "[dim](a pr-review task watching its pull request to move; the closeout watcher polls it)[/]",
        "Done" => $"[dim](true closeout: {DoneReason(row.Type, row.PullRequestUrl)})[/]",
        "Failed" => "[dim](a waypoint, not an ending — log #27)[/]",
        "Archived" => "[dim](walked away from)[/]",
        "HeldElsewhere" => "[dim](a Claimed task another node currently holds)[/]",
        _ => "[dim](this build does not recognize the recorded state)[/]",
    };

    /// <summary>
    /// What true closeout actually observed for a Done task — the wording follows the closeout
    /// cause, not the task type alone. A pr-review task never opens a pull request of its own
    /// (Decisions Log #99): its Done means the owner delivered the review verdict (<c>h9k review
    /// resolve --merge-ready</c>), and no merge was ever watched for it, even though
    /// <c>PrReviewEngine.FinalizeAsync</c> records the reviewed pull request's URL on the same
    /// task (Windows field report item 12, 2026-09-03: a pr-review task rendered "the merge was
    /// observed" while the pull request it reviewed sat open). Every other task type reaches
    /// Done by one of two doors <see cref="TaskStatusComposer.Closed"/> already discriminates:
    /// pushed and merged (or its run completed), or closed by hand with no pull request ever
    /// opened — and only the first of those is a merge anyone observed. A blank
    /// <paramref name="pullRequestUrl"/> is that second door: the platform's
    /// never-guess-at-unobserved-facts rule applies to this ledger's prose exactly as it does to
    /// its data.
    /// </summary>
    internal static string DoneReason(TaskType taskType, string pullRequestUrl) => taskType switch
    {
        _ when taskType == TaskType.PrReview => "the review was delivered",
        _ when pullRequestUrl.IsBlank() => "the task was closed with no pull request to watch",
        _ => "the merge was observed",
    };

    /// <summary>
    /// This run's opening Discovery cycle scope seed (task: a lap reviews only what it changed) —
    /// the pull request head the previous run pushed, observed by closeout when it reopened this
    /// lap's task for a ReviewFeedback or FailingChecks follow-up. Null, and nothing renders, for a
    /// fresh run, a Rebase follow-up (excluded, unchanged), a manual h9k pr resolve reopen, or a run
    /// dispatched before this field existed — in every one of those cases the opening cycle read
    /// the full branch and there is nothing to say here.
    /// <para>
    /// A seed being recorded is not the same as it having applied (independent pre-PR review,
    /// cycle 1 conformance and adversarial findings): <c>ReviewEngine.ResolveOpeningDiscoverySinceShaAsync</c>
    /// re-verifies the seed against the worktree at dispatch time and silently degrades to a full
    /// read when a history rewrite — the mandated fixup-and-autosquash rebase among them — leaves it
    /// no longer an ancestor of HEAD. <see cref="RunDetails.OpeningReviewSinceShaApplied"/> is what
    /// the opening cycle actually used, so this renders that observation rather than the dispatch-time
    /// intent — never a fact about the review that was never observed.
    /// </para>
    /// </summary>
    private static void WriteReviewScopeSeed(RunDetails? run)
    {
        if (run is not { OpeningReviewSinceSha: { } sinceSha })
        {
            return;
        }

        if (run.OpeningReviewSinceShaApplied is { } appliedSha)
        {
            AnsiConsole.MarkupLine(
                $"\n[bold]Review scope[/]  opening cycle scoped to changes since "
                + $"[dim]{appliedSha.EscapeMarkup()}[/] [dim]— the pull request head the previous run "
                + "pushed, observed when this lap's task reopened[/]");
            return;
        }

        if (run.ReviewCycle < 1)
        {
            // The opening cycle has not dispatched yet — nothing observed to report either way,
            // so say nothing rather than assert a scoping (or a degrade) nobody has seen happen.
            return;
        }

        AnsiConsole.MarkupLine(
            $"\n[bold]Review scope[/]  seeded to changes since [dim]{sinceSha.EscapeMarkup()}[/], but the "
            + "[dim]seed no longer resolved against the worktree when the opening cycle dispatched — it read "
            + "the full branch instead[/]");
    }

    /// <summary>
    /// Which review personas this pull request was read through and where each one got to (idea
    /// b9b09779, piece 1). Read off what the run recorded at dispatch and as it went, never
    /// re-derived from the persona registry: a persona registered since must not change what an
    /// already-finished run is said to have done.
    /// <para>
    /// Silent for every run that recorded no selection — a run of any other task type, and every
    /// pr-review run written before personas existed, which ran the engineer's review and had no
    /// second possibility to report.
    /// </para>
    /// </summary>
    private static void WriteReviewPersonas(RunDetails? run)
    {
        if (run is null || run.PrReviewPersonasRequested.Count == 0)
        {
            return;
        }

        List<string> parts = [];
        foreach (ReviewPersona persona in ReviewPersona.All)
        {
            bool ran = run.PrReviewPersonasRan.Contains(persona);
            bool skipped = run.PrReviewPersonasSkipped.Contains(persona);
            if (!ran && !skipped)
            {
                continue;
            }

            string state = ReviewPersonaState(persona, run, skipped);
            parts.Add($"{persona.Value.EscapeMarkup()} {state}");
        }

        if (parts.Count == 0)
        {
            // Nothing this build recognizes, which a stream written by a later one could hold.
            // An empty row would claim a selection nobody could read, so say nothing instead.
            return;
        }

        AnsiConsole.MarkupLine($"\n[bold]Review personas[/]  {string.Join(" · ", parts)}");
        if (run.PrReviewPersonasFellBackToEngineer)
        {
            // The identical two-reason collapse PrReviewEngine.ComposePersonaSectionsAsync's own
            // opening paragraph disambiguates, and for the identical reason: a fallback caused
            // entirely by a fork skip must not blame a missing prompt, which is false there and
            // contradicts the per-persona "skipped — fork head" row printed just above
            // (independent pre-PR review, cycle 1, both lenses).
            AnsiConsole.MarkupLine(run.PrReviewForkSkippedPersonas.Count > 0
                ? "[dim]  Every declared persona was skipped because this pull request's head sits on a "
                  + "fork, so the engineer's review ran in their place rather than leaving the pull "
                  + "request unreviewed.[/]"
                : "[dim]  None of the declared personas has a review prompt registered yet, so the "
                  + "engineer's review ran in their place rather than leaving the pull request unreviewed.[/]");
        }
    }

    /// <summary>
    /// One persona's own row in the "Review personas" line — extracted out of
    /// <see cref="WriteReviewPersonas"/> so the three skip reasons (fork head, docs-only, no
    /// review prompt registered) are a unit test rather than only an integration one, the same
    /// split this file's own <see cref="AssigneeMarkup"/> already uses. A persona whose session
    /// died is named as failed rather than dropped or quietly counted among the reports that are
    /// in. A persona with neither a report nor a recorded failure is only "running" while the run
    /// still is: the engineer's own session dying is fatal to the whole run, which fails it
    /// without recording a persona failure (that event is for the non-fatal personas), so reading
    /// the absence as "running" left a terminal run claiming a live session indefinitely
    /// (independent pre-PR review, cycle 1).
    /// </summary>
    internal static string ReviewPersonaState(ReviewPersona persona, RunDetails run, bool skipped)
    {
        string? failure = run.PrReviewPersonaSessionFailures.Values
            .Where(entry => entry.Persona == persona)
            .Select(entry => entry.Reason)
            .FirstOrDefault();
        return skipped
            ? run.PrReviewForkSkippedPersonas.Contains(persona)
                ? "[yellow]skipped — fork head[/]"
                : run.PrReviewDocsOnlySkippedPersonas.Contains(persona)
                    ? "[yellow]skipped — every changed path is docs-only[/]"
                    : "[yellow]skipped — no review prompt registered yet[/]"
            : failure is not null ? $"[red]failed[/] [dim]— {ExternalText.OneLineMarkup(failure)}[/]"
            : run.PrReviewPersonasReported.Contains(persona) ? "[green]report in[/]"
            : run.State.IsTerminal ? "[red]no report[/] [dim]— the run ended first[/]"
            : "[blue]running[/]";
    }

    /// <summary>
    /// Every tool a pr-review session's own real permission file refused (security review idea
    /// 6be68ee2, process-injection finding 1) — named so a reader can tell the allow list is
    /// missing something a session genuinely reached for, which is also how it grows by evidence.
    /// Silent for a run that recorded none, which is nearly every run: an ordinary build session
    /// never launches under this file, and a pr-review session whose allow list already covered
    /// everything it needed reports nothing here either.
    /// </summary>
    private static void WritePermissionDenials(RunDetails? run)
    {
        if (run is null || run.PrReviewPermissionDenials.Count == 0)
        {
            return;
        }

        List<string> parts = [];
        foreach ((string slug, List<PermissionDenial> denials) in run.PrReviewPermissionDenials)
        {
            if (denials.Count == 0)
            {
                continue;
            }

            string tools = string.Join(", ", denials.Select(DescribeDenial));
            parts.Add($"{slug.EscapeMarkup()}: {tools}");
        }

        if (parts.Count == 0)
        {
            return;
        }

        AnsiConsole.MarkupLine($"\n[bold]Denied tools[/]  {string.Join(" · ", parts)}");
    }

    /// <summary>
    /// The size a denial's own tool input renders at in this listing — see
    /// <c>PrReviewEngine.DescribeDenial</c>'s identical constant and reasoning; this is the same
    /// evidence read back off the stream rather than off the findings report it also reaches.
    /// </summary>
    private const int MaxDeniedToolInputLength = 200;

    /// <summary>
    /// One denied tool, named alongside the input it carried — almost every denial that matters
    /// is a <c>Bash</c> call, and "Denied tools: Bash, Bash, Bash" tells nobody which command to
    /// add to the allow list (independent pre-PR review, cycle 1, conformance lens). Relayed
    /// through <see cref="RelayedText.OneLine"/> and <see cref="RelayedText.Truncate"/> and
    /// markup-escaped after, since the input is Claude Code's own report of what a possibly
    /// injected session asked for, not something this platform authored.
    /// </summary>
    private static string DescribeDenial(PermissionDenial denial) =>
        $"{denial.ToolName.EscapeMarkup()}"
        + $"({RelayedText.Truncate(RelayedText.OneLine(denial.ToolInput), MaxDeniedToolInputLength).EscapeMarkup()})";

    /// <summary>
    /// How the newest run's pre-PR review ended (Decisions Log #63). Merge-ready is one word for
    /// two different things, and this line is what keeps them apart: clean means a reviewer read
    /// the final tip and found nothing, while settled means the severity gate ended the loop
    /// over findings that were fixed but never read again, or routed away — to a draft bug task
    /// of their own, or folded into the project's standing sweep draft (Decisions Log #117).
    /// A reader deciding how much to trust a pull request should not have to dig through the run
    /// stream to learn which of those happened.
    /// <para>
    /// Silent whenever <see cref="WriteReviewEndedByMerge"/> has something to say instead: a cycle
    /// can conclude merge-ready (setting <see cref="RunDetails.LastReviewVerdict"/>) and then have
    /// its mandatory final pass short-circuited by a merge observed at the Settling boundary
    /// (task: a post-PR follow-up's review loop checks the pull request's merge state between
    /// passes) — a verdict this line would otherwise report alongside a line saying the loop never
    /// reached one on its own. <see cref="RunDetails.ReviewEndedByMergeAtCycle"/> having a value at
    /// all is what that short-circuit leaves behind, regardless of what the last cycle concluded.
    /// </para>
    /// </summary>
    private static void WriteReviewOutcome(RunDetails? run, MemberLabelLookup labels)
    {
        if (ComposeReviewOutcome(run, labels) is { } outcome)
        {
            AnsiConsole.MarkupLine($"\n[bold]Pre-PR review[/]  {outcome}");
        }
    }

    /// <summary>
    /// The outcome markup <see cref="WriteReviewOutcome"/> prints, composed rather than printed so
    /// what a reader sees is assertable without a terminal. Null where that line stays silent.
    /// An override reads from the event: who skipped, what was skipped, and the reason (marked when
    /// the driving session wrote it) or that none was given, never the unrecorded fallback.
    /// </summary>
    internal static string? ComposeReviewOutcome(RunDetails? run, MemberLabelLookup labels)
    {
        if (run is null || run.ReviewEndedByMergeAtCycle is not null || run.LastReviewVerdict != ReviewVerdict.MergeReady)
        {
            return null;
        }

        // A run whose review was already in flight before settlements existed recorded none, so
        // the line says merge-ready and stops rather than claiming a cleanliness nobody observed.
        return run.ReviewSettlement switch
        {
            var settlement when settlement == ReviewSettlement.Clean =>
                "[green]merge-ready (clean)[/] [dim]— a reviewer read the final diff and found nothing[/]",
            var settlement when settlement == ReviewSettlement.Settled =>
                $"[yellow]merge-ready (settled[/] [yellow]— {run.ReviewResidualsFixed} residual(s) fixed, "
                + $"{run.ReviewResidualsRouted} routed{RideAlongClause(run)}{UnfixedClause(run)}{UnroutedClause(run)})[/] "
                + "[dim]— the loop ended without a clean re-read[/]",
            var settlement when settlement == ReviewSettlement.Overridden && run.ReviewSkip is { } skip =>
                $"[yellow]merge-ready (skipped to PR by {ExternalText.OneLineMarkup(skip.Who(labels))})[/] "
                + $"[dim]— skipped {ExternalText.OneLineMarkup(skip.SkippedText)};[/] {SkipReasonMarkup(skip)}",
            var settlement when settlement == ReviewSettlement.Overridden =>
                "[yellow]merge-ready (skipped to PR)[/] [dim]— a manual override recorded on an earlier run of this task; this run resumed at the pull request open[/]",
            _ => "[green]merge-ready[/] [dim]— how it was reached was not recorded[/]",
        };
    }

    /// <summary>
    /// Whether the newest run's review loop ended not by settling but because its own pull
    /// request merged mid-review (task: a post-PR follow-up's review loop checks the pull
    /// request's merge state between passes) — a human merging under a live follow-up. Shown
    /// instead of <see cref="WriteReviewOutcome"/>'s line, never alongside it: this method's own
    /// guard is the one that decides which of the two shows, since a cycle that already concluded
    /// <see cref="ReviewVerdict.MergeReady"/> can still be short-circuited before its mandatory
    /// final pass — <see cref="RunDetails.ReviewEndedByMergeAtCycle"/> having a value always wins
    /// over whatever the last cycle's own verdict says.
    /// </summary>
    private static void WriteReviewEndedByMerge(RunDetails? run)
    {
        if (run is not { ReviewEndedByMergeAtCycle: { } cycle })
        {
            return;
        }

        string reLand = run.ReLandDraftTaskId is { } draftId
            ? $" [dim]— stranded commits saved and routed to draft task {TaskListCommand.ShortId(draftId)}[/]"
            : string.Empty;
        AnsiConsole.MarkupLine(
            $"\n[bold]Pre-PR review[/]  [yellow]ended — the pull request merged mid-review[/] "
            + $"[dim](cycle {cycle}, no further passes dispatched){reLand}[/]");
    }

    /// <summary>
    /// Whether the newest run's most recently dispatched fix session ran on the review role's
    /// model instead of the fix role's (task: a second fix round over the same findings) — shown
    /// regardless of where the review loop currently stands, since the escalation matters most
    /// while a human is deciding whether to trust a still-running loop, not only once it settles.
    /// De-escalation is automatic once the repeated findings clear, so this line simply stops
    /// appearing the next time the newest run's fix dispatch resolves the ordinary fix role.
    /// </summary>
    private static void WriteFixEscalation(RunDetails? run)
    {
        if (run is not { LastFixSessionEscalated: true })
        {
            return;
        }

        AnsiConsole.MarkupLine(
            $"\n[bold]Fix escalation[/]  [yellow]cycle {run.LastFixSessionEscalationCycle} dispatched on the review role's model[/] "
            + $"[dim]— {ExternalText.OneLineMarkup(run.LastFixSessionEscalationReason ?? "reason not recorded")}[/]");
    }

    /// <summary>
    /// The stage composition this run's own stream recorded at dispatch (task: the review
    /// pipeline's stage composition becomes configuration recorded per run) — dim for
    /// FullPipeline, the shape every run had before this setting existed, so an operator's eye is
    /// drawn only to a run that ran under something else.
    /// </summary>
    private static string ReviewStageCompositionMarkup(ReviewStageComposition composition) =>
        composition == ReviewStageComposition.FullPipeline
            ? "[dim]full[/]"
            : $"[yellow]{composition.Value.EscapeMarkup()}[/]";

    /// <summary>
    /// Names the most recent fix session ending on a pending background task explicitly (task: a
    /// headless build, fix, or recovery session never ends its turn while a gate it started is
    /// still running in the background) — the named outcome this task adds so a reader sees why
    /// the fix session left no resolution, rather than only the generic "(undeclared)" every other
    /// unmarked ending shares. The dirty tree it usually leaves behind, if any, is its own line
    /// just below (<see cref="WriteUncommittedWorkRecovery"/>).
    /// </summary>
    private static void WriteBackgroundGateWait(RunDetails? run)
    {
        if (run is not { LastFixEndedWaitingOnBackgroundGate: true })
        {
            return;
        }

        AnsiConsole.MarkupLine(
            "\n[bold]Fix session outcome[/]  [yellow]ended waiting on a background gate[/] "
            + "[dim]— its own final message named a background task the platform will never receive a result from[/]");
    }

    /// <summary>
    /// Every session-error retry the newest run recorded (task: a session that reports an error
    /// result is retried once in place) — a leg that reported a generic error and was
    /// redispatched fresh after a short backoff rather than failing the run outright. The
    /// outcome shown is inferred rather than tracked separately, off the run's own
    /// <see cref="RunDetails.FailureReason"/>: the plain "reported an error result" text is the
    /// one case where a retry's own resumed leg errored a second consecutive time and spent the
    /// run's one retry, while <see cref="RunDetails.ErrorResultRetryCouldNotResume"/> names the
    /// other failure shape apart — the retry's spawn itself never got the chance to run
    /// (missing docs, or the resume throwing) — rather than reporting it as the same "errored
    /// twice" outcome the agent never actually produced (independent pre-PR review, cycle 1,
    /// adversarial finding: AGENTS.md's "never guess at unobserved facts"). Anything else means
    /// at least one retried leg went on to complete normally.
    /// </summary>
    private static void WriteSessionErrorRetries(RunDetails? run)
    {
        if (run is not { SessionErrorRetries.Count: > 0 })
        {
            return;
        }

        string legs = string.Join(", ", run.SessionErrorRetries.Select(SessionErrorRetryLabel));
        string reason = run.FailureReason ?? string.Empty;
        string outcome = run.State != RunState.Failed
            ? "[green]recovered[/]"
            : reason == RunDetails.ErrorResultRetryCouldNotResume
                ? "[red]the retry itself could not be resumed — the run failed[/]"
                : reason.Contains("reported an error result", StringComparison.OrdinalIgnoreCase)
                    ? "[red]a retry still errored a second time — the run failed[/]"
                    : "[green]recovered[/]";

        AnsiConsole.MarkupLine(
            $"\n[bold]Session error retries[/]  {run.SessionErrorRetries.Count} ({legs.EscapeMarkup()}) {outcome}");
    }

    /// <summary>
    /// Every automatic uncommitted-work recovery the newest run has gotten (task: when a session
    /// ends with finished work uncommitted, the daemon recovers on its own) — a commit-only
    /// session spawned onto the retained worktree before the run was allowed to fail on a dirty
    /// tree, at most one per leg (task: a headless build, fix, or recovery session never ends its
    /// turn while a gate it started is still running in the background — a run's build leg
    /// spending its own attempt must not read as the whole run having spent its only one). The
    /// outcome is read from each recovery's own recorded verdict — a fresh re-detection of the
    /// worktree, taken at the time that recovery session ended, never inferred from whatever the
    /// run's own state happens to be by the time this renders: a run that recovered cleanly can
    /// still fail later for an unrelated reason (a downstream gate, a push refusal), and reading
    /// that as "the recovery also ended dirty" would be false (independent pre-PR review, cycle 1,
    /// both lenses). A null <see cref="UncommittedWorkRecoveryRecord.RecoveredCleanly"/> is
    /// ambiguous on its own — it is also what a completed recovery records when its own
    /// re-detection could not read `git status` — so this reads <see cref="UncommittedWorkRecoveryRecord.CompletedAt"/>
    /// too, to tell "not finished yet" apart from "finished, but genuinely unobservable" rather than
    /// rendering both as "outcome not yet recorded" (independent pre-PR review, cycle 3, conformance
    /// finding). <see cref="UncommittedWorkRecoveryRecord.DiscardedFiles"/> also gets its own
    /// wording on a false verdict: the tree can read perfectly clean and still be a discard, when
    /// a stranded file was reverted or deleted rather than committed, so "still did not leave the
    /// tree clean" would misstate what was actually observed (independent pre-PR review, cycle 3,
    /// adversarial finding).
    /// </summary>
    private static void WriteUncommittedWorkRecovery(RunDetails? run)
    {
        if (run is not { UncommittedWorkRecoveries.Count: > 0 })
        {
            return;
        }

        foreach (UncommittedWorkRecoveryRecord recovery in run.UncommittedWorkRecoveries)
        {
            string outcome = recovery switch
            {
                { RecoveredCleanly: true } => "[green]recovered — the run reached its gates[/]",
                { RecoveredCleanly: false, DiscardedFiles.Count: > 0 } =>
                    "[red]discarded stranded work rather than committing it[/]",
                { RecoveredCleanly: false } => "[red]still did not leave the tree clean[/]",
                { CompletedAt: null } => "[yellow]outcome not yet recorded[/]",
                _ => "[yellow]recovery finished, but its own re-check could not read the worktree — outcome unknown[/]",
            };
            string legLabel = LegLabel(recovery.Leg) is { } label ? $" ({label})" : string.Empty;

            AnsiConsole.MarkupLine(
                $"\n[bold]Uncommitted-work recovery[/]{legLabel.EscapeMarkup()}  attempted {recovery.AttemptedAt.ToLocalTime():g} "
                + $"({recovery.StrandedFiles.Count} file(s)) {outcome}");

            if (recovery.DiscardedFiles.Count > 0)
            {
                AnsiConsole.MarkupLine(
                    $"  [red]discarded rather than committed:[/] {string.Join(", ", recovery.DiscardedFiles).EscapeMarkup()}");
            }
        }
    }

    /// <summary>
    /// The run meant to resume a branch and found it on neither side, so it started over from the
    /// base branch (<c>RunStartedCleanAfterBranchGone</c>, #234). Said out loud
    /// because everything else on this screen — the task's own retry, the previous run's recorded
    /// branch — reads as though the work carried forward, and it did not. Normally there is
    /// nothing here and this prints nothing.
    /// </summary>
    private static void WriteStartedCleanAfterBranchGone(RunDetails? run)
    {
        if (run?.StartedCleanAfterGoneBranch is not { } goneBranch)
        {
            return;
        }

        string whose = run.StartedCleanAfterGoneBranchWasForeignNodes
            ? "another node's run built it and never pushed it, so nothing of that work reached this node"
            : "an earlier attempt's artifacts are gone";
        AnsiConsole.MarkupLine(
            $"\n[bold]Started clean[/]  [yellow]branch {goneBranch.EscapeMarkup()} could not be resumed[/] "
            + $"[dim]({whose})[/]");
        AnsiConsole.MarkupLine(
            $"  [dim]cut fresh from {(run.StartedCleanFromBaseBranch ?? "the base branch").EscapeMarkup()}; "
            + $"{(run.StartedCleanAfterGoneBranchReason ?? "no reason recorded").EscapeMarkup()}[/]");
    }

    private static string SessionErrorRetryLabel(SessionErrorRetryRecord retry)
    {
        string label = LegLabel(retry.Leg)
            ?? (retry.Lens is { } lens && lens != ReviewLens.Unknown
                ? $"{lens.Value.ToLowerInvariant()} review pass"
                : "review pass");
        return retry.Cycle is { } cycle ? $"{label} (cycle {cycle})" : label;
    }

    /// <summary>
    /// The human label for a <see cref="RunSessionLeg"/> shared between
    /// <see cref="SessionErrorRetryLabel"/> and <see cref="WriteUncommittedWorkRecovery"/> — the
    /// two renderers that name which leg a run event belongs to. Null for
    /// <see cref="RunSessionLeg.ReviewPass"/> and <see cref="RunSessionLeg.Unknown"/>: a review
    /// pass names itself by lens instead (<see cref="SessionErrorRetryLabel"/>'s own fallback),
    /// and Unknown is what a pre-this-field stream reads as (<see cref="UncommittedWorkRecoveryRecord"/>'s
    /// own doc) — a caller decides what "no leg recorded" should say rather than this guessing one.
    /// </summary>
    private static string? LegLabel(RunSessionLeg leg) =>
        leg == RunSessionLeg.Build
            ? "build session"
            : leg == RunSessionLeg.Fix
                ? "fix session"
                : leg == RunSessionLeg.HumanResolvedFix
                    ? "human-resolved fix session"
                    : leg == RunSessionLeg.RebaseRecovery
                        ? "rebase-recovery session"
                        : leg == RunSessionLeg.SettlingGateRepair
                            ? "Settling-gate repair session"
                            : null;

    /// <summary>
    /// Every changes-requested review this task's pull request has taken, and what each fix lap
    /// did about it (task: a changes-requested pull-request review from a human becomes a fix
    /// lap): who asked, when, how many findings, and — under the review a disagreement names —
    /// what the lap could not accept, what it would have said, and whether the implementer has
    /// sent it yet. One row per review rather than per observation of it, since a review a lap
    /// did not satisfy is read again by the next sweep.
    /// <para>
    /// A disagreement that named no review is rendered unattributed rather than filed under
    /// whichever review happened to be first: a lap can answer more than one reviewer, and the
    /// pairing is only a fact when the session stated it (AGENTS.md's never-guess rule).
    /// </para>
    /// </summary>
    private static void WriteChangesRequestedReviews(IReadOnlyList<RunDetails> runs)
    {
        foreach (string line in ComposeChangesRequestedReviews(runs))
        {
            AnsiConsole.MarkupLine(line);
        }
    }

    /// <summary>
    /// The block's markup lines, composed rather than printed, so what a reader sees is assertable
    /// (test: changes-requested rendering coverage) — the same split every pure rendering helper on
    /// this command already uses (<see cref="DoneReason"/>, <see cref="StateGloss"/>). Empty when
    /// this task has never taken a changes-requested review, which is what makes the block absent
    /// rather than an empty heading.
    /// <para>
    /// Every outside string — a reviewer's login, their prose, the drafted reply — goes through
    /// <see cref="ExternalText.OneLineMarkup"/>, which is what keeps a reviewer's stray bracket
    /// from being read as Spectre markup.
    /// </para>
    /// </summary>
    internal static IReadOnlyList<string> ComposeChangesRequestedReviews(IReadOnlyList<RunDetails> runs)
    {
        List<ChangesRequestedReviewObservation> observations =
            [.. runs.SelectMany(run => run.ChangesRequestedReviewObservations)];
        List<ReviewDisagreement> disagreements = [.. runs.SelectMany(run => run.ChangesRequestedDisagreements)];
        List<ReviewDisagreementReplyDirection> directions =
            [.. runs.SelectMany(run => run.ChangesRequestedReplyDirections)];
        if (observations.Count == 0 && disagreements.Count == 0)
        {
            return [];
        }

        List<string> lines = ["\n[bold]Changes-requested reviews[/]"];
        // One row per review, not per observation: the review's own url is the obstruction identity
        // closeout keys on (CloseoutEngine.ObstructionKey), so a lap that pushed nothing the
        // reviewer accepted leaves the next sweep re-reading the identical url and appending a
        // second PullRequestChangesRequested. Rendering per observation printed that review twice,
        // each row repeating the same parked disagreement underneath — the disagreements key on the
        // url, not on which sweep saw it (independent pre-PR review, cycle 1, adversarial lens).
        // Grouped by url, with the earliest read's facts on the row and the later reads counted
        // beside them: that a reviewer's review was still standing after a lap is a fact of this
        // task's history, and duplicate rows stated it by accident rather than saying it. An
        // observation whose url the provider never reported groups with nothing — two reviews
        // nobody can name are not thereby the same review (AGENTS.md's never-guess rule), so each
        // keeps its own row exactly as it had before.
        IEnumerable<IGrouping<string, ChangesRequestedReviewObservation>> reviews = observations
            .Select((observation, index) => (observation, key: observation.ReviewUrl.IsNotBlank()
                ? observation.ReviewUrl
                : $"unidentified review {index}"))
            .GroupBy(read => read.key, read => read.observation, StringComparer.Ordinal);
        foreach (IGrouping<string, ChangesRequestedReviewObservation> review in reviews)
        {
            // Ordered by observation time rather than taken by position: the row's "still standing
            // at N later sweeps" is a claim about when, and the run order this reads across is
            // dispatch order rather than anything that guarantees it.
            ChangesRequestedReviewObservation[] reads = [.. review.OrderBy(read => read.ObservedAt)];
            ChangesRequestedReviewObservation first = reads[0];
            ChangesRequestedReviewObservation latest = reads[^1];
            int rereads = reads.Length - 1;
            // The provider's own submission time when it reported one, this install's observation
            // time otherwise — labelled, so the two are never read as the same fact.
            string when = first.SubmittedAt is { } submitted
                ? $"{submitted.ToLocalTime():g}"
                : $"observed {first.ObservedAt.ToLocalTime():g}, submission time not reported";
            // A later read's finding count is named only when it differs from the first, which
            // closeout's thread read being capped at the pull request's first 100 threads can
            // genuinely produce: collapsing the rows must not quietly drop a read that saw
            // something else.
            string reread = (rereads, latest.FindingCount == first.FindingCount) switch
            {
                (0, _) => "",
                (_, true) => $", still standing at {Sweeps(rereads)} "
                    + $"(last read {latest.ObservedAt.ToLocalTime():g})",
                (_, false) => $", still standing at {Sweeps(rereads)} "
                    + $"(last read {latest.ObservedAt.ToLocalTime():g}: {Findings(latest.FindingCount)})",
            };
            lines.Add(
                $"  [yellow]@{ExternalText.OneLineMarkup(first.Reviewer)}[/] "
                + $"[dim]{when} — {Findings(first.FindingCount)}{reread}[/] "
                + $"[link]{ExternalText.OneLineMarkup(first.ReviewUrl)}[/]");
            // OrdinalIgnoreCase, the comparison ReviewResolveCommand's own vet of this exact pair
            // uses: the disagreement's url came out of a fix session's free-text summary while the
            // observation's came off the provider, so casing alone can differ between two spellings
            // of one review. Compared case-sensitively, a reply the resolve command accepts and
            // posts against that review rendered here under "not attributed to a specific review",
            // leaving the two surfaces disagreeing about one fact (independent pre-PR review, cycle
            // 1, both lenses).
            lines.AddRange(ComposeDisagreements(disagreements.Where(
                d => string.Equals(d.ReviewUrl, first.ReviewUrl, StringComparison.OrdinalIgnoreCase))));
        }

        // Never dropped for want of a review to sit under: a disagreement the session left
        // unattributed still parked a run and still awaits a human's decision. The same
        // OrdinalIgnoreCase pairing as above, so a disagreement is never both rendered under its
        // review and repeated here as unattributed.
        IReadOnlyList<ReviewDisagreement> unattributed =
            [.. disagreements.Where(d => !observations.Exists(
                o => string.Equals(o.ReviewUrl, d.ReviewUrl, StringComparison.OrdinalIgnoreCase)))];
        if (unattributed.Count > 0)
        {
            lines.Add("  [dim]disagreements not attributed to a specific review[/]");
            lines.AddRange(ComposeDisagreements(unattributed));
        }

        // Listed once, after the reviews, rather than under each: one h9k review resolve directs
        // whatever its park held rather than a single finding, so nesting a direction under a
        // particular review would claim a pairing nobody recorded.
        foreach (ReviewDisagreementReplyDirection direction in directions)
        {
            string what = direction.PostedTarget is not { } target
                ? "nothing was posted — the reviewer has heard nothing"
                : $"posted {(direction.Choice == ReviewDisagreementReplyChoice.Edited ? "an edited reply" : "the drafted reply")} "
                    + $"to {ExternalText.OneLineMarkup(target)}";
            lines.Add($"  [green]you directed:[/] [dim]{what} ({direction.DirectedAt.ToLocalTime():g})[/]");
        }

        return lines;

        static string Findings(int count) => count == 1 ? "1 finding" : $"{count} findings";

        static string Sweeps(int count) => count == 1 ? "1 later sweep" : $"{count} later sweeps";
    }

    /// <summary>
    /// The replies a review-feedback lap drafted for threads a person opened and parked rather
    /// than posting (task: a review-feedback follow-up never answers a human reviewer in the
    /// owner's name on its own), with everything the decision needs: which thread, as a link the
    /// operator can open; what the lap decided about it; what the reviewer asked; why the lap
    /// disagreed; and the drafted words, WHOLE — this is the surface the park reason's own
    /// one-line excerpt points at, so truncating here would leave the full text nowhere.
    /// <para>
    /// Its own block rather than a row under "Changes-requested reviews", because these answer no
    /// such review — there was none — and filing them there would say one existed. Empty, and so
    /// absent entirely, for a task no thread lap ever parked.
    /// </para>
    /// <para>
    /// A draft stays here after its park is resolved, the way the whole list is history rather
    /// than the live park, so each row also carries what the owner did with it
    /// (<see cref="SentReply"/>) — sent as written, sent in their own words, or still waiting.
    /// Without that the block went on inviting an action already taken and reported a reply the
    /// reviewer had already read as one nobody sent, and nothing else on this command says
    /// otherwise: the direction's own line renders under "Changes-requested reviews", a block a
    /// thread park leaves empty, because there was no such review (Copilot, PR #397).
    /// </para>
    /// <para>
    /// Every outside string goes through <see cref="ExternalText.OneLineMarkup"/>, same as the
    /// block above: a reviewer's stray bracket is not Spectre markup.
    /// </para>
    /// </summary>
    internal static IReadOnlyList<string> ComposeHumanThreadReplyDrafts(IReadOnlyList<RunDetails> runs)
    {
        // Each draft carried with the resolve that sent it, if one has. The drafts are history and
        // are never cleared, so the park they came from can already have been resolved with the
        // words posted (or replaced) — and a block that reads them alone told an operator a sent
        // reply was unsent, on the one surface that holds the full text (Copilot, PR #397).
        List<(ReviewDisagreement Draft, ReviewDisagreementReplyDirection? Sent)> drafts =
        [
            .. runs.SelectMany(run => run.HumanThreadReplyDrafts.Select(
                draft => (Draft: draft, Sent: SentReply(run, draft)))),
        ];
        List<RefusedThreadReplyRecord> refusals = [.. runs.SelectMany(run => run.RefusedHumanThreadReplies)];
        List<RefusedReviewBodyReplyRecord> bodyRefusals = [.. runs.SelectMany(run => run.RefusedReviewBodyReplies)];
        // A refusal shows even with no draft beside it, and that shape is the interesting one: a
        // session that was turned down and then did NOT park is exactly the run an operator needs
        // to know about, and gating the block on the drafts would be the one case it hid
        // (self-review, this task).
        if (drafts.Count == 0 && refusals.Count == 0 && bodyRefusals.Count == 0)
        {
            return [];
        }

        // The heading no longer asserts "not posted" of the whole block, because it is not true
        // of a row the owner has since sent: each row says for itself which it is, below.
        List<string> lines = ["\n[bold]Replies drafted for a human reviewer's thread[/]"];
        if (drafts.Exists(pair => pair.Sent is null))
        {
            lines.Add(
                "  [dim]a reply marked not posted has reached nobody. Send, edit, or drop each one with "
                + "h9k review resolve --post-reply-as-written / --post-reply \"<text>\" / --post-nothing, "
                + "alongside your ordinary verdict.[/]");
        }

        foreach ((ReviewDisagreement draft, ReviewDisagreementReplyDirection? sent) in drafts)
        {
            string where = draft.ThreadUrl.IsNotBlank()
                ? ExternalText.OneLineMarkup(draft.ThreadUrl)
                : draft.ThreadId.IsNotBlank()
                    ? $"thread {ExternalText.OneLineMarkup(draft.ThreadId)} (no link observed)"
                    : draft.ReviewUrl.IsNotBlank()
                        ? $"review body {ExternalText.OneLineMarkup(draft.ReviewUrl)}"
                        : "no thread identified";
            string disposition = draft.Disposition is { } value && value.Value.IsNotBlank()
                ? value.Value.ToLowerInvariant()
                : "no disposition stated";
            lines.Add($"  [yellow]{disposition}[/] [link]{where}[/]");
            if (draft.Location.IsNotBlank())
            {
                lines.Add($"    [dim]at {ExternalText.OneLineMarkup(draft.Location)}[/]");
            }

            if (draft.Finding.IsNotBlank())
            {
                lines.Add($"    [dim]reviewer asked:[/] {ExternalText.OneLineMarkup(draft.Finding)}");
            }

            if (draft.Reasoning.IsNotBlank())
            {
                lines.Add($"    [dim]session's reasoning:[/] {ExternalText.OneLineMarkup(draft.Reasoning)}");
            }

            lines.Add(draft.ProposedReply.IsNotBlank()
                ? $"    [dim]drafted reply:[/] {ExternalText.OneLineMarkup(draft.ProposedReply)}"
                : "    [dim]drafted reply: none drafted[/]");
            lines.Add(sent switch
            {
                // ReviewDisagreementReplyChoice is a value object rather than an enum, so this
                // reads as a guard: a constant pattern is not available for one.
                null => "    [dim]not posted — the reviewer has heard nothing[/]",
                { } edited when edited.Choice == ReviewDisagreementReplyChoice.Edited =>
                    $"    [green]you sent your own words[/] [dim]({edited.DirectedAt.ToLocalTime():g}):[/] "
                    + ExternalText.OneLineMarkup(edited.PostedBody ?? ""),
                { } written =>
                    "    [green]you sent the drafted reply as written[/] "
                    + $"[dim]({written.DirectedAt.ToLocalTime():g})[/]",
            });
        }

        // Named after the drafts rather than before them: an attempt the platform refused is a
        // fact about the session, not about what the operator has to decide, and burying the
        // decision under it would put the wrong thing first. Absent when there was none, which is
        // every well-behaved lap.
        foreach (RefusedThreadReplyRecord refused in refusals)
        {
            lines.Add(
                $"  [red]refused:[/] [dim]a session tried to post a {refused.Disposition.Value.ToLowerInvariant()} "
                + $"into {ExternalText.OneLineMarkup(refused.ThreadId)} and was stopped "
                + $"({refused.RefusedAt.ToLocalTime():g}); nothing was sent[/]");
        }

        foreach (RefusedReviewBodyReplyRecord refused in bodyRefusals)
        {
            string author = refused.Author.IsNotBlank()
                ? $"@{ExternalText.OneLineMarkup(refused.Author)}'s"
                : "a person's";
            lines.Add(
                $"  [red]refused:[/] [dim]a session tried to post a {refused.Disposition.Value.ToLowerInvariant()} "
                + $"onto {author} review body {ExternalText.OneLineMarkup(refused.ReviewUrl)} and was stopped "
                + $"({refused.RefusedAt.ToLocalTime():g}); nothing was sent[/]");
        }

        return lines;
    }

    /// <summary>
    /// The fix replies a lap's session handed the posting path that have not posted, each with its
    /// thread or review and its words (task: a review-feedback lap's fix reply posts only after
    /// the platform's push has moved the pull request's head). A fix reply waits for the platform's
    /// push, so until the push step decides it the row says it is waiting; once that step passes
    /// without posting it, or the run ends or is superseded first, the row says it was withheld
    /// and why, so the owner can read what the lap would have claimed. A reply that posted is the
    /// pull request's business and is not listed.
    /// </summary>
    internal static IReadOnlyList<string> ComposeHeldReplies(IReadOnlyList<RunDetails> runs, bool taskAbandoned)
    {
        List<string> lines = [];
        foreach (RunDetails run in runs)
        {
            foreach (HeldReplyRecord held in run.HeldReplies.Where(reply => reply.PostedAt is null))
            {
                if (lines.Count == 0)
                {
                    lines.Add("\n[bold]Fix replies that have not posted[/]");
                    lines.Add(
                        "  [dim]a fix reply posts only after the platform's push has moved the pull request's head, "
                        + "so a lap that pushed nothing claims nothing[/]");
                }

                string? withheld = WithheldReason(run, held, taskAbandoned);
                lines.Add(withheld is null
                    ? $"  [yellow]waiting for the push[/] [dim]{ExternalText.OneLineMarkup(held.Target)}[/]"
                    : $"  [red]withheld[/] [dim]{ExternalText.OneLineMarkup(held.Target)}: "
                        + $"{ExternalText.OneLineMarkup(withheld)}[/]");
                lines.Add($"    [dim]would have said:[/] {ExternalText.OneLineMarkup(held.Body)}");
            }
        }

        return lines;
    }

    /// <summary>
    /// Why a reply that has not posted will not, or null while it is still waiting for the push
    /// step. The recorded reason wins; otherwise the run's own ending speaks for it, since a run
    /// that failed or was superseded never reaches the step that would have recorded one.
    /// </summary>
    private static string? WithheldReason(RunDetails run, HeldReplyRecord held, bool taskAbandoned)
    {
        if (held.WithheldReason is { } recorded)
        {
            return recorded;
        }

        if (taskAbandoned)
        {
            return "the task was abandoned before the platform pushed this lap's work";
        }

        if (run.State == RunState.Failed || run.State == RunState.Killed)
        {
            return $"the run {run.State.Value.ToLowerInvariant()} before the platform pushed this lap's work";
        }

        if (run.State == RunState.Superseded)
        {
            return "the run was superseded before the platform pushed this lap's work";
        }

        // Still on its way to the push: dispatched, running, in the gates or the pre-PR review, or
        // parked (a parked run's replies stay pending and post only if it later pushes).
        bool beforePush = run.State.IsLive
            || run.State == RunState.ReviewParked
            || run.State == RunState.BudgetParked
            || run.State == RunState.LaunchHeld;
        return beforePush
            ? null
            : "the push step finished without posting it";
    }

    /// <summary>
    /// The resolve that actually sent this draft's reply, or null while none has. Paired on the
    /// direction's own <c>PostedTarget</c> — the thread id the post was aimed at, captured before
    /// the write (<c>ReviewResolveCommand.DirectDisagreementRepliesAsync</c>) — so this pairing is
    /// a recorded fact, unlike the order-and-time one the changes-requested block above
    /// deliberately declines to claim. Scoped to the run that recorded both: a reply sent on one
    /// run's park says nothing about another's.
    /// <para>
    /// A <c>--post-nothing</c> direction carries no target and so pairs with nothing, leaving its
    /// draft rendered as unsent — which is what it is. It says a reply was dropped somewhere on
    /// this run and never which one, and filling that in would be a guess (AGENTS.md).
    /// </para>
    /// </summary>
    private static ReviewDisagreementReplyDirection? SentReply(RunDetails run, ReviewDisagreement draft) =>
        draft.ThreadId.IsBlank()
            // A review-body draft has no thread to pair on. Its send is a top-level comment that
            // opens "On <review url>:" whichever choice was made (ReviewResolveCommand), so the
            // text that reached the pull request names the review it answered; a --post-nothing
            // direction carries no text and pairs with nothing, as above.
            ? draft.ReviewUrl.IsBlank()
                ? null
                : run.ChangesRequestedReplyDirections.LastOrDefault(direction =>
                    direction.PostedBody is { } posted
                    && posted.StartsWith($"On {draft.ReviewUrl}:", StringComparison.OrdinalIgnoreCase))
            // Ordinal, and the LAST match: a GraphQL node id is opaque and case-significant, and
            // a thread the owner answered more than once across this run's parks is showing the
            // words that reached the reviewer most recently.
            : run.ChangesRequestedReplyDirections.LastOrDefault(direction =>
                string.Equals(direction.PostedTarget, draft.ThreadId, StringComparison.Ordinal));

    /// <summary>One review's parked disagreements — the reviewer's point, the session's position, and the draft nobody has sent.</summary>
    private static IEnumerable<string> ComposeDisagreements(IEnumerable<ReviewDisagreement> disagreements)
    {
        foreach (ReviewDisagreement disagreement in disagreements)
        {
            string at = disagreement.Location.IsNotBlank()
                ? ExternalText.OneLineMarkup(disagreement.Location!)
                : "the review's own body (no thread to reply inside)";
            yield return $"    [red]disagreed[/] [dim]at {at}[/]";
            if (disagreement.Finding.IsNotBlank())
            {
                yield return $"      [dim]reviewer asked:[/] {ExternalText.OneLineMarkup(disagreement.Finding)}";
            }

            if (disagreement.Reasoning.IsNotBlank())
            {
                yield return $"      [dim]session's reasoning:[/] {ExternalText.OneLineMarkup(disagreement.Reasoning)}";
            }

            yield return disagreement.ProposedReply.IsNotBlank()
                ? $"      [dim]proposed reply:[/] {ExternalText.OneLineMarkup(disagreement.ProposedReply)}"
                : "      [dim]proposed reply: none drafted[/]";
        }
    }

    /// <summary>
    /// Where a stacked child's pull request is aimed, and who last moved it there (task: a stacked
    /// pull-request edge exists as an explicit opt-in dependency; Decisions Log
    /// #186). <c>StackedPullRequestRetargeted.Detail</c> has always promised to be
    /// readable here and nothing read it until this section existed, which is why a child whose base
    /// GitHub itself moved — what a repository with automatic head-branch deletion does the moment
    /// the parent merges — had no surface saying so at all.
    /// <para>
    /// The most recent attempt across every one of the task's runs, selected by the caller the same
    /// way it selects the mechanical rebase's own run and for the same reason: the retarget lands on
    /// the run that was watching the pull request, and the replay dispatched alongside it supersedes
    /// that run in the same sweep, so the newest run by dispatch order routinely carries none of
    /// this.
    /// </para>
    /// </summary>
    private static void WriteStackedRetargetOutcome(RunDetails? run)
    {
        if (run is not { LastStackedRetargetAt: not null })
        {
            return;
        }

        string detail = ExternalText.OneLineMarkup(run.LastStackedRetargetDetail ?? string.Empty);
        string outcome = run.LastStackedRetargetSucceeded == true
            ? $"[green]on the base branch[/] [dim]— {detail}[/]"
            : $"[yellow]not moved[/] [dim]— {detail}; the next closeout sweep tries again[/]";

        AnsiConsole.MarkupLine(
            $"\n[bold]Stacked retarget[/]  {outcome} "
            + $"[dim]({run.LastStackedRetargetAt.Value.ToLocalTime().ToString("g").EscapeMarkup()})[/]");
    }

    /// <summary>
    /// Closeout's mechanical rebase-before-reopen fast path (recommendation 3, idea fc85f609): the
    /// most recent attempt across every one of the task's runs, if any — a clean apply pushed with
    /// no reopen, or a fallback, why, and what followed it: the ordinary reopen-and-review lap on
    /// the conflict path and a replay conflict, or, for any other semi-linear behind-base fallback, a
    /// park or an attempt abandoned untouched (<see cref="MechanicalRebaseFallback"/>). Not necessarily the newest run
    /// by dispatch order: a fallback supersedes the run it recorded the outcome on within the same
    /// sweep that dispatches the follow-up, so the caller selects by <c>LastMechanicalRebaseAt</c>
    /// across every run rather than passing the newest one (independent pre-PR review, cycle 1,
    /// adversarial lens).
    /// </summary>
    private static void WriteMechanicalRebaseOutcome(RunDetails? run)
    {
        if (run is not { LastMechanicalRebaseAt: not null })
        {
            return;
        }

        string detail = ExternalText.OneLineMarkup(run.LastMechanicalRebaseDetail ?? string.Empty);
        string outcome = $"{MechanicalRebaseOutcomeLabel(run)} [dim]— {detail}[/]";

        AnsiConsole.MarkupLine(
            $"\n[bold]Mechanical rebase[/]  {outcome} "
            + $"[dim]({run.LastMechanicalRebaseAt.Value.ToLocalTime().ToString("g").EscapeMarkup()})[/]");
    }

    /// <summary>The <b>Mechanical rebase</b> line's label: a clean push, or what followed the fallback, never a review lap a park did not take.</summary>
    internal static string MechanicalRebaseOutcomeLabel(RunDetails run)
    {
        // An attempt recorded before the fallback fact existed could only have come from the conflict path.
        MechanicalRebaseFallback fallback = run.LastMechanicalRebaseFallback ?? MechanicalRebaseFallback.ReviewLap;
        return run.LastMechanicalRebaseSucceeded == true ? "[green]clean-pushed[/]"
            : fallback == MechanicalRebaseFallback.ReviewLap ? "[yellow]fell back to the full review lap[/]"
            : fallback == MechanicalRebaseFallback.Parked ? "[yellow]could not be completed, so the run parked for a hand rebase[/]"
            : fallback == MechanicalRebaseFallback.Abandoned ? "[yellow]abandoned untouched, the next sweep decides afresh[/]"
            : "[yellow]fell back[/]";
    }

    /// <summary>
    /// Whatever rebase this run took before anything was pushed (task: a run rebases its branch
    /// onto the current base branch) — the before-push counterpart to
    /// <see cref="WriteMechanicalRebaseOutcome"/>'s after-push line, selected across every run the
    /// same defensive way for the same reason: this feature never reopens the task on its own, but
    /// an ordinary <c>h9k task retry</c> after a Failed run still starts a fresh one.
    /// <para>
    /// Labelled for when it happens rather than for what it precedes, and PLAN.md #138's own
    /// "rendered as Pre-final-pass rebase" is superseded by that (task: a stacked child absorbs its
    /// parent's post-delivery churn safely, #146): a stacked child's first checkpoint rebase lands
    /// before its own first review cycle, hours before any final pass, and the recorded detail
    /// beside this label says so — a heading that contradicted the sentence under it is the
    /// word-versus-mark contradiction this repo has already been bitten by once (2026-08-22).
    /// </para>
    /// </summary>
    private static void WritePreFinalPassRebaseOutcome(RunDetails? run)
    {
        if (run is not { LastPreFinalPassRebaseAt: not null })
        {
            return;
        }

        string detail = ExternalText.OneLineMarkup(run.LastPreFinalPassRebaseDetail ?? string.Empty);
        // "clean" means git applied every commit without a conflict, and nothing else: a rebase
        // that conflicted at all is resolved by the recovery session's own judgment and reads as
        // recovered, which is the word-versus-mark distinction this method's own doc above warns
        // about keeping straight.
        string outcome = run.LastPreFinalPassRebaseWasNoOp == true
            ? $"[dim]no-op[/] [dim]— {detail}[/]"
            : run.LastPreFinalPassRebaseRecovered
                ? $"[yellow]recovered by a narrow session[/] [dim]— {detail}[/]"
                : $"[green]clean[/] [dim]— {detail}[/]";

        AnsiConsole.MarkupLine(
            $"\n[bold]Pre-push rebase[/]  {outcome} "
            + $"[dim]({run.LastPreFinalPassRebaseAt.Value.ToLocalTime().ToString("g").EscapeMarkup()})[/]");
    }

    /// <summary>
    /// The pre-approved task's own auto-merge attempt line (task: a task can be published
    /// pre-approved) — deterministic daemon code, never an agent (design ruling 8). Not
    /// necessarily the newest run by dispatch order for the same reason the mechanical-rebase
    /// line above is not: the caller selects by <c>LastAutoMergeAttemptedAt</c> across every run.
    /// </summary>
    private static void WriteAutoMergeOutcome(RunDetails? run)
    {
        if (run is not { LastAutoMergeAttemptedAt: not null })
        {
            return;
        }

        string outcome = run.LastAutoMergeSucceeded == true
            ? "[green]merged[/]"
            : $"[yellow]failed[/] [dim]— {ExternalText.OneLineMarkup(run.LastAutoMergeFailureReason ?? "reason not recorded")}[/]";

        AnsiConsole.MarkupLine(
            $"\n[bold]Auto-merge[/]  {outcome} "
            + $"[dim]({run.LastAutoMergeAttemptedAt.Value.ToLocalTime().ToString("g").EscapeMarkup()})[/]");
    }

    /// <summary>
    /// Copilot's own quota refusal (task: a Copilot review refused for quota is treated as review
    /// unavailable; Brian's ruling, 2026-09-16 morning): the closeout accepted it and proceeded on
    /// the remaining gates — merging, if the task was pre-approved and every other gate was
    /// clear, or leaving the merge to a human otherwise — rather than spend the automatic budget
    /// re-requesting a review that would keep refusing for the identical reason.
    /// </summary>
    private static void WriteCopilotReviewUnavailableOutcome(RunDetails? run)
    {
        if (run is not { CopilotReviewUnavailableAt: not null })
        {
            return;
        }

        string reason = ExternalText.OneLineMarkup(run.CopilotReviewUnavailableReason ?? "reason not recorded");
        AnsiConsole.MarkupLine(
            $"\n[bold]Copilot review[/]  [yellow]unavailable, accepted[/] [dim]— {reason}[/] "
            + $"[dim]({run.CopilotReviewUnavailableAt.Value.ToLocalTime().ToString("g").EscapeMarkup()})[/]");
    }

    /// <summary>
    /// The Runs table's own Gates cell (task: gate wall-clock duration is recorded and
    /// surfaced): each gate this run's most recently recorded verification pass or failure
    /// carried, name and duration beside its own outcome. "-" covers two different observed
    /// facts alike: a run recorded before this field existed or one that has not verified yet
    /// (an unobserved duration, never a claimed zero), and a project with no verify commands
    /// configured, which deliberately records an empty list (<c>VerificationRunner</c>'s own
    /// "no gates configured" pass) rather than leaving the field unset. Both read as "-" here
    /// because there is nothing to show either way; <see cref="GateDuration"/>'s own null-vs-empty
    /// distinction is preserved on the read model for anything that needs to tell them apart.
    /// A host-coupled gate this pass deliberately never ran (<see cref="GateDuration.HostCoupledSkipped"/>)
    /// reads "skipped (host-coupled)" rather than a zero duration, so an intermediate review-cycle
    /// pass says which gate it left out on purpose instead of that gate reading like an
    /// instantaneous pass (#225). A gate whose path set matched none of the diff
    /// (<see cref="GateDuration.PathScopeSkipped"/>) reads "skipped (path scope)" for the same reason.
    /// </summary>
    internal static string FormatGateDurations(List<GateDuration>? gateDurations) =>
        gateDurations is not { Count: > 0 } durations
            ? "-"
            : string.Join(", ", durations.Select(gate => gate switch
            {
                { HostCoupledSkipped: true } => $"{gate.Gate.EscapeMarkup()} [dim]skipped (host-coupled)[/]",
                { PathScopeSkipped: true } => $"{gate.Gate.EscapeMarkup()} [dim]skipped (path scope)[/]",
                _ => $"{gate.Gate.EscapeMarkup()} {DurationFormat.Short(gate.Duration)}{(gate.Passed ? string.Empty : " [red]✗[/]")}",
            }));

    /// <summary>
    /// The Gates column's own entry point (task: a delivered diff that touches no buildable or
    /// testable source skips the build and test gates): a run whose most recently recorded gate
    /// entry was a content-only skip reads that instead of <see cref="FormatGateDurations"/>'s own
    /// per-gate list, naming every changed path and the rule it matched — the same place a pass
    /// shows its own gate list today. <see cref="RunListItem.LastVerificationSkippedPaths"/> is
    /// cleared by the projection the moment a later real pass or failure lands, so this only ever
    /// wins when the skip really is this run's newest gate entry.
    /// </summary>
    private static string FormatGateColumn(RunListItem run) =>
        run.LastVerificationSkippedPaths is { Count: > 0 } skippedPaths
            ? FormatVerificationSkip(skippedPaths)
            : FormatGateDurations(run.GateDurations);

    private static string FormatVerificationSkip(List<VerificationSkippedPath> skippedPaths) =>
        "[dim]skipped — non-executable diff:[/] " + string.Join(", ", skippedPaths.Select(path =>
            $"{path.Path.EscapeMarkup()} [dim]→[/] {path.MatchedRule.EscapeMarkup()}"));

    /// <summary>
    /// The plain flag for a gate whose newest recorded duration materially exceeds this
    /// project's own recent recorded average for that gate (task: gate wall-clock duration is
    /// recorded and surfaced — origin incident 2026-09-01, a suite that roughly doubled in a
    /// week going unnoticed for three days). Read live from <see cref="GateDurationHistoryQuery"/>
    /// every time, never precomputed: the comparison is against whatever recent runs actually
    /// recorded, and stays honest as more of them land. Says nothing at all for a gate with too
    /// few recorded runs to compare against, rather than inventing a norm. History is loaded
    /// once for the whole run, not once per gate (independent pre-PR review, cycle 1), and only
    /// a gate this pass actually passed is compared — a failed gate's own truncated duration is
    /// already flagged by the ✗ beside it, and comparing it for "too long" on top of that would
    /// be a second, less honest signal about the same failure. Each comparison is scoped to
    /// samples that ran under the same full/scoped classification as this pass's own gate
    /// (<see cref="GateDuration.RanFullScope"/>), so a fix cycle's narrowed reverify never gets
    /// averaged in against a full suite run of the same gate.
    /// </summary>
    private static async Task WriteGateDurationAnomaliesAsync(
        IQuerySession session, Guid projectId, RunListItem newestRun, CancellationToken cancellationToken)
    {
        if (newestRun.GateDurations is not { Count: > 0 } durations)
        {
            return;
        }

        GateDurationHistory history = await GateDurationHistoryQuery.LoadRecentHistoryAsync(
            session, projectId, newestRun.Id, cancellationToken);

        List<string> lines = [];
        foreach (GateDuration gate in durations)
        {
            // A skipped host-coupled gate recorded a zero duration for never having run at all,
            // not for having run quickly (independent pre-PR review, cycle 1, both lenses, medium,
            // swept alongside GateDurationHistoryQuery's own identical filtering gap) — comparing
            // it here would never itself flag as anomalous (zero is never >= 1.5x an average), but
            // it is not "this pass's own gate duration" either, so it earns no place in a report
            // whose whole point is what THIS run's own gates actually cost. A path-scoped skip is
            // the same fact for the same reason.
            if (!gate.Passed || gate.HostCoupledSkipped || gate.PathScopeSkipped)
            {
                continue;
            }

            GateDurationComparison? comparison = history.Compare(gate.Gate, gate.Duration, gate.RanFullScope);
            if (comparison is null)
            {
                continue;
            }

            string classification = gate.RanFullScope ? "full-scope" : "scoped";
            lines.Add(
                $"[yellow]{comparison.Gate.EscapeMarkup()}[/] took {DurationFormat.Short(comparison.Observed)} — "
                + $"well above this project's recent average of {DurationFormat.Short(comparison.RecentAverage)} "
                + $"against {comparison.SampleCount} comparable {classification} passing run(s) [dim](drawn from "
                + "recently recorded runs, not a fixed baseline)[/]");
        }

        if (lines.Count == 0)
        {
            return;
        }

        AnsiConsole.MarkupLine("\n[bold]Gate duration flag[/]");
        foreach (string line in lines)
        {
            AnsiConsole.MarkupLine($"  {line}");
        }
    }

    /// <summary>
    /// A run's worktree path and branch, as a per-run detail line rather than two more columns on
    /// the Runs table (independent pre-PR review, cycle 1, conformance finding): an absolute
    /// worktree path routinely runs 60+ characters, which forces the table to wrap in a default
    /// 80-120 column terminal and squeezes every other column with it. This mirrors the shape
    /// <see cref="WriteSessionsAsync"/> already uses for the same reason, header included. A run
    /// whose coordinates were never recorded (a stream written before this task, or a
    /// reconstructed record) prints nothing for that run rather than a bare "-" line.
    /// <para>
    /// A run from ANOTHER node prints no path at all — only its branch and the machine it was last
    /// seen on (#234). The path a foreign run recorded is a directory on somebody
    /// else's disk; printing it in a column headed "Worktree" on this machine invites a reader to
    /// cd into a path that does not exist here, and after a forced takeover it is exactly the
    /// reader who most needs to know the work is elsewhere. Which node a run belongs to is read the
    /// same way <see cref="WriteSessionsAsync"/> reads it, by machine name off
    /// <see cref="NodeDetails"/>, so the two blocks can never disagree about what counts as here.
    /// </para>
    /// <para>
    /// The one shape this cannot attribute is a run whose <see cref="RunDetails.NodeId"/> is the
    /// <see cref="Guid.Empty"/> sentinel an interactive <c>h9k task drive</c> claim carries: nothing
    /// on that record names a node or a machine at all. Those keep printing their path, which is
    /// right on the machine that ran the claim and wrong on any other node the record replicates
    /// to — a known gap, named here rather than papered over with a guess.
    /// </para>
    /// </summary>
    private static async Task WriteCoordinatesAsync(
        IQuerySession session, IReadOnlyList<RunListItem> runs,
        IReadOnlyDictionary<Guid, RunDetails> runDetailsById, CancellationToken cancellationToken)
    {
        List<(RunListItem Run, RunDetails Details)> withCoordinates = [.. runs
            .Select(run => (Run: run, Details: runDetailsById.GetValueOrDefault(run.Id)))
            .Where(pair => pair.Details is { } details
                && (details.WorktreePath.IsNotBlank() || details.Branch.IsNotBlank()))
            .Select(pair => (pair.Run, Details: pair.Details!))];
        if (withCoordinates.Count == 0)
        {
            return;
        }

        Guid[] nodeIds = [.. withCoordinates
            .Select(pair => OwningNodeOf(pair.Details))
            .Where(nodeId => nodeId != Guid.Empty)
            .Distinct()];
        Dictionary<Guid, string> nodeMachines = (await session.Query<NodeDetails>()
                .Where(n => n.Id.IsOneOf(nodeIds))
                .ToListAsync(cancellationToken))
            .ToDictionary(n => n.Id, n => n.MachineName);
        string thisMachine = Environment.MachineName;

        AnsiConsole.MarkupLine("\n[bold]Worktree and branch[/]");
        foreach ((RunListItem run, RunDetails details) in withCoordinates)
        {
            string branch = details.Branch.IsNotBlank() ? details.Branch : "-";
            Guid owningNode = OwningNodeOf(details);
            string? machine = owningNode == Guid.Empty ? thisMachine : nodeMachines.GetValueOrDefault(owningNode);
            string line = machine == thisMachine
                ? $"{(details.WorktreePath.IsNotBlank() ? details.WorktreePath : "-").EscapeMarkup()}  {branch.EscapeMarkup()}"
                : $"[dim]no worktree on this machine[/] — branch {branch.EscapeMarkup()}, "
                    + $"last seen on {ElsewhereMarkup(owningNode, machine)}";
            AnsiConsole.MarkupLine($"  [dim]{TaskListCommand.ShortId(run.Id)}[/]  {line}");
        }
    }

    /// <summary>
    /// Which node a run's worktree actually lives on: its own <see cref="RunDetails.NodeId"/>, or
    /// <see cref="RunDetails.DispatchingNodeId"/> when that is the <see cref="Guid.Empty"/> sentinel
    /// a deliberate <c>h9k task start</c> claim carries — that claim records the real dispatching
    /// node precisely so a later reader can tell one node's sentinel runs from another's
    /// (<c>RunDispatched.DispatchingNodeId</c>'s own doc). <see cref="Guid.Empty"/> when neither
    /// names anything, which is an interactive claim or a stream written before that field existed.
    /// </summary>
    private static Guid OwningNodeOf(RunDetails details) =>
        details.NodeId != Guid.Empty ? details.NodeId : details.DispatchingNodeId;

    /// <summary>
    /// Where a foreign run was last seen, naming the machine when this node has the node record to
    /// name it with and admitting the gap when it does not — never a bare Guid dressed up as a
    /// location (AGENTS.md's never-guess rule).
    /// </summary>
    private static string ElsewhereMarkup(Guid nodeId, string? machine) =>
        machine.IsNotBlank()
            ? $"{machine.EscapeMarkup()} [dim](node {DomainId.Short(nodeId)})[/]"
            : $"[dim]node {DomainId.Short(nodeId)} — no machine recorded here[/]";

    /// <summary>
    /// The session identities each run's stream actually recorded (task: h9k task show surfaces
    /// each run's coordinates), so stepping into or contacting a run's agents needs no
    /// archaeology: the name printed here is the exact name that session's Claude Code process
    /// launched under (verified against `claude --help` and empirically —
    /// <see cref="Hall9k.Domain.Features.Run.SessionRoleName"/>'s own doc has the mechanism),
    /// which is what another Claude Code session addresses it by. Liveness is observed the same
    /// way the phase line already observes it (<see cref="ProcessSessionObserver"/>) — honest
    /// about a process this machine cannot check rather than assuming either way.
    /// <para>
    /// Only a run whose stream last recorded an in-flight session prints anything here: a
    /// finished run's <see cref="RunDetails.ActiveSessions"/> is cleared the moment its session
    /// ended (<see cref="RunDetailsProjection"/>'s own doc), so silence for an older run is the
    /// honest reading of "nothing was running the last time this run's stream was touched," not
    /// a gap in this display.
    /// </para>
    /// </summary>
    private static async Task WriteSessionsAsync(
        IQuerySession session, IReadOnlyList<RunListItem> runs,
        IReadOnlyDictionary<Guid, RunDetails> runDetailsById, CancellationToken cancellationToken)
    {
        List<(RunListItem Run, RunDetails Details)> withSessions = [.. runs
            .Select(run => (Run: run, Details: runDetailsById.GetValueOrDefault(run.Id)))
            .Where(pair => pair.Details is { ActiveSessions.Count: > 0 })
            .Select(pair => (pair.Run, Details: pair.Details!))];
        if (withSessions.Count == 0)
        {
            return;
        }

        Guid[] nodeIds = [.. withSessions.Select(pair => pair.Details.NodeId).Distinct()];
        Dictionary<Guid, string> nodeMachines = (await session.Query<NodeDetails>()
                .Where(n => n.Id.IsOneOf(nodeIds))
                .ToListAsync(cancellationToken))
            .ToDictionary(n => n.Id, n => n.MachineName);
        string thisMachine = Environment.MachineName;

        AnsiConsole.MarkupLine("\n[bold]Sessions[/]");
        foreach ((RunListItem run, RunDetails details) in withSessions)
        {
            bool runOnThisMachine = nodeMachines.GetValueOrDefault(details.NodeId) == thisMachine;
            foreach (ActiveSession active in details.ActiveSessions)
            {
                bool onThisMachine = active.MachineName.IsNotBlank()
                    ? active.MachineName == thisMachine
                    : runOnThisMachine;
                SessionLiveness liveness = ProcessSessionObserver.Instance.Observe(
                    active.ProcessId, active.StartedAt, onThisMachine);
                // A self-registered session's name comes from TaskRegisterSessionCommand reading
                // ~/.claude/sessions/<pid>.json's own name field — the operator's own --name, or
                // one Claude Code derived from the launch directory — not a platform-authored
                // value, so it goes through ExternalText the same way an adopted issue's title
                // does: EscapeMarkup alone neutralises only Spectre's own syntax, not a terminal
                // control sequence or bidirectional override this session's own name could carry
                // (independent pre-PR review, adversarial lens, cycle 1).
                string name = active.Name.IsNotBlank() ? active.Name : "-";
                AnsiConsole.MarkupLine(
                    $"  [dim]{TaskListCommand.ShortId(run.Id)}[/]  {ExternalText.OneLineMarkup(name)}  "
                    + $"pid {active.ProcessId}  {LivenessMarkup(liveness)}");
            }
        }
    }

    /// <summary>
    /// The same three phrases <see cref="TaskPhase"/>'s own liveness markup uses (its mapping is
    /// private to that record), so a session named here reads identically to the phase line's own
    /// "session alive" / "the recorded process is gone" / "session liveness not observed here" —
    /// one vocabulary for what was actually observed, not two that could drift apart.
    /// </summary>
    private static string LivenessMarkup(SessionLiveness liveness) => liveness switch
    {
        SessionLiveness.Alive => "[dim]session alive[/]",
        SessionLiveness.Gone => "[red]the recorded process is gone[/]",
        SessionLiveness.Unobserved => "[dim]session liveness not observed here[/]",
        _ => string.Empty,
    };

    /// <summary>
    /// The residuals that were meant to be routed away — to a draft bug task or the standing
    /// sweep — and were not, said out loud rather than counted as routed. "Routed" is what tells
    /// a reader the defect is written down somewhere they can find it; for these it is written
    /// down nowhere but the run stream, and that is the opposite fact. Normally there are none
    /// and the line says nothing extra.
    /// </summary>
    private static string UnroutedClause(RunDetails run) => run.ReviewResidualsRoutingFailed > 0
        ? $", {run.ReviewResidualsRoutingFailed} not routed — routing failed"
        : string.Empty;

    /// <summary>
    /// Ride-alongs (Decisions Log #87) never folded into a fix session this run happened to
    /// dispatch for another reason — below the fix bar on their own, so no cycle was spent
    /// earning them one, and recorded rather than fixed. Names the bar itself, not only the
    /// count: a reader asking why a cycle did not dispatch a fix run over these should not have
    /// to read the raw stream to learn what rule decided it. The bar is not one fixed severity
    /// range, though (Decisions Log #119): an ordinary cycle rides along a Low or ungraded
    /// finding, while the mandatory FinalFullPass immediately before the pull request opens
    /// tightens that same bar to High alone, so a residual it recorded may be a Medium — stating
    /// a single "medium/high" bar here would misdescribe that one. Normally there are none and
    /// the line says nothing extra.
    /// </summary>
    private static string RideAlongClause(RunDetails run) => run.ReviewResidualsRideAlong > 0
        ? $", {run.ReviewResidualsRideAlong} ride-along(s) — each below the fix bar of the cycle that recorded it "
          + "(low/ungraded on an ordinary cycle, medium/low/ungraded on the mandatory final pass) — and never claimed"
        : string.Empty;

    /// <summary>
    /// The opposite fact from <see cref="RideAlongClause"/> (Decisions Log #87, adversarial
    /// review, the routed finding that opened this task): a finding the platform had already decided
    /// met the fix bar, whose track was still active when the run settled without a fix session
    /// ever reading it — most often a human resolving a capped park with `h9k review resolve
    /// --merge-ready`. Folding this into the ride-along count would understate it as polish nobody
    /// was owed; a settled line that never names it at all reads as though nothing serious was
    /// left behind. Normally there are none and the line says nothing extra.
    /// </summary>
    private static string UnfixedClause(RunDetails run) => run.ReviewResidualsUnfixed > 0
        ? $", {run.ReviewResidualsUnfixed} left unfixed — decided fix-here but never handed to a fix session"
        : string.Empty;

    /// <summary>
    /// <see cref="UnfixedClause"/>'s findings themselves, named the same way
    /// <see cref="WriteRideAlongFindings"/> names its own tally. A run settled before this field
    /// existed has an empty list even when the count above is non-zero, an honest gap rather than
    /// a reconstruction.
    /// </summary>
    private static void WriteUnfixedFindings(RunDetails? run)
    {
        if (run is null || run.ReviewUnfixedFindings.Count == 0)
        {
            return;
        }

        AnsiConsole.MarkupLine("\n[bold]Left unfixed[/]  [dim]decided fix-here but never handed to a fix session[/]");
        foreach (ReviewUnfixedFinding finding in run.ReviewUnfixedFindings)
        {
            string severity = finding.Severity == ReviewSeverity.Unknown ? "ungraded" : finding.Severity.Value.ToLowerInvariant();
            string location = finding.Location.IsBlank() ? "no location stated" : finding.Location;
            AnsiConsole.MarkupLine($"  [red]{severity}[/] — {ExternalText.OneLineMarkup(location)}");
        }
    }

    /// <summary>
    /// The ride-alongs themselves, named rather than left to the count above (independent pre-PR
    /// review, cycle 2, conformance finding): the pull request body points here for "the review
    /// history", and until this line existed that pointer was circular — this command rendered
    /// only the same count the body already had. Each entry is <see cref="RunDetails.ReviewRideAlongFindings"/>'s
    /// own severity and location, named the same way <c>PullRequestBody</c> now does. A run
    /// settled before that field existed has an empty list even when the count above is non-zero,
    /// which is an honest gap rather than a reconstruction, so this prints nothing extra for it.
    /// </summary>
    private static void WriteRideAlongFindings(RunDetails? run)
    {
        if (run is null || run.ReviewRideAlongFindings.Count == 0)
        {
            return;
        }

        AnsiConsole.MarkupLine("\n[bold]Ride-alongs[/]  [dim]below the fix bar of the cycle that recorded them, never claimed[/]");
        foreach (ReviewRideAlongFinding finding in run.ReviewRideAlongFindings)
        {
            string severity = finding.Severity == ReviewSeverity.Unknown ? "ungraded" : finding.Severity.Value.ToLowerInvariant();
            string location = finding.Location.IsBlank() ? "no location stated" : finding.Location;
            AnsiConsole.MarkupLine($"  [yellow]{severity}[/] — {ExternalText.OneLineMarkup(location)}");
        }
    }

    /// <summary>
    /// What this task hands down, once its run reaches true closeout (Decisions Log #36) — the
    /// reciprocal of the starting-context section above, and the surface that makes a missing
    /// handoff visible on the task that failed to leave one rather than only on the dependents
    /// that go without it.
    /// <para>
    /// It reads through <see cref="BlockerHandoffQuery"/> against this task's own id, because
    /// "what does this task hand down" is the same question the query answers about a blocker;
    /// asking it twice in two ways is how the two answers start to disagree.
    /// </para>
    /// </summary>
    private static async Task WriteHandoffAsync(
        IQuerySession session, TaskDetails details, IReadOnlyList<RunListItem> runs,
        CancellationToken cancellationToken)
    {
        // Nothing has closed out yet, so there is nothing to hand down and no absence to
        // report either: a task still working has simply not been asked.
        if (!runs.Any(run => run.State == RunState.Completed))
        {
            return;
        }

        IReadOnlyList<BlockerHandoff> own = await BlockerHandoffQuery.LoadAsync(
            session, [details.Id], cancellationToken);
        if (own is not [{ } handoff])
        {
            return;
        }

        AnsiConsole.MarkupLine("\n[bold]Handoff[/] [dim](what a task blocked by this one would start with)[/]");
        if (handoff is { HasSummary: true, Summary: { } summary })
        {
            // The agent wrote this, and for an adopted task the agent has just been told to quote
            // the issue body into what it writes. That makes a handoff a carrier for outside text
            // by design, not by accident, so it is printed the way outside text is printed.
            AnsiConsole.WriteLine(ExternalText.ForTerminal(summary));
            return;
        }

        AnsiConsole.MarkupLine(
            $"  [dim]none recorded: {handoff.Outcome.Describe().EscapeMarkup()}. "
            + "Dependents fall back to this task's objective and acceptance criteria.[/]");
    }

    /// <summary>
    /// The stacked parent that is a pull request another install owns (task: a stacked child can
    /// stand on a pull request another install owns). It gets a block of its own rather than a row
    /// in "Blocked by", because it is not a blocker: there is no local task, so nothing here can be
    /// listed among this task's dependencies.
    /// <para>
    /// Everything printed is labelled as an observation and carries when it was made. That is not
    /// hedging — the state is read on the closeout watcher's cadence, so it genuinely can be a few
    /// minutes behind GitHub, and a human comparing this screen against the pull request in a
    /// browser needs to be able to tell a lag from a disagreement.
    /// </para>
    /// </summary>
    private static async Task WriteRemoteStackedParentAsync(
        IQuerySession session, TaskDetails details, CancellationToken cancellationToken)
    {
        if (details.StackedOnPullRequestNumber is not { } parentNumber)
        {
            return;
        }

        AnsiConsole.MarkupLine("\n[bold]Stacked on[/] [dim](a pull request another install owns)[/]");

        string headBranch = details.RemoteStackedParentHeadBranch.IsNotBlank()
            ? $"branch [blue]{details.RemoteStackedParentHeadBranch.EscapeMarkup()}[/]"
            : "[dim]no head branch observed[/]";
        string link = details.RemoteStackedParentUrl.IsNotBlank()
            ? $" [link]{details.RemoteStackedParentUrl.EscapeMarkup()}[/]"
            : string.Empty;
        AnsiConsole.MarkupLine($"  pull request [blue]#{parentNumber}[/], {headBranch}{link}");

        AnsiConsole.MarkupLine(details.RemoteStackedParentObservedAt is { } observedAt
            // "as of", not "last looked at": an unchanged look appends nothing
            // (RemoteStackedParentObserved's own doc), so this timestamp is when the reading last
            // CHANGED. Spelled out because the whole point of the block is letting a human compare
            // it against the pull request in a browser — reading it as the last look would have
            // them conclude the sweep has been down for the hours a stable parent sat unchanged
            // (independent pre-PR review, cycle 1, adversarial lens).
            ? $"  observed [yellow]{details.RemoteStackedParentState.Describe().EscapeMarkup()}[/] "
              + $"[dim]as of {observedAt:g} — when that reading last changed, not when the sweep last "
              + "looked: a look that sees no change records nothing[/]"
            // Never looked at yet, which is what a child added moments ago reads as. Said plainly
            // rather than shown as a state, because "not observed" is not a state the pull request
            // is in (AGENTS.md's never-guess rule).
            : "  [dim]not observed yet — the closeout watcher's sweep looks on its own cadence[/]");

        // That cadence only exists for a task the sweep actually reads: it queries tasks assigned
        // to this owner in Blocked/Queued/Claimed/Done (RemoteStackedParentSweep.SweepOnceAsync).
        // A Draft or Published child is in neither set, so its parent is never observed and it
        // would not dispatch even if it were — leaving the line above as the last word would send a
        // human off to wait for a look nothing takes (independent pre-PR review, cycle 1,
        // adversarial lens; the claim refusal carries the same correction).
        if (details.State == TaskState.Draft || details.State == TaskState.Published)
        {
            string shortId = TaskListCommand.ShortId(details.Id);
            string step = details.State == TaskState.Draft
                ? $"h9k task publish {shortId}, then h9k task queue {shortId},"
                : $"h9k task queue {shortId}";
            AnsiConsole.MarkupLine(
                "  [yellow]Nothing is watching that pull request for this task yet[/] [dim]— the sweep reads a "
                + "remote parent only for a queued task, and one that is not queued never dispatches on its own. "
                + $"{step} holds it Blocked and starts that watch.[/]");
        }

        if (details.RemoteStackedParentDetail.IsNotBlank())
        {
            AnsiConsole.MarkupLine($"  [dim]{details.RemoteStackedParentDetail.EscapeMarkup()}[/]");
        }

        // What a child that has not dispatched is waiting for, in its own words. Only while it is
        // actually waiting: once the pull request is open (or merged) the edge has released it, and
        // repeating the bar would read as a hold that is no longer there.
        if (details.State == TaskState.Blocked && !details.RemoteStackedParentState.ReleasesChild)
        {
            AnsiConsole.MarkupLine(
                "  [yellow]Waiting for that pull request to be open — an open pull request is the remote "
                + "parent's Delivered, and this task dispatches then, cutting its branch from that head "
                + "branch on origin[/]");
        }

        // A local task linked to the same issue or tracker item the pull request closes, when one
        // exists — nothing requires one to (Brian's ruling, 2026-09-07: the edge is declared by
        // pull request number precisely because not every repository tracks its backlog in GitHub
        // issues). Named because it is the one thread back into this install's own records for a
        // parent that otherwise lives entirely on somebody else's node.
        if (details.RemoteStackedParentWorkItem.IsNotBlank())
        {
            AnsiConsole.MarkupLine(
                $"  [dim]that pull request closes {details.RemoteStackedParentWorkItem.EscapeMarkup()}[/]");
            IReadOnlyList<TaskListItem> linked = await session.Query<TaskListItem>()
                .Where(task => task.ExternalReference == details.RemoteStackedParentWorkItem)
                .ToListAsync(cancellationToken);
            // Named, not graded: this row exists so a human can find the local task, and printing
            // a lifecycle word for it would need that task's own run to say anything honest — a
            // read this screen has no reason to pay for about a task it is only mentioning.
            foreach (TaskListItem task in linked.Where(task => task.Id != details.Id))
            {
                AnsiConsole.MarkupLine(
                    $"  [dim]tracked here as[/] {TaskListCommand.ShortId(task.Id)} "
                    + ExternalText.OneLineMarkup(task.Objective));
            }
        }
    }

    /// <summary>
    /// The local owner's fleet, for fencing a replicated note on this screen the way the daemon's
    /// prompt does: null when this machine has no node, owner or repository to read one from, which
    /// fences.
    /// </summary>
    private static async Task<LocalFleet?> ReadLocalFleetAsync(
        IQuerySession session, TaskDetails details, CancellationToken cancellationToken)
    {
        string machineName = Environment.MachineName;
        NodeDetails? node = (await session.Query<NodeDetails>()
            .Where(candidate => candidate.MachineName == machineName)
            .Take(1)
            .ToListAsync(cancellationToken)).FirstOrDefault();
        ProjectDetails? project = await session.LoadAsync<ProjectDetails>(details.ProjectId, cancellationToken);
        return node is null || project is null
            ? null
            : await new LocalFleetSource(session, project, node.OwnerId).GetAsync(cancellationToken);
    }

    /// <summary>
    /// The context this task would receive if a node claimed it right now (Decisions Log #36):
    /// its immediate blockers' handoffs, rendered by the same
    /// <see cref="BlockerContextDocument"/> the daemon pastes into the agent's prompt. Sharing
    /// the renderer is the point — a human checking what an agent will start with is reading
    /// that context itself, not a second telling of it that could drift.
    /// <para>
    /// The screen says what it cannot know: whether the fan-in exceeds the claiming node's
    /// synthesis threshold is that node's configuration, so it is named as a possibility
    /// rather than predicted here (the AGENTS.md never-guess rule).
    /// </para>
    /// </summary>
    private static async Task WriteStartingContextAsync(
        IQuerySession session, TaskDetails details, CancellationToken cancellationToken)
    {
        if (details.BlockedBy.Count == 0)
        {
            return;
        }

        // Fenced by the same pass the daemon's prompt runs, so this screen shows the document a claim
        // would be handed. The fleet is only read if a blocker's summary has a replicated sender, and
        // an install with no owner or repository resolves none, which fences (fail closed).
        IReadOnlyList<BlockerHandoff> handoffs = await BlockerHandoffFencing.ApplyAsync(
            await BlockerHandoffQuery.LoadAsync(session, details.BlockedBy, cancellationToken),
            async token => await ReadLocalFleetAsync(session, details, token), cancellationToken);
        if (BlockerContextDocument.Render(handoffs) is not { } context)
        {
            return;
        }

        AnsiConsole.MarkupLine(
            "\n[bold]Starting context[/] [dim](what a run would be handed if this were claimed now)[/]");
        int missing = handoffs.Count(handoff => !handoff.HasSummary);
        if (missing > 0)
        {
            AnsiConsole.MarkupLine(
                $"  [dim]{missing} of {handoffs.Count} blocker(s) have no handoff yet; those fall back to their objective and criteria.[/]");
        }

        AnsiConsole.MarkupLine(
            "  [dim]Above the claiming node's blocker-synthesis threshold, a synthesis pass condenses this first.[/]\n");

        // Same reason as the handoff section above, one remove further out: this document is
        // assembled from other tasks' handoffs, so it relays what they relayed.
        AnsiConsole.WriteLine(ExternalText.ForTerminal(context));
    }

    /// <summary>
    /// Which install published the work this task mirrors, and under what id there. Written as the
    /// other install's facts and nothing more: the ids are that store's, the branch is the one the
    /// origin cuts, and the stamp is when the record was published — none of it is re-read, so none
    /// of it is presented as current.
    /// </summary>
    internal static string OriginMarkup(TaskOrigin origin)
    {
        string who = origin.NodeName.IsNotBlank()
            ? ExternalText.OneLineMarkup(origin.NodeName)
            : "[dim]an install that did not name itself[/]";
        string node = origin.NodeId == Guid.Empty
            ? string.Empty
            : $" [dim]({TaskListCommand.ShortId(origin.NodeId)})[/]";
        string branch = origin.BranchName.IsNotBlank()
            ? $", branch {ExternalText.OneLineMarkup(origin.BranchName)}"
            : string.Empty;
        // The stamp is the record's publish time, and the row has to say which event it belongs to:
        // printed straight after "read once at adoption" it read as the adoption's own moment,
        // which is the one judgment this stamp exists to inform — how old the copy that was read is
        // (TaskOrigin.PublishedAt's own doc; independent pre-PR review, cycle 1, adversarial lens).
        string when = origin.PublishedAt == DateTimeOffset.MinValue
            ? "at a time the record did not state"
            : $"{origin.PublishedAt.ToLocalTime():g}";
        return $"published by {who}{node} as task {TaskListCommand.ShortId(origin.TaskId)}{branch} "
            + $"[dim]— record published {when} and read once at adoption; adopt again to pick up its "
            + "later revisions[/]";
    }

    /// <summary>
    /// The adopted work item as something a human can click (PLAN.md §3.1a). The URL comes from
    /// the source's own rule through <see cref="WorkItemImporter"/>, so a provider Hall9k cannot
    /// place still prints its canonical reference rather than a link built on a guess.
    /// <para>
    /// The trailing note is the honest part: the platform read that item once at import and has
    /// not looked since, so the row must not read as live status.
    /// </para>
    /// </summary>
    internal static string ExternalMarkup(WorkItemImporter importer, string canonicalReference)
    {
        string label = canonicalReference.EscapeMarkup();
        return importer.WebUrl(canonicalReference) is { } url
            ? $"[link={url}]{label}[/] [dim](read once; never re-checked)[/]"
            : label;
    }

    /// <summary>
    /// The verdict a reviewer's lap submitted (Decisions Log #149) — the verdict itself, the head
    /// it was submitted against, and a link to the review when GitHub answered with one. The head
    /// is named rather than assumed current: a review is an opinion about one tree, and the pull
    /// request's head can have moved several times since. An absent review URL is left absent
    /// rather than composed from the pull request and a review id nobody read.
    /// </summary>
    private static string ReviewerVerdictMarkup(TaskDetails details)
    {
        string colour = details.ReviewerVerdict == ReviewerVerdict.Approved ? "green" : "yellow";
        string head = details.ReviewerVerdictHeadSha.IsNotBlank()
            ? $" [dim]on {details.ReviewerVerdictHeadSha[..Math.Min(12, details.ReviewerVerdictHeadSha.Length)].EscapeMarkup()}[/]"
            : string.Empty;
        string note = details.ReviewerVerdictNote.IsNotBlank()
            ? $" [dim]— {ExternalText.OneLineMarkup(details.ReviewerVerdictNote)}[/]"
            : string.Empty;
        string findings = details.ReviewerVerdictFindings.Count > 0
            ? $" [dim]({details.ReviewerVerdictFindings.Count} line comment(s))[/]"
            : string.Empty;
        string link = details.ReviewerVerdictReviewUrl.IsNotBlank()
            ? $" [link]{details.ReviewerVerdictReviewUrl.EscapeMarkup()}[/]"
            : string.Empty;
        return $"[{colour}]{details.ReviewerVerdict.Value.EscapeMarkup()}[/]{head}{findings}{note}{link}";
    }

    /// <summary>
    /// The row for a task on a Linear-backlog project that is past Draft with no issue and no
    /// untracked attestation. It is the one place a failed create stays visible once the terminal that
    /// printed its note is closed, and it catches a publish from a node that did not know the policy:
    /// such a task either carries an issue or says it chose not to. Null for every other task, and for
    /// an abandoned one, which cannot be linked. A Done task still shows the row: a task whose create
    /// failed can be queued anyway and finish, and the link remedy still works on it.
    /// </summary>
    internal static string? UnlinkedLinearRow(TaskDetails details, ProjectDetails? project) =>
        project?.BacklogPolicy == BacklogPolicy.Linear
        && details.State != TaskState.Draft
        && details.State != TaskState.Abandoned
        && details.ExternalReference.IsBlank()
        && !details.UntrackedAttested
            ? "[yellow]no Linear issue is linked[/] [dim](the project tracks its backlog in Linear and this task "
                + "neither carries an issue nor was published --untracked. Link one: "
                + $"h9k task link-linear {TaskListCommand.ShortId(details.Id)} <identifier>)[/]"
            : null;

    /// <summary>
    /// Whether true closeout closes this task's linked GitHub issue, and when (task: a task's
    /// linked GitHub issue is closed at true closeout under a configurable rule) — the effective
    /// value AND whether it was inherited from the project or set explicitly on this task, so an
    /// operator does not have to resolve the task-over-project chain by hand. Without a task
    /// override, the shown value can still be overturned by a never-close label the issue carries
    /// at closeout time — this row cannot resolve that without a live GitHub read, so it names the
    /// label list instead of rendering a value closeout might not actually honor.
    /// </summary>
    internal static string CloseLinkedIssueMarkup(TaskDetails details, ProjectDetails? project)
    {
        if (details.CloseLinkedIssue is { } taskOverride)
        {
            return $"{taskOverride.CliSpelling.EscapeMarkup()} [dim](task override)[/]";
        }

        CloseLinkedIssueRule effective = project?.CloseLinkedIssue ?? CloseLinkedIssueRule.WhenAllTasksClose;
        string labelNote = project?.NeverCloseLabels is { Count: > 0 } neverCloseLabels
            ? $" [dim](never if the issue carries one of the project's never-close labels: "
              + $"{string.Join(", ", neverCloseLabels).EscapeMarkup()})[/]"
            : string.Empty;
        return $"{effective.CliSpelling.EscapeMarkup()} [dim](inherited from the project's close-linked-issue setting)[/]{labelNote}";
    }

    /// <summary>
    /// The rows that tell a draft's challenge (<c>h9k task challenge</c>): the latest challenge as requested, running,
    /// failed with its reason, or a verdict with its counts, when it landed, its model and effort, where its report is, and
    /// whether the draft was revised since; the verdict the publish gate is reading when a later challenge failed; what the
    /// gate would say now; and the reason a publish gave for skipping it. Pure over its arguments so every wording is
    /// testable with no database.
    /// <para>
    /// The report path is derived from the session id, because no event carries a machine path. On a node that does not
    /// hold the report, the node that does is named instead of a path that exists on somebody else's disk.
    /// </para>
    /// </summary>
    internal static IReadOnlyList<(string Label, string Markup)> ChallengeRows(
        TaskDetails details, ProjectDetails? project, Guid? thisNodeId, MemberLabelLookup labels, string? skippedBy,
        bool carriedByLivePlan = false)
    {
        List<(string Label, string Markup)> rows = [];
        string shortId = TaskListCommand.ShortId(details.Id);

        if (details.RunningChallengeSessionId is { } running)
        {
            string where = details.RunningChallengeNodeId switch
            {
                { } runningNode when runningNode == thisNodeId => "on this node",
                { } runningNode => $"on {MemberLabelling.NodeMarkup(runningNode, labels)}",
                _ => "on a node that is not recorded",
            };
            string when = details.RunningChallengeDispatchedAt is { } dispatchedAt
                ? $", dispatched {dispatchedAt.ToLocalTime():g}"
                : string.Empty;
            string tier = details.RunningChallengeModel is { } model
                ? $", {ModelEffortMarkup(model, details.RunningChallengeEffort)}"
                : string.Empty;
            rows.Add((
                "Challenge",
                $"[yellow]running[/]: [dim]one headless session {where}{when}{tier}; its verdict lands here and in the "
                + "orchestrator feed. It changes nothing about the draft[/]"));
        }
        else if (details.ChallengeRequested)
        {
            rows.Add((
                "Challenge",
                "[yellow]requested[/]: [dim]waiting for the daemon on this node to start the session "
                + "(h9k daemon status); a request made while the daemon is stopped waits for it[/]"));
        }
        else if (details.LatestChallengeOutcome is { } outcome)
        {
            rows.Add(("Challenge", ChallengeOutcomeMarkup(details, outcome, thisNodeId, labels)));
        }

        if (details.LatestChallengeOutcome is { IsVerdict: false } && details.LatestChallengeVerdict is { } earlier)
        {
            rows.Add((
                "Verdict on record",
                $"[dim]the publish gate still reads the earlier verdict:[/] {ChallengeOutcomeMarkup(details, earlier, thisNodeId, labels)}"));
        }

        // A draft a live plan carries is challenged and published by the plan, so the row that sends a person to do
        // either by hand is left out; the Plan row and the Next line say what is happening.
        if (details.State == TaskState.Draft
            && !carriedByLivePlan
            && ChallengeGate.Shortfall(details, (project?.ChallengeRequirementSetting ?? ChallengeRequirement.Unrecorded).IsOn)
                is { } shortfall)
        {
            rows.Add((
                "Publish gate",
                $"[yellow]would refuse[/]: [dim]{shortfall.EscapeMarkup()}. h9k task challenge {shortId}, or state why: "
                + $"h9k task publish {shortId} --skip-challenge \"<reason>\"[/]"));
        }

        if (details.ChallengeSkipReason.IsNotBlank())
        {
            string who = skippedBy.IsNotBlank()
                ? skippedBy.EscapeMarkup()
                : "[dim]unknown[/]";
            string when = details.ChallengeSkippedAt is { } skippedAt
                ? skippedAt.ToLocalTime().ToString("g")
                : "an unrecorded time";
            rows.Add((
                "Challenge skipped",
                $"[yellow]published without a usable verdict[/]: [dim]{who} said, at {when}:[/] "
                + ExternalText.OneLineMarkup(details.ChallengeSkipReason)));
        }

        return rows;
    }

    /// <summary>The row naming the live plan that carries a draft and the phase the plan has it in.</summary>
    private static string PlanRowMarkup(PlanDetails plan, Guid draftId)
    {
        PlanDraftState? draft = plan.Draft(draftId);
        string phase = draft is null
            ? "unknown"
            : draft.Phase.Word + (draft.Ready ? ", ready to publish" : string.Empty);
        string parked = draft is { IsParked: true }
            ? $"; [red]parked[/]: {draft.ParkReason.Description.EscapeMarkup()}"
            : string.Empty;
        return $"{TaskListCommand.ShortId(plan.Id)} [dim]is carrying this draft; phase: {phase}{parked}. "
            + $"h9k plan show {TaskListCommand.ShortId(plan.Id)}[/]";
    }

    /// <summary>
    /// The rows that tell a draft's refinement by a plan: the session running (where, when, on what model), or the latest
    /// outcome with the session's model and effort and where its report is. Derived from the task's own record, so it prints on
    /// any node; the report path is printed only on the node that ran the session. Pure over its arguments.
    /// </summary>
    internal static IReadOnlyList<(string Label, string Markup)> RefinementRows(
        TaskDetails details, Guid? thisNodeId, MemberLabelLookup labels)
    {
        List<(string Label, string Markup)> rows = [];
        if (details.RunningRefinementSessionId is not null)
        {
            string where = details.RunningRefinementNodeId switch
            {
                { } runningNode when runningNode == thisNodeId => "on this node",
                { } runningNode => $"on {MemberLabelling.NodeMarkup(runningNode, labels)}",
                _ => "on a node that is not recorded",
            };
            string when = details.RunningRefinementDispatchedAt is { } dispatchedAt
                ? $", dispatched {dispatchedAt.ToLocalTime():g}"
                : string.Empty;
            string tier = details.RunningRefinementModel is { } model
                ? $", {ModelEffortMarkup(model, details.RunningRefinementEffort)}"
                : string.Empty;
            rows.Add((
                "Refinement",
                $"[yellow]running[/]: [dim]one headless session {where}{when}{tier}; a plan applies what it writes only if nobody "
                + "else changes the draft meanwhile[/]"));
        }
        else if (details.LatestRefinementOutcome is { } outcome)
        {
            string landed = outcome.RecordedAt.ToLocalTime().ToString("g");
            string tier = ModelEffortMarkup(outcome.Model, outcome.Effort);
            string report = outcome.SessionId is not { } sessionId
                ? "no session ran, so there is no report"
                : outcome.NodeId == thisNodeId
                    ? $"report: {RunPaths.RefinementReportFile(sessionId).EscapeMarkup()}"
                    : $"the report is on {MemberLabelling.NodeMarkup(outcome.NodeId, labels)}, which ran the session";
            string result = outcome.Failure.IsFailure
                ? $"[red]not applied[/]: {outcome.Failure.Description.EscapeMarkup()}"
                : $"[green]{outcome.Outcome.Word}[/]";
            string purpose = outcome.Purpose == RefinementPurpose.Unknown
                ? string.Empty
                : $"{outcome.Purpose.Description}; ";
            rows.Add((
                "Refinement",
                $"{result} [dim]({purpose}recorded {landed}; {tier}; {report})[/]"));
        }

        return rows;
    }

    /// <summary>
    /// The feedback step's rows: whether the task takes it and from what (its own override or the project's setting), the hold while
    /// it stands, the check and the refinement while they run, and the outcome once the step has ended, with the reason a parked step
    /// could not finish. Derived from the task's own record, so it prints on any node. Pure over its arguments.
    /// </summary>
    internal static IReadOnlyList<(string Label, string Markup)> FeedbackStepRows(TaskDetails details, ProjectDetails? project)
    {
        List<(string Label, string Markup)> rows = [];
        string id = TaskListCommand.ShortId(details.Id);
        bool projectTakes = project?.TakesFeedbackStep ?? false;
        bool takes = details.FeedbackStepOverride ?? projectTakes;
        bool inUse = takes || details.FeedbackStepBegun || details.FeedbackStepHeld;
        if (inUse)
        {
            string origin = details.FeedbackStepOverride switch
            {
                true => "this task's own override: on",
                false => "this task's own override: off",
                _ => $"its project's setting: {(projectTakes ? "on" : "off")}",
            };
            rows.Add((
                "Feedback step",
                $"{(takes ? "[blue]on[/]" : "off")} [dim]({origin}; h9k task revise {id} --feedback-step on|off|default changes it until the task is held for the step, "
                + "released, or claimed)[/]"));
        }

        if (details is { State.Value: "Blocked", FeedbackStepHeld: true })
        {
            rows.Add((
                "Held",
                "[yellow]held for its feedback step[/]: [dim]every blocker has finished, and the daemon is checking the notes they left against "
                + "this task before it is released. Neither the dispatcher nor h9k task drive or start can claim it until the step ends; "
                + $"h9k task dequeue {id} takes it out of the queue and ends the hold[/]"));
        }

        if (details.RunningFeedbackCheckSessionId is not null)
        {
            string tier = details.LatestFeedbackCheckDispatch is { } dispatch
                ? $", {ModelEffortMarkup(dispatch.Model, dispatch.Effort)}"
                : string.Empty;
            rows.Add(("Feedback check", $"[yellow]running[/]: [dim]one headless session with no tools reads the blockers' notes{tier}[/]"));
        }
        else if (details.LatestFeedbackCheck is { } check)
        {
            string result = check.Answer.IsAnswer
                ? $"[green]{check.Answer.Word}[/]"
                : $"[red]no answer[/]: {check.Failure.Description.EscapeMarkup()}";
            string tier = details.LatestFeedbackCheckDispatch is { } dispatch
                ? $"; {ModelEffortMarkup(dispatch.Model, dispatch.Effort)}"
                : string.Empty;
            rows.Add(("Feedback check", $"{result} [dim](recorded {check.RecordedAt.ToLocalTime():g}{tier})[/]"));
        }

        if (details.FeedbackStepResult is { } outcome)
        {
            string color = outcome.Outcome == FeedbackStepOutcome.Parked
                ? "red"
                : outcome.Outcome == FeedbackStepOutcome.EndedWithoutActing
                    ? "yellow"
                    : "green";
            // Published when the plan published it and queueing it again was refused: revise and publish both refuse a Published task.
            string tail = outcome.Outcome == FeedbackStepOutcome.Parked
                ? details.State == TaskState.Published
                    ? $" It is already published; settle it by hand: queue it (h9k task queue {id}), or abandon it."
                    : $" Settle it by hand: revise it, publish it, and queue it (h9k task revise {id}, h9k task publish {id}, h9k task queue {id}), or abandon it."
                : string.Empty;
            rows.Add((
                "Feedback outcome",
                $"[{color}]{outcome.Outcome.Description}[/]: {outcome.Reason.EscapeMarkup()} [dim](recorded {outcome.RecordedAt.ToLocalTime():g}.{tail.EscapeMarkup()} "
                + "Nothing starts a second feedback step for this task.)[/]"));
        }
        else if (details.FeedbackStepPlanId is { } planId)
        {
            rows.Add((
                "Feedback outcome",
                $"[yellow]refining[/]: [dim]the task is back in Draft and plan {TaskListCommand.ShortId(planId)} is refining it against the "
                + "blockers' notes; it is challenged once, published, and queued again for the same owner and node (h9k plan show)[/]"));
        }

        return rows;
    }

    private static string ModelEffortMarkup(AgentModel model, AgentEffort? effort) =>
        effort is { } level && level != AgentEffort.Unknown
            ? $"{model.Value.EscapeMarkup()} at {level.Value.EscapeMarkup()} effort"
            : model.Value.EscapeMarkup();

    private static string ChallengeOutcomeMarkup(
        TaskDetails details, DraftChallengeRecorded outcome, Guid? thisNodeId, MemberLabelLookup labels)
    {
        string landed = outcome.RecordedAt.ToLocalTime().ToString("g");
        string tier = ModelEffortMarkup(outcome.Model, outcome.Effort);
        string report = outcome.SessionId is not { } sessionId
            ? "no session ran, so there is no report"
            : outcome.NodeId == thisNodeId
                ? $"report: {RunPaths.ChallengeReportFile(sessionId).EscapeMarkup()}"
                : $"the report is on {MemberLabelling.NodeMarkup(outcome.NodeId, labels)}, which ran the session";
        if (!outcome.IsVerdict)
        {
            return $"[red]failed[/]: {outcome.Failure.Description.EscapeMarkup()} [dim]recorded {landed}; {tier}; {report}. "
                + $"Challenge again with h9k task challenge {TaskListCommand.ShortId(details.Id)}[/]";
        }

        // Revised-since is a fact about the newest verdict only: an older one a newer verdict replaced is history.
        bool isLatestVerdict = details.LatestChallengeVerdict == outcome;
        string revised = (isLatestVerdict, details.RevisedSinceChallengeVerdict, details.LatestChallengeVerdictJudgedOlderDraft) switch
        {
            (false, _, _) => string.Empty,
            (true, true, _) => "; the draft was revised since",
            (true, false, true) => "; the draft was revised while the session ran, so it judged older text, and not revised since",
            _ => "; the draft was not revised since",
        };
        return $"[green]{outcome.Verdict.Phrase.EscapeMarkup()}[/]: [dim]{outcome.MustCount} must, "
            + $"{outcome.ShouldCount} should, {outcome.ParkCount} park; landed {landed}; {tier}; {report}{revised}[/]";
    }

    /// <summary>
    /// What is happening to an outstanding publication, in the two states it has: waiting for the
    /// daemon, or running. Both are worth distinguishing, because they fail for different reasons
    /// — a request that never leaves the first state means no daemon is running, and one stuck in
    /// the second means a session that is not finishing.
    /// </summary>
    private static string PublicationMarkup(TaskDetails details, string provider)
    {
        string board = details.PendingPublicationProjectKey.HasValue
            ? $" [dim]under {details.PendingPublicationProjectKey.Value.EscapeMarkup()}[/]"
            : string.Empty;
        return details.PublicationSessionDispatched
            ? $"[yellow]{provider.EscapeMarkup()}[/]{board} [dim]— a session is composing the card; it "
              + "submits it through h9k task write-jira[/]"
            : $"[yellow]{provider.EscapeMarkup()}[/]{board} [dim]— requested, waiting for the daemon "
              + "to dispatch the session (h9k daemon status)[/]";
    }

    /// <summary>
    /// The row a task waiting out a launch network backoff gets: that its launch is waiting to
    /// retry after a network error, which attempt of how many, the earliest moment a claim may
    /// happen, and git's own error. Null once the task is claimed again or requeued for any other
    /// reason, which is when the projection clears these fields, and for a task no longer Queued.
    /// The bound is the one the requeue event carried; the CLI cannot read the daemon's options.
    /// </summary>
    internal static string? LaunchNetworkRetryMarkup(TaskDetails details) =>
        details.State == TaskState.Queued && details.LaunchNetworkRetryNotBefore is { } notBefore
            ? $"[yellow]waiting to retry after a network error[/] [dim](attempt {details.LaunchNetworkRetryAttempt} "
                + $"of {details.LaunchNetworkRetryBound}): git could not reach origin. The next claim may happen no "
                + $"earlier than {notBefore.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}. "
                + $"Git said: {ExternalText.OneLineMarkup(details.LaunchNetworkRetryError ?? string.Empty)}[/]"
            : null;

    /// <summary>
    /// A Jira write outstanding on this task (Brian's design, 2026-08-28): pending on a rejected
    /// credential reads red, since that is exactly what h9k status's needs-you section
    /// surfaces for the same row; a write nobody has retried yet reads dim, since nothing has
    /// gone wrong — it is only waiting for the daemon's retry sweep or a fresh attempt.
    /// </summary>
    private static string JiraWriteMarkup(TaskDetails details)
    {
        string target = details.PendingJiraWriteIssueKey.IsNotBlank()
            ? $" [dim]on {details.PendingJiraWriteIssueKey.EscapeMarkup()}[/]"
            : string.Empty;
        // The fallback names no cause: "the registered Jira credential was rejected" was the same
        // misattribution this diff removed elsewhere on this flag (AuthorizeAsync classifies a
        // credential the vault could never resolve — never asked about by Jira at all — the same
        // way as one Jira itself rejected), and the recorded reason is non-blank on every path that
        // exists today, so this only guards against ever falling back to a guess (independent pre-PR
        // review, conformance lens, cycle 8).
        return details.PendingJiraWriteIsAuthFailure
            ? $"[red]{details.PendingJiraWriteOperation.Value.EscapeMarkup()}[/]{target} [dim]— "
              + $"{ExternalText.OneLineMarkup(details.PendingJiraWriteFailureReason ?? "the registered Jira connection needs attention")}[/]"
            : $"[yellow]{details.PendingJiraWriteOperation.Value.EscapeMarkup()}[/]{target} "
              + "[dim]— recorded, executing[/]";
    }

    /// <summary>
    /// Under <see cref="PreApprovalMode.AfterHumanReview"/> only: whether a human review has
    /// actually been requested on the pull request yet (task: the people a pull request is waiting
    /// on are named, and pre-approval gains a mode that waits for human review). Null in every
    /// other mode, which is what keeps the row off a screen it would say nothing on.
    /// <para>
    /// It earns a row because it is the one gate nothing else here answers and the one an owner
    /// most often has to act on: the mode holds the merge indefinitely until somebody is asked, so
    /// naming the mode and stopping there would leave the reader guessing whether it waits on a
    /// reviewer or on them. Three readings, never two — not observed at all (no closeout sweep has
    /// recorded one, or the stream predates the field) is stated as unobserved rather than folded
    /// into "not requested": the merge holds either way, but only one of the two is a fact about
    /// GitHub (AGENTS.md, never guess at unobserved facts). Reads the task's own current run, which
    /// is the run whose pull request this mode governs.
    /// </para>
    /// </summary>
    private static async Task<string?> HumanReviewRequestedMarkupAsync(
        IQuerySession session, TaskDetails details, CancellationToken cancellationToken)
    {
        if (!details.EffectivePreApproval.WaitsForHumanReview)
        {
            return null;
        }

        RunDetails? run = details.CurrentRunId is { } currentRunId
            ? await session.LoadAsync<RunDetails>(currentRunId, cancellationToken)
            : null;

        return run?.ExternalHumanReviewEverRequested switch
        {
            true => "[green]requested[/] [dim]— a human review has been asked for on the pull request[/]",
            false => "[yellow]not requested yet[/] [dim]— nothing merges until you add a reviewer in "
                + "GitHub, or switch this to on with h9k task set-pre-approved "
                + $"{TaskListCommand.ShortId(details.Id)} on[/]",
            null => "[dim]not observed — no closeout sweep has read this pull request's reviewers yet[/]",
        };
    }

    /// <summary>
    /// The lines <c>h9k task show</c> prints for a task's lesson pick: the mode and outcome, the lessons
    /// picked and the ones newest-first would have carried at that moment (by the eight-character id
    /// <c>h9k learn show</c> accepts), how many lessons were eligible, how many ids the answer named that
    /// stood for nothing, the model and how long the session took. Everything printed is a count, an id
    /// or a closed-vocabulary word: the record holds nothing the session wrote.
    /// </summary>
    internal static IReadOnlyList<string> LessonPickLines(LessonPickRecorded pick)
    {
        static string Ids(IReadOnlyList<Guid> ids) =>
            ids.Count == 0 ? "none" : string.Join(", ", ids.Select(DomainId.Short));

        return
        [
            $"  Mode {pick.Mode.Value}, outcome {pick.Outcome.Value}, recorded {pick.RecordedAt.ToLocalTime():g}",
            $"  Eligible lessons {pick.EligibleCount}, ids dropped from the answer {pick.DroppedIdCount}",
            $"  Picked ({pick.PickedLessonIds.Count}): {Ids(pick.PickedLessonIds)}",
            $"  Newest-first would have carried ({pick.NewestFirstLessonIds.Count}): {Ids(pick.NewestFirstLessonIds)}",
            $"  Model {pick.Model.Value}, took {pick.Duration.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)}s",
        ];
    }

    /// <summary>
    /// The lines <c>h9k task show</c> prints for a task's note promotion: the outcome, how many notes
    /// were kept and dropped, how many the trust rule held out, how many answer lines were ignored, the
    /// model and how long the session took. Everything printed is a count, an id or a closed-vocabulary
    /// word: the record holds no note text and nothing the session wrote, and the notes themselves are
    /// read with <c>h9k task notes</c> by a person.
    /// </summary>
    internal static IReadOnlyList<string> NotePromotionLines(NotePromotionRecorded promotion)
    {
        string kept = promotion.Decisions
            .Where(decision => decision.LessonId is not null)
            .Select(decision => $"note {DomainId.Short(decision.NoteId)} became lesson {DomainId.Short(decision.LessonId.GetValueOrDefault())}")
            .FirstOrDefault() ?? "none";
        return
        [
            $"  Outcome {promotion.Outcome.Value}, run {DomainId.Short(promotion.RunId)}, recorded {promotion.RecordedAt.ToLocalTime():g}",
            $"  Notes decided {promotion.Decisions.Count}: kept {promotion.KeptCount}, dropped {promotion.DroppedCount}; held out by the trust rule {promotion.HeldCount}; answer lines ignored {promotion.IgnoredLineCount}",
            $"  Kept: {kept}",
            $"  Model {promotion.Model.Value}, took {promotion.Duration.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)}s",
        ];
    }

    /// <summary>
    /// The line that says who a reassignment replaced and who holds the item now. The names are the
    /// tracker's own words about other people, so they are relayed text: each is made one safe line
    /// (<see cref="TrackerAssignee.Described"/>) and the whole is escaped before the markup reads it.
    /// </summary>
    internal static string ReassignmentMarkup(TrackerAssignmentReassigned reassigned)
    {
        string replaced = string.Join(
            ", ", reassigned.ReplacedHolders.Select(holder => new TrackerAssignee(holder.Identity, holder.Name).Described));
        string now = new TrackerAssignee(reassigned.AssigneeIdentity, reassigned.AssigneeName).Described;
        return $"  [yellow]{ExternalText.OneLine(reassigned.Reference).EscapeMarkup()}: from {replaced.EscapeMarkup()} "
            + $"to {now.EscapeMarkup()}, read back at {reassigned.ObservedAt.ToLocalTime():g}[/]";
    }

    /// <summary>
    /// Who forced the takeover (task 21c8f2f3), pure so the fingerprint-then-short-id fallback is
    /// a unit test: the project's own member label when the taker's own root fingerprint was
    /// mirrored onto this projection, else the taking owner's short local id for a takeover
    /// projected before that field existed, else "an unrecorded owner". Sanitised but not
    /// markup-escaped — the caller applies <c>.EscapeMarkup()</c> to the whole "From ..., by ..."
    /// clause at once.
    /// </summary>
    internal static string TakenOverByLabel(
        Guid? takenOverByOwnerId, string? takenOverByOwnerRootFingerprint, MemberLabelLookup labels) =>
        takenOverByOwnerRootFingerprint is { } takerFingerprint
            ? ExternalText.OneLine(RelayedText.Truncate(
                labels.LabelForFingerprint(takerFingerprint), MemberLabelResolver.RenderLimit))
            : takenOverByOwnerId is { } byOwnerId
                ? DomainId.Short(byOwnerId)
                : "an unrecorded owner";

    /// <summary>
    /// Who a cooperative grant went to (task 21c8f2f3), the identical fallback
    /// <see cref="TakenOverByLabel"/> gives the taker — markup-escaped, since the caller embeds
    /// this directly into a literal markup string with nothing downstream to escape it.
    /// </summary>
    internal static string GrantedToOwnerMarkup(
        Guid? lastGrantedToOwnerId, string? lastGrantedToOwnerFingerprint, MemberLabelLookup labels) =>
        lastGrantedToOwnerFingerprint is { } granteeFingerprint
            ? ExternalText.OneLineMarkup(RelayedText.Truncate(
                labels.LabelForFingerprint(granteeFingerprint), MemberLabelResolver.RenderLimit))
            : lastGrantedToOwnerId is { } grantedOwnerId
                ? DomainId.Short(grantedOwnerId)
                : "an unrecorded owner";

    /// <summary>
    /// Who holds this task: its assignee (<see cref="TaskDetails.AssigneeOwnerId"/>), which on a
    /// Queued or later task is the owner whose nodes may claim it and on a Draft or Published task
    /// is a hold that dispatches nothing, said so with "not queued". Unassigned is a fact, not a
    /// gap: nothing dispatches until a human queues it (Decisions Log #34).
    /// <para>
    /// A recorded <see cref="TaskDetails.AssigneeOwnerFingerprint"/> — a cooperative grant's own
    /// (idea 20723ef8), or an ordinary cross-node assignment's (idea f72138e1) — is what actually
    /// decides whose task this is once one is recorded: the self-declared
    /// <see cref="TaskDetails.AssigneeOwnerId"/> Guid is the assigning node's own local claim,
    /// never verifiable against a different real owner's id, since Owner events never replicate.
    /// So a fingerprint match against the Guid's own local record wins outright; a mismatch (or no
    /// local record for that Guid at all) falls back to a reverse lookup by the fingerprint
    /// itself, the same comparison the daemon's own dispatch claim gate makes — this node's own
    /// owner, if the fingerprint actually names it, or else honestly "known by fingerprint only".
    /// </para>
    /// <para>
    /// The two ways that reverse lookup can still come up empty read differently (adversarial
    /// review, idea 20723ef8's own fix cycle): a third-party node reading a perfectly ordinary
    /// assignment or grant to someone else has no local record for the declared Guid at all —
    /// Owner events never replicate, so this is the expected shape for every assignment to a node
    /// this reader has never itself joined a project with — and is worth no more than a plain "no
    /// local record" line. A Guid that DOES resolve locally, to an owner whose own root fingerprint
    /// disagrees with the one this event recorded, is the shape this feature actually exists to
    /// catch, and says so.
    /// </para>
    /// </summary>
    internal static async Task<string> AssigneeMarkupAsync(
        IQuerySession session, TaskDetails details, MemberLabelLookup labels, CancellationToken cancellationToken)
    {
        if (details.AssigneeOwnerId is not { } ownerId)
        {
            return "[dim]nobody — an unassigned task never dispatches[/]";
        }

        OwnerDetails? owner = await session.LoadAsync<OwnerDetails>(ownerId, cancellationToken);
        string? fingerprint = details.AssigneeOwnerFingerprint;
        OwnerDetails? trueOwner = fingerprint is null || (owner is not null && owner.RootFingerprint == fingerprint)
            ? null
            : await session.Query<OwnerDetails>()
                .Where(candidate => candidate.RootFingerprint == fingerprint)
                .FirstOrDefaultAsync(cancellationToken);

        string markup = AssigneeMarkup(ownerId, owner, fingerprint, trueOwner, labels);
        return details.State.IsPreDispatch
            ? $"{markup} [dim]· not queued[/]"
            : markup;
    }

    /// <summary>
    /// The rendering half of <see cref="AssigneeMarkupAsync"/>, pure so the resolution rules
    /// (task 21c8f2f3) are a unit test rather than only an integration one: given already-resolved
    /// owner records, what the "Assigned to" row says.
    /// </summary>
    /// <param name="owner">The locally-resolved owner for <paramref name="ownerId"/>, if this install has one.</param>
    /// <param name="fingerprint"><see cref="TaskDetails.AssigneeOwnerFingerprint"/>, or null on an assignment recorded before that field existed.</param>
    /// <param name="trueOwner">
    /// A local owner whose own root fingerprint actually matches <paramref name="fingerprint"/>,
    /// when <paramref name="owner"/> either does not exist or disagrees with it — null whenever
    /// that reverse lookup was never needed or came up empty.
    /// </param>
    internal static string AssigneeMarkup(
        Guid ownerId, OwnerDetails? owner, string? fingerprint, OwnerDetails? trueOwner, MemberLabelLookup labels)
    {
        if (fingerprint is null)
        {
            return owner is null ? $"[dim]{ownerId}[/]" : owner.Name.EscapeMarkup();
        }

        if (owner is not null && owner.RootFingerprint == fingerprint)
        {
            return owner.Name.EscapeMarkup();
        }

        if (trueOwner is not null)
        {
            return trueOwner.Name.EscapeMarkup();
        }

        // The ordinary foreign case (task 21c8f2f3): no local record for the declared owner id at
        // all, which is the expected shape for an assignment to a node this reader has never
        // itself joined a project with. Resolved to the project's own member label, with the short
        // fingerprint kept beside it (the same "detail view keeps the fingerprint" rule this
        // command's other surfaces already follow) — deduplicated when the projection knows no
        // friendlier name, so the fallback never reads as "abc123 (abc123)".
        if (owner is null)
        {
            string label = ExternalText.OneLineMarkup(
                RelayedText.Truncate(labels.LabelForFingerprint(fingerprint), MemberLabelResolver.RenderLimit));
            string shortFingerprint = fingerprint[..Math.Min(12, fingerprint.Length)];
            string named = label == shortFingerprint ? label : $"{label} ({shortFingerprint})";
            return $"[dim]{named} — this node has no local record of the declared owner id[/]";
        }

        // The owner-root-rewrite alarm (task 21c8f2f3: this branch stays verbatim, trust-bearing):
        // a Guid that DOES resolve locally, to an owner whose own root fingerprint disagrees with
        // the one this event recorded, is worth exactly this warning and nothing softer.
        return $"[dim]known by fingerprint {fingerprint} only — the declared owner id resolves locally to "
            + $"{owner.Name.EscapeMarkup()}, whose own root fingerprint does not match this assignment's[/]";
    }

    /// <summary>
    /// Whether <c>h9k task take --force</c> applies to <paramref name="taskId"/>, read from the task's
    /// aggregate (<see cref="CooperativeTakeAttention.ForceApplies"/>) rather than its claim, since a
    /// sentinel-reclaimed review can still name a ledger holder for <c>--force</c> to override.
    /// </summary>
    private static async Task<bool> ForceTakeAppliesAsync(
        IQuerySession session, Guid taskId, CancellationToken cancellationToken)
    {
        TaskAggregate? task = await session.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cancellationToken);
        return task is not null && CooperativeTakeAttention.ForceApplies(task);
    }

    /// <summary>This node's own outstanding ask for <paramref name="taskId"/>, if it has one and no
    /// reply is recorded yet — see <see cref="PendingOwnAskLookup"/>'s own doc. Null (not thrown)
    /// when this node cannot resolve its own identity yet, the same "nothing to report" this
    /// section's other branches already return for an absent fact.</summary>
    private static async Task<PendingOwnAskLookup.PendingOwnAsk?> FindOwnUnansweredAskAsync(
        IQuerySession session, Guid taskId, CancellationToken cancellationToken)
    {
        string machineName = Environment.MachineName;
        NodeDetails? myNode = (await session.Query<NodeDetails>()
            .Where(node => node.MachineName == machineName)
            .Take(1).ToListAsync(cancellationToken)).FirstOrDefault();
        return myNode is null
            ? null
            : await PendingOwnAskLookup.FindUnansweredAsync(session, taskId, myNode.Id, cancellationToken);
    }

    /// <summary>
    /// The mention the task's currently parked run actually answers, when its park came from one
    /// (idea 2f079bcd): a follow-up lap's own frozen comment id (<see cref="RunDetails.PrReviewMentionCommentId"/>,
    /// set at dispatch and never moved by a later mention), or — for a mint whose own first run
    /// carries the answer instead — the row that minted this task in the first place. Null when the
    /// currently parked run (if any) answers no mention at all, in which case the caller falls back
    /// to <c>TaskDetails.LatestMention*</c> as a purely informational "a mention was observed" line.
    /// </summary>
    private static async Task<ObservedReviewMention?> AnsweredMentionAsync(
        IQuerySession session, TaskDetails details, CancellationToken cancellationToken)
    {
        if (details.CurrentRunId is not { } runId)
        {
            return null;
        }

        RunDetails? run = await session.LoadAsync<RunDetails>(runId, cancellationToken);
        if (run is null || run.State != RunState.ReviewParked)
        {
            return null;
        }

        if (run.PrReviewMentionCommentId is { } answeredCommentId)
        {
            return await session.Query<ObservedReviewMention>()
                .Where(mention => mention.CommentId == answeredCommentId)
                .FirstOrDefaultAsync(cancellationToken);
        }

        // Only the task's own original review run ever carries a mint's own "You were asked"
        // section (RunLauncher's own isPrReview branch writes mention-answer.md only there) — a
        // later re-review's own ReviewParked run answers no mention at all, and must not resurrect
        // an already-answered one just because this task happens to have been minted from a
        // mention once. Resolved through OriginalReviewRunResolver rather than a bare RunIds[0]
        // (independent pre-PR review, cycle 5, conformance lens): a pr-review task's very first
        // claim can now dispatch nothing but a pre-flight and requeue before any run is ever
        // opened, so RunIds[0] can name a run with no RunDetails, ever, for this task.
        Guid? originalReviewRunId = await OriginalReviewRunResolver.ResolveAsync(
            session, details.RunIds, cancellationToken);
        if (originalReviewRunId != runId)
        {
            return null;
        }

        // TaskCreated or TaskCreatedParked (independent pre-PR review, cycle 1, conformance lens):
        // a parked mint's own mention row carries the identical marker under whichever outcome the
        // membership gate actually settled it with, once the operator's own h9k task queue lets
        // this first run happen at all.
        return await session.Query<ObservedReviewMention>()
            .Where(mention => mention.TaskId == details.Id)
            .Where(mention => mention.MatchesSql(
                "d.data ->> 'outcome' IN (?, ?)",
                ReviewMentionOutcome.TaskCreated.Value, ReviewMentionOutcome.TaskCreatedParked.Value))
            .FirstOrDefaultAsync(cancellationToken);
    }
}
