using LightShow.Core;

namespace LightShow.Core.Tests;

public sealed class FileVersionTests
{
    [Theory]
    [InlineData("{\"Version\":2}", true)]
    [InlineData("{\"version\":1e400}", true)] // a number this program cannot read at all is newer, not damaged
    [InlineData("{\"Version\":1}", false)]
    [InlineData("{\"Version\":\"x\"}", false)]
    [InlineData("[1]", false)]
    [InlineData("not json", false)]
    public void A_version_above_the_current_one_or_beyond_reading_counts_as_newer(string json, bool newer)
    {
        try
        {
            FileVersion.ThrowIfNewer(json, 1, "f.json", "settings");
            Assert.False(newer);
        }
        catch (InvalidDataException e)
        {
            Assert.True(newer);
            Assert.True(FileVersion.IsNewer(e));
        }
    }
}
