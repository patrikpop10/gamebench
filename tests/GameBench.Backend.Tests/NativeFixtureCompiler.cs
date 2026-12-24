using System.Diagnostics;

namespace GameBench.Backend.Tests;

internal static class NativeFixtureCompiler
{
    private static readonly Lazy<string> Built = new(Build, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<string> ProcessBuilt = new(BuildProcess, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<string> PeBuilt = new(BuildPe, LazyThreadSafetyMode.ExecutionAndPublication);

    public static string Path => Built.Value;
    public static string ProcessPath => ProcessBuilt.Value;
    public static string PePath => PeBuilt.Value;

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

    private static string BuildPe()
    {
        string source = System.IO.Path.Combine(FindRoot(), "tests", "GameBench.NativeFixture", "pe_fixture.c");
        if (!File.Exists(source))
            throw new FileNotFoundException("PE fixture source was not found.", source);
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gamebench-native-backend-fixture");
        Directory.CreateDirectory(dir);
        string obj = System.IO.Path.Combine(dir, "pe_fixture.obj");
        string output = System.IO.Path.Combine(dir, "pe_fixture.exe");
        string clang = FindTool("clang", "clang-18", "clang-19", "clang-17")
            ?? throw new InvalidOperationException("clang is required to build the PE fixture.");
        string linker = FindTool("lld-link", "lld-link-18", "lld-link-19", "lld-link-17")
            ?? throw new InvalidOperationException("lld-link is required to build the PE fixture.");
        Run(clang, new[] { "--target=x86_64-pc-windows-msvc", "-ffreestanding", "-fno-stack-protector", "-c", source, "-o", obj });
        Run(linker, new[] { "/entry:main", "/subsystem:console", "/nodefaultlib", "/export:add", "/export:mul", "/out:" + output, obj });
        if (!File.Exists(output))
            throw new InvalidOperationException("PE backend fixture produced no output.");
        return output;
    }

    private static string? FindTool(params string[] candidates)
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
                // try next
            }
        }
        return null;
    }

    private static void Run(string executable, string[] args)
    {
        var psi = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string arg in args) psi.ArgumentList.Add(arg);
        using Process process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {executable}.");
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{executable} failed: {stderr}");
    }

    private static string BuildProcess()
    {
        string source = System.IO.Path.Combine(FindRoot(), "tests", "GameBench.NativeFixture", "native_process.c");
        if (!File.Exists(source))
            throw new FileNotFoundException("Native process fixture source was not found.", source);
        return Compile(source, "native_process");
    }

    private static string Compile(string source, string outputName)
    {
        string? compiler = FindCompiler();
        if (compiler is null)
            throw new InvalidOperationException("gcc or clang is required to build native fixtures.");
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gamebench-native-backend-fixture");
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
            "-fno-stack-protector", "-fcf-protection=none", "-o", output, source,
        })
        {
            psi.ArgumentList.Add(arg);
        }
        using Process process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start compiler.");
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 || !File.Exists(output))
            throw new InvalidOperationException($"Native fixture compile failed ({compiler}): {stderr}");
        return output;
    }

    private static string Build()
    {
        string source = System.IO.Path.Combine(FindRoot(), "tests", "GameBench.NativeFixture", "native_fixture.c");
        if (!File.Exists(source))
            throw new FileNotFoundException("Native fixture source was not found.", source);
        return Compile(source, "native_fixture");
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
                // try next
            }
        }
        return null;
    }
}
