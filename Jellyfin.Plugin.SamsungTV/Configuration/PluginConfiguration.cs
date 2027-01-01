using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.SamsungTV.Configuration;

/// <summary>Built-in data sources. A blank setting in the plugin configuration means "use these".</summary>
public static class SamsungDefaults
{
    /// <summary>The channels of every region in one file, renewed several times a day.</summary>
    public const string ChannelsUrl = "https://i.mjh.nz/SamsungTVPlus/.channels.json.gz";

    /// <summary>A copy of the same file, used when the first address doesn't answer.</summary>
    public const string ChannelsBackupUrl = "https://raw.githubusercontent.com/matthuisman/i.mjh.nz/master/SamsungTVPlus/.channels.json.gz";

    /// <summary>One region's guide, about two days of it. {region} is the region's code.</summary>
    public const string GuideUrl = "https://i.mjh.nz/SamsungTVPlus/{region}.xml.gz";

    /// <summary>A copy of the same guide, used when the first address doesn't answer.</summary>
    public const string GuideBackupUrl = "https://raw.githubusercontent.com/matthuisman/i.mjh.nz/master/SamsungTVPlus/{region}.xml.gz";

    /// <summary>A channel's stream. {slug} is its name in the channel list, {id} its Samsung id.</summary>
    public const string StreamUrl = "https://jmp2.uk/{slug}";

    /// <summary>A Samsung TV's browser, which is what the stream servers expect.</summary>
    public const string UserAgent =
        "Mozilla/5.0 (SMART-TV; LINUX; Tizen 9.0) AppleWebKit/537.36 (KHTML, like Gecko) Version/9.0 TV Safari/537.36";

    /// <summary>
    /// Channels another service lists under a name the duplicate check can't match by itself, checked against the UK
    /// line-ups in December 2026.
    /// </summary>
    public const string SameChannels =
        "Euronews LIVE = Euronews\nFRANCE 24 FAST = FRANCE 24\nGFN Football = GFN Football TV\nJourny TV = Journy\n"
        + "Manchester City = Man City 24/7\nMoviesphere by Lionsgate = Moviesphere\nMr Bean Animated = Mr. Bean\n"
        + "Rally.TV FAST+ = Rally TV\nStrongman Champions League = Strongman Champions";
}

/// <summary>The channel numbering schemes.</summary>
public static class ChannelNumberings
{
    /// <summary>Samsung's own channel numbers.</summary>
    public const string Samsung = "Samsung";

    /// <summary>1, 2, 3... over the published channels, in alphabetical order.</summary>
    public const string Sequential = "Sequential";
}

public class PluginConfiguration : BasePluginConfiguration
{
    public PluginConfiguration()
    {
        AccessKey = Guid.NewGuid().ToString("N");
    }

    /// <summary>Secret appended to the playlist/guide/stream URLs so only your server can use them.</summary>
    public string AccessKey { get; set; }

    /// <summary>One region code per line (or separated by ';'), such as "gb". Channels of these regions are included by default.</summary>
    public string Regions { get; set; } = "gb";

    /// <summary>Also list the channels of every other region (as "Available"), not just your own.</summary>
    public bool FetchAllRegions { get; set; }

    /// <summary>Optional base URL Jellyfin should use to reach this plugin, e.g. http://127.0.0.1:8096.</summary>
    public string ServerBaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// "Copy" passes the picture through untouched (no CPU cost); "720p" or "1080p" re-encode every piece to that one
    /// size, for servers whose own transcoding jams when the picture size changes.
    /// </summary>
    public string VideoMode { get; set; } = "Copy";

    /// <summary>Stop Jellyfin re-encoding a channel for a player when the server can't do it in real time, and show a message.</summary>
    public bool StopHeavyTranscodes { get; set; } = true;

    /// <summary>Save the subtitles of channels that have them as an .srt file next to each recording.</summary>
    public bool SaveRecordingSubtitles { get; set; } = true;

    /// <summary>After each guide update, clear Jellyfin's saved guide and run its Refresh Guide task.</summary>
    public bool RefreshJellyfinGuide { get; set; } = true;

    /// <summary>Troubleshooting: save the stream pieces of each tuned channel to Jellyfin's cache folder.</summary>
    public bool CaptureStreams { get; set; }

    /// <summary>Send channel numbers to Jellyfin. Off: Jellyfin lists the channels by name.</summary>
    public bool ShowChannelNumbers { get; set; }

    /// <summary>"Samsung" (Samsung's own channel numbers) or "Sequential" (1, 2, 3... in alphabetical order).</summary>
    public string ChannelNumbering { get; set; } = ChannelNumberings.Sequential;

    /// <summary>Added to every number the numbering scheme gives (not to numbers set by hand).</summary>
    public int ChannelNumberOffset { get; set; }

