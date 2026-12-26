using System.Collections.Concurrent;
using PCPulse.Contracts;
using PCPulse.Core.Catalog;
using PCPulse.Core.GitHub;
using PCPulse.Core.Elevation;
using PCPulse.Core.Logging;
using PCPulse.Core.Platform;
using PCPulse.Core.Security;
using PCPulse.Core.Settings;

namespace PCPulse.Core.Modules;

/// <summary>
/// Управляет установкой, загрузкой, изоляцией и жизненным циклом модулей PCPulse.
/// </summary>
public sealed class ModuleManager : IAsyncDisposable
{
    private readonly PulsePaths _paths;
    private readonly Version _hostVersion;
    private readonly IPulseDialogService _dialogService;
    private readonly PulseFileLogger _logger;
    private readonly InstalledModuleStore _store;
    private readonly ModuleAutoUpdateStore _autoUpdates;
    private readonly ConcurrentDictionary<string, AutomaticModuleUpdateStatus> _autoStatuses = new(StringComparer.OrdinalIgnoreCase);
    private int _initialLoadStarted, _initialLoadComplete;
    private readonly List<LoadedModuleHandle> _handles = [];
    // Начальная загрузка и команды установки могут пересечься: сохраняем
    // список только одной транзакцией за раз.
    private readonly SemaphoreSlim _mutations = new(1, 1);
    private int _disposing;
    // Снимок списка читается интерфейсом, пока загрузка/удаление идут в пуле потоков.
    private volatile IReadOnlyList<LoadedModuleHandle> _publishedHandles = Array.Empty<LoadedModuleHandle>();
    private void PublishHandles() => _publishedHandles = _handles.ToArray();

    public ModuleManager(
        PulsePaths paths,
        Version hostVersion,
        IPulseDialogService dialogService,
        PulseFileLogger logger)
    {
        _paths = paths;
        _hostVersion = hostVersion;
        _dialogService = dialogService;
        _logger = logger;
        _store = new InstalledModuleStore(paths);
        _autoUpdates = new ModuleAutoUpdateStore(paths);
    }

    public event Action<string>? ModuleSummaryInvalidated;
    public event Action? ModulesChanged;

    public IReadOnlyList<LoadedModuleHandle> Modules => _publishedHandles;

    public LoadedModuleHandle? GetLoadedModule(string moduleId) =>
        _publishedHandles.FirstOrDefault(m => m.Record.Id.Equals(moduleId, StringComparison.OrdinalIgnoreCase));

    public Task InitializeAndLoadAllAsync(CancellationToken cancellationToken = default, bool applyStagedUpdates = false)
        => RunMutationAsync(() => InitializeCoreAsync(applyStagedUpdates, cancellationToken), cancellationToken);

    public bool InitialLoadComplete => Volatile.Read(ref _initialLoadComplete) != 0;

    public AutomaticModuleUpdateStatus GetAutomaticUpdateStatus(string moduleId) =>
        _autoStatuses.TryGetValue(moduleId, out var state) ? state : new(AutomaticModuleUpdateState.None);

