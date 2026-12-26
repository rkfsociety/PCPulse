using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PCPulse.Contracts;
using PCPulse.Core.Catalog;
using PCPulse.Core.GitHub;
using PCPulse.Core.Platform;
using PCPulse.Core.Security;

namespace PCPulse.Core.Modules;

public enum AutomaticModuleUpdateState { None, Ready, Failed, Unavailable, Busy, Applied }

public sealed record AutomaticModuleUpdateStatus(AutomaticModuleUpdateState State, string? Version = null);

internal sealed record PendingModuleUpdate(string Id, string Version, string BaseVersion,
    string BaseFingerprint, string Sha256, int Slot, bool Attempted);

internal sealed record StartupModuleUpdate(PendingModuleUpdate Record, string PackagePath);

/// <summary>
/// Отдельное ограниченное хранилище автоматических обновлений. Не загружает код
/// модуля и не меняет каталог установленной версии. Один атомарный указатель
/// и два фиксированных слота пакета на известный модуль.
/// </summary>
internal sealed class ModuleAutoUpdateStore
{
    internal const long MaxPackageBytes = 256L * 1024 * 1024;
    private const int MaxMarkerBytes = 16 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };
    private readonly PulsePaths _paths;
    private readonly SemaphoreSlim _stageGate = new(1, 1);
    private string Root => Path.Combine(_paths.DataRoot, "module-auto-updates");

    public ModuleAutoUpdateStore(PulsePaths paths) => _paths = paths;

    internal static bool IsCatalogModule(string id) =>
        ModuleCatalog.LoadBuiltIn().Any(entry => entry.Id.Equals(id, StringComparison.Ordinal));

    private static bool IsCatalogEntry(CatalogModuleEntry entry) =>
        ModuleCatalog.LoadBuiltIn().Any(known => known.Id == entry.Id && known.Repository == entry.Repository &&
            known.Platforms == entry.Platforms);

    private string ModuleDirectory(string id)
    {
        if (!IsCatalogModule(id)) throw new InvalidDataException("Неизвестный модуль автообновления.");
        return PathGuard.ResolveSafeChildPath(Root, id);
    }

    private string MarkerPath(string id) => Path.Combine(ModuleDirectory(id), "pending.json");
    private string PackagePath(string id, int slot) => Path.Combine(ModuleDirectory(id),
        slot switch { 0 => "package-a.zip", 1 => "package-b.zip", _ => throw new InvalidDataException("Некорректный слот обновления.") });
    private string IncomingPath(string id) => Path.Combine(ModuleDirectory(id), "incoming.zip");

    private static string Fingerprint(InstalledModuleRecord record) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            record.Id + "\n" + record.Version + "\n" + (OperatingSystem.IsWindows()
                ? Path.GetFullPath(record.InstallDirectory).ToUpperInvariant()
                : Path.GetFullPath(record.InstallDirectory)))));

    internal static bool MatchesBase(PendingModuleUpdate pending, InstalledModuleRecord record) =>
        pending.Id == record.Id && pending.BaseVersion == record.Version && pending.BaseFingerprint == Fingerprint(record)
        && Version.TryParse(record.Version, out var current) && Version.TryParse(pending.Version, out var next) && next > current;

    private static bool SafeHash(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool IsOrdinaryFile(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget == null &&
                (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) == 0;
        }
        catch (FileNotFoundException) { return false; }
    }

    private static bool Missing(string path)
    {
        // A dangling symbolic link is not a missing file.
        try
        {
            if (new FileInfo(path).LinkTarget != null) return false;
            _ = File.GetAttributes(path);
            return false;
        }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }

    private static void EnsureSafeDirectory(string directory)
    {
        for (DirectoryInfo? node = new(directory); node != null; node = node.Parent)
        {
            var attributes = File.GetAttributes(node.FullName);
            if (node.LinkTarget != null ||
                (attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0 ||
                (attributes & FileAttributes.Directory) == 0)
                throw new UnauthorizedAccessException("Недопустимый каталог автообновления.");
        }
    }

    private void PrepareDirectory(string id)
    {
        EnsureSafeDirectory(_paths.DataRoot);
        if (Directory.Exists(Root)) EnsureSafeDirectory(Root);
        else if (!Missing(Root))
            throw new UnauthorizedAccessException("Недопустимое хранилище автообновления.");
        Directory.CreateDirectory(Root);
        EnsureSafeDirectory(Root);
        var directory = ModuleDirectory(id);
        if (Directory.Exists(directory)) EnsureSafeDirectory(directory);
        else if (!Missing(directory))
            throw new UnauthorizedAccessException("Недопустимый каталог пакета.");
        Directory.CreateDirectory(directory);
        EnsureSafeDirectory(directory);
    }

    private async Task<PendingModuleUpdate?> ReadMarkerAsync(string id, CancellationToken token)
    {
        var path = MarkerPath(id);
        if (Missing(path)) return null;
        EnsureSafeDirectory(ModuleDirectory(id));
        if (!IsOrdinaryFile(path)) throw new InvalidDataException("Недопустимый файл состояния автообновления.");

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        byte[] bytes = new byte[MaxMarkerBytes + 1];
        int length = 0;
        while (length < bytes.Length)
        {
            int read = await stream.ReadAsync(bytes.AsMemory(length), token).ConfigureAwait(false);
            if (read == 0) break;
            length += read;
        }
        if (length == bytes.Length) throw new InvalidDataException("Слишком большой файл состояния автообновления.");
        var pending = JsonSerializer.Deserialize<PendingModuleUpdate>(bytes.AsSpan(0, length), JsonOptions);
        if (pending is null || pending.Id != id || pending.Slot is < 0 or > 1 ||
            !SafeHash(pending.Sha256) || !SafeHash(pending.BaseFingerprint) ||
            !Version.TryParse(pending.Version, out var next) || next.ToString() != pending.Version ||
            !Version.TryParse(pending.BaseVersion, out var current) || next <= current)
            throw new InvalidDataException("Повреждённое состояние автообновления.");
        return pending;
    }

    private async Task WriteMarkerAsync(PendingModuleUpdate pending, CancellationToken token)
    {
        var final = MarkerPath(pending.Id);
        var temporary = final + ".writing";
        EnsureSafeDirectory(ModuleDirectory(pending.Id));
        if (!Missing(final) && !IsOrdinaryFile(final))
            throw new InvalidDataException("Недопустимый указатель автообновления.");
        bool owns = false;
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, useAsync: true))
            {
                owns = true;
                await JsonSerializer.SerializeAsync(stream, pending, JsonOptions, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, final, overwrite: true);
            owns = false;
        }
        finally
        {
            if (owns)
                try { if (IsOrdinaryFile(temporary)) File.Delete(temporary); } catch { }
        }
    }

    private static bool SafeAssetUrl(string? value, string repository, string leaf)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;
        string path = Uri.UnescapeDataString(uri.AbsolutePath);
        string prefix = "/" + repository + "/releases/download/";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var suffix = path[prefix.Length..].Split('/');
        return suffix.Length == 2 && suffix[0].Length > 0 && suffix[0] is not ("." or "..") &&
            suffix[1].Equals(leaf, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsEligibleRelease(CatalogModuleEntry catalog, InstalledModuleRecord record, ModuleReleaseResolution release)
    {
        if (!IsCatalogEntry(catalog) || record.Id != catalog.Id ||
            release.Status != ModuleAvailabilityStatus.CompatibleAvailable ||
            release.Manifest is not { } manifest || manifest.Id != catalog.Id ||
            !Version.TryParse(record.Version, out var installed) || manifest.Version <= installed ||
            (catalog.Platforms & PulseContractVersion.GetCurrentPlatform()) == 0 ||
            (manifest.SupportedPlatforms & PulseContractVersion.GetCurrentPlatform()) == 0 ||
            !PulseContractVersion.IsCompatible(manifest.ContractVersion, out _))
            return false;
        string prefix = $"{catalog.Id}-module-{manifest.Version}-";
        string? leaf = release.ZipFileName;
        if (leaf is null || (leaf != prefix + GitHubReleaseClient.GetCurrentRid() + ".zip" && leaf != prefix + "any.zip"))
            return false;
        return SafeAssetUrl(release.ZipUrl, catalog.Repository, leaf) &&
            SafeAssetUrl(release.Sha256Url, catalog.Repository, leaf + ".sha256");
    }

    private static async Task ValidatePackageAsync(string path, PendingModuleUpdate pending, CancellationToken token)
    {
        if (!IsOrdinaryFile(path) || new FileInfo(path).Length is <= 0 or > MaxPackageBytes ||
            !await Sha256Verifier.VerifyFileAsync(path, pending.Sha256, token).ConfigureAwait(false))
            throw new InvalidDataException("Пакет автообновления отсутствует, повреждён или слишком велик.");
        using var archive = ZipFile.OpenRead(path);
        if (archive.Entries.Count > ZipSafeExtractor.MaxEntries)
            throw new InvalidDataException("Слишком много записей пакета автообновления.");
        var entry = archive.GetEntry("module.json") ?? throw new InvalidDataException("Нет манифеста пакета.");
        var manifest = await GitHubReleaseClient.ReadBoundedAutoManifestAsync(entry, token).ConfigureAwait(false);
        if (manifest.Id != pending.Id || manifest.Version.ToString() != pending.Version ||
            (manifest.SupportedPlatforms & PulseContractVersion.GetCurrentPlatform()) == 0 ||
            !PulseContractVersion.IsCompatible(manifest.ContractVersion, out _) ||
            !archive.Entries.Any(e => e.FullName.Replace('\\', '/') == manifest.EntryAssembly && e.Length > 0))
            throw new InvalidDataException("Пакет автообновления не соответствует совместимому модулю.");
    }

    public async Task<AutomaticModuleUpdateStatus> ReadStatusAsync(InstalledModuleRecord record, CancellationToken token)
    {
        if (!IsCatalogModule(record.Id)) return new(AutomaticModuleUpdateState.None);
        try
        {
            var pending = await ReadMarkerAsync(record.Id, token).ConfigureAwait(false);
            if (pending is null || !MatchesBase(pending, record)) return new(AutomaticModuleUpdateState.None);
            if (pending.Attempted) return new(AutomaticModuleUpdateState.Failed, pending.Version);
            return IsOrdinaryFile(PackagePath(record.Id, pending.Slot))
                ? new(AutomaticModuleUpdateState.Ready, pending.Version)
                : new(AutomaticModuleUpdateState.Unavailable, pending.Version);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return new(AutomaticModuleUpdateState.Unavailable); }
    }

    /// <summary>Скачивает только в свободный слот; повторная проверка не скачивает тот же пакет.</summary>
    internal async Task<AutomaticModuleUpdateStatus> StageAsync(CatalogModuleEntry catalog, InstalledModuleRecord record,
        ModuleReleaseResolution release, Func<ModuleReleaseResolution, string, long, CancellationToken, Task<string>> download,
        CancellationToken token)
    {
        if (!IsEligibleRelease(catalog, record, release)) return await ReadStatusAsync(record, token).ConfigureAwait(false);
        if (!await _stageGate.WaitAsync(0, token).ConfigureAwait(false)) return new(AutomaticModuleUpdateState.Busy);
        string? ownedIncoming = null;
        try
        {
            PrepareDirectory(record.Id);
            var prior = await ReadMarkerAsync(record.Id, token).ConfigureAwait(false);
            var manifest = release.Manifest!;
            string version = manifest.Version.ToString();
            if (prior is not null && MatchesBase(prior, record) && Version.Parse(prior.Version) >= manifest.Version)
                return await ReadStatusAsync(record, token).ConfigureAwait(false);

            int slot = prior is null || prior.Slot == 1 ? 0 : 1;
            string incoming = IncomingPath(record.Id);
            if (!Missing(incoming))
                throw new InvalidDataException("Остался незавершённый временный пакет автообновления.");
            string target = PackagePath(record.Id, slot);
            if (!Missing(target) && !IsOrdinaryFile(target))
                throw new InvalidDataException("Недопустимый слот автообновления.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            string hash = await download(release, incoming, MaxPackageBytes, timeout.Token).ConfigureAwait(false);
            ownedIncoming = incoming;
            if (!SafeHash(hash))
                throw new InvalidDataException("Не подтверждена контрольная сумма пакета.");
            var pending = new PendingModuleUpdate(record.Id, version, record.Version, Fingerprint(record),
                hash.ToLowerInvariant(), slot, false);
            await ValidatePackageAsync(incoming, pending, timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            File.Move(incoming, target, overwrite: true);
            ownedIncoming = null;
            // Единственная точка публикации: активный старый слот не менялся.
            await WriteMarkerAsync(pending, timeout.Token).ConfigureAwait(false);
            return new(AutomaticModuleUpdateState.Ready, version);
        }
        finally
        {
            if (ownedIncoming is not null)
                try { if (IsOrdinaryFile(ownedIncoming)) File.Delete(ownedIncoming); } catch { }
            _stageGate.Release();
        }
    }

    /// <summary>
    /// Вызывается исключительно до первой загрузки данного модуля при обычном старте.
    /// Маркер попытки пишется перед установкой: авария/ошибка не запускает повтор автоматически.
    /// </summary>
    internal async Task<StartupModuleUpdate?> PrepareStartupAsync(InstalledModuleRecord record, CancellationToken token)
    {
        if (!IsCatalogModule(record.Id)) return null;
        var pending = await ReadMarkerAsync(record.Id, token).ConfigureAwait(false);
        if (pending is null || pending.Attempted || !MatchesBase(pending, record)) return null;
        string path = PackagePath(record.Id, pending.Slot);
        await WriteMarkerAsync(pending with { Attempted = true }, token).ConfigureAwait(false);
        await ValidatePackageAsync(path, pending, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return new(pending, path);
    }
}
