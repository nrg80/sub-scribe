# The daily allowance

Three sources count what a day may spend, and every run has to live inside that count.
subdl.com counts by its tariff tiers, opensubtitles.com twenty downloads a day on a signed-in account,
and subsource.net the hour and day window it reports about itself (F-M830). This paper says which source
keeps such an allowance and how the plugin learns what it spent. It then follows each direction through a
spent allowance, the switch that governs the day-long stop, the fire that retries after it, and the
questions the plugin cannot answer at all.

## Who keeps an allowance

Three sources keep one, and the registry asks the quota task of whichever source promises it, not of a
name. subdl.com answers with the numbers of its tariff tier (Free 2.000 searches and 50 downloads a
day, up to 60.000 and 5.000 on Max). opensubtitles.com answers with its daily download allowance —
twenty a day on a signed-in account (an account is required — F-M1159 removed the anonymous five; a thousand on a
VIP plan, reset at midnight UTC. subsource.net answers with its own two windows (1.800 an hour and
7.200 a day on a free key) and reports them in the headers of every answer (F-M830). wyzie.io answers
with one day pool of 1.000 requests on a free key, read from a route that costs nothing, so search and
download share it and only one row is drawn (F-M1118). And the number a
source reports is the one the run trusts: *measured*, a test run spent sixteen downloads and the card read
`4 of 20 downloads left`.

**yts-subs.com keeps no quota at all** — no key, no allowance, no counter (`CanQuota` false). That
statement is the whole quota chapter for this source, and the run never asks it for one (F-M1120).

tvsubtitles.net and
moviesubtitles.org carry no account and promise nothing, and their answer is that they keep no
quota. subf2m.co names no quota at all — it sets no rate header, so its pace is the run's pace. A run that asks across all seven therefore receives four sets of numbers, two refusals and one silence, and
the refusals are not an error: they are the answer of a source that keeps no allowance.

## Two numbers, one account

The allowance is two allowances. The answer carries used, limit, remaining and a reset moment for searches and for downloads, and each is judged on its own, because a run can be out of downloads while searches are free. A download spends the download number, and a search spends the search number. Sending spends the search number too, since an upload is a request like a search.

## How the plugin knows what it spent

It does not count; it asks. The plugin keeps no budget of its own, and the per-run hourly bucket that once stood in the search path was removed as the plugin's own invention. The settings page asks the same endpoint for the same numbers, holds them for five minutes and drops them when the key changes, so the page and the run cannot disagree about a number. Every answer of the interface carries rate headers naming limit, remainder and reset, and the refusal is read for them; the client files those values away beside the numbers, and no other code reads them.

## When it asks

Before a source's first search, and after a refusal. Each source is asked once per run before the ladder
reaches it, and a source whose download pot is spent or paused is not searched at all: it leaves the run
and the summary counts it in `QuotaStopped` (F-M847). subsource.net needs no rule of its own here —
its answer already reports `Spent` or `Paused` from its day and hour window (F-M830, F-M835).
After a refusal the allowance is read for the source that answered, on the search, on the file fetch or on the send.
A read that fails, or that carries no limit for the direction being asked about, is not a yes. Since
F-M960 an unknown read costs one strike on the source in the download and search paths (F-M927), and only a
confirmed `Spent` takes it out for the day; the upload keeps the day-long road below.

## The shapes of a refusal

A 429 is sorted into three shapes. A rate header is the day's allowance and carries its reset. A body that names the daily limit itself — SubDL's `{"error":"daily_limit"}` — is a spent allowance too: it skips the retry ladder and goes straight to the daily-recovery classification (F-M1210). A named overload or a named short trip is a transient rate limit: the `PacingHandler` retries that case three times in place, first at 5×, then at 25×, then at 125× the API pause before it returns the failure (F-M1201). A refusal naming neither is an edge case, and the plugin then trusts only the numbers.

**A transport timeout is different from a 429.** Since F-M1211 a request that gets no answer within the answer timeout (125 × the API pace) costs one strike at once and is not retried. Only a 429 walks the ladder first; a silent server is a fault immediately. F-M1212 extends this to thrown network failures that never produce an answer at all: they are converted to a Transient fault and count as a strike; caller cancellation is still rethrown and not counted.

## The download side

An arrival run stops at once and leaves the waiting to the scheduled run. With the switch on, every other download run reads the download number: with room left the direction is respaced by the job spacing, and only a confirmed `Spent` stops it for the day — an unknown read costs a strike instead (F-M960). A second hit in the same run stops without arming another. The stop takes one source out of the run, not the run out of the work, so the item stays queued and the direction reports a deferral instead of a green run.

## The upload side

The upload reads the search number, because sending spends requests. An arrival run takes SubDL out of the run and lets the other sources carry on. Otherwise, with the switch on, the same outcomes apply. Room left means a respacing after the job spacing, spent means the day's stop and one fire, unknown still takes that road here (F-M960 leaves the send side unchanged), and a second hit stops without arming another. A spent allowance takes SubDL out of the run and leaves the item due, and the other sources keep sending. The upload also has a ceiling of its own, five hundred subtitles in an hour, and that ceiling is not the allowance: it arrives as 200 with a refusal in the body, and it takes SubDL out the same way.

## Why a fire at all

Because a stop alone retries nothing. A direction that has stopped waits for its next regular anchor, and that anchor can be a day away; with a fire, the work that was refused gets one attempt as soon as the allowance is back. The fire is one-shot, it belongs to one direction, and it carries the reason it was armed.

## How the moment is diced

**The day limits vote first, and the dice come afterwards** (F-M902, operator order 04.12.2026: *„Gevotet wird das maximum der anstehenden tageslimits von subdl download, subdl api, subsource api daily, ope subtitles daily. Erst max, dann jitter 30 min bis 240 min"* and *„bitte mit den mettotageslimits ohne jitter. Den jitter dann on top"*). The anchor is the site's own reset when the answer or the refusal carries one; a reset in the past, or more than a day ahead, is not used, and a retry hint in seconds stands in for it. Without either, the anchor is the next midnight in UTC. The four day limits put their **bare** reported times into one comparison, and nothing is diced before the vote. The **maximum** wins.
Only on that winner does the coordinator roll **thirty to two hundred and forty minutes**. The roll belongs to the chosen moment, not to the
event: the same deadline always draws the same offset, and a later one draws exactly once more. The offset exists because every client of the site returns at the same moment, so the fire lands well after the reset instead of on it.

Two other fires carry no dice: the overload fire and the respacing fire keep the job spacing exactly.

**The empty hour of subsource.net is not part of that vote** — it has its own pot, and its own moment: the **next-next full hour plus five to thirty-five minutes** (spent at 13:22 → anchor 15:00 → fire 15:05…15:35, F-M902).

## Two pots per direction

Since F-M902 a direction holds **two** fires, kept apart: the **day** pot, fed by SubDL downloads, SubDL API requests, subsource.net's daily budget and opensubtitles.com's daily budget, and the **hour** pot of subsource.net alone. Each carries its own moment, its own reason, its own scope (the sources that asked) and the bare deadline it was voted from. The tick fires when **either** is due, sends the union of their scopes, and consumes both; the workers line names the earlier of the two. Before F-M902 both shared one slot, so a later day fire made the hour fire disappear. The moment and its reason are written to a file beside the plugin database, so a restart does not lose the retry, and the coordinator reads them back when it starts. The tick that finds the moment passed queues the task of that direction only. When the task is not registered yet the fire stays pending for the next tick, and when the run lock is busy the fire is deferred by the job spacing instead of dropped. A stop cancels **both** pots of the direction it names.

## What the switch changes

Each direction has its own switch, and both stand on until somebody turns them off. A switch governs one thing: whether a spent allowance earns a fire. Off, the stop is clean and nothing is armed — `Daily limit reached - continue-after-limit is OFF: clean stop, no recovery fire` — and no allowance is read for the refusal. On, the numbers are read, and the stop either earns a fire or, with room left, a respacing. What the switch no longer does is make the run wait: no path of either direction waits out the reset and retries the item, and the branches that would use such a wait are never reached. It also does not decide a short trip on the search path, where a rate limit with room left is respaced whichever way the switch stands. On the file fetch and on the send the switch is asked first, so off stops there before the kind of refusal is known.

## What it does not know

It does not know the remaining amount before it spends, except on the download side, where each source is read once before its first search. The upload asks only after a refusal, and neither side can tell a spent allowance from one it failed to read. It does not know the plan's numbers at all: neither limit is a constant in the plugin, both arrive in the answer, and a limit that does not arrive is unknown rather than free. It does not know the hourly upload ceiling until the site says so. It does not know what a run will cost either, since one unit is paid per archive and not per subtitle, and an archive already on disk pays nothing. And the numbers are the account's, not the run's: anything else using the same account spends out of the same allowance, and the plugin cannot see who took what.

[SPECIFICATION.md](SPECIFICATION.md), F-M20, F-M49, F-M58, F-M62, F-M65, F-M70, F-M72, F-M116, F-M152, F-M182, F-M206, F-M238, F-M351, F-M369, F-M370, F-M386, F-M625, F-M713, F-M714, F-M733. Guarded by `sources` (F-M733) and `stopfire` (F-M351).

## What the settings page shows (F-M811)

The bars in the Status tab are drawn per source, and each block carries the tariff that source
reports about itself: subdl.com answers `plan.name` on `GET /api/v2/me` (`Free`, `Max`, …),
opensubtitles.com answers `level` on `GET /infos/user` (`Sub leecher`, `VIP` with its own 1,000-a-day
allowance). A source that names no tariff gets no tariff line — nothing is filled in on its behalf.

Which bars appear is decided by the source, not by the page. The endpoint builds the registry and asks
every source for its allowance in both directions. subdl.com therefore contributes two bars (requests and
downloads), opensubtitles.com one (downloads only, its search is not counted), and subsource.net two,
because its window answers both directions. A source with no allowance is left out instead of being
drawn as a zero.

What the fourth source counts, *measured* on 30.11.2026 (`GET /infos/user`, signed in): `downloads_count`,
`remaining_downloads`, `allowed_downloads` (`0 / 20 / 20`), plus `allowed_translations`, `level` and `vip`.
There is **no request counter** in the answer. Search is therefore free of quota — by identifier, by file
hash or by name — and costs only the pacer's half second. The key alone fetches five subtitles in twenty-four
hours; the account login raises it to twenty a day. Nothing in the quota endpoint or the page
compares a source key, so a further source with `CanQuota` shows up here without a change in either place.

## Two limits, two places (F-M812)

Operator order 29.11.2026: „Das api rate limit auf die api calls, das andere limit auf upload/download" —
and: the sources that already worked this way are the yardstick („wie die anderen auch").

- **The rate limit hangs on the API call.** `ExternalApiPacer` draws a pause after *every* external answer
  (`MinCallPauseSec`, default 0,5 s); `PacingHandler` sits inside the HTTP chain, so the pause is paid per
  attempt, retries included. Measured before: four calls in one to two seconds — at the documented ceiling of
  forty calls per ten seconds. Measured after: three calls in 3,558 ms, and 29 ms for the same answer served
  from the five-minute cache.
- **The allowance hangs on the fetch and the send.** The daily counter stops downloads
  (`WaitOutDailyLimitAsync`, `SourceQuotaState.Spent`); it never stops the asking. A source short of downloads
  can still be searched, and a run never spends the search rate as if it were the download allowance.

The one place that was wrong: `ScribeApiClient.NewHttpClient` built a bare `HttpClient`, so the
chains for tvsubtitles, moviesubtitles and opensubtitles.com ran **without** the pacer while the
SubDL/TMDb chain had it. The comment on `PacingHandler` claimed "every HTTP chain of the plugin" and
was true for exactly one. The operator's own rule of 16.11.2026 asked for exactly this and only
TMDb/SubDL got it: "und nur wenn eine externe api tmdb,subdl gefragt wird oder tvst/mst das api rate
limit (einstellbar 0.5 sec) einziehen".

The handler now sits in `NewHttpClient`, and every source built there inherits it. **Nothing else changed:** the
inner handler stays the one a bare `HttpClient` used (`HttpClientHandler`), so cookies, redirects, compression
and timeouts behave as before — the pause is the only addition. The three older sources read and set their
cookies through headers themselves anyway (F-M678) and never depended on the client holding a jar.

## Both limits are global — per source, across all its endpoints (F-M813)

Operator order 29.11.2026: „Api und download/upload rate limit gelten global für alle endpoints". Two
consequences, and one of them was not implemented:

- **The pace** sits once in the HTTP chain (F-M812) and therefore counts for every endpoint of a source —
  search, file fetch, send, account read. There is no per-endpoint pause to configure, and none should be
  added: an endpoint that skipped it would be an exception nobody would notice.
- **The allowance** belongs to the source, not to an endpoint. A download spends the same twenty a day
  whether it came from a film search, an episode search or a pack; the search counter is the same one for
  every search endpoint. So the reaction to a `429` has to ask *the source that answered*.

That last sentence was wrong in the code: `WaitOutDailyLimitAsync` called
`_sources.QuotaAsync(forDownload: …, ct)` **without a key**, which answers with the first source in registry
order that keeps an allowance — subdl.com, no matter who sent the `429`. An opensubtitles.com `429` (twenty
downloads a day) was therefore checked against SubDL's counters, read "available", and was recorded as a
short-term trip instead of a spent day: the run kept going and kept burning requests. Both directions now
pass the source key (the candidate's provenance on a fetch, the run's main search key on a search or a send),
and the log line prints the numbers of the source that was asked instead of `_api.Quota`, which only ever
reads subdl.com.

## The recovery fire hangs on the reset of the source that said 429 (F-M817)

Operator order 29.11.2026: „Ferner müsste das recovery fire für ost.com auch eingeführt werden". The fire was
armed from `_api.RateLimitResetUtc` — subdl.com's header — and from the fallback "next UTC midnight". The
fourth source sends no such header but names its own reset in its answer (`reset_time_utc` = `23:59:59Z`,
measured), so its fire landed on the fallback instead of on the time it had just told us.

Order now: `kontingent.ResetAtUtc` (the source that sent the 429) → the subdl.com header → UTC midnight as the
last anchor. That time is the **vote**, not the fire. The day limits' bare deadlines are compared, and the maximum wins.
Then the coordinator adds its single 30–240 minute throw (F-M902, taking over F-M152's window). The anti-herd
property is unchanged, and all four day limits now share one moment instead of dicing one each.
