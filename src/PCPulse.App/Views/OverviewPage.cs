using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using PCPulse.App.Services;
using PCPulse.Contracts;
using PCPulse.Core.Modules;

namespace PCPulse.App.Views;

// Presentation-only data: no contract changes and no module execution
// in the native visual fixture.
internal sealed record OverviewModuleSnapshot(
    string Id,
    string Name,
    string Version,
    ModuleRuntimeState State,
    PulseStatusSummary? Summary,
    string? ErrorMessage = null,
    bool Enabled = true)
{
    internal static OverviewModuleSnapshot FromHandle(LoadedModuleHandle handle) => new(
        handle.Record.Id, handle.Record.Name, handle.Record.Version,
        handle.State, handle.LastSummary, handle.ErrorMessage, handle.Record.Enabled);
}

internal sealed class OverviewPage : UserControl
{
    private readonly Func<IReadOnlyList<OverviewModuleSnapshot>> _readModules;
    private readonly Func<string, OverviewModuleSnapshot?> _readModule;
    private readonly Func<bool> _initialLoadComplete;
    private readonly Func<Task> _refreshAll;
    private readonly Action<string> _openSection;
    private readonly Func<string, string, string?> _availableVersion;
    private readonly WrapPanel _cardsHost;
    private readonly WrapPanel _metricsHost;
    private readonly TextBlock _installedValue;
    private readonly TextBlock _loadedValue;
    private readonly TextBlock _attentionValue;
    private readonly Dictionary<string, (Border Badge, TextBlock BadgeLabel, TextBlock Status, TextBlock Details)> _summaries =
        new(StringComparer.OrdinalIgnoreCase);

    public OverviewPage(ModuleManager moduleManager, Action<string> openSection, Func<string, string, string?> availableVersion)
        : this(
            () => moduleManager.Modules.Select(OverviewModuleSnapshot.FromHandle).ToArray(),
            id => moduleManager.GetLoadedModule(id) is { } handle
                ? OverviewModuleSnapshot.FromHandle(handle) : null,
            () => moduleManager.InitialLoadComplete,
            () => moduleManager.RefreshAllSummariesAsync(),
            openSection, availableVersion)
    {
    }

