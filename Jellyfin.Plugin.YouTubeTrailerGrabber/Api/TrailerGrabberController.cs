using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.YouTubeTrailerGrabber.Configuration;
using Jellyfin.Plugin.YouTubeTrailerGrabber.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.YouTubeTrailerGrabber.Api;

public class IdsRequest
{
    public string[] Ids { get; set; } = Array.Empty<string>();
}

public class GrabBody
{
    public string[] Ids { get; set; } = Array.Empty<string>();

    /// <summary>A YouTube link chosen by hand (only with one movie).</summary>
    public string? Url { get; set; }

    /// <summary>Hold the movie's current trailer(s) and save a new one.</summary>
    public bool Replace { get; set; }
}

public class SkipBody
{
    public string[] Ids { get; set; } = Array.Empty<string>();
    public bool Skip { get; set; } = true;
}

public class RemoveBody
{
    public string Id { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
}

public class TextBody
{
    public string Text { get; set; } = string.Empty;
}

/// <summary>Everything the plugin page does goes through here. Administrators only.</summary>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("YouTubeTrailerGrabber")]
[Produces("application/json")]
public class TrailerGrabberController : ControllerBase
{
    private readonly GrabService _service;
    private readonly MovieIndex _index;
    private readonly DataStore _data;
    private readonly HistoryStore _history;
    private readonly HoldStore _hold;
    private readonly CookieStore _cookies;
    private readonly ToolLocator _tools;
    private readonly YtDlp _yt;

    public TrailerGrabberController(GrabService service, MovieIndex index, DataStore data, HistoryStore history, HoldStore hold, CookieStore cookies, ToolLocator tools, YtDlp yt)
    {
        _service = service;
        _index = index;
        _data = data;
        _history = history;
        _hold = hold;
        _cookies = cookies;
        _tools = tools;
        _yt = yt;
    }

    private static PluginConfiguration Cfg => Plugin.Instance!.Configuration;

    private static string NormId(string id) => Guid.TryParse(id, out var g) ? g.ToString("N") : id;

    // ------------------------------------------------------------------ status

    [HttpGet("Status")]
    public ActionResult Status()
    {
        var cfg = Cfg;
        var snap = _service.Snapshot();
        var movies = _index.All(cfg);
        var counts = movies.GroupBy(m => m.Status).ToDictionary(g => g.Key, g => g.Count());
        var problems = new List<string>();
        if (_tools.YtDlp(cfg).Path == null) problems.Add("yt-dlp was not found. Install it (sudo apt install yt-dlp) or set its path in Tools.");
        if (_tools.JsRuntime(cfg).Path == null) problems.Add("No JavaScript runtime was found, and YouTube downloads need one. Install nodejs (sudo apt install nodejs) or set a path in Tools.");
        if (_tools.Ffprobe(cfg).Path == null) problems.Add("ffprobe was not found, so downloads can't be checked. It normally comes with Jellyfin; set ffmpeg's path in Tools.");
        if (cfg.UseSignIn && !_cookies.Exists) problems.Add("YouTube sign-in is turned on but no sign-in is saved (Trailer settings > YouTube sign-in).");
        return Ok(new
        {
            snap.State,
            snap.Movie,
            snap.MovieId,
            snap.Phase,
            snap.Percent,
            snap.Speed,
            snap.Eta,
            snap.Message,
            snap.PassDone,
            snap.PassTotal,
            snap.InPass,
            snap.WaitUntil,
            snap.NextRun,
            snap.LastRun,
            snap.BlockedUntil,
            snap.Queue,
            Counts = counts,
            Movies = movies.Count,
            Held = _hold.List().Count,
            HeldBytes = _hold.TotalBytes(),
            Problems = problems
        });
    }

    [HttpPost("Run")]
    public ActionResult Run()
    {
        _service.RunNow();
        return Ok(new { Ok = true });
    }

    [HttpPost("Stop")]
    public ActionResult Stop() => Ok(new { Removed = _service.Stop() });

    // ------------------------------------------------------------------ queue

    /// <summary>What is downloading now (with the YouTube link), the Grabs waiting in order, and the automatic run's next movies.</summary>
    [HttpGet("Queue")]
    public ActionResult Queue() => Ok(_service.Queue());

    [HttpPost("Queue/Move")]
    public ActionResult MoveQueued([FromQuery] string id, [FromQuery] string to) => _service.Move(NormId(id), to) ? Ok(new { Ok = true }) : NotFound(new { Error = "That movie is no longer waiting." });

    /// <summary>Removes waiting Grabs; one that is downloading now is stopped (nothing is recorded as a failure).</summary>
    [HttpPost("Queue/Remove")]
    public ActionResult RemoveQueued([FromBody] IdsRequest body) => Ok(new { Removed = _service.Remove(body.Ids.Select(NormId)) });

    [HttpPost("Queue/StopAutomatic")]
    public ActionResult StopAutomatic() => Ok(new { Stopped = _service.StopAutomatic() });

    // ------------------------------------------------------------------ movies

