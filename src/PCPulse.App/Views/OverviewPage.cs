using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PCPulse.App.Services;
using PCPulse.Contracts;
using PCPulse.Core.Modules;

namespace PCPulse.App.Views;

internal sealed class OverviewPage : UserControl
{
    private readonly ModuleManager _moduleManager;
    private readonly Action<string> _openSection;
    private readonly Func<string, string, string?> _availableVersion;
    private readonly WrapPanel _cardsHost;
    private readonly TextBlock _statsText;
    private readonly Dictionary<string, (TextBlock Status, TextBlock Details)> _summaries =
        new(StringComparer.OrdinalIgnoreCase);

    public OverviewPage(ModuleManager moduleManager, Action<string> openSection, Func<string, string, string?> availableVersion)
    {
        _moduleManager = moduleManager;
        _openSection = openSection;
        _availableVersion = availableVersion;

        var title = new TextBlock
        {
            Text = "Обзор экосистемы",
            FontSize = 24,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.TextPrimary
        };

        _statsText = new TextBlock
        {
            FontSize = 14,
            Foreground = ThemeTokens.TextMuted,
            TextWrapping = TextWrapping.Wrap
        };

        var refreshBtn = ThemeTokens.CreateSecondaryButton("Обновить сводки");
        refreshBtn.Click += async (_, _) =>
        {
            await _moduleManager.RefreshAllSummariesAsync();
            Refresh();
        };

        var headerRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto")
        };
        var titleStack = new StackPanel { Spacing = 6, Children = { title, _statsText } };
        Grid.SetColumn(titleStack, 0);
        Grid.SetColumn(refreshBtn, 1);
        refreshBtn.VerticalAlignment = VerticalAlignment.Top;
        headerRow.Children.Add(titleStack);
        headerRow.Children.Add(refreshBtn);

        _cardsHost = new WrapPanel { Orientation = Orientation.Horizontal };
        _cardsHost.SizeChanged += (_, e) => SizeCards(e.NewSize.Width);

        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(28, 24),
                Spacing = 18,
                Children = { headerRow, _cardsHost }
            }
        };

        Refresh();
    }

    public void RefreshSummary(string moduleId)
    {
        if (_summaries.TryGetValue(moduleId, out var fields) && _moduleManager.GetLoadedModule(moduleId) is { } handle)
            UpdateSummary(handle, fields.Status, fields.Details);
    }

    private static void UpdateSummary(LoadedModuleHandle handle, TextBlock status, TextBlock details)
    {
        var statusBrush = handle.State switch
        {
            ModuleRuntimeState.Loaded => handle.LastSummary?.Severity switch
            {
                PulseStatusSeverity.Warning => ThemeTokens.WarningBrush,
                PulseStatusSeverity.Attention => ThemeTokens.DangerBrush,
                _ => ThemeTokens.SuccessBrush
            },
            ModuleRuntimeState.Faulted => ThemeTokens.DangerBrush,
            _ => ThemeTokens.TextMuted
        };

        var statusLine = handle.State switch
        {
            ModuleRuntimeState.Loaded => handle.LastSummary?.Headline ?? "Модуль готов к работе",
            ModuleRuntimeState.Disabled => "Отключён пользователем",
            ModuleRuntimeState.Faulted => $"Ошибка: {handle.ErrorMessage}",
            ModuleRuntimeState.IncompatiblePlatform => $"Несовместим с ОС: {handle.ErrorMessage}",
            ModuleRuntimeState.IncompatibleContract => $"Несовместим с версией контракта: {handle.ErrorMessage}",
            _ => "Неизвестный статус"
        };

        status.Text = statusLine;
        status.Foreground = statusBrush;
        details.Text = handle.LastSummary?.Details;
        details.IsVisible = !string.IsNullOrWhiteSpace(details.Text);
    }

    public void Refresh()
    {
        var modules = _moduleManager.Modules;
        var loadedCount = modules.Count(m => m.State == ModuleRuntimeState.Loaded);
        var platform = PulseContractVersion.GetCurrentPlatform();
        _statsText.Text = $"Платформа: {platform} • Активных модулей: {loadedCount} • Контракт PCPulse v{PulseContractVersion.Current}";

        _summaries.Clear();
        _cardsHost.Children.Clear();
        if (modules.Count == 0)
        {
            var emptyStack = new StackPanel { Spacing = 12 };
            emptyStack.Children.Add(new TextBlock
            {
                Text = "Модули ещё не установлены",
                FontSize = 17,
                FontWeight = FontWeight.SemiBold,
                Foreground = ThemeTokens.TextPrimary
            });
            emptyStack.Children.Add(new TextBlock
            {
                Text = "Перейдите в раздел «Модули», чтобы установить MemPulse, DiskPulse или подключить локальный пакет .zip.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeTokens.TextMuted
            });
            var goModules = ThemeTokens.CreatePrimaryButton("Открыть каталог модулей");
            goModules.Click += (_, _) => _openSection("nav:modules");
            emptyStack.Children.Add(goModules);
            _cardsHost.Children.Add(ThemeTokens.CreateCard(emptyStack));
            return;
        }

        foreach (var handle in modules)
        {
            var cardGrid = new Grid
            {
                RowDefinitions = new RowDefinitions("*,Auto"),
                RowSpacing = 12
            };

            var info = new StackPanel { Spacing = 5 };
            info.Children.Add(new TextBlock
            {
                Text = $"{handle.Record.Name}  v{handle.Record.Version}",
                FontSize = 17,
                FontWeight = FontWeight.SemiBold,
                Foreground = ThemeTokens.TextPrimary
            });

            var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var details = new TextBlock
            {
                Foreground = ThemeTokens.TextMuted,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap
            };
            UpdateSummary(handle, status, details);
            _summaries[handle.Record.Id] = (status, details);
            info.Children.Add(status);
            info.Children.Add(details);

            Grid.SetColumn(info, 0);
            cardGrid.Children.Add(info);

            if (handle.State == ModuleRuntimeState.Loaded)
            {
                var openBtn = ThemeTokens.CreatePrimaryButton("Открыть");
                openBtn.VerticalAlignment = VerticalAlignment.Center;
                openBtn.Click += (_, _) => _openSection($"module:{handle.Record.Id}");
                Grid.SetRow(openBtn, 1);
                cardGrid.Children.Add(openBtn);
            }
            else
            {
                var manageBtn = ThemeTokens.CreateSecondaryButton("Управление");
                manageBtn.VerticalAlignment = VerticalAlignment.Center;
                manageBtn.Click += (_, _) => _openSection("nav:modules");
                Grid.SetRow(manageBtn, 1);
                cardGrid.Children.Add(manageBtn);
            }

            if (_availableVersion(handle.Record.Id, handle.Record.Version) is { } version)
            {
                info.Children.Add(new TextBlock { Text = $"Доступно обновление v{version}", Foreground = ThemeTokens.AccentBrush });
            }
            var card = ThemeTokens.CreateCard(cardGrid);
            card.Margin = new Thickness(0, 0, 12, 12);
            _cardsHost.Children.Add(card);
        }
        SizeCards(_cardsHost.Bounds.Width);
    }

    private void SizeCards(double width)
    {
        if (width <= 0) return;
        double cardWidth = width >= 700 ? Math.Min(520, (width - 24) / 2) : Math.Min(760, width - 12);
        foreach (var card in _cardsHost.Children.OfType<Border>()) card.Width = Math.Max(1, cardWidth);
    }
}
