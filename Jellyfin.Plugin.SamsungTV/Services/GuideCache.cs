using System.Text.Json;
using System.Xml;
using Jellyfin.Plugin.SamsungTV.Configuration;
using Jellyfin.Plugin.SamsungTV.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SamsungTV.Services;

/// <summary>
/// The guide, kept here between runs. It comes as one file per region, holding about two days, and each channel refresh
/// downloads it again. A region that can't be downloaded keeps what it had. Channels without a guide, and the hours past
/// its end, get placeholder entries instead.
/// </summary>
public class GuideCache
{
    /// <summary>How long programmes stay after they end.</summary>
    private static readonly TimeSpan KeepEnded = TimeSpan.FromDays(1);

    private readonly SamsungClient _client;
    private readonly ChannelStore _store;
    private readonly ILogger<GuideCache> _logger;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _run = new(1, 1);
    private Saved _saved = new();
    private bool _loaded;

    public GuideCache(SamsungClient client, ChannelStore store, ILogger<GuideCache> logger)
    {
        _client = client;
        _store = store;
        _logger = logger;
    }

    /// <summary>What is kept on disk.</summary>
    public class Saved
    {
        public DateTimeOffset? Updated { get; set; }

        public string? Note { get; set; }

        /// <summary>Programmes by channel key, titles already taken apart (see <see cref="ProgrammeTitles"/>).</summary>
        public Dictionary<string, List<SamsungProgramme>> Channels { get; set; } = new(StringComparer.Ordinal);
    }

    public bool IsRunning => _run.CurrentCount == 0;

    /// <summary>Summary of the last update, for the settings page.</summary>
    public string? LastNote
    {
        get
        {
            EnsureLoaded();
            return _saved.Note;
        }
    }

    public DateTimeOffset? LastUpdate
    {
        get
        {
            EnsureLoaded();
            return _saved.Updated;
        }
    }

    private static string FilePath => Plugin.Instance!.StateFile("guide.json");

