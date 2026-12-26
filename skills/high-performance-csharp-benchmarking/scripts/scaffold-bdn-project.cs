#!/usr/bin/env dotnet
// Scaffold an evidence-rich BenchmarkDotNet project.
// Usage: dotnet run <skill-dir>/scripts/scaffold-bdn-project.cs -- <output-dir> [options]
// Requires a .NET 10+ SDK (file-based apps). Run with --help for options.

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

return Scaffold.Run(args);

static class Scaffold
{
    // Newest stable BenchmarkDotNet and the newest runtime major it can launch. 0.15.8 throws
    // "GetRuntimeVersion not implemented for NotRecognized" on .NET 11 hosts; 0.16 previews run there.
    // Update these when BenchmarkDotNet ships a stable release for a newer runtime.
    const string StableBdnVersion = "0.15.8";
    const int StableBdnMaxRuntimeMajor = 10;
    const string NewRuntimeBdnVersion = "0.16.0-preview.2";
    const string BdnPackage = "BenchmarkDotNet";
    const string BdnWindowsPackage = "BenchmarkDotNet.Diagnostics.Windows";

    public static int Run(string[] args)
    {
        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            Console.Error.WriteLine(Options.Usage);
            return 2;
        }

        if (options.Help)
        {
            Console.WriteLine(Options.Usage);
            return 0;
        }

