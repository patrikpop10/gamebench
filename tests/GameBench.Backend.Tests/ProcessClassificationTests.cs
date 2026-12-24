using GameBench.Backend;
using Xunit;

namespace GameBench.Backend.Tests;

public class ProcessClassificationTests
{
    [Fact]
    public void SteamReaperAndRuntimeHelpers_AreClassifiedAsLaunchers()
    {
        string gamePath = "/home/player/.local/share/Steam/steamapps/common/Go Next!/Go Next.x86_64";
        string reaperCmdline =
            "/home/player/.local/share/Steam/steamrt64/reaper SteamLaunch AppId=5064170 -- " +
            "SteamLinuxRuntime_soldier/_v2-entry-point --verb=waitforexitandrun -- " +
            "SteamLinuxRuntime/scout-on-soldier-entry-point-v2 --  '" + gamePath + "'";

        Assert.Equal("launcher", ScannerService.ClassifyProcess("reaper", "reaper", reaperCmdline));
        Assert.Equal("launcher", ScannerService.ClassifyProcess("srt-bwrap", "srt-bwrap", gamePath));
        Assert.Equal("launcher", ScannerService.ClassifyProcess("pv-adverb", "pv-adverb", gamePath));
        Assert.Equal("launcher", ScannerService.ClassifyProcess("steam-runtime-l", "steam-runtime-launch-client", gamePath));
        Assert.Equal(
            "launcher",
            ScannerService.ClassifyProcess("sh", "sh", "/bin/sh -c /tmp/SteamLinuxRuntime/reaper -- " + gamePath));
    }

    [Fact]
    public void UnityGameProcess_IsClassifiedAsGameAndUsesExecutableDisplayName()
    {
        string gamePath = "/home/player/.local/share/Steam/steamapps/common/Go Next!/Go Next.x86_64";

        Assert.Equal("game", ScannerService.ClassifyProcess("Unity Main Thre", "Go Next.x86_64", gamePath));
        Assert.Equal("Go Next.x86_64", ScannerService.BuildDisplayName("Unity Main Thre", "Go Next.x86_64"));

        Assert.Equal("process", ScannerService.ClassifyProcess("dotnet", "dotnet", "/usr/bin/dotnet fixture.dll"));
        Assert.Equal("dotnet", ScannerService.BuildDisplayName("dotnet", "dotnet"));
        Assert.Equal("steam-runtime-launch-client", ScannerService.BuildDisplayName("steam-runtime-l", "steam-runtime-launch-client"));
    }
}
