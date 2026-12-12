## The readouts

One page-wide `Refresh status` button at the end of the Status tab reloads every live readout at once (F-M270). It stands below the workers
list, never next to Save, is no form action, and no tab carries a second refresh button. Its click handler is the only writer of the refresh
timestamp, and it names the manual act: `Manually refreshed <time>`, from the click moment in the viewer's timezone, with seconds (F-M271).
The stamp stands UNDER the button, not above it: it says what the button last did, and that reads below it (F-M865).
The resolution is the feedback: without the seconds a refresh inside the same minute looks like nothing happened. A GUI call to an endpoint
that answers `application/json` declares `dataType: "json"` (F-M216), or the Jellyfin client buffers the answer as text and the readout
stays empty.

## Colour and wording

The accent colour `#00a4dc` marks required fields, the marker in a heading and links. That marker in a heading is the same statement, only
larger, and needs its own style rule, or it takes the heading's text colour and reads as just another word (F-M228, F-M229). Red stays
reserved for destructive and failing states, because a required marker in red competes with a real warning. One state, one word: the page
uses the word of the log and the statistics, with no synonym and no second spelling (`LOGGING.md`, rule 3.7). A switch or button names the
act, not the thing it touches (F-M385).

A help line may carry one address as a link, and the source names both the address and the word that becomes the link (F-M745). The page
builds the anchor from document nodes, so no markup crosses the source boundary, and the line keeps its 80 characters, the address counting
as its visible word and not as the URL. The access fields point at the provider: the API key line names registration, the email line the
login credentials, the password field stays without one.

One line per switch, with no reason: `Waits for the daily quota reset, then carries on.` stands on both continue switches,
`Takes the season pack instead of single episodes.` on the pack switch, and the machine-translation switch on the SubDL card names the account it concerns.
The sync switch itself carries only its name, `Automatically synchronize subtitle`; what it measures against stands in the
description below it — the file's own first embedded subtitle, with the audio as the fallback.

## The plugin database on the page

The page exposes three actions on the plugin database, `Reset`, `Restore` and `Reset one file` (F-M90, F-M620); nothing else touches the
file from the GUI. `Reset` creates a timestamped copy and then starts from an empty database, `Restore` takes a copy back, and
`Reset one file` clears the stamps, the rejected verdicts, the pack verdicts, everything of one file, or a combination of those.
Reset is the only path to an empty plugin database: structural changes are never migrated from the page, and the state is rebuilt from
the media files. Only one backup survives a reset: the older copies are deleted and the copy that reset created remains (F-M181).

## What the page never shows

No credential value stands in the list, only its state. The eye at the right edge asks for the stored value one field at a time, holds it
only while the button is pressed, and the field keeps its width (F-M748); both API keys and the password carry it. No measurement and no
path of the operator appears on the settings page (F-M299). No setting exists in two controls, which is a defect and not a convenience
(F-M479). No live value stands on the Expert, Upload or Download tab beyond the switches; the live readouts live in the Status tab
(F-M270).

