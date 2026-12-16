# Rubidium Modular Refactor Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Break the dependency cycles between Rubidium's folders and cut the scheduler's complexity, without changing what the service does.

**Architecture:** Rubidium stays one project. Each folder becomes a module with its own namespace and one-way dependencies, enforced by an architecture test. Only `Program` and `Startup`, the composition root, know every module. Behaviour, settings, log text and exit codes stay as they are.

**Tech Stack:** .NET 10 (net10.0-windows) Worker, Microsoft.Extensions.Hosting, Cronos, Serilog, xunit.v3 on Microsoft Testing Platform, plus NetArchTest.eNhancedEdition (new, tests only).

**Spec:** None. This plan is its own spec, written from the user's request of 2026-12-16: "simplify code base by refactoring to loosely dependent modules, reduce complexity".

## Global Constraints

- **Behaviour is unchanged.**
  - Configuration keys, defaults and validation rules stay the same.
  - Exit codes stay 0, 13 and 1064.
  - The retry rule, the timeout rule and TOTP stay the same.
- **Rendered log text is unchanged, character for character.** Operators grep these lines.
- **Validation error messages are unchanged**, in text and in order.
- **One production project.** Do not split into assemblies: Rubidium ships as one exe service.
- **No new runtime packages.** The only new package is NetArchTest.eNhancedEdition (latest stable), in Rubidium.Tests only.
- **Every task ends green.**
  - The build has 0 warnings.
  - All tests pass (115 before Task 1).
  - Run tests with: `dotnet test --solution C:\Users\karel\source\repos\PROVEN\Rubidium\Rubidium\Rubidium.slnx`.
- **Move files with `git mv`** so history follows them.
- **Commit at the end of each task.** The user pushes from their own terminal.

## Target module graph

An arrow means "may depend on". Anything not listed is forbidden.

| Module (namespace) | Contents after the refactor | May depend on |
|---|---|---|
| `Rubidium.Authentication` | `Totp`, `Base32` | nothing |
| `Rubidium.Hosting` | `ExitCodes`, `ServiceExit`, `ServiceFailure`, `InvalidConfigurationException`, `ServerSettings` | nothing |
| `Rubidium.Logging` | `FileLogging`, `FileLoggingOptions` | Hosting |
| `Rubidium.Http` | `ActionInvoker`, `InvocationResult` | Authentication |
| `Rubidium.Scheduling` | `Schedule`, `ScheduleSet`, `ScheduleRunner`, `RetryPolicy`, `Waiting`, `SchedulerService` | Http, Hosting |
| `Rubidium.Options` | `RubidiumOptions`, `ScheduleOptions`, `RubidiumOptionsValidator`, `ScheduleParser` | Scheduling, Http, Authentication, Logging |
| `Rubidium` (root) | `Program`, `Startup` | everything |

No module may depend on `Rubidium.Program` or `Rubidium.Startup`.

## Review Focus

1. **Validation errors in their original order.** A configuration with several bad schedules must list the same errors in the same order after the validator and the parser are merged. The test for this is in Task 4.
2. **Failure log lines rendered identically.** All three failure log lines must render exactly as before once they share one logging call. The test for this is in Task 5.
3. **Each schedule's own timeout reaches the HTTP call.** This must still hold after `ActionInvoker` stops taking a `Schedule`. The test for this is in Task 3.
4. **The retry boundary stays inclusive.** A retry that leaves exactly `RetryMargin` before the next run is still made; one tick less is not. The test for this is in Task 5.
5. **A bad Seed or schedule still stops the service with exit code 13, not 1064,** now that `ScheduleSet` is resolved from options. Keep `Invalid_configuration_stops_the_service_with_an_error_code_instead_of_crashing` passing; Task 4 adds a host-level check.

---

### Task 1: Architecture test that pins the target graph

**Files:**
- Modify: `Rubidium.Tests/Rubidium.Tests.csproj` (add NetArchTest.eNhancedEdition)
- Create: `Rubidium.Tests/ArchitectureTests.cs`

**Interfaces:**
- Produces: the theory `Module_depends_only_on_its_allowed_modules(string module, string[] allowed)`. Later tasks remove one `Skip` each.

