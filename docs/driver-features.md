# Driver features

All four database projects now use drivers/ds35xdriver.cs and drivers/DriverHost.cs and target .NET 10. Existing precompiled binaries are unchanged: build or publish the new source to use these features. The old PostgreSQL source copy is retained for historical reference but is not compiled by its project.

## Build and launch

Install the .NET 10 SDK. From the repository root, run:

```powershell
./build.ps1
```

This stages source and publishes outside Box/cloud folders to avoid cloud-provider file locks. The default output is `dvdstore-publish` under the operating system temporary directory. Override with `-OutputDirectory`. Use `-Dotnet` to specify an SDK executable. `-Runtime win-x64` or `-Runtime linux-x64` produces self-contained applications. The script works on Linux with PowerShell 7 (`pwsh ./build.ps1`). Run each platform's build and integration validation on that platform before distributing it.

The published layout contains sqlserver, mysql, oracle, postgresql, and desktop directories. Keep them together. Launch the GUI from a driver:

```powershell
./ds35sqlserverdriver.exe --GUI --target=10.163.182.219 --db_size=3GB --n_stores=5 --warmup_time=3 --run_time=5 --n_threads=5
```

On Linux, omit `.exe`. You can also launch the desktop application directly and enter a published driver's path. Prefer an executable for a self-contained package. Selecting a `.dll` requires a .NET 10 runtime available as `dotnet` on PATH; `DVDSTORE_DOTNET` can specify an alternate executable.

The native Avalonia window provides configuration, mode selection, Start/Stop, live response time/user/throughput charts, operation counts and averages, detailed results, and driver logs. Scroll over charts to zoom, hover to inspect values, and double-click to reset. Configuration can be saved/reloaded as JSON; complete samples and results can be exported as JSON Lines. Additional workload arguments accept one `--name=value` per line. Start/Stop uses a new child driver process per run. Closing an active window requests graceful shutdown before closing.

## Full workload validation

```powershell
./ds35sqlserverdriver.exe --test --target=10.163.182.219 --db_size=3GB --n_stores=5
```

Uses the credentials already in each database adapter. For every target and configured store, run two complete shopping iterations: returning customer, then a unique new customer. Exercise category/actor/title product searches, both review searches, all three review retrievals, review and helpfulness writes, membership on the new customer, and purchases. Test-created reviews supply valid IDs to helpfulness writes. Validate positive write IDs and reject rolled-back purchases. Test writes are retained. `ds2_mode=Y` is incompatible with full-workload validation.

The test has an overall default `--test_timeout=120` seconds. A successful test requires all target/store workers to complete both iterations and all required operations to be covered. A provider error, missing customer, invalid write result, incomplete coverage, or timeout fails the test. Console output retains provider diagnostics; structured results include the failure. This is a bounded readiness test, not an exhaustive validation of all data or procedure branches.

## Maximum users

```powershell
./ds35sqlserverdriver.exe --dvdstoreMAXusers --target=10.163.182.219 --db_size=3GB --n_stores=5 --warmup_time=3
```

Defaults:

| Option | Default | Meaning |
|---|---:|---|
| initial_users | 8 | Total initial users across all targets |
| growth_rate | 1 | New users per minute |
| threshold_ms | 150 | Complete shopping-iteration average limit |
| window_seconds | 180 | Rolling measurement window |
| max_users | 100 | Total user ceiling |
| max_duration | 60 | Overall minutes, including connection startup and warmup |

Warm up initial users, then add users continuously at scheduled intervals. Start evaluating only after a full post-warmup window. Evaluate approximately once per second; the first average strictly greater than the threshold ends the run. Snapshots have approximately one-second resolution. Aggregate response-time sums and completion counts across all users, weighting every completed iteration equally. Preserve the existing iteration response-time definition, including its operation timing conventions; think time is excluded.

The existing `ramp_rate` remains startup users/second for legacy fixed-user console mode. MAX growth uses `growth_rate` in users/minute. `n_threads` does not determine MAX or test user counts. Users are distributed across targets and stores. Threshold evaluation is deferred while an added user is connecting; a connection failure/timeout fails the run.

