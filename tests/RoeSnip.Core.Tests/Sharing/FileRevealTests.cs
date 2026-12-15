using RoeSnip.Core.Sharing;
using Xunit;

namespace RoeSnip.Core.Tests.Sharing;

public class FileRevealTests
{
    [Fact]
    public void ShowItems_asks_the_file_manager_for_the_file_uri()
    {
        if (OperatingSystem.IsWindows()) return; // Linux paths
        var argv = FileReveal.ShowItemsCommand("/home/u/Pictures/roesnip 1.png");
        Assert.Equal("gdbus", argv[0]);
        Assert.Contains("org.freedesktop.FileManager1.ShowItems", argv);
        Assert.Equal("['file:///home/u/Pictures/roesnip%201.png']", argv[^2]);
        Assert.Equal("", argv[^1]);
    }

    [Fact]
    public void A_quote_in_the_name_cannot_end_the_GVariant_string()
    {
        if (OperatingSystem.IsWindows()) return;
        string arg = FileReveal.ShowItemsCommand("/tmp/it's.gif")[^2];
        Assert.Equal("['file:///tmp/it%27s.gif']", arg);
    }
}
