# Rubidium

A Windows service that calls URLs on a schedule. Each schedule pairs a crontab expression with an action URL;
at every occurrence Rubidium sends an HTTP `GET` to the URL and logs the result to a file.

- Each schedule runs in its own isolated async loop, so a slow or failing URL never delays the others.
- Runs of the same schedule never overlap. If a run lasts past later occurrences, those are skipped (with a
  warning in the log), not caught up afterwards. Occurrences missed while the service was stopped are not run.
- A `2xx` response is success. Any other status, a timeout (30 seconds unless configured) or a connection
  error is logged as an error. Failures other than a timeout are retried every minute until the call succeeds
  or the next scheduled run is due; see [Timeout and retries](#timeout-and-retries).

## Configuration

Settings are in the `Rubidium` section of two files, read in this order:

1. `appsettings.json` next to `Rubidium.exe`: the shipped defaults, replaced by each new release.
2. `..\config\appsettings.json`, the **server settings file**: one folder up from `Rubidium.exe`, then `config`.
   With the install folder used below that is `C:\Services\config\appsettings.json`. It is not part of the
   published package, so a new release never overwrites it. Put each server's `Seed` and `Schedules` here, and
   any other setting you want to differ from the shipped one. It is optional; the log says at startup whether
   it was found.

A setting in the server file overrides the same setting in `appsettings.json`; settings it leaves out keep their
shipped value. Environment variables (`Rubidium__Seed`) and command-line arguments (`--Rubidium:Seed=...`)
override both. Unknown or misspelled settings under `Rubidium` stop the service at startup (exit code 13) rather
than being silently ignored. Changes take effect when the service is restarted. The repository has a template in
`config\appsettings.json`, which `dotnet run` also picks up during development.

Lists such as `Schedules` merge by position, not by name: the first schedule in the server file overrides the
first one in `appsettings.json` setting by setting. So keep `Schedules` in one file only; the shipped
`appsettings.json` has none.

All settings, as they could appear in either file:

```json
{
  "Rubidium": {
    "Seed": "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP",
    "Logging": {
      "Directory": "C:\\Services\\Rubidium\\logs",
      "MinimumLevel": "Information",
      "RollingInterval": "Day",
      "RetainedFileCount": 31,
      "FileSizeLimitMB": 50
    },
    "DefaultTimeZone": "Local",
    "DefaultTimeoutSeconds": 30,
    "Schedules": [
      { "Name": "nightly-sync", "Cron": "0 2 * * *", "Url": "https://app.local/jobs/sync",
        "TimeoutSeconds": 120 },
      { "Name": "heartbeat", "Cron": "*/30 * * * * *", "Url": "http://localhost:5000/ping",
        "TimeZone": "UTC", "TimeoutSeconds": 15 },
      { "Name": "old-report", "Enabled": false }
    ]
  }
}
```

### Schedules

| Setting | Required | Meaning |
|---|---|---|
| `Name` | yes | Unique name (case-insensitive). Shown in every log line as `[name]`. |
| `Cron` | yes | When to run; see below. |
| `Url` | yes | Absolute `http://` or `https://` URL, called with `GET`. Only the status code is used; the body is ignored. |
| `TimeZone` | no | Time zone the cron expression is read in. Default: `DefaultTimeZone`. |
| `TimeoutSeconds` | no | How long to wait for the response headers, 11 to 3600. Default: `DefaultTimeoutSeconds`. |
| `Enabled` | no | `false` keeps the schedule in the file without running it. A disabled schedule only needs a `Name`. Default: `true`. |

| Setting | Default | Meaning |
|---|---|---|
| `DefaultTimeZone` | `Local` | `Local` (the server's time zone), `UTC`, or a Windows or IANA id such as `W. Europe Standard Time` or `Europe/Tallinn`. |
| `DefaultTimeoutSeconds` | `30` | Timeout for schedules that don't set their own, 11 to 3600 seconds. |

The service also starts with no schedules, or with all of them disabled: it then calls nothing and logs a
warning. The shipped `appsettings.json` has no schedules, so a fresh install runs idle until you add some to
the server settings file.

### Timeout and retries

A call fails if the response headers haven't arrived within the schedule's timeout: `TimeoutSeconds`, or
`DefaultTimeoutSeconds` (**30 seconds** unless set) when the schedule has none. It must be from 11 to 3600
seconds, longer than the connect limit: connecting to the server (DNS lookup, TCP and TLS) must succeed within
the first **10 seconds**, or the call fails with `Could not connect within 10 s`. That way a slow connect is
always reported as a connection error, which is retried, and never as a timeout, which isn't. Keep the timeout
well below the schedule's interval too: a call that runs past the next occurrence makes that run be skipped.

> **Upgrading from an older version?** Earlier versions accepted any timeout of 1 second or more. A
> `DefaultTimeoutSeconds` or `TimeoutSeconds` of 10 or less now stops the service from starting (exit code 13,
> with the setting and its value in the error). Raise such values to at least 11 in the settings files before
> installing the new release.

The `Started:` line logged for each schedule shows the timeout it uses.

A failed call (non-`2xx` status, including `3xx` redirects, a connection error, or any other error while calling) is retried **every minute**, counted from
when the failed attempt ended, until one succeeds. A retry is only made if it can finish, even by timing out,
with 5 seconds to spare before the schedule's next run. With the default 30-second timeout, the failed attempt
must end at least 1 minute 35 seconds before the next run, and the retry then starts at least 35 seconds before
it; a longer timeout needs that much more room. Otherwise the next run takes over and starts its own retries if
it fails too. So with the default timeout a schedule that runs every minute or more often is never retried, a
2-minute schedule gets at most one retry, and a nightly one is retried all night until the call goes through.

A call that **timed out is not retried**: Rubidium only stopped waiting, and the target may still be doing the
work, so calling again could start it twice. The next scheduled run calls it again. Action URLs should therefore
reply within the timeout; for longer work, raise the schedule's `TimeoutSeconds`, or start the work and reply at
once (e.g. `202 Accepted`).

**Action URLs must be safe to call again.** Other failures can also come after the server received the request,
and those are retried: a `502` or `504` from a reverse proxy whose own time limit ran out while the job kept
running, or a connection dropped while the reply was on its way (an app pool recycle, for example). The job then
runs again a minute later, possibly while the first run is still going. Make the job skip or join work that is
already in progress, or keep any proxy's time limit above the schedule's timeout so Rubidium's timeout comes first.

Each failure is logged as an error with the time of the retry or of the next run; a retry that succeeds is logged
with its attempt number:

```
[nightly-sync] GET https://app.local/jobs/sync failed after 12 ms: HTTP 503 Service Unavailable; retrying at 2026-12-09 02:01:00 +01:00
[nightly-sync] GET https://app.local/jobs/sync -> 200 in 412 ms on attempt 2; next run 2026-12-10 02:00:00 +01:00
[nightly-sync] GET https://app.local/jobs/sync failed after 30004 ms: Timed out after 30 s; not retried, as it may still be running; next run 2026-12-10 02:00:00 +01:00
```

Each attempt carries a new TOTP code. Stopping the service ends any wait for a retry.

### Authorization (TOTP)

Every call carries a time-based one-time password (RFC 6238) in the `Authorization` header:

```
Authorization: TOTP 12345678
```

| Setting | Required | Meaning |
|---|---|---|
| `Seed` | yes | Shared secret: exactly 32 base32 characters (`A`–`Z`, `2`–`7`, no `=`), which is 20 bytes. All schedules use it. Never written to the log. |

The code is 8 digits, made with HMAC-SHA1 from the seed and the Unix time in **1-second steps**, just before
the request is sent. The server that checks it must use the same seed, digit count and step. Because a code
changes every second, the server should also accept a few steps either side of its own time, to allow for clock
drift and the time the request takes; keep both machines synchronised with NTP.

The shipped `appsettings.json` contains a sample seed. Set a new random seed for each installation in the
server settings file and give the same value to the server. A missing or malformed seed stops the service at startup. To make one in
PowerShell:

```powershell
$a = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'; $b = [byte[]]::new(32); [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); -join ($b | ForEach-Object { $a[$_ % 32] })
```

The seed is a secret: anyone who has it can make valid codes. Limit read access to the server settings file (the
service account and administrators; see Deploy), and prefer `https://` URLs so codes can't be read off the network.
Rubidium does not follow HTTP redirects (`3xx` responses fail like any other non-`2xx` status), so a redirect never
silently drops the `Authorization` header or reports a login page as `200 OK`; point `Url` directly at the final endpoint.

### Cron expressions

Five fields give minute precision; six fields add seconds at the front.

```
┌─────────── second (0-59)        only in the 6-field form
│ ┌───────── minute (0-59)
│ │ ┌─────── hour (0-23)
│ │ │ ┌───── day of month (1-31)
│ │ │ │ ┌─── month (1-12 or JAN-DEC)
│ │ │ │ │ ┌─ day of week (0-6 or SUN-SAT)
* * * * * *
```

| Expression | Runs |
|---|---|
| `0 2 * * *` | Every day at 02:00 |
| `*/15 * * * *` | Every 15 minutes |
| `0 8-18 * * MON-FRI` | On the hour, 08:00–18:00, weekdays |
| `0 0 1 * *` | Midnight on the 1st of each month |
| `*/30 * * * * *` | Every 30 seconds |
| `@daily`, `@hourly`, `@weekly`, `@monthly`, `@yearly` | Shortcuts |

Also supported: `L` (last day of month), `W` (nearest weekday), `#` (e.g. `MON#2`, second Monday).
Daylight saving time is handled: a time skipped when clocks go forward runs right after the change, and a
fixed time (such as `30 2 * * *`) that happens twice when clocks go back runs once. Interval expressions
such as `*/15 * * * *` keep their interval through the repeated hour.

### Logging

Rubidium writes to rolling text files, not the Event Log.

| Setting | Default | Meaning |
|---|---|---|
| `Directory` | `logs` | Log folder. The shipped `appsettings.json` sets `C:\Services\Rubidium\logs`; change it if you install elsewhere. In JSON, double each backslash. A relative path is taken from the folder of `Rubidium.exe`. Environment variables are expanded, e.g. `%ProgramData%\Rubidium\logs`. Created if missing. |
| `MinimumLevel` | `Information` | `Verbose`, `Debug`, `Information`, `Warning`, `Error` or `Fatal`. Framework messages (.NET hosting, HTTP client) are kept at `Warning` and above even at lower levels. |
| `RollingInterval` | `Day` | When to start a new file: `Year`, `Month`, `Day`, `Hour` or `Minute`. `Infinite` keeps one file, `rubidium.log`, split only by the size limit. |
| `RetainedFileCount` | `31` | Number of files kept; older ones are deleted. |
| `FileSizeLimitMB` | `50` | A new file is started early when the current one reaches this size. |

Files are named `rubidium-20261208.log` (with `_001`, `_002`, … when the size limit splits a day).
URLs in log lines have secrets removed: the `user:password@` part is dropped and every query value is shown
as `***` (e.g. `https://app.local/run?apiKey=***`). The real URL is still the one called. Example lines:

```
2026-12-08 02:00:00.214 +01:00 [INF] [nightly-sync] GET https://app.local/jobs/sync -> 200 in 212 ms; next run 2026-12-09 02:00:00 +01:00
2026-12-08 02:00:30.006 +01:00 [ERR] [heartbeat] GET http://localhost:5000/ping failed after 30004 ms: Timed out after 30 s; not retried, as it may still be running; next run 2026-12-08 01:01:00 +00:00
2026-12-08 02:00:30.007 +01:00 [WRN] [heartbeat] The run took 30004 ms, so 1 scheduled run(s) were skipped.
```

If the settings are invalid or the log folder can't be written, the service doesn't start. Configuration
errors are written to the log file, all of them at once. Errors in the `Logging` section itself (a value that
can't be read, such as `"MinimumLevel": "Info"`) and an unwritable log folder happen before there is a log
file; see Troubleshooting.

## Build and test

Needs the .NET 10 SDK or later.

```powershell
dotnet build Rubidium\Rubidium.slnx
dotnet test --solution Rubidium\Rubidium.slnx
```

To run it in a console (Development environment: `Debug` level, log lines also on the console), from the
`Rubidium` folder:

```powershell
dotnet run
```

## Deploy

1. Publish a self-contained single-file build (the server needs no .NET runtime):

   ```powershell
   dotnet publish Rubidium\Rubidium.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o C:\Services\Rubidium
   ```

   The folder then holds `Rubidium.exe` and `appsettings.json`.

2. Create the server settings file `C:\Services\config\appsettings.json` (copy the repository's
   `config\appsettings.json` as a start), set the `Seed` and add your schedules. Then let only administrators,
   SYSTEM and the service account read it, since it holds the seed (run this after step 3 has created the
   service account):

   ```powershell
   icacls.exe C:\Services\config\appsettings.json /inheritance:r /grant "Administrators:F" "SYSTEM:F" "NT SERVICE\Rubidium:R"
   ```

3. In an elevated PowerShell, create the service, run it as the virtual account `NT SERVICE\Rubidium`, and set
   it to restart 1 minute after a crash (twice; the count resets after a day). A stop because of a startup error
   is not a crash and is not restarted (see Troubleshooting):

   ```powershell
   New-Service -Name Rubidium -BinaryPathName '"C:\Services\Rubidium\Rubidium.exe"' -DisplayName 'Rubidium task scheduler' -Description 'Calls configured URLs with HTTP GET on cron schedules.' -StartupType Automatic
   sc.exe config Rubidium obj= "NT SERVICE\Rubidium"
   sc.exe failure Rubidium reset= 86400 actions= restart/60000/restart/60000//0
   ```

   Use `sc.exe`, not `sc`: in PowerShell `sc` is an alias for `Set-Content`. The virtual account needs no
   password and has only the rights it is given; skip the `sc.exe config` line to run as LocalSystem with full
   local rights instead. If the service calls URLs that need Windows authentication, note that a virtual
   account authenticates on the network as the computer account.

4. Create the log folder and give the service account write access to it. Use the folder from
   `Rubidium:Logging:Directory` (shipped as `C:\Services\Rubidium\logs`). Running as LocalSystem, this step isn't
   needed.

   ```powershell
   New-Item -ItemType Directory -Force C:\Services\Rubidium\logs
   icacls.exe C:\Services\Rubidium\logs /grant "NT SERVICE\Rubidium:(OI)(CI)M"
   ```

5. Start the service and check the newest log file:

   ```powershell
   Start-Service Rubidium
   ```

To update, stop the service, publish again (both `Rubidium.exe` and `appsettings.json` may be replaced; your
settings are in `C:\Services\config`) and start it again.
To remove the service (program files and logs are kept), in an elevated PowerShell:

```powershell
Stop-Service Rubidium
sc.exe delete Rubidium
```

### Troubleshooting

- **The service stops right after starting.** Rubidium never crashes on a startup error: it logs the error,
  reports the service as stopped with an error code, and exits. Because that is a normal stop, the restart
  actions from step 3 don't run, so a bad configuration doesn't cause a restart loop. Fix the cause and start the
  service again. The System event log has a Service Control Manager event 7023 with the code:

  | Code | Message in event 7023 | Meaning |
  |---|---|---|
  | 13 | The data is invalid. | `appsettings.json` or the server settings file is malformed, or a setting is invalid, unknown, or of the wrong type, including the `Rubidium:Logging` settings. |
  | 1064 | An exception occurred in the service... | Any other error, such as a log folder that can't be written. |

  Read the newest log file; configuration errors are listed there. If there is no new log file,
  `appsettings.json` couldn't be read, the `Rubidium:Logging` settings are invalid or the log folder can't be
  written. As a service, that error goes to the Windows Application event log (source `.NET Runtime`, event 1000);
  run from a console, `Rubidium.exe` prints it there instead and doesn't write to the event log. The process exit
  code is the same as above. Note that a console runs as you, not as the service account, so it won't
  show a permission problem that only the service account has.
- **The service stopped by itself while running.** A failed call never stops the service, but an unexpected
  internal error in a schedule does: the log has an `[FTL]` line with the schedule name and the error,
  and the service stops gracefully with event 7023 and code 1064 (again without the restart actions). Start it
  again once the cause is understood.
- **A schedule never runs.** Check that it is enabled and that the `Started:` line in the log shows the next run
  time you expect, in the time zone you expect.
