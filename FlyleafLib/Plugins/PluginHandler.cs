using System.Linq;

using FlyleafLib.MediaFramework.MediaPlaylist;
using FlyleafLib.MediaFramework.MediaStream;

namespace FlyleafLib.Plugins;

public class PluginHandler
{
    #region Properties
    public Config                   Config                          { get; private set; }
    public bool                     Interrupt                       { get; set; }
    public IOpen                    OpenedPlugin                    { get; private set; }
    public IOpenSubtitles           OpenedSubtitlesPlugin           { get; private set; }
    public long                     OpenCounter                     { get; internal set; }
    public long                     OpenItemCounter                 { get; internal set; }
    public Playlist                 Playlist                        { get; set; }
    public int                      UniqueId                        { get; set; }

    public Dictionary<string, PluginBase>
                                    Plugins                         { get; private set; }
    public Dictionary<string, IOpen>
                                    PluginsOpen                     { get; private set; }
    public Dictionary<string, IOpenSubtitles>
                                    PluginsOpenSubtitles            { get; private set; }

    public Dictionary<string, IScrapeItem>
                                    PluginsScrapeItem               { get; private set; }

    public Dictionary<string, ISuggestPlaylistItem>
                                    PluginsSuggestItem              { get; private set; }

    public Dictionary<string, ISuggestAudioStream>
                                    PluginsSuggestAudioStream       { get; private set; }
    public Dictionary<string, ISuggestVideoStream>
                                    PluginsSuggestVideoStream       { get; private set; }
    public Dictionary<string, ISuggestExternalAudio>
                                    PluginsSuggestExternalAudio     { get; private set; }
    public Dictionary<string, ISuggestExternalVideo>
                                    PluginsSuggestExternalVideo     { get; private set; }

    public Dictionary<string, ISuggestSubtitlesStream>
                                    PluginsSuggestSubtitlesStream   { get; private set; }
    public Dictionary<string, ISuggestSubtitles>
                                    PluginsSuggestSubtitles         { get; private set; }
    public Dictionary<string, ISuggestBestExternalSubtitles>
                                    PluginsSuggestBestExternalSubtitles
                                                                    { get; private set; }

    public Dictionary<string, IDownloadSubtitles>
                                    PluginsDownloadSubtitles        { get; private set; }
    public Dictionary<string, ISubtitlesRenderer>
                                    PluginsSubtitlesRenderers       { get; private set; }
    internal Dictionary<string, ISubtitleTranscriber>
                                    PluginsSubtitleTranscribers     { get; private set; }
    internal Dictionary<string, ISubtitleTranslator>
                                    PluginsSubtitleTranslators      { get; private set; }

    public Dictionary<string, ISearchLocalSubtitles>
                                    PluginsSearchLocalSubtitles     { get; private set; }
    public Dictionary<string, ISearchOnlineSubtitles>
                                    PluginsSearchOnlineSubtitles    { get; private set; }
    #endregion

    #region Initialize
    LogHandler Log;
    public PluginHandler(Config config, int uniqueId = -1) : this(config, uniqueId, true) { }

    private protected PluginHandler(Config config, int uniqueId, bool loadPlugins)
    {
        Config      = config;
        UniqueId    = uniqueId == -1 ? GetUniqueId() : uniqueId;
        Playlist    = new(UniqueId, loadPlugins);
        Log         = new(("[#" + UniqueId + "]").PadRight(8, ' ') + " [PluginHandler ] ");
        LoadPlugins(loadPlugins);
    }