        try
        {
            return Execute(options);
        }
        catch (ScaffoldException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    static int Execute(Options options)
    {
        var root = Path.GetFullPath(options.Output!);
        var projectName = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(projectName))
            throw new ScaffoldException("Output must name a project directory.");

        var ns = options.Namespace ?? ToNamespace(projectName);
        var existingAncestor = NearestExistingDirectory(root);
        var gitRoot = FindGitRoot(existingAncestor);
        var projectPath = Path.Combine(root, $"{projectName}.csproj");

        var references = options.References.Select(r =>
        {
            var full = Path.GetFullPath(r);
            if (!File.Exists(full))
                throw new ScaffoldException($"Referenced project not found: {full}");
            return Path.GetRelativePath(root, full).Replace('\\', '/');
        }).ToList();

        string[] outputNames = [$"{projectName}.csproj", "Program.cs", "BenchmarkConfig.cs", "ExampleBenchmarks.cs", ".gitignore"];
        // All-or-nothing: refuse before creating any directory or provisional file if a target file exists.
        var clashes = outputNames.Select(f => Path.Combine(root, f)).Where(File.Exists).ToList();
        if (clashes.Count > 0 && !options.Force)
            throw new ScaffoldException($"Refusing to overwrite (pass --force): {string.Join(", ", clashes)}");

        var mutations = new MutationLog(MissingDirectoriesDeepestFirst(root));
        var committed = false;

        try
        {
            Directory.CreateDirectory(root);

            // Evaluate a provisional project with the exact intended name, directory and body-level
            // TargetFramework so MSBuildProjectName, MSBuildProjectDirectory and import order match final build.
            var probe = ProbeProvisionalProject(projectPath, options.TargetFramework, options.Force, mutations);

            var hasInheritedTfm = !string.IsNullOrEmpty(probe.TargetFramework) || !string.IsNullOrEmpty(probe.TargetFrameworks);
            var tfm = options.TargetFramework;
            if (tfm is null && !hasInheritedTfm)
            {
                tfm = DetectTargetFramework(existingAncestor, gitRoot);
                // Re-probe with the chosen TargetFramework in the project body so conditional CPM
                // and PackageVersion items match the exact final project evaluation.
                probe = ProbeProvisionalProject(projectPath, tfm, options.Force, mutations);
            }

            var effectiveTfm = tfm ?? (!string.IsNullOrEmpty(probe.TargetFramework) ? probe.TargetFramework : probe.TargetFrameworks);
            var innerTfms = tfm is null && string.IsNullOrEmpty(probe.TargetFramework)
                ? SplitTargetFrameworks(probe.TargetFrameworks)
                : [];
            var isMultiTargeted = innerTfms.Count > 0;

            var packages = new List<string> { BdnPackage };
            if (options.IncludeWindowsDiagnostics)
                packages.Add(BdnWindowsPackage);

            var clearInheritedTargetFrameworks = tfm is not null && !string.IsNullOrEmpty(probe.InheritedTargetFrameworks);
            var perTfmSpecs = new List<TfmPackageSpec>();
            var warnings = new List<string>();
            var packageMessages = new List<string>();

            if (isMultiTargeted)
            {
                foreach (var innerTfm in innerTfms)
                {
                    var innerProbe = ProbeExistingProject(projectPath, innerTfm);
                    var innerMajor = ParseMaxRuntimeMajor(innerTfm);
                    var desiredVer = options.BdnVersion
                        ?? (innerMajor > StableBdnMaxRuntimeMajor ? NewRuntimeBdnVersion : StableBdnVersion);

                    var localPins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var effectiveVer = desiredVer;

                    if (innerProbe.CentralPackageManagement)
                    {
                        var packagesSource = innerProbe.DirectoryPackagesPropsPath ?? "MSBuild";
                        foreach (var package in packages)
                        {
                            if (innerProbe.PackageVersions.TryGetValue(package, out var evaluatedVer) &&
                                !string.IsNullOrEmpty(evaluatedVer))
                            {
                                packageMessages.Add($"  Central package management ({innerTfm}): {package} {evaluatedVer} already pinned ({packagesSource})");
                                if (package == BdnPackage)
                                    effectiveVer = evaluatedVer;
                            }
                            else
                            {
                                localPins[package] = desiredVer;
                                packageMessages.Add($"  Central package management ({innerTfm}): added project-local PackageVersion {package} {desiredVer} (shared config untouched)");
                            }
                        }
                    }
                    else
                    {
                        packageMessages.Add($"  BenchmarkDotNet ({innerTfm}): {desiredVer}");
                    }

                    if (innerMajor > StableBdnMaxRuntimeMajor && effectiveVer.StartsWith("0.15.", StringComparison.Ordinal))
                        warnings.Add($"BenchmarkDotNet {effectiveVer} cannot launch .NET {innerMajor} ({innerTfm}) benchmarks by default.");

                    perTfmSpecs.Add(new TfmPackageSpec(innerTfm, innerProbe.CentralPackageManagement, desiredVer, localPins));
                }
            }
            else
            {
                var singleTfm = tfm ?? (!string.IsNullOrEmpty(probe.TargetFramework) ? probe.TargetFramework : innerTfms.FirstOrDefault() ?? "");
                var singleMajor = ParseMaxRuntimeMajor(singleTfm);
                var desiredVer = options.BdnVersion
                    ?? (singleMajor > StableBdnMaxRuntimeMajor ? NewRuntimeBdnVersion : StableBdnVersion);

                var localPins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var effectiveVer = desiredVer;

                if (probe.CentralPackageManagement)
                {
                    var packagesSource = probe.DirectoryPackagesPropsPath ?? "MSBuild";
                    foreach (var package in packages)
                    {
                        if (probe.PackageVersions.TryGetValue(package, out var evaluatedVer) &&
                            !string.IsNullOrEmpty(evaluatedVer))
                        {
                            packageMessages.Add($"  Central package management: {package} {evaluatedVer} already pinned ({packagesSource})");
                            if (package == BdnPackage)
                                effectiveVer = evaluatedVer;
                        }
                        else
                        {
                            localPins[package] = desiredVer;
                            packageMessages.Add($"  Central package management: added project-local PackageVersion {package} {desiredVer} (shared config untouched)");
                        }
                    }
                }
                else
                {
                    packageMessages.Add($"  BenchmarkDotNet: {desiredVer}");
                }

                if (singleMajor > StableBdnMaxRuntimeMajor && effectiveVer.StartsWith("0.15.", StringComparison.Ordinal))
                    warnings.Add($"BenchmarkDotNet {effectiveVer} cannot launch .NET {singleMajor} benchmarks by default.");

                perTfmSpecs.Add(new TfmPackageSpec(singleTfm, probe.CentralPackageManagement, desiredVer, localPins));
            }

            var utf8NoBom = new UTF8Encoding(false);
            var files = new Dictionary<string, string>
            {
                [$"{projectName}.csproj"] = ProjectFile(tfm, clearInheritedTargetFrameworks, probe, packages, isMultiTargeted, perTfmSpecs, references),
                ["Program.cs"] = ProgramFile(ns),
                ["BenchmarkConfig.cs"] = ConfigFile(ns),
                ["ExampleBenchmarks.cs"] = ExampleFile(ns),
                [".gitignore"] = "BenchmarkDotNet.Artifacts/\n",
            };

            foreach (var (name, content) in files)
            {
                var path = Path.Combine(root, name);
                var bytes = utf8NoBom.GetBytes(content.ReplaceLineEndings("\n"));
                mutations.WriteFile(path, bytes, allowOverwriteExisting: options.Force);
            }

            // Final verification: probe the actual generated project file (and every inner TFM when multi-targeted)
            // to confirm effective MSBuild policy and absence of duplicate PackageVersion pins.
            VerifyFinalEvaluation(projectPath, isMultiTargeted, perTfmSpecs, packages);

            committed = true;

            Console.WriteLine($"Created {projectPath}");
            Console.WriteLine(tfm is null
                ? $"  TargetFramework: inherited ({effectiveTfm}) from {probe.DirectoryBuildPropsPath ?? "MSBuild"}"
                : $"  TargetFramework: {tfm}");
            if (!string.IsNullOrEmpty(probe.DirectoryBuildPropsPath) && File.Exists(probe.DirectoryBuildPropsPath))
                Console.WriteLine($"  Inherits build policy from {probe.DirectoryBuildPropsPath}");

            foreach (var message in packageMessages)
                Console.WriteLine(message);

            foreach (var warning in warnings)
            {
                Console.WriteLine($"  warning: {warning}");
                Console.WriteLine($"           Use {NewRuntimeBdnVersion}+ or a CsProjCoreToolchain job (see references/benchmarkdotnet-workflow.md).");
            }

            var solution = options.NoSolution ? null : options.Solution ?? FindSolution(existingAncestor);
            if (solution is not null)
            {
                var solutionPath = Path.GetFullPath(solution);
                var solutionDir = Path.GetDirectoryName(solutionPath)!;
                // Referenced projects are normally in the solution already; re-adding them fails the whole command.
                var (code, output) = RunDotnet(solutionDir, "sln", solutionPath, "add", projectPath, "--include-references", "false");
                if (code != 0 && output.Contains("include-references", StringComparison.OrdinalIgnoreCase))
                    (code, output) = RunDotnet(solutionDir, "sln", solutionPath, "add", projectPath); // older SDKs
                Console.WriteLine(code == 0
                    ? $"  Added to solution {solution}"
                    : $"  warning: could not add to solution {solution}: {output.Trim()}");
            }

            Console.WriteLine();
            Console.WriteLine("Next:");
            if (isMultiTargeted && innerTfms.Count > 1)
            {
                foreach (var innerTfm in innerTfms)
                    Console.WriteLine($"  dotnet run -c Release -f {innerTfm} --project \"{projectPath}\" -- --filter \"*ExampleBenchmarks*\" --job short");
            }
            else
            {
                Console.WriteLine($"  dotnet run -c Release --project \"{projectPath}\" -- --filter \"*ExampleBenchmarks*\" --job short");
            }
            Console.WriteLine("Replace ExampleBenchmarks with domain benchmarks backed by correctness tests.");
            return 0;
        }
        finally
        {
            if (!committed)
            {
                var rollbackErrors = mutations.Rollback();
                foreach (var error in rollbackErrors)
                    Console.Error.WriteLine($"warning: rollback issue: {error}");
            }
        }
    }

