using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.YouTubeTrailerGrabber.Configuration;

namespace Jellyfin.Plugin.YouTubeTrailerGrabber.Services;

/// <summary>Operating hours: weekday time windows plus blackout dates.</summary>
public static class ScheduleEvaluator
{
    public static bool TryParseTime(string? s, out TimeSpan t) =>
        TimeSpan.TryParseExact(s ?? string.Empty, new[] { "hh\\:mm", "h\\:mm" }, CultureInfo.InvariantCulture, out t);

    public static bool InBlackout(DateTime now, BlackoutRange[] ranges)
    {
        foreach (var r in ranges ?? Array.Empty<BlackoutRange>())
        {
            if (!DateTime.TryParseExact(r.From, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)) continue;
            if (!DateTime.TryParseExact(r.To, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to)) to = from;
            if (now.Date >= from.Date && now.Date <= to.Date) return true;
        }

        return false;
    }

    /// <summary>True when automatic runs may work at <paramref name="now"/>. A window belongs to the day it starts on.</summary>
    public static bool IsAllowed(DateTime now, PluginConfiguration cfg)
    {
        if (!cfg.ScheduleEnabled) return true;
        if (InBlackout(now, cfg.Blackouts)) return false;

        var tod = now.TimeOfDay;
        var today = (int)now.DayOfWeek;
        var yesterday = (int)now.AddDays(-1).DayOfWeek;
        foreach (var w in cfg.Windows ?? Array.Empty<ScheduleWindow>())
        {
            if (w.Days == null || !TryParseTime(w.Start, out var start) || !TryParseTime(w.End, out var end)) continue;
            if (start == end)
            {
                if (Array.IndexOf(w.Days, today) >= 0) return true;
            }
            else if (start < end)
            {
                if (Array.IndexOf(w.Days, today) >= 0 && tod >= start && tod < end) return true;
            }
            else
            {
                if (Array.IndexOf(w.Days, today) >= 0 && tod >= start) return true;
                if (Array.IndexOf(w.Days, yesterday) >= 0 && tod < end) return true;
            }
        }

        return false;
    }

    /// <summary>The first moment at or after <paramref name="t"/> that is allowed (looks 2 weeks ahead), or null when none is.</summary>
    public static DateTime? NextAllowed(DateTime t, PluginConfiguration cfg)
    {
        if (IsAllowed(t, cfg)) return t;
        var candidates = new List<DateTime>();
        for (var d = 0; d <= 14; d++)
        {
            var date = t.Date.AddDays(d);
            candidates.Add(date); // midnight: all-day windows and the day after a blackout
            foreach (var w in cfg.Windows ?? Array.Empty<ScheduleWindow>())
                if (TryParseTime(w.Start, out var s)) candidates.Add(date + s);
        }

        foreach (var c in candidates.Where(c => c > t).Distinct().OrderBy(c => c))
            if (IsAllowed(c, cfg)) return c;
        return null;
    }
}
