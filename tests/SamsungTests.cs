using System.IO.Compression;
using System.Text;
using Jellyfin.Plugin.SamsungTV.Configuration;
using Jellyfin.Plugin.SamsungTV.Models;
using Jellyfin.Plugin.SamsungTV.Services;
using Xunit;

namespace Jellyfin.Plugin.SamsungTV.Tests;

public class SamsungTests
{
    [Theory]
    [InlineData("Bangkok Airport - S01 E02", "Bangkok Airport", null, 1, 2)]
    [InlineData("Wahlburgers - S3:E1 Wedding Bliss and Big Papi Hits", "Wahlburgers", "Wedding Bliss and Big Papi Hits", 3, 1)]
    [InlineData("S2 E2 Driving Miss Sadie", "My Channel", "Driving Miss Sadie", 2, 2)]
    [InlineData("Escape to Nature S01E27", "Escape to Nature", null, 1, 27)]
    [InlineData("SunnyBunnies S4 EP26", "SunnyBunnies", null, 4, 26)]
    [InlineData("8 Out Of 10 Cats Season 13 - Episode 12", "8 Out Of 10 Cats", null, 13, 12)]
    [InlineData("Deadly Women Season 08 - Heartless", "Deadly Women", "Heartless", 8, null)]
    [InlineData("Outback Vet S2 - \"Parvo Puppy\"", "Outback Vet", "Parvo Puppy", 2, null)]
    [InlineData("Hawaii: Paradise in the Pacific - Hawaii: Paradise in the Pacific S01 E01", "Hawaii: Paradise in the Pacific", null, 1, 1)]
    [InlineData("Pointless - Episode 16", "Pointless", "Episode 16", null, null)]
    [InlineData("The Heirs Ep.14", "The Heirs", "Episode 14", null, null)]
    [InlineData("Episode 9", "My Channel", "Episode 9", null, null)]
    [InlineData("Sin City 2: A Dame to Kill For", "Sin City 2: A Dame to Kill For", null, null, null)]
    [InlineData("New Year's Eve (2017) with Hugh Jackman", "New Year's Eve (2017) with Hugh Jackman", null, null, null)]
    [InlineData("Beaumanor Hall - Part 2", "Beaumanor Hall - Part 2", null, null, null)]
    [InlineData("24", "24", null, null, null)]
    public void TitlesAreTakenApart(string title, string show, string? name, int? season, int? episode)
    {
        var p = new SamsungProgramme { Title = title };
        ProgrammeTitles.Split("My Channel", [p]);
        Assert.Equal((show, name, season, episode), (p.Title, p.SubTitle, p.Season, p.Episode));
    }

    [Fact]
    public void ADashIsAnEpisodeOnlyWhenTheShowHasMore()
    {
        var titles = new[] { "Pokémon - Meowth Rules!", "Pokémon - The Lost Lapras", "Pokémon - Hello Again - Part 2", "Mission - Impossible" };
        var programmes = titles.Select(t => new SamsungProgramme { Title = t }).ToList();
        ProgrammeTitles.Split("Kids", programmes);
        Assert.Equal(["Pokémon", "Pokémon", "Pokémon", "Mission - Impossible"], programmes.Select(p => p.Title));
        Assert.Equal(["Meowth Rules!", "The Lost Lapras", "Hello Again - Part 2", null], programmes.Select(p => p.SubTitle));
    }

    [Theory]
    [InlineData("Pointless UK: 'Powered by Banijay'", "Pointless UK")]
    [InlineData("Highway Thru Hell : Powered by Banijay", "Highway Thru Hell")]
    [InlineData("Deadly Women: powered by Banijay", "Deadly Women")]
    [InlineData("Wipeout Xtra Powered by Banijay", "Wipeout Xtra")]
    [InlineData("Sky News", "Sky News")]
    public void AdvertsAreCutFromNames(string name, string tidy) => Assert.Equal(tidy, SamsungClient.TidyName(name));

    [Fact]
    public void DrmChannelsAreLeftOut()
    {
        const string Json = """
            {"slug":"stvp-{id}","regions":{"gb":{"name":"United Kingdom","channels":{
              "GB1":{"name":"One","chno":4001,"group":"News","logo":"http://x/1.png"},
              "GB2":{"name":"Two","chno":99999,"group":"","license_url":""},
              "GB3":{"name":"Locked","chno":4003,"group":"Drama","license_url":"https://drm"}}}}}
            """;
        var gb = SamsungClient.ParseRegions(new MemoryStream(Encoding.UTF8.GetBytes(Json)))["GB"];
        Assert.Equal(1, gb.Drm);
        Assert.Equal([("GB1", "stvp-GB1", 4001, "News"), ("GB2", "stvp-GB2", 0, "Samsung TV")], gb.Channels.Select(c => (c.Key, c.Slug, c.Number, c.Group)));
    }

    [Fact]
    public async Task TheGuideIsReadGzippedOrNot()
    {
        const string Xml = """
            <?xml version="1.0" encoding="UTF-8"?><!DOCTYPE tv SYSTEM "xmltv.dtd"><tv><channel id="GB1"><display-name>One</display-name></channel>
            <programme channel="GB1" start="20261229073500 +0000" stop="20261229101103 +0000"><title>A  Show</title><desc>D</desc><category>Entertainment,Sports</category><icon src="http://x/a.jpg"/></programme><programme channel="GB9" start="20261229073500 +0000" stop="20261229101103 +0000"><title>B</title></programme></tv>
            """;
        var packed = new MemoryStream();
        await using (var gzip = new GZipStream(packed, CompressionMode.Compress, true))
        {
            gzip.Write(Encoding.UTF8.GetBytes(Xml));
        }

        packed.Position = 0;
        foreach (var file in new[] { packed, Plain(Xml) })
        {
            var guide = await SamsungClient.ParseGuideAsync(SamsungClient.Unpack(file), k => k == "GB1", CancellationToken.None);
            var p = Assert.Single(Assert.Single(guide).Value);
            Assert.Equal(("A Show", "D", "http://x/a.jpg", 7), (p.Title, p.Description, p.Icon, p.Start.Hour));
            Assert.Equal(["Entertainment", "Sports"], p.Genres);
        }
    }