    [HttpGet("Libraries")]
    public ActionResult Libraries() => Ok(_index.Libraries(Cfg));

    [HttpGet("Movies")]
    public ActionResult Movies([FromQuery] string? status, [FromQuery] string? search, [FromQuery] int start = 0, [FromQuery] int limit = 100, [FromQuery] bool fresh = false)
    {
        var cfg = Cfg;
        var all = _index.All(cfg, fresh);
        var counts = all.GroupBy(m => m.Status).ToDictionary(g => g.Key, g => g.Count());
        IEnumerable<MovieEntry> q = all;
        if (!string.IsNullOrEmpty(status))
        {
            var wanted = status.Split(',', StringSplitOptions.RemoveEmptyEntries);
            q = q.Where(m => wanted.Contains(m.Status));
        }

        if (!string.IsNullOrWhiteSpace(search)) q = q.Where(m => m.Label.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase));
        var list = q.ToList();
        limit = Math.Clamp(limit, 1, 500);
        start = Math.Max(0, start);
        return Ok(new
        {
            Total = list.Count,
            All = all.Count,
            Counts = counts,
            Items = list.Skip(start).Take(limit).Select(m => new
            {
                m.Id,
                m.Name,
                m.Year,
                m.Label,
                m.Library,
                m.Status,
                m.Detail,
                m.NextTry,
                m.LastTry,
                m.Tries,
                m.FailKind,
                m.BestUrl,
                m.BestTitle,
                MetaLink = m.TrailerLinks.FirstOrDefault() ?? string.Empty,
                m.Shared,
                Links = m.TrailerLinks.Length,
                Busy = _service.IsBusyWith(m.Id),
                Trailers = m.Trailers.Select(t => new { Name = RelativeName(m, t), Path = t })
            })
        });
    }

    private static string RelativeName(MovieEntry m, string path)
    {
        try { return Path.GetRelativePath(m.Dir, path); } catch { return Path.GetFileName(path); }
    }

    [HttpPost("Grab")]
    public ActionResult Grab([FromBody] GrabBody body)
    {
        var cfg = Cfg;
        var ids = body.Ids.Select(NormId).Distinct().ToList();
        if (ids.Count == 0) return BadRequest(new { Error = "No movies were chosen." });
        var url = string.IsNullOrWhiteSpace(body.Url) ? null : body.Url.Trim();
        if (url != null)
        {
            if (ids.Count != 1) return BadRequest(new { Error = "A picked video can only go to one movie." });
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || !(u.Host.EndsWith("youtube.com", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith("youtu.be", StringComparison.OrdinalIgnoreCase)))
                return BadRequest(new { Error = "That isn't a YouTube link." });
        }

        var all = _index.All(cfg).ToDictionary(m => m.Id);
        var movies = ids.Where(all.ContainsKey).Select(id => (id, all[id].Label)).ToList();
        if (movies.Count == 0) return NotFound(new { Error = "Those movies aren't in the libraries this plugin works on." });
        foreach (var (id, _) in movies)
        {
            _data.ClearFail(id);
            _data.SetSkipped(id, false);
        }

        var added = _service.Enqueue(movies, url, body.Replace || (url != null && all[movies[0].id].Trailers.Count > 0), "manual");
        return Ok(new { Added = added });
    }

    [HttpPost("Remove")]
    public ActionResult Remove([FromBody] RemoveBody body)
    {
        var m = _index.Get(Cfg, NormId(body.Id));
        if (m == null) return NotFound(new { Error = "Movie not found." });
        var err = _service.RemoveTrailer(m, body.Path);
        return err == null ? Ok(new { Ok = true }) : BadRequest(new { Error = err });
    }

    [HttpPost("Skip")]
    public ActionResult Skip([FromBody] SkipBody body)
    {
        foreach (var id in body.Ids.Select(NormId)) _data.SetSkipped(id, body.Skip);
        return Ok(new { Ok = true });
    }

    /// <summary>Clears the "no match / failed" wait so the movies are tried at the next run (all of them when no ids are given).</summary>
    [HttpPost("Retry")]
    public ActionResult Retry([FromBody] IdsRequest body)
    {
        if (body.Ids.Length == 0) return Ok(new { Cleared = _data.ClearAllFails() });
        foreach (var id in body.Ids.Select(NormId)) _data.ClearFail(id);
        return Ok(new { Cleared = body.Ids.Length });
    }

    // ------------------------------------------------------------------ history and held trailers

    [HttpGet("History")]
    public ActionResult History([FromQuery] string? action, [FromQuery] string? movieId, [FromQuery] int limit = 200)
        => Ok(new { Items = _history.List(Math.Clamp(limit, 1, 2000), action, movieId == null ? null : NormId(movieId)), Counts = _history.Counts() });

    [HttpPost("History/Clear")]
    public ActionResult ClearHistory()
    {
        _history.Clear();
        return Ok(new { Ok = true });
    }

    [HttpGet("Held")]
    public ActionResult Held() => Ok(_hold.List().Select(e => new { e.Id, e.MovieId, e.MovieName, Name = Path.GetFileName(e.OriginalPath), e.Size, e.Held, e.Expires, e.Reason, Exists = System.IO.File.Exists(e.HeldPath) }));

