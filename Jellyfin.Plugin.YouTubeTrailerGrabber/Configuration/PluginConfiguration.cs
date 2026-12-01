using System;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.YouTubeTrailerGrabber.Configuration;

/// <summary>A time window on chosen days (0 = Sunday ... 6 = Saturday), server local time. End before Start crosses midnight; End = Start is all day.</summary>
public class ScheduleWindow
{
    public int[] Days { get; set; } = Array.Empty<int>();
    public string Start { get; set; } = "01:00";
    public string End { get; set; } = "07:00";
}

/// <summary>Dates (yyyy-MM-dd, inclusive) when nothing runs automatically.</summary>
public class BlackoutRange
{
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
}

/// <summary>How fast to work: pause between trailers, cap per run, download speed cap and pause between YouTube requests.</summary>
public sealed record SpeedPlan(int DelaySeconds, int MaxPerRun, int RateLimitKb, double SleepRequests);

public class PluginConfiguration : BasePluginConfiguration
{
    // ---- Automatic grabbing ----
    /// <summary>Grab missing trailers automatically on the schedule. Grab buttons on the Movies tab work either way.</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>Movie libraries to work on (library item ids). Empty = every movie library.</summary>
    public string[] LibraryIds { get; set; } = Array.Empty<string>();

    // ---- Where and how trailers are saved ----
    /// <summary>folder = "Movie folder/trailers/Name - Trailer.ext"; suffix = "Name-trailer.ext" next to the movie.</summary>
    public string Placement { get; set; } = "folder";

    /// <summary>mp4 | mkv</summary>
    public string Container { get; set; } = "mp4";

    /// <summary>Highest picture height to download (360 ... 4320). 0 = best available.</summary>
    public int MaxHeight { get; set; } = 1080;

    /// <summary>any | prefer264 | only264</summary>
    public string Codec { get; set; } = "prefer264";

    // ---- Schedule ----
    /// <summary>Hours between automatic runs. 0 = only when Run now is pressed.</summary>
    public int IntervalHours { get; set; } = 24;

    /// <summary>Automatic runs only happen inside the time windows below (and never on blackout dates).</summary>
    public bool ScheduleEnabled { get; set; } = false;

    public ScheduleWindow[] Windows { get; set; } = new[]
    {
        new ScheduleWindow { Days = new[] { 0, 1, 2, 3, 4, 5, 6 }, Start = "01:00", End = "07:00" }
    };

    public BlackoutRange[] Blackouts { get; set; } = Array.Empty<BlackoutRange>();

    /// <summary>When a window closes mid-download: true = let that trailer finish, false = stop it and retry in the next window.</summary>
    public bool FinishCurrentAfterWindow { get; set; } = true;

    // ---- While someone is watching ----
    /// <summary>Don't download while anyone is playing something in Jellyfin; a download in progress is stopped and redone afterwards.</summary>
    public bool PauseWhileStreaming { get; set; } = true;

    /// <summary>Count paused playback as watching.</summary>
    public bool PausedCountsAsStreaming { get; set; } = false;

    /// <summary>Don't treat audio-only playback (music) as watching.</summary>
    public bool IgnoreAudioPlayback { get; set; } = true;

    // ---- Settings from 1.0.0.0 builds, moved into Windows on load ----
    public bool UseWindow { get; set; } = false;
    public string WindowStart { get; set; } = string.Empty;
    public string WindowEnd { get; set; } = string.Empty;

    // ---- Speed ----
    /// <summary>gentle | normal | fast | custom</summary>
    public string Speed { get; set; } = "gentle";

    public int DelaySeconds { get; set; } = 120;
    public int MaxPerRun { get; set; } = 15;
    public int RateLimitKb { get; set; } = 3000;
    public double SleepRequests { get; set; } = 2;

    // ---- Finding the right video ----
    public bool UseJellyfinLinks { get; set; } = true;
    public string SearchWords { get; set; } = "official trailer";

    /// <summary>strict | normal | loose</summary>
    public string Strictness { get; set; } = "normal";

    public int SearchResults { get; set; } = 8;
    public int MinSeconds { get; set; } = 30;
    public int MaxSeconds { get; set; } = 330;

    public string BlockedWords { get; set; } =
        "reaction, review, fan made, fanmade, fan-made, concept, parody, explained, breakdown, recap, " +
        "ending, scene, clip, behind the scenes, featurette, interview, music video, soundtrack, ost, lyrics, full movie, tv spot, " +
        "spoof, mashup, recut, re-cut, ai generated, made by ai, game trailer, gameplay";

    // ---- YouTube sign-in (the cookies themselves are stored in a separate private file, never in this XML) ----
    public bool UseSignIn { get; set; } = false;

    // ---- Safety ----
    /// <summary>Days a replaced or removed trailer is held so it can be restored.</summary>
    public int KeepDays { get; set; } = 14;

    /// <summary>Days before a movie with no good match (or a failed download) is tried again automatically.</summary>
    public int RetryDays { get; set; } = 30;

    /// <summary>Don't download when the movie's drive has less free space than this (MB).</summary>
    public int MinFreeMb { get; set; } = 1024;

    // ---- Programs ----
    public string YtDlpPath { get; set; } = string.Empty;
    public string FfmpegPath { get; set; } = string.Empty;
    public string JsRuntimePath { get; set; } = string.Empty;

    /// <summary>Let yt-dlp fetch its own YouTube solver script from yt-dlp's GitHub when it isn't installed (needed by most apt installs).</summary>
    public bool AllowSolverDownload { get; set; } = true;

    public SpeedPlan EffectiveSpeed() => Speed switch
    {
        "normal" => new SpeedPlan(45, 40, 8000, 1),
        "fast" => new SpeedPlan(15, 150, 0, 0.5),
        "custom" => new SpeedPlan(Math.Max(0, DelaySeconds), Math.Max(1, MaxPerRun), Math.Max(0, RateLimitKb), Math.Clamp(SleepRequests, 0, 60)),
        _ => new SpeedPlan(120, 15, 3000, 2)
    };

    public int MinScore() => Strictness switch
    {
        "strict" => 70,
        "loose" => 35,
        _ => 50
    };

    /// <summary>H.264 only exists up to 1080p on YouTube, so "H.264 only" caps the height there.</summary>
    public int EffectiveHeight() => Codec == "only264" && (MaxHeight == 0 || MaxHeight > 1080) ? 1080 : Math.Max(0, MaxHeight);
}
