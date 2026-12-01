using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTubeTrailerGrabber.Services;

/// <summary>
/// YouTube sign-in. YouTube no longer lets download tools sign in with a username and password (or OAuth), so the sign-in is a
/// browser cookies export (Netscape cookies.txt). It is stored as cookies.txt in the plugin's data folder, readable only by the
/// Jellyfin service user, and never returned by the API or written to the plugin's XML settings.
/// </summary>
public class CookieStore
{
    private readonly ILogger<CookieStore> _log;
    private readonly object _lock = new();

    public CookieStore(DataStore data, ILogger<CookieStore> log)
    {
        _log = log;
        FilePath = Path.Combine(data.DataDir, "cookies.txt");
    }

    public string FilePath { get; }

    public bool Exists => File.Exists(FilePath);

    public sealed record Info(bool Saved, int Cookies, int YouTubeCookies, bool LooksSignedIn, DateTime? Expires, DateTime? SavedAt);

    private sealed record Cookie(string Domain, string Name, long Expiry);

    private static List<Cookie> Parse(string text, out int badLines)
    {
        var list = new List<Cookie>();
        badLines = 0;
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("#HttpOnly_", StringComparison.Ordinal)) line = line["#HttpOnly_".Length..];
            else if (line.Length == 0 || line.StartsWith('#')) continue;
            var f = line.Split('\t');
            if (f.Length < 7) { badLines++; continue; }
            long.TryParse(f[4], out var exp);
            list.Add(new Cookie(f[0], f[5], exp));
        }

        return list;
    }

    private static bool IsYouTube(Cookie c) => c.Domain.Contains("youtube.com", StringComparison.OrdinalIgnoreCase);

    private static readonly string[] AuthNames = { "LOGIN_INFO", "SID", "__Secure-1PSID", "__Secure-3PSID", "SAPISID" };

    public Info Describe()
    {
        lock (_lock)
        {
            if (!Exists) return new Info(false, 0, 0, false, null, null);
            try
            {
                var list = Parse(File.ReadAllText(FilePath), out _);
                var yt = list.Where(IsYouTube).ToList();
                var auth = yt.Where(c => AuthNames.Contains(c.Name)).ToList();
                DateTime? exp = auth.Count > 0 && auth.Any(c => c.Expiry > 0)
                    ? DateTimeOffset.FromUnixTimeSeconds(auth.Where(c => c.Expiry > 0).Min(c => c.Expiry)).LocalDateTime
                    : null;
                return new Info(true, list.Count, yt.Count, auth.Count > 0, exp, File.GetLastWriteTime(FilePath));
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not read the saved sign-in");
                return new Info(true, 0, 0, false, null, null);
            }
        }
    }

    /// <summary>Checks and saves a pasted cookies.txt. Returns an error sentence, or null when saved.</summary>
    public string? Save(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "Nothing was pasted.";
        var list = Parse(text, out var bad);
        if (list.Count == 0) return "That doesn't look like a cookies.txt export (tab-separated Netscape format).";
        if (!list.Any(IsYouTube)) return "The export has no youtube.com cookies. Export while on youtube.com and signed in.";

        var body = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim() + "\n";
        if (!body.StartsWith("# Netscape HTTP Cookie File", StringComparison.Ordinal) && !body.StartsWith("# HTTP Cookie File", StringComparison.Ordinal))
            body = "# Netscape HTTP Cookie File\n" + body;

        lock (_lock)
        {
            var tmp = FilePath + ".tmp";
            try
            {
                File.WriteAllText(tmp, string.Empty);
                Restrict(tmp);
                File.WriteAllText(tmp, body);
                File.Move(tmp, FilePath, true);
                Restrict(FilePath);
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                _log.LogError(ex, "Could not save the sign-in file");
                return "The sign-in could not be saved: " + ex.Message;
            }
        }

        if (bad > 0) _log.LogInformation("Sign-in saved; {Bad} lines that were not cookies were kept as they were", bad);
        return null;
    }

    /// <summary>Owner read/write only (the Jellyfin service user).</summary>
    public static void Restrict(string path)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            // best effort on file systems without permissions
        }
    }

    public bool Delete()
    {
        lock (_lock)
        {
            if (!Exists) return false;
            File.Delete(FilePath);
            return true;
        }
    }
}
