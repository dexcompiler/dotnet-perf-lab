# BenchmarkDotNet Workflow

## Harness Requirements

Use BenchmarkDotNet as a reproducible evidence generator:

- Deterministic input: fixed seeds or checked-in traces. Build inputs in `[GlobalSetup]`; feed realistic cases with `[Params]`/`[ParamsSource]`/`[ArgumentsSource]`.
- Keep setup, parsing, data allocation and verification out of measured methods unless they are the work being measured.
- Return a value or write to a consumed buffer so the JIT cannot remove the work. For `void` methods or multiple scalar/reference outputs, pass values into a `private readonly Consumer _consumer = new();` field via `_consumer.Consume(...)`. For `ref struct` or `Span<T>` results (which cannot be returned from `[Benchmark]` or passed directly to `Consumer.Consume<T>`), return an observable scalar derived from the result (for example length, checksum or a selected element) or consume individual elements via `_consumer.Consume(...)`. For lazy `IEnumerable<T>` sequences, call `sequence.Consume(_consumer)` (`using BenchmarkDotNet.Engines;`) or iterate explicitly and consume each element—calling `_consumer.Consume(sequence)` only consumes the enumerable reference without evaluating the iterator.
- Set `OperationsPerInvoke` when a benchmark method loops over N logical operations.
- Benchmark classes must be `public` and not `sealed`; benchmark methods must be `public`.
- Do not use `[IterationSetup]`/`[IterationCleanup]` for microbenchmarks: they force one invocation per iteration, so timer resolution and harness overhead dominate. Use them only for operations of roughly 100 ms or more; otherwise restructure. For mutating operations (in-place sort, decode, pool/collection updates), do **not** wrap around a fixed array of `N` pre-built inputs—when `InvokeCount > N`, later invocations silently run on already-mutated data. Instead, copy from an immutable template into a scratch buffer inside both baseline and candidate, or batch enough copies per invocation that an iteration exceeds ~100 ms before resetting in `[IterationSetup]`.

Evidence config (what the scaffold generates):

```csharp
using System;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Exporters.Json;

public sealed class BenchmarkConfig : ManualConfig
{
    public BenchmarkConfig()
    {
        AddDiagnoser(MemoryDiagnoser.Default);
        AddExporter(JsonExporter.Full);

        // Opt-in disassembly keeps --job dry, --job short and NativeAOT runs clean.
        if (string.Equals(Environment.GetEnvironmentVariable("BDN_DISASM"), "1", StringComparison.Ordinal))
        {
            AddDiagnoser(new DisassemblyDiagnoser(new DisassemblyDiagnoserConfig(
                maxDepth: 3,
                printSource: true,
                exportGithubMarkdown: true,
                exportCombinedDisassemblyReport: true,
                exportDiff: true)));   // baseline-vs-candidate asm diff
        }
    }
}
```

Keep the job out of the config and choose it per run, so feedback and decision runs use the same code:

```bash
dotnet run -c Release -- --filter "*Parser*" --job short                              # feedback loop
BDN_DISASM=1 dotnet run -c Release -- --filter "*Parser*" --launchCount 3 --statisticalTest 3%  # decision run
dotnet run -c Release -- --filter "*Parser*" --job dry                                # smoke test: does it run?
```

