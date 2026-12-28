# Operations

Running Hall9k: the daemon's lifecycle, where things live, what to configure, what `needs you`
means, and how to get out of trouble.

- [Installing on a bare machine](#installing-on-a-bare-machine)
- [The daemon lifecycle](#the-daemon-lifecycle)
- [Postgres](#postgres)
- [What lands on disk](#what-lands-on-disk)
- [Configuration](#configuration)
- [What "needs you" means](#what-needs-you-means)
- [Taking the wheel](#taking-the-wheel)
- [Working a task interactively](#working-a-task-interactively)
- [A deliberate human kick-off](#a-deliberate-human-kick-off)
- [The recovery levers](#the-recovery-levers)
- [Reading a run](#reading-a-run)
- [Known operational gaps](#known-operational-gaps)

---

## Installing on a bare machine

A tagged commit on `main` becomes a GitHub release carrying `h9k` and `h9kd` binaries for macOS
arm64, Windows x64, Windows ARM64, Linux x64, and Linux ARM64 (`.github/workflows/release.yml`, backlog 42) — built alongside
`ci.yml` rather than replacing it, and only on a version tag. A machine with no repo checkout and
no .NET SDK bootstraps from that release directly; see [docs/INSTALL.md](INSTALL.md) for the full
walkthrough (it is written to be followed by an AI agent as much as by a human) and the
[README's Install section](../README.md#install) for the one-liners.

**Every archive carries its own license notices.** Each release archive holds `LICENSE`, `NOTICE`, and a
generated `THIRD-PARTY-NOTICES.txt` at its top level, because the archives redistribute the .NET runtime
and every NuGet dependency. `release.yml` generates the third-party file from the published `h9k.deps.json`
and `h9kd.deps.json` with `scripts/generate-third-party-notices.cs`, which reads each restored package's
nuspec for its SPDX license and copyright, includes the package's own license file (or the standard text
under `scripts/license-texts/`, with the package's authors standing in when it declares no copyright), and reproduces every notices file the packages and runtime packs ship. The
script fails the release when any listed package's license cannot be determined; a new license family means
adding its text to `scripts/license-texts/`. To run it locally after a self-contained publish:
`dotnet run scripts/generate-third-party-notices.cs -- <publish-dir>`.

**Tags publish as pre-releases, and clearing one is what releases it.** Every tag
`release.yml` publishes is a GitHub pre-release. A release reaches `h9k update` and the bootstrap
scripts only once it is cleared, with the plain GitHub CLI command:

```bash
gh release edit vX.Y.Z --prerelease=false --latest
```

Until then GitHub's "latest release" does not move, and that is all a tag-less
`gh release download` (the bootstrap scripts) and `h9k update` on its default channel ever see.
A node can opt in to every published release, cleared or not, with
`h9k config set --release-channel all` (`h9k config show` prints the current channel; the
default is `cleared`). On the `all` channel the release with the highest version wins, not the
newest one created. The setting is read at each lookup, so it needs no daemon restart. A missing
or unreadable config file, or a channel value that is neither word, falls back to `cleared` with a
one-line warning. Either way, `h9k update` installs a release only once this platform's archive and
`checksums.txt` are both attached to it, and says so when they are not.

**The daemon tells you when a newer release exists, and never installs it.** Each node's daemon runs
the same lookup about a minute after it starts and then every six hours
(`h9k config set --release-check-interval-hours <n>`, whole hours, from 1 to 8760; `h9k config show`
prints it; the new value governs the wait after the check in progress, with no daemon restart). It
sees whatever the node's release channel sees, so on the default `cleared` channel nothing is
announced until a release is cleared. When it finds a release newer than the version the daemon
runs, it records a node-scoped event on the node's own stream (never replicated) and the news
reaches you three ways:

- **The orchestrator feed** carries one plain line per notice, in every project the node reads and
  at every feed level (Actionable is the narrowest band), but never as an urgent item:
  `hall9k 0.13.1 is available (this node runs 0.13.0); h9k update --restart installs it`. A notice
  is announced at the next check after a release appears, repeated as `is still available` on the
  first check at least 24 hours after the last notice while the node is behind, and restarted
  whenever a still newer release appears. A daemon restart neither repeats a notice nor resets that
  clock. A window is shown a notice only while the notice's tag is newer than the version the
  reader itself runs (the courier's, or `h9k orchestrator feed`'s), so one that drains after an
  update is never told to install what it already runs.
- **`h9k status`** prints a line like the feed's every time it runs while this CLI is older than the
  release the daemon last noticed, with no network call and no daily limit. It names
  `h9k update --restart` when a daemon is running (a booting one counts) and plain `h9k update` when
  none is, because a stopped daemon is deliberate on some nodes.
- **`h9k doctor`** runs the lookup live and reports one of: current (a newer tag whose assets are
  still uploading reads as current, with a note), a newer release available (naming the same two
  commands by the same rule), or could not check, with the reason.

A lookup that fails (`gh` missing or signed out, a timeout, unreadable output, a platform with no
release build) records nothing and logs one warning per run of failures, not one per check.

The mechanism, in short:

- The bootstrap scripts (`scripts/install.sh`, `scripts/install.ps1`) fetch the latest release
  for the current platform via `gh` (the latest cleared release, per above), **verify its checksum** against the release's own
  `checksums.txt`, **ask consent**, unpack it, and run the release's own
  `h9k install --from-release <payload>` — the same idempotent publish-and-refresh
  `h9k install` has always done (Decisions Log #31), just fed from a downloaded, checksum-verified
  archive instead of a local `dotnet publish`. `--from-release` also carries the canonical skill
  set bundled into the release payload, published to `~/.hall9k/skills` the same way `--repo`
  publishes from a checkout's `.claude/skills`.
- The scripts finish by running `h9k doctor`, so a fresh machine ends setup knowing what still
  needs attention (almost always: a Postgres connection string — see [Postgres](#postgres) below)
  rather than declaring victory silently.
- **`h9k update`** is the one-command path for a machine that already has `h9k`: it fetches the
  latest release for the platform via `gh` (cleared, unless the node's channel is `all`), verifies its artifact attestation (pinned to the
  resolved tag and to the release workflow) and then the checksum, refusing to install an archive
  that fails either check, republishes binaries and the skill set through the same
  `--from-release` finish, and offers to restart onto the fresh binaries whether or not a daemon
  was already running — no repo checkout, no .NET SDK, on the machine that runs it. `gh` must be
  2.68.0 or newer for the attestation verification's flags. A CLI call made between the
  republished binary and that restart fails
  once against a schema the new binary reads as stale, with the doctor's own message pointing at
  `h9k doctor --yes`; taking the restart offer clears it, because the restart runs
  `h9k doctor --yes` itself between the stop and the start, even on a node whose daemon was
  already stopped (see [How `--restart` restarts](#the-daemon-lifecycle)).
- Installing this way registers no background service and no autostart, exactly as a local
  `h9k install` does (Decisions Log #31, S1-12).

**Platform note.** Release binaries are self-contained (no .NET runtime needed on the target
machine) for all five platforms. The daemon lifecycle (`h9k daemon start|stop|status`) runs on
macOS, Windows, and Linux; `h9k daemon autostart enable|disable` runs on macOS and Windows (a
Linux systemd user unit is unbuilt) — see [The daemon lifecycle](#the-daemon-lifecycle) below for
what each platform's mechanism is.

## The daemon lifecycle

The daemon's lifecycle belongs to the CLI. `h9k install` (or, on a machine fed by a release
instead of a repo checkout, `h9k update` — see [Installing on a bare machine](#installing-on-a-bare-machine))
registers no background service and no login item; start-at-login is a separate opt-in that
nothing else implies.

```bash
h9k daemon start      # launches h9kd detached from this terminal; survives shell exit
h9k daemon stop       # graceful: in-flight event appends finish
h9k daemon status     # running or not, pid, uptime, autostart posture, recent log lines
```

**On Windows the daemon runs on a desktop of its own.** `h9k daemon start` and the logon autostart task
both create a desktop in `WinSta0` for `h9kd`, never switch to it, and start `h9kd` there with a new
console whose window is visible on that desktop, so every process it starts inherits both. Without it,
git children of the daemon leak kernel access tokens while a Remote Desktop session is connected. You
never see the window. The cost is that a child which shows UI on that desktop waits for a click nobody
can give, so `h9kd` sets `GCM_INTERACTIVE=never` (unless you set it) and a git call to a remote with no
stored credential fails within seconds with a message naming the credential helper rather than hanging. From a session whose window station is not `WinSta0` (an OpenSSH session, or a scheduled task set to run whether or not you are logged on) there is no visible desktop to avoid, so `h9kd` starts there with a windowless console as before.

**A daemon can be starting, not just running or not.** `h9k daemon start` waits up to 20s for the
daemon's pid file to land before concluding the launch is still starting — earlier output (a log
rotation notice, a database reachability prompt, an autostart routing line) can print before that
wait even begins; on a machine where that first-boot cost
(assembly resolution and JIT for the entry point, before the daemon ever reaches its own
single-instance guard) runs past that wait — observed up to ~15s on one real Windows machine —
`h9k daemon start` and `h9k daemon status` both report a third, yellow **starting** state instead
of misreading the still-booting launch as down and inviting a second spawn into the first one's
singleton lock. The `h9k daemon start` that hits that 20s wait returns exit code 0 (not an error —
the launch is still in flight); a second `h9k daemon start` run while the state is still starting
instead refuses outright, with exit code 69, rather than risk racing a guard that hasn't been
observed to run yet. `h9k daemon stop` run during this window finds no pid to signal, reports
"not running" — it cannot confirm a launch back down that it never observed up — but it does
clear the marker: an explicit stop is the operator's own call that the spawn the marker describes
is done with, whether it is still genuinely booting or already died before ever writing a pid
file, so `h9k daemon start` no longer refuses the next launch as "already starting" for the rest of
the window. Short of that explicit stop, the starting state clears itself only two ways: the
daemon's pid file lands, or the marker ages past its own 60s grace period with no pid file ever
appearing, whichever comes first.

**A stopped daemon costs latency, never correctness.** Commands still land in Postgres while it
is down, and startup catches up on everything that happened meanwhile, in a fixed order: adopt
live runs, sweep expired leases, then claim new work. It says what it caught up on, both to the
terminal and in the log. `h9k daemon start` first prints an `h9kd started` line with the pid and
the log path, then waits up to thirty seconds for the daemon's catch-up line and prints it. If the
line has not landed by then (Postgres still coming up is the usual reason) it prints `Still
catching up` instead and returns, the line lands in the log when it arrives, and `h9k daemon status`
shows progress; a daemon that dies during startup is reported as such, with the log's failure line.

```
Catch-up complete — adopted 1 run(s), failed 0 orphaned run(s), requeued 0 expired
lease(s); closeout sweep inspected 0 pull request(s) and observed 0 merge(s)
```

The catch-up itself is the start of the dispatch loop, after it has brought older projections up
to date: it adopts live runs, sweeps expired leases, runs one closeout sweep at once rather than
waiting for that monitor's first tick, and only then starts claiming. If the closeout sweep cannot
reach `gh` or the network, which is common right after a wake or a boot, the line says the sweep
failed and that the monitor retries on its normal cadence.

**Stopping the daemon does not stop the agents.** They are detached processes by design, so they
keep working and the next start adopts them. `h9k daemon stop` says so. A live verification gate
is the exception: adoption ends its orphaned process tree and re-runs the gate from the start
rather than reattaching to it, so `h9k daemon stop` also warns by name (run, task, gate, pid)
whenever something it is about to stop would orphan one this way, still stopping regardless — a
human running `stop` has already made that call. `h9k update --restart` and
`h9k install --restart` make the opposite call by default, but only when a daemon is actually
running to begin with: they wait for a live gate to finish on its own, up to thirty minutes,
printing what they are waiting on, before stopping the daemon; `--now` restarts at once instead,
the same as a plain `h9k daemon stop` would. On a node whose daemon was already stopped there is
no daemon left supervising a gate for the wait to protect, so it is skipped the same as `--now` —
the restart runs straight through to the doctor step and the daemon start.

**After a host restart, a run found mid-gate or mid-review stops for a person.** Adoption compares
the host's boot time, read from the record the operating system keeps, with when the run's current
stage began. If the host started later, a run found in verification or in its review loop does not
re-run its gate, review pass, or fix session: it fails with a reason naming the interrupted stage
(the gate's name when one was running) and the restart, and its task waits for a person. The run
may be what took the host down, and re-running it unattended could do so again on every boot.
`h9k task retry` resumes its branch once it is safe to. If the boot time cannot be read, adoption
assumes the worst and stops the run the same way, saying so. A daemon restart on a host that stayed
up, or that only slept, adopts exactly as described above, and a parked or held run keeps its park
or hold either way. So does a run that was only waiting, whether for the operator to accept its gate
set or for the node's host-coupled gate slot: nothing of its own was running, so it goes back to
waiting. A run whose agent session died with the host fails on adoption as it always
has, with a reason that says the host restarted.

**How `--restart` restarts.** The process running `h9k update --restart` (and
`h9k install --restart`, the same finish path) is the *old* binary, and it keeps executing its own
code after the new files land at the old paths. So the restart is split across the swap, and the
split matters:

- **Before the swap**, in the old binary: the live-gate wait above, when there was a daemon
  running to begin with. That is the only moment it can actually read the store, since the binary
  and the schema it was built for still match. `--now` skips it exactly as before, and so does a
  node whose daemon was already stopped.
- **After the swap**, in a child process of the newly installed `h9k`, in this order:
  `h9k daemon stop`, then `h9k doctor --yes --no-configure`, then `h9k daemon start`, whether or
  not a daemon was running before the swap — on a node whose daemon was already stopped, the stop
  step is a no-op (`h9k daemon stop` exits 0 when nothing is running) and the doctor and start
  steps are what actually finish the migration. The old process does nothing in those three steps
  but launch them and relay the exit code. The doctor step is what brings a stale store schema
  current between the stop and the start, so an update that carries a schema change ends with the
  new daemon running on a current schema rather than with a stack trace (see
  [the doctor check](#the-doctor-check)). Because it is `--yes`, it will
  **start a stopped `hall9k-postgres` container without asking** — inside `--restart` that is
  deliberate: the restart cannot repair a schema it cannot reach.

  `--no-configure` is the limit on that. A plain `h9k doctor --yes` with **nothing** configured
  will record Hall9k's default connection string in the platform config file, and a restart may
  not make that call: nothing resolving in the shell that ran the update is not evidence that
  nothing is configured, since the daemon being restarted may have been started from a shell
  carrying `HALL9K_CONNECTION_STRING`, or under a `.hall9k-connection` file somewhere this process
  never walked past — and a default written now outranks both from then on. That is the same
  reason `h9k update` never makes install's own first-time write of that default (Decisions
  Log #118). So on a machine where nothing resolves, the restart stops at the doctor step, names
  it, and leaves `h9k daemon start` to you once you have pointed the shell at the right database.
  Everything `--yes` does for an address that **is** configured is unaffected.

The point of no return is the stop signal the first child sends. A failure before it (the gate
wait, the swap, launching the child at all) leaves the old daemon running and says so; a failure
after it names the step that failed and lists only the steps that never started, so finishing by
hand does not mean re-running work that already succeeded. Either way the command exits non-zero.

On Windows, `stop` has no SIGTERM to send an arbitrary process, so it asks gracefully instead: it
writes a small stop-request file the running `h9kd` polls for and honors itself
(`WindowsStopRequestWatcher`) — same effect, in-flight event appends finish either way, just a
different way of asking.

**The daemon also runs the sweeps that keep a fleet and a team in step**, alongside dispatch and
closeout, and none of them needs a human to start it. The **message sweep** pushes this node's own
outbox to the project's remote and reads every other node's it is entitled to, on a jittered cadence
of 15 to 25 seconds while there is something to send or read and 30 to 45 when idle (the four
`--message-poll-*` settings below); it is also what applies replicated events, answers and sends
catch-up asks, and asks each of this owner's own fleet siblings once for everything it holds of a
project (the reconcile). A companion watch on the inbox answers the cooperative take requests other
nodes send, under the project's take policy. The **invite sweep**, every twenty seconds by default
(`Hall9k__InviteSweepPollInterval`), matches a newcomer's proof against the invites this node minted and vouches the newcomer in, then
marks the invite spent. If the daemon is down they simply run late: nothing is lost, and a message
is sent or an invite honored on the first sweep after `h9k daemon start`.

Everything the daemon runs is a loop of its own, and each takes its cadence from a daemon option
you can read in the [Configuration](#configuration) tables. None of them needs a human to start it,
and each simply runs late while the daemon is down:

| Loop | What it does | Cadence |
|---|---|---|
| Dispatch | Resumes stranded review and closeout pipelines, adopts `h9k task start` sessions, sweeps expired leases, re-evaluates blocked tasks, claims eligible work, and launches it | `Hall9k__PollInterval`, 5s, woken sooner by a database doorbell |
| Lease heartbeat | Refreshes the leases of the runs this node holds | `Hall9k__HeartbeatInterval`, 15s |
| Closeout monitor | Polls every open pull request this node opened and acts on what it finds | `Hall9k__PullRequestPollInterval`, 3m, backing off up to `Hall9k__PullRequestPollBackoffMaxInterval` |
| Auto-pr-review monitor | Asks `gh` which pull requests now request this install's own login as a reviewer | `Hall9k__AutoPrReviewPollInterval`, 3m, with its own backoff |
| Token-budget retry | Retries runs parked on token-budget exhaustion | `Hall9k__TokenBudgetRetryInterval`, 1h |
| Launch-hold probe | While a node-wide launch hold stands, relaunches the oldest held run to see whether launching works again | `Hall9k__PollInterval`, with a backoff from `Hall9k__SessionErrorRetryBackoff` up to `Hall9k__LaunchHoldProbeBackoffMaxInterval` |
| Takeover watch | Stops a live run that a forced takeover elsewhere has superseded | `Hall9k__PollInterval` |
| Spike budget watch | Ends a spike run that has passed its wall-clock or token budget | `Hall9k__PollInterval` |
| Claim-request watch | Answers the cooperative take requests other nodes send, under the project's take policy | `Hall9k__PollInterval` |
| Card publication | Runs the publication sessions that `h9k task push-to-jira` and a project's `jira` backlog policy request | `Hall9k__CardPublicationPollInterval`, 30s, woken sooner by a doorbell |
| Jira write retry | Retries a Jira write that is stuck on a rejected credential | `Hall9k__JiraWriteRetryInterval`, 5m |
| Project home render | Re-renders `task.md` and `idea.md` in every project home, and moves finished tasks into `tasks/_archive/` | `Hall9k__ProjectHomeRenderPollInterval`, 20s, woken sooner by a doorbell |
| Project purge | Carries out an archived project's purge once its 24-hour grace period has passed | `Hall9k__ProjectPurgeSweepPollInterval`, 15m |
| Message sweep | Pushes this node's outbox, reads the others', applies replicated events, and answers and sends catch-up asks | The four `--message-poll-*` settings, jittered |
| Invite sweep | Matches a newcomer's proof against the invites this node minted | `Hall9k__InviteSweepPollInterval`, 20s |
| Prompt-addenda sweep | Pushes new prompt addenda to the ledger and rewrites each builder's addendum file on disk | `Hall9k__PromptAddendaSweepPollInterval`, 30s |
| Orchestrator presence sweep | Records the registered orchestrator windows of this node that have gone away | `Hall9k__OrchestratorPresenceSweepPollInterval`, 15s |
| Courier sweep | Spawns the feed courier for a project whose feed has undrained items and whose window is live | `Hall9k__CourierSweepPollInterval`, 10s |
| Run-skill sweep | Answers a run-skill discovery request and pushes a newly recorded run skill to the ledger | `Hall9k__RunSkillSweepPollInterval`, 60s |
| Local-launch sweep | Brings down a reviewer's local launch when its task closes out, its worktree is released, or its process dies | `Hall9k__LocalLaunchSweepPollInterval`, 20s |
| Log rotation | Keeps `h9kd.log` inside its size budget by copying it aside to `h9kd.log.1` and truncating it in place | Every five minutes, fixed |
| Stop-request watch (Windows only) | Honors the stop-request file that `h9k daemon stop` writes | Every 250 milliseconds, fixed |

Start-at-login works on macOS (a launchd LaunchAgent) and Windows (a Task Scheduler logon task):

```bash
h9k daemon autostart enable
h9k daemon autostart disable
```

`enable` snapshots the enabling shell's `PATH` (plus whichever of `HALL9K_HOME`,
`HALL9K_CONNECTION_STRING`, and `HALL9K_CLAUDE_PATH` are actually set) into the registration, because the service manager starts from its own minimal environment
(or, on Windows, from none of its own at all) and the daemon resolves `claude`, `gh`, and `git`
through `PATH`. It reports any of those three that the captured environment cannot resolve, at
enable time, where you can still fix it. Move a tool afterwards and you re-run `enable`. Only
variables that are genuinely set are recorded; an unset one stays unset rather than being filled
in with a plausible default — **except `HALL9K_CONNECTION_STRING` on Windows**, which is
deliberately never carried into the registration even when the enabling shell has it set: unlike
`PATH` or `HALL9K_CLAUDE_PATH`, the connection string already has a durable home once an install
reaches this point (the platform config file, which `h9k install` or `h9k doctor`'s start-offer
writes to when nothing was configured yet), and embedding it in the launch script would only add
a second, weaker plaintext copy on disk. `enable` warns at the time you'd still be able to fix it
whenever the shell has the variable set but the platform config file's own value does not
currently answer — whether because `config.json` names no connection string at all, or because it
names one that just isn't reachable right now. The two cases differ in whether `h9k doctor` can
help. When `config.json` has no connection string of its own, doctor will not fix this for you:
your shell already resolves a connection string from the variable, so doctor reports healthy and
never touches `config.json` — add `{"connectionString": "…"}` to `~/.hall9k/config.json` by hand
instead. When `config.json` does name a connection string but it isn't answering right now,
whether `h9k doctor --yes` helps depends on what the variable names: doctor probes the variable's
target, not `config.json`'s, so it fixes this only when the two happen to name the same
unreachable Postgres — naming something else leaves `config.json` untouched either way, and the
remedy is the same hand-edit: bring up whatever `config.json` names, or point it at a Postgres
that already answers. On Windows the captured
variables travel as `set` prefixes scoped to the one `cmd.exe` invocation that then runs `h9kd`,
never as a registry mutation — nothing outside that one task is touched.

A launchd- or Task-Scheduler-owned daemon restarts after a crash but never after a clean stop
(`RestartOnFailure` on Windows mirrors launchd's `KeepAlive SuccessfulExit=false`), so stopped
means stopped either way — but the two platforms get there differently. On macOS, `h9k daemon
stop` routes through launchd itself (`launchctl bootout`), unloading the job so its restart
policy cannot resurrect the daemon you just killed. Task Scheduler has no equivalent per-job stop
verb, so on Windows `h9k daemon stop` sends the same graceful stop-request file the non-autostart
path always uses; the task registration itself is untouched and stays `Ready` until the next
logon. Windows registers the task at `\Hall9k\h9kd` in Task Scheduler's own library — never a
Windows service, which would run as a different identity and lose your Claude Code, git, and `gh`
credentials (Decisions Log #3).

## Postgres

Hall9k requires a Postgres connection string and takes no position on where Postgres runs
(Decisions Log #57). Nothing is *started* at install time — no prompt, no provisioning — and
`h9k doctor` is what teaches the fix and offers to run it, at the moment you can act on it
(Decisions Log #58). The one thing install does write is the connection string itself, and only
when nothing resolves yet anywhere in the precedence chain below: the compose file it just wrote
fully determines what that string has to be, so recording it is not a guess, and it is never
written over a value that already resolves (Decisions Log #118). It also skips the write when
something is already listening on `127.0.0.1:5432`, because a native Postgres of your own is a
supported deployment, and writing install's compose credentials against it would turn doctor's
honest "something is already listening" diagnosis into a manufactured authentication failure. You
get a line saying the machine was left unconfigured for that reason; run `h9k doctor` to see what
is listening, or set `HALL9K_CONNECTION_STRING` (or `~/.hall9k/config.json`) to your own server
yourself.

### The doctor check

```bash
h9k doctor
```

Running `h9k doctor` itself checks the tools a registered project needs are actually on `PATH`
first: `git` always, and `gh` when any registered project's remote is GitHub (the same facts the
generated project `AGENTS.md` lists under "Tools this project needs"). A present tool is reported
quietly; a missing one is taught the install (and, for `gh`, the login) fix rather than left to
fail raw the next time something actually needs it. Deciding whether `gh` is one of those tools
reads registered projects straight off Postgres when a connection string resolves and the
database is reachable with its schema already there; it needs no daemon for that read, only a
direct connection. When it cannot get that far (no connection string configured, an unreachable
database, or a broken platform config file), it degrades to the git-only check and reports `gh`'s
own requirement as unconfirmed rather than guessing, so this still runs, and still says something
useful, even when the database questions below cannot get past the first one.

Next comes a release section, which needs no database and no daemon either. It runs the same live
lookup the daemon runs and reports one of three things: this node is current, a newer release is
available (naming `h9k update --restart` when a daemon is running and plain `h9k update` when none is),
or the check could not be made, with the reason. Because it is a network call, it is skipped under
`--no-configure`, which is the form `h9k update --restart` and `h9k install --restart` run between the
daemon's stop and its start; a lookup there would only lengthen the time the daemon is down.

Then, four questions, answered in order, stopping at the first one that fails (Decisions Log #73,
#74):

1. **Is a connection string configured at all?** If not, that is the entire answer.
2. **Is it reachable?** "Nothing is listening" and "reached it, credentials rejected" are named
   separately — completely different fixes.
3. **Is the schema there, and is it current?** Marten creates missing tables on first use, so a
   schema not there yet is mostly an offer: *shall I set that up now?* A schema that is there but
   predates this build (event stamping, PLAN.md §16 #192, the first schema change to alter an
   existing table rather than only add one) is a different answer: `AutoCreate.CreateOnly` — every
   ordinary store this platform opens with — refuses outright to alter an object already there, so
   an upgraded install whose schema predates that change fails every database-touching command
   with `SchemaMigrationException` until the schema is brought current, pointing at `h9k doctor
   --yes`. `h9kd` itself also repairs its own schema unconditionally, no prompt, the moment it
   starts — the path an OS autostart manager takes after a reboot, bypassing the doctor check
   entirely — so restarting the daemon (`h9k daemon start`, or `h9k update`/`h9k install`'s own
   restart offer) fixes a stale schema as a side effect even without running `h9k doctor --yes`
   first. `h9k update --restart` and `h9k install --restart` go further and run
   `h9k doctor --yes --no-configure` themselves, between the stop and the start, so the repair is
   reported rather than silent and the daemon comes up on a schema that is already current; the
   hand order those two automate, `h9k daemon stop`, then `h9k doctor --yes`, then
   `h9k daemon start`, is still the fallback when a restart fails partway through.
4. **Only if nothing was configured** — what is available: a running container runtime, a native
   Postgres already on 5432, a **stopped** `hall9k-postgres` container from a previous session
   ("your database exists, it is just not running"), or — the nicest possible finding — a
   `hall9k-postgres` container already **running** and answering, where there is nothing to
   start at all, only something to point at.

These four database questions also run automatically on their own, without the tool check above:
the first command that needs a database and cannot reach one runs them instead of failing raw,
and `h9k daemon start` runs them before spawning the daemon process at all.

When the check finds Postgres not running but a container runtime available, it offers to start
it; when `hall9k-postgres` is already running and answering, there is nothing left to start, so
the offer instead is to record the connection string that points at it. Either way it is
offer-never-force, the same shape as the queue prompt at publish, and it offers to
create the schema the same way once it can reach a server that does not have one yet. A
non-interactive invocation (a script, a dispatched agent) with nobody there to answer names the
skipped prompt and the flag that would have answered it, `h9k doctor --yes`, rather than falling
through to generic advice. Pass `--yes` for exactly that: it starts Hall9k's own Postgres via the
generated compose file and creates the schema without asking, so a fresh release install reaches
a passing doctor in one command after the installer (`h9k doctor --yes`, then a plain
`h9k daemon start`). The boundary is Docker itself: if the container runtime is not running, the
check names that and stops even with `--yes` — starting Docker Desktop is a machine-level action
and always yours.

The check runs a raw Npgsql connection attempt, never a Wolverine host, so it survives the
thin-CLI rule even run before every database-touching command. It lives in the CLI rather than
the daemon for exactly that reason — it has to work while the daemon is down.

### Network exposure

`hall9k-postgres` publishes port 5432 on `127.0.0.1` only (`"127.0.0.1:5432:5432"` in the compose
file), never on every interface, and there is no durable way to widen that. Every `h9k install`
and `h9k update` rewrites `~/.hall9k/postgres/docker-compose.yml` from the binary's own shipped
copy, and `h9k doctor` rewrites it right before it composes from it (the recreate described below, or
the start offer for a container that does not exist yet), so a hand-edited port line there is lost
the next time any of those run; and every one of them names
that file explicitly with `docker compose -f ...`, which (unlike a bare `docker compose up` run
from the file's own directory) never merges in a sibling `docker-compose.override.yml` either. The
port-binding check on its own writes nothing until it is about to recreate. If you need this database reachable from
another machine, run Postgres on that machine yourself (see [The doctor check](#the-doctor-check)
above for the install commands, and [Postgres on another host](#postgres-on-another-host) below)
and point `HALL9K_CONNECTION_STRING` (or `~/.hall9k/config.json`) at it; that connection string is
unaffected by anything in this section.

`h9k install`, `h9k update`, and `h9k doctor` all also check the *running* container's own
binding, not just the compose file: a container created by an older, wider-binding compose file
keeps that binding until it is recreated, since Docker only reads the port line again at creation.
Finding one bound to anything but `127.0.0.1`, `h9k doctor --yes` rewrites the compose file and
recreates the container onto its existing data volume with
`docker compose -f ~/.hall9k/postgres/docker-compose.yml up -d`, then waits for
Postgres to accept connections before reporting success, but only when the container mounts
exactly the pinned `hall9k-pgdata` volume, was itself created from that same compose file, and no
daemon is running (a live connection would be caught mid-swap). A stopped drifted container is
recreated the same way, never plainly `docker start`ed: that would only bring the old, wider
binding back, since Docker never rereads the port mapping outside of creation, so this same
guard blocks the plain start offer too, whether it is reached from `h9k doctor` or from
`h9k daemon start` directly.

Any other case is left alone, and the check names which guard actually failed:

- A container mounting a volume other than the pinned `hall9k-pgdata`, or created from a compose
  file other than this install's own (a label that is not a full path on this platform counts as
  another file), is never recreated automatically, and the hand commands
  below are not printed for it either: running this compose file's `up -d` against it could create
  a fresh, empty `hall9k-pgdata` volume alongside real data sitting under a different name, or
  collide with a different install's own container of the same name. See Provisioning below to
  migrate the volume forward by hand first, then run `h9k doctor` again.
- Once the volume and the compose file both match, the only thing left blocking an automatic
  recreate is `--yes` not being given, or a daemon still running. There, the check prints the
  exact commands to recreate it by hand instead: `h9k daemon stop`, `h9k doctor --yes`, then
  `h9k daemon start`. It prints `h9k doctor --yes` rather than the `docker compose` command so a
  hand recreate always goes through the path that writes the compose file first.

A plain `h9k install` or `h9k update`, restarting or not, runs this same check too, but never
recreates anything itself (nothing here ever passes `--yes` on an operator's behalf): it only
reports the drift and, once the volume and compose file both match, prints the hand commands
above.

#### Postgres on another host

A node whose connection string (`HALL9K_CONNECTION_STRING`, or `connectionString` in
`~/.hall9k/config.json`) names any Postgres other than hall9k's own container at `127.0.0.1:5432`
is left alone by `h9k doctor`, `h9k install`, and `h9k update`: the port-binding check makes no
`docker` call and writes nothing, and says so. It makes no `docker` call because on a machine whose
docker reaches another machine's engine, the name `hall9k-postgres` may be that machine's
container. hall9k never rebinds or rotates a database it did not create. If that database still
uses hall9k's shipped default password, the same message says
so, and the rotation is yours to do by hand:

- Bind that Postgres to the address the node actually uses, not `0.0.0.0`, so it is not open to
  every network the machine is on.
- Rotate the password with `ALTER ROLE` over the container's local socket, for example
  `docker exec -i hall9k-postgres psql -U postgres -c "ALTER ROLE postgres WITH PASSWORD '<new>'"`
  on the machine that runs it.
- Update `connectionString` in `config.json` to match. Stop the daemon first (`h9k daemon stop`)
  and start it after (`h9k daemon start`), since a running daemon keeps the old string.

A Postgres published on one specific address, the binding the first bullet recommends, can only
start once that address exists. A Parallels Shared-network address such as `10.211.55.2` exists only
once Parallels has brought up its Shared network, so after a reboot in which Docker starts first, that
container cannot bind. Docker's documented rule is that [a restart policy only takes effect after a
container starts successfully](https://docs.docker.com/engine/containers/start-containers-automatically/),
so the container is not expected to be retried once the address appears. The fix is to start whatever
brings that address up (Parallels and its virtual machine in the example), then run
`docker start <container>` on that machine. This is Docker's documented behavior, not a failure anyone
has observed.

If this node's `docker` talks to another machine's engine (`DOCKER_HOST`, or a Docker context,
set to an `ssh://` or `tcp://` address), the node's own compose file names that machine's
`hall9k-postgres`. Never run `docker compose` from that file there: it would recreate the other
machine's live database.

**Verifying a recreate by hand** (there is no automated test for this: composing the real
container would fight a developer's own live one for its name and its port):

```bash
docker port hall9k-postgres        # expect exactly "5432/tcp -> 127.0.0.1:5432"
docker inspect hall9k-postgres --format '{{range .Mounts}}{{.Name}}{{"\n"}}{{end}}'  # unchanged: hall9k-pgdata
```

Then confirm nothing is listening on every interface: `lsof -nP -iTCP:5432 -sTCP:LISTEN` on macOS,
`Get-NetTCPConnection -LocalPort 5432 -State Listen` on Windows (neither should show a `0.0.0.0`,
`*`, or `::` entry, only `127.0.0.1`). The daemon needs no reconfiguration either way: its
connection string names `127.0.0.1` directly (task 2f9bc330), the exact address the recreated
container still answers on — never `localhost`, which on a node where that name resolves to `::1`
first would refuse before falling back, since the container never publishes on `::1` at all.

### Password

Every installed machine gets its own Postgres password: 32 CSPRNG bytes rendered as 64 lowercase
hex characters, generated by `h9k install` (or the doctor's start-offer, on a machine that never
ran install) and recorded in two places that stay in sync — double-quoted in
`~/.hall9k/postgres/docker-compose.yml`, and in the connection string in `~/.hall9k/config.json`.
The compose file is the password's durable record. `h9k install` and `h9k update` rewrite it on
every run. `h9k doctor` rewrites it right before it composes from it (recreating a container, or
offering to start one that does not exist), and when it migrates the password; the port-binding
check alone never touches it. Every rewrite reads the existing file back and keeps whatever
password is already there rather than generating a new one, since `POSTGRES_PASSWORD` only applies
at `initdb` and a rewrite can never roll a running container's actual password forward on its own.

An install from before this existed shipped the same public password (`hall9k`) on every machine.
The first `h9k doctor --yes` that runs with the daemon stopped — the `--restart` hand-off of
`h9k update`/`h9k install` is exactly that moment — migrates it automatically, over the doctor's
own reachable connection, in one transaction: `ALTER ROLE postgres` with a precomputed
SCRAM-SHA-256 verifier (never a cleartext literal, so the generated password never reaches the
server's own statement log), `config.json` written, then `COMMIT`; the compose file is rewritten
last, once both of those have actually landed. This only ever runs when `config.json`'s own
connection string is exactly the old public one (a hand-set string, or one already migrated, is
never touched), `HALL9K_CONNECTION_STRING` is not set, no daemon is running, and the container
passes the identical ownership guard the port-binding recreate above already uses (mounts exactly
`hall9k-pgdata`, and its own compose `config_files` label names the installed compose file) — with
a live daemon or a failed guard, the doctor reports why and names the hand commands instead of
touching anything: `h9k daemon stop`, `h9k doctor --yes`, `h9k daemon start`.

A failed `ALTER ROLE` or a failed `config.json` write rolls the whole transaction back, so nothing
changes and the next `h9k doctor --yes` retries it. A failed `COMMIT` is genuinely ambiguous (the
server may have applied it despite the client never seeing the acknowledgement), so the recovery
restores `config.json`'s previous bytes first; only when that restore itself also fails does the
doctor print a hand recovery command, and it forces the role back to the already-public old
password (`hall9k`) over the container's own trusted local socket — `docker exec -i hall9k-postgres
psql -U postgres -c "ALTER ROLE postgres WITH PASSWORD 'hall9k'"` — a known, boring target rather
than a guess at whatever the new password might now be.

The repository's own `docker-compose.yml` keeps the documented dev password `hall9k` for a
contributor's manual path (loopback-only, so it never reaches the network), and the Aspire
`AppHost` dev loop keeps its own, independent Postgres entirely — neither is affected by any of
the above.

### Upgrading the event store (Marten 9, task 29b0ca1a)

The 2026-09-23 security release moved hall9k from Marten 8 to Marten 9.39.0 (WolverineFx and
WolverineFx.Marten to 6.39.1 alongside it), which changes what an installed store's schema looks
like. What actually moves, on an install whose schema predates this tag:

- Every `mt_doc_*` table's own `mt_version` column widens from `integer` to `bigint` (twenty
  tables, one per registered projection) — automatic and data-preserving, not a rewrite.
- `mt_quick_append_events`, `mt_jsonb_patch` and `mt_safe_unaccent` are dropped and recreated with
  new signatures.
- `mt_streams` gains `compacted_version` and loses its `snapshot`/`snapshot_version` columns.
- `mt_events` gains a `bdata` column.
- `mt_event_progression` gains several new columns.
- The `wolverine_*` envelope and durability tables (outgoing, incoming, dead-letter, node
  assignment, and the rest) are brought current the same way, but by Wolverine's own integration
  rather than by `EventStoreSchemaGuard` — `IntegrateWithWolverine` is what is allowed to alter
  them (see below).

A daemon restart is the whole upgrade, exactly as [the doctor check](#the-doctor-check) above
already describes for an ordinary schema change: `h9kd` runs `EventStoreSchemaGuard` for Marten's
own objects and, because `Program.cs` configures `IntegrateWithWolverine(x => x.AutoCreate =
AutoCreate.CreateOrUpdate)`, migrates the Wolverine tables in the same start rather than needing a
second mechanism. A CLI call made in the window between the binary landing and that restart fails
once with the same `SchemaMigrationException` and the doctor's stale-schema message any other
schema change produces; taking the restart clears it. There is no extra operator step beyond the
restart that `h9k update`, `h9k install`, or a plain `h9k daemon start` already performs.

`h9k update --restart` and `h9k install --restart` handle this migration end to end on their own:
the stop, `h9k doctor --yes --no-configure`, and the start all run in the newly installed binary,
in that order, and the doctor's `Schema updated` line is the evidence the store moved (see
[How `--restart` restarts](#the-daemon-lifecycle)). If one of those three steps fails, the command
says which, and the same three commands run by hand — `h9k daemon stop`, `h9k doctor --yes`,
`h9k daemon start` — are the fallback.

**Rollback.** The previous tag's binary (Marten 8) cannot open a store this migration has already
touched — its own `h9k doctor --yes` cannot repair it either, since the schema it would need to
restore no longer exists to diff against. The only way back to a pre-upgrade tag is restoring a
`pg_dump` taken before this upgrade ran; take one before updating a store you might need to roll
back.

### Where the connection string lives

Precedence, highest first (Decisions Log #73):

1. `HALL9K_CONNECTION_STRING` — this shell, this invocation.
2. The platform config file, `~/.hall9k/config.json` (`{"connectionString": "…"}`) — a durable
   per-machine setting, written by hand, by `h9k install` when nothing was configured yet
   (recording the connection string that matches the compose file it just wrote), or by the
   doctor's own start-offer.
3. A per-project override file, `.hall9k-connection` (one line, the connection string alone) —
   found by walking up from the working directory the same way `h9k install` finds `Hall9k.slnx`.
   Checked **last**, deliberately: it is the one entry in this chain that can arrive already
   sitting in a repository checkout, and a file nobody meant to commit should never silently
   outrank a connection string you configured on purpose. Keep it out of version control the same
   way you would a `.env` file.

Remote Postgres is supported through any of the three homes above but never suggested — a
database in someone else's cloud quietly forfeits the local-first, works-offline promise
(Decisions Log #57).

### Provisioning: two paths, deliberately separate

- **Installed mode**: `h9k install` writes Hall9k's own Postgres definition to
  `~/.hall9k/postgres/docker-compose.yml` on every publish-and-refresh (a local edit there is lost
  on the next install — it is not a customization surface). Nothing is started at install time;
  `h9k doctor` or `h9k daemon start` bring it up the first time it is actually needed, on your
  confirmation. Run it by hand any time with `docker compose -f ~/.hall9k/postgres/docker-compose.yml up -d`.
  **If your installed Postgres predates this branch's `name:` pin**, Compose had been prefixing
  the volume with its own notion of the project name instead of the literal `hall9k-pgdata` —
  typically `postgres_hall9k-pgdata` for `~/.hall9k/postgres/docker-compose.yml` (Compose derives
  the prefix from the compose file's directory, `postgres`). Republishing the compose file (via
  `h9k update` or a fresh `h9k install`) does not migrate that data forward: the pinned name
  points at a different, empty volume, so the next `docker compose up` recreates the container
  against nothing and the board looks wiped even though the old volume is untouched. The same
  applies to a contributor's own checkout-rooted `docker compose up -d` against the repository's
  `docker-compose.yml`, whose pre-pin volume is `<checkout-dirname>_hall9k-pgdata`. Confirm the
  old volume is still there with `docker volume inspect postgres_hall9k-pgdata` (or the checkout
  variant), then either rename it forward (`docker run --rm -v postgres_hall9k-pgdata:/from -v
  hall9k-pgdata:/to alpine sh -c 'cp -a /from/. /to/'`) or point the compose file at the old name
  for one run to read it back out.
- **The dev loop**: `dotnet run --project src/Hall9k.AppHost` brings up its own Postgres container
  alongside the daemon and the Aspire dashboard, injecting the connection string directly rather
  than through any of the three homes above. Its data volume is named `hall9k-dev-pgdata`,
  deliberately distinct from the installed-mode volume's `hall9k-pgdata` (Decisions Log #83).
  Between that distinct naming and `h9k uninstall --purge-data` refusing to touch a
  `hall9k-postgres`-shaped volume it cannot confirm by inspecting a live `hall9k-postgres`
  container, purge-data cannot reach into the dev loop's own database — **once your dev loop has
  migrated to this split**. **If your dev loop predates this split**, its data is sitting in a
  volume still named `hall9k-pgdata` — the same literal `h9k install`'s compose file now pins as
  *its own* volume name. The next `dotnet run --project src/Hall9k.AppHost` will not find it,
  mount a fresh empty `hall9k-dev-pgdata` instead, and the board will look wiped even though
  nothing was deleted; **but if installed mode's `h9k doctor` or `h9k daemon start` runs first**,
  its bring-up sees that same `hall9k-pgdata` volume already sitting there, treats it as its own
  (§Provisioning's migration check exists precisely for the case where the pinned name already
  exists), and mounts the dev loop's real data straight into `hall9k-postgres` — after which
  `h9k uninstall --purge-data` inspects that live container, finds it genuinely mounts
  `hall9k-pgdata`, and destroys the dev loop's database exactly as designed for data that really
  is the install's own. The one-time migration below is not optional cleanup; do it (or confirm
  you never ran the pre-split dev loop) before ever bringing up installed-mode Postgres on this
  machine. Reconnect to the old data with `docker volume inspect hall9k-pgdata` to confirm it is
  still there, then either rename it (Docker has no rename; `docker run --rm -v
  hall9k-pgdata:/from -v hall9k-dev-pgdata:/to alpine sh -c 'cp -a /from/. /to/'` copies it
  forward) or point AppHost at the old name for one run to read it back out.

They bind the same port (`localhost:5432`), so run one at a time (Decisions Log #74; §15 row 28).

## What lands on disk

Everything hangs off `~/.hall9k` (or `HALL9K_HOME`):

```
~/.hall9k/
├── bin/                        h9k and h9kd release binaries (h9k install)
├── config.json                 the platform config file: connectionString (h9k doctor or h9k install, §Postgres)
│                               and the "hall9k" section (h9k config set/show, §Configuration)
├── credentials/                file-kind secrets, one file per credential
├── keys/<node-id>/             this node's ed25519 signing key (id_ed25519 and id_ed25519.pub), generated by
│                               the first h9k project join and never regenerated; a secret, in the same
│                               class as credentials/, and h9k uninstall leaves it in place
├── h9kd.log                    the daemon log; h9k daemon status tails it
├── h9kd.pid, h9kd.lock         the local liveness probe
├── skills/                     the canonical skill set, published by h9k install
├── templates/                  the canonical prompt-template set, published by h9k install (PLAN.md §16 #175)
├── recipes/                    the node orchestrator window's own recipe ([README's Orchestrator windows](../README.md#orchestrator-windows))
│   ├── launch-anchor.md        platform-owned, overwritten outright on every install/update (which also refreshes every registered project home's and every solution home's anchor)
│   ├── settings.json           platform-owned the same way — rides the launch line as --settings
│   ├── orchestrator-recipe-generator/  the generator skill, published beside the anchor it writes for
│   └── orchestrator.md         written once by that skill; never overwritten, only .new beside it
├── .claude/skills/              the generator skill's adapter symlink, for the node window's own discovery
├── journal.md                  the node window's own live state; seeded once by the
│                               orchestrator-recipe-generator skill, never regenerated
├── sessions.md                 seeded alongside it: the registry of sessions this window has spawned
├── notes/prototype-feedback.md seeded alongside it: dated feedback about this node's own generated recipes
├── projects/<name>/            a project's home, unless the project records another location
│   ├── AGENTS.md               rendered from the project's facts; never hand-maintained
│   ├── decisions.md            rendered from the Decision streams (`h9k decide`); the same file
│   │                           is written into every worktree at dispatch, gitignored there
│   ├── lessons.md              rendered from the Learning streams (`h9k learn`), alongside it
│   ├── repo/                   <name>.git (bare) · dev/ (primary branch) · wt-*/ (dispatch)
│   ├── ideas/<id>-<slug>/      idea.md (rendered) + workspace/, when captured with this home (below)
│   ├── tasks/<id>-<slug>/      task.md (rendered) + workspace/ for refinement material, plus:
│   │   └── runs/<run-id>/      every run this task ever dispatched — see the run shape below
│   ├── tasks/_archive/<id>-<slug>/  the same shape, moved here once the task is terminal (below)
│   ├── skills/                 symlinks into ~/.hall9k/skills, plus this project's own
│   ├── prompt-addenda/         one <builder>.md per prompt builder that has an addendum; daemon-owned,
│   │                           materialized from the ledger on every sweep and overwritten, never hand-edited
│   ├── recipes/                this project window's own recipe, the identical shape as above
│   ├── .claude/skills/         symlinks into the line above: the Claude Code adapter
│   ├── journal.md              seeded once by the same skill: this window's own live state
│   ├── sessions.md             seeded alongside it: the registry of sessions this window has spawned
│   └── notes/prototype-feedback.md  seeded alongside it: dated feedback about this project's own
│                               generated recipes
├── solutions/<name>/           a solution's thin home (h9k solution init): no repo/, ideas/ or tasks/
│   ├── AGENTS.md               rendered from the solution's membership by the daemon's home render sweep; never hand-maintained
│   ├── recipes/                the solution window's own recipe: platform-written launch-anchor.md and settings.json, the generator skill, and orchestrator.md written once by it
│   ├── skills/, .claude/skills/  symlinks, the same shape as a project home's
│   └── journal.md, sessions.md, notes/  seeded once by the generator skill, like a project window's
├── ideas/<idea-id>/workspace/  the fallback for an idea captured with no project, or a project
│                               with no home yet: permanent, never relocated after capture
├── postgres/docker-compose.yml Hall9k's own Postgres definition (h9k install writes it, §Postgres)
├── skills/<skill-name>/        the canonical skill set (h9k install / h9k update publish it)
└── runs/<run-id>/              the fallback for a run dispatched when its task's project had no
                                 home, and where every run's artifacts lived before backlog 49:
    ├── prompt.md               what the session was actually given
    ├── settings.json           the settings override the spawn used
    ├── stream.jsonl            the agent's stream-json, as written
    ├── stderr.log
    ├── review-<lens>-<cycle>-<session>.stream.jsonl
    ├── review-<cycle>-<lens>-findings.md    one per lens, exactly as that pass wrote it
    ├── review-<cycle>-findings.md           the merged document a fix session reads
    ├── review-<cycle>-fix-position.md       the fix session's closing summary
    ├── review-thread-dispute.md             a follow-up's position on a disputed review thread
    ├── blocker-context.md      what the immediate blockers handed down
    └── handoff.md              what this run hands down in turn
```

On Unix, `~/.hall9k` itself (or `HALL9K_HOME`, when redirected) is kept at `0700`, readable and
traversable only by the account that owns it — the one directory mode that closes every secret
underneath it, config.json, keys/, run transcripts, database dumps, regardless of each file's own
mode (security review idea 6be68ee2, secrets-files-network finding 8). `h9k install` and
`h9k update` narrow it whenever it is wider, printing one line only when they actually do; `h9k
doctor` reports a home wider than `0700` and repairs it only with `--yes`, the same shape as every
other doctor remediation, which is also what catches a home a daemon created before install ever
ran (the dev loop, or a temp home). A running daemon's open handles, Docker Desktop, and launchd
are unaffected, since every one of them runs as the same owning account. Windows has no POSIX mode
to narrow; the profile ACL is the boundary there instead.

`recipes/orchestrator.md` sets the orchestrator window's default operator voice (plain
language, one idea per paragraph, a scenario before any criteria walk), which never surfaces a
routine event: no reply to a routine one, ever, and anything actionable is reported at once. The
recipe's own start-up step arms nothing to watch for this, and never the `Monitor` tool either:
once this window registers its presence, the daemon spawns a short-lived, cheap-model feed
courier the moment this project's feed has undrained items and this window is live, delivering
them straight into the session through `SendMessage` — a park, a dispute, daemon trouble, a
message from a person, or a reply to a review you left arrives at once, everything else arrives batched on a wait that shortens
the quieter the project's feed gets — so nothing here polls `h9kd.log` by byte offset or reads it
as a log at all. `Monitor` was never the answer either: it expires every thirty
minutes and would otherwise wake the window on every expiry and every re-arm; those events,
expiries, and re-arms are never surfaced to the operator either.

A task's directory moves into `tasks/_archive/` the moment it is terminal — true closeout (its
pull request merged and the closeout monitor observed it, not merely `Done` with a pull request
still under review) or abandoned — and moves back out once it is reopened and its current run is
no longer live, so a browse of `tasks/` in an editor shows only the drafts, published, and
in-flight work that still needs attention. The directory itself is unchanged by the move:
`task.md`, `workspace/`, and every `runs/<run-id>/` travel with it. The render sweep owns this,
the same sweep that keeps `task.md` current, so it happens without a human ever touching the
filesystem by hand. The liveness check on the way back out is deliberate, not an oversight: a
reopened task's follow-up run can already be writing into its directory (RunLauncher's
alternate-root search dispatches straight into `tasks/_archive/` when that is where the directory
still sits), so moving it back out from under an active writer would race that run. The sweep
defers the move until the run leaves its actively-running states, and every daemon-side reader
resolves the run's current directory dynamically rather than trusting the path `RunDispatched`
recorded, so a still-parked run keeps finding its own files once a later sweep does move it back.

A run's directory is resolved once, at dispatch, from its owning task's directory name at that
moment, and recorded on the run — the same discipline as the worktree path. That record is a
dispatch-time snapshot rather than a live pointer, though: the task's directory can move into
`tasks/_archive/` and back afterward, so every reader resolves the run's current location
through `RunPaths.ResolveCurrentDirectory` rather than trusting the recorded path verbatim, which
is what lets `h9k logs` keep working on a task the render sweep has since archived. An idea's
workspace location is resolved once too, but at capture instead: a
project gaining a home after an idea already exists there does not retroactively move that
idea's workspace, so two ideas under the same project can legitimately have their workspaces in
different places depending on when each was captured.

**What registration and joining write beyond this directory.** `h9k project add` runs `h9k project
join` behind the clone, and the join is the first time Hall9k writes to the project's own remote. On
this machine it generates the `keys/<node-id>/` directory above, once, and records the node and the
owner in the database. On the remote it pushes signed, ordinary (never forced) commits to refs
under `refs/hall9k/`, and exactly which depends on what the join is:

| Ref written by a join | What it holds | When |
|---|---|---|
| `refs/hall9k/ledger/nodes/<node-id>` | This node's own file (`nodes/<node-id>/node.yaml`): its id, its public key, and the owner it claims | Every join |
| `refs/hall9k/ledger/owners/<fingerprint>` | The owner's root (`owners/<fingerprint>/root.yaml`), the key everything else under this owner is checked against | Only when the join establishes a new root, on a project with no owner yet |
| `refs/hall9k/ledger/members` | The project's first member (`members/<fingerprint>.yaml`, role `owner`, and the project's generated key) | Only for the project's first owner, and only when the ref is empty |
| `refs/hall9k/ledger/owners/<fingerprint>` (again) | `carried/<node-id>.yaml`, a bundle carrying a vouch from another project's ledger | Only for a join that carries a vouch from another registered project |
| `refs/hall9k/ledger/owners/<old-fingerprint>` | `retired.yaml`, retiring a self-created root that turned out to belong to another | Only when a re-run of `h9k project join --owner` changes the claimed owner |

A join into a project someone else already owns writes nothing and asks for an invite, and a join
with `--invite` writes the node file with a proof in it and queues a note that the daemon sends
later. Later work adds refs of its own: `refs/hall9k/ledger/records` (one file per published task),
`refs/hall9k/ledger/owners/<fingerprint>` again for vouches, revocations, and invites,
`refs/hall9k/ledger/members` for a member added or removed, `refs/hall9k/ledger/prompt-addenda` and
`refs/hall9k/ledger/run-skill` (written by the daemon alone), and `refs/hall9k/messages/<node-id>`,
this node's own outbox, pushed by the daemon's message sweep and squashed of anything older than
`Hall9k__MessageRetention`. All of them sit on the same `origin` as the branches, none is a branch,
and an ordinary clone or fetch does not bring them down. They are signed and not encrypted, so
anyone who can read the repository can read them, so say so to whoever owns a repository before
registering it. A force-push over one of them by anyone with push access rewrites the history that
trust is recomputed from, because git gives push access no finer lock than the ref itself
([concepts.md](concepts.md#identity-fleet-and-team)).

`keys/` and `credentials/` are the two directories here that hold a secret. `keys/` is the one you
cannot regenerate: the ledger names this node by that key, so losing an ordinary fleet node's key
means vouching in a replacement node, and a copy elsewhere lets whoever holds it write to the ledger
as this node (revoke the node with `h9k node revoke <node-id>` from another node of the fleet). Losing
the **root** node's own key is a different recovery, because that key is the owner's whole identity:
a surviving node holding a live successor record promotes itself instead, with `h9k owner promote`
(see [concepts.md](concepts.md#identity-fleet-and-team)); vouching in a replacement fixes nothing
here, since a replacement node has no root authority to inherit. `credentials/` holds the
rest of what a connection needs. A registered connection records a
*reference* rather than a value, and a `file:` reference names a file in that directory, which is
where `h9k connection add` puts a token you supply at the prompt or with `--token` (an `env:` or
`keychain:` reference keeps the secret out of `~/.hall9k` entirely). Nothing else on the platform
reads or writes it, so it is what you carry to a new machine along with the rest, and it is what
you exclude from anything you would not put a token in. Do not carry `keys/` the same way: each
machine is its own node with its own key, and a second machine of yours joins the fleet by invite
(`h9k node invite`), never by copying a key.

**Recovering a lost or hijacked root key.** Three shapes, told apart by what actually happened to
the root node:

- **The root Mac is destroyed** (drive failure, the machine is gone, nothing to recover from it).
  From a surviving node that already holds a live successor record: `h9k owner promote`. Then either
  re-vouch a replacement Mac (`h9k node vouch <node-id>`, once it has joined) to restore the fleet's
  original shape, or simply carry on with the promoted node as the new root.
- **The root Mac is stolen, not destroyed**: the private key file may still be readable by whoever
  has it. This is the compromised-K0 case, and succession cannot recover it: nothing revokes K0 (see
  [concepts.md](concepts.md#identity-fleet-and-team)). The floor is a member re-inviting you in with
  a fresh root, which for a single-owner project means starting a new ledger.
- **A hijacked promotion**: a heir node you did not intend to promote (or one whose key is no longer
  trustworthy) ran `h9k owner promote` and its rotation landed. From a node still holding an earlier
  root key: `h9k node revoke <heir-node-id>`. Under idea 6be68ee2's own succession rule, a revoke from
  a key ranked above the hijacking node's own key also writes its revoked-successor record, which
  voids the rotation and everything built on top of it.

Transcripts are artifacts, not events. Event streams carry milestones only, and the bulky
material lives on disk and is referenced from the stream. When a review parks, the findings and
the fix session's counter-position are both on disk, and the park points at them.

A project's home is created by `h9k project add`, or by `h9k project init` for a project that
does not have one yet. Both are platform code end to end with no agent in them, and every step is
idempotent, so re-running either reports what was already there instead of starting over. The
location is a project setting (`--home`, or `h9k project set <name> --home <path>`); the shape
inside it is fixed, which is what lets a project look the same on every machine.

`skills/` in a project home is symlinks rather than copies on purpose: re-running `h9k install`
republishes `~/.hall9k/skills` and every project is already on the new content. A skill that is
specific to one project is an ordinary directory beside the links, and re-seeding never touches
it. A skill added to the install after a home was created reaches that home at its next
`h9k project init`. Republishing retires the skills the previous install published and this one
no longer ships, naming each one as it goes, and it leaves anything you wrote into
`~/.hall9k/skills` yourself alone: only what an install published is an install's to remove, and
only what an install published is an install's to overwrite. Write a skill of your own under a
name the platform also ships and yours is kept, shadowing the platform's, and the install says so
by name; delete yours and the next `h9k install` puts the platform's version back.

One home belongs to one project. The default location is derived from the project name through a
slug that lowercases it and collapses everything non-alphanumeric to dashes, so `My App` and
`my-app` resolve to the same directory, and registering the second is refused rather than allowed
to overwrite the first's bare clone and generated `AGENTS.md`. The same refusal covers the other
way a home gets recorded, `h9k project set <name> --home <path>` and `--repo <path>`. Pass
`--home <path>` to give it one of its own.

Worktrees are created as a **sibling of the project's registered repository path**, which for a
project with a home puts them under `<home>/repo/`. Each is named `wt-<task>-<run>` from the short
forms of the two ids, and it lives until the pull request completes, because a parked run's
worktree is the human's workspace. An observed merge removes it and deletes the branch locally and in
remote-tracking refs, and on the remote too unless GitHub owns that deletion, an open pull request is
based on the branch, or the list of those pull requests could not be read (see [One setting that lives
on the repository](#one-setting-that-lives-on-the-repository-not-in-hall9k)).

## Configuration

### Environment

Three variables are yours to set, and both binaries read them:

| Variable | Effect |
|---|---|
| `HALL9K_CONNECTION_STRING` | The Postgres connection string, and the highest-precedence of the three homes in [§Postgres](#postgres); unset by default, and `h9k doctor` is what teaches the fix rather than a silent guess |
| `HALL9K_HOME` | Relocates the whole on-disk layout away from `~/.hall9k` |
| `HALL9K_CLAUDE_PATH` | Pins the `claude` binary instead of resolving it through `PATH` |

A redirected `HALL9K_HOME` relocates everything on disk and also makes `h9k install` and `h9k update`
skip the `PATH` link, printing one line that says so. That is what lets a scratch run under a
temporary home leave the live `h9k` command alone. If you relocate an install permanently, add its
`bin` directory (`$HALL9K_HOME/bin`) to your `PATH` by hand.

Hall9k also reads a few variables that belong to the tools it drives or to the development loop.
None of them is set by default, and none is needed on an ordinary install:

| Variable | Effect |
|---|---|
| `PATH`, `PATHEXT` | `PATH` is how `claude`, `gh`, and `git` are found (`HALL9K_CLAUDE_PATH` pins only the first). On Windows, `PATHEXT` supplies the extensions to try when resolving them. On Windows, when the first `git.exe` on the daemon's `PATH` is Git for Windows' launcher (the one in the install's `cmd` or `bin` directory), the daemon starts the real `git.exe` that launcher runs (under `ucrt64\bin`, `mingw64\bin` or `clangarm64\bin`) and puts that directory on the `PATH` of every process it starts, just before the launcher's: the launcher leaves one kernel access token allocated until reboot for every git call. |
| `GH_TOKEN`, `GITHUB_TOKEN` | Read in that order, the way `gh` itself reads them. When either is set, Hall9k uses it as the token for the GitHub calls it makes on a project's behalf, in place of asking `gh` for a token for that project's own login. |
| `ConnectionStrings__hall9k` | Injected into the daemon by the Aspire AppHost in the `dotnet run --project src/Hall9k.AppHost` dev loop, where it outranks `HALL9K_CONNECTION_STRING`. You do not set it on an installed machine. |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | When set, the daemon exports its OpenTelemetry data to that OTLP endpoint (the Aspire dashboard's, in the dev loop). Unset, nothing is exported. |

Daemon options bind from configuration in the usual .NET way, so each is also an environment
variable under the `Hall9k__` prefix, and each also binds from the key of the same name in the
`"hall9k"` section of the platform config file (see [Daemon operating settings](#daemon-operating-settings)
below; the file spells keys in camelCase, and matching ignores case). The tables below list every
one of them, grouped by what it governs, with its default. Three things apply to all of them:

- A duration is written the .NET way, `hh:mm:ss` or `d.hh:mm:ss` (for example
  `Hall9k__LeaseTimeout=00:02:00`), and a bare number means **days**. The tables print durations
  in the short form (`60s`, `30m`) only so they read quickly.
- Only some options have an `h9k config set` flag, and the [config-file keys table](#every-key-in-the-hall9k-section)
  below is the complete list of which. Every option not named there has none: set it with an
  environment variable, or by hand in the `"hall9k"` section of `~/.hall9k/config.json`.
- A value the daemon cannot parse is refused when it starts, rather than quietly replaced by the
  default, for every option except the five whose parsing the daemon does itself (the run ceiling,
  the per-run session cap, the legacy session ceiling, the spend budget, and its period), where an
  unusable value falls back to the default and is logged.

**Dispatch and leases**

| Option | Default | What it governs |
|---|---|---|
| `Hall9k__MaxConcurrentTaskRuns` | 1 | The node's ceiling, counted directly in **task runs** (Decisions Log #111), so every value is meaningful. Retires `Hall9k__MaxConcurrentAgentSessions`, still read as a fallback (see below). |
| `Hall9k__MaxConcurrentAgentSessions` (legacy) | 3 | Retired by Decisions Log #111 and read only as a fallback, converted to runs, at a level that does not set `Hall9k__MaxConcurrentTaskRuns` (explained below). Nothing in the daemon's own admission reads it directly. |
| `Hall9k__SessionCapPerRun` | 3 | How many agent sessions one run may hold simultaneously; a global default, overridable per task at any time with `h9k task set-session-cap`, even mid-run. A cap of 1 serializes the two review lenses instead of dispatching them together. |
| `Hall9k__SpendBudgetTokens` | unbudgeted | The node's periodic token-spend budget (backlog: spend-governor step three, Decisions Log #120): once the current period's recorded spend reaches it, the dispatcher declines to claim further queued work until the period rolls; a non-negative whole number of tokens, or absent for no budget |
| `Hall9k__SpendPeriod` | week | The window `Hall9k__SpendBudgetTokens` resets on, `day` or `week` |
| `Hall9k__PollInterval` | 5s | The dispatch loop's fallback sweep interval, since a database doorbell usually wakes it sooner. It is also the poll cadence of the launch-hold probe, the takeover watch, the spike budget watch, and the claim-request watch. |
| `Hall9k__HeartbeatInterval` | 15s | How often the daemon refreshes the heartbeats of the leases this node holds; agents know nothing about leases. |
| `Hall9k__LeaseTimeout` | 60s | How long a lease survives without a heartbeat before the sweep requeues it |
| `Hall9k__VerifyGateTimeout` | 30m | Per gate, and the same value sizes every headless dispatched session's own foreground command timeout (`ClaudeSettingsFile`), so raising this also raises how long a session's own `dotnet test`-shaped command may run before Claude Code's Bash tool would otherwise kill it. Three surfaces do not move with it: an interactive `h9k task drive` claim, `h9k task verify` run against one, and `h9k task start`; all three are CLI commands, and nothing on the CLI side reads this option today, so each always runs its own gates against the fixed 30-minute default regardless of what this is set to. |
| `Hall9k__TokenBudgetRetryInterval` | 1h | How often the daemon retries runs parked on token-budget exhaustion. The subscription window resets on its own clock, so a patient poll is the whole mechanism. |
| `Hall9k__SessionErrorRetryBackoff` | 90s | How long a session that reported an error result waits before its leg is redispatched fresh, sized to outlast a provider-side overload burst. It is also where the launch-hold probe's backoff starts. |
| `Hall9k__LaunchNetworkRetryBackoff` | 2m | How long a task waits before any node may claim it again after its launch's checkout could not reach origin because of a passing network error (could not resolve host, connection timed out or refused or reset, network unreachable). Doubles with each consecutive failure, so a brief outage makes the task slow rather than failed. `h9k task show` names the wait and git's error while it lasts. |
| `Hall9k__LaunchNetworkRetryMaxAttempts` | 3 | How many consecutive launches may fail that way before the task is failed instead, with the attempts and git's last error in the reason. Any other checkout failure (no such ref, authentication refused) still fails the task at once. |
| `Hall9k__LaunchFailureMaxDuration` | 2s | How quickly a session must have exited, on one turn and zero tokens, to be read as this node failing to launch sessions at all rather than as an agent failing. |
| `Hall9k__LaunchHoldProbeBackoffMaxInterval` | 15m | The ceiling the launch-hold probe's doubling backoff may reach. Each probe relaunches the oldest held run, so every attempt costs a real session. |

**Closeout and pull requests**

| Option | Default | What it governs |
|---|---|---|
| `Hall9k__PullRequestPollInterval` | 3m | How often the closeout monitor polls an open pull request |
| `Hall9k__PullRequestPollBackoffMaxInterval` | 30m | The ceiling the poll interval backs off to when every attempted inspection in a sweep fails (e.g. `gh` rate-limited); resets on the next successful sweep |
| `Hall9k__AutoPrReviewPollInterval` | 3m | How often the auto-pr-review poll asks `gh` which open pull requests, in a registered project's repository, request this install's own login as a reviewer. It runs on its own timer, so trouble on one poll never widens the other. |
| `Hall9k__AutoPrReviewPollBackoffMaxInterval` | 30m | The ceiling the auto-pr-review poll backs off to while its `gh` calls keep failing. |
| `Hall9k__SessionContainment` | true | Whether every agent session the daemon spawns on macOS runs under a one-rule seatbelt profile that lets it signal only processes it started (`h9k config set --session-containment`). A stopgap for the day a session's own cleanup command signalled processes it never started. The boundary and the known incompatibilities (a tool that applies its own seatbelt sandbox fails with `Operation not permitted`; setuid binaries other than `/bin/ps` cannot run) are recorded on `SessionContainment.Profile`. A value other than `true` or `false` is reported and treated as absent, so it can never turn containment off. Inert on Linux and Windows. |
| `Hall9k__AutoPrReviewMintHoldSeconds` | 300 | Whole seconds this node holds a review request that a lower-ranked node of the same owner is expected to mint the pr-review task for (`h9k config set --auto-pr-review-mint-hold`). The node whose id sorts lowest among the owner's enrolled, unrevoked nodes mints on the first sweep; every other node mints only once GitHub's own requested-at time is older than this hold and nothing covers the pull request. `0` means this node never defers. Read once at daemon start |
| `Hall9k__AutoPrReviewHourlyMintCapPerRepository` | 10 | The per-repository ceiling on fresh auto-pr-review mints — from a review request or a mention alike — in a rolling hour. A mint past the cap holds rather than launches; a request-side hold is recorded and re-graded every sweep, a mention-side hold is left unrecorded so the next sweep retries it once the window rolls. |
| `Hall9k__AutoPrReviewMentionFollowUpCap` | 3 | The lifetime cap on how many bounded follow-up laps one pr-review task's mention thread may dispatch. A mention past the cap still attaches to the task's own stream; only the follow-up dispatch is withheld, naming `h9k pr review --since-my-review` as the manual lever. |
| `Hall9k__NonMemberFeedbackEvaluatorCap` | 3 | The lifetime cap on how many read-only evaluator sessions one task dispatches to assess non-member feedback before you decide on it. Feedback past the cap still raises its needs-you item, which says no evaluator ran. |
| `Hall9k__NonMemberFeedbackEvaluatorMaxTurns` | 30 | The turn cap an evaluator session is spawned with. |
| `Hall9k__NonMemberFeedbackEvaluatorTimeout` | 00:20:00 | How long an evaluator may run before it is terminated and its item says it failed. Your go and decline never wait on it. |
| `Hall9k__AutoPrReviewMentionFollowUpCooldown` | 30m | How long a pr-review task must wait after dispatching one mention follow-up before it dispatches another. |
| `Hall9k__PrReviewMentionFollowUpMaxTurns` | 40 | The turn cap a mention follow-up session is spawned with. A follow-up crossing it fails the task outright rather than resuming unbounded, since the resume of an auto-minted pr-review task carries no turn constraints of its own. |
| `Hall9k__SecurityPreflightTimeout` | 10m | The wall-clock ceiling on the pull-request review pre-flight (idea 6be68ee2, finding 1, phase one), the short, no-checkout security lap every pr-review dispatch runs first, before any worktree is cut. A pre-flight that exceeds it is terminated and treated as non-fatal and redispatchable, never as an unsafe verdict, since no real verdict was ever reached. |
| `Hall9k__SecurityPreflightMaxTurns` | 6 | The turn cap the pre-flight session is spawned with; its whole job is reading a changed-file list and a capped set of matched diff hunks and answering safe or unsafe. A large pull request that never settles on a verdict within this cap parks as needs-you with an unparseable-marker reason rather than running unbounded. |
| `Hall9k__MaxAutomaticCloseoutRuns` | 6 | The lifetime ceiling: automatic closeout actions a pull request may spend across every obstruction before closeout parks and asks for you, whatever it grants along the way |
| `Hall9k__MaxCloseoutLapsPerObstruction` | 2 | The progress cap: consecutive automatic laps closeout may spend on the SAME obstruction (the same failing check, the same unresolved threads) before parking; a lap that clears its obstruction resets this one, and a human re-engaging with the pull request grants one more lap past it |
| `Hall9k__MaxMechanicalResolutionAttempts` | 3 | For a pre-approved task, how many times a merge that GitHub refuses for a mechanical reason is retried without an agent before the run parks with an itemized reason. A manual `h9k pr resolve` refills it. |
| `Hall9k__MaxStackReplayRuns` | 12 | For a stacked child, how many mechanical replays onto a moved parent head (or onto the base branch once the parent merged) it gets before it parks. It is its own budget, higher than the closeout ceiling, because a parent under review legitimately moves once per lap; a manual `h9k pr resolve` resets it. |
| `Hall9k__CloseoutTriageCap` | 3 | Lifetime cap on the read-only triage sessions closeout dispatches for one task whose interactive flag is on, one per distinct set of unresolved review threads. Past it the needs-you row says no triage ran. Its siblings are `Hall9k__CloseoutTriageMaxTurns` (40) and `Hall9k__CloseoutTriageTimeout` (20m). |
| `Hall9k__CopilotReviewSettleWindow` | 24h | How long a pre-approved task's pull request waits for a requested Copilot review to arrive before the run parks instead of waiting forever. |
| `Hall9k__ChecksRegistrationSettleWindow` | 15m | How long a pre-approved task's merge gate waits, after the head was last pushed, for GitHub to report a first check run before deciding what an empty list means. Past the window, an empty rollup parks the task naming `h9k project set --ci none` unless the project already declared it (`h9k project set --ci none\|required`, default `required`); an empty rollup is never trusted as "no CI" on its own. |
| `Hall9k__MaxReviewRerequestsAfterFixes` | 2 | How many countersign re-requests one task's pull request may draw before it settles on the internal review, the thread replies, and CI (Decisions Log #62). |
| `Hall9k__DefaultReviewRerequest` | disabled | Whether closeout asks reviewers for another pass after fixes push |
| `Hall9k__DefaultCommitStyle` | narrative | How follow-up runs land review fixes when a project sets no style of its own: `narrative` folds each fix into its owning commit, `append` stacks fix commits on top. `h9k project set --commit-style` overrides it per project. |

**Review**

| Option | Default | What it governs |
|---|---|---|
| `Hall9k__MaxComplianceReviewCycles` | 3 | The conformance track's cap |
| `Hall9k__MaxAdversarialReviewCycles` | 4 | The adversarial track's cap |
| `Hall9k__AdversarialSeverityGateFromCycle` | 4 | From this cycle, only a `high` re-triggers the adversarial loop |
| `Hall9k__MaxFinalFullPassRounds` | 2 | The mandatory full-read pass immediately before settle's own cap: however many times it has run for this run, hitting this count without ever settling parks the run for a human |
| `Hall9k__LifetimeReviewCycleBudget` | 20 | The task-lifetime ceiling on review cycles, counted across every run and follow-up a task has had, immune to the per-run resets a stranding, retry, or follow-up round gives the three caps above; generous, so it only catches genuine pathology |
| `Hall9k__MaxSettlingGateRepairRounds` | 1 | How many repair sessions the Settling phase may dispatch in a row when a clean rebase breaks the mandatory gate, before the run parks. It is deliberately not on the task, project, node chain, and it has no `h9k config set` flag. |
| `Hall9k__ReviewStageComposition` | full-pipeline | The node level of which pre-PR review stages a run gets (`full-pipeline`, `adversarial-only`, `conformance-only`, `skip-final-pass`, or `none`; see [the composition](#daemon-operating-settings) below). A word the daemon does not recognize reads silently as `full-pipeline`. |

**Auxiliary sessions**

These are the narrow, bounded sessions the daemon spawns beside a run's build and review sessions.
Each is capped twice, by turns and by wall clock, because a turn cap alone does nothing about one
turn that hangs.

| Option | Default | What it governs |
|---|---|---|
| `Hall9k__BlockerSynthesisThreshold` | 3 | How many immediate blockers a claimed task may have before their handoffs are condensed by a synthesis session rather than passed through raw (Decisions Log #36). |
| `Hall9k__BlockerSynthesisTimeout` | 5m | How long a dispatch waits for that synthesis session before it ends it and starts on the raw handoffs; the wait is on the critical path of every other claim. |
| `Hall9k__LessonPickerTimeout` | 30s | How long a task's first build dispatch waits for the lesson picker session before it terminates it and builds on the newest lessons, recording the pick as timed out. The wait is on the same critical path as the synthesis one, which is why it is seconds and not minutes. |
| `Hall9k__NotePromotionTimeout` | 60s | How long the closeout note-promotion session may run before it is terminated and the step is recorded as timed out. The session runs in the background after closeout has finished, so nothing waits on it; the bound only stops a session that never answers from living on. A daemon that stops or is killed during the step records nothing, and the task's notes read as undecided. |
| `Hall9k__UncommittedWorkRecoveryMaxTurns` | 20 | The turn cap of the one automatic session that commits finished work a session left uncommitted. |
| `Hall9k__UncommittedWorkRecoveryTimeout` | 15m | The wall-clock ceiling on that same recovery session. |
| `Hall9k__StackAssessmentMaxTurns` | 15 | The turn cap of the read-only assessment session dispatched before a stacked checkpoint would park on a git shape. |
| `Hall9k__StackAssessmentTimeout` | 10m | The wall-clock ceiling on that assessment session. |
| `Hall9k__RunSkillDiscoveryMaxTurns` | 25 | The turn cap of a run-skill discovery session, which reads several files before it writes anything. |
| `Hall9k__RunSkillDiscoveryTimeout` | 15m | The wall-clock ceiling on that discovery session. |

**Messages and replication**

| Option | Default | What it governs |
|---|---|---|
| `Hall9k__MessageActivePollMinSeconds`, `Hall9k__MessageActivePollMaxSeconds` | 15, 25 | The message sweep's cadence, whole seconds, while this node has something unsent or unread or holds work; each tick is a random draw from the range (`h9k config set --message-poll-active-min` and `--message-poll-active-max`) |
| `Hall9k__MessageIdlePollMinSeconds`, `Hall9k__MessageIdlePollMaxSeconds` | 30, 45 | The same range once there is nothing to send, read, or hold (`--message-poll-idle-min` and `--message-poll-idle-max`). Each pair must keep its minimum at or below its maximum |
| `Hall9k__MessageRetention` | 48h | How long this node keeps the envelopes it has already sent in its own outbox before its next squash drops them. A node that was away longer asks for its missing history instead of reading it. Never another node's outbox. No `h9k config set` option; set it here or in the config file's `hall9k` section |
| `Hall9k__EventCatchUpRequestTimeout` | 5m | How long a catch-up request waits for the peer it is currently asking before moving on to the next ranked candidate; an earlier request is never retracted, so a late answer still applies harmlessly. No `h9k config set` option |
| `Hall9k__InviteSweepPollInterval` | 20s | How often the invite sweep looks for a newcomer's proof against an invite this node minted. No `h9k config set` option |

**Orchestrator windows and the feed courier**

| Option | Default | What it governs |
|---|---|---|
| `Hall9k__OrchestratorPresenceSweepPollInterval` | 15s | How often the daemon checks this node's registered orchestrator windows against the process table and records the ones that are gone. |
| `Hall9k__CourierSweepPollInterval` | 10s | How often the courier sweep checks each project for the courier's four spawn conditions: undrained feed items, a live orchestrator window, no courier already running, and the batching wait elapsed. |
| `Hall9k__CourierQuietThreshold` | 10m | How long a project's feed must have produced nothing new for the courier's batching wait to fall to zero. The wait grows with recent activity, up to the project's own `--courier-max-wait`. |
| `Hall9k__CourierDaySpawnCap` | 500 | The most couriers one project may spawn in a UTC day. It is now the last-resort guard behind the failure backoff below, a storm guard for a feed that keeps producing urgent items, which bypass the batching wait. |
| `Hall9k__CourierFailureBackoffCeiling` | 30m | The longest the wait between couriers grows to while a project's couriers keep failing. After *n* failures in a row the wait is `min(base x 2^(n-1), this)`, where the base is the project's courier max wait but never less than 60 seconds, so the defaults wait 1, 2, 4, 8 and 16 minutes and then 30, and a project that never delivers spends about fifty couriers a day. Never less than the base. Set by environment or the config file's `hall9k` section only; there is no `h9k config set` option. |
| `Hall9k__CourierTimeout` | 3m | The wall-clock ceiling on one courier session. |
| `Hall9k__CourierMaxTurns` | 8 | The turn cap a courier session is spawned with; its whole job is one `SendMessage` call and a closing line. |

**Run skill, prompt addenda, local launches, and project homes**

| Option | Default | What it governs |
|---|---|---|
| `Hall9k__PromptAddendaSweepPollInterval` | 30s | How often the daemon pushes a project's new prompt-addendum events to the ledger and rewrites each builder's addendum file on disk from the ledger. |
| `Hall9k__RunSkillSweepPollInterval` | 60s | How often the daemon answers an outstanding run-skill discovery request and pushes a newly recorded run skill to the ledger. |
| `Hall9k__RunSkillCheckoutGrace` | 30m | How long a discovery request stays outstanding while the project still has no checkout with files in it, before the "nothing to read" failure is recorded. It is generous because it waits on a clone. |
| `Hall9k__LocalLaunchSweepPollInterval` | 20s | How often the daemon checks whether a reviewer's local launch (`h9k task run-local`) should come down because its task closed out, its worktree was released, or its process died. |
| `Hall9k__ProjectHomeRenderPollInterval` | 20s | The backstop cadence of the sweep that re-renders `task.md` and `idea.md` in every project home. Most commands ring a doorbell that wakes it sooner. |
| `Hall9k__ProjectPurgeSweepPollInterval` | 15m | How often the daemon looks for an archived project whose 24-hour purge grace period has passed. The first sweep runs at startup, so a purge that came due while the daemon was down fires on the next start. |

**Jira and publication**

| Option | Default | What it governs |
|---|---|---|
| `Hall9k__CardPublicationTimeout` | 15m | How long a card-publication session gets before the daemon stops waiting and ends it, so a hung session cannot hold the publication queue forever. |
| `Hall9k__CardPublicationPollInterval` | 30s | How often the daemon looks for publication requests; the doorbell usually gets there first, and this covers a request made while the daemon was down. |
| `Hall9k__ForeignPublicationCeiling` | 1h | How long a publication session dispatched by another node may stand before this node ends the request, since a process id means nothing off the machine that issued it. |
| `Hall9k__ForeignSessionSettlePeriod` | 10m | How long a challenge or refinement session another node dispatched must stay standing after a sweep first finds it past the foreign-session ceiling before this node ends it. Only time the node is awake counts toward it (on macOS and Linux; whether sleep counts on Windows has not been observed). It spans many message-sweep intervals, so a node waking from sleep receives an outcome recorded while it was away before it would expire the session. |
| `Hall9k__JiraWriteRetryInterval` | 5m | How often the daemon retries a Jira write stuck on a rejected credential. Nothing observes the moment a connection is fixed, so a patient poll is the whole mechanism. |
| `Hall9k__PendingJiraWriteCeiling` | 30m | How long a Jira write may sit pending with no outstanding authentication problem before it is ended on the clock alone. |

**Models**

Which model runs what is explained in [Which model runs what](#which-model-runs-what) below.

| Option | Default | What it governs |
|---|---|---|
| `Hall9k__DefaultModel` | `claude-opus-5-5[1m]` | The bottom of the agent-model chain: the model every agent session runs on unless something more specific says otherwise (`h9k config set --default-model`). |
| `Hall9k__Effort` | unset | The node-wide reasoning effort level every headless agent session runs at (`low`, `medium`, `high` or `xhigh`; `max` is session-only in Claude Code and is refused), written into each session's settings file as `effortLevel` (`h9k config set --effort`). It is the level beneath every other one. Unset leaves the key out, so each model's own default decides; that matters because a headless session ignores your user-level `effortLevel` and honors only that file, and Claude Opus 5.5 defaults to medium where earlier Opus models defaulted to high. |
| `Hall9k__EffortByRole__Build`, `__Review`, `__Fix`, `__Synthesis`, `__Refinement`, `__Publication`, `__Courier`, `__SecurityPreflight`, `__Challenge` | blank | The node's effort for each role, or blank for no opinion (`--effort-build`, `--effort-review`, `--effort-fix`, `--effort-synthesis`, `--effort-refinement`, `--effort-publication`, `--effort-courier`, `--effort-security-preflight`, `--effort-challenge`; `--effort-courier` also moves the lesson picker). A role's value sits above `Hall9k__Effort` and below a project's or a task's own, except `SecurityPreflight`: the pre-flight runs before any task-level context is read, so its own effort sits above `Hall9k__Effort` and below only a project's. `Challenge` is the other exception: its chain is the project's value, then this one, then a floor of `high`, and it skips both `Hall9k__Effort` and a draft's own effort. |
| `Hall9k__EffortByRole__ReviewVerify`, `Hall9k__EffortByRole__ReviewFinalFullPass` | blank | Narrower overrides for a Verify-shape review pass and the mandatory FinalFullPass, each blank falling through to the review role's effort before the node-wide one (`--effort-review-verify`, `--effort-review-finalpass`). |
| `Hall9k__ModelByRole__Build`, `__Review`, `__Fix`, `__Synthesis`, `__Refinement`, `__Publication` | blank | The node's model for each role, or blank for no opinion (`--model-build`, `--model-review`, `--model-fix`, `--model-synthesis`, `--model-refinement`, `--model-publication`). |
| `Hall9k__ModelByRole__ReviewVerify`, `Hall9k__ModelByRole__ReviewFinalFullPass` | blank | Not extra roles, but narrower overrides for a Verify-shape review pass and the mandatory FinalFullPass respectively, each blank falling through to whatever review resolves (`--model-review-verify`, `--model-review-finalpass`). |
| `Hall9k__ModelByRole__Challenge` | blank | The node's model for the draft challenge (`--model-challenge`). Blank does not mean the platform default: a challenge's own floor is `claude-opus-5-5[1m]`, whatever `Hall9k__DefaultModel` says, so it runs on the same model on any node. |
| `Hall9k__ChallengeTimeout` | `00:30:00` | How long a challenge session gets before the daemon terminates it and records the challenge as failed. |
| `Hall9k__ChallengePollInterval` | `00:00:30` | How often the daemon looks for challenge requests; the doorbell usually gets there first. |
| `Hall9k__PlanRefinementTimeout` | `00:30:00` | How long a plan's refinement session (`h9k plan start`), or its discovery session (`h9k plan start --idea`), gets before the daemon terminates it, records the failure, and parks the plan. |
| `Hall9k__PlanRoundCap` | `2` | How many challenge rounds a plan runs for one draft, where a round is one challenge of one draft. There is no node, project, or task setting: only `h9k plan resume` after rounds exhausted, or a new plan, grants more. |
| `Hall9k__PlanCommandTimeout` | `00:05:00` | How long one child `h9k` command a plan runs (the revise that applies a revision, the publish at the plan's end) gets before it is killed and counted as a refusal. |
| `Hall9k__PlanPollInterval` | `00:00:30` | How often the daemon looks at its plans; the doorbell usually gets there first. |
| `Hall9k__FeedbackCheckTimeout` | `00:10:00` | How long a feedback step's check session (no tools, one turn) gets before the daemon terminates it and releases the task anyway, recording the failure on the task. The refinement the step may lead to runs under `Hall9k__PlanRefinementTimeout`, with a plan whose cap is always one challenge round whatever `Hall9k__PlanRoundCap` says. |
| `Hall9k__FeedbackStepPollInterval` | `00:00:05` | How often the daemon looks for a task held for its feedback step, or one whose step is running on this node; a check that ends rings the loop's own doorbell. |
| `Hall9k__ModelByRole__Courier` | blank | The node's model for the feed courier (`--model-courier`), which is also the model the lesson picker runs on. Blank does not mean the platform default: a courier's own floor is `claude-sonnet-5-5`. |
| `Hall9k__ModelByRole__SecurityPreflight` | blank | The node's model for the pull-request review pre-flight (idea 6be68ee2, finding 1, phase one), the short, no-checkout security lap every pr-review dispatch now runs first, before any worktree is cut, over the pull request's own changed-file list and diff hunks read through `gh` (`--model-security-preflight`). Blank does not mean the platform default: the pre-flight's own floor is `claude-opus-5-5`, since it reads attacker-written text ahead of any worktree or permission scoping to a real checkout. |

Before Decisions Log #111, the ceiling was set in agent sessions and spent in runs, so there was a
conversion between the number you configured and the number of tasks in flight. That conversion is
gone from admission itself: `Hall9k__MaxConcurrentTaskRuns` claims directly in runs, so every value
is meaningful — 1, 2, and 3 each admit one more run than the last, unlike the old setting, where 2
and 3 sessions both admitted exactly one run under a two-lens review cycle's peak.

The old `Hall9k__MaxConcurrentAgentSessions` key still works when the new one is absent — converted
`floor(sessions / 2)`, minimum 1, the "2" being the two review lenses a cycle dispatches together —
independently at each precedence level (an environment variable naming only the old key still
outranks a config-file value for the new one, the same way an environment variable always outranks
the config file). `h9k config show` and `h9k daemon status` both name the conversion when it
applies, and point at setting `--max-concurrent-task-runs` directly to stop relying on it:

| `Hall9k__MaxConcurrentAgentSessions` (legacy) | `Hall9k__MaxConcurrentTaskRuns` (converted) |
|---|---|
| 3 (the old default) | 1 |
| 4 | 2 |
| 6 | 3 |

That is why a fresh-from-the-old-key board says `waiting for a slot — node 1 of 1 running` until you set
the new key directly. A second, independent knob, `Hall9k__SessionCapPerRun` (default 3), caps how
many agent sessions one run may hold simultaneously — the daemon knows exactly one activity that
can overlap within a run today (the two review lenses), so effective concurrency there is 2 by
construction and anything above 2 is inert headroom until a future coded activity actually overlaps
a third session. A cap of 1 serializes those two lenses — dispatching the second only once the
first's own result is recorded — which throttles the burn RATE, not the total tokens the identical
two passes spend. It is overridable per task at any time, including while the task's run is live,
with `h9k task set-session-cap <id> <cap>`; a change takes effect at the run's next session
dispatch — raising it lets the next phase fan out wider, lowering it never terminates a session
already running.

A queued row names the concurrency ceiling as its own reason only when the dispatcher recorded a
current measurement saying this node is full. With none, it says it is ready and stops, because a
queue that is not moving has many causes and a stopped daemon is the commonest. The spend budget is
not a per-row fact: `h9k status` names it once, on the Queued section's own heading, when the
current period's recorded spend has reached a budget the daemon has confirmed it is enforcing —
`h9k task show` and `h9k task list` never mention it at all.

### Variables the platform sets and reads for its own sessions

You do not set any of these yourself. Hall9k puts them into the environment of the sessions it
starts, or reads them from a session that Claude Code started, and each is listed so that a
variable you find in a session's environment is not a mystery. Setting one by hand in your own
shell changes how Hall9k treats that shell, and in one case (the last row) can misdirect output.

| Variable | Set by | What reads it and why |
|---|---|---|
| `HALL9K_DISPATCHED_RUN_ID` | The daemon on every headless session it spawns, and `h9k task start` and `h9k task delegate` on the sessions they launch | It marks a dispatched, detached session and is inherited by everything that session runs. The CLI reads it and refuses the verbs that drive a task's, an idea's, or a project's own lifecycle (for example `h9k task abandon`, `h9k task retry`, `h9k review resolve`, `h9k project set`), saying so and pointing the agent at its closing summary instead. A person's own claim (`h9k task drive`, a pasted prompt, `--direct-launch`) never carries it. |
| `HALL9K_DISPATCHED_TASK_ID` | The same places, alongside the run id, whenever the session belongs to a task | It only lets that refusal name the task. A session with no task of its own (card publication, the courier, run-skill discovery) does not carry it. |
| `HALL9K_INTERACTIVE_RUN_ID` | `h9k task drive --direct-launch`, on the Claude Code session it launches | It carries the claiming run's id, so `h9k task deliver` and `h9k task handback` run from inside that session recognise themselves instead of refusing as a second terminal, and so commands that record a statement can name the run it came from. It is distinct from the dispatched-run variable: it names a person's attached claim, never a headless one. |
| `HALL9K_DETACHED_SESSION` | `h9k task start` and `h9k task delegate`, on the wrapper shell of the headless session they launch | It carries that session's name, so a command that records something can tell the caller is an unattended headless session and not a person attached to the task's claim. |
| `HALL9K_VERIFY_GATE_WAIT_DIR` | The daemon's verification runner, and `h9k task verify`, on each gate's process tree | It names a directory where the test suite's cross-process container gate (Decisions Log #132) writes a one-line diagnostic while it queues for a Postgres permit. The daemon reads it when a gate hits its timeout, to tell a gate that starved for a permit (infrastructure) from a test that hung. |
| `CLAUDE_PID` | Claude Code itself, inherited by every Bash-tool child | `h9k task register-session` reads it as the process identity of a pasted session, and the interactive-claim guards read it to recognise a self-registered session asking about itself. The command refuses to record anything when it is absent. |
| `CLAUDE_CODE_SESSION_ID` | Claude Code itself | `h9k task register-session` reads it as the session's id. An absent or unparsable value gets a freshly minted id instead of a refusal, since nothing downstream keys liveness off it. |
| `HALL9K_DAEMON_APPEND_ONLY_LOG` | Internal: only the Windows launcher, on the environment it builds for `h9kd` | It tells `h9kd` that its standard handles already point at the append handle its launcher opened onto `h9kd.log`, so `h9kd` swaps in UTF-8 replacement handles onto that log, and then clears the variable from its own environment so its children do not inherit it. Never set it by hand: from a terminal it would silently redirect that terminal's own console output into the installed daemon's log. It is deliberately not a supported override. |

### Daemon operating settings

The concurrency ceiling, the default model and the model-by-role policy, the four review-cycle
caps, the review stage composition, the periodic spend budget and its period, and the four
message-poll cadences are durable, not just environment variables (backlog 59): they also
load from the `"hall9k"` section of the platform config file
(`~/.hall9k/config.json`, the same file [§Postgres](#postgres) uses for `connectionString`),
deliberately outside `bin/` — an update replaces `bin/` wholesale, and these settings belong to
the machine, not the build. Precedence, highest first:

1. An environment variable under the `Hall9k__` prefix — this shell, this invocation.
2. The platform config file — a durable per-machine setting, written by hand or by `h9k config
   set`.
3. The built-in default (the values in the tables above).

An environment variable therefore stays a one-off override rather than the only way to set
anything, which is what makes this durable for the case an environment variable structurally
cannot reach: a daemon started by autostart (a launchd `LaunchAgent` or a Windows Task Scheduler
logon task) has no operator shell to export anything into, so before backlog 59 it always ran on
built-in defaults no matter what the operator had configured by hand.

Every option in the tables above binds this way, not only the ones `h9k config set` has a flag for.
The flags cover the operating settings an operator changes most; a setting with no flag, such as
`Hall9k__PollInterval` or `Hall9k__CourierDaySpawnCap`, is set by hand under the same name in the
`"hall9k"` section (`"pollInterval": "00:00:10"`), and `h9k config show` reports only the flagged
ones.

The same config file also carries `interactiveClaimStaleAfterDays` (backlog 59, Decisions Log
#103): how long an [interactive claim](#working-a-task-interactively) can sit untouched before
`h9k status` nudges about it, three days by default. It has no environment-variable tier and no
daemon-startup binding — there is no daemon-side reclaim to configure, ever, so `h9k status`
resolves it fresh from the config file on every render rather than off a process that started
once. Six more keys are file-only in the same way: `inviteExpiryHours`, the two
`lessonPromptMax...` caps and `lessonPicker`, which the CLI reads fresh when it mints an invite or composes a prompt,
and `orchestratorModel` and `orchestratorEffort`, which the CLI reads when it renders the
orchestrator recipe. The [table of keys](#every-key-in-the-hall9k-section) below says which is which.

```bash
h9k config show                                             # every setting, and where it came from
h9k config set --max-concurrent-task-runs 2                 # the node's run ceiling
h9k config set --session-cap-per-run 1                      # the per-run session cap's global default
h9k task set-session-cap 28b19893 1                         # override the cap for one task, even mid-run
h9k config set --default-model "claude-opus-5-5[1m]"          # the bottom of the agent-model chain; 'default' clears it
h9k config set --orchestrator-model sonnet                  # the model the orchestrator window runs on; 'default' clears it
h9k config set --orchestrator-effort high                   # the effort the orchestrator window runs at; 'default' clears it
h9k config set --effort high                                # the node-wide effort level dispatched sessions run at; 'default' clears it
h9k config set --effort-build xhigh --effort-review high    # per-role effort, above the node-wide level; 'default' clears one
h9k config set --effort-review-verify medium                # Verify-shape passes only; defaults to --effort-review
h9k config set --model-review sonnet --model-fix haiku      # per-role model overrides
h9k config set --model-build sonnet --model-synthesis haiku # the build session, and the blocker-handoff condenser
h9k config set --model-refinement haiku --model-publication haiku   # a plan's refinement sessions, and the tracker-card sessions
h9k config set --model-review-verify sonnet                 # Verify-shape passes only; defaults to --model-review
h9k config set --model-review-finalpass sonnet              # the mandatory FinalFullPass only; defaults to --model-review
h9k config set --model-challenge claude-opus-5-5          # the draft challenge; 'default' returns it to its claude-opus-5-5[1m] floor
h9k config set --model-courier haiku                        # the feed courier; 'default' returns it to its claude-sonnet-5-5 floor
h9k config set --interactive-claim-stale-after-days 5       # the interactive-claim nudge threshold
h9k config set --max-compliance-review-cycles 5 --lifetime-review-cycle-budget 40   # the node's review-cycle caps
h9k config set --max-adversarial-review-cycles 5 --max-final-full-pass-rounds 3     # and the other two
h9k config set --max-concurrent-agent-sessions 4            # the legacy ceiling, still written and read as a fallback
h9k config set --review-stage-composition adversarial-only --accept-reduced-review   # which pre-PR review stages a run gets
h9k config set --spend-budget 5000000 --spend-period week   # the periodic token-spend budget and its window
h9k config set --spend-budget none                          # clear it back to unbudgeted
h9k config set --invite-expiry-hours 48                      # how long a minted invite (h9k node invite/h9k project invite) stays claimable
h9k config set --message-poll-active-min 10 --message-poll-active-max 20   # the message sweep's cadence while there is something to send or read
h9k config set --message-poll-idle-min 60 --message-poll-idle-max 90       # and while this node has nothing to send, read, or hold
h9k config set --lesson-prompt-max-lessons 15               # how many recorded lessons any one dispatched prompt carries
h9k config set --lesson-prompt-max-characters 4000          # and how many characters of lesson text
h9k config set --lesson-picker on                           # let the lesson picker's per-task choice into prompts (off, shadow, on; default shadow)
h9k config set --release-channel all                       # let h9k update see pre-releases too (default: cleared)
h9k config set --release-check-interval-hours 1             # how often the daemon looks for a newer release (default: 6, minimum 1)
```

The four review-cycle caps (Decisions Log #112) — the conformance and adversarial track cycle
caps, the mandatory final-full-pass round cap, and the task-lifetime review-cycle budget — resolve
strictly `task > project > node > compiled default`, each independently of the other three: a
project or task that sets only one still inherits the rest from the levels above. `h9k config set`
is the node level; `h9k project set` carries the identical four options (`'default'` clears a
project override back to the node); `h9k task set-review-caps <ID>` is the task level, and is
deliberately different from every other task setting — it is settable at any time, including while
the task's run is live, so the daemon picks it up at the very next cap check. That is also the
documented takeover lever for a task observed grinding: setting a cap at or below the cycles that
track has run since its last human takeover grant (0, if it has never had one, which is also when
this count matches the absolute review cycle number `h9k status`/`h9k task show` print — a grant or
a track reactivation moves this count's own base forward, and only from there do the two numbers
diverge) parks the run the next time that cap is actually checked — a per-track cap at its next
fix-session dispatch, the final-full-pass cap at its next mandatory round — no new state or
command beyond the setting itself. It does not stop a run that converges clean before reaching
one of those checks; the lifetime budget is the one exception, checked at every settle point, so
setting it low parks a converging run too. `h9k task show` prints any per-task
override; `h9k project show` prints the project's own.

`h9k config set` writes to the config file; `h9k config show` resolves a setting the same way
`DaemonOptions` binds it at daemon startup — env, then config file, then default — and names the
origin of each, so a shell-quoting mistake or a typo in the file is diagnosable from one command
instead of a stale-log hunt. Hand-editing the file works just as well as the CLI: `h9k config set`
is the guided path, not the only one. A running daemon binds configuration once, at startup, so a
change — from either path — takes effect on the next `h9k daemon stop` / `h9k daemon start`, the
same as changing an environment variable would.

The review stage composition (Decisions Log #129) — which pre-PR review stages a run gets:
`full-pipeline` (default, both lenses every cycle plus the mandatory final full pass),
`adversarial-only`, `conformance-only`, `skip-final-pass`, or `none` — resolves the same
`task > project > node > compiled default` order as the review-cycle caps, but is resolved once,
at each run's own dispatch, and frozen for that run's whole lifetime rather than re-checked live:
a mid-run change reaches only the task's next run, never the one already in flight. `h9k config
set` is the node level (no clearing word); `h9k project set` and `h9k task add`/`revise` carry the
identical option (`'default'` clears a project or task override back to the level above). A value
that removes a load-bearing guarantee — Decisions Log #92's mandatory pre-merge fresh-context read
(`skip-final-pass`, `none`), or a lens's own attention budget (`adversarial-only`,
`conformance-only`, `none`) — is refused at set time unless acknowledged with
`--accept-reduced-review`, which prints the consequence being accepted. `h9k task show` prints
the composition a given run actually ran under; `h9k project show` and `h9k config show` print
their own level's override.

`h9k daemon status` prints the identical resolution, but it names what a daemon *started right
now* would pick up, not what the already-running process actually started with — and that gap
is not limited to the `(env: …)` origin. An autostarted daemon in particular never sees a
`Hall9k__` variable at all, since `DaemonEnvironment.InheritedVariables` carries only `PATH` and
the `HALL9K_*` redirection variables into the LaunchAgent, so an `(env: …)` origin there may not
match what it started with. The config-file and default tiers have the same gap for a different
reason: they are read from disk fresh on every invocation, which makes them fresh relative to the
*file*, not to the *running process* — a running daemon binds configuration once, at startup, so
if the file is created, edited, or removed afterwards, `h9k daemon status` shows the file's
current state while the daemon keeps running on whatever it read when it started.

`h9k update` never touches the config file. `h9k install` touches it in exactly one case — merging
in `connectionString` when nothing resolves yet anywhere in the [precedence chain](#postgres)
above and nothing is already listening on `127.0.0.1:5432` (Decisions Log #118) — and otherwise
leaves it alone the same as update does; a missing file is created (with defaults, and only the
settings you asked to change) the first time `h9k config set` needs it, and it says so.

#### Every key in the `hall9k` section

The section is plain JSON, every key is optional, and `h9k config set` leaves a key it does not
know about untouched when it writes, so a hand-edited setting survives:

```json
{
  "connectionString": "Host=127.0.0.1;Port=5432;…",
  "hall9k": {
    "maxConcurrentTaskRuns": 2,
    "defaultModel": "claude-opus-5-5[1m]",
    "orchestratorModel": "sonnet",
    "modelByRole": { "build": "sonnet", "review": "claude-opus-5-5[1m]", "reviewVerify": "sonnet" },
    "maxComplianceReviewCycles": 3,
    "messageIdlePollMinSeconds": 120,
    "pollInterval": "00:00:10"
  }
}
```

The keys `h9k config set` writes are these. A key with an environment variable is a `Hall9k__`
option from the tables above, so the environment outranks the file; a key with none is read from
the file alone.

| Key | `h9k config set` flag | Environment variable | Default |
|---|---|---|---|
| `connectionString` (top level, beside `"hall9k"`) | none; written by `h9k install`, by `h9k doctor`, or by hand | `HALL9K_CONNECTION_STRING` | none |
| `maxConcurrentTaskRuns` | `--max-concurrent-task-runs` | `Hall9k__MaxConcurrentTaskRuns` | 1 |
| `maxConcurrentAgentSessions` (legacy) | `--max-concurrent-agent-sessions` | `Hall9k__MaxConcurrentAgentSessions` | 3, converted to 1 run |
| `sessionCapPerRun` | `--session-cap-per-run` | `Hall9k__SessionCapPerRun` | 3 |
| `defaultModel` | `--default-model` | `Hall9k__DefaultModel` | `claude-opus-5-5[1m]` |
| `orchestratorModel` | `--orchestrator-model` | none | falls back to `defaultModel`, then `claude-opus-5-5[1m]` |
| `orchestratorEffort` | `--orchestrator-effort` (`default` clears it) | none | unset, so the model's own default decides (no fallback to `effort` or any dispatch effort) |
| `effort` | `--effort` (`default` clears it) | `Hall9k__Effort` | unset, so each model's own default decides |
| `effortByRole.build`, `.review`, `.fix`, `.synthesis`, `.refinement`, `.publication`, `.courier`, `.securityPreflight`, `.challenge` | `--effort-build`, `--effort-review`, `--effort-fix`, `--effort-synthesis`, `--effort-refinement`, `--effort-publication`, `--effort-courier`, `--effort-security-preflight`, `--effort-challenge` (`default` clears one) | `Hall9k__EffortByRole__Build`, `__Review`, `__Fix`, `__Synthesis`, `__Refinement`, `__Publication`, `__Courier`, `__SecurityPreflight`, `__Challenge` | blank, and `challenge` has a floor of `high` |
| `effortByRole.reviewVerify`, `.reviewFinalFullPass` | `--effort-review-verify`, `--effort-review-finalpass` | `Hall9k__EffortByRole__ReviewVerify`, `__ReviewFinalFullPass` | blank, falling through to `effortByRole.review` |
| `modelByRole.build`, `.review`, `.fix` | `--model-build`, `--model-review`, `--model-fix` | `Hall9k__ModelByRole__Build`, `__Review`, `__Fix` | blank |
| `modelByRole.synthesis`, `.refinement`, `.publication` | `--model-synthesis`, `--model-refinement`, `--model-publication` | `Hall9k__ModelByRole__Synthesis`, `__Refinement`, `__Publication` | blank |
| `modelByRole.reviewVerify`, `.reviewFinalFullPass` | `--model-review-verify`, `--model-review-finalpass` | `Hall9k__ModelByRole__ReviewVerify`, `__ReviewFinalFullPass` | blank |
| `modelByRole.courier` | `--model-courier` | `Hall9k__ModelByRole__Courier` | blank, with a floor of `claude-sonnet-5-5` |
| `modelByRole.challenge` | `--model-challenge` | `Hall9k__ModelByRole__Challenge` | blank, with a floor of `claude-opus-5-5[1m]` |
| `modelByRole.securityPreflight` | `--model-security-preflight` | `Hall9k__ModelByRole__SecurityPreflight` | blank, with a floor of `claude-opus-5-5` |
| `maxComplianceReviewCycles` | `--max-compliance-review-cycles` | `Hall9k__MaxComplianceReviewCycles` | 3 |
| `maxAdversarialReviewCycles` | `--max-adversarial-review-cycles` | `Hall9k__MaxAdversarialReviewCycles` | 4 |
| `maxFinalFullPassRounds` | `--max-final-full-pass-rounds` | `Hall9k__MaxFinalFullPassRounds` | 2 |
| `lifetimeReviewCycleBudget` | `--lifetime-review-cycle-budget` | `Hall9k__LifetimeReviewCycleBudget` | 20 |
| `reviewStageComposition` | `--review-stage-composition`, with `--accept-reduced-review` for a value that drops a review guarantee | `Hall9k__ReviewStageComposition` | `full-pipeline` |
| `spendBudgetTokens` | `--spend-budget` (`none` clears it) | `Hall9k__SpendBudgetTokens` | unbudgeted |
| `spendPeriod` | `--spend-period` | `Hall9k__SpendPeriod` | `week` |
| `messageActivePollMinSeconds`, `messageActivePollMaxSeconds` | `--message-poll-active-min`, `--message-poll-active-max` | `Hall9k__MessageActivePollMinSeconds`, `__MessageActivePollMaxSeconds` | 15, 25 |
| `messageIdlePollMinSeconds`, `messageIdlePollMaxSeconds` | `--message-poll-idle-min`, `--message-poll-idle-max` | `Hall9k__MessageIdlePollMinSeconds`, `__MessageIdlePollMaxSeconds` | 30, 45 |
| `autoPrReviewMintHoldSeconds` | `--auto-pr-review-mint-hold` | `Hall9k__AutoPrReviewMintHoldSeconds` | 300 |
| `sessionContainment` | `--session-containment` | `Hall9k__SessionContainment` | `true` |
| `interactiveClaimStaleAfterDays` | `--interactive-claim-stale-after-days` | none | 3 |
| `inviteExpiryHours` | `--invite-expiry-hours` | none | 72 |
| `lessonPromptMaxLessons` | `--lesson-prompt-max-lessons` | none | 15 |
| `lessonPromptMaxCharacters` | `--lesson-prompt-max-characters` | none | 4000 |
| `lessonPicker` | `--lesson-picker` (`off`, `shadow` or `on`) | none | `shadow` |
| `releaseChannel` | `--release-channel` (`cleared` or `all`) | none | `cleared` |
| `releaseCheckIntervalHours` | `--release-check-interval-hours` (whole hours, 1 to 8760) | none | 6 |
| `launchTexts` | none; `h9k orchestrator launch-text set` writes it | none | none; `launch-text show` prints a computed default |

Every other `Hall9k__` option in the tables above has no flag and no dedicated key in this table.
Its file key is its option name without the prefix, in camelCase, with a duration written as a
string (`"leaseTimeout": "00:02:00"`).

#### Which model runs what

Hall9k runs two kinds of session on a model, and each has its own chain that you can change without
touching the other.

**Agent sessions** are everything the daemon spawns: the build, review, fix, synthesis,
refinement (a plan's, from `h9k plan start`), publication, and courier sessions. Each resolves its model at dispatch, most specific
first, and the resolved value is recorded on the dispatch event as an observed fact of the run:

1. The task's own override (`h9k task add --model`, `h9k task revise --model`).
2. The project's model (`h9k project set <name> --model`).
3. The node's default for that session's role (`h9k config set --model-<role>`).
4. The node's `--default-model` (`Hall9k__DefaultModel`).
5. The platform fallback, `claude-opus-5-5[1m]`, which is what applies when nothing above is set.

A model is an exact id (`claude-opus-5-5`, `claude-sonnet-5-5`, or a context variant such as
`claude-opus-5-5[1m]`) or a tier alias (`fable`, `opus`, `sonnet`, `haiku`); an exact id is the
stabler choice, because an alias is re-pointed as new models ship. The word `default` is never a
model name. Passed to a node or project option, it clears that level, so the levels around it decide.
`--default-model` is the bottom of the chain and exists so the platform never inherits whatever
your personal Claude Code default happens to be that day (Decisions Log #33); clearing it puts the
platform fallback back. Note that step 2 outranks step 3, the same order as effort (the further down, the higher the
priority): a project's `--model` wins over the node's model for any role's sessions. Two review
passes have a narrower node-level knob than the review role. `--model-review-verify` sets a
Verify-shape pass and `--model-review-finalpass` sets the mandatory final full pass; each sits under
the task's override and the project's `--model` and above `--model-review`, and left blank each
falls through to whatever the review role resolves.

The feed courier is the one role with a floor of its own. Its chain is the project's
`--model`, then the node's `--model-courier`, then `claude-sonnet-5-5`. It never reaches
`--default-model`, and it has no task level because a courier runs with no task. That floor is why
`--model-courier default` does not clear to the platform default the way every other
`--model-<role> default` does: it removes the override and leaves the courier on the deliberately
cheap `claude-sonnet-5-5`, unless the project sets a `--model` of its own. Because the project's model
outranks the node's, a project `--model` chosen for builds also lifts the courier above a cheaper
`--model-courier`.

The draft challenge (`h9k task challenge`) has the same floor-not-default shape. Its model chain is the
project's `--model`, then the node's `--model-challenge`, then `claude-opus-5-5[1m]`; it never reaches
`--default-model`, and a draft's own model does not move it. Its effort chain is the project's `--effort`, then the
node's `--effort-challenge`, then `high`; it skips the node-wide `--effort` and a draft's own effort. So with
nothing configured a challenge runs on Opus 5.5 at high effort on any node, whatever that node's default model,
node-wide effort, or other roles' settings say. The Refinement role is deliberately not reused for it, because
refinement falls through to the node default and the rule would not hold on a node with a cheaper one.
`--model-challenge default` leaves the role on that floor. A challenge holds no run slot: the node runs one at a
time above its run ceiling, and `ChallengeTimeout` bounds each.

A plan's discovery session (`h9k plan start --idea`) runs on the same role chain with no setting of its own: `--model-refinement`
and `--effort-refinement` cover both sessions, and `h9k config show` says so on those rows. A plan's refinement session
(`h9k plan start`) uses the Refinement role as it stands, with no floor of its own: its model
is the project's `--model`, then the node's `--model-refinement`, then the node's `--default-model`, and its effort
follows the same chain through the project's `--effort`, `--effort-refinement`, and the node-wide `--effort`. A draft's
own model or effort does not move it. On a node whose role values are blank the session therefore runs on whatever the
node's default is, so set `--model-refinement` and `--effort-refinement` before the first plan if you want it on a
particular tier. A plan's sessions hold no slot against the node's run ceiling or the project's, because a plan has no
run or lease to count: the node runs one refinement session at a time on a loop of its own, bounded by
`PlanRefinementTimeout`, so with a challenge at most two such sessions run above the ceiling. While the node's launch
hold stands, its spend budget is spent, or the project's max parallel tasks is 0, a plan starts no refinement session and
requests no challenge, and `h9k plan show` says which. The session's tokens are recorded under the model it ran on and
appear in the spend lines of `h9k status` and `h9k config show`; a discovery session's tokens ride its plan's own stream, so like a
courier's they stay on the node that spent them, and a project purge carries them forward into the spend total.

A plan's refinement session and a draft challenge read the same checkout, the project home's own `dev/`, and the daemon brings
it up to the remote base branch before a session starts. It does not do that while another session is reading it, because
moving the tree would change what that session was told to test against: the later session is told the checkout was left
where it stood and may be behind, and says so in its report.

The child commands a plan runs, `h9k task revise` and `h9k task publish`, are run from the `h9k` installed at
`~/.hall9k/bin`, then from the daemon's `PATH`, and never from the build in `src/Hall9k.Cli/bin`. To exercise a plan end to
end from the development loop (`dotnet run --project src/Hall9k.AppHost`), install the build under test first with
`h9k install --repo <path>`. With no installed binary the revise fails to start and the plan parks as revision refused, or as
publish refused at the end, and an older install silently runs that older CLI instead of the build.

The lesson picker has no role of its own. It resolves its model and effort exactly as the courier
does for the same project and node, so `--model-courier` and `--effort-courier` move it too, and a
task's own `--model` or `--effort` never does. It is a small session (one turn, no tools) that reads a
task's objective, criteria and context and the lessons this node may put in a prompt, and answers with
lesson ids, most relevant first. `h9k config set --lesson-picker` takes three words. `off` runs no
picker and records nothing. `shadow`, the default, runs it once before the task's first build and
records the pick on the task (`h9k task show` prints the mode, outcome, the lessons picked, the ones
newest-first would have carried, the eligible count, the ids dropped from the answer, the model and
how long it took), while every prompt stays byte-identical to the one composed with the setting off.
`on` also puts the picked set into the build, follow-up, fix, rebase and gate-repair prompts and the
conformance review pass; the adversarial and Verify review passes keep newest-first. The setting is
read fresh at every prompt composition, so a change is in force at the next one with no daemon
restart, and a set picked under shadow never reaches a prompt after the setting moves to `on`. The
daemon waits up to `Hall9k__LessonPickerTimeout` (30 seconds) for the session. A session that cannot
start, ends in error or with no result, runs past that bound, answers with anything but ids, or leaves
no id standing never delays or fails the build: it dispatches on newest-first and the record says why.

The pull-request review pre-flight (idea 6be68ee2, finding 1, phase one) has the identical
floor-not-default shape. Before any pr-review dispatch cuts a checkout, this node now runs a short,
no-checkout security lap that reads the pull request's own changed-file list and diff hunks through
`gh` and judges whether it is safe to let the ordinary review persona plan check the pull request's
code out at all, an extra Opus session ahead of every pr-review, not a narrower knob under
`--model-review`. Its chain is the project's `--model`, then the node's
`--model-security-preflight`, then `claude-opus-5-5`; `--model-security-preflight default` leaves it
on that floor rather than clearing to `--default-model`, because this is the one session that reads
attacker-written text before any worktree or permission scoping to a real checkout exists.

**The orchestrator window** is the interactive Claude Code session you launch from a node's or a
project's home. It runs on the model its `recipes/settings.json` is rendered for, and that has its
own chain, deliberately not the one above, so changing the model dispatched agents run on does not
silently move your own window, and the reverse. For a project's window, most specific first:

1. The project's `--orchestrator-model` (`h9k project set <name> --orchestrator-model <model>`).
2. The project's `--model`, which is what every window followed before the orchestrator override
   existed.
3. The node's `--orchestrator-model` (`h9k config set --orchestrator-model <model>`).
4. The node's `--default-model`, as recorded in the config file.
5. The platform fallback, `claude-opus-5-5[1m]`.

The node's own window (the one in `~/.hall9k`) uses only steps 3 to 5. Two details are worth
knowing. The node levels are read from the config file alone, because the orchestrator model has no
environment variable, so an exported `Hall9k__DefaultModel` moves your agents but never your
window. And a project's `--model` outranks the node's `--orchestrator-model` for that project's
window, so give a project its own `--orchestrator-model` when you want its window pinned. `default`
clears either override.

**The window's reasoning effort is the identical idea, one lever shorter.** It resolves as the
project's `--orchestrator-effort` (`h9k project set <name> --orchestrator-effort <level>`), then the
node's `--orchestrator-effort` (`h9k config set --orchestrator-effort <level>`), then the model's own
default — nothing else. There is no "project's `--effort`" rung and no `--effort`/per-role fallback
the way the model chain has a `--model` one: every dispatch effort (a task's own, a project's
`--effort`, the node's per-role values, and the node-wide `--effort`) is deliberately absent from
this chain, so a node running a high `--effort` for its dispatched sessions never finds its own
window silently raised the first time this file re-renders. The model chain's own project `--model`
rung exists only because every window ran on the agent-dispatch model before `--orchestrator-model`
existed; this effort setting carries no such history to preserve, so it has no equivalent step.
Unset at every level, `recipes/settings.json` carries no `effortLevel` key at all, exactly as it
always has. `default` clears an override at whichever level it was set.

`h9k config show` prints the node's resolved orchestrator model and effort and where each came
from, and `h9k project show` prints a project's, naming whether the project's own override, the
project's `--model` (for the model only — effort has no such rung), or the node's resolution
decided. The file is re-rendered whenever the answer could have changed: by `h9k install` and
`h9k update` for the node's own `recipes/settings.json`; by `h9k config set` when it is given
`--default-model`, `--orchestrator-model`, or `--orchestrator-effort`; by `h9k project add` and
`h9k project init` for a project's; and by `h9k project set` when it is given `--model`,
`--orchestrator-model`, or `--orchestrator-effort`. A project window that follows the node is
caught up at its next `h9k project init`, since `h9k config set` re-renders the node's file alone.
A scoped session launched with `--settings recipes/settings.json` inherits this effort unless its
own launch line passes `--effort`.

### Per project and per owner

Settings resolve most-specific-wins, and each chain always ends somewhere explicit. The review
re-request policy resolves **project over owner over the node default**. The agent model resolves
**task override, then the project default, then this node's per-role default, then the node's
`--default-model`** (which is the platform fallback, `claude-opus-5-5[1m]`, until you change it), and
the resolved value is recorded on the dispatch event as an observed fact of the run.
[Which model runs what](#which-model-runs-what) has the whole story, including the separate chain
for the orchestrator window.

```bash
h9k project set myproject --verify "build=dotnet build" --verify "test=dotnet test"
h9k project set myproject --verify-gate-filter "test=Category=RequiresDocker"
h9k project set myproject --verify-gate-paths "vitest=Web/react-apps/customer-portal/"   # run the vitest gate only when the diff touches that directory; NAME=none clears it
h9k project set myproject --model claude-opus-5-5
h9k project set myproject --orchestrator-model sonnet       # the model this project's orchestrator window runs on; 'default' clears it
h9k project set myproject --orchestrator-effort high        # the effort this project's orchestrator window runs at; 'default' clears it
h9k project set myproject --commit-style narrative
h9k project set myproject --max-parallel-tasks 2
h9k project set myproject --priority high
h9k project set myproject --skip-permissions true
h9k project set myproject --link "api-conventions=https://…"
h9k project set myproject --jira PROJ
h9k project set myproject --backlog github-issues
h9k project set myproject --backlog-routing "triage,backend"   # routing guidance: the label list for github-issues, free text for jira
h9k project set myproject --primary-tracker github          # which reference wins when a task adopts both a GitHub issue and a Jira card; 'none' clears it
h9k project set myproject --claim-gate tracker-assignee     # a linked card's own assignee is what hands out work; 'off' is the default
h9k project set myproject --ci none                         # this project runs no CI; 'required' is the default
h9k project set myproject --merge-method semi-linear        # close each pre-approved branch with a merge commit; 'rebase' is the default
h9k project set myproject --merge-method squash             # collapse each pre-approved pull request into one commit on the base
h9k project set myproject --auto-pr-review first            # off, normal (the default), first, or now: what a review request assigned to you starts
h9k project set myproject --auto-pr-review-here off         # this node only, never replicates: it keeps recording requests and mentions but mints no review and dispatches no follow-up lap; the team speed above still governs every other node
h9k project set myproject --review-requires-membership on   # require a declared hall9k team member on a public repo, for review requests, mentions and a watched pull request's review feedback (h9k pr feedback); 'default' reads the repository's own visibility fresh every sweep
h9k project set myproject --rerequest-review on
h9k project set myproject --branch-template "{key}-{slug}"
h9k project set myproject --writing-conventions "Plain sentences. No em dashes. No AI attribution."
h9k project set myproject --take-policy ask                 # park a member's cooperative take request for a person instead of answering it
h9k project set myproject --take-timeout 60                 # minutes a take request waits before --force is named; 'default' restores 30
h9k project set myproject --non-executable-path "assets/**/*.png"   # add a glob to the paths whose diffs skip the verification gates; 'default' clears your additions
h9k project set myproject --design-review-drive off         # the designer persona reads the diff only; on is the default
h9k project set myproject --qa-review-drive on              # the QA persona may drive the running product; off is the default
h9k project set myproject --security-review off             # the Security persona and the pre-PR Adversarial security areas; on is the default
h9k project set myproject --discover-run-skill              # ask the daemon to rediscover how to stand the project up locally
h9k project set myproject --orchestrator-feed actionable    # how much history the orchestrator feed carries; transitions is the default
h9k project set myproject --courier-max-wait 120            # ceiling in seconds on the feed courier's batching wait; the default is 60
h9k project set myproject --close-linked-issue never        # whether true closeout closes a task's GitHub issue; when-all-tasks-close is the default
h9k project set myproject --never-close-labels epic,adr     # labels that force 'never' for an issue that carries one

h9k owner set --rerequest-review on
h9k owner set --voice-skill my-voice
h9k owner set --persona engineer --persona qa
h9k owner set --display-name "Ada Lovelace"                 # this machine's own default, beneath every project with no entry of its own
h9k owner set --display-name "Ada L." --project myproject   # that project's own entry, outranking the default
h9k owner set --display-name '' --project myproject         # clears the project's own entry so the default applies again
```

`h9k owner set --voice-skill <name>` names the skill the owner writes in, and every prompt seam
where a session composes text a human reads as theirs (a pull request description, a review-thread
reply, a commit message, a posted review finding, a drafted reply to a GitHub mention) then tells
that session to load it and its matching context before writing. The skill is the owner's own,
referenced by name and never copied anywhere, so it has to already exist in the owner's user skills
(`~/.claude/skills/<name>`) or in a project home's `skills/`. `--clear-voice-skill` forgets it.

`h9k owner set --persona engineer|qa|designer` declares the review personas this member holds — the
lens a pull request assigned to them is reviewed through. The option is repeatable and replaces the
whole declaration, so pass every persona in one command; `--clear-personas` declares none, which is
the ordinary case and reads as the engineer's review. The pr-review task the assignment mints runs
one review session per declared persona on its single worktree and branch, and its findings report
carries one section per persona. All three prompts are registered, so a declaration always runs
the review it asked for; a persona added to the set before its own prompt exists is named in the
report and in `h9k task show` as skipped rather than silently ignored.

A fourth persona, Security, reviews every pr-review task regardless of what the assignee
declared — it is not a member's own choice of lens, it is a standing project setting,
`h9k project set <project> --security-review on|off` (**on** by default), and `h9k owner set
--persona` refuses it outright since there is nothing for a member to declare. Its own session
checks the diff for injection, secrets handling, authentication and authorization, unsafe process,
file, or network use, dependency changes, and CI or release workflow changes, and its section
lands in the findings report alongside the declared personas' own. It never drives the product, so
neither `--design-review-drive` nor `--qa-review-drive` has an equivalent for it. A pull request
whose every changed path matches the project's own non-executable-path set skips it for that
reason — a diff that touches nothing buildable or testable cannot introduce the classes of defect
it hunts for — but a change to a CI or release workflow file never matches that set, so it is
never skipped on that account.

The same `--security-review` switch governs the pre-PR review too: with it on (the default), every
Adversarial pass, in Discovery and in the final full pass, also reads the diff for those six areas
and tags each finding it makes there `kind=security`, which is graded and routed like any other
finding of its severity and scope and is named as a security finding in the findings document the
fix session reads. Turning the switch off removes the areas from the Adversarial prompt from the
next pass on, with nothing recorded on the run. A review stage composition that runs no Adversarial
pass (`ConformanceOnly`, `None`) does no pre-PR security reading, whatever the switch says.

`h9k owner set --display-name '<name>' [--project <project>]` names what teammates see for this
member: a label only, never part of any trust or cross-check decision. With `--project`, it sets
that project's own entry; without it, it sets this machine's own default, which every project with
no entry of its own falls back to. Owner settings are per machine, so the default is this
machine's, not this owner's everywhere. The value is trimmed and a blank value clears it; otherwise
it is 1 to 64 characters with no control characters. The effective value is written into the
affected project's own node file (the named one, or every joined project when the default changed),
which `h9k project members` shows under a member's root fingerprint; naming a project this node has
not joined is refused.

The QA review reads the pull request through blast radius rather than correctness: it maps what
the diff changes, what sits next to it, and the flows crossing either, grades every entry as
covered, owed a new automated end-to-end test, or owed a human walk-through, and runs the
project's end-to-end tests on the review checkout. Whether it may also launch the running product
and drive it through browser automation is the project's own setting, `h9k project set <project>
--qa-review-drive on|off`, and it is **off by default** — turning it on is standing consent that a
review starts a real process on this machine on every pull request, not just the one you are
watching. With it off, anything the review would have needed the running product for comes back as
a walk-through for a person. A project with no run skill drives nothing whatever the setting says.

The designer persona's review has the matching setting, `--design-review-drive on|off`, and its
default is the opposite: **on**. A design review that never looks at the running product is judging
markup rather than an experience, so with the setting on it starts the app on the review's own
worktree from the run skill, on an ephemeral port it reports, walks the changed user-facing flows,
screenshots what it finds, runs an automated accessibility audit on each screen, and tears the app
down again. Like the QA setting, it starts a real process on this machine, so a project that does
not want that for every design review turns it `off`, and the report then says the product was not
seen rather than leaving a reader to assume it was. With no run skill the review is static whatever the setting says, and the report names which of
the two reasons applied. `h9k project set <project> --discover-run-skill` asks the daemon to
compose the run skill again after the repository's launch story changes; the answer arrives on the
daemon's next run-skill sweep, not in that command.

Both the QA and the design review end by offering to run the branch locally so you can walk it
yourself, whenever the project has a run skill. The review never acts on that offer. You answer it
in your orchestrator window, and the window runs `h9k task run-local <task>` — the report's own
closing block carries the task, run and worktree, so you name nothing. It follows the run skill on
that review's own checkout, stops and tells you whenever a step needs you (`--continue` resumes),
takes an ephemeral port where the launch command has somewhere to put one, and prints the address.
`--stop` ends it, and it comes down on its own when the task closes out or the worktree is removed.

A task can link to both a GitHub issue and a Jira card. When `h9k task add` is handed both to
adopt, one of them is the **primary** and the other the secondary. The primary keeps the claim
gate, the branch key, publish, the closeout close, and every tracker write; the secondary is shown
and linked and gates and writes nothing. `--primary-tracker github|jira|none` sets the project's
default choice, and `h9k task add --primary-tracker` overrides it for one task. A task that adopts
both with neither set is refused, because nothing would say which reference wins.

`--non-executable-path <glob>` adds to the set of paths that need no build or test. Before any
verification gate runs, the daemon classifies every path the run's branch changed against its base
(deletions and renames included), and when every one of them matches the set, the project's gates
are skipped outright and a fact is recorded naming each path and the rule it matched. A diff of
nothing but prose then does not pay for a full build and test cycle to prove it cannot break the
build. The set starts from a compiled default that no command can remove: `*.md` anywhere, `docs/`,
`.claude/skills/`, and `.claude/commands/`, with `.claude/templates/`, `AGENTS.md`, and `PLAN.md`
carved back out, because they are prompt source and doctrine files that this platform's own tests
check. Your additions only widen it. Repeating the option replaces the whole list of your
additions, `default` clears them, and a glob starting with `!` is refused. A glob ending in `/`
matches everything under that directory from the repository root, a glob with no `/` matches by
file name at any depth, and anything else matches against the full path.

`--verify-gate-paths "NAME=GLOB[,GLOB...]"` scopes one gate to a path set, so a diff confined to one
part of a split repository runs only the gates that can observe it. Repeat the flag for more than
one gate; `NAME=none` clears a gate's set, and a gate with no set runs on every pass exactly as it
always has. On each verification pass the daemon decides every scoped gate against the changed-path
list the non-executable skip above already reads, which is the whole branch against its base (or
against its stacked fork point), never only the latest fix lap's commits. Paths that match the
project's non-executable set are dropped first, so a README edit never wakes a scoped gate. A scoped
gate runs when at least one remaining path matches its set, and otherwise it is recorded as skipped,
which `h9k task show` prints as "skipped (path scope)". When every configured gate is skipped this
way the pass still counts as passing, with a note saying no gate's path set matched the diff. When
the changed paths cannot be read, or the list is empty, every gate runs whatever its path set.

A path set uses the same glob rules as `--non-executable-path`: a glob ending in `/` matches
everything under that directory from the repository root, a glob with no `/` matches a file name at
any depth, and anything else matches the full path. A glob starting with `!` is an exclusion that
wins over every positive glob in the same set, which is allowed here even though
`--non-executable-path` refuses it. A set needs at least one positive glob, because one made only of
exclusions would skip its gate on every run, a glob cannot contain a comma, and a glob that starts with `/` or `./` or contains a backslash is refused, because git reports repository-relative paths with forward slashes and such a glob could never match one. The shape that scopes
a backend gate away from a front-end directory is `"**,!Web/react-apps/customer-portal/"`, and the
gate for that directory is `"Web/react-apps/customer-portal/"`. A positive glob that misses a path
skips its gate, so a directory prefix ending in `/` or the exclusion form is the safe shape; a glob
such as `a/**/b` needs at least one directory between `a` and `b`, so it does not match `a/b`.

The path set is part of the gate's configuration, so changing it holds runs on a node until that
node accepts the new set with `h9k project accept-gates`, and `h9k project set --verify-gate-paths`
on its own is refused against a gate set the node has not accepted. `h9k project accept-gates` and
`h9k project show` both print each gate's path set. A fleet node on an older binary drops the field
it does not know and runs every gate, which is the safe direction. A bare `--verify` rebuilds the
list without path sets (the command prints which gates lost one), so pass `--verify-gate-paths` in the same call to keep them. Changing only a gate's path set never re-runs that gate against a clean checkout of the base branch, since a path set does not change what the gate's command does.

A session's own gate checklists name a scoped gate's path set too, so an agent does not run a gate its branch's diff cannot reach: the build's recompose checklist, a delegated contractor's two gate lists, the rebase-family verification checklist and the review-fix self-check each print an ordinary scoped gate's command, then its path set, then one rule. The rule says to run the gate only when this branch's changes against its base, committed or not, touch a path the set matches (a `!` entry wins), to run it when unsure whether a path matches, and otherwise to leave it to the daemon's own verification. That judgment covers every changed path, where the daemon drops the non-executable set first, so an agent runs a gate at least as often as the daemon would; the daemon's own pass stays the authority. A host-coupled gate's line, the review lens's list of gates that already passed, and the QA review's checks section do not carry the rule.

A pre-approved task's merge gate (`h9k task set-pre-approved`) waits, after a head is pushed, up to
`Hall9k__ChecksRegistrationSettleWindow` (15 minutes by default) for GitHub to report even one
check run. An empty check rollup is indistinguishable from a repository that genuinely runs no CI
until that window elapses, and it is *still* indistinguishable afterward, so it is never merely
trusted as "no CI" on its own. Past the window, the gate parks the task instead, naming the command
below, unless the project has already declared it. `--ci none|required` is that declaration
(default `required`): `none` is a standing statement that this project runs no CI at all, and every
pre-approved task then merges past a still-empty rollup exactly as it always did; `required` (or
never setting it) means an empty rollup past the window is treated as unproven rather than green,
and the task parks naming `h9k project set <project> --ci none`. That setting only changes how the
next task's own gate reads a still-empty rollup; a task already parked on this reason stays parked
until it is merged by hand or granted another attempt with `h9k pr resolve`. Inside the window
nothing changes either way; the gate simply waits for the next sweep to check again.

A pre-approved task's merge follows the project's merge method, a team setting every node reads
alike. The default, `h9k project set <project> --merge-method rebase`, rebase-merges. `--merge-method
semi-linear` merges with a merge commit, and only when the pull request's head already contains the
base branch's tip; the commit's subject is the pull request's title and number, and its body is the
description with images reduced to links. A branch behind its base is rebased onto the base tip
by the daemon itself, in the run's retained worktree, and force-pushed; it spends no merge attempt.
The merge then waits for the rebased head's own checks (and, with no check registered yet, for the
checks-registration window measured from that push, even under `--ci none`), and is pinned to that
head. A rebase that stops on a conflict is a replay conflict: the branch's tip merges cleanly, so
GitHub reads it as mergeable, but one of its commits conflicts when replayed onto the base. It takes
the rebase follow-up a conflicting pull request takes, keyed on the inspected head. The task parks
naming `h9k pr resolve <task> --rebase` only when the rebase cannot be completed for another reason:
it changes nothing, the worktree is missing or unusable, the fetch or the push fails, or GitHub
reports a base other than the project's own. The park reason gives the rebase's own reason. On the
default `rebase` method the same replay conflict shows up as GitHub refusing the merge with "This
branch can't be rebased". That refusal spends no merge attempt; the daemon tries its mechanical
rebase onto the project's base, force-pushes a clean result with no reopen, and otherwise
dispatches the same rebase follow-up. Either way the follow-up's reason says the branch could not
be replayed commit by commit onto its base although GitHub reports it mergeable, says which read
saw it, and names `h9k pr resolve <task> --rebase`. When the per-obstruction cap or the lifetime
automatic-closeout ceiling refuses that follow-up, the run parks with the same sentence at the head
of its reason. `--merge-method squash` collapses each pull request into one commit
on the base, with the same subject and body, written onto the base's current tip, so a branch
behind its base still merges and needs no rebase or up-to-date protection. GitHub completes every
merge, and the daemon never pushes to
the base branch, so branch protection that forbids direct pushes keeps working. On a semi-linear
project, turn on GitHub's "Require branches to be up to date before merging" protection as well: the
daemon checks the head just before it merges, but only GitHub can refuse a merge when the base moves
in between. A repository that does not allow merge commits, or squash merging on a squash project,
fails the merge through the ordinary merge-failure budget.

`h9k project show <name>` prints every setting a project runs by, alongside how it is registered.
Ask `h9k project set --help` for the current list and what each value means.

### One setting that lives on the repository, not in Hall9k

**If you stack tasks (`h9k task add --stacked-on`), turn on automatic head-branch deletion in the
repository: Settings, Pull Requests, "Automatically delete head branches".** GitHub retargets the
open pull requests stacked on a merged branch onto the base branch only when GitHub itself deletes
that branch. A raw ref deletion — `git push origin --delete`, which is what closeout used to do
unconditionally — closes those children instead, with nothing on their timeline but
`base_ref_deleted`. That is how PR #338 was closed six hours after its parent merged, 2026-09-13.

Closeout reads the setting (`gh api repos/{owner}/{repo} --jq .delete_branch_on_merge`) before it
deletes anything and skips the remote deletion where GitHub owns it, saying so in the log
(Decisions Log #186).

Where the setting is off, or could not be read, Hall9k deletes the merged branch from origin itself,
but it first asks GitHub for the open pull requests based on that branch, in the repository `origin`
pushes to. If there are none, it pushes the deletion. If there is at least one, or the list could not
be read, it pushes nothing and the merged branch stays on origin. An unread list includes any project
whose `origin` is not on GitHub, uses an SSH host alias, or has more than one push URL. The
daemon log then carries one warning naming the branch and the pull requests found, or the error that
stopped the read. Nothing retries the deletion: delete the branch by hand once no open pull request
is based on it. The rest of closeout is unaffected.

Cleanup never moves a pull request's base. What happens to each pull request left on the branch
depends on who owns it:

- **A stacked child at review on this node** is retargeted onto the project's base and replayed by
  the closeout sweep. Where the existing rules park a stacked child instead, the sweep parks it: for
  example, when the parent merged somewhere other than the project's base, or the child's replay
  budget is spent.
- **A stacked child with a lap running** reaches that same sweep once the lap has pushed.
- **A parked or interactive child** stays on the merged branch with its pull request open, until
  somebody moves it.
- **A pull request that no task on this node owns** is left for whoever owns it.

### A project's own run ceiling

`--max-parallel-tasks <N|default>` caps how many of one project's **task runs** may be live at
once — the same denomination as the node's own `--max-concurrent-task-runs`, so a run's review and
fix sessions never count separately (they are that run's own sessions, bounded per run by
`--session-cap-per-run`). Its motive is pacing token spend: a project capped at 1 serializes its
work, so a week's allocation spreads across the week rather than burning down in a day. It is not
a token reducer — the same work costs the same total — it is a token pacer (Decisions Log #140).

It is a **ceiling, never a reservation**. Nothing is set aside for an idle project, and a project
whose cap exceeds its share simply fills whatever the node ceiling and the other projects'
activity leave free. Over the cap, the dispatcher defers a claim exactly as it defers one over the
node ceiling: the task stays `Queued` — no error, no park — and both the daemon log and `h9k
status` name which limit held it (`project cap 1 of 1` versus `node 2 of 2`), so a queue state
never has to be reconstructed. Interactive claims (`h9k task drive`, `h9k task start`) count
against no project cap, the same zero-run rule they already have at the node level.

`0` is **pause**: deliberate and sticky, for a project that is broken, budget-frozen, or shelved.
Its ready tasks are held even while the node sits idle, runs already live finish normally, and
**nothing raises the cap on its own** — the forgotten-pause footgun is answered with visibility
rather than automation, so `h9k status` prints an unmissable line naming the project, how many
ready tasks it is holding, the free slots they could be using, and the command that resumes them.
`default` clears the cap so the node ceiling alone decides, which is what an untouched project
does. A change lands on the next dispatch cycle: the cap lives on the project's own stream, so
unlike the node's settings it needs no daemon restart.

```bash
h9k project set myproject --max-parallel-tasks 1        # serialize this project's runs
h9k project set myproject --max-parallel-tasks 0        # pause it; nothing unpauses it but you
h9k project set myproject --max-parallel-tasks default  # uncapped again
```

`--max-parallel` survives as a hidden alias of the same setting, so old muscle memory and scripts
keep working: it does not appear in `h9k project set --help`, it accepts the same values (a number,
`0`, or `default`), it writes the runs-denominated cap, and the command says so when it is used.
Passing it together with `--max-parallel-tasks` is refused if the two values disagree. A value
recorded under the old session-denominated `--max-parallel`, which nothing ever enforced, is
**retired rather than converted** — carrying its number into a setting that *is* enforced would
throttle a project on a number nobody chose under enforcement. `h9k project show` and
`h9k project set` both name that retirement wherever a project still carries one, and such a
project is uncapped until you set the new ceiling yourself.

### Who gets the next free slot

A cap says how many runs a project *may* hold. Which project actually receives a slot when
several are ready is a separate question, and the answer is a **rotation** (Decisions Log #141):
whichever eligible project has gone longest without a dispatch takes the next free slot, its own
rank then oldest assignment deciding which of its tasks takes it (Decisions Log
#188) — a follow-up lap past its first pull request outranks a retry or hand-back,
which outranks a plain first claim. Eligible means ready work under every applicable limit — a
project at its own cap, paused at 0, or with nothing assigned is skipped without consuming a turn.
Nothing has to be configured for this, and on a single-project node with no rank difference among
its ready tasks it is plain oldest-first.

What it looks like on a node of two, with both projects holding queues: a stable one-and-one
split, alternating, and a project reaches beyond one slot only when the other has nothing ready.
On a node of one it is strict task-by-task alternation, so a lone task on project B queued behind
a five-task wave on project A runs `A, B, A, A, A, A` — it cuts in at the first slot boundary
rather than waiting out the wave.

`--priority high` is **focus**: while that project has ready work it wins every free slot over
every lower tier, and the moment its queue drains the others resume with no command from you.
That self-release is the whole difference from a cap of 0:

| | `--priority high` | `--max-parallel-tasks 0` |
|---|---|---|
| Means | drain this one first, then carry on | never run this one |
| Ends | by itself, when the queue drains | only when you raise the cap |
| Other projects | wait their turn | unaffected |

`--priority low` is the mirror: a slot only when no higher tier has ready work, so a standing
queue elsewhere can hold it indefinitely. `normal` is the default and the tier the rotation itself
runs in; rotation applies *within* a tier. Like the cap, a tier lives on the project's own stream
and lands on the next dispatch cycle with no restart.

```bash
h9k project set myproject --priority high     # focus: drain this one first, then release itself
h9k project set myproject --priority default  # back into the rotation with everything else
```

**Nothing preempts.** Ordering decides only who receives the next *free* slot; a run already live
always finishes, whatever you change mid-flight. And every claim says in one sentence why that
project won — `longest unserved of 2 project(s) — last dispatched for at …`, `priority high
outranks the rotation …`, or `the only project with ready work under every applicable limit` — so
any dispatch decision can be reconstructed from the daemon log alone, the same way every deferral
already names the limit holding it.

`--verify` does more than record the gates: each one is run once, right there, against a clean
checkout of the project's own base branch, before it is ever attached to the project. A gate that
cannot pass there refuses the whole `project set` command, naming the gate, its command, and its
output — a gate that was never going to pass would otherwise fail every future run the same way a
real regression does, costing a full agent session and a human diagnosis before anyone notices the
gate itself, not the agent's work, is what is broken. `--accept-broken-gate` records it anyway,
with a loud warning printed at the moment: a run that later fails that same gate then says it also
fails on clean base, rather than reporting a bare gate failure a second time.

```bash
h9k project set myproject --verify "build=dotnet build" --verify "test=dotnet test" --accept-broken-gate
```

### How git reaches GitHub, and where the token travels

A git call the daemon starts that talks to a remote (`fetch`, `push`, `ls-remote`, `clone`, `pull`)
does not ask your credential helper for a login when the project's `origin` is on
`https://github.com/`. The daemon reads the token of the project's confirmed GitHub account (the
same read the `gh` calls use, so `gh auth token` runs once every two minutes, not once per git
call) and gives it to that one git process through git's per-call environment configuration. The
helper in your own `~/.gitconfig` (typically `!gh auth git-credential`) is switched off for
`github.com` alone, so `git-remote-https` never starts `sh` and `gh` for the call. On Windows that
was five of the seven kernel access tokens each credentialed call kept until reboot.

- **Scoped to github.com.** The keys are `credential.https://github.com.helper` (empty),
  `http.https://github.com/.extraHeader` (the token) and `http.https://github.com/.followRedirects`
  (`false`). A GitHub Enterprise host, GitLab, Azure or an ssh remote gets none of them and runs your
  helper as before.
- **Redirects.** git refuses a redirect under those keys, so a call that needs one (a renamed
  repository) fails and is retried once without the keys, which is the old behaviour. The redirect
  is remembered for two minutes per working directory, during which calls from it run without the
  keys from the start rather than failing with them first. A token git rejects is dropped, read
  again once and retried; when that fails on authentication or a redirect, or no token can be had,
  the call runs without the keys. When gh cannot produce the token at all, that is remembered for
  half a minute, so the calls in between start no extra gh process.
- **Per call, never ambient.** The token goes into the environment of that git process, not the
  daemon's own environment, which every agent session inherits, and not gate commands, `gh` or
  `ssh-keygen`. git's own child processes (hooks, auto-maintenance, a credential helper for another
  host, git-lfs) inherit the keys for the length of the call. `GIT_TRACE_CURL`, `GIT_CURL_VERBOSE`,
  `GIT_TRACE_REDACT`, `GIT_TRACE2_CONFIG_PARAMS` and `GIT_TRACE2_ENV_VARS` are removed from these
  calls, because each can write the header to a log. A `trace2.configParams` setting in your own
  global git config is not reached by that; do not set it to match `http.*`.
- **A full crash dump of `h9kd` can now contain a GitHub token.** The token is held in the daemon's
  memory (the two-minute cache) and, for the length of a call, in the environment block of the git
  process it started. A crash dump taken of either is as sensitive as `gh auth token`'s output:
  keep them where you would keep that. The h9k CLI does the same for the ledger and message calls it
  makes through the shared code, for as long as that command runs.

## What "needs you" means

The **needs-you** section of `h9k status` is the whole point of the pane. What identifies a row
in it is the **cause line underneath**, not the Status column: that column keeps the lifecycle
word (a run that stopped before pushing still reads `Working`, one that stopped with its pull
request open reads `Delivered`, work nothing has claimed reads `Published`, a failed run reads
`Failed`). There is no needs-a-human word in the nine, and `--state NeedsHuman` is refused, so
read the line beneath the row rather than grepping the column for a state.

Each cause is quoted from a record rather than inferred, and each carries the lever that clears
it:

| The cause line says | What happened | The lever |
|---|---|---|
| the pre-PR review loop's own park reason | The loop spent its automatic fixes, a fix session disputed a finding, or the task's lifetime review-cycle budget is spent (a park that can fire on a run that converged cleanly, spending no fix budget at all) | `h9k review resolve` |
| "Interactive mode is on for this task: …" | The task's interactive-mode flag is on, and the run reached one of the review loop's own four routine phase boundaries — build done to review, review verdict to fix, fix to re-review, gates to pull request — which hold for the human's recorded go rather than advancing on their own | `h9k review proceed`, `h9k review resolve` to redirect the boundary instead of merely approving it, or — at the review-verdict-to-fix boundary and the gates-to-pull-request boundary only — `h9k review fixed` once you have committed your own fix in the worktree, or `h9k task skip-to-pr` to open the pull request now and skip the rest of review (every boundary except gates to pull request, recorded as a manual override). The park reason itself names the ones that apply, with the exact command for each |
| "This task has a human gate: …" | The task was marked with `--human-gate`, automated review has settled, and the run is held before its GitHub pull request opens, with nothing pushed. When the daemon sends a run back here because the branch moved, or the worktree held uncommitted work, since the park, the reason instead begins "The pull request was not opened:" and offers the choices that still fit what changed | `h9k review brief` to read the briefing, then `h9k review proceed` to approve, `h9k review resolve --needs-fixes "<what to change>"` or commit by hand and `h9k review fixed` to change it, `h9k review resolve --merge-ready --reason "<why>"` to open it over your own commits without another review pass, or `h9k task abandon` then `h9k task add --evolved-from` to discard it. [The human gate](cli.md#the-human-gate) has the whole contract |
| a changes-requested fix lap's disagreement park | A human reviewer requested changes, the fix lap fixed what it agreed with, and it disagreed with one finding — so it posted nothing about that one and drafted a reply for you instead. The reviewer has heard nothing yet. | `h9k review resolve` with one of `--post-reply-as-written`, `--post-reply "<your text>"`, `--post-nothing` — plus your ordinary verdict |
| "A review-feedback follow-up answered a thread a person opened and posted nothing" | A thread lap declined or routed a thread a person opened — a question counts, and so does one asked beside an approval — and drafted the reply rather than sending it. The line names the thread, the disposition, and the drafted words; `h9k task show` prints them whole. Nothing was posted and nothing was pushed. | the same three reply choices, plus your ordinary verdict |
| closeout's own park reason | The same obstruction survived its automatic-lap cap without clearing, or the pull request's lifetime automatic-closeout budget is spent | `h9k pr resolve` |
| the recorded dependency failure | A blocker died, so the dependent stays `Blocked` rather than silently unblocking | recover the blocker, as the recorded reason names |
| the agent asked a question and stopped | A run recorded a question and exited. `h9k ask` and `h9k answer` are Slice 2, so no command answers it | `h9k task show`, then decide it by hand |
| "`owner/repo#N` moved since your review: …" | A **pr-review** task whose posted review was waiting on its author, and the closeout watcher observed replies in the threads you opened — comments you did not write yourself — new commits pushed, or both. The line names both counts and how many of your threads are still unresolved, and says the *pull request* moved rather than naming an author, because who wrote a reply is not what the counts observed (Decisions Log #160). When you have submitted no review of your own on the pull request, the line reads "`owner/repo#N` moved: …" without "since your review". A review you then post on GitHub by hand returns the task to Waiting and clears the line | `h9k pr review <pull-request> --since-my-review` reads only what changed since your review — that command takes the pull request, never a task id; `h9k task abandon <id>` stops watching |
| "`owner/repo#N`: `<login>` tagged you — …" | A **pr-review** task whose pull request GitHub reports a fresh comment mentioning this install's own login on — auto-pr-review's second trigger (Decisions Log #178). A mention that *minted* this task has its answer folded straight into the ordinary findings report, under its own "You were asked" section — there is no separate lap, since the mint's own review session was asked to answer it directly. The mint's review session is asked only when the stored comment tags this install's own login, read from `gh` at launch the way a follow-up reads it; a comment that tags someone else, or a login `gh` cannot read, dispatches the review without that request, so its report has no "You were asked" section and its park line names no mention. A mention that *attached* to an already-live task, other than one from the pull request's own author on a task already waiting on it (see the next sentence), instead gets a bounded follow-up lap — dispatched only by the node the task is placed on (auto-pr-review places every task it queues on the node that minted it; a task with no placement falls back to the fleet's lowest-id node), capped at `Hall9k__AutoPrReviewMentionFollowUpCap` laps over the task's lifetime, on the `Hall9k__AutoPrReviewMentionFollowUpCooldown` cooldown between laps, and honouring the same spend budget an ordinary dispatch does — that reads the tagged comment against the review already done and parks an addendum beside it; every other node still attaches the mention but never dispatches, naming `h9k pr review --since-my-review` as the manual lever instead. Because the task is placed, no peer claims it from the queue either, so a review placed on a node that is down waits for that node to come back, or for `h9k task assign <id> --node <node>` to move it. A follow-up launches only when the comment, as stored, tags this install's own login and was not written by it; a comment that fails either check (or a login `gh` cannot read) is skipped before any session starts, the skip is recorded on the task, and the task goes back to the state it held before the claim. When the comment's author is the pull request's own author (matched by login, case-insensitively) and the task is already waiting on its pull request (AwaitingAuthor or NeedsHuman with the follow-through open), nothing is claimed or launched at all: the author is answering your review, and reading one reply does not need a session that analyzes the whole pull request. The mention is recorded on the task with its own outcome, never counted toward the follow-up cap, and `h9k status` shows a needs-you row saying the pull request's author answered your review, who replied, the reply's first three non-blank lines (at most 300 characters, shown as quoted text and never placed in any prompt), and a link to the comment, with `h9k pr review <pull-request> --since-my-review` as the lever for a reply like "fixed, look again". The row leaves the board once the task is Done or Abandoned. A mention from anyone else, and an author's mention on a task still holding an unwalked report, behave as described above. `h9k task show` names the comment's author ("Comment by"), its link ("Comment link") and the login it tagged ("Tagged login") on separate rows. Either way the line names the pull request, who tagged you, and the first line of their comment | `h9k task show <id>` for the report or addendum path, then walk it with the `walk-pr-review-findings` skill and resolve with `h9k review resolve <id> --merge-ready` once the drafted reply is directed |
| "`owner/repo#N`: answers `<login>`'s comment on your own pull request …" | A **pr-review** task auto-pr-review minted for a mention on a pull request **this install's own login wrote**, and the answer lap it ran (decision `dce39370`). A mention on your own pull request never starts a review of your own work, for two reasons: the review-request trigger can never reach a pull request's own author, so a review of your own change is not something the platform ever offers you, and you already hold the context (why the change exists, what it was meant to do) that the 2f079bcd ruling wanted a review to supply before a reply. So the task is a short, bounded lap that reads the one comment against the checkout and drafts a reply, with no findings report and no second review session. The task's objective reads "Answer `<login>`'s comment on your own pull request `owner/repo#N`", and `h9k task show` carries an "Answers" row saying only the drafted reply runs. Every dispatch of the task is that lap or nothing, including a retry and the one after a deferred or skipped launch; if its first launch is refused (for instance `gh` cannot read this install's login) the task fails with the reason rather than going back to the queue, and `h9k task retry` runs the lap again. Everything that gates any other mention mint applies unchanged: the no-backfill cutoff, the setting, the membership gate, the hourly mint cap, the fleet hold, the launch hold and the spend budget. The mention is recorded as its own outcome (`AnswerOnlyTaskCreated`, or `AnswerOnlyTaskCreatedParked` when the membership gate holds it for `h9k task queue`) and the daemon log's "observed a mention" line says the same. A mention on a pull request someone else wrote still mints the full review, and one on a pull request a live task of yours already covers still attaches as the row above describes. An answer-only task ends at resolve: resolving it (`h9k review resolve --merge-ready`, or `h9k pr approve` / `h9k pr request-changes`) completes it as Done with the pull request URL on the completion, and nothing watches the pull request afterwards, so your later pushes to your own branch raise no needs-you row and no "moved" notice. This is the one exception to the wait the rows around it describe (Decisions Log #178 keeps that wait for a full review). A new comment on the same pull request after that mints a fresh answer-only task | `h9k task show <id>` for the addendum path, then walk the drafted reply with the `walk-pr-review-findings` skill, post it only on your own go, and resolve with `h9k review resolve <id> --merge-ready` |
| "`<title>` was minted but not queued: its author is …" | A **pr-review** task auto-pr-review minted on a public repository, but the pull request's own author (or a bot) is not a declared hall9k team member, so the membership gate published it without queueing it (security review idea 6be68ee2, finding 1) — no worktree, branch, or session exists yet. The line names the author's login and numeric GitHub id, the project's own declared member ids, whether the head is a fork and its owner, and the changed-file count | `h9k task queue <id>` — the same command that starts any other published task nobody has queued |
| why the run failed, composed from what was recorded | The run itself failed | `h9k task retry` / `resolve` / `abandon` |
| the pull request is open and the task is not queued | A follow-up reopened the task and it was then unassigned or dequeued, so nothing will claim it | `h9k task queue` |
| no run record is watching it for a merge | The pull request is open and no run is left to observe the merge | the pull request itself |
| the run ended without a merge being observed | The run that owned an open pull request failed, or that pull request was closed unmerged | `h9k pr resolve`; when the pull request was closed unmerged, `h9k task abandon <id> --reason "…"` instead, since nobody can merge it and walking away is what clears the row |
| an interactive claim (`h9k task drive`) last recorded activity — or was claimed and has not recorded a touch since — long enough ago | An [interactive claim](#working-a-task-interactively) — including a [start-it-mine claim](#a-deliberate-human-kick-off) made with `h9k task start`, which raises the identical row — has sat past `interactiveClaimStaleAfterDays` with no attached session observed on this machine; nothing reclaims it, this is only a nudge | `h9k task drive <id>` if it is still yours, or `h9k task handback <id>` to finish it headlessly |

That is what the composer can say today, not a closed set: every cause is read off a record, so a
new record adds a line here. Read the cause, then `h9k task show <id>`, then `h9k logs <id>` if
the cause is not already enough. These rows exist precisely because the platform refused to guess,
so answering them is a decision, not a formality.

Two things the pane deliberately keeps out of this section. A **stalled** row (live work whose
stream has gone silent, or whose recorded process is gone) gets its own section directly below,
because a silence is a different question from a park. And a `Delivered` row whose only
outstanding ask is the merge itself stays under Delivered: its attention column says it wants
you, but moving every open pull request into needs-you would empty the group a reader scans for
exactly that.

A building row whose recorded process is gone does not need you while the daemon is running. A
run's monitor can crash (a database timeout or outage, for example) and leave the run unwatched,
but the running daemon re-attaches such a run on its own within one dispatch cycle: a session that
wrote its result is completed from it and goes on to verification, and one that died without a
result is failed with its stderr tail, so `h9k task retry` can take it. A run whose monitor keeps
crashing is failed after a few crashes instead, with the last crash's message as its reason; every
crash while the daemon runs counts, but a run whose most recent monitor ended without crashing is
re-attached rather than failed. So a
row that stays "the recorded process is gone" means the daemon itself is not running: start it
(`h9k daemon start`) and the row resolves.

There is one more thing the pane can say, and it is not needs-you either: **waiting but handled**.
A task whose blockers are all still alive, or a pull request the closeout monitor still owns the
next move on, renders dim as its own level. It is there so you can consciously ignore it.

**Waiting** is its own section for the same reason (Decisions Log #160): a pr-review task whose
review you have posted and whose author has not answered yet reads `Waiting` in the Status column,
with the pull request named and the count of your own still-open threads beside it. Nothing is being
asked of you while the ball is in the author's court, and the moment it comes back — a reply, a
push, a re-requested review, or a fresh GitHub comment mentioning this install's own login — the
row moves to needs-you with the line above. One pr-review task per pull request per install stays
waiting until the pull request itself merges or closes, whether or not anything was ever posted to
it: every review thread being resolved no longer reaches Done by itself (Decisions Log
#178), because a task that closed out just because it had nothing left to watch
would leave a later mention with no live task to attach to, and would mint a redundant second one
instead. `h9k task abandon <id>` remains the one early exit. It is counted under **Delivered** in
the rollups — at that granularity both mean "an open pull request this install is watching" — and
reached by `--state waiting` for the column, `--state attention-waiting` for the group.

### What the distributed-team model adds to `h9k status`

A fleet or a team adds a handful of lines to the pane. They are not rows in the task groups above:
each prints on its own line ahead of the groups, and the ones that need you say which command
answers them. Read them the way you read a cause line.

| The line says | What happened | The lever |
|---|---|---|
| `Take requested <id> <objective>`, followed by the asking node (with the owning member's own label appended when this node knows one) and its reason, and a note that N minutes have passed once it is overdue | A member's node asked this node for a task it holds, and the project's `--take-policy` is `ask`, so the request is parked for you. Nothing was released. Only the holder and the requester see it | `h9k task grant <id>`, or `h9k task refuse <id> --reason "<why>"`. `grant` refuses while a run of the task is live here, naming `h9k run kill` |
| `Take requested <id>` naming the node you are waiting on (with its owning member's own label appended when this node knows one), then `Take timed out <id>` once no answer has come in N minutes | You asked another node for a task, and it has not answered; the timeout only changes the wording, since nothing expires | Wait for the answer, or once it reads timed out and you hold the owner role, `h9k task take <id> --force --reason "<why>"` |
| "N held elsewhere" in the header, and no line of its own | Tasks another node holds. Nothing is being asked of you, so they are counted and never listed here | `h9k task list --state attention-heldelsewhere` lists them, and `h9k task take <id>` asks for one |
| "catch-up outstanding for `<what>`", "catch-up for `<what>` declined by `<node>` at `<utc>`", or "catch-up holds N stream(s) tail-only" (a node named this way carries its owning member's own label in parentheses when this node knows one) | This node asked peers for history it lacks and is still waiting, was declined (shown for a day), or holds the tail of a stream without its start | `h9k task pull <id> --again` for a task's own stream, `h9k project pull <project> --since all` for a project's; see [Catching a node up](concepts.md#catching-a-node-up) |
| `N unread message(s)`, with `h9k messages` named as the way to see them | A note or a handoff nudge arrived from another node or a person. The mechanical take answers are not counted | `h9k messages`, then `h9k message show <id>` for the whole text, then `h9k message handle <id>` once it is dealt with |
| `sender <id> ignored`, followed by the reason | A node's outbox was read and set aside, because its key is not currently trusted in this project or an envelope failed its signature | `h9k project members <project>`; a node you expect to trust needs `h9k node vouch <node-id>` first |
| `fleet reconcile with <peer> for <project> STALLED`, with when it was asked and that it was re-asked once | A node of your own fleet was asked for everything it holds of the project, twice, and no answer has completed | `h9k project reconcile <project>` runs the exchange again |
| `unverifiable <kind> by <id> in project <p>`, followed by the owner root it was written under and the reason | A vouch, revocation, or membership write is in the ledger and was signed by a key the chain does not trust, so it was ignored and recorded. It never took effect | `h9k project members <project>` prints the same block. A stranger's write needs nothing; a teammate's that should have counted needs an invite or `h9k node vouch` |
| `<project> not joined yet`, with `h9k project join <project>` named | The project is registered here but this node has never joined its ledger, so nothing about it can be sent or trusted yet | `h9k project join <project>`, with `--invite <secret>` when someone else owns it |
| `root key rotated by <node>` | `h9k owner promote` landed a rotation in this project's own ledger, promoting `<node>`'s own vouched key onto its owner's ranked root-key set | Nothing required; this is informational. `h9k node revoke <heir-node-id>` from a node holding an earlier root key undoes a hijacked one |
| `rotation by <node> revoked by an earlier root key (<node>)` | An earlier-ranked root key voided the named rotation and everything built on top of it, the identical trust rule an ordinary fleet revoke already follows | Nothing required; a later re-promotion of the same node restores it, the same as a re-vouch |
| `rotation missing in <project>` | This node's own key holds a live root key somewhere else, but this project's own copy of the ledger has not caught up; a partial `h9k owner promote` fan-out | `h9k owner promote` again; the retry is idempotent and only writes to projects still missing it |

A task another node holds also says so on its own row in `h9k task show` ("held by node `<short-id>`
(owner `<who>`) since `<age>`"), where `<who>` is that member's own label with the short fingerprint
kept beside it (the display name, else the declared login, else the fingerprint's own short form
alone), unless it is this machine's own owner, who keeps the local name shown today with no
fingerprint appended. A queued task whose ledger holder is another node reads "waiting for its
ledger record's holder to clear" until the holder clears or the write that would clear it succeeds.

## Taking the wheel

Working a task interactively (below) is not a shortcut around the platform — it runs on a
doctrine of its own, settled in one design session on 2026-09-02 (idea fcaded0b, Take the Wheel
epic 9272e514) and worth knowing before the mechanics.

**Hall9k records only what it performs or observes.** A lifecycle transition happening outside
both — a human opening a plain Claude Code session in a worktree by hand, building, opening the
pull request, and merging it, telling Hall9k only afterward — is explicitly unsupported today:
that path is "at least not yet" rather than closed forever, so a future diligent-user mode is a
door left open, not one bricked shut. `h9k task drive` is not that bypass, even though a human's
own hands do the build: the claim that starts it and the `deliver`/`handback`/`release` that ends
it are both Hall9k acts, so the platform performs every transition even when a human types the
code in between.

**The front door.** `h9k task drive <id>` is how a person takes the wheel. It claims the task and prints
one line that starts a Claude Code session in the task's worktree, driving the task on the person's word
from the build through the review loop that runs before the pull request opens. The session reads the
platform's own record before each move, builds in the worktree or delegates the build, delivers on
request, and then stays on to answer each review pause with the person's decision. How much of the work
the person keeps is theirs to change at any pause, from doing all of it by hand to handing every phase to
the machine.

**Two modes.** Hands on the code: the human builds, in their own interactive session. Hands on the
judgment: agents build, review, and fix, and the human is only the arbiter at the boundaries.
Which mode owns the build is a free choice, revisable at any boundary in either direction, but the
choice only ever covers the build — review, fix, and closeout always run as headless agents,
whichever mode built the code. Interactive mode itself is a property of the *task*, not of one
claim, and it is `h9k task drive` and a deliberate `h9k task start` (below) that turn it on, the
moment either one claims the task — `start`'s own build is headless either way, but from that
claim on the run still parks at every boundary below for a human's go. Once it turns on it stays
on, across every later run, follow-up, retry, or reopen, until one of the two ordinary exit doors
in the verb map below (`handback`, or a default `release`) turns it off. Both of those need an
active interactive claim to act on, though, and a task can outlive one —
a headless follow-up dispatched under a real node claim while the flag is still on, or the task
already reached Done with its pull request open. `h9k task revise <id> --clear-interactive-mode`
is the fallback that clears the flag directly in either case, with no active claim required.

**Closeout while you drive.** The flag is also what closeout reads once the pull request is open.
With it on, closeout is analysis-only: it dispatches no lap and writes nothing to the branch or the
pull request (no mechanical rebase, no stacked retarget), and it reports instead. `h9k status` and
`h9k task show` show a needs-you row that names what it found and the go that matches it:

| The row reports | The go |
|---|---|
| Unresolved review threads, with a read-only triage's counts (fix, decline, route) and the path of its report; or that no triage ran, when the task is past its triage allowance (`Hall9k__CloseoutTriageCap`, 3 per task) | `h9k pr resolve <id>` |
| Failing checks, by name | `h9k pr resolve <id> --checks` |
| A conflict with the base branch | `h9k pr resolve <id> --rebase` |
| A changes-requested review, or a stacked parent that moved or merged | `h9k task revise <id> --clear-interactive-mode` |
| A pre-approved task whose merge is waiting for you | `h9k task revise <id> --clear-interactive-mode`, or merge it yourself on GitHub |

Each go hands the task back to automation: `pr resolve` clears the interactive flag in the same
append as its reopen and then dispatches its lap as it always did, so the follow-up and the
closeout after it run fully automatically, a pre-approved merge included. The first lap carries
the triage report in its prompt, fenced as data. Merge and close detection, the review observation,
the membership gate, the re-request of an errored Copilot review, and the countersign re-request
after a fix lap keep running while you drive.
A task that was already Done with the flag on when this shipped switches to this behavior at
upgrade; its row names the lever back to today's closeout.

**The verb map:**

| Verb | Command | Who's in charge afterward |
|---|---|---|
| **drive** | `h9k task drive <id>` | The human, on the build, and turns on the task's interactive-mode flag — see [Working a task interactively](#working-a-task-interactively) below. |
| **dispatch-the-phase** | `h9k task delegate <id> --note "<text>"` | Still the human: this delegates one phase (today, the build) to a headless contractor without touching the claim, the assignment, or interactive mode — `h9k task drive` resumes it once the contractor reports back (design ruling R6). |
| **handback** | `h9k task handback <id> [--first \| --now]` | The machine: this always ends interactive mode. Three pickup speeds — the default (normal rotation by assignment age), `--first` (next free slot regardless of age), or `--now` (immediate, ceiling-exempt). |
| **release** | `h9k task release <id> [--keep-interactive] [--unassign]` | The machine, same as `handback`, unless `--keep-interactive` is given — the one way to hand a task back headless while it still parks at every boundary. `--unassign` takes it straight to Published instead, atomically, keeping its assignee, so the task stays not queued and dispatcher-ineligible until a later explicit go (`h9k task queue`, `h9k task drive`, or `h9k task start`). |

**No resident agents.** An agent sends its report and ends normally rather than staying alive to
wait on a human's answer; the human's reply resumes it on the session mesh's own mechanic (a
message to a finished session wakes it from its transcript). A phase advances only on a recorded
approval event — `h9k review proceed`, `h9k review resolve`, `h9k review fixed` — never on an agent process's own
lifetime. This generalizes Decisions Log #5's ask-and-exit design (an agent calls `h9k ask` and
exits; `h9k answer` resumes it) from a single question to a whole conversation, and it also avoids
resident sessions accumulating — the 40-50GB memory morning is what that looks like.

**Interaction rules by role.** Every dispatched role can be reached directly through the session
mesh if a human chooses to — that is always allowed, never the default expectation. A build
session is written for it: steering it mid-build is ordinary conversation. A review lens defaults
to running untouched, but may be interacted with too — asking it "tell me what you're finding"
changes how it reports, not what it judges. This doctrine states the cost of doing that rather than
the platform refusing it: a human's presence shifts what a reviewer attends to (the observer
effect), and that is a known, accepted trade for a human who chooses to make contact, not a reason
to forbid contact. Messaging an already-completed session is the one universal hazard: it resumes
that session from its own transcript, so a run the daemon already considers finished can wake up
and act inside a worktree the daemon believes is done.

**Every outside interaction is logged, regardless.** Whatever contact happens, Hall9k logs it
unconditionally through `h9k task log-interaction`, even if the interacting party — the human
steering the contact included — asks otherwise, and flags it `--human-directed` when a human's own
call, not the agent's judgment, drove it — see Decisions Log #123 for the full mechanism. This is
best-effort, not enforcement: there is nothing to verify an interaction's record against the way a
Jira write is read back, but it keeps the record honest about who actually decided something.

**The thesis.** Hall9k, not HAL 9000: the system that always opens the pod bay doors. The honest
path is meant to be the easy path, and never the only one — advise rather than refuse, log rather
than hide, park on a recorded human decision rather than trust a process to still be listening.

## Working a task interactively

`h9k task drive <id> [--print-prompt | --direct-launch] [--acknowledge-unmet-dependencies] |
register-session | verify | deliver [--pr-summary <file>] | delegate | handback | release` (Decisions Log #103, #122, #124, #126, #127)

An operator can work a Published, Queued, or already-Blocked task in their own terminal instead of dispatching it
headless (Decisions Log #122). On a Published task assigned to nobody, `h9k task drive` queues it
for the operator's own owner and claims it interactively in one atomic event append, so the task is
never observably Queued for the dispatcher to claim in between. An unmet dependency — whether just
discovered here on a Published task, or already sitting Blocked from an ordinary `h9k task queue`
or a claim handed back or retried — warns rather than refuses (Decisions Log #128): the platform
names every open blocker, and `--acknowledge-unmet-dependencies` is the human's recorded override
to claim it anyway. Not needed twice: an acknowledgment this task already carries from an earlier
claim on the same still-open blockers is honored without asking again, and `h9k task show` names
whether a claim's own acknowledgment was given fresh or carried forward from an earlier one.
`h9k task queue` and `h9k task publish --queue` are unchanged and remain the headless dispatch
triggers — edges still gate automatic dispatch exactly as before; only this deliberate human claim
gets the warn-and-proceed path. Whichever state it entered from, the claim itself is held by the
human, not a process: there is no lease and no heartbeat reclaim, so
closing the terminal is a normal way to leave, and re-running `h9k task drive <id>` re-enters the
same worktree and branch, at any stage before the pull request opens.

By default, `h9k task drive` no longer launches anything itself: it prints the worktree path, the
branch, and one line to paste into a terminal. The line `cd`s into the worktree and starts Claude Code
with the run's settings file, a session name, `--dangerously-skip-permissions` only when the project
allows it, this node's build model and effort named explicitly (the pair a headless build of the task
would get; with no effort set anywhere it names none and says the model's own default applies), and a
task anchor written into the run directory. The anchor tells the session to register itself first, read
`h9k task next` before every move, advance nothing without the person's word, and carry out their
instructions as the verbs: build here or `delegate`, `deliver` then `h9k review proceed`, or `h9k review
fixed`. It also carries the project's writing conventions, because the session writes commits and the
pull request summary under the owner's login, and names `recipes/task-drive.md` in the project home when
that file exists, and maps "skip straight to the PR" to `h9k task skip-to-pr`, which the session runs only on the
person's explicit word, writing the reason itself (`--reason-by-agent`) or passing `--no-reason`. On re-entry the line resumes the registered session's conversation, keeping the
anchor, settings, model and effort, with the fresh line printed beneath it for when the conversation
cannot be found. The session's first act is `h9k task register-session <id>`, which records its process
identity (read from `CLAUDE_PID`, Claude Code's own environment variable) the way a direct launch's own
launch-time recording always did; this is what lets the double-booking and liveness guards below
recognise it. A session that never registers gets the same honest no-op every guard already had for a
claim nobody ever recorded a session against: nothing blocks a second entry, but nothing is silently
overwritten either. `register-session` is accepted at every stage before the pull request opens, the
gates and the review loop included: after `deliver` it records the session and its name and nothing
else, so the run's state and the review sessions it already has are left as they are. A task whose pull
request is already open is driven too, as [Iterating on an open pull request](#iterating-on-an-open-pull-request)
describes.

`h9k task drive <id> --print-prompt` prints the starting prompt instead (Decisions Log #126), for a
person who pastes it into a session they start themselves; that prompt begins with the same
`register-session` act. Both `--print-prompt` and `--direct-launch` are refused once the task has been delivered, because the prompt they hand over is the build prompt and the pipeline owns the worktree by then; the default launch line is the path for that stage. `--direct-launch` keeps the prior behavior for one release: a plain
interactive Claude Code process launched and waited on by `h9k task drive` itself, recording its pid
the moment it starts, and resuming the most recently recorded session's own conversation on re-entry,
falling back to a fresh session, announced rather than silent, only when the recorded one cannot be
resumed (Decisions Log #124). It is refused on a machine where Claude Code resolves to a Windows script
shim (`.cmd`/`.bat`/`.ps1`), since the shim's `cmd.exe` cannot carry the prompt's embedded newlines
through its argv; the printed line and the pasted prompt are unaffected by that refusal, since neither
travels through an argv of its own.

Nothing reclaims a quiet claim automatically, but a long-untouched one is easy to forget about:
once it has sat past `interactiveClaimStaleAfterDays` (three days by default, [configurable
above](#daemon-operating-settings)) with no attached session observed on this machine, `h9k
status` nudges it into needs-you asking whether it is still yours or ready to hand off — never a
reclaim, only a question (Decisions Log #103).

| Command | What it does |
|---|---|
| `h9k task drive <id>` | Claims a Published, Queued, or already-Blocked task, or takes a task whose pull request is open back into an interactive claim on the pull request's branch ([below](#iterating-on-an-open-pull-request)) (assigning a Published one to your own owner in the same atomic event append), cuts the same branch and worktree headless dispatch would, and by default prints the worktree, the branch, and one line that starts a Claude Code session driving the task under a task anchor. `--print-prompt` prints the starting prompt to paste into a session started elsewhere instead, and `--direct-launch` opens a regular interactive Claude Code session itself, kept for one release. On a task you already hold, re-enters that same worktree and branch at any stage before the pull request opens, with a line that resumes the registered session's conversation (the fresh line beneath it as the fallback), or, under `--direct-launch`, resuming the most recently recorded session's own conversation, falling back to a fresh session, announced rather than silent, only when the recorded one cannot be resumed. A Done task whose pull request has merged or closed is refused. |
| `h9k task register-session <id>` | The driving session's own first act: records its process identity (from `CLAUDE_PID`) and name against the claim, the way a direct launch's own launch-time recording always did, at any stage before the pull request opens. Past the build it records nothing else. Refuses rather than guessing when `CLAUDE_PID` cannot be read. |
| `h9k task verify <id>` | Runs the project's verification gates on demand against the claim's worktree, recording the outcome on the run's own stream exactly as a headless gate pass would. |
| `h9k task deliver <id> [--pr-summary <file>]` | Pushes the branch (through the pull request opener's push guard, which refuses a branch someone else moved on origin) and hands the claim into the standard delivery pipeline — from here the run is indistinguishable from a headless one: gates, the pre-PR review loop, and the pull request all follow. `--pr-summary` names a file (a `Title:` line, a blank line, the description) that becomes the run's pull request summary, so the pull request is built from it exactly as from a headless session's. |
| `h9k task skip-to-pr <id> --reason "<text>"` | Opens the pull request at once, skipping any gates still owed, every review track, the final pass, and the settling gate. From the build it delivers as `deliver` does and records the override in the same step; otherwise it runs at any review park. The bypass is recorded on the run as a manual override naming who skipped what and why. Interactive-mode tasks only. |
| `h9k task delegate <id> --note "<text>"` | Dispatches a headless build contractor onto this same run, worktree, and branch for one phase — the claim, the assignment, and the interactive-mode flag are all untouched, so the task stays yours. Distinct from `handback`, which ends interactive mode; `h9k task drive <id>` re-enters the same worktree once the contractor reports back (design ruling R6). The claim's own registered session may run it, and the contractor then sends that session its claimed and done milestones. The contractor's record replaces the session's own, so that session runs `register-session` again once the contractor is done. |
| `h9k task handback <id>` | Releases the human claim and queues the task through normal dispatch, so a headless agent resumes the branch from wherever the operator left it. `--first` records the queue-first marker so the next free dispatch slot takes it regardless of assignment age; `--now` dispatches it immediately instead, ceiling-exempt, through the same mechanism `h9k task start` uses — refused together with `--first` (Decisions Log #127). |
| `h9k task release <id>` | Gives an untouched claim back to the dispatch queue. Refused once the worktree holds uncommitted files, or once the branch holds commits beyond the base branch — `handback` (to a headless agent) or `deliver` (yourself) is the lever once there is committed work. Clears the task's interactive-mode flag by default, the same exit door `handback` is — `--keep-interactive` preserves it so a later headless run still parks at each boundary. `--unassign` takes the same untouched claim straight to Published instead of the dispatch queue, in one atomic event — nobody can claim it in between, closing the race a plain release followed by a separate `h9k task unassign` cannot avoid. |

`drive` (on re-entry), `verify`, `deliver`, `handback`, and `release` are all refused while the
claim's own interactive session is still attached in another terminal — exit it first (Ctrl+D or
`/exit`). One exception: `verify`, `deliver`, `handback`, or `release` run from inside that very
session (the one it is blocked waiting on, not racing — recognised either by a direct launch's own
injected marker, or by a self-registered session's `CLAUDE_PID` matching its own recorded process)
is allowed to act on its own worktree. `drive` itself is never exempted, even from inside its own
session: re-entering spawns a second, concurrent session rather than blocking on the first, which
is exactly the collision this guard exists to prevent.

`drive` (on re-entry), `verify`, `deliver`, `handback`, and `release` are also refused when the
claim's session was recorded on a machine other than the one running the command — this machine
cannot check whether it is still attached there. Confirm by hand on that machine that the session
has exited (or that the machine is simply gone for good), then re-run with `--force` to proceed
anyway.

### Iterating on an open pull request

`h9k task drive <id>` also takes a task whose pull request is already open: a Done task, one whose run is
parked in closeout, or a reopened follow-up lap that has not started yet. It records a manual reopen and the
interactive claim in one append, so the dispatcher can never win the lap in between, keeps the existing pull
request, and puts the claim in the pull request's own branch through the same checkout a headless follow-up lap
uses. That checkout reuses the retained worktree or recreates it, fast-forwards a clean tree that is behind
origin, keeps a tree that is ahead of origin or holds uncommitted work, and resets a clean tree to origin only
when origin holds a tip the branch never held. After it, `drive` says in one line when it left the tree behind
origin or reset it. From a reopened lap only the claim is recorded: the lap's kind, threads, and read scope carry
into the session. It refuses while a headless follow-up session is still running on the task, and names it.

The task anchor for this stage names the pull request, the unresolved threads the session may read (the same
read scope a headless follow-up is given), what closeout last observed, the read-only triage report if
analysis-only closeout wrote one, and the project's commit style (a project that sets none takes
`Hall9k__DefaultCommitStyle`, which `drive` reads from the environment it runs in, since the CLI cannot read the
daemon's own configuration). Under the narrative style it offers
`absorb-review-fixes` and runs it only on your word. The commits belong in this worktree: a push to the branch
from another clone moves it on origin, and then `deliver`'s push guard refuses.

**Closeout stands down while the claim is held.** For the pull request's run it makes one state read per sweep
and nothing else: no lap, no rebase, no auto-merge, and the pull request's earlier run is not superseded. A merge
on GitHub is recorded on the claim's own run, which completes together with the task in one transaction and ends
the claim; the earlier run is retired in the same sweep. The worktree and branch are left in place while a
session is live in the worktree, it holds uncommitted work, or the branch holds commits the pull request never
carried (a merge at the pushed tip would otherwise leave them reachable from nothing), and the feed line for the
merge names the path. A close without a merge is recorded and shown, and the claim stays. The stand-down holds
whatever state the pull request's run is in: a run an automatic reopen already retired, or one that failed or was
killed after the pull request opened, is still read for a merge or a close for as long as the claim is held.

**Delivering returns it to closeout.** `h9k task deliver` runs the ordinary follow-up pipeline: the claim's run
is recorded as a follow-up, and the push goes through the same ancestor-or-reflog guard the pull request opener
uses (it refuses, with the reason, when origin holds a tip the branch never held), handed the task's recorded
pushed tip and followed by a `TaskBranchPushed` record. Because that push lands on the open pull request before
the gates and the review loop have looked at it, the pull request shows the new commits while they are still
being checked. Gates and the review loop follow, parking at each boundary while the interactive flag is on, then
the opener adopts the open pull request, the task returns to Done, and closeout resumes under its ordinary rules.
Delivering refuses when the branch holds nothing beyond the pull request's pushed tip, and names `release`.
`h9k task delegate` is refused at this stage, because a contractor is handed the build prompt; `handback` is the
headless way to finish the work.

**Two ways out without delivering.** `h9k task release <id>` returns the task to Done with its pull request, and
the pull request's earlier run is its current run again, so closeout's ordinary watch resumes. When an automatic
reopen had already retired that run, closeout has nothing to resume through, so the claim goes back to the reopened
lap instead (Queued, or Blocked behind its dependency), and the dispatcher runs it as it would have before the
claim. A triage report the reopen consumed is unread again after a release. It refuses when
the branch holds commits beyond the pull request's pushed tip and names `deliver` and `handback`; it clears the
interactive flag unless `--keep-interactive` is given, and `--unassign` is refused. `h9k task handback <id>`
queues a headless follow-up lap on the pull request's branch, which pushes the claim's commits and takes the full
review; it clears the flag, and `--first` applies as it does elsewhere. `--now` cannot start a deliberate headless
build for a follow-up lap, so on this stage it queues the lap through the ordinary queue instead. `h9k task start`
still refuses a task with a follow-up branch, and its refusal names `drive`.

## A deliberate human kick-off

`h9k task start <id> [--acknowledge-unmet-dependencies]` (Decisions Log #125)

A deliberate human kick-off dispatches a Published, Queued, or already-Blocked task on the spot, headless, instead
of dispatching it interactively (`h9k task drive`, above) or waiting on the dispatch queue. `start`
reuses `drive`'s own claim shape exactly — the same ceiling-exempt sentinel `NodeId`, so `verify`,
`deliver`, `handback`, `release`, the stale-claim nudge, and re-entering with `drive` itself all
accept a start-it-mine claim on the identical terms an interactive one already gets — but launches
the agent headless and detached (`claude -p`, Claude Code's own completion mode) under the
`<task-shortid>-build` name, addressable on the session mesh (`claude agents --json`,
`SendMessage`) the moment it starts, rather than attached to the caller's own terminal, and
returns as soon as the process is confirmed alive without waiting for it to finish.

Shares `h9k task drive`'s own warn-then-acknowledge shape for an unmet dependency, on a Published
task and on an already-Blocked one alike (Decisions Log #128): the platform names every open
blocker and advises, and `--acknowledge-unmet-dependencies` is the human's recorded override to
start anyway — recorded on the resulting claim and surfaced on `h9k task show` beside the blockers
it overrode. Not needed twice: an acknowledgment this task already carries from an earlier claim on
the same still-open blockers is honored without asking again, whichever of `start` or
`h9k task drive` gave it. `start` refuses Draft (publish it first), a pr-review task, a reopened
task's follow-up branch, and any task that already carries a live claim — there is no re-entry path
the way `h9k task drive` has one; a fresh claim is all `start` ever makes, and a fresh claim on an
already-Blocked task is exactly what its own Blocked entry is, not a re-entry.

The daemon does watch a start-it-mine run, unlike an ordinary interactive claim: the moment its
headless session exits, the platform reads the worktree itself and either delivers a clean,
committed tree automatically through the standard gates/review/pull-request pipeline, or — for
anything else, uncommitted files, no commits at all, the wrong branch checked out, git itself
unreadable, the process vanishing without ever reporting a result, or the agent reporting a plain
error — flags the task needs-you within seconds rather than leaving the row reading Working
indefinitely. A flagged claim then reads like an interactive one: the platform's own attention
pane leads with `h9k task drive` (to attach, printing the launch line by default, which does not by
itself clear the flag; the pasted session's own first act, `h9k task register-session`, or the
legacy `--direct-launch` path's own launch-time recording, is what actually clears it),
`h9k task handback`, or `h9k task release`, and includes `h9k task deliver` too whenever it is not
confirmed to refuse on the same ground the flag names: deliver runs the identical
uncommitted-files/no-commits check this flag's own reason can name, so it does refuse whenever the
reason names concrete stranded work, or a confirmed branch mismatch, on that same ground every
time — but on the variants where it would not refuse outright (an unreadable branch, an unreadable
git status, a vanished process, or a plain error result — none of which ever confirmed the tree
was bad), it may well succeed, so the platform advises it rather than withholding a lever that
could just work. `h9k task verify` stays available once attached (it reports uncommitted files
rather than refusing on them), but it is a diagnostic a human can run from inside `h9k task drive`,
not one of the levers that clears the flag itself. The same stale-claim nudge described above
fires once it has sat unattended past `interactiveClaimStaleAfterDays`. Whichever of
`h9k task drive`, `h9k task deliver`, `h9k task handback`, or `h9k task release` the human ends up
using is the only point anything on this node reads the session's own `stream.jsonl` back for a
flagged claim: it recovers the agent's authored handoff for a dependent task and records the
session's token usage against the node's periodic spend budget — the automatic-delivery path
above reads that same file itself instead, since it never reaches any of those levers.

Giving the claim back — `handback`, `release`, `retry`, or `pr resolve` reopening it — does not
land the task on Queued when the dependency snapshot the override acknowledged still names an
open blocker: only `h9k task queue` clears that snapshot, and claiming past a blocker
(`--acknowledge-unmet-dependencies`) never does, so the task lands Blocked instead until the
blocker actually closes out. Each command's own confirmation says which happened. The
acknowledgment itself stays on record for whichever command reclaims the task next — `h9k task
drive` or `h9k task start` on the resulting Blocked task both honor it without asking again
(Decisions Log #128).

## Holding a task and queueing it

`h9k task assign <id> [member]` only records who holds a task,
and `h9k task queue <id>` is the go signal; they are two verbs because holding a task and letting a dispatcher run it are two decisions
(Decisions Log #34). A Published task that is assigned but not queued reads `Assigned to <name> · not queued`
on `h9k status`, `h9k task list` and `h9k task show`, and its next step is `h9k task queue`. `queue` queues
for the task's assignee, or for you when nobody holds it, and refuses when another member holds it, naming
them and their hand-off (`h9k task assign <id> <member>`). `h9k task dequeue <id>` takes a queued or blocked
task back to Published and keeps its assignee, `h9k task unassign <id>` also lets go of the assignee, and
`h9k task release <id> --unassign` and a pre-flight park both leave the task Published with its assignee
kept. `h9k task publish <id> --queue` publishes and queues in one transaction, `--no-queue` (earlier
spelled `--no-assign`, still accepted) skips the interactive offer to queue, and `--assign` refuses with a
pointer to `--queue` for one minor release. A dispatched session may run none of `assign`, `queue`,
`unassign` or `dequeue`.

**Update every node before anyone relies on the new meaning.** This is a minor release, and the two halves
of a team do not move together, so three things hold until every node of every member is on it:

- A node that predates it still queues a Published task when `h9k task assign` runs on it, so an
  un-updated node's `assign` still queues the task. Nobody on an updated node can rely on `assign` meaning
  "I hold this" until every node of every member has updated.
- A node that predates the dequeue marker replays a dequeue as a full unassign: the task lands Published
  there, so nothing runs, but the assignee is cleared on that node. A node that has the assignee events but
  not the marker does the same.
- A node that does not know the assignee events skips them and keeps the creator fallback for that task, so
  its receive gate can refuse a revise or publish from an assignee who is not the creator. Update every
  node before anyone assigns or hands off to another member.

## The recovery levers

Nine recovery levers, plus the review lap's own two verdict commands at the bottom of the table. Picking the wrong one loses work, and the question that separates them is *what
actually failed*.

| Lever | Use it when | What it does |
|---|---|---|
| `h9k run kill <task-or-run-id> [--reason "…"]` | A run's live agent session needs to stop right now (shedding load before a reinstall or reboot, a session gone wrong mid-turn), but the task itself is still worth pursuing. Refused when `h9kd` is not running: a stopped daemon supervises nothing, and the detached agent from before the stop keeps running unsupervised until the next `h9k daemon start` adopts it. | Ends the run's own live process tree on this machine (never the owner's driving session once the run is past the build) and records the run **Killed**, never **Failed**: an honest, distinct terminal reason. The task lands exactly where any other run failure leaves it: **Failed**, with `retry`, `resolve`, and `abandon` all open below. Distinct from `h9k task abandon`, which is the task-level walk-away and never itself ends a live process; this is the run-level stop. |
| `h9k task retry <id>` | The task is **Failed** and the machinery is what failed (a daemon bug, a dead process, a rejected push, a deliberate `h9k run kill`). The work has to run again. | Requeues the task. The failure stays on the stream. The new run resumes the failed run's branch when it survived, or starts clean from the base branch when the artifacts are gone. A branch the failed run never pushed cannot be resumed from another machine: after `h9k task take --force` it exists neither locally nor on origin, so the retry starts clean and that work does not come with it. The command says what the stream records when both facts are on record, hedged on what it cannot check from there, and the run itself records the clean start for `h9k task show`. |
| `h9k task resolve <id> --reason "…"` | The task is **Failed** but the objective was met anyway: the work merged, or you finished it by hand, and only the bookkeeping died. | Ends the task Done on your attestation. `--reason` is required, because an attestation without a why is a guess. `--pr` records where the work landed, and, when it names a real pull request on the project's own repository, enrolls it in closeout's orphan sweep, so its later merge completes this task's closeout the same as any watched run — except on a pr-review task, whose `--pr` names the pull request it reviewed rather than one of its own and is never enrolled. Refused on another owner's task unless an Owner-role member names the holder with `--holder`, exactly as `h9k task abandon` does. |
| `h9k task abandon <id> --reason "…"` | You have stopped believing in the work, or a Done task's pull request was closed without merging and the task still reads Delivered and needs-you. Reaches every non-terminal state, drafts and published tasks included, and one terminal state: a Done task whose run recorded its pull request closed unmerged. Every other Done task, and an Abandoned one, is refused. | Terminal. Releases any lease. Nothing is deleted: the reason is the record. Also halts the task's in-flight run: no further review pass, fix session, verification gate, or park is ever dispatched for it. An interactive claim's run is concluded on its own stream (superseded) immediately; a headless run stays live until its own next dispatch attempt — its completion, a park, or a fresh spawn — finds the task Abandoned and retires it there instead of driving engines on work you already walked away from. Another owner's task is theirs to end: the command refuses unless your node's owner is the task's holder or assignee (or, for a task with neither, its creator), the same rule the receive gate applies, because a plain abandon of a teammate's task would otherwise end it fleet-wide or fork it. An Owner-role member may still end it on the owner's behalf with `--holder <name> --reason "…"`, both required together: `--holder` is the owner's label (the refusal names it), or at least eight hex characters of their root fingerprint, or the word `unknown` when this node cannot resolve whose task it is. The override needs the same Owner role and enrolled node that `h9k task take --force` needs, and the event records the root acted on behalf of and the reason. `h9k task resolve` and `h9k task unassign` take the same override, and `retry`, `draft`, `scope`, `share`, `set-private`, `set-pre-approved`, `release` and `handback` refuse another owner's task with no override. |
| `h9k task take <id> --reason "…"` (add `--force` for the override) | A task reads **HeldElsewhere**: another node holds it and that node cannot or will not finish it. Ask first; force only when the holder has gone quiet past the project's take timeout, you hold the owner role, and you have read the evidence the command prints. | Cooperative: the holder's node grants (releasing the ledger holder and reassigning the task to you) or refuses, per the project's take policy. Forced: overrides the ledger holder on a conditional write, stops the previous holder's live run as superseded by takeover (never Failed), and this node claims on its next dispatch sweep. The retry resumes that run's branch only if it was pushed; a branch that never left the other machine exists nowhere else, so the next run starts clean from the base branch |
| `h9k pr feedback <id> <feedback> --go` / `--decline` | `h9k status` lists a **NEEDS YOU** line for a changes-requested review or an unresolved review thread written by someone outside the project's roster, on a public repository or wherever `--review-requires-membership` is on. Closeout dispatched nothing for it and no session has read it. | `--go` has the next closeout poll dispatch one fix lap carrying that feedback and naming which comments the session may read, even if the head has moved since (a parked run dispatches nothing until `h9k pr resolve`, and a review or thread whose text was edited after it was held has its approval ended and is raised again for you to read afresh); `--decline` dispatches nothing. A pre-approved task does not merge while an item is undecided; declining a review releases that hold, and a declined thread stays unresolved and keeps holding it. The item also clears when GitHub no longer has the feedback. |
| `h9k pr resolve <id> [--checks \| --rebase]` | The row reads **Delivered**, which is a pull request open with the merge not yet observed, and review feedback, failing CI, or a conflict with its base branch needs another pass. | Dispatches a follow-up run onto the existing branch and resets the monitor's automatic retry budget. |
| `h9k review resolve <id> --merge-ready [--reason "…"]` / `--needs-fixes "<why>"` | A run parked **before** its pull request, in the internal review loop, waiting on your verdict. | `--merge-ready` runs one mandatory full-scope verification gate over the fix unless this tip was already gated at full scope (nothing merges on scoped green alone), and proceeds to the pull request only if it passes. `--needs-fixes` dispatches a fix session with your reason as its findings and restores the fix budget. `--merge-ready` is refused when the park is a disputed rebase conflict (nothing has been rebased yet, so there is nothing ready to merge) — only `--needs-fixes` applies there. Either verdict's reason is recorded on the task and carried into every later review pass as a settled ruling — except on a thread-dispute park, which settles a disputed thread before any reviewer ever read the diff and so is not recorded as a review ruling — so pair `--merge-ready` with `--reason` when you dismiss a finding rather than leaving the next fresh-context reviewer to rediscover it. On a changes-requested disagreement park, your verdict alone is refused: pair it with `--post-reply-as-written`, `--post-reply "<text>"`, or `--post-nothing` (see below). |
| `h9k review proceed <id>` | An interactive-mode task's run parked at one of the review loop's own four routine phase boundaries — build done to review, review verdict to fix, fix to re-review, gates to pull request — with nothing disputed, just the human's recorded go to continue. Refused on a park that is a dispute or a cap/budget reason; those still take only `review resolve`. | Appends the boundary approval and rings the daemon; the loop resumes exactly where it parked, recording no verdict of its own. `review resolve --merge-ready`/`--needs-fixes` still applies at these boundaries too, when the human wants to redirect rather than merely approve. |
| `h9k task skip-to-pr <id> --reason "<why>"` (or `--no-reason`) | An interactive-mode task is parked in the internal review loop, or still in the build, and you have decided it has earned its pull request without the rest of the pipeline. Refused at the gates-to-pull-request park (`h9k review proceed` opens the pull request there), at a park waiting on your reply to a human reviewer (`h9k review resolve` with `--post-reply-as-written`, `--post-reply`, or `--post-nothing` comes first, so the draft is never dropped unchosen), while a gate or review session is live, and on a pr-review task or a spike. | Records a manual-override event on the run and rings the daemon, whose next sweep opens the pull request with no gate run, no review or fix session, and no further interactive park. The event names who skipped, when, the reason (marked when the driving session wrote it with `--reason-by-agent`, or "no reason given"), and exactly what was skipped, and `h9k task show` and the orchestrator feed show it. It adds nothing to the pull request body, covers this run only, and a later run gets its full review. With neither `--reason` nor `--no-reason` a terminal is prompted and a shell with no terminal is refused. |
| `h9k review fixed <id> [--no-change "<why>"]` | An interactive-mode task parked at the **review-verdict-to-fix** boundary specifically — either side of the pull request — and you did the fix yourself in the run's worktree and committed it. No headless fix agent runs. | Records the fix, pushes the branch when a pull request is already open, and re-enters the loop at the same fix-to-re-review boundary a completed fix session lands on: the gates run over your commits, that boundary asks for your go, then a fresh review pass reads your commits scoped to the parked cycle's own head — exactly as a fix session's would have been. Spends no automatic fix budget and no cap a fix session consumes; the review cycle it opens counts exactly as one a fix session opens does. Refused over an uncommitted worktree, naming the files, and refused when the branch tip has not moved since the park unless `--no-change "<why>"` says why — that reason is recorded and carried into every later review pass as a dismissal, the way a `--merge-ready` reason is. `--no-change` is refused the other way too, over a tip that **did** move: your commits are that cycle's answer, and recording a dismissal beside them would tell every later pass that a cycle whose commits sit in the diff it is reading changed nothing. Refused at the other three boundaries, which have no verdict asking for a fix. |
| `h9k pr approve <task> --note "…"` / `h9k pr request-changes <task> --note "…" [--finding "<path:line: text>"]…` | A **pr-review** task whose review lap you are in (`h9k pr review`), and you have reached your verdict. Not a recovery lever — the ordinary end of a lap — listed here because it replaces `review resolve --merge-ready` for somebody who actually reviewed rather than merely walked the report. | Posts the GitHub review on the pull request's **current head** under your own login, the changes-requested one with every `--finding` as a line comment, then records the verdict, releases the checkout and parks the task on the pull request as **AwaitingAuthor** to wait for its author, exactly as `review resolve --merge-ready` does (Decisions Log #160, lifetime amended by Decisions Log #178): the closeout watcher polls it, flags it needs-you the moment the author replies, pushes, re-requests your review, or someone mentions this install's own login in a fresh comment on it — `h9k pr review <pull-request> --since-my-review` reads only what changed, and a mention dispatches its own bounded follow-up automatically, except that the pull request's own author answering your review gets a row and no run (the reply is shown with a link and the `--since-my-review` lever, because a run that re-reads the whole pull request to read one comment is the wrong default and the reply is what was useful). One pr-review task per pull request per install stays waiting until the pull request itself merges or closes, whether or not anything was ever posted to it; every review thread being resolved no longer reaches Done by itself, because a task that closed out just because it had nothing left to watch would leave a later mention with no live task to attach to. You stop watching early with `h9k task abandon <id>`, which records the walk-away rather than Done. `h9k task resolve` is **not** a lever here: as the row above says, it is the attestation exit from a Failed task alone and is refused on a waiting review. The post comes first, so a post that fails records nothing and you re-run. GitHub rejects the whole review when a finding names a line its diff does not contain — nothing is posted until every line is one it accepts. `review resolve --merge-ready` still parks a pr-review task waiting on its pull request, the same as this row, rather than completing it, when the report was walked and nothing needs posting. The one exception to all of this wait is an answer-only task (a mention answered on your own pull request, decision `dce39370`): it ends at resolve as Done with the pull request URL on the completion, whichever of these routes resolved it, and nothing watches the pull request afterwards. |

A branch obstructed only by a conflict with its own base does not always reach `pr resolve`
at all. Before dispatching the reopen-and-review follow-up, closeout tries a mechanical fix
first: a plain `git fetch` + `git rebase` onto the project's own base branch in the run's
retained worktree, with no agent session and no local build/test gate — GitHub's own CI on the
push is treated as the authoritative gate here, so a local run would only duplicate it. A clean
apply is force-pushed and the task is never reopened for it; anything else (a genuine conflict, a
missing or unusable worktree, a refused push, or a pull request retargeted to a base other than
the project's own configured one) falls back byte-for-byte to the ordinary reopen-and-review lap
described above, spending the same budget it always has (PLAN.md Decisions Log #131). The attempt
is always recorded, whichever way it goes: `h9k task show` prints a **Mechanical rebase** line —
`clean-pushed` when it needed no reopen, or `fell back to the full review lap` with the reason —
so nothing about a rewritten branch history under an open pull request is invisible to whoever
reads the task next. The rebase a rebase-method pull request takes after GitHub refuses to
rebase-merge it ("This branch can't be rebased") is recorded on the same line and reads the same
way. So does a semi-linear project's behind-base rebase at the merge bar: one that stops on a
conflict is a replay conflict and reads `fell back to the full review lap`, since it dispatches the
rebase follow-up, and any other behind-base fallback reads `could not be completed, so the run parked for a hand rebase`, or
`abandoned untouched, the next sweep decides afresh` when the task moved while the rebase waited
for the repository lock.

Two parks take `review resolve` differently, and they are the only places in the platform where
your answer is what another person hears.

The first: a human reviewer requests changes, and closeout dispatches a fix lap carrying that
review's body and every inline comment as findings. The lap fixes what it agrees with, replies in
those threads, and resolves them. Where it *disagrees*, it posts nothing and resolves nothing.

The second, and the ordinary one: an ordinary review-feedback lap **declines or routes a thread a
person opened** — including one asked beside an approval, and including a question, since
answering a question is a decline. It posts nothing there either, whatever the reviewer's verdict
and however right the lap is. Telling a colleague their point does not hold is yours to send, not
an agent's, because the reply goes out under your login.

Both park the same way, with three things saved beside the run: what the reviewer asked for, why
the session thinks otherwise, and a **proposed reply** written to the reviewer. Resolving either
requires a reply choice alongside your ordinary verdict:

- `--post-reply-as-written` — send the drafted reply verbatim, under your own login, in the
  reviewer's own thread (or as a top-level pull-request comment when what was disputed was the
  review's own *body*, which GitHub makes unthreadable). Read it first; it is what they will see.
- `--post-reply "<your text>"` — send your own words instead, same target.
- `--post-nothing` — the reviewer hears nothing. The run continues on your verdict.

The post happens while you are standing in front of it, so a refused post leaves the park
unresolved rather than recorded as answered. Where it would land is checked first: the thread (or
the review a body-level reply names) comes out of the fix session's own summary, so one that
closeout never read on this pull request is refused rather than posted to — reply by hand and
resolve with `--post-nothing`, which is also the answer when you can see the thread is genuinely
the reviewer's and closeout simply never saw it (its thread read stops at the pull request's first
100 threads). If a post lands and then recording the verdict fails — including
when you interrupt it with Ctrl+C in that window — the error says so and names what was already
sent: re-run with `--post-nothing`, never with a
reply choice, or the reviewer reads the same reply twice under your login. `h9k task show` renders every changes-requested review
this pull request has taken — reviewer, time, finding count, link — with any parked disagreement
under it and what you directed, and a **Replies drafted for a human reviewer's thread** block for
the thread-lap kind, with each thread's link, its disposition, and the drafted words in full. A
draft stays in that block after you resolve its park, so each row also says what you did with it:
sent as written, sent in your own words (with those words), or still waiting on you. Once a changes-requested lap pushes, that reviewer's review is re-requested on the
new head automatically, because their verdict is what blocks the merge until they change it.

None of this rests on the prompt alone. A fix reply waits for the platform's push: the session's
`h9k pr reply --disposition fix` only records it, and the daemon posts it, and resolves the thread,
once its push has moved the pull request's head, with a line naming the push. `h9k task show` lists
any fix reply that has not posted, as waiting for the push or as withheld with the reason. A
dispatched session posts every other reply on its pull request through `h9k pr reply`, in a thread or, with `--review`, as the one top-level comment that answers a
review's body. It refuses a decline or a route into a thread, or onto a review body, that the
platform read a person writing, and records the attempt on the run. A review body's author is read
from GitHub by the command itself, so a refused decline on a body parks the run just as a thread
does, and sending the draft posts one top-level comment naming the review. The `gh` routes onto the
pull request, `gh pr comment` and `gh issue comment` included, are refused by a PreToolUse guard
that every headless session launches with (fresh builds and follow-ups alike, `h9k task start` and
`h9k task delegate` too), attached to both shell tools a session may have; the interactive
`h9k task drive` session, where you are present, does not carry it, and the daemon's own writes
(the pull-request opener, re-requests, the merge note) never run in a session's shell. It is a
refusal of the ordinary routes rather than a sandbox. The park is enforced the same way: a lap that
declined or routed a person's thread and closed as though it were done still parks, because the
daemon reads the debt off the lap's own triage rather than off its closing verdict, and a refused
body decline parks off its recorded refusal. The draft is simply blank, and you write the reply or
drop it. One gap stays open: a lap that declines a person's review body, never calls the form, and
closes as resolved posts nothing and parks nothing.

Two distinctions get confused, so they are worth stating flatly:

- **`review resolve` is pre-PR; `pr resolve` is post-PR.** No pull request yet means the park is
  the internal reviewer's. A pull request means it is closeout's.
- **`task retry` re-runs the work; `task resolve` declares it already done.** Retry when the
  objective is unmet, resolve when it is met and the run merely failed to say so. Retrying
  finished work rebuilds it; resolving unfinished work loses it.

All three exits from `Failed` are human-only on purpose, and exactly one of them closes it.

## Reading a run

```bash
h9k task show <id>              # every run on the task, with outcomes and pull requests
h9k logs <id>                   # the newest run's transcript, rendered
h9k logs <id> --raw             # the stream-json itself
h9k logs <id> --run <run-id>    # an earlier run
tail -f ~/.hall9k/h9kd.log      # what the daemon is doing
```

For a parked review, the artifacts on disk are the argument itself: `review-<cycle>-findings.md`
is what the fix session was given, and `review-<cycle>-fix-position.md` is what it said back.
Read both before resolving, because a dispute park exists precisely because two reasonable
positions disagreed.

## Known operational gaps

Recorded honestly rather than left to be discovered:

- **`h9k status` probes this machine's pid file.** Its leading red line answers "is a daemon
  alive here", not "is a daemon serving this database". Point the CLI at a second database with
  `HALL9K_CONNECTION_STRING` while a daemon runs against the first, and the pane reads healthy
  while nothing will ever claim the queue. Found by the S1-13 verification session, 2026-08-22.
  On a default install there is one database and one daemon, and the line is exact.
- **Two Postgres provisioning paths coexist by design** (the Aspire AppHost's and the one `h9k
  install` ships) and nothing reconciles them — resolved as deliberately separate rather than
  unified (Decisions Log #74; PLAN.md §15, row 28).
- **The stop-side mirror of the doctor's start-offer is not built.** `h9k daemon start` may start
  Hall9k's own Postgres container on your confirmation; `h9k daemon stop` does not offer to stop
  it, because nothing yet records that the offer (rather than something already running) is what
  started it. Named as a refinement in Decisions Log #73/#74.
- **Token exhaustion is not yet a distinct failure shape.** When the subscription window runs dry
  mid-flight, sessions die with a generic error and the board shows the text the machinery wrote
  rather than a category nobody observed. `backlog/40-token-exhaustion.md` is the fix.
- **There is no `h9k watch --notify`.** Nothing pushes a desktop notification, and no interactive
  session should promise to tell you when something finishes. `h9k status` is a window you look
  through, not an alarm.
