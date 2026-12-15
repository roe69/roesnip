using System.Globalization;
using System.Text.Json;

namespace RoeSnip.Core.Overlay;

/// <summary>Maps a <see cref="PointerScaling"/> factor onto libinput's pointer speed setting
/// (-1..1), as GNOME and KDE expose it. From libinput's filters: flat (mouse and touchpad) moves at
/// max(0.005, 1 + speed); the mouse adaptive profile keeps a 1:1 plateau whatever the speed, so it
/// cannot slow precise moves (callers switch it to flat while scaling); the touchpad adaptive
/// profile multiplies by pow(speed + 1, 2.38) * 0.95 + 0.05.</summary>
public static class PointerSpeedMath
{
    /// <summary>Flat profile: the speed that moves at <paramref name="factor"/> times the speed
    /// <paramref name="original"/> moves at. Clamped to -1..1.</summary>
    public static double FlatSpeed(double original, double factor) =>
        Round(Math.Clamp((1.0 + Math.Clamp(original, -1.0, 1.0)) * factor - 1.0, -1.0, 1.0));

    /// <summary>libinput's touchpad adaptive speed factor for a speed setting.</summary>
    public static double TouchpadSpeedFactor(double speed) =>
        Math.Pow(Math.Clamp(speed, -1.0, 1.0) + 1.0, 2.38) * 0.95 + 0.05;

    /// <summary>Touchpad adaptive profile: the speed whose speed factor is <paramref name="factor"/>
    /// times the original's. The floor is 0.05 (speed -1).</summary>
    public static double TouchpadAdaptiveSpeed(double original, double factor)
    {
        double target = TouchpadSpeedFactor(original) * factor;
        if (target <= 0.05)
        {
            return -1.0;
        }
        return Round(Math.Clamp(Math.Pow((target - 0.05) / 0.95, 1.0 / 2.38) - 1.0, -1.0, 1.0));
    }

    /// <summary>X11 "Coordinate Transformation Matrix" (3x3, row-major) with its linear part
    /// scaled: relative motion moves at <paramref name="factor"/> times, the translation stays.</summary>
    public static float[] ScaleMatrix(IReadOnlyList<float> matrix, double factor)
    {
        var scaled = new float[9];
        for (int i = 0; i < 9; i++)
        {
            scaled[i] = matrix[i];
        }
        scaled[0] = (float)(matrix[0] * factor);
        scaled[1] = (float)(matrix[1] * factor);
        scaled[3] = (float)(matrix[3] * factor);
        scaled[4] = (float)(matrix[4] * factor);
        return scaled;
    }

    /// <summary>Canonical text of a setting value: what is written, read back and compared.</summary>
    public static string Format(double value) =>
        Round(value).ToString("0.0###", CultureInfo.InvariantCulture);

    public static string FormatMatrix(IReadOnlyList<float> matrix) =>
        string.Join(" ", matrix.Select(v => Format(v)));

    public static bool TryParse(string? text, out double value) =>
        double.TryParse(text?.Trim().Trim('\''), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    public static float[]? ParseMatrix(string text)
    {
        string[] parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 9)
        {
            return null;
        }
        var m = new float[9];
        for (int i = 0; i < 9; i++)
        {
            if (!TryParse(parts[i], out double v))
            {
                return null;
            }
            m[i] = (float)v;
        }
        return m;
    }

    private static double Round(double v) => Math.Round(v, 4, MidpointRounding.AwayFromZero) + 0.0;
}

/// <summary>A desktop pointer speed control. Values are canonical strings (see
/// <see cref="PointerSpeedMath.Format(double)"/>); keys name one setting each.</summary>
public interface IPointerSpeedKnob
{
    /// <summary>For the log: "GNOME gsettings", "X11 transformation matrix" ...</summary>
    string Name { get; }

    /// <summary>Current value of every setting the knob may change, or null when unreadable.</summary>
    IReadOnlyDictionary<string, string>? ReadAll();

    string? Read(string key);

    bool Write(string key, string value);

    /// <summary>Settings that make the pointer move at <paramref name="factor"/> times the speed
    /// it has with <paramref name="originals"/>.</summary>
    IReadOnlyDictionary<string, string> Targets(IReadOnlyDictionary<string, string> originals, double factor);
}

/// <summary>The restore file: each changed setting's original value and every value this process
/// wrote. Saved before each write, so a killed process is repaired by the next start - a setting is
/// put back only while it still holds a value we wrote (a user change since is kept).</summary>
public sealed class PointerSpeedRestoreFile
{
    public sealed class Entry
    {
        public string Original { get; set; } = "";
        public List<string> Written { get; set; } = new();
    }

    public Dictionary<string, Entry> Settings { get; set; } = new();

    public static PointerSpeedRestoreFile? Load(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }
            return JsonSerializer.Deserialize<PointerSpeedRestoreFile>(File.ReadAllText(path));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Atomic replace (temp file + rename).</summary>
    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        string tmp = path + ".tmp";
        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, this);
            stream.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>True when <paramref name="current"/> (null = unreadable) should be put back to
    /// the original: it is unreadable or one of our own writes.</summary>
    public static bool ShouldRestore(Entry entry, string? current) =>
        current is null || (current != entry.Original && entry.Written.Contains(current));
}