- [ ] **Step 1: Add the package.** Run `dotnet add C:\Users\karel\source\repos\PROVEN\Rubidium\Rubidium.Tests package NetArchTest.eNhancedEdition`.
- [ ] **Step 2: Write the tests in `ArchitectureTests.cs`.**
  - Module names: `Authentication`, `Hosting`, `Logging`, `Http`, `Scheduling`, `Options`.
  - `Module_depends_only_on_its_allowed_modules`:
    - Has one `[InlineData]` row per module, with the allowed modules from the table above.
    - Takes all types in `Rubidium.<module>`, and asserts with `.ShouldNot().HaveDependencyOnAny(...)` that they don't depend on any other `Rubidium.<X>` namespace.
    - The failure message lists `FailingTypes`.
    - These rows get `Skip`:
      - `Hosting` and `Logging`: `Skip = "Task 2"`
      - `Http`: `Skip = "Task 3"`
      - `Scheduling`: `Skip = "Task 4"`
  - `No_module_depends_on_the_composition_root`: no type in any of the six module namespaces depends on `Rubidium.Program` or `Rubidium.Startup`.
- [ ] **Step 3: Check that each skipped row really fails today.** Remove the skips one at a time and run `dotnet test --solution …\Rubidium.slnx --filter-class "*ArchitectureTests"`.
  - Expected: FAIL. Hosting fails on `InvalidConfigurationException`, Logging on `FileLoggingOptions`, Http on `Schedule`, and Scheduling on `RubidiumOptions`.
  - Restore the skips.
  - If a row passes without its skip, the tool isn't seeing that edge, so stop and investigate.
- [ ] **Step 4: Run all tests.** Expected: PASS, with 4 skipped.
- [ ] **Step 5: Commit** with the message "Add architecture test for the target module graph".

### Task 2: Move types to the modules they belong to

**Files:**
- `git mv Rubidium/Options/InvalidConfigurationException.cs Rubidium/Hosting/`, then change its namespace to `Rubidium.Hosting`.
- `git mv Rubidium/Options/FileLoggingOptions.cs Rubidium/Logging/`, then change its namespace to `Rubidium.Logging`.
- `git mv Rubidium/Http/Totp.cs Rubidium/Http/Base32.cs Rubidium/Authentication/`, then change their namespace to `Rubidium.Authentication`.
- Modify the `using` lines in every file that uses these types, in both projects.
- Test: `Rubidium.Tests/ArchitectureTests.cs` and `Rubidium.Tests/OptionsTests.cs`.

**Interfaces:**
- Produces:
  - `Rubidium.Hosting.InvalidConfigurationException`
  - `Rubidium.Logging.FileLoggingOptions`, whose `SectionPath` is the literal `"Rubidium:Logging"`
  - `Rubidium.Authentication.Totp`
  - `Rubidium.Authentication.Base32`

- [ ] **Step 1: Write the failing test** in `OptionsTests`:
  ```csharp
  [Fact]
  public void Logging_section_is_under_the_rubidium_section() =>
      Assert.Equal(RubidiumOptions.SectionName + ":Logging", Rubidium.Logging.FileLoggingOptions.SectionPath);
  ```
  Also remove the `Skip` on the `Hosting` and `Logging` architecture rows.
- [ ] **Step 2: Run the tests.** Expected: the build fails because `Rubidium.Logging.FileLoggingOptions` doesn't exist yet.
- [ ] **Step 3: Do the moves above.**
  - `FileLoggingOptions.SectionPath` becomes `public const string SectionPath = "Rubidium:Logging";`, so Logging no longer refers to Options.
- [ ] **Step 4: Run all tests.** Expected: PASS, with 2 skipped.
- [ ] **Step 5: Commit** with the message "Move types into the Authentication, Hosting and Logging modules".

### Task 3: `ActionInvoker` no longer knows about schedules

**Files:**
- Modify: `Rubidium/Http/ActionInvoker.cs`, `Rubidium/Scheduling/ScheduleRunner.cs`, `Rubidium/Startup.cs`
- Test: `Rubidium.Tests/ActionInvokerTests.cs`, `Rubidium.Tests/ScheduleRunnerTests.cs`, `Rubidium.Tests/ArchitectureTests.cs`

