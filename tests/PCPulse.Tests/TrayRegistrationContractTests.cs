using Xunit;

namespace PCPulse.Tests;

/// <summary>
/// Regression contract for Avalonia 12's managed/native tray lifetime.
/// No GUI or OS tray is created during these tests.
/// </summary>
public sealed class TrayRegistrationContractTests
{
    private static string Source()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCPulse.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory!.FullName, "src", "PCPulse.App", "Program.cs"));
    }

    private static string Section(string source, string start, string end)
    {
        int begin = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int finish = source.IndexOf(end, begin + start.Length, StringComparison.Ordinal);
        Assert.True(finish > begin);
        return source[begin..finish];
    }

    [Fact]
    public void TrayIcon_IsRegisteredInApplicationBeforeItIsReportedAvailable()
    {
        string source = Source();
        var ensure = Section(source, "private void EnsureTrayIcon(", "private bool IsTrayAvailable()");
        // Regression: constructing TrayIcon and setting IsVisible alone does not
        // attach a native implementation in Avalonia 12.
        Assert.Contains("TrayIcon.SetIcons(this, icons);", ensure, StringComparison.Ordinal);
        Assert.Contains("icons.Add(candidate);", ensure, StringComparison.Ordinal);
        Assert.Contains("candidate.NativeMenuExporter is null", ensure, StringComparison.Ordinal);
        Assert.True(ensure.IndexOf("icons.Add(candidate);", StringComparison.Ordinal) <
                    ensure.IndexOf("_trayIcon = candidate;", StringComparison.Ordinal));
        var available = Section(source, "private bool IsTrayAvailable()", "private static void OnUiThread");
        Assert.Contains("IsVisible: true, NativeMenuExporter: not null", available, StringComparison.Ordinal);
        Assert.Contains("TrayIcon.GetIcons(this)?.Contains(icon) == true", available, StringComparison.Ordinal);
    }

    [Fact]
    public void TrayVisibilityToggleAndShutdown_DetachOnlyOwnedIcon()
    {
        string source = Source();
        var ensure = Section(source, "private void EnsureTrayIcon(", "private bool IsTrayAvailable()");
        Assert.Contains("if (IsTrayAvailable())", ensure, StringComparison.Ordinal);
        Assert.Contains("if (candidate is not null) ReleaseTrayIcon(candidate);", ensure, StringComparison.Ordinal);
        var dispose = Section(source, "private void DisposeTrayIcon()", "private void ReleaseTrayIcon");
        Assert.Contains("_trayIcon = null;", dispose, StringComparison.Ordinal);
        Assert.Contains("ReleaseTrayIcon(icon);", dispose, StringComparison.Ordinal);
        Assert.Contains("TrayIcon.GetIcons(this)?.Remove(icon);", source, StringComparison.Ordinal);
        Assert.Contains("icon.Dispose();", source, StringComparison.Ordinal);
        Assert.DoesNotContain("TrayIcon.SetIcons(this, null)", source, StringComparison.Ordinal);

        var exit = Section(source, "async void ExitApp()", "void SetTrayVisible");
        Assert.Contains("DisposeTrayIcon();", exit, StringComparison.Ordinal);
        var visibility = Section(source, "void SetTrayVisible(bool visible)", "mainWindow = new MainWindow");
        Assert.Contains("isSmokeTest || exiting", visibility, StringComparison.Ordinal);
    }

    [Fact]
    public void NativeMenuUsesExistingAppIconAndWindowLifecycle()
    {
        string source = Source();
        var ensure = Section(source, "private void EnsureTrayIcon(", "private bool IsTrayAvailable()");
        Assert.Contains("avares://PCPulse/Assets/PCPulse.ico", ensure, StringComparison.Ordinal);
        Assert.Contains("avares://PCPulse/Assets/PCPulse.png", ensure, StringComparison.Ordinal);
        Assert.Contains("Open PCPulse", ensure, StringComparison.Ordinal);
        Assert.Contains("Открыть PCPulse", ensure, StringComparison.Ordinal);
        Assert.Contains("Выход", ensure, StringComparison.Ordinal);
        Assert.Contains("candidate.Clicked += (_, _) => OpenFromTray();", ensure, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(_trayIcon, candidate) && IsTrayAvailable()", ensure, StringComparison.Ordinal);
        Assert.Contains("ShowMainWindow(mainWindow);", ensure, StringComparison.Ordinal);
        Assert.Contains("exitApp();", ensure, StringComparison.Ordinal);

        var open = Section(source, "private static void ShowMainWindow", "private void DisposeTrayIcon");
        Assert.Contains("mainWindow.Show();", open, StringComparison.Ordinal);
        Assert.Contains("mainWindow.WindowState = WindowState.Normal;", open, StringComparison.Ordinal);
        Assert.Contains("mainWindow.Activate();", open, StringComparison.Ordinal);
    }
}
