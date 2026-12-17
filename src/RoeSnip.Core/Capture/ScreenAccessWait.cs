namespace RoeSnip.Core.Capture;

/// <summary>What a Wayland capture does while the screencast opens, and how the startup restore
/// treats a silent token restore that gets no answer. Pure timing/decision logic; the portal calls
/// live in Platform.Linux.</summary>
public static class ScreenAccessWait
{
    /// <summary>A user's capture waits this long for an open in flight (silent restore ~3.5 s, a
    /// dialog the user answers). Under the app's 15 s capture deadline, which abandons the capture.</summary>
    public static readonly TimeSpan UserBound = TimeSpan.FromSeconds(12);

    /// <summary>The "waiting for screen access" toast appears only when the wait passes this.</summary>
    public static readonly TimeSpan ToastAfter = TimeSpan.FromMilliseconds(700);

    /// <summary>A startup restore from the token answers in under 1 s; later than this the
    /// request is cancelled so no dialog opens by itself.</summary>
    public static readonly TimeSpan RestoreAnswerBound = TimeSpan.FromSeconds(5);

    /// <summary>Pause before the one silent retry (the previous holder's session is gone by then).</summary>
    public static readonly TimeSpan RestoreRetryDelay = TimeSpan.FromSeconds(3);

    public const int MaxSilentAttempts = 2;

    /// <summary>Raised (at most once per wait) when a user's capture waits past
    /// <see cref="ToastAfter"/>; the app shows its "asking for screen access" toast.</summary>
    public static event Action? Waiting;

    /// <summary>Set by the app: hides its windows (the waiting toast) and blocks until they are off
    /// screen. Linux screencasts record our own windows.</summary>
    public static Action? HideOwnWindows;

    private static readonly object s_hideGate = new();
    private static int s_toastUp;

    public static void RaiseWaiting()
    {
        Volatile.Write(ref s_toastUp, 1);
        Waiting?.Invoke();
    }

    /// <summary>Called by a capturer once the stream is open, before it reads a frame: when the
    /// waiting toast went up, hides it first (once, other monitors' threads wait on the same hide).</summary>
    public static void BeforeFrameRead()
    {
        if (Volatile.Read(ref s_toastUp) == 0) return;
        lock (s_hideGate)
        {
            if (Interlocked.Exchange(ref s_toastUp, 0) == 0) return;
            try { HideOwnWindows?.Invoke(); }
            catch { /* best effort: the toast is cosmetic */ }
        }
    }

    /// <summary>How long a capture may wait for the screencast: nothing for a background one. Kept
    /// under the app's 15 s capture deadline.</summary>
    public static TimeSpan BoundFor(bool background) => background ? TimeSpan.Zero : UserBound;

    /// <summary>Wait slice before the toast, and the rest of the bound after it.</summary>
    public static TimeSpan FirstSlice(TimeSpan bound) => bound < ToastAfter ? bound : ToastAfter;

    public static bool ShouldToast(TimeSpan bound, bool background) => !background && bound > ToastAfter;

    public enum RestoreStep { Done, RetryAfterDelay, GiveUp }

    /// <summary>After a silent restore attempt: answered -> done; unanswered -> one retry, then stop
    /// (the next user capture opens it, which may show the dialog).</summary>
    public static RestoreStep NextRestoreStep(int attemptsMade, bool answered)
        => answered ? RestoreStep.Done
         : attemptsMade < MaxSilentAttempts ? RestoreStep.RetryAfterDelay
         : RestoreStep.GiveUp;
}
