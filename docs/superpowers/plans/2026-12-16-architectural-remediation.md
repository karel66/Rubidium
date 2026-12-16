# Rubidium Architectural Remediation Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Resolve Rubidium's bootstrap, domain-validation, async-concurrency, fault-boundary, HTTP-redirect, and test-coupling architectural issues.

**Architecture:** Rubidium remains a single-executable `.NET 10` Windows service organized into six acyclic module namespaces (`Authentication`, `Hosting`, `Logging`, `Http`, `Scheduling`, `Options`) wired in `Program`/`Startup`. Domain modules own their own invariants and narrow interfaces (`IActionInvoker`, `IServiceFailure`), configuration binds strictly (`ErrorOnUnknownConfiguration = true`) and parses once per startup, Serilog lifetime is owned by the `IHost` container, and schedules execute as isolated `async Task` loops awaited cleanly on shutdown.

**Tech Stack:** .NET 10 (`net10.0-windows`) Worker, `Microsoft.Extensions.Hosting`, `Cronos`, `Serilog`, `xunit.v3` on Microsoft Testing Platform, `NetArchTest.eNhancedEdition`.

**Spec:** Self-contained plan derived from the 2026-12-16 architectural review and pre-production contract decision ("tighten runtime contracts too").

## Global Constraints

- **One production assembly (`Rubidium.csproj`)** and **no new NuGet packages**.
- **Exit codes:** `0` (`Success`), `13` (`ExitCodes.InvalidConfiguration` for malformed JSON, invalid or unknown settings, type-conversion failures, and semantic validation failures), and `1064` (`ExitCodes.Error` for unwritable log directories and unexpected runtime/internal exceptions).
- **Strict configuration binding:** Unknown/misspelled keys anywhere under `Rubidium` fail startup with exit code `13`.
- **No silent HTTP redirects:** `SocketsHttpHandler.AllowAutoRedirect` is `false`; `3xx` responses return `InvocationResult(IsSuccess: false)` so `Authorization: TOTP` is never silently stripped.
- **Clear fault boundary:** Expected HTTP/network/timeout/transport-cancellation failures return `InvocationResult`; unexpected internal exceptions in a schedule loop escape to `RunGuardedAsync`, log `Critical`, and stop the service with exit code `1064`.
- **Single logging abstraction outside `Logging`/`Startup`:** All other namespaces use `Microsoft.Extensions.Logging.ILogger`; `IHost` owns and disposes the Serilog logger (`dispose: true`).
- **Zero warnings, all tests green after every task:**
  - Build: `$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'; dotnet build c:\Users\karel\source\repos\PROVEN\Rubidium\Rubidium\Rubidium.slnx --disable-build-servers --no-restore -m:1`
  - Test: `c:\Users\karel\source\repos\PROVEN\Rubidium\Rubidium.Tests\bin\Debug\net10.0-windows\Rubidium.Tests.exe` (or `dotnet test --solution ...` where MSBuild server IPC is available).

## Review Focus

1. **Misspelled or non-numeric settings in `Rubidium` or `Schedules` (`"TimoutSeconds": 60`, `"DefaultTimeoutSeconds": "thirty"`):** Must fail startup with exit code `13`, never silently use defaults or exit with `1064`. Pinned in Task 2 (`OptionsTests`, `EndToEndTests`).
2. **Invalid `DefaultTimeZone` when schedules omit `TimeZone`:** Must be reported once (`Rubidium:DefaultTimeZone '...' is not a known time zone.`), not repeated per schedule. Pinned in Task 3 (`OptionsTests`).
3. **HTTP `301`/`302` redirect from an action URL:** Must not follow the redirect or hit the target without `Authorization: TOTP`; must return `HTTP 302 Found` failure. Pinned in Task 4 (`EndToEndTests`).
4. **Non-HTTP exceptions vs. transport `OperationCanceledException` inside `ActionInvoker`:** Non-HTTP exceptions (`InvalidOperationException`) must propagate and stop the service (`1064`), while transport `OperationCanceledException`s (neither `stopping` nor `timeoutSource`) return a failed `InvocationResult`. Pinned in Task 4 (`ActionInvokerTests`) and Task 5 (`ScheduleRunnerTests`, `SchedulerServiceTests`).
5. **Shutdown timeout expiry with multiple schedules stuck in flight:** `SchedulerService.StopAsync` must return as soon as `cancellationToken` cancels (no extra `100ms` per stuck runner) and log a warning for each still-running schedule. Pinned in Task 5 (`SchedulerServiceTests`).

