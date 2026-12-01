using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Jellyfin.Plugin.YouTubeTrailerGrabber.Services;

/// <summary>
/// Finding and naming local trailers the way Jellyfin 12.1 recognises them (Emby.Naming rules): any video in a "trailers" folder,
/// a file named "trailer", or a name ending in "-trailer", ".trailer", "_trailer" or "- trailer".
/// </summary>
public static class TrailerFiles
{
    public const string TempFolderName = ".ytg-tmp";

    private static readonly HashSet<string> VideoExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".ts", ".m2ts", ".wmv", ".flv", ".mpg", ".mpeg", ".ogv", ".3gp"
    };

    private static readonly string[] Suffixes = { "-trailer", ".trailer", "_trailer", "- trailer" };

    public static bool IsVideo(string? path) => !string.IsNullOrEmpty(path) && VideoExt.Contains(Path.GetExtension(path));

    /// <summary>True for a file name (without extension) Jellyfin treats as a trailer.</summary>
    public static bool IsTrailerName(string nameNoExt)
    {
        var n = nameNoExt.Trim();
        if (n.Equals("trailer", StringComparison.OrdinalIgnoreCase)) return true;
        return Suffixes.Any(s => n.EndsWith(s, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The movie's "trailers" folder if it exists, matched without regard to case.</summary>
    public static string? TrailersFolder(string movieDir)
    {
        try
        {
            return Directory.EnumerateDirectories(movieDir)
                .FirstOrDefault(d => string.Equals(Path.GetFileName(d), "trailers", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Local trailers of a movie. In a folder shared by several movies only "MovieFileName-trailer" style files count,
    /// since a "trailers" folder or a plain "trailer.mp4" there can't be tied to one movie.
    /// </summary>
    public static List<string> Find(string moviePath, bool shared)
    {
        var result = new List<string>();
        var dir = Path.GetDirectoryName(moviePath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return result;
        var baseName = Path.GetFileNameWithoutExtension(moviePath);

        try
        {
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                if (!IsVideo(f) || string.Equals(f, moviePath, StringComparison.Ordinal)) continue;
                var n = Path.GetFileNameWithoutExtension(f);
                if (!IsTrailerName(n)) continue;
                if (shared && !n.StartsWith(baseName, StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(f);
            }

            if (!shared)
            {
                var tf = TrailersFolder(dir);
                if (tf != null) result.AddRange(Directory.EnumerateFiles(tf).Where(IsVideo));
            }
        }
        catch
        {
            // unreadable folder: report what was found
        }

        return result.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Where a new trailer goes. "folder" placement falls back to a "-trailer" name next to the movie in a shared folder.</summary>
    public static string Target(string moviePath, string placement, bool shared, string ext)
    {
        var dir = Path.GetDirectoryName(moviePath)!;
        var baseName = Path.GetFileNameWithoutExtension(moviePath);
        ext = ext.StartsWith('.') ? ext : "." + ext;
        if (placement == "folder" && !shared)
        {
            var tf = TrailersFolder(dir) ?? Path.Combine(dir, "trailers");
            return Unique(Path.Combine(tf, baseName + " - Trailer" + ext));
        }

        return Unique(Path.Combine(dir, baseName + "-trailer" + ext));
    }

    /// <summary>
    /// A free name for the path. Names ending in a trailer suffix get the number before the suffix ("Video (2)-trailer.mp4") so
    /// Jellyfin still sees a trailer.
    /// </summary>
    public static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var ext = Path.GetExtension(path);
        var n = Path.GetFileNameWithoutExtension(path);
        var suffix = Suffixes.FirstOrDefault(s => n.EndsWith(s, StringComparison.OrdinalIgnoreCase));
        var stem = suffix != null ? n[..^suffix.Length] : n;
        var tail = suffix != null ? n[^suffix.Length..] : string.Empty;
        for (var i = 2; ; i++)
        {
            var p = Path.Combine(dir, $"{stem} ({i}){tail}{ext}");
            if (!File.Exists(p)) return p;
        }
    }

    /// <summary>
    /// The safety check before the plugin moves a file away: it must exist, be a video, not be the movie itself or one of its versions,
    /// and be a trailer of this movie by Jellyfin's rules.
    /// </summary>
    public static bool SafeToHold(string path, string moviePath, IEnumerable<string> movieVersions, bool shared, out string why)
    {
        why = string.Empty;
        if (!File.Exists(path)) { why = "the file is no longer there"; return false; }
        if (!IsVideo(path)) { why = "it is not a video file"; return false; }
        if (string.Equals(path, moviePath, StringComparison.Ordinal) || movieVersions.Any(v => string.Equals(v, path, StringComparison.Ordinal)))
        {
            why = "it is the movie itself";
            return false;
        }

        if (!Find(moviePath, shared).Contains(path, StringComparer.Ordinal))
        {
            why = "it is not one of this movie's trailers";
            return false;
        }

        return true;
    }
}
