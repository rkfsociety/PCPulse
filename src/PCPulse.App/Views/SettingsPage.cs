using System.Diagnostics;
using System.Globalization;
using PulseFeedback;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PCPulse.App.Services;
using PCPulse.Core.Logging;
using PCPulse.Core.Platform;
using PCPulse.Core.Updates;

namespace PCPulse.App.Views;

internal sealed class SettingsPage : UserControl
{
    private readonly PulsePaths _paths;
    private readonly HostSettingsStore _settingsStore;
    private readonly HostDialogService _dialogs;
    private readonly PulseFileLogger _logger;
    private readonly AppUpdateService _updateService;
    private readonly Version _hostVersion;
    private readonly Action<HostSettings> _onSettingsSaved;
    private readonly Action _requestAppExit;

    private readonly CheckBox _showTrayCheck;
    private readonly CheckBox _minimizeToTrayCheck;
    private readonly TextBlock _updateStatusText;
    private readonly ProgressBar _updateProgress = new() { Height = 4, IsVisible = false };
    private readonly Button _releaseLink;
    private Uri? _releaseUri;
    private readonly WrapPanel _noteLinks = new();
    private readonly CheckBox _autoCheck;
    private readonly CheckBox _autoDownload;
    private readonly CheckBox _autoInstall;
    private readonly CheckBox _autoModules;
    private static string Local(string ru, string en) => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? ru : en;
    private readonly SemaphoreSlim _updateGate = new(1, 1);
    private HostSettings _current;

