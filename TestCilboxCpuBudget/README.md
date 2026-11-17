# Cilbox CPU-budget regressions

This harness compiles the production Cilbox sources with the repository's Unity
stubs. Its CoreCLR console results do not establish Unity Mono, IL2CPP, player
deployment, or hardware-clock support on other machines.

## Run correctness tests

The default target is .NET 8 and requires no external NuGet packages:

```sh
dotnet run --project TestCilboxCpuBudget/TestCilboxCpuBudget.csproj -c Release
```

For .NET 10, restore explicitly when switching targets to avoid stale assets:

```sh
dotnet restore TestCilboxCpuBudget/TestCilboxCpuBudget.csproj -p:TargetFramework=net10.0 --force
dotnet build TestCilboxCpuBudget/TestCilboxCpuBudget.csproj -c Release -p:TargetFramework=net10.0 --no-restore -o TestCilboxCpuBudget/artifacts/net10
dotnet TestCilboxCpuBudget/artifacts/net10/TestCilboxCpuBudget.dll
```

The 32 managed cases emit JSON with runtime, architecture, selected clock,
individual results, and failure details. Exit codes are 0 for success, 1 for
failed cases, and 2 for initialization/platform failure. A working precise CPU
clock is required; a wall-time fallback is not treated as successful validation.
Linux requires a C compiler for the small synchronous native workload. Windows
copies the packaged x64 clock DLL and uses a synchronous managed host workload.

Coverage includes waits, interpreted and synchronous host CPU, short-call
accumulation, frame resets and reporting, exception cleanup, recursive and
inclusive cross-box attribution, virtual dispatch, and timeout ownership.
Deterministic clocks verify exact totals, concurrent shared budgets,
foreign-thread frame snapshots, clock failures, mixed-clock diagnostics, invalid
budgets, and latched overruns. Preparation tests exercise the real admission path:
concurrent callers wait before opening readers, startup CPU is excluded, completed
preparation never repeats, and recursive or failed preparation cannot leak scopes.
All deterministic readers and test clock overrides are cleaned up after each case.

The portable native harness tests the exact production retry-policy header:

```sh
cc -std=c11 -O2 -Wall -Wextra -Werror TestCilboxCpuBudget/native_qualification_policy_tests.c -o /tmp/cilbox-clock-policy-tests
/tmp/cilbox-clock-policy-tests
```

Its 14 cases cover transient/permanent/unknown statuses, three-attempt and backoff
bounds, zeroed candidates, success validation, and publication only after success.
Injected waits do not sleep. These tests do not qualify physical Windows clocks,
exercise DLL loading or native `InitOnce`, or establish native-call preemption.

## Compare interpreter overhead

```sh
DOTNET_TieredCompilation=0 dotnet run --project TestCilboxCpuBudget/TestCilboxCpuBudget.csproj -c Release -- --benchmark-only
```

On PowerShell, set `$env:DOTNET_TieredCompilation = "0"` first. Each workload has
3 warmup and 9 measured batches. The harness records CPU and elapsed wall time
independently for 8 calls of 262,145 NOP/arithmetic instructions, 10,000 separate
single-`ret` callbacks, and 100,000 Stopwatch or bound CPU-reader calls per batch.
A shared measurement helper invokes each whole batch once; no delegate is added
inside the measured instruction/read loops. Clock results include wrapper and
checksum costs without subtraction.

The 2-second benchmark allowance normally avoids checkpoint CPU reads. Results
therefore describe generous-budget overhead, not near-limit, waiting, native-heavy,
or concurrent workloads. Short callbacks expose entry/exit and clock-acquisition
costs separately from long interpreter loops.

To compare an unchanged checkout on 64-bit Linux, use the same harness:

```sh
dotnet restore TestCilboxCpuBudget/TestCilboxCpuBudget.csproj -p:Baseline=true -p:CilboxSourceRoot=/path/to/baseline/Packages/com.cnlohr.cilbox --force
dotnet build TestCilboxCpuBudget/TestCilboxCpuBudget.csproj -c Release -p:Baseline=true -p:CilboxSourceRoot=/path/to/baseline/Packages/com.cnlohr.cilbox --no-restore -o TestCilboxCpuBudget/artifacts/baseline
DOTNET_TieredCompilation=0 dotnet TestCilboxCpuBudget/artifacts/baseline/TestCilboxCpuBudget.dll --benchmark-only
```

Baseline mode supports benchmarks only. Match the runtime, build settings,
hardware and environment between runs and record both revisions. Results from
one JIT or host do not predict another runtime or Unity player.

## Historical measurements

The [Linux ARM64 .NET 8](results/linux-arm64-net8.json) and
[.NET 10](results/linux-arm64-net10.json) records preserve original samples,
source hashes, and 26-case correctness results against upstream
`d7f0c8d934dc2721362c4c1690b33aa10acb955f`. They predate the startup-retry follow-up
and this simplification; they are not current benchmark or validation results.
