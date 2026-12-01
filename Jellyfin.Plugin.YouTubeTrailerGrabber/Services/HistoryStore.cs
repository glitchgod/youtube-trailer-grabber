using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTubeTrailerGrabber.Services;

public class HistoryEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime Time { get; set; } = DateTime.Now;
    public string MovieId { get; set; } = string.Empty;
    public string Movie { get; set; } = string.Empty;

    /// <summary>Grabbed | Replaced | NoMatch | Failed | Skipped | Held | Restored | Deleted | Blocked | Cleanup</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>Why it happened, in a plain sentence.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>File name involved (no folders).</summary>
    public string File { get; set; } = string.Empty;

    public string VideoId { get; set; } = string.Empty;
    public string VideoTitle { get; set; } = string.Empty;
    public long Bytes { get; set; }

    /// <summary>auto | manual | tools</summary>
    public string Source { get; set; } = "auto";
}

/// <summary>Every action with its reason, newest first, capped. Persisted as history.json.</summary>
public class HistoryStore
{
    private const int Keep = 2000;
    private readonly string _file;
    private readonly ILogger<HistoryStore> _log;
    private readonly object _lock = new();
    private List<HistoryEntry> _entries = new();

    public HistoryStore(DataStore data, ILogger<HistoryStore> log)
    {
        _log = log;
        _file = Path.Combine(data.DataDir, "history.json");
        try
        {
            if (System.IO.File.Exists(_file)) _entries = JsonSerializer.Deserialize<List<HistoryEntry>>(System.IO.File.ReadAllText(_file)) ?? new();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not read history file, starting empty");
            _entries = new();
        }
    }

    public void Add(HistoryEntry e)
    {
        lock (_lock)
        {
            _entries.Insert(0, e);
            if (_entries.Count > Keep) _entries.RemoveRange(Keep, _entries.Count - Keep);
            Save();
        }
    }

    public List<HistoryEntry> List(int limit, string? action, string? movieId)
    {
        lock (_lock)
        {
            IEnumerable<HistoryEntry> q = _entries;
            if (!string.IsNullOrEmpty(action)) q = q.Where(e => e.Action == action);
            if (!string.IsNullOrEmpty(movieId)) q = q.Where(e => e.MovieId == movieId);
            return q.Take(limit).ToList();
        }
    }

    public Dictionary<string, int> Counts()
    {
        lock (_lock) return _entries.GroupBy(e => e.Action).ToDictionary(g => g.Key, g => g.Count());
    }

    public void Clear()
    {
        lock (_lock) { _entries.Clear(); Save(); }
    }

    private void Save()
    {
        try
        {
            var tmp = _file + ".tmp";
            System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(_entries));
            System.IO.File.Move(tmp, _file, true);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not save history");
        }
    }
}
