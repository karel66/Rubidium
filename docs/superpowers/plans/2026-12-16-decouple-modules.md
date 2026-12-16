# Decouple Modules Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Cut the dependencies between Rubidium's modules from 9 to 3 without changing behaviour, settings or exit codes.

**Architecture:** Each task removes one or two dependencies and tightens the matching row in `ArchitectureTests` first, so the tightened rule is the failing test. Things that only the host decides (exit codes, which handler signs requests) move to `Startup`, the composition root. Shared helper types that exist only to carry an error or a constant across modules are replaced with framework types, or moved to the module that owns the rule.

**Tech Stack:** .NET 10 worker service, Microsoft.Extensions.Hosting/Options/Http 11.0.1, Serilog, Cronos, xunit.v3 on Microsoft Testing Platform, NetArchTest.eNhancedEdition 1.4.5.

**Spec:** The review in this session ("review code to find ways of reducing dependencies between modules"), with its five numbered changes and this target graph:

```
Authentication, Hosting, Logging, Http   → nothing
Scheduling                               → Http
Options                                  → Scheduling, Authentication
```

## Global Constraints

- Settings stay as they are: `Rubidium:Logging` stays under `Rubidium`, and every key keeps its name and meaning.
- Exit codes stay the same: 13 for any configuration error (including unknown or unconvertible keys), 1064 for any other error.
- Validation messages keep their text, for example `Rubidium:DefaultTimeoutSeconds 5 must be between 11 and 3600 seconds (more than the 10-second connect timeout).`
- The seed is never logged or put in an error message.
- Test command: `dotnet test --solution C:\Users\karel\source\repos\PROVEN\Rubidium\Rubidium\Rubidium.slnx`
- Leave the user's uncommitted `config/appsettings.json` change unstaged.

## Review Focus

1. An unknown key inside `Rubidium:Logging` must still stop startup with exit code 13 after `RubidiumOptions` stops typing that section (Task 5 adds a test).
2. An unknown or unconvertible key elsewhere under `Rubidium` must still give exit code 13, and must now appear in the "configuration is invalid" list (Task 1).
3. Every request, retries included, must still carry `Authorization: TOTP <code>` made at send time (Task 2: handler test plus the existing end-to-end header check).
4. A schedule timeout of 10 or 3601 seconds must be rejected both by the parser, with the same message, and by the `Schedule` constructor (Task 4).
5. A runner's internal error must still stop the service with exit code 1064, and so must an error while stopping (Task 3).

---

### Task 1: Configuration errors use `OptionsValidationException`

**Files:**
- Delete: `Rubidium/Hosting/InvalidConfigurationException.cs`
- Modify: `Rubidium/Hosting/ServiceExit.cs` (`ExitCodes.For`), `Rubidium/Logging/FileLogging.cs`, `Rubidium/Options/OptionsBinding.cs`, `Rubidium/Startup.cs` (`ConfigureLogging`), `Rubidium/Program.cs` (drop the `InvalidConfigurationException` catch)
- Test: `Rubidium.Tests/ArchitectureTests.cs`, `FileLoggingTests.cs`, `OptionsTests.cs`, `EndToEndTests.cs`, `ServiceExitTests.cs`

**Interfaces:**
- Produces: configuration errors are thrown as `Microsoft.Extensions.Options.OptionsValidationException(optionsName, optionsType, failures)`. `ExitCodes.For` maps `OptionsValidationException or InvalidDataException` to 13.

- [ ] **Step 1: Tighten the architecture rows and switch the tests to the new exception.** Set the `Logging` row to `new string[] { }`, and remove `"Hosting"` from the `Options` row. In FileLoggingTests (both `Assert.Throws<InvalidConfigurationException>`), `OptionsTests.Unknown_setting_throws_invalid_configuration` and `EndToEndTests.Unconvertible_or_unknown_settings_fail_startup_with_invalid_configuration_exit_code`, expect `OptionsValidationException` instead. The message assertions stay the same, for example `StartsWith("The Rubidium:Logging settings are invalid, so no log file could be started:")`. Remove the `InvalidConfigurationException` line from the `ServiceExitTests` exit-code theory.
- [ ] **Step 2: Run the tests.** Expected: FAIL. The Logging and Options architecture rows fail, and so do the four exception-type tests.
- [ ] **Step 3: Implement.** `FileLogging.CreateLogger` throws `new OptionsValidationException(FileLoggingOptions.SectionPath, typeof(FileLoggingOptions), errors)`. `Startup.ConfigureLogging` wraps a binding error the same way, as a single failure carrying the existing message. `OptionsBinding.Bind` throws `new OptionsValidationException(RubidiumOptions.SectionName, typeof(RubidiumOptions), [message])`. Delete the exception class and its catch in `Program`, since the `OptionsValidationException` catch now lists these failures too. Update `ExitCodes.For`.
- [ ] **Step 4: Run the full suite.** Expected: PASS, 0 warnings.
- [ ] **Step 5: Commit** "Report configuration errors as OptionsValidationException".