    static void VerifyFinalEvaluation(string projectPath, bool isMultiTargeted, List<TfmPackageSpec> specs, List<string> packages)
    {
        var outerProbe = ProbeExistingProject(projectPath);
        if (string.IsNullOrEmpty(outerProbe.TargetFramework) && string.IsNullOrEmpty(outerProbe.TargetFrameworks))
            throw new ScaffoldException($"Final MSBuild evaluation of {projectPath} produced no TargetFramework or TargetFrameworks.");

        if (!isMultiTargeted)
        {
            if (!string.IsNullOrEmpty(outerProbe.TargetFramework) && !string.IsNullOrEmpty(outerProbe.TargetFrameworks))
                throw new ScaffoldException($"Final MSBuild evaluation of {projectPath} has both TargetFramework and TargetFrameworks set.");

            VerifySingleTfmEvaluation(projectPath, outerProbe, specs[0], packages);
            return;
        }

        foreach (var spec in specs)
        {
            var innerProbe = ProbeExistingProject(projectPath, spec.TargetFramework);
            VerifySingleTfmEvaluation(projectPath, innerProbe, spec, packages);
        }
    }

    static void VerifySingleTfmEvaluation(string projectPath, MsBuildProbe finalProbe, TfmPackageSpec spec, List<string> packages)
    {
        if (finalProbe.CentralPackageManagement != spec.CentralPackageManagement)
        {
            throw new ScaffoldException(
                $"Final MSBuild evaluation of {projectPath} ({spec.TargetFramework}) disagreed on ManagePackageVersionsCentrally " +
                $"(expected {spec.CentralPackageManagement}, evaluated {finalProbe.CentralPackageManagement}).");
        }

        if (spec.CentralPackageManagement)
        {
            foreach (var package in packages)
            {
                if (!finalProbe.PackageVersions.TryGetValue(package, out var ver) || string.IsNullOrEmpty(ver))
                {
                    throw new ScaffoldException(
                        $"Final MSBuild evaluation of {projectPath} ({spec.TargetFramework}) has no active PackageVersion for '{package}'.");
                }
                if (finalProbe.DuplicatePackageVersions.Contains(package))
                {
                    throw new ScaffoldException(
                        $"Final MSBuild evaluation of {projectPath} ({spec.TargetFramework}) produced duplicate PackageVersion items for '{package}'.");
                }
            }
        }
    }