In PowerShell, set `$env:BDN_DISASM = "1"` before the decision run (or use BenchmarkDotNet's built-in `--disasm --disasmDepth 3 --disasmDiff`). When a repository defines named profiles (for example quick/decisive), use those instead.

## Async and Concurrent Benchmarks

- **Async kernels:** Return `Task` or `ValueTask` directly from `[Benchmark]` rather than blocking with `.GetAwaiter().GetResult()` (which measures a different code path and can deadlock under a `SynchronizationContext`). Account for async state-machine and `Task` allocation overhead when comparing synchronous vs. asynchronous or `ValueTask` fast paths.
- **Multi-threaded / contention kernels:** Avoid spawning `Task.Run` inside `[Benchmark]`, which measures ThreadPool dispatch jitter instead of contention. Pre-spawn worker threads in `[GlobalSetup]` synchronized with a `Barrier` (setting `OperationsPerInvoke` to total completed work), or switch to a bounded multi-threaded replay harness when scheduling, queueing or lock contention is the primary question.

## Runtime Selection

- Without `--runtimes`, BenchmarkDotNet benchmarks the host runtime. `--runtimes net10.0 net11.0` compares runtimes (the first is the baseline); `nativeaot10.0` (etc.) builds a NativeAOT job. Report JIT and NativeAOT results separately: they are different deployments.
- **BenchmarkDotNet may not recognize a runtime newer than its release.** For example, 0.15.8 on a .NET 11 host fails with `NotImplementedException: GetRuntimeVersion not implemented for NotRecognized` before any benchmark runs. Preferred fix: a BenchmarkDotNet version that supports the runtime (0.16 previews run .NET 11). If the repository pins an older version, add a job with an explicit toolchain, and record in the results that the runtime moniker is only a compatibility token:

```csharp
using BenchmarkDotNet.Environments;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Toolchains.CsProj;
using BenchmarkDotNet.Toolchains.DotNetCli;

AddJob(Job.Default
    .WithRuntime(CoreRuntime.Core10_0)   // recognized token only; the toolchain decides the TFM
    .WithToolchain(CsProjCoreToolchain.From(new NetCoreAppSettings(
        targetFrameworkMoniker: "net11.0", runtimeFrameworkVersion: null, name: ".NET 11"))));
```

  Verify the `// Runtime=` line in the output shows the intended runtime.

## JIT Modes: Warm, Cold, PGO

- Default jobs measure **warm, steady-state** code after tiering and Dynamic PGO. That is the right question for long-running hot loops, not for startup or rarely called paths.
- Measure **cold/first-call** cost separately with `RunStrategy.ColdStart` (several launches, zero warmup). Keep tiering/ReadyToRun settings matching production and record them.
- **Dynamic PGO** (default since .NET 8) specializes for observed types and branch biases. A benchmark that shows one implementation at an interface call site gets guarded devirtualization that production code seeing several implementations may not. Model production polymorphism in the benchmark, and when the claim depends on PGO, compare `--envVars DOTNET_TieredPGO:0`.
- Other environment knobs worth recording or varying: `DOTNET_TieredCompilation`, `DOTNET_ReadyToRun`, `DOTNET_gcServer`, `DOTNET_GCgen0size`. Use `--envVars KEY:value` or `Job.WithEnvironmentVariable`.

## Layout and Noise Controls

- `--launchCount` defaults to `1`, so `--statisticalTest` only tests within-process variance and misses 3–8% cross-launch shifts from JIT code alignment and ASLR (pseudoreplication). For small claims (`<= 5–10%`), pair `--statisticalTest` with `--launchCount 3` (or higher) and `--memoryRandomization`.
- `--memoryRandomization` randomizes allocation alignment between iterations; use it when results look bimodal or sensitive to alignment.
- `--affinity` pins the benchmark process for deeper investigation; first make the benchmark valid. On hybrid P-core/E-core CPUs (modern Intel and Apple Silicon), OS scheduling across heterogeneous cores causes bimodal timings—pin to performance cores or verify core placement before trusting small deltas.
- BenchmarkDotNet switches Windows to the High Performance power plan by default; still avoid decisive runs on battery, thermally throttled hosts, noisy VMs, or directories actively scanned by real-time antivirus/Windows Defender (which stalls BDN's dynamic child builds).

## Hardware Counters and Profilers

- BenchmarkDotNet's `[HardwareCounters(...)]` and `--counters` work **only on Windows**, through ETW, with `BenchmarkDotNet.Diagnostics.Windows` referenced and an elevated process. They usually fail or lie under Hyper-V guests, WSL, containers, CI runners and cloud VMs.
- On Linux, use `perf stat -e branches,branch-misses,cache-misses,instructions` against the benchmark process, or BenchmarkDotNet's `[PerfCollectProfiler]` attribute (config-only; not a `--profiler` value).
- Cross-platform tracing: `EventPipeProfiler` (`--profiler EP`) produces a `.nettrace` for PerfView/Visual Studio/speedscope. Windows: `--profiler ETW` (also requires `BenchmarkDotNet.Diagnostics.Windows` and elevation).
- When counters are unavailable, rely on distribution-sensitive timings, disassembly and profiler output, and say which evidence is missing.

## Quick Checks Without BenchmarkDotNet

- **JIT disassembly** on a release runtime (.NET 7+): `DOTNET_JitDisasm="Type:Method"` (wildcards allowed), `DOTNET_JitDisasmSummary=1` to list every jitted method and its tier, `DOTNET_JitStdOutFile=path` to capture output. Read the Tier1 / FullOpts version, not Tier0.
- **Runtime counters:** `dotnet-counters monitor -p <pid>` for allocation rate, GC counts, thread-pool queue length, lock contention.
- **Traces and heaps:** `dotnet-trace collect`, `dotnet-gcdump`.

Use these checks to form a hypothesis. For a kernel claim, confirm it with the benchmark evidence config. For application behavior under load, use a controlled replay as described in [application profiling](application-profiling.md).

## Comparing Runs

- In-run: mark the baseline with `[Benchmark(Baseline = true)]` and add `--statisticalTest <threshold>` (Mann–Whitney U) so the table says whether each difference is significant at the threshold you declared beforehand.
- Across commits or machines: keep both `*-report-full.json` sets and compare them with a tool such as the `ResultsComparer` in the dotnet/performance repository (`--threshold`), rather than eyeballing means.
- Use the asm diff export to confirm the change you intended is the change the JIT made.

## Artifact Bundle

For each decision (and for AI-assisted loops), keep together:

- Benchmark source, commit and exact command.
- Full result table (not only the mean), allocation and GC columns.
- `*-report-full.json`, disassembly markdown/diff.
- Counter or profiler output when available, or a note that it was unavailable and why.
- CPU model, core count, OS, runtime, TFM, JIT/PGO/tiering mode, process architecture, power mode, virtualization/container status.
- Correctness tests and their output.
- Constraints: portability, no-unsafe policy, target ISA, NativeAOT, ARM64, cloud variance.

## CI Model

Do not fail ordinary CI on small timing deltas. Prefer:

- Correctness tests as hard gates.
- `--job dry` runs so benchmarks cannot silently rot. Ensure `Program.Main` inspects returned `Summary` objects and returns a non-zero exit code on `HasCriticalValidationErrors`, empty reports or `!report.Success` (BenchmarkDotNet's default `void Main` exits `0` even on failures).
- Allocation regressions as hard or near-hard gates when an allocation budget exists (allocation counts are far less noisy than time).
- Benchmark artifacts uploaded for review.
- Scheduled or manual performance jobs on stable, dedicated runners.
- Threshold alerts only after enough baseline history exists to know the noise floor.
