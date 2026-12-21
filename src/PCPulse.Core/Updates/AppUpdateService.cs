using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using PCPulse.Core.GitHub;
using PCPulse.Core.Security;

namespace PCPulse.Core.Updates;

public sealed record AppUpdateAsset(
    string FileName,
    string DownloadUrl,
    string ChecksumsUrl);

public readonly record struct UpdateTransfer(long Bytes, long? TotalBytes);

public sealed record AppUpdateCheckResult(
    bool IsUpdateAvailable,
    Version CurrentVersion,
    Version? LatestVersion,
    string? ReleaseUrl,
    AppUpdateAsset? Asset,
    string Message,
    string? ReleaseNotes = null);

/// <summary>
/// Проверка и безопасная загрузка обновлений самой оболочки PCPulse из GitHub Releases.
/// </summary>
public sealed class AppUpdateService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly string? _githubToken;
    public Task<string?>? TokenTask { get; init; }

    public AppUpdateService(HttpClient httpClient, string? githubToken = null)
    {
        _http = httpClient;
        _githubToken = githubToken;
    }

    public async Task<AppUpdateCheckResult> CheckForUpdateAsync(
        Version currentVersion,
        bool preferInstallerOnWindows = true,
        string repository = "rkfsociety/PCPulse",
        CancellationToken cancellationToken = default)
    {
        var url = $"https://api.github.com/repos/{repository}/releases/latest";
        using var request = GitHubCliAuth.CreateApiRequest(url, TokenTask is null ? _githubToken : await TokenTask.WaitAsync(cancellationToken).ConfigureAwait(false));
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new AppUpdateCheckResult(
                false,
                currentVersion,
                null,
                null,
                null,
                "Опубликованные релизы PCPulse пока не найдены.");
        }

        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var release = JsonSerializer.Deserialize<GitHubReleaseClient.GitHubReleaseDto>(json, JsonOptions);
        if (release is null || string.IsNullOrWhiteSpace(release.TagName))
        {
            return new AppUpdateCheckResult(false, currentVersion, null, null, null, "Не удалось прочитать тег последнего релиза.");
        }

        var rawTag = release.TagName.Trim();
        if (rawTag.StartsWith('v') || rawTag.StartsWith('V'))
            rawTag = rawTag[1..];

        if (!Version.TryParse(rawTag, out var latestVersion))
        {
            return new AppUpdateCheckResult(false, currentVersion, null, release.HtmlUrl, null, $"Некорректная версия релиза: {release.TagName}");
        }

        if (latestVersion <= currentVersion)
        {
            return new AppUpdateCheckResult(
                false,
                currentVersion,
                latestVersion,
                release.HtmlUrl,
                null,
                $"Установлена актуальная версия PCPulse ({currentVersion}).");
        }

        var asset = SelectPlatformAsset(release.Assets, preferInstallerOnWindows);
        if (asset is null)
        {
            return new AppUpdateCheckResult(
                true,
                currentVersion,
                latestVersion,
                release.HtmlUrl,
                null,
                $"Доступна версия {latestVersion}, но пакет обновления для текущей платформы не найден в релизе.");
        }

        return new AppUpdateCheckResult(
            true,
            currentVersion,
            latestVersion,
            release.HtmlUrl,
            asset,
            $"Доступна новая версия PCPulse {latestVersion} (установлена {currentVersion}).",
            release.Body);
    }

    public async Task<string> DownloadAndVerifyAssetAsync(
        AppUpdateAsset asset,
        string destinationDirectory,
        CancellationToken cancellationToken = default,
        IProgress<double>? progress = null,
        IProgress<UpdateTransfer>? transfer = null)
    {
        Directory.CreateDirectory(destinationDirectory);
        var safeName = Path.GetFileName(asset.FileName);
        if (string.IsNullOrWhiteSpace(safeName) || safeName != asset.FileName ||
            asset.FileName.Contains('\\') || asset.FileName.Contains('/'))
            throw new InvalidDataException("Недопустимое имя пакета обновления.");
        if (!Uri.TryCreate(asset.DownloadUrl, UriKind.Absolute, out var downloadUri) || downloadUri.Scheme != Uri.UriSchemeHttps ||
            !Uri.TryCreate(asset.ChecksumsUrl, UriKind.Absolute, out var checksumUri) || checksumUri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("Для обновления требуется HTTPS.");
        var targetPath = Path.Combine(destinationDirectory, safeName);
        var partialPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".part";

        var checksumsText = await _http.GetStringAsync(asset.ChecksumsUrl, cancellationToken).ConfigureAwait(false);
        var expectedLine = ExtractChecksumLineForFile(checksumsText, safeName,
            asset.ChecksumsUrl.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"В файле контрольных сумм не найдена запись для «{safeName}».");
        if (File.Exists(targetPath) && await Sha256Verifier.VerifyFileAsync(targetPath, expectedLine, cancellationToken).ConfigureAwait(false))
        {
            transfer?.Report(new UpdateTransfer(new FileInfo(targetPath).Length, new FileInfo(targetPath).Length));
            progress?.Report(1);
            return targetPath;
        }

        try
        {
            using var response = await _http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            const long limit = 2L * 1024 * 1024 * 1024;
            var length = response.Content.Headers.ContentLength;
            if (length > limit) throw new InvalidDataException("Пакет обновления слишком велик.");
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (var output = new FileStream(partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long total = 0;
                long lastReport = 0;
                int count;
                while ((count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
                {
                    total += count;
                    if (total > limit) throw new InvalidDataException("Пакет обновления слишком велик.");
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    long now = Environment.TickCount64;
                    if (now - lastReport >= 200)
                    {
                        transfer?.Report(new UpdateTransfer(total, length));
                        lastReport = now;
                    }
                    if (length > 0) progress?.Report(Math.Min(1, (double)total / length.Value));
                }
            }
            if (!await Sha256Verifier.VerifyFileAsync(partialPath, expectedLine, cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException($"Контрольная сумма SHA-256 файла «{safeName}» не совпала.");
            transfer?.Report(new UpdateTransfer(new FileInfo(partialPath).Length, new FileInfo(partialPath).Length));
            File.Move(partialPath, targetPath, overwrite: true);
            transfer?.Report(new UpdateTransfer(new FileInfo(targetPath).Length, new FileInfo(targetPath).Length));
            progress?.Report(1);
            return targetPath;
        }
        finally { if (File.Exists(partialPath)) File.Delete(partialPath); }
    }

    private static AppUpdateAsset? SelectPlatformAsset(
        List<GitHubReleaseClient.GitHubAssetDto>? assets,
        bool preferInstallerOnWindows)
    {
        if (assets is null || assets.Count == 0)
            return null;

        string[] preferredNames;
        if (OperatingSystem.IsWindows())
        {
            preferredNames = [AppInstallation.SelectWindowsAsset(preferInstallerOnWindows)!];
        }
        else if (OperatingSystem.IsLinux())
        {
            var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
            preferredNames = [$"PCPulse-linux-{arch}.tar.gz"];
        }
        else
        {
            return null;
        }

        GitHubReleaseClient.GitHubAssetDto? chosen = null;
        foreach (var candidate in preferredNames)
        {
            chosen = assets.FirstOrDefault(a => string.Equals(a.Name, candidate, StringComparison.OrdinalIgnoreCase));
            if (chosen is not null)
                break;
        }

        if (chosen?.Name is null || chosen.BrowserDownloadUrl is null)
            return null;

        var checksumAsset = assets.FirstOrDefault(a => string.Equals(a.Name, chosen.Name + ".sha256", StringComparison.OrdinalIgnoreCase))
            ?? assets.FirstOrDefault(a => string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));

        if (checksumAsset?.BrowserDownloadUrl is null)
            return null;

        return new AppUpdateAsset(chosen.Name, chosen.BrowserDownloadUrl, checksumAsset.BrowserDownloadUrl);
    }

    private static string? ExtractChecksumLineForFile(string checksumsText, string fileName, bool singleFile)
    {
        var lines = checksumsText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (singleFile && lines.Length == 1 && !lines[0].Contains(' ') && !lines[0].Contains('\t'))
            return lines[0];

        foreach (var line in lines)
        {
            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 &&
                string.Equals(Path.GetFileName(parts[^1].TrimStart('*')), fileName, StringComparison.OrdinalIgnoreCase))
            {
                return parts[0];
            }
        }

        return null;
    }
}
