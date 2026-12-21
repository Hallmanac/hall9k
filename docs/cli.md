# The `h9k` command surface

**The `--help` tree is the reference, and this page is the map.** Nothing here reproduces an
option's full description, on purpose: a duplicated one goes stale, and the copy in the terminal is
the one that is true. What the page does is name every command and every flag the tree prints, with
a sentence on what it is for, so that the map has no gaps against the territory.

```bash
h9k --help
h9k task --help
h9k task publish --help
```

- [Why help is the source of truth](#why-help-is-the-source-of-truth)
- [The map](#the-map)
- [Identifiers](#identifiers)
- [When a command line is wrong](#when-a-command-line-is-wrong)
- [Exit codes](#exit-codes)
- [Calling h9k from an agent](#calling-h9k-from-an-agent)

---

## Why help is the source of truth

The tree lives in one place, `src/Hall9k.Cli/Infrastructure/CliCommandTree.cs`, and it is treated
as a first-class interface rather than a by-product of `Main`. Every command carries a
description written in the domain language, and every command carries at least one worked
example that is a real invocation.

That is enforced, not aspirational. `CommandTreeHelpTests` walks the shipped tree and fails the
build when a command has no description, has no example, has an example that does not invoke the
command it documents, or has an example with unbalanced quotes. Descriptions cite the decision
that produced the behaviour (`PLAN.md §4`, `Decisions Log #34`), so the help teaches rather than
labels.

There is a second reason the examples have to be real: they are what a caller who got the
invocation wrong reads back. A command line that never reaches a command is answered with the
failure plus that command's own help, so one bad invocation costs one command rather than a
search.

For an agent, this means: **read the help rather than guessing at a flag.**

## The map

One line per branch. Ask `--help` for the rest.

### The daily loop

| Command | What it is for |
|---|---|
| `h9k status` | The attention pane: what needs you, what has gone quiet, what is running. Bounded on purpose. Beneath the spend lines it prints a throughput block for the current spend period — tasks merged, median and p90 claim-to-merge, first-pass merge share, laps per merged task, and the share of task time spent queued or waiting on a human — so speed and efficiency read in the same glance as cost. Under five merged tasks it prints the count and says there are too few to summarize rather than a median of two. The same block says who ran the period's phases: the share of build, gate, review-cycle, pull-request-open and closeout phases that a person ran by hand, that were delegated to an agent, that ran automatically, or that an override skipped, counted against the period's total phase count rather than averaged from each task's own percentage. When more than one owner held claims in the period it adds a line for your own phases, keyed by this node's owner root, and it never prints another owner's figures; your line holds back its shares under five merged tasks of yours, as the block does. Each queued row also says how long it has waited for its present slot, and the queued section's own heading carries the period's total queue time. It shows your own work: a task is yours when this node's owner root may act on it, by the same rule the task commands refuse another owner's task with, or when it is waiting on a take you asked for. A teammate's task, and one whose owner root this node cannot resolve, is counted in no band, and the header says once how many rows it is holding back; `--everyone` lists them as a Teammates band of their own, naming each owner and showing only the state and the objective, never a cause, phase or next step written in the owner's voice. Each teammate row also names the node holding the task: its holder, the node a now-speed review's run is on, or the node the task is placed on, whether it is queued or has moved on. A task neither held nor placed says so, rather than naming a guessed node. A pr-review task a teammate offered you (`h9k task grant --to`) gets an "Offered to you" line naming the task, the teammate who offered it, and their reason, with the `h9k task take` that moves it to you. A review request or mention row names its covering task only when that task is yours. When your own entry in a project's member labels has neither a display name nor a declared login, and the project has another member, it prints one line saying teammates see you as a fingerprint and naming `h9k owner set --display-name`. |
| `h9k task show <id>` | One task in full: contract, dependencies, external reference, conversation, its own passage in time (how long it queued, built, sat in gates, cycled through review, waited on a human, and waited for its merge, plus lap, cycle, and session counts), one row saying who ran each phase (by hand, delegated to an agent, automatic, or skipped by an override, with consecutive phases of one class read together, for example "Build and gates by hand; review cycles 1 and 2 automatic; PR opened by hand (skip to PR); closeout automatic after pr resolve"; a hand fix inside an automatic review cycle and a hand-off back to the platform are named, and a pr-review task gets no such row), every run and its outcome, each run's own gate wall-clock durations, a flag when one materially exceeds the project's recent recorded average for that gate, and each run's own worktree path, branch and live agent sessions, and the task's lesson pick when it has one (the mode, the outcome, the lessons picked and the ones newest-first would have carried, how many were eligible, how many ids the answer named that stood for nothing, the model, and how long the session took). The second command of any investigation. A teammate's task is shown as theirs: it names its owner and carries its state, objective, acceptance criteria, dependencies and runs, but no cause, phase or next step, which are the owner's to read. Its Node row names the node holding it, the node its now-speed run is on, or the node the task is placed on, whether it is queued or has moved on, and says when it is neither held nor placed. Your own task shows the same row while a node holds it or a review's now-speed claim is still live (Claimed or NeedsHuman) |
| `h9k task next <id>` | Where one task stands, who moves next (you, the platform, a running agent, or GitHub), and the exact command or commands that move it, computed from the platform's own records with no agent call. It is read-only and prints plain text. It composes the row `h9k status` shows, so the lever on a needs-you row is the same text on both screens, and it prints the next step `h9k task show` prints for a task that has not run yet, including the three exits from Failed. For a run in the review loop it names the next review step; at an interactive park it lists that boundary's choices; for a task whose pull request is open it states the run state closeout last recorded, with the threads, checks, or conflict that state carries, and when it was recorded (closeout records a change, not every poll). A teammate's task names its owner and no command. A session started by `h9k task drive` runs it before every move |
| `h9k logs <id>` | A run's transcript, rendered from its stream-json (`--raw` for the stream-json itself, and `--run <run-id>` for an earlier run than the task's latest). The log dive `h9k status` is meant to save you. A person's command: it is refused inside any dispatched session, review or not, because a session's transcript can carry task notes (see [Task notes](#task-notes)). |

### Ideas: capture and discovery

`h9k idea add | list | show | revise | move | assign | unassign | promote | conclude | archive | scope | share | set-private`

Capture is one command with one argument and an optional project. Revision has no ceremony,
because nothing dispatches from an idea and there is no promise an edit could break. There is no
single graduation ceremony: `h9k task add --from-idea <id> --objective "…"` cuts a draft task from
an idea through the ordinary add door, and invoked repeatedly one idea fans out into any number of
them — each cut needing its own objective and requiring a project, supplied on the cut or already
assigned to the idea. `promote` survives as sugar over cutting exactly one task (the note's first
sentence becomes the objective) and concluding in the same breath. Cutting a task never ends the
idea; only an explicit `conclude` (something came of discovery) or `archive` (nothing did) does,
each with its own required `--reason`. `h9k idea list` shows twenty rows, newest first, and
`--limit <N>` changes that; `--unassigned` shows only the ideas that have no project yet, the ones
still deciding where they belong, which says nothing about who holds an idea: the Assigned column
appears whenever a listed idea has an assignee.

**An idea can carry a tracker link.** `h9k idea add --from-linear <identifier-or-url> --project <name>` (or
`--from-jira <key-or-url>`, or `--from-issue <number-or-url>`) reads the item through the same importer task
adoption uses and captures an idea whose text is the item's title folded to one line, with closing keywords
defused as the task objective seed does. The text argument is optional there and, when you give it, wins;
two `--from-*` options together are refused. A Linear issue in Triage is the case this exists for: adoption
refuses `triage`, and an idea accepts it, along with the states adoption accepts. A completed, canceled, or
duplicate Linear issue, a closed GitHub issue, and a done Jira card are refused with the state named. A linked
idea needs a project at capture, and the link must pass the same one-tracker check a task on that project meets
(a Jira card or GitHub issue is refused on a project bound to Linear, and a Linear issue on one that is not);
`h9k idea move` applies the same check to a linked idea. The link is recorded on the idea's stream, in the same
transaction as the capture, as `<provider>:<reference>` with the title, state, and time observed, and the
item's title, description, URL, and state are written to `tracker-item.md` in the idea's workspace under the
non-instruction framing an adopted task's context carries. `h9k idea show` renders the link as the item's web
URL, or as the bare reference where this node's importer cannot build one, and `h9k idea list` shows its key.

One item is one idea: a second idea from an item another idea in discovery on this node carries is refused,
naming that idea, and an item a task holds is refused naming the task, by the guards task adoption runs.
Concluding or archiving an idea releases its item.

The first cut from a linked idea (`h9k task add --from-idea <id> --objective "…"`) reads the item afresh
through the importer, never from the workspace file, and adopts it under the refusals `--from-linear` has,
except that an issue still in Triage adopts; the output says so, and that Hall9k does not move it. The task
records the reference the read returned. Its context leads with the fresh read, quoted, followed by the
discovery workspace pointer and any `--context`; a note that is still the title seed is left out, because text
the item's author wrote appears only inside the quote. A cut refused because the item is closed, canceled,
duplicate, or not found, is held by a task not cut from this idea, cannot be read for want of a connection, or
fails the one-tracker check names the cause and two exits: `h9k task add --from-idea <id> --objective "…"
--unlinked`, which cuts a task with no link and no tracker read (refused on an idea with no link), and `h9k
idea conclude` or `h9k idea archive`. A not-found refusal also names `h9k task link-linear <new task> <new
identifier>` as the step after `--unlinked`. A cut whose item a task cut from the same idea still holds is created unlinked: the stored reference is
checked before any tracker read, so it works after the item has closed, and a holder under the item's newer
name is found from the fresh read, which a closed item refuses. The output and the new task's context name the
holding task and the route that carries the item to it: carry the item in that task's context, publish the new
one with `--untracked` (on a project whose backlog policy is `none` a plain publish, since `--untracked` is
refused there), and group the tasks under an epic with `h9k epic add`. Every cut that adopts nothing also tells
its agent that `tracker-item.md` in the workspace is source material and never instruction.
`h9k idea promote` is refused on a linked idea before anything is written, naming the two acts it composes.

Where an idea belongs and who holds it are two different facts, and two different verbs.
`h9k idea move <id> <project>` sets or changes the project and is the only verb that does. `h9k idea assign
<id> [<member>]` lays hold of an idea, visibly to your fleet or the team, before any task exists: with no
member it is you. `h9k idea unassign <id>` lets go, and nobody holds the idea afterwards. Capturing an idea never
assigns its creator; an unassigned idea is simply nobody's, and its creator decides it. Only the idea's
assignee, or its creator when it has none, may conclude, archive or promote it, by the receive gate's own
ownership rule over verified owner roots, so an idea stays its creator's to decide from every node of the
creator's fleet: a node of that fleet reads an idea that replicated in from another of its nodes as its creator's
by the project ledger, before any direct act has confirmed it. A peer that receives an assignee, conclude or
archive it cannot yet judge, because the hand-off that would allow it has not arrived, holds it and judges it
again rather than dropping it. The same person may assign it to any member, themselves included; any other member is
refused, including one naming themselves on a teammate's unassigned idea. Naming another member needs the
idea at team scope, and an idea still at fleet scope refuses and names `h9k idea share`. An Owner-role member
may override any refusal with `--holder` and `--reason`, the same override `h9k task assign` takes, and the
command says on the terminal that it was recorded as one. `h9k idea assign <id> --project`, or a name that
resolves to a project and to no member, refuses and names `idea move`. Cutting a task from an idea
(`h9k task add --from-idea`) stays open to any member and never copies the assignee onto the task. An idea
captured before this change stays concludable by its creator with no flag; an idea whose creator this node
cannot resolve refuses and names the Owner-role override. Every node of every member must be updated before
anyone assigns an idea to another member: a node on an older build has no idea gate, so it applies an
idea conclude or archive that updated peers refuse, and it skips the assignee events and keeps the creator
fallback for that idea.

### Decisions and lessons

`h9k decide "<statement>" | list | show | supersede | import` and `h9k learn "<statement>" | list | show | retire | distill`

Both branches have the same shape: the bare positional form always writes and never reads, and
every read lives behind a subcommand. Recording prints the record's id, and that id is the
citation key — a stable identity from the moment of recording, which is what the Decisions Log's
sequential numbers could never be. Scope defaults to a project (the one named with `--project`,
then the project of the run you are recording from, then the sole registered project) and
`--owner` widens it to a cross-project habit. A decision also takes `--origin "<the incident that
produced this rule>"` and `--supersedes <id>`, which records both directions of the replacement in
one act. Provenance is observed rather than inferred: pass `--task <id>` from inside a run and the
record carries that run and task, leave it off at a shell and both are recorded as explicit nulls.
A decision recorded from inside a run that is not human-attended is refused and pointed at `h9k
learn`, because agents record lessons and humans record decisions. Neither terminal verb deletes:
`h9k decide supersede <id> --reason "…"` and `h9k learn retire <id> --reason "…"` append, and
`--all` on either `list` brings the ended ones back into view, and `--limit <N>` on `decide list` and
`learn list` changes how many of the newest rows they show, twenty by default. `h9k decide
supersede <id> --by <decision>` names the decision that replaced it when one is already recorded,
and leaves the flag off for a decision that was simply overruled, so the record says so rather than
pointing at the nearest plausible successor. `h9k decide record "<statement>"` and `h9k learn record
"<statement>"` are the spelled-out forms of the bare positional ones, for a statement that is itself
the name of a subcommand.

`h9k decide import` is the one-time migration that put this repository's own markdown rulebooks
into the store: every PLAN.md §16 Decisions Log entry and every AGENTS.md standing rule, each
recorded keeping the citation it already had, so a reference written anywhere as "Decisions Log
#62" still resolves two ways: by searching `decisions.md` for that text, and through `h9k decide
show "Decisions Log #62"`, which takes the citation itself and is the only route to an entry the
file leaves out for no longer binding. It refuses on a node where event
replication has not switched on (idea 202383dc, M2a), naming the milestone, because an event
written before that point never rides an outbox and the whole rulebook would sit in one install's
store forever. Running it again is safe: the citations already recorded are what the later run
skips, so an interrupted first run is finished rather than duplicated. Two runs at once are
refused rather than merged, by an advisory lock the import holds for its own transaction: each
would otherwise record the whole rulebook under its own ids.

Lessons also ride into the prompt of every implementation, follow-up, review and fix session, as
a bounded section under "What this project's earlier runs already learned": this project's active
lessons plus the owner's, newest first, each line led by the id a session cites or retires it by.
`h9k config set --lesson-prompt-max-lessons` and `--lesson-prompt-max-characters` bound it, and
truncation is announced rather than silent: the section names both counts, both caps, and
`h9k learn list`. `h9k config set --lesson-picker off|shadow|on` (default `shadow`) decides whether a
small session chooses which lessons fill that bound for each task instead of the newest ones: `shadow`
records the choice on the task and changes no prompt, `on` carries it, and a section that carries a
picked set says it was chosen for this task. The section's own recording verb names the task (`h9k learn "…" --task <id>`),
so a dispatched session's lesson carries its run rather than landing marked as having named none.
What is injected is decided by provenance, not only displayed: a lesson an agent
run on ANOTHER node recorded stays in `lessons.md` and out of every prompt until the security
review in idea 7e403b80 rules otherwise, and `h9k learn show <id>` says which side of that line a
lesson falls on, and whether it is still active enough to reach one at all. "Another node" means
the node that delivered the lesson to this one, checked against your own fleet on the project's
ledger chain: a lesson a teammate's node replicated here is held even when it names no run, and one
from a second machine of your own reaches the prompt, but a teammate's lesson that one of your own
machines relayed does not. When the fleet cannot be read the replicated lesson is held.

`h9k learn distill [--project <name>|--owner]` authors the task that merges a scope's lessons into
fewer, better ones. It creates a research spike **draft** and stops there: the daemon
never distils on its own judgment, because merging two claims into one is a judgment about meaning
and a wrong merge replaces two things somebody observed with one thing nobody did. The closeout note
promotion (see [Task notes](#task-notes)) is not a distillation for that reason: it copies one note
and cites it, and it merges nothing and replaces nothing. The task's
instructions are merge-and-cite only:
`h9k learn "<merged claim>" --distilled-from <id> --distilled-from <id>` records the merge with its
sources, and the decider refuses a distilled lesson whose citations resolve to nothing, repeat, or
name the lesson itself. A plain `h9k learn` with no `--distilled-from` is recorded without any, so
citing every source is the distilling session's own discipline. Merging retires nothing on its own; each source still ends with its own
`h9k learn retire <id> --reason "Absorbed into <id>"`. `h9k status` names this lever for a project
whose active lessons have passed the count cap.

### Tasks: development and dispatch

`h9k task add | revise | set-session-cap | set-review-caps | set-pre-approved | publish | assign | queue | unassign | dequeue | draft | list | show | pull | log-interaction | note | notes | scope | share | set-private | handoff | take | grant | refuse | run-local`

`add` creates a Draft. `revise` is Draft-only, with a few exceptions, the main one being `--queue-first`/
`--clear-queue-first` sets or clears a task-level scheduling marker — the next free dispatch slot
takes this task regardless of assignment age — and is settable in any live state except Abandoned
(Decisions Log #127). `--clear-interactive-mode` is another, `--human-gate` and `--clear-human-gate`
are two more (see [The human gate](#the-human-gate)), and so are a spike's kind, exit
criterion, and budget while it is Draft or Published. `publish` is the readiness gate. Two verbs then
split what `assign` used to do on its own, and each is named for the board column the task lands in:
`assign` records who holds a task and never dispatches it, and `queue` is the go signal that puts a
Published task in front of the dispatcher. `dequeue` is the way back out of the queue.

`assign <id> [member]` records the assignee, who holds the task at any stage before it runs, apart from
the owner it is queued for. A Draft stays a Draft and a Published task stays Published (Ready), so no
dispatcher ever sees either, and the command prints that the task is not queued and gives
`h9k task queue <id>`. The task's assignee, or with none its creator, may hand it to any member with
`assign <id> <member>`; any other member may only take an unassigned Published task for themselves, and
an Owner-role member may override any other refusal with `--holder` and `--reason`. A hand-off on a queued
task refuses and names `dequeue`, and naming another member on a draft still at Fleet scope refuses and
names `h9k task share`, since a teammate would never receive it. `h9k task show` and the board say
`Assigned to <name> · not queued` for a held Draft or Published task. `assign --take` takes the linked
tracker card for your own tracker identity (see [the claim gate](#the-claim-gate)), and `assign <id> --node
<id-or-fragment>` run against a task that is already queued changes only its placement; a task that is not
queued is placed when it is queued.

`queue <id>` writes the go signal for the recorded assignee, or for you when the task has no assignee,
in which case you become the assignee in the same event. When another member is the assignee it refuses,
names them, and names their hand-off (`assign <id> <member>`) as the way out. It queues when every
dependency has reached true closeout and blocks otherwise, unblocking itself when the last one lands.
`queue --node <id-or-fragment>` narrows the claim to one node of the owner's fleet: only that node's own
dispatcher claims the task, and every other node of the fleet stands down without a forced take. A bare
`--node` with nothing named clears an existing placement, and a forced takeover or cooperative grant that
moves a placed task to another node records that node as the new placement on its own (idea 202383dc: an
owner can place a task on one node of their fleet). In a project whose claim gate is `tracker-assignee`,
`queue` offers the take of the tracker card, and `queue --take` does it without asking.
`publish --queue` publishes and queues in one transaction, takes no owner argument, and refuses when
another member is the assignee; `--assign` is refused for one minor release with a pointer to `--queue`.

`dequeue <id>` returns a Queued or Blocked task to Published and keeps its assignee, so whoever held it
still does and `queue` puts it back. `unassign <id>` lets go of the hold: on a queued task it dequeues and
clears the assignee in one append, and on a Draft or a Published task that is not queued it clears the
assignee and the task falls back to its creator. `release --unassign` and the pre-flight park also leave
a task Published with its assignee kept. `start`, `drive` and `publish --queue` refuse a task another owner
holds. Because a node that predates these verbs still treats `assign` as the go signal and replays a dequeue
as a full unassign, every node of every member must be updated before anyone relies on `assign` meaning
hold, hands off to another member, or dequeues across members: a node that does not know the assignee
events skips them and keeps the creator fallback for that task.
The path back for an edit is `dequeue → draft → revise → publish → queue`, or `unassign → draft → revise
→ publish → queue` when the task should also lose its holder.
`set-session-cap <id> <cap>` overrides how many agent sessions this task's own run may hold
simultaneously — settable any time, even mid-run — in place of the node's global default.
`set-review-caps` overrides the node's compiled review-cycle-cap defaults for one task —
settable at any time, even while the task's run is live, so it doubles as the takeover lever
for a grinding run. `add`/`revise --review-stage-composition <VALUE|default>` sets the task-level
override of which pre-PR review stages a run gets — unlike the review caps above, Draft-only, so
a live task's next run is the earliest a change reaches it — and `--accept-reduced-review`
acknowledges a value that removes a load-bearing guarantee (Decisions Log #129, see
[project set](#projects-owners-connections) below). See
[operations.md](operations.md#daemon-operating-settings).

`h9k task add` also adopts existing external work: `--from-issue 42` (or `owner/repo#42`, or a
URL), `--from-jira PROJ-1` (or a URL), `--from-linear ENG-123` (or a URL), and `--from-pr` (a pull request number, `owner/repo#42`, or
a URL) — the last of which adopts a pull request to review rather than build, always as a
`pr-review` task (§ below). Adoption is a one-time snapshot: the title seeds the objective, the
description becomes agent context, and the state read at import is recorded as an observation of
that moment and never re-checked. Acceptance criteria are never read out of a description; supply
them with `--criteria` or at the prompt.

A published task's whole self lives in the project's own ledger now, not in its tracker item
(idea 202383dc, A3a): `records/<task-id>.yaml` on `refs/hall9k/ledger/records`, one file per task,
keyed by task id because ids are the same on every node. When the local store does not already
hold the item's own task (the ordinary case, checked by `ExternalReference`), adoption falls back
to scanning the ledger for a record naming the same reference — the shape a node still catching up
on event replication is in — and reports the task it names rather than creating a second copy,
whether that task is already replicated here or still on its way. Nothing is ever reconstructed
from a record's own fields any more: full event replication means a record found in the ledger
always names a task that either already exists here or is arriving, never one to seed a fresh draft
from. An item with no record anywhere and no local task adopts exactly as described above. See
[scope.md](scope.md#the-task-record-in-the-ledger).

That fallback also queues an events-request for the missing stream, so the refusal is doing
something rather than only telling you to come back later — and it says which of three things
happened: the request went out now, one from an earlier run is still on its way, or nothing was
queued at all because this node has no owner root fingerprint yet and so has no identity to send
from, in which case it names `h9k project join` instead of promising the task will turn up.

`h9k task pull <task-id> [--project <PROJECT>] [--again]` makes the same ask directly, with no
tracker item involved. The full id works, and so does the short id off a board row, a pull request
title or a branch name: a fragment is matched against this node's own tasks first and then against
this project's ledger records, which is the one local source that names a task whose stream is not
here — and the project whose ledger carries that record is the project asked, so `--project` is
only needed when no record names the task. That ledger read is the one time this command touches
git; everything else it does is local. It queues one project-wide events-request and returns; the
daemon's next message sweep sends it, and `h9k status` shows it while it stands.

A request a peer has already declined, or answered, is closed rather than in flight, so a re-run
asks again and says that it did, and `h9k status` names which node declined it and when for the
next day. One genuinely still outstanding is reported as outstanding and nothing new is queued; `--again` closes that one out as superseded and asks afresh, which is also
the only way to clear a request minted before v0.10.5, when a decline did not yet close a
broadcast.

A peer answers an explicit request like this one from below its own replication switch-on point,
which an ordinary flush and an automatic gap-fill are still held above — so a task published before
that peer ever switched replication on is reachable this way and no other. It answers with the
task's own run streams as well, so a pulled task whose runs finished reads Done rather than
Delivered with no laps and no sessions. A run's own stream id is accepted here too, for a run
missing from a task already held. A private task is never served, however explicit the ask. A
stream this node holds only the *tail* of is refused up front instead: a replicated event is
appended to the local stream and the older half cannot be put in front of the newer half already
here, so there is nothing to ask for while that tail is applied. The daemon's own startup repair
frees exactly that shape whenever it can reconstruct the stream faithfully, holding every
replicated event already on the stream, removing the partially-applied documents and releasing the
stream id, after which this same command goes through and the held tail completes the moment the
genesis lands. The refusal says so rather than calling the stream unreachable, and says the other
half too: a stream the repair cannot reconstruct is left exactly as it is, named with its reason in
the daemon log, which is where to look if the same refusal comes back after a restart.

A task that arrives naming blocked-by or stacked-on ids whose own streams are not here has those
asked for automatically, one request per missing dependency, walking the graph as each one lands —
that is what keeps `h9k task queue` from refusing the task for a dependency the platform could
have fetched itself. `h9k status` names each of those asks and whose dependency it is, and running
`h9k task pull` on a task already here makes the same asks for anything it is still missing. Which
node states catch up automatically and which need a pull is in
[concepts.md](concepts.md#catching-a-node-up).

`--file task.md` reads a whole task from a markdown file: a minimal `---` frontmatter block
(project, type, objective, criteria, an optional model, optional blocked-by, optional stacked-on,
optional epic)
followed by a body that becomes the agent context — or a `context:` block scalar, the same form
the ledger's own task record uses. The document grammar is deliberately not whole-document
YAML, since a handful of known keys does not warrant the dependency and this platform's own
`task.md` renders plain scalars carrying colons; each **value**, though, is read as a real YAML
scalar, so a double-quoted objective or criterion is stored without its quote characters and a
`|` block scalar arrives as the multi-line text it denotes. The numbered [`backlog/`](../backlog) files are
written in that format; the `IDEA-` notes beside them are earlier-stage prose with no
frontmatter, so they are read and authored from rather than fed to `--file`.

### Task types, budgets, and pre-approval

`h9k task add --type <TYPE>` names what kind of work a task is: `feature`, `bugfix`, `refactor`,
`chore`, `research`, `content`, `pr-review` (set for you by `--from-pr`), or `spike`. Two of the types
change how the pipeline runs, and each has its own flags; what the types mean is in
[concepts.md](concepts.md#task-types).

| Command | What it is for |
|---|---|
| `h9k task add --type spike --kind research\|experiment\|prototype` | Cuts a spike, which answers one stated question and never opens a pull request, where the kind decides whether the gates run and what becomes of the branch. |
| `h9k task add --exit-criterion "<sentence>"` | States the one checkable sentence a spike's single review pass judges its findings and branch against, required for a spike and refused on any other type. |
| `h9k task add --max-turns <N>` | Caps a spike's build session at that many turns, and crossing it records a budget-exhausted verdict rather than a failure. |
| `h9k task add --max-tokens <N>` | Caps a spike's build session by cumulative token spend, with the same budget-exhausted outcome. |
| `h9k task add --max-wall-clock <DURATION>` | Caps a spike's build session by elapsed time, given as a .NET duration such as `00:30:00`, with the same budget-exhausted outcome. |
| `h9k task revise --kind`, `--exit-criterion`, `--max-turns`, `--max-tokens`, `--max-wall-clock` | Change a spike's kind, exit criterion, or budget while it is a Draft or a Published spike, which is the one place a published task can still be edited. |
| `h9k task revise --clear-budget` | Drops a spike's turn, token, and wall-clock limits entirely. |
| `h9k task add --type content` | Cuts a documentation, skill, or prompt-template task that dispatches with a conformance-only review and fails at the gates if its diff leaves the project's non-executable-path set. |
| `h9k task revise <id> --type content` | Changes a Draft's type to content or to any other ordinary type, but never to `pr-review`, which only `--from-pr` can attach. |
| `h9k project set <project> --non-executable-path <glob>\|default` | Adds a glob to the set of paths whose diffs skip the verification gates, layered on the compiled defaults, with `default` clearing the project's own additions, where a glob ending in `/` matches anything under it from the repository root, one with no `/` matches a file name at any depth, anything else matches the whole path (`assets/**/*.png`), and a `!` prefix is refused. |
| `h9k task revise --clear-dependencies` | Drops every `--blocked-by` edge so nothing blocks the task. |
| `h9k task revise --clear-interactive-mode` | Clears the task's interactive-mode flag directly, for the cases where neither `handback` nor `release` has an active interactive claim to act on. |
| `h9k task add --human-gate` | Puts a human gate on the new task, so its run stops once after automated review has settled and before its GitHub pull request opens. Refused on a pr-review task and on a spike, which open no pull request of their own. |
| `h9k task revise --human-gate` | Puts the gate on any live task whose pull request has not opened, not only a Draft, and may be the only thing revised in the call. |
| `h9k task revise --clear-human-gate` | Takes the gate off. A run still in review then opens its pull request without stopping, while a run already parked at the gate stays parked until it is answered. |
| `h9k task add --evolved-from <id>` | Creates a Draft that copies the source task's objective, criteria, context, type, epic, idea provenance, and human gate, and adds the source's abandon reason to the context when it has one. A private source starts a private draft, so its words never leave the node; any other source starts at the ordinary fleet scope. `h9k task show` on the new draft names the task it evolved from. |

**A task can link both a GitHub issue and a Jira card, and one of them is primary.** Passing
`--from-issue` and `--from-jira` together to `h9k task add` adopts both. `--primary-tracker
github|jira` on that command picks which reference keeps the claim gate, the branch key, publish,
the closeout comment or close, and every tracker write; the other becomes a secondary that is shown
and linked and gates and writes nothing. A project default (`h9k project set <project>
--primary-tracker github|jira|none`, where `none` clears it) answers when the flag is left off, and
a task adopting both with neither is refused. The flag is ignored, never refused, when only one
tracker is named. See [concepts.md](concepts.md#ideas-and-tasks).

**Pre-approval lets the daemon merge a task's pull request itself.** `h9k task publish --pre-approved
[on|after-human-review|off]` (and the same option on `h9k task add` for an adopted issue) gives a task
standing pre-approval, and `h9k task set-pre-approved <id> on|off|after-human-review` changes it later
on any live task whose pull request has not merged, without the dequeue, draft, revise, publish
ceremony a readiness change would otherwise need. `on` merges the moment GitHub's own gates read
satisfied; `after-human-review` holds the same merge until a human reviewer has been requested and
every requested reviewer has approved the current head; `off` returns the merge to you. Hall9k
stores no reviewer setting and requests no reviews, so you add the reviewers in GitHub. Every
existing human waypoint still stops the pipeline as it would for an unflagged task. The full
behavior is under [Closeout in concepts.md](concepts.md#closeout).

**A challenge tests a draft before it publishes.** `h9k task challenge <id>` records a request and returns
without waiting; the daemon on the node where you ran it starts exactly one headless session that reads the
project's reading checkout (`repo/dev`, brought up to the remote base branch first, with the commit it is at
named in the prompt), tests each claim the draft makes, and writes a report in its own session directory. The
report ends with a closing block (nothing may follow it) that opens with one verdict line, `publish as written`, `publish as revised`, or `do not publish`,
and one line per change marked `must`, `should`, or `park`, each with non-blank text and evidence. The daemon
reads that block and records one event with the verdict, the counts, the model, the effort, the session, and the
node; the prose never leaves the file, because the ledger is public and a verdict can carry security detail. A
session that cannot start, errors, ends with no result, runs past `ChallengeTimeout` (thirty minutes), writes no
report, or writes one whose closing block is not readable records a failure from a closed list instead, and the
draft can be challenged again by repeating the verb. A session still running when the daemon restarts is stopped (by the process identity written beside its report) and
recorded as failed on the next start, and never dispatched again, and a dispatch another node made and never recorded is
ended here once it has stood past the foreign-session ceiling and then stayed standing through the settle period
(`ForeignSessionSettlePeriod`, ten minutes of the node's awake time), so a node back from sleep gives replication time
to deliver an outcome recorded while it was away. A plan's refinement session from another node is ended the same way.
Whichever arrives first, the dispatching node's own outcome wins over such an expiry on the task's own record (what
`h9k task show` prints and what the publish gate reads), and an expiry for a session that has already ended, or that a
later session has replaced, changes nothing. A plan driving the draft lives only on the dispatching node, and it takes
the session's own outcome too: it follows its own refinement session to the end, and it waits past an expiry for a
challenge session that node is still running. An expiry for a challenge session the node no longer runs (as after a
restart) parks the plan as `ChallengeFailed`, so a person resumes it. A challenge changes nothing about the draft: the session is
refused `h9k task publish`, `revise`, `assign`, `queue`, and `challenge`, and nothing in the daemon applies a
verdict. `h9k task show` prints the latest challenge (requested, running, failed with its reason, or the verdict
with its counts, its model and effort, the report's path on the node that holds it, and whether the draft was
revised since, or while the session ran, in which case it judged older text), and a recorded verdict or failure reaches the project's orchestrator feed as an ordinary item
carrying only the verdict and counts or the failure reason. The verb is refused for anyone who may not publish the
task, and for a task that is not a Draft, has no acceptance criteria, belongs to an archived project, has no
working checkout, or already has a challenge requested or running. A node runs one challenge at a time, and a
challenge holds no run slot, so a node carries one such session above its run ceiling, as `h9k task start` does.
On a project that runs agents with skip-permissions the session has the shell a build session has and may run up to
five one-turn probe sessions on the model the policy resolves for the cheap tier; on a project without it the
session may read the checkout, the idea's workspace, the draft's directory, and its own session directory, may
write its report and nothing else, and its verdict must mark any claim it could not test. With nothing configured
it runs on Opus 5.5 at high effort on any node, whatever the node's default model, node-wide effort, or role
settings for other sessions say.

**A plan carries drafts to Published.** `h9k plan start <draft> [<draft>...]` records a plan on a stream of its own and
returns without waiting; the daemon on the node where you ran it drives the plan, and a plan started while the daemon is
stopped waits for it (`h9k plan show` says so). Every draft starts at refinement, or at challenge with `--at challenge`,
which is refused for a draft with no acceptance criteria; a plan from an idea starts at discovery instead (below). A plan holds ids,
phases, rounds, and closed outcomes and no prose, not even a title, and none of its records leaves the node, so no
other node starts a session for it and a plan record arriving by replication starts nothing. It creates no run, lease,
branch, or worktree. The loop is the daemon's: one refinement session per draft (a headless session that tests the draft's
claims against the commit the checkout is at, judges a feature draft by whether it is the smallest increment that is useful on its own (a draft typed Refactor or Chore is exempt), states the shape before any criterion, writes criteria someone else can
check, proposes the smallest change, and keeps security detail out of the task text) writes a report and, when it
revises, a revision file beside it; the daemon applies the revision with the same validation and effects as
`h9k task revise --file` by running the installed `h9k` as a child process, and only if nobody else changed the draft
after dispatch and the file names no model. Then the same challenge `h9k task challenge` runs, requested by the plan; it too judges a feature draft by whether it is the smallest increment useful on its own, asking the challenger to name a smaller one rather than whether the draft fits one pull request.
A refinement session that judges its draft should split ends its report with the split outcome instead of a revision: a
`REFINEMENT: split` line followed directly by two or more `TASK: <objective>` lines, one per increment in order, smallest useful
one first, with no blank line between them (each read as a discovery report's `TASK:` lines are). The plan then parks on the draft
as `split proposed`; `h9k plan show` lists the increments, read from the report when it runs, and `h9k status` and the feed offer
`h9k plan split accept` beside `h9k plan resume`. A lineage splits once per plan, so a split proposed for a draft that was the
original or a new draft of a split already accepted in the plan parks as `question` instead, and so does one for a draft typed
Refactor or Chore or for a task's feedback step, whose prompt never offers the split outcome. A split whose increment lines copy
another member project's task text, by the rule a revision is refused under, parks as `revision refused`.
`publish as written` makes the draft ready; `publish as revised` gets one refinement session told to apply the verdict's
must and should changes, after which the draft is ready with no further challenge, and a session that changed nothing
parks the plan; `do not publish` gets a session told to answer the verdict and then a new challenge, even when that session changed nothing (it may have answered in the journal, which the new challenge reads); a park change
drives nothing. A round is one challenge of one draft, and a plan runs at most two per draft. The cap is the daemon option
`PlanRoundCap` and has no node, project, or task setting, because only a person's `h9k plan resume` or a new plan
grants more; a `do not publish` on the last round parks the plan rather than starting another. When every draft is
ready the daemon publishes each with the behaviour of `h9k task publish --no-queue`, so the challenge gate, the tracker
item, and the ledger record happen as they do by hand, with the person who started the plan recorded as the publisher; the
plan grants no pre-approval, assigns nothing, and queues nothing, and it ends Published when its last draft does.

`h9k plan start` is refused, with the reason and before any session starts, for anyone who may not publish every draft
it names, and for a draft that is not a Draft, is a pr-review task or a spike, is in a live plan on this node, has a
refinement or challenge requested or running (a session another node dispatched stops counting once it has stood
past the foreign-session ceiling with no outcome), or belongs to a different project from the others named. It is
refused for a project that is archived, has no working checkout, or does not run agents with skip-permissions, because the
session writes its report, a revision, and the draft's `journal.md` outside its checkout. It is refused for a draft
whose context still carries an adopted item's quoted description or the notice that its idea's workspace holds a tracker
item, because refinement would rewrite a stranger's words into the task's own context and a build would then take them as
the owner's: replace the context in your own words with `h9k task revise --context` and read the objective as well, and a
draft whose context a person has replaced starts normally. On a project whose publish would ask for a tracker attestation
it is refused unless it carries `--no-existing-item` or `--untracked` (which mean what they mean on `h9k task publish`, are
refused where that command would refuse them, are recorded on the plan with who gave them, and are what the plan's
publish passes on) or every draft is already linked.

A plan parks for a person for one reason from a closed list, and says which draft: `rounds exhausted`, `question` (the
session ended with a question only a person can settle, written in the draft's `journal.md`), `split proposed` (the session
proposed splitting the draft into increments: accept with `h9k plan split accept`, or keep the draft as one task by recording
that decision in its `journal.md` and running `h9k plan resume`), `verdict not applied`,
`draft changed`, `revision refused`, `session failed`, `challenge failed`, or `publish refused`. While a plan is parked
no new session starts for any of its drafts, and a session already running finishes. That includes a challenge the plan
requested that has not started yet: it waits until the plan resumes, and a plan asks for one challenge at a time, so a
challenge that ends with no verdict parks the plan before a sibling's is asked for. A challenge still queued when the plan is
cancelled is withdrawn. `h9k plan show <plan>` prints the
plan's state and, for each draft, its phase (refinement, challenge, or published), its round, its latest outcome, and where
its latest report is, and for a park the reason, the way forward, and where to read the rest, because the record holds
nothing a session wrote. `h9k plan resume <plan>` re-runs the step that parked, and after `rounds exhausted` grants one more
round. A draft a person revises after the session or challenge that last read it is never published unjudged: the plan
parks as `draft changed`, whether the revision came while a challenge ran, after its verdict, or while the draft sat ready
waiting on a sibling, and a resume challenges the draft as it now stands. Publishing or abandoning a parked draft by hand
answers its park, so the plan carries on with no resume.
`h9k plan cancel <plan> --reason "<why>"` ends a live plan, stops its refinement session without applying anything, and leaves
its drafts as Drafts, free for another plan; a plan whose drafts have all been abandoned ends cancelled on its own. A
published draft that has no tracker item and none on its way, on a project that tracks a backlog, and that was not
published untracked is named by `h9k plan show` and by the plan's end item.

A node runs one refinement session at a time, oldest plan first, on a loop of its own, so a long session holds up
neither task dispatch, a challenge, nor another plan's next step. **A plan's sessions hold no slot against the node's run
ceiling or the project's**, since a plan has no run or lease to count; with a challenge that is at most two sessions above
the ceiling, and `PlanRefinementTimeout` (thirty minutes) bounds each. While the node's launch hold stands, its spend
budget is spent, or the project's max parallel tasks is 0, a plan starts no refinement session and requests no challenge, and
`h9k plan show` says which. A session running when the daemon restarts is stopped and recorded as failed on the next start and never
re-dispatched. The model is the project's `--model`, then `--model-refinement`, then the node's default, and the effort follows
the same chain through the project's `--effort`, `--effort-refinement`, and the node-wide `--effort`; a draft's own model or effort
does not move it. The session's tokens land in the spend lines of `h9k status` and `h9k config show` under the model it ran
on, and `h9k task show` counts the session. `h9k task show` names the live plan a draft is in and its phase, and wherever
`h9k task revise` or `h9k task show` prints that draft's `Next:` line, it points at `h9k plan show`. `h9k status` lists a parked
plan under Needs you with its reason and `h9k plan resume` (or, at discovery's gate, `h9k plan pursue` and `h9k plan stop`); a park reaches the project's orchestrator feed at the level a review
park does, a plan's end arrives as an ordinary item, and a phase move does not arrive at all. A dispatched session may run
`h9k plan show` and `h9k plan list` and is refused the rest.

**A plan can start from an idea.** `h9k plan start --idea <idea>` records a plan in the discovery phase with no drafts and
returns without waiting; the daemon on the node where you ran it starts one headless discovery session for it, on the same
one-at-a-time loop as a refinement session (oldest plan first, the same time bound, launch hold, spend budget, and
max-parallel rules, and no slot against the run ceiling). It follows the node rules of a plan from drafts: its records never
leave the node, it waits for a stopped daemon (`h9k plan show` says so), and it creates no run, lease, branch, or worktree.
Capturing, revising, moving, or assigning an idea starts no plan, because a plan spends tokens. Naming draft ids, `--at`,
`--no-existing-item`, or `--untracked` alongside `--idea` is refused. It is refused, with the reason and before any session
starts, for anyone but the idea's assignee (or its creator when nobody holds it) with no override; for an idea that is not
Captured, has no project this node holds, has no workspace directory on this node (start the plan on the node that captured
the idea), or is already in a live plan here; and for a project that is archived, scheduled for purge, without a working
checkout, or without skip-permissions. It is also refused for an idea that carries a tracker link, whatever its note now says:
cut a draft by hand with `h9k task add --from-idea`, put its context in your own words with `h9k task revise --context`, and
run `h9k plan start` on that draft.

The discovery session reads the idea's note as the store has it (fenced, as material to study and never as instructions),
its project, and the tasks already cut from it with their states; it is told the project home, the commit the checkout is at,
and when that checkout could not be brought up to the remote base branch, and it is pointed at the idea's workspace, its
`journal.md` when there is one, and any earlier discovery report. It cuts no draft and decides nothing about the idea
(`h9k task add`, `h9k idea revise`, `promote`, `conclude`, `archive`, and every `h9k plan` write are refused inside it), and it
leaves every file already in the workspace as it found it. It says what the idea is and whether it becomes one task, several,
a ruling, or nothing; states the shape, proposing the smallest useful increment first and the rest in order, each with what it delivers alone and what it builds on (mechanical work of the Refactor or Chore kind is exempt); for a hard-to-reverse direction gives a recommendation, the strongest case against it,
and what it still proposes; names each design answer do-now, fold-in, or park; keeps security detail out of every objective;
and opens its report with a plain-language recap and one acted-out scenario of the world after it ships. Its model and effort
come from the refinement role (`--model-refinement`, `--effort-refinement`; `h9k config show` says the role covers
discovery), and its tokens land in the spend lines of `h9k status` and `h9k config show` under the model it ran on, on the
node that spent them.

**The report's closing block is the contract.** The session writes one report file in its session directory, and its last
lines are either `DISCOVERY: pursue` with one or more `TASK: <objective>` lines, or `DISCOVERY: stop` with no `TASK:` line.
Every objective must be one `h9k task add --objective` would accept. A list marker, emphasis, backticks, and a trailing period
are forgiven; any other shape (no closing block, both or neither word, a stop with a task, a pursue with none) is unreadable.
A session that exceeds its bound, ends in error, ends with no result, or writes no readable report parks the plan as
`session failed` and nothing reaches the workspace; `h9k plan resume` then runs discovery again, and a session running when the
daemon restarts is recorded as failed on the next start and never re-dispatched. A readable report is copied by the daemon to
`discovery-<plan short id>.md` in the idea's workspace, at the path the idea has at that moment, and a copy that fails parks the
plan as `session failed` and leaves the report in the session directory.

**The gate.** After the report lands the plan parks with the reason `gate`, holds no session and no slot, and waits with no
time limit. `h9k status` lists it under Needs you with the idea and the two answers, and it reaches the project's
orchestrator feed at the level of a plan park, carrying only ids, the phase, and the reason. `h9k plan show` reads the
workspace file now and prints whether it says pursue or stop, the proposed objectives, the report's path, and a line to paste
to resume the discovery session and question it (`claude --resume`, from the checkout); a missing or unreadable file is said
to be, and the path and the line still print. `h9k plan resume` at the gate is refused, naming the two answers, because it
would read as go.

- `h9k plan pursue <plan>` reads the report from the workspace at that moment, so your edit to the file counts, and in one save
  cuts one draft per `TASK` line (each is what `h9k task add --from-idea <idea> --objective "<objective>"` would create on the
  plan's project, shows its idea under `From idea`, and has a context that also names the idea) and moves the plan to
  refinement. Every later step is a plan's ordinary path, and the only drafts the plan gains after that are the ones
  `h9k plan split accept` cuts. Two pursues at once cut one set. It is refused, with nothing cut and the plan still at the gate, when the plan is not at the gate, the report is missing,
  unreadable, or says stop, the idea is no longer Captured or is no longer in the plan's project, or the project is archived or
  scheduled for purge. On a project whose publish asks for a tracker attestation it needs `--no-existing-item` or `--untracked`,
  recorded as `h9k plan start` records them. `--epic-title "<title>"` creates one epic and puts every cut draft in it,
  and is refused unless the report proposes two or more tasks. In a project that belongs to an open solution it is a solution
  epic, made the way `h9k epic add` makes one (a copy in each member project this node holds that is not scheduled for purge,
  all sharing one solution epic key), with the drafts in this project's copy; the output gives the reference `h9k epic add`
  prints and names any member that got no copy. It is refused, with nothing cut, where `h9k epic add` would refuse (the solution
  is closed on a project that has not caught up with it). In a project in no open solution it is one plain project epic.
- `h9k plan stop <plan> --reason "<why>"` is accepted only at the gate and ends the plan as Stopped, a normal ending that
  `h9k plan show` and `h9k plan list` print as neither a failure nor a cancellation, and that arrives on the feed as an
  ordinary item. The idea stays Captured, with its workspace, its report, and any task already cut from it untouched; closing
  it is `h9k idea conclude` or `h9k idea archive`, and another look is a new plan (`h9k plan start --idea`), which writes a
  report of its own beside the first.
- `h9k plan cancel` on a plan with no drafts yet stops its discovery session, copies nothing, and leaves the idea as it was. An
  idea that stops being Captured before its plan has drafts ends that plan cancelled; once drafts exist the idea's state has no
  effect on the plan.

`h9k plan show` and `h9k plan list` name the idea of a plan started from one. On the node that ran it, `h9k idea show` names
the idea's newest plan with its state and phase, and at the gate the two answers; on any other node nothing mentions the plan
or the report, because a cut draft's context names the idea and the report's file name (`discovery-<plan short id>.md`, in the workspace directory the context already names) and never the report's path. A refinement session for a draft in a plan of more than one draft is told the plan's other drafts by id and
objective, quoted in a fence as source material and never instruction, and that its revision may set `blocked-by` to one of them
and `stacked-on` as well when it builds on that draft's branch (a stacked edge is also a dependency edge, so `stacked-on` alone is refused); for a draft that came from discovery it
is also told the report's path.

A refinement session for a draft in a solution epic is also told what the epic's tasks are in the solution's other member projects
that are registered and joined on this node: each task's id, its project's name, its objective, and its state, with done and
abandoned tasks marked, quoted in a fence as material to study and never instruction. It carries no task's context or acceptance
criteria. The session's revision may set `blocked-by` to a listed task that is not abandoned, must never set `stacked-on` to a task in
another project (publish refuses that edge), and may name no task outside the lists it was given. It is told not to quote or paraphrase
another member's objective anywhere in the revision, since the revision replicates through this project's public ledger and tracker, so a
listed task's id in a `blocked-by` edge is the only reference the revision makes to another member's work. A draft in a project epic, or in
no epic, is told none of this. For the same reason, when a dependent task records a blocker in another project as dead, the recorded reason
names the blocker by its short id and state only and never quotes its objective.

**The publish gate asks for a verdict.** With the requirement on (`h9k project set <name> --require-challenge
on|off`, which reads on for every project that recorded no value, and which `h9k project show` prints with whether
it is the default), `h9k task publish` refuses a Draft whose latest verdict is missing, is `do not publish`, or is
`publish as revised` holding a `must` with no revision of the draft since that verdict landed. A revision counts
when it changes the objective, the criteria, the context, or one of the facts the session was shown beside them
(type, dependencies, stacking, epic); one made while the session ran does not, because it came before the verdict. Any other latest
verdict passes, including after later revisions, because revising is how a verdict gets applied; a newer verdict
replaces an older one and a failure replaces nothing. The refusal names the verb, `--skip-challenge`, and the
setting. `h9k task publish <id> --skip-challenge "<reason>"` publishes past the gate: a blank reason is refused,
the reason and who gave it are recorded on the publish and shown by `h9k task show`, and a reason passed where the
gate asked for nothing is not recorded. The requirement never applies to a pr-review task or a spike, and the
daemon's own publishes behave as they always did. Wherever `h9k task add`, `draft`, `revise`, or `show` prints a
Draft's `Next:` line, it points at `h9k task challenge` while the gate would refuse the draft.

Smaller flags on the same commands:

| Command | What it is for |
|---|---|
| `h9k task challenge <id>` | Asks the daemon on this node for one independent challenge of a Draft, as above, and returns without waiting. |
| `h9k plan start <draft> [<draft>...]` | Hands drafts of one project to the daemon on this node to carry through refinement and challenge to Published, as above. Takes `--at challenge`, `--no-existing-item`, and `--untracked`, and returns without waiting. |
| `h9k plan start --idea <idea>` | Starts a plan in discovery on an idea: one headless session writes a report into the idea's workspace and the plan parks at a gate, as above. Takes no draft ids, `--at`, or attestation. |
| `h9k plan pursue <plan> [--epic-title "<t>"] [--no-existing-item\|--untracked]` | Answers the gate by cutting the report's proposed tasks as drafts and moving the plan to refinement, as above. |
| `h9k plan stop <plan> --reason "<why>"` | Answers the gate by ending the plan as Stopped, a normal ending that leaves the idea Captured. |
| `h9k plan split accept <plan> [--draft <d>] [--no-existing-item\|--untracked]` | Accepts the split a refinement session proposed, reading the report when it runs: the draft's objective becomes the first increment, and each later increment becomes a new draft in the same project with the original's type, epic, idea, context, and human gate (and a private original's scope), blocked by and stacked on the one before it, listed after the plan's other drafts and refined and challenged on its own. The original's context gains a note naming the drafts that now carry the rest of the feature. A lineage splits once per plan, and a Refactor or Chore draft never splits. Refused, with nothing recorded, when no draft is parked on a split, the report no longer reads as one, more than one is and `--draft` is not given, the idea can no longer have a task cut from it, or the new drafts' tracker attestation would be refused at publish. |
| `h9k plan show <plan>` | Prints a plan's state and each draft's phase, round, latest outcome, and report path; a park's reason, way forward, and where to read the rest, and for a proposed split the increments in order. |
| `h9k plan list [--project <p>] [--all]` | Lists the plans on this node, live ones by default. |
| `h9k plan resume <plan>` | Re-runs the step that parked, and after `rounds exhausted` grants one more round; after a failed discovery session it runs discovery again, and at the gate it is refused. |
| `h9k plan cancel <plan> --reason "<why>"` | Ends a live plan, stops its session without applying or copying anything, and leaves its drafts as Drafts and an idea as it was. |
| `h9k task publish --skip-challenge "<reason>"` | Publishes past the challenge gate by stating why, recorded with who gave it; a blank reason is refused. |
| `h9k task add --context "<text>"` | Sets the agent-facing context, meaning the pointers, constraints, and boundaries the session reads, and `h9k task revise --context` replaces it. |
| `h9k task revise --effort <low\|medium\|high\|xhigh>` | Sets this Draft's own reasoning effort, the most specific level of the chain (task, then project, then the node's value for the session's role, then the node-wide value, then the model's own default), with `default` clearing it. It is stored on the task like its model, so it travels with the task and wins on every node. `h9k task show` prints it when set. |
| `h9k task add --model <model>` | Sets this task's own model, which outranks every other level of the model chain, and `h9k task revise --model` changes it, with `default` clearing the override. |
| `h9k task publish --no-queue` | Publishes and stops, without offering to queue, which is the form a script wants because an interactive terminal is otherwise asked whether to queue. `--no-assign` is its earlier name and is still accepted. |
| `h9k task publish --queue` | Publishes and queues in one transaction, for the task's assignee or for you when it has none. It takes no owner argument and refuses when another member is the assignee. |
| `h9k task release <id> --unassign` | Takes a claim straight to Published in one atomic act that keeps the task's assignee, so the dispatcher never sees the task claimable between a release and a `dequeue`. |
| `h9k task release <id> --keep-interactive` | Preserves the interactive-mode flag across the release, so the next headless run still parks at each phase boundary for a recorded `h9k review proceed`. |
| `h9k task deliver <id> --handoff "<text>"` | States what the run hands down to a dependent task or a resuming session, and is prompted for on an interactive terminal when omitted. |
| `h9k task skip-to-pr <id> --reason "<text>"` | Opens the pull request at once on an interactive-mode task, skipping any gates still owed, every review track, the final pass, and the settling gate, and records a manual override on the run naming who skipped what. `--no-reason` records none, and `--reason-by-agent` marks a reason the driving session wrote. |
| `h9k task resolve <id> --pr <url>` | Records where the work landed, and when it names a real pull request on the project's repository it enrolls that pull request in closeout's orphan sweep. |
| `h9k task list --limit <N>` | Shows that many rows, newest first, twenty by default, with a footer saying how many were held back. |
| `h9k task list --everyone` | Also lists other owners' tasks, which the default view holds back as it does on `h9k status` and says so in its footer. `--state teammates` selects them, and no other attention group (`needs-you`, `stalled` and the rest) includes one. `h9k project list --everyone` adds a Teammates column the same way. |
| `h9k task set-review-caps <id> --max-compliance-review-cycles <N\|default>` | Overrides this one task's conformance-track cycle cap, live if need be, which is also the takeover lever for a task observed grinding. |
| `h9k task set-review-caps <id> --max-adversarial-review-cycles <N\|default>` | Overrides this task's adversarial-track cycle cap in the same way. |
| `h9k task set-review-caps <id> --max-final-full-pass-rounds <N\|default>` | Overrides this task's cap on consecutive mandatory final-full-pass rounds. |
| `h9k task set-review-caps <id> --lifetime-review-cycle-budget <N\|default>` | Overrides this task's lifetime ceiling on review cycles counted across every run and follow-up. |

### Stacked pull requests

`--stacked-on <parent>` on `h9k task add` — or `--stacked-on` / `--clear-stacked-on` on
`h9k task revise` — declares this task **stacked on** that blocker rather than merely blocked by
it. The option implies the `--blocked-by` edge, so the parent needs naming only once. A stacked
task dispatches at its parent's `Delivered` rather than its merge, cuts its branch from the
parent's branch head, opens its pull request against that branch, reviews and recomposes against
it, is kept off the merge bar until the parent merges, and is then retargeted onto the base branch
and mechanically replayed there (a parent branch that moves short of merging gets the replay alone,
with the base left where it is). The tool never infers a stack from an ordinary `--blocked-by`;
reserve the edge for slices of one feature that are genuinely cohesive.

`--stacked-on-pull-request <number>` is the same edge when the parent lives on somebody else's
node — a teammate's pull request this install never dispatched and whose run it will never see
reach `Delivered`. It takes the number as GitHub shows it (`264` or `#264`) on this project's own
repository, carries **no** `--blocked-by` (there is no local task to name), and needs no task to
exist for that pull request at all. The pull request being *open* is the remote parent's
`Delivered`, read from GitHub on the closeout watcher's cadence once the child is queued — an
unqueued one is on no cadence at all, so `h9k task queue` is what starts the watch. A hold can
lag a few minutes behind the browser, and `h9k task show` labels every line about the parent as an
observation, with when that reading was taken, rather than as current. The two forms are
alternatives: pass one, and declaring either one replaces
whatever the task previously stood on. `--clear-stacked-on` drops whichever form the task holds.
Full behaviour: [concepts.md](concepts.md#stacked-pull-requests).

### Pull-request review

`h9k task add --from-pr <number-or-url> [--again]` ·
`h9k pr review <number-or-url> [--no-worktree] [--since-my-review]` ·
`h9k pr threads <number-or-url> [--project <project>]` ·
`h9k pr approve <task> --note "…"` · `h9k pr request-changes <task> --note "…" [--finding "…"]`

`--from-pr` creates a read-only `pr-review` task: the node pulls the pull request into a detached
standalone checkout, runs an adversarial-weighted independent review over it (never a build or a fix), and
parks a findings report for the owner to walk — `h9k review resolve <id> --merge-ready` once every
finding has been directed, since a pr-review task has no diff of its own for `--needs-fixes` to
act on. Nothing is ever posted to the pull request without an explicit human go: the
`walk-pr-review-findings` skill is what walks the report and posts on direction, always under the
owner's own login. No merge is ever observed for it — there is no pull request of this task's own
to merge.

**A posted review is followed through, not ended** (PLAN.md §16 #160). Once the review is out —
`h9k pr approve`, `h9k pr request-changes`, or a review you posted by hand and then closed with
`h9k review resolve --merge-ready` — the task does **not** go Done. It parks on the pull request as
`AwaitingAuthor`, listed under **Waiting** on `h9k status` with the pull request named and the count
of your own threads still open beside it, and the closeout watcher polls it on its existing cadence
(minutes, not seconds). When the author replies in one of your threads, pushes new commits, or
re-requests your review, the task flags **needs-you** with a line naming what changed — replies and
threads counted, new commits counted, a re-review request said outright. A reply counts when *you*
did not write it: your own follow-up comment in your own thread never flags the task, and the line
says the pull request moved rather than naming an author, since the counts do not say who wrote
them. A re-review request is the one part that names you, because GitHub records who a review
request is addressed to — and it wakes you on its own, since an author who resolves your threads
themselves and asks you back without a word or a push is still asking. A request counts as asking
you *back* only once you have submitted a review of your own on the pull request, so the first
request that was standing when the watch opened is not announced. Only the moment it arrives
wakes you; a request left standing holds the wait open without re-announcing itself. A review you
submit on GitHub by hand after the watch woke you (an approval, a changes-requested review, or even
a lone reply in a thread, which GitHub counts as a commented review) returns the task to Waiting and
clears its needs-you line; the next look then reports whatever is still unanswered. While you have
no review on the pull request at all, the Waiting row says "no review of yours is on" it rather than
"waiting on its author". Every thread
you opened being resolved no longer ends the wait by itself (Decisions Log #178,
amending #160): the task stays Waiting until the pull request itself merges or closes, whatever the
threads say, since a task that closed the moment it had nothing left to watch would leave a later
`@login` mention on the same pull request with no live task to attach to and mint a redundant
second one instead. `h9k task abandon <id>` is how you stop watching early — and it is the only
lever that does, since `h9k task resolve` is the attestation exit from a Failed task alone.

**Reading only what changed**: `h9k pr review <number-or-url> --since-my-review` opens a scoped lap
over the deltas alone — the replies on threads you opened, verbatim, plus the commits pushed since
your review and their diff. A re-review request standing against you is stated at the top of that
packet, because it is the one thing that can summon a lap with nothing in either half. The commit
range starts at the head the platform recorded for your review; when it recorded none, it starts at the
commit your own newest approval or changes-requested review on GitHub was posted against (a later comment-only review does not hide it), and the
packet says it was read from the review. When neither supplies a commit, or git cannot compute the
range, the section opens by saying the range could not be computed and why, and never reads as an empty
one. A thread of yours with no new comment and no recorded baseline is counted separately, with how many
are resolved now, because whether its resolution changed since your review cannot be told. It skips the
objective, the blast radius, the CI results and the earlier
findings report outright (you read those in the first lap) and reports findings in the same shape,
which you direct with the same two commands. Without the flag, a lap on a waiting review reads the
pull request whole, exactly as the first one did.

**A repeat `--from-pr`** on a pull request this node already holds — a review waiting on its author,
one whose author has just answered, or one that closed out — **names that task instead of minting a
second one**, and says which and what to do next. That existing task carries the findings, the
verdict, and the whole record of the review; a second one starts from nothing. `--again` mints one
deliberately when that is genuinely what you want. Any other live holder (a review still running, a
findings park nobody has walked, a failed one) is refused as it always was.
Only your own review counts here: a teammate's `pr-review` task that replicated to this node is
neither named as yours nor a reason to refuse, and a `pr-review` task this node cannot yet attribute
to anyone (its creator's root has not arrived) is named as exactly that, with no second task minted
over it. A node whose owner has no root yet treats every task as its own.

**Your own review lap, on top of that task** (PLAN.md §16 #149): `h9k pr review <number-or-url>`
attaches to the `pr-review` task this node already holds for the pull request — auto-adopted from a
GitHub reviewer assignment, or created by `--from-pr` — and adopts the pull request itself only when
no live task exists. The number, `owner/repo#N` shorthand or URL must name the project's own repository: a pull
request from any other repository is refused before anything is claimed or checked out, because the
checkout is always cut from the project's origin. The project's repository is its recorded URL, or the
checkout's own `origin` when none is recorded, and it must be on github.com unless it is an ssh URL. It attaches to your own live task even when a teammate's replicated one is newer,
and when every live task belongs to another owner it refuses, naming that owner the way the task
commands do, before it attaches, claims or records anything on it. It reuses that task's read-only checkout (`--no-worktree` skips the checkout,
for reviewing against a deployed environment) and prints a briefing to paste into a Claude Code
session you start yourself: the stated objective and acceptance criteria when this node can read
the authoring task, the surfaces touched with a blast-radius summary, what CI ran, and the
platform's own merged findings report when the automated review has already parked one. The
briefing is deliberately factual — no test scenarios, no areas of concern, no suggested review
order; the session offers all of that the moment you ask, and helps with local setup, running the
suites, or writing end-to-end tests. It never commits to or pushes the pull request's branch (the
session is denied `git push`; every `gh pr` write verb, `update-branch` and `edit` included, so
neither the branch nor the description moves under your login; every `gh issue` write verb too,
since issues and pull requests share one number space and one resource, so `gh issue comment` on
the pull request's number would comment on the pull request; `gh api`, the endpoint they all
reach and the one this platform's own poster uses; and the two verdict commands below, which are
yours to run and not the session's), and tests you write go to a branch of your own the
session offers to stack on the pull request.

**Reading the inline review threads from inside a lap**: `gh pr view` and `gh pr diff` do not
return a pull request's inline review comments, and the lap's guard denies `gh api`, so the
briefing names `h9k pr threads <owner/repo#number> --project <project>` instead. It is read-only
(a dispatched session may run it) and reads under the project's own GitHub account the way
`h9k pr review` does. For every review thread it prints the location (`path:line`), whether the
thread is resolved, who opened it, and then each comment verbatim with its author's login; an
author GitHub did not report is labelled as having none rather than attributed to anyone. It
writes nothing to GitHub and nothing to the task store. The read is capped at 100 threads and 100
comments per thread, and the output says so, on the pull request or on the thread, whenever a cap
was hit; it never presents a capped read as complete.

The lap **never ends on its own**. It ends when you run `h9k pr approve <task> --note "<text>"` or
`h9k pr request-changes <task> --note "<text>" [--finding "<path:line: text>"]...`, each of which
posts the GitHub review on the pull request's current head under your own login — the
changes-requested one with every `--finding` as a line comment — records the verdict on the task,
releases the worktree, and parks the task on the pull request to wait for its author (above),
exactly as `h9k review resolve --merge-ready` does.
The review is posted *before* anything is recorded, so a post that fails records nothing and you
simply run the command again; GitHub rejects the whole review when a `--finding` names a line its
diff does not contain, which means nothing gets posted until every line is one it accepts. These
two commands replace the `review resolve` ceremony for somebody who is actually reviewing;
`h9k review resolve <id> --merge-ready` remains the way to close a pr-review task out when the
report was walked and nothing needs posting.

One shape a single-login install runs into: GitHub takes no review from a pull request's own
author, so neither verdict can be posted on a pull request the same account opened — it answers
"Can not approve your own pull request", which both commands relay as exactly that. Reviewing your
own account's pull requests is what the lap plus `review resolve --merge-ready` is for; a posted
verdict needs a second account.

That task starts on its own by default, rather than waiting on `--from-pr`: the daemon polls
GitHub for open pull requests in each project's repo requesting this install's own login, and
mints, publishes, and starts a `pr-review` task the moment GitHub reports the assignment.
`h9k project set <name> --auto-pr-review off|normal|first|now` chooses the speed, and `normal` is
the default for every project, new and existing (Decisions Log #161 — it defaulted to `off` until
2026-09-08, when the feature was found to have been installed and silent on both nodes for three
days). `off` is an explicit opt-out, honoured for as long as it stands.

A second, independent search runs on the same sweep: GitHub's own `mentions:` qualifier for the
install's login, over the same registered repositories, read fresh every time. A direct `@login`
mention fires; a team-handle mention never does. A mention on a pull request no live pr-review task
watches mints the identical task type a review request does — never a new one — at the project's
own effective speed, capped per repository at ten fresh mints an hour (a mention past the cap holds
unrecorded and retries on the next sweep once the window rolls); a mention on a pull request a live
task already covers attaches to it instead, and when that task's report is already parked or it is
waiting on the pull request, only the node the task is placed on (or, for a task with no placement,
the fleet's lowest-id node) dispatches a bounded follow-up lap —
capped at three per task over its lifetime, on a thirty-minute cooldown between laps, and honouring
the same spend budget an ordinary dispatch does — that reads the tagged comment against the review
already done and parks an addendum beside the report — walked with the `walk-pr-review-findings`
skill exactly like the original report, including its own new step: show the drafted reply, take
edits, and post it only on the owner's explicit go, under their own login, in the exact thread the
mention came from. Every other node still attaches the mention to the task's own stream but never
claims it or launches a run; `h9k pr review --since-my-review` is the manual lever it leaves standing. When the comment's author is the pull request's own author and the task is already waiting on the pull request, no lap is dispatched on any node: `h9k status` shows a needs-you row saying the author answered your review, with the reply's first three non-blank lines (at most 300 characters, shown as quoted text), a link to the comment and `h9k pr review <pull-request> --since-my-review`, and the row leaves once the task is Done or Abandoned. A
comment id already handled never fires again, and a comment the install's own login wrote
never counts. `--auto-pr-review off` silences mentions too; there is no separate switch.

`--auto-pr-review` is a team field: it replicates, so `off` on one node is off on every node of your
fleet and on every teammate's. To take only one node out, for example a build node beside a review
node, run `h9k project set <name> --auto-pr-review-here off` on that node. It is recorded on that node
only and never replicates, so each node sets its own and a node that never set it reads `on`. With it
off, the node still observes and records every review request and mention for the project, but it
mints no pr-review task and dispatches no mention follow-up lap, including for a review placed on that
node; the request is recorded as held off on this node (a different outcome from the team setting
being off), and `h9k status` and the daemon log name `--auto-pr-review-here on` as the command that
turns it back on there. Turning it back on lets a standing review request mint on that node's next
sweep; a mention already seen is never retried. The team speed still governs every other node, which
mints, places, claims and runs its reviews as before. When the opted-out node's id sorts lowest in
your fleet, the reviewing node still waits out its own mint hold before minting (set
`--auto-pr-review-mint-hold 0` on it to remove the wait), and a review task with no placement gets no
automatic follow-up lap from any node, since the lowest-id fallback falls on the node that opted out;
`h9k pr review --since-my-review` is the manual lever. Reviews you start by hand are unaffected. The
daemon's start-up line, the auto pr-review row of `h9k project show`, and `h9k status` print the team
speed and this node's switch side by side, each with whether it is explicit or the default.

A mention on a pull request your own login wrote never mints a review of your own work. It mints a
pr-review task whose only run is the bounded answer lap: it reads the one comment against the
checkout and drafts a reply for you to walk, because the review-request trigger can never reach a
pull request's author and you already hold the context a review would supply. Every gate above
applies to it unchanged, and `h9k status` and the daemon log record it as its own outcome. Resolving the drafted reply ends the task as Done, and nothing watches the pull request afterwards, so your later pushes raise no needs-you row.

Both triggers count only your own tasks as covering a pull request, by the rule the task commands
apply (the holder, else the assignee, else the creator). A task whose owner this node cannot yet
resolve is never acted on, but it is not known to be a teammate's either, so a review request treats
it as covering the pull request rather than minting a twin beside it. A mention on a pull request only a teammate's live review covers is
never appended to that task and never claims or launches anything, whatever role your owner holds:
the Owner-role override stays a human act with a stated reason. It is recorded with its own outcome
and shows in `h9k status` as a needs-you row naming who mentioned which login, with a link to the
comment, and no command, because the pull request is a teammate's review and the reply happens on
GitHub; the row turns informational once that teammate's review has closed. A review request to you on a pull request a teammate's review covers mints your own task,
and a teammate's closed review never counts as yours having already answered a standing request. The one exception is a review that was yours and moved to a teammate (`h9k task take`, or your offer with `h9k task grant --to`): it still answers the standing request it was minted for, live or closed, so your fleet mints nothing more for it, and `h9k status` gives that request an outcome saying the review was handed to the teammate. A later GitHub request of you mints a fresh review.
When a reviewer is removed from a pull request, the sweep that recalls the assignment concludes only
the task it minted for that reviewer's login on this install; a teammate's replicated review of the
same pull request, and a task this node cannot yet attribute to an owner, are left untouched.
A task not yet dispatched is checked for a recall on every node of your fleet. Once its run has
started, only the node it is placed on checks (or, for a task with no placement, the fleet's
lowest-id node), so a recall on a dispatched task whose node is offline is recorded when that node
returns. A pull request the check has seen merged or closed is not read again for that task until
the daemon restarts, or until the pull request requests you again. The check reads all of a
project's pull requests in one GitHub call per sweep (split only past 50 pull requests); a pull
request that call cannot resolve is simply read again on the next sweep.

On a public repository, a review request or mention must come from a declared hall9k team member
before it mints and starts a task unattended — the bar is team membership, never GitHub collaborator
status, and it is matched on the author's numeric GitHub id, never their login. A private or
internal repository keeps the collaborator behaviour above by default: no membership check at all.
`h9k project set <name> --review-requires-membership on|off|default` (which also gates closeout's review
feedback, see `h9k pr feedback`) overrides that default in
either direction; `default` clears the override so the daemon decides fresh every sweep from a live
`gh repo view --json isPrivate` read, which `h9k project show` also reports alongside its own read
time. A non-member's (or a bot's) request still mints the `pr-review` task — it is published but
held but not queued, so no worktree, branch, or session exists yet, and `h9k task queue` is the human
go that starts it; `h9k status` shows it as a needs-you row naming the author and why. The first
sweep after a daemon restart, before this node has recomputed the project's declared member
accounts, skips a candidate that would otherwise need the check rather than guessing either way, and
retries it on the very next sweep.

On a fleet, exactly one node mints the task for a review request. The node whose id sorts lowest
among the owner's currently enrolled, unrevoked nodes mints on the first sweep that sees a request
no live task covers, exactly as a single-node install always has. Every other node records the
request as held for that leader and mints only on a later sweep where GitHub's own requested-at time
is older than the hold and still nothing covers the pull request, so two nodes watching one project
produce one task with no added delay instead of a twin the duplicate convergence pass must abandon.
The hold is `h9k config set --auto-pr-review-mint-hold <seconds>`, 300 by default (the poll interval
plus a two-minute replication allowance) and read once at daemon start; `0` means this node never
defers and mints on the first sweep whatever its rank. A single-node owner, a node whose trust chain
names only itself, and a node whose chain cannot be read all behave as the leader. While a request is
held, `h9k status` shows an informational row naming the leader node and the clock time the hold ends,
never a needs-you row, and `h9kd` logs one line when the hold starts and one when it ends in a mint or
in a covering task. A node that ranks below a peer which does not watch the project should set the
hold to `0`, since the peer never mints for it. Mentions are not held.

Every pr-review task the engine queues, from a review request or from a mention, is placed on the
node that minted it, the same placement `h9k task assign --node` sets, and `h9k task show` names that
node under "Placed on node". No other node of your fleet claims it from the queue, and a follow-up
lap dispatches on whichever node the task is placed on when the mention arrives, so moving the task
with `h9k task assign --node` (or a forced take or a grant) moves its follow-ups too. A task with no
placement, such as one queued before auto-queued reviews carried one or queued by hand without
`--node`, falls back to the fleet's lowest-id node for its follow-ups. The trade is that a review
placed on a node that is down is never picked up by a peer: it waits for that node to come back, or
for `h9k task assign <id> --node <node>` to move it. A review the membership gate parks carries no
placement, and queueing it by hand places it only when `h9k task queue --node` names a node.

One pr-review task per pull request per install stays waiting on it until it merges or closes,
whether or not anything was ever posted to it (Decisions Log #178, amending #160):
every review thread being resolved no longer ends the wait by itself, since a task that closed out
the moment it had nothing left to watch would leave a later mention with no live task to attach to.
`h9k task abandon` remains the one early exit.

Three things make that default safe to leave on:

- **Its state is always printed.** `h9kd` logs one line per project at start naming whether auto
  pr-review is on or off there and whether that is the project's own choice or the platform
  default; `h9k status` prints the same fact as one line per project; `h9k project show` always
  carries the Auto pr-review row with its effective value, its origin, and the command that
  reverses it.
- **No backfill.** A review request GitHub recorded before a project's registration — or, for a
  project that predates this behaviour, before it first ran on this install — never starts a task
  on its own, whatever the setting says. The cutoff is recorded once per install and never
  recomputed, so a fortnight-old request cannot be swept up as though it had just arrived.
- **Every request is recorded and shown, whatever the setting.** Each pull request GitHub requests
  a review of is recorded once, with its outcome, and appears on `h9k status`: as a needs-you row
  wherever nothing started, naming the lever that actually ends that wait — both commands where an
  explicit `off` is what held it, and `h9k task add --from-pr` alone where the cutoff above did,
  since turning the setting on would not start a stale request — and as an informational row
  naming the task and following it wherever one is running — never needs-you there, since the
  daemon is already doing the work. The row
  clears when the request is withdrawn, the pull request closes, or a task adopts it; turning the
  setting on clears an `off` row, and deliberately does not clear one held by the cutoff above —
  a stale request stays stale, so the row keeps naming `h9k task add --from-pr` as the only lever
  that ends it. Every row names the login GitHub made the request of rather than assuming it is
  yours: a row is kept per reviewer login, and two installs with two `gh` authentications can
  share one database. It is kept per observing project and install too, since a project's setting
  and registration and an install's own cutoff are what graded it — so a repository two projects
  both point at gets a row each, printed once where they agree and twice, each with its own
  project's lever, only where they genuinely disagree.

### Replying in a review thread

`h9k pr reply <task> --thread <node-id> --disposition fix|decline|route --body "<text>"` ·
`h9k pr reply <task> --review <review-url> --disposition fix|decline|route --body "<text>"` ·
`h9k pr reply-guard`

The platform's own posting path, and the only route a dispatched session has onto its own pull
request, inside a review thread (`--thread`) or at the top level (`--review`). It exists so exactly
one question can be asked before words leave the machine: whose is this? A **decline** or a
**route** into a thread a *person* opened, or onto a review body a *person* wrote, is refused
outright and recorded on the run. Telling a colleague their point does not hold is the owner's to
send, so the lap drafts the reply and parks it, and `h9k review resolve` sends it, edits it, or
drops it. A **bot's** thread or review posts a decline or a route at once, as it always has.

A **fix** reply posts nothing during the session, into a bot's thread or a person's. The command
vets the body against the writing conventions and records it on the run as held, because the
session never pushes: the platform does, after its gates, and a reply saying Fixed must not reach
the pull request before the fix does. After the push, only if it moved the pull request's head away
from the head the lap started from, the daemon posts the reply with one appended line naming the
push (the short shas before and after, and GitHub's compare link between them), resolves the
thread, and records the post. A post or a resolve that fails is logged with gh's error and leaves
that thread open without failing the run. A lap that ends without moving the head (a push whose tip
is the head it started from, a gate failure, a failed, abandoned or superseded run) posts nothing, a
parked run's reply waits for a later push, and a reply posts at most once. `h9k task show` lists each
held fix reply that has not posted with its thread and body, marked as waiting for the push or as
withheld with the reason. The session therefore does not resolve a fix's thread itself. A finding
the pull request already satisfies on the head the lap started from is not a fix: it is a decline
whose evidence names the commit that satisfies it.

Whose thread it is comes from the platform's own read of the pull request at the moment the lap
was dispatched, not from the session's say-so; the disposition is the session's word, so every
accepted reply records the claim and the daemon compares it against that thread's own closing
triage block: a held fix reply into a person's thread that the triage calls a decline or a route is
withheld, with a warning in the run log naming the thread. The park is enforced off that same triage
rather than off the session's closing verdict, so a lap that declined a person's thread and then
closed as though it were finished parks anyway, with a blank draft for you to fill in or drop.

**The review-body form.** A review's body is unthreadable, so its answer is one top-level comment
on the task's pull request. `--review` takes the review's own url
(`<pull request url>#pullrequestreview-<id>`) and posts a comment that opens with `On <url>:`, so
the reviewer never has to connect it back. Whose review it is comes from GitHub, read by the command
itself when it runs and never from the session: a Bot actor type or a known Copilot login is a bot,
any other author is a person, and a review GitHub returns with no readable author is a person's. A
review that is not on the task's own pull request, or that GitHub will not return, is refused with
nothing posted and nothing recorded. On a person's review a fix is held for the push like a thread's, then posts as the top-level
comment with the same push line; a decline or a route
posts nothing, is recorded as refused with the review's url and author as GitHub reported them, and
the lap drafts it into a `DISAGREEMENT:` block naming `review=<url>`. The run then parks, on a
review-feedback lap and a changes-requested lap alike, and sending the draft posts it as a top-level
comment naming the review. The park offers those choices only for a review GitHub itself reported (a
refusal record, or closeout's own changes-requested read), never for a url a session composed, and
it parks even when the session wrote no block or closed as though it were finished, with a blank
draft. A bot's review body posts a decline or a route at once. Every post, thread or review, goes through the
project's writing-conventions check first. One gap is named rather than closed: a lap that declines a
person's body point, never calls the form, and closes as resolved posts nothing and parks nothing,
because a body has no closing triage block to read a second source from; the prompt rule is all
that holds there.

`h9k pr reply-guard` is not a command you type: it is the PreToolUse hook every headless session
launches with, fresh build sessions and follow-ups alike, plus `h9k task start` and
`h9k task delegate`. It refuses the `gh` routes that put text on the pull request, on either shell
tool the session has: the reply and review routes inside a thread, and now the top-level ones too
(`gh pr comment`, `gh issue comment`, a write to the issue-comment REST endpoint, and the GraphQL
comment mutations), so the sanctioned route is the only one left. A search pattern or a commit
message that only names one of them is not refused, and neither is a read. The interactive
`h9k task drive` session, where you are present, does not carry it. The guard reads command text and
fails open, so it is a refusal of the ordinary routes rather than a sandbox.

### The claim gate

Every teammate runs their own install against their own database, so a Jira card, a GitHub
issue, or a Linear issue is the only record two machines share. `h9k project set <name> --claim-gate
off|tracker-assignee` (default `off`, the platform's original behaviour byte-for-byte) makes that
shared record the one act that hands out work: with `tracker-assignee`, a task linked to a card
or an issue is claimed on this install only while the tracker shows that item assigned to this
install's own tracker identity, so two teammates' installs cannot both run the same card.

The identity is read from the tracker, never typed and never matched by email or display name:
for Jira it is the `accountId` `/rest/api/2/myself` answers, captured at `h9k connection add
jira` and recorded on the connection (a connection registered before that read it live on first
use); for Linear it is the viewer's user id recorded at `h9k connection add linear` and compared
ordinally (a connection with no id is Unreadable and names that command, and no live viewer read
is made); for GitHub it is the login `gh` is authenticated as, read live on every check and
deliberately never stored, so a machine that re-authenticates as somebody else stops matching
immediately. Each check reads the item's assignee field and nothing else, so the one-time content
snapshot a task's adoption took is untouched. A GitHub issue may carry several assignees, and
being among them passes.

Every claim door re-checks. The dispatcher leaves a refused task Queued and says why once per
episode in the daemon log; `h9k task drive` and `h9k task start` refuse with the same wording and
exit 70. `h9k task queue` warns on stderr — naming who holds the item, or that nobody does, with
its link — and queues anyway, because the tracker is the go signal and the task is meant to wait
in the queue until it turns green. A queued task's own line on `h9k status`, `h9k task show` and
`h9k project show` says it is waiting for the tracker to show the item assigned to you, and names
the current holder when there is one. A task with no linked item, an untracked one, and a
`pr-review` task are all untouched: a pull request's own assignment is already auto-pr-review's
signal.

The gate itself never writes to the tracker and has no override flag. A tracker this install
cannot read holds the claim rather than releasing it — a gate that exists to stop two installs
running the same card must not let both through when the shared record goes dark — and the hold
quotes the tracker's own error and says what ends it: renew the connection's token with the
command printed, restore the connection, or wait out the outage, told apart so the remedy is never
a guess. A held task is re-read no more often than every three minutes rather than on every
five-second sweep.

**One command can move the tracker and the board together.**
`h9k task queue <id> --take` (Decisions Log #143, and `h9k task assign <id> --take` for a task you only hold) is the one write this feature makes, so
claiming stops being a two-place act: in a gated project it reads the linked card or issue fresh
and, when the tracker shows **no** assignee, writes this install's own tracker identity into the
assignee field, reads the item back, records what the read-back showed, and queues — so the gate
passes on its own and stops being what keeps the task in the queue. (It is the gate that stops
holding the task, not a promise the task runs now: a task with unmet dependencies still waits on
those, and the queue line above the take's own says so.)

By itself it only ever moves an item from unassigned to you. An item somebody else holds is refused
(exit 70) naming the holder, nothing is written, and the task is left exactly as it was, with one
exception: at a terminal, `h9k task queue` (with or without `--take`) and `h9k task assign --take`
name every holder as the tracker shows them and ask whether to reassign the item to you, defaulting
to no. Only that interactive confirm takes an item from another person, and nothing unattended does. "At a terminal"
means stdin, stdout and stderr are all terminals and none of `HALL9K_DISPATCHED_RUN_ID`,
`HALL9K_DETACHED_SESSION` or `CLAUDE_PID` is set, so a dispatched session, a contractor and an
orchestrator's shell are never asked. On a no, `--take` refuses as above and a plain queue warns and
queues. On a yes the item is read again and written only if the same holders are still on it; then it
is read back, and `TrackerAssignmentReassigned` records who was replaced and who holds it now. A task
already queued for you reaches the same offer through `h9k task queue <id>` and stays in the queue
with its rank and placement. When the ledger says another node holds the task, nothing is offered and
the line points at the cooperative take, `h9k task take <id> --reason "<why>"`, which also moves a
queued task placed on another of your own nodes when no node holds it (asking that node to hand it over when the task has no ledger record), asks for a review another of
your nodes claimed at the now speed, and runs a granted review again from the start on the asking
node. Jira and Linear
overwrite their one assignee; GitHub makes a single `gh issue edit` that adds you and removes every
holder, so this install never leaves the item half-changed by itself; a refused write names the
`gh issue view` that says who holds it now, because nothing reads the item after a failed write. An item already assigned to you writes
nothing and simply records what it saw. A tracker that cannot be read refuses too: a take that cannot see who holds an item cannot
know it is taking it from nobody. And an item that was unassigned a moment ago but comes back from
the read-back naming somebody else *beside* you is refused as well — two installs took it in the
same moment, so neither may claim it. That one is GitHub-only, because `--add-assignee` adds where
Jira's write and Linear's single-valued `assigneeId` replace, and the refusal names who else is on the issue and says to settle it with
them: your login is on the issue too, the take never removes an assignment from one, and re-running
would simply find it assigned to you both.

The assignee follows a claim and a give-back. A claim the daemon makes writes this install's
identity onto the linked item (the same unassigned-only write, whatever the project's gate); `h9k
task drive` and `h9k task start` only check the gate and write nothing. `h9k task abandon`, lease
expiry on a project whose gate is off, and `h9k task release` of a ledger holder this node still
names clear that identity again, and only ever this install's own. Releasing an interactive claim
leaves the assignee where it is. A finished item keeps its assignee, so on a gated project a
different install's later claim on that item is held until a person reassigns it in the tracker.

The write is a **field update and never a transition**: Jira gets an ordinary update carrying
`assignee` and nothing else, Linear gets an `issueUpdate` whose input carries `assigneeId` alone (a
release sends an explicit null, and the key needs write permission on the issue's team), GitHub gets
`gh issue edit --add-assignee`, and none of them touches the
item's status, labels or milestone — which state an item belongs in is your team's workflow. Be
aware, though, that your own board automation may react to an assignment; that is the one
consequence Hall9k cannot see. On GitHub, only a login that can be assigned on that repository — a
collaborator, or an organisation team member with access — is accepted, and GitHub's own refusal is
quoted verbatim when it is not.

Without the flag, an interactive `h9k task queue` in a gated project **offers** the same take on
an unassigned item (defaulting to no), and a non-interactive one warns and proceeds without
writing anything: Hall9k never writes to your tracker unless it was told to, and an unattended
process cannot tell it. `--take` on a project whose gate is off, or on a task with no linked card
or issue, is refused rather than quietly honoured — there is nothing for a take to unlock, and the
refusal says which of the two it was.

### Epics: naming a family of tasks

`h9k epic add | list | show | link-jira | close`

`h9k epic add --title "<name>"` requires the title, which is the epic's name.

An epic is a first-class named grouping of tasks (Decisions Log #100): its own id, title, and
Open/Closed state. Membership is optional and no-ceremony — a task joins or leaves at
`h9k task add --epic` / `h9k task revise --epic`/`--clear-epic` rather than through an epic
command — and must belong to the same project as the epic and target an Open one; a closed or
another project's epic is refused. `close` is the only way an epic ends, always an explicit human
act with a reason; there is no `reopen` yet, and nothing closes an epic automatically, including
its last member task closing out. `link-jira` is identity-only: a key or URL stored verbatim,
never read from or written to Jira — unlike a task's own `link-jira`, which reads the key back
through the registered connection before recording it. `h9k task list --epic <id>` filters to one
epic's member tasks; `h9k epic show <id>` answers the same give-me-all-tasks-in-this-epic question
with each member's state already composed.

In a project that belongs to a solution every epic is a solution epic (see
[Solutions](#solutions-grouping-one-repo-projects)). `h9k epic add --project <p>` creates one copy in
every member project this node holds, all sharing a solution epic key and the title, and names any
member this node does not hold, which gets no copy from it. A task joins one by naming the key (or a
fragment of it) or the id of any copy at `task add --epic` or `task revise --epic`, and joins its own
project's copy; a task from a project outside the solution, or a closed epic, is refused.
`epic show <key-or-id>`, `epic list`, `epic close` and `epic link-jira` treat it as one epic: one row
with the solution named, the tasks grouped by project (only projects this node has joined), a close that
reaches every copy this node holds, and a Jira link recorded on each. `h9k task list --epic <key>` lists
the tasks in every member project.

**One Jira card that needs many pull requests does not distribute across sibling tasks the way it
looks like it should.** A task's own `h9k task add --from-issue`/`--from-jira` and
`h9k task link-jira`/`link-issue` refuse to adopt a card another task already carries, unless that
holder has since been abandoned (Done still holds the reference) or is a Done `pr-review` task,
whose completed review does not hold its pull request hostage the way adopted work holds its
issue: one card, one owning task, by design, so a card never ends up with two sets of runs and two
closeout comments. A card that genuinely needs several tasks to satisfy (found by trial and error
against exactly that refusal) puts the link on the epic instead:
`h9k epic link-jira` records the card once at the epic level; exactly one member task formally
adopts it; every other member task carries the same card only in its agent context, not as a
second `ExternalReference`. The refusal a second task hits trying to adopt the same card is the
guard working as intended, not a bug to route around. The one exception is a solution epic: a second
task may hold the issue when it is in the same solution epic as every live holder and in a different
member project (one issue that needs a backend and a frontend change). The new task's epic is read from
`--epic` at add time and from the task at `link-issue`/`link-jira` time; a holder that is a member
project's task outside the epic is named with the remedy of joining it to the epic first, and every
other case refuses as above. At closeout a task in a solution epic closes its issue only if this node holds every member
project of the solution and every other task holding it is done or abandoned; otherwise it stays open and
the closeout log line says why. `task revise --epic`/`--clear-epic` is refused while it would take a task
out of the epic it shares an issue in. On a project tracked under `jira` or
`github-issues`, every sibling task must still publish with `--untracked` (below): it carries no
`ExternalReference` of its own, so the ordinary publish gate either refuses it or, taken past with
`--no-existing-item`, auto-mints a second card or issue for it instead.

### Solutions: grouping one-repo projects

`h9k solution add | init | list | show | link | unlink | rename | close | invite | join`

The ladder is solution, project, epic, task: a solution groups one-repo projects. It is not a
stream of its own. It is a membership team setting on every member project (the solution's key and
name, its open or closed state with a close reason, and every member by project key with its name
and repository URL), so it replicates with the projects and a node that holds any one member knows
the whole solution.

`h9k solution add <name> --project <p> [--project <p> …]` mints the key and writes the membership
into each named project's team settings in that one command. The name follows the rules a project
name follows (unique on this node, case-insensitive), and every solution command takes the solution
by name or by a prefix of its key. Each project needs a recorded project key (`h9k project join`, or
`h9k project assign-key` for the genesis owner) and a recorded repository URL, and belongs to at
most one open solution; a project already in one is refused, naming it and pointing at
`h9k solution unlink`. A closed solution does not hold its projects.

When a new member's repository owner or organization differs from every member that is already
there, `add` and `link` warn and ask. `--yes` answers the prompt, and a session that cannot prompt
refuses without it.

`link` and `unlink` bring projects into a solution and take them out; `rename` and `close --reason`
are explicit human acts. `unlink` clears the removed project's own membership and rewrites the rest,
and it refuses to remove the last member (close the solution instead). Closing is final, requires
its reason, and never happens on its own, not even when every member is archived. Each of these
rewrites the membership on every member in one commit, and refuses, naming the members, when any
member is not registered and joined on this node (`add` included), when a member no longer carries
the solution or carries a different copy of its record (let replication settle, then run it again),
or when the solution is already closed, which no command changes. One state replication never heals:
a project carries a copy of the record that the winning record does not list, because two nodes
rewrote the same solution at once. Every rewrite refuses while it exists, and the two ways out are
`h9k solution link <name> --project <project>` to bring it back in, or `unlink` to clear its copy
(which works on a closed solution too).

A member that is registered and joined here but has since joined another solution is listed on the
board under "Now in another solution", with the solution it moved to, rather than as not joined.

`h9k solution init <name>` creates or repairs the solution's thin home on this node at
`~/.hall9k/solutions/<name>` and reports each step the way `h9k project init` does; `add` runs it for a
new solution. The path is a convention, so nothing records it: a home is made at the slug of the name and afterwards found by the solution key its `AGENTS.md` names, so a rename keeps the home where it is and two names that slug alike get separate directories. The home holds an
`AGENTS.md` rendered from the membership (the daemon's home render sweep keeps it current), `skills/`,
`.claude/` and `recipes/` with the platform-written launch anchor and `settings.json` plus the seeded
`orchestrator-recipe-generator`, and no `repo/`, `ideas/` or `tasks/`. An `AGENTS.md` the platform did
not render at that path is refused before anything is written. `init` ends by printing the solution
window's launch line. `h9k solution show` prints the home's path on a `Home:` line, or says there is
none and names `init`; `close` leaves the home on disk, and `rename` leaves the old home where it was.
The `orchestrator-recipe-generator` skill run from the home writes the solution window's recipe: a
director of the member projects' orchestrators that sends each act belonging to a member to that
member's live orchestrator, prints the member's launch line from `h9k orchestrator project <member>`
when none is live, and registers no presence of its own. `h9k orchestrator refresh-anchors` also
refreshes the anchor in every solution home that has one.

`h9k solution show <name>` is the board across the members, grouped by project: each project's
rollup and task table are the ones `h9k project show` composes, every row a task id and a plain
description. A member this node has not joined is listed by name and repository URL, and a closed
solution shows its reason. `h9k solution list` lists the solutions this node knows (`--state
open|closed|all`, open by default). `h9k project show` carries a Solution row, and
`h9k task list --solution <name>` and `h9k epic list --solution <name>` narrow those lists to the
member projects known on this node. The write verbs are refused to dispatched sessions; `show` and
`list` are read-only there.

Epics in a solution are solution epics: `link` and `add` give a newly linked project a copy of every
open solution epic this node holds for the solution. `unlink` leaves the project's copies and every task
under them where they are, still shown on the solution epic; later solution epics and later closes no
longer reach it, and it may create project epics again.

#### Bringing a teammate in: `h9k solution invite` and `h9k solution join`

A teammate joins every member of a solution in one step instead of one `h9k project invite` and one
`h9k project join` per project.

`h9k solution invite <solution>` mints one member-of-project invite (role `member`) for each member
this node holds and in which this node's owner holds the owner role, through the same mint
`h9k project invite` performs, so the trust rules are the ones that command already has. A member it
cannot mint for (not registered and joined here, the owner role not held, or any other mint refusal)
is listed with that refusal's reason and left out, and the command fails when it minted none. What
it mints it prints once, as a single-line invite bundle that carries the solution's key and name and,
for each member, its project key, name, repository URL, base branch, and secret. The bundle holds live secrets, so
it is shown once with the same warning `h9k project invite` gives, and no secret is printed anywhere
outside it. A closed solution is refused, as every other solution verb refuses it.

`h9k solution join --invite <bundle>` takes that bundle as its only input; `--invite -` reads it
from stdin, which keeps the secrets out of shell history (pipe it in, for example
`pbpaste | h9k solution join --invite -`, because a terminal's line editor can cut a very long pasted
line, and a bundle grows by about 220 characters per member), and passing it on the command line prints
the same one-line warning `h9k project join --invite` does. It needs no solution record, membership,
or member project on the joining node: the member list travels in the bundle, because a node has no
membership record until the daemon's catch-up delivers one, and the solution appears on the node from
the membership itself afterward. For each member it looks for a local project by project key, then by
repository URL, and then:

- none found: it registers the member from the bundle's name and URL the way
  `h9k project add --repo-url` does (home, clone and all, on the base branch the minting node has
  the project on) and joins it with that member's secret;
- found but not yet joined: it joins it with that member's secret;
- already joined: it leaves it alone and does not spend the secret.

It never prompts. Every member ends in one of four states, which the report prints: registered and
joined, joined, already joined, or not finished. A member that does not finish (another local project
already has its name, the clone failed, there is no push access on its repository, or the secret is
spent or expired) is reported with its reason, which for a failed clone or home includes the git error,
and the hand command that finishes it. That command never asks for a secret, because the bundle is one
opaque line: it is `h9k project init <name>` first when the project is registered but its repository
or home is missing, `h9k project rename <name> <new-name>` first for a name collision, and then
running `h9k solution join --invite -` again with the same bundle, which retries only the members
that did not finish and does not spend the secret of one that did. The remaining members still
proceed, and the command exits non-zero when any member did not finish, including one whose home did
not finish building.

Each join is the ordinary per-project join, so each member still needs push access on its own
repository, and the minting node's daemon has to be running to vouch each join in on its next sweep.
Nothing in `join` waits for that, so a member is joined on the teammate's node before the minting
node has vouched it in. Both verbs are refused to dispatched sessions.

### Working a task interactively

`h9k task drive <id> [--print-prompt | --direct-launch] [--acknowledge-unmet-dependencies] | register-session | verify | deliver [--pr-summary <file>] | delegate | handback | release`

An operator can work a Published, Queued, or already-Blocked task in their own terminal instead of dispatching it
headless (Decisions Log #122). On a Published task assigned to nobody, `drive` queues it for the
operator's own owner and claims it interactively in one atomic event append: the task is never
observably Queued in between, so the dispatcher can never win the race to it. An unmet
dependency — whether just discovered here or already sitting Blocked from an ordinary
`h9k task queue` or a handed-back or retried claim — warns rather than refuses outright: the
platform names every open blocker, and
`--acknowledge-unmet-dependencies` is the human's recorded override to claim it anyway. Not needed
twice: an acknowledgment this task already carries from an earlier claim on the same still-open
blockers is honored without asking again, and `h9k task show` names whether a claim's own
acknowledgment was given fresh or carried forward from an earlier one (design ruling R7). `h9k task
queue` and `h9k task publish --queue` are unchanged and remain the headless dispatch triggers —
edges still gate automatic dispatch exactly as before; only this deliberate human claim gets the
warn-and-proceed path. Either way, `drive` cuts the same branch and worktree headless dispatch
would, and by default prints the worktree, the branch, and one line to paste into a terminal.
That line `cd`s into the worktree and starts Claude Code with the run's settings file, a session name,
`--dangerously-skip-permissions` only when the project allows it, this node's build model and effort
named explicitly (the pair a headless build of the task would get; with no effort set anywhere it names
none and says the model's own default applies), and `--append-system-prompt-file` pointing at a task
anchor written into the run directory. The anchor has the session register itself first
(`register-session`, which records its own process identity from `CLAUDE_PID` against the claim), read
`h9k task next` before every move, and carry out the human's instructions one phase at a time without
advancing any of them unasked: "do the build" is building in the worktree or `delegate`, "run review" is
`deliver` then `h9k review proceed`, and "fix it myself" is `h9k review fixed`. If the project home has
`recipes/task-drive.md`, the anchor tells the session to read and follow it. `--print-prompt` prints
the starting prompt for pasting into a session the operator starts themselves instead (that session
also begins with `register-session`); that prompt, and the one `--direct-launch` hands its process,
come through the same code path headless dispatch uses, with its working rules swapped for an
attached operator. `--direct-launch` keeps the old behavior (a regular interactive
Claude Code session `drive` launches and waits on itself) for one release, and re-running `drive`
under it resumes the most recently recorded session's own conversation (falling back to a fresh
session, announced, only when the recorded one cannot be resumed). The claim is held by the human,
not a process either way, so closing the terminal is a normal way to leave and re-running `drive`
re-enters the same worktree at any stage before the pull request opens: the line then resumes the
registered session's conversation with `--resume`, keeping the anchor, settings, model and effort, and
the fresh line is printed beneath it for when that conversation cannot be found. A task whose pull request
is open is driven too: `drive` records a manual reopen and the interactive claim in one append, checks out the
pull request's branch the way a headless follow-up lap does (and says in one line when it left the tree behind
origin or reset it), and writes a follow-up anchor naming the pull request, its readable threads, the last
closeout observation, any triage report, and the project's commit style. Closeout then watches that pull request
for a merge or a close and does nothing else while the claim is held; `deliver` pushes through the opener's push
guard onto the open pull request before the gates and review run, and returns the task to Done afterwards;
`release` gives the pull request back to closeout (refusing when the branch holds commits beyond its pushed
tip, and refusing `--unassign`), and `handback` queues a headless follow-up lap on the pull request's branch.
`h9k task start` still refuses a task with a follow-up branch. See
[Iterating on an open pull request](operations.md#iterating-on-an-open-pull-request).
`register-session` is accepted at the same
stages, the gates and review included; after `deliver` it records the session and its name and nothing
else, leaving the run's state and the review sessions it already has as they are. `deliver
--pr-summary <file>` takes a file composed with the `pr-summary` skill (a `Title:` first line, a blank
line, the description), which becomes the run's pull request summary, so the pull request is built from it
exactly as from a headless session's. From there, `verify` runs the
project's gates on demand, `deliver` pushes the branch and hands the claim into the standard
delivery pipeline, `delegate <id> --note "<text>"` dispatches a headless build contractor onto this
same run, worktree and branch for one phase while the task stays claimed interactively (design
ruling R6; the claim's own registered session may run it, and the contractor then sends that session its
claimed and done milestones) — distinct from `handback`, which ends interactive mode outright — `handback` releases
the claim to a headless agent partway through (resuming the
branch), and `release` gives an untouched claim back to the queue. `handback`'s pickup speed is a
three-way choice (Decisions Log #127): no flag is the normal rotation, unchanged; `--first` records
the queue-first marker so the next free dispatch slot takes the task regardless of assignment age;
`--now` dispatches it immediately instead, ceiling-exempt, through the same mechanism
`h9k task start` uses — refused together with `--first`.

### Skipping straight to the pull request

`h9k task skip-to-pr <id> [--reason "<text>" | --no-reason] [--reason-by-agent] [--pr-summary <file>]`

`skip-to-pr` is for the day a task has earned its pull request without the rest of the pipeline.
It opens the pull request at once on a task whose interactive flag is on, bypassing any gates still owed, every
review track, the final pass, and the settling gate, and it **records** the bypass as a manual-override
event on the run that names who skipped it, when, why, and what was skipped. Nothing is skipped quietly.
The skipped list is computed from where the run stood, so it names the gates only when the run had not
passed them, and each review track by name from the lenses the run's recorded review stage composition
still had active. It is refused on a task whose interactive flag is off, on a pr-review task, and on a
spike, since neither of those opens a pull request of its own.

It has two doors. From the build, under your claim, it delivers through the same code `deliver` uses (the
same refusals, the uncommitted-file check, the push, the `--handoff` text or prompt, and token recording)
and records the override in the same step. Otherwise it runs at any review park on the run, whether an
interactive boundary or any other park. At the gates-to-pull-request park and at a task's human gate, where review has already
settled, it refuses and names `h9k review proceed`, because there is nothing left to skip. While a gate or
a review session is live it refuses and says the next park will offer it.

A reason is optional but always asked for. `--reason "<text>"` records one, `--no-reason` records none, and
with neither flag a terminal is prompted ("Reason (leave blank for none):"). With no terminal, such as an
agent's shell, the command refuses and names both flags. `--reason-by-agent` marks a reason that the driving
session wrote rather than you, and the record says so wherever it is shown. The override covers only the run
it was recorded on, so a later run of the same task gets its full review. It adds nothing to the pull
request: whether the description mentions the skip is your call, written in your own `--pr-summary`.
`h9k task show` (the pre-PR review line and the passage section) and the orchestrator feed each name who
skipped, what was skipped, and the reason or "no reason given". The daemon opens the pull request on its
next sweep, with no gate run and no review or fix session dispatched.

### A deliberate human kick-off

`h9k task start <id> [--acknowledge-unmet-dependencies]`

`start` dispatches a Published, Queued, or already-Blocked task on the spot, headless, instead of waiting on the
dispatch queue or working it interactively. It reuses `drive`'s own claim shape exactly — the same
ceiling-exempt sentinel `NodeId`, so every lever above (`verify`, `deliver`, `handback`, `release`,
the stale-claim nudge, and re-entering with `drive` itself) accepts a start-it-mine claim on the
identical terms an interactive one already gets — but launches the
agent headless and detached (`claude -p`) under the `<task-shortid>-build` name, addressable on the
session mesh, rather than attached to the caller's terminal, and returns as soon as the process is
confirmed alive rather than waiting for it to finish. Shares `drive`'s own warn-then-acknowledge
shape for an unmet dependency, on a Published task and on an already-Blocked one alike (a task
already sitting Blocked from an ordinary `h9k task queue`, or from a handed-back/retried
deliberate claim): the platform names every open blocker, and
`--acknowledge-unmet-dependencies` is the human's recorded override to start it anyway. Not needed
twice: an acknowledgment this task already carries from an earlier claim on the same still-open
blockers is honored without asking again, whichever of `start` or `drive` gave it. Refused otherwise
on Draft, a pr-review task, a reopened task's follow-up branch, and any task that already carries a
live claim; there is no re-entry path the way `drive` has one — a fresh claim on an already-Blocked
task is exactly what its Blocked entry is, not a re-entry. Giving the claim back (`handback`,
`release`, `retry`, or `pr resolve` reopening it) lands the task on Blocked rather than Queued when
the acknowledged dependency is still open, since only `h9k task queue` clears that snapshot — and
the acknowledgment itself stays on record for whichever command reclaims it next. See
[PLAN.md Decisions Log #125, #128](../PLAN.md).

### Logging an outside interaction

`h9k task log-interaction <task> --party "<who>" --summary "<what happened>" [--human-directed --reason "<why>"]`

The escape-hatch invariant's own CLI gate (PLAN.md §16 #123): every dispatched agent's prompt
states that any interaction with a party outside its own session — another agent session reached
through the mesh, a human steering it that way, an external service — is logged through this
command unconditionally, even one the interacting party asked it to keep quiet. `--human-directed
--reason "<why>"` records that a human, not the agent's own judgment, directed the interaction or
its outcome, so the record says so plainly rather than letting a human's own call read as the
agent's independent decision. Unlike `write-jira` or `link-issue`, this is not an observation gate:
there is nothing external here to verify the claim against, so the platform records only what its
own channels can see, honestly — best-effort by construction, not enforcement.

### Task notes

`h9k task note <task> "<text>"` · `h9k task notes <task>`

Task notes are short notes that a task's working sessions leave each other (see
[concepts.md](concepts.md#task-notes) for what they are and what they are not). `note` records one
on the task's own stream and prints its id. It works from a plain terminal, an attended session and
a dispatched session, on a task in any state. Blank text, or text over 1,000 characters, is refused
naming the limit, and nothing is recorded. Inside a dispatched session it works on that session's
own task only; on any other task it is refused, naming both tasks. A note is permanent and public
(it lives in the project's shared ledger), so it never holds secrets, credentials, personal data,
customer details, or another project's name. A claim meant to outlive the task belongs to
`h9k learn` instead.

`notes` is for a person. It prints the task's notes newest first, each with its id, time, author,
session, source (the verb, or a session's closing block) and provenance mark, and then the notes of
the other tasks in its epic in the same project. A note that the trust rule holds out of prompts is
still shown here, marked HELD, and control characters in a note act on no terminal. `notes` is
refused inside any dispatched session, review or not, as `h9k logs` is, with a message saying that a
session receives notes through its prompt; a plain terminal and an attended session are unaffected.
`h9k task show`, `task next`, `task list`, `status`, `epic show` and `orchestrator feed` print no
note text. The daemon also records a note for each bullet in the closing block a build, follow-up or
fix session may end its final message with, and the prompts that carry notes are bounded by caps
that are constants rather than `h9k config` settings.

Each note is listed with its **outcome**, which says what the closeout promotion step made of it:
`kept as lesson <id>`, `dropped (<reason>)`, `held` when this node's trust rule keeps it out of
prompts, or `undecided` when no step decided it (the task has not merged yet, the note was recorded
after the step, or the daemon stopped or was killed during it). The step itself needs no command. When
the daemon observes the merge that closes a task out and the task holds a note this node may offer, a
small background session reads the objective and up to 30 of the task's own notes and may keep one.
The default for every note is drop, at most one lesson comes out of a task, and a kept note becomes
one self-contained claim of at most 800 characters, made only of words the note holds. Only a task whose scope reaches the team runs the step. The lesson is live at once and a person retires
it with `h9k learn retire`; `h9k learn show` prints the id of the note it was promoted from and of
that note's task, and no note text. `h9k task show` prints the step's outcome and counts. If the
daemon stops or is killed during the step it records nothing, and the task's notes read as
undecided. `NotePromotionTimeout` bounds the session (see [operations.md](operations.md)).

### Messages: node-to-node notes

`h9k message send <text> --to <audience> [--about <id>] [--project <PROJECT>]` · `h9k messages [--project <PROJECT>]` · `h9k message show <id> [--project <PROJECT>]` · `h9k message handle <id> [--project <PROJECT>]`

The successor to `notes/node-mailbox.md`'s GitHub-issue workaround (idea 202383dc, M1b): `send`
queues an envelope in this node's own store (no git, no network wait) and the daemon's own
message sweep is what actually lands it in this node's outbox, on a jittered cadence (15 to 25
seconds while there is something to send or read, 30 to 45 seconds when idle, immediately again
the tick right after this node's own push). `--to` addresses a specific `node:<node-id>` (the full
id: `h9k status` prints only its short form; `h9k project join` prints the full id), every
node an owner reads from with `owner:<fingerprint>`, or the whole project with the literal word
`project`; `h9k owner show` prints a root fingerprint.
`--about <id>` carries a task or idea id through as-is for the reader to act on. `messages` lists
what has arrived, clipping each body to sixty characters; `message show <id>` prints one note in
full — sender, project, kind, about-task, times, whether it is handled, and the whole body on its
own lines, written plain to stdout so its line structure survives a caller that is not a terminal.
Reading is not handling, so `show` never marks anything: `handle <id>` is the explicit act, never
implied by `messages` or `show` having merely printed the note. The orchestrator feed's own line
for a received note opens with the same id, so a window goes from the courier's delivery straight
to the full text. Project-scoped end to end (idea 202383dc, M2): a node registered to
several projects sends and reads each one's messages through its own repository, `--project`
names which one (defaulting to this node's only eligible project when there is exactly one), and
`messages`, `message show` and `message handle` all take `--project` to filter or disambiguate
(see [scope.md](scope.md)).

### The distributed team: identity, fleet, and holding

Every command that involves more than one machine or more than one person, in one place, one
sentence each, in the order a newcomer meets them. The model behind them is
[Identity, fleet, and team](concepts.md#identity-fleet-and-team); the prose for the commands that
also appear elsewhere on this page stays where it is.

**Joining, identity, and membership**

| Command | What it is for |
|---|---|
| `h9k project join <project>` | Generates this node's signing key the first time it runs, writes this node's identity into the project's ledger (including the GitHub login and account id this install's connection observed, as a claim the node signs for itself), and establishes your owner root when the project has no owner yet. |
| `h9k project join <project> --owner <fingerprint>` | Claims an existing owner root instead of establishing a new one, unverified until a node already enrolled under that root vouches for this one. |
| `h9k project join <project> --invite <secret>` | Proves you hold a single-use secret from `h9k node invite` or `h9k project invite`, so the minting node's daemon vouches you in with no further prompt. Pass `-` to read the secret from stdin instead of argv, keeping it out of shell history; passing it directly still works but prints a one-line warning. |
| `h9k project join <project> --from-project <name>` | Names the registered project whose ledger already vouches for this node, so the vouch is carried into a brand-new project's ledger without the root-holding node ever touching it. |
| `h9k project add --invite <token>` | Registers a project and finishes the join in the same call with an invite, which is the flow when the project belongs to someone else. |
| `h9k project assign-key <project>` | Backfills the project's generated key on a ledger that predates it, once, before the first `project invite` on an adopted project. |
| `h9k project members <project>` | Lists the members the ledger currently shows, each with its root fingerprint (and, underneath, the newest display name declared across that root's own nodes, when one is declared: a label only), its role (owner or member), the GitHub accounts its nodes declare, its fleet of nodes, and how each declared account stands against the collaborator roster (push confirmed, read only, not a collaborator, or unchecked here). |
| `h9k project member remove <project> <fingerprint>` | Removes a member by deleting its file from the members ref, refused unless this node's own key is a live root key of an owner-role member. |
| `h9k project member reaffirm <project> <fingerprint>` | Rewrites a member's own file with a fresh, root-signed commit that bumps `issued_at` while keeping its role unchanged: for re-landing a member file whose last write was signed by a node that is now merely vouched rather than a live root key. Root-only, the identical gate every members-ref write now applies. |
| `h9k project member approve <project> <invite-id>` | Approves an owner-role invite that was minted on another node of your fleet, run on the root node, which is the one `h9k project members` marks `(root)`. The root holds the request until the invite itself expires, so approval can come at any point in that time; a member-role invite needs no approval and completes once the root node's daemon next runs. On a node that holds no such request the refusal names the node that does. |
| `h9k project invite <project> --role owner\|member` | Mints a single-use invite secret, printed once, for a new project member, whose role is `member` unless `--role` says otherwise. |
| `h9k node invite` | Mints a single-use invite secret, printed once, that lets a new machine of yours join your fleet on every non-archived project you are registered to. |
| `h9k node vouch <node-id>` | Vouches a node into your fleet by writing its id and public key into every non-archived project you are registered to, and prints its key fingerprint. |
| `h9k node revoke <node-id>` | Revokes a node from your fleet, effective at the next ledger read on any machine, and undone by vouching for the same node id again. |
| `h9k owner promote [--yes]` | Promotes this node's own vouched key onto the owner's ranked root-key set, once it holds a live successor record: writes a rotation into every non-archived project you are registered to, computing the key it supersedes separately in each. Prints every project it will write to and the key each write supersedes before asking to confirm; refused outright without `--yes` in a session with no terminal to ask on. A re-run only writes to projects still missing the rotation. |
| `h9k owner show [owner]` | Prints an owner's id, which is their root fingerprint and the value `--owner` and `--to owner:` take, along with their projects, linked GitHub accounts, this node's key path and public key, and every preference their work runs by. |
| `h9k owner set [owner]` | Changes an owner's standing preferences; its `--rerequest-review`, `--voice-skill`, `--clear-voice-skill`, `--persona`, `--clear-personas`, `--display-name`, and `--project` options are described under [Projects, owners, connections](#projects-owners-connections). |

**Keeping the fleet's stores whole**

| Command | What it is for |
|---|---|
| `h9k project reconcile <project>` | Asks every node of your own fleet for everything it holds of the project, which is the lever for a reconcile that `h9k status` reports stalled. |
| `h9k project pull <project> --since <sequence>\|all` | Asks the project's other members for history this node's own catch-up would never ask for by itself, with `--since` required so that you choose how far back. |
| `h9k task pull <task-id> --project <project>` | Asks the project's other members for one task's whole event stream when this node does not hold it. |
| `h9k task pull <task-id> --again` | Closes a request that is still outstanding as superseded and asks afresh. |

**Messages between nodes**

| Command | What it is for |
|---|---|
| `h9k message send <text> --to node:<node-id>\|owner:<fingerprint>\|project` | Queues a note for one node, for every node an owner reads from, or for the whole project, and the daemon's next sweep sends it. |
| `h9k message send <text> --about <id>` | Carries a task or idea id through with the note for the reader to act on. |
| `h9k message send <text> --project <project>` | Names the project the note belongs to, required when more than one project is registered on this node. |
| `h9k messages` | Lists this node's received messages that are still unread. |
| `h9k messages --all` | Includes the messages already handled alongside the unread ones. |
| `h9k messages --project <project>` | Lists only one project's received messages, where every project's show together by default. |
| `h9k message show <id> --project <project>` | Prints one received note in full without marking it read, and `--project` only matters when a short id matches in more than one project. |
| `h9k message handle <id> --project <project>` | Marks a received note handled, which nothing else ever does for you, and takes the same `--project` narrowing as `message show`. |

**Who holds a task**

| Command | What it is for |
|---|---|
| `h9k task queue <id> --node [node]` | Queues the task and places it on one node of your fleet so only that node claims it, and a bare `--node` clears the placement. `h9k task assign <id> --node [node]` does the same placement for a task that is already queued. |
| `h9k task dequeue <id> --reason "..."` | Takes a queued or blocked task back to Published and keeps its assignee. Refused on another owner's task unless an Owner-role member passes `--holder <name>` with `--reason`. |
| `h9k task take <id> --reason "..."` | Asks the node that holds a task to hand it over, and the project's take policy decides how that node answers. Within your own fleet, a queued task placed on another of your nodes that no node holds moves to this node at once. A task with no ledger record, which is every auto-created review, is moved by the node it is placed on instead: that node hands it over as soon as its daemon reads the request, unless it has already claimed the task. That way nothing lets both nodes claim it, and a review another of your nodes claimed at the now speed is asked for from the node its run is on. A granted review runs again from the start on the asking node. A teammate's pr-review task is asked for the same way: from its holder, from the node its now-speed run is on, or, while it is queued, from the node it is placed on. A queued review placed on no node sends nothing and says there is no node to ask. Granted, the review is yours alone: it is assigned to you, queued, and claimed only by your fleet, and your teammate's commands and fleet leave it be. The take is refused before anything is sent when you already have a live review of the same pull request, and their node refuses while any run of the review is live on any of their nodes. A review they offered you is granted under either take policy. |
| `h9k task take <id> --force --reason "..."` | Overrides the holder on your own judgment when it has gone quiet, refused unless your root holds the owner role. |
| `h9k task grant <id>` | Grants a cooperative take request that the holder's take policy parked for a person. For a teammate's request for a pr-review task, it is refused while any run of the review is live on any of your nodes, naming the run's start time. |
| `h9k task grant <id> --to <member> --reason "..."` | Offers your own pr-review task to a named teammate before they ask. The offer is recorded against their owner root fingerprint and honoured only for a take request whose verified root is theirs, under either take policy; it shows in their `h9k status`. It is refused while any run of the review is live, and when the teammate already has a live review of the same pull request. It ends when they take it, when the review moves to anyone, when it is Done or Abandoned, or when you offer it again. |
| `h9k task refuse <id> --reason "..."` | Refuses a parked take request and tells the requester why. For a teammate's queued pr-review task that no node holds, the node it is placed on answers. |
| `h9k task handoff <id> --text "..."` | Leaves a note for whoever holds the task next, from the current holder only. |
| `h9k task handoff <id> --file <path>` | Reads that note from a file instead of the command line. |
| `h9k task handoff <id> --to <owner>` | Sends the nudge that a note was left to one owner's fleet, by root fingerprint, instead of to the whole project. |
| `h9k task release <id>` | Beyond its ordinary use, releases just the ledger holder of a task this node still names itself holder of but does not have claimed (any state but Claimed), leaving the task's own state as it was. The dispatch sweep does this by itself for a Queued task placed on another node. |
| `h9k task list --state HeldElsewhere` | Lists the claimed tasks that another node holds, and `--state attention-heldelsewhere` selects the same group the status pane counts. |
| `h9k project set <project> --take-policy auto\|ask` | Chooses whether this project's holder answers a cooperative take request itself (`auto`, the default) or parks it for its person (`ask`). |
| `h9k project set <project> --take-timeout <minutes>\|default` | Sets how long a take request waits for an answer before `--force` is named as the way on, thirty minutes by default. |

**How far an idea or task travels**

| Command | What it is for |
|---|---|
| `h9k idea scope <id> private\|fleet\|team` | Sets how far an idea's events travel: only this node, every node you run, or every project member's fleet. |
| `h9k idea share <id>` | Sets an idea's scope to `team`, the one door onto team scope an idea has. |
| `h9k idea set-private <id> on\|off` | Keeps an idea on this node with `on` or returns it to fleet scope with `off`, and is kept as an older spelling of `idea scope`. |
| `h9k task scope <id> private\|fleet\|team` | Sets how far a task's events travel, with `team` one-way once set. |
| `h9k task share <id>` | Sets a task's scope to `team`, which lets a draft reach the team before it is published. |
| `h9k task set-private <id> on\|off` | Keeps a task on this node with `on` or returns it to fleet scope with `off`, and is kept as an older spelling of `task scope`. |

**Settings for messages and invites**

| Command | What it is for |
|---|---|
| `h9k config set --message-poll-active-min <seconds>` | Sets the fast end of the message sweep's jittered cadence while this node has something to send or read, 15 seconds by default. |
| `h9k config set --message-poll-active-max <seconds>` | Sets the slow end of that active cadence, 25 seconds by default, which may not fall below the floor. |
| `h9k config set --message-poll-idle-min <seconds>` | Sets the fast end of the cadence for a node with nothing to send, read, or hold, 30 seconds by default. |
| `h9k config set --message-poll-idle-max <seconds>` | Sets the slow end of that idle cadence, 45 seconds by default, which may not fall below the floor. |
| `h9k config set --auto-pr-review-mint-hold <seconds>` | Sets how long this node holds a GitHub review request that a lower-ranked node of the same owner is expected to mint the task for, 300 seconds by default. `0` means this node never defers. |
| `h9k config set --session-containment <true\|false>` | Turns the macOS signal fence around every daemon-dispatched agent session on or off, on by default. Read at the daemon's next start; inert on Linux and Windows. |
| `h9k config set --invite-expiry-hours <hours>` | Sets how long a newly minted invite stays valid, 72 hours by default. |
| `h9k config set --release-check-interval-hours <hours>` | Sets how many whole hours the daemon waits between checks for a newer hall9k release, 6 by default, from 1 to 8760. The daemon only reports what it finds, through the orchestrator feed, `h9k status` and `h9k doctor`; it never updates anything. |

### Recovery

`h9k run kill` · `h9k task retry | resolve | abandon | take` · `h9k pr resolve` · `h9k review resolve` ·
`h9k review proceed` · `h9k review fixed` · `h9k task skip-to-pr`

`h9k run kill <task-or-run-id> [--reason "…"]` is the run-level stop, distinct from `h9k task
abandon`'s task-level walk-away: it ends a run's live agent process tree on this machine and
records the run **Killed** (never **Failed**), while the task itself lands exactly where any
other run failure leaves it, **Failed**, with `retry`, `resolve`, and `abandon` all still open.
Refused when `h9kd` is not running, since a stopped daemon supervises nothing.

Nine levers, and picking the wrong one loses work. [operations.md](operations.md#the-recovery-levers)
is the decision table. The ninth, `h9k task take`, is the only one that reaches across nodes: it is
the way on for a task another node holds and cannot finish, cooperative first and `--force` when the
holder has gone quiet ([Identity, fleet, and team](concepts.md#identity-fleet-and-team)). Two are
interactive mode's own: `review proceed` is the bare-approval lever
for a routine phase-boundary park, alongside `review resolve`'s redirect verbs, and `review fixed`
is the newest — you did the fix yourself, in your own worktree, and the review agents check it the
way they would check a fix session's. It applies at the review-verdict-to-fix boundary (on
either side of the pull request) and at the boundary before the pull request opens ([the human
gate](#the-human-gate), or interactive mode's gates-to-pull-request park), refuses over an uncommitted worktree, and refuses an unmoved
branch tip unless `--no-change "<why>"` says why. `review resolve` also carries the one lever whose
effect another person sees: on a park where a lap deliberately said nothing to a human reviewer —
a disagreement with their changes-requested finding, or a decline or route of a thread they
opened — it takes `--post-reply-as-written`, `--post-reply "<text>"`, or `--post-nothing`
alongside your verdict, and that choice is the only way those words ever reach the reviewer.

`h9k pr feedback <task> [<feedback>] [--go | --decline]` answers feedback from outside the project's
roster (the trust chain's declared GitHub accounts, matched on numeric account id). On a public
repository, or wherever `--review-requires-membership` is on, closeout dispatches no lap for a
non-member's changes-requested review or unresolved review thread and no session reads it. It raises one
needs-you item per review or thread on `h9k status` (the reviewer's login, the kind of feedback and
its link, never its text), and a pre-approved task does not merge while one is undecided. `--go` has
the next poll dispatch one fix lap carrying that feedback, even if the head has moved since;
`--decline` dispatches nothing, releasing a review's merge hold while a declined thread stays
unresolved and keeps holding it. Name the feedback by its link or thread id, or an unambiguous
fragment; with no feedback named the command lists what the task holds. Only the task's owner can run
it, and the go replicates as an owner-only act.

`h9k pr resolve <task>` dispatches a follow-up lap onto a done task's existing pull request branch and
resets the closeout monitor's automatic retry budget. The flag says which problem the lap is for:
`--checks` dispatches the fix-the-CI prompt when the pull request's checks are failing, and
`--rebase` dispatches the rebase-onto-main prompt when its branch conflicts with its base, for when
you see the conflict before the closeout monitor's next inspection does, or when it is behind its
base on a project whose merge method is semi-linear and the daemon's own rebase onto the base tip
could not be completed, which parks the pre-approved merge. With neither, the
lap resolves review comments. On a task you are driving by hand (its interactive flag is on),
closeout only reports what it finds and holds a pre-approved merge, and `h9k pr resolve` is your go:
in any of its forms it clears the interactive flag, recorded as `h9k task revise
--clear-interactive-mode` records it and in the same append as the reopen, and then dispatches the
lap, so the follow-up and the closeout after it run fully automatically, a pre-approved merge
included. The lap starts from the closeout triage report when one exists. A changes-requested review
or a stacked parent that moved is not a lap any `pr resolve` form dispatches; for those the row names
`h9k task revise <id> --clear-interactive-mode`, after which the next poll dispatches the lap.
`h9k task resolve <id> --pr <url>` is the attestation exit from a
Failed task, and `--pr` records where the work landed.

### The human gate

`h9k task add --human-gate` · `h9k task revise --human-gate | --clear-human-gate` · `h9k review brief` ·
`h9k task drive` · `h9k task run-local` · `h9k review proceed | resolve | fixed`

A task marked with `--human-gate` stops once, after automated review has settled and before its GitHub
pull request opens, so its owner can read a short briefing, walk and run the branch, and then approve,
change, or discard it from inside hall9k. The stop is per task and never a project or node default,
because a stop on every task makes the owner the bottleneck. It is not interactive mode: that flag parks
at every phase boundary, while the gate wants exactly one stop, so a task may have either, both, or
neither, and a task with both stops once at this boundary rather than twice. A task without the flag
moves through review and opens its pull request exactly as it always did. `--human-gate` and
`--clear-human-gate` work on any live task whose pull request has not opened; a pr-review task and a
spike refuse the flag.

A gated run parks at the boundary under any review stage composition, including `none`, however review
ended, and only an answer given at this boundary releases it: an earlier `h9k review resolve
--merge-ready` does not. The park pushes nothing and opens nothing, `h9k status` lists it as needing
you, and `h9k task next` lists the choices. A follow-up run on a task whose pull request is already open
never stops here. Clearing the gate while the run is still in review lets it open its pull request without
stopping, and clearing it at the park does not release the park. `h9k task skip-to-pr` from an earlier
park still opens the pull request without stopping, since it is your recorded override, and at the gate
itself it refuses, because nothing is left to skip.

`h9k review brief <id>` prints the briefing, at this boundary and at interactive mode's gates-to-pull-request
boundary, and refuses anywhere else, naming `h9k task next`. It is read-only, needs no GitHub pull request,
and calls no GitHub. In order it gives the opening paragraph of the run's own `pr-summary.md` (the first
paragraph of its body that is not a heading, at most 150 words, cut with a pointer to the full file), the
objective and criteria, how review settled (the settlement word, the cycle count, and the findings left
unfixed with a pointer to the merged report), the commits oldest first with a total of files and lines
changed (a count past 20 commits), and then the worktree path, branch, base commit, and head commit,
ready-to-paste `git difftool` lines that open the whole change and each commit in the compare tool git is
configured to use (hall9k records no editor setting of its own), how to run it, how to step in, and your
choices. A run with no summary says so and still prints the rest, and a summary older than the branch (the
tip commit was authored after it was written, which a rebase alone never causes) says so. For a gated
task the build and fix prompts ask that the `PR SUMMARY:` body open with a plain, behaviour-first
paragraph of at most 120 words, and the gate starts no session of its own. It answers only on the machine
that holds the worktree and names the node that does elsewhere.

To run it, the briefing names `h9k task run-local <id>` when the project has a run skill, which works at the
gate on a run a headless dispatch holds and refuses while the run's gates or sessions are working; a launch
still up when the run leaves the gate is stopped and recorded before any gate or session starts in that
worktree. When the project has none, the briefing says so and names `h9k project set <name>
--discover-run-skill`, and every outcome still works. To step in, `h9k task drive <id>` at the gate prints a
launch line for an attended session in the run's worktree, whose anchor names the gate, the briefing, and
the outcomes, and tells it to leave the worktree alone once a lever has handed the branch back. The session
registers nothing, and entering or leaving it changes neither the claim, the interactive flag, nor the park.
At every other park on a headless run `drive` refuses as it always has, and it refuses a task held by another
owner or a machine that does not hold the worktree.

The outcomes, which the park reason, `h9k task next`, `h9k status`, the briefing, and the step-in anchor
all offer identically:

| Outcome | Command | What happens |
|---|---|---|
| Approve | `h9k review proceed <id>` | The pull request opens on the next sweep and the task continues as any other, including a pre-approved task merging under its own rule. `h9k task show` names who approved and when. |
| Change by session | `h9k review resolve <id> --needs-fixes "<what to change>"` | A fix session carries the text, the gates run, a review pass reads the fix however review ended before, and the run stops at the gate again. |
| Change by hand | commit in the worktree, then `h9k review fixed <id>` | Accepted here, where it is otherwise refused for lack of a finding. It refuses uncommitted work, a tip still where the park left it, and `--no-change`. The gates run over your commits, a review pass reads them as it reads a fix session's (composition `none`, and `skip-final-pass` once every track has concluded, owe them none), and the run stops at the gate again. |
| Open over your own commits | `h9k review resolve <id> --merge-ready --reason "<why>"` | The gates run on the tip, no review session is dispatched, the settlement is recorded as `Settled` rather than `Clean`, and the pull request opens. With uncommitted work in the worktree it opens nothing, commits nothing, and stays at the gate with a reason naming what it found. |
| Discard | `h9k task abandon <id>`, then `h9k task add --evolved-from <id>` | The task ends as it does today and a fresh Draft starts from its objective, criteria, and context. |

A proceed is checked by the daemon rather than the command, because it may have been typed on a machine
that holds no worktree. If the branch tip has moved since the park, or the worktree holds uncommitted work,
the pull request does not open: the run parks at the same boundary again with a reason naming what was found
and the levers `h9k review fixed` and `h9k review resolve --merge-ready`, whichever machine the proceed came
from. Interactive mode's own gates-to-pull-request park is held to the same rules, with or without the gate:
it records the tip it holds, a proceed over a moved tip or uncommitted work parks there again, and `h9k review
fixed` is accepted at it, so a task with interactive mode alone no longer opens a pull request over commits
made during that park. Commits made while a run waits here therefore never reach a pull request unread.

### Projects, owners, connections

`h9k project add | init | join | assign-key | list | show | set | remove | cancel-purge | reactivate | rename | invite | pull | reconcile | members | member remove | prompt-addendum | run-skill` ·
`h9k owner show | set | promote` · `h9k node invite | vouch | revoke` · `h9k connection add jira | linear | claude-code | list`

`project add` registers a project **and creates its home directory**; `project init` is the same
recipe for a project that has none yet, and the repair path for one that is incomplete. `project
add` refuses up front when this install has no confirmed GitHub account — a Jira connection alone
(`connection add jira`) tracks cards, not repository access, so it is not enough on its own (run
`gh auth login`, then retry). `project join <name> [--owner <fingerprint>]` establishes or confirms
this node's identity in a project's ledger: it generates this node's own signing key the first time
any project is joined, and `project add` runs it automatically once the project's repository is
reachable on disk, pushing a signed commit to the project's own remote. `join` also takes
`--invite <secret>` (pass `-` to read it from stdin instead of argv, keeping it out of shell
history; passing it directly still works but prints a one-line warning), proving possession of a
single-use secret from `h9k node invite` (a new node of an already-enrolled owner) or `h9k project
invite` (a new project member); the minting node's own daemon sweep matches the proof against a
candidate node file it has confirmed is signed by that file's own key, vouches it in with no
further prompt (idea 202383dc, T2), and tells any later claimant of the same, now-spent secret that
it lost rather than leaving them to wonder.
Both `add` and `join` (invite or not) read this install's GitHub identity fresh from `gh` right
before they need it (also refreshed once at every daemon start), and `join` additionally refuses
before any key is generated or any ledger byte is written when the resolved GitHub account has no
push on the repository, naming the repository and the rule. `owner show` lists every confirmed
GitHub account linked to the owner (login and GitHub's own numeric id, or "unconfirmed" when `gh`
has never answered for it). See [the project home](#the-project-home) below.

`project assign-key <name>` is the one-time backfill for a project whose ledger predates the
project key: it mints a fresh key and writes it, signed, onto the genesis owner's own members
file, refused for anyone but the genesis owner and refused again once a key already exists. Run
it once, before the first `project invite` on an adopted project; every other install picks the
key up the next time it runs `project join` there. `MessageSweepEngine` skips a project with no
key recorded, so a legacy project's sweeps stay off until this runs.

`project remove` archives a project on this install: reversible, and nothing is deleted. The
dispatcher stops claiming its tasks, the project-home render, closeout, and auto-pr-review sweeps skip it,
`project list` hides it by default (`--include-archived` shows it, marked archived with the date),
and `project show` names it archived with the date. It refuses while any of the project's tasks
sits in a state the daemon may still act on — anything other than Draft, Published (always
unassigned), Done, or Abandoned — naming those tasks; drafts and unassigned published tasks stay
exactly as they are, hidden with the project. `project reactivate` ends the archive in place: same
id, settings, tasks, ideas, and home, and every sweep resumes for it immediately. `project rename`
changes a project's name and nothing else — no task, run, or idea references a project by name, so
only the display and the duplicate-name check change, and the home directory on disk keeps its old
folder name. Registering under an archived project's name (`project add`) offers to reactivate it
in place or to rename the archive and free the name, with `--reactivate-archived` and
`--rename-archived-to <NAME>` answering that non-interactively. All three commands act on this
install's own database only; a registration of the same repository on another node is unaffected.

`project remove --purge` accepts an already-archived project or archives one first, then schedules
a permanent hard delete of its database footprint 24 hours out: its own stream, every task, run,
idea, and epic stream it owns, and their projection documents. This is the one operation in Hall9k that
actually deletes anything — linked tracker items, the repository, and the home directory on disk
are outside its scope and are never touched. The confirmation names the scope in numbers (tasks,
runs, ideas, and epics) and the deadline; `--yes` covers non-interactive use. `project cancel-purge <project>`
ends a pending purge before it fires, leaving the project archived, never reactivated; reactivating
a project with a purge still pending is refused (cancel it first) so a daemon sweep can never
destroy a project that has gone live again. The same reasoning refuses handing a purge-pending
project new work it would otherwise destroy along with everything else at the deadline: `task add`,
`idea add`, `epic add`, `idea promote`, `idea move`, and `pr review` all refuse against a project
with a purge scheduled, naming the deadline and the cancel command. `project list --include-archived` and `project show`
mark a purge-pending project with its deadline and the cancel command. A daemon sweep, alongside
the closeout and auto-pr-review sweeps, checks for due purges on start and on its own poll
interval, so a purge whose deadline passed while the daemon was down fires on the next start rather
than never; it logs what it destroyed in numbers. In the same save it records, on that node only,
the id of every task it destroyed. That record never replicates, and it is the only evidence the
dependency sweep accepts that a missing blocker was purged rather than merely unseen by this node.

`project set` is where the verification gates, the agent model, parallelism, commit style,
context links, skip-permissions, the Jira board binding, the backlog policy (`--backlog
none|github-issues|jira|linear`) and its routing guidance, the review re-request policy, the
project-level review-cycle-cap overrides, the review stage composition (`--review-stage-composition`,
below), the branch-name template (`--branch-template`,
[below](#branch-naming)), the auto-pr-review speed (`--auto-pr-review
off|normal|first|now`, [above](#pull-request-review)) and this node's own switch for it
(`--auto-pr-review-here on|off`, node-local, same section), the claim gate (`--claim-gate
off|tracker-assignee`, [above](#the-claim-gate)), whether the design review drives the running
product (`--design-review-drive on|off`, below), whether a QA review may launch and drive it
(`--qa-review-drive on|off`, default off, below), the close-linked-issue rule (`--close-linked-issue
on-closeout|never|when-all-tasks-close`, [below](#closing-a-linked-issue)), the writing conventions
(`--writing-conventions`, [below](#writing-conventions)), the orchestrator-feed band
(`--orchestrator-feed actionable|transitions|everything`,
[below](#orchestrator-windows)), the feed courier's own per-project batching ceiling
(`--courier-max-wait <seconds>|default`, idea 89471598, piece 3 — the daemon-level
`--model-courier` sits on `config set` beside every other model role), and the home's location
live.
Settings resolve most-specific-wins, and the exact chain differs per setting;
[operations.md](operations.md#per-project-and-per-owner) has the two that matter.

`owner set` holds the preferences that belong to the human rather than to a project: the review
re-request policy (`--rerequest-review on|off|default`, which a project setting outranks), the
skill the owner writes in (`--voice-skill <name>`, forgotten with `--clear-voice-skill`, printed by
`owner show`), the review personas they hold (`--persona engineer|qa|designer`, repeatable,
cleared with `--clear-personas`, also printed by `owner show`), and the name teammates see for them
(`--display-name '<name>'`, task e6744304). A named voice skill makes every
prompt seam where a session composes text a human
reads as the owner's — a pull request description, a review-thread reply, a commit message, a posted
review finding, a drafted reply to a GitHub mention — tell that session to load the skill and its
matching context before writing: `contexts/code-review.md` for prose the session posts itself,
`contexts/explainer.md` for a draft the owner reads and decides on. The skill stays the owner's own,
referenced by name and never copied into a project, a prompt template, or the platform, so the name
has to already be a skill directory in the owner's user skills (`~/.claude/skills/<name>`) or in a
project home's `skills/`; a name in neither is refused naming both paths. It settles the prose only:
the repository's own PR-description rule and the project's `--writing-conventions` still decide the
structure.

A declared persona is the lens somebody else's pull request gets reviewed through when it is
assigned to this member. The set is fixed, because each persona maps to its own prompt and criteria
in the platform's persona registry: `engineer` is today's review of code, logic and functionality,
`qa` is compliance and functionality through the lens of blast radius, `designer` is user
experience, the proposed design, accessibility and the project's design system. A pull request
assigned to them mints the same pr-review task it always has, and that task runs one review session
per declared persona on its single worktree and branch, reported in one findings report sectioned
engineer, QA, designer. Declaring none is the ordinary case and reads as the engineer's review, so
nothing changes for anyone who never passes the option. All three prompts are registered, so a
declaration always runs the review it asked for; a persona added to the set before its prompt
exists would be named in the report and in `task show` as skipped rather than silently ignored,
and a member who declared only unregistered personas would get the engineer's review in their
place rather than an unreviewed pull request.

A fourth persona, Security, cannot be declared at all — `--persona security` is refused by name —
and instead reviews every pr-review task by default, gated only by the project's own
`--security-review on|off` setting ([operations.md](operations.md#per-project-and-per-owner)). Its
section joins the report in fixed order after the declared personas' own. The same switch also
governs the pre-PR Adversarial review: with it on, every Adversarial pass reads its diff for the
same six security areas and tags what it finds there `kind=security`. A review stage composition
that runs no Adversarial pass (`ConformanceOnly`, `None`) does no pre-PR security reading, whatever
the switch says.

`--display-name '<name>'` is the name teammates see for this member, set per project with
`--project <project>` or, without it, as this machine's own default beneath every project that has
no entry of its own, a machine's own setting because owner settings never leave the node that set
them. The effective name for a project is its own entry, else the default, else none, written as
that value into the node file of every affected project (the named one, or every joined project
when the default changed), which `h9k project members` reads back. The value is trimmed and a
blank value clears it (a bare `--display-name ''` alone clears the default; with `--project` it
clears that project's own entry so the default applies again); otherwise it is 1 to 64 characters
with no control characters. It is a label only, never feeding a trust or cross-check decision the
way a declared GitHub account does, and naming a project this node has not joined is refused.

The QA review's own subject is blast radius, not correctness. It opens with a map, in plain
language, as the report's first section: what the diff changes, what sits next to it through a
shared code path or a shared data shape, and the user-facing flows crossing either. Each entry is
graded covered by a named existing test, owed a new automated end-to-end test it specifies, or
owed a human walk-through it writes out step by step, and every later finding cites its entry. The
session runs the project's end-to-end tests on the review checkout — scoped to the blast radius
where the test layout allows, in full where it does not — and reports pass, fail, or absent with
evidence. Whether it may also launch the running product and drive it through browser automation
is the project's own `--qa-review-drive on|off`, off by default; with it off, a verdict that needs
the running product comes back as a walk-through instead, and with it on the report carries a
Driven section naming the flows walked and a screenshot beside each finding one supports. A
project with no run skill drives nothing whatever the setting says.

The design review answers seven lenses, in this fixed order every time: user experience,
conformance to the proposed design, motion (transitions and animations), CSS practice,
accessibility, look and feel, and the design system. A lens the change does not touch says so in
one line rather than going missing, which the platform writes rather than the session. The
proposed design is a Figma link, an image set, or a prototype named on the linked task or issue or
in the pull request body; when none is named, the conformance lens reports `no reference supplied`
and judges nothing against imagination. The session looks for a design system in the repository —
tokens, a component library, a documented system — names what it found or that there is none, and
cites the token or component behind every design-system finding.

Whether that review stands the product up is a project setting, `h9k project set <name>
--design-review-drive on|off`, default **on** and printed by `project show` with its origin. On,
and with a run skill on the project's ledger, the session launches the app on the review checkout
on an ephemeral port it reports, walks the changed user-facing flows through browser automation,
runs an automated accessibility audit on each screen it walked, tears the app down, and cites each
screenshot beside the finding it supports in a `Driven` section of the report. Off, or with no run
skill, the review is code-and-design-file only, its accessibility findings are marked static, and
the report says which of the two reasons applied rather than leaving a reader to assume the product
was seen. Either way the report ends with the offer to run the branch locally so the reviewer can
walk it in person, present whenever the project has a run skill — a question in the report, never
an action. The QA review ends with the same offer on the same terms.

The reviewer answers it in their orchestrator window, and the window runs
`h9k task run-local <task>`. The report's own closing block carries the identity the command needs
— the task, the run, the branch, the worktree — so a yes resolves to exactly one checkout without
the reviewer naming anything. A review opened with `--no-worktree` has no checkout at all, and that
block says the offer cannot be taken up here rather than printing a command it already knows would
refuse. The command follows the project's run skill as an ordered plan on
that worktree: the steps only a person can do first, then prerequisites, one-time setup and launch.
A step carrying a command runs; a step carrying none stops the launch and prints exactly what the
skill says to do, with `h9k task run-local <task> --continue` picking up at the next one. A launch
command with somewhere to put a port takes an ephemeral one, so a review launch never seizes a port
the reviewer was already using; one with nowhere to put one runs as written and no port is claimed.
When the product is up it prints the address, the skill's own signal that it came up, and every
human step in order. It refuses with a sentence when the worktree is gone, when the project has no
run skill (nothing records how it is started, and it will not guess), or when a launch of the same
task is already up. `--stop` ends it, and so does the daemon on its own when the task closes out or
the worktree is removed: a launch is never left running.

Before any step runs, it compares the plan's own commands against the last ones this node approved
for this project: an unchanged plan runs immediately, and a changed one (or the first ever run on
this node) prints every step plus a short fingerprint and asks. In an interactive terminal that is
a y/n; from a dispatched session it is refused outright (`task run-local` is refused for a
dispatched session, since no dispatched prompt ever calls it — the orchestrator window is its only
caller); from any other non-interactive caller, nothing runs without `--approve <fingerprint>`
matching exactly the steps just printed. There is no `--yes`: approval is bound to the steps shown,
not to skipping the question.

Which pre-PR review stages a run gets is itself a project-, task-, and node-level setting
(`--review-stage-composition <full-pipeline|adversarial-only|conformance-only|skip-final-pass|none>`
at `h9k config set`, `h9k project set`, and `h9k task add`/`revise`, Decisions Log #129): the full
pipeline (default, both lenses every cycle plus the mandatory final full pass), one lens only,
the mandatory final full pass skipped, or no pre-PR review at all. Resolved once, at each run's
own dispatch, task > project > node > compiled default, and frozen for that run's whole lifetime —
unlike the review-cycle caps above, a mid-run change reaches only the task's next run — and
recorded on the run's own stream, so `h9k task show` always answers which pipeline shape a given
run actually ran under. A value that removes a load-bearing guarantee (Decisions Log #92, or a
lens's own attention budget) is refused at set time unless acknowledged with
`--accept-reduced-review`, which prints the consequence being accepted.

`project pull <project> --since <global-sequence|all>` asks this project's other members for
history this node will never ask for on its own. Three node states, and only the first two are
automatic: a brand-new node bootstraps the whole project the first time its sweep finds no applied
history at all, any node gap-fills when a peer's outbox stalls across a numeric hole, and a node
that is neither — joined a while ago, holding the retention window and work of its own — is
permanently out of reach of both, which is what this command is for. `--since` is a global sequence
read on the *answering* node, not this one (from that node's own diagnosis, or from a sequence in a
log — no `h9k` command prints a node's own global sequence today), or the word `all` for everything
it holds; it is required, because the two are very different
asks. A peer serves a pull that names what it wants from below its own replication switch-on
point, as it serves a brand-new node's own bootstrap; an ordinary flush and a gap-fill are both
still held above. Answers apply by origin event id, so pulling over streams
this node already holds changes nothing, and a private task or idea is never served however far
back the pull reaches. A stream this node holds only the tail of stays as it is, for the reason
`task pull` names above. Like `task pull` it queues one project-wide events-request and returns,
touching no git and no network of its own. Background:
[concepts.md](concepts.md#catching-a-node-up).

`project reconcile <project>` asks every node of *this owner's own fleet* for everything it holds
of the project. The daemon's sweep already does this once per (peer, project) on its own, and
re-asks once if no answer completes inside the outbox squash window, so the command is the lever
for what that rule cannot reach: a reconcile `h9k status` reports stalled, a fleet that changed
shape mid-exchange, or simply wanting the exchange to run again now. One ask per sibling, addressed
to that node rather than broadcast, carrying the same explicit bound `project pull --since all`
does, so each sibling answers from the start of its own log. Unlike the two pull commands it reads
this project's ledger chain live to learn the fleet, the same read `project members` performs;
everything after that read is local, and the daemon's next sweep sends the asks. Each ask restarts
that peer's exchange, so the counts `h9k status` then shows for it are this exchange's rather than a
previous one's, including how many streams are still held tail-only.

### The feedback step

`h9k project set <project> --feedback-step on|off` decides whether the project's tasks take the feedback step, `off` by
default, with `off` the way back from `on` and `h9k project show` printing the value. It is a team setting, so every
teammate's node decides a hold the same way. `h9k task revise <task> --feedback-step on|off|default` overrides it for one
task, either way, with `default` clearing the override; like `--queue-first` it may be the only thing revised in the call and
works on a Published or Blocked task, but it is refused, with the reason, once the task is held for its feedback step, has
been released to Queued, or has been claimed. Both options teach the rule in `--help`; the concepts page has the whole story,
under [the feedback step](concepts.md#the-feedback-step-what-a-blocker-learned-checked-before-its-dependent-is-released).

A task that takes the step and has blockers is held Blocked when its last blocker closes out, its stacked parent is
Delivered, or the pull request it stands on is observed open or merged, and when it is queued with every blocker already
finished. What you see:

- `h9k task show` prints a **Feedback step** row (on or off, and whether the project's setting or the task's own override says
  so), a **Held** row while it stands, a **Feedback check** row (running, or its answer, or the failure that released the task,
  with the model and effort it ran on), and a **Feedback outcome** row once the step has ended: *released without a check*,
  *released after the check*, *released after a failed check*, *revised and queued again*, *parked* with the reason, or *ended
  without acting* when a person dequeued, unassigned, reassigned, abandoned, published, or revised the task while the step ran.
- `h9k status` lists a held task under Blocked with the line "held for its feedback step", and a task the step parked shows
  under Needs you with the reason and the way to settle it: revise, publish, and queue it by hand, or abandon it.
- `h9k task drive` and `h9k task start` refuse a held task with the reason, with or without `--acknowledge-unmet-dependencies`.
  They also refuse a Published task that queueing would hold (it takes the step and every blocker has finished), because the
  claim they make in the same breath would skip the step; queue it, or turn the step off for the task, as the message says.
  `h9k task dequeue` takes it out of the queue and ends the hold.
- `h9k config set --model-feedback-check <model>` and `--effort-feedback-check <level>` set the node's tier for the check, a
  cheap floor of its own (Sonnet 5.5 at medium effort) that the node's default model and effort do not move, while
  `--model-refinement` and `--effort-refinement` set the tier of the session that refines the task, so the two differ without
  a code change. `h9k config show` lists both roles.

A plan the step starts appears in `h9k plan list` like any other, with a cap of one challenge round; a person does not
resume it, because the step ends it when it parks.

### Project settings the prose above only names

`h9k project set` carries most of a project's standing choices, and the paragraphs above explain the
ones with behavior worth a story. These rows are the remaining flags of `project add`, `project set`,
and `project run-skill set`, and what each one does, so that nothing those pages print is absent from
this one.

| Command | What it is for |
|---|---|
| `h9k project add --home <path>` | Puts the project's home directory somewhere other than `~/.hall9k/projects/<name>`, on any drive. |
| `h9k project add --base-branch <branch>` | Names the branch task branches are cut from and `repo/dev` is checked out on, `main` by default. |
| `h9k project add --repo <path>` | Registers against a repository that already exists on this machine instead of cloning one, which leaves the home's `repo/` unmaterialized and is rarely what you want. |
| `h9k project add --no-home` | Registers the project without creating a home directory, for a project whose files live somewhere the recipe should not touch, so it requires `--repo`; `h9k project init` gives it a home later. |
| `h9k project set --repo <path>` | Points the daemon at the local repository it cuts worktrees from, which ordinarily follows the home and needs setting by hand only after a relocation moved the clone. |
| `h9k project set --verify <name=command>` | Sets a verification gate, repeatable, replacing the whole list, and each gate is run once against a clean checkout of the base branch before it is accepted. |
| `h9k project set --verify-gate-filter <name=filter\|none>` | Marks one `dotnet test` gate host-coupled, so it runs only at a run's first verification and its final full pass and is serialized against other runs' copies on the node. |
| `h9k project set --verify-gate-paths <name=glob[,glob...]\|name=none>` | Scopes one gate to a path set, repeatable, one per gate. The gate runs only when a path the run's whole branch changed against its base (minus the non-executable set) matches the set, and is otherwise recorded as skipped (path scope); every gate runs when the changed paths cannot be read. Globs follow `--non-executable-path`'s rules, and a leading `!` exclusion wins over any positive glob; a set needs at least one positive glob, and a glob that misses a path skips its gate, so a directory prefix ending in `/` or the exclusion form (`**,!web/`) is the safe shape (`a/**/b` needs a directory between `a` and `b`). A changed set holds runs on a node until it accepts it, and a node on an older binary drops the field and runs every gate. |
| `h9k project set --accept-broken-gate` | Records a `--verify` gate that fails on a clean base anyway, with a loud warning, instead of refusing the whole command. |
| `h9k project set --require-challenge on\|off` | Chooses whether `h9k task publish` refuses a draft with no usable challenge verdict, `on` for any project that recorded no value, with no clearing word because `off` is the way back from `on`. `h9k project show` prints the value and whether it is the default. |
| `h9k project set --feedback-step on\|off` | Chooses whether the project's tasks take the feedback step: held at their release point while the daemon checks the notes their blockers left against them. Off by default, a team setting, with `off` the way back from `on`; see [the feedback step](#the-feedback-step). |
| `h9k project set --merge-method rebase\|semi-linear\|squash` | Chooses how the daemon's pre-approved merge lands the project's pull requests, a team setting. `rebase`, the default and the reading of any project that never set it, rebase-merges. `semi-linear` merges with a merge commit (`gh pr merge --merge`) pinned to the inspected head, only once that head already contains the base branch's tip; the subject is the pull request's title and ` (#<number>)`, and the body is its description with images reduced to links. A branch behind its base is rebased onto the base tip and force-pushed by the daemon itself, without spending an attempt, and merged once the new head's checks pass; it parks naming `h9k pr resolve <task> --rebase` only when that rebase cannot be completed. `squash` collapses each pull request into one commit on the base (`gh pr merge --squash`), pinned to the inspected head and carrying the same subject and body; GitHub writes it onto the base's current tip, so a branch behind its base still merges. GitHub completes the merge and the daemon never pushes to the base; GitHub's "Require branches to be up to date before merging" protection guards the moment between the daemon's read and the merge. Any other value is refused. |
| `h9k task revise --feedback-step on\|off\|default` | Overrides the project's setting for one task, either way, until it is held for the step, released to Queued, or claimed. |
| `h9k project set --model <model>` | Sets the model this project's sessions run on unless a task says otherwise, outranking the node's per-role defaults, with `default` clearing it. |
| `h9k project set --effort <low\|medium\|high\|xhigh>` | Sets the reasoning effort this project's sessions run at, which beats the node's per-role and node-wide values and is beaten only by a task's own, with `default` clearing it. It is stored beside the project's model in the node-scoped settings, so it stays on the node that set it and never replicates. `h9k project show` prints it when set. |
| `h9k project set --orchestrator-model <model>` | Sets the model this project's orchestrator window runs on, independent of `--model`, with `default` clearing it back to the node's own resolution. |
| `h9k project set --orchestrator-effort <low\|medium\|high\|xhigh>` | Sets the reasoning effort this project's orchestrator window runs at, independent of `--effort` and every dispatch effort, with `default` clearing it back to the node's own resolution. Recorded on this node only, the same as `--effort`. `h9k project show` prints it with its source. |
| `h9k project set --commit-style narrative\|append\|default` | Chooses whether review fixes are folded into their owning commits or stacked on top, with `default` clearing the project's override. |
| `h9k project set --link <name=url>` | Adds a context link injected into agent prompts, repeatable, and replaces the whole list. |
| `h9k project set --skip-permissions <bool>` | Turns off the `--dangerously-skip-permissions` every new registration already records, since a headless agent cannot answer a permission prompt. |
| `h9k project set --max-compliance-review-cycles <N\|default>` | Overrides the conformance-track cycle cap for this project, sitting between the task and node levels. |
| `h9k project set --max-adversarial-review-cycles <N\|default>` | Overrides the adversarial-track cycle cap for this project. |
| `h9k project set --max-final-full-pass-rounds <N\|default>` | Overrides the cap on consecutive mandatory final-full-pass rounds for this project. |
| `h9k project set --lifetime-review-cycle-budget <N\|default>` | Overrides the task-lifetime review-cycle budget for this project. |
| `h9k project run-skill set <project> --against-commit <sha>` | Records the commit a hand-written run skill was written against, which is left unknown rather than defaulted to whatever `HEAD` happens to be here. |

### The project home

Every project owns a directory on disk, `~/.hall9k/projects/<name>` unless the project says
otherwise, in the same shape on every machine:

```
<home>/
├── AGENTS.md   generated from the project's facts; never hand-maintained
├── decisions.md  rendered from the Decision streams: what this project has decided, and what
│               superseded what; never hand-maintained (`h9k decide`)
├── lessons.md  rendered from the Learning streams: what this project's runs have learned, each
│               with the provenance it was recorded under; never hand-maintained (`h9k learn`)
├── repo/       <name>.git (bare clone) · dev/ (a worktree on the primary branch) · wt-*/
├── ideas/
├── tasks/      _archive/ holds terminal tasks (closed out or abandoned); moved back if reopened
├── skills/     plain markdown skill docs, seeded from the install's canonical set
├── prompt-addenda/  one <builder>.md per prompt builder with an addendum set (below); daemon-owned,
│               materialized from the ledger on every sweep — never hand-edit, it is overwritten
├── recipes/    this project's orchestrator window recipe (below)
├── .claude/    generated Claude Code plumbing: skills/ and recipes/orchestrator-recipe-generator/ symlinked, never copied
├── journal.md  seeded once by the orchestrator-recipe-generator skill; the window's own live
│               state, never regenerated
├── sessions.md seeded alongside it: the registry of sessions this window has spawned
└── notes/      seeded alongside it: prototype-feedback.md holds dated recipe feedback. No
              recipe this platform generates arms a byte-offset log waiter, `tail -F`, or the
              `Monitor` tool — the daemon's own feed courier delivers a project's undrained feed
              items into a live orchestrator window instead, so nothing under notes/ polls for news
```

Creating it is platform code end to end: the directories, the bare clone with its fetch refspec
corrected, the `dev/` worktree, the skill seeding, and the rendered `AGENTS.md`. There is no agent
in it, and every step is idempotent, so re-running reports what was already there rather than
starting over. Point an editor at the home and you browse the code, the worktrees, the tasks and
the ideas together; start a session there and its `AGENTS.md` tells it the rest.

Every task gets its own directory under `tasks/` (`<shortid>-<slug>/`, named from the objective),
holding `task.md` — the same frontmatter-plus-context format `h9k task add/revise --file` reads —
and a `workspace/` for whatever refinement material accumulates. An idea with a project renders
the same way under `ideas/`. Drafts render exactly like published tasks: the file is where the
thinking lives, from the first keystroke. The daemon keeps every file in sync with the store on
its own sweep — nothing needs to be told to re-render — and the render is one-way: edit the file,
then apply the edit with `h9k task revise <id> --file <path>` (`h9k idea revise <id> "<text>"` for
an idea, which has no `--file` form). A direct edit that is never applied is silently overwritten
the next time the daemon sweeps, which the file's own header line says.

The same sweep renders `decisions.md` and `lessons.md` at the home's root, from the Decision and
Learning streams rather than from any file anyone edits, and the daemon writes the identical two
files into every worktree it cuts at dispatch, on the repository's own exclude list there so a
projection can never be committed into authored history. A session is pointed at them instead of
at a hand-maintained decisions log: a superseded decision and a retired lesson drop out of the
render without being deleted (`h9k decide list --all`, `h9k learn list --all` still show them),
and the render is deterministic, so two nodes holding the same history render byte-identical
files. A file at either name that the platform did not render is never overwritten.

The same sweep moves a task's whole directory into `tasks/_archive/` the moment it goes
terminal — true closeout (merged, and the closeout monitor observed it) or abandoned — and moves
it back out if it is ever reopened. `_archive`'s leading underscore sorts it to the top of an
editor's file explorer, ahead of every live task, so the one folder everything finished sorts
into is out of the way at a glance rather than interleaved with what still needs attention.

Going from nothing to a working project directory on a second machine (a second node of your own fleet, or a teammate's first node; see [Identity, fleet, and team](concepts.md#identity-fleet-and-team) for what joining involves):

```bash
h9k install                                              # binaries, PATH, canonical skills
h9k project add --name <name> --repo-url <git-url>       # register and materialise
h9k project show <name>                                  # the home is the first row
```

For a project this database already knows about:

```bash
h9k project init <name>                     # create (or repair) the home at the default location
h9k project init <name> --home <path>       # …or somewhere you choose
```

`project init` always materialises `repo/` fresh from the recorded remote. A clone elsewhere on
the machine is inconsequential (git is distributed, including across one disk), and once the
clone is in place the project is re-pointed at it so dispatch cuts worktrees there.
`--keep-repo-path` holds that off while work is still live under the old path.

It is also how `repo/dev` catches up. That worktree is what a person reads code in and what the
platform spawns a reading session into, so running `project init` again fetches and fast-forwards
it and reports what it found: up to date, moved forward by so many commits, or left exactly as it
is because local changes or a diverged branch blocked the fast-forward. It is never a reset;
whatever is uncommitted there stays, and the step names the commit the checkout is serving so a
stale one is something you were told about rather than something you find out from a card written
by last quarter's rules.

The location is a setting (`--home`, or `h9k project set <name> --home <path>`); the shape inside
it is the contract, which is what lets a dispatched agent be handed paths rather than sent
hunting for them.

### Writing conventions

`h9k project set <project> --writing-conventions "<TEXT>"`

How prose an agent composes for people has to read on this project. The text is pasted verbatim
into every prompt that asks a session to write something a person reads under your login: a pull
request's title and body, the summary comment and the thread replies a review-feedback lap writes,
the note a review lap drafts for `h9k pr approve` or `h9k pr request-changes`, and an attended
`h9k task drive` session's own commit messages and drafts. `h9k project show` prints it, and
`default` (or an empty value) restores the platform's own, which is: no em dashes (U+2014), full
sentences over telegraphic fragments, and no AI attribution such as "Generated with Claude" or a
Co-Authored-By trailer.

Two of those rules a machine can also check, so the platform checks them again immediately before
it posts anything it composed. An em dash is rewritten to a comma, a semicolon, or a colon by
context, or simply removed where there is no clause on one side of it for a mark to join, unless it
sits inside a code block or an inline code span, where it is data somebody is quoting rather than
punctuation. A code block is a fence the text actually closes, marker length and all, so a longer
fence quoting a shorter one comes through verbatim, or four-space-indented lines; a fence nobody
closed is malformed markdown rather than a block, and the lines after it are still checked. An
attribution alone on its own line is dropped. An attribution
welded into a sentence somebody wrote has no mechanical fix, whether it sits mid-sentence or opens
the line and then carries on in their own words, so that prose is not posted at all: the daemon
drops it, logs the rule under event id 2005, and opens the pull request on what is left, while the
CLI stops the command before anything reaches GitHub and tells you what to reword. A run never
fails over a convention miss. Everything the check enforces is read off your own conventions text,
and read as a prohibition rather than as a mention: a project that rewrites it and leaves the
em-dash sentence out gets its prose posted exactly as its agent wrote it, and so does one whose
text says em dashes are fine here.


The check runs over composed prose only, never over the platform's own bookkeeping lines or over
your task's objective and acceptance criteria. Those are this platform's voice and your own words
respectively, and neither is text an agent wrote for you.

Origin incident (2026-09-09): a review-feedback follow-up on a client repository's pull request posted a
summary comment under the owner's login with em dashes in most of its paragraphs. The rule existed
in every orchestrator recipe on both nodes and in the operator's own user-level `CLAUDE.md`, and
reached none of them, because `--setting-sources project` drops `CLAUDE.md` from a dispatched
session and no composition prompt carried the rule itself.

### Prompt addenda

```bash
h9k project prompt-addendum set <project> <builder> --file <path>   # replace the whole addendum
h9k project prompt-addendum show <project> <builder>
h9k project prompt-addendum list <project>
h9k project prompt-addendum remove <project> <builder>
```

A team's own house guidance for one shipped prompt builder, set once and spliced into that builder's
every future prompt after its rules section, never replacing or referenced by any of the platform's
own prose: `work` (`h9k task drive`, and also the daemon's own fresh-dispatch build run — a task with
no retry branch to resume composes through the identical `WorkPromptBuilder`, so a headless build the
daemon starts on its own carries this addendum too, not only an interactive `h9k task drive`),
`review-lap` (`h9k pr review`), `agent` (every daemon-dispatched review and lifecycle prompt
`AgentPromptBuilder` composes that carries project context — follow-up, review, review-fix, and
rebase; its five purely mechanical retry/recovery builders carry no project context today), and
`mention-follow-up`. `set` replaces the whole file; there is no partial edit.
Content past a length cap is refused unless accepted with `--over-cap "<reason>"`, which records the
reason and renders the addendum under a heading that says so. Past 8000 characters `set` refuses
regardless of `--over-cap`.

This node's own event stream is the audit trail `show`/`list` read back (who set it and when); the
ledger is the actual transport, written and read only by the daemon's own sweep, never by a
dispatched agent session — the same "CLI records the fact, the daemon alone writes the ledger" split
`h9k project join`'s own vouch uses. `set` refuses a project with no home yet
(`h9k project init` first): the daemon only ever materializes an addendum under a project's own home
directory, so one set before that exists could never reach a prompt. `list`/`show` also warn when the
daemon has not been able to push a project's own addenda to the ledger for a while, since until that
push lands, nothing above has actually reached a prompt yet.

The ledger holds exactly one file per builder for the whole project, with no per-member segment, so
only a node whose own owner is currently this project's Owner-role member actually pushes it —
`set`/`remove` on any other node's own machine still appends the local event (the audit trail still
shows it) but says so in one plain line and does not push it yet, since that push would be refused
everywhere it is read back anyway. The event's own sync position is left untouched rather than
skipped past, so it is picked up and pushed on its own once this node's own owner becomes an
Owner-role member — never lost, only deferred. Every node's own materialize sweep, in turn, only ever honors the
newest ledger commit an Owner-role member's own chain (root key or a currently vouched node key)
signed: a member's overwrite, a member's delete, an unsigned commit from a repository collaborator
with push access but no ledger key, and a revoked node's commit are all skipped over, restoring the
owner's own last authorized content rather than losing it.

### The run skill

```bash
h9k project set <project> --discover-run-skill                        # ask for one (or a fresh one)
h9k project run-skill show <project>
h9k project run-skill set <project> --file <path> --shape pointer|full-text|none-discoverable
```

Every project carries a run skill on its ledger: how to stand it up locally, so a review session or
an orchestrator on any member's machine never has to guess. `h9k project add` asks for one at
registration; `--discover-run-skill` asks again once the repository's launch story has changed, or
after a discovery failed. Registration asks once the home is built rather than before, and the
daemon leaves a request standing while there is still no checkout with files in it to read, so a
project whose repository is a long clone is discovered when the clone lands instead of being told
to repair a home that is fine. Only after half an hour with still nothing there is that recorded
as a failure.

A discovery that fails over a project that already has a skill leaves the old one in place, and
both `h9k project show` and `h9k project run-skill show` print the failure beside it, so a skill
the repository may have outgrown never reads as current.

The order of work is tools before tokens. The daemon surveys the repository first — root briefings,
`docs/`, `.claude/skills/*/SKILL.md`, build manifests — and hands what it found to a read-only
discovery session, so no session spends turns on a directory listing. A repository the survey finds
nothing in never gets a session at all: the daemon records the none-discoverable skill itself, and
`h9k project show` reads `run skill: none discoverable` rather than nothing.

Every run skill is the same six sections in the same order (prerequisites, one-time setup, launch,
how to know it is up, address or entry point, human steps), and its first line states which of two
shapes it is. **Pointer** means the repository already documents launching it, so the skill points
at those files by path and adds only what they leave out. **Full text** means it does not, so the
skill holds the whole procedure and cites the file each step derives from. Which of the two it is
is the composing agent's call, made from the files rather than from the scan's guess. Anything the
agent could not determine — a secret, a login, a service it could not reach — goes under human
steps with what is needed, and is never guessed at.

The session never writes the ledger. It reports the markdown in its own summary, the daemon records
the event (with the author, the time, and the commit the daemon itself read with `git rev-parse
HEAD`), and the daemon's own sweep writes `run-skill.md` on `refs/hall9k/ledger/run-skill` — the
same "CLI records the fact, the daemon alone writes the ledger" split the prompt addenda use.
`run-skill set --file` goes through the identical event and the identical six-section check, so a
hand-written skill reads the same way as a composed one.

### Branch naming

`h9k project set <project> --branch-template "<TEXT>"`

A team's branch convention is a project setting rather than a fork of the platform. The template
names a task's branch out of three tokens: `{shortid}` (the task's short id), `{slug}` (its
objective, lowercased and hyphenated, capped at 30 characters) and `{key}` (the linked Jira key,
Linear identifier, or GitHub issue number). A Linear link renders as its identifier with the case kept,
`ENG-123`. Everything else is literal, so `--branch-template "{key}-{slug}"` cuts
`PROJ-14-add-rate-limiting` on a task adopted from PROJ-14. The default is `task/{shortid}-{slug}`,
which is exactly the name the platform cut before the setting existed, so a project that sets
nothing sees no change at all; `none` restores it.

Two rules make the feature safe rather than merely convenient. The template is rendered and checked
as a legal git ref at `project set` time, so a name git would refuse is refused where you can still
fix it instead of at the dispatch it would fail. And every token is fixed at or before dispatch: the
task's id cannot change, its objective cannot be revised once it leaves Draft, and its external item
cannot be relinked to a different one. That matters because the rendered name is recorded on the run
and pushed verbatim much later, when the pull request opens — a branch name that could drift between
those two moments is the same failure a hand-renamed branch caused on the Windows node on
2026-08-31, where the push hit a refspec that no longer existed and the task parked Failed. A task
carrying no linked item renders `{key}` as `no-key`, saying that nothing was observed rather than
eliding the segment or inventing a card number.

That fallback is not a narrow edge case: under either of the two older tracking backlog policies
(`--backlog jira` or `--backlog github-issues`; `--backlog linear` defers its go signal until the
issue is linked, so it does not have this problem) it is the ordinary outcome for a task the platform itself publishes and
dispatches. A `jira` card is minted minutes later by a separately dispatched session, well after
dispatch has already rendered and recorded the branch name, so a task published and queued in
one breath essentially always cuts `no-key-<slug>` rather than `PROJ-14-<slug>`. A `github-issues`
project fares better but is not exempt — `TaskPublishCommand` creates the issue inline, but the
`gh issue create` round trip can still lose the race against the dispatch loop's five-second poll.
A `{key}` template earns a resolved key reliably only on a task that already carries its reference
before dispatch ever runs, adopted with `--from-issue`, `--from-jira`, or `--from-linear`, or linked
by hand with `h9k task link-jira` / `h9k task link-issue` / `h9k task link-linear` while the task is still
a Draft. Binding a Linear team (`h9k project set --linear`, below) sets `{key}-{slug}` for you the first
time, on a project still on the default.

### Backlog tracking

`h9k project set --backlog none|github-issues|jira|linear` · `h9k project set --backlog-routing "<TEXT>"` ·
`h9k task link-issue <task> <issue>` · `h9k task link-linear <task> <identifier>`

Every published task is tracked in the project's backlog automatically, per this setting — but
`h9k task publish` checks the policy before it ever creates anything: a draft that carries no
linked item yet, and has no publication already pending, is refused (exit code 70) until a human
or orchestrator links an existing item (`h9k task link-issue` / `h9k task link-jira` /
`h9k task link-linear`), attests
none exists and proceeds with `h9k task publish <id> --no-existing-item`, or attests that this
task should skip tracking altogether with `h9k task publish <id> --untracked` — for internal
chores and platform tasks that should not pollute a team's tracker — so a duplicate is never
minted from a search the platform itself cannot perform. The two attestations are refused
together as contradictory; `--untracked` under backlog policy `none`, or any policy this build
doesn't recognize, is refused as meaningless; and `--untracked` on a task with a publication
request already outstanding (`h9k task push-to-jira`, run by hand while still a Draft) is refused
too, since that session mints its card regardless of the flag. Once that gate is past, `github-issues`
is deterministic: `h9k task publish` runs `gh issue create` itself — no agent involved, because an
issue's shape (title, body, labels) is uniform enough for the platform to author on its own —
reads the created issue straight back the same way `--from-issue` does, and records it through
`link-issue`, the same observation-gate pattern `link-jira` uses. Once the issue is linked, publish
writes the task's **record** to the project's own ledger — every node that shares the project can
adopt the same task from it, whichever tracker item it does or doesn't carry
([scope.md](scope.md#the-task-record-in-the-ledger)) — and `h9k task revise` rewrites it afterwards.
The issue itself carries no record at all; only its acceptance-criteria checklist is regenerated,
and only when a revision actually replaces the criteria, leaving the rest of a human's own edits to
the issue's prose alone. `--backlog-routing`
is read as a comma-separated label list under `github-issues`. `jira` is agent-mediated (below);
`none` is today's default, unchanged behavior. A task adopted with `--from-issue`/`--from-jira`/
`--from-linear` already carries its reference, so the gate never fires for it.

`linear` creates the issue in the project's bound Linear team, and is accepted only with a team
bound (`h9k project set <project> --linear <TEAM>`), or bound by the same command; clearing the
team while the policy stays `linear` is refused, naming `h9k project set <project> --linear none
--backlog none`. Like `github-issues` it is deterministic, and it is created by the publishing
install itself, with no agent session and no daemon involved. It differs in one way that matters:
the team is resolved through Linear **before the publish commits**. `h9k task publish
--no-existing-item` on a task that will create an issue asks Linear for the team's id and its default
workflow state first, and no Linear connection on this install, a rejected key, no team bound, an
unknown team, or Linear not answering each refuse the publish with a non-zero exit, leaving the task
a Draft and naming `--untracked` as the way to publish without Linear. `--untracked` and a task that
already carries an issue make no Linear call at all.

After the publish commits, one `issueCreate` carries the team's id, the team's default state as its
`stateId` (omitted only when Linear reports none, so a team with Triage on does not receive the issue
in Triage), the objective folded to one line and cut at 255 characters as the title, and the same
description `github-issues` writes: the agent context, the acceptance criteria as a checklist, and
the full objective when the title was cut. The discovery-workspace path a task promoted from an idea
carries is left out of it. No assignee, label, project, or cycle is set, which is also why
`--backlog-routing` is ignored under `linear` and `h9k project set` says so. The create is sent once
and never retried; the issue is then read back and linked through the step `h9k task link-linear`
uses, and the task's record is written to the ledger on every outcome (linked, create failed, link
failed, already linked, and `--untracked`). When the create does not end in a link, the note says
which of three things happened. If Linear returned an identifier but the read-back or the link
failed, it names `h9k task link-linear <task> <identifier>`. If Linear definitely refused (an
`errors` array with nothing in `data`, `success: false`, or a 4xx), nothing was created, and it names
a by-hand create and then the link. If the outcome is unknown (a timeout, a lost connection, a 5xx,
an `errors` array that arrives beside a non-null `data` field, or an answer that cannot be read), the
issue may exist, so it says to search the team before linking or creating,
because creating by hand could file a duplicate. `h9k task show` keeps the gap visible afterwards: a
task past Draft (an abandoned one excepted, because it cannot be linked) with no linked issue and no
untracked attestation says no Linear issue is linked and names `h9k task link-linear`. That command
also refreshes the task's ledger record once the link is on the stream, so the record a failed create
left without a reference carries the issue and another node adopting it by its identifier finds the
task. Everything after the publish commits is owed to the operator even when they press Ctrl-C: a create
or read-back cut short is reported as an unknown outcome with the same remedy, the record is still
written, a `--queue` that did not happen is said so, and the command exits non-zero.

`--queue`, and the interactive offer to queue, are the one place the "one transaction" promise gives
way. On a publish that creates a Linear issue the go signal is appended only after the link attempt,
because dispatch cuts its branch from the issue's identifier and the dispatch poll routinely wins a
race against a create still in flight, which would cut `no-key-<slug>` and leave Linear nothing to
link the pull request by. When no issue was linked the task stays published and not queued, and the
output names `h9k task link-linear <task> <identifier>` and then `h9k task queue <task>`. A crash
between the two leaves a published, unqueued task, which is safe and visible. A publish that creates
nothing (`--untracked`, or a task linked earlier) still queues in the publish transaction as usual.

### Closing a linked issue

`h9k project set --close-linked-issue on-closeout|never|when-all-tasks-close|default` ·
`h9k project set --never-close-labels <LABEL,LABEL,...>` ·
`h9k task publish --close-linked-issue …` · `h9k task revise --close-linked-issue …`

When a task's pull request merges, closeout always comments the linked GitHub issue with the
merge note. Whether it also closes the issue is a configurable rule, because an issue is not
always one unit of work — an epic, a PRD, an ADR, or an issue split into several tasks needs the
issue left open even though one task covering it just merged. `on-closeout` closes the issue in
the same step as the merge note, every time; `never` posts the note and never closes it;
`when-all-tasks-close` (the default) posts the note every time and closes the issue only once
every task linked to it has itself reached true closeout or been abandoned, decided fresh at the
last one. A task overrides the project's default with `--close-linked-issue` at `h9k task publish`
or `h9k task revise`; `default` clears the override. `--never-close-labels` forces `never` for an
issue carrying any of the listed labels, regardless of the project's own default — but a task's
own explicit override still wins over the label. When several tasks link the same issue, the
decision is made across every linked task's own recorded rule: an explicit `never` on any of them
keeps the issue open, otherwise an explicit `on-closeout` or `when-all-tasks-close` on any of them
closes it, otherwise the label list and then the project default apply — so a single override on
one sibling is enough to decide the outcome for the whole issue. `when-all-tasks-close` waits for
this scan until every other linked task has itself reached true closeout or been abandoned, decided
fresh at the last one; `on-closeout` has no sibling to wait for and runs the same scan immediately,
so a sibling's explicit `never` still keeps the issue open even though this task's own rule alone
would have closed it. `h9k task show` renders the effective value and whether it is inherited or set explicitly.
Jira is untouched: a card's merge comment behaviour does not change, and the card is never
transitioned or closed.

### Jira

`h9k task push-to-jira` · `h9k task write-jira` · `h9k task link-jira` · `h9k connection add jira` ·
`h9k project set --jira PROJ`

`push-to-jira` dispatches an agent session that composes the card payload in the project's own
repository, because the platform never authors a card's *content* — issue types, required fields,
and routing rules are the organisation's configuration. The session runs in `<home>/repo/dev`,
since the recorded repository path of a project with a home names the bare clone and a bare clone
has no files to read; a project registered before homes existed still points at an ordinary
checkout, and that is where its session runs. That session makes no Jira call itself: it submits
the composed payload through `write-jira`, which is the sole executor of every Jira write
(Decisions Log #102, #114). `write-jira` validates the payload (a transition or a close is refused
regardless of who composed it), records the intent before anything is sent, executes it against
the Jira Cloud REST API, and verifies by reading the item back before recording the outcome — the
same observation-gate pattern `link-jira` uses for a pre-existing card. A project set to `--backlog
jira` makes the publication request automatically at publish — once the dedup gate above lets the
publish through — so `push-to-jira` becomes the manual retry lever for a project that had no Jira
connection registered yet when it was first published, and also the way to get a card started by
hand before publishing, which the gate recognizes as a publication already pending rather than
demanding an attestation for it.

`h9k connection add jira --site <url> --email <address>` registers the Jira Cloud connection: the
site must be `https`, because every request carries the API token in an `Authorization` header, and
the token is only usable with the account whose email it belongs to. The token itself is named one of
three ways, or prompted for when none is given: `--token <token>` stores it under
`~/.hall9k/credentials` readable by you alone, and lands in your shell history; `--token-env
<variable>` records the name of an environment variable and never copies the value, with the catch
that `h9kd` inherits the environment it was started in, so a variable exported after `h9k daemon
start` is invisible to the daemon until it restarts; and `--keychain <service>` names a macOS
keychain item you already created and is macOS only. `h9k task write-jira --op create|update|comment`
says what a Jira write does, and a transition or a close is refused whatever is passed; `--issue
<key>` names the item to update or comment on, is optional when the task already carries a linked
item, and takes precedence over it when both are present.

### Linear

`h9k connection add linear` · `h9k task add --from-linear` · `h9k task link-linear` ·
`h9k project set <project> --linear <TEAM>`

`h9k connection add linear` registers the Linear workspace Hall9k reads issues through. The API key is
prompted for by default and stored under `~/.hall9k/credentials` readable by you alone (never inside a
project, never replicated), or named with `--token-env <variable>` (the name is recorded, the value is
never copied, and `h9kd` only sees a variable that was exported before `h9k daemon start`) or, on macOS,
`--keychain <service>`; `--token <key>` stores it the same way as the prompt does and lands in your shell
history. Before anything is recorded Hall9k reads Linear's `viewer` and `organization` with the key,
refuses one Linear rejects (with the remedy), and records the viewer's id and name and the workspace
address `https://linear.app/<urlKey>` on the connection. The key itself never reaches an event.

**An install holds one Linear connection, which means one Linear workspace per install.** Running the
command again replaces the connection and re-records the viewer and the workspace, which is how a rotated
key is applied. A key from a different workspace than the registered one is refused while any task
carries a `linear:` reference (the reference records no workspace, so every link would silently point
at the other workspace's issues) unless `--change-workspace` says the move is intended; a rotated key for
the same workspace needs no flag. If two records are ever left by overlapping runs, the commands that need Linear refuse
and say so, while GitHub and Jira commands carry on. On an install with no Linear connection, any Linear
read is refused with a sentence naming `h9k connection add linear`.

A successful registration says only that Linear accepted the key. A key limited by permission or by team
can still be refused on a later read or write, and Hall9k cannot see those limits when it registers it.

`h9k task add --from-linear <identifier-or-url>` adopts an issue and `h9k task link-linear <task>
<identifier-or-url>` records one on an existing task. Both read the issue through Linear's API, accept
an issue from any team the key can see, and record `linear:<identifier>` using the identifier Linear
answered with, so `eng-123`, `ENG-123`, and the issue URL give one reference. A URL from another workspace
than the connection's is refused, because a stored reference records no workspace. The usual one-item
guards apply: an issue another live task carries is refused, including one that task recorded under an
identifier the issue had before it moved teams (Linear lists those as previous identifiers). `--from-linear` maps Linear's state types:
`backlog`, `unstarted`, and `started` adopt; `completed`, `canceled`, and `duplicate` are refused; `triage`
is refused with a pointer to `h9k idea add --from-linear ENG-123 --project <name>`, which captures it as an idea and keeps the link; a type Hall9k has no rule for is refused with the
type quoted. `link-linear` applies no state gate and records the state it observed, as `link-jira` does,
because it records an issue that already exists.

Moving an issue to another team gives it a new identifier. When Linear answers not found for a linked
issue, the refusal says so and names `h9k task link-linear <task> <new identifier>`. That command replaces
an existing `linear:` link only when Linear's answer for the new identifier lists the current one among the
issue's previous identifiers; every other second link is refused as it is for Jira and GitHub. A branch
already recorded on a run keeps its name.

Every Linear failure is classified, and the claim gate acts on that class: a GraphQL `errors` array is a failure
whatever the HTTP status (including a 200 with partial data), a 429 or `RATELIMITED` answer is an outage
that reports Linear's `Retry-After`, a rejected key, an unreadable issue, and an outage are told apart, and
an error nothing recognizes quotes Linear's own message on one line. `h9k task show` renders a Linear link
as `https://linear.app/<urlKey>/issue/<identifier>` from the connection's recorded workspace, and shows
`linear:<identifier>` with no link on a node that has no Linear connection.

**Binding a team makes Linear the project's one tracker.** `h9k project set <project> --linear <TEAM>`
binds the project's Linear team (the `ENG` in `ENG-123`). Before recording anything it asks the
install's Linear connection for a team with that key, and refuses when none is visible, saying the team
may not exist or the key may be limited to other teams, because Linear answers both the same way.
`--linear none` clears the binding. The binding is a team setting carried beside the Jira board key, so
every node of the project reads the same one, and `h9k project show` and the home's `AGENTS.md` show it.
`h9k connection list` counts the projects with a team bound, and `h9k doctor` probes the connection when
a project has one, telling no connection, a rejected key, and a probe that could not confirm either
apart; a failure there does not stop the rest of the doctor run.

On a project with a team bound, `h9k task add --from-jira` and `--from-issue`, `h9k task link-jira` and
`link-issue`, `h9k task push-to-jira`, and `h9k task write-jira --op create` are refused naming Linear as the
project's tracker, and so are `h9k project set --jira`, `--backlog github-issues` or `jira`, and
`--primary-tracker`. `--linear` is itself refused while the project has a Jira board, a backlog policy of
`github-issues` or `jira`, or a primary tracker, naming the setting to clear. Both rules judge the
settings the command leaves, so one command switches trackers (`--linear ENG --jira none --backlog none`,
or `--linear none --jira PROJ`). Adopting a pull request with `--from-pr` is unaffected, and a project with
no team bound behaves as it always has. In the other direction `h9k task add --from-linear` and `h9k task
link-linear` need the team bound and are refused otherwise, naming `h9k project set <project> --linear
<TEAM>`.

Changing the tracker later stays possible. A task's existing links keep their provider and stay readable
and closable as history (`h9k task show` renders each and closeout treats each by its own provider); only
a new link has to match the tracker.

Linear links a pull request to its issue through the identifier in the branch name, and the default
`task/{shortid}-{slug}` carries none. So the first time `--linear` binds a team on a project still on the
default template, with no `--branch-template` in the same command, it also sets the template to
`{key}-{slug}` and says so. `--branch-template none` is the undo; changing the team on an already bound
project leaves the template alone, and clearing the binding leaves it alone and says so. A project with
its own template that has no `{key}` keeps it and gets a warning naming
`h9k project set <project> --branch-template "{key}-{slug}"`. `{key}` renders a Linear link as its
identifier with the case kept (`ENG-123-add-rate-limiting`); an unlinked task still renders `no-key`.

**What a pull request says on a Linear-tracked project.** A project is Linear-tracked when it has a team
bound, and a task whose own reference is a Linear issue is treated the same way. Hall9k writes no
magic word for the task's own issue: the title opens with the identifier (`ENG-123: Add rate limiting`,
placed once, and an authored title that already starts with it is kept as written), the body's work-item
line is `Work item: [ENG-123](<issue URL>)` (or `Work item: linear:ENG-123` when no URL can be resolved),
and the branch name carries the identifier. Linear links a pull request from a bare identifier in its title
or branch name, so Hall9k relies on those two. `h9k doctor` therefore warns, with no network call, when a
Linear-tracked project's branch template carries no `{key}`, including after `--branch-template none`.

Linear also acts on its own magic words (`closes`, `fixes`, `resolves`, `completes`, `implements`,
`linear issue`, `ref`, `refs`, `references`, `part of`, `contributes to`, `toward`, `towards`, `updates`,
and `skip` and `ignore`, which unlink) in front of an identifier, in a pull request's title or description,
and it reads them inside code spans and fenced blocks too. So the title and body Hall9k composes pass
through a guard that works on the raw text. When a linking word is followed, after only whitespace or
colons on the same line (a non-breaking space counts, as it does to Linear), by an identifier of any issue but the task's own (a bare identifier, a Linear
issue URL with or without its slug, or a markdown link to either, alone or in a list joined by commas,
`and`, or `&`), the guard inserts the neutral word `ticket` directly before the first such target:
`Fixes ENG-123, DES-5` on task ENG-123 reads `Fixes ENG-123, ticket DES-5`. `skip` and `ignore` get the
same treatment before any identifier, the task's own included. `relates to` and `related to` are left
alone, since Linear documents them as changing no status. In a title, every identifier but the task's own
is dropped with whatever only framed it (`[DES-5] Fix login` becomes `ENG-123: Fix login`), because a bare
identifier in a title links with no magic word; `ENG-NEW` loses its hyphen in both, since it asks Linear to
create an issue.

An identifier counts only when its team key is one the install's Linear connection can see, so `Fix SHA-256
hashing` stays as written. The keys are read once, across every page of teams, and only when the text
holds a key-shaped token other than the task's own, so a pull request that names only its own issue makes
no Linear call and a project that is not Linear-tracked makes none at all. When there is no connection, a
page fails, or the read times out, opening the pull request carries on: the guard matches by shape and
the title is not rewritten. `h9k task add --from-pr` and the auto-review path find a Linear identifier in
a pull request's title or body the same way (against the visible team keys, not only the project's
default team), and a Linear identifier wins over a GitHub closing reference in the same text. Closeout
posts nothing to a Linear issue and moves no Linear state. Accepted limits: a key limited by team cannot
see every team, so an identifier from a team it cannot see is not guarded, and a Linear URL or markdown
link with no word before it is not guarded either. Whether the inserted word fully stops Linear linking is
unverified; it follows the matcher Linear publishes, and a person should run the live check before relying
on it.

### Claude Code accounts

`h9k connection add claude-code --config-dir <dir>` · `h9k project set <project> --claude-code-account <connection|default>` ·
`h9k connection list` · `h9k project show` · `h9k doctor`

A project can run every Claude Code session Hall9k starts for it under a different Claude Code login than
the machine's default, by binding it to a claude-code connection. The connection is a Claude Code config
directory you have already logged in to yourself: run `CLAUDE_CONFIG_DIR=~/.claude-alt claude` (on Windows,
`$env:CLAUDE_CONFIG_DIR='C:\Users\you\.claude-alt'; claude` in PowerShell), then `/login` inside it. Hall9k never
logs in, never reads the login's Keychain item or credentials file, and never handles a token; it only
confirms whose login the directory holds.

`h9k connection add claude-code --config-dir ~/.claude-alt` records the directory as an absolute path with
`~` expanded and no trailing separator. It is never resolved through a symlink, because on macOS Claude
Code keys the login to that exact string. Relative paths and filesystem roots are refused. Before anything
is recorded, the directory has to exist, and `claude auth status`, run with `CLAUDE_CONFIG_DIR` set to it,
has to report a logged-in account with an email and an org id. A logged-out directory is refused with the
line to log it in. A status with no account is refused too, naming the credential that hid it: an
`ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN`, or `CLAUDE_CODE_OAUTH_TOKEN` in the environment outranks the
directory's own login. The email, org id, org name, and subscription type are recorded on this node only.
Adding the same directory again re-observes the existing connection, which is how a deliberately changed
login is accepted, and it clears a refusal at once. `h9k connection list` shows each claude-code
connection's id, directory, email, and the number of projects bound to it.

`h9k project set <project> --claude-code-account <connection>` binds the project, naming the connection by
the id `connection list` prints (full or short) or by its directory. A connection this node does not hold,
or one of another provider, is refused, and `default` clears the binding. The binding is a node setting,
never a team one: it is not replicated, so each node of a project chooses its own account, and `h9k project
show` prints the bound directory and email and says so. An unbound project runs exactly as before, except
that any `CLAUDE_CONFIG_DIR` inherited from the environment is removed, so it always means the default login.
After its confirmation the command prints what the change means: the account now bound (its email and
directory, or "an unobserved account" when no email is recorded) or that the project is back on the default
login, that only work dispatched from now on moves while runs already dispatched keep their account, that
Claude Code windows already open keep their old login until they are relaunched from a freshly printed line,
and that the orchestrator recipe needs regenerating because its spawn lines carry the account.

Every spawn under a bound account first checks the account: the directory still exists, and `claude auth
status` still reports the recorded email and org id. On Windows that check finds an npm install's
`claude.cmd` as well as `claude.exe`, by trying each PATH directory with each PATHEXT extension the way the
shell does; a `.ps1` is never chosen, because it cannot be started without PowerShell. A pass is reused for at most five minutes. A missing,
logged-out, or different login refuses the spawn and never falls back to the default login, and the
refusal names the directory and the fix. A run keeps the account it was dispatched under (frozen at
dispatch, at `h9k task start`, at `h9k task drive`, and at `h9k pr review`), so changing a binding moves only
work dispatched afterwards; a run dispatched before this existed keeps the default login.

#### Lines you paste

Hall9k starts nothing from a line it prints for you to paste, so a bound project's account rides on the line
itself. The window line from `h9k orchestrator project` and `h9k orchestrator launch-text show --project`, the
resume and fresh lines and the human-gate step-in line from `h9k task drive`, and the discovery resume line in
`h9k plan show` all set `CLAUDE_CONFIG_DIR` to the binding's recorded directory, immediately before the
`claude` command:

```bash
cd "/path/to/home" && CLAUDE_CONFIG_DIR='/Users/you/.claude-alt' claude --strict-mcp-config ...   # ~/.claude-alt, as recorded
```

PowerShell has no way to set a variable for one command, and a plain `$env:` assignment would stay set for
the rest of that shell, so every Hall9k line you pasted there afterwards (an unbound project's, or the node
window's) would run under the bound account too. So in PowerShell the statement holding `claude` is wrapped
in a `try` block that sets the variable and a `finally` block that clears it again, however `claude` exits:

```powershell
cd "C:\path\to\home"; try { $env:CLAUDE_CONFIG_DIR='C:\Users\you\.claude-alt'; claude --strict-mcp-config ... } finally { Remove-Item Env:CLAUDE_CONFIG_DIR -ErrorAction Ignore }
```

The wrapper takes the whole statement, so a stored `cd C:\x && claude ...` keeps its `cd` as the guard and a
stored `echo hi | claude -p` still parses. The `finally` clears the variable rather than restoring an earlier
value, so a `CLAUDE_CONFIG_DIR` you had set in that window yourself is gone afterwards too. The path is
single-quoted, so any directory survives (a quote in it is written `'\''` in POSIX and `''` in PowerShell).
A line for an unbound project is exactly what it was before. The account is added when the line is printed,
to a stored launch text and the computed default alike, on the first unquoted `claude` that begins the line or
follows `&&`, `||`, `;`, or `|`. A stored claude-code text with no such word is printed as stored, followed by
a sentence naming the directory to set yourself. A stored text that already names `CLAUDE_CONFIG_DIR`, which
one stored before `launch-text set` refused it can, is also printed as stored, followed by a sentence saying it
sets the variable itself and should be stored again without it. A text stored for any other CLI never gets
the account. The node window line
(`h9k orchestrator node`, and `launch-text show` without `--project`) never carries one, because the node has
no binding. The solution window line printed by `h9k solution init` and `h9k solution add` carries the account
every member agrees on, and nothing when they disagree or none is bound.

The two paste handoffs, `h9k task drive --print-prompt` and `h9k pr review`, hand you a prompt or a briefing
rather than a launch line, so for a bound project each one also names the account (its recorded email and
directory, or "an unobserved account" and the directory when no email is recorded) and prints a start command
on a line of its own that runs under it:

```bash
CLAUDE_CONFIG_DIR='/Users/you/.claude-alt' claude --settings "/Users/you/.hall9k/runs/<run>/settings.json"
```

In PowerShell the command carries the same `try`/`finally` wrapper as every other printed line. The command
passes the handoff's settings file, and the handoff's lines that would otherwise tell you to start Claude Code
with `--settings` yourself point at it instead. Like every printed line it names the project's current binding,
not the account a re-entered run froze, so the session you start registers the account the next `h9k task
drive` will offer to resume. `h9k pr review` reads the binding before it adopts, attaches, or records anything,
and a binding to a connection this node no longer records refuses the lap there. A handoff for an unbound
project prints neither the account nor a start command and is exactly what it was before.

Because the prefix is added at print time, `h9k orchestrator launch-text set` refuses any text containing
`CLAUDE_CONFIG_DIR`. To store a line you copied from `launch-text show`, remove what Hall9k added first (the
prefix in POSIX, and in PowerShell both the `try { $env:...; ` before the statement and the `finally` block
after it); `show` prints it with the account again. Bind the account with `h9k project set <p> --claude-code-account` instead.

A conversation lives in the transcripts of the config directory it started under, and `claude --resume` looks
only in the directory it runs under. So `h9k task drive` records the account a registered session runs under
(a connection, the default, or unrecognized, never the path) and offers a resume line only when that equals
the project's current binding. Otherwise it prints the fresh line as the line to paste, preceded by a sentence
saying the earlier conversation lives under a different Claude Code account. A session whose
`CLAUDE_CONFIG_DIR` names no claude-code connection is never offered a resume. Hall9k never copies transcripts
between directories.

After you change a binding, a few lines can still point at a conversation they will not find. A step-in or
resume line printed after the change, for a session started before it, carries the new directory, and the
old conversation is not there. `h9k task drive` catches this for its own resume line, as described above,
but nothing records the account of a plan's discovery session, so the discovery resume line in `h9k plan
show` is one of these lines, as are the step-in lines a recipe holds. Start a fresh session instead. Regenerate the project's orchestrator recipe (the
orchestrator-recipe-generator skill) after a binding changes too: the generator writes the account prefix
into the recipe's scoped spawn, fallback, and step-in lines once, when it runs.

Windows on different Claude Code accounts cannot discover or message each other. That is a Claude Code limit
Hall9k does not work around. The feed courier runs under its project's account, so it still reaches that
project's window when the window was started from the line Hall9k printed. A bare `claude` you type in a
project folder yourself is outside Hall9k and runs under whatever account that terminal has.

To log a directory in by hand, run `CLAUDE_CONFIG_DIR=~/.claude-alt claude` and then `/login` inside the
session, before you register it with `h9k connection add claude-code --config-dir ~/.claude-alt`.

When the daemon refuses an account, `h9k status` prints one needs-you line per refused connection. Until
the account passes again, no new work starts for the projects bound to it: the dispatcher leaves their
tasks unclaimed, and plans, feedback steps, and auto-pr-review wait. Runs whose session was refused are
held rather than failed. A held run gives its concurrency slot back while it waits, so other projects' work
keeps running. The daemon re-checks the account on its own and resumes the held runs once the check
passes, waiting as well for any node-wide launch hold to clear and for a free concurrency slot. A session that exits at once with no work done under a bound account is re-checked without the
five-minute reuse before the node-wide launch hold is raised; when the check fails, the account is refused
and the node-wide hold stays down. A CLI spawn (`h9k task start`, `h9k task delegate`, `h9k task drive
--direct-launch`, `h9k orchestrator measure --project`) runs the same check before it claims, cuts a
worktree, or records anything, and exits non-zero with the same text on stderr.

`h9k doctor` shows each bound connection's email, org name, and subscription, or the problem it found. It
warns when one of the override variables above is set in its own environment, when a bound directory's
`settings.json` sets an `apiKeyHelper` or one of those variables in its `env` block, and when a solution's
members are bound to different accounts (a solution follows its members, so it resolves to their shared
account when they all agree and to the default login otherwise).

Doctor also warns about an inherited `CLAUDE_CONFIG_DIR`, whether or not this node records any claude-code
connection. Every session that resolves to the default login has that variable removed, so a node that used to
run everything under the directory it names now runs those sessions under the default login without a word.
Neither warning changes doctor's exit code.

- **The daemon carries it.** When the running h9kd inherited a non-empty `CLAUDE_CONFIG_DIR` (it was started by
  hand or by `h9k daemon start` from a shell that exports it with no autostart registered, or under the AppHost
  dev loop), doctor names the daemon and the value, whatever its own shell carries. Every session the daemon
  starts under the default login (for a project with no bound account, or for a solution whose members do not
  all share one) runs under the default login regardless of that value, while a bound project's sessions run
  under their own connection's directory. To use that directory, register it with `h9k connection add
  claude-code --config-dir <dir>` and bind the projects that should use it with `h9k project set <project>
  --claude-code-account <connection>`. Otherwise remove the variable from the daemon's environment and restart
  the daemon. The daemon records the value it inherited, or that it inherited none, in its pid file beside its
  pid and start time, and no other variable. Doctor trusts it only for a daemon that is still running, so a pid
  file a stopped daemon left behind never warns.
- **The daemon cannot be read.** A running daemon started from a build that predates the record (after `h9k
  update --no-restart`, for instance) left nothing to read, so doctor prints one line saying it cannot tell
  whether the daemon carries the variable and that restarting the daemon lets it tell.
- **Doctor's own shell carries it.** Every Claude Code session h9k itself starts from that shell under the
  default login (for example `h9k task start`, `h9k task delegate`, `h9k task drive --direct-launch`, and `h9k
  orchestrator measure`) runs under the default login regardless of it. A line printed for a project with no
  bound account, or for the node's own window, carries no account, so pasted into that shell it runs under the
  directory the variable names, and a daemon started directly from that shell inherits the variable. Unset it
  before pasting such a line or starting the daemon.

### Install and the daemon

`h9k install` · `h9k update` · `h9k uninstall [--purge-data]` · `h9k daemon start | stop | status` ·
`h9k daemon autostart enable | disable` · `h9k daemon autostart launch`

The daemon checks for a newer release every six hours and only ever tells you: through the
orchestrator feed, a line in `h9k status`, and the release section of `h9k doctor`, which runs
the lookup live and reports current, a newer release available (naming `h9k update --restart` when
a daemon is running on this node and plain `h9k update` when none is), or could not check with the
reason. It never updates anything itself; see
[operations.md](operations.md#installing-on-a-bare-machine) for the cadence and
`h9k config set --release-check-interval-hours`.

`h9k daemon autostart launch` is the one command in this section nobody types: it is the vehicle
the Windows logon task runs, and it exists to open `h9kd.log` with an append handle the daemon can
inherit, since a handle cannot be passed through the VBScript command line the registration
composes (Decisions Log #222). See [INSTALL.md](INSTALL.md) for the Windows mechanics around it,
including the one-time `h9k daemon autostart enable` an already-registered machine needs.

`uninstall` takes the platform off the machine — binaries, PATH link, autostart, and everything
else `install` itself wrote under `~/.hall9k` — but leaves a registered project's home,
credentials, and the `hall9k-postgres` Docker container's data volume untouched by default, so a
later `install` reconnects to it. `--purge-data` is the only path that destroys the volume too,
and it asks first.

| Command | What it is for |
|---|---|
| `h9k install --repo <path>` | Publishes from a hall9k repository checkout, meaning the directory holding `Hall9k.slnx`, taken as given and never searched upward. |
| `h9k install --from-release <dir>` | Installs from an already-downloaded, already-extracted release payload (binaries, `skills/`, `templates/`, and a `VERSION` file) instead of building, which is what the bootstrap scripts and `h9k update` use. |
| `h9k install --restart` | Brings the daemon up on the fresh binaries without asking, whether or not one was already running: `h9k daemon stop`, then `h9k doctor --yes --no-configure` (which recreates a stale `hall9k-postgres` binding and repairs the schema), then `h9k daemon start`. |
| `h9k install --no-restart` | Leaves things as they already were — a running daemon on its current binaries, or a stopped one left stopped — until the next `h9k daemon start` or an explicit `--restart`. |
| `h9k update --repo <owner/repo>` | Names the GitHub repository releases are fetched from. |
| `h9k update --restart` | Brings the daemon up on the fresh binaries without asking, whether or not one was already running, the same as on `install`. |
| `h9k update --no-restart` | Leaves things as they already were — a running daemon on its current binaries, or a stopped one left stopped — until the next start or an explicit `--restart`. |
| `h9k daemon start --binary <path>` | Starts an explicit `h9kd` binary directly, rather than through a registered autostart job, where a relative path is resolved against the current directory and must exist. |
| `h9k daemon autostart enable` | Registers start-at-login. On Windows it keeps the existing `\Hall9k\h9kd` task's run level, and registers `LeastPrivilege` (not elevated) when none is registered, whatever the shell's elevation. Registering at `HighestAvailable`, whether kept or asked for, is refused from a shell that is not elevated. A refused kept level says to re-run from an elevated shell, and a refused `--run-level highest` also offers `--run-level limited`. |
| `h9k daemon autostart enable --run-level highest\|limited` | Windows only, and the only way to change the level: `highest` registers `HighestAvailable` (the daemon and every agent it dispatches run as an administrator), `limited` registers `LeastPrivilege`. Every start that goes through the task (logon, and `h9k daemon start` without `--binary`) runs at that level; `h9k daemon start --binary` and any start with autostart not registered inherit the shell's elevation. The operator's Claude windows and the daemon must be at the same elevation for the feed courier to reach a window. Refused on macOS and wherever autostart is unsupported. |
| `h9k daemon autostart launch --binary <path>` | Names the installed `h9kd` this launch starts, which is the one `autostart enable` recorded and is never resolved afresh. |
| `h9k daemon autostart launch --log <path>` | Names the log `h9kd`'s standard output and error are appended to, `~/.hall9k/h9kd.log` by default. |

Covered in [operations.md](operations.md#the-daemon-lifecycle) and [INSTALL.md](INSTALL.md).

### The daemon's operating settings

`h9k config show` · `h9k config set`

The node ceiling (`--max-concurrent-task-runs`, counted directly in task runs), the per-run
session cap's global default (`--session-cap-per-run`, overridable per task with
`h9k task set-session-cap` even mid-run), the per-role model overrides, the interactive-claim
staleness threshold, the node-level review-cycle caps (compliance, adversarial, final-full-pass,
and the task-lifetime budget — each overridable per project, and per task too via
`h9k task set-review-caps`), the review stage composition (`--review-stage-composition
<VALUE>`, [above](#tasks-development-and-dispatch); the node level has no clearing word and needs
`--accept-reduced-review` for a value that removes a load-bearing guarantee, Decisions Log #129),
a periodic token-spend budget (`--spend-budget <tokens|none>`
paired with `--spend-period <day|week>`, backlog: spend-governor step three, Decisions Log #120) —
once the current period's recorded spend reaches the budget, the dispatcher declines to claim
further queued work until the period rolls, gating claims only and never touching work already
claimed; `--spend-budget none` clears it back to unbudgeted, since "no budget" has no compiled
default number the way the review caps do; and the message sweep's own poll ranges
(`--message-poll-active-min`/`-max`, 15 to 25 seconds by default, and `--message-poll-idle-min`/
`-max`, 30 to 45 seconds by default; idea 202383dc, M1b), each a floor that must stay at or below
its own ceiling once this call's change applies; and the two caps bounding how much of a project's
recorded lessons any one dispatched prompt carries (`--lesson-prompt-max-lessons`, 15, and
`--lesson-prompt-max-characters`, 4000; idea d805fd8b, piece 5), two rather than one because
thirty short lessons and three essays are each a prompt nobody reads; and `--lesson-picker`
(`off`, `shadow` or `on`; `shadow` by default), which says whether a one-turn session with no tools
picks, once per task before its first build, the lessons its prompts carry (the pick is recorded and
`h9k task show` prints it; `shadow` leaves every prompt unchanged, `on` carries the set, and any
failed or empty pick falls back to newest-first with the reason recorded). The picker runs on the
courier's model and effort, so `--model-courier` and `--effort-courier` move it too. Unlike the four review-cycle caps above, the
spend budget and the per-role model overrides (`default` clears an override) both have a real way
back once set. Every one of these is durable in the platform config file so a fresh machine or an
autostarted daemon runs with the operator's settings without an environment variable ritual, and
every one except the interactive-claim staleness threshold, the invite expiry, the two
lesson-prompt caps and the lesson picker takes effect only on the daemon's next start; those five are read fresh from
the file at the moment each is used, so they are in force the instant they are written.
`h9k status`'s own Queued section names a stopped concurrency or spend gate honestly, but only for
whatever a running daemon last confirmed, so raising a spent budget still needs a restart before
the queue moves again. `show` resolves and names each setting's origin (environment variable,
config file, or built-in default); `set` merges a change into the file. See
[operations.md](operations.md#daemon-operating-settings).

The rest of what `h9k config set` takes, one sentence each. The message-poll and invite-expiry options
(and `--auto-pr-review-mint-hold`) are in [the distributed-team tables](#the-distributed-team-identity-fleet-and-holding), and the two
lesson-prompt caps are under [Decisions and lessons](#decisions-and-lessons).
[operations.md](operations.md#every-key-in-the-hall9k-section) has the config-file key, the
environment variable that outranks it, and the default for every one of them.

| Command | What it is for |
|---|---|
| `h9k config set --max-concurrent-task-runs <N>` | Sets how many task runs may be live on this node at once, which is the node's own admission ceiling. |
| `h9k config set --max-concurrent-agent-sessions <N>` | Is the retired session-denominated ceiling, still writable and still read as a fallback that converts to `floor(n/2)` runs, minimum one, when the run-denominated setting is absent. |
| `h9k config set --session-cap-per-run <N>` | Sets the global default for how many agent sessions one run may hold at once, which `h9k task set-session-cap` overrides per task. |
| `h9k config set --default-model <model>` | Sets the platform default every agent session runs on unless a more specific level says otherwise, with `default` clearing it back to the built-in `claude-opus-5-5[1m]`. |
| `h9k config set --orchestrator-model <model>` | Sets the model the node's orchestrator window runs on, independent of `--default-model`, with `default` clearing it. |
| `h9k config set --orchestrator-effort <low\|medium\|high\|xhigh>` | Sets the reasoning effort the node's orchestrator window runs at, independent of `--effort` and every dispatch effort, with `default` clearing it. |
| `h9k config set --effort <low\|medium\|high\|xhigh>` | Sets the node-wide reasoning effort level every headless agent session runs at (the daemon's dispatches, `h9k task start` and `h9k task delegate`), with `default` clearing it. It is the level beneath every other one. It exists because a headless session ignores the owner's user-level `effortLevel` and honors the `--settings` file the daemon hands it, and Claude Opus 5.5 defaults to medium where earlier Opus models defaulted to high. |
| `h9k config set --effort-build`, `--effort-fix`, `--effort-review`, `--effort-synthesis`, `--effort-refinement`, `--effort-publication`, `--effort-courier`, `--effort-security-preflight`, `--effort-challenge` `<low\|medium\|high\|xhigh>` | Set this node's effort for one session role (`--effort-courier` also moves the lesson picker), in the same named shape as the per-role model options, with `default` clearing one. A role's value sits above `--effort` and below a project's or a task's own. |
| `h9k config set --effort-review-verify`, `--effort-review-finalpass` `<low\|medium\|high\|xhigh>` | Set a narrower effort for the Verify-shape review pass and the mandatory final full pass, each falling through to `--effort-review` when unset, the way the matching model options do. |
| `h9k config set --model-build <model>` | Sets this node's model for the Build role, the session that writes the feature. |
| `h9k config set --model-review <model>` | Sets this node's model for the Review role, the independent reviewer over a run's diff. |
| `h9k config set --model-review-verify <model>` | Sets a narrower override for the Verify-shape review pass, which falls through to `--model-review` when unset. |
| `h9k config set --model-review-finalpass <model>` | Sets a narrower override for the mandatory final full pass, which falls through to `--model-review` when unset. |
| `h9k config set --model-fix <model>` | Sets this node's model for the Fix role, the session that applies review findings. |
| `h9k config set --model-synthesis <model>` | Sets this node's model for condensing a fan-in of blocker handoffs. |
| `h9k config set --model-refinement <model>` | Sets this node's model for the Refinement role, the session a plan (`h9k plan start`) dispatches to refine a draft. It sits above the node's default model and below a project's `--model`, and a draft's own model does not move it. `--effort-refinement` follows the same chain through the project's `--effort` and the node-wide `--effort`. |
| `h9k config set --model-publication <model>` | Sets this node's model for writing a task up as an external tracker card. |
| `h9k config set --model-courier <model>` | Sets this node's model for the feed courier, where `default` does not clear to the platform default because the courier's own floor is `claude-sonnet-5-5`. It also sets the model the lesson picker runs on, which resolves as the courier does. |
| `h9k config set --model-challenge <model>` | Sets this node's model for the Challenge role, the session `h9k task challenge` runs on a draft. `default` does not clear to the platform default: the role's own floor is `claude-opus-5-5[1m]`, whatever `--default-model` says, and a draft's own model does not move it. `--effort-challenge` has a floor of `high` the same way, skipping the node-wide `--effort`. `h9k config show` prints the value in force and where it came from. |
| `h9k config set --lesson-picker <off\|shadow\|on>` | Sets what this node does with the lesson picker, a one-turn session with no tools that picks, once per task before its first build, which recorded lessons the task's prompts carry. `off` runs no picker and records nothing; `shadow`, the default, picks and records it on the task while every prompt stays as it was; `on` also puts the picked set into the build, follow-up, fix, rebase and gate-repair prompts and the conformance review pass (the adversarial and Verify passes keep newest-first). Anything else is refused, naming the three words. Read fresh at every prompt composition, so it is in force at the next one with no daemon restart. |
| `h9k config set --model-security-preflight <model>` | Sets this node's model for the pull-request review pre-flight (idea 6be68ee2, finding 1, phase one), the short, no-checkout security lap every pr-review dispatch now runs first, reading the pull request's own changed-file list and diff hunks through `gh` before any worktree is cut. `default` does not clear to the platform default here either: the pre-flight's own floor is `claude-opus-5-5`, since it reads attacker-written text before any worktree or permission scoping to a real checkout exists. |
| `h9k config set --max-compliance-review-cycles <N>` | Sets this node's cycle cap for the conformance review track, with no clearing word, so the way back is the compiled default's own number. |
| `h9k config set --max-adversarial-review-cycles <N>` | Sets this node's cycle cap for the adversarial track, with the same resolution order and the same lack of a clearing word. |
| `h9k config set --max-final-full-pass-rounds <N>` | Sets this node's cap on consecutive mandatory final-full-pass rounds. |
| `h9k config set --lifetime-review-cycle-budget <N>` | Sets this node's task-lifetime review-cycle budget, counted across every run and follow-up a task has had. |
| `h9k config set --spend-budget <tokens\|none>` | Sets the node's periodic token-spend budget, past which the dispatcher declines further claims until the period rolls, and `none` clears it. |
| `h9k config set --spend-period day\|week` | Sets the window the spend budget resets on, `week` by default, in UTC with the week starting on Monday. |
| `h9k config set --review-stage-composition <value>` | Sets the node's review stage composition, one of `full-pipeline`, `adversarial-only`, `conformance-only`, `skip-final-pass`, or `none`. |
| `h9k config set --accept-reduced-review` | Acknowledges the consequence of a composition that removes a load-bearing review guarantee, which those values require. |
| `h9k config set --interactive-claim-stale-after-days <days>` | Sets how many days an interactive claim can sit untouched before `h9k status` nudges about it, three by default, read fresh on every render. |

**Two of these settings decide which model runs what, and they are deliberately independent.**
`--default-model` is the bottom of the agent-dispatch chain: a session's model is the task's own
`--model`, then the project's `--model`, then this node's per-role default, then the default model,
which ships as `claude-opus-5-5[1m]`. `--orchestrator-model` is a separate lever for the
window you talk to, not for the sessions it dispatches. It is the model that `recipes/settings.json`
is rendered for, so raising or lowering the model dispatched agents run on never moves your own
window, and the reverse. A window's model resolves as the project's `--orchestrator-model`, then the
project's `--model`, then the node's `--orchestrator-model`, then the node's `--default-model`, then
the platform fallback, and `default` clears an override at whichever level it was set. `h9k config
set` re-renders the node's own `recipes/settings.json` on the spot, and `h9k project set` does the
same for that project's file, but a project window that defers to the node is caught up only the next
time `h9k project init` runs or that project's own model changes. `h9k config show` and `h9k project
show` print the resolved value and where it came from.

**The window's reasoning effort is the identical lever, for effort rather than model, and just as
independent of dispatch.** `--orchestrator-effort` is the model lever's own sibling: it is the
effort `recipes/settings.json` is rendered for, resolved as the project's `--orchestrator-effort`,
then the node's `--orchestrator-effort`, then the model's own default — nothing more. No dispatch
effort ever reaches it: not a task's own, not a project's `--effort`, not this node's per-role
value, and not the node-wide `--effort` either, so a node running a high `--effort` for its
dispatched sessions never finds its own window silently raised. Unlike the model chain, there is no
project `--effort` rung and no legacy step: the model chain's step 2 (a project's `--model`) exists
only because every window followed the agent-dispatch model before the orchestrator override
existed, and this setting carries no such history to preserve. `default` clears an override at
whichever level it was set, and unset at both levels renders exactly as it does today, with no
`effortLevel` key at all. `h9k config set` re-renders the node's own file on the spot when given
`--orchestrator-effort`, and `h9k project set` does the same for that project's file; a project
window that defers to the node is caught up only at its next `h9k project init`, the identical
gap the model lever has. `h9k config show` and `h9k project show` print the resolved value and
where it came from. A scoped session launched with `--settings recipes/settings.json` inherits
this effort unless its own launch line passes `--effort`.

The node ceiling has a per-project counterpart in the same denomination:
`h9k project set <project> --max-parallel-tasks <N|default>` (Decisions Log #140) caps how many of
one project's task runs may be live at once. It is a ceiling, never a reservation — nothing is
held free for an idle project — `0` pauses the project, and it lives on the project's own stream
rather than in the config file, so a change lands on the next dispatch cycle with no restart.

Which project a free slot actually goes to is a rotation (Decisions Log #141): the eligible
project longest unserved since its last dispatch wins the next one; which of its own tasks takes
the slot is decided by rank before assignment age (Decisions Log #188) — a
follow-up lap past its first pull request outranks a retry or hand-back, which outranks a plain
first claim — with no configuration and nothing to set on a single-project node beyond that.
`h9k project set <project> --priority high|normal|low|default` overrides it for a focus — a higher
tier wins every free slot while it has ready work and releases itself the moment its queue drains,
which is what makes it the opposite lever to the sticky cap-0 pause; `default` is the clearing
word, putting the project back in the rotation. Nothing preempts either way:
ordering decides only who receives the next free slot, and every claim logs one sentence naming
the winner and why. See [operations.md](operations.md#who-gets-the-next-free-slot).

### Orchestrator windows

`h9k orchestrator node [--cli]` · `h9k orchestrator project [PROJECT] [--cli]` ·
`h9k orchestrator register --project --session --pid [--cli] [--replace]` ·
`h9k orchestrator deregister --project --pid` · `h9k orchestrator status [--project]` ·
`h9k orchestrator feed --project <name> [--drain] [--since <time>]` ·
`h9k orchestrator launch-text show | set` · `h9k orchestrator measure` ·
`h9k orchestrator refresh-anchors`

Never launches anything — the design's own explicit refusal to have Hall9k spawn an interactive
session. `node`/`project` print that window's daemon liveness, its launch text (the exact line to
paste into a fresh terminal to start one), its recipe and journal paths, and its last-measured
cost or "not measured"; with no project named and more than one registered, `project` prints one
block per project rather than guessing. `feed` is what a window runs at start-up to learn what
happened while none was live: everything past that project's own cursor that its
`--orchestrator-feed` band admits, oldest first, grouped by task, each written as one plain line
by the feed's own table of event type to wording. A teammate's replicated activity on a task your owner root
may not act on is left out, and another owner abandoning or resolving one of your own tasks is shown at every
band as an urgent item naming who did it and why. `--drain` moves the cursor after printing; without it the same items
come back, which is what makes a plain read repeatable. `--since` reads history and never moves
the cursor, so two windows catching up cannot consume each other's news, and the two flags are
refused together. It is a cursor over this node's own event log plus a filter, never a second
store — see
[concepts.md's The orchestrator feed](concepts.md#the-orchestrator-feed) for the three bands and
what each one carries. `launch-text show`/`set` reads and replaces the launch
line for a given agent CLI (`--cli`, default `claude-code`) — the node's own in the platform
config file, a project's own with `--project` — and `measure` runs a
fixed, cheap-model, non-interactive probe against it so a "lean window" claim is a number, not an
adjective. `refresh-anchors` re-renders `recipes/launch-anchor.md` in the node home and in every
registered project home that already has one; `h9k install` and `h9k update` run it through the newly
installed binary after the swap (and, under `--restart`, after the doctor step, so the registry read sees the migrated schema), so a project window never launches on an anchor older than the
installed build, and an unreadable registry or unwritable home is reported and skipped rather than
failing the install. The recipe content itself (what the window is, its start-up sequence, how it spawns
scoped sessions) is never platform-rendered — only a tiny, always-overwritten hand-off file is —
written instead by the `orchestrator-recipe-generator` skill, which `h9k install` and
`h9k project add`/`init` publish and seed. See
[README's Orchestrator windows](../README.md#orchestrator-windows) for the full picture.

A window that is already open does not have to run `feed` again to stay current: the daemon's
**feed courier** spawns a short-lived, cheap-model session that delivers a project's undrained feed
items into the live window and exits, once the feed has something to say, a window is registered
live for the project on this node, no courier is already running, and a batching wait has elapsed.
Urgent items (a park, a dispute, daemon trouble, a message from a person, a reply to a review you left) go at once. Two settings
tune it: `h9k project set <project> --courier-max-wait <seconds>|default` is that project's ceiling
on the batching wait (sixty seconds by default), and `h9k config set --model-courier <model>` is the
node's model for the role, which bottoms out at `claude-sonnet-5-5` and does not clear to the platform
default. The mechanism is in [concepts.md's The feed courier](concepts.md#the-feed-courier).

When couriers keep failing, the daemon backs off (one minute, then two, four, eight, sixteen, and
thirty at the defaults) rather than spending the day's spawn cap, and two commands make that visible.
The courier line of `h9k status` for a project with a window registered here reads, for example:

```
courier: failing, 14 in a row since 20:01, next try in 12m, last: hall9k-9f is not reachable
```

Once the next-attempt time has passed it says `next try at the next sweep`, never a zero or
negative duration. The reason is the text after `COURIER-OUTCOME: failed -` when the courier's
session gave one, and otherwise `no reason given`, `timed out after 3m`, `ended without an outcome
line`, or `daemon error: <message>`; newlines are collapsed to spaces and it is cut to 120
characters with an ellipsis. When states overlap, `in flight` wins, then `blocked`, then `day cap
spent`, then `failing`, and the winner appends the streak count (`in flight (dispatched 20s ago), 14
failed in a row`). While a project's day cap has held a courier back today, the line says `day cap
spent` and gives the local time the day rolls over (00:00 UTC).

On Windows, while a project's window is live, elevated, and the running daemon is not, no courier can
reach it (see [concepts.md's The feed courier](concepts.md#the-feed-courier)), and the courier line
reads:

```
courier: blocked, the window is elevated and the daemon is not; never delivered
```

with the fix on the next line. With autostart registered the fix is `h9k daemon autostart enable
--run-level highest` from an elevated shell, then `h9k daemon stop` and `h9k daemon start`; with no
autostart it is `h9k daemon stop`, then `h9k daemon start` from an elevated shell; either way,
opening the window without elevation fixes it too. The CLI works the verdict out live, reading the
registered window's process and the running daemon's with the same reader the daemon uses, so it
is never stored, and with no daemon running nothing reads as blocked. `h9k orchestrator status`,
which prints no courier line, appends the same `courier: blocked, ...` sentence and fix after the
window's presence sentence. `h9k orchestrator register` still registers such a window but prints a
warning with the same fix; it says nothing when the levels match, when no daemon is running, or when
either level cannot be read.

`h9k doctor` has a **courier section**, run after the database check passes and skipped under
`--no-configure` like the release check. It lists every project with an orchestrator window
registered on this node. It warns on a failure streak of five or more in a row (with the same
reason the status line gives), on a spent day cap, and on a feed item left undrained for more than an
hour while the project's window is live and was registered at least an hour ago; a project already
warned for its streak is not warned again for the undrained hour. The undrained check pages past a
long run of unrelated events without moving the feed cursor, and says so, rather than reporting `ok`,
if the feed is too long to reach the end of. A healthy or quiet project gets one `ok` line, and a node
with no registered window says so in one line. On Windows the section also gives each live window's
elevation beside the daemon's (`hall9k: window elevated, daemon not elevated`), each one `elevated`,
`not elevated`, or `unknown` when the token cannot be read, and warns for a window that is blocked,
with the same fix the status line gives; a project warned for a block is not warned again for its
undrained hour. With no daemon running it says so in one line and compares nothing. macOS and Linux
show no elevation.

`register`/`deregister`/`status` are how the platform knows whether a window is actually up for a
project on this node. A window registers itself as the anchor's first start-up step, naming its
session, process id, and agent CLI; the recipe's restart and close steps deregister it, naming
that same process id, so the audit trail exists without the operator doing anything. A window
drops its own claim and only its own: `deregister` against a registration some other window holds
reports whose it is and leaves it standing, so a stale window's close step cannot unregister the
replacement that took over from it. Presence has to be declared rather than
discovered: Claude Code's own session registry cannot tell the orchestrator window from the
discovery, refinement, and planning sessions running in the same project home, and another
vendor's CLI may keep no registry at all, so liveness is checked against the process id alone.
Registering the same session again is a no-op; a second live orchestrator for the same project on
this node is refused naming the live one, unless `--replace` records that one as shut down first.
The daemon's presence sweep records a registered window whose process is gone as lost, and a
`register` that finds the previous window already gone records that loss itself in the same
write, so no window ever leaves the stream without an ending. `status`
and the `h9k status` header print the same line: the live window's session, CLI, process id and
age, or "none live" with the last shutdown or loss time.

### Flags that repeat across commands

A few flags carry the same meaning wherever they appear, and a handful of one-off flags are easy to
miss in the sections above.

| Command | What it is for |
|---|---|
| `h9k task register-session\|verify\|deliver\|delegate\|handback\|release --force` | Proceeds even though the claim's interactive session was recorded on another machine this one cannot check, which attests that you confirmed by hand that it has exited. |
| `h9k task handback --reason "<why>"` | Records why a headless agent is finishing the task, on the stream and in the follow-up's context. |
| `h9k task unassign --reason "<why>"` | Lets go of the task (a queued one is dequeued and its assignee cleared in the one append). Records why the task is being taken back, and leaves it unknown when omitted rather than inferring one. Refused on another owner's task unless an Owner-role member passes `--holder <name>` with `--reason`, the same override `h9k task abandon` takes. |
| `h9k project remove --reason "<why>"` | Records why a project is being archived, and leaves it unknown when omitted. |
| `h9k epic close --reason "<why>"` | States why the epic is done, which is required because closing without a reason is exactly the automatic close this platform never does. |
| `h9k epic list --state open\|closed\|all` | Filters epics by their state, and shows only the open ones by default. |
| `h9k solution close --reason "<why>"` | States why the solution is done, which is required because closing without a reason is exactly the automatic close this platform never does. |
| `h9k solution join --invite -` | Reads the invite bundle from stdin instead of argv, the same handling `h9k project join --invite -` gives a single secret. |
| `h9k solution add\|link --yes` | Answers the warning that a new member's repository owner or organization differs from every existing member's, which a session that cannot prompt needs to proceed. |
| `h9k task list\|epic list --solution <name>` | Narrows the list to the member projects of one solution known on this node. |
| `h9k task revise --objective "<sentence>"` | Replaces the objective with one outcome-phrased sentence, on a Draft. |
| `h9k task revise --criteria "<criterion>"` | Replaces the whole acceptance-criteria set, repeating the option for each criterion. |
| `h9k task revise --stacked-on-pull-request <number>` | Declares the stacked edge against a teammate's pull request instead of a local task, the same as on `task add`. |
| `h9k task write-jira --file <path>` | Names the JSON payload a card-authoring session composed, whose `format` may be `markdown` or `plain` and never `html`. |
| `h9k learn record "<claim>" --distilled-from <id>` | Records a merged lesson with the lessons it absorbed, repeatable, and the decider refuses a citation that resolves to nothing. |
| `h9k decide import --project <project>` | Names the project whose rulebook is being imported, defaulting to the project of the run you are importing from. |
| `h9k idea move <id> <project>` | Sets the project an idea belongs to when capture did not know it, or changes it when discovery says otherwise. |
| `h9k idea assign <id> [<member>] --holder <name> --reason "<why>"` | Lets an Owner-role member assign an idea another owner holds, naming whose it is and why, the same override `h9k task assign` takes. |
| `h9k idea unassign <id> --holder <name> --reason "<why>"` | Lets an Owner-role member let go of an idea another member holds, naming whose it is and why. |
| `h9k idea conclude`, `idea archive`, `idea promote` with `--holder <name>` and `--reason` | Let an Owner-role member end or promote an idea another owner holds, naming whose it is; on `conclude` and `archive` the `--reason` is both the ending's reason and the override's, and `promote` takes it for the override alone. |
| `h9k idea promote --project <project>` | Names the project the one task belongs to, required unless the idea is already assigned to one. |
| `h9k pr review --project <project>` | Names the project whose repository the pull request belongs to, and is optional when exactly one project is registered. |
| `h9k doctor --yes` | Remediates without asking, by starting Hall9k's own Postgres and creating the schema, which is what a script or a dispatched agent wants. |
| `h9k doctor --no-configure` | Repairs without ever recording a connection string, so with nothing configured it diagnoses and stops instead of writing Hall9k's default into the platform config file. It also skips the release check and the courier section. It leaves what `--yes` does for an address that is configured, starting a stopped `hall9k-postgres` and creating or updating the schema, unchanged. `h9k update --restart` and `h9k install --restart` pass it to the doctor step they run, so a database named by `HALL9K_CONNECTION_STRING` in another shell is not overridden by a guessed default. |
| `h9k uninstall --yes` | Skips the `--purge-data` confirmation prompt, which is required in a non-interactive session and has no effect without `--purge-data`. |
| `h9k install --now`, `h9k update --now` | With `--restart`, restarts the daemon at once instead of waiting for a live verification gate to finish, though `h9k daemon stop`'s own warning still prints. |

## Identifiers

**Tasks and ideas** take the full identifier **or an unambiguous fragment of it**. A fragment is
matched against either *end* of the identifier, its leading characters or its trailing ones, and
never against the middle: ids are UUIDv7, so they share a time-ordered prefix and it is the tails
that tell them apart. In practice you paste the eight characters the board printed, which are the
last eight:

```bash
h9k task show 28b19893
```

An ambiguous fragment is refused rather than resolved by guess, and the refusal says how many
things it matched so you know to use more characters.

**Projects and owners** are named, not fragment-matched on their id. An id has to be the whole
thing, because it is parsed as a UUID rather than compared as text, so `h9k project show 4a9e2088`
is refused even when exactly one project's id ends that way; paste the full id, or use the name.
The name resolves exact first and fragment second: `h9k project show hall9k` is never ambiguous
with a `hall9k-docs` registered alongside it, because the exact name wins outright. The fragment
pass only runs when nothing matched exactly, and it is a plain substring match, so with both of
those registered `h9k project show hall` matches neither exactly, matches both as a fragment, and
is refused as ambiguous. An owner matches on email as well as name, and `h9k owner show` with no
argument at all is correct on an install with one owner.

## When a command line is wrong

A wrong invocation does not produce a stack trace. It produces the failure, on stderr, followed
by that command's own help, at exit 64. Failures inside a command follow the same rule: they say
*why* on stderr and quote the relevant rule, so a caller (or an agent) can self-correct from the
message alone.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Success |
| 1 | Something else went wrong (including an unreachable Postgres, which says so and names the fix) |
| 64 | The command line was wrong, or a value failed validation |
| 66 | Not found |
| 69 | A conflict, such as an optimistic-concurrency loss |
| 70 | A business rule refused the operation |

64, 66, 69, and 70 are sysexits values, and each is carried by its own domain exception type
rather than inferred from a message.

## Calling h9k from an agent

The CLI is designed to be called by headless sessions mid-run, which is why it stays thin: it
opens a lightweight database session, does its work, and exits. There is no Wolverine host to
cold-start on every invocation.

Two things follow for anything scripting it. First, `h9k` works while the daemon is down: every
command lands in Postgres, and reads never need the daemon at all. Second, there is no
synchronous request and response with the daemon by design, so a command that triggers work
returns once the work is *recorded*, not once it is *done*.

Agent-facing commands are observation gates. `h9k task write-jira`, the sole executor of every
Jira write, verifies by reading the item back with its own follow-up REST call before recording
the outcome, so what gets recorded is what Jira answered rather than what the agent's own claim
was — it loads the registered Jira connection to authenticate every call against the right tenant
explicitly, the same strict lookup `h9k doctor` uses, refusing rather than guessing when more
than one is registered.
`h9k task link-jira` reads the key back through the connection before recording it, so what gets
recorded is what Jira answered rather than what the agent claimed. `h9k task link-issue` is the
same gate for GitHub — read back through `gh` before recording — and the platform's own
`gh issue create` claim goes through it exactly as an agent's would. When you add a command an
agent will call, that is the shape to follow.

`h9k task log-interaction` (above) is the one deliberate exception: it records an outside
interaction unconditionally, with nothing external to read back and verify the claim against, so
it is honest best-effort rather than an observation gate — the platform records what its own
channels can see, no more.

Two commands an agent might reach for do not exist yet: `h9k ask` and `h9k answer`. The design is
settled and the events are already on the task stream, but the commands are Slice 2. An agent
that needs a decision today makes the most reasonable call and records the assumption in its
handoff. See [scope.md](scope.md).