**Interfaces:**
- Produces:
  - `InvocationResult ActionInvoker.Invoke(Uri url, TimeSpan timeout, CancellationToken stopping)`
  - `static SocketsHttpHandler ActionInvoker.CreatePrimaryHandler()`, moved from `Startup`
- Consumes: nothing new.

- [ ] **Step 1: Write the failing test** in `ScheduleRunnerTests`: `Each_schedule_uses_its_own_timeout`.
  - Start a runner on `Harness.Schedule("* * * * *", timeoutSeconds: 15)`.
  - Make the handler block until it is cancelled.
  - Advance the invoker clock 15 s.
  - Assert that the log has an Error line containing `"Timed out after 15 s"`.
  - Also switch `ActionInvokerTests` to the new signature, `Invoke(job.Url, job.Timeout, …)` and `ActionInvoker.CreatePrimaryHandler()`, and remove the `Http` row's `Skip`.
- [ ] **Step 2: Run the tests.** Expected: the build fails because the `Invoke` overload doesn't exist yet.
- [ ] **Step 3: Change `Invoke` to take `(Uri url, TimeSpan timeout, CancellationToken stopping)`.**
  - Remove `using Rubidium.Scheduling`.
  - The runner calls `invoker.Invoke(schedule.Url, schedule.Timeout, stopping)`.
  - Move `CreatePrimaryHandler` into `ActionInvoker`, and have `Startup` call it there.
- [ ] **Step 4: Run all tests.** Expected: PASS, with 1 skipped.
- [ ] **Step 5: Commit** with the message "Let ActionInvoker take a URL and timeout instead of a Schedule".

### Task 4: Parse schedules once and give the scheduler a `ScheduleSet`

**Files:**
- Move: `git mv Rubidium/Scheduling/ScheduleParser.cs Rubidium/Options/`, then change its namespace to `Rubidium.Options`.
- Create: `Rubidium/Scheduling/ScheduleSet.cs`
- Modify:
  - `Rubidium/Options/RubidiumOptionsValidator.cs`
  - `Rubidium/Scheduling/SchedulerService.cs`
  - `Rubidium/Startup.cs`
  - `Rubidium.Tests/Support/TestSupport.cs` (its `using` lines)
- Test:
  - `Rubidium.Tests/ScheduleParserTests.cs`
  - `Rubidium.Tests/SchedulerServiceTests.cs`
  - `Rubidium.Tests/EndToEndTests.cs`
  - `Rubidium.Tests/ArchitectureTests.cs`

**Interfaces:**
- Produces:
  - `public sealed record ScheduleSet(IReadOnlyList<Schedule> Enabled, int DisabledCount)` in `Rubidium.Scheduling`.
  - `public sealed record ScheduleParseResult(ScheduleSet Schedules, IReadOnlyList<string> Errors)` in `Rubidium.Options`.
  - `public static ScheduleParseResult ScheduleParser.ParseAll(RubidiumOptions options)`. It replaces `ParseEnabled` and the validator's schedule loop.
  - The `SchedulerService` constructor becomes `(ScheduleSet schedules, ActionInvoker invoker, TimeProvider timeProvider, ServiceFailure failure, ILoggerFactory loggerFactory, ILogger<SchedulerService> logger)`.
  - DI registers `ScheduleSet` as a singleton, as `ParseAll(IOptions<RubidiumOptions>.Value).Schedules`.

