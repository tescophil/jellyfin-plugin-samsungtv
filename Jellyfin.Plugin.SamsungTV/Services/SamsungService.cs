using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SamsungTV.Configuration;
using Jellyfin.Plugin.SamsungTV.Models;
using Jellyfin.Plugin.Shared.LiveTvDedupe;
using Jellyfin.Plugin.Shared.Subtitles;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SamsungTV.Services;

/// <summary>
/// Orchestrates a channel refresh: fetch Samsung TV Plus's channels, check that each channel really streams, then work out which
/// channels another tuner in Jellyfin already has (the shared duplicate check, which also compares
/// the guides, so <see cref="GuideCache"/> is updated just before it).
/// </summary>
public class SamsungService
{
    /// <summary>This plugin's name in the duplicate-check priority list.</summary>
    public const string DedupeName = "Samsung";

    private readonly SamsungClient _client;
    private readonly ChannelStore _store;
    private readonly SubtitleStore _subtitles;
    private readonly HealthChecker _checker;
    private readonly StreamRemuxer _remuxer;
    private readonly FirstOpen _firstOpen;
    private readonly ChannelDedupe _dedupe;
    private readonly GuideCache _guide;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<SamsungService> _logger;
    private readonly SemaphoreSlim _run = new(1, 1);
    private int _rechecking;
    private volatile bool _lineupReady;
    private volatile bool _comparing;
    private int _detailsSaved;
    private ConcurrentQueue<string> _detailsFailed = new();

    public SamsungService(
        SamsungClient client,
        ChannelStore store,
        HealthChecker checker,
        StreamRemuxer remuxer,
        FirstOpen firstOpen,
        SubtitleStore subtitles,
        GuideCache guide,
        IServerConfigurationManager config,
        IApplicationPaths paths,
        IServiceProvider services,
        IHttpClientFactory httpFactory,
        ILogger<SamsungService> logger)
    {
        _client = client;
        _store = store;
        _checker = checker;
        _remuxer = remuxer;
        _firstOpen = firstOpen;
        _subtitles = subtitles;
        _guide = guide;
        _logger = logger;
        _httpFactory = httpFactory;
        _dedupe = new ChannelDedupe(DedupeName, config, paths, services, httpFactory, logger);
    }

    public bool IsRunning => _run.CurrentCount == 0;

    /// <summary>0-100 while a refresh runs.</summary>
    public double Progress { get; private set; }

    /// <summary>Whether the last refresh brought in a new guide.</summary>
    public bool GuideUpdated { get; private set; }

    /// <summary>Short description of the current step.</summary>
    public string Phase { get; private set; } = string.Empty;

    private sealed class Tee : IProgress<double>
    {
        private readonly SamsungService _owner;
        private readonly IProgress<double>? _inner;

        public Tee(SamsungService owner, IProgress<double>? inner)
        {
            _owner = owner;
            _inner = inner;
        }

        public void Report(double value)
        {
            _owner.Progress = value;
            _inner?.Report(value);
        }
    }

    /// <summary>First-use helper so the playlist is never empty just because no scheduled run has happened yet.</summary>
    public async Task EnsureChannelsAsync(CancellationToken ct)
    {
        if (_store.GetChannels().Count == 0)
        {
            await RefreshAsync(false, null, ct).ConfigureAwait(false);
        }
    }