    private void EnsureLoaded()
    {
        lock (_lock)
        {
            if (_loaded)
            {
                return;
            }

            _loaded = true;
            try
            {
                if (File.Exists(FilePath))
                {
                    _saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(FilePath)) ?? new Saved();
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                _logger.LogWarning(ex, "Could not read the saved Samsung TV guide; starting empty");
            }
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Plugin.Instance!.StateFolder);
            string json;
            lock (_lock)
            {
                json = JsonSerializer.Serialize(_saved);
            }

            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, FilePath, true);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Could not save the Samsung TV guide");
        }
    }

    /// <summary>Hours of guide from now, as set.</summary>
    public static int Hours(PluginConfiguration cfg) => Math.Clamp(cfg.GuideHours, 1, 72);

    /// <summary>
    /// Downloads the guide of every region that has included channels. Returns how many regions were read.
    /// </summary>
    public async Task<int> UpdateAsync(CancellationToken ct)
    {
        if (!await _run.WaitAsync(0, ct).ConfigureAwait(false))
        {
            _logger.LogInformation("Samsung TV guide update already running; skipping");
            return 0;
        }

        try
        {
            EnsureLoaded();
            var cfg = Plugin.Instance!.Configuration;
            var all = _store.GetChannels();

            // All of a region's channels, not only the ticked ones, so a channel ticked later has its guide straight away.
            // Only the channels turned on are kept for a region that isn't one of yours.
            var mine = ChannelStore.ParseRegions(cfg.Regions).ToHashSet(StringComparer.Ordinal);
            var included = _store.GetViews(cfg).Where(v => v.Included).Select(v => v.Channel).ToList();
            var wanted = all.Where(c => mine.Contains(c.Region)).Concat(included).DistinctBy(c => c.Key).ToDictionary(c => c.Key, StringComparer.Ordinal);
            var regions = included.Select(c => c.Region).Distinct(StringComparer.Ordinal).ToList();
            var read = 0;
            var programmes = 0;
            var problems = new List<string>();
            foreach (var region in regions)
            {
                try
                {
                    var guide = await _client.FetchGuideAsync(region, wanted.ContainsKey, ct).ConfigureAwait(false);
                    foreach (var (key, list) in guide)
                    {
                        ProgrammeTitles.Split(wanted[key].Name, list);
                    }

                    lock (_lock)
                    {
                        foreach (var (key, list) in guide)
                        {
                            _saved.Channels[key] = list;
                        }
                    }

                    programmes += guide.Values.Sum(l => l.Count);
                    read++;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested
                                           && ex is HttpRequestException or IOException or InvalidDataException or XmlException or UriFormatException or InvalidOperationException)
                {
                    _logger.LogWarning(ex, "Could not read the Samsung TV guide for region {Region}", region);
                    problems.Add($"{region.ToUpperInvariant()}: {ex.Message}");
                }
            }

            var old = DateTimeOffset.UtcNow - KeepEnded;
            var note = $"{programmes} programmes for {string.Join(", ", regions.Select(r => r.ToUpperInvariant()))}"
                       + (problems.Count > 0 ? "; could not read " + string.Join("; ", problems) + " (the last guide stays)" : string.Empty);
            lock (_lock)
            {
                foreach (var key in _saved.Channels.Keys.ToList())
                {
                    _saved.Channels[key] = _saved.Channels[key].Where(p => p.Stop > old).ToList();
                    if (_saved.Channels[key].Count == 0 || !wanted.ContainsKey(key))
                    {
                        _saved.Channels.Remove(key);
                    }
                }

                _saved.Note = note;
                if (read > 0)
                {
                    _saved.Updated = DateTimeOffset.UtcNow;
                }
            }

            Save();
            _logger.LogInformation("Samsung TV guide update: {Note}", note);
            Activity.Add(problems.Count > 0 ? ActivityKind.Warning : ActivityKind.Refresh, "Guide update: " + note);
            return read;
        }
        finally
        {
            _run.Release();
        }
    }

    /// <summary>The guide's own programmes (no placeholders) for a channel, for the duplicate check.</summary>
    public List<SamsungProgramme> ForComparing(SamsungChannel channel)
    {
        EnsureLoaded();
        lock (_lock)
        {
            return _saved.Channels.TryGetValue(channel.Key, out var list) ? list.OrderBy(p => p.Start).ToList() : new List<SamsungProgramme>();
        }
    }

    /// <summary>
    /// The programmes for a channel from six hours ago to the end of the set hours, sorted with overlaps trimmed. Time
    /// without a guide is filled with placeholder entries named after the channel.
    /// </summary>
    public List<SamsungProgramme> ProgrammesFor(SamsungChannel channel, PluginConfiguration cfg)
    {
        var now = DateTimeOffset.UtcNow;
        var from = new DateTimeOffset(now.UtcDateTime.Date.AddHours(now.UtcDateTime.Hour), TimeSpan.Zero).AddHours(-6);
        var to = now.AddHours(Hours(cfg));

        // Trim overlaps so Jellyfin doesn't drop entries.
        var result = new List<SamsungProgramme>();
        foreach (var p in ForComparing(channel).Where(p => p.Stop > from && p.Start < to).GroupBy(p => p.Start).Select(g => g.First().Copy()))
        {
            if (result.Count > 0 && result[^1].Stop > p.Start)
            {
                if (p.Stop <= result[^1].Stop)
                {
                    continue;
                }

                result[^1].Stop = p.Start;
            }

            result.Add(p);
        }

        // Fill a channel without a guide, and any gap of an hour or more, with placeholders. Before the first programme
        // only up to now matters: what is over doesn't need one.
        var block = TimeSpan.FromMinutes(Math.Clamp(cfg.PlaceholderMinutes, 15, 360));
        var filled = new List<SamsungProgramme>();
        var at = from;
        foreach (var p in result)
        {
            if (p.Start - at >= TimeSpan.FromHours(1) && p.Start > now)
            {
                filled.AddRange(Placeholders(channel, at, p.Start, block));
            }

            at = p.Stop > at ? p.Stop : at;
        }

        if (to - at >= TimeSpan.FromHours(1))
        {
            filled.AddRange(Placeholders(channel, at, to, block));
        }

        return filled.Count == 0 ? result : result.Concat(filled).OrderBy(p => p.Start).ToList();
    }

    private static IEnumerable<SamsungProgramme> Placeholders(SamsungChannel channel, DateTimeOffset from, DateTimeOffset to, TimeSpan block)
    {
        var t = from;
        while (t < to)
        {
            // Align to the block grid (on the hour for 60-minute blocks).
            var next = new DateTimeOffset((t.UtcTicks / block.Ticks + 1) * block.Ticks, TimeSpan.Zero);
            if (next > to)
            {
                next = to;
            }

            yield return new SamsungProgramme
            {
                Start = t,
                Stop = next,
                Title = channel.Name,
                Description = string.IsNullOrWhiteSpace(channel.Summary)
                    ? "There is no guide for this channel at this time."
                    : channel.Summary + " (There is no guide for this channel at this time.)",
                Genres = new List<string> { channel.Group },
                Placeholder = true
            };
            t = next;
        }
    }

    /// <summary>For the settings page: channels with a guide, and their programmes.</summary>
    public (int Channels, int Programmes) Stats()
    {
        EnsureLoaded();
        lock (_lock)
        {
            return (_saved.Channels.Count, _saved.Channels.Values.Sum(l => l.Count));
        }
    }
}