- [ ] **Step 1: Write the failing tests** in `ScheduleParserTests`, which replace `ParseEnabled_skips_disabled_schedules`.
  - `ParseAll_returns_enabled_schedules_and_counts_disabled`: two enabled and one disabled schedule give `Enabled` names `["a","b"]`, `DisabledCount == 1` and no errors.
  - `ParseAll_reports_errors_in_configuration_order`. The schedules are:
    1. an unnamed one
    2. `"x"` with Cron `"bad"`
    3. a disabled `"y"` with no Url
    4. `"X"` with Cron `"* * * * *"` and Url `"http://a/"`

    The test asserts that `Errors` equals exactly:
    ```
    "Rubidium:Schedules:0: Name is required."
    "Schedule 'x': Cron 'bad' is invalid: <Cronos message>"
    "Schedule name 'x' is used more than once."
    ```
    Build the Cronos part from `TryParseCron("bad", …)`'s error, not by hand.
  - Switch `SchedulerServiceTests` to `new ScheduleSet([...], disabledCount)`.
  - In `EndToEndTests`, the line-178 lookup becomes `host.Services.GetRequiredService<ScheduleSet>().Enabled`.
  - Add `ScheduleSet_cannot_be_resolved_from_invalid_configuration` to `EndToEndTests`: with a bad Seed, `GetRequiredService<ScheduleSet>()` throws `OptionsValidationException`.
  - Remove the `Scheduling` row's `Skip`.
- [ ] **Step 2: Run the tests.** Expected: the build fails because `ParseAll` and `ScheduleSet` don't exist yet.
- [ ] **Step 3: Implement `ParseAll`.**
  - Move the validator's schedule loop and duplicate check into it unchanged, keeping the same message text and order.
  - Each valid enabled schedule goes into `Enabled`.
  - The validator keeps the Seed, default and logging checks, then appends `ParseAll(options).Errors`.
  - Delete `ParseEnabled`.
  - `SchedulerService` logs `schedules.Enabled.Count` and `schedules.DisabledCount` in the existing "started" line, and no longer refers to `Rubidium.Options`.
- [ ] **Step 4: Run all tests.** Expected: PASS, with nothing skipped. All `OptionsTests` must pass untouched, because they pin the messages.
- [ ] **Step 5: Commit** with the message "Parse schedules once and hand the scheduler a ScheduleSet".

### Task 5: Pull the retry rule and waiting out of `ScheduleRunner`

**Files:**
- Create: `Rubidium/Scheduling/RetryPolicy.cs`, `Rubidium/Scheduling/Waiting.cs`
- Modify: `Rubidium/Scheduling/ScheduleRunner.cs`
- Test: `Rubidium.Tests/RetryPolicyTests.cs` (create), `Rubidium.Tests/ScheduleRunnerTests.cs`

**Interfaces:**
- Produces:
  - `public static class RetryPolicy`, containing:
    - `Interval = 1 min`
    - `Margin = 5 s`
    - `static DateTimeOffset? RetryAt(InvocationResult? result, DateTimeOffset now, DateTimeOffset? next, TimeSpan timeout)`

    It returns null when there should be no retry, meaning success, a timeout, or no room. Otherwise it returns `now + Interval`. A null `result` means an unexpected exception, which counts as a failure.
  - `internal static class Waiting`, containing:
    - `MaxSlice = 1 min`
    - `static bool Until(TimeProvider time, DateTimeOffset target, CancellationToken stopping)`

    The body is today's `ScheduleRunner.WaitUntil`.
  - `ScheduleRunner.RetryInterval`, `RetryMargin` and `MaxWaitSlice` are removed. Tests use `RetryPolicy.Interval`, `RetryPolicy.Margin` and `Waiting.MaxSlice`.

- [ ] **Step 1: Write the failing tests** in `RetryPolicyTests`. The values are `now = Harness.Start`, `timeout = 30 s` and `failure = new InvocationResult(false, null, TimeSpan.Zero, "x")`.
  - `Success_is_not_retried`: an OK result gives `null`.
  - `A_timeout_is_not_retried`: `failure with { TimedOut = true }` gives `null`.
  - `A_failure_without_a_next_run_is_retried`: `next = null` gives `now + 1 min`.
  - `A_retry_leaving_exactly_the_margin_is_made`: `next = now + 1 min + 30 s + 5 s` gives `now + 1 min`.
  - `A_retry_leaving_less_than_the_margin_is_not_made`: the same `next` minus one tick gives `null`.
  - `An_unexpected_error_is_retried`: a `null` result with `next = null` gives `now + 1 min`.

  Also add `Failure_lines_render_exactly_as_before` to `ScheduleRunnerTests`. It drives one failure of each kind (retried, not retried for lack of room, timed out) and asserts the full rendered messages:
  ```
  "[job] GET http://app.local/job failed after 0 ms: HTTP 500 Internal Server Error; retrying at 2026-12-08 12:01:00 +00:00"
  "[job] GET http://app.local/job failed after 0 ms on attempt 2: HTTP 500 Internal Server Error; next run <next>"
  "[job] GET http://app.local/job failed after 30000 ms: Timed out after 30 s; not retried, as it may still be running; next run <next>"
  ```
  Fill in `<next>` and the exact durations from what the current code logs: run this test against the code before Step 3, so it passes on the old code first.
