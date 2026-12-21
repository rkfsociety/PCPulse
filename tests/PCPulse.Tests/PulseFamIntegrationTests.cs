using PCPulse.Core.Logging;
using PCPulse.Core.Modules;
using PCPulse.Core.Platform;
using PCPulse.Contracts;
using Xunit;

namespace PCPulse.Tests;

public sealed class PulseFamIntegrationTests
{
    [PulsePackagesFact]
    public async Task PublishedModules_CanInstallReplaceDisableAndRemoveWithoutDeletingData()
    {
        var root = Directory.CreateTempSubdirectory("pcpulse-integration-").FullName;
        try
        {
            var paths = new PulsePaths(root);
            paths.EnsureCreated();
            await using var manager = new ModuleManager(paths, new Version(0, 2, 5),
                new StubDialogs(), new PulseFileLogger(paths.LogsDirectory, "test"));
            foreach (var id in new[] { "mempulse", "diskpulse", "netpulse" })
            {
                var archive = Directory.GetFiles(Environment.GetEnvironmentVariable("PULSE_MODULE_PACKAGES")!, id + "-module-*-win-x64.zip").Single();
                var data = paths.GetModuleDataDirectory(id);
                Directory.CreateDirectory(data);
                var sentinel = Path.Combine(data, "preserve.txt");
                await File.WriteAllTextAsync(sentinel, "user data");
                var first = await manager.InstallFromZipAsync(archive);
                Assert.Equal(id, first.Id);
                Assert.Equal(ModuleRuntimeState.Loaded, manager.GetLoadedModule(id)!.State);
                var replacement = await manager.InstallFromZipAsync(archive);
                Assert.NotEqual(first.InstallDirectory, replacement.InstallDirectory);
                await manager.SetModuleEnabledAsync(id, false);
                await manager.SetModuleEnabledAsync(id, true);
                await manager.UninstallModuleAsync(id);
                Assert.Equal("user data", await File.ReadAllTextAsync(sentinel));
            }
        }
        finally
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class StubDialogs : IPulseDialogService
    {
        public Task ShowInfoAsync(string title, string message, CancellationToken ct = default) => Task.CompletedTask;
        public Task ShowErrorAsync(string title, string message, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> ConfirmAsync(string title, string message, string confirmText = "Продолжить", string cancelText = "Отмена", bool isDestructive = false, CancellationToken ct = default) => Task.FromResult(false);
    }
}

public sealed class PulsePackagesFactAttribute : FactAttribute
{
    public PulsePackagesFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PULSE_MODULE_PACKAGES")))
            Skip = "Published module packages were not supplied.";
    }
}
