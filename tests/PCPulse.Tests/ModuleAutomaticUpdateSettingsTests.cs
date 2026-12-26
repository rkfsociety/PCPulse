using System.Net;
using PCPulse.App.Services;
using PCPulse.Core.GitHub;
using PCPulse.Core.Modules;
using PCPulse.Core.Platform;
using Xunit;

namespace PCPulse.Tests;

public sealed class ModuleAutomaticUpdateSettingsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "pcpulse-auto-settings-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task LegacySettingsDefaultOffAndOptInRoundTripsIndependentlyOfHostInstall()
    {
        var paths = new PulsePaths(_directory);
        paths.EnsureCreated();
        var store = new HostSettingsStore(paths);
        Assert.False((await store.LoadAsync()).AutoUpdateModules);
        await File.WriteAllTextAsync(paths.HostSettingsFile, """
            {"showTrayIcon":true,"minimizeToTrayOnClose":true,"autoCheckUpdates":true,"autoDownloadUpdates":false,"autoInstallUpdates":true}
            """);
        var old = await store.LoadAsync();
        Assert.True(old.AutoInstallUpdates);
        Assert.False(old.AutoUpdateModules);
        await store.SaveAsync(old with { AutoInstallUpdates = false, AutoUpdateModules = true });
        var enabled = await store.LoadAsync();
        Assert.True(enabled.AutoUpdateModules);
        Assert.False(enabled.AutoInstallUpdates);
        await store.SaveAsync(enabled with { AutoUpdateModules = false });
        Assert.False((await store.LoadAsync()).AutoUpdateModules);
    }

    [Fact]
    public async Task OversizedAutomaticPackageDoesNotCreateOrReplaceStagingFile()
    {
        Directory.CreateDirectory(_directory);
        var target = Path.Combine(_directory, "incoming.zip");
        var manifest = ModuleManifest.Parse("""
            {"id":"diskpulse","name":"Synthetic","version":"1.0.0","contractVersion":"1.0",
             "platforms":["windows","linux"],"entryAssembly":"test.dll","entryType":"Test.Module"}
            """);
        var resolution = new ModuleReleaseResolution(ModuleAvailabilityStatus.CompatibleAvailable,
            manifest, "diskpulse-module-1.0.0-any.zip", "https://github.com/rkfsociety/DiskPulse/releases/download/v1.0.0/diskpulse-module-1.0.0-any.zip",
            "https://github.com/rkfsociety/DiskPulse/releases/download/v1.0.0/diskpulse-module-1.0.0-any.zip.sha256", null, null);
        using var http = new HttpClient(new OversizedHandler());
        var client = new GitHubReleaseClient(http);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.DownloadAndVerifyAutoModuleZipAsync(resolution, target, 10, CancellationToken.None));
        Assert.False(File.Exists(target));
    }

    private sealed class OversizedHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpContent data = request.RequestUri!.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal)
                ? new StringContent(new string('a', 64))
                : new ByteArrayContent(new byte[100]);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = data });
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