---

### Task 1: Replace `HttpListener` in `TestWebServer` and scope it to HTTP E2E tests

**Files:**
- Modify: `Rubidium.Tests/Support/TestWebServer.cs`
- Modify: `Rubidium.Tests/EndToEndTests.cs`

**Interfaces:**
- Produces: `TestWebServer` backed directly by `TcpListener(IPAddress.Loopback, 0)` (no `http.sys` handle, no `FreePort()` TOCTOU race), supporting `/status/NNN`, `/redirect/target` (`302` with `Location: /target`), and `200 OK` default responses. `EndToEndTests` instantiates `TestWebServer` only in tests that send HTTP requests.

- [ ] **Step 1: Update `EndToEndTests` to create `TestWebServer` locally and add a `TestWebServer` redirect/status check**

Remove the class-level `_server` field from `EndToEndTests` (`Dispose` only deletes `_root`). Create `using var server = new TestWebServer();` inside `Calls_each_url_on_schedule_and_logs_the_results` only, and drop `Assert.Empty(_server.Requests)` from `Invalid_configuration_stops_startup_and_lists_every_error` (startup already threw `OptionsValidationException`).

- [ ] **Step 2: Replace `HttpListener` in `Rubidium.Tests/Support/TestWebServer.cs` with `TcpListener`**

Bind `new TcpListener(IPAddress.Loopback, 0)` once in the constructor, read `((IPEndPoint)_listener.LocalEndpoint).Port` for `BaseUrl` (`http://127.0.0.1:{port}/`), and accept TCP clients in `ServeAsync`:
- Parse the HTTP request line (`Method`, `Path`) and headers (`User-Agent`, `Authorization`) up to `\r\n\r\n`.
- Record `(method, path, userAgent, authorization)` into `Requests`.
- Write minimal HTTP/1.1 responses (`Connection: close`, `Content-Length: 0`):
  - `/status/{code}` -> `{code} {Reason}`
  - `/redirect/{target}` -> `302 Found` with `Location: /{target}`
  - anything else -> `200 OK`

- [ ] **Step 3: Build and run the full test suite to verify all 132 tests pass**

Run:
```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
dotnet build c:\Users\karel\source\repos\PROVEN\Rubidium\Rubidium\Rubidium.slnx --disable-build-servers --no-restore -m:1
& c:\Users\karel\source\repos\PROVEN\Rubidium\Rubidium.Tests\bin\Debug\net10.0-windows\Rubidium.Tests.exe
```
Expected: Build `0 Warning(s), 0 Error(s)`; `Failed: 0` across all 132 tests (including `EndToEndTests`).

- [ ] **Step 4: Commit**

```powershell
git -C c:\Users\karel\source\repos\PROVEN\Rubidium add Rubidium.Tests/Support/TestWebServer.cs Rubidium.Tests/EndToEndTests.cs
git -C c:\Users\karel\source\repos\PROVEN\Rubidium commit -m "Replace HttpListener in TestWebServer with loopback TcpListener"
```

---

### Task 2: Unify strict configuration binding, host-owned Serilog disposal, and `ILogger` usage

**Files:**
- Create: `Rubidium/Options/OptionsBinding.cs`
- Modify: `Rubidium/Program.cs`
- Modify: `Rubidium/Startup.cs`
- Modify: `Rubidium/Hosting/ServerSettings.cs`
- Test: `Rubidium.Tests/OptionsTests.cs`
- Test: `Rubidium.Tests/EndToEndTests.cs`
- Test: `Rubidium.Tests/FileLoggingTests.cs`

