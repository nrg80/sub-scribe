## The checks

The suite `scripts/tests/gui-structure` reads the built page and fails when a section, a field, a label or the required marker drifts. 65
cases are bound to their entries in `docs/TESTS.md`, and `scripts/tests/counts.json` holds the binding.

## Who may call the page's routes

Every route the page calls needs a signed-in user, and the routes that write (stopping and resuming,
resetting state or one path, adopting uploads, writing a source) need the administrator role — the
page runs in the administrator's session and carries the token on EVERY request. Through
`ApiClient.ajax` or the one `subdlAuthHeaders` helper, never a bare `fetch()`, which would answer
401 and show `failed` in all lights (F-M807) — so nothing changes for the operator (F-M805, checked
by T449). The address never decides: a policy on the connection address is worthless behind a
reverse proxy, because every request then arrives from a local address.

## Where the rules live

The endpoint is `Plugins/SubdlSync/WorkerRuns`, and the registry holds the seven keys, the outcome words and the single write path. The due
times behind the fires stand in [RUNS.md](RUNS.md), the six statuses of the alignment in [AUTOSYNC.md](AUTOSYNC.md). The worker
requirements are F-M65, F-M116, F-M152, F-M268, F-M289, F-M293, F-M294, F-M322, F-M328, F-M340, F-M353, F-M359, F-M365, F-M366, F-M368,
F-M401, F-M436, F-M445, F-M475, F-M621 and F-M623.

## The opensubtitles.com card

The card carries three switches in its badge row: `Upload` (off), `Download` (on) and
`Allow AI translated subs` (off by default, sent as `ai_translated=exclude`); a **secret key** field; and — visible only while
a key is set — the account's **username** and **password**. The help lines are short and name only the field
and where it comes from (F-M823): `Key from your opensubtitles.com account page.` and
`Login of the opensubtitles.com account.` The key field links to `opensubtitles.com` and its consumers page.
The refetch interval is the page-wide one on Essential, not a field of this card.

The status section shows this source in **two lines**, exactly like subdl.com (F-M820):
`OpenSubtitles.com API` — is the site reachable (asked through the small `format` answer, needs only the
key) — and `OpenSubtitles.com Login` — does the account answer (asked through `/infos/user`, needs the
login). The login line **signs in afresh on every check** and never inherits a cached session (F-M828), so a
wrong password turns it red immediately; subdl.com's login line has always worked that way. Without any
credentials the login line is a **warning** and says `not configured — API key and login required` (F-M1159: there is no anonymous use).

## The subsource.net card

The card declares its fields in the order the engine lists them. First the `Download` switch, then one
**secret key** field `API key`, marked required, with the help line `Free API key after registration at
subsource.net.` and a link to `https://subsource.net` (F-M833). Then the `Packs` badge and `Prefer season
pack` — the same two switches, key for key and word for word, as on the SubDL and tvsubtitles cards (F-M831).
`Packs` decides whether season archives are offered, and the preference decides whether the archive is taken
instead of single episodes. Both switches are always visible, because neither declares a `VisibleWhen`.
The old condition asked a switch for `"set"`, which a switch never answers, so the row stayed hidden for good
(F-M901). It declares **no `Upload` field**: the documented API has no submit route, so the source
has no upload capability to switch. F-M478 asks for a visible, switched-off switch with its reason where a
capability is missing; here the card carries none at all, and that gap is recorded in
[SUBSOURCE.md](SUBSOURCE.md) rather than glossed over.

The status section shows this source in **one line**, `subsource.net API`, asked with the key alone: a keyed
request answered `200` turns it green, `401` turns it red with `sign in failed (HTTP 401)`, and no key
gives the contract's not-configured state with `No key`. The answer is never cached, so a revoked key is
visible on the next check. The site names no account route, so there is no second line for a login.
