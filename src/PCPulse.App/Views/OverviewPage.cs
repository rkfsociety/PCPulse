using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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
    private readonly WrapPanel _metricsHost;
    private readonly TextBlock _installedValue;
    private readonly TextBlock _loadedValue;
    private readonly TextBlock _attentionValue;
    private readonly Dictionary<string, (TextBlock Status, TextBlock Details)> _summaries =
        new(StringComparer.OrdinalIgnoreCase);

    public OverviewPage(ModuleManager moduleManager, Action<string> openSection, Func<string, string, string?> availableVersion)
    {
        _moduleManager = moduleManager;
        _openSection = openSection;
        _availableVersion = availableVersion;

        var header = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                ThemeTokens.PageTitle("Обзор"),
                ThemeTokens.Description("Состояние компьютера и подключённых модулей"),
                new TextBlock
                {
                    Text = $"{PulseContractVersion.GetCurrentPlatform()}  ·  Контракт PCPulse v{PulseContractVersion.Current}",
                    Foreground = ThemeTokens.TextMuted, FontSize = 12, TextWrapping = TextWrapping.Wrap
                }
            }
        };
        var refreshBtn = ThemeTokens.CreateSecondaryButton("Обновить сводки");
        PulseFeedback.ActionFeedback.Bind(refreshBtn, "Обновляю…", async () =>
        {
            await _moduleManager.RefreshAllSummariesAsync();
            Refresh();
        });

        _metricsHost = new WrapPanel { Orientation = Orientation.Horizontal };
        _installedValue = CreateValue();
        _loadedValue = CreateValue();
        _attentionValue = CreateValue();
        _metricsHost.Children.Add(MetricCard("Установлено", _installedValue, "Все локальные модули"));
        _metricsHost.Children.Add(MetricCard("Работает", _loadedValue, "Загруженные модули"));
        _metricsHost.Children.Add(MetricCard("Требуют внимания", _attentionValue, "Ошибки или предупреждения"));
        _metricsHost.SizeChanged += (_, e) => SizeCards(_metricsHost, e.NewSize.Width, 156);

        var sectionHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        sectionHeader.Children.Add(ThemeTokens.SectionTitle("Модули"));
        Grid.SetColumn(refreshBtn, 1);
        sectionHeader.Children.Add(refreshBtn);
        refreshBtn.VerticalAlignment = VerticalAlignment.Center;

        _cardsHost = new WrapPanel { Orientation = Orientation.Horizontal };
        _cardsHost.SizeChanged += (_, e) => SizeCards(_cardsHost, e.NewSize.Width, 320);

        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Margin = new Thickness(24),
                Spacing = 20,
                Children = { header, _metricsHost, sectionHeader, _cardsHost }
            }
        };

        Refresh();
    }

    private static TextBlock CreateValue() => new()
    {
        FontSize = 32, FontWeight = FontWeight.SemiBold, Foreground = ThemeTokens.TextPrimary
    };

    private static Border MetricCard(string title, TextBlock value, string description)
    {
        var card = ThemeTokens.CreateCard(new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = title, FontSize = 14, Foreground = ThemeTokens.TextMuted, TextWrapping = TextWrapping.Wrap },
                value,
                new TextBlock { Text = description, FontSize = 12, Foreground = ThemeTokens.TextMuted, TextWrapping = TextWrapping.Wrap }
            }
        }, new Thickness(16));
        card.Margin = new Thickness(0, 0, HostLayout.CardGap, HostLayout.CardGap);
        return card;
    }

    private void RefreshMetrics()
    {
        var modules = _moduleManager.Modules;
        if (!_moduleManager.InitialLoadComplete)
        {
            _installedValue.Text = _loadedValue.Text = _attentionValue.Text = "—";
            _loadedValue.Foreground = _attentionValue.Foreground = ThemeTokens.TextPrimary;
            return;
        }
        var loaded = modules.Count(m => m.State == ModuleRuntimeState.Loaded);
        var attention = modules.Count(m => (m.State is ModuleRuntimeState.Faulted
            or ModuleRuntimeState.IncompatiblePlatform or ModuleRuntimeState.IncompatibleContract) ||
            (m.State == ModuleRuntimeState.Loaded &&
            (m.LastSummary?.Severity is PulseStatusSeverity.Warning or PulseStatusSeverity.Attention)));
        _installedValue.Text = modules.Count.ToString();
        _loadedValue.Text = loaded.ToString();
        _loadedValue.Foreground = loaded > 0 ? ThemeTokens.SuccessBrush : ThemeTokens.TextPrimary;
        _attentionValue.Text = attention.ToString();
        _attentionValue.Foreground = attention > 0 ? ThemeTokens.WarningBrush : ThemeTokens.TextPrimary;
    }

    public void RefreshSummary(string moduleId)
    {
        if (_summaries.TryGetValue(moduleId, out var fields) && _moduleManager.GetLoadedModule(moduleId) is { } handle)
        {
            UpdateSummary(handle, fields.Status, fields.Details);
            RefreshMetrics();
        }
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
            ModuleRuntimeState.IncompatiblePlatform or ModuleRuntimeState.IncompatibleContract => ThemeTokens.WarningBrush,
            _ => ThemeTokens.TextMuted
        };

        status.Text = handle.State switch
        {
            ModuleRuntimeState.Loaded => handle.LastSummary?.Headline ?? "Модуль готов к работе",
            ModuleRuntimeState.Disabled => "Отключён пользователем",
            ModuleRuntimeState.Faulted => $"Ошибка: {handle.ErrorMessage}",
            ModuleRuntimeState.IncompatiblePlatform => $"Несовместим с ОС: {handle.ErrorMessage}",
            ModuleRuntimeState.IncompatibleContract => $"Несовместим с версией контракта: {handle.ErrorMessage}",
            _ => "Неизвестный статус"
        };
        status.Foreground = statusBrush;
        details.Text = handle.State == ModuleRuntimeState.Loaded ? handle.LastSummary?.Details : null;
        details.IsVisible = !string.IsNullOrWhiteSpace(details.Text);
    }

    public void Refresh()
    {
        var modules = _moduleManager.Modules;
        RefreshMetrics();

        _summaries.Clear();
        _cardsHost.Children.Clear();
        if (modules.Count == 0)
        {
            var emptyStack = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    ThemeTokens.SectionTitle(_moduleManager.InitialLoadComplete ? "Модули ещё не установлены" : "Загрузка модулей"),
                    ThemeTokens.Description(_moduleManager.InitialLoadComplete
                        ? "Установите MemPulse, DiskPulse или NetPulse из каталога либо подключите локальный пакет ZIP."
                        : "Список и показатели появятся после завершения начальной загрузки.")
                }
            };
            var goModules = ThemeTokens.CreatePrimaryButton("Открыть каталог");
            goModules.Click += (_, _) => _openSection("nav:modules");
            if (_moduleManager.InitialLoadComplete) emptyStack.Children.Add(goModules);
            var card = ThemeTokens.CreateCard(emptyStack);
            card.Margin = new Thickness(0, 0, HostLayout.CardGap, HostLayout.CardGap);
            _cardsHost.Children.Add(card);
        }
        else
        {
            foreach (var handle in modules)
            {
                var cardGrid = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 16 };
                var info = new StackPanel { Spacing = 8 };
                var titleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
                titleRow.Children.Add(ThemeTokens.SectionTitle(handle.Record.Name));
                var version = new TextBlock
                {
                    Text = $"v{handle.Record.Version}", Foreground = ThemeTokens.TextMuted,
                    FontSize = 12, VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(version, 1);
                titleRow.Children.Add(version);
                info.Children.Add(titleRow);

                var status = new TextBlock { FontSize = 18, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
                var details = ThemeTokens.Description("");
                UpdateSummary(handle, status, details);
                _summaries[handle.Record.Id] = (status, details);
                info.Children.Add(new Border { Height = 1, Background = ThemeTokens.BorderBrush, Margin = new Thickness(0, 2) });
                info.Children.Add(status);
                info.Children.Add(details);

                if (_availableVersion(handle.Record.Id, handle.Record.Version) is { } available)
                {
                    info.Children.Add(new TextBlock
                    {
                        Text = $"Доступно обновление v{available}", Foreground = ThemeTokens.AccentBrush,
                        FontSize = 13, TextWrapping = TextWrapping.Wrap
                    });
                }

                cardGrid.Children.Add(info);
                bool loaded = handle.State == ModuleRuntimeState.Loaded;
                var openBtn = ThemeTokens.CreateSecondaryButton(loaded ? "Открыть модуль  ›" : "Управление  ›");
                openBtn.Click += (_, _) => _openSection(loaded ? $"module:{handle.Record.Id}" : "nav:modules");
                Grid.SetRow(openBtn, 1);
                cardGrid.Children.Add(openBtn);
                var card = ThemeTokens.CreateCard(cardGrid);
                card.Margin = new Thickness(0, 0, HostLayout.CardGap, HostLayout.CardGap);
                _cardsHost.Children.Add(card);
            }
        }
        SizeCards(_metricsHost, _metricsHost.Bounds.Width, 156);
        SizeCards(_cardsHost, _cardsHost.Bounds.Width, 320);
    }

    private static void SizeCards(WrapPanel host, double width, double minWidth)
    {
        if (width <= 0) return;
        // Каждый дочерний Border имеет одинаковый правый margin, учитываем
        // его даже у последней карточки, чтобы WrapPanel не переносил её.
        double cardWidth = HostLayout.OverviewCardWidth(width, host.Children.Count, minWidth);
        foreach (var card in host.Children.OfType<Border>()) card.Width = cardWidth;
    }
}
