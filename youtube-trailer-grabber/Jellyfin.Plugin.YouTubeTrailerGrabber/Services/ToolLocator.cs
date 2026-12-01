using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.YouTubeTrailerGrabber.Configuration;
using MediaBrowser.Controller.MediaEncoding;

namespace Jellyfin.Plugin.YouTubeTrailerGrabber.Services;

/// <summary>A program the plugin uses: where it is, how it was found, and its version (null when unknown).</summary>
public sealed record Tool(string Name, string? Path, string Source, string? Version)
{
    public bool Found => Path != null;
}

/// <summary>
/// Finds the outside programs. Nothing is installed by the plugin: yt-dlp and a JavaScript runtime (nodejs) come from apt;
/// ffmpeg/ffprobe are the ones Jellyfin itself uses. Each can be overridden with a full path in Tools.
/// </summary>
public class ToolLocator
{
    /// <summary>yt-dlp gained --js-runtimes and --remote-components in 2025.11.12, when YouTube started needing a JavaScript runtime.</summary>
    public static readonly DateTime JsRuntimeRelease = new(2025, 11, 12);

    private static readonly string[] Dirs = { "/usr/bin", "/usr/local/bin", "/bin", "/snap/bin" };
    private static readonly ConcurrentDictionary<string, string?> VersionCache = new();

    private readonly IMediaEncoder _encoder;

    public ToolLocator(IMediaEncoder encoder)
    {
        _encoder = encoder;
    }

    public static string? FindOnPath(string exe)
    {
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(':', StringSplitOptions.RemoveEmptyEntries).Concat(Dirs);
        foreach (var d in dirs)
        {
            var p = System.IO.Path.Combine(d, exe);
            if (File.Exists(p)) return p;
        }

        return null;
    }

    private static Tool Pick(string name, string configured, Func<(string? Path, string Source)> auto)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return File.Exists(configured) ? new Tool(name, configured, "path set in Tools", null) : new Tool(name, null, "the path set in Tools doesn't exist", null);
        var (p, s) = auto();
        return new Tool(name, p, p != null ? s : "not found", null);
    }

    public Tool YtDlp(PluginConfiguration c) => Pick("yt-dlp", c.YtDlpPath, () => (FindOnPath("yt-dlp"), "installed on this server"));

    public Tool Ffmpeg(PluginConfiguration c) => Pick("ffmpeg", c.FfmpegPath, () =>
    {
        try
        {
            var p = _encoder.EncoderPath;
            if (!string.IsNullOrWhiteSpace(p) && File.Exists(p)) return (p, "the one Jellyfin uses");
        }
        catch { }

        return (FindOnPath("ffmpeg"), "installed on this server");
    });

    public Tool Ffprobe(PluginConfiguration c)
    {
        var ff = Ffmpeg(c);
        if (ff.Path != null)
        {
            var sibling = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(ff.Path)!, "ffprobe");
            if (File.Exists(sibling)) return new Tool("ffprobe", sibling, "next to ffmpeg", null);
        }

        try
        {
            var p = _encoder.ProbePath;
            if (!string.IsNullOrWhiteSpace(p) && File.Exists(p)) return new Tool("ffprobe", p, "the one Jellyfin uses", null);
        }
        catch { }

        var found = FindOnPath("ffprobe");
        return new Tool("ffprobe", found, found != null ? "installed on this server" : "not found", null);
    }

    /// <summary>The JavaScript runtime yt-dlp needs for YouTube, as yt-dlp's runtime name (deno, node, quickjs, bun) and path.</summary>
    public Tool JsRuntime(PluginConfiguration c)
    {
        if (!string.IsNullOrWhiteSpace(c.JsRuntimePath))
        {
            if (!File.Exists(c.JsRuntimePath)) return new Tool("node", null, "the path set in Tools doesn't exist", null);
            return new Tool(RuntimeName(c.JsRuntimePath), c.JsRuntimePath, "path set in Tools", null);
        }

        foreach (var exe in new[] { "deno", "node", "nodejs", "qjs", "quickjs" })
        {
            var p = FindOnPath(exe);
            if (p != null) return new Tool(RuntimeName(p), p, "installed on this server", null);
        }

        return new Tool("node", null, "not found", null);
    }

    public static string RuntimeName(string path)
    {
        var n = System.IO.Path.GetFileName(path).ToLowerInvariant();
        if (n.StartsWith("deno", StringComparison.Ordinal)) return "deno";
        if (n.StartsWith("qjs", StringComparison.Ordinal) || n.StartsWith("quickjs", StringComparison.Ordinal)) return "quickjs";
        if (n.StartsWith("bun", StringComparison.Ordinal)) return "bun";
        return "node";
    }

    /// <summary>Adds the version (cached per path and file time).</summary>
    public static async Task<Tool> WithVersion(Tool t, CancellationToken ct)
    {
        if (t.Path == null) return t;
        string key;
        try { key = t.Path + "|" + File.GetLastWriteTimeUtc(t.Path).Ticks; } catch { key = t.Path; }
        if (VersionCache.TryGetValue(key, out var cached) && cached != null) return t with { Version = cached };

        var arg = t.Name is "ffmpeg" or "ffprobe" ? "-version" : "--version";
        var r = await ProcessRunner.RunAsync(t.Path, new[] { arg }, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        var text = (r.StdOut + "\n" + r.StdErr).Trim();
        string? v = null;
        if (r.ExitCode == 0 && text.Length > 0)
        {
            var first = text.Split('\n')[0].Trim();
            v = t.Name switch
            {
                "ffmpeg" or "ffprobe" => Regex.Match(first, @"version\s+(\S+)").Groups[1].Value,
                _ => first.TrimStart('v')
            };
            if (string.IsNullOrEmpty(v)) v = first;
            if (v.Length > 60) v = v[..60];
        }

        VersionCache[key] = v;
        return t with { Version = v };
    }

    /// <summary>Release date in a yt-dlp version such as "2026.03.17" (or "2026.03.17.123456" nightlies).</summary>
    public static DateTime? YtDlpDate(string? version)
    {
        if (string.IsNullOrEmpty(version)) return null;
        var m = Regex.Match(version, @"^(\d{4})\.(\d{1,2})\.(\d{1,2})");
        if (!m.Success) return null;
        try
        {
            return new DateTime(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Node's major version from "v22.11.0".</summary>
    public static int NodeMajor(string? version)
    {
        if (string.IsNullOrEmpty(version)) return 0;
        var m = Regex.Match(version, @"(\d+)\.");
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : 0;
    }
}
