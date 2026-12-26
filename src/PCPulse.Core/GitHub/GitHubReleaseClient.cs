using System.Net;
using System.Net.Http.Headers;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using PCPulse.Contracts;
using PCPulse.Core.Catalog;
using PCPulse.Core.Modules;
using PCPulse.Core.Security;

namespace PCPulse.Core.GitHub;

public enum ModuleAvailabilityStatus
{
    CompatibleAvailable = 0,
    NoModuleReleases = 1,
    IncompatiblePlatform = 2,
    IncompatibleContract = 3
}

public sealed record ModuleReleaseResolution(
    ModuleAvailabilityStatus Status,
    ModuleManifest? Manifest,
    string? ZipFileName,
    string? ZipUrl,
    string? Sha256Url,
    string? Reason,
    string? LatestSkippedReason);

/// <summary>
/// Клиент GitHub Releases для поиска совместимых модулей по <c>.manifest.json</c> и безопасной загрузки с проверкой SHA-256.
/// </summary>
public sealed class GitHubReleaseClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly string? _githubToken;
    private readonly Dictionary<string, (DateTimeOffset Expires, ModuleReleaseResolution Result)> _moduleCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _moduleGate = new(1, 1);
    public Task<string?>? TokenTask { get; init; }

    public GitHubReleaseClient(HttpClient httpClient, string? githubToken = null)
    {
        _http = httpClient;
        _githubToken = githubToken;
    }

    public static HttpClient CreateDefaultHttpClient(Version hostVersion, Action? onRequest = null)
    {
        var client = new HttpClient(new RequestObserver(onRequest) { InnerHandler = new HttpClientHandler() }) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PCPulse", hostVersion.ToString()));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private sealed class RequestObserver(Action? onRequest) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onRequest?.Invoke();
            return base.SendAsync(request, cancellationToken);
        }
    }

    public static string GetCurrentRid()
    {
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        if (OperatingSystem.IsWindows())
            return $"win-{arch}";
        if (OperatingSystem.IsLinux())
            return $"linux-{arch}";
        return $"unknown-{arch}";
    }

    public async Task<ModuleReleaseResolution> FindLatestCompatibleModuleAsync(
        CatalogModuleEntry entry,
        CancellationToken cancellationToken = default,
        bool forceRefresh = false)
    {
        await _moduleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && _moduleCache.TryGetValue(entry.Repository, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
                return cached.Result;
            var result = await FetchCompatibleModuleAsync(entry, cancellationToken).ConfigureAwait(false);
            _moduleCache[entry.Repository] = (DateTimeOffset.UtcNow.AddMinutes(5), result);
            return result;
        }
        finally { _moduleGate.Release(); }
    }

    private async Task<ModuleReleaseResolution> FetchCompatibleModuleAsync(
        CatalogModuleEntry entry, CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{entry.Repository}/releases?per_page=10";
        using var request = GitHubCliAuth.CreateApiRequest(url, TokenTask is null ? _githubToken : await TokenTask.WaitAsync(cancellationToken).ConfigureAwait(false));
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new ModuleReleaseResolution(
                ModuleAvailabilityStatus.NoModuleReleases,
                null,
                null,
                null,
                null,
                "У репозитория ещё нет опубликованных релизов.",
                null);
        }

        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var releases = JsonSerializer.Deserialize<List<GitHubReleaseDto>>(json, JsonOptions) ?? [];

        var currentPlatform = PulseContractVersion.GetCurrentPlatform();
        var currentRid = GetCurrentRid();
        string? latestSkippedReason = null;
        ModuleAvailabilityStatus? fallbackStatus = null;

        foreach (var release in releases)
        {
            if (release.Draft || release.Prerelease || release.Assets is null || release.Assets.Count == 0)
                continue;

            var manifestAsset = release.Assets.FirstOrDefault(a =>
                a.Name is not null &&
                a.Name.StartsWith($"{entry.Id}-module-", StringComparison.OrdinalIgnoreCase) &&
                a.Name.EndsWith(".manifest.json", StringComparison.OrdinalIgnoreCase));

            if (manifestAsset?.BrowserDownloadUrl is null)
                continue;

            var manifestJson = await _http.GetStringAsync(manifestAsset.BrowserDownloadUrl, cancellationToken).ConfigureAwait(false);
            ModuleManifest manifest;
            try { manifest = ModuleManifest.Parse(manifestJson); }
            catch (FormatException ex)
            {
                latestSkippedReason ??= $"Некорректный манифест: {ex.Message}";
                continue;
            }
            if (!manifest.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(manifestAsset.Name, $"{entry.Id}-module-{manifest.Version}.manifest.json", StringComparison.OrdinalIgnoreCase))
                continue;

            if ((manifest.SupportedPlatforms & currentPlatform) == 0)
            {
                latestSkippedReason ??= $"Версия {manifest.Version} не поддерживает текущую ОС ({currentPlatform}).";
                fallbackStatus ??= ModuleAvailabilityStatus.IncompatiblePlatform;
                continue;
            }

            if (!PulseContractVersion.IsCompatible(manifest.ContractVersion, out var contractReason))
            {
                latestSkippedReason ??= $"Версия {manifest.Version}: {contractReason}";
                fallbackStatus ??= ModuleAvailabilityStatus.IncompatibleContract;
                continue;
            }

            var exactZipName = $"{entry.Id}-module-{manifest.Version}-{currentRid}.zip";
            var anyZipName = $"{entry.Id}-module-{manifest.Version}-any.zip";
            var zipAsset = release.Assets.FirstOrDefault(a =>
                               string.Equals(a.Name, exactZipName, StringComparison.OrdinalIgnoreCase))
                           ?? release.Assets.FirstOrDefault(a =>
                               string.Equals(a.Name, anyZipName, StringComparison.OrdinalIgnoreCase));

            if (zipAsset?.Name is null || zipAsset.BrowserDownloadUrl is null)
            {
                latestSkippedReason ??= $"В релизе {manifest.Version} нет пакета для {currentRid}.";
                fallbackStatus ??= ModuleAvailabilityStatus.IncompatiblePlatform;
                continue;
            }

            var shaAsset = release.Assets.FirstOrDefault(a =>
                string.Equals(a.Name, zipAsset.Name + ".sha256", StringComparison.OrdinalIgnoreCase));

            if (shaAsset?.BrowserDownloadUrl is null)
            {
                latestSkippedReason ??= $"В релизе {manifest.Version} отсутствует файл {zipAsset.Name}.sha256.";
                continue;
            }

            return new ModuleReleaseResolution(
                ModuleAvailabilityStatus.CompatibleAvailable,
                manifest,
                zipAsset.Name,
                zipAsset.BrowserDownloadUrl,
                shaAsset.BrowserDownloadUrl,
                null,
                latestSkippedReason);
        }

        return new ModuleReleaseResolution(
            fallbackStatus ?? ModuleAvailabilityStatus.NoModuleReleases,
            null,
            null,
            null,
            null,
            latestSkippedReason ?? "Совместимые модульные пакеты PCPulse в релизах этого репозитория пока не найдены.",
            latestSkippedReason);
    }

    public async Task<string> DownloadAndVerifyModuleZipAsync(
        ModuleReleaseResolution resolution,
        string destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(resolution.ZipUrl) ||
            string.IsNullOrWhiteSpace(resolution.Sha256Url) ||
            string.IsNullOrWhiteSpace(resolution.ZipFileName))
        {
            throw new InvalidOperationException("В описании релиза модуля отсутствуют ссылки на архив или SHA-256.");
        }

        Directory.CreateDirectory(destinationDirectory);
        var safeFileName = Path.GetFileName(resolution.ZipFileName);
        var targetZipPath = Path.Combine(destinationDirectory, safeFileName);

        var shaContent = await _http.GetStringAsync(resolution.Sha256Url, cancellationToken).ConfigureAwait(false);
        await DownloadFileAsync(_http, resolution.ZipUrl, targetZipPath, cancellationToken).ConfigureAwait(false);

        if (!await Sha256Verifier.VerifyFileAsync(targetZipPath, shaContent, cancellationToken).ConfigureAwait(false))
        {
            try { File.Delete(targetZipPath); } catch { }
            throw new InvalidDataException($"Контрольная сумма SHA-256 архива «{safeFileName}» не совпала.");
        }

        if (resolution.Manifest is { } expected)
        {
            try
            {
                using var archive = ZipFile.OpenRead(targetZipPath);
                var entry = archive.GetEntry("module.json") ?? throw new InvalidDataException("В архиве отсутствует module.json.");
                if (entry.Length > 65536) throw new InvalidDataException("Манифест модуля слишком велик.");
                using var reader = new StreamReader(entry.Open());
                var actual = ModuleManifest.Parse(await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false));
                if (actual.Id != expected.Id || actual.Version != expected.Version || actual.ContractVersion != expected.ContractVersion)
                    throw new InvalidDataException("Манифест архива не совпадает с опубликованным релизом.");
            }
            catch
            {
                File.Delete(targetZipPath);
                throw;
            }
        }

        return targetZipPath;
    }

    /// <summary>
    /// Auto-update-specific bounded download into an exclusively created caller-owned
    /// staging file. Returns the published hash, never modifies an installed module.
    /// </summary>
    internal async Task<string> DownloadAndVerifyAutoModuleZipAsync(ModuleReleaseResolution resolution,
        string destinationPath, long maxBytes, CancellationToken cancellationToken)
    {
        if (resolution.Manifest is not { } expected || string.IsNullOrEmpty(resolution.ZipUrl) ||
            string.IsNullOrEmpty(resolution.Sha256Url) || maxBytes <= 0)
            throw new InvalidDataException("Нет полного описания пакета автообновления.");
        bool ownsFile = false;
        try
        {
            // Ограничиваем и файл контрольной суммы, и фактическую длину ZIP.
            using var shaResponse = await _http.GetAsync(resolution.Sha256Url,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            shaResponse.EnsureSuccessStatusCode();
            await using var shaSource = await shaResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            byte[] shaBytes = new byte[4097];
            int shaLength = 0;
            while (shaLength < shaBytes.Length)
            {
                int read = await shaSource.ReadAsync(shaBytes.AsMemory(shaLength), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                shaLength += read;
            }
            if (shaLength == shaBytes.Length)
                throw new InvalidDataException("Файл SHA-256 превышает допустимый размер.");
            string? expectedHash = Sha256Verifier.TryParseExpectedHash(System.Text.Encoding.UTF8.GetString(shaBytes, 0, shaLength).TrimStart('\uFEFF'));
            if (expectedHash is null)
                throw new InvalidDataException("Некорректная контрольная сумма пакета.");

            using (var response = await _http.GetAsync(resolution.ZipUrl,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is long size && size > maxBytes)
                    throw new InvalidDataException("Пакет автообновления превышает ограничение размера.");
                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var target = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 81920, useAsync: true);
                ownsFile = true;
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
                {
                    if (read > maxBytes - total)
                        throw new InvalidDataException("Пакет автообновления превышает ограничение размера.");
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    total += read;
                }
                await target.FlushAsync(cancellationToken).ConfigureAwait(false);
                target.Flush(flushToDisk: true);
            }
            if (!await Sha256Verifier.VerifyFileAsync(destinationPath, expectedHash, cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("Контрольная сумма пакета автообновления не совпала.");

            using var archive = ZipFile.OpenRead(destinationPath);
            var entry = archive.GetEntry("module.json") ?? throw new InvalidDataException("В архиве отсутствует module.json.");
            var actual = await ReadBoundedAutoManifestAsync(entry, cancellationToken).ConfigureAwait(false);
            if (actual.Id != expected.Id || actual.Version != expected.Version || actual.ContractVersion != expected.ContractVersion)
                throw new InvalidDataException("Манифест архива не совпадает с опубликованным релизом.");
            return expectedHash;
        }
        catch
        {
            if (ownsFile)
                try { File.Delete(destinationPath); } catch { }
            throw;
        }
    }

    internal static async Task<ModuleManifest> ReadBoundedAutoManifestAsync(ZipArchiveEntry entry, CancellationToken token)
    {
        if (entry.Length > 65536) throw new InvalidDataException("Манифест модуля слишком велик.");
        await using var stream = await entry.OpenAsync(token).ConfigureAwait(false);
        byte[] buffer = new byte[65537];
        int length = 0;
        while (length < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(length), token).ConfigureAwait(false);
            if (read == 0) break;
            length += read;
        }
        if (length == buffer.Length) throw new InvalidDataException("Манифест модуля слишком велик.");
        return ModuleManifest.Parse(System.Text.Encoding.UTF8.GetString(buffer, 0, length).TrimStart('\uFEFF'));
    }

    internal static async Task DownloadFileAsync(
        HttpClient http,
        string url,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var target = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
    }

    internal sealed class GitHubReleaseDto
    {
        [JsonPropertyName("tag_name")] public string? TagName { get; set; }
        [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
        [JsonPropertyName("body")] public string? Body { get; set; }
        [JsonPropertyName("draft")] public bool Draft { get; set; }
        [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
        [JsonPropertyName("assets")] public List<GitHubAssetDto>? Assets { get; set; }
    }

    internal sealed class GitHubAssetDto
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("browser_download_url")] public string? BrowserDownloadUrl { get; set; }
    }
}
