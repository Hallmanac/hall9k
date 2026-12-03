using Hall9k.Cli.Commands;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Hall9k.Cli.Infrastructure;

/// <summary>
/// <para>
/// The whole <c>h9k</c> command tree, in one place and separate from the entry point, because the
/// <c>--help</c> tree is a first-class interface rather than a by-product of <c>Main</c> (AGENTS.md,
/// CLI command standards): it is how an agent discovers what the platform can do, so it is something
/// tests get to walk and something a failing command line gets to quote back.
/// </para>
/// <para>
/// Two callers build the same tree from here. <c>Program</c> builds the app that actually runs, and
/// <see cref="UsageError"/> builds a second, console-redirected one purely to render the help for a
/// command line that never reached a command — which is why every example below has to stay a real
/// invocation: it is the correction an agent reads after it gets the call wrong.
/// </para>
/// </summary>
public static class CliCommandTree
{
    /// <summary>The application name every usage line and example is written against.</summary>
    public const string ApplicationName = "h9k";

    /// <summary>
    /// The narrowest the help is ever rendered at, whatever the terminal says.
    /// </summary>
    /// <remarks>
    /// Spectre wraps to the console width, and a wrapped example is not a command: at the default
    /// 80 columns a redirected <c>h9k task resolve --help</c> prints its example broken after
    /// <c>--reason "Work merged as PR #7; only the daemon's</c>, with the rest on an unindented
    /// line of its own, so an agent pasting what it was just handed gets an unterminated quote.
    /// Eleven of the tree's examples are longer than 80 columns and nine of those are quoted, and
    /// a redirected stdout is exactly how a dispatched agent reads help. The longest example
    /// renders at 141 columns including its indent; this leaves room for a longer one, and
    /// <c>CommandTreeHelpTests</c> walks the tree at exactly this width so an example that outgrows
    /// it fails there rather than shipping wrapped.
    /// </remarks>
    internal const int MinimumHelpWidth = 160;

    /// <summary>
    /// Register the application's identity, its exception posture, and every command, reading the
    /// process environment for <see cref="DispatchedSessionInterceptor"/> the ordinary way.
    /// </summary>
    public static void Configure(IConfigurator config) => Configure(config, Environment.GetEnvironmentVariable);