    static string ProjectFile(
        string? tfm,
        bool clearInheritedTargetFrameworks,
        MsBuildProbe probe,
        List<string> packages,
        bool isMultiTargeted,
        List<TfmPackageSpec> specs,
        List<string> references)
    {
        var props = new StringBuilder();
        void PropIfUnset(string name, string existing, string value)
        {
            if (string.IsNullOrEmpty(existing))
                props.AppendLine($"    <{name}>{value}</{name}>");
        }

        props.AppendLine("    <OutputType>Exe</OutputType>");
        if (tfm is not null)
        {
            if (clearInheritedTargetFrameworks)
                props.AppendLine("    <TargetFrameworks />");
            props.AppendLine($"    <TargetFramework>{tfm}</TargetFramework>");
        }
        PropIfUnset("Nullable", probe.Nullable, "enable");
        PropIfUnset("ImplicitUsings", probe.ImplicitUsings, "enable");
        PropIfUnset("IsPackable", probe.IsPackable, "false");
        // Symbols let DisassemblyDiagnoser interleave source; Microsoft.NET.Sdk defaults DebugType to portable.
        PropIfUnset("DebugType", probe.DebugType, "portable");
        // Suppress analyzer false positives in strict repos (BDN requires public types, fixed-seed Random, etc.).
        props.AppendLine("    <NoWarn>$(NoWarn);CA1515;CA1822;CA5394;CS1591</NoWarn>");

        var itemGroups = new StringBuilder();
        var allCpm = specs.All(static s => s.CentralPackageManagement);
        var noneCpm = specs.All(static s => !s.CentralPackageManagement);

        if (!isMultiTargeted)
        {
            var spec = specs[0];
            itemGroups.AppendLine("  <ItemGroup>");
            foreach (var package in packages)
            {
                if (spec.CentralPackageManagement)
                {
                    if (spec.LocalPackageVersions.TryGetValue(package, out var localVer))
                        itemGroups.AppendLine($"    <PackageVersion Include=\"{package}\" Version=\"{localVer}\" />");
                    itemGroups.AppendLine($"    <PackageReference Include=\"{package}\" />");
                }
                else
                {
                    itemGroups.AppendLine($"    <PackageReference Include=\"{package}\" Version=\"{spec.DesiredVersion}\" />");
                }
            }
            foreach (var reference in references)
                itemGroups.AppendLine($"    <ProjectReference Include=\"{reference}\" />");
            itemGroups.AppendLine("  </ItemGroup>");
        }
        else if (allCpm)
        {
            itemGroups.AppendLine("  <ItemGroup>");
            foreach (var package in packages)
                itemGroups.AppendLine($"    <PackageReference Include=\"{package}\" />");
            foreach (var reference in references)
                itemGroups.AppendLine($"    <ProjectReference Include=\"{reference}\" />");
            itemGroups.AppendLine("  </ItemGroup>");

            foreach (var spec in specs)
            {
                if (spec.LocalPackageVersions.Count == 0)
                    continue;
                itemGroups.AppendLine();
                itemGroups.AppendLine($"  <ItemGroup Condition=\"'$(TargetFramework)' == '{spec.TargetFramework}'\">");
                foreach (var (package, localVer) in spec.LocalPackageVersions)
                    itemGroups.AppendLine($"    <PackageVersion Include=\"{package}\" Version=\"{localVer}\" />");
                itemGroups.AppendLine("  </ItemGroup>");
            }
        }
        else if (noneCpm && specs.Select(static s => s.DesiredVersion).Distinct(StringComparer.Ordinal).Count() == 1)
        {
            itemGroups.AppendLine("  <ItemGroup>");
            foreach (var package in packages)
                itemGroups.AppendLine($"    <PackageReference Include=\"{package}\" Version=\"{specs[0].DesiredVersion}\" />");
            foreach (var reference in references)
                itemGroups.AppendLine($"    <ProjectReference Include=\"{reference}\" />");
            itemGroups.AppendLine("  </ItemGroup>");
        }
        else
        {
            if (references.Count > 0)
            {
                itemGroups.AppendLine("  <ItemGroup>");
                foreach (var reference in references)
                    itemGroups.AppendLine($"    <ProjectReference Include=\"{reference}\" />");
                itemGroups.AppendLine("  </ItemGroup>");
                itemGroups.AppendLine();
            }

            for (int i = 0; i < specs.Count; i++)
            {
                var spec = specs[i];
                if (i > 0)
                    itemGroups.AppendLine();
                itemGroups.AppendLine($"  <ItemGroup Condition=\"'$(TargetFramework)' == '{spec.TargetFramework}'\">");
                foreach (var package in packages)
                {
                    if (spec.CentralPackageManagement)
                    {
                        if (spec.LocalPackageVersions.TryGetValue(package, out var localVer))
                            itemGroups.AppendLine($"    <PackageVersion Include=\"{package}\" Version=\"{localVer}\" />");
                        itemGroups.AppendLine($"    <PackageReference Include=\"{package}\" />");
                    }
                    else
                    {
                        itemGroups.AppendLine($"    <PackageReference Include=\"{package}\" Version=\"{spec.DesiredVersion}\" />");
                    }
                }
                itemGroups.AppendLine("  </ItemGroup>");
            }
        }

        return $"""
            <Project Sdk="Microsoft.NET.Sdk">

              <PropertyGroup>
            {props.ToString().TrimEnd()}
              </PropertyGroup>

            {itemGroups.ToString().TrimEnd()}

            </Project>

            """;
    }

    static string ProgramFile(string ns) => $$"""
        using System;
        using System.Linq;
        using BenchmarkDotNet.ConsoleArguments;
        using BenchmarkDotNet.ConsoleArguments.ListBenchmarks;
        using BenchmarkDotNet.Loggers;
        using BenchmarkDotNet.Running;

        namespace {{ns}};

        public static class Program
        {
            // Pass BenchmarkDotNet CLI options through, e.g. --filter, --job short, --statisticalTest 3%.
            // Set BDN_DISASM=1 for source-interleaved disassembly and diff exports on decision runs.
            public static int Main(string[] args)
            {
                ArgumentNullException.ThrowIfNull(args);
                var summaries = BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args).ToArray();
                if (summaries.Length == 0)
                    return IsValidInformationalCommand(args) ? 0 : 1;

                foreach (var summary in summaries)
                {
                    if (summary.HasCriticalValidationErrors ||
                        summary.Reports.Length == 0 ||
                        summary.Reports.Any(static r => !r.Success))
                    {
                        return 1;
                    }
                }

                return 0;
            }

            private static bool IsValidInformationalCommand(string[] args)
            {
                if (args.Length == 1 &&
                    (args[0].Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                     args[0].Equals("--version", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }

                var (isSuccess, _, options) = ConfigParser.Parse(args, NullLogger.Instance);
                return isSuccess &&
                       options is not null &&
                       (options.PrintInformation || options.ListBenchmarkCaseMode != ListBenchmarkCaseMode.Disabled);
            }
        }

        """;

