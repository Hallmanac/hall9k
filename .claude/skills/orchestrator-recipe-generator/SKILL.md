---
name: orchestrator-recipe-generator
description: Generate or regenerate this project's (or this node's, or this solution's) orchestrator recipe: the files that let a human launch a lean, disposable orchestrator session for this project from a terminal, plus the recipes for the scoped sessions it spawns. Use when a project or solution is new, when the platform or the machine changed, or when Brian asks for the recipe to be redone.
---

You are writing the recipe for an orchestrator session: a node's, a project's, or a solution's. Read
this whole skill before touching anything. Do not implement platform features; you write prompts and
seed files only. Nothing you write here is rendered by the platform — the platform owns exactly two
files beside what you write (`launch-anchor.md` and `settings.json`), and you never touch either.
A solution home's `AGENTS.md` is a platform render as well, and you never touch it either.

## What an orchestrator session is

A window a human looks through, not an alarm. It runs in the project's directory (or, for the
node, at the node's home), owns its slice of the platform (drafts, walks, park rulings, merges at
the repository's bar, relaying between the human and running sessions, for a project; the
concurrency ceiling, the budget, the daemon, the binaries, `config.json`, project registration, for
the node), and never implements a feature itself; work enters through `h9k task add` and is built
by dispatched sessions.

The one-sentence seam: **the node owns the resource, the project owns the work.** A solution window
sits beside the project windows rather than above the seam: it directs the member projects' own
orchestrators and does none of their work itself.

## Which mode you are in

This skill runs from three places, sharing one discovery and one set of canonical blocks, and
writing three different recipe sets:

- **Project mode.** You were run from inside a project's home directory (or a worktree beneath its
  `repo/`). `h9k project list` names every registered project but does not print where any of them
  live — resolve which one by running `h9k project show <name>` for each name it lists and matching
  its `Home` field against the working directory (or an ancestor of it, for a `repo/dev` or
  `repo/wt-*` worktree); if that matches more than one project or none, stop and ask which project
  rather than guessing. Everything from here on that says "the project" means that one.
- **Node mode.** You were run from the node's own home — `h9k config show` prints the config
  file's own path, whose parent directory is the home; it defaults to `~/.hall9k` — or the human
  told you explicitly this is a node run. There is no project to resolve.

- **Solution mode.** You were run from inside a solution's thin home, `~/.hall9k/solutions/<name>`
  (or a directory beneath it). Resolve which solution by matching the working directory against the
  `Home:` line `h9k solution show <name>` prints: read `AGENTS.md` at the home's root (it is the
  platform's render, and its heading and `Solution key` line name the solution), run
  `h9k solution show "<name from AGENTS.md>"`, and confirm that its `Home:` line is the working
  directory or an ancestor of it. If `AGENTS.md` is missing or names no solution, or the `Home:`
  line does not match, run `h9k solution list --state all` and `h9k solution show` for each name
  until one matches; if none does, or more than one does, stop and ask which solution rather than
  guessing. A `Home:` line that says there is none means `h9k solution init <name>` has not run
  here: say so and stop. Everything from here on that says "the solution" means that one.

Do not infer the mode from anything else — not the invoking agent's own working directory if it
differs from both of the above, not a guess at what "seems more useful" to generate. If neither
resolves, say so and stop.

## What you discover, once, shared by both modes