    public static PluginBase CreatePluginInstance(PluginType type, PluginHandler handler = null)
    {
        PluginBase plugin = (PluginBase) Activator.CreateInstance(type.Type, true);
        plugin.Handler  = handler;
        plugin.Name     = type.Name;
        plugin.Type     = type.Type;
        plugin.Version  = type.Version;

        if (handler != null)
            plugin.OnLoaded();

        return plugin;
    }
    private void LoadPlugins(bool loadPlugins)
    {
        Plugins = [];

        if (loadPlugins)
        foreach (var type in Engine.Plugins.Types.Values)
        {
            try
            {
                var plugin = CreatePluginInstance(type, this);
                plugin.Log = new(("[#" + UniqueId + "]").PadRight(8, ' ') + $" [{plugin.Name,-14}] ");
                Plugins.Add(plugin.Name, plugin);
            } catch (Exception e) { Log.Error($"[Plugins] [Error] Failed to load plugin ... ({e.Message} {GetRecInnerException(e)}"); }
            }

        PluginsOpen                     = [];
        PluginsOpenSubtitles            = [];
        PluginsScrapeItem               = [];

        PluginsSuggestItem              = [];

        PluginsSuggestAudioStream       = [];
        PluginsSuggestVideoStream       = [];
        PluginsSuggestSubtitlesStream   = [];
        PluginsSuggestSubtitles         = [];

        PluginsSuggestExternalAudio     = [];
        PluginsSuggestExternalVideo     = [];
        PluginsSuggestBestExternalSubtitles
                                        = [];

        PluginsSearchLocalSubtitles     = [];
        PluginsSearchOnlineSubtitles    = [];
        PluginsDownloadSubtitles        = [];
        PluginsSubtitlesRenderers       = [];
        PluginsSubtitleTranscribers     = [];
        PluginsSubtitleTranslators      = [];

        foreach (var plugin in Plugins.Values)
            LoadPluginInterfaces(plugin);
    }
    private void LoadPluginInterfaces(PluginBase plugin)
    {
        if (plugin is IOpen) PluginsOpen.Add(plugin.Name, (IOpen)plugin);
        else if (plugin is IOpenSubtitles) PluginsOpenSubtitles.Add(plugin.Name, (IOpenSubtitles)plugin);

        if (plugin is IScrapeItem) PluginsScrapeItem.Add(plugin.Name, (IScrapeItem)plugin);

        if (plugin is ISuggestPlaylistItem) PluginsSuggestItem.Add(plugin.Name, (ISuggestPlaylistItem)plugin);

        if (plugin is ISuggestAudioStream) PluginsSuggestAudioStream.Add(plugin.Name, (ISuggestAudioStream)plugin);
        if (plugin is ISuggestVideoStream) PluginsSuggestVideoStream.Add(plugin.Name, (ISuggestVideoStream)plugin);
        if (plugin is ISuggestSubtitlesStream) PluginsSuggestSubtitlesStream.Add(plugin.Name, (ISuggestSubtitlesStream)plugin);
        if (plugin is ISuggestSubtitles) PluginsSuggestSubtitles.Add(plugin.Name, (ISuggestSubtitles)plugin);

        if (plugin is ISuggestExternalAudio) PluginsSuggestExternalAudio.Add(plugin.Name, (ISuggestExternalAudio)plugin);
        if (plugin is ISuggestExternalVideo) PluginsSuggestExternalVideo.Add(plugin.Name, (ISuggestExternalVideo)plugin);
        if (plugin is ISuggestBestExternalSubtitles) PluginsSuggestBestExternalSubtitles.Add(plugin.Name, (ISuggestBestExternalSubtitles)plugin);

        if (plugin is ISearchLocalSubtitles) PluginsSearchLocalSubtitles.Add(plugin.Name, (ISearchLocalSubtitles)plugin);
        if (plugin is ISearchOnlineSubtitles) PluginsSearchOnlineSubtitles.Add(plugin.Name, (ISearchOnlineSubtitles)plugin);
        if (plugin is IDownloadSubtitles) PluginsDownloadSubtitles.Add(plugin.Name, (IDownloadSubtitles)plugin);
        if (plugin is ISubtitlesRenderer renderer) PluginsSubtitlesRenderers.Add(plugin.Name, renderer);
        if (plugin is ISubtitleTranscriber transcriber) PluginsSubtitleTranscribers.Add(plugin.Name, transcriber);
        if (plugin is ISubtitleTranslator translator) PluginsSubtitleTranslators.Add(plugin.Name, translator);
    }
    #endregion