    public SettingsPage(
        PulsePaths paths,
        HostSettingsStore settingsStore,
        HostSettings initialSettings,
        HostDialogService dialogs,
        PulseFileLogger logger,
        AppUpdateService updateService,
        Version hostVersion,
        Action<HostSettings> onSettingsSaved,
        Action requestAppExit)
    {
        _paths = paths;
        _settingsStore = settingsStore;
        _current = initialSettings;
        _dialogs = dialogs;
        _logger = logger;
        _updateService = updateService;
        _hostVersion = hostVersion;
        _onSettingsSaved = onSettingsSaved;
        _requestAppExit = requestAppExit;

        var title = ThemeTokens.PageTitle("Настройки");
        var subtitle = ThemeTokens.Description("Поведение приложения, обновления и диагностика.");

        _showTrayCheck = CreateSetting("Показывать значок PCPulse в системном трее", _current.ShowTrayIcon);
        _minimizeToTrayCheck = CreateSetting("Сворачивать окно в трей при закрытии (вместо выхода)", _current.MinimizeToTrayOnClose);

        var saveBtn = ThemeTokens.CreatePrimaryButton("Сохранить настройки");
        saveBtn.Click += async (_, _) => await SaveSettingsAsync();

        var trayCard = ThemeTokens.CreateCard(new StackPanel
        {
            Spacing = 12,
            Children =
            {
                ThemeTokens.SectionTitle("Окно и системный трей"),
                ThemeTokens.Description("Управляйте видимостью приложения и его поведением при закрытии."),
                _showTrayCheck,
                _minimizeToTrayCheck
            }
        });

        _updateStatusText = new TextBlock
        {
            Text = $"Текущая версия PCPulse: {_hostVersion}",
            Foreground = ThemeTokens.TextMuted,
            TextWrapping = TextWrapping.Wrap
        };

        _autoCheck = CreateSetting("Проверять обновления PCPulse и модулей автоматически", _current.AutoCheckUpdates);
        _autoDownload = CreateSetting("Скачивать обновления PCPulse автоматически", _current.AutoDownloadUpdates);
        _autoInstall = CreateSetting("Устанавливать обновления PCPulse автоматически с перезапуском", _current.AutoInstallUpdates);
        _autoModules = CreateSetting(Local("Автоматически обновлять установленные модули", "Automatically update installed modules"),
            _current.AutoUpdateModules);
        var moduleUpdateHint = new TextBlock
        {
            Text = Local("Проверенные пакеты скачиваются заранее и применяются при следующем обычном запуске PCPulse. Модули не выгружаются во время работы; приложение не перезапускается.",
                "Verified packages are downloaded in advance and applied on the next normal PCPulse launch. Running modules are not unloaded, and the app is not restarted."),
            TextWrapping = TextWrapping.Wrap, Foreground = ThemeTokens.TextMuted, FontSize = 12
        };

        var checkUpdateBtn = ThemeTokens.CreateSecondaryButton("Проверить обновления");
        ActionFeedback.Bind(checkUpdateBtn, "Проверяю обновления…", () => CheckAndApplyUpdateAsync(), _updateStatusText);

        _releaseLink = ThemeTokens.CreateSecondaryButton("Открыть список изменений");
        _releaseLink.IsEnabled = false;
        _releaseLink.Click += (_, _) => OpenRelease();
        var openDataBtn = ThemeTokens.CreateSecondaryButton("Открыть папку журналов");
        openDataBtn.Click += (_, _) => OpenDirectory(_paths.LogsDirectory);

        var updateActions = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var button in new[] { checkUpdateBtn, _releaseLink })
        {
            button.Margin = new Thickness(0, 0, 8, 8);
            updateActions.Children.Add(button);
        }
        var updateStatus = new Border
        {
            Background = ThemeTokens.CardAltBackground,
            BorderBrush = ThemeTokens.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14),
            Child = new StackPanel
            {
                Spacing = 10,
                Children = { _updateStatusText, _updateProgress, _noteLinks, updateActions }
            }
        };
        var systemCard = ThemeTokens.CreateCard(new StackPanel
        {
            Spacing = 12,
            Children =
            {
                ThemeTokens.SectionTitle("Обновления"),
                updateStatus, _autoCheck, _autoDownload, _autoInstall, _autoModules, moduleUpdateHint
            }
        });
        var diagnostics = ThemeTokens.CreateCard(new StackPanel
        {
            Spacing = 10,
            Children =
            {
                ThemeTokens.SectionTitle("Диагностика"),
                ThemeTokens.Description("Журналы помогают установить причину ошибок."),
                openDataBtn
            }
        });

        var saveFooter = new Border
        {
            Background = ThemeTokens.SidebarBackground, BorderBrush = ThemeTokens.BorderBrush,
            BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(24, 12),
            Child = saveBtn
        };
        DockPanel.SetDock(saveFooter, Dock.Bottom);
        Content = new DockPanel
        {
            Children =
            {
                saveFooter,
                new ScrollViewer
                {
                    HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                    Content = new StackPanel
                    {
                        Margin = new Thickness(24),
                        Spacing = 16,
                        Children = { new StackPanel { Spacing = 5, Children = { title, subtitle } }, trayCard, systemCard, diagnostics }
                    }
                }
            }
        };
    }

    private static CheckBox CreateSetting(string text, bool value) => new()
    {
        Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 14 },
        IsChecked = value, Foreground = ThemeTokens.TextPrimary, MinHeight = 38,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };


    private async Task SaveSettingsAsync()
    {
        _current = _current with
        {
            ShowTrayIcon = _showTrayCheck.IsChecked == true,
            MinimizeToTrayOnClose = _minimizeToTrayCheck.IsChecked == true,
            AutoCheckUpdates = _autoCheck.IsChecked == true,
            AutoDownloadUpdates = _autoDownload.IsChecked == true,
            AutoInstallUpdates = _autoInstall.IsChecked == true,
            AutoUpdateModules = _autoModules.IsChecked == true
        };

        await _settingsStore.SaveAsync(_current);
        _onSettingsSaved(_current);
        await _dialogs.ShowInfoAsync("Настройки", "Настройки PCPulse сохранены.");
    }

    public async Task CheckInBackgroundAsync()
    {
        if (!_current.AutoCheckUpdates) return;
        await CheckAndApplyUpdateAsync(background: true);
    }

    private async Task CheckAndApplyUpdateAsync(bool background = false)
    {
        if (!await _updateGate.WaitAsync(0))
        {
            _updateStatusText.Text = "Проверка или установка уже выполняется…";
            return;
        }
        _updateProgress.IsVisible = true;
        _updateProgress.IsIndeterminate = true;
        _updateStatusText.Text = "Проверяю последний релиз PCPulse на GitHub…";
        try
        {
            var check = await _updateService.CheckForUpdateAsync(_hostVersion, preferInstallerOnWindows: AppInstallation.IsInstalled(AppContext.BaseDirectory));
            _releaseUri = Uri.TryCreate(check.ReleaseUrl, UriKind.Absolute, out var uri) &&
                uri.Scheme == "https" && uri.Host == "github.com" &&
                uri.AbsolutePath.StartsWith("/rkfsociety/PCPulse/releases/", StringComparison.Ordinal)
                ? uri : null;
            _releaseLink.IsEnabled = _releaseUri is not null;
            _noteLinks.Children.Clear();
            foreach (var (label, url) in ReleaseNotes.Links(check.ReleaseNotes))
            {
                var link = ThemeTokens.CreateSecondaryButton(label);
                link.Margin = new Thickness(0, 0, 8, 6);
                link.Click += (_, _) =>
                {
                    try { Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true }); }
                    catch (Exception ex) { _updateStatusText.Text = $"Не удалось открыть ссылку: {ex.Message}"; }
                };
                _noteLinks.Children.Add(link);
            }
            _updateStatusText.Text = check.IsUpdateAvailable && !string.IsNullOrWhiteSpace(check.ReleaseNotes)
                ? check.Message + "\n" + ReleaseNotes.ToPlainText(check.ReleaseNotes)
                : check.Message;
            _updateStatusText.Text += $"\nПоследняя успешная проверка: {DateTime.Now:dd.MM.yyyy HH:mm:ss}";

            if (!check.IsUpdateAvailable)
            {
                if (!background) await _dialogs.ShowInfoAsync("Обновления", check.Message);
                return;
            }

            if (check.Asset is null)
            {
                if (!background) await _dialogs.ShowInfoAsync("Доступно обновление", check.Message);
                return;
            }

            if (background && (!_current.AutoDownloadUpdates && !_current.AutoInstallUpdates ||
                IsFailedUpdate(check.LatestVersion))) return;
            if (!background)
            {
                var confirmed = await _dialogs.ConfirmAsync(
                    $"Доступна версия {check.LatestVersion}",
                    $"Установлена версия {_hostVersion}. Скачать и установить {check.Asset.FileName}?\n{ReleaseNotes.ToPlainText(check.ReleaseNotes)}",
                    confirmText: "Обновить и перезапустить", cancelText: "Позже");
                if (!confirmed) return;
            }

            var directory = Path.Combine(_paths.TempDirectory, "app-update", check.LatestVersion!.ToString());
            var transfer = new Progress<UpdateTransfer>(p =>
            {
                string total = p.TotalBytes is > 0 ? $" / {p.TotalBytes.Value / 1048576.0:F1} МиБ ({100.0 * p.Bytes / p.TotalBytes.Value:F0}%)" : "";
                _updateStatusText.Text = $"Скачивание: {p.Bytes / 1048576.0:F1} МиБ{total}";
                if (p.TotalBytes is > 0) { _updateProgress.IsIndeterminate = false; _updateProgress.Value = 100.0 * p.Bytes / p.TotalBytes.Value; }
            });
            var packagePath = await _updateService.DownloadAndVerifyAssetAsync(check.Asset, directory, transfer: transfer);
            _updateStatusText.Text = $"Версия {check.LatestVersion} скачана.\n{ReleaseNotes.ToPlainText(check.ReleaseNotes)}";
            if (background && !_current.AutoInstallUpdates) return;
            _updateStatusText.Text = "Подготавливаю установку и перезапуск…";
            if (PulseInstallation.InstalledUpdate.IsInstalled("7E4B6C9A-21F4-4B53-8B9A-3A4F1C9E2D10"))
            {
                await PulseInstallation.InstalledUpdate.StartAsync("PCPulse", "7E4B6C9A-21F4-4B53-8B9A-3A4F1C9E2D10",
                    "PCPulse-Setup-x64.exe", "PCPulse.exe", check.LatestVersion!, preparedPath: packagePath);
                _requestAppExit();
                return;
            }
            new SelfUpdateLauncher(_paths).Launch(Environment.ProcessPath
                ?? throw new InvalidOperationException("Не найден путь PCPulse."), packagePath);
            _requestAppExit();
        }
        catch (Exception ex)
        {
            _logger.Error("Ошибка проверки или установки обновления PCPulse.", ex);
            _updateStatusText.Text = $"Ошибка обновления: {ex.Message}";
            if (!background) await _dialogs.ShowErrorAsync("Ошибка обновления", ex.Message);
        }
        finally { _updateProgress.IsVisible = false; _updateGate.Release(); }
    }

    private bool IsFailedUpdate(Version? version)
    {
        string marker = Path.Combine(_paths.LogsDirectory, "failed-update-version.txt");
        try { return version is not null && File.Exists(marker) && File.ReadAllText(marker).Trim() == version.ToString(3); }
        catch (IOException ex) { _logger.Warn($"Не удалось прочитать состояние обновления: {ex.Message}"); return true; }
    }

    private void OpenRelease()
    {
        if (_releaseUri is null) return;
        try { Process.Start(new ProcessStartInfo(_releaseUri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { _updateStatusText.Text = $"Не удалось открыть релиз: {ex.Message}"; }
    }

    private void OpenDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            }
            else if (OperatingSystem.IsLinux())
            {
                Process.Start(new ProcessStartInfo { FileName = "xdg-open", ArgumentList = { path }, UseShellExecute = false });
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"Не удалось открыть каталог {path}: {ex.Message}");
        }
    }
}
