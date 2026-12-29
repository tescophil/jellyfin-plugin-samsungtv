using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SamsungTV.Models;

namespace Jellyfin.Plugin.SamsungTV.Services;

/// <summary>
/// Samsung's guide has one title per programme, with the show, the episode's name and its number run together in
/// whatever way the channel's maker likes: "Bangkok Airport - S01 E02", "S2 E2 Driving Miss Sadie", "Deadly Women Season
/// 08 - Heartless". Jellyfin needs them apart to show episodes and record a series, so this takes them apart again.
/// A title that doesn't clearly hold an episode is left as it is.
/// </summary>
internal static partial class ProgrammeTitles
{
    /// <summary>"Show - Name" is only read as a show and an episode when a channel has this many different names for the show.</summary>
    private const int EnoughEpisodes = 3;

    private const string Dash = " - ";

    /// <summary>"Show S01 E02 Name", with any of the three left out but the numbers.</summary>
    [GeneratedRegex(@"^(?<show>.*?)[\s\-–:|,(]*\bS(?:eason\s*)?(?<s>\d{1,4})\s*[:,\-]?\s*E(?:p(?:isode)?)?\.?\s*(?<e>\d{1,4})\b[\s\-–:|,)]*(?<name>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex Numbered();

    /// <summary>"Show Season 08 - Name".</summary>
    [GeneratedRegex(@"^(?<show>.+?)[\s\-–:|,]+(?:Season|Series|S)\s?(?<s>\d{1,3})\s*[\-–:]\s*(?<name>\S.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonOnly();

    /// <summary>"Show - Episode 16", "Show EP4" or just "Episode 16".</summary>
    [GeneratedRegex(@"^(?<show>.*?)[\s\-–:|,(]*\b(?:Episode|Ep\.?)\s?(?<e>\d{1,4})\)?$", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeOnly();

    /// <summary>Takes the titles of one channel's programmes apart, in place.</summary>
    /// <param name="channel">The channel's name: the show, when a title only has an episode.</param>
    /// <param name="programmes">All of the channel's programmes.</param>
    public static void Split(string channel, IReadOnlyList<SamsungProgramme> programmes)
    {
        foreach (var p in programmes)
        {
            SplitNumbers(channel, p);
        }

        // "Masha and the Bear - Bon Appétit": a show when the channel has more like it, and otherwise maybe a film's name.
        var whole = programmes.Where(p => p.SubTitle == null && p.Episode == null && p.Title.Contains(Dash, StringComparison.Ordinal)).ToList();
        foreach (var show in whole.GroupBy(p => p.Title[..p.Title.IndexOf(Dash, StringComparison.Ordinal)].Trim(), StringComparer.OrdinalIgnoreCase))
        {
            if (show.Key.Length == 0 || show.Select(p => p.Title).Distinct(StringComparer.OrdinalIgnoreCase).Count() < EnoughEpisodes)
            {
                continue;
            }

            foreach (var p in show)
            {
                var rest = Trim(p.Title[(p.Title.IndexOf(Dash, StringComparison.Ordinal) + Dash.Length)..]);
                if (rest.Length > 0)
                {
                    (p.Title, p.SubTitle) = (show.Key, rest);
                }
            }
        }
    }

    private static void SplitNumbers(string channel, SamsungProgramme p)
    {
        if (Numbered().Match(p.Title) is { Success: true } full)
        {
            p.Season = Number(full, "s");
            p.Episode = Number(full, "e");
            Set(full.Groups["show"].Value, full.Groups["name"].Value);
        }
        else if (SeasonOnly().Match(p.Title) is { Success: true } season)
        {
            p.Season = Number(season, "s");
            Set(season.Groups["show"].Value, season.Groups["name"].Value);
        }
        else if (EpisodeOnly().Match(p.Title) is { Success: true } episode)
        {
            Set(episode.Groups["show"].Value, "Episode " + Number(episode, "e")!.Value.ToString(CultureInfo.InvariantCulture));
        }

        void Set(string show, string name)
        {
            show = Trim(show);
            name = Trim(name);

            // "Hawaii: Paradise in the Pacific - Hawaii: Paradise in the Pacific".
            var dash = show.IndexOf(Dash, StringComparison.Ordinal);
            if (dash > 0 && string.Equals(show[..dash].Trim(), show[(dash + Dash.Length)..].Trim(), StringComparison.OrdinalIgnoreCase))
            {
                show = show[..dash].Trim();
            }

            p.Title = show.Length > 0 ? show : channel;
            p.SubTitle = name.Length > 0 && !string.Equals(name, p.Title, StringComparison.OrdinalIgnoreCase) ? name : null;
        }
    }

    private static int? Number(Match m, string group) => int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);

    private static string Trim(string text)
    {
        text = text.Trim().Trim('-', '–', ':', '|', ',').Trim();
        return text.Length > 2 && text[0] == '"' && text[^1] == '"' ? text[1..^1].Trim() : text;
    }
}
