using System.Diagnostics;
using Xunit;

namespace PCPulse.Tests;

public sealed class SingleInstanceTests
{
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task MutexBlocksSecondProcessButAllowsOtherProductAndRecoversAfterExitAndCrash()
    {
        // Уникальное имя не пересекается с реальным PCPulse или другими тестами.
        var key = "PCPulse.Test." + Guid.NewGuid().ToString("N");
        using (var owner = Start(key, "hold"))
        {
            try
            {
                Assert.Equal("owned", await owner.StandardOutput.ReadLineAsync().WaitAsync(ProcessTimeout));
                await VerifyProbeAsync(key, "busy");
                await VerifyProbeAsync(key + ".OtherProduct", "owned");

                // Обычное завершение: главный поток сам освобождает аренду.
                await owner.StandardInput.WriteLineAsync("exit");
                await owner.WaitForExitAsync().WaitAsync(ProcessTimeout);
                Assert.Equal(0, owner.ExitCode);
            }
            finally { await StopFixtureAsync(owner); }
        }
        await VerifyProbeAsync(key, "owned");

        using (var crashed = Start(key, "hold"))
        {
            try
            {
                Assert.Equal("owned", await crashed.StandardOutput.ReadLineAsync().WaitAsync(ProcessTimeout));
                // Убиваем исключительно созданный этим тестом дочерний fixture.
                // У процесса нет окна, настроек или системных операций.
                crashed.Kill();
                await crashed.WaitForExitAsync().WaitAsync(ProcessTimeout);
                Assert.NotEqual(0, crashed.ExitCode);
            }
            finally { await StopFixtureAsync(crashed); }
        }
        await VerifyProbeAsync(key, "owned");
    }

    [Fact]
    public void EntrypointAcquiresLeaseBeforeUpdateRecoveryAndUi()
    {
        var path = Path.Combine(FindRepoRoot(), "src", "PCPulse.App", "Program.cs");
        var source = File.ReadAllText(path);
        var main = source.IndexOf("public static int Main", StringComparison.Ordinal);
        Assert.True(main >= 0);
        var guard = source.IndexOf("SingleInstanceLease.TryAcquire(\"PCPulse\")", main, StringComparison.Ordinal);
        var duplicate = source.IndexOf("if (instance is null)", main, StringComparison.Ordinal);
        var recover = source.IndexOf("RecoverIfNeeded(args)", main, StringComparison.Ordinal);
        var ui = source.IndexOf("StartWithClassicDesktopLifetime(args)", main, StringComparison.Ordinal);
        Assert.True(main < guard && guard < duplicate && duplicate < recover && recover < ui);
    }

    private static async Task VerifyProbeAsync(string key, string expected)
    {
        using var probe = Start(key, "probe");
        try
        {
            Assert.Equal(expected, await probe.StandardOutput.ReadLineAsync().WaitAsync(ProcessTimeout));
            await probe.WaitForExitAsync().WaitAsync(ProcessTimeout);
            Assert.Equal(0, probe.ExitCode);
        }
        finally { await StopFixtureAsync(probe); }
    }

    private static async Task StopFixtureAsync(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill();
            await process.WaitForExitAsync().WaitAsync(ProcessTimeout);
        }
    }

    private static Process Start(string key, string mode)
    {
        var config = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Release";
        var fixture = Path.Combine(FindRepoRoot(), "tests", "PCPulse.InstanceProbe", "bin", config,
            "net10.0", "PCPulse.InstanceProbe.dll");
        Assert.True(File.Exists(fixture), $"Не найдена сборка тестового процесса: {fixture}");
        var info = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        info.ArgumentList.Add(fixture);
        info.ArgumentList.Add(key);
        info.ArgumentList.Add(mode);
        return Process.Start(info) ?? throw new InvalidOperationException("Не удалось запустить тестовый процесс.");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PCPulse.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("PCPulse.sln");
    }
}
