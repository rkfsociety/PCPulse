using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using PCPulse.App.Services;
using PCPulse.Core.GitHub;
using PCPulse.Core.Logging;
using PCPulse.Core.Modules;
using PCPulse.Core.Platform;
using PCPulse.Core.Updates;

namespace PCPulse.App.Views;

internal sealed class MainWindow : Window
{
    private readonly ModuleManager _moduleManager;
    private readonly PulsePaths _paths;
    private readonly HostDialogService _dialogService;
    private readonly HostSettingsStore _settingsStore;
    private readonly PulseFileLogger _logger;
    private readonly GitHubReleaseClient _releaseClient;
    private readonly AppUpdateService _updateService;
    private readonly Version _hostVersion;
    private readonly Action _requestAppExit;

    private readonly StackPanel _navList;
    private readonly ContentControl _contentHost;
    private readonly Border _dialogOverlay;
    private readonly TextBlock _dialogTitle;
    private readonly TextBlock _dialogMessage;
    private readonly Button _dialogConfirmBtn;
    private readonly Button _dialogCancelBtn;
    private readonly Dictionary<string, Button> _navButtons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (Control Icon, TextBlock Label)> _navLabels = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<TextBlock> _navHeaders = [];
    private bool _compactNavigation;

    private OverviewPage? _overviewPage;
    private ModulesPage? _modulesPage;
    private SettingsPage? _settingsPage;
    private AboutPage? _aboutPage;
    private HostSettings _settings;
    private string _activeRoute = "nav:overview";
    private bool _forceClosing;
    private readonly SemaphoreSlim _moduleUpdateWake = new(0, 1);
    private bool _moduleInitialLoadObserved;

    private void WakeModuleChecks()
    {
        if (_moduleUpdateWake.CurrentCount == 0) _moduleUpdateWake.Release();
    }

