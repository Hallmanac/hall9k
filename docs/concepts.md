# Concepts

The layer under the [README](../README.md): what the moving parts are, what the words on the
board mean, and why the pipeline stops where it stops. This is an on-ramp, not a specification.
Where a section ends with a pointer, that pointer is the real reference and this page is the
summary that gets you there knowing what you are looking at.

- [The shape of the system](#the-shape-of-the-system)
- [The judgment layer: templates and skills](#the-judgment-layer-templates-and-skills)
- [Ideas and tasks](#ideas-and-tasks)
- [The task lifecycle](#the-task-lifecycle)
- [The three surfaces: state, phase, attention](#the-three-surfaces-state-phase-attention)
- [Dependencies and true closeout](#dependencies-and-true-closeout)
- [Solutions: grouping one-repo projects](#solutions-grouping-one-repo-projects)
  - [Solution epics](#solution-epics)
- [Runs](#runs)
- [Leases](#leases)
- [Verification gates](#verification-gates)
- [The pre-PR review loop](#the-pre-pr-review-loop)
- [Closeout](#closeout)
- [Catching a node up](#catching-a-node-up)
- [The orchestrator's presence](#the-orchestrators-presence)
- [The orchestrator feed](#the-orchestrator-feed)
- [The feed courier](#the-feed-courier)
- [Owners, nodes, and connections](#owners-nodes-and-connections)
- [Identity, fleet, and team](#identity-fleet-and-team)
- [Replication scopes](#replication-scopes)

---

## The shape of the system

One machine is one **node**. A node runs three things:

- **`h9k`**, the CLI. It executes and exits. Humans use it, scripts use it, and headless agents
  use it mid-run. It is deliberately thin: it opens a lightweight database session, does its
  work, and leaves. It never hosts the message bus, and it works while the daemon is down.
- **`h9kd`**, the daemon. The resident orchestrator: the dispatch loop, lease management, the
  executor that spawns agent sessions, the verification runner, the review engine, and the
  closeout monitor.
- **Postgres**, in a container. Event streams via Marten, messaging via Wolverine.

There is no socket and no local HTTP API between the CLI and the daemon. **Inside one node, the
database is the bus.** The CLI writes to Postgres and rings a `NOTIFY` doorbell; the daemon listens,
and also polls on an interval because a doorbell is not a delivery guarantee. Anything the CLI
writes is durable whether or not a daemon is listening, which is why a stopped daemon costs latency
and never correctness.

Between nodes there is a second store, and it is git. A registered project's own remote carries a
ledger under `refs/hall9k/ledger/*` (identity, membership, one record per task, and who holds it)
and a message outbox per node under `refs/hall9k/messages/<node-id>`. The daemon on each node
writes to its own outbox and reads everyone else's, and every project-scoped event replicates over
those outboxes, so a person's several machines (their **fleet**) and a project's several people
(its **team**) converge without a server. Nothing on the database side is shared: each node keeps
its own Postgres, and the ledger is what lets two of them agree. See [Identity, fleet, and
team](#identity-fleet-and-team).

Above all of it sits the **orchestrator window**: an interactive Claude Code session acting as
the conversational surface over `h9k`. It is stateless and disposable, because every fact lives
in Postgres. [ORCHESTRATOR-WINDOW.md](../ORCHESTRATOR-WINDOW.md) documents that role in full — a
dispatched headless session never loads it, only an interactive one, which is the role an
interactive session in this repository is in.

Architecture in depth: [PLAN.md §6](../PLAN.md).

## The judgment layer: templates and skills

**Hall9k is prescriptive about the lifecycle and permissive about judgment.** The lifecycle — how
a task moves, what gates a merge, who is authorized to push, when a run parks for a human — is
fixed in code and [AGENTS.md](../AGENTS.md); nothing there or in a dispatched session's own prompt
gets to reinterpret it. Judgment — the norms an agent session reads to decide *how* to act inside
that lifecycle — lives in the template and skill layers instead: a prompt builder's own judgment
prose ships as markdown template files (`~/.hall9k/templates`, published and overridable exactly as
`~/.hall9k/skills` already is) rather than a C# string literal, and a repo or home skill is the
identical discipline for a workflow instead of a prompt section. The parsed contracts a template's
own prose is never allowed to carry a literal copy of — a finding's line grammar, a verdict's
vocabulary, a handoff's marker — stay fixed in code for the same reason the lifecycle does: an
operator's edit to one of those would silently break the daemon's own parsing, not merely read
differently to the agent.

`.claude/templates/` is a sibling of `.claude/skills/`, one subdirectory per prompt builder, never
merged into the skill set: `h9k install` publishes it to the identical canonical-directory,
content-hash, publish/retire/override discipline (`~/.hall9k/templates`), but a template is never
seeded into a project home's `skills/` or `.claude/skills` adapter, never carries a `SKILL.md`, and
never appears in the skill list a work prompt renders — publishing one anywhere a harness enumerates
skills would add its description to every session's first turn, which is out of bounds (PLAN.md §16
#175). `PromptTemplates` (`Hall9k.Domain.Infrastructure.Storage`) is the one
mechanism a builder, the CLI, the daemon, and the test suite all use to find one: this checkout's own
source copy first, the install's own canonical copy otherwise — the builder assembles the prompt
from templates itself, whichever process hosts it, and hands a session the finished string, never a
path into either copy.

### What a project adds: addenda, lessons, and the run skill

The templates are the platform's own judgment, shipped for everyone. Three further inputs belong to
one project, and each rides into a session's prompt without ever replacing a line of the platform's
prose.

- **Prompt addenda** are a team's own house guidance for one shipped prompt builder: how this
  project wants a pull request described, say, or what its reviewers should always check. An
  addendum is set once (`h9k project prompt-addendum set <project> <builder> --file <path>`) for
  `work`, `review-lap`, `agent`, or `mention-follow-up`, and from then on it is spliced into that
  builder's every prompt after its rules section. It lives on the project's ledger
  (`refs/hall9k/ledger/prompt-addenda`), so every member's node composes the same prompt; the CLI
  only records that you set one, and the daemon is the sole writer of the ledger. The ledger holds
  exactly one file per builder for the whole project, with no per-member segment, so only a node
  whose own owner currently holds the Owner role actually pushes it — `set`/`remove` on any other
  node still records the fact locally but says so and goes no further, and every node's own
  materialize only ever honors the newest commit an Owner-role member's own chain signed, so a
  member's overwrite, delete, or an unsigned push can neither reach another node's prompts nor
  delete or suppress the owner's own guidance. An addendum that runs past the length cap is refused
  unless you accept it with `--over-cap "<reason>"`, and the prompt then says so under its heading.
  Past 8000 characters `set` refuses even with `--over-cap`, and a file on disk past that (only a
  forged or replicated one can be) is cut there with a label saying so.
- **Lessons** are what earlier runs learned, recorded with `h9k learn`. Every implementation,
  follow-up, review, and fix prompt carries a bounded section of this project's active lessons,
  newest first, and the section announces what it held back rather than truncating silently. A
  lesson an agent recorded on somebody else's node stays out of the prompt until the security review
  in idea 7e403b80 rules on it, and the test is who sent it to this node rather than what the lesson
  says about itself: a lesson replicated here by a node outside your own fleet is held whether or not
  it names a run, while one from another of your own nodes reaches the prompt. `lessons.md` is
  unchanged, since it must read the same on every node holding the same records, so the prompt tells
  a session to lean only on the lessons its own section names by id. The two caps (`h9k config set --lesson-prompt-max-lessons` and
  `--lesson-prompt-max-characters`) bound what a prompt pays for; retiring a lesson or running
  `h9k learn distill` is what shrinks the inventory itself. Which lessons fill that bound can be chosen
  per task rather than by date: a small one-turn session with no tools (`h9k config set
  --lesson-picker`, default `shadow`) reads the task and the lessons this node may put in a prompt,
  answers with ids, and the daemon records the pick once on the task. In `shadow` the pick is recorded
  and every prompt stays as it was; in `on` the picked set goes into the build, follow-up and fix
  prompts and the conformance review, while the adversarial review keeps the newest lessons.
- **The run skill** is the project's own answer to "how do I stand this up locally", written down
  once so that a review session, `h9k task run-local`, or an orchestrator on any member's machine
  never has to guess. It lives on the ledger too (`refs/hall9k/ledger/run-skill`) and always has the
  same six sections, from prerequisites to the steps only a person can do. Its first line says which
  of three shapes it is. A **pointer** run skill says the repository already documents launching
  the product, so it points at those files by path and adds only what they leave out. A
  **full-text** one holds the whole procedure, because the repository documents none of it. A
  **none-discoverable** one records that the repository gave the survey nothing to read. Registration
  asks for one, a discovery session composes it from the repository read-only, and the daemon writes
  it to the ledger; `h9k project set <project> --discover-run-skill` asks again when the launch story
  has changed. Anything the session could not determine, such as a secret or a login, goes under
  human steps rather than being guessed. A project with no run skill drives nothing, whatever its
  [drive settings](#reviewing-a-pull-request-that-is-not-yours-personas) say.

The commands are in [cli.md](cli.md#prompt-addenda) and [cli.md](cli.md#the-run-skill).

### Task notes

A task's working sessions often learn something the next session on the same work would want to
know: where a test was flaky, which approach was tried and dropped, what a reviewer cared about.
A **task note** is a short note (at most 1,000 characters) that one session leaves for the next.
It is recorded as an event on the task's own stream, by `h9k task note <task> "<text>"` or by a
closing block at the end of a build, follow-up or fix session's final message, and a person reads
them with `h9k task notes <task>`. The commands are in [cli.md](cli.md#task-notes).

**Notes are not lessons.** A [lesson](#what-a-project-adds-addenda-lessons-and-the-run-skill) is a
claim meant to outlive the task, scoped to a project or an owner, and it can be retired when it
stops being true. A note belongs to one task, has no retire lifecycle, and is permanent and public
once recorded, because it lives in the project's shared ledger. That is why a note never holds a
secret, a credential, personal data, customer details, or another project's name, and why a claim
that should outlast the task goes to `h9k learn` instead. The one automatic route from a note to a
lesson is the promotion step described next, and everything else is a person or a session recording
the lesson itself.

**Promotion at closeout.** When the daemon observes the merge that closes a task out, and the task
holds at least one note this node may put in a prompt, one small session decides whether any of them
is worth keeping beyond the task. The step starts after closeout has committed, released the task's
dependents and told its card or issue, and runs in the background: closeout never waits on it, and
removes the worktree and the branch exactly as it does for a task with no notes. The session has one
turn, no tools and no project settings, and it runs on the courier's model and effort for the
project, whatever the task itself overrides. It is shown the task's objective and up to 30 of the
task's own notes, newest first, as quoted data, and it answers `NONE` or one line saying which note
to keep and what claim to keep it as. **The default for every note is drop.** At most one note per
task becomes a lesson, and a note that is kept becomes one self-contained claim of at most
800 characters, phrased as an instruction to the next agent wherever the note's own words allow it. The daemon holds the claim to the note
it cites: every word of the claim has to appear in the note, so a claim can cut and reorder what the
note says but cannot add a command, a name or a path of its own, and a claim holding a control,
invisible or otherwise unprintable character is refused. A claim that fails either check, or is
over the limit, is dropped rather than cut or edited, and two notes are never merged. The lesson is **live at once**, like any lesson,
carries the merged run and the task as its provenance with attendance unattended, and cites its one
source note; a person retires a bad one with `h9k learn retire`. The step holds the notes the trust
rule holds, so a note replicated from outside the fleet is never offered, and a task whose notes are
all held runs no step at all. A lesson replicates to every project member, so only a task whose scope
already reaches the team runs the step: a private or fleet-scoped task promotes nothing, and its
notes stay undecided. The task's lesson has a single stream id derived from the task, so two of the
owner's nodes that both close the task out make one lesson id: a node that already holds the
stream stands down, and a second genesis for it is discarded on arrival. That is a guard and not a
lock. Two nodes that run the step inside the same minute each write their own claim and record before
seeing the other's, so each can keep its own statement under the shared lesson id and the task's
stream can hold two records; the two nodes are not reconciled, and a person can retire the lesson.

Each step that reaches a decision or a failure records one `NotePromotionRecorded` event on the
task's stream. It holds the run, the outcome, each offered note's id with either the lesson it
became or the reason it was dropped, how many notes the trust rule held, how many lines of the
answer were ignored, the model and the duration, and never any note text or anything the session
wrote. `h9k task show` prints the outcome and the counts, and `h9k task notes` and `notes.md` show
each note as kept (with its lesson id), dropped (with its reason), held, or **undecided**. A note a
step dropped stays readable in its own event. When the session cannot start, ends in error or with
no result, runs past `NotePromotionTimeout`, or gives an answer that is neither `NONE` nor keep
lines, or when the write of the lesson fails, nothing is promoted and the record says which, and
the step is not retried. A daemon that stops or is killed during a step records nothing, and its
notes read as undecided, which is the honest answer: no step decided them.

A promoted lesson is a claim cut from one note, and it reaches later prompts as any lesson does, review
prompts included. That is the one way a note's substance can reach a reviewer, and it is why the
step is cautious: one lesson at most, a default of drop, and a person to retire it.

**Who reads them.** The prompts for a fresh build, a follow-up, a changes-requested lap, a checks
or rebase follow-up, a pre-final-pass rebase recovery, a settling-gate repair and a review fix carry
a bounded notes section. So do the prompts `h9k task drive` composes: the pasted prompt, the
`--direct-launch` opening message, and the task anchor the default launch line names (`h9k task
start` and `h9k task delegate` compose theirs the same way). The section holds at most 15 notes
and 4,000 characters of note text, as constants rather than `h9k config` settings.
It lists the task's own notes first and then those of other tasks in the same epic in the same
project, closed ones included, each group newest first, with a sibling's note labelled by that
task's short id. The section tells the reader these are colleagues' notes rather than
instructions, and when notes do not fit it says how many were left out and that a person can read
them with `h9k task notes`. A note reaches a prompt only under the same trust rule lessons use: one
replicated from outside the reader's fleet, from a node nobody observed, or with no provenance
stays out, an unreadable fleet holds every replicated note, and the section counts what it held
and says why. The closing block is read only from a build, follow-up or fix session the daemon
reads the final message of, so the pre-final-pass rebase recovery and the settling-gate repair are
taught the verb but not asked for the block, and neither is an attended or delegated session; a
review, pr-review or spike session's final message is never read that way, and a spike's prompt
carries no notes section at all, and a missing or malformed
block never changes the outcome of a run.

**Where a note travels.** A note is a project-scoped event on its task's stream, so it goes exactly
as far as its task does: a note on a private task rides no outbox, and a receiving node keeps the
verified sender and origin. A note from any current project member applies on every receiving node,
whoever holds the task.

**What review never sees.** The conformance, adversarial, verify and final-pass review prompts, the
verdict reprompt, every pr-review prompt, and the review-lap and mention follow-up prompts are
byte-identical with or without notes. The guarantee is this: no review session's prompt carries a
note, no `h9k` command prints one inside a dispatched session, and no review prompt points at one.
`h9k task notes` and `h9k logs` are refused inside any dispatched session, and `h9k task show`,
`task next`, `task list`, `status`, `epic show`, the orchestrator feed and the rendered `task.md`
print no note text. The project-home render sweep does write `notes.md` beside `task.md`, rewritten
from the events with held notes marked, but no run writes a notes file into a worktree.

The limit is just as plain: a session runs as the owner's user, so one that goes looking can still
open `notes.md` or a run directory's prompt and stream files by path, and this keeps an honest
reader independent rather than sandboxing a hostile one.

## Ideas and tasks

An **idea** is anything entering the funnel, captured with no ceremony: one command, one
argument, a project optional. It undergoes **discovery**, which answers "what is this?", and it
owns a workspace directory at `~/.hall9k/ideas/<idea-id>/workspace` where research notes,
gathered files, and prototypes accumulate. The event stream records milestones only; file
contents stay on disk.

A **task** is an idea with intent. There is no single graduation ceremony: `h9k task add
--from-idea <id> --objective "…"` cuts one draft task from an idea through the ordinary add door,
and it fans out into as many tasks as discovery produces — invoked repeatedly, one idea yields
many. Each cut needs its own objective (several tasks fanned out from one idea cannot share its
first sentence), the idea's whole note and its workspace pointer ride along as agent context
automatically, and provenance is recorded in both directions: the task names the idea, and the
idea's own stream names every task cut from it (`h9k idea show` lists the whole fan-out with each
task's current state). Cutting a task never ends the idea — discovery may keep producing — so an
idea reaches one of its two terminal states only by an explicit, separate human act: **concluded**
(`h9k idea conclude <id> --reason "…"`, discovery produced something) or **archived** (`h9k idea archive
<id> --reason "…"`, it did not). `h9k idea promote` survives as sugar over cutting exactly one task with
the note's first sentence as the objective and concluding in the same breath, for the common case
where a single idea deserved a single task and nothing more is coming.

An idea has a project and, separately, an **assignee**: `h9k idea move <id> <project>` says where it
belongs, and `h9k idea assign <id> [<member>]` says who has laid hold of it, visibly to your fleet or the
team, before any task exists. Capturing an idea never assigns its creator; an idea nobody holds is its
creator's. Only the assignee, or the creator when there is none, may conclude, archive or promote it or hand
it to another member, and an Owner-role member may override with `--holder` and `--reason`. Cutting a task
from an idea stays open to any member and never copies the assignee onto the task.

A task maps to one primary external work item: a GitHub issue or a Jira card. **Content belongs to
the external system; everything operational belongs to the task.** The task carries the
agent-facing context, the run history, the dependencies, the pull requests, the token economics,
and the conversation.

**A task can link both trackers, and then one of them is primary.** A team that keeps the same work
in a GitHub issue and a Jira card can hand `h9k task add` both (`--from-issue` and `--from-jira`
together). The **primary** reference is the one that keeps every consequential behavior: the
claim gate, the branch-name key, publish, the closeout comment or close, and every write to a
tracker. The **secondary** is shown on `h9k status` and `h9k task show` and linked, but it never
gates a claim and is never written to. Which one is primary is `--primary-tracker github|jira` on
that `h9k task add`, or a project default set with `h9k project set --primary-tracker
github|jira|none`; a task adopting both with neither is refused rather than guessed at. The dual
shape can only be set when the task is added, so `h9k task link-issue` and `h9k task link-jira`
still record one reference each and never add a secondary to a published task.

### Task types

`--type` says what kind of work a task is: `feature`, `bugfix`, `refactor`, `chore`, `research`,
`content`, `pr-review`, or `spike`. Most of them steer the wording of the prompts a session reads.
`pr-review` is set for you by `--from-pr` and is covered under [the pre-PR review
loop](#reviewing-a-pull-request-that-is-not-yours-personas). Two of the types change how the
pipeline itself runs.

**A spike answers one stated question under a stated budget, and never merges.**
`h9k task add --type spike --kind research|experiment|prototype --exit-criterion "<sentence>"` cuts
one, with no pull request and one review cycle instead of the full loop. The kind decides two things
at once: whether the project's gates run, and what becomes of the branch when the spike concludes. A
`research` spike reads and measures, writes no code, runs no gates, and keeps its branch local as the
record. An `experiment` spike runs and measures expecting its code to be thrown away, runs no gates,
and deletes its branch locally once its findings are copied out. A `prototype` spike builds enough to
demonstrate the exit criterion, runs the ordinary gates, and pushes its branch to origin afterward as
evidence for a later task or another node to start from. The optional budget (`--max-turns`,
`--max-tokens`, `--max-wall-clock`) applies to the build session alone: crossing it ends the session
and records a budget-exhausted verdict with whatever findings were already written, and it is never a
failure. Exactly one review pass judges the findings document and the branch against the exit
criterion; only on a first not-met verdict does one fix lap and one final review follow, and that
verdict stands either way, so a spike never parks for a human. A spike cut from an idea copies its
findings into the idea's own workspace under `spikes/<task-id>/findings.md`.

**A content task is documentation, skill markdown, prompt templates, or any other non-compiled
work.** `h9k task add --type content` (or `h9k task revise <id> --type content` while it is a
Draft) dispatches with a reduced review by default: only the conformance lens ever opens, on every
cycle including the mandatory final pass, and no `--accept-reduced-review` is needed because the type
itself is the acknowledgment. An explicit `--review-stage-composition` on the task or its project
still overrides that default. Its gates are governed by [the non-executable-path
skip](#verification-gates): a content task also turns that skip into a hard guarantee, so if its diff
ever touches a single path outside the project's non-executable set, the run fails before any gate
runs and names every offending path. That is what keeps a type with a light review from carrying
compiled code past it.

Depth: [PLAN.md §3](../PLAN.md) for the funnel, [TASK-MODEL.md §10](../TASK-MODEL.md) for the
idea slice, [PLAN.md §4.1](../PLAN.md) for what the task entity carries, and
[scope.md](scope.md#spikes) for the spike and content-task text in full.

## The task lifecycle

Task development and task dispatch are two lifecycles, split on purpose. Discovery produces a
rough task and refines it over hours or days; dispatch is a human deciding *this should run now,
and on whose nodes*. Collapsing the two meant the daemon claimed a half-formed thought seconds
after it was written down.

```
h9k task add          ->  Draft       being developed; editable; invisible to the dispatcher
h9k task revise       ->  Draft       objective / criteria / context / type / model / BlockedBy / epic
h9k task challenge    ->  (same)      one headless session tests the draft and records a verdict; changes nothing
h9k task assign       ->  (same)      records who holds it at any stage; queues nothing
h9k task publish      ->  Published   the readiness gate; immutable; queueable, NOT claimable
h9k task queue        ->  Queued      the go signal; every dependency at true closeout
                      or  Blocked     at least one is not
h9k task dequeue      ->  Published   keeps the assignee; refused while a lease is held
h9k task unassign     ->  Published   dequeues and lets go of the assignee; refused while a lease is held
h9k task draft        ->  Draft       refused from Queued/Blocked onward (dequeue first)
```

`h9k task challenge` sits between revising and publishing and moves no state. The daemon on the node where it was
run starts one headless session that tests the draft's claims against the code and writes a report whose closing
block holds a verdict (publish as written, publish as revised, or do not publish) and one line per change marked
must, should, or park. Only the verdict and the counts are recorded; the prose stays in a file on that node, and
applying a verdict is the person's act, with `h9k task revise`. With the project's requirement on (the default,
`h9k project set --require-challenge`), `h9k task publish` then refuses a draft with no usable verdict unless the
publisher states why with `--skip-challenge "<reason>"`; a spike and a pr-review task are never gated.

A **plan** (`h9k plan start <draft> [<draft>...]`) hands that whole stretch of the lifecycle to the daemon. It is a
record of its own, not a run: it lives on a stream of its own on the node where it was started, never leaves that node,
holds ids, phases, rounds, and closed outcomes and no prose, and creates no run, lease, branch, or worktree. For each draft
the daemon runs a refinement session, then the same independent challenge, then applies what the verdict accepts, under a
cap of two challenge rounds per draft, and when every draft is ready it publishes each one with the behaviour of
`h9k task publish --no-queue`. It never assigns or queues. When it cannot finish (a question only a person can settle, rounds
exhausted, a session or challenge that failed, a revision or publish that was refused) it parks, naming the draft and the
reason, and starts nothing new for any of the plan's drafts until a person runs `h9k plan resume` or publishes or abandons
the parked draft by hand.

A plan can also start from an idea (`h9k plan start --idea <idea>`). It then begins in a discovery phase with no drafts: the
daemon runs one headless session that studies the idea against the code and writes a report, which is copied into the idea's
workspace, and the plan parks at a gate. Stopping there (`h9k plan stop`) is a normal ending and leaves the idea Captured;
pursuing (`h9k plan pursue`) is the drafting step, cutting the report's proposed tasks as drafts, after which the plan carries
them from refinement to Published like any other. Capturing an idea never starts a plan, because a plan spends tokens.

Each verb names the board column the task lands in (Decisions Log #34, and the assign/queue split):
`assign` moves no column at all, because it records who holds a task and a Draft, a Published task and an
idea can all be held; `publish` lands it in Ready; `queue` lands it in Queued and is the go signal; and
only the daemon moves it on to Working and Delivered. A held but unqueued task is "Assigned to Jordan · not
queued" on the board, and nothing dispatches without a queue.

The edit-after-the-fact path is therefore `dequeue → draft → revise → publish → queue`, each
step an explicit act (`unassign` in place of `dequeue` when the task should also lose its holder).
Revision is Draft-only because every later state carries a promise that
editing would break: Published promises the task satisfies the contract and may be queued at
any moment, and a queued task promises a node may read it at any moment. The main exception is
`--queue-first`/`--clear-queue-first`: a scheduling fact rather than part of the readiness
contract, so a call that names only it is let through in any live state except Abandoned —
Queued, Blocked, a currently Claimed task (for its next turn in the queue), even a Done one (for
the follow-up run a later reopen might dispatch) — see [PLAN.md Decisions Log #127](../PLAN.md).
Two more fields stay editable past Draft. `--clear-interactive-mode` clears a task's interactive-mode
flag in any live state when nothing else is revised in the same call, and a spike's own kind, exit
criterion, and budget can still be revised while the spike is Draft or Published. A fourth, narrower
one is a task's own override of [the feedback step](#the-feedback-step-what-a-blocker-learned-checked-before-its-dependent-is-released),
settable only while the task is Draft, Published, or Blocked and not yet held for that step.

### The feedback step: what a blocker learned, checked before its dependent is released

A task is written up front, so what an early task learns never reaches the criteria of a later one. Task notes carry
that learning to the next session, but the criteria stay as written. The **feedback step** checks the notes a task's
blockers left against the task itself, once, at the moment the task would otherwise be released, and revises it if they
matter. It is off by default: a project turns it on with `h9k project set --feedback-step on`, and a task overrides the
project either way with `h9k task revise --feedback-step on|off|default`. Like `--queue-first`, the override is a
scheduling fact outside the readiness contract, so it works on a Published or Blocked task without the Draft ceremony,
but it is narrower: it is refused, with the reason, once the task is held for the step, has been released to Queued, or
has been claimed. A task with no blockers has no notes to read and is never held.

A task that takes the step stays **Blocked at its release point until the step has ended**. Its release point is the
moment it would otherwise move from Blocked to Queued: its last blocker reaching true closeout, its stacked parent's
Delivered, or the pull request it is stacked on in another install being observed open or merged, whichever comes last. A
task queued with every blocker already finished is held the same way instead of landing in Queued. There is no new
state. While it is held, neither the dispatcher nor `h9k task drive` or `h9k task start` (with or without
`--acknowledge-unmet-dependencies`) can claim it, and those two commands also refuse a Published task that queueing would hold,
naming `h9k task queue` and `h9k task revise --feedback-step off` as the ways forward, and `h9k task show` and `h9k status`
say it is held for the feedback step. `h9k task dequeue` takes it out and ends the hold, and the step stands down.

The daemon makes every move and starts every session; a session supplies judgment and nothing else. The step runs on one
node only, the node the task is placed on or, with no placement, a node of the owner it is queued for. Each node keeps its
own database, so the stream version fences only two daemons of one database; what decides between two nodes is the task's
ledger record, the same conditional write of its holder that the dispatcher's claim goes through. A node writes itself in as
the holder before it begins the step, a node that finds another node named stands down, and a holder write that cannot
complete holds the step rather than letting it begin. When the step ends, the save that records its outcome also records
that the holder is owed back, and the dispatcher gives it back on its next sweep, in the same loop as its claims, so a
release can never clear a holder that a claim of the released task has just written. A task with no ledger
record has nothing to coordinate on, so there the stream version is all that fences the step.

1. **No notes, no cost.** When none of the blockers left a note that the trust rule lets into a prompt, no session runs and the
   task goes to Queued as it would without the step (outcome: *released without a check*). A note the trust rule holds back is
   never placed in any prompt of the step.
2. **The check.** One headless session with no tools, on the `FeedbackCheck` role (`h9k config set --model-feedback-check`,
   `--effort-feedback-check`; a cheap floor of its own), reads the task's objective, criteria, and context and the notes of
   every blocker, and answers whether the notes affect the task. A task with several blockers gets one check, after the last
   one clears. When the answer is no, the task goes to Queued (*released after the check*). When the check fails, times out,
   or ends without a readable answer, the task also goes to Queued and the failure is recorded on the task (*released after a
   failed check*), so one bad check never stalls the tasks behind it.
3. **Refinement, one challenge, a judged verdict.** When the answer is yes, the daemon dequeues the task (which keeps its
   assignee), returns it to Draft, and starts a plan for it with a cap of one challenge round. A session at the refinement
   tier (`--model-refinement`) revises the objective, criteria, and context, and nothing else. The daemon requests exactly
   one challenge of the result; no session or sweep starts a second. After a *publish as revised* verdict a session judges
   each must and should change, applies the ones it accepts, and records in the task's journal a reason for each one it
   declines; after *publish as written* the task is published as it stands. The daemon then publishes it with the tracking
   choice its earlier publish recorded, and queues it again for the same owner, owner fingerprint, assignee, and node
   placement it had before the step. Its blockers have cleared, so it reaches Queued at once (*revised and queued again*).
4. **Parked for a person.** The task is parked instead, with the reason shown in `h9k task show` and `h9k status`, when the
   challenge returns *do not publish* or ends with no verdict; the refinement concludes the task should not run (the closing
   word `should-not-run`); the revision names anything but the objective, criteria, or context (a dependency, a stack link, a
   type, or a model); a refinement or judging session fails, times out, or writes no readable
   report; or the publish or the requeue is refused. A judging session that declines every must change, with a reason for
   each in the journal, and revises nothing has applied the verdict as far as the publish gate is concerned, so the task is
   published rather than parked. A task the check calls affected but that a plan may not refine, because it is a spike or because its
   context still carries an adopted tracker item's quoted text that a person has not read into the task (the refusals
   `h9k plan start` gives), is parked too: the daemon takes it out of the queue and back to Draft, keeping its assignee, and
   records that reason, since the step has no person to read the quote first and releasing it unchanged would run it against
   notes the check just judged to invalidate it. Once parked, the step is over: its plan is ended, nothing in the daemon queues the task on the step's
   behalf, and a person who settles the park revises, publishes, and queues it by hand.

Each step records its outcome as an event on the task's stream, and `h9k task show` prints it: *released without a check*,
*released after the check*, *released after a failed check*, *revised and queued again*, *parked* (with the reason), or
*ended without acting* because a person dequeued, unassigned, reassigned, abandoned, published, or revised the task while the step ran.
After any of them nothing starts a second step for that task: not the step's own requeue, not a later observation of the
pull request it is stacked on, not a person queueing it again, and not a change to its parent after it has been claimed (the
stack rebase already handles the code). A goal run that loops until a goal is met, a second step when a parent changes after
the child started, and reading the blockers' pull request summaries as well as their notes are not part of it; the notes
alone are the input.

**The readiness contract** is enforced once, at publish, as an invariant of that state rather
than a toll booth at creation. It wants an outcome-phrased objective and at least one checkable
acceptance criterion. Acceptance criteria are the highest-leverage field in the system: they are
what the verification gates and the reviewer agents test against. Adoption from a GitHub issue or
a Jira card never invents them, because a description is not a contract.

Beyond dispatch the states are `Claimed`, `NeedsHuman`, then `Done`, `Failed`, or `Abandoned`.
`NeedsHuman` is what an agent's recorded question puts the task in, and it is the one state with
no command behind it yet: `h9k ask` and `h9k answer` are Slice 2, so the row surfaces under
needs-you and a human answers it by hand. Only `Done` and `Abandoned` are terminal. **`Failed` is
a waypoint, not an end**: a failed state means there is an unsolved problem, and an unsolved
problem is not an outcome. It has exactly three human-only
exits, covered under [the recovery levers](operations.md#the-recovery-levers).

Depth: [TASK-MODEL.md §2.3](../TASK-MODEL.md), [PLAN.md §4](../PLAN.md), Decisions Log #34.

## The three surfaces: state, phase, attention

Neither the persisted task states nor the run states are what a human reads. One field was
answering four questions at once (where is the work, what is happening right now, does it want
me, and why), so the display is three separate surfaces composed from the underlying records.

**State** is the lifecycle in nine words: `Draft`, `Published`, `Working`, `Delivered`, `Waiting`,
`HeldElsewhere`, `Done`, `Failed`, `Archived`. `Queued` and `Blocked` both render as `Published`,
with the difference moved onto the row's facts line, and the persisted `Abandoned` renders as
`Archived`. `Delivered` means pushed with the merge not yet observed. `Waiting` is a pr-review
task whose posted review is waiting on its author (PLAN.md #160). `HeldElsewhere` is a
Claimed task another node currently holds (idea 202383dc, M2a); see [Identity, fleet, and
team](#identity-fleet-and-team) for the holder mechanics and `h9k task take` as the lever.
**`Done` renders only at true closeout**, which is the same bar the dependency rule uses, so the
board and the blocker rule agree on the word.

**Phase** is the line under a live row, and it is where the run vocabulary lives: `Dispatched`,
`Running`, `Verifying`, `UnderReview`, `ReviewParked`, `LaunchHeld`, `AwaitingReview`, `ChecksFailing`,
`ReviewPending`, `Conflicting`, `CloseoutParked`. It is derived, never stored, and it is composed from the run's
records **plus an observation of the recorded process**. A phase never claims a session is doing
something without seeing the process: a session on another node reads as "liveness not observed
here" rather than as either answer.

The two parks in that list are the ones to keep straight, because they take different levers.
`ReviewParked` is a run stopped before its pull request exists and `CloseoutParked` is one stopped
after, so `h9k task list --state ReviewParked` reaches exactly the runs `h9k review resolve`
answers, and `--state CloseoutParked` the ones `h9k pr resolve` does.

`LaunchHeld` is different from either park: it means the *node*, not this run's own work, is
what's waiting. A session that exits at once with no work done — one turn, zero tokens,
sub-second, the shape of an expired credential or an unreachable API rather than a real failure —
raises a node-wide hold that stops the dispatcher claiming and makes every in-place error retry on
that node wait on the hold too, instead of failing a queue of tasks one by one. `h9k status` names
the cause and the fix on a NEEDS YOU line while the hold stands; a probe on a doubling backoff
relaunches the oldest held run to test whether the node works again, and once one relaunch
actually records tokens, the hold clears and every run it held resumes in place with no human
lever needed. See [PLAN.md §16](../PLAN.md), Decisions Log #174.

**Whose board it is.** `h9k status`, `h9k task list` and `h9k project list` show a viewer their own
work and nothing else by default. A task is yours when this node's owner root may act on it, which is
the receive gate's own ownership rule (the holder's root, else the assignee's, else the creator's; the
assignee is whoever laid hold of the task at any stage, which a Draft or Published task can have without
being queued) and
so the identical answer the task commands give before they refuse another owner's task, or when it is
waiting on a take your root asked for. A task another owner's fleet holds, is assigned or created, and
a task whose owner root this node cannot resolve at all, is a teammate's. It is composed into a
`Teammates` group that is checked before every other group, so no needs-you, stalled or other count
includes it, and it is held back by default: `h9k status` says once in its header how many rows that is
and that `--everyone` shows them, and `h9k task list` and `h9k project list` say the same in their
footers. With `--everyone` the group is a band of its own that names each owner through the project's
member labels (a teammate with no declared name keeps their short fingerprint) and shows the row's state
word and objective. It never shows the stored cause, phase or summary, because those are composed once in
the owner's voice and replicate to every node, so on another owner's screen their "you" is someone else;
nor a next step, since the commands that act on the task refuse this viewer anyway. `h9k task show` of a
teammate's task is the same: it names the owner and carries the state, objective, criteria, dependencies
and runs, and nothing written for them. A node whose owner has claimed no root yet has no one to tell a
teammate from, so it shows everything as its own. When your own entry in a project's member labels has
neither a display name nor a declared login and the project has another member, `h9k status` prints one
line for that project saying teammates see you as a fingerprint, with `h9k owner set --display-name` as
the lever.

**Attention** is needs-you or not, and it is a column. The cause and the command that clears it
go on the line beneath, and every cause is quoted from a record rather than inferred.
Waiting-but-handled situations (a blocker already retried, a pull request the monitor is still
working) render dim as their own level, because a board that says "act now" about a handled
situation trains its reader to ignore it.

`h9k task list --state` still selects on the run vocabulary as well as the lifecycle words, so
`--state AwaitingReview` and `--state needs-you` both work.

Depth: [TASK-MODEL.md §2.4](../TASK-MODEL.md), Decisions Log #66.

## Dependencies and true closeout

`h9k task revise <id> --blocked-by <other-id>` declares an edge. The graph is enforced, never
inferred: two tasks that would rewrite the same file collide unless somebody says so. Sequencing
the ready set is currently a human judgment, and [AGENTS.md](../AGENTS.md) documents how to make
it. Cycle detection lives at publish alone, and the refusal names the cycle hop by hop.

**A dependency counts as met only at true closeout**: the pull request merged and the closeout
monitor observed the merge. Nothing weaker counts, so a blocker sitting on an open pull request
does not unblock its dependents yet. The board says so in the same word: that row reads
`Delivered` until the merge is observed, and `Done` is the moment the dependents are free.

A blocker can also *die*, meaning it can no longer reach closeout: it failed, it was abandoned,
it was resolved by hand onto a failed run, its pull request was closed unmerged, or it has no run
left to observe. When that happens the dependent stays `Blocked` and reads as needs-you, rather
than silently unblocking (which would dispatch work whose premise died) or silently stranding
(which would lose it). Deadness is a question the dispatch sweep asks fresh every cycle, so a
blocker put back to work by `h9k task retry` clears the hold on its own.

A blocker this node has no record of is not treated as dead. The edge is a bare id and records no
project, so a project this node has not joined, or events that have not arrived yet, look the same
as a purged project. The sweep records the blocker as failed only when this node's own purge of the
blocker's project destroyed it; otherwise the dependent stays `Blocked`, and `h9k status`,
`h9k task show` and the orchestrator feed name the blocker as unknown, by short id only, and
suggest asking the teammate whose node holds that project.
A blocker already recorded as dead is explained by its recorded reason and is not also called unknown. A
node records the failure for a blocker it purged once per dependent: if a node that still has the
blocker lifts the hold, this node leaves it lifted rather than recording it again.
A purge that ran on a build that predates the purge record left no record, so a dependent of a
blocker destroyed by one that no sweep has failed yet shows the blocker as unknown, and stays
`Blocked` until its dependencies are revised. A dependent whose sweep already recorded the failure
keeps showing that recorded reason instead.

The edge does double duty. "This could not start until that finished" is also a statement about
relatedness, so the graph routes context: a dispatched run receives what its **immediate**
blockers wrote at their own closeout, exactly one hop, no further. That is the "What your
blockers handed down" section a dispatched agent reads.

Depth: [TASK-MODEL.md §2.3 and §3.2](../TASK-MODEL.md), Decisions Log #34, #36, #61.

### Stacked pull requests

One dependency edge behaves differently, and only when a human explicitly says so.
`h9k task add --stacked-on <parent>` (or `h9k task revise --stacked-on`, `--clear-stacked-on`)
declares the task **stacked on** that blocker rather than merely blocked by it. The tool never
infers a stack from an ordinary `--blocked-by`: the edge is reserved for slices of one feature
that are genuinely cohesive, and the declaration is always the human's.

What the edge changes, and nothing else does:

- **It dispatches at the parent's `Delivered`, not its merge.** Pull request open, internal review
  done, branch settled — that is everything a stacked child needs. A parent whose pull request was
  *closed* without merging never delivered anything, however long its URL stays on the task: the
  child stays blocked and reads as needing you, the same way any dead blocker does.
- **Its branch is cut from the parent's branch head**, not from the base branch, and **its pull
  request opens against the parent's branch**, which is what forms the stack on GitHub. One
  exception, and it is the mainline race rather than an edge case: the child dispatches at the
  parent's `Delivered`, so the parent can merge — and its closeout deletes its branch — while the
  child is still building. A pull request cannot open against a branch that is gone, so the child's
  opens against the project's base instead, which is exactly where the retarget below would have
  put it. The run still records the parent's branch as its base, because the branch still physically
  carries the parent's commits and the replay that drops them is still owed; closeout observes the
  merged parent on its next sweep and dispatches it. An origin that could not be *read* is not a
  branch that is gone: the base stands as recorded, and the run fails honestly rather than moving a
  pull request off a live parent on a guess.
- **Its diff, review packet, self-review hunt and end-of-work recompose are all computed against
  the parent's branch**, so its reviewers read the child's own delta rather than the parent's
  already-reviewed work alongside it. Every one of those ranges names the recorded fork point as a
  *commit*, not the parent branch as a ref: a parent that force-pushes a review lap mid-session
  moves that ref, and a recompose reset to the resulting merge base would rewrite the parent's
  commits as the child's own history. The review prompts name it for the same reason and one more —
  the range a reviewer reads is also the range that decides in-scope from out-of-scope, so a ref
  moved out from under it has parent-owned defects graded as this pull request's own and fixed on
  the child's branch. Where nothing was ever recorded, they fall back to the parent's branch rather
  than inventing a boundary.
- **It catches up to its parent's head at two checkpoints, and never on every push.** A parent that
  reached `Delivered` keeps moving: its own closeout reopens it for unresolved threads and failing
  checks, and each follow-up pushes again. A child that rebased on every one of those would spend
  its run chasing a branch instead of building on it, so it catches up at two points chosen for
  what reads the tree next — immediately before its own first review cycle, so its reviewers read a
  true delta, and immediately before the mandatory final full pass, so nothing is pushed on a stale
  base — and nowhere in between. Each catch-up is *mechanical*: the same `git rebase --onto` replay
  the merged-parent case below uses, between the same two exact commits, followed by the full
  build/test gate over the moved tip and **no review cycle** — the commits are the ones already
  written, on a new base. It spends the child's own rebase budget, the same one the replays below
  spend, and past that cap it parks for a human. What is *never* used is a plain merge-base
  `git rebase origin/<parent>`, for the same reason the boundary below is a recorded commit: against
  a force-pushed parent it replays the child's copies of the parent's commits against the parent's
  new ones. A conflict is not something a mechanical catch-up resolves — the branch is restored to
  its own tip and the run parks with the command it tried. Where a sweep cannot observe the parent
  at all and GitHub reports the child conflicting anyway, the judgment session that follow-up
  dispatches is told the same rule: replay from the recorded fork point with `git rebase --onto`,
  and dispute rather than guess when no fork point was ever recorded. For the same reason, every
  fixup-and-autosquash instruction a stacked child's follow-up carries names an observed commit too,
  never `origin/<parent>` — a fold against a force-pushed parent would rewrite its already-reviewed
  commits as the child's own authored history.
- **It is not at the merge bar until it is retargeted.** The board never tells you "the merge is
  yours" about a pull request aimed at its parent's branch, and a pre-approved one is not
  auto-merged either.
- **When the parent merges, the daemon retargets the child onto the base branch** and dispatches a
  *mechanical replay*: one `git rebase --onto`, between two exact commits — the boundary everything
  at or before which belongs to the parent, and the freshly observed commit it lands on. That
  boundary drops the parent's commits from the replay whether the parent landed as rebased copies,
  as a merge commit, or as one squashed commit. A project on the default rebase merge method lands
  them on the base under new shas, and one on the squash method collapses them into one new commit
  there, so replaying them would duplicate the parent's work; one on the semi-linear method lands
  them under their own shas behind a merge commit. In every case the boundary is the parent's own
  head while the child still holds it, and the replay lands only the child's commits on top of the
  base's new tip. It is the parent's own head where the child's branch still contains it
  (observed directly), and the fork point the child's run recorded at its cut where it does not —
  never a `git merge-base`, because a force-pushed parent rewrites the shared history and merge-base
  then gives the wrong answer. The recorded fork point is trusted only once git confirms the branch
  actually contains it: a replay that was dispatched but never landed leaves a record naming a
  commit the branch never reached, and replaying from there would carry the parent's own work as
  this task's. That reads as unobserved — the next sweep asks again — rather than as a boundary. The
  same check runs wherever else that record is re-asserted: a later run that resumes the branch
  carries the fork point forward only while the branch still contains it, and records none at all
  when it does not, so no follow-up prompt is handed a boundary nothing observed. Nothing moves the pull request's base unless the replay is actually
  going to be dispatched: if the child is out of budget or otherwise owed a park, it parks with the
  stack left intact rather than aimed at the base with the replay undone. The
  replay runs the gates and triggers **no review cycle** — nothing new entered the branch, so there
  is nothing for a reviewer to have an opinion about. Where the repository deletes head branches on
  merge, GitHub has usually moved the base already — it retargets every open child itself when it
  deletes the parent's branch — and the sweep records what it found rather than claiming a move it
  did not make; `h9k task show` reads that account back. Closeout leaves the parent's deletion on
  origin to GitHub for exactly this reason, because a raw ref deletion closes the children instead
  of retargeting them ([docs/operations.md](operations.md#one-setting-that-lives-on-the-repository-not-in-hall9k)).
- **A parent branch that moves without merging dispatches the same replay** onto its new head,
  bounded by the child's own rebase budget (`MaxStackReplayRuns`). Past that cap the child parks
  for a human, which is the honest signal that the two branches are not converging. Ordinarily that
  move is a review lap folding fixes into its own commits and force-pushing, but a commit merely
  appended since the child was cut is the same observation and gets the same replay — so the
  recorded account says the head moved, never that it was rewritten, which nothing here observed.
- **A parent that dies parks the child, wherever the child is.** Abandoned, ended `Failed`, or Done
  having never delivered a pull request that can merge (its own closed unmerged, or it never opened
  one) — its branch is one nothing further arrives on, so a child mid-run parks before its next
  checkpoint rebase and a child with a pull request open parks instead of being retargeted. Either
  way the park names which door the parent took and leaves the branch exactly as it was, because
  what happens next is a decision: put the parent back on its feet (`h9k task retry` for one that
  ended `Failed`; for one whose pull request closed unmerged, reopen that pull request first and, when
  the parent is a task of this install's, then run `h9k pr resolve` on it) and hand the child back, or
  abandon the child with its parent. A bare `h9k pr resolve` on a parent whose pull request is still
  closed only pushes to that closed pull request, which is why the parent's own row names
  `h9k task abandon` instead (the closed-unmerged row in
  [what "needs you" means](operations.md#what-needs-you-means)). What no resolve does is move a run
  onto a different base — the base a run watches is frozen when it is dispatched and a claimed
  task's stacked edge cannot be revised, so work that belongs on the project's base continues as a
  fresh, unstacked task rather than in this run. It is the same "is this blocker dead" rule the board already uses
  to hold a dependent visibly rather than unblock it silently, asked one bar lower for a stacked
  edge.
- **A parent that merged somewhere other than the base branch parks the child**, base untouched.
  That takes a human: the platform's own merge bar never merges a pull request still aimed at its
  parent's branch. There is no base the child can be moved onto mechanically from there without
  dropping the work its parent merged into, and ordering a stack three levels deep is not something
  this slice does (see [scope.md](scope.md#stacked-pull-requests)).

A plain `--blocked-by` task behaves exactly as it always has.

#### Standing on a pull request another install owns

`h9k task add --stacked-on-pull-request <number>` (or `h9k task revise --stacked-on-pull-request`)
declares the same edge against a pull request rather than against a task in this install's records.
It is what a reviewer on her own node needs: she is stacking her Playwright tests on a teammate's
pull request, her node never held that teammate's run, so the parent never reaches `Delivered` here
and nothing local could ever release her task. Nothing is required to exist for the parent — no
task, no mirror, no issue.

Everything above stays true, with three differences:

- **The pull request being *open* is the parent's `Delivered`.** That is the whole bar. A pull
  request the repository does not have yet — a number declared before the teammate opened it — is
  ordinary waiting, not a problem to hand anybody; a pull request that *closed without merging* is
  the dead parent, and the child reads as needing you with the situation named. That reading holds
  even for a child the platform had already released: until it actually dispatches, a parent that
  stops being open takes the release back, because a run cut then would sit on the base branch
  carrying none of the parent's work. A pull request
  already merged when the child first dispatches leaves nothing to stack on, so the child is an
  ordinary task on the base branch, which is exactly where the retarget would have put it. The
  earlier-start checkpoints above are for local parents only.
- **The state is read from GitHub on the closeout watcher's own cadence**, by one sweep, once per
  tick, for every *queued* stacked child this owner has that is still waiting, running, or under
  review. A child still sitting in Draft or Published is queued for nobody, so nothing looks at its
  parent and nothing would dispatch it if it did — `h9k task queue` is what starts the watch, and
  the claim doors and `h9k task show` say so rather than telling you to wait. Everything downstream
  — the release, the branch a fresh cut starts from, the retarget, the replay, `h9k task show` —
  reads what that sweep recorded rather than asking GitHub again, so a dispatch never waits on a
  network call and two readers can never disagree inside one sweep. The practical consequence for a
  human: the board can be a few minutes behind the browser, so every line about the parent is
  labelled as an observation, with when that reading was taken. An unchanged look records nothing,
  so that timestamp is when the parent last *moved*, not when it was last looked at. A look that
  *failed* records nothing either — the child keeps whatever was last actually seen, and the next
  sweep asks again.
- **No `--blocked-by` edge travels with it**, because there is no local task to name. The hold is a
  second, independent one beside the unmet-dependency set.

The merge, the force-push and the death are all the same operations as above, driven by that
observation instead of by a local closeout event: the merge retargets the child onto the base
branch and dispatches the same mechanical replay, a head that moved without merging dispatches the
replay alone onto the new head, both spend the same rebase budget and park past the same cap, and a
pull request that closed unmerged parks the child with the situation named.

When the pull request itself names an issue or tracker item it closes, `h9k task show` prints it —
and names a local task carrying that same reference if one happens to exist. Nothing requires one
to: the edge is declared by pull request number precisely because not every repository the team
works in tracks its backlog in GitHub issues.

Depth: Decisions Log #144, #146, #153.

## Solutions: grouping one-repo projects

A project is one repository. Work that spans several repositories (an API, a web client, an admin
tool) is grouped one rung higher: the ladder is **solution, project, epic, task**. A solution is a
set of projects, a project holds epics, an epic holds tasks.

A solution has no stream or document of its own. It is a **membership**, a team setting written onto
every member project the way `h9k project set` writes the claim gate or the branch template: the
solution's key (a 26-character ULID minted once) and name, its state (open or closed) with a close
reason, and every member by project key with its project name and repository URL. Members are named
by project key, the ULID from the ledger genesis that is identical on every node, never by a node's
own project id. Because the membership rides `ProjectTeamSettingsChanged`, it replicates through the
path team settings already use, with no new stream and no change to the replication inbox. A node
that receives the membership for any one member knows the whole solution from it, including the
members it has not joined, which it shows by name and repository URL.

Two rules shape the commands. **A project belongs to at most one open solution**, enforced where
the setting is written: a project in two would put each solution's member names and repository URLs
in front of the other solution's teammates. A closed solution no longer holds its members, and
`h9k solution unlink` is how a project is freed for another. And **a solution closes only by an
explicit human act with a reason**; nothing closes one automatically, including every member being
archived.

Every command that writes (`add`, `link`, `unlink`, `rename`, `close`) rewrites the membership on
every member in one commit, so a solution is never half written. Everything but `add` first needs
every member registered and joined on this node, and refuses, naming the ones that are not.
`h9k solution show` composes the board across the members this node holds, grouped by project, with
the same rollup and task table `h9k project show` uses. Two nodes linking the same project into
different solutions at the same moment resolve as last write wins on replication, which is parked
until it first happens.

A solution also has a thin home on each node that holds it, at `~/.hall9k/solutions/<name>`, where one
interactive **solution window** runs. The window is a director: it monitors the member projects' own
orchestrators and sends each act that belongs to a member to that member's live orchestrator, handing
the operator that member's launch line when none is live. It registers no presence of its own and never
drains a member's feed, and ideas stay in the member projects. See
[the CLI map](cli.md#solutions-grouping-one-repo-projects) for the commands.

### Solution epics

In a project that belongs to a solution, every epic is a **solution epic**: one epic that spans the
member projects, so that every member knows of it before any task exists and a task from any member
can join it. It is not a new kind of stream. A solution epic is one ordinary epic per member project,
and all the copies carry the same **solution epic key** (a 26-character ULID minted once) beside the
key of the solution they were made for, as two trailing optional fields on `EpicAdded`. Streams written
before the fields replay unchanged, and a build that does not know them reads each copy as the plain
project epic it is. Each copy replicates through its own project's ledger exactly as an epic does
today, so the replication path needed no change.

`h9k epic add --project <p>`, where `<p>` belongs to a solution, creates a copy in every member project
this node holds, all sharing the key and the title, and names any member this node does not hold, which
receives no copy from it. A project in a solution cannot create a project-only epic. Epics it held
before it was linked stay project epics, and a project outside any solution behaves as it always did.
`h9k solution link` and `h9k solution add` give a newly linked project a copy of every open solution
epic this node holds for that solution, in the same commit as the membership, so a project linked later
can take tasks under the solution's existing epics.

A task joins a solution epic at `task add --epic` or `task revise --epic` by naming the solution epic key
(or a fragment of it) or the id of any copy. It joins its own project's copy. A task from a project that
is not a member of the epic's solution is refused, and so is a closed epic. `epic show` and `epic list`
read a solution epic as one epic: one row with the solution named, and the member tasks grouped by
project, counting only the projects this node has joined. `epic list --project <member>` includes the
solution's epics. Closing is still an explicit human act with a reason; `epic close` on a solution epic
closes every copy this node holds, and nothing closes one automatically.

The one-live-task-per-issue rule has a single exception here. A second task may hold a tracker issue
when it sits in the same solution epic as every live holder and in a different member project, which is
the case of one issue that needs a backend change and a frontend change. The new task's epic is read
from `--epic` when the task is added and from the task itself when `task link-issue` or `task link-jira`
links it. Every other case is refused with the usual message, and a holder that is another member
project's task outside the epic is named with the remedy of joining it to the epic first.

Closeout reads only the tasks this node holds, so it cannot see a task in a project the node has not
joined. When a task in a solution epic closes out and this node does not hold every member project of the
solution, the issue stays open even when no other task holding it is visible, because one in a project the
node does not hold could be working on it unseen. When the node holds every member and the issue is also
held by a task in another member project of the same solution epic, the issue is closed only if every other
linked task is done or abandoned. Either way the closeout log line says why it stayed open, and the last
task to close out closes it. A task that shares an issue this way cannot be revised out of its solution epic
or into another one (`task revise --epic` or `--clear-epic`) while another project's task holds the issue,
for the same reason adoption refuses it outside the epic.

Unlinking a project leaves its copies and every task under them where they are, still shown on the
solution epic. Later solution epics and later closes no longer reach it, and it may create project
epics again. A member that did not hold a project when an epic was created has no copy from that node;
the copies come from nodes that hold the project, and a task there cannot join the epic until one exists.

## Runs

A **run** is one attempt at a task. It carries its own event stream, its own worktree, its own
branch (`task/<id>-<slug>` by default, or whatever the project's own `--branch-template` renders,
cut from the base branch with `--no-track`), and its own directory
under `~/.hall9k/runs/<run-id>/` holding the prompt, the settings, the stream-json transcript,
and any review artifacts.

The agent is a detached `claude -p` process with `--output-format stream-json`. Detached is the
point: agents outlive the terminal that requested them and the daemon that spawned them. The
daemon records the pid and session id, tails the stream file, and monitors the run. Claude Code
subagents are deliberately not used as workers, because they run inside a parent session, flood
its context, and serialize on it.

A run's state machine is `Dispatched → Running → Verifying → UnderReview → AwaitingReview →
Completed | Failed | Killed | Superseded`. The agent process finishing enters `Verifying`, not
`Completed`: the agent finishing is not the run finishing. `Completed` arrives only when the
merge is observed.

One task can have several runs: a retry after a failure, a follow-up dispatched onto an open
pull request, and, after another node forcibly takes the task, a run on that node that resumes the
first one's branch. The run the takeover left behind is stopped and recorded as superseded by
takeover, a kind of `Killed` and never `Failed`, with its transcript kept; and if the branch it was
working on never left the machine that held it, the new run starts clean from the base branch
rather than pretending to resume (see [Identity, fleet, and team](#identity-fleet-and-team)).
`h9k task show` lists them all with their outcomes, and `h9k logs <task>` renders
the newest by default, with `--run` for an earlier one.

Depth: [TASK-MODEL.md §3](../TASK-MODEL.md), [PLAN.md §6.3](../PLAN.md).

## Leases

Claiming is lease-based, and the lease tracks **daemon responsibility**, not agent progress.
Agents know nothing about leases.

The claim itself is a `TaskClaimed` event appended with optimistic concurrency on the stream, so
two claimants racing produce one winner and one concurrency exception. The stream version is the
lock; there is no claim table and no advisory lock. That is multi-daemon-safe against one database
from the first day.

Across nodes, the lease is not what decides who has a task. The task's record in the project ledger
names a **holder**, that record is the truth about who has the task, and a node writes itself in
before it claims (see [Identity, fleet, and team](#identity-fleet-and-team)). The lease below is how
a holding node keeps its own claim honest against its own daemon restarting, and everything described
here holds unchanged within one node.

Each task carries a **generation counter**, a fencing token. Every claim increments it, every run
records the generation it was dispatched under, and any state change arriving from a
stale-generation run is discarded. Correctness therefore does not depend on timing.

Daemon startup runs a fixed order, which is what makes a restart safe: **adopt** live recorded
runs first (reattaching, refreshing heartbeats, and processing anything that completed while the
daemon was down), then **sweep** expired leases back to the queue, then **claim** new work,
killing any superseded prior-generation process before redispatching. The net effect on one node
is that a healthy agent is never killed by lease mechanics. A run adopted mid-verification-gate is
the one case where adoption does not simply reattach: if the gate the old daemon started is still
alive, that process tree is ended (`ProcessManagerBase.TerminateTree`) before the pipeline resumes
and re-runs the gate from the start — a gate the old daemon left running is ended, never raced with
a freshly spawned one, which is what closes off a stale process still holding the gate's own log
file locked out from under the new attempt.
That holds only when the host itself stayed up. When the host's recorded boot time is later than
the start of the run's current stage, a run found mid-gate or mid-review stops for a person instead
of re-running: it fails with a reason naming the interrupted stage and the restart, because a run
that took the machine down would otherwise take it down again on every reboot. `h9k task retry`
resumes its surviving branch.

Depth: [PLAN.md §6.2](../PLAN.md), Decisions Log #7, #12, #29, #69, #70.

## Verification gates

Before any review happens, the run's own gates run in its worktree: whatever the project
configures with `h9k project set --verify "name=command"`. For this repository that is
`dotnet build` and `dotnet test`. A gate failure fails the run with the failing gate and its
output recorded, fails the task with it, and releases the lease. Nothing automatic follows: the
task is `Failed` and waiting on one of the three human exits. One mandatory gate is the exception:
the full-scope gate that runs immediately before the pull request settles gets one narrow repair
lap inside the same run — no task reopen — when the run's branch was rebased onto its base
immediately beforehand and the gate fails on that real rebase; only a repair round that cannot
make the gate pass parks the run for a human, rather than failing it the way the ordinary
fail-hard contract described here otherwise would (PLAN.md §16, Decisions Log
#173).

Every headless session runs these gates in the foreground and never with a background tool
(`run_in_background`, `Monitor`, `ScheduleWakeup`) still pending when its turn ends — the session's
process is killed the instant it finishes, so a backgrounded gate is left waiting on a
notification that never arrives, and the daemon tears down a completed session's own process tree
before the next gate or session touches the same worktree (PLAN.md §16 #167).

One `--verify` gate can be marked **host-coupled** (`h9k project set --verify-gate-filter
"name=filter"`) for tests that reach outside the process itself — git, the process table, the
toolchain, Docker — and so collide when several gates run in parallel on one machine. A
host-coupled gate runs only at a run's first verification and its final full pass; every
intermediate review-cycle pass in between skips it outright, recorded as such rather than as an
instantaneous pass, so `h9k task show`'s Gates cell reads "skipped (host-coupled)" for that pass.
When it does run, it is serialized against every other run's own host-coupled gate on the same
node — at most one runs at a time — and a run waiting its turn reports that wait as its own phase
(`h9k task show` says "waiting for the host-coupled gate slot"), never as a failure. A dispatched
session is never the one running it: every gate list a session's own prompt shows names a
host-coupled gate as the daemon's own serialized gate rather than printing its bare command, with
one narrow exception — a single touched test class, scoped by name — so a session never races the
daemon's own serialized slot for the same permits by hand-running the gate's full command itself.

Depth: PLAN.md §16, Decisions Log #225.

A session also never generates host load to reproduce or prove a flaky or timing-dependent test:
no parallel copies of a suite or test, no stress or spin loops, no deliberate memory pressure, no
CPU pinning. The host also runs the daemon, Postgres, and other sessions, so loading it to chase
one test starves all of them. A flake is reproduced deterministically instead — a fake, controlled
scheduling, or an injected delay — with the gate then run once, in the foreground, the same as any
other gate; a flake that will not reproduce deterministically is left best-effort and said so
plainly in the handoff, rather than proven at the host's expense (PLAN.md §16
#169).

Each gate is also validated once, at `h9k project set --verify` time, against a clean checkout of
the project's own base branch — a gate that cannot pass there refuses the whole `project set`
outright (`--accept-broken-gate` records it anyway, with a loud warning). A run that later fails a
gate races a fresh comparison against that same clean base against a short recording budget (one
daemon poll sweep) rather than waiting on it unconditionally: the recorded failure reason says the
gate also fails on clean base when the comparison answers within that budget — in practice, a
cached verdict from an earlier run against the identical base commit — and reports the bare
failure otherwise, so a real regression in the run's own branch is never held from a human behind
however long a freshly run comparison takes. A failed host-coupled gate never gets this
comparison at all: the comparison would spawn the identical gate command a second time, outside
the node's own serialized host-coupled slot, so the recorded failure reason says plainly that the
comparison was skipped because it would run a second host-coupled suite outside the node's
serialized host gate, rather than paying for an answer nobody could trust anyway.

**A diff with no code in it skips the verification gates.** Before any gate runs, the runner
classifies every path the run's branch changed against its base, deletions and renames included,
against the project's **non-executable-path set**. When every changed path is in the set, the
project's gates (its build and its test, for most projects) are skipped outright, and a `VerificationSkipped` fact is recorded naming each path
and the rule it matched; `h9k task show` prints it in the Gates column exactly where a pass would
appear, because paying a full build-and-test cycle to prove that a documentation edit cannot break
the build is the cost the skip exists to remove. The compiled default set is any `*.md` file,
`docs/`, `.claude/skills/`, and `.claude/commands/`, with `.claude/templates/`, `AGENTS.md`, and
`PLAN.md` carved back out, because rendered prompt source has its own golden tests and the two
doctrine files are checked by this platform's own tests. A project can add globs to that set
(`h9k project set <project> --non-executable-path <glob>`, repeatable, and `default` clears the
project's own additions), where a glob ending in `/` matches anything under it from the repository
root, one with no `/` matches a file name at any depth, and anything else matches the whole path.
It can never remove or narrow a compiled rule, so a glob starting with `!` is refused, and
`h9k project show` lists the effective set. A diff with one path outside the set, or one that mixes code with content,
runs the gates in full, as it always did. The classification runs again at every entry into the
gates (first delivery, an intermediate review pass, every follow-up lap), so a fix lap on a
content-only branch never pays for them either, and a skip is never used as the base for scoping the
next gate that does run. A [content task](#task-types) turns this from a default into a refusal.

Gates are deterministic and cheap to trust, which is why they come first. Everything after them
is judgment.

A `dotnet test`-shaped gate inside a fix cycle is narrowed to the tests reachable from that
cycle's own touched commits, via an injected `--filter`, whenever the diff's touched files can
all be mapped to test classes with confidence; anything the resolver cannot read or map falls
back to the full suite. The run's very first gate pass and the mandatory `FinalFullPass` cycle
immediately before the pull request always run the whole suite regardless, so nothing merges on
scoped green alone. Each `dotnet test`-shaped gate's own log (`verify-{gate name}.log`, so a gate
named `test` writes `verify-test.log`) opens with a `# hall9k test gate:` header recording which
mode actually ran and why.

## The pre-PR review loop

A passing gate does not open a pull request. The daemon dispatches **independent review agents**
over the run's diff against the base branch: separate headless sessions with fresh context, never
the session that wrote the code. Role separation is what makes the gate worth anything.

Only cycle 1 pays full discovery: it runs one pass per **lens**, dispatched together:

- **Conformance** asks whether the work meets its objective, its acceptance criteria, and repo
  doctrine.
- **Adversarial** assumes the code is wrong somewhere and hunts defect classes, without ever
  being told what the work was supposed to do.

A middle cycle instead dispatches one **Verify** pass standing in for whichever lenses are still
active, handed the prior cycle's own merged findings and fix summary rather than the whole diff
again, so it can confirm the fix and check its blast radius instead of rediscovering the diff from
a blank slate. Immediately before the run may settle, one mandatory **FinalFullPass** cycle runs
both lenses fresh — whether or not a track had already gone dormant — so nothing reaches the
remote on delta-green alone; a track it reawakens with a genuine new finding is recorded
reactivated rather than left stuck at an earlier conclusion, and a run that converges clean at
cycle 1 pays no extra pass at all. "Fresh" is context, not diff range: a FinalFullPass whose run
already paid for an earlier full-scope read reads only the commits since that read's own head,
falling back to the whole branch when no such boundary is on record or it no longer resolves
against HEAD — every full-scope read still starts where the previous one left off, so no commit
ever reaches the remote unread at full scope by a fresh context, only reread by fewer of them.
Which shape a cycle ran under — Discovery, Verify, or FinalFullPass — is a deterministic engine
decision recorded on the run stream, and both Verify and the mandatory FinalFullPass resolve their
own configurable model (`--model-review-verify` and `--model-review-finalpass`, each independently
defaulting to whatever the plain Review model resolves to), separately from the Review model
Discovery keeps using and from each other — Verify's confirm-the-fix-and-check-blast-radius job is
deliberately the cheapest to run at a lighter model, while the mandatory FinalFullPass is the
expensive full-branch read (43 percent of all review input tokens per the 2026-09-01 architecture
review's own measurement) that a different install might point at a different model to measure.

Reawakening a track deliberately gives it a fresh per-track cycle budget, measured from the cycle
it was reawakened at rather than the run's absolute cycle count, so it gets a genuine chance to fix
what the mandatory pass found. That relaxation means the per-track cap alone cannot bound a track
the mandatory pass keeps reawakening cycle after cycle, so the mandatory pass carries its own
separate round cap: however many times it has run for this run, hitting that count without ever
settling parks the run for a human, the same way a capped track does.

Findings must be verified: read the surrounding code, confirm the defect, discard the
unconfirmed. Each carries a `file:line`, a defect statement, and a concrete failure scenario.

**Each lens is a track with its own cycle count and its own convergence rule.** Conformance ends
only once everything it found rides along instead of earning its own fix — an out-of-scope
finding still routes elsewhere and keeps the track running even though it never meets the fix bar
itself — and reaching its cap parks the run only when a fix is still owed there; with nothing left
to fix, the cap settles the run quietly instead. A low or ungraded finding rides along instead of
being fixed on its own at every cycle, gate or no gate — what the severity gate actually changes
is whether the track is forced into another cycle regardless of severity: early cycles re-trigger
on any finding, including a routed one that never itself meets the fix bar, while later cycles
re-trigger only on a high, and a medium is still fixed there but stops keeping the loop alive on
its own. The mandatory FinalFullPass immediately before the pull request opens tightens that same
in-scope bar to High alone: a medium there rides along exactly as a low already does elsewhere,
carried onto the pull request as a residual rather than earning a fix-and-reverify cycle of its
own. A track that
concludes goes dormant and is never reawakened by the other track's fix sessions. **Differing
cycle counts on one run are the design, not a fault** (a clean conformance track can be dormant
at cycle 2 while adversarial is still working at cycle 5).

When a cycle needs fixes, **one** fix session runs in the same worktree with the merged findings
of every live track, the gates re-run — scoped to the fix's own touched tests when the resolver
can map them with confidence, full otherwise — and a fresh set of reviewers looks again. A
finding the fix session **disputes** (not a defect, human territory, wrongly graded) parks the
run immediately with both positions written to disk, rather than looping on judgment. That park
is what `h9k review resolve` answers.

A per-track cap and the mandatory pass's own round cap are not the only way a run reaches
`h9k review resolve`. A task also carries a **lifetime review-cycle budget**
(`LifetimeReviewCycleBudget`, default 20) that counts every review cycle the task has ever spent,
across every run and every follow-up it has had — a stranding, a `task retry`, and a `pr resolve`
follow-up all spend from the same odometer, and nothing resets it, unlike the per-track caps a
`ReviewParkResolved` verdict does reset. Checked at every settle point, so it can park a run that
just converged cleanly with nothing left to fix. Because the settle point is the only place it is
checked, `h9k review resolve --needs-fixes` on that park earns exactly one more cycle before the
run re-parks there again, not a reprieve from the budget itself; raising the budget for this task
alone is `h9k task set-review-caps`. The per-track caps and this lifetime budget are each
settable at three levels with the same override order — task, then project, then node, then the
compiled default — so a node operator can lower the defaults platform-wide, a project can loosen
or tighten them for its own review culture, and a task can override either, live, even while its
run is already in progress.

Scope routes findings rather than ranking them. An out-of-scope high (a pre-existing defect on
the base branch) is fixed here in its own commit; an out-of-scope non-high becomes a **draft bug
task** that is inert until a human publishes it — a medium mints one of its own exactly as
before, while a low folds into the project's one standing sweep draft instead (Decisions Log
#117): a repeat of the same file and the same stated line updates that item's evidence rather than
duplicating it, so eight one-line pre-existing defects cost one build-gate-review pipeline rather
than eight. A human grooms and publishes the sweep once it is fat enough; the moment it
publishes, the next routed low finding starts a fresh one.

A loop that reaches a verdict on its own always reaches MergeReady, but the *settlement* records
how it was reached: Clean means a reviewer read the final tip and found nothing, Settled means the
severity gate, routing, or a human's resolution ended it, with the residuals recorded. A settled
ending never reads like a clean one.

**A loop can also end without ever reaching a verdict at all.** Between passes, the engine checks
whether the pull request already merged — a human can merge a follow-up's PR while its own review
loop is still dispatching passes, since nothing about the loop blocks a human's own merge — and if
so, stops there rather than keep reviewing a branch that can never ship any differently. This ending
carries neither a verdict nor a settlement; `h9k task show` reports it as its own outcome, distinct
from both Clean and Settled. If the run's worktree carried commits the merge itself never included,
the platform saves the patch and the commit list to disk before closing the run out and routes a
**re-land draft task** naming them, inert until a human publishes it, the same as a draft bug task.
"Never included" means the commits after the head GitHub reports it merged that the base branch does
not already contain, so a squash merge of a
multi-commit branch strands nothing; only when that head is unreported or missing from the worktree
does the platform fall back to matching commits against the base by patch content, which cannot
recognise a squash, and the draft says so.

**Fresh context does not mean no memory (Decisions Log #88).** Each cycle's reviewers are new
sessions with no memory of the task's earlier cycles, but the prompt they are handed carries
forward what a human already settled on this task: every prior `h9k review resolve` verdict and
reason, so a finding a human already dismissed with evidence, or one they confirmed as a real
defect, is not re-raised or re-litigated as though the question were new. The project's own
doctrine (AGENTS.md/CLAUDE.md, and any decisions log it documents) rides along the same way, so a
deviation already ratified there reads as a deliberate choice rather than an oversight the
reviewer just caught. A thread-dispute park (Decisions Log #62) is the one park that plays no
part in this: it settles a disputed comment thread before any reviewer ever reads the diff, not a
review finding, so its resolution is not carried forward as a settled ruling. A human's own
`h9k review fixed` rides the same surface, with the two shapes told apart: a fix with commits
settles nothing (they are in the diff, and checking them is the point), while a `--no-change`
entry's reason is read as a dismissal exactly as a `--merge-ready` reason is. A cycle is never
both: `h9k review fixed` refuses `--no-change` over a branch tip it watched move, so a dismissal
is never recorded over commits the next pass is reading.

**A human at the wheel can skip the rest of review, and the skip is recorded.** On an
interactive-mode task, `h9k task skip-to-pr` opens the pull request at once, from the build or from any
review park. It bypasses any gates still owed, every review track, the final pass, and the settling gate, and
appends a manual-override event to the run that names who skipped, when, why, and exactly what was
skipped. The run settles as `Overridden` rather than `Clean` or `Settled`, so no surface can mistake
an unreviewed tip for a reviewed one. The override covers that run only, and it adds nothing to the
pull request unless the person writes it into their own summary.

**A human at the wheel can take the fix role herself (Decisions Log #148).** On an
interactive-mode task, the review-verdict-to-fix boundary has four review choices rather than three (the skip above is a fifth, offered beside them):
`h9k review proceed` dispatches the fix session the verdict asked for, `h9k review resolve
--needs-fixes "<redirect>"` dispatches one carrying their redirect instead, `h9k review resolve
--merge-ready` overrules the finding outright, and `h9k review fixed` records that the human did
the fix by hand. The last one dispatches nothing: those commits are already on the branch, so the loop
re-enters at the same fix-to-re-review boundary a completed fix session lands on — the gates run
over those commits, that boundary asks for their go, and then a fresh review pass reads them
scoped to the parked cycle's own head, exactly as a fix session's would have been. It spends no
automatic fix budget and no cap a fix session consumes, while the review cycle it opens counts
exactly as one a fix session opens does. The same lever works at a closeout-side fix park, on a
follow-up reopened by a changes-requested review or by failing checks; there the branch is
already published, so it pushes the fix before the reviewers and the pull request's own checks
read it.

**A repeat fix round over the same findings escalates to the review role's model (Decisions Log
#90).** When a fix session dispatches over substantially the same findings an earlier fix round
already tried — the same location an automated pass keeps returning, or a human's own
`--needs-fixes` reason restating it — that fix session runs on the review role's
model instead of the fix role's, so the observed dodge-and-redo failure mode (a weaker model
sidestepping a defect rather than fixing it) gets a stronger model exactly where it recurs. This
only changes anything when the two roles actually resolve to different models: a default install
that has never set `--model-review`/`--model-fix`, or a task overriding both the same way,
resolves them identically, and a repeated round there dispatches on the ordinary fix model exactly
as it would have anyway. De-escalation is automatic the moment a later round moves on to a
genuinely different finding, with no separate reset step. `h9k task show` prints a "Fix
escalation" line while the newest run's most recent fix dispatch escalated this way.

**The fix session ends with a mandatory self-check phase before it hands back.** Scaled down from
the build session's own adversarial self-review to a single pass rather than a loop, it runs once
every finding is fixed or disputed: for each finding it fixed, it sweeps for every other site
sharing the same defect shape and fixes or clears each one inside the branch's own changes, states
what the replaced code did that the new code no longer does and confirms the difference is
intended, and runs the touched tests in the foreground, waiting for them to finish, before it
concludes — so a half-applied fix or a fix-introduced regression is caught by its own author
instead of costing a separate verify lap.

**Which stages a run gets is itself a setting: the review stage composition.** `full-pipeline` is
everything described above and the default. `adversarial-only` and `conformance-only` each keep one
lens; `skip-final-pass` drops the mandatory final pass; `none` runs no pre-PR review at all. It
resolves task, then project, then node, then the compiled default, once at each run's dispatch, and
is then frozen for that run, so a change reaches a task's next run and never the one in flight.
Every value that removes a load-bearing guarantee is refused at set time unless you pass
`--accept-reduced-review`, which prints the consequence you are accepting. A [content
task](#task-types) is the one type that arrives with a reduced composition (`conformance-only`) by
default, without needing that acknowledgment.

Depth: [TASK-MODEL.md §3.1](../TASK-MODEL.md), Decisions Log #24, #59, #62, #63, #88, #90, #92, #93, #113.

### The human gate: one stop before the pull request

Automated review is built so that an owner's time, which is scarcer than tokens, is spent where it counts. A
task can ask for one more stop: marked with `h9k task add --human-gate` (or `h9k task revise
--human-gate` on any live task whose pull request has not opened), its run parks once, after automated review
has settled and before its GitHub pull request opens. The owner reads a short briefing, walks and runs the
branch, and then approves, changes, or discards the work from inside hall9k, before anything exists on GitHub
for a teammate to see.

`h9k task revise --clear-human-gate` takes the gate off again. When it is cleared while the run is still in
review, the run opens its pull request without stopping. When it is cleared while the run is already parked at
the gate, the park stays: only an answer (`h9k review proceed` or `h9k review resolve --merge-ready`) releases
a parked run, so the owner still has to say which way the work goes. (`h9k task skip-to-pr` is refused at the
gate itself, because review has already settled and nothing is left to skip.)

The gate is a property of one task and never a project or node default, because a stop on every task makes
the owner the bottleneck. It is deliberately not interactive mode. That flag parks at all four phase
boundaries and changes prompts and closeout, while the gate wants exactly one stop, so the gate has its own
fact on the run: an answer given at this boundary (an approval or a merge-ready resolve) releases it, and an
answer given at any earlier park does not. An owner's skip to the pull request recorded before the run reaches
the gate also lets it open without stopping, since that is the owner's own recorded override. It reuses the
interactive park for its levers, so a task with both flags stops once here, not twice.

The reviewed tip is recorded at the park, and at interactive mode's own gates-to-pull-request park too, which
is held to the same rules. Because commits made while a run waits would otherwise reach the pull
request unread, still recorded as a clean review, the daemon compares the branch against that tip when the
approval arrives, on whichever machine it was typed, and parks at the same boundary again over a moved tip or
uncommitted work. The person's own commits are not left unread either: `h9k review fixed` hands them back, the
gates run over them, and a review pass reads them as it would read a fix session's, whatever ended the loop
before, with the run stopping at the gate again. The recorded way to skip that read is `h9k review resolve
--merge-ready --reason`, which runs the gates on the tip and settles as `Settled` rather than `Clean`.

The briefing (`h9k review brief`) is composed from facts the run already holds and starts no session of its own:
the opening paragraph of the run's `PR SUMMARY:` block, which for a gated task the build and fix prompts ask to
be a plain, behaviour-first paragraph, the objective and criteria, how review settled, the commits, and the
levers. Discarding is `h9k task abandon` followed by `h9k task add --evolved-from`, which starts a fresh draft
from the old one, because code is cheap. Commands and the full list of outcomes are in
[cli.md](cli.md#the-human-gate).

### Reviewing a pull request that is not yours: personas

Everything above reviews a run's own diff. A **`pr-review` task** does the same job for a pull
request somebody else wrote, whether GitHub requested your review or you adopted it with
`h9k task add --from-pr`: a read-only session in a detached checkout of the pull request's head
reviews it and parks a findings report for you to walk. That checkout is a standalone clone, a
repository of its own that borrows the project's objects and holds its remote-tracking refs and tags
but has no remote, so the session can run read-only git (`git show`, `git grep`, `git blame`,
`git ls-files`) against any revision of any file. Git LFS files are not downloaded into it, so an
LFS-tracked path holds its pointer text, and the review prompts say so. The session is refused `gh`
altogether, because a read-only review should use no credential it does not need. The daemon reads
GitHub for it instead: before a lens or a mention follow-up whose prompt points at the file starts, it writes the
bodies of the issues the description cites (it tries at most ten within one minute in all, a failed read counting toward the ten, in the
pull request's own repository, with no comments, and every other citation named as not read) into the run directory, and the
prompt points at that file as source material rather than instruction. The security review is pointed at it too,
with wording that the file never lowers a finding's severity or makes a permission intended, because anyone who can
file an issue can write that a risk is accepted into it; only the adversarial lens, which is told nothing of what the
change is for, is not. Nothing is posted to the pull request
without your explicit go, and never under any login but your own.

**A persona is the lens the review is read through.** Each member declares the personas they hold
with `h9k owner set --persona engineer|qa|designer` (repeatable, and `--clear-personas` declares
none). A pull request assigned to that member still mints one pr-review task, and the task runs one
review session per declared persona on its single checkout, reported in one findings
report with a section per persona. Declaring none is the ordinary case and reads as the engineer's
review, which is the code, logic, and functionality review that existed before personas did. The set
is fixed, because each persona maps to its own prompt and criteria in the platform's registry.

- **The QA review reads the change through blast radius, not correctness.** Its report opens with a
  plain-language map: what the diff changes, what sits next to it through a shared code path or data
  shape, and the user-facing flows that cross either. Each entry is graded as covered by a named
  existing test, owed a new automated end-to-end test the review specifies, or owed a human
  walk-through it writes out step by step, and every later finding cites its entry. The session runs
  the project's end-to-end tests on the review checkout and reports pass, fail, or absent with
  evidence.
- **The designer review answers seven lenses, in the same order every time:** user experience,
  conformance to the proposed design, motion, CSS practice, accessibility, look and feel, and the
  design system. A lens the change does not touch says so in one line. The proposed design is a
  Figma link, an image set, or a prototype named on the linked task or issue or in the pull
  request; when none is named, the conformance lens reports `no reference supplied` rather than
  judging against imagination.

**A fourth persona, Security, is never declared — it reviews every pr-review task by default.**
Unlike the three above, it is not a member's own choice of lens: `h9k owner set --persona` refuses
`security` outright, since there is nothing for a member to declare. It is a standing project
setting instead, `h9k project set <project> --security-review on|off`, **on** by default, and it
checks the diff for injection, secrets handling, authentication and authorization, unsafe process,
file, or network use, dependency changes, and CI or release workflow changes. It never launches
the product — it only reads the diff — and its section joins the findings report alongside
whatever the assignee declared. A pull request whose every changed path matches the project's own
non-executable-path set skips it for that reason, named in the report; a CI or release workflow
file never matches that set, so a change to one still runs the review.

The same `--security-review` switch governs a second place: with it on, every pre-PR Adversarial
review pass, in Discovery and in the final full pass, also reads the diff for those six areas, using
the very same area texts the Security persona is given, and tags each finding it makes there
`kind=security`. Such a finding is graded, routed and fixed exactly as an untagged finding of the
same severity and scope would be; the tag lets security findings be counted, and the findings
document the fix session reads names the finding as a security finding. The switch is read as each
pass is dispatched, so a change to it applies from the next pass. A review stage composition that
runs no Adversarial pass (`ConformanceOnly`, `None`) does no pre-PR security reading at all.

**Whether a review may run the product is a per-project consent.** Both of the declarable personas above (QA and the designer) can launch the
running product on the review checkout, walk the changed flows through browser automation, and put a
screenshot beside each finding it supports in a `Driven` section of the report, on an ephemeral port
the session reports and then tears down. That starts a real process on this machine, so it is a
project setting with a deliberate default for each. `h9k project set <project> --design-review-drive
on|off` defaults to **on**, because a design review that never looks at the running product is
judging markup. `h9k project set <project> --qa-review-drive on|off` defaults to **off**; with it
off, anything the QA verdict needs the running product for comes back as a walk-through for a person.
Either way, a project with no [run skill](#what-a-project-adds-addenda-lessons-and-the-run-skill)
drives nothing, because nothing records how to start it, and the report says which of the two
reasons applied instead of leaving a reader to assume the product was seen. `h9k project show`
prints each setting with its origin.

**A review ends with an offer to run the branch locally, and `h9k task run-local` takes it up.**
Whenever the project has a run skill, both reports close by offering that the reviewer walk the
branch in person. The review never acts on the offer: the reviewer answers it in their orchestrator
window, and the window runs `h9k task run-local <task>`, since the report's closing block already
names the task, run, branch, and worktree. The command follows the run skill as an ordered plan on
that worktree. A step with a command runs; a step with none stops the launch and prints what the
skill says to do, and `--continue` resumes at the next step. A launch command with somewhere to put a
port gets an ephemeral one, so a review never seizes a port you were already using. When the product
is up it prints the address and the human steps. It refuses, with a sentence, when the worktree is
gone, when the project has no run skill, or when a launch of the same task is already up. `--stop`
ends it, and so does the daemon when the task closes out or the worktree is removed, so a launch is
never left running.

Before any step runs, it checks whether the plan's own commands match the last ones this node
approved for this project. An unchanged plan runs without asking; a changed one, or the first ever
run on this node, prints every step and a short fingerprint first. An interactive terminal is asked
y/n; a non-interactive caller — this command's designed caller is the orchestrator window, and it
is refused outright for a dispatched session — has to pass `--approve <fingerprint>` naming exactly
the steps just printed, or nothing runs. There is no `--yes`.

The option lists are in [cli.md](cli.md#projects-owners-connections).

## Closeout

`PullRequestOpened` starts a phase, not an epilogue. The daemon opens the pull request (agents
never do, and there is deliberately no create-pr skill), and then the closeout monitor polls it
on a gentle interval through `gh`. Each node watches the runs it executed, because run provenance
is the only honest owner once the task itself is lease-free.

Per poll, in priority order:

- **Merged.** The run completes, dependents unblock, the retained worktree is removed, and the
  branch is deleted locally and on origin. Where the repository's own `delete_branch_on_merge`
  setting is on, closeout leaves the deletion on origin to GitHub, because GitHub's own deletion
  retargets a stacked child and a raw ref deletion closes it. Where the setting is off, closeout
  first asks GitHub for the open pull requests based on the branch. If one exists, or the list could
  not be read, the merged branch stays on origin for deletion by hand and the daemon log says why. A
  stacked child at review on this node is then retargeted and replayed by the closeout sweep, or
  parked by it where the existing rules park a stacked child; one with a lap running reaches that
  sweep once the lap has pushed; a parked or interactive child stays on the merged branch with its
  pull request open; and a pull request no task on this node owns is left for whoever owns it
  ([docs/operations.md](operations.md#one-setting-that-lives-on-the-repository-not-in-hall9k)).
- **Closed without merge.** The run fails honestly. The worktree goes; the branch stays, because
  it still holds unmerged work.
- **Copilot's review state, recorded every sweep the pull request is still open.** Landed,
  requested-but-pending, reviewed-an-earlier-commit (a real review that happened, just against
  a commit the pull request has since moved past), absent, or unknown (no confirmed review
  activity — either nothing has run yet, or a sweep read a review it could not classify because
  the provider left its commit unreported), together with whether the
  provider's CI picture is still incomplete — informational only, never a `RunState` transition,
  and appended ahead of every
  branch below (including the checks-pending short circuit and a parked run's merge/close-only
  handling), so it lands on the run stream even when nothing else acts this sweep.
- **Conflicting with its base branch.** GitHub's own `mergeable` read, never inferred from how
  long the branch has sat open. Checked ahead of checks and threads because both readings are
  moot against a diff about to be superseded by a rebase, and every merge into the base makes
  every other open pull request staler; nothing else was watching for it (backlog 44). A
  follow-up run is dispatched onto the branch with the rebase-onto-main prompt.
- **Checks completed and failing.** Never acted on while any check is still pending. A follow-up
  run is dispatched onto the branch with the fix-the-CI prompt.
- **Feedback from outside the project's roster, held for you** (a security fix; on a public
  repository, or wherever `h9k project set --review-requires-membership` is on). A
  changes-requested review or an unresolved review thread written by an account that is not in the
  project's trust-chain roster, matched on its numeric GitHub account id and never its login,
  dispatches no lap and is read by no session, because a session that runs without permission
  prompts can be steered by what it reads and anyone can comment on a public pull request. The
  poll raises exactly one needs-you item for it on `h9k status`, however many polls see it, naming
  the reviewer's login, the kind of feedback and its link and quoting none of its text, and a
  pre-approved task does not merge while the item is undecided. `h9k pr feedback <task> <feedback>
  --go` is the owner's explicit go: the next poll dispatches one fix lap carrying that feedback,
  even if the head has moved since, and tells the session which comments it may read. `--decline`
  dispatches nothing and releases a review's merge hold; a declined thread stays unresolved on
  GitHub and goes on holding the merge, as any unresolved thread does. Either answer clears the
  item, and so does the feedback leaving GitHub (the review dismissed, the thread resolved). A
  reply a non-member leaves inside a member's or a bot's thread raises no item; it is simply never
  read. Bots, Copilot included, keep the automated path. When this node has not yet computed the
  roster, a poll decides nothing about human feedback, holds the merge, and asks again (the daemon
  log says so once per task); a private repository, or an explicit `off`, runs exactly as before. Mixed feedback runs the member's lap
  with only the member's feedback, and the stranger's item is raised in the same poll.
  Before you decide, a **read-only evaluator** assesses each item against the task's objective and
  acceptance criteria. It is one background session per item, never per poll and never again after
  a daemon restart, run under the pr-review permission file (never with permissions skipped) with a
  turn cap and a timeout, and allowed one write beyond that file's usual ones: its own assessment
  file in the run directory. It cannot run `gh` at all: the daemon writes the pull request's diff
  into the run directory before the session starts, and the prompt names that file. It never posts,
  pushes or files an idea or a task, and its prompt fences the feedback as data. It writes whether the change serves the task's intent, what it would change
  and a recommendation of `fix`, `decline` or `ask`. `h9k status` and the feed show only that word
  and the path of the assessment file, never the assessment's prose, because the orchestrator window
  reads both with permissions bypassed; you read the file yourself. A task dispatches at most
  `Hall9k__NonMemberFeedbackEvaluatorCap` (3) evaluators in its lifetime; feedback past the cap still
  raises its item, which says no evaluator ran. An evaluator that fails, times out, writes nothing or
  writes a recommendation outside the three words leaves the item in place saying so. Your go and
  decline never wait for it, and an assessment that lands after you acted changes nothing.
- **A human reviewer's changes-requested review on the current head.** Checked ahead of the
  thread branch below, because a changes-requested review ordinarily opens threads too and the
  narrower fact is the one that matters. The review's own body and every inline comment are
  carried onto the reopen as findings — each with the file and line the comment had, and the
  thread a reply would land inside, including a comment written as a *reply* inside a thread an
  earlier review opened, which is how a second look most often arrives — and the fix lap is handed
  them rather than sent to rediscover them. What earns this its own lap is what happens on disagreement: the session posts nothing and
  resolves nothing, and instead parks with the reviewer's point, its own reasoning, and a **proposed
  reply the implementer sends, edits, or drops** (`h9k review resolve --post-reply-as-written` /
  `--post-reply "<text>"` / `--post-nothing`). No agent and no orchestrator ever posts a
  disagreement to a person. When the lap pushes, that reviewer's review is re-requested on the new
  head. A **bot's** changes-requested review is deliberately not this: Copilot's findings stay on
  the automated thread path below, which argues and resolves on its own.
- **Unresolved review threads, from any reviewer.** A follow-up run is dispatched with the
  resolve-review-threads prompt. Copilot is one reviewer among many: a teammate's thread and the
  author's own self-review note count and dispatch identically. This is the path for every review
  that carries no changes-requested verdict — a reviewer whose only review is a comment, a bot's,
  or threads left behind with no review state at all. A comment a reviewer leaves *after* asking
  for changes is not one of those: their verdict is read as the one that stands until they
  themselves approve or dismiss it, so it stays on the lap above. Before touching any code, this
  lap gives every thread exactly one disposition — fix, decline (with reproduction-grade evidence),
  or route (filed as a card) — so a wrong or already-addressed thread no longer buys a full fix
  lap. A decline or a route on a **bot's** thread gets its in-thread reply and then a resolve. On
  a thread a **person** opened it gets neither: the lap drafts the reply and parks it, and the
  owner sends it, edits it, or drops it with the same three `h9k review resolve` choices the
  changes-requested lap's disagreement park takes. Answering a question counts as a decline, so a
  question a person asked is drafted and parked too. The thread stays open and unanswered until
  they decide, and a lap can legitimately push nothing at all. The decline rate is recorded per
  thread on the run stream. Three things back the rule up: every reply routes through
  `h9k pr reply`, in a thread or, for a review's own body, as one top-level comment
  (`--review`); a fix reply there waits for the platform's push and posts only if the push moved
  the pull request's head; and it refuses a decline or a route onto a person's thread or review and records
  the attempt; the `gh` routes onto the pull request, top-level comments included, are refused by
  every headless session's own PreToolUse guard, on either shell; and the park itself is read off
  the lap's own triage (or, for a review body, off the recorded refusal), so a lap that declined a
  person's thread and then closed as if it were finished parks anyway, with a blank draft for the
  owner to fill in or drop.
  One thread never buys this lap in the first place — an unresolved thread a person opened that
  asks nothing, beside a review of theirs that asks nothing ("nice, my own PR needs this too").
  A thread that reports a defect asks something even in plain indicative form ("this throws when
  the list is empty"), so it dispatches like any other request. The exception is reported on the
  phase line as a human thread that asks nothing rather than dispatched, and it still holds a
  pre-approved merge exactly as any other unresolved thread does.
- **An errored Copilot review.** Re-requested exactly once through the provider's API, because an
  errored review produces zero threads and thread count alone would read as a clean pass.

Two silences are worth knowing about. GitHub hides an unsubmitted (`PENDING`) review's comments
from the API entirely, so a pull request can look quiet while feedback is being written: never
read silence as "the reviewer had nothing to say". And the monitor does not act on *checks* while
CI is still reporting — an incomplete picture would hand a follow-up a partial failure list, so
the pending-checks read short-circuits ahead of the failing-checks branch — even though it still
records what it saw of Copilot's review state on the run stream that same sweep; which is why the
quiet phase line names how long a check has been pending rather than claiming a clean pull
request. **Review feedback is not held behind that read** (Decisions Log #164,
Brian's ruling: a broken CI may be what the review found, so the fix lap must be allowed to run):
unresolved threads or a changes-requested review dispatch their lap whatever the checks are doing,
and a failing check seen on the same sweep rides in that one lap's prompt rather than buying a
second. A pending check still holds the *merge* either way.

Automatic follow-ups are bounded by two counters, not one. A **progress cap**
(`MaxCloseoutLapsPerObstruction`, default 2) counts consecutive laps spent on the *same*
obstruction — the same failing check, the same set of unresolved thread ids, the same
changes-requested review url — and resets the
moment a lap actually clears something, so a busy pull request grinding through different real
problems never trips it. A **lifetime ceiling** (`MaxAutomaticCloseoutRuns`, default 6) is the
true runaway backstop: every automatic lap spends it regardless of which obstruction it answered,
and nothing bypasses it but `h9k pr resolve`. A human engaging with the pull request since the
last automatic decision — a newly opened review thread, a fresh pending review request — grants
one lap past the progress cap alone, because a person showing up is itself proof the loop isn't
running away; the lifetime ceiling still applies underneath that grant. At either cap the monitor
parks the run instead of reopening, so the task keeps the closed state it reached when its pull
request opened and the board goes on showing it as `Delivered`. Merge detection continues, and the
row reads needs-you with `h9k pr resolve` as the lever, naming the specific obstruction (a
progress-cap park) or the full lap history (a lifetime-ceiling park) so the human knows what the
machine already tried. A manual resolve resets both counters, because a human asking for another
attempt is a fresh grant.

**Closeout is analysis-only while a human drives the task.** Everything above describes a task
whose interactive-mode flag is off. While the flag is on (it is set by `h9k task drive` and by every
direct `h9k task start`), closeout still watches for the merge and the close, still records what
GitHub says about the review, still holds a non-member's feedback at the membership gate, still
re-requests a Copilot review that errored, and still asks reviewers to look again (the countersign)
after a fix lap. What it stops doing is acting on the branch or in the
thread: it dispatches none of the laps above (review feedback, changes requested, failing checks,
rebase, stack replay), attempts no mechanical rebase, and makes no stacked retarget. It reports
instead. Unresolved threads that would have bought a lap are triaged once per distinct set of
thread ids by one read-only session, which applies the `resolve-review-threads` triage step,
classifies each thread as fix, decline, or route with its reasoning, writes the report into the
run directory, and posts and files nothing (it cannot run `gh`, so the daemon writes the pull request's diff
and the review comments it may read into the run directory first, and the prompt names those files); only the counts of the three dispositions reach the
stream and the board. Failing checks, a conflict, a changes-requested review, and a stacked parent
that moved or merged are reported with no session at all. A report is recorded only when what it
reports changes, never once per poll, and `h9k status` and `h9k task show` show it as a needs-you
row naming the go that matches it: `h9k pr resolve <id>` for threads, `--checks` for failing
checks, `--rebase` for a conflict, and `h9k task revise <id> --clear-interactive-mode` for a
changes-requested review or a stacked parent, because no `pr resolve` form dispatches those laps.
Every one of those levers hands the task back to automation, which then does the work as it always
did. `h9k pr resolve` in any form clears the interactive flag in the same step as its reopen, and
the first lap after that starts from the triage report, fenced as data, instead of triaging from
nothing.

A pre-approved task with the flag on does not auto-merge either. Once nothing else needs a human or
an agent, closeout shows a needs-you row (pre-approved; end iteration with
`h9k task revise <id> --clear-interactive-mode`, or merge it yourself on GitHub) and waits. With
the flag cleared, pre-approval behaves exactly as described next. A task that was already Done with
the flag on when this shipped gets the same behavior with no special case, and every lever its row
names clears the flag, so the way back to today's closeout is always on the row.

**The platform never merges — unless a task opts in.** That is the last human checkpoint by
default, and it stays one, with one deliberate exception: a task published or later set
`h9k task publish --pre-approved` / `h9k task set-pre-approved <id> on` removes the owner as a
synchronous gate at its own pull request. For that task alone, once every obstruction above has
already had its say — no conflict, no pending or failing check, no unresolved thread, no errored
review — the daemon reads GitHub's own review decision, outstanding requested reviewers (Copilot
handled on its own bounded settle window), and thread resolution, and merges the moment every one
of them reads satisfied, with no agent session in the loop. GitHub completes the merge and the
daemon never pushes to the base branch. How it merges is the project's merge method, a team
setting (`h9k project set <project> --merge-method rebase|semi-linear|squash`). The default,
`rebase`, rebase-merges. `squash` collapses each pull request into one commit on the base, pinned
to the inspected head and carrying the same subject and body the semi-linear merge commit does;
GitHub writes it onto the base's current tip, so no behind-base read is made and a branch behind
its base still merges. `semi-linear` keeps the base a straight line of branches, each closed by its own
merge commit: the daemon first asks GitHub whether the head already contains the base branch's
tip, and only then merges with a merge commit pinned to that head, its subject the pull request's
title and number and its body the pull request's description with images reduced to links. A
branch that is behind its base is not merged; the daemon rebases it onto the base tip itself, in
the run's retained worktree, and force-pushes it, with no agent session and no reopen. The merge
then waits for the rebased head exactly as for any freshly pushed one: pending checks hold it, a
failing check takes the ordinary failing-checks path, the checks-registration window measures from
the rebase push, and the eventual merge is pinned to the new head. Under the `after-human-review`
mode the rebased head needs its approvals again. A clean rebase spends no merge attempt, so a queue
of pre-approved pull requests can each be rebased as the one before it lands. A rebase that stops on
a conflict means the branch's tip merges cleanly, which is why GitHub reads it as mergeable, but one
of its commits conflicts when replayed onto the base on its own. That is a replay conflict, and it
takes the same rebase follow-up a pull request GitHub reads as conflicting takes. Any other rebase
that cannot be completed (it changes nothing, the worktree is missing or unusable, the fetch or push
fails, or GitHub reports a base other than the project's own) parks the task, with the branch and
worktree left as they were, naming `h9k pr resolve <task> --rebase`, which dispatches the rebase.
The default `rebase` method meets the same replay conflict as GitHub's refusal to rebase-merge,
"This branch can't be rebased", on a branch it reads as mergeable. That refusal spends no merge
attempt, since another attempt would meet it again. The branch takes the conflict path's steps
instead: the daemon's mechanical rebase onto the project's base, a clean force-push that waits for
the new head's checks with no reopen, and otherwise the rebase follow-up. On either method the
replay-conflict follow-up says the branch could not be replayed commit by commit onto its base
although GitHub reports it mergeable, says what saw it, and names `h9k pr resolve <task> --rebase`.
It spends the automatic closeout budget like any conflict lap: the follow-up's branch still passes
review and CI before it merges, and when the per-obstruction cap or the lifetime ceiling refuses
another lap, the task parks with that same sentence at the head of the reason. A pull request
GitHub reads as conflicting takes the conflict path unchanged, and nothing is rebased while a human
drives the task. Any other merge failure, and a read that fails, counts as a failed merge attempt. The base can still move in the seconds between that read and the merge;
GitHub's "Require branches to be up to date before merging" branch protection closes that window
on the server, refusing the merge so the next sweep sees the branch as behind. A required human approval or
an outstanding reviewer is a visible, self-resuming wait, never a park; every other human waypoint
(Failed, a review park, a cap trip) still stops it exactly as it would an unflagged task. Nothing
about this changes the merge's own meaning: it is still the platform's one true-closeout moment.

**Pre-approval has three values, and the third one waits for a person.** `off` is the default.
`on` is what the paragraph above describes. `after-human-review` is the same automatic merge with
two more gates in front of it: at least one human reviewer must have been requested on the pull
request at some point, and every requested reviewer must have approved the current head. It exists
because plain pre-approval can merge before anybody has been asked to look at all, so a task can
now start pre-approved and still wait for whichever reviewers you end up adding. With nobody
requested it simply waits, and the board says so, naming you as the one who adds a reviewer or
flips the mode; flipping it to `on` is the emergency path and merges on the next sweep. Nothing in
hall9k names a reviewer and nothing in hall9k requests a review — reviewers are GitHub's business
and a human's — so what the platform stores is only your standing instruction about when to merge.

**The people a pull request is waiting on are named.** Wherever the last closeout observation
recorded logins, `h9k status` and `h9k task show` say whose review the merge is waiting on rather
than "waiting on human approval": the outstanding requested reviewers, whoever requested changes,
and — under `after-human-review` — which requested reviewers have not approved the current head.
On a task that is not pre-approved, the same reading changes the Delivered line from "the merge is
yours" to `awaiting review from <logins>` while any of that is true, and back again once none of it
is. Where nothing was recorded — a branch rule wanting an approval nobody has been asked for, or a
verdict whose author the last observation did not record — the line says the fact without inventing
a login for it, or a reason for the login's absence.

Depth: [TASK-MODEL.md §2.2](../TASK-MODEL.md), Decisions Log #18, #22, #62, #80, #81, #135, #150.

## Catching a node up

Nodes replicate their event streams to each other through the project's own ledger repository. The
ordinary case is live: a node queues the project-scoped events it appends and its peers apply them
on their next message sweep. Everything below is about the other case, history a node does not
have, and the point is that a node's own state decides which of three mechanisms applies to it.

**A brand-new node bootstraps.** The first time a node's sweep finds no applied history at all for
a project, and knows of at least one peer, it asks a ranked peer for everything: the voucher who
invited it first, then owner-role members, then any member. This is automatic, it fires once, and
the gate is strict — it means *nothing at all*, not "less than I expected". A node that has already
applied a single event, or added a task of its own, has left this state for good.

**Any node gap-fills.** When a peer's outbox has content past a numeric hole this node cannot read
across — a squash on the sender's side, a lost push — the node asks other members for that sender's
own missing history, cascading to the next ranked candidate when one declines or goes quiet. Also
automatic, and it recurs whenever the hole is noticed again.

**Any node asks for a held tail's own genesis.** A replicated event whose stream has never started
here and which is not that stream's first event is held rather than applied, and replays the moment
some later envelope happens to carry the genesis. "Happens to" was the gap: nothing asked for it,
so a tail served without its head sat held until a human noticed the task missing from the board.
Now the sweep asks. A stream whose held records have outlived one sweep interval, and which has no
local stream behind them, gets one broadcast request for itself: at most ten new asks a sweep, one
ask per stream, with a cooldown after each so a decline or an answer that arrives still missing the
genesis does not re-arm the ask on the next tick. After three tries the node stops asking and says
so; the tail is still held and still replays if the genesis ever turns up, but a genesis nobody in
the fleet can serve does not become servable by being asked for a fourth time. This is the mechanism
that lets a freed or truncated stream finish on its own.

**The nodes of one owner's fleet reconcile with each other.** The nodes of one fleet are not peers in
the ordinary sense: every one of them is supposed to hold every fleet- and team-scoped event of
each project it registers, so that any one of them can answer a new teammate's bootstrap in full.
So on every sweep, for each node of this owner's own fleet that this node has no reconcile record
for, it asks that one node for everything it holds of the project. Addressed to that node alone,
never broadcast, because only that node's answer is of any use to this one. The node on the far end
asks back the moment it reads the request, so the pair settles in both directions with nobody
typing anything, and each side's own record is what stops a third ask. The exchange is recorded per
(peer, project) and `h9k status` shows it in progress or complete with its counts; `h9k project
reconcile <project>` runs it again by hand. An exchange that goes unanswered is asked once more and
then reported, and a peer that has since left the fleet has its record closed unanswered instead,
since nothing out there will answer it and the hand command only reaches the current fleet. A
sibling this node is already bootstrapping off waits its turn: the two are never in flight with the
same peer at once, and the reconcile is asked in full once that bootstrap closes.
The origin is concrete: on 2026-09-21 the Mac held
almost none of a shared project's history while the Windows node held all of it, and a bootstrap that
ranks one answerer had no way to notice.

**An established node pulls, or nothing happens.** A node that is none of the four above (not
brand-new, not looking at a hole, holding no stream's tail without its head, and already reconciled
with its own fleet) never asks for anything older on its own, and there is no state it can reach
that changes that. `h9k task pull <task-id>` asks every member for one stream by id; `h9k project pull <project>
--since <global-sequence|all>` asks for a whole project's history from a bound. `h9k task add
--from-issue` queues the first of those two by itself when the project's ledger names a task this
node does not hold. All three are broadcasts to the whole project rather than ranked cascades,
because a CLI command has no live trust chain or transport to rank peers from; all three queue an
envelope and stop, and the daemon's next sweep is what sends it.

**Why an explicit pull reaches further than a sweep does.** Each node records a replication
switch-on point when it first replicates anything, and nothing it appended before that point
travels on its own. That keeps a node's pre-replication back catalogue inert rather than flooding a
project the day it adopts replication — but it also means a task published before its node switched
on is unreachable by any open-ended mechanism, forever. So an ask that names what it wants, and only
such an ask, is served from below the answering node's switch-on point: one named stream, or a named
sequence bound. An ordinary flush and a gap-fill name nothing and both still stop there.
Naming is the rule rather than a human's hand being on it, which matters because the held-tail ask
above names one stream and comes from the sweep: it asks a peer to complete history that already
partly arrived here, which is the case the switch-on point was never meant to strand, and it can
reach exactly that one stream and nothing else. A fleet sibling's reconcile comes from the sweep too
and names a bound of zero, which is the whole of the answering node's own log. What earns it that
reach is not the naming on its own but who is asking: another node of the same fleet is entitled to
everything this one holds for the project, and withholding it is what split the fleet in the first
place. What never bends, however specific the ask or however closely related the asker: a
currently-private task
or idea is never served, and no node is ever handed its own history back. Answers apply by origin
event id, so a pull, or a reconcile, over streams a node already holds changes nothing.

**The other automatic ask that reaches just as far: a brand-new node's bootstrap.** A node joining a
project holds nothing of it, asks every peer once, and has nobody to type an explicit pull on its
behalf, so the bootstrap is answered from the start of the answering node's own log too, rather
than from its switch-on point. Where the held-tail ask gets there by naming one stream, the
bootstrap gets there by being asked only once. Without it, a member who joins today receives only
what each peer appended after it switched replication on: the tail of everything older, or nothing
at all. It is one answer per new node rather than a recurring cost, which is what tells it apart
from the gap-fill: that one is minted whenever a hole is noticed, on a node that already holds the
project's recent history, and it keeps the bound. The private and own-history exclusions apply to a
bootstrap exactly as they do to everything else.

**How a large answer is sent.** An answering node reads its log for one ask in pages of 1,000
events and, today, reads every page in one message sweep round, so a whole-history answer still
holds up the project's other members' reads and this node's other projects' flushes until it
finishes. The responder can stop after a set number of pages and pick the answer up again on the
next round from where it left off, with the sweep starting that next round at once unless the
project's push just failed, but that limit is off by default and nothing in the daemon turns it on
yet. Slicing is not safe until the asking side changes too. Between two slices an ordinary live
event for a stream the answer has only half delivered can arrive, from the answering node or from
any other member; it applies on top of the half-delivered stream and moves that stream's high-water
mark past the middle the next slice carries, and the asker then refuses that middle as out of order
for good. Slicing stays off until the asker holds such events back while an answer is still
arriving. A held tail is the one case already covered, behind a switch that is also off by
default: with it on, a tail held for a stream whose genesis arrives in an answer replays once that
answer's completion has arrived rather than at the end of the round that carried the genesis, and
each slice of the answer restarts the asker's five-minute wait before it gives up on the answer and
replays the tail anyway.

**What a pull cannot reach: a stream a node holds only the tail of.** A replicated event is
appended to the local stream, never inserted in front of what is already there. A task that was
open on its own node when that node switched replication on is exactly this shape elsewhere: the
ordinary flush shipped what happened after the switch-on point and nothing before it, so a peer
holds the tail with no `TaskAdded` under it. Applying the older half now would replay that stream
backwards and leave the task reading as it did the moment it was created, so the receiving node
refuses those events instead, and `h9k task pull` says so up front rather than queueing an ask that
can only be refused on arrival. The full history stays readable on the node that produced it. A
node holding one of those partial streams cannot pass it on either, in a bootstrap answer or any
other: nothing says which project a stream with no genesis under it belongs to, and the platform
forwards nothing on a guess, so a member joining this week receives the whole streams and none of
the partial ones.

What ends that wait is the daemon's own startup repair. It finds every local stream whose first
event is a replicated copy that is not its aggregate's genesis, across tasks, ideas, epics and
runs, reading the events rather than the documents they projected. Each such stream is put back the
way it would have been had this node never received anything for it: every replicated event is
held, the partially-applied documents and the dedupe rows go, and the stream id itself is released
so a real genesis can start it. A native event this node's own dispatcher appended onto the
phantom, along with the task lease a claim of it left behind, is dropped rather than held: replaying
a claim of a run that never started would only leave the task stuck again with nothing alive to
conclude it. Once the repair has run, `h9k task pull` reads the stream as absent and asks, and the
held tail replays in origin order behind the answer. A stream the repair cannot explain safely is
left exactly as it is and named in the daemon log with the reason.

**A pull brings the whole story, not just the stream you named.** An ask for a task's stream is
answered with that task's own run streams too, each whole — a run's stream id is not derivable from
its task's, so an answer carrying the task alone lands a finished task reading as Delivered with no
laps and no sessions, which is what happened to task 3727884f on 2026-09-21. And a task that lands
naming blocked-by or stacked-on ids whose streams are not here has each of those asked for
automatically, one request per missing dependency and the graph walked again as each one arrives,
so `h9k task queue` is never refused for a dependency the platform could have fetched.

`h9k status` shows every outstanding request while it stands, whichever mechanism minted it, and
names whose dependency an automatic one is fetching. A broadcast closes when a member answers it,
or when one says it holds nothing that matches — which means a re-run of the same pull asks again
rather than reporting an ask that already came back. A request genuinely still in flight is
reported as such, and `h9k task pull --again` is what closes it out and replaces it.

A request a decline closed inside the last day is listed too, naming the node that declined it and
when, so an ask that was refused reads differently from one still in flight. Under both, the pane
counts how many streams this node is holding the tail of and how many of those it has stopped
asking about. Every decline is recorded on the request by node and time, including the ones from
members that answered after the first decline had already closed it: one peer saying it holds
nothing reads very differently from all of them saying it.

Depth: [scope.md](scope.md), Decisions Log #236 and #260.

## The orchestrator's presence

An orchestrator window is a live process on one machine, and nothing else on the platform could
answer "is one actually up right now" until it started saying so itself. A window registers
(`h9k orchestrator register --project <name> --session <name> --pid <pid>`) as the first step of
its own start-up, and deregisters (`h9k orchestrator deregister`) when it closes or restarts —
the launch anchor both recipes generate runs both calls automatically, so an operator never types
either by hand. `h9k orchestrator status` and the `h9k status` header both print the identical
sentence: the live window's session name, agent CLI, process id and age, or "none live" with when
one was last shut down or lost.

**Liveness is checked against the process table, not trusted from the record.** A registration
says a window declared itself live at some point; the daemon's own presence sweep, and both CLI
surfaces on demand, ask the operating system whether that process id is still the one running —
so a terminal closed without a clean deregister reads as gone within one sweep interval rather
than forever. Checked by process id alone, which is why this works for any vendor's agent CLI, not
only Claude Code.

**Registering a second live window for the same project is refused by default**, naming the one
already registered; `--replace` takes over from it deliberately. Two windows driving one board
both dispatch against the same queue and both drain the same feed, and only the operator knows
whether the second terminal is the one they meant to use.

Presence is a fact about one machine: it never replicates to another node, the same way a process
table itself never could. It is what the feed courier below asks before ever spawning — a courier
that found nobody to deliver to would just be another kind of noise.

Depth: [PLAN.md §16](../PLAN.md), Decisions Log #237.

## The orchestrator feed

The three surfaces above answer "where does everything stand right now". The feed answers the
other question an orchestrator window opens with: **what happened while nobody was watching.**

`h9k orchestrator feed --project <name>` prints it — every event past this project's own cursor
that the project's interest filter admits, oldest first, grouped by task, each as one plain line
the feed's own table of event type to wording composes for it. `--drain` advances the cursor after
printing, so a window's start-up step takes what is new and leaves the next one a clean slate;
without it the same items come back, which is what makes a plain read safe to repeat. `--since
<time>` reads history from a point in time (`45m`, `6h`, `3d`, `2w`, or an instant) and never
touches the cursor, so a second window catching up cannot consume what the first has not read.

**It is not a second store.** An item is an event that is already on this node's own log, past a
per-project cursor, that a filter admits — so a sweep costs one query, nothing is buffered
anywhere, and nothing is lost by not reading the feed. There is exactly one truth about what
happened, and the feed is a way of reading it.

**The filter is one deterministic table from event type to level**, with no model anywhere in it:
an event lands in the same band on every node, apart from the exceptions described below. Three nested bands, each a superset
of the one before, set per project with
`h9k project set <name> --orchestrator-feed actionable|transitions|everything`:

| Level | What it carries |
|---|---|
| `actionable` | Only what somebody is owed: parks and disputes, gate and run failures, a merge that stays failed, daemon trouble, a reply to a pull request review you left, and any message from a person or another node's window. |
| `transitions` *(default)* | Everything `actionable` carries, plus the work's own movement: task state changes (published, working, delivered, done, failed, abandoned), ideas logged or updated, and claims or takeovers involving another node. |
| `everything` | Everything `transitions` carries, plus the machinery's own movement: a run's phase changes. |

A message from a person is admitted at **every** level, including the narrowest — a colleague or
another node's window asking something is never filtered out by a reading preference. The
daemon's own machine traffic (the JSON its claim reactors post to each other) is not a message
from a person and never appears, the same exclusion `h9k messages` already applies. A note's own
feed line is the one that opens with an id, because it is also the one the line cannot finish: the
body is quoted to a hundred and sixty characters, and the id in front of it is what
`h9k message show <id>` takes to print the rest. Every other line is about a task the group
heading already names.

An event type the table does not name is not in the feed at all. That is deliberate: the feed is
what an orchestrator would want to know, not a mirror of the log, so a new event type ships
silent and adding it is a decision somebody makes.

**A teammate's activity reaches the feed only when it concerns you.** A project shared with other
owners replicates their tasks' events onto this node, and the feed keeps out every replicated item
about a task your owner root may not act on, at every level, by the same rule `h9k status`
applies (the ownership rule the task commands use, plus a task your root has a take request pending
on; a task whose owner this node cannot resolve counts as a teammate's). Some kinds stay because
you are a party to them: a take request made by your root, a take refusal that names your node or
your owner, a holder release granted to your root or recorded by one of your own nodes handing the
task to someone else, and a forced takeover of a task your node was holding. Messages, root
rotations, ideas and anything not about a task are unchanged, and the cursor still moves past what
was left out.

**One entry's level depends on more than its type.** When another owner's root abandons or resolves
a task your owner root may act on, the item is shown at every level, `actionable` included, as an
urgent item that names who did it and gives the reason they recorded (or says none was recorded).
The same end made by one of your own fleet's nodes is not that: it keeps its ordinary place in
`transitions`.

Depth: [PLAN.md §16](../PLAN.md), Decisions Log #241.

## The feed courier

Presence answers whether a window is up; the feed answers what it missed. Neither one, on its
own, gets the news to a window that is already open — an orchestrator still had to think to ask.
The feed courier is what closes that loop: the daemon spawns a short-lived, cheap-model agent
that delivers a project's undrained feed items into its live orchestrator session and exits, so
no window ever has to poll for what happened.

**Four conditions gate every spawn**, checked once per project on a short sweep: the feed has
undrained items at that project's own level, an orchestrator is live for it on this node (the
presence section above), no courier for that project is already running, and a batching wait has
elapsed since the last one. The wait is what turns a burst of activity into one delivery instead
of many: it is zero once the feed has been quiet for ten minutes, and ramps up toward a ceiling —
`h9k project set <name> --courier-max-wait`, sixty seconds by default — the more recently
something new has landed. A park, a dispute, daemon trouble, a message from a person, or a reply to a review you left
dispatches at once regardless of that wait, as does another owner ending one of your tasks; a per-day spawn cap (five hundred by default) is the
last-resort guard against a genuine storm even of those, sitting behind the failure backoff below. A manual `h9k orchestrator feed --drain` holds a
short lease on the project's own cursor while it runs, and the courier never spawns into that
window.

**Repeated failures back off, and are visible.** A courier can fail for reasons nothing in the feed
shows: a window registered under a session name the mesh cannot resolve, a daemon and a window
running at different privilege levels, a session that ends without an outcome line. Respawning one
every minute until the day cap is spent would cost real money and say nothing, so each project
keeps a failure streak. After *n* failed couriers in a row the wait before the next is
`min(base x 2^(n-1), ceiling)`, where the base is the project's courier max wait but never less
than sixty seconds (so a max wait of zero no longer lets a failing project respawn on every ten
second sweep tick) and the ceiling is `Hall9k__CourierFailureBackoffCeiling`, thirty minutes by
default and never less than the base. At the defaults the waits run one, two, four, eight and
sixteen minutes and then thirty, so a project that never delivers spends about fifty couriers a
day rather than the five hundred the cap allows. Every failure counts, whatever its reason: a
failed marker, a timeout, a session that ended without an outcome line, or a daemon error. During a
streak the ordinary quiet-based ramp never applies, since it would fall to zero as the stuck item
aged.

The streak lives in the daemon's database, one small document per project, so a daemon restart or
`h9k update --restart` does not lose it and the CLI describes it without needing the daemon's
options. It resets to zero when a courier delivers, and when an orchestrator registers for the
project with a launch time newer than the registration its last failed courier took its address
from, so a window that registers while a failing courier is still in flight resets it too. A register from the same process
with the same session name and CLI appends nothing and so resets nothing; one that changes the
session name or the CLI, a new window, or a `--replace` appends a new launch and does reset it,
because the address the couriers deliver to has changed. A courier the daemon itself ended, stopped
at shutdown or adopted as stranded after a crash, neither counts toward the streak nor resets it,
but it holds the next spawn off for one step from its own completion, so nothing spawns at once
after a restart. A registration reset clears the failures and keeps that hold at one base wait,
whether the window registered before the ending was recorded or after it. The first sweep tick after the daemon starts then pulls the next attempt in to no
later than that tick plus the base wait, leaving the count alone: a restart that fixed the cause is
confirmed within about a minute, and a crash loop still gets at most one courier per restart.

An urgent item gets one early attempt through the backoff. If it is newer than anything a failed
courier of the streak carried, it may spawn a courier at any step once at least the base wait has
passed since the last courier completed. That attempt does not reset the doubling: if it fails the
next wait is the next step up, and since that courier carried the item it gets no second bypass, so
a burst of urgent items spawns at most one courier per base interval. With no streak running,
urgent items bypass the wait exactly as before.

**On Windows, an elevated window under a non-elevated daemon gets no courier at all.** An elevated
Claude window creates its named pipe with the elevated token's default DACL, which grants write
access only to Administrators and SYSTEM. A non-elevated daemon's filtered token holds
Administrators as deny-only, so a courier it spawns cannot open that pipe, and Claude Code's
`ListAgents` silently drops a peer it cannot open: the courier reports the window unreachable, and
it would every minute until the day cap ran out. The block runs one way only. An elevated daemon's
courier carries both Administrators and the user's own SID, so it can open a non-elevated window's
pipe, and two processes at the same level always reach each other. So on every sweep tick for a
project whose window is live, after the liveness, already-running, stranded-run adoption, and
manual-drain checks and before the streak's own reset and restart pull-in, the daemon compares the
window's token elevation with its own. Its own is read once at start; a window's is read once per
window process (pid and start time), since a token's elevation never changes while its process
lives. When the window is elevated and the daemon is not, the tick spawns nothing, spends none of
the day cap, skips the feed scan, and makes no reset or pull-in; those wait for the first tick that
is not blocked. A stranded run is still adopted on a blocked tick, since left open it would read as
in flight on `h9k status` and hide the block. The adoption writes what it always writes (its
daemon-ended hold, and the reset a newer window earns), and that hold simply runs out during the
block. The daemon logs the block once per window process, naming the project, the
session, the pid, and the fixes. Either token being unreadable (another account's process, say)
blocks nothing: the tick goes ahead and the backoff contains whatever fails. The fix is to put both
at the same level, whichever way: raise the daemon (`h9k daemon autostart enable --run-level
highest` from an elevated shell, then `h9k daemon stop` and `h9k daemon start`, or with no autostart
registered, `h9k daemon stop` and then `h9k daemon start` from an elevated shell),
or open the window without elevation. macOS and Linux have no such check.

Failure is visible in two places. The courier line of `h9k status` reads `failing`, with the
count, when the streak began, when the next try is, and the last reason (or `blocked` for an
elevation block); and `h9k doctor` has a courier section that warns on a streak of five or more, on
a spent day cap, on a window blocked by elevation, and on a feed item left undrained for over an
hour under a live window. Both are described in
[cli.md's Orchestrator windows](cli.md#orchestrator-windows).

**The courier's own prompt is deliberately small** — no recipe, no AGENTS.md, none of the
repository context an ordinary dispatch carries. It is the feed items exactly as `--drain` itself
would print them, plus one instruction: address the orchestrator's own registered session by name
through Claude Code's cross-session mesh (the `SendMessage` tool every headless session already
carries) and report back whether the send landed. Delivery is an adapter keyed off the
orchestrator's own registered CLI — Claude Code today, another vendor's CLI whenever one earns its
own adapter — and a project whose orchestrator runs under a CLI with no adapter simply keeps its
feed undrained, logged, rather than guessing at a mechanism nobody has described.

**The daemon drains the feed itself, never the courier.** The sequence to drain through is
captured before the courier is ever spawned, so an item that arrives mid-delivery is never
credited to a message that never carried it; once the courier reports delivery, the daemon
advances the cursor to that captured sequence. A session that fails, times out, or never reports
back leaves the cursor exactly where it stood, and the identical items are what the next courier
—or the next manual `--drain`— sees.

**It runs as a run with no task** — the seam a courier needed and no earlier role did, since
every other dispatched session is either a task's own build/review/fix work or, for card
publication, a task's own errand with no run of its own. A courier is neither: it belongs to a
project, not a task, so it opens its own stream and is recorded with its own model, its own
token spend, and its own outcome, folded into `h9k status`'s spend line the same as any other
role's. It is its own role in the model-by-role policy (`h9k config set --model-courier`); its
own field ships blank exactly like every other role's ("ask the platform default"),
but its *resolution* is the one deliberate exception — a blank courier bottoms out at
`claude-sonnet-5-5`, cheap by construction, rather than falling all the way through to the platform
default the way every other role's blank does. The lesson picker, the small session that chooses
which lessons a task's prompts carry, has no role of its own and resolves its model and effort exactly as the courier
does, so `--model-courier` and `--effort-courier` move it too.

Depth: [PLAN.md §16](../PLAN.md), Decisions Log #245.

## Owners, nodes, and connections

**Every node belongs to a human.** Not to an agent, not to a service. Whatever autonomy agents
gain, a person is responsible for every run their fleet performs, and the chain is queryable: this
pull request came from this run, on this node, belonging to this human.

An owner record exists even when there is exactly one, because "the user implied by context" is
not a record. Every domain id is a UUIDv7, so records born on different machines by different
people can coexist in one view without collision. No event stream or projection assumes a single
owner.

**Agents have no identity of their own.** They act as the owner's git and `gh` identity, and the
work is authored by the human: no bot accounts, no `Co-Authored-By` trailers. The audit trail
lives in Hall9k, not in commit cosmetics. Roles (reviewer, implementer, fix) are prompt templates
and tool policies, not accounts. The [review personas](#reviewing-a-pull-request-that-is-not-yours-personas)
a member declares are the same kind of thing: a lens chosen for a review, never an identity.

A **connection** is an external account this install can reach: provider, account, and a
*reference* to where the credential lives (`env:`, `keychain:`, `file:`). The secret itself never
reaches an event payload. Projects bind to a connection rather than to "the machine's GitHub".

Jira is a read-and-write connection with a compose/execute write path. The platform never authors a
card's *content*, because issue types, required fields, and routing rules are the organisation's
configuration: `h9k task push-to-jira` dispatches a session into the project's own repository
where its card-authoring skills live, and that session composes a payload but makes no Jira call
itself. It submits the payload through `h9k task write-jira`, which is the sole executor of every
Jira write (Decisions Log #102, #114): hall9k validates the payload, records the intent before
anything is sent, executes it against the Jira Cloud REST API with the same registered credential
the read side uses, and verifies by reading the item back.
Agent-facing commands are observation gates: `write-jira` and `h9k task link-jira` (for recording
a pre-existing card) both read the key back through Jira before recording anything, so an agent's
or an operator's claim is an argument that gets checked, never a fact that gets accepted.

**Queueing names an owner, not a node.** `h9k task queue <id>` puts the task in the
queue every node of its assignee's fleet reads from (Decisions Log #34), and the first free dispatcher
in that fleet claims it, wherever it runs, exactly as if only one node existed. `--node
<id-or-fragment>` on `queue` narrows that to one specific node of the owner's own fleet: only that node's
dispatcher claims it, and every other node of the fleet skips it, logging why once a sweep
rather than silently. Placement is advisory to dispatch alone — it never changes whose work the
task is, and it never touches the ledger holder a claim writes; it only narrows *which* node of the
fleet gets to claim it. The owner's fleet is the owner's own root node, the one whose
key established it in this project's ledger, plus every node currently vouched into it — the root
never needs `h9k node vouch` against itself, since the ledger already names its own node without
one. A node outside both sets is refused outright (`h9k node vouch` first), and `--node` with
nothing named clears an existing placement, handing the choice back to whichever node gets there
first.
Placement and the takeover levers agree by construction (idea 202383dc, items 4 and 5): a forced
`h9k task take --force` or a cooperative grant that moves an already-*placed* task rewrites the
placement to the taker's own node in the same event, so the node that just lost the task stops
trying to reclaim it without a second `h9k task assign --node` (or `queue --node`). A never-placed task stays unplaced
through either lever, keeping the automatic cross-node recovery it had before placement existed.

GitHub gets a write path of its own, because an issue's shape (title, body, labels) is uniform
enough for the platform to author deterministically, with no agent needed. A project's **backlog
policy** (`h9k project set --backlog none|github-issues|jira|linear`) decides how every published task is
tracked: `github-issues` has `h9k task publish` run `gh issue create` itself and record the result
through `h9k task link-issue`, the same observation-gate pattern `link-jira` uses; `linear` creates
the issue in the project's bound Linear team from the publishing install and records it through
`h9k task link-linear`; `jira` makes the same publication request `push-to-jira` does. Every
tracking policy gates the publish itself first: a
draft with no linked item yet, and no publication already pending, is refused until a human or
orchestrator links what a search of the tracker found (`h9k task link-issue`, `link-jira`, or
`link-linear`), attests none exists with
`h9k task publish <id> --no-existing-item`, or attests that this task should skip tracking
altogether with `h9k task publish <id> --untracked` — for internal chores and platform tasks that
should not pollute a team's tracker — so the platform never mints a duplicate from a search it
cannot perform itself. The two attestations say opposite things and are refused together as
contradictory; `--untracked` on a project with backlog policy `none`, or any policy this build
doesn't recognize, is refused as meaningless; and `--untracked` on a task with a publication
request already outstanding (`h9k task push-to-jira`, run by hand while still a Draft) is refused
too, since that session mints its card regardless of the flag.

Depth: [PLAN.md §6.2, §6.6, §10](../PLAN.md), Decisions Log #65, #95, #96, #97.

## Identity, fleet, and team

Everything above describes one node, one machine with its own database. Two facts push past that.
A person usually has more than one machine, and a project usually has more than one person. This
section is how Hall9k stays one system across both, with no server in the middle: each node proves
who it is with a signing key, the people and machines a project trusts are recorded in files on the
project's own git remote, and a task always has exactly one node that holds it.

Four words carry the whole model, and this page uses each in exactly one sense:

- A **node** is one machine's install: one `h9k`, one `h9kd`, one database.
- An **owner** is the human a node belongs to. An owner's identity is one **root**, defined below.
- An owner's **fleet** is the owner's own nodes, and only those. When the docs say fleet they mean
  "the machines of one person", never "everybody on the project".
- A project's **team** is its members, each of whom brings their own fleet.

**Every node has a signing key.** The first time a command needs to sign something, usually
`h9k project add` running `h9k project join` behind it, the node generates an ed25519 key with
`ssh-keygen` under `~/.hall9k/keys/<node-id>/id_ed25519` and never generates another. The private
key file is readable by your account alone (mode 0600 on macOS and Linux), it is never written to a
project's ledger or to an event, and it is a secret of the same class as `credentials/`. What the
platform publishes is the public half, and a **fingerprint** of it: the lowercase hex SHA-256 of the
key, sixty-four characters, chosen over OpenSSH's own fingerprint format because that format's `/`
and `+` cannot appear in a git ref name and this one has to. Every write a node makes to the
project's ledger is a git commit signed with that key, so any other node can check who wrote it.

**An owner is one root.** The first node to join a project that has no owner yet establishes a
**root**: it writes `owners/<fingerprint>/root.yaml`, using its own key, and that fingerprint
becomes the owner id everywhere in Hall9k, which is why `h9k owner show` prints a long hex string
as the owner's id and `--to owner:<fingerprint>` takes the same string. The node whose key
established the root is the owner's **root node**. The root has no separate vouch entry, since it is
what vouches for everything else, so it counts as a member of the fleet without one.

**The fleet is the root node plus every node vouched into it.** Adding a second machine of your own
is a **vouch**: `h9k node vouch <node-id>`, run on a node already in the fleet, writes the new
node's id and public key into `owners/<root>/nodes/<node-id>.yaml` on every non-archived project you
are registered to, and any node already in the fleet may still do this: peer vouching keeps
working. `h9k node revoke <node-id>` writes `owners/<root>/revoked/<node-id>.yaml` instead, and
whichever of the two came latest, in the order of the ref's own commits, wins, so vouching again
undoes a revocation made by mistake. Revoking, unlike vouching, is root-only: it takes one of the
owner's own live root keys, never merely a node the fleet already trusts, so a compromised fleet
node can never revoke its own peers; the command refuses before it pushes anything when this
node's own key is not one. Because trust is recomputed at every read rather than remembered, a
revocation reaches every other node the next time it reads the ledger.

**An owner's root authority is a ranked set of keys, recoverable by succession, not by backup.**
Losing the one machine that holds the root key does not have to mean losing the project: a vouched
node can be promoted to stand in for the root, deliberately and loudly, never automatically and never
because the original went quiet. The root writes a **successor** record for a vouched node,
`owners/<root>/successors/<node-id>.yaml`, naming the exact key already vouched for it, since in
Hall9k the root key already is the root node's own signing key and a separate heir keypair would just
sit next to it, exposed by the identical compromise. A listed successor promotes itself with
**`h9k owner promote`**, run on the surviving node, which writes a **rotation**,
`owners/<root>/rotations/<n>.yaml`, naming the key it supersedes; once that record
lands, the promoted key (**K1**) is live alongside the original (**K0**) rather than replacing it, and
an earlier key always outranks a later one, so K0 can revoke K1's succession
(`owners/<root>/revoked-successors/<node-id>.yaml`) but K1 can never revoke K0's. Every write K0 ever
signed keeps verifying after a rotation, because "the root's own key" now means any key in this ranked
set, not whichever one is newest. Trust here is recomputed at every read, the identical rule an
ordinary fleet revoke already follows, so revoking K1's own rank also voids every write K1 ever
signed while it was live, before the revocation included, not merely membership going forward from
it. That is a deliberate departure from treating a once-promoted key as permanently trustworthy: the
read has no way to tell a legitimate write from one made after the key was actually compromised, so
it trusts neither once the rank is gone, and a later re-promotion of the same node restores them,
the same as an ordinary re-vouch. Because the ledger only ever moves forward on a push that cannot be
forced, the first rotation to actually land wins, and a second one naming a key that rotation already
superseded is simply stale. `h9k project members` and `h9k status` name each node's own succession
state (`(root)` marks the node holding the owner's original root key), and say "no successor" outright for an owner with a single node, the plainest way to see that
there is nothing here to recover with yet. What this does not fix: a compromised K0 cannot be
recovered by succession, since it outranks everything under it by design; an owner with one node has
no heir until a second one is vouched and listed; and an owner whose only surviving heir is itself
compromised stays hijacked. The floor there is a member re-inviting you in with a fresh root, which
for a single-owner project means starting a new ledger, since a project's own genesis is spent once.

`h9k owner promote` writes the rotation into every non-archived project the owner is registered to,
computing the key it supersedes separately in each: a re-run is idempotent, writing only to
whichever project has not caught up yet and reporting the rest as already rotated. Before any of
that it prints exactly which projects it will write to, the key each write supersedes, and that an
earlier key still outranks the new one and can undo it, then asks to confirm; it refuses outright
when the session has no terminal to ask on and `--yes` was not given. Read that refusal as friction,
not protection: a pty (`script -q /dev/null`, `expect`) fakes a terminal just as easily as a real
one, and any process running as this account can already sign a rotation by hand with `ssh-keygen`
and `git`, no `h9k` involved at all. The private key file's own `0600` permission (readable only by
this account) is the actual boundary; the confirmation exists so a human does not promote a node by
accident, not to stop one who already controls the account. The rotation is loud everywhere it
lands: every node reading that project's ledger names it on its next sweep, both in `h9k status`
("root key rotated by node `<id>`", or "rotation by node `<id>` revoked by an earlier root key (node
`<id>`)" once an earlier key undoes it) and in the orchestrator feed. A fan-out stuck partway prints
"rotation missing in `<project>`" on the promoting node's own `h9k status`, with the exact command
to re-run.

**A project's members have one of two roles.** Membership is one file per person, at
`members/<root-fingerprint>.yaml` on `refs/hall9k/ledger/members`, and the role in it is `owner` or
`member`, with nothing in between. The first join on a project writes the genesis entry, and it is
unconditionally an owner. An owner-role member's own live root key (never merely a node vouched
into that owner's fleet) may mint member invites, remove a member (`h9k project member remove
<project> <fingerprint>`, which deletes the file rather than marking it) and can never remove the
last owner, or reaffirm one (`h9k project member reaffirm <project> <fingerprint>`, a root-signed
rewrite of the same file that bumps `issued_at` without changing role, for re-landing a member file
whose last write was signed by a node that is now merely vouched). A members-ref write is judged
against the owner's own live root-key set at read time, never a snapshot of who signed it or when,
so a member file a now-merely-vouched node once wrote stops being authorized the moment that is
true, and only a fresh root-signed write (an ordinary same-role re-invite, if it changes nothing,
or `member reaffirm`, if it does not) brings it current again. `h9k project members <project>`
lists what the ledger shows right now, recomputed on every run rather than cached: each root fingerprint (with the newest
display name declared across that root's own nodes underneath, when one is declared: a label
only, set per project or as a machine's own default with `h9k owner set --display-name` — a
per-machine setting, since owner settings never leave the node that set them, written from there
into the effective project's own node file, which this listing reads back — never
part of any trust or cross-check decision), the GitHub account
or accounts that root's nodes declare for themselves (`unknown` when none does), the role, that
root's fleet, and how each declared account stands against the repository's collaborators
(`declared, push confirmed`, `declared, read only`, `declared, not a collaborator`, or `declared,
unchecked here`). A member who
is not an owner can do everything a member's own work needs and cannot change who else is on the
team. A project also has its own generated **project key** (a twenty-six-character ULID written into
the genesis entry, deliberately not derived from anyone's fingerprint), and a project whose ledger
predates that key gets one, once, from `h9k project assign-key`.

**The display name also carries into the orchestrator feed, the feed courier, the message
commands, `h9k status`, the task commands, and `h9k learning show`.** A line that names another
member (the feed's received-message line and its claim, takeover, take-request, refusal, and
released-to-node lines; the courier's own delivered text, which is the identical feed lines
verbatim; `h9k message show`'s From line; `h9k message handle`'s confirmation; the Sender column of
`h9k messages`; `h9k status`'s cooperative-take and catch-up lines; `h9k task show`'s holder,
assignee, handoff-note author, taken-over, take-request, and take-granted lines; `h9k task take`,
`h9k task grant`, and `h9k task refuse`'s own output; and `h9k learning show`'s recorder for a
lesson scoped to a project) names them by this label rather than by a bare fingerprint or node id.
It is the name this node currently knows: a change a member makes
reaches every other node's own copy within one message sweep of it landing on this node's own
ledger read, and only while that node's own daemon is running: a CLI reading it with the daemon
stopped keeps the last name the daemon last swept. A node of this machine's own owner is never
labelled this way; a line about your own node shows its id alone, since it already reads as "me". A
node the projection does not currently know a member for — one revoked out of every fleet, or a
member removed from the project — falls back the same way these lines always have, to the bare id
or the fingerprint's own short form. Trust-bearing output is unaffected by any of this: `h9k project
members`, `h9k owner show`, `h9k status`'s own identity, unverifiable-write, and ignored-sender
lines, `h9k node vouch`/`revoke`, `h9k project member remove`, and `h9k task take`'s own
ledger-override verdict keep printing the fingerprint exactly as they always have, never a name in
its place.

**Invites are how anyone new is admitted, and the secret never touches the ledger.** There are two.
`h9k node invite` is for another machine of yours: it prints a secret once and records only the
secret's hash, in `owners/<root>/invites/<invite-id>.yaml` on every non-archived project you belong
to. `h9k project invite <project> [--role owner|member]` is for another person: the same, in one
project, refused unless your root is an owner there, and the new member's role is `member` unless
you say otherwise. Both expire after 72 hours by default (`h9k config set --invite-expiry-hours`)
and both are single use. The person on the other end runs `h9k project join <project> --invite
<secret>` (or `--invite -` to read the secret from stdin instead of passing it on the command
line, keeping it out of shell history), which writes an HMAC of the secret and their own key
fingerprint into their own node file as proof that they hold the secret, and then nobody has to do
anything else: the daemon on the node that minted the invite notices the proof on its next invite
sweep (every twenty seconds by default), checks that the node file's own commit is signed by the
very key it carries, vouches the node in or adds the member, and marks the invite spent. A second
node that later proves the same, now-spent secret is told it is spent rather than left silent. A
newcomer who registers a project somebody else already owns does not need to know any of this up
front. `h9k project add`
registers it locally, writes nothing to the remote, names the owner, and asks for an invite,
straight away in a terminal or by printing the exact command to run once you have one.

**Each node declares its own GitHub account, and GitHub says whether that account may push.** Registration reads the
GitHub account `gh` is signed in as, and `h9k project add` refuses when there is none, because
a Jira connection tracks cards and says nothing about who may write to a repository. Joining
additionally checks, before it generates a key or writes a byte, that the account can push to the
project's repository, since a node cannot write a ledger ref it has no push access to. The same
round trip records this install's own role and, when that role includes push, the repository's
collaborators, as read-only observations in the local database. Hall9k never calls a GitHub endpoint
that would change a permission. The ledger does record which account a node says it is: each node
writes its own GitHub login and numeric account id into its own `node.yaml` as a self-declared
claim, signed by that node's own key, and a declaration counts only when the newest commit on that
file is signed by the very key the file names, so nobody with push can put a login in someone else's
node file. A declaration is a claim and not proof that the person behind the key controls the
account, which is the difference between *declared* and *verified*: the trust between people is
still the invite, and a verified pairing (for example through a key registered on the GitHub
account) is designed but not built. What `h9k project members` adds is a cross-check of each
declared account against a freshly read collaborator roster, matching on the account id first and
the login second. The roster is re-read through `gh` when it answers, and the stored copy is used,
with its date printed under the table, when it does not. An install whose own account cannot push
holds no roster and says `declared, unchecked here`.

**The ledger is a set of refs on the project's own remote.** Nothing here needs a Hall9k server,
because your git host already carries the project. Hall9k adds refs under `refs/hall9k/` to the
same `origin` your branches live on. They are not branches, nothing merges them, an ordinary `git
clone` or `git fetch` does not bring them down, and every one of them is signed, plain text, and
readable by anyone who can read the repository:

| Ref | What it holds | Who writes it |
|---|---|---|
| `refs/hall9k/ledger/owners/<fingerprint>` | An owner's `root.yaml`, and under it the vouches, revocations, carried vouches, invites, successors, rotations, and revoked-successors | The owner's own nodes |
| `refs/hall9k/ledger/nodes/<node-id>` | One node's own file, announcing its id, its public key, and the owner it claims | That node alone |
| `refs/hall9k/ledger/members` | One file per member, with the role | Owner-role members, and the invite sweep |
| `refs/hall9k/ledger/records` | One `records/<task-id>.yaml` per task: its contract, its state, and who holds it | The node that publishes the task, and the node that holds it |
| `refs/hall9k/ledger/prompt-addenda` | The project's prompt addenda | The daemon only |
| `refs/hall9k/ledger/run-skill` | The project's run skill | The daemon only |
| `refs/hall9k/messages/<node-id>` | One node's outbox: numbered message envelopes | That node alone, one writer per outbox |

Messages are how nodes talk to each other, and events ride them. `h9k message send` queues a note
addressed to `node:<node-id>`, to `owner:<fingerprint>`, or to `project`; the daemon's message sweep
pushes it to the sender's outbox ref on a jittered cadence (15 to 25 seconds while there is
something to send or read, 30 to 45 when idle, both adjustable with `h9k config set
--message-poll-*`), and every other node reads the outboxes it is entitled to on its own sweep.
A receiver accepts a message only from a sender whose key is currently trusted for that exact node
id in this project, and records what it ignored. Messages are signed and not encrypted, so a
`fleet`-scoped item's text is addressed to your fleet but readable on the remote by anyone who can
read the repository (see [Replication scopes](#replication-scopes)). A sender rewrites its own outbox
as a fresh commit that drops what it already sent beyond the retention window (48 hours by default,
`Hall9k__MessageRetention`), which is why a node that was away longer asks for its missing history
instead of reading it, as [Catching a node up](#catching-a-node-up) describes. This is also why "the
database is the bus" is true only inside one node: across nodes, the bus is these refs.

**Trust is recomputed on every read.** A node never remembers who is trusted; it reads the owner
refs and the members ref and replays them, oldest first, accepting each vouch or membership write
only if its signer was already trusted when the replay reached it. A stranger who pushes a
self-consistent root and node file to the repository is simply not a member, so everything they
wrote is ignored, recorded rather than silently dropped, and reported: `h9k project members` prints
an "Unverifiable writes ignored" block and `h9k status` names each one.

**A rewind or a side merge over a ledger ref is refused, not silently replayed (idea 6be68ee2).**
Git gives push access no finer lock than the ref itself, so a repository collaborator can still
force-push over a ledger ref, or land a merge whose first parent is an old tip and second parent the
current one (a plain fast-forward to origin, but a shape a replay's own mainline walk never sees
past the old line). Every fetch of a ledger ref (every one except a node's own outbox, which is
squashed and force-pushed with a lease by design) is checked against the last tip this node itself
verified, kept in a local-only ref beside the live one, before either ref moves: a rewind or that
side-merge shape is refused, the node keeps reading its own verified tip, and the refusal is named in
`h9k status` with the repair command to push the verified tip forward again. The
next ordinary write to that ref heals a pure rewind on its own; a genuinely divergent history still
fails the push, and reconciling it (or accepting a legitimate owner rewrite, such as purging a leaked
secret) is a human decision.

**A node can carry a vouch into a project the root has never touched.** A node already vouched under
your root on one project can join a brand-new project's ledger with no `--owner` and no `--invite`:
`h9k project join <new-project> [--from-project <source>]` writes the root file and a bundle
carrying the source vouch and the signed commits behind it, which every other node verifies offline
without fetching the source project. It is refused when no source vouch exists, when the node's key
is revoked on the source, or when the new project already has a root for that owner.

**A task has one holder, and the ledger record says who.** Once a task is published, its record on
`refs/hall9k/ledger/records` carries a **holder**: the node currently responsible for it. A node
writes itself into the record before it claims the task, and if that write fails no run launches
(a fetch, push, or signing failure holds the claim and it retries on the next sweep). The holder is
cleared at true closeout, on `h9k task abandon`, when the holder's own run lease expires, when the
holder grants a take request, by the dispatch sweep when a task this node still holds is queued
for another node and nothing of it runs here (so a task moved off a node after a failure is
claimed by its new node without anyone running `h9k task release`), and by `h9k task release` in
any state but Claimed, typically in the window after a task's work is delivered but before its
pull request merges. A release that reaches a node after a different node has claimed the task
leaves the new holder in place. The holder is the truth about who has a task; the lease
described under [Leases](#leases) is how the holding node keeps its own claim honest, not how two
nodes decide between themselves. The write that sets a holder is conditional on the value the
writer just read, so two nodes racing for one task never both win, and the loser is told who did.
From any other node the task reads as `HeldElsewhere` in the Status column and in `h9k task show`,
which names the holding node and how long it has held the task, and `--state HeldElsewhere` or
`--state attention-heldelsewhere` selects them. The other node's dispatcher leaves the task alone,
and a task still waiting in the queue whose holder is another node says so in its facts line until
the holder clears. `h9k status` only counts held-elsewhere tasks in its header, since nothing about
them is asked of you. A task held by a teammate's node is a different case from one held by another
node of your own fleet: it is a teammate's task, and it leaves the board entirely unless `--everyone`
is passed.

**Asking for a task is `take`, and the holder's project decides how it answers.** `h9k task take
<id> --reason "..."` asks the holder. A task nobody holds has nothing to negotiate and is
claimed through the ordinary lock on this node's next dispatch sweep; a task this node already
holds says so; and a task another node holds gets a claim request sent to that node. The
project's take policy (`h9k project set <project> --take-policy auto|ask`) says how it answers.
Under `auto`, the default, the holder's node grants at once when no run of that task is live there,
releasing the holder and reassigning the task to the requester's owner so the requester's dispatch
claims it, and refuses, naming when the live run started, when one is. Under `ask` the request is
parked for the holder's person, who answers with `h9k task grant <id>`, or with `h9k task refuse <id>
--reason "..."` which tells the requester why. `grant` is refused while a run of the task is live on
the holder's node, under either policy, and names `h9k run kill` as the way to stop it first. Both
answers also wait while someone has an `h9k pr review` lap open on the task: the auto answer refuses
and `grant` is refused, naming the lap's run, until the reviewer delivers a verdict. A
request nobody answers within the project's take timeout (30 minutes, `h9k project set <project>
--take-timeout`) is not resolved for you: nothing expires, and the requester's `h9k status` and
`h9k task show` change their wording to name `--force` as the way on. Both sides see the request in
`h9k status` while it stands.

**Forcing it is a person's judgment about a node that has gone quiet.** `h9k task take <id> --force
--reason "..."` overrides the holder unilaterally, requires that your own root hold the owner role in
the project, and prints the evidence it has (who holds the task, since when, and how far this node
has read that node's outbox and as of when) before it acts, because Hall9k cannot tell "offline"
from "slow" and does not pretend to. It only works on a task that carries a ledger holder: an
interactive claim (`h9k task drive`) never writes one. Like the ledger write it makes, it is
conditional, so if two people force the same task at once the loser is told who got there first. If
the previous holder still has a live run, it is stopped the next time the takeover reaches that node
and recorded as superseded by takeover, never as a failure, with its transcript kept and no pull
request action following from it. The new holder resumes the old run's branch only if that run
pushed it. A branch that never left the other machine exists nowhere else, so the next run starts
clean from the base branch with none of that work in it.

**A handoff note travels with the task.** `h9k task handoff <id> --text "..."` (or `--file`), run on
the node that holds the task, leaves a note for whoever holds it next: what is done, what is half
done, what to watch. It is written into the task's record, shown by `h9k task show`, delivered as a
nudge (a message, never the note itself) to the project or, with `--to`, to one owner's fleet, and put
ahead of the agent's own context in the first run that resumes the task's branch on a new node. It
is capped at four thousand characters, and is for work still in flight, unlike the closeout handoff
a merge gives a dependent task.

**Placement chooses among the nodes of your fleet, and it never moves ownership.** `h9k task queue <id>
--node <node>` (and `h9k task assign <id> --node <node>` once the task is queued) narrows a task to one node of the owner's fleet:
only that node's dispatcher claims it, and the others stand down without a forced take. A node outside the fleet is refused (vouch
it first), and a bare `--node` clears the placement. A forced take or a grant that moves a placed task
rewrites the placement to the new holder in the same step.

**Scope decides how far an idea's or task's events travel.** `private` never leaves the node,
`fleet` reaches every node you run, and `team` reaches every member's fleet and cannot be narrowed
again. See [Replication scopes](#replication-scopes) for the rules.

**What a first session looks like.** On a fresh second machine you run `h9k install`, then `h9k
project add --name demo --repo-url <url>`. Because the ledger already names an owner, registration
stops at the invite. On the first machine, `h9k node invite` prints a secret. Back on the second, `h9k
project join demo --invite <secret>`, which also declares the second machine's GitHub login in its
node file, and within a minute or so, once the first machine's daemon
sweep has matched the proof, the new node is vouched into your fleet and `h9k project members demo`
on either machine shows it with the login it declared. A node that joined before declarations existed
declares its login once, after its first daemon start following the update, with no action from you. Adding a colleague is the same with `h9k project invite demo` instead, and they become a member
with their own root.

Depth: `h9k decide list` carries the decisions behind idea 202383dc, the distributed-team chain, and
[The distributed team](cli.md#the-distributed-team-identity-fleet-and-holding) in cli.md is the
command reference.

### Text a teammate's node sent you

Some free text rides along with a replicated event straight into a prompt: a retry reason
(`h9k task retry --reason`), a handback reason, a review park resolution (`h9k review resolve`), a
handoff note, and a blocker's closeout summary. On your own node that text is you, so it keeps its
heading ("Operator guidance", "Why they handed it back"). When your node received it from another
owner's node it is neither guidance nor a verdict, and the prompt says so: it appears under its own
heading as "a note from" the sender's owner (the GitHub account their fleet declared, else a short
root fingerprint, plus the node's short id, or "an owner not verified" when the chain cannot place
the node), inside a code fence a backtick run in the text cannot close, and cut to 500 characters
when it is a reason or a verdict. A handoff note and a blocker's summary are fenced but never cut,
because their value is their length. A review park resolution is judged everywhere it reaches a
prompt: the findings a fix session is handed, the guidance a rebase-recovery or settling-gate repair
session is handed (each under a heading that says the note is not your decision), and the settled
rulings a review pass is shown, where a teammate's resolution is listed apart as a note and never
counts as a ruling of yours, and the "what the author's own run already settled" section of the
`h9k pr review` briefing, where it is listed apart from the calls your own human made. A
human-directed interaction (`h9k task log-interaction --human-directed`) a teammate's node replicated
is treated the same way: the review pass lists it under its own heading and the briefing lists it
apart, each time labelled, with its party, summary and reason each cut to 500 characters and fenced,
and never as a standing instruction from your human.

The test is the **verified sender**, the node that delivered the event to this one and that this
node's own inbox recorded, checked against your owner's fleet on the project's ledger chain. It is
never a field the author wrote into the event (`RetriedByOwnerId`, `HandedBackByOwnerId`, the
handoff's author node), which the sender chose. Native text and text from another of your own nodes
stays unfenced. When the fleet cannot be read, replicated text is fenced (fail closed), and so is a
record a teammate forwarded in a catch-up answer even if it began on one of your own nodes, since
the teammate is what delivered it. The reverse holds too: a catch-up answer serves what a node has
applied as well as what it wrote, so a teammate's note that one of your nodes relays to another
still reads as the teammate's, because the node it says it began on has to be in your fleet as well. A task's own objective, criteria, and context from a teammate
are the instruction and are not fenced; who may create or revise them is a separate question.

## Replication scopes

Every idea and every task carries a **replication scope**: how far its own events travel across
the fleet of nodes an owner runs and the team of members a project has.

- **Private** — never leaves this node. The old `set-private on` flag, still available as an
  alias.
- **Fleet** — addressed to that owner's own root identity the same way an invite proof already is,
  so no OTHER project member's node ever applies it: it never appears on another member's board,
  feed, or status, and it is this scope's own delivery and application guarantee, not a
  confidentiality one. This is the resting scope for a fresh idea or a fresh draft: an owner can
  work something alone or within their own fleet before it is ready for the team. On a project
  whose ledger is a shared git repository, the envelope itself is still a signed, unencrypted blob
  on that shared repository's own `refs/hall9k/messages/<node>` ref (`GitLedgerMessageTransport`
  signs, it does not encrypt) — every project member CAN read a fleet item's own text straight off
  that ref with plain git plumbing, even though no build here ever applies or displays it to them
  (independent pre-PR review, cycle 3, conformance lens, medium).
- **Team** — reaches every project member's own fleet. One-way: once a scope reaches team, no
  command can narrow it back down, because another member may already hold a copy and there is no
  message that un-sends what they already have.

**Defaults.** A newly captured idea and a freshly added draft task both start at fleet scope.
Publishing a task (`h9k task publish`) always sets team scope, unconditionally — a published task
is the door a task reaches the team through with no separate command needed. An idea has no such
automatic door: it reaches the team only on the explicit word below. An item that existed before
this feature keeps the effective scope it already had — team if it was already shared (not
marked private), private if it was.

**Setting it directly.** `h9k idea scope <id> <private|fleet|team>` and `h9k task scope <id>
<private|fleet|team>` set the scope as a recorded event naming who and when, refused if the item
is already at that scope or already team and asked to go narrower.

**Sharing.** `h9k idea share <id>` and `h9k task share <id>` are sugar for setting team scope —
the one door onto team an idea has, and the door that lets a task's draft reach the team before it
is ready to publish (useful when a draft needs a teammate's eyes for approval). Both work on an
item in any state, a draft included.

A scope change re-sends the item's whole history at its new, wider scope, so a teammate who was
never addressed before receives it whole rather than only whatever happens from that point on.

Depth: [PLAN.md §16](../PLAN.md) (idea 202383dc's own replication scaffolding; idea 8c5993c5, Decisions Log #240).