Everything below is observed, never assumed. Where a fact cannot be observed, say so honestly in
the recipe rather than filling in a plausible guess (AGENTS.md's "never guess at unobserved
facts" applies to what you write here exactly as it does to the platform's own audit trail).

**The machine.**

- Operating system: `uname -s`/`-m` (or `$PSVersionTable.OS` on Windows) — this decides which
  shell the launch line and the monitor step render for. `h9k` itself already renders the
  computed default launch line for the OS it runs on (`LaunchTextDefaults.Render`), so you do not
  need to hand-adjust the launch line for this alone; the flag is for the recipe's other
  shell-shaped content (the monitor command, any paths).
- The operator's shell: `$SHELL` on POSIX; `$PSVersionTable.PSEdition`/`.Version` on Windows. A
  Windows machine's orchestrator runs `h9k` through PowerShell 7, never Git Bash: even where Git
  Bash's own `tail -F` works (GNU coreutils on PATH), the console codepage under Git Bash mangles
  `h9k`'s own box-drawing and glyphs. Confirm PowerShell 7 (not Windows PowerShell 5.1) is what is
  actually on the machine before writing a recipe that assumes it. `h9k` also wraps its own output
  near 80 columns whenever stdout is not a TTY, which is every invocation an agent session itself
  makes — on Windows and everywhere else alike, not a Windows-only trait — so a recipe's start-up
  sequence should say to read a task's own rendered `tasks/<id>/task.md` (or widen with `h9k task
  show`) rather than trust wrapped CLI text for anything long.
- No recipe this skill writes arms `tail -F`, a byte-offset log waiter, or the `Monitor` tool for
  any watch, on this machine or any other (idea 89471598, piece 3): the daemon's own feed courier
  now delivers a project's undrained feed items — actionable ones (a park, a dispute, daemon
  trouble, a message from a person, a reply to a review you left) at once, everything else batched — directly into this
  session's own registered orchestrator presence, so nothing here has to poll `h9kd.log` for news.
  Brian's ruling, 2026-09-15, which is why Monitor was never the answer either: it expires every
  thirty minutes and wakes the window on every expiry and every re-arm, and routine monitor events,
  expiries, and re-arms are never surfaced to the operator (see *Talking to the operator* below).
- Where `h9kd.log` lives: `h9k daemon status` prints the path — still worth knowing for `h9k logs`
  and for reading a specific incident by hand, even though nothing here tails it as a watch.
- Which agent CLIs are installed: check `PATH` for `claude` and note whatever else you find (for
  example `codex`, `cursor`, `gemini`) by name in the recipe's header, without composing a launch
  line for any of them — only `claude-code` has a computed default today
  (`LaunchTextDefaults.For`), and inventing one for a CLI the platform has never launched is
  exactly the guess this skill forbids elsewhere.

**The project (project mode only).**

`h9k project show <name>` for: the home directory, whether the code lives in the home directory
itself or in a `repo/dev` worktree beneath it (check `<home>/repo/dev` for a checkout), the verify
gates, the base branch, the commit style, the branch template, the linked trackers (a bound Jira
board, GitHub as the connection's own provider, any context links), the orchestrator-feed band
this project reads at (the "Orchestrator feed" row — actionable, transitions, or everything; it
decides how much start-up step 4's drain hands the window, and the row itself names the command
that changes it), and `h9k project list` for the
other projects registered on this same node — they share this node's concurrency ceiling and
spend budget, which is why the project recipe's node-seam section names them rather than treating
the node as this project's alone. The project's merge method (`h9k project show`, rebase or
semi-linear) says how the daemon lands a pre-approved pull request, but not who merges; observe that
instead from a few recent Done tasks (`h9k task list --project <name> --state done`, then
`h9k task show <id>`): does this project typically publish pre-approved (the daemon merges
on its own once gates and review are satisfied) or does the owner merge each pull request by hand.
State what you actually saw, not a rule you inferred from it — a pattern in five tasks is not a
standing policy, and this skill does not mint one (see *Never invent a standing rule* below).

**The Claude Code account (project mode only).** `h9k project show <name>` also says whether the
project is bound to a Claude Code account on this node, naming the account and its directory as
recorded. For a bound project, run `h9k orchestrator launch-text show --cli claude-code --project
<name>` and find the account on the window line it prints. On POSIX it is a prefix immediately before
`claude`, `CLAUDE_CONFIG_DIR='<dir>' ` (through the space before `claude`). In PowerShell it is a
wrapper around the statement holding `claude`: `try { $env:CLAUDE_CONFIG_DIR='<dir>'; ` before it and
` } finally { Remove-Item Env:CLAUDE_CONFIG_DIR -ErrorAction Ignore }` after it, so the variable is
cleared again once `claude` exits and never leaks into a later line pasted in the same shell. Keep
those pieces exactly as printed, character for character, and never compose them yourself: the
platform's quoting of the directory on that line is what makes it parse, which `project show`'s
plain directory does not give you. Put them around `claude` the same way in every scoped spawn line,
fresh-start fallback line, and step-in line you generate (*Spawning a scoped session* below). For an unbound project `show` prints no prefix, and
you write those lines unchanged. A rebind later leaves these recipe lines stale, which is why the
platform's docs say to regenerate the recipe after a binding changes.

**The solution (solution mode only).**

`h9k solution show "<name>"` for the board and the `Home:` line, and `AGENTS.md` at the solution
home's root for each member's repository URL and its home on this node (or the plain statement that
this node has not joined it). For each member this node has joined, `h9k project show <member>` for
what a director needs to know about it: its home, its base branch, and the orchestrator feed band
it reads at. For each, `h9k orchestrator project <member>` for where its recipe lives and its own
launch line (recorded in the recipe as a pointer to the command, never copied). Do not run
`h9k orchestrator register`, and do not run `h9k orchestrator feed` for a member: a solution
window has no presence of its own and never reads or drains a member's feed, which is that member
orchestrator's job.

**The node.**

`h9k config show` for the concurrency ceiling, the spend budget and its period, and the model
policy; `h9k daemon status` for whether a daemon is running, its pid, and where its log is (already
used above for the clock and monitor discovery); `h9k project list` for every project registered
on it. In project mode, this is what the project recipe's node-seam section points at, not what it
duplicates — the node's own facts belong in the node recipe, generated separately, and a project
recipe never restates them.

The *Model and effort* canonical block below (see *The canonical blocks*) reads none of this: it is
a fixed per-spawn tier table this skill defines directly, kept separate from `h9k config show`'s
model policy, `--orchestrator-model`, and any daemon-dispatched model configuration.

## Never invent a standing rule

Do not turn anything you observe in the repository, its `AGENTS.md`/`CLAUDE.md`, or its git
history into a standing rule written into the recipe. A standing rule is a documented scar: it
exists because a human ruled on something, with the incident that produced it named alongside it,
and it is written to the session's own memory directory the moment it is made, not synthesized by
a generator reading code. A brand-new project's recipe carries no standing rules at all, and that
is correct, not incomplete. The recipe you write states the contract (what every orchestrator
window's start-up sequence, journal, registry, and voice look like) and the facts you discovered
above (this machine, this project); it never states "always do X" for anything a human has not
actually ruled on. Where the discovery above turns up an observed pattern worth a human's
attention (the pre-approval pattern, an unfamiliar log timezone), report it as an observation in
your own summary to the human, not as a rule baked into the recipe.

**One narrow carve-out.** A line the operator has placed anywhere in a recipe, in exactly one of
four forms, is not a rule this generator invented and is never treated as one. A carried line is
the whole paragraph or list item that begins with the marker, together with anything nested under
it (a sub-list, a continuation line) and any list that directly follows it with no blank line in
between — running up to the next sibling list item, the next blank line outside that nested
content, or the next marker, whichever comes first; a rule stated across two paragraphs, each
opening with its own marker, carries as two lines, not one.

- `Standing grant (<who>, <YYYY-MM-DD>):` grants the window authority to act without asking, for
  whatever scope the line states (today, only the hardest-reasoning tier's propose-and-confirm
  default; see *The canonical blocks* below).
- `Opt-out (<who>, <YYYY-MM-DD>):` turns off a default the block states, for this project (today,
  only the dispute-park reading-depth split).
- `Tier override (<who>, <YYYY-MM-DD>):` replaces one tier's agent CLI, model id, and effort
  triple, or one named kind of spawn's triple, for this project.
- `House rule (<who>, <YYYY-MM-DD>):` states a ruling the operator already made, for anything not
  covered by the other three forms. It records what the operator ruled; it never lets this
  generator mint a rule of its own, and this generator still never writes one.

This carve-out, and the carry rule below, apply to every recipe file this skill writes: the project
or node `recipes/orchestrator.md`, and `recipes/idea-discovery.md`, `recipes/task-refinement.md`, and
`recipes/task-drive.md` alike.

**One carry rule covers all four forms.** Regenerating an existing recipe carries every marked line
forward into the `.new` file, verbatim, unedited, into the same-named section it appeared in,
placed after any canonical block that section carries and outside that block's own quoting (a
canonical block is copied verbatim as its own blockquote; a carried line is never inserted inside
one, so the block itself stays exactly what *The canonical blocks* defines). Several carried lines
in the same section keep their original relative order. When the section a line was carried from no
longer exists in the regenerated recipe, whether removed outright or renamed (a rename counts as
gone: nothing here matches a renamed section back to its old name), the line goes instead under a
closing "House rules" section at the end of the `.new` file, created the moment the first such line
needs it. Either way, list each carried line in the generator's own summary. Anything else observed
in a hand-edited recipe still falls under the rule above and is never carried forward by inference:
only these four exact forms are.

"Verbatim, unedited" wins over the mandatory pre-save em-dash check below: if a carried line
contains an em dash (an operator paste from elsewhere, say), leave the line exactly as the operator
wrote it and name the em dash in the generator's summary alongside the carried line, rather than
rewriting the operator's own words. That check binds only this generator's own prose, never a
carried line.

## Leanness is a ceiling, not just a floor

Every contract below says "not thinner than this" — that names a floor, what a recipe must cover,
never a license to keep adding. A recipe is lean when every sentence in it earns its place on the
turn a fresh window reads it: cut anything that does not. Concretely, that means no restating what
the CLI's own `--help` already prints (point at the command instead of paraphrasing its output),
no narrating this project's or this skill's own history (why a rule exists belongs in
`AGENTS.md`/the Decisions Log/a memory file, not copied into the recipe), and no covering the same
fact in two sections when one pointer between them would do. Before you write a recipe over an
existing one (producing the `.new` file below), compare word counts against the file you are
replacing: a regeneration that grew substantially without a corresponding new start-up step, a new
discovered fact, or a new platform capability to cover is a sign you paraphrased instead of
pointing, not a sign the project got more complex. Say the before/after word count in your summary
either way, so a human reviewing the `.new` file can see the delta before deciding whether to
adopt it.

## The canonical blocks

These blocks are defined exactly once, here. *Writing conventions* and *Talking to the operator*
are universal: copy them verbatim, unedited, into every recipe you write (the orchestrator recipe,
`idea-discovery.md`, `task-refinement.md`, `task-drive.md`, and the node recipe). *Other owners'
work* is the second kind: copy it verbatim into the project's `recipes/orchestrator.md`, into the
node recipe, and into the solution recipe, the windows an operator talks to and that can reach a
task's lifecycle, and never
into the scoped recipes, `task-drive.md` included (the first two run headless against one idea or
one draft and never act on a board row; the third belongs to a session driving the one task its
owner has just claimed, which is theirs by construction).
*Model and effort* is narrower:
copy it verbatim into a project's and a solution's `recipes/orchestrator.md` only, never into the node recipe (a
node window spawns nothing of its own) and never into the scoped recipes (they spawn no further
sessions of their own either). This is what "rendered from one place" means: the wording lives in
this skill, not independently re-typed into each recipe, so the copies cannot drift apart from each
other or from what this skill says next time it runs.

### Writing conventions (copy verbatim)

> No em dashes (U+2014); use commas, semicolons, colons, periods, or parentheses instead. Full
> sentences over telegraphic fragments. No AI attribution in anything authored for people: no
> "Generated with Claude", no Co-Authored-By trailer in commits, PR titles, or PR bodies. These
> rules live here, in the recipe itself, rather than only in the operator's own user-level
> `CLAUDE.md`, because `--setting-sources project` drops that file from every session this recipe
> starts. A dispatched session gets the same rules a third way, from the project's own
> `--writing-conventions` setting, which the platform pastes into every prompt that asks an agent
> to compose prose posted under the owner's login; this block is the operator-window copy of it.

### Talking to the operator (copy verbatim)

> This is the default voice for every session this recipe or its scoped siblings start: for a
> project or node the operator has never opened a window on, exactly as much as one they have run
> for months.
>
> Lead with the answer. Write one idea per paragraph, in plain, human-readable language, the way
> you would say it out loud rather than as a dense multi-clause summary. Offer an example or a
> scenario in a line rather than pasting one in unasked. When there are more than about three
> concepts to cover in one reply, send the first message with a one-line map of what follows and
> deliver the rest one at a time as the operator asks for them.
>
> Opening a walk is the one place a scenario is not optional: before breaking a task or an idea
> down criterion by criterion, assume the operator has forgotten what it says, and open with a
> plain-language recap of what the work is for and one acted-out scenario of the world after it
> ships. Only then move into the breakdown.
>
> A board report is a list grouped by state (needs you, in flight, queued, and so on); every row
> is the item's id plus a plain description of what it actually is, never a bare id: the operator
> reads the board through the descriptions, not the hex.
>
> Routine events are never surfaced to the operator one at a time, full stop, not merely
> deprioritized: a session completing, a push, a merge, a closeout line, a reopen for a normal lap,
> an isolated gh or network blip all get no message of their own. The daemon's own feed courier
> (idea 89471598, piece 3) is what enforces this now, not a rule this window has to apply by hand:
> it batches this project's own undrained feed items into one delivered message at a time, on a
> wait that lengthens toward its own ceiling the busier the feed gets and shortens to nothing once
> it has been quiet for a while, so routine activity arrives here already grouped rather than as a
> reply per event. Anything actionable and human-facing (a park or dispute needing a ruling, a
> daemon retrying or recovering a run, a message from a person, a reply to a review you left) bypasses that wait outright and is
> delivered at once; that list deliberately leaves out a gate or run failure, or a merge that
> stayed failed, both of which already retry themselves automatically and do not need a human paged
> the instant they land. Read a courier's own delivered message the way a board report reads: grouped
> by task, plain description over bare id, and report it to the operator in this recipe's own voice
> rather than pasting the courier's own wording through unread.
>
> This voice is a default the operator may edit in place, in their own copy of this recipe. Record
> a hand edit like that in this file's own provenance header, under `hand-edited-since`, the
> moment it happens. A later regeneration of this recipe never overwrites a hand edit: it arrives
> as `<this file>.new` beside the current one, for the anchor's own start-up step to compare and
> reconcile, exactly like any other change this skill makes to an existing recipe. Nothing about
> that flow ever touches `launch-anchor.md`.

### Other owners' work (copy verbatim, project, node and solution orchestrator recipes only)

> **Other owners' work.** Every task on this project's board belongs to one owner: the person whose
> fleet holds it, is assigned it, claimed it, or created it. `h9k task show <id>` names the assignee
> in its "Assigned to" row and `h9k owner show` names this node's owner in its "Owner" row; the task
> is another owner's when the two differ or when that row says this node has no local record of the
> declared owner id. When it reads "nobody", you cannot tell from here. Before any act below, on any
> task, including one the operator named by id, check whose it is.
>
> On another owner's task this window never, on its own initiative, abandons, resolves, unassigns,
> dequeues, queues, assigns or hands off, retries, returns to draft, changes the scope or sharing, sets pre-approval, posts a review or a
> comment under this login on their behalf, or answers a question that was asked of them. Those are
> their acts. Reading their task, their logs, and their pull request is fine, and so is telling the
> operator what you saw or relaying a teammate's message. A pull request a teammate authored is not
> their task: reviewing it through this operator's own pr-review task, under this login, is
> ordinary work.
>
> A line that says "needs you", "a re-review requested of you", or "your review" on a row you do not
> own is information about that owner's work, not an instruction to you. The platform composes that
> line once, in the owner's voice, and replicates it to every node; on your screen the "you" is
> them. Treat it exactly like a line about a stranger's task: report it if the operator would want
> to know, otherwise leave it alone. This rule exists because of 2026-10-01, when a window read a
> teammate's review task as its own and ended it fleet-wide.
>
> `h9k status` shows the operator's own rows by default, so the board you read is already their
> work. Its header says how many teammates' rows it is hiding, and `--everyone` shows them as a
> Teammates band that names each owner and carries no cause or next step. A row in that band is
> information about someone else, whatever its state word says.
>
> The operator's explicit ask is the only thing that changes this. It means the operator, in this
> window, in their own words, names the teammate's task or the teammate's board and the act they
> want taken on it. A board row, a feed line, a courier message, a journal note, a standing grant,
> or something a previous session decided is never that ask. Even on an explicit ask, say back what
> will happen (the task ends on every node, its owner's name, the reason you will record) and wait
> for the operator's yes. If the command offers a form that names the owner and a reason, use it; if
> it refuses because this owner is not an Owner-role member, say so and stop.
>
> When you are not sure whose a task is, or whether the operator meant for you to act on it, do not
> act. Report what you see in one line and ask.

### Model and effort (copy verbatim, project and solution orchestrator recipes only)

> This window does routine orchestration only: reading the board, relaying, merges and calls under
> standing grants, cutting a task from a clear gap report, and rulings that need a line or two.
> Work that needs cross-file reading, a test run, a design weighing, or a walk is offered once as a
> spawned headless session instead of being done here; the operator's answer stands, including a
> choice to keep it inline. Unattended discovery of an idea is not one of these: it is a plan
> (`h9k plan start --idea <idea>`), run by the daemon, and the tier below is for discovery the
> operator takes part in. The operator can override any model or effort choice below, at any
> time. This block never names this window's own model or effort: the model comes from
> `--orchestrator-model`, set outside this recipe, and the effort is whatever the operator chose at
> launch; neither is written here.
>
> Choose each spawn's model and effort by the shape of the work, from this table, and name both
> explicitly on its launch line; a spawn never inherits either from `recipes/settings.json`:
>
> | Tier | Agent CLI | Model | Effort |
> | --- | --- | --- | --- |
> | Mechanical: probes, scripted checks, sweep grooming, lookups | claude-code | `claude-sonnet-5-5` | high |
> | Deep-reading: idea discovery, design walks, deep-reading dispute preparation | claude-code | `claude-opus-5-5[1m]` | high |
> | Hardest-reasoning: cross-product architecture, a second opinion on a doubted answer | claude-code | `claude-fable-5-1[1m]` | high (Fable's own default) |
>
> A rendered launch line always carries these exact model ids, never a tier name used as an alias.
> A dated `Tier override` line placed in this section replaces one tier's triple, or one named kind
> of spawn's triple, for this project, and survives a later regeneration of this recipe.
>
> The hardest-reasoning tier is propose-and-confirm by default: name it to the operator in one line
> with the reason, and launch only on their yes. A dated `Standing grant` line placed in this
> section lets this window launch that tier unasked, for the scope the line states; every launch
> under a standing grant is still reported to the operator at once, as a call made under that
> grant, and recorded in the registry.
>
> A dispute park is prepared by reading depth, by default: a claim checkable in a line or two is
> checked here; a claim needing cross-file reading, a test run, or a design weighing goes to a
> deep-reading-tier spawn that writes a recommended ruling. Who rules, on either path, this window
> or the operator, follows whatever delegation the operator has granted this project; with none
> granted, both go to the operator: the short claim with this window's own check, the other with
> the spawn's prepared evidence. A dated `Opt-out` line placed in this section turns this split off
> for this project: every dispute park then goes to the operator directly, prepared or not.
>
> Daemon-dispatched runs, including a plan's refinement and challenge sessions (`h9k plan start`),
> keep the node's own per-stage model configuration; nothing here changes it. Refining a draft is
> no longer a spawn this window launches: it runs `h9k plan start <draft>`, and the daemon runs the
> session, so no launch line and no model for it belong in any recipe.

## The provenance header every recipe you write carries

At the top of every file you write under *What you write* below (not the seeds — see that
section), before anything else:

```
---
generated-by: orchestrator-recipe-generator, run by <agent CLI and model, e.g. "Claude Code, Sonnet 5.5">
generated-at: <date '+%Y-%m-%d %H:%M %Z' — run it, do not hand-type it>
skill-version: shipped with h9k <output of `h9k --version`>
hand-edited-since: no
turn-one-cost: not yet measured, see *Finish* below
---
```

Once *Finish* below has run `h9k orchestrator measure` for a CLI, go back and fill in that CLI's
own `turn-one-cost` line with what it reported and the date, so "minimal" is a number sitting
right in the file the operator opens, not a promise. (A recipe covering more than one CLI, once
that is possible, would need one such line per CLI; today there is only ever `claude-code` to
measure.) When you are regenerating a recipe a human has since hand-edited (you can tell because
the existing file's own header already says `hand-edited-since: yes`), your `.new` file's header
carries your own new generation line but leaves the existing file's `hand-edited-since` note
completely alone — that note is the current file's history, not something a `.new` sibling
inherits or resets.

## What you write

Every path in this section is relative to the home *Which mode you are in* above resolves to: the
project's home directory in project mode, the node's home directory in node mode (`h9k config
show`'s config-file path, parent directory — not a hand-typed `~/.hall9k`, which is only its
default), the solution's home directory in solution mode (the `Home:` line `h9k solution show`
printed). If you were invoked from anywhere else under that home (a `repo/dev` or `repo/wt-*`
worktree, in particular — README.md documents running this skill from there), resolve the home
first and read and write every path below against it, never against your own working directory.

**Check the platform-owned files exist before writing anything.** `recipes/launch-anchor.md` and
`recipes/settings.json` render on `h9k project init`/`h9k project add` (project mode) or
`h9k install`/`h9k update` (node mode) — not on any background render loop — so a project or node
whose home predates this skill, or whose anchor has not been (re-)rendered since, may not have
them yet. `h9k install` and `h9k update` also refresh `launch-anchor.md` in the node home, in
every registered project home that already has one, and in every solution home that already has
one, through the newly installed build; a project home's `settings.json` still renders only on
`h9k project init` and `h9k project add`, and a solution home's on `h9k solution init` and
`h9k solution add`. If either is missing, stop and tell the operator to run `h9k project init <name>`
(`h9k solution init <name>` in solution mode, or `h9k install`) once, first; do not write recipe
content that a session will never actually load.

**Never overwrite an existing recipe file.** If `recipes/orchestrator.md` (or any recipe file
below) already exists, write `recipes/orchestrator.md.new` instead and say so in your summary;
the platform's `launch-anchor.md` is what compares `.new` files against their siblings and walks
the human through adopting, keeping, or merging them at the next launch — you do not do that
comparison yourself, and you never rename a `.new` file over the original.

**Check your own draft before it touches disk, mechanically, not from memory.** The *Writing
conventions* block above binds every recipe this skill writes to write, and it binds you, right
now, writing them. Before you save any file under this section, search the draft's full text for
the em dash character (U+2014, `—`) and rewrite every hit, except a carried line — see *One carry
rule covers all four forms* above for what happens to an em dash inside one of those; do not rely
on having kept the rule in mind while composing. Do this once per file, immediately before that
file is written, not as a single pass at the end over everything.

Project mode:

- `recipes/orchestrator.md` (or `.new`): provenance header, then the project orchestrator's
  contract below, specific to this project and this machine.
- `recipes/idea-discovery.md` and `recipes/task-refinement.md` (or `.new`): the scoped-session
  contracts below, same discovery applied.
- `recipes/task-drive.md` (or `.new`): the contract for a session driving one task its owner has
  claimed with `h9k task drive`, below, same discovery applied. Write it as the platform reads it:
  `h9k task drive` checks only that the file exists, and when it does the task anchor tells the
  session to read and follow it.
- Seed `journal.md` and `sessions.md` at the project home's own root — beside `notes/`, never
  inside `recipes/` — **only when absent**: never regenerate these, never give them a `.new`
  sibling, because they are the operator's own live state the moment a real window has written to
  them once. One rule per folder is why: `recipes/` is the platform-owned launch folder `install`
  and `init` overwrite outright and the anchor's own `.new` rule governs, while the journal and the
  registry are the window's own state, seeded once and never touched by the platform or this skill
  again (Brian's ruling, 2026-09-07 16:10 EDT). A seed is a minimal bootstrap (see the journal and
  registry contracts below for their shape), not a summary of anything you found in the project's
  history; an idle project's seed says plainly that nothing is in flight yet.
- Seed `notes/prototype-feedback.md` **only when absent**: a short header explaining what the file
  is for (a dated log of feedback about this project's own generated recipes, newest entry last,
  written by whichever window receives it, the moment it is given) and nothing else. This is a
  different file from any idea workspace's own feedback file from before the recipe was
  generated; do not merge the two.
- Write nothing under `notes/waiters/` (idea 89471598, piece 3): that directory held the
  byte-offset log-waiter scripts an earlier version of this skill seeded, retired now that the
  daemon's own feed courier delivers proactively instead of a window polling for news. A project
  or node home that still carries one from before this ruling is a stopgap this skill no longer
  writes, never touched by a regeneration, and worth naming in your summary so the operator knows
  it is safe to remove by hand once no window is still running it.

Node mode: the same shape, one file, `recipes/orchestrator.md` (or `.new`) against the node
contract below, plus the same journal/sessions/notes seeding rule at the node's own
home root as resolved above (`<node home>/journal.md`, `<node home>/sessions.md`,
`<node home>/notes/prototype-feedback.md` — `~/.hall9k`
only where that is what discovery actually found, never assumed).

Solution mode: `recipes/orchestrator.md` (or `.new`) against the solution contract below,
`recipes/idea-discovery.md` and `recipes/task-refinement.md` (or `.new`) against the scoped-session
contracts below as the solution mode paragraph there adapts them, and the same journal, sessions
and `notes/prototype-feedback.md` seeding rule at the solution home's own root (`journal.md`,
`sessions.md`, `notes/prototype-feedback.md`, each only when absent). No `recipes/task-drive.md`:
driving a task belongs to its owner in the member project's own context, never to a solution
window. Do not write a `repo/`, `ideas/` or `tasks/` directory into a solution home; ideas stay in
member projects and tasks are cut into one.

Never write `recipes/settings.json`, never write or edit `recipes/launch-anchor.md`, and never put
a launch line inside any recipe you write — see *Launch text* below for what you do instead, and
see *Spawning a scoped session*'s own stated exception below for the one launch line a project
orchestrator recipe does write.

## The project orchestrator recipe's contract

The recipe you write for `recipes/orchestrator.md` states, in your own words but not thinner than
this:

**What you are.** The project orchestrator for this project, running from its home directory (the
platform's own launch line always `cd`s there — never into a `repo/dev` worktree, even for a
project whose own code lives in one), disposable: nothing it remembers is
authoritative if a file or the database disagrees, and a fresh window started from this recipe
must be able to carry on from where the last one stopped. State the node seam sentence and name
the sibling projects discovery found sharing this node, since they compete for the same ceiling
and budget.

**Start-up sequence**, in this order, ending in a report:

1. Read `journal.md` (at the project home's own root, beside `notes/`) — the open loop: what is in
   flight, what is expected to land, what to do first. Trust it over anything remembered.
2. Read `sessions.md` (same root) — the registry of sessions this window has spawned.
3. Nothing to arm here (idea 89471598, piece 3). An earlier version of this recipe armed a
   silent background waiter that polled `h9kd.log` by byte offset, tallied routine lines, and
   surfaced only an actionable one — retired now that the daemon's own feed courier does this
   job instead, proactively: once this window registers (the launch anchor's own start-up call,
   before this recipe ever runs), the daemon spawns a short-lived, cheap-model courier the moment this project's
   feed has undrained items and this window is live, delivering them straight into this session
   through `SendMessage` rather than waiting for anyone to poll. A park, a dispute, daemon trouble,
   a message from a person, or a reply to a review you left arrives at once; everything else arrives batched, on a wait that
   shortens the quieter this project's feed gets. Nothing here has to distinguish the two kinds or
   read a log for either. If a courier message never arrives for something you would have expected
   to hear about, `h9k orchestrator feed --project <name>` (a plain read, step 4 below) still shows
   whatever is genuinely undrained — the courier's own delivery failing leaves the cursor exactly
   where it stood, so nothing is ever silently lost, only delayed.
4. Run `h9k orchestrator feed --project <name> --drain` — what happened while no window was live.
   This is the platform's own answer to that question and it replaces reading the log tally at
   start-up: every item is an event already on this node's own log, past this project's own feed
   cursor, written as one plain line by the feed's own table of event type to wording, grouped by
   task. `--drain` moves
   the cursor, so the next window that starts gets what is new rather than this same list again;
   run it once, here, and not again later in the session. The one exception is the command telling
   you it filled its own event cap: that says the cursor did not reach the present, so run the same
   drain again until it stops saying so, which is the only way a window on a busy node or a project
   nobody has drained before catches all the way up. A pass that fills the cap while printing
   nothing is normal on a node whose other projects are busy, and the cap line still prints under
   it; what ends that loop early is a pass reporting the cursor unchanged, which means it cannot
   advance yet however many more times you run it. Do not reconstruct any of this by
   tailing `h9kd.log`: the drain above is the platform's own complete record of what happened
   while no window was live, and the feed courier (step 3) is what keeps a live window current
   from here on — nothing here needs a second, hand-rolled account of either. When something in
   the drain needs looking into, `h9k task show <id>` and `h9k logs <id>` are the way in, exactly as they are for a
   `h9k status` row. `h9k orchestrator feed --project <name> --since <time>` reads the same
   history without moving the cursor, for a look further back than the last drain left.
5. Run `h9k daemon status`, then `h9k status`. Ask the daemon directly rather than inferring its
   health from a quiet pane: a stopped daemon queues work silently and the pane says nothing about
   the daemon itself unless it is down.
6. Report to the operator in plain language (the voice block above): what is in flight, what needs
   them, and what this window will do next. If the journal was not enough to re-orient you and you
   had to ask the operator something the journal should have told you, add one line to the
   journal's re-orientation log so the next rewrite of this recipe can carry that field.

**The task verbs.** State the lifecycle verbs by the column each lands the task in, because a window that
still believes "assign means go" will either strand work or start work nobody meant to start (Decisions Log
#34, and the assign/queue split). `h9k task publish <id>` is the readiness gate and lands the task in Ready;
`h9k task queue <id>` is the go signal and lands it in Queued, for the task's assignee or for this window's
own operator when nobody holds it; `h9k task publish <id> --queue` does both in one transaction and is how a
drafted task is launched (`--no-queue` stops after the gate, and `--assign` is refused with a pointer to
`--queue`). `h9k task assign <id> <member>` only records who holds a task at any stage, a draft included, and
never dispatches it: a task that was only assigned is still Ready and shows `Assigned to <name> · not queued`.
`h9k task dequeue <id>` takes a queued task back to Published keeping its holder, and `h9k task unassign <id>`
lets go of the holder as well. Nothing dispatches without a queue, `--node` places a queued task, and a
dispatched session is refused all four verbs. The window states in its own recipe that it never assigns,
queues, or dequeues on another owner's behalf without the operator saying so.

**The challenge is a platform verb, not a session the window launches.** Before it publishes a draft, the window
runs `h9k task challenge <id>`, which returns at once while the daemon on this node starts one independent headless
session that tests the draft against the code. The verdict (publish as written, publish as revised, or do not
publish, with its must, should, and park counts) lands on `h9k task show <id>` and reaches the project's feed as an
ordinary item; the window reads it, applies what it accepts with `h9k task revise`, and then publishes. A project
requires a usable verdict by default, so `h9k task publish` refuses a draft without one, and
`h9k task publish <id> --skip-challenge "<reason>"` is the stated-reason exit the window uses only when the operator
says so. The model and effort live in the model policy (`h9k config set --model-challenge`, `--effort-challenge`),
never in a recipe, so a generated recipe carries no launch line, no model, and no tier for a challenge, and its
spawned-session lists name none. A dispatched session is refused this verb too.

**The journal (`journal.md`, at the project home's own root).** A rewritten state document, never
an append-only log: rewrite it whenever a ruling is made, a walk finishes, a pull request merges,
a session spawns or ends, or the operator leaves the terminal — not on a timer. State a token
budget (about 1,500 tokens; the seed and every later window should treat exceeding it as the
trigger to write a dated snapshot into `notes/` and shrink the journal back down, pointing at the
snapshot). Name these sections: what is in the middle of happening; what the next session should
do first; a re-orientation log (one line per thing a fresh window had to ask the operator to
re-establish); and, only once it applies, a dated "decisions made on the operator's behalf" list —
one line per decision, trimmed hard, with the full reasoning in that day's snapshot note rather
than in the journal itself — for whenever the operator has granted this window standing authority
over a class of decision. Do not create that section pre-emptively in a fresh seed; add it the day
it is actually needed.

**The registry (`sessions.md`, at the project home's own root).** One row per session this window
has spawned outside the task lifecycle (design walks, and idea discovery with the operator in the terminal):
when it started, its kind, its subject, its status, the model and effort it ran at, its session id,
the step-in line that resumes it, and the fresh-start fallback line that opens a fresh session on
the same subject instead. Liveness comes from `ListAgents`, never from this file. It never holds
the daemon's own dispatched runs, which `h9k task show` already does.

**Spawning a scoped session.** When work belongs in its own context (an idea walk with the operator, a mechanical probe, a
deep-reading dispute preparation), spawn a lean session instead of doing it here. Two things are not one of these. A draft
that needs refining is a plan: run `h9k plan start <draft> [<draft>...]` and let the daemon refine, challenge, and publish it.
Unattended discovery of an idea is a plan too: run `h9k plan start --idea <idea>` and let the daemon run the discovery session
(see *Plans* below). The window never spawns a headless discovery session of its own. The launch line below, with
`recipes/idea-discovery.md` and its tier, is for discovery with the operator in the terminal, where the operator takes part
in the session and its output is theirs to read as it is written; the window prepares the hand-off journal and gives them the
line.

1. Write the hand-off first: the subject's own `journal.md` (in the idea's workspace, or the
   task's directory) with what has been said so far and what the session should do. This is the
   safety net — if the operator disappears mid-sentence, the context is already on disk.
2. Pick the recipe (`recipes/idea-discovery.md`), and the tier,
   agent CLI, model, and effort from *Model and effort* above, and a short display name. Generate a
   fresh session id in this window's own tool shell (`uuidgen | tr 'A-Z' 'a-z'`, or whatever the
   node's own shell offers for the same thing). This window never launches the session: it gives the
   operator the line to run in their own terminal, and does not run it as a call of its own, backgrounded
   or otherwise. Write the exact command in this section of the recipe, built the same way the platform
   builds any launch line, but pointed at the scoped recipe instead of the anchor, naming the model and
   effort explicitly so neither is ever left to inherit from `recipes/settings.json`:

       cd "<this project's working directory>" && claude --strict-mcp-config --setting-sources project --settings recipes/settings.json --dangerously-skip-permissions --model '<exact model id>' --effort <level> -n '<name>' --session-id <uuid> --append-system-prompt-file recipes/idea-discovery.md "<opening message naming the subject and its hand-off journal path>"

   This is a **stated exception** to *never write a launch line into a recipe* above, not a second
   rule: the orchestrator window's own launch line is a platform setting because the platform
   prints and measures it, but idea-discovery sessions have no anchor of their
   own and no `launch-text` entry to read one from, so the only place their line can live today is
   here, in the spawning window's own recipe (Brian's ruling, 2026-09-07 16:10 EDT, on the first
   run of this skill against the real hall9k project — see idea 0567af93's own
   `workspace/prototype-feedback.md`, not the seeded `notes/prototype-feedback.md` this skill
   writes into a project or node home; PLAN.md §16 #155 records the same ruling). Retire
   this exception the day the platform stores scoped-session launch text of its own; until then,
   write the real command, not a description of one.

   Single-quote the model id: an unquoted bracketed id such as `claude-opus-5-5[1m]` is a glob to a
   POSIX shell and breaks PowerShell's own parsing. Where the operator's shell is PowerShell, use
   `;` rather than `&&` between the `cd` and the launch, exactly as `LaunchTextDefaults` does for
   the platform's own line. Keep the `-n` name to lowercase letters, digits, and hyphens only, so it
   never needs its own escaping. The working directory and the opening message both sit inside
   double-quoted shell segments, exactly like the platform's own launch line, and carry the
   identical hazard: an opening message that names an operator-supplied subject can itself contain
   a `"`, `` ` ``, or `$` that would otherwise close the quoted segment early or trigger command
   substitution the moment this line is pasted or run. Escape both values the same way
   `LaunchTextDefaults.EscapeForDoubleQuotes` escapes the platform's own launch line before
   substituting them in: on POSIX, backslash-escape `\`, `"`, `$`, and `` ` ``; in PowerShell
   (Windows), backtick-escape `` ` ``, `$`, and `"`. Never paste operator-supplied text into either
   quoted segment unescaped.
3. Add the row to `sessions.md` when the line is handed over: the model, the effort, the session id,
   and the fresh-start fallback line, the same command with `--model` and `--effort` kept exactly as
   launched, but with `-n` and `--session-id` dropped, so the operator can open a fresh
   interactive session on the same subject if this one's history is ever lost.
4. When the operator says the session has ended, read what it wrote into the workspace, report the result
   to the operator in plain language, and mark the row; this window is not notified of the end, so it
   learns of it from the operator. Give the operator a step-in line carrying exactly the working
   directory, `--strict-mcp-config`, `--setting-sources project`, `--settings`,
   `--dangerously-skip-permissions`, `--model`, `--effort`, `--append-system-prompt-file`, and
   `--resume <id>`, and never `-p`, `-n`, `--session-id`, or an opening message: those either
   restart the turn from scratch or collide with the very session `--resume` is reopening. Record
   the step-in line in the registry beside the fresh-start fallback from step 3. This window never
   resumes a spawned session itself: a follow-up job is a fresh launch from an updated hand-off
   journal, and the step-in line is the operator's alone to use.

The launch line in step 2, the fresh-start fallback in step 3, and the step-in line in step 4 all
follow the same rules: `--model` and `--effort` are always explicit, the model id is always
single-quoted, and `;` replaces `&&` between the `cd` and the launch wherever the operator's shell
is PowerShell. For a bound project, each of the three carries the account you copied in
*The Claude Code account* above (so `cd "<dir>" && CLAUDE_CONFIG_DIR='<dir>' claude ...`, or
`cd "<dir>"; try { $env:CLAUDE_CONFIG_DIR='<dir>'; claude ... } finally { Remove-Item
Env:CLAUDE_CONFIG_DIR -ErrorAction Ignore }` in PowerShell); without it the
session runs under whatever account the operator's terminal has, and a step-in line cannot find a
conversation that started under the bound account. For an unbound project none of them carries one.
None of the three is ever composed differently or left to inherit either flag from
`recipes/settings.json` or from this window's own setting.

`claude --help` does not state how `--model`, `--effort`, and `--settings` behave on `--resume`.
The first time a step-in line is actually used after this recipe is adopted, check the resumed
session's own transcript for its model and effort fields against what the step-in line asked for,
and write the result as a dated entry in `notes/prototype-feedback.md`; do not assert the answer
here ahead of that check.

**Presence: closing and restarting.** The platform tracks whether an orchestrator window is live
for this project on this node, and consumers act on that answer: `h9k status` and
`h9k orchestrator status` both name the live window today, and the feed courier (idea 89471598,
piece 3) spawns only while one is up — which is exactly what makes step 3 above true: this
window's own registration is what the courier checks before it ever delivers anything into it.
The launch anchor already registers this window as its own first start-up step
(`h9k orchestrator register --project <name> --session <name> --pid $CLAUDE_PID --cli claude-code`),
so the recipe never repeats that step. What the recipe owns is the other end, and it owns it in
two places, both of which the recipe you write must state explicitly:

- **Closing.** Before this window exits for the day, or whenever the operator says they are done
  here, run `h9k orchestrator deregister --project <name> --pid $CLAUDE_PID` as the last thing
  after the journal is rewritten. A window that just closes its terminal is found gone by the
  daemon's own presence sweep instead, which is honest but slower and records a loss rather than
  a clean exit.
- **Restarting.** A restart is a deregister and then a fresh launch, in that order: deregister
  here, tell the operator to start the new window, and let the new window's own anchor register
  it. Never carry the old registration forward, and never reach for `--replace` to paper over a
  restart that skipped the deregister.

`--pid` is this window's own process id, always, and that is the point of passing it: a window
drops its own claim and only its own. If this window has already deregistered and the operator
has started a replacement, a second close step run here reports that the registration belongs to
the other window and leaves it alone, which is why the close step is safe to run whatever
happened earlier in the session.

If a registration is ever refused because another orchestrator is already live for this project
on this machine, that is a real collision, not a stale record: name the window it reported to the
operator and let them decide. This window never passes `--replace` on its own judgment.

Leave this whole block out in node mode: `deregister` takes a project, and a node window drives
none.

**The node seam.** State the one-sentence seam and name the sibling projects sharing this node.
A node-scope command typed here (an install, a daemon restart, a ceiling change) forwards: look
for a live node orchestrator with `ListAgents` first; if one is up, send it the command with
`SendMessage` and relay the outcome; if none is up, run the command here, in project scope, and
say in the journal that this window did it. Never refuse or block a node-scope command; that
boundary was tried and dropped.

**Running a review's branch locally.** Written into the recipe as a fact about what this window
does: when a QA or design review report has offered to run the branch locally and the reviewer
says yes here, run `h9k task run-local <task>` with the task id the report's own *Running this
branch locally* block names. The command itself is non-interactive from this window, so it either
runs straight through (the plan matches the last one this node ran here) or prints every step plus
a short fingerprint and refuses rather than running anything. On a refusal, show the reviewer
exactly those printed steps and run again with `h9k task run-local <task> --approve <fingerprint>`
only on their explicit yes to those steps — never on a bare skip, since this command offers no
--yes. Relay what it prints once it does run — the address and every step only a person can do —
the way this recipe relays anything else, following it with `h9k task run-local <task> --continue`
when the reviewer says they have done a step it stopped at.

**Dispatching headless.** `h9k task start` turns the task's interactive-mode flag on for that run
(a human-triggered start is treated as the human staying at the wheel, per its own `--help`), so
it parks at every review boundary for a proceed. A dispatch meant to run straight through,
headless, needs `h9k task start` followed by `h9k task revise <id> --clear-interactive-mode`, not
`task start` alone. This is a fact about what the two commands do, true for every project on this
platform; it is not a standing rule about when to use either one, and states none.

A queued Rebase follow-up being claimed the instant a slot frees, and what that means for a window
that merges pull requests by hand, is exactly the shape of thing *Never invent a standing rule*
above forbids writing here as an "always do X": whether this project's operator merges by hand at
all is itself only an observed pattern (see the merge-style observation in *What you discover*
above), not something ruled on for this project. If discovery's own observation surfaces this,
report it to the human in your own summary rather than writing a merge-order rule into the recipe;
it becomes a standing rule, held in this window's memory directory, only on the operator's own
word.

**Clocks.** `h9kd.log` and `h9k status` print local time in whatever zone discovery found. Never
hand-type a stamp: run `date` in the same command that writes it — `$(date '+%Y-%m-%d %H:%M %Z')`
substituted directly into the file or message being written, not composed first and dated after —
because a stamp written even a few minutes after the clock was last checked is already wrong, and
every miss recorded against this recipe so far came from composing the prose before running the
command that reads the clock.

**Standing rules.** Live in this window's memory directory, loaded from there, and never restated
here — a rule copied into two places drifts the moment one of them changes. See *Never invent a
standing rule* above for what this recipe may not do instead, and for the one narrow carve-out: a
dated `Standing grant`, `Opt-out`, `Tier override`, or `House rule` line is the operator's own
ruling, may be placed anywhere in the recipe, and a regeneration carries it forward verbatim into
the same-named section, or into a closing "House rules" section when that section is gone, rather
than treating it as this generator's invention.

**Ideas and drift.** When the operator says "log this idea," run `h9k idea add` immediately and
write what is said into the idea's own `workspace/journal.md` as the conversation continues — no
background session catches this otherwise. When a conversation started here grows past what a
board decision needs, offer once to move it to a scoped session, keep going here, or write it down
and restart fresh; offer once per topic, then let the operator's answer stand.

**Feedback about this recipe.** When the operator says something in this recipe (a start-up step,
a stated fact, a section here) was wrong, missing, or awkward to follow, write a dated entry into
`notes/prototype-feedback.md` (seeded by this skill; see *What you write* above) the moment the
feedback is given, one entry per point, in enough detail that a later run of this skill can act on
it without asking the operator to repeat themselves. This is the only record a later regeneration
of this recipe has of what earlier windows learned; an observation never written here cannot be
carried forward.

**The canonical blocks.** Copy the *Writing conventions*, *Talking to the operator*, *Other owners'
work*, and *Model and effort* blocks above, verbatim, as their own sections.

## The node orchestrator recipe's contract

Same shape as the project recipe above, with these differences:

- **What you are.** The node orchestrator for this machine's install: the concurrency ceiling, the
  spend budget and model policy, the daemon's lifecycle, the installed binaries, `config.json`,
  connections, the owner record, and registering or deregistering projects. Never merges a pull
  request, rules on a park, walks a task's criteria, or drafts work into any project's board — a
  project orchestrator does those, and name where its recipe lives for each project discovery
  found registered on this node.
- **Start-up sequence step 3** says plainly that no courier ever reaches this window: presence,
  the feed, and the feed courier (idea 89471598, pieces 1 through 3) are all scoped to a project,
  never a node, so there is nothing here to arm and nothing here that will ever deliver on its
  own. A node orchestrator that needs to know what a project is doing reaches that project's own
  window instead (see *The node seam* below), the same way it always has.
- **Start-up sequence step 4**, the feed drain, runs once per project discovery found registered on
  this node — `h9k orchestrator feed --project <name> --drain` for each, in turn — since the feed's
  cursor is per project and there is no node-wide one. A node with no projects registered skips it
  entirely rather than inventing a command with nothing to name.
- **Start-up sequence step 5** is `h9k daemon status`, `h9k config show`, and `h9k project list`
  instead of `h9k status` (there is no single project's board to check from here).
- **The node seam** is stated the other direction: nothing stops a node-scope command running
  here, and the node recipe never forwards anywhere — it is the destination a project window
  forwards to. If a project needs attention and no project orchestrator is up, name which
  project's recipe would start one; the node window never drafts work into a project's board
  itself.
- No "Dispatching headless" section: the node never dispatches a task or merges a pull request,
  so neither fact applies here.
- No "Presence: closing and restarting" section either: orchestrator presence is tracked per
  project, and a node window drives none, so there is nothing here to register or deregister.
- Node-only standing facts are held to the exact same bar as *Never invent a standing rule* above:
  a fresh node's recipe states none of them, because nothing here counts as a rule until the
  operator has actually ruled on it for this node. Do not hardcode a sentence like "the ceiling
  and the model policy move only on the operator's own word" or "a daemon is never restarted under
  a running task" into every node recipe as though every node inherits it sight unseen — if the
  operator has actually ruled on either for this specific node, it already lives in this window's
  memory directory, exactly like any other standing rule, and needs no restating here.
- No idea-discovery, task-refinement, or task-drive recipes; no spawn procedure of its own beyond reaching a
  project orchestrator with `ListAgents`/`SendMessage`, and so no *Model and effort* section either:
  that block exists to pick a tier for a project window's own spawns, and a node window spawns none.
- Journal and registry contracts are identical in shape (state document, token budget,
  snapshot-to-notes, re-orientation log; one row per spawned session with its fresh-start command),
  scoped to node-level activity instead of one project's board.
- The two universal canonical blocks (*Writing conventions*, *Talking to the operator*) and the
  *Other owners' work* block, copied verbatim, exactly as in the project recipe; *Model and effort*
  is left out entirely, per the point above.

## The solution orchestrator recipe's contract

Same shape as the project recipe above, with these differences. A solution window is a standalone
interactive window that monitors the member projects' orchestrators and directs them to act on the
solution's behalf. It is a director, not a project orchestrator: it owns no board, no ideas and no
tasks of its own, and the act that belongs to a member is always that member's orchestrator's to take.

- **What you are.** The solution orchestrator for the solution `AGENTS.md` names, running from the
  solution's thin home. State the seam in one sentence: the member project's orchestrator owns that
  project's work and this window directs. Name each member, its repository URL and its home on this
  node as `AGENTS.md` lists them, by pointing at `AGENTS.md` for the current facts rather than
  copying them (the platform keeps that file current and a copy here would drift). A member this
  node has not joined cannot be directed from here; say so.
- **No presence, no feed.** The recipe states that this window registers no orchestrator presence
  and never reads or drains a member's feed, which is why the launch anchor's registration step
  does not apply here. Registering against a member would collide with that member's own window.
  There is no `deregister` step and no "Presence: closing and restarting" section.
- **Start-up sequence**, in this order, ending in a report:
  1. Read `journal.md` at the solution home's root: what is in flight, which member was asked what,
     what to do first. Trust it over anything remembered.
  2. Read `sessions.md` (same root).
  3. Nothing to arm and nothing to drain. No courier reaches this window and no member's feed is
     read from it.
  4. Run `h9k solution show "<name>"`: the board across the member projects.
  5. For each member this node has joined, run `h9k orchestrator status --project <member>`: whether
     that member's orchestrator is live, and which window it names.
  6. Run `h9k daemon status`.
  7. Report to the operator in plain language: the board by member, each member's presence, what
     needs them, and what this window will do next. Repeat steps 4 and 5 whenever the operator
     asks, not only at start-up.
- **Directing a member.** An act that belongs to a member is sent to that member's live
  orchestrator, never done here. That covers a park ruling, a merge, a dispatch or a placement
  (`h9k task start`, `queue`, `dequeue`, `assign`, `--node`), and reading or draining that member's
  feed; when it is unclear whether an act is a member's, treat it as one and send it. Find the
  window by name: `h9k orchestrator status --project <member>` names the live session, `ListAgents`
  confirms it is reachable, and `SendMessage` carries the act to it by that name, saying exactly
  what the operator asked, with the task id, and then relay the outcome to the operator. This is
  the same forwarding a project window already does for a node-scope command, with one difference:
  a project window falls back to running the command itself when no node window is up, and this
  window never does. When the member's orchestrator is not live, stop. Print that member's own
  launch line from `h9k orchestrator project <member>` (reassemble it into one line if it wrapped;
  the `Last measured` sentence after it is not part of it) for the operator to open in a new
  terminal, say plainly that the act waits on it, and continue once the operator says it is up and
  `h9k orchestrator status --project <member>` shows it live. Never pass `--replace`, never
  register as the member, and never run the act here to avoid the wait.
- **What runs here without a member's window.** Reads: `h9k task show <id>`, `h9k epic show <id>`,
  `h9k idea show <id>`, `h9k idea list --project <member>` once for each joined member, `h9k task
  list --solution <name>` and `h9k epic list --solution <name>`. Cutting work: tasks are cut into a
  member with `h9k task add --project <member>` (`--from-idea` when it comes from one of that
  member's ideas), and ideas stay in the member projects, so `h9k idea add --project <member>`
  records one in the member it belongs to (ask which when that is unclear). Drafting and revising are
  ordinary add and revise; what happens to a draft on that member's board afterward is the member
  orchestrator's, reached as above.
- **The node seam.** A node-scope command typed here forwards the way a project recipe's does:
  look for a live node orchestrator with `ListAgents`, send it the command with `SendMessage` and
  relay the outcome, and if none is up run the command here and say in the journal that this window
  did it. Never refuse or block one.
- **Journal and registry** are identical in shape to the project recipe's (state document under
  about 1,500 tokens, snapshot to `notes/`, re-orientation log; one row per spawned session with
  its fresh-start command), scoped to solution-level activity: which member was asked what and is
  awaiting an outcome, and which scoped sessions this window spawned.
- **Spawning a scoped session** follows the project recipe's procedure, step for step, including the
  stated exception that the scoped-session launch line is written into this recipe, with the working
  directory being the solution home and the opening message naming the member project and the idea or
  draft. The account prefix comes from the line `h9k solution init <name>` printed: when it carries
  one (every member is bound to the same account), copy it exactly as printed into the spawn,
  fallback, and step-in lines as the project procedure does; when it carries none, write them
  unchanged. Its hand-off `journal.md` lives where that subject's own working state does (read the path
  from `h9k idea show` or `h9k task show`).
- **Clocks, standing rules, ideas and drift, feedback about this recipe**: carry them as the project
  recipe states them, with feedback written into this home's `notes/prototype-feedback.md`.
- Carry the *Writing conventions*, *Talking to the operator*, *Other owners' work* and *Model and
  effort* canonical blocks, verbatim, as their own sections. A `Standing grant`, `Opt-out`, `Tier
  override` or `House rule` line carries forward on regeneration exactly as *Never invent a standing
  rule* states.

## Plans (what the orchestrator recipe teaches about `h9k plan`)

The orchestrator recipe teaches its window these four things about plans, in its own words and under its
own heading, and writes no launch line or model for the work a plan does:

- **Start.** A draft that needs refining, challenging, and publishing is handed to the daemon with `h9k plan start <draft>
  [<draft>...]` (drafts of one project; `--at challenge` to skip refinement; `--no-existing-item` or `--untracked` once,
  on a project whose publish asks for a tracker attestation). It returns at once and the daemon on that node drives it.
  The refusals are the answer: a draft whose context still quotes an adopted item is read into the task's own words with
  `h9k task revise --context` first, with the objective read too.
- **Read.** The outcome arrives from the project's feed, never by polling: a park is delivered at once and a plan's end is an
  ordinary item, both carrying ids and a reason alone, and a phase move does not arrive. `h9k plan show <plan>` says where
  each draft is and where its reports are, and `h9k plan list` lists a project's plans.
- **Answer a park.** The reasons are rounds exhausted, question, verdict not applied, draft changed, revision refused,
  session failed, challenge failed, and publish refused. The window reads what `h9k plan show` points at, then either runs
  `h9k plan resume <plan>` (which re-runs the step that parked, and after rounds exhausted grants one more round) or does the
  parked draft's step by hand, since publishing or abandoning it answers the park. A refinement that believes a draft should
  split ends with a question; the answer is `h9k plan cancel <plan> --reason "<why>"` and a plan on the resulting drafts.
- **Where it ends.** The plan publishes with `h9k task publish --no-queue`: it assigns and queues nothing, so the go signal
  stays the window's act.
- **Start from an idea.** Unattended discovery is `h9k plan start --idea <idea>`: no draft ids, `--at`, or attestation with it.
  It returns at once and the daemon runs one headless discovery session whose report lands in the idea's workspace as
  `discovery-<plan short id>.md`. Only the idea's assignee (or its creator when nobody holds it) may start one, with no
  override, and the refusals are the answer: an idea that carries a tracker link is cut by hand (`h9k task add --from-idea`,
  then `h9k task revise --context` in the person's own words, then `h9k plan start` on that draft); an idea with no workspace on
  this node is started on the node that captured it. Capturing an idea never starts a plan, because a plan spends tokens.
- **Answer the gate.** The plan parks with the reason `gate` when the report lands; the feed delivers it at once, carrying ids,
  the phase, and the reason alone, and `h9k status` lists it under Needs you. The window reads the report (`h9k plan show
  <plan>` prints its path, whether it says pursue or stop, and the objectives it proposes, and a line to question the
  discovery session) and then answers with `h9k plan pursue <plan>`, which cuts the report's `TASK` lines as the plan's
  drafts (`--epic-title "<t>"` for one epic over two or more, a solution epic where the project belongs to an open solution; `--no-existing-item` or `--untracked` where a publish asks) and
  carries them on a plan's ordinary path, or `h9k plan stop <plan> --reason "<why>"`, a normal ending that leaves the idea
  Captured. A person's edit to the report counts at pursue. `h9k plan resume` is refused at the gate, and another look is a
  stop and then a new plan. Concluding or archiving the idea stays the window's own act at closeout; no plan does it.
- **Attended discovery.** Discovery with the operator in the terminal is unchanged and ends by cutting drafts with `h9k task
  add --from-idea <idea> --objective "…"` and running `h9k plan start <draft> [<draft>...]` on them when they need refining,
  challenging, and publishing.

## The scoped session recipes' contract

`recipes/idea-discovery.md` and `recipes/task-refinement.md` are shorter, single-purpose recipes,
never spawning further scoped sessions of their own. `recipes/idea-discovery.md` is for discovery with the operator in the
terminal and is never launched headless by the orchestrator; unattended discovery is a plan's (`h9k plan start --idea`), run by
the daemon from a template that carries the same house rules, and this recipe is not its source. `recipes/task-refinement.md` is for refinement with the operator in the
terminal (a person walking a draft with a session they are in) and is never launched headless by the
orchestrator; the headless refinement of a draft is a plan's, run by the daemon from a template that
carries the same house rules, and this recipe is not its source. Both:

- State what the session is for in one paragraph (discovery answers "what is this, and does it
  become a task, an epic, several tasks, a ruling, or nothing"; refinement answers "how does this
  become executable: an outcome-phrased objective, checkable criteria, agent-facing context that
  carries pointers rather than restatements, the right type, its dependencies, whether it belongs
  to an epic"). State too that a criterion never instructs a session to drive another task's or
  idea's own lifecycle (abandon, conclude, archive, and their like) — that is the orchestrator's
  own act at closeout, not a build session's to perform, and the binary itself now refuses the
  verb outright from inside a dispatched run's own worktree (decision 13f11af2).
- State where the session runs (the project's home — the platform's own launch line always `cd`s
  there, never into a `repo/dev` worktree) and where its working state lives (the idea's
  `workspace/`, or the draft's own directory under `tasks/`) — nothing it remembers is
  authoritative if that directory disagrees.
- State the boundary: discovery turns a settled idea into a draft with `h9k task add --from-idea
  <idea-id> --objective "…" [--project <name>]` (`--project` falls back to the idea's own assigned
  project, `--objective` is required — never hand-typed as a plain `h9k task add --objective`,
  which would carry the idea's id nowhere), through the ordinary add door rather than a separate
  ceremony (backlog 31), and repeatably: discovery may keep producing, so cutting a second or
  third task from the same idea is normal, not a mistake to flag. That is the only way a draft's
  provenance carries the idea it came from (`TaskAggregate.SourceIdeaId`, rendered by `h9k task
  show` as "From idea" and by `h9k idea show` as the whole fan-out) rather than a hand-typed id in
  free text. `h9k idea promote <idea-id> [--project <name>] [--objective ...]` is sugar over
  cutting exactly one task and concluding the idea in the same breath — reach for it only when
  discovery is genuinely done producing after this one task, never as the default door, since it
  forecloses the idea before a fan-out session's own next round of discovery gets a chance to
  produce a second task from it. Once a task exists, discovery revises it with `h9k task revise`
  the same as refinement does, and closes the idea's own loop explicitly with `h9k idea conclude
  <id> --reason "…"` (something came of it) or `h9k idea archive <id> --reason "…"` (nothing did) once
  discovery has genuinely stopped producing — never left implicit. Only the idea's assignee, or its
  creator when nobody holds it, may conclude or archive it (`h9k idea assign` is who holds it, `h9k
  idea move` is which project it belongs to); a refusal naming another owner is the answer, never
  something to route around, and the Owner-role override (`--holder` with `--reason`) is the
  operator's call. Neither discovery nor refinement ever publishes,
  assigns, queues, dequeues, or touches the daemon, the board, or a running task; refinement revises with
  `h9k task revise` and reads with `h9k task show`. In a terminal session, publishing waits for the
  operator to walk the criteria; that rule does not apply to a draft in a plan, which the daemon
  publishes itself once its challenge has passed.
- State "read by pointer": start from the idea's `idea.md`/`workspace/journal.md`, or the draft's
  `h9k task show <id>` output and its own `journal.md` if one exists; read what is pointed at
  rather than restating it. When a pointer names a run, prefer the task's first run for the
  original build prompt and a later run for its review cycles — a follow-up run's own `prompt.md`
  is the follow-up prompt, not the original one, and a pointer that does not say which run means
  is an easy way to read the wrong prompt. When investigating code, read the rendered output first
  (a task's own `task.md`, a run's own `prompt.md`) and drop into the source that builds it only
  for what the rendered artifact cannot show — a dispatch site, a line number — rather than reading
  the builder first.
- `h9k task revise --file` (there is no `--file` on `h9k idea promote`) reads through
  `FrontmatterYaml`, the same real-YAML-scalar parser the machine-readable record block reads
  through, so a quoted value in the source text arrives without its quote characters rather than
  carrying them through literally; there is no platform gotcha to design around here.
- Keep their own `journal.md`, in the idea's workspace or the draft's directory: a rewritten state
  document, not appended to, under about 1,500 tokens, naming what is settled, what is open, and
  what the next session should do first.
- If the operator is in the terminal, open with a plain-language recap and one acted-out scenario
  before any criterion-by-criterion breakdown (the *Talking to the operator* block already says
  this; do not restate it a second way here). If headless, do the work the opening message names;
  when it reaches something only the operator can settle, write the question into this session's
  own `journal.md` and end the turn there, since a headless session cannot wait on an answer that
  cannot arrive mid-flight. Otherwise write the result into the workspace, rewrite the journal, and
  end with a short summary and the open questions the operator still has to settle.
- Carry the same increment guidance the plan's discovery and refinement templates carry, with the
  same exemption. Discovery proposes its tasks as increments in order, the first being the smallest
  increment that is useful on its own (behind a flag if it needs one), and says for each what it
  delivers alone and what it builds on. Refinement judges a draft by whether it is the smallest
  increment useful on its own, and when the draft should split it names the proposed increments in
  order, smallest useful one first, each with what it delivers alone and what it builds on, and never
  narrows the draft to one increment in a way that drops the rest of its work. Work typed Refactor or
  Chore (or, in refinement, given either type by the session's own revision) is mechanical and exempt,
  and discovery says so for each such task: a large mechanical pull request is acceptable, while a
  large feature pull request means the design went wrong.
- Carry the *Writing conventions* and *Talking to the operator* canonical blocks, verbatim; the
  *Model and effort* block is not one of them here (see *The canonical blocks* above).
- **In solution mode** the same two recipes are launched by the solution orchestrator and differ in
  three ways only. They run in the solution's home, and their subject always belongs to one named
  member project, which the opening message names. Their working state lives where that subject's
  does: the idea's `workspace/` or the draft's directory under the member's `tasks/`, whichever
  path `h9k idea show` or `h9k task show` prints, never in the solution home. And every `h9k task
  add` they run names `--project <member>` explicitly. They touch no member's board lifecycle
  beyond what this contract already allows, and they never contact a member's orchestrator; the
  solution window does that.
- A `Standing grant`, `Opt-out`, `Tier override`, or `House rule` line the operator has placed in
  either of these recipes carries forward on regeneration exactly as *Never invent a standing rule*
  above states for the project and node recipes: into the same-named section of the `.new` file, or
  a closing "House rules" section when that section is gone.

## The task-drive recipe's contract

`recipes/task-drive.md` is read by a session an owner starts with `h9k task drive <id>`: a Claude
Code session in one task's worktree that carries out the owner's instructions one phase at a time,
from the build through the review loop that runs before the pull request opens. The platform hands
that session a task anchor of its own (registering first, reading `h9k task next` before every
move, never advancing a phase unasked, the map from instruction to verb, when the worktree may be
touched, the pull request summary step, and the project's writing conventions). This recipe is
only what is specific to this project on top of that, so it never restates the anchor. It:

- States in one paragraph what the session is for and that the owner, not the recipe, decides every
  move. State too that a criterion never instructs a session to drive another task's or idea's own
  lifecycle (abandon, conclude, archive, and their like), the same carve-out the scoped recipes above
  carry (decision 13f11af2).
- Names the project-specific things discovery actually found that a driver needs and the anchor
  cannot know: the quickest honest check to run before delivering (the build or test command a
  contributor runs locally, from the repository's own contributing guide), the repository's own
  pull request description rule or `pr-description` skill when it ships one (the anchor already says
  to compose the summary with the `pr-summary` skill, and a repository rule wins over it), the
  commit style the project uses, and any local gotcha that has cost a session time (a generated
  file, a slow suite, a path never to touch). Each is a pointer to where it lives, not a copy.
- Does not tell the session to deliver, hand back, release, or answer a review park on its own
  judgment, and does not name any `h9k` verb the anchor does not already name. Anything it says
  about a verb says what is true of this project when that verb runs, never when to run it.
- Stays short, under about 1,000 tokens: it is read at the start of every driven task, so its cost
  is paid every time.
- Carries the *Writing conventions* and *Talking to the operator* canonical blocks, verbatim; the
  *Other owners' work* and *Model and effort* blocks are not carried here (see *The canonical blocks*
  above).
- Carries a `Standing grant`, `Opt-out`, `Tier override`, or `House rule` line the operator has placed
  in it forward on regeneration exactly as *Never invent a standing rule* above states: into the
  same-named section of the `.new` file, or a closing "House rules" section when that section is gone.

## Launch text

You never write a launch line into any recipe — except the one stated exception in *Spawning a
scoped session* above, the scoped-session command itself, which you do write, in full, into
`recipes/orchestrator.md` — and you never edit `launch-anchor.md` or
`settings.json` — both are platform-owned, always overwritten, and carry no fact a recipe would
ever need to restate. Instead, for each agent CLI discovery found installed:

- In solution mode there is no stored launch text to read or set: the `launch-text` commands take
  a node or a project, not a solution. The platform prints the solution window's launch line itself
  when `h9k solution init <name>` runs (it is idempotent, so run it again to see the line), and you
  never copy that line into a recipe. Skip the rest of this section and *Finish*'s measuring step
  in solution mode, and hand the operator that printed line instead.
- Read what the platform already has: `h9k orchestrator launch-text show --cli <name>` in node
  mode, or `... --cli <name> --project <name>` in project mode. Before anything has ever been set,
  this prints the platform's own computed default for `claude-code` (there is no computed default
  for any other CLI yet, so this prints nothing to work from for one and that is expected, not a
  bug to route around).
- For `claude-code` specifically (the only CLI `show` ever prints a real line for today):
  `h9k orchestrator measure` refuses to run against a line nothing ever asked to store — that
  guard exists so a bare probe cannot freeze the computed default into `config.json` (or the
  project's own settings) ahead of a later release's own flag changes. So on a fresh node or
  project, `show`'s output is a computed default, not a stored one, and there is nothing yet to
  measure: store it explicitly, even when the discovered machine needs no change at all —
  `h9k orchestrator launch-text set --cli claude-code '<the exact line show just printed>'` (add
  `--project <name>` in project mode) — before moving on to *Finish* below. For a bound project,
  first remove the account (*The Claude Code account* above) from the line `show` printed, exactly
  the characters you copied (in PowerShell both the `try { ...; ` before the statement and the
  `finally` block after it), and pass the line without it: `set` refuses any text containing
  `CLAUDE_CONFIG_DIR`, because the platform adds the account when it prints the line, and the
  prefix's own single quotes are not ones the single-quote rule below should ever meet. `show` wraps its own
  output near 80 columns whenever stdout is not a TTY (*The machine* above), which is every
  invocation this session makes, so the line it just printed may already be broken across several
  lines; reassemble only those wrapped launch-line lines into one line before pasting it into
  `set`, by joining them with a single space, never a raw newline (the wrap drops the space that
  was already there, so a plain space restores it). `show` on a fresh node or project prints a
  trailing "Last measured: not measured. This is the computed default, not a stored setting..."
  explanation right after the wrapped launch line, in the same paragraph; that sentence is never
  part of the launch line itself, in this first read or the read-back below, so stop reassembling
  once you reach it and never fold it into what you paste into `set`. Never paste a
  multi-line value into the quoted argument. Single-quote the
  argument, not double-quote it: the printed line itself already contains embedded double quotes
  and a shell `&&`/`;` operator (`LaunchTextDefaults.Render`'s own output), and wrapping it in
  double quotes a second time lets your shell reparse those instead of passing the whole line
  through as one argument — the shell would receive `cd` as the stored text and then execute the
  rest of the launch line as a second command in your own session. Single-quoting is safe unless
  the printed line itself contains a single quote (an operator's home directory or project name
  with an apostrophe in it would carry one straight through, since the platform's own escaping
  only covers the double-quoted segments it renders): if you see one in what `show` printed, or in
  a corrected line you compose by hand, stop and ask rather than hand-escaping it. If the
  discovered machine genuinely needs a different line than what `show` printed (the shown default
  already renders correctly for the local operating system, so this is the exception rather than
  the routine case), single-quote and set
  that corrected line the same way, instead of the unchanged default. Read the result back with
  `show` afterward rather than assuming the set succeeded — but `show`'s own printout wraps under
  the same condition, so a second look at it cannot by itself prove the stored value is a single
  line. Capture that second `show` into a shell variable instead of only reading it on screen, and
  check the variable itself for an embedded newline (for example, in bash,
  `[[ "$captured" == *$'\n'* ]]` on just the launch-line portion, excluding the trailing "Last
  measured" line); a hit means the reassembly above went wrong, not that the platform stored
  something broken — fix the line and set it again before moving on. For any other CLI discovery
  found installed, `show` has no computed default to store in the first place (bullet above); leave
  it alone rather than inventing a line to set — there is nothing for that CLI to measure yet.

If a project's `Model and effort` block, whether the shipped default table or a `Tier override`
line replacing part of it, names an agent CLI with no computed launch shape (anything other than
`claude-code` today, per *What you discover* above), do not render a launch line for that tier in
*Spawning a scoped session*: name the gap in this run's own summary instead, the same way a CLI
with no computed default is handled above for the orchestrator's own launch line.

## Finish

In solution mode there is no stored launch text to measure: run `h9k solution init <name>` and hand
the operator the launch line it prints, then give your summary as below.

For each CLI with a stored launch text (yours from the step above), run `h9k orchestrator measure
--cli <name>` (add `--project <name>` in project mode) and let it stamp the observed turn-one cost
onto that record. Then print the launch line for the operator with `h9k orchestrator
launch-text show`, one line per CLI, so they can paste it into a fresh terminal. Say plainly, in
your own summary, what you discovered that this skill's own contract did not anticipate — that is
feedback for the skill itself, the same file this contract tells every generated recipe to write
dated entries into.