    /// <summary>Только загрузка и верификация; никогда не вызывает установку или выгрузку модуля.</summary>
    public async Task<AutomaticModuleUpdateStatus> StageAutomaticUpdateAsync(CatalogModuleEntry catalog,
        ModuleReleaseResolution release, GitHubReleaseClient client, CancellationToken cancellationToken = default)
    {
        if (!InitialLoadComplete || Volatile.Read(ref _disposing) != 0)
            return new(AutomaticModuleUpdateState.Busy);
        var installed = GetLoadedModule(catalog.Id)?.Record;
        if (installed is null) return new(AutomaticModuleUpdateState.None);
        AutomaticModuleUpdateStatus state;
        try
        {
            state = await _autoUpdates.StageAsync(catalog, installed, release,
                client.DownloadAndVerifyAutoModuleZipAsync, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.Error($"Не удалось подготовить автообновление {catalog.Id}.", ex);
            var prior = await _autoUpdates.ReadStatusAsync(installed, CancellationToken.None).ConfigureAwait(false);
            state = prior.State is AutomaticModuleUpdateState.Ready or AutomaticModuleUpdateState.Failed
                ? prior : new(AutomaticModuleUpdateState.Unavailable, release.Manifest?.Version.ToString());
        }
        _autoStatuses[catalog.Id] = state;
        return state;
    }

    private async Task RunMutationAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        await _mutations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposing) != 0, this);
            await action().ConfigureAwait(false);
        }
        finally { _mutations.Release(); }
    }

    private async Task InitializeCoreAsync(bool applyStagedUpdates, CancellationToken cancellationToken)
    {
        // Только первый нормальный запуск нового менеджера, до инициализации
        // каких-либо текущих модулей. Повторная загрузка не применяет пакеты.
        bool coldStart = Interlocked.Exchange(ref _initialLoadStarted, 1) == 0 && _handles.Count == 0;
        Volatile.Write(ref _initialLoadComplete, 0);
        _paths.EnsureCreated();
        await _store.ProcessPendingDeletesAsync(cancellationToken).ConfigureAwait(false);

        foreach (var existing in _handles)
            await existing.UnloadAsync(_logger).ConfigureAwait(false);
        _handles.Clear();
        PublishHandles();

        var records = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (coldStart && applyStagedUpdates)
            {
                try
                {
                    var pending = await _autoUpdates.PrepareStartupAsync(record, cancellationToken).ConfigureAwait(false);
                    if (pending is not null)
                    {
                        // Existing transaction validates and commits the replacement only
                        // after its initialization. The old module has NOT been initialized.
                        await InstallCoreAsync(pending.PackagePath, cancellationToken, pending.Record).ConfigureAwait(false);
                        _autoStatuses[record.Id] = new(AutomaticModuleUpdateState.Applied, pending.Record.Version);
                        continue; // candidate already loaded/disabled by the install transaction
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    _logger.Error($"Не удалось применить автообновление {record.Id}; сохраняю рабочую версию.", ex);
                    // Если после зафиксированной установки подписчик UI выбросил исключение,
                    // новую уже опубликованную версию не инициализируем второй раз.
                    if (GetLoadedModule(record.Id) is not null) continue;
                }
            }
            _autoStatuses[record.Id] = await _autoUpdates.ReadStatusAsync(record, cancellationToken).ConfigureAwait(false);
            var handle = new LoadedModuleHandle(record);
            _handles.Add(handle);
            PublishHandles();
            if (record.Enabled)
            {
                await LoadHandleAsync(handle, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                handle.State = ModuleRuntimeState.Disabled;
            }
        }

        PublishHandles();
        Volatile.Write(ref _initialLoadComplete, 1);
        ModulesChanged?.Invoke();
    }

    public async Task<InstalledModuleRecord> InstallFromZipAsync(
        string zipPath,
        CancellationToken cancellationToken = default)
    {
        await _mutations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposing) != 0, this);
            return await InstallCoreAsync(zipPath, cancellationToken).ConfigureAwait(false);
        }
        finally { _mutations.Release(); }
    }

    private async Task<InstalledModuleRecord> InstallCoreAsync(string zipPath, CancellationToken cancellationToken,
        PendingModuleUpdate? startupUpdate = null)
    {
        _paths.EnsureCreated();
        var stagingDir = Path.Combine(_paths.TempDirectory, "stage-" + Guid.NewGuid().ToString("N"));
        try
        {
            await ZipSafeExtractor.ExtractToDirectoryAsync(zipPath, stagingDir, cancellationToken).ConfigureAwait(false);
            var manifestPath = Path.Combine(stagingDir, "module.json");
            if (!File.Exists(manifestPath))
                throw new InvalidDataException("В корне архива модуля отсутствует обязательный файл module.json.");

            var manifestJson = await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false);
            var manifest = ModuleManifest.Parse(manifestJson);

            var currentPlatform = PulseContractVersion.GetCurrentPlatform();
            if ((manifest.SupportedPlatforms & currentPlatform) == 0)
                throw new PlatformNotSupportedException($"Модуль «{manifest.Name}» не поддерживает текущую ОС ({currentPlatform}).");

            if (!PulseContractVersion.IsCompatible(manifest.ContractVersion, out var contractError))
                throw new InvalidOperationException(contractError);
            // Отключённый модуль не запускается для проверки, но пакет без
            // точки входа нельзя принимать даже при обновлении отключённого.
            if (!File.Exists(PathGuard.ResolveSafeChildPath(stagingDir, manifest.EntryAssembly)))
                throw new InvalidOperationException($"В пакете модуля «{manifest.Id}» отсутствует точка входа «{manifest.EntryAssembly}».");

            var records = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
            var previous = records.FirstOrDefault(r => r.Id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase));
            var previousHandle = GetLoadedModule(manifest.Id);
            if (startupUpdate is not null && (manifest.Id != startupUpdate.Id ||
                manifest.Version.ToString() != startupUpdate.Version || previous is null ||
                !ModuleAutoUpdateStore.MatchesBase(startupUpdate, previous) || previousHandle is not null))
                throw new InvalidDataException("Состояние модуля изменилось после подготовки автообновления.");
            // Каждая попытка получает отдельный каталог, включая переустановку той же версии.
            var targetDir = _paths.GetModuleVersionDirectory(manifest.Id, manifest.Version) + "-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(Path.GetDirectoryName(targetDir)!);
            Directory.Move(stagingDir, targetDir);
            var newRecord = new InstalledModuleRecord(manifest.Id, manifest.Name, manifest.Description,
                manifest.Version.ToString(), manifest.ContractVersion, targetDir, Enabled: previous?.Enabled ?? true);
            var handle = new LoadedModuleHandle(newRecord);
            try
            {
                if (newRecord.Enabled)
                    await LoadHandleAsync(handle, cancellationToken).ConfigureAwait(false);
                else
                    handle.State = ModuleRuntimeState.Disabled;
                cancellationToken.ThrowIfCancellationRequested();
                if (newRecord.Enabled && handle.State != ModuleRuntimeState.Loaded)
                    throw new InvalidOperationException($"Не удалось установить модуль «{manifest.Id}»: {handle.ErrorMessage}");
                if (previous is not null)
                    records.Remove(previous);
                records.Add(newRecord);
                await _store.SaveAsync(records, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await handle.UnloadAsync(_logger).ConfigureAwait(false);
                try { await TryDeleteOrScheduleAsync(targetDir, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { _logger.Error("Не удалось очистить каталог неудачной установки.", ex); }
                _logger.Warn($"Установка модуля «{manifest.Id}» отменена.");
                throw;
            }

            if (previousHandle is not null)
            {
                await previousHandle.UnloadAsync(_logger).ConfigureAwait(false);
                _handles.Remove(previousHandle);
            }
            _handles.Add(handle);
            PublishHandles();
            if (previous is not null)
            {
                try { await TryDeleteOrScheduleAsync(previous.InstallDirectory, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { _logger.Error("Не удалось очистить предыдущую версию модуля.", ex); }
            }
            if (startupUpdate is null) _autoStatuses.TryRemove(manifest.Id, out _);
            _logger.Info($"Установлен модуль «{manifest.Id}» версии {manifest.Version}.");
            ModulesChanged?.Invoke();
            return newRecord;
        }
        finally
        {
            if (Directory.Exists(stagingDir))
            {
                try { Directory.Delete(stagingDir, recursive: true); } catch { }
            }
        }
    }

    public Task SetModuleEnabledAsync(
        string moduleId,
        bool enabled,
        CancellationToken cancellationToken = default)
        => RunMutationAsync(() => SetEnabledCoreAsync(moduleId, enabled, cancellationToken), cancellationToken);

    private async Task SetEnabledCoreAsync(string moduleId, bool enabled, CancellationToken cancellationToken)
    {
        var handle = GetLoadedModule(moduleId)
            ?? throw new InvalidOperationException($"Модуль «{moduleId}» не установлен.");

        var records = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        var index = records.FindIndex(r => r.Id.Equals(moduleId, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            throw new InvalidOperationException($"Запись о модуле «{moduleId}» не найдена.");

        // Повторное включение уже работающего экземпляра не создаёт ещё
        // один модуль и не теряет его контекст, настройки и представление.
        if (handle.Record.Enabled == enabled && records[index].Enabled == enabled &&
            (enabled ? handle.State == ModuleRuntimeState.Loaded : handle.State == ModuleRuntimeState.Disabled))
            return;

        var updated = records[index] with { Enabled = enabled };
        records[index] = updated;
        await _store.SaveAsync(records, cancellationToken).ConfigureAwait(false);

        handle.Record = updated;
        // Запись уже зафиксирована. Доводим переход до согласованного
        // состояния даже при отмене после сохранения списка модулей.
        handle.State = ModuleRuntimeState.Disabled;
        await handle.UnloadAsync(_logger).ConfigureAwait(false);
        if (!enabled)
            handle.ErrorMessage = null;
        else
            await LoadHandleAsync(handle, CancellationToken.None).ConfigureAwait(false);

        ModulesChanged?.Invoke();
        if (enabled && handle.State != ModuleRuntimeState.Loaded)
            throw new InvalidOperationException($"Не удалось включить модуль «{moduleId}»: {handle.ErrorMessage}");
    }

    public Task UninstallModuleAsync(string moduleId, CancellationToken cancellationToken = default)
        => RunMutationAsync(() => UninstallCoreAsync(moduleId, cancellationToken), cancellationToken);

    private async Task UninstallCoreAsync(string moduleId, CancellationToken cancellationToken)
    {
        var handle = GetLoadedModule(moduleId);
        var records = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        var existing = records.FirstOrDefault(r => r.Id.Equals(moduleId, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            records.Remove(existing);
            // До успешной записи нельзя выгружать модуль: отмена или ошибка
            // диска иначе оставит UI и сохранённый список в разных состояниях.
            await _store.SaveAsync(records, cancellationToken).ConfigureAwait(false);
        }
        if (handle is not null)
        {
            handle.State = ModuleRuntimeState.Disabled;
            await handle.UnloadAsync(_logger).ConfigureAwait(false);
            _handles.Remove(handle);
            PublishHandles();
        }
        if (existing is not null)
        {
            try { await TryDeleteOrScheduleAsync(existing.InstallDirectory, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { _logger.Error("Не удалось очистить каталог удалённого модуля.", ex); }
        }

        _autoStatuses.TryRemove(moduleId, out _);
        ModulesChanged?.Invoke();
    }

    public Avalonia.Controls.Control? GetOrCreateView(string moduleId)
    {
        var handle = GetLoadedModule(moduleId);
        if (handle is null || handle.State != ModuleRuntimeState.Loaded || handle.Module is null)
            return null;

        if (handle.CachedView is not null)
            return handle.CachedView;

        try
        {
            handle.CachedView = handle.Module.CreateView();
            return handle.CachedView;
        }
        catch (Exception ex)
        {
            handle.State = ModuleRuntimeState.Faulted;
            handle.ErrorMessage = $"Ошибка создания интерфейса модуля: {ex.Message}";
            _logger.Error($"Сбой CreateView для модуля «{moduleId}».", ex);
            return null;
        }
    }

    public async Task RefreshAllSummariesAsync(CancellationToken cancellationToken = default)
    {
        foreach (var handle in Modules)
            await RefreshSummaryAsync(handle, cancellationToken);
    }

    public Task RefreshSummaryAsync(string moduleId, CancellationToken cancellationToken = default) =>
        RefreshSummaryAsync(GetLoadedModule(moduleId), cancellationToken);

    private async Task RefreshSummaryAsync(LoadedModuleHandle? handle, CancellationToken cancellationToken)
    {
        if (handle?.State != ModuleRuntimeState.Loaded || handle.Module is not { } module)
            return;

        try
        {
            var summary = await module.GetSummaryAsync(cancellationToken).ConfigureAwait(false);
            if (ReferenceEquals(handle.Module, module))
                handle.LastSummary = summary;
        }
        catch (Exception ex)
        {
            _logger.Warn($"Не удалось получить сводку модуля «{handle.Record.Id}»: {ex.Message}");
        }
    }

    private async Task LoadHandleAsync(LoadedModuleHandle handle, CancellationToken cancellationToken)
    {
        var record = handle.Record;
        _logger.Info($"Загрузка модуля {record.Id} {record.Version}.");
        try
        {
            EnsureOwnedModulePath(record.InstallDirectory);
            if (!Directory.Exists(record.InstallDirectory))
                throw new DirectoryNotFoundException($"Каталог модуля не найден: {record.InstallDirectory}");

            var manifestPath = Path.Combine(record.InstallDirectory, "module.json");
            var manifest = ModuleManifest.Parse(await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false));
            if (!string.Equals(record.Id, manifest.Id, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(record.Version, manifest.Version.ToString(), StringComparison.Ordinal))
                throw new InvalidDataException("Манифест не соответствует записи установленного модуля.");
            handle.Manifest = manifest;

            var currentPlatform = PulseContractVersion.GetCurrentPlatform();
            if ((manifest.SupportedPlatforms & currentPlatform) == 0)
            {
                handle.State = ModuleRuntimeState.IncompatiblePlatform;
                handle.ErrorMessage = $"Модуль не поддерживает ОС {currentPlatform}.";
                return;
            }

            if (!PulseContractVersion.IsCompatible(manifest.ContractVersion, out var contractReason))
            {
                handle.State = ModuleRuntimeState.IncompatibleContract;
                handle.ErrorMessage = contractReason;
                return;
            }

            var entryPath = PathGuard.ResolveSafeChildPath(record.InstallDirectory, manifest.EntryAssembly);
            if (!File.Exists(entryPath))
                throw new FileNotFoundException($"Не найдена точка входа модуля «{manifest.EntryAssembly}».", entryPath);

            var loadContext = new ModuleLoadContext(manifest.Id, entryPath);
            handle.LoadContext = loadContext;

            var assembly = loadContext.LoadFromAssemblyPath(entryPath);
            var moduleType = assembly.GetType(manifest.EntryType, throwOnError: true, ignoreCase: false)!;
            if (!typeof(IPulseModule).IsAssignableFrom(moduleType))
                throw new InvalidCastException($"Тип «{manifest.EntryType}» не реализует IPulseModule текущего контракта.");

            var instance = (IPulseModule)(Activator.CreateInstance(moduleType)
                ?? throw new InvalidOperationException($"Не удалось создать экземпляр «{manifest.EntryType}»."));

            var moduleDataDir = _paths.GetModuleDataDirectory(manifest.Id);
            Directory.CreateDirectory(moduleDataDir);

            var hostContext = new HostContextImpl(
                manifest.Id,
                moduleDataDir,
                record.InstallDirectory,
                _hostVersion,
                _dialogService,
                new ProcessElevationService(record.InstallDirectory, manifest),
                _logger.ForSource(manifest.Id),
                new JsonSettingsStore(moduleDataDir),
                () => ModuleSummaryInvalidated?.Invoke(manifest.Id));

            handle.Module = instance;
            await instance.InitializeAsync(hostContext, cancellationToken).ConfigureAwait(false);
            handle.State = ModuleRuntimeState.Loaded;
            handle.ErrorMessage = null;

            try
            {
                handle.LastSummary = await instance.GetSummaryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Warn($"Ошибка начальной сводки модуля «{manifest.Id}»: {ex.Message}");
            }
        }
        catch (Exception ex)
        {
            _logger.Error($"Ошибка загрузки модуля «{record.Id}».", ex);
            await handle.UnloadAsync(_logger).ConfigureAwait(false);
            handle.State = ModuleRuntimeState.Faulted;
            handle.ErrorMessage = ex switch
            {
                FileNotFoundException fnf when string.IsNullOrWhiteSpace(fnf.Message) && !string.IsNullOrWhiteSpace(fnf.FileName)
                    => $"Не найдена сборка или файл: {fnf.FileName}",
                _ when string.IsNullOrWhiteSpace(ex.Message) => ex.GetType().Name,
                _ => ex.Message
            };
        }
    }

    private async Task TryDeleteOrScheduleAsync(string directoryPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            return;
        EnsureOwnedModulePath(directoryPath);

        try
        {
            Directory.Delete(directoryPath, recursive: true);
        }
        catch
        {
            await _store.AddPendingDeleteAsync(directoryPath, cancellationToken).ConfigureAwait(false);
        }
    }

    private void EnsureOwnedModulePath(string directoryPath)
    {
        if (!Path.IsPathFullyQualified(directoryPath))
            throw new UnauthorizedAccessException("Недопустимый путь каталога модуля.");
        var relative = Path.GetRelativePath(_paths.ModulesDirectory, directoryPath);
        _ = PathGuard.ResolveSafeChildPath(_paths.ModulesDirectory, relative);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposing, 1) != 0)
            return;
        await _mutations.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var handle in _handles)
            {
                handle.State = ModuleRuntimeState.Disabled;
                await handle.UnloadAsync(_logger).ConfigureAwait(false);
            }
            _handles.Clear();
            PublishHandles();
        }
        finally { _mutations.Release(); }
    }

    private sealed class HostContextImpl : IPulseHostContext
    {
        private readonly Action _onSummaryRefresh;

        public HostContextImpl(
            string moduleId,
            string moduleDataDirectory,
            string moduleInstallDirectory,
            Version hostVersion,
            IPulseDialogService dialogs,
            IPulseElevationService elevation,
            IPulseLogger logger,
            IPulseSettingsStore settings,
            Action onSummaryRefresh)
        {
            ModuleId = moduleId;
            ModuleDataDirectory = moduleDataDirectory;
            ModuleInstallDirectory = moduleInstallDirectory;
            HostVersion = hostVersion;
            Dialogs = dialogs;
            Elevation = elevation;
            Logger = logger;
            Settings = settings;
            _onSummaryRefresh = onSummaryRefresh;
        }

        public string ModuleId { get; }
        public string ModuleDataDirectory { get; }
        public string ModuleInstallDirectory { get; }
        public Version HostVersion { get; }
        public string ContractVersion => PulseContractVersion.Current;
        public IPulseDialogService Dialogs { get; }
        public IPulseElevationService Elevation { get; }
        public IPulseLogger Logger { get; }
        public IPulseSettingsStore Settings { get; }
        public void RequestSummaryRefresh() => _onSummaryRefresh();
    }
}
