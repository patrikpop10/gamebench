using System.Diagnostics;

namespace GameBench.Engine.Tests;

internal static class NativeFixtureBuilder
{
    private static readonly Lazy<string> Built = new(Build, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<string> ProcessBuilt = new(BuildProcessFixture, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<string> PeBuilt = new(BuildPeFixture, LazyThreadSafetyMode.ExecutionAndPublication);

    public static string Path => Built.Value;
    public static string ProcessPath => ProcessBuilt.Value;
    public static string PePath => PeBuilt.Value;

    public static string CompileC(string sourcePath, string outputName, params string[] extraFlags)
    {
        string? compiler = FindCompiler();
        if (compiler is null)
            throw new InvalidOperationException("gcc or clang is required to build native fixtures.");
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gamebench-native-fixture");
        Directory.CreateDirectory(dir);
        string output = System.IO.Path.Combine(dir, outputName);
        var psi = new ProcessStartInfo(compiler)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string arg in new[]
        {
            "-O0", "-fno-pie", "-no-pie", "-fno-asynchronous-unwind-tables",
            "-fno-stack-protector", "-fcf-protection=none",
        })
        {
            psi.ArgumentList.Add(arg);
        }
        foreach (string flag in extraFlags)
            psi.ArgumentList.Add(flag);
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(output);
        psi.ArgumentList.Add(sourcePath);

        using Process process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start compiler.");
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 || !File.Exists(output))
            throw new InvalidOperationException($"Native fixture compile failed ({compiler}): {stderr}");
        return output;
    }

    private static string Build()
    {
        string root = FindRoot();
        string source = System.IO.Path.Combine(root, "tests", "GameBench.NativeFixture", "native_fixture.c");
        if (!File.Exists(source))
            throw new FileNotFoundException("Native fixture source was not found.", source);
        return CompileC(source, "native_fixture");
    }

    public static string CompilePeFixture()
    {
        string root = FindRoot();
        string source = System.IO.Path.Combine(root, "tests", "GameBench.NativeFixture", "pe_fixture.c");
        if (!File.Exists(source))
            throw new FileNotFoundException("PE fixture source was not found.", source);
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gamebench-native-fixture");
        Directory.CreateDirectory(dir);
        string obj = System.IO.Path.Combine(dir, "pe_fixture.obj");
        string output = System.IO.Path.Combine(dir, "pe_fixture.exe");
        string? linker = FindCommand("lld-link", "lld-link-18", "lld-link-19", "lld-link-17");
        if (linker is null)
            throw new InvalidOperationException("clang and lld-link are required to build the PE fixture for M7 tests.");
        RunCommand("clang", new[] { "--target=x86_64-pc-windows-msvc", "-ffreestanding", "-fno-stack-protector", "-c", source, "-o", obj }, "PE compile");
        RunCommand(linker, new[] { "/entry:main", "/subsystem:console", "/nodefaultlib", "/export:add", "/export:mul", "/out:" + output, obj }, "PE link");
        if (!File.Exists(output))
            throw new InvalidOperationException("PE fixture link produced no output.");
        return output;
    }

    private static void RunCommand(string executable, string[] arguments, string label)
    {
        var psi = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string arg in arguments)
            psi.ArgumentList.Add(arg);
        using Process process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {executable} for {label}.");
        string stderr = process.StandardError.ReadToEnd();
        string stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{label} failed ({executable}): {stderr} {stdout}".Trim());
    }

    private static string? FindCommand(params string[] candidates)
    {
        foreach (string candidate in candidates)
        {
            try
            {
                var psi = new ProcessStartInfo(candidate) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                psi.ArgumentList.Add("--version");
                using Process? process = Process.Start(psi);
                if (process is not null)
                {
                    process.WaitForExit(3000);
                    if (process.HasExited && process.ExitCode == 0)
                        return candidate;
                }
            }
            catch
            {
                // try next command
            }
        }
        return null;
    }

    private static string BuildPeFixture() => CompilePeFixture();

    public static string CompileSharedC(string sourcePath, string outputName)
    {
        string? compiler = FindCompiler();
        if (compiler is null)
            throw new InvalidOperationException("gcc or clang is required to build shared test modules.");
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gamebench-native-fixture");
        Directory.CreateDirectory(dir);
        string output = System.IO.Path.Combine(dir, outputName);
        var psi = new ProcessStartInfo(compiler)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string arg in new[] { "-shared", "-fPIC", "-O1", "-o", output, sourcePath })
            psi.ArgumentList.Add(arg);
        using Process process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start compiler.");
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 || !File.Exists(output))
            throw new InvalidOperationException($"Shared module compile failed ({compiler}): {stderr}");
        return output;
    }

    private static string BuildProcessFixture()
    {
        string root = FindRoot();
        string source = System.IO.Path.Combine(root, "tests", "GameBench.NativeFixture", "native_process.c");
        if (!File.Exists(source))
            throw new FileNotFoundException("Native process fixture source was not found.", source);
        return CompileC(source, "native_process");
    }

    private static string? FindCompiler()
    {
        foreach (string candidate in new[] { "gcc", "clang", "cc" })
        {
            try
            {
                var psi = new ProcessStartInfo(candidate) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                psi.ArgumentList.Add("--version");
                using Process? process = Process.Start(psi);
                if (process is not null)
                {
                    process.WaitForExit(3000);
                    if (process.HasExited && process.ExitCode == 0)
                        return candidate;
                }
            }
            catch
            {
                // try next compiler
            }
        }
        return null;
    }

    private static string FindRoot()
    {
        DirectoryInfo? cursor = new(AppContext.BaseDirectory);
        while (cursor is not null)
        {
            if (File.Exists(System.IO.Path.Combine(cursor.FullName, "GameBench.slnx")))
                return cursor.FullName;
            cursor = cursor.Parent;
        }
        throw new FileNotFoundException("GameBench.slnx was not found.");
    }
}