    [Fact]
    public void OtherNamesLeaveTheAlwaysKeepListAlone()
    {
        var cfg = new PluginConfiguration();
        Assert.Equal("Rally TV", SamsungService.OtherNames(cfg)["rallytvfastplus"]);
        cfg.DuplicateAlwaysKeep = "Rally.TV FAST+";
        Assert.DoesNotContain("rallytvfastplus", SamsungService.OtherNames(cfg).Keys);
        cfg.DuplicateSameChannels = "A = B\nnonsense";
        Assert.Equal(["a"], SamsungService.OtherNames(cfg).Keys);
    }

    [Theory]
    [InlineData("uk", "gb")]
    [InlineData("GB\nie", "gb,ie")]
    [InlineData("gb, us;gb", "gb,us")]
    [InlineData("", "gb")]
    public void RegionsAreRead(string text, string codes) => Assert.Equal(codes, string.Join(",", ChannelStore.ParseRegions(text)));

    [Fact]
    public async Task TheGateKeepsToTheLimit_AndLetsAViewerPastTheChecks()
    {
        var window = TimeSpan.FromMilliseconds(600);
        var gate = new OpenGate { Window = window };
        var times = new List<DateTime>();
        async Task Pass(bool check)
        {
            await gate.WaitAsync(check, CancellationToken.None);
            lock (times)
            {
                times.Add(DateTime.UtcNow);
            }
        }

        var started = DateTime.UtcNow;
        var checks = Enumerable.Range(0, 8).Select(_ => Pass(true)).ToList();
        await Task.WhenAll(checks.Take(3));
        await Pass(false);
        Assert.True(DateTime.UtcNow - started < window / 2, "the viewer had to wait");
        await Task.WhenAll(checks);
        var sorted = times.Order().ToList();
        Assert.All(Enumerable.Range(0, sorted.Count - 4), i => Assert.True(sorted[i + 4] - sorted[i] >= window * 0.9));
    }

    [Fact]
    public async Task ARefusalClosesTheGate()
    {
        var gate = new OpenGate();
        gate.Close(TimeSpan.FromMilliseconds(100));
        var started = DateTime.UtcNow;
        await gate.WaitAsync(false, CancellationToken.None);
        Assert.InRange((DateTime.UtcNow - started).TotalSeconds, 1, 3);
    }

    private static MemoryStream Plain(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return new MemoryStream(bytes, 0, bytes.Length, true, true);
    }

    /// <summary>The page's logos go through the plugin, with a signature its picture endpoint accepts.</summary>
    [Fact]
    public void PageLogosGoThroughThePlugin()
    {
        const string logo = "https://resizer.example/resize?url=https://logos.example/a.png&h=250";
        var page = GuideImages.PageLogo("secret", logo)!;
        Assert.StartsWith("/SamsungTV/image?u=", page);
        var query = page[(page.IndexOf('?') + 1)..].Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        Assert.Equal(logo, query["u"]);
        Assert.True(GuideImages.SignatureOk("secret", query["u"], query["s"]));
        Assert.Null(GuideImages.PageLogo("secret", null));
        Assert.Null(GuideImages.PageLogo("secret", "not an address"));
    }

    /// <summary>Samsung's logo resizer refuses everyone, so logos come from the original it was given.</summary>
    [Theory]
    [InlineData("https://tvpdotcomdynamiclogopeu.samsungcloud.tv/resize?url=https://tvpnlogopeu.samsungcloud.tv/a/GB1SQUARE.png&h=250", "https://tvpnlogopeu.samsungcloud.tv/a/GB1SQUARE.png")]
    [InlineData("https://tvpdotcomdynamiclogopus.samsungcloud.tv/resize?h=250&url=https%3A%2F%2Ftvpnlogopus.samsungcloud.tv%2Fa%2FUS1.png", "https://tvpnlogopus.samsungcloud.tv/a/US1.png")]
    [InlineData("https://tvpnlogopeu.samsungcloud.tv/a/GB2.png", "https://tvpnlogopeu.samsungcloud.tv/a/GB2.png")]
    [InlineData("https://other.example/resize?url=https://x.example/a.png&h=250", "https://other.example/resize?url=https://x.example/a.png&h=250")]
    public void LogosSkipSamsungsResizer(string given, string expected) => Assert.Equal(expected, GuideImages.Normalize(given));

    /// <summary>Every address in a saved copy of the real channel list, when LOGO_LIST names one.</summary>
    [Fact]
    public void NoRealLogoGoesThroughTheResizer()
    {
        if (Environment.GetEnvironmentVariable("LOGO_LIST") is not { Length: > 0 } file) { return; }
        var regions = SamsungClient.ParseRegions(SamsungClient.Unpack(new MemoryStream(File.ReadAllBytes(file), 0, (int)new FileInfo(file).Length, true, true)));
        var logos = regions.Values.SelectMany(r => r.Channels).Where(c => c.HasLogo).Select(c => GuideImages.Normalize(c.Logo)!).ToList();
        Assert.True(logos.Count > 1000);
        Assert.All(logos, l => Assert.StartsWith("https://tvpnlogop", l));
    }
}
