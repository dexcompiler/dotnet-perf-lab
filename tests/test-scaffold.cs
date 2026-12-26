#!/usr/bin/env dotnet
// Regression test suite for skills/high-performance-csharp-benchmarking/scripts/scaffold-bdn-project.cs.
// Usage: dotnet run tests/test-scaffold.cs

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

return Runner.Run();

static class Runner
{
    static readonly string RepoRoot = FindRepoRoot();
    static readonly string ScaffoldScript = Path.Combine(
        RepoRoot,
        "skills", "high-performance-csharp-benchmarking", "scripts", "scaffold-bdn-project.cs");
    static readonly string SkillDir = Path.Combine(
        RepoRoot,
        "skills", "high-performance-csharp-benchmarking");

    public static int Run()
    {
        if (!File.Exists(ScaffoldScript))
        {
            Console.Error.WriteLine($"Scaffold script not found: {ScaffoldScript}");
            return 1;
        }

        var tempRoot = Path.Combine(Path.GetTempPath(), $"dotnet-perf-lab-scaffold-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var passed = 0;

        try
        {
            RunTest("Strict repo + CPM preserves shared Directory.Packages.props byte-for-byte", () => TestStrictRepoAndCpmIsolation(tempRoot));
            passed++;

            RunTest("Conditional ManagePackageVersionsCentrally (no NU1008)", () => TestConditionalCpm(tempRoot));
            passed++;

            RunTest("PackageVersion Update without Include (no NU1010)", () => TestUpdateOnlyPackageVersion(tempRoot));
            passed++;

            RunTest("GetPathOfFileAbove local-first resolution (no NETSDK1241)", () => TestGetPathOfFileAbove(tempRoot));
            passed++;

            RunTest("Compound conditional Import skipped (no NETSDK1241)", () => TestCompoundConditionalImport(tempRoot));
            passed++;

            RunTest("Multiline and UTF-16 Directory.Packages.props stay untouched and build cleanly", () => TestMultilineAndUtf16PackagesProps(tempRoot));
            passed++;

            RunTest("Inactive TFM-scoped PackageVersion preserves central pin when active and avoids NU1010/NU1506", () => TestInactiveConditionalPackageVersion(tempRoot));
            passed++;

            RunTest("Static Import and ImportGroup conditional pins preserve sibling projects (no NU1506)", () => TestImportedAndImportGroupConditionalPins(tempRoot));
            passed++;

            RunTest("Property-based same-TFM project-specific pin preserves sibling projects (no NU1506)", () => TestProjectSpecificSameTfmPin(tempRoot));
            passed++;

            RunTest("Multi-targeted repository handles inherited TFMs and explicit --target-framework overrides", () => TestMultiTargetedRepository(tempRoot));
            passed++;

            RunTest("Rollback preserves externally created files and restores --force snapshots", () => TestRollbackPreservesExternalFiles(tempRoot));
            passed++;

            RunTest("Probe uses intended project name and directory (MSBuildProjectName, no NETSDK1241)", () => TestProbeProjectIdentity(tempRoot));
            passed++;

            RunTest("Explicit --target-framework evaluates in project body, not as global property (no NU1015)", () => TestExplicitTfmEvaluationOrder(tempRoot));
            passed++;

            RunTest("Directory.Packages.props outside Git root is never modified", () => TestSharedConfigOutsideGitUntouched(tempRoot));
            passed++;

            RunTest("Older SDK global.json invoked from outside repo", () => TestOlderSdkGlobalJson(tempRoot));
            passed++;

            RunTest("Generated runner exit codes, BDN_DISASM=1, failure and lazy IEnumerable", () => TestRunnerAndBenchmarks(tempRoot));
            passed++;

            Console.WriteLine($"\nALL {passed} REGRESSION TESTS PASSED.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"\nTEST FAILURE: {ex.Message}");
            return 1;
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    static void RunTest(string name, Action test)
    {
        Console.WriteLine($"=== {name} ===");
        test();
        Console.WriteLine($"  PASS: {name}");
    }

    static void TestStrictRepoAndCpmIsolation(string tempRoot)
    {
        var repo = CreateGitRepo(tempRoot, "strict_repo");
        var perfDir = Path.Combine(repo, "perf");
        Directory.CreateDirectory(perfDir);

        WriteText(Path.Combine(repo, "Directory.Build.props"), """
            <Project>
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                <AnalysisMode>All</AnalysisMode>
                <GenerateDocumentationFile>true</GenerateDocumentationFile>
                <ImplicitUsings>disable</ImplicitUsings>
              </PropertyGroup>
              <PropertyGroup Condition="'$(Configuration)' == 'Debug'">
                <TargetFramework>net8.0</TargetFramework>
                <Optimize>false</Optimize>
              </PropertyGroup>
            </Project>
            """);

        WriteText(Path.Combine(perfDir, "Directory.Build.props"), """
            <Project>
              <Import Project="$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))" />
              <PropertyGroup>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);

        var pkgPath = Path.Combine(repo, "Directory.Packages.props");
        var pkgCrlf =
            "<Project>\r\n" +
            "  <!--\r\n" +
            "    <PackageVersion Include=\"BenchmarkDotNet\" Version=\"0.13.0\" />\r\n" +
            "  -->\r\n" +
            "  <ItemGroup />\r\n" +
            "  <ItemGroup Condition=\"'$(TargetFramework)' == 'net8.0'\">\r\n" +
            "    <PackageVersion Include=\"Alpha\" Version=\"1.0.0\" />\r\n" +
            "  </ItemGroup>\r\n" +
            "  <ItemGroup>\r\n" +
            "    <PackageVersion Include=\"Aardvark\" Version=\"1.0.0\" />\r\n" +
            "  </ItemGroup>\r\n" +
            "</Project>\r\n";
        File.WriteAllText(pkgPath, pkgCrlf, new UTF8Encoding(false));
        var pkgBytesBefore = File.ReadAllBytes(pkgPath);

        var benchDir = Path.Combine(perfDir, "Strict.Benchmarks");
        RunScaffoldOk(benchDir, "--no-solution");

        Assert(File.ReadAllBytes(pkgPath).SequenceEqual(pkgBytesBefore),
            "Shared Directory.Packages.props remained byte-for-byte untouched");

        var csprojPath = Path.Combine(benchDir, "Strict.Benchmarks.csproj");
        var csproj = File.ReadAllText(csprojPath);
        Assert(csproj.Contains("<PackageVersion Include=\"BenchmarkDotNet\" Version=\"0.15.8\" />", StringComparison.Ordinal),
            "Emitted project-local PackageVersion for missing CPM pin");
        Assert(csproj.Contains("<PackageReference Include=\"BenchmarkDotNet\" />", StringComparison.Ordinal),
            "Emitted versionless PackageReference under CPM");
        Assert(!csproj.Contains("<TargetFramework>", StringComparison.Ordinal),
            "TargetFramework inherited from Directory.Build.props");
        Assert(!csproj.Contains("<Optimize>", StringComparison.Ordinal),
            "Optimize not forced unconditionally");

        RunDotnetOk(benchDir, "build", csprojPath, "-c", "Release");
    }

    static void TestConditionalCpm(string tempRoot)
    {
        var repo = CreateGitRepo(tempRoot, "cond_cpm");
        var pkgPath = Path.Combine(repo, "Directory.Packages.props");
        WriteText(pkgPath, """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally Condition="'$(ManagePackageVersionsCentrally)' == ''">true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Serilog" Version="4.0.0" />
              </ItemGroup>
            </Project>
            """);
        var pkgBefore = File.ReadAllBytes(pkgPath);

        var benchDir = Path.Combine(repo, "perf", "CondCpm.Benchmarks");
        RunScaffoldOk(benchDir, "--no-solution");

        Assert(File.ReadAllBytes(pkgPath).SequenceEqual(pkgBefore), "Directory.Packages.props untouched");
        var csprojPath = Path.Combine(benchDir, "CondCpm.Benchmarks.csproj");
        var csproj = File.ReadAllText(csprojPath);
        Assert(csproj.Contains("<PackageReference Include=\"BenchmarkDotNet\" />", StringComparison.Ordinal),
            "Conditional CPM detected; omitted inline Version attribute");

        RunDotnetOk(benchDir, "build", csprojPath, "-c", "Release");
    }

    static void TestUpdateOnlyPackageVersion(string tempRoot)
    {
        var repo = CreateGitRepo(tempRoot, "update_only_pv");
        var pkgPath = Path.Combine(repo, "Directory.Packages.props");
        WriteText(pkgPath, """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Update="BenchmarkDotNet" Version="0.16.0-preview.2" />
              </ItemGroup>
            </Project>
            """);
        var pkgBefore = File.ReadAllBytes(pkgPath);

        var benchDir = Path.Combine(repo, "perf", "UpdateOnly.Benchmarks");
        RunScaffoldOk(benchDir, "--no-solution");

        Assert(File.ReadAllBytes(pkgPath).SequenceEqual(pkgBefore), "Directory.Packages.props untouched");
        var csprojPath = Path.Combine(benchDir, "UpdateOnly.Benchmarks.csproj");
        var csproj = File.ReadAllText(csprojPath);
        Assert(csproj.Contains("<PackageVersion Include=\"BenchmarkDotNet\"", StringComparison.Ordinal),
            "Added project-local Include item instead of treating Update as an existing pin");

        RunDotnetOk(benchDir, "build", csprojPath, "-c", "Release");
    }

    static void TestGetPathOfFileAbove(string tempRoot)
    {
        var repo = CreateGitRepo(tempRoot, "path_above");
        var subDir = Path.Combine(repo, "sub");
        Directory.CreateDirectory(subDir);

        WriteText(Path.Combine(repo, "shared.props"), """
            <Project>
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        WriteText(Path.Combine(subDir, "shared.props"), """
            <Project>
              <PropertyGroup>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        WriteText(Path.Combine(subDir, "Directory.Build.props"), """
            <Project>
              <Import Project="$([MSBuild]::GetPathOfFileAbove('shared.props'))" />
            </Project>
            """);

        var benchDir = Path.Combine(subDir, "PathAbove.Benchmarks");
        RunScaffoldOk(benchDir, "--no-solution");

        var csprojPath = Path.Combine(benchDir, "PathAbove.Benchmarks.csproj");
        var csproj = File.ReadAllText(csprojPath);
        Assert(csproj.Contains("<TargetFramework>", StringComparison.Ordinal),
            "Local shared.props selected by MSBuild; emitted TargetFramework");

        RunDotnetOk(benchDir, "build", csprojPath, "-c", "Release");
    }

    static void TestCompoundConditionalImport(string tempRoot)
    {
        var repo = CreateGitRepo(tempRoot, "compound_import");
        WriteText(Path.Combine(repo, "optional.props"), """
            <Project>
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        WriteText(Path.Combine(repo, "Directory.Build.props"), """
            <Project>
              <Import Project="optional.props"
                      Condition="Exists('optional.props') And '$(EnableOptional)' == 'true'" />
            </Project>
            """);

        var benchDir = Path.Combine(repo, "perf", "Compound.Benchmarks");
        RunScaffoldOk(benchDir, "--no-solution");

        var csprojPath = Path.Combine(benchDir, "Compound.Benchmarks.csproj");
        var csproj = File.ReadAllText(csprojPath);
        Assert(csproj.Contains("<TargetFramework>", StringComparison.Ordinal),
            "Skipped inactive compound conditional import and emitted TargetFramework");

        RunDotnetOk(benchDir, "build", csprojPath, "-c", "Release");
    }

    static void TestMultilineAndUtf16PackagesProps(string tempRoot)
    {
        var repo = CreateGitRepo(tempRoot, "multiline_utf16_cpm");
        var pkgPath = Path.Combine(repo, "Directory.Packages.props");
        var xml =
            "<?xml version=\"1.0\" encoding=\"utf-16\"?>\r\n" +
            "<Project>\r\n" +
            "  <PropertyGroup>\r\n" +
            "    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>\r\n" +
            "  </PropertyGroup>\r\n" +
            "  <ItemGroup>\r\n" +
            "    <PackageVersion Include=\"A\"\r\n" +
            "                    Version=\"1.0.0\" />\r\n" +
            "    <PackageVersion Include=\"Alpha\">\r\n" +
            "      <Version>1.0.0</Version>\r\n" +
            "    </PackageVersion>\r\n" +
            "  </ItemGroup>\r\n" +
            "</Project>\r\n";
        File.WriteAllText(pkgPath, xml, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
        var originalBytes = File.ReadAllBytes(pkgPath);

        var bench1 = Path.Combine(repo, "perf", "Utf16One.Benchmarks");
        RunScaffoldOk(bench1, "--no-solution");
        var bench2 = Path.Combine(repo, "perf", "Utf16Two.Benchmarks");
        RunScaffoldOk(bench2, "--no-solution");

        Assert(File.ReadAllBytes(pkgPath).SequenceEqual(originalBytes),
            "UTF-16 LE multiline Directory.Packages.props untouched byte-for-byte");

        RunDotnetOk(bench1, "build", Path.Combine(bench1, "Utf16One.Benchmarks.csproj"), "-c", "Release");
        RunDotnetOk(bench2, "build", Path.Combine(bench2, "Utf16Two.Benchmarks.csproj"), "-c", "Release");
    }

    static void TestInactiveConditionalPackageVersion(string tempRoot)
    {
        var repo = CreateGitRepo(tempRoot, "inactive_tfm_cpm");
        var pkgPath = Path.Combine(repo, "Directory.Packages.props");
        WriteText(pkgPath, """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
                <PackageVersion Include="BenchmarkDotNet" Version="0.15.8" />
              </ItemGroup>
            </Project>
            """);
        var pkgBefore = File.ReadAllBytes(pkgPath);

        // Scaffolding a net11.0 project emits a project-local PackageVersion (no NU1010, no shared mutation).
        var bench11 = Path.Combine(repo, "perf", "Net11.Benchmarks");
        RunScaffoldOk(bench11, "--target-framework", "net11.0", "--no-solution");
        var csproj11 = Path.Combine(bench11, "Net11.Benchmarks.csproj");
        Assert(File.ReadAllText(csproj11).Contains("<PackageVersion Include=\"BenchmarkDotNet\" Version=\"0.16.0-preview.2\" />", StringComparison.Ordinal),
            "Added project-local PackageVersion for net11.0");
        RunDotnetOk(bench11, "build", csproj11, "-c", "Release", "-p:WarningsAsErrors=NU1506");

        // Scaffolding a net10.0 project sees the active central pin and does NOT emit a duplicate PackageVersion.
        var bench10 = Path.Combine(repo, "perf", "Net10.Benchmarks");
        RunScaffoldOk(bench10, "--target-framework", "net10.0", "--no-solution");
        var csproj10 = Path.Combine(bench10, "Net10.Benchmarks.csproj");
        Assert(!File.ReadAllText(csproj10).Contains("<PackageVersion", StringComparison.Ordinal),
            "Reused active central PackageVersion for net10.0 without emitting duplicate");
        RunDotnetOk(bench10, "build", csproj10, "-c", "Release", "-p:WarningsAsErrors=NU1506");

        Assert(File.ReadAllBytes(pkgPath).SequenceEqual(pkgBefore), "Directory.Packages.props untouched");
    }

    static void TestImportedAndImportGroupConditionalPins(string tempRoot)
    {
        foreach (var useImportGroup in new[] { false, true })
        {
            var repo = CreateGitRepo(tempRoot, useImportGroup ? "importgroup_cpm" : "direct_import_cpm");
            var importSnippet = useImportGroup
                ? "  <ImportGroup>\r\n    <Import Project=\"Versions.props\" />\r\n  </ImportGroup>"
                : "  <Import Project=\"Versions.props\" />";

            var pkgPath = Path.Combine(repo, "Directory.Packages.props");
            WriteText(pkgPath, $$"""
                <Project>
                  <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                  </PropertyGroup>
                {{importSnippet}}
                </Project>
                """);
            WriteText(Path.Combine(repo, "Versions.props"), """
                <Project>
                  <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
                    <PackageVersion Include="BenchmarkDotNet" Version="0.15.8" />
                  </ItemGroup>
                </Project>
                """);
            var pkgBefore = File.ReadAllBytes(pkgPath);

            var siblingDir = Path.Combine(repo, "src", "Sibling10");
            Directory.CreateDirectory(siblingDir);
            var siblingProj = Path.Combine(siblingDir, "Sibling10.csproj");
            WriteText(siblingProj, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <WarningsAsErrors>NU1506</WarningsAsErrors>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="BenchmarkDotNet" />
                  </ItemGroup>
                </Project>
                """);
            RunDotnetOk(siblingDir, "restore", siblingProj, "--force");

            var bench11 = Path.Combine(repo, "perf", "Net11.Benchmarks");
            RunScaffoldOk(bench11, "--target-framework", "net11.0", "--no-solution");
            RunDotnetOk(bench11, "build", Path.Combine(bench11, "Net11.Benchmarks.csproj"), "-c", "Release", "-p:WarningsAsErrors=NU1506");

            // Existing .NET 10 sibling must still restore cleanly with NU1506 treated as error.
            RunDotnetOk(siblingDir, "restore", siblingProj, "--force");
            Assert(File.ReadAllBytes(pkgPath).SequenceEqual(pkgBefore), "Directory.Packages.props untouched");
        }
    }

    static void TestProjectSpecificSameTfmPin(string tempRoot)
    {
        var repo = CreateGitRepo(tempRoot, "project_specific_same_tfm");
        var pkgPath = Path.Combine(repo, "Directory.Packages.props");
        WriteText(pkgPath, """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <Import Project="$(MSBuildProjectName).versions.props"
                      Condition="Exists('$(MSBuildProjectName).versions.props')" />
            </Project>
            """);
        var pkgBefore = File.ReadAllBytes(pkgPath);

        // Existing .NET 11 sibling with a project-specific BenchmarkDotNet pin for the exact same TFM.
        var siblingDir = Path.Combine(repo, "src", "Sibling11");
        Directory.CreateDirectory(siblingDir);
        WriteText(Path.Combine(repo, "Sibling11.versions.props"), """
            <Project>
              <ItemGroup>
                <PackageVersion Include="BenchmarkDotNet" Version="0.16.0-preview.2" />
              </ItemGroup>
            </Project>
            """);
        var siblingProj = Path.Combine(siblingDir, "Sibling11.csproj");
        WriteText(siblingProj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <WarningsAsErrors>NU1506</WarningsAsErrors>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="BenchmarkDotNet" />
              </ItemGroup>
            </Project>
            """);
        RunDotnetOk(siblingDir, "restore", siblingProj, "--force");

        var bench11 = Path.Combine(repo, "perf", "Bench11");
        RunScaffoldOk(bench11, "--target-framework", "net11.0", "--no-solution");
        RunDotnetOk(bench11, "build", Path.Combine(bench11, "Bench11.csproj"), "-c", "Release", "-p:WarningsAsErrors=NU1506");

        // Same-TFM sibling must still restore and build with zero NU1506 errors.
        RunDotnetOk(siblingDir, "restore", siblingProj, "--force");
        Assert(File.ReadAllBytes(pkgPath).SequenceEqual(pkgBefore), "Directory.Packages.props untouched");
    }

    static void TestMultiTargetedRepository(string tempRoot)
    {
        var repo = CreateGitRepo(tempRoot, "multi_targeted_repo");
        WriteText(Path.Combine(repo, "Directory.Build.props"), """
            <Project>
              <PropertyGroup>
                <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
              </PropertyGroup>
            </Project>
            """);
        var pkgPath = Path.Combine(repo, "Directory.Packages.props");
        WriteText(pkgPath, """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
                <PackageVersion Include="BenchmarkDotNet" Version="0.15.8" />
              </ItemGroup>
            </Project>
            """);
        var pkgBefore = File.ReadAllBytes(pkgPath);

        // Case 1: Inherited multi-targeting (net10.0;net11.0).
        // Must reuse central 0.15.8 for net10.0 and condition project-local 0.16.0-preview.2 on net11.0.
        var benchInherited = Path.Combine(repo, "perf", "Inherited.Benchmarks");
        var inheritedOutput = RunScaffoldOk(benchInherited, "--no-solution");
        Assert(inheritedOutput.Contains("dotnet run -c Release -f net10.0 ", StringComparison.Ordinal) &&
               inheritedOutput.Contains("dotnet run -c Release -f net11.0 ", StringComparison.Ordinal),
            $"Expected framework-specific Next commands for multi-target project, got:\n{inheritedOutput}");
        var inheritedCsproj = Path.Combine(benchInherited, "Inherited.Benchmarks.csproj");
        var inheritedXml = File.ReadAllText(inheritedCsproj);
        Assert(!inheritedXml.Contains("<TargetFramework>", StringComparison.Ordinal), "Inherited multi-target omits TargetFramework");
        Assert(inheritedXml.Contains("Condition=\"'$(TargetFramework)' == 'net11.0'\"", StringComparison.Ordinal),
            "Missing net11.0 pin conditioned on net11.0");
        Assert(!inheritedXml.Contains("Condition=\"'$(TargetFramework)' == 'net10.0'\"", StringComparison.Ordinal),
            "Active central net10.0 pin reused without duplicate");
        RunDotnetOk(benchInherited, "build", inheritedCsproj, "-c", "Release", "-p:WarningsAsErrors=NU1506");

        // Case 2: Explicit --target-framework net10.0.
        // Must clear inherited TargetFrameworks and reuse central net10.0 pin (no NU1010/NU1506).
        var bench10 = Path.Combine(repo, "perf", "Override10.Benchmarks");
        RunScaffoldOk(bench10, "--target-framework", "net10.0", "--no-solution");
        var csproj10 = Path.Combine(bench10, "Override10.Benchmarks.csproj");
        var xml10 = File.ReadAllText(csproj10);
        Assert(xml10.Contains("<TargetFrameworks />", StringComparison.Ordinal), "Clears inherited TargetFrameworks for net10.0");
        Assert(!xml10.Contains("<PackageVersion", StringComparison.Ordinal), "Reuses active central net10.0 pin");
        RunDotnetOk(bench10, "build", csproj10, "-c", "Release", "-p:WarningsAsErrors=NU1506");

        // Case 3: Explicit --target-framework net11.0.
        // Must clear inherited TargetFrameworks and emit project-local net11.0 pin (no NU1506).
        var bench11 = Path.Combine(repo, "perf", "Override11.Benchmarks");
        RunScaffoldOk(bench11, "--target-framework", "net11.0", "--no-solution");
        var csproj11 = Path.Combine(bench11, "Override11.Benchmarks.csproj");
        var xml11 = File.ReadAllText(csproj11);
        Assert(xml11.Contains("<TargetFrameworks />", StringComparison.Ordinal), "Clears inherited TargetFrameworks for net11.0");
        Assert(xml11.Contains("<PackageVersion Include=\"BenchmarkDotNet\" Version=\"0.16.0-preview.2\" />", StringComparison.Ordinal),
            "Emits project-local pin for net11.0");
        RunDotnetOk(bench11, "build", csproj11, "-c", "Release", "-p:WarningsAsErrors=NU1506");

        Assert(File.ReadAllBytes(pkgPath).SequenceEqual(pkgBefore), "Directory.Packages.props untouched");
    }

    static void TestRollbackPreservesExternalFiles(string tempRoot)
    {
        // Part A: external Program.cs created concurrently while scaffold is probing provisional .csproj.
        // Exclusive FileMode.CreateNew refuses overwrite, triggers rollback, and preserves external Program.cs.
        var repo = CreateGitRepo(tempRoot, "rollback_external");
        var benchDir = Path.Combine(repo, "perf", "Race.Benchmarks");
        var provisionalCsproj = Path.Combine(benchDir, "Race.Benchmarks.csproj");
        var externalProgram = Path.Combine(benchDir, "Program.cs");
        const string externalContent = "// created externally by another process\n";

        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = SkillDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("run");
        start.ArgumentList.Add(ScaffoldScript);
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(benchDir);
        start.ArgumentList.Add("--no-solution");

        using var process = Process.Start(start) ?? throw new Exception("Could not start scaffold process");
        process.StandardInput.Close();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        var deadline = DateTime.UtcNow.AddSeconds(30);
        var createdExternal = false;
        while (DateTime.UtcNow < deadline && !process.HasExited)
        {
            if (File.Exists(provisionalCsproj))
            {
                File.WriteAllText(externalProgram, externalContent, new UTF8Encoding(false));
                createdExternal = true;
                break;
            }
            Thread.Sleep(15);
        }

        Assert(process.WaitForExit(TimeSpan.FromSeconds(60)), "Scaffold process finished in time");
        var output = stdoutTask.Result + stderrTask.Result;
        Assert(createdExternal, $"Provisional .csproj did not appear before process exited (code={process.ExitCode}):\n{output}");
        Assert(process.ExitCode != 0, "Scaffold refused concurrent overwrite and exited non-zero");
        Assert(File.Exists(externalProgram), "Rollback must NOT delete externally created Program.cs");
        Assert(File.ReadAllText(externalProgram) == externalContent, "Externally created Program.cs content preserved untouched");
        Assert(!File.Exists(provisionalCsproj), "Provisional .csproj created by scaffold was cleanly rolled back");

        // Part B: failed final MSBuild verification under --force restores pre-existing files byte-for-byte.
        var repoForce = CreateGitRepo(tempRoot, "rollback_force");
        // Directory.Build.targets clears TargetFramework once PackageReference items are present,
        // so provisional probe passes and final verification fails.
        WriteText(Path.Combine(repoForce, "Directory.Build.targets"), """
            <Project>
              <PropertyGroup Condition="'@(PackageReference)' != ''">
                <TargetFramework />
              </PropertyGroup>
            </Project>
            """);
        var forceDir = Path.Combine(repoForce, "perf", "Force.Benchmarks");
        Directory.CreateDirectory(forceDir);
        var existingCsproj = Path.Combine(forceDir, "Force.Benchmarks.csproj");
        var existingProgram = Path.Combine(forceDir, "Program.cs");
        const string origCsproj = "<!-- original csproj -->\n";
        const string origProgram = "// original program\n";
        WriteText(existingCsproj, origCsproj);
        WriteText(existingProgram, origProgram);

        var (forceCode, _) = RunDotnet(SkillDir, "run", ScaffoldScript, "--", forceDir, "--force", "--no-solution");
        Assert(forceCode != 0, "Failed final MSBuild verification under --force exited non-zero");
        Assert(File.ReadAllText(existingCsproj) == origCsproj, "Original csproj restored byte-for-byte");
        Assert(File.ReadAllText(existingProgram) == origProgram, "Original Program.cs restored byte-for-byte");
    }

    static void TestProbeProjectIdentity(string tempRoot)
    {
        var repo = CreateGitRepo(tempRoot, "probe_identity");
        WriteText(Path.Combine(repo, "Directory.Build.props"), """
            <Project>
              <PropertyGroup Condition="'$(MSBuildProjectName)' != 'Bench'">
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);

        var benchDir = Path.Combine(repo, "perf", "Bench");
        RunScaffoldOk(benchDir, "--no-solution");

        var csprojPath = Path.Combine(benchDir, "Bench.csproj");
        var csproj = File.ReadAllText(csprojPath);
        Assert(csproj.Contains("<TargetFramework>", StringComparison.Ordinal),
            "Probed as Bench.csproj so Condition '$(MSBuildProjectName)' != 'Bench' evaluated false and emitted TargetFramework");
        RunDotnetOk(benchDir, "build", csprojPath, "-c", "Release");
    }

    static void TestExplicitTfmEvaluationOrder(string tempRoot)
    {
        var repo = CreateGitRepo(tempRoot, "explicit_tfm_order");
        var pkgPath = Path.Combine(repo, "Directory.Packages.props");
        var pkgOriginal = """
            <Project>
              <PropertyGroup Condition="'$(TargetFramework)' == 'net11.0'">
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
            </Project>
            """;
        WriteText(pkgPath, pkgOriginal);

        var benchDir = Path.Combine(repo, "perf", "ExplicitTfm.Benchmarks");
        RunScaffoldOk(benchDir, "--target-framework", "net11.0", "--no-solution");

        var csprojPath = Path.Combine(benchDir, "ExplicitTfm.Benchmarks.csproj");
        RunDotnetOk(benchDir, "build", csprojPath, "-c", "Release");
        Assert(File.ReadAllText(pkgPath) == pkgOriginal, "Directory.Packages.props untouched");
    }

    static void TestSharedConfigOutsideGitUntouched(string tempRoot)
    {
        var parent = Path.Combine(tempRoot, "outside_git_parent");
        var repo = CreateGitRepo(parent, "inner_repo");
        var outsidePkg = Path.Combine(parent, "Directory.Packages.props");
        var original = "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup></Project>";
        File.WriteAllText(outsidePkg, original, new UTF8Encoding(false));

        var benchDir = Path.Combine(repo, "perf", "Outside.Benchmarks");
        RunScaffoldOk(benchDir, "--no-solution");
        Assert(File.ReadAllText(outsidePkg) == original, "Outside Directory.Packages.props completely untouched");
        RunDotnetOk(benchDir, "build", Path.Combine(benchDir, "Outside.Benchmarks.csproj"), "-c", "Release");
    }

    static void TestOlderSdkGlobalJson(string tempRoot)
    {
        var (_, sdks) = RunDotnet(SkillDir, "--list-sdks");
        var older = Regex.Matches(sdks, @"^([89]\.\d+\.\d+) ", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .FirstOrDefault();
        if (older is null)
        {
            Console.WriteLine("  SKIP: No .NET 8 or .NET 9 SDK installed on this host.");
            return;
        }

        var major = older.Split('.')[0];
        var repo = CreateGitRepo(tempRoot, "older_global_json");
        WriteText(Path.Combine(repo, "global.json"), $$"""{ "sdk": { "version": "{{older}}" } }""");

        var benchDir = Path.Combine(repo, "perf", "OlderSdk.Benchmarks");
        RunScaffoldOk(benchDir, "--no-solution");

        var csproj = File.ReadAllText(Path.Combine(benchDir, "OlderSdk.Benchmarks.csproj"));
        Assert(csproj.Contains($"<TargetFramework>net{major}.0</TargetFramework>", StringComparison.Ordinal),
            $"Detected net{major}.0 from repo global.json");
        Assert(csproj.Contains("Version=\"0.15.8\"", StringComparison.Ordinal),
            $"Selected BenchmarkDotNet 0.15.8 for net{major}.0");
    }

    static void TestRunnerAndBenchmarks(string tempRoot)
    {
        var repo = CreateGitRepo(tempRoot, "runner_bdn");
        // Create a solution at repo root so BenchmarkDotNet never walks up into %TEMP% looking for one,
        // and also verify automatic solution membership.
        RunDotnetOk(repo, "new", "sln", "-n", "Runner");
        var benchDir = Path.Combine(repo, "perf", "Runner.Benchmarks");
        RunScaffoldOk(benchDir);

        var slnFiles = Directory.GetFiles(repo, "Runner.sln*");
        Assert(slnFiles.Length == 1, "Solution file created");
        Assert(File.ReadAllText(slnFiles[0]).Contains("Runner.Benchmarks.csproj", StringComparison.OrdinalIgnoreCase),
            "Scaffold automatically added benchmark project to repository solution");

        var csprojPath = Path.Combine(benchDir, "Runner.Benchmarks.csproj");
        RunDotnetOk(benchDir, "build", csprojPath, "-c", "Release");

        AssertExitCode(0, RunDotnet(benchDir, "run", "-c", "Release", "--no-build", "--project", csprojPath, "--", "--help"), "--help");
        AssertExitCode(0, RunDotnet(benchDir, "run", "-c", "Release", "--no-build", "--project", csprojPath, "--", "--version"), "--version");
        AssertExitCode(0, RunDotnet(benchDir, "run", "-c", "Release", "--no-build", "--project", csprojPath, "--", "--info"), "--info");
        AssertExitCode(0, RunDotnet(benchDir, "run", "-c", "Release", "--no-build", "--project", csprojPath, "--", "--list", "flat"), "--list flat");

        AssertNonZero(RunDotnet(benchDir, "run", "-c", "Release", "--no-build", "--project", csprojPath, "--", "--filter", "*NoMatchingBenchmark*", "--job", "dry"), "--filter unmatched");
        AssertNonZero(RunDotnet(benchDir, "run", "-c", "Release", "--no-build", "--project", csprojPath, "--", "--bogusOption"), "--bogusOption");
        AssertNonZero(RunDotnet(benchDir, "run", "-c", "Release", "--no-build", "--project", csprojPath, "--", "--list", "bogus"), "--list bogus");
        AssertNonZero(RunDotnet(benchDir, "run", "-c", "Release", "--no-build", "--project", csprojPath, "--", "--list", "flat", "--bogusOption"), "--list flat --bogusOption");

        // Dry run without BDN_DISASM: no disassembly report exported.
        var dryNoDisasm = RunDotnet(benchDir, "run", "-c", "Release", "--no-build", "--project", csprojPath, "--", "--filter", "*BranchingVarintLength*", "--job", "dry");
        AssertExitCode(0, dryNoDisasm, "--job dry without BDN_DISASM");
        var resultsDir = Path.Combine(benchDir, "BenchmarkDotNet.Artifacts", "results");
        var disasmFilesBefore = FindDisasmFiles(resultsDir);
        Assert(disasmFilesBefore.Length == 0, "No disassembly report when BDN_DISASM is unset");

        // Dry run with BDN_DISASM=1: disassembly report exported.
        var dryWithDisasm = RunDotnet(
            benchDir,
            new Dictionary<string, string?> { ["BDN_DISASM"] = "1" },
            "run", "-c", "Release", "--no-build", "--project", csprojPath, "--", "--filter", "*BranchingVarintLength*", "--job", "dry");
        AssertExitCode(0, dryWithDisasm, "--job dry with BDN_DISASM=1");
        var disasmFilesAfter = FindDisasmFiles(resultsDir);
        Assert(disasmFilesAfter.Length > 0, "Disassembly report exported when BDN_DISASM=1");

        // Lazy IEnumerable<T> via sequence.Consume(_consumer) evaluates deferred projection.
        // Build first so we assert actual runtime evaluation of the sentinel exception, not a compile error.
        const string sentinel = "LAZY_PROJECTION_EVALUATED";
        WriteText(Path.Combine(benchDir, "LazyConsumerBenchmarks.cs"), $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using BenchmarkDotNet.Attributes;
            using BenchmarkDotNet.Engines;

            namespace Runner.Benchmarks;

            [Config(typeof(BenchmarkConfig))]
            public class LazyConsumerBenchmarks
            {
                private readonly Consumer _consumer = new();
                private readonly int[] _data = [1, 2, 3];

                [Benchmark]
                public void EvaluatesLazySequence()
                {
                    IEnumerable<int> seq = _data.Select<int, int>(static _ => throw new InvalidOperationException("{{sentinel}}"));
                    seq.Consume(_consumer);
                }
            }
            """);
        RunDotnetOk(benchDir, "build", csprojPath, "-c", "Release");
        var lazyResult = RunDotnet(benchDir, "run", "-c", "Release", "--no-build", "--project", csprojPath, "--", "--filter", "*LazyConsumerBenchmarks*", "--job", "dry");
        AssertNonZero(lazyResult, "Lazy sequence.Consume(_consumer) exited non-zero");
        Assert(lazyResult.Output.Contains(sentinel, StringComparison.Ordinal),
            $"Expected runtime exception sentinel '{sentinel}' in output:\n{lazyResult.Output}");
    }

    static string[] FindDisasmFiles(string resultsDir) =>
        Directory.Exists(resultsDir)
            ? Directory.GetFiles(resultsDir, "*asm.md").Concat(Directory.GetFiles(resultsDir, "*-disassembly-report*")).Distinct().ToArray()
            : [];

    static string CreateGitRepo(string parent, string name)
    {
        var repo = Path.Combine(parent, name);
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        return repo;
    }

    static void WriteText(string path, string content) =>
        File.WriteAllText(path, content, new UTF8Encoding(false));

    static string RunScaffoldOk(params string[] scaffoldArgs)
    {
        var args = new List<string> { "run", ScaffoldScript, "--" };
        args.AddRange(scaffoldArgs);
        var (code, output) = RunDotnet(SkillDir, [.. args]);
        if (code != 0)
            throw new Exception($"Scaffold failed (exit {code}):\n{output}");
        return output;
    }

    static void RunDotnetOk(string workingDirectory, params string[] arguments)
    {
        var (code, output) = RunDotnet(workingDirectory, arguments);
        if (code != 0)
            throw new Exception($"dotnet {string.Join(' ', arguments)} failed (exit {code}):\n{output}");
    }

    static void AssertExitCode(int expected, (int Code, string Output) result, string label)
    {
        if (result.Code != expected)
            throw new Exception($"{label}: expected exit {expected}, got {result.Code}\n{result.Output}");
    }

    static void AssertNonZero((int Code, string Output) result, string label)
    {
        if (result.Code == 0)
            throw new Exception($"{label}: expected non-zero exit, got 0\n{result.Output}");
    }

    static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception($"Assertion failed: {message}");
    }

    static (int Code, string Output) RunDotnet(string workingDirectory, params string[] arguments) =>
        RunDotnet(workingDirectory, null, arguments);

    static (int Code, string Output) RunDotnet(string workingDirectory, Dictionary<string, string?>? env, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (env is not null)
        {
            foreach (var (k, v) in env)
                start.Environment[k] = v;
        }
        else
        {
            start.Environment.Remove("BDN_DISASM");
        }

        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new Exception("Could not start dotnet");
        process.StandardInput.Close();
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromSeconds(90)))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new Exception($"Timed out after 90s: dotnet {string.Join(' ', arguments)}");
        }
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(Environment.CurrentDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "skills", "high-performance-csharp-benchmarking", "scripts", "scaffold-bdn-project.cs")))
                return dir.FullName;
        }

        throw new Exception("Run this test script from within the dotnet-perf-lab repository.");
    }

    static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of temp directory.
        }
    }
}
