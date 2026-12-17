namespace RoeSnip.Core.Overlay;

/// <summary>Decides whether a per-frame pointer sample adds anything: a real pointer event and a
/// sample share one "last seen" screen position, so a sample equal to it is skipped.</summary>
public sealed class PointerSampleGate
{
    private int _x, _y;
    private bool _has;

    /// <summary>Records a position a real pointer event delivered.</summary>
    public void Note(int x, int y)
    {
        _x = x;
        _y = y;
        _has = true;
    }

    /// <summary>True (and remembered) when the sample differs from the last seen position.</summary>
    public bool Moved(int x, int y)
    {
        if (_has && x == _x && y == _y)
        {
            return false;
        }
        Note(x, y);
        return true;
    }

    public void Reset() => _has = false;
}
