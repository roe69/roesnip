using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Overlay;
using RoeSnip.Core.Settings;

namespace RoeSnip.Platform.Linux;

/// <summary>Slows the pointer with the loupe zoom by changing the desktop's own pointer speed for
/// the overlay session: an X11 session scales every pointer's "Coordinate Transformation Matrix"
/// (exact, any accel profile), GNOME on Wayland its mouse/touchpad gsettings, KDE on Wayland the
/// KWin input devices. Mutter ignores XWarpPointer from XWayland, so the Windows-style warp is not
/// possible there. Every change is recorded in a restore file before it is made; the originals come
/// back when the factor returns to 1, when the session ends, at process exit (incl. SIGTERM and an
/// unhandled exception) and, after a kill, at the next resident start.</summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxPointerSensitivityBackend : IPointerSensitivityBackend
{
    private static readonly string RestorePath =
        Path.Combine(ConfigPaths.ConfigDirectory, "pointer-speed-restore.json");

    private readonly object _gate = new();
    private PointerSpeedApplier? _applier;
    private string? _unavailable;
    private bool _unavailableLogged;
    private bool _exitHooked;
    private readonly List<PosixSignalRegistration> _signals = new();

    public IDisposable? Install(Func<double> getFactor)
    {
        var ui = SynchronizationContext.Current;
        if (ui is null)
        {
            LogUnavailableOnce("no UI synchronization context");
            return null;
        }
        return new Session(this, ui, getFactor);
    }

    public void RepairLeftover()
    {
        if (File.Exists(RestorePath))
        {
            GetApplier()?.Restore();
        }
    }

    /// <summary>Picks the mechanism once per process; null (logged once) when none exists.</summary>
    private PointerSpeedApplier? GetApplier()
    {
        lock (_gate)
        {
            if (_applier is not null || _unavailable is not null)
            {
                return _applier;
            }
            IPointerSpeedKnob? knob = SelectKnob(out string why);
            if (knob is null)
            {
                _unavailable = why;
                return null;
            }
            _applier = new PointerSpeedApplier(knob, RestorePath, m => FileLog.Write("RoeSnip: " + m));
            HookProcessExit();
            return _applier;
        }
    }

    private static IPointerSpeedKnob? SelectKnob(out string why)
    {
        string session = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") ?? "";
        bool wayland = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
            || session.Equals("wayland", StringComparison.OrdinalIgnoreCase);
        string desktop = (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "").ToUpperInvariant();
        bool gnome = desktop.Contains("GNOME") || desktop.Contains("UNITY");
        bool kde = desktop.Contains("KDE");

        if (!wayland && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            // Plain X11: the matrix scales relative motion in the X server itself.
            var x11 = X11PointerMatrixKnob.TryCreate(out string x11Why);
            if (x11 is not null)
            {
                why = "";
                return x11;
            }
            if (gnome && GnomePointerSpeedKnob.IsAvailable())
            {
                why = "";
                return new GnomePointerSpeedKnob();
            }
            why = x11Why;
            return null;
        }
        if (gnome)
        {
            if (GnomePointerSpeedKnob.IsAvailable())
            {
                why = "";
                return new GnomePointerSpeedKnob();
            }
            why = "gsettings or the org.gnome.desktop.peripherals schema missing";
            return null;
        }
        if (kde)
        {
            var kwin = KdePointerSpeedKnob.TryCreate(out string kdeWhy);
            why = kdeWhy;
            return kwin;
        }
        why = $"no pointer speed control known for {(wayland ? "Wayland" : "this session")} on '{desktop}'";
        return null;
    }

    private void LogUnavailableOnce(string why)
    {
        lock (_gate)
        {
            if (_unavailableLogged)
            {
                return;
            }
            _unavailableLogged = true;
        }
        FileLog.Write($"RoeSnip: pointer scaling unavailable ({why})");
    }

    private void HookProcessExit()
    {
        if (_exitHooked)
        {
            return;
        }
        _exitHooked = true;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ShutdownQuietly();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => ShutdownQuietly();
        // SIGTERM already raises ProcessExit; SIGINT/SIGHUP/SIGQUIT end the process without it.
        foreach (var signal in new[] { PosixSignal.SIGINT, PosixSignal.SIGHUP, PosixSignal.SIGQUIT })
        {
            try
            {
                _signals.Add(PosixSignalRegistration.Create(signal, _ => ShutdownQuietly()));
            }
            catch (Exception)
            {
                // Unsupported signal on this runtime: ProcessExit and the start repair remain.
            }
        }
    }

    private void ShutdownQuietly()
    {
        try
        {
            _applier?.Shutdown();
        }
        catch (Exception)
        {
            // Exit path: the next start repairs from the restore file.
        }
    }

    /// <summary>One overlay session: polls the factor on the UI thread and applies changes on a
    /// worker (the knobs block), newest factor wins.</summary>
    private sealed class Session : IDisposable, IPointerScaleStatus
    {
        private readonly LinuxPointerSensitivityBackend _owner;
        private readonly PointerFactorPoller _poller;
        private readonly SemaphoreSlim _wake = new(0, 1);
        private double _target = 1.0;
        private volatile bool _disposed;
        private PointerSpeedApplier? _applier;

        public Session(LinuxPointerSensitivityBackend owner, SynchronizationContext ui, Func<double> getFactor)
        {
            _owner = owner;
            _poller = new PointerFactorPoller(ui, getFactor, OnFactorChanged);
            _ = Task.Run(WorkAsync);
        }

        public double AppliedFactor => _applier?.AppliedFactor ?? 1.0;

        private void OnFactorChanged(double factor)
        {
            Volatile.Write(ref _target, factor);
            Signal();
        }

        private void Signal()
        {
            try
            {
                if (_wake.CurrentCount == 0)
                {
                    _wake.Release();
                }
            }
            catch (SemaphoreFullException)
            {
                // Already signalled.
            }
        }

        private async Task WorkAsync()
        {
            while (true)
            {
                await _wake.WaitAsync().ConfigureAwait(false);
                bool last = _disposed;
                double factor = last ? 1.0 : Volatile.Read(ref _target);
                try
                {
                    if (factor < 0.999)
                    {
                        _applier ??= _owner.GetApplier();
                        if (_applier is null)
                        {
                            _owner.LogUnavailableOnce(_owner._unavailable ?? "no mechanism");
                        }
                    }
                    _applier?.Apply(factor);
                }
                catch (Exception ex)
                {
                    FileLog.Write($"RoeSnip: pointer scaling error: {ex.Message}");
                }
                if (last)
                {
                    return;
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _poller.Dispose();
            Signal(); // the worker restores and exits
        }
    }
}

[SupportedOSPlatform("linux")]
file static class LinuxPointerSpeedModuleInit
{
#pragma warning disable CA2255
    [System.Runtime.CompilerServices.ModuleInitializer]
#pragma warning restore CA2255
    internal static void Init()
    {
        if (OperatingSystem.IsLinux())
        {
            PointerSensitivityRegistry.Current = new LinuxPointerSensitivityBackend();
        }
    }
}