    [HttpPost("Held/Restore")]
    public ActionResult Restore([FromQuery] string id)
    {
        var err = _service.Restore(id);
        return err == null ? Ok(new { Ok = true }) : BadRequest(new { Error = err });
    }

    [HttpPost("Held/Delete")]
    public ActionResult DeleteHeld([FromQuery] string id)
    {
        var err = _service.DeleteHeld(id);
        return err == null ? Ok(new { Ok = true }) : BadRequest(new { Error = err });
    }

    // ------------------------------------------------------------------ tools

    [HttpGet("Tools/Programs")]
    public async Task<ActionResult> Programs(CancellationToken ct)
    {
        var cfg = Cfg;
        var yt = await ToolLocator.WithVersion(_tools.YtDlp(cfg), ct).ConfigureAwait(false);
        var ff = await ToolLocator.WithVersion(_tools.Ffmpeg(cfg), ct).ConfigureAwait(false);
        var fp = _tools.Ffprobe(cfg);
        var js = await ToolLocator.WithVersion(_tools.JsRuntime(cfg), ct).ConfigureAwait(false);

        var date = ToolLocator.YtDlpDate(yt.Version);
        string? ytNote = null;
        if (yt.Found && date != null && date < ToolLocator.JsRuntimeRelease)
            ytNote = $"This yt-dlp is from {date:yyyy-MM-dd}, older than YouTube's current requirements (2025-11-12 or newer). Downloads will likely fail until a newer yt-dlp is installed.";
        else if (yt.Found && date != null && (DateTime.Now - date.Value).TotalDays > 120)
            ytNote = $"This yt-dlp is from {date:yyyy-MM-dd}. YouTube changes often, so if downloads start failing, a newer yt-dlp is the usual fix.";

        string? jsNote = null;
        if (js.Found && js.Name == "node" && ToolLocator.NodeMajor(js.Version) is > 0 and < 22)
            jsNote = $"Node {js.Version} is older than the version 22 yt-dlp needs; install a newer nodejs or deno.";

        return Ok(new
        {
            YtDlp = new { yt.Found, yt.Path, yt.Source, yt.Version, Note = ytNote },
            Ffmpeg = new { ff.Found, ff.Path, ff.Source, ff.Version, Note = (string?)null },
            Ffprobe = new { fp.Found, fp.Path, fp.Source, Version = (string?)null, Note = (string?)null },
            JsRuntime = new { js.Found, js.Path, js.Source, js.Version, js.Name, Note = jsNote }
        });
    }

    [HttpPost("Tools/TestSearch")]
    public async Task<ActionResult> TestSearch([FromBody] IdsRequest body, CancellationToken ct)
    {
        var id = body.Ids.Select(NormId).FirstOrDefault();
        var m = id == null ? null : _index.Get(Cfg, id);
        if (m == null) return NotFound(new { Error = "Movie not found." });
        var (considered, pick, error) = await _service.Preview(m, ct).ConfigureAwait(false);
        return Ok(new
        {
            Movie = m.Label,
            Error = error,
            MinScore = Cfg.MinScore(),
            Pick = pick?.Id,
            Candidates = considered.Select(c => new { c.Id, c.Url, c.Title, c.Channel, c.Duration, c.Score, c.Reasons, c.Rejected, c.FromJellyfin })
        });
    }

    [HttpGet("Tools/SignIn")]
    public ActionResult SignIn() => Ok(_cookies.Describe());

    [HttpPost("Tools/SignIn")]
    public ActionResult SaveSignIn([FromBody] TextBody body)
    {
        var err = _cookies.Save(body.Text);
        if (err != null) return BadRequest(new { Error = err });
        _history.Add(new HistoryEntry { Action = "Cleanup", Source = "manual", Reason = "A new YouTube sign-in was saved." });
        return Ok(_cookies.Describe());
    }

    [HttpPost("Tools/SignIn/Delete")]
    public ActionResult DeleteSignIn()
    {
        var removed = _cookies.Delete();
        if (removed) _history.Add(new HistoryEntry { Action = "Cleanup", Source = "manual", Reason = "The saved YouTube sign-in was removed." });
        return Ok(new { Removed = removed });
    }

    [HttpPost("Tools/SignIn/Test")]
    public async Task<ActionResult> TestSignIn(CancellationToken ct)
    {
        var (ok, message) = await _yt.TestSignIn(Cfg, ct).ConfigureAwait(false);
        return Ok(new { Ok = ok, Message = message });
    }

    [HttpPost("Tools/Cleanup")]
    public ActionResult Cleanup() => Ok(new { Removed = _service.CleanLeftovers(Cfg) });

    [HttpPost("Tools/Rescan")]
    public ActionResult Rescan()
    {
        var all = _index.All(Cfg, fresh: true);
        return Ok(new { Movies = all.Count, Counts = all.GroupBy(m => m.Status).ToDictionary(g => g.Key, g => g.Count()) });
    }
}