    internal OverviewPage(
        Func<IReadOnlyList<OverviewModuleSnapshot>> readModules,
        Func<string, OverviewModuleSnapshot?> readModule,
        Func<bool> initialLoadComplete,
        Func<Task> refreshAll,
        Action<string> openSection,
        Func<string, string, string?> availableVersion)
    {
        _readModules = readModules;
        _readModule = readModule;
        _initialLoadComplete = initialLoadComplete;
        _refreshAll = refreshAll;
        _openSection = openSection;
        _availableVersion = availableVersion;

        var header = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                ThemeTokens.PageTitle("Обзор системы"),
                ThemeTokens.Description("Состояние компьютера и подключённых модулей")
            }
        };
        var refreshBtn = ThemeTokens.CreateSecondaryButton("Обновить");
        ToolTip.SetTip(refreshBtn, "Обновить сводки всех активных модулей");
        Avalonia.Automation.AutomationProperties.SetName(refreshBtn, "Обновить сводки");
        PulseFeedback.ActionFeedback.Bind(refreshBtn, "Обновляю…", async () =>
        {
            await _refreshAll();
            Refresh();
        });

        var pageHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        pageHeader.Children.Add(header);
        Grid.SetColumn(refreshBtn, 1);
        refreshBtn.VerticalAlignment = VerticalAlignment.Top;
        pageHeader.Children.Add(refreshBtn);

        _metricsHost = new WrapPanel { Orientation = Orientation.Horizontal };
        _installedValue = CreateValue();
        _loadedValue = CreateValue();
        _attentionValue = CreateValue();
        _metricsHost.Children.Add(MetricCard("Установлено", _installedValue, "Все локальные модули"));
        _metricsHost.Children.Add(MetricCard("Работает", _loadedValue, "Загруженные модули"));
        _metricsHost.Children.Add(MetricCard("Требуют внимания", _attentionValue, "Ошибки или предупреждения"));
        _metricsHost.SizeChanged += (_, e) => SizeCards(_metricsHost, e.NewSize.Width, HostLayout.OverviewMetricMinWidth);

        _cardsHost = new WrapPanel { Orientation = Orientation.Horizontal };
        _cardsHost.SizeChanged += (_, e) => SizeCards(_cardsHost, e.NewSize.Width, HostLayout.OverviewModuleMinWidth);

        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Margin = new Thickness(24),
                Spacing = 14,
                Children = { pageHeader, _metricsHost, ThemeTokens.SectionTitle("Модули"), _cardsHost }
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
        var modules = _readModules();
        if (!_initialLoadComplete())
        {
            _installedValue.Text = _loadedValue.Text = _attentionValue.Text = "—";
            _loadedValue.Foreground = _attentionValue.Foreground = ThemeTokens.TextPrimary;
            return;
        }
        var loaded = modules.Count(m => m.State == ModuleRuntimeState.Loaded);
        var attention = modules.Count(m => (m.State is ModuleRuntimeState.Faulted
            or ModuleRuntimeState.IncompatiblePlatform or ModuleRuntimeState.IncompatibleContract) ||
            (m.State == ModuleRuntimeState.Loaded &&
            (m.Summary?.Severity is PulseStatusSeverity.Warning or PulseStatusSeverity.Attention)));
        _installedValue.Text = modules.Count.ToString();
        _loadedValue.Text = loaded.ToString();
        _loadedValue.Foreground = loaded > 0 ? ThemeTokens.SuccessBrush : ThemeTokens.TextPrimary;
        _attentionValue.Text = attention.ToString();
        _attentionValue.Foreground = attention > 0 ? ThemeTokens.WarningBrush : ThemeTokens.TextPrimary;
    }

    public void RefreshSummary(string moduleId)
    {
        if (_summaries.TryGetValue(moduleId, out var fields) && _readModule(moduleId) is { } handle)
        {
            UpdateSummary(handle, fields.Badge, fields.BadgeLabel, fields.Status, fields.Details);
            RefreshMetrics();
        }
    }

    private static void UpdateSummary(OverviewModuleSnapshot handle, Border badge, TextBlock badgeLabel, TextBlock status, TextBlock details)
    {
        // Runtime lifecycle is not the same thing as the severity of telemetry.
        // A loaded module can report a warning; missing summary is not a measurement.
        var (lifecycle, lifecycleBrush) = handle.State switch
        {
            ModuleRuntimeState.Loaded => ("Работает", ThemeTokens.SuccessBrush),
            ModuleRuntimeState.Disabled when handle.Enabled => ("Не загружен", ThemeTokens.TextMuted),
            ModuleRuntimeState.Disabled => ("Отключён", ThemeTokens.TextMuted),
            ModuleRuntimeState.Faulted => ("Ошибка", ThemeTokens.DangerBrush),
            ModuleRuntimeState.IncompatiblePlatform or ModuleRuntimeState.IncompatibleContract => ("Несовместим", ThemeTokens.WarningBrush),
            _ => ("Неизвестно", ThemeTokens.TextMuted)
        };
        badgeLabel.Text = lifecycle;
        badgeLabel.Foreground = lifecycleBrush;
        badge.BorderBrush = lifecycleBrush;

        var statusBrush = handle.State switch
        {
            ModuleRuntimeState.Loaded => handle.Summary?.Severity switch
            {
                PulseStatusSeverity.Warning => ThemeTokens.WarningBrush,
                PulseStatusSeverity.Attention => ThemeTokens.DangerBrush,
                PulseStatusSeverity.Info => ThemeTokens.AccentBrush,
                null => ThemeTokens.TextMuted,
                _ => ThemeTokens.TextPrimary
            },
            ModuleRuntimeState.Faulted => ThemeTokens.DangerBrush,
            ModuleRuntimeState.IncompatiblePlatform or ModuleRuntimeState.IncompatibleContract => ThemeTokens.WarningBrush,
            _ => ThemeTokens.TextMuted
        };

        status.Text = handle.State switch
        {
            ModuleRuntimeState.Loaded => handle.Summary?.Headline ?? "Сводка ещё не получена",
            ModuleRuntimeState.Disabled when handle.Enabled => "Модуль ещё не загружен",
            ModuleRuntimeState.Disabled => "Отключён пользователем",
            ModuleRuntimeState.Faulted => $"Ошибка: {handle.ErrorMessage}",
            ModuleRuntimeState.IncompatiblePlatform => $"Несовместим с ОС: {handle.ErrorMessage}",
            ModuleRuntimeState.IncompatibleContract => $"Несовместим с версией контракта: {handle.ErrorMessage}",
            _ => "Неизвестный статус"
        };
        status.Foreground = statusBrush;
        details.Text = handle.State == ModuleRuntimeState.Loaded ? handle.Summary?.Details : null;
        details.IsVisible = !string.IsNullOrWhiteSpace(details.Text);
    }

    public void Refresh()
    {
        var modules = _readModules();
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
                    ThemeTokens.SectionTitle(_initialLoadComplete() ? "Модули ещё не установлены" : "Загрузка модулей"),
                    ThemeTokens.Description(_initialLoadComplete()
                        ? "Установите MemPulse, DiskPulse или NetPulse из каталога либо подключите локальный пакет ZIP."
                        : "Список и показатели появятся после завершения начальной загрузки.")
                }
            };
            var goModules = ThemeTokens.CreatePrimaryButton("Открыть каталог");
            goModules.Click += (_, _) => _openSection("nav:modules");
            if (_initialLoadComplete()) emptyStack.Children.Add(goModules);
            var card = ThemeTokens.CreateCard(emptyStack);
            card.Margin = new Thickness(0, 0, HostLayout.CardGap, HostLayout.CardGap);
            _cardsHost.Children.Add(card);
        }
        else
        {
            foreach (var handle in modules)
            {
                var cardGrid = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 12 };
                var info = new StackPanel { Spacing = 8 };
                var titleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
                titleRow.Children.Add(ModuleIcons.CreateTile(handle.Id));
                var title = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        ThemeTokens.SectionTitle(handle.Name),
                        new TextBlock
                        {
                            Text = $"v{handle.Version}", Foreground = ThemeTokens.TextMuted,
                            FontSize = 12, TextWrapping = TextWrapping.Wrap
                        }
                    }
                };
                Grid.SetColumn(title, 1);
                titleRow.Children.Add(title);
                var badgeLabel = new TextBlock { FontSize = 11, FontWeight = FontWeight.SemiBold };
                var badge = new Border
                {
                    Child = badgeLabel, Background = ThemeTokens.CardAltBackground,
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(7, 4), VerticalAlignment = VerticalAlignment.Top
                };
                Grid.SetColumn(badge, 2);
                titleRow.Children.Add(badge);
                info.Children.Add(titleRow);

                var status = new TextBlock { FontSize = 18, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
                var details = ThemeTokens.Description("");
                UpdateSummary(handle, badge, badgeLabel, status, details);
                _summaries[handle.Id] = (badge, badgeLabel, status, details);
                info.Children.Add(new Border { Height = 1, Background = ThemeTokens.BorderBrush, Margin = new Thickness(0, 2) });
                info.Children.Add(status);
                info.Children.Add(details);

                if (_availableVersion(handle.Id, handle.Version) is { } available)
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
                openBtn.Click += (_, _) => _openSection(loaded ? $"module:{handle.Id}" : "nav:modules");
                Grid.SetRow(openBtn, 1);
                cardGrid.Children.Add(openBtn);
                var card = ThemeTokens.CreateCard(cardGrid, new Thickness(16));
                card.MinHeight = 176;
                card.Margin = new Thickness(0, 0, HostLayout.CardGap, HostLayout.CardGap);
                _cardsHost.Children.Add(card);
            }
        }
        SizeCards(_metricsHost, _metricsHost.Bounds.Width, HostLayout.OverviewMetricMinWidth);
        SizeCards(_cardsHost, _cardsHost.Bounds.Width, HostLayout.OverviewModuleMinWidth);
    }

    // Used only by the native visual probe after the real Avalonia layout
    // settles. The same card controls and sizing logic are used in production.
    internal bool VerifyCardGeometry(int expectedModuleColumns)
    {
        static bool Fits(WrapPanel host)
        {
            var cards = host.Children.OfType<Border>().Select(card => card.Bounds).ToArray();
            if (cards.Length == 0 || !double.IsFinite(host.Bounds.Width) || !double.IsFinite(host.Bounds.Height) ||
                host.Bounds.Width <= 0 || host.Bounds.Height <= 0)
                return false;
            for (int i = 0; i < cards.Length; i++)
            {
                var a = cards[i];
                if (!double.IsFinite(a.X) || !double.IsFinite(a.Y) ||
                    !double.IsFinite(a.Width) || !double.IsFinite(a.Height) ||
                    a.Width <= 0 || a.Height <= 0 || a.X < -1 || a.Y < -1 ||
                    a.Right > host.Bounds.Width + 1 || a.Bottom > host.Bounds.Height + 1)
                    return false;
                for (int j = i + 1; j < cards.Length; j++)
                {
                    var b = cards[j];
                    if (Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X) > 1 &&
                        Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y) > 1)
                        return false;
                }
            }
            return true;
        }

        var modules = _cardsHost.Children.OfType<Border>().ToArray();
        return Fits(_metricsHost) && Fits(_cardsHost) && modules.Length > 0 &&
            modules.Count(card => Math.Abs(card.Bounds.Y - modules[0].Bounds.Y) <= 1) == expectedModuleColumns;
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