    /// <summary>
    /// The same registration, with the environment <see cref="DispatchedSessionInterceptor"/> reads
    /// injected rather than fixed to <see cref="Environment.GetEnvironmentVariable(string)"/> — the
    /// seam a test uses to prove a refusal without mutating process-wide state shared across every
    /// parallel test class.
    /// </summary>
    public static void Configure(IConfigurator config, Func<string, string?> environmentVariable)
    {
        config.SetApplicationName(ApplicationName);
        config.SetApplicationVersion(CliVersion.Current);
        config.PropagateExceptions();
        config.SetInterceptor(new DispatchedSessionInterceptor(environmentVariable));

        // The help is rendered at least MinimumHelpWidth wide, here rather than at either call site,
        // because the width belongs to the examples registered below rather than to whoever printed
        // them: an example the renderer hard-breaks is unpasteable on the ordinary --help path as
        // surely as on the usage-error one, and that path is the one a caller reaches first.
        // UsageError configures its own console after this and so replaces it, since a refusal is
        // written to stderr as plain text; both floor the width the same way.
        config.ConfigureConsole(HelpConsole());

        // Root examples, stated rather than inherited. Left alone, Spectre fills this block with
        // the first handful of examples it finds walking the tree, which is registration order and
        // not a story. These five are the orchestrator's loop (AGENTS.md, the orchestrator window):
        // see what needs you, draft the work, gate it, dispatch it, read one task.
        config.AddExample("status");
        config.AddExample("task", "add", "--project", "hall9k", "--objective", "\"Add the project browse surface\"",
            "--criteria", "\"h9k project list shows one row per project\"");
        config.AddExample("task", "publish", "28b19893", "--queue");
        config.AddExample("task", "list", "--state", "needs-you");
        config.AddExample("task", "show", "28b19893");

        config.AddBranch("project", project =>
        {
            project.SetDescription("Manage projects: register them, give them a home on disk, browse them, inspect one");
            project.AddCommand<ProjectAddCommand>("add")
                .WithDescription(
                    "Register a project and create its home directory: the generated AGENTS.md, repo/ "
                    + "bare-cloned from the remote with a dev/ worktree on the primary branch, ideas/, "
                    + "tasks/, skills/ seeded from the install's canonical set, and the .claude/ adapter. "
                    + "Platform code end to end — no agent, nothing to review, the same shape on every "
                    + "machine. The location is yours (--home); the shape is the platform's. Registration "
                    + "also records agents on this project running with --dangerously-skip-permissions "
                    + "(log #9, log #181) — there is no flag to leave prompts live at "
                    + "registration; revert it after with h9k project set <name> --skip-permissions false. "
                    + "A name that collides with an archived project (h9k project remove) offers to "
                    + "reactivate it instead, or asks to rename the archive to free the name — "
                    + "--reactivate-archived and --rename-archived-to <NAME> answer that non-interactively. "
                    + "Once registered, this command runs h9k project join right behind it: the project's "
                    + "own first owner gets their root established the same call; a newcomer joining a "
                    + "project someone else already owns instead gets told who that owner is and is asked "
                    + "for an invite — paste one now with --invite <token> (or right there if this is a "
                    + "real terminal) and this same call finishes the join, or skip it and run h9k project "
                    + "join <name> --invite <token> once you have one, then wait a minute or so for the "
                    + "minting node's own daemon sweep to vouch it in.")
                .WithExample("project", "add", "--name", "hall9k", "--repo-url", "https://github.com/Hallmanac/hall9k")
                .WithExample("project", "add", "--name", "hall9k", "--repo-url", "https://github.com/Hallmanac/hall9k",
                    "--home", "~/work/hall9k", "--base-branch", "main")
                .WithExample("project", "add", "--name", "hall9k", "--repo-url",
                    "https://github.com/Hallmanac/hall9k", "--reactivate-archived")
                .WithExample("project", "add", "--name", "hall9k", "--repo-url",
                    "https://github.com/Hallmanac/hall9k", "--rename-archived-to", "hall9k-old")
                .WithExample("project", "add", "--name", "hall9k", "--repo-url",
                    "https://github.com/Hallmanac/hall9k", "--invite", "invthbrpoigf3cbfnobm2o4rak3vrj");
            project.AddCommand<ProjectJoinCommand>("join")
                .WithDescription(
                    "Establish or confirm this node's identity in a project's ledger (idea 202383dc, "
                    + "A2a): generates this node's ed25519 signing key under ~/.hall9k/keys/<node-id> "
                    + "the first time it runs anywhere, then writes its node file (nodes/<node-id>/"
                    + "node.yaml) into this project's own ledger, signed with that key. A join naming no "
                    + "--owner and no --invite establishes this owner's root (owners/<fingerprint>/root.yaml) "
                    + "using this node's own key, and that fingerprint becomes the owner id everywhere in "
                    + "Hall9k — but only on a project whose ledger has no owner yet. Joining a project "
                    + "someone else already owns instead writes nothing: it names that owner and says an "
                    + "invite is needed from them, asking for one on the spot when this is a real terminal "
                    + "(paste it and this same call finishes the join) or naming the exact command to run "
                    + "once you have one otherwise — either way the registration stays, and the invite's "
                    + "own vouch lands in a minute or so on the minting node's next daemon sweep. "
                    + "Re-runnable to change the claimed owner — h9k project add runs this automatically "
                    + "once a project's repository is reachable. --invite <secret> (idea 202383dc, T2) proves "
                    + "possession of a secret from h9k node invite/h9k project invite by writing "
                    + "HMAC(secret, this node's own key fingerprint) into this node's own node file's proof "
                    + "field — the minting node's own daemon sweep matches it and vouches this node in, no "
                    + "further prompt needed; refused together with --owner. A node whose own key is already "
                    + "vouched under this owner's root on another registered project ledger carries that "
                    + "vouch in as evidence when the project being joined has no root yet (task f53fecfd, "
                    + "--from-project names the source ledger explicitly, otherwise every registered project "
                    + "is searched) — establishes owners/<root>/root.yaml and owners/<root>/carried/<node-id>"
                    + ".yaml in one push, verified offline by every other node's own chain read, with no need "
                    + "for the root-holding node to ever touch this project. Refused with one plain sentence, "
                    + "and every other branch unchanged, when no source vouch exists, this node's key is "
                    + "revoked on the source, or the project being joined already has a root.")
                .WithExample("project", "join", "hall9k")
                .WithExample("project", "join", "hall9k", "--owner", "3f9c2a7e1b5d84a6f0c3e2b1a9d8c7f6e5d4c3b2a1908f7e6d5c4b3a29180716")
                .WithExample("project", "join", "hall9k", "--invite", "invthbrpoigf3cbfnobm2o4rak3vrj")
                .WithExample("project", "join", "sample-project", "--from-project", "hall9k");
            project.AddCommand<ProjectAssignKeyCommand>("assign-key")
                .WithDescription(
                    "One-time backfill of the project's own key (idea 202383dc, M2) for a ledger whose "
                    + "genesis predates this piece: mints a fresh 26-character ULID and writes it onto the "
                    + "genesis fingerprint's own members/<fingerprint>.yaml, signed. Refused for anyone but "
                    + "the genesis owner, and refused again once a key already exists — this is a single, "
                    + "load-bearing fact about the ledger, never a value to overwrite. Run it once, before "
                    + "the first h9k project invite on an adopted project; every other install then picks "
                    + "the key up the next time it runs h9k project join there.")
                .WithExample("project", "assign-key", "hall9k");
            project.AddCommand<ProjectInitCommand>("init")
                .WithDescription(
                    "Create (or repair) a registered project's home directory. The adopt path for a "
                    + "project that has none, and the repair path for one that is incomplete: every step "
                    + "is idempotent, so an existing bare clone is reported and left alone rather than "
                    + "re-cloned. repo/ always materialises fresh from the recorded remote — git is "
                    + "distributed, so a clone elsewhere on this machine is inconsequential, and moving "
                    + "work out of an old location is a separate, deliberate act.")
                .WithExample("project", "init", "hall9k")
                .WithExample("project", "init", "hall9k", "--home", "~/work/hall9k");
            project.AddCommand<ProjectListCommand>("list")
                .WithDescription(
                    "Every registered project, one row each, with its tasks counted by attention bucket "
                    + "(needs you, stalled, active, in review, queued, done, closed). The counts are "
                    + "single-assignment, so a row sums to the project's task count — this is where you look "
                    + "to see which project is asking for something. An archived project (h9k project "
                    + "remove) is hidden by default; --include-archived shows it too, marked archived with "
                    + "the date. The counts are your own work: a teammate's task is counted in none of the "
                    + "columns and the footer says how many it held back, which --everyone brings back as a "
                    + "Teammates column.")
                .WithExample("project", "list")
                .WithExample("project", "list", "--everyone")
                .WithExample("project", "list", "--include-archived");
            project.AddCommand<ProjectShowCommand>("show")
                .WithDescription(
                    "One project in one pane: how it is registered (repository, base branch, connection binding, "
                    + "owner) and every setting the daemon runs it by (skip-permissions, verify gates, its own run "
                    + "ceiling in task runs, commit style, context links), plus its task rollup and newest tasks. "
                    + "Takes the project name, "
                    + "an unambiguous fragment of it, or its id.")
                .WithExample("project", "show", "hall9k")
                .WithExample("project", "show", "hall");
            project.AddCommand<ProjectSetCommand>("set")
                .WithDescription(
                    "Change project settings: verify gates, skip-permissions, links, this project's own "
                    + "run ceiling (--max-parallel-tasks; 0 pauses the project), the dispatch tier free "
                    + "slots are shared by (--priority; high is a self-releasing focus, unlike the pause), "
                    + "commit style, agent model, review re-requests, the Jira board, the Linear team "
                    + "(--linear binds one and makes Linear the project's one tracker, so the other "
                    + "trackers' links are refused and the branch template becomes {key}-{slug} the "
                    + "first time), the backlog "
                    + "policy that tracks every published task (none, github-issues, jira, linear) and its "
                    + "routing guidance, the branch-name template task branches are cut under, "
                    + "whether a pull request assigned to this install's own GitHub login auto-starts "
                    + "a pr-review task and at what speed (and, on this node only, whether this node takes part "
                    + "at all), the claim gate that makes a linked card's "
                    + "own tracker assignment the one act that hands out work, and where the project "
                    + "lives on disk. Any change that the home's generated AGENTS.md renders rewrites "
                    + "that file.")
                .WithExample("project", "set", "hall9k", "--commit-style", "narrative")
                .WithExample("project", "set", "hall9k", "--max-parallel-tasks", "1")
                .WithExample("project", "set", "hall9k", "--max-parallel-tasks", "0")
                .WithExample("project", "set", "hall9k", "--priority", "high")
                .WithExample("project", "set", "hall9k", "--priority", "normal")
                .WithExample("project", "set", "hall9k", "--home", "~/.hall9k/projects/hall9k")
                .WithExample("project", "set", "hall9k", "--model", "claude-opus-5-5")
                .WithExample("project", "set", "hall9k", "--effort", "high")
                .WithExample("project", "set", "hall9k", "--effort", "default")
                .WithExample("project", "set", "hall9k", "--orchestrator-model", "sonnet")
                .WithExample("project", "set", "hall9k", "--rerequest-review", "on")
                .WithExample("project", "set", "hall9k", "--jira", "PROJ")
                .WithExample("project", "set", "hall9k", "--linear", "ENG")
                .WithExample("project", "set", "hall9k", "--linear", "none")
                .WithExample("project", "set", "hall9k", "--linear", "ENG", "--jira", "none")
                .WithExample("project", "set", "hall9k", "--backlog", "github-issues")
                .WithExample("project", "set", "hall9k", "--branch-template", "{key}-{slug}")
                .WithExample("project", "set", "hall9k", "--auto-pr-review", "first")
                .WithExample("project", "set", "hall9k", "--auto-pr-review-here", "off")
                .WithExample("project", "set", "hall9k", "--claim-gate", "tracker-assignee")
                .WithExample("project", "set", "hall9k", "--orchestrator-feed", "actionable")
                .WithExample("project", "set", "hall9k", "--close-linked-issue", "never")
                .WithExample("project", "set", "hall9k", "--never-close-labels", "epic,adr")
                .WithExample("project", "set", "hall9k", "--feedback-step", "on")
                .WithExample("project", "set", "hall9k", "--merge-method", "semi-linear")
                .WithExample("project", "set", "hall9k", "--discover-run-skill")
                .WithExample(
                    "project", "set", "hall9k", "--review-stage-composition", "none", "--accept-reduced-review");
            project.AddCommand<ProjectAcceptGatesCommand>("accept-gates")
                .WithDescription(
                    "Vet this project's current verify gate set on this node (security review idea 6be68ee2, "
                    + "process-injection finding 1): prints every gate's name, command, host-coupled "
                    + "filter, and path set, plus a line-by-line diff against whatever this node last accepted, then "
                    + "records the fingerprint of exactly what it printed. A node runs a project's verify "
                    + "gates only after its own operator has accepted that exact set here — a set that "
                    + "arrived by replication, or changed on this owner's own other node, holds every task "
                    + "and pauses every in-flight run's next gate entry on this node until this is run. "
                    + "h9k project set --verify, --verify-gate-filter, or --verify-gate-paths accepts what it just recorded in the "
                    + "same call, so changing gates locally never holds this node on its own change.")
                .WithExample("project", "accept-gates", "hall9k");
            project.AddCommand<ProjectRemoveCommand>("remove")
                .WithDescription(
                    "Archive a project on this install: reversible, and nothing is deleted. The "
                    + "dispatcher stops claiming its tasks, the project-home render and auto-pr-review "
                    + "sweeps skip it, h9k project list hides it by default, and h9k project show names "
                    + "it archived with the date. Refused while any of its tasks sits in a state the "
                    + "daemon may still act on (anything other than Draft, Published, Done, or "
                    + "Abandoned), naming those tasks and the fix. Neither the home directory on disk "
                    + "nor a registration of the same repository on another node is touched. "
                    + "h9k project reactivate undoes it in place. --purge additionally schedules a "
                    + "permanent hard delete of the project's database footprint 24 hours out (its own "
                    + "stream, every task, run, idea, and epic stream it owns, and their projection "
                    + "documents) — cancellable until it fires (h9k project cancel-purge); linked tracker items, "
                    + "the repository, and the home directory are never touched by it.")
                .WithExample("project", "remove", "hall9k", "--reason", "\"Accidentally registered during an install\"")
                .WithExample("project", "remove", "hall9k", "--yes")
                .WithExample("project", "remove", "hall9k", "--purge", "--yes");
            project.AddCommand<ProjectReactivateCommand>("reactivate")
                .WithDescription(
                    "End an archive in place (h9k project remove's inverse): same id, settings, tasks, "
                    + "ideas, and recorded home; the dispatcher's claim sweep and both daemon sweeps "
                    + "resume for it immediately. Reports whether the home directory is still intact on "
                    + "this machine, pointing at h9k project init if not. Refused while a purge is "
                    + "pending (h9k project cancel-purge it first) — a reactivated project the sweep is "
                    + "still scheduled to destroy is refused rather than left to race the deadline.")
                .WithExample("project", "reactivate", "hall9k");
            project.AddCommand<ProjectCancelPurgeCommand>("cancel-purge")
                .WithDescription(
                    "End a pending purge (h9k project remove --purge's inverse) before it fires. "
                    + "Leaves the project archived, never reactivated — reactivate separately once "
                    + "nothing is scheduled to destroy it.")
                .WithExample("project", "cancel-purge", "hall9k");
            project.AddCommand<ProjectRenameCommand>("rename")
                .WithDescription(
                    "Change a project's name and nothing else — the id, the recorded home path, the "
                    + "repository, and every task, run, and idea are untouched, since none of them ever "
                    + "reference a project by name. The home directory on disk keeps its old folder "
                    + "name. Mainly for freeing an archived project's name for a fresh registration "
                    + "(h9k project add offers this same rename inline on a name collision), but works "
                    + "on a live project too.")
                .WithExample("project", "rename", "hall9k", "hall9k-old");
            project.AddCommand<ProjectInviteCommand>("invite")
                .WithDescription(
                    "Mint a single-use, member-of-project invite secret (idea 202383dc, T2): writes "
                    + "owners/<this node's own root>/invites/<invite-id>.yaml into this project's own ledger, "
                    + "prints the secret exactly once, and keeps it only in this node's own local store. "
                    + "Refused, before any push, unless this node's own root currently holds the owner role "
                    + "in this project's own chain. --role sets the new member's own role once claimed (owner "
                    + "or member; default member). Expires in 72 hours by default (h9k config set "
                    + "--invite-expiry-hours). Give the printed secret to the new member; h9k project join "
                    + "<project> --invite <secret> there proves possession, and this node's own daemon sweep "
                    + "vouches it in with no further prompt.")
                .WithExample("project", "invite", "hall9k")
                .WithExample("project", "invite", "hall9k", "--role", "owner");
            project.AddCommand<ProjectPullCommand>("pull")
                .WithDescription(
                    "Ask this project's other members for history this node's own catch-up will never "
                    + "ask for by itself (idea 202383dc, M2b). Three node states, and only two are "
                    + "automatic: a brand-new node bootstraps the whole project the first time its sweep "
                    + "finds no local history at all, and any node gap-fills when a peer's outbox stalls "
                    + "across a numeric hole. A node that is neither — joined a while ago, holding the "
                    + "retention window and work of its own — never asks for anything older again, and "
                    + "this is its lever. --since takes a global sequence read on the ANSWERING node, or "
                    + "the word all. A peer serves an explicit pull from below its own replication "
                    + "switch-on point, as it does a brand-new node's own bootstrap; an ordinary flush and "
                    + "a gap-fill are still held above it. Answers apply "
                    + "idempotently over streams already held, and a private task or idea is never served "
                    + "however far back the pull reaches. Queues one project-wide events-request and "
                    + "returns: no git, no network here, and the daemon's next message sweep sends it. "
                    + "h9k status shows it while it stands.")
                .WithExample("project", "pull", "hall9k", "--since", "all")
                .WithExample("project", "pull", "hall9k", "--since", "28000");
            project.AddCommand<ProjectReconcileCommand>("reconcile")
                .WithDescription(
                    "Ask every node of THIS OWNER's own fleet for everything it holds of this project, "
                    + "by hand (task 252bc5cf). The invariant: every node in an owner's fleet holds every "
                    + "fleet- and team-scoped event of each project it registers, so any one of them can "
                    + "answer a new teammate's bootstrap in full. The daemon's sweep already asks each "
                    + "fleet sibling once per project on its own, and re-asks once if no answer completes "
                    + "within the outbox squash window, so this command is the lever for what that rule "
                    + "cannot reach: a reconcile h9k status reports stalled, or simply wanting the exchange "
                    + "to run again now. One ask per sibling, addressed to that node rather than broadcast, "
                    + "carrying the same explicit bound project pull --since all does, so each sibling "
                    + "answers from the start of its own log instead of from its replication switch-on "
                    + "point. Reads this project's ledger chain to learn the fleet, the same live read "
                    + "h9k project members does; everything after that is local, and the daemon's next "
                    + "message sweep sends the asks. h9k status shows each reconcile in progress or "
                    + "complete, with its envelope and record counts and how many streams are still held "
                    + "tail-only.")
                .WithExample("project", "reconcile", "hall9k");
            project.AddCommand<ProjectMembersCommand>("members")
                .WithDescription(
                    "List this project's members as the ledger's own chain read currently sees them (idea "
                    + "202383dc, T1): root fingerprint, the GitHub accounts that root's nodes declare for "
                    + "themselves in their own signed node files (unknown when none does), role (owner or "
                    + "member), that root's own fleet (its own root node plus every vouched node), and how "
                    + "each declared account stands against the repository's collaborators: declared, push "
                    + "confirmed; declared, read only; declared, not a collaborator; or declared, unchecked "
                    + "here when this node lacks push and so holds no roster. A declaration is a claim, "
                    + "never proof, so nothing here says verified. The collaborator roster is re-read "
                    + "through gh first and, when gh cannot answer, the stored copy is used and its date "
                    + "is printed under the table. The chain is recomputed fresh every run — a revocation "
                    + "or a removal another node made shows up the moment this runs again, never a local "
                    + "cache. Under the Root fingerprint, dimmed, is the newest display name declared "
                    + "across that root's own nodes when one is declared (task e6744304, h9k owner set "
                    + "--display-name): a label only, never part of any trust or cross-check decision.")
                .WithExample("project", "members", "hall9k");
            project.AddBranch("member", member =>
            {
                member.SetDescription("Change project membership");
                member.AddCommand<ProjectMemberRemoveCommand>("remove")
                    .WithDescription(
                        "Remove a root fingerprint's project membership: deletes members/<fingerprint>.yaml "
                        + "from the ledger's own members ref (a genuine tree deletion, never a tombstone). "
                        + "Refused, before any push, unless this node's own key is a live root key of an "
                        + "owner-role member in this project's own chain (idea 202383dc, T1; idea 6be68ee2, "
                        + "trust-ledger finding 2).")
                    .WithExample("project", "member", "remove", "hall9k",
                        "3f9c2a7e1b5d84a6f0c3e2b1a9d8c7f6e5d4c3b2a1908f7e6d5c4b3a29180716");
                member.AddCommand<ProjectMemberReaffirmCommand>("reaffirm")
                    .WithDescription(
                        "Rewrite a member's own members/<fingerprint>.yaml with a fresh, root-signed commit "
                        + "that bumps issued_at while keeping role and root_fingerprint unchanged — a "
                        + "content-changing rewrite, never a role or membership change (idea 6be68ee2). Use "
                        + "this to re-land a member file whose last write was signed by a node that is now "
                        + "merely vouched rather than a live root key, since the stricter members-write rule "
                        + "judges authorization against the chain's own live state at read time, not the "
                        + "signer's state when the write landed. Refused, before any push, unless this "
                        + "node's own key is a live root key of an owner-role member in this project's own "
                        + "chain.")
                    .WithExample("project", "member", "reaffirm", "hall9k",
                        "3f9c2a7e1b5d84a6f0c3e2b1a9d8c7f6e5d4c3b2a1908f7e6d5c4b3a29180716");
                member.AddCommand<ProjectMemberApproveCommand>("approve")
                    .WithDescription(
                        "Approve an owner-role member write a non-root node's own invite match asked this root "
                        + "to make (idea 6be68ee2, companion 1bb803e1) — a member-role write is performed "
                        + "automatically, but an owner-role one always waits here first, since it grants the "
                        + "new member the identical write access this node's own root key carries. h9k status "
                        + "prints the invite id to pass.")
                    .WithExample("project", "member", "approve", "hall9k", "3f9c2a7e-1b5d-84a6-f0c3-e2b1a9d8c7f6");
            });
            project.AddBranch("prompt-addendum", addendum =>
            {
                addendum.SetDescription(
                    "This project's own guidance, pasted after a shipped prompt builder's own rules section "
                    + "(idea b9b09779, piece 6) — additive only, never a replacement for or a reference to "
                    + "platform prose.");
                addendum.AddCommand<ProjectPromptAddendumSetCommand>("set")
                    .WithDescription(
                        "Replace the whole addendum for one prompt builder. Recorded here as an event only — "
                        + "the daemon alone writes it to the ledger — with who and when. Past the length cap, "
                        + "this refuses unless --over-cap names the reason to keep past it.")
                    .WithExample("project", "prompt-addendum", "set", "hall9k", "work", "--file", "work-guidance.md")
                    .WithExample(
                        "project", "prompt-addendum", "set", "hall9k", "agent", "--file", "agent-guidance.md",
                        "--over-cap", "\"house style needs the extra examples\"");
                addendum.AddCommand<ProjectPromptAddendumShowCommand>("show")
                    .WithDescription("Print one builder's own addendum exactly as this node's event stream last recorded it.")
                    .WithExample("project", "prompt-addendum", "show", "hall9k", "work");
                addendum.AddCommand<ProjectPromptAddendumListCommand>("list")
                    .WithDescription("Every prompt builder this project could address, and whether it currently has an addendum.")
                    .WithExample("project", "prompt-addendum", "list", "hall9k");
                addendum.AddCommand<ProjectPromptAddendumRemoveCommand>("remove")
                    .WithDescription("Clear a prompt builder's addendum. The daemon deletes it from the ledger on its next sweep.")
                    .WithExample("project", "prompt-addendum", "remove", "hall9k", "work");
            });
            project.AddBranch("run-skill", runSkill =>
            {
                runSkill.SetDescription(
                    "How to stand this project up on any member's machine (idea b9b09779, piece 4) — "
                    + "composed by a read-only discovery session from the repository's own README, docs, "
                    + "AGENTS.md, CLAUDE.md, skills, and build files, written to the ledger by the daemon, "
                    + "and carried in one shape every project shares so a review session or an "
                    + "orchestrator never has to guess.");
                runSkill.AddCommand<ProjectRunSkillShowCommand>("show")
                    .WithDescription(
                        "Print this project's run skill exactly as this node's event stream last recorded "
                        + "it, with who composed it, when, and against which commit. A project with none "
                        + "yet says what it is waiting on: a discovery the daemon will answer on its next "
                        + "sweep, a session dispatched with nothing recorded since (still composing, or "
                        + "lost mid-wait and never redispatched on its own), one that failed and why, or "
                        + "nobody having asked.")
                    .WithExample("project", "run-skill", "show", "hall9k");
                runSkill.AddCommand<ProjectRunSkillSetCommand>("set")
                    .WithDescription(
                        "Replace the run skill by hand, through the same event a discovery session's own "
                        + "answer comes back through — recorded here only, with the daemon writing the "
                        + "ledger on its next sweep. The file must carry all six shared sections; --shape "
                        + "states pointer, full-text, or none-discoverable, and the skill's first line is "
                        + "written from it. h9k project set <project> --discover-run-skill is the other "
                        + "way to change it: ask an agent to compose one instead.")
                    .WithExample("project", "run-skill", "set", "hall9k", "--file", "run.md", "--shape", "pointer")
                    .WithExample(
                        "project", "run-skill", "set", "hall9k", "--file", "run.md", "--shape", "full-text",
                        "--against-commit", "a542639f");
            });
        });

        config.AddBranch("owner", owner =>
        {
            owner.SetDescription("The human every node and project belongs to (PLAN.md §6.2), and their standing preferences");
            owner.AddCommand<OwnerShowCommand>("show")
                .WithDescription(
                    "One owner: identity, the projects registered to them, and every preference their work "
                    + "runs by. Takes the owner's name, an unambiguous fragment of it or their email, or their "
                    + "id — omit it entirely when this platform has one owner.")
                .WithExample("owner", "show")
                .WithExample("owner", "show", "brian");
            owner.AddCommand<OwnerSetCommand>("set")
                .WithDescription(
                    "Change an owner's standing preferences: whether closeout asks a pull request's reviewers "
                    + "to look again once a fix follow-up has pushed (Decisions Log #62), the skill this "
                    + "owner writes in (--voice-skill), which every prompt seam that composes text a human "
                    + "reads as theirs tells the session to load first, the review personas they hold "
                    + "(--persona), which decide how a pull request assigned to them is reviewed, and the "
                    + "name teammates see for them (--display-name, task e6744304), a label only, set per "
                    + "project with --project or as this machine's own default beneath every project that "
                    + "has none of its own, written into the affected project's own node file for h9k "
                    + "project members to show. A project setting outranks the re-request policy; the node "
                    + "default sits under both.")
                .WithExample("owner", "set", "--rerequest-review", "on")
                .WithExample("owner", "set", "brian", "--rerequest-review", "default")
                .WithExample("owner", "set", "--voice-skill", "my-voice")
                .WithExample("owner", "set", "brian", "--clear-voice-skill")
                .WithExample("owner", "set", "--persona", "engineer", "--persona", "qa")
                .WithExample("owner", "set", "brian", "--clear-personas")
                .WithExample("owner", "set", "--display-name", "Ada")
                .WithExample("owner", "set", "--display-name", "Ada L.", "--project", "hall9k")
                .WithExample("owner", "set", "--display-name", "''", "--project", "hall9k");
            owner.AddCommand<OwnerPromoteCommand>("promote")
                .WithDescription(
                    "Promote this node's own vouched key onto owner's ranked root-key set (idea 6be68ee2): "
                    + "writes owners/<root>/rotations/<n>.yaml, signed by this node's own key, into every "
                    + "non-archived project this owner is registered to. Refused unless this node currently "
                    + "holds a live successor record (h9k status names it 'successor'). A deliberate, loud act: "
                    + "prints every project it will write to and the key each write supersedes, then asks for "
                    + "confirmation, refusing outright in a non-interactive session with no --yes — a pty can "
                    + "still fake a terminal, so the key file's own 0600 permission is the real boundary. A "
                    + "re-run only writes to projects still missing the rotation and reports the rest as "
                    + "already rotated; a project where another heir's rotation already landed is refused there "
                    + "and never retried.")
                .WithExample("owner", "promote")
                .WithExample("owner", "promote", "--yes");
        });

        config.AddBranch("node", node =>
        {
            node.SetDescription(
                "This owner's own fleet of nodes (idea 202383dc, T1): vouch a node in, or revoke one, "
                + "writing owners/<root>/nodes/<node-id>.yaml or owners/<root>/revoked/<node-id>.yaml into "
                + "every non-archived project this owner is registered to, signed with this node's own key. "
                + "Refused, before any push, unless this node is itself currently enrolled in that owner's "
                + "own chain — the root itself, or a node already vouched into it and not revoked.");
            node.AddCommand<NodeInviteCommand>("invite")
                .WithDescription(
                    "Mint a single-use, node-of-owner invite secret (idea 202383dc, T2): writes "
                    + "owners/<root>/invites/<invite-id>.yaml — the secret's own hash, never the secret — "
                    + "into every non-archived project this owner is registered to, prints the secret exactly "
                    + "once, and keeps it only in this node's own local store. Refused per project, before any "
                    + "push, unless this node is itself currently enrolled in that owner's own chain there. "
                    + "Expires in 72 hours by default (h9k config set --invite-expiry-hours). Give the printed "
                    + "secret to the new node; h9k project join <project> --invite <secret> there proves "
                    + "possession, and this node's own daemon sweep vouches it in with no further prompt.")
                .WithExample("node", "invite");
            node.AddCommand<NodeVouchCommand>("vouch")
                .WithDescription(
                    "Vouch a node into this owner's own fleet: writes its node id, its own public key (read "
                    + "from its self-announced node file), and the time, then prints the vouched node's own "
                    + "key fingerprint. Latest of vouch or revocation wins in the ledger's own ref commit "
                    + "order, so vouching again after a bad revocation restores it.")
                .WithExample("node", "vouch", "5b2e9a41-6c3f-4d8e-9a1b-2c3d4e5f6a7b");
            node.AddCommand<NodeRevokeCommand>("revoke")
                .WithDescription(
                    "Revoke a node from this owner's own fleet. Takes effect the moment the next chain read "
                    + "runs anywhere; a later h9k node vouch for the identical node id undoes it.")
                .WithExample("node", "revoke", "5b2e9a41-6c3f-4d8e-9a1b-2c3d4e5f6a7b");
        });

        config.AddBranch("connection", connection =>
        {
            connection.SetDescription(
                "External accounts this install can reach. Access is modelled as a list of connections — "
                + "provider, account, credential reference — and projects bind to one, never to \"the "
                + "machine's GitHub\" (PLAN.md §10). A connection records WHERE its credential lives; the "
                + "secret itself never reaches an event payload.");
            connection.AddBranch("add", add =>
            {
                add.SetDescription("Register an external account");
                add.AddCommand<ConnectionAddJiraCommand>("jira")
                    .WithDescription(
                        "Register the Jira Cloud account Hall9k reads AND writes cards through (site, email, "
                        + "API token). The credentials are verified against the site before anything is "
                        + "recorded, and the token is stored by reference — an environment variable, a macOS "
                        + "keychain item, or a file under ~/.hall9k/credentials readable by you alone. Running "
                        + "it again replaces the existing connection, which is how a rotated token is applied. "
                        + "This one credential covers both directions: reading a card for import or "
                        + "verification, and every Jira write (create, update, comment), which still goes "
                        + "through a separate path (Decisions Log #102, #114) — an agent run composes the "
                        + "payload, and `h9k task write-jira` is the sole executor, submitting it against the "
                        + "Jira Cloud REST API with this same credential. Run `h9k doctor` to check the "
                        + "connection is usable for writes, or watch for a needs-you row if Jira ever rejects "
                        + "it. Hall9k never transitions a card — that stays a team's own workflow in Jira.")
                    .WithExample("connection", "add", "jira", "--site", "https://your-org.atlassian.net",
                        "--email", "you@example.com")
                    .WithExample("connection", "add", "jira", "--site", "https://your-org.atlassian.net",
                        "--email", "you@example.com", "--token-env", "JIRA_API_TOKEN");
                add.AddCommand<ConnectionAddLinearCommand>("linear")
                    .WithDescription(
                        "Register the Linear workspace Hall9k reads issues through, with a personal API key. "
                        + "Before anything is recorded Hall9k reads Linear's viewer and organization with the "
                        + "key, refuses one Linear rejects, and records the user's id and name and the workspace "
                        + "address (https://linear.app/<workspace>) on the connection. The key is prompted for "
                        + "by default and stored under ~/.hall9k/credentials readable by you alone (never "
                        + "inside a project, never replicated), or named with --token-env or, on macOS, "
                        + "--keychain; the key itself never reaches an event. An install holds one Linear "
                        + "connection, which means one Linear workspace; running it again replaces the "
                        + "connection and re-records the user and the workspace, which is how a rotated key is "
                        + "applied. A key from a different workspace is refused while any task carries a "
                        + "linear: reference (the reference records no workspace, so those links would silently "
                        + "point at another workspace) unless --change-workspace says that is intended. Success means only that Linear accepted the key: a key limited by "
                        + "permission or by team can still be refused on a later read or write. Then adopt "
                        + "issues with h9k task add --from-linear or h9k task link-linear.")
                    .WithExample("connection", "add", "linear")
                    .WithExample("connection", "add", "linear", "--token-env", "LINEAR_API_KEY")
                    .WithExample("connection", "add", "linear", "--token-env", "LINEAR_API_KEY", "--change-workspace");
                add.AddCommand<ConnectionAddClaudeCodeCommand>("claude-code")
                    .WithDescription(
                        "Register a Claude Code config directory as a claude-code connection on this node, so a "
                        + "project bound to it (h9k project set <project> --claude-code-account) runs every Claude "
                        + "Code session Hall9k starts for it under that directory's login, with CLAUDE_CONFIG_DIR "
                        + "set to the recorded path. Log in yourself first (CLAUDE_CONFIG_DIR='<dir>' claude, then "
                        + "/login): Hall9k never logs in, never reads the login's Keychain item or credentials file, "
                        + "and never handles a token. Before anything is recorded the directory must exist and "
                        + "claude auth status, run under it, must report a logged-in account with an email and an "
                        + "org id; a logged-out directory is refused with its login line, and a status with no "
                        + "account is refused naming the override credential (ANTHROPIC_API_KEY, "
                        + "CLAUDE_CODE_OAUTH_TOKEN, or similar) that hid it. The email, org, and subscription are "
                        + "recorded on this node only. Registering the same directory again re-observes the "
                        + "existing connection, which is how a deliberately changed login is accepted and how a "
                        + "refused account is cleared at once.")
                    .WithExample("connection", "add", "claude-code", "--config-dir", "~/.claude-alt");
            });
            connection.AddCommand<ConnectionListCommand>("list")
                .WithDescription(
                    "Every registered connection with where its credential lives and how many projects bind "
                    + "to it. Reads what is recorded and calls nothing, so it cannot fail because a site is "
                    + "unreachable.")
                .WithExample("connection", "list");
        });

        config.AddBranch("pr", pullRequest =>
        {
            pullRequest.SetDescription("Work with a task's pull request");
            pullRequest.AddCommand<PullRequestResolveCommand>("resolve")
                .WithDescription(
                    "Dispatch a follow-up run onto a done task's existing PR branch to resolve review feedback "
                    + "(fix failing CI with --checks, or rebase onto its base branch with --rebase). Also resets "
                    + "the closeout monitor's automatic retry budget. On a task you are driving by hand (its "
                    + "interactive flag is on), closeout only reports what it finds and holds a pre-approved "
                    + "merge; this is your go: in any form it clears the flag, as h9k task revise "
                    + "--clear-interactive-mode does and in the same step, then dispatches the follow-up, which "
                    + "starts from the triage report when one exists and runs fully automatically.")
                .WithExample("pr", "resolve", "28b19893")
                .WithExample("pr", "resolve", "28b19893", "--checks")
                .WithExample("pr", "resolve", "28b19893", "--rebase");
            pullRequest.AddCommand<PullRequestFeedbackCommand>("feedback")
                .WithDescription(
                    "Decide feedback from someone outside the project's roster (the trust chain's declared GitHub "
                    + "accounts, matched by numeric account id). On a public repository, or wherever h9k project "
                    + "set --review-requires-membership is on, a changes-requested review or an unresolved review "
                    + "thread such an account wrote dispatches no lap and is read by no session: closeout raises "
                    + "one needs-you item for it on h9k status, naming the reviewer, the kind and the link, and "
                    + "holds a pre-approved merge until you answer. --go has the next poll dispatch one fix lap "
                    + "that carries that feedback, even if the head has moved since; --decline dispatches nothing "
                    + "(a declined review stops holding the merge, a declined thread stays unresolved and keeps "
                    + "holding it). With no feedback named it lists what the task holds, never the reviewer's own "
                    + "words. Only you can give the go: it is what lets a stranger's text reach a session that "
                    + "skips permissions.")
                .WithExample("pr", "feedback", "28b19893")
                .WithExample(
                    "pr", "feedback", "28b19893", "\"https://github.com/a/b/pull/1#pullrequestreview-9\"", "--go")
                .WithExample("pr", "feedback", "28b19893", "PRRT_kwDO", "--decline");
            pullRequest.AddCommand<PullRequestReplyCommand>("reply")
                .WithDescription(
                    "Post one reply on a task's own pull request, inside a review thread (--thread) or as the "
                    + "one top-level comment that answers a review's own body (--review) — the platform's "
                    + "posting path, and the only route a dispatched session has to either. A decline or a "
                    + "route into a thread, or onto a review body, a PERSON wrote is refused outright and "
                    + "recorded: telling a colleague their point does not hold is yours to send, so the lap "
                    + "drafts it, parks, and h9k review resolve posts it as written, posts your own text, or "
                    + "posts nothing. Whose review it is comes from GitHub, read when this runs. A bot's "
                    + "thread or review posts a decline or a route at once. A fix reply, to anyone, posts "
                    + "nothing now: it is recorded, and the platform posts it and resolves the thread after "
                    + "its push has moved the pull request's head, so do not resolve a fix's thread "
                    + "yourself (PLAN.md log #62, #159).")
                .WithExample(
                    "pr", "reply", "28b19893", "--thread", "PRRT_kwDO", "--disposition", "fix",
                    "--body", "\"Fixed in the commit above: the sentinel is reused now.\"")
                .WithExample(
                    "pr", "reply", "28b19893", "--review",
                    "\"https://github.com/a/b/pull/1#pullrequestreview-9\"", "--disposition", "fix",
                    "--body", "\"Fixed above.\"");
            pullRequest.AddCommand<PullRequestReplyGuardCommand>("reply-guard")
                .WithDescription(
                    "Not for you: the PreToolUse hook every headless session launches with, which refuses the "
                    + "shell routes that put text on a pull request, inside a review thread or at the top "
                    + "level, so every reply goes through h9k pr reply. Reads Claude Code's hook payload on stdin and exits 2 to refuse. Registered "
                    + "rather than hidden so the same check can be run by hand when a session reports a "
                    + "refusal you did not expect: pipe the payload in on stdin.")
                .WithExample("pr", "reply-guard");
            pullRequest.AddCommand<PrReviewGitOutputGuardCommand>("review-git-guard")
                .WithDescription(
                    "Not for you: the PreToolUse hook a pr-review session launches with, which refuses a "
                    + "git diff/git log call that would write or read outside the checkout or run a "
                    + "program: an --output flag (the one way either otherwise read-only subcommand "
                    + "writes), --no-index, -O or an absolute/$-rooted/../ path (the ways either reads "
                    + "a file instead of the checkout's own history), --ext-diff or --show-signature "
                    + "(which hand the output to a configured program), or an unterminated quote, an unquoted "
                    + "brace group, or an unquoted $ expansion that could reassemble into any of those "
                    + "once bash runs the command. Reads Claude Code's hook payload "
                    + "on stdin and exits 2 to refuse. Registered rather than hidden so the same check can "
                    + "be run by hand when a session reports a refusal you did not expect: pipe the "
                    + "payload in on stdin.")
                .WithExample("pr", "review-git-guard");
            pullRequest.AddCommand<PullRequestReviewCommand>("review")
                .WithDescription(
                    "Run YOUR own review lap on a pull request (PLAN.md log #149). Attaches to the pr-review "
                    + "task this node already holds for it — auto-adopted from a GitHub reviewer assignment, "
                    + "or created by h9k task add --from-pr — and adopts the pull request itself only when no "
                    + "live task exists. Reuses that task's read-only, detached checkout of the pull request's "
                    + "head (--no-worktree skips it, for reviewing against a deployed environment) and prints "
                    + "a briefing to paste into a Claude Code session you start yourself: the stated objective "
                    + "and acceptance criteria when this node can read the authoring task, the surfaces touched "
                    + "with a blast-radius summary, what CI ran, and the platform's own merged findings report "
                    + "when the automated review has already parked one. For a project bound to a Claude Code "
                    + "account (h9k project set --claude-code-account), it names the account and prints a start "
                    + "command carrying it and the lap's settings file, so the session you start runs under that "
                    + "account. The briefing is factual and offers no "
                    + "test scenarios or areas of concern — the session gives those the moment you ask, and "
                    + "helps with local setup, running the suites, or writing end-to-end tests. It never "
                    + "commits to or pushes the pull request's branch, and git push is denied for the session "
                    + "outright. The lap never ends on its own: h9k pr approve or h9k pr request-changes ends it. "
                    + "--since-my-review is the scoped second lap once your review is posted and its author "
                    + "has answered: it reads only the replies on threads you opened and the commits pushed "
                    + "since, skips the objective, blast radius, CI and the earlier findings report entirely, "
                    + "and reports findings in the same shape so you direct them the same way.")
                .WithExample("pr", "review", "42")
                .WithExample("pr", "review", "https://github.com/Hallmanac/hall9k/pull/42")
                .WithExample("pr", "review", "42", "--no-worktree")
                .WithExample("pr", "review", "42", "--since-my-review");
            pullRequest.AddCommand<PullRequestThreadsCommand>("threads")
                .WithDescription(
                    "Read every inline review thread on a pull request, read-only: for each one the "
                    + "location (path:line), whether it is resolved, who opened it, and every comment it "
                    + "read verbatim with its author's login. The route to the threads from inside a "
                    + "review lap, where gh pr view and gh pr diff do not return them and gh api is "
                    + "denied. Reads under the project's own GitHub account, the way h9k pr review does, "
                    + "and writes nothing to GitHub or to the task store. The read is capped at 100 "
                    + "threads and 100 comments per thread; when a cap is hit the output says what is "
                    + "not shown rather than presenting the read as complete.")
                .WithExample("pr", "threads", "42")
                .WithExample("pr", "threads", "Hallmanac/hall9k#42", "--project", "hall9k");
            pullRequest.AddCommand<PullRequestApproveCommand>("approve")
                .WithDescription(
                    "End your review lap with an approval: posts an APPROVE review on the pull request's "
                    + "CURRENT head with --note as its body, under your own GitHub login. Records the verdict "
                    + "on the pr-review task, then finalizes it exactly as h9k review resolve --merge-ready "
                    + "does — worktree released, task Done, no merge ever observed. The review is posted "
                    + "before anything is recorded, so a post that fails records nothing and you simply run "
                    + "the command again.")
                .WithExample("pr", "approve", "28b19893", "--note", "\"Reads clean; the lease fence is the right shape.\"");
            pullRequest.AddCommand<PullRequestRequestChangesCommand>("request-changes")
                .WithDescription(
                    "End your review lap by asking for changes: posts a REQUEST_CHANGES review on the pull "
                    + "request's CURRENT head with --note as its body and every --finding as a line comment, "
                    + "under your own GitHub login. Records the verdict and finalizes the pr-review task the "
                    + "same way h9k pr approve does. GitHub rejects the whole review when a finding names a "
                    + "line the diff does not contain, so nothing is posted and nothing recorded until every "
                    + "line is one it accepts.")
                .WithExample(
                    "pr", "request-changes", "28b19893", "--note", "\"Two real defects.\"",
                    "--finding", "\"src/Hall9k.Cli/Program.cs:42: this swallows the cancellation\"");
        });

        config.AddBranch("review", review =>
        {
            review.SetDescription("Work with the pre-PR review loop (PLAN.md log #24)");
            review.AddCommand<ReviewResolveCommand>("resolve")
                .WithDescription(
                    "Record your verdict on a review-parked run: --merge-ready runs one mandatory full-scope "
                    + "verification gate over the fix (unless this tip was already gated at full scope) and "
                    + "the pull request opens only if it passes (pair it with --reason to say why, e.g. the "
                    + "evidence that dismissed a finding), "
                    + "--needs-fixes <reason> dispatches a fix session (and, like pr resolve, restores the "
                    + "automatic fix budget). Both verdicts and their reasons are recorded on the task and "
                    + "carried into every later fresh-context review pass, but they are not read the same way: "
                    + "a --merge-ready reason is a dismissal, so a later pass treats the question as settled and "
                    + "does not re-raise it without new evidence; a --needs-fixes reason confirms the defect is "
                    + "real, so a later pass checks whether the fix actually landed and reports it again if it "
                    + "did not — except on a thread-dispute park, which settles a disputed thread rather than a "
                    + "review finding and is not carried forward this way. The park reason and findings files "
                    + "name what needs judging. One park asks a second question first: where a fix lap "
                    + "disagreed with a HUMAN reviewer's changes-requested finding, it posted nothing and "
                    + "drafted a reply instead, so your verdict must come with one of --post-reply-as-written, "
                    + "--post-reply \"<your text>\", or --post-nothing — the platform never sends a "
                    + "disagreement to a person without you choosing it (task: a changes-requested "
                    + "pull-request review from a human becomes a fix lap).")
                .WithExample("review", "resolve", "28b19893", "--merge-ready")
                .WithExample("review", "resolve", "28b19893", "--merge-ready", "--reason", "\"False positive - confirmed via git log\"")
                .WithExample("review", "resolve", "28b19893", "--needs-fixes", "\"The limiter reset finding is real; fix it as the reviewer described\"")
                .WithExample("review", "resolve", "28b19893", "--merge-ready", "--post-reply-as-written")
                .WithExample("review", "resolve", "28b19893", "--needs-fixes", "\"Do it their way after all\"", "--post-nothing");
            review.AddCommand<ReviewProceedCommand>("proceed")
                .WithDescription(
                    "Interactive mode's bare-proceed lever (task: interactive mode becomes a recorded property "
                    + "of the task): a boundary with no dispute needs only this — no verdict, no reason, just "
                    + "your recorded go to continue exactly where the park interrupted the loop. Refused on a "
                    + "run parked for a genuine dispute or a cap/budget reason, which still take only "
                    + "h9k review resolve. At the boundary before the pull request opens (a task's human gate, "
                    + "or interactive mode's gates-to-pull-request park) it approves the branch tip the park "
                    + "recorded: the daemon re-checks that the branch has not moved and the worktree holds "
                    + "nothing uncommitted, and parks there again instead of opening the pull request when "
                    + "either changed.")
                .WithExample("review", "proceed", "28b19893");
            review.AddCommand<ReviewBriefCommand>("brief")
                .WithDescription(
                    "Prints the briefing for the stop before a pull request opens: a task's human gate "
                    + "(h9k task add --human-gate) or interactive mode's gates-to-pull-request boundary. In "
                    + "order: the opening paragraph of the run's own pull request summary (at most 150 words, "
                    + "cut with a pointer to the full file), what was asked for, how automated review settled "
                    + "(the settlement word, the cycle count, and the findings left unfixed with a pointer to "
                    + "the merged report), the commits oldest first with a total of files and lines changed "
                    + "(past 20 commits, a count), then where the branch lives, git lines that open the whole "
                    + "change and each commit in the compare tool git is configured to use, how to run it "
                    + "(h9k task run-local, when the project has a run skill), how to step in (h9k task "
                    + "drive), and your choices. Read-only: no GitHub pull request exists yet and none is "
                    + "called, no session starts, and nothing is recorded. Answers only on the machine that "
                    + "holds the run's worktree and names the node that does elsewhere; refused anywhere but "
                    + "this stop, naming h9k task next.")
                .WithExample("review", "brief", "28b19893");
            review.AddCommand<ReviewFixedCommand>("fixed")
                .WithDescription(
                    "You fixed the findings yourself (task: a human at the wheel takes the fix role herself): "
                    + "at interactive mode's review-verdict-to-fix park, or at the boundary before the pull "
                    + "request opens (a task's human gate, or interactive mode's gates-to-pull-request park), "
                    + "records that your fix is committed on "
                    + "the branch, pushes it when the pull request is already open, and re-enters the loop at "
                    + "the fix-to-re-review boundary — so the gates run over your commits and a fresh review "
                    + "pass reads them as this cycle's fix, scoped exactly as a fix session's would be. No fix "
                    + "session is dispatched. The fourth choice at that park, alongside review proceed (send "
                    + "the agent), review resolve --needs-fixes (send it with a redirect) and review resolve "
                    + "--merge-ready (overrule the finding), none of whose meanings this changes. Refused over "
                    + "an uncommitted worktree, naming the files, and, at the review-verdict-to-fix park, "
                    + "refused when the branch tip has not moved since the park unless --no-change \"<why>\" "
                    + "says why — and refused the other way too, when --no-change is passed over a tip that "
                    + "DID move: your commits are that cycle's answer, and it cannot also be a deliberate "
                    + "no-change dismissal. At the boundary before the pull request opens no finding is "
                    + "waiting, so --no-change is always refused there and an unmoved tip is refused too "
                    + "(approve it with h9k review proceed instead). Works the same at a "
                    + "closeout-side fix park on a follow-up reopened by a changes-requested review or by "
                    + "failing checks.")
                .WithExample("review", "fixed", "28b19893")
                .WithExample("review", "fixed", "28b19893", "--no-change", "\"The limiter reset is already handled by the retry sweep - confirmed by reading RetryEngine.cs\"");
        });

        config.AddCommand<StatusCommand>("status")
            .WithDescription(
                "The attention pane: what needs you, what has gone quiet, what is running — bounded and "
                + "glanceable, with everything else counted in the header. Browsing lives under the nouns "
                + "(h9k task list, h9k project list); this answers \"what should I look at right now\". "
                + "It shows your own work: the tasks this node's owner may act on, or has asked to take. "
                + "A teammate's task is held back, counted in no band, and the header says once how many "
                + "rows that is; --everyone lists them as a Teammates band of their own, which names each "
                + "owner and the node each task is on (the node holding it, the node a now-speed review's run "
                + "is on, or the node a task is placed on, whether it is Queued or has moved on), and never "
                + "carries a cause or a next step "
                + "written for the owner. A pr-review task a teammate has offered you (h9k task grant --to) "
                + "shows as an \"Offered to you\" line naming the task, who offered it and why, with the "
                + "h9k task take that accepts it; the line goes once the offer ends.")
            .WithExample("status")
            .WithExample("status", "--everyone");
        config.AddCommand<LogsCommand>("logs")
            .WithDescription(
                "A run's transcript, rendered from the stream-json the agent wrote (or --raw for the "
                + "stream-json itself). Defaults to the task's latest run, which is the one you want "
                + "after a failure; --run reaches an earlier one, and h9k task show lists their ids. "
                + "This is the log dive h9k status is meant to save you, so reach for it when the pane "
                + "has already told you which task to look at.")
            .WithExample("logs", "28b19893")
            .WithExample("logs", "28b19893", "--raw")
            .WithExample("logs", "28b19893", "--run", "01a0248c-87e1-727f-a721-e1635e5ef65f");

        config.AddCommand<DoctorCommand>("doctor")
            .WithDescription(
                "Check the tools a registered project needs (git always, gh when a remote is GitHub, "
                + "the same facts the generated project AGENTS.md lists) and diagnose the database "
                + "situation: is a connection string configured, is it reachable (nothing listening vs. "
                + "credentials rejected are named separately), and is the schema there, offering to fix "
                + "what it can along the way (starting Hall9k's own Postgres, creating the schema). The "
                + "database check is the same one any other command runs automatically the moment it "
                + "cannot reach a database, available here on demand (Decisions Log #58, #73). --yes "
                + "remediates non-interactively, for a script or a dispatched agent; --no-configure "
                + "withholds the one remediation that guesses, recording no connection string where "
                + "none resolves (Decisions Log #118), and skips the live release check and the courier "
                + "section, which the restart hand-off has no use for while the daemon is down. Once the "
                + "database check passes, a courier section lists each project with an orchestrator window "
                + "registered on this node and warns on a feed courier that has failed five or more times in "
                + "a row (with the last reason), a spent per-day courier cap, or a feed item left undrained "
                + "for over an hour under a live window. When a project tracks "
                + "its backlog in Jira, or has a Linear team bound, it also probes that connection, "
                + "telling no connection, a rejected key, and a probe that could not confirm either "
                + "apart; a failure there does not stop the rest of the run. Its Claude Code accounts section "
                + "checks each bound claude-code connection, and warns when the running daemon's environment or "
                + "doctor's own shell carries CLAUDE_CONFIG_DIR, which every session started under the default "
                + "login ignores, naming the fix.")
            .WithExample("doctor")
            .WithExample("doctor", "--yes")
            .WithExample("doctor", "--yes", "--no-configure");

        config.AddCommand<InstallCommand>("install")
            .WithDescription(
                "Publish h9k + h9kd binaries to ~/.hall9k/bin, publish the canonical skill set to "
                + "~/.hall9k/skills, and put h9k on the PATH. Registers no background service and no login "
                + "item — the daemon is started on demand (h9k daemon start). --repo builds locally with the "
                + ".NET SDK (the default); --from-release stages an already-downloaded, checksum-verified "
                + "release payload instead, which is what the bootstrap scripts and h9k update use on a bare "
                + "machine. Re-run after a merge or a release to refresh; a running daemon is offered a "
                + "restart (Decisions Log #31, backlog 42).")
            .WithExample("install")
            .WithExample("install", "--restart")
            .WithExample("install", "--from-release", "/tmp/hall9k-osx-arm64");

        config.AddCommand<UninstallCommand>("uninstall")
            .WithDescription(
                "Take the platform off this machine without taking the work with it (Decisions Log #83): stop a "
                + "running daemon, unregister autostart, drop the PATH link, and remove everything h9k install "
                + "itself wrote under ~/.hall9k — bin/, the skill set, logs — while leaving a registered "
                + "project's home, config.json, your credentials, and anything else you put there untouched. The "
                + "hall9k-postgres container is stopped, never removed, and its data volume is never touched, so "
                + "a later h9k install reconnects to every task, run, and idea exactly as it was. --purge-data is "
                + "the only path that destroys the container and its volume too, and it asks for confirmation "
                + "first (--yes skips the prompt for a non-interactive run).")
            .WithExample("uninstall")
            .WithExample("uninstall", "--purge-data")
            .WithExample("uninstall", "--purge-data", "--yes");

        config.AddCommand<UpdateCommand>("update")
            .WithDescription(
                "The one-command path for a machine already installed: resolve the latest GitHub release's "
                + "tag and fetch its archive for this platform via gh, verify its artifact attestation (pinned "
                + "to that tag and to release.yml) and its checksum, republish binaries and the canonical "
                + "skill set through the same idempotent path as h9k install --from-release, and offer the "
                + "daemon restart — no repo checkout, no .NET SDK. gh must be authenticated against the "
                + "release's repository and no older than 2.68.0 (attestation support with --source-ref and "
                + "--signer-workflow); an unattested or "
                + "tampered archive is refused outright, with no flag to skip that check (backlog 42, "
                + "security review idea 6be68ee2).")
            .WithExample("update")
            .WithExample("update", "--restart");

        config.AddBranch("daemon", daemon =>
        {
            daemon.SetDescription(
                "The daemon's CLI-owned lifecycle (Decisions Log #31): start and stop on demand; a stopped daemon "
                + "costs latency, never correctness — startup adopts, sweeps, and closes out whatever happened while down");
            daemon.AddCommand<DaemonStartCommand>("start")
                .WithDescription(
                    "Launch h9kd detached from this terminal (it survives shell exit), logging to ~/.hall9k/h9kd.log. "
                    + "Refuses politely if one is already running, then reports what startup caught up on "
                    + "(runs adopted, leases swept, merges observed).")
                .WithExample("daemon", "start");
            daemon.AddCommand<DaemonStopCommand>("stop")
                .WithDescription(
                    "Stop h9kd gracefully: in-flight event appends finish, detached agents keep running and are "
                    + "adopted on the next start. Goes through the service manager (launchctl, Task Scheduler) "
                    + "when autostart owns the job, so stopped means stopped.")
                .WithExample("daemon", "stop");
            daemon.AddCommand<DaemonStatusCommand>("status")
                .WithDescription(
                    "Running or not, pid, uptime, autostart posture, the last few log lines, and the effective "
                    + "operating settings (concurrency, model roles) with where each one came from")
                .WithExample("daemon", "status");
            daemon.AddBranch("autostart", autostart =>
            {
                autostart.SetDescription(
                    "Start-at-login, strictly opt-in — never implied by install or start (macOS launchd "
                    + "LaunchAgent; Windows Task Scheduler logon task, never a service)");
                autostart.AddCommand<DaemonAutostartEnableCommand>("enable")
                    .WithDescription(
                        "Register the platform's start-at-login mechanism: h9kd starts at login and restarts "
                        + "after a crash — never after a clean stop, and h9k daemon stop always still means stopped")
                    .WithExample("daemon", "autostart", "enable")
                    .WithExample("daemon", "autostart", "enable", "--run-level", "highest");
                autostart.AddCommand<DaemonAutostartDisableCommand>("disable")
                    .WithDescription("Fully unregister start-at-login (stops an autostart-owned daemon and says so)")
                    .WithExample("daemon", "autostart", "disable");
                autostart.AddCommand<DaemonAutostartLaunchCommand>("launch")
                    .WithDescription(
                        "Windows only, and not a command to type: this is the vehicle the registered logon task "
                        + "runs, through wscript.exe and cmd.exe, at every login. It opens ~/.hall9k/h9kd.log with "
                        + "FILE_APPEND_DATA and a share mode that admits readers, other writers and a delete, hands "
                        + "that handle to h9kd as its stdout and stderr, closes its own copy, then waits for the "
                        + "daemon and exits with its exit code so Task Scheduler's restart-on-failure still sees a "
                        + "crash. A handle cannot be passed through the VBScript command line the registration "
                        + "composes, which is the whole reason this stands between cmd.exe and h9kd rather than a "
                        + "shell redirect (PLAN.md §16 PLACEHOLDER-d4e64dfa). Run h9k daemon start for an on-demand daemon.")
                    .WithExample(
                        "daemon", "autostart", "launch",
                        "--binary", @"C:\Users\you\.hall9k\bin\h9kd.exe",
                        "--log", @"C:\Users\you\.hall9k\h9kd.log");
            });
        });

        config.AddBranch("config", operatingSettings =>
        {
            operatingSettings.SetDescription(
                "The daemon's durable operating settings — concurrency and the model-by-role policy — read "
                + "from the platform config file (~/.hall9k/config.json) so an autostart-launched daemon runs "
                + "with the operator's settings and not just built-in defaults (backlog 59). Precedence: an "
                + "environment variable outranks this file, which outranks the built-in default. Hand-editing "
                + "the file works just as well as these commands. --interactive-claim-stale-after-days is the "
                + "one exception to all of this: it has no environment-variable tier and no daemon-startup "
                + "binding, since there is no daemon-side reclaim to configure — h9k status reads it straight "
                + "from the file on every render.");
            operatingSettings.AddCommand<ConfigShowCommand>("show")
                .WithDescription(
                    "The effective operating settings right now, and where each one came from: an environment "
                    + "variable, the platform config file, or the built-in default — the same precedence "
                    + "DaemonOptions binds by at daemon startup. --interactive-claim-stale-after-days is read "
                    + "straight from the file instead; it binds nothing at daemon startup. Beneath the settings "
                    + "it prints this period's recorded spend, by model and then by the Claude Code account each "
                    + "run on this node was dispatched under, with one unattributed line for other nodes' runs, "
                    + "older runs, and sessions outside a run.")
                .WithExample("config", "show");
            operatingSettings.AddCommand<ConfigSetCommand>("set")
                .WithDescription(
                    "Write one or more operating settings to the platform config file. A running daemon picks "
                    + "up most changes on its next start (h9k daemon stop, then h9k daemon start) — it binds "
                    + "configuration once, at startup, the same as every environment variable it reads. "
                    + "--interactive-claim-stale-after-days is the exception: h9k status reads it fresh from "
                    + "the file on every render, so a new value is in force immediately, with no daemon restart "
                    + "and no environment variable to outrank it. --release-channel behaves the same way: "
                    + "h9k update reads it fresh from the file at each run, and so does "
                    + "--release-check-interval-hours, which the daemon's release check reads after every check. "
                    + "--lesson-picker (off, shadow or on; shadow is the default) is read fresh at every prompt "
                    + "composition too, so the next prompt a task composes follows it.")
                .WithExample("config", "set", "--max-concurrent-task-runs", "2")
                .WithExample("config", "set", "--session-cap-per-run", "1")
                .WithExample("config", "set", "--orchestrator-model", "sonnet")
                .WithExample("config", "set", "--effort", "high")
                .WithExample("config", "set", "--effort-build", "xhigh", "--effort-review", "high")
                .WithExample("config", "set", "--effort-review-verify", "medium")
                .WithExample("config", "set", "--effort-courier", "default")
                .WithExample("config", "set", "--model-review", "sonnet", "--model-fix", "haiku")
                .WithExample("config", "set", "--model-review-verify", "sonnet")
                .WithExample("config", "set", "--model-review-finalpass", "sonnet")
                .WithExample("config", "set", "--interactive-claim-stale-after-days", "5")
                .WithExample("config", "set", "--release-channel", "all")
                .WithExample("config", "set", "--release-check-interval-hours", "1")
                .WithExample("config", "set", "--lesson-picker", "on")
                .WithExample("config", "set", "--spend-budget", "5000000", "--spend-period", "week")
                .WithExample("config", "set", "--session-containment", "false")
                .WithExample("config", "set", "--review-stage-composition", "skip-final-pass", "--accept-reduced-review");
        });

        config.AddBranch("orchestrator", orchestrator =>
        {
            orchestrator.SetDescription(
                "A lean node or project orchestrator window: what it is running, its launch text, where "
                + "its recipe and journal are, and whether one is live on this node right now (task: an "
                + "operator starts a lean node or project orchestrator window; idea 89471598, piece 1). "
                + "None of these commands launch a session — an operator copies the printed line and pastes "
                + "it into a fresh terminal themselves, and the window registers itself once it is up.");
            orchestrator.AddCommand<OrchestratorNodeCommand>("node")
                .WithDescription(
                    "The node orchestrator's own view: h9k daemon status's liveness, the node's launch text "
                    + "for the given CLI, the recipe path (~/.hall9k/recipes/orchestrator.md, written once by "
                    + "the orchestrator-recipe-generator skill), the journal path with its last-written time, "
                    + "and the last measured turn-one cost with its date, or 'not measured'. Never launches.")
                .WithExample("orchestrator", "node")
                .WithExample("orchestrator", "node", "--cli", "claude-code");
            orchestrator.AddCommand<OrchestratorProjectCommand>("project")
                .WithDescription(
                    "A project orchestrator's own view, the same shape as h9k orchestrator node. With no "
                    + "project named and exactly one registered, that one is used; with several, one block "
                    + "prints per project rather than prompting. Never launches.")
                .WithExample("orchestrator", "project")
                .WithExample("orchestrator", "project", "hall9k");
            orchestrator.AddCommand<OrchestratorRefreshAnchorsCommand>("refresh-anchors")
                .WithDescription(
                    "Re-render the launch anchor (recipes/launch-anchor.md) in the node home and in every "
                    + "registered project home that already has one, from this build. h9k install and h9k "
                    + "update run it through the newly installed binary after the swap, so a project window "
                    + "never launches on an anchor older than the installed build; running it by hand is "
                    + "only needed to repair one. A home with no anchor is left without one (h9k project "
                    + "init renders the whole set), and a project home's settings.json is not touched. An "
                    + "unreadable registry or an unwritable home is reported and skipped, never a failure.")
                .WithExample("orchestrator", "refresh-anchors");
            orchestrator.AddCommand<OrchestratorRegisterCommand>("register")
                .WithDescription(
                    "Declare this window the live orchestrator for a project on this node, recording its "
                    + "session name, process id, agent CLI, and the time (idea 89471598, piece 1). The launch "
                    + "anchor calls this as its first start-up step, so the record exists without anyone typing "
                    + "it. Presence has to be declared rather than discovered: Claude Code's own session "
                    + "registry cannot tell this window from the discovery, refinement, and planning sessions "
                    + "that also run in the same project home, and another vendor's CLI may keep no registry at "
                    + "all — a process id is the one identity they all share. The same session registering "
                    + "again is a no-op; a second live orchestrator for the same project on this node is "
                    + "refused naming the live one, unless --replace records that one as shut down first.")
                .WithExample("orchestrator", "register", "--project", "hall9k", "--session", "hall9k-orchestrator",
                    "--pid", "48213", "--cli", "claude-code")
                .WithExample("orchestrator", "register", "--project", "hall9k", "--session", "hall9k-orchestrator",
                    "--pid", "48213", "--cli", "claude-code", "--replace");
            orchestrator.AddCommand<OrchestratorDeregisterCommand>("deregister")
                .WithDescription(
                    "Record that this project's orchestrator window on this node has gone, deliberately — "
                    + "what the recipe's own restart and close steps call, so a normal exit reads as a "
                    + "shutdown rather than waiting to be found gone by the daemon's presence sweep. "
                    + "Idempotent: a project with nothing registered here says so and exits zero. --pid is "
                    + "the leaving window's own process id, so it drops its own claim and only its own — a "
                    + "registration another window holds is left standing and reported, never ended here.")
                .WithExample("orchestrator", "deregister", "--project", "hall9k", "--pid", "48213");
            orchestrator.AddCommand<OrchestratorStatusCommand>("status")
                .WithDescription(
                    "Whether an orchestrator window is live for a project on this machine: its session name, "
                    + "CLI, process id, and how long it has been up — or 'none live' with the last shutdown or "
                    + "loss time. Liveness is by process id, so it answers for any vendor's CLI. The h9k status "
                    + "header carries the same line. With no --project, every registered project is reported.")
                .WithExample("orchestrator", "status", "--project", "hall9k")
                .WithExample("orchestrator", "status");
            orchestrator.AddCommand<OrchestratorFeedCommand>("feed")
                .WithDescription(
                    "What happened on this project while no window was live (idea 89471598): every "
                    + "event past this project's own feed cursor that its --orchestrator-feed band "
                    + "admits, oldest first, grouped by task and written as one plain line each, from "
                    + "the feed's own table of event type to wording. Not a second store — a cursor "
                    + "over this node's own event log and an interest filter, so nothing is buffered "
                    + "and nothing is lost by not reading it. "
                    + "A teammate's replicated activity on a task your owner root may not act on is left "
                    + "out at every band, and another owner abandoning or resolving one of your tasks is "
                    + "shown at every band as an urgent item naming who did it and why. "
                    + "A plain read shows the same items again next time; --drain is "
                    + "the explicit 'I have read these' that moves the cursor; --since reads history "
                    + "and never moves it. Set the band with h9k project set <name> "
                    + "--orchestrator-feed actionable|transitions|everything.")
                .WithExample("orchestrator", "feed", "--project", "hall9k")
                .WithExample("orchestrator", "feed", "--project", "hall9k", "--drain")
                .WithExample("orchestrator", "feed", "--project", "hall9k", "--since", "6h");
            orchestrator.AddBranch("launch-text", launchText =>
            {
                launchText.SetDescription(
                    "The exact command line an operator pastes to start a window, one setting per agent CLI "
                    + "(--cli, default claude-code) — on the node by default, or on a project with --project.");
                launchText.AddCommand<OrchestratorLaunchTextShowCommand>("show")
                    .WithDescription(
                        "Print a CLI's launch text and when it was last measured. Before anything is ever set, "
                        + "this prints the platform's own computed default for claude-code — --strict-mcp-config, "
                        + "--setting-sources project, the scope's --settings and --append-system-prompt-file, its "
                        + "working directory, and an opening message — so there is always something to paste.")
                    .WithExample("orchestrator", "launch-text", "show")
                    .WithExample("orchestrator", "launch-text", "show", "--cli", "claude-code", "--project", "hall9k");
                launchText.AddCommand<OrchestratorLaunchTextSetCommand>("set")
                    .WithDescription(
                        "Replace a CLI's launch text outright. Any measurement already recorded for this CLI is "
                        + "cleared: it was observed against the line being replaced, not this one.")
                    .WithExample("orchestrator", "launch-text", "set", "--cli", "claude-code",
                        "\"claude --strict-mcp-config --append-system-prompt-file recipes/launch-anchor.md\"")
                    .WithExample("orchestrator", "launch-text", "set", "--cli", "claude-code", "--project", "hall9k",
                        "\"claude --strict-mcp-config --append-system-prompt-file recipes/launch-anchor.md\"");
            });
            orchestrator.AddCommand<OrchestratorMeasureCommand>("measure")
                .WithDescription(
                    "Run the fixed one-turn probe against a window started from the launch text (only "
                    + "claude-code is implemented today) and stamp the observed turn-one token count, with "
                    + "today's date, onto that launch-text record. The method never changes between runs, so a "
                    + "number recorded today is comparable to one recorded next month, or on a different "
                    + "project. On the node by default, or on a project with --project.")
                .WithExample("orchestrator", "measure")
                .WithExample("orchestrator", "measure", "--cli", "claude-code", "--project", "hall9k");
        });

        config.AddBranch("decide", decide =>
        {
            decide.SetDescription(
                "Record and read binding decisions (idea d805fd8b). A decision is one claim, stated as a "
                + "rule rather than a story, self-contained enough to read on its own six months from now, "
                + "and carrying the incident that produced it where there was one. The bare positional "
                + "form always writes and never reads: every read lives behind a subcommand, so no shape "
                + "of this command looks like a query and turns out to have appended an event. The id it "
                + "prints is the citation key — a stable identity from the moment of recording, rather "
                + "than a sequential number assigned at merge time.");
            decide.AddExample("decide",
                "\"Agents never push; the daemon pushes every branch with --force-with-lease\"");
            decide.AddExample("decide", "\"Every event type is classified before it ships\"",
                "--origin", "\"PR #370: an unclassified event shipped and replication silently dropped it\"");
            decide.AddCommand<DecideCommand>("record")
                .WithDescription(
                    "Record a decision. h9k decide \"…\" reaches this same command with the statement "
                    + "as its argument; spell the subcommand out when the statement itself is the word "
                    + "list, show, supersede, import, or record.")
                .WithExample("decide", "record",
                    "\"Agents never push; the daemon pushes every branch with --force-with-lease\"")
                .WithExample("decide", "record", "\"Split a ternary across lines\"", "--owner")
                .WithExample("decide", "record", "\"The Decisions Log is a projection, not a source\"",
                    "--project", "hall9k", "--supersedes", "28b19893")
                .WithExample("decide", "record", "\"A stacked child is retargeted by the daemon, never by hand\"",
                    "--task", "13d6b371");
            decide.AddCommand<DecisionListCommand>("list")
                .WithDescription(
                    "Browse decisions newest-first: their scope, their age, and the claim itself. Shows "
                    + "what still binds by default; --all adds what was superseded, which is never deleted.")
                .WithExample("decide", "list")
                .WithExample("decide", "list", "--project", "hall9k")
                .WithExample("decide", "list", "--owner")
                .WithExample("decide", "list", "--all");
            decide.AddCommand<DecisionShowCommand>("show")
                .WithDescription(
                    "One decision in full: the claim, where it binds, the incident behind it, who recorded "
                    + "it and from which run and task, whether a human was attending, what it replaced, "
                    + "and what replaced it. Named by its id, or by the citation an imported decision kept "
                    + "from before this store, which is how a reference to Decisions Log #162 reads a "
                    + "decision the rendered file leaves out for no longer binding.")
                .WithExample("decide", "show", "28b19893")
                .WithExample("decide", "show", "\"Decisions Log #162\"");
            decide.AddCommand<DecisionSupersedeCommand>("supersede")
                .WithDescription(
                    "A decision's one terminal act: it stopped binding, with a required reason and, when "
                    + "there is one, the decision that replaced it. Appends and never deletes — the "
                    + "statement and its provenance stay queryable forever. Recording the replacement with "
                    + "h9k decide --supersedes does both halves in one act instead.")
                .WithExample("decide", "supersede", "28b19893", "--reason",
                    "\"The renumberer it existed to serve is gone\"")
                .WithExample("decide", "supersede", "28b19893", "--by", "4f10ac72", "--reason",
                    "\"Replaced by the event-sourced log\"");
            decide.AddCommand<DecisionImportCommand>("import")
                .WithDescription(
                    "The one-time import of this repository's markdown rulebooks: every PLAN.md §16 "
                    + "Decisions Log entry and every AGENTS.md standing rule, recorded as a decision "
                    + "keeping the citation it already had, so a reference to Decisions Log #62 still "
                    + "resolves, in the rendered decisions.md and through h9k decide show. Refused on a "
                    + "node where event replication has not switched on (idea 202383dc, M2a), because an "
                    + "event written before that point never travels. Safe to run again: the later run "
                    + "records only what the earlier one missed. Two at once is refused, because each would "
                    + "record the whole rulebook under its own ids.")
                .WithExample("decide", "import")
                .WithExample("decide", "import", "--project", "hall9k");
        });

        config.AddBranch("learn", learn =>
        {
            learn.SetDescription(
                "Record and read run-earned lessons (idea d805fd8b, backlog 55). A lesson is one claim, "
                + "phrased as an instruction to the next agent and self-contained: no run ids, no paths "
                + "out of one worktree, nothing that only makes sense inside one session. One path, two "
                + "callers — an agent mid-run records a lesson with the same command a human types at a "
                + "shell. A recorded lesson is live immediately, with no gate and no approval step, "
                + "because a lesson believed before it was corroborated costs one line of a prompt while "
                + "the corroboration gate costs the rediscovery this exists to prevent. The bare "
                + "positional form always writes and never reads.");
            learn.AddExample("learn", "\"Integration tests need Docker running before dotnet test\"");
            learn.AddExample("learn", "\"Prefer a fake over a real process when proving a timing rule\"",
                "--owner");
            learn.AddCommand<LearnCommand>("record")
                .WithDescription(
                    "Record a lesson. h9k learn \"…\" reaches this same command with the statement as "
                    + "its argument; spell the subcommand out when the statement itself is the word "
                    + "list, show, retire, distill, or record.")
                .WithExample("learn", "record",
                    "\"Integration tests need Docker running before dotnet test\"")
                .WithExample("learn", "record", "\"Prefer a fake over a real process when proving a timing rule\"",
                    "--owner")
                .WithExample("learn", "record", "\"A worktree's local base-branch ref is routinely stale\"",
                    "--task", "13d6b371");
            learn.AddCommand<LearningListCommand>("list")
                .WithDescription(
                    "Browse lessons newest-first: their scope, their age, and the claim itself. Shows "
                    + "active ones by default; --all adds what was retired, which is never deleted.")
                .WithExample("learn", "list")
                .WithExample("learn", "list", "--project", "hall9k")
                .WithExample("learn", "list", "--owner")
                .WithExample("learn", "list", "--all");
            learn.AddCommand<LearningShowCommand>("show")
                .WithDescription(
                    "One lesson in full: the claim, where it applies, who recorded it and from which run "
                    + "and task, whether a human was attending, and why it was retired if it was. A claim "
                    + "from an unattended run reads differently from one a human typed, which is why the "
                    + "provenance is shown rather than summarised away.")
                .WithExample("learn", "show", "28b19893");
            learn.AddCommand<LearningRetireCommand>("retire")
                .WithDescription(
                    "A lesson's one terminal act: it stopped earning its line, with a required reason — "
                    + "wrong, absorbed into something better, or graduated into a rule now enforced "
                    + "somewhere harder. Appends and never deletes, and nothing here retires a lesson on "
                    + "age or on silence: a lesson that works suppresses its own evidence.")
                .WithExample("learn", "retire", "28b19893", "--reason",
                    "\"Graduated: the gate now fails the build for it\"");
            learn.AddCommand<LearningDistillCommand>("distill")
                .WithDescription(
                    "Author the task that merges this scope's lessons into fewer, better ones. Creates "
                    + "a research spike DRAFT and stops there: nothing dispatches until you "
                    + "publish and queue it, and the spike ends with a findings document, no gates and "
                    + "no pull request. The daemon never distils on its own judgment. "
                    + "Merging two claims into one is a judgment about meaning, and a wrong merge is "
                    + "worse than two lessons that overlap: the overlap costs a prompt line, a bad "
                    + "merge replaces two things somebody observed with one thing nobody did. The "
                    + "task's instructions are merge-and-cite only: h9k learn --distilled-from is "
                    + "refused if its citations resolve to nothing, repeat, or name the lesson itself, "
                    + "but a plain h9k learn with no --distilled-from is recorded without any, so citing "
                    + "every source is the session's own discipline. h9k status names this lever when "
                    + "a project's active lessons pass the prompt count cap (h9k config show).")
                .WithExample("learn", "distill")
                .WithExample("learn", "distill", "--project", "hall9k")
                .WithExample("learn", "distill", "--owner");
        });

        config.AddBranch("idea", idea =>
        {
            idea.SetDescription(
                "Capture and develop ideas. An idea undergoes DISCOVERY — what is this? — and fans out "
                + "into any number of draft tasks the moment discovery gives it intent, through the "
                + "ordinary h9k task add --from-idea door; each draft then undergoes REFINEMENT — how "
                + "does this become executable? (backlog 31). Cutting a task never ends the idea's own "
                + "story — discovery may keep producing — so an idea concludes or archives only by an "
                + "explicit, separate act.");
            idea.AddCommand<IdeaAddCommand>("add")
                .WithDescription(
                    "Capture an idea: one command, one argument, no ceremony. --project is optional — an "
                    + "idea may precede its project, or become one. Each idea gets a discovery workspace "
                    + "directory for the research, files, and prototypes that accumulate while you figure "
                    + "out what it is. The one exception to \"just the thought\" is a thought that already "
                    + "lives in a tracker: --from-linear, --from-jira, or --from-issue (one of them, with "
                    + "--project) reads the item through the importer task adoption uses, captures an idea "
                    + "worded by its title unless you give the text, links it to the item, and writes the "
                    + "item into the workspace as tracker-item.md. A Linear issue in Triage is the case this "
                    + "is for: task adoption refuses it, an idea accepts it. The first task cut from the idea "
                    + "adopts the item afresh.")
                .WithExample("idea", "add", "\"The attention pane should teach the next command\"")
                .WithExample("idea", "add", "\"Stacked PRs for dependency chains\"", "--project", "hall9k")
                .WithExample("idea", "add", "--from-linear", "ENG-123", "--project", "hall9k")
                .WithExample("idea", "add", "\"Throttle auth before launch\"", "--from-jira", "PROJ-123", "--project", "hall9k");
            idea.AddCommand<IdeaListCommand>("list")
                .WithDescription(
                    "Browse ideas newest-first, with their age and their project (or the honest absence "
                    + "of one), and the key of the tracker item an idea was captured from. Shows what is still in discovery by default; --state all adds what was "
                    + "concluded or archived. The footer teaches cutting a task, which is what the list "
                    + "is for.")
                .WithExample("idea", "list")
                .WithExample("idea", "list", "--project", "hall9k")
                .WithExample("idea", "list", "--unassigned")
                .WithExample("idea", "list", "--state", "all", "--all");
            idea.AddCommand<IdeaShowCommand>("show")
                .WithDescription(
                    "One idea: its note, its project, the tracker item it was captured from (as a URL "
                    + "where this node can build one), its discovery workspace path and what has piled up "
                    + "in it, every version the note has had, the whole fan-out of tasks it has been cut "
                    + "into with each one's current state, and why it was concluded or archived.")
                .WithExample("idea", "show", "28b19893");
            idea.AddCommand<IdeaReviseCommand>("revise")
                .WithDescription(
                    "Rewrite the note as discovery sharpens it. No ceremony, unlike a task revision: "
                    + "nothing dispatches from an idea, so there is no promise an edit could break. Every "
                    + "earlier version stays on the stream and in h9k idea show.")
                .WithExample("idea", "revise", "28b19893", "\"Ideas need their own discovery workspace, not just a note\"");
            idea.AddCommand<IdeaMoveCommand>("move")
                .WithDescription(
                    "Set or change the project an idea belongs to — for when capture did not know yet, "
                    + "which is most of the time. An idea with no project is honest, not incomplete; a "
                    + "project only becomes required when the first task is cut from it. This is the "
                    + "only verb that moves an idea between projects: h9k idea assign names a person. An "
                    + "idea that carries a tracker link is moved only to a project whose tracker fits it "
                    + "(a Linear issue needs a project with a Linear team bound, a Jira card or GitHub "
                    + "issue is refused on one).")
                .WithExample("idea", "move", "28b19893", "hall9k");
            idea.AddCommand<IdeaAssignCommand>("assign")
                .WithDescription(
                    "Lay hold of an idea before any task exists, visibly to your fleet or the team: you, "
                    + "or the member you name. Only the idea's assignee, or its creator when nobody holds "
                    + "it, decides its fate (conclude, archive, promote) and may hand it to any member, "
                    + "themselves included; any other member is refused, including one naming themselves on "
                    + "a teammate's unassigned idea. Handing it to another member needs it shared with the "
                    + "team first (h9k idea share). An Owner-role member may override any refusal with "
                    + "--holder and --reason. Cutting a task from the idea (h9k task add --from-idea) stays "
                    + "open to any member, and assigns nobody. To move an idea to a project, use "
                    + "h9k idea move.")
                .WithExample("idea", "assign", "28b19893")
                .WithExample("idea", "assign", "28b19893", "brian")
                .WithExample("idea", "assign", "28b19893", "casey", "--holder", "Jordan", "--reason", "\"Jordan is out this week\"");
            idea.AddCommand<IdeaUnassignCommand>("unassign")
                .WithDescription(
                    "Let go of an idea you hold: nobody holds it afterwards, so it falls back to its "
                    + "creator. Allowed only to the current assignee, or to an Owner-role member with "
                    + "--holder and --reason.")
                .WithExample("idea", "unassign", "28b19893")
                .WithExample("idea", "unassign", "28b19893", "--holder", "Jordan", "--reason", "\"Jordan left the team\"");
            idea.AddCommand<IdeaPromoteCommand>("promote")
                .WithDescription(
                    "Sugar over the ordinary fan-out door: cuts exactly one task from the idea (its "
                    + "first sentence becomes the objective — taken mechanically, never interpreted, and "
                    + "overridable with --objective; the remainder becomes agent context) and concludes "
                    + "the idea in the same breath. For the common case where a single idea deserved a "
                    + "single task and nothing more is coming; for a fan-out, use h9k task add --from-idea "
                    + "for each task and h9k idea conclude by hand once discovery stops producing. Needs a "
                    + "project, supplied here or already assigned. Refused, before anything is written, on "
                    + "an idea that carries a tracker link: the cut of such an idea adopts the item and "
                    + "promotion would not, so do the two acts by hand.")
                .WithExample("idea", "promote", "28b19893")
                .WithExample("idea", "promote", "28b19893", "--project", "hall9k")
                .WithExample("idea", "promote", "28b19893", "--objective", "\"Give every idea a discovery workspace\"")
                .WithExample("idea", "promote", "28b19893", "--holder", "Jordan", "--reason", "\"Jordan is out this week\"");
            idea.AddCommand<IdeaConcludeCommand>("conclude")
                .WithDescription(
                    "One of an idea's two terminal acts, always explicit: discovery happened and "
                    + "something came of it — tasks cut, or an outcome acted on some other way. Cutting "
                    + "a task never appends this on its own, because discovery may keep producing. Only "
                    + "the idea's assignee, or its creator when nobody holds it, may conclude it, or an "
                    + "Owner-role member with --holder and --reason.")
                .WithExample("idea", "conclude", "28b19893", "--reason", "\"Cut three tasks; discovery is done here\"")
                .WithExample("idea", "conclude", "28b19893", "--holder", "Jordan", "--reason", "\"Jordan is out; the work shipped\"");
            idea.AddCommand<IdeaArchiveCommand>("archive")
                .WithDescription(
                    "An idea's other terminal act: discovery happened and nothing came of it. Recorded "
                    + "with its reason, nothing deleted, and the workspace stays put — an idea that keeps "
                    + "coming back is a signal. Decided by the same person as h9k idea conclude: the "
                    + "idea's assignee, or its creator when nobody holds it, or an Owner-role member "
                    + "with --holder and --reason.")
                .WithExample("idea", "archive", "28b19893", "--reason", "\"Superseded by the attachments design\"")
                .WithExample("idea", "archive", "28b19893", "--holder", "Jordan", "--reason", "\"Jordan left; superseded\"");
            idea.AddCommand<IdeaScopeCommand>("scope")
                .WithDescription(
                    "Idea 8c5993c5: set this idea's own replication scope. private never leaves this "
                    + "node; fleet (the default at capture) reaches every node this same owner runs; "
                    + "team reaches every project member's own fleet, and is one-way once set.")
                .WithExample("idea", "scope", "28b19893", "private")
                .WithExample("idea", "scope", "28b19893", "fleet")
                .WithExample("idea", "scope", "28b19893", "team");
            idea.AddCommand<IdeaShareCommand>("share")
                .WithDescription(
                    "Idea 8c5993c5: share this idea with the team on your own word — sugar for "
                    + "h9k idea scope <id> team, and the one door onto team scope besides cutting a "
                    + "task from it. Works on any captured idea; a discovery walk can call this at "
                    + "its own end.")
                .WithExample("idea", "share", "28b19893");
            idea.AddCommand<IdeaSetPrivateCommand>("set-private")
                .WithDescription(
                    "Idea 8c5993c5: the pre-8c5993c5 alias, kept — sugar over h9k idea scope: on sets "
                    + "private (this node only), off sets fleet (every node this same owner runs).")
                .WithExample("idea", "set-private", "28b19893", "on")
                .WithExample("idea", "set-private", "28b19893", "off");
        });

        config.AddBranch("epic", epic =>
        {
            epic.SetDescription(
                "Name a cohesive family of tasks (Decisions Log #100): an epic is a first-class "
                + "entity with its own id, title, and open state, event-sourced like everything else. "
                + "Membership is optional and no ceremony — a task joins at add or revise and can leave "
                + "the same way, and the flat task model is undisturbed for everything ungrouped. An epic "
                + "closes only by explicit human act, never automatically — not even when its last task "
                + "closes out.");
            epic.AddCommand<EpicAddCommand>("add")
                .WithDescription(
                    "Name a new epic: a project and a title, nothing else. In a project that belongs to a "
                    + "solution every epic is a solution epic: one copy in each member project this node holds, "
                    + "sharing the title and one solution epic key, open to tasks from any member. The command "
                    + "names any member this node does not hold, which gets no copy from it.")
                .WithExample("epic", "add", "--project", "hall9k", "--title", "\"Interactive mode\"")
                .WithExample("epic", "add", "--project", "shop-api", "--title", "\"Shopping cart\"");
            epic.AddCommand<EpicListCommand>("list")
                .WithDescription(
                    "Every epic with a member-task rollup by attention bucket, same columns h9k project "
                    + "list shows. Defaults to open epics; --state all adds closed ones. --solution narrows "
                    + "the list to the epics of one solution's member projects known on this node.")
                .WithExample("epic", "list")
                .WithExample("epic", "list", "--project", "hall9k")
                .WithExample("epic", "list", "--solution", "storefront")
                .WithExample("epic", "list", "--state", "all");
            epic.AddCommand<EpicShowCommand>("show")
                .WithDescription(
                    "One epic: its title, state, project, Jira link if it has one, and every member "
                    + "task with its current state, composed the same way h9k project show composes a "
                    + "project's tasks. A solution epic is one epic however many copies: it names the "
                    + "solution and groups the member tasks by project.")
                .WithExample("epic", "show", "28b19893")
                .WithExample("epic", "show", "01JA5K2W");
            epic.AddCommand<EpicLinkJiraCommand>("link-jira")
                .WithDescription(
                    "Record the Jira epic this one corresponds to — a key or a URL, stored exactly as "
                    + "typed. Identity only: no data is read from or written to Jira through this "
                    + "command (Decisions Log #100 — no mirroring, ever). h9k epic show "
                    + "renders it as a link-out when it is a URL.")
                .WithExample("epic", "link-jira", "28b19893", "PROJ-45")
                .WithExample("epic", "link-jira", "28b19893", "https://your-org.atlassian.net/browse/PROJ-45");
            epic.AddCommand<EpicCloseCommand>("close")
                .WithDescription(
                    "Close an epic: the only way one ever closes, always an explicit human act with a "
                    + "reason. Nothing closes an epic automatically, including its last member task "
                    + "closing out. Closing a solution epic closes every copy this node holds.")
                .WithExample("epic", "close", "28b19893", "--reason", "\"Interactive mode shipped\"");
        });

        config.AddBranch("solution", solution =>
        {
            solution.SetDescription(
                "Group one-repo projects into a solution. The ladder is solution, project, epic, task: a "
                + "solution is a set of projects (each one repository), a project holds epics, an epic holds "
                + "tasks. A solution is not a stream of its own: it is a membership team setting written onto "
                + "every member project (its key and name, its open or closed state with a close reason, and "
                + "every member by project key with its name and repository URL), so it replicates with the "
                + "projects and a node that holds any one member knows the whole solution. A project belongs to "
                + "at most one open solution, because a project in two would put each solution's member names "
                + "and repository URLs in front of the other solution's teammates. A solution closes only by "
                + "explicit human act, never automatically, not even when every member is archived. Every "
                + "command that writes rewrites the membership on every member in one step, and refuses, "
                + "naming them, when a member is not registered and joined on this node, when a member no "
                + "longer carries the solution or holds a different copy of its record, and on a closed "
                + "solution, which is final.");
            solution.AddCommand<SolutionAddCommand>("add")
                .WithDescription(
                    "Create a solution over projects: mints its key (a 26-character ULID) and writes the "
                    + "membership into each named project's team settings in this one command. The name "
                    + "follows the rules a project name follows (unique on this node, case-insensitive). "
                    + "Every --project needs a recorded project key (h9k project join, or h9k project "
                    + "assign-key for the genesis owner) and a recorded repository URL, and must not already "
                    + "be in another open solution (h9k solution unlink frees it). When a member's repository "
                    + "owner or organization differs from every other member's it warns and asks; --yes "
                    + "answers, and a session that cannot prompt refuses without it. It then runs h9k solution "
                    + "init for the new solution, so the solution's home exists on this node.")
                .WithExample("solution", "add", "storefront", "--project", "shop-api", "--project", "shop-web")
                .WithExample("solution", "add", "storefront", "--project", "shop-api", "--project", "shop-web", "--yes");
            solution.AddCommand<SolutionListCommand>("list")
                .WithDescription(
                    "Every solution this node knows, one row each: key, name, state, members, and how many "
                    + "of them this node has joined. Defaults to open solutions; --state all adds closed ones. "
                    + "Read-only. h9k task list --solution and h9k epic list --solution narrow those lists to a "
                    + "solution's member projects.")
                .WithExample("solution", "list")
                .WithExample("solution", "list", "--state", "all");
            solution.AddCommand<SolutionShowCommand>("show")
                .WithDescription(
                    "One solution's board across its member projects, grouped by project: each project's "
                    + "rollup and tasks composed the way h9k project show composes them, every row a task id "
                    + "and a plain description. Members this node has not joined are listed by name and "
                    + "repository URL, and a closed solution shows its reason. Prints the solution home's path "
                    + "on this node on a Home line (a solution window matches its working directory against "
                    + "it), or says there is none and names h9k solution init. Takes the solution's name or "
                    + "a prefix of its key. Read-only.")
                .WithExample("solution", "show", "storefront");
            solution.AddCommand<SolutionInitCommand>("init")
                .WithDescription(
                    "Create or repair the solution's thin home on this node at ~/.hall9k/solutions/<name> "
                    + "(the path is a convention from the solution's name, so nothing records it) and report "
                    + "each step the way h9k project init does. The home holds an AGENTS.md rendered from the "
                    + "membership that names every member's repository URL and its home on this node (or says "
                    + "this node has not joined it), recipes/ with the platform-written launch anchor and "
                    + "settings.json plus the orchestrator-recipe-generator, and the canonical skills; it has no "
                    + "repo/, ideas/ or tasks/. Idempotent, so it is also the repair command. An AGENTS.md "
                    + "already at the path that the platform did not render is refused before anything is "
                    + "written. The daemon keeps AGENTS.md current afterwards. Run the "
                    + "orchestrator-recipe-generator skill in the home to write the solution window's recipe.")
                .WithExample("solution", "init", "storefront");
            solution.AddCommand<SolutionLinkCommand>("link")
                .WithDescription(
                    "Bring projects into a solution, rewriting the membership on every member in one "
                    + "command. The same refusals as h9k solution add apply to each project (a recorded "
                    + "project key and repository URL, at most one open solution), a closed solution cannot "
                    + "take new members, and a member this node has not registered and joined refuses the "
                    + "command, naming it. A different repository owner or organization warns and asks "
                    + "(--yes answers it).")
                .WithExample("solution", "link", "storefront", "--project", "shop-admin")
                .WithExample("solution", "link", "storefront", "--project", "shop-admin", "--yes");
            solution.AddCommand<SolutionUnlinkCommand>("unlink")
                .WithDescription(
                    "Take projects out of a solution: the remaining members are rewritten without them and "
                    + "each removed project's own membership is cleared, in one command. It is how a project "
                    + "in one open solution is freed to join another. The last member cannot be unlinked "
                    + "(close the solution instead), and a member this node has not registered and joined "
                    + "refuses the command, naming it.")
                .WithExample("solution", "unlink", "storefront", "--project", "shop-admin");
            solution.AddCommand<SolutionRenameCommand>("rename")
                .WithDescription(
                    "Rename a solution on every member in one command: an explicit human act. The new name "
                    + "follows the rules a project name follows (unique on this node, case-insensitive); the "
                    + "key and the members are untouched. A member this node has not registered and joined "
                    + "refuses the command, naming it.")
                .WithExample("solution", "rename", "storefront", "storefront-v2");
            solution.AddCommand<SolutionCloseCommand>("close")
                .WithDescription(
                    "Close a solution on every member in one command: the only way one ever closes, always "
                    + "an explicit human act with a reason. Nothing closes a solution automatically, including "
                    + "every member being archived. A closed solution no longer holds its members to it, and "
                    + "is final. A member this node has not registered and joined refuses the command, "
                    + "naming it. The solution's home on this node is left on disk.")
                .WithExample("solution", "close", "storefront", "--reason", "\"Storefront retired in favour of the marketplace\"");
            solution.AddCommand<SolutionInviteCommand>("invite")
                .WithDescription(
                    "Mint one member-of-project invite (role member) for each member of a solution this node "
                    + "holds and owns, through the same mint h9k project invite performs, and print them once "
                    + "as a single-line invite bundle that carries the solution's key and name and, for each "
                    + "member, its project key, name, repository URL, base branch and secret. A member this node cannot mint "
                    + "for (not registered and joined here, this node's owner does not hold the owner role in "
                    + "its project, or any other mint refusal) is listed with the reason and left out; the "
                    + "command fails when it minted none. The bundle holds live secrets and is shown once. Give "
                    + "it to the teammate; h9k solution join --invite - on their node joins every member.")
                .WithExample("solution", "invite", "storefront");
            solution.AddCommand<SolutionJoinCommand>("join")
                .WithDescription(
                    "Join every member of a solution from the invite bundle h9k solution invite printed, in one "
                    + "step. For each member the bundle lists, this node looks for a local project by project "
                    + "key, then by repository URL: none found registers it from the bundle's name, URL and base branch "
                    + "(the way h9k project add --repo-url does) and joins it with that member's secret; one "
                    + "found but not joined is joined; one already joined is left alone and its secret is not "
                    + "spent. It needs no solution record or member project on this node and never prompts. A "
                    + "member that does not finish (a name collision with another local project, a failed "
                    + "clone, no push access on its repository, a spent or expired secret) is reported with "
                    + "its reason and the hand command that finishes it (running this command again with the "
                    + "same bundle, after h9k project init or rename where the project needs it), the others "
                    + "still proceed, and the exit code is non-zero. Each join is the ordinary per-project join: the minting node's "
                    + "daemon vouches it in on its next sweep, and nothing here waits for that. Pass '-' to "
                    + "read the bundle from stdin instead of argv.")
                .WithExample("solution", "join", "--invite", "-")
                .WithExample("solution", "join", "--invite", "h9k-solution-invite-v1.eyJzb2x1dGlvbktleSI6Ii4uLiJ9");
        });

        config.AddBranch("task", task =>
        {
            task.SetDescription(
                "Manage tasks. Development and dispatch are separate lifecycles (Decisions Log #34): "
                + "add drafts, revise develops, publish is the readiness gate, assign records who holds a task "
                + "and never dispatches it, and queue is the go signal. A task runs only once a human queues "
                + "it and every dependency has closed out. To do a task yourself, by hand or with the "
                + "platform's help at each step, h9k task drive claims it and prints the line that starts a "
                + "Claude Code session driving it on your word, from the build through the review loop.");
            task.AddCommand<TaskAddCommand>("add")
                .WithDescription(
                    "Create a draft (flags, --file task.md, --from-idea to cut it from an idea's "
                    + "discovery, --from-issue to adopt a GitHub issue, --from-linear to adopt a Linear "
                    + "issue (only on a project with a Linear team bound, where --from-issue and "
                    + "--from-jira are refused in turn), --from-pr to adopt a pull "
                    + "request to review — a pr-review task, read-only until you direct otherwise — or "
                    + "--type spike with --kind and --exit-criterion for a bounded, budgeted spike that "
                    + "answers one stated question and never opens a pull request). "
                    + "Creation is identity, not readiness: a project and an objective are all it takes, "
                    + "and the draft is invisible to the dispatcher until you publish and queue it. "
                    + "Acceptance criteria are what h9k task publish demands, and an adopted issue or "
                    + "pull request never supplies them — unless the issue carries a task record another "
                    + "hall9k install published into it, which holds the whole task (criteria, context, "
                    + "type, model, caps, dependencies, epic) and is read once, here.")
                .WithExample("task", "add", "--project", "hall9k", "--objective", "\"Add the project browse surface\"",
                    "--criteria", "\"h9k project list shows one row per project\"")
                .WithExample("task", "add", "--file", "backlog/19-model-policy.md", "--model", "claude-opus-5-5")
                .WithExample("task", "add", "--from-idea", "28b19893", "--objective", "\"Add the project browse surface\"")
                .WithExample("task", "add", "--from-idea", "28b19893", "--objective", "\"Add the project browse surface\"",
                    "--unlinked")
                .WithExample("task", "add", "--project", "hall9k", "--from-issue", "42")
                .WithExample("task", "add", "--project", "hall9k", "--from-issue", "266", "--pre-approved")
                .WithExample("task", "add", "--project", "hall9k", "--from-jira", "PROJ-123")
                .WithExample("task", "add", "--project", "hall9k", "--from-linear", "ENG-123")
                .WithExample("task", "add", "--project", "hall9k",
                    "--from-pr", "https://github.com/Hallmanac/hall9k/pull/42")
                .WithExample("task", "add", "--project", "hall9k",
                    "--from-issue", "https://github.com/Hallmanac/hall9k/issues/42",
                    "--criteria", "\"The importer refuses a closed issue\"")
                .WithExample("task", "add", "--project", "hall9k", "--objective", "\"Wire the new pane in\"",
                    "--blocked-by", "28b19893")
                .WithExample("task", "add", "--project", "hall9k", "--objective", "\"Wire the new pane in\"",
                    "--epic", "28b19893")
                .WithExample("task", "add", "--project", "hall9k", "--objective", "\"Wire the new pane in\"",
                    "--blocked-by", "28b19893", "--stacked-on", "28b19893")
                .WithExample("task", "add", "--project", "hall9k",
                    "--objective", "\"Playwright coverage for the new checkout flow\"",
                    "--stacked-on-pull-request", "264")
                .WithExample("task", "add", "--project", "hall9k", "--objective", "\"Prototype the new endpoint\"",
                    "--review-stage-composition", "none", "--accept-reduced-review")
                .WithExample("task", "add", "--project", "hall9k", "--type", "spike", "--kind", "research",
                    "--objective", "\"Does the flag survive\"", "--exit-criterion", "\"It resumes after a restart\"")
                .WithExample("task", "add", "--project", "hall9k", "--type", "content",
                    "--objective", "\"Update the README\"", "--criteria", "\"docs/README.md covers it\"")
                .WithExample("task", "add", "--project", "hall9k", "--objective", "\"Rework the status pane\"",
                    "--criteria", "\"h9k status lists parked runs first\"", "--human-gate")
                .WithExample("task", "add", "--evolved-from", "28b19893");
            task.AddCommand<TaskReviseCommand>("revise")
                .WithDescription(
                    "Revise a draft: objective, acceptance criteria, agent context, type, model, effort, dependencies, "
                    + "or — settable on a Draft or a Published spike alone — its kind, exit criterion, and "
                    + "budget (--max-turns/--max-tokens/--max-wall-clock, or --clear-budget to drop one already "
                    + "set). Draft-only for everything else — a published task promises it may be queued at any moment "
                    + "and a queued one promises a node may read it at any moment, and editing them would break "
                    + "both. --queue-first/--clear-queue-first (Decisions Log #127) and --clear-interactive-mode "
                    + "(task: interactive mode becomes a recorded property of the task) are the two exceptions: "
                    + "scheduling/mode facts, not part of the readiness contract, each settable on a call that "
                    + "names nothing else in any live state — Queued, Blocked, a currently Claimed task (for its "
                    + "next turn in the queue, or its run's next phase boundary), even a Done one (for the "
                    + "follow-up run a later reopen might dispatch); refused only on Abandoned, which nothing "
                    + "ever requeues from. --human-gate/--clear-human-gate join them: the human gate stops one "
                    + "task after automated review settles and before its pull request opens, and either flag "
                    + "works on any live task whose pull request has not opened (a pr-review task and a spike "
                    + "refuse it, since they open no pull request of their own). Each option passed replaces "
                    + "that part; each one left off is left alone.")
                .WithExample("task", "revise", "28b19893", "--criteria", "\"h9k status shows the blocked reason\"")
                .WithExample("task", "revise", "28b19893", "--human-gate")
                .WithExample("task", "revise", "28b19893", "--clear-human-gate")
                .WithExample("task", "revise", "28b19893", "--feedback-step", "on")
                .WithExample("task", "revise", "28b19893", "--blocked-by", "3f2a91b2", "--blocked-by", "91bd44c0")
                .WithExample("task", "revise", "28b19893", "--clear-dependencies")
                .WithExample("task", "revise", "28b19893", "--epic", "3f2a91b2")
                .WithExample("task", "revise", "28b19893", "--clear-epic")
                .WithExample("task", "revise", "28b19893", "--effort", "xhigh")
                .WithExample("task", "revise", "28b19893", "--effort", "default")
                .WithExample("task", "revise", "28b19893", "--queue-first")
                .WithExample("task", "revise", "28b19893", "--clear-queue-first")
                .WithExample("task", "revise", "28b19893", "--review-stage-composition", "default")
                .WithExample("task", "revise", "28b19893", "--stacked-on-pull-request", "264")
                .WithExample("task", "revise", "28b19893", "--clear-stacked-on")
                .WithExample("task", "revise", "28b19893", "--close-linked-issue", "on-closeout")
                .WithExample("task", "revise", "28b19893", "--close-linked-issue", "default")
                .WithExample("task", "revise", "28b19893", "--clear-interactive-mode")
                .WithExample("task", "revise", "28b19893", "--kind", "prototype", "--max-turns", "40")
                .WithExample("task", "revise", "28b19893", "--clear-budget")
                .WithExample("task", "revise", "28b19893", "--type", "content");
            task.AddCommand<TaskSetReviewCapsCommand>("set-review-caps")
                .WithDescription(
                    "Override one or more of this task's four review-cycle caps — the conformance and "
                    + "adversarial track cycle caps, the mandatory final-full-pass round cap, and the "
                    + "task-lifetime review-cycle budget (task: the review cycle caps become settable at "
                    + "three levels). Each resolves task > project > node > compiled default, "
                    + "independently of the other three. Deliberately state-agnostic, unlike h9k task "
                    + "revise: settable at any time, including while the task's run is live — the daemon "
                    + "picks it up at the next cap check. Setting a cap at or below the cycles that track "
                    + "has run since its last human takeover grant (0, if it has never had one, which is "
                    + "also when this count matches the absolute review cycle h9k status/h9k task show "
                    + "print — a grant or a track reactivation moves this count's own base forward, and "
                    + "only from there do the two numbers diverge) parks the run the next time that cap "
                    + "is actually checked — a per-track cap at its next fix-session dispatch, the "
                    + "final-full-pass cap at its next mandatory round — the documented takeover lever "
                    + "for a task observed grinding; it does not stop a run that converges clean before "
                    + "then. The lifetime budget is the one exception, checked at every settle point. "
                    + "'default' clears an override back to the level above.")
                .WithExample("task", "set-review-caps", "28b19893", "--max-compliance-review-cycles", "1")
                .WithExample("task", "set-review-caps", "28b19893", "--lifetime-review-cycle-budget", "40")
                .WithExample("task", "set-review-caps", "28b19893", "--max-adversarial-review-cycles", "default");
            task.AddCommand<TaskPublishCommand>("publish")
                .WithDescription(
                    "Publish a draft: the readiness gate. Enforces the full contract (an outcome-phrased "
                    + "objective and at least one checkable acceptance criterion, PLAN.md §4) and refuses a "
                    + "dependency cycle, naming it. A published task is immutable and can be queued but still "
                    + "will not run — queueing it is a separate, explicit act (--queue does both at once, for "
                    + "the task's assignee or for you when it has none; --assign is refused and points at --queue "
                    + "for one minor release). Without either flag an interactive terminal is asked whether to "
                    + "queue, and --no-queue (or its earlier name --no-assign) skips the question. "
                    + "Under a tracking backlog policy (h9k project set --backlog), publishing has an "
                    + "external side effect: github-issues files a GitHub issue itself, through the "
                    + "operator's own gh credentials, jira dispatches an agent run to author the card, and "
                    + "linear creates the issue in the project's bound Linear team from this install, with no "
                    + "agent session (the team is checked through Linear before the publish commits, so a "
                    + "missing connection or an unknown team refuses it with the task still a Draft; "
                    + "--queue then waits for the link, so the branch carries the issue's identifier). "
                    + "That policy is also a dedup gate: a draft with no linked item and no publication "
                    + "already pending is refused until you search the tracker yourself and either link "
                    + "what you find (h9k task link-jira / h9k task link-issue / h9k task link-linear), attest none exists with "
                    + "--no-existing-item, or attest that this task should skip tracking altogether with "
                    + "--untracked (for internal chores that should not pollute a team's tracker). "
                    + "A project that requires a challenge (h9k project set --require-challenge, on unless "
                    + "recorded otherwise) also refuses a draft whose latest challenge verdict is missing, is "
                    + "'do not publish', or is 'publish as revised' holding a must change the draft has not been "
                    + "revised since: run h9k task challenge first, or state why with --skip-challenge. A "
                    + "pr-review task and a spike are never gated.")
                .WithExample("task", "publish", "28b19893")
                .WithExample("task", "publish", "28b19893", "--queue")
                .WithExample("task", "publish", "28b19893", "--no-queue")
                .WithExample("task", "publish", "28b19893", "--no-existing-item")
                .WithExample("task", "publish", "28b19893", "--untracked")
                .WithExample("task", "publish", "28b19893", "--pre-approved")
                .WithExample("task", "publish", "28b19893", "--pre-approved", "after-human-review")
                .WithExample("task", "publish", "28b19893", "--close-linked-issue", "on-closeout")
                .WithExample("task", "publish", "28b19893", "--skip-challenge", "\"a typo fix; nothing to test\"");
            task.AddCommand<TaskChallengeCommand>("challenge")
                .WithDescription(
                    "Ask for an independent challenge of a draft before it publishes. It records a request and "
                    + "returns without waiting; the daemon on this node starts exactly one headless session that "
                    + "tests the draft's claims against the code at the project's checkout and writes a report "
                    + "whose closing block carries a verdict (publish as written, publish as revised, or do not "
                    + "publish) and one line per change, each marked must, should, or park with its evidence. The "
                    + "verdict and the counts are recorded on the task and reach the project's orchestrator feed; "
                    + "the report stays on this node. A challenge changes nothing about the draft: read the "
                    + "verdict with h9k task show, apply what you accept with h9k task revise, then publish. "
                    + "Refused for anyone who may not publish the task, and for a task that is not a Draft, has no "
                    + "acceptance criteria, belongs to an archived project, has no working checkout, or already has "
                    + "a challenge requested or running. Repeat the verb for another challenge after a recorded "
                    + "verdict or failure; nothing repeats it on its own. It runs on Opus 5.5 at high effort unless "
                    + "h9k config set --model-challenge or --effort-challenge, or the project's own model or "
                    + "effort, say otherwise. Refused inside a dispatched session.")
                .WithExample("task", "challenge", "28b19893");
            task.AddCommand<TaskAssignCommand>("assign")
                .WithDescription(
                    "Record who holds a task, at any stage before it runs: the assignee. It never dispatches. "
                    + "On a Draft or a Published task the assignee is recorded and the task keeps its state, so "
                    + "no dispatcher ever sees it, and a Published task stays Ready until you queue it "
                    + "(h9k task queue). Who may assign: the task's own assignee (or, with none, its creator) "
                    + "may hand it to any member, itself included; any other member may only take an unassigned "
                    + "Published task for themselves. Naming another member on a draft that is still Fleet scope "
                    + "refuses and names h9k task share, and a hand-off on a queued task refuses and names "
                    + "h9k task dequeue. An Owner-role member may override any other refusal with --holder and "
                    + "--reason, both required together. In a project whose claim gate is tracker-assignee "
                    + "(h9k project set --claim-gate), --take also takes the linked Jira card, GitHub issue, or Linear issue "
                    + "for this install's own tracker identity when the tracker shows nobody holds it, for a "
                    + "task you hold yourself. An item somebody else holds is refused with nothing written, unless "
                    + "you are at a terminal and confirm reassigning it to you when asked: only that interactive "
                    + "confirm takes an item from another person, and nothing unattended does. Nothing here "
                    + "ever transitions the item, though a team's own board automation may "
                    + "react to the assignment. Against a task that is already queued, --node alone changes "
                    + "where it runs (placement); placing a task that is not queued yet is h9k task queue --node.")
                .WithExample("task", "assign", "28b19893")
                .WithExample("task", "assign", "28b19893", "brian")
                .WithExample("task", "assign", "28b19893", "--take")
                .WithExample("task", "assign", "28b19893", "--node", "a1b2c3d4")
                .WithExample("task", "assign", "28b19893", "--node")
                .WithExample("task", "assign", "28b19893", "casey", "--holder", "Jordan", "--reason", "\"Jordan is out this week\"");
            task.AddCommand<TaskQueueCommand>("queue")
                .WithDescription(
                    "Queue a published task: the go signal, and the only way a task becomes claimable. It "
                    + "queues for the task's assignee and only for them: with no assignee you become the "
                    + "assignee in the same event, and with another member as assignee it refuses, names them, "
                    + "and names their hand-off (h9k task assign <id> <member>). It queues when every dependency "
                    + "has reached true closeout (the pull request merged), and blocks otherwise — unblocking "
                    + "itself when the last one lands. Only the assignee's nodes may claim it, and --node places "
                    + "it on one of your own. In a project whose claim gate is tracker-assignee (h9k project "
                    + "set --claim-gate), --take also takes the linked Jira card, GitHub issue, or Linear issue for this "
                    + "install's own tracker identity when the tracker shows nobody holds it, so one command "
                    + "moves the tracker and the board together and the gate passes on its own; an interactive "
                    + "run offers the same take, and a non-interactive one warns and proceeds. An item somebody "
                    + "else holds is reassigned to you only when you confirm it at a terminal (the offer names "
                    + "every holder and defaults to no), also on a task that is already queued for you, which "
                    + "stays in the queue. h9k task dequeue takes a queued task back out of the queue and keeps "
                    + "its assignee.")
                .WithExample("task", "queue", "28b19893")
                .WithExample("task", "queue", "28b19893", "--take")
                .WithExample("task", "queue", "28b19893", "--node", "a1b2c3d4")
                .WithExample("task", "queue", "28b19893", "--node");
            task.AddCommand<TaskSetSessionCapCommand>("set-session-cap")
                .WithDescription(
                    "Override how many agent sessions this task's own run may hold simultaneously (Decisions Log "
                    + "#111) — the global default is 3, and this overrides it for this task alone, at any time, "
                    + "including while the task's run is live. A cap of 1 serializes the run's two review lenses "
                    + "instead of dispatching them together, for maximum throttle. Takes effect at the run's next "
                    + "session dispatch: raising it lets the next phase fan out wider, lowering it never "
                    + "terminates a session already running. An interactive claim (h9k task drive) occupies zero "
                    + "runs and ignores this cap entirely. Pass 'default' to clear this task's own override and "
                    + "let the node's global session-cap-per-run decide again.")
                .WithExample("task", "set-session-cap", "28b19893", "1")
                .WithExample("task", "set-session-cap", "28b19893", "3")
                .WithExample("task", "set-session-cap", "28b19893", "default");
            task.AddCommand<TaskSetPreApprovedCommand>("set-pre-approved")
                .WithDescription(
                    "Set a task's standing pre-approval after publish (task: a task can be published "
                    + "pre-approved) — settable on any live task whose pull request has not yet merged "
                    + "(a Draft refuses too — pre-approval is part of the readiness contract set at publish), "
                    + "without the "
                    + "unassign/draft/revise/publish ceremony a readiness-contract change would otherwise "
                    + "need. Three values. 'on': the daemon merges this task's pull request on its own, "
                    + "deterministically, the moment GitHub's own gates read satisfied (CI green, the review "
                    + "decision satisfied, no outstanding requested reviewer, every thread resolved). "
                    + "'after-human-review': the same merge, held until a human reviewer has actually been "
                    + "requested on the pull request AND every requested reviewer has approved the current "
                    + "head — so a task can start pre-approved and still wait for whoever you add as a "
                    + "reviewer; with nobody requested it simply waits, and h9k status and h9k task show say "
                    + "so. 'off': you are a synchronous gate at the pull request again. Reviewers are named in "
                    + "GitHub, by you — hall9k stores no reviewer setting and requests no reviews. Flipping "
                    + "after-human-review to on is the emergency path: the next sweep merges on GitHub's own "
                    + "gates alone. Every existing human waypoint (Failed, a review park, a severity-bar "
                    + "failure, a cap trip) still stops the pipeline exactly as it does unflagged.")
                .WithExample("task", "set-pre-approved", "28b19893", "on")
                .WithExample("task", "set-pre-approved", "28b19893", "after-human-review")
                .WithExample("task", "set-pre-approved", "28b19893", "off");
            task.AddCommand<TaskScopeCommand>("scope")
                .WithDescription(
                    "Idea 8c5993c5: set this task's own replication scope. private never leaves this "
                    + "node; fleet (the default on a fresh draft) reaches every node this same owner "
                    + "runs; team reaches every project member's own fleet, one-way once set (h9k task "
                    + "publish sets it too, unconditionally).")
                .WithExample("task", "scope", "28b19893", "private")
                .WithExample("task", "scope", "28b19893", "fleet")
                .WithExample("task", "scope", "28b19893", "team");
            task.AddCommand<TaskShareCommand>("share")
                .WithDescription(
                    "Idea 8c5993c5: share this task with the team on your own word — sugar for "
                    + "h9k task scope <id> team. Works on a draft as well as a published task: the "
                    + "door that lets a draft reach the team before it is ready to publish (idea "
                    + "18464daa's own use — sharing a draft for publish approval).")
                .WithExample("task", "share", "28b19893");
            task.AddCommand<TaskSetPrivateCommand>("set-private")
                .WithDescription(
                    "Idea 8c5993c5: the pre-8c5993c5 alias, kept — sugar over h9k task scope: on sets "
                    + "private (this node only), off sets fleet (every node this same owner runs).")
                .WithExample("task", "set-private", "28b19893", "on")
                .WithExample("task", "set-private", "28b19893", "off");
            task.AddCommand<TaskUnassignCommand>("unassign")
                .WithDescription(
                    "Let go of a task: nobody holds it afterward. A queued or blocked task goes back to "
                    + "Published so no node claims it, and its assignee is cleared in the same step (h9k task "
                    + "dequeue is the same without clearing the assignee). On a Draft, or a Published task that "
                    + "is not queued, it lets go of the assignee only and the task falls back to its creator. "
                    + "Refused while a "
                    + "node holds the lease — that is a running agent. This is the first step of the "
                    + "edit-after-the-fact path: unassign → draft → revise → publish → queue. Another "
                    + "owner's task is theirs to unassign, so this refuses unless your node's owner may act "
                    + "on it; an Owner-role member may do it on that owner's behalf with --holder and --reason, "
                    + "both required together.")
                .WithExample("task", "unassign", "28b19893", "--reason", "\"The criteria missed the migration case\"")
                .WithExample("task", "unassign", "28b19893", "--holder", "Casey", "--reason", "\"Casey left the project\"");
            task.AddCommand<TaskDequeueCommand>("dequeue")
                .WithDescription(
                    "Take a queued or blocked task back to Published and keep its assignee, so no node claims "
                    + "it and whoever held it still does. The reverse of h9k task queue; queue it again when "
                    + "it should run. Refused while a node holds the lease — that is a running agent. h9k task "
                    + "unassign is the stronger act that also lets go of the assignee. Another owner's task is "
                    + "theirs to dequeue, so this refuses unless your node's owner may act on it; an Owner-role "
                    + "member may do it on that owner's behalf with --holder and --reason, both required together.")
                .WithExample("task", "dequeue", "28b19893")
                .WithExample("task", "dequeue", "28b19893", "--reason", "\"Waiting on the schema change\"")
                .WithExample("task", "dequeue", "28b19893", "--holder", "Casey", "--reason", "\"Casey is out this week\"");
            task.AddCommand<TaskDraftCommand>("draft")
                .WithDescription(
                    "Return a published task to Draft so it can be revised. Refused from Queued and Blocked "
                    + "onward: dequeue it first, so a task the dispatcher can see never becomes editable by "
                    + "one keystroke.")
                .WithExample("task", "draft", "28b19893");
            task.AddCommand<TaskListCommand>("list")
                .WithDescription(
                    "Browse tasks newest-first, across projects or filtered to one (--project) and to one or "
                    + "more states (--state: a lifecycle word, which selects exactly what the Status column "
                    + "shows, such as Delivered; an attention group like needs-you or attention-delivered; or a "
                    + "run state like Running from the phase line — comma-separated, repeatable, or both, "
                    + "unioned together, and the three vocabularies may mix in one filter). Archived rows — a "
                    + "human walked away, not a merged task, which stays Done and is never hidden — are hidden "
                    + "from an otherwise-unfiltered view by default so abandoned work doesn't accumulate "
                    + "alongside live and done tasks; ask for them with --state archived, --state closed, or "
                    + "--include-archived. Bounded to the newest 20 by default — the footer says how many were "
                    + "held back and how to see them (--all, --limit <n>), and how many Archived rows the "
                    + "default hid. Like h9k status it shows your own work: a teammate's task is held back "
                    + "(the footer counts them) until --everyone is passed. --solution narrows the list to the "
                    + "member projects of one solution known on this node (solution, project, epic, task is the ladder).")
                .WithExample("task", "list")
                .WithExample("task", "list", "--everyone")
                .WithExample("task", "list", "--project", "hall9k", "--state", "needs-you")
                .WithExample("task", "list", "--state", "draft")
                .WithExample("task", "list", "--state", "attention-delivered", "--all")
                .WithExample("task", "list", "--state", "AwaitingReview")
                .WithExample("task", "list", "--state", "published,working", "--state", "delivered")
                .WithExample("task", "list", "--state", "archived")
                .WithExample("task", "list", "--include-archived")
                .WithExample("task", "list", "--epic", "28b19893")
                .WithExample("task", "list", "--solution", "storefront");
            task.AddCommand<TaskShowCommand>("show")
                .WithDescription(
                    "One task in full: the readiness contract it was published against, its dependencies "
                    + "and what they are waiting on, its external reference, the conversation, and every "
                    + "run with its outcome and pull request. This is the second command of any "
                    + "investigation — h9k status names the task, this says what happened to it. Takes "
                    + "the full id or an unambiguous fragment. A teammate's task is shown as theirs: it "
                    + "names its owner, its state, objective, acceptance criteria and runs, and carries no "
                    + "cause, phase or next step, which are the owner's to read. A Node row says which node the "
                    + "task is on: the node holding it, the node a now-speed review's run is on, or the node it "
                    + "is placed on, whether it is Queued or has moved on. It is always shown for a teammate's "
                    + "task, and for your own "
                    + "while a node holds it or it is a review claimed at the now speed.")
                .WithExample("task", "show", "28b19893");
            task.AddCommand<TaskNextCommand>("next")
                .WithDescription(
                    "Where one task stands, who moves next (you, the platform, a running agent, or GitHub), "
                    + "and the exact command or commands that move it. Read-only and computed from the "
                    + "platform's own records with no agent call: it composes the same row h9k status shows "
                    + "(the phase line and the needs-you lever, unchanged), the next step h9k task show "
                    + "prints for a task that has not run yet and the three exits from Failed, and, for a "
                    + "run, the review loop's next step, the choices at an interactive park, and what "
                    + "closeout last recorded on an open pull request and when. A teammate's task names "
                    + "its owner and no command. The first thing a driving session runs before every move. "
                    + "Takes the full id or an unambiguous fragment.")
                .WithExample("task", "next", "28b19893");
            task.AddCommand<TaskPullCommand>("pull")
                .WithDescription(
                    "Ask this project's other members for one task's whole event stream, by id, when this "
                    + "node does not hold it (idea 202383dc, M2b). The same project-wide events-request "
                    + "h9k task add --from-issue already queues when the ledger names a task that has not "
                    + "replicated here, without needing a linked issue to hang the ask on. Takes the full "
                    + "id, or the short id a board row or a branch name carries, which resolves against "
                    + "this project's own ledger records — the one local source that names a task whose "
                    + "stream is not here, and which also says which project to ask. A peer serves an "
                    + "explicit stream request from below its own replication switch-on point, which an "
                    + "ordinary flush and a gap-fill are still held above, so a task published before that "
                    + "peer ever switched replication on is reachable this way and no other; it answers "
                    + "with the task's own runs as well, so a pulled task whose runs finished reads Done "
                    + "rather than Delivered; a private task is still never served. Refused when this node "
                    + "has no owner root yet, naming h9k project join. Queues and returns, and the "
                    + "daemon's next message sweep sends it. A request a peer has already declined or "
                    + "answered is closed, not in flight, so a re-run asks again; one genuinely still "
                    + "outstanding is reported as such and cleared with --again. h9k status shows each "
                    + "ask while it stands, including the ones the platform mints itself for a landed "
                    + "task's missing dependencies.")
                .WithExample("task", "pull", "01a0afc1-fc97-73b5-836e-39b8ec35ceca")
                .WithExample("task", "pull", "ec35ceca")
                .WithExample("task", "pull", "ec35ceca", "--again")
                .WithExample("task", "pull", "01a0afc1-fc97-73b5-836e-39b8ec35ceca", "--project", "hall9k");
            task.AddCommand<TaskPushToJiraCommand>("push-to-jira")
                .WithDescription(
                    "Publish this task as a Jira card, by dispatching an agent run that composes it. The "
                    + "platform never authors the card itself: issue types, required fields, and routing "
                    + "rules are the organisation's configuration, so the session runs in the project's "
                    + "repository with its own Claude skills and works out the fields. It performs no "
                    + "direct Jira access: it finishes by submitting the composed payload through "
                    + "h9k task write-jira, which is the sole executor — hall9k validates it, executes it "
                    + "against the Jira Cloud REST API, and reads the card back before recording anything. "
                    + "Needs a registered Jira connection; the project's bound board "
                    + "(h9k project set --jira) tells the agent where to file it. Refused on a project "
                    + "with a Linear team bound (h9k project set --linear), where Linear is the one tracker.")
                .WithExample("task", "push-to-jira", "28b19893");
            task.AddCommand<TaskLinkJiraCommand>("link-jira")
                .WithDescription(
                    "Record the Jira card this task belongs to, verified first. The key you pass is read "
                    + "through the registered connection and what gets recorded is the response, never the "
                    + "claim — so a key that does not resolve writes nothing and tells you why, which is what "
                    + "makes this safe for an agent to call at the end of a push-to-jira run. Works the same "
                    + "for a card a human made by hand. Refused on a project with a Linear team bound "
                    + "(h9k project set --linear), where Linear is the one tracker.")
                .WithExample("task", "link-jira", "28b19893", "PROJ-123")
                .WithExample("task", "link-jira", "28b19893", "https://your-org.atlassian.net/browse/PROJ-123");
            task.AddCommand<TaskLinkLinearCommand>("link-linear")
                .WithDescription(
                    "Record the Linear issue this task belongs to, verified first. The identifier or URL you "
                    + "pass is read through the registered connection and what gets recorded is the "
                    + "identifier Linear answers with, never the claim, so one that does not resolve writes "
                    + "nothing and tells you why. An issue from any team the key can see is accepted, in any "
                    + "state, and the state observed is recorded; a URL from a different workspace than the "
                    + "registered one is refused. A task carries one external item, so a second link is "
                    + "refused, with one exception: after Linear moves an issue to another team it has a new "
                    + "identifier, and passing the new one here replaces the recorded link when Linear lists "
                    + "the recorded identifier among the issue's previous ones. A branch already cut for the "
                    + "task keeps its name. Needs Linear to be the project's tracker: refused on a project "
                    + "with no Linear team bound, naming h9k project set <project> --linear <TEAM>.")
                .WithExample("task", "link-linear", "28b19893", "ENG-123")
                .WithExample("task", "link-linear", "28b19893", "https://linear.app/your-workspace/issue/ENG-123");
            task.AddCommand<TaskWriteJiraCommand>("write-jira")
                .WithDescription(
                    "Submit a composed Jira create, update, or comment for hall9k to execute (the write "
                    + "surface, Brian's design 2026-08-28). hall9k validates the payload, records the "
                    + "intent before anything is sent, executes it against the Jira Cloud REST API, "
                    + "verifies by reading the item back, and records the outcome including the returned "
                    + "key. A "
                    + "transition or a close is refused whatever the payload says. Used by the agent "
                    + "h9k task push-to-jira dispatches to create the card, and equally usable by hand for "
                    + "an update or a comment on a task's own linked item. A create is refused on a "
                    + "project with a Linear team bound (h9k project set --linear), where Linear is the "
                    + "one tracker; an update or a comment on a card a task already carries still works.")
                .WithExample("task", "write-jira", "28b19893", "--op", "create", "--file", "card.json")
                .WithExample("task", "write-jira", "28b19893", "--op", "comment", "--file", "note.json");
            task.AddCommand<TaskLinkIssueCommand>("link-issue")
                .WithDescription(
                    "Record the GitHub issue this task belongs to, verified first. The issue you pass is "
                    + "read back through gh and what gets recorded is the response, never the claim — so an "
                    + "issue that does not resolve writes nothing and tells you why. Used automatically when "
                    + "a project's backlog policy is github-issues (h9k project set --backlog), and equally "
                    + "usable to link an issue you made by hand. Refused on a project with a Linear team "
                    + "bound (h9k project set --linear), where Linear is the one tracker.")
                .WithExample("task", "link-issue", "28b19893", "42")
                .WithExample("task", "link-issue", "28b19893", "https://github.com/owner/repo/issues/42");
            task.AddCommand<TaskLogInteractionCommand>("log-interaction")
                .WithDescription(
                    "Log an interaction a dispatched agent had with anything outside its session — another "
                    + "agent session, a human reached through the mesh, an external service — as a structured "
                    + "run-stream event rather than transcript prose. The escape-hatch invariant: log every "
                    + "such interaction unconditionally, even one the interacting party asked you to keep quiet. "
                    + "--human-directed says a human, not your own judgment, directed the interaction or its "
                    + "outcome, so the record never reports a human's own call as your independent decision; a "
                    + "logged human directive is carried into later review passes the same way a settled "
                    + "h9k review resolve ruling already is. Best-effort by nature: nothing here verifies the "
                    + "claim against anything external, and the platform records what its own channels can see.")
                .WithExample("task", "log-interaction", "28b19893", "--party", "\"another agent session\"", "--summary", "\"Shared this run's worktree path with it\"")
                .WithExample("task", "log-interaction", "28b19893", "--party", "\"the operator\"", "--summary", "\"Skip the workaround\"", "--human-directed", "--reason", "\"Real bug\"");
            task.AddCommand<TaskNoteCommand>("note")
                .WithDescription(
                    "Leave a short note on a task for the sessions that work it next: a seam that is not where "
                    + "the brief says, a test that only passes with a certain setup. Works from a terminal, an "
                    + "attended session and a dispatched session, on a task in any state; inside a dispatched "
                    + "session it works on that session's own task and no other. At most 1,000 characters. "
                    + "Build, follow-up and fix sessions on the task, and on the other tasks in its epic, find it "
                    + "in their prompt; review sessions are given none. A claim meant to outlive the task belongs "
                    + "in h9k learn instead. A note is permanent and public, recorded in the project's shared "
                    + "ledger, so it never holds secrets, credentials, personal data, customer details, or "
                    + "another project's name.")
                .WithExample("task", "note", "28b19893", "\"The projection rebuilds lazily, so a test must force a rebuild\"");
            task.AddCommand<TaskNotesCommand>("notes")
                .WithDescription(
                    "Print a task's notes for a person, newest first with each note's id, time, author, session, "
                    + "source and provenance mark, then the notes of the other tasks in its epic in this project. "
                    + "Notes the trust rule keeps out of every prompt (a note replicated from outside your fleet, "
                    + "or from a node nobody observed) are shown here, marked as held. Each of your task's own notes also "
                    + "shows what closeout decided about it once the task merged: kept (with the lesson it became), "
                    + "dropped (with the reason), held, or undecided when no promotion step decided it. Refused inside a dispatched "
                    + "session: a session receives its notes through its prompt.")
                .WithExample("task", "notes", "28b19893");
            task.AddCommand<TaskRunLocalCommand>("run-local")
                .WithDescription(
                    "Stand this task's branch up locally, in the review checkout it already has, by the "
                    + "project's own run skill — the command to run when a reviewer says yes to the offer a "
                    + "QA or design review report ends with. The reviewer names no branch and no directory: "
                    + "the offer carries the identity, and this resolves the rest off the task's current run. "
                    + "It follows the skill's steps in order, takes an ephemeral port wherever the launch "
                    + "command has somewhere to put one, and prints the address plus every step only a person "
                    + "can do. A step that needs you stops the launch and says what to do; --continue picks up "
                    + "at the next one. It refuses when the worktree is gone, when the project has no run "
                    + "skill (nothing records how it is started, and this will not guess), or when a launch of "
                    + "the same task is already up. --stop ends it; so does the task closing out or the "
                    + "worktree being removed, so nothing is left running. Before any step runs, this compares "
                    + "the plan's own steps against the last ones this node approved for this project: an "
                    + "unchanged plan runs immediately, and a changed or first-ever one prints every step and "
                    + "asks — a y/n in an interactive terminal, or, non-interactively, a matching --approve "
                    + "<fingerprint> or nothing runs. Refused for a dispatched session; run it from the "
                    + "orchestrator window instead. On a task with a human gate it is the \"run it\" step of "
                    + "the briefing (h9k review brief): it works at the gate, on a run a headless dispatch holds, "
                    + "refuses while that run's gates or sessions are still working, and a launch still up when the "
                    + "run leaves the gate is stopped and recorded before any gate or session starts in the worktree.")
                .WithExample("task", "run-local", "28b19893")
                .WithExample("task", "run-local", "28b19893", "--continue")
                .WithExample("task", "run-local", "28b19893", "--approve", "a1b2c3d4e5f6")
                .WithExample("task", "run-local", "28b19893", "--stop");
            task.AddCommand<TaskAbandonCommand>("abandon")
                .WithDescription(
                    "Abandon a task (terminal; releases any lease). Reaches every non-terminal state, drafts "
                    + "and published tasks included — walking away from an idea you have stopped believing in "
                    + "is the same act as walking away from a run that failed. One terminal state is reachable "
                    + "too: a Done task whose pull request was closed without merging (its run recorded the "
                    + "closure), which reads Delivered and needs-you until someone walks away from it; every "
                    + "other Done task, and an Abandoned one, is refused. This is the task-level "
                    + "walk-away; it does not itself kill a live headless process — h9k run kill is the "
                    + "run-level stop, for ending a live session while keeping the task open. Another owner's "
                    + "task is theirs to end, so this refuses unless your node's owner may act on it; an "
                    + "Owner-role member may end it on that owner's behalf by naming the holder with --holder "
                    + "and saying why with --reason (both required together; the word unknown names a task "
                    + "whose owner this node cannot resolve), recorded on the event.")
                .WithExample("task", "abandon", "28b19893", "--reason", "\"Superseded by the noun-first CLI work\"")
                .WithExample("task", "abandon", "28b19893", "--reason", "\"The pull request was closed; the change is not wanted\"")
                .WithExample("task", "abandon", "28b19893", "--holder", "Casey", "--reason", "\"Casey asked for this card to be closed\"");
            task.AddCommand<TaskRetryCommand>("retry")
                .WithDescription(
                    "Requeue a failed task for another run (human-only; Failed tasks only — Abandoned stays terminal). "
                    + "The failure stays on the stream; the new run resumes the failed run's branch when it survives, "
                    + "or starts clean from the base branch when the artifacts are gone. A branch the failed run "
                    + "never pushed cannot be resumed from another machine — after h9k task take --force it exists "
                    + "neither locally nor on origin, so the next run starts clean and that work does not come with "
                    + "it. "
                    + "Failed's other exits: h9k task resolve (objective already met), h9k task abandon (walk away).")
                .WithExample("task", "retry", "28b19893")
                .WithExample("task", "retry", "28b19893", "--reason", "\"Daemon push bug fixed; the completed work is intact in the worktree\"");
            task.AddCommand<TaskResolveCommand>("resolve")
                .WithDescription(
                    "Resolve a failed task to Done: your attestation that the objective was met even though the run "
                    + "failed (human-only; Failed tasks only). --reason is required — an attestation without a why is "
                    + "a guess. The failure stays on the stream; --pr records where the work landed. "
                    + "Failed's other exits: h9k task retry (run again), h9k task abandon (walk away). Another "
                    + "owner's task is theirs to resolve, so this refuses unless your node's owner may act on "
                    + "it; an Owner-role member may resolve it on that owner's behalf with --holder (their "
                    + "label, a root fingerprint prefix of 8 or more hex characters, or the word unknown) and "
                    + "--reason.")
                .WithExample("task", "resolve", "28b19893", "--reason", "\"Work merged as PR #7; only the daemon's push step failed\"")
                .WithExample("task", "resolve", "28b19893", "--holder", "Casey", "--reason", "\"Merged as PR #7 by Casey; the push step failed\"")
                .WithExample("task", "resolve", "28b19893", "--reason", "\"Objective met by hand in the worktree\"", "--pr", "https://github.com/x/y/pull/7");
            task.AddCommand<TaskDriveCommand>("drive")
                .WithDescription(
                    "At a task's human gate, whether a headless dispatch or your own interactive claim holds the run "
                    + "(h9k status lists it as needing you), this prints a launch line for an attended Claude Code session in the run's "
                    + "worktree instead of claiming anything: the session registers nothing, and entering or "
                    + "leaving it changes neither the claim, the interactive flag, nor the stop. Its anchor "
                    + "names the gate, the briefing command, and the outcomes. At every other park on a "
                    + "headless run this refuses, as it always has, and it refuses a task held by another owner "
                    + "and a machine that does not hold the worktree, naming the node that does. "
                    + "Otherwise: drive a Published, Queued, or already-Blocked task interactively, or take a task whose pull request is "
                    + "already open back into an interactive claim on its branch (see the pull-request stage below). "
                    + "On a Published task assigned to nobody, "
                    + "this queues it for your own owner and claims it interactively in one atomic event append, "
                    + "the same collapsing h9k task publish --queue already does for publish and queue: the "
                    + "task is never observably Queued in between, so the dispatcher (woken within moments by "
                    + "the doorbell a plain h9k task queue would send) can never win the race to it. An unmet "
                    + "dependency — whether just discovered here or already sitting Blocked from an earlier "
                    + "h9k task queue or a handed-back/retried claim — warns rather than refuses: the platform "
                    + "names every open blocker, and --acknowledge-unmet-dependencies is your recorded override "
                    + "to claim it anyway. Not needed twice: an acknowledgment this task already carries from an "
                    + "earlier claim on the same still-open blockers is honored without asking again. On an "
                    + "already-Queued task assigned to "
                    + "you, this claims it exactly as before: cuts the same branch and worktree headless "
                    + "dispatch would. By default it then prints the worktree path, the "
                    + "branch, and one line that starts a Claude Code session driving the task: it cd's into the "
                    + "worktree and runs claude with this node's build model and effort, the run's settings "
                    + "file, and a task anchor (written into the run directory) that has the session register "
                    + "itself (h9k task register-session), read h9k task next before every move, and carry out "
                    + "your instructions one phase at a time: build here or h9k task delegate, h9k task deliver "
                    + "then h9k review proceed at each park, or h9k review fixed when you fix a verdict "
                    + "yourself. Nothing advances without your word. With --print-prompt it instead prints the "
                    + "starting prompt, for you to paste into a session you start yourself (the pasted session "
                    + "self-registers the same way); that prompt, and the one --direct-launch hands its process, "
                    + "are assembled through the identical code path headless dispatch uses, with its working "
                    + "rules swapped for an attached operator. --direct-launch instead launches a plain interactive "
                    + "Claude Code process attached to this terminal the way this command always did (kept for "
                    + "one release; refused on a machine where Claude Code resolves to a Windows script shim). "
                    + "The claim is held by you, not a process — no liveness "
                    + "lease, no heartbeat reclaim, and the dispatcher never claims a task you hold this way. "
                    + "Occupies zero concurrency slots: it starts even when the daemon's session ceiling is fully "
                    + "consumed. Closing the terminal is a normal way to leave — the task stays claimed, and "
                    + "running this again re-enters the same worktree and branch at any stage before the pull "
                    + "request opens, with a line that resumes the registered session's own conversation (and "
                    + "the fresh line beneath it for when that conversation cannot be found). On a task whose pull "
                    + "request is open (Done, or a reopened follow-up lap that has not started) this records a manual "
                    + "reopen and the claim in one append, keeps the pull request, and checks out its branch the way "
                    + "a headless follow-up lap does, saying in one line when it left the tree behind origin or reset "
                    + "it. Closeout then only watches that pull request for a merge or a close while you hold the "
                    + "claim. It refuses while a headless follow-up session is still running on the task, naming it, "
                    + "and --print-prompt and --direct-launch are refused at this stage. Exits are h9k task "
                    + "deliver (push and hand into the standard pipeline), "
                    + "h9k task release (give it "
                    + "back to the queue), or h9k task handback (let a headless agent finish from here). "
                    + "Re-entry is refused when the claim's session was recorded on another machine this one "
                    + "cannot check — --force attests you confirmed by hand that it has exited. A fresh claim "
                    + "(not a re-entry) always turns the task's own interactive-mode flag on: from here on, this "
                    + "run — and any later follow-up, retry, or reopen of it — parks at each of the review "
                    + "engine's own four phase boundaries for a recorded h9k review proceed, whether or not a "
                    + "human is still attached. h9k task release (default) or h9k task revise "
                    + "--clear-interactive-mode turns it back off.")
                .WithExample("task", "drive", "28b19893")
                .WithExample("task", "drive", "28b19893", "--print-prompt")
                .WithExample("task", "drive", "28b19893", "--direct-launch")
                .WithExample("task", "drive", "28b19893", "--acknowledge-unmet-dependencies");
            task.AddCommand<TaskRegisterSessionCommand>("register-session")
                .WithDescription(
                    "The self-registration observation gate the task anchor (h9k task drive's default) and "
                    + "the pasted prompt (--print-prompt) tell a Claude Code session to call as its first act: "
                    + "records this session's own process identity (read from CLAUDE_PID, Claude Code's own "
                    + "environment variable) against the run the same way a direct launch's own onStarted "
                    + "callback used to. The double-booking and liveness guards (re-entry, verify, deliver, "
                    + "handback, release) key off this record from here on. Refuses rather than guessing when "
                    + "CLAUDE_PID is absent — not a session this platform can ever check, so nothing is recorded, "
                    + "the same honest degradation a session that never calls this at all already gets. Only for "
                    + "a task you hold interactively (h9k task drive), at any stage before the pull request "
                    + "opens: after h9k task deliver it records the session and its name and nothing else, "
                    + "leaving the run's state and the review sessions it already has as they are. Also "
                    + "refused when another session is "
                    + "already registered and still attached — --force attests you confirmed by hand that a "
                    + "session recorded on another machine has actually exited.")
                .WithExample("task", "register-session", "28b19893");
            task.AddCommand<TaskStartCommand>("start")
                .WithDescription(
                    "Dispatch a Published, Queued, or already-Blocked task on the spot, headless, instead of waiting for the "
                    + "dispatcher's own ceiling and ordering to reach it (a deliberate human kick-off). On a "
                    + "Published task assigned to nobody, this queues it for your own owner and claims it in "
                    + "one atomic event append, the same collapsing h9k task drive's own Published entry already "
                    + "uses, including h9k task drive's own warn-then-acknowledge shape for an unmet dependency, on "
                    + "a Published task and on an already-Blocked one alike: the platform names every open "
                    + "blocker and advises, and --acknowledge-unmet-dependencies is your recorded override to "
                    + "start it anyway. Not needed twice: an acknowledgment this task already carries from an "
                    + "earlier claim on the same still-open blockers is honored without asking again, whichever "
                    + "of h9k task start or h9k task drive gave it. Refused on Draft (publish it first), a task "
                    + "that already has a live claim, and every terminal state — there is nothing there to "
                    + "start; there is no re-entry branch the way h9k task drive has one, but a fresh claim on an "
                    + "already-Blocked task is exactly what this command's own Blocked entry is, not a re-entry. "
                    + "Ceiling-exempt on the same reasoning h9k task drive's own "
                    + "claim already is (Decisions Log #103): a deliberate human act is outside the automation's "
                    + "budget. The session launches headless and detached under the <task-shortid>-build name — "
                    + "reachable on the session mesh (claude agents --json, ListAgents/SendMessage) — and this "
                    + "command returns as soon as the process is confirmed alive, without waiting for it to "
                    + "finish. Once it is done: h9k task deliver, h9k task verify, h9k task drive (to attach), "
                    + "h9k task handback, or h9k task release. This claim always turns the task's own "
                    + "interactive-mode flag on: from here on, this run — and any later follow-up, retry, or "
                    + "reopen of it — parks at each of the review engine's own four phase boundaries for a "
                    + "recorded h9k review proceed, even though the build itself is headless. h9k task release "
                    + "(default) or h9k task revise --clear-interactive-mode turns it back off.")
                .WithExample("task", "start", "28b19893")
                .WithExample("task", "start", "28b19893", "--acknowledge-unmet-dependencies");
            task.AddCommand<TaskVerifyCommand>("verify")
                .WithDescription(
                    "Run the project's build and test gates on demand against an interactive claim's worktree, "
                    + "and record the outcome as the same gate events a headless run's own verification records. "
                    + "Reports modified-but-uncommitted files rather than refusing on them — the gates run "
                    + "against the worktree as it stands; h9k task deliver is the one that refuses on them, "
                    + "before it pushes. Only for a task you hold interactively (h9k task drive). Refused when the "
                    + "claim's session was recorded on another machine this one cannot check — --force attests "
                    + "you confirmed by hand that it has exited.")
                .WithExample("task", "verify", "28b19893");
            task.AddCommand<TaskDeliverCommand>("deliver")
                .WithDescription(
                    "Deliver an interactive claim: refuses on uncommitted files, naming them, then pushes the "
                    + "branch and hands the run into the standard delivery pipeline — gates, the independent "
                    + "review loop, the pull request, the closeout watcher — indistinguishable downstream from a "
                    + "headless run from this point on. Only for a task you hold interactively (h9k task drive). "
                    + "Refused when the claim's session was recorded on another machine this one cannot check — "
                    + "--force attests you confirmed by hand that it has exited. --pr-summary names a file "
                    + "holding the pull request's title and description (a 'Title:' first line, a blank "
                    + "line, then the description, composed with the pr-summary skill); it is captured as "
                    + "the run's summary, so the pull request is built from it exactly as from a headless "
                    + "session's. The push goes through the pull request opener's guard, which refuses with the reason "
                    + "when origin holds a tip this branch never held. On a claim taken on an open pull request the "
                    + "push lands on that pull request before the gates and the review loop run, and delivery is "
                    + "refused (naming h9k task release) when the branch holds nothing beyond the pull request's "
                    + "pushed tip; afterwards the task returns to Done and closeout resumes.")
                .WithExample("task", "deliver", "28b19893")
                .WithExample("task", "deliver", "28b19893", "--handoff", "\"Migration is in; rollback stub untested\"", "--pr-summary", "pr-summary-draft.md");
            task.AddCommand<TaskSkipToPullRequestCommand>("skip-to-pr")
                .WithDescription(
                    "Open the pull request at once on a task in interactive mode, bypassing any gates still owed, every "
                    + "review track, the final pass, and the settling gate (progressive automation: you decide "
                    + "how much of the pipeline a task earns). It is recorded on the run as a manual override "
                    + "naming who skipped what, and shown on h9k task show, the orchestrator feed, and the "
                    + "task's passage. Two doors: from the build, under your claim, it delivers exactly as h9k "
                    + "task deliver does (same refusals, uncommitted-file check, push, handoff, and "
                    + "--pr-summary) and records the override in the same step; otherwise it runs at any review "
                    + "park on the run, an interactive boundary or any other. At the gates-to-pull-request park "
                    + "review has already settled, so it refuses and names h9k review proceed; while a gate or "
                    + "review session is live it refuses and says the next park will offer it. Refused on a "
                    + "task that is not in interactive mode, on a pr-review task, and on a spike. A reason is "
                    + "optional but always asked for: --reason \"<text>\" records one, --no-reason records "
                    + "none, and with neither a terminal is prompted (a shell with no terminal is refused, "
                    + "naming both flags). --reason-by-agent marks a reason your driving session wrote rather "
                    + "than you. The override covers only this run; a later run gets its full review. It adds "
                    + "nothing to the pull request, so say so in your own summary if you want it said.")
                .WithExample("task", "skip-to-pr", "28b19893", "--reason", "\"Docs-only change, the gates add nothing\"")
                .WithExample("task", "skip-to-pr", "28b19893", "--no-reason")
                .WithExample("task", "skip-to-pr", "28b19893", "--reason", "\"You said the reviewers were blocking on a known flake\"", "--reason-by-agent", "--pr-summary", "pr-summary-draft.md");
            task.AddCommand<TaskReleaseCommand>("release")
                .WithDescription(
                    "Give an interactive claim back to the dispatch queue, exactly as any other queued task — "
                    + "the daemon claims it as capacity allows. Refused on a task a node holds (that is running "
                    + "headless work; let it finish, or h9k task abandon it) and on a claim that is not untouched: "
                    + "modified-but-uncommitted files, an untracked file under src/ or tests/ that is not a known "
                    + "build/test byproduct, naming them either way, or commits beyond the base branch (h9k task "
                    + "handback or h9k task deliver instead). An untracked file outside src/ or tests/, or a known "
                    + "build/test byproduct inside them (bin/, obj/, TestResults/), only warns by name instead. "
                    + "The worktree and branch are left on disk untouched; nothing resumes them automatically "
                    + "(h9k task handback is the lever for that). Releasing is itself your explicit act of "
                    + "returning the task to the machine, so by default it also clears the task's interactive-mode "
                    + "flag exactly as h9k task handback does; --keep-interactive preserves it, so the next "
                    + "headless run still parks at each phase boundary for a recorded h9k review proceed. Refused "
                    + "when the claim's session was recorded on another machine this one cannot check — --force "
                    + "attests you confirmed by hand that it has exited. --unassign takes the same untouched claim "
                    + "straight to Published instead of back to the queue, in one atomic act, keeping the task's "
                    + "assignee: nothing between them ever leaves the task visible to the dispatcher as claimable, "
                    + "unlike a separate release followed by h9k task dequeue. On a claim taken on an open pull request "
                    + "(h9k task drive at the PR stage) it instead returns the task to Done with its pull request, "
                    + "closeout's ordinary watch resumes, it is refused when the branch holds commits beyond the pull "
                    + "request's pushed tip (h9k task deliver or h9k task handback instead), and --unassign is refused. "
                    + "A second, unrelated case: a task this node still names "
                    + "itself the ledger holder of, but that is no longer claimed at all (in any state but Claimed: "
                    + "Done or Blocked with an open pull request, the window the holder deliberately survives "
                    + "into, or Queued, Failed, NeedsHuman and the rest) — releases just that holder, untouched "
                    + "by --unassign or --keep-interactive, leaving the task's own state exactly as it was. The "
                    + "dispatch sweep already does this by itself for a Queued task placed on another node, so "
                    + "the command is for the other states.")
                .WithExample("task", "release", "28b19893")
                .WithExample("task", "release", "28b19893", "--keep-interactive")
                .WithExample("task", "release", "28b19893", "--unassign");
            task.AddCommand<TaskHandbackCommand>("handback")
                .WithDescription(
                    "Hand an interactive claim to a headless agent partway through: refuses on uncommitted "
                    + "files (you are present to commit), releases your claim, and queues the task through "
                    + "normal dispatch. Mechanically the existing follow-up resume-existing-branch flow — the "
                    + "next headless run resumes your branch instead of starting clean. Pickup speed is a "
                    + "three-way choice (Decisions Log #127): no flag is the normal rotation, byte-for-byte "
                    + "today's behavior; --first records the queue-first marker so the next free dispatch slot "
                    + "takes this task regardless of assignment age; --now dispatches it immediately instead, "
                    + "ceiling-exempt, through the same mechanism h9k task start uses. --first and --now are "
                    + "refused together — pass one. On a claim taken on an open pull request this queues a headless "
                    + "follow-up lap on the pull request's branch, which pushes your commits and takes the full "
                    + "review; --now cannot start a deliberate headless build for a follow-up, so there it queues the "
                    + "lap through the ordinary queue. Refused when the claim's "
                    + "session was recorded on another machine this one cannot check — --force attests you "
                    + "confirmed by hand that it has exited.")
                .WithExample("task", "handback", "28b19893")
                .WithExample("task", "handback", "28b19893", "--reason", "\"Need to step away; the migration script is drafted but untested\"")
                .WithExample("task", "handback", "28b19893", "--first")
                .WithExample("task", "handback", "28b19893", "--now");
            task.AddCommand<TaskHandoffCommand>("handoff")
                .WithDescription(
                    "Leave a note for whoever holds this task next (idea 202383dc, item 3): what is done, "
                    + "what is half done, what to watch — for work still in flight, unlike the closeout handoff "
                    + "a merge hands a dependent (Decisions Log #36). Appends a task-stream event carrying the "
                    + "note, its author, and the time; refused on any node that is not the current holder, "
                    + "naming who is. The record writer rewrites the task's own ledger record with the latest "
                    + "note the same way it rewrites every other field, and h9k task show prints it. A nudge — "
                    + "never the note's own text — is queued to the project (or --to one owner); receiving "
                    + "nodes see it as an unread message in h9k status. The next holder's first run that resumes "
                    + "this task's branch on a new node opens with the note ahead of its own agent context.")
                .WithExample("task", "handoff", "28b19893", "--text", "\"Migration script drafted but untested; watch for a schema drift on the staging table.\"")
                .WithExample("task", "handoff", "28b19893", "--file", "handoff-note.md")
                .WithExample("task", "handoff", "28b19893", "--text", "\"Heads up before you pick this up.\"", "--to", "a1b2c3d4owner");
            task.AddCommand<TaskTakeCommand>("take")
                .WithDescription(
                    "Take a task from its current holder, cooperatively by default or unilaterally with "
                    + "--force (idea 202383dc, items 4 and 5) — --reason is required either way. --force is an "
                    + "owner-role member's own unilateral override: absence is never detected — presence "
                    + "detection is dead, never parked — so it prints the evidence it has (who holds it, since "
                    + "when, when this node last heard anything from that node's own outbox) and overrides on "
                    + "your own judgment. A gated project's own tracker take runs first; its refusal stops the "
                    + "override with the tracker's own sentence. The ledger holder write is conditional on the "
                    + "value this command itself read (idea 202383dc, A1): two overriders racing the same task "
                    + "never both win, and the loser's own attempt reports back whoever actually landed first. "
                    + "A task-stream event records the previous holder, the new one, the reason, and the time; "
                    + "h9k task show and h9k status both name it afterward. If the previous holder's own node "
                    + "still has a live run for this task, that node stops it the next time this takeover "
                    + "replicates there — recorded as superseded by takeover, never Failed, transcript kept, no "
                    + "pull request action follows from it. This node claims the task on its own next dispatch "
                    + "sweep, and resumes the superseded run's branch only if that run pushed it: a branch that "
                    + "never left the other machine exists neither here nor on origin, so the next run starts "
                    + "clean from the base branch with none of that work in it.\n"
                    + "Without --force this asks cooperatively instead: a task with no current holder claims "
                    + "directly through the ordinary lock (nothing to negotiate), a task this node already "
                    + "holds says so, and a task another node holds gets a claim-request envelope queued for "
                    + "it (the daemon's next message sweep sends it). Within one owner's fleet, a Queued task "
                    + "placed on a sibling node that no node holds (the ledger record, read fresh, decides) is "
                    + "placed on this node at once, and this node's dispatch claims it; if the ledger already "
                    + "names a holder, nothing moves and that node is asked instead. A task with no ledger record "
                    + "(an auto-created review has none) is not moved here, since no lock would stop both nodes "
                    + "claiming it; the node it is placed on is asked, and its daemon hands the placement over "
                    + "at once under either take-policy unless it has already claimed the task. A pr-review task "
                    + "claimed at the now speed has no holder, so the node its run is on is asked for it.\n"
                    + "A teammate's pr-review task changes hands the same way: a held one is asked for from its "
                    + "holder, one claimed at the now speed from the node its run is on, and a Queued one from the "
                    + "node it is placed on (placed on none, nothing is sent and the take says there is no node to "
                    + "ask). Granted, the review is yours alone: it is assigned to you, Queued, placed on no node "
                    + "of theirs, and claimed only by your own fleet, while their commands refuse them on it and "
                    + "their fleet never claims or re-mints it for the same review request. Their node refuses "
                    + "while any run of the review is live on any of their nodes, naming its start time. A take "
                    + "is refused before anything is sent when you already have a live review of the same pull "
                    + "request. A review they offered you (h9k task grant --to) shows in your h9k status, and "
                    + "your take of it is granted under either take policy.\nThe "
                    + "project's own take-policy decides how the asked node answers: auto (the default) grants "
                    + "it on receipt when no run of the task is live there (queued runs, now-speed launches, "
                    + "mention follow-up laps and h9k pr review laps all count), releasing the ledger holder "
                    + "and reassigning the task to the requester's owner, or refuses naming the live run's own "
                    + "start time; ask parks the request for the asked node's own human, who answers with h9k "
                    + "task grant/refuse. A grant between two nodes of one owner places the task on the asking "
                    + "node, and a granted review runs again from the start there; the earlier run's findings "
                    + "report stays with that run. A gated project also moves the tracker assignee to the "
                    + "requester's own account on grant, best effort. Check h9k task show or h9k status for the "
                    + "answer; no answer within the project's own take-timeout (30 minutes by default, h9k "
                    + "project set --take-timeout) means --force is the way on when the task has a ledger holder; "
                    + "a task with none (a now-speed review, or a queued task asked of the node it is placed on) "
                    + "has nothing for --force to override, so ask again once that node is reachable.")
                .WithExample("task", "take", "28b19893", "--force", "--reason", "\"Node has been offline for six hours; a release deadline can't wait on it\"")
                .WithExample("task", "take", "28b19893", "--reason", "\"Picking this back up after the sprint handoff\"");
            task.AddCommand<TaskGrantCommand>("grant")
                .WithDescription(
                    "Grant a parked cooperative take request (idea 202383dc, item 5, take-policy ask): runs "
                    + "the identical auto release a take-policy auto grant runs — the ledger holder is released "
                    + "by conditional write, a task-stream event names the requester, the task is reassigned "
                    + "and requeued for the requester's own owner, a gated project's tracker assignee moves to "
                    + "the requester's account best effort, and a claim-granted envelope is queued for the "
                    + "requester's own node. A grant between two nodes of one owner also places the task on the "
                    + "asking node, where a granted review runs again from the start. Answered by the ledger "
                    + "holder, or, for a review claimed at the now speed, by the node its run is on. Refused "
                    + "when this node is neither, when a run of the task is live here (naming its start time), "
                    + "or when there is no pending request to answer. Answering a teammate's request for a "
                    + "pr-review task, it is refused while any run of the review is live on any node of yours, "
                    + "and a queued review no node holds is answered by the node it is placed on.\n"
                    + "With --to <member> --reason, it offers your own pr-review task to that teammate before "
                    + "they ask: the offer records their owner root fingerprint and is honoured only for a take "
                    + "request whose verified root is that one (the owner id a request declares is never read), "
                    + "under either take policy. It shows in their h9k status with the task, you, and the reason. "
                    + "Refused when the review is not assigned to you, while a review lap or any run of it is live "
                    + "on any node (naming the run's start time), when no node of yours answers for it, and when "
                    + "the teammate already has a live review of the same pull request (naming that task). The "
                    + "offer ends when they take it, when the review moves to anyone, when it is Done or "
                    + "Abandoned, or when a later offer replaces it.")
                .WithExample("task", "grant", "28b19893")
                .WithExample("task", "grant", "28b19893", "--to", "jordan", "--reason", "\"Jordan wrote the module this touches\"");
            task.AddCommand<TaskRefuseCommand>("refuse")
                .WithDescription(
                    "Refuse a parked cooperative take request (idea 202383dc, item 5, take-policy ask) with "
                    + "--reason: appends a task-stream event naming the requester and the reason and queues a "
                    + "claim-refused envelope for the requester's own node. Carries no ledger or claim change. "
                    + "Answered by the ledger holder, or, for a review claimed at the now speed, by the node its "
                    + "run is on, or, for a teammate's queued pr-review task no node holds, by the node it is placed "
                    + "on. Refused when this node is none of these, or when there is no pending request to "
                    + "answer.")
                .WithExample("task", "refuse", "28b19893", "--reason", "\"Still mid-refactor here; ask again once the pull request lands\"");
            task.AddCommand<TaskDelegateCommand>("delegate")
                .WithDescription(
                    "Delegate the build to a contractor for one phase while staying at the wheel — distinct from "
                    + "h9k task handback, which ends interactive mode: this dispatches a headless build agent onto "
                    + "your own interactive claim's existing run, worktree, and branch, but the task stays yours, "
                    + "still in interactive mode, so it still parks at each review-engine boundary for your "
                    + "recorded h9k review proceed once it reaches one. Ceiling-exempt through the identical "
                    + "mechanism h9k task start uses (the claim's own sentinel node id already exempts it), "
                    + "launched under the <task-shortid>-build name. Works before or after any work exists in the "
                    + "worktree — a branch with prior work dispatches with ResumesPreviousWork exactly as a "
                    + "resumed retry does — and refuses everything except your own live interactive claim "
                    + "(h9k task drive), naming why. --note is required and carries your handoff into the "
                    + "contractor's starting prompt in the blocker-handoff mold (what was attempted, what is "
                    + "deliberate versus abandoned, what latitude is granted); its default posture toward "
                    + "whatever the branch already holds is conservative — discard or rewrite latitude exists "
                    + "only when the note grants it explicitly. The reverse move: once the contractor reports "
                    + "back, h9k task drive re-enters this same worktree interactively so you can finish the build "
                    + "yourself — the wheel changes hands in both directions, always at a boundary. Refused when "
                    + "the claim's session was recorded on another machine this one cannot check — --force "
                    + "attests you confirmed by hand that it has exited. The claim's own registered session "
                    + "(the one h9k task drive starts) may run this itself; any other attached session "
                    + "refuses it. When that session is registered, the contractor is given its address and "
                    + "sends it a claimed and a done milestone.")
                .WithExample("task", "delegate", "28b19893", "--note",
                    "\"Drafted the migration; untested past the happy path. Latitude: rewrite the rollback stub freely.\"");
        });

        config.AddBranch("plan", plan =>
        {
            plan.SetDescription(
                "Hand drafts, or an idea, to the daemon to carry through refinement and challenge to Published. A plan started from "
                + "an idea (--idea) first runs one headless discovery session and parks at a gate: h9k plan pursue cuts the report's "
                + "proposed tasks as the drafts, h9k plan stop ends it as a normal ending. A plan is a record of its own "
                + "on the node where it was started: the daemon on that node refines each draft in a headless session, has it "
                + "independently challenged (the same request, session, verdict, and failure list as h9k task challenge), applies "
                + "what the verdict accepts, and publishes the drafts with the same behaviour as h9k task publish --no-queue when "
                + "every one is ready. It parks for a person, for a reason from a closed list, when it cannot finish; h9k plan "
                + "show says why and h9k plan resume answers. A refinement session that judges a draft should split ends with the split "
                + "outcome, its increments in order, and the plan parks showing them: h9k plan split accept cuts them as stacked drafts "
                + "of the same plan, each refined and challenged on its own. A lineage splits once per plan, and a draft typed Refactor or "
                + "Chore never splits; either one parks as a question instead. A plan creates no run, lease, branch, or worktree, its sessions "
                + "hold no slot against the node's or the project's run ceiling, and nothing about it leaves the node.");
            plan.AddCommand<PlanStartCommand>("start")
                .WithDescription(
                    "Start a plan on one or more drafts of one project, or with --idea on an idea (a headless discovery session, a "
                    + "report in the idea's workspace, and a gate where you pursue or stop). It records the plan and returns without waiting; the daemon "
                    + "on this node drives it, and a plan started while the daemon is stopped waits for it. Every draft starts at "
                    + "refinement, or at challenge with --at challenge. Refused, with the reason and before any session starts, for "
                    + "anyone who may not publish every draft, and for a draft that is not a Draft, is a pr-review task or a spike, "
                    + "is already in a live plan on this node, has a refinement or challenge requested or running, or belongs to a "
                    + "different project from the others; for a project that is archived, has no working checkout, or does not run "
                    + "agents with skip-permissions; for a draft whose context still carries an adopted item's quoted description or "
                    + "the notice that its idea's workspace holds a tracker item (replace it in your own words with h9k task revise "
                    + "--context, and read the objective as well); and, on a project whose publish asks for a tracker attestation, "
                    + "unless --no-existing-item or --untracked is given or every draft is already linked. A plan runs at most two "
                    + "challenge rounds per draft; only h9k plan resume grants another. --idea is refused for anyone but the idea's "
                    + "assignee, or its creator when nobody holds it (no override), and for an idea that is not Captured, has no project "
                    + "this node holds, has no workspace directory on this node (start it on the node that captured the idea), carries "
                    + "a tracker link (cut a draft by hand with h9k task add --from-idea, put its context in your own words with "
                    + "h9k task revise --context, and plan start that draft), or is already in a live plan; it takes no draft ids, "
                    + "--at, --no-existing-item, or --untracked. Refused inside a dispatched session.")
                .WithExample("plan", "start", "--idea", "13403621")
                .WithExample("plan", "start", "28b19893")
                .WithExample("plan", "start", "28b19893", "7c41e0aa", "--no-existing-item")
                .WithExample("plan", "start", "28b19893", "--at", "challenge", "--untracked");
            plan.AddCommand<PlanShowCommand>("show")
                .WithDescription(
                    "One plan: its state and, for each draft, its phase (refinement, challenge, or published), its round, its latest "
                    + "outcome, and where its latest report is. A parked plan prints the draft, the reason from the closed list "
                    + "(rounds exhausted, question, split proposed, verdict not applied, draft changed, revision refused, session failed, challenge "
                    + "failed, publish refused, or, in discovery, gate), the way forward, and where to read the rest, because the record holds nothing a "
                    + "session wrote. While the plan is live it also says whether the daemon is running and why no session or "
                    + "challenge is starting (this node's launch hold, a spent spend budget, or a project at max parallel tasks 0), "
                    + "and after publishing it names any draft that got no tracker item. A plan started from an idea names the idea; at "
                    + "the gate it reads the report in the workspace, says whether it says pursue or stop, lists the proposed objectives, "
                    + "and prints the report's path and a line to paste to resume the discovery session and question it.")
                .WithExample("plan", "show", "5e9a13c2");
            plan.AddCommand<PlanListCommand>("list")
                .WithDescription(
                    "The plans on this node, live ones by default, newest first, with the project, whether each is parked, and how many "
                    + "of its drafts have closed. Plans never leave the node they were started on.")
                .WithExample("plan", "list")
                .WithExample("plan", "list", "--project", "hall9k", "--all");
            plan.AddCommand<PlanResumeCommand>("resume")
                .WithDescription(
                    "Answer a parked plan: the step that parked runs again (a session, a challenge, or a publish), and a draft that "
                    + "parked on rounds exhausted is granted one more round. Publishing or abandoning a parked draft by hand answers "
                    + "its park too, and the plan then carries on with no resume. A plan at discovery's gate is refused, naming h9k plan "
                    + "pursue and h9k plan stop, because a resume there would read as go and spend a session on the wrong answer; after "
                    + "a failed discovery session it runs discovery again. Refused inside a dispatched session.")
                .WithExample("plan", "resume", "5e9a13c2");
            plan.AddCommand<PlanPursueCommand>("pursue")
                .WithDescription(
                    "Answer discovery's gate by pursuing the idea. Reads the report from the idea's workspace now, so an edit you made to "
                    + "it counts, and in one save cuts one draft per TASK line of its closing block (each is what h9k task add "
                    + "--from-idea <idea> --objective \"<objective>\" would create on the plan's project, with a context that also names "
                    + "the idea and the report's file name) and moves the plan to refinement, and it then runs a plan's ordinary path to "
                    + "Published. The only drafts the plan gains after that are the ones h9k plan split accept cuts. Refused, with nothing cut and the plan still at the gate, when the plan is not at "
                    + "the gate, the report is missing or unreadable or says stop, the idea is no longer Captured or has moved to "
                    + "another project, the project is archived or scheduled for purge, or, on a project whose publish asks for a "
                    + "tracker attestation, neither --no-existing-item nor --untracked is given. --epic-title puts every draft in "
                    + "one new epic; in a project that belongs to an open solution that epic is a solution epic, with a copy in each "
                    + "other member project this node holds (as h9k epic add makes), and the drafts join this project's copy. A "
                    + "solution that is closed refuses the pursue, with nothing cut. Refused inside a dispatched session.")
                .WithExample("plan", "pursue", "5e9a13c2")
                .WithExample("plan", "pursue", "5e9a13c2", "--epic-title", "\"Sharper discovery\"", "--no-existing-item");
            plan.AddBranch("split", split =>
            {
                split.SetDescription(
                    "Answer a refinement session's proposed split. A session that judges its draft should become smaller increments "
                    + "ends its report with the split outcome and the increments in order, smallest useful one first, and writes no "
                    + "revision; the plan parks on the draft (split proposed) and h9k plan show lists the increments. Accept the split "
                    + "with h9k plan split accept, or keep the draft as one task by recording that decision in its journal.md and "
                    + "running h9k plan resume. A draft splits once per plan, counting the drafts split from it, and a draft typed "
                    + "Refactor or Chore, or one in a task's feedback step, never splits: such a split parks as a question.");
                split.AddCommand<PlanSplitAcceptCommand>("accept")
                    .WithDescription(
                        "Accept the split a refinement session proposed. Reads the session's report now, so an edit you made to its "
                        + "closing block counts, and in one save makes the draft's objective the first increment and cuts one new draft "
                        + "per later increment in the same project: each has the original's type, epic, context (with a note "
                        + "naming the draft it was split from), human gate, and a private original's private scope, names the "
                        + "original's idea as its source and is recorded on that idea "
                        + "as a task cut from it (as h9k task add --from-idea does), and is blocked by and stacked on the increment "
                        + "before it. The original's context gains a note naming the drafts that now carry the rest of the feature, "
                        + "so its own refinement narrows it to the first increment. The plan lists the new drafts after the ones it carried and the daemon refines and challenges "
                        + "each, the original included, as it does a draft newly cut into a plan. Tasks blocked by the original are "
                        + "not re-pointed. Refused, with nothing recorded, when the plan is not live, no draft is parked on a split, "
                        + "the report no longer reads as one, --draft names a draft not parked on a split, more than one draft is "
                        + "and --draft is not given, the original's idea can no longer have a task cut from it, or, on a project "
                        + "whose publish asks for a tracker attestation, the new drafts' attestation would be refused at publish "
                        + "(neither --no-existing-item nor --untracked given, and none recorded on the plan). Of two accepts at once, "
                        + "one cuts and the other is refused. Refused inside a dispatched session.")
                    .WithExample("plan", "split", "accept", "5e9a13c2")
                    .WithExample("plan", "split", "accept", "5e9a13c2", "--draft", "28b19893", "--no-existing-item");
            });
            plan.AddCommand<PlanStopCommand>("stop")
                .WithDescription(
                    "Answer discovery's gate by not pursuing the idea. Accepted only at the gate. Ends the plan as Stopped, a normal "
                    + "ending that is neither a failure nor a cancellation; the idea stays Captured, and its workspace, the report, and "
                    + "any tasks already cut from it are untouched. Closing the idea is yours: h9k idea conclude or h9k idea archive. "
                    + "Another look is a new plan: h9k plan start --idea. Refused inside a dispatched session.")
                .WithExample("plan", "stop", "5e9a13c2", "--reason", "\"an exploration; nothing to build\"");
            plan.AddCommand<PlanCancelCommand>("cancel")
                .WithDescription(
                    "End a live plan. The daemon stops its refinement or discovery session without applying or copying anything, and "
                    + "the drafts stay Drafts, free for another plan, and an idea stays as it was; drafts already published stay published. A plan whose drafts have all been abandoned "
                    + "ends cancelled on its own. Refused inside a dispatched session.")
                .WithExample("plan", "cancel", "5e9a13c2", "--reason", "\"the idea changed; starting over\"");
        });

        config.AddBranch("run", run =>
        {
            run.SetDescription(
                "The execution attempts a task dispatches (TASK-MODEL.md §2) — a run-level lever, "
                + "distinct from the task-level ones under h9k task.");
            run.AddCommand<RunKillCommand>("kill")
                .WithDescription(
                    "Stop a run's live agent session without ending its task: this command ends the process "
                    + "tree the daemon supervises, the run records Killed (never Failed), and the task lands exactly "
                    + "where any other run failure leaves it — Failed, with h9k task retry, resolve, and "
                    + "abandon all open for you to choose the next move. Distinct from h9k task abandon, which "
                    + "is the task-level walk-away and never itself kills a live process. Refused when h9kd is "
                    + "not running: a stopped daemon supervises nothing, and a detached agent from before the "
                    + "stop keeps running unsupervised until the next h9k daemon start adopts it.")
                .WithExample("run", "kill", "28b19893")
                .WithExample("run", "kill", "28b19893", "--reason", "\"Shedding load before a daemon reinstall\"");
        });

        config.AddBranch("message", message =>
        {
            message.SetDescription(
                "Node-to-node notes over the message transport (idea 202383dc, M1a/M1b) — the daemon's "
                + "own sweep sends and receives on its own cadence; see h9k messages for what arrived "
                + "and h9k message show <id> for one note in full. Retires notes/node-mailbox.md's "
                + "GitHub-issue workaround for node-to-node traffic.");
            message.AddCommand<MessageSendCommand>("send")
                .WithDescription(
                    "Queue a note in this node's own store — never touches git directly; the daemon's "
                    + "message sweep lands it in the outbox on its own cadence (fast, 15 to 25 s, while "
                    + "there is something to send).")
                .WithExample("message", "send", "--to", "node:0b8f8e2e-9e2b-4f2a-8c2e-2f8b8e2e9e2b", "\"Rebased onto main, pushing now\"")
                .WithExample("message", "send", "--to", "project", "--about", "28b19893", "\"Picking this one up\"");
            message.AddCommand<MessageShowCommand>("show")
                .WithDescription(
                    "Print one received note in full — sender, project, kind, times, and the whole "
                    + "body, which h9k messages clips at sixty characters and the orchestrator feed "
                    + "at a hundred and sixty. Reading is not handling: this never marks it read.")
                .WithExample("message", "show", "28b19893")
                .WithExample("message", "show", "28b19893", "--project", "hall9k");
            message.AddCommand<MessageHandleCommand>("handle")
                .WithDescription("Mark a received message handled — an explicit act, never implied by h9k messages having printed it.")
                .WithExample("message", "handle", "28b19893");
        });
        config.AddCommand<MessagesCommand>("messages")
            .WithDescription("List this node's own received messages — unread by default; --all includes already-handled ones too.")
            .WithExample("messages")
            .WithExample("messages", "--all");
    }

    /// <summary>
    /// The console the shipped binary renders <c>--help</c> through: stdout, as the terminal
    /// would have it, but never narrower than <see cref="MinimumHelpWidth"/>.
    /// </summary>
    /// <remarks>
    /// Colour and ANSI detection are left alone, so help in a terminal reads like the rest of the
    /// CLI's output. Only the width is floored, and it is widened rather than pinned: a wide
    /// terminal keeps its own width, and a narrow one gets prose the terminal soft-wraps instead of
    /// examples the renderer hard-breaks. Soft-wrapped prose is a cosmetic cost; a hard-broken
    /// example is a command nobody can paste.
    /// </remarks>
    private static IAnsiConsole HelpConsole()
    {
        IAnsiConsole console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(Console.Out),
        });
        console.Profile.Width = Math.Max(console.Profile.Width, MinimumHelpWidth);
        return console;
    }
}