- [ ] **Step 2: Run the tests.** Expected: `RetryPolicyTests` fails to build, and `Failure_lines_render_exactly_as_before` passes on the old runner.
- [ ] **Step 3: Simplify the runner.**
  - Add `RetryPolicy` and `Waiting` with the signatures above.
  - `RunOccurrence` asks `RetryPolicy.RetryAt` once, then branches only on success, retry or give up.
  - The three `LogError` calls become one private `LogFailure(Exception? unexpected, TimeSpan duration, string onAttempt, string error, string then)`. It uses the template `"[{Schedule}] GET {Url} failed after {Duration} ms{OnAttempt}: {Error}; {Then}"`.
  - `then` is one of these three, and the rendered text stays identical:
    - `"retrying at " + Format(retryAt)`
    - `"not retried, as it may still be running; next run " + Format(next)`
    - `"next run " + Format(next)`
- [ ] **Step 4: Run all tests.** Expected: PASS. All existing `ScheduleRunnerTests` still pass after updating only the constant names.
- [ ] **Step 5: Commit** with the message "Extract RetryPolicy and Waiting from ScheduleRunner".

### Task 6: Slim `Program` down to the entry point

**Files:**
- Create: `Rubidium/Hosting/ServerSettings.cs`
- Modify: `Rubidium/Program.cs`, `Rubidium/Hosting/ServiceExit.cs`, `Rubidium/README.md` (only if it names `Program.ServerSettingsPath`)
- Test: `Rubidium.Tests/EndToEndTests.cs`

**Interfaces:**
- Produces:
  - `public static class ServerSettings` in `Rubidium.Hosting`, containing:
    - `static string PathFor(string contentRoot)`, which is today's `Program.ServerSettingsPath`
    - `static void AddTo(IConfigurationBuilder config, string path)`, which is today's `AddServerSettings`
    - `static void LogWhereFrom(IHost host, Serilog.ILogger logger)`, which is today's `LogConfigurationNotes`
  - `public static void ServiceExit.ReportWithoutLogFile(Exception ex)`, moved from `Program`.
  - `Program` keeps only `ServiceName`, `Main` and `CreateHostBuilder`.

- [ ] **Step 1: Point the tests at the new names.** Update the `EndToEndTests` that use `Program.ServerSettingsPath` to use `ServerSettings.PathFor`. Expected: the build fails.
- [ ] **Step 2: Move the three methods and `ReportWithoutLogFile` as listed,** with their doc comments.
  - `Program.Main` calls them by their new names.
  - Nothing else in `Main` changes.
- [ ] **Step 3: Run all tests.** Expected: PASS, with nothing skipped. `ArchitectureTests` confirms that Hosting still depends on nothing.
- [ ] **Step 4: Run the service as a console app.** Run `dotnet run --project C:\Users\karel\source\repos\PROVEN\Rubidium\Rubidium` and check:
  - The console shows the "Server settings…" line and "Rubidium started 0 schedule(s)…".
  - Ctrl+C prints "Rubidium stopped."
- [ ] **Step 5: Commit** with the message "Move server settings and pre-log reporting out of Program".

---

## Result

- **No cycles:** the six modules depend on each other one way only, and a test keeps it that way.
- **`ScheduleRunner`** loses its retry arithmetic and its wait loop. Its three near-identical failure branches become one.
- **Validation and runtime parse schedules once.**
- **`Program`** is the entry point and nothing else.
- **Not in scope:** splitting into assemblies, interfaces for single implementations, and renaming public settings.