**Interfaces:**
- Produces:
  - `public static class OptionsBinding` in `Rubidium.Options`: `public static void Bind(IConfiguration configuration, object instance)` — calls `configuration.Bind(instance, o => o.ErrorOnUnknownConfiguration = true)` and wraps `InvalidOperationException` in `InvalidConfigurationException`.
  - `Program.CreateHostBuilder(string[] args, string? baseDirectory = null)` (no `startupCreated` parameter).
  - `Startup` without `public Logger? Logger`; `ConfigureLogging` returns `void` and registers `services.AddSerilog(logger, dispose: true)`.
  - `ServerSettings.LogWhereFrom(IHost host, ILogger logger)` using `Microsoft.Extensions.Logging.ILogger` (no `Serilog` reference in `Rubidium.Hosting` or `Program`).

- [ ] **Step 1: Write failing tests in `OptionsTests` and `EndToEndTests`**

In `OptionsTests.cs`:
```csharp
[Fact]
public void Unknown_setting_throws_invalid_configuration()
{
    var config = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Rubidium:Seed"] = TestSeed.Value,
            ["Rubidium:Schedules:0:Name"] = "ping",
            ["Rubidium:Schedules:0:Cron"] = "* * * * *",
            ["Rubidium:Schedules:0:Url"] = "http://localhost/ping",
            ["Rubidium:Schedules:0:TimoutSeconds"] = "60",
        })
        .Build();

    var ex = Assert.Throws<Rubidium.Hosting.InvalidConfigurationException>(() =>
        OptionsBinding.Bind(config.GetSection(RubidiumOptions.SectionName), new RubidiumOptions()));
    Assert.Contains("TimoutSeconds", ex.Message);
}
```

In `EndToEndTests.cs`, update `BuildHost` to return `IHost` directly (removing `startupCreated` and manual `Logger` disposal) and add:
```csharp
[Theory]
[InlineData("Rubidium:DefaultTimeoutSeconds", "thirty")]
[InlineData("Rubidium:TypoSetting", "123")]
public async Task Unconvertible_or_unknown_settings_fail_startup_with_invalid_configuration_exit_code(string key, string value)
{
    using var host = BuildHost(new() { [key] = value });

    var ex = await Assert.ThrowsAsync<InvalidConfigurationException>(() =>
        host.StartAsync(TestContext.Current.CancellationToken));
    Assert.Equal(ExitCodes.InvalidConfiguration, ExitCodes.For(ex));
}
```

- [ ] **Step 2: Build to verify compilation fails on missing `OptionsBinding` and new signatures**

Run: `$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'; dotnet build c:\Users\karel\source\repos\PROVEN\Rubidium\Rubidium\Rubidium.slnx --disable-build-servers --no-restore -m:1`
Expected: FAIL (`OptionsBinding` does not exist, `CreateHostBuilder` / `LogWhereFrom` signature mismatch).

- [ ] **Step 3: Implement `OptionsBinding`, update `Startup`, `Program`, and `ServerSettings`**

