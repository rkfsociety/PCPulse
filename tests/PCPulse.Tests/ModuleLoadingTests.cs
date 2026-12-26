using System.IO.Compression;
using PCPulse.Contracts;
using PCPulse.Core.Catalog;
using PCPulse.Core.GitHub;
using PCPulse.Core.Security;
using PCPulse.Core.Logging;
using PCPulse.Core.Modules;
using PCPulse.Core.Platform;
using Xunit;

namespace PCPulse.Tests;

public sealed class ModuleLoadingTests : IDisposable
{
    private readonly string _rootDir = Path.Combine(Path.GetTempPath(), "pcpulse-mod-tests-" + Guid.NewGuid().ToString("N"));
    private readonly PulsePaths _paths;

    public ModuleLoadingTests()
    {
        _paths = new PulsePaths(_rootDir);
        _paths.EnsureCreated();
    }

    public void Dispose()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        if (Directory.Exists(_rootDir))
        {
            try
            {
                Directory.Delete(_rootDir, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task InstallAndLoadSampleModule_LoadsInIsolatedContext_CachesView_AndDisposesOnDisable()
    {
        var zipPath = CreateSampleModuleZip();
        var logger = new PulseFileLogger(_paths.LogsDirectory, "host");
        await using var manager = new ModuleManager(
            _paths,
            new Version(0, 1, 0),
            new StubDialogService(),
            logger);

        var installed = await manager.InstallFromZipAsync(zipPath);
        Assert.Equal("sample-module", installed.Id);
        Assert.True(installed.Enabled);

        await manager.InitializeAndLoadAllAsync();

        var handle = manager.GetLoadedModule("sample-module");
        Assert.NotNull(handle);
        Assert.Equal(ModuleRuntimeState.Loaded, handle!.State);
        Assert.NotNull(handle.Module);
        Assert.NotEqual(typeof(IPulseModule).Assembly, handle.Module!.GetType().Assembly);

        var summary = await handle.Module.GetSummaryAsync();
        Assert.NotNull(summary);
        Assert.Contains("Эталонный модуль", summary!.Headline);

        var initial = handle.LastSummary;
        Assert.NotNull(initial);
        await manager.RefreshSummaryAsync("unrelated");
        Assert.Same(initial, handle.LastSummary);
        await manager.RefreshSummaryAsync(installed.Id);
        Assert.NotSame(initial, handle.LastSummary);
        Assert.Equal(initial, handle.LastSummary);

        var view1 = manager.GetOrCreateView("sample-module");
        var view2 = manager.GetOrCreateView("sample-module");
        Assert.NotNull(view1);
        Assert.Same(view1, view2);

        await manager.SetModuleEnabledAsync("sample-module", enabled: false);
        var disabledHandle = manager.GetLoadedModule("sample-module");
        Assert.NotNull(disabledHandle);
        Assert.Equal(ModuleRuntimeState.Disabled, disabledHandle!.State);
    }

    [Fact]
    public async Task InitializeAndLoadAllAsync_IsolatesBrokenModuleFailure_AndCleansPendingDeletes()
    {
        var pendingDir = Path.Combine(_paths.ModulesDirectory, "old-mod", "1.0.0");
        Directory.CreateDirectory(pendingDir);
        await File.WriteAllTextAsync(Path.Combine(pendingDir, "stale.dll"), "stale");
        var store = new InstalledModuleStore(_paths);
        await store.AddPendingDeleteAsync(pendingDir);

        var brokenZip = CreateBrokenModuleZip();
        var goodZip = CreateSampleModuleZip();
        var logger = new PulseFileLogger(_paths.LogsDirectory, "host");
        await using var manager = new ModuleManager(_paths, new Version(0, 1, 0), new StubDialogService(), logger);

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.InstallFromZipAsync(brokenZip));
        await manager.InstallFromZipAsync(goodZip);

        await manager.InitializeAndLoadAllAsync();

        Assert.False(Directory.Exists(pendingDir));
        var broken = manager.GetLoadedModule("broken-mod");
        var good = manager.GetLoadedModule("sample-module");
        Assert.Null(broken);
        Assert.NotNull(good);
        Assert.Equal(ModuleRuntimeState.Loaded, good!.State);
    }

    [Fact]
    public async Task ReplacingDisabledModule_PreservesDisabledState()
    {
        await using var manager = new ModuleManager(_paths, new Version(0, 1, 0),
            new StubDialogService(), new PulseFileLogger(_paths.LogsDirectory, "host"));
        var zip = CreateSampleModuleZip();
        var first = await manager.InstallFromZipAsync(zip);
        await manager.SetModuleEnabledAsync(first.Id, false);
        var replacement = await manager.InstallFromZipAsync(zip);
        Assert.False(replacement.Enabled);
        Assert.Equal(ModuleRuntimeState.Disabled, manager.GetLoadedModule(first.Id)!.State);
        await manager.SetModuleEnabledAsync(first.Id, true);
        Assert.Equal(ModuleRuntimeState.Loaded, manager.GetLoadedModule(first.Id)!.State);
    }

    [Fact]
    public async Task RepeatedEnableAndCancelledUninstallPreserveLoadedInstance()
    {
        await using var manager = new ModuleManager(_paths, new Version(0, 1, 0),
            new StubDialogService(), new PulseFileLogger(_paths.LogsDirectory, "host"));
        var record = await manager.InstallFromZipAsync(CreateSampleModuleZip());
        var handle = manager.GetLoadedModule(record.Id)!;
        var instance = handle.Module;
        var view = manager.GetOrCreateView(record.Id);
        await manager.SetModuleEnabledAsync(record.Id, true);
        Assert.Same(instance, handle.Module);
        Assert.Same(view, manager.GetOrCreateView(record.Id));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            manager.UninstallModuleAsync(record.Id, cancelled.Token));
        Assert.Same(handle, manager.GetLoadedModule(record.Id));
        Assert.Same(instance, handle.Module);
        Assert.Equal(record, Assert.Single(await new InstalledModuleStore(_paths).LoadAsync()));
        Assert.True(Directory.Exists(record.InstallDirectory));
    }

    [Fact]
    public async Task ConcurrentInstallationDoesNotDuplicateHandlesOrRecords()
    {
        await using var manager = new ModuleManager(_paths, new Version(0, 1, 0),
            new StubDialogService(), new PulseFileLogger(_paths.LogsDirectory, "host"));
        var zip = CreateSampleModuleZip();
        var results = await Task.WhenAll(manager.InstallFromZipAsync(zip), manager.InstallFromZipAsync(zip));
        Assert.NotEqual(results[0].InstallDirectory, results[1].InstallDirectory);
        var handle = Assert.Single(manager.Modules);
        Assert.Equal(ModuleRuntimeState.Loaded, handle.State);
        Assert.Equal(results[1], handle.Record);
        Assert.Equal(results[1], Assert.Single(await new InstalledModuleStore(_paths).LoadAsync()));
    }

    [Fact]
    public async Task UninstallDoesNotRemoveDirectoryOutsideHostModules()
    {
        // Повреждённая запись не должна позволять удалять произвольные каталоги.
        var external = Path.Combine(_rootDir, "unrelated");
        Directory.CreateDirectory(external);
        await File.WriteAllTextAsync(Path.Combine(external, "keep.txt"), "keep");
        var store = new InstalledModuleStore(_paths);
        await store.SaveAsync([new("bad-record", "Bad", "", "1.0.0", "1.0", external, false)]);
        await using var manager = new ModuleManager(_paths, new Version(0, 1, 0),
            new StubDialogService(), new PulseFileLogger(_paths.LogsDirectory, "host"));
        await manager.InitializeAndLoadAllAsync();
        await manager.UninstallModuleAsync("bad-record");
        Assert.Empty(await store.LoadAsync());
        Assert.True(File.Exists(Path.Combine(external, "keep.txt")));
    }

    [Fact]
    public async Task FailedReplacementPreservesInstalledModule()
    {
        await using var manager = new ModuleManager(_paths, new Version(0, 1, 0),
            new StubDialogService(), new PulseFileLogger(_paths.LogsDirectory, "host"));
        var original = await manager.InstallFromZipAsync(CreateSampleModuleZip());
        var originalHandle = manager.GetLoadedModule(original.Id);
        var broken = CreateBrokenModuleZip();
        using (var zip = ZipFile.Open(broken, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("module.json")!;
            string json;
            using (var reader = new StreamReader(entry.Open()))
                json = await reader.ReadToEndAsync();
            entry.Delete();
            using var writer = new StreamWriter(zip.CreateEntry("module.json").Open());
            await writer.WriteAsync(json.Replace("broken-mod", "sample-module"));
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.InstallFromZipAsync(broken));
        Assert.Same(originalHandle, manager.GetLoadedModule(original.Id));
        Assert.Equal(ModuleRuntimeState.Loaded, originalHandle!.State);
        var records = await new InstalledModuleStore(_paths).LoadAsync();
        Assert.Equal(original, Assert.Single(records));
        Assert.True(Directory.Exists(original.InstallDirectory));

        await manager.SetModuleEnabledAsync(original.Id, false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.InstallFromZipAsync(broken));
        Assert.Same(originalHandle, manager.GetLoadedModule(original.Id));
        Assert.Equal(ModuleRuntimeState.Disabled, originalHandle!.State);
        Assert.Equal(original with { Enabled = false }, Assert.Single(await new InstalledModuleStore(_paths).LoadAsync()));
        await manager.SetModuleEnabledAsync(original.Id, true);
        Assert.Equal(ModuleRuntimeState.Loaded, originalHandle.State);
    }

    [Fact]
    public async Task ZipRejectsTooManyEntries()
    {
        var path = Path.Combine(_rootDir, "many.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            for (var i = 0; i <= PCPulse.Core.Security.ZipSafeExtractor.MaxEntries; i++)
                zip.CreateEntry(i.ToString());
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PCPulse.Core.Security.ZipSafeExtractor.ExtractToDirectoryAsync(path, Path.Combine(_rootDir, "extract")));
    }

    [Fact]
    public async Task UninstallModuleAsync_WhenDirectoryLocked_PersistsPendingDeleteBeforeReturning()
    {
        var zipPath = CreateSampleModuleZip();
        var logger = new PulseFileLogger(_paths.LogsDirectory, "host");
        await using var manager = new ModuleManager(_paths, new Version(0, 1, 0), new StubDialogService(), logger);
        var record = await manager.InstallFromZipAsync(zipPath);

        var lockFilePath = Path.Combine(record.InstallDirectory, "lock.tmp");
        await File.WriteAllTextAsync(lockFilePath, "locked");
        using var lockStream = new FileStream(lockFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(record.InstallDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        try
        {
            await manager.UninstallModuleAsync(record.Id);

            if (Directory.Exists(record.InstallDirectory))
            {
                Assert.True(File.Exists(_paths.PendingDeletesFile));
                var pendingJson = await File.ReadAllTextAsync(_paths.PendingDeletesFile);
                Assert.Contains(record.Id, pendingJson);
            }
        }
        finally
        {
            if (!OperatingSystem.IsWindows() && Directory.Exists(record.InstallDirectory))
            {
                File.SetUnixFileMode(
                    record.InstallDirectory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    [Fact]
    public async Task AutomaticModuleUpdateStagesOnceAndAppliesOnlyOnNextOptedInStartup()
    {
        var logger = new PulseFileLogger(_paths.LogsDirectory, "host");
        InstalledModuleRecord original;
        await using (var running = new ModuleManager(_paths, new Version(0, 1, 0), new StubDialogService(), logger))
        {
            original = await running.InstallFromZipAsync(CreateCatalogSampleZip("1.0.0"));
            var old = running.GetLoadedModule("diskpulse")!;
            var oldModule = old.Module;
            var updater = new ModuleAutoUpdateStore(_paths);
            var (catalog, release, package) = CatalogCandidate("1.1.0");
            int downloads = 0;
            async Task<string> Download(ModuleReleaseResolution _, string target, long maxBytes, CancellationToken token)
            {
                downloads++;
                Assert.True(new FileInfo(package).Length <= maxBytes);
                File.Copy(package, target, overwrite: false);
                return await Sha256Verifier.ComputeFileHashAsync(package, token);
            }
            Assert.Equal(AutomaticModuleUpdateState.Ready,
                (await updater.StageAsync(catalog, original, release, Download, CancellationToken.None)).State);
            Assert.Equal(AutomaticModuleUpdateState.Ready,
                (await updater.StageAsync(catalog, original, release, Download, CancellationToken.None)).State);
            Assert.Equal(1, downloads);
            Assert.Same(oldModule, running.GetLoadedModule("diskpulse")!.Module);
            Assert.Equal("1.0.0", Assert.Single(await new InstalledModuleStore(_paths).LoadAsync()).Version);
        }

        // Opt-out on a normal launch must leave the installed module and staged candidate intact.
        await using (var optedOut = new ModuleManager(_paths, new Version(0, 1, 0), new StubDialogService(), logger))
        {
            await optedOut.InitializeAndLoadAllAsync(applyStagedUpdates: false);
            Assert.Equal("1.0.0", optedOut.GetLoadedModule("diskpulse")!.Record.Version);
            Assert.Equal(AutomaticModuleUpdateState.Ready, optedOut.GetAutomaticUpdateStatus("diskpulse").State);
        }

        int before = File.ReadAllLines(logger.LogFilePath).Count(line => line.Contains("Эталонный модуль инициализирован.", StringComparison.Ordinal));
        await using (var next = new ModuleManager(_paths, new Version(0, 1, 0), new StubDialogService(), logger))
        {
            await next.InitializeAndLoadAllAsync(applyStagedUpdates: true);
            Assert.Equal("1.1.0", next.GetLoadedModule("diskpulse")!.Record.Version);
            Assert.Single(next.Modules);
            Assert.Equal(ModuleRuntimeState.Loaded, next.GetLoadedModule("diskpulse")!.State);
            Assert.Equal(AutomaticModuleUpdateState.Applied, next.GetAutomaticUpdateStatus("diskpulse").State);
            int after = File.ReadAllLines(logger.LogFilePath).Count(line => line.Contains("Эталонный модуль инициализирован.", StringComparison.Ordinal));
            Assert.Equal(before + 1, after); // candidate initialized once; old was not loaded at this startup
            Assert.Equal("1.1.0", Assert.Single(await new InstalledModuleStore(_paths).LoadAsync()).Version);
        }
    }

    [Fact]
    public async Task FailedAutomaticCandidateKeepsOldModuleAndDoesNotRetrySameRelease()
    {
        var logger = new PulseFileLogger(_paths.LogsDirectory, "host");
        InstalledModuleRecord original;
        await using (var manager = new ModuleManager(_paths, new Version(0, 1, 0), new StubDialogService(), logger))
        {
            original = await manager.InstallFromZipAsync(CreateCatalogSampleZip("1.0.0"));
        }
        var (catalog, release, package) = CatalogCandidate("1.1.0", brokenEntryType: true);
        var updater = new ModuleAutoUpdateStore(_paths);
        int downloads = 0;
        async Task<string> Download(ModuleReleaseResolution _, string target, long __, CancellationToken token)
        {
            downloads++;
            File.Copy(package, target, overwrite: false);
            return await Sha256Verifier.ComputeFileHashAsync(package, token);
        }
        Assert.Equal(AutomaticModuleUpdateState.Ready,
            (await updater.StageAsync(catalog, original, release, Download, CancellationToken.None)).State);
        await using (var manager = new ModuleManager(_paths, new Version(0, 1, 0), new StubDialogService(), logger))
        {
            await manager.InitializeAndLoadAllAsync(applyStagedUpdates: true);
            Assert.Equal("1.0.0", manager.GetLoadedModule("diskpulse")!.Record.Version);
            Assert.Equal(ModuleRuntimeState.Loaded, manager.GetLoadedModule("diskpulse")!.State);
            Assert.Equal(AutomaticModuleUpdateState.Failed, manager.GetAutomaticUpdateStatus("diskpulse").State);
        }
        Assert.Equal("1.0.0", Assert.Single(await new InstalledModuleStore(_paths).LoadAsync()).Version);
        Assert.Equal(AutomaticModuleUpdateState.Failed,
            (await updater.StageAsync(catalog, original, release, Download, CancellationToken.None)).State);
        Assert.Equal(1, downloads);
        Assert.Null(await updater.PrepareStartupAsync(original, CancellationToken.None));
    }

    [Fact]
    public async Task AutomaticStartupDoesNotEnableDisabledModuleAndRejectsMismatchedAssets()
    {
        var logger = new PulseFileLogger(_paths.LogsDirectory, "host");
        InstalledModuleRecord original;
        await using (var manager = new ModuleManager(_paths, new Version(0, 1, 0), new StubDialogService(), logger))
        {
            original = await manager.InstallFromZipAsync(CreateCatalogSampleZip("1.0.0"));
            await manager.SetModuleEnabledAsync("diskpulse", false);
        }
        var (catalog, release, package) = CatalogCandidate("1.1.0");
        var updater = new ModuleAutoUpdateStore(_paths);
        int downloads = 0;
        async Task<string> Download(ModuleReleaseResolution _, string target, long __, CancellationToken token)
        {
            downloads++;
            File.Copy(package, target, overwrite: false);
            return await Sha256Verifier.ComputeFileHashAsync(package, token);
        }
        await updater.StageAsync(catalog, original, release with { ZipUrl = "https://example.com/package.zip" },
            Download, CancellationToken.None);
        Assert.Equal(0, downloads);
        await updater.StageAsync(catalog, original, release, Download, CancellationToken.None);
        await using var next = new ModuleManager(_paths, new Version(0, 1, 0), new StubDialogService(), logger);
        await next.InitializeAndLoadAllAsync(applyStagedUpdates: true);
        var loaded = next.GetLoadedModule("diskpulse")!;
        Assert.Equal("1.1.0", loaded.Record.Version);
        Assert.False(loaded.Record.Enabled);
        Assert.Equal(ModuleRuntimeState.Disabled, loaded.State);
        Assert.Null(loaded.Module);
    }

    private (CatalogModuleEntry Catalog, ModuleReleaseResolution Release, string Package) CatalogCandidate(string version, bool brokenEntryType = false)
    {
        var catalog = ModuleCatalog.LoadBuiltIn().Single(entry => entry.Id == "diskpulse");
        string package = CreateCatalogSampleZip(version, brokenEntryType);
        string manifestJson;
        using (var archive = ZipFile.OpenRead(package))
        using (var reader = new StreamReader(archive.GetEntry("module.json")!.Open()))
            manifestJson = reader.ReadToEnd();
        var manifest = ModuleManifest.Parse(manifestJson);
        string leaf = $"diskpulse-module-{version}-any.zip";
        string url = $"https://github.com/{catalog.Repository}/releases/download/v{version}/{leaf}";
        return (catalog, new(ModuleAvailabilityStatus.CompatibleAvailable, manifest, leaf, url, url + ".sha256", null, null), package);
    }

    private string CreateCatalogSampleZip(string version, bool brokenEntryType = false)
    {
        string path = Path.Combine(_rootDir, "catalog-test-" + Guid.NewGuid().ToString("N") + ".zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        archive.CreateEntryFromFile(Path.Combine(FindSampleModuleOutputDir(), "PCPulse.SampleModule.dll"), "PCPulse.SampleModule.dll");
        using var writer = new StreamWriter(archive.CreateEntry("module.json").Open());
        writer.Write(System.Text.Json.JsonSerializer.Serialize(new
        {
            id = "diskpulse", name = "Synthetic DiskPulse", version, contractVersion = "1.0",
            platforms = new[] { "windows", "linux" }, entryAssembly = "PCPulse.SampleModule.dll",
            entryType = brokenEntryType ? "PCPulse.SampleModule.Missing" : "PCPulse.SampleModule.SamplePulseModule"
        }));
        return path;
    }

    private string CreateSampleModuleZip()
    {
        var sampleBinDir = FindSampleModuleOutputDir();
        var zipPath = Path.Combine(_rootDir, "sample-module-1.0.0-any.zip");
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var file in Directory.GetFiles(sampleBinDir))
        {
            var name = Path.GetFileName(file);
            if (name.Equals("PCPulse.SampleModule.dll", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("module.json", StringComparison.OrdinalIgnoreCase))
            {
                archive.CreateEntryFromFile(file, name);
            }
        }
        return zipPath;
    }

    private string CreateBrokenModuleZip()
    {
        var zipPath = Path.Combine(_rootDir, "broken-mod-1.0.0-any.zip");
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        var entry = archive.CreateEntry("module.json");
        using (var writer = new StreamWriter(entry.Open()))
        {
            writer.Write("""
            {
              "id": "broken-mod",
              "name": "Broken",
              "description": "Missing DLL",
              "version": "1.0.0",
              "contractVersion": "1.0",
              "platforms": ["windows", "linux"],
              "entryAssembly": "DoesNotExist.dll",
              "entryType": "Broken.Missing"
            }
            """);
        }
        return zipPath;
    }

    private static string FindSampleModuleOutputDir()
    {
        var legacyOutput = Environment.GetEnvironmentVariable("PCPULSE_TEST_MODULE_OUTPUT");
        if (!string.IsNullOrWhiteSpace(legacyOutput))
            return legacyOutput;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PCPulse.sln")))
            dir = dir.Parent;

        Assert.NotNull(dir);
        var releaseDir = Path.Combine(dir!.FullName, "src", "PCPulse.SampleModule", "bin", "Release", "net10.0");
        if (File.Exists(Path.Combine(releaseDir, "PCPulse.SampleModule.dll")))
            return releaseDir;

        var debugDir = Path.Combine(dir.FullName, "src", "PCPulse.SampleModule", "bin", "Debug", "net10.0");
        Assert.True(File.Exists(Path.Combine(debugDir, "PCPulse.SampleModule.dll")),
            $"PCPulse.SampleModule.dll not found in {releaseDir} or {debugDir}");
        return debugDir;
    }

    private sealed class StubDialogService : IPulseDialogService
    {
        public Task ShowInfoAsync(string title, string message, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ShowErrorAsync(string title, string message, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<bool> ConfirmAsync(
            string title,
            string message,
            string confirmText = "Продолжить",
            string cancelText = "Отмена",
            bool isDestructive = false,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }
}
