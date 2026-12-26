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

        var iconStrip = BuildIconStrip();

        // 928 DIPs matches the default 1160-wide shell minus the 232-wide
        // expanded navigation. The other widths exercise two and one column.
        (double Width, double Height, int Columns, string Name)[] scenarios =
        [
            (928, 760, 3, "overview-default-three"),
            (736, 760, 2, "overview-medium-two"),
            (500, 640, 1, "overview-compact-one"),
            (560, 440, 0, "module-icons-native-scale")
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
                bool isIconStrip = scenario.Columns == 0;
                bool ready = window.IsVisible && Math.Abs(root.Bounds.Width - scenario.Width) <= 32 &&
                    (isIconStrip
                        ? VerifyNativeIcons(iconStrip, 16, 4)
                        : page.VerifyCardGeometry(scenario.Columns) && VerifyNativeIcons(page, 3, 3));
                stable = ready ? stable + 1 : 0;
                if (stable < 2)
                {
                    if (++attempts >= 80)
                        throw new InvalidOperationException($"Card geometry did not settle: {scenario.Name}, bounds={root.Bounds}.");
                    return;
                }
                if (!isIconStrip)
                {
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
                Console.WriteLine(isIconStrip
                    ? $"{scenario.Name}: {root.Bounds.Width}×{root.Bounds.Height}, native icons=16"
                    : $"{scenario.Name}: {root.Bounds.Width}×{root.Bounds.Height}, columns={scenario.Columns}, native module icons=3");
                scenarioIndex++;
                if (scenarioIndex == scenarios.Length)
                {
                    timer.Stop();
                    desktop.Shutdown(0);
                    return;
                }
                stable = attempts = 0;
                if (scenarios[scenarioIndex].Columns == 0)
                {
                    root.Children.Remove(page);
                    root.Children.Add(iconStrip);
                }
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

    private static bool VerifyNativeIcons(Control visual, int expectedCount, int expectedKinds)
    {
        var icons = visual.GetSelfAndVisualDescendants().OfType<PathIcon>()
            .Where(icon => icon.Tag is ModuleIconKind).ToArray();
        return icons.Length == expectedCount &&
            icons.Select(icon => (ModuleIconKind)icon.Tag!).Distinct().Count() == expectedKinds &&
            icons.All(icon => icon.Data is { } geometry &&
                double.IsFinite(geometry.Bounds.Width) && geometry.Bounds.Width > 0 &&
                double.IsFinite(geometry.Bounds.Height) && geometry.Bounds.Height > 0 &&
                icon.Bounds.Width > 0 && icon.Bounds.Height > 0 &&
                !icon.IsHitTestVisible && !icon.Focusable);
    }

    private static Grid BuildIconStrip()
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("140,*,*,*,*"),
            RowDefinitions = new RowDefinitions("Auto,52,52,52,52"),
            RowSpacing = 8,
            ColumnSpacing = 10,
            Margin = new Thickness(24)
        };
        void Add(Control child, int row, int column)
        {
            Grid.SetRow(child, row);
            Grid.SetColumn(child, column);
            grid.Children.Add(child);
        }

        string[] labels = ["Модуль", "18 px", "22 px", "24 px", "Карточка"];
        for (int column = 0; column < labels.Length; column++)
            Add(new TextBlock
            {
                Text = labels[column],
                Foreground = ThemeTokens.TextMuted,
                TextAlignment = column == 0 ? TextAlignment.Left : TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            }, 0, column);

        (string Id, string Name)[] modules =
        [
            ("netpulse", "NetPulse"),
            ("mempulse", "MemPulse"),
            ("diskpulse", "DiskPulse"),
            ("third-party", "Другой модуль")
        ];
        for (int index = 0; index < modules.Length; index++)
        {
            var module = modules[index];
            int row = index + 1;
            Add(new TextBlock
            {
                Text = module.Name, Foreground = ThemeTokens.TextPrimary,
                VerticalAlignment = VerticalAlignment.Center
            }, row, 0);
            Add(ModuleIcons.Create(module.Id, 18, ModuleIcons.NavigationBrush), row, 1);
            Add(ModuleIcons.CreateNavigation(module.Id), row, 2);
            Add(ModuleIcons.Create(module.Id, 24, ThemeTokens.AccentBrush), row, 3);
            var tile = ModuleIcons.CreateTile(module.Id);
            tile.VerticalAlignment = VerticalAlignment.Center;
            tile.HorizontalAlignment = HorizontalAlignment.Center;
            Add(tile, row, 4);
        }
        return grid;
    }
}
