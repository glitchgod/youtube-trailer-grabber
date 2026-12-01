using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTubeTrailerGrabber.Services;

public class HeldEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string MovieId { get; set; } = string.Empty;
    public string MovieName { get; set; } = string.Empty;
    public string OriginalPath { get; set; } = string.Empty;
    public string HeldPath { get; set; } = string.Empty;
    public long Size { get; set; }
    public DateTime Held { get; set; } = DateTime.Now;
    public DateTime Expires { get; set; }
    public string Reason { get; set; } = string.Empty;

    /// <summary>true when this plugin had saved the trailer (restoring it records it as the plugin's again).</summary>
    public bool WasOurs { get; set; }
}

/// <summary>
/// Replaced or removed trailers are never deleted straight away: they are moved (same drive, so it is an instant rename) into a hidden
/// ".ytg-held" folder in the movie's folder, renamed to end in ".held", with ".ignore" files so Jellyfin never lists them.
/// They can be restored until they expire. Index kept in held.json.
/// </summary>
public class HoldStore
{
    public const string FolderName = ".ytg-held";
    public const string Suffix = ".held";

    private readonly string _file;
    private readonly ILogger<HoldStore> _log;
    private readonly object _lock = new();
    private List<HeldEntry> _entries = new();
    private DateTime _lastPurge = DateTime.MinValue;

    public HoldStore(DataStore data, ILogger<HoldStore> log)
    {
        _log = log;
        _file = Path.Combine(data.DataDir, "held.json");
        try
        {
            if (File.Exists(_file)) _entries = JsonSerializer.Deserialize<List<HeldEntry>>(File.ReadAllText(_file)) ?? new();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not read held index; starting empty (backup kept)");
            try { File.Copy(_file, _file + ".bad", true); } catch { }
        }

        Recover();
    }

    /// <summary>
    /// An entry is written before its file moves. After a crash, an entry whose held file never appeared (the original is still in
    /// place) is dropped, so the index always matches the disk.
    /// </summary>
    private void Recover()
    {
        lock (_lock)
        {
            var stale = _entries.Where(e => !File.Exists(e.HeldPath) && File.Exists(e.OriginalPath)).ToList();
            foreach (var e in stale) _entries.Remove(e);
            if (stale.Count > 0) SaveQuiet();
        }
    }

    public static void MarkIgnored(string? dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        var ignore = Path.Combine(dir, ".ignore");
        if (!File.Exists(ignore)) File.WriteAllText(ignore, string.Empty);
    }

    private void Save()
    {
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_entries));
        File.Move(tmp, _file, true);
    }

    private void SaveQuiet()
    {
        try { Save(); } catch (Exception ex) { _log.LogWarning(ex, "Could not save held index"); }
    }

    /// <summary>Moves a trailer into the movie folder's hidden holding folder and records it.</summary>
    public HeldEntry Hold(string trailerPath, string movieDir, string movieId, string movieName, int days, string reason, bool wasOurs)
    {
        var root = Path.Combine(movieDir, FolderName);
        Directory.CreateDirectory(root);
        MarkIgnored(root);
        var e = new HeldEntry
        {
            MovieId = movieId,
            MovieName = movieName,
            OriginalPath = trailerPath,
            Size = new FileInfo(trailerPath).Length,
            Expires = DateTime.Now.AddDays(Math.Max(1, days)),
            Reason = reason,
            WasOurs = wasOurs
        };
        var folder = Path.Combine(root, e.Id);
        Directory.CreateDirectory(folder);
        MarkIgnored(folder);
        e.HeldPath = Path.Combine(folder, Path.GetFileName(trailerPath) + Suffix);

        lock (_lock)
        {
            _entries.Add(e);
            Save(); // journal first
            try
            {
                File.Move(trailerPath, e.HeldPath);
                var from = Path.GetDirectoryName(trailerPath);
                if (from != null && string.Equals(Path.GetFileName(from), "trailers", StringComparison.OrdinalIgnoreCase) && !Directory.EnumerateFileSystemEntries(from).Any())
                {
                    try { Directory.Delete(from); } catch { } // an empty trailers folder left behind; Restore recreates it
                }
            }
            catch
            {
                _entries.Remove(e);
                SaveQuiet();
                TryRemoveFolder(folder);
                throw;
            }
        }

        return e;
    }

    public List<HeldEntry> List()
    {
        lock (_lock) return _entries.OrderBy(e => e.Expires).ToList();
    }

    public HeldEntry? Find(string id)
    {
        lock (_lock) return _entries.FirstOrDefault(e => e.Id == id);
    }

    public long TotalBytes()
    {
        lock (_lock) return _entries.Sum(e => e.Size);
    }

    /// <summary>Deletes expired held trailers (at most once a minute unless forced). Returns the removed entries.</summary>
    public List<HeldEntry> Purge(bool force = false)
    {
        lock (_lock)
        {
            if (!force && DateTime.Now - _lastPurge < TimeSpan.FromMinutes(1)) return new List<HeldEntry>();
            _lastPurge = DateTime.Now;
            var due = _entries.Where(e => e.Expires <= DateTime.Now).ToList();
            foreach (var e in due) DeleteFiles(e);
            if (due.Count > 0) SaveQuiet();
            return due;
        }
    }

    public HeldEntry? DeleteNow(string id)
    {
        lock (_lock)
        {
            var e = _entries.FirstOrDefault(x => x.Id == id);
            if (e == null) return null;
            DeleteFiles(e);
            SaveQuiet();
            return e;
        }
    }

    private void DeleteFiles(HeldEntry e)
    {
        try
        {
            if (File.Exists(e.HeldPath)) File.Delete(e.HeldPath);
            TryRemoveFolder(Path.GetDirectoryName(e.HeldPath));
        }
        catch (Exception ex) { _log.LogWarning(ex, "Could not delete held trailer {Path}", e.HeldPath); }
        _entries.Remove(e);
    }

    /// <summary>Removes a holding folder once only ".ignore" is left in it, and the top ".ytg-held" folder when it is empty too.</summary>
    private static void TryRemoveFolder(string? dir)
    {
        for (var i = 0; i < 2 && !string.IsNullOrEmpty(dir) && Directory.Exists(dir); i++)
        {
            var ignore = Path.Combine(dir, ".ignore");
            if (!Directory.EnumerateFileSystemEntries(dir).All(f => f == ignore)) return;
            Directory.Delete(dir, true);
            dir = Path.GetDirectoryName(dir);
            if (dir == null || Path.GetFileName(dir) != FolderName) return;
        }
    }

    /// <summary>Puts a held trailer back where it was (with a "(2)" style name if that name is taken). Returns the restored path.</summary>
    public string? Restore(string id)
    {
        lock (_lock)
        {
            var e = _entries.FirstOrDefault(x => x.Id == id);
            if (e == null || !File.Exists(e.HeldPath)) return null;
            var dir = Path.GetDirectoryName(e.OriginalPath)!;
            Directory.CreateDirectory(dir);
            var target = TrailerFiles.Unique(e.OriginalPath);
            File.Move(e.HeldPath, target);
            TryRemoveFolder(Path.GetDirectoryName(e.HeldPath));
            _entries.Remove(e);
            SaveQuiet();
            return target;
        }
    }
}
