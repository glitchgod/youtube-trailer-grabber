using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.YouTubeTrailerGrabber.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTubeTrailerGrabber.Services;

public sealed class GrabRequest
{
    public string MovieId { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string? Url { get; init; }
    public bool Replace { get; init; }
    public string Source { get; init; } = "manual";
}

public enum Outcome { Grabbed, NoMatch, Failed, Skipped, Blocked, Cancelled, Deferred }

/// <summary>What the page shows on the Status tab.</summary>
public sealed class StatusSnapshot
{
    /// <summary>Idle | Running | Waiting | Watching | Blocked</summary>
    public string State { get; set; } = "Idle";
    public string Movie { get; set; } = string.Empty;
    public string MovieId { get; set; } = string.Empty;
    public string Phase { get; set; } = string.Empty;
    public double Percent { get; set; } = -1;
    public string Speed { get; set; } = string.Empty;
    public string Eta { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public int PassDone { get; set; }
    public int PassTotal { get; set; }
    public bool InPass { get; set; }
    public DateTime? WaitUntil { get; set; }
    public DateTime? NextRun { get; set; }
    public DateTime? LastRun { get; set; }
    public DateTime? BlockedUntil { get; set; }
    public List<string> Queue { get; set; } = new();

    /// <summary>The YouTube link being grabbed right now, and that video's title.</summary>
    public string Url { get; set; } = string.Empty;
    public string VideoTitle { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
}

/// <summary>A row of the Queue on the Status tab.</summary>
public sealed class QueueRow
{
    public string Id { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;

    /// <summary>The link the user picked; empty means it is found when its turn comes.</summary>
    public string Url { get; init; } = string.Empty;

    /// <summary>The trailer link from the movie's metadata, tried first when no link was picked.</summary>
    public string MetaLink { get; init; } = string.Empty;
    public bool Replace { get; init; }
    public string Source { get; init; } = string.Empty;
}

public sealed class QueueView
{
    public StatusSnapshot Current { get; init; } = new();
    public List<QueueRow> Items { get; init; } = new();
    public bool AutoActive { get; init; }
    public int AutoDone { get; init; }
    public int AutoTotal { get; init; }
    public List<QueueRow> AutoNext { get; init; } = new();
}

/// <summary>
/// The background worker: runs the schedule, works through Grab requests from the page one at a time, and does the actual
/// search → download → check → save for each movie. Cleans up after a crash at start-up.
/// </summary>
public class GrabService : BackgroundService
{
    private readonly DataStore _data;
    private readonly HistoryStore _history;
    private readonly HoldStore _hold;
    private readonly MovieIndex _index;
    private readonly YtDlp _yt;
    private readonly ToolLocator _tools;
    private readonly ILibraryManager _library;
    private readonly PlaybackWatcher _watch;
    private readonly ILogger<GrabService> _log;

    private readonly object _lock = new();
    private readonly List<GrabRequest> _queue = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly StatusSnapshot _status = new();
    private readonly DateTime _started = DateTime.Now;
    private CancellationTokenSource? _work;
    private CancellationTokenSource? _item;
    private bool _stopPass;
    private List<MovieEntry> _passTodo = new();
    private bool _runRequested;
    private bool _scanNeeded;

    public GrabService(DataStore data, HistoryStore history, HoldStore hold, MovieIndex index, YtDlp yt, ToolLocator tools, ILibraryManager library, PlaybackWatcher watch, ILogger<GrabService> log)
    {
        _data = data;
        _history = history;
        _hold = hold;
        _index = index;
        _yt = yt;
        _tools = tools;
        _library = library;
        _watch = watch;
        _log = log;
    }

    private static PluginConfiguration Cfg => Plugin.Instance!.Configuration;

    // ------------------------------------------------------------------ page actions

    public int Enqueue(IEnumerable<(string Id, string Label)> movies, string? url, bool replace, string source)
    {
        var n = 0;
        lock (_lock)
        {
            foreach (var (id, label) in movies)
            {
                if (_queue.Any(q => q.MovieId == id) || _status.MovieId == id) continue;
                _queue.Add(new GrabRequest { MovieId = id, Label = label, Url = url, Replace = replace, Source = source });
                n++;
            }
        }

        Wake();
        return n;
    }

    public void RunNow()
    {
        lock (_lock) _runRequested = true;
        Wake();
    }

    /// <summary>Stops the current download, the current run and everything waiting.</summary>
    public int Stop()
    {
        int n;
        lock (_lock)
        {
            n = _queue.Count;
            _queue.Clear();
            _runRequested = false;
            try { _work?.Cancel(); } catch { }
        }

        Wake();
        return n;
    }

    public bool IsBusyWith(string movieId)
    {
        lock (_lock) return _status.MovieId == movieId || _queue.Any(q => q.MovieId == movieId);
    }

    public StatusSnapshot Snapshot()
    {
        var cfg = Cfg;
        lock (_lock)
        {
            return new StatusSnapshot
            {
                State = _status.State == "Idle" && _data.BlockedUntil > DateTime.Now ? "Blocked" : _status.State,
                Movie = _status.Movie,
                MovieId = _status.MovieId,
                Phase = _status.Phase,
                Percent = _status.Percent,
                Speed = _status.Speed,
                Eta = _status.Eta,
                Message = _status.Message,
                PassDone = _status.PassDone,
                PassTotal = _status.PassTotal,
                InPass = _status.InPass,
                WaitUntil = _status.WaitUntil,
                NextRun = NextRun(cfg),
                LastRun = _data.LastRun,
                BlockedUntil = _data.BlockedUntil > DateTime.Now ? _data.BlockedUntil : null,
                Queue = _queue.Select(q => q.Label + (q.Replace ? " (replace)" : string.Empty)).ToList(),
                Url = _status.Url,
                VideoTitle = _status.VideoTitle,
                Source = _status.Source
            };
        }
    }

    public QueueView Queue()
    {
        var snap = Snapshot();
        var cfg = Cfg;
        var all = _index.All(cfg).ToDictionary(m => m.Id);
        string Meta(string id) => all.TryGetValue(id, out var m) && m.TrailerLinks.Length > 0 && cfg.UseJellyfinLinks ? m.TrailerLinks[0] : string.Empty;
        lock (_lock)
        {
            var passLeft = _status.InPass ? _passTodo.Skip(_status.PassDone).Where(m => m.Id != _status.MovieId).ToList() : new List<MovieEntry>();
            return new QueueView
            {
                Current = snap,
                Items = _queue.Select(q => new QueueRow { Id = q.MovieId, Label = q.Label, Url = q.Url ?? string.Empty, MetaLink = Meta(q.MovieId), Replace = q.Replace, Source = q.Source }).ToList(),
                AutoActive = _status.InPass,
                AutoDone = _status.PassDone,
                AutoTotal = _status.PassTotal,
                AutoNext = passLeft.Take(25).Select(m => new QueueRow { Id = m.Id, Label = m.Label, MetaLink = m.TrailerLinks.Length > 0 && cfg.UseJellyfinLinks ? m.TrailerLinks[0] : string.Empty, Source = "auto" }).ToList()
            };
        }
    }

    /// <summary>Moves a waiting Grab to the top, up or down.</summary>
    public bool Move(string id, string to)
    {
        lock (_lock)
        {
            var i = _queue.FindIndex(q => q.MovieId == id);
            if (i < 0) return false;
            var r = _queue[i];
            var j = to switch { "top" => 0, "up" => Math.Max(0, i - 1), "down" => Math.Min(_queue.Count - 1, i + 1), _ => i };
            _queue.RemoveAt(i);
            _queue.Insert(j, r);
            return true;
        }
    }

    /// <summary>Removes waiting Grabs; a listed movie that is downloading right now is stopped. Returns how many were removed or stopped.</summary>
    public int Remove(IEnumerable<string> ids)
    {
        var set = new HashSet<string>(ids);
        lock (_lock)
        {
            var n = _queue.RemoveAll(q => set.Contains(q.MovieId));
            if (set.Contains(_status.MovieId))
            {
                try { _item?.Cancel(); } catch { }
                n++;
            }

            return n;
        }
    }

    /// <summary>Ends the automatic run after stopping its current trailer; Grabs waiting in the queue still run.</summary>
    public bool StopAutomatic()
    {
        lock (_lock)
        {
            if (!_status.InPass) return false;
            _stopPass = true;
            if (_status.Source == "auto") { try { _item?.Cancel(); } catch { } }
        }

        Wake();
        return true;
    }

    private void Wake()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    private void Set(Action<StatusSnapshot> f)
    {
        lock (_lock) f(_status);
    }

    // ------------------------------------------------------------------ schedule

    public DateTime? NextRun(PluginConfiguration cfg)
    {
        if (!cfg.Enabled || cfg.IntervalHours <= 0) return null;
        var last = _data.LastRun ?? _started.AddHours(-cfg.IntervalHours).AddMinutes(3);
        var next = last.AddHours(cfg.IntervalHours);
        var blocked = _data.BlockedUntil;
        if (blocked > next) next = blocked.Value;
        return ScheduleEvaluator.NextAllowed(next, cfg);
    }

    // ------------------------------------------------------------------ main loop

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        try { Recover(); } catch (Exception ex) { _log.LogError(ex, "Start-up clean-up failed"); }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                PurgeHeld();
                bool run;
                lock (_lock)
                {
                    run = _runRequested;
                    _runRequested = false;
                }

                if (HasQueue()) await WithWork(ct => ProcessQueue(ct), stoppingToken).ConfigureAwait(false);
                else if (run) await WithWork(ct => RunPass(true, ct), stoppingToken).ConfigureAwait(false);
                else if (NextRun(Cfg) is { } next && next <= DateTime.Now) await WithWork(ct => RunPass(false, ct), stoppingToken).ConfigureAwait(false);

                if (_scanNeeded && !HasQueue())
                {
                    _scanNeeded = false;
                    try { _library.QueueLibraryScan(); } catch (Exception ex) { _log.LogWarning(ex, "Library scan request failed"); }
                }
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                // Stop was pressed
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Trailer worker error");
                Set(s => s.Message = "Error: " + ex.Message);
            }

            Set(s =>
            {
                s.State = "Idle";
                s.Movie = s.MovieId = s.Phase = s.Speed = s.Eta = string.Empty;
                s.Percent = -1;
                s.InPass = false;
                s.WaitUntil = null;
            });

            if (HasQueue()) continue;
            try { await _wake.WaitAsync(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task WithWork(Func<CancellationToken, Task> f, CancellationToken stopping)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        lock (_lock) _work = cts;
        try
        {
            await f(cts.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock) _work = null;
        }
    }

    private bool HasQueue()
    {
        lock (_lock) return _queue.Count > 0;
    }

    private GrabRequest? Dequeue()
    {
        lock (_lock)
        {
            if (_queue.Count == 0) return null;
            var r = _queue[0];
            _queue.RemoveAt(0);
            return r;
        }
    }

    private async Task Pause(int seconds, CancellationToken ct)
    {
        if (seconds <= 0) return;
        Set(s =>
        {
            s.State = "Waiting";
            s.Phase = "Waiting before the next trailer";
            s.WaitUntil = DateTime.Now.AddSeconds(seconds);
            s.Percent = -1;
        });
        await Task.Delay(TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(false);
        Set(s => { s.WaitUntil = null; s.State = "Running"; });
    }

    /// <summary>
    /// Waits while someone is watching (when that setting is on). Returns false when <paramref name="giveUp"/> says to stop waiting
    /// (for example the time window closed).
    /// </summary>
    private async Task<bool> WaitForViewers(CancellationToken ct, Func<bool> giveUp)
    {
        if (!Cfg.PauseWhileStreaming || !_watch.IsAnyoneWatching(Cfg)) return true;
        _log.LogInformation("Someone is watching; downloads wait");
        Set(s =>
        {
            s.State = "Watching";
            s.Phase = "Someone is watching in Jellyfin; downloads continue when they stop";
            s.Percent = -1;
            s.WaitUntil = null;
        });
        while (Cfg.PauseWhileStreaming && _watch.IsAnyoneWatching(Cfg))
        {
            if (giveUp()) return false;
            await _watch.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        }

        Set(s => { s.State = "Running"; s.Phase = string.Empty; });
        return true;
    }

    private void Requeue(GrabRequest req)
    {
        lock (_lock)
        {
            if (!_queue.Any(q => q.MovieId == req.MovieId)) _queue.Insert(0, req);
        }
    }

    private async Task ProcessQueue(CancellationToken ct)
    {
        var first = true;
        while (!ct.IsCancellationRequested)
        {
            var req = Dequeue();
            if (req == null) return;
            if (!first) await Pause(Cfg.EffectiveSpeed().DelaySeconds, ct).ConfigureAwait(false);
            first = false;
            await WaitForViewers(ct, () => false).ConfigureAwait(false);
            var cfg = Cfg;
            var m = _index.Get(cfg, req.MovieId);
            if (m == null)
            {
                _history.Add(new HistoryEntry { MovieId = req.MovieId, Movie = req.Label, Action = "Failed", Source = req.Source, Reason = "The movie is no longer in the libraries this plugin works on." });
                continue;
            }

            if (await GrabOne(m, req.Url, req.Replace, req.Source, ct).ConfigureAwait(false) == Outcome.Deferred)
            {
                Requeue(req);
                first = true; // redo it straight after the viewer stops, without the usual wait
            }
        }
    }

    private async Task RunPass(bool force, CancellationToken ct)
    {
        var cfg = Cfg;
        if (!force && _data.BlockedUntil > DateTime.Now) return;
        var plan = cfg.EffectiveSpeed();
        var now = DateTime.Now;
        var todo = _index.All(cfg, fresh: true)
            .Where(m => m.Status == "missing" || (m.Status == "failed" && (m.NextTry == null || m.NextTry <= now)))
            .OrderByDescending(m => m.Added)
            .Take(plan.MaxPerRun)
            .ToList();

        lock (_lock)
        {
            _passTodo = todo;
            _stopPass = false;
        }

        Set(s =>
        {
            s.InPass = true;
            s.PassDone = 0;
            s.PassTotal = todo.Count;
            s.Message = todo.Count == 0 ? "Every movie already has a trailer, is skipped or waits for its retry date." : string.Empty;
        });
        _log.LogInformation("Trailer run started: {Count} movies", todo.Count);

        try
        {
            for (var i = 0; i < todo.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (HasQueue()) await ProcessQueue(ct).ConfigureAwait(false);
                if (_stopPass)
                {
                    Set(s => s.Message = "You stopped the automatic run; the rest waits for the next run.");
                    break;
                }

                if (!force && !ScheduleEvaluator.IsAllowed(DateTime.Now, Cfg))
                {
                    Set(s => s.Message = "The time window ended; the rest waits for the next run.");
                    break;
                }

                if (!await WaitForViewers(ct, () => !force && !ScheduleEvaluator.IsAllowed(DateTime.Now, Cfg)).ConfigureAwait(false))
                {
                    Set(s => s.Message = "The time window ended while someone was watching; the rest waits for the next run.");
                    break;
                }

                Func<string?> windowEnd = () => !force && !Cfg.FinishCurrentAfterWindow && !ScheduleEvaluator.IsAllowed(DateTime.Now, Cfg) ? "window" : null;
                var outcome = await GrabOne(todo[i], null, false, "auto", ct, windowEnd).ConfigureAwait(false);
                if (outcome == Outcome.Deferred)
                {
                    if (!force && !ScheduleEvaluator.IsAllowed(DateTime.Now, Cfg)) break;
                    i--; // someone started watching: redo this movie once they stop
                    continue;
                }

                var done = i + 1;
                Set(s => s.PassDone = done);
                if (outcome == Outcome.Blocked || outcome == Outcome.Cancelled || _stopPass) break;
                if (outcome != Outcome.Skipped && i < todo.Count - 1) await Pause(plan.DelaySeconds, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _data.SetLastRun(DateTime.Now);
        }
    }

    // ------------------------------------------------------------------ one movie

    private void Current(MovieEntry m, string phase) => Set(s =>
    {
        s.State = "Running";
        s.Movie = m.Label;
        s.MovieId = m.Id;
        s.Phase = phase;
        s.Percent = -1;
        s.Speed = s.Eta = string.Empty;
    });

    private Outcome Fail(MovieEntry m, string source, string kind, string reason, TimeSpan retry, Candidate? c = null)
    {
        _data.AddFail(m.Id, kind, reason, retry, c?.Url, c?.Title);
        _history.Add(new HistoryEntry { MovieId = m.Id, Movie = m.Label, Action = kind, Source = source, Reason = reason, VideoId = c?.Id ?? string.Empty, VideoTitle = c?.Title ?? string.Empty });
        return kind == "NoMatch" ? Outcome.NoMatch : Outcome.Failed;
    }

    private Outcome Blocked(MovieEntry m, string source, string detail)
    {
        var until = _data.Block();
        var reason = $"YouTube asked to slow down or to confirm you're not a bot, so automatic grabbing pauses until {until:g}. {detail}".Trim();
        _history.Add(new HistoryEntry { MovieId = m.Id, Movie = m.Label, Action = "Blocked", Source = source, Reason = reason });
        _log.LogWarning("YouTube pushed back; pausing until {Until}", until);
        Set(s => s.Message = reason);
        return Outcome.Blocked;
    }

    private TimeSpan ErrorRetry(MovieEntry m)
    {
        var count = (_data.GetFail(m.Id)?.Count ?? 0) + 1;
        return TimeSpan.FromDays(Math.Min(Cfg.RetryDays <= 0 ? 30 : Cfg.RetryDays, count));
    }

    public async Task<Outcome> GrabOne(MovieEntry m, string? url, bool replace, string source, CancellationToken ct, Func<string?>? interrupt = null)
    {
        using var item = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_lock)
        {
            _item = item;
            _status.Source = source;
            _status.Url = url ?? string.Empty;
            _status.VideoTitle = string.Empty;
        }

        try
        {
            var outcome = await GrabOneInner(m, url, replace, source, item.Token, interrupt).ConfigureAwait(false);
            if (outcome == Outcome.Cancelled && !ct.IsCancellationRequested)
            {
                _history.Add(new HistoryEntry { MovieId = m.Id, Movie = m.Label, Action = "Skipped", Source = "manual", Reason = "You stopped it from the queue." });
                return Outcome.Skipped;
            }

            return outcome;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _history.Add(new HistoryEntry { MovieId = m.Id, Movie = m.Label, Action = "Skipped", Source = "manual", Reason = "You stopped it from the queue." });
            return Outcome.Skipped;
        }
        finally
        {
            lock (_lock) { if (_item == item) _item = null; }
            Set(s =>
            {
                if (s.MovieId != m.Id) return;
                s.Movie = s.MovieId = s.Phase = s.Speed = s.Eta = s.Url = s.VideoTitle = s.Source = string.Empty;
                s.Percent = -1;
            });
        }
    }

    private async Task<Outcome> GrabOneInner(MovieEntry m, string? url, bool replace, string source, CancellationToken ct, Func<string?>? interrupt)
    {
        var cfg = Cfg;
        var retry = TimeSpan.FromDays(Math.Max(1, cfg.RetryDays));
        Current(m, "Checking");

        if (!File.Exists(m.Path)) return Fail(m, source, "Failed", "The movie file can't be found, so there is no folder to save into.", retry);
        var existing = TrailerFiles.Find(m.Path, m.Shared);
        if (existing.Count > 0 && !replace)
        {
            _history.Add(new HistoryEntry { MovieId = m.Id, Movie = m.Label, Action = "Skipped", Source = source, Reason = "It already has a trailer.", File = Path.GetFileName(existing[0]) });
            m.Trailers.Clear();
            m.Trailers.AddRange(existing);
            return Outcome.Skipped;
        }

        try
        {
            var free = new DriveInfo(m.Dir).AvailableFreeSpace;
            if (free < Math.Max(100, cfg.MinFreeMb) * 1024L * 1024L)
                return Fail(m, source, "Failed", $"Only {free / 1024 / 1024} MB free on the movie's drive (minimum {cfg.MinFreeMb} MB).", TimeSpan.FromDays(1));
        }
        catch
        {
            // free space unknown: carry on
        }

        // ---- find the video
        Candidate? pick;
        var considered = new List<Candidate>();
        if (!string.IsNullOrWhiteSpace(url))
        {
            Current(m, "Reading the video you picked");
            var (info, err, blocked) = await _yt.Info(cfg, url, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (blocked) return Blocked(m, source, err ?? string.Empty);
            if (info == null) return Fail(m, source, "Failed", "The video you picked can't be read: " + err, retry);
            info.FromUser = true;
            TrailerMatcher.Score(info, m.Name, m.Year, cfg);
            pick = info;
        }
        else
        {
            var found = await FindBest(m, cfg, considered, p => Current(m, p), ct).ConfigureAwait(false);
            if (found.Blocked) return Blocked(m, source, found.Error ?? string.Empty);
            if (found.Error != null && considered.Count == 0) return Fail(m, source, "Failed", "The YouTube search failed: " + found.Error, ErrorRetry(m));
            pick = found.Pick;
            if (pick == null)
            {
                var best = considered.OrderByDescending(c => c.Rejected.Length == 0).ThenByDescending(c => c.Score).FirstOrDefault();
                var why = best == null
                    ? "The search found nothing."
                    : best.Rejected.Length > 0
                        ? $"No good match among {considered.Count} videos; the closest, \"{best.Title}\", was left out because {best.Rejected}."
                        : $"No good match among {considered.Count} videos; the best, \"{best.Title}\", scored {best.Score} and needs {cfg.MinScore()}.";
                return Fail(m, source, "NoMatch", why + " Tried again in " + cfg.RetryDays + " days, or use Pick video on the Movies tab.", retry, best);
            }
        }

        Set(s =>
        {
            s.Url = pick.Url;
            s.VideoTitle = pick.Title;
        });

        // ---- download into a temporary folder on the same drive (so saving is an instant rename, and nothing lands on the system disk)
        var tmpRoot = Path.Combine(m.Dir, TrailerFiles.TempFolderName);
        var tmp = Path.Combine(tmpRoot, Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmp);
            HoldStore.MarkIgnored(tmpRoot);
            HoldStore.MarkIgnored(tmp);
        }
        catch (Exception ex)
        {
            return Fail(m, source, "Failed", "Can't write in the movie's folder (check that the Jellyfin user may write there): " + ex.Message, ErrorRetry(m));
        }

        _data.AddTemp(tmp);
        try
        {
            Current(m, "Downloading");
            Set(s => s.Phase = "Downloading \"" + pick.Title + "\"");

            // While downloading, stop as soon as someone starts watching (or the time window closes, if set to stop then);
            // the trailer is redone afterwards and nothing is recorded as a failure.
            using var dl = CancellationTokenSource.CreateLinkedTokenSource(ct);
            string? stopReason = null;
            var monitor = Task.Run(async () =>
            {
                try
                {
                    while (!dl.IsCancellationRequested)
                    {
                        await _watch.WaitAsync(TimeSpan.FromSeconds(5), dl.Token).ConfigureAwait(false);
                        var c = Cfg;
                        var why = c.PauseWhileStreaming && _watch.IsAnyoneWatching(c) ? "viewer" : interrupt?.Invoke();
                        if (why == null) continue;
                        stopReason = why;
                        dl.Cancel();
                    }
                }
                catch (OperationCanceledException)
                {
                    // download finished or was stopped
                }
            });

            var (r, file) = await _yt.Download(cfg, pick.Url, tmp, p => Set(s =>
            {
                s.Percent = p.Percent;
                s.Speed = p.Speed;
                s.Eta = p.Eta;
            }), dl.Token).ConfigureAwait(false);
            try { dl.Cancel(); } catch { }
            try { await monitor.ConfigureAwait(false); } catch { }

            if (ct.IsCancellationRequested) return Outcome.Cancelled;
            if (stopReason != null)
            {
                var msg = stopReason == "viewer"
                    ? $"Stopped downloading {m.Label} because someone started watching; it is redone when they stop."
                    : $"The time window closed, so {m.Label} was stopped; it is redone in the next window.";
                _log.LogInformation("{Message}", msg);
                Set(s => s.Message = msg);
                return Outcome.Deferred;
            }

            if (r.Cancelled) return Outcome.Cancelled;
            if (!r.Ok || file == null)
            {
                if (YtDlp.IsBlocked(r.All)) return Blocked(m, source, r.LastError());
                return Fail(m, source, "Failed", "The download failed: " + r.LastError(), ErrorRetry(m), pick);
            }

            Current(m, "Checking the download");
            var check = await Probe(cfg, file, pick.FromUser, ct).ConfigureAwait(false);
            if (check.Error != null) return Fail(m, source, "Failed", "The downloaded file didn't pass the check (" + check.Error + "), so it was thrown away.", ErrorRetry(m), pick);

            Current(m, "Saving");
            return Save(m, cfg, file, pick, check, replace, source);
        }
        finally
        {
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch (Exception ex) { _log.LogWarning(ex, "Could not remove temporary folder {Dir}", tmp); }
            RemoveIfOnlyIgnore(tmpRoot);
            _data.RemoveTemp(tmp);
        }
    }

    private sealed record Found(Candidate? Pick, string? Error, bool Blocked);

    /// <summary>Jellyfin's own trailer links first, then a YouTube search. Videos whose length the search didn't give are looked up before use.</summary>
    private async Task<Found> FindBest(MovieEntry m, PluginConfiguration cfg, List<Candidate> considered, Action<string> phase, CancellationToken ct)
    {
        if (cfg.UseJellyfinLinks)
        {
            foreach (var link in m.TrailerLinks.Take(3))
            {
                phase("Checking the trailer link from your metadata");
                var (info, err, blocked) = await _yt.Info(cfg, link, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (blocked) return new Found(null, err, true);
                if (info == null)
                {
                    considered.Add(new Candidate { Url = link, Title = link, FromJellyfin = true, Rejected = "it can't be played (" + err + ")" });
                    continue;
                }

                info.FromJellyfin = true;
                TrailerMatcher.Score(info, m.Name, m.Year, cfg);
                considered.Add(info);
                if (info.Rejected.Length == 0 && info.Score >= cfg.MinScore()) return new Found(info, null, false);
            }
        }

        phase("Searching YouTube");
        var (list, error, wasBlocked) = await _yt.Search(cfg, m.Name, m.Year, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (wasBlocked) return new Found(null, error, true);
        foreach (var c in list) TrailerMatcher.Score(c, m.Name, m.Year, cfg);
        considered.AddRange(list);

        foreach (var c in list.Where(c => c.Rejected.Length == 0 && c.Score >= cfg.MinScore()).OrderByDescending(c => c.Score).Take(3).ToList())
        {
            if (c.Duration is > 0) return new Found(c, null, false);
            phase("Checking \"" + c.Title + "\"");
            var (info, err, blocked) = await _yt.Info(cfg, c.Url, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (blocked) return new Found(null, err, true);
            if (info == null) { c.Rejected = "it can't be played (" + err + ")"; continue; }
            c.Duration = info.Duration;
            if (info.Views != null) c.Views = info.Views;
            TrailerMatcher.Score(c, m.Name, m.Year, cfg);
            if (c.Rejected.Length == 0 && c.Score >= cfg.MinScore()) return new Found(c, null, false);
        }

        return new Found(null, error, false);
    }

    /// <summary>Test search for Tools: same steps as a real grab, nothing downloaded.</summary>
    public async Task<(List<Candidate> Considered, Candidate? Pick, string? Error)> Preview(MovieEntry m, CancellationToken ct)
    {
        var cfg = Cfg;
        var considered = new List<Candidate>();
        var found = await FindBest(m, cfg, considered, _ => { }, ct).ConfigureAwait(false);
        var err = found.Blocked ? "YouTube asked to slow down: " + found.Error : found.Error;
        return (considered.OrderByDescending(c => c.Rejected.Length == 0).ThenByDescending(c => c.Score).ToList(), found.Pick, err);
    }

    private Outcome Save(MovieEntry m, PluginConfiguration cfg, string file, Candidate pick, ProbeResult check, bool replace, string source)
    {
        var grab = _data.GetGrab(m.Id);
        var held = new List<HeldEntry>();
        if (replace)
        {
            foreach (var t in TrailerFiles.Find(m.Path, m.Shared))
            {
                if (!TrailerFiles.SafeToHold(t, m.Path, m.Versions, m.Shared, out var why))
                {
                    _history.Add(new HistoryEntry { MovieId = m.Id, Movie = m.Label, Action = "Skipped", Source = source, File = Path.GetFileName(t), Reason = "Left this file alone because " + why + "." });
                    continue;
                }

                var e = _hold.Hold(t, m.Dir, m.Id, m.Label, cfg.KeepDays, "Replaced by a new trailer", grab?.TrailerPath == t);
                held.Add(e);
                _history.Add(new HistoryEntry { MovieId = m.Id, Movie = m.Label, Action = "Held", Source = source, File = Path.GetFileName(t), Bytes = e.Size, Reason = $"Replaced by a new trailer; kept until {e.Expires:d} so it can be restored." });
            }
        }

        var target = TrailerFiles.Target(m.Path, cfg.Placement, m.Shared, Path.GetExtension(file));
        var targetDir = Path.GetDirectoryName(target)!;
        var createdDir = !Directory.Exists(targetDir);
        try
        {
            Directory.CreateDirectory(targetDir);
            File.Move(file, target);
        }
        catch (Exception ex)
        {
            if (createdDir) { try { if (!Directory.EnumerateFileSystemEntries(targetDir).Any()) Directory.Delete(targetDir); } catch { } }
            foreach (var e in held)
            {
                try { _hold.Restore(e.Id); } catch (Exception rex) { _log.LogError(rex, "Could not put back {Path}", e.OriginalPath); }
            }

            return Fail(m, source, "Failed", "Could not save the trailer into the movie's folder: " + ex.Message + (held.Count > 0 ? " The old trailer was put back." : string.Empty), ErrorRetry(m), pick);
        }

        var size = new FileInfo(target).Length;
        _data.SetGrab(new GrabRecord { MovieId = m.Id, MovieName = m.Label, TrailerPath = target, VideoId = pick.Id, VideoTitle = pick.Title, Size = size, Time = DateTime.Now });
        _data.Unblock(true);
        m.Trailers.Clear();
        m.Trailers.AddRange(TrailerFiles.Find(m.Path, m.Shared));

        var where = cfg.Placement == "folder" && m.Shared ? " Saved next to the movie because its folder holds other movies too." : string.Empty;
        _history.Add(new HistoryEntry
        {
            MovieId = m.Id,
            Movie = m.Label,
            Action = replace ? "Replaced" : "Grabbed",
            Source = source,
            File = Path.GetFileName(target),
            Bytes = size,
            VideoId = pick.Id,
            VideoTitle = pick.Title,
            Reason = $"Picked {pick.Summary()}; {check.Height}p, {TrailerMatcher.Clock(check.Duration)}.{where}"
        });
        _scanNeeded = true;
        return Outcome.Grabbed;
    }

    private static void RemoveIfOnlyIgnore(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            var ignore = Path.Combine(dir, ".ignore");
            if (Directory.EnumerateFileSystemEntries(dir).All(f => f == ignore)) Directory.Delete(dir, true);
        }
        catch
        {
            // in use by another download; removed later
        }
    }

    // ------------------------------------------------------------------ checks

    public sealed record ProbeResult(double Duration, int Height, string? Error);

    /// <summary>ffprobe must see a video stream and a sensible length before a download is kept.</summary>
    public async Task<ProbeResult> Probe(PluginConfiguration cfg, string file, bool userPicked, CancellationToken ct)
    {
        var probe = _tools.Ffprobe(cfg);
        if (probe.Path == null) return new ProbeResult(0, 0, "ffprobe was not found, so the file couldn't be checked");
        var len = new FileInfo(file).Length;
        if (len < 200 * 1024) return new ProbeResult(0, 0, $"the file is only {len / 1024} KB");
        var r = await ProcessRunner.RunAsync(probe.Path, new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", file }, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
        if (!r.Ok) return new ProbeResult(0, 0, "ffprobe could not read it: " + r.LastError());
        try
        {
            using var doc = JsonDocument.Parse(r.StdOut);
            var root = doc.RootElement;
            double dur = 0;
            if (root.TryGetProperty("format", out var fmt) && fmt.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.String)
                double.TryParse(d.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out dur);
            int height = 0;
            var hasVideo = false;
            var hasAudio = false;
            if (root.TryGetProperty("streams", out var streams))
            {
                foreach (var s in streams.EnumerateArray())
                {
                    var type = s.TryGetProperty("codec_type", out var ty) ? ty.GetString() : null;
                    if (type == "video" && !(s.TryGetProperty("disposition", out var disp) && disp.TryGetProperty("attached_pic", out var ap) && ap.GetInt32() == 1))
                    {
                        hasVideo = true;
                        if (s.TryGetProperty("height", out var h) && h.ValueKind == JsonValueKind.Number) height = Math.Max(height, h.GetInt32());
                    }

                    if (type == "audio") hasAudio = true;
                }
            }

            if (!hasVideo) return new ProbeResult(dur, height, "it has no picture");
            if (!hasAudio) return new ProbeResult(dur, height, "it has no sound");
            var max = userPicked ? 1800 : Math.Max(cfg.MaxSeconds * 1.2, cfg.MaxSeconds + 60);
            if (dur < 10 || dur > max) return new ProbeResult(dur, height, $"it is {TrailerMatcher.Clock(dur)} long");
            return new ProbeResult(dur, height, null);
        }
        catch (Exception ex)
        {
            return new ProbeResult(0, 0, "ffprobe's answer couldn't be read: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ held trailers and recovery

    private void PurgeHeld()
    {
        foreach (var e in _hold.Purge())
            _history.Add(new HistoryEntry { MovieId = e.MovieId, Movie = e.MovieName, Action = "Deleted", Source = "auto", File = Path.GetFileName(e.OriginalPath), Bytes = e.Size, Reason = $"Held since {e.Held:d}; the {Cfg.KeepDays}-day keep time is up." });
    }

    /// <summary>After a restart or crash: removes unfinished downloads (temporary folders) so no half-written file is left behind.</summary>
    private void Recover()
    {
        var removed = 0;
        foreach (var dir in _data.Temps())
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                    removed++;
                }

                RemoveIfOnlyIgnore(Path.GetDirectoryName(dir)!);
                _data.RemoveTemp(dir);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not remove unfinished download {Dir}", dir);
            }
        }

        if (removed > 0)
        {
            _history.Add(new HistoryEntry { Action = "Cleanup", Source = "auto", Reason = $"Removed {removed} unfinished download(s) left by a restart or crash." });
            _log.LogInformation("Removed {Count} unfinished downloads", removed);
        }
    }

    /// <summary>Tools: finds temporary download folders left in the libraries (for example after the plugin was reinstalled) and removes them.</summary>
    public int CleanLeftovers(PluginConfiguration cfg)
    {
        var active = new HashSet<string>(_data.Temps(), StringComparer.Ordinal);
        var n = 0;
        foreach (var dir in _index.All(cfg).Select(m => Path.Combine(m.Dir, TrailerFiles.TempFolderName)).Distinct(StringComparer.Ordinal))
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var sub in Directory.EnumerateDirectories(dir).ToList())
            {
                if (active.Contains(sub)) continue;
                try { Directory.Delete(sub, true); n++; } catch (Exception ex) { _log.LogWarning(ex, "Could not remove {Dir}", sub); }
            }

            RemoveIfOnlyIgnore(dir);
        }

        if (n > 0) _history.Add(new HistoryEntry { Action = "Cleanup", Source = "tools", Reason = $"Removed {n} leftover temporary download folder(s)." });
        return n;
    }

    /// <summary>Movies tab: moves a trailer to the holding area after the safety check. Returns an error sentence or null.</summary>
    public string? RemoveTrailer(MovieEntry m, string path)
    {
        if (IsBusyWith(m.Id)) return "This movie is being worked on right now; try again in a moment.";
        if (!TrailerFiles.SafeToHold(path, m.Path, m.Versions, m.Shared, out var why)) return "Not removed because " + why + ".";
        var cfg = Cfg;
        var grab = _data.GetGrab(m.Id);
        var ours = grab?.TrailerPath == path;
        var e = _hold.Hold(path, m.Dir, m.Id, m.Label, cfg.KeepDays, "Removed from the Movies tab", ours);
        if (ours) _data.RemoveGrab(m.Id);
        _history.Add(new HistoryEntry { MovieId = m.Id, Movie = m.Label, Action = "Held", Source = "manual", File = Path.GetFileName(path), Bytes = e.Size, Reason = $"You removed it; kept until {e.Expires:d} so it can be restored." });
        m.Trailers.Remove(path);
        _scanNeeded = true;
        Wake();
        return null;
    }

    /// <summary>Puts a held trailer back. Returns an error sentence or null.</summary>
    public string? Restore(string heldId)
    {
        var e = _hold.Find(heldId);
        if (e == null) return "That held trailer no longer exists.";
        var path = _hold.Restore(heldId);
        if (path == null) return "The held file is missing.";
        if (e.WasOurs && _data.GetGrab(e.MovieId) == null)
            _data.SetGrab(new GrabRecord { MovieId = e.MovieId, MovieName = e.MovieName, TrailerPath = path, Size = e.Size, Time = DateTime.Now, VideoTitle = "restored" });
        _history.Add(new HistoryEntry { MovieId = e.MovieId, Movie = e.MovieName, Action = "Restored", Source = "manual", File = Path.GetFileName(path), Bytes = e.Size, Reason = "You restored it." });
        _index.Invalidate();
        _scanNeeded = true;
        Wake();
        return null;
    }

    public string? DeleteHeld(string heldId)
    {
        var e = _hold.DeleteNow(heldId);
        if (e == null) return "That held trailer no longer exists.";
        _history.Add(new HistoryEntry { MovieId = e.MovieId, Movie = e.MovieName, Action = "Deleted", Source = "manual", File = Path.GetFileName(e.OriginalPath), Bytes = e.Size, Reason = "You deleted the held copy." });
        return null;
    }
}
