# Settings

Open **Dashboard > Plugins > Samsung TV**. Status, Channels and Log show by default; **Show advanced**
adds Duplicates, Lineup, Guide, Stream checks, Playback and Sources.

## Channels

The table lists every channel in the lineups of your regions, and with All regions on, the channels of every other
region (Available until ticked); the Region column and filter show which lineup listed each one. Tick or untick channels to include or
exclude them; numbers can be typed in the No. column when channel numbers are on. Changes wait for the next guide
refresh (Refresh Channels) and are listed as pending until Jellyfin picks them up. Statuses: Working, Hidden (kept
failing its check), Duplicate (left out by the duplicate check), Available (not ticked), Failing, Pending check.

## Duplicates

| Setting | Default | |
| --- | --- | --- |
| Leave out duplicate channels | on | |
| Priority | `BBC`, `Pluto`, `Plex`, `Samsung` | Highest first, matched against tuner names and addresses. `*` = every other tuner. |
| Only leave a channel out when the other copy works | on | Off: a higher-priority copy always wins. |
| Name matching | Strict | Loose also ignores TV/Channel/The and allows one name to start the other. |
| Also compare programmes to find duplicates under other names | on | Similar name and 70% or more of the programmes the same, at any time: left out. The same name is always a duplicate. Two Samsung TV channels whose names share a word are the same channel when 90% or more of their programmes are the same at the same times: one that works is kept. |
| Same channel, other name | built-in list | `name here = name there`, one per line, for channels another tuner lists under a name that can't be matched. |
| Always keep / Always leave out | empty | One channel name per line. |

The list of skipped channels, with the reason for each, is at the top of the tab. Changes apply at the next
Refresh Channels.

## Lineup

**Your regions**, one region code per line: `gb` (the UK) by default. Channels of your regions are included by default.
Regions: ae, at, au, be, br, ca, ch, de, dk, eg, es, fi, fr, gb, ie, in, it, kr, lu, mx, nl, no, nz, ph, pt, sa, se, sg, th, us.

**All regions** (off by default) also lists the channels of every other region, about 5,000, as Available.

Also on this tab: channel numbers (off, Samsung's own or sequential, with an offset), group overrides (`regex => Group`) and exclude
filters for groups and channel names.

## Guide

| Setting | Default | |
| --- | --- | --- |
| Hours of guide | 28 | From now. The guide holds about two days; hours past its end get placeholders. |
| Placeholder length | 60 minutes | For time without a guide. |
| Programme pictures | off | On makes Jellyfin's Refresh Guide much slower on small servers. |
| Refresh Jellyfin's guide after each channel refresh | on | |

## Stream checks

Turn checks on or off, hide failing channels, how many failures in a row before hiding (2) and how many channels are
checked at once (3). Only a few channels can be opened at a time,
so allow about four seconds a channel. Channels left out as duplicates aren't checked. The optional ffmpeg check is slower and not needed.

**Make the first open of each channel fast** (on): the check also saves the details Jellyfin needs before it plays a channel. The
first check takes a few MB of each channel; after that only new ones and those Jellyfin has cleared out, which it does after 30 days
at most. Nothing is saved while somebody is watching a Samsung TV channel; the next check does the rest.

## Playback

Video mode: **Copy** (default, almost no CPU) or re-encode everything to **720p** / **1080p** for servers whose
transcoder struggles when the picture size changes. **Save subtitles with recordings** (on).

**Stop transcodes this server can't keep up with** (on): when Jellyfin transcodes a channel for a player and falls more than four seconds
behind real time with the CPU fully used, the plugin stops that transcode and shows the viewer a message. It remembers this until
Jellyfin's transcoding settings change: for a week for pictures larger than 1080p (then for all channels with the same kind of picture), and for an hour for others. The Log tab says when it happens and how fast the transcode was.

## Sources

The addresses of the channel list, the guide and the streams, the User-Agent, the server URL override and a stream
capture switch for troubleshooting. Blank fields use the built-in addresses. **Test saved sources** reads the channel
list and guide and checks one channel's stream.

If many channels fail their check and you use a DNS blocker such as AdGuard or Pi-hole, allow `jmp2.uk`,
`samsungtv.plus` and `samsungcloud.tv`, and look in its log for what else it blocks while a channel is opened.
