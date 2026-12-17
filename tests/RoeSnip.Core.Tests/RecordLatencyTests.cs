using System.Collections.Generic;
using RoeSnip.Core.Recording;
using Xunit;

namespace RoeSnip.Core.Tests;

public class RecordLatencyTests
{
    [Fact]
    public void Format_ListsStagesInOrder()
    {
        string line = RecordLatency.Format(412, new List<(string, long)>
        {
            ("render", 12), ("overlay close", 30), ("gst", 0), ("chrome", 150), ("outline", 20),
        });
        Assert.Equal(
            "record chosen -> setup visible 412 ms (stages: render 12, overlay close 30, gst 0, chrome 150, outline 20)",
            line);
    }

    [Fact]
    public void Format_NoStages()
    {
        Assert.Equal("record chosen -> setup visible 5 ms (stages: )", RecordLatency.Format(5, new List<(string, long)>()));
    }

    [Fact]
    public void MarkWithoutBegin_IsIgnored()
    {
        RecordLatency.Cancel();
        RecordLatency.Mark("chrome");
        RecordLatency.Complete(); // must not throw or log a line
    }
}
