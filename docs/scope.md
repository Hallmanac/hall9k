# Scope

What works today, what is designed but unbuilt, and what the project deliberately will not do.

This page is written to be checkable. Anything under "works today" has run in anger, because
Hall9k has been building Hall9k since the pipeline first ran end to end. Anything under "designed
but unbuilt" names the file that holds the design, so you can read it rather than take this
page's word for it.

Last reconciled against the tree on 2026-09-23.

---

## Works today

### The dispatch pipeline

Draft a task, publish it through the readiness gate, queue it, and a daemon claims it under a
lease, cuts a worktree and a branch from the base branch, spawns a detached Claude Code session
with an assembled prompt, runs the project's verification gates, puts the diff through a two-lens
independent review loop, and opens a pull request. A fix cycle's own `dotnet test`-shaped gate
runs narrowed to the tests reachable from that cycle's touched commits when they can be mapped
with confidence, never on the run's first pass or the mandatory full pass immediately before the
pull request, so nothing merges on scoped green alone (PLAN.md Decisions Log #98). Then it
watches that pull request until the merge is observed, dispatching bounded follow-up runs for
failing checks, unresolved review threads, a human reviewer's changes-requested review, and a
branch that has fallen behind and now conflicts
with its base along the way, and removing the worktree and the branch at true closeout. A
changes-requested review from a *person* is its own lap, carrying that review's body and every
inline comment as findings: the lap fixes what it agrees with and replies in those threads, and
where it disagrees it posts nothing and parks with a proposed reply the implementer sends, edits,
or drops through `h9k review resolve` — no agent ever posts a disagreement to a human reviewer on
a standing changes-requested review (PLAN.md Decisions Log #152). A declined or routed unresolved
review thread is the narrower, comment-only case: that gets an evidence-based reply posted
in-thread, leaving only the thread's resolve to the human (PLAN.md Decisions Log #159). Copilot's
own changes-requested review stays on the automated thread path, disputing and resolving without a
human in the loop. On a public repository, and wherever the membership gate is on, a changes-requested
review or an unresolved thread from an account outside the project's roster never reaches a lap at
all: it raises one needs-you item and waits for the owner's `h9k pr feedback --go` or `--decline`,
holding a pre-approved merge meanwhile, with a capped, read-only evaluator's recommendation (`fix`,
`decline` or `ask`) and the path to its assessment beside the item (see `docs/concepts.md`). A branch
obstructed only by a conflict with its own base gets a mechanical fix tried first: a plain fetch +
rebase + force-push in the run's retained worktree, no agent session and no local gates, since
GitHub's own CI on the push is treated as the authoritative gate here — the follow-up run only
dispatches when that mechanical attempt genuinely fails (a real conflict, an unusable worktree, a
refused push, or a pull request retargeted to a base other than the project's own) rather than for
every conflicting branch (PLAN.md Decisions Log #131). That is the after-push half; the before-push
half runs earlier still, immediately before the mandatory full pass just mentioned: the run fetches
the base branch and, if it moved, rebases onto it right there in its own worktree, so the mandatory
gate and pass read the rebased tree and the pull request that opens afterward is mergeable on
arrival. A no-op rebase and a clean rebase cost nothing extra; a conflict dispatches straight to
the narrow recovery session inside the same run (never a task reopen), with no exception at all
now that the Decisions Log has left this repository (idea d805fd8b). The one shape the rebase used
to resolve in place was two branches each appending an entry at the tail of §16's log, and the
machinery for it (the renumberer, the placeholder value object, the tail-append resolver, and the
numbering guard test) is gone with the log, so Brian's 2026-09-04 ruling that a git conflict is
itself the evidence judgment is required holds without exception again. This run's own
one read-only stack assessment (PLAN.md §16, Decisions Log #205) gets its say only at that
session's own two park points: a dispute it cannot honestly resolve, or the exhaustion of its own
round cap, never on the first conflict the session is about to attempt. It reaches a structured
verdict, aligned, replay from a boundary onto a commit, or undecidable, that the run acts on rather than a human ever seeing. An
aligned verdict, or a replay whose own one mechanical retry lands, overrides the session's outcome
as resolved; only a genuinely undecidable verdict, or a replay whose retry also fails, still parks
for a human (PLAN.md Decisions Log #138). A rebase that applies cleanly but
leaves that mandatory gate itself failing gets the same shape of second chance rather than failing
the run outright: one narrow repair session dispatched inside the same run, carrying the gate's own
output, bounded by its own round cap distinct from the rebase-recovery session's — and a repair
round that lands still earns a fresh-context review before the run may settle, the same guarantee a
recovered rebase already gets. Only a repair round that cannot make the gate pass parks for a human
(PLAN.md §16, Decisions Log #173).

Holding a task and queueing it are two acts with two verbs, each named for the board column the task lands
in (Decisions Log #34). `h9k task assign` records who holds a task at any stage before it runs (the
assignee) and never dispatches it; a Published task stays Ready, and the board says `Assigned to Jordan ·
not queued`. `h9k task queue` is the go signal: it queues a Published task for its assignee, or for you
when nobody holds it, and `h9k task dequeue` returns a queued task to Published while keeping its
assignee. `h9k task unassign` lets go of the hold. A node that predates these verbs still treats `assign`
as the go signal, so every node of every member must be updated before anyone relies on `assign`
meaning hold.

Two things about that loop have been hardened by incident rather than by design review: leases
survive a laptop lid closing without spawning duplicate agents, and daemon catch-up after a
restart cannot double-book a task, because a stale generation is fenced out of every task-level
write. A third: a fix session dispatched over substantially the same findings an earlier fix round
already tried escalates to the review role's model instead of the fix role's,
de-escalating automatically once a round moves on to something genuinely different — but only on
an install where the review and fix roles actually resolve to different models; a default install
that has never set `--model-review`/`--model-fix` resolves them identically, so a repeated round
there dispatches on the ordinary fix model exactly as it would have anyway (PLAN.md Decisions Log
#90).

A fourth: a session that exits at once with no work done — one turn, zero tokens, sub-second, the
shape an expired credential or an unreachable API leaves behind — is classified as the *node*
failing to launch a working session rather than the task's own failure. The daemon raises a
node-wide launch hold instead of failing the run, stops the dispatcher's own claim gate while the
hold stands, and routes every in-place session-error retry on that node into the hold too rather
than letting each one spend its own retry on a resume that cannot work yet — so an outage fails
one node, never a queue of tasks one by one. `h9k status` shows a NEEDS YOU line naming the cause
and the likely fix while the hold stands; `h9k daemon status` shows the same cause alongside the
hold's start time and probe count, without the fix, since `h9k status` already carries it. Nothing
needs a human lever to clear it:
`LaunchHoldMonitor`'s own probe relaunches the single oldest held run on a doubling backoff, and
the first relaunch that actually records tokens — not merely one that survives, since a process can
stay alive while doing nothing — clears the hold and resumes every run it held in place, worktree
and lease intact, exactly where each one left off. See PLAN.md Decisions Log #174.

Every gate's own wall-clock duration is recorded on the run's verification pass or failure and
shown on `h9k task show` beside the run it belongs to. The same command flags a gate whose newest
duration materially (1.5x) exceeds the project's own recent recorded average for that same gate —
compared only against other runs' passing samples at the same full/scoped classification, never a
fixed baseline — so a single run's step-change spike is caught the week it happens rather than
reconstructed later from file timestamps (origin incident 2026-09-01). The baseline is itself a
trailing average of the same series, so it climbs right along with a suite that grows a few
percent per run: that smooth multi-day drift, the origin incident's own shape, stays under this
threshold on every run of the climb and is not what this flag catches. Seeing that shape still
needs a human reading the Gates column's own raw numbers over time.

One `--verify` gate can be marked host-coupled (`h9k project set --verify-gate-filter`) for tests
that reach outside the process — git, the process table, the toolchain, Docker — and so collide
when several gates run in parallel on one machine. It runs only at a run's first verification and
its final full pass, skips outright on every intermediate review-cycle pass in between (shown as
"skipped (host-coupled)" rather than a zero duration), and is serialized against every other run's
own host-coupled gate on the same node — a run waiting its turn reports the wait as its own phase,
never a failure.

One `--verify` gate can also be scoped to a path set (`h9k project set --verify-gate-paths`), so a
diff confined to one part of a split repository skips the gates that cannot observe it. The gate
runs only when a path the whole branch changed against its base, minus the non-executable set,
matches the set, and otherwise it is recorded as skipped and shown as "skipped (path scope)". Every
gate runs when the changed paths cannot be read. [Operations](operations.md) has the glob rules and
the cases where a glob that misses a path skips its gate.

Before any gate runs, `VerificationRunner` classifies every path the run's branch changed against
its base — deletions and renames included — against the project's non-executable-path set; when
every one matches, the build and test gates are skipped outright and a `VerificationSkipped` fact
is recorded naming every changed path and the rule it matched, shown by `h9k task show` in the
Gates column exactly where a pass shows today (a skip is never used as the scope base for the next
gate that actually runs — that always scopes off the last real pass). The compiled default set is
any `*.md` file, `docs/`, `.claude/skills/`, `.claude/commands/`, and exclusions carving
`.claude/templates/`, `AGENTS.md`, and `PLAN.md` back out of `*.md` (rendered prompt source with
its own golden tests, and the two doctrine files this platform's own tests check, none of them
plain docs) — and a project may only add to it, never remove or narrow one of the compiled rules
(a project's own addition is refused outright if it starts with `!`, since exclusion syntax stays
reserved for the compiled set), with `h9k project set --non-executable-path <glob>` (repeatable,
`default` clears the project's own additions) and `h9k project show` listing the effective set;
any path outside the set, or a diff
that mixes code with content, runs the gates in full exactly as before, and the classification is
re-run afresh at every entry into the gates — first delivery, an intermediate review-cycle pass,
and every follow-up lap alike — so a fix lap on a content-only branch never pays for the gates
either.

`h9k task show` also renders a task's own passage in time, computed fresh on every read from the
task's own stream and every run it has dispatched, never a persisted projection: how long it sat
queued, how long each run spent building before its first verification, gate wall-clock time
summed across every run, every pre-PR review cycle and fix session with their own elapsed time,
the delivery window between the final review verdict and the push, how long the pull request
waited for its merge and how long the whole task took from first claim to merge, every wait on a
human (parked for review, parked for closeout budget, an unanswered question, or — for a pr-review
task — the wait on the external review request itself) reported as its own row in addition to,
not carved out of, whichever phase it interrupted — the two overlap in time, so the rows are not
meant to be added on top of the phase figures — and the closing lap, review-cycle, and session
counts. A phase that has
not closed yet renders its elapsed-so-far rather than nothing; a phase whose own boundary event
genuinely cannot be found (an older stream missing a field, or a wait a run ended without ever
resolving) renders "unknown" rather than a bare zero.

The passage section also carries one row saying who ran each phase, computed on read in the same
fold with no new event field, so it covers every existing stream with no backfill. Each phase of a
task (the build, the gates, each review cycle, the pull request opening, and each closeout lap) is
classed as human, delegated, automatic, or skipped. A run is held by a person when it was dispatched
under the self-claim sentinel node and is not a deliberate headless start: neither the sentinel nor
the task's interactive flag is the key, because `h9k task start` sets both on a headless build, so a
start run is told apart by its recorded flag or, for a run from before the flag, by the build suffix
on its session name, while an `h9k task drive` claim records an `interactive-claim` name. On a
person-held run the build, or the closeout lap on a follow-up run, is human, or delegated when the run
recorded a delegation before its session completed (a delegation records no end, so the whole phase
reads as delegated). A gate recorded on that run before its session completed was run by hand with
`h9k task verify`, because that command refuses any other run, and it takes the class of the build.
The daemon's own gates and review cycles after delivery are automatic, and so is every phase of a task
with no person-held run. A pull request opened under `h9k task skip-to-pr` is human, and each gate or
review track the override lists as skipped is skipped. Delivering, approving a park boundary,
resolving a park, and fixing by hand (`h9k review fixed`) are human acts inside a phase and do not
change its class; the row names a hand fix, and it names the hand-off points where a person gave the
task back to the platform (`h9k pr resolve` and `h9k task handback`), so the laps after them read as the
daemon's own. A pr-review task is not classified. The row groups consecutive phases that share a class,
for example "Build and gates by hand; review cycles 1 and 2 automatic; PR opened by hand (skip to PR);
closeout automatic after pr resolve".

### Interactive claims

`h9k task drive <id> [--print-prompt | --direct-launch] [--acknowledge-unmet-dependencies]` lets an operator work a
Published, Queued, or Blocked task themselves instead of dispatching it headless. On a Published
task assigned to nobody, it queues the task for the operator's own owner and claims it
interactively in one atomic event append, so the task is never observably Queued in between and the
dispatcher can never win the race to it. An unmet dependency — whether just discovered here on a
Published task, or already sitting Blocked from an ordinary `h9k task queue` or a
handed-back/retried claim — warns rather than refuses: the platform names every open blocker, and
`--acknowledge-unmet-dependencies` is the human's recorded override to claim it anyway. Not needed
twice: an acknowledgment this task already carries from an earlier claim on the same still-open
blockers is honored without asking again, and `h9k task show` names whether a claim's own
acknowledgment was fresh or carried forward. Either way, it claims the task and cuts the same
branch and worktree headless dispatch would, then, by default, prints the worktree path, the
branch, and one line that starts a Claude Code session driving the task under a task anchor (this
node's build model and effort named on it). The session self-registers (`h9k task register-session`),
which is what lets the double-booking and liveness guards below recognise it; a session that never
registers degrades honestly to the same no-op every guard already had for a task nobody ever recorded
a session against. It carries out the operator's instructions one phase at a time, from the build
through the review loop before the pull request opens, and advances nothing unasked. `--print-prompt`
prints a starting prompt assembled through the same code path a headless spawn's is (its working
rules swapped for an attached operator) to paste into a session of the operator's own. A task whose pull
request is open is claimed too, on the pull request's branch; closeout stands down to merge and close
detection while the claim is held, `deliver` returns it to closeout through the follow-up pipeline, and
`release` and `handback` are the two ways out without delivering (see `docs/operations.md`). `--direct-launch` instead launches a plain interactive Claude Code session
attached to the operator's own terminal itself, the way this command always did (kept for one
release; refused on a machine where Claude Code resolves to a Windows script shim, since the prompt
cannot survive that shim's argv). The claim is held by the human rather than a process — no lease,
no heartbeat reclaim — so closing the terminal is a normal way to leave, and running
`h9k task drive` again re-enters the same worktree and branch at any stage before the pull request opens,
by default with a line that resumes the registered session's conversation (and the fresh line beneath
it for when that cannot be found), or, under `--direct-launch`, resuming the most recently recorded
session's own conversation, falling back to a fresh session, announced rather than silent, only when
the recorded one cannot be resumed. It occupies zero concurrency slots (the run's `NodeId` is the sentinel `Guid.Empty`, which
the node's session-ceiling accounting never counts), so it starts even when the daemon's queue is
full. `h9k task verify` runs the project's gates on demand against the claim's worktree; `h9k task
deliver` pushes the branch and hands the run into the standard delivery pipeline — from there it is
indistinguishable from a headless run; `h9k task delegate <id> --note "<text>"` dispatches a
headless build contractor onto this same run, worktree, and branch for one phase, leaving the
claim, the assignment, and interactive mode untouched, so the task stays the operator's — distinct
from `handback`, which ends interactive mode outright, and reversed by re-entering with
`h9k task drive` once the contractor reports back (design ruling R6); `h9k task handback` releases
the claim to a headless agent
partway through, resuming the same branch (`--first` marks it queue-first for the next free
dispatch slot, `--now` dispatches it immediately instead, ceiling-exempt, through
`h9k task start`'s own mechanism — refused together); `h9k task release` gives an untouched claim
back to the dispatch queue, or, with `--unassign`, straight to Published instead, atomically, keeping
its assignee — nobody can claim it in between, unlike a plain release followed by a separate
`h9k task dequeue`. See [PLAN.md Decisions Log #103, #122, #124, #126, #127](../PLAN.md).

### Interactive mode's own review boundaries

An interactive claim (`h9k task drive` or a deliberate `h9k task start`) sets a recorded
task-level flag — `InteractiveModeEnabled` — independent of who currently holds the claim: once
on, it stays on across every later run and follow-up until `h9k task handback`, a default
`h9k task release`, or a default `h9k task release --unassign`, clears it — all three are the
human's own explicit act of returning the task to the machine, so headless dispatch stops gating
boundaries for a human who walked away. `--keep-interactive` is the stated exception on either
form of release, for an operator who wants the next headless run to keep parking at each boundary. Both ordinary doors need an active interactive
claim to act on, though, and a task can outlive one: a headless follow-up `CloseoutEngine`
dispatches under a real node claim while the flag is still on, or the task has already reached
Done with its pull request open. `h9k task revise <id> --clear-interactive-mode` is the fallback
that reaches the flag directly in either case, with no active claim required. Under the flag, the pre-PR review engine's own four
phase boundaries — build done to review,
review verdict to fix, fix to re-review, and gates to pull request — each hold as a park-shaped
needs-you row until `h9k review proceed <id>` records the human's go; `h9k review resolve
--merge-ready`/`--needs-fixes` still applies at these same boundaries, for a human who wants to
redirect rather than merely approve. At the review-verdict-to-fix boundary there is a fourth
choice, on either side of the pull request (Decisions Log #148): `h9k review fixed <id>` records
that the human did the fix by hand in the run's own worktree, pushes the branch when a pull
request is already open, and re-enters the loop at the same fix-to-re-review boundary a completed
fix session lands on — so the review agents check that fix the way they would check a fix
session's, and no headless fix agent runs at all. It refuses over an uncommitted worktree and
refuses an unmoved branch tip unless `--no-change "<why>"` states why, which is then carried into
every later review pass as a dismissal the way a `--merge-ready` reason is. It spends no
automatic fix budget and no cap a fix session consumes; the review cycle it opens counts exactly
as one a fix session opens does. Agents dispatched under the flag end their sessions normally
after reporting — nothing waits on a live process, and a boundary approved days later advances
exactly as one approved in seconds. A task without the flag behaves byte-for-byte as the
fire-and-forget pipeline always has: no default changes.

Under the flag, a dispatched build, review, or fix session also reports outbound, judiciously
(design ruling R8): a small, fixed vocabulary per role — claimed and gates green for a headless
build, then its handoff; findings drafted then its verdict and findings for a review pass; its
closing summary alone for a fix session. The last entry in every role's list is always that role's
own end-of-phase report, not a separate send — a review pass sends two messages total, not three.
The address is the human's own registered session (`h9k task register-session`, the same record
the double-booking guards read), reached through the cross-session mesh's SendMessage tool. With no
registered session at all, the agent degrades honestly: it skips sending every milestone, logs that
once for the whole phase rather than once per milestone, and the boundary still parks exactly as it
would anyway. That is the ordinary case for a fresh headless dispatch under interactive mode
(`h9k task start`, an ordinary dispatch carrying the flag forward from an earlier `h9k task release
--keep-interactive`, or a retry, reopen, or follow-up redispatch, each a new run with no
registration carried forward from an earlier one) — so today the build role's own milestones always
take this path; only the review and fix roles, dispatched later on the same run once a human's own
`h9k task drive` claim has registered against it, can actually reach a live address. A handback is
never one of these no-registration cases either way: it clears the interactive-mode flag
unconditionally, so a handback-dispatched run never reaches these rules at all. With a registered
session SendMessage cannot reach (the session has since ended), the agent still attempts every send
and logs each attempt individually through `h9k task log-interaction` — landed or not — rather than
dropping it silently, and a failed send never blocks the agent from continuing its own work either
way; nothing about the interactive-mode phase-boundary park changes in either case.

A review pass's own end-of-phase report also names the choices the boundary its verdict lands the
run at actually has, with the exact command for each — all four at the review-verdict-to-fix
boundary, and at the gates-to-pull-request boundary the hands-off exit as well (`h9k task revise
<id> --clear-interactive-mode`, then one `h9k review proceed`, after which the daemon shepherds
the pull request unattended; an option, never the default). The starting prompt `h9k task drive`
prints teaches the operator's own session the same three sets, from the same source, so a session
the operator is sitting at can offer the choices in words rather than sending them to these docs.

### The human gate

A task marked `h9k task add --human-gate` (or `h9k task revise --human-gate` on any live task whose pull
request has not opened) stops its run once, after automated review has settled and before its GitHub pull
request opens, under every review stage composition including `none`. The owner reads `h9k review brief`,
walks and runs the branch (`h9k task run-local` when the project has a run skill, `h9k task drive` for an
attended session in the worktree), and approves with `h9k review proceed`, changes with `h9k review resolve
--needs-fixes` or by hand with `h9k review fixed`, opens over their own commits with `h9k review resolve
--merge-ready --reason`, or discards with `h9k task abandon` then `h9k task add --evolved-from`. The daemon
compares the branch against the tip recorded at the park before a proceed opens anything, so commits made
during the park are never opened unread. It is per task only: there is no project or node default, a pr-review
task and a spike refuse it, a follow-up on an open pull request never stops at it, and it adds no session of its
own. Contract: [cli.md](cli.md#the-human-gate) and [concepts.md](concepts.md#the-human-gate-one-stop-before-the-pull-request).

### A deliberate human kick-off

`h9k task start <id>` dispatches a Published, Queued, or already-Blocked task on the spot, headless, instead of
waiting on the dispatch queue or working it interactively. It reuses `h9k task drive`'s own claim
shape exactly — the same ceiling-exempt sentinel `NodeId`, so every lever built on it (`deliver`,
`verify`, `handback`, `release`, the stale-claim nudge, and re-entering with `h9k task drive`
itself) accepts a start-it-mine claim on the identical terms an interactive one already gets — but
launches the agent headless and detached (`claude -p`) under the
`<task-shortid>-build` name rather than attached to the caller's terminal, and returns as soon as
the process is confirmed alive. Shares `h9k task drive`'s own warn-then-acknowledge shape for an
unmet dependency, on a Published task and on an already-Blocked one alike (a task already sitting
Blocked from an ordinary `h9k task queue`, or from a handed-back/retried deliberate claim): the
platform names every open blocker, and `--acknowledge-unmet-dependencies` is the human's recorded
override to start it anyway. Not needed twice: an acknowledgment this task already carries from an
earlier claim on the same still-open blockers is honored without asking again, whichever of
`start` or `drive` gave it. Refused otherwise on Draft, a pr-review task, a reopened task's
follow-up branch, and any task that already has a live claim; there is no re-entry path the way
`h9k task drive` has one — a fresh claim on an already-Blocked task is exactly what the Blocked
entry is, not a re-entry. Unlike an ordinary interactive claim, the daemon does watch this run: the
moment its headless session exits, the platform reads the worktree itself and delivers a clean,
committed tree automatically, or flags anything else needs-you within seconds rather than leaving
the row reading Working indefinitely (`h9k task handback --now` dispatches through this identical
mechanism and carries the same flag). Giving the claim back (`handback`, `release`, `retry`, or `pr resolve`
reopening it) lands the task on Blocked rather than Queued when the acknowledged dependency is
still open, since only `h9k task queue` clears that snapshot — and the acknowledgment itself stays
on record for whichever command reclaims it next. See
[PLAN.md Decisions Log #125, #128](../PLAN.md).

### The board

`h9k status` composes three surfaces (lifecycle state, live phase, attention) from the underlying
records, and a phase never claims a session is doing something without observing the process.
Every needs-you cause is quoted from a record and carries the command that clears it. Browsing
lives under `h9k task list`, filterable by project and state, defaulting to live work with
archived tasks held back behind `--include-archived`, and bounded with a footer saying how many
rows were held back and how to see them, and under `h9k project list`, which counts every
project's tasks by attention bucket. All three show the viewer's own work: another owner's task is
composed into a Teammates group that no other count includes, held back by default with one line
saying how many rows that is, and listed with `--everyone`, where it carries its owner's name, its
state and its objective but never a cause, phase or next step written in the owner's voice. What is
not built is an owner filter (show one named teammate's tasks); `--everyone` is all or nothing.

### The dependency graph

`--blocked-by` edges, enforced at queueing and re-evaluated every dispatch cycle. Cycles are
refused at publish and named hop by hop. A dependency counts as met only at true closeout. A
blocker that dies holds its dependents visibly rather than silently unblocking them, and a
blocker that recovers clears the hold on its own. The same edges route context: a run receives
what its immediate blockers handed down at their closeout, exactly one hop.

### Stacked pull requests

`h9k task add --stacked-on <parent>` (and `h9k task revise --stacked-on` / `--clear-stacked-on`),
PLAN.md Decisions Log #144 and #146. An explicit opt-in dependency, never inferred from a plain
`--blocked-by`: the child dispatches at the parent's `Delivered`, cuts its branch from the parent's
branch head, opens its pull request against that branch, computes its diff and review packet
against it, is kept off the merge bar while un-retargeted, and is mechanically replayed (gates, no
review cycle) whenever the parent's branch moves out from under it — retargeted onto the base
branch as well when the parent *merges* into it, since its branch is going away, and left aimed at
the parent when its branch merely moves. Bounded by a per-child rebase budget that parks for a human
past its cap. A parent that merged into something other than the base branch (a mid-stack parent
merged by hand while still aimed at its own parent) parks the child untouched rather than retarget
it, which is the pairwise edges declining to guess at the multi-level ordering below — a child still
mid-run first dispatches this run's one read-only stack assessment (PLAN.md §16, Decisions Log
#205); only an undecidable verdict parks it outright, since a replay verdict whose own mechanical
retry also conflicts earns a guided fix session instead of a park (PLAN.md §16, Decisions Log
#212). A child whose pull request is already open (the closeout watcher's own
sweep, a separate monitor this assessment does not reach) parks directly.

The parent's post-delivery churn is absorbed at **two checkpoints** rather than chased push by push
(#146): a child still in flight catches up to its parent's current head immediately before its own
first review cycle and immediately before the mandatory final full pass, and nowhere in between.
Each catch-up is mechanical — the same replay, plus the gates, no review cycle — spending the same
rebase budget and parking past the same cap. A conflict at a checkpoint first dispatches that same
one read-only stack assessment, the branch is
restored, and only an undecidable verdict parks for a human outright. A replay verdict whose own
mechanical retry also conflicts earns a guided fix session instead, one whose own completion still
routes the run through the review cycles a checkpoint before cycle one exists to precede
(PLAN.md §16, Decisions Log #205, #212). A parent that has died terminally (abandoned, `Failed`,
or Done having never delivered a pull request that can merge) does the same for a child still mid-run, assessed
first on the identical terms, while a child whose pull request is already open parks directly,
under the closeout watcher's own separate sweep.

The parent can also be a pull request **another install owns** —
`h9k task add --stacked-on-pull-request <number>` (#153), the form a reviewer on her own node needs,
since her machine never holds the teammate's run and so never sees it reach `Delivered`. The pull
request being *open* is that parent's `Delivered`; its state, head branch, merge and force-pushes
are read from GitHub by one sweep on the closeout watcher's cadence, and everything downstream —
the release from `Blocked`, the branch the cut starts from, the retarget, the replay, `h9k task
show` — reads what that sweep recorded rather than calling out again. The two forms are
alternatives, the remote one carries no `--blocked-by` (there is no local task to name), and
nothing needs to exist locally for the parent. A pull request the repository does not have yet is
ordinary waiting; one that closed unmerged is the dead parent. The sweep reads only *queued*
children, so `h9k task queue` is what starts the watch on one still sitting Published. Because the
read is on a cadence, the board can sit a few minutes behind the browser, which is why every line
about a remote parent is labelled as an observation rather than as current.

**Not** built here, deliberately: there is no notion of a stack as a first-class object — no
`h9k stack` command, no ordering across three or more levels beyond what the pairwise edges happen
to compose, and no reordering. The child dispatching at the parent's
*build-complete-before-review* rather than at its `Delivered` was considered and **dropped**
(Brian's ruling, 2026-08-28 late evening): `Delivered` is the dispatch point, and the churn
choreography a Delivered parent still generates is what the checkpoints above answer instead.

### Epics

`h9k epic add | list | show | link-jira | close` (PLAN.md Decisions Log #100). A first-class
named grouping of tasks — its own id, title, and Open/Closed state — with optional, no-ceremony
membership: a task joins or leaves at `h9k task add --epic` / `h9k task revise --epic`/
`--clear-epic`, must share the epic's project, and only an Open epic accepts new members. Closing
is always an explicit human act with a reason, never automatic, and there is no `reopen` yet. Jira
linking is identity-only, stored verbatim, and unlike a task's own `link-jira`, never read back
against Jira.

### Solutions

`h9k solution add | init | list | show | link | unlink | rename | close`. A solution groups one-repo
projects, one rung above the project on the ladder solution, project, epic, task. It is carried as a
membership team setting on every member project (key, name, open or closed state with a close
reason, and every member by project key with its name and repository URL), written through
`ProjectDecider.ChangeSettings` and replicated as part of `ProjectTeamSettingsChanged`, so there is
no solution stream and no replication path of its own, and a node that holds any one member knows
the whole solution. A project belongs to at most one open solution, because a project in two would
put each solution's member names and repository URLs in front of the other solution's teammates.
Every writing command rewrites the membership on every member in one commit and refuses, naming
the members, when one is not registered and joined on this node, when a member no longer carries
the solution or holds a different copy of it, or when the solution is closed. A project holding a copy
the winning record does not list, left by two nodes rewriting one solution at once, is repaired with
`link` (back in) or `unlink` (clear its copy), the only two commands that proceed past it. A solution closes only by an
explicit human act with a reason, never automatically. `h9k solution show` is the cross-project
board, and `task list` and `epic list` take `--solution`. Two nodes linking one project into
different solutions at the same moment resolve as last write wins on replication; that is parked
until it first happens. A teammate joins every member in one step with `h9k solution invite` and
`h9k solution join` (each join still vouched in by the minting node's daemon).

Solution epics are built. In a project that belongs to a solution every epic is a solution epic: one
ordinary epic per member project this node holds, all sharing a solution epic key and the title (two
trailing optional fields on `EpicAdded`, so older streams replay unchanged and an older build reads each
copy as a project epic). `h9k epic add` makes the copies, `solution link` and `solution add` give a
project linked later the open ones it lacks, and a task from any member joins the copy in its own project
by naming the key or any copy's id. `epic show` and `epic list` read one epic as one row with the
solution named and its tasks grouped by project. `epic close` closes every copy this node holds and is
still explicit and never automatic. A second task may hold a tracker issue only inside the same solution
epic in a different member project, and closeout closes an issue of a task in a solution epic only when this node holds every
member project and every other task holding it is done or abandoned; otherwise it stays open and says why.
Unlinking a project leaves its copies and tasks in place. Not built: a copy made on a node that does not
hold a member project (the member gets none from that node), and any repair that makes one later.

A solution has a **thin home** on every node that holds it, at `~/.hall9k/solutions/<name>`. The path is
a convention, so nothing records it: a home is made at the slug of the solution's name and afterwards
found by the solution key its `AGENTS.md` names, so a rename keeps the home where it is (its `AGENTS.md`
follows the new name) and two names that slug alike get separate directories. `h9k solution init <name>` creates
or repairs it and reports each step the way `h9k project init` does; `h9k solution add` runs it for the
new solution. The home holds an `AGENTS.md`, `skills/` seeded from the canonical set, `.claude/`, and
`recipes/` with the platform-written `launch-anchor.md` and `settings.json` (resolved through the
node's orchestrator model and effort, since a solution has no project override) and the seeded
`orchestrator-recipe-generator`; it has no `repo/`, `ideas/` or `tasks/`. An `AGENTS.md` already there
that the platform did not render for that solution is refused before anything is written. The
`AGENTS.md` is a render of the membership: the solution's name and key, and every member with its
repository URL and either its home on this node or a plain statement that this node has not joined it.
The daemon's home render sweep re-renders it when those facts change, including a membership that
arrives by replication and a member this node joins later, and writes only when the bytes differ.
`h9k solution show` prints the home's path on a `Home:` line, or says there is none and names
`h9k solution init`; `h9k solution close` leaves the home on disk. `h9k orchestrator refresh-anchors`
(and so `h9k install` and `h9k update`) refreshes the launch anchor in every solution home that has one.

The **solution window** is one standalone interactive session in that home. The
`orchestrator-recipe-generator` skill has a solution mode beside project and node mode, resolved by
matching the working directory against the `Home:` line, and writes a solution orchestrator recipe and
its scoped-session recipes. The window is a **director of the member projects' own orchestrators**: it
reads the solution board, walks member projects' ideas, cuts tasks into any member with `--project`,
and sends every act that belongs to a member (a park ruling, a merge, a dispatch or placement, reading
or draining that member's feed) to that member's live orchestrator by name through `ListAgents` and
`SendMessage`, relaying the outcome. When the member's orchestrator is not live it stops, prints that
member's launch line from `h9k orchestrator project <member>` for the operator to open in a new
terminal, and continues once it is up. It registers no orchestrator presence of its own and never
drains a member's feed (registering against a member would collide with that member's own window), so
member orchestrators are expected to be running interactively almost always. A solution-level presence
and a courier over every member's feed are parked until directing by message proves too slow for daily
use. Ideas stay in member projects. Onboarding is not built yet.

### Ideas

Capture with one command and one argument, a discovery workspace per idea, revision with full
history, and moving it to a project after the fact (`h9k idea move`). A member can also lay hold of an
idea before any task exists (`h9k idea assign`, `h9k idea unassign`), visibly to the fleet or the team, and
only its assignee, or its creator when nobody holds it, may conclude, archive or promote it; the CLI and every
node's receive gate judge that by one rule over verified owner roots, with the Owner-role override
(`--holder` and `--reason`) for anything else. `h9k task add --from-idea` cuts a draft task
from an idea through the ordinary add door — repeatable, so one idea fans out into any number of
tasks, each cut needing its own objective, with provenance recorded in both directions and `h9k
idea show` listing the whole fan-out and each task's current state. `h9k idea promote` survives as
sugar over cutting one task and concluding in the same breath. An idea reaches one of its two
terminal states only by an explicit, separate act: `h9k idea conclude` (something came of
discovery) or `h9k idea archive` (nothing did), each with the reason kept and nothing deleted. An idea can also carry a
tracker link (`h9k idea add --from-linear`, `--from-jira`, `--from-issue`): the item is read once through the
importer task adoption uses, Linear's triage state is accepted there, the first task cut from the idea adopts
the item afresh, and one item is one idea. The full rules are in [cli.md](cli.md).

### Decisions and lessons

Two event-sourced aggregates with their own streams, `Decision` and `Learning`, each record
carrying a stable UUIDv7 id that is its citation key, a scope (a project, or the owner for a
cross-project habit), the statement, and provenance the platform observed rather than inferred:
who recorded it, the run and task it came from where there was one, whether a human was
attending that run, and for a decision the origin incident and what it supersedes. `h9k decide
"<statement>"` and `h9k learn "<statement>"` record; the bare positional form always writes and
never reads, and `list`, `show` and the terminal verb (`supersede` for a decision, `retire` for
a lesson, both requiring a reason and neither deleting anything) live behind their own
subcommands. A statement typed at a shell carries explicit nulls for run and task rather than a
guess. A decision recorded from inside a run is refused unless that run is human-attended, read
off the run's own claim and whether the calling process is itself a spawned detached session:
agents record lessons, humans record decisions.
Project-scoped decisions and lessons are project-scoped events in the stamping classification
registry, so M2a replication carries them; an owner-scoped one names no project and stays on the
node that recorded it. Listing is an indexed query over one projection row per record.

The daemon renders both streams to markdown. Its project-home sweep writes `decisions.md` and
`lessons.md` at the home's root, and `RunLauncher` writes the identical two files into every
worktree it cuts at dispatch, after putting both names on that repository's own `info/exclude`
so a projection is never untracked work a session is told to commit and can never reach authored
history. Only binding decisions and live lessons are rendered; a superseded or retired record is
still there behind `--all`, just not in a file agents read as the rulebook. The render is
deterministic — explicit `\n`, UTC and invariant timestamps, an order derived from the records
themselves, and no per-install coordinate anywhere in the bytes — so two nodes holding the same
history render byte-identical files. Only project-scoped records are rendered: an owner-scoped
one is a cross-project habit belonging to the owner rather than to any project's home. A file at
either name that the platform did not render (a repository that tracks its own `decisions.md`)
is never overwritten, and the skip is logged. Only binding decisions and live lessons are
rendered, with one exception: a superseded decision that kept a citation from before this store
is named at the foot of `decisions.md`, by citation and id and without its statement, so a
reference written elsewhere lands somewhere rather than on nothing. Every prompt template that used to point a session
at a hand-maintained decisions log now points at these two files instead.

`h9k decide import` is the one-time migration that filled the store: every entry PLAN.md's §16
Decisions Log carried and every standing rule AGENTS.md's Git rules and Working agreements
sections carried, recorded as a decision keeping the citation it already had, so a reference
written anywhere as "Decisions Log #62" resolves by searching `decisions.md` for that text or by
naming it directly: `h9k decide show "Decisions Log #62"` takes the citation, in that spelling or
as "§16 #62". It refuses on a node where event replication has not switched on (idea 202383dc,
M2a), because an event written before that point never rides an outbox and would strand the whole
rulebook in one install's store, and it is idempotent through those citations, so a later run
records only what the earlier one missed. Two runs at once are refused rather than merged, by an
advisory lock the import holds for its own transaction, because each would otherwise record the
whole rulebook under its own ids and nothing in this store deletes. One entry is recorded and
superseded in the same act: §16 #162, the placeholder-numbering convention, is the rule this very
change retires, and it is imported anyway because a dozen places in this repository cite it and a
citation whose entry was never imported resolves to nothing. Superseding it in the same
transaction keeps the rule out of the rulebook `decisions.md` carries; the citation is still
answered, named at the foot of that file as ended and readable in full with `h9k decide show`. The
two sections it read are kept verbatim at
`src/Hall9k.Domain/Features/Decision/Legacy/`, embedded in `Hall9k.Domain` as the import's frozen
input, since the same change that added the import is the one that emptied the markdown. PLAN.md
§16 and AGENTS.md's two rule sections are pointers now; AGENTS.md's build, coding-standard and
CLI-standard sections stay authored where they are.

Active lessons ride in the prompt's own text, bounded and marked. Every implementation,
follow-up, review and fix prompt carries a section of this project's active lessons plus the
owner's, newest first, each line led by the eight-character id a session cites or retires it by
and tagged with how far it travels and who recorded it. Two settings bound it:
`h9k config set --lesson-prompt-max-lessons` (15) and `--lesson-prompt-max-characters` (4000),
and truncation is announced rather than silent: the section says how many of how many it is
carrying, names both caps, and names `h9k learn list`. A lesson is never cut part-way; one that
will not fit whole is held back whole and counted. Both caps are read from the config file at
every prompt composition, so a change is in force for the next dispatch with no daemon restart.

The lesson picker chooses which lessons a task's prompts carry, instead of only the newest ones. A
small session (one turn, no tools, on the courier's model and effort) reads the task and every lesson
this node may put in a prompt, once, before the task's first build, and answers with lesson ids. The
daemon reads the answer as ids only, drops an id that names no offered lesson or repeats one, holds
the picked set to the same two caps, and records the pick on the task (`h9k task show` prints it). It
is gated by `h9k config set --lesson-picker`: `off` runs nothing, `shadow` (the default) runs and
records the pick while every prompt stays byte-identical to the one composed with the setting off, and
`on` puts the picked set into the build, follow-up, fix, rebase and gate-repair prompts and the
conformance review pass, with the section saying its lessons were chosen for this task and how many
eligible lessons it does not carry. The adversarial and Verify review passes keep newest-first. Any
failure falls back to newest-first and records why. `h9k task start`, `h9k task delegate` and
`h9k task drive` never spawn a picker; they compose with a recorded pick under the same rules, or
newest-first when there is none. A spike or a pull-request review never runs the picker.

Provenance decides what is injected, not just what is displayed. Three marks: recorded with no
run named, recorded by an agent run on this node, and recorded by an agent run on another
node. The first says only what was observed, which is that nothing named a run: a person at a
shell records that, and so does an agent that skips `--task`, and nothing on the event separates
them, which is why the shipped templates make a dispatched session name its task. A lesson from
another node of the owner's own fleet reaches prompts, since the owner's machines are one trust
boundary. One from a node outside that fleet, or replicated here by one (each also when the fleet
cannot be read), is rendered in `lessons.md` and listed by `h9k learn list` and deliberately held
out of every prompt, until the security review in idea 7e403b80 rules otherwise: nothing today
authenticates the agent that wrote a lesson on a machine this node does not control, and a lesson
rides into the instructions of every later session. A lesson from a run whose node could not be
read at all is held out on the same terms rather than assumed local, and so is one whose stream
carries no provenance to read; a section that held any of them back counts them under each of
those reasons separately rather than reporting a total under one of them. `h9k learn show <id>` says
which side of that line a lesson falls on and why; `lessons.md` does not, because that file holds
a byte-for-byte determinism contract across nodes and this answer depends on which node is
asking.

Distillation is a task a human authors. `h9k learn distill` creates a research spike
draft and stops: nothing dispatches until a person publishes and queues it, and no daemon code
path authors one (a source sweep in the test suite holds that). Its instructions are
merge-and-cite only: `h9k learn --distilled-from <id>` records the merge with its sources, and
the decider refuses a distilled lesson whose citations resolve to nothing, repeat, or name the
lesson itself. A plain `h9k learn` with no `--distilled-from` is recorded without any, so citing
every source is the distilling session's own discipline. Merging does not
retire what it merged: that stays the explicit act with its own reason, which is why distillation
shipped without a second terminal status. `h9k status` names the lever for each project whose
active lessons have passed the count cap, and goes no further than naming it.

The daemon still never distils, and the closeout note promotion does not change that. A promotion
copies one task note into one lesson and cites it (`h9k learn show` prints the note's id and its
task's id); it merges no lessons, replaces nothing and retires nothing, so it is the other kind of
act from the one a distillation is. It is cautious on purpose: the default for every note is drop,
a task yields at most one lesson, made only of the note's own words, from a task whose scope already reaches the team, the lesson is live at once and a person retires it, and a daemon
stopped or killed during the step records nothing, so the notes read as undecided. A by-hand
promotion verb, a search over notes and a sweep that recovers a lost step are not built.

The Decisions Log renumberer, its placeholder value object, the tail-append conflict resolver and
the numbering guard test are all gone (idea d805fd8b): nothing assigns a log entry a number any
more, and no prompt tells a session to append one. An in-flight branch that appended a placeholder
before §16 was emptied therefore carries it through to merge as ordinary prose, and the decision it
states belongs in the store, recorded by its owner with `h9k decide`. Two smaller limits are
deliberate rather than pending. A review or
fix session dispatched into a worktree cut earlier reads whatever `lessons.md` was written there
at that worktree's original dispatch, while its injected section is always read fresh. And the
section reaches the twelve prompts that do implementation, follow-up, review or fix work on a
task's own branch, which is every arm of the daemon's own dispatch switches, and no others: the
mechanical retry and recovery prompts (budget retry, session-error retry, uncommitted-work
recovery, stack assessment, context synthesis, verdict re-prompt) carry none because they ask one
procedural question rather than doing the work; a spike carries none because it answers one stated
question under a budget and never merges; and a pr-review lens carries none because it judges a
contributor's own pull request in a detached checkout of somebody else's head, against that pull
request's stated intent rather than against what this project's runs learned about building it.

### Spikes

`h9k task add --type spike --kind <research|experiment|prototype> --exit-criterion "<sentence>"`
answers one stated question under an optional stated budget, with one review cycle and no pull
request — a bounded, exploratory task type distinct from an ordinary Feature or Research task's
full pre-PR pipeline. The kind decides two things at once: whether the project's own build and
test gates run, and what becomes of the branch once the spike concludes. A research spike reads
and measures, writes no code, runs no gates, and keeps its branch local as the record. An
experiment spike runs and measures expecting its code to be discarded, runs no gates, and deletes
its branch locally once its findings are copied out. A prototype spike builds enough to
demonstrate the exit criterion, runs the ordinary gates, and pushes its branch to origin
afterward as evidence for a later task or another node to seed from — none of the three is ever
merged or opens a pull request. `--max-turns`/`--max-tokens`/`--max-wall-clock` are a spike's own
optional budget, scoped to the build session alone: crossing one ends the session and records a
budget-exhausted verdict with whatever findings were already written, never a failure. Exactly
one review pass judges the findings document and the branch's own diff against the stated exit
criterion, and — only on a first not-met verdict — exactly one fix lap followed by one final
review whose verdict stands either way, never parking for a human. `h9k task add --from-idea`
also cuts a spike, the same as any other type; its findings are then copied into the idea's own
workspace under `spikes/<task-id>/findings.md` alongside its own `IdeaSpikeConcluded` provenance
record on the idea's stream.

### Content tasks

`h9k task add --type content` (or `h9k task revise <id> --type content`) is for documentation,
skill markdown, prompt templates, or other non-compiled work — a README or getting-started update
that should clear the pipeline in minutes rather than hours. It dispatches with a reduced,
conformance-only review by default (the adversarial lens never opens, on any cycle including the
mandatory final pass) with no `--accept-reduced-review` needed: the type itself is the
acknowledgment, recorded on the run's stream at dispatch the same way the composition already is.
An explicit `--review-stage-composition` still overrides that default at the task or project
level, exactly as it does for every other type — the node level's own value never does, since both
of its real sources default to `full-pipeline` rather than to nothing, and a content default
checked below that would never actually take effect. The build and test gates are not this type's
own concern — they skip on the non-executable-path evidence described above, whenever every
changed path matches the project's set — but a content task turns that into a hard guarantee
rather than a mere default: at every entry into the gates, if its diff touches even one path
outside the set, the run fails before any gate runs, naming every offending path, the same outcome
a failed gate has today, so the type can never carry compiled or tested code past its own reduced
review. For example, `h9k task add --project hall9k --type content --objective "Update the
getting-started README" --criteria "docs/getting-started.md covers the new install flow"` dispatches
normally and skips the gates once it lands, but a follow-up commit that also touched
`src/Hall9k.Cli/Program.cs` would fail outright at the next gate entry, naming that path, rather
than quietly running the gates with only a conformance review watching it.

### External work items

`h9k task add --from-issue` adopts a GitHub issue; `--from-jira` adopts a Jira card. Both are
one-time snapshots that never re-check, and neither invents acceptance criteria. Passed together,
they link both trackers to one task: one becomes the primary — the reference that keeps the claim
gate, the branch key, publish, closeout close, and every tracker write — and the other becomes the
secondary, shown by `h9k status`/`h9k task show` and linked, but never gating or written to. Which
one is primary is `h9k task add --primary-tracker github|jira` on that invocation, or a project
default (`h9k project set --primary-tracker github|jira`); with neither, the command refuses rather
than guessing. `h9k task link-issue`/`h9k task link-jira` still enforce one reference each — the
dual shape is establishable only at `task add` time, never by linking a secondary onto an
already-published task afterward. A project
declares a backlog policy (`h9k project set --backlog none|github-issues|jira|linear`), and every task
published under one is tracked automatically: `github-issues` has the platform author the issue
itself, deterministically, since an issue's shape is uniform; `linear` does the same in the
project's bound Linear team, from the publishing install; `jira` dispatches the same
agent-mediated push a human can also run by hand with `h9k task push-to-jira`, which composes what
the card should look like in the project's own repository and submits the composed payload through
`h9k task write-jira` — hall9k's own sole executor of every Jira write (create, update, comment),
which validates it, refuses a transition or a close regardless of who composed it, executes it
against the Jira Cloud REST API with the same registered connection the read side uses, and reads
the item back to verify before recording anything. `h9k task
link-issue` / `h9k task link-jira` cover the adoption half — recording a pre-existing item, read
back through gh or the registered connection first — so an agent's claim, or the platform's own
creation call, is never taken as the recorded fact either way. An adopted task never gets a second
item created for it, and a retried or replayed Jira create narrows the window for a duplicate
rather than closing it outright: nothing is written to the card to make it findable, so before
creating anything new `write-jira` searches the target board for a card the connection's own login
created since five minutes before the task's first create request, with the same summary, and
adopts it (never one another task already carries). Jira's search index updates asynchronously, so
a retry inside that index-lag window can still find nothing even though the card genuinely exists.
`h9k task publish` refuses a draft with no linked item and no publication already pending under a
tracking policy until a human or orchestrator either links what a search of the tracker found,
attests none exists with `--no-existing-item`, or attests that the task should skip tracking
altogether with `--untracked` — the platform never searches the tracker itself. When a task
carrying an external reference merges, closeout comments the pull request on it (GitHub issue or
Jira card alike, the Jira comment going through the same `write-jira` surface). The Jira card is
never transitioned or closed. A GitHub issue may be, under a configurable rule
(`h9k project set --close-linked-issue on-closeout|never|when-all-tasks-close`, per-task override
at `h9k task publish`/`h9k task revise`, default `when-all-tasks-close` — an issue split into
several tasks, an epic, or a PRD is not always one unit of work, so closing on the first merge
would be wrong exactly as often as never closing would be). A rejected credential (the registered
API token revoked or rotated) is a handled
state: the write is recorded pending, `h9k status` surfaces a needs-you row pointing at
`h9k connection add jira` to refresh it, and the daemon retries the identical write automatically
once the connection is fixed.

#### The task record in the ledger

A published task's whole self lives in the project's own ledger (idea 202383dc, A3a), not in its
tracker item: `records/<task-id>.yaml` on `refs/hall9k/ledger/records`, one file per task, keyed by
task id because ids are the same on every node (2026-09-13 ruling) — a tracker key differs per
provider and is absent for a task with no tracker item at all. The record carries project, type,
objective, criteria, model, the agent context, the epic by id and title, pre-approval, any
review-cycle or session cap the task overrode, its external reference when it has one, its
dependencies **by task id** (ids are shared across every node, so the old issue-number convention
that workaround needed no longer applies), the publishing owner's root fingerprint and node, the
branch name, the publish time, and a holder block that stays empty until A3b's claim lock writes
it. `h9k task publish` and `h9k task revise` are its one writer (`TaskRecordPublication.WriteAsync`,
called through `ILedger`): it composes the record fresh from the task's current state every time — a
projection, never the event log — and carries whatever holder block already existed straight
through unchanged, never inventing or clearing a claim that is not its own. Every published,
non-mirror task gets a record, regardless of backlog policy; a task adopted from elsewhere never
writes its own copy of the origin's record.

The GitHub issue itself carries none of this: the collapsed **Hall9k task record** section this
used to be is retired outright. The issue keeps its human-readable objective and, when criteria
change, its acceptance-criteria checklist regenerated through its own write — a separate concern
from the record now, no longer piggybacking on the same gh round trip. Jira cards were never
touched by the record either way and remain untouched.

`h9k task add --from-issue`/`--from-jira` on an item the local store already holds by external
reference is refused exactly as it always was. When that lookup misses, adoption falls back to
scanning the ledger's own records for one naming the reference — the shape a node still catching up
on event replication is in. A record naming a task id this store already holds reports that task
and creates nothing, the same "already adopted" refusal by a second route; a record naming a task
id this store does not hold yet reports the task as published elsewhere and creates nothing, rather
than reconstructing a draft from the record's own fields — full event replication means a record
found in the ledger always names a task that either already exists here or is on its way, never one
to be seeded from a stale snapshot — and starts a broadcast events-request for that exact stream
(idea 202383dc, M2b, task 9408d525), addressed to the whole project since the CLI has no live trust
chain or transport of its own to rank one candidate peer from, and says so in its own refusal rather
than only telling the human to re-run the command later. A request an earlier run made and a peer
has since declined or answered is closed rather than in flight, so a re-run of the command asks
again and says that it did, instead of reporting an ask that already came back. An item with no
record anywhere and no
local task adopts exactly as it always did: title to objective, body to context, criteria typed by
hand.

### Pull-request review

A second front door onto this same review machinery, beside the deliberate `h9k task add --from-pr`
below: a pull request GitHub requests a review of, from the install's own login, mints and starts
this same kind of task on its own (see "starts automatically by default" further down).

`h9k task add --from-pr` adopts an existing, open pull request (a number, `owner/repo#42`, or a
URL) as a `pr-review` task: read-only, on the owner's behalf, and never a build. The node pulls
the pull request into a detached standalone checkout and runs an adversarial-weighted independent review
over it — both lenses, the same machinery the pre-PR review loop uses — then parks a findings
report the owner walks by hand, finding by finding, through the `walk-pr-review-findings` skill:
dismiss it, comment, or have a session post on the owner's explicit go, always under the owner's
own GitHub login, never an agent's. Nothing is posted, reviewed, or reacted to without that go. A
pr-review task's own resolve is `h9k review resolve <id> --merge-ready` once every finding has
been directed — `--needs-fixes` is refused outright, since there is no diff of this task's own for
a fix session to act on — and completion never observes a merge, because there is no pull request
of this task's own to merge.

A posted review is **followed through rather than ended** (Decisions Log #160). Whichever of the
three routes posts it — `h9k pr approve`, `h9k pr request-changes`, or a review the owner posted by
hand and then closed with `h9k review resolve --merge-ready` — the task parks on the pull request as
`AwaitingAuthor`, shown under **Waiting** on `h9k status` with the pull request and the count of the
reviewer's own open threads. The closeout watcher polls it on its existing cadence: a reply in one
of those threads that the reviewer did not write themselves, new commits pushed, or a re-review
newly requested of them, flags the task
**needs-you** with a line naming what it saw and the pull request that moved — never an author,
because the counts do not observe who wrote a comment. Only the pull request merging or closing,
or a human's own `h9k task abandon`, ever reaches Done from here (Decisions Log #178): every
review thread resolving, with nothing else outstanding, used to end the wait on its own, but a
task that reached Done the moment its threads went quiet would leave nothing live for a mention
arriving afterward to attach to, so that thread-resolution ending is gone and the wait stays open
until the pull request itself ends. A reply that arrives
before the watcher's first look is caught by that look rather than absorbed into its baseline. A
re-review request wakes the reviewer on its own — it is the one thing the watch reads that is an
explicit ask *of* them, and an author who resolves the threads themselves and asks them back
without a word or a push would otherwise leave both sides waiting on the other — and only its
arrival wakes them: a standing request holds the wait open without re-announcing itself. A request
counts as a re-review only when the reviewer has already submitted a review (a dismissed one
included), so the original request that was standing when the watch opened never reads as being
asked back; the review record is read from the pull request's newest hundred reviews, and a login
absent from a truncated page counts as having reviewed. A review of the reviewer's own
that lands on GitHub after the watch woke them (an approval, a changes-requested review, or a lone
thread reply, which GitHub records as its own commented review) reopens the watch: the task returns
to Waiting and the stale needs-you line clears, and the first look after the reopen reports whatever
is still unanswered. A reply reviews no code, so a reopen it causes keeps the head the task already records as reviewed, and a push the reviewer never read stays visible. The reply case is accepted churn. The same reopen clears a false wake an
earlier build recorded, a needs-you raised by a re-review request while the reviewer had no review
at all. A truncated review page skips both, since it cannot say which review is the latest or
whether one exists. While no review of the reviewer's is on the pull request, the Waiting row says
so instead of "waiting on the pull request's author", and a needs-you line says what moved without
the words "since your review". Only
threads the reviewer themselves opened hold it open —
somebody else's unresolved conversation on the same pull request is not this review's business — and
the reviewer's login is read back from `gh` every sweep rather than remembered. `h9k task abandon`
is how a reviewer stops watching early, and the only way: `h9k task resolve` is the Failed-only
attestation exit and is refused on a waiting review. **What this does not do:** the daemon cannot push that line
into a live Claude Code session (no resident agents — an agent sends, the daemon does not), so the
observation records the registered session it was addressed to and the line reaches that session off
the board it already reads.

`h9k pr review <number-or-url> --since-my-review` is the scoped second lap: the replies on the
reviewer's own threads verbatim, plus the commits pushed since their review and that range's diff,
and nothing else — no objective, no blast radius, no CI, no re-read of the earlier findings report.
It reports findings in the same shape, directed the same way. A repeat `h9k task add --from-pr` on a
pull request already held by a waiting, just-answered, or completed pr-review task **names that
task** and says what to do next rather than minting a second one that would know nothing about the
review it was repeating; `--again` mints one deliberately.

`h9k pr review <number-or-url>` runs the reviewer's own lap on top of that same task (Decisions
Log #149). It attaches to the `pr-review` task this node already holds for the pull request, or
adopts the pull request through the same adoption when none exists, reuses that task's read-only
worktree (`--no-worktree` skips it), and prints a briefing for a Claude Code session the reviewer
starts themselves: the stated objective and acceptance criteria when this node can read the
authoring task, the surfaces touched with a blast-radius summary, what CI ran, the merged findings
report when one exists, and the author's own run's settlement, unclaimed residuals and rulings
when this node can read them. Nothing is written to the author's store. The briefing volunteers no
test scenarios, areas of concern or review order — the session gives those on request, and helps
with local setup, the suites, or an end-to-end test — and the session is denied `git push`, every
`gh pr` write verb (`update-branch` and `edit` among them, so neither the branch nor the
description moves under the reviewer's login), every `gh issue` write verb (the same resource
under the other name — one number space, so `gh issue comment` on the pull request's number
comments on the pull request), `gh api` (the endpoint they all reach) and the
reviewer's own two verdict commands, so tests the reviewer writes go to a
branch of their own the session offers to stack on the pull request. The lap ends only when the reviewer runs
`h9k pr approve <task> --note "…"` or
`h9k pr request-changes <task> --note "…" [--finding "<path:line: text>"]…`, each of which posts
the GitHub review on the pull request's current head under the reviewer's own login, records the
verdict, and parks the task on the pull request to wait for its author (above), exactly as
`h9k review resolve --merge-ready` does. The review is posted before anything is recorded, so a
failed post records nothing at all.

That same `pr-review` task starts automatically by default: the daemon polls GitHub, on the
closeout monitor's own interval-with-backoff shape, for open pull requests in each project's repo
requesting this install's own login — read back from `gh` fresh every sweep — and mints,
publishes, and starts the task the review assignment names. `h9k project set <name>
--auto-pr-review off|normal|first|now` chooses the speed (`normal` joins the ordinary queue,
`first` marks it queue-first, `now` claims it immediately, ceiling-exempt), and `normal` is the
default for every project, new and existing, since Decisions Log #161 (it was an opt-in
defaulting to off until 2026-09-08, and had never minted a task on either node in the three days
it was installed). `off` is an explicit opt-out and is honoured for as long as it stands.

A second search runs beside that one, over the same registered repositories: GitHub's own
`mentions:` qualifier for the install's login, read fresh from `gh` on the same sweep — a direct
`@login` mention fires, a team-handle mention never does, since `mentions:` matches only the
former. A mention on a pull request no live pr-review task watches mints, publishes and starts the
identical task type a review request does — never a new one — at the project's own effective
speed, with the same no-backfill cutoff comparing against the comment's own timestamp rather than a
request's. A fresh mint from a mention is also capped, per repository, at ten an hour: a mention
past the cap holds unrecorded rather than minting, and the very next sweep past the window retries
it. A mention on a pull request a live task already covers attaches to it instead of minting
a second one; when that task's report is already parked or it is waiting on the pull request, only
the node the task is placed on dispatches a bounded follow-up lap (the fleet's lowest-id node, for a
task with no placement) — capped at three per task over its
lifetime, on a thirty-minute cooldown between laps, and honouring the same spend budget an ordinary
dispatch does — that reads the tagged comment against the review already done and parks an addendum
beside the report, naming the pull request, who tagged the install, and the first line of their
comment in the needs-you line itself. Every other node still attaches the mention to the task's own
stream, but never claims it or launches a run, naming `h9k pr review --since-my-review` as the
manual lever instead. Every pr-review task the engine queues, from either trigger, is placed on the
node that minted it, so no other node of the owner's fleet claims it from the queue; a review placed
on a node that is down waits for that node, or for `h9k task assign --node` to move it, rather than
being picked up by a peer. The one mention that never dispatches a lap at all is the pull request's own
author answering your review on a task already waiting on it: it is recorded with its own outcome,
not counted toward the cap, and shown as a needs-you row with the reply's first three non-blank lines
(at most 300 characters, quoted as text, never in a prompt), a link to the comment and
`h9k pr review <pull-request> --since-my-review`; the row leaves once the task is Done or Abandoned. A comment id already handled never fires again, and a comment the install's
own login wrote never counts. `--auto-pr-review off` silences mentions exactly as it silences
review requests, with no separate switch for either trigger.

`--auto-pr-review` is a team field and replicates to every node of the fleet and to every
teammate's. `h9k project set <name> --auto-pr-review-here off` is its node-local companion: recorded
on the node where it is run, never replicated, and `on` wherever it was never set. A node switched
off still observes and records every review request and mention for the project, with an outcome
that says auto pr-review is off on this node (distinct from the team setting being off), but it
mints no pr-review task and dispatches no follow-up lap, even for a review placed on it. Every other
node keeps the team speed and behaves as before. Turning the switch back on lets a standing request
mint on the next sweep. The daemon's start-up line, `h9k project show` and `h9k status` print the
team speed and the node's own switch side by side. What it deliberately does not do: refuse to claim
an unplaced review queued by hand (that still falls to the lowest-id node's follow-up fallback, so
while the opted-out node sorts lowest such a task gets no automatic follow-up lap from anyone), offer
a node-wide form covering every project, or designate a replicated "review node" for the fleet.

A mention on a pull request this install's own login wrote is the one exception to "mints the
identical task type a review request does": the task it mints runs only the bounded answer lap,
which drafts a reply to that one comment for the owner to walk, and never the two-lens review of the
owner's own work (decision `dce39370`). The review-request trigger can never reach a pull request's
author, and the author already holds the context the review would have supplied. The cutoff, the
setting, the membership gate, the mint cap and the holds apply to it exactly as to any mention mint. It also ends at resolve: the task completes as Done and nothing watches the pull request afterwards.

Which tasks "cover" a pull request is asked of both triggers by one owner-scoped rule, the one the
task commands apply: a task is this install's own when its holder, else its assignee, else its
creator is this owner's root. A task this node cannot attribute to a known owner is never acted on,
but it may be this owner's own (a parked mint whose creator's root has not arrived yet), so a review
request counts it as covering the pull request instead of minting a duplicate, and a mention is
recorded against no task. A teammate's replicated review of the same pull request therefore never covers a
review request to you, with one exception: a review that was yours and moved to a teammate (a take,
or an offer with `h9k task grant --to`) still answers the standing request it was minted for, live
or closed, and that request's outcome says it was handed over; a later request of you mints a fresh
review. A mention of your login on a pull request only a teammate's review covers
is never appended to that task and never claims it, launches on it, or mints a second one. The
Owner-role pass-through the receive gate gives a sender does not extend to a claim the daemon makes
by itself; overriding another owner's task stays a human act with a stated reason
(`h9k task abandon --holder --reason` and its siblings). The mention is recorded with its own
outcome and shows as a needs-you row with a link to the comment and no command, since the reply
happens on GitHub. A node whose owner has no root fingerprint yet has no team a task could belong
to instead, so every task on it counts as its own, as it does for the CLI.

On a public repository, unattended minting requires the request's or mention's own author to be a
declared hall9k team member — matched on their numeric GitHub id, never their login — while a
private or internal one keeps the collaborator behaviour above with no membership check at all
(security review idea 6be68ee2, finding 1). `h9k project set <name> --review-requires-membership
on|off|default` overrides the visibility-computed default either way; `default` has the daemon read
the repository's own visibility fresh every sweep. The same setting and the same roster gate review
feedback on a pull request this install is watching: a non-member's changes-requested review or
unresolved thread is held for the owner's go rather than handed to a build lap. A non-member's (or a bot's) request still mints
the task, published but held, not queued — `h9k task queue` is the human go — and this node's first
sweep after a restart, before it has recomputed the project's declared members, skips rather than
guesses and retries next sweep.

One pr-review task per pull request per install stays waiting on it until it merges or closes,
whether or not anything was ever posted to it (Decisions Log #178, amending #160):
every review thread being resolved no longer ends the wait by itself, because a task that closed
out the moment it had nothing left to watch would leave a later mention with no live task to attach
to and mint a redundant second one instead. `h9k task abandon` remains the one early exit.

Three properties bound the default. Its state is always printed — one daemon-start line, one
`h9k status` line, and one `h9k project show` row per project, each naming the effective value and
whether it is the project's own choice or the platform default. There is no backfill: a request
GitHub recorded before a project's registration, or before this behaviour first ran on this
install (a cutoff recorded once per install and never recomputed), never starts a task on its own.
And every request is recorded once per pull request with its outcome whatever the setting says, so
`h9k status` carries a needs-you row wherever nothing started, naming the lever that ends that
particular wait — both commands where an explicit `off` held it, `h9k task add --from-pr` alone
where the cutoff did, since a stale request stays stale after the setting is turned on — and an
informational row following the task wherever one is running, never needs-you there, because the
daemon is already doing the work.

One live task per pull request; a withdrawn assignment concludes the task honestly before its run
dispatches, or is recorded as an observation only once it has. No scheduling code of its own:
every speed reuses a general dispatch lever, and the review itself is unchanged.

That rule holds across every node of one owner's fleet too. Two nodes that both watch a project can
each mint a task for the same review request before either sees the other's, because a peer's task
arrives by replication a couple of minutes later. Once both are visible, the task with the smaller
id survives (an id is a UUIDv7, so that is the older mint, and no wall clock is read, so nodes with
skewed clocks still agree): the auto-pr-review sweep, and every replication read that applied events,
abandon each younger duplicate as the owner with a reason naming the survivor, hand any mention the
duplicate recorded to the survivor, and give back the lease and ledger holder this node held for it.
The dispatcher also refuses to claim a review that has an older live auto-created twin of the same
owner on its pull request, which keeps a younger twin that is still queued from starting a run once
the older task is visible. A twin claimed before replication delivered the older task is stopped by
the abandon instead, and its run ends at its next phase boundary. A
teammate's review of the same pull request is a different owner's work and is never touched, and a
review a person adopted by hand is never abandoned by the platform.

### The claim gate

`h9k project set <name> --claim-gate off|tracker-assignee` (default off, today's behaviour
byte-for-byte) makes an external item's own assignment field the single act that hands out work
on a team where every teammate runs their own install against their own database (idea 64c75e43,
Decisions Log #142). With `tracker-assignee`, a task linked to a Jira card, a GitHub issue, or a Linear
issue is claimed on this install only while the tracker shows that item assigned to this install's own
tracker identity — the Jira `accountId` or the Linear user id recorded on the registered connection,
or the login `gh` is authenticated as, read live per check — so two installs cannot both run the same card. Each
check reads the assignee field and nothing else, leaving the one-time content snapshot (#60)
alone, and records what it saw on the task's own stream.

Every claim door re-checks: the dispatcher leaves a refused task Queued and logs once per
episode, and `h9k task drive`/`h9k task start` refuse with the same wording and exit 70.
`h9k task queue` warns and queues anyway, because the tracker is the go signal and the queue is
where the task is meant to wait. A queued task's own line on `h9k status`, `h9k task show` and
`h9k project show` names the item and its current holder. The gate itself is read-only with no
override flag, and a `pr-review` task is untouched — a pull request's own assignment is already
auto-pr-review's signal. A tracker that cannot be read holds the claim rather than releasing it,
quoting the tracker's own error and naming what ends the hold (renew the token, restore the
connection, or wait out the outage), and a held task is re-read no more often than every three
minutes.

`h9k task queue <id> --take` (and `h9k task assign <id> --take` for a task you only hold) is the one write the feature makes, so claiming stops being a
two-place act (Decisions Log #143): in a gated project it reads the linked item fresh and, when
the tracker shows nobody holds it, writes this install's own tracker identity into the assignee
field, reads the item back, records `TrackerAssignmentWritten` from that read-back, and queues —
so the gate then passes on its own. By itself it only ever moves an item from unassigned to you:
one somebody else holds is refused (exit 70) naming the holder with nothing written and the task
untouched, unless an operator at a terminal confirms a reassignment (`h9k task queue`, with or
without `--take`, or `h9k task assign --take`, asks and defaults to no; a task already queued for
you reaches the same offer through `h9k task queue <id>`). That interactive confirm is the only way
an item leaves another person, and nothing unattended does, which includes a
dispatched session, an orchestrator, the dispatcher's sweeps and `h9k task take --force`. A yes
reads the item again, writes only over the holders the operator was shown, reads it back, and
records `TrackerAssignmentReassigned` (project-scoped, so the replaced people's names reach every
member) in place of `TrackerAssignmentWritten`. Already yours records the observation and proceeds. A read-back that names somebody else beside this install is
refused too — two installs took the item in the same moment, which only GitHub can produce, since
`--add-assignee` adds where Jira's write replaces. The write is a field update and never a
transition — Jira gets an `assignee`-only update through the same executor every other Jira write
uses, GitHub gets
`gh issue edit --add-assignee` — so the item's status is untouched, though a team's own board
automation may react to the assignment. Without the flag an interactive queue offers the same
take on an unassigned item and the reassignment on a held one (each defaulting to no), and a
non-interactive one warns and proceeds, never writing silently.
The assignee follows a claim and a give-back: `h9k task abandon`, lease expiry on a project whose
claim gate is off, and `h9k task release` of a ledger holder clear this install's own identity off
the item again (releasing an interactive claim does not). A finished item keeps it, so on a gated
project a different install's later claim on that item is held until a person reassigns it in the
tracker.

### GitHub identity and repository access

GitHub is a second attested account on the identity core's own connection stream, never a second
identity (idea 202383dc, A2b): this install's numeric GitHub id and login are observed on the
bootstrap connection — at genesis bootstrap, again at every daemon start, and again right before
`h9k project add` and `h9k project join` need to know the account is confirmed, since nothing else
naturally triggers a fresh gh read the way the claim gate above does for Jira. `project add`
refuses outright when no GitHub account has ever confirmed (a Jira-only install is exactly this
case); `project join` additionally resolves the project's own repository role through `gh repo
view` and refuses before any key is generated or any ledger byte is written when that role carries
no push. The same round trip mirrors this install's own role, and — only when that role has push —
the repository's full collaborator list, onto the project's own stream, read-only: Hall9k never
calls a GitHub endpoint that would write a permission. `h9k owner show` lists every linked GitHub
account. GitHub signing-key registration and multi-account switching are both parked (idea
202383dc, A2b), triggered respectively by a team wanting automatic admission from the collaborator
list, and a first owner needing two accounts on one machine.

### Claude Code accounts per project

A project can be bound to a node-local claude-code connection (`h9k connection add claude-code
--config-dir ~/.claude-alt`, then `h9k project set <project> --claude-code-account <connection>`), and every
claude process Hall9k starts for it then runs with `CLAUDE_CONFIG_DIR` set to that directory: dispatched
runs and their review, verification, and follow-up sessions, the sessions that belong to no run (the
courier, plan refinement and discovery, the lesson picker, blocker context, closeout triage, and the rest),
the pull-request review pre-flight, and the CLI's own spawns. A run freezes its account at dispatch. Each
spawn is checked against the account recorded for the directory first, and a missing, logged-out, or
different login refuses it rather than falling back to the default login. The daemon holds the refused
work, starts no new work for the account's projects, re-checks on its own, and resumes once the check
passes; `h9k status` and `h9k doctor` name the problem and its fix. The binding and the connection are
recorded on one node and never replicated, so each node of a project picks its own account. Hall9k never
logs in, never reads a login's Keychain item or credentials file, and never handles a token: the login is
the human's to make. Not done: a run's phase line still reads like the node-wide launch hold while it waits
on its account.

### Outside-interaction logging

`h9k task log-interaction <task> --party "<who>" --summary "<what happened>"` is the escape-hatch
invariant's own executor (PLAN.md Decisions Log #123, idea fcaded0b's design rulings 4 and 5):
every dispatched agent's own prompt states that any interaction with a party outside its session —
another agent session reached through the mesh, a human steering it that way, an external service
— gets logged through this command unconditionally, even if the interacting party asks otherwise.
`--human-directed --reason "<why>"` records a human's own call as exactly that, never folded into
the agent's report as though it were the agent's independent decision. It lands as a first-class
`ExternalInteractionLogged` run-stream event, structured the same way `write-jira`/`link-issue`
are — but unlike those, it is not an observation gate: there is nothing external here to verify the
claim against, so this is best-effort by construction, not enforcement: the platform records what
it was told and what its own channels can otherwise see. A human-directed entry rides forward into
a later review pass through the identical settled-rulings surface a `review resolve` verdict
already uses (Decisions Log #88) — a standing instruction, not evidence to weigh; an
agent-initiated entry with no human direction is audit trail only: it lands on the run stream and
never reaches a review prompt, but nothing renders it on `h9k task show` yet (designed but not
built by this task) — reading the raw stream is the only way to see one today.

### Pre-approved merge

A task published or later set `h9k task publish --pre-approved [on|after-human-review]` /
`h9k task set-pre-approved <id> on|after-human-review|off`
removes the owner as a synchronous gate at its own pull request. `h9k task set-pre-approved`
is settable without the dequeue/draft/revise/publish ceremony, on any live task whose pull request
has not actually merged yet — `TaskState.Done` alone does not refuse it, since Done is also the
entire window a pull request is open and closeout is watching it. A Draft refuses too, for a
different reason: pre-approval is part of the readiness contract set at publish, and a value set
here first would be silently clobbered back to off by an ordinary `h9k task publish` that omitted
`--pre-approved`. The bare `--pre-approved` flag still means `on`, so nothing anybody already typed
changed.

Once every ordinary obstruction the closeout monitor already checks has had its say — no conflict,
no pending or failing check, no unresolved thread, no errored review, and no countersign
re-request just issued this same sweep — the daemon reads GitHub's own review decision
(branch-protection-aware), outstanding requested reviewers (a requested team recorded distinctly
from a person, since GitHub exposes no login for one), and Copilot's own bounded settle window,
and merges the moment every one of them reads satisfied, called deterministically with the exact
head commit the sweep observed, no agent session involved. A project on the default `rebase`
merge method gets `gh pr merge --rebase`. One set to `semi-linear` (`h9k project set <project>
--merge-method semi-linear`, a team setting) gets `gh pr merge --merge`, a merge commit whose
subject is the pull request's title and number and whose body is its description with images
reduced to links, and only once GitHub's compare of the base against that head shows the head
already contains the base tip. A branch behind its base is rebased onto the base tip by the daemon
itself and force-pushed, without spending an attempt, and merges once the new head's checks pass; it
parks naming `h9k pr resolve <task> --rebase` only when that rebase cannot be completed. One set to
`squash` gets `gh pr merge --squash`, which collapses the pull request into one commit on the base
with the same subject and body, pinned to the inspected head; GitHub writes it onto the base's
current tip, so no compare read is made and a branch behind its base is never rebased or parked for
it. GitHub completes each merge; the daemon never pushes to
the base branch. GitHub's "Require branches to be up to date before merging" protection is the
server-side guarantee for the moment between the daemon's read and the merge. A
required human approval or an outstanding reviewer is a visible, self-resuming wait on `h9k
status`, never a park — the owner can nudge a reviewer on their own initiative, but the platform
itself never does. A mechanical merge failure retries on the same bounded budget an ordinary
`h9k pr resolve` follow-up spends, and exhausting it parks like any other obstruction. Every other
human waypoint (Failed, a review park, a cap trip) still stops a pre-approved task exactly as it
would an unflagged one, and the merge itself is unchanged as the platform's one true-closeout
moment.

`after-human-review` is the same automatic merge with two more gates ahead of it, checked after
all four above because they are strictly narrower: at least one human reviewer must have been
requested on the pull request at some point, and every requested reviewer must have approved the
current head. Requested-at-some-point is read from GitHub's own review-request timeline net of
withdrawals, so a reviewer who answered still counts (GitHub retires their pending request
silently) while one whose request a human took back drops out. Approval is per-reviewer and
per-commit: a comment is not an approval, and an approval of a superseded commit is not an approval
of the head. A requested team counts toward the first gate and is asked a different question by the
second: GitHub satisfies a team's request when any member reviews, and it is that member's login,
not the slug, that carries the review, so what clears the team is a standing approval of the head
from anybody — while there is none, the merge waits and names the team. (Team membership is not in
the pull request's own data, so which accounts belong to the slug is genuinely unknown to the
platform and is not guessed at; requiring the slug itself to approve would instead hold the merge
shut forever.) With nobody ever requested the task waits — a visible wait with no clock,
naming the owner as the one who adds a reviewer in GitHub or flips the mode to `on`, which is the
emergency path and merges on the next sweep. No project or task setting names reviewers, and hall9k
requests no review to satisfy its own gate; Copilot is classified exactly as it is everywhere else,
through its own bounded settle window, never as the human review this mode waits for.

`h9k status` and `h9k task show` name the logins a pull request is waiting on, in either
pre-approval mode and on a task with none: the outstanding requested reviewers, whoever requested
changes, and which requested reviewers have not approved the current head. On a task that is not
pre-approved this changes the Delivered line from "the merge is yours" to
`awaiting review from <logins>` while any of that is true, and back once none of it is. Where the
observation recorded no login — a branch rule wanting an approval nobody was asked for, a verdict
whose author it did not record — the line states the fact rather than inventing one, or a reason for
its absence.

Depth: PLAN.md Decisions Log #135, #150.

### Recovery

`h9k run kill`, `h9k task retry`, `h9k task resolve`, `h9k task abandon`, `h9k pr resolve`,
`h9k review resolve`, and — on an interactive-mode task — `h9k review proceed` and
`h9k review fixed`, all human-only. `Failed` is a waypoint with exactly three exits, and none of
them is automatic. `h9k run kill` is the one lever below the task level: it stops a run's live
agent session (the daemon-supervised process tree) without ending the task, refusing when `h9kd`
is not running: a stopped daemon supervises nothing, and a detached agent from before the stop
answers to nobody until the next `h9k daemon start` adopts it. The run records **Killed**, never
**Failed**, and the task lands Failed exactly as any other run failure leaves it, with `retry`,
`resolve`, and `abandon` all open next.

### Node-to-node messaging

A note one node sends another, an owner, or the whole project: the first payload kind on the
message transport (idea 202383dc, A2a/M1a/M1b), replacing `notes/node-mailbox.md`'s GitHub-issue
workaround for that traffic, which is retired for node-to-node use as of this. `h9k message send
--to <node:id|owner:fingerprint|project> [--project <PROJECT>] [--about <task-or-idea-id>] "<text>"`
only ever queues in this node's own local store (never git, never a network wait); a daemon
`MessageSweepLoop` is what actually lands a queued envelope in the outbox, batching everything
queued since the last flush into one commit, on a cadence that tightens the moment there is
something to send or read (15 to 25 seconds, jittered) and relaxes when idle (30 to 45 seconds,
jittered), with an immediate re-probe the tick right after this node's own push. The same sweep
periodically squashes this node's own outbox down to envelopes younger than a 48-hour retention
window, never another node's ref. `h9k messages [--all] [--project <PROJECT>]`,
`h9k message show <id> [--project <PROJECT>]` and `h9k message handle <id> [--project <PROJECT>]`
read and act on what arrived; `h9k status` names the unread
count and any sender this node's inbox has had to ignore because that sender's node file does not
vouch for their outbox.

Envelopes are one node's own signed statement, ephemeral by design (Brian's ruling, 2026-09-13):
anything that must survive a node's absence is a file in the ledger, never only a message. Sender
verification is chain-level (idea 202383dc, T1): a candidate key is still read from the sender's
own node file, but it also has to be currently allowed by the project's own ledger chain, bound to
that exact sender's own node id (a project-member owner's own key, or a node vouched into one and
not revoked, recomputed fresh on every read), before its commit signature is ever checked; a sender
whose key does not chain to a project member, or whose key belongs to a different node id, is
ignored the same way an unvouched one always was. Project-scoped end to end now (idea 202383dc,
M2): every eligible project a node is registered to (not archived, with a repository) is swept
each tick through its own repository, never just the first one found; seq allocation and the
per-sender inbox cursor are both keyed by (sender node, local project) so a sender common to two
projects never collides between them; and the wire envelope itself carries a project key generated
once at genesis (a fresh 26-character ULID, never the genesis owner's own root fingerprint —
two projects sharing one genesis owner mint two unrelated keys), identical on every node sharing
the repository and never any one install's own locally-minted project id — see "Multi-node and
peer-to-peer" below for the identity groundwork this key rests on.

### Configuration and policy

Per-project and per-owner settings resolving most-specific-wins over a node default: verification
gates — each one run once, at `h9k project set --verify` time, against a clean checkout of the
project's own base branch, refusing the whole `project set` when a gate cannot pass there
(`--accept-broken-gate` records it anyway, with a loud warning); a run that later fails a gate
races a fresh clean-base comparison against a short recording budget and says the gate also fails
on clean base only when that comparison (in practice, a cached verdict) answers in time, rather
than always waiting on it and reporting a bare gate failure otherwise — agent model
per role, parallelism, commit style, context links, skip-permissions, the Jira
board binding, the backlog policy and its free-text routing guidance, the branch-name template a
project's task branches are cut under, and the post-fix review re-request policy. The owner's own
two settings sit beside those: the post-fix review re-request policy again (a project setting
outranks theirs), and the skill they write in — `h9k owner set --voice-skill <name>`, cleared with
`--clear-voice-skill` and printed by `h9k owner show`. A named voice skill makes every prompt seam
where a session composes text a human reads as the owner's — a pull request description, a
review-thread reply, a commit message, a posted review finding, a drafted reply to a GitHub mention
— tell that session to load the skill and its matching context first (`contexts/code-review.md` for
prose the session posts, `contexts/explainer.md` for a draft the owner reads and decides on). The
skill stays the owner's: it is referenced by name and never copied into a project, a prompt
template, or the platform, and the name has to already be a skill directory in the owner's own user
skills (`~/.claude/skills/<name>`) or in a project home's `skills/` — a name that is in neither is
refused naming both paths. Structure authority does not move: the repository's own PR-description
rule and the project's writing conventions still decide the shape, and the voice skill decides only
the prose. They also declare zero or more review personas from the fixed set engineer, QA,
designer — `h9k owner set --persona <name>` (repeatable), cleared with `--clear-personas` — which
decide how a pull request assigned to them is reviewed: one review session per persona on the
pr-review task's single checkout, reported in one report sectioned in that fixed order. Declaring
none reads as the engineer's review, which is what every member gets today. A fourth persona,
Security, is never declared this way at all — it reviews every pr-review task by default,
gated only by the project's own `--security-review on|off` setting, and its section joins the
report regardless of what the member declared. That one switch also governs the same six security
areas in the pre-PR Adversarial review (on by default, and read as each pass is dispatched); a
review stage composition that runs no Adversarial pass (`ConformanceOnly`, `None`) does no pre-PR
security reading. The QA review
reads a pull request through a blast-radius map, a covered / new-test / walk-through verdict on
every entry, and the project's end-to-end tests run on the review checkout. The designer's own
review answers seven lenses in a fixed order (user experience, conformance to the proposed
design, motion, CSS practice, accessibility, look and feel, design system), reports `no
reference supplied` rather than judging against an imagined design when no Figma link, image
set, or prototype is named, and names the repository's design system or the absence of one.
Whether either one stands the product up is per project and per persona, `h9k project set
--design-review-drive on|off` (default on) and `--qa-review-drive on|off` (default off):
driving also needs a run skill on the ledger, and a driven review walks the changed flows
through browser automation and cites its screenshots beside the findings they support, with the
design review also auditing each walked screen for accessibility. Either report ends by offering
to run the branch locally for the reviewer, and a yes in their orchestrator window runs
`h9k task run-local <task>`: the report carries the task, run and worktree the command resolves,
and the command follows the project's run skill on that checkout, stopping at every step only a
person can do and printing the address when the product is up. `--continue` resumes after such a
step and `--stop` ends it; a launch is also torn down when the task closes out or the worktree is
removed, so none is left running. The node has a
ceiling the dispatcher respects, counted directly in task runs (Decisions Log #111) — the retired
session-denominated setting still converts when the new one is absent, and a per-run session cap
(global default, overridable per task even mid-run) governs how many agent sessions one run may
hold simultaneously. Each project has its own ceiling in the same denomination
(`h9k project set --max-parallel-tasks <N>`, Decisions Log #140), enforced by the dispatcher: a
ceiling rather than a reservation, with `0` as a deliberate pause that holds the project's ready
tasks even on an idle node and that nothing but a human ever raises. A deferred claim stays
`Queued` and names which limit held it — the project's cap or the node's ceiling — in the daemon
log and in `h9k status`, which prints an unmissable line when a paused project is holding work
while slots sit free. The old session-denominated `--max-parallel` value is retired rather than
converted (nothing enforced it, so its number is not carried into a setting that is), with the
retirement named in `h9k project show`/`h9k project set`; `--max-parallel` itself survives as a
quiet alias for the new option. Which project receives a free slot when several are ready is a
round-robin across the eligible ones — longest unserved wins; which of that project's own tasks
takes it is decided by rank then oldest assignment (Decisions Log #188), no
configuration and no cross-project difference at all — with an optional priority tier
(`h9k project set --priority high|normal|low`, Decisions Log #141) that outranks the rotation
while its project has ready work and releases itself when that queue drains, the self-releasing
counterpart to the sticky cap-0 pause. Nothing preempts: ordering decides only who gets the next
free slot, and every claim logs one sentence naming the project that won and why. A node-level periodic token-spend budget (`h9k config set
--spend-budget`/`--spend-period`, Decisions Log #120) paces dispatch the same way: once the
current period's recorded spend, summed live from every session's own token usage rather than a
stored counter, meets the budget, the dispatcher declines to claim further queued work until the
period rolls — never killing or parking work already running. Unset means unbudgeted, and `h9k
status`/`h9k config show` show the current period's own recorded spend, by model, whether or not a
budget is set. `h9k config show` also splits it by the Claude Code account each run on this node was
frozen on at dispatch, one line per account, plus one unattributed line it always prints: runs from
other nodes (whose account record never leaves the node that ran them), runs dispatched before
accounts were recorded, and every session outside a run (plans, card publication, challenges,
feedback steps, couriers, and purged projects' records), whose token events do not say which
account they spawned under. The split is read only by that command; no spend gate reads it.

Within the project the rotation and its tier hand a free slot to, which of that project's own
ready tasks actually takes it is decided by rank before assignment age (Decisions Log
#188): a follow-up lap on a task already past its first pull request outranks a
retry or hand-back before any pull request, which outranks a plain first claim, so a task one lap
from merging is never held behind brand-new work at the ceiling — the queue's own age order still
breaks a tie between two tasks of the same rank, exactly as it always has. The queue-first marker
still outranks every rank, precisely as it outranks the rotation and every tier. A claim's log line
names the rank decision as its own sentence, beside the one already naming the project and why,
only when rank actually decided the slot against another eligible task in the same project — two
tasks of equal rank dispatch oldest first with nothing to report. `h9k status` lists a project's
queued rows in this same order and names the rank each one waits under: inside the sentence that
already says a plain queued row is queued and ready, or, for a follow-up lap already past its
first pull request (which reads Delivered, not Published), on that row's phase line instead, since
the queued-and-ready sentence composes only for a Queued row.

`h9k status` prints a throughput block beneath those spend lines, for the identical period, so
speed and efficiency read beside cost rather than instead of it: how many tasks merged this
period, the median and p90 time from claim to merge, the first-pass merge share (merged with no
reopen and exactly one review cycle), laps per merged task, and the share of each merged task's
own life — from its first entry into the queue to its merge — spent queued behind the ceiling or
waiting on a human. Every figure folds `TaskPassage`, the same record `h9k task show`'s own
passage section renders, so a per-task number and the period's own number can never disagree.
Under five merged tasks in the period every derived figure stays back for a plain count and an
honest "too few to summarize" — a median of two or three data points is a data point wearing a
statistic's clothes. Each row in the queued section also says how long it has waited for its
present slot, and the section's own heading carries the period's total queue time — every task
that queued during the period, whether it is still queued now or has since been claimed, not just
the rows still on the board. `h9k project show` prints the identical block scoped to its own
project, the current period beside the previous one, so a trend reads without needing two
separate reads to compare.

The throughput block also reports who ran the period's phases, using the classification above: the
share of phases a person ran by hand, that were delegated to an agent, that ran automatically, and
that an override skipped. Each share is a share of the period's total phase count over the same merged
tasks the other figures read, not an average of each task's own percentage, and it stays back under
five merged tasks like the rest. The same fold splits the shares per owner, keying each phase to the
owner who held the claim it ran under by that claim's root fingerprint (resolved from the owner's local
id when an older claim recorded none), so one person's several nodes count as one owner; an owner's
slice counts the merged tasks with at least one phase keyed to them and holds back its shares under
five. When more than one owner held claims in the period the block adds a line for the viewer's own
phases, keyed by this node's owner root, and never prints another owner's figures. `h9k status` shows
the install-wide shares for the current period, and `h9k project show` shows the project's, the current
period beside the previous one.

The review loop's four cycle caps — the conformance and adversarial per-track caps, the mandatory
final-full-pass round cap, and the task-lifetime review-cycle budget that survives run resets — are
settable the same way, at three levels apiece with the same
task-then-project-then-node-then-compiled-default order: `h9k config set` for the node default,
`h9k project set` for a per-project override, and `h9k task set-review-caps` for a per-task
override that can be changed even while the task's run is already in progress.

Which pre-PR review stages a run gets is itself a setting (`--review-stage-composition` at
`h9k config set`, `h9k project set`, and `h9k task add`/`revise`, Decisions Log #129): the full
pipeline (default), one lens only (`adversarial-only`/`conformance-only`), the mandatory final
full pass skipped (`skip-final-pass`), or no pre-PR review at all (`none`). Resolved once, at
each run's own dispatch, and frozen for that run's whole lifetime — unlike the cycle caps above,
a mid-run change reaches only the task's next run — and recorded on the run's own stream, so
`h9k task show` always answers which pipeline shape a given run actually ran under. A value that
removes a load-bearing guarantee (Decisions Log #92, or a lens's own attention budget) is refused
at set time unless acknowledged with `--accept-reduced-review`.

### Installation and release delivery

A tagged commit on `main` becomes a GitHub release carrying self-contained `h9k` and `h9kd`
binaries for macOS arm64, Windows x64, Windows ARM64, Linux x64, and Linux ARM64 (`.github/workflows/release.yml`), each
bundled with the canonical skill set, the canonical prompt-template set, and a `checksums.txt`. A
bare machine with no repo checkout and no .NET SDK bootstraps from that release directly
(`scripts/install.sh` / `scripts/install.ps1`, or the agent-followable [`docs/INSTALL.md`](INSTALL.md)):
fetch via `gh`, verify the checksum, ask consent, install, and finish with `h9k doctor`. `h9k
install` publishes binaries to `~/.hall9k/bin`, links `h9k` onto the PATH, and publishes the skill
set to `~/.hall9k/skills`, either from a local `dotnet publish` (`--repo`) or from an
already-downloaded release payload (`--from-release`). The same run also publishes the canonical
prompt-template set to `~/.hall9k/templates`, a sibling directory rather than a member of the
skill set: a template holds a prompt builder's own judgment-layer prose (readable, diffable,
overridable, exactly like a skill), never a `SKILL.md`, and is never seeded into a project home or
a session's own skill list (PLAN.md §16 #175). `--from-release` refuses a payload
missing a `templates/` directory before anything is staged, the same gate it already applies to a
payload missing either binary, rather than installing binaries and silently leaving a prompt
builder without its prose. `h9k update` is the same `--from-release` path wired to `gh release
download`, for a machine that already has `h9k`. The daemon has a CLI-owned lifecycle with a
strictly opt-in autostart (a launchd LaunchAgent on macOS, a Task Scheduler logon task on
Windows) that snapshots the environment it will need and reports any tool it cannot resolve.
Daemon start/stop/status run on macOS, Windows, and Linux; autostart runs on macOS and Windows
(see Windows support, below, and Decisions Log #3 for why neither is a service).

`h9k uninstall` reverses the install without reversing the work: it stops a running daemon,
unregisters autostart, removes the PATH link, and deletes only what `h9k install` itself wrote
under `~/.hall9k` (bin/, the skill set, the prompt-template set, the Postgres compose file, the
daemon's log and pid files) — never a registered project's home, `config.json` (an operator,
`h9k install` itself when nothing was configured yet, or `h9k doctor`'s start-offer may have
written it, and uninstall keeps it regardless, since it is the reconnect path a later install
needs), credentials, or the global idea/run fallback directories, which are real work living as
siblings of those files, not the install. The
`hall9k-postgres` Docker container is only ever stopped — its data volume is never touched,
because the data lives in Docker rather than in the home this command trims, and a later
`h9k install` reconnects to it. `--purge-data` is the one path that destroys the container and its
volume too, and it names what is about to die and asks for confirmation first, refusing outright
in a non-interactive session without an explicit `--yes`.

See [PLAN.md Decisions Log #78, #83, #85](../PLAN.md).

### Archiving, purging, reactivating, and renaming a project

`h9k project remove <project>` archives a project on this install: an event on its own stream,
reversible, and nothing is deleted — a different "archive" from the task-directory one described
below, which only moves a finished task's files inside a project's home. Once archived, the
dispatcher never claims the project's tasks, the project-home render, closeout, and auto-pr-review
sweeps skip it, `h9k project list` hides it by default (`--include-archived` shows it, marked archived
with the date), and `h9k project show` names it archived with the date. It is refused while any of
the project's tasks sits in a state the daemon may still act on — anything other than Draft,
Published (always unassigned, Decisions Log #34), Done, or Abandoned — naming those tasks and the
fix; drafts and unassigned published tasks stay exactly as they are, hidden with the project.
`h9k project reactivate <project>` ends the archive in place: same id, settings, tasks, ideas, and
recorded home, and every sweep resumes for it immediately, reporting whether the home directory is
still intact on this machine. `h9k project rename <project> <new-name>` changes a project's name
and nothing else — no task, run, or idea references a project by name (verified 2026-09-12), so
only display and the duplicate-name check are affected, and the home directory on disk keeps its
old folder name. Registering under an archived project's name (`h9k project add`) offers to
reactivate it in place, or to rename the archive and free the name for the new registration;
`--reactivate-archived` and `--rename-archived-to <NAME>` answer that non-interactively, refusing
with the three choices named when neither is given and there is no terminal to ask. All three
commands act on this install's own database only — a registration of the same repository on
another node is unaffected. See [PLAN.md Decisions Log #182](../PLAN.md).

`h9k project remove --purge` is the one command in Hall9k that actually deletes something: it
accepts a project already archived, or archives one first in the same transaction, then schedules
a permanent hard delete of the project's database footprint — its own stream, every task, run,
idea, and epic stream it owns, and their projection documents — 24 hours out. Linked tracker items,
the repository, and the home directory on disk are outside its scope and are never touched; the
confirmation names the scope in numbers (tasks, runs, ideas, and epics) and the deadline, and refuses under
the identical task-state predicate a plain archive refuses under. `h9k project cancel-purge
<project>` ends a pending purge before it fires, leaving the project archived, never reactivated —
reactivating a project with a purge still pending is refused, naming the cancel command, so a
project cannot go live again while a sweep is still scheduled to destroy it. The same reasoning
refuses new work a purge-pending project would otherwise carry to the deadline and lose along with
everything else: `h9k task add`, `h9k idea add`, `h9k epic add`, `h9k idea promote`,
`h9k idea move`, and `h9k pr review` all refuse against a project with a purge scheduled, naming
the deadline and the cancel command. A daemon sweep,
alongside the closeout and auto-pr-review sweeps, checks for due purges on start and on its own
poll interval, so a purge whose deadline passed while the daemon was down fires on the next start
rather than never; it logs what it destroyed in numbers. `h9k project list --include-archived` and
`h9k project show` mark a purge-pending project with its deadline and the cancel command. Purge
acts on this install's own database only, the same as archive, reactivate, and rename. See [PLAN.md
Decisions Log #185](../PLAN.md).

### The project home

Every project owns a directory in one shape on every machine: a generated `AGENTS.md`, a
rendered `decisions.md` and `lessons.md` beside it, `repo/` (bare clone, `dev/` worktree, task
worktrees), `ideas/`, `tasks/`, `skills/` seeded from the install's canonical set, and a
generated `.claude/` adapter. `h9k project add` creates it and
`h9k project init` is the adopt-and-repair path; both are platform code end to end, with no agent
anywhere in the recipe, and both are idempotent. The dispatcher composes the home into every
agent briefing, so a dispatched session is told where the skills and the docs are rather than
hunting for them.

Every task owns a directory under `tasks/` (`<shortid>-<slug>/task.md` plus a `workspace/`), and
every idea with a project renders the same shape under `ideas/`; the daemon keeps them rewritten
by sweeping the store, not by watching individual events, and reconciles the directory on its own
startup (backlog 48). The render is one-way: a human edits the file and applies it back with
`h9k task revise <id> --file` (there is no `--file` form for ideas — paste the note back as the
argument), and the store, never the file, decides what happened. An idea with no project yet has
nowhere to render into, so it stays in its global discovery workspace until assigned.

A task's directory moves to `tasks/_archive/` the moment it is terminal — true closeout, or
abandoned — and moves back once it isn't any more and its current run is no longer live, so a
project's `tasks/` folder shows a human only the work still worth their attention, with every
finished task's history one click away rather than mixed in with it (backlog 51). The liveness
check is deliberate: moving a reopened task's directory back out from under a follow-up run that
is still writing into it would race that run, so the render sweep defers the move until the run
has left its actively-running states, and every daemon-side reader resolves a run's directory
dynamically (`RunPaths.ResolveCurrentDirectory`) rather than trusting a stale recorded path, so a
parked run still finds its own files once the sweep does move it back. `Done` alone does not
qualify: a task reads Done from the moment its pull request opens, and only true closeout — the
merge the closeout monitor actually observed — moves it to the archive, so a task with an open
pull request stays exactly where it was.

A new run's directory lands under its owning task's directory (`<home>/tasks/<shortid>-<slug>/
runs/<run-id>/`) once the project has a home, so browsing the task's directory tells its whole
story — contract, workspace, every attempt — with no top-level `runs/` inside a home (backlog
49). An idea's discovery workspace follows the same rule, decided once at capture and never
revisited: an idea captured with a project whose home already exists gets its workspace under
that home from the start, and everything else keeps it at the platform-global location
permanently, even once later assigned to a project (backlog 49). Both fall back to the
platform-global locations they always used — `~/.hall9k/runs/<run-id>/` and
`~/.hall9k/ideas/<idea-id>/workspace` — when there is no home to put them under, and a stream or
idea recorded before this shipped keeps reading from exactly where its files have always been.

The hall9k project itself completed this same move into its default home (backlog 52): the
project's home at `~/.hall9k/projects/hall9k` is canonical, and this repository is that home's
`repo/dev` worktree.

### Orchestrator windows and their recipes

A node, project or solution orchestrator window is a lean, disposable terminal session that owns a piece of
the platform (the machine, or one project's work) without implementing anything itself; the seam
is one sentence, the node owns the resource and the project owns the work. `h9k install`,
`h9k project add`, `h9k project init`, `h9k solution init`, and a project-home render each write a tiny, always-
overwritten `recipes/launch-anchor.md` and its companion `recipes/settings.json`; those two files
are the only thing the platform ever renders, and the anchor hands off to `recipes/orchestrator.md`,
which the `orchestrator-recipe-generator` skill
writes once per node or project and never has the platform overwrite (a re-run writes a `.new`
file beside it instead). Launch text (the exact command an operator pastes to start a
window) is a per-agent-CLI setting on the project or the node, shown and replaced with
`h9k orchestrator launch-text show`/`set`, and `h9k orchestrator measure` runs a fixed one-turn
probe and stamps the observed turn-one token cost onto that same record. `h9k orchestrator node`
and `h9k orchestrator project [PROJECT]` print a window's daemon liveness, launch text, recipe and
journal paths, and last-measured cost; neither one launches a session (Decisions Log #147).
Whether a window is actually up is a separate, recorded fact: a window registers itself
(`h9k orchestrator register`) as the launch anchor's first start-up step and deregisters when the
recipe restarts or closes it, the daemon records a registered window whose process is gone as
lost, and `h9k orchestrator status` and the `h9k status` header both name the live one. Liveness
is by process id, so it holds for any vendor's CLI (Decisions Log #237).

`h9k orchestrator feed --project <name>` is what a fresh window reads at start-up to learn what
happened while none was live: everything past that project's own cursor that its interest filter
admits, oldest first, grouped by task, each as one plain line the feed's own table of event type
to wording composes for it. `--drain` advances the cursor after printing, `--since <time>` reads history
without moving it, and the two are refused together. The filter is one deterministic table from
event type to level, with no model in it, and the level is a per-project setting
(`h9k project set <name> --orchestrator-feed actionable|transitions|everything`, default
`transitions`); a message from a person is admitted at every level. A teammate's replicated activity on a task
your owner root may not act on is left out, and another owner abandoning or resolving your task is admitted
at every level as an urgent item. The feed keeps no store of
its own — a cursor over this node's own event log plus a filter — so nothing is buffered and
nothing is lost by not reading it.

The daemon reads the feed on its own now: a short-lived, cheap-model **feed courier** (idea
89471598, piece 3) spawns per project once undrained items exist, an orchestrator is live for
that project on this node, no courier for it is already running, and a batching wait has
elapsed. The wait is a ceiling (`h9k project set <name> --courier-max-wait`, sixty seconds by
default) a busy feed climbs toward and a quiet one drops from — zero after ten quiet minutes — and
a park, a dispute, daemon trouble, a message from a person, or a reply to a review you left bypasses it outright. A per-day
spawn cap (five hundred by default) guards a storm. The courier's own prompt carries no recipe and
no AGENTS.md — just the feed items as `--drain` itself would print them, plus the instruction to
address the orchestrator's own registered session through Claude Code's cross-session mesh
(`SendMessage`) and report back; the daemon drains the feed itself once it sees the reported
delivery, so a failed send leaves the cursor exactly where it was for the next attempt. It runs as
a run with no task, its own model role (`h9k config set --model-courier`, `claude-sonnet-5-5` by
default — cheap by construction, unlike every other role's blank shipped opinion), counted in
`h9k status`'s spend line the same as any other role's. The lesson picker (`h9k config set --lesson-picker`) runs on the courier's model and effort for the same project and node, so `--model-courier` and `--effort-courier` move it too.

### The draft challenge

`h9k task challenge <id>` records a node-scoped request on a Draft, and the daemon on that node starts exactly one
headless session for it: Opus 5.5 at high effort unless `--model-challenge`, `--effort-challenge`, or the project's
own model or effort say otherwise, on any node whatever its default model. The session reads the project's
reading checkout at a named commit, tests the draft's claims, and writes a report whose closing block the daemon
parses into one event (a verdict and the counts of its must, should, and park changes, or a failure from a closed
list). The prose stays in the file on the node that ran it, the event holds nothing the session wrote, and nothing
applies a verdict. `h9k project set --require-challenge` (on unless recorded otherwise) makes `h9k task publish`
refuse a draft without a usable verdict unless `--skip-challenge "<reason>"` states why. A challenge holds no run
slot. Not built: a per-project prompt addendum.

### Plans

`h9k plan start <draft> [<draft>...]` records a plan on a stream of its own, on one node, and the daemon on that node
carries each draft through a refinement session, an independent challenge, and (under a cap of two rounds per draft) the
changes the verdict accepts, then publishes the drafts with the behaviour of `h9k task publish --no-queue`. It parks
for a person, for a reason from a closed list, when it cannot finish, and `h9k plan resume` or doing the parked draft's
step by hand answers the park. A plan creates no run, lease, branch, or worktree, and its sessions hold no slot against
the run ceiling. It needs a project that runs agents with skip-permissions. Works today: one project's drafts per plan,
starting at refinement or challenge; starting from an idea (`h9k plan start --idea`), where a headless discovery session
writes a report into the idea's workspace and the plan parks at a gate, `h9k plan pursue` cuts the report's proposed
tasks as drafts (with `--epic-title` for one epic: a solution epic in a project that belongs to an open solution, as `h9k epic add` makes, and a plain project epic elsewhere) and `h9k plan stop` ends it as a normal ending; and cancelling.
Designed but not built: a drafting session (the report proposes objectives and pursue cuts them, so no third session writes
them), adding a draft to a live plan, carrying an idea's workspace between nodes, a third gate answer for another look (stop,
then start a new plan), a time limit on the gate, an attestation for ideas that carry a tracker link (they are refused), and
a settable round cap. Never doing: plan records that travel to other nodes (a plan is a fact about one node's daemon), and
automatic retry of a failed session.

### The macOS signal fence

On macOS, every agent session the daemon spawns through the executor runs under `/usr/bin/sandbox-exec`
with a one-rule seatbelt profile that lets the session signal only processes it started, detached and
re-grouped ones included. It exists because a dispatched session's own cleanup command (`pkill -f "vite"
-P 1`, which BSD pkill reads as three patterns) once sent SIGTERM to about sixty of the operator's own
processes, and it is a stated stopgap until Claude Code's own sandbox can run a headless browser. Before
each contained spawn the executor confirms `sandbox-exec` exists and applies the profile; if either
fails, no agent starts and the run's launch failure names containment. `h9k config set
--session-containment false` turns it off at the daemon's next start. It does not cover Docker,
launchctl, Apple Events, file writes, sessions started by `h9k task start` or `h9k task delegate`, or
Linux and Windows, and it blocks anything that applies its own seatbelt sandbox and every setuid binary
except `/bin/ps`. The profile constant's doc comment (`SessionContainment.Profile`) is the full boundary.

### The help tree

Every command carries a domain-language description and at least one worked example, enforced by
a test that walks the shipped tree. A command line that never reaches a command is answered with
that command's own help rather than a stack trace.

---

## Designed but unbuilt

Each of these has a written design. Reading the linked file is faster than asking.

### The mid-run question loop (Slice 2)

The design is settled: an agent that needs a decision calls `h9k ask` and **exits**, and
`h9k answer` resumes the session with the answer injected, so a run can park for hours without
holding a process open. The `QuestionAsked` and `AnswerProvided` events are already on the task
stream. **The `ask` and `answer` commands do not exist.** An agent that needs a decision today
makes the most reasonable call and records the assumption in its handoff, and nobody should tell
a human they can answer a running agent.

See [PLAN.md §13](../PLAN.md), Decisions Log #5.

### Windows support

Windows builds and tests in CI (with the Docker-dependent integration tier excluded, since
Windows runners cannot run Linux containers). `h9k install` and `h9k update` place release
binaries on Windows and put `h9k` on the PATH; `h9k daemon start` / `stop` / `status` and
`h9k daemon autostart enable` / `disable` all work there now too — `IProcessManager` gained its
Windows implementation (spawn via `cmd.exe`, kill-tree and reattach shared with macOS since
neither turned out to be OS-specific), and autostart is a Task Scheduler logon task, never a
service, so it runs as the signed-in user and credentials work exactly as they do on demand.

What is still outstanding, on purpose, is the real-machine walk: this task's own acceptance was
split so that the lifecycle code, its tests, and CI are checkable here, while the actual install
→ doctor → daemon start → autostart → one-task-to-a-PR walk on a physical Windows machine is
Brian's own acceptance step once a release exists to walk from — not something a dispatched run
can demonstrate for itself.

How the daemon gets its log on Windows is worth knowing, because it was a named gap here until
recently. Both launch paths used to start the daemon as `cmd.exe /c "h9kd < NUL >> h9kd.log 2>&1"`,
and cmd.exe holds an append redirect's target with `FILE_SHARE_READ` only for the whole run:
readers welcome, a second writer refused. So the daemon's own attempt to take over its log with a
rotation-safe append handle was refused at every single start, and so was the log rotation's own
open, which left the 8 MB budget unenforced while a Windows daemon ran. Both paths now open the
log themselves with `FILE_APPEND_DATA` and a share mode that admits readers, other writers and a
delete, hand that handle to h9kd as its stdout and stderr, and close their own copy, so the daemon
is the only writer left on its own log: the takeover succeeds on the first attempt and the
five-minute rotation tick enforces the budget while the daemon runs, on a node brought up by the
logon autostart task as much as one started by hand. The autostart chain needed a vehicle for that
handle, since its command line is composed inside VBScript where no handle can be passed, and h9k
itself is that vehicle (`h9k daemon autostart launch`, between cmd.exe and h9kd). One upgrade
wrinkle: nothing but `h9k daemon autostart enable` rewrites a registration's launch script, so a
machine that was already registered before this landed keeps launching the old way, and the
daemon's own start-up warning says so and names that command.

See `SLICE-1.md` S1-14, Decisions Log #3, #78, #85, #217, #222.

### Token visibility and exhaustion

Token usage is recorded per session on every run, and cost is observed rather than derived. What
is missing is the reporting: the pull request footer is written once at open rather than kept
current, and `h9k task show` has no tokens surface. Separately, when the subscription window runs
dry mid-flight, sessions die as generic errors instead of being recognised as a recoverable,
clock-bound condition that should hold and resume.

See [`backlog/36-token-visibility.md`](../backlog/36-token-visibility.md) and
[`backlog/40-token-exhaustion.md`](../backlog/40-token-exhaustion.md).

### Watching and peeking

Two separate absences, each designed:

- `h9k watch [--notify]`, the blocking watcher that owns desktop notification. Nothing pushes a
  notification today, and no session should promise to.
- A session peek: "what is the agent doing right now" is a filesystem dig rather than a command
  ([`backlog/21-session-peek.md`](../backlog/21-session-peek.md)).

`h9k doctor` — the database doctor check — is built (Decisions Log #73, #74; see
[operations.md](operations.md#postgres)). It diagnoses reachability, credentials, and schema, and,
before any of that, whether the tools a registered project needs are actually on PATH (git always,
gh when a remote is GitHub, the same facts the generated project `AGENTS.md` lists). It does not
diagnose the separate daemon-liveness gap described in
[operations.md](operations.md#known-operational-gaps) (whether a running daemon is serving *this*
database), which stays open.

### The slim agent profile and auxiliary sessions

Every dispatched session spawns with `--strict-mcp-config`, connecting to no MCP server at all —
none of the owner's account connectors (Gmail, Slack, Drive, Calendar) are inherited, whether the
session is trusted or not. CLIs remain the on-demand capability path. What is still unbuilt is
the finer-grained design [`backlog/29-slim-agent-profile.md`](../backlog/29-slim-agent-profile.md)
originally proposed — MCPs declared per task when a mission genuinely needs one — since today's
default is a flat zero rather than a per-task declaration. Alongside it, a running agent
requesting an auxiliary session with declared capabilities is designed and unbuilt.

See [`backlog/29-slim-agent-profile.md`](../backlog/29-slim-agent-profile.md) and
[`backlog/30-auxiliary-sessions.md`](../backlog/30-auxiliary-sessions.md).

### Sequencing the ready set automatically

The dispatcher is deliberately mechanical: it takes queued tasks in order and has no idea whether
two of them collide. Inferring that is currently a human judgment, documented in
[AGENTS.md](../AGENTS.md). A coordinator agent that reads the ready set, estimates file
footprints, and authors `--blocked-by` edges with a recorded why per edge is the eventual answer;
what it waits on is enough manually authored edges to know what a good one looks like.

See [`backlog/IDEA-coordinator-agent.md`](../backlog/IDEA-coordinator-agent.md).

### The formal funnel

`h9k idea add`, promotion, and idea fan-out into any number of drafts (`h9k task add
--from-idea`, `h9k idea conclude`/`archive`, backlog 31) exist. Triage as a batch gate,
conversational discovery as a named flow, and the parking garage with resurfacing counts are
designed and unbuilt.

See [PLAN.md §3 and §7](../PLAN.md).

### Multi-node and peer-to-peer

Everything needed to keep the door open is paid for: owner as a first-class entity, globally
unique ids, no single-owner assumptions in streams or projections, and lease-based claiming that
works identically for one node or twenty. Identity core is built on top of that (idea 202383dc,
piece A2a, Decisions Log #190): every node generates its own ed25519 signing key under
`~/.hall9k/keys/<node-id>` (`h9k project join`), an owner is one root key across every node that
claims it, and every ledger write from an enrolled node is signed. Node-to-node messaging is built
on top of identity core (see "Node-to-node messaging" above): one node's own signed note to
another, an owner, or the whole project, over the same signed-ledger-write foundation. The team
half of identity is built too (idea 202383dc, T1): vouches and revocations
(`owners/<root>/nodes/<node-id>.yaml`, `owners/<root>/revoked/<node-id>.yaml`) let one owner's
already-enrolled node admit another of that owner's own nodes into the fleet (`h9k node vouch`),
while revoking one (`h9k node revoke`) takes one of the owner's own live root keys, never merely
an already-enrolled node's, so a compromised fleet node can never revoke its own peers (idea
6be68ee2, trust-ledger finding 2); project membership (`refs/hall9k/ledger/members`) is its own ledger ref, one
`members/<root>.yaml` per member, genesis self-written by the first plain join (no `--owner`, no
`--invite`) once that ref's own `members/` folder is entirely empty — a join carrying an invite
never self-writes it, whatever the folder's own state, since an invite is by definition not this
project's first member (idea 202383dc, T2 criterion 3) — `h9k project members`/`member remove`;
and `GitLedgerChainReader`
recomputes, on every read of every ledger and messages ref, exactly which signers a project's own
chain currently trusts, each write checked against the signing chain's own live state at read time,
never a snapshot pinned to that write's own claimed committer date. A stranger's own self-consistent
root and node file are ignored everywhere they were never made a member, and recorded rather than
silently dropped. Invites close the hand-run gap (idea 202383dc, T2): `h9k node invite`/`h9k project
invite [--role]` mint a single-use secret (`owners/<root>/invites/<invite-id>.yaml`, holding the
secret's own hash, claim, role, expiry, and spent flag, never the secret itself, which stays only in
the minting node's own local store), `h9k project join --invite <secret>` proves possession by
writing `HMAC(secret, this node's own key fingerprint)` into its own node file, and the minting
node's own daemon sweep matches the proof against its outstanding invites and vouches the node or
member in with no further prompt: a second human's node joining an owner's root no longer needs a
hand-run `h9k node vouch` at all. A node already vouched under an owner's root on one project ledger
can carry that vouch into a brand-new project ledger as evidence (task f53fecfd, PLAN.md §16
Decisions Log): `h9k project join [--from-project <name>]` writes a verbatim copy of the source
root file plus a bundle embedding the source vouch and the raw bytes of both signed commits, and
`GitLedgerChainReader` verifies the bundle entirely offline against the embedded evidence, with no
fetch of the source project ever reaching the target — the root-holding node never has to touch
the new project at all. Event replication (M2a, the one thing a message was deliberately never
trusted with) shipped on top of M2's own project-scoped outbox streams described above rather than
retrofitting project scoping into it later: every project-scoped event now rides an outbox to
every node, a node that finds a gap in a sender's sequence (or a squash) catches up instead of
stalling, an explicit catch-up ask is served from below the answering node's own switch-on point,
a brand-new node's first sync brings a project whole from genesis with its tasks, runs, and ideas,
and ideas and tasks each carry a `private`, `fleet`, or `team` replication scope. A
project-settings-shaped event (a team settings change, a member vouch or removal record, a prompt
addendum, or a run skill) applies on a receiving node only when the verified sender key traces to
an Owner-role project member's own chain for that exact sender node id; anything else is dropped
and logged, never silently merged, and the receiver never re-signs a foreign addendum or run skill
under its own key (idea 6be68ee2). The prompt-addenda ledger ref itself carries the identical rule,
not only its replicated echo: a node only ever pushes a project's own addenda to the ledger from a
node whose own owner is currently that project's Owner-role member, and every node's own materialize
sweep, per builder, walks that path's own ledger history newest first for the first commit an
Owner-role member's own chain (root key or a currently vouched node key) authorized — a member's
overwrite, a member's delete, an unsigned commit from a repository collaborator with push access but
no ledger key, and a revoked node's commit are all skipped over, restoring the owner's own last
authorized content rather than losing it. **Still not
built**: no node discovery and no gossip, which is the reachability half of
[HALL9K-P2P-DESIGN.md](../HALL9K-P2P-DESIGN.md) rather than the trust half above.

**A force-push over an append-only ledger ref is refused, and a write heals it (idea 6be68ee2).**
Every fetch of an append-only ref (every ledger ref except a node's own outbox, which is squashed and
force-pushed with a lease by design) lands in a private staging name first and is checked against the
last tip this node itself verified, kept as a local-only `refs/hall9k-verified/<path>` ref beside the
live one, before either ref ever moves. A rewind, or a side merge whose first parent is the old tip
and second parent the current one (a plain fast-forward to origin, but never on the mainline chain a
replay actually walks), is refused: the node keeps reading its own verified tip, the refusal is
recorded (`h9k status` names it, with the repair command), and the very next write to
that ref heals a pure rewind on its own by pushing forward from wherever origin now sits. A genuinely
divergent history is never healed automatically: the push fails and a human reconciles which history
is correct, or clears the local marker (`git -C <bare> update-ref -d refs/hall9k-verified/<path>`) to
accept a legitimate owner rewrite (purging a leaked secret) as the new baseline. Two residuals are
accepted rather than engineered around. First, a node offline across the rewind adopts it if the
rewind point is past its own last verified tip, since there is nothing locally to check the rewind
against yet. Second, and for the identical reason: a node with no verified tip of its own yet seeds
one from whatever it already holds locally when it has something, or, with nothing local either,
adopts whatever origin currently holds outright, so a fleet that had already rewound before this
check ever shipped, a fresh clone, and a new joiner's first fetch all trust origin (or their own
stale local copy) blind on that first contact; only the fetch after that first one actually checks
anything against the tip it just seeded or adopted.

Separately, because a membership write is judged against the owner chain's own
live state rather than any point-in-time snapshot, a revocation retroactively voids every membership
write the revoked node ever signed, and a later re-vouch of that node restores them on the next read
— accepted as the correct behavior of the walked latest-of-vouch-or-revocation model, not a design
gap.

**A node revocation, a members-ref write, and a role change are each judged against the owner's own
live root-key set at read time, not a point-in-time snapshot (idea 6be68ee2, trust-ledger finding
2).** A member file whose last write was signed by a node that is later demoted from a live root
key (the one active succession heir whose rank a root revokes, since no other write path signs
membership with anything but K0) stops being authorized the moment that is true, and only a fresh
root-signed write (an ordinary same-role re-invite, if it happens to change nothing, or `h9k project
member reaffirm`, if it does not) brings it current again. This is accepted as the correct behavior
of the walked live-state model, not a design gap. `h9k node revoke`, `h9k project invite`, `h9k
project member remove`, and `h9k project assign-key` all refuse before any push when this node's own
key is not itself a live root key of the owner, naming the root and the command to re-run from a
node that holds one.

The peer-to-peer branch's reachability half is still only a design (mDNS on the LAN, hole
punching, a relay on 443, QUIC throughout), written down in
[HALL9K-P2P-DESIGN.md](../HALL9K-P2P-DESIGN.md) and Decisions Log #38 to #58. Its identity half,
the two-tier key hierarchy, is what the paragraphs above describe as built, carried over the
project's own git ledger instead of that document's own transport. Having a design does not decide
the remaining branch; it removes "we do not know what it would look like" as a reason to avoid it.

---

## Deliberately not doing

These are decisions, not gaps. Proposing them is fine; assuming they were overlooked is not.

**The platform never merges your pull request by default.** That is the last human checkpoint and
it stays one for any task that has not deliberately opted out of it. `Delivered` means the work is
on a pull request and every automated thing that could be said about it has been said; `Done`
waits for you to merge it — unless the task was published, or later set, pre-approved (see
"Pre-approved merge" above), in which case the daemon is the one waiting on GitHub's own gates
instead, and merges the moment they read satisfied.

**No bot identity.** Agents act as the node owner's git and `gh` identity, and the work is
authored by the human. No `hall9k-agent[bot]`, no `Co-Authored-By` trailers, no
generated-with footers. The audit trail lives in Hall9k, not in commit cosmetics.

**Agents never open a pull request, and never start a review thread.** The daemon opens pull
requests, and there is deliberately no create-pr skill. Agents reply inside existing threads only.
That second rule is load-bearing rather than stylistic: since every comment is authored under the
human's login, a thread's first comment being a reviewer's is the only thing that distinguishes
feedback from an earlier agent's reply.

**The platform never composes a Jira card's content, and never transitions or closes one.** Issue
types, required fields, and routing rules are the organisation's configuration, so composing a
card's content is always an agent's or an operator's judgment — but hall9k is the sole *executor*
of every Jira write (create, update, comment): composition and execution are split, and the
executor refuses a transition or a close regardless of what was composed, because which status a
merge means is a team's workflow rather than a fact about software. The one write the platform
initiates entirely on its own is a comment on the card when the task's pull request merges. The
claim gate's own `--take` on `h9k task queue` and `h9k task assign` (#143) writes one field — the assignee, on an item nobody
holds (or, after a confirm at a terminal, one somebody else holds), on a human's explicit say-so — and no status, which is exactly why it does not breach this:
who is holding a card is not which state it is in. (On an item somebody else holds, the same
write happens only after an operator at a terminal confirms it.)

**Never guess at an unobserved fact.** Audit fields, history, and identifiers record what was
actually observed, and the unobserved is represented as explicitly unknown. A quiet pull request
reads as "no external review activity observed" rather than "clean". A session whose process
cannot be seen reads as "liveness not observed here" rather than as either answer. An agent that
needs a decision parks with the question rather than picking an answer that looks plausible.

**Not a work tracker.** Jira and GitHub already do that. Once work is published, the external
item is the source of truth for its content, and the task carries the operational depth.

**No two-way content sync, and no bulk backlog mirroring.** The platform practises selective
adoption: a 400-card Jira project yields the handful of cards you are actually taking on. Sibling
and epic awareness works by pointing at the siblings in agent context, so the agent fetches them
live rather than importing staleness.

**Not an agent runtime.** Claude Code already is one. Hall9k spawns it and supervises it. Claude
Code subagents are specifically not used as workers, because they run inside a parent session,
flood its context, and serialize on it.

**No hosted SaaS, no multi-tenant cloud, no kanban UI.** Local-first is the identity, not a
stopgap. A web portal rendering the same event-stream projections is a far-future option, and
nothing in the design depends on it.

**No voice capture.** Wispr Flow covers it, and the standard capture flow is dictating into
`h9k idea add`.

See [PLAN.md §1, §14](../PLAN.md) for the non-goals as originally written, and
[AGENTS.md](../AGENTS.md) for the rules an agent has to follow because of them.
