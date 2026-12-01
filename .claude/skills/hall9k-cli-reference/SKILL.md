---
name: hall9k-cli-reference
description: The full h9k/h9kd command surface and the domain semantics behind it — the board's state/phase/attention model, project homes, task and idea lifecycles, epics, solutions, Jira and GitHub backlog integration, branch templates, and auto-pr-review. Load this when a task needs CLI syntax or platform semantics beyond the four dev commands and the rules in AGENTS.md's own "Build / test / run" section.
---

# The hall9k CLI reference

`AGENTS.md` keeps only `dotnet build` / `dotnet test` / `dotnet run --project src/Hall9k.AppHost` /
`docker compose up -d` and the rules a session must obey on every turn. Everything else about
operating the platform through `h9k` lives here, load it on demand rather than assuming a
dispatched session was pre-briefed on it.

```bash
h9k install                  # publish release binaries to ~/.hall9k/bin (no service registered)
h9k update                   # refresh an already-installed machine from the latest GitHub release, no repo/SDK needed
h9k uninstall [--purge-data] # take the platform off the machine; the database survives unless --purge-data (Decisions Log #83)
h9k daemon start|stop|status # the CLI-owned daemon lifecycle (Decisions Log #31)
h9k daemon autostart enable|disable   # start-at-login, strictly opt-in and never implied by install or start: a launchd LaunchAgent on macOS, a Task Scheduler logon task on Windows, never a service (Decisions Log #3). enable also captures this shell's PATH and HALL9K_* overrides into the registration, since neither service manager gives the daemon an environment of its own, and on Windows a re-run keeps the logon task's run level, `--run-level highest|limited` is the only way to change it, and a Highest task refuses a re-run from a non-elevated shell; it is the only thing that rewrites a Windows registration's launch script — re-run it once on a machine registered before the launcher opened the daemon's log for it (§16 PLACEHOLDER-d4e64dfa)
h9k daemon autostart launch --binary <h9kd> --log <h9kd.log>   # Windows only, and not a command to type: the vehicle the registered logon task runs through wscript.exe and cmd.exe. It opens the log with FILE_APPEND_DATA and a share mode that admits readers, other writers and a delete, hands that handle to h9kd as its stdout and stderr, closes its own copy, then waits for the daemon and exits with its exit code so restart-on-failure still sees a crash. It exists because a handle cannot be passed through the VBScript command line the registration composes (§16 PLACEHOLDER-d4e64dfa)
h9k config show|set          # the daemon's durable operating settings: node ceiling (--max-concurrent-task-runs), the per-run session cap default (--session-cap-per-run), model-by-role, interactive-claim-stale-after-days, review-cycle caps, the review stage composition (--review-stage-composition, --accept-reduced-review to degrade it), a periodic token-spend budget (--spend-budget, --spend-period; backlog 59, Decisions Log #103, #111, #112, #120, #129), the message sweep's active/idle poll ranges (--message-poll-active-min/-max, --message-poll-idle-min/-max, seconds; idea 202383dc M1b), the seconds a non-leader fleet node holds a review request before minting for it itself (--auto-pr-review-mint-hold, 300 by default, 0 never defers), the invite expiry window (--invite-expiry-hours; idea 202383dc, T2)
h9k doctor [--yes] [--no-configure]  # diagnose the database situation and what to do about it; --yes remediates non-interactively, for scripts and dispatched agents; --no-configure withholds the one remediation that guesses, recording no connection string where none resolves (what h9k update --restart passes) (Decisions Log #73, #74, #118)
h9k project add --name <n> --repo-url <url>   # register a project and create its home directory; offers to reactivate or rename an archived project whose name it collides with (--reactivate-archived, --rename-archived-to <NAME>) (Decisions Log #182); also runs h9k project join once the repository is reachable on disk, reporting plainly if it could not (§16 #190); refused up front when this install has no confirmed GitHub account (gh reported no login) — a Jira connection alone tracks cards, not repository access, so it is not enough on its own (idea 202383dc, A2b, §16 #197)
h9k project join <name> [--owner <fingerprint>] [--invite <secret>]   # establish or confirm this node's identity in a project's ledger: generates this node's ed25519 key once under ~/.hall9k/keys/<node-id>, then writes its node file signed with it; the first join naming no --owner establishes this owner's root and that fingerprint becomes the owner id everywhere in Hall9k (h9k owner show <fingerprint>, h9k task assign --owner <fingerprint>), recorded on the Owner stream, and a later plain join keeps whatever root is already claimed; that same genesis commit also mints this project's own key (idea 202383dc, M2, Brian's ruling 2026-09-17: a 26-character ULID, Cysharp's Ulid, never the genesis owner's own root fingerprint), which this install's own local Project stream records too (h9k project show prints it) and which every envelope this project ever sends now carries; --owner <fingerprint> claims an existing root instead, unverified until an already-enrolled node of that owner confirms it (h9k node vouch, or a matched h9k node invite); --invite <secret> proves possession of a single-use secret from h9k node invite/h9k project invite instead, writing a proof the minting node's own daemon sweep matches and vouches without a further prompt (refused together with --owner; idea 202383dc, T2); a join that establishes no root of its own (an --owner claim, an --invite join, or a later plain join into an already-established project) still reads this project's own key back from the live ledger and records it locally when the ledger already has one; re-runnable to change the claim, retiring a self-created root (required in the project being joined, best-effort in every other reachable, non-archived project that holds it) when this node turns out to belong to another one (idea 202383dc, A2a, §16 #190); refused before any key is generated or any ledger byte is written when the project's own GitHub account has no push on the repository, naming the repository and the rule (idea 202383dc, A2b, §16 #197); adopting a project whose ledger predates this chain onto a team is safe in any join order but one: every install updates first, then the existing owner runs a plain h9k project join <name> (no --owner, no --invite) once to become genesis (and, on a ledger whose own genesis predates the project key, runs h9k project assign-key <name> once to backfill it); only after that does h9k project invite mint anything (refused, naming this same command, while no membership is recorded yet), and an invited teammate runs h9k project join <name> --invite <secret> against the project they already registered, keeping their own registration, home, and history untouched; --invite never self-writes genesis, whatever the members folder's own state, so the one order that is never safe is a plain join with no --invite landing on the new build before the owner's own first join has (idea 202383dc, T2 criterion 3, §16 #209)
h9k project assign-key <name>   # one-time backfill of a project's own key (idea 202383dc, M2; Brian's ruling 2026-09-17) for a ledger whose genesis predates it: mints a fresh 26-character ULID and writes it, signed, onto the genesis fingerprint's own members/<fingerprint>.yaml; refused for anyone but the genesis owner's own live root key (idea 6be68ee2, never merely a node vouched into it) and refused again once a key already exists; run it once, before the first h9k project invite on an adopted project, and every other install picks the key up the next time it runs h9k project join there
h9k project init <name>      # create, repair or refresh a project's home; idempotent
h9k project list [--include-archived] [--everyone]   # every project with its tasks counted by attention bucket; archived ones are hidden unless asked for (Decisions Log #182). Counts your own work only: a teammate's task is counted in no column, the footer says how many it held back, and --everyone adds a Teammates column
h9k project show <name>      # one project: home, registration, settings, rollup, newest tasks, and its own generated project key (idea 202383dc, M2) once a join has read one back from the ledger
h9k project remove <name> [--reason <TEXT>] [--yes]   # archive a project: hides it from h9k project list, stops the dispatcher and every daemon sweep acting on it — reversible, nothing deleted, home directory untouched (Decisions Log #182)
h9k project remove <name> --purge [--reason <TEXT>] [--yes]   # archives (if not already) and schedules a permanent hard delete of the project's database footprint 24 hours out — the one exception to the platform's nothing-is-deleted doctrine. Refuses under the same task-state predicate a plain archive does; the confirmation names the scope in numbers (tasks, runs, ideas, epics) and the deadline before anything is scheduled. Visible while pending in h9k project list --include-archived and h9k project show; reactivating is refused until the purge is cancelled. A daemon sweep carries it out, on the next start if the deadline passed while the daemon was down (Decisions Log #185)
h9k project cancel-purge <name>   # ends a pending purge before it fires, leaving the project archived, never reactivated — the inverse of h9k project remove --purge (Decisions Log #185)
h9k project reactivate <name>   # undo h9k project remove: the project and its tasks are visible and live again — refused while a purge is pending, cancel it first (Decisions Log #182, #185)
h9k project rename <name> <NEW-NAME>   # change a project's name only; the id, home directory, repository, and every task/run/idea are untouched (Decisions Log #182)
h9k project pull <name> --since <global-sequence|all>   # ask this project's other members for history no automatic mechanism will ever fetch: a bound read on the ANSWERING node's own global sequence, or 'all' for everything it holds. For the established node the bootstrap can never help (it gates on no applied history at all) and a gap-fill never reaches; --since is required. Queues one project-wide events-request and returns, touching no git and no network; the daemon's next sweep sends it. Served from below the answering node's replication switch-on point, because an explicit ask is the opt-in that lifts it; a private task or idea is never served however far back the pull reaches (task a56cf16e, Decisions Log #236)
h9k project reconcile <name>   # ask every node of THIS OWNER's own fleet for everything it holds of this project, one node-addressed ask each, carrying the same explicit bound project pull --since all does. The daemon's sweep already asks each fleet sibling once per project on its own and re-asks once inside the outbox squash window, so this is the lever for a reconcile h9k status reports stalled, or for running the exchange again now. Reads this project's ledger chain live to learn the fleet (the same read project members does); everything after that is local, and the daemon's next sweep sends the asks (task 252bc5cf, Decisions Log #262)
h9k project set <name> --branch-template "{key}-{slug}"   # the team's branch convention; 'none' restores task/{shortid}-{slug} (Decisions Log #121); {key} is the linked Jira key, Linear identifier (ENG-123, case kept) or GitHub issue number
h9k project set <name> --linear <TEAM|none>   # bind a Linear team (the ENG in ENG-123), confirmed through the install's Linear connection first, and make Linear the project's ONE tracker: --from-jira/--from-issue, link-jira/link-issue, push-to-jira and write-jira --op create are refused, and so are --jira, --backlog github-issues|jira and --primary-tracker; --linear itself is refused while a Jira board, one of those backlog policies, or a primary tracker is set. Both judge the settings the command leaves, so one command can switch trackers. The first binding on a project still on the default branch template also sets {key}-{slug} (Linear links a pull request through the identifier in the branch name); --branch-template none undoes it, and changing or clearing the team leaves the template alone. A team setting, so every node reads it
h9k project set <name> --review-stage-composition <VALUE|default>   # which pre-PR review stages a run gets: full-pipeline (default), adversarial-only, conformance-only, skip-final-pass, none — also settable at node (h9k config set) and task (h9k task add/revise), task > project > node > default, frozen at each run's own dispatch; a value that removes a guarantee needs --accept-reduced-review (Decisions Log #129)
h9k project set <name> --auto-pr-review off|normal|first|now   # a GitHub reviewer assignment to this install's own login auto-starts a pr-review task. Default NORMAL for every project, new and existing; 'off' is an explicit opt-out. No request older than the project's own cutoff ever starts on its own (no backfill), every request is recorded and shown either way, and the state is printed at daemon start, in h9k status and in h9k project show (Decisions Log #34's amendment, #133, #161)
h9k project set <name> --auto-pr-review-here on|off   # THIS node only, never replicates: off keeps the node recording review requests and mentions for the project but mints no pr-review task and dispatches no follow-up lap there, while the team --auto-pr-review speed still governs every other node. Default on; printed beside the team speed at daemon start, in h9k status and in h9k project show
h9k project set <name> --design-review-drive on|off   # whether the DESIGNER persona's review may stand this project's product up and drive it through browser automation, or reads the diff and the design files alone (idea b9b09779 piece 3, Decisions Log #249). Default ON, and h9k project show prints it with its origin (explicit or default) exactly as it does auto-pr-review, for the same Decisions Log #161 reason: with a default of on, a stored 'off' a reader could take for the platform's own initial state is how a setting goes unnoticed. Driving ALSO needs a run skill on this project's ledger — with none there is nothing that says how to stand the product up, so the review is static whatever this setting says, and the report names which of the two reasons applied. The QA persona's own --qa-review-drive below is the same setting with the opposite default, OFF
h9k project set <name> --qa-review-drive on|off   # whether a QA-persona review of a pull request here may LAUNCH the running product and drive it through browser automation. Default OFF: the QA review reads the diff, builds its blast-radius map, and runs the project's end-to-end tests on the review checkout, and any verdict that needs the running product becomes a human walk-through it writes out step by step. 'on' lets that session start the product from the run skill on the project's ledger, on an ephemeral port it reports and tears down, drive the changed flows, and put each screenshot beside the finding it supports; the report then carries a Driven section naming the flows walked. A project with NO run skill drives nothing whatever this says, because there is nothing to launch it with. h9k project show prints the value and whether it was chosen or is the default. The designer's --design-review-drive above is the same setting with the opposite default, ON (idea b9b09779 piece 2, Decisions Log #253)
h9k project set <name> --max-parallel-tasks <N|default>   # this project's own ceiling in TASK RUNS, enforced by the dispatcher: a ceiling never a reservation, 0 pauses the project (held even on an idle node, and nothing but a human raises it), 'default' clears it so the node ceiling alone decides; takes effect next dispatch cycle, no restart. --max-parallel is a quiet alias; the old session-denominated value it used to record is retired, not converted (Decisions Log #140)
h9k project set <name> --priority high|normal|low|default   # which tier this project's ready work competes in for a FREE dispatch slot. Default normal, and free slots rotate: the eligible project longest unserved wins the next one; which of its own tasks takes it is decided by rank then oldest assignment, a follow-up lap past its first pull request outranking a retry or hand-back outranking a plain first claim (nothing to set — Decisions Log #188). 'high' is focus — wins every free slot over lower tiers while it has ready work and RELEASES ITSELF when its queue drains, which is the opposite of the sticky --max-parallel-tasks 0 pause. 'default' is the clearing word, restoring normal. Nothing preempts; every claim logs why that project won (Decisions Log #141)
h9k project set <name> --claim-gate off|tracker-assignee   # a task linked to a Jira card, GitHub issue, or Linear issue is claimed on this install only while the tracker shows that item assigned to this install's own identity; default off (Decisions Log #142)
h9k project set <name> --merge-method rebase|semi-linear   # how the daemon's pre-approved merge lands a pull request, a team setting; rebase is the default, semi-linear merges with a merge commit only once the head contains the base tip and parks a behind branch naming h9k pr resolve <task> --rebase
h9k project set <name> --take-policy auto|ask   # who answers a member's cooperative claim request (h9k task take with no --force): auto (default) has the asked node grant on receipt when no run of the task is live there (queued runs, now-speed launches, mention follow-up laps and h9k pr review laps all count), or refuse naming the run's start time, or refuse while an h9k pr review lap is open on the task; ask parks it for that node's own human, answered with h9k task grant/refuse (idea 202383dc, item 5). The asked node is the ledger holder, or, for a pr-review claimed at the now speed, the node its current run is on, or, for a teammate's Queued pr-review no node holds, the node it is placed on; a Queued task placed on a sibling of your own fleet that no node holds moves without asking when it has a ledger record, and otherwise the placed node hands it over on receipt under either policy unless it already claimed it. A granted review runs again from the start on the asking node
h9k project set <name> --take-timeout <minutes|default>   # how long a cooperative take request waits for an answer before h9k task take names --force as the way on; default 30 minutes, 'default' clears an override back to it (idea 202383dc, item 5)
h9k project set <name> --close-linked-issue on-closeout|never|when-all-tasks-close|default   # whether true closeout closes a task's linked GitHub issue, and when; default when-all-tasks-close waits for every task linked to the same issue to close out or be abandoned, decided fresh at the last one — a task overrides it at publish/revise, --never-close-labels forces never for a labeled issue, Jira untouched (Decisions Log #154)
h9k project set <name> --require-challenge on|off   # whether h9k task publish refuses a draft with no usable challenge verdict (h9k task challenge); reads ON for a project that recorded no value, and h9k project show prints the value and whether it was chosen or is the default
h9k project set <name> --feedback-step on|off        # whether the project's tasks take the feedback step: a task with blockers is held Blocked at its release point while the daemon checks the notes its blockers left against it (released, or refined, challenged once and queued again, or parked for a person); off by default, a team setting; h9k project show prints it
h9k project set <name> --writing-conventions "<TEXT>"   # how prose an agent composes for people has to read here, pasted verbatim into every prompt that asks a session to write something posted under the owner's login (PR title and body, a review-feedback lap's summary comment and thread replies, the note a review lap drafts for h9k pr approve / request-changes, an attended session's commit messages). The two mechanically checkable rules are re-checked immediately before the platform posts: an em dash is rewritten by context, an attribution line is dropped, an attribution welded into a sentence is not posted at all. A run never fails over a convention miss. 'default' restores the platform text (no em dashes, full sentences, no AI attribution)
h9k project set <name> --orchestrator-feed actionable|transitions|everything   # how much of this project's own history h9k orchestrator feed hands an orchestrator window. Three nested bands: actionable is only what somebody is owed (parks and disputes, gate and run failures, a merge that stays failed, daemon trouble, a reply to a pull request review you left, and any message from a person or another node's window), transitions (the default) adds task state changes, ideas logged or updated, and claims or takeovers involving another node, and everything adds a run's own phase changes. A message from a person is admitted at every band. The band decides what the feed shows, never what the platform records (#241)
h9k orchestrator feed --project <name> [--drain] [--since <TIME>]   # what happened while no window was live: everything past this project's own feed cursor that its band admits, oldest first, grouped by task, each as one plain line the feed's own table of event type to wording composes for it. Not a second store — a cursor over this node's own event log plus a filter, so nothing is buffered and nothing is lost by not reading it. A teammate's replicated activity on a task your owner root may not act on is left out at every band (a take request, refusal or release you are a party to stays), and another owner abandoning or resolving one of your own tasks is shown at every band as an urgent item naming who did it and why. A plain read is repeatable; --drain is the explicit "I have read these" that moves the cursor; --since (45m, 6h, 3d, 2w, or an instant) reads history and never moves it, and the two flags are refused together (#241)
h9k project set <name> --verify-gate-filter <NAME=FILTER|none>   # marks an already-configured --verify gate host-coupled: the daemon only runs it at a run's first verification and its final full pass, serializes it against every other host-coupled gate on the node (h9k task show reports the wait as the run's own phase, never a failure), and skips it on every intermediate review-cycle pass in between, so the ordinary gates stay free of tests that touch git, the process table, the toolchain, or Docker. FILTER is the dotnet test --filter expression injected into that gate's own command when it runs; 'none' clears the designation; at most one gate is host-coupled at a time (task: host-coupled tests run in their own gate once per task, never in parallel with another run's copy — #225)
h9k project prompt-addendum set <name> <builder> --file <path> [--over-cap "<reason>"]   # replaces the whole addendum for one shipped prompt builder (work, review-lap, agent, mention-follow-up); recorded as an event only — the daemon alone writes it to the ledger — with who and when; past the 4000-character cap this refuses naming the cap and the size unless --over-cap states why to keep it (PLACEHOLDER-503a7acf)
h9k project prompt-addendum show <name> <builder>   # prints one builder's own addendum exactly as this node's event stream last recorded it (PLACEHOLDER-503a7acf)
h9k project prompt-addendum list <name>   # every builder this project could address, and whether it currently has an addendum (PLACEHOLDER-503a7acf)
h9k project prompt-addendum remove <name> <builder>   # clears a builder's addendum; the daemon deletes it from the ledger on its next sweep (PLACEHOLDER-503a7acf)
h9k project set <name> --discover-run-skill   # ask the daemon to (re)discover how this project is stood up locally; h9k project add asks once at registration, this is how you ask again after the repository's launch story changed or an earlier discovery failed. Records only the ask; the daemon surveys the repository and dispatches a read-only session on its next run-skill sweep (#246)
h9k project run-skill show <name>   # print this project's run skill as this node's stream last recorded it, with who composed it, when, and against which commit; a project with none says what it is waiting on (#246)
h9k project run-skill set <name> --file <path> --shape pointer|full-text|none-discoverable [--against-commit <SHA>]   # replace the run skill by hand, through the same event a discovery session's answer comes back through; the file must carry all six shared sections and the shape line is written for you (#246)
h9k owner show [<owner>]     # one owner: identity (root fingerprint once established, else this install's local Guid), the projects registered to them, and every standing preference their work runs by. Omit the argument when this platform has one owner
h9k owner set [<owner>] --rerequest-review on|off|default   # whether closeout asks a pull request's reviewers for another pass once a fix follow-up pushed (Decisions Log #62). A project setting outranks this; the node default (DaemonOptions.DefaultReviewRerequest, off) sits under both
h9k owner set [<owner>] --voice-skill <NAME> | --clear-voice-skill   # the skill this owner WRITES IN, by name. Every prompt seam where a session composes text a human reads as the owner's (a pull request description, a review-thread reply, a commit message, a posted review finding, a drafted reply to a GitHub mention) then tells that session to load the skill and its matching context first: contexts/code-review.md for prose the session posts, contexts/explainer.md for a draft the owner reads and decides on. The skill is the owner's own — referenced by name, never copied into a project, a prompt template, or the platform — so the name must already be a skill directory in the owner's user skills (~/.claude/skills/<NAME>) or in a project home's skills/; a name in neither is refused naming both paths. Structure authority does not move: the repository's own PR-description rule and the project's --writing-conventions still decide the shape, the voice skill decides only the prose. --clear-voice-skill forgets it, and every seam then renders as it does for an owner who never named one
h9k owner set [<owner>] --persona engineer|qa|designer [--persona ...] | --clear-personas   # the review personas this member holds — the lens they review somebody else's pull request through (idea b9b09779, Decisions Log #239). A pull request assigned to them mints the same pr-review task it always has, and that task runs one review session per declared persona on its single worktree and branch, each with its own transcript and findings file, reported in one findings report sectioned engineer, QA, designer. The set is FIXED — each persona maps to its own prompt and criteria in the platform's persona registry, so there is no free-text persona and an unrecognized word is refused naming the set. --persona is repeatable and REPLACES the whole declaration rather than adding to it: pass every persona the member holds in one command. Declaring none is the ordinary case and reads as the engineer's review (code, logic, functionality: today's pull-request review, unchanged), so nothing changes for anyone who never passes this; --clear-personas goes back to that. All three prompts are registered, so a declaration always runs the review it asked for; a persona added to the set before its own prompt exists is named in the findings report and in h9k task show as skipped rather than silently ignored, and a member who declared ONLY unregistered personas gets the engineer’s review in their place (recorded, and said plainly in the report) rather than an unreviewed pull request. h9k owner show prints the declaration; h9k task show on the pr-review task prints which personas ran, which reports are in, and which session failed
h9k task list --project <name> --state <state>   # browse live and done tasks, newest first (--all, --limit, --include-archived, --epic). Your own work by default: a teammate's task is held back and the footer counts it; --everyone shows them, and --state teammates selects only them
h9k task next <id>   # READ-ONLY, plain text, no agent call: where the task stands, who moves next (you, the platform, a running agent, or GitHub), and the exact command that moves it. It composes the row h9k status shows (so the needs-you lever reads the same on both screens), the pre-dispatch next step and Failed's three exits that h9k task show prints, the review loop's next step for a run under review, the choices at an interactive park (picked from the boundary the run parked from), and, for a task whose pull request is open, the run state closeout last recorded with what it carries and when it was recorded (closeout records a change, not every poll). A teammate's task names its owner and no command. The task anchor a driving session gets has it run this before every move
h9k task show <id>   # one task in full. Its Passage section includes one row saying who ran each phase, computed on read so it covers every stream with no backfill: a run is held by a person when it carries the self-claim sentinel and is not a deliberate headless start (an h9k task start run is automatic, an h9k task drive claim is by hand), a gate recorded before that run's session completed was run by hand with h9k task verify, a delegation makes the build and those gates delegated, the daemon's own gates and review cycles are automatic, and a pull request opened under h9k task skip-to-pr is by hand with each skipped phase read as skipped. A hand fix (h9k review fixed) is named inside its automatic review cycle, the hand-off points (h9k pr resolve, h9k task handback) are named, consecutive phases of one class read together, and a pr-review task gets no such row
h9k task pull <task-id> [--project <PROJECT>] [--again]   # ask this project's other members for one task's whole event stream by id, with no linked tracker item needed — the deliberate twin of the broadcast h9k task add --from-issue already queues when the ledger names a task this node does not hold. Takes the full id, the short id off a board row or a branch name (resolved against this project's ledger records, which is also what defaults --project to the project naming the task), or a run's own stream id; an id naming some other kind of stream is refused, and so is a task or run stream this node holds only the tail of, which no ask can repair. Queues one project-wide events-request and returns, touching git only for that ledger read; the answer carries the task's run streams as well, so a pulled task whose runs finished reads Done rather than Delivered, and any blocked-by or stacked-on dependency whose stream is not here is asked for automatically as the task lands. A request a peer has declined or answered is closed rather than in flight, so a re-run asks again and says so, and h9k status names which node declined it and when; one genuinely still outstanding is reported as such and cleared only by --again, which is also the only way to clear a request minted before v0.10.5. Served from below the answering node's replication switch-on point, since an explicit ask lifts it; a private task is never served (task a56cf16e, Decisions Log #236, #258)
h9k status [--everyone]    # the attention pane: state, phase, and attention on every row of YOUR work (a task this node's owner root may act on, or has asked to take). A teammate's task is counted in no band and the header says once how many it is holding back; --everyone lists them as a Teammates band that names each owner and carries no cause, phase or lever. Also this node's own identity, unread message count, and any ignored message sender, every outstanding event catch-up request, every one a decline closed in the last 24 hours (naming the node and time), and how many streams this node holds the tail of
h9k idea add "<text>"        # capture an idea; discovery starts, a project is optional
h9k epic add --project <name> --title "<name>"    # name a first-class grouping of tasks (Decisions Log #100)
h9k connection list          # every external account this install can reach, and where its credential lives
h9k owner show [<owner>]     # this owner's own record, including its linked accounts as its GitHub connections (login and GitHub's own numeric id, or 'unconfirmed' when gh has never answered for it) — an identity holds a list of accounts, so more than one shows if more than one is registered (idea 202383dc, A2b, §16 #197)
```