    /// <summary>Numbers set by hand in the Channels tab, one <c>channelKey=number</c> each. They replace the scheme's.</summary>
    public string[] ChannelNumberOverrides { get; set; } = Array.Empty<string>();

    /// <summary>Channel list changes made in the Channels tab that Jellyfin hasn't picked up yet: they wait for its next guide refresh.</summary>
    public string[] PendingChannelChanges { get; set; } = Array.Empty<string>();

    // ---- Data sources (blank = built-in default, see SamsungDefaults) ----

    /// <summary>Address of the channel list.</summary>
    public string ChannelsUrl { get; set; } = string.Empty;

    /// <summary>Address of a region's guide, with {region} for its code.</summary>
    public string GuideUrl { get; set; } = string.Empty;

    /// <summary>Address of a channel's stream, with {slug} or {id} for the channel.</summary>
    public string StreamUrl { get; set; } = string.Empty;

    /// <summary>User-Agent sent with every request.</summary>
    public string UserAgent { get; set; } = string.Empty;

    /// <summary>
    /// Manual group overrides, one per line: <c>regex =&gt; Group name</c>. The regex is matched against the
    /// channel name; the first matching line wins. Example: <c>(?i)^(Mayday|Wildest) =&gt; Documentaries</c>.
    /// </summary>
    public string CategoryRules { get; set; } = string.Empty;

    /// <summary>Regex; channels whose group matches are dropped.</summary>
    public string ExcludeGroups { get; set; } = string.Empty;

    /// <summary>Regex; channels whose name matches are dropped.</summary>
    public string ExcludeChannels { get; set; } = string.Empty;

    // ---- Guide ----

    /// <summary>Hours of guide from now. The guide holds about two days; time past its end gets placeholders.</summary>
    public int GuideHours { get; set; } = 28;

    /// <summary>Length of each placeholder entry for channels without a guide, in minutes.</summary>
    public int PlaceholderMinutes { get; set; } = 60;

    /// <summary>
    /// Put each programme's picture in the guide. Jellyfin downloads and stores every programme picture on each
    /// Refresh Guide, which is most of that task's time on a small server.
    /// Off by default: programmes then show their channel's logo (see ChannelLogos).
    /// </summary>
    public bool GuideProgrammePictures { get; set; }

    // ---- Stream checks ----

    public bool HealthChecksEnabled { get; set; } = true;

    /// <summary>Experimental: also run Jellyfin's ffmpeg on each stream. The built-in video check does not need it.</summary>
    public bool DeepCheckWithFfmpeg { get; set; }

    /// <summary>Save the details Jellyfin needs of each checked channel, so that opening it the first time is fast too.</summary>
    public bool SaveDetailsAhead { get; set; } = true;

    /// <summary>Treat a "finished" (VOD) playlist on a live channel as a failure.</summary>
    public bool TreatEndlistAsFailure { get; set; } = true;

    /// <summary>Consecutive failed checks before a channel is hidden.</summary>
    public int FailureThreshold { get; set; } = 2;

    public bool ExcludeFailingChannels { get; set; } = true;

    public int CheckConcurrency { get; set; } = 3;

    // ---- Duplicate check (shared with the BBC, Pluto TV and Plex TV plugins) ----

    /// <summary>Leave out channels another tuner in Jellyfin already has.</summary>
    public bool DuplicateCheck { get; set; } = true;

    /// <summary>Sources, highest priority first, one per line ("*" = every other tuner).</summary>
    public string DuplicatePriority { get; set; } = Jellyfin.Plugin.Shared.LiveTvDedupe.DedupeSettings.DefaultPriority;

    /// <summary>Only skip when the higher-priority copy works.</summary>
    public bool DuplicateRequireWorking { get; set; } = true;

    /// <summary>"Strict" or "Loose" name matching.</summary>
    public string DuplicateMatching { get; set; } = "Strict";

    /// <summary>Also match similar names when they show the same programmes.</summary>
    public bool DuplicateCompareSchedules { get; set; } = true;

    /// <summary>Channel names never skipped, one per line.</summary>
    public string DuplicateAlwaysKeep { get; set; } = string.Empty;

    /// <summary>Channel names always skipped, one per line.</summary>
    public string DuplicateAlwaysSkip { get; set; } = string.Empty;

    /// <summary>
    /// Channels other services list under another name, one <c>name here = name there</c> per line, for the duplicate
    /// check. Blank = built-in list.
    /// </summary>
    public string DuplicateSameChannels { get; set; } = string.Empty;

    /// <summary>Ids of the tuner and guide entries the plugin adds to Live TV, so it can update its own entries instead of duplicating them.</summary>
    public string RegisteredTunerId { get; set; } = string.Empty;

    public string RegisteredListingId { get; set; } = string.Empty;
}
