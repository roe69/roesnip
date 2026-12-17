using System.Diagnostics;
using System.Globalization;
using System.Text;
using RoeSnip.Core.Diagnostics;

namespace RoeSnip.Core.Recording;

/// <summary>Stopwatch for one Record click: <see cref="Begin"/> at the overlay's Record, a
/// <see cref="Mark"/> after each stage, <see cref="Complete"/> once the setup panel is shown. Logs
/// one line, `record chosen -> setup visible N ms (stages: ...)`. Stages are the time since the
/// previous mark. UI thread only; a Mark with no Begin (a take re-armed from review) is ignored.</summary>
public static class RecordLatency
{
    private static long s_begin;
    private static long s_last;
    private static List<(string Name, long Ms)>? s_stages;

    public static void Begin()
    {
        s_begin = s_last = Stopwatch.GetTimestamp();
        s_stages = new List<(string, long)>();
    }

    public static void Mark(string stage)
    {
        if (s_stages is null) return;
        long now = Stopwatch.GetTimestamp();
        s_stages.Add((stage, ToMs(now - s_last)));
        s_last = now;
    }

    public static void Complete()
    {
        if (s_stages is null) return;
        long total = ToMs(Stopwatch.GetTimestamp() - s_begin);
        string line = Format(total, s_stages);
        s_stages = null;
        FileLog.Write("RoeSnip: " + line);
    }

    /// <summary>Drops a pending measurement (the Record click ended without a panel).</summary>
    public static void Cancel() => s_stages = null;

    public static string Format(long totalMs, IReadOnlyList<(string Name, long Ms)> stages)
    {
        var sb = new StringBuilder();
        sb.Append("record chosen -> setup visible ").Append(totalMs.ToString(CultureInfo.InvariantCulture)).Append(" ms (stages: ");
        for (int i = 0; i < stages.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(stages[i].Name).Append(' ').Append(stages[i].Ms.ToString(CultureInfo.InvariantCulture));
        }
        return sb.Append(')').ToString();
    }

    private static long ToMs(long ticks) => ticks * 1000 / Stopwatch.Frequency;
}
