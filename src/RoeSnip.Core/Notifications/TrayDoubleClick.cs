namespace RoeSnip.Core.Notifications;

/// <summary>Turns single tray clicks into a double-click (Windows: the WPF NotifyIcon captures on
/// a double-click only). <see cref="Click"/> is true for the second click inside the window; the
/// pair is then consumed, so a triple click is one double-click.</summary>
public sealed class TrayDoubleClick
{
    private readonly int _windowMs;
    private long? _firstTick;

    public TrayDoubleClick(int windowMs)
    {
        _windowMs = windowMs > 0 ? windowMs : 500;
    }

    public bool Click(long nowTick)
    {
        if (_firstTick is long first && nowTick - first <= _windowMs)
        {
            _firstTick = null;
            return true;
        }

        _firstTick = nowTick;
        return false;
    }
}
