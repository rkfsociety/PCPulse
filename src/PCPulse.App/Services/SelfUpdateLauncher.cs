using System.Diagnostics;
using System.Reflection;
using System.Text;
using PCPulse.Core.Platform;
using PCPulse.Core.Updates;

namespace PCPulse.App.Services;

internal sealed class SelfUpdateLauncher(PulsePaths paths)
{
    public bool RecoverIfNeeded(string[] args)
    {
        var exe = Environment.ProcessPath;
        if (exe is null || !File.Exists(exe + ".pending"))
            return false;
        var index = Array.IndexOf(args, "--update-ack");
        if (index >= 0 && index + 1 < args.Length &&
            File.ReadAllText(exe + ".pending") == args[index + 1])
            return false;
        Launch(exe, null, recover: true);
        return true;
    }

    public void ConfirmStartup(string[] args)
    {
        var index = Array.IndexOf(args, "--update-ack");
        var exe = Environment.ProcessPath;
        if (exe is null || index < 0 || index + 1 >= args.Length)
            return;
        var token = args[index + 1];
        if (!Guid.TryParse(token, out _) || !File.Exists(exe + ".pending") ||
            File.ReadAllText(exe + ".pending") != token)
            return;
        File.WriteAllText(exe + ".healthy", token);
    }

    public void Launch(string exe, string? package, bool recover = false)
    {
        var work = Path.Combine(paths.TempDirectory, "self-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        bool windows = OperatingSystem.IsWindows();
        if (!windows && !OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException();
        var extension = windows ? "ps1" : "sh";
        var script = Path.Combine(work, "apply-update." + extension);
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("PCPulse.App.Scripts.apply-update." + extension)
            ?? throw new InvalidOperationException("Скрипт обновления не найден."))
        using (var reader = new StreamReader(stream))
            File.WriteAllText(script, reader.ReadToEnd(), new UTF8Encoding(windows));

        var info = new ProcessStartInfo
        {
            FileName = windows ? "powershell.exe" : "/bin/bash",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        void Add(string value) => info.ArgumentList.Add(value);
        var log = Path.Combine(paths.LogsDirectory, "app.log");
        if (windows)
        {
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-ExecutionPolicy", "Bypass", "-File", script,
                         "-TargetExePath", exe, "-LogPath", log })
                Add(arg);
            if (recover) Add("-Recover");
            else
            {
                Add("-ProcessId"); Add(Environment.ProcessId.ToString());
                Add("-PackagePath"); Add(package ?? throw new ArgumentNullException(nameof(package)));
                if (AppInstallation.IsInstalled(Path.GetDirectoryName(exe)!)) Add("-Installed");
            }
        }
        else
        {
            foreach (var arg in new[] { script, Environment.ProcessId.ToString(), package ?? "", Path.GetDirectoryName(exe)!, log,
                         recover ? "recover" : "apply" })
                Add(arg);
        }
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Не удалось запустить обновление.");
    }
}