1. Create `Rubidium/Options/OptionsBinding.cs` (`Rubidium.Options` already allows `Hosting`? Check `ArchitectureTests`! In `ArchitectureTests`, `Options` allowed `["Scheduling", "Http", "Authentication", "Logging"]` — add `"Hosting"` to `Options`'s allowed list in `ArchitectureTests.cs` since `Options` throws `Hosting.InvalidConfigurationException`).
   ```csharp
   public static class OptionsBinding
   {
       public static void Bind(IConfiguration configuration, object instance)
       {
           try
           {
               configuration.Bind(instance, binder => binder.ErrorOnUnknownConfiguration = true);
           }
           catch (InvalidOperationException ex)
           {
               throw new InvalidConfigurationException(
                   $"{ex.Message} {ex.InnerException?.Message}".TrimEnd(), ex);
           }
       }
   }
   ```
2. In `Startup.ConfigureLogging`: bind `var options = new FileLoggingOptions();` with `ErrorOnUnknownConfiguration = true` (keeping the `"The Rubidium:Logging settings are invalid, so no log file could be started: ..."` prefix), pass `dispose: true` to `services.AddSerilog(logger, dispose: true)`, remove `public Logger? Logger`, and return `void`.
3. In `Startup.ConfigureRubidium`: replace `.Bind(Configuration.GetSection(RubidiumOptions.SectionName))` with `.Configure(options => OptionsBinding.Bind(Configuration.GetSection(RubidiumOptions.SectionName), options))`.
4. In `ServerSettings.LogWhereFrom(IHost host, ILogger logger)`: switch parameter type from `Serilog.ILogger` to `Microsoft.Extensions.Logging.ILogger` and call `logger.LogInformation(...)`.
5. In `Program.cs`:
   - Remove `startupCreated` from `CreateHostBuilder(string[] args, string? baseDirectory = null)`.
   - After `Build()`, obtain `var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(ServiceName);`.
   - Subscribe a named local handler `OnUnhandledException` to `AppDomain.CurrentDomain.UnhandledException` (logging `LogCritical` and disposing `host`) and unsubscribe it in `finally` before `using (host)` disposes the host and flushes Serilog.
   - Catch `InvalidConfigurationException` in `host.Start()` alongside `OptionsValidationException`, logging `logger.LogCritical("Rubidium did not start because the configuration is invalid: {Message}", ex.Message)` and returning `ServiceExit.StopHost(host, ExitCodes.InvalidConfiguration)`.
   - Switch `Fatal(...)` calls in `Program.Main` to `logger.LogCritical(...)`.

- [ ] **Step 4: Build and run all tests**

Run build + `Rubidium.Tests.exe`. Also verify `Rubidium.exe` exit code `13` on `"DefaultTimeoutSeconds": "thirty"` via CLI smoke check.
Expected: PASS, 0 warnings, 0 failures.

- [ ] **Step 5: Commit**

```powershell
git -C c:\Users\karel\source\repos\PROVEN\Rubidium add Rubidium/ Rubidium.Tests/
git -C c:\Users\karel\source\repos\PROVEN\Rubidium commit -m "Unify strict config binding, host-owned Serilog disposal, and ILogger"
```

---

### Task 3: Move domain invariants into `Totp`, `ActionInvoker`, and `Schedule`, and parse once

**Files:**
- Modify: `Rubidium/Authentication/Totp.cs`
- Modify: `Rubidium/Http/ActionInvoker.cs`
- Modify: `Rubidium/Scheduling/Schedule.cs`
- Modify: `Rubidium/Options/RubidiumOptions.cs`
- Modify: `Rubidium/Options/ScheduleParser.cs`
- Modify: `Rubidium/Options/RubidiumOptionsValidator.cs`
- Create: `Rubidium/Options/RubidiumConfigParser.cs`
- Modify: `Rubidium/Startup.cs`
- Test: `Rubidium.Tests/TotpTests.cs`
- Test: `Rubidium.Tests/ScheduleTests.cs`
- Test: `Rubidium.Tests/ScheduleParserTests.cs`
- Test: `Rubidium.Tests/OptionsTests.cs`
- Test: `Rubidium.Tests/EndToEndTests.cs`
- Test: `Rubidium.Tests/Support/TestSupport.cs`

**Interfaces:**
- Produces:
  - `Totp.SeedLength = 32`, `Totp.KeyLength = 20`, constructor guard (`key.Length == KeyLength`), and `Totp.TryCreate(string? seed, TimeProvider timeProvider, [NotNullWhen(true)] out Totp? totp, [NotNullWhen(false)] out string? error)`.
  - `ActionInvoker.MinTimeoutSeconds = 11`, `ActionInvoker.MaxTimeoutSeconds = 3600`, `ActionInvoker.IsValidTimeout(int seconds)`, `ActionInvoker.TimeoutRule`.
  - `Schedule` constructor guards (`Name` non-whitespace, `Url` absolute `http`/`https`, `Timeout > TimeSpan.Zero`), plus `Schedule.TryParseTimeZone(string? id, [NotNullWhen(true)] out TimeZoneInfo? timeZone)` and `Schedule.TryParseCron(string? text, [NotNullWhen(true)] out CronExpression? cron, [NotNullWhen(false)] out string? error)`.
  - `RubidiumOptions` decoupled from `Rubidium.Http` (depends only on `Rubidium.Logging`).
  - `RubidiumConfigParser(TimeProvider timeProvider)` with `ParsedRubidiumConfig Parse(RubidiumOptions options)` memoized via `ConditionalWeakTable<RubidiumOptions, ParsedRubidiumConfig>`, plus `internal int ParseCount` for test verification.

- [ ] **Step 1: Write failing tests for domain invariants, non-cascading `DefaultTimeZone`, and single-pass parsing**

1. Read `Rubidium.Tests/TotpTests.cs`, then add tests for `Totp.TryCreate` (valid 32-char base32, empty, invalid) and `new Totp(new byte[10], ...)` throwing `ArgumentException`.
2. In `ScheduleTests.cs`: add tests proving `new Schedule("", ...)` / relative `Uri` / `TimeSpan.Zero` throw `ArgumentException`.
3. In `OptionsTests.cs`:
   - Update `The_minimum_timeout_is_longer_than_the_connect_timeout` to assert on `ActionInvoker.MinTimeoutSeconds`.
   - Add `Invalid_default_time_zone_is_reported_once_not_repeated_per_schedule`: with `DefaultTimeZone = "Nowhere"` and two schedules omitting `TimeZone`, `Errors(options)` equals `["Rubidium:DefaultTimeZone 'Nowhere' is not a known time zone."]`.
4. In `EndToEndTests.cs`: add `Configuration_is_parsed_only_once_across_validation_and_service_resolution` asserting `host.Services.GetRequiredService<RubidiumConfigParser>().ParseCount == 1` after `host.StartAsync()` and `host.StopAsync()`.

- [ ] **Step 2: Build to verify compilation fails**

Run build command. Expected: FAIL on missing `Totp.TryCreate`, `ActionInvoker.MinTimeoutSeconds`, `Schedule.TryParseCron`, and `RubidiumConfigParser`.

- [ ] **Step 3: Implement domain factories and `RubidiumConfigParser`**

1. Move `SeedLength` (`32`), `KeyLength` (`20`), constructor validation, and `TryCreate` onto `Totp`. Remove `Rubidium.Authentication.Base32` usages outside `Rubidium.Authentication` (except `TotpTests`/`ActionInvokerTests` if needed, or use `Totp.TryCreate` everywhere!).
2. Move `MinTimeoutSeconds`, `MaxTimeoutSeconds`, `IsValidTimeout`, and `TimeoutRule` onto `ActionInvoker`. Clean `RubidiumOptions` to a pure DTO.
3. Move `TryParseTimeZone` and `TryParseCron` onto `Schedule`, and guard `Name`, `Url`, and `Timeout` inside `Schedule`.
4. Update `ScheduleParser` to delegate to `Schedule.TryParseTimeZone`, `Schedule.TryParseCron`, and `ActionInvoker.IsValidTimeout`/`TimeoutRule`, skipping schedule-level `TimeZone` error emission when `options.TimeZone` was omitted and `defaults.DefaultTimeZone` is invalid, and returning `false` whenever `timeZone is null` or `!ActionInvoker.IsValidTimeout(effectiveTimeout)`.
5. Create `RubidiumConfigParser` (memoizing `(Totp? Totp, ScheduleSet Schedules, IReadOnlyList<string> Errors)` per `RubidiumOptions` instance), make `RubidiumOptionsValidator` delegate to `RubidiumConfigParser.Parse`, and wire `RubidiumConfigParser`, `ScheduleSet`, and `Totp` in `Startup.ConfigureRubidium`.

- [ ] **Step 4: Build and run all tests**

Run build + `Rubidium.Tests.exe`.
Expected: PASS, 0 warnings, 0 failures.

- [ ] **Step 5: Commit**

```powershell
git -C c:\Users\karel\source\repos\PROVEN\Rubidium add Rubidium/ Rubidium.Tests/
git -C c:\Users\karel\source\repos\PROVEN\Rubidium commit -m "Move invariants to domain types and parse configuration once"
```

---

### Task 4: Add `IActionInvoker` (async, no redirects) and `IServiceFailure` seams, and remove `.Internal` test dependencies

**Files:**
- Create: `Rubidium/Http/IActionInvoker.cs`
- Modify: `Rubidium/Http/ActionInvoker.cs`
- Create: `Rubidium/Hosting/IServiceFailure.cs`
- Modify: `Rubidium/Hosting/ServiceFailure.cs`
- Modify: `Rubidium/Hosting/ServiceExit.cs`
- Modify: `Rubidium/Program.cs`
- Modify: `Rubidium/Startup.cs`
- Modify: `Rubidium/Scheduling/ScheduleRunner.cs`
- Modify: `Rubidium/Scheduling/SchedulerService.cs`
- Modify: `Rubidium.Tests/ActionInvokerTests.cs`
- Modify: `Rubidium.Tests/EndToEndTests.cs`
- Modify: `Rubidium.Tests/FileLoggingTests.cs`
- Modify: `Rubidium.Tests/ServiceExitTests.cs`
- Modify: `Rubidium.Tests/Support/TestSupport.cs`

**Interfaces:**
- Produces:
  - `public interface IActionInvoker { Task<InvocationResult> InvokeAsync(Uri url, TimeSpan timeout, CancellationToken stopping); }` in `Rubidium.Http`.
  - `ActionInvoker : IActionInvoker` with `CreatePrimaryHandler()` setting `AllowAutoRedirect = false`, `SendAsync` async execution, transport `OperationCanceledException` returning `InvocationResult(IsSuccess: false)`, and non-HTTP exceptions propagating untouched.
  - `public interface IServiceFailure { int ExitCode { get; } void SetExitCode(int exitCode); void StopService(int exitCode); }` in `Rubidium.Hosting`, implemented by `ServiceFailure`.
  - Zero `Microsoft.Extensions.Hosting.Internal` references in `Rubidium.Tests`.

- [ ] **Step 1: Write failing tests in `ActionInvokerTests`, `EndToEndTests`, and `ServiceExitTests`**

1. Switch `ActionInvokerTests` calls to `await invoker.InvokeAsync(...)`, assert `handler.AllowAutoRedirect` is `false` in `The_client_handler_has_the_connect_timeout`, and add:
   - `Transport_cancellation_other_than_stopping_or_timeout_is_a_retriable_failure`: handler throws `new TaskCanceledException("Connection aborted.")`; `InvokeAsync` returns `IsSuccess == false`, `TimedOut == false`, `Error == "Connection aborted."`.
   - `Non_http_exception_propagates_to_the_caller`: handler throws `new InvalidOperationException("bug")`; `InvokeAsync` throws `InvalidOperationException`.
2. In `EndToEndTests`: add `Redirects_are_not_followed_and_fail_with_the_redirect_status`, starting `TestWebServer` with a schedule calling `server.Url("redirect/ok")`, asserting that `/ok` is never requested and the log contains `HTTP 302 Found`.
3. In `ServiceExitTests`: assert `SetExitCode(0)` does not overwrite or block a subsequent failure code.

- [ ] **Step 2: Build to verify compilation fails**

Run build command. Expected: FAIL on missing `IActionInvoker`, `InvokeAsync`, and `IServiceFailure`.

- [ ] **Step 3: Implement `IActionInvoker`, `IServiceFailure`, async `ActionInvoker`, and clean up test support**

1. Create `IActionInvoker` and update `ActionInvoker` (`AllowAutoRedirect = false` on `SocketsHttpHandler`, `await client.SendAsync(...)`, catch fallback `OperationCanceledException` as failed `InvocationResult`, remove synchronous `Send` usage). Register `IActionInvoker` in `Startup`.
2. Create `IServiceFailure`, implement on `ServiceFailure` (ignoring `exitCode == 0`), register `IServiceFailure` in `Startup`, and resolve `IServiceFailure` in `Program.Main`, `ServiceExit.StopHost`, and `SchedulerService`.
3. Update `ScheduleRunner` and `SchedulerService` to accept `IActionInvoker` (temporarily calling `invoker.InvokeAsync(...).GetAwaiter().GetResult()` inside `ScheduleRunner` until Task 5 makes `ScheduleRunner` async).
4. In `Rubidium.Tests/Support/TestSupport.cs` and `FileLoggingTests.cs`: remove `using Microsoft.Extensions.Hosting.Internal;`, replace `ApplicationLifetime`/`RecordingServiceLifetime` in `Harness` with a lightweight `RecordingServiceFailure : IServiceFailure`, update `StubHandler`/`RecordingHandler` to override `SendAsync` natively, and replace `HostingEnvironment` in `FileLoggingTests` with a minimal `StubHostEnvironment : IHostEnvironment`.

- [ ] **Step 4: Build and run all tests**

Run build + `Rubidium.Tests.exe`.
Expected: PASS, 0 warnings, 0 failures.

- [ ] **Step 5: Commit**

```powershell
git -C c:\Users\karel\source\repos\PROVEN\Rubidium add Rubidium/ Rubidium.Tests/
git -C c:\Users\karel\source\repos\PROVEN\Rubidium commit -m "Add IActionInvoker and IServiceFailure seams and disable HTTP redirects"
```

---

### Task 5: Migrate scheduler to async loops with fail-fast internal fault boundary, and lock down `ArchitectureTests` + `README.md`

**Files:**
- Modify: `Rubidium/Scheduling/Waiting.cs`
- Modify: `Rubidium/Scheduling/RetryPolicy.cs`
- Modify: `Rubidium/Scheduling/ScheduleRunner.cs`
- Modify: `Rubidium/Scheduling/SchedulerService.cs`
- Modify: `Rubidium/README.md`
- Modify: `Rubidium.Tests/RetryPolicyTests.cs`
- Modify: `Rubidium.Tests/ScheduleRunnerTests.cs`
- Modify: `Rubidium.Tests/SchedulerServiceTests.cs`
- Modify: `Rubidium.Tests/ArchitectureTests.cs`
- Modify: `Rubidium.Tests/Support/TestSupport.cs`

**Interfaces:**
- Produces:
  - `Waiting.UntilAsync(TimeProvider time, DateTimeOffset target, CancellationToken stopping)` using `Task.Delay(slice, time, stopping)` (no `ManualResetEventSlim`).
  - `RetryPolicy.RetryAt(InvocationResult result, DateTimeOffset now, DateTimeOffset? next, TimeSpan timeout)` (non-nullable `InvocationResult`).
  - `ScheduleRunner` backed by `Task Completion` (`IsRunning => _task is { IsCompleted: false }`), with `RunOccurrenceAsync` letting non-HTTP exceptions propagate to `RunGuardedAsync` -> `onFatal`.
  - `SchedulerService.StopAsync` awaiting `Task.WhenAll(_runners.Select(r => r.Completion)).WaitAsync(cancellationToken)` with zero polling delay and exact shutdown-timeout adherence.
  - Exhaustive `ArchitectureTests` covering all assembly types, `Serilog` containment, and `.Internal` namespace prohibition.

- [ ] **Step 1: Write failing tests in `RetryPolicyTests`, `ScheduleRunnerTests`, `SchedulerServiceTests`, and `ArchitectureTests`**

1. Read `Rubidium.Tests/RetryPolicyTests.cs` and remove `An_unexpected_error_is_retried` (as `RetryAt` now requires non-null `InvocationResult`).
2. In `ScheduleRunnerTests.cs`:
   - Replace `An_unexpected_error_is_retried_too` and `Unexpected_exceptions_do_not_end_the_thread` with `An_unexpected_exception_from_the_invoker_ends_the_runner_and_calls_onFatal`: when `IActionInvoker.InvokeAsync` throws `InvalidOperationException("boom")`, `await runner.Completion` finishes, `onFatal` receives `"boom"`, and `Critical` log contains `"Stopped because of an unexpected error; stopping the service."`.
   - Update `Calls_the_url_at_each_occurrence_on_its_own_thread` -> `Calls_the_url_at_each_occurrence` (removing `ThreadName` assertion and awaiting `runner.Completion` on `Dispose`).
3. In `SchedulerServiceTests.cs`:
   - Replace thread-name assertion in `Starts_a_thread_per_enabled_schedule_and_stops_them_all` -> `Runs_schedules_independently_so_a_slow_schedule_never_delays_another`: block schedule `"a"` in flight, advance clock for `"b"`, prove `"b"` completes its request while `"a"` is still blocked, then stop cleanly.
   - Update `An_unexpected_error_in_a_runner_thread_stops_the_service_with_an_error_code`: trigger the unexpected error directly from `IActionInvoker` throwing `InvalidOperationException("boom")`, proving `Failure.StopRequested` is true and `Failure.ExitCode == ExitCodes.Error`.
   - Add `StopAsync_returns_promptly_at_shutdown_timeout_and_warns_for_every_stuck_schedule`: two schedules ignore cancellation (`new TaskCompletionSource<InvocationResult>().Task`); cancel `StopAsync`'s `cancellationToken` after 50 ms; assert `StopAsync` completes in `< 500 ms` and logs warnings for both `[a]` and `[b]`.
4. In `ArchitectureTests.cs`, add:
   - `Every_type_lives_in_a_known_module_or_the_composition_root` (checks all non-compiler-generated types in `typeof(Program).Assembly`).
   - `Only_Logging_and_Startup_depend_on_Serilog`.
   - `Tests_do_not_depend_on_internal_hosting_types`.

- [ ] **Step 2: Build to verify compilation fails**

Run build command. Expected: FAIL on `runner.Completion`, `RetryPolicy.RetryAt` nullability, etc.

- [ ] **Step 3: Implement async `Waiting`, `ScheduleRunner`, `SchedulerService`, and update `README.md`**

1. Convert `Waiting.Until` to `Waiting.UntilAsync` using `await Task.Delay(remaining < MaxSlice ? remaining : MaxSlice, time, stopping).ConfigureAwait(false)`.
2. Tighten `RetryPolicy.RetryAt` parameter `InvocationResult result` to non-nullable.
3. Convert `ScheduleRunner` to async (`Task? _task`, `public Task Completion => _task ?? Task.CompletedTask;`, `public bool IsRunning => _task is { IsCompleted: false };`), awaiting `Waiting.UntilAsync` and `invoker.InvokeAsync`, removing the catch-all `catch (Exception)` inside `RunOccurrenceAsync` and simplifying `LogFailure` accordingly.
4. Update `SchedulerService.StopAsync` to `await Task.WhenAll(_runners.Select(r => r.Completion)).WaitAsync(cancellationToken)`, catching `OperationCanceledException when (cancellationToken.IsCancellationRequested)` to warn `[{Schedule}] Schedule did not stop before the shutdown timeout.` for each runner with `IsRunning == true`.
5. Update `Rubidium/README.md` for:
   - isolated async schedule execution (replacing OS thread wording where user-facing accuracy matters),
   - strict rejection of unknown/misspelled settings with exit code `13`,
   - `AllowAutoRedirect = false` (`3xx` responses are treated as failed calls rather than followed without `Authorization`),
   - unexpected internal errors stopping the service with code `1064`.

- [ ] **Step 4: Run full build, full test suite, and console smoke test**

Run:
```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
dotnet build c:\Users\karel\source\repos\PROVEN\Rubidium\Rubidium\Rubidium.slnx --disable-build-servers --no-restore -m:1
& c:\Users\karel\source\repos\PROVEN\Rubidium\Rubidium.Tests\bin\Debug\net10.0-windows\Rubidium.Tests.exe
```
Expected: Build `0 Warning(s), 0 Error(s)`; all tests pass (`Failed: 0, Skipped: 0`).

- [ ] **Step 5: Commit**

```powershell
git -C c:\Users\karel\source\repos\PROVEN\Rubidium add Rubidium/ Rubidium.Tests/ docs/superpowers/plans/2026-12-16-architectural-remediation.md
git -C c:\Users\karel\source\repos\PROVEN\Rubidium commit -m "Migrate scheduler to async loops with fail-fast fault boundary and lock architecture rules"
```
