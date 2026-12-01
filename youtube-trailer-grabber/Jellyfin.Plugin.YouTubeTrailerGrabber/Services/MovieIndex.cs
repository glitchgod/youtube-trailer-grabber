using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.YouTubeTrailerGrabber.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.YouTubeTrailerGrabber.Services;

/// <summary>One movie with its trailer situation.</summary>
public sealed class MovieEntry
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public int? Year { get; init; }
    public string Path { get; init; } = string.Empty;
    public string Library { get; init; } = string.Empty;
    public DateTime Added { get; init; }
    public bool Shared { get; init; }
    public List<string> Trailers { get; init; } = new();
    public string[] Versions { get; init; } = Array.Empty<string>();
    public string[] TrailerLinks { get; init; } = Array.Empty<string>();

    /// <summary>grabbed | has | missing | failed | skipped | nofile</summary>
    public string Status { get; set; } = "missing";

    public string Detail { get; set; } = string.Empty;
    public DateTime? NextTry { get; set; }
    public DateTime? LastTry { get; set; }
    public int Tries { get; set; }

    /// <summary>NoMatch | Failed (only for "failed" movies).</summary>
    public string FailKind { get; set; } = string.Empty;
    public string BestUrl { get; set; } = string.Empty;
    public string BestTitle { get; set; } = string.Empty;

    public string Label => Year is > 0 ? $"{Name} ({Year})" : Name;

    public string Dir => System.IO.Path.GetDirectoryName(Path) ?? string.Empty;
}

