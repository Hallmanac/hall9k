using System.ComponentModel;
using Hall9k.Cli.ClaudeCode;
using Hall9k.Cli.Infrastructure;
using Hall9k.Cli.Orchestrator;
using Hall9k.Cli.ProjectHomes;
using Hall9k.Connectors.Verification;
using Hall9k.Connectors.WorkItems;
using Hall9k.Connectors.Worktrees;
using Hall9k.Domain.Features.Connection;
using Hall9k.Domain.Features.Orchestrator;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Events;
using Hall9k.Domain.Features.Project.Handlers;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Infrastructure.Bootstrap;
using Hall9k.Domain.Infrastructure.Persistence;
using Hall9k.Domain.Infrastructure.Storage;
using Hall9k.Domain.Shared.Exceptions;
using Hall9k.Domain.Shared.ValueObjects;
using Marten;
using Spectre.Console;
using Spectre.Console.Cli;
using Doorbell = Hall9k.Cli.Infrastructure.Doorbell;

namespace Hall9k.Cli.Commands;

public sealed class ProjectSetCommand : Hall9kAsyncCommand<ProjectSetCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandArgument(0, "<PROJECT>")]
        [Description(
            "Project to change: its name, an unambiguous fragment of it, or its full id "
            + "(h9k project list shows them all). A fragment matching more than one project is "
            + "rejected as ambiguous rather than guessed at.")]
        public string Project { get; init; } = string.Empty;

        [CommandOption("--skip-permissions <BOOL>")]
        [Description("Agents run with --dangerously-skip-permissions (log #9, log #181); "
            + "every new registration already records true, so this is how you turn it off")]
        public bool? SkipPermissions { get; init; }

        [CommandOption("--max-parallel-tasks <N|default>")]
        [Description(
            "How many of this project's TASK RUNS the dispatcher may hold live at once — the same "
            + "denomination as the node ceiling (h9k config set --max-concurrent-task-runs, Decisions "
            + "Log #111), so a run's own review and fix sessions do not count separately: they are that "
            + "run's sessions, bounded per run by --session-cap-per-run. It is a CEILING, never a "
            + "reservation: nothing is set aside for an idle project, and a project capped above its "
            + "share simply fills whatever the node ceiling and other projects' activity leave free. "
            + "The dispatcher defers a claim over this cap exactly as it defers one over the node "
            + "ceiling — the task stays Queued, nothing errors or parks, and both the daemon log and "
            + "h9k status name which limit held it. 0 PAUSES the project: its ready tasks are held even "
            + "when this node sits idle, runs already live finish normally, and nothing raises the cap "
            + "on its own (h9k status says what is held and why). 'default' clears the cap so the node "
            + "ceiling alone decides, which is what an untouched project does. Takes effect on the next "
            + "dispatch cycle — no daemon restart, unlike the node's own settings.")]
        public string? MaxParallelTasks { get; init; }

        [CommandOption("--max-parallel <N|default>", IsHidden = true)]
        [Description(
            "Quiet alias for --max-parallel-tasks, kept so existing muscle memory and scripts keep "
            + "working (Decisions Log #140). It now sets the runs-denominated cap: the value it used to "
            + "record was denominated in agent sessions and was never enforced by anything, so the "
            + "command says out loud which setting the alias wrote. Passing both names disagreeing "
            + "values is refused rather than resolved.")]
        public string? MaxParallelAlias { get; init; }

        [CommandOption("--priority <high|normal|low|default>")]
        [Description(
            "Which tier this project's ready work competes in for a FREE dispatch slot (Decisions Log "
            + "#141). Default 'normal', and a single-project node never needs it: free slots rotate — "
            + "whichever eligible project has gone longest without a dispatch takes the next one, which of "
            + "its own tasks takes it decided by rank then oldest assignment (Decisions Log #188) — "
            + "starvation-proof with no setting at all. 'high' is FOCUS: it "
            + "wins every free slot over every lower tier while it has ready work, and RELEASES ITSELF the "
            + "moment its queue drains, so the other projects resume with nothing for you to remember. That "
            + "is the whole difference from --max-parallel-tasks 0, which is a deliberate, sticky pause "
            + "nothing but you ever lifts: 'drain A first, then carry on with B' is a tier, 'never run B' is "
            + "a pause. 'low' takes a slot only when no higher tier has ready work, so a standing queue "
            + "elsewhere can hold it indefinitely. Ordering decides only who receives the next free slot: "
            + "NOTHING PREEMPTS — a live run always finishes, whatever you change mid-flight. Rotation "
            + "applies within a tier, and every claim logs one sentence naming the project that won and "
            + "why. Takes effect on the next dispatch cycle — no daemon restart. 'default' restores normal.")]
        public string? Priority { get; init; }

        [CommandOption("--verify <NAME=COMMAND>")]
        [Description("Verification gate, e.g. --verify \"test=dotnet test\"; repeat for more. Replaces the whole list.")]
        public string[] Verify { get; init; } = [];

        [CommandOption("--verify-gate-filter <NAME=FILTER|none>")]
        [Description(
            "Marks one of this project's --verify gates host-coupled: the daemon only runs it at a run's "
            + "first verification and its final full pass, waits its turn when another run's own "
            + "host-coupled gate is already running on the same node (h9k task show reports the wait as "
            + "the run's own phase, never as a failure), and skips it on every intermediate review-cycle "
            + "pass in between — so the ordinary gates stay free of tests that reach outside the process "
            + "(git, the process table, the toolchain, Docker). NAME must already be configured, by "
            + "--verify in this same invocation or a prior one, and its command must be a `dotnet test` "
            + "invocation — the filter is injected as `dotnet test --filter`, which only that shape of "
            + "gate accepts. FILTER is the dotnet test --filter "
            + "expression injected into that gate's own command when it runs, combined with any --filter "
            + "the command already carries the same way a fix cycle's own scoped reverify combines one in. "
            + "'none' clears the host-coupled designation, leaving every gate ordinary. At most one gate "
            + "can be host-coupled at a time; setting a new one clears any other (task: host-coupled "
            + "tests run in their own gate once per task, never in parallel with another run's copy).")]
        public string? HostCoupledGateFilter { get; init; }

        [CommandOption("--verify-gate-paths <NAME=GLOB[,GLOB...]|NAME=none>")]
        [Description(
            "Scopes one of this project's --verify gates to a path set (task: a verify gate can be "
            + "scoped to a path set, so a diff confined to one part of a split repo runs only the gates "
            + "that can observe it): on each verification pass the daemon runs the gate only when at "
            + "least one path the run's whole branch changed against its base (or its stacked fork "
            + "point) matches the set, and otherwise records the gate as skipped (path scope). Repeat "
            + "the flag for more than one gate; NAME=none clears that gate's set, and a gate with no "
            + "set runs every pass as before. NAME must already be configured, by --verify in this "
            + "same invocation or a prior one, and on a gate set this node has not accepted the flag "
            + "needs --verify alongside it (the same refusal --verify-gate-filter makes). A glob "
            + "follows --non-executable-path's own rules: ending in '/' it matches any path under it "
            + "from the repository root, with no '/' it matches a file name at any depth, and "
            + "otherwise it matches the full path (a/**/b needs at least one directory between a and "
            + "b). A glob starting with '/' or './', or containing a backslash, is refused: it can never "
            + "match a path git reports, so its gate would skip on every run. A glob prefixed with '!' is an exclusion that wins over every positive glob in the "
            + "set, so \"**,!Web/react-apps/customer-portal/\" means everything outside that "
            + "directory; a set needs at least one positive glob, because one of only exclusions would "
            + "skip the gate on every run. A positive glob that misses a path skips its gate, so a "
            + "directory prefix ending in '/' or the exclusion form is the safe shape. Paths in the "
            + "non-executable set never wake a scoped gate, and every gate runs when the changed paths "
            + "cannot be read. A glob cannot contain a comma. A fleet node on an older binary drops "
            + "this field and runs every gate.")]
        public string[] VerifyGatePaths { get; init; } = [];

        [CommandOption("--accept-broken-gate")]
        [Description(
            "Records a --verify gate that fails when run once against a clean checkout of this "
            + "project's own base branch anyway, printing the failing gate's output as a loud warning "
            + "instead of refusing. Without it, a gate that cannot pass on clean base refuses the whole "
            + "project set outright (Windows field report item 11b: a legacy csproj that always failed "
            + "under the dotnet SDK's MSBuild parked every run Failed with a misleading 'gate failure "
            + "(test)', costing a full agent run and a human diagnosis session before anyone noticed the "
            + "gate itself, not the agent's work, was broken).")]
        public bool AcceptBrokenGate { get; init; }

        [CommandOption("--non-executable-path <GLOB>")]
        [Description(
            "Adds a glob to this project's OWN additions to the non-executable-path set (task: a "
            + "delivered diff that touches no buildable or testable source skips the build and test "
            + "gates). Before any gate runs, VerificationRunner classifies every path the run's "
            + "branch changed against its base — deletions and renames included — and when every one "
            + "matches this set, the build and test gates are skipped outright and a fact is recorded "
            + "naming every path and the rule it matched, in place of paying a full build-and-test "
            + "cycle to prove a diff with no code in it cannot break the build. Repeat for more; "
            + "replaces the whole list of this project's own additions, which are always layered ON "
            + "TOP OF the compiled default set — *.md anywhere, docs/, .claude/skills/, "
            + ".claude/commands/, and exclusions carving .claude/templates/, AGENTS.md, and PLAN.md "
            + "back out of *.md (rendered prompt source with its own golden tests, and the two "
            + "doctrine files this platform's own tests check, none of them plain docs) — those "
            + "compiled entries are never removable, by this or any other command. A glob ending in "
            + "'/' matches any path under it, anchored at the repository root (docs/ style, not "
            + ".gitignore's match-at-any-depth); one with no '/' at all matches by file name alone "
            + "at any depth (*.md style); anything else matches against "
            + "the full path (assets/**/*.png style). A glob prefixed with '!' is refused here: "
            + "exclusion syntax is reserved for the compiled default set, so a project's own "
            + "additions may only widen what skips the gates, never narrow it. 'default' clears this "
            + "project's own additions, leaving only the compiled defaults.")]
        public string[] NonExecutablePaths { get; init; } = [];

        [CommandOption("--link <NAME=URL>")]
        [Description("Context link injected into agent prompts; repeat for more. Replaces the whole list.")]
        public string[] Links { get; init; } = [];

        [CommandOption("--commit-style <STYLE>")]
        [Description(
            "How follow-up runs land review fixes on the PR branch (Decisions Log #26): "
            + "'narrative' folds each fix into its owning commit (fixup + autosquash + force-with-lease "
            + "push, the AGENTS.md authored-history rule), 'append' stacks fix commits on top, "
            + "'default' clears the project override so the platform default applies "
            + "(DaemonOptions.DefaultCommitStyle; narrative unless configured otherwise)")]
        public string? CommitStyle { get; init; }

        [CommandOption("--model <MODEL>")]
        [Description(
            "Model every agent session on this project runs on unless a more specific level says "
            + "otherwise (Decisions Log #33): a tier alias (fable, opus, sonnet, haiku) or an exact "
            + "model id (claude-opus-5-5, claude-sonnet-5-5, or a context variant like claude-opus-5-5[[1m]]); "
            + "anything 'claude -p --model' accepts, except the word 'default'. "
            + "The chain is task override > this project value > the node's per-role default "
            + "(DaemonOptions.ModelByRole) > the platform default (DaemonOptions.DefaultModel), the same "
            + "order as effort (the further down, the higher the priority), so this outranks the node's "
            + "per-role defaults, its review-pass knobs, and the courier's own default. "
            + "'default' is not a model name: it clears the project override so the levels above and "
            + "below decide. An exact id is the stabler choice: an alias is re-pointed as new models ship")]
        public string? Model { get; init; }

        [CommandOption("--effort <low|medium|high|xhigh|default>")]
        [Description(
            "The reasoning effort every agent session on this project runs at, written into each session's "
            + "settings file. The chain is task override (h9k task revise --effort) > this project value > the "
            + "node's per-role value (h9k config set --effort-build and its siblings) > the node-wide value "
            + "(h9k config set --effort) > the model's own default, so a project value beats the node's own role "
            + "settings. Recorded on this node only: it never replicates to a teammate's, so each node sets its own. "
            + "Accepts low, medium, high or xhigh. 'default' clears it so the levels beneath decide again")]
        public string? Effort { get; init; }

        [CommandOption("--orchestrator-model <MODEL>")]
        [Description(
            "This project's orchestrator-window override (task: an operator starts a lean node or "
            + "project orchestrator window) — the model recipes/settings.json is rendered for, "
            + "independent of --model: raising or lowering the model dispatched agents run on never "
            + "moves the operator's own window, and the reverse. A tier alias (fable, opus, sonnet, "
            + "haiku) or an exact model id, the same values --model accepts. 'default' clears the "
            + "override so --model, then the node's own resolution (h9k config set "
            + "--orchestrator-model, else --default-model), decides again.")]
        public string? OrchestratorModel { get; init; }

        [CommandOption("--orchestrator-effort <low|medium|high|xhigh>")]
        [Description(
            "This project's orchestrator-window effort override (task: the orchestrator window's effort "
            + "becomes a rendered project and node setting) — the reasoning effort recipes/settings.json "
            + "is rendered for, independent of --effort and every other dispatch effort: raising or "
            + "lowering the effort dispatched agents run on never moves the operator's own window, and "
            + "the reverse. Accepts low, medium, high or xhigh. 'default' clears the override so the "
            + "node's own --orchestrator-effort, then the model's own default, decides again. Recorded "
            + "on this node only: it never replicates to a teammate's, so each node sets its own.")]
        public string? OrchestratorEffort { get; init; }

        [CommandOption("--rerequest-review <ON|OFF|DEFAULT>")]
        [Description(
            "Whether closeout asks this project's reviewers for another pass once a fix follow-up has "
            + "pushed, so whoever raised the findings countersigns that they were addressed (Decisions "
            + "Log #62). 'on' buys that countersignature and spends review quota for it; 'off' lets a "
            + "pull request settle on the internal review, the in-thread replies, and CI — the guards "
            + "that already ran before the fixes were pushed. 'default' clears the project override so "
            + "the owner preference (h9k owner set --rerequest-review), else the node default "
            + "(DaemonOptions.DefaultReviewRerequest, off), decides. This project value outranks the "
            + "owner's: a repository is where the review culture lives. Bounded either way — "
            + "DaemonOptions.MaxReviewRerequestsAfterFixes caps the passes per task, after which the "
            + "pull request settles rather than looping on its own refinements.")]
        public string? RerequestReview { get; init; }

        [CommandOption("--review-requires-membership <ON|OFF|DEFAULT>")]
        [Description(
            "Whether a GitHub review request or @mention of this install's own login must come from a "
            + "hall9k team member before auto-pr-review runs it unattended (security review idea "
            + "6be68ee2, finding 1) — the bar is team membership, never GitHub collaborator status. 'on' "
            + "requires it whatever the repository's own visibility reads as; 'off' never requires it, "
            + "the collaborator behaviour every private or internal repository already has by default; "
            + "'default' clears the override so the daemon decides fresh every sweep from "
            + "gh repo view --json isPrivate — required on a public repository, not required on a "
            + "private or internal one. A non-member's request still mints the pr-review task; it is "
            + "published but left unassigned, so h9k task queue is the human go that starts it. Recorded "
            + "on this node only: it does not yet replicate to a teammate's node.")]
        public string? ReviewRequiresMembership { get; init; }

        [CommandOption("--jira <KEY>")]
        [Description(
            "Bind this project to a Jira board by its project key — the PROJ in PROJ-123. It is what "
            + "h9k task push-to-jira tells the agent to file new cards under. It is a default rather "
            + "than a law: h9k task link-jira records a card that landed on another board and says so "
            + "rather than refusing it, because the project's own routing rules are allowed to know "
            + "better than this binding does. 'none' clears the binding; a project with none still "
            + "publishes, and the agent is left to work out from the project's own skills where the "
            + "card belongs. Refused on a project with a Linear team bound (--linear), since Linear is "
            + "then its one tracker; clear the team in the same command to switch")]
        public string? JiraProjectKey { get; init; }

        [CommandOption("--linear <TEAM>")]
        [Description(
            "Bind this project to a Linear team by its key, the ENG in ENG-123, and make Linear the "
            + "project's one tracker. Hall9k confirms through the install's Linear connection "
            + "(h9k connection add linear) that a team with that key is visible before recording "
            + "anything; if it is not, the team may not exist or the key may be limited to other teams. "
            + "The binding is a team setting, so every node of the project reads it. Once set, h9k task "
            + "add --from-jira/--from-issue, h9k task link-jira/link-issue, h9k task push-to-jira, and "
            + "h9k task write-jira --op create are refused, as are --jira, --backlog github-issues or "
            + "jira, and --primary-tracker here, and h9k task add --from-linear and h9k task link-linear "
            + "become available (a pull request is still adopted with --from-pr). Refused while the "
            + "project has a Jira board, a backlog policy of github-issues or jira, or a primary tracker; "
            + "both rules judge the settings the command leaves, so one command can switch trackers "
            + "(--linear ENG --jira none, or --linear none --jira PROJ). Linear links a pull request to "
            + "its issue through the identifier in the branch name, so the first time this binds a team "
            + "on a project still on the default branch template, and with no --branch-template in the "
            + "same command, the template becomes {key}-{slug} and the command says so; "
            + "--branch-template none is the undo, and changing or clearing the team later leaves the "
            + "template alone. 'none' clears the binding, and is refused while the backlog policy is "
            + "still linear (--linear none --backlog none clears both)")]
        public string? Linear { get; init; }

        [CommandOption("--claude-code-account <CONNECTION>")]
        [Description(
            "Run every Claude Code session Hall9k starts for this project under a claude-code connection's "
            + "account (h9k connection add claude-code --config-dir ~/.claude-alt): its id, the short id h9k "
            + "connection list prints, or its directory. Each session is started with CLAUDE_CONFIG_DIR set to the "
            + "recorded directory, after a check that the directory is still logged in as the recorded email and "
            + "org; a missing, logged-out, or different login refuses the session rather than falling back to the "
            + "default login. A run keeps the account it was dispatched under, so changing this moves only work "
            + "dispatched afterwards. 'default' clears it: sessions then run under the default login, with any "
            + "inherited CLAUDE_CONFIG_DIR removed. Recorded on this node only, never shared with the project's "
            + "other nodes")]
        public string? ClaudeCodeAccount { get; init; }

        [CommandOption("--backlog <POLICY>")]
        [Description(
            "Where a published task's work becomes visible outside Hall9k: 'none' (default — the "
            + "platform's original behavior), 'github-issues' (the platform authors the issue itself, "
            + "deterministically — title from the objective, body from the criteria and agent context), "
            + "'jira' (dispatches the same agent-mediated push h9k task push-to-jira already does, "
            + "just automatically at publish), or 'linear' (the publishing install creates the issue in "
            + "the project's bound Linear team and links it, with no agent session; accepted only with a "
            + "Linear team bound (--linear), or bound by the same command, and --backlog-routing is "
            + "ignored under it). A task adopted with --from-issue, --from-jira, or --from-linear "
            + "already carries its reference, so publishing it creates nothing a second time. "
            + "'github-issues' and 'jira' are refused on a project with a Linear team bound (--linear)")]
        public string? Backlog { get; init; }

        [CommandOption("--primary-tracker <github|jira|none>")]
        [Description(
            "Which tracker becomes a task's primary reference by default when h9k task add is handed "
            + "both a GitHub issue and a Jira card to adopt (task: a task may link to both a GitHub "
            + "issue and a Jira card): the primary keeps the claim gate, the branch key, publish, "
            + "closeout close, and every tracker write, and the other becomes the secondary — shown "
            + "and linked only, gating and writing nothing. Overridable per task with h9k task add "
            + "--primary-tracker; a task adopting both with neither this default nor the override set "
            + "is refused, since nothing would say which reference wins. 'none' clears the default. "
            + "Refused on a project with a Linear team bound (--linear), where Linear is the one tracker")]
        public string? PrimaryTracker { get; init; }

        [CommandOption("--backlog-routing <TEXT>")]
        [Description(
            "Free-text routing guidance for the backlog policy above (epic-first, initiative-first, "
            + "which labels to apply): handed verbatim to the authoring agent for 'jira'; for "
            + "'github-issues' it is read only as a comma-separated label list, since a deterministic "
            + "author cannot follow prose; ignored under 'linear', which sets no labels (this command "
            + "says so when the project has the policy and routing text both). Blank clears it.")]
        public string? BacklogRouting { get; init; }

        [CommandOption("--branch-template <TEXT>")]
        [Description(
            "The name this project's task branches are cut under, so a team's branch convention is "
            + "a project setting rather than a fork of the platform. Tokens: {shortid} (the task's "
            + "short id), {slug} (its objective, lowercased and hyphenated, capped at 30 "
            + "characters) and {key} (the linked Jira key, Linear identifier (ENG-123, case kept), or "
            + "GitHub issue number, or 'no-key' when the task carries no linked item — a branch never "
            + "claims a card that was never filed); everything else is literal, so \"{key}-{slug}\" "
            + "cuts PROJ-14-add-rate-limiting. Binding a Linear team (--linear) sets {key}-{slug} for "
            + "you on a project still on the default, because Linear links a pull request through the "
            + "identifier in its branch name. "
            + "Every token is fixed at dispatch and the rendered name is recorded on the run, "
            + "because the pull request is pushed from that recorded name much later — renaming a "
            + "live run's branch is what breaks the push. The template is rendered and checked as a "
            + "legal git ref here rather than at the dispatch it would fail. 'none' restores the "
            + "platform default, task/{shortid}-{slug}, which is what an untouched project already "
            + "cuts.")]
        public string? BranchTemplate { get; init; }

        [CommandOption("--home <PATH>")]
        [Description(
            "Where this project lives on disk — the directory holding the generated AGENTS.md, "
            + "repo/, ideas/, tasks/ and skills/ (default: ~/.hall9k/projects/<name>). This records "
            + "the location and re-renders the AGENTS.md there; it never moves anything and never "
            + "creates the shape. h9k project init is what makes a home real. 'none' (or an empty "
            + "value) clears the recorded home, which is how you say this project has no directory "
            + "on this machine.")]
        public string? Home { get; init; }

        [CommandOption("--repo <PATH>")]
        [Description(
            "The local repository the daemon cuts worktrees from. Ordinarily this follows the home "
            + "(h9k project init points it at <home>/repo/<name>.git); set it by hand when a "
            + "relocation moved the clone and the recorded path has to catch up.")]
        public string? RepositoryPath { get; init; }

        [CommandOption("--max-compliance-review-cycles <N|default>")]
        [Description(
            "This project's cycle cap for the conformance review track (Decisions Log #63): outranks the "
            + "node's own setting, and is itself outranked by a task override (h9k task set-review-caps). "
            + "'default' clears the project override so the node value (or the compiled default, 3) decides.")]
        public string? MaxComplianceReviewCycles { get; init; }

        [CommandOption("--max-adversarial-review-cycles <N|default>")]
        [Description(
            "This project's cycle cap for the adversarial review track (Decisions Log #63). Same "
            + "resolution order and clearing idiom as --max-compliance-review-cycles; the compiled default is 4.")]
        public string? MaxAdversarialReviewCycles { get; init; }

        [CommandOption("--max-final-full-pass-rounds <N|default>")]
        [Description(
            "This project's cap on consecutive mandatory final-full-pass rounds (Decisions Log #93). Same "
            + "resolution order and clearing idiom as --max-compliance-review-cycles; the compiled default is 2.")]
        public string? MaxFinalFullPassRounds { get; init; }

        [CommandOption("--lifetime-review-cycle-budget <N|default>")]
        [Description(
            "This project's task-lifetime review-cycle budget — cycles counted across every run and "
            + "follow-up a task has had, immune to the per-run resets a stranding, retry, or follow-up round "
            + "otherwise gives the three caps above. Same resolution order and clearing idiom as "
            + "--max-compliance-review-cycles; the compiled default is 20.")]
        public string? LifetimeReviewCycleBudget { get; init; }

        [CommandOption("--review-stage-composition <COMPOSITION|default>")]
        [Description(
            "This project's review stage composition (task: the review pipeline's stage composition "
            + "becomes configuration recorded per run) — full-pipeline, adversarial-only, "
            + "conformance-only, skip-final-pass, or none. Outranks the node's own setting "
            + "(h9k config set), and is itself outranked by a task override (h9k task add/revise). "
            + "'default' clears the project override so the node value (or the compiled default, "
            + "full-pipeline) decides. skip-final-pass and none waive Decisions Log #92's mandatory "
            + "pre-merge fresh-context read; adversarial-only, conformance-only, and none each drop a "
            + "lens's own attention budget entirely — every one of those needs --accept-reduced-review.")]
        public string? ReviewStageComposition { get; init; }

        [CommandOption("--accept-reduced-review")]
        [Description(
            "Acknowledges the consequence --review-stage-composition just named, when the value passed "
            + "removes a load-bearing review guarantee. Required for skip-final-pass, none, "
            + "adversarial-only, or conformance-only; passed alongside any other value it is silently "
            + "dropped rather than refused, since there is no consequence to acknowledge there.")]
        public bool AcceptReducedReview { get; init; }

        [CommandOption("--auto-pr-review <off|normal|first|now>")]
        [Description(
            "Whether a pull request GitHub assigns to this install's own login, in this project's repo, "
            + "automatically mints, publishes, and starts a pr-review task — the reviewer assignment on "
            + "GitHub becomes the go signal instead of a human running h9k task add --from-pr by hand "
            + "(idea e5e98a33). Default 'normal' for every project, new and existing, since Decisions Log "
            + "#161 — 'off' is now an explicit opt-out a human types, and it is honoured for as long as it "
            + "stands. A review request GitHub recorded before this project's registration, or before this "
            + "install first ran the on-by-default behaviour, never starts a task on its own whatever the "
            + "speed says (no backfill); it appears as a needs-you row in h9k status instead. 'normal' "
            + "joins the ordinary dispatch queue like any other assigned task. 'first' also marks it "
            + "queue-first (Decisions Log #127), so it takes the next free dispatch slot regardless of "
            + "assignment age, ahead of everything unmarked. 'now' claims it immediately, ceiling-exempt, "
            + "through the same sentinel-node-id mechanism h9k task start uses — it starts alongside "
            + "whatever else is already running on this node, outside both the node ceiling h9k config "
            + "set --max-concurrent-task-runs enforces and this project's own --max-parallel-tasks cap. "
            + "No review-specific scheduling "
            + "exists: a human re-speeds any auto-created task afterward with the same general levers "
            + "(h9k task revise --queue-first, h9k task start).")]
        public string? AutoPrReview { get; init; }

        [CommandOption("--auto-pr-review-here <on|off>")]
        [Description(
            "Whether THIS node takes part in automatic pull request reviews for this project. Recorded on this "
            + "node only: it never replicates to another node of your fleet or to a teammate's, so each node "
            + "sets its own, and a node that never set it reads 'on'. 'off' makes this node keep observing and "
            + "recording every review request and mention for the project (h9k status still shows them) while "
            + "it mints no pr-review task and dispatches no mention follow-up lap, including for a review placed "
            + "on this node. The project's team --auto-pr-review speed is left unchanged and still governs every "
            + "other node, so an owner with a build node and a review node turns it off on the build node "
            + "alone. 'on' lets a review request that is still standing mint on this node's next sweep. A "
            + "review you start by hand (h9k pr review, h9k task add --from-pr) is unaffected.")]
        public string? AutoPrReviewHere { get; init; }

        [CommandOption("--design-review-drive <on|off>")]
        [Description(
            "Whether the designer persona's review may stand this project's product up and drive it "
            + "through browser automation, or reads the diff and the design files alone (idea b9b09779, "
            + "piece 3). Default 'on': a design review that never looks at the running product is judging "
            + "markup rather than an experience, so the session launches the app on the worktree on an "
            + "ephemeral port it reports, walks the changed user-facing flows, screenshots what it "
            + "found, runs an automated accessibility audit on each screen it walked, and tears the app "
            + "down when it is done. 'off' makes every design review here code-and-design-file only, and "
            + "the report says so rather than leaving a reader to assume the product was seen. Driving "
            + "also needs a run skill on this project's ledger — with no run skill there is nothing that "
            + "says how to stand the product up, so the review is static whatever this setting says, and "
            + "the report names which of the two reasons applied.")]
        public string? DesignReviewDrive { get; init; }

        [CommandOption("--qa-review-drive <on|off>")]
        [Description(
            "Whether a QA-persona review of a pull request in this project may launch the running "
            + "product and drive it through browser automation (idea b9b09779, piece 2). Default 'off': "
            + "the QA review reads the diff, builds its blast-radius map, and runs the project's "
            + "end-to-end tests on the review checkout, and anything its verdict needs the running "
            + "product for becomes a human walk-through it writes out step by step rather than "
            + "something it goes and does. 'on' lets that session start the product from the run skill "
            + "on the project's ledger, on an ephemeral port it reports and tears down, drive the "
            + "changed flows, and put a screenshot beside each finding it supports. A project with no "
            + "run skill never drives whatever this says, because there is nothing to launch it with. "
            + "The designer persona's own --design-review-drive beside it is the same setting with "
            + "the opposite default.")]
        public string? QaReviewDrive { get; init; }

        [CommandOption("--security-review <on|off>")]
        [Description(
            "Whether this project's reviews read for six security areas, whatever the assignee declared: "
            + "injection, secrets handling, authentication and authorization, unsafe process, file, or "
            + "network use, dependency changes, and CI or release workflow changes. One switch governs "
            + "both places: the Security persona's own review (idea 6be68ee2, phase two), appended to "
            + "every pr-review's persona plan, and the same six areas in the pre-PR Adversarial lens "
            + "(idea b2a6f46c), where the reviewer tags what it finds there kind=security. A review "
            + "stage composition that runs no Adversarial pass (ConformanceOnly, None) does no pre-PR "
            + "security reading whatever this says. Default 'on' for every project, new "
            + "and existing. Unlike --design-review-drive and --qa-review-drive, this is not a \"may this "
            + "persona drive the product\" question — Security never drives, it only reads the diff — it "
            + "is whether the persona runs at all, so there is no member declaration to turn it off with: "
            + "the Security persona cannot be declared on h9k owner set --persona at all. 'off' turns the "
            + "persona off for this project entirely, and removes the security areas from the pre-PR "
            + "Adversarial lens from its next pass; the plan still runs whatever the assignee declared "
            + "among the other personas. A pull request whose every changed path matches this project's "
            + "own non-executable-path set (--non-executable-path) skips the persona for that reason "
            + "regardless of this setting, since a diff that touches nothing buildable or testable cannot "
            + "introduce the classes of defect this review hunts for — a CI or release workflow file never "
            + "matches that set, so a change to one still runs this review.")]
        public string? SecurityReview { get; init; }

        [CommandOption("--require-challenge <on|off>")]
        [Description(
            "Whether h9k task publish on this project refuses a draft that has no usable challenge verdict on "
            + "record (h9k task challenge). A project that has recorded no value reads 'on', including one "
            + "registered before this setting existed. With it on, a draft whose latest verdict is missing, is "
            + "'do not publish', or is 'publish as revised' holding a must change that the draft has not been "
            + "revised since, is refused, and the publisher can state why in --skip-challenge \"<reason>\" "
            + "instead. A pr-review task and a spike are never gated. With it off, publish asks for nothing "
            + "and h9k task challenge still works. h9k project show prints the value and whether it is the default.")]
        public string? RequireChallenge { get; init; }

        [CommandOption("--feedback-step <on|off>")]
        [Description(
            "Whether this project's tasks take the feedback step. Off by default. When on, a task with blockers is held Blocked at the moment "
            + "it would be released (its last blocker reaching true closeout, its stacked parent's Delivered, or the pull request it is "
            + "stacked on being observed open or merged, whichever comes last; or being queued with every blocker already finished) while "
            + "the daemon reads the notes those blockers left (never one the trust rule holds out of a prompt). With no such note the task "
            + "is released at once and no session runs. Otherwise one cheap session with no tools (the FeedbackCheck role, "
            + "h9k config set --model-feedback-check) answers whether the notes affect the task: if not, or if the check fails, the task is "
            + "released; if so, the task goes back to Draft, a refinement session (the Refinement role) revises its objective, criteria, and "
            + "context, it is challenged once, the verdict is judged, and it is published and queued again for the same owner and node, or "
            + "parked for a person when the step cannot finish. Nothing can claim a held task. A task overrides this either way with "
            + "h9k task revise --feedback-step on|off|default. A team setting: every teammate's node reads the same value. 'off' is the way back from 'on'")]
        public string? FeedbackStep { get; init; }

        [CommandOption("--claim-gate <off|tracker-assignee>")]
        [Description(
            "What has to be true on this install before a task linked to a Jira card, a GitHub issue, or a Linear issue "
            + "may be claimed here (idea 64c75e43). Default 'off', the platform's original behaviour "
            + "byte-for-byte: assignment inside Hall9k is the only claim rule. 'tracker-assignee' makes "
            + "the tracker's own assignment field the single act that hands out work — a linked task is "
            + "claimed on this install only while the tracker shows that item assigned to this install's "
            + "own tracker identity (the Jira accountId or the Linear user id recorded on the registered connection, or the "
            + "login gh is authenticated as; never an email, never a display name, never typed), so two "
            + "teammates' installs cannot both run the same card. Every claim door re-reads the assignee "
            + "field fresh: the dispatcher, h9k task drive, and h9k task start. h9k task queue warns and "
            + "queues anyway, since the tracker stays the go signal and the task simply waits in the "
            + "queue — or takes the item outright with h9k task queue --take, which writes this "
            + "install's own identity into an item NOBODY holds so the gate then passes on its own, one "
            + "command moving the tracker and the board together. An item somebody else holds is refused "
            + "(exit 70), except that at a terminal h9k task queue and h9k task assign --take name every "
            + "holder and ask whether to reassign the item to you: only that interactive confirm takes "
            + "an item from another person, and nothing unattended does. A task with no linked item, an untracked one, and "
            + "a pr-review task are untouched (a pull request's own assignment is already "
            + "auto-pr-review's signal). The gate itself never writes to the tracker and there is no "
            + "override flag; a tracker that cannot be read holds the claim rather than releasing it")]
        public string? ClaimGate { get; init; }

        [CommandOption("--orchestrator-feed <actionable|transitions|everything>")]
        [Description(
            "How much of this project's own history h9k orchestrator feed hands an orchestrator "
            + "window (idea 89471598). Three nested bands, each a superset of the one before it. "
            + "'actionable' is only what somebody is owed: parks and disputes, gate and run failures, "
            + "a merge that stays failed, daemon trouble, a reply to a pull request review you left, and "
            + "any message from a person or another node's window. 'transitions' (the default) adds the work's own movement: task state "
            + "changes, ideas logged or updated, and claims or takeovers involving another node. "
            + "'everything' adds the machinery's own movement, a run's phase changes. A message from a "
            + "person is admitted at every band, including the narrowest. The band decides what the "
            + "feed shows, never what the platform records — every item is an event that is on this "
            + "node's own log either way.")]
        public string? OrchestratorFeed { get; init; }

        [CommandOption("--courier-max-wait <SECONDS|default>")]
        [Description(
            "This project's own ceiling on the feed courier's batching wait, in seconds (idea "
            + "89471598, piece 3): the longest the courier ever waits since its last delivery before "
            + "dispatching again, however busy the feed gets — the quieter the feed, the shorter the "
            + "actual wait, down to immediate after ten quiet minutes. Default 60. A park, a dispute, "
            + "daemon trouble, a message from a person, or a reply to a review you left dispatches at once "
            + "regardless of this "
            + "ceiling. While couriers keep failing, this is also the base of the daemon's backoff "
            + "(the wait doubles with each failure in a row up to a daemon ceiling, 30 minutes by "
            + "default), but never less than 60 seconds, so 0 does not make a failing project "
            + "respawn on every sweep tick. 'default' clears the override back to the platform default.")]
        public string? CourierMaxWait { get; init; }

        [CommandOption("--take-policy <auto|ask>")]
        [Description(
            "Who answers a member's cooperative claim request for this project's own tasks (idea "
            + "202383dc, item 5, h9k task take with no --force). Default 'auto': the holder's own node "
            + "answers on receipt — it grants when no run is live for the task, releasing the ledger "
            + "holder and reassigning the task to the requester's own owner, or refuses naming the live "
            + "run's own start time. 'ask' parks every request for the holder's own human instead, who "
            + "answers with h9k task grant <id> or h9k task refuse <id> --reason; a parked request shows "
            + "in h9k status.")]
        public string? TakePolicy { get; init; }

        [CommandOption("--take-timeout <MINUTES>")]
        [Description(
            "How long a cooperative take request waits for an answer before h9k task take names --force "
            + "as the way on (idea 202383dc, item 5). Default 30 minutes; 'default' clears an override "
            + "back to it.")]
        public string? TakeTimeout { get; init; }

        [CommandOption("--close-linked-issue <on-closeout|never|when-all-tasks-close|default>")]
        [Description(
            "Whether true closeout closes a task's linked GitHub issue, and when (task: a task's linked "
            + "GitHub issue is closed at true closeout under a configurable rule). Default "
            + "'when-all-tasks-close': the merge note is posted every time, and the issue closes only "
            + "once every task linked to it has itself reached true closeout or been abandoned — decided "
            + "fresh at the last one, across every linked task's own recorded rule, so an explicit "
            + "override on any single sibling beats an inherited default on the rest. 'on-closeout' "
            + "closes the issue in the same step that posts the note, every time. 'never' posts the note "
            + "and never closes it — the right choice for an epic, a PRD, an ADR, or an issue split into "
            + "several tasks. A task overrides this with h9k task publish --close-linked-issue or h9k "
            + "task revise --close-linked-issue; --never-close-labels forces never for a labeled issue "
            + "regardless of this default. Jira is untouched: a card's merge comment behaviour does not "
            + "change. 'default' restores when-all-tasks-close")]
        public string? CloseLinkedIssue { get; init; }

        [CommandOption("--never-close-labels <LABEL,LABEL,...>")]
        [Description(
            "A comma-separated label list that forces 'never' for an issue carrying any of them at "
            + "closeout time — an epic, a PRD, an ADR — regardless of --close-linked-issue's own "
            + "default; a task's explicit --close-linked-issue override still wins over a label. "
            + "Replaces the whole list. Pass an empty string to clear it")]
        public string? NeverCloseLabels { get; init; }

        [CommandOption("--writing-conventions <TEXT>")]
        [Description(
            "How prose an agent composes for people has to read on this project, in your own words. "
            + "It is pasted verbatim into every prompt that asks a session to write something posted to "
            + "GitHub under your login: a pull request's title and body, the summary comment and thread "
            + "replies a review-feedback lap writes, and the note a review lap drafts for h9k pr approve "
            + "or h9k pr request-changes. The two rules the default text states that a machine can also "
            + "check (no em dash, no AI attribution) are enforced again on the way out, immediately "
            + "before the platform posts anything it composed, and only where your own text bans them: "
            + "a house style that mentions em dashes to allow them leaves that rewrite off. The default is: "
            + "no em dashes (U+2014), full sentences over telegraphic fragments, and no AI attribution "
            + "such as \"Generated with Claude\" or a Co-Authored-By trailer. 'default' (or an empty "
            + "value) restores it")]
        public string? WritingConventions { get; init; }

        [CommandOption("--ci <none|required>")]
        [Description(
            "Whether the pre-approved merge gate may trust an empty GitHub check rollup, past the "
            + "checks-registration settle window (DaemonOptions.ChecksRegistrationSettleWindow, 15 "
            + "minutes by default), as \"this project runs no CI\" (security review idea 6be68ee2, "
            + "daemon-consumers finding A). Default 'required': an empty rollup that stays empty past "
            + "the window parks the pre-approved task instead, naming this command, because a rollup "
            + "GitHub has not yet populated reads identically to a repository with no CI configured at "
            + "all — trusting the silence used to be this gate's whole answer to that ambiguity, and a "
            + "project that genuinely has no CI is the one case that answer was ever right for. 'none' "
            + "is that explicit declaration: a human statement, never inferred, and once set every such "
            + "task merges past an empty rollup exactly as it did before this setting existed. Setting "
            + "it does not by itself unpark a task already parked on this reason — merge that pull "
            + "request by hand, or grant it another attempt with h9k pr resolve. This command is "
            + "refused from inside a dispatched session's own worktree, the same as every other h9k "
            + "project set flag, so a run cannot declare its own project CI-less to clear its own "
            + "park.")]
        public string? Ci { get; init; }

        [CommandOption("--merge-method <rebase|semi-linear|squash>")]
        [Description(
            "How the daemon's pre-approved merge lands this project's pull requests on the base branch, "
            + "a team setting every node reads alike. Default 'rebase': GitHub rebase-merges the pull "
            + "request (gh pr merge --rebase), so the branch's commits are replayed onto the base and no "
            + "merge commit is made. 'semi-linear' keeps the base a straight line of branches, each "
            + "closed by its own merge commit: GitHub merges with a merge commit (gh pr merge --merge), "
            + "and only once the inspected head already contains the base branch's tip. Its subject is "
            + "the pull request's title and number, and its body is the pull request's description with "
            + "images reduced to links. A branch that is behind its base is not merged as it stands: the "
            + "daemon rebases it onto the base tip and force-pushes it, then merges once the new head's "
            + "checks pass, and the task parks naming h9k pr resolve <task> --rebase only when that rebase "
            + "cannot be completed. 'squash' collapses each pull request into one commit on the base (gh "
            + "pr merge --squash), written onto the base's current tip, so a branch behind its base still "
            + "merges; the commit carries the same subject and body a semi-linear merge commit does. "
            + "GitHub completes every merge itself; the daemon never pushes to the base branch. On "
            + "semi-linear, turn on GitHub's \"Require branches to be up to date before merging\" "
            + "protection to close the moment between the daemon's read and the merge")]
        public string? MergeMethod { get; init; }

        [CommandOption("--discover-run-skill")]
        [Description(
            "Ask the daemon to (re)discover this project's run skill (idea b9b09779, piece 4): how to "
            + "stand the project up locally, composed by a read-only session that reads this "
            + "repository's own README, docs, AGENTS.md, CLAUDE.md, skills, and build files, and "
            + "written to the ledger by the daemon. h9k project add asks for this once at "
            + "registration; pass it here whenever the repository's launch story has changed, or when "
            + "an earlier discovery failed. Re-runnable and idempotent in effect: a later discovery "
            + "replaces whatever is recorded now. Not a setting — nothing about the project changes, "
            + "and the answer arrives on the daemon's next run-skill sweep rather than here.")]
        public bool DiscoverRunSkill { get; init; }
    }

    protected override async Task<int> ExecuteAsync(Settings settings, CancellationToken cancellationToken)
    {
        if (settings.AcceptReducedReview && settings.ReviewStageComposition is null)
        {
            throw new DomainValidationException(
                "--accept-reduced-review has nothing to acknowledge without --review-stage-composition.");
        }

        // The --accept-reduced-review idiom exactly: an acknowledgment option is refused when
        // there is nothing for it to acknowledge, rather than silently doing nothing (independent
        // pre-PR review, cycle 1, both lenses).
        if (settings.AcceptBrokenGate && settings.Verify.Length == 0)
        {
            throw new DomainValidationException("--accept-broken-gate has nothing to acknowledge without --verify.");
        }

        // The two names are one setting (Decisions Log #140), so two different values is a
        // question only the caller can answer: resolving it silently would set a ceiling nobody
        // asked for on a project whose whole point is pacing spend deliberately.
        if (settings.MaxParallelTasks is { } capValue && settings.MaxParallelAlias is { } aliasValue
            && !capValue.Trim().Equals(aliasValue.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainValidationException(
                $"--max-parallel-tasks '{capValue}' and its quiet alias --max-parallel '{aliasValue}' disagree. "
                + "They are one setting — this project's ceiling in task runs — so pass one of them.");
        }

        Optional<int?> maxParallelTasks = ClearableCapOption.Parse(
            settings.MaxParallelTasks ?? settings.MaxParallelAlias,
            settings.MaxParallelTasks is null ? "--max-parallel" : "--max-parallel-tasks");

        Optional<int?> takeTimeoutMinutes = ClearableCapOption.Parse(settings.TakeTimeout, "--take-timeout");

        using var store = CliStore.Open();
        await using IDocumentSession session = store.LightweightSession();

        ProjectDetails details = await ProjectResolver.ResolveAsync(session, settings.Project, cancellationToken);
        ProjectAggregate project = (await session.Events.AggregateStreamAsync<ProjectAggregate>(details.Id, token: cancellationToken))!;
        BootstrapContext context = await NodeBootstrap.EnsureAsync(session, cancellationToken);

        // 'none' clears the home the same way it clears the Jira binding, and for the same
        // reason it is mapped here: ProjectHome.Parse would take it for a relative path. An
        // empty value clears it too, which is what ProjectHome already means by blank — and
        // resolving one against the current directory would instead record wherever the shell
        // happened to be standing. Path.GetFullPath throws on it outright.
        Optional<ProjectHome> homeDirectory = settings.Home is { } homePath
            ? Optional<ProjectHome>.Of(homePath.IsBlank() || ClearingWord(homePath)
                ? ProjectHome.None
                : ProjectHome.Parse(Path.GetFullPath(homePath)))
            : Optional<ProjectHome>.None;

        // Blank goes through untouched so the decider gives its own refusal — there is no
        // clearing a repository path — rather than Path.GetFullPath throwing ArgumentException
        // on the way, which is an unhandled stack trace instead of a rule the caller can read.
        Optional<string> repositoryPath = settings.RepositoryPath is { } repoPath
            ? Optional<string>.Of(repoPath.IsBlank() ? repoPath : Path.GetFullPath(repoPath))
            : Optional<string>.None;

        // --home and --repo are the second documented way a home and a repository path get
        // recorded, so they run the same one-home-one-project check h9k project add and h9k
        // project init run: without it this command records the collision and then the render
        // below immediately overwrites the other project's AGENTS.md, which is the exact damage
        // the check exists to prevent. Only what this invocation is actually changing is checked
        // — a blank never matches anything (ProjectHomePaths.SameDirectory) — so an option nobody
        // passed cannot refuse a change to the other one. Origin incident (2026-08-23): the
        // second cycle of this branch's pre-PR review walked h9k project set beta --home
        // <alpha's home> straight through, with every line reporting success.
        await ProjectHomeClaims.EnsureUnclaimedAsync(
            session,
            details.Id,
            homeDirectory is { HasValue: true, Value: { } claimedHome } ? claimedHome.Value : string.Empty,
            repositoryPath is { HasValue: true, Value: { } claimedRepository } ? claimedRepository : string.Empty,
            cancellationToken);

        Optional<IReadOnlyList<VerifyCommand>> verifyCommands = settings.Verify.Length > 0
            ? Optional<IReadOnlyList<VerifyCommand>>.Of([.. settings.Verify.Select(ParseVerify)])
            : Optional<IReadOnlyList<VerifyCommand>>.None;

        // A bare '--non-executable-path default' clears this project's own additions back to just
        // the compiled defaults (--verify's own "replaces the whole list" idiom, with the --priority
        // idiom's 'default' clearing word layered on top of it); any other set of values replaces
        // the whole list of additions; nothing passed leaves it untouched.
        Optional<IReadOnlyList<string>> nonExecutablePaths = settings.NonExecutablePaths.Length switch
        {
            0 => Optional<IReadOnlyList<string>>.None,
            1 when DefaultWord(settings.NonExecutablePaths[0]) => Optional<IReadOnlyList<string>>.Of([]),
            _ => Optional<IReadOnlyList<string>>.Of([.. settings.NonExecutablePaths]),
        };

        // --verify replaces the whole list (its own --help text says so), and ParseVerify always
        // builds a fresh VerifyCommand with a null HostCoupledFilter, so a bare --verify silently
        // un-marks whichever gate was host-coupled before — every other standing consequence this
        // command can flip (auto-pr-review, the claim gate, priority, reduced review) is announced
        // the moment it changes; this one was not (independent pre-PR review, cycle 1, both
        // lenses, low). Announced only when this same invocation is not also the one carrying it
        // forward via --verify-gate-filter, which folds in just below and would make the warning
        // describe a state that never actually lands.
        if (settings.Verify.Length > 0 && settings.HostCoupledGateFilter is null
            && details.VerifyCommands.FirstOrDefault(gate => gate.IsHostCoupled) is { } previousHostCoupledGate)
        {
            AnsiConsole.MarkupLine(
                $"[yellow]--verify replaces the whole gate list: '{previousHostCoupledGate.Name.EscapeMarkup()}' "
                + "was this project's host-coupled gate and the designation is not carried forward — no gate "
                + "in the new list is serialized against another run's own copy or skipped between the first "
                + "and final pass. Pass --verify-gate-filter \"NAME=...\" in this same invocation to mark one "
                + "host-coupled again.[/]");
        }

        // The same silence applies to a path set: ParseVerify builds every gate without one, so a
        // bare --verify turns every previously scoped gate back into one that runs on every pass,
        // the safe direction but a standing consequence the operator should see (independent pre-PR
        // review, cycle 1, conformance lens, low). A gate this same invocation re-scopes through
        // --verify-gate-paths is not named, since it lands with its set.
        if (settings.Verify.Length > 0)
        {
            HashSet<string> rescopedGateNames =
                [.. settings.VerifyGatePaths.Select(value => value.Split('=', 2)[0].Trim())];
            string[] droppedPathSetGateNames =
                [.. details.VerifyCommands
                    .Where(gate => gate.IsPathScoped && !rescopedGateNames.Contains(gate.Name))
                    .Select(gate => gate.Name.EscapeMarkup())];
            if (droppedPathSetGateNames.Length > 0)
            {
                AnsiConsole.MarkupLine(
                    $"[yellow]--verify replaces the whole gate list: the path set of "
                    + $"{string.Join(", ", droppedPathSetGateNames.Select(name => $"'{name}'"))} is not carried forward, "
                    + "so each of those gates runs on every verification pass again. Pass --verify-gate-paths "
                    + "\"NAME=GLOB[,GLOB...]\" in this same invocation to scope one again.[/]");
            }
        }

        // Folded into the same verifyCommands Optional, on top of whatever --verify itself just
        // set, or on top of the project's own already-recorded gates when --verify was not given
        // this invocation (#225): --verify-gate-filter and --verify-gate-paths name EXISTING gates
        // rather than a whole new list, so each needs the resolved list either way.
        IReadOnlyList<VerifyCommand>? foldedGates = FoldGateFlags(
            details.Name,
            details.VerifyCommands,
            details.AcceptedVerifyCommands,
            verifyCommands is { HasValue: true, Value: { } newlySetGates } ? newlySetGates : null,
            settings.HostCoupledGateFilter,
            settings.VerifyGatePaths);
        if (foldedGates is not null)
        {
            verifyCommands = Optional<IReadOnlyList<VerifyCommand>>.Of(foldedGates);
        }

        // Each gate is run once against a clean checkout of the base branch here, before it is
        // ever attached to the project, rather than discovered the first time a dispatched run
        // pays for it with a whole agent session (task: a verify gate that cannot pass on clean
        // main is caught before it costs a run). Validated against the checkout this same
        // invocation's own --home/--repo change is about to land, when it passes one — not
        // `details`' own pre-change value, which this invocation may be in the very act of
        // replacing (independent pre-PR review, cycle 1, adversarial finding: combining --repo
        // with --verify in one call used to validate against the repository being abandoned,
        // and could refuse the whole command over a checkout the operator was already leaving).
        // A narrow stand-in built for exactly the four fields this validation reads — never a
        // general-purpose clone of `details` — so it carries no staleness risk from a property
        // this method does not look at.
        ProjectDetails validationTarget = new()
        {
            Id = details.Id,
            Name = details.Name,
            BaseBranch = details.BaseBranch,
            HomeDirectory = homeDirectory is { HasValue: true, Value: { } newHome } ? newHome : details.HomeDirectory,
            RepositoryPath = repositoryPath is { HasValue: true, Value: { } newRepositoryPath } ? newRepositoryPath : details.RepositoryPath,
        };

        DateTimeOffset changedAt = DateTimeOffset.UtcNow;

        // Resolved against this node's own connections before anything is recorded, so a binding to a
        // connection this node does not hold, or to one of another provider, is refused here.
        IReadOnlyList<ConnectionDetails> connections = settings.ClaudeCodeAccount is null
            ? []
            : await session.Query<ConnectionDetails>().ToListAsync(cancellationToken);
        Optional<Guid?> claudeCodeConnectionId = settings.ClaudeCodeAccount is { } claudeCodeAccount
            ? Optional<Guid?>.Of(ClaudeCodeAccountOption.Resolve(
                claudeCodeAccount,
                connections,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)))
            : Optional<Guid?>.None;

        // 'none' clears the binding, mapped here beside the option that documents it for the reason
        // --jira's is: LinearTeamKey.Parse would take the word for a (legal) team key.
        Optional<LinearTeamKey> linearTeam = settings.Linear is { } linearWord
            ? Optional<LinearTeamKey>.Of(ClearingWord(linearWord) ? LinearTeamKey.None : LinearTeamKey.Parse(linearWord))
            : Optional<LinearTeamKey>.None;
        LinearTeamKey boundTeam = linearTeam is { HasValue: true, Value: { } bound } ? bound : LinearTeamKey.None;

        // Linear links a pull request through the identifier in its branch name, and the default
        // template carries none. So the first binding on a project still on the default sets the
        // convention that does, in the same settings change, unless this command names a template of
        // its own. "First" means no team was ever bound: changing the team on a bound project, or
        // rebinding after a clear, leaves the template alone, so an operator's --branch-template none
        // stays undone.
        bool setsLinearConvention = SetsLinearConvention(
            project.LinearTeamEverBound, boundTeam, settings.BranchTemplate, details.BranchNameTemplate);

        // Every syntactic refusal ProjectDecider.ChangeSettings itself can raise (a bad --model, an
        // invalid --commit-style, a review-stage-composition missing its acknowledgment...) is
        // cheap and synchronous — it costs nothing to discover before the expensive validation
        // below ever spawns a gate or holds the repository lock (independent pre-PR review, cycle
        // 1, conformance lens: a typo'd --model used to be discovered only after a full `dotnet
        // test` gate had already run to completion against a clean checkout, having recorded
        // nothing). Built as a local function so it can be called again, cheaply, once the gate
        // validation below knows the real value of acceptedBrokenGate — ChangeSettings is pure
        // given the same changedAt, so calling it twice costs nothing but a second allocation.
        ProjectSettingsChanged BuildChangedEvent(bool acceptedBrokenGateValue) => ProjectDecider.ChangeSettings(
            project,
            verifyCommands: verifyCommands,
            skipPermissions: settings.SkipPermissions is { } skip ? skip : Optional<bool>.None,
            contextLinks: settings.Links.Length > 0
                ? Optional<IReadOnlyList<ContextLink>>.Of([.. settings.Links.Select(ParseLink)])
                : Optional<IReadOnlyList<ContextLink>>.None,
            changedAt,
            context.OwnerId,
            commitStyle: settings.CommitStyle is { } commitStyle
                ? Optional<CommitStyle>.Of(ParseCommitStyle(commitStyle))
                : Optional<CommitStyle>.None,
            // 'default' is Unknown to AgentModel.FromInput at every level, so the clearing
            // idiom this option documents needs no special case here (Decisions Log #33).
            model: settings.Model is { } model
                ? Optional<AgentModel>.Of(AgentModel.FromInput(model))
                : Optional<AgentModel>.None,
            orchestratorModel: settings.OrchestratorModel is { } orchestratorModel
                ? Optional<AgentModel>.Of(AgentModel.FromInput(orchestratorModel))
                : Optional<AgentModel>.None,
            // 'default' parses to Unknown, which is how this level is cleared, the same idiom --model uses.
            effort: settings.Effort is { } effort
                ? Optional<AgentEffort>.Of(EffortInput.Parse("--effort", effort))
                : Optional<AgentEffort>.None,
            // ParseOrchestrator, not Parse: this refusal must name the window's own chain (the
            // project's own override, then the node's, then the model's default), never the
            // dispatch chain --effort's refusal names above.
            orchestratorEffort: settings.OrchestratorEffort is { } orchestratorEffort
                ? Optional<AgentEffort>.Of(EffortInput.ParseOrchestrator("--orchestrator-effort", orchestratorEffort))
                : Optional<AgentEffort>.None,
            reviewRerequest: settings.RerequestReview is { } rerequestReview
                ? Optional<ReviewRerequestPolicy>.Of(ReviewRerequestOption.Parse(rerequestReview))
                : Optional<ReviewRerequestPolicy>.None,
            reviewRequiresMembership: settings.ReviewRequiresMembership is { } reviewRequiresMembership
                ? Optional<ReviewMembershipPolicy>.Of(ReviewMembershipOption.Parse(reviewRequiresMembership))
                : Optional<ReviewMembershipPolicy>.None,
            // 'none' is how a binding is cleared, and it reaches JiraProjectKey.Parse as the word
            // rather than as a key — which would be a perfectly legal one — so it is mapped here,
            // beside the option that documents it, exactly as --commit-style maps 'default'.
            jiraProjectKey: settings.JiraProjectKey is { } jiraKey
                ? Optional<JiraProjectKey>.Of(ClearingWord(jiraKey)
                    ? JiraProjectKey.None
                    : JiraProjectKey.Parse(jiraKey))
                : Optional<JiraProjectKey>.None,
            homeDirectory: homeDirectory,
            repositoryPath: repositoryPath,
            backlogPolicy: settings.Backlog is { } backlog
                ? Optional<BacklogPolicy>.Of(BacklogPolicy.Parse(backlog))
                : Optional<BacklogPolicy>.None,
            // 'none' clears the default, the --jira/--backlog idiom; lowercased so a human's own
            // casing ("GitHub") still matches the closed set ProjectDecider.ChangeSettings checks
            // against, exactly as it is recorded (WorkItemProvider.GitHub's own Value is "github").
            primaryTracker: settings.PrimaryTracker is { } primaryTracker
                ? Optional<WorkItemProvider>.Of(ClearingWord(primaryTracker)
                    ? WorkItemProvider.Unknown
                    : (WorkItemProvider)primaryTracker.Trim().ToLowerInvariant())
                : Optional<WorkItemProvider>.None,
            // Blank clears it, the ContextLinks/JiraProjectKey idiom: 'absent' means left alone
            // and 'present but empty' means cleared, so a bare --backlog-routing "" is how a
            // human removes guidance without touching the policy that reads it.
            backlogRoutingGuidance: settings.BacklogRouting is { } routing
                ? Optional<string>.Of(routing.Trim())
                : Optional<string>.None,
            maxComplianceReviewCycles: ClearableCapOption.Parse(settings.MaxComplianceReviewCycles, "--max-compliance-review-cycles"),
            maxAdversarialReviewCycles: ClearableCapOption.Parse(settings.MaxAdversarialReviewCycles, "--max-adversarial-review-cycles"),
            maxFinalFullPassRounds: ClearableCapOption.Parse(settings.MaxFinalFullPassRounds, "--max-final-full-pass-rounds"),
            lifetimeReviewCycleBudget: ClearableCapOption.Parse(settings.LifetimeReviewCycleBudget, "--lifetime-review-cycle-budget"),
            // 'none' is mapped here beside the option that documents it, the --jira idiom: it is a
            // perfectly renderable template on its own (a literal branch name every task would
            // collide on), so the word can only mean "clear this" at the level that says so.
            // BranchNameTemplate.Parse reads blank as the default too, which is what makes a bare
            // --branch-template "" clear it the way --backlog-routing "" clears its guidance.
            branchNameTemplate: settings.BranchTemplate is { } branchTemplate
                ? Optional<BranchNameTemplate>.Of(ClearingWord(branchTemplate)
                    ? BranchNameTemplate.Default
                    : BranchNameTemplate.Parse(branchTemplate))
                : setsLinearConvention
                    ? Optional<BranchNameTemplate>.Of(BranchNameTemplate.LinearConvention)
                    : Optional<BranchNameTemplate>.None,
            // Blank/"default" clearing and the recognized-value parse both happen inside the
            // decider (ReviewStageCompositionValidation.VetInput), so the raw input rides through
            // unchanged here — the same "the decider is the one place that enforces the closed
            // set" discipline BacklogPolicy's own doc already states.
            reviewStageComposition: settings.ReviewStageComposition is { } composition
                ? Optional<string?>.Of(composition)
                : Optional<string?>.None,
            reviewStageCompositionAcknowledged: settings.AcceptReducedReview,
            autoPrReview: settings.AutoPrReview is { } autoPrReview
                ? Optional<AutoPrReviewSpeed>.Of(AutoPrReviewSpeed.Parse(autoPrReview))
                : Optional<AutoPrReviewSpeed>.None,
            // No clearing word: off IS the default, so "restore the default" and "turn it off"
            // are the same act, and a third word for it would only invite the reader to think
            // they differ. What distinguishes them is whether anything was recorded at all, which
            // ReviewDriveSetting reads off the stream rather than off a value.
            qaReviewDrive: settings.QaReviewDrive is { } qaReviewDrive
                ? Optional<bool>.Of(ReviewDriveSetting.ParseOnOff(qaReviewDrive, "--qa-review-drive"))
                : Optional<bool>.None,
            acceptedBrokenGate: acceptedBrokenGateValue,
            maxParallelTasks: maxParallelTasks,
            // 'default' is the clearing word and reaches ProjectPriority.Parse as the word rather
            // than as a tier, the --commit-style idiom: it restores 'normal', which is the tier
            // the rotation itself runs in, so clearing a focus and never setting one read alike.
            priority: settings.Priority is { } priority
                ? Optional<ProjectPriority>.Of(ProjectPriority.Parse(priority))
                : Optional<ProjectPriority>.None,
            claimGate: settings.ClaimGate is { } claimGate
                ? Optional<ClaimGate>.Of(ClaimGate.Parse(claimGate))
                : Optional<ClaimGate>.None,
            ciPolicy: settings.Ci is { } ciPolicy
                ? Optional<CiPolicy>.Of(CiPolicy.Parse(ciPolicy))
                : Optional<CiPolicy>.None,
            orchestratorFeed: settings.OrchestratorFeed is { } orchestratorFeed
                ? Optional<OrchestratorFeedLevel>.Of(OrchestratorFeedLevel.Parse(orchestratorFeed))
                : Optional<OrchestratorFeedLevel>.None,
            courierMaxWaitSeconds: ClearableCapOption.Parse(settings.CourierMaxWait, "--courier-max-wait"),
            takePolicy: settings.TakePolicy is { } takePolicy
                ? Optional<TakePolicy>.Of(TakePolicy.Parse(takePolicy))
                : Optional<TakePolicy>.None,
            takeTimeoutMinutes: takeTimeoutMinutes,
            // 'default' is the clearing word and reaches CloseLinkedIssueRule.Parse as the word
            // rather than as a rule, the --priority idiom: it restores when-all-tasks-close, the
            // rule a new project starts in, so clearing an override and never setting one read
            // alike.
            closeLinkedIssue: settings.CloseLinkedIssue is { } closeLinkedIssue
                ? Optional<CloseLinkedIssueRule>.Of(CloseLinkedIssueRule.Parse(closeLinkedIssue))
                : Optional<CloseLinkedIssueRule>.None,
            // Blank clears the whole list, the ContextLinks/VerifyCommands idiom: an empty
            // --never-close-labels "" is how a human removes every label without touching the
            // rule that reads them.
            neverCloseLabels: settings.NeverCloseLabels is { } neverCloseLabels
                ? Optional<IReadOnlyList<string>>.Of(
                    neverCloseLabels.IsBlank() ? [] : neverCloseLabels.Split(',', StringSplitOptions.TrimEntries))
                : Optional<IReadOnlyList<string>>.None,
            // 'default' is mapped here beside the option that documents it, the --branch-template
            // idiom: it is a perfectly legal house style on its own (a project could genuinely want
            // its conventions to read "default"), so the word can only mean "restore the platform's"
            // at the level that says so. Blank already parses to the default inside the decider,
            // which is what makes a bare --writing-conventions "" restore it too.
            writingConventions: settings.WritingConventions is { } conventions
                ? Optional<WritingConventions>.Of(DefaultWord(conventions)
                    ? WritingConventions.Default
                    : WritingConventions.Parse(conventions))
                : Optional<WritingConventions>.None,
            // No clearing word, deliberately, unlike the settings above it: this one is a plain
            // two-state switch, so 'off' already IS the way back from 'on' and a third word
            // meaning "the default, which is on" would be a second spelling of one of the two.
            // h9k project show still separates the default from a recorded choice, through
            // ReviewDriveSetting rather than through a value nobody can type.
            designReviewDrive: settings.DesignReviewDrive is { } designReviewDrive
                ? Optional<bool>.Of(ReviewDriveSetting.ParseOnOff(designReviewDrive, "--design-review-drive"))
                : Optional<bool>.None,
            // 'default' is mapped here beside the option that documents it, the --priority idiom:
            // a project could genuinely want a glob that reads "default" as one of its own
            // additions, so the word can only mean "clear this project's own additions" at the
            // level that says so — never at the level that matches a changed path against it.
            nonExecutablePaths: nonExecutablePaths,
            // No clearing word, the identical --design-review-drive/--qa-review-drive shape: this
            // is a plain two-state switch and 'off' already IS the way back from 'on'.
            // h9k project show still separates the default (on) from a recorded choice through
            // SecurityReviewSetting rather than through a value nobody can type.
            securityReview: settings.SecurityReview is { } securityReview
                ? Optional<bool>.Of(SecurityReviewSetting.ParseOnOff(securityReview, "--security-review"))
                : Optional<bool>.None,
            linearTeam: linearTeam,
            // No clearing word, the identical --security-review shape: a plain two-state switch where 'off' is
            // already the way back from 'on'. h9k project show separates the default from a recorded choice
            // through ChallengeRequirement rather than through a value nobody can type.
            requireChallenge: settings.RequireChallenge is { } requireChallenge
                ? Optional<bool>.Of(ChallengeRequirement.ParseOnOff(requireChallenge, "--require-challenge"))
                : Optional<bool>.None,
            // No clearing word, the --require-challenge shape: a plain two-state switch where 'off' is already the way back from 'on'.
            takesFeedbackStep: settings.FeedbackStep is { } feedbackStep
                ? Optional<bool>.Of(ChallengeRequirement.ParseOnOff(feedbackStep, "--feedback-step"))
                : Optional<bool>.None,
            claudeCodeConnectionId: claudeCodeConnectionId,
            mergeMethod: settings.MergeMethod is { } mergeMethod
                ? Optional<MergeMethod>.Of(MergeMethod.Parse(mergeMethod))
                : Optional<MergeMethod>.None,
            // No clearing word, the --require-challenge shape: a plain two-state switch where 'on' is the default.
            autoPrReviewHere: settings.AutoPrReviewHere is { } autoPrReviewHere
                ? Optional<bool>.Of(AutoPrReviewSetting.ParseOnOffHere(autoPrReviewHere, "--auto-pr-review-here"))
                : Optional<bool>.None);

        ProjectSettingsChanged changed = BuildChangedEvent(acceptedBrokenGateValue: false);

        // After every refusal the decider can give without a network call (the one-tracker rule
        // among them) and before anything is recorded: a team nobody can see is not bound.
        LinearTeam? confirmedTeam = boundTeam.HasValue
            ? await ConfirmLinearTeamAsync(
                await WorkItemConnections.LinearProviderAsync(session, cancellationToken), boundTeam, cancellationToken)
            : null;

        if (verifyCommands is { HasValue: true, Value: { } gatesToValidate })
        {
            // Only gates whose recorded configuration is actually about to change, never the
            // whole resolved list unconditionally (independent pre-PR review, cycle 1, conformance
            // lens, low): a bare --verify-gate-filter re-designating which already-configured gate
            // is host-coupled used to re-run every OTHER unrelated gate against a clean checkout
            // too, holding the checkout lock and paying this project's own 11-12 minute suite for a
            // change that touched none of their commands. VerifyCommand's own record equality
            // already covers Command and HostCoupledFilter together, so a gate whose filter just
            // changed is still caught (ApplyHostCoupledGateFilter clears the old designee's filter
            // too, so both the old and new host-coupled gate are validated, and only them).
            //
            // PathSet is left out of that comparison: it decides when a gate runs, never what its
            // command does, so a bare --verify-gate-paths must not re-run the whole gate against a
            // clean checkout, or refuse over a gate already broken on base that --accept-broken-gate
            // cannot acknowledge without --verify (independent pre-PR review, cycle 1, adversarial
            // lens, medium).
            //
            // Unless this same invocation is also moving the checkout a gate would run against
            // (--home or --repo passed alongside --verify): an unchanged gate record is still
            // being attached to a repository it was never once run against, which record equality
            // against the OLD checkout can never catch (independent pre-PR review, cycle 3,
            // adversarial lens, low — validationTarget above was built for exactly this
            // combination, and narrowing to changedGates alone left it dead code for a gate whose
            // command didn't change). Falls back to the whole resolved list rather than trying to
            // diff two different checkouts' worth of "changed".
            bool checkoutChanging = homeDirectory.HasValue || repositoryPath.HasValue;
            IReadOnlyList<VerifyCommand> changedGates = checkoutChanging
                ? gatesToValidate
                : GatesChangedForValidation(gatesToValidate, details.VerifyCommands);
            if (changedGates.Count > 0)
            {
                bool acceptedBrokenGate = await ValidateGatesAgainstCleanBaseAsync(
                    validationTarget, changedGates, settings.AcceptBrokenGate, cancellationToken);
                if (acceptedBrokenGate)
                {
                    changed = BuildChangedEvent(acceptedBrokenGateValue: true);
                }
            }
        }

        // idea 202383dc, M2a: the team half rides its own event so it can replicate while
        // `changed` itself stays node-scoped — appended only when this change actually touched a
        // team field, so a plain --model or --home change never adds a no-op companion.
        List<object> settingsEvents = [changed];
        if (ProjectTeamSettingsChanged.From(changed) is { } teamChanged)
        {
            settingsEvents.Add(teamChanged);
        }

        // A request, never a setting: it rides along in the same append so one command is one
        // commit, but it carries no field and changes nothing about how the project runs. The
        // daemon's own sweep is what answers it.
        if (settings.DiscoverRunSkill)
        {
            settingsEvents.Add(ProjectDecider.RequestRunSkillDiscovery(details.Id, context.OwnerId, changedAt));
        }

        // A node runs a project's verify gates only after its own operator has accepted that exact
        // gate set (security review idea 6be68ee2, process-injection finding 1, the local half).
        // --verify, --verify-gate-filter and --verify-gate-paths are the only flags that feed
        // VerifyCommand.Fingerprint, and verifyCommands.HasValue is exactly "one of them was passed
        // this invocation" — either --verify, where the operator just typed the gates into this very
        // command, or a bare --verify-gate-filter or --verify-gate-paths, which the refusal in
        // FoldGateFlags already limited to a gate list this node had already accepted (so this
        // append only ever re-records that same list, now carrying the filter or path set). Either way the operator who just ran this command IS the accepting operator,
        // so acceptance rides the same SaveChangesAsync as the settings event rather than a second
        // command: a node can never hold itself on its own local change.
        if (verifyCommands is { HasValue: true, Value: { } acceptedGates })
        {
            settingsEvents.Add(new ProjectGateSetAccepted(details.Id, acceptedGates, context.OwnerId, changedAt));
        }

        session.Events.Append(details.Id, settingsEvents);
        await session.SaveChangesAsync(cancellationToken);
        await Doorbell.RingAsync($"project-changed:{details.Id}", cancellationToken);

        AnsiConsole.MarkupLine($"[green]Project '{details.Name.EscapeMarkup()}' settings updated.[/]");

        if (claudeCodeConnectionId.HasValue)
        {
            ClaudeCodeAccount boundAccount = ClaudeCodeAccount.For(
                connections.FirstOrDefault(connection => connection.Id == claudeCodeConnectionId.Value));
            AnsiConsole.MarkupLine(ClaudeCodeAccountOption.BindingConsequence(boundAccount).EscapeMarkup());
        }

        foreach (string line in LinearBindingNotes(
            details.Name, project.LinearTeam, boundTeam, confirmedTeam, setsLinearConvention,
            clearedTeam: settings.Linear is not null && !boundTeam.HasValue && project.LinearTeam.HasValue
                && settings.BranchTemplate is null,
            details.BranchNameTemplate))
        {
            AnsiConsole.MarkupLine(line);
        }

        if (settings.DiscoverRunSkill)
        {
            AnsiConsole.MarkupLine(
                "[green]Run-skill discovery requested.[/] The daemon surveys the repository on its next "
                + "run-skill sweep and dispatches a read-only session to compose the skill when there is "
                + $"something to read. Watch it land: h9k project run-skill show {details.Name.EscapeMarkup()}");
        }

        // The refusal path names the consequence (ProjectDecider.ChangeSettings's own call into
        // RefuseWithoutAcknowledgment); the accepted path has to name it too, or the only operator
        // who ever reads it is the one who tried the command without --accept-reduced-review
        // first (task: removing a load-bearing guarantee names the decision it overrides at set
        // time and requires the consequence to be acknowledged in the command's own output;
        // independent pre-PR review, cycle 1, both lenses). ReviewStageCompositionAcknowledged is
        // already clamped true only when a value that genuinely needed it was actually accepted,
        // so a non-null composition is guaranteed here.
        if (changed.ReviewStageCompositionAcknowledged
            && ReviewStageCompositionValidation.DescribeAcceptedConsequence(
                ReviewStageComposition.FromInput(changed.ReviewStageComposition.Value)) is { Length: > 0 } consequence)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]review-stage-composition consequence: {consequence}[/]");
        }

        // Setting anything but off is a standing consent that a GitHub reviewer assignment, not a
        // human at this CLI, starts work from here on — the #34 amendment's own second human act
        // (PLAN.md §16), so the consequence including its cost is said out loud at the moment
        // consent is given rather than discovered later on a busy queue or a surprising bill.
        // Off says its own consequence too, since Decisions Log #161 flipped the default: it is no
        // longer "leave it as it was" but a deliberate opt-out of behaviour that is otherwise on,
        // and what it costs — every review GitHub requests here waits for a human — belongs at the
        // moment that choice is made rather than discovered on a quiet board three days later,
        // which is exactly the origin incident.
        if (settings.AutoPrReview is not null && AutoPrReviewSpeed.Parse(settings.AutoPrReview) is { } speed)
        {
            AnsiConsole.MarkupLine(AutoPrReviewConsequence(speed));
        }

        if (settings.AutoPrReviewHere is not null)
        {
            AnsiConsole.MarkupLine(AutoPrReviewHereConsequence(
                AutoPrReviewSetting.ParseOnOffHere(settings.AutoPrReviewHere, "--auto-pr-review-here"), details.Name));
        }

        // The same discipline, for the other setting that decides how much of the product a
        // review actually sees. Both directions say their consequence: turning driving off is
        // the one that costs something a reader of a later report would otherwise have to infer,
        // and turning it on is a standing consent that a review session may start this project's
        // app on this machine.
        if (settings.DesignReviewDrive is not null)
        {
            AnsiConsole.MarkupLine(
                ReviewDriveSetting.ParseOnOff(settings.DesignReviewDrive, "--design-review-drive")
                    ? "[dim]Design reviews here may now stand the product up: the session launches the app on "
                      + "the review checkout on an ephemeral port it reports, walks the changed user-facing "
                      + "flows, screenshots them, audits each walked screen for accessibility, and tears it "
                      + "down. It still needs a run skill on this project's ledger; with none, the review is "
                      + "code-and-design-file only and says so.[/]"
                    : "[yellow]Design reviews here are now code-and-design-file only: no session will start "
                      + "this project's app, so nothing in a design report will have been seen running. The "
                      + "report states that plainly rather than leaving it to be assumed. Turn it back on:[/] "
                      + $"h9k project set {details.Name.EscapeMarkup()} --design-review-drive on");
        }

        // The same discipline, applied to the other setting that lets an agent do something to
        // this machine rather than only read it: turning drive on is a standing consent that a
        // review session starts this project's product here and drives a browser against it, on
        // every QA review from now on rather than the one in front of the operator. Off says its
        // own consequence too, because what it costs is real — a verdict that genuinely needs the
        // running product becomes a walk-through for a human instead of an answer.
        if (settings.QaReviewDrive is { } qaDriveWord)
        {
            AnsiConsole.MarkupLine(ReviewDriveSetting.ParseOnOff(qaDriveWord, "--qa-review-drive")
                ? "[yellow]From now on, a QA review of a pull request here may start this project's "
                  + "product from its run skill on an ephemeral port and drive the changed flows through "
                  + "browser automation before it reports. That is a real process on this machine, on "
                  + "every QA review rather than one you are watching; the session reports the port and "
                  + "tears the product down, and a project with no run skill still drives nothing "
                  + "because there is nothing to launch it with.[/]"
                : "[yellow]QA reviews here will read the diff and run the end-to-end tests and never "
                  + "start the product. Anything a verdict genuinely needs the running product for comes "
                  + "back as a human walk-through written out step by step, which is a person's time "
                  + "rather than an answer.[/]");
        }

        // Said at the moment of consent and only then, the discipline every standing consequence
        // in this command follows: a tier is standing state h9k project show reports, so an
        // unrelated h9k project set must not repeat it. What it buys and what it costs are both
        // named, because a tier reorders other projects' work as much as it advances this one's.
        if (settings.Priority is not null)
        {
            AnsiConsole.MarkupLine(PriorityConsequence(ProjectPriority.Parse(settings.Priority), details.Name));
        }

        // Same reasoning, applied to the other setting that moves a go signal outside this CLI:
        // turning the gate on is a standing consent that the tracker's assignment field, not an
        // h9k command, is what starts linked work here — and that a tracker nobody can reach
        // stops it. Said at the moment of consent rather than discovered on a quiet board.
        if (settings.ClaimGate is not null && ClaimGate.Parse(settings.ClaimGate) == ClaimGate.TrackerAssignee)
        {
            AnsiConsole.MarkupLine(
                "[yellow]From now on, a task in this project linked to a Jira card, a GitHub issue, or a Linear issue is "
                + "claimed on this install only while the tracker shows that item assigned to this "
                + "install's own tracker identity — the tracker's assignment becomes the one act that "
                + "hands out work, so two teammates' installs cannot both run the same card. h9k task "
                + "queue still queues and warns (h9k task assign only records who holds a task and never reads the gate, "
                + "except with --take); the dispatcher, h9k task drive and h9k task start "
                + "refuse. There is no override flag, and a tracker this install cannot read holds the "
                + "claim rather than releasing it. From an interactive terminal, h9k task queue offers "
                + "to take an item nobody holds — h9k task queue --take does it without asking — so "
                + "satisfying the gate stays one command rather than a second trip to the tracker; that "
                + "is the one place Hall9k writes to your board, and only ever onto an item nobody "
                + "holds.[/]");
        }

        // Same reasoning again: take-policy ask hands every cooperative claim request in this
        // project to a human rather than letting the holder's own node answer it, which is worth
        // saying once at the moment of consent.
        if (settings.TakePolicy is not null && TakePolicy.Parse(settings.TakePolicy) == TakePolicy.Ask)
        {
            AnsiConsole.MarkupLine(
                "[yellow]From now on, a cooperative claim request against this project (h9k task take with "
                + "no --force) parks for the holder's own human instead of being answered automatically — "
                + "it shows in h9k status, and h9k task grant <id> or h9k task refuse <id> --reason is the "
                + "way to answer it.[/]");
        }

        // Said at the moment of consent, the same discipline every standing consequence above
        // follows: 'on-closeout' is the one value that closes an issue unconditionally, every
        // time, without waiting to see whether the issue covers more than this one task — worth
        // naming once here rather than discovered the first time an epic's tracking issue closes
        // on its first linked task's merge.
        if (settings.CloseLinkedIssue is not null && CloseLinkedIssueRule.Parse(settings.CloseLinkedIssue) == CloseLinkedIssueRule.OnCloseout)
        {
            AnsiConsole.MarkupLine(
                "[yellow]From now on, a task in this project linked to a GitHub issue closes that issue "
                + "the moment its own pull request merges, in the same step as the merge note — even if "
                + "another task in this project also links it. Use 'never' for an issue that is not one "
                + "unit of work (an epic, a PRD, an ADR), or --never-close-labels to exempt it by label.[/]");
        }

        // The home's AGENTS.md is a render of exactly the facts this command changes (the Jira
        // binding and the remote drive its tool list), so it is rewritten here rather than left
        // to drift until somebody re-runs project init. Best effort by design: a home that is
        // recorded but not yet materialised has nothing to write into, and that is not a reason
        // to fail a settings change that already landed.
        ProjectDetails updated = (await session.LoadAsync<ProjectDetails>(details.Id, cancellationToken))!;

        foreach (string line in ParallelTasksNotes(settings, updated))
        {
            AnsiConsole.MarkupLine(line);
        }

        // {key} resolves reliably only on a task that already carries its reference before
        // dispatch — adopted with --from-issue/--from-jira, or linked by hand with
        // link-jira/link-issue while still a Draft. A task the platform publishes and
        // dispatches itself races its own card creation instead — a jira card is minted minutes
        // later by a separately dispatched session, and even github-issues' inline gh issue
        // create can lose the race against the dispatch loop's five-second poll — so most tasks
        // on a project templating {key} under either policy cut a branch reading 'no-key' rather
        // than the card's own key. Warn only when this invocation actually touched one of the two
        // settings that together produce the mismatch, so an unrelated h9k project set does not
        // repeat it every time.
        if ((settings.BranchTemplate is not null || settings.Backlog is not null)
            && updated.BranchNameTemplate.UsesToken(BranchNameTemplate.KeyToken)
            && (updated.BacklogPolicy == BacklogPolicy.Jira || updated.BacklogPolicy == BacklogPolicy.GitHubIssues))
        {
            AnsiConsole.MarkupLine(
                $"[yellow]'{updated.BranchNameTemplate.Value.EscapeMarkup()}' templates {{key}}, and this "
                + $"project's backlog policy is {updated.BacklogPolicy.Value.EscapeMarkup()}[/] — a task the "
                + "platform publishes and dispatches itself usually has no linked item yet at that point (the "
                + "card is minted after dispatch, not before), so most of this project's own branches will "
                + "read 'no-key' rather than a resolved key. {key} resolves reliably only on a task that "
                + "already carries its reference before dispatch — adopted with --from-issue or --from-jira, "
                + "or linked by hand with h9k task link-jira/link-issue while still a Draft.");
        }

        // Said when this invocation touched either setting, so setting the text first and the policy
        // later is caught as well as the reverse, and an unrelated h9k project set stays quiet.
        if (LinearRoutingNote(settings.Backlog is not null || settings.BacklogRouting is not null, updated) is { } routingNote)
        {
            AnsiConsole.MarkupLine(routingNote);
        }

        // A template of the project's own that cannot carry a Linear identifier means Linear never
        // links its pull requests. Said when this invocation touched either setting, so an unrelated
        // h9k project set does not repeat it.
        if ((boundTeam.HasValue || settings.BranchTemplate is not null)
            && LinearTemplateWarning(updated) is { } templateWarning)
        {
            AnsiConsole.MarkupLine(templateWarning);
        }

        if (updated.HomeDirectory.HasValue && Directory.Exists(updated.HomeDirectory.Value))
        {
            List<ProjectHomeStep> homeSteps = [ProjectAgentsDocument.Write(updated.HomeDirectory.Value, updated)];

            // recipes/settings.json (task: an operator starts a lean node or project orchestrator
            // window) pins whatever model and effort this project resolved to at the last h9k
            // project init — re-rendered here too, or a
            // --model/--orchestrator-model/--orchestrator-effort change just recorded above would
            // leave the project's own orchestrator window reading a stale one until somebody
            // happened to re-run h9k project init (independent pre-PR review, cycle 1, adversarial
            // lens; the same gap for --orchestrator-effort, task: the orchestrator window's effort
            // becomes a rendered project and node setting).
            if (settings.Model is not null || settings.OrchestratorModel is not null || settings.OrchestratorEffort is not null)
            {
                ConfigFileReadResult operatingSettingsRead = await PlatformConfigFile.TryReadOperatingSettingsAsync(cancellationToken);
                string resolvedOrchestratorModel = OrchestratorModel.ForProject(
                    updated.OrchestratorModel, updated.Model, operatingSettingsRead.Settings);
                AgentEffort resolvedOrchestratorEffort = OrchestratorEffort.ForProject(
                    updated.OrchestratorEffort, operatingSettingsRead.Settings);
                if (operatingSettingsRead.Problem is { } settingsProblem)
                {
                    homeSteps.Add(ProjectHomeStep.Skipped(
                        $"{settingsProblem.Message} The orchestrator recipe's settings.json resolves to "
                        + $"{resolvedOrchestratorModel} for its model this pass — fix the file, then re-run "
                        + "h9k project set to confirm that is still what you expect."));
                }

                homeSteps.Add(RecipeSettingsDocument.WriteStep(
                    ProjectHomePaths.RecipeSettingsFile(updated.HomeDirectory.Value), resolvedOrchestratorModel,
                    resolvedOrchestratorEffort));
            }

            ProjectHomeRecipe.Report(homeSteps);
        }
        else if (updated.HomeDirectory.HasValue)
        {
            AnsiConsole.MarkupLine(
                $"[yellow]{updated.HomeDirectory.Value.EscapeMarkup()} does not exist yet[/] — create the shape "
                + $"there with: h9k project init {details.Name.EscapeMarkup()}");
        }

        return ExitCodes.Ok;
    }

    /// <summary>
    /// Whether this binding also sets the branch template to <c>{key}-{slug}</c>: only the first time
    /// a team is bound (none was ever bound, even one since cleared), only on a project still on the
    /// default template, and only when the same command passes no <c>--branch-template</c> of its own.
    /// Changing the team on a bound project, or rebinding after a clear, never sets it, so an
    /// operator's <c>--branch-template none</c> stays undone.
    /// </summary>
    internal static bool SetsLinearConvention(
        bool teamEverBound, LinearTeamKey boundTeam, string? branchTemplateOption, BranchNameTemplate current) =>
        boundTeam.HasValue
        && !teamEverBound
        && branchTemplateOption is null
        && current == BranchNameTemplate.Default;

    /// <summary>
    /// Confirms through the install's Linear connection that a team with this key is visible, and
    /// refuses otherwise. The refusal says both things Linear's answer can mean, because it answers
    /// the same way for a team that does not exist and for one a team-limited key may not see.
    /// </summary>
    internal static async Task<LinearTeam> ConfirmLinearTeamAsync(
        LinearWorkItemProvider provider, LinearTeamKey team, CancellationToken cancellationToken) =>
        await provider.FindTeamAsync(team, cancellationToken)
            ?? throw new DomainNotFoundException(
                $"Linear shows no team with the key {team.Value} to this install's connection in "
                + $"{provider.Workspace}, so nothing was bound. The team may not exist, or the key may be "
                + "limited to other teams: check the key (the ENG in ENG-123) in Linear, and that the API "
                + "key registered with h9k connection add linear can see that team.");

    /// <summary>
    /// The note for routing text that does nothing: it is read by the Jira agent and as a GitHub label
    /// list, and issues Hall9k creates in Linear carry no labels. Null unless the command touched the
    /// policy or the text and left the project with both.
    /// </summary>
    internal static string? LinearRoutingNote(bool touchedPolicyOrRouting, ProjectDetails updated) =>
        touchedPolicyOrRouting && updated.BacklogPolicy == BacklogPolicy.Linear && updated.BacklogRoutingGuidance.IsNotBlank()
            ? "[yellow]--backlog-routing is ignored under the backlog policy linear:[/] [dim]issues Hall9k "
                + "creates in Linear carry no labels, so the routing text on this project does nothing. "
                + $"Clear it with h9k project set {updated.Name.EscapeMarkup()} --backlog-routing \"\".[/]"
            : null;

    /// <summary>
    /// The warning for a Linear project whose own branch template has no <c>{key}</c>, or null when
    /// there is nothing to warn about. The default template is not warned about: a project on it that
    /// chose <c>--branch-template none</c> after binding made that choice on purpose.
    /// </summary>
    internal static string? LinearTemplateWarning(ProjectDetails project) =>
        ProjectTracker.IsLinear(project.LinearTeam)
        && project.BranchNameTemplate != BranchNameTemplate.Default
        && !project.BranchNameTemplate.UsesToken(BranchNameTemplate.KeyToken)
            ? $"[yellow]'{project.BranchNameTemplate.Value.EscapeMarkup()}' has no {{key}}, and Linear links a "
              + "pull request to its issue through the identifier in the branch name, so this project's "
              + "pull requests will not be linked. To cut branches Linear can follow: "
              + $"h9k project set {project.Name.EscapeMarkup()} --branch-template \"{{key}}-{{slug}}\"[/]"
            : null;

    /// <summary>
    /// What a Linear binding change says out loud: the team confirmed, the branch template it set (and
    /// the undo), or, when the binding was cleared, that the template was left alone.
    /// </summary>
    internal static IReadOnlyList<string> LinearBindingNotes(
        string projectName, LinearTeamKey previousTeam, LinearTeamKey boundTeam, LinearTeam? confirmedTeam,
        bool setsConvention, bool clearedTeam, BranchNameTemplate templateBefore)
    {
        List<string> notes = [];
        string name = projectName.EscapeMarkup();
        if (confirmedTeam is not null)
        {
            notes.Add(
                $"[green]Linear is now {name}'s one tracker[/]: team {confirmedTeam.Key.EscapeMarkup()} "
                + $"({ExternalText.OneLineMarkup(confirmedTeam.Name)}) was confirmed through the Linear connection.");
        }

        if (setsConvention)
        {
            notes.Add(
                $"[green]Branch template set to {BranchNameTemplate.LinearConvention.Value.EscapeMarkup()}[/] "
                + "(it was the default): Linear links a pull request to its issue through the identifier in the "
                + "branch name, and the default task/{shortid}-{slug} carries none. To undo it: "
                + $"h9k project set {name} --branch-template none");
        }

        if (clearedTeam)
        {
            notes.Add(
                $"[yellow]The branch template is unchanged[/] ({templateBefore.Value.EscapeMarkup()}): clearing "
                + $"the Linear team ({previousTeam.Value.EscapeMarkup()}) does not touch it. To restore the "
                + $"default: h9k project set {name} --branch-template none. Links already on tasks keep "
                + "their provider and stay readable.");
        }

        return notes;
    }

    /// <summary>
    /// Everything this invocation has to say out loud about the per-project run ceiling
    /// (Decisions Log #140), in the order an operator reads it: what the quiet alias just wrote,
    /// what a pause now means, and — the migration itself — that a session-denominated value this
    /// project recorded under the old setting is retired rather than converted.
    /// <para>
    /// The retirement is named here, in the command's own output, because the value is not
    /// carried over: the old <c>--max-parallel</c> was recorded and displayed only, never
    /// enforced, so converting its number into a setting that IS enforced would newly throttle a
    /// project on a number nobody chose under enforcement. Naming it is how an operator who set
    /// it learns their ceiling is uncapped until they say otherwise.
    /// </para>
    /// <para>
    /// It is deliberately the one note here NOT gated on this invocation having touched the cap —
    /// unlike the pause, which is a standing state <c>h9k project show</c> and <c>h9k status</c>
    /// report. An unmigrated value is a nudge that self-clears the moment the new ceiling is set,
    /// so repeating it on an unrelated change is the point rather than noise.
    /// </para>
    /// <para>
    /// A recorded 3 is indistinguishable from the old default of 3
    /// (<see cref="ProjectAggregate.LegacyMaxParallelAgentsDefault"/>), so that one value earns no
    /// notice — retiring a 3 and retiring an absence come to the identical enforced behaviour
    /// (uncapped), which is exactly the case where the notice would have nothing to add.
    /// </para>
    /// </summary>
    internal static IReadOnlyList<string> ParallelTasksNotes(Settings settings, ProjectDetails project)
    {
        bool setTheCap = settings.MaxParallelTasks is not null || settings.MaxParallelAlias is not null;
        List<string> notes = [];
        if (settings.MaxParallelTasks is null && settings.MaxParallelAlias is not null)
        {
            notes.Add(
                "[dim]--max-parallel is the quiet alias of --max-parallel-tasks now, and it set this project's "
                + "ceiling in TASK RUNS rather than the agent sessions the old setting counted (Decisions Log "
                + "#140).[/]");
        }

        // Said at the moment of consent and only then, the discipline the branch-template/backlog
        // warning below already states: an unrelated h9k project set on a project that has been
        // paused for a week must not repeat its standing consequence every time. h9k project show
        // and h9k status are where that standing state is read.
        if (setTheCap && project.MaxParallelTasks == 0)
        {
            notes.Add(
                $"[yellow]Project '{project.Name.EscapeMarkup()}' is paused: a cap of 0 holds its ready tasks "
                + "even when this node sits idle, and nothing raises it on its own. Runs already live finish "
                + "normally; h9k status names what is held.[/]");
        }

        if (project.MaxParallelTasks is null
            && project.MaxParallelAgents != ProjectAggregate.LegacyMaxParallelAgentsDefault)
        {
            notes.Add(
                $"[yellow]Migration: this project recorded --max-parallel {project.MaxParallelAgents} under the "
                + "retired session-denominated setting. That value is retired rather than converted — nothing "
                + "ever enforced it, so its number is not carried into a ceiling that is enforced — and this "
                + "project is uncapped until you set one:[/] "
                + $"h9k project set {project.Name.EscapeMarkup()} --max-parallel-tasks <n>");
        }

        return notes;
    }

    /// <summary>
    /// What was just agreed to, and its cost — printed once, at the moment of consent, because
    /// this setting is the standing half of the #34 amendment's two human acts (PLAN.md §16):
    /// an assigner's GitHub click is the other, and it should not be a surprise what that click
    /// now does or what it costs on this project going forward.
    /// </summary>
    private static string AutoPrReviewConsequence(AutoPrReviewSpeed speed) => speed switch
    {
        var s when s == AutoPrReviewSpeed.Off =>
            "[yellow]From now on, a pull request GitHub assigns to this install's own login in this "
            + "project's repo mints nothing — this is an explicit opt-out of behaviour that is otherwise on "
            + "for every project (Decisions Log #161), and it holds until you change it. Every request is "
            + "still observed and recorded: h9k status shows each one as a needs-you row naming the pull "
            + "request and how to end the wait — taking the review by hand, and turning this setting back "
            + "on for the requests new enough to start on their own — so the state is visible rather than "
            + "silent.[/]",
        var s when s == AutoPrReviewSpeed.Normal =>
            "[yellow]From now on, a pull request GitHub assigns to this install's own login in this "
            + "project's repo mints, publishes, and assigns a pr-review task automatically — no human runs "
            + "h9k task add --from-pr for it. It joins the ordinary dispatch queue like any other assigned "
            + "task, at the cost of one more task competing for this node's normal rotation.[/]",
        var s when s == AutoPrReviewSpeed.First =>
            "[yellow]From now on, a pull request GitHub assigns to this install's own login in this "
            + "project's repo mints, publishes, and assigns a pr-review task automatically, marked "
            + "queue-first — it takes the next free dispatch slot regardless of assignment age, ahead of "
            + "everything already waiting, at the cost of whatever it displaces from that slot.[/]",
        var s when s == AutoPrReviewSpeed.Now =>
            "[yellow]From now on, a pull request GitHub assigns to this install's own login in this "
            + "project's repo mints, publishes, and dispatches a pr-review task immediately, ceiling-exempt "
            + "— it starts alongside whatever else is already running on this node, at the cost of an "
            + "extra concurrent agent session outside both the node ceiling h9k config set "
            + "--max-concurrent-task-runs enforces and this project's own --max-parallel-tasks cap.[/]",
        _ => string.Empty,
    };

    /// <summary>
    /// What this node's own switch just did. Off names the mint hold, because a peer node that sorts
    /// after this one still waits out its own hold before minting a request this node no longer mints.
    /// </summary>
    private static string AutoPrReviewHereConsequence(bool onHere, string projectName) => onHere
        ? "[yellow]From now on, this node mints and dispatches automatic pull request reviews for this project "
          + "again, at the project's team --auto-pr-review speed. A review request that is still standing mints "
          + "on its next sweep. Recorded on this node only.[/]"
        : "[yellow]From now on, this node mints no pr-review task and dispatches no mention follow-up lap for "
          + "this project. It still records every review request and mention, and h9k status shows them. The "
          + "team --auto-pr-review speed is unchanged, so your other nodes and your teammates' keep reviewing. "
          + "Recorded on this node only. If this node's id sorts lowest in your fleet, a peer that reviews still "
          + "waits out its own mint hold before minting; h9k config set --auto-pr-review-mint-hold 0 on that "
          + $"node removes the wait. Turn it back on here with: h9k project set {projectName.EscapeMarkup()} "
          + "--auto-pr-review-here on[/]";

    /// <summary>
    /// What a tier change just did, in the terms the operator will judge it by (Decisions Log
    /// #141): what it buys, what it costs the other projects, and — for the higher tier — that it
    /// is self-releasing, which is the one property that decides whether a pause or a tier is the
    /// right lever. Every tier gets a line, the clearing one included, because "back in the
    /// rotation" is the outcome somebody who just dropped a focus is checking for.
    /// </summary>
    private static string PriorityConsequence(ProjectPriority priority, string projectName)
    {
        string project = projectName.EscapeMarkup();
        return priority switch
        {
            { } tier when tier == ProjectPriority.High =>
                $"[yellow]From now on, project '{project}' wins every free dispatch slot over every "
                + "lower-tier project while it has ready work, at the cost of holding their queues back for "
                + "as long as that lasts. It releases itself: the moment this project's queue drains, the "
                + "others resume with no command from you. Nothing preempts — runs already live finish "
                + "normally, whatever the tiers say.[/]",
            { } tier when tier == ProjectPriority.Low =>
                $"[yellow]From now on, project '{project}' takes a free dispatch slot only when no normal- "
                + "or high-tier project has ready work — a standing queue elsewhere can hold it "
                + "indefinitely, and nothing lifts that but a tier change. Runs already live finish "
                + "normally.[/]",
            _ =>
                $"[dim]Project '{project}' is in the default tier: free slots rotate, and whichever eligible "
                + "project has gone longest without a dispatch takes the next one — which of its own tasks "
                + "takes it is decided by rank then oldest assignment.[/]",
        };
    }

    /// <summary>
    /// The word that clears a binding rather than setting one. Spelled out here because "none" is
    /// a well-formed Jira project key and somebody's board could genuinely be called NONE — in
    /// which case this command cannot bind it, which is a real limitation and a cheap one, and far
    /// better than an option with no way to undo it.
    /// </summary>
    private static bool ClearingWord(string value) =>
        value.Trim().Equals("none", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The <see cref="ClearingWord"/> sibling for a setting whose restore word is "default" rather
    /// than "none" — the writing conventions, where "none" would read as "this project has no
    /// conventions" and the truth is that it falls back to the platform's.
    /// </summary>
    private static bool DefaultWord(string value) =>
        value.Trim().Equals("default", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Runs every gate about to be recorded once against a clean checkout of the project's own
    /// base branch, and refuses (or, with <paramref name="acceptBrokenGate"/>, warns loudly and
    /// proceeds) when one of them is actually observed to fail there — the whole point being that
    /// the discovery happens here, once, rather than on the first dispatched run that pays for it
    /// with a full agent session (Windows field report item 11b's own origin incident). Returns
    /// whether a broken gate was in fact recorded under <paramref name="acceptBrokenGate"/>, so the
    /// caller can record that acceptance as an observed fact rather than the bare flag the operator
    /// passed (independent pre-PR review, cycle 1, conformance lens: <c>--accept-broken-gate</c>
    /// used to leave no durable record of what it actually accepted).
    /// <para>
    /// A project with no reachable working checkout yet (no home, or a home whose repo/dev has
    /// never been materialised) cannot be validated at all — that is an honest gap, not a guess,
    /// so it is reported and the gate is still recorded rather than refused for a reason that has
    /// nothing to do with the gate itself. A checkout that IS reachable but cannot be confirmed
    /// clean and on the base branch (an ordinary clone nobody is fast-forwarding, or a shared
    /// repo/dev the operator is mid-edit in) is validated anyway, with the same loud warning —
    /// never silently, and never refused for a reason that may just be the checkout's own local
    /// state rather than the gate (independent pre-PR review, cycle 1, both lenses).
    /// </para>
    /// <para>
    /// A gate whose own attempt is <see cref="GateCheckOutcome.Inconclusive"/> — it could not even
    /// start, or overran its timeout — never counts as a failure: that would be recording an
    /// unobserved verdict as an observed one, the identical mistake this whole check exists to
    /// stop the platform from making about a run's own gate (independent pre-PR review, cycle 1,
    /// adversarial lens, high).
    /// </para>
    /// </summary>
    private static async Task<bool> ValidateGatesAgainstCleanBaseAsync(
        ProjectDetails project, IReadOnlyList<VerifyCommand> gates, bool acceptBrokenGate, CancellationToken cancellationToken)
    {
        string checkout = ProjectCheckout.ForReading(project);
        if (!Directory.Exists(checkout) || ProjectCheckout.IsBare(checkout))
        {
            AnsiConsole.MarkupLine(
                $"[yellow]No working checkout of '{project.Name.EscapeMarkup()}' exists yet at "
                + $"{checkout.EscapeMarkup()}, so whether these gate(s) can pass on a clean "
                + $"'{project.BaseBranch.EscapeMarkup()}' is unobserved rather than confirmed — recorded "
                + $"anyway. h9k project init {project.Name.EscapeMarkup()} creates the checkout this "
                + "validates against next time.[/]");
            return false;
        }

        GitWorktreeManager worktrees = new(new ConsoleWorktreeLogger<GitWorktreeManager>());

        // Only repo/dev is the platform's own to move (ProjectCheckout.IsHomeDevWorktree's own doc
        // comment): a project registered before homes existed points at somebody's ordinary clone,
        // and fast-forwarding that would move a person's working directory under them for a reason
        // they never asked for. That clone is validated against whatever it currently holds instead.
        if (ProjectCheckout.IsHomeDevWorktree(project, checkout))
        {
            CheckoutRefresh refresh = await worktrees.RefreshReadingCheckoutAsync(checkout, project.BaseBranch, cancellationToken);
            if (!refresh.UpToDate)
            {
                AnsiConsole.MarkupLine(
                    $"[yellow]{checkout.EscapeMarkup()} {refresh.Detail.EscapeMarkup()} — validating "
                    + "against whatever it currently holds.[/]");
            }
        }

        // UpToDate only says the checkout's commits match origin/<branch> — it says nothing about
        // uncommitted modifications, untracked files, or (for an ordinary clone, which the branch
        // above never even asks) a checkout sitting on some other branch entirely. Checked
        // regardless of whether this is the home's own repo/dev, since an ordinary clone got no
        // confirmation at all before this (independent pre-PR review, cycle 1, both lenses).
        string? uncleanNote = await CheckoutCleanliness.DescribeNotConfirmedCleanAsync(checkout, project.BaseBranch, cancellationToken);
        if (uncleanNote is not null)
        {
            AnsiConsole.MarkupLine(
                $"[yellow]{checkout.EscapeMarkup()} {uncleanNote.EscapeMarkup()} — validating against whatever "
                + $"it currently holds, so a failure below may reflect the checkout's own local state rather "
                + $"than a clean '{project.BaseBranch.EscapeMarkup()}'.[/]");
        }

        // Never asserted unconditionally: the warning just above already said plainly when this
        // checkout could not be confirmed clean, and restating "a clean checkout" here regardless
        // would contradict it (independent pre-PR review, cycle 2, adversarial lens — Copilot).
        string checkoutDescription = uncleanNote is null
            ? $"a clean checkout of '{project.BaseBranch.EscapeMarkup()}'"
            : $"'{checkout.EscapeMarkup()}', not confirmed clean";

        List<(VerifyCommand Gate, GateCheckResult Result)> failures = [];

        foreach (VerifyCommand gate in gates)
        {
            AnsiConsole.MarkupLine($"[dim]Validating gate '{gate.Name.EscapeMarkup()}' against {checkoutDescription}...[/]");

            // Serializes this checkout's gate spawn against every other caller that can run a
            // command in the very same directory at the same time — the daemon's own post-failure
            // comparison (VerificationRunner.DescribeCleanBaseComparisonAsync) and h9k task
            // verify's, both of which can share this exact repo/dev checkout, plus a second
            // concurrent `project set --verify` (independent pre-PR review, cycle 1, both lenses:
            // two dotnet build/test invocations sharing one obj/bin used to fail each other, and
            // the loser's exit code was then recorded as the gate itself being broken). Acquired
            // fresh per gate rather than once for the whole loop, and bounded rather than left
            // open-ended on either the wait to acquire it or the gate's own run (adversarial
            // review, medium). AcquireCheckoutLockAsync, not the repository-wide
            // AcquireRepositoryLockAsync (independent pre-PR review, cycle 1, adversarial lens,
            // medium): the daemon's own comparison budgets its own gate run off the gate's own
            // recorded duration now, up to VerifyGateTimeout, and the repository-wide lock would
            // have held that span against every other run's own `git worktree add`/`remove`/
            // `fetch` and closeout's own worktree cleanup on this project — this checkout-scoped
            // lock still serializes against every other caller of this same checkout, which is all
            // three gate-spawning callers actually need to agree on. Still bounded to
            // AdHocGateRunner.CleanBaseCheckTimeoutCap, the identical budget the daemon's own
            // comparison already uses for the identical reason: this is a best-effort validation
            // on top of a change that has not landed yet, never a real gate pass, so it has no
            // claim on the full 30-minute budget.
            using CancellationTokenSource lockBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lockBudget.CancelAfter(AdHocGateRunner.CleanBaseCheckTimeoutCap);
            IAsyncDisposable gateLock;
            try
            {
                gateLock = await worktrees.AcquireCheckoutLockAsync(checkout, lockBudget.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                AnsiConsole.MarkupLine(
                    $"[yellow]Could not confirm whether gate '{gate.Name.EscapeMarkup()}' passes against a "
                    + $"clean checkout of '{project.BaseBranch.EscapeMarkup()}': could not acquire the "
                    + $"checkout lock for {checkout.EscapeMarkup()} within "
                    + $"{AdHocGateRunner.CleanBaseCheckTimeoutCap.TotalMinutes:0} minutes — recording it "
                    + "without this validation.[/]");
                continue;
            }

            await using (gateLock)
            {
                // The command actually composed for a host-coupled gate — its own filter injected
                // exactly as VerificationRunner.ComposeGateCommand injects it when the daemon
                // spawns this gate for real (independent pre-PR review, cycle 1, adversarial lens,
                // medium) — not the gate's raw, unfiltered Command: validating the unfiltered form
                // proves nothing about whether the filtered one that will actually run can pass, or
                // whether it matches any test at all.
                string composedCommand = HostCoupledGate.ComposeGateCommand(gate);
                GateCheckResult result = await AdHocGateRunner.RunAsync(
                    checkout, composedCommand, AdHocGateRunner.CleanBaseCheckTimeoutCap, cancellationToken);
                switch (result.Outcome)
                {
                    case GateCheckOutcome.Failed:
                        failures.Add((gate, result));
                        break;
                    case GateCheckOutcome.Inconclusive:
                        AnsiConsole.MarkupLine(
                            $"[yellow]Could not confirm whether gate '{gate.Name.EscapeMarkup()}' passes against a "
                            + $"clean checkout of '{project.BaseBranch.EscapeMarkup()}': {result.OutputTail.EscapeMarkup()} "
                            + "— recording it without this validation.[/]");
                        break;
                    case GateCheckOutcome.Passed:
                        // Best-effort: a filter that matches nothing exits 0 under VSTest's default
                        // TreatNoTestsAsError=false, so a typo'd --verify-gate-filter would
                        // otherwise pass this validation and every later run forever, having run
                        // zero tests every time (independent pre-PR review, cycle 1, adversarial
                        // lens, medium). Checked only for the gate this designation just touched —
                        // HostCoupledGate.IsDotnetTestGate(gate.Command) is already guaranteed by
                        // ApplyHostCoupledGateFilter's own refusal for a gate that carries a filter
                        // at all, so this only ever fires for one.
                        if (gate.IsHostCoupled && HostCoupledGate.LooksLikeNoTestsExecuted(result.OutputTail))
                        {
                            AnsiConsole.MarkupLine(
                                $"[yellow]Gate '{gate.Name.EscapeMarkup()}' passed against {checkoutDescription}, "
                                + $"but its own output shows no tests were executed — its host-coupled filter "
                                + $"'{gate.HostCoupledFilter?.EscapeMarkup()}' may not be matching anything. "
                                + "Confirm the filter actually selects tests before relying on this gate.[/]");
                        }

                        break;
                }
            }
        }

        if (failures.Count == 0)
        {
            return false;
        }

        if (!acceptBrokenGate)
        {
            throw new DomainValidationException(BuildCleanBaseRefusal(project.BaseBranch, failures));
        }

        AnsiConsole.MarkupLine(
            $"[yellow]--accept-broken-gate: recording gate(s) that fail against a clean checkout of "
            + $"'{project.BaseBranch.EscapeMarkup()}' anyway — a run that later fails one of these will "
            + "say it also fails on clean base, rather than reporting a bare gate failure:[/]");
        AnsiConsole.MarkupLine($"[yellow]{DescribeCleanBaseFailures(project.BaseBranch, failures).EscapeMarkup()}[/]");
        return true;
    }

    /// <summary>
    /// The refusal's own message, factored out so it is testable without spawning a process for
    /// every case: given the gate(s) already found to fail, it only composes the words.
    /// </summary>
    internal static string BuildCleanBaseRefusal(
        string baseBranch, IReadOnlyList<(VerifyCommand Gate, GateCheckResult Result)> failures) =>
        $"Gate(s) fail when run once against a clean checkout of '{baseBranch}', before any task run "
        + $"would ever pay for the discovery:{Environment.NewLine}{DescribeCleanBaseFailures(baseBranch, failures)}"
        + $"{Environment.NewLine}Fix the gate's command, or pass --accept-broken-gate to record it anyway "
        + "(a run that later fails this gate will say it also fails on clean base, rather than reporting "
        + "a bare gate failure).";

    internal static string DescribeCleanBaseFailures(
        string baseBranch, IReadOnlyList<(VerifyCommand Gate, GateCheckResult Result)> failures) =>
        string.Join(
            Environment.NewLine,
            failures.Select(f => $"  '{f.Gate.Name}' ({f.Gate.Command}) against clean {baseBranch}: {f.Result.OutputTail}"));

    internal static VerifyCommand ParseVerify(string value)
    {
        int separator = value.IndexOf('=');
        if (separator <= 0)
        {
            throw new DomainValidationException($"--verify expects name=command, got '{value}'.");
        }

        string name = value[..separator].Trim();
        string command = value[(separator + 1)..].Trim();
        if (name.Length == 0 || command.Length == 0)
        {
            throw new DomainValidationException($"--verify expects name=command, got '{value}'.");
        }

        return new VerifyCommand(name, command);
    }

    /// <summary>
    /// Folds --verify-gate-filter and --verify-gate-paths onto the gate list this invocation ends up
    /// recording: <paramref name="verifyList"/> (what --verify just set) when it was passed, else
    /// <paramref name="recorded"/>. Null when none of the three flags was passed. A bare filter or
    /// path flag is refused on a recorded set this node has not accepted, decided once against what
    /// was passed (never against the first fold's own output, which the second fold would
    /// otherwise read as "--verify was passed"): either flag alone would record acceptance of a
    /// list the operator was never shown.
    /// </summary>
    internal static IReadOnlyList<VerifyCommand>? FoldGateFlags(
        string projectName,
        IReadOnlyList<VerifyCommand> recorded,
        IReadOnlyList<VerifyCommand>? accepted,
        IReadOnlyList<VerifyCommand>? verifyList,
        string? hostCoupledGateFilter,
        IReadOnlyList<string> gatePaths)
    {
        if (hostCoupledGateFilter is null && gatePaths.Count == 0)
        {
            return verifyList;
        }

        IReadOnlyList<VerifyCommand> gates = verifyList ?? recorded;

        // A node runs a project's verify gates only after its own operator has accepted that
        // exact gate set (security review idea 6be68ee2, process-injection finding 1, the local
        // half) — the operator who just typed the gates into this command IS the accepting
        // operator, but that only holds when --verify itself was passed. A bare flag never shows
        // the operator a single gate command: it folds whatever the project already holds, which
        // may be an unvetted set this node replicated in and never reviewed, and would otherwise
        // record that whole list as accepted underneath a command whose only visible output is a
        // gate name (independent pre-PR review, cycle 1, both lenses, medium). Refused here, before
        // ValidateGatesAgainstCleanBaseAsync ever runs the unreviewed command on this host.
        if (verifyList is null && !GateSetAcceptance.Decide(accepted, gates).Proceed)
        {
            string flags = hostCoupledGateFilter is not null && gatePaths.Count > 0
                ? "--verify-gate-filter and --verify-gate-paths"
                : hostCoupledGateFilter is not null ? "--verify-gate-filter" : "--verify-gate-paths";
            throw new DomainConflictException(
                $"Project '{projectName}'s current verify gate set has not been accepted on this "
                + $"node — {flags} alone would record acceptance of a list this node "
                + "has never reviewed. Run h9k project accept-gates "
                + $"{projectName} first, or pass --verify together with {flags} to "
                + "set and accept a reviewed list in the same call.");
        }

        if (hostCoupledGateFilter is not null)
        {
            gates = ApplyHostCoupledGateFilter(gates, hostCoupledGateFilter);
        }

        foreach (string value in gatePaths)
        {
            gates = ApplyGatePaths(gates, value);
        }

        return gates;
    }

    /// <summary>
    /// The gates whose recorded configuration is about to change in a way that alters what runs:
    /// compared with <see cref="VerifyCommand.PathSet"/> left out on both sides, because a path set
    /// decides when a gate runs and never what its command does, so a bare --verify-gate-paths
    /// validates nothing against a clean checkout.
    /// </summary>
    internal static IReadOnlyList<VerifyCommand> GatesChangedForValidation(
        IReadOnlyList<VerifyCommand> resolved, IReadOnlyList<VerifyCommand> recorded) =>
        [.. resolved.Where(gate => !recorded.Any(existing => existing with { PathSet = null } == gate with { PathSet = null }))];

    /// <summary>
    /// Folds one --verify-gate-paths NAME=GLOB[,GLOB...] (or NAME=none) onto
    /// <paramref name="gates"/> (task: a verify gate can be scoped to a path set). Refuses what
    /// --verify-gate-filter refuses for a name (one that is not configured), and a set with no
    /// positive glob: <see cref="GatePathScope"/> would skip that gate on every run, a gate that
    /// can never run being a misconfiguration and not a scope. A leading <c>!</c> is allowed here,
    /// unlike --non-executable-path's own, because exclusion is how a path set says "everything
    /// except" (its precedence is <see cref="NonExecutablePathClassifier"/>'s own).
    /// </summary>
    internal static IReadOnlyList<VerifyCommand> ApplyGatePaths(IReadOnlyList<VerifyCommand> gates, string value)
    {
        int separator = value.IndexOf('=');
        if (separator <= 0)
        {
            throw new DomainValidationException(
                $"--verify-gate-paths expects name=glob[,glob...] (or name=none to clear), got '{value}'.");
        }

        string name = value[..separator].Trim();
        string rawGlobs = value[(separator + 1)..].Trim();
        if (name.Length == 0 || rawGlobs.Length == 0)
        {
            throw new DomainValidationException(
                $"--verify-gate-paths expects name=glob[,glob...] (or name=none to clear), got '{value}'.");
        }

        if (!gates.Any(gate => gate.Name == name))
        {
            throw new DomainValidationException(
                $"--verify-gate-paths names gate '{name}', which is not configured. Configure it first "
                + "with --verify, in this same invocation or a prior one.");
        }

        IReadOnlyList<string>? pathSet = null;
        if (!ClearingWord(rawGlobs))
        {
            string[] globs = [.. rawGlobs.Split(',').Select(glob => glob.Trim())];
            if (globs.Any(glob => glob.Length == 0 || glob == "!"))
            {
                throw new DomainValidationException(
                    $"--verify-gate-paths for gate '{name}' has an empty glob in '{rawGlobs}'. Globs are "
                    + "separated by a comma and a glob cannot itself contain one.");
            }

            if (globs.FirstOrDefault(GatePathScope.CanNeverMatch) is { } unmatchable)
            {
                throw new DomainValidationException(
                    $"--verify-gate-paths for gate '{name}' has the glob '{unmatchable}', which can never "
                    + "match: git reports paths relative to the repository root, with forward slashes and no "
                    + "leading '/' or './', so a gate scoped to it would skip on every run. Write it as "
                    + "'src/Services/' (not '/src/Services/', './src/Services/' or 'src\\Services\\').");
            }

            if (!GatePathScope.HasPositiveGlob(globs))
            {
                throw new DomainValidationException(
                    $"--verify-gate-paths for gate '{name}' has no positive glob ('{rawGlobs}'). A set of "
                    + "only ! exclusions would skip the gate on every run; add a positive glob such as "
                    + "'**' for everything outside the exclusions, or use name=none to run it every time.");
            }

            pathSet = globs;
        }

        return [.. gates.Select(gate => gate.Name == name ? gate with { PathSet = pathSet } : gate)];
    }

    /// <summary>
    /// Folds --verify-gate-filter's own NAME=FILTER (or 'none') onto <paramref name="gates"/>,
    /// the project's already-configured list or the one --verify just set in this same invocation
    /// (task: host-coupled tests run in their own gate once per task, never in parallel with
    /// another run's copy — #225). At most one gate is ever host-coupled: setting
    /// a new one clears any other, so a second --verify-gate-filter call simply moves the
    /// designation rather than requiring 'none' first.
    /// </summary>
    internal static IReadOnlyList<VerifyCommand> ApplyHostCoupledGateFilter(
        IReadOnlyList<VerifyCommand> gates, string value)
    {
        if (ClearingWord(value))
        {
            return [.. gates.Select(gate => gate.HostCoupledFilter is null ? gate : gate with { HostCoupledFilter = null })];
        }

        int separator = value.IndexOf('=');
        if (separator <= 0)
        {
            throw new DomainValidationException(
                $"--verify-gate-filter expects name=filter (or 'none' to clear), got '{value}'.");
        }

        string name = value[..separator].Trim();
        string filter = value[(separator + 1)..].Trim();
        if (name.Length == 0 || filter.Length == 0)
        {
            throw new DomainValidationException(
                $"--verify-gate-filter expects name=filter (or 'none' to clear), got '{value}'.");
        }

        VerifyCommand? namedGate = gates.FirstOrDefault(gate => gate.Name == name);
        if (namedGate is null)
        {
            throw new DomainValidationException(
                $"--verify-gate-filter names gate '{name}', which is not configured. Configure it first "
                + "with --verify, in this same invocation or a prior one.");
        }

        // Refused here rather than left to corrupt whatever the gate actually runs (independent
        // pre-PR review, cycle 1, both lenses, medium): VerificationRunner.ComposeGateCommand
        // injects the host-coupled filter as a `dotnet test --filter`, unconditionally, for
        // whichever gate this designation names — a build gate, a lint gate, a shell wrapper —
        // and every sibling path that touches a gate's command guards on IsDotnetTestGate first.
        // Without this check, `--verify-gate-filter "build=Category=RequiresDocker"` records
        // silently and only fails for real the next time the daemon spawns
        // `dotnet build --filter "..."` against a live run.
        if (!HostCoupledGate.IsDotnetTestGate(namedGate.Command))
        {
            throw new DomainValidationException(
                $"--verify-gate-filter names gate '{name}', whose command ('{namedGate.Command}') is not "
                + "`dotnet test`-shaped. A host-coupled gate's own filter is injected as a `dotnet test "
                + "--filter`, which only a gate that runs `dotnet test` can accept — point "
                + "--verify-gate-filter at that gate instead.");
        }

        return [.. gates.Select(gate => gate.Name == name
            ? gate with { HostCoupledFilter = filter }
            : gate.HostCoupledFilter is null ? gate : gate with { HostCoupledFilter = null })];
    }

    private static CommitStyle ParseCommitStyle(string value) => value.Trim().ToLowerInvariant() switch
    {
        "narrative" => CommitStyle.Narrative,
        "append" => CommitStyle.Append,
        "default" => CommitStyle.Unknown,
        _ => throw new DomainValidationException(
            $"--commit-style expects narrative, append, or default; got '{value}'. Narrative folds "
            + "follow-up fixes into their owning commits (fixup + autosquash, the AGENTS.md "
            + "authored-history rule); append stacks fix commits on top of the existing history; "
            + "default clears the project override so the platform default applies."),
    };

    internal static ContextLink ParseLink(string value)
    {
        int separator = value.IndexOf('=');
        if (separator <= 0)
        {
            throw new DomainValidationException($"--link expects name=url, got '{value}'.");
        }

        string name = value[..separator].Trim();
        string url = value[(separator + 1)..].Trim();
        if (name.Length == 0)
        {
            throw new DomainValidationException($"--link expects name=url, got '{value}'.");
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? link))
        {
            return new ContextLink(name, link);
        }

        throw new DomainValidationException(
            $"--link '{name}={url}' is not a URL this can record. Pass an absolute URL with a "
            + $"scheme, e.g. {SuggestLink(name, url)}.");
    }

    /// <summary>
    /// Builds a worked example for the <c>--link</c> refusal message. The candidate is run back
    /// through the same parser this method's caller just failed, so the suggestion can never tell
    /// the caller to retry with a value that would fail again (a blank url degenerating to
    /// <c>https://</c>, or a url with an unparseable authority such as an embedded space).
    /// </summary>
    private static string SuggestLink(string name, string url)
    {
        if (!string.IsNullOrEmpty(url) && !url.Contains("://", StringComparison.Ordinal))
        {
            string candidate = $"https://{url}";
            if (Uri.TryCreate(candidate, UriKind.Absolute, out _))
            {
                return $"--link \"{name}={candidate}\"";
            }
        }

        return $"--link \"{name}=https://example.com/wiki\"";
    }
}
