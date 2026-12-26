using System.Globalization;
using Avalonia;
using PulseFeedback;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using PCPulse.App.Services;
using PCPulse.Contracts;
using PCPulse.Core.Catalog;
using PCPulse.Core.GitHub;
using PCPulse.Core.Logging;
using PCPulse.Core.Modules;
using PCPulse.Core.Platform;

namespace PCPulse.App.Views;

internal sealed class ModulesPage : UserControl
{
    private readonly ModuleManager _moduleManager;
    private readonly PulsePaths _paths;
    private readonly HostDialogService _dialogs;
    private readonly PulseFileLogger _logger;
    private readonly GitHubReleaseClient _releaseClient;
    private readonly IReadOnlyList<CatalogModuleEntry> _catalog;
    private readonly Dictionary<string, ModuleReleaseResolution> _remoteCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly StackPanel _listHost;
    private readonly TextBlock _statusText;
    private readonly Button _updateAll;
    private readonly ProgressBar _progress = new() { IsIndeterminate = true, IsVisible = false, Height = 4 };
    private bool _isBusy;
    private readonly Button _checkButton;
    private readonly Button _zipButton;
    private readonly Button _cancelCheck;
    private CancellationTokenSource? _catalogCancellation;
    private CancellationTokenSource? _automaticCancellation;
    private bool _autoOnlyCatalog;

    private static string Local(string ru, string en) => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? ru : en;

    public void CancelAutomaticStaging()
    {
        _automaticCancellation?.Cancel();
        if (_autoOnlyCatalog) _catalogCancellation?.Cancel();
    }

