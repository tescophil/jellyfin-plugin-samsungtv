using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Jellyfin.Plugin.SamsungTV.Configuration;
using Jellyfin.Plugin.SamsungTV.Models;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SamsungTV.Services;

/// <summary>One region (country) of the channel list.</summary>
/// <param name="Code">Its code, such as "gb".</param>
/// <param name="Name">Its name, such as "United Kingdom".</param>
/// <param name="Channels">Its channels, without the DRM-protected ones.</param>
/// <param name="Drm">How many DRM-protected channels were left out.</param>
public sealed record SamsungRegion(string Code, string Name, List<SamsungChannel> Channels, int Drm);

/// <summary>
/// Reads Samsung TV Plus. Samsung has no public service for it, so the channel list, the guide and the stream addresses
/// come from the lists Matt Huisman publishes at i.mjh.nz, which are renewed several times a day. No account is needed.
/// </summary>
public partial class SamsungClient
{
    /// <summary>The turn every stream waits for before it is opened.</summary>
    private static readonly OpenGate Gate = new();

    /// <summary>Doesn't follow redirects: where the stream address points is all that is wanted from it.</summary>
    private static readonly HttpClient Opener = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<SamsungClient> _logger;

    public SamsungClient(IHttpClientFactory httpFactory, ILogger<SamsungClient> logger)
    {
        _httpFactory = httpFactory;
        _logger = logger;
    }

    private static PluginConfiguration Cfg => Plugin.Instance!.Configuration;

    /// <summary>User-Agent to send; configurable in the plugin settings.</summary>
    public static string UserAgent => Pick(Plugin.Instance?.Configuration.UserAgent, SamsungDefaults.UserAgent);

    /// <summary>How long one download may take.</summary>
    internal static TimeSpan DownloadTimeout { get; set; } = TimeSpan.FromMinutes(2);

    private static string Pick(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    /// <summary>
    /// Shortens the session details in stream addresses, and removes keys, before a message is stored or shown.
    /// </summary>
    public static string Sanitize(string message) => Secrets().Replace(message, "$1=...");

    [GeneratedRegex(@"(?i)\b(key|token|jwt|sid|session_?id|psid|ifa|did|device_?id|hdnts|hdntl|signature|policy)=[^&\s""']+")]
    private static partial Regex Secrets();

    // ---------------------------------------------------------------- downloads

    /// <summary>The addresses to try for a file: the one in the settings, or the built-in one and then its copy on GitHub.</summary>
    internal static string[] Addresses(string? set, string standard, string backup) =>
        string.IsNullOrWhiteSpace(set) ? [standard, backup] : [set.Trim()];

    /// <summary>Downloads a file, unpacking it when it is gzipped, from the first address that answers.</summary>
    private async Task<MemoryStream> DownloadAsync(string[] addresses, CancellationToken ct)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                return await DownloadAsync(addresses[i], ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (i + 1 < addresses.Length && !ct.IsCancellationRequested
                                       && ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
            {
                _logger.LogWarning("Could not read {Url} ({Error}); trying the copy at {Backup}", addresses[i], ex.Message, addresses[i + 1]);
                Activity.Add(ActivityKind.Warning, $"{new Uri(addresses[i]).Host} didn't answer ({ex.Message}); trying the copy at {new Uri(addresses[i + 1]).Host}");
            }
        }
    }

    private async Task<MemoryStream> DownloadAsync(string url, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(DownloadTimeout);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            var http = _httpFactory.CreateClient(NamedClient.Default);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, wait.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"{new Uri(url).Host} answered HTTP {(int)resp.StatusCode}");
            }