    #region Misc / Events
    public void OnInitializing()
    {
        OpenCounter++;
        OpenItemCounter++;
        foreach(var plugin in Plugins.Values)
            plugin.OnInitializing();
    }
    public void OnInitialized()
    {
        OpenedPlugin            = null;
        OpenedSubtitlesPlugin   = null;

        Playlist.Reset();

        foreach(var plugin in Plugins.Values)
            plugin.OnInitialized();
    }

    public void OnInitializingSwitch()
    {
        OpenItemCounter++;
        foreach(var plugin in Plugins.Values)
            plugin.OnInitializingSwitch();
    }
    public void OnInitializedSwitch()
    {
        foreach(var plugin in Plugins.Values)
            plugin.OnInitializedSwitch();
    }

    public void Dispose()
    {
        foreach(var plugin in Plugins.Values)
            plugin.Dispose();
    }
    #endregion

    private static bool IsEnabled(IPlugin plugin) => plugin is not PluginBase { IsEnabled: false };

    private static IEnumerable<T> EnabledByPriority<T>(IEnumerable<T> plugins) where T : class, IPlugin
        => plugins.Where(IsEnabled).OrderBy(plugin => plugin.Priority);

    #region Audio / Video
    public OpenResults Open()
    {
        long sessionId = OpenCounter;
        var plugins = EnabledByPriority(PluginsOpen.Values);
        foreach(var plugin in plugins)
        {
            if (Interrupt || sessionId != OpenCounter)
                return new OpenResults("Cancelled");

            if (!plugin.CanOpen())
                continue;

            var res = plugin.Open();
            if (res == null)
                continue;

            // Currently fallback is not allowed if an error has been returned
            if (res.Error != null)
                return res;

            OpenedPlugin = plugin;
            Log.Info($"[{plugin.Name}] Open Success");

            return res;
        }

        return new OpenResults("No plugin found for the provided input");
    }
    public OpenResults OpenItem()
    {
        long sessionId = OpenItemCounter;
        var res = OpenedPlugin.OpenItem();

        res ??= new OpenResults { Error = "Cancelled" };

        if (sessionId != OpenItemCounter)
            res.Error = "Cancelled";

        if (res.Error == null)
            Log.Info($"[{OpenedPlugin.Name}] Open Item ({Playlist.Selected.Index}) Success");

        return res;
    }

    // Should only be called from opened plugin
    public void OnPlaylistCompleted()
    {
        Playlist.Completed = true;
        if (Playlist.ExpectingItems == 0)
            Playlist.ExpectingItems = Playlist.Items.Count;

        if (Playlist.Items.Count > 1)
        {
            Log.Debug("Playlist Completed");
            Playlist.UpdatePrevNextItem();
        }
    }

    public void ScrapeItem(PlaylistItem item)
    {
        var plugins = EnabledByPriority(PluginsScrapeItem.Values);
        foreach (var plugin in plugins)
        {
            if (Interrupt)
                return;

            plugin.ScrapeItem(item);
        }
    }

    public PlaylistItem SuggestItem()
    {
        var plugins = EnabledByPriority(PluginsSuggestItem.Values);
        foreach (var plugin in plugins)
        {
            if (Interrupt)
                return null;

            var item = plugin.SuggestItem();
            if (item != null)
            {
                Log.Info($"SuggestItem #{item.Index} - {item.Title}");
                return item;
            }
        }

        return null;
    }

