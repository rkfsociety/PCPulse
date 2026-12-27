using System.Text.Json;
using PulseInstallation;
using Xunit;

namespace PCPulse.Tests;

public sealed class InstalledUpdateAcknowledgementTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pcpulse-ack-" + Guid.NewGuid().ToString("N"));
    private readonly string _nonce = Guid.NewGuid().ToString("N");
    private const string AppId = "7E4B6C9A-21F4-4B53-8B9A-3A4F1C9E2D10";
    private string Stage => Path.Combine(_root, ".stage-" + _nonce);

    public InstalledUpdateAcknowledgementTests() => Directory.CreateDirectory(Stage);

    private void WriteRequest(string phase = "validating", string product = "PCPulse", string appId = AppId,
        string version = "0.2.23", string? nonce = null, string setup = "PCPulse-Setup-x64.exe")
    {
        File.WriteAllBytes(Path.Combine(Stage, "transaction.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = 1, product, appId, setupName = setup, version, previousVersion = "0.2.22",
            nonce = nonce ?? _nonce, phase
        }));
    }

    [Fact]
    public void WritesOneUseAcknowledgementForExactValidatingTransaction()
    {
        WriteRequest();
        Assert.True(InstalledUpdate.WriteInstalledStartupAcknowledgement(_root, _nonce, "0.2.23", 123));
        string path = Path.Combine(Stage, "healthy.json");
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        Assert.Equal("PCPulse", json.RootElement.GetProperty("product").GetString());
        Assert.Equal(AppId, json.RootElement.GetProperty("appId").GetString());
        Assert.Equal(_nonce, json.RootElement.GetProperty("nonce").GetString());
        Assert.Equal("0.2.23", json.RootElement.GetProperty("version").GetString());
        Assert.Equal(123, json.RootElement.GetProperty("pid").GetInt32());
        Assert.False(InstalledUpdate.WriteInstalledStartupAcknowledgement(_root, _nonce, "0.2.23", 456));
        using var unchanged = JsonDocument.Parse(File.ReadAllBytes(path));
        Assert.Equal(123, unchanged.RootElement.GetProperty("pid").GetInt32());
    }

    [Theory]
    [InlineData("prepared", "PCPulse", AppId, "0.2.23", "PCPulse-Setup-x64.exe")]
    [InlineData("installing", "PCPulse", AppId, "0.2.23", "PCPulse-Setup-x64.exe")]
    [InlineData("validating", "DiskPulse", AppId, "0.2.23", "PCPulse-Setup-x64.exe")]
    [InlineData("validating", "PCPulse", "wrong", "0.2.23", "PCPulse-Setup-x64.exe")]
    [InlineData("validating", "PCPulse", AppId, "0.2.24", "PCPulse-Setup-x64.exe")]
    [InlineData("validating", "PCPulse", AppId, "0.2.23", "../setup.exe")]
    public void WrongTransactionNeverCreatesAcknowledgement(string phase, string product, string appId, string version, string setup)
    {
        WriteRequest(phase, product, appId, version, setup: setup);
        Assert.False(InstalledUpdate.WriteInstalledStartupAcknowledgement(_root, _nonce, "0.2.23", 123));
        Assert.False(File.Exists(Path.Combine(Stage, "healthy.json")));
    }

    [Fact]
    public void RejectsWrongNonceInvalidVersionAndInvalidProcessId()
    {
        WriteRequest(nonce: Guid.NewGuid().ToString("N"));
        Assert.False(InstalledUpdate.WriteInstalledStartupAcknowledgement(_root, _nonce, "0.2.23", 123));
        Assert.False(InstalledUpdate.WriteInstalledStartupAcknowledgement(_root, "../other", "0.2.23", 123));
        Assert.False(InstalledUpdate.WriteInstalledStartupAcknowledgement(_root, _nonce, "00.2.23", 123));
        Assert.False(InstalledUpdate.WriteInstalledStartupAcknowledgement(_root, _nonce, "0.2.23", 0));
        Assert.False(File.Exists(Path.Combine(Stage, "healthy.json")));
    }

    [Fact]
    public void OversizedOrCorruptTransactionCannotBeAcknowledged()
    {
        string request = Path.Combine(Stage, "transaction.json");
        File.WriteAllBytes(request, new byte[8193]);
        Assert.Throws<InvalidDataException>(() => InstalledUpdate.WriteInstalledStartupAcknowledgement(_root, _nonce, "0.2.23", 123));
        File.WriteAllText(request, "{?");
        Assert.ThrowsAny<JsonException>(() => InstalledUpdate.WriteInstalledStartupAcknowledgement(_root, _nonce, "0.2.23", 123));
        Assert.False(File.Exists(Path.Combine(Stage, "healthy.json")));
    }

    public void Dispose()
    {
        // Только уникальный синтетический fixture теста, без данных установки.
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
