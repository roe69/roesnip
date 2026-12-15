using RoeSnip.Core.Overlay;
using Xunit;

namespace RoeSnip.Core.Tests;

public class PointerSpeedSettingTests
{
    [Fact]
    public void FlatSpeed_ScalesLibinputFlatFactor()
    {
        // libinput flat moves at 1 + speed.
        Assert.Equal(-0.9, PointerSpeedMath.FlatSpeed(0.0, 0.1), 6);
        Assert.Equal(1.0 + PointerSpeedMath.FlatSpeed(0.5, 0.25), 1.5 * 0.25, 4);
        Assert.Equal(0.0, PointerSpeedMath.FlatSpeed(0.0, 1.0), 6);
    }

    [Fact]
    public void FlatSpeed_ClampsToRange()
    {
        Assert.Equal(-1.0, PointerSpeedMath.FlatSpeed(-1.0, 0.1));
        Assert.Equal(1.0, PointerSpeedMath.FlatSpeed(5.0, 1.0));
    }

    [Theory]
    [InlineData(0.0, 0.1)]
    [InlineData(0.0, 0.3548)]
    [InlineData(0.5, 0.1)]
    [InlineData(-0.3, 0.5)]
    public void TouchpadAdaptiveSpeed_ScalesSpeedFactor(double original, double factor)
    {
        double s = PointerSpeedMath.TouchpadAdaptiveSpeed(original, factor);
        double want = PointerSpeedMath.TouchpadSpeedFactor(original) * factor;
        Assert.Equal(want, PointerSpeedMath.TouchpadSpeedFactor(s), 3);
    }

    [Fact]
    public void TouchpadAdaptiveSpeed_FloorsAtMinusOne()
    {
        Assert.Equal(-1.0, PointerSpeedMath.TouchpadAdaptiveSpeed(-1.0, 0.1));
    }

    [Fact]
    public void ScaleMatrix_ScalesLinearPartKeepsTranslation()
    {
        float[] m = { 1, 0, 5, 0, 1, 7, 0, 0, 1 };
        float[] s = PointerSpeedMath.ScaleMatrix(m, 0.25);
        Assert.Equal(new float[] { 0.25f, 0, 5, 0, 0.25f, 7, 0, 0, 1 }, s);
    }

    [Fact]
    public void Format_IsCanonical()
    {
        Assert.Equal("0.0", PointerSpeedMath.Format(-0.0));
        Assert.Equal("-0.9", PointerSpeedMath.Format(-0.90000000000000002));
        Assert.Equal("-1.0", PointerSpeedMath.Format(-1));
        Assert.True(PointerSpeedMath.TryParse("-0.64500000000000002", out double v));
        Assert.Equal("-0.645", PointerSpeedMath.Format(v));
        Assert.Equal("1.0 0.0 0.0 0.0 1.0 0.0 0.0 0.0 1.0",
            PointerSpeedMath.FormatMatrix(new float[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 }));
        Assert.Equal(0.5f, PointerSpeedMath.ParseMatrix("0.5 0 0 0 0.5 0 0 0 1")![0]);
        Assert.Null(PointerSpeedMath.ParseMatrix("1 0 0"));
    }

