# Auto-Update: Remaining Known Limitations

> **Status: item 1 verified once on 2026-12-21 (not repeated), item 2 implemented (see below).** Of the original 7-item
> "Known Limitations" list (docs/TECHNICAL.md, under Auto-Update), five were previously fixed outright
> (startup version logging, `setup-service.ps1`'s `appsettings.json` pre-check, the
> dev-build/`0.0.0` guard, opt-in passwordless-sudo, and automatic rollback via
> `update.ps1`'s `Start-BotService`/`Test-BotIsRunning` health check). Item 2 (checksum
> verification) is now also fixed — see below. Item 1 was exercised live against a real Windows
> Service on 2026-12-21 and passed; it has not been repeated.

## 1. Windows-Service self-stop-during-update race (verified once, 2026-12-21)

**Result of the live run**: a Windows Service (`nwsalertbot-test`, created by
`setup-service.ps1`, running as LocalSystem on Windows 11) with `Update.AutoApply: true` was
installed at 2026.12.5 and updated itself to 2026.12.6. From the bot's own log and a
service-state monitor: started 07:35:39, found the newer release 07:35:40, launched `update.ps1`
07:35:41, service Stopped 07:35:42, exe swapped and service Running again on 2026.12.6.0 at
07:35:52. The recovery action (restart after 60s) did not fire, the service stayed Running past
the 60s mark, and exactly one `NwsAlertBot.exe` was running afterward. All platforms were
disabled in that install, so nothing posted anywhere.

**Limits of that evidence**: it is one run. The System event log showed only the install event
(7045), not the usual start/stop entries, so the proof rests on the monitor and the app log. The
monitor ran unelevated and could not read the service process's PID, so "no overlap" is inferred
from the stop-before-swap timeline plus the single process afterward. Repeat it a few times
before treating the race as closed, ideally from an elevated monitor.

**Repeating it is quick**: `UpdateCheckService` checks on its first poll after startup (its
last-checked time starts at `MinValue`), so you do not have to wait `CheckIntervalHours`. Install
a release older than the latest, set `AutoApply: true`, start the service, and the update happens
within seconds. Disable every platform in the test install so it cannot post.

**The open question**: when `UpdateCheckService` calls `_appLifetime.StopApplication()` while
running under `.UseWindowsService()`, does the Windows Service Control Manager (SCM) receive a
proper `SERVICE_STOPPED` status *before* the process exits? Microsoft's documented behavior says
yes — a clean, reported stop should not trigger `sc.exe failure`'s configured recovery actions
(`setup-service.ps1` sets `restart/60000/restart/60000/restart/60000`), since those only apply
when a service terminates *unexpectedly*. This is the intended, supported pattern for a
self-restarting Generic Host Windows Service. But it has never been exercised against a real
Windows Service in this project, so it remains an assumption, not a verified fact.

**Why it matters if the assumption is wrong**: Windows' failure-recovery could try to restart the
*old* (soon-to-be-replaced) exe concurrently with `update.ps1`'s file copy — a race that could
either block the copy (file lock conflict) or, worse, briefly run two instances of the bot at
once, double-posting alerts.

**How to actually verify this** (needs a real Windows machine/VM with Administrator access —
none of this is achievable through code review or a sandboxed test):

1. Publish a real build (`dotnet publish -p:Version=X.Y.Z`) and `setup-service.ps1
   -ServiceName nwsalertbot-test` to register it as a genuine Windows Service.
2. Set `Update.AutoApply: true` in `appsettings.Local.json` with a real newer tag available on
   GitHub Releases to update to.
3. Trigger the update (either wait for the real `CheckIntervalHours`, or temporarily point
   `GitHubRepo`/the check interval at something that fires sooner for testing purposes).
4. Watch **Event Viewer → Windows Logs → System** (Service Control Manager source) during the
   update to see whether the stop is logged as a clean/expected stop or an error/crash event.
5. Confirm no double-process or file-lock conflict occurs — e.g. watch `Get-Process NwsAlertBot`
   across the whole update window, and check `posted_alerts.txt`/logs for any sign of duplicate
   posting activity during the transition.
6. Repeat a few times — a race condition may not reproduce on every attempt.

**If the assumption turns out to be wrong**, options in rough order of preference:

- **Simplest**: increase the delay in `sc.exe failure`'s restart actions (currently 60000ms)
  comfortably past how long a typical download+swap takes, so Windows' own recovery never gets a
  chance to fire before `update.ps1` has already finished. A band-aid, not a real fix — a slow
  network could still exceed any fixed delay — but cheap and likely sufficient in practice.
- **More correct**: have `UpdateCheckService` shell out to `sc.exe failure $ServiceName reset= 0
  actions= ""` immediately before calling `StopApplication()`, clearing recovery actions for the
  duration of the update, and have `update.ps1` restore them (or just leave them cleared —
  `setup-service.ps1` could re-apply them on next run, or `update.ps1` could re-run the same
  `sc.exe failure` command after the swap completes).
- **Already partially mitigated**: the rollback health check added for item 3 (see docs/TECHNICAL.md, under Auto-Update) will
  still catch a genuinely broken end state even if this race occurs — it's not a fix for the race
  itself, but it limits the blast radius of one going wrong.

If live testing confirms the assumption holds (most likely outcome, since this is a
Microsoft-documented supported pattern), the fix here is just to update the docs/TECHNICAL.md/CLAUDE.md
"Known Limitations" language to reflect that it's now verified — no code change needed.

## 2. Checksum/signature verification on downloaded releases

> **Status: implemented.** `release.yml`'s `release` job publishes a `checksums.txt` (SHA256 per
> asset); `update.ps1` downloads it right after downloading the release archive and verifies the
> hash before extracting anything, aborting on a missing/mismatched entry (unconditionally,
> including under `-DryRun`). See docs/TECHNICAL.md "Auto-Update" → "Checksum verification" for the
> user-facing writeup and honest scope (protects against corrupted uploads/transport tampering,
> not a compromised `release.yml`/repo/`GITHUB_TOKEN` — that would need cryptographic signing,
> a meaningfully bigger lift not currently justified for this project's threat model). No
> further action needed here.