    public ExternalVideoStream SuggestExternalVideo()
    {
        var plugins = EnabledByPriority(PluginsSuggestExternalVideo.Values);
        foreach (var plugin in plugins)
        {
            if (Interrupt)
                return null;

            var extStream = plugin.SuggestExternalVideo();
            if (extStream != null)
            {
                Log.Info($"SuggestVideo (External) {extStream.Width} x {extStream.Height} @ {extStream.FPS}");
                return extStream;
            }
        }

        return null;
    }
    public ExternalAudioStream SuggestExternalAudio()
    {
        var plugins = EnabledByPriority(PluginsSuggestExternalAudio.Values);
        foreach(var plugin in plugins)
        {
            if (Interrupt)
                return null;

            var extStream = plugin.SuggestExternalAudio();
            if (extStream != null)
            {
                Log.Info($"SuggestAudio (External) {extStream.SampleRate} Hz, {extStream.Codec}");
                return extStream;
            }
        }

        return null;
    }

    public VideoStream SuggestVideo(ObservableCollection<VideoStream> streams)
    {
        if (streams == null || streams.Count == 0) return null;

        var plugins = EnabledByPriority(PluginsSuggestVideoStream.Values);
        foreach(var plugin in plugins)
        {
            if (Interrupt)
                return null;

            var stream = plugin.SuggestVideo(streams);
            if (stream != null) return stream;
        }

        return null;
    }
    public void SuggestVideo(out VideoStream stream, out ExternalVideoStream extStream, ObservableCollection<VideoStream> streams)
    {
        stream = null;
        extStream = null;

        if (Interrupt)
            return;

        stream = SuggestVideo(streams);
        if (stream != null)
            return;

        if (Interrupt)
            return;

        extStream = SuggestExternalVideo();
    }

    public AudioStream SuggestAudio(ObservableCollection<AudioStream> streams)
    {
        if (streams == null || streams.Count == 0) return null;

        var plugins = EnabledByPriority(PluginsSuggestAudioStream.Values);
        foreach(var plugin in plugins)
        {
            if (Interrupt)
                return null;

            var stream = plugin.SuggestAudio(streams);
            if (stream != null) return stream;
        }

        return null;
    }
    public void SuggestAudio(out AudioStream stream, out ExternalAudioStream extStream, ObservableCollection<AudioStream> streams)
    {
        stream = null;
        extStream = null;

        if (Interrupt)
            return;

        stream = SuggestAudio(streams);
        if (stream != null)
            return;

        if (Interrupt)
            return;

        extStream = SuggestExternalAudio();
    }
    #endregion

    #region Subtitles
    internal ISubtitleTranscriber GetSubtitleTranscriber()
        => EnabledByPriority(PluginsSubtitleTranscribers.Values).FirstOrDefault();

    internal ISubtitleTranslator GetSubtitleTranslator()
        => EnabledByPriority(PluginsSubtitleTranslators.Values).FirstOrDefault();

    public OpenSubtitlesResults OpenSubtitles(string url)
    {
        var plugins = EnabledByPriority(PluginsOpenSubtitles.Values);
        foreach(var plugin in plugins)
        {
            var res = plugin.Open(url);
            if (res == null)
                continue;

            if (res.Error != null)
                return res;

            OpenedSubtitlesPlugin = plugin;
            Log.Info($"[{plugin.Name}] Open Subtitles Success");

            return res;
        }

        return null;
    }

    internal (ISubtitlesRenderer Provider, ISubtitlesRenderSession Session, string FallbackReason) OpenSubtitlesRenderer(Func<SubtitlesRenderTrack> getTrack)
    {
        SubtitlesRenderTrack track = null;
        string failure = null;
        bool hasCustomRenderer = false;
        foreach (var plugin in PluginsSubtitlesRenderers.Values.Where(plugin => IsEnabled(plugin) && plugin is not SubsRendererDefault)
            .OrderBy(plugin => plugin.Priority).ThenBy(plugin => plugin.Name, StringComparer.Ordinal))
        {
            hasCustomRenderer = true;
            try
            {
                if (plugin.Open(track ??= getTrack()) is { } session)
                {
                    Log.Info($"[{plugin.Name}] Open Subtitles Renderer Success");
                    return (plugin, session, null);
                }
            }
            catch (Exception e)
            {
                failure ??= $"{plugin.Name}: {e.Message}";
                Log.Warn($"[{plugin.Name}] Failed to open subtitle renderer ({e.Message})");
            }
        }

        var fallback = PluginsSubtitlesRenderers.Values.OfType<SubsRendererDefault>().FirstOrDefault(IsEnabled);
        return (fallback, fallback?.Open(track) ?? SubsRendererDefault.Session, failure ?? (hasCustomRenderer
            ? "No subtitle renderer plugin accepted the track." : "No external subtitle renderer plugin is loaded."));
    }