    [Fact]
    public void RestoreFile_RoundTrips()
    {
        string path = Path.Combine(Path.GetTempPath(), $"roesnip-ptr-{Guid.NewGuid():N}.json");
        try
        {
            var file = new PointerSpeedRestoreFile();
            file.Settings["mouse.speed"] = new PointerSpeedRestoreFile.Entry { Original = "0.0", Written = { "-0.9", "-0.6452" } };
            file.Save(path);
            var loaded = PointerSpeedRestoreFile.Load(path)!;
            Assert.Equal("0.0", loaded.Settings["mouse.speed"].Original);
            Assert.Equal(new[] { "-0.9", "-0.6452" }, loaded.Settings["mouse.speed"].Written);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RestoreFile_MissingOrCorrupt_IsNull()
    {
        string path = Path.Combine(Path.GetTempPath(), $"roesnip-ptr-{Guid.NewGuid():N}.json");
        Assert.Null(PointerSpeedRestoreFile.Load(path));
        File.WriteAllText(path, "{not json");
        try
        {
            Assert.Null(PointerSpeedRestoreFile.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ShouldRestore_OnlyOurOwnValues()
    {
        var e = new PointerSpeedRestoreFile.Entry { Original = "0.0", Written = { "-0.9" } };
        Assert.True(PointerSpeedRestoreFile.ShouldRestore(e, "-0.9"));
        Assert.True(PointerSpeedRestoreFile.ShouldRestore(e, null));
        Assert.False(PointerSpeedRestoreFile.ShouldRestore(e, "0.0"));
        Assert.False(PointerSpeedRestoreFile.ShouldRestore(e, "0.3")); // the user changed it since
    }

    private sealed class FakeKnob : IPointerSpeedKnob
    {
        public readonly Dictionary<string, string> Values = new() { ["speed"] = "0.0" };
        public string Name => "fake";
        public IReadOnlyDictionary<string, string>? ReadAll() => new Dictionary<string, string>(Values);
        public string? Read(string key) => Values.GetValueOrDefault(key);
        public bool Write(string key, string value) { Values[key] = value; return true; }
        public IReadOnlyDictionary<string, string> Targets(IReadOnlyDictionary<string, string> originals, double factor)
        {
            PointerSpeedMath.TryParse(originals["speed"], out double s);
            return new Dictionary<string, string> { ["speed"] = PointerSpeedMath.Format(PointerSpeedMath.FlatSpeed(s, factor)) };
        }
    }

    [Fact]
    public void Applier_AppliesAndRestores()
    {
        string path = Path.Combine(Path.GetTempPath(), $"roesnip-ptr-{Guid.NewGuid():N}.json");
        var knob = new FakeKnob();
        var applier = new PointerSpeedApplier(knob, path, _ => { });

        applier.Apply(0.5);
        Assert.Equal("-0.5", knob.Values["speed"]);
        Assert.Equal(0.5, applier.AppliedFactor);
        Assert.True(File.Exists(path));

        applier.Apply(0.1); // relative to the original, not the slowed value
        Assert.Equal("-0.9", knob.Values["speed"]);

        applier.Apply(1.0);
        Assert.Equal("0.0", knob.Values["speed"]);
        Assert.Equal(1.0, applier.AppliedFactor);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Applier_AfterKill_RepairsFromFileAndUsesItsOriginals()
    {
        string path = Path.Combine(Path.GetTempPath(), $"roesnip-ptr-{Guid.NewGuid():N}.json");
        var knob = new FakeKnob();
        new PointerSpeedApplier(knob, path, _ => { }).Apply(0.2); // "killed" before restoring
        Assert.Equal("-0.8", knob.Values["speed"]);

        // A new process zooming before the repair still scales from the real original.
        var next = new PointerSpeedApplier(knob, path, _ => { });
        next.Apply(0.5);
        Assert.Equal("-0.5", knob.Values["speed"]);
        next.Restore();
        Assert.Equal("0.0", knob.Values["speed"]);

        new PointerSpeedApplier(knob, path, _ => { }).Apply(0.2);
        new PointerSpeedApplier(knob, path, _ => { }).Restore(); // start-up repair
        Assert.Equal("0.0", knob.Values["speed"]);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Applier_KeepsAUserChangeMadeDuringTheSession()
    {
        string path = Path.Combine(Path.GetTempPath(), $"roesnip-ptr-{Guid.NewGuid():N}.json");
        var knob = new FakeKnob();
        var applier = new PointerSpeedApplier(knob, path, _ => { });
        applier.Apply(0.5);
        knob.Values["speed"] = "0.3"; // user moved the slider in Settings
        applier.Restore();
        Assert.Equal("0.3", knob.Values["speed"]);
    }

    [Fact]
    public void Applier_AfterShutdown_NeverWrites()
    {
        string path = Path.Combine(Path.GetTempPath(), $"roesnip-ptr-{Guid.NewGuid():N}.json");
        var knob = new FakeKnob();
        var applier = new PointerSpeedApplier(knob, path, _ => { });
        applier.Apply(0.5);
        applier.Shutdown();
        applier.Apply(0.2);
        Assert.Equal("0.0", knob.Values["speed"]);
        Assert.False(File.Exists(path));
    }
}