    static string ConfigFile(string ns) => $$"""
        using System;
        using BenchmarkDotNet.Configs;
        using BenchmarkDotNet.Diagnosers;
        using BenchmarkDotNet.Exporters.Json;

        namespace {{ns}};

        /// <summary>
        /// Evidence bundle for each run: allocations and full JSON always; opt-in source-interleaved
        /// disassembly (with baseline diff) when BDN_DISASM=1, keeping --job dry, --job short and
        /// NativeAOT runs clean. Choose the job per run via CLI (--job short or default).
        /// </summary>
        public sealed class BenchmarkConfig : ManualConfig
        {
            public BenchmarkConfig()
            {
                AddDiagnoser(MemoryDiagnoser.Default);
                AddExporter(JsonExporter.Full);

                if (string.Equals(Environment.GetEnvironmentVariable("BDN_DISASM"), "1", StringComparison.Ordinal))
                {
                    AddDiagnoser(new DisassemblyDiagnoser(new DisassemblyDiagnoserConfig(
                        maxDepth: 3,
                        printSource: true,
                        exportGithubMarkdown: true,
                        exportCombinedDisassemblyReport: true,
                        exportDiff: true)));
                }
            }
        }

        """;

    static string ExampleFile(string ns) => $$"""
        using System;
        using System.Numerics;
        using BenchmarkDotNet.Attributes;

        namespace {{ns}};

        public enum InputShape
        {
            MixedWidths,
            MostlySmall,
        }

        // Report results per input shape: distributions can reverse the winner.
        [Config(typeof(BenchmarkConfig))]
        public class ExampleBenchmarks
        {
            private uint[] _values = Array.Empty<uint>();

            [Params(1_024, 65_536)]
            public int Count { get; set; }

            [Params(InputShape.MixedWidths, InputShape.MostlySmall)]
            public InputShape Shape { get; set; }

            [GlobalSetup]
            public void Setup()
            {
                var random = new Random(42);
                _values = new uint[Count];
                for (int i = 0; i < _values.Length; i++)
                {
                    _values[i] = Shape switch
                    {
                        InputShape.MostlySmall => random.Next(100) < 95
                            ? (uint)random.Next(0, 128)
                            : NextByByteWidth(random, random.Next(2, 6)),
                        _ => NextByByteWidth(random, random.Next(1, 6)),
                    };
                }
            }

            [Benchmark(Baseline = true)]
            public long BranchingVarintLength()
            {
                uint[] values = _values;
                long totalBytes = 0;
                for (int i = 0; i < values.Length; i++)
                {
                    uint v = values[i];
                    if (v < (1u << 7)) totalBytes += 1;
                    else if (v < (1u << 14)) totalBytes += 2;
                    else if (v < (1u << 21)) totalBytes += 3;
                    else if (v < (1u << 28)) totalBytes += 4;
                    else totalBytes += 5;
                }

                return totalBytes;
            }

            [Benchmark]
            public long BitMathVarintLength()
            {
                uint[] values = _values;
                long totalBytes = 0;
                for (int i = 0; i < values.Length; i++)
                {
                    totalBytes += (uint)(38 - BitOperations.LeadingZeroCount(values[i] | 1u)) / 7u;
                }

                return totalBytes;
            }

            private static uint NextByByteWidth(Random random, int width) => width switch
            {
                1 => (uint)random.Next(0, 1 << 7),
                2 => (uint)random.Next(1 << 7, 1 << 14),
                3 => (uint)random.Next(1 << 14, 1 << 21),
                4 => (uint)random.Next(1 << 21, 1 << 28),
                _ => (uint)random.NextInt64(1L << 28, 1L << 32),
            };
        }

        """;

    static MsBuildProbe ProbeProvisionalProject(string projectPath, string? bodyTfm, bool allowOverwriteExisting, MutationLog mutations)
    {
        var tfmLines = string.IsNullOrEmpty(bodyTfm)
            ? ""
            : $"\n    <TargetFrameworks />\n    <TargetFramework>{bodyTfm}</TargetFramework>";
        var probeContent = $"""
            <Project>
              <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
              <PropertyGroup>
                <_ScaffoldNullable>$(Nullable)</_ScaffoldNullable>
                <_ScaffoldImplicitUsings>$(ImplicitUsings)</_ScaffoldImplicitUsings>
                <_ScaffoldIsPackable>$(IsPackable)</_ScaffoldIsPackable>
                <_ScaffoldDebugType>$(DebugType)</_ScaffoldDebugType>
                <_ScaffoldInheritedTargetFrameworks>$(TargetFrameworks)</_ScaffoldInheritedTargetFrameworks>
                <OutputType>Exe</OutputType>{tfmLines}
              </PropertyGroup>
              <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
            </Project>
            """;

        mutations.WriteFile(projectPath, new UTF8Encoding(false).GetBytes(probeContent), allowOverwriteExisting);
        return ProbeExistingProject(projectPath);
    }

