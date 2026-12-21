namespace PCPulse.Core.Updates;

public static class AppInstallation
{
    public const string Marker = "pcpulse-install.ini";

    public static bool IsInstalled(string directory)
    {
        var marker = Path.Combine(directory, Marker);
        if (File.Exists(marker))
            return File.ReadAllLines(marker).Any(line => line.Trim().Equals("mode=installed", StringComparison.OrdinalIgnoreCase));

        // Older Inno Setup releases have no marker. Match their registered uninstaller
        // directory exactly, including installations outside the default location.
        if (!OperatingSystem.IsWindows())
            return false;
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{7E4B6C9A-21F4-4B53-8B9A-3A4F1C9E2D10}_is1");
        var uninstall = key?.GetValue("UninstallString") as string;
        if (string.IsNullOrWhiteSpace(uninstall))
            return false;
        var executable = uninstall.Trim().Trim('"');
        return Path.IsPathFullyQualified(executable) &&
            string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)),
                Path.GetDirectoryName(Path.GetFullPath(executable)), StringComparison.OrdinalIgnoreCase);
    }

    public static string? SelectWindowsAsset(bool installed) =>
        installed ? "PCPulse-Setup-x64.exe" : "PCPulse-win-x64.exe";
}
