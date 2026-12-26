using PCPulse.App.Services;
using PCPulse.Core.Catalog;
using Xunit;

namespace PCPulse.Tests;

public sealed class ModuleIconTests
{
    [Theory]
    [InlineData("netpulse", "Network")]
    [InlineData("NETPULSE", "Network")]
    [InlineData("mempulse", "Memory")]
    [InlineData("MemPulse", "Memory")]
    [InlineData("diskpulse", "Drive")]
    [InlineData("DiskPulse", "Drive")]
    [InlineData("netpulse-pro", "Generic")]
    [InlineData("netpulse ", "Generic")]
    [InlineData("diskpulse-helper", "Generic")]
    [InlineData("third-party", "Generic")]
    [InlineData("", "Generic")]
    [InlineData(null, "Generic")]
    public void IconIdentityUsesExactModuleIdWithNeutralFallback(string? id, string expected) =>
        Assert.Equal(expected, ModuleIcons.KindFor(id).ToString());

    [Fact]
    public void EveryBuiltInModuleHasItsOwnVectorAndUnknownModulesDoNotBorrowBranding()
    {
        var kinds = ModuleCatalog.LoadBuiltIn().Select(entry => ModuleIcons.KindFor(entry.Id)).ToArray();
        Assert.Equal(3, kinds.Length);
        Assert.Equal(3, kinds.Distinct().Count());
        Assert.DoesNotContain(ModuleIconKind.Generic, kinds);
        var paths = Enum.GetValues<ModuleIconKind>().Select(ModuleIcons.GeometryPath).ToArray();
        Assert.All(paths, path => Assert.False(string.IsNullOrWhiteSpace(path)));
        Assert.Equal(paths.Length, paths.Distinct(StringComparer.Ordinal).Count());
    }
}
