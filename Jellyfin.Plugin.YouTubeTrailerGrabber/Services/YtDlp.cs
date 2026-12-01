using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.YouTubeTrailerGrabber.Configuration;

namespace Jellyfin.Plugin.YouTubeTrailerGrabber.Services;

/// <summary>Download progress from yt-dlp.</summary>
public sealed record Progress(double Percent, string Speed, string Eta);

/// <summary>Everything that talks to YouTube goes through yt-dlp, here.</summary>
public class YtDlp
{
    private const string ProgressTag = "YTGP ";

    private readonly ToolLocator _tools;
    private readonly CookieStore _cookies;
    private readonly DataStore _data;

    public YtDlp(ToolLocator tools, CookieStore cookies, DataStore data)
    {
        _tools = tools;
        _cookies = cookies;
        _data = data;
    }

    /// <summary>Text that means YouTube wants us to slow down or prove we are human.</summary>
    public static bool IsBlocked(string text) =>
        text.Contains("Sign in to confirm", StringComparison.OrdinalIgnoreCase)
        || text.Contains("HTTP Error 429", StringComparison.OrdinalIgnoreCase)
        || text.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase)
        || text.Contains("rate-limited", StringComparison.OrdinalIgnoreCase)
        || text.Contains("rate limited", StringComparison.OrdinalIgnoreCase)
        || text.Contains("content isn't available, try again later", StringComparison.OrdinalIgnoreCase);

    public sealed record Prepared(string Exe, List<string> Args, string? Problem);

    /// <summary>Arguments every call shares. Problem is set when yt-dlp can't run at all.</summary>
    public async Task<Prepared> Prepare(PluginConfiguration cfg, CancellationToken ct)
    {
        var yt = await ToolLocator.WithVersion(_tools.YtDlp(cfg), ct).ConfigureAwait(false);
        if (yt.Path == null) return new Prepared(string.Empty, new List<string>(), "yt-dlp was not found (" + yt.Source + "). Install it with apt, or set its path in Tools.");

        var a = new List<string>
        {
            "--ignore-config",
            "--socket-timeout", "30",
            "--retries", "3",
            "--cache-dir", Path.Combine(_data.DataDir, "yt-dlp-cache")
        };

        var speed = cfg.EffectiveSpeed();
        if (speed.SleepRequests > 0)
        {
            a.Add("--sleep-requests");
            a.Add(speed.SleepRequests.ToString("0.##", CultureInfo.InvariantCulture));
        }

        var ff = _tools.Ffmpeg(cfg);
        if (ff.Path != null)
        {
            a.Add("--ffmpeg-location");
            a.Add(ff.Path);
        }

        if (cfg.UseSignIn && _cookies.Exists)
        {
            a.Add("--cookies");
            a.Add(_cookies.FilePath);
        }

        // Older yt-dlp builds don't know these options and would refuse to run.
        var date = ToolLocator.YtDlpDate(yt.Version);
        if (date == null || date >= ToolLocator.JsRuntimeRelease)
        {
            var js = _tools.JsRuntime(cfg);
            if (js.Path != null)
            {
                a.Add("--js-runtimes");
                a.Add(js.Name + ":" + js.Path);
            }

            if (cfg.AllowSolverDownload)
            {
                a.Add("--remote-components");
                a.Add("ejs:github");
            }
        }

        return new Prepared(yt.Path, a, null);
    }

    private static Candidate FromJson(JsonElement e)
    {
        string S(string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;
        double? D(string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
        var id = S("id");
        var c = new Candidate
        {
            Id = id,
            Title = S("title"),
            Channel = S("channel").Length > 0 ? S("channel") : S("uploader"),
            Duration = D("duration"),
            Views = D("view_count") is { } vc ? (long)vc : null,
            Verified = e.TryGetProperty("channel_is_verified", out var ver) && ver.ValueKind == JsonValueKind.True,
            Url = S("webpage_url").Length > 0 ? S("webpage_url") : "https://www.youtube.com/watch?v=" + id
        };
        return c;
    }

    /// <summary>Searches YouTube (titles only, nothing downloaded).</summary>
    public async Task<(List<Candidate> Found, string? Error, bool Blocked)> Search(PluginConfiguration cfg, string movieName, int? year, CancellationToken ct)
    {
        var p = await Prepare(cfg, ct).ConfigureAwait(false);
        if (p.Problem != null) return (new List<Candidate>(), p.Problem, false);
        var n = Math.Clamp(cfg.SearchResults, 3, 20);
        var query = string.Join(' ', new[] { movieName, year is > 0 ? year.Value.ToString(CultureInfo.InvariantCulture) : string.Empty, cfg.SearchWords }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var args = new List<string>(p.Args) { "--flat-playlist", "--dump-json", "--playlist-end", n.ToString(CultureInfo.InvariantCulture), $"ytsearch{n}:{query}" };
        var r = await ProcessRunner.RunAsync(p.Exe, args, TimeSpan.FromMinutes(3), ct).ConfigureAwait(false);
        var list = new List<Candidate>();
        foreach (var line in r.StdOut.Split('\n'))
        {
            var t = line.Trim();
            if (!t.StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(t);
                var c = FromJson(doc.RootElement);
                if (c.Id.Length > 0) list.Add(c);
            }
            catch (JsonException) { }
        }

        if (list.Count == 0 && !r.Ok) return (list, r.LastError(), IsBlocked(r.All));
        return (list, null, false);
    }

    /// <summary>Full details of one video (length, title); also tells whether it can be played.</summary>
    public async Task<(Candidate? Info, string? Error, bool Blocked)> Info(PluginConfiguration cfg, string url, CancellationToken ct)
    {
        var p = await Prepare(cfg, ct).ConfigureAwait(false);
        if (p.Problem != null) return (null, p.Problem, false);
        var args = new List<string>(p.Args) { "--dump-single-json", "--skip-download", "--no-playlist", url };
        var r = await ProcessRunner.RunAsync(p.Exe, args, TimeSpan.FromMinutes(3), ct).ConfigureAwait(false);
        var json = r.StdOut.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith('{'));
        if (json == null) return (null, r.LastError().Length > 0 ? r.LastError() : "yt-dlp returned nothing", IsBlocked(r.All));
        try
        {
            using var doc = JsonDocument.Parse(json);
            var c = FromJson(doc.RootElement);
            if (c.Id.Length == 0 || !doc.RootElement.TryGetProperty("webpage_url", out _)) c.Url = url;
            return (c, null, false);
        }
        catch (JsonException)
        {
            return (null, "yt-dlp returned something unreadable", false);
        }
    }

    /// <summary>The format choice for the quality and codec settings.</summary>
    public static string FormatSelector(PluginConfiguration cfg)
    {
        var h = cfg.EffectiveHeight();
        var lim = h > 0 ? $"[height<={h}]" : string.Empty;
        var fallback = h > 0 ? "/bv*+ba/b" : string.Empty;
        return cfg.Codec switch
        {
            "only264" => $"bv*[vcodec^=avc1]{lim}+ba[ext=m4a]/bv*[vcodec^=avc1]{lim}+ba/b[vcodec^=avc1]{lim}",
            "prefer264" => $"bv*[vcodec^=avc1]{lim}+ba[ext=m4a]/bv*{lim}+ba/b{lim}{fallback}",
            _ => $"bv*{lim}+ba/b{lim}{fallback}"
        };
    }

    /// <summary>Downloads one video into the temporary folder. Returns the run result and the file it made.</summary>
    public async Task<(RunResult Result, string? File)> Download(PluginConfiguration cfg, string url, string tmpDir, Action<Progress> progress, CancellationToken ct)
    {
        var p = await Prepare(cfg, ct).ConfigureAwait(false);
        if (p.Problem != null) return (new RunResult(-1, string.Empty, "ERROR: " + p.Problem, false, false), null);
        var container = cfg.Container == "mkv" ? "mkv" : "mp4";
        var args = new List<string>(p.Args)
        {
            "-f", FormatSelector(cfg),
            "--merge-output-format", container,
            "--remux-video", container,
            "--no-playlist", "--no-mtime", "--no-overwrites", "--newline",
            "--progress-template", "download:" + ProgressTag + "%(progress._percent_str)s|%(progress._speed_str)s|%(progress._eta_str)s",
            "-o", Path.Combine(tmpDir, "video.%(ext)s")
        };
        var speed = cfg.EffectiveSpeed();
        if (speed.RateLimitKb > 0)
        {
            args.Add("--limit-rate");
            args.Add(speed.RateLimitKb.ToString(CultureInfo.InvariantCulture) + "K");
        }

        args.Add(url);

        void OnLine(string line)
        {
            var i = line.IndexOf(ProgressTag, StringComparison.Ordinal);
            if (i < 0) return;
            var parts = line[(i + ProgressTag.Length)..].Split('|');
            if (parts.Length < 3) return;
            if (double.TryParse(parts[0].Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
                progress(new Progress(pct, parts[1].Trim(), parts[2].Trim()));
        }

        var r = await ProcessRunner.RunAsync(p.Exe, args, TimeSpan.FromMinutes(45), ct, OnLine).ConfigureAwait(false);
        string? file = null;
        if (Directory.Exists(tmpDir))
        {
            file = Directory.EnumerateFiles(tmpDir)
                .Where(f => TrailerFiles.IsVideo(f) && !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => Path.GetExtension(f).Equals("." + container, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(f => new FileInfo(f).Length)
                .FirstOrDefault();
        }

        return (r, file);
    }

    /// <summary>Checks the saved sign-in by reading one entry of the account's watch history (only works when signed in).</summary>
    public async Task<(bool Ok, string Message)> TestSignIn(PluginConfiguration cfg, CancellationToken ct)
    {
        if (!_cookies.Exists) return (false, "No sign-in is saved.");
        var p = await Prepare(cfg, ct).ConfigureAwait(false);
        if (p.Problem != null) return (false, p.Problem);
        var args = new List<string>(p.Args);
        if (!args.Contains("--cookies"))
        {
            args.Add("--cookies");
            args.Add(_cookies.FilePath);
        }

        args.AddRange(new[] { "--flat-playlist", "--playlist-end", "1", "--print", "id", ":ythistory" });
        var r = await ProcessRunner.RunAsync(p.Exe, args, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
        if (r.Ok) return (true, "Signed in: YouTube accepted the saved sign-in.");
        if (IsBlocked(r.All)) return (false, "YouTube asked to confirm you're not a bot. Export a fresh sign-in. " + r.LastError());
        return (false, "YouTube did not accept the sign-in (it may have expired or been signed out). " + r.LastError());
    }
}