### Task 2: TOTP signing moves into an HTTP message handler

**Files:**
- Create: `Rubidium/Authentication/TotpAuthorizationHandler.cs`, `Rubidium.Tests/TotpAuthorizationHandlerTests.cs`
- Modify: `Rubidium/Http/ActionInvoker.cs` (drop `Totp` and `AuthorizationScheme`), `Rubidium/Startup.cs`, `Rubidium.Tests/ActionInvokerTests.cs`, `Rubidium.Tests/Support/TestSupport.cs` (`Harness`), `Rubidium.Tests/ArchitectureTests.cs`

**Interfaces:**
- Produces: `public sealed class TotpAuthorizationHandler(Totp totp) : DelegatingHandler`, with `public const string Scheme = "TOTP"`. It sets `request.Headers.Authorization = new(Scheme, totp.Current())` in `SendAsync`, then calls the base.
- Produces: `ActionInvoker(IHttpClientFactory httpClientFactory, TimeProvider timeProvider)`.
- Startup: `services.AddTransient<TotpAuthorizationHandler>()`, plus `.AddHttpMessageHandler<TotpAuthorizationHandler>()` on the "Rubidium" client.

- [ ] **Step 1: Write the failing tests.**
  - Set the `Http` row to `new string[] { }`.
  - Move the authorization test from `ActionInvokerTests` to `TotpAuthorizationHandlerTests.Each_request_gets_the_code_for_the_moment_it_is_sent`. It sends two requests one second apart through `new HttpMessageInvoker(new TotpAuthorizationHandler(totp) { InnerHandler = recording })` and asserts scheme `"TOTP"` with `Totp.Compute(key, t)` for each request.
  - The ActionInvokerTests constructor builds `new ActionInvoker(factory, _time)`.
- [ ] **Step 2: Run the tests.** Expected: FAIL. The build fails because `TotpAuthorizationHandler` doesn't exist and the `ActionInvoker` constructor still requires a `Totp`.
- [ ] **Step 3: Implement** the handler, the new `ActionInvoker` constructor and the Startup registration. In `Harness`, `Invoker` stays unsigned; the runner tests don't check headers.
- [ ] **Step 4: Run the full suite.** Expected: PASS. This includes `EndToEndTests.Calls_each_url_on_schedule_and_logs_the_results`, which checks the TOTP header against a real server.
- [ ] **Step 5: Commit** "Sign requests with a TOTP message handler in Authentication".

### Task 3: The scheduler reports failures through a callback

**Files:**
- Modify: `Rubidium/Scheduling/SchedulerService.cs`, `Rubidium/Startup.cs`, `Rubidium.Tests/SchedulerServiceTests.cs`, `Rubidium.Tests/ArchitectureTests.cs`

**Interfaces:**
- Produces: `SchedulerService(ScheduleSet schedules, IActionInvoker invoker, TimeProvider timeProvider, ILoggerFactory loggerFactory, ILogger<SchedulerService> logger, Action<Exception> onFailure)`. `onFailure` is called when a runner hits an internal error and when stopping fails.
- Startup: `services.AddHostedService(sp => ActivatorUtilities.CreateInstance<SchedulerService>(sp, (Action<Exception>)(_ => sp.GetRequiredService<IServiceFailure>().StopService(ExitCodes.Error))))`. `StopApplication` during a stop does nothing more, so the stop-error path only records the exit code, as `SetExitCode` does today.

- [ ] **Step 1: Write the failing tests.**
  - Set the `Scheduling` row to `new[] { "Http" }`.
  - SchedulerServiceTests constructs the service with `onFailure: ex => { failures.Add(ex); stopped.Set(); }`.
  - `An_unexpected_error_in_a_runner_stops_the_service_with_an_error_code` becomes `An_unexpected_error_in_a_runner_is_reported_through_onFailure`, and asserts that the reported exception's message is `BrokenClock.Message`.
  - Add `EndToEndTests.A_runner_failure_stops_the_host_with_exit_code_1064`. It builds the host with `ConfigureServices(s => s.AddSingleton<TimeProvider>(new BrokenClock()))` and one schedule, starts it, waits for `IHostApplicationLifetime.ApplicationStopping`, and asserts that `IServiceFailure.ExitCode == 1064`.