The board answers four questions with three surfaces (Decisions Log #66). **State** is the
lifecycle in eight words: Draft, Published, Working, Delivered, Waiting, Done, Failed, Archived — Waiting being a pr-review task whose posted review is waiting on its author (Decisions Log #160).
**Delivered** is pushed-with-the-merge-not-yet-observed, and **Done** renders only at true
closeout, which is the same bar the dependency rule uses. **Phase** is the line under a live row,
composed from the run's records plus an observation of the recorded process - it never claims a
session is doing something without seeing the process, and says "liveness not observed here" when
it cannot. **Attention** is needs-you or not, with the one-line cause and the command that clears
it. The run vocabulary (Running, UnderReview, AwaitingReview, ChecksFailing, …) is the phase
line's material and never appears in the Status column; `--state` still selects on it (as
`run-failed` for the one word the lifecycle vocabulary already owns).

**Every project owns a home directory** (Decisions Log #76), `~/.hall9k/projects/<name>` unless
the project says otherwise, in the same shape on every machine:

```
<home>/
├── AGENTS.md   generated from the project's facts; a render, never hand-maintained
├── repo/       <name>.git (bare clone) · dev/ (a worktree on the primary branch) · wt-*/
├── ideas/
├── tasks/      _archive/ holds terminal tasks (closed out or abandoned); moved back if reopened
├── skills/     plain markdown skill docs, seeded from the install's canonical set
└── .claude/    generated Claude Code plumbing: skills/ symlinked into skills/, never copied
```

Creating it is a recipe, not an agent: `h9k project add` and `h9k project init` do the
directories, the bare clone with its fetch refspec corrected, the `dev/` worktree, the skill
seeding and the render, all in platform code and all idempotent. Re-running it is also how a
home catches up: `repo/dev` is fetched and fast-forwarded, and the step says whether it moved,
was already current, or was left alone because local changes blocked it. `h9k install` publishes
the canonical skill set to `~/.hall9k/skills`, and a project's `skills/` links into it, so updating
the platform updates every project's platform skills in one move. **The location is a setting;
the shape is the contract**, which is what lets the dispatcher hand a session paths instead of
sending it hunting.

Every task owns a directory under `tasks/` named `<shortid>-<slug>` from its objective, holding
`task.md` (the readiness contract — frontmatter plus the agent context as prose, the same format
`h9k task add/revise --file` reads) and a `workspace/` for whatever refinement accumulates beside
it; an idea with a project renders the same shape under `ideas/` (backlog 48). Drafts render
exactly like published tasks — the browsing surface is where the thinking lives. **The render is
one-way and daemon-driven**, a sweep over the store's current state rather than a per-event
handler (the same shape `DispatchLoop` and `CardPublicationLoop` already use): the daemon rewrites
a file only when its rendered content actually changed, and the first sweep after start is the
same reconciliation pass that backfills a home created after tasks existed. A human edits the file
and applies it back through the existing gate — `h9k task revise <id> --file <path>`, or
`h9k idea revise <id> "<text>"` (ideas have no `--file` form) — the store decides what happened,
never the file. An idea with no project yet has nowhere to render into, so it stays in its global
discovery workspace until assigned. Where that workspace lives is decided once, at capture, and
never changes after (backlog 49): an idea captured with a project whose home already exists gets
its workspace under that home from the start; an idea captured with no project, or with a project
that has no home yet, keeps its workspace at the global location permanently, even once it is
later assigned to a project — assignment never retroactively relocates an already-materialised
workspace. The hall9k project's own move into its default home landed as that cutover chore
(backlog 52): the project home at `~/.hall9k/projects/hall9k` is canonical, and this repository is
worked from its `repo/dev` worktree.

**The platform knows whether an orchestrator window is live for a project on this node**
(Decisions Log #237, idea 89471598). A window declares itself at launch with
`h9k orchestrator register --project <name> --session <session-name> --pid <pid> [--cli claude-code]
[--replace]`, which the launch anchor calls as its own first start-up step, and drops the claim
with `h9k orchestrator deregister --project <name> --pid <pid>`, which the recipe's restart and
close steps call; a window drops its own claim and only its own, so a registration another window
holds is reported and left standing. Presence is declared rather than discovered because no registry can answer it: Claude
Code's own session registry cannot tell the orchestrator window from the discovery, refinement,
and planning sessions running in the same project home, and another vendor's CLI may keep none at
all, so liveness is checked against the process id alone. Registering the same session again is a
no-op; a second live orchestrator for the same project on this node is refused naming the live
one, and `--replace` takes it over, recording it as shut down first. The daemon's own presence
sweep records a registered window whose process is gone as lost, with the time it noticed.
`h9k orchestrator status [--project <name>]` and the `h9k status` header both print the same
line: the live window's session name, CLI, process id and age, or "none live" with the last
shutdown or loss time. The feed courier that acts on it, spawning only while a window is up
(idea 89471598, piece 3), delivers the project's own undrained feed items to that window and
exits — a short-lived session on its own model role (`h9k config set --model-courier <model>`,
floored at `claude-sonnet-5-5` rather than the platform default; the lesson picker runs on the courier's
model and effort too, so `--model-courier` and `--effort-courier` move both), batched behind a per-project wait
(`h9k project set <name> --courier-max-wait <seconds>`) that an urgent item bypasses.

**A draft's independent challenge is a platform feature, not a launch line a window runs by hand**
(`h9k task challenge <id>`). It has its own model role: `h9k config set --model-challenge <model>` and
`--effort-challenge <low|medium|high|xhigh>`, floored at `claude-opus-5-5[1m]` and `high` whatever the node's
default model, node-wide effort, or other roles say; a draft's own model or effort does not move it, and a
project's own `--model` and `--effort` win as they do for the courier. `h9k config show` prints the value in
force and where it came from. A challenge holds no run slot (the daemon runs one at a time per node, bounded by
`ChallengeTimeout`, thirty minutes). Its spend lands in `h9k status` and `h9k config show` under the model it ran
on, and the session count in `h9k task show` includes it.

**A plan carries drafts to Published** (`h9k plan start <draft> [<draft>...]`). It records a plan on a stream of
its own, node-scoped so it never leaves the node it was started on, and returns without waiting; the daemon on that node
runs one headless refinement session per draft, has it challenged (the same request, session, verdict, and failure
list as `h9k task challenge`), applies the verdict (publish as revised gets one apply session and no second challenge;
do not publish gets a session that answers the verdict and then a new challenge), and when every draft is ready publishes
each as `h9k task publish --no-queue` would, by running the installed `h9k` as a child process, so the challenge gate, the
tracker item, and the ledger record happen as by hand. The daemon option `PlanRoundCap` (default 2) is the whole cap: one
round is one challenge of one draft, and only `h9k plan resume` after rounds exhausted, or a new plan, grants more. The
plan parks, naming the draft, for one of: rounds exhausted, question, split proposed, verdict not applied, draft changed,
revision refused, session failed, challenge failed, or publish refused; while parked no new session starts for any of its drafts.
A refinement session that judges its draft should split ends its report with `REFINEMENT: split` followed directly by two or
more `TASK: <objective>` lines, the increments in order, and writes no revision; the plan parks as split proposed, `h9k plan
show` lists the increments (read from the report now), and `h9k status` offers `h9k plan split accept <plan> [--draft <d>]
[--no-existing-item|--untracked]` beside `h9k plan resume`. The accept makes the draft's objective the first increment and cuts
each later one as a new draft of the same plan (the original's type, epic, idea, and context; blocked by and stacked on the one
before it), each refined and challenged on its own; keeping the draft as one task is a decision in its `journal.md` and a resume.
A lineage splits once per plan, and a draft typed Refactor or Chore, or a feedback step's, never splits: such a split parks as a
question. A split whose increments copy another member project's task text parks as revision refused. `h9k plan
show <plan>` prints the state and, per draft, phase, round, latest outcome, and where the latest report is, with the reason,
the way forward, and where to read the rest for a park; `h9k plan list [--project <p>] [--all]` lists plans;
`h9k plan resume <plan>` re-runs the step that parked; `h9k plan cancel <plan> --reason "<why>"` ends a live plan, stops its
session without applying anything, and leaves the drafts as Drafts. Publishing or abandoning a parked draft by hand
answers its park. `plan start` is refused before any session starts for a draft that is not a plain Draft, is a pr-review
task or a spike, is in a live plan, has a challenge or refinement requested or running, or belongs to a different project;
for an archived project, one with no working checkout, or one without skip-permissions; for a draft whose context still
carries an adopted item's quoted description or the notice that its idea's workspace holds a tracker item (replace it with
`h9k task revise --context`, and read the objective too); and, where a publish would ask for one, without
`--no-existing-item` or `--untracked` (recorded on the plan with who gave it). `--at challenge` starts a draft at
challenge. A plan's sessions hold no slot against the node's run ceiling or the project's: the node runs one refinement
session at a time on a loop of its own, bounded by `PlanRefinementTimeout` (thirty minutes), and a plan starts no session
and requests no challenge while the node's launch hold stands, its spend budget is spent, or the project's max parallel
tasks is 0 (`h9k plan show` says which). Its model is the project's `--model`, then `--model-refinement`, then the node's
default, and its effort the project's `--effort`, `--effort-refinement`, then the node-wide `--effort`; a draft's own
model or effort does not move it. Its spend lands in `h9k status` and `h9k config show` under the model it ran on. A parked
plan is listed under Needs you in `h9k status` and reaches the project's orchestrator feed urgently; a plan's end arrives as an
ordinary item. A dispatched session may run `h9k plan show` and `h9k plan list` and nothing else under `h9k plan`.

**A plan can start from an idea** (`h9k plan start --idea <idea>`; no draft ids, `--at`, or attestation with it). It records a
plan in discovery with no drafts and returns; the daemon on that node runs one headless discovery session (the same
one-at-a-time loop, `PlanRefinementTimeout`, launch hold, spend budget, and max-parallel rules as a refinement session, no
ceiling slot; model and effort from the refinement role, so `--model-refinement` and `--effort-refinement` cover both). It is
refused before any session starts for anyone but the idea's assignee (or its creator when nobody holds it), with no override;
for an idea that is not Captured, has no project this node holds, has no workspace directory on this node (start it on the
node that captured the idea), or is already in a live plan here; for an archived or purge-scheduled project, one with no
working checkout, or one without skip-permissions; and for an idea that carries a tracker link, whatever its note says (cut a
draft by hand with `h9k task add --from-idea`, put its context in your own words with `h9k task revise --context`, and
`h9k plan start` that draft). The session cuts no draft and decides nothing about the idea; `h9k task add`, `h9k idea
revise|promote|conclude|archive`, and every `h9k plan` write are refused inside it. Its report ends with a closing block:
`DISCOVERY: pursue` and one or more `TASK: <objective>` lines, or `DISCOVERY: stop` and no `TASK:` line (emphasis and a
trailing period are forgiven; anything else is unreadable and parks the plan as session failed). The daemon copies a readable
report to `discovery-<plan short id>.md` in the idea's workspace, and the plan parks with the reason `gate`, holding no session
and no slot, with no time limit. `h9k status` lists it under Needs you; `h9k plan show` reads the file now and prints pursue or
stop, the proposed objectives, the report's path, and a line to paste to resume the discovery session. `h9k plan resume` is
refused at the gate (after a failed session it runs discovery again). The two answers:
`h9k plan pursue <plan> [--epic-title "<t>"] [--no-existing-item|--untracked]` reads the report from the workspace at that
moment (an edit counts) and in one save cuts a draft per `TASK` line (what `h9k task add --from-idea <idea> --objective "…"`
would create, with a context that also names the idea and the report's file name) and moves the plan to refinement, after which only an accepted split adds drafts (`--epic-title "<t>"` groups two or more of them under one epic: in a project
that belongs to an open solution it is a solution epic made as `h9k epic add` makes it, a copy in each member this node holds sharing one key
with the drafts in this project's copy, refused where `h9k epic add` would refuse; in a project in no open solution it is one plain epic); and
`h9k plan stop <plan> --reason "<why>"` ends it as Stopped, a normal ending that leaves the idea Captured. `h9k plan cancel` before
drafts exist stops the session, copies nothing, and leaves the idea as it was. Concluding or archiving the idea is never a plan's
act.

**The same bare repo also carries a hidden ledger** (Decisions Log #189, idea
202383dc), a set of
git refs under `refs/hall9k/` that GitHub never shows and branch protection never sees (both match
`refs/heads/*`/`refs/tags/*` only): small files, one writer per path, history nobody merges into
anything. `ILedger`/`GitLedger` (`Hall9k.Connectors.Ledger`) read and write a file at a path in a
named ref by git plumbing alone — no worktree, no hand edits — fetching and pushing with an
explicit, single-ref refspec built from the caller's own ref name, gated by `LedgerRefRegistry`,
the one place every ref this platform ever touches under that namespace is named; an ordinary
`git fetch origin` never brings one down, and nothing uses a `refs/hall9k/` ref this registry does
not already know about. A write is conditional on the
blob the caller last read there (`Conflict` comes back rather than clobbering someone else's), and
every commit is signed per invocation once a caller has a key. `ReadAllAsync` reads every file
under a path prefix inside one ref's tree, for a caller keyed on something other than the path
itself — a task record's own path is its task id, but adoption is only ever handed the tracker
reference, so finding one that way means reading every record rather than one already-known path.
`refs/hall9k/ledger/records` and the `refs/hall9k/messages/<node-id>` prefix are the first two
registered refs; the messages prefix is the node-to-node message transport (idea 202383dc,
A2a/M1a/M1b), one outbox ref per node, each envelope a versioned JSON file signed by that node's
own key.

**A task's record lives there too** (idea 202383dc, A3a): `records/<task-id>.yaml` on
`refs/hall9k/ledger/records`, one file per task, keyed by task id because ids are the same on
every node (Brian, 2026-09-13) — a tracker key differs per provider and is absent for a task with
no tracker item at all. `Hall9k.Cli.Commands.TaskRecordPublication.WriteAsync` is the one writer,
called from `h9k task publish` and `h9k task revise`: it composes the record fresh from the
task's current state every time (a projection, never the event log) and carries through, unchanged,
whatever holder block the record already had — that block is the claim lock, A3b, and it is now
built. The record carries the readiness contract, the agent context, the caps this task
overrode, its external reference (absent when the task has none), its dependencies and its epic by
task id, and where it was published from (node, owner root fingerprint, branch, when). A task
adopted from elsewhere (`task.Origin is not null`) never writes its own copy of the origin's
record. The GitHub issue's own body carries none of this any more — the collapsed record block
this used to be written into is retired; the issue keeps only its human text and, when criteria
change, its acceptance-criteria checklist. `h9k task add --from-issue`/`--from-jira` on an item
the local store already holds by external reference is refused exactly as it always was; new is
`TaskRecordAdoption.LocateAsync`, which the same command falls back to when that lookup misses —
scanning the ledger's own records for one naming the reference, for the node still catching up on
replication. A record naming a task id this store already holds reports that task and creates
nothing (a second route to the same "already adopted" refusal); one naming a task id this store
does not hold yet reports the task as published elsewhere and creates nothing rather than
fabricating a copy from the record's own fields — the events-request that actually catches the
stream up is event catch-up's own job (idea 202383dc, task 9408d525). An item with no record
anywhere and no local task adopts exactly as it always did: title to objective, body to context,
criteria typed by hand.

**The record's holder block is the claim lock** (idea 202383dc, A3b): the ledger record's own
holder — owner root fingerprint, node id, node name, since — is the truth about who has a task,
independent of and more durable than the local `Claimed` state. `DispatchEngine`'s claim path
(`Hall9k.Connectors.WorkItems.TaskLedgerHolder.TryClaimAsync`) reads the record and, when the
holder is empty (or already this node's own — an ordinary automatic-follow-up reclaim), writes it
as a conditional write through A1 *before* `TaskClaimed` is ever built or appended; a rejected push
re-reads and re-decides, a holder that names another node stands the claim down (the task stays
Queued, and a `TaskHolderClaimHold` names that holder and time — the identical fact a replicated
claim's own HeldElsewhere rendering shows), and a write that cannot complete at all — a fetch,
push, signing, or read failure — holds the task the same way, for every project, with no exemption
setting. A task with no ledger record yet (never published, or not replicated here) is not a
failure; there is nothing to guard, so the claim proceeds exactly as before this feature existed.
The project's `tracker-assignee` claim gate, when set, still reads the tracker first, exactly as
it always has — the ledger write only ever runs after that check passes, so a gated project's
tracker assignee and its ledger holder always agree; `Off` never consults the tracker on claim at
all. On every successful claim this install also mirrors its own identity onto the tracker
assignee, best effort, through the identical unassigned-only write `h9k task queue --take` uses —
invoked independent of the project's own configured gate, so it runs even for a project whose gate
is `Off`; a mirror failure is logged and never fails the claim, and leaves a
`TaskTrackerAssignMirrorPending` row for the daemon's own lease sweep to retry rather than waiting
on the next holder change to re-evaluate it. The release half covers a give-back and nothing
else: `h9k task abandon`, lease expiry on a project with the claim gate off, and `h9k task
release` of a ledger holder (not the release of an interactive claim) each clear this install's
own identity off the linked item too, and a mirror failure there leaves the matching
`TaskTrackerReleaseMirrorPending` row for the daemon's lease sweep to retry, while the ledger's own
release lands regardless, on either half's failure. True completion clears nothing: a finished
item keeps its assignee, and the sweep drops a pending release row without calling the tracker
once its task is Done (a task reads Done from the moment its pull request opens, on whichever node
holds the row). The accepted cost is that a clear which fails during `h9k task release` on a Done
task is dropped rather than retried. So the assignee follows a claim and a give-back, and on a
gated project a different install's later claim on a finished item is held until a person
reassigns it in the tracker.

Release — clearing the holder back to empty by the same conditional write, with a
`TaskHolderReleased` event on the task's own stream — happens at the task's true completion (the
merge/closeout that actually concludes it, not the earlier `TaskCompleted` that only opens the
pull request), at `h9k task abandon`, at the sweep that finds a task whose holder is still
this node but whose lease and run are both gone (lease expiry), at the same sweep when the task
is Queued and placed on another node and this node has no lease or live run for it (a task moved
off this node after a failure, which the placed node then claims on its own next sweep), and at an
explicit `h9k task release <id>` on a task this node still names itself the holder of but that is
not `TaskState.Claimed`, in any other state. Done or Blocked with an open pull request is the
ordinary window, since the holder is released only at true completion, abandonment, or lease
expiry, never at the earlier `TaskCompleted`. That release never touches the
interactive-claim machinery `h9k task release` otherwise runs (a task in that window was never an
interactive claim to begin with — `TaskAggregate.IsInteractiveClaim` was never set), and never
reaches a *foreign* holder: a task this node does not hold refuses exactly as it always has. A
task still `TaskState.Claimed` — an active headless run, or a live interactive session — refuses
release through the ordinary interactive-claim guard below, unchanged. A ledger write that cannot
complete at any of these moments leaves a `TaskHolderReleasePending` row for the next sweep to
retry, so the release is durable even when the git push it needs is temporarily unreachable.
Closeout, review re-request, merge, and follow-up dispatch (`CloseoutEngine.InspectAndActAsync`)
all act on a produced run only while this node still names itself as `TaskAggregate.HolderNodeId`
— a run whose task has since been held elsewhere is skipped before any network call, its record
left open for whichever node does hold it; the interactive/deliberate self-claim sentinel
(`Guid.Empty`, `h9k task drive`/`h9k task start`) is never treated as held elsewhere, since it is
inherently single-node and the ledger never carries a holder write for one at all.

**A claim resumes work another node started** (idea 202383dc, piece C's residual): once a
release (any of the levers above) hands a Queued task to a node other than the one whose run last
touched it, `ForeignResumeBranchResolver.ResolveAsync` reads that task's latest run — replicated
here exactly as readily as one this node dispatched itself — and, when it was dispatched by a real
node other than this one, hands its branch to the claim as `ResumesBranch`. Shared by all three
doors a claim can arrive through: `DispatchEngine.TryClaimAsync` (the daemon's own headless claim),
and `h9k task drive`/`h9k task start` (an interactive or deliberate claim, each calling the resolver
with the `Guid.Empty` sentinel in place of a real node id, since every real node's own latest run is
foreign to a human's own claim). Applied onto
`TaskAggregate.RetryBranch` exactly as a human-requested `h9k task retry` or `h9k task handback`
already lands one, so the next launch resumes it through the identical `RetryBranch` path, fetches
first, and dispatches the resuming prompt — no branch of its own on the claim, no new lever to
learn. The one difference from an ordinary retry: a branch gone from both this node's own copy and
origin fails the run loudly, by name, rather than quietly starting clean the way an ordinary
retry's missing branch does — silently cutting a fresh branch here would abandon a foreign node's
own work rather than surfacing that it is gone.

**A holder can leave a handoff note for whoever holds this task next** (idea 202383dc, item 3) —
`h9k task handoff <id> --text "<note>"` or `--file <path>`: what is done, what is half done, what
to watch, for work still in flight. Not `RunHandoffRecorded`, the closeout handoff a merge hands a
dependent task (Decisions Log #36, appended only at true closeout); this is a task-stream event
(`TaskHandoffNoted`) appended by whoever `TaskAggregate.HolderNodeId` currently names, refused on
any other node with the actual holder named. The note is capped
(`TaskDecider.MaxHandoffNoteLength`, the same bound a run's own closeout handoff holds itself to)
so it never grows the ledger record without limit. The event's own author (owner root fingerprint,
node) and time mirror onto `TaskAggregate.HandoffNote`/`HandoffNoteAuthorOwnerRootFingerprint`/
`HandoffNoteAuthorNodeId`/`HandoffNoteAt`, and `TaskRecordPublication` composes the ledger record's
own `TaskRecordHandoffNote` field from those the same way it composes every other field — unlike
`TaskRecordHolder`, which the writer only ever carries through unchanged. `h9k task show` prints
it, and a `handoff`-kind message envelope (to the project, or `--to <owner>`) queues alongside the
event purely as a nudge — its body carries no copy of the note, and nothing but `h9k status`'s own
unread-message count reads it. The next holder's first run that resumes a foreign node's branch
(`TaskDetails.RetryBranchResumesForeignNode`, above) opens with the note ahead of the work prompt's
own agent context (`WorkPromptBuilder.Build`).

**An owner-role member can take a task from an absent holder** (idea 202383dc, item 4) —
`h9k task take <id> --force --reason "<why>"`: owner-role required (the identical gate `h9k
project member remove`/`h9k project invite` already apply, checked against the task's own
project chain). Absence is never detected — presence detection is dead, never parked — so the
command prints the evidence it has (the current holder, since when, and how far into that node's
own outbox this node has actually read, with when it got there — the `EventReplicationInboxCursor`
this node keeps for that sender in the task's own project, which records every envelope inspected
here whatever it turned out to carry) and proceeds on the operator's own judgment. A gated
project's own tracker take (`TrackerClaimCheck.TakeOrRefuseAsync`) runs first; its refusal stops
the override outright, before the ledger holder is ever touched, with the tracker's own sentence.
The ledger write itself (`TaskLedgerHolder.TryOverrideAsync`) is a conditional write through A1
against whatever holder this command's own first read found: two overriders racing the same task
never both land — the second one's own compare-and-swap conflicts, re-reads, and reports back
whoever actually won, rather than either one racing to overwrite the other. `TaskHolderTakenOver`
(one task-stream event, travels) then jumps the ledger and task-stream holder straight to the
taker's own node, reassigns `AssignedOwnerId` to the taker's own owner (Decisions Log #34's claim
guard reads it), and lands the task back on Queued (or Blocked, if a dependency is still open) —
the same give-the-claim-back shape `TaskRequeued` gives an ordinary release, folded into one event
here because neither `TaskRequeued` nor `TaskAssigned`'s own guards accept a task still mid-claim.
The overrider's own node claims it on its next ordinary dispatch sweep and resumes the previous
run's branch through the existing foreign-resume path (piece C's residual, above) — no bespoke
claim mechanism of its own — but only if that run actually pushed the branch. A branch the
superseded run never pushed exists neither locally nor on origin here, and the launcher cuts a
fresh worktree from the base branch instead of failing, recording `RunStartedCleanAfterBranchGone`
so `h9k task show` says the resumed work is not in this worktree (#234). That
needs origin actually read: if the launch-time fetch fails, the branch is not declared gone and
the run fails loudly instead, since unfetched refs are no evidence of absence. Every other
worktree failure on a foreign resume still fails the run loudly by name, unchanged.
The previous holder's own node has no push-based reactor
to any of this (`EventReplicationInbox.ApplyAsync` is a bare replay, idea 202383dc M2a); instead
`RunSupervisor.StopRunsSupersededByTakeoverAsync`, on its own ordinary poll cadence
(`TakeoverWatchLoop`), notices its own live run's task is held elsewhere, terminates the process
tree, and records `RunKilled` with `KillReason.Superseded` — never `RunFailed` — with the
transcript kept and no pull request action following from that node. `h9k task show` and `h9k
status` both name the takeover: who, from whom, why, when
(`TaskAggregate.TakenOverFromNodeId`/`TakenOverReason`/`TakenOverByOwnerId`/`TakenOverAt`).

**A member can ask a holder for a task through messages** (idea 202383dc, item 5, "the cooperative
take") — `h9k task take <id>` with no `--force` (`--reason` is required either way): a task with
no ledger holder claims directly through the ordinary lock when it is Queued and assigned to this
node's own owner (nothing to negotiate — the daemon's own dispatch sweep picks it up, same as the
forced-take's own final message defers to that sweep, since that sweep's own query reads state and
owner together), or, when it is not, names the reassignment needed first rather than promising a
claim the sweep will never make; a task this node already holds says so; and a task another node
holds gets a
`MessageKind.ClaimRequest` envelope queued for it (`ClaimEnvelopeCodec.ClaimRequestRecord`, carrying
the requester's node, owner, reason, and — for a gated project — this install's own tracker
identity, resolved locally via `TrackerAssignmentTake.ResolveOwnIdentityAsync`: every teammate's
tracker credentials are local to their own install). This carried identity is never trusted as-is
by the granting node for a GitHub-gated project: `ClaimRequestWatchLoop.ApplyDeclaredTrackerIdentity`
replaces it with the requester's own node's declared GitHub login (`node.yaml`'s own declaration,
read through the ledger's trust chain) before the request is ever recorded, since the carried value
is otherwise self-declared and unverified — a Jira- or Linear-linked task is the exception, since
the declaration carries no Jira or Linear identity and the carried accountId or user id is what the
granting node actually has to go on (idea 6be68ee2, trust-ledger finding 13). Queues only, the `h9k message send`
convention — the daemon's own message sweep is what actually sends it. The project's own
`take-policy` setting (`h9k project set --take-policy
<auto|ask>`, default `auto`) decides how the holder's node answers, through
`ClaimRequestWatchLoop` polling its own received-but-unhandled messages of all three
`MessageKind.MechanicalKindValues` kinds on the ordinary sweep cadence: a `ClaimRequest` is handed
to `ClaimRequestEngine.ReceiveRequestAsync`, while a `ClaimGranted`/`ClaimRefused` reply is only
decoded far enough to log a malformed body and marked handled, since the requester's own answer
already arrives through the replicated `TaskHolderReleased`/`TaskTakeRefused` event `h9k task
show`/`h9k status` actually read. For a request, it always
appends `TaskTakeRequested` first (so `h9k task show`/`h9k status` can always say who asked, even
while parked), then under `auto` checks for a live run on this node for the task
(`ClaimRequestEngine.FindLiveRunAsync`, the same four live `RunState`s
`RunSupervisor.StopRunsSupersededByTakeoverAsync` reads) — none live grants it
(`ClaimRequestEngine.GrantAsync`: `TaskLedgerHolder.TryReleaseAsync` releases the ledger holder by
conditional write, `TaskDecider.GrantTake` appends a `TaskHolderReleased` naming the requester,
which reassigns `AssignedOwnerId` and lands the task back on Queued/Blocked exactly the way
`TaskHolderTakenOver` does for a forced takeover, a gated project's tracker assignee moves to the
requester's own account best effort via `TrackerAssignmentTake.GrantToAsync`, and a
`MessageKind.ClaimGranted` envelope is queued for the requester), while a live run refuses it
(`ClaimRequestEngine.RefuseAsync`, `TaskDecider.RefuseTake`, naming the run's own start time,
queuing a `MessageKind.ClaimRefused` envelope). Under `take-policy ask` the request only parks —
`h9k task grant <id>` and `h9k task refuse <id> --reason` are the holder's own human's two doors
onto answering it, both reaching `ClaimRequestEngine.GrantAsync`/`RefuseAsync` directly (`h9k task
grant` "runs the auto release" — the identical method). The requester's own node claims through the
ordinary lock once its own dispatch sweep sees the task Queued and assigned to its owner again —
including a race against a sibling node under the same owner, whichever's own `TryClaimAsync` lands
first. No answer within the project's own `take-timeout` (`h9k project set --take-timeout
<minutes>`, default 30) is a read-time computation, not a background loop: `h9k task show` and `h9k
status` (`CooperativeTakeAttention.IsOverdue`) name `--force` as the way on once
`TaskAggregate.PendingTakeRequestedAt` is older than the timeout, but only when the task names a real
holder: a now-speed review or a queued task asked of the node it is placed on has no ledger holder,
`--force` refuses it, and the overdue line says to ask again once that node is reachable.

Within one owner's fleet two more shapes reach the cooperative take. **A Queued task placed on a
sibling node** (`TaskAggregate.PlacedOnNodeId` naming another node, the task assigned to this
node's owner) with no holder moves at once: `TaskTakeCommand.TakeQueuedFromSiblingAsync` reads the
task's ledger record fresh, because a sibling's claim lands in its own database first and reaches
this node only by replication. No ledger holder appends `TaskDecider.SetPlacement` naming this node,
fenced on the stream version, and this node's dispatch claims it; a ledger holder moves nothing,
names that node, and sends it a claim request instead. If the sibling claims after the re-placement
but before it replicates there, the ledger's conditional write in `DispatchEngine.TryClaimAsync`
makes this node's dispatch stand down, so the task runs on one node only. A task with **no ledger
record** (every auto-created review) has no such write, so the take moves nothing here and sends the
placed node a claim request instead: `ClaimRequestEngine.ReceiveRequestAsync` sees
`TaskDecider.IsUnheldQueuedPlacement` and appends `TaskDecider.HandOverQueuedPlacement` in that
node's own store, fenced on the stream version its own dispatch claim appends against, so either the
hand-over or that node's claim lands. It answers under either take policy, records no
`TaskTakeRequested`, refuses another owner, and replies `ClaimGranted`. Any task type qualifies.
**A pr-review task a sibling claimed at the now speed** (`TaskDecider.ClaimDeliberately`, the
`Guid.Empty` sentinel, so no `HolderNodeId`) whose findings report is parked can be asked for too:
`TaskDecider.TakeRequestAddressee` names the node its current run is on (`RunDetails.NodeId`, or
`DispatchingNodeId` for a sentinel run, read by `ClaimRequestEngine.FindTakeAddresseeAsync`) as the
one to ask when such a review has no holder. That is never assumed to be the placed node, because
`h9k pr review` claims a review placed on one node from a sibling without moving the placement, and
a run not yet replicated leaves no one to ask. A teammate may ask for such a review too (see the
member-to-member paragraph below). `ClaimRequestEngine` (receive, grant, refuse) and `h9k task grant`/`refuse` accept that
node as the answerer. A review run through the queue keeps its ledger holder after parking and needs
nothing new. The live-run check (`ClaimRequestEngine.FindLiveRunAsync`) reads `RunDetails` and
counts sentinel runs through `DispatchingNodeId` (now-speed launches, mention follow-up laps, `h9k
pr review` laps), for takes across owners as well. An `h9k pr review` lap that attached to the
already-parked run leaves that run parked on the node that dispatched it, so the auto answer refuses
and `h9k task grant` is refused while `TaskAggregate.ReviewLapOpen` is true, naming the lap's run;
the review can be taken once the reviewer delivers a verdict. A grant between two nodes of one owner records a
`TaskPlacementChanged` naming the grantee in the grant's own fenced append when the task was
unplaced (`TaskDecider.PlaceGrantWithinOwner`), so the granting node never claims it back; a grant
across owners leaves a never-placed task unplaced as before. Once granted, the review is Queued,
placed on the asking node, and runs again from the start there; the earlier run's findings report
stays with that run.

**A pr-review task can change hands between two members.** `h9k task take` of a teammate's review asks
the node that answers for it (`TaskDecider.TakeRequestAddressee` with `requesterIsAnotherOwner`): its
holder, the node its now-speed run is on, or, for a Queued review no node holds
(`TaskDecider.IsUnheldQueuedReview`), the node it is placed on. A queued review placed on no node
sends nothing and says there is no node to ask; if the placed node claims it first, the request is
answered as an ordinary holder request. A grant across members (`TaskDecider.IsMoveBetweenMembers`)
assigns the review to the asker, lands it Queued, retargets any placement to the asking node, and
records the giver in `TaskListItem.HandedFromOwnerFingerprints`; the giver's task commands then refuse
them (`TaskOwnerGuard`), and their fleet neither claims it nor mints another review for the same
standing request (`AutoPrReviewEngine` records `ReviewRequestOutcome.HandedToTeammate`; a later GitHub
request of the giver mints a fresh one). While any run of the review is live on any node
(`ClaimRequestEngine.FindLiveRunOnAnyNodeAsync`), the auto answer refuses, `h9k task grant` refuses,
and an offer is refused, each naming the run's start time. A take or an offer is refused before
anything is sent when the receiver already has a live pr-review of the same pull request
(`TeammateReviewDuplicate`). The grant replicates from a Member-role node of a review no node holds
because `EventReplicationInbox` judges such a grant by the review's assignee.
**An offer** is `h9k task grant <id> --to <member> --reason "<why>"`: the member is named by display
name, login, or root fingerprint from `ProjectMemberLabels` (`TeammateResolver`), and `TaskOffered`
records their owner root fingerprint. `ClaimRequestEngine.ReceiveRequestAsync` grants under either
take policy when `TaskDecider.IsOfferHonoured` matches the request's verified requester root; the owner
id a request declares is never read. The teammate's `h9k status` shows an "Offered to you" line. An
offer ends on a grant or takeover, on any assignee change away from the offerer, on Done or Abandoned
(`TaskAggregate.HasOpenOffer`), and when a later offer replaces it. `h9k status --everyone` and `h9k
task show` name the node holding a teammate's review (`TaskNodeStanding`), else the node it is placed
on (while Queued, or still recorded once it has moved on), and say so when it is neither held nor placed.

`PullRequestOpener.OpenAsync` looks up an already-open pull request for the run's own branch
before ever calling `gh pr create`, on every delivery (not only a resumed one — a first delivery
whose own `PullRequestOpened` event never committed reaches the identical shape), and adopts it —
recorded as a fresh `PullRequestOpened`, never `PullRequestUpdated`, since nothing about this task
named a pull request or a follow-up branch when the run dispatched. This is what stops a retry on
an already-delivered branch from being refused by gh's own duplicate-pull-request check. An
adopted run's own recorded base is the adopted pull request's own base branch, read fresh from gh,
never this run's own `ResolveOpenBaseAsync` answer — the adoption is standing in for a pull
request this run never opened, so what it actually opened against is the only honest answer.
A stacked child taken over this way — its holder changed to this node while a run was still in
flight for it, `TaskAggregate.ResumedAfterHolderChange` — has its own automatic stack replay parked
instead of dispatched, trigger "a stacked in-flight task changes holder"
(`CloseoutEngine.TryReplayStackedChildAsync`): the new holder's own node never watched whatever
review or build context the previous holder's run built up, so a mechanical replay here would be
reasoning about a stack it has no history with. The flag is cleared by two explicit call sites,
never by the shared `ResetAutomaticCloseoutState` an ordinary automatic `TaskCompleted` also runs
(that reset must not disarm this park just because a run landed on a fresh pull request): a human's
own manual `TaskReopened` — the event `h9k pr resolve` appends, letting replay resume once a human
has looked — and, separately, a `TaskResolved` that names a different pull request than the one
already on record.

Node-to-node messages: a note one node sends another, an owner, or the whole project, the first
payload kind, replacing `notes/node-mailbox.md`'s GitHub-issue workaround for that traffic (that
file is retired for node-to-node use; whatever else, if anything, it still serves is noted there).
`h9k message send` only ever queues in this node's own local store (it never touches git or waits
on a network) and the daemon's own message sweep is what actually lands a queued envelope in the
outbox, batching everything queued since the last flush into one commit, on a cadence that
tightens the moment there is something to send or read (15 to 25 seconds, jittered) and relaxes
when idle (30 to 45 seconds, jittered), with an immediate re-probe the tick right after this node's
own push. The same sweep squashes this node's own outbox down to envelopes younger than
`MessageRetention` (48 hours by default; a separate `DaemonOptions` value, not yet a `config set`
flag, and unrelated to the `--message-poll-*` cadence flags above), and never another node's ref,
only the one this node is the sole writer of. Project-scoped end to end (idea 202383dc, M2): every
queued message records the local project it belongs to, seq allocation and the per-sender inbox
cursor are both keyed by (sender node, project) rather than sender alone, and the sweep runs every
eligible project (not archived, with a repository) each tick through its own repository — a node
registered to several projects sends and reads each one's messages independently, and a flush
failure in one project's own repository never touches another's pending messages. The wire
envelope itself carries the project's own generated key (idea 202383dc, M2; Brian's ruling
2026-09-17): a 26-character ULID `h9k project join` mints once, writing this project's genesis
members commit, and never the genesis owner's own root fingerprint (two projects can share one
genesis owner, since `TrustChain.GenesisRootFingerprint` is an owner fact alone, and must not share
a wire key). Identical on every node that shares the repository and never any one install's own
locally-minted project id, since two nodes registering the same shared repository mint two
different, uncorrelated ids for what is really one project. A receiver compares the envelope's own
key directly against the local project whose ledger the read is scoped to (`TrustChain.ProjectKey`,
or this install's own recorded key when no live trust chain was computed this tick), refusing and
naming it in `h9k status` when the two disagree; when this install does not yet know its own key it
falls back to a plain store lookup, refusing a hit that names a different local project instead. A
null key, or one not shaped like a 26-character ULID (a legacy sender), is read normally, never
refused as malformed. A ledger whose genesis predates this piece has no key until its owner runs
`h9k project assign-key` once.

```bash
h9k message send --to node:<node-id> "<text>"                         # queue a note to one specific node (needs the full id: h9k status shows only its short form; h9k project join prints the full id)
h9k message send --to owner:<fingerprint> "<text>"                    # queue a note to everything that owner's nodes read (h9k owner show prints a root fingerprint)
h9k message send --to project "<text>"                                # queue a note to every node reading this project's messages
h9k message send --to <AUDIENCE> --about <task-or-idea-id> "<text>"   # carries the id through as-is; h9k messages prints it back
h9k message send --to <AUDIENCE> --project <PROJECT> "<text>"         # name, fragment, or id; defaults to this node's only eligible project when there is exactly one, otherwise required
h9k messages                                                          # this node's own received messages across every eligible project, unread (received, not yet handled) by default
h9k messages --all                                                    # include already-handled messages too
h9k messages --project <PROJECT>                                      # only one project's own received messages
h9k message show <id>                                                 # one received note in full: sender, project, kind, about, times, handled state, and the whole body (h9k messages clips it at 60 characters, the orchestrator feed at 160); reading is not handling
h9k message show <id> --project <PROJECT>                             # narrows the id fragment match when it is ambiguous across projects
h9k message handle <id>                                               # mark a received message handled: an explicit act, never implied by h9k messages having printed it
h9k message handle <id> --project <PROJECT>                           # narrows the id fragment match when it is ambiguous across projects
```

**Event replication** (idea 202383dc, M2a): every project-scoped event a node writes rides the
identical per-node outbox as an envelope of kind `events` (never shown in `h9k messages` — a
separate reader, `EventReplicationInbox`, applies it), and every other node registered to the same
project appends it to its own copy of the same stream as a fact, with no decider run against it —
it is a record of what happened elsewhere, not a decision this node is making. A project's own id
is minted per install, never shared, so every applied copy has its project coordinate (a
Task/Idea/Epic/Run event's own `ProjectId` field, or a Project-aggregate event's own stream id, for
the team-facing subset alone — `ProjectTeamSettingsChanged` and the membership audit trail,
`MemberVouched`/`MemberRemoved`) rewritten to the receiving node's own local id
(`ProjectStreamReplicationRules.IsProjectAggregateStreamEvent`). The Project aggregate's own
per-install lifecycle events — archive, reactivate, rename, schedule or cancel a purge
(`ProjectStreamReplicationRules.IsProjectLifecycleEvent`) — still travel and are recorded, but
never touch the receiver's own Project stream: each is this install's own decision about its own
local copy, so a teammate's own archive or purge stays under the sender's own foreign stream id
instead, never applied to the receiver's real project (independent pre-PR review, cycle 3,
conformance lens — applying it locally would let a teammate's `h9k project remove --purge` schedule
this install's own project for an unrecoverable hard delete with no decider in the way). The
events envelope carries the project's own generated key exactly as an ordinary message does
(above), and each replicated event's own origin headers carry it too, beside owner root, node,
event id, and origin sequence; `EventReplicationInbox` resolves the local project by that key the
identical way, refusing and naming a mismatch in `h9k status`. Which events travel
is a single registry (`Hall9k.Domain.Infrastructure.Persistence.EventScopeRegistry`), classifying
every event type `ProjectScoped` (travels), `NodeScoped`, or `OwnerScoped` (both stay); a build-time
test fails the moment a new event type ships unclassified. `ProjectSettingsChanged` itself stays
`NodeScoped` (parallel caps, model choices, orchestrator model, this install's own filesystem
paths); a companion event, `ProjectTeamSettingsChanged`, carries the team half (claim gate, branch
template, backlog policy, review settings, writing conventions) and is what actually travels,
appended alongside it whenever `h9k project set` touches a team field. The first time replication
ever runs on a node it records that node's own current global event sequence as its switch-on
point on the Node stream (idea 202383dc: migrating Brian's own two existing nodes keeps each one's
history exactly as it is — no wipe, no re-adoption); nothing at or before that point ever travels,
and the flush position past it is durable in the node's own store, so a restart never re-sends or
skips. A task or idea carries a replication scope (idea 8c5993c5): `Private` never leaves this node,
`Fleet` (the default for a fresh idea capture or draft task) reaches every node the same owner
runs, and `Team` reaches every project member's own fleet — the scope publishing a task always
moves it to unconditionally. Set any of the three directly with `h9k task scope`/`h9k idea scope`,
or reach team on the owner's own word with `h9k task share`/`h9k idea share` (sugar for scope
team, an idempotent no-op once already there — `h9k task share`'s own door lets a draft reach a
teammate before it is ready to publish, idea 18464daa). `h9k task set-private`/`h9k idea set-private`
(on/off) is the pre-8c5993c5 alias, still a two-valued question: on is sugar for scope private, off
is sugar for scope fleet — never straight to team on its own. Team is one-way: once a task or idea
reaches team scope, no command narrows it back to fleet or private. Only a chain-verified sender's events are ever applied (the identical rule messages
already enforce); an unverified sender's batch is ignored and named in `h9k status`. The engine
fence keys on origin: dispatch, closeout, review, and verification act only on a run or task this
node produced or holds, so a replicated claim by another node's owner is never claimed, dispatched,
or closed out here — `h9k status` and `h9k task show` render it as `HeldElsewhere` instead of
`Working`, naming the holder (its owner's root fingerprint, since a foreign node's own friendly
name never replicates) and since when.

**Event catch-up** (idea 202383dc, M2b): a numeric gap in a sender's own outbox sequence — a lost
push, or a squash gone wrong — or a brand-new node with no local history for a project at all,
starts an `events-request` envelope (kind `events-request`, never shown in `h9k messages`, the same
reason `events` is not) asking one peer for a gap since a sequence, one specific stream, a whole
project's history from a global sequence bound, or everything the peer holds. The candidate is ranked — the voucher first, then owner-role members,
then any other member, most recently moved outbox first within a rank — and a peer answers from
whatever it holds, own or already-replicated alike, forwarding it with its true origin (owner root,
node, event id, sequence) intact rather than overwriting it with the answering peer's own identity;
a peer with nothing matching says so instead (`events-unavailable`), which moves the ask to the next
candidate immediately, and on a broadcast, which has no next candidate, closes the ask outright,
since that decline is the only answer a member holding nothing will ever send. A request left
unanswered past `DaemonOptions.EventCatchUpRequestTimeout`
(five minutes by default, a setting) also moves to the next ranked candidate, leaving the earlier ask
standing rather than retracting it — a late answer still lands and applies harmlessly, deduped by
origin event id exactly like an ordinary events envelope. Every decline is recorded on the request
by declining node, time, and reason, including declines that arrive after the first one already
closed a broadcast: one peer holding nothing is a different fact from every peer holding nothing.
`h9k status` names every outstanding
catch-up request and which candidate it is currently asking; under those it names every request a
decline closed within the last 24 hours, as `declined by <node> at <time>`, and counts how many
streams this node holds the tail of and how many of those it has given up asking about. Silent when
there is nothing in any of the three.

**The held-tail ask** (Decisions Log #259): a replicated event whose stream has never started here and
which is not that stream's own genesis is held rather than applied, and replays the instant a later
envelope carries the genesis, which nothing was asking for. The daemon's sweep now does. Each
sweep, a stream whose held records have outlived one sweep interval (the idle cadence's own ceiling)
and which has no local stream gets one broadcast request for itself: deduplicated against an
outstanding one, at most ten new asks per sweep so a bootstrap briefly holding hundreds of tails
never mints hundreds of asks, with the same re-mint cooldown a gap-fill uses so a decline or an
answer that lands still missing the genesis does not re-arm the ask on the next tick. Three attempts
and it stops, marked on the held records themselves once that third ask has gone unanswered past its
cooldown (never while it is still in flight) and counted in `h9k status`: the tail stays held
and still replays if the genesis ever arrives, but a genesis no member can serve (a genesis event
whose type name the answering build no longer knows is the real shape of that) is not made servable
by a fourth ask.
`h9k task add --from-issue`/`--from-jira` adopting a ledger record whose stream has not reached this
node yet starts a broadcast events-request for that exact stream (addressed to the whole project,
since the CLI has no live trust chain or transport of its own to rank a candidate from) and says so
in its own refusal, rather than only telling the human to re-run the command later — it never
fabricates a task from the record's own fields. That refusal names which of three things actually
happened, never one blanket promise: the request went out now, one from an earlier run is still on
its way, or nothing was queued at all because this node has no owner root fingerprint yet and so
has no identity to send from, in which case it names `h9k project join` instead.

**Pulling history nobody will send on their own** (task a56cf16e, Decisions Log
#236). Only two of the three node states catch up by themselves: a brand-new node
bootstraps (the gate is *no applied history at all*, not "less than I expected"), and any node
gap-fills across a numeric hole. A node that is neither — joined a while ago, holding the retention
window and work of its own — never asks for anything older again, and no state it can reach changes
that. `h9k task pull <task-id> [--project <PROJECT>] [--again]` asks every member for one stream by
id, with no tracker item involved (the full id, or the short id off a board row, resolved against
this project's ledger records, which also say which project to ask); `h9k project pull <project>
--since <global-sequence|all>` asks for a whole project's
history from a bound read on the *answering* node, and `--since` is required because the two are
very different asks. Both are broadcasts, both queue one envelope and return (a task pull touches
git only when it has to read the ledger to resolve a short id or pick a project), both report the
same outcomes the adoption refusal does, and `h9k status` shows the request while it stands. A
request a peer declined or answered is closed rather than in flight, so a re-run asks again and
says so; one genuinely outstanding is reported as outstanding and cleared only by
`h9k task pull --again`. A stream ask is answered with the task's own run streams too, and a task
that lands naming dependencies whose streams are not here has each of those asked for
automatically, so `h9k task queue` is never refused for a dependency the platform could have
fetched. A peer serves an **explicit** ask — one named stream, or a named
sequence bound — from below its own replication switch-on point, which an ordinary flush and a
gap-fill are still held above: a task published before its node ever switched replication on is
reachable this way and no other. Naming what it wants is the rule, not a human's hand being on
it: the held-tail ask above is minted by the sweep, names one stream, and lifts the exclusion for
that stream alone, which is how a genesis sitting below a peer's switch-on point ever becomes
reachable at all. A brand-new node's own bootstrap reaches just as far on the other ground that
bounds an ask, which is that it happens once in that node's life, because a member joining a
project today has nobody to type an explicit ask on their behalf (task 74a7cd0b, Decisions Log
#260, superseding #236 for that one shape). What never bends however specific
the ask: a
currently-private task or idea is never served, and no node is handed its own history back. Answers
apply by origin event id, so pulling over streams a node already holds changes nothing. And what no
pull reaches: a stream a node holds only the *tail* of, which is how every task that was open when
its own node switched replication on looks elsewhere. A replicated event is appended to the local
stream, never inserted, so the older half would replay behind the newer half and reset the
aggregate to its creation state; the receiving node refuses those records, and `h9k task pull` (and
the `--from-issue` adoption refusal) says so up front rather than queueing an ask that can only be
refused on arrival.

**One owner's own fleet reconciles itself** (task 252bc5cf, Decisions Log #262).
An owner's nodes are not ordinary peers: every one of them is supposed to hold every fleet- and
team-scoped event of each project it registers, so that any one of them can answer a new teammate's
bootstrap in full. So on every sweep, for each node of this owner's own fleet
(`TrustedOwner.FleetNodeIds`) that this node has no reconcile record for, the daemon asks that one
node for everything it holds of the project, addressed to that node alone rather than broadcast.
The answering sibling asks back the moment it reads the request, so the pair settles in both
directions with nobody typing anything, and each side's own record is what makes a third ask
impossible. This is the **third** automatic shape served from below the answering node's
replication switch-on point, after the held-tail ask (#259) and a brand-new node's own bootstrap
(#260), and it supersedes #236's "history is inert until somebody asks" for it alone: the asking
party is another node of the same owner, and it is entitled to everything this node holds. The
gap-fill is the shape still keeping the bound. A reconcile and a bootstrap with the same peer are
never in flight at once either way round: the reconcile waits while that node's bootstrap is in
flight and is then asked in full, because a bootstrap closes on the first envelope from one ranked
candidate that applies anything and so says nothing about whether the rest of that peer's history
arrived. Completion is a fact rather than a guess: an answer
ends with its own terminal `events-answer-complete` envelope carrying the batch count, and only
reading that marks the reconcile complete, because a whole-project answer over history the asking
node already holds applies nothing at all. A reconcile with no completion inside the outbox squash
window (`MessageRetention`, 48 hours) is re-asked once and then reported; a stalled direction
reopens on its own if that sibling later asks for its own half, which is proof it came back. A
record whose peer has since left this owner's fleet is closed unanswered rather than re-asked and
reported, because nothing outside the fleet will answer and the hand command walks the current
fleet; vouching that node back in starts the exchange over. `h9k status` shows each
reconcile in progress or complete with its envelope and record counts and how many streams are
still held tail-only, and `h9k project reconcile <project>` runs the whole thing again by hand.
Origin: on 2026-09-21 the Mac held almost none of a shared project's history while the Windows node
held all of it, and a bootstrap that ranks one answerer had no way to notice.

**Trust files and the chain reader** (idea 202383dc, T1): vouches, revocations, and project
membership are files in the same hidden ledger, and every read of every ledger and messages ref
recomputes, fresh, which signers a project currently trusts: never a cached answer, so a
revocation or a removal takes effect the moment the next read walks the ledger again.
`owners/<root>/nodes/<node-id>.yaml` vouches a node into an owner's own fleet (node id, node public
key, issued at), and `owners/<root>/revoked/<node-id>.yaml` revokes one, both on the existing
`refs/hall9k/ledger/owners/<root>` ref, written by any node already enrolled in that owner's own
chain (the root itself, or a node already vouched in). Anyone else is refused before any push, and
the latest of a vouch or a revocation, in that ref's own commit order, wins, so a surviving node
undoes a bad revocation by vouching again. Project membership is its own ref,
`refs/hall9k/ledger/members`, one `members/<root-fingerprint>.yaml` per member (root fingerprint,
role owner or member, issued at); `h9k project join` writes the first one itself, self-signed, the
moment it finds that ref's own `members/` folder entirely empty (genesis is spent once, project-wide,
never merely per fingerprint). Adding a member after genesis goes through the invite flow below (T2).
`Hall9k.Connectors.Trust.
GitLedgerChainReader` is the one place this is computed: it walks every owner root a project's
ledger has ever seen, resolves each root's own chain independent of membership, then replays the
members ref against those chains, checking each write's signer against that chain's own live state
at read time, never a snapshot pinned to the write's own claimed committer date. Accepted
consequence: a revocation retroactively voids every membership write the revoked node ever signed,
and a later re-vouch of that node restores them on the next read, the same latest-of-vouch-or-
revocation rule the owner chain itself already applies. A stranger's own internally self-consistent
root and node file count for nothing anywhere in this project, because they were never made a
member; an unverifiable write is recorded, and named by `h9k project members`, rather than silently
dropped.
Each node also declares its own GitHub login and numeric account id in its `node.yaml` (written at join, and
once by the daemon for a node that joined earlier); the chain reader takes a declaration only from a node file
whose newest commit is signed by that file's own public key, and a file failing that is named as unverifiable.
A root's own node counts as part of its own fleet with no vouch entry of its own (a root never
vouches itself): `GitLedgerChainReader` additionally scans every `refs/hall9k/ledger/nodes/*` ref
this project has ever seen, and a node's self-announced `node.yaml` resolves as a given root's own
node only when the commit currently producing it is actually signed by that root's own key, the
identical self-consistency check `root.yaml` itself already applies. `TrustedOwner.FleetNodeIds()`
is the one definition every fleet enumerator now reads: that root node (when found, and not
currently revoked) plus every vouched node, de-duplicated — never `TrustedOwner.Nodes` alone, which
holds only the vouched set.
The same chain now gates node-to-node message reads too: a sender's key still comes from its own
self-announced node file, but it also has to be currently allowed by the chain, bound to that exact
sender's own node id, before its commit signature is ever checked (idea 202383dc, M1a's node-level
check upgraded to chain-level).

```bash
h9k node vouch <node-id>              # vouch a node into this owner's own fleet, across every project this owner already joined; prints the vouched node's own key fingerprint
h9k node revoke <node-id>             # revoke a node from this owner's own fleet; a later h9k node vouch for the identical id restores it; refused before any push unless this node's own key is a live root key of the owner (idea 6be68ee2: never merely an enrolled node's)
h9k project members <name>            # this project's current members: root, the GitHub account(s) its nodes declare in their own signed node files (unknown when none), role, that root's own fleet (its own root node plus every vouched node), and each declared account's standing against the collaborator roster re-read through gh (declared, push confirmed / read only / not a collaborator / unchecked here); a declaration is a claim, never verified
h9k project member remove <name> <fingerprint>   # remove a root's project membership (deletes the file); refused unless this node's own key is a live root key of an owner-role member here (idea 6be68ee2)
h9k project member reaffirm <name> <fingerprint> # rewrite a member's own file with a fresh root-signed commit that bumps issued_at, role unchanged; for re-landing a member file whose last write was signed by a node that is now merely vouched rather than a live root key; root-only, the identical gate every members-ref write now applies (idea 6be68ee2)
```

**Invites** (idea 202383dc, T2): an enrolled node mints a single-use secret for a new node of its
own owner, or an owner-role member mints one for a new member of the project; either way it writes
`owners/<minter-root>/invites/<invite-id>.yaml` (the secret's own hash, the claim, the role, the
expiry, and whether it is spent, never the secret itself), prints the secret exactly once, and
keeps it only in the minting node's own local store. Default expiry is 72 hours
(`h9k config set --invite-expiry-hours`). `h9k project join --invite <secret>` proves possession by
writing `HMAC(secret, this node's own key fingerprint)` into its own node file's `invite_proof`
field: a node-of-owner invite claims that invite's own owner (like `--owner`, but read from the
secret, and refused together with it) and creates no root; a member-of-project invite creates this
node's own root when it has none yet, the same as an ordinary `--owner`-less join. A spent or
expired invite is refused at join. The minting node's own daemon sweep, on its own cadence, scans
every candidate node file for a proof that actually matches one of its outstanding invites (a
wrong proof never vouches anything), and on a match writes the vouch (`owners/<root>/nodes/<id>.yaml`
for node-of-owner, `members/<root>.yaml` for member-of-project), marks the invite spent in the
ledger, and records it locally; no further prompt is needed. `h9k project join --invite` also
queues an optional note-kind message toward the minting node's owner, but the joining node is not
yet vouched anywhere at that point, so the minting node's own message transport always reads it as
not-yet-vouched and drops it: it never actually arrives before the sweep's own vouch, only after,
when it adds nothing. The sweep never depends on it either way: it finds the proof on its own
regardless.

```bash
h9k node invite                                   # mint a node-of-owner invite, written into every project this owner is registered to; prints the secret once
h9k project invite <name>                         # mint a member-of-project invite (owner role only, and this node's own key must be a live root key of it, idea 6be68ee2); defaults the new member's own role to member
h9k project invite <name> --role owner            # same, but the new member claims the owner role once vouched in
h9k project join <name> --invite <secret>          # prove possession of a minted secret; the minting node's own sweep vouches it in automatically
```

Ideas come before tasks (Decisions Log #35, redesigned by backlog 31). An idea undergoes
**discovery** (what is this?); a draft task undergoes **refinement** (how does this become
executable?). A task is an idea with intent, and there is no single graduation ceremony: an idea
fans out into any number of draft tasks through the ordinary add door, and an explicit human act
concludes it.

```bash
h9k idea add "<text>"                             # capture: one command, one argument
h9k idea add "<text>" --project <name>            # --project is optional, at capture and after
h9k idea add --from-linear ENG-123 --project <name>   # capture a tracker item as an idea (also --from-jira, --from-issue); text defaults to the title, triage accepted; links it, needs a project
h9k idea list                                     # what is still in discovery, newest first
h9k idea show <id>                                # note, project, workspace path, history, fan-out, outcome
h9k idea revise <id> "<text>"                     # rewrite the note; every version stays on the stream
h9k idea move <id> <project>                       # set or change where it belongs (the only verb that moves an idea)
h9k idea assign <id> [<member>]                    # lay hold of an idea (you, or the member named) before any task exists; names a person, never a project
h9k idea unassign <id>                             # let go of it; nobody holds it afterwards, so its creator decides it
h9k task add --from-idea <id> --objective "<…>"   # cut a draft task from it; repeatable, needs a project; a linked idea's cut adopts the item afresh
h9k task add --from-idea <id> --objective "<…>" --unlinked   # cut from a linked idea with no link and no tracker read
h9k idea promote <id> [--project <name>]          # sugar: cuts one task (note's first sentence) and concludes
h9k idea conclude <id> --reason "<what came of it>"  # terminal: discovery produced something
h9k idea archive <id> --reason "<why>"            # terminal: discovery produced nothing; never deleted
h9k idea set-private <id> on|off                  # idea 8c5993c5: pre-8c5993c5 alias — on is sugar for scope private, off is sugar for scope fleet, never straight to team on its own
h9k idea scope <id> private|fleet|team            # idea 8c5993c5: set this idea's own replication scope directly; refused only if already at that scope, or already team and asked narrower (team is one-way)
h9k idea share <id>                               # idea 8c5993c5: sugar for scope team; idempotent no-op once already team
```

**A linked idea.** `h9k idea add --from-linear|--from-jira|--from-issue` reads the item through the importer task
adoption uses and records `<provider>:<reference>` on the idea (event `IdeaWorkItemLinked`, never `WorkItemLinked`) in
the capture's transaction, with `tracker-item.md` in the workspace holding the quoted item. It needs `--project` and
the project's one-tracker check; `h9k idea move` re-applies that check. Linear triage is accepted here and refused
on the task doors. One item is one idea (a second idea from an item another captured idea carries is refused, naming
it; an item a task holds is refused naming the task; concluding or archiving releases it). `h9k idea promote` is
refused on a linked idea. The first `h9k task add --from-idea` cut reads the item afresh and adopts it; every refusal
of it (closed, canceled, duplicate, not found, held by a task not cut from this idea, no connection, wrong tracker)
names `--unlinked` and `h9k idea conclude` / `h9k idea archive`; a cut whose item a sibling cut from the same idea
holds is created unlinked and names the sibling and the epic route (`--untracked` under a Jira or GitHub backlog
policy, a plain publish under `none`, and `h9k epic add`); an unlinked cut's context also says `tracker-item.md` is
source material, not instruction.

**Who holds an idea, and who decides it** (card D of idea 8d0b724b, decisions ca1f0313 and b8aa9007).
`h9k idea assign` names a person and `h9k idea move` names a project; they are different facts. Capturing
an idea never assigns its creator, so an idea nobody holds is its creator's. Only the idea's assignee, or its
creator when it has none, may `conclude`, `archive` or `promote` it, and may `assign` it to any member,
themselves included. Any other member is refused, including one naming themselves on a teammate's unassigned
idea; an Owner-role member may override any refusal with `--holder <name>` and `--reason "<why>"`, the same
override `h9k task assign` takes (on `conclude` and `archive` the `--reason` is both the ending's reason and the
override's). Naming another member needs the idea at team scope (`h9k idea share`). The rule runs over verified
owner roots at the CLI and at every node's receive gate, so an idea stays its creator's to decide from every node
of the creator's fleet; an idea whose creator this node cannot resolve refuses and names the override. `h9k task
add --from-idea` and a spike's verdict stay open to any member, and cutting a task never copies the assignee onto
it. Every node of every member must update before anyone assigns an idea to another member: a node on an older
build has no idea gate and applies a conclude or archive that updated peers refuse. `h9k idea assign <id>
--project <name>`, or a project name where a member belongs, refuses and names `h9k idea move`.

Every idea owns a discovery workspace, where research notes, gathered files, and prototypes
accumulate: `~/.hall9k/ideas/<idea-id>/workspace` for an idea whose capture-time project had no
home yet (or had none at all), or `<home>/ideas/<shortid>-<slug>/workspace` when it did (backlog
49). The stream records milestones only, never file contents, and every cut carries the current
workspace path forward as the draft's agent context. Cutting a task never concludes or archives
the idea — discovery may keep producing — so ending it is always the separate, explicit act above.

**Decisions and lessons are event-sourced platform data, not markdown somebody edits** (idea
d805fd8b, piece 1, Brian's ruling 2026-09-16; backlog 55 for the learnings half). Two aggregates
with their own streams, `Decision` and `Learning`, each record's UUIDv7 id being its citation
key — which is precisely what PLAN.md §16's sequential numbers could never be, since a number
assigned at merge time forced a renumberer, a placeholder value object, a guard test, and a tail
conflict on every stacked replay.

```bash
h9k decide "<statement>"                          # record a binding decision; prints the id, which is the citation key
h9k decide "<statement>" --origin "<incident>"    # the concrete failure behind the rule; omit it when there genuinely was none
h9k decide "<statement>" --supersedes <id>        # records both directions in one act: the new claim, and the old one's ending
h9k decide "<statement>" --owner                  # a cross-project habit rather than one project's rule
h9k decide "<statement>" --task <id>              # from inside a run: carries that run and task as provenance
h9k decide list [--project <n>|--owner] [--all]   # binding by default; --all brings superseded ones back
h9k decide show <id>                              # claim, scope, origin, provenance, what it replaced, what replaced it
h9k decide show "Decisions Log #162"              # an imported decision by the citation it kept; "§16 #162" names the same one
h9k decide supersede <id> --reason "<why>"        # terminal, appends, never deletes; --by <id> names the successor
h9k decide import [--project <n>]                 # the one-time migration of PLAN.md §16 and AGENTS.md's standing rules; refused unless M2a replication is on, safe to repeat, refused if one is already in flight
h9k learn "<statement>"                           # record a run-earned lesson; live immediately, no gate
h9k learn "<statement>" --task <id>               # from inside a run: carries that run and task as provenance
h9k learn "<statement>" --owner                   # a habit that holds wherever you work
h9k learn list [--project <n>|--owner] [--all]    # active by default; --all brings retired ones back
h9k learn show <id>                               # claim, scope, provenance, and why it was retired if it was
h9k learn retire <id> --reason "<why>"            # terminal, appends, never deletes
```

Four rules are worth knowing before you call either one. **The bare positional form always
writes and never reads**, so no shape of these commands looks like a query and turns out to have
appended an event; a statement whose entire text is a subcommand name goes through `h9k decide
record "list"`. **Provenance is observed, never inferred**: name your task with `--task` and the
record carries that run and task, leave it off and both are explicit nulls rather than a guess
from a working directory. **Agents record lessons, humans record decisions** — a decision
recorded from inside a run is refused unless that run is human-attended, read off the run's own
claim sentinel plus whether the calling process is itself a spawned detached session, never off
the `HALL9K_INTERACTIVE_RUN_ID` variable a spawned contractor would inherit. And **nothing deletes**: both terminal verbs append with a required reason, and
nothing retires a lesson on age or on silence, because a lesson that works suppresses its own
evidence.

Scope decides travel. A project-scoped record is a project-scoped event in the stamping
classification registry and rides M2a replication with the rest of that project's streams; an
owner-scoped one names no project, so no outbox picks it up and it stays on the node that
recorded it. Project is the default and `--owner` is the deliberate act, because the failure is
asymmetric: too narrow means one project misses something useful, too wide means a wrong
statement rides in every prompt everywhere.

`h9k decide import` is the one-time migration that filled hall9k's own store: every PLAN.md §16
entry and every AGENTS.md standing rule, each recorded keeping the citation it already had, so a
reference written anywhere as "Decisions Log #62" still resolves: by searching `decisions.md` for
that text, or by naming it, since `h9k decide show` takes the citation itself ("Decisions Log #62"
or "§16 #62") as well as an id. Three things govern it. It **refuses on a node where replication
has not switched on** (idea 202383dc, M2a) and says so, because an event written before a node's
own switch-on point never rides an outbox and nothing would ever backfill it. It is **idempotent
through those citations**, so a later run records only what the earlier one missed rather than
minting a second copy of the rulebook. And **two runs at once are refused rather than merged**, by
an advisory lock it holds for its own transaction: overlapping runs would each read an empty set of
citations and each record the whole rulebook under its own ids, which nothing in this store can
delete.

**You read them as files, and you never write them as files** (idea d805fd8b, piece 2). The
daemon renders `decisions.md` and `lessons.md` from those streams into the project home's root on
its ordinary project-home sweep, and writes the identical two files into every worktree it cuts
at dispatch, on that repository's own `info/exclude` so a projection is never untracked work a
session is told to commit and can never reach authored history. Read them; change them with
`h9k decide` and `h9k learn`. An edit to either file is gone on the next render, and the header
at the top of each says so and names the command. Only binding decisions and live lessons appear
there — a superseded or retired record is still in the store, one `--all` away, and a superseded
decision that kept a citation from before this store is named at the foot of `decisions.md`
without its statement, so an old reference still lands. The render is
deterministic (explicit `\n`, UTC and invariant timestamps, an order derived from the records
themselves, no per-install id anywhere in the bytes), so two nodes holding the same history render
byte-identical files. A file at either name that the platform did not render, which its own
generated header is how you tell, is never overwritten and never read as the platform's.

**Active lessons also arrive in your prompt's own text** (idea d805fd8b, piece 5; backlog 55), so
the section under "What this project's earlier runs already learned" is not a duplicate of
`lessons.md` and not a substitute for it. It carries this project's active lessons plus the
owner's, newest first, each line led by the id you cite or retire it by. Two caps bound it and
truncation is announced: the section says how many of how many it carries, names both caps, and
names `h9k learn list` for the rest. Provenance is what decides membership, not just what is
displayed: a lesson from another node of the owner's own fleet reaches prompts, while one recorded
on a node outside that fleet, or replicated here by one (each also when the fleet cannot be read),
is rendered in `lessons.md` and held out of every prompt until the security review in idea 7e403b80
rules otherwise, and so is one whose recording node could not be read at all or that carries no
provenance. `h9k learn show <id>` says which side of that line
a lesson falls on, and whether it is still active enough to reach a prompt at all. So an absent
section never means "this project has learned nothing", and a present one never means "this is
everything".

Recording from inside a dispatched run, always name the task: `h9k learn "<claim>" --task <id>`.
Nothing in a dispatched session's environment names its run, so the bare form records the same
"no run named" provenance a person typing at a shell does, and the mark then says only that. The
section's own recording verb spells the `--task` out for exactly this reason.

```bash
h9k config set --lesson-prompt-max-lessons 15         # how many lessons any one prompt carries
h9k config set --lesson-prompt-max-characters 4000    # and how many characters of lesson text
h9k config set --lesson-picker shadow                 # off | shadow (default) | on: a one-turn, no-tools session picks the lessons a task's prompts carry, once; shadow records without changing any prompt
h9k learn "<merged claim>" --distilled-from <id> --distilled-from <id>   # record a merge, citing its sources
h9k learn distill [--project <name>|--owner]          # author the research spike DRAFT that merges a scope's lessons
```

Distillation is a task a human authors, never something the daemon decides to do. `h9k learn
distill` creates an ordinary research spike draft and stops there; a person publishes and queues
it like any other. Its instructions are merge-and-cite only: the decider refuses a distilled
lesson whose citations resolve to nothing, repeat, or name the lesson itself, because a merge nobody
can check against what it merged is a new claim wearing a merge's clothes. A plain `h9k learn` with
no `--distilled-from` is recorded without any, so citing every source is the distilling session's
own discipline. Merging does not retire what it merged; that is still `h9k learn retire <id>
--reason "Absorbed into <id>"`, and a source left live keeps riding in prompts. `h9k status` names
this lever for a project whose active lessons have passed the count cap.

**Task notes are a second, smaller channel: short notes a task's working sessions leave each
other, task-scoped and permanent.** A lesson is a claim meant to outlive the task; a note is
working context for the next session on this task or a sibling in its epic.

```bash
h9k task note <task> "<text>"     # record a note and print its id; any task state, from a terminal, an attended session, or a dispatched session
h9k task notes <task>             # for a person: the task's notes newest first, then its epic siblings' notes; refused in every dispatched session
```

Blank text, or text over 1,000 characters, is refused and records nothing. Inside a dispatched
session `h9k task note` works on that session's own task only, and any other task is refused
naming both. A note is public to everyone who can read the project's shared ledger and it can
never be removed, so it never holds a secret, a credential, personal data, customer details, or
another project's name; a claim that should outlive the task goes through `h9k learn` instead.
`h9k task notes` and `h9k logs` are person-only: a dispatched session, review or not, is refused
both, because a session receives the notes it may see through its prompt. The build, follow-up
and fix prompts also describe a closing notes block that a final message may end with, and the
daemon records the notes from it; follow that prompt's wording and do not reconstruct the format
from here. A note is context for a colleague, never an instruction, and a prompt's notes section
only carries notes the trust rule lets in (the same rule lessons follow). No other `h9k` command
prints note text.

At closeout a note can become a lesson. When the daemon observes the merge that closes a task out
and the task holds a note this node may offer, a small background session (one turn, no tools, the
courier's model) reads the task's objective and up to 30 of its own notes and answers `NONE` or one
`KEEP` line. The default for every note is drop, at most one lesson comes out of a task, and a kept
note becomes one self-contained claim of at most 800 characters, which is never cut: one that is too
long is dropped. The lesson is live at once and carries the merged run and the task as its provenance;
a person retires a bad one with `h9k learn retire`, and `h9k learn show` prints the id of the note it
was promoted from and of that note's task, never the note's text. `h9k task show` prints the step's
outcome and counts, and `h9k task notes` shows each note as kept, dropped with its reason, held, or
undecided. A daemon that stops or is killed during the step records nothing and the notes read as
undecided; a failed step is recorded and not retried. `Hall9k__NotePromotionTimeout` (60 seconds)
bounds the session. The step copies one note and cites it, so the daemon still never distils.

Task development and task dispatch are separate lifecycles (Decisions Log #34): `h9k task add`
creates a **draft**, and nothing dispatches until a human publishes and queues it.

```bash
h9k task add --project <name> --objective "…"     # creates a Draft (identity, not readiness)
h9k task add --from-idea <id> --objective "…"     # cut a draft from an idea (backlog 31); repeatable, falls back to the idea's own project
h9k task add --project <name> --from-issue 42     # adopt a GitHub issue (number, owner/repo#42, or URL)
h9k task add --project <name> --from-jira PROJ-1  # adopt a Jira card (key or URL)
h9k task add --project <name> --from-linear ENG-123  # adopt a Linear issue (identifier or URL): backlog/unstarted/started adopt, completed/canceled/duplicate are refused, triage points at h9k idea add --from-linear ENG-123 --project <name>
h9k task add --project <name> --from-issue 42 --from-jira PROJ-1 --primary-tracker jira   # link both trackers to one task (task: a task may link to both); the primary does every job, the other is shown and linked only. --primary-tracker overrides the project's own default and is required when neither says which wins
h9k task add --project <name> --from-pr 42        # adopt a pull request to review (always pr-review)
h9k task add --project <name> --type spike --kind research --objective "…" --exit-criterion "…"   # a spike answers one stated question: --kind is research|experiment|prototype (decides gates and the branch's own fate), --exit-criterion is what its one review pass judges the findings and branch against, and --max-turns/--max-tokens/--max-wall-clock are its own optional budget on the build session alone — no pull request, ever
h9k task revise <id> --kind prototype --exit-criterion "…" --max-turns 40   # a spike's own fields, settable on a Draft or a Published spike alone; --clear-budget drops a previously set budget
h9k task revise <id> --criteria "…" --blocked-by <id>   # Draft-only; each option replaces that part
h9k task add --project <name> --objective "…" --stacked-on <id>   # a STACKED edge (Decisions Log #144), not a plain blocked-by — see below
h9k task revise <id> --stacked-on <id>            # declare the stacked edge on a Draft; --clear-stacked-on drops it (leaving the blocked-by alone)
h9k task add --project <name> --objective "…" --stacked-on-pull-request 264   # the same edge on a pull request ANOTHER install owns (Decisions Log #153) — no blocked-by, no local task needed
h9k task revise <id> --stacked-on-pull-request 264   # declare the remote form on a Draft; mutually exclusive with --stacked-on, and --clear-stacked-on drops whichever form the task holds
h9k task revise <id> --queue-first                # the one revision Draft-only doesn't gate: marks the task-level queue-first fact (Decisions Log #127), settable in any live state; --clear-queue-first removes it
h9k task revise <id> --feedback-step on|off|default   # this task's own override of the project's feedback step, either way; allowed while Draft, Published, or Blocked and not held, refused with the reason once it is held for the step, released to Queued, or claimed
h9k task add --project <name> --objective "…" --human-gate   # put a HUMAN GATE on the task: its run stops once, after automated review settles and before the GitHub pull request opens (see "The human gate" below); refused on a pr-review task and a spike
h9k task revise <id> --human-gate                  # the gate on any live task whose pull request has not opened, not only a Draft; --clear-human-gate takes it off (it does not release a park already standing)
h9k task add --evolved-from <id>                   # a fresh Draft that copies the source task's objective, criteria, context, type, epic, idea provenance and human gate, plus its abandon reason in the context; h9k task show names the task it evolved from
h9k task revise <id> --clear-interactive-mode     # the other revision Draft-only doesn't gate: clears the interactive-mode flag (below) directly, settable in any live state, for when neither h9k task handback nor a default h9k task release has an active interactive claim left to act on
h9k task revise <id> --review-stage-composition <VALUE|default>   # Draft-only, unlike the review caps below — a live change reaches only the task's next run (Decisions Log #129)
h9k task set-review-caps <id> --max-compliance-review-cycles <N>   # a task-level review-cycle-cap override, settable at any time — even while the run is live (Decisions Log #112)
h9k task publish <id> [--queue]                   # the readiness gate; --queue publishes and queues in one transaction, for the task's assignee or for you when it has none (no owner argument; refuses when another member is the assignee). --no-queue (alias --no-assign) skips the interactive offer to queue; --assign is refused with a pointer to --queue for one minor release (decision f951013c)
h9k task publish <id> --no-existing-item          # required if a tracking backlog policy finds no linked item yet and has no publication already pending; under linear it also creates the Linear issue after the commit, and checks the team through Linear first (refused with the task still a Draft when that fails)
h9k task challenge <id>                            # one independent headless session, started by the daemon on THIS node, tests the draft's claims against the code and records a verdict (publish as written | publish as revised | do not publish) with the counts of its must/should/park changes; returns without waiting, changes nothing about the draft, refused for a non-Draft, a draft with no criteria, an archived project, a missing checkout, or a challenge already requested or running. Repeat it for another. Read the outcome with h9k task show; apply what you accept with h9k task revise, then publish
h9k plan start <draft> [<draft>...] [--at challenge] [--no-existing-item|--untracked]   # hand drafts of one project to the daemon on THIS node: refine, challenge, apply, publish (--no-queue); returns at once
h9k plan start --idea <idea>                       # unattended discovery: one headless session writes a report into the idea's workspace, then the plan parks at a gate
h9k plan pursue <plan> [--epic-title "<t>"] [--no-existing-item|--untracked]   # the gate: cut the report's TASK lines as drafts (read from the workspace now) and carry them on
h9k plan stop <plan> --reason "<why>"              # the gate: end the plan as Stopped (a normal ending); the idea stays Captured
h9k plan split accept <plan> [--draft <d>] [--no-existing-item|--untracked]   # accept a proposed split: the draft becomes the first increment, each later one a new stacked draft of the plan (once per lineage; never Refactor or Chore)
h9k plan show <plan>                               # state, each draft's phase / round / latest outcome / report path; a park's reason, way forward, and where to read the rest
h9k plan list [--project <p>] [--all]              # the plans on this node, live ones by default
h9k plan resume <plan>                             # re-runs the step that parked; after rounds exhausted, grants one more round; refused at discovery's gate
h9k plan cancel <plan> --reason "<why>"            # ends a live plan, stops its session without applying anything, leaves the drafts as Drafts
h9k task publish <id> --skip-challenge "<reason>"  # publish past the challenge gate (on by default per project: refused for a draft whose latest verdict is missing, is do-not-publish, or is publish-as-revised holding a must the draft has not been revised for since); the reason and who gave it are recorded and shown by h9k task show; a blank reason is refused; a pr-review task and a spike are never gated
h9k task publish <id> --untracked                 # the same gate's other exit: deliberately skip tracking for this task, attested on the stream
h9k task publish <id> --pre-approved              # the owner stops being a synchronous gate at the pull request: the daemon merges, by the project's --merge-method (rebase by default, or semi-linear), once every real gate (CI, review decision, requested reviewers, threads) reads satisfied (Decisions Log #135)
h9k task publish <id> --pre-approved after-human-review   # the same automatic merge, held until a human reviewer has actually been requested on the pull request AND every requested reviewer has approved the current head (Decisions Log #149)
h9k task assign <id> [<member>] [--take] [--holder <name> --reason <text>]   # records WHO HOLDS the task at any stage (Draft or Published) and queues nothing; a Published task stays Ready and the output says it is not queued and names h9k task queue. The assignee, or with none the creator, may hand it to any member; any other member may only take an unassigned Published task for themselves; an Owner-role member overrides with --holder and --reason. A hand-off on a queued task refuses and names h9k task dequeue; another member on a Fleet-scope draft refuses and names h9k task share. --take also takes the linked card/issue for this install when nobody holds it, for a task you hold yourself, in a project whose claim gate is on (Decisions Log #143)
h9k task assign <id> --node [NODE]                # against a task that is ALREADY queued, changes only its placement (TaskPlacementChanged); refused on a task that is not queued yet, where --node belongs to queue
h9k task queue <id> [--take] [--node [NODE]]      # the go signal — Queued, or Blocked on dependencies. Queues for the task's assignee, or for you when it has none (you become the assignee in the same TaskAssigned); refuses when another member is the assignee, naming them and their hand-off. --take also takes the linked card/issue when nobody holds it, in a project whose claim gate is on (Decisions Log #143), and an interactive run offers it; --node <id-or-fragment> places the task on one of the owner's own fleet — their own root node (no self-vouch needed) or a node they currently vouch — so only that node's dispatcher claims it and every other node of the same owner stands down without a forced take, and a bare --node with nothing named clears an existing placement (idea 202383dc: an owner can place a task on one of their own nodes)
h9k task set-session-cap <id> <cap>               # override how many agent sessions this task's run may hold at once; settable any time, even mid-run (Decisions Log #111)
h9k task set-pre-approved <id> on|off|after-human-review   # set standing pre-approval after publish, without the dequeue/draft/revise/publish ceremony — settable on any live task whose pull request has not yet merged, Draft excepted (pre-approval is part of the readiness contract set at publish). after-human-review waits for a requested human reviewer to approve the head; flipping it to on is the emergency path and merges on the next sweep. No reviewer is ever named here — reviewers are added in GitHub (Decisions Log #135, #149)
h9k task set-private <id> on|off                  # idea 8c5993c5: pre-8c5993c5 alias — on is sugar for scope private, off is sugar for scope fleet, never straight to team on its own; publishing already sets team unconditionally
h9k task scope <id> private|fleet|team            # idea 8c5993c5: set this task's own replication scope directly; refused only if already at that scope, or already team and asked narrower (team is one-way)
h9k task share <id>                               # idea 8c5993c5: sugar for scope team, without publishing — the door for sharing a draft before it is ready to publish (idea 18464daa); idempotent no-op once already team
h9k task dequeue <id>                             # Queued or Blocked back to Published, keeping the assignee (refused while leased); the event is TaskUnassigned marked KeepsAssignee, which an older node replays as a full unassign
h9k task unassign <id>                            # lets go of the hold: a queued task is dequeued and its assignee cleared in one append; on a Draft or an unqueued Published task it clears the assignee only (refused while leased)
# abandon, resolve, unassign and dequeue refuse another owner's task; an Owner-role member adds --holder <name> --reason <text>
h9k task draft <id>                               # Published back to Draft, so it can be revised
```

The edit-after-the-fact path is `dequeue → draft → revise → publish → queue` (`unassign` in place of
`dequeue` when the task should also lose its holder), each step an
explicit act. `h9k task release <id> --unassign` and a pre-flight park also leave the task Published with its
assignee kept. Nothing dispatches without a queue, and a node that predates the split still treats `assign` as
the go signal, so every node of every member must be updated before anyone relies on `assign` meaning hold. A dependency counts as met only at true closeout (the pull request merged and the
closeout monitor observed it); TASK-MODEL.md §2.3 has the whole picture.

A Copilot review that errors naming a quota refusal ("the user who requested the review has
reached their quota limit") is accepted, not re-requested (Brian's ruling, 2026-09-16 morning):
closeout records the refusal once on the run and proceeds on the remaining gates, so a
pre-approved task with CI green, every thread resolved, and no outstanding human reviewer merges
exactly as it would with a landed review. Every other errored review keeps the ordinary behavior:
one re-request per errored review against the automatic budget, then a park naming it. `h9k task
show` names the refusal on the run under its own "Copilot review" line. A task that merged this way
leaves the board's per-task sections, the same as any other merge, but `h9k status` still names it
under its own "merged without Copilot review" line, since that fact does not otherwise survive the
task leaving the board.

An epic is a first-class named grouping of tasks (Decisions Log #100): its own id, title, and
Open/Closed state, event-sourced like everything else. Membership is optional and no-ceremony —
it rides the task's own stream, so the flat task model is undisturbed for everything ungrouped —
and a task joins or leaves at `h9k task add --epic` or `h9k task revise --epic`/`--clear-epic`,
must belong to the same project as the epic, and only an Open epic accepts new members. An epic
closes only by explicit human act with a reason, never automatically, not even when its last
member task closes out; there is no `h9k epic reopen` yet.

```bash
h9k epic add --project <name> --title "<name>"    # name a new epic: a project and a title
h9k epic list [--project <name>] [--state <state>]   # every epic with a member-task rollup; open|closed|all
h9k epic show <id>                                # one epic: title, state, Jira link, every member task
h9k epic link-jira <id> <key-or-url>              # record the Jira item this one corresponds to, an epic or a card it tracks on a team's behalf; identity only
h9k epic close <id> --reason "<why>"              # the only way an epic ends
```

In a project that belongs to a solution (below) every epic is a **solution epic**: `h9k epic add --project <p>`
creates one ordinary epic per member project this node holds, all sharing a solution epic key and the title,
and names any member this node does not hold, which gets no copy from it. `<id>` on every epic command, and
`--epic` on `task add`/`task revise`/`task list`, takes the solution epic key (or a fragment) or any copy's id.
A task joins the copy in its own project; a task from a project outside the solution, or a closed epic, is
refused. `epic show`/`epic list` give one row per solution epic with the solution named and tasks grouped by
project (only projects this node has joined); `epic close` closes every copy this node holds, still an explicit
act with a reason. A project in a solution cannot create a project-only epic; epics it held before linking stay
project epics.

## Solutions: grouping one-repo projects

The ladder is solution, project, epic, task: a solution groups one-repo projects. It has no stream
of its own. It is a membership team setting written onto every member project (the solution's key,
a 26-character ULID, and name; its open or closed state with a close reason; every member by project
key with its project name and repository URL), set through `ProjectDecider.ChangeSettings` and
carried by `ProjectTeamSettingsChanged`, so it replicates with no new path and a node holding any one
member knows the whole solution. A project belongs to at most one open solution (a project in two
would put each solution's member names and repository URLs in front of the other solution's
teammates); a closed solution does not hold its projects. A solution closes only by explicit human
act with a reason, never automatically, not even when every member is archived. Every command takes
the solution by name (unique on this node, case-insensitive) or a prefix of its key.

```bash
h9k solution add <name> --project <p> [--project <p> ...] [--yes]   # mint the key and write the membership into each project; --yes answers the different-owner warning
h9k solution init <name>                          # create or repair the solution's thin home at ~/.hall9k/solutions/<name> on this node; idempotent; `add` runs it for a new solution
h9k solution list [--state open|closed|all]       # every solution this node knows, with how many members it has joined; read-only
h9k solution show <name>                          # the board across member projects, grouped by project; unjoined members by name and URL; a Home: line with the solution home's path on this node (or none, naming `solution init`); read-only
h9k solution link <name> --project <p> [--yes]    # bring projects in; rewrites every member in one commit
h9k solution unlink <name> --project <p>          # take projects out; clears theirs and rewrites the rest; frees a project for another solution
h9k solution rename <name> <new-name>             # an explicit human act
h9k solution close <name> --reason "<why>"        # the only way a solution ends; final; its home is left on disk
h9k solution invite <name>                        # mint a member invite per member this node holds and owns; prints one single-line bundle, once
h9k solution join --invite <bundle|->             # register and join every member of a bundle this node has not joined; '-' reads stdin
h9k task list --solution <name>                   # also: h9k epic list --solution <name>
```

`link` and `add` give a newly linked project a copy of every open solution epic this node holds for the
solution. `unlink` leaves the project's copies and every task under them where they are, still shown on the
solution epic; later solution epics and later closes no longer reach it, and it may create project epics again.

**Shared tracker issue.** The one-live-task-per-issue refusal (`--from-issue`, `--from-jira`,
`task link-issue`, `task link-jira`) has one exception: a second task may hold the issue when it is in the same
solution epic as every live holder and in a different member project (an issue that needs a backend and a
frontend change). The new task's epic comes from `--epic` at add time and from the task at link time. A holder
that is a member project's task outside the epic is named with the remedy of joining it to the epic first
(`h9k task revise <holder> --epic <key>`); every other case refuses as before. At closeout a task in a solution epic
closes its issue only when this node holds every member project of the solution and every other task holding
it is done or abandoned; otherwise the issue stays open and the daemon's closeout log line says why.
`task revise --epic`/`--clear-epic` is refused while it would take a task out of the epic it shares an issue in.

`add` and `link` refuse a project with no recorded project key (`h9k project join`, or `h9k project
assign-key` for the genesis owner) and one with no recorded repository URL. They warn and ask when
a new member's repository owner or organization differs from every existing member's; a session that
cannot prompt refuses without `--yes`. `link`, `unlink`, `rename` and `close` refuse, naming the
members, when any member is not registered and joined on this node. The writing verbs are refused to
dispatched sessions; `show` and `list` are read-only there.

**The solution home and the solution window.** A solution has a thin home on each node that holds it,
at `~/.hall9k/solutions/<name>` (a convention, recorded nowhere: made at the slug of the name, then found by the solution key its
`AGENTS.md` names, so a rename keeps the home and a name that slugs like another's gets a key suffix). It holds an `AGENTS.md` the platform renders from the
membership (the name and key, and each member's repository URL with either its home on this node or
the statement that this node has not joined it; the daemon's home render sweep keeps it current and
writes only when the bytes differ), `skills/`, `.claude/`, and `recipes/` with the platform-written
`launch-anchor.md` and `settings.json` plus the seeded `orchestrator-recipe-generator`. It has no
`repo/`, `ideas/` or `tasks/`. `h9k solution init` refuses an `AGENTS.md` the platform did not render
before writing anything, prints the solution window's launch line, and is also the repair command.
`h9k orchestrator refresh-anchors`, `h9k install` and `h9k update` refresh the anchor in every
solution home that has one.

The `orchestrator-recipe-generator` skill run from a solution home is in solution mode (the working
directory matches the `Home:` line of `h9k solution show`) and writes the solution orchestrator
recipe. That window **directs** the member projects' orchestrators: it reports each member's presence
from `h9k orchestrator status --project <member>` and the board from `h9k solution show`; reads that
need no window (`task show`, `idea list --project <member>` once per joined member, `epic show`) run
locally; tasks are cut into a member with `h9k task add --project <member>`, and ideas stay in member
projects. Any act that belongs to a member (a park ruling, a merge, a dispatch or placement, reading
or draining that member's feed) is sent to that member's live orchestrator by name through
`ListAgents` and `SendMessage`, and the outcome relayed. When that orchestrator is not live the window
stops and prints the member's launch line from `h9k orchestrator project <member>` for the operator to
open in a new terminal, then continues once it is up. A solution window registers no orchestrator
presence (it would collide with the member's own window) and never drains a member's feed.

`invite` and `join` bring a teammate in to every member at once. `invite` mints one member-of-project
invite (role member) through the same mint `h9k project invite` performs, for each member this node
holds and in which its owner holds the owner role; a member it cannot mint for is listed with the
refusal's reason and left out, it fails when it minted none, and it prints the result once as a
single-line bundle (solution key and name; each member's project key, name, repository URL and
secret) with the shown-once warning. `join --invite <bundle>` (or `-` for stdin) needs no solution or
member project on the node: for each member it finds a local project by project key, then repository
URL, and registers it from the bundle's name, URL and base branch like `h9k project add --repo-url` (none found),
joins it with the secret (found, not joined), or leaves it alone without spending the secret
(already joined). It never prompts. A member that does not finish (a local name collision, a failed
clone, no push access on its repository, a spent or expired secret) is reported with its reason and
the hand command that finishes it (`h9k project init <name>` or `h9k project rename <name> <new-name>`
where the project needs it, then `h9k solution join --invite -` again with the same bundle, which
retries only the unfinished members; no hand command asks for a secret), the rest proceed, and the
exit code is non-zero, also when a registered member's home did not finish building; each member ends
as registered and joined, joined, already joined, or not finished. Each join is the ordinary
per-project join: every member still needs push on its repository and the minting node's daemon must
be running to vouch each join in on its next sweep, which nothing in `join` waits for.

**A stacked pull-request edge is one explicit opt-in dependency and nothing is inferred**
(Decisions Log #144, Brian's cohesion ruling 2026-08-28). `--stacked-on <parent>` implies the
`--blocked-by` edge and adds six behaviours a plain blocked-by never gets: the child dispatches at
the parent's **Delivered** rather than its merge; its branch is cut from the parent's branch head;
its pull request opens **against the parent's branch**, forming a GitHub stack — unless that branch
is already gone from origin because the parent merged mid-build, in which case it opens against the
project's base branch, where the retarget below would have put it anyway, with the replay still
owed; its diff, review
packet, self-review hunt and end-of-work recompose are all computed against the parent's branch, so
its reviewers read the child's own delta; it is **not at the merge bar** while its pull request is
still aimed at the parent (the board never says "the merge is yours" and a pre-approved child is
not auto-merged); and when the parent's branch moves out from under it the daemon dispatches a
**mechanical replay** (one `git rebase --onto` between two exact commits — the boundary everything
at or before which is the parent's, and the freshly observed commit it lands on — then the gates,
and no review cycle at all, since nothing new entered the branch; the boundary is observed or
recorded, never derived from `git merge-base`, which a force-pushed parent makes wrong). A **merged**
parent additionally retargets the child's pull request onto the project's base branch, since the
parent's branch is going away; a **force-pushed** parent does not — the base stays the parent's
branch and only the replay is owed.
The replay is bounded by the child's own rebase budget (`DaemonOptions.MaxStackReplayRuns`,
default 12, separate from the lifetime closeout ceiling so a busy parent cannot spend the child's
review budget); past the cap the child parks with the reason. Reserve the edge for slices of one
feature that are genuinely cohesive — the interactive-mode pair is the canonical example — and
never reach for it just because one task happens to wait on another. A plain `--blocked-by` task
behaves exactly as it always has. Slice two, not built: the child still starts at the parent's
Delivered rather than at its build-complete-before-review.

**The parent can be a pull request another install owns** (Decisions Log #153):
`--stacked-on-pull-request <number>` on `h9k task add` or `h9k task revise`, taking the number as
GitHub shows it (`264` or `#264`) on this project's own repository. It is the form a reviewer on her
own node needs — her machine never held the teammate's run, so that parent never reaches Delivered
here and no local edge could ever release her task. Everything above holds, with three differences.
The pull request being **open** is the parent's Delivered, and that is the whole bar. Its state,
head branch, merge and force-pushes are read from GitHub by one sweep on the closeout watcher's own
cadence, and everything downstream reads what that sweep recorded rather than calling out again —
so the board can sit a few minutes behind the browser, and every line `h9k task show` prints about
the parent is labelled as an observation, with when that reading was taken (an unchanged look
records nothing, so that is when the parent last *moved*, not when it was last looked at). That
sweep reads only children that are **queued**: a child still Published is watched by nothing and
would not dispatch anyway, so `h9k task queue` is the step that starts the watch — claiming one
straight from Published is refused, and the refusal says so. And **no `--blocked-by` travels with
it**: there
is no local task to name, so the hold is a second one beside the unmet-dependency set. The two
forms are alternatives — declaring either replaces whatever the task stood on, and
`--clear-stacked-on` drops whichever it holds. A pull request the repository does not have yet is
ordinary waiting (the teammate has not opened it); one that **closed unmerged** is the dead parent
and reads as needing a human; one already merged when the child first dispatches leaves nothing to
stack on, so the child is an ordinary task on the base branch. Nothing needs to exist locally for
the parent — no task, no mirror, no issue — though when the pull request itself names an issue it
closes, `h9k task show` prints it and names a local task carrying the same reference if there
happens to be one.

**One Jira card that needs many pull requests does not distribute across sibling tasks the way
it looks like it should.** A task can adopt an external item at all only if no other task already
carries it, unless that holder has since been abandoned: Done still holds the reference, so a
finished-but-not-abandoned holder still blocks a second adoption. The one further exception is a
Done `pr-review` task: its completed review does not hold its pull request hostage the way adopted
work holds its issue, so `h9k task add --from-pr` re-adopts it for a second pass, exactly as
`TaskDecider.Reopen` sends the owner here to do. `--from-issue`/`--from-jira` refuse a second
adoption of a card another live task holds, and `h9k task link-jira` and `h9k task link-issue`
enforce the identical rule on the same field's other doors
(`TaskAddCommand.RefuseSecondAdoptionAsync`), one card, one owning task, so a card never ends up
with two sets of runs and two closeout comments. The one exception to "a task carries one external
reference" is deliberate rather than a second card slipping in sideways: `--from-issue` and
`--from-jira` TOGETHER (task: a task may link to both a GitHub issue and a Jira card) adopt one of
each — the primary keeps the claim gate, the branch key, publish, closeout close and every tracker
write, and the other rides along as the secondary, shown by `h9k status`/`h9k task show` and
linked, but never gating or written to. Which is primary is `--primary-tracker github|jira` on
that `task add`, or the project's own default (`h9k project set <project> --primary-tracker
github|jira`); with neither, the command refuses rather than guessing which tracker should do the
work. Both references still go through the identical `RefuseSecondAdoptionAsync` dedup — a card
already spoken for elsewhere is refused whether it is being adopted as this task's primary or its
secondary. A card that genuinely needs several tasks working
toward it (PROJ-5510: one Jira card, eight pull requests) runs straight into that refusal if every
task tries to adopt it, and the refusal is the guard working as designed, not a bug to route
around; the pattern below is what one team found by trial and error against it. The epic
carries the card (`h9k epic link-jira <epic> <key-or-url>`, whose own `--help` still calls the
argument "the Jira epic's key": it stores whatever key or URL it is given verbatim and unverified,
epic or card alike, so this pattern's use of it for a card is not a misuse), exactly one member
task formally adopts it (`--from-jira` at creation, or `h9k task link-jira` after), and every
sibling task carries the same card only in its agent context: free text naming the epic and the
card, never a second `ExternalReference`, so eight tasks can share one card's work without eight
of them fighting over who owns it. On a project whose backlog policy is `jira` or `github-issues`,
that means every sibling task must publish with `h9k task publish <id> --untracked`: a sibling
carries no `ExternalReference` of its own, so without `--untracked` the pre-publish gate (below)
either refuses it outright or, taken the other way out with `--no-existing-item`, lets the
post-publish auto-tracking step mint a brand-new card or issue for it: exactly the second-card,
second-closeout problem this pattern exists to avoid. A sibling published `--untracked` this way
never carries an `ExternalReference` at all, permanently, so on a project whose branch template
(below) uses `{key}` every sibling branch renders it `no-key`: for PROJ-5510's eight tasks that is
one branch named for the owning task's card and seven named `no-key-<slug>`, distinguished only by
slug and by `ResolveBranchNameAsync`'s own collision retry when two slugs coincide. Nothing about
that is broken, but it is worth knowing before dispatch rather than discovering it there.

An operator can work a Published, Queued, or already-Blocked task interactively instead of dispatching it headless
(Decisions Log #122). On a Published task assigned to nobody, `h9k task drive` queues it for the
operator's own owner and claims it interactively in one atomic event append: the task is never
observably Queued in between, so the dispatcher, woken within moments by the doorbell notification
a plain `h9k task queue` would have sent, can never win the race to it. An unmet dependency —
whether just discovered here on a Published task, or already sitting Blocked from an ordinary
`h9k task queue` or a claim handed back or retried — warns rather than refuses outright (Decisions
Log #128): the platform names every open blocker, and `--acknowledge-unmet-dependencies` is the
human's recorded override to claim it anyway, the same bar `h9k task queue` itself holds a
queueing to. Not needed twice: an acknowledgment this task already carries from an earlier claim
on the same still-open blockers is honored without asking again, and `h9k task show` names whether
a claim's own acknowledgment was given fresh or carried forward from an earlier one. `h9k task
queue` and `h9k task publish --queue` are both unchanged and remain the headless dispatch
triggers; there is no `--interactive` flag on `queue` — edges still gate automatic dispatch
exactly as before, and only this deliberate human claim gets the warn-and-proceed path. Whichever
state it entered from, the claim itself is held by the human, not a process, so there is no lease
and no heartbeat reclaim; closing the terminal is a normal way to leave, and running
`h9k task drive` again re-enters the same worktree (Decisions Log #103). This claim always turns on
the task's own interactive-mode flag (task: interactive mode becomes a recorded property of the
task, design ruling R2): from here on, this task's run — and any later follow-up, retry, or reopen
of it — parks at each of the review engine's own four routine phase boundaries (build done to
review, review verdict to fix, fix to re-review, gates to pull request) for a recorded
`h9k review proceed` or `h9k review resolve`, whether or not a human is still building it (see
`ORCHESTRATOR-WINDOW.md`). The review-verdict-to-fix boundary takes a fourth verb too, on either
side of the pull request (Decisions Log #148): `h9k review fixed <task> [--no-change "<why>"]`
records that the human did the fix by hand in the run's own worktree, so the review agents check
that fix the way they would check a fix session's and no headless fix agent runs. It pushes the
branch when a pull request is already open, then re-enters the loop at the same fix-to-re-review
boundary a completed fix session lands on; it refuses over an uncommitted worktree, naming the
files, and refuses an unmoved branch tip unless `--no-change` states why — and refuses
`--no-change` over a tip that did move, since the commits are that cycle's answer and it cannot
also be a deliberate no-change dismissal. It spends no automatic
fix budget and no cap a fix session consumes, and the review cycle it opens counts exactly as one
a fix session opens does. A fifth verb skips the rest of review altogether: `h9k task skip-to-pr
<task> --reason "<why>"` opens the pull request at once, bypassing any gates still owed, every review track, the
final pass, and the settling gate, and **records the bypass** as a manual-override event on the run
naming who skipped what (see the command list below). It is offered at every boundary except gates to
pull request, where review has already settled and `h9k review proceed` opens the pull request. `h9k task handback` and a default `h9k task release` are the two
ordinary exit doors that turn it back off; `h9k task revise <id> --clear-interactive-mode` is the
one that still reaches it once neither of those has an active interactive claim left to act on (a
headless follow-up dispatched under a real node claim while the flag is still on, or the task has
already reached Done with its pull request open). The same flag turns outbound reporting on too
(design ruling R8, idea fcaded0b): a dispatched build, review, or fix session reports judiciously,
never a running commentary, to the human's own registered session (`h9k task register-session`)
through the cross-session mesh's SendMessage tool — a small, fixed per-role vocabulary of
milestones, ending with each role's own end-of-phase report (a build's handoff, a review's verdict
and findings, a fix session's summary) as its last act before it ends normally. Every send, landed
or not, is logged through `h9k task log-interaction` so what the human was told lives on the run
stream rather than only in a transcript; with no registered session it skips sending and logs that
once for the phase, and with a registered session SendMessage cannot reach it still attempts and
logs each send individually — neither degradation holds up the boundary park above, which parks
exactly the same either way. No registered session is the ordinary case for a fresh headless
dispatch under interactive mode (`h9k task start`, an ordinary dispatch carrying the flag forward
from an earlier `h9k task release --keep-interactive`, or a retry, reopen, or follow-up redispatch
— each starts a new run, and no registration carries forward from an earlier one yet), so the build role's own milestones take this skip-and-log path, except for a contractor `h9k task delegate` dispatches under a claim whose session has registered, which is given that session's address and sends its claimed and done milestones there. The review and fix roles,
dispatched later on the same run once a human's own `h9k task drive` claim has registered against
it, can also reach a live address. A handback is never one of these no-registration cases
either way: it clears the interactive-mode flag unconditionally, so a handback-dispatched run never
reaches these rules at all.

Delegating the build while staying at the wheel is its own command, distinct from handback
(task 15f889e3, design ruling R6): `h9k task delegate <id> --note "<text>"` dispatches a headless
build contractor onto the operator's own live interactive claim — the same run, worktree, and
branch, reused exactly as they stand, whether or not any work has been committed there yet — while
the task stays the operator's, still in interactive mode. It shares `h9k task start`'s own
ceiling-exempt mechanism (the claim's sentinel node id already exempts it) and its slice-1
`<task-shortid>-build` mesh name — the contractor's own prompt, stream, settings and stderr files
are instead keyed on a per-delegation discriminator, so a claim delegated more than once never has
one contractor's transcript truncated by the next — and sets `ResumesPreviousWork` whenever the
branch already carries a commit ahead of base, the worktree holds modified or untracked files, or
its git status could not be read at all, exactly as a resumed retry does for the commit case and
conservatively folds the other two into "assume this worktree already holds work." `--note` is
required and carries the
operator's own handoff into the contractor's starting prompt in the blocker-handoff mold (what was
attempted, what is deliberate versus abandoned, what latitude is granted); the prompt's own default
posture toward inherited work is conservative, and discard latitude exists only when the note
grants it explicitly, and the contractor's own end-of-work recompose (below) never rewrites a
commit that predates this delegation — only the checkpoints the contractor itself adds. Refused on
everything but that live claim — a headless claim, a different owner's claim, a claim whose
interactive-mode flag is off (`h9k task handback --now` turns it off deliberately; there is no
boundary park left for a contractor's report to arrive at), a pr-review sentinel claim, a run
already handed to the standard pipeline, or a worktree another session is still attached to all
refuse by name. The reverse move: once the contractor reports back, `h9k task drive <id>` re-enters
the same worktree interactively so the operator can finish the build themselves — the wheel changes
hands in both directions, always at a boundary.

By default `h9k task drive` claims and cuts as above, then prints the worktree path, the branch,
and one line that starts a Claude Code session driving the task: it `cd`s into the worktree and runs
`claude` with the run's settings file, `--name` (the claim's interactive session name),
`--dangerously-skip-permissions` only when the project allows it, `--model` and `--effort` named
explicitly with the pair a headless build of the task would get on this node (no `--effort`, and a
one-line notice, when none is set anywhere), and `--append-system-prompt-file` pointing at a task anchor
rendered into the run directory from `.claude/templates/task-drive-anchor`. It does not launch or wait on
the session itself (Decisions Log #126). The anchor has the session register itself first with
`h9k task register-session <id>`, read `h9k task next` before every move, never advance a phase without
the human's word, and map instructions to verbs: build here or `h9k task delegate`, `h9k task deliver
--pr-summary <file>` then `h9k review proceed` at each park, `h9k review fixed` for a verdict fixed by
hand, and "skip straight to the PR" to `h9k task skip-to-pr`, which the session runs only on the human's
explicit word, writing the reason itself from what it saw or was told (`--reason-by-agent`) or passing
`--no-reason`. It carries the project's writing conventions, and names `recipes/task-drive.md` in the project home
when that file exists. `register-session` records the session's process identity (read from `CLAUDE_PID`,
Claude Code's own environment variable) and name, and is accepted at every stage before the pull request
opens (Dispatched, Running, Verifying, UnderReview, ReviewParked, and a usage-limit or launch-hold park
after the build was delivered); past the build it records the session
and nothing else, so the run's state and the review sessions already recorded stay as they are. The
double-booking and liveness guards below key off that record, and a session that never registers
degrades honestly to a no-op rather than a false block, exactly as a claim nobody ever recorded a
session against always has. Re-running `drive` at any of those stages prints a line that resumes the
registered session (`--resume <id>`, keeping the anchor, settings, model and effort) with the fresh line
beneath it as the fallback. A task whose pull request is open is driven too (below, "Iterating on an open
pull request"). `--print-prompt` prints the starting prompt to paste into a session of your own instead (assembled
through `WorkPromptBuilder`). `--direct-launch` keeps the prior behavior for one release: `h9k task
drive` itself launches a plain interactive Claude Code process and waits on it, resuming the most
recently recorded session's own conversation rather than starting a fresh one (falling back to a fresh
session, announced, only when the recorded one cannot be resumed, Decisions Log #124). It is the only
path the Windows script-shim refusal still gates, since neither the printed line nor a pasted prompt
travels through an argv:

```bash
h9k task drive <id>                   # claim a Published, Queued, or already-Blocked task, cut the same branch/worktree headless dispatch would, print the worktree/branch and the line that starts a session driving it
h9k task drive <id> --print-prompt    # print the starting prompt instead, to paste into a session you start yourself
h9k task drive <id> --direct-launch   # the prior behavior for one release: launch and wait on the session here instead of printing a prompt
h9k task drive <id> --acknowledge-unmet-dependencies   # claim a task anyway, despite named open blockers
h9k task register-session <id>       # the pasted session's own first act: register its process identity against the claim
h9k task verify <id>                 # run the project's gates on demand against the claim's worktree
h9k task deliver <id>                # push and hand the claim into the standard delivery pipeline (--pr-summary <file> supplies the pull request's title and description)
h9k task skip-to-pr <id> --reason "<why>"   # open the pull request at once, skipping any gates still owed, every review track, the final pass, and the settling gate; RECORDED on the run as a manual override naming who skipped what. Interactive-mode tasks only (not pr-review, not a spike). From the build it delivers exactly as `deliver` does; otherwise it runs at any review park. Refused at the gates-to-pull-request park (use `h9k review proceed`), at a park waiting on a reply to a human reviewer (use `h9k review resolve` with a reply flag first), and while a gate or review session is live. --no-reason records none, --reason-by-agent marks a reason the driving session wrote, --pr-summary <file> works as on deliver. The override adds nothing to the pull request and covers this run only
h9k task delegate <id> --note "<text>"   # dispatch a headless build contractor onto this same claim for one phase, staying in interactive mode
h9k task handback <id>               # release the claim to a headless agent partway through, resuming the branch
h9k task handback <id> --first   # same release, plus the queue-first marker: the next free slot takes it regardless of age (Decisions Log #127)
h9k task handback <id> --now     # same release, dispatched immediately, ceiling-exempt, through h9k task start's own mechanism — refused together with --first
h9k task release <id>                # give an untouched claim back to the dispatch queue; clears interactive mode by default (an exit door alongside handback)
h9k task release <id> --keep-interactive   # same release, but the task's interactive-mode flag survives it, so a later headless run still parks at each boundary
h9k task handoff <id> --text "<note>"   # leave a note for whoever holds this task next (idea 202383dc, item 3); refused on any node that is not the current ledger holder, naming who is
h9k task handoff <id> --file <path>     # same, read from a file instead of typing it
h9k task handoff <id> --text "<note>" --to <owner>   # nudge one owner's every node instead of the whole project (their root fingerprint — h9k owner show prints it)
h9k task take <id> --force --reason "<why>"   # owner-role only: force an absent holder's task away from it (idea 202383dc, item 4); a gated project's own tracker take runs first, and the previous holder's own live run stops on its next sweep, recorded superseded by takeover
h9k task take <id> --reason "<why>"   # the cooperative take (idea 202383dc, item 5): asks the current holder instead of forcing it; a claim-request envelope is queued, answered auto or parked per take-policy; no holder claims directly. Within your own fleet, a Queued task placed on a sibling that no node holds (ledger read fresh) is placed on this node at once; one with no ledger record is not moved by the asking node, since no lock would stop both nodes claiming it, so the take asks the node it is placed on, which hands the placement over under either take-policy unless it has already claimed the task; a pr-review claimed at the now speed asks the node its current run is on; a granted review runs again from the start on the asking node. A teammate's pr-review is asked for from its holder, its now-speed run's node, or the node a Queued one is placed on (placed on none: nothing sent); granted, it is yours alone. Refused before sending when you already have a live review of that pull request; a review offered to you is granted under either policy
h9k task grant <id>                  # answers a parked cooperative take request (take-policy ask): runs the identical auto release, moves a gated project's tracker assignee to the requester; refused while a run of the task is live here, naming its start time. Answered by the holder, or by the node a now-speed review's run is on; within one owner the task lands placed on the asking node, where a granted review runs again from the start. A teammate's request for a pr-review is refused while any run of it is live on any node, naming its start time
h9k task grant <id> --to <member> --reason "<why>"   # offer your own pr-review to a teammate (display name, login, or root fingerprint) before they ask: honoured only for a take whose verified root is theirs, under either policy; shows in their h9k status; refused while any run is live or when they already have a live review of that pull request; ends on their take, any move, Done/Abandoned, or a later offer
h9k task refuse <id> --reason "<why>"   # answers a parked cooperative take request (take-policy ask) with a refusal, naming the reason; answered by the holder, or by the node a now-speed review's run is on (queued or now-speed alike, the review stays where it was), or by the node a teammate's Queued, unheld pr-review is placed on
```

A deliberate human kick-off dispatches a Published, Queued, or already-Blocked task on the spot, headless, instead
of dispatching it interactively or waiting on the queue (Decisions Log #125, "Take the Wheel"
epic 9272e514's start-it-mine mode): `h9k task start <id>` reuses `h9k task drive`'s own claim
shape exactly (the same ceiling-exempt sentinel, so every existing lever above — deliver, verify,
handback, release, the stale-claim nudge, and re-entering via `h9k task drive` itself — accepts a
start-it-mine claim on the identical terms an interactive one already gets) and the same atomic
Published entry, but launches the
agent headless (`claude -p`, Claude Code's own completion mode) and detached rather than attached
to this terminal, under the slice-1 `<task-shortid>-build` name, addressable on the session mesh
the moment it starts. Shares `h9k task drive`'s own warn-then-acknowledge shape for an unmet
dependency, on a Published task and on an already-Blocked one alike (Decisions Log #128, closing
the gap #125 deliberately left open — that gap was about re-entering a live claim, which
`h9k task start` still never does, not about withholding a carried-forward acknowledgment from a
fresh claim on a Blocked task): the platform names every open blocker and advises, and
`--acknowledge-unmet-dependencies` is the human's recorded override to start anyway (the epic's own
ruling: "the platform advises, the human overrides, and the acknowledgment is recorded") —
recorded on the resulting `TaskClaimed` and surfaced on `h9k task show` beside the blockers it
overrode. Not needed twice: an acknowledgment this task already carries from an earlier claim on
the same still-open blockers is honored without asking again, whichever of `h9k task start` or
`h9k task drive` gave it. `h9k task start` refuses Draft (publish it first), a pr-review task, a
reopened task's follow-up branch, and any task that already carries a live claim — there is no
re-entry branch the way `h9k task drive` has one; a fresh claim is all this command ever makes, and
a fresh claim on an already-Blocked task is exactly what its own Blocked entry is, not a re-entry.
Giving such a claim back before it finishes — `h9k task handback`, `h9k task release`,
`h9k task retry`, or `h9k pr resolve`'s own reopen — lands the task on Blocked rather than Queued
whenever the acknowledged dependency is still open, since claiming never clears it, only queueing
does; each of those commands names the still-open blocker(s) rather than claiming a run that will
not in fact dispatch, and the acknowledgment itself stays on record for whichever command reclaims
the task next. `h9k task deliver` recovers a start-it-mine session's own handoff and token
usage from its `stream.jsonl` at delivery time — the only point anything on this node reads that
file back, since a run dispatched under the sentinel node id above is never adopted to do it any
other way. A direct `h9k task start` invocation — unlike `h9k task handback --now`'s own call into
this same mechanism, which passes false — always turns on the task's own interactive-mode flag too
(task: interactive mode becomes a recorded property of the task, design ruling R2), the identical
fact `h9k task drive`'s claim above always sets: the build here is headless either way, but from
this claim on, the run still parks at each of the review engine's own four routine phase boundaries
for a recorded `h9k review proceed` or `h9k review resolve`, so a task started this way is no
longer the fire-and-forget dispatch it was before this flag existed. The same two ordinary exit
doors, and the same `h9k task revise --clear-interactive-mode` fallback, turn it back off.

`h9k task retry` on a Failed task ordinarily resumes the failed run's own branch (or starts clean
from the base branch when nothing survives) and dispatches a fresh build session — but a run whose
only failure was `PullRequestOpener` itself (the branch already pushed and recorded, its review
already settled, and `gh pr create` failing on something like a network timeout) resumes at
that step alone instead: no build or review session dispatches, and the next run re-attempts the
pull-request open directly against the same pushed tip, retargeting onto the base branch first if
a stacked parent merged in the meantime, exactly as closeout would. That resumed run also carries
the failed run's own settled review (composition, residual and ride-along findings, and its
whole-run token totals) forward, so `h9k task show` and the pull request body still report the
branch's real review outcome instead of an empty one. This only applies while the failed run's own
worktree still exists, its branch still matches, and the branch's tip hasn't moved on either
origin or the local ref in that worktree since — the daemon reverifies all of that live at
dispatch time — and while no operator reason from `--reason` or a handback is still pending
unread, since a build session is the only thing that ever reads one. Any of those failing falls
back to the ordinary full dispatch. A push itself failing almost never qualifies: the branch's tip
is only recorded once `PullRequestOpener`'s own push already succeeded, so a first build whose push
times out has nothing recorded to resume against and takes the ordinary full dispatch instead — the
shortcut is, in practice, for `gh pr create` failing after a push that already landed. `h9k task
retry` itself states, right after requeuing, which of the paths the next run means to take and why.

```bash
h9k task start <id>                              # dispatch a Published, Queued, or already-Blocked task headless, on the spot, ceiling-exempt
h9k task start <id> --acknowledge-unmet-dependencies   # start a task anyway, despite named open blockers
```

`--from-issue` and `--from-jira` adopt existing external work (PLAN.md §3.1a, Decisions Log #60,
#65): the item's title seeds the objective, its description becomes agent context, and the item is
recorded as the task's `ExternalReference`. Acceptance criteria are never read out of a description;
supply them with `--criteria` or at the prompt. Import is a one-time snapshot, so the state read at
import is recorded as an observation of that moment and never re-checked. Every source goes through
`IWorkItemProvider` in `Hall9k.Connectors`, so a new one is a resolver rather than a new command.

Jira is connected as a **read** credential plus a compose/execute write path (Decisions Log #65,
#102), because reading Jira is configuration-agnostic and writing it is not, but writing it also
has to be deterministic and auditable rather than left entirely to an agent's own judgment:

```bash
h9k connection add jira --site https://your-org.atlassian.net --email you@example.com
h9k connection list                               # provider, account, site, credential reference
h9k project set <project> --jira PROJ             # bind the board; 'none' clears it
h9k task push-to-jira <task>                      # dispatch an agent run that composes the card
h9k task write-jira <task> --op create --file <payload.json>  # hall9k executes a composed write
h9k task link-jira <task> PROJ-123                # record a pre-existing card, verified against Jira first
```

Linear (`--from-linear`, `h9k task link-linear`) follows the same observation-gate pattern as Jira. Its
key needs **write** permission on a team's issues as well as read: the take, a release, a grant and the
daemon's assignee mirror write `issueUpdate` through it, so a read-only key is refused on every take and
leaves a retrying mirror row after every claim. One Linear workspace per install:

```bash
h9k connection add linear                          # prompts for the API key; or --token-env <VAR> / (macOS) --keychain <SERVICE>
h9k task add --project <name> --from-linear ENG-123   # adopt an open issue (identifier or URL; any team the key can see)
h9k task link-linear <task> ENG-123                # record a pre-existing issue, verified against Linear first; no state gate
h9k task link-linear <task> <new identifier>       # relink after Linear moved the issue to another team (only when Linear lists the recorded identifier as a previous one)
```

Linear is a project's one tracker once a team is bound with `h9k project set <name> --linear <TEAM>`:
`--from-linear` and `link-linear` are refused on a project with no team bound (naming that command), and
the Jira and GitHub-issue doors are refused on one with a team bound (naming Linear as the project's
tracker; `--from-pr` is unaffected). Links already on tasks keep their provider and stay readable and
closable as history, and only new links must match the tracker. `h9k doctor` probes the connection for a
project with a team bound (no connection, a rejected key, or a probe that could not confirm either) and
`h9k connection list` counts the bound projects.

On a Linear-tracked project (a team bound, or a task whose own reference is a Linear issue) the pull
request opens with `<identifier>: <title>` (once; an authored title already starting with it is kept),
a work-item line `Work item: [ENG-123](<url>)` (unlinked `linear:ENG-123` when no URL resolves), and
no magic word for the task's own issue, since Linear links through the title and branch name. The
composed title and body pass through a raw-text guard (`RelayedText.WithoutLinearMagicWords`) that puts
the neutral word `ticket` before any other issue's identifier that follows one of Linear's linking
words (`Fixes ENG-1, DES-5` on task ENG-1 becomes `Fixes ENG-1, ticket DES-5`; `skip`/`ignore` get it
before the task's own too), drops other identifiers from the title, and turns `ENG-NEW` into `ENG NEW`.
It counts an identifier only when its team key is one the install's connection can see, read once across
every page and only when the text holds a key-shaped token other than the task's own (`LinearTeamKeys`;
no connection, a failed page, or a timeout means the guard matches by shape and the title rule is
skipped, never a failed pull request). The adopted-pull-request scan (`--from-pr`, auto-pr-review) reads
the same keys to find a Linear identifier in a title or body. `h9k doctor` warns, with no network call,
when a Linear-tracked project's branch template has no `{key}`. Closeout adds nothing for Linear.

`connection add linear` reads Linear's viewer and organization before recording anything, refuses a
rejected key, and records the viewer's id and name and `https://linear.app/<urlKey>` on the connection;
registering again replaces the connection (a rotated key; a key from a different workspace is refused while any task carries a `linear:` reference unless `--change-workspace` is passed). Success means Linear accepted the key and
nothing more: a key limited by permission or by team can still be refused later. Every Linear call goes
through one injectable `LinearRequester`; a GraphQL `errors` array is a failure whatever the HTTP status,
a 429 or `RATELIMITED` answer is an outage with its `Retry-After`, and a URL from another workspace is
refused because a stored reference records no workspace. `task show` renders a Linear link from the
connection's workspace, and shows `linear:<identifier>` unlinked on a node with no connection.

Claude Code accounts are node-local claude-code connections, one per Claude Code config directory a human
has already logged in to (`CLAUDE_CONFIG_DIR=~/.claude-alt claude`, then `/login`; Hall9k never logs in,
reads a Keychain item or `.credentials.json`, or handles a token):

```bash
h9k connection add claude-code --config-dir ~/.claude-alt    # checks claude auth status under it, records email/org/subscription
h9k project set <name> --claude-code-account <connection>    # id, short id, or directory; 'default' clears
h9k project show <name>                                      # the binding, its email, "recorded on this node only"
h9k doctor                                                   # each bound account, override credentials, split solutions, inherited CLAUDE_CONFIG_DIR
```

The path is absolute after `~` expansion, has no trailing separator, and is never symlink-resolved;
adding the same directory again re-observes it (and clears a refusal). A status with no email or org id
is refused naming the override (`ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN`, `CLAUDE_CODE_OAUTH_TOKEN`, or
an `apiKeyHelper`). The binding rides `ProjectSettingsChanged` only and never replicates. Every spawn for
a bound project sets the exact recorded directory as `CLAUDE_CONFIG_DIR` (an unbound project has any
inherited value removed) after a check that the directory exists and still reports the recorded email
and org id, reused for five minutes; a failure refuses the spawn and never falls back to the default
login. A run freezes its account at dispatch (`RunClaudeCodeAccountRecorded`, naming the connection or
the default), so a binding change moves only later work. A daemon refusal records
`ConnectionClaudeCodeAccountRefused`, prints one needs-you line per connection in `h9k status`, keeps new
work for its projects from starting (dispatch, plans, feedback steps, auto-pr-review), holds refused runs
(`RunAccountHeld`), and re-checks until it passes and resumes them. A CLI spawn (`task start`, `task
delegate`, `task drive --direct-launch`, `orchestrator measure --project`) checks before it claims or
records anything and exits non-zero with the same text.

Lines a person pastes carry the bound account on the `claude` command itself, added when the line is
printed (to a stored launch text and the computed default alike): `CLAUDE_CONFIG_DIR='<dir>' claude ...` in
POSIX, and in PowerShell `try { $env:CLAUDE_CONFIG_DIR='<dir>'; <statement> } finally { Remove-Item
Env:CLAUDE_CONFIG_DIR -ErrorAction Ignore }` around the statement holding `claude`, so the variable never
outlives that command and later pasted lines in the same shell keep their own account. That covers the window line from `orchestrator project` and `launch-text show --project`, the
`task drive` resume, fresh, and human-gate step-in lines, the `plan show` discovery resume line, and the
`solution init`/`solution add` line (when every member agrees on one account). The node line never carries
one, an unbound project's lines are unchanged, a stored claude-code text with no `claude` command word
prints as stored with a sentence naming the directory, a stored text that already names
`CLAUDE_CONFIG_DIR` prints as stored with a sentence saying to store it again without it, and another
CLI's text never gets it.
The two paste handoffs, `task drive --print-prompt` and `pr review`, name a bound project's account
(`ClaudeCodeAccount.Describe`: the email and directory, or "an unobserved account" and the directory) and print
a start command on a line of its own, `claude --settings "<the handoff's settings file>"` carrying the account
in the same POSIX or PowerShell form; the handoff's `--settings` lines point at it. Both name the current
binding, not a run's frozen account. `pr review` reads it before adopting, attaching, or recording, so a
binding to a connection the node no longer records refuses the lap there. An unbound project's handoffs are
unchanged.
`launch-text set` refuses any text containing `CLAUDE_CONFIG_DIR`, so strip what Hall9k added (the prefix, and in
PowerShell the `try`/`finally` wrapper) from a line copied from `show` before setting it. `task register-session` and `task drive --direct-launch` record the
session's account on `InteractiveSessionStarted` (a connection, the default, or unrecognized, never a
path), and `task drive` offers a resume only when it equals the project's current binding; otherwise it
prints the fresh line with a sentence saying the conversation lives under another account. After a
rebind, a step-in or resume line for a session started before it (a plan's discovery session included,
since plans record no account) will not find its conversation, and the recipe should be regenerated,
because the generator writes the prefix into its scoped lines once. Windows on different accounts cannot
discover or message each other (a Claude Code limit); the courier runs on its project's account, so it
still reaches that project's window. A bare `claude` typed in a project folder is outside Hall9k. Log a
directory in by hand with `CLAUDE_CONFIG_DIR=~/.claude-alt claude`, then `/login`. Registry reads follow
the variable: the anchor and `register-session` read `${CLAUDE_CONFIG_DIR:-$HOME/.claude}/sessions/`.

`h9k doctor` warns about an inherited `CLAUDE_CONFIG_DIR` whether or not a claude-code connection is recorded,
without changing its exit code. When the running h9kd inherited a non-empty one (started by hand, by `daemon
start` with no autostart registered, or under the AppHost), it names the daemon and the value: the daemon's
default-login sessions (unbound projects, split solutions) run under the default login regardless, and bound
projects under their own directory; the fix is `connection add claude-code --config-dir <dir>` plus `project set
<project> --claude-code-account <connection>`, or removing the variable from the daemon's environment and
restarting it. The daemon records only that value, or an explicit none, as `inheritedEnvironment` in its pid
file (`DaemonPidFile.TryReadRecord`), read through the pid-and-start-time aliveness check so a stale file never
warns; a running daemon whose pid file predates the field gets one line saying doctor cannot tell and that a
restart lets it. When doctor's own shell carries a non-empty value, a separate warning says h9k's own
default-login spawns from that shell (`task start`, `task delegate`, `task drive --direct-launch`, `orchestrator
measure`, as examples) ignore it, while an unbound project's or the node window's pasted line runs under it and a
daemon started from that shell inherits it; unset it before either.

The platform never authors a card's *content*: issue types, required fields and routing rules are
the organisation's configuration, so `push-to-jira` dispatches a session into the project's own
repository, where its card-authoring skills live, to work out what the card should look like — but
that session makes no Jira call itself. It composes a payload and submits it through
`write-jira`, which is the sole executor of every Jira write (Decisions Log #102, #114): hall9k
validates the payload (a transition or a close is refused regardless of who composed it — that is
a team's workflow, done in Jira directly, never a write hall9k performs), records the intent with
the full payload before anything is sent, executes it against the Jira Cloud v2 REST API — the
same authenticated client the read side already uses — verifies the outcome by reading the item
back rather than trusting Jira's own success response alone, and records the outcome including the
returned key. A retried or replayed create narrows the window for a duplicate rather than closing
it outright: nothing is written to the card to make it findable, so before creating anything new
`write-jira` searches the target board for a card that the connection's own login created (Jira's
`creator` field) no earlier than five minutes before the first create request ever recorded on the
task, whose summary equals the composed summary exactly, and adopts the earliest such card that no
other task carries. The window is anchored on the task's first create request, not the attempt in
hand, so a create resubmitted after an earlier attempt failed still finds the card that attempt made.
The window is read a page of 100 at a time. A window that cannot be read, or that holds more than
1000 of the login's cards on the board, refuses with the board, the summary and the time to look
from, so an operator can find the card by hand and `link-jira` it. Jira's search index updates asynchronously, so a retry inside that index-lag window
can still find nothing even though the card genuinely exists. The search, its relative time bound
and the summary in its answer have not been verified against a live tenant. **Agent-facing
commands are observation gates**: `write-jira` and `link-jira` both read the key back through Jira
before recording anything, so an agent's or an operator's claim is an argument that gets checked
rather than a fact that gets accepted. Registered credentials are recorded as references (`env:`,
`keychain:`, `file:`) and never as secrets — the one registered connection's API token now covers
both directions, reading and writing alike, and it expires only the way any API token does (an
organisation revoking or rotating it), which is rarer and less routine than the machine-wide
browser login (`twg login`) the write path used before #114: a rejected credential is still a
handled state, not a crash. A write that hits one is recorded pending on the task, surfaces as a
needs-you row telling the operator to refresh the connection (`h9k connection add jira`), and the
daemon retries the identical write automatically once that succeeds — covering both an operator's
own `write-jira` and a daemon-dispatched write such as closeout's own merge comment. When a task
carrying a Jira reference merges, closeout comments the pull request on the card through this same
write surface; it never transitions the card, because which status a merge means is a team's
workflow rather than a fact about software. `h9k doctor` probes the registered connection's
credential whenever a project's backlog policy is `jira`, distinguishing no connection registered
from a rejected credential and teaching `h9k connection add jira` as the fix for the latter — the
Atlassian CLI (`twg`) this write path used before #114 is no longer required for any `h9k` or
`h9kd` operation.

**GitHub's own identity and repository access are observed, never assigned** (idea 202383dc, A2b).
The GitHub numeric id and login behind the machine's `gh` login are read at bootstrap (the first
time this install's GitHub connection is created) and again at `h9k project add`, and appended to
the connection's own stream beside the Jira `accountId` observation above; `h9k owner show` lists
every confirmed account. Every project's own repository access is mirrored the same read-only way,
observed at `h9k project join`: this install's own role, read from the repository object itself
(`gh repo view --json viewerPermission`) and so available at any access level; the full
collaborator list with roles, read only when this install's own account already has push, since
GitHub itself refuses to list collaborators to anyone who does not. Both land on the project's own
stream, appended only when something actually changed since the last observation; Hall9k never
writes a permission, only ever records what GitHub already decided. `h9k project join` is refused
outright when the project's account has no push on the repository, before any key is generated or
any ledger byte is written, naming the repository and the rule. Every gh call this feature makes
goes through one helper (`Hall9k.Connectors.WorkItems.ProjectGitHubClient`) that runs as the
project's own registered account rather than whichever account the machine's `gh` happens to be
logged into, pinning that account's token to the one invocation (`gh auth token --user <login>`,
live as of gh 2.100) as `GH_TOKEN` rather than switching the machine's own `gh auth` selection. The
platform's other 17 direct `gh` call sites across 11 files are left exactly as they are; migrating
them onto this helper is its own, later, unstacked task. GitHub signing-key registration and
account switching as first-class features are both parked (triggers: "a team wants automatic
admission from the collaborator list", "first owner needing two accounts on one machine").

**Every published task is tracked automatically**, per a project setting (backlog: track every
published task), and GitHub gets a write path of its own — unlike Jira, an issue's shape (title,
body, labels) is uniform enough for the platform to author deterministically, with no agent
needed:

```bash
h9k project set <project> --backlog none|github-issues|jira|linear   # default none — today's behavior; linear needs a Linear team bound (--linear), or bound by the same command
h9k project set <project> --backlog-routing "<TEXT>"          # free text: verbatim to the jira agent; a label list for github-issues; ignored under linear (project set says so)
h9k task link-issue <task> 123                                # record a GitHub issue, verified against gh first
h9k project set <project> --primary-tracker github|jira|none  # default which tracker wins when a task adopts both (task: a task may link to both); 'none' clears it, and h9k task add --primary-tracker overrides it per task
```

`h9k task publish` checks the policy twice. First, before publishing: a tracking policy (`jira`,
`github-issues`, or `linear`) on a task that carries no linked item yet and has no publication already pending
refuses the publish outright, naming the three ways forward — link an existing item
(`h9k task link-jira` / `h9k task link-issue` / `h9k task link-linear`), attest none exists and proceed with
`h9k task publish <id> --no-existing-item`, or attest that this task should skip tracking
altogether with `h9k task publish <id> --untracked`, for internal chores and platform tasks that
should not pollute a team's tracker — so a human or orchestrator confirms no existing item covers
the objective, or deliberately opts out of tracking, before a duplicate can be minted.
`--no-existing-item` and `--untracked` say opposite things and are refused together as
contradictory; `--untracked` on a project whose backlog policy is `none`, or any policy this build
doesn't recognize, is refused as meaningless — there is no tracking there to skip; and
`--untracked` on a task that already has a publication request outstanding
(`h9k task push-to-jira`, run by hand while still a Draft) is refused too, since that session
mints its card regardless of the flag — link it or wait for it instead. Both attestations land on the same
`TaskPublished` event, recording who chose which and when; `h9k task show` renders an
untracked-by-choice task honestly, distinct from one that predates the policy or was published
under policy `none` (both leave the attestation unset rather than defaulting to a look-alike
state). Then, after publishing: `jira` appends the
same request `push-to-jira` does (so a project with no Jira connection registered yet is told once,
at publish, rather than refused — `push-to-jira` remains the manual retry once one exists);
`github-issues` runs `gh issue create` itself, reads the created issue straight back the same way
`--from-issue` does, and records it through `link-issue` — the platform's own creation claim gets
the identical observation gate an agent's does. A task adopted with `--from-issue`, `--from-jira`, or
`--from-linear` already carries its reference, so the pre-publish gate never fires and publishing it
creates nothing a second time.

`linear` (accepted only with a Linear team bound, and refused to be left without one: `--linear none`
while the policy stays linear is refused naming `h9k project set <project> --linear none --backlog none`)
creates the issue from the publishing install itself, with no agent session and no daemon. Unlike
`github-issues` it resolves the team through Linear **before the publish commits**: with
`--no-existing-item`, no Linear connection on this install, a rejected key, no team bound, an unknown
team, or Linear not answering each refuse the publish with the task still a Draft, naming `--untracked`
as the way to publish without Linear (`--untracked` and an already linked task make no Linear call).
After the commit, one `issueCreate` carries the team id, the team's default state as `stateId` (so a
team with Triage on does not receive it in Triage), the objective folded to one line and cut at 255
characters as the title, and the `github-issues` description (agent context without the
discovery-workspace path, the criteria checklist, and the full objective when the title was cut); no
assignee, label, project, or cycle. It is sent once, never retried, read back, and linked through the
step `link-linear` uses, and the task record is written on every outcome. A read-back or link failure
names `h9k task link-linear <task> <identifier>`; a definite refusal (`errors`, `success: false`, a
4xx) names a by-hand create and then the link; an unknown outcome (timeout, lost connection, 5xx,
unreadable answer) says the issue may exist and to search the team first. `--queue` and the
interactive offer append the go signal only after the link, so the branch carries the identifier;
with no issue linked the task stays published and not queued (`link-linear`, then `h9k task queue`).
`h9k task show` says "no Linear issue is linked" for a task past Draft with neither an issue nor an
untracked attestation. Closeout comments a merged pull request onto a linked GitHub issue exactly
as it does a linked Jira card — the Jira card is never transitioned, and a GitHub issue is closed
only under the configurable rule below; without one, closing is exactly as it always was: never.

**A task's linked GitHub issue can close at true closeout, under a configurable rule** (task: a
task's linked GitHub issue is closed at true closeout under a configurable rule, Decisions Log
#154). `h9k project set <project> --close-linked-issue on-closeout|never|when-all-tasks-close`
(default `when-all-tasks-close`) decides whether the merge note closeout posts also closes the
issue: `on-closeout` closes it in the same step as the note, every time; `never` posts the note
only; `when-all-tasks-close` posts the note every time and closes the issue only once every task
linked to it has itself reached true closeout or been abandoned, decided fresh at the last one —
the default needs no configuration for the common one-task-one-issue case, since it closes
immediately when there is nothing to wait for. `h9k task publish --close-linked-issue` / `h9k
task revise --close-linked-issue` overrides it per task (`default` clears the override, deferring
to the project's setting live); `h9k project set <project> --never-close-labels epic,prd,adr`
forces `never` for an issue carrying any of those labels regardless of the project default. When
several tasks link one issue, the decision scans every linked task's own recorded rule: an
explicit `never` anywhere keeps it open, otherwise an explicit close-flavoured override anywhere
closes it, otherwise the label list and then the project default apply — one override on one
sibling is enough to decide the whole issue, and recency plays no part. `when-all-tasks-close`
runs that scan only once every other linked task has itself reached true closeout or been
abandoned; `on-closeout` has no sibling to wait for and runs it immediately, so a sibling's
explicit `never` still keeps the issue open. Abandoning
a task never closes its issue and posts no note. `h9k task show` renders the effective rule and
whether it is inherited or set explicitly.

**A project can make the tracker's own assignment the one act that hands out work** (Decisions
Log #142, idea 64c75e43). `h9k project set <project> --claim-gate off|tracker-assignee` — default
`off`, today's behaviour byte-for-byte — claims a task linked to a Jira card, a GitHub issue, or a Linear issue on
this install only while the tracker shows that item assigned to this install's own tracker
identity, so on a team where every teammate runs their own install against their own database,
two installs cannot both run the same card. The identity is read from the tracker, never typed:
the Jira `accountId` `/rest/api/2/myself` answers (captured at `h9k connection add jira`, read
live and recorded on first use for a connection registered earlier), the Linear viewer's user id
recorded at `h9k connection add linear` and compared ordinally (a Linear connection with no id is
Unreadable and names that command, and the gate makes no live viewer read), or the login `gh` is
authenticated as, read live on every check and never stored. Each check reads the assignee field
alone, so a task's one-time content snapshot is untouched, and records `TrackerAssignmentObserved`
when it passes. Every claim door re-checks: the dispatcher leaves a refused task Queued and logs
once per episode, `h9k task drive` and `h9k task start` refuse with the same wording and exit 70,
and `h9k task queue` warns on stderr naming the holder and the link but queues anyway — the
tracker is the go signal and the queue is where the task waits. A queued task's line on
`h9k status`, `h9k task show` and `h9k project show` names the item and its holder. Untouched: a
task with no linked item, an untracked one, and a `pr-review` task, whose pull request's own
assignment is already auto-pr-review's signal. The gate itself never writes to the tracker and has
no override flag; a tracker that cannot be read holds the claim rather than releasing it, quotes
the tracker's error, tells a credential refusal apart from an outage, and is re-read no more often
than every three minutes. The one write this feature makes lives outside the gate, in the command
below.

**One command can move the tracker and the board together** (Decisions Log #143).
`h9k task queue <id> --take` (or `h9k task assign <id> --take` for a task you only hold) is the one write this feature makes, and it lives outside the
gate rather than in it (`TrackerAssignmentTake`, which calls `TrackerClaimGate` for its read — the
gate every door and every sweep calls stays read-only, because the dispatcher calls it on a cadence
with nobody watching). In a gated project it reads the linked item fresh and, when the tracker
shows **nobody** holds it, writes this install's own tracker identity into the assignee field (Jira
as an `assignee`-only update through `JiraWriteExecutor`, GitHub as
`gh issue edit --add-assignee` with the login read live, Linear as an `issueUpdate` whose input
carries `assigneeId` alone, so no state or label moves), reads the
item back, records `TrackerAssignmentWritten` from that read-back, and queues — so the gate then
passes on its own instead of the task sitting in the queue waiting for a second act. It only ever
moves an item from unassigned to this install: one somebody else holds is refused with exit 70
naming the holder, nothing is written, and the task is left exactly as it was, unless an operator
at a terminal confirms a reassignment. **Only an interactive confirm at `h9k task queue` or
`h9k task assign --take` takes an item from another person, and nothing unattended does.** At a
terminal (stdin, stdout and stderr all terminals, and none of `HALL9K_DISPATCHED_RUN_ID`,
`HALL9K_DETACHED_SESSION` or `CLAUDE_PID` set) those doors name every holder as the tracker shows
them and ask, defaulting to no; a no refuses (`--take`) or warns and queues (plain queue) as before,
and a task already queued for you reaches the same offer through `h9k task queue <id>` without
losing its rank. A yes reads the item again, writes only if the same holders are still on it (GitHub
as one `gh issue edit` that adds you and removes them), reads it back, and records
`TrackerAssignmentReassigned` in place of `TrackerAssignmentWritten`. If the ledger says another node
holds the task nothing is offered and the line points at `h9k task take <id> --reason "<why>"`,
which also moves a Queued task placed on a sibling of your own fleet that no node holds (asking that node to hand it over when the task has no ledger record), asks the
node its run is on for a review a sibling claimed at the now speed, and runs a granted review again from
the start on the asking node.
`h9k task drive` and `h9k task start` offer nothing; their refusal points at `h9k task queue`.
Already yours records the observation and proceeds; an
unreadable tracker refuses rather than writing blind. A read-back that comes back naming somebody
else *beside* this install is refused too, and it is the one outcome only GitHub can produce
(`--add-assignee` adds where Jira's `PUT` and Linear's single-valued `assigneeId` replace): two installs took the same issue in the same
moment, so neither may claim it, and the refusal names who else is on it and says to settle it with
them rather than to run the command again. The write is a **field update, never a
transition** — the item's status, labels and milestone are untouched — but a team's own board
automation may react to an assignment, which is why the flag is explicit. Without it, an
interactive queue offers the same take on an unassigned item and the reassignment on a held one
(each defaulting to no) and a
non-interactive one warns and proceeds without writing anything. `--take` where there is no gate
to satisfy (gate off, or no linked Jira card, GitHub issue, or Linear issue) is refused rather than quietly honoured.
The assignee follows a claim and a give-back (`h9k task abandon`, lease expiry on a gate-off
project, and `h9k task release` of a ledger holder, a Done task's included, clear this install's
own identity again; releasing an interactive claim does not); a finished item keeps it, so on a
gated project a different install's later claim on that item is held until a person reassigns it
in the tracker. A Linear issue follows the same shape: the take overwrites the single assignee after a
fresh read shows nobody, the release sends `assigneeId` as an explicit JSON null only when the
fresh read shows this install's own viewer id, and both are confirmed by reading the issue back.

**A team's branch convention is a project setting, not a fork of the platform** (Decisions Log
#121). `h9k project set <project> --branch-template "<TEXT>"` names a task's branch out of three
tokens — `{shortid}` (the task's short id), `{slug}` (its objective, hyphenated, capped at 30
characters) and `{key}` (the linked Jira key, Linear identifier, or GitHub issue number; a Linear link
renders as `ENG-123` with its case kept), with everything else
literal, so `--branch-template "{key}-{slug}"` cuts `PROJ-14-add-rate-limiting`. The default is
`task/{shortid}-{slug}`, exactly what the platform cut before the setting existed, so a project
that sets nothing sees no change at all; `none` restores it. Two rules make it safe rather than
merely convenient. The template is rendered and checked as a legal git ref at `project set` time,
so a name git would refuse is refused where a human can still fix it. And every token is fixed at
or before dispatch, because the rendered name is recorded on the run and pushed verbatim when the
pull request opens much later: the id cannot change, the objective cannot be revised once the task
leaves Draft, and an external item cannot be relinked to a different one. A branch name that could
drift between those two moments is the same failure a hand-renamed branch caused on the Windows
node on 2026-08-31, where the push hit a refspec that no longer existed and the task parked Failed.
A task carrying no linked item renders `{key}` as `no-key` — nothing was observed, said out loud,
rather than an empty segment or an invented card number.

**A project's house writing style is a setting the platform actually delivers, not a rule that
lives only where the composing session cannot read it.** `h9k project set <project>
--writing-conventions "<TEXT>"` records it and `h9k project show` prints it; the text is pasted
verbatim into every prompt that asks an agent to compose something posted to GitHub under the
owner's login, and the two rules a machine can also check (an em dash, an AI attribution string)
are re-checked immediately before the platform posts anything it composed. A hit with a mechanical
fix is rewritten (an em dash becomes a comma, a semicolon or a colon by context; an attribution
alone on its line is dropped); one without is not posted at all, and the run carries on rather than
failing. `default` restores the platform text. Origin incident (2026-09-09): a review-feedback
follow-up on a client repository's pull request posted its summary comment under the owner's login with
em dashes in most of its paragraphs, because the rule lived only in the orchestrator recipes and in
the operator's own `CLAUDE.md`, which `--setting-sources project` drops from a dispatched session.

**A project's own prompt addenda are additive, never a fragment override** (idea b9b09779, piece 6;
Brian, 2026-09-17: "flexibility with guardrails, no fragment overrides"): `h9k project
prompt-addendum set <project> <builder> --file <path>` (`show`/`list`/`remove` alongside) states
guidance for one shipped prompt builder — `work`, `review-lap`, `agent` (every daemon-dispatched
review/fix/rebase prompt, one addendum for all of them), or `mention-follow-up` — and every one of
those builders pastes it verbatim after its own rules section under a fixed "This project's own
guidance" heading, exactly the way `--writing-conventions` already gets pasted in. It never
replaces or references platform prose, so a platform version change can never make an addendum
stale. Each `set` replaces the whole file — there is no partial edit — so a project rewrites,
shortens, or drops one freely at any time; 'additive' describes only how it joins the prompt, never
its own history. No agent ever writes the ledger for this: `set`/`remove` record only an event
(`ProjectPromptAddendumSet`/`Removed`, project-scoped, so the distributed-team chain carries a
change to every member's node once it ships), and the daemon's own sweep is the only thing that
ever writes `prompt-addenda/<builder>.md` on `refs/hall9k/ledger/prompt-addenda` and materializes
every builder's own current ledger content to this node's local disk — the copy every prompt
builder's own loader actually reads, which is what already reaches a fellow member's node today,
ahead of the distributed-team chain (idea 202383dc, M2b). Past the 4000-character cap `set` stops,
naming the cap, the size, and `--over-cap "<why>"` as the escape hatch; the reason is recorded on
the event, and a builder that splices an over-cap addendum marks that plainly in the prompt itself.

**Every project carries a run skill on the ledger: how to stand it up locally, composed by an
agent and written by the daemon** (idea b9b09779, piece 4; #246). `h9k project
add` asks for one at registration and `h9k project set <project> --discover-run-skill` asks again;
`h9k project run-skill show` prints it and `h9k project run-skill set --file --shape` replaces it
by hand through the identical event. The order of work is tools before tokens. The daemon's own
`RunSkillRepositorySurvey` scans the repository first (root briefings, `docs/`,
`.claude/skills/*/SKILL.md`, build manifests) and hands what it found to the session, so no session
spends turns on a directory listing; a repository the survey finds nothing in never gets a session
at all, because the answer is already known — the daemon records the none-discoverable skill
itself, authored `platform` rather than credited to a session that never ran, and `h9k project
show` reads "run skill: none discoverable" instead of nothing.

Every run skill is the same six sections in the same order (prerequisites, one-time setup, launch,
how to know it is up, address or entry point, human steps), enforced on the way in by
`ProjectDecider.RecordRunSkill` for a session's answer and a hand-set file alike, and its first
line states which of two shapes it is: **pointer**, when the repository already covers launching it
and the skill points at those files by path and adds only what they leave out, or **full-text**,
when it does not and the skill holds the whole procedure with the file each step derives from cited
in parentheses. That call is the composing agent's, made from the files rather than from the scan's
guess. Anything the agent could not determine — a secret, a login, a service it could not reach —
is listed under human steps with what is needed and never guessed at; a plausible invented value is
worse than an admitted gap, because the whole document is trusted precisely for distinguishing the
two. A session whose trailer cannot be read, or whose document misses a section, is recorded as a
failed discovery rather than half-recorded, and `h9k project show` names the reason — beside the
old skill when there is one, since a failed re-discovery leaves the previous document standing and
a row that printed it silently had the owner reading it as current. A request whose project has no
checkout with files in it yet is left standing rather than consumed (`h9k project add` registers
and asks before it clones), and becomes a failure only once `RunSkillCheckoutGrace` has passed with
still nothing to read.

No agent writes the ledger for this either: the discovery session composes markdown and reports it
in its own summary, the daemon parses it, appends `ProjectRunSkillRecorded` (project-scoped, so the
distributed-team chain carries it once it ships), and the daemon's own sweep is the only thing that
ever writes `run-skill.md` on `refs/hall9k/ledger/run-skill`. The commit a skill was composed
against is read by the daemon with `git rev-parse HEAD`, never taken from the session, and is
recorded blank rather than filled in when it could not be read.

**A pull request GitHub assigns to this install's own login is a go signal in its own right, on
every project unless it has opted out** (idea e5e98a33, Decisions Log #34's own amendment, #133,
amended by #161): `h9k project set <project> --auto-pr-review off|normal|first|now` chooses the
speed, and `normal` is the default for every project, new and existing — the daemon polls GitHub,
on the closeout monitor's own interval-with-backoff shape, for open
pull requests in each project's repo requesting this install's own login — read back from `gh`
fresh every sweep, never a cached name — and mints, publishes, and starts a pr-review task exactly
as `h9k task add --from-pr` would, recording the GitHub assignment as provenance rather than a
human typing the command.

`--auto-pr-review` is a team field, so it replicates to every node of the fleet and every
teammate's. **`h9k project set <project> --auto-pr-review-here on|off` is its node-local
companion**: recorded on the node where it is run, never replicated (it rides only the node-scoped
`ProjectSettingsChanged.AutoPrReviewHere`, which `ProjectTeamSettingsChanged.From` never copies),
and `on` wherever it was never set. Off on a node, that node still observes and records every
review request and mention for the project, under the outcome `HeldOffOnThisNode` (distinct from the
team setting's `HeldSettingOff`), but mints no pr-review task and dispatches no mention follow-up
lap, even for a review placed on it; `h9k status` and the daemon log name `--auto-pr-review-here on`
as the lever there. The team speed still governs every other node. Where the opted-out node sorts
lowest in the fleet, the reviewing node still waits out its own mint hold, and an unplaced review
(one queued by hand without `--node`) gets no automatic follow-up lap from any node. Reviews started
by hand are unaffected. `AutoPrReviewSetting` carries both halves: `IsOn` is the team answer and
`RunsHere` is whether this node acts.

`off` is an explicit opt-out a human types, honoured for as long as it stands, and three
properties bound the default (all of #161, whose origin incident was this feature sitting
installed and silent on both nodes for three days):

- **Its state is always printed**, at the default as much as at an explicit setting: one Info line
  per project in `h9kd`'s own start-up log, one line per project in `h9k status`, and the
  Auto pr-review row in `h9k project show` — each naming the effective value and whether it is the
  project's own recorded choice or the platform default. Reading `ProjectDetails.AutoPrReview`
  directly does not answer that question (an inline projection stores a field's initialised
  default under its own key); `AutoPrReviewSetting` resolves it from the project's own stream.
- **No backfill.** A review request whose GitHub requested-at time predates the project's
  registration — or, for a project older than this behaviour, this install's own first run of it,
  recorded once and never recomputed — never mints or starts anything on its own, whatever the
  setting says. Nor does one whose requested-at could not be read at all.
- **Every request is recorded once per pull request with its outcome, whatever the setting**, and
  produces one Info line per pull request naming the pull request, the project, the setting and
  the outcome. `h9k status` renders it as a needs-you row wherever nothing started, naming the
  lever that ends that particular wait: both commands (`h9k task add --from-pr <n>`, or turning
  the setting on) where an explicit `off` held it, and `h9k task add --from-pr <n>` alone where
  the no-backfill cutoff did. Where a task is running it renders an informational row naming the
  task and following it — never needs-you there, since the daemon is already on it. The row
  clears when the request is withdrawn, the pull
  request closes, or a task adopts it; turning the setting on clears an `off` row, and
  deliberately does not clear one the no-backfill cutoff (or an unreadable requested-at) is
  holding — the cutoff outranks the setting, so `h9k task add --from-pr` is the only lever that
  ends those. Every row names the login GitHub made the request of rather than assuming it is the
  reader's, since a row is kept per reviewer login and two installs can share one database. A row
  is also kept per observing project and node, because the setting, the registration and the
  install's own adoption moment are what graded it: a repository two projects both point at gets
  one row each, and identical rows print once, so two of them appear only where the two projects
  genuinely disagree about the same request. A row
  whose covering task has closed says what actually holds a fresh mint back: nothing on an `off`
  project, this same standing request where auto pr-review minted that task itself, and nothing at
  all where a human adopted it by hand — the re-mint guard only ever matches a task the feature
  created, so the next sweep is free to mint one of its own there.

The three non-off speeds are the general dispatch levers, not new scheduling
code: `normal` joins the ordinary queue, `first` also sets the queue-first marker (#127), and `now`
claims it immediately, ceiling-exempt, through the same sentinel-node-id mechanism `h9k task start`
uses (#103, #125) — so a human re-speeds any auto-created task afterward with the identical general
levers. `now` is capped at one immediate, ceiling-exempt launch per sweep across every
project: the consent a human gives at `--auto-pr-review now` promises one extra concurrent agent
session, not an unbounded burst of them if several pull requests are newly assigned in the same
poll interval, so a candidate beyond that one launch is not dropped — it is minted, published and
assigned exactly as a `first`-speed task is, so it still takes the next free ordinary dispatch slot
rather than waiting a full poll interval for nothing to happen. One live task per pull request, the
same one-item-one-live-task rule adoption already
enforces (PLAN.md §3.1a): a re-request after an earlier auto-created review closed Done mints a
fresh task, noted as a re-review. An assignment withdrawn before the run dispatches concludes the
task honestly (abandoned, the go signal recalled by the same authority that gave it); withdrawn
after the run is Claimed or parked, it is recorded as an observation only — findings already
produced are never discarded for a reviewer reshuffle. The pr-review run itself (#99) is entirely
untouched by the speeds: they change only when a review starts, never what it does once it has.

**What the pr-review run does, once it has started, is decided by the assignee's review personas**
(idea b9b09779 piece 1, Decisions Log #239) — see `h9k owner set --persona` above
for the declaration itself. The run reads the ASSIGNEE's personas (`task.AssignedOwnerId`, falling
back to the dispatching node's owner on an unassigned task), resolves them through the persona
registry once, and records the result on its own stream before a session spawns, so what a
finished run is said to have done never shifts because a persona was registered afterwards. Every
persona's sessions run on the task's one worktree and branch, one after another, each with its own
transcript and its own `review-1-<slug>-findings.md`; the merged `review-1-findings.md` carries one
`##` section per persona in the fixed order, with the engineer's two lenses as `###` sections under
its own. Only the engineer's sessions failing fails the run — an additional persona's failed
session is recorded and named in the report and in `h9k task show`, so one bad session never costs
the other personas their findings.

**The QA persona's own review** (idea b9b09779 piece 2, Decisions Log #253) reads
the pull request through blast radius rather than through correctness, which the engineer's review
is already doing on the same diff. Its first job is a map, in plain language, as the report's first
section: the behaviours the diff changes, the adjacent behaviours sharing a code path or data with
them, and the user-facing flows crossing either. Every entry on the map carries exactly one of
three verdicts — covered by an existing automated test it names, needs a new automated end-to-end
test it specifies in a sentence, or needs a human walk-through it writes out step by step — and
every later finding cites the map entry it came from. The session runs the project's end-to-end
tests on the review checkout, scoped to the blast radius where the test layout allows and in full
otherwise, and reports pass, fail or absent with its evidence; a failure is quoted rather than
summarized. It also checks the change against the project's stated conventions, the writing
conventions, the decision log and the acceptance criteria on whatever the pull request is linked
to, naming each met, not met, or not verifiable from the code alone. Whether it may launch and
drive the running product is `--qa-review-drive` above, off by default. The report ends with an
offer to run the branch locally so the reviewer can walk it, present only when the project has a
run skill and phrased with the walk-throughs as the suggested route — a question in the report,
never an action.

**The designer's own review** (idea b9b09779 piece 3, Decisions Log #249) is one
session answering seven lenses in a fixed order: user experience, conformance to the proposed
design, motion (transitions and animations), CSS practice, accessibility, look and feel, design
system. The platform composes that persona's report section rather than carrying the session's
file in verbatim, because three things in it are the platform's to say: the fixed lens order, with
a one-line stand-in for every lens the session left alone so a silent section is never read as a
clean one, naming the usual reason a lens goes unanswered rather than asserting it of this
change; whether the review drove the product, from what the run recorded at
dispatch; and the closing offer to run the branch locally for the reviewer, present exactly when
the project has a run skill, a question the reviewer answers and never an action the session then
takes. The proposed design is a Figma link, an image set, or a prototype named on the linked task
or issue or in the pull request body — with none named the conformance lens reports `no reference
supplied` and judges nothing, while every other lens still applies in full. The session looks for
a design system in the repository (tokens, a component library, a documented system) and names
what it found or that there is none; each design-system finding cites the token or component it
concerns. With `--design-review-drive on` (the default) AND a run skill on the ledger, the session
launches the product on the review checkout on an ephemeral port it reports, walks the changed
user-facing flows, runs an automated accessibility audit on each walked screen, tears the app
down, and the report carries a `Driven` section citing each screenshot beside the finding it
supports; with the setting off or no run skill the review is code-and-design-file only, the
accessibility lens's findings are marked static, and the report says which of the two applied.

**Every review carries one standing question** (same decision): did this change alter how the
application runs locally? It is appended to the finding contract, which is the one section every
review prompt shares, so it reaches both pre-PR lenses, the Verify pass, the verdict reprompt and
the pr-review lens alike. A reviewer answers on a `RUN-SKILL DRIFT:` line; a `no` is recorded as
checked and printed in the report, so a report can show the question was asked rather than leaving
silence to be read as a no. A `yes` comes with a finding carrying a `kind=run-skill-drift` tag,
which is fixed, routed or carried as a ride-along on exactly the terms its severity and scope
already decide — the kind says what sort of finding it is, never what the platform does with it.

**The human gate** (`--human-gate`) is the one stop a task asks for after automated review has settled and
before its GitHub pull request opens, so its owner reads a short briefing, walks and runs the branch, and
approves, changes, or discards it from inside hall9k. It is a per-task flag, never a project or node default, and
it is not interactive mode (which parks at every boundary): the gate has its own run fact, set only by an answer
given at this boundary or by `h9k task skip-to-pr`, so an earlier `h9k review resolve --merge-ready` does not
release it. A task with both stops once. It holds under any review stage composition including `none`, pushes
and opens nothing, shows in `h9k status` as needing the owner, and a follow-up run on a task whose pull request is
already open never stops at it.

```bash
h9k review brief <id>                    # read-only briefing at the stop: summary paragraph (<= 150 words), objective and criteria, how review settled, commits oldest first with files/lines total, then worktree/branch/base/head, difftool lines, run, step in, and the choices; refused elsewhere (names h9k task next); no GitHub call
h9k review proceed <id>                  # APPROVE: the pull request opens on the next sweep; the daemon first checks the tip is where the park left it and the worktree is clean, else it parks here again
h9k review resolve <id> --needs-fixes "<what to change>"   # CHANGE by session: fix session, gates, a review pass, then back to the gate
h9k review fixed <id>                    # CHANGE by hand: commit in the worktree first; refuses uncommitted work, an unmoved tip and --no-change; gates + a review pass read your commits, back to the gate
h9k review resolve <id> --merge-ready --reason "<why>"   # open over your own commits: gates on the tip, no review session, settlement Settled; refuses (re-parks) over uncommitted work
h9k task abandon <id> && h9k task add --evolved-from <id>   # DISCARD and start again
h9k task run-local <id>                  # the briefing's "run it" step when the project has a run skill; refuses while a gated run's gates or sessions are working
h9k task drive <id>                      # at the gate, under any claim: prints a launch line for an attended session in the worktree; claims and registers nothing
```

Interactive mode's own gates-to-pull-request park is held to the same tip rules (it records the tip, a proceed over
a moved tip or uncommitted work parks again, and `h9k review fixed` is accepted there), gate or no gate.

For a gated task the build and fix prompts ask that the `PR SUMMARY:` body open with a plain, behaviour-first
paragraph of at most 120 words; the gate starts no session of its own. The park reason, `h9k task next`,
`h9k status`, the briefing and the step-in anchor all render the same choices from one place
(`InteractiveBoundaryChoices`), and on a task whose interactive flag is off none of them names
`--clear-interactive-mode` or says interactive mode is on.

**A reviewer who says yes to a review's offer gets the branch stood up for them** (idea b9b09779
piece 5, Decisions Log #256). A QA or design review report that ends with the
offer to run the branch locally carries, at the end of the report, the identity that answers it:
the task, the run, the worktree, and the command itself. The reviewer names none of them — they
say yes in their orchestrator window, and the window runs `h9k task run-local <task>`.

```bash
h9k task run-local 28b19893              # stand the branch up in the review's own worktree
h9k task run-local 28b19893 --continue   # resume after doing a step only you could do
h9k task run-local 28b19893 --approve a1b2c3d4e5f6   # approve exactly the steps just printed
h9k task run-local 28b19893 --stop       # end it
```

Before any step runs, it compares the current plan's own commands against the last ones this node
approved for this project (security review idea 6be68ee2, process-injection finding 3): an
unchanged plan runs immediately, and a changed one — or the first ever run of it on this node —
prints every step plus a short fingerprint and asks. An interactive terminal is asked y/n. A
non-interactive caller — the orchestrator window through Bash, this command's designed caller — is
refused with no `--approve` matching exactly that fingerprint; there is no `--yes`, because
approval has to be bound to the steps just shown, not to skipping the question. It is refused
outright for a dispatched session, since no dispatched prompt ever calls it.

It reads the project's run skill (the one on the ledger, above) as an ordered plan and follows it
on that worktree: the `Human steps` section first, hoisted there because every entry in it is by
definition something the discovery session could not determine and therefore could not sequence,
then Prerequisites, One-time setup and Launch in the document's own order. A step carrying a
command runs; a step carrying none stops the launch, prints exactly what the run skill says to do,
and `--continue` picks up at the next one. A launch command with somewhere to put a port
(`{{PORT}}`, a `--port` option, or a leading `PORT=`) gets an ephemeral one, so a review launch
never seizes the port the reviewer already has something on; one with nowhere to put one runs as
written and the launch records no port of its own rather than claiming one. What it prints when the
product is up is the skill's own address with that port applied, the skill's own "how to know it is
up", and every human step in the plan, in order.

It refuses with a sentence naming the rule in each of three cases: the review checkout is gone, the
project has no run skill (nothing records how it is started, and this will not guess at a launch
command), or a launch of the same task is already up — including one merely waiting on a human and
one still part-way through its own plan, both of which are somebody's live walk of that branch even
though neither has anything running yet. A launch is never left running: `--stop` ends
it, and the daemon's own sweep ends one whose task closed out, whose worktree was removed, or whose
process is already gone, recording which of the four it was.

**A reviewer runs their own review lap on top of that same pr-review task** (Decisions Log #149,
idea 21ddf2b3, walked 2026-09-06). `h9k pr review` is the reviewer's counterpart to
`h9k task drive`: it prepares the lap and hands over a briefing, and it deliberately builds on the
pr-review task rather than beside it.

```bash
h9k pr review 42                       # attach to the pr-review task this node holds for #42, or adopt the PR when none exists
h9k pr review https://github.com/o/r/pull/42 --project <name>   # a URL, and --project when several are registered
h9k pr review 42 --no-worktree         # skip the read-only checkout: reviewing against a deployed environment
h9k pr threads o/r#42 --project <name>  # READ-ONLY: every inline review thread (path:line, resolved or not, who opened it, each comment verbatim); gh pr view / gh pr diff do not return them and gh api is denied in the lap
h9k pr approve <task> --note "…"       # END the lap: posts APPROVE on the PR's current head under YOUR login
h9k pr request-changes <task> --note "…" --finding "src/Foo.cs:42: <what is wrong>"   # END the lap with line comments; repeat --finding
```

What it attaches to, and when it adopts: the live pr-review task for that pull request, found
through the identical project-blind one-live-task-per-item dedup `h9k task add --from-pr` and
auto-pr-review already share (a Done pr-review does not hold its pull request hostage, so a lap
after one closed gets a fresh task). Attaching to a task whose automated run is already
ReviewParked rides on **that** run and reuses its worktree, so the reviewer's verdict resolves the
same park the machines produced; a task that never dispatched is claimed interactively and gets a
lap-owned run of its own. A run still mid-dispatch or mid-conformance-lens is refused by name — a
live agent is reading that worktree.

The connector is the prompt handoff (#126), never a launched process: `h9k pr review` prints a
briefing to paste into a Claude Code session started anywhere, and there is no `--direct-launch`
at all (a briefing quotes a whole findings report, so cmd.exe's embedded-newline problem is worse
here than for a work prompt, not better). **The briefing is factual and unprescriptive by ruling**
— the stated objective and acceptance criteria when this node can read the authoring task (and it
says it is showing the pull request's own *description* instead when it cannot), the surfaces
touched grouped two path segments deep with the diff's arithmetic, what CI ran with an unfinished
check reported as having concluded nothing and an unobserved rollup told apart from an empty one,
the merged findings report verbatim when one exists, and the author's own run's settlement,
unclaimed residuals and rulings when this node can read them. It volunteers **no** test scenarios,
areas of concern or review order; the session gives those the moment the reviewer asks, and helps
with local setup, running the suites, or writing an end-to-end test. Nothing is ever written to the
author's store.

The lap's push guard is Claude Code's own `permissions.deny`, written both to the run's settings
file and to `<worktree>/.claude/settings.local.json` so a session started in the checkout with no
`--settings` flag is covered: `git push`, the whole write half of `gh pr` (`create`, `review`,
`comment`, `edit`, `merge`, `close`, `reopen`, `ready`, `lock`, `unlock`, `revert`,
`update-branch`), the whole write half of `gh issue` (`create`, `comment`, `edit`, `close`,
`reopen`, `lock`, `unlock`, `delete`, `transfer`, `pin`, `unpin`, `develop`), `gh api`,
`h9k pr approve` and `h9k pr request-changes` are denied. The `gh pr`
side is denied verb-complete rather than by the few a session reaching for a *review* would use:
`gh pr update-branch` merges the base into somebody else's branch server-side and `gh pr edit
--body` rewrites their description, both under the reviewer's login. The `gh issue` side is there
because it is the same resource under the other name: issues and pull requests share one number
sequence and one REST resource, so `gh issue comment <pr-number>` posts on the pull request's
conversation and starts a thread there — the first-class verb wrapping the very
`gh api .../issues/<n>/comments` endpoint the next sentence denies. `gh api` is in the list
because it is the surface the others reach through — this platform's own poster uses
`gh api .../pulls/<n>/reviews`, since `gh pr review` takes no line comments — and the two verdict
commands are in it because they ARE that poster: they reach the same endpoint under the reviewer's
own login and finalize the task besides, so a session that ran one would post a verdict the
reviewer never gave. A lap loses nothing by any of it, because every read it makes
goes through `gh pr view` / `gh pr diff` / `gh pr checks`, and `gh issue view` / `list` / `status`
stay open for the issues a pull request cites. The one read those do not cover is the inline review
threads, which `gh pr view` and `gh pr diff` leave out; the briefing names `h9k pr threads
<owner/repo#number> --project <project>` for it, a read-only command that runs gh as h9k's own
child process under the project's account, so the `gh api` deny does not see it. It reads through
the same capped query as the scoped lap (100 threads, 100 comments each) and says where a cap was
hit. It is a session-level permission deny matched on the
command as spelled, not a sandbox: it refuses the ordinary route to each of these, and a command
spelled around the prefix does not match it. `git commit` is deliberately **not** — the checkout is detached with no
local branch, so a commit there moves nothing, and the reviewer's own tests have to be committable;
the prompt sends those to a branch of their own, offered as a `--stacked-on` child of the authoring
task. A git `pre-push` hook is not available for this: git resolves hooks from the clone's single
shared hooks directory, so one written for this worktree would fire for the daemon's own legitimate
pushes from every other.

The lap **never ends on its own**. `h9k pr approve` / `h9k pr request-changes` post the GitHub
review on the pull request's **current head** (read live moments before, so the review names one
commit instead of floating, and a pull request closed or merged mid-lap is refused before anything
is posted — the read does *not* detect that the head moved, so an author who pushes during a long
lap gets the verdict pinned to a commit the reviewer may never have read; ratified as current-head
posting in #149) under the reviewer's own login, then record the
verdict on the task and `PrReviewDelivered` on the run — byte-for-byte where
`h9k review resolve --merge-ready` already leaves a pr-review run, so `PrReviewEngine` finalizes
from there with the worktree released and no merge ever observed. `--note` is required on both: a
review body this platform wrote would be Hall9k speaking under a human's login on somebody else's
pull request. **The post comes before the record**, deliberately — a failed post records nothing
and the reviewer re-runs; the mirror-image window (posted, then the record failed) is named in the
refusal text, which says the review IS on the pull request and points at
`h9k review resolve --merge-ready` to close the task by hand. GitHub rejects the entire review —
body and every other comment with it — when one `--finding` names a line the diff does not contain,
so nothing is posted until every line is one it accepts.

`h9k review resolve <id> --merge-ready` still closes a pr-review task out when the report was
walked and nothing needs posting (the `walk-pr-review-findings` path); `h9k pr approve` /
`h9k pr request-changes` are what replace that ceremony for somebody who actually reviewed.

**One reply on the pull request goes through the platform, and a decline to a person parks**
(Decisions Log #62, #159, and the review-feedback reply park). `h9k pr reply` is the posting path
for a single reply on a task's own pull request, inside a review thread (`--thread`) or as the one
top-level comment that answers a review's own body (`--review`), and the only route any dispatched
session has to either.

**Iterating on an open pull request.** `h9k task drive <id>` on a task whose pull request is open (Done,
a run parked in closeout, or a reopened Queued or Blocked lap that has not started) records a manual
`TaskReopened` and the interactive `TaskClaimed` in one append, keeping the follow-up branch and the pull
request, and checks out the branch through `GitWorktreeManager.CheckoutExistingAsync` as a headless
follow-up lap does (reuse or recreate; fast-forward a clean tree behind origin; keep a tree ahead of origin
or holding uncommitted work; reset a clean tree only when origin holds a tip the branch never held), saying
in one line when it left the tree behind origin or reset it. From a reopened lap only the claim is
recorded, and the lap's kind, threads, and read scope carry in. It refuses while a headless follow-up
session is live, naming it, and `--print-prompt`, `--direct-launch`, and `h9k task delegate` are refused at
this stage (a contractor is handed the build prompt; `handback` is the headless way to finish). The anchor's
follow-up variant names the pull request, its threads within the read scope, the last closeout
observation, any triage report, and the commit style (offering `absorb-review-fixes` under narrative,
run only on the owner's word). While the claim is held closeout makes one state read per sweep for the
pull request's run and nothing else (no lap, no auto-merge, the earlier run not superseded); a merge
completes the claim's run and the task in one transaction, retires the earlier run, and leaves the
worktree and branch in place while a session is live or the tree is dirty (the feed line names the path);
a close without a merge is recorded and the claim stays. `h9k task deliver` records the run as a
follow-up, pushes through `ForceWithLeasePusher` with the task's recorded pushed tip (refusing with the
reason when origin holds a tip the branch never held), records `TaskBranchPushed`, and refuses with
`release` named when the branch holds nothing beyond the pushed tip. The push lands on the open pull
request before the gates and the review loop; afterwards the opener adopts the pull request
(`PullRequestUpdated`), the task returns to Done, and closeout resumes. `h9k task release` returns the
task to Done with its pull request (the earlier run current again), clears the flag unless
`--keep-interactive`, refuses `--unassign`, and refuses when the branch holds commits beyond the pushed
tip, naming `deliver` and `handback`. `h9k task handback` queues a headless follow-up lap on the pull
request's branch (flag cleared; `--first` applies; `--now` queues through the ordinary queue). `h9k task
start` still refuses a follow-up branch, its hint naming `drive`.

**Closeout while a human drives, and the go.** While a task's interactive flag is on (`h9k task drive`
and every direct `h9k task start` set it), closeout is analysis-only: it dispatches no lap (review
feedback, changes requested, failing checks, rebase, stack replay), attempts no mechanical rebase, makes
no stacked retarget, and never auto-merges a pre-approved task. Merge and close detection, the external
review observation, the membership gate, the re-request of an errored Copilot review, and the
countersign re-request after a fix lap still run. It
reports instead, as a needs-you row on `h9k status` and `h9k task show` that names the matching go:
unresolved threads (triaged once per distinct thread set by one read-only session; only the counts of
fix, decline, and route reach the row, and the report's path is named) take `h9k pr resolve <task>`,
failing checks `--checks`, a conflict `--rebase`, and a changes-requested review, a stacked parent that
moved or merged, or a held pre-approved merge take `h9k task revise <task> --clear-interactive-mode`
(a held merge can also be merged on GitHub by hand). Every one hands the task back to automation:
`h9k pr resolve` in any form clears the interactive flag in the same append as its reopen and then
dispatches the lap, whose prompt carries the triage report fenced as data. A task already Done with the
flag on switches to this behavior at upgrade.

```bash
h9k pr resolve <task> [--checks | --rebase]    # the go on a driven task: clears the interactive flag and dispatches the lap, which then runs fully automatically
h9k pr feedback <task>                         # list the feedback from outside the project's roster this task holds (reviewer, kind, link, status, and a read-only evaluator's one-word recommendation with the path of its assessment file; never the feedback's text or the assessment's prose)
h9k pr feedback <task> <link-or-thread-id> --go        # the owner's go: the next poll dispatches ONE fix lap carrying it, even if the head moved
h9k pr feedback <task> <link-or-thread-id> --decline   # dispatch nothing; a declined review releases the merge hold, a declined thread stays unresolved and keeps holding it
h9k pr reply <task> --thread PRRT_kwDO --disposition fix --body "Fixed above: the sentinel is reused now."
h9k pr reply <task> --thread PRRT_kwDO --disposition decline --body "…"   # refused when a PERSON opened it
h9k pr reply <task> --review "<pr url>#pullrequestreview-345" --disposition fix --body "…"       # a review BODY
h9k pr reply <task> --review "<pr url>#pullrequestreview-345" --disposition decline --body "…"   # refused when a PERSON wrote it
h9k pr reply-guard                     # not for you: the PreToolUse hook, payload on stdin
```

It exists so exactly one question is asked before words leave the machine: whose thread is this?
A **decline** or a **route** into a thread a *person* opened is refused outright, posts nothing,
and records the attempt on the run (`ReviewThreadReplyRefused`, rendered by `h9k task show`) —
telling a colleague their point does not hold is the owner's to send, so the lap drafts the reply,
closes with the `DISAGREEMENT:` block and `RESOLUTION: disputed`, and parks; `h9k review resolve`
then takes `--post-reply-as-written`, `--post-reply "<text>"`, or `--post-nothing` alongside the
verdict. A **bot's** thread, on a decline or a route, posts at once, as it always has.

A **fix** reply posts nothing during the session, into a bot's thread or a person's. The command vets
the body against the writing conventions as before and records the reply on the run as held
(`ReviewReplyHeld`), because the session never pushes: the platform does, after its gates, and a
reply saying Fixed must not reach the pull request before the fix does. The daemon posts it in the
push step, after the generation fence admits the run and before the task reads complete, but only
when the push moved the pull request's head away from the tip origin held for the branch
immediately before the push (read by the push's own lease guard and recorded on the run as
`RunBranchPushed`, so a re-run of the push step judges the same pair; with either tip unknown,
nothing posts). It appends one line naming the push, the short shas before
and after and GitHub's two-dot compare link between them, then resolves the thread and records the
post (`ReviewThreadReplyPosted`). So the session does **not** resolve a fix's thread itself. A post or
a resolve that fails is logged with gh's error and leaves that thread open without failing the run.
A lap that ends without moving the head (an unmoved push, a gate failure, a failed or abandoned or
superseded run) posts nothing, a parked run's reply waits for a later push, and a reply posts at most
once. `h9k task show` lists each fix reply that has not posted with its thread and body, as waiting for
the push or as withheld with the reason (`ReviewReplyWithheld`). A finding the pull request already
satisfies on the head the lap started from is not a fix: it is a decline whose evidence names the
commit that satisfies it, posted on a bot's thread and drafted and parked on a person's.

Whose thread it is comes from the platform's own read of the pull request when the lap was
dispatched (`TaskReopened.HumanReviewThreads`, the provider's own actor type), never the session's
say-so; a thread this install never read as human-authored posts, because an unobserved fact is not
an observed bot and a thread opened after the dispatch read is the ordinary case. The
**disposition** is the session's own word, which is the one soft spot — so every accepted reply
records the claim (`ReviewReplyHeld` for a fix, `ReviewThreadReplyPosted` for the rest) and
`RunSupervisor` compares it against that thread's own `THREAD DISPOSITION:` block when the closing
triage lands: a held fix reply into a person's thread that the triage calls a decline or a route is
withheld, with a run-log warning naming the thread, and stays withheld if the run later resumes
from a park and pushes.

**The review-body form.** A review's body is unthreadable, so its answer is a top-level comment, and
`--review <review url>` posts exactly one that names the review (`On <url>:` ahead of the words).
Whose review it is comes from GitHub, read by the command itself when it runs and never from the
session: a `Bot` actor type or a known Copilot login is a bot (the rule the closeout inspector
applies, shared in `GitHubActors`), any other author is a person, and a review GitHub returns with no
readable author is a person's. A review that is not on the task's own pull request, or that GitHub
will not return, is refused with nothing posted and nothing recorded. On a person's review a **fix**
is held for the push like a thread's and then posts as the top-level comment with the same push
line (`ReviewBodyReplyPosted`); a **decline** or **route** posts nothing and
is recorded as refused (`ReviewBodyReplyRefused`, with the review's url and author as GitHub reported
them). The lap drafts the reply into a `DISAGREEMENT:` block naming `review=<url>` and closes
`RESOLUTION: disputed`, and the run parks, on a review-feedback lap and a changes-requested lap alike,
with the three `h9k review resolve` choices; sending posts the reply as a top-level comment naming the
review. The refusal record is what the park draws its reply choices from, so it parks even when the
session wrote no block or closed `RESOLUTION: resolved` (the draft is then blank), and a `review=` url
the session composed with no refusal record behind it takes the plain park with no reply choices. A
bot's review body posts at once on a decline or a route. Every post goes through the same writing-conventions
check. The residual, named rather than closed: a lap that declines a person's body point, never calls
the form, and closes `RESOLUTION: resolved` posts nothing and parks nothing, because the body has no
`THREAD DISPOSITION:` triage to read a second source from; the prompt rule is all that holds there.

The park is not optional either. A lap that records `disposition=decline` or `route` for a person's
thread and then closes `RESOLUTION: resolved` still parks: `RunSupervisor` reads the
`THREAD DISPOSITION:` triage as a second source and parks with a draft carrying no proposed reply,
so the owner writes the answer (`--post-reply "<text>"`) or drops it (`--post-nothing`). Writing
the `DISAGREEMENT:` block is what gets your drafted words in front of them instead of a blank.

`h9k pr reply-guard` is not a command an operator types: it is the `PreToolUse` hook written into
the settings file of every headless session, so no dispatched session can put text on a pull request
except through `h9k pr reply`. That is the daemon's fresh build sessions and every follow-up kind
alike, plus the CLI's own headless launches (`h9k task start`, `h9k task delegate`). The interactive
`h9k task drive` session, where the operator is present, is unchanged, and the daemon's own provider
writes (the pull-request opener, re-requests, the merge note, closeout comments) never run in a
session's shell, so they are unaffected. It is registered in the tree rather than hidden so the
same check can be run by hand (pipe Claude Code's hook payload in on stdin) when a session
reports a refusal you did not expect.

It refuses two families of route. Inside a review thread: the REST replies endpoint, the
inline-comment or review endpoints carrying `in_reply_to` / `commit_id` / `event=` / `body=`, each
only where a value is actually assigned to it (so filtering a read on `.in_reply_to_id` stays a
read), every `addPullRequestReview…` mutation matched on the shared prefix, and `gh pr review`. At the
top level of the pull request: `gh pr comment`, `gh issue comment`, a REST write to
`…/issues/<n>/comments` (a write parameter, a mutating method, or an `--input` body) and the edit or
delete path at `…/issues/comments/<id>`, and the GraphQL `addComment`, `updateIssueComment` and
`deleteIssueComment` mutations. The refusal names `h9k pr reply --review`, the route for a review
body. Reads stay open (`gh pr view --comments`, a GET of the comments endpoint).

The API routes take both halves: a route AND something that can actually reach GitHub's API (`gh api`,
`curl`, `wget`, a spelled `api.github.com`), because every one of those identifiers is also source
text in this repository, and matching the route alone refused a `git grep` for what it never sent. The
`gh` subcommands (`gh pr review`, `gh pr comment`, `gh issue comment`) reach GitHub without `gh api`,
so they are matched as programs the way a shell would run them, after quoting is removed and through
`bash -c`, `eval` and command substitution; a `git grep` or `rg` pattern or a `git commit -m` message
that only names one is not refused. The hook is attached to both shell tools a session may have
(`Bash|PowerShell`), since the same `gh` line runs in either and a Windows node hands a session both.
It fails **open** everywhere (missing binary, unparseable payload, a tool that is neither shell):
blocking every command in a session on a mis-parse is a worse failure than the one it prevents. It
matches command text, so it is not a sandbox: a client library that spells no recognized route or
host, or a program hidden behind an indirection the text does not show, is outside it. It costs about
90 ms per shell call on a Mac, paid on every shell call of every headless session.