    public async Task RunUpdateChecksAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            _moduleUpdateWake.Wait(0); // initial check already covers an earlier enable/startup signal
            var clock = Stopwatch.StartNew();
            TimeSpan nextRegular = TimeSpan.Zero;
            while (!cancellationToken.IsCancellationRequested)
            {
                bool regular = clock.Elapsed >= nextRegular;
                if (regular)
                {
                    nextRegular = clock.Elapsed + TimeSpan.FromHours(12);
                    if (_settingsPage is not null) await _settingsPage.CheckInBackgroundAsync();
                }
                // A wake from enabling module updates must not trigger the separate
                // host auto-installer, even when its own automatic restart is enabled.
                bool checkAll = regular && _settings.AutoCheckUpdates;
                if (checkAll || (_settings.AutoUpdateModules && _moduleManager.InitialLoadComplete))
                {
                    _modulesPage ??= new ModulesPage(_moduleManager, _paths, _dialogService, _logger, _releaseClient);
                    await _modulesPage.RefreshCatalogAsync(
                        installedOnly: !checkAll,
                        autoUpdateEnabled: _settings.AutoUpdateModules
                            ? () => _settings.AutoUpdateModules && !cancellationToken.IsCancellationRequested : null,
                        cancellationToken: cancellationToken);
                    _overviewPage?.Refresh();
                }
                TimeSpan wait = nextRegular - clock.Elapsed;
                if (wait > TimeSpan.Zero)
                    await _moduleUpdateWake.WaitAsync(wait, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    public MainWindow(
        ModuleManager moduleManager,
        PulsePaths paths,
        HostDialogService dialogService,
        HostSettingsStore settingsStore,
        HostSettings initialSettings,
        PulseFileLogger logger,
        GitHubReleaseClient releaseClient,
        AppUpdateService updateService,
        Version hostVersion,
        Action requestAppExit,
        Action<bool> updateTrayVisibility,
        Func<bool> trayAvailable)
    {
        _moduleManager = moduleManager;
        _paths = paths;
        _dialogService = dialogService;
        _settingsStore = settingsStore;
        _settings = initialSettings;
        _logger = logger;
        _releaseClient = releaseClient;
        _updateService = updateService;
        _hostVersion = hostVersion;
        _requestAppExit = requestAppExit;

        Title = "PCPulse";
        Width = 1160;
        Height = 760;
        MinWidth = 620;
        MinHeight = 480;
        Background = ThemeTokens.WindowBackground;

        try
        {
            using var iconStream = AssetLoader.Open(new Uri("avares://PCPulse/Assets/PCPulse.png"));
            Icon = new WindowIcon(iconStream);
        }
        catch (Exception ex)
        {
            _logger.Warn($"Не удалось загрузить иконку окна: {ex.Message}");
        }

        _navList = new StackPanel { Spacing = 5 };
        var brandText = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "PCPulse", FontSize = 23, FontWeight = FontWeight.Bold, Foreground = ThemeTokens.TextPrimary },
                new TextBlock { Text = $"ЭКОСИСТЕМА · v{_hostVersion}", FontSize = 11, Foreground = ThemeTokens.TextMuted }
            }
        };
        var brandMark = new Border
        {
            Width = 40, Height = 40, CornerRadius = new CornerRadius(12),
            Background = ThemeTokens.AccentSoftBrush,
            Child = ModuleIcons.CreateBrandMark()
        };
        ToolTip.SetTip(brandMark, $"PCPulse v{_hostVersion}");
        var brandBlock = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 12,
            Margin = new Thickness(16, 22, 16, 24),
            Children = { brandMark, brandText }
        };

        var sidebar = new Border
        {
            Background = ThemeTokens.SidebarBackground,
            BorderBrush = ThemeTokens.BorderBrush,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = new DockPanel
            {
                Children =
                {
                    WithDock(brandBlock, Dock.Top),
                    new ScrollViewer
                    {
                        Padding = new Thickness(10, 0, 10, 12),
                        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                        Content = _navList
                    }
                }
            }
        };

        _contentHost = new ContentControl
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        _dialogTitle = new TextBlock
        {
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.TextPrimary,
            TextWrapping = TextWrapping.Wrap
        };
        _dialogMessage = new TextBlock
        {
            FontSize = 14,
            Foreground = ThemeTokens.TextMuted,
            TextWrapping = TextWrapping.Wrap
        };
        _dialogCancelBtn = ThemeTokens.CreateSecondaryButton("Отмена");
        _dialogConfirmBtn = ThemeTokens.CreatePrimaryButton("Продолжить");

        var dialogCard = new Border
        {
            MaxWidth = 460,
            MinWidth = 340,
            Background = ThemeTokens.CardBackground,
            BorderBrush = ThemeTokens.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(22),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    _dialogTitle,
                    _dialogMessage,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 10,
                        Children = { _dialogCancelBtn, _dialogConfirmBtn }
                    }
                }
            }
        };

        _dialogOverlay = new Border
        {
            Background = Brush.Parse("#B0060A0F"),
            IsVisible = false,
            Child = dialogCard
        };

        var layoutGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("232,*")
        };
        Grid.SetColumn(sidebar, 0);
        Grid.SetColumn(_contentHost, 1);
        layoutGrid.Children.Add(sidebar);
        layoutGrid.Children.Add(_contentHost);
        bool preferCompactNavigation = false;
        var navigationSizeButton = ThemeTokens.CreateSecondaryButton("‹   Свернуть");
        navigationSizeButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        navigationSizeButton.HorizontalContentAlignment = HorizontalAlignment.Center;
        navigationSizeButton.Margin = new Thickness(10, 8, 10, 12);
        navigationSizeButton.Click += (_, _) =>
        {
            preferCompactNavigation = !preferCompactNavigation;
            UpdateNavigationSize(Bounds.Width);
        };
        var navigationFooter = new StackPanel { Children = { navigationSizeButton } };
        if (sidebar.Child is DockPanel sidebarDock)
        {
            DockPanel.SetDock(navigationFooter, Dock.Bottom);
            sidebarDock.Children.Insert(0, navigationFooter);
        }
        void UpdateNavigationSize(double windowWidth)
        {
            _compactNavigation = HostLayout.IsCompactNavigation(windowWidth, preferCompactNavigation);
            layoutGrid.ColumnDefinitions[0].Width = new GridLength(_compactNavigation
                ? HostLayout.CompactNavigationWidth : HostLayout.ExpandedNavigationWidth);
            brandText.IsVisible = !_compactNavigation;
            brandBlock.Margin = _compactNavigation
                ? new Thickness(15, 22, 15, 24) : new Thickness(16, 22, 16, 24);
            navigationSizeButton.Content = _compactNavigation ? "›" : "‹   Свернуть";
            navigationSizeButton.Padding = _compactNavigation ? new Thickness(4) : new Thickness(14, 10);
            navigationSizeButton.IsEnabled = windowWidth >= HostLayout.CompactBreakpoint;
            var hint = _compactNavigation ? "Развернуть панель" : "Свернуть панель";
            ToolTip.SetTip(navigationSizeButton, hint);
            AutomationProperties.SetName(navigationSizeButton, hint);
            ApplyNavigationSize();
        }
        SizeChanged += (_, e) => UpdateNavigationSize(e.NewSize.Width);
        UpdateNavigationSize(Width);


        var rootGrid = new Grid();
        rootGrid.Children.Add(layoutGrid);
        rootGrid.Children.Add(_dialogOverlay);
        Content = rootGrid;

        _dialogService.AttachPresenter(ShowDialogOverlayAsync);
        _moduleManager.ModulesChanged += () => Dispatcher.UIThread.Post(() =>
        {
            RebuildNavigation();
            _overviewPage?.Refresh();
            _modulesPage?.RebuildList();
            if (!_moduleInitialLoadObserved && _moduleManager.InitialLoadComplete)
            {
                _moduleInitialLoadObserved = true;
                if (_settings.AutoUpdateModules) WakeModuleChecks();
            }
            // При замене или отключении модуля убираем старый экземпляр
            // представления, иначе он удерживает выгруженный контекст сборки.
            if (_activeRoute.StartsWith("module:", StringComparison.OrdinalIgnoreCase))
                Navigate(_navButtons.ContainsKey(_activeRoute) ? _activeRoute : "nav:modules");
        });
        _moduleManager.ModuleSummaryInvalidated += moduleId => Dispatcher.UIThread.Post(async () =>
        {
            await _moduleManager.RefreshSummaryAsync(moduleId);
            if (_activeRoute == "nav:overview")
                _overviewPage?.RefreshSummary(moduleId);
        });

        Closing += (_, args) =>
        {
            if (_settings.ShouldHideOnClose(trayAvailable(), _forceClosing))
            {
                args.Cancel = true;
                Hide();
                return;
            }

            if (!_forceClosing)
            {
                args.Cancel = true;
                _requestAppExit();
            }
        };

        RebuildNavigation();
        Navigate("nav:overview");

        void ApplySettings(HostSettings updated)
        {
            bool changedModuleAuto = updated.AutoUpdateModules != _settings.AutoUpdateModules;
            _settings = updated;
            if (changedModuleAuto)
            {
                if (updated.AutoUpdateModules) WakeModuleChecks();
                else _modulesPage?.CancelAutomaticStaging();
            }
            updateTrayVisibility(updated.ShowTrayIcon);
        }

        _settingsPage = new SettingsPage(
            _paths,
            _settingsStore,
            _settings,
            _dialogService,
            _logger,
            _updateService,
            _hostVersion,
            ApplySettings,
            () =>
            {
                _forceClosing = true;
                _requestAppExit();
            });
    }

    public void AllowClose() => _forceClosing = true;

    public bool VerifyStartupSmokeTest()
    {
        // Проверяем реальные native страницы, не выполняя сетевые операции.
        if (_navButtons.Count < 4 || _dialogOverlay.Parent is not Grid)
            return false;
        foreach (var route in new[] { "nav:modules", "nav:settings", "nav:about", "nav:overview" })
        {
            Navigate(route);
            if (_contentHost.Content is not Control page) return false;
            foreach (double width in new[] { 500d, 900d, 1600d })
            {
                page.Measure(new Size(width, 640));
                page.Arrange(new Rect(0, 0, width, 640));
                if (!double.IsFinite(page.Bounds.Width) || page.Bounds.Width > width + 1)
                    return false;
            }
        }
        var previousCompact = _compactNavigation;
        _compactNavigation = true;
        ApplyNavigationSize();
        bool compact = _navLabels.Values.All(v => !v.Label.IsVisible);
        _compactNavigation = false;
        ApplyNavigationSize();
        bool expanded = _navLabels.Values.All(v => v.Label.IsVisible);
        _compactNavigation = previousCompact;
        ApplyNavigationSize();
        return compact && expanded;
    }

    private void RebuildNavigation()
    {
        _navList.Children.Clear();
        _navButtons.Clear();
        _navLabels.Clear();
        _navHeaders.Clear();

        AddNavHeader("РАБОЧЕЕ ПРОСТРАНСТВО");
        AddNavButton("nav:overview", "⌂", "Обзор");

        var installedModules = _moduleManager.Modules
            .Where(m => m.Record.Enabled)
            .ToList();

        if (installedModules.Count > 0)
        {
            AddNavHeader("МОНИТОРИНГ");
            foreach (var handle in installedModules)
            {
                var label = handle.State == ModuleRuntimeState.Faulted
                    ? $"{handle.Record.Name} (!)"
                    : handle.Record.Name;
                // Use the same ID-based vector as the Overview and catalog;
                // arbitrary modules keep a neutral package glyph and their real name.
                AddNavButton($"module:{handle.Record.Id}", ModuleIcons.CreateNavigation(handle.Record.Id), label);
            }
        }

        AddNavHeader("УПРАВЛЕНИЕ");
        AddNavButton("nav:modules", "▦", "Каталог модулей");
        AddNavButton("nav:settings", "⚙", "Настройки");
        AddNavButton("nav:about", "ⓘ", "О программе");

        ApplyNavigationSize();
        UpdateNavHighlight();
    }

    private void AddNavHeader(string title)
    {
        var header = new TextBlock
        {
            Text = title, FontSize = 11, FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.TextMuted, Margin = new Thickness(10, 14, 6, 4)
        };
        _navHeaders.Add(header);
        _navList.Children.Add(header);
    }

    private void AddNavButton(string route, string iconText, string labelText) =>
        AddNavButton(route, new TextBlock
        {
            Text = iconText, Width = 24, FontSize = 16, TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeTokens.TextMuted
        }, labelText);

    private void AddNavButton(string route, Control icon, string labelText)
    {
        var label = new TextBlock
        {
            Text = labelText, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
        // Same optical center for text-based section icons and native module vectors.
        content.Children.Add(new Grid { Width = 24, Children = { icon } });
        Grid.SetColumn(label, 1);
        content.Children.Add(label);
        var btn = new Button
        {
            Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 9),
            MinHeight = 44,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            Foreground = ThemeTokens.TextPrimary,
            Background = Brushes.Transparent
        };
        ToolTip.SetTip(btn, labelText);
        AutomationProperties.SetName(btn, labelText);
        btn.Click += (_, _) => Navigate(route);
        btn.PropertyChanged += (_, e) =>
        {
            if (e.Property == InputElement.IsPointerOverProperty || e.Property == InputElement.IsFocusedProperty)
                UpdateNavButton(route, btn, icon, label);
        };
        _navButtons[route] = btn;
        _navLabels[route] = (icon, label);
        _navList.Children.Add(btn);
    }

    private void ApplyNavigationSize()
    {
        foreach (var header in _navHeaders) header.IsVisible = !_compactNavigation;
        foreach (var (route, btn) in _navButtons)
        {
            var fields = _navLabels[route];
            fields.Label.IsVisible = !_compactNavigation;
            btn.Padding = _compactNavigation ? new Thickness(4, 8) : new Thickness(10, 9);
            btn.HorizontalContentAlignment = _compactNavigation ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
            if (btn.Content is Grid content)
                content.ColumnSpacing = _compactNavigation ? 0 : 10;
        }
    }

    private void UpdateNavButton(string route, Button button, Control icon, TextBlock label)
    {
        var active = string.Equals(route, _activeRoute, StringComparison.OrdinalIgnoreCase);
        button.Background = active ? ThemeTokens.AccentSoftBrush : button.IsPointerOver ? ThemeTokens.CardBackground : Brushes.Transparent;
        button.BorderBrush = button.IsFocused ? ThemeTokens.AccentBrush : active ? ThemeTokens.BorderBrush : Brushes.Transparent;
        if (icon is PathIcon moduleIcon)
            moduleIcon.Foreground = active ? ThemeTokens.AccentBrush : ModuleIcons.NavigationBrush;
        else if (icon is TextBlock sectionIcon)
            sectionIcon.Foreground = active ? ThemeTokens.AccentBrush : ThemeTokens.TextMuted;
        label.Foreground = active ? ThemeTokens.AccentBrush : ThemeTokens.TextPrimary;
        label.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
    }

    private void UpdateNavHighlight()
    {
        foreach (var (route, btn) in _navButtons)
        {
            var fields = _navLabels[route];
            UpdateNavButton(route, btn, fields.Icon, fields.Label);
        }
    }

    private void Navigate(string route)
    {
        _activeRoute = route;
        UpdateNavHighlight();

        if (route == "nav:overview")
        {
            _overviewPage ??= new OverviewPage(_moduleManager, Navigate, (id, version) => _modulesPage?.GetAvailableVersion(id, version));
            _overviewPage.Refresh();
            _contentHost.Content = _overviewPage;
            return;
        }

        if (route == "nav:modules")
        {
            _modulesPage ??= new ModulesPage(_moduleManager, _paths, _dialogService, _logger, _releaseClient);
            _modulesPage.RebuildList();
            _contentHost.Content = _modulesPage;
            return;
        }

        if (route == "nav:settings")
        {
            _contentHost.Content = _settingsPage;
            return;
        }

        if (route == "nav:about")
        {
            _aboutPage = new AboutPage(_hostVersion, _paths, _moduleManager);
            _contentHost.Content = _aboutPage;
            return;
        }

        if (route.StartsWith("module:", StringComparison.OrdinalIgnoreCase))
        {
            var moduleId = route["module:".Length..];
            var view = _moduleManager.GetOrCreateView(moduleId);
            if (view is not null)
            {
                _contentHost.Content = view;
                return;
            }

            var handle = _moduleManager.GetLoadedModule(moduleId);
            var errorStack = new StackPanel
            {
                Margin = new Thickness(28, 24),
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"Модуль «{handle?.Record.Name ?? moduleId}» недоступен",
                        FontSize = 20,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = ThemeTokens.DangerBrush
                    },
                    new TextBlock
                    {
                        Text = handle?.ErrorMessage ?? "Модуль не загружен или отключён.",
                        Foreground = ThemeTokens.TextPrimary,
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            };
            var goModules = ThemeTokens.CreateSecondaryButton("Перейти в Модули");
            goModules.Click += (_, _) => Navigate("nav:modules");
            errorStack.Children.Add(goModules);
            _contentHost.Content = new ScrollViewer { Content = errorStack };
        }
    }

    private Task<bool> ShowDialogOverlayAsync(HostDialogRequest request)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Dispatcher.UIThread.Post(() =>
        {
            _dialogTitle.Text = request.Title;
            _dialogMessage.Text = request.Message;
            _dialogConfirmBtn.Content = request.ConfirmText;
            _dialogConfirmBtn.Background = request.IsDestructive ? ThemeTokens.DangerBrush : ThemeTokens.AccentBrush;

            if (string.IsNullOrEmpty(request.CancelText))
            {
                _dialogCancelBtn.IsVisible = false;
            }
            else
            {
                _dialogCancelBtn.Content = request.CancelText;
                _dialogCancelBtn.IsVisible = true;
            }

            void CleanupAndResolve(bool result)
            {
                _dialogConfirmBtn.Click -= OnConfirm;
                _dialogCancelBtn.Click -= OnCancel;
                _dialogOverlay.IsVisible = false;
                tcs.TrySetResult(result);
            }

            void OnConfirm(object? s, Avalonia.Interactivity.RoutedEventArgs e) => CleanupAndResolve(true);
            void OnCancel(object? s, Avalonia.Interactivity.RoutedEventArgs e) => CleanupAndResolve(false);

            _dialogConfirmBtn.Click += OnConfirm;
            _dialogCancelBtn.Click += OnCancel;
            _dialogOverlay.IsVisible = true;
        });

        return tcs.Task;
    }

    private static Control WithDock(Control control, Dock dock)
    {
        DockPanel.SetDock(control, dock);
        return control;
    }
}
