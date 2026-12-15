using RoeSnip.Core.Capture;

namespace RoeSnip.Core.Overlay;

/// <summary>Arrow keys on the snip overlay: move the selection 1 px (Shift: 10 px), or with Ctrl
/// resize it by moving its right/bottom edge (never below 2 px, the smallest real selection).
/// Both apps' key handlers call this; the caller clamps the result to its frame or, for a
/// spanning selection, hands it to the session's distribute step.</summary>
public static class SelectionNudge
{
    public enum Direction { Left, Right, Up, Down }

    public const int Step = 1;
    public const int ShiftStep = 10;
    public const int MinSize = 2;

    public static RectPhysical Apply(RectPhysical selection, Direction direction, bool shift, bool resize)
    {
        int step = shift ? ShiftStep : Step;
        int dx = direction switch { Direction.Left => -step, Direction.Right => step, _ => 0 };
        int dy = direction switch { Direction.Up => -step, Direction.Down => step, _ => 0 };
        var n = selection.Normalized();
        return resize
            ? new RectPhysical(n.Left, n.Top,
                System.Math.Max(n.Left + MinSize, n.Right + dx), System.Math.Max(n.Top + MinSize, n.Bottom + dy))
            : new RectPhysical(n.Left + dx, n.Top + dy, n.Right + dx, n.Bottom + dy);
    }
}