- [ ] **Step 2: Run the tests.** Expected: FAIL. The build fails on the constructor, and the Scheduling architecture row fails.
- [ ] **Step 3: Implement.** Replace the two `failure` uses with `onFailure(ex)`, and make the Startup registration shown above.
- [ ] **Step 4: Run the full suite.** Expected: PASS.
- [ ] **Step 5: Commit** "Let Startup decide what a scheduler failure means".

### Task 4: The timeout range belongs to `Schedule`

**Files:**
- Modify: `Rubidium/Scheduling/Schedule.cs`, `Rubidium/Http/ActionInvoker.cs` (remove `MinTimeoutSeconds`, `MaxTimeoutSeconds`, `IsValidTimeout` and `TimeoutRule`), `Rubidium/Options/ScheduleParser.cs`, `Rubidium.Tests/ScheduleTests.cs`, `OptionsTests.cs`, `ArchitectureTests.cs`

**Interfaces:**
- Produces, on `Schedule`: `public static readonly int MinTimeoutSeconds = (int)Math.Ceiling(ActionInvoker.ConnectTimeout.TotalSeconds) + 1;` (11), `public const int MaxTimeoutSeconds = 3600;`, `public static bool IsValidTimeout(int seconds)`, and `public static string TimeoutRule` with the same text as before.
- The `Timeout` init setter throws `ArgumentException` unless `TimeSpan.FromSeconds(MinTimeoutSeconds) <= value <= TimeSpan.FromSeconds(MaxTimeoutSeconds)`.

- [ ] **Step 1: Write the failing tests.**
  - Remove `"Http"` from the `Options` row.
  - Add `ScheduleTests.Timeout_must_be_within_the_allowed_range`. It asserts `ArgumentException` for 10 s and 3601 s, both in the constructor and in a `with` copy, and that 11 s and 3600 s are accepted.
  - In OptionsTests, point the `MinTimeoutSeconds` assertions at `Schedule`.
- [ ] **Step 2: Run the tests.** Expected: FAIL to build, because `Schedule.MinTimeoutSeconds` doesn't exist yet.
- [ ] **Step 3: Implement.** Move the members, and change `ScheduleParser` to call `Schedule.IsValidTimeout` and `Schedule.TimeoutRule`.
- [ ] **Step 4: Run the full suite.** Expected: PASS. The parser message tests are unchanged.
- [ ] **Step 5: Commit** "Keep the timeout range with Schedule".

### Task 5: `RubidiumOptions` no longer types the Logging section

**Files:**
- Modify: `Rubidium/Options/RubidiumOptions.cs`, `Rubidium/Options/RubidiumConfigParser.cs`, `Rubidium.Tests/OptionsTests.cs`, `FileLoggingTests.cs`, `EndToEndTests.cs`, `ArchitectureTests.cs`

**Interfaces:**
- Produces: `public IConfigurationSection? Logging { get; set; }` on `RubidiumOptions`. It is documented as present only so strict binding accepts the key; the section is bound and validated by `Startup.ConfigureLogging`. `RubidiumConfigParser` no longer validates logging settings.

- [ ] **Step 1: Write the failing tests.**
  - Set the `Options` row to `new[] { "Scheduling", "Authentication" }`.
  - Move the logging assertions from `OptionsTests.Unconfigured_values_use_defaults` and `All_settings_bind` into `FileLoggingTests.Settings_bind_from_the_rubidium_logging_section`. It reads `configuration.GetSection(FileLoggingOptions.SectionPath)` and binds it the way Startup does.
  - `Bad_defaults_and_logging_settings_fail` becomes `Bad_defaults_fail`, with the DefaultTimeZone assertion only.
  - Add `EndToEndTests.An_unknown_logging_setting_fails_startup_with_invalid_configuration_exit_code`. It uses `Rubidium:Logging:Typo` = `1`, expects `OptionsValidationException` from `Build()`, and `ExitCodes.For(ex) == 13`.
- [ ] **Step 2: Run the tests.** Expected: FAIL. The Options architecture row fails.
- [ ] **Step 3: Implement.** Retype the property and drop `options.Logging.Validate()` from the parser.
  - Ruling if strict binding rejects an `IConfigurationSection` property: type it `Dictionary<string, string?>?` instead. That keeps the key accepted without referencing Logging, though nested values must stay scalar, which they are.
- [ ] **Step 4: Run the full suite.** Expected: PASS.
- [ ] **Step 5: Commit** "Stop RubidiumOptions from typing the Logging section".

## Final check

Run the full suite and `dotnet build` (0 warnings). Then run `dotnet run --project Rubidium` for 12 seconds against the server settings. Expected: it starts with the user's enabled example schedule, and its calls to `http://127.0.0.1:5000/ping` fail with a connection error that is retried, not with a crash.
