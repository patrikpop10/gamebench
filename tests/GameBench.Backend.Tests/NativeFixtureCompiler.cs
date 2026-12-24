using System.Diagnostics;

namespace GameBench.Backend.Tests;

internal static class NativeFixtureCompiler
{
    private static readonly Lazy<string> Built = new(Build, LazyThreadSafetyMode.ExecutionAndPublication);

    public static string Path => Built.Value;

    private static string Build()
    {
        DirectoryInfo? cursor = new(AppContext.BaseDirectory);
        string? root = null;
        while (cursor is not null)
        {
            if (File.Exists(System.IO.Path.Combine(cursor.FullName, "GameBench.slnx")))
            {
                root = cursor.FullName;
                break;
            }
            cursor = cursor.Parent;
        }
        if (root is null)
            throw new FileNotFoundException("GameBench.slnx was not found.");
        string source = System.IO.Path.Combine(root, "tests", "GameBench.NativeFixture", "native_fixture.c");
        if (!File.Exists(source))
            throw new FileNotFoundException("Native fixture source was not found.", source);

        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gamebench-native-backend-fixture");
        Directory.CreateDirectory(dir);
        string output = System.IO.Path.Combine(dir, "native_fixture");
        if (File.Exists(output))
            return output;

        string? compiler = FindCompiler();
        if (compiler is null)
            throw new InvalidOperationException("gcc or clang is required to build the native fixture for M5 tests.");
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
