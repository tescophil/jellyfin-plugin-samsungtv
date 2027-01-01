# Samsung TV for Jellyfin

<p align="center"><img src="assets/logo.png" alt="Jellyfin Samsung TV plugin logo" width="480"></p>

A Jellyfin plugin that puts Samsung TV Plus's free live channels into Jellyfin Live TV, with a guide, recordings that
work like any other Live TV channel, and **a check that each channel really streams video** before it shows up.
It also **leaves out channels your other tuners already have** (for example the BBC, Pluto TV and Plex TV plugins), so the
guide doesn't list the same channel twice.

It is built on the same design as the [Pluto TV](https://github.com/tescophil/jellyfin-plugin-plutotv) and
[Plex TV](https://github.com/tescophil/jellyfin-plugin-plextv) plugins. No Samsung TV or account is needed.

## What it does

- **A message when a channel is down.** You see the channel's logo and "Sorry, this channel is temporarily unavailable"
  instead of a playback error, and the channel starts by itself when it is back.
- **No more server lock-ups from a transcode that is too heavy.** If Jellyfin has to transcode a channel (4K in a browser, say) and the
  server can't do it in real time, the plugin stops it and tells that viewer so. Other viewers and recordings aren't affected.
- **One-click setup.** Install the plugin and restart Jellyfin. The plugin adds its own M3U tuner and XMLTV guide
  to Live TV, fetches the channels, checks them and loads the guide by itself.
- **Your country's channels, and others too.** The UK by default; set other regions on the Lineup tab (Show advanced).
  Samsung TV Plus has channels for 30 countries, and you can have all of them listed as Available to tick. Many
  only play in their own country. DRM-protected channels are left out because they can't be repackaged.
- **Records natively.** Each channel in the playlist points back at the plugin, which follows the channel's HLS stream
  itself and hands Jellyfin one continuous MPEG-TS feed through Jellyfin's own ffmpeg (copy, or re-encode to a fixed
  720p/1080p). Jellyfin sees an ordinary TS tuner, so live viewing, pausing and recording all work; there is no HLS
  pass-through.
- **Subtitles while you watch.** Jellyfin can't show subtitles on live channels itself, so this plugin passes them to
  the [Now and Next](https://github.com/tescophil/jellyfin-plugin-nownext) plugin (1.37 or later), which draws them
  over the picture. It works on channels that send a WebVTT subtitle track. Channels that only have captions hidden
  inside the picture get no badge in Now and Next, as those can't be shown yet. They are only fetched while someone
  has them on, or the channel is being recorded.
  - **Yellow button** on the remote turns them on and off. They are matched to the picture, and can be shifted earlier
    or later on each device if a TV shows them out of step.
  - **CC badges** show which channels have subtitles, on this plugin's Channels tab and in Now and Next's guide: solid
    once words were seen, dashed when the channel only lists subtitles so far. The channel refresh looks for words,
    and so does watching with subtitles on.
- **Subtitles with your recordings.** When Jellyfin records a channel that has a WebVTT subtitle track, the plugin
  saves the subtitles as an `.srt` file next to the recording, with the same name, so they show up in Jellyfin like any
  others. The file appears when the recording ends. Several recordings at once each get their own, also on one channel,
  and whether or not someone is watching. It doesn't need Now and Next. Turn it off under **Playback > Save subtitles
  with recordings** (press **Show advanced** first).
- **A guide with episodes.** Samsung's guide runs show, episode name and number together in one title ("Bangkok Airport -
  S01 E02"). The plugin takes them apart, so Jellyfin shows episodes and can record a series. The guide holds about two
  days and is downloaded at each channel refresh. Time without a guide gets **placeholder entries** named after the
  channel, so it still appears in the guide and can be recorded by time.
- **Stream health checks.** The task **Refresh Samsung TV channels and check streams** (at startup and every day at
  5am) reads each channel's playlists and the start of its newest segment, and confirms a real video stream is
  flowing. Channels that keep failing are hidden, and come back on their own when they work again. If most checks
  fail with network or access errors, nothing is hidden (it's the connection, not the channels).
- **Duplicate check.** At each refresh the plugin reads the channels Jellyfin already has from your other tuners and
  leaves matches out of the Samsung TV playlist and guide before Jellyfin imports them. Other tuners' channels are never
  touched. See [Duplicate check](#duplicate-check).
- **The same settings page as the other TV plugins**: Status (what's streaming, who's watching, recordings), a
  channel manager with logos, filters, numbering and include/exclude ticks, a Duplicates tab listing every channel
  left out and why, a live activity log, and advanced tabs for the lineup, guide, stream checks, playback and
  data sources.

## Duplicate check

The duplicate check is a self-contained file, [`common/ChannelDedupe.cs`](https://github.com/tescophil/jellyfin-livetv-shared/blob/main/common/ChannelDedupe.cs),
in the repo of code shared with the BBC, Pluto TV and Plex TV plugins.

- **Priority.** Each plugin has a priority list, highest first. The default is `BBC`, `Pluto`, `Plex`, `Samsung`. Each line is
  matched against a tuner's name and address in Jellyfin's Live TV settings. A line `*` stands for every tuner not
  named; without one, unnamed tuners (an aerial tuner, a plain M3U) rank above everything.
- **The rule.** A plugin only leaves a channel out when a **higher-priority** source has a **working** copy of it.
  So with the default list the BBC plugin keeps everything, Pluto leaves out what BBC has working, and so on
  down to Samsung, which leaves out what any of the others has working. If the higher copy stops working, the lower one is kept at the next refresh.
- **Use the same order in every plugin.** After a change, save it in each plugin and refresh the channels. If two plugins
  each put the other one higher, neither leaves channels out for the other, and the Duplicates tab says so. Lists saved
  before this plugin existed don't name `Samsung`; that is fine, and it then gives way to those plugins.
- **"Working"** comes from the other plugin's own stream checks when it shares them (each plugin using the shared
  file writes its results to `<jellyfin data>/livetv-dedupe/`), and otherwise from a quick probe of the other copy's
  stream. You can turn the working check off, so a higher-priority copy always wins.
- **Matching** is by cleaned-up name (case, accents, spaces, punctuation and endings such as HD, UK, FHD ignored; `&` reads
  as "and") or by guide id (tvg-id, call sign). **Loose** matching also ignores filler words such
  as TV, Channel and The, and lets one name be the start of the other.
- **Similar names** ("The Wicked Tuna Channel", "Wicked Tuna") count as duplicates only if 70% or more of their programmes
  match, whatever time they are on. The same name is always a duplicate, because services often run the same channel to different
  timetables. Regional and other-language versions, such as BBC One Wales, are never matched this way.
- **Same channel, other name** (Duplicates tab) lists channels another service has under a name that can't be matched, such as
  "Manchester City" and "Man City 24/7". A UK list is built in.
- **The same channel twice on Samsung TV**, under two names, is found by its guide: the names share a word and 90% or more of the
  programmes are the same at the same times. One that works is kept.
- **Always keep / always skip** lists override the check for single channels.
- The **Duplicates** tab (Show advanced) lists every channel left out, which tuner has it, what matched and how it was found to work,
  plus channels that were kept because the other copy didn't work or only its name is similar.

## Programme pictures

**Programme pictures in the guide** (on the Guide tab) is **off** by default. With it off, every programme shows its
channel's logo instead, on a 16:9 card with an even margin, so the guide still looks tidy. On Jellyfin 12, films
also get a tall version of the card, so the logo fits the poster-shaped cards in the Movies list.

Turning it on gives each programme its own picture, but it costs a lot of time and disk space:

- **Refresh Guide is much slower.** Jellyfin downloads and saves a separate copy of every programme's picture each
  time it refreshes the guide. On one Raspberry Pi with a 7-day guide across all of its tuners, Refresh Guide took about **106 minutes**
  with pictures and about **20 minutes** without.
- **The pictures fill up the disk.** Jellyfin keeps every downloaded picture in its metadata folder. On the same
  server they took about **11 GB**.

The channel logos take almost no time and space: the plugin saves each logo once, and Jellyfin uses that one file
for every programme on the channel without downloading anything.

Changing the default only affects new installs. If you already have the plugin, your saved setting stays as it is.

## Requirements

- **Jellyfin 12.x or 10.11.x.** Each release has two builds; the plugin repository picks the right one.
- Channels must be available where the server is.
- If you use a DNS blocker such as AdGuard or Pi-hole, allow `jmp2.uk`, `samsungtv.plus` and
  `samsungcloud.tv`: a blocked address shows as "connection refused" in the Last problem column.

## Install

1. **Dashboard > Plugins > Repositories**, click **+**, name `Samsung TV`, URL
   `https://raw.githubusercontent.com/tescophil/jellyfin-plugin-samsungtv/main/manifest.json`.
2. **Catalog**, find **Samsung TV** under Live TV, install it, and restart Jellyfin.

**Want the other plugins too?** Use this address instead, in the same place. It lists Samsung TV together with BBC TV, Pluto TV, Plex TV, Now and Next, Stream Monitor and WhisperSubs, so one repository covers them all ([jellyfin-plugins](https://github.com/tescophil/jellyfin-plugins)):

```
https://raw.githubusercontent.com/tescophil/jellyfin-plugins/main/manifest.json
```

That's all: the plugin adds itself to Live TV, and within a few minutes the channels and guide appear. Manual install
and building from source are in [docs/installation.md](docs/installation.md).

## Documentation

- [Installation](docs/installation.md)
- [Settings](docs/configuration.md)
- [How it works](docs/how-it-works.md): sources, guide, streams and the duplicate check
- [Releasing](docs/releasing.md)

## Disclaimer

This plugin is not affiliated with, endorsed by or supported by Samsung. Samsung TV and Samsung TV Plus are trademarks of
Samsung Electronics. Samsung has no public service for these channels: the plugin reads the channel, guide and stream
lists that [Matt Huisman](https://github.com/matthuisman/i.mjh.nz) publishes, and depends on them staying available.

## Licence

MIT, see [LICENSE](LICENSE).
