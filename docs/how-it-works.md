# How it works

## Where the data comes from

Samsung has no public service for Samsung TV Plus. The plugin reads the lists Matt Huisman publishes, renewed several
times a day. Each address can be changed on the Sources tab.

| What | Address |
| --- | --- |
| Channels | `https://i.mjh.nz/SamsungTVPlus/.channels.json.gz` - every region in one file, with each channel's name, number, group, logo and, for DRM-protected ones, a `license_url`. |
| Guide | `https://i.mjh.nz/SamsungTVPlus/<region>.xml.gz` - XMLTV, about two days. |
| Stream | `https://jmp2.uk/stvp-<channel id>` - redirects to a new session of the channel's HLS stream. |

If i.mjh.nz doesn't answer, the channels and guide come from the copy in the
[GitHub repo](https://github.com/matthuisman/i.mjh.nz) instead. If neither does, the last lists stay in use.

## Channel refresh (startup, daily 5am)

1. Read the channel list and keep your regions; DRM-protected channels are left out. "Powered by ..." is cut from names.
2. Download the guide of each region that has ticked channels, to `<jellyfin data>/samsungtv/guide.json`.
3. Duplicate check (below).
4. Check the stream of each ticked channel that isn't a duplicate: master playlist, media playlist, then the start of the
   newest segment, which must hold a video stream. Channels failing twice in a row are hidden. Then the duplicate check runs
   again, sharing the results.
5. Start Jellyfin's Refresh Guide.

## The limit on opening channels

`jmp2.uk` allows about five requests in ten seconds from one address and then refuses everything (HTTP 429) for ten more.
`Services/OpenGate.cs` makes every request to it wait for a turn: four in eleven seconds at most, of which stream checks use
three, so that opening a channel during a refresh doesn't have to wait long. Only opening a channel counts; the stream itself
comes from the channel's own servers. When Jellyfin starts, the plugin tells the other TV plugins straight away that it gives
way to them (`<jellyfin data>/livetv-dedupe/samsung.json`), so they don't open its channels to see if they work.

## Guide titles

The guide has one title per programme, written however the channel's maker likes. `Services/ProgrammeTitles.cs` takes the
show, season, episode and episode name apart. "Show - Name" without a number counts as an episode only when the channel
has at least three different names for that show, because a film can have a dash in its title too.

Jellyfin fills its Movies, Sports, News and For Kids sections by looking for words among a programme's categories.
`shared/common/ProgrammeKinds.cs` works out the section from the channel's name and group and the programme's genres,
length and episode details. The plugin sets its guide entry in Live TV to look for just the words it writes. Lists you
have changed are left alone.

With programme pictures on, they point at `/SamsungTV/image?u=<picture>&s=<signature>`: the plugin fetches the picture and
sends it with an image type. The signature is made with the access key, so only pictures in the guide are fetched.

## Streams and recordings

The M3U lists `…/SamsungTV/live/<channel id>.ts?key=…`. When Jellyfin tunes in, the plugin opens a new session of the
channel, follows the best variant itself, downloads each segment, cleans its timestamps and pipes it
through Jellyfin's ffmpeg into one continuous MPEG-TS stream. If the stream breaks, it restarts with a new session
while keeping Jellyfin's feed alive. Because Jellyfin gets a plain TS stream, it records it like an aerial channel.

## Duplicate check

`shared/common/ChannelDedupe.cs` has no dependency on the rest of the plugin:

- `new ChannelDedupe("Samsung", config, paths, services, httpFactory, logger)` - the name is the plugin's entry in the
  priority list.
- `FindSkipsAsync(channels, settings, ownTunerId, ownSchedule, ct)` reads every other tuner's channels from Jellyfin
  (`ITunerHost.GetChannels`, the cached lists from Jellyfin's last guide refresh), ranks each tuner by the priority
  list, and returns which of the plugin's channels a higher-priority tuner has working, and why. `ownSchedule` gives one
  channel's own programmes; the other copy's come from the XMLTV guides in Live TV. Programmes are compared by title
  and episode over about a day, whatever time they are on (`ScheduleCompare`).
- `Publish(channels, ownTunerId, settings)` writes the plugin's channels, check results and priority list to
  `<jellyfin data>/livetv-dedupe/<name>.json`. It includes the channels left out as duplicates (marked with `Mark`). The
  other plugins read this file instead of Jellyfin's list for that tuner, which only has what was left after the last
  check, so the result doesn't depend on which plugin refreshes first.
- `PublishSettings(settings)` updates the priority in that file as soon as the settings are saved.

The check runs at each channel refresh and again when Jellyfin reads the playlist. Channels on the "Same channel, other name"
list are compared and shared under the other name.

## When a browser retries a channel

Browsers can't play MPEG-TS directly, so Jellyfin repackages the channel as HLS with the video copied, which costs very
little. After any playback error, Jellyfin's web player opens the stream again with video copying turned off, and
Jellyfin then re-encodes the video until the channel is closed.

For Samsung TV channels only, the plugin has the first retry copied again. If the player then fails within a minute, it
can't play the copy, and Jellyfin re-encodes as usual; if it played for longer, it is copied again. Each decision is in
the plugin's log. The code is in `shared/common/CopyOnRetry.cs`.
