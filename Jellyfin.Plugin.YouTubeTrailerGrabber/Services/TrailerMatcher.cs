using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.YouTubeTrailerGrabber.Configuration;

namespace Jellyfin.Plugin.YouTubeTrailerGrabber.Services;

/// <summary>A YouTube video that might be the movie's trailer, with the score it got and why.</summary>
public sealed class Candidate
{
    public string Id { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Channel { get; set; } = string.Empty;
    public double? Duration { get; set; }
    public long? Views { get; set; }
    public bool Verified { get; set; }
    public bool FromJellyfin { get; set; }
    public bool FromUser { get; set; }
    public int Score { get; set; }
    public List<string> Reasons { get; set; } = new();

    /// <summary>Why it can't be used; empty when it can.</summary>
    public string Rejected { get; set; } = string.Empty;

    public string Summary() => $"\"{Title}\" (score {Score}: {string.Join(", ", Reasons)})";
}

/// <summary>Scores search results against the movie: name, the word "trailer", year, length and blocked words.</summary>
public static class TrailerMatcher
{
    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "of", "and", "in", "on", "at", "to", "for", "with", "from", "by", "or", "is"
    };

    private static readonly Dictionary<string, string> Roman = new(StringComparer.Ordinal)
    {
        ["ii"] = "2", ["iii"] = "3", ["iv"] = "4", ["vi"] = "6", ["vii"] = "7", ["viii"] = "8", ["ix"] = "9"
    };

    public static string Normalize(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var d = s.ToLowerInvariant().Replace("&", " and ").Replace("'", string.Empty).Replace("’", string.Empty).Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
        }

        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    public static string[] Tokens(string s) => Normalize(s).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static string Canon(string t) => Roman.TryGetValue(t, out var d) ? d : t;

    private static bool IsYear(string t, out int y) => int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out y) && t.Length == 4 && y >= 1900 && y <= 2099;

    private static bool IsPartNumber(string t) => Roman.ContainsKey(t) || (t.Length <= 2 && t.All(char.IsDigit) && t != "0");

    public static List<string> BlockedList(string text) =>
        text.Split(new[] { ',', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(Normalize).Where(x => x.Length > 0).Distinct().ToList();

    public static void Score(Candidate c, string movieName, int? movieYear, PluginConfiguration cfg)
    {
        c.Reasons.Clear();
        c.Rejected = string.Empty;
        var title = Normalize(c.Title);
        var titleTokens = title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var titleSet = new HashSet<string>(titleTokens.Select(Canon), StringComparer.Ordinal);
        var movieNorm = Normalize(movieName);
        var movieTokens = movieNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var movieSet = new HashSet<string>(movieTokens.Select(Canon), StringComparer.Ordinal);
        var score = 0;

        // Length
        if (c.Duration is { } dur && dur > 0)
        {
            if (dur < cfg.MinSeconds || dur > cfg.MaxSeconds)
            {
                c.Rejected = $"it is {Clock(dur)} long (allowed {Clock(cfg.MinSeconds)} to {Clock(cfg.MaxSeconds)})";
            }
            else
            {
                score += 5;
                c.Reasons.Add("length " + Clock(dur));
            }
        }

        // Blocked words, unless the movie's own name contains them
        if (c.Rejected.Length == 0 && !c.FromUser)
        {
            var padded = " " + title + " ";
            var hit = BlockedList(cfg.BlockedWords).FirstOrDefault(b => padded.Contains(" " + b + " ", StringComparison.Ordinal) && !(" " + movieNorm + " ").Contains(" " + b + " ", StringComparison.Ordinal));
            if (hit != null) c.Rejected = $"the title mentions \"{hit}\"";
        }

        if (c.FromUser)
        {
            c.Score = 100;
            c.Reasons.Add("picked by you");
            return;
        }

        if (c.FromJellyfin)
        {
            score += 60;
            c.Reasons.Add("trailer link from your Jellyfin metadata");
        }
        else
        {
            // Name match
            var significant = movieTokens.Where(t => !Stop.Contains(t)).Select(Canon).Distinct().ToList();
            if (significant.Count == 0) significant = movieTokens.Select(Canon).Distinct().ToList();
            var found = significant.Count(t => titleSet.Contains(t));
            var coverage = significant.Count == 0 ? 0 : (double)found / significant.Count;
            score += (int)Math.Round(40 * coverage);
            c.Reasons.Add($"name match {(int)Math.Round(coverage * 100)}%");
            if (coverage < 0.75 && c.Rejected.Length == 0) c.Rejected = "the title doesn't match the movie's name";

            // "trailer"
            if (titleSet.Contains("trailer") || titleSet.Contains("trailers"))
            {
                score += 25;
                c.Reasons.Add("says trailer");
            }
            else if (titleSet.Contains("teaser"))
            {
                score += 12;
                c.Reasons.Add("says teaser");
            }
            else if (c.Rejected.Length == 0)
            {
                c.Rejected = "it isn't called a trailer";
            }

            if (titleSet.Contains("official"))
            {
                score += 10;
                c.Reasons.Add("official");
            }

            // A one short word title (say "It") matches lots of videos; ask for the year too.
            if (significant.Count == 1 && significant[0].Length <= 3 && movieYear is > 0 && !titleTokens.Contains(movieYear.Value.ToString(CultureInfo.InvariantCulture)))
            {
                score -= 15;
                c.Reasons.Add("short name without the year");
            }
        }

        // Year
        if (movieYear is > 0)
        {
            var years = titleTokens.Where(t => IsYear(t, out _) && !movieSet.Contains(t)).Select(t => int.Parse(t, CultureInfo.InvariantCulture)).ToList();
            if (years.Count > 0)
            {
                if (years.Any(y => Math.Abs(y - movieYear.Value) <= 1))
                {
                    score += 15;
                    c.Reasons.Add("right year");
                }
                else
                {
                    score -= 40;
                    c.Reasons.Add($"mentions {years[0]}, not {movieYear}");
                }
            }
        }

        // A part number the movie doesn't have ("Video 2 Official Trailer" for "Video"); "Trailer 2" is fine.
        if (!c.FromJellyfin)
        {
            for (var i = 0; i < titleTokens.Length; i++)
            {
                var t = titleTokens[i];
                if (!IsPartNumber(t) || movieSet.Contains(Canon(t))) continue;
                var prev = i > 0 ? titleTokens[i - 1] : string.Empty;
                if (prev is "trailer" or "teaser" or "spot" or "no" or "number") continue;
                score -= 50;
                c.Reasons.Add($"mentions part {t}");
                break;
            }
        }

        if (c.Verified)
        {
            score += 5;
            c.Reasons.Add("verified channel");
        }

        if (c.Views is > 0)
        {
            var v = (int)Math.Min(10, Math.Log10(c.Views.Value + 1) * 1.5);
            score += v;
        }

        c.Score = score;
    }

    public static string Clock(double seconds)
    {
        var s = (int)Math.Round(seconds);
        return $"{s / 60}:{s % 60:00}";
    }

    /// <summary>Best usable candidate at or above the strictness threshold, or null.</summary>
    public static Candidate? Pick(IEnumerable<Candidate> list, PluginConfiguration cfg) =>
        list.Where(c => c.Rejected.Length == 0 && c.Score >= cfg.MinScore()).OrderByDescending(c => c.Score).FirstOrDefault();
}