    static MsBuildProbe ProbeExistingProject(string projectPath, string? innerTargetFramework = null)
    {
        var probeDirectory = Path.GetDirectoryName(projectPath)!;
        var args = new List<string>
        {
            "msbuild",
            projectPath,
            "-nologo",
            "-p:Configuration=Release",
        };
        if (!string.IsNullOrEmpty(innerTargetFramework))
            args.Add($"-p:TargetFramework={innerTargetFramework}");

        args.Add("-getProperty:TargetFramework,TargetFrameworks,_ScaffoldInheritedTargetFrameworks,ManagePackageVersionsCentrally,_ScaffoldNullable,_ScaffoldImplicitUsings,_ScaffoldIsPackable,_ScaffoldDebugType,DirectoryPackagesPropsPath,DirectoryBuildPropsPath");
        args.Add("-getItem:PackageVersion");

        var (code, stdout, stderr) = RunDotnetStreams(probeDirectory, [.. args]);

        if (code != 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            throw new ScaffoldException($"MSBuild evaluation failed for {projectPath}: {detail.Trim()}");
        }

        var jsonStart = stdout.IndexOf('{');
        if (jsonStart < 0)
            throw new ScaffoldException($"Unexpected MSBuild probe output: {stdout.Trim()}");

        using var doc = JsonDocument.Parse(stdout[jsonStart..]);
        var props = doc.RootElement.GetProperty("Properties");
        string GetProp(string name) => props.TryGetProperty(name, out var v) ? (v.GetString() ?? "").Trim() : "";

        var packageVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var duplicates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (doc.RootElement.TryGetProperty("Items", out var items) &&
            items.TryGetProperty("PackageVersion", out var pvArray) &&
            pvArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in pvArray.EnumerateArray())
            {
                var id = item.TryGetProperty("Identity", out var idEl) ? idEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(id))
                    continue;
                var ver = item.TryGetProperty("Version", out var verEl) ? (verEl.GetString() ?? "").Trim() : "";
                if (!packageVersions.TryAdd(id, ver))
                    duplicates.Add(id);
            }
        }

        var dirBuildProps = GetProp("DirectoryBuildPropsPath");
        var dirPackagesProps = GetProp("DirectoryPackagesPropsPath");
        return new MsBuildProbe(
            TargetFramework: GetProp("TargetFramework"),
            TargetFrameworks: GetProp("TargetFrameworks"),
            InheritedTargetFrameworks: GetProp("_ScaffoldInheritedTargetFrameworks"),
            CentralPackageManagement: string.Equals(GetProp("ManagePackageVersionsCentrally"), "true", StringComparison.OrdinalIgnoreCase),
            Nullable: GetProp("_ScaffoldNullable"),
            ImplicitUsings: GetProp("_ScaffoldImplicitUsings"),
            IsPackable: GetProp("_ScaffoldIsPackable"),
            DebugType: GetProp("_ScaffoldDebugType"),
            DirectoryBuildPropsPath: string.IsNullOrEmpty(dirBuildProps) || !File.Exists(dirBuildProps) ? null : Path.GetFullPath(dirBuildProps),
            DirectoryPackagesPropsPath: string.IsNullOrEmpty(dirPackagesProps) || !File.Exists(dirPackagesProps) ? null : Path.GetFullPath(dirPackagesProps),
            PackageVersions: packageVersions,
            DuplicatePackageVersions: duplicates);
    }

    static List<string> SplitTargetFrameworks(string targetFrameworks) =>
        targetFrameworks
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    static int ParseMaxRuntimeMajor(string tfm) =>
        Regex.Matches(tfm, @"net(\d+)\.\d")
            .Select(m => int.Parse(m.Groups[1].Value))
            .DefaultIfEmpty(0)
            .Max();

    static string DetectTargetFramework(string workingDirectory, string? gitRoot)
    {
        if (FindUpwards(workingDirectory, "global.json", gitRoot) is null)
        {
            // No pin: prefer the newest stable SDK over an installed preview.
            var (listCode, list) = RunDotnet(workingDirectory, "--list-sdks");
            var stable = Regex.Matches(list, @"^(\d+)\.\d+\.\d+ ", RegexOptions.Multiline)
                .Select(m => int.Parse(m.Groups[1].Value))
                .DefaultIfEmpty(0)
                .Max();
            if (listCode == 0 && stable > 0)
                return $"net{stable}.0";
        }

        // `dotnet --version` honours global.json, so this matches the SDK the repo pins.
        var (code, output) = RunDotnet(workingDirectory, "--version");
        var match = Regex.Match(output, @"^(\d+)\.");
        if (code != 0 || !match.Success)
            throw new ScaffoldException($"Could not detect the SDK version (pass --target-framework): {output.Trim()}");
        return $"net{match.Groups[1].Value}.0";
    }

    static List<string> MissingDirectoriesDeepestFirst(string path)
    {
        var missing = new List<string>();
        for (var dir = new DirectoryInfo(path); dir is not null && !dir.Exists; dir = dir.Parent)
            missing.Add(dir.FullName);
        return missing;
    }

    static string? FindGitRoot(string start)
    {
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            if (Path.Exists(Path.Combine(dir.FullName, ".git")))
                return dir.FullName;
        }

        return null;
    }

    static string? FindSolution(string start)
    {
        var root = FindGitRoot(start);
        if (root is null)
        {
            return null; // Outside Git, only an explicit --solution can establish ownership.
        }

        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            var solutions = dir.GetFiles("*.sln").Concat(dir.GetFiles("*.slnx")).ToList();
            if (solutions.Count == 1)
            {
                return solutions[0].FullName;
            }
            if (solutions.Count > 1)
            {
                Console.WriteLine($"  Several solutions in {dir.FullName}; pass --solution to choose one.");
                return null;
            }
            if (string.Equals(dir.FullName, root, pathComparison))
            {
                break;
            }
        }

        return null;
    }

    static string? FindUpwards(string start, string fileName, string? stopAt = null)
    {
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normalizedStop = stopAt?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, fileName);
            if (File.Exists(candidate))
                return candidate;

            if (normalizedStop is not null &&
                string.Equals(dir.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), normalizedStop, pathComparison))
            {
                break;
            }
        }

        return null;
    }

    static string NearestExistingDirectory(string path)
    {
        var dir = new DirectoryInfo(path);
        while (!dir.Exists)
            dir = dir.Parent ?? throw new ScaffoldException($"No existing ancestor for {path}");
        return dir.FullName;
    }

    static string ToNamespace(string name)
    {
        var parts = name.Split('.', StringSplitOptions.RemoveEmptyEntries).Select(part =>
        {
            var cleaned = Regex.Replace(part, @"[^\p{L}\p{Nd}_]", "_");
            return cleaned.Length > 0 && char.IsDigit(cleaned[0]) ? "_" + cleaned : cleaned;
        });
        var ns = string.Join('.', parts);
        return ns.Length == 0 ? "Benchmarks" : ns;
    }

    static (int Code, string Output) RunDotnet(string workingDirectory, params string[] arguments)
    {
        var (code, stdout, stderr) = RunDotnetStreams(workingDirectory, arguments);
        return (code, stdout + stderr);
    }

    static (int Code, string Stdout, string Stderr) RunDotnetStreams(string workingDirectory, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new ScaffoldException("Could not start dotnet");
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout, stderr.Result);
    }
}

