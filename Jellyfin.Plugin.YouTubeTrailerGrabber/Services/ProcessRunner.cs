using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.YouTubeTrailerGrabber.Services;

public sealed record RunResult(int ExitCode, string StdOut, string StdErr, bool TimedOut, bool Cancelled)
{
    public bool Ok => ExitCode == 0 && !TimedOut && !Cancelled;

    public string All => StdOut + "\n" + StdErr;

    /// <summary>The last meaningful error line, for History and the page.</summary>
    public string LastError()
    {
        var lines = StdErr.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var err = lines.LastOrDefault(l => l.StartsWith("ERROR", StringComparison.Ordinal)) ?? lines.LastOrDefault() ?? string.Empty;
        if (TimedOut) return "Took too long and was stopped. " + err;
        return err.Length > 400 ? err[..400] + "…" : err;
    }
}

/// <summary>Runs an outside program, streams its output lines, and kills it with everything it started on cancel or timeout.</summary>
public static class ProcessRunner
{
    private const int MaxKeep = 4 * 1024 * 1024;

    public static async Task<RunResult> RunAsync(
        string file, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct,
        Action<string>? onLine = null, IDictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env != null) foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;

        Process p;
        try
        {
            p = Process.Start(psi) ?? throw new InvalidOperationException("could not start " + Path.GetFileName(file));
        }
        catch (Exception ex)
        {
            return new RunResult(-1, string.Empty, "ERROR: " + ex.Message, false, false);
        }

        using (p)
        {
            var outSb = new StringBuilder();
            var errSb = new StringBuilder();
            async Task Pump(StreamReader r, StringBuilder sb)
            {
                string? line;
                while ((line = await r.ReadLineAsync().ConfigureAwait(false)) != null)
                {
                    lock (sb)
                    {
                        if (sb.Length < MaxKeep) sb.Append(line).Append('\n');
                    }

                    try { onLine?.Invoke(line); } catch { }
                }
            }

            var pumps = Task.WhenAll(Pump(p.StandardOutput, outSb), Pump(p.StandardError, errSb));
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            var timedOut = false;
            var cancelled = false;
            try
            {
                await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = ct.IsCancellationRequested;
                timedOut = !cancelled;
                try { ProcessControl.Kill(p.Id); } catch { }
                try { p.Kill(true); } catch { }
                try { await p.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); } catch { }
            }

            try { await pumps.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); } catch { }
            int code;
            try { code = p.HasExited ? p.ExitCode : -1; } catch { code = -1; }
            string o, e;
            lock (outSb) o = outSb.ToString();
            lock (errSb) e = errSb.ToString();
            return new RunResult(code, o, e, timedOut, cancelled);
        }
    }
}

/// <summary>Kills a process together with everything it started (yt-dlp starts ffmpeg and the JavaScript runtime). Linux only.</summary>
internal static class ProcessControl
{
    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    private const int SigKill = 9, SigCont = 18;

    public static void Kill(int pid)
    {
        if (!OperatingSystem.IsLinux()) return;
        var tree = Tree(pid);
        foreach (var p in tree) kill(p, SigCont);
        foreach (var p in tree) kill(p, SigKill);
    }

    private static List<int> Tree(int root)
    {
        var children = new Dictionary<int, List<int>>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
            try
            {
                var stat = File.ReadAllText(Path.Combine(dir, "stat"));
                var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                var ppid = int.Parse(fields[1]);
                if (!children.TryGetValue(ppid, out var list)) children[ppid] = list = new List<int>();
                list.Add(pid);
            }
            catch
            {
                // process exited while we were looking
            }
        }

        var all = new List<int> { root };
        for (var i = 0; i < all.Count; i++)
            if (children.TryGetValue(all[i], out var kids)) all.AddRange(kids.Where(k => !all.Contains(k)));
        return all;
    }
}