    public async Task RefreshAsync(bool runHealthChecks, IProgress<double>? progress, CancellationToken ct)
    {
        if (!await _run.WaitAsync(0, ct).ConfigureAwait(false))
        {
            _logger.LogInformation("Samsung TV refresh already running; skipping");
            return;
        }

        try
        {
            Activity.Add(ActivityKind.Refresh, runHealthChecks ? "Refresh started: fetching channels and checking streams" : "Refresh started: fetching channels");
            progress = new Tee(this, progress);
            GuideUpdated = false;
            progress.Report(0);
            Phase = "Fetching channels";
            var cfg = Plugin.Instance!.Configuration;
            var run = new RunSummary { Started = DateTimeOffset.UtcNow };

            // One file holds every region. A region it doesn't have (any more) keeps the channels it had.
            var mine = ChannelStore.ParseRegions(cfg.Regions);
            var fetched = new List<SamsungChannel>();
            try
            {
                var regions = await _client.FetchRegionsAsync(ct).ConfigureAwait(false);
                var chosen = mine.Where(regions.ContainsKey)
                    .Concat(cfg.FetchAllRegions ? regions.Keys.Where(r => !mine.Contains(r)) : Array.Empty<string>())
                    .Select(r => regions[r]).ToList();
                var keys = new HashSet<string>(StringComparer.Ordinal);
                fetched.AddRange(chosen.SelectMany(r => r.Channels).Where(c => keys.Add(c.Key)));
                Activity.Add(ActivityKind.Refresh, "Channel list: " + string.Join("; ", chosen.Take(6).Select(r =>
                    $"{r.Name}: {r.Channels.Count} channels" + (r.Drm > 0 ? $" ({r.Drm} DRM-protected left out)" : string.Empty)))
                    + (chosen.Count > 6 ? $"; and {chosen.Count - 6} more regions" : string.Empty));
                var missing = mine.Where(r => !regions.ContainsKey(r) || regions[r].Channels.Count == 0).ToList();
                if (missing.Count > 0)
                {
                    run.Note = $"Samsung TV Plus has no channels for region {string.Join(", ", missing)}. Regions it has: {string.Join(", ", regions.Keys.Order(StringComparer.Ordinal))}";
                    Activity.Add(ActivityKind.Warning, run.Note);
                    fetched.AddRange(_store.GetChannels().Where(c => missing.Contains(c.Region) && keys.Add(c.Key)));
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                                       && ex is HttpRequestException or IOException or InvalidDataException or System.Text.Json.JsonException or UriFormatException or InvalidOperationException)
            {
                // Keep the previous list, so a blip does not empty the lineup.
                _logger.LogWarning(ex, "Could not fetch the Samsung TV Plus channel list");
                run.Note = "Could not fetch the channel list, so the last one is used: " + ex.Message;
                Activity.Add(ActivityKind.Error, run.Note);
                fetched = _store.GetChannels();
            }

            if (fetched.Count == 0)
            {
                run.Finished = DateTimeOffset.UtcNow;
                run.Note ??= "Samsung TV Plus returned no channels.";
                _store.SetRun(run);
                return;
            }

            _store.ReplaceChannels(fetched);
            run.Channels = fetched.Count;
            progress.Report(5);

            var included = _store.GetViews(cfg).Where(v => v.Included).Select(v => v.Channel).ToList();

            // Saved once and reused: programmes show their channel's logo when programme pictures are off.
            Phase = "Saving channel logos";
            try
            {
                var http = _httpFactory.CreateClient(MediaBrowser.Common.Net.NamedClient.Default);
                await ChannelLogos.SyncAsync(included, http, _logger, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not save channel logos");
            }

            // The duplicate check compares what similarly named channels show, so the guide comes first.
            Phase = "Downloading the TV guide";
            progress.Report(6);
            GuideUpdated = await _guide.UpdateAsync(ct).ConfigureAwait(false) > 0;

            Phase = "Looking for channels other tuners already have";
            progress.Report(8);
            await RunDuplicateCheckAsync(included, cfg, run, false, ct).ConfigureAwait(false);
            _lineupReady = true;
            progress.Report(10);

            // Opening streams is slow (see OpenGate), so channels left out as duplicates aren't checked.
            var skipped = _store.GetSkipped();
            var toCheck = included.Where(c => !skipped.ContainsKey(c.Key)).ToList();
            if (runHealthChecks && cfg.HealthChecksEnabled && toCheck.Count > 0)
            {
                Phase = "Checking streams";
                await RunHealthChecksAsync(toCheck, run, progress, ct).ConfigureAwait(false);

                // Shares what the checks found with the other plugins, and catches changes there in the meantime.
                Phase = "Looking for channels other tuners already have";
                await RunDuplicateCheckAsync(included, cfg, run, true, ct).ConfigureAwait(false);
            }

            run.Finished = DateTimeOffset.UtcNow;
            _store.SetRun(run);
            progress.Report(100);
            _logger.LogInformation(
                "Samsung TV refresh done: {Channels} channels, {Checked} checked, {Failed} failing",
                run.Channels, run.Checked, run.Failed);
            foreach (var (problem, count) in run.TopErrors ?? new Dictionary<string, int>())
            {
                Activity.Add(ActivityKind.Warning, $"Most common problem: {problem} ({count} channel{(count == 1 ? string.Empty : "s")})");
            }

            Activity.Add(ActivityKind.Refresh, $"Refresh finished: {run.Channels} channels, {run.Checked} checked, {run.Failed} failing, {_store.GetSkipped().Count} left out as duplicates");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation("Samsung TV refresh cancelled before it finished");
            Activity.Add(ActivityKind.Warning, "Refresh cancelled before it finished");
            throw;
        }
        catch (Exception ex)
        {
            // Never stop without a word: say so in the plugin's log and on the Channels tab.
            var step = string.IsNullOrEmpty(Phase) ? string.Empty : $" while {char.ToLowerInvariant(Phase[0])}{Phase[1..]}";
            _logger.LogError(ex, "Samsung TV refresh stopped{Step}", step);
            Activity.Add(ActivityKind.Error, $"Refresh stopped{step}: {ex.Message}");
            var last = _store.GetRunInfo().LastRun ?? new RunSummary();
            last.Note = $"The last refresh stopped at {DateTime.Now:HH:mm}{step}: {ex.Message}";
            _store.SetRun(last);
            throw;
        }
        finally
        {
            Phase = string.Empty;
            _run.Release();
        }
    }

    /// <summary>
    /// Runs only the duplicate check, for Jellyfin's request for the channel list, so changes in the other plugins since
    /// the last refresh count. When it takes longer than a moment it carries on in the background and Jellyfin gets the
    /// last result. Does nothing during a refresh, which ends with a check of its own.
    /// </summary>
    /// <returns>False while the very first refresh hasn't worked out the channels yet; Jellyfin is asked to come back after it.</returns>
    public async Task<bool> RecheckDuplicatesAsync(CancellationToken ct)
    {
        // On the very first refresh, wait until it is known which channels to leave out: without this, Jellyfin would get every
        // duplicate too. The check itself can be what is asking (see below), so while it runs the answer is "not yet".
        for (var i = 0; i < 180 && FirstRunBusy() && !_comparing; i++)
        {
            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        if (FirstRunBusy())
        {
            return false;
        }

        bool FirstRunBusy() => IsRunning && !_lineupReady && _store.GetRunInfo().LastRun == null;

        // Reading the other tuners' channels can make Jellyfin ask for this plugin's list again; that nested request
        // must not wait for this check.
        if (IsRunning || Interlocked.CompareExchange(ref _rechecking, 1, 0) != 0)
        {
            return true;
        }

        var check = Task.Run(async () =>
        {
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                var cfg = Plugin.Instance!.Configuration;
                var included = _store.GetViews(cfg).Where(v => v.Included).Select(v => v.Channel).ToList();
                var run = _store.GetRunInfo().LastRun;
                if (run == null || included.Count == 0)
                {
                    return;
                }

                await RunDuplicateCheckAsync(included, cfg, run, true, limit.Token).ConfigureAwait(false);
                if (!IsRunning)
                {
                    _store.SetRun(run);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Duplicate check failed; keeping the previous result");
            }
            finally
            {
                Interlocked.Exchange(ref _rechecking, 0);
            }
        });
        try
        {
            await check.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Activity.Add(ActivityKind.Info, "The duplicate check is taking a while, so Jellyfin got the channel list from the last check");
        }

        return true;
    }

    /// <summary>Tells the other plugins about changed duplicate settings, so they needn't wait for the next refresh.</summary>
    public void ShareDuplicateSettings(PluginConfiguration cfg) => _dedupe.PublishSettings(DedupeSettingsOf(cfg));

    /// <summary>The duplicate-check settings, from the plugin configuration.</summary>
    public static DedupeSettings DedupeSettingsOf(PluginConfiguration cfg) => new()
    {
        Enabled = cfg.DuplicateCheck,
        Priority = cfg.DuplicatePriority,
        RequireWorkingCopy = cfg.DuplicateRequireWorking,
        LooseMatching = string.Equals(cfg.DuplicateMatching, "Loose", StringComparison.OrdinalIgnoreCase),
        CompareSchedules = cfg.DuplicateCompareSchedules,
        OwnCopies = true,
        AlwaysKeep = cfg.DuplicateAlwaysKeep,
        AlwaysSkip = cfg.DuplicateAlwaysSkip
    };

    /// <summary>
    /// The names other services use for some of our channels, by our name, from the settings: "name here = name there"
    /// on each line. A channel on the always-keep or always-skip list keeps its own name, so those lists still find it.
    /// </summary>
    internal static Dictionary<string, string> OtherNames(PluginConfiguration cfg)
    {
        static string Key(string name) => ChannelDedupe.Compact(ChannelDedupe.Clean(name, false));
        static string[] Lines(string? text) =>
            (text ?? string.Empty).Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var listed = Lines(cfg.DuplicateAlwaysKeep).Concat(Lines(cfg.DuplicateAlwaysSkip)).Select(Key).ToHashSet(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in Lines(string.IsNullOrWhiteSpace(cfg.DuplicateSameChannels) ? SamsungDefaults.SameChannels : cfg.DuplicateSameChannels))
        {
            var parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && Key(parts[0]).Length > 0 && Key(parts[1]).Length > 0 && !listed.Contains(Key(parts[0])))
            {
                names[Key(parts[0])] = parts[1];
            }
        }

        return names;
    }

    /// <summary>
    /// Publishes our check results for the other plugins, then works out which of our channels a higher-priority
    /// tuner already has working. Other tuners and their channels are only read, never changed.
    /// </summary>
    private async Task RunDuplicateCheckAsync(List<SamsungChannel> included, PluginConfiguration cfg, RunSummary run, bool recheck, CancellationToken ct)
    {
        _comparing = true;
        try
        {
            await CompareAsync(included, cfg, run, recheck, ct).ConfigureAwait(false);
        }
        finally
        {
            _comparing = false;
        }
    }

    /// <summary>
    /// Tells the other plugins which channels this one has and that it gives way to them, before they can ask. Without it
    /// they open every channel of the same name here to see if it works, which soon gets this server refused.
    /// </summary>
    public void ShareChannels()
    {
        try
        {
            var cfg = Plugin.Instance!.Configuration;
            var skipped = _store.GetSkipped();
            var ours = ToShare(_store.GetViews(cfg).Where(v => v.Included).Select(v => v.Channel).ToList(), cfg);
            foreach (var c in ours.Where(c => skipped.ContainsKey(c.Key)))
            {
                (c.LeftOut, c.Published) = (c.Published, false);
            }

            _dedupe.Publish(ours, cfg.RegisteredTunerId, DedupeSettingsOf(cfg));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not share the channels with the other plugins");
        }
    }

    private List<DedupeChannel> ToShare(List<SamsungChannel> included, PluginConfiguration cfg)
    {
        var health = _store.GetHealth();
        var otherNames = OtherNames(cfg);
        return included.Select(c => new DedupeChannel
        {
            Key = c.Key,
            Name = otherNames.GetValueOrDefault(ChannelDedupe.Compact(ChannelDedupe.Clean(c.Name, false)), c.Name),
            GuideIds = new List<string> { PlaylistBuilder.TvgId(c) },
            Working = health.TryGetValue(c.Key, out var h) && h.LastChecked != null ? h.Healthy : null,
            Published = !ChannelStore.IsHidden(cfg, health, c.Key)
        }).ToList();
    }

    private async Task CompareAsync(List<SamsungChannel> included, PluginConfiguration cfg, RunSummary run, bool recheck, CancellationToken ct)
    {
        var ours = ToShare(included, cfg);
        var settings = DedupeSettingsOf(cfg);
        if (!settings.Enabled)
        {
            _store.SetSkipped(Array.Empty<SkippedChannel>());
            _dedupe.Publish(ours, cfg.RegisteredTunerId, settings);
            return;
        }

        try
        {
            var byKey = included.ToDictionary(c => c.Key, StringComparer.Ordinal);
            async Task<IReadOnlyList<DedupeProgramme>> ScheduleOf(DedupeChannel ch, CancellationToken token) =>
                await Task.FromResult(_guide.ForComparing(byKey[ch.Key]).Select(p => new DedupeProgramme
                {
                    Start = p.Start, Stop = p.Stop, Title = p.Title, SubTitle = p.SubTitle, Season = p.Season, Episode = p.Episode
                }).ToList()).ConfigureAwait(false);
            var result = await _dedupe.FindSkipsAsync(ours, settings, cfg.RegisteredTunerId, ScheduleOf, ct).ConfigureAwait(false);
            var skipped = result.Skipped.Select(s => new SkippedChannel
            {
                Key = s.Key,
                Name = byKey[s.Key].Name,
                MatchedBy = s.MatchedBy,
                OtherName = s.OtherName,
                OtherSource = s.OtherSource,
                Reason = s.Reason
            }).ToList();
            var before = _store.GetSkipped().Keys.ToHashSet(StringComparer.Ordinal);
            _store.SetSkipped(skipped);
            ChannelDedupe.Mark(ours, result.Skipped);
            _dedupe.Publish(ours, cfg.RegisteredTunerId, settings);
            run.DuplicateNotes = result.Sources.Count + result.Notes.Count == 0
                ? new List<string> { "No other tuners in Live TV" }
                : result.Sources.Concat(result.Notes).ToList();
            run.DuplicatesKept = result.Kept.Select(k => byKey[k.Key].Name + ": " + k.Reason).ToList();
            if (recheck && before.SetEquals(skipped.Select(s => s.Key)))
            {
                return;
            }

            Activity.Add(ActivityKind.Refresh, $"Duplicate check: {skipped.Count} channels left out; other sources: {string.Join("; ", run.DuplicateNotes)}");
            foreach (var s in skipped.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
            {
                Activity.Add(ActivityKind.Info, "Left out as a duplicate: " + s.Reason, s.Name);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Keep the previous verdicts rather than suddenly adding every duplicate back.
            _logger.LogWarning(ex, "Duplicate check failed; keeping the previous result");
            Activity.Add(ActivityKind.Warning, "Duplicate check failed, previous result kept: " + ex.Message);
            run.DuplicateNotes = new List<string> { "Check failed: " + ex.Message };
        }
    }

    private async Task RunHealthChecksAsync(List<SamsungChannel> channels, RunSummary run, IProgress<double> progress, CancellationToken ct)
    {
        var cfg = Plugin.Instance!.Configuration;
        var results = new ConcurrentDictionary<string, (bool Ok, string? Error)>();
        var subtitles = new ConcurrentDictionary<string, SubtitleScan>();
        var samples = new ConcurrentDictionary<string, ConcurrentBag<string>>();
        using var gate = new SemaphoreSlim(Math.Clamp(cfg.CheckConcurrency, 1, 16));
        var done = 0;
        var total = channels.Count;
        (_detailsSaved, _detailsFailed) = (0, new ConcurrentQueue<string>());

        await Task.WhenAll(channels.Select(async channel =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var trace = new StringBuilder();
                var (ok, error) = await CheckWithRetryAsync(channel, cfg, trace, subtitles.GetOrAdd(channel.Key, k => NewScan(k)), ct).ConfigureAwait(false);
                var clean = error == null ? null : SamsungClient.Sanitize(error);
                results[channel.Key] = (ok, clean);
                if (!ok && clean != null)
                {
                    var bag = samples.GetOrAdd(clean, _ => new ConcurrentBag<string>());
                    if (bag.Count < 2)
                    {
                        bag.Add($"### {channel.Name} ({channel.Key}) -> {clean}\n{trace}");
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Health check skipped for {Channel}", channel.Name);
            }
            finally
            {
                gate.Release();
                var n = Interlocked.Increment(ref done);
                Phase = $"Checking streams ({n} of {total})";
                progress.Report(10 + (85.0 * n / total));
            }
        })).ConfigureAwait(false);

        if (_detailsSaved > 0 || !_detailsFailed.IsEmpty)
        {
            Activity.Add(ActivityKind.Refresh, $"Saved the details of {_detailsSaved} channel{(_detailsSaved == 1 ? string.Empty : "s")} for Jellyfin, so opening them the first time is fast"
                + (_detailsFailed.IsEmpty ? string.Empty : $"; {_detailsFailed.Count} didn't work and will be tried at the next check: {string.Join(", ", _detailsFailed.Order(StringComparer.OrdinalIgnoreCase).Take(20))}"));
        }

        // Which channels have subtitles, from the same playlists and segments and a look into the WebVTT tracks.
        _subtitles.Update(subtitles, DateTime.UtcNow);
        Activity.Add(ActivityKind.Refresh, _subtitles.Summary(channels.Select(c => c.Key)));
        foreach (var example in channels.Where(c => subtitles.TryGetValue(c.Key, out var s) && s.Example != null)
                     .Select(c => (c.Name, Scan: subtitles[c.Key])).DistinctBy(e => string.Join(",", e.Scan.Tracks.Select(t => t.Format).Distinct())).Take(4))
        {
            Activity.Add(ActivityKind.Info, "Subtitle track as listed: " + example.Scan.Example, example.Name);
        }

        foreach (var (channel, message) in SubtitleScan.TextReport(channels.Where(c => subtitles.ContainsKey(c.Key)).Select(c => (c.Name, subtitles[c.Key]))))
        {
            Activity.Add(channel == null ? ActivityKind.Refresh : ActivityKind.Info, message, channel);
        }

        // Network errors, timeouts or 401/403/429 on most channels point at our connection, not the channels.
        var all = results.ToDictionary(k => k.Key, v => v.Value);
        var systemic = all.Values.Count(v => !v.Ok && v.Error != null && IsSystemic(v.Error));
        var unreliable = all.Count >= 10 && systemic > all.Count * 0.5;
        if (!unreliable)
        {
            // Being asked to slow down says nothing about the channel: keep what the last check found.
            var refused = all.Where(kv => kv.Value.Error?.StartsWith("HTTP 429", StringComparison.Ordinal) == true).Select(kv => kv.Key).ToList();
            refused.ForEach(key => all.Remove(key));
            if (refused.Count > 0)
            {
                Activity.Add(ActivityKind.Refresh, $"{refused.Count} channel{(refused.Count == 1 ? string.Empty : "s")} not checked this time (too many requests); the last result stays: "
                    + string.Join(", ", channels.Where(c => refused.Contains(c.Key)).Select(c => c.Name).Take(20)));
            }
        }

        run.Checked = all.Count;
        run.TopErrors = all.Values
            .Where(v => !v.Ok && v.Error != null)
            .GroupBy(v => v.Error!)
            .OrderByDescending(g => g.Count())
            .Take(5)
            .ToDictionary(g => g.Key, g => g.Count());
        run.Samples = samples
            .OrderByDescending(kv => results.Values.Count(v => v.Error == kv.Key))
            .Take(5)
            .SelectMany(kv => kv.Value)
            .Select(SamsungClient.Sanitize)
            .ToList();

        var deepFailed = all.Values.Count(v => !v.Ok && v.Error != null && v.Error.StartsWith("no decodable video", StringComparison.Ordinal));
        var reachedDeep = deepFailed + all.Values.Count(v => v.Ok);

        if (!unreliable && cfg.DeepCheckWithFfmpeg && deepFailed >= 10 && deepFailed > reachedDeep * 0.8)
        {
            foreach (var key in all.Where(kv => !kv.Value.Ok && kv.Value.Error != null
                                                && kv.Value.Error.StartsWith("no decodable video", StringComparison.Ordinal))
                         .Select(kv => kv.Key).ToList())
            {
                all[key] = (true, null);
            }

            run.Note = $"ffmpeg could not decode {deepFailed} of {reachedDeep} channels whose streams otherwise look fine, so the ffmpeg result was ignored this run.";
            _logger.LogWarning("{Note}", run.Note);
        }

        run.Failed = all.Count(r => !r.Value.Ok);
        _store.ApplyHealth(all, !unreliable);
        run.HealthResultsApplied = !unreliable;

        if (unreliable)
        {
            run.Note = $"{systemic} of {all.Count} checks hit network or access errors - looks like a connection problem (or a DNS blocker), so channels were NOT hidden.";
            _logger.LogWarning("{Note} Most common problems: {Errors}", run.Note, string.Join("; ", run.TopErrors.Select(e => $"{e.Key} x{e.Value}")));
        }

        // A DNS blocker answers with an address that refuses every connection.
        var refusing = all.Values.Select(v => Regex.Match(v.Error ?? string.Empty, @"refused \(([^:)]+)")).Where(m => m.Success)
            .GroupBy(m => m.Groups[1].Value).OrderByDescending(g => g.Count()).ToList();
        if (refusing.Count > 0)
        {
            Activity.Add(ActivityKind.Warning, "Connections refused by " + string.Join(", ", refusing.Take(5).Select(g => $"{g.Key} ({g.Count()} channels)"))
                + ". If you use a DNS blocker such as AdGuard or Pi-hole, allow it there");
        }

        var names = channels.GroupBy(c => c.Key).ToDictionary(g => g.Key, g => g.First().Name);
        foreach (var (key, result) in all.Where(kv => !kv.Value.Ok)
                     .OrderBy(kv => names.GetValueOrDefault(kv.Key, kv.Key), StringComparer.OrdinalIgnoreCase))
        {
            Activity.Add(ActivityKind.Warning, "Stream check failed: " + (result.Error ?? "unknown problem"), names.GetValueOrDefault(key, key));
        }

        if (!string.IsNullOrEmpty(run.Note))
        {
            Activity.Add(ActivityKind.Warning, run.Note);
        }
    }

    /// <summary>A scan for one channel's check. It looks for words in a WebVTT track unless some were seen lately.</summary>
    private SubtitleScan NewScan(string key) =>
        new() { ReadText = _subtitles.NeedsText(key, DateTime.UtcNow) };

    /// <summary>"Empty playlist"-type answers and timeouts get one more try a couple of seconds later.</summary>
    private async Task<(bool Ok, string? Error)> CheckWithRetryAsync(
        SamsungChannel channel, PluginConfiguration cfg, StringBuilder trace, SubtitleScan subtitles, CancellationToken ct)
    {
        try
        {
            var url = await _client.OpenAsync(channel, true, ct).ConfigureAwait(false);
            var result = await _checker.CheckAsync(url, cfg.TreatEndlistAsFailure, cfg.DeepCheckWithFfmpeg, ct, trace, subtitles).ConfigureAwait(false);
            if (!result.Ok && result.Error != null && IsRetryable(result.Error))
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                trace.AppendLine("--- first attempt: " + result.Error + " -> retrying ---");
                url = await _client.OpenAsync(channel, true, ct).ConfigureAwait(false);
                result = await _checker.CheckAsync(url, cfg.TreatEndlistAsFailure, cfg.DeepCheckWithFfmpeg, ct, trace, subtitles).ConfigureAwait(false);
            }

            if (result.Ok && cfg.SaveDetailsAhead)
            {
                await SaveDetailsAsync(channel, url, cfg, ct).ConfigureAwait(false);
            }

            return result;
        }
        catch (HttpRequestException ex)
        {
            return (false, ex.StatusCode == null ? "network error: " + ex.Message : ex.Message);
        }
    }

    /// <summary>
    /// Saves what Jellyfin needs to know before it plays the channel, from the session the check has just opened. Somebody
    /// watching comes first: then it is left to the next check.
    /// </summary>
    private async Task SaveDetailsAsync(SamsungChannel channel, string url, PluginConfiguration cfg, CancellationToken ct)
    {
        if (ActiveStreams.Any)
        {
            return;
        }

        try
        {
            var configured = cfg.ServerBaseUrl?.Trim().TrimEnd('/');
            var opening = _firstOpen.BeginAhead(
                LiveTvRegistrar.PlaylistPath,
                server => PlaylistBuilder.StreamUrl(string.IsNullOrEmpty(configured) ? server : configured, cfg, channel),
                channel.Name);
            if (await _remuxer.SaveDetailsAsync(url, channel.Name, opening, ct).ConfigureAwait(false) is { } saved)
            {
                if (saved)
                {
                    Interlocked.Increment(ref _detailsSaved);
                }
                else
                {
                    _detailsFailed.Enqueue(channel.Name);
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // It says nothing about whether the channel works.
            _logger.LogDebug(ex, "Could not save the details of {Channel} ahead", channel.Name);
        }
    }

    private static bool IsRetryable(string error) =>
        error.StartsWith("playlist has no segments", StringComparison.Ordinal)
        || error == "timed out"
        || error.StartsWith("network error", StringComparison.Ordinal)
        || error.StartsWith("HTTP 5", StringComparison.Ordinal)
        || error.StartsWith("HTTP 401", StringComparison.Ordinal)
        || error.StartsWith("HTTP 429", StringComparison.Ordinal);

    private static bool IsSystemic(string error) =>
        error.StartsWith("network error", StringComparison.Ordinal)
        || error == "timed out"
        || error.StartsWith("HTTP 401", StringComparison.Ordinal)
        || error.StartsWith("HTTP 403", StringComparison.Ordinal)
        || error.StartsWith("HTTP 429", StringComparison.Ordinal);
}
