# NwsAlertBot — Technical Reference

This document is the "blueprint room": architecture, internals, and the complete configuration
field reference. If you just want to get the bot running and configured, see
[README.md](../README.md). If you want to set up a local dev environment, run tests, or cut a
release, see [CONTRIBUTING.md](../CONTRIBUTING.md). For a running history of changes, see
[CHANGELOG.md](../CHANGELOG.md).

---

## Table of Contents

1. [Architecture](#architecture)
2. [Running as a Service — Full Reference](#running-as-a-service--full-reference)
3. [Auto-Update — Full Reference](#auto-update--full-reference)
4. [Configuration Reference](#configuration-reference)
5. [SPC Convective Outlook Monitoring — How It Works](#spc-convective-outlook-monitoring--how-it-works)
6. [SPC Mesoscale Discussion Monitoring — How It Works](#spc-mesoscale-discussion-monitoring--how-it-works)
7. [Hazardous Weather Outlook (HWO) — How It Works](#hazardous-weather-outlook-hwo--how-it-works)
8. [WPC Excessive Rainfall Outlook (ERO) — How It Works](#wpc-excessive-rainfall-outlook-ero--how-it-works)
9. [WPC Winter Weather Outlook (PWPF) — How It Works](#wpc-winter-weather-outlook-pwpf--how-it-works)
   - [WPC Winter Storm Severity Index (WSSI) — How It Works](#wpc-winter-storm-severity-index-wssi--how-it-works)
   - [Weather Story — How It Works](#weather-story--how-it-works)
   - [CPC Day 8-14 Hazards Outlook — How It Works](#cpc-day-8-14-hazards-outlook--how-it-works)
   - [Alert History — How It Works](#alert-history--how-it-works)
10. [Map Images — Internals](#map-images--internals)
11. [References](#references)

---

## Architecture

`AlertPollingService` (defined at the bottom of `Program.cs`, registered as a `BackgroundService`)
drives the main loop:

1. On first run, calls `StartupConfirmationService.RunAsync()` — sends a one-time test message to
   every enabled platform not yet in `confirmed_platforms.txt`. Each platform is confirmed
   independently.
2. Enters the poll loop: calls `SocialMediaOrchestrator.RunAsync()`, then sleeps for
   `PollIntervalSeconds`.
3. Each `SocialMediaOrchestrator` cycle: fetches active alerts from `NwsAlertService` → filters via
   `AlertTrackerService.HasBeenPosted()` → posts new alerts to all platforms concurrently via
   `Task.WhenAll()` → marks each posted alert via `AlertTrackerService.MarkPosted()`. Platforms
   that failed are queued for retry (see [Failed deliveries](#failed-deliveries)).
4. `NwsAlertService.BuildUrl()` pushes all filters (zone/county/state, severity, urgency, certainty,
   event type) to the NWS API as query parameters — no client-side filtering.
5. `NwsAlert.FormatPost(maxLength)` formats and truncates the alert text for each platform's
   character limit.
6. After the main NWS loop, the same `RunAsync` cycle also checks `SpcOutlookService`,
   `SpcMcdService`, `HwoService`, `WpcEroService`, `WpcPwpfService`, `WpcWssiService`, `WeatherStoryService`, and `CpcHazardsService` (if each is individually
   `Enabled`) — separate synthetic-alert feeds with their own severity assignment (not the NWS
   `Filter*` gate), each self-throttled by its own `CheckIntervalSeconds` in `sources.json`
   rather than the main `PollIntervalSeconds`. Posted through the same per-platform pipeline as
   NWS alerts, gated by each platform's own
   `IncludeSpcOutlooks`/`IncludeSpcMcd`/`IncludeHwo`/`IncludeEro`/`IncludePwpf`/`IncludeWssi`/`IncludeWeatherStory`/`IncludeCpc` flags,
   or by the feed's own `Platforms` list when set (see [Choosing where each feed goes](#choosing-where-each-feed-goes)).

### Failed deliveries

An alert is marked posted even when a platform fails, so the dedup log never re-posts it to the
platforms that worked. Instead `SocialMediaOrchestrator` hands the failed platform names to
`DeliveryRetryQueue`, and each `RunAsync` starts by sending those alerts again to just those
platforms. It stops after `DeliveryRetryQueue.MaxRetries` (3) retries, after
`DeliveryRetryQueue.Window` (15 minutes), or once the alert's `Ends`/`Expires` has passed, logging
`Delivery: Gave up` at Error. The queue is in memory only; a restart forgets it.

Platforms that send to several recipients (Discord servers, Discord DM users, Twilio and VoIP.ms
numbers) report failure if any recipient failed. So a retry doesn't repeat the alert to the
recipients that got it, `PlatformHelpers.FanOutAsync` remembers each recipient that succeeded,
keyed by platform + alert ID, for an hour, and skips them. Confirmations have no alert ID and
always go to everyone.

Known noise: a platform that skips on purpose returns `false` too: Instagram with no image, X at
`MaxPostsPerMonth`, Twilio at `MaxSmsPerDay`. Those are retried 3 times and then logged as given up.

**DI pattern**: Settings classes are bound once in `Program.cs` and registered as singletons. Every
platform service receives its typed `{Platform}Settings` singleton via constructor injection. All
platform `HttpClient`s are registered with `AddHttpClient<T>()`.

**Logging**: Serilog writes daily rolling files to `logs/`, retained for 30 days by default. The
retention window (`retainedFileCountLimit`) is set in the `UseSerilog` call in `Program.cs` — a
compile-time value, not an `appsettings.json` field, so changing it requires building from source.
`Microsoft`, `System` and `Polly` log at Warning and up only. Polly would otherwise log every
request at Information, even ones that worked first time; its retries and failures still show.

**Adding a new platform** follows an established pattern — settings class, service class, DI
registration, injection into both `SocialMediaOrchestrator` and `StartupConfirmationService`,
config block, README setup section. See `CLAUDE.md`'s "Non-Negotiable Rules" section (repo root)
for the full checklist; it's written for an AI coding assistant but applies equally to a human
contributor.

---

## Running as a Service — Full Reference

See the README's [Running as a Service](../README.md#running-as-a-service) for the basic commands.
This section covers the flags and internals not needed for a first-time setup.

### Running more than one instance on the same machine

Each instance needs its own install directory (its own copy of the executable,
`appsettings.json`, and `appsettings.Local.json`) and its own service name. Set the name **once**,
in `Update.ServiceName` in that instance's `appsettings.json` — both `setup-service.ps1` and
`update.ps1` read it from there automatically if you don't pass `-ServiceName` explicitly, so
there's a single place to get it right instead of typing the same string into two separate
commands and risking a mismatch:

```json
// /opt/nwsalertbot-serverone/appsettings.json
"Update": { "ServiceName": "nwsalertbot-serverone", ... }
```
```json
// /opt/nwsalertbot-servertwo/appsettings.json
"Update": { "ServiceName": "nwsalertbot-servertwo", ... }
```

```bash
sudo ./setup-service.ps1 -InstallDir /opt/nwsalertbot-serverone
sudo ./setup-service.ps1 -InstallDir /opt/nwsalertbot-servertwo
```

If you'd rather not touch `appsettings.json`, `-ServiceName` still works as an explicit override
on either script — just remember it needs to match on both.

### Running as a dedicated service account (Linux)

By default the systemd unit's `User=` is whoever ran `setup-service.ps1`. Pass `-User` to run the
service as a different account instead (e.g. a dedicated, unprivileged `nwsbot` account rather than
your own login):

```bash
sudo ./setup-service.ps1 -ServiceName nwsalertbot -User nwsbot
```

The account must already exist (`-User` errors out upfront if it doesn't, rather than installing a
unit that fails at start time with a confusing "user does not exist" message from systemd). The
script also `chown`s `-InstallDir` to that user, since it needs write access there for `logs/`,
`posted_alerts.txt`, and the other runtime state files — without this the service installs and
starts, but immediately crash-loops with an unhandled `UnauthorizedAccessException` the first time
it tries to create `logs/`. Ignored (with a warning) on Windows, where the service runs under
`LocalSystem` regardless.

### What it does (and doesn't) do

- Creates the service pointed at the executable in `-InstallDir` (default: this script's own
  directory), with the working directory pinned there too — so `appsettings.json` and runtime
  state files are found/written in the right place regardless of how the service starts.
- Sets it to start automatically on boot and restart automatically on failure/crash
  (`Restart=always` on systemd; a 3-attempt restart policy on Windows).
- Does **not** touch `appsettings.json`, `appsettings.Local.json`, or install any credentials —
  set those up yourself first (see the README's [Setup](../README.md#setup) section).
- `-Uninstall` stops and removes the service registration only — it doesn't delete the
  executable, config, or any runtime state file. Also removes the passwordless-sudo rule below,
  if one was created. `scripts/uninstall-service.ps1` (bundled alongside `setup-service.ps1` in
  every release archive) is a thin wrapper that just forwards its own `-ServiceName`/`-InstallDir`/
  `-DryRun` to `setup-service.ps1 -Uninstall` — it exists purely so removal has its own
  obviously-named script instead of requiring you to know the `-Uninstall` flag exists.
- `-DryRun` reports exactly what would be created/removed without touching anything — safe to
  run without elevation.
- Errors out upfront (before creating anything) if `appsettings.json` is missing from
  `-InstallDir` — without this check you'd get a service that's created, starts, and immediately
  crash-loops instead of a clear message telling you what to fix.

### Passwordless sudo for `Update.AutoApply` (Linux)

If you plan to use [Auto-Update](#auto-update--full-reference)'s `AutoApply`, its restart step runs
`sudo systemctl restart <ServiceName>` non-interactively — without a `NOPASSWD` sudoers rule for
that exact command, it silently fails or hangs. Pass `-ConfigurePasswordlessSudo` to set this up
automatically:

```bash
sudo ./setup-service.ps1 -ServiceName nwsalertbot -ConfigurePasswordlessSudo
```

This writes a narrowly-scoped rule to `/etc/sudoers.d/<ServiceName>-update` granting only
`systemctl restart <ServiceName>` — not a blanket `systemctl` grant — and validates it with
`visudo -c` before installing it, so a malformed rule never actually reaches `/etc/sudoers.d/`.
Off by default: modifying sudoers is a real security-relevant change and shouldn't happen as a
silent side effect of installing a service.

**Existing installs.** `-ConfigurePasswordlessSudo` only runs as part of a fresh install —
re-running the script against an existing unit fails with "Unit ... already exists" — and the rule
it writes is granted to whoever *ran the script* (`whoami`), so `sudo pwsh ./setup-service.ps1 ...`
would grant it to root, not the service account. For an install that already exists, write the rule
by hand for the account the unit runs as (`User=` in the unit file; `nwsalertbot` here), one line per
service, validating before installing:

```bash
printf 'nwsalertbot ALL=(ALL) NOPASSWD: /usr/bin/systemctl restart nwsalertbot
' > /tmp/nwsalertbot-update   && sudo visudo -c -f /tmp/nwsalertbot-update   && sudo install -m 0440 -o root -g root /tmp/nwsalertbot-update /etc/sudoers.d/nwsalertbot-update   && rm /tmp/nwsalertbot-update
```

Add one `printf` line per instance when several share a host (e.g. `nwsalertbot` and
`nwsalertbot-brown`). Check it with `sudo -u nwsalertbot sudo -n -l`.

### macOS

Not supported by this script yet — run the executable directly, or set up a `launchd` `.plist`
manually.

---

## Auto-Update — Full Reference

See the README's [Auto-Update](../README.md#auto-update) section for basic configuration and how
to run `update.ps1` manually. This section covers what happens under the hood, and the honest list
of gaps in unattended operation.

### What gets touched (and what doesn't)

The update only ever replaces the **executable** and **the helper scripts** (`update.ps1`,
`setup-service.ps1`, `uninstall-service.ps1`, `split-config.ps1`), so future fixes to them apply on
the next run too. It never touches
`appsettings.json`, `appsettings.Local.json`, or any runtime state file (`posted_alerts.txt`,
`confirmed_platforms.txt`, `logs/`, `x_post_count.txt`, `twilio_sms_count.txt`, `alert_history.db`) — your
configuration and history survive every update. The old executable is backed up to
`NwsAlertBot.bak` (or `NwsAlertBot.exe.bak` on Windows) before being replaced, in case something
goes wrong.

**Replacing a running binary:** on Linux/macOS the new executable is copied to
`NwsAlertBot.new` in the install directory and then renamed over `NwsAlertBot`
(`[System.IO.File]::Move(..., overwrite: true)` → `rename(2)`). Copying straight over it fails
with "Text file busy" while the bot is running — which a manual run (no `-WaitForPid`) always hits.
Renaming is allowed: the running process keeps the old file until the restart step replaces it.
Windows still copies directly, since Windows can neither write to nor rename over a running `.exe`;
a manual run there needs the bot stopped first.

**Restart behavior:** if a systemd service (Linux) or Windows Service matching `Update.ServiceName`
exists (see [Running as a Service](#running-as-a-service--full-reference)), it's restarted via
`systemctl`/`Restart-Service`. Otherwise the new executable is just launched directly — this
covers the common case of simply running the `.exe`/binary yourself with no service installed.

**Automatic rollback:** after starting the new version, `update.ps1` waits 15 seconds (configurable
via `-RollbackCheckDelaySeconds`) and checks whether it's still running/active. If not — it
crashed, or failed to start at all — the previous executable is automatically restored from its
`.bak` backup and restarted, so a bad release doesn't leave the bot down indefinitely with no
recovery. This is a lightweight check (just "did it not immediately crash," not real application
health — there's no health endpoint to call), but it catches the most common failure mode: a
release that doesn't start at all. If the rollback itself also fails to start, that's logged as an
error requiring manual intervention (this would mean something else is wrong — e.g. a corrupted
`.bak`, or the previous version had already stopped working for an unrelated reason).

**Checksum verification:** `release.yml` publishes a `checksums.txt` (SHA256, one line per asset)
alongside every release's archives. Before extracting anything, `update.ps1` downloads
`checksums.txt` and verifies the downloaded archive's hash matches — aborting with no changes made
if the entry is missing or doesn't match. This protects against a corrupted upload or transport-level
tampering. It does **not** protect against a genuinely compromised `release.yml`/repo/`GITHUB_TOKEN`
— an attacker who can push a malicious release can just as easily update `checksums.txt` to match.
Real supply-chain protection against that threat would need cryptographic signing, which is a much
bigger lift (key generation, secure storage, rotation) than this project's threat model currently
justifies.

### Known Limitations

This feature is aimed at unattended, "set and forget" use — which is also exactly where its
weakest points matter most, since nobody's watching. Worth understanding before turning on
`AutoApply` unattended:

- ~~**Linux `Update.AutoApply` could crash-loop forever without ever actually updating.**~~
  Fixed: `setup-service.ps1`'s systemd unit now sets `KillMode=process`. Previously, the default
  `KillMode=control-group` meant that when `UpdateCheckService` spawned `update.ps1` as a child
  process and then stopped the app so it could swap the binary, systemd killed the *entire
  cgroup* — including the just-spawned `update.ps1` — before it ever ran. `Restart=always` then
  brought the old binary straight back up, which immediately re-detected the same newer release
  and repeated, forever, ~10-13s apart (`RestartSec=10` plus startup overhead), never once
  reaching the point of actually fetching alerts. Confirmed live. Existing installations must
  add `KillMode=process` to their unit file by hand (or re-run `setup-service.ps1`) — this fix
  only changes the generated template, not units already written to disk.
- **A root-owned `NwsAlertBot.bak` blocks every update.** `update.ps1` backs up the current
  executable to `NwsAlertBot.bak` in the install directory before swapping it. If that file is
  owned by another user (typically root, left by an earlier `sudo`-run update), the service account
  can't overwrite it and the update aborts at the backup step with "Access to the path ...
  NwsAlertBot.bak is denied" — with `Restart=always` that shows up as repeated restarts. Fix:
  `sudo chown <service user>:<service user> NwsAlertBot.bak`. Run updates as the service account,
  not root.
- **Linux auto-restart requires passwordless `sudo`.** After swapping the executable,
  `update.ps1` runs `sudo systemctl restart $ServiceName` non-interactively. If the account
  running the bot doesn't have a `NOPASSWD` sudoers rule for that command, this silently fails
  (or hangs waiting for a password that will never come) — the binary gets updated, but the old
  process keeps running until you restart it yourself. `setup-service.ps1 -ConfigurePasswordlessSudo`
  sets this up automatically (a narrowly-scoped `/etc/sudoers.d/` rule for exactly
  `systemctl restart <ServiceName>`, validated with `visudo -c` before being installed) — off by
  default, since modifying sudoers is a real security-relevant change that shouldn't happen as a
  silent side effect of installing a service.
- **The Windows-Service self-stop-during-update path has been verified once, not repeatedly.**
  `AutoApply` calls `StopApplication()` so `update.ps1` can swap the binary, while
  `setup-service.ps1` separately configures Windows failure-recovery to auto-restart the service
  if it crashes. A clean, self-initiated stop should report `SERVICE_STOPPED` to the SCM and not
  trigger recovery. On 2026-12-21 a real Windows Service (installed with `setup-service.ps1`,
  LocalSystem) updated itself from 2026.12.5 to 2026.12.6 in about 12 seconds: one clean
  stop/start, the recovery action did not fire, and only one process was running afterward. That
  is a single run, so a race on a slower machine or a different timing is not ruled out. The
  failure it would cause is recovery restarting the old exe while `update.ps1` is mid-copy.

See `docs/plans/auto-update-remaining-limitations.md` for the write-up of the Windows-Service
race, the 2026-12-21 result, and how to repeat the test.

If you want the peace of mind this feature is meant to provide, start with `AutoApply: false` and
run `update.ps1` by hand for a while, or watch the logs closely the first few times you enable it.

---

## Configuration Reference

Settings are grouped by what they govern: `Location` and `Polling` are shared across every alert
feed; `Nws`, `Spc`, `SpcMcd`, `Hwo`, `Ero`, `Pwpf`, `Wssi`, `WeatherStory`, and `Cpc` are each one
specific feed's own settings; the platforms and `Map` are delivery; `History` and `Update` are the app's own.

### Config files

The sections are split across three templates by what they govern. Any section works in any file;
the split is for people, not the code.

| Template | Sections | User's values go in |
|---|---|---|
| `sources.json` | `Location`, `Polling`, `Nws`, and every feed | `sources.Local.json` |
| `delivery.json` | Every platform, and `Map` | `delivery.Local.json` |
| `appsettings.json` | `History`, `Update` | `appsettings.Local.json` |

**Load order** (`Config/ConfigFiles.cs`; a later file wins for any key it sets): `appsettings.json`,
`sources.json`, `delivery.json`, `appsettings.Local.json`, `sources.Local.json`, `delivery.Local.json`.
Only `appsettings.json` is required.

- **Why `appsettings.Local.json` loads before the newer local files:** a config from before the split
  keeps everything in `appsettings.Local.json`, and it still wins over every template. When someone moves
  a section to a new local file, the new file wins over any copy left behind. The startup sync used to add
  switched-off blocks for every platform there, so leftovers are likely.
- **Why `.NET` merging matters when moving a section:** files merge key by key, not section by section.
  A key that's only in the leftover copy still applies, so the README says to cut, not copy.
- **Startup sync** (`LocalConfigSync.RunAll` in `Program.cs`): adds keys that are new in a template to the
  matching local file, inside sections that file already has. It adds whole missing sections (switched
  off) only to `appsettings.Local.json`. Adding one to `sources.Local.json` or `delivery.Local.json`
  would override a section still set up in `appsettings.Local.json`, because they load after it.
  It never adds a section to `appsettings.Local.json` that is already in one of the newer local files;
  otherwise an older install's full `appsettings.json` would put a disabled copy of every moved section
  back after a split.
- **Older installs:** `update.ps1` replaces only the executable and its scripts, so an install updated
  from before the split keeps its single full `appsettings.json` and has no `sources.json` or
  `delivery.json`. That works because both are optional. `deploy.yml` copies all three templates on
  every deploy.
- **File check before anything reads them** (`Config/ConfigCheck.cs`, first thing in `Program.cs`):
  every file in the load order is parsed with the loader's own options, and the bot exits with code 1
  and one line per problem: the file, the line counted from 1 (`JsonException` counts from 0), and a
  missing-comma hint for "invalid after a value". It also catches a key set twice in one object,
  compared ignoring case as the loader does, which the loader would reject. The lines go to stderr and
  the daily log file. `--check-config` runs only this check. Without it, a typo crashed in
  `LocalConfigSync` with a stack trace that never named the file (issue #72).
- **`split-config.ps1`** moves an old single `appsettings.Local.json` into the split files. Which section
  goes where comes from the `sources.json`/`delivery.json` templates, or from a built-in list when they're
  missing (the older-install case above); the two must match. It plans every move and stops on a
  section already in the target file before writing anything, backs the original up with the same
  permissions, writes the new files before rewriting the old one, and gives new files the original's
  owner and mode on Linux. Each file is created owner-only and only then given the original's mode,
  so keys are never briefly readable by other users (needs PowerShell 7.3+ for the .NET file-mode calls). It parses with the same options as the bot (comments and trailing commas
  allowed) and writes values unchanged, but drops comments. Its output names sections, never values.

**Why split at all:** the single file had grown to about 400 lines, mixing what to watch with how to
reach each platform (issue #69). Credentials now sit only in `delivery.Local.json`, so `sources.Local.json`
can be shared to help someone else set up.

### Blank values and startup checks

One rule for every comma-separated list setting:

| Kind | Settings | Blank means |
|---|---|---|
| **Filter** (narrows what posts) | `Nws.Filter*`, `Nws.AdditionalEventTypes`, per-platform `MinSeverity` / `EventTypes`, `Polling.ActiveAlertMinSeverity` | No restriction — everything passes. |
| **Selector** (chooses what to monitor) | `Cpc.Hazards` | Everything available (all five hazards). |
| **On/off switch** | `Pwpf.SnowThresholds`, `Pwpf.IceThresholds` | That precipitation type is off — the one deliberate exception, because blanking it is how you disable it. |

A non-blank list that matches nothing (a typo) silently blocks everything, so the bot now checks at
startup (`ConfigReport`) and logs a `Config:` line per enabled platform — which feeds it accepts and
its `MinSeverity`/`EventTypes` — plus a `Config:` **warning** for:

- an unknown severity in `Nws.FilterSeverity`, `Polling.ActiveAlertMinSeverity` or a platform's `MinSeverity`
  (valid: Minor, Moderate, Severe, Extreme, Unknown);
- an enabled feed that goes to no enabled platform (e.g. `Cpc.Enabled` with `Cpc.Platforms` blank and
  every `IncludeCpc` false), which can never post;
- a name in a feed's `Platforms` that isn't a platform, or is a platform that isn't enabled.

`EventTypes` is not validated — NWS event names are open-ended.

New feeds default to opt-in (`Enabled` false, and a per-platform `Include{Feed}` false unless the feed
is a normal broad-audience product); `IncludeHwo` and `IncludeCpc` are false by default.

### Choosing where each feed goes

Every synthetic feed (`Spc`, `SpcMcd`, `Hwo`, `Ero`, `Pwpf`, `Wssi`, `WeatherStory`, `Cpc`) has a
`Platforms` list. `Config/FeedRouting.cs` decides delivery:

| Feed's `Platforms` | Who gets the feed |
|---|---|
| Set, e.g. `["Discord", "Telegram"]` | Only those platforms. Their `Include{Feed}` flags are ignored for this feed. |
| Blank `[]` (default) | Each platform whose `Include{Feed}` flag is true, as before `Platforms` existed. |

Either way, the platform must be enabled and its `MinSeverity`/`EventTypes` still apply. NWS alerts
aren't a feed and ignore every `Platforms` list. Names ignore case and surrounding spaces.

**Why the feed holds the list:** turning a feed on and choosing where it goes used to be separate
settings, 8 `Include*` flags in each of 11 platform blocks. Forgetting one made a feed post nowhere,
with only a one-time startup log line to show for it (issue #69). The flags stay so configs written
before `Platforms` keep working.

**Blank means "use the flags":** .NET config binding can't tell an empty JSON array from a missing
key, so blank can't mean "everything" here, as it does for other selector lists. Falling back to the
flags is the behavior that leaves existing configs unchanged.

### Location — shared by every feed

`Zones`/`Counties`/`TimeZone` are resolved once and used identically by the NWS alerts feed,
SPC Outlook, SPC MCD, HWO, WPC ERO, WPC PWPF, and the Mapbox bounding-box fallback. None of those feeds
carry their own copy of this — if you add a new feed in the future, it should read from here too.

```json
"Location": {
  "Zones":    ["MOZ066", "MOZ067"],
  "Counties": ["MOC217", "MOC039"],
  "TimeZone": "America/Chicago"
}
```

| Field | Description | Default |
|---|---|---|
| `Zones` | NWS forecast zone codes (see the README's [Geographic Filtering](../README.md#geographic-filtering-zones-and-counties)) | `[]` |
| `Counties` | NWS county codes (see the README's [Geographic Filtering](../README.md#geographic-filtering-zones-and-counties)) | `[]` |
| `TimeZone` | IANA timezone ID for formatting Issued/Valid/Expires on all alert posts (NWS, SPC, HWO, ERO, and PWPF). Works on Windows and Linux. | `"America/Chicago"` |

**Geographic filter:** `Zones` and `Counties` are combined into a single query — both sets of
UGC codes are always sent together, for every feed. `Nws.State` (below) is a fallback used
**only** by the main NWS alerts feed when both are empty — SPC Outlook, SPC MCD, HWO, WPC ERO,
and WPC PWPF always require explicit `Zones`/`Counties` and do not fall back to a whole state.

**US IANA timezone IDs:**

| Region | ID |
|---|---|
| Eastern | `America/New_York` |
| Central | `America/Chicago` |
| Mountain | `America/Denver` |
| Mountain (no DST — Arizona) | `America/Phoenix` |
| Pacific | `America/Los_Angeles` |
| Alaska | `America/Anchorage` |
| Hawaii | `Pacific/Honolulu` |

### Polling — master loop cadence

Drives how often the orchestrator checks all feeds. Each feed still self-gates on its own
`CheckIntervalSeconds` below; this only controls the overall tick. Only NWS alerts and SPC MCDs
ever trigger the accelerated (`ActiveAlert*`) window — SPC Outlook, HWO, WPC ERO, and WPC PWPF
never do.

**Watches get their own expiry-based extension, independent of `ActiveAlertWindowHours`.** A
storm-triggering NWS alert whose `event` contains "Watch" (e.g. "Severe Thunderstorm Watch",
"Tornado Watch") sets `AlertPollingService._watchActiveUntilUtc` to that alert's own `ends`/`expires`
time (`SocialMediaOrchestrator.RunAsync` returns this alongside the storm count); accelerated
polling continues until whichever is later — the fixed `ActiveAlertWindowHours` from the last new
alert, or this Watch's own expiry. Warnings and every other event type only ever get the fixed
window. This exists because a Watch commonly runs longer than a 4h default (Severe Thunderstorm
Watches often run 6–8h) — without it, the bot drops back to idle polling while the Watch is still
in effect, and NWS only keeps a cancellation message in the active-alerts feed for a few minutes
after issuance (confirmed as short as ~16 minutes on a real cancel), so a missed poll window means
the cancellation is unrecoverable. Because cancellations are always downgraded to
`severity: Minor` (see below), a cancel message itself never sets or extends this window — only
the original Watch issuance (or an `Update` that revises its duration) does.

```json
"Polling": {
  "PollIntervalSeconds": 300,
  "ActiveAlertPollIntervalSeconds": 60,
  "ActiveAlertWindowHours": 4,
  "ActiveAlertMinSeverity": "Severe,Extreme"
}
```

| Field | Description | Default |
|---|---|---|
| `PollIntervalSeconds` | Idle poll interval in seconds — used when no active storm window is open | `300` |
| `ActiveAlertPollIntervalSeconds` | Accelerated poll interval in seconds while an active storm window is open | `60` |
| `ActiveAlertWindowHours` | Hours to stay in accelerated polling after the last new NWS alert; resets on each new NWS alert. SPC outlooks/HWO do not affect the storm window. Watches also get an independent expiry-based extension — see below. | `4` |
| `ActiveAlertMinSeverity` | Minimum severity for a new alert to trigger or extend accelerated polling mode. Alerts below this threshold are still posted but do not engage the faster poll interval. Leave empty to have any new alert trigger active mode. | `"Severe,Extreme"` |

### Nws — the main alerts feed's own query filters

```json
"Nws": {
  "State":                "MO",
  "FilterSeverity":       "Severe,Extreme",
  "FilterUrgency":        "",
  "FilterCertainty":      "",
  "FilterEventTypes":     "",
  "AdditionalEventTypes": ""
}
```

| Field | Description | Default |
|---|---|---|
| `State` | Two-letter state code fallback — only used if `Location.Zones`/`Location.Counties` are both empty, and only affects this feed | `""` |
| `FilterSeverity` | Comma-separated severity levels to include | `"Severe,Extreme"` |
| `FilterUrgency` | Comma-separated urgency levels to include | `""` (all) |
| `FilterCertainty` | Comma-separated certainty levels to include | `""` (all) |
| `FilterEventTypes` | Comma-separated event names to include | `""` (all) |
| `AdditionalEventTypes` | Comma-separated event types to always fetch regardless of `FilterSeverity`. Use to include specific lower-severity events (e.g. advisories) alongside a severity filter. Makes a separate API call and merges results. | `""` (none) |

The `Filter*` naming is deliberate: these four all narrow the feed at the server level, sent
directly to `api.weather.gov` as query parameters, so anything excluded here is never even
returned to the bot. Nothing downstream (per-platform `MinSeverity`/`EventTypes`) can un-filter
it. `AdditionalEventTypes` is the one exception — it's additive, not restrictive, which is why
it doesn't get the `Filter` prefix. This only governs the main NWS alerts feed (regular
warnings/watches/advisories + SPS) — SPC Outlook, SPC MCD, HWO, WPC ERO, and WPC PWPF below are
separate feeds with their own severity values, gated only by each platform's own `MinSeverity`. For
practical recommended combinations of these fields, see the README's
[Alert Filtering](../README.md#alert-filtering) section.

`Cancel` messages are fetched via a second, unconditional query with no severity/urgency/certainty
filter (`FilterEventTypes` still applies to it). This exists because NWS downgrades every
cancellation to `severity: Minor`, `urgency: Past`, `certainty: Observed` regardless of the
original event's actual severity — a normal `FilterSeverity` that excludes `Minor` (true of every
recommended config in the README except "everything") would otherwise silently drop every single
cancellation before the bot ever saw it.

Each platform block also accepts the following. The `Include*` flags are ignored for a feed whose
own `Platforms` list is set (see [Choosing where each feed goes](#choosing-where-each-feed-goes)):

| Field | Description | Default |
|---|---|---|
| `MinSeverity` | Comma-separated severity levels for this platform only. Blank means "accept everything that already passed the feed's own filter above." | `""` (inherit) |
| `EventTypes` | Comma-separated NWS event names for this platform only. Leave empty to receive all event types. | `""` (all) |
| `IncludeSpcOutlooks` | Whether SPC Convective Outlook alerts are posted to this platform. Requires `Spc.Enabled = true`. | `true` |
| `IncludeSpcMcd` | Whether SPC Mesoscale Discussion alerts are posted to this platform. Requires `SpcMcd.Enabled = true`. | `true` |
| `IncludeHwo` | Whether Hazardous Weather Outlook text posts are sent to this platform. Requires `Hwo.Enabled = true`. Defaults to `false` — HWO is long-form text intended for personal use, enable it selectively (e.g. a Discord DM or Telegram chat). | `false` |
| `IncludeEro` | Whether WPC Excessive Rainfall Outlook alerts are posted to this platform. Requires `Ero.Enabled = true`. | `true` |
| `IncludePwpf` | Whether WPC Winter Weather Outlook (PWPF snow/freezing-rain probability) alerts are posted to this platform. Requires `Pwpf.Enabled = true`. | `true` |
| `IncludeWssi` | Whether WPC Winter Storm Severity Index alerts are posted to this platform. Requires `Wssi.Enabled = true`. | `true` |
| `IncludeWeatherStory` | Whether local-office Weather Story graphics are posted to this platform. Requires `WeatherStory.Enabled = true`. | `true` |
| `IncludeCpc` | Whether CPC Day 8-14 Hazards Outlook alerts are posted to this platform. Requires `Cpc.Enabled = true`. Defaults to `false` — a low-confidence, days-out heads-up; enable it selectively (e.g. Pushover). | `false` |

#### History

| Field | Description | Default |
|---|---|---|
| `History.Enabled` | Save every alert the bot handles to `alert_history.db`. See [Alert History](#alert-history--how-it-works) | `false` |

#### Delivery platform settings

Every platform block also has `Enabled` (default `false`), the filter fields above, and its own
credentials. How to obtain each credential is in the README's
[API Credentials](../README.md#api-credentials) and
[Push / SMS Notifications](../README.md#push--sms-notifications) sections; this is the field list.

| Platform | Field | Description | Default |
|---|---|---|---|
| `Facebook` | `PageAccessToken` | Never-expiring Page access token, derived from a long-lived *User* token (not a Business Manager System User token — see the README gotcha) | `""` |
| | `PageId` | Numeric ID of the Facebook Page to post to. Pages only; personal profiles aren't supported by the Graph API | `""` |
| `Instagram` | `PageAccessToken` | Long-lived Page token for the Page linked to the Instagram account | `""` |
| | `InstagramAccountId` | Instagram Business/Creator account ID | `""` |
| | `ImageUrl` | Public URL of a fallback image attached to posts that have no map image. Instagram requires an image; with none the post is skipped with a warning | `""` |
| `X` | `ApiKey`, `ApiSecret` | OAuth 1.0a consumer key and secret | `""` |
| | `AccessToken`, `AccessTokenSecret` | OAuth 1.0a user token and secret (must have write permission) | `""` |
| | `MaxPostsPerMonth` | Quota guard: posts per rolling 30-day window; 500 matches the free tier, raise it on Basic (3,000). Persists in `x_post_count.txt`. `0` = no limit | `500` |
| `Bluesky` | `Handle` | Account handle, e.g. `yourname.bsky.social` | `""` |
| | `AppPassword` | An App Password (Settings → Privacy and Security), not the main account password | `""` |
| `Mastodon` | `InstanceUrl` | Base URL of your instance, e.g. `https://mastodon.social` | `""` |
| | `AccessToken` | Bearer token with `write:statuses` (and `write:media` for images) | `""` |
| `Discord` | `WebhookUrls` | One or more webhook URLs; each posts to its own channel | `[]` |
| | `Servers` | Webhooks that also mention roles: `WebhookUrl` plus `Tags`, a map of alert name, `*` pattern or feed name to a list of role IDs. Not listed or blank = no mention. A URL also in `WebhookUrls` posts once, with its tags. See [Discord role mentions](#discord-role-mentions) | `[]` |
| | `Username` | Optional display name override for webhook posts; empty uses the webhook's own name | `""` |
| `DiscordDm` | `BotToken` | Bot token from the Discord Developer Portal | `""` |
| | `UserIds` | Discord user IDs to DM (Developer Mode → Copy User ID). Every listed user gets every alert | `[]` |
| `Telegram` | `BotToken` | Token from @BotFather | `""` |
| | `ChatId` | Destination chat: numeric ID for a private chat, or `@channelname` / `-100…` for a channel the bot administers | `""` |
| | `QuietUpdates` | Send routine posts with Telegram's `disable_notification`, so they arrive without a sound. See [Quiet Telegram updates](#quiet-telegram-updates) | `false` |
| `Pushover` | `ApiToken` | Application API token | `""` |
| | `UserKey` | User or group key | `""` |
| | `DefaultPriority` | `-2` silent, `-1` quiet, `0` normal, `1` high, `2` emergency | `1` |
| | `ExtremePriority` | Priority used for Extreme-severity alerts | `2` |
| | `EmergencyRetrySeconds` | Priority 2 only: retry interval until acknowledged (minimum 30) | `60` |
| | `EmergencyExpireSeconds` | Priority 2 only: how long to keep retrying (maximum 10800) | `3600` |
| | `Sound` | Pushover sound name; empty uses the user's default | `"siren"` |
| `Twilio` | `AccountSid`, `AuthToken` | From the Twilio console | `""` |
| | `FromNumber` | Your Twilio number, E.164 (`+15551234567`) | `""` |
| | `ToNumbers` | Recipient numbers, E.164; every number gets every alert | `[]` |
| | `MaxSmsPerDay` | Cost guard: SMS per rolling 24 h, counted per message (one alert to 3 numbers = 3). Persists in `twilio_sms_count.txt`. `0` = no limit | `100` |
| `VoipMs` | `ApiUsername`, `ApiPassword` | VoIP.ms API credentials (separate from the account password; your server's IP must be allowed on the API page) | `""` |
| | `Did` | Your VoIP.ms number to send from, digits only | `""` |
| | `ToNumbers` | Recipient numbers, digits only | `[]` |

`Map` and `Update` are documented in the README ([Map Images](../README.md#map-images-mapbox),
[Auto-Update](../README.md#auto-update)) and in [Auto-Update — Full Reference](#auto-update--full-reference).

`Spc` (see [SPC Convective Outlook Monitoring](#spc-convective-outlook-monitoring--how-it-works)):

```json
"Spc": {
  "Enabled": false,
  "CheckIntervalSeconds": 1800,
  "SkipUnchanged": false,
  "MinRisk": "",
  "TornadoFocusPercent": 5,
  "AreaMatch": "Overlap"
}
```

| Field | Description | Default |
|---|---|---|
| `Enabled` | Whether to monitor SPC Day 1/Day 2 Convective Outlooks | `false` |
| `CheckIntervalSeconds` | Minimum seconds between SPC outlook checks | `1800` |
| `SkipUnchanged` | Skip an outlook whose category, probabilities and CIGs match the last one for the same day | `false` |
| `MinRisk` | Lowest category to post: `TSTM`, `MRGL`, `SLGT`, `ENH`, `MDT`, `HIGH`. Blank means no restriction; an unknown value is reported at startup and ignored | `""` |
| `TornadoFocusPercent` | Tornado probability (percent) that posts even when the category is below `MinRisk`, uses the tornado map, and sounds when `Telegram.QuietUpdates` is on. `0` = off | `5` |
| `AreaMatch` | `Overlap`: any part of a zone/county inside the risk area counts. `Center`: only its center point. An unknown value is reported at startup and treated as `Overlap` | `"Overlap"` |

`SpcMcd` (see [SPC Mesoscale Discussion Monitoring](#spc-mesoscale-discussion-monitoring--how-it-works)):

```json
"SpcMcd": {
  "Enabled": false,
  "CheckIntervalSeconds": 300,
  "AreaMatch": "Overlap"
}
```

| Field | Description | Default |
|---|---|---|
| `Enabled` | Whether to monitor SPC Mesoscale Discussions for the monitored area | `false` |
| `CheckIntervalSeconds` | Minimum seconds between MCD checks (MCDs expire in 1–3 h) | `300` |
| `AreaMatch` | `Overlap`: any part of a zone/county inside the risk area counts. `Center`: only its center point. An unknown value is reported at startup and treated as `Overlap` | `"Overlap"` |

MCD delivery is set by `SpcMcd.Platforms`, or when that is blank by the per-platform `IncludeSpcMcd` flag (independent of
`IncludeSpcOutlooks`), so you can enable or suppress each product type per platform.
Each new MCD also triggers expedited polling (same as a severe/extreme NWS alert).

`Hwo` (see [Hazardous Weather Outlook (HWO)](#hazardous-weather-outlook-hwo--how-it-works)):

```json
"Hwo": {
  "Enabled": false,
  "CheckIntervalSeconds": 300,
  "SkipIfNoHazards": true
}
```

| Field | Description | Default |
|---|---|---|
| `Enabled` | Whether to monitor the Hazardous Weather Outlook text product | `false` |
| `CheckIntervalSeconds` | Minimum seconds between HWO checks | `300` |
| `SkipIfNoHazards` | Skip posting an issuance whose Day One and Days Two-Seven sections both report no hazardous weather | `true` |

Delivery is set by this feed's `Platforms` list, or when that is blank by the per-platform `IncludeHwo` flag, which defaults to
`false` (opt-in) since HWO is long-form text intended primarily for personal use.

`Ero` (see [WPC Excessive Rainfall Outlook (ERO)](#wpc-excessive-rainfall-outlook-ero--how-it-works)):

```json
"Ero": {
  "Enabled": false,
  "CheckIntervalSeconds": 1800
}
```

| Field | Description | Default |
|---|---|---|
| `Enabled` | Whether to monitor the WPC Excessive Rainfall Outlook Day 1/2 categorical risk | `false` |
| `CheckIntervalSeconds` | Minimum seconds between ERO checks | `1800` |

Delivery is set by this feed's `Platforms` list, or when that is blank by the per-platform `IncludeEro` flag (default `true`).
Note: despite sitting alongside `Spc`/`SpcMcd` in this list, ERO is a WPC (Weather Prediction
Center) product, not SPC.

`Pwpf` (see [WPC Winter Weather Outlook (PWPF)](#wpc-winter-weather-outlook-pwpf--how-it-works)):

```json
"Pwpf": {
  "Enabled": false,
  "CheckIntervalSeconds": 1800,
  "MinProbabilityPercent": 40,
  "SnowThresholds": "1,4,8,12",
  "IceThresholds": "0.10,0.25"
}
```

| Field | Description | Default |
|---|---|---|
| `Enabled` | Whether to monitor the WPC Probabilistic Winter Precipitation Forecast Day 1/2 snow and freezing-rain probability contours | `false` |
| `CheckIntervalSeconds` | Minimum seconds between PWPF checks. WPC issues twice a day (00Z/12Z), so faster polling gains nothing. | `1800` |
| `MinProbabilityPercent` | A threshold only counts when a monitored location is inside a contour of at least this probability. WPC draws contours at 1/5/10/20/30/40/50/60/70/80/90/95 — a value between two of those behaves like the next one up. | `40` |
| `SnowThresholds` | Comma-separated 24-hour snowfall thresholds (inches) to check. WPC only publishes 1, 2, 4, 6, 8, 12 and 18 — anything else is ignored with a warning. Empty string skips snow. | `"1,4,8,12"` |
| `IceThresholds` | Comma-separated 24-hour freezing-rain thresholds (inches) to check. WPC only publishes 0.01, 0.10, 0.25 and 0.50. Empty string skips freezing rain. | `"0.10,0.25"` |

Delivery is set by this feed's `Platforms` list, or when that is blank by the per-platform `IncludePwpf` flag (default `true`).

`Wssi` (see [WPC Winter Storm Severity Index (WSSI)](#wpc-winter-storm-severity-index-wssi--how-it-works)):

```json
"Wssi": {
  "Enabled": false,
  "CheckIntervalSeconds": 1800,
  "MinImpact": "Minor"
}
```

| Field | Description | Default |
|---|---|---|
| `Enabled` | Whether to monitor the WPC Winter Storm Severity Index (all five components, Days 1-3) | `false` |
| `CheckIntervalSeconds` | Minimum seconds between WSSI checks. WPC updates WSSI every 2 hours. | `1800` |
| `MinImpact` | Lowest impact level that counts: `Winter Weather Area`, `Minor`, `Moderate`, `Major`, or `Extreme`. An unknown value falls back to `Minor` with a warning. | `"Minor"` |

Delivery is set by this feed's `Platforms` list, or when that is blank by the per-platform `IncludeWssi` flag (default `true`).

`WeatherStory` (see [Weather Story](#weather-story--how-it-works)):

```json
"WeatherStory": {
  "Enabled": false,
  "CheckIntervalSeconds": 600
}
```

| Field | Description | Default |
|---|---|---|
| `Enabled` | Whether to post your local NWS office's Weather Story graphics | `false` |
| `CheckIntervalSeconds` | Minimum seconds between feed checks. weather.gov caches the feed for 3 minutes and the bot sends `If-Modified-Since`, so an unchanged feed costs a 304. | `600` |

Delivery is set by this feed's `Platforms` list, or when that is blank by the per-platform `IncludeWeatherStory` flag (default `true`).

`Cpc` (see [CPC Day 8-14 Hazards Outlook](#cpc-day-8-14-hazards-outlook--how-it-works)):

```json
"Cpc": {
  "Enabled": false,
  "CheckIntervalSeconds": 1800,
  "Hazards": "snow,wind",
  "PostWhenDropped": true
}
```

| Field | Description | Default |
|---|---|---|
| `Enabled` | Whether to monitor the CPC Day 8-14 Hazards Outlook | `false` |
| `CheckIntervalSeconds` | Minimum seconds between checks. The bot sends `If-Modified-Since`, so an unchanged file (CPC issues Mon–Fri only) costs a 304. | `1800` |
| `Hazards` | Comma-separated hazards to check, from `snow`, `wind`, `prcp`, `temp`, `heat`. Blank means all five. Unknown values are ignored with a warning (a value with only unknown entries checks nothing). | `"snow,wind"` |
| `PostWhenDropped` | Also post a "No longer in the CPC … risk area" all-clear when a hazard stops covering your area | `true` |

Delivery is set by this feed's `Platforms` list, or when that is blank by the per-platform `IncludeCpc` flag (default **`false`**).

---

## SPC Convective Outlook Monitoring — How It Works

In addition to NWS warnings/watches/advisories, the bot can separately monitor the
[SPC (Storm Prediction Center)](https://www.spc.noaa.gov/) Day 1 and Day 2 Convective Outlooks
and alert when a monitored location is in any non-"None" categorical risk — a general
thunderstorm risk (`TSTM`) or higher. The same notification bundles that location's tornado,
wind, and hail probability for the day.

- **Locations monitored** are derived from the same `Location.Zones` (or `Location.Counties` if
  `Zones` is empty) already configured for warning geo-filtering — there is no separate
  location list to maintain. Each zone/county's polygon is fetched once from the NWS zone API.
  Resolution happens once at startup and is cached for the life of the
  process — restart the bot after changing `Zones`/`Counties` for SPC monitoring to pick up
  the change.
- **Categorical risk** (`TSTM` / `MRGL` / `SLGT` / `ENH` / `MDT` / `HIGH`) is checked
  independently for Day 1 and Day 2. A location with no categorical match ("None") never
  triggers an alert, on either day.
- **Tornado / Wind / Hail probabilities** and conditional intensity groups (CIG) are looked up the
  same way, taking the highest value across all monitored locations.
- **Glance layout** (`NwsAlert.IsGlance`, `FormatGlance`) — the post is written for someone reading a
  phone notification, so the headline alone carries the day, tornado chance and category:
  ```
  ⚠️ TODAY: Tornado 5%, Slight Risk
  Tornado CIG1 | Wind 15% | Hail < 5%
  Until Thu 7:00 AM

  https://www.spc.noaa.gov/products/outlook/day1otlk.html
  ```
  Discord and Pushover show the headline as their title and leave it out of the body. Later parts are
  dropped whole when they don't fit, so a short platform loses the link or credits, not the numbers.
  Below 2% the headline is just the category. An outlook that starts later (Day 2) shows
  `Valid Thu 7:00 AM to Fri 7:00 AM` from SPC's `VALID_ISO`.
- **Missing data is never shown as low risk.** `< 2%` means SPC drew no tornado contour there. If a
  hazard file can't be downloaded, or its `ISSUE_ISO` differs from the category file's (a stale
  copy), the outlook is held and re-checked on the next poll. On the third check it posts anyway with
  `unavailable` for that hazard, so one broken file can't silence outlooks.
- **Checked every `Spc.CheckIntervalSeconds`** (default 1800s = 30 min) — independent of
  `Polling.PollIntervalSeconds`, since SPC re-issues the Day 1 outlook ~5x/day and Day 2 ~2x/day;
  checking more often has no benefit.
- **Re-alerts on every new SPC issuance by default**, not only on a category change — if a location
  stays `SLGT` across three consecutive Day 1 re-issuances, you will get three separate notifications
  that day. `Spc.SkipUnchanged` turns that off (see *Trend and skipping* below). Deduplication keys off the SPC product's own issuance timestamp, reusing the same
  `posted_alerts.txt` tracking file as NWS alerts.
- **Trend and skipping** — `SpcOutlookHistory` keeps the last outlook seen for each day in
  `spc_outlook_state.json`, keyed by the outlook's end time because that stays the same when Day 2
  becomes Day 1. Rules worth knowing:
  - The comparison is with the last outlook *seen*, including ones `MinRisk` kept from posting.
  - Decreases post like increases. Falling to no risk or below `MinRisk` posts once as "Risk dropped
    to …", but only when `SkipUnchanged` or `MinRisk` is set; otherwise it is silent, as before.
    It carries the earlier outlook's severity so the same platforms receive it.
  - An outlook older than the remembered one is ignored. From about 06Z to 07Z, SPC's Day 2 file
    still holds yesterday's outlook for the day the new Day 1 covers.
  - An `unavailable` hazard keeps its last known value, so it can't create a false trend.
  - The file stores the monitored area and is discarded when that changes. Days are kept for a week
    after they end. The file is written after posting, so a restart mid-post doesn't lose an outlook.
  - In June 2026 outlooks replayed over Minnesota county groups, about two-thirds of posts were
    unchanged and about half were `TSTM` only, which is why these settings exist.
- **Delivery** goes through the exact same platform pipeline as NWS alerts — every enabled
  platform receives outlook posts, subject to that platform's existing `MinSeverity`/
  `EventTypes` filters (see [Filtering SPC outlook posts per platform](#filtering-spc-outlook-posts-per-platform)
  below).
- **Outlook map image** — each outlook post includes a categorical risk map image (the tornado
  probability map when tornado chance is at or above `Spc.TornadoFocusPercent`) generated by
  [Iowa State's IEM Mesonet plotting service](https://mesonet.agron.iastate.edu/plotting/auto/?q=220)
  (free, no API key), cropped to the location's forecast office (WFO) and state. It flows through
  the same `MapImageUrl` field as Mapbox alert maps, so it reaches every platform that supports
  images — see [Map Images](#map-images--internals) for the per-platform behavior table. The WFO and
  state come from the same NWS zone lookup used for centroid resolution, so there's no extra
  config or API call. Image generation is skipped (post still goes out, text-only) if the WFO or
  state can't be resolved for a location — this can happen for some Alaska/Pacific/Caribbean
  offices, whose IEM-side codes use an ICAO prefix (e.g. `PAFC`) that doesn't match the plain CWA
  id the NWS API returns (e.g. `AFC`).

- **Area matching (`MonitoredLocation.IsIn`)** — with `AreaMatch` at `Overlap`, a risk area counts
  when any part of a zone/county is inside it; sharing only a border doesn't. `Center` checks just the
  center point, as the bot did before the setting existed. Replaying June 2026 over Minnesota's 87
  counties, center matching missed about 1 in 5 county outlooks with 5%+ tornado risk and 1 in 3
  county/MCD matches. The cost is an occasional post for a risk area that only clips a corner. The
  other feeds (ERO, PWPF, WSSI, CPC) still use the center point.

### Discord role mentions

`DiscordService` puts role mentions and the post title in the message `content`, because mentions
inside an embed don't notify anyone. `allowed_mentions` lists only the configured role IDs, so alert
text can never mention anyone else. Role IDs belong to one server, so they are set per webhook.

- **Which roles:** `Servers[].Tags` maps an alert type to a list of role IDs. A key
  matches the whole event name, ignoring case, with `*` for any text, or a feed's name as used in the
  `Include*` settings (`SpcOutlooks`, `SpcMcd`, ...). Every matching key applies, without repeats.
  New NWS event types need no code. A new feed needs one line in `NwsAlert.FeedName`.
- **When:** the first post of a VTEC event, an area expansion (`EXA`/`EXB`), or a worse damage tag
  (none, then `CONSIDERABLE`, then `DESTRUCTIVE`/`CATASTROPHIC`). Never for `CAN`, `EXP`, `UPG` or a
  cancellation. A watch upgraded to a warning is a new event. Posts without VTEC, including
  the bot's own feeds, mention unless `messageType` is `Update` or `Cancel`.
- **Why not `messageType` alone:** NWS sends some continuing alerts as `Alert`, and an event's first
  alert can be replaced by an update between two polls.
- **State:** kept in memory per webhook, and only after a successful post. After a restart, the next
  update to an ongoing event can mention once more.

### Quiet Telegram updates

With `Telegram.QuietUpdates` on, `NwsAlert.IsRoutine` decides which posts arrive without a sound. It
is a list of what may be silent, not of what may sound, so a new or unexpected alert is audible:

- **Silent:** SPC outlooks, HWO, ERO, PWPF, WSSI, Weather Story, CPC, and "Risk dropped" posts.
- **Sounds:** everything issued by NWS (warnings, watches, advisories, statements, cancellations),
  mesoscale discussions, any Extreme-severity post, and outlooks flagged `IsHighlighted`: tornado
  chance at or above `Spc.TornadoFocusPercent`, higher than in the previous outlook, or unavailable.

### Filtering SPC outlook posts per platform

SPC outlook alerts flow through each platform's existing `MinSeverity`/`EventTypes` dials —
no new filter fields were added:

- **Event names** — `SPC Day 1 Convective Outlook` and `SPC Day 2 Convective Outlook`. Use
  these in a platform's `EventTypes` if you want that platform to opt in or out of outlook
  posts specifically (e.g. push notifications only, not social media).
- **Severity mapping** — the categorical risk is mapped onto the same severity scale used by
  NWS alerts, so `MinSeverity` and the Pushover emergency-priority escalation work
  automatically:

  | Categorical Risk | Mapped Severity |
  |---|---|
  | `HIGH` | Extreme |
  | `MDT` | Severe |
  | `ENH` | Severe |
  | `SLGT` | Moderate |
  | `MRGL` | Minor |
  | `TSTM` | Minor |

  For example, a platform configured with `"MinSeverity": "Severe,Extreme"` will receive
  `ENH`/`MDT`/`HIGH` outlook posts but not `TSTM`/`MRGL`/`SLGT` ones.

---

## SPC Mesoscale Discussion Monitoring — How It Works

In addition to NWS alerts and SPC Convective Outlooks, the bot can monitor
[SPC Mesoscale Discussions (MCDs)](https://www.spc.noaa.gov/products/md/) — short-fuse
products issued by the Storm Prediction Center that highlight areas of developing or
ongoing severe weather potential, often ahead of or alongside active tornado/severe
thunderstorm watches.

- **Area matching** works as it does for SPC Outlooks, controlled by `SpcMcd.AreaMatch`: by default
  an active MCD is posted when its polygon (from its LAT…LON block) overlaps any monitored
  zone/county.
- **Active detection** is based on the "Valid DDHHMM Z – DDHHMM Z" line in the product
  text. Only MCDs currently within their valid window are posted.
- **Data source** — MCDs arrive via the NWS products API (`/products?type=SWO` from KWNS).
  Each new product is fetched individually to check for "SWOMCD" in the header.
- **Glance layout** — the headline carries the chance of a watch and SPC's most probable peak tornado
  strength, or names the watch already in effect. Non-severe discussions show their topic
  (`MCD: Heavy snow`). A line SPC leaves out of the text is left out of the post:
  ```
  ⚠️ MCD: Watch chance 40%, Peak tornado 85-110 mph
  Severe potential, Watch possible | Wind 55-70 mph | Hail 1.50-2.50 in
  portions of the Michigan Upper Peninsula
  Until Tue 8:00 PM
  ```
- **Image** — each post includes the SPC's own MCD graphic
  (`https://www.spc.noaa.gov/products/md/{year}/mcd{NNNN}.png`), pre-generated by SPC.
  SPC can publish the text before the graphic, so if the graphic returns 404 the MCD is held and
  retried on each poll for up to 5 minutes (`SpcMcdService.ImageWaitLimit`), then posted with the
  Mapbox fallback map. Any other download failure goes straight to the fallback. Holding one MCD
  doesn't delay other alerts, and finding it already starts expedited polling, so retries run at
  `ActiveAlertPollIntervalSeconds`. A held MCD can go out up to one poll after the 5 minutes.
- **Fallback map** — the MCD's LAT…LON outline is set as the alert's `GeometryJson`, so the
  Mapbox fallback draws the MCD polygon and zooms to it (requires `Map.Enabled` and a token).
- **Deduplication** uses the same `posted_alerts.txt` as NWS alerts, keyed on
  `SPC-MCD-{year}-{num}`.
- **Per-platform opt-in** — MCDs are controlled by the separate `IncludeSpcMcd` flag on
  each platform, independent of `IncludeSpcOutlooks`. You can enable MCDs on a platform
  while suppressing Convective Outlooks, or vice versa.
- **Expedited polling** — finding a new MCD triggers the same accelerated poll interval
  as a severe/extreme NWS alert, keeping the bot in fast-poll mode while active weather is ongoing.

`CheckIntervalSeconds` (default 300 = 5 min) controls how often the bot queries the NWS products
API for new MCDs. MCDs are valid for 1–3 hours, so sub-5-minute intervals have diminishing
returns. The event name for `EventTypes` filtering is `SPC Mesoscale Discussion` (severity
`Severe`).

---

## Hazardous Weather Outlook (HWO) — How It Works

The bot can also monitor the [Hazardous Weather Outlook](https://www.weather.gov/media/directives/010_docs/pd01005017curr.pdf)
(HWO), a plain-text product each local NWS office issues 1-2x/day summarizing hazards expected
over the next 7 days. Unlike every other alert type in this bot, HWO carries no polygon and no
map image — it's pure text, and delivery is opt-in per platform since it's intended primarily
for personal use rather than broad social media distribution.

- **WFO resolution** — the bot resolves the responsible forecast office(s) (WFO) from the same
  `Location.Zones`/`Location.Counties` used everywhere else, via the NWS zones API. If your
  monitored area spans multiple WFOs, each office's latest HWO is fetched and posted independently.
- **Data source** — HWO arrives via the NWS text products API
  (`/products/types/HWO/locations/{wfo}`), the same family of endpoints used for SPC MCDs.
  The bot fetches the most recent issuance per WFO each check cycle.
- **Text cleanup** — the raw teletype product text is stripped of the WMO/AFOS header codes,
  the UGC zone/county code list and the trailing `$$` terminator, then mid-sentence line
  wraps within each paragraph are collapsed into single lines while section breaks (e.g.
  `.DAY ONE...`) are preserved. The full cleaned text is posted — there is no separate
  "instruction" field to summarize, so nothing is dropped for length except by each platform's
  own character limit.
- **County names** — the UGC block's county names (`Mille Lacs-Kanabec-…`) are kept as a single
  `Counties: Mille Lacs, Kanabec, …` line after the title block (`HwoService.ExtractCountyNames`); the
  codes and the repeated timestamp are dropped. It lists every county the product covers, not just
  your `Location` ones. A block with codes only adds no line.
- **Deduplication** uses the same `posted_alerts.txt` as everything else, keyed on the NWS
  product's UUID (`HWO-{wfo}-{uuid}`), so each new issuance posts exactly once.
- **All-clear suppression** — `HwoSettings.SkipIfNoHazards` (default `true`) checks the raw
  product text's `.DAY ONE...` and `.DAYS TWO THROUGH SEVEN...` sections; if both contain the
  standard "No hazardous weather is expected at this time" boilerplate, the issuance is not
  posted at all (`HwoService.ReportsNoHazards`). Most HWO issuances are routine all-clears, so
  this keeps the feed limited to issuances that actually flag something. If either section can't
  be located (unexpected product format), the issuance is posted rather than silently dropped.
  Set `SkipIfNoHazards: false` to post every issuance regardless of content.
- **No map image** — `DownloadMapImageAsync`/Mapbox fallback are skipped entirely for HWO
  since there's no geometry to plot.
- **Per-platform opt-in** — controlled by `IncludeHwo` on each platform's settings, defaulting
  to `false`. Enable it only where you want the full text delivered (e.g. a personal Discord DM
  or Telegram chat) — platforms with small character limits (X, Bluesky, Twilio) will receive a
  truncated version since the full text commonly runs 800-2000+ characters.
- **Severity** — HWO alerts are posted with `Severity: Unknown` (NWS has no severity concept for
  this product). If a platform's `MinSeverity` filter excludes `Unknown` (e.g. it's set to
  `"Severe,Extreme"`), that platform will not receive HWO posts even with `IncludeHwo: true`.

The event name for `EventTypes` filtering is `Hazardous Weather Outlook`.

---

## WPC Excessive Rainfall Outlook (ERO) — How It Works

The bot can also monitor the [WPC (Weather Prediction Center) Excessive Rainfall Outlook](https://www.wpc.ncep.noaa.gov/qpf/excessive_rainfall_outlook_ero.php)
(ERO) — Day 1 and 2 forecasts of the probability that rainfall will exceed flash flood
guidance near a point, categorized into four risk levels: Marginal (≥5%), Slight (≥15%),
Moderate (≥40%), and High (≥70%). Note: despite living alongside the SPC-issued feeds in this
bot, ERO is a **WPC** product, not SPC. Day 3 is intentionally not checked — WPC's Day 3
outlook is low-confidence enough that it produced noisy, low-value alerts in practice.

- **Locations monitored** reuse the same `Location.Zones`/`Location.Counties` centroids as
  SPC Outlook/MCD — resolved once at startup and cached for the life of the process.
- **Categorical risk** (`Marginal` / `Slight` / `Moderate` / `High`) is checked independently
  for Day 1 and 2 against WPC's GeoJSON feeds
  (`https://www.wpc.ncep.noaa.gov/exper/eromap/geojson/Day{1,2}_Latest.geojson`). A location
  with no categorical match ("None"/sub-5%) never triggers an alert, on either day.
- **Checked every `Ero.CheckIntervalSeconds`** (default 1800s = 30 min) — independent of
  `Polling.PollIntervalSeconds`.
- **Re-alerts on every new WPC issuance**, not only on a category change, the same as SPC
  Outlook. Deduplication keys off WPC's own issuance timestamp, reusing the same
  `posted_alerts.txt` tracking file as everything else.
- **Outlook map image** — each post includes a categorical risk map image generated by
  [Iowa State's IEM Mesonet plotting service](https://mesonet.agron.iastate.edu/plotting/auto/?q=220)
  (free, no API key), the same service used for SPC Outlook maps, cropped to the location's
  forecast office (WFO) and state.
- **Details link** — each post links to WPC's own interactive ERO page
  (`https://www.wpc.ncep.noaa.gov/qpf/ero.php?opt=curr&day={day}`).

> **Caveat:** Each location is reduced to a single centroid point, so a
> location very near the edge of a risk area may not perfectly reflect that polygon's true
> boundary.

### Filtering ERO posts per platform

ERO alerts flow through each platform's existing `MinSeverity`/`EventTypes` dials — no new
filter fields were added beyond `IncludeEro` (see [Configuration Reference](#configuration-reference)):

- **Event names** — `WPC Day 1 Excessive Rainfall Outlook` and `WPC Day 2 Excessive Rainfall Outlook`.
- **Severity mapping** — WPC's own category names don't line up 1:1 in name with this bot's
  Severity scale, only in rank order:

  | WPC Category | Mapped Severity |
  |---|---|
  | High | Extreme |
  | Moderate | Severe |
  | Slight | Moderate |
  | Marginal | Minor |

  For example, a platform configured with `"MinSeverity": "Severe,Extreme"` will receive
  `Moderate`/`High` ERO posts but not `Marginal`/`Slight` ones.

---

## WPC Winter Weather Outlook (PWPF) — How It Works

The bot can also monitor the [WPC Probabilistic Winter Precipitation Forecast](https://www.wpc.ncep.noaa.gov/pwpf/wwd_accum_probs.php)
(PWPF) — Day 1 and Day 2 probabilities that 24-hour snowfall will reach ≥1/2/4/6/8/12/18" and
that 24-hour freezing-rain accretion will reach ≥0.01/0.10/0.25/0.50". This is the gridded,
WPC-ensemble-derived product behind the "Winter Weather Forecasts" page, not the
forecaster-drawn Winter Weather Desk graphics (those only exist for ≥4/8/12" and have no ≥1"
product, which is why they're not the data source here). Day 3 is intentionally not checked.

- **Locations monitored** reuse the same `Location.Zones`/`Location.Counties` centroids as
  SPC Outlook/MCD/ERO — resolved once at startup and cached for the life of the process.
- **Data source** — one KMZ per threshold and forecast hour from
  `https://www.wpc.ncep.noaa.gov/pwpf/latest_kml/`, named
  `prb_24hsnow_ge{04}_f{024}_cntr_latest.kmz` (snow, zero-padded whole inches) or
  `prb_24hicez_ge{.25}_f{024}_cntr_latest.kmz` (ice, leading-dot fraction). `f024` is Day 1,
  `f048` is Day 2 — the 24-hour period ending 24/48 h after WPC's latest 00Z or 12Z cycle. Each
  KMZ is a zip holding one KML whose `<Placemark>`s are probability contour rings: the
  placemark `<name>` is the contour level (1, 5, 10, 20 … 95) and its `<Polygon>` the ring.
  Placemarks without a `<Polygon>` are just the map labels and are skipped. No extra NuGet
  package is needed — `System.IO.Compression` + `System.Xml.Linq` + the existing
  NetTopologySuite handle it. The document `<snippet>` (`Valid 00Z 09/12/2026 - 00Z 09/13/2026`)
  supplies the valid window.
- **Probability band** — contours are isolines, so a location inside the 40% ring is also inside
  the 10% and 20% rings. `WpcPwpfService.FindBand` therefore takes the *highest* level whose
  polygon covers the location's centroid (0 = outside every contour, <1%). One band per
  threshold per day, taking the max across all monitored locations.
- **When it posts** — for each day and precipitation type, the highest configured threshold whose
  band is ≥ `Pwpf.MinProbabilityPercent` triggers the alert; the post body lists every checked
  threshold with its band (`≥1": 90–95%`, `≥4": 60–70%`, `≥8": 20–30%`, `≥12": <1%`). Snow
  and freezing rain are separate alerts (`WPC Day {n} Snowfall Outlook` /
  `WPC Day {n} Freezing Rain Outlook`).
- **Re-posts only when the forecast goes up.** The dedup ID is
  `WPC-PWPF-Day{n}-{Snow|Ice}-{validStartUtcDate}-ge{threshold}-p{band}`. Before returning an
  alert, the service asks `AlertTrackerService` whether any ID for the same day/type/valid date
  at a *higher* threshold (any qualifying band) or the *same* threshold at the same-or-higher
  band is already in `posted_alerts.txt`; if so, nothing is posted. A forecast that is
  unchanged or downgraded between WPC's 00Z and 12Z cycles is therefore silent; one that climbs
  from `≥4" at 40%` to `≥4" at 60%` or to `≥8" at 40%` posts again. The check reads the
  persisted tracker file, so a restart does not re-post. Because the key includes the valid
  start *date*, tomorrow's Day 1 (a new date) gets its own fresh post even for the same storm
  already announced as today's Day 2 — matching how ERO treats Day 1 and Day 2 as separate.
- **Checked every `Pwpf.CheckIntervalSeconds`** (default 1800s = 30 min) — independent of
  `Polling.PollIntervalSeconds`. WPC only issues twice a day, so nothing is gained by polling
  faster.
- **Outlook map image** — the same zoomed-in Mapbox area map NWS alerts get. The triggering
  threshold's probability ring (the `PwpfBand`-level contour polygon(s)) is unioned, clipped to
  a box around the configured zones/counties padded by half the area's size on each side
  (minimum 0.25°), and handed to `MapService` via `alert.GeometryJson` — so
  `GetMapboxFallbackUrlAsync`'s "priority 1: alert geometry" path draws it exactly like a
  warning polygon, zoomed to the monitored area with the ring's edge visible where it crosses.
  This requires `Map.Enabled` + `Map.AccessToken` (Mapbox); IEM has no autoplot for PWPF and WPC
  offers no per-region render. Without Mapbox, or if the ring can't be clipped, the post falls
  back to WPC's static CONUS-wide Winter Weather Desk graphic
  (`https://www.wpc.ncep.noaa.gov/wwd/day{n}_psnow_gt_{04|08|12}_conus.gif`,
  `day{n}_pice_gt_25_conus.gif`, or `day{n}_composite_conus.gif` for thresholds without a
  dedicated image).
- **Details link** — each post links to WPC's interactive PWPF page pre-filtered to the
  triggering threshold (`.../pwpf/wwd_accum_probs.php?fpd=24&ptype=snow&amt=4&day=1`).
- **Alaska/Hawaii** are not covered — the PWPF grid is CONUS-only.

> **Caveat:** Same as ERO — each location is reduced to a single centroid point, so a
> location straddling a contour may not perfectly reflect the polygon boundary. WPC's own KML
> notes that a contour nested *inside* a higher one means "less than" rather than "more than";
> that inversion is rare and is ignored (the higher enclosing level wins).

### Filtering PWPF posts per platform

PWPF alerts flow through each platform's existing `MinSeverity`/`EventTypes` dials — no new
filter fields were added beyond `IncludePwpf` (see [Configuration Reference](#configuration-reference)):

- **Event names** — `WPC Day 1 Snowfall Outlook`, `WPC Day 2 Snowfall Outlook`,
  `WPC Day 1 Freezing Rain Outlook`, `WPC Day 2 Freezing Rain Outlook`.
- **Severity mapping** — keyed to the highest threshold that met `MinProbabilityPercent`:

  | Snow threshold | Ice threshold | Mapped Severity |
  |---|---|---|
  | ≥12" or ≥18" | ≥0.50" | Extreme |
  | ≥8" | ≥0.25" | Severe |
  | ≥4" or ≥6" | ≥0.10" | Moderate |
  | ≥1" or ≥2" | ≥0.01" | Minor |

  For example, a platform configured with `"MinSeverity": "Severe,Extreme"` only hears about
  ≥8" snow / ≥0.25" ice and up.

---

## WPC Winter Storm Severity Index (WSSI) — How It Works

`WpcWssiService` monitors WPC's Winter Storm Severity Index — expected winter-storm *impact*
(not just amounts) for Days 1-3, rated on five tiers: Winter Weather Area, Minor, Moderate, Major,
Extreme.

- **Data source** — WPC's ArcGIS MapServer
  (`https://mapservices.weather.noaa.gov/vector/rest/services/outlooks/wpc_wssi/MapServer`), linked
  from the "REST Service Links" on WPC's WSSI page. It has no WFO/zone field, so the service sends a
  spatial query: every configured zone/county centroid goes in one `esriGeometryMultipoint`
  (`inSR=4326`, `esriSpatialRelIntersects`). That's 15 requests per check regardless of how many
  zones are configured — 5 components × Day 1/2/3 layers:

  | Component | Day 1/2/3 layer IDs |
  |---|---|
  | Overall | 1, 2, 3 |
  | Snow Amount | 6, 7, 8 |
  | Snow Load | 11, 12, 13 |
  | Ice Accumulation | 16, 17, 18 |
  | Blowing Snow | 24, 25, 26 |

  Layers 0/5/10/15/23 are group layers (querying them returns a 400) and 4/9/14/19/27 are the
  Days 1-3 combined layers, which duplicate the per-day ones.
- **Polygons are nested** — a point inside a Moderate polygon also intersects the Minor and Winter
  Weather Area polygons. The service keeps the highest impact per component.
- **One combined post** listing each component at or above `Wssi.MinImpact`, highest first
  (e.g. `Snow Amount: Major Impacts` / `Overall: Moderate Impacts`). Headline uses the single
  highest impact. `Expires` is the latest `end_time` among qualifying polygons.
- **Time formats** — UTC strings, not ArcGIS date fields, and WPC has changed their shape without
  notice. Originally `issue_time` was `"2026-11-22 0114Z"` and `start_time`/`end_time` were
  `"00Z 11/22/26"`; by 2026-12-21 all three were `"10Z 2026/12/21"`. `ParseIssueTime` and
  `ParseWssiTime` accept both. If a future change matches neither, `issue_time` parses to null,
  no alert is built, and the only symptom is the warning `Wssi: Impact found but issue_time was
  unparseable; skipping.` on every check, so grep for that first when WSSI stops posting.
- **Dedup ID** — `WPC-WSSI-{issueUtcDate}-{highestImpact}`, deliberately *not* the full
  `issue_time`: WSSI re-issues every 2 hours, so keying on it would repost the same storm about 12
  times a day. The result posts once per day and again only when the highest impact level changes.
- **Map image** — WPC's per-office static graphic,
  `https://www.wpc.ncep.noaa.gov/wwd/wssi/images/WSSI_OVERALL_{WFO}.png` (WFO from the first
  resolved zone), with the usual Mapbox fallback if it fails to download.
- **Details link** — `https://www.wpc.ncep.noaa.gov/wwd/wssi/wssi.php?id={WFO}`.
- **Alaska/Hawaii** are not covered — WSSI is CONUS-only.

> **Caveat:** Same as ERO/PWPF — each location is reduced to a single centroid point.

### Filtering WSSI posts per platform

- **Event name** — `WPC Winter Storm Severity Index`.
- **Severity mapping** (highest impact across all components):

  | WSSI impact | Mapped Severity |
  |---|---|
  | Extreme | Extreme |
  | Major | Severe |
  | Moderate | Moderate |
  | Minor / Winter Weather Area | Minor |

---

## Weather Story — How It Works

`WeatherStoryService` posts the graphics a local NWS office publishes on
`https://www.weather.gov/{office}/weatherstory` — a forecaster-made image plus a short caption per
tab (e.g. "4-Day Forecast", "Weekend Snowfall Potential"). It reads the office's public feed, not
the HTML page, so there is no scraping and no API key.

- **Feed** — `https://www.weather.gov/source/{office}/wxstory/wxstory.xml`. Each `<graphicast>`
  has `title`, `description` (the caption), `FullImage`, `order`, `graphicNumber` (the CMS slot),
  and `StartTime`/`EndTime` in Unix seconds UTC. The root element is a bare `<xml version="1.0">`
  rather than an XML declaration; it parses as an ordinary element with `XDocument`, so don't swap
  in a stricter parser.
- **Which office** — resolved from `Location.Zones`/`Counties` via `NwsZoneService` (same as HWO).
  State-only config isn't supported.
- **What counts as current** — `StartTime <= now < EndTime`. The feed keeps expired entries (and
  some have `StartTime == EndTime`), so this filter is required.
- **Slots aren't sequential** — `graphicNumber` is an arbitrary CMS slot (gaps and out-of-order are
  normal), and the image file `Tab{N}FileL.png` is overwritten in place when a slot is reused. The
  service only ever uses the URL the feed hands it for a *current* entry.
- **Dedup ID** — `WXSTORY-{OFFICE}-{graphicNumber}-{StartTime}`. Reusing a slot for a new story
  changes `StartTime`, so it posts again; re-fetching the same story doesn't. Image content isn't
  hashed — if an office replaces a graphic's image without changing its `StartTime` (not observed),
  it won't re-post.
- **Conditional GET** — the feed sends `Last-Modified` (verified: `If-Modified-Since` returns 304).
  The last body is kept per office and re-evaluated against the clock on a 304, so a story whose
  `StartTime` is still in the future when first fetched is picked up when it becomes current.
- **Image** — the feed's `FullImage` URL goes in `MapImageUrl`, so the orchestrator's normal
  download-then-attach path handles it. Unlike NWS alerts there is **no Mapbox fallback**: a generic
  map under a forecaster's caption would mislead, so if the download fails the story posts text-only.
  Instagram requires an image and skips it in that case.
- **Post text** — `🗒️ {title}` + the caption + the weather.gov page link, with no Issued/Expires/
  Issued-by lines so short platforms (X, Bluesky) keep the caption. `Severity` is `Unknown`
  (narrative only, like HWO), so a per-platform `MinSeverity` filter will exclude these.
- **First run** — every currently-active story posts once on first enable (typically 2–5), then only
  new issuances.
- **Rate limits** — NWS publishes none for this feed; the default 10-minute interval plus 304s keeps
  it light. The shared `User-Agent` is set in `Program.cs`.

---

## CPC Day 8-14 Hazards Outlook — How It Works

`CpcHazardsService` watches NOAA's [Climate Prediction Center Day 8-14 Hazards Outlook](https://www.cpc.ncep.noaa.gov/products/predictions/threats/threats.php)
and gives an early "start watching this" heads-up when a monitored location is inside a hazard
area 8 to 14 days out. Locations are the centroids of `Location.Zones`/`Counties` (via
`NwsZoneService`, as for ERO/WSSI); state-only config isn't supported.

- **Data** — one KML per hazard in the same directory as the page: `snow_prob_D8_14.kml`,
  `wind_prob_D8_14.kml`, `prcp_prob_D8_14.kml`, `temp_prob_D8_14.kml`, `excess_heat_prob_D8_14.kml`
  (the deterministic `*_D8_14.kml` files were empty when checked, so only the `_prob_` files are
  used). CPC issues around 3 PM Eastern, usually on weekdays but sometimes on weekends (one came out Sunday 2026-12-27), so the bot checks every day. Files carry `Last-Modified`; the bot sends
  `If-Modified-Since` (verified: 304), so unchanged files cost almost nothing and a 304 is
  never an error.
- **KML shape** — each `<Placemark>` is one hazard area: `<MultiGeometry>` holding one or more
  `<Polygon>`s (with `innerBoundaryIs` holes handled, though none has been seen), and a CDATA HTML
  table in `<description>` with `Label` ("Slight Risk of Heavy Snow"), `Start_Date`, `End_Date`
  (`M/d/yyyy`, e.g. `1/4/2027`, no leading zeros; no time zone) and `Start_Dt2`/`End_Dt2` (`<Null>` so far; a real second window is
  treated as an extra area). The table is read with tolerant regexes, not a schema. The level is the
  first word of the label (Slight / Moderate / High). Several placemarks of the same hazard with
  different dates can overlap; each is checked separately.
- **What changes post** — per hazard, the bot builds the set of `(label, level, start, end)` tuples
  covering any monitored location and diffs it against the set saved last time:
  - a tuple that is **new** (entered an area, level changed, dates changed) → one alert, sent as an
    **Update** (`🔄 UPDATE:` prefix) if the hazard already had something saved;
  - the hazard going from something to **nothing** (with `PostWhenDropped`) → one "No longer in the
    CPC … risk area" alert, sent as a **Cancel** (`✅ CANCELLED:` prefix) with the last-seen level's
    severity so every platform that got the entry also gets the exit;
  - one window ending while another remains → silent; identical tuples → nothing.
- **State file `cpc_state.txt`** — one line per tuple (`hazard<TAB>label<TAB>level<TAB>start<TAB>end`),
  written after a check that changed something. `AlertTrackerService` alone can't do this job: it only
  knows "was this ID posted", can't answer "was the location in the area last time", and forgets IDs
  after 7 days. Deleting the file makes every currently-active area post once more. If it can't be
  written, a warning is logged and a restart may re-post.
- **Dedup ID** — `CPC-{hazard}-{level}-{start}-{end}-{lastModified}` (and `CPC-{hazard}-CLEAR-{lastModified}`).
  The state diff decides *whether* to post; the Last-Modified suffix only keeps each decision's ID
  unique so a window that goes A→B→A within 7 days isn't swallowed by the tracker. It does not
  cause a re-post every weekday, because an unchanged set never reaches the tracker.
- **Severity** — Slight → `Minor`, Moderate → `Moderate`, High → `Severe`; deliberately low because
  it is days out. Platform `MinSeverity` is an allow-list, like every other feed.
- **Post text** — `Headline` is the label plus the window (`Slight Risk of Heavy Snow, Wed Dec 23 - Sat
  Dec 26`); `Expires` is the end of `End_Date` in `Location.TimeZone`; the body says it is an early
  heads-up and links the CPC page. The counties are not named — alerts say "Monitored Area".
- **Image** — CPC's national map PNG (`snow_probhazards_d8_14_contours.png`,
  `wind_probhazards_…`, `precip_probhazards_…` (note: `precip`, not `prcp`), `temp_probhazards_…`);
  heat has no image of its own and uses the combined `hazards_d8_14_contours.png`. If the download
  fails it falls back to Mapbox like WSSI/PWPF.
- **Why `IncludeCpc` defaults to `false`** — Slight is only about a 20–40% chance of the hazard
  somewhere in the area, 8–14 days out, so it suits a personal channel (e.g. Pushover), not a public page.
- **HTTP** — a read-only GET with the standard resilience handler; the shared `User-Agent` is set in `Program.cs`.

---

## Alert History — How It Works

With `History.Enabled` on, `AlertHistoryService` adds one row to the `alerts` table in
`alert_history.db` (SQLite) for every alert, right after it is posted.

- **What is saved** — every NWS alert and feed post the bot handles, including updates and
  cancellations, even if every platform's filter skipped it. Not saved: alerts excluded by
  `Nws.Filter*`, and outlooks skipped by `Spc.SkipUnchanged` or `Spc.MinRisk`.
- **Counting** — each update is its own row, so count events with `COUNT(DISTINCT vtec_event)`.
  `vtec_event` (e.g. `FFC.TO.W.5.2026`) is the same across an event's updates, and blank for alerts
  without VTEC and for the bot's own feeds.
- **Columns** — `feed` is `Nws` or the name from the `Include*` settings. Times are UTC
  (`2026-12-26T19:00:00Z`); `recorded` is when the bot saved the row. `ugc` is comma-separated.
- **Duplicates** — `id` is the primary key, so an alert handled twice is saved once.
- **Failures** — logged as `History:` errors and never thrown, so they can't stop an alert. The file is
  opened at startup, so a problem shows in the startup log.
- **Changing the table later** — `PRAGMA user_version` is `1`. Raise it with any schema change.

Warnings per type for a year:

```sql
SELECT event, COUNT(DISTINCT vtec_event) AS events
FROM alerts
WHERE feed = 'Nws' AND sent >= '2027-01-01' AND sent < '2028-01-01'
GROUP BY event ORDER BY events DESC;
```

**The native library:** SQLite needs a native library, but `deploy.yml` and `update.ps1` copy only the
executable. The `EmbedNativeSqlite` target in `NwsAlertBot.csproj` embeds it in platform-specific
builds, and `NativeSqlite` writes it next to the executable when history is on. Don't replace this
with `IncludeNativeLibrariesForSelfExtract`: that unpacks to `$HOME/.net` at startup, and a service
account without a home folder then can't start the bot at all.

---

## Map Images — Internals

For each NWS alert (warnings, watches, advisories), `MapService.GetMapUrlAsync` generates an
image URL and attaches it via the alert's `MapImageUrl` field to every platform that supports
images. SPC Convective Outlook, SPC MCD, WPC ERO, and WPC PWPF posts get their own image independently of
`MapService` entirely (built directly from spc.noaa.gov/wpc.ncep.noaa.gov by their own services)
through the same `MapImageUrl` field, so the platform behavior table in the README's
[Map Images](../README.md#map-images-mapbox) section applies to all of them.

Map images are generated from two sources depending on the alert type. **`Map.Enabled` and
`Map.AccessToken` only gate the Mapbox source** — the two IEM paths below need no account/token
and are always attempted first, regardless of whether Mapbox is configured. (Before this was
decoupled, `Map.Enabled: false` — the shipped default — silently skipped IEM too, so a fresh
install with no Mapbox account got no map images at all for ordinary NWS alerts.)

**IEM (primary — most NWS alerts):** The bot parses the VTEC code from each NWS alert
(`parameters.VTEC`) and requests a pre-rendered PNG from Iowa State University's IEM Autoplot
service (plot #208). The image shows the exact NWS warning polygon, county boundary lines, and
a NEXRAD radar overlay — no geometry math, no URL size limit. Requires no API key. Used for
any alert with a VTEC code where the action is not CAN or EXP.

Before requesting the PNG, the bot calls IEM's VTEC JSON API (`/json/vtec_event.py`) to verify
the event exists in IEM's database. IEM returns HTTP 200 with a fixed default demo image for
any unknown event — it does not return a 404 — so the pre-flight check is required to avoid
posting the wrong map. If the event is not found, the bot falls back to Mapbox.

Some NWS phenomena codes differ from IEM's internal codes. Known aliases are tried automatically:
`HT.W` (Heat Warning) and `EH.W` (Excessive Heat Warning) both map to `XH.W` in IEM (Extreme
Heat Warning — IEM's code for this product since March 2025).

**IEM autoplot #217 (Special Weather Statements):** SPS alerts carry no VTEC code, so the bot
uses a different IEM endpoint. It parses `parameters.AWIPSidentifier` (AFOS PIL, e.g. `SPSMPX`)
and `parameters.WMOidentifier` (e.g. `WWUS83 KMPX 011045`) from the NWS alert to construct the
IEM product ID: `YYYYMMDDHHmm-K{WFO}-{WMO6}-SPS{WFO}`. The timestamp uses the DDHHMM from the
WMO header (not the alert `sent` field, which may lag by 1-2 minutes due to NWS processing).

The same demo-image trap applies: IEM returns HTTP 200 with a placeholder image for unknown
products. Before returning the URL, the bot verifies the SPS is indexed by querying IEM's
active SPS GeoJSON feed (`/geojson/sps.geojson?wfo={WFO}`) and matching the issue time within
a 5-minute window. If not yet indexed, the bot falls back to Mapbox.

**Mapbox (fallback — non-VTEC events and cancelled/expired alerts):** Used when no VTEC code
is present. The map area and overlay are determined by:
1. The **alert's own GeoJSON geometry polygon** (most NWS alerts include one).
2. **Dissolved county perimeter** — when no polygon is in the alert, the bot fetches geometry
   for each UGC zone/county code from the NWS zone API and dissolves shared borders so only the
   outer perimeter of the combined area is drawn.
3. **Bounding box only** — if no geometry is available at all.

For setup and the per-platform behavior table, see the README's
[Map Images (Mapbox)](../README.md#map-images-mapbox) section.

---

## Alert Details Links — Internals

Every alert's `DetailsUrl` is rendered as a `Details: {url}` line on every platform:
`NwsAlert.FormatPost` appends it for X/Facebook/Discord/DiscordDm/Telegram/Mastodon/Bluesky/
Instagram, `PushoverService.BuildBody` appends it for Pushover, and
`PlatformHelpers.BuildSmsText` appends it for Twilio/VoIP.ms. All three skip appending it when
the URL is already present verbatim in `Instruction` — ERO/PWPF bake their details
link directly into `Instruction` at construction time (see below) so it survives on platforms
that only ever rendered `Instruction`; without this dedup check every alert from those four
sources would show the link twice. All three also only append the line if it fits within the
platform's character limit — never truncating the URL itself.

`DetailsUrl` must be a server-rendered, human-readable webpage — not a JSON API endpoint.
Sending a raw `api.weather.gov/alerts/{id}` or `api.weather.gov/products/{uuid}` link in an SMS
causes iOS/Android link-preview generators to fetch and render the raw JSON body inline in the
message thread, which is unreadable and was the original motivation for this design.

- **NWS alerts** (`NwsAlertService.BuildDetailsUrl`): built from `parameters.AWIPSidentifier`
  (AFOS PIL, e.g. `NPWDLH` — 3-char product category + 3-char WFO id) into
  `https://forecast.weather.gov/product.php?site=NWS&issuedby={wfo}&product={product}&format=CI&version=1&glossary=0`
  — the same text-product viewer used natively on weather.gov, confirmed server-rendered (no JS
  required to show content). Falls back to IEM's VTEC event browser
  (`https://mesonet.agron.iastate.edu/vtec/?wfo=K{wfo}&phenomena={phenom}&significance={sig}&eventid={etn}&year={year}`,
  built from the already-parsed VTEC fields) only if the AFOS PIL is missing or fails
  `AwipsIdPattern` (`^[A-Z]{6}$`). The IEM page is a JS single-page app — real content requires a
  live browser, so it renders as a generic "not found" placeholder to anything that only fetches
  the initial HTML (like a link-preview bot) — inferior for previews, but still a real page once
  opened, unlike a JSON dump.
- **HWO** (`HwoService.FetchLatestAsync`): same `forecast.weather.gov/product.php` viewer, built
  directly from the already-resolved WFO and the fixed `HWO` product code — no AFOS-PIL parsing
  needed since HWO's PIL is always `HWO{wfo}`.
- **SPC Outlook / SPC MCD / WPC ERO / WPC PWPF**: link directly to the human-facing SPC/WPC product pages
  (`spc.noaa.gov/products/outlook/...`, `spc.noaa.gov/products/md/...`,
  `wpc.ncep.noaa.gov/qpf/ero.php...`, `wpc.ncep.noaa.gov/pwpf/wwd_accum_probs.php...`) — these
  were never API endpoints, so no change was needed.

Note that `forecast.weather.gov/product.php?...&version=1` shows the *latest* issuance of that
AFOS PIL for that office, not necessarily the exact issuance instance tied to an older alert (e.g.
if the same office has since issued a newer Tornado Warning under the same PIL). This is an
accepted, minor gap — correct almost all of the time, and still far better than a raw JSON link.

---

## References

- NWS REST API documentation: https://www.weather.gov/documentation/services-web-api
- NWS VTEC explanation (complete phenomena list): https://www.weather.gov/media/vtec/VTEC_explanation_ver9.pdf
- Zone and county code lookup: https://www.weather.gov/gis/ZoneCounty
- Active alerts by zone (test URL): https://api.weather.gov/alerts/active?zone=MOZ066
- Meta Graph API (Facebook/Instagram): https://developers.facebook.com/docs/graph-api
- X (Twitter) API v2: https://developer.twitter.com/en/docs/twitter-api
- Bluesky AT Protocol: https://docs.bsky.app/docs/get-started
- Mastodon API: https://docs.joinmastodon.org/methods/statuses/
