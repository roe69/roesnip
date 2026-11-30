using Avalonia.Input;

namespace RoeSnip.App.Overlay;

/// <summary>One Cursor per standard type. Hover code sets a cursor on every pointer move; a new
/// Cursor object each time is a property change, so the window re-sets the X cursor per move and
/// it flickers on X11/XWayland. The same instance is a no-op.</summary>
public static class StandardCursors
{
    private static readonly Dictionary<StandardCursorType, Cursor> Cache = new();

    public static Cursor Of(StandardCursorType type)
    {
        if (!Cache.TryGetValue(type, out var cursor))
        {
            cursor = new Cursor(type);
            Cache[type] = cursor;
        }
        return cursor;
    }
}