After reaching the user ceiling, hold it for a complete measurement window before reporting the limit. A duration-limited run returns the highest passing observation available. Report `ObservedMaxUsers`, `FirstFailingUsers`, the window average, and the range of active users in the window. Zero observed maximum means no passing full window was established. Results from continuous growth are observed passing counts, not proof of sustained capacity at one fixed concurrency. With the defaults and a three-minute warmup, the 60-minute limit normally occurs before growing from 8 to 100 users.

A window with no completed iterations cannot pass. Worker failures and a full window without progress fail explicitly. Ctrl+C or GUI Stop requests cancellation. Workers receive a stop signal and have up to ten seconds to drain; the process then exits and closes remaining connections. An unfinished database operation may have committed before cancellation; cancellation does not roll back prior workload writes.

## Results and automation

`--events_file=<path>` enables structured samples and results, including for fixed-user runs. Each JSON line has `type` (`sample` or `result`) and `value`. Samples include active/requested users, phase, completed iterations, rolling response time, cumulative throughput, and per-operation counts/total milliseconds. Final results include the stop reason, failure, elapsed time, operation statistics, and observed capacity. Rolling latency excludes warmup; operation totals and throughput cover the whole workload session, including warmup.

Exit codes: 0 successful test/threshold or configured limit reached; 1 workload/test/shutdown failure; 2 invalid configuration/startup error; 130 cancellation. Invalid startup configuration may produce console diagnostics before an event file is opened. `--stop_file=<path>` requests cancellation when that file exists. These two options are used internally by the desktop application and are also usable for automation.

Fixed-user command lines continue to use the original console execution path unless `events_file` is specified. New modes and the GUI use the shared controller. They retain the existing workload mix and provider operations. Vector search remains experimental and provider-dependent; the deterministic test covers the standard non-vector workload.

## Validation

```powershell
dotnet run --project tests/DriverTests.csproj
```

The test harness verifies count-weighted rolling averages, warmup/history exclusion, empty windows, user ranges, invalid options, threshold stopping, user ceiling, and duration stopping using deterministic fake users. Database integration requires an actual prepared DVD Store database for each provider. Linux native GUI and provider integration should also be exercised on a Linux host.

The new mode options also work as `name=value` entries in the existing text configuration files. Settings are evaluated left to right; later command-line arguments override earlier config entries. MAX growth is limited to 600 users/minute (the controller checks its schedule every 100 ms).

Desktop behavior is covered by `dotnet run --project tests/DesktopTests.csproj -- <path-to-DriverTests.dll>` after building the controller harness. The headless test checks layout, default settings, generated arguments, real child-process telemetry/results, repeated runs, Stop, and chart rendering. `build.ps1` runs both suites before publishing.

## SQL Server integration test status (2026-11-24)

Run against SQL Server 2025 (DS3, 1GB, 1 store): `--test`, `--dvdstoreMAXusers`, fixed-user (console and `events_file`) and the GUI (Start, Stop, close mid-run, Export results, Save/Load configuration) all pass. Failure cases (missing store, unreachable host, bad option) fail with the expected exit codes; an unreachable host now reports `workload_error` rather than `shutdown_timeout`.

Open item: in back-to-back one-minute fixed-user runs (4 users, same database) the new .NET 10 driver measured about 235-250 orders/min versus 275-465 for the old precompiled exe. Run-to-run variance on the test VM is large, and `Encrypt=False` made no measurable difference. The cause (Microsoft.Data.SqlClient vs System.Data.SqlClient, runtime, or VM noise) is not yet isolated; repeat on a quiet server before drawing conclusions.

The window is clamped to the usable screen area on open. `build.ps1` uses the repo-local SDK in `../.tools/dotnet` when the default `dotnet` has no SDK.

Final results include configuration, aggregate iteration average, and per-target/store operation counts and timings. An individual MAX user that completes no iterations for a full measurement window also fails the run, even if other users continue making progress.