/// <summary>
/// Tracks only files actually written by this scaffold invocation, uses exclusive creation for new
/// files, verifies byte-level ownership before updating or rolling back, and surfaces rollback issues.
/// </summary>
sealed class MutationLog(List<string> createdDirectoriesDeepestFirst)
{
    readonly Dictionary<string, FileMutation> _byPath = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    readonly List<FileMutation> _order = [];

    public void WriteFile(string path, byte[] newBytes, bool allowOverwriteExisting)
    {
        var fullPath = Path.GetFullPath(path);
        if (_byPath.TryGetValue(fullPath, out var existing))
        {
            EnsureOwned(existing);
            AtomicReplace(fullPath, newBytes);
            existing.LastWrittenBytes = newBytes;
            return;
        }

        if (!allowOverwriteExisting)
        {
            CreateNewExclusive(fullPath, newBytes);
            Record(new FileMutation(fullPath, OriginalBytes: null, LastWrittenBytes: newBytes));
            return;
        }

        if (!File.Exists(fullPath))
        {
            CreateNewExclusive(fullPath, newBytes);
            Record(new FileMutation(fullPath, OriginalBytes: null, LastWrittenBytes: newBytes));
            return;
        }

        var original = File.ReadAllBytes(fullPath);
        AtomicReplace(fullPath, newBytes);
        Record(new FileMutation(fullPath, OriginalBytes: original, LastWrittenBytes: newBytes));
    }

    public List<string> Rollback()
    {
        var errors = new List<string>();
        for (int i = _order.Count - 1; i >= 0; i--)
        {
            var m = _order[i];
            try
            {
                if (!File.Exists(m.Path))
                {
                    if (m.OriginalBytes is not null)
                        errors.Add($"Skipped rollback of {m.Path}: file was deleted externally.");
                    continue;
                }

                var current = File.ReadAllBytes(m.Path);
                if (!current.AsSpan().SequenceEqual(m.LastWrittenBytes))
                {
                    errors.Add($"Skipped rollback of {m.Path}: file was modified externally.");
                    continue;
                }

                if (m.OriginalBytes is null)
                {
                    File.Delete(m.Path);
                }
                else
                {
                    AtomicReplace(m.Path, m.OriginalBytes);
                }
            }
            catch (Exception ex)
            {
                errors.Add($"Failed to roll back {m.Path}: {ex.Message}");
            }
        }

        foreach (var dir in createdDirectoriesDeepestFirst)
        {
            try
            {
                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir);
            }
            catch (Exception ex)
            {
                errors.Add($"Failed to remove empty directory {dir}: {ex.Message}");
            }
        }

