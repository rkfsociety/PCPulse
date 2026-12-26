using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PCPulse.App.Services;
using PCPulse.App.Views;
using PCPulse.Contracts;
using PCPulse.Core.Modules;

namespace PCPulse.VisualProbe;

// Test-only executable. It never creates a ModuleManager, host data root,
// HTTP client, tray, updater, or real telemetry sampler.
internal static class Program
{
    internal static string OutputDirectory { get; private set; } = "";

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length != 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            Console.Error.WriteLine("Specify one explicit synthetic screenshot output directory.");
            return 2;
        }
        OutputDirectory = Path.GetFullPath(args[0]);
        Directory.CreateDirectory(OutputDirectory);
        return AppBuilder.Configure<VisualProbeApplication>()
            .UsePlatformDetect()
            .StartWithClassicDesktopLifetime(Array.Empty<string>());
    }
}

internal sealed class VisualProbeApplication : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme
        {
            Palettes = { [ThemeVariant.Dark] = new ColorPaletteResources { Accent = Color.Parse("#35B8EA") } }
        });
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            throw new InvalidOperationException("The native desktop lifetime is required.");

        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        OverviewModuleSnapshot[] modules =
        [
            new("netpulse", "NetPulse", "1.4.0", ModuleRuntimeState.Loaded,
                new PulseStatusSummary("Загрузка: 84,6 Мбит/с", "Отдача: 12,9 Мбит/с · пример")),
            new("mempulse", "MemPulse", "1.3.1", ModuleRuntimeState.Loaded,
                new PulseStatusSummary("ОЗУ: 11,2 из 16,0 ГБ", "70 % · пример")),
            new("diskpulse", "DiskPulse", "1.5.0", ModuleRuntimeState.Loaded,
                new PulseStatusSummary("Диск D: почти заполнен", "Свободно 7,1 ГБ · пример",
                    PulseStatusSeverity.Warning))
        ];
        var page = new OverviewPage(
            () => modules,
            id => modules.FirstOrDefault(module => module.Id == id),
            () => true,
            () => Task.CompletedTask,
            _ => { },
            (_, _) => null);
        var banner = new TextBlock
        {
            Text = "СИНТЕТИЧЕСКИЙ СТЕНД · НЕ ДАННЫЕ КОМПЬЮТЕРА",
            Foreground = ThemeTokens.TextMuted,
            FontSize = 12,
            Margin = new Thickness(24, 8),
            TextWrapping = TextWrapping.Wrap
        };
        DockPanel.SetDock(banner, Dock.Top);
        var root = new DockPanel
        {
            Background = ThemeTokens.WindowBackground,
            Children = { banner, page }
        };

        // 928 DIPs matches the default 1160-wide shell minus the 232-wide
        // expanded navigation. The other widths exercise two and one column.
        (double Width, double Height, int Columns, string Name)[] scenarios =
        [
            (928, 760, 3, "overview-default-three"),
            (736, 760, 2, "overview-medium-two"),
            (500, 640, 1, "overview-compact-one")
        ];
        var window = new Window
        {
            Title = "PCPulse · synthetic visual probe",
            Width = scenarios[0].Width,
            Height = scenarios[0].Height,
            Background = ThemeTokens.WindowBackground,
            Content = root
        };
        desktop.MainWindow = window;

        int scenarioIndex = 0, attempts = 0, stable = 0;
        bool verifiedMissingSummary = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) =>
        {
            try
            {
                var scenario = scenarios[scenarioIndex];
                // Let native layout complete after every resize. Do not render
                // detached controls or reuse a previous width's frame.
                bool ready = window.IsVisible && Math.Abs(root.Bounds.Width - scenario.Width) <= 32 &&
                    page.VerifyCardGeometry(scenario.Columns);
                stable = ready ? stable + 1 : 0;
                if (stable < 2)
                {
                    if (++attempts >= 80)
                        throw new InvalidOperationException($"Card geometry did not settle: {scenario.Name}, bounds={root.Bounds}.");
                    return;
                }
                string?[] Labels() => page.GetSelfAndVisualDescendants().OfType<TextBlock>()
                    .Select(label => label.Text).ToArray();
                var labels = Labels();
                if (labels.Count(label => label == "Работает") < 4 ||
                    !labels.Contains("Диск D: почти заполнен") ||
                    labels.Count(label => label == "3") < 2 || !labels.Contains("1"))
                    throw new InvalidOperationException("Loaded lifecycle, warning summary and honest counts must coexist.");
                if (!verifiedMissingSummary)
                {
                    var previous = modules[1];
                    modules[1] = previous with { Summary = null };
                    page.RefreshSummary(previous.Id);
                    var missingLabels = Labels();
                    if (!missingLabels.Contains("Сводка ещё не получена") ||
                        missingLabels.Count(label => label == "Работает") < 4)
                        throw new InvalidOperationException("A missing measurement must not mark a loaded module stopped.");
                    modules[1] = previous;
                    page.RefreshSummary(previous.Id);
                    verifiedMissingSummary = true;
                    stable = 0; // let the actual restored fixture layout settle
                    return;
                }

                using (var bitmap = new RenderTargetBitmap(
                    new PixelSize((int)Math.Ceiling(root.Bounds.Width), (int)Math.Ceiling(root.Bounds.Height)),
                    new Vector(96, 96)))
                using (var stream = new FileStream(
                    Path.Combine(Program.OutputDirectory, scenario.Name + ".png"), FileMode.CreateNew))
                {
                    bitmap.Render(root);
                    bitmap.Save(stream, new PngBitmapEncoderOptions());
                    stream.Flush();
                    if (stream.Length < 1024)
                        throw new InvalidOperationException("Native screenshot was empty.");
                }
                Console.WriteLine($"{scenario.Name}: {root.Bounds.Width}×{root.Bounds.Height}, columns={scenario.Columns}");
                scenarioIndex++;
                if (scenarioIndex == scenarios.Length)
                {
                    timer.Stop();
                    desktop.Shutdown(0);
                    return;
                }
                stable = attempts = 0;
                window.Width = scenarios[scenarioIndex].Width;
                window.Height = scenarios[scenarioIndex].Height;
            }
            catch (Exception ex)
            {
                timer.Stop();
                Console.Error.WriteLine(ex);
                desktop.Shutdown(1);
            }
        };
        window.Opened += (_, _) => timer.Start();
        base.OnFrameworkInitializationCompleted();
    }
}
