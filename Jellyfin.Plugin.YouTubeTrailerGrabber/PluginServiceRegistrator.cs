using Jellyfin.Plugin.YouTubeTrailerGrabber.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.YouTubeTrailerGrabber;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<DataStore>();
        serviceCollection.AddSingleton<HistoryStore>();
        serviceCollection.AddSingleton<HoldStore>();
        serviceCollection.AddSingleton<CookieStore>();
        serviceCollection.AddSingleton<ToolLocator>();
        serviceCollection.AddSingleton<MovieIndex>();
        serviceCollection.AddSingleton<YtDlp>();
        serviceCollection.AddSingleton<PlaybackWatcher>();
        serviceCollection.AddSingleton<GrabService>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<GrabService>());
    }
}