        return errors;
    }

    void Record(FileMutation mutation)
    {
        _byPath[mutation.Path] = mutation;
        _order.Add(mutation);
    }

    static void EnsureOwned(FileMutation mutation)
    {
        if (!File.Exists(mutation.Path))
            throw new ScaffoldException($"Aborting: {mutation.Path} was deleted externally during scaffolding.");
        var current = File.ReadAllBytes(mutation.Path);
        if (!current.AsSpan().SequenceEqual(mutation.LastWrittenBytes))
            throw new ScaffoldException($"Aborting: {mutation.Path} was modified externally during scaffolding.");
    }

    static void CreateNewExclusive(string fullPath, byte[] bytes)
    {
        try
        {
            using var fs = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            fs.Write(bytes);
        }
        catch (IOException) when (File.Exists(fullPath))
        {
            throw new ScaffoldException($"Refusing to overwrite {fullPath}: file appeared concurrently (pass --force).");
        }
    }

    static void AtomicReplace(string fullPath, byte[] bytes)
    {
        var tempPath = Path.Combine(
            Path.GetDirectoryName(fullPath)!,
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    sealed class FileMutation(string path, byte[]? OriginalBytes, byte[] LastWrittenBytes)
    {
        public string Path { get; } = path;
        public byte[]? OriginalBytes { get; } = OriginalBytes;
        public byte[] LastWrittenBytes { get; set; } = LastWrittenBytes;
    }
}

sealed record TfmPackageSpec(
    string TargetFramework,
    bool CentralPackageManagement,
    string DesiredVersion,
    Dictionary<string, string> LocalPackageVersions);

sealed record MsBuildProbe(
    string TargetFramework,
    string TargetFrameworks,
    string InheritedTargetFrameworks,
    bool CentralPackageManagement,
    string Nullable,
    string ImplicitUsings,
    string IsPackable,
    string DebugType,
    string? DirectoryBuildPropsPath,
    string? DirectoryPackagesPropsPath,
    Dictionary<string, string> PackageVersions,
    HashSet<string> DuplicatePackageVersions);

sealed class Options
{
    public const string Usage = """
        Usage: dotnet run scaffold-bdn-project.cs -- <output-dir> [options]

        Requires a .NET 10+ SDK to launch this file-based app. If the target repo pins an
        older SDK in global.json, invoke this command from outside that directory (such as
        the skill directory) with explicit paths for <output-dir> and --reference.

          <output-dir>                   Project directory; its name becomes the project name.
          --namespace <ns>               Root namespace (default: derived from the directory name).
          --target-framework <tfm>       Target framework (default: inherited from MSBuild/Directory.Build.props,
                                         else net<major>.0 of the SDK pinned by global.json, else of the
                                         newest stable SDK installed).
          --bdn-version <version>        BenchmarkDotNet version (default: newest stable that can run the
                                         target runtime). Under central package management it is only used
                                         when no active PackageVersion exists yet, emitted as a project-local
                                         PackageVersion so shared Directory.Packages.props is never modified.
          --reference <csproj>           Add a ProjectReference to the code under test (repeatable).
          --solution <sln|slnx>          Add the project to this solution.
          --no-solution                  Do not add the project to any solution. By default the nearest
                                         single .sln/.slnx up to the repository root is used.
          --include-windows-diagnostics  Add BenchmarkDotNet.Diagnostics.Windows (hardware counters, ETW).
          --force                        Overwrite generated files.
        """;

    public string? Output { get; private set; }
    public string? Namespace { get; private set; }
    public string? TargetFramework { get; private set; }
    public string? BdnVersion { get; private set; }
    public List<string> References { get; } = [];
    public string? Solution { get; private set; }
    public bool NoSolution { get; private set; }
    public bool IncludeWindowsDiagnostics { get; private set; }
    public bool Force { get; private set; }
    public bool Help { get; private set; }

    public static Options Parse(string[] args)
    {
        var options = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            switch (args[i])
            {
                case "-h" or "--help": options.Help = true; break;
                case "--namespace": options.Namespace = Value(); break;
                case "--target-framework": options.TargetFramework = Value(); break;
                case "--bdn-version": options.BdnVersion = Value(); break;
                case "--reference": options.References.Add(Value()); break;
                case "--solution": options.Solution = Value(); break;
                case "--no-solution": options.NoSolution = true; break;
                case "--include-windows-diagnostics": options.IncludeWindowsDiagnostics = true; break;
                case "--force": options.Force = true; break;
                case var a when a.StartsWith('-'): throw new ArgumentException($"Unknown option {a}");
                case var a when options.Output is null: options.Output = a; break;
                default: throw new ArgumentException($"Unexpected argument {args[i]}");
            }
        }

        if (options.Output is null && !options.Help)
            throw new ArgumentException("Missing <output-dir>");
        if (options.Solution is not null && options.NoSolution)
            throw new ArgumentException("--solution and --no-solution are mutually exclusive");
        return options;
    }
}

sealed class ScaffoldException(string message) : Exception(message);
