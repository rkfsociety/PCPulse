using System.Diagnostics;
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
    private readonly CheckBox _autoCheck;
    private readonly CheckBox _autoDownload;
    private readonly CheckBox _autoInstall;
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

        var title = new TextBlock
        {
            Text = "Настройки PCPulse",
            FontSize = 24,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.TextPrimary
        };

        _showTrayCheck = new CheckBox
        {
            Content = "Показывать значок PCPulse в системном трее",
            IsChecked = _current.ShowTrayIcon,
            Foreground = ThemeTokens.TextPrimary
        };

        _minimizeToTrayCheck = new CheckBox
        {
            Content = "Сворачивать окно в трей при закрытии (вместо выхода)",
            IsChecked = _current.MinimizeToTrayOnClose,
            Foreground = ThemeTokens.TextPrimary
        };

        var saveBtn = ThemeTokens.CreatePrimaryButton("Сохранить настройки");
        saveBtn.Click += async (_, _) => await SaveSettingsAsync();

        var trayCard = ThemeTokens.CreateCard(new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = "Поведение окна и трея", FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = ThemeTokens.TextPrimary },
                _showTrayCheck,
                _minimizeToTrayCheck,
                saveBtn
            }
        });

        _updateStatusText = new TextBlock
        {
            Text = $"Текущая версия PCPulse: {_hostVersion}",
            Foreground = ThemeTokens.TextMuted,
            TextWrapping = TextWrapping.Wrap
        };

        _autoCheck = new CheckBox { Content = "Проверять обновления PCPulse и модулей автоматически", IsChecked = _current.AutoCheckUpdates };
        _autoDownload = new CheckBox { Content = "Скачивать обновления автоматически", IsChecked = _current.AutoDownloadUpdates };
        _autoInstall = new CheckBox { Content = "Устанавливать обновления автоматически с перезапуском", IsChecked = _current.AutoInstallUpdates };

        var checkUpdateBtn = ThemeTokens.CreateSecondaryButton("Проверить обновления");
        checkUpdateBtn.Click += async (_, _) => await CheckAndApplyUpdateAsync();

        var openDataBtn = ThemeTokens.CreateSecondaryButton("Открыть папку данных и логов");
        openDataBtn.Click += (_, _) => OpenDirectory(_paths.DataRoot);

        var saveUpdates = ThemeTokens.CreateSecondaryButton("Сохранить параметры обновления");
        saveUpdates.Click += async (_, _) => await SaveSettingsAsync();
        var systemCard = ThemeTokens.CreateCard(new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = "Обновления и диагностика", FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = ThemeTokens.TextPrimary },
                _updateStatusText,
                _autoCheck, _autoDownload, _autoInstall, saveUpdates,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Children = { checkUpdateBtn, openDataBtn }
                }
            }
        });

        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(28, 24),
                Spacing = 16,
                Children = { title, trayCard, systemCard }
            }
        };
    }

    private async Task SaveSettingsAsync()
    {
        _current = _current with
        {
            ShowTrayIcon = _showTrayCheck.IsChecked == true,
            MinimizeToTrayOnClose = _minimizeToTrayCheck.IsChecked == true,
            AutoCheckUpdates = _autoCheck.IsChecked == true,
            AutoDownloadUpdates = _autoDownload.IsChecked == true,
            AutoInstallUpdates = _autoInstall.IsChecked == true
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
        if (!await _updateGate.WaitAsync(0)) return;
        _updateStatusText.Text = "Проверяю последний релиз PCPulse на GitHub…";
        try
        {
            var check = await _updateService.CheckForUpdateAsync(_hostVersion, preferInstallerOnWindows: AppInstallation.IsInstalled(AppContext.BaseDirectory));
            _updateStatusText.Text = check.IsUpdateAvailable && !string.IsNullOrWhiteSpace(check.ReleaseNotes)
                ? check.Message + "\n" + check.ReleaseNotes
                : check.Message;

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

            if (background && !_current.AutoDownloadUpdates && !_current.AutoInstallUpdates) return;
            if (!background)
            {
                var confirmed = await _dialogs.ConfirmAsync(
                    $"Доступна версия {check.LatestVersion}",
                    $"Установлена версия {_hostVersion}. Скачать и установить {check.Asset.FileName}?\n{check.ReleaseNotes}",
                    confirmText: "Обновить и перезапустить", cancelText: "Позже");
                if (!confirmed) return;
            }

            var progress = new Progress<double>(value => _updateStatusText.Text = $"Скачивание: {value:P0}");
            var directory = Path.Combine(_paths.TempDirectory, "app-update", check.LatestVersion!.ToString());
            var packagePath = await _updateService.DownloadAndVerifyAssetAsync(check.Asset, directory, progress: progress);
            _updateStatusText.Text = $"Версия {check.LatestVersion} скачана.\n{check.ReleaseNotes}";
            if (background && !_current.AutoInstallUpdates) return;
            if (PulseInstallation.InstalledUpdate.IsInstalled("7E4B6C9A-21F4-4B53-8B9A-3A4F1C9E2D10"))
            {
                PulseInstallation.InstalledUpdate.Start("PCPulse", "7E4B6C9A-21F4-4B53-8B9A-3A4F1C9E2D10",
                    "PCPulse-Setup-x64.exe", "PCPulse.exe", check.LatestVersion!);
                File.Delete(packagePath);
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
        finally { _updateGate.Release(); }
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
