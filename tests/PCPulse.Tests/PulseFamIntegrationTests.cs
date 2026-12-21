using PCPulse.Core.Logging;
using PCPulse.Core.Modules;
using PCPulse.Core.Platform;
using PCPulse.Contracts;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PulseFeedback;
using Avalonia.Threading;
using Xunit;

namespace PCPulse.Tests;

public sealed class PulseFamIntegrationTests
{
    [PulsePackagesFact]
    public async Task PublishedModules_CanInstallReplaceDisableAndRemoveWithoutDeletingData()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                AppBuilder.Configure<Application>().UsePlatformDetect().SetupWithoutStarting();
                using var stop = new CancellationTokenSource();
                Dispatcher.UIThread.Post(async () =>
                {
                    try { await RunLifecycleAsync(); completion.TrySetResult(); }
                    catch (Exception ex) { completion.TrySetException(ex); }
                    finally { stop.Cancel(); }
                });
                Dispatcher.UIThread.MainLoop(stop.Token);
            }
            catch (Exception ex) { completion.TrySetException(ex); }
        }) { IsBackground = true };
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromMinutes(2));
    }

    private static async Task RunLifecycleAsync()
    {
        var button = new Button { Content = "Проверить релизы" };
        var status = new TextBlock();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        ActionFeedback.Bind(button, "Проверяю релизы…", () => { calls++; return completion.Task; }, status);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(button.IsEnabled);
        Assert.Equal("Проверяю релизы…", button.Content);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, calls);
        completion.SetResult();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Assert.True(button.IsEnabled);
        Assert.Equal("Проверить релизы", button.Content);
        var root = Directory.CreateTempSubdirectory("pcpulse-integration-").FullName;
        try
        {
            var paths = new PulsePaths(root);
            paths.EnsureCreated();
            await using var manager = new ModuleManager(paths, new Version(0, 2, 8),
                new StubDialogs(), new PulseFileLogger(paths.LogsDirectory, "test"));
            foreach (var id in new[] { "mempulse", "diskpulse", "netpulse" })
            {
                var packages = Environment.GetEnvironmentVariable("PULSE_MODULE_PACKAGES")!;
                bool local = Environment.GetEnvironmentVariable("PULSE_LOCAL_MODULES") == "1";
                var current = Directory.GetFiles(Path.Combine(packages, "current"), id + "-module-*-win-x64.zip").Single();
                var previous = local ? current : Directory.GetFiles(Path.Combine(packages, "previous"), id + "-module-*-win-x64.zip").Single();
                var data = paths.GetModuleDataDirectory(id);
                Directory.CreateDirectory(data);
                var sentinel = Path.Combine(data, "preserve.txt");
                await File.WriteAllTextAsync(sentinel, "user data");
                var first = await manager.InstallFromZipAsync(previous);
                Assert.Equal(id, first.Id);
                Assert.Equal(ModuleRuntimeState.Loaded, manager.GetLoadedModule(id)!.State);
                Assert.True(manager.GetOrCreateView(id) is not null, $"{id}: {manager.GetLoadedModule(id)?.ErrorMessage}");
                if (!local)
                {
                    var replacement = await manager.InstallFromZipAsync(current);
                    Assert.NotEqual(first.InstallDirectory, replacement.InstallDirectory);
                    Assert.True(Version.Parse(replacement.Version) > Version.Parse(first.Version));
                }
                Assert.True(manager.GetOrCreateView(id) is not null, $"{id}: {manager.GetLoadedModule(id)?.ErrorMessage}");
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
