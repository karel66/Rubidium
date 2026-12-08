# Rubidium

A Windows service that calls URLs on a schedule. Each schedule pairs a crontab expression with an action URL;
at every occurrence Rubidium sends an HTTP `GET` to the URL and logs the result to a file.

- Each schedule runs on its own thread, so a slow or failing URL never delays the others.
- Runs of the same schedule never overlap. If a run lasts past later occurrences, those are skipped (with a
  warning in the log), not caught up afterwards. Occurrences missed while the service was stopped are not run.
- A `2xx` response is success. Any other status, a timeout or a connection error is logged as an error; the
  schedule carries on with its next occurrence. There are no retries.

## Configuration

All settings are in `appsettings.json` next to `Rubidium.exe`, in the `Rubidium` section.
Changes take effect when the service is restarted.

```json
{
  "Rubidium": {
    "Logging": {
      "Directory": "logs",
      "MinimumLevel": "Information",
      "RollingInterval": "Day",
      "RetainedFileCount": 31,
      "FileSizeLimitMB": 50
    },
    "DefaultTimeZone": "Local",
    "DefaultTimeoutSeconds": 100,
    "Schedules": [
      { "Name": "nightly-sync", "Cron": "0 2 * * *", "Url": "https://app.local/jobs/sync" },
      { "Name": "heartbeat", "Cron": "*/30 * * * * *", "Url": "http://localhost:5000/ping",
        "TimeZone": "UTC", "TimeoutSeconds": 10 },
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
| `TimeoutSeconds` | no | How long to wait for the response headers. Default: `DefaultTimeoutSeconds`. |
| `Enabled` | no | `false` keeps the schedule in the file without running it. A disabled schedule only needs a `Name`. Default: `true`. |

| Setting | Default | Meaning |
|---|---|---|
| `DefaultTimeZone` | `Local` | `Local` (the server's time zone), `UTC`, or a Windows or IANA id such as `W. Europe Standard Time` or `Europe/Tallinn`. |
| `DefaultTimeoutSeconds` | `100` | Timeout for schedules that don't set their own. |

At least one schedule must be enabled. The shipped `appsettings.json` has only a disabled example, so a fresh
install refuses to start until you configure a schedule.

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
| `Directory` | `logs` | Log folder. A relative path is taken from the folder of `Rubidium.exe`. Environment variables are expanded, e.g. `%ProgramData%\Rubidium\logs`. Created if missing. |
| `MinimumLevel` | `Information` | `Verbose`, `Debug`, `Information`, `Warning`, `Error` or `Fatal`. |
| `RollingInterval` | `Day` | When to start a new file: `Infinite`, `Year`, `Month`, `Day`, `Hour` or `Minute`. |
| `RetainedFileCount` | `31` | Number of files kept; older ones are deleted. |
| `FileSizeLimitMB` | `50` | A new file is started early when the current one reaches this size. |

Files are named `rubidium-20261208.log` (with `_001`, `_002`, … when the size limit splits a day). Example lines:

```
2026-12-08 02:00:00.214 +01:00 [INF] [nightly-sync] GET https://app.local/jobs/sync -> 200 in 212 ms; next run 2026-12-09 02:00:00 +01:00
2026-12-08 02:00:10.006 +01:00 [ERR] [heartbeat] GET http://localhost:5000/ping failed after 10003 ms: Timed out after 10 s; next run 2026-12-08 01:00:30 +00:00
2026-12-08 02:05:41.000 +01:00 [WRN] [nightly-sync] The run took 341000 ms, so 1 scheduled run(s) were skipped.
```

If the settings are invalid or the log folder can't be written, the service doesn't start. Configuration
errors are written to the log file, all of them at once.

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

   The folder then holds `Rubidium.exe`, `appsettings.json` and the two install scripts.

2. Edit `C:\Services\Rubidium\appsettings.json` and enable at least one schedule.

3. In an elevated PowerShell, install and start the service:

   ```powershell
   C:\Services\Rubidium\Install-Rubidium.ps1 -Start
   ```

   This creates the `Rubidium` service (automatic start, restarted 1 minute after a crash), runs it as the
   virtual account `NT SERVICE\Rubidium`, and gives that account write access to the log folder.
   Pass `-Account LocalSystem` to run with full local rights instead. If the service calls URLs that need
   Windows authentication, note that a virtual account authenticates on the network as the computer account.

To update, stop the service, replace `Rubidium.exe` (keep your `appsettings.json`) and start it again.
To remove it, run `Uninstall-Rubidium.ps1` from an elevated PowerShell; program files and logs are kept.

### Troubleshooting

- **The service stops right after starting.** Read the newest log file; configuration errors are listed there.
  If there is no log file, the log folder can't be written: run `Rubidium.exe` from a console to see the error.
- **A schedule never runs.** Check that it is enabled and that the `Started:` line in the log shows the next run
  time you expect, in the time zone you expect.
