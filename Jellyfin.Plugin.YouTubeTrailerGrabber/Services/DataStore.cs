using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTubeTrailerGrabber.Services;

/// <summary>A trailer this plugin saved.</summary>
public class GrabRecord
{
    public string MovieId { get; set; } = string.Empty;
    public string MovieName { get; set; } = string.Empty;
    public string TrailerPath { get; set; } = string.Empty;
    public string VideoId { get; set; } = string.Empty;
    public string VideoTitle { get; set; } = string.Empty;
    public long Size { get; set; }
    public DateTime Time { get; set; } = DateTime.Now;
}

/// <summary>Why a movie has no trailer yet and when it may be tried again automatically.</summary>
public class FailRecord
{
    public int Count { get; set; }
    public DateTime LastTry { get; set; }
    public DateTime NextTry { get; set; }
    public string Reason { get; set; } = string.Empty;

    /// <summary>NoMatch | Failed</summary>
    public string Kind { get; set; } = "Failed";

    /// <summary>The closest video that was found (or the one that failed), so it can be used with one click.</summary>
    public string BestUrl { get; set; } = string.Empty;
    public string BestTitle { get; set; } = string.Empty;
}

/// <summary>
/// Plugin state (state.json in the plugin's data folder): trailers saved by the plugin, failures, skipped movies,
/// temporary download folders in use (so a crash can be cleaned up) and schedule bookkeeping.
/// </summary>
public class DataStore
{
    private readonly string _file;
    private readonly ILogger<DataStore> _log;
    private readonly object _lock = new();
    private StateData _data = new();

    public DataStore(IApplicationPaths paths, ILogger<DataStore> log)
    {
        _log = log;
        DataDir = Path.Combine(paths.DataPath, "plugins", "YouTubeTrailerGrabber");
        Directory.CreateDirectory(DataDir);
        _file = Path.Combine(DataDir, "state.json");
        Load();
    }

    public string DataDir { get; }

    public class StateData
    {
        public Dictionary<string, GrabRecord> Grabbed { get; set; } = new();
        public Dictionary<string, FailRecord> Failures { get; set; } = new();
        public HashSet<string> Skipped { get; set; } = new();
        public HashSet<string> ActiveTemps { get; set; } = new(StringComparer.Ordinal);
        public DateTime? LastRun { get; set; }
        public DateTime? BlockedUntil { get; set; }
        public int BlockStrikes { get; set; }
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_file)) _data = JsonSerializer.Deserialize<StateData>(File.ReadAllText(_file)) ?? new StateData();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not read state file, starting empty (a backup is kept)");
            try { File.Copy(_file, _file + ".bad", true); } catch { }
            _data = new StateData();
        }

        // Older or hand-edited files may lose the comparers; rebuild them.
        _data.ActiveTemps = new HashSet<string>(_data.ActiveTemps ?? new HashSet<string>(), StringComparer.Ordinal);
        _data.Skipped ??= new HashSet<string>();
        _data.Grabbed ??= new Dictionary<string, GrabRecord>();
        _data.Failures ??= new Dictionary<string, FailRecord>();
    }

    private void Save()
    {
        try
        {
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_data));
            File.Move(tmp, _file, true);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not save state");
        }
    }

    private T Locked<T>(Func<StateData, T> f, bool save = false)
    {
        lock (_lock)
        {
            var r = f(_data);
            if (save) Save();
            return r;
        }
    }

    private void Locked(Action<StateData> f) => Locked(d => { f(d); return 0; }, true);

    // ---- grabbed ----
    public GrabRecord? GetGrab(string movieId) => Locked(d => d.Grabbed.TryGetValue(movieId, out var g) ? g : null);

    public Dictionary<string, GrabRecord> AllGrabs() => Locked(d => new Dictionary<string, GrabRecord>(d.Grabbed));

    public void SetGrab(GrabRecord g) => Locked(d => { d.Grabbed[g.MovieId] = g; d.Failures.Remove(g.MovieId); });

    public void RemoveGrab(string movieId) => Locked(d => { d.Grabbed.Remove(movieId); });

    public int GrabCount() => Locked(d => d.Grabbed.Count);

    // ---- failures ----
    public FailRecord? GetFail(string movieId) => Locked(d => d.Failures.TryGetValue(movieId, out var f) ? f : null);

    public Dictionary<string, FailRecord> AllFails() => Locked(d => new Dictionary<string, FailRecord>(d.Failures));

    public void AddFail(string movieId, string kind, string reason, TimeSpan retryAfter, string? bestUrl = null, string? bestTitle = null) => Locked(d =>
    {
        if (!d.Failures.TryGetValue(movieId, out var f)) d.Failures[movieId] = f = new FailRecord();
        f.Count++;
        f.Kind = kind;
        f.Reason = reason;
        f.LastTry = DateTime.Now;
        f.NextTry = DateTime.Now + retryAfter;
        f.BestUrl = bestUrl ?? string.Empty;
        f.BestTitle = bestTitle ?? string.Empty;
    });

    public void ClearFail(string movieId) => Locked(d => { d.Failures.Remove(movieId); });

    public int ClearAllFails() => Locked(d => { var n = d.Failures.Count; d.Failures.Clear(); return n; }, true);

    // ---- skipped ----
    public bool IsSkipped(string movieId) => Locked(d => d.Skipped.Contains(movieId));

    public HashSet<string> AllSkipped() => Locked(d => new HashSet<string>(d.Skipped));

    public void SetSkipped(string movieId, bool skip) => Locked(d => { if (skip) d.Skipped.Add(movieId); else d.Skipped.Remove(movieId); });

    // ---- temp folders ----
    public void AddTemp(string dir) => Locked(d => { d.ActiveTemps.Add(dir); });

    public void RemoveTemp(string dir) => Locked(d => { d.ActiveTemps.Remove(dir); });

    public List<string> Temps() => Locked(d => d.ActiveTemps.ToList());

    // ---- schedule ----
    public DateTime? LastRun => Locked(d => d.LastRun);

    public void SetLastRun(DateTime t) => Locked(d => { d.LastRun = t; });

    public DateTime? BlockedUntil => Locked(d => d.BlockedUntil);

    /// <summary>YouTube pushed back: wait 6 hours, doubling each time it happens again (at most 48 hours).</summary>
    public DateTime Block() => Locked(d =>
    {
        d.BlockStrikes = Math.Min(d.BlockStrikes + 1, 4);
        var hours = Math.Min(48, 6 * (1 << (d.BlockStrikes - 1)));
        d.BlockedUntil = DateTime.Now.AddHours(hours);
        return d.BlockedUntil.Value;
    }, true);

    /// <summary>A trailer came down fine: YouTube is happy again.</summary>
    public void Unblock(bool resetStrikes) => Locked(d =>
    {
        d.BlockedUntil = null;
        if (resetStrikes) d.BlockStrikes = 0;
    });
}