/// <summary>Lists the movies in the chosen libraries and works out which already have a local trailer. Cached for a few minutes.</summary>
public class MovieIndex
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    private readonly ILibraryManager _library;
    private readonly DataStore _data;
    private readonly object _lock = new();
    private List<MovieEntry>? _cache;
    private DateTime _built;
    private string _builtFor = string.Empty;

    public MovieIndex(ILibraryManager library, DataStore data)
    {
        _library = library;
        _data = data;
        _library.ItemAdded += (_, e) => { if (e.Item?.GetType().Name == "Movie") Invalidate(); };
        _library.ItemRemoved += (_, e) => { if (e.Item?.GetType().Name == "Movie") Invalidate(); };
    }

    public void Invalidate()
    {
        lock (_lock) _cache = null;
    }

    public sealed record Library(string Id, string Name, bool Chosen);

    /// <summary>Movie libraries (and mixed libraries, which can hold movies).</summary>
    public List<Library> Libraries(PluginConfiguration cfg)
    {
        return _library.GetVirtualFolders()
            .Where(f => f.CollectionType == null || f.CollectionType == CollectionTypeOptions.movies)
            .Where(f => !string.IsNullOrEmpty(f.ItemId))
            .Select(f => new Library(Norm(f.ItemId), f.Name, cfg.LibraryIds.Length == 0 || cfg.LibraryIds.Any(x => Norm(x) == Norm(f.ItemId))))
            .OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string Norm(string id) => Guid.TryParse(id, out var g) ? g.ToString("N") : id;

    public List<MovieEntry> All(PluginConfiguration cfg, bool fresh = false)
    {
        var key = string.Join(',', cfg.LibraryIds.Select(Norm).OrderBy(x => x, StringComparer.Ordinal));
        lock (_lock)
        {
            if (!fresh && _cache != null && _builtFor == key && DateTime.Now - _built < Ttl) return Refresh(_cache);
        }

        var built = Build(cfg);
        lock (_lock)
        {
            _cache = built;
            _built = DateTime.Now;
            _builtFor = key;
        }

        return Refresh(built);
    }

    /// <summary>Re-applies the plugin's own records (cheap) so actions show up straight away.</summary>
    private List<MovieEntry> Refresh(List<MovieEntry> list)
    {
        var grabs = _data.AllGrabs();
        var fails = _data.AllFails();
        var skipped = _data.AllSkipped();
        foreach (var m in list) Classify(m, grabs, fails, skipped);
        return list;
    }

    private static void Classify(MovieEntry m, Dictionary<string, GrabRecord> grabs, Dictionary<string, FailRecord> fails, HashSet<string> skipped)
    {
        m.Detail = string.Empty;
        m.NextTry = m.LastTry = null;
        m.Tries = 0;
        m.FailKind = m.BestUrl = m.BestTitle = string.Empty;
        if (!File.Exists(m.Path)) { m.Status = "nofile"; m.Detail = "The movie file can't be found."; return; }
        if (m.Trailers.Count > 0)
        {
            var ours = grabs.TryGetValue(m.Id, out var g) && m.Trailers.Contains(g.TrailerPath, StringComparer.Ordinal);
            m.Status = ours ? "grabbed" : "has";
            m.Detail = ours ? $"Saved {g!.Time:yyyy-MM-dd} from \"{g.VideoTitle}\"." : "Already has a trailer.";
            return;
        }

        if (skipped.Contains(m.Id)) { m.Status = "skipped"; m.Detail = "You chose to skip this movie."; return; }
        if (fails.TryGetValue(m.Id, out var f))
        {
            m.Status = "failed";
            m.Detail = f.Reason;
            m.NextTry = f.NextTry;
            m.LastTry = f.LastTry;
            m.Tries = f.Count;
            m.FailKind = f.Kind;
            m.BestUrl = f.BestUrl;
            m.BestTitle = f.BestTitle;
            return;
        }

        m.Status = "missing";
    }

    private List<MovieEntry> Build(PluginConfiguration cfg)
    {
        var raw = new List<(BaseItem Item, string Lib)>();
        var seen = new HashSet<Guid>();
        foreach (var lib in Libraries(cfg).Where(l => l.Chosen))
        {
            if (!Guid.TryParse(lib.Id, out var guid)) continue;
            foreach (var it in _library.GetItemList(new InternalItemsQuery
            {
                ParentId = guid,
                Recursive = true,
                IncludeItemTypes = new[] { BaseItemKind.Movie },
                IsVirtualItem = false
            }))
            {
                if (string.IsNullOrEmpty(it.Path) || !seen.Add(it.Id)) continue;
                raw.Add((it, lib.Name));
            }
        }

        // A folder holding several movies is "shared": a trailers folder there can't be tied to one movie.
        var perDir = raw.GroupBy(r => System.IO.Path.GetDirectoryName(r.Item.Path) ?? string.Empty, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var list = new List<MovieEntry>(raw.Count);
        foreach (var (it, lib) in raw)
        {
            var dir = System.IO.Path.GetDirectoryName(it.Path) ?? string.Empty;
            var shared = perDir.TryGetValue(dir, out var n) && n > 1;
            list.Add(new MovieEntry
            {
                Id = it.Id.ToString("N"),
                Name = it.Name ?? System.IO.Path.GetFileNameWithoutExtension(it.Path),
                Year = it.ProductionYear,
                Path = it.Path,
                Library = lib,
                Added = it.DateCreated,
                Shared = shared,
                Trailers = TrailerFiles.Find(it.Path, shared),
                Versions = Versions(it),
                TrailerLinks = YouTubeLinks(it)
            });
        }

        return list.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Year).ToList();
    }

    public MovieEntry? Get(PluginConfiguration cfg, string id, bool rescanFiles = true)
    {
        var m = All(cfg).FirstOrDefault(x => x.Id == id);
        if (m != null && rescanFiles)
        {
            m.Trailers.Clear();
            m.Trailers.AddRange(TrailerFiles.Find(m.Path, m.Shared));
            Refresh(new List<MovieEntry> { m });
        }

        return m;
    }

    /// <summary>Other files of the same movie (alternate versions such as "Video - 4K.mkv").</summary>
    private static string[] Versions(BaseItem item)
    {
        try
        {
            if (item is Video v && v.LocalAlternateVersions != null) return v.LocalAlternateVersions.Where(p => !string.IsNullOrEmpty(p)).ToArray();
        }
        catch { }

        return Array.Empty<string>();
    }

    /// <summary>YouTube trailer links from the movie's metadata (filled in by metadata providers such as TMDb).</summary>
    public static string[] YouTubeLinks(BaseItem item)
    {
        try
        {
            return (item.RemoteTrailers ?? Array.Empty<MediaUrl>())
                .Select(u => u?.Url ?? string.Empty)
                .Where(u => u.Contains("youtube.com/", StringComparison.OrdinalIgnoreCase) || u.Contains("youtu.be/", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }
}