/// <summary>Applies a factor through a <see cref="IPointerSpeedKnob"/> and restores the originals.
/// Thread-safe (one lock); the knob calls may block (process spawns, D-Bus, X round trips), so call
/// it off the UI thread. After <see cref="Shutdown"/> it never writes again.</summary>
public sealed class PointerSpeedApplier
{
    private readonly IPointerSpeedKnob _knob;
    private readonly string _restorePath;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private PointerSpeedRestoreFile? _file;
    private IReadOnlyDictionary<string, string>? _originals;
    private double _applied = 1.0;
    private bool _closed;

    public PointerSpeedApplier(IPointerSpeedKnob knob, string restorePath, Action<string> log)
    {
        _knob = knob;
        _restorePath = restorePath;
        _log = log;
    }

    public string KnobName => _knob.Name;

    /// <summary>The factor the last successful apply set (1.0 after a restore).</summary>
    public double AppliedFactor => Volatile.Read(ref _applied);

    public void Apply(double factor)
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }
            if (factor >= 0.999)
            {
                RestoreLocked();
                return;
            }
            if (_originals is null)
            {
                // A file left by a killed process holds the real originals; the live values may
                // still be that process's slowed ones.
                var live = _knob.ReadAll();
                if (live is null)
                {
                    _log($"pointer scaling unavailable ({_knob.Name}: settings unreadable)");
                    return;
                }
                var merged = new Dictionary<string, string>(live);
                _file = PointerSpeedRestoreFile.Load(_restorePath) ?? new PointerSpeedRestoreFile();
                foreach (var (key, entry) in _file.Settings)
                {
                    merged[key] = entry.Original;
                }
                _originals = merged;
            }

            var targets = new List<KeyValuePair<string, string>>();
            foreach (var (key, value) in _knob.Targets(_originals, factor))
            {
                if (!_file!.Settings.TryGetValue(key, out var entry))
                {
                    if (!_originals.TryGetValue(key, out string? original))
                    {
                        continue;
                    }
                    entry = new PointerSpeedRestoreFile.Entry { Original = original };
                    _file.Settings[key] = entry;
                }
                if (!entry.Written.Contains(value))
                {
                    entry.Written.Add(value);
                }
                targets.Add(new(key, value));
            }
            try
            {
                _file!.Save(_restorePath);
            }
            catch (Exception ex)
            {
                // Without the file a kill could leave the pointer slow: change nothing.
                _log($"pointer scaling unavailable (restore file not written: {ex.Message})");
                return;
            }

            bool ok = true;
            foreach (var (key, value) in targets)
            {
                ok &= _knob.Write(key, value);
            }
            Volatile.Write(ref _applied, ok ? factor : 1.0);
            _log($"pointer scale {factor.ToString("0.###", CultureInfo.InvariantCulture)} applied via {_knob.Name}" +
                $" ({string.Join(", ", targets.Select(t => t.Key + "=" + t.Value))}){(ok ? "" : "; a write failed")}");
        }
    }

    /// <summary>Puts every changed setting back (also a leftover file's) and deletes the file.</summary>
    public void Restore()
    {
        lock (_gate)
        {
            RestoreLocked();
        }
    }

    /// <summary>Restore, then refuse every later apply (process exit).</summary>
    public void Shutdown()
    {
        lock (_gate)
        {
            RestoreLocked();
            _closed = true;
        }
    }

    private void RestoreLocked()
    {
        var file = _file ?? PointerSpeedRestoreFile.Load(_restorePath);
        _file = null;
        _originals = null;
        Volatile.Write(ref _applied, 1.0);
        if (file is null)
        {
            return;
        }
        var restored = new List<string>();
        foreach (var (key, entry) in file.Settings)
        {
            if (PointerSpeedRestoreFile.ShouldRestore(entry, _knob.Read(key)) && _knob.Write(key, entry.Original))
            {
                restored.Add(key + "=" + entry.Original);
            }
        }
        try
        {
            File.Delete(_restorePath);
        }
        catch (Exception)
        {
            // Next start retries; every entry is idempotent.
        }
        if (restored.Count > 0)
        {
            _log($"pointer speed restored via {_knob.Name} ({string.Join(", ", restored)})");
        }
    }
}

/// <summary>Reads the overlay's factor on the UI thread every <c>periodMs</c> and reports changes.
/// The Windows hook reads it per move; desktop settings only need a change notice.</summary>
public sealed class PointerFactorPoller : IDisposable
{
    private readonly SynchronizationContext _ui;
    private readonly Func<double> _getFactor;
    private readonly Action<double> _onChange;
    private readonly Timer _timer;
    private double _last = 1.0;
    private int _pending;
    private volatile bool _disposed;

    /// <param name="onChange">Called on the UI thread with the new factor.</param>
    public PointerFactorPoller(SynchronizationContext ui, Func<double> getFactor, Action<double> onChange, int periodMs = 50)
    {
        _ui = ui;
        _getFactor = getFactor;
        _onChange = onChange;
        _timer = new Timer(_ => Tick(), null, periodMs, periodMs);
    }

    private void Tick()
    {
        if (_disposed || Interlocked.Exchange(ref _pending, 1) != 0)
        {
            return;
        }
        _ui.Post(_ =>
        {
            try
            {
                if (_disposed)
                {
                    return;
                }
                double factor = _getFactor();
                if (Math.Abs(factor - _last) > 1e-4)
                {
                    _last = factor;
                    _onChange(factor);
                }
            }
            catch (Exception)
            {
                // A closing window; the next tick or Dispose settles it.
            }
            finally
            {
                Volatile.Write(ref _pending, 0);
            }
        }, null);
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
    }
}