    public ModulesPage(
        ModuleManager moduleManager,
        PulsePaths paths,
        HostDialogService dialogs,
        PulseFileLogger logger,
        GitHubReleaseClient releaseClient)
    {
        _moduleManager = moduleManager;
        _paths = paths;
        _dialogs = dialogs;
        _logger = logger;
        _releaseClient = releaseClient;
        _catalog = ModuleCatalog.LoadBuiltIn();

        var title = ThemeTokens.PageTitle("Каталог модулей");

        _statusText = new TextBlock
        {
            Text = "Выберите модули для установки, включения или обновления из GitHub Releases.",
            Foreground = ThemeTokens.TextMuted,
            TextWrapping = TextWrapping.Wrap
        };

        var checkBtn = _checkButton = ThemeTokens.CreatePrimaryButton("Проверить релизы");
        ActionFeedback.Bind(checkBtn, "Проверяю релизы…", () => RefreshCatalogAsync(forceRefresh: true), _statusText);

        var installZipBtn = _zipButton = ThemeTokens.CreateSecondaryButton("Установить из локального ZIP…");
        ActionFeedback.Bind(installZipBtn, "Устанавливаю…", InstallFromLocalZipAsync, _statusText);

        var actionsRow = new WrapPanel { Orientation = Orientation.Horizontal };
        _updateAll = ThemeTokens.CreatePrimaryButton("Обновить все модули");
        _updateAll.Margin = new Thickness(0, 0, 10, 8);
        ActionFeedback.Bind(_updateAll, "Обновляю…", UpdateAllAsync, _statusText);
        actionsRow.Children.Add(_updateAll);
        actionsRow.Children.Add(checkBtn);
        _cancelCheck = ThemeTokens.CreateSecondaryButton("Отменить проверку");
        _cancelCheck.IsVisible = false;
        _cancelCheck.Click += (_, _) => { _catalogCancellation?.Cancel(); _cancelCheck.IsEnabled = false; };
        actionsRow.Children.Add(_cancelCheck);
        checkBtn.Margin = new Thickness(0, 0, 10, 8);
        actionsRow.Children.Add(installZipBtn);
        installZipBtn.Margin = new Thickness(0, 0, 10, 8);

        _listHost = new StackPanel { Spacing = 12 };

        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Margin = new Thickness(24),
                Spacing = 16,
                Children = { title, _statusText, _progress, actionsRow, _listHost }
            }
        };

        RebuildList();
    }

    public void RebuildList()
    {
        _progress.IsVisible = _isBusy;
        _checkButton.IsEnabled = !_isBusy;
        _zipButton.IsEnabled = !_isBusy;
        _updateAll.IsEnabled = !_isBusy && _moduleManager.Modules.Any(h => GetUpdate(h.Record.Id, h.Record.Version) is not null);
        _listHost.Children.Clear();

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _catalog)
        {
            seenIds.Add(entry.Id);
            var installed = _moduleManager.GetLoadedModule(entry.Id);
            _remoteCache.TryGetValue(entry.Id, out var remote);
            _listHost.Children.Add(BuildModuleCard(entry.Id, entry.Name, entry.Description, entry.Repository, entry.Platforms, installed, remote));
        }

        foreach (var handle in _moduleManager.Modules)
        {
            if (seenIds.Contains(handle.Record.Id))
                continue;
            _listHost.Children.Add(BuildModuleCard(
                handle.Record.Id,
                handle.Record.Name,
                handle.Record.Description,
                "Локальный пакет",
                handle.Manifest?.SupportedPlatforms ?? PulsePlatform.All,
                handle,
                remote: null));
        }
    }

    private Border BuildModuleCard(
        string id,
        string name,
        string description,
        string sourceLabel,
        PulsePlatform supportedPlatforms,
        LoadedModuleHandle? installed,
        ModuleReleaseResolution? remote)
    {
        var grid = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            RowSpacing = 16
        };

        var left = new StackPanel { Spacing = 5 };
        left.Children.Add(new TextBlock
        {
            Text = name,
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.TextPrimary,
            TextWrapping = TextWrapping.Wrap
        });
        left.Children.Add(new TextBlock
        {
            Text = description,
            Foreground = ThemeTokens.TextMuted,
            TextWrapping = TextWrapping.Wrap
        });
        left.Children.Add(new TextBlock
        {
            Text = $"{sourceLabel}  ·  {supportedPlatforms}",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeTokens.TextMuted
        });

        var statusLine = BuildStatusLine(installed, remote, out var statusBrush);
        left.Children.Add(new TextBlock
        {
            Text = statusLine,
            Foreground = statusBrush,
            FontWeight = FontWeight.SemiBold,
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap
        });

        var autoState = _moduleManager.GetAutomaticUpdateStatus(id);
        var autoLine = autoState.State switch
        {
            AutomaticModuleUpdateState.Ready => Local($"Автопакет v{autoState.Version} подготовлен. Применяется при следующем запуске, если автообновление включено.",
                $"Automatic package v{autoState.Version} staged. It is applied on the next launch if automatic updates are enabled."),
            AutomaticModuleUpdateState.Failed => Local($"Автообновление v{autoState.Version} не применено. Доступно ручное обновление.",
                $"Automatic update v{autoState.Version} was not applied. Manual update is available."),
            AutomaticModuleUpdateState.Unavailable => Local("Не удалось подготовить автообновление. Ручное обновление доступно.",
                "Automatic update could not be staged. Manual update is available."),
            AutomaticModuleUpdateState.Applied => Local($"Автообновление v{autoState.Version} применено при запуске.",
                $"Automatic update v{autoState.Version} applied at startup."),
            _ => null
        };
        if (autoLine is not null)
            left.Children.Add(new TextBlock
            {
                Text = autoLine, FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Foreground = autoState.State is AutomaticModuleUpdateState.Failed or AutomaticModuleUpdateState.Unavailable
                    ? ThemeTokens.WarningBrush : ThemeTokens.TextMuted
            });

        var infoRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 };
        infoRow.Children.Add(ModuleIcons.CreateTile(id));
        Grid.SetColumn(left, 1);
        infoRow.Children.Add(left);
        grid.Children.Add(infoRow);

        var buttons = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (installed is null)
        {
            if (remote?.Status == ModuleAvailabilityStatus.CompatibleAvailable)
            {
                var installBtn = ThemeTokens.CreatePrimaryButton($"Установить v{remote.Manifest!.Version}");
                installBtn.IsEnabled = !_isBusy;
                ActionFeedback.Bind(installBtn, "Устанавливаю…", () => InstallRemoteModuleAsync(id, remote), _statusText);
                buttons.Children.Add(installBtn);
            }
            else
            {
                var checkOneBtn = ThemeTokens.CreateSecondaryButton("Найти релиз");
                checkOneBtn.IsEnabled = !_isBusy;
                ActionFeedback.Bind(checkOneBtn, "Проверяю…", () => CheckSingleAsync(id), _statusText);
                buttons.Children.Add(checkOneBtn);
            }
        }
        else
        {
            if (remote?.Status == ModuleAvailabilityStatus.CompatibleAvailable &&
                Version.TryParse(installed.Record.Version, out var curVer) &&
                remote.Manifest!.Version > curVer)
            {
                var updateBtn = ThemeTokens.CreatePrimaryButton($"Обновить до v{remote.Manifest.Version}");
                updateBtn.Margin = new Thickness(0, 0, 8, 6);
                updateBtn.IsEnabled = !_isBusy;
                ActionFeedback.Bind(updateBtn, "Обновляю…", () => InstallRemoteModuleAsync(id, remote), _statusText);
                buttons.Children.Add(updateBtn);
            }

            var toggleBtn = ThemeTokens.CreateSecondaryButton(installed.Record.Enabled ? "Отключить" : "Включить");
            toggleBtn.Margin = new Thickness(0, 0, 8, 6);
            toggleBtn.IsEnabled = !_isBusy;
            ActionFeedback.Bind(toggleBtn, "Переключаю…", () => ToggleModuleAsync(id, !installed.Record.Enabled), _statusText);
            buttons.Children.Add(toggleBtn);

            var removeBtn = ThemeTokens.CreateDangerButton("Удалить");
            removeBtn.Margin = new Thickness(0, 0, 0, 6);
            removeBtn.IsEnabled = !_isBusy;
            ActionFeedback.Bind(removeBtn, "Удаляю…", () => RemoveModuleAsync(id, name), _statusText);
            buttons.Children.Add(removeBtn);
        }

        // Действия находятся в отдельной строке; при узком окне WrapPanel
        // переносит кнопки, не сжимая описание и статус модуля.
        Grid.SetRow(buttons, 1);
        grid.Children.Add(buttons);
        return ThemeTokens.CreateCard(grid);
    }

    private static string BuildStatusLine(
        LoadedModuleHandle? installed,
        ModuleReleaseResolution? remote,
        out IBrush brush)
    {
        if (installed is not null)
        {
            if (installed.State == ModuleRuntimeState.Faulted)
            {
                brush = ThemeTokens.DangerBrush;
                return $"Установлен v{installed.Record.Version}, ошибка: {installed.ErrorMessage}";
            }

            if (installed.State is ModuleRuntimeState.IncompatiblePlatform or ModuleRuntimeState.IncompatibleContract)
            {
                brush = ThemeTokens.WarningBrush;
                return $"Установлен v{installed.Record.Version}, несовместим: {installed.ErrorMessage}";
            }
            if (remote?.Status == ModuleAvailabilityStatus.CompatibleAvailable &&
                Version.TryParse(installed.Record.Version, out var cur) &&
                remote.Manifest!.Version > cur)
            {
                brush = ThemeTokens.AccentBrush;
                return $"Установлен v{installed.Record.Version} • Доступно обновление v{remote.Manifest.Version}";
            }

            brush = installed.State == ModuleRuntimeState.Loaded ? ThemeTokens.SuccessBrush : ThemeTokens.TextMuted;
            return installed.State == ModuleRuntimeState.Loaded
                ? $"Установлен v{installed.Record.Version} · работает"
                : installed.Record.Enabled ? $"Установлен v{installed.Record.Version} · не загружен"
                : $"Установлен v{installed.Record.Version} · отключён";
        }

        if (remote is null)
        {
            brush = ThemeTokens.TextMuted;
            return "Не установлен (нажмите «Проверить релизы»)";
        }

        switch (remote.Status)
        {
            case ModuleAvailabilityStatus.CompatibleAvailable:
                brush = ThemeTokens.AccentBrush;
                return $"Готов к установке: v{remote.Manifest!.Version}";
            case ModuleAvailabilityStatus.IncompatiblePlatform:
                brush = ThemeTokens.WarningBrush;
                return $"Несовместим с ОС: {remote.Reason}";
            case ModuleAvailabilityStatus.IncompatibleContract:
                brush = ThemeTokens.WarningBrush;
                return $"Несовместим с версией контракта: {remote.Reason}";
            default:
                brush = ThemeTokens.TextMuted;
                return remote.Reason ?? "Совместимый модульный релиз не найден.";
        }
    }

    private ModuleReleaseResolution? GetUpdate(string id, string version) =>
        _remoteCache.TryGetValue(id, out var remote) && remote.Status == ModuleAvailabilityStatus.CompatibleAvailable &&
        Version.TryParse(version, out var current) && remote.Manifest!.Version > current ? remote : null;

    public string? GetAvailableVersion(string id, string version) => GetUpdate(id, version)?.Manifest?.Version.ToString();

    private async Task UpdateAllAsync()
    {
        if (_isBusy) return;
        var updates = _moduleManager.Modules.Select(h => (h.Record.Id, Release: GetUpdate(h.Record.Id, h.Record.Version)))
            .Where(x => x.Release is not null).ToArray();
        if (updates.Length == 0) return;
        _isBusy = true;
        RebuildList();
        var errors = new List<string>();
        try
        {
            foreach (var (id, release) in updates)
            {
                string? zip = null;
                try
                {
                    _statusText.Text = $"Обновляю {id}…";
                    zip = await _releaseClient.DownloadAndVerifyModuleZipAsync(release!, _paths.TempDirectory);
                    await _moduleManager.InstallFromZipAsync(zip);
                }
                catch (Exception ex) { _logger.Error($"Ошибка обновления {id}.", ex); errors.Add($"{id}: {ex.Message}"); }
                finally
                {
                    if (zip is not null && File.Exists(zip))
                    {
                        try { File.Delete(zip); }
                        catch (IOException ex) { _logger.Warn($"Не удалось удалить временный архив: {ex.Message}"); }
                    }
                }
            }
            _statusText.Text = errors.Count == 0 ? "Все обновления установлены." : string.Join("\n", errors);
        }
        finally { _isBusy = false; RebuildList(); }
    }

    public async Task RefreshCatalogAsync(bool forceRefresh = false, bool installedOnly = false,
        Func<bool>? autoUpdateEnabled = null, CancellationToken cancellationToken = default)
    {
        if (_isBusy || cancellationToken.IsCancellationRequested) return;
        _isBusy = true;
        _autoOnlyCatalog = installedOnly && autoUpdateEnabled is not null;
        using var cancellation = _catalogCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var entries = installedOnly ? _catalog.Where(entry => _moduleManager.GetLoadedModule(entry.Id) != null).ToArray()
            : _catalog.ToArray();
        _cancelCheck.IsVisible = true;
        _cancelCheck.IsEnabled = true;
        _statusText.Text = $"Проверяю релизы модулей на GitHub (0/{entries.Length})…";
        RebuildList();

        try
        {
            int completed = 0, errors = 0;
            foreach (var entry in entries)
            {
                try
                {
                    var resolution = await _releaseClient.FindLatestCompatibleModuleAsync(entry, cancellation.Token, forceRefresh: forceRefresh);
                    _remoteCache[entry.Id] = resolution;
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    errors++;
                    _logger.Warn($"Не удалось проверить релизы {entry.Repository}: {ex.Message}");
                    _remoteCache[entry.Id] = new ModuleReleaseResolution(
                        ModuleAvailabilityStatus.NoModuleReleases,
                        null,
                        null,
                        null,
                        null,
                        $"Ошибка проверки GitHub: {ex.Message}",
                        null);
                }
                _statusText.Text = $"Проверено {++completed}/{entries.Length}.";
            }

            _statusText.Text = errors == 0 ? $"Проверка завершена в {DateTime.Now:dd.MM.yyyy HH:mm:ss}." : $"Проверка завершена с ошибками: {errors}/{entries.Length}. Подробности в карточках.";
            if (autoUpdateEnabled?.Invoke() == true && _moduleManager.InitialLoadComplete)
            {
                using var automatic = _automaticCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                try
                {
                    // Existing page gate is held throughout: no manual updates can
                    // download the same package in parallel. Only installed catalog
                    // modules, sequential, no additional check of release metadata.
                    foreach (var entry in entries)
                    {
                        if (autoUpdateEnabled?.Invoke() != true) break;
                        automatic.Token.ThrowIfCancellationRequested();
                        var installed = _moduleManager.GetLoadedModule(entry.Id);
                        var release = installed is null ? null : GetUpdate(entry.Id, installed.Record.Version);
                        if (release is null) continue;
                        _statusText.Text = Local($"Подготавливаю автообновление {entry.Name}…",
                            $"Preparing automatic update for {entry.Name}…");
                        await _moduleManager.StageAutomaticUpdateAsync(entry, release, _releaseClient, automatic.Token);
                    }
                    _statusText.Text = Local("Проверка модулей завершена. Статус автообновлений в карточках.",
                        "Module check finished. Automatic update status is shown on each module card.");
                }
                catch (OperationCanceledException) when (automatic.IsCancellationRequested && !cancellation.IsCancellationRequested)
                {
                    _statusText.Text = Local("Подготовка автообновлений остановлена.", "Automatic update staging stopped.");
                }
                finally { _automaticCancellation = null; }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            _statusText.Text = "Проверка релизов отменена.";
        }
        finally
        {
            _catalogCancellation = null;
            _autoOnlyCatalog = false;
            _cancelCheck.IsVisible = false;
            _isBusy = false;
            RebuildList();
        }
    }

    private async Task CheckSingleAsync(string moduleId)
    {
        var entry = _catalog.FirstOrDefault(e => e.Id.Equals(moduleId, StringComparison.OrdinalIgnoreCase));
        if (entry is null || _isBusy)
            return;

        _isBusy = true;
        _statusText.Text = $"Проверяю релизы {entry.Name}…";
        RebuildList();
        try
        {
            _remoteCache[entry.Id] = await _releaseClient.FindLatestCompatibleModuleAsync(entry, forceRefresh: true);
            _statusText.Text = $"Проверка {entry.Name} завершена в {DateTime.Now:HH:mm:ss}.";
        }
        catch (Exception ex)
        {
            _statusText.Text = $"Ошибка проверки {entry.Name}: {ex.Message}";
            _logger.Error($"Ошибка проверки релиза {entry.Id}.", ex);
            await _dialogs.ShowErrorAsync("Ошибка проверки релиза", ex.Message);
        }
        finally
        {
            _isBusy = false;
            RebuildList();
        }
    }

    private async Task InstallRemoteModuleAsync(string moduleId, ModuleReleaseResolution resolution)
    {
        if (_isBusy) return;
        _isBusy = true;
        _statusText.Text = $"Скачиваю и проверяю пакет {moduleId}…";
        RebuildList();

        string? downloadedZip = null;
        try
        {
            downloadedZip = await _releaseClient.DownloadAndVerifyModuleZipAsync(resolution, _paths.TempDirectory);
            var record = await _moduleManager.InstallFromZipAsync(downloadedZip);
            _statusText.Text = $"Модуль {record.Name} v{record.Version} установлен.";
            await _dialogs.ShowInfoAsync("Установка модуля", $"Модуль {record.Name} v{record.Version} успешно установлен и активирован.");
        }
        catch (Exception ex)
        {
            _statusText.Text = $"Ошибка установки {moduleId}: {ex.Message}";
            _logger.Error($"Ошибка установки модуля {moduleId}.", ex);
            await _dialogs.ShowErrorAsync("Ошибка установки модуля", ex.Message);
        }
        finally
        {
            if (downloadedZip is not null && File.Exists(downloadedZip))
            {
                try { File.Delete(downloadedZip); } catch { }
            }
            _isBusy = false;
            RebuildList();
        }
    }

    private async Task InstallFromLocalZipAsync()
    {
        if (_isBusy) return;
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Выберите ZIP-пакет модуля PCPulse",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Пакет модуля PCPulse (*.zip)") { Patterns = ["*.zip"] }
            ]
        });

        var localPath = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(localPath))
            return;

        _isBusy = true;
        _statusText.Text = "Устанавливаю локальный пакет модуля…";
        RebuildList();
        try
        {
            var record = await _moduleManager.InstallFromZipAsync(localPath);
            _statusText.Text = $"Модуль {record.Name} v{record.Version} установлен из ZIP.";
            await _dialogs.ShowInfoAsync("Установка из ZIP", $"Модуль {record.Name} v{record.Version} успешно подключён.");
        }
        catch (Exception ex)
        {
            _logger.Error("Ошибка установки локального ZIP модуля.", ex);
            await _dialogs.ShowErrorAsync("Не удалось установить модуль", ex.Message);
        }
        finally
        {
            _isBusy = false;
            RebuildList();
        }
    }

    private async Task ToggleModuleAsync(string moduleId, bool enabled)
    {
        if (_isBusy) return;
        _isBusy = true;
        try
        {
            _statusText.Text = enabled ? "Включаю модуль…" : "Отключаю модуль…";
            await _moduleManager.SetModuleEnabledAsync(moduleId, enabled);
            _statusText.Text = enabled ? "Модуль включён." : "Модуль отключён.";
        }
        catch (Exception ex)
        {
            _logger.Error($"Ошибка переключения модуля {moduleId}.", ex);
            await _dialogs.ShowErrorAsync("Ошибка модуля", ex.Message);
        }
        finally
        {
            _isBusy = false;
            RebuildList();
        }
    }

    private async Task RemoveModuleAsync(string moduleId, string name)
    {
        if (_isBusy) return;
        var confirmed = await _dialogs.ConfirmAsync(
            $"Удалить {name}?",
            $"Модуль «{name}» будет отключён и удалён из PCPulse. Его файлы данных в профиле пользователя сохранятся.",
            confirmText: "Удалить",
            cancelText: "Отмена",
            isDestructive: true);
        if (!confirmed)
            return;

        _isBusy = true;
        try
        {
            await _moduleManager.UninstallModuleAsync(moduleId);
            _statusText.Text = $"Модуль «{name}» удалён.";
        }
        catch (Exception ex)
        {
            _statusText.Text = $"Ошибка удаления {name}: {ex.Message}";
            _logger.Error($"Ошибка удаления модуля {moduleId}.", ex);
            await _dialogs.ShowErrorAsync("Ошибка удаления", ex.Message);
        }
        finally
        {
            _isBusy = false;
            RebuildList();
        }
    }
}
