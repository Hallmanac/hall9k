# Hall9k

**Local-first agentic task orchestration.**

Open your agent (Claude Code, today), point it at this repository's URL, and paste it this prompt:

> Install Hall9k from https://github.com/Hallmanac/hall9k and set it up for my repository at
> \<path-to-your-repo\>.

Everything below is what your agent reads to carry that out, and what it will tell you about
along the way. Registration itself wants a remote URL, not a path: resolve one with
`git -C <path-to-your-repo> remote get-url origin` and hand that to `--repo-url`. A repository
with no remote registers with `--repo <path-to-your-repo>` instead, but the pipeline cannot
finish there: opening the pull request at closeout pushes to `origin`, and the auto-pr-review
sweep that is on by default for every project cannot resolve a repository to watch either. Add
a remote before registering, or register with `--repo` only to explore the CLI locally, not to
run a task through (see [Register a
project](#register-a-project-only-with-the-users-own-repository) below). On a public
repository, a pull request or mention from someone who is not a member of your project does not
start an agent on its own by default; it waits for you (`h9k project set <project>
--review-requires-membership off` removes that hold).

You write a piece of work down, publish it, and queue it. A daemon on your own machine takes it
from there:

- claims the task and prepares an isolated git worktree
- spawns a detached Claude Code session to do the work
- runs your build and test gates
- puts the diff through an independent review loop
- opens a pull request, then watches it: follow-up sessions answer review threads and fix failing CI
- tells you the one thing left that only you can do

Nothing is hosted. `h9k` is a CLI on your PATH, `h9kd` is a background process on your machine,
and a Postgres container holds every fact.

The point is not that agents write code unattended. The point is that you stop being the message
bus between ten terminals and get to engage on your own schedule.

The name is the thesis. Hall (the owner) plus HAL 9000: HAL is the AI that escaped supervision,
and Hall9k exists to keep the human in the loop. The platform never merges a pull request by
default; that stays the human's decision unless a task was published, or later set, pre-approved
(see [Pre-approved merge](docs/scope.md#pre-approved-merge)). It never guesses when a decision is
owed to a person, and never claims to have observed something it did not.

I built Hall9k because I wanted to understand how a supervisory, orchestrated agentic system fits
together, and because I wanted my own workflow with coding agents to stop depending on me as the
message bus. It was not built to change the world, and there are systems that do parts of this
better. It was built for me. Somewhere along the way it became more than that: the approach turned
out to have more reach than I expected, and I am now actively working toward running it across a
distributed team. Everything below reflects that use as it stands today, with roadmap items
called out explicitly wherever one appears.

**What it is not:**

- **Not a replacement for your work tracker.** Once work is published, Jira and GitHub stay the
  source of truth for what it is. Hall9k adopts an item from there, tracks what happens to it, and
  hands the result back as a pull request.
- **Not an agent framework.** Claude Code is the agent. Hall9k is the supervisor that dispatches
  it, gates it, reviews it, and decides what happens next.
- **Not tied to one agent.** Today the executor is Claude Code, because that is how I work. On the
  roadmap it is any coding agent that can be launched headless from a terminal and run a task to
  completion without a person at the keyboard: the daemon hands a prompt and a worktree to
  whatever agent a project, or a single task, is configured for. The lifecycle around it (gates,
  review, pull request, closeout) does not change.
- **Not a hosted service.** Local-first is the identity, not a stopgap on the way to SaaS.

---

## What it looks like to use

You are not meant to memorize a CLI. Talk to an agent instead.

Open a Claude Code session in your Hall9k directory (`~/.hall9k` on macOS and Linux,
`C:\Users\<you>\.hall9k` on Windows) and point it at this README, or open it inside a project's
home, where a generated `AGENTS.md` already teaches it the ropes. Then say what you want in
plain language: "write this down as a task", "what needs me?", "publish it and let it run".
The agent issues the `h9k` commands for you and relays back the one thing that needs you.

The commands below are what your agent runs on your behalf. They all work typed by hand too.

Work moves through the system in one flow. Each step below is a section of this document; the
deeper dives live in [docs/](docs/).

1. **[Register a project](#register-a-project)** tells Hall9k where your repository lives and
   builds the project's home directory. Everything else happens inside a registered project.
2. **[Capture an idea](#capture-an-idea)** records a thought in whatever words you had it in.
   Discovery is what happens to it next: figuring out what it actually is.
3. **[Cut a task from it](#cut-a-task-from-an-idea)** is the hinge from thinking to intent —
   through the ordinary add door, repeatable, so one idea can fan out into any number of tasks.
   A task can also be written directly when the work arrives already formed.
4. **[Refine the draft](#refine-the-draft)** until it carries checkable acceptance criteria.
   A draft is invisible to the dispatcher, so this is the safe place to iterate.
5. **[Publish it, then queue it](#publish-it-then-queue-it)** is the readiness gate followed
   by the go signal. Nothing runs until a human does both.
6. **[Watch the pipeline](#watch-the-pipeline)** as the daemon claims the task, builds, gates,
   and reviews. `h9k status` tells you the one thing that needs you.
7. **[Review the pull request](#review-the-pull-request)** is where the flow ends: the daemon
   opens it, follow-up sessions tend it, and you merge it, unless the task is pre-approved, in
   which case the daemon does.

### Register a project

Registration takes a name and a repository URL, and builds the project's home directory: a
generated `AGENTS.md`, the rendered `decisions.md` and `lessons.md`, the repository cloned with a
working worktree, and folders for ideas, tasks, and skills. The location is yours (`--home` puts
it on any drive); the shape is the platform's. The [install section](#register-a-project-only-with-the-users-own-repository)
covers it in full, including what first use sets up.

```
$ h9k project add --name demo --repo-url https://github.com/you/demo --home ~/work/demo
```

### Capture an idea

Not every piece of work starts fully formed. An idea is one command with no ceremony, and a
project is optional at capture:

```
$ h9k idea add "Rate limiting on the auth endpoints" --project demo
```

Every idea owns a discovery workspace where notes, gathered files, and prototypes accumulate
while you figure out what it is. Revise the note as discovery sharpens it; every version stays
on the record.

```
$ h9k idea list                              # what is still in discovery
$ h9k idea show 3ba186b6                     # note, workspace path, history, fan-out
$ h9k idea revise 3ba186b6 "Sharper wording"
$ h9k idea archive 3ba186b6 --reason "…"     # closed honestly, never deleted
```

### Cut a task from an idea

A task is an idea with intent, and there is no single graduation ceremony: `h9k task add
--from-idea` cuts one, through the same door every other task comes through, and one idea fans
out into as many tasks as discovery produces:

```
$ h9k task add --from-idea 3ba186b6 --objective "Add rate limiting to the auth endpoints"
```

The idea's whole note and its discovery workspace pointer ride along as agent context
automatically. Cutting a task never ends the idea — discovery may keep producing — so say so
explicitly once it stops: `h9k idea conclude 3ba186b6 --reason "…"` when something came of it, or
`h9k idea archive 3ba186b6 --reason "…"` when nothing did. For the common case of one idea and one
task, `h9k idea promote 3ba186b6` does both in one command: cuts the task (its first sentence
becomes the objective) and concludes the idea.

Work that arrives already formed can skip the idea and be written down directly. Creation asks
for identity, not readiness: a project and an objective. Acceptance criteria are what the
readiness gate will demand, so it is worth writing them here.

```
$ h9k task add --project demo \
    --objective "Add rate limiting to the auth endpoints" \
    --criteria "A sixth login attempt inside a minute is refused with 429" \
    --criteria "dotnet build and dotnet test pass"

Draft created in 'demo': Add rate limiting to the auth endpoints
(01a02edb-2c55-7030-b4dd-4a9e2088f4fc)
Next: h9k task challenge 2088f4fc then, with its verdict read and applied, h9k task publish 2088f4fc (a draft
never dispatches; publishing then queueing is what starts it)
```

### Refine the draft

A draft is invisible to the dispatcher. You can revise it as many times as you like, add
dependencies with `--blocked-by`, or throw it away. Every command takes the short id form, or
any unambiguous fragment from either end of the full id.

```
$ h9k task revise 2088f4fc --criteria "…" --blocked-by 81d8bca0
```

`--stacked-on` declares a stronger edge for slices of one feature: the task dispatches as soon as
its parent is Delivered, builds on the parent's branch, and opens its pull request against it —
a GitHub stack the platform retargets and replays for you when the parent merges. It is never
inferred from a plain `--blocked-by`. `--stacked-on-pull-request <number>` is the same edge against
a teammate's pull request instead — a parent this install never dispatched, whose state it reads
from GitHub on the closeout watcher's cadence, with the pull request being open standing in for
Delivered ([concepts.md](docs/concepts.md#stacked-pull-requests)).

Refinement ends when the contract is honest: an outcome-phrased objective and criteria a
reviewer could actually check. A published task is immutable; the edit-after-the-fact path is
`dequeue` (or `unassign`), `draft`, `revise`, `publish`, `queue`, each step an explicit act.

### Challenge it

Before a draft publishes, an independent session can test it. `h9k task challenge` records a
request and returns at once; the daemon on that node starts one headless session that reads the code
at the project's checkout, tests each claim the draft makes, and writes a report whose closing block
holds a verdict (publish as written, publish as revised, or do not publish) and one line per change,
each marked must, should, or park. The verdict and the counts land on the task and reach the
project's orchestrator feed; `h9k task show` prints them and the path of the report. A challenge
changes nothing about the draft: you apply what you accept with `h9k task revise`, then publish.

```
$ h9k task challenge 2088f4fc
$ h9k task show 2088f4fc          # the verdict, the counts, and where the report is
```

A project requires this by default (`h9k project set <name> --require-challenge off` turns the
requirement off), so `h9k task publish` refuses a draft with no usable verdict on record. To publish
without one, state why: `h9k task publish 2088f4fc --skip-challenge "a typo fix"`. A spike and a
pr-review task are never gated.

### Publish it, then queue it

Publishing is the readiness gate. It enforces the contract (an outcome-phrased objective and at
least one checkable acceptance criterion) and refuses a dependency cycle by naming it hop by hop.
Queueing is the separate, explicit act that makes the work dispatchable.
Assigning is a third thing: `h9k task assign` records who holds a task and queues nothing,
so an assigned task is still not queued until `h9k task queue`.
`h9k task dequeue` takes a queued task back out of the queue and keeps its assignee.

```
$ h9k task publish 2088f4fc --queue

Task 2088f4fc published: Add rate limiting to the auth endpoints
Task 2088f4fc queued for Brian Hall — the next dispatch cycle on one of
their fleet's nodes claims it.
```

### Drive a task yourself

Queueing hands a task to the machine. When you would rather do it yourself, or do it together with
the machine one step at a time, `h9k task drive` is the front door. It claims the task for you, cuts
the same branch and worktree a headless run would get, and prints one line to paste into a terminal:

```
$ h9k task drive 2088f4fc

Worktree: /home/brian/.hall9k/projects/web/repo/wt-2088f4fc-00c131e1
Branch: task/2088f4fc-add-rate-limiting-to-the-auth-endpoints
Task anchor: /home/brian/.hall9k/projects/web/tasks/2088f4fc-add-rate-limiting/runs/01a1.../task-anchor.md
Paste this line into a terminal to start a session that drives the task:
cd "/home/brian/.hall9k/projects/web/repo/wt-2088f4fc-00c131e1" && claude --name "2088f4fc-interactive-claim" ...
```

That line starts a Claude Code session that works only on your word. You choose how much it does:

- **By hand.** Ask it to build, or build it yourself in the worktree, and commit. Nothing leaves the
  machine until you say so.
- **With help.** Tell it to delegate the build and it dispatches a headless contractor onto the same
  worktree with `h9k task delegate`, then reports back when the contractor is done.
- **Toward full auto.** Tell it to run review and it delivers the branch with `h9k task deliver`, which
  hands the work to the same gates and independent review loop a queued task gets. At each pause
  you answer with `h9k review proceed`, or fix a verdict yourself and say so with `h9k review fixed`.

The session stays on through the review loop, so you can ask it where things stand or what your
choices are at any pause. Run `h9k task drive` again at any point before the pull request opens to
come back to the same worktree, with a line that resumes the same conversation. Once the pull request is
open, `h9k task drive` takes it back into a claim on its branch, and `deliver`, `release`, and `handback`
are the ways out. `h9k task drive
<id> --print-prompt` prints a starting prompt instead, for pasting into a session you start
yourself.

### Watch the pipeline

`h9k status` is the attention pane. It answers what needs you, what has gone quiet, and what is
running, and it is bounded on purpose: browsing lives under `h9k task list` and `h9k project
list`. This is a real board mid-build, trimmed to three rows:

```
$ h9k status

Working — a run owns it and has not pushed yet
0ac5a6d2  Working  hall9k  Brian Hall  Replace the work-in-prog…    just now
    ↳ building · session alive

Delivered — pushed; the merge has not been observed
983ee6ec  Delivered  hall9k  Brian Hall  The platform recognizes…  needs you
added 24h ago  #31
    ↳ watching PR #31 · no external review activity observed; its checks may
still be reporting
    ↳ no external review activity recorded, and its checks may still be
reporting — read them, then the merge is yours → https://github.com/Hallmanac/hall9k/pull/31

Queued — the node is at its concurrency ceiling; each of these starts as a run
finishes. Run h9k config set --max-concurrent-task-runs <n> and restart the
daemon to run more at once
81d8bca0  Published  hall9k  Brian Hall  The closeout sweep obse…    added 24m
ago
    ↳ queued and ready as a first claim; the dispatcher has not claimed it yet
· waiting for a slot — node 1 of 1 running
```

Three things are worth reading off that:

- The row's **state** is the lifecycle in one word.
- The line under it is the **phase**, composed from the run's records plus an observation of the
  recorded process: "building · session alive" means a process was actually seen, and a phase
  that cannot see one says "liveness not observed here" rather than guessing.
- The **needs you** marker is followed by the cause and the command that clears it, both quoted
  from something the platform recorded.

The "node 1 of 1 running" on that last row is the shipped default, not a stalled node: the ceiling is
configured directly in task runs (`h9k config set --max-concurrent-task-runs <n>`), and the
shipped default of 1 is what a fresh install has always dispatched at, no session arithmetic
needed to read it. [docs/operations.md](docs/operations.md#configuration) has the full picture,
including the retired session-denominated setting's own conversion for a machine still carrying it.

`h9k task show <id>` is the second command of any investigation, and `h9k logs <id>` renders the
session transcript when the first two have already named the task worth digging into.

### Review the pull request

The daemon opens the pull request; agents never do. The task reads **Delivered** from that moment
until a merge is observed, which is the honest word for pushed-but-not-landed. While the pull
request is open, the closeout monitor polls it: unresolved review threads from any reviewer and
failing CI each dispatch a follow-up session onto the existing branch, bounded by a retry budget —
one session, not two, when both are seen on the same sweep, and never held back by a check that is
still reporting, because a broken CI may be exactly what the review found.
When the budget runs out, the row lands in **needs you** with `h9k pr resolve` as the lever.

You merge, unless the task was published, or later set, pre-approved, in which case the daemon
merges it the moment GitHub's own gates read satisfied. The observed merge is true closeout: it is
the moment the run completes, dependents unblock, and the worktree is removed.

### The second front door: a review requested of you

A pull request is not always yours. When GitHub requests a review from the install's own login,
Hall9k mints a `pr-review` task automatically and runs an independent review over it, parking a
findings report for you to walk finding by finding rather than posting anything on its own.
`h9k project set <name> --auto-pr-review off|normal|first|now` chooses the speed a project takes
this at: `normal`, the default for every project, joins the ordinary dispatch queue.

```bash
h9k project set demo --auto-pr-review normal
```

How that review looks depends on who the pull request was assigned to. Each member declares the
review **personas** they hold with `h9k owner set --persona engineer|qa|designer` (repeatable, and
repeating replaces the whole declaration; `--clear-personas` declares none), and the `pr-review`
task runs one review session per declared persona on its single worktree. Declaring none is the
ordinary case and reads as the engineer's review of code, logic, and functionality. The **QA**
persona reviews for compliance and functionality through the lens of blast radius: it maps what the
change touches and what sits close enough to be worth re-testing, then runs the project's
end-to-end tests on the review checkout. The **designer** persona answers seven fixed lenses
(user experience, conformance to the proposed design, motion, CSS practice, accessibility, look and
feel, and the project's design system).

Two project settings decide whether those reviews may go beyond reading the diff and start the
running product on this machine, drive it through browser automation, and tear it down again. This
is consent to launch a real process on every reviewed pull request, so it is a per-project choice:
`--design-review-drive` defaults to `on` and `--qa-review-drive` defaults to `off`. A project with
no run skill on its ledger drives nothing whatever either says, because nothing records how to
start its product. When a report offers to run the branch, `h9k task run-local <task>` is how a
reviewer stands the reviewed branch up by that same run skill, on an ephemeral port it prints.

```bash
h9k owner set --persona engineer --persona qa
h9k project set demo --qa-review-drive on
h9k task run-local 28b19893
```

See [docs/concepts.md](docs/concepts.md#reviewing-a-pull-request-that-is-not-yours-personas) for
what each persona reads and how the drive settings and `run-local` fit together.

---

## Install

Point your AI agent (Claude Code or any coding agent with shell access) at this README and
tell it to install Hall9k for you. The steps below are exactly what a human runs by hand,
written to be followed in order by either one: no placeholder is left for an agent to fill in
with whatever it has at hand, because every one says explicitly whose value it wants.

**Installing Hall9k never registers a project.** `h9k project add` is a separate, later step
covered in its own section below, and it is run only against a repository the user names:
never against this repository, Hall9k's own source, and never a placeholder an agent has picked
for itself. If no repository has been named, stop after *Verify the install* below and ask
rather than guessing one.

Two install paths exist; pick the one that matches the machine, and run its steps in order.

### Prerequisites for installing a release

| What | Why |
|---|---|
| `gh`, authenticated (`gh auth login`) | Hall9k's releases live in this repository; reading them needs a logged-in `gh` |
| Docker | Postgres runs in a container; `h9k doctor` offers to start it |
| `git` | Worktrees, branches, and every commit an agent makes, once a project is registered |
| Claude Code CLI (`claude`), logged in | The executor: every agent session is a detached `claude -p` |

Nothing else is required: no repo checkout, no .NET SDK. `gh` is what the bootstrap script
itself needs. `h9k doctor` checks Docker and `git` (`git` always; `gh` too, but only once a
project's remote is GitHub, which none is yet at install time, since installing never
registers one); the bootstrap script already runs that check for you as its last step, the
same check you can re-run yourself in *Verify the install* below. The Claude Code CLI isn't
checked by anything in this install path; it matters once a project is registered and a
dispatched session actually runs, so its absence surfaces there instead.

### Prerequisites for building from source

| What | Why |
|---|---|
| .NET 10 SDK | Building the solution and publishing the release binaries |
| Docker | Postgres runs in a container; the integration test tier uses Testcontainers |
| `git` | Worktrees, branches, and every commit an agent makes |
| `gh`, authenticated | Pull requests, issue adoption, review threads, and check results |
| Claude Code CLI (`claude`), logged in | The executor: every agent session is a detached `claude -p` |

The daemon resolves `claude`, `gh`, and `git` through `PATH`, so they have to be reachable from
the environment the daemon starts in. `h9k daemon autostart enable` snapshots the enabling
shell's `PATH` and warns at enable time about any of the three it cannot resolve, because an
autostarted daemon missing one starts fine and then fails every run.

### Stock the CLI toolbelt

Install more command-line tools than you strictly need, and keep them on `PATH`. **CLIs are how
an agent reaches a capability on demand**: they cost nothing while idle, they need no
configuration to be discoverable, and every platform session to date has worked entirely through
them rather than through an MCP server. Every dispatched session now spawns with
`--strict-mcp-config`, connecting to none of the owner's MCP servers at all; a finer-grained
per-task declaration is still future work
([`backlog/29-slim-agent-profile.md`](backlog/29-slim-agent-profile.md)).

Beyond `gh`, Docker, `git`, and the Claude Code CLI already covered above, stock whatever your own
projects' workflows lean on. The rule of thumb: if you would reach for a tool at the terminal to
answer a question, an agent will too, and a well-stocked PATH is what makes a lean agent a capable
one.

### Install a release

A bootstrap script fetches the latest release for your platform (macOS arm64, Windows x64,
Windows ARM64, Linux x64, Linux ARM64), verifies its checksum, asks consent, and finishes by running `h9k doctor`. Run the
plain form at an interactive terminal; run the non-interactive form anywhere else. The
non-interactive form is the one an agent should use, since there is no terminal at a pipe's
other end to answer a consent prompt.

```bash
# macOS / Linux - interactive
curl -fsSL https://raw.githubusercontent.com/Hallmanac/hall9k/main/scripts/install.sh | bash

# macOS / Linux - non-interactive (agent-driven)
curl -fsSL https://raw.githubusercontent.com/Hallmanac/hall9k/main/scripts/install.sh | bash -s -- --yes
```

```powershell
# Windows - interactive
iwr https://raw.githubusercontent.com/Hallmanac/hall9k/main/scripts/install.ps1 | iex

# Windows - non-interactive (agent-driven): `iwr | iex` can't take a parameter, so download the
# script into a scriptblock first and invoke that with -Yes
& ([scriptblock]::Create((iwr https://raw.githubusercontent.com/Hallmanac/hall9k/main/scripts/install.ps1).Content)) -Yes
```

See [docs/INSTALL.md](docs/INSTALL.md) for the full walkthrough. Once installed, `h9k update` is
the one-command path to stay current; no repo checkout is needed there either.

### Build from source

Working on Hall9k itself: clone the repo and publish local binaries.

```bash
git clone https://github.com/Hallmanac/hall9k.git
cd hall9k

dotnet build                  # the whole solution

./src/Hall9k.Cli/bin/Debug/net10.0/h9k install
```

`h9k install` publishes release binaries of `h9k` and `h9kd` into `~/.hall9k/bin`, links `h9k`
onto your PATH, and publishes the canonical skill set into `~/.hall9k/skills`. It registers no
background service, no login item, and no project, deliberately: the daemon has a CLI-owned
lifecycle, and registering a project is always the separate, later step in its own section
below. Re-run `h9k install` after a merge to refresh the binaries, and it will offer to restart
a running daemon onto them. On a machine that already has `h9k` installed (from source or from a
release), `h9k update` does the same idempotent refresh from the latest GitHub release instead,
no repo checkout needed.

The daemon's lifecycle (`h9k daemon start` / `stop` / `status`) runs on macOS, Windows, and
Linux; start-at-login (`autostart enable`) runs on macOS and Windows (a launchd LaunchAgent on
the former, a Task Scheduler logon task on the latter, never a service) and is unbuilt only on
Linux, which otherwise runs the daemon fine started by hand.

### Verify the install

Neither path above starts anything by itself: `h9k install` (and the bootstrap scripts that wrap
it) write Hall9k's own Postgres definition but leave it stopped, and nothing checks the daemon
until you do. Run these, in order, whether by hand or as an agent; this is the stopping point
for "installed", and nothing past it, registering a project included, is required to reach it:

On Windows, run these in a new terminal rather than the one that just ran the installer: adding
`h9k` to the user PATH doesn't reach a process already running, so the shell that just installed
it still can't resolve a bare `h9k` (an agent driving this in one persistent PowerShell session
can instead call it by its full path with the call operator, `& "$env:USERPROFILE\.hall9k\bin\h9k.exe"`,
for the commands below).

```bash
h9k doctor --yes       # remediate non-interactively: start Hall9k's own Postgres, create the schema
h9k daemon start       # launch h9kd, detached; survives shell exit; logs to ~/.hall9k/h9kd.log
h9k doctor             # verify: connection string configured, reachable, schema present
h9k daemon status      # verify: h9kd running, with a pid and uptime
```

A verified install is `h9k doctor` reporting nothing outstanding and `h9k daemon status`
printing `h9kd: running` with a pid.

### Register a project (only with the user's own repository)

Registering a project is a separate act, taken later, once there is a repository to hand
Hall9k. **Never run this against Hall9k's own repository.** Hall9k does not manage itself as a
registered project. Run it only when the user has named their own repository; an agent that was
asked only to install Hall9k stops at *Verify the install* above.

```bash
h9k project add --name <the-user's-project-name> --repo-url <https-url-of-the-user's-own-repository>
```

Both placeholders take the user's own values, never this repository's name or URL.

First use also registers your owner record (from `git config user.name` / `user.email`), this
machine as a node, and a GitHub connection pointing at your `gh` login. Nothing to configure; it
is idempotent.

Registration is also the first time Hall9k writes to your repository's remote, so know what it
does. `h9k project add` runs `h9k project join` right behind the clone, and that join:

- generates this node's own signing key, once, under `~/.hall9k/keys/<node-id>/`. The private key
  is a secret readable by your account alone, and it never enters the repository or an event;
- pushes signed commits to a small set of new refs under `refs/hall9k/ledger/` on the repository's
  own remote, which name this node and its owner. Later work adds more of them: one record per
  published task, and this node's message outbox at `refs/hall9k/messages/<node-id>`. They are not
  branches, no pull request involves them, and an ordinary clone does not fetch them, but they are
  readable by anyone who can read the repository;
- establishes you as the project's owner when nobody owns it yet, and otherwise stops and asks for
  an invite (below);
- needs `gh` signed in: `h9k project add` refuses when no GitHub account is confirmed, and the join
  refuses, leaving the registration in place, when that account cannot push to the repository.

Your **fleet** is your own set of machines: the node whose key established you as owner plus every
node you vouch in. To put a second machine of yours in the fleet, run `h9k node invite` on the
first, then on the second run `h9k project add --name <name> --repo-url <url>` followed by `h9k
project join <name> --invite <secret>`. To bring a teammate onto a project you own, run `h9k
project invite <name>` and give them the secret; they register the project the same way and join
with it, and become a member with a root of their own. In both cases the minting node's daemon
vouches the newcomer in within a minute or so, with nothing more to run. A project someone else
already owns is never joined without an invite, so a registration against one prints the owner and
the command to run once you have the secret. [Concepts](docs/concepts.md#identity-fleet-and-team)
explains the model, and [the CLI reference](docs/cli.md#the-distributed-team-identity-fleet-and-holding)
lists every command.

Registration also turns on `--dangerously-skip-permissions` for every agent this project ever
dispatches (Decisions Log #181): a project left with prompts live cannot answer one headless, so
there is deliberately no flag to register with prompts left live. Revert it per project after the
fact with `h9k project set <name> --skip-permissions false`.

`project add` also creates the project's **home directory**, `~/.hall9k/projects/<name>`, which
is the same shape on every machine: a generated `AGENTS.md`, the rendered `decisions.md` and
`lessons.md` (what the project's decisions and its runs' lessons say, never hand-edited), `repo/`
(a bare clone with a `dev/` worktree on the primary branch, and the task worktrees dispatch cuts
beside it), `ideas/`, `tasks/`, `skills/` seeded from the install's set, a daemon-owned
`prompt-addenda/` directory (one file per prompt builder that has an addendum set, overwritten
from the ledger on every sweep, so never edited by hand), and a generated `.claude/` adapter.
Point an editor at it and you browse the code, the worktrees and the work together; start a Claude session
in it and its `AGENTS.md` tells it the rest. For a project this database already knows about,
`h9k project init <name>` creates or repairs the same shape. Both are idempotent, both are
platform code with no agent in them, and `--home <path>` puts the directory wherever you want it.

Then the loop from the section above: `h9k task add`, `h9k task challenge` (wait for the verdict in `h9k task show`), `h9k task publish --queue`, `h9k status`.

Start-at-login is a separate opt-in that is never implied by anything else:

```bash
h9k daemon autostart enable   # macOS launchd LaunchAgent / Windows Task Scheduler logon task
h9k daemon autostart disable
```

### The dev loop

For working on Hall9k itself, the Aspire AppHost brings up Postgres, the daemon, and the
dashboard together, and manages its own Postgres container separately from `docker-compose.yml`:

```bash
dotnet run --project src/Hall9k.AppHost
dotnet test                   # unit and integration tiers; integration needs Docker
```

A plan (`h9k plan start`) makes the daemon run the installed `h9k` as a child process, resolved from
`~/.hall9k/bin` and then `PATH`, never from `src/Hall9k.Cli/bin`. To exercise plans from the dev loop,
run `h9k install --repo` first, and again after changing the CLI, or the child runs stale code (or
nothing, and the plan parks as revision refused).

### Pointing at a different database

Nothing is *started* at install time (no prompt, no provisioning, Decisions Log #58), though
install does write the matching connection string to `config.json` when nothing else resolved
and nothing is already listening on `127.0.0.1:5432` (a port in use might be a Postgres of your
own, and install will not write its own credentials over a server it cannot identify; Decisions
Log #118). If a command needs a database and cannot reach one, it runs `h9k doctor` for you
instead of failing raw; run it yourself any time to see the same diagnosis.
`HALL9K_CONNECTION_STRING` is the highest-precedence of the three places a connection string can
live (see [docs/operations.md](docs/operations.md#postgres) for the full precedence and the
doctor check), and `HALL9K_HOME` relocates the whole on-disk layout away from `~/.hall9k`. One
caveat that bites: `h9k status` probes this machine's pid file, so it answers "is a daemon alive
here" rather than "is a daemon serving this database".

---

## Orchestrator windows

An orchestrator window is a terminal session that owns a piece of the platform on your behalf: it
reads state, relays between you and running work, and reports what needs you. It is a window, not
an alarm, and it never implements a feature itself. All new work still enters through
`h9k task add`; a build happens in a dispatched, detached agent session, never in the orchestrator
window itself.

There are two kinds, and the seam between them is one sentence: **the node owns the resource, the
project owns the work.**

- A **node orchestrator** owns this machine: the concurrency ceiling, the spend budget, the
  daemon's lifecycle, the installed binaries, `config.json`, and registering or deregistering
  projects.
- A **project orchestrator** owns one project's work: its board, drafting, criteria walks, park
  rulings, and merges at the repository's own bar.

A project window reaches a live node window, and the reverse, the same way any two agent sessions
on this machine do: `ListAgents` to see what is up, `SendMessage` to reach it. A node-scope
command typed into a project window (an install, a daemon restart, a ceiling change) forwards to a
live node orchestrator when one is up; with none running, the project window runs it in place and
says so, rather than blocking on a window that does not exist yet.

Neither window is rendered by the platform beyond one tiny file. `h9k install`, `h9k project add`,
`h9k project init`, and a project-home render each write a `recipes/launch-anchor.md`: a
platform-owned, always-overwritten handoff, small enough to cost almost nothing on every turn one.
`h9k install` and `h9k update` also refresh it in the node home and in every registered project
home that already has one, through the newly installed build, so a project window never launches on
an anchor older than the installed build; a project home's `settings.json` still renders only on
`h9k project init` and `h9k project add`.
Its whole job is to look for a `.new` file beside each recipe file (written whenever the
`orchestrator-recipe-generator` skill regenerates one, never as a silent overwrite), then read
`recipes/orchestrator.md` and follow it. The recipe itself and the scoped session recipes are
written once by that skill and left alone by the platform from then on. `recipes/settings.json` is
the exception: it is platform-owned the same way the anchor is, always overwritten on every
install and update, so the skill never writes it.

A window that starts cold needs to know what happened while none was live, and
`h9k orchestrator feed --project <name> --drain` is what tells it: everything past that project's
own feed cursor, oldest first, grouped by task, each as one plain line the feed's own table of
event type to wording composes for it. It is a cursor over this node's own event log plus an interest filter, never a second store,
so nothing is buffered and nothing is lost by not reading it; `--drain` moves the cursor and
`--since <time>` reads history without moving it. How much a project's feed carries is a setting
(`h9k project set <name> --orchestrator-feed actionable|transitions|everything`), and a message
from a person shows up at every level. See
[docs/concepts.md](docs/concepts.md#the-orchestrator-feed) for what each level holds.

That start-up drain catches a window up once. What keeps a window that is already open current is
the **feed courier**: a short-lived, cheap-model agent session the daemon itself spawns to deliver
a project's undrained feed items into that project's live orchestrator window and then exit, so no
window ever polls `h9kd.log` or asks the feed for news on its own. The daemon checks every project
on a short sweep and spawns a courier only when all four of these hold: the feed has undrained
items at that project's own level, an orchestrator window is live for the project on this node, no
courier for that project is already running, and a batching wait has elapsed since the last
delivery. Urgent items skip the wait and dispatch at once (a park, a dispute, daemon trouble, a
message from a person, or a reply to a review you left); routine movement batches, so a burst of activity becomes one delivery
rather than many. The daemon, not the courier, advances the feed cursor, and only after the
courier reports that the send landed, so a courier that fails leaves the same items for the next
one or for the next manual `--drain`. Two settings tune it:

```bash
h9k project set demo --courier-max-wait 120         # ceiling on the batching wait, in seconds; default 60
h9k project set demo --courier-max-wait default     # back to the platform default
h9k config set --model-courier claude-sonnet-5-5      # this node's model for the courier role
```

`--model-courier default` does not clear to the platform default the way every other role's does:
the courier's own floor is `claude-sonnet-5-5`, so clearing the override still leaves it on a
deliberately inexpensive model. `--model-courier` and `--effort-courier` also move the lesson picker
(`h9k config set --lesson-picker off|shadow|on`), the small session that chooses which recorded lessons a
task's prompts carry, which resolves its model and effort as the courier does. See
[docs/concepts.md](docs/concepts.md#the-feed-courier) for the full delivery model.

`h9k orchestrator node` and `h9k orchestrator project [PROJECT]` print that window's daemon
liveness, its launch text, its recipe and journal paths, and its last measured turn-one cost.
Neither one launches anything; you copy the printed line into a fresh terminal yourself. The
launch command itself always prints as a single line with exactly one trailing newline, never
hand-wrapped at the terminal's width, whether you read it in an interactive terminal or pipe the
output somewhere else, so it is paste-safe both ways: triple-click or drag-select the line in an
interactive terminal, or, since `h9k orchestrator node`/`project` print the launch line alongside
other context lines, isolate it with `head -1` before piping to your clipboard tool on macOS:
`h9k orchestrator launch-text show --project hall9k | head -1 | pbcopy`, or with PowerShell's
`Select-Object -First 1` on Windows, since standard PowerShell has no `head`:
`h9k orchestrator launch-text show --project hall9k | Select-Object -First 1 | clip` (omit
`--project` for the node's own launch text).
Whether a window is actually up is a fact the platform keeps rather than guesses. The anchor's
first start-up step is `h9k orchestrator register --project <name> --session <session-name>
--pid $CLAUDE_PID --cli claude-code`, and the recipe's restart and close steps run
`h9k orchestrator deregister --project <name> --pid $CLAUDE_PID`, so the trail exists without you
doing anything. A window drops its own claim and only its own, which is what the pid on the
deregister is for: a window you left open and closed later cannot unregister the one that took
over from it.
It has to be declared: Claude Code's own session registry cannot tell the orchestrator window
from the discovery, refinement, and planning sessions that also run in the same project home, and
another vendor's CLI may keep no registry at all, so liveness is checked against the process id
alone. Registering the same session twice is a no-op, and a second live orchestrator for the same
project on this machine is refused naming the first unless you pass `--replace`. The daemon
records a registered window whose process is gone as lost, and a registration that finds the
previous window already gone records that loss itself, so nothing leaves the record unended. `h9k orchestrator status` and the
`h9k status` header both name the live window, or say "none live" with the last shutdown or loss
time.

`h9k orchestrator launch-text show`/`set` reads and replaces that launch line, one setting per
agent CLI, and `h9k orchestrator measure` runs a fixed one-turn probe against it so "lean" is a
number you can watch rather than a promise: a same-day dry run of the skill's own first real run
measured 25,072 tokens for a project recipe and 22,980 for a node's on 2026-09-07 (the anchor plus
Claude Code's own floor, a project's `AGENTS.md`, and its skill listing), both well under a
26,127-token hand-written-prototype baseline (PLAN.md §16 #155 has the full measurement) — the
anchor design's whole point, since a session never reads the recipe file itself unless it actually
follows the anchor's instructions, so this number holds regardless of how much the recipe says.

### Running the generator

The `orchestrator-recipe-generator` skill writes the recipe content; the platform never does.
Every project and every node needs it run once, and again whenever the platform, the machine, or
the project itself changes enough that the last recipe stopped fitting.

**As a human**, open your usual agent CLI in a project's own home (`~/.hall9k/projects/<name>`)
for a project recipe, or the node's own home (`~/.hall9k`) for the node recipe, and ask it to run
the `orchestrator-recipe-generator` skill (or invoke it directly,
`/orchestrator-recipe-generator` in Claude Code): the platform seeds the skill's
`.claude/skills/orchestrator-recipe-generator` adapter at the home root, so that is where the
slash command resolves. A project's `repo/dev` worktree does not carry that adapter of its own —
only this repository does, checked in as one of its own repo-resident skills (AGENTS.md), which
is why running it from `repo/dev` works here but is not something every registered project can
rely on. The mode discovery inside the skill itself matches a worktree back to its project's home
correctly once the skill is loaded; the gap is purely in whether the slash command is reachable
from there in the first place. Wherever it runs from, the orchestrator window this recipe
launches always runs from the project home itself, never the worktree, because that is
the directory the platform's own launch line `cd`s into. It discovers the machine (operating
system, your shell, where `h9kd.log` lives and what time zone it prints, which agent CLIs are on
`PATH`) and, for a project,
the project's own facts from `h9k project show` (its home, whether its code lives in the home
directory or a `repo/dev` worktree, its verify gates, base branch, commit style, linked trackers,
and the other projects sharing this node's ceiling). No recipe it writes arms `tail -F`, a
byte-offset log waiter, or the `Monitor` tool for any watch: the daemon's own feed courier
delivers a project's undrained feed items straight into a live orchestrator window instead, so
nothing here has to poll `h9kd.log` for news. From that it writes
`recipes/orchestrator.md` and, for a project, `recipes/idea-discovery.md` and
`recipes/task-refinement.md`, and seeds `journal.md`, `sessions.md`, and
`notes/prototype-feedback.md` at the home's own root when none exist yet, stores a per-agent-CLI
launch text explicitly, even when the discovered machine needs no change from the platform's own
computed default (`h9k orchestrator measure` refuses to run against a line nothing ever asked to
store), and finishes by running `h9k orchestrator measure` and printing the launch line to paste
into a fresh terminal.

**As an agent installing on a human's behalf**, run `h9k install` or `h9k project add` /
`h9k project init` first, then invoke the `orchestrator-recipe-generator` skill yourself, once from
`~/.hall9k` for the node and once from each project's own home you just registered, before handing
anything back. One thing this order can trip on: the anchor and the generator skill the install
you just ran ships are only on disk once that install's own binary is the one actually running —
an install that upgrades the daemon from an older build does not retroactively add them to the
pass that ran on the old binary, so crossing that version boundary needs `h9k install` (or
`h9k update`) run once more before the generator has anything to find. Tell the human to open a
new terminal in that directory with the launch line `h9k orchestrator node` / `h9k orchestrator
project` prints. This session, the one doing the installing, is not the lean window: handing over
the line is the last thing to do, not something to keep working from.

**Regenerating** never overwrites a recipe a human might have edited: a re-run writes
`<recipe>.new` beside the current file, and the launch anchor's own start-up step is what compares
the two, reports what changed and what would be lost, and asks whether to adopt it (keeping a
dated `.prev` of what it replaced), keep the current file, or merge them by hand. `journal.md`,
`sessions.md`, and `notes/prototype-feedback.md` are never regenerated once they exist — they are
the window's own live state, not generated content. The generator writes nothing under
`notes/waiters/`: an earlier version of this skill seeded byte-offset log-waiter scripts there,
retired now that the daemon's own feed courier delivers proactively instead of a window polling
for news.

---

## Where the deeper docs live

Start here, in this order:

- **[docs/concepts.md](docs/concepts.md)** is the layer under the README: tasks, runs, the
  lifecycle and the words the board shows, leases, the review loop, closeout, and how identity,
  a fleet of your own machines, and a team of members work across nodes.
- **[docs/cli.md](docs/cli.md)** maps the command surface and explains why the `--help` tree,
  not a page in this repository, is its source of truth.
- **[docs/operations.md](docs/operations.md)** is running the thing: the daemon's lifecycle,
  configuration, what lands on disk, what `needs you` means, and the nine recovery levers.
- **[docs/scope.md](docs/scope.md)** is the honest inventory: what works today, what is designed
  but unbuilt, and what the project deliberately will not do.

Below that sit the documents the new docs point into rather than replace:

- **[PLAN.md](PLAN.md)** is the vision and the architecture. Its v0 Decisions Log in §16 is
  platform data now (idea d805fd8b): every entry was imported into the decision store keeping its
  own number, so when a doc here cites "#24" or "log #66", the place to look is the rendered
  `decisions.md` in this project's home, or `h9k decide list` from anywhere.
- **[TASK-MODEL.md](TASK-MODEL.md)** is the domain reference: event streams, aggregates,
  projections, the state machines, and the type discipline.
- **[AGENTS.md](AGENTS.md)** is the contributor and agent guide: what the project is, the
  build/test/run commands, the coding standards and the CLI command standards, kept short so a
  dispatched session's context stays cheap. Its git rules and its working agreements are decisions
  in the store, and the two sections point there.
  `CLAUDE.md` defers to it so every agent runtime shares one source of truth.
- **[ORCHESTRATOR-WINDOW.md](ORCHESTRATOR-WINDOW.md)** is the orchestrator-window role an
  interactive session takes on in this repo — the review rhythm, the recovery levers, and the
  needs-you relay. A headless dispatched session never loads it; `CLAUDE.md` points an interactive
  one at it instead.
- **[SLICE-1.md](SLICE-1.md)** is the current build breakdown and its acceptance criteria.
- **[HALL9K-P2P-DESIGN.md](HALL9K-P2P-DESIGN.md)** is the peer-to-peer layer: identity,
  discovery, NAT traversal. The network half (mDNS, hole punching, a relay, QUIC) is design only;
  the identity half shipped instead, over the existing git ledger rather than this document's own
  transport.
- **[backlog/](backlog/)** is the dogfood-era archive: one file per pre-cutover piece of work. The
  numbered ones carry an objective and acceptance criteria in the frontmatter `h9k task add --file`
  reads; the `IDEA-` notes beside them are earlier-stage prose. [docs/scope.md](docs/scope.md)
  still points into it wherever a designed-but-unbuilt item traces back to one of these files; new
  work is captured with `h9k idea add` / `h9k task add` and renders into the project home instead
  (backlog 48).

---

## Scope, briefly

**Working today:** the whole dispatch pipeline (draft, publish, queue, claim, worktree, detached
agent, verification gates, two-lens pre-PR review, pull request, closeout monitoring, merge
observation); the task dependency graph with context routing along its edges; ideas fanning out
into any number of tasks, with promotion surviving as sugar over one-and-done; GitHub issue and
Jira card adoption; per-project and per-owner settings; failed-task recovery; the attention pane;
a pull request requesting the install's own GitHub login for review starting a `pr-review` task
automatically; and, across an owner's fleet of nodes and a project's team of members, identity (a
signing key per node, an owner root, vouching, membership roles), invites, node-to-node messaging,
event replication so every node's store stays current, and cross-node task holding (`h9k task
take`, `HeldElsewhere`), all carried over the project's own git remote rather than a server.

**Designed but not built:** the mid-run question loop (`h9k ask` / `h9k answer`, Slice 2: the
events are on the stream and the commands are not, so an agent that needs a decision today makes
the most reasonable call and records the assumption); `h9k watch --notify`; a Linux systemd
autostart unit; node discovery and gossip (the network layer under the peer-to-peer design, mDNS
and NAT traversal, distinct from the identity and replication that already ship over the git
ledger); formal triage and discovery flows.

**Deliberately not doing:** hosted SaaS, a kanban UI, two-way content sync with Jira or GitHub,
bulk backlog mirroring, and merging your pull requests by default.

[docs/scope.md](docs/scope.md) has the full inventory with backlog pointers.

---

## Contributing

Hall9k takes contributions issues first: open an issue, and wait for it to be labelled
`help wanted` before you open a pull request. [CONTRIBUTING.md](CONTRIBUTING.md) covers how to
build, test, and sign off your commits. Agents working in this repository read
[AGENTS.md](AGENTS.md) instead; it is their contract.

## Security

Please report security problems privately through the repository's Security tab, never in a
public issue. [SECURITY.md](SECURITY.md) says what is in scope and what to expect.

## License

Hall9k is licensed under the [Apache License 2.0](LICENSE). Release archives include the
licenses of the components bundled with them.