    public bool SearchLocalSubtitles()
    {
        if (!Playlist.Selected.SearchedLocal && Config.Subtitles.SearchLocal && (Config.Subtitles.SearchLocalOnInputType == null || Config.Subtitles.SearchLocalOnInputType.Count == 0 || Config.Subtitles.SearchLocalOnInputType.Contains(Playlist.InputType)))
        {
            Log.Debug("[Subtitles] Searching Local");
            var plugins = EnabledByPriority(PluginsSearchLocalSubtitles.Values);
            foreach(var plugin in plugins)
            {
                if (Interrupt)
                    return false;

                plugin.SearchLocalSubtitles();
            }

            Playlist.Selected.SearchedLocal = true;

            return true;
        }

        return false;
    }
    public void SearchOnlineSubtitles()
    {
        if (!Playlist.Selected.SearchedOnline && Config.Subtitles.SearchOnline && (Config.Subtitles.SearchOnlineOnInputType == null || Config.Subtitles.SearchOnlineOnInputType.Count == 0 || Config.Subtitles.SearchOnlineOnInputType.Contains(Playlist.InputType)))
        {
            Log.Debug("[Subtitles] Searching Online");
            var plugins = EnabledByPriority(PluginsSearchOnlineSubtitles.Values);
            foreach(var plugin in plugins)
            {
                if (Interrupt)
                    return;

                plugin.SearchOnlineSubtitles();
            }

            Playlist.Selected.SearchedOnline = true;
        }
    }
    public bool DownloadSubtitles(ExternalSubtitlesStream extStream)
    {
        bool res = false;

        var plugins = EnabledByPriority(PluginsDownloadSubtitles.Values);
        foreach(var plugin in plugins)
            if (res = plugin.DownloadSubtitles(extStream))
            {
                extStream.Downloaded = true;
                extStream.AddTag(true, typeof(IDownloadSubtitles).FullName);
                return res;
            }

        return res;
    }

    public ExternalSubtitlesStream SuggestBestExternalSubtitles()
    {
        var plugins = EnabledByPriority(PluginsSuggestBestExternalSubtitles.Values);
        foreach(var plugin in plugins)
        {
            if (Interrupt)
                return null;

            var extStream = plugin.SuggestBestExternalSubtitles();
            if (extStream != null)
                return extStream;
        }

        return null;
    }
    public void SuggestSubtitles(out SubtitlesStream stream, out ExternalSubtitlesStream extStream)
    {
        stream = null;
        extStream = null;

        var plugins = EnabledByPriority(PluginsSuggestSubtitles.Values);
        foreach(var plugin in plugins)
        {
            if (Interrupt)
                return;

            plugin.SuggestSubtitles(out stream, out extStream);
            if (stream != null || extStream != null)
                return;
        }
    }
    public SubtitlesStream SuggestSubtitles(ObservableCollection<SubtitlesStream> streams, List<Language> langs)
    {
        if (streams == null || streams.Count == 0) return null;

        var plugins = EnabledByPriority(PluginsSuggestSubtitlesStream.Values);
        foreach(var plugin in plugins)
        {
            if (Interrupt)
                return null;

            var stream = plugin.SuggestSubtitles(streams, langs);
            if (stream != null)
                return stream;
        }

        return null;
    }
    #endregion

    #region Data
    public void SuggestData(out DataStream stream, ObservableCollection<DataStream> streams)
    {
        stream = null;

        if (Interrupt)
            return;

        stream = streams.FirstOrDefault();
    }
    #endregion
}