            var raw = new MemoryStream();
            await resp.Content.CopyToAsync(raw, wait.Token).ConfigureAwait(false);
            raw.Position = 0;
            return Unpack(raw);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException($"{new Uri(url).Host} didn't finish within {DownloadTimeout.TotalSeconds:0} seconds", ex);
        }
    }

    /// <summary>Unpacks a gzipped file; anything else comes back as it is.</summary>
    internal static MemoryStream Unpack(MemoryStream raw)
    {
        if (raw.Length < 2 || raw.GetBuffer()[0] != 0x1F || raw.GetBuffer()[1] != 0x8B)
        {
            return raw;
        }

        var plain = new MemoryStream();
        using (var gzip = new GZipStream(raw, CompressionMode.Decompress))
        {
            gzip.CopyTo(plain);
        }

        plain.Position = 0;
        return plain;
    }

    // ---------------------------------------------------------------- channels

    /// <summary>The channels of every region, by region code. One download holds them all.</summary>
    public async Task<Dictionary<string, SamsungRegion>> FetchRegionsAsync(CancellationToken ct)
    {
        using var json = await DownloadAsync(
            Addresses(Cfg.ChannelsUrl, SamsungDefaults.ChannelsUrl, SamsungDefaults.ChannelsBackupUrl), ct).ConfigureAwait(false);
        return ParseRegions(json);
    }

    internal static Dictionary<string, SamsungRegion> ParseRegions(Stream json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = new Dictionary<string, SamsungRegion>(StringComparer.OrdinalIgnoreCase);
        var pattern = Str(doc.RootElement, "slug") ?? "stvp-{id}";
        if (!doc.RootElement.TryGetProperty("regions", out var regions) || regions.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("the channel list has no regions");
        }

        foreach (var region in regions.EnumerateObject())
        {
            var code = region.Name.ToLowerInvariant();
            var channels = new List<SamsungChannel>();
            var drm = 0;
            if (region.Value.TryGetProperty("channels", out var list) && list.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in list.EnumerateObject())
                {
                    if (!string.IsNullOrEmpty(Str(item.Value, "license_url")))
                    {
                        // DRM-protected streams can't be repackaged; leave them out.
                        drm++;
                        continue;
                    }

                    var name = TidyName(Str(item.Value, "name") ?? item.Name);
                    channels.Add(new SamsungChannel
                    {
                        Key = item.Name,
                        Slug = pattern.Replace("{id}", item.Name, StringComparison.Ordinal),
                        Region = code,
                        Name = name,
                        Number = int.TryParse(Str(item.Value, "chno"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n is > 0 and < 99999 ? n : 0,
                        Group = Pick(Str(item.Value, "group"), "Samsung TV"),
                        Logo = Str(item.Value, "logo"),
                        Summary = Str(item.Value, "description")
                    });
                }
            }

            result[code] = new SamsungRegion(code, Str(region.Value, "name") ?? code.ToUpperInvariant(), channels, drm);
        }

        return result;
    }

    /// <summary>
    /// A channel's name without the maker's advert at its end: "Pointless UK: 'Powered by Banijay'" is "Pointless UK".
    /// </summary>
    internal static string TidyName(string name)
    {
        name = Spaces().Replace(name, " ").Trim();
        var tidy = PoweredBy().Replace(name, string.Empty).Trim();
        return tidy.Length > 0 ? tidy : name;
    }

    [GeneratedRegex(@"[\s:\-–|]*['""‘“(]?\s*powered by [^'""’”)]+['""’”)]?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex PoweredBy();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    // ---------------------------------------------------------------- guide

    /// <summary>
    /// A region's guide, about two days of it, for the channels <paramref name="wanted"/> says yes to. One download
    /// holds the whole region.
    /// </summary>
    public async Task<Dictionary<string, List<SamsungProgramme>>> FetchGuideAsync(string region, Func<string, bool> wanted, CancellationToken ct)
    {
        var addresses = Addresses(Cfg.GuideUrl, SamsungDefaults.GuideUrl, SamsungDefaults.GuideBackupUrl)
            .Select(a => a.Replace("{region}", region, StringComparison.OrdinalIgnoreCase)).ToArray();
        using var xml = await DownloadAsync(addresses, ct).ConfigureAwait(false);
        return await ParseGuideAsync(xml, wanted, ct).ConfigureAwait(false);
    }

    /// <summary>Reads an XMLTV guide one element at a time, so a big one needs little memory.</summary>
    internal static async Task<Dictionary<string, List<SamsungProgramme>>> ParseGuideAsync(Stream xml, Func<string, bool> wanted, CancellationToken ct)
    {
        var guide = new Dictionary<string, List<SamsungProgramme>>(StringComparer.Ordinal);
        using var reader = XmlReader.Create(xml, new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        await reader.MoveToContentAsync().ConfigureAwait(false);
        await reader.ReadAsync().ConfigureAwait(false);
        while (!reader.EOF)
        {
            ct.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element)
            {
                await reader.ReadAsync().ConfigureAwait(false);
                continue;
            }

            var channel = reader.Name == "programme" ? reader.GetAttribute("channel") : null;
            if (channel == null || !wanted(channel) || Time(reader.GetAttribute("start")) is not { } start
                || Time(reader.GetAttribute("stop")) is not { } stop || stop <= start)
            {
                await reader.SkipAsync().ConfigureAwait(false);
                continue;
            }

            var x = (XElement)await XNode.ReadFromAsync(reader, ct).ConfigureAwait(false);
            var genres = x.Elements("category")
                .SelectMany(c => c.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var title = Spaces().Replace(x.Element("title")?.Value ?? string.Empty, " ").Trim();
            (guide.TryGetValue(channel, out var list) ? list : guide[channel] = new List<SamsungProgramme>()).Add(new SamsungProgramme
            {
                Start = start,
                Stop = stop,
                Title = title.Length > 0 ? title : "Untitled",
                Description = x.Element("desc")?.Value,
                Icon = (string?)x.Element("icon")?.Attribute("src"),
                Genres = genres
            });
        }

        return guide;
    }

    /// <summary>An XMLTV time: "20261229073500 +0000". No offset means UTC.</summary>
    private static DateTimeOffset? Time(string? text)
    {
        text = text?.Trim();
        if (text is { Length: 14 })
        {
            text += " +0000";
        }

        return DateTimeOffset.TryParseExact(text, "yyyyMMddHHmmss zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
    }

    // ---------------------------------------------------------------- streams

    /// <summary>
    /// The channel's address in the stream service, which redirects to a new session of the channel's HLS stream each time.
    /// </summary>
    public static string StreamUrl(SamsungChannel channel) =>
        Pick(Cfg.StreamUrl, SamsungDefaults.StreamUrl)
            .Replace("{slug}", Uri.EscapeDataString(channel.Slug), StringComparison.OrdinalIgnoreCase)
            .Replace("{id}", Uri.EscapeDataString(channel.Key), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Opens a new session of a channel and returns the address of its HLS stream. The service refuses a client that asks too
    /// often, so this waits for its turn, and tries again when it is refused all the same.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <param name="check">Whether it is for a stream check, which gives way to somebody opening a channel.</param>
    /// <param name="ct">Stops the wait.</param>
    public async Task<string> OpenAsync(SamsungChannel channel, bool check, CancellationToken ct)
    {
        var url = StreamUrl(channel);
        var host = new Uri(url).Host;
        for (var attempt = 1; ; attempt++)
        {
            await Gate.WaitAsync(check, ct).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            HttpResponseMessage answer;
            try
            {
                answer = await Opener.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new HttpRequestException($"{host} didn't answer", ex);
            }

            using var resp = answer;
            if (resp.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            {
                Gate.Close(resp.Headers.RetryAfter?.Delta);
                _logger.LogDebug("{Host} refused {Channel}: too many requests (try {Attempt})", host, channel.Name, attempt);
                if (attempt < 4)
                {
                    continue;
                }
            }

            if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is { } to)
            {
                return new Uri(new Uri(url), to).AbsoluteUri;
            }

            return resp.IsSuccessStatusCode ? url
                : throw new HttpRequestException($"HTTP {(int)resp.StatusCode} from {host}", null, resp.StatusCode);
        }
    }

    private static string? Str(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v))
        {
            return null;
        }

        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.ToString(),
            _ => null
        };
    }
}
