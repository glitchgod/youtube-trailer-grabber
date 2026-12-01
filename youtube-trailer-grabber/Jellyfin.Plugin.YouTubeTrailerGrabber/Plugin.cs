using System;
using System.Collections.Generic;
using Jellyfin.Plugin.YouTubeTrailerGrabber.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.YouTubeTrailerGrabber;

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public const string PluginGuid = "ded89365-32bf-4db9-85d7-c7da4ba32857";

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        MigrateOldWindow();
    }

    /// <summary>Early builds had one daily time window (UseWindow/WindowStart/WindowEnd); turn it into a time window for every day.</summary>
    private void MigrateOldWindow()
    {
        var c = Configuration;
        if (c == null || string.IsNullOrEmpty(c.WindowStart)) return;
        if (c.UseWindow)
        {
            c.ScheduleEnabled = true;
            c.Windows = new[] { new ScheduleWindow { Days = new[] { 0, 1, 2, 3, 4, 5, 6 }, Start = c.WindowStart, End = string.IsNullOrEmpty(c.WindowEnd) ? c.WindowStart : c.WindowEnd } };
        }

        c.UseWindow = false;
        c.WindowStart = c.WindowEnd = string.Empty;
        try { SaveConfiguration(); } catch { }
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "YouTube Trailer Grabber";

    public override Guid Id => Guid.Parse(PluginGuid);

    public override string Description => "Finds each movie's trailer on YouTube and saves it where Jellyfin picks it up as a local trailer.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        // EnableInMainMenu puts the page in the admin dashboard sidebar.
        yield return new PluginPageInfo
        {
            Name = "YouTubeTrailerGrabber",
            DisplayName = "YouTube Trailer Grabber",
            EmbeddedResourcePath = $"{GetType().Namespace}.Configuration.configPage.html",
            EnableInMainMenu = true,
            MenuSection = "server",
            MenuIcon = "movie"
        };
    }
}
