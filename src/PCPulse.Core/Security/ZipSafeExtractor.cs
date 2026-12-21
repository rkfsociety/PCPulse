using System.IO.Compression;

namespace PCPulse.Core.Security;

/// <summary>
/// Безопасная распаковка ZIP-архивов модулей с защитой от ZipSlip и символических ссылок.
/// </summary>
public static class ZipSafeExtractor
{
    public const int MaxEntries = 4096;
    public const long MaxFileBytes = 512L * 1024 * 1024;
    public const long MaxTotalBytes = 1024L * 1024 * 1024;

    public static async Task ExtractToDirectoryAsync(
        string zipPath,
        string destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        var fullDestination = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(fullDestination);

        await using var archive = await ZipFile.OpenReadAsync(zipPath, cancellationToken).ConfigureAwait(false);
        if (archive.Entries.Count > MaxEntries)
            throw new InvalidDataException("Превышено допустимое число записей ZIP.");
        long totalBytes = 0;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (entry.Length > MaxFileBytes || entry.Length > MaxTotalBytes - totalBytes)
                throw new InvalidDataException("Превышен допустимый размер распакованного ZIP.");
            var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixType == 0xA000)
                throw new InvalidDataException("Символические ссылки в ZIP запрещены.");
            if (string.IsNullOrEmpty(entry.FullName))
                continue;

            var isDirectory = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            var cleanRelative = entry.FullName.TrimEnd('/', '\\');
            if (string.IsNullOrEmpty(cleanRelative))
                continue;

            var targetPath = PathGuard.ResolveSafeChildPath(fullDestination, cleanRelative);
            if (isDirectory)
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            var parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            await using var sourceStream = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var targetStream = new FileStream(
                targetPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true);
            var buffer = new byte[81920];
            long fileBytes = 0;
            int read;
            while ((read = await sourceStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
            {
                if (read > MaxFileBytes - fileBytes || read > MaxTotalBytes - totalBytes)
                    throw new InvalidDataException("Превышен допустимый размер распакованного ZIP.");
                fileBytes += read;
                totalBytes += read;
                await targetStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
