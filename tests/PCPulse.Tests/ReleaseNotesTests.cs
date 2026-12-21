using PCPulse.App.Services;
using Xunit;

namespace PCPulse.Tests;

public sealed class ReleaseNotesTests
{
    [Fact]
    public void MarkdownProducesReadableTextAndSafeLinks()
    {
        const string notes = "## Changes\n- **Fix** [Details](https://github.com/example/release)\n- [Bad](javascript:alert)";
        Assert.Contains("• Fix Details", ReleaseNotes.ToPlainText(notes));
        var link = Assert.Single(ReleaseNotes.Links(notes));
        Assert.Equal("Details", link.Label);
        Assert.Equal("https://github.com/example/release", link.Url.AbsoluteUri);
    }

    [Fact]
    public void EmptyNotesAreSafe()
    {
        Assert.Equal("", ReleaseNotes.ToPlainText(null));
        Assert.Empty(ReleaseNotes.Links(null));
    }
}
