# Betreiber-Bemerkungen aus den Code-Kommentaren

Diese Datei sammelt die deutschen Zitate des Betreibers, die bis 01.01.2027
in Code-Kommentaren standen. Wortlaut unveraendert; einsortiert nach Datei.


## Jellyfin.Plugin.SubdlSync/Api/ApiSearchCacheHandler.cs

Zeile 75 (vor dem Entfernen):

```text
        // SR-35 (operator decision 12.12.2026: "What is cached is the parsed fetch — html/api(json...)",
        // "then it is uniform"): the three subtitle interfaces are no longer stored HERE.
        // Their result already lies parsed in the same store (CachedDownloadEndpoint, SR-35) — a
        // raw JSON response next to it was a second copy of the same information, with its own lifetime, own
        // key and own age. One rule for all: parsed is stored, raw is not.
        // Only TMDb's id responses stay raw: they are not read as a hit list
        // but as a fact (year, runtime, mapping) and carry no title search.
```

## Jellyfin.Plugin.SubdlSync/Api/ArchiveDiskCache.cs

Zeile 278 (vor dem Entfernen):

```text
                // SR-34 (operator question 01.12.2026: "Were the packs cached?"): a hit is an
                // event that has to be visible in a normal run — before that it sat only on `Detail`, and
                // with that "was the container stored?" could not be answered on a prod run.
                // Failures stay on `Detail`: they are the normal case, not the exception.
                // LG-09 (operator instruction 12.12.2026: "Read and write accesses, delete accesses for
                // all cache operations — but level debug only"): the hit belongs on `Detail`.
                // One line per access, not per run — with 968 hits a day the log would otherwise be
                // unreadable, and the number is in the run summary anyway (TM-21).
```
Zeile 680 (vor dem Entfernen):

```text
            // UP-48 (operator instruction 20.12.2026: "I do not want RAM to rise again"):
            // the map holds one entry per store directory and never grows beyond that. The cap is a
            // belt on top — a data folder that moves would otherwise leave its old key behind.
```

## Jellyfin.Plugin.SubdlSync/Api/Endpoints/MsubMovieLookup.cs

Zeile 77 (vor dem Entfernen):

```text
        // SR-46 (Betreiber 23.12.2026: "Mst Upload-Pruefung einfuehren"): the download side has
        // already answered this question — a film it found stands in the shelf with its number
        // (14 days). Reading it saves the 5,3 s search (measured). Only a HIT is taken here: a miss
        // must still run through the duplicate protection below before anything is created.
```

## Jellyfin.Plugin.SubdlSync/Api/Endpoints/MsubMovieResolver.cs

Zeile 172 (vor dem Entfernen):

```text
        // SR-37 (operator order 23.12.2026: "Can that be cached?"): the number the site named
        // for THIS title once. The store above hangs on the media hash, so a second file of the same
        // film pays the site's search again; this fact hangs on title and year. Measured 23.12.2026:
        // search.php answers in 5.3 s, the film page itself in 0.36 s.
```

## Jellyfin.Plugin.SubdlSync/Api/Endpoints/SourceOrder.cs

Zeile 137 (vor dem Entfernen):

```text
        // (operator instruction 20.12.2026: "yts subs in endpoint order please as said before
        // moviesubtitles"): a source the stored list does not name takes its SEAT position, not the
        // end. Before, a list saved before a source existed pushed the new one behind opensubtitles,
        // although cards, lights and every run place it before moviesubtitles.
```
Zeile 216 (vor dem Entfernen):

```text
        // 1. the operator's stored list, resolved to the seat that serves this media type.
```
Zeile 230 (vor dem Entfernen):

```text
        // 3. the rest.  (operator instruction 20.12.2026: "yts subs in the endpoint order please, as said
        //    before, before moviesubtitles"): a source the stored list does NOT name takes its
        //    SEAT position instead of the end. Measured on prod: the stored list named seven sources
        //    and not yts, so yts was asked AFTER moviesubtitles and opensubtitles, although cards,
        //    lights and the seat order place it before moviesubtitles. Only when no list is stored do
        //    the remaining seats follow in registry order (the old behaviour, unchanged).
```

## Jellyfin.Plugin.SubdlSync/Api/Endpoints/TvSubtitlesEndpoints.cs

Zeile 114 (vor dem Entfernen):

```text
        // SR-08 (operator instruction 21.11.2026: "Within tvst first the season zip, then single, then
        // hi."): two lists, because it is two pages and three stages. `hits` carries the REGULAR page
        // (stage 1 and 2), `hiTreffer` the HI page (stage 3). The HI hits are appended only at the end —
        // they are collected where they arise (ZIP names, ear image), but passed on only after
        // both regular stages are through.
```
Zeile 122 (vor dem Entfernen):

```text
        // SR-08 (operator instruction 21.11.2026): STAGE 1 is the season ZIP. Measured on a show S02:
        // 27 files for 9 episodes in ONE ZIP per language (610.807 B), Regular and HI separated by `.HI.`.
        // The ZIP lies in the disk cache (SR-10); the client's memo holds only the names
        // (CF-22) — so the season costs ONE fetch instead of one per episode, and without holding the bytes
        // for the whole run.
```
Zeile 200 (vor dem Entfernen):

```text
            // RS-17 (operator instruction 09.12.2026: "If it isn't even listed on tvst in
            // the overview"): the season page lists PER EPISODE the languages that exist. If it does not name the
            // wanted one, the single path is as hopeless as the package — and the page
            // is not fetched for it. Measured on "The Middle" season 8: en and fr, no de.
```
Zeile 410 (vor dem Entfernen):

```text
            // SR-05 (operator specification 20.11.2026): a season pack goes to the
            // season slot of the site as ONE zip (episode=0) — not as an episode without a number. The file must be a zip
            // (otherwise the site would place an .srt in the season slot).
```
Zeile 414 (vor dem Entfernen):

```text
            // CF-24 (operator 26.11.2026: "Yes, take it out"): the global
            // pack switch formerly read here is gone. It had already been replaced on 23.11.2026 by the source's
            // "Packs" switch (ST-29), but lived on as a parameter of this endpoint and rejected packs
            // with a reason that no longer exists. Who may pack is decided by the source alone
            // (PackSlot, ST-26) — the endpoint knows no switch any more.
```
Zeile 495 (vor dem Entfernen):

```text
                    // UP-35 (operator instruction 17.11.2026: "Then put it into the comments in future"):
                    // the episode title stands in the comment. The site builds the FILE NAME from its own
                    // episode entry — visible on "Mo" S01E05: Jellyfin lists "Tombstone", the site shows
                    // "Episode 5", and the name is not a field we send. The comment is the place where
                    // the right title comes along.
```
Zeile 516 (vor dem Entfernen):

```text
        // TM-19 (operator decision 18.11.2026: "Do we need the identifier anywhere? If not
        // it can go, we write none or our own"): reading the identifier back is GONE.
        // TM-12 had built it in because the site returns no id on upload; it was read back
        // from the episode page, with a 60 s deadline. Measured on 18.11.2026: **88 attempts, 0
        // readable identifiers, ~15 s waiting each** — with a file of ~24 tracks that is six minutes
        // of runtime for nothing. The number is needed nowhere: it only stands as a mark in the store
        // ("uploaded for tvst"), and without it `MarkOf` writes the own mark
        // `own:tvsubtitles:<Zeit>:<hex>`. The site is never addressed with this number.
```

## Jellyfin.Plugin.SubdlSync/Api/Endpoints/TvstShowLookup.cs

Zeile 246 (vor dem Entfernen):

```text
        // operator 31.12.2026: the id is added almost instantly, but one follow-up pass is not always
        // enough. Four attempts with 1 s / 2 s / 4 s pauses keep the total wait under 10 s and let the site settle.
```

## Jellyfin.Plugin.SubdlSync/Api/Endpoints/UploadComment.cs

Zeile 129 (vor dem Entfernen):

```text
        // Operator decision 17.11.2026: "a dash please" — the site knows no line breaks.
```

## Jellyfin.Plugin.SubdlSync/Api/GlobalRateLimiter.cs

Zeile 150 (vor dem Entfernen):

```text
    // Operator instruction 18.11.2026: "Can the time difference since the last
    // download/upload end be measured and the pause adjusted exactly? Then the
    // download/upload rate limit pause would have to sit exactly before the
    // upload/download that actually happens." Until here the pause was waited out
    // BLINDLY after a transfer (TransferPauseMs/TransferPauseMsLessFit); extraction, gate checks and
    // preparation of the next track came on top. Measured on 18.11.2026 at 600/h:
    // configured 6 s, actually 8.2 s per track by wall clock (about 440/h). Now the
    // class keeps a time anchor: the end of the last REAL transfer. Before the next transfer
    // only the DIFFERENCE to the target (anchor + interval) is waited — preparation time is
    // thus part of the pause instead of an extra, and the configured rate is the actual
    // rate, as long as preparation takes less than the interval.
```

## Jellyfin.Plugin.SubdlSync/Api/MovieSubtitlesClient.cs

Zeile 448 (vor dem Entfernen):

```text
        // SR-37 (operator 23.12.2026: "Ok"): the letter list goes FIRST, the search only when it
        // does not answer. One letter page carries every film of that letter (measured: "M" = 1.523
        // films, 631 KB, 0,7 s) and rests an hour in the shelf (SR-37), while the search costs 5,3 s
        // for ONE film. A hit in the list is a full answer — the list carries name AND year, so the
        // same strict comparison decides. A MISS proves nothing: the list is a browse index, films
        // without subtitles are not in it, so it never means "does not exist" — that is why the search
        // stays behind it and not instead of it.
```
Zeile 1817 (vor dem Entfernen):

```text
        // operator 31.12.2026: the id is added almost instantly, but one follow-up pass is not always
        // enough — the search may answer before the entry is visible. Four attempts with 1 s / 2 s / 4 s
        // pauses keep the total wait under 10 s and let the site settle.
```

## Jellyfin.Plugin.SubdlSync/Api/OpenSubtitlesClient.cs

Zeile 394 (vor dem Entfernen):

```text
        // ai_translated is documented (include|exclude). The site defaults to `include`; the
        // engine explicitly sends `exclude` as long as the operator does not allow machine-translated
        // subtitles — otherwise subtitles he switches off at SubDL would mix in.
```
Zeile 613 (vor dem Entfernen):

```text
        // SR-21 (operator instruction 30.11.2026: "Do not cache the login traffic light. Not for subdl, not for
        // os."): the traffic light really logs in. Until here it took the token from the
        // process store (valid for 24 hours) — a changed password thus stayed invisible, and the
        // traffic light said "OK" to a session nobody could substantiate.
```
Zeile 619 (vor dem Entfernen):

```text
            // The login status is the reason — "no access stored" and "the source is throttling"
            // are two different pieces of information, and the operator should be able to tell them apart.
```

## Jellyfin.Plugin.SubdlSync/Api/PacingHandler.cs

Zeile 18 (vor dem Entfernen):

```text
// RS-05: operator order 28.12.2026: "the API limit reached at subdl is different, it goes straight
// into daily recovery". A 429 whose body names the daily allowance skips the retry ladder and is
// handed to the caller immediately so that the source engine can read /api/v2/me and schedule the
// daily-recovery fire.
```

## Jellyfin.Plugin.SubdlSync/Api/ScribeApiClient.cs

Zeile 45 (vor dem Entfernen):

```text
    // ST-04/ST-04 (operator order 02.11.2026: "only the disk cache from now on"): ONE archive cache,
    // and it is the disk cache. It answers inside a run as well — the pack is fetched once and
    // every further episode of it is a read from disk — so the run-scoped layer that used to sit
    // in front of it was removed rather than kept alongside. Two layers meant two code paths and
    // a summary line whose second number was always 0 in practice.
    // Disabled until the pipeline configures it (days and megabytes, either at 0 = off); while
    // it is off nothing is cached, not even within a run.
```
Zeile 555 (vor dem Entfernen):

```text
        // SR-22 (operator instruction 29.11.2026: "The api rate limit on the api calls, the other
        // limit on upload/download" and "like the others too"): the throttling belongs on the
        // API call, not on the fetch — and it belongs in THIS one place.
```
Zeile 567 (vor dem Entfernen):

```text
        // The pause is `MinCallPauseSec` (default 0.5 s) and pulls AFTER every external answer. The
        // daily quota stays untouched by it: it hangs on fetch and submission (`WaitOutDailyLimitAsync`
        // or the quota of the source), not on the pacing of the requests.
        // The inner handler stays the one `new HttpClient()` would have taken: only the pause is
        // added, nothing else changes (cookies, redirects, compression, timeout). That is the
        // operator's condition of 29.11.2026: "Please break nothing". The three legacy clients read and
        // set their cookies themselves via headers anyway (ST-25), they do not depend on the handler.
        // TM-20: the one response store sits in THIS chain — every source that builds its client here
        // inherits it without knowing about it. Only addresses with an entry in the policy are answered.
```
Zeile 1539 (vor dem Entfernen):

```text
            // TM-03 (operator order 10.10.2026): name the integration. Verified live before the
            // change went in — the same search with and without this parameter returned an
            // IDENTICAL payload (HTTP 200, status true, 10 candidates, same content signature),
            // and an unknown value (client=bogus_wert) was accepted just as silently, so the
            // documented value list is a convention rather than a server-side check. Our value
            // cannot break a call, whatever SubDL does with it.
```
Zeile 1844 (vor dem Entfernen):

```text
        // DL-10 (operator order 12.11.2026, "archive always as a whole"): no second shape. If the
        // archive itself was refused, that refusal IS the finding — asking for a single file would
        // spend another quota unit on a shape that cannot hold more than the archive does.
```

## Jellyfin.Plugin.SubdlSync/Api/ScribePostprocessController.cs

Zeile 50 (vor dem Entfernen):

```text
        // UP-27 (operator order 08.10.2026): a MANUAL trigger always runs, with upload switched on
        // or off. The upload binding belongs to the automatic run only, and it is enforced where that
        // run is armed (the scheduler's anchor).
```

## Jellyfin.Plugin.SubdlSync/Api/ScribeQuotaService.cs

Zeile 57 (vor dem Entfernen):

```text
    // SR-42 (operator order 20.12.2026: "apparently it waits until responses from all APIs are
    // available and then draws. just poll per source and then draw individually"):
    // the cache is per SOURCE, not one list for everything. A page that asks one source at a time
    // draws each bar as soon as that source answers, instead of waiting for the slowest one.
```
Zeile 198 (vor dem Entfernen):

```text
        // UP-29 (operator order 15.11.2026, "that should have been the case long ago"): the maintenance slots carry
        // their reason the same way. They deferred for one cause only — a busy run lock — but they used
        // to print the previous run's text beside a fresh moment, exactly like the direction rows did.
```
Zeile 223 (vor dem Entfernen):

```text
        // LG-17 (operator order 19.10.2026): the switched-off directions belong on the SAME line as the
        // deferral ("as status text where the deferred fire at x pm also stands"), so they travel in the
        // same payload. Read before any early return — a page with nothing deferred still has to state
        // that a direction is off.
```
Zeile 256 (vor dem Entfernen):

```text
                // UP-24 (operator decision 04.11.2026): a failure keeps its voice until the worker's
                // NEXT run succeeds — not only while a retry happens to be pending. The row's own red
                // lamp says "failed" (or yellow "defer" while a fire waits) but it never carries the
                // cause, so without this the reason vanishes the moment the fire is consumed.
                // A worker with nothing to report stays silent: no fire and no failure, no entry.
```
Zeile 266 (vor dem Entfernen):

```text
                // UP-29 (operator finding 15.11.2026, "defer by 15 min appears nowhere,
                // instead defer to the old anchor"): the reason is taken from the PENDING FIRE,
                // not from the worker row. The row is the last run's verdict and — by design, UP-24 —
                // keeps its text until the next successful run; pairing it with a fresh moment printed
                // "download quota/rate limit — rescheduled — next attempt 4:24 AM" while the real wait
                // was the library scan that had just deferred the seed by 15 minutes. The direction
                // mapping lives in the helper, so this loop stays direction-blind (UP-24).
```
Zeile 298 (vor dem Entfernen):

```text
                // DL-23 (operator 11.11.2026, "why is postprocessing now reported 2x?"): the armed
                // postprocessing order has its OWN line on the page ("Postprocessing due <when>", UP-27),
                // so it must not be repeated here — the same moment stood twice, once as "Postprocessing
                // due 9:04 PM" and once as "Postproc.: schedule — next attempt Wed 9:04 PM".
                // UP-32 had given it the word "schedule" on this line; that turned a duplicate into a
                // duplicate with a nicer word. The schedule is the other line's job. What stays is the one
                // thing this line alone can say: a FAILED postprocessing run, whose cause would otherwise
                // vanish (UP-24).
```
Zeile 433 (vor dem Entfernen):

```text
            // LG-17 (operator order 19.10.2026, "Upload Postprocessing off please replace completely with manual
            // setting"): the postprocessing has exactly ONE wording
            // is off or the cadence sits on Manual, the fact is the same: it does not run by itself, and
            // its button does. No "off" for this worker.
```
Zeile 531 (vor dem Entfernen):

```text
    // SR-30 (operator instruction 01.12.2026: "the qouta bars on gui status please also into
    // the order subsouce, subdl, os"): the bars follow the same order as cards, tabs and runs — the
    // operator's stored list, otherwise the seats. The order of the self-report is NOT authoritative
    // for that: it leads with SubDL, because that is where the account sits, and the bars would
    // thereby lag behind the page.
    // SR-42: wyzie.io stands BEFORE opensubtitles.com, exactly like its light on the page.
```

## Jellyfin.Plugin.SubdlSync/Api/ScribeReset.cs

Zeile 123 (vor dem Entfernen):

```text
                // UP-26 (operator order 03.11.2026): the archive cache goes with the database. A reset
                // says "forget everything"; keeping hundreds of megabytes of fetched archives behind
                // would mean the next run serves files from a state that no longer exists anywhere.
```
Zeile 132 (vor dem Entfernen):

```text
                // LG-03 (operator order 12.12.2026: "Close gaps"): the measurement store of the
                // audio matching previously sat in NO reset — the refresh pruned only expired rows,
                // a "Reset all" left up to 128 MB of measurements behind. It now goes along.
```
Zeile 488 (vor dem Entfernen):

```text
        // ST-43 (operator instruction 24.11.2026): "all entries of the file" — the only route that
        // ALSO takes completed verdicts and the sidecars. `all` includes the other axes;
        // afterwards the next scan sees the file as new.
```
Zeile 554 (vor dem Entfernen):

```text
                // SR-06: the reset applies to the FILE and the season it sits in — a remembered
                // refusal of the season pack falls with it. Otherwise the episode would go up again and the pack
                // would stay stuck on a refusal the operator has just withdrawn.
```

## Jellyfin.Plugin.SubdlSync/Api/ScribeRunController.cs

Zeile 84 (vor dem Entfernen):

```text
        // The same barrier as in the schedule, but ONLY this one: a disabled direction does not start
        // by hand either — there is no fire in the way there, but an operator setting.
```
Zeile 112 (vor dem Entfernen):

```text
            // Not an error: the dispatcher accepts no second cycle. The operator gets the
            // reason in plain text instead of a silent button.
```

## Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs

Zeile 136 (vor dem Entfernen):

```text
        // LG-20 (operator instruction 18.12.2026: "draw the lamps as soon as they are there please"): one source per
        // call. Before, the whole response waited for the slowest — tvst takes 40 s (SR-47), and
        // the whole block stood on "Checking…" that long (measured 40.3 s on 18.12.2026).
```
Zeile 144 (vor dem Entfernen):

```text
        // SR-13 (operator decision 24.11.2026: "That could also be brought into the maintenance/status
        // engine."): The page no longer builds source clients or reads credentials
        // from the plugin configuration. It asks each source for its self-report and only
        // paints tiles — which lights a source sets is decided by the source.
        // SR-47 (operator decision 15.12.2026: "Ok" on the finding that one sluggish tvst paints seven
        // lights red): the sources are asked IN PARALLEL, each with its own time limit.
        // Before, a foreach ran over ONE HttpClient with a 15 s timeout, and the
        // `catch (OperationCanceledException) { throw; }` tore down the whole
        // response when one source was slow — HTTP 500, and the page painted all eight lights red ("Status probe failed").
        // Measured on 15.12.2026: tvsubtitles.net needed 11.9 s for the start page; three fetches
        // took 20.1 / 16.5 / 16.3 s, the third answered 500. Now a sluggish source costs
        // exactly its own light.
```
Zeile 462 (vor dem Entfernen):

```text
        // SR-43 (operator correction 01.12.2026: "please do not omit com net org api"): the
        // label stays COMPLETE — address and " API" belong to the source's name.
```
Zeile 496 (vor dem Entfernen):

```text
        // UP-33 (operator order 06.12.2026, verbatim: "i want the statistics to become live, e.g.
        // being updated every page intervall"): the stored counters get the state of the
        // RUNNING run added. `AddStatusCounters` only writes at the end of a run — without this addition
        // the statistics jumped in one go instead of working along. Counting happens only while the run
        // is running: after the end its numbers already stand in the row, a second addition would be
        // double.
```
Zeile 737 (vor dem Entfernen):

```text
        // Read from the coordinator rather than the stored row: the fire is live state, the row is a
        // record. Keys are the worker keys, so every worker can hold one.
        //  (operator instruction 06.12.2026, verbatim: "Only the lamp. From recovery-fires.json"):
        // The fire comes from the durable copy, not from the coordinator's store. The
        // store hides expired appointments (ST-01), the file does not — it says whether something
        // is pending, even when the appointment has passed and nobody has picked it up. Without a fire the
        // state of the run applies.
```
Zeile 755 (vor dem Entfernen):

```text
        // LG-17 (operator order 19.10.2026): the off state is NOT painted onto the lamps, and this
        // endpoint does not carry it either — it rides on the deferral status line, which the quota
        // answer feeds (ScribeQuotaService.LocalRateLimitState → `local.off`). The outcome, the detail and
        // a pending fire here stay exactly as they are, so a run never disappears behind a switch.
        // UP-27 (operator order 02.11.2026, "write a log line under the workers when a
        // postprocessing is due. Line is dropped when started"): the armed moment is reported on its
        // OWN field. It deliberately does NOT ride on the worker row: every finished upload run arms it,
        // so the row would sit on yellow "defer" permanently and the light would stop meaning anything.
        // LG-18 (operator instruction 19.11.2026): the deferred cycle has no worker row on
        // which its report could hang — hence its own fields, as with postprocessing (UP-27).
```
Zeile 802 (vor dem Entfernen):

```text
        // UP-33 (operator 21.12.2026, verbatim: "both should reflect what is happening right now"):
        // while a direction works, its lamp IS the live state. The stored row is written when the run
        // ends — and a deferral can be stored while the queue is still being worked through — so the
        // page showed "defer" beside a moving bar on 21.12. The live progress is the truth for the
        // moment; the row stays the truth for a finished run.
```
Zeile 810 (vor dem Entfernen):

```text
        // SR-42 (operator instruction 02.12.2026, verbatim: "The recovery fire belongs only in the workers
        // line and only when it is due. Nobody gave the order to write that in there"): the
        // restart belongs to the workers list, not in the quota box. Only a
        // PENDING fire is reported — GetPendingFires already omits expired appointments (ST-01), and the
        // fetch is the direction in question (ss, os, subdl).
```
Zeile 899 (vor dem Entfernen):

```text
        // RS-11-Nachtrag 5 (operator 29.12.2026): Kind stays the real type (day/hour/database/
        // oshash/postprocess/refetch); a bool Respaced says that the appointment was shifted due to
        // lock-spacing. Day/hour carry the token "respaced" (lock-busy/rate-limit respacing),
        // the maintenance slots carry "lockbusy", and the refetch anchor from GetCycleDeferral is the
        // deferred cycle anchor.
```
Zeile 948 (vor dem Entfernen):

```text
                // RS-11-Nachtrag 6 (operator instruction 29.12.2026): refetch follows the direction
                // switches. Both on → both; only download → download; only upload → upload; neither →
                // the refetch row is omitted entirely, unless the library id correction worker is
                // enabled, in which case the cycle still runs and the row shows a seed cycle without
                // a direction pipeline.
```
Zeile 1086 (vor dem Entfernen):

```text
            // RS-11-Nachtrag 5: the unified next-fire list with ISO-8601 UTC stamps and a Respaced flag.
            // Empty directions are omitted by the page, not by the endpoint.
            // RS-11-Nachtrag 7 (operator instruction 29.12.2026): RetryCount is the already-consumed
            // counter (0 = none); RetryLimit is 16 for respaced rows or the configured fire cap for
            // day/hour rows (0 = no counter). The page computes the displayed x as min(count + 1, limit).
```
Zeile 1112 (vor dem Entfernen):

```text
                // UP-25 (operator order 02.11.2026): while a worker runs, the dry flag is the LIVE one.
                // The stored row is written when the run ENDS ("run" can also be written by the wait cap
                // of a cycle that is still working), so reading the row alone left "run" without the
                // marker exactly when the operator was watching. The live configuration is the truth
                // during a run; the stored flag stays the truth for a finished one.
```
Zeile 1412 (vor dem Entfernen):

```text
        // SR-43 (operator instruction 01.12.2026: "cut the lamp texts so short that everything fits in one phone line
        // inclucive system messages like the ssl connect...."): a system message is a state,
        // not a stack trace. Known cases get one word, everything else is truncated; the full text
        // still stands in the log, where one needs it.
```

## Jellyfin.Plugin.SubdlSync/Api/SeasonEpisodeIndex.cs

Zeile 68 (vor dem Entfernen):

```text
        // UP-23 (operator order 02.11.2026): TMDb answers FIRST. IMDb's public GraphQL endpoint
        // ignores `filter:{includeSeasons:["1"]}` — asked for season 1 of tt33270224 it answered
        // `total: 20` with episode numbers 1..20, the whole series, where the season has 7 and 4 of
        // them have aired. That number decided completeness: the season could never be complete and
        // stayed single forever. TMDb's season endpoint is per season and correct; IMDb is only the
        // fallback for titles TMDb has never heard of.
```

## Jellyfin.Plugin.SubdlSync/Api/SourceSettingsView.cs

Zeile 113 (vor dem Entfernen):

```text
    // CF-14 (operator wish 25.11.2026: "We could introduce abbreviations for the tabs SubDL, tvst, mst"):
    // the tab carries the source's abbreviation, the card header continues to carry the full name. It comes from
    // the source's capabilities (SourceCapabilities.Tab), not from a list in the page.
```
Zeile 119 (vor dem Entfernen):

```text
    // ST-32 (operator finding 22.11.2026: "The on under change order never goes off"): the indicator of the
    // order showed "configured" — that is, only whether the file is complete. Whoever switches both directions
    // of a source off still reads the file as complete, and the indicator stayed on "on".
    // "Participates" is the right statement: configured AND at least one direction open.
```
Zeile 234 (vor dem Entfernen):

```text
        // SR-20: what was explicitly cleared in THIS call. A mandatory field that the operator
        // is deleting right now is therefore not "missing" but "gone" — the source then shows as not
        // configured (`Configured: false`), and that is a valid statement, not an error.
```
Zeile 243 (vor dem Entfernen):

```text
            // SR-20 (operator instruction 29.11.2026: "Please fix secret fields"): a secret could
            // NOT be deleted via this route — neither with `null` nor with `""`; both were
            // silently ignored (`written: []`), the old value stayed in the file.
            // Now two separate statements: `null` means "I say nothing about it" and leaves the value
            // standing; the explicitly empty text means "delete it" and removes the entry. The page
            // only ever sends a secret when something was really typed (ST-33/CF-15), so
            // an empty field cannot come from there — but for scripts and the operator the way
            // is open.
```
Zeile 398 (vor dem Entfernen):

```text
            // ST-30 (operator announcement 22.11.2026: "Too much talk in sources gui description."): brief,
            // english, without lecturing. The page is English; a German sentence in the middle of the card was
            // the most conspicuous remnant of the old implementation.
```
Zeile 418 (vor dem Entfernen):

```text
        // SR-24 (operator finding 04.12.2026: "why does ss still count as on?" — download of the fifth source
        // off, the order indicator green anyway): a direction may only count if the source
        // has it AT ALL. The fifth source cannot upload (`CanUpload = false`), so it never
        // writes an `uploadEnabled` into its file — the fallback "file says nothing = on" turned that into
        // a yes and kept the indicator green although both existing directions were off. The card said
        // "Download off", the order said "on": two statements about the same source.
```

## Jellyfin.Plugin.SubdlSync/Api/StatsProbe.cs

Zeile 142 (vor dem Entfernen):

```text
        // LG-06 (operator, 14.12.2026: "take zip file, count contents"): what is counted is the
        // submitted body. A single body with HI and plain text is TWO subtitles, not one.
```

## Jellyfin.Plugin.SubdlSync/Api/TmdbImdbResolver.cs

Zeile 989 (vor dem Entfernen):

```text
                            // The year was wrong; the title alone was enough. The RETRY stays
                            // (TM-07); the counter that used to report it here was withdrawn
                            // (operator order 08.10.2026), so nothing is raised — the log line
                            // below the search is what names the recovery now.
```

## Jellyfin.Plugin.SubdlSync/Api/TvSubtitlesClient.cs

Zeile 392 (vor dem Entfernen):

```text
        // SR-37 (operator 23.12.2026: "series list 1 h to shelf"): the list is 210 KB and costs
        // 11,3 s (measured). It only lived in this instance's memory, so every restart and every new
        // client fetched it again — and both directions need it: the download resolves through it,
        // the upload looks the series up in it (TvstShowLookup).
        // SR-34: the series list is a page like any other — the one shelf inside GetStringAsync
        // carries it now, so the private scope of SR-37 is gone.
```
Zeile 1898 (vor dem Entfernen):

```text
            // RS-17 (e) (operator instruction 09.12.2026: "First see what is there, then access it"): the
            // overview first. If it does not name the language, the season ZIP is not even
            // requested — no grab at a button the site itself does not carry.
```
Zeile 2792 (vor dem Entfernen):

```text
        // SR-34 (operator order 25.12.2026: "Advantage: everything would first have to hit the cache
        // requests"): every page of this client goes through the one shelf. Until here six of the ten
        // fetch sites asked the site on every call — the search page, the show page, the episode
        // index, the entry list and the subtitle page had no shelf at all.
```

## Jellyfin.Plugin.SubdlSync/Configuration/PluginConfiguration.cs

Zeile 265 (vor dem Entfernen):

```text
        // RS-01 (03.10.2026, user decision): the transfer RATE per hour, clamped 100-500. It paces
        // the interval between two real transfers (3600/rate, ±30 %, RS-03) — it is NOT a ceiling.
        // The plugin kept a per-run hourly call bucket here until 03.10.2026 and could stop a run on
        // it; SubDL publishes DAILY counters only, so that budget was our own invention and stopped
        // runs the server would have allowed. Removed.
        // (17.09.2026): default raised 100 -> 400, range 100-500 (user decision, Matrix DM)
        // Operator order 18.11.2026: range 50-500, default 450 — SubDL allows 500 uploads or
        // downloads per hour, so the ceiling of the range IS the server's own limit and the
        // default sits just below it (RS-01).
```

## Jellyfin.Plugin.SubdlSync/Data/Entities.cs

Zeile 191 (vor dem Entfernen):

```text
    // ST-20 (operator correction 22.11.2026): the FILE CARRIES NO PACK. A file contains tracks in
    // many languages, and a source's pack maintains ONE language (and HI) — the affiliation is
    // therefore that of the track. ST-20: it also carries no display string any more; its id IS the text.
```
Zeile 455 (vor dem Entfernen):

```text
    // ST-19 (operator correction 22.11.2026): THE PACK HOLDS THE MEMBERSHIP, not the track. A field
    // `PackId` here was the fault that pulled all 315 tracks into the EN-HI pack: it came from the
    // FILE, and a file carries tracks in many languages. The affiliation now stands in the
    // mapping table `pack_track` (PackId, TrackId) — the pack's array, row by row and queryable.
```

## Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs

Zeile 1743 (vor dem Entfernen):

```text
            // LG-05 (operator instruction 12.12.2026: "Single subtitles downloaded (files/subs)"): the
            // two sub numbers next to the file numbers. They reach an existing file additively,
            // like the counters of CF-17 — and exactly this case was the defect on 12.12.2026: the
            // first version raised the marker and forgot the columns, the fresh file had them from the
            // model, the existing one did not, and the statistics answered empty, because every SELECT through
            // the model failed on "no such column: DownloadedSubs".
```
Zeile 1954 (vor dem Entfernen):

```text
            // ST-03 (operator order 10.10.2026): refresh the query statistics in the SAME pass.
            // VACUUM shrinks the file; ANALYZE is what fills sqlite_stat1 — the row count and the
            // rows-per-key average of every index — and sqlite_stat1 is what the query planner reads
            // to pick an index. Without it the planner only guesses, and the guess is measurably
            // wrong: on "MediaHash = ? AND Status = ?" against this schema it chose IX_embeds_Status
            // before the statistics existed and IX_embeds_MediaHash after, and MediaHash is the
            // selective one (13 rows per key against 29).
```
Zeile 2768 (vor dem Entfernen):

```text
        // ST-47 (operator question 15.12.2026: "Are there generell recommendations how to handle a
        // sqllite db to optimise pace and ram at the same time?"): the page cache is explicitly
        // set to the default of 2 MB per connection (-2000 counts KiB; a positive value counted
        // pages). Measured on 15.12.2026 on a file with 50,000 rows / 14.9 MB: cache_size
        // 100 KiB to 100 MB change neither the runtime (0.46-0.54 s) nor the peak RSS — the
        // operating system's page cache does the work, not SQLite. The cap stands here
        // so that the value does not drift with another SQLite translation; it yields no more RAM.
```

## Jellyfin.Plugin.SubdlSync/Data/SourceMatrixMigration.cs

Zeile 142 (vor dem Entfernen):

```text
            // BACKUP FIRST — before the first change to the file, and with the COMPLETE
            // legacy data in it (operator requirement 21.11.2026: "No duplicate data set … the
            // legacy data may continue to exist only as a safety copy"). A WAL remnant is folded in
            // beforehand, otherwise the copy lacks everything since the last checkpoint (ST-13).
```
Zeile 216 (vor dem Entfernen):

```text
            // ST-19: the legacy table falls the same way — a mark table beside the matrix would be the
            // duplicate set that the operator requirement forbids.
```

## Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs

Zeile 1091 (vor dem Entfernen):

```text
        // UP-42 (operator 19.12.2026: "adapt the old working state again") —
        // the pair rule applies again: if the position finds no row, the mark is written on the PAIR
        // (medium, language, HI), exactly as before schema 20. Without this fallback the run wrote
        // `subjects=0 → NOTHING` and the receipt was missing on the next run.
```
Zeile 1100 (vor dem Entfernen):

```text
        // UP-44 (operator 19.12.2026: "read the old state, understand it, apply it") — before schema 20 the
        // mark was a bare key (medium, kind, language, HI) and needed no row. If there is
        // neither track nor file, it is stored under exactly this key instead of expiring.
        // UP-42: the receipt hangs on the EPISODE. It is written in addition to the file subject,
        // so that another release file of the same episode finds it too.
```
Zeile 1710 (vor dem Entfernen):

```text
        // SR-21 (operator request 30.11.2026: "please also check the download mark for os"): a provenance
        // that already is a source key stays itself. Up to here everything that did not look like
        // "tvsub" or "movie/msub" fell back to SubDL — so a provenance "os" wrote its
        // fetch id into the row of subdl.com, and SubDL saw a find it never made.
```

## Jellyfin.Plugin.SubdlSync/Pipeline/BrokenSubtitleReports.cs

Zeile 122 (vor dem Entfernen):

```text
            // UP-51 (operator instruction 07.12.2026: "also the tolerance"): the gate's bracket is
            // part of the measurement. A recipient who only reads "2394s vs. 1290s" cannot judge
            // whether that is within range — the tolerance tells them, without them knowing the setting.
```

## Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs

Zeile 470 (vor dem Entfernen):

```text
    // SR-28 (operator decision 03.12.2026, verbatim: "Lock for the run yes, permanently no."):
    // candidates whose content was already fetched once in THIS run and rejected as known.
    // The lock is a field of the run — no database row — and no longer applies to the next run.
    // Measured: 91 of 100 rejects were duplicates, Person Of Interest S02E01 four fetches
    // in one minute (04:39/04:40).
```
Zeile 737 (vor dem Entfernen):

```text
            //  (operator order 28.12.2026: "No special role for subdl"): ONE rule for every
            // source. The third strike ends its part in THIS run and arms a dedicated fire by the hour
            // rule — the same shape as an exhausted subsource hour budget (SR-24/SR-24): anchor is the
            // hour after next, plus 5 to 35 minutes of jitter. The split by quota capability (SR-24)
            // and the forced pause (SR-24) have fallen.
```
Zeile 976 (vor dem Entfernen):

```text
        //  (operator order 01.12.2026: "Autosync please only for the duration the autosync is invoked
        // on run"): the row stands from now on at "run" for EXACTLY this call and goes back
        // afterwards. Before this, the run opened it at the edge of the download (MarkAutoSyncRunning) — it was blue
        // as long as the download ran, even when there was nothing to fix.
```
Zeile 1143 (vor dem Entfernen):

```text
        // LG-07 (operator order 18.11.2026): the download is measured as well — item list,
        // item loop and the whole run, one line each at `Detail` (Debug LogMode).
```
Zeile 1238 (vor dem Entfernen):

```text
        // SR-26 (operator order 02.12.2026: "I want the plugin to work resource-efficiently.
        // without GB of RAM"): a measured number per run instead of a guess.
        // `GC.GetTotalAllocatedBytes` counts ALL allocations of the process during the run,
        // including the ones discarded right away — exactly the figure that makes a run expensive and
        // that does not show up in `docker stats`, because it was collected long ago. The
        // starting value is taken HERE, not at process start: foreign work (Jellyfin's
        // scans, image processing) runs in the same heap and would otherwise distort the number.
        // Limit of the measurement: if the run overlaps with a scan, it carries that scan's share
        // as well — the number is then too high, never too low.
        // SR-28: create the dedicated report database (idempotent) and remove everything expired —
        // 65 days for every state, done or not. This runs at the start of the run, so that the file
        // does not grow through old jobs when there is nothing to report.
```
Zeile 1387 (vor dem Entfernen):

```text
            // ST-16 (operator order 18.11.2026: "And that in general. So not per track, not
            // per run, per file"): what the PREVIOUS item wrote now goes into the file.
            // Until today everything lay in the ST-16 bracket until the end of the run, and a restart in the middle of the
            // run rolled it back. No-op when nothing is open.
```
Zeile 1471 (vor dem Entfernen):

```text
            // DL-13 (operator order 12.11.2026): when an episode was served from a season pack, the
            // remaining episodes of that SAME release are worked immediately after it — the archive
            // is in the cache, so they cost neither a download nor a wait for their own turn. No
            // completeness check: whatever the release covers gets served.
```
Zeile 1477 (vor dem Entfernen):

```text
                // DL-13: the pack that just served this episode names the other episodes of its own
                // entry, so the ones already waiting further back in THIS run's queue come along right
                // behind it. Only the queue — an episode nobody queued stays untouched (operator
                // order 13.11.2026: "but only those in the queue"). The archive is in the cache, so
                // they cost no download, and the per-item open-pair check still drops any that have
                // the language before an API call is made.
```
Zeile 1564 (vor dem Entfernen):

```text
        // DL-28 (operator order 12.11.2026): a saved subtitle is a file Jellyfin has not seen yet.
        // After the walk — and only when something was really saved — each affected library gets
        // the narrow "new and updated files" scan, so the subtitles appear without waiting for the
        // next full database scan. One call per library, never per file; the run does not wait on it.
```
Zeile 1801 (vor dem Entfernen):

```text
        // RS-04 (user decision 28.09.2026): the 429 alone does not prove the
        // allowance is spent — ask the counters first (same source the settings page
        // shows). A trip that left quota free is a rate-limit respacing, not a
        // day-long stop: it gets one fire after JobSpacingMinutes.
        // RS-16 (a) (operator correction 10.12.2026: "But that is a bug", on RS-16 (c)/(d)):
        // an unreadable answer is NO answer about the allowance. It does not take the source out
        // of the run, but falls back to the ladder — the daily path applies only to a
        // CONFIRMED `Spent`.
        // SR-13: allowance via the status contract.
```
Zeile 1821 (vor dem Entfernen):

```text
            // SR-24 (operator order 04.12.2026: "And pause is wrong. I want a recovery fire,
            // like for the daily limit as well"): the fifth source no longer reports its empty HOUR as
            // "Paused", but like the daily limit as "Spent" with a deadline — it thus runs through
            // the same path. This branch stays for a source that pauses on its own: it does not take part
            // for the rest of the run, without a fire (SR-24).
```
Zeile 1862 (vor dem Entfernen):

```text
        // SR-28 (operator correction 30.11.2026: "No retry, no pause"): the allowance is
        // used up — the source is therefore out for the REST of this run, not only for this
        // one fetch. Before, every further item asked it again: measured on prod on 30.11.2026
        // 341 OS calls in 29 minutes, median 4 s apart, the same answer every time ("renewed in
        // 18 h 23 m"). If another reason is in play (network, access), UP-39 has already taken the
        // source out; here comes the case that only the source itself knows.
```
Zeile 1875 (vor dem Entfernen):

```text
        // SR-24 (operator order 29.11.2026: "Furthermore the recovery fire should also be
        // introduced for ost.com"): the reset comes from the SOURCE that sent the 429. Until here
        // only `_api.RateLimitResetUtc` stood here — the header of subdl.com. A 429
        // from opensubtitles.com has no such header, so its fire landed on "next
        // UTC midnight", although the source names its reset itself (`reset_time_utc`, measured:
        // 23:59:59 UTC). Order: self-report of the source asked, then the header, then
        // UTC midnight as an emergency anchor.
```
Zeile 1999 (vor dem Entfernen):

```text
        // QA-03 REMOVED (operator order 08.10.2026): the file-missing give-up and its counter are
        // gone from both pipelines — "Alleinige Aufgabe database refresh". The seeder already refuses
        // an item whose file is gone before it can enter a queue, so this branch could only fire for
        // a file that vanished mid-run, and that case is reported as a failure below rather than
        // counted towards a give-up. The registry cleanup it performed now belongs to the refresh's
        // phase 3b, which does it by PATH on every run and behind the same fail-safe as its
        // neighbours.
```
Zeile 2101 (vor dem Entfernen):

```text
        // DL-21 (operator order 08.10.2026): a gate rejection no longer closes a pair. The QA retry
        // limit is the FIT's budget (DL-21) — it says how often another candidate may be fetched
        // hoping for a provable correction, not how often a language may be tried. The give-up filter
        // that used to sit here removed a pair from the work list after N gate rejections, which made
        // a file whose candidates are all badly ripped look "settled as unavailable" and stopped it
        // ever being searched again. What still bounds the work on such a file is the download budget
        // (DL-01) per run, plus the burned-release memory (ST-12) so the same discard is never
        // fetched twice.
```
Zeile 2149 (vor dem Entfernen):

```text
        // RS-18 (operator order 09.12.2026: "Memo duration … refetch interval minus 3 h I would
        // say dynamically"): the deadline of a remembered failure is THIS entry's interval minus
        // three hours — and the interval comes from the SAME function as the gate above
        // (`NextAskGap`), so that memo and re-ask do not drift apart. Without an interval
        // (Manual/Never) there is no deadline; then only the running run remembers.
        // RS-17: the interval is the interval — an empty answer no longer extends it.
```
Zeile 2337 (vor dem Entfernen):

```text
                    // TM-25 (11.10.2026, operator decision): a parsed title that still carries brackets or
                    // percent signs is not a title — refusing here keeps the banal mis-hits out ("English"
                    // → "Johnny English"; a name whose title is only "S01"). 54 of 1224 measured.
```
Zeile 2351 (vor dem Entfernen):

```text
                        // TM-23/TM-24 (11.10.2026, operator decisions): this fallback CONFIRMS, it never
                        // guesses. A series without a year is resolved through the episode its name states
                        // (61 of 70 series names carry no year, and the loose first-hit route was right 4 of
                        // 14 times). A film without a year stays unresolved instead of being pinned to TMDb's
                        // most popular namesake. An id the name states counts only when the title route agrees
                        // with it — one measured entry stated an id belonging to a different film.
```
Zeile 2404 (vor dem Entfernen):

```text
            // DL-02 (operator order 08.10.2026): the IMDb/TMDb match is a HARD criterion — the
            // switch that could soften it is gone. An item with no resolvable id does not search
            // SubDL at all. The removed soft mode ran a film_name search on a PARSED FILENAME, and a
            // title-only hit on a wrong-year release is exactly the mis-download this gate prevents —
            // the switch that could let it through is gone (no replacement; see DL-02).
```
Zeile 2433 (vor dem Entfernen):

```text
        // DL-02 (operator order 08.10.2026): an id-less item (no IMDB, no TMDB at all) does not
        // search SubDL, full stop — the switch that once let it continue with the TMDB id alone is
        // gone. This second gate stays because an item can still arrive here id-less: the TMDB
        // fetch above needs a tmdb id to begin with, and directed fires never ran the ladder.
```
Zeile 2498 (vor dem Entfernen):

```text
        // DL-21 (operator order 08.10.2026): the QA retry limit is the FIT's budget (DL-21), so it no
        // longer removes a language from the search. The removal that used to sit here — "QA-exhausted
        // pairs are removed BEFORE the search" — was the other half of the give-up the operator
        // removed; keeping it would have left the same silence at a different place in the run. What
        // bounds a hopeless file now is the download budget per run (DL-01) and the burned-release
        // memory (ST-12), both of which leave the search itself intact.
```
Zeile 2543 (vor dem Entfernen):

```text
        // SR-08 (operator order 21.11.2026: "Every engine works for itself"): the HI hits
        // are kept PER ENGINE, not in a shared pot. The key is the source;
        // the collection is read in the order in which the engines were asked
        // (`sourceOrder`) — see `HiPoolForLanguage` further below.
```
Zeile 2580 (vor dem Entfernen):

```text
            // RS-16 (operator order 09.12.2026: "But 3 sources are out" and "Very good.
            // We search something at subdl that we then cannot download"): the main search is
            // checked ONCE per run against its FETCH pot before it searches. Until here only the
            // 429 branch below asked, and that reads the SEARCH pot — an empty fetch pot with a free search
            // thus stayed invisible: measured on 09.12.2026 SubDL stood at 50/50 downloads, had
            // 1,882/2,000 searches free and was still asked (20 requests in 65 s). A hit that
            // one may not fetch is none.
```
Zeile 2616 (vor dem Entfernen):

```text
            // (16.09.2026, user decision): v2 filename batch (BACKUP) REMOVED — it added a
            // filename-similarity second pass on top of the v1 search for nothing. With DL-02 hardened
            // (operator order 08.10.2026) the v1 MAIN search is an ID search, period: no title anchor,
            // no soft-mode rung. Main path is the episode-exact v1 search (GET /api/v1/subtitles by
            // imdb/tmdb + season/episode, unpack=1); no v2 search remains in the download path.
```
Zeile 2690 (vor dem Entfernen):

```text
                    // SR-24 (operator announcement 30.11.2026: "On the hourly limit ss pause/remove
                    // for the current run"): only the HOURLY budget is empty — the source drops out of the chain
                    // for this run, and NO fire is scheduled. In an hour it is
                    // back by itself; a fire belongs to the DAILY budget alone.
```
Zeile 2696 (vor dem Entfernen):

```text
                        // SR-24 (operator announcement 30.11.2026: "on the hourly limit also a recovery fire, only just
                        // with plus 2 min to plus 5 min jitter"): the source pauses for this run, and
                        // the fire stands on the deadline of the answer — reset plus 2 to 5 minutes. The same
                        // aggregation rule applies as for the day: the latest of all deadlines wins.
```
Zeile 2709 (vor dem Entfernen):

```text
                    // RS-16 (c) (operator correction 10.12.2026: "But that is a bug"): the same rule
                    // for the SEARCH. An unreadable answer is no answer about the allowance; it does not
                    // take the main search out of the run for the day, but costs one strike
                    // (RS-06/SR-24). Only a confirmed `Spent` enters the daily path.
```
Zeile 2819 (vor dem Entfernen):

```text
            // RS-17 (operator order 09.12.2026: "Maybe one can skip the sources searched that
            // were successful within the refetch deadline"): a source that has already asked for this
            // entry within the deadline is not asked again. It counts as
            // DONE, not as failed — only thus can the stamp land when in this run
            // another source is missing. Without this memo every follow-up asks the same sources
            // again, and the weekly interval never comes about.
            // RS-17: ONE rule for both sides — `IsSourceDue` computes with `NextAskGap` and the
            // tolerance from RS-17, exactly like the gate above. Two computations for the same question otherwise
            // drift apart (finding 09.12.2026).
```
Zeile 2911 (vor dem Entfernen):

```text
            // SR-41 (operator correction 30.11.2026: "Didn't we say that on a download quota the
            // respective engine no longer searches either, with a special case for subsource?"): SR-28 applies
            // to EVERY source, not only to the main search. If the FETCH allowance of this source is
            // used up or it is paused, it is not searched at all — a candidate that one
            // may not fetch is none. Measured on 30.11.2026 on prod: opensubtitles.com stood at
            // 20/20 fetches and was still asked 40 times, 39 items, 12 errors, 0 hits.
            // The special case of the fifth source lies in its OWN statement: it keeps no
            // fetch allowance but rates per window, and its answer reports Spent/Paused already from
            // the daily/hourly window (SR-41, SR-24). Nothing source-specific is checked here.
```
Zeile 2932 (vor dem Entfernen):

```text
                    // SR-24 (operator announcement 01.12.2026: "daily quota exceeded: recovery fire plus 30min
                    // plus 300 min or later if already one scheduled"): if the statement names a deadline, it becomes
                    // the fire. The DAILY budget of the fifth source carries one (next UTC midnight
                    // plus 30..300 min), the HOURLY budget no longer ("no recovery fire"). The collection point
                    // keeps the later of the two fires — "or later if already one scheduled".
```
Zeile 2939 (vor dem Entfernen):

```text
                        // SR-24 (operator order 01.12.2026: "Yes, nevertheless apply the
                        // recovery fire plus 30... 300 minutes to all daily limits. All 3 os, ss, subdl"): the
                        // diced extra applies to EVERY daily limit, not only to subsource. The path
                        // via ScheduleRecoveryFire dices it (30..300 min, crypto RNG) and places it
                        // on the source's deadline; ScheduleRecoveryFireAt does NOT set it.
                        // Exception: subsource already carries the extra in its own deadline (DayFireAt =
                        // next UTC midnight + 30..300) — there it would otherwise be added twice.
                        // SR-24 (operator order 02.12.2026: "please choose the jitter for ss sufficiently at 15 to 45
                        // minutes. Jitter for os and subdl stays at 30..300 minutes"): the fifth
                        // source dices its own window, the others stay at 30..300. Both paths
                        // now dice — SR-42 removed the extra from the bar, so it must not
                        // be missing here any more (before, the deadline of the fifth source already carried it).
                        // SR-24: the WINDOW of the statement decides the extra — "hour" gets
                        // 5..15 min (empty hour), "day" at the fifth source 15..45 min (SR-24),
                        // everything else the general 30..300 min (SR-24).
                        // SR-24: the same routing as in the search — the window of the statement
                        // decides the pot (hour = own fire, day = vote without jitter,
                        // afterwards one dice throw of 30..240 minutes).
```
Zeile 2971 (vor dem Entfernen):

```text
            // SR-23 (operator order 01.12.2026: "The ladder should also run for hi"):
            // the variants are missing just like a regular language, so the ladder runs
            // for them as well — one pass per source and per variant language with `hearingImpaired: true`.
            // Before, `variantMissing` went exclusively to the main search; tvst and subsource were
            // not asked at all for a title that was only missing the HI version.
```
Zeile 2986 (vor dem Entfernen):

```text
            // UP-50 (operator: "This should long since have been so"): the languages of one side go out in ONE
            // request per source. The API takes a comma separated list and states the price plainly —
            // "A search costs 1 request per source", independent of how many languages it names. The
            // loop before asked once per language, so the second language paid the full price for the
            // same answer. What still runs per side is only the HI pass, because subdl keeps `hi` in its
            // key () and the other sources answer both sides with `hi` left out (SR-42).
```
Zeile 3087 (vor dem Entfernen):

```text
        // UP-25 (defect fixed 02.10.2026): NOT in a dry run. The stamp is a stored verdict
        // about this item, and a dry run may write none — "what a dry run leaves behind must
        // not change what a later run finds". Without this guard the clock ran anyway, so a
        // dry run made every item it reported read as `not due` for the whole refetch
        // interval: the very run meant to answer "what WOULD happen" silently suppressed the
        // next real one. Unlike the old download mark there is no invalidation pass to undo
        // a wrong stamp — the pipeline trusts it — so this one did not self-heal.
        // TM-14 (user correction 15.11.2026): the interval belongs to the MAIN SEARCH. If it did not run in this
        // run (its switch off or not configured), it is also not stamped as "asked"
        // — otherwise a tvst-only run would push the next SubDL search out by the whole
        // interval, although SubDL was not asked at all.
        // SR-28: the same principle for the interval itself — half a run is no stamp. If in
        // this item a scheduled source failed (no answer or already taken out of the run
        // before), nothing is stamped at all: the item stays due and is asked again in the next run,
        // instead of counting as "asked" for the whole interval. The sources with which it was
        // stamped go into the stamp (Entities.LastSearchSources), so that a
        // changed source state later lifts the interval by itself.
        // RS-19 (operator decision 09.12.2026: "Do we still need the collector sheet?" — "Yes", it
        // is to go): there is no collector sheet any more. What was asked stands in the source sheets
        // (RS-17/RS-19), and those also decide the due date. Only one thing remains here: if something came,
        // the empty memo falls, so that the next question does not wait for the long interval.
```
Zeile 3233 (vor dem Entfernen):

```text
            // RS-17 (operator clarification 10.12.2026: "We no longer have any long stamp"):
            // the long stamp from DL-28 stood here — an empty answer took the whole entry out of
            // circulation for seven intervals (up to 30 days). Since RS-17 the source sheets decide
            // when it is asked again; a stamp over the whole entry would have overwritten that decision.
            // An empty basket is therefore only a statement in the log.
```
Zeile 3274 (vor dem Entfernen):

```text
            // SR-08 (operator order 21.11.2026: "Every engine works for itself"): the HI side
            // of THIS language, engine for engine in the order in which it was asked. No basket
            // knows another — whoever was asked first also stands first on the HI side, and
            // an engine without its own HI hits brings no foreign ones along.
```
Zeile 3295 (vor dem Entfernen):

```text
            // TM-14, second part (operator order 15.11.2026: "Before the start of the respective endpoint
            // check whether it is enabled via toggle"): the start of every endpoint asks the
            // switch via SourceAllowed, not via the toggle directly — the same check stands
            // before every fetch of a candidate.
```
Zeile 3445 (vor dem Entfernen):

```text
            // DL-20 (operator order 08.10.2026): corrected and unprocessed files take their
            // numbers from OPPOSITE ENDS of the range, so they need counters of their own. One
            // shared counter would let an unprocessed file consume slot 01 and push a corrected
            // file to 02 — the operator's rule is that a corrected file starts at 01.
```
Zeile 3451 (vor dem Entfernen):

```text
            // DL-21/DL-07 (operator order 08.10.2026): ONE number bounds this walk — the configured
            // "Auto-Sync attempts and max. download/search limit". It is the same setting that decides
            // how many candidates per language the SEARCH fetches (DownloadBudget), because the two
            // were always the same intent: how many candidates the Auto-Sync may pull before it gives
            // up on this language.
```
Zeile 3464 (vor dem Entfernen):

```text
            // DL-21 (operator order 08.10.2026): the Auto-Sync's refusal does NOT end the walk — the
            // operator asked for the download to REPEAT until a candidate's correction proves itself
            // against the audio, bounded by the ONE correction-attempts setting (walkLimit above):
```
Zeile 3468 (vor dem Entfernen):

```text
            //   refusalsThisRun — candidates pulled and handed to the Auto-Sync, which could not prove
            //                     a correction. Each one is KEPT, so this is also the number of
            //                     unprocessed files written. Only FITS are counted: a gate rejection
            //                     (language, structure, min-cues, runtime, FPS) is a verdict on the
            //                     candidate, not a pull the Auto-Sync worked on — the walk moves on
            //                     (DL-21).
            // UP-41 (operator finding 16.11.2026): the hearing-impaired pool is WALKED, and it also
            // carries the main track when the regular pool ran dry.
```
Zeile 3561 (vor dem Entfernen):

```text
                    // UP-41 (operator order 06.12.2026: "As in the report database"): the same lock
                    // now applies for 65 days instead of only within the run — the candidate is skipped
                    // BEFORE the fetch. Measured on 06.12.2026: 88 candidates fetched in one day and rejected as
                    // known, against 35 stored files; every new run fetched them again.
```
Zeile 3714 (vor dem Entfernen):

```text
                                        // DL-20 (operator order 08.10.2026): the HI variant follows the
                                        // SAME rule as the main track — aligned 01, 02, 03 … upward, not
                                        // aligned 99, 98, 97 … downward. The HI pool is where the drift
                                        // lives, so it is the pool most likely to land in the reserved
                                        // block; leaving this branch on the old rule would put a corrected
                                        // HI file at 01 beside an unaligned one at 01 as well.
                                        // DL-27: the shared builder, not a hand-written
                                        // concatenation — the same rule the reader parses.
```
Zeile 3905 (vor dem Entfernen):

```text
                                    // LG-09: fetched, but the content is already known — a distinct
                                    // outcome that previously looked exactly like "not saved".
                                    // SR-28: the content is known — the candidate is locked for the REST
                                    // of this run, so that it is not requested again and again.
                                    // UP-41: since 06.12.2026 this lock additionally applies for 65
                                    // days in the report database — the next run skips it BEFORE the
                                    // fetch (operator: "permanently no", i.e. limited).
```
Zeile 3920 (vor dem Entfernen):

```text
                                // LG-09: the HI fetch was thrown away by a gate, with the measured
                                // value — four silent exits produced the "14 searches, 1 file" picture
                                // that could not be explained from the log at all.
                                // SR-28 (operator order 03.12.2026, after the measurement "2 of 100
                                // were actually skips"): a candidate that the source was not
                                // ALLOWED to answer — allowance exhausted, source out of the run —
                                // is NO reject. The main path has counted that as a
                                // skip since SR-41/SR-41; the HI branch counted it as a reject and inflated the counter.
```
Zeile 3953 (vor dem Entfernen):

```text
                                // DL-16 (operator order 10.11.2026): the SDH walk measures the SAME
                                // verdicts as the main track — a cue running over the whole film, a
                                // span 763 s off the runtime — and said nothing, because only the main
                                // path filed reports. Measured that morning: two of the run's four
                                // rejects were exactly this (one film EN structure, DE runtime).
                                // Same categories, same wording, same switch. Filed HERE and not at run
                                // end, because the end-of-language flush only runs when nothing was
                                // saved — and the main subtitle usually IS saved, which is how these
                                // two findings died.
```
Zeile 4130 (vor dem Entfernen):

```text
                // TM-14, second part (operator order 15.11.2026: "Before the start of the respective
                // endpoint check whether it is enabled via toggle"): the switch of the SOURCE
                // decides about the fetch, not the list the candidate comes from — the
                // lists of both sources are mixed since TM-14, so a candidate can come from a
                // search that ran when the switch was still on. Off means SKIP,
                // not abort: the other source can carry the rest of the run.
```
Zeile 4144 (vor dem Entfernen):

```text
                // QA-11 (operator order 16.11.2026: "Yes also rate limit after a file was
                // downloaded"): the rhythm no longer hangs before the fetch, but after the save. The
                // pause before stood here since RS-03; it also cost the fetch that then failed,
                // and it lay before the request instead of after it. Moved to the two places where
                // a file is really saved (HI and main track).
                // The 0.5 s API pause is applied by the PacingHandler after every external answer.
```
Zeile 4239 (vor dem Entfernen):

```text
                    // ST-35 (operator announcement 22.11.2026: "Only subdl drops out"): the 429 does
                    // NOT end the run, but takes this source out for the rest of the run. The
                    // entry stays due (not booked as searched), the next entries continue
                    // with the remaining sources.
```
Zeile 4257 (vor dem Entfernen):

```text
                    // DL-16 (operator order 10.11.2026): an empty answer is not a verdict — it is
                    // asked ONCE more, ten seconds later. Measured that night on "A Bona Fide
                    // Killer" S01E10/E11: the single candidate answered 200 with nothing at 04:0x
                    // and delivered 83,119 B a few hours later. Only the SECOND empty answer is a
                    // finding; that is what the report below is for, and it is the one place where
                    // the two-failure rule the pipeline dropped in 12.1.12.347 still holds.
```
Zeile 4299 (vor dem Entfernen):

```text
                    // SR-41 (operator announcement 30.11.2026): a candidate that the source was not
                    // ALLOWED to answer (allowance used up, source paused) is no reject.
                    // Counted separately, with its own line, and without the report paths of the rejects.
                    // SR-41 (operator question 01.12.2026: "41 downloads rejected after being fetched?"):
                    // the rule applies to EVERY path without a fetch, not only to the allowance lock.
                    // Measured in the run 03:52 on prod: 24 "rejected after fetch", of which 23 with the reason
                    // "no bytes (no request made)" — route `source-off` (the source was already
                    // out of the run). A reject presupposes a fetch; without a fetch it is a skip.
```
Zeile 4309 (vor dem Entfernen):

```text
                        // SR-41 (operator correction 30.11.2026: "No separate counter"): the skip counts
                        // into the existing skip pot, not into its own.
```
Zeile 4371 (vor dem Entfernen):

```text
                // DL-17 (operator order 02.11.2026): the four content gates are a verdict on a
                // FILE, not on a candidate. A pack can carry several files for the same episode — a
                // plain one and an SDH one, two release variants — and a verdict on the first says
                // nothing about its sibling. So they live in one place here, which lets the same
                // gates run again on the next file of the SAME archive. That retry costs nothing:
                // the archive is already on disk (ST-04), only another entry is taken out of it.
```
Zeile 4382 (vor dem Entfernen):

```text
                    // SR-25 (operator order 02.12.2026: "Then build it as planned"): correction
                    // and banner cleanup sit in ONE place — at the entrance of the gates — and return
                    // the cleaned bytes to the caller by `ref`. Before, the
                    // gate cleaned silently (result discarded) and the storage path a second time; now
                    // the gate judges exactly the bytes that are written afterwards.
```
Zeile 4435 (vor dem Entfernen):

```text
                // SR-28: what the gate measured on THIS file survives the container exit.
                // Operator objection 03.12.2026, verbatim: "if the sister file is good, the
                // affected file is not, is it. that heals it for us, but not for the source."
                // DL-15 says the same; the sibling path further below overrode it.
```
Zeile 4442 (vor dem Entfernen):

```text
                // DL-17: before the candidate is given up, ask the archive that is already here for
                // its next file for this episode. SDH is matched with SDH only (operator order
                // 02.11.2026) — a plain request never takes an SDH file and vice versa.
```
Zeile 4543 (vor dem Entfernen):

```text
                        // DL-15 (operator order 10.11.2026): the finding is filed HERE, not at the end
                        // of the language walk. That flush only runs when NOTHING was saved for the
                        // language, so a verdict on candidate 1 died the moment candidate 2 was saved
                        // — a measured verdict does not improve by the episode being served by another
                        // upload. Same shape as the SDH filing (DL-16), and the ReportedUtc mark keeps
                        // the run-end pass from filing it twice.
```
Zeile 4647 (vor dem Entfernen):

```text
                    // DL-22 (operator order 08.10.2026): the auto-sync is a worker with a contract —
                    // it is handed the subtitle and hands back a status and its output. The run keeps
                    // the FILES (01/99) and the counters; the worker owns the outcome.
```
Zeile 4688 (vor dem Entfernen):

```text
                        // DL-21 (operator order 08.10.2026): "no proven gain" is the deploy rule
                        // DECLINING to move the file — nothing had to move, so the file as downloaded
                        // IS the good version of this language. The operator's order: no proven gain
                        // writes 01 AND 99, both the original. So it goes into the upper range (01,
                        // 02 …), advances the corrected counter, gets a byte-identical copy at 99, and
                        // ENDS the walk. Hunting on would spend the daily quota looking for a candidate
                        // that cannot beat a file the fit found nothing wrong with.
```
Zeile 4732 (vor dem Entfernen):

```text
                // SR-36 (operator 23.12.2026: "At best you could check whether the SRT is already there
                // with exactly that checksum and then prevent writing it twice"):
                // a fetch whose content already lies beside the media file in the CORRECTED block is
                // not written a second time. Measured 23.12.2026: the same German subtitle came out of
                // the archive twice and the run wrote `.deu.02.srt` next to a byte-identical
                // `.deu.01.srt` (both md5 <hex>); the second file bought
                // nothing and Jellyfin listed both as the same language. The comparison is the CONTENT
                // hash and nothing else — a second file that really differs is still written, and the
                // reserved originals (51+) never count as the copy the operator already has.
```
Zeile 4762 (vor dem Entfernen):

```text
                    // DL-20 (operator order 08.10.2026): the SLOT now encodes WHICH KIND of file
                    // this is, and the two kinds number from opposite ends:
```
Zeile 4769 (vor dem Entfernen):

```text
                    // "Regardless of whether a corrected version exists" is the operator's own
                    // wording: an unprocessed file takes a reserved slot even when nothing was
                    // corrected beside it. So the reserved block is no longer only the home of the
                    // ORIGINAL OF a correction — it is the home of everything that was not aligned.
```
Zeile 4774 (vor dem Entfernen):

```text
                    // The two counters are separate ON PURPOSE. With one shared counter an
                    // unprocessed file would consume slot 01 and push the next CORRECTED file to 02,
                    // while the rule the operator stated is that alignment starts at 01.
```
Zeile 4778 (vor dem Entfernen):

```text
                    // Slot 1 = "<base>.<lang>.01.srt", further slots "<base>.<lang>.02.srt", …
                    // (DL-20, two digits) — Jellyfin lists every external file as its own
                    // selectable track, in the order the NAMES sort.
                    // DL-27: the name comes from the shared builder, so a name composed here is
                    // one SidecarNaming.Parse recognizes by construction. A hearing-impaired file
                    // gets the ".sdh" marker the reader demands — without it the file never counted
                    // as HI again and the ST-07 reader reported the variant as absent forever.
                    // DL-21 (operator order 08.10.2026): a "no proven gain" refusal is NOT
                    // "unprocessed" in that sense — the file needs no correction, so it is the good
                    // version of the language and takes the upper range (01, 02 …) like a corrected
                    // file. Its original is written at 99 as well (both are the same bytes).
                    // Only a refusal that says the file is WRONG (too few cues, a shift beyond the
                    // limit) keeps the reserved range, where it is a fallback the next run may beat.
```
Zeile 4795 (vor dem Entfernen):

```text
                        // DL-27 (operator order 08.10.2026: "number the duplicate file sensibly"): the
                        // slot is planned against the files ACTUALLY in the directory, not counted from
                        // zero per run. The counter alone was correct while only MISSING languages were
                        // fetched — nothing could collide. With "Only missing languages" off the same
                        // language IS fetched over a file that is already there, and a per-run counter
                        // would hand out `.01` again: `AtomicWriteAsync` moves with `overwrite: true`,
                        // so the fetch the operator asked for would silently DESTROY the subtitle it
                        // was meant to sit beside. `PlanTarget` is the shared planner (DL-20) and
                        // returns the first free corrected slot; it never returns one above
                        // `CorrectedSlotMax`, so the reserved originals (51–99) stay untouched.
```
Zeile 4866 (vor dem Entfernen):

```text
                    // Until 07.10.2026 it was kept as a one-entry archive (`<name>.unsynced.zip`),
                    // which the operator could only reach by unpacking it himself. He ordered that
                    // replaced (07.10.2026): the original now lands as a LOOSE sidecar named
                    // `<base>.<lang>.51.srt` — numbered from 51 upward — which Jellyfin lists as
                    // its own selectable track, titled with the number. He also ordered the archive
                    // gone; archives already on disk are left exactly as they are.
```
Zeile 4887 (vor dem Entfernen):

```text
                    // The row is the LOCK, and it is the SAME row the corrected file gets:
                    // MarkDownloaded. A downloaded row already counts as known content, so both
                    // readers stop at it without any new vocabulary — the seeder drops the file from
                    // the queue (IsContentKnown) and the uploader returns duplicate-content. Nothing
                    // had to be invented for this; every downloaded subtitle is treated this way
                    // today, and the original is a downloaded subtitle. Guarded by the dry-run flag
                    // like every other write (UP-31).
                    // DL-21 (operator order 08.10.2026): for a "no proven gain" file there is nothing
                    // to correct, so BOTH files are the original — the 01 file and the 99 file carry the
                    // same subtitle, and the 99 write REUSES the array that went to 01 rather than
                    // re-encoding the text. Only that makes them identical, and identity is what the
                    // operator asked for ("both original"). (For a real correction the 99 copy is the
                    // ORIGINAL text and therefore differs from the corrected 01 file — unchanged.)
```
Zeile 4929 (vor dem Entfernen):

```text
                                // SR-36 (operator 23.12.2026: "The 5x file also does not need to be saved
                                // when the 0x file already exists like that"): the reserved
                                // copy is only worth its place when it holds DIFFERENT content. For a
                                // "no proven gain" file both files are the same bytes anyway (DL-21),
                                // and a fit that moved nothing produces the same text on both sides.
                                // Measured on the library 23.12.2026: 394 of 762 byte-identical
                                // groups were exactly this pair (.01 == .51), all pure weight. The
                                // corrected file keeps its registry row and its upload lock; the
                                // reserved row existed only to describe a file that no longer exists.
```
Zeile 5027 (vor dem Entfernen):

```text
                    // TM-14 (operator order 15.11.2026: "a found one that meets the significance
                    // (with auto sync, otherwise just downloaded) counts as successfully downloaded"):
                    // with auto-sync only a version that passed the significance is successful.
                    // A kept original version is downloaded — the file is there, after all —, but
                    // not successful; the pair thus stays open (DL-21). With auto-sync off there is
                    // no fit and therefore no difference: every fetch counts.
                    // CF-17: a zip is a season pack. If the bytes come from an archive, the
                    // first episode served counts ONE season pack, and the further episodes from the same
                    // archive count nothing at all — neither as a pack nor as a subtitle.
                    // SR-35 (measured 30.11.2026): the significance decides HOW a finding counts — not
                    // WHETHER it counts. Before, a container whose only served episode was saved
                    // but did not pass the audio fit fell into NO counter at all (the pack counter
                    // requires success, and the branch below was unreachable for containers): the
                    // file lay on disk, and the balance said "0 saved". Now every
                    // saved finding counts exactly once — without significance in its own pot, with
                    // significance as a season pack (once per archive, CF-17) or as a subtitle.
```
Zeile 5082 (vor dem Entfernen):

```text
                        // GATED ON THE AUTO-SYNC BEING ON (operator order 08.10.2026): with the
                        // Auto-Sync OFF there is no fit and therefore no verdict at all — nothing was
                        // measured, so nothing can be "a reason no other candidate can change".
                        // Without this gate the abandon fired on the FIRST candidate of every
                        // language (huntForCorrection starts false and only a fit ever sets it), so a
                        // run with the Auto-Sync off pulled exactly ONE candidate per language and
                        // stopped. The operator's rule for that mode: the walk pulls n candidates
                        // (the configured correction attempts) through the active quality gates and
                        // keeps them as 99, 98, 97 … — n comes from the text field, and the walk's
                        // own limit below is what ends it.
```
Zeile 5102 (vor dem Entfernen):

```text
                        // QA-10 (operator question 16.11.2026: "And download now also shows the
                        // source in the log?"): no, it did not — the line named release, SubDL name,
                        // author and ids, but not the source the file came from. Now it stands
                        // directly behind SAVED, as with the upload.
```
Zeile 5131 (vor dem Entfernen):

```text
                    // DL-21 (operator order 08.10.2026): the walk ends after the FIRST corrected file.
                    // The "best X per language" setting is gone, so there is no count left to compare
                    // against — what remains is the rule the setting's default always expressed: one
                    // corrected file per language. An unprocessed file is a FALLBACK and does NOT end
                    // the walk; only a proven correction does.
```
Zeile 5199 (vor dem Entfernen):

```text
            // DL-21 (operator order 08.10.2026): the failed-run counter and its give-up are GONE
            // here. It counted every saveless run of a (item, language) pair and closed the pair after
            // DownloadQaRetryLimit of them — the same give-up the operator removed, one layer up, and
            // it closed a pair on GATE rejections, which are now explicitly not a budget. The counter
            // itself survives for the FIT (DL-21 uses its value as the refusal budget), so it is no
            // longer incremented on gate rejections: RecordSkippedCandidates below is what remembers
            // this run's discards, and it is keyed by release id, which is the grain that matters.
```
Zeile 5426 (vor dem Entfernen):

```text
        // TM-01 (operator order 15.11.2026: "If subdl is not configured -> skip subdl
        // download"): without an API key there is no search of the main search. It drops out of the chain
        // instead of ending the run with a 403 on its first call (that was the old reflex: the
        // key was missing, so the whole run died). The other source keeps running; the line
        // names the reason exactly once per file.
        // CF-23: "does what this source needs exist" is a capability of the main search, not a
        // configuration field with its name.
```
Zeile 5441 (vor dem Entfernen):

```text
        // ---- Main: v1 id search (episode-exact, server-side verified) ----
        // (15.09.2026): v2 id-search ignores season/episode server-side
        // (live: BCS S02E01 query returned 30 candidates incl. S06 packs and
        // The Simpsons); v1 filters episode-exact. Early-stop is fed by
        // DownloadBudget.SearchEarlyStopThreshold (DL-01), derived from the ONE correction-attempts
        // setting (operator order 08.10.2026): the search must never fetch fewer candidates than the
        // Auto-Sync may pull, nor more than it will discard.
        // DL-02 (operator order 08.10.2026): the title rung is gone with the switch, so this is an
        // id search or nothing. An item that lost its ids after the ladder (the TMDB fetch above
        // needs one to begin with; directed fires skip the ladder) must not be searched by name —
        // the wording names the fact instead of a fallback that no longer exists.
```
Zeile 6509 (vor dem Entfernen):

```text
        // RS-10 (operator finding 06.12.2026: "The recovery fire apparently does not take
        // that into account", after measurement: subsource reported at 17:27:08 "Daily request limit reached" in the SEARCH,
        // but the search direction stood at "hour, 731/1800, Available" — the guard exited here BEFORE
        // the vote was taken, and the daily deadline (0/7200, reset 07.12. 08:09 UTC) was read only by the display
        // component, which does not vote. In the daily pot there was therefore only OpenSubtitles, the fire stood at
        // 01:55 local — seven hours before what subsource really needs. SR-24 wants the maximum
        // vote from four daily limits; the fifth source was missing from it as soon as only the search tripped.
        // Therefore: if the direction asked is NOT exhausted, the source names the DAILY window — read it
        // once and let it vote along. No new pot, no second rule.
```
Zeile 6542 (vor dem Entfernen):

```text
        // SR-24 (operator order 04.12.2026: "Introduce a separate recovery fire for the hourly limit of
        // subsource. Time at the next whole hour but one plus 5 min plus 35 min"): the WINDOW of the
        // statement decides the pot. "hour" gets its own fire (next whole hour but one
        // plus 5..35 min, flat), everything else goes into the daily vote — there the maximum
        // of the reported deadlines is voted without jitter, and only then is ONE dice throw of 30..240 minutes applied.
```
Zeile 6603 (vor dem Entfernen):

```text
        // ST-26: "did not get through" stays "did not get through". An error that affects the whole source
        // (brake, access, network) ends as before in the answer "no search answer"; a
        // result without hits is an empty list.
        // SR-28 (operator correction 30.11.2026: "That is no technical failure, is it."): a source that did
        // NOT answer (brake, rejected key, network) is no longer a searchable source for this run
        // — and its non-answer is no hit of zero.
```
Zeile 6617 (vor dem Entfernen):

```text
            // SR-24 (operator order 04.12.2026: "Even when api requests from subdl are used up,
            // please trigger a recovery fire. With the time subdl reports plus 30 min plus 300
            // min. Analogously when the subdl daily limit is used up"): a 429 in the SEARCH so far stayed without a
            // fire — the source dropped out silently from the run, and the next anchor picked it up at some point. Now
            // the search direction is asked ONCE per run and source; if it reports "used up" with
            // a deadline, that becomes a fire — exactly as with the daily limit: the source's deadline plus
            // 30..300 minutes (SR-24), at subsource.net per window (SR-24).
```
Zeile 6631 (vor dem Entfernen):

```text
            // RS-06 (operator order 06.12.2026: "Ok. 3 strikes"): only a rejected key or a
            // CONFIRMED used-up allowance takes the source out of the run immediately. A 429 whose statement
            // says "still free" (measured at subsource: "hour 731 of 1800 left") is a failed attempt like
            // any other and costs one of three strikes.
```
Zeile 6639 (vor dem Entfernen):

```text
        // SR-23 (operator order 01.12.2026: "How does mst react in general to not found, error, not
        // available. Adjust the status accordingly"): a SERVER ERROR is not a silent source. A
        // 5xx is an answer — the site is up, it merely could not deliver this one time. So far it took
        // the same rule as the silence and dropped out for the whole run; measured on 01.12.2026, a
        // single HTTP 500 from moviesubtitles.org threw the source away for the remaining 1,493 titles of the run.
        // Now an error costs one of three strikes; only the third takes the source out of the run.
```
Zeile 7010 (vor dem Entfernen):

```text
        // DL-10 (operator order 12.11.2026: "Always the archive as a whole. Into the cache, then
        // unpack. Harmonise the paths on v2"): ONE way to the bytes. The archive is fetched
        // whole, it lands in the disk cache, and the wanted episode is unpacked from that body.
        // The address is a parameter — the nId when the entry carries one, else the entry's own
        // url — so there is no member url and no single-file shortcut left. A whole archive costs
        // one download unit and serves every further episode of the same pack from the cache
        // (measured 12.11.2026: 79 member fetches from 38 packs, 41 of them for two archives);
        // a season zip of .srt files is one or two megabytes, so the bytes never justified
        // splitting the way in the first place.
        // DL-11 stays: the archive is resolved to OUR episode, never "the first .srt".
```
Zeile 7552 (vor dem Entfernen):

```text
        // Operator order 09.11.2026: no second sighting. Every observed defect is filed in the run
        // that observed it — a measured gate verdict as much as an answer that carried nothing.
        // ReportedUtc is what keeps a filing from happening twice; the wait was never a safety net,
        // it only delayed a diagnosis that was already made.
```
Zeile 7659 (vor dem Entfernen):

```text
        // DL-28 (operator decision 15.12.2026: "Now as a fixed feature, no longer
        // toggleable"): the hand-over is no longer a setting. A run that wrote something
        // reports it to the library — always. Without it, Jellyfin would see its own files only
        // at the next scan, and exactly that window contributed to the double downloads
        // on 14.12.
```
Zeile 7865 (vor dem Entfernen):

```text
        // LG-06 (operator, 14.12.2026: "That is how it was meant from the start"): a fetched container
        // counts, even if no episode came out of it. Measured 14.12.2026: 46 season ZIPs loaded, all
        // rejected with "none matches episode 0" — paid, saved, and not a single number in the
        // statistics. The store hit stays excluded (LG-06): it cost nothing.
```
Zeile 7876 (vor dem Entfernen):

```text
        // : the fetch delivers the chosen episode, not the container. The source names the number
        // of subtitles in the container along with it; if it is missing, the body itself counts.
        // Order: the number that the source named about the container during the fetch; otherwise the
        // member count from its search (`ContainerFileCount`, that is how tvst reports its season ZIP); otherwise
        // the listed members; otherwise the body itself. Without the second step, a
        // season ZIP would count as one file, because the fetch returns the chosen episode and not the archive.
        // LG-06 (operator, 14.12.2026: "Always look inside, always count please"): a delivered
        // CONTAINER is always opened and counted — regardless of what the source
        // claims about it. A body that is NO archive, on the other hand, says nothing about the container: the
        // engine has then unpacked the wanted episode and delivers a file (measured 14.12.2026:
        // subf2m had a season ZIP with 23 entries, the body was one episode). For this
        // case the source's number applies () — otherwise every season pack would count as one file with
        // one subtitle, and the line would read "380/380".
```
Zeile 8106 (vor dem Entfernen):

```text
        // SR-28 (operator order 03.12.2026: "Yes but into a separate database"): the job goes to disk
        // BEFORE sending. Thus it no longer depends on the run — a stop, a crash or
        // an exhausted allowance does not take it down, and a reset of the main database does not delete it
        // (own file, own retention of 65 days).
```

## Jellyfin.Plugin.SubdlSync/Pipeline/FfmpegTools.cs

Zeile 295 (vor dem Entfernen):

```text
            // UP-03 (operator approval 18.11.2026, "yes"): a cancellation now REALLY ends ffmpeg.
            // Previously only the wait broke off (`WaitForExitAsync(ct)`), the process kept running and
            // wrote into a directory that the finally block had just deleted — invisible in the
            // regular run, with the lookahead run (ExtractionLookahead) it would be an
            // orphan process that overtakes the next extraction.
```

## Jellyfin.Plugin.SubdlSync/Pipeline/LanguageTagGate.cs

Zeile 286 (vor dem Entfernen):

```text
                // Normal, not PerItem: "this file was NOT opened again" is the whole point of the
                // record, and the sibling UP-18 line is at Normal for the same reason. At PerItem
                // the operator could never tell a skipped file from an untouched one.
```

## Jellyfin.Plugin.SubdlSync/Pipeline/MediaNameParser.cs

Zeile 132 (vor dem Entfernen):

```text
        // TM-25 (11.10.2026, operator decision): names that dress their letters in presentation forms
        // ("[𝐜𝐅𝐩𝐑] 𝐃𝐀𝐅𝐓 𝐒𝐓𝐀𝐓𝐄 (𝟐𝟎𝟐𝟒)") hide EVERYTHING from the parser — the bold digits are not a year
        // to any of the patterns below, so such a name yielded the whole string as title and no year
        // (measured: 0 of 12 resolved). Folding is applied only when such a character is present, so
        // ordinary names pass through byte-identical and nothing else can shift.
        // ST-41 (24.11.2026): the same fold the archive side reads with (Text.TextFold) replaces the
        // old Unicode normalization — that one needs ICU, so on a host without it this branch did
        // nothing at all and the parser saw the dressed name anyway.
```

## Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPack.cs

Zeile 544 (vor dem Entfernen):

```text
        // LG-10 (Operator-Befund 20.11.2026: Pierre S1 meldete release group "?"): here comes a PATH,
        // extension included. "…5.1 GRP.mkv" ends on ".mkv", so the last dot token is the extension and
        // the group token in front of it ("GRP") is never examined. The extension is dropped first; for
        // dot-separated names ("…x264.YIFY.mkv") nothing changes — it was no candidate there anyway.
```

## Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs

Zeile 504 (vor dem Entfernen):

```text
        // UP-21 (operator order 02.11.2026): the decision belongs BEFORE the extraction. Is this
        // season already up as a pack, the run does not extract anything for it — it used to pull
        // every episode out of every file first and only then notice that there was nothing to do.
        // SR-05: the question now applies PER SOURCE. Only when EVERY source of the slot has the container
        // is nothing unpacked; if only one has it, the slot collects for the other.
        // SR-06: the list of sources WITHOUT a container is built once — the HasPack gate and the
        // refusal gate below work on the same list.
```
Zeile 512 (vor dem Entfernen):

```text
        // SR-28 (operator decision 03.12.2026): the gate now asks for the VERSION. The
        // note leads — if a verdict exists for one source that was written for another version of the
        // season (episodes swapped, new episode there), it does not apply to this run,
        // and the note of THIS source is reset. Nothing is deleted: the verdict falls,
        // the member row stays.
```
Zeile 674 (vor dem Entfernen):

```text
            // SR-06 (operator finding 20.11.2026: "Is already unstructured"): additionally a row of its
            // own "unchanged since the last judgement — nothing extracted" stood here. It said
            // the same as the one row per pair, only in a second wording — in the run of
            // 20.11. 379 of 382 retired pairs had BOTH rows. The reason now travels
            // exclusively via LastSkipReason into the one row per pair (SR-06); nothing is
            // written twice.
```
Zeile 684 (vor dem Entfernen):

```text
        // UP-21 (operator order 02.11.2026): completeness is a property of the LANGUAGE, and the
        // state already answers it. A season can be complete for EN and incomplete for DE because
        // two episodes carry no German track; asking "is every aired episode known with this
        // language" costs one look into the store and saves the whole extraction when the answer is
        // no. The remaining episodes still go up — as singles, not as a pack.
        // UP-21: what counts is what is REALLY up — the skip messages used to say "nothing is re-sent —
        // it is already up" even for a season whose singles had never been uploaded.
```
Zeile 706 (vor dem Entfernen):

```text
                // UP-21 (operator order 03.11.2026, "why does the tracker go up individually?"): the store only
                // knows what was already uploaded or observed. A season whose texts are going up for the
                // FIRST time looked like a season without that language — the pack was refused and every
                // episode went up as a single, straight from its file.
                // UP-49: the files are no longer asked one by one. The census says once which languages
                // each episode carries; it costs a header read, not an extraction, and it cannot answer
                // "nothing" just because Jellyfin has not looked into a fresh file yet.
```
Zeile 742 (vor dem Entfernen):

```text
        // UP-21 (operator 04.11.2026, "improvement proposals 1 to 4"): quality and frame rate are
        // readable from the path and the stream list — the uniformity check runs BEFORE the first
        // extraction instead of after all of them. Measured 04.11.2026: a season with 7x 23,976 and
        // 3x 23,809 fps had every one of its ten files extracted and was refused afterwards.
```
Zeile 765 (vor dem Entfernen):

```text
            // UP-21 (operator 26.12.2026: "Same release group is enough"): a season may consist of
            // episodes with different quality and different frame rate as long as ONE release group
            // carries them. The group is in the file name and is the statement that counts for the
            // subtitle; quality and frame rate say nothing about the cut.
```
Zeile 836 (vor dem Entfernen):

```text
        // UP-19/TM-12 (operator order 02.11.2026): comes ANY member of this pack from one of our own
        // sources — a subtitle we downloaded, or a member we unpacked out of a downloaded pack — the
        // whole season is not packed. Not just that member: the operator's rule is "one srt of SubDL
        // origin kills the pack", because a container built around such text is a re-upload by
        // construction. SR-06: that is a verdict about the CONTENT and applies to both sources — it stands
        // here for that reason and no longer in the sending (before, it fell once per source).
```
Zeile 1031 (vor dem Entfernen):

```text
            // SR-06 (operator specification 20.11.2026: "... singles immediately, pack later"): the source has
            // refused this container once before. As long as the members are the same — the
            // fingerprint is exactly that —, it is not offered again: the refusal is the verdict
            // of the source about THIS content, and a second attempt would get the same answer.
            // It is checked BEFORE the fingerprint memo (DL-12), because its row "nothing is re-sent"
            // would name the wrong reason here: it was very much sent, only refused.
```
Zeile 1103 (vor dem Entfernen):

```text
        // LG-06 (operator, 14.12.2026: "take the zip file and count the contents"): the number of
        // subtitles comes from the container that REALLY goes out — not from `ordered.Count`.
        // The plan knows how many episodes it wanted to collect; what is counted is what the archive
        // carries. A fully built zip (tvst) is opened for that; if the source builds its
        // container itself from the member files (SubDL), the members with content are
        // its entries. Both cases stand in ONE function (`UploadCount`), so that run and
        // test bench do not drift apart.
```
Zeile 1135 (vor dem Entfernen):

```text
            // UP-40 (operator order 17.11.2026: "Subdl allows single uploads that are at the same time
            // part of a season pack"): the single uploads are NOT deleted. Until
            // here UP-19 applied — "the pack is the only carrier", the singles were removed before the pack via
            // /user/deletePublishedSubtitle. SubDL allows both; the pack now steps BESIDE the
            // singles. The ids of the singles are SubDL identifiers; the tvst container has none, there the
            // question "deletable?" does not arise at all and the rows of the SubDL pack do not belong to it.
```
Zeile 1145 (vor dem Entfernen):

```text
            // UP-23 (operator order 02.11.2026): "it must say whether we uploaded it and whether we
            // can delete it". The state answers both: the row says whether we uploaded the single,
            // and its SubDL id says whether we can delete it. A member without that id is named here, so
            // a pack never leaves a duplicate behind silently.
```
Zeile 1157 (vor dem Entfernen):

```text
                    // SR-06 (operator question 20.11.2026: "I wonder whether we did not already have all that"):
                    // the old wording claimed "uploaded by us, but not deletable". Under UP-20 the
                    // pack goes out FIRST, the single uploads follow — for the pack build there is thus no
                    // single row yet and therefore no identifier. On 19.11.2026 that applied to 274 of 274 packs,
                    // never to one with an identifier. The row now names the reason instead of a fault.
```
Zeile 1258 (vor dem Entfernen):

```text
            // SR-23 (operator order 20.11.2026: "hourly quota is no verdict"): the
            // hourly limit of a source is a wall, not a refusal. NO verdict and
            // no refusal is written, the pair stays open, and the next run takes it
            // on. Before, this case ran into the error branch: "SEASON PACK FAILED" and a
            // failed container, although nobody had refused anything.
```
Zeile 1280 (vor dem Entfernen):

```text
            // SR-06 (operator specification 20.11.2026: "It is not a bad policy after all. Singles immediately, pack
            // later."): the source refused the container because exactly this content already stands there.
            // That is a verdict about THIS content and not a disturbance — it is stored with the fingerprint
            // so that the next run does not offer it again. The singles of this season
            // are untouched by it: in the full run they go up in the single phase anyway.
```
Zeile 1397 (vor dem Entfernen):

```text
                // UP-44 (operator order 11.12.2026: "As soon as it has been uploaded, set the mark
                // uploaded and later, should we get an identifier, replace it with that"):
                // The mark says "uploaded" — but it does NOT carry the pack name as an identifier.
                // Until 12.4.2.90 the pack name fell in here; thereby every mark had a handle that
                // was none, and the gate could not tell it from a real identifier.
```

## Jellyfin.Plugin.SubdlSync/Pipeline/StatusCounterDelta.cs

Zeile 155 (vor dem Entfernen):

```text
            // LG-06 (operator instruction 10.12.2026: "A download is something that was downloaded
            // and is further processed … counted here as pack and as single sub", selection: "Everything"):
            // a download is the fetch. So stored single subs, the ones stored without significance
            // and the ones rejected after processing count together — packs separately, because an
            // archive is one download and not twenty.
            // LG-06: the same number the running run shows — one source for both displays.
```

## Jellyfin.Plugin.SubdlSync/Pipeline/TitleLadder.cs

Zeile 136 (vor dem Entfernen):

```text
            // ST-46/TM-18 addendum (operator 29.11.2026: "we can no longer close on pause"):
            // the lock is a pause. The line therefore names the date on which the title comes back
            // of its own accord, instead of claiming "for good" (that was the state before ST-46).
```

## Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs

Zeile 491 (vor dem Entfernen):

```text
    // UP-20 (operator order 02.11.2026): there is no per-trigger difference left. Every run — arrival,
    // refetch, manual, scheduled — asks the SAME question: are the episodes this run queued the whole
    // season? If yes, a pack is built out of those items and nothing else; if no, the run stays a single
    // uploader. The old fill-only route (a container assembled from what an earlier run had left in the
    // store) is gone: it produced packs out of material no run had touched.
```
Zeile 573 (vor dem Entfernen):

```text
        // QA-10 (operator order 17.11.2026: „And logging for uploads?"): the upload direction of
        // the tvst family is traced too — the same two Debug lines per request as SubDL, so an upload
        // run proves which address it posted to and what came back.
```
Zeile 636 (vor dem Entfernen):

```text
        // LG-07 (operator order 18.11.2026: „Also please introduce diagnostic points (log level detail) for the
        // whole upload lookahead (pack etc.) and the download."): the run itself is measured,
        // not only the single track. The lines stand on `Detail` (i.e. in the Debug log mode) and name
        // the duration per section: item list, pack phase, item loop, run total.
```
Zeile 646 (vor dem Entfernen):

```text
        // UP-27 (operator order 02.11.2026, "cancel existing jobs already at upload start"):
        // an order left over from an earlier run is dropped the moment THIS run starts. It would fire
        // against state this run is about to change, and the run's own end sets the new moment — so the
        // order is cancelled here and armed again in the finally below.
```
Zeile 718 (vor dem Entfernen):

```text
        // LG-01 (fixed 09.09.2026): run START is Normal-level (user decision) —
        // critical errors, rate limits, run started/finished.
        // (10.09.2026): moved AFTER CollectItems — FilesSeen was always 0 here,
        // logging "0 items queued" although the scan runs 15 lines later and found 304.
        // UP-25 (operator order 02.11.2026): one spelling for the mode. Inline it is the lowercase
        // word "dry" (as in the workers line), on an event line it is the prefix "DRY-RUN".
```
Zeile 777 (vor dem Entfernen):

```text
        // UP-33 (operator finding 06.12.2026: „The upload shows strange percentages"): the lookahead of the
        // season packs reported nothing at all, which is why the line stood at „0 of 244 (0.0 %)" for 10 minutes.
        // It now reports its pairs (phase „packs"), and the single-item loop afterwards restores
        // the queue denominator. Its size is noted here ONCE, before the lookahead
        // changes the denominator.
```
Zeile 788 (vor dem Entfernen):

```text
        // UP-04 (operator 16.12.2026: „I only need to extract what I hand to the engine
        // "): if there is a queue, ONLY it is resolved — one object per entry,
        // no library walk. Measured on 16.12.2026: an upload run with 19 entries read 1,701
        // objects (3,683 ms) and thereby touched the whole library, although 1,687 of them were
        // skipped immediately.
```
Zeile 879 (vor dem Entfernen):

```text
        // UP-20 (operator order 02.11.2026): "refetch and manual: single upload first, then
        // season pack". Nothing is held back for a pack any more. Every position goes up the SINGLE
        // way first, and the pack is assembled at the END of the run out of what is in the store by
        // then — this run's own uploads included — deleting the singles it absorbs (UP-19). An
        // arrival run builds NO pack at all — not from the library and not from its own arrivals
        // (ST-36, below; the UP-20 branch that packed a run's own episodes is gone).
```
Zeile 888 (vor dem Entfernen):

```text
        // ST-36 (operator order 22.11.2026: "Season packs only on refetch and manual runs (so
        // not on arrival runs) — and the same for all sources"): the UP-20 branch that let an
        // arrival run pack its own episodes is gone. An arrival run now takes no pack scope at all; it
        // says so in one line and uploads single. Only a full, refetch or manual run asks the
        // completeness question over the library.
        // ST-29 (announcement 23.11.2026: "Upload tab / upload season packs can then be dropped. Packing one
        // means upload and download for packs of the respective endpoint, ok"): the global
        // pack switch of the GUI no longer exists. Packing happens when at least one source has
        // its "Packs" switch open — and only those that have it open are addressed (PackSlot).
```
Zeile 901 (vor dem Entfernen):

```text
                // ST-36 (operator order 22.11.2026: „Season packs only on refetch and manual runs
                // (so not on arrival runs) — and the same for all sources"): an arrival run
                // gets NO pack scope any more. Until 12.3.3.0 UP-20 applied here — the arrival run
                // packed its own episodes when they happened to be a whole season. That was the
                // source of the inequality: the same run built two SubDL packs on 21.11.2026 at 09:58
                // (Sample Show S02, regular 524,500 B and HI 574,748 B), while tvsubtitles.net in the same
                // run was excluded with „stays with a full run". Whoever arrives uploads single;
                // whoever packs is the refetch or the manual run.
```
Zeile 910 (vor dem Entfernen):

```text
                // CF-24 (operator 26.11.2026: „Yes. Should have been that way long ago"): the question stands BEFORE the
                // check, not after it. Until 12.3.8.65 `CompleteSeasonsAsync` ran first and the
                // arrival branch threw the result away — measured in the arrival run 26.11.2026:
                // "RUN upload — pack phase done after 166343 ms", containing 128 seasons with at least
                // two episodes, 1,093 verdict lines over 124 seasons, 1,084 language pairs and 85
                // candidates, all for nothing. An arrival run does not ask the completeness question.
```
Zeile 924 (vor dem Entfernen):

```text
                // UP-20 (operator approval 20.11.2026: „Yes. But only for the full run, refetch or
                // manual") — a full run packs from the LIBRARY and the store, not from its
                // queue. Before, the same narrowing applied here as on the arrival run: the run at
                // 05:05 had 71 complete seasons in front of it and 0 packs in the result.
```
Zeile 1021 (vor dem Entfernen):

```text
        // UP-20 (operator order 03.11.2026): "Pack building first, then single uploads. On pack building
        // identified single uploads, remember the single upload for later."
```
Zeile 1035 (vor dem Entfernen):

```text
            // LG-10 (operator 19.11.2026, after „Was a season pack built now?" — no, and in the log
            // only the candidate line stood for the season): here it is counted per season whether the
            // planning had a pair for it at all. Seasons without a pair get their one line further down.
```
Zeile 1040 (vor dem Entfernen):

```text
            // SR-05 (operator order 20.11.2026: „one slot per pair"): ONE slot per pair, holding BOTH
            // sources. Until 12.2.0.8 two separate phases ran — first the SubDL packs, then the
            // tvst packs —, and the members were collected twice and judged twice.
            // Now the coordinator collects ONCE (FillAsync), and the pipeline sends from that to
            // EVERY source of the slot SIMULTANEOUSLY (SendAsync per source, Task.WhenAll).
```
Zeile 1046 (vor dem Entfernen):

```text
            // Which sources stand in the slot is decided by the run and the switches, not by the pair:
            //   • an arrival run does not pack at all — it uploads single and leaves the season to the
            //     next full, refetch or manual run (ST-36, formerly UP-20),
            //   • the second source depends on ITS upload switch (TM-14),
            //   • the source's "Packs" switch applies to BOTH directions (ST-29, formerly the global
            //     switch UploadSeasonPacks from SR-05 — it no longer exists since 23.11.2026).
            // ST-36 (operator order 22.11.2026: „Season packs only on refetch and manual runs —
            // and the same for all sources"): the slot no longer asks which KIND the run is. An
            // arrival run never arrives here with a scope anyway (above, ST-36), and for the sources only
            // the source switch applies. Thus the slot reports the same sources symmetrically for every
            // run in which packing happens at all — before, tvsubtitles.net was left out on every arrival run
            // although the run on 21.11.2026 at 09:58 built two SubDL packs.
```
Zeile 1069 (vor dem Entfernen):

```text
            //  (operator order 20.11.2026: „Definitely log tvst pack building and transmission
            // "): the phase names itself at the Normal level — with the number of pairs, the scope
            // and the sources of the slot, and if a source is not among them, with its reason. Before
            // it was completely silent when the upload switch of tvsubtitles.net was off.
```
Zeile 1312 (vor dem Entfernen):

```text
        // UP-03 (operator approval 18.11.2026): index instead of foreach and ONE lookahead — the extraction
        // of the next file runs while this one sends. `using` cleans it up at run end, also
        // on the abort path.
```
Zeile 1338 (vor dem Entfernen):

```text
            // LG-07: the previous item ran for that long — the number makes visible whether the time sits in
            // a single item (extraction, many tracks) or between the items.
            // ST-16 (operator question 18.11.2026: „Why don't we write the store per file at
            // the end?"): what the PREVIOUS item wrote now goes into the file. Until today
            // everything hung in the ST-16 bracket until run end — and a restart in the middle of a run
            // (happened twice on 18.11.) rolled the verdicts back: the same eight titles ran
            // 482, 483 and 484 through the title ladder again. FlushPending is a no-op when nothing
            // is open, so it costs a commit only for items with a write.
```
Zeile 1352 (vor dem Entfernen):

```text
            // ST-35: the run only ends when EVERY upload-enabled source is out of it. One source that
            // stopped answering is no reason to drop the run — the others still carry it (operator
            // order 25.12.2026). This sits on the same lever as UP-39, but asks per source instead of
            // counting three tracks without an answer.
```
Zeile 1475 (vor dem Entfernen):

```text
            // ============================================================
            // UP-36 (operator finding 17.11.2026: „Certainly not gigabytes of extractions and
            // hundreds of db accesses"): the CHEAP HEAD EXIT returns.
            // 12.1.12.203 jumped out here with ONE look (GetMediaHash + IsSubtitlesUploaded,
            // line 481-492, „without touching the OSHash cache, ffprobe, streams, or directory
            // listings"). The port replaced that with GetMediaStreams, the position accounting per
            // source and one verdict per text track: with 58 tracks that is 58 store lookups — for
            // EVERY file of the library in EVERY cycle. Measured on 17.11.2026 (.449): 1,415
            // files, 16,395 writes and 139 ffmpeg passes (94 GB read) for 155
            // uploads.
```
Zeile 1552 (vor dem Entfernen):

```text
            // UP-36/UP-36/UP-36 (operator correction 17.11.2026: „Isn't the goal generally to write the
            // verdict? A gap again already?"): the accounting PER SOURCE, here — before
            // any work, from the store. It is counted PER TRACK, not per (language, HI) pair: the
            // verdicts in the store stand per position, and the head proves further below at the same
            // positions that „every text track rejected" applies (QA-01). The pair version asked with a
            // different key and kept 22 mst files open although every track had a verdict.
            // A track is decided when this source has uploaded it, a rejection verdict
            // stands, or the provenance is known (IsEmbedTerminalFor — ONE rule, three callers).
```
Zeile 1647 (vor dem Entfernen):

```text
            // QA-03 REMOVED (operator order 08.10.2026: "Then please drop file-retry in code and gui.
            // Sole task database refresh."). The file-missing give-up is no longer the
            // pipeline's job: the SEEDER already refuses an item whose file is gone
            // (ScribeSeeder.Scan: `!File.Exists(mediaPath)` -> continue), so a dead catalog entry
            // never reaches this loop, and what the counter used to clean up — the registry rows and
            // the OSHash entry of a vanished file — is now the DATABASE REFRESH's phase 3b
            // (PruneMissingPathMediaAndSubtitles, behind the same RootsUsable fail-safe as its
            // neighbours). Keeping a second, slower owner here is what the order removes.
```
Zeile 1703 (vor dem Entfernen):

```text
            // QA-03/TM-06: id resolution in ONE pass. Raw JF ids first, then the
            // optional upload ID quality gate (default ON) validates/corrects them
            // against TMDB. An item that stays unresolvable is skipped for this run and
            // retried by the next one: the give-up budget was REMOVED (operator order
            // 08.10.2026, "please delete the id resolution retries as well"), so the ladder
            // re-runs instead of retiring the item.
```
Zeile 1939 (vor dem Entfernen):

```text
            // ============================================================
            // UP-40 (operator decision 17.11.2026, variant B: „first check whether the file
            // is there at all"): a track whose extraction failed is recorded as
            // a refusal in the EXISTING store — reason `extraction-failed`, no new field,
            // no schema step. That settles the track: the file can get its completeness
            // mark, and the cheap head exit skips it. After
            // `ExtractRetryAfter` (7 days) the refusal counts as stale, and the track gets
            // its next attempt — without anyone having to delete anything.
            // ============================================================
```
Zeile 1978 (vor dem Entfernen):

```text
            // ============================================================
            // SR-27 (operator decision 04.12.2026, verbatim: "Track level is enough. We filter
            // the duplicates ourselves, the rest subdl/tvst/mst recognises itself" and "We do not need pair
            // level for single subs"): ONE question, and on the track.
            // Finding 04.12.2026, 08:33 on Lupin S04E06: the head reported "11 of 42 track(s) open for
            // tvsubtitles", and immediately afterwards the same file fell out here as "settled" — the
            // PAIR side said "no source wants any more", and ArePositionsTerminal counts source-blind
            // only status Uploaded/Rejected. Eleven tracks thus stood there without a mark while the file
            // was discarded before any work; the same tracks went up only in the run at 21:29.
            // Since SR-27 this brake asks the same as the send path: open is what
            // OpenPositionsFor reports as open for a switched-on source (IsEmbedTerminalFor —
            // uploaded, rejected, provenance known, or refused by the source).
            // Two tracks of the same language are no reason to wait: the operator filters
            // duplicates himself, and the sources recognise their own entries again.
            // This one brake replaces the earlier second exit "all tracks were discarded"
            // (QA-01) together with its pair follow-up (UP-40, operator order 06.12.2026: "1774 along with the
            // UP-40 line out"): a discarded track is a final state for EVERY source
            // (IsEmbedTerminalFor), so this line already covers the situation "everything discarded" — the
            // second exit was dead code after that and the only remaining pair question in the head.
            // ============================================================
```
Zeile 2003 (vor dem Entfernen):

```text
                // UP-03 (operator decision 18.11.2026: „the former" — the pump runs permanently
                // one file ahead): here too the lookahead is registered. Exactly this line was missing:
                // 541 skips per run, and the pump never got an order because it was only registered after a
                // real extraction. It ran empty, and the next file that
                // really had to extract started cold (measured: 2 of 34 extractions from the
                // lookahead).
```
Zeile 2758 (vor dem Entfernen):

```text
                // UP-25 (operator order 15.11.2026): the dry run plays through the CHAIN, no
                // longer a single target. Until now ONE line stood here "[Sub Scribe] DRY-RUN would
                // upload …" — it concealed that since TM-14 two endpoints are queried in sequence,
                // and with that also the second switch. Now every source gets its own
                // line, in the same order in which the chain would ask them, and only AFTER
                // their toggle (and — live — their configuration) have been asked. No API call, no
                // login: the run ends here before any endpoint is touched.
```
Zeile 2786 (vor dem Entfernen):

```text
                        // TM-14 (operator requirement: "Before we upload wrong languages, we upload nothing."): the fact that the family's film address does NOT send is, in the dry run,
                        // information and not silence. It says why nothing goes out.
```
Zeile 2794 (vor dem Entfernen):

```text
                    // TM-01 (operator order: „a dry run needs no credentials"): a
                    // source that lacks ONLY the configuration is still shown in the dry run
                    // — it makes no call and therefore demands nothing. Live it falls
                    // out of the chain (TM-01); the dry run says what WOULD happen.
```
Zeile 2855 (vor dem Entfernen):

```text
                // UP-39 (operator rule 17.11.2026, tightened): the transfer pause hangs on a
                // REAL transmission of THIS track. Before, the file flag stood there
                // `itemUploadedThisRun`, which was set on the first upload and never
                // reset for the file — every further track paid 9 s, even when it was only skipped
                // (measured 17.11.: 41 such cases in 1,114 files, about 6 minutes a day).
```
Zeile 2999 (vor dem Entfernen):

```text
                        // CF-16: one delivery per accepting source — not one per subtitle.
                        // CF-16: both numbers come from ONE function, which the test bench also calls.
                        // LG-06 (operator, 14.12.2026: „take the zip file, count the contents"): the
                        // body submitted counts, not the assumption "one subtitle per source". An
                        // SRT is one; a container with two versions (HI and plain text) are two.
```
Zeile 3011 (vor dem Entfernen):

```text
                        // CF-16 (operator finding 13.12.2026: „Isn't how to rob a bank up long
                        // ago??"): HERE stood the success WITHOUT a mark. MarkEmbed/MarkSidecar only got
                        // the content — without a timestamp and without an identifier SourceStore.WriteTrackMark
                        // writes nothing („a mark without a completion is no mark", see the pre-check there).
                        // The track row said „uploaded" afterwards, the mark was missing, and the next run
                        // offered the same track again. Measured: one film went out 209 times, EN/ES/FR each
                        // 18 times. Now the success writes its mark with timestamp and identifier.
```
Zeile 3068 (vor dem Entfernen):

```text
                        // QA-10 (operator question 16.11.2026: „Why does the log say that after subdl
                        // the upload happened, it is not currently uploading to tvst?"): the line did not name the
                        // source — only the old prefix [SubDL] stood in front of it, and that reads like
                        // „loaded to SubDL". Now the source stands in the line.
```
Zeile 3087 (vor dem Entfernen):

```text
// TM-18 (operator decision 18.11.2026, route „A"): an ACCEPTED attempt without
                        // an identifier gets its mark BEFORE the verdict falls. Otherwise
                        // SettleDuplicateContent counts the source as open again (it lacks the evidence), the track
                        // stays „still open", and the next run unpacks the same file again —
                        // measured on „The End Of Oak Street" (18.11.2026): 209 open lines, 176 SKIPs,
                        // 0 uploads, ~20 s per run, since early morning.
```
Zeile 3177 (vor dem Entfernen):

```text
                // ST-35 (operator announcement 22.11.2026: „That actually applies generally. When one source fails
                // the others continue"): a rejected key too only takes THIS source out of
                // the run. The others keep sending — their send does not need this key.
```
Zeile 3206 (vor dem Entfernen):

```text
                // ST-35 (operator announcement 22.11.2026: „Only subdl drops out"): an exhausted SubDL account
                // takes ONLY SubDL out of the run. The check therefore applies only as long as SubDL still
                // plays along — otherwise it would trigger on every further entry and end the run
                // exactly as it stood here before.
```
Zeile 3244 (vor dem Entfernen):

```text
                // RS-02 (operator order 18.11.2026): the pause no longer stands HERE, but
                // as a slot BEFORE the send of the next track (see `WaitForTransferSlotAsync`).
                // The reason is measured: waiting blindly after the transfer gave 8.2 s per
                // track at 600/h instead of 6 s, because extraction and preparation came on top. `dieseSpurHochgeladen`
                // stays as a counter for the summary — the pause no longer hangs on it.
```
Zeile 3298 (vor dem Entfernen):

```text
            // UP-20 (operator order 03.11.2026: "Pack building first, then single uploads"): the pack phase
            // now runs BEFORE the item loop — see the block above the loop. What stays here is the
            // flush: nothing is buffered any more (the packable set is empty), so it is the safety net
            // that makes sure no held-back candidate is lost when a run ends.
```
Zeile 3363 (vor dem Entfernen):

```text
            // UP-27 (operator decision 02.11.2026): the end of every upload run re-arms the upload
            // postprocessing, and the last order wins — a run that ends later cancels the earlier
            // order. This is what makes the handle remap (upload id -> entry id) land on the same
            // day the pack was built instead of the next morning.
```
Zeile 3368 (vor dem Entfernen):

```text
            // A USER STOP cancels the order instead (operator order 02.11.2026: "A user stop also terminates
            // the scheduled run from postprocessing") — stop means stop, the scheduled run goes
            // with the run it belonged to. The next regular upload run arms it again.
```
Zeile 3378 (vor dem Entfernen):

```text
                // DL-23 (operator order 26.11.2026: "As soon as an upload runs that covers a source with
                // postprocessing (currently only subdl) the pp should be scheduled"): the appointment
                // hangs on the SOURCE with a follow-up, not on the number of uploads. A run that only
                // delivered season containers needs the follow-up just as much — without it the
                // handle number stays.
```
Zeile 3503 (vor dem Entfernen):

```text
        // UP-11 + UP-11 (operator order 01.11.2026): language verification — detected content
        // language vs. stream tag. A track whose tag does not match its text is not thrown away any more: the
        // detected language wins and the subtitle goes up under it, which is what the tag
        // should have said in the first place. Only the checkbox decides whether this runs.
```
Zeile 3642 (vor dem Entfernen):

```text
            // SR-45/SR-45 (operator 25.12.2026: "Any provenance is enough", "Uploaded,
            // actually per source"): a loose file is no longer its own candidate once any provenance
            // is attached to it OR the stock knows it as a FIND (downloaded or rejected on pickup).
            // An upload receipt deliberately does NOT block here: it is per source and is checked
            // against the target above — what sits with one source may go to a second. Without any trace
            // the file is the operator's manual copy.
```
Zeile 3899 (vor dem Entfernen):

```text
        // SR-15: what is asked is the LANGUAGE INFORMATION OF THE SOURCE, not the table of an HTTP client. Every
        // source says itself how an ISO code is spelled on its site.
        // UP-16 (operator 27.12.2026: "OK for the recommendation"): the name carries the LANGUAGE in the
        // house spelling — three letters, lower case (eng, deu). The source keeps hearing its own code in
        // the language FIELD of the request, so nothing is lost where the site actually reads it.
```
Zeile 4089 (vor dem Entfernen):

```text
        // LG-07 (operator approval 18.11.2026: "Yes", after the measurement "8.4 s without a single
        // log line"): the track is measured. Measured on 18.11.2026, the gap between two
        // uploads was 9.6 s (median, rate 500/h) — of which 2.0 s network and the rest in a block that
        // logged nothing. This line makes it visible: QA, source gates, slot, send.
        // It stands on `Detail` and is thus visible only in the Detail log mode.
```
Zeile 4100 (vor dem Entfernen):

```text
        // UP-20 (operator order 03.11.2026): a position a pack of this run already carries is not
        // uploaded single. The pack is the only carrier — a second copy beside it would be the very
        // duplicate the pack deletes again (UP-19). Positions of a pack that failed are not in the
        // set and reach this line as usual.
        // UP-40 (operator order 17.11.2026: „Subdl allows single uploads that are at the same time
        // part of a season pack"): until today the exit UP-20 stood here — „what the
        // pack of this run carries does not additionally go up as a single", written into the store as refusal
        // `pack-carries-it` (127 rows). SubDL allows both, so the
        // position now goes up as a single AND stands in the pack. The note remains as a line in the log.
```
Zeile 4187 (vor dem Entfernen):

```text
        // TM-09 (operator order 18.10.2026): the frame rate code this upload reports, computed once
        // per item by the caller; anything outside SubDL's table is "0" (default/unknown), which is
        // what shipped before, so an unusual rate cannot become a wrong claim.
```
Zeile 4201 (vor dem Entfernen):

```text
        // UP-40 (23.09.2026): the legacy inline duplicate pre-check was removed with
        // the phase-2 batched search. Duplicate handling is delegated to postprocessing.
        // NOTE: skipPrecheck stays — it still guards the QA safety net above.
        // UP-16 (user decision 09.09.2026 "if both are present, give both to the uploader"):
        // tmdb_id is the SubDL-recommended field; imdb_id rides along too. The API-side
        // precedence rule (tmdb empty → imdb only; both → both) lives in the client —
        // here we simply forward what JF metadata provided.
        // TM-11 (operator order 15.11.2026: "please make both upload and download individually switchable
        // via the toggles"): the UPLOAD follows its switches. SubDL is called exactly as before when
        // its switch is on — including the response body the caller reads below, which is why this is
        // not folded into a generic call. The second source joins only when its switch is on, and only
        // when SubDL is off or did not take the subtitle.
        // TM-12 (operator order 15.11.2026): no cross-contamination. The subtitle's provenance is read
        // from the store by its content hash; a known provenance may only go back to its OWN source.
        // Unknown provenance (hand copy, embedded track, older row) stays allowed everywhere.
```
Zeile 4239 (vor dem Entfernen):

```text
        // TM-13 (operator order 15.11.2026): a known provenance blocks ALL sources. The line
        // names it, so that the run shows WHERE the text comes from and why it goes up nowhere.
```
Zeile 4247 (vor dem Entfernen):

```text
        // TM-14 (operator order 15.11.2026) / TM-14 (clarification: „Tvst is splitted into tvst and
        // moviesub itself"): ONE loop over the responsible sources — no case distinction
        // any more that throws „everything except SubDL" into one branch. What stands in the list is decided by the
        // order (family level) and the media kind: for a series SubDL and
        // tvsubtitles.net stand in it, for a film SubDL and moviesubtitles.org.
```
Zeile 4262 (vor dem Entfernen):

```text
        // UP-39 (operator order 17.11.2026: „Parallel to subdl and tvst, so to speak"): the sources
        // run SIMULTANEOUSLY per track instead of one after another. Measured on 17.11.2026 on one track
        // (Elle S01E08): tvst 0.9 s, SubDL 6.8 s — the old chain waited for both in sequence
        // (17.5 s per track, of which 9.8 s cadence). The cadence stays, but it is no longer paid twice per
        // track, and the short tvst branch disappears inside the long SubDL branch.
```
Zeile 4268 (vor dem Entfernen):

```text
        // Offset: the second source starts 0-5 % of the transfer cadence later (at 400/h that is up to
        // 0.45 s), so that no two requests leave the same run in the same millisecond —
        // the operator wanted „a small offset plus minus 5 percent", not a simultaneous start.
```
Zeile 4297 (vor dem Entfernen):

```text
            // TM-01 (operator order 15.11.2026): „If subdl is not configured -> skip subdl
            // upload". The second question beside the switch: HAS this source what its upload needs?
            // If it is missing, that is no error and no blocker any more (MissingCredentials knows only
            // the TMDb key) — the source falls out of the chain, the other continues, and the
            // reason stands once in the log. In the dry run the question does NOT apply: it makes no call
            // and therefore needs no credentials (UP-25) — it shows what a real run would do.
```
Zeile 4327 (vor dem Entfernen):

```text
            // UP-39: what passed all checks is only NOTED now — started is
            // collected behind the loop, so that the sources run simultaneously.
            // TM-19 (operator question 18.11.2026: „Can't we first ask whether the id is usable, before the upload
            // works?"): the source has already given a content-level no for EXACTLY this content —
            // then it is not asked again as long as the text is the same. A temporary no
            // (rate limit, timeout, abort) does not stand here, that is asked anew every time.
```
Zeile 4396 (vor dem Entfernen):

```text
                // UP-39: the HttpClient reports its timeout as TaskCanceledException — that is, as
                // OperationCanceledException. That is NO abort of the run: this one source has
                // failed, the other continues. Before, such a timeout tore down the whole run
                // (measured 17.11.2026: moviesubtitles did not answer for 90 s, the run ended with
                // „cancelled — 0 uploaded", although SubDL had already accepted the subtitle).
                // ST-35 (operator announcement 22.11.2026: „When one source fails the others
                // continue" — and the failed one is not asked again for 90 s per track): a
                // source that runs into the timeout is out for the REST of the run. The same
                // rule as UP-39 in the download; the next run asks it again.
```
Zeile 4500 (vor dem Entfernen):

```text
        // TM-19 (operator question 18.11.2026: „Can't we first ask whether the id is usable, before the upload goes
        // wrong?"): a source's no is remembered with the content hash — but only a content-level
        // one („the source does not know the film", „the site rejected the series"). A temporary
        // no (rate limit, timeout, abort) is NOT remembered: the next run must be allowed to ask anew
        // it. If a source has taken the content, an old no is forgotten.
```
Zeile 4615 (vor dem Entfernen):

```text
            // UP-14 (operator order 02.11.2026): "we need the id for the upload". The upload answer
            // of a single subtitle carries no id — it says "subtitle sent for review" — so the row
            // kept NULL and the pack could never delete the single it absorbed. The id does exist:
            // /user/mySubtitles lists every own upload with its UploadId. It is fetched right here,
            // per upload, and written into the same row.
```
Zeile 4622 (vor dem Entfernen):

```text
                // UP-14 (operator question 02.11.2026: "is the upload id listed in the log?"): yes,
                // in every case. The id is the only handle that can delete this single when a pack
                // replaces it, so it is named on the upload — not only when it had to be fetched.
```
Zeile 4632 (vor dem Entfernen):

```text
                // UP-39 (operator order 17.11.2026: „Ok for mysubtitels"): the id is NO longer
                // fetched per upload. Measured on 17.11.2026: the answer never names it (0 of 2,790),
                // and the own list costs 340 kB / 798 entries per fetch — with ~2,790 uploads a
                // day that is about 950 MB and almost an hour of waiting time. Now the entry is only
                // NOTED here; at run end ONE fetch gets the ids for all open uploads
                // (ResolveDeferredUploadIdsAsync) and enters them into the rows.
```
Zeile 4806 (vor dem Entfernen):

```text
            // SR-24 (operator instruction 04.12.2026: „And pause is wrong. I want a recovery fire,
            // as for the daily limit too"): the empty HOUR runs like the daily limit — a fire on
            // the deadline of the report (next full hour) with the addition of the window (5..15 min).
            // SR-24: the hourly window goes into its OWN hourly fire — anchor at the next-but-one full
            // hour plus 5..35 minutes, independent of the direction's daily fire.
```
Zeile 5197 (vor dem Entfernen):

```text
        // Operator decision 26.11.2026: the signature stays as it is — it carries the files,
        // not the rule. A stored verdict is instead explicitly reset in the expert view
        // (pack verdict per season), so that it stays visible WHEN someone discards a verdict.
```
Zeile 5276 (vor dem Entfernen):

```text
        // LG-07 (operator: „I mean if something is off in the pack phase, I would still like to
        // optimise it"): the pack phase is measured from the inside, so that the optimisation starts at the big
        // number and not at the most conspicuous line. Three items: library walk,
        // episode-count queries (IMDb/TMDb) and the language look into the files. All on `Detail`.
```
Zeile 5366 (vor dem Entfernen):

```text
            // UP-38 (operator question 17.11.2026: „What about the excessive season-pack gathering, only
            // to then find out that everything is already done?"): the CHEAPEST question first. If all
            // pairs the store knows for this season are already packed, the season is done —
            // then it costs neither a TMDb episode count nor a look into a file nor a hash.
            // Before, the expensive chain (TMDb queries + release groups + files) ran for EVERY complete
            // season, only to report „already up as a pack" at the end.
```
Zeile 5386 (vor dem Entfernen):

```text
            // UP-23 (operator 18.11.2026: „first the store, if it has nothing pull from tmdb and then
            // feed it into the store"): the episode count stands in the store. Measured 18.11.2026: 79 calls
            // = 16,248 ms, a good fifth of the pack phase — and again after every restart, because
            // SeasonEpisodeIndex only holds it in memory.
```
Zeile 5418 (vor dem Entfernen):

```text
            // UP-21 (operator order 02.11.2026): the cheap questions come first — the store, not the
            // release names. Is the season already up as a pack for the languages the store knows, and
            // does any of them cover every aired episode? Only then are release groups worth reading,
            // and only then does anything get extracted.
```
Zeile 5443 (vor dem Entfernen):

```text
            // UP-21 (operator order 03.11.2026, "why does the tracker go up one by one?"): the store names the
            // languages it has already seen. A season whose texts go up for the FIRST time names none, so
            // the plan refused the pack and the single phase sent 13 episodes one by one.
            // UP-49: the languages of the files come from the census — the written finding, not from a
            // live stream question that answers "nothing" right after arrival. The census is written in the
            // same pass, so the later decision costs nothing.
```
Zeile 5465 (vor dem Entfernen):

```text
            // UP-38 (operator: „Already up as a pack is something you can check with the first file
            // and then skip the rest"): ONE look at the season instead of one query per
            // pair, and ONE line instead of one per pair — measured on „The Thundermans" 67 queries and
            // 67 lines in one minute, all with the same answer.
            // SR-05: here too the intersection — a pair is only settled when every source of the
            // slots have their own pack.
```
Zeile 5550 (vor dem Entfernen):

```text
            // UP-07 (operator order 02.11.2026): "the season is complete when all episodes of the
            // same release group are there". A pack carries one release, one quality, one
            // frame rate — a season from two groups is no pack. The group that provides all
            // aired episodes wins; only its files may come along.
```
Zeile 6033 (vor dem Entfernen):

```text
        // UP-49: the verdicts of the old file question are taken back the moment the census exists —
        // they refused whole seasons because a stream list was still empty. Their removal is reported
        // once, so an operator sees why a season suddenly opens up.
```
Zeile 6238 (vor dem Entfernen):

```text
        // UP-22 (operator 04.11.2026, "improvement suggestions 1 to 4"): an episode can sit in the
        // library more than once — a second release of the same episode. Until now FirstOrDefault
        // decided, so a file that failed a gate killed the pack although another file of the SAME
        // episode carried the language too. Every file is tried now, in library order.
```
Zeile 6312 (vor dem Entfernen):

```text
        // UP-22 (operator order 03.11.2026: "when one language fails and another one is there, also
        // too"): a file may carry more than one track of the same language. Until
        // now only the FIRST one was tried — if it failed (extraction, a quality gate, a lying language
        // tag, text that is only known from a download), the whole pack died although a second track of
        // that language sat in the same file. Every track of the language is tried now, in file order,
        // and the first that passes every gate is the member.
```
Zeile 6330 (vor dem Entfernen):

```text
        // UP-12 (operator 04.11.2026, "improvement suggestions"): a track whose verdict is already in
        // the store is not extracted again. The single path has asked EmbedRejectedReason before doing
        // any work since UP-12; the fill did not, so every run pulled a stream it had already refused
        // out of the container once more.
```
Zeile 6362 (vor dem Entfernen):

```text
        // UP-02 (operator 04.11.2026, "no persistent store"): the member's text comes out of the
        // file, and it is written to the RUN's working directory — not held in memory for the whole
        // run and not kept past it. Reading every subtitle track of every touched file into one
        // dictionary is what made a run grow into the hundreds of megabytes (prod 04.11.2026: 689
        // files, ~21.000 texts, ~900 MB); a second pack that asks for the same file reads its text
        // back off the disk instead of calling ffmpeg again.
        // UP-02 (addendum 20.11.2026 — defect against the existing requirement: the cache key carried language and variant, so every language unpacked the same episode again):
        // ONE pass per file, not one per language. Until 12.2.0.11 the extracted texts lay under
        // a name with language and variant, so every language unpacked the same episode again —
        // measured on 20.11.2026: 15 s per episode and language, ten episodes = 2:45 per language, with around 20
        // languages almost an hour for one season. Now, on the first touch, ALL
        // dialogue tracks of the file are fetched in one ffmpeg pass and stored independently of the language
        // (`WriteTrack`); every further language reads them from disk.
```
Zeile 6456 (vor dem Entfernen):

```text
            // SR-09 (operator question 20.11.2026: „Sure that the extraction error is fixed for all ffmpeg
            // calls?"): the exit code was THROWN AWAY here (`var (extracted, _)`).
            // ExtractAllAsync says explicitly that it is the difference between „this track has
            // no text" (0) and „the pass went wrong, follow up individually" (≠0) — the
            // collector made the same verdict out of both and wrote „no pack (extraction failed)" into
            // the store. Now, on ≠0, every empty position is followed up INDIVIDUALLY; only what even then
            // stays empty counts as a finding — and even that is not stored as a content verdict.
```
Zeile 6618 (vor dem Entfernen):

```text
        // UP-19 (operator order 02.11.2026): filler must be text this account UPLOADED — a subtitle
        // that is only known because it was DOWNLOADED must never be packed back up. Packing a
        // download would put onto SubDL what is already there, under our name, as a new container.
        // So the proof is the row of THIS track: uploaded, not merely "content known" (which counts a
        // download and a reject just the same).
```
Zeile 6624 (vor dem Entfernen):

```text
        // UP-05 (operator order 02.11.2026): one hash look per file. The proof and the candidate
        // both asked MediaHashFor and each call wrote its own oshash line — two lines per file for
        // one answer.
```
Zeile 6637 (vor dem Entfernen):

```text
        // UP-20 (operator order 03.11.2026): "Pack building first, then single uploads"): the pack runs BEFORE
        // the single uploads, so for a new episode it is the FIRST publication of this text. The old proof
        // ("the row must say uploaded") would forbid exactly that and no arrival could ever pack.
        // SR-45: the protection UP-19 no longer decides here. Whether a pack can go up is judged at
        // the level of PACK and LANGUAGE: the filler hands back a member per track, and only when no
        // track of that language yields a usable text does the language verdict fall.
```
Zeile 6645 (vor dem Entfernen):

```text
            // SR-45 (operator 26.12.2026: "It is not the track that must be refused, but the pack with
            // the language"): a verdict on ONE track is not a verdict on the pack.
```
Zeile 6654 (vor dem Entfernen):

```text
            // Therefore the decision is now made only at pack and language level: only when no track
            // of this language has a usable text does the language verdict fall (caller), and only that
            // is stored. An embedded track is never a download anyway — it is inside the
            // movie, it was not fetched (operator, literally: "No embedded subtitle comes out of
            // a download").
```
Zeile 7119 (vor dem Entfernen):

```text
        // UP-42 (operator rule 11.12.2026: "It is enough when something stands in the field as a receipt —
        // empty: not uploaded, something/id: uploaded"): The store is asked via the SEQUENCE,
        // not via the media hash. The receipt stands in the `sidecar` row under the hash of the
        // SUBTITLE FILE; GetEmbeds(mediaHash) looks for it under the hash of the MKV and never finds it.
        // Measured 11.12.2026 on jf-test: ten episodes with Status=uploaded, Language=DEU, and the
        // plan reported "Episodes with no uploaded row at all: 1,2,...,10".
```
Zeile 7205 (vor dem Entfernen):

```text
            // UP-21 (operator doubt 02.11.2026: "it cannot really be that so little gets through
            // the reliability check"): the refusal below names which pair came closest and
            // which episodes it lacks. Without that the line was a verdict with no evidence, and the
            // difference between "one episode missing", "HI flag split" and "hash changed" was invisible.
```
Zeile 7227 (vor dem Entfernen):

```text
                // UP-20 (operator order 03.11.2026): the pack is now planned BEFORE the singles, so the
                // store says nothing about this run's episodes yet. What a pack can carry is what the
                // FILE carries: its embedded dialogue tracks. The store rows stay the fallback for the
                // case where the stream list cannot be read.
```
Zeile 7260 (vor dem Entfernen):

```text
                // UP-23 (operator doubt 02.11.2026, confirmed): the packs row is the ONLY proof. The
                // second proof this used to accept — "every episode carries a SubdlId" — was wrong: a
                // single upload writes its own id there too, so a season whose episodes all went up
                // alone looked "already packed" and was never packed at all. 98 seasons were reported
                // as inside a pack that never existed.
                // UP-38: the same season question as in the collector, no second query per pair.
                // SR-05: the question applies to ONE source — a tvst pack does not make the SubDL pack
                // superfluous and vice versa.
                // SR-05: therefore it is asked for EVERY source of the slot, and only when all of them
                // carry it does the pair fall out of the planning.
```
Zeile 7362 (vor dem Entfernen):

```text
            // UP-22 (operator order 02.11.2026): every season that is complete ON DISK is packable, no
            // matter how much of it this run happens to have queued. The old rule — pack only when ALL
            // episodes are queued, and fall back to singles otherwise — left a dead zone: a season with
            // 7 of 8 queued was neither packed nor filled, and the queue drained into single uploads.
            // What is queued goes into the buffer, what is missing is filled from what is already
            // uploaded; the coordinator decides in one place whether the pack can go up or not.
```
Zeile 7647 (vor dem Entfernen):

```text
            // SR-12 (operator decision 24.11.2026: „Second narrow contract as maintenance engine.
            // With credentials from the source config file"): the follow-up no longer talks to the
            // source itself. It takes the second, narrow contract from the registry, and the access comes from
            // `sources/subdl.json` — the plugin configuration is no longer read here (ST-27 has
            // named this step as its own). Sign-in happens on first use.
```
Zeile 7716 (vor dem Entfernen):

```text
            // UP-14 (operator order 03.11.2026): an entry that was still awaiting review when it was
            // uploaded is stored with its upload id. Once SubDL publishes it, the delete route needs the
            // entry id — and the published list names both numbers for the same entry, so the stored
            // handle is moved over here instead of waiting for the next resolution to guess.
```
Zeile 7728 (vor dem Entfernen):

```text
            // UP-26 (operator decision 04.11.2026): walk down only until the entries are older than the
            // last pass reached. The list is newest first, so this is where the work of the last days
            // sits; a pass after a pause keeps going until the watermark and catches up on its own.
            // maxPages stays as the ceiling of that walk, not as its length. SR-12: the watermark
            // travels across the boundary as a question, instead of the follow-up walking the list itself.
```
Zeile 7810 (vor dem Entfernen):

```text
            // UP-52 (operator 19.12.2026: „What for?"): the counter-check „is this rejected row
            // a copy of something WE uploaded" has been dropped. It read all own uploads
            // per rejected row (prod 4,457) and queried the media row again for every candidate
            // — measured 18.4 s per row, thus for 1,399 rows a good seven hours.
            // The yield was zero: in the measurement of 18.12.2026, 0 of 1,244 rows were a hit,
            // all were foreign uploads. The memory that prevents the double upload is the
            // receipt (UP-44) — it lies at the own subtitle, not at the foreign rejection.
```
Zeile 8318 (vor dem Entfernen):

```text
            // TM-19 (operator 27.12.2026: "1 day, 7 days, 30 days wait before it is marked as never uploaded"): the site accepted the title and named no id. The film usually IS there and
            // only the site's search index lags behind — measured 27.12.2026: created at 17:10, findable as
            // 26318 the same evening, while the old rule had closed the pair for good. So: pause 12, 50, 156
            // hours, mark nothing here, and let the next attempt read the number.
```
Zeile 9233 (vor dem Entfernen):

```text
        // UP-40 (operator order 05.12.2026: „Build"): a placeholder is NO language. `und` is the
        // ISO 639-3 code for „undetermined"; `UN` does not exist as a language code, the plugin only carries it
        // internally so that the placeholder passes through the conversion. No source can carry „UN", so
        // this question must not answer „nobody wants it" for it — otherwise the track falls out
        // before anyone knows its language (measured 05.12.2026 on 12.12.12.S01E05: 43 tracks, 43x
        // „no source asks for this pair", 0 sends). The answer is: leave it open. The run
        // detects the language afterwards and asks again with it (UploadPipeline, after the extraction).
```
Zeile 9246 (vor dem Entfernen):

```text
        // UP-40 (operator order 17.11.2026: „It is a verdict, close the pair."): a stored
        // verdict is a final state — also for a SIDECAR file whose verdict hangs on the content and
        // not on a position. Without this line a file whose only candidate had long been refused as
        // „identical subtitle already known" stayed „still open" forever, was gone through again in every run
        // and counted the same verdict again as „stopped before sending"
        // (measured 17.11.2026: Best.Medicine.S02E06, five times the same sequence).
```
Zeile 9253 (vor dem Entfernen):

```text
        // UP-40 (operator approval 17.11.2026): this question now checks only the EVIDENCE. Until here it
        // additionally asked queue (QA-04) and language set of the site (QA-13) — and thereby answered „nobody
        // wants it" even when only the queue was empty or the language unknown on the site. The
        // caller wrote that answer into the store as `duplicate-self-echo` („already uploaded"), and
        // because „rejected" is a final state, the pair was closed forever with it. Measured 17.11.2026:
        // 700 such rows on 43 files, for Invasion S01E03/04/08 38 tracks each (ET, HR, ES …) — whole
        // files „done" without a single send; 5,114 such rows in the store.
        // Queue and language set belong in the CHAIN: the chain checks both itself before it lets a source
        // appear (QueuedForSource in the enqueuer, the language information of the source in SendToTv/
        // SendToMsub, QA-13).
        // ST-45: here too no enumeration — the media kind and the language are asked per engine by the gate,
        // the targets come from the registry.
```
Zeile 9409 (vor dem Entfernen):

```text
            // UP-43 (operator 19.12.2026: „We do have a data field per track per source. What
            // is actually so incredibly difficult about tagging that as uploaded"): the evidence
            // stands PER SOURCE in the mark matrix. A loose subtitle file has no track position —
            // its evidence is written as a pair mark without a position (MarkSidecar, ST-19). The question
            // about the position alone never found it and sent the same content to the source again
            // (measured 19.12.2026: Frisco.King.S01E01 [ENG] went out twice, at 20:58 and 03:47, the
            // second copy was refused by SubDL as a duplicate). Hence the same store, second
            // view: position first, pair afterwards.
```
Zeile 9621 (vor dem Entfernen):

```text
            // UP-40 (operator order 17.11.2026: „It must be a duplicate at the same source. It should
            // be uploaded to tvst even if it is already present at subdl."): without evidence the text is
            // a duplicate for NO source — it is only „present again in this file". Before,
            // a source-neutral refusal was written here and the candidate dropped; with SubDL the
            // text was there, tvst never got it.
            // Now it holds: if any switched-on source may still take the text (provenance unknown),
            // the candidate goes to the chain. Only when no source MAY take it — provenance known
            // means: downloaded, goes up nowhere (TM-12) — is the pair decided.
```

## Jellyfin.Plugin.SubdlSync/Plugin.cs

Zeile 56 (vor dem Entfernen):

```text
        // LG-15 (operator instruction 19.11.2026): the same dead-run thought for the worker rows. The
        // end of a row is written only by Finish and MarkCancelled, and both need the running
        // process: if Jellyfin died in the middle of a run (19.11.2026, 04:36:40, download at item 1015/1417),
        // "Ended" stayed empty and "Outcome" stayed at "run" — the display reported "running", and the stop button
        // answered "no cycle active", because there was no cycle left that it could have aborted.
        // Explicitly NO user stop (LG-15): the outcome is "failed", the detail names the
        // reason, otherwise an operator would be credited with a button press that nobody made.
```
Zeile 86 (vor dem Entfernen):

```text
        // QA-15: the tvst findings report through the same path as everything else — one reporting point.
        // LG-09 (operator 19.12.2026: "Debug for the whole write / fetch chain"): the
        // marker store keeps no logger of its own. The hook hangs here so that every row lands in the
        // same log as the run that caused it — key and result per
        // write and read operation.
```
Zeile 177 (vor dem Entfernen):

```text
        // LG-03 (operator finding 12.12.2026: "Lots of zeros for yesterday 2 pm"): read fresh from the
        // file. The row store of the area keeps its instances for life, and the statistics
        // are written only once per run — the page therefore read the state that an
        // earlier context had loaded.
```
Zeile 447 (vor dem Entfernen):

```text
        // UP-30 (operator order 10.10.2026): "Never / manual for all 3 jobs resolve to manual".
        // The three cadence menus had two spellings for ONE setting — the label read Manual while the
        // stored value was Never — because the value had been frozen to avoid resetting a choice
        // already made. Now the page offers Manual as the VALUE, so a file still carrying Never is
        // read as Manual here, on every load.
```
Zeile 923 (vor dem Entfernen):

```text
                // SR-28 (operator request 03.12.2026: "In the menu. In the menu on the left side"):
                // the page now hangs as its own item in the administration menu, instead of having to
                // be searched for via Plugins -> All -> Sub Scribe. The four fields are the whole
                // Mechanismus (Jellyfin.Model 12.1.0: PluginPageInfo.EnableInMainMenu/MenuSection/
                // MenuIcon/DisplayName); without them the server registers only a configuration page.
```

## Jellyfin.Plugin.SubdlSync/PluginServiceRegistrator.cs

Zeile 61 (vor dem Entfernen):

```text
        // TM-03: the client identity travels with EVERY call this client makes — and it is not
        // only a SubDL caller: the registrator hands this very HttpClient to TmdbImdbResolver, so
        // the TMDb id lookups carry the same agent. Intended, per the operator decision recorded on
        // DefaultUserAgent. The per-request header inside ScribeApiClient covers search, download
        // and upload; the login call builds its own request and carried no agent at all (verified
        // 10.10.2026: the call succeeds with the plugin agent, with the old one and with none), so
        // the identity is set once here as the client's own default rather than at a fourth site.
```

## Jellyfin.Plugin.SubdlSync/Qa/AnchorFit.cs

Zeile 144 (vor dem Entfernen):

```text
        // RECURSIVE SPLITTING (operator note 06.12.2026: "Why 2 pieces? We constantly have
        // multiple blocks because of ads"). Ad blocks produce several jumps in one
        // episode, not one. That is why every section is checked again, and a cut is only
        // placed when it clearly raises the gain — otherwise free choice overfits (see above).
```

## Jellyfin.Plugin.SubdlSync/Qa/AutoSyncWorker.cs

Zeile 13 (vor dem Entfernen):

```text
// DL-22 (operator order 08.10.2026): the auto-sync is a WORKER of its own.
```
Zeile 15 (vor dem Entfernen):

```text
// THE CONTRACT, in the operator's words: "Then it is handed the sub and it gives status
// and output back" — it is handed the subtitle, and it hands back a status and its output.
```
Zeile 32 (vor dem Entfernen):

```text
// WHAT IS DELIBERATELY NOT HERE. No file writing, no slot numbering, no statistics counters, no
// hunt decision across candidates — the operator's own cut. A correction that filed itself into
// 01/99 would be two writers for one directory, and the count of what was really MOVED (DL-25)
// is the run's number, not the worker's.
```
Zeile 141 (vor dem Entfernen):

```text
            // Standing down is not a failure: the operator turned the switch off, so nothing was
            // asked of this worker and nothing is broken (LG-17: grey, not red).
```

## Jellyfin.Plugin.SubdlSync/Qa/DriftGate.cs

Zeile 361 (vor dem Entfernen):

```text
        // DL-19 (operator request 05.12.2026: "cache the audiosync preparation for 3 days 128mb
        // ceiling"): the envelope depends on file and track, not on the subtitle. It is therefore
        // stored ONCE per episode and read for the following candidates of the same episode — the
        // audio comparison cost 22 s median on 05.12.2026, and an episode has several candidates.
```

## Jellyfin.Plugin.SubdlSync/Qa/OffsetFit.cs

Zeile 690 (vor dem Entfernen):

```text
        // The cause is read in the order that keeps the CLASSES apart (order 18.10.2026). The set of
        // refused corrections is unchanged — {t <= DeployZ} contains {t <= 0}, so the union is the same
        // as before — but WHICH cause is reported now follows the operator's definition: "no proven
        // gain" is the untreated file being better or the difference being small, and only a correction
        // that looks better yet cannot be proven is "statistically not proven" (which hunts a new
        // candidate). Reading significance first put every clearly-worse correction into the hunting
        // class: the dry run over real files showed t = -3.74 with the score dropping and still
        // classified as unproven, which would have pulled a fresh download for a file that is fine.
```
Zeile 1117 (vor dem Entfernen):

```text
        // A cue that lands below zero is CLAMPED to zero by the WRITER, never fixed here.
        // Raising the whole file instead (what this block used to do) silently replaced the
        // fitted shift with the largest one the first cue allows. Measured on BCS S01E04
        // German: the fit's own peak is -9.00 s and the leading title card sits at 5.07 s,
        // so the block lifted EVERY cue to -5.07 s — where t collapsed to +0.68 and the
        // deploy rule reported "no proven gain" on a file that was nine seconds out
        // (operator heard it, 07.10.2026). Operator order: apply the fit as measured, clamp
        // whatever lands below zero.
```

## Jellyfin.Plugin.SubdlSync/Qa/SubtitleSync.cs

Zeile 56 (vor dem Entfernen):

```text
// The unmodified bytes are written beside the corrected file as
// `<base>.<lang>.srt.unsynced.zip` (DL-20), holding one entry named
// `<base>.<lang>.srt.unsynced`, before the corrected file lands. The loose
// copy is NOT written: exactly one artefact is kept, so unpacking is the
// operator's step. The name sits AFTER `.srt` on purpose: this plugin finds
// sidecars with `EnumerateFiles(dir, baseName + "*.srt")`, which ignores that
// name, while `<base>.<lang>.unsynced.srt` WOULD match and the name parser
// would then read `unsynced` as a language code (measured). Jellyfin does
// not index the suffix form as an external subtitle track either, so exactly one
// new track appears per corrected file. The entry keeps the `.unsynced` name
// so that unpacking it into the media folder cannot clobber the corrected file.
```
Zeile 70 (vor dem Entfernen):

```text
// Text is carried through byte-for-byte, the fitted shift is applied AS MEASURED,
// and a cue that would land below zero is CLAMPED to zero (operator order,
// 07.10.2026: the fit decides the offset, the clamp only stops a cue running off
// the front of the file), and a cue is never
// pulled further from its own segment's value than the order guard allows - the
// guard exists because a large step can otherwise push a cue past its neighbour
// and invert two lines.
```
Zeile 306 (vor dem Entfernen):

```text
        // DL-19 (operator instruction 05.12.2026: "Thought we first do the first subtitle external
        // subtitle fit without non speech cues with significance rating again as a segment model. Only
        // when that is no good does it become an audio fit"): the FIRST question concerns the embedded subtitle
        // of the same file. It is the same witness as the candidate — time stamps for spoken lines — and
        // needs no audio. If a text track is there, IT alone decides — the audio is asked
        // only when the file has no usable text track (operator decision 06.12.2026).
```
Zeile 404 (vor dem Entfernen):

```text
                    // UP-51 (operator decision 07.12.2026, verbatim: "The fit's job is not to
                    // sort out wrong subtitles"): if the reference moves NO
                    // line, there is nothing to correct — the subtitle sits where it is meant
                    // to sit. Before, this case fell into "proves nothing" and landed among the
                    // stored files without significance (measured 07.12.2026: four cases with
                    // t = 0.00 and 0 moved lines). The reason begins with "no proven gain" so that
                    // the existing rule from DL-21 applies: the file IS the good version.
```
Zeile 424 (vor dem Entfernen):

```text
                    // DL-19: the text reference is THERE and it proves NOTHING. That means the candidate
                    // is not evidenced for this file, and the audio may not outvote that.
                    // Operator decision 06.12.2026, verbatim: "textfit with t greater 3. Audio
                    // only when no text track is there for the alignment."
```
Zeile 523 (vor dem Entfernen):

```text
    // DL-19 (operator instruction 06.12.2026, verbatim: "threshold on the audio route too"): the gain threshold applies
    // to BOTH measurement routes. It was missing on the audio route, and so on 06.12.2026 in prod a
    // shift of −20.00 s got through (t = +12.90, fit 0.4875 → 0.5701) — the search limit itself,
    // carried by 1203 lines. The text route would have rejected it. Measured the same way: a
    // shift above GainGateFromSec needs a gain of MinGainForLongShift.
    // UP-51: the residual alignment evidences its offset per window (t >= 2 over its own lines)
    // and by construction can only shift up to 2 s — the gain threshold of the WHOLE file would
    // always reject it, because an error over two minutes barely moves the episode's score.
```
Zeile 550 (vor dem Entfernen):

```text
    // LG-07 (operator order 09.10.2026): every NUMBER in this message is formatted with
    // InvariantCulture. The interpolated forms were not, so they followed the HOST culture
    // and the same line came out as "t = +8,62" on one day and "t = +8.62" on another —
    // measured in prod, log_20261008 (comma) against log_20261009 (dot), from unchanged
    // code. The operator parses these lines and the mixed form cost him a parser error, so
    // the decimals are an interface now, not decoration. Only the formatting changes; the
    // procedure that produces the numbers is untouched.
    // UP-51: a SINGLE segment names its own offset. Before, the offset of the
    // FIRST line stood here — in the residual alignment that is the 0 before the corrected section, and the message
    // read "corrected constant +0.00s, 39 cue(s) moved" next to a real second.
```
Zeile 745 (vor dem Entfernen):

```text
        // The fitted shift is applied as measured; a cue that would land below zero is
        // clamped to zero (operator order 07.10.2026). Clamping changes that one cue's
        // relation to its neighbour, which is the accepted price of not refusing a whole
        // file over a leading title card.
```
Zeile 813 (vor dem Entfernen):

```text
        // The shift is applied as measured; a cue that would land below zero is clamped to
        // zero (operator order 07.10.2026).
```

## Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs

Zeile 958 (vor dem Entfernen):

```text
        // SR-21 (operator instruction 30.11.2026: "When too uploaded must also for os an uploaded
        // mark in so that next time it does not do the same"): the fourth source gets its
        // mark like the three legacy sources — the store keeps marks per SOURCE (`MarkSources`), the mark
        // itself is source-independent. Before, nobody wrote it, because the legacy schema had only three
        // columns: a subtitle submitted to opensubtitles.com stayed open for the next run and
        // went out again.
```
Zeile 1456 (vor dem Entfernen):

```text
        // TM-13 (operator instruction 15.11.2026: "Origin subdl: never back to subdl, never to tvst"):
        // a known FIND is not uploaded anywhere — neither back to its own source nor to the other. For
        // EVERY source this track is thereby done; otherwise the seeder would put it up again in every run
        // and the pipeline could never get rid of its verdict. Cost: one row access (sidecar by hash).
```
Zeile 1465 (vor dem Entfernen):

```text
        // ST-40 (operator decision 24.11.2026: "Code: an mst rejection … closes the track permanently"):
        // the remembered NO of a source (TM-19) closes the track for EXACTLY this source. Until now only
        // the sending wrote it — the rejection prevented the second call, but the track stayed open:
        // every file reported "14 of 37 track(s) open" and was extracted again in EVERY run and read out
        // in an ffmpeg pass (measured 24.11.2026 on "Resident.Evil.2026": 06:30, 08:12, 09:04, 09:52
        // with 37 tracks each, 112 DUE rows, 0 uploads). The other source stays open — the no applies
        // only to the one that said it.
```
Zeile 1495 (vor dem Entfernen):

```text
        // UP-40 (operator decision 29.12.2026: "A closed title lock must close every position for this source"):
        // the title lock (TM-18/ST-46) and the spent no-id ladder (TM-19) close the whole film or show
        // for this source, no matter which track is asked. This catches the chain where a sidecar refusal
        // was stored under the loose position (subPos=-1) while the head asks the embedded position:
        // the title lock is the same for both, so the position is terminal without touching the key path.
```
Zeile 1621 (vor dem Entfernen):

```text
        // TM-14 (operator requirement 15.11.2026: "Before we upload wrong languages, we upload
        // nothing"): a source without an UPLOAD path never holds anything. Without this row it would fall
        // into the SubDL branch below and report its marks as its own — "this source already has it" for a
        // path that does not exist.
```
Zeile 1680 (vor dem Entfernen):

```text
        // UP-42 (operator 19.12.2026: "adapt the old working state again"):
        // read the same receipt as a PAIR too — medium, language, variant, source. That is the rule
        // from before schema 20; without it the run writes the marker at the pair and the skip question
        // does not see it, so the same subtitle would go out again on the next run.
```
Zeile 2277 (vor dem Entfernen):

```text
        // SR-40 (operator announcement 30.11.2026: "And please check that the download marks are
        // written for ss as well"): the fifth source wrote NO mark AT ALL until now — WriteTrackMark exits when
        // timestamp, fetch and submission identifier are all empty (measured in the source code, not in the run), and
        // ss had none of the three. Effect: the same subtitle was fetched again on the next run.
```
Zeile 2872 (vor dem Entfernen):

```text
    // SR-28 (operator decision 03.12.2026): THE CLEANUP STOOD HERE.
```
Zeile 2959 (vor dem Entfernen):

```text
        // SR-28 (operator decision 03.12.2026): THE NOTE LEADS, and it carries the version.
        // If a verdict exists for this source and the season has changed since, the
        // verdict no longer applies for THIS run — the season is open again. Unknown (empty) does
        // not mean "different": a row from before the column keeps blocking, otherwise a
        // migration would upload every season of the library again.
```
Zeile 3753 (vor dem Entfernen):

```text
        // ST-43 (operator instruction 24.11.2026 "All 4"): the THIRD key. Sidecars carry
        // their own path, and it begins with the directory + file stem of the media file
        // ("<Folder>/<Stem>.<language>.<nn>.srt"). If a row lies under an identifier that has no
        // file row any more (file repacked, re-read), this comparison catches it —
        // without it the run stopped at 0 rows, although the .srt lay beside the file.
```
Zeile 4392 (vor dem Entfernen):

```text
        // UP-40 (operator instruction 17.11.2026: "It must be duplicate to the same source. It should
        // be uploaded to tvst even if it already exists at subdl."): a content verdict closes the
        // pair only when the text must go up NOWHERE any more — that is, only with a known origin (it was
        // downloaded, TM-12). If the origin is unknown, "present again in this file" is no
        // duplicate for a source but a candidate: the pair stays open and the chain gets it.
```

## Jellyfin.Plugin.SubdlSync/Registry/DownloadSearchTracker.cs

Zeile 347 (vor dem Entfernen):

```text
        // RS-19 (operator decision 09.12.2026: "Do we still need the collective note?" — "Yes", it
        // is to go): NO collective note is written here any more. What was asked stands in the
        // source notes (LastSearchPerSource); this call only clears the empty marker —
        // a hit means the next question no longer needs the long cadence.
```

## Jellyfin.Plugin.SubdlSync/Registry/OshashCache.cs

Zeile 69 (vor dem Entfernen):

```text
        // UP-05 (operator order 02.11.2026): one line per file, not one per stream. A single
        // episode was logged 215 times in one cycle — the run looked like it was doing nothing but
        // looking things up.
```
Zeile 133 (vor dem Entfernen):

```text
            // LG-09: until now the cleanup only reported through its return value what it had done — and the
            // caller writes that number into a line that is easily overlooked. Now the debug log says
            // why NOTHING happened: without a root there would be nothing to check, and a silent null
            // looks like an empty cache (operator 14.12.2026: "Why is the oshash cache empty?").
```

## Jellyfin.Plugin.SubdlSync/Registry/QaFailTracker.cs

Zeile 63 (vor dem Entfernen):

```text
        // The language comparison runs in LINQ-to-objects, NOT pushed down as SQL.
        // No provider can translate string.Equals(..., StringComparison.OrdinalIgnoreCase) and
        // emitted `(($.ItemId = @p0) AND (( = $.Language) = true))`, which failed the entire
        // ST-15: no construct the database cannot translate may cross into a query.
        // download cycle with "Invalid BsonExpression when converted from Linq expression".
        // Same pattern as ContentHashRegistry.GetRejectedCandidates; the ItemId index still
        // does the heavy lifting.
        // DL-16 (operator order 09.11.2026): a reported candidate is SPENT. Once a defect is on
        // file with SubDL there is nothing left to learn from the same package, and every further
        // fetch costs a quota unit — so a row blocks as soon as it carries a report. An "empty"
        // row without a report still blocks nothing: that is the case where the switch was off,
        // and a single hiccup must not burn a candidate for good.
```

## Jellyfin.Plugin.SubdlSync/Registry/SidecarNaming.cs

Zeile 194 (vor dem Entfernen):

```text
        // DL-20 (operator order 08.10.2026): the slot is ALWAYS written and always two digits.
        // The number is not decoration — it is the ONLY ordering signal Jellyfin has. It lists the
        // external tracks in the order the file names sort, so a one-digit slot puts "en.10.srt"
        // before "en.2.srt" while a bare "en.srt" sorts AFTER "en.99.srt" ('s' from ".srt" > '9').
        // Measured on prod 08.10.2026 (BCS S01E05, six sidecars): the menu offered "99 – German"
        // ABOVE "German", i.e. exactly inverted — the kept originals were listed before the
        // corrected files instead of after them. Two digits keep the alphabet and the numbers in
        // the same run: "<base>.<lang>.01.srt" … ".99.srt", corrected slots first (1…49), the
        // reserved originals after them (51…99), exactly as DL-20 intends.
```
Zeile 506 (vor dem Entfernen):

```text
                // Operator order 28.11.2026 ("takes the jf from ass to sub"): Jellyfin reads external
                // subtitles in more than one container, so a language that exists only as `.ass`
                // (or `.ssa`/`.vtt`/`.sub`) IS present. Listing only `*.srt` made such a language
                // look absent and the download fetched it a second time — the exact duplicate the
                // coverage reader exists to prevent. The writer still writes `.srt` only; this is a
                // READER widening, nothing else.
```

## Jellyfin.Plugin.SubdlSync/Registry/SubtitleCoverage.cs

Zeile 129 (vor dem Entfernen):

```text
        // DL-21 (operator order 09.11.2026: "ok is only once a version exists that passed the
        // significance … of course only if auto sync is on. If off we can close
        // with the first 51 download"): while the audio fit is ON, a file from the
        //    reserved ORIGINAL block (51–99) is NOT evidence. An original is the untouched download kept beside a correction — it exists
        //    because the alignment was refused, so counting it would report a language as covered
        //    by the very file that proved it wrong. The pair stays open and a later candidate gets
        //    its chance; the original keeps sitting there as the fallback it is. Names without a
        //    slot (written before DL-20) are not in either block and still count.
        // ST-08: the caller can read the name list ONCE per item and pass it in here;
        // then the directory listing drops away. During a run it is even switched off entirely
        // (`listDirectory: false`) — the seeder wrote those rows seconds earlier.
```

## Jellyfin.Plugin.SubdlSync/Registry/WorkerOffState.cs

Zeile 66 (vor dem Entfernen):

```text
            // UP-27 (operator decision 02.11.2026): the postprocessing has no cadence of its own any
            // more — it is armed by every finished upload run. It is therefore exactly as far "off" as
            // the upload direction is: no uploads means nothing to resolve.
            // CF-23: "is the upload off" is the question about the switch of the MAIN SEARCH — it is
            // chosen by its capability (IsMainSearch), not by its name.
```
Zeile 106 (vor dem Entfernen):

```text
        // LG-17 (operator order 19.10.2026): a direction that CAN run but whose refetch rhythm stands on
        // Manual does not cycle on its own — the pipeline only runs when someone presses the button. That is
        // "manual", not "off": the task would start. Only Manual counts (and the legacy Never, which is read
        // as Manual); OnArrival is a different statement — arrivals do start it, so it is not manual.
```

## Jellyfin.Plugin.SubdlSync/Registry/WorkerRunRegistry.cs

Zeile 308 (vor dem Entfernen):

```text
            // LG-15 (operator finding 15.12.2026: "The run end state still is not
            // persisted in a way that it survives the restart"): WITHOUT this call the cleanup stayed
            // in the context. `Upsert` only notes an intent to write (RequestSave); if the
            // process dies before another path saves, the file still says "run" with an empty
            // end — and the next start finds the same corpse again. Proven on 15.12.2026 on
            // jf-test: at 03:51 and 04:12 the start reported "closed 1 worker row(s)", the file
            // afterwards showed `Outcome='run'`, `Ended=NULL`, and the run had long been over at 03:17.
```
Zeile 446 (vor dem Entfernen):

```text
        // GREEN: the work ran, and the row states ITS OWN result. Operator order 08.10.2026:
        // "every worker reports only itself". The green fallback used to hand the SEEDER's string
        // to EVERY direction row, so `Seeder` and `Upload` carried the identical sentence on the live
        // endpoint while the upload row never said what the upload did — measured on prod, two rows,
        // one string. The seeder's numbers belong on the seeder's row and nowhere else.
```

## Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeDatabaseRefreshTask.cs

Zeile 110 (vor dem Entfernen):

```text
        // SR-28 (operator instruction 03.12.2026: "Include the database in the database reset and refresh"):
        // the report database is maintained here, because this task also runs when
        // no download takes place — retention time 65 days for every state, done or not.
```
Zeile 160 (vor dem Entfernen):

```text
            // DL-19 (operator order 06.12.2026, verbatim: "Additionally clean up for all caches in
            // the db refresh. Audio cache in the db refresh"): every store previously cleaned up only ON
            // WRITE. A store that sees nothing new for a long time therefore kept its old entries
            // indefinitely — the refresh also runs when nothing is fetched, and now cleans
            // every store by its own rules: envelopes (3 days / 128 MB), archive and
            // extraction tracks (15 days / 256 MB), TMDB facts and raw answers (TM-20).
```
Zeile 266 (vor dem Entfernen):

```text
                // ---- Phase 1b (operator order 08.10.2026: "Alleinige Aufgabe database refresh") ----
                // Media rows whose FILE is gone while the Jellyfin item is still there. This is the
                // case the pipelines' file-missing give-up (QA-03) used to clean up after three failed
                // runs; that mechanism is gone, so the refresh owns it now — and owns it better: it is
                // keyed on the PATH, not on an item id, so it also reaches rows whose item is fine.
```
Zeile 306 (vor dem Entfernen):

```text
                // ---- Phase 3: oshash cache paths ----
                // LG-09 (operator 14.12.2026: "Debug level please"): the cleaner ran without a logger and
                // therefore stayed silent about its inventory — 1,691 records were there, the log said nothing.
```
Zeile 312 (vor dem Entfernen):

```text
                // SR-28 (operator decision 03.12.2026): the cleaner of the pack rows is gone.
                // It inferred non-existence from a missing container id and took
                // verdict and proof of real packs with it; the gate now compares the version of the season
                // and resets the source note instead of deleting it. Nothing remains here.
```
Zeile 783 (vor dem Entfernen):

```text
            // DL-21 (operator order 08.10.2026): the QA retry limit is the FIT's budget and no longer
            // makes a pair actionless. The filter that used to sit here called an item "not missing
            // work" once its candidates had been gate-rejected enough times — a give-up the operator
            // removed, and the reason a file with only badly ripped candidates was never searched
            // again. Every open pair is actionable now.
```

## Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeDownloadTask.cs

Zeile 102 (vor dem Entfernen):

```text
        // Operator order 08.10.2026: this task WAITS for a cycle whose seed may run for minutes, so
        // marking its direction running here lit a lamp for work that had not started — measured on
        // prod, the Seeder scanned while Download and Upload were both already blue. The direction
        // marks itself when its own run begins (ScribeEventDispatcher.MarkDirectionRunning); this
        // task only records the outcome it waited for.
```
Zeile 113 (vor dem Entfernen):

```text
            // LG-16 (operator decision 20.10.2026: "We have no disabled in the traffic light").
            // The lamps know run/ok/fail/cancel/skip/defer — a disabled direction rendered as a
            // grey "skip", which reads like a run that skipped something. Nothing ran, so nothing
            // is claimed: the log carries the line, the row stays as it is.
```
Zeile 121 (vor dem Entfernen):

```text
        // RS-22 was dropped on 30.11.2026 (operator decision: "Then the feature goes away with it").
        // The anchor stepped back as long as a restart fire was pending for this direction — measured
        // on 03.12.2026 five times, every time for an appointment a good 20 hours in the future. The
        // step-back saved nothing: an exhausted source switches itself off within the run (RS-04,
        // SR-41, SR-24), the anchor then only asks the remaining engines. In return the library keeps
        // running. SR-24: a fire brings its scope along (only the exhausted engines) and is picked up
        // here once.
```
Zeile 154 (vor dem Entfernen):

```text
            // The cycle's real end. A false return means the wait cap expired while the cycle was
            // still working — the seeder, not this task, is the honest status source then. This task
            // does no work of its own: it starts the cycle and waits.
            // UP-33 (operator order 06.12.2026: "the bar, run the correct percentage ... as a ratio of the
            // total queue"): this task does no work of its own — it waits for the cycle. So that the
            // bar in Jellyfin's task list moves anyway, the waiting side reports the live state of the
            // direction every three seconds. Before that the bar stayed without a value, because the dispatcher
            // gave its progress to a progress object without a receiver.
```
Zeile 186 (vor dem Entfernen):

```text
            // Operator order 08.10.2026: the direction writes its OWN row (start to finish) when its
            // run begins, so this task must not repaint it with a cycle-level summary — that summary
            // is what made every direction row carry the seeder's sentence. It writes only for a
            // direction whose run never began (empty queue, lock busy), where the row would otherwise
            // keep a stale outcome.
```
Zeile 196 (vor dem Entfernen):

```text
            // LG-16 (operator decision 20.10.2026): a download held back by a spent allowance ran
            // nothing, so it gets no row at all — least of all one carrying the seeder's sentence.
```
Zeile 246 (vor dem Entfernen):

```text
            //  (operator 14.12.2026: "Yes. Like upload please"): the same assurance the
            // upload got with CF-18. If this task ends while its row still says
            // "run", it is closed here with the result of the run. Measured on
            // 13.12.2026: the download finished cleanly at 22:32:07 ("download: finished — lock
            // released"), but the traffic light showed "failed" with "the row was still open at the next
            // start — no end was recorded", because nobody had written the end to THIS row.
```

## Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeEventDispatcher.cs

Zeile 76 (vor dem Entfernen):

```text
    // UP-29 (operator order 05.11.2026): a seed that meets a running library scan waits instead of
    // scanning. One-shot timer — a second trigger simply moves the retry further out.
```
Zeile 535 (vor dem Entfernen):

```text
        // SR-24 (operator instruction 02.12.2026: "They simply run when the lock is free, otherwise delayed by
        // job spacing"): the follow-up waits JobSpacingMinutes, not 90 seconds — the same spacing that
        // every other deferred run gets.
```
Zeile 762 (vor dem Entfernen):

```text
        // Operator order 08.10.2026 ("seeder gets blue only, download only download, upload only
        // upload — as it is successive"): the rows are NOT marked running here any more. This call
        // sat at the CYCLE's start, so both directions lit blue while the seeder was still scanning —
        // measured on prod, Seeder 19:12:52 and Upload 19:12:52 from one and the same cycle, two lit
        // lamps for one worker. Each direction now marks itself when its own run begins.
        // SR-24: the arrival run announces itself — the coordinator leaves a placed fire standing.
```
Zeile 817 (vor dem Entfernen):

```text
        // DL-07 (operator order 08.10.2026): "Api limit or download limit full, downloader
        // does not even start." Asked ONCE per cycle, before the download seed, and only when the
        // cycle actually covers the download direction — a directed upload fire must not spend a
        // probe on a question it never asks. The answer is then consulted exactly where
        // `config.DownloadEnabled` is consulted, so a spent allowance behaves like the download
        // switch being off: no queue entries AND no run.
```
Zeile 877 (vor dem Entfernen):

```text
        // Operator order 08.10.2026 ("every worker only reports itself"): the seeder row
        // SUMS the cycle's legs. A Both cycle seeds the download leg and then the upload leg, and
        // the second write overwrote the first, so the download leg's numbers vanished from a row
        // that claims to summarise the cycle. Fresh per cycle, accumulated per leg.
```
Zeile 891 (vor dem Entfernen):

```text
        // UP-25 (operator order 02.11.2026): the cycle line says whether this cycle runs dry — the
        // log has to answer "was that a dry run?" the same way the workers line does.
```
Zeile 992 (vor dem Entfernen):

```text
        // TM-14 (operator order 15.11.2026, found on jf-test: a tvsubtitles-first cycle died on
        // "download limit spent (50/50)" although SubDL was never going to fetch that file). The counters
        // belong to the SubDL ACCOUNT, so they may only hold a cycle that is going to ask SubDL:
        //   - SubDL download switched off      → the counters say nothing about this cycle, no call at all
        //   - SubDL on but spent, tvst usable  → SubDL sits this cycle out, the other source runs
        //   - SubDL the only source            → the hold stands, exactly as before (DL-07)
```
Zeile 1009 (vor dem Entfernen):

```text
            // DL-06 (operator order 09.10.2026): a DRY RUN fetches no FILE, so the download counter
            // cannot stop it. Measured on the test server: the limit stood at 50/50 and the probe held
            // back the one run whose whole purpose is to report what WOULD happen — the operator's
            // dry-run test could not be started at all. The counter is still read and reported below
            // when the run is real, which is when a file fetch is actually at stake.
```
Zeile 1110 (vor dem Entfernen):

```text
        // UP-29 (operator finding 15.11.2026): the retry is a SCHEDULED FIRE, not a timer.
        // What stood here was an in-process timer that re-ran the ARRIVAL cycle: with no arrivals it
        // did nothing (measured 15.11.2026: deferred 03:38:10 → timer fired 03:53:10 → cycle start
        // "event", "no arrivals collected — no run", the download task still on its 03:38 run while
        // the scan was long done). The fire keeps the direction, shows up in the status line and
        // survives a restart; the timer did none of the three, because GetPendingFires only knows
        // the coordinator's own fires and a Timer is disposed with the process.
```
Zeile 1152 (vor dem Entfernen):

```text
        // DL-07 (operator order 08.10.2026): the download switch and a spent allowance are the
        // SAME kind of gate here — both mean "this direction does no work this cycle": no queue
        // fill, no run, items stay due, and the direction still writes its own row.
```
Zeile 1347 (vor dem Entfernen):

```text
        // DL-22 (operator finding 09.10.2026, live on the test bench): this row claimed work the
        // run had not done. Measured: a download DRY RUN stored "20 downloaded, 22 unavailable,
        // 1 skipped" while carrying DryRun=1, and the run's own log line for the same run said
        // "20 would have saved". The log had the label right since LG-04; the row did not, because
        // this method takes the summaries but never the mode - so the dry run's hypothetical count
        // was printed as a claim. The row is what the operator reads on the page, which makes it
        // the worse half of the two.
```
Zeile 1384 (vor dem Entfernen):

```text
            // Operator finding 08.10.2026, live on prod: a run that EXAMINED five items and refused
            // every one of them ("no-imdb/no-season-ep") read as "nothing to do". A row that hides the
            // work it did is worse than a short one — the operator reads the row to know whether the
            // worker looked at anything.
```
Zeile 1499 (vor dem Entfernen):

```text
            // DL-22 (operator finding 09.10.2026): "traffic light auto sync should jump to run". The
            // alignment's row is opened HERE, at this run's edge, and NOT in RecordAutoSyncRow.
            // Measured: Start() and all five Finish() calls sat in one SYNCHRONOUS block that runs
            // only once the download summary exists, so the row was opened and closed in the same
            // instant — the GUI polls every 10 s and could never see it blue. A worker that can never
            // be seen running cannot be watched, which is the one thing the row exists for (DL-25).
            // : the Auto-Sync row is no longer opened here. It belongs to the call
            // itself (DownloadPipeline.SyncMeasuredAsync) — "run" applies exactly for the duration of the measurement.
```
Zeile 1508 (vor dem Entfernen):

```text
            // UP-33: the progress measures against the queue of THIS run. `filter` is exactly the
            // set that the run works through now: only entries in state Queued AND — for an
            // arrival run — only the delivered identifiers. UP-34 (operator finding 06.12.2026:
            // "Why does it show 1400 total on the on arrival download and not just the 8 actually?"):
            // here stood `queue.Count` — that is the whole direction directory including long-finished
            // and foreign entries, which is why an arrival run over eight episodes showed "1,400".
```
Zeile 1538 (vor dem Entfernen):

```text
            // DL-25 (operator order 08.10.2026): the auto-sync's own worker row, written here because
            // this is the only place that HOLDS the download run's summary — the waiting download task
            // never sees it. Its light answers the question the Download row cannot: did the alignment
            // work? Colour rule LG-17, and a dry run reports grey/`skipped` because a dry run aligns
            // nothing (LG-04: a dry run contributes nothing to the statistics).
```
Zeile 1544 (vor dem Entfernen):

```text
            // Operator order 08.10.2026 ("every worker only reports itself"): this direction's row
            // states what THIS direction did, built from the run summary only this method holds —
            // the waiting task never sees it and had to borrow the seeder's sentence instead.
            // Deliberately BEFORE CleanupDirectionQueue: that call overwrites both fields when the run
            // was quota-stopped, and a quota stop is this direction's own stronger fate.
            // DL-22: the mode is read HERE, ahead of the row's own write, and passed in - the
            // label cannot be derived inside DescribeDirectionRun (it takes no configuration) and a
            // caller left on the old two-argument form would compile and print the old claim.
            // The same expression CleanupDirectionQueue uses for its own dry-run guard.
```
Zeile 1646 (vor dem Entfernen):

```text
            // UP-34 (operator order 05.11.2026, "behaviour should be as before"): an arrival run is
            // recognised by its SCOPE, not by a literal. The flag had been hardcoded to false since the
            // scoping moved to QueueFilter, so both arrival exemptions — no waiting out the daily limit
            // (RS-10/section 4) — never applied: an arrival run that hit a 429 waited like a scheduled
            // one and held the run lock while doing it.
```
Zeile 1652 (vor dem Entfernen):

```text
            // UP-20 (operator order 02.11.2026): the fill-only way — a pack built from subtitles that
            // are already uploaded — belongs to the full-coverage runs (refetch cycle, manual button).
            // An arrival run carries only the arrivals it was started for and stays with singles.
```
Zeile 1960 (vor dem Entfernen):

```text
        // LG-15 (operator instruction 01.12.2026: "when download goes to stop it is not defer"): A
        // stop is a stop. If an exhausted quota AND the stop button stood in the same round,
        // the quota branch wrote "deferred — rescheduled" over the "user stop". The
        // stop is recognised by the MARKER (LG-15): a restart sets StopRequested too and is no stop.
```
Zeile 2061 (vor dem Entfernen):

```text
                // UP-25 (defect fixed 02.10.2026): this is where the real damage happened. A dry run
                // reports ItemOutcome.Done for items it only DESCRIBED (it sets `savedAny = true` and
                // counts a "would have saved"), and this handler marked them `Done` immediately —
                // live, not at cleanup. CleanupDirectionQueue then deleted them from
                // `cycle-queues.json`. So one dry run emptied the queue of every item it reported,
                // and the next real run had nothing to work: the report-only mode consumed the work
                // it was describing. UP-25: "what a dry run leaves behind must not change what a
                // later run finds."
                // DL-06 (operator order 09.10.2026): this line used to read `_upInFlightDryRun` —
                // the UPLOAD dry-run flag. On a download run that flag is false, so the guard never
                // fired and the DOWNLOAD dry run marked every item it had only DESCRIBED as `Done`.
                // Measured on the test bench: a download dry run wrote 7 `Done` rows, exactly the 7
                // items it had printed a DRY-RUN line for, and the next real run skipped them — the
                // report-only mode consumed the work it was describing. That is the same UP-25 defect
                // the sibling upload branch had already been fixed for, which is why only one half
                // was repaired: an asymmetry that reads as correct on either side alone.
```
Zeile 2174 (vor dem Entfernen):

```text
    // DL-07 (operator order 08.10.2026): "API limit or download limit full, downloader does not
    // start at all." The reason the download direction may not be filled/run this cycle, or null
    // when it may. Read once per cycle before the download seed and consulted exactly where
    // `config.DownloadEnabled` is consulted, so a spent allowance acts like the download switch
    // being off rather than like a decision the seeder makes.
```
Zeile 2181 (vor dem Entfernen):

```text
    // LG-16 (operator decision 20.10.2026): "If nothing runs there is no status." A download
    // direction held back by a spent allowance runs NOTHING — no seed, no fetch, no queue work —
    // so it must not write a worker row either. The row used to be written with the cycle's
    // timestamp and the word "defer", which read as "a download run happened at 20:41 and was
    // deferred", while the statistics stayed at zero. The hold is logged; the row is left alone.
```
Zeile 2196 (vor dem Entfernen):

```text
    // LG-16 (operator order 12.12.2026: "then no 'still running' line can remain standing for hours
    // "): which direction row did THIS run open? Until now FinishDirectionRow closed
    // only when an outcome or a detail was present — a run that ended normally but set no sentence
    // left its row on "run" until the next process start entered it as a failure.
    // Measured on prod: start 20:08:52, closed only at 05:29 on restart, although the
    // run ended at 20:16 with "upload: finished". Whoever opens the row also closes it.
```
Zeile 2449 (vor dem Entfernen):

```text
        // A DISABLED direction is not a green one. The arrival path leaves a switched-off direction
        // untouched — it has nothing to report — so DescribeCycle would fall through to `ok` and paint
        // "nothing happened here" as "this ran fine". The scheduled task records `skipped`/"disabled"
        // for exactly that case; the arrival path has to say the same thing.
        // Operator order 08.10.2026: a direction that RAN writes its own row, start to finish, and
        // this cycle-level write must leave it alone. What is left here is the case the direction
        // cannot report itself: its run never began (switched off, or nothing queued), where the row
        // would otherwise keep a stale outcome from a previous cycle.
        // LG-16 (operator decision 20.10.2026): nothing ran, so there is no status. Both blocks
        // below used to write a direction row for a direction that did NOTHING this cycle — the
        // switch being off ("skipped/disabled", which the lamps render as a grey "skip"), or a run
        // that never began, where DescribeCycle fell back to the SEEDER's sentence. A direction row
        // is now written by exactly one thing: its own run, when it begins. The cycle still says in
        // the log what it did not do, which is where a missing row has an explanation.
```
Zeile 2642 (vor dem Entfernen):

```text
            // UP-29 (operator order 05.11.2026): "defer 15 min (from GUI) when the seeder meets a
            // running library scan" — waited in job-spacing steps, the setting that already
            // exists. The deferral happens BEFORE the scan and returns without touching the queues, the
            // scan stamps or the during-cycle list: the arrival stays remembered, the retry finds the
            // finished scan.
```

## Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribePostprocessTask.cs

Zeile 64 (vor dem Entfernen):

```text
        // UP-27 (operator order 08.10.2026: "Only bind the automatic runs from postprocessing to the
        // upload, a manual one is always allowed"): there is deliberately NO UploadEnabled gate here any
        // more. The dashboard's own run button reaches the work through THIS task, so a refusal here
        // would inhibit a manual run — exactly what the order forbids. The binding lives in ONE place
        // now, the scheduler's anchor, which is the automatic path.
```

## Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSchedulerCoordinator.cs

Zeile 144 (vor dem Entfernen):

```text
    // UP-29 (operator finding 15.11.2026, "a defer by 15 min shows up nowhere, instead the defer goes
    // to the old anchor"): every pending fire carries WHY it waits. Until now the moment and the
    // reason were read from two different places — the moment from the fire, the reason from the
    // worker row — so a fresh deferral was printed with the PREVIOUS run's cause (live 15.11.2026
    // 03:49: fire at 04:24 for a quota reset, while the real wait was the library scan that had
    // just deferred the seed by 15 min).
```
Zeile 157 (vor dem Entfernen):

```text
    // SR-24 (operator decision 30.11.2026: "Then the function goes with it" + earlier "only those
    // engines that ran into the quota refire"): the fire remembers WHICH sources requested it.
    // The set travels with the due time, so that a run asks only those engines when it fires — the
    // others have missed nothing in the meantime. Empty means "no restriction" (all engines);
    // that is the normal case (anchor, arrival, manual run, deferral).
```
Zeile 165 (vor dem Entfernen):

```text
    // SR-24 (operator instruction 04.12.2026: "Introduce a separate recovery fire for the hourly limit
    // of subsource. Moment is the hour after next plus 5 min plus 35 min. So ss hourly exhausted at
    // 13:22 -> recovery between 15:05 and 15:35"): there are TWO fire pools per direction.
```
Zeile 205 (vor dem Entfernen):

```text
    // RS-15 (operator finding 29.12.2026): the recovery-fire fields are read, written and persisted
    // from the API thread (Stop), the scheduler tick and pipeline threads. One lock keeps the in-memory
    // state and the file in step: PersistRecoveryFires builds the snapshot and writes it inside the lock.
```
Zeile 222 (vor dem Entfernen):

```text
    // UP-27 (operator decision 02.11.2026): there is no fixed anchor and no marker any more. The
    // postprocessing is ARMED — one timestamp, overwritten by every finished upload run ("the last
    // order wins"). MinValue means nothing is armed, i.e. no upload run is waiting to be resolved.
```
Zeile 231 (vor dem Entfernen):

```text
    // UP-29 (operator order 15.11.2026, "that should have been the case long ago"): every slot's pending moment
    // carries its own reason token, not just the two direction fires. Without it the status line paired
    // a fresh attempt with the PREVIOUS run's cause — the defect the download deferral showed live on
    // 15.11.2026 ("a defer by 15 min shows up nowhere, instead the defer goes to the old anchor").
    // Tokens only: the state file splits on ',' and ':'.
```
Zeile 401 (vor dem Entfernen):

```text
        // LG-16 (operator order 19.10.2026, "A. For upload and download"): the lamp must stop claiming a
        // deferral it no longer has. Until now a stop only cleared the fire, so the row kept reading
        // "defer" (live 19.10.2026 01:34: the fire was cancelled and the download row still said defer,
        // detail "download limit spent (50/50)" from the evening before). The row now carries the
        // cancellation: word "cancel", the moment it happened, and why. A stop is NOT a run, so it has a
        // moment and no beginning/end — MarkCancelled stamps BOTH with now. Finish() would keep the old
        // start (that is its job for real runs), and the display reads Started, so the cancellation would
        // wear the previous run's date — exactly what happened on the test bench on 19.10.2026.
```
Zeile 662 (vor dem Entfernen):

```text
        // UP-27 (operator order 02.11.2026, "0 inactive"): a zero delay disables the postprocessing —
        // no order is armed at all, and an order that is still open is cancelled.
```
Zeile 1054 (vor dem Entfernen):

```text
        // UP-32 (operator finding 06.12.2026, verbatim: "The defer fire is still reported twice in the
        // worker status line"): the reason names only the CAUSE. When the next attempt
        // rises, the line says so itself at its end ("— next attempt …"); a "— rescheduled" or
        // "retry in N min" in the reason was the second announcement of the same due time.
```
Zeile 1084 (vor dem Entfernen):

```text
        // SR-24: a direction can now carry TWO fires (day and hour). To the outside the
        // earlier due time counts — that is the next run the operator must see.
```
Zeile 1739 (vor dem Entfernen):

```text
                // SR-24 (operator instruction 04.12.2026): the reported deadline goes BARE into the vote.
                // The winner is the maximum of all deadlines reported up to here; ONLY then comes ONE
                // roll of 30..240 minutes.
```
Zeile 2305 (vor dem Entfernen):

```text
        // The "no scheduled refetch fires" decision for OnArrival/Manual is applied
        // AFTER the three independent anchor jobs below, NOT here. Those jobs — refresh,
        // OSHash refresh and upload postprocessing — each have their OWN setting and
        // their own diced anchor, and are documented as independent of the pipeline.
        // Gating them on RefetchInterval silenced all three: with RefetchInterval=Manual
        // the tick returned before reaching them, so not one anchor-driven run ever
        // happened (measured 26.09.2026 over every log: 0 "Database refresh fire at", 0
        // "OSHash-refresh fire at", 0 "Postprocessing fire at" — the only runs were
        // manual API triggers and one lock-recovery start).
        // SR-38 (operator order 25.12.2026: "I would like the API ping at reset time plus 5
        // plus 20 minutes, when wyzie is configured", corrected the same night: "plus 5 plus 10
        // minutes and, as a fallback, still at run... please only trigger if required. That means: do
        // not trigger when quota is still free."): the day counter of wyzie.io rolls over on the next
        // BILLED request, not on the clock — until here the bar kept the old day until a run happened.
        // One probe request 5..10 minutes after the reset settles that, and only when one is OWED: with
        // a balance above zero the engine decides "Frei" and nothing goes out. The marker file in the
        // plugin's data folder keeps it at ONE per day, so neither a restart nor this tick repeats it.
```
Zeile 2445 (vor dem Entfernen):

```text
        // UP-27 (operator decision 02.11.2026): the fixed postprocessing anchor is GONE — no interval,
        // no diced day+time, no minimum spacing. One armed moment decides, and every finished upload run
        // re-arms it ("the last order wins"). Upload switched off means nothing is armed at all: the
        // postprocessing resolves rejected uploads, work that only exists while the direction is on
        // (UP-27).
```
Zeile 2522 (vor dem Entfernen):

```text
            // SR-11 (operator order 21.11.2026, "Refetch counts the postprocessing too"): a pending
            // or running upload postprocessing holds the refetch back like a held run lock — same deferral,
            // same deadline, same 16× budget, and the marker is NOT consumed, so the slot is picked up once
            // the postprocessing is done. It sits BEFORE the lock test on purpose: while the postprocessing
            // runs it is the lock holder, and "run holds the lock" then named the wrong cause.
```

## Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs

Zeile 397 (vor dem Entfernen):

```text
                // ST-08 (operator decision 15.12.2026: "The jf database is there for that"): no
                // File.Exists on the media file. Whether the item exists is
                // stated by Jellyfin — the second opinion from disk was a panic brake against
                // a window in which the database lags behind anyway, and cost
                // 2,748 stats per run.
```
Zeile 436 (vor dem Entfernen):

```text
                // CF-25: the pass reports two numbers; the rename count is what the statistics line
                // shows. `Rows` is not counted there — registry rows are bookkeeping, not work the
                // operator asked about.
```
Zeile 470 (vor dem Entfernen):

```text
                // 12.09.2026 (user decision): the seeder only queues ACTUAL todo —
                // items the pipelines would skip locally (settled uploads, refetch
                // gap, nothing-missing downloads, QA-exhausted) never enter the
                // queue. Defense in depth stays: the pipelines keep their checks.
                // 13.09.2026 (user decision): a directed cycle seeds ONLY its
                // direction — an upload-button fire must not fill the download
                // queue (and vice versa).
                // DL-07 (operator order 08.10.2026): the download queue fills exactly like the
                // download switch allows it. `downloadAllowed` is that same kind of flag — lowered
                // by the dispatcher when SubDL has no download allowance left — so a spent limit
                // keeps items out of the queue the way switching the direction off does.
                // TM-14: queuing asks the DIRECTION, not SubDL — otherwise a run fills with
                // SubDL and leaves tvst on an empty queue (measured 15.11.2026: "0 download queued"
                // although 27 episodes without ES subtitles were sitting there). `downloadAllowed` only says
                // whether the SubDL account may still; if another source is there, it does not stop queuing.
```
Zeile 529 (vor dem Entfernen):

```text
                        // RT-10 (operator 16.12.2026: "It is a waste for a small
                        // task"): the scan built a NEW ContentHashRegistry per item — and every
                        // fresh access reads the file-hash table again. CF-20 had already stopped
                        // that for the source check but left the line before it in place;
                        // measured, the scan thus cost 604 s for 2,771 titles (218 ms per title, of which
                        // 489 s in the source check). Now ONE access applies per scan.
```
Zeile 603 (vor dem Entfernen):

```text
            // Operator order 08.10.2026: name ONLY the directions this scan covered. The scan is
            // gated to one direction and leaves the foreign queue structurally empty, so formatting
            // both counts unconditionally printed a hard `0` for the direction it was never asked
            // about — read as "nothing to do" when the truth is "not asked".
```
Zeile 863 (vor dem Entfernen):

```text
            // DL-21 (operator order 08.10.2026): the QA retry limit is the FIT's budget, so it no
            // longer drops a pair out of the open list. A pair whose candidates were all gate-rejected
            // stays open and is searched again — the burned-release memory (ST-12) keeps the run from
            // re-fetching the same discards, and the download budget (DL-01) bounds each run.
```
Zeile 1192 (vor dem Entfernen):

```text
            // LG-09: every silent exit names its reason. Without this line, "0 upload
            // queued" cannot be told from "nothing to check".
            // UP-49 (operator 27.12.2026: "A title where nothing is open should not appear in the seeder
            // at all — no line, no task"): the reason line is buffered while the sources are
            // asked. Only when THIS item really has work (at least one source answers yes) the reasons of
            // the other sources are printed. An item with nothing to do leaves no line at all.
```
Zeile 1261 (vor dem Entfernen):

```text
            // UP-36/UP-36 (operator decision 16.11.2026: "And the queue is only built from files
            // whose source stamp is not closed?"): the queue arises from the open stamp.
            // If the file is closed for this source — stamp present and track signature unchanged — it is
            // not even queued here: no entry, no extraction, no API call. Exactly
            // that makes the full pass cheap without needing a second (incremental) mode.
            // The signature counts PAIRS, not tracks (UP-36), and the question is the same
            // one the head of the run asks (IsCompleteFor).
            // UP-36/UP-36 (operator correction 17.11.2026): signature and stamp ask PER TRACK, not per
            // (language, HI) pair — the verdicts in the store hang on the position. The same signature as in the
            // head of the run, otherwise one writes what the other does not read (PositionSignatureOf).
```
Zeile 1284 (vor dem Entfernen):

```text
            // ============================================================
            // QA-13 (operator instruction 16.11.2026: "Check already in the seeder whether language / sub
            // is already marked as uploaded. If yes skip. Check for subdl and tvst,
            // each its own queue"): the SITE's language applies here already, not only in the
            // chain (there since QA-13). If the site carries NONE of the tagged languages of this file,
            // it can never get anything here — its mark stays empty forever, and the entry
            // stood in its queue in every run anyway (measured 16.11.: Cunk on Cinema
            // S01E01–E06, 6 entries, 22 languages each, 8 of them ID/HE/NO/TH/VI/HR/TL/ET, which tvst
            // does not carry — 156 self-echo lines, 0 real uploads).
            // Untagged tracks keep the entry open: their language is only known after
            // extraction, and nothing is guessed.
            // The rest of the check stays unchanged — the marks per source are still read by
            // ArePositionsTerminalFor/CountKnownPairsFor (TM-14).
            // ============================================================
            // CF-23: the check applies to every source that carries a CLOSED language list — the
            // source's language statement says so itself (SubDL carries none and stays open).
```
Zeile 1564 (vor dem Entfernen):

```text
            // CF-21 (operator order 25.12.2026): the switch does what its name says — with
            // "language codes added" on, the scan WRITES the detected codes into the container.
            // CF-21 had switched that write off on 13.12. and kept the detected language in the
            // store only; the switch then no longer added anything, while the statistics still
            // counted the file. The known cost is back: a tag write rewrites the file, changes its
            // hash and forces the registry rows to move with it (QA-02) — which is exactly what the
            // identity pair below handles.
```
Zeile 1885 (vor dem Entfernen):

```text
                    // LG-10 (user decision 07.10.2026): the gate is `Allocate missing language codes`,
                    // the SAME switch that governs the container write (QA-02). A rename allocates a
                    // missing language code too — it writes it into the NAME instead of the container —
                    // so two different switches for one act would let the operator ask for allocation
                    // and still be left with a library that reads as unlabelled. It used to hang off
                    // `UploadResolveUnd`, which is the UPLOADER's und-resolution switch on the Upload
                    // tab: that decides whether the upload direction looks at an untagged stream, and it
                    // was never the right owner of a seeder pass that serves BOTH directions. The
                    // container path never consulted it either — this makes the two halves agree.
```
Zeile 1926 (vor dem Entfernen):

```text
                // CF-21 (operator decision 13.12.2026, "leave renaming entirely"): the seeder
                // no longer touches any file. Up to here a loose <Film>.srt got a
                // language code written into its name after language detection — the same treatment of
                // a foreign file that CF-21 ended for the container. The detected
                // language sits in the store; the name stays as the operator created it.
```
Zeile 2035 (vor dem Entfernen):

```text
            // LG-07 (operator order 25.12.2026: "measurement lines for seeder up and download,
            // debug level in the plugin"): the phases alone could not answer where the time sat —
            // "sources 464 s" names a block, not a cause. This line counts what the store did in it.
            // Written with the [D] marker at INFORMATION, not at real debug level: Jellyfin filters
            // a LogDebug record before the sink, so the first version of this line reached no log on
            // production (measured 25.12.2026, 0 of 160,080 debug records written). The plugin's own
            // mode stays the switch — the line appears exactly when LogMode is Debug (ST-34).
```

## Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeUploadTask.cs

Zeile 86 (vor dem Entfernen):

```text
        // Operator order 08.10.2026: this task WAITS for a cycle whose seed may run for minutes, so
        // marking its direction running here lit a lamp for work that had not started — measured on
        // prod, the Seeder scanned while Download and Upload were both already blue. The direction
        // marks itself when its own run begins (ScribeEventDispatcher.MarkDirectionRunning); this
        // task only records the outcome it waited for.
```
Zeile 102 (vor dem Entfernen):

```text
        // RS-22 dropped (operator decision 30.11.2026, see ScribeDownloadTask): the anchor no longer
        // steps back while a firing is pending. SR-24: the scope of the firing is fetched —
        // on upload it serves the status line, no engine list is cut (the submission chooses
        // its source per subtitle).
```
Zeile 132 (vor dem Entfernen):

```text
            // The cycle's real end. A false return means the wait cap expired while the cycle was
            // still working — the seeder, not this task, is the honest status source then. This task
            // does no work of its own: it starts the cycle and waits.
            // UP-33 (operator order 06.12.2026: "the bar, run the correct percentage ... as a ratio of the
            // total queue"): this task does no work of its own - it waits for the cycle. So that the
            // bar in Jellyfin's task list still moves, the waiting task reports the live state of the
            // direction every three seconds. Previously the bar stayed without a value because the dispatcher gave its
            // progress to a progress object without a receiver.
```
Zeile 164 (vor dem Entfernen):

```text
            // Operator order 08.10.2026: the direction writes its OWN row (start to finish) when its
            // run begins, so this task must not repaint it with a cycle-level summary — that summary
            // is what made every direction row carry the seeder's sentence. It writes only for a
            // direction whose run never began (empty queue, lock busy), where the row would otherwise
            // keep a stale outcome.
```
Zeile 207 (vor dem Entfernen):

```text
            // CF-18 (operator 14.12.2026: "Now upload and download are broken"): the same assurance
            // for the upload row. If this task ends while its row still says "run", it is
            // closed with the result of the run — otherwise the next restart paints it red,
            // although the run did finish.
```

## Jellyfin.Plugin.SubdlSync/Sources/Addic7ed/Addic7edClient.cs

Zeile 212 (vor dem Entfernen):

```text
        // SR-37 (operator order 23.12.2026: "Can this be cached?"): the site's OWN number for
        // this name is remembered once — measured in one prod run: 43 requests of 10 to 38 s, all of
        // them the same series resolved again. Only a number the site really named is stored.
```
Zeile 338 (vor dem Entfernen):

```text
        // SR-37 (operator 23.12.2026: "Then improve Addic7ed"): the season table is a page about
        // the SERIES and the season, not about the file — measured the same day: 6.3 s for German and
        // 7.5 s for English, paid again for every single episode of that season. It therefore goes into
        // the answer shelf (one hour, as every other page answer), and an episode of the same season
        // reads it instead of asking again.
```

## Jellyfin.Plugin.SubdlSync/Sources/AuditedSourceEngine.cs

Zeile 202 (vor dem Entfernen):

```text
                // ST-35 (operator order 25.12.2026: "all active sources must drop out, so that the
                // whole run is ended. Otherwise the sources that still work keep running"): a client
                // timeout is no verdict about the text and no reason to end the run. The source goes out
                // for the REST of this run, every other source keeps sending, and the caller gets a
                // plain "no answer" (outcome Failed, reason timeout) instead of an exception. Before,
                // this exception travelled up through the title ladder and the pack path — both have no
                // catch — and ended the whole run although the other sources were healthy (measured
                // 25.12.2026: a 90 s tvsubtitles timeout ended a run after 191 of 649 entries, 0 uploaded).
```

## Jellyfin.Plugin.SubdlSync/Sources/MaintenanceContract.cs

Zeile 281 (vor dem Entfernen):

```text
    // SR-22 (operator task 29.11.2026: "now SubDL needs plan: free, Opensubtitles plan: XXX"):
    // Every source names its plan ITSELF — "Sub leecher" at opensubtitles.com, "Free" at subdl.com.
    // The name is not invented in the UI and not looked up from a list in the plugin:
    // it is what the source says about the account that delivered the numbers. null means "this
    // source names no plan" — then none stands there either.
```

## Jellyfin.Plugin.SubdlSync/Sources/Msub/MsubEngine.cs

Zeile 86 (vor dem Entfernen):

```text
        // ST-29: upload and download as badges like the other sources — the upload is real (already
        // used) but stands at OFF until the operator switches it on.
```
Zeile 95 (vor dem Entfernen):

```text
        // ST-30: the address is no longer a field — it is fixed in the client of this build.
        // ST-30 (operator finding 22.11.2026: "Not sure what access means for mst."): the field
        // "Access" is gone as well. It was empty from the start and its help text itself said that the site
        // requires no access (measured 15.11.2026: /login.php, /panel.php and /upload.php answer
        // with 302 to /). A field that asks nothing and achieves nothing is a question without an answer.
```
Zeile 170 (vor dem Entfernen):

```text
        // ST-29: upload is a capability of THIS source. The operator demanded it
        // ("We have already uploaded to mst"); the block is not the capability but the
        // switch in the own file — its default is OFF (TM-14: "Before we upload wrong languages,
        // we upload nothing.").
```

## Jellyfin.Plugin.SubdlSync/Sources/Os/OsEngine.cs

Zeile 183 (vor dem Entfernen):

```text
        // SR-20 (measured 29.11.2026, corrects an earlier reading): the entry DOES arrive — a file
        // submitted on 16.08.2026 was findable again via its moviehash and via parent_imdb_id+season+episode
        // (entry 11822640, feature_id 1048273, episode "Into the Abyss"). What is missing
        // is the ASSIGNMENT: uploader = "Anonymous", uploader_id = null — so no list of its own, no
        // credit, no rank. The capability stands because the operator wants parity with the upload scripts;
        // the switch in sources/os.json is OFF by default. Whoever turns it on submits without
        // getting anything back.
```
Zeile 275 (vor dem Entfernen):

```text
        // SR-31 (operator order 25.12.2026): no anonymous search, no free five a day. The source is
        // usable with an API key AND an account — anything else asks a service that would answer with
        // a quota of five and no account behind it.
```
Zeile 307 (vor dem Entfernen):

```text
            // SR-21 (operator question 30.11.2026: "Why do we have no hash search for series at os?
            // Ladder: hash, imdb, tmdb, name?"): the file hash was passed along with EVERY request
            // (`osHash: mediaHash` in the flow), but only asked in the film branch — with an episode
            // the same hash identifies the episode file just as well. It now stands first for both media kinds.
            // What is measured: the source accepts `moviehash` and asks without `type`;
            // a real episode hash was not available here (the test library carries only synthetic
            // files), so the hit for series is NOT measured.
```
Zeile 327 (vor dem Entfernen):

```text
                // SR-21 (operator order 30.11.2026: "Then build in a fallback"): the series path knew
                // ONLY the IMDb identifier and fell back to the name without it. Measured on 30.11.2026 on
                // Breaking Bad (TMDb 1396): `tmdb_id` with `type=episode` and season/episode delivers the
                // entries of the series (37 for DE) — the identifier of the SERIES is a valid search key,
                // exactly like parent_imdb_id. The source does NOT filter season and episode along (the same
                // 37 hits for S01E01 as for the series alone); the path below throws away what names
                // another episode.
```
Zeile 376 (vor dem Entfernen):

```text
        // The documented search setting `ai_translated` (the site's default: include). What the
        // operator switches off for SubDL does not come in here either: the switch of this source
        // stands with default OFF, then `exclude` goes out. It applies to EVERY question of this request.
```
Zeile 567 (vor dem Entfernen):

```text
        // SR-34 (operator order 12.12.2026: "we cache everything … everything we download"):
        // ask the shelf first. A hit costs NO fetch — and thereby no unit of the
        // daily quota. The key names the file itself (file_id), not the page: the
        // source delivers one body per file, and two files must not share a row.
```

## Jellyfin.Plugin.SubdlSync/Sources/Os/OsStatus.cs

Zeile 71 (vor dem Entfernen):

```text
        // SR-28 (operator instruction 29.11.2026: "And the traffic light please like subdl into opensubtitles.com API
        // and Login"): two rows as with subdl.com — address and login are two pieces of information. The
        // address answers to the key alone (`/infos/formats`), the login needs the
        // account fields (`/infos/user` and `/login`).
```
Zeile 113 (vor dem Entfernen):

```text
        // SR-31 (operator order 25.12.2026: "Please remove the 5 free downloads for os. Os requires
        // configuration api plus login"): there is no anonymous use any more. Without an account the
        // row is a warning that says what is missing — it is not a green line quoting a price.
```
Zeile 255 (vor dem Entfernen):

```text
        // Operator correction 29.11.2026: "and only if upload for subdl is switched on" — it is asked
        // only when THIS source's upload direction is on. Otherwise the probe would be an API call without
        // an addressee.
```
Zeile 278 (vor dem Entfernen):

```text
        // Operator instruction 29.11.2026: "API key not allowed for upload" — short, and exactly what the
        // source says. No sentence about the switch, no explanation on the lamp.
```

## Jellyfin.Plugin.SubdlSync/Sources/SourceContract.cs

Zeile 173 (vor dem Entfernen):

```text
    // CF-14 (operator request 25.11.2026: "We can introduce abbreviations for the tabs SubDL, tvst, mst"):
    // The tab label is NOT the short name of the row. SR-01 records that the row carries the source's
    // short name per pair and all other rows stay unchanged; an abbreviation for the tab must therefore
    // not drag the rows along. Hence a carrier of its own: empty means "take the short name".
```
Zeile 1190 (vor dem Entfernen):

```text
        // UP-16 (operator 27.12.2026: "Like recommendation. … I just do not want spaces"): when the
        // run knows a release name, the name goes out in the shape the other uploads of these sites
        // carry — release, then the identifier, then the language. Dots instead of spaces.
```

## Jellyfin.Plugin.SubdlSync/Sources/SourceRegistry.cs

Zeile 63 (vor dem Entfernen):

```text
        // SR-29 (operator announcement 30.11.2026: "please sort subsource to pos 3 in the
        // order by default"): subsource.net sits on the third seat, behind SubDL and
        // tvsubtitles, ahead of moviesubtitles and opensubtitles. The line here is the order —
        // cards, registers and the query fallback read it (CF-22/SR-05).
        // SR-30 (operator announcement 30.11.2026: "Ss is no.1. subdl is no. 2. Tvst is no. 3. Mst is no.4.
        // os is no. 5"): the default order is set anew — the fifth source leads.
        // SR-29 (operator announcement 09.12.2026: "or: right above tvst"): subf2m.co sits directly ABOVE
        // tvsubtitles.net, that is in place 3 — subsource.net, SubDL.com, subf2m.co, tvsubtitles.net,
        // moviesubtitles.org, opensubtitles.com.
        // SR-32 (operator instruction 20.12.2026: "in the sort order please by default
        // second-to-last before os"): wyzie.io sits second-to-last, directly in front of opensubtitles.com.
        // SR-29 (operator instruction 20.12.2026: "please add, before moviesubtitles"):
        // yts-subs.com sits directly in front of moviesubtitles.org — it answers faster and carries
        // far more films there, but its strength is English, so it must not stand before the
        // German-carrying sources.
        // SR-29 (operator instruction 20.12.2026: "seat DIRECTLY BEFORE tvst"): addic7ed.com sits
        // directly in front of tvsubtitles.net — both media types, German included, but it is addressed
        // by NAME only, so a run that knows just an id cannot enter it and it must not lead.
        // SR-30 (operator instruction 20.12.2026): "1. subsource, 2: sub2fm, 3: addic7ed, 4: tvst,
        // 5: yts-subs, 6: mst, 7: subdl 8: os, 9: wyzie" — the order specification, not the
        // stored list of the operator (which still takes precedence).
```
Zeile 248 (vor dem Entfernen):

```text
        // The fourth source: it reads its credentials (consumer key, account, password) from its
        // own file and is handed the run's HttpClient — it builds neither client nor
        // connection itself. It knows no operator upload switch in the plugin configuration;
        // its switch sits in its own file, as with the others.
```
Zeile 547 (vor dem Entfernen):

```text
            // RS-16 (operator instruction 09.12.2026: "f2m and mst need none either"): "ready" asks
            // for what THIS source needs — not whether there is an account for it. The rule
            // stands in SourceSwitches since SR-05: only the main search demands its key, every
            // other one reads publicly or carries its credentials in its own file. Via
            // `IsConfiguredForDownload(provider)` all sources without an account entry counted as "not
            // ready" — measured on 09.12.2026, tvsubtitles, subf2m and moviesubtitles needed none.
```

## Jellyfin.Plugin.SubdlSync/Sources/SourceSettingsSeed.cs

Zeile 80 (vor dem Entfernen):

```text
                // An existing file is an operator decision (or an earlier
                // import) — it is not overwritten.
```
Zeile 116 (vor dem Entfernen):

```text
                // "Prefer season zips" is new; there is no legacy value. The declaration's default
                // is the value the operator named (on) — that is why it already stands here and
                // not only once somebody reads the file.
```

## Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlEngine.cs

Zeile 140 (vor dem Entfernen):

```text
        // ST-29: the four capabilities of this source form a row at the top of the card, each with
        // its own switch (operator announcement 22.11.2026: "Badges upload /download /packs / report.
        // Each with it's own toogle"). ST-28 had already brought the two directions here; now
        // packs and reporting join them, because they are properties of THIS source as well.
```
Zeile 155 (vor dem Entfernen):

```text
        // ST-28 (operator announcement 22.11.2026: "Subdl... Api key, email, password."): the three credentials
        // a human enters at SubDL. Until now this said "Account"; that did not tell the page
        // what belongs in it (namely the e-mail address of the account). The key in the file
        // stays `account` — it is the stable name the inventory hangs on.
        // CF-15 (operator finding 25.11.2026: "2 api keys one pw at a time"): the secrets are the two
        // keys and the password — the address stays ordinary text and carries no eye.
```
Zeile 170 (vor dem Entfernen):

```text
        // ST-30: the address is NO field any more (operator announcement 22.11.2026: "Well address is not
        // needed … Url is fixed, no gui need"). It stands as a constant in the client of this build; a
        // setting for it would be a question nobody has to answer.
        // Operator instruction 25.11.2026: "And wording in both to prefer season pack change" — the
        // switch is named the same everywhere; the key in the file stays preferSeasonZip.
```
Zeile 367 (vor dem Entfernen):

```text
        //  (operator rule 12.12.2026): the HI side is fetched ONLY when the request
        // names it explicitly. Without the marker one fetch with the mixture the source
        // offers stays as it is; `hi=1` and `hi=0` each go out separately. That is why subdl
        // keeps the marker in the key — `SearchSweepsBothHiSides` stays off here.
```
Zeile 404 (vor dem Entfernen):

```text
            // SR-23 (operator finding 05.12.2026, "SubDL also hit the api limit yesterday"): a 429
            // with {"error":"daily_limit"} carries no numbers — no x-ratelimit-*, no
            // retry-after. Until now that became "the search answered nothing usable", i.e. a
            // network error with strikes; the source disappeared without a receipt, the recovery fire did not know
            // "subdl", and the next follow-up run did not ask it at all.
```
Zeile 419 (vor dem Entfernen):

```text
                // SR-23: `ReadQuotaAsync(forDownload: true)` answers `Spent` only when the
                // DOWNLOAD pot is empty. The operator has however decided that one of the two
                // suffices to switch the source off completely ("Search without download makes no sense").
                // Therefore the state that was read decides here, not the label of the query: if
                // any pot is empty, it is a receipt — otherwise it was incidental overload and stays
                // a strike. Before that the branch "search allowance spent" was unreachable, and a
                // `daily_limit` with an empty search pot ran into the strikes as a network error again.
```

## Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlStatus.cs

Zeile 94 (vor dem Entfernen):

```text
            // SR-40: the /me answer names its window itself (`"period": "day"` for `search` and
            // `downloads`). Previously the line read "SubDL.com downloads 16 / 50" without a unit, although the
            // unit stood in the same answer (operator finding 15.12.2026: "no hour or day").
```
Zeile 179 (vor dem Entfernen):

```text
                // ST-34: the light's message is the old, English one and says what to do —
                // not the engine's exception message. Three cases the operator
                // has to tell apart: wrong password, wrong key, too fast.
```

## Jellyfin.Plugin.SubdlSync/Sources/Subf2m/Subf2mEngine.cs

Zeile 199 (vor dem Entfernen):

```text
        // SR-26: the search runs ONLY with the IMDb id, never with the title (operator instruction
        // 09.12.2026: "We do no title search at f2m."). "Matrix" names ten foreign titles, and
        // "Matrix 1999" hits, next to the right page, also a sequel with a similar year —
        // the runtime gate does not separate the two. The name only orders the pages that were found
        // (SR-26 d), it does not filter. For a series the id is the series' id: the site
        // delivers the season page, `PasstZurFolge` picks the episode locally — one question per
        // season, not per episode.
```
Zeile 410 (vor dem Entfernen):

```text
        // SR-29 (l): the container moves into the shared store — but ONLY a real archive with
        // several files. A single fetch applies to exactly one episode and would be put in front of
        // the next episode under the same key (the same limit as in the read part above). Without this
        // line the read part was dead code: measured 09.12.2026 there was not a single `Put` in the
        // whole Subf2m folder, so the season ZIP was loaded again for every episode.
        // SR-34 (operator instruction 12.12.2026: "we cache everything"): the single fetch is
        // stored as well. The key names slug, page id and entry number, i.e. exactly this
        // file — the earlier limit (containers only) therefore falls away; the store packs non-ZIPs itself.
```
Zeile 434 (vor dem Entfernen):

```text
            // LG-06 (operator, 14.12.2026: "That is how it was meant from the start"): the container
            // is FETCHED — it cost quota and lies in the store. It counts as one file with
            // its entries, even when the wanted episode was not in it. Until 12.4.2.146 only an
            // error stood here, and the fetch vanished from the statistics without a trace (measured:
            // 46 ZIPs, 515 such lines, SeasonPacks 0).
```
Zeile 457 (vor dem Entfernen):

```text
            // LG-06 (operator, 14.12.2026: "The zip file counting still does not work"):
            // subf2m opens the season ZIP and delivers ONE episode out of it. The body therefore says
            // nothing about the container — this number is the measurement. Measured 14.12.2026: a
            // season ZIP with 23 entries that was counted as one file with one subtitle.
```

## Jellyfin.Plugin.SubdlSync/Sources/Subsource/SubsourceBackoff.cs

Zeile 96 (vor dem Entfernen):

```text
        // Operator announcement 01.12.2026: only the minute window is waited out ("wait until reset plus 3
        // plus 5 seconds"). Nobody waits out an hour or day window — the source drops out of
        // the chain for the rest of the run; the day budget sets its fire from DayRecoveryOffset.
```

## Jellyfin.Plugin.SubdlSync/Sources/Subsource/SubsourceClient.cs

Zeile 323 (vor dem Entfernen):

```text
            // SR-24 (operator announcement 30.11.2026: "In the daily or hourly limit subsource then goes into
            // pause for the run. Sit out the minute limit but with plus 2 plus 5 seconds jitter then"): only
            // the MINUTE window is sat out. If the hourly or the daily bucket stands at 0, the
            // source gives up — no waiting, no retrying; the run takes it out of the chain for the rest
            // (SR-28), and the next anchor brings it back.
```

## Jellyfin.Plugin.SubdlSync/Sources/Subsource/SubsourceEngine.cs

Zeile 136 (vor dem Entfernen):

```text
            // SR-29 (operator announcement 30.11.2026: "enter the api key, and the wording as with the subdl free key
            // after registration at subsource.com, linked with subsource"): the same sentence and the same
            // link as on the SubDL card, only with this site's address.
```
Zeile 147 (vor dem Entfernen):

```text
        // SR-15 (operator finding 04.12.2026: "Why does ss actually have no prefer season pack switch
        // with function text description like subdl?"): the switch WAS declared — but with a condition
        // in the language of the secret fields (`VisibleWhen(packsEnabled, "set")`). A switch answers
        // "true"/"false", never "set"; the condition was therefore never met and the line stayed
        // invisible forever. Now without a condition — exactly as with SubDL.com and tvsubtitles.net.
```
Zeile 174 (vor dem Entfernen):

```text
        // SR-34 (operator announcement 30.11.2026: "And subsource too has packs that should be cached"):
        // the shared archive store. A container's ZIP is fetched ONCE and stored; every
        // further episode of the same container comes from the store without costing a second fetch.
```
Zeile 273 (vor dem Entfernen):

```text
        // SR-24 (operator announcement 30.11.2026): the headers of EVERY response name the pools
        // (x-ratelimit-remaining-hour/-day, measured 1798/1800 and 6730/7200) — so the source carries
        // a readable quota, and the run asks it about that. If hour or day stands at 0, the
        // source pauses for the rest of the run; only the minute window is waited out.
```
Zeile 355 (vor dem Entfernen):

```text
        // UP-50 (operator 27.12.2026: "And subsource does not support a list?"): the source takes
        // a comma-separated language list. Measured against the real API (/subtitles?movieId=26604):
        // language=german -> 7 rows, english -> 50, german,english -> 50 rows with BOTH languages in
        // the answer. Before, the engine asked once per language, although one request delivers both.
        // Each row carries its own language; the check below sifts them by target language.
```
Zeile 599 (vor dem Entfernen):

```text
            // SR-32: a container only counts when the operator wants it. If "Season packs" or
            // "Prefer season pack" is off, it stays in the site's list — but it is not offered.
```
Zeile 741 (vor dem Entfernen):

```text
                // SR-34 (operator instruction 12.12.2026: "we cache everything"): a single
                // SRT is stored too — the key names the entry number, so exactly this file,
                // and the store packs the body into a one-entry container.
```

## Jellyfin.Plugin.SubdlSync/Sources/Subsource/SubsourceStatus.cs

Zeile 124 (vor dem Entfernen):

```text
        // SR-24 (operator instruction 04.12.2026: "Yes, log it" — to the question whether the hour numbers should go
        // into the log on every quota read): the display showed "4 of 1,800" in the hour,
        // while the run had run into the wall exactly there minutes before. Without a history it was not
        // possible to say which window had answered when with which numbers. Now every read stands
        // in the log — window, verdict, numbers, appointment and the reason (which names the hour too).
```
Zeile 148 (vor dem Entfernen):

```text
        // SR-24 (operator announcement 30.11.2026): the source does name its pots — in every answer
        // stand x-ratelimit-remaining-hour and -day (measured: 1798/1800 and 6730/7200). Hour or day
        // at 0 means: the source pauses for the rest of the run instead of waiting. The minute window
        // does NOT count as exhausted here — it is waited out (plus 2 to 5 seconds of jitter).
        // The counters apply globally to all endpoints (operator rule), so the direction does not matter.
```
Zeile 162 (vor dem Entfernen):

```text
        // SR-23 (operator announcement 01.12.2026: "Quota is exhausted why does it not say 1800/1800 there"):
        // The three pots stand in EVERY answer of this client — the headers are read in AttemptAsync
        // independently of the status code (measured on a 429: remaining-hour 0, limit-hour 1800,
        // remaining-day 3592, limit-day 7200). That is why there is NO filtering by status code here:
        // only an answer that really names no pot is "not readable". Before, the
        // status filter threw the numbers away, the bar disappeared — and the run never learned that the hour
        // is empty, but kept asking and collected 429 after 429 (measured: 298 titles with "did not
        // answer", 0 saved).
```
Zeile 207 (vor dem Entfernen):

```text
            // SR-24 (operator instruction 04.12.2026: "And that running into the hourly quota of subsource can
            // now also be delegated to the recovery fire. Plus 5 plus 15 minutes jitter", and after
            // the integration: "And pause is wrong. I want a recovery fire, as for the daily limit
            // too"): no special state any more. The empty hour reports "Spent" and carries an appointment like
            // the daily limit — the next full hour; the extra of 5..15 minutes is added by the scheduler
            // from `SubsourceBackoff.QuotaJitterMinutes("subsource", "hour")`, exactly as for the day.
```
Zeile 214 (vor dem Entfernen):

```text
                // SR-24: the same answer as for the DAY budget — "Spent" and a fire. Operator:
                // "And pause is wrong. I want a recovery fire, as for the daily limit too."
```
Zeile 219 (vor dem Entfernen):

```text
                // SR-24 (operator instruction 04.12.2026: "Ran into the hour limit at 14:38 -> recovery
                // at 16:05 to 16:35… flat according to this policy, without evaluating the reported time at the
                // hour quota"): the anchor is the hour after next — flat, without a look at
                // the reported time. The extra (5 fixed + up to 30 jitter) is added by the scheduler from
                // `QuotaJitterMinutes("subsource", "hour")`, exactly as for the day.
```
Zeile 284 (vor dem Entfernen):

```text
                // SR-23 (operator correction 01.12.2026: "But ss resets later actually"): subsource
                // DOES name its daily appointment — it stands in `x-ratelimit-reset`. Measured 01.12.2026
                // 18:39 UTC at day 0/7200: "2026-12-02T06:23:48Z", unchanged for over 75 s, hence the
                // DAY window and not the minute. The assumption from SR-40 ("the source names no
                // daily appointment") was wrong. Order as with os (SR-24): self-report of the source,
                // then UTC midnight as emergency anchor; the extra of 30..300 min is added on top
                // according to the operator rule (SR-24) and is rolled once per installation (SR-23).
                // SR-42 (operator instruction 02.12.2026: "Bar chart net what was reported for the limit
                // in each case"): the bar shows what the source reports ITSELF — its appointment from
                // `x-ratelimit-reset`, and nothing else. The rolled extra (30..300 min) does not belong
                // on the bar but on the single row "Recovery fire" (the latest of the three
                // daily fires, including jitter).
```

## Jellyfin.Plugin.SubdlSync/Sources/Tvst/TvstEngine.cs

Zeile 76 (vor dem Entfernen):

```text
        // ST-29: the four options as a row at the top of the card, each with its own switch.
        // The defaults are the operator's from 15.11.2026 (CF-13): download on, upload off — an
        // upload leaves the machine and is therefore opt-in.
```
Zeile 88 (vor dem Entfernen):

```text
        // ST-29 (operator announcement 22.11.2026: "Season zip toggle also for tvst"): level 1 of the search is
        // the season ZIP — ONE fetch for the whole season instead of one per episode. The switch says whether
        // this path is taken first; off means: only the single-episode path of the episode page.
        // Operator instruction 25.11.2026: "Please also take the gui description for prefer season zips to the
        // tvst window. And change the wording in both to prefer season pack" — same name, same
        // help line as on the SubDL card (CF-10: at most 80 characters).
```
Zeile 609 (vor dem Entfernen):

```text
        // SR-27/SR-46: the series list carries NO year — "Trinity" from 2009 and "Trinity" from 2026 look
        // the same there. Only the site search adds the period; only it can say whether the
        // namesake starts in our year. If it does not, there is NO upload: that
        // would be a foreign series (measured 03.12.2026: "Trinity Blood" was given the year 2026 this way).
        // SR-37 (operator 23.12.2026: "Ok"): the years table answers the common case without any
        // search. Measured: one fetch of tvshows.html (12,1 s, 2.825 series with years) instead of a
        // 5–10 s search per series. Only the CLEAR case is taken here — the series stands in the list
        // and its first air year IS our year. Everything else (a namesake, a different first year, a
        // series the table does not carry) keeps the old way below, because that is where the
        // first-year rule of SR-27/SR-46 lives.
```

## Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieEngine.cs

Zeile 109 (vor dem Entfernen):

```text
        // The document at sub.wyzie.io/openapi.json (49 paths, read on 23.12.2026) carries no route
        // that publishes a subtitle: POST /upload carries a VIDEO into the Censor pipeline, /sync
        // re-times an own subtitle and never stores it. The upload slot therefore stays closed, and
        // the operator's decision of 23.12.2026 ("3") leaves wyzie as a pure place to find subtitles.
```
Zeile 121 (vor dem Entfernen):

```text
        // SR-39 (operator 23.12.2026: "Can hi and non-hi also be combined in one search?"): the open answer already carries BOTH sides — measured the same day on
        // three titles: tt0118715 open 163 rows with 18 HI vs `hi=true` 18 rows, none missing;
        // tt0898266 S01E01 103 rows with 2 HI vs 2, none missing; tt0212671 S04E22 28 rows with 1 HI
        // vs 1, none missing. So the second request bought nothing. The cache asks once without the
        // marker and narrows the side locally afterwards.
```
Zeile 136 (vor dem Entfernen):

```text
        // The interface is searched by IMDb or TMDb id; a title search does not exist there, and the
        // operator's rule is explicit: "only via imdb or tmdb id" (20.12.2026).
```
Zeile 191 (vor dem Entfernen):

```text
            // SR-39: the season question only when the operator turned it on — the capability is
            // what makes the answer store ask a season in one key instead of one per episode.
```
Zeile 226 (vor dem Entfernen):

```text
            // CF-10/SR-44 (operator instruction 20.12.2026: "please use sub.wyzie/redeem as a link like
            // all the others, omit the word free"): the address is a link like on the
            // other cards, and the sentence says key, not free key.
```
Zeile 238 (vor dem Entfernen):

```text
            // SR-44 (operator instruction 20.12.2026: "free next to each other, pro below"):
            // the libraries stand as two strips — the free four in one row, the nine Pro ones in the
            // next. The caption carries the word, the switches carry only their codename.
```
Zeile 261 (vor dem Entfernen):

```text
            // SR-44 (operator finding 20.12.2026: "german text has landed in the wyzie gui again"):
            // the page is English — the label and its help sentence follow.
```
Zeile 268 (vor dem Entfernen):

```text
        // SR-39 (operator 23.12.2026: "Also with pack switch for wyzie"): the same "Packs"
        // switch the other sources carry. Off by default, because the document names the price of the
        // season question — "episodes x one search", charged up front for the whole season.
```
Zeile 316 (vor dem Entfernen):

```text
            // Operator instruction 20.12.2026: "search via wyzie.io please only via imdb or tmdb id"
            // — measured: a bare number IS the TMDb id (603 answers The Matrix), a title is never asked.
```
Zeile 359 (vor dem Entfernen):

```text
        // SR-39 (operator 23.12.2026: "Season plus languages all hits and the candidate list into the
        // api cache"): ONE question for every language. The service's own document says `language` is
        // "comma separated: ISO 639-1 codes (en) or BCP 47 tags (pt-BR, zh-TW, es-419)" and that a
        // search costs "1 request per source" — the language list is free. The first build of this
        // requirement dropped the parameter and narrowed locally; the service then answered rows in
        // every language and the local table dropped all of them (measured 24.–26.12.2026: 706
        // answers, 0 candidates). The languages therefore travel WITH the query, and the local check
        // below runs as a second look only.
```
Zeile 396 (vor dem Entfernen):

```text
        // SR-39 (operator 23.12.2026: "Build it please"): the season question. The interface offers
        // ONE call for every episode of a season (`/search/season`, documented in
        // sub.wyzie.io/openapi.json) — the answer carries, per episode, the subtitle the service itself
        // picked. The price is named by the document as well: episodes × one search, charged up front,
        // which is why the switch is off by default and why the operator decides per source.
```
Zeile 473 (vor dem Entfernen):

```text
            // LG-06 (the same rule as at subsource.net): a row the service marks as
            // machine translated is not a candidate unless the operator asked for them.
```

## Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieStatus.cs

Zeile 154 (vor dem Entfernen):

```text
            // SR-38 (operator 21./22.12.2026: "Does not sound like once"): the day counter of
            // /usage does not roll over at midnight, it rolls over on the next BILLED request. A client
            // that only reads /usage therefore never sees the new window and keeps the source out for
            // ever. A Spent is evidence up to its reset, not beyond it: once the reset is past and the
            // balance still reads zero, exactly ONE probe is let through — remembered per window in
            // wyzie-quota-state.json, so restarts and further runs cannot repeat it.
```

## scripts/tests/anchorgate/AnchorGateRun.cs

Zeile 171 (vor dem Entfernen):

```text
        // ── 5. The upload postprocessing holds the refetch (SR-11) ──────────────
        // Operator order 21.11.2026, „Retetch zählt auch den Postprocessing mit": while an upload
        // postprocessing is armed or running, the refetch fire is deferred — like a held run lock, with a
        // reason a reader can act on. The decision is a pure function so it can be checked here without a
        // server: `ScribeSchedulerCoordinator.CheckAndFire` returns at once when `Plugin.Instance` is null,
        // and `Plugin.Instance` has a private setter, so the tick itself is not driveable from a test.
```

## scripts/tests/archivecache/ArchiveCacheRun.cs

Zeile 11 (vor dem Entfernen):

```text
// T161 / ST-04, ST-04: an archive is fetched once — for the whole run AND for the next run.
// There is ONE cache since the operator order of 02.11.2026 ("nur noch den Platten-Cache"): the
// disk cache. The run-scoped layer that used to sit in front of it is gone, so these checks
// prove the remaining single layer covers both cases:
```
Zeile 336 (vor dem Entfernen):

```text
        // DL-10 (operator order 12.11.2026: "Archive always as a whole. Into the cache, then unpack.
        // Harmonise v2 paths"): every fetch goes through ONE helper, the archive is fetched
        // whole, and no route fetches a single member url any more.
```
Zeile 354 (vor dem Entfernen):

```text
        // DL-28 (operator order 12.11.2026): "Nach Abschluss des download runs, wenn ein sub für die
        // betreffende lib herunterladen wurde, bitte die Funktion nach neuen und aktualisierten subs
        // für die lib antriggern (kein Vollständiger jf database scan)." The run reports the files it
        // wrote to the monitor, which makes the server look for new and updated files in exactly
        // those paths — and it never starts the full database scan.
```
Zeile 379 (vor dem Entfernen):

```text
        // Operator decision 15.12.2026 ("Now a fixed feature, no longer toggleable"):
        // the switch is gone — the hand-over is no setting any more.
```
Zeile 389 (vor dem Entfernen):

```text
        // CF-22 (operator 26.11.2026: "Then please add extensive debug logging for all cache
        // operations"): EVERY cache operation logs a line — hit, miss with
        // reason, store with reason, trim, purge. Before it said nothing: the SubDL client had
        // two lines on a channel Jellyfin does not write, the tvst client none at all.
```
Zeile 461 (vor dem Entfernen):

```text
        // ── 7. SR-34: ALLES wird abgelegt — auch eine einzelne SRT ────────────────
        // Operator instruction 12.12.2026: "we cache everything. Zips, season packs, single subs, what
        // is not zipped gets zipped. Everything we download."
```

## scripts/tests/autosync/AutoSyncRun.cs

Zeile 451 (vor dem Entfernen):

```text
            // DL-22 (operator order 08.10.2026): the RAW call lives in the WORKER now, not in the
            // pipeline. The assertion follows it — and gets stronger on the way: the pipeline must
            // contain NO raw call at all (a second fit path there would bypass the worker), and the
            // worker must contain exactly one.
```
Zeile 489 (vor dem Entfernen):

```text
            // DL-22 (operator order 08.10.2026): the CONTRACT. The worker is handed the subtitle
            // and hands back a status and its output — the operator's own words. Asserted on the
            // worker's public surface, because the contract is what the download may rely on: a
            // worker that returns only a bool, or that writes files itself, breaks the cut between
            // "owns the outcome" and "owns the files and the counters".
```
Zeile 516 (vor dem Entfernen):

```text
                // The OPERATOR'S CUT: the worker must not write files or count statistics. Checked as
                // an absence, because "helpfully" filing the artifact here is exactly the drift this
                // boundary exists to prevent — two writers for one directory.
```
Zeile 606 (vor dem Entfernen):

```text
        // The case the operator asked about: a better score, 887 moved cues, 2.50 s — refused because
        // t = 1.71 misses DeployZ = 2.0. The reason must SAY that, with the numbers.
```
Zeile 678 (vor dem Entfernen):

```text
            // Operator order 18.10.2026: the two classes must be answered DIFFERENTLY, or the rule is not
            // implemented. A thin gain keeps the 9x original and pulls the next candidate; the three
            // genuine "no proven gain" shapes end the walk.
```
Zeile 920 (vor dem Entfernen):

```text
        // ---- DL-18 (operator order, 07.10.2026): what this plugin WRITES is canonical.
        // The corrected file used to be re-encoded to the fetched payload's byte style, and
        // the stored hash was taken over the normalized text — the two agreed only because
        // NormalizeSrt strips exactly what the style puts back. That is a coincidence, not an
        // invariant, so it is now asserted instead of assumed: the bytes written are the bytes
        // hashed, whatever style the payload arrived in.
```
Zeile 981 (vor dem Entfernen):

```text
        // The listing pattern is baseName + "*.srt". The original MUST match it: that match is the
        // whole point — it is how the file becomes a track the operator can choose.
```
Zeile 1032 (vor dem Entfernen):

```text
        // Operator order 02.11.2026: the block starts at 51, so 50 is NOT a reserved slot any more.
```
Zeile 1149 (vor dem Entfernen):

```text
        // 1. BOTH give-ups are gone from the pipeline: the QA one and the file-missing one.
        // `_idNotFound` went first (operator order 08.10.2026, "Id resolution retrys bitte auch löschen"),
        // then `_fileRetries` (same day, "Dann bitte file-retry weg in code und gui. Alleinige Aufgabe
        // database refresh."). Scoped to named trackers on purpose — a blanket search for "IsExhausted"
        // would also match the surviving tracker's legitimate call and the assertion would then be about
        // the wrong mechanism.
```
Zeile 1315 (vor dem Entfernen):

```text
        // DL-21 (operator order 08.10.2026): "best subtitles to keep per language" is GONE, so the
        // walk's stop is no longer a configured count. What remains is the rule the setting's default
        // always expressed — one corrected file per language — and the counter that decides it is
        // still `correctedSaved`: an unprocessed file is a FALLBACK (kept so the repeat costs no
        // content) and must never end the walk, because that is exactly what made the repeat
        // impossible.
```
Zeile 1340 (vor dem Entfernen):

```text
        // Operator order 08.10.2026: "Aus 2 variables mach eine." The search width and the Auto-Sync
        // walk's limit are the SAME setting now, and the second knob ("Max candidates per language")
        // is gone from config, pipeline and page. Asserted as the PAIR, because either half alone
        // leaves the drift: a removed knob whose number still sits in the loop is a hidden second
        // variable, and a merged read without the removal leaves the setting able to contradict it.
```
Zeile 1616 (vor dem Entfernen):

```text
        // The reserved copy must hold the SAME bytes as the corrected slot, or the two files differ
        // and the operator's "identisch" is not met. Reusing the written array is what guarantees it.
```
Zeile 1690 (vor dem Entfernen):

```text
            // And it must be the DOWNLOADED row, not a rejection: the operator kept the file on
            // purpose, so calling it rejected would make the diagnostics report a defect that does
            // not exist. This assertion keeps the vocabulary honest.
```

## scripts/tests/convert/ConvertRun.cs

Zeile 20 (vor dem Entfernen):

```text
// Nothing else is touched: no media file, no registry entry, no log. The dry run is
// the default; `--write` is the operator's switch.
```

## scripts/tests/coverage/CoverageRun.cs

Zeile 11 (vor dem Entfernen):

```text
// DL-21 (operator order 09.11.2026): "ok ist erst wenn eine Version vorliegt die die
// Signifikanz bestanden hat". A file from the reserved ORIGINAL block (51–99) is the untouched
// download kept beside a refused alignment — it exists because the file proved wrong, so it must
// not close the language pair. The pair stays open, the walk keeps its N attempts, and a later
// candidate still has the chance to become slot 01.
```
Zeile 94 (vor dem Entfernen):

```text
            // 6c. Operator order 28.11.2026 ("nimmt den jf ass bis sub"): Jellyfin reads external
            // subtitles from more than one container. A language that exists only as `.ass` is
            // PRESENT — listing just `*.srt` made it look absent and fetched it a second time.
```
Zeile 105 (vor dem Entfernen):

```text
            // 6d. An explicit "und" (ISO 639-2 "undetermined") is a STATEMENT that the name carries
            // no language — it must arrive as Lang == null so the language detection reacts, not as
            // the invented code "UN" (detection would never run) and not as the null tuple (the file
            // would be invisible to coverage AND detection). Operator question 28.11.2026: "zu null,
            // aber nach der language detection oder davor".
```

## scripts/tests/dupskip/DupSkip.cs

Zeile 43 (vor dem Entfernen):

```text
        // T178 (operator finding 15.11.2026, second occurrence): this harness DELETES its working
        // directory. Handed a repository root by mistake — e.g. by a script that passes the checkout to
        // every suite — it removes the sources. A directory carrying a repo marker is not a workdir, and
        // refusing is the only safe direction.
```

## scripts/tests/endpoints/EndpointsRun.cs

Zeile 12 (vor dem Entfernen):

```text
// T204 / TM-11-TM-11 (operator order 15.11.2026): two download endpoints and two upload endpoints,
// the rest of the plugin unchanged.
```
Zeile 92 (vor dem Entfernen):

```text
        // ---- 2. the catalog obeys switches AND wiring ------------------------------------------
        // CF-13: the tvst download is ON in the unset case. "everything off" therefore means, since the
        // operator decision of 15.11.2026: BOTH download switches off — the legacy switch alone
        // no longer carries the source.
        // TM-14: "everything off" now requires THREE download switches, because the third source is
        // on in the unset case.
```
Zeile 522 (vor dem Entfernen):

```text
        // TM-13 (operator instruction 15.11.2026, tightened): a KNOWN origin goes NOWHERE up —
        // not back to its own source (reup) and not to the other (cross-contamination). Previously
        // "known = only to own source" applied; that is lifted.
```
Zeile 538 (vor dem Entfernen):

```text
        //  (operator 25.12.2026: "The point is the cross-contamination logic probably does not work
        // for the added sources, although I asked for general consideration"): the origin check is only general if EVERY
        // source completes the round trip — Name(source) must parse back to the same source,
        // and the name must block upload. Until here this check only contained
        // subdl and tvsubtitles; the seven added sources were untested.
        // subdl and tvsubtitles; the seven added sources were untested.
```
Zeile 833 (vor dem Entfernen):

```text
        // SR-24 (operator decision 30.11.2026: "only those engines re-fire that ran into quota
        // " — and on the follow-up whether the anchor's retreat remains: "Then the function goes away
        // with it"): RS-22 is cancelled. The tasks no longer ask a pending fire; instead each
        // fetches the scope of the fire exactly once and hands it to the run.
```
Zeile 849 (vor dem Entfernen):

```text
        // SR-24 (operator decision 30.11.2026): the fire carries the sources that ran into quota,
        // and the download trims its engine list to it. The other runs
        // (anchor, arrival, manual run, deferral) never set the scope — they ask all engines.
```
Zeile 886 (vor dem Entfernen):

```text
        // RS-22 (operator correction 03.12.2026: "Only block the scheduled upload/download when a
        // recovery fire is pending in that direction. Not manual. That is a difference and was
        // clearly communicated"): the retreat belongs to the SCHEDULE. The manual run from the
        // UI starts the direction directly and does not ask the fire.
```
Zeile 915 (vor dem Entfernen):

```text
        // RT-07 (operator instruction 02.12.2026: "Always trigger arrival downloads and uploads when the lock is free.
        // trigger. regardless of whether quota is occupied somewhere."): an arrival starts as soon as no cycle
        // is running. The arrival path asks NEITHER a quota NOR a pending fire beforehand — the
        // waiting logic from RS-22 lives only in the two tasks and must never arrive here.
```
Zeile 936 (vor dem Entfernen):

```text
        // SR-24 (operator instruction 02.12.2026, literally: "Arrivals also do not trigger recovery runs. They
        // simply run when the lock is free, otherwise delayed by job spacing. An already pending recovery
        // remains untouched. The only thing that triggers a recovery run when daily quota is exhausted is thus
        // a scheduled run."): the arrival cycle never arms a fire, and the follow-up waits JobSpacing.
```
Zeile 969 (vor dem Entfernen):

```text
        // SR-24 (operator instruction 03.12.2026: "Maybe instead of 3 strikes introduce a forced pause of jobspacing
        // minutes then the respective engine may start again? Either it works... then
        // continue or it does not work then again strike 1, strike 2, strike 3... jobspacing minutes
        // forced pause"): the third strike no longer removes a source from the run, it sets it aside
        // for JobSpacingMinutes — afterwards it is asked again, and the ladder starts from the beginning.
```
Zeile 980 (vor dem Entfernen):

```text
        //  (operator instruction 28.12.2026: "No special role for subdl"): the split by
        // quota (SR-24) and the forced pause (SR-24) are dropped. The third strike removes
        // EVERY source for the rest of the run and sets a fire according to the hour rule.
```
Zeile 1489 (vor dem Entfernen):

```text
        // --- SR-06: ONE namespace for plan and collector ---------------------------------------
        // Finding 20.11.2026 (operator: "More important would be that the storage marker is set ... so that it
        // does not take so long next time"): 522 verdicts were written, but the plan
        // queried a different namespace and saw none of them.
```
Zeile 1538 (vor dem Entfernen):

```text
        // --- RS-17: there is no long stamp ---------------------------------------------------
        // Operator clarification 10.12.2026, literally: "We no longer have any long stamp at all" —
        // the rate per entry has come since RS-17 from the source slips, a stamp over the whole
        // entry would have overridden this decision.
```
Zeile 1557 (vor dem Entfernen):

```text
        // --- RS-16: an unknown quota does not remove a source from the run ---------------------
        // Operator correction 10.12.2026, literally: "But that is a bug". RS-16 (c)/(d) requires
        // the return to the ladder, never the exclusion; SR-22 requires attributing the 429 to the source
        // that sent it.
```
Zeile 1634 (vor dem Entfernen):

```text
            // Operator instruction 09.12.2026: "The refetch deadline should furthermore have a tolerance 3
            // hours before expiry may search again".
```
Zeile 1639 (vor dem Entfernen):

```text
            // Operator instruction 09.12.2026: "Maybe one can skip the sources that were successful within
            // the refetch deadline".
```
Zeile 1699 (vor dem Entfernen):

```text
        // LG-06 (operator, 14.12.2026: "take zip file, count contents"): the number comes from the
        // Container that goes out. Three forms with real numbers — a zip with ten entries, an
        // order without body (the source builds its zip from the members) and an empty container.
```
Zeile 1922 (vor dem Entfernen):

```text
        // LG-06 (operator, 14.12.2026: "Always look inside, always count please"): the body is
        // ALWAYS opened and counted; the source info is only the fallback when it is not a readable
        // archive. Before, the source decided WHETHER to count.
```
Zeile 1933 (vor dem Entfernen):

```text
        // LG-06 (operator, 14.12.2026: "The zip file counting still doesn't work"): a
        // Engine that opens the container and delivers ONE episode names its entries. Without the
        // number the counter sees only one file with one subtitle.
```
Zeile 2132 (vor dem Entfernen):

```text
            // Operator decision 09.12.2026: "Do we still need the collective slip?" — "Yes", it should go.
            // The slip records point in time AND language list; a language change makes the entry due.
```
Zeile 2546 (vor dem Entfernen):

```text
        // --- SR-05_T (SR-05, withdrawn on 26.12.2026, operator: "Point 5 ok") ----------------
        // The cheap pre-check of the pack phase is omitted: the memo says beforehand which
        // language is in which file, and the fill loop reports an episode that cannot
        // join with its reason. What is checked is that the second reading point does not
        // come back.
```
Zeile 2947 (vor dem Entfernen):

```text
            // Operator instruction 09.12.2026: "But 3 sources are out" and "Very good. We search
            // for something at subdl that we cannot download". Measured: SubDL stood at 50/50
            // downloads with 1,882/2,000 free searches and was still asked.
```
Zeile 2955 (vor dem Entfernen):

```text
            // Operator instruction 09.12.2026: "Only when 6/6 are out or running is it finished" and
            // "Switched-off sources count as out, regardless of name".
```
Zeile 2963 (vor dem Entfernen):

```text
            // Operator instruction 09.12.2026: "f2m and mst also need none". The rule had stood since
            // SR-05 in SourceSwitches, but the wrapper computed via IsConfiguredForDownload(provider)
            // and thus against an account that these sources do not have.
```
Zeile 3431 (vor dem Entfernen):

```text
        // --- UP-51 (operator decision 07.12.2026): the fit does not sort out wrong subtitles
        // out, and the statistics counts BOTH measurement types ------------------------------------------
```
Zeile 3575 (vor dem Entfernen):

```text
        // --- UP-33: the season-pack lead time reports its own state ------------------
        // Operator finding 06.12.2026: "The upload shows weird percentages". Measured on prod: the
        // run started 13:04:26, `Begin` set 13:07:52 "0 of 244 (0.0 %)", and until 13:11 stood
        // 2,687 lead-time lines in the log, without the counter moving.
```
Zeile 3835 (vor dem Entfernen):

```text
                // The origin gate stands BEFORE this path and is not softened here. Three cases, as
                // defined (Operator 15.11.2026: "external sources may be uploaded to both"):
                // unknown/external -> both, subdl -> only SubDL, tvsubtitles -> only tvsubtitles.
```
Zeile 3865 (vor dem Entfernen):

```text
                // Blocked origins: a download is a find, not its own candidate — it goes NOWHERE
                // high (Operator 15.11.2026: \"Origin subdl: never back to subdl, never to tvst\").
```
Zeile 3907 (vor dem Entfernen):

```text
                // A known find is no longer upload work: the track is done for EVERY source,
                // otherwise the seeder would queue it again every run (operator: never back, never across).
```
Zeile 3947 (vor dem Entfernen):

```text
        // --- Section 20: the tvst series id in the store and the creation of missing series (TM-15) ---
        // Operator instruction 15.11.2026: \"Tmdb title leads.\", \"Tmdb title also leads for
        // duplicates.\", tightened \"But similarity search. And case sensitivity. And =
        // and. Spaces more or less. Keep similarity tight". So: normalize the name and
        // then compare for EQUALITY — no substring, no similarity measure, no
        // article truncation.
```
Zeile 4133 (vor dem Entfernen):

```text
                // ---- QA-13: each site has its own language set --------------------------
                // Operator instruction 16.11.2026: "Languages that tvst does not support, no longer into
                // the chain for tvst. For subdl a different language set applies."
                // UP-40: the language table is checked in the CHAIN, not in the pair question.
                // SR-15: the chain no longer asks the HTTP-Client by name, but the SOURCE via
                // its language information — per address its own, because the key comes from the provider.
```
Zeile 4159 (vor dem Entfernen):

```text
                // ---- QA-01: done entries end BEFORE the ffmpeg pass ---------------
                // Operator instruction 16.11.2026: "That can be skipped immediately without further check."
```
Zeile 4316 (vor dem Entfernen):

```text
                // ---- QA-01/UP-40: the situation "all rejected" is caught by the done gate -------------
                // Operator instruction 06.12.2026: the second exit was dropped because a rejected track
                // is a terminal state for every source — the gate before it asks exactly that.
```
Zeile 4328 (vor dem Entfernen):

```text
                // ---- QA-13: the queue asks the store per pair, per source ----------------------
                // Operator instruction 16.11.2026: "Check already in seeder whether language / sub is already marked as
                // uploaded. If yes skip. Check for subdl and tvst, each its own queue"
```
Zeile 4501 (vor dem Entfernen):

```text
        // (a) TM-14 (operator clarification 15.11.2026: "Separate into subdl and tvst. Tvst is split
        // into tvst and moviesub itself"): the order arranges TWO sources — SubDL and the tvst-
        // family. The family appears in each media kind with the address it leads: series
        // tvsubtitles.net, movie moviesubtitles.org. Therefore every list contains exactly TWO entries,
        // and the setting still has two values (no third position).
```
Zeile 4650 (vor dem Entfernen):

```text
        // ---- 22. TM-14: the third source — assignment by media kind, download path -------------
        // User request 15.11.2026: "Only series go to tv show and movies to moviesubtitles
        // for upload and download" and "Which is which, resolved via tmdb". What is checked is the
        // assignment itself (not its intent): which source is responsible for which media kind, that
        // the respective other page is NOT asked, that a switched-off switch removes the source from
        // the list, that the order is preserved — and that the UPLOAD does not know the new source
        // (operator requirement: "Before we upload wrong languages, we upload nothing.").
```
Zeile 4726 (vor dem Entfernen):

```text
        // (g) Operator requirement 15.11.2026 ("Before we upload wrong languages, we upload nothing."):
        // the new source is NOT in the upload source list — not even as a dead entry,
        // because the chain has exactly one branch for "everything except SubDL" (tvst).
        // TM-14 (stage 2b): the upload path of the film address EXISTS now. It therefore stands in the
        // chain — but only for movies, and only if its switch is on (default: off). For series it stays
        // out: the media kind cuts it out, not a case distinction in the code.
```
Zeile 5465 (vor dem Entfernen):

```text
        // ---- 5xer sidecars never go up (operator order 17.11.2026) -------------------------------
        // The original block (slot 50–99) holds the unsynchronized copies a correction keeps beside
        // its result. They are working files: uploading them would put the raw take next to the
        // corrected one under the same episode. The answer comes from the name alone.
```
Zeile 5484 (vor dem Entfernen):

```text
        // ---- QA-10: the tvst family writes its requests (operator 17.11.2026) -------------
        // Previously both addresses were silent: "0 tvsubtitles candidate(s)" looked like a run that
        // never asked the site. Two lines per request on Debug, the identifier in the summary line.
```
Zeile 5536 (vor dem Entfernen):

```text
            // The operator uses it from the GUI (Expert -> Plugin database), not via curl:
            // input field, selection and button must actually call the route.
```
Zeile 5542 (vor dem Entfernen):

```text
        // ST-43 (operator instruction 24.11.2026): a path that takes EVERYTHING of a file — track rows
        // of every status, their sidecars, stamps and the marks of the subjects. This is deliberately NOT the
        // retry path (that leaves real verdicts standing), but the explicit wish of the operator.
        // ST-42 (finding 24.11.2026 on "Yaga.S01E01"): a cancellation during read-back is not an error.
        // Previously the general catch wrote an ERR line per track (24 for a cancelled
        // lead run) and the loop continued; the method then returned exit code 0 plus lots of nulls
        // — indistinguishable from "this track has no text".
```
Zeile 5590 (vor dem Entfernen):

```text
        // ST-43 (operator instruction 24.11.2026 "All 4"): "0 deleted" was no information. The reset
        // now reports how many rows it found BEFORE and whether the file was known to it at all
        // sidecars are additionally found via the path stem of the media file.
```
Zeile 5665 (vor dem Entfernen):

```text
        // ---- LG-16: whoever opens the direction row also closes it -------------------------------
        // Measured on prod on 12.12.2026: the upload row stood on "run" from 20:08 to 05:29, although
        // the run ended at 20:16 with "upload: finished" — the process start then wrote "process
        // ended mid-run" over it, and the operator read a failure that was not one.
```
Zeile 5798 (vor dem Entfernen):

```text
        // RS-11-addendum 5 (operator 29.12.2026): kind remains the real type (day/hour/...);
        // Respaced=true marks appointments moved by the lock; the page appends " respaced".
```
Zeile 5858 (vor dem Entfernen):

```text
        // RS-11-Nachtrag 6 (operator instruction 29.12.2026): direction in the FireNext table must
        // follow the direction switches, not be hard-wired to "both".
```
Zeile 6189 (vor dem Entfernen):

```text
        // -----------------------------------------------------------------------------------------
        // ST-34 (operator 24.11.2026: "traffic light back to the old text please. English. No
        // thematic overlap with the bars"): the sources' self-report speaks
        // English again as before the third contract, and the SubDL traffic light does NOT repeat the
        // quota numbers — those are in the bars above.
        // -----------------------------------------------------------------------------------------
```
Zeile 6291 (vor dem Entfernen):

```text
        // ---- 24. ST-46: the lock is a pause, not an end --------------------------------
        // reason: the operator said on 27.11.2026 "Well, after 7 days one could look again." Until
        // then a title lock held forever, and because a closed title the ladder
        // skips, nothing could open it except a reset anymore. The pause is computed,
        // not planned: no timer, no second table. Operator 31.12.2026: first stage 12 hours.
```
Zeile 6543 (vor dem Entfernen):

```text
        // ---- 27. TM-21: the tact depends on the REAL request, not on lookup ---------------
        // reason (operator instruction 27.11.2026): "Similar to upload/download the tmdb
        // rate limit should only apply when TMDb is actually queried, not when the cache is used
        // is used." The chain is store -> Retry -> tact -> network, so a hit answers the request,
        // BEFORE the tact is reached at all. Measured, not claimed.
```
Zeile 6606 (vor dem Entfernen):

```text
        // ---- 28. CF-22 to CF-22: the extraction store ---------------------------------------
        // reason (operator order 27.11.2026): "Build the extraction cache. Can the run cache then go away and
        // be replaced by the extraction cache?" — yes: what a run extracts now lies in the
        // shared store and survives the run; the run cache is deleted.
```
Zeile 7249 (vor dem Entfernen):

```text
        // ---- 42. UP-19: the origin is INHERITED ------------------------------------------------
        // operator instruction 28.11.2026: "Of course inherit along". A corrected copy carries different
        // bytes than the kept original and therefore a different content sum — the question about the
        // content (UP-19) cannot catch it alone. The range 51–99 is created exclusively for
        // a fetched original, so the copy beside it inherits its origin.
```
Zeile 7291 (vor dem Entfernen):

```text
        // SR-30 (operator instruction 01.12.2026: "The quota bars on the GUI status please also into the
        // order subsource, subdl, os"): the bars follow the display order of the page,
        // not the self-report order (which lists SubDL first, because the account is there).
        // Only sources WITH bars count: tvsubtitles and moviesubtitles keep no quota and
        // therefore stand between the rows, not as a row.
```
Zeile 7579 (vor dem Entfernen):

```text
        // LG-15 (operator finding 15.12.2026: "The run end state is still not persisted such
        // that it survives the restart"): cleaning up open rows must write IMMEDIATELY.
```
Zeile 7590 (vor dem Entfernen):

```text
        // QA-05 (operator order 15.12.2026: "How can one optimize memory usage at run?"):
        // at run end trackers AND row lists fall; the observation has a light endpoint.
```
Zeile 7608 (vor dem Entfernen):

```text
        // LG-22 (operator instruction 15.12.2026: "Ram diagnostic point please under expert gui a
        // make switchable under general. Default off.").
```
Zeile 7622 (vor dem Entfernen):

```text
        // LG-23 (operator instruction 31.12.2026: read/write endpoint for the SQLite databases).
```
Zeile 7696 (vor dem Entfernen):

```text
        // TM-27 (operator instruction 31.12.2026: check IMDb/TMDb IDs against TMDb and write them back).
```
Zeile 7863 (vor dem Entfernen):

```text
        // SR-40 (operator finding 15.12.2026: "no hour or day..... wtf should that be?"): the row
        // of a real quota names the window that the source itself provides.
```
Zeile 7885 (vor dem Entfernen):

```text
        // ST-47 (Betreiberfrage 15.12.2026: „Are there generell recommendations how to handle a
        // sqlite db to optimise pace and ram at the same time?"): three limits and a return.
```
Zeile 7906 (vor dem Entfernen):

```text
        // UP-44 (operator question 15.12.2026: "Can one not access the jf object piecewise when
        // one needs it, must all this go into ram at once?"): ids instead of objects.
```
Zeile 8271 (vor dem Entfernen):

```text
        // UP-48 (operator instruction 20.12.2026: "I don't see the point"): the cache index is
        // withdrawn. The disk is the truth, the inventory comes from the directory.
```
Zeile 8318 (vor dem Entfernen):

```text
        // SR-31 (operator note 20.12.2026: "there are more sources that want an api key"):
        // wyzie says NO before it knocks — like opensubtitles and subsource.
```
Zeile 8335 (vor dem Entfernen):

```text
        // LG-19 (operator 22.12.2026: "For libary dirs there has been a question mark lately"):
        // the stream writes camelCase, the page only read PascalCase — the name fell back to "?".
```
Zeile 8346 (vor dem Entfernen):

```text
        // SR-36 (operator 23.12.2026): the 5x is no longer written when it is
        // byte-identical to the 0x.
```
Zeile 8360 (vor dem Entfernen):

```text
        // SR-36 (operator 23.12.2026): a find whose content is byte-identical to one already in the
        // correction block is not written a second time.
```
Zeile 8374 (vor dem Entfernen):

```text
        // SR-37 (operator 23.12.2026: "Ok"): the letter list comes BEFORE the search — a
        // hit there is the whole answer, a miss proves nothing and falls back to the search.
```
Zeile 8393 (vor dem Entfernen):

```text
        // SR-37 (operator 23.12.2026: "Also put the mst movie list on the shelf for 1h"): all three
        // movie lists (letter list, search, upload filter) go through ONE path onto the shelf.
```
Zeile 8406 (vor dem Entfernen):

```text
        // SR-46 (operator 23.12.2026: "Introduce mst upload check"): the upload reads the
        // download's answer from the shelf, instead of issuing the 5.3 s search again.
```
Zeile 8416 (vor dem Entfernen):

```text
        // SR-37 (operator 23.12.2026: "Series list on shelf for 1 h"): the 210 KB / 11.3 s expensive
        // series list lies on the shelf for one hour and is read from both directions.
```
Zeile 8428 (vor dem Entfernen):

```text
        // SR-38 (operator 23.12.2026: "Yes"): a fresh "asked and found nothing" is distinguished from
        // "never asked" — otherwise every further episode asks the same series again.
```
Zeile 8440 (vor dem Entfernen):

```text
        // SR-37 (operator 23.12.2026: "Then improve addicted"): addic7ed's season page
        // is fetched ONCE per series, season and language and put on the shelf.
```
Zeile 8462 (vor dem Entfernen):

```text
        // SR-39 (operator 23.12.2026: "Please build one" / "Also with pack switch for whyzie"):
        // wyzie's season question and the pro badge.
```
Zeile 8485 (vor dem Entfernen):

```text
        // SR-37 (operator 23.12.2026: "Can that be cached?"): a series number is remembered per
        // SERIES, not per file — otherwise every episode pays for the search again.
```
Zeile 8528 (vor dem Entfernen):

```text
        // SR-39 (operator 23.12.2026: "Can't hi and non-hi be combined in one search
        // summary?"): the open answer carries both HI sides, so ONE request.
```
Zeile 8542 (vor dem Entfernen):

```text
        // SR-39 (operator 23.12.2026: "Season plus languages all hits and the candidate list into the
        // api cache?"): wyzie bills per sub-source, so ONE call without language filter instead of
        // one call per language.
```
Zeile 8562 (vor dem Entfernen):

```text
        // SR-40 (operator 23.12.2026): the reset line on the quota bar carries the same date as
        // the rest of the page (en-US, 12/24/2026), not the German dot notation.
```
Zeile 8576 (vor dem Entfernen):

```text
        // SR-38 (operator 22.12.2026: "Doesn't sound like once"): the day counter from /usage
        // only jumps on the next paid call — so exactly one probe per window.
```
Zeile 8588 (vor dem Entfernen):

```text
        // SR-38 (operator 24.12.2026: "one would have to nudge wyzie somehow so that at reset it
        // really shows the free api quota"): the window is the DAY, not reset_at — the provider
        // already pushes reset_at to the next midnight, while days[] still carries the exhausted day
        // a decision waiting for reset_at never fires.
```
Zeile 8609 (vor dem Entfernen):

```text
        // SR-34 (operator 24.12.2026: "Close bypasses and catch up mst f2m"): a shelf
        // only works if EVERY reader takes the same path; measured on 24.12.2026: 87 tvst season fetches
        // for 52 pages and not a single line from page:tvst:season:1.
```
Zeile 8613 (vor dem Entfernen):

```text
        // SR-34 (operator 25.12.2026: "The advantage would be that everything would first have to ask the cache"):
        // ONE gate for every HTML page; no fetch path may bypass it.
        // SR-37 (operator 25.12.2026: "Ok. But as debug. And include the api caches too"):
        // the current state per scope is now in every debug line of a run.
```
Zeile 8674 (vor dem Entfernen):

```text
        // SR-39 (operator 25.12.2026: "The HI/non-HI discussion at SubDL we already had for series. Please do the same for movies"): a source that NEVER searches by name does not see the file name — it then does not belong in the key either.
```
Zeile 8687 (vor dem Entfernen):

```text
        // RS-11 addendum 5 (operator 28.12.2026): the recovery-fire switches are dropped; a cap of 0 means "no fire for this pot".
```
Zeile 8726 (vor dem Entfernen):

```text
        // RS-11 (operator 28.12.2026: "Pls build a maximum number of hourly and daily recovery fires ... Default for each is 6", added: "Counter shall reset on each arrival, manual or refetch run of the direction. Range 0..30 each"): one cap per direction and pot, counters in the worker row, reset by the regular run.
```
Zeile 8791 (vor dem Entfernen):

```text
        // RS-11 (operator 29.12.2026: "Only pending ones count" and "Log everything, debug level").
```
Zeile 8838 (vor dem Entfernen):

```text
        // RS-11 addendum 2 (operator 29.12.2026: "Scheduled/refetch fire ... with date ... lists").
```
Zeile 8861 (vor dem Entfernen):

```text
        // RS-11 addendum 3 (operator 29.12.2026: "the remaining jobs ... enter into the table").
```
Zeile 8905 (vor dem Entfernen):

```text
        // RS-11-Deferral-Zeile (operator 29.12.2026): local deferral entries are suppressed,
        // when their time (rounded to the minute) already exists as a row in FireNext — regardless
        // of direction. Server response (local.deferred) remains unchanged.
```
Zeile 8929 (vor dem Entfernen):

```text
        // SR-38 (operator 25.12.2026: "I'd like the API ping at reset time plus 5 plus
        // 20 minutes, if wyzie is configured").
```
Zeile 8964 (vor dem Entfernen):

```text
        // SR-40 (operator 25.12.2026, at the subsource line "resets 7:00:00 AM": "And the
        // date format?", to the suggestion: "Ok"): the reset row always carries the date and looks
        // like the rest of the page -- a form, no exception. SR-40 used to attach the day only when
        // it was a different day, SR-40 only fixed its spelling; the seconds stayed.
```
Zeile 8985 (vor dem Entfernen):

```text
        // SR-45 (operator 25.12.2026: "Any provenance is enough" — after "Could there be
        // hand copies"): for a LOOSE file ANY trace is enough; only with no line at all does it go up.
```
Zeile 8993 (vor dem Entfernen):

```text
        // SR-45 (operator 25.12.2026: "Uploaded yes actually per source"): the find trace blocks
        // everywhere, the upload receipt only at its source.
```
Zeile 9006 (vor dem Entfernen):

```text
        // SR-40 (operator 25.12.2026: "Only for subsource it is like that", after the day line
        // "state Spent, 5186/7200 left, next 2026-12-25 06:00" reported): the bar shows the truth
        // of ITS pot, even if the verdict hangs on the other pot.
```
Zeile 9020 (vor dem Entfernen):

```text
        // UP-33 (operator 21.12.2026: "both should reflect what is currently happening"):
        // while a direction is running, the runtime state is the truth for the traffic light.
```
Zeile 9196 (vor dem Entfernen):

```text
        // UP-43 (operator 19.12.2026: "We do have a data field per track per source"):
        // the receipt is tracked per source in the mark matrix. A loose subtitle file has
        // no position — the skip question must read the same field also as a pair mark, otherwise
        // the next run sends the same content again (Frisco.King.S01E01, 19.12.2026).
```

## scripts/tests/fit/FitRun.cs

Zeile 6 (vor dem Entfernen):

```text
// Two-sided on purpose:
//   A) PLANTED truths on a file the operator confirmed as good. A staircase is written
//      into a copy, the fit runs, and the applied correction is compared with the
//      planted truth PER CUE. A control with nothing planted must come out unchanged
//      (T119).
//   B) REAL files, compared against the PYTHON REFERENCE at
//      <path>/drift-lab/RC/sy-1.0.0-rc1 — the artefact the operator listened to and
//      accepted. Same audio, same cues: the segment offsets must agree. Agreement
//      across two independent implementations is the strongest check available here,
//      because it fails on a porting mistake that either side alone would share (T120).
//   C) The two defects as arithmetic (T121): a window outside the audio is excluded
//      rather than clipped, and the score is taken over the cue SPAN, not over one
//      frame at the cue start.
```
Zeile 79 (vor dem Entfernen):

```text
        // The RAW files, not the ones on Jellyfin: the operator has already accepted
        // corrected versions there, and a fit on an already-synced file correctly finds
        // no gain — which would look like a porting failure. The Python reference ran on
        // exactly these two files.
```
Zeile 552 (vor dem Entfernen):

```text
        // The cues sit on the speech starts, except in [1800 s, 1980 s): there they are
        // one second TOO LATE — exactly the error the operator hears.
```

## scripts/tests/framerate/FramerateRun.cs

Zeile 16 (vor dem Entfernen):

```text
//   1. THE TABLE IS SUBDL'S. Code 0 = default/unknown, 2 = 23.976, 3 = 25, 4 = 29.97, 5 = 24,
//      7 = 30 — the mapping the download side already parses, confirmed against the live search API
//      (120 entries: code 2 always with fps 23.976, code 0 always with fps null). CodeFor() is
//      called for every one of those rates plus float noise, and for the rates the table does NOT
//      know (48, 50, 59.94, 60): those must stay 0, because that is what shipped before and a rate
//      outside the table cannot be claimed.
//   2. NO INVENTED CODE ESCAPES. Every result must be in ScribeFramerate.Allowed, and Allowed must
//      be exactly those six values — the server accepted an unknown `client` value silently for the
//      quality field, so an invented code here would fail invisibly.
//   3. THE FALLBACK IS EXECUTED TOO. The operator's library shows neither field as trustworthy: 27 files
//      carry a broken average (1000) with a correct real rate, 18 a good average with a real rate 0.05+
//      off, 11 have both mapping to different codes. CodeFor(average, real) must take the average when it
//      maps, fall back to the real rate when it does not, and prefer the average on the 11 conflicts
//      (consistency with the download gate, DL-03). Both fields are handed over once per ITEM, not per
//      uploadable track.
//   4. THE WIRING IS ON THE SOURCE. A green table with the upload still sending "0" is exactly the
//      bug this replaced (the hardcoded quality of TM-09). So the client must send the PARAMETER,
//      the pipeline must compute it from the item's video stream, and the phase-3 call must hand
//      that value over. `production_type` is asserted to remain the literal "0": SubDL documents no
//      value list for it, and guessing an enum is worse than an explicit default.
```
Zeile 94 (vor dem Entfernen):

```text
// --- 1b. the fallback, executed (measured cases from the operator's library) ---
```

## scripts/tests/hipool/HiPoolRun.cs

Zeile 23 (vor dem Entfernen):

```text
// The checks read the pipeline source and model the walk, and they also pin the two
// properties the operator asked for: the fallback is conditioned on the HI switch, and
// the files keep their SDH lines with the HI marker.
```
Zeile 130 (vor dem Entfernen):

```text
        // 3. THE SWITCH. Both call sites hang on the HI setting — the operator's condition.
```
Zeile 154 (vor dem Entfernen):

```text
        // 6. THE ORDER OF THE POOL. Rank first, score second — a different order would decide the
        //    fallback by something other than the operator's price/breadth rule (DL-04).
```

## scripts/tests/incverify/IncVerify.cs

Zeile 1 (vor dem Entfernen):

```text
// DL-22: is the .01 on disk byte-identical to what the INCUMBENT fit produces from the .99?
// If yes, no rewrite is needed and the operator's already-listened files stay untouched.
```

## scripts/tests/langcorrect/LangCorrectRun.cs

Zeile 16 (vor dem Entfernen):

```text
//   1. THE VERDICT. `QaGates.CorrectedLanguage` answers the detected language
//      when the tag lies, and null when the tag holds — the caller has no way to
//      tell "no correction needed" from "no confident verdict", and neither may
//      produce an upload under a guessed language.
//   2. THE FAMILY STAYS. A tag that names a relative (Norwegian written form,
//      Czech vs. Slovak, the Serbo-Croatian block) is not a lie; it is not
//      corrected either, because the label the operator saw is the honest one.
//   3. NO GUESSING. Text without a confident verdict corrects nothing.
//   4. THE GATE IS THE SWITCH. The pipeline only asks for a correction while
//      `QaVerifyLanguage` is on, and it writes no language mismatch reject any
//      more — the old reject code stays readable for rows from older runs, but
//      it is no longer produced.
//   5. THE CORRECTION FOLLOWS. The corrected language replaces the tag in the
//      candidate the rest of the run sees, so the upload name, the SubDL
//      language and the season pack all carry the language the text is in.
//   6. THE GUI SAYS SO. The checkbox description starts with "Corrects" and names
//      the detected language as the one uploaded under.
```
Zeile 137 (vor dem Entfernen):

```text
        // UP-11 (operator order 02.11.2026): the log line states the finding — tag, detection,
        // result — and does not call the tag a liar. The neutral wording is asserted, so it cannot
        // drift back.
```

## scripts/tests/matrix/MatrixRun.cs

Zeile 12 (vor dem Entfernen):

```text
// Operator order 22.11.2026, verbatim: "Please set up a test program for all sources:
// single sub (non-hi), single sub (hi), pack non-hi, pack hi, each in various languages,
// upload and download. With metadata (ids, imdb, tmdb, comment fields) etc"
```

## scripts/tests/moviesubtitles/MovieSubtitlesRun.cs

Zeile 879 (vor dem Entfernen):

```text
        // ---- 4h3. TM-16: follow-up search after creation — several attempts, fresh, with waiting time -----
        // The operator measured that the id is ready immediately, but the search can be empty at that moment.
        // Therefore after the POST it is queried up to four times, always fresh (without
        // shelf), with 1 s / 2 s / 4 s pause. As soon as the site delivers the id or unambiguously
        // refuses, the leader stops.
```

## scripts/tests/offstate/Program.cs

Zeile 17 (vor dem Entfernen):

```text
// T158 / LG-17 (operator order 19.10.2026): a worker that cannot start reads "off".
// The conditions are the code's own hard refusals, so they are driven through the REAL gate.
```
Zeile 207 (vor dem Entfernen):

```text
// TM-14 (Operator-Klarstellung 15.11.2026: „Seperate into subdl and tvst. Tvst is splitted into tvst
// and moviesub itself"): the order sorts TWO sources — SubDL and the tvst family — and the
// family resolves to its address by media type. Therefore the setting has two values, and in
// EVERY media type exactly two sources stand in the question order.
```
Zeile 229 (vor dem Entfernen):

```text
// --- the lamps are NOT repainted (operator: note it, do not grey the row) ---
```
Zeile 370 (vor dem Entfernen):

```text
// --- UP-24 (operator order 04.11.2026): "deferred does not override fail" --------------------
// An open fire on a broken worker must not be read as a mere deferral.
```
Zeile 376 (vor dem Entfernen):

```text
// UP-29 (operator finding 15.11.2026): the reason belongs to the PENDING attempt, not to the row.
// A fresh deferral must not wear the previous run's cause — live 15.11.2026: the scan deferral was
// printed as "download quota/rate limit — rescheduled — next attempt 4:24 AM". The row's detail stays
// the fallback for a fire that carries no token (an older state file, or a foreign failure).
```
Zeile 405 (vor dem Entfernen):

```text
// --- UP-32 (operator order 05.11.2026): "for upload postprocessing in the worker status please
// use schedule instead of defer. The first run is scheduled" -------------------------
// The page uses the word "deferred" for an empty reason. For postprocessing this is
// wrong: every completed upload run terminates the job exactly once, and this first run is
// scheduled — nothing was deferred. The pair is checked: the word is there, AND it hangs on the
// postprocessing worker, not on all.
// DL-23 (operator 11.11.2026, "wieso wird postprocessing jetzt 2x gemeldet?"): UP-32 gave the
// postprocessing the word `schedule` on THIS line — but the armed order has its own line on the page
// ("Postprocessing due <when>"), so the same moment stood twice. The word is gone; the worker is
// skipped here entirely unless its run failed, which is the one thing only this line can say.
```

## scripts/tests/packretry/PackRetryRun.cs

Zeile 11 (vor dem Entfernen):

```text
// T162 / DL-17 (operator order 02.11.2026): a QA gate judges a FILE, not a candidate.
```
Zeile 150 (vor dem Entfernen):

```text
        // ── 5. DL-17: the download drops invisible cues too ────────────────────
        // Sampleland's real defect: a duplicate line timed 00:00:03,898 → 00:00:03,899, a cue of 1 ms.
        // On the upload side it is dropped since DL-17; on the download side it used to convict the
        // file. Both sides now use one rule, and — the operator's condition — the STATE HASH is taken
        // over the corrected text, so it describes the bytes that end up on disk.
```
Zeile 215 (vor dem Entfernen):

```text
        // The operator's condition, as an assertion: md5 over the CORRECTED bytes is the md5 the
        // registry stores for the state.
```
Zeile 308 (vor dem Entfernen):

```text
        // SR-45 (operator 2026-12-26): the filler no longer rejects any single track — the
        // pack decides by language. A download can therefore no longer count as "just as proof",
        // because no proof about the text is required anymore.
```
Zeile 330 (vor dem Entfernen):

```text
        // SR-28 (operator decision 2026-12-03): the pruner is gone — it inferred non-existence from a
        // missing id and took real verdicts with it.
```
Zeile 490 (vor dem Entfernen):

```text
        // ── 27. ST-36: an arrival run packs NOTHING anymore ─────────────────────────────
        // Operator requirement 2026-11-22: "Season packs only for refetch and manual runs (so not
        // for arrival runs) — and equal for all sources." The former branch UP-20 (the run packs
        // its own episodes) was dropped without replacement, along with the arrival-scoped shortcut `onlyEpisodes`.
```
Zeile 503 (vor dem Entfernen):

```text
        // CF-24 (operator 2026-11-26: "Yes. Should have been like this long ago"): the question stands BEFORE the check.
        // Until 12.3.8.65 `CompleteSeasonsAsync` ran first and the arrival branch threw the result away
        // (measured 2026-11-26: "pack phase done after 166343 ms" in an arrival run, 128 seasons,
        // 1.093 Urteilszeilen, 1.084 Sprachpaare, 85 Kandidaten).
```
Zeile 696 (vor dem Entfernen):

```text
        // DL-23 (operator instruction 2026-11-26: "As soon as a run uploads to a source that
        // includes postprocessing (currently only subdl), pp should be scheduled"): the appointment depends on
        // the SOURCE with follow-up, not on the number of uploads. A run that only delivered season containers
        // needs it just as much — exactly this case was missing on 2026-11-26 on prod.
```

## scripts/tests/pipelineswap/SwapRun.cs

Zeile 28 (vor dem Entfernen):

```text
        // T178 (operator finding 15.11.2026, second occurrence): this harness DELETES its working
        // directory. Handed a repository root by mistake — e.g. by a script that passes the checkout to
        // every suite — it removes the sources. A directory carrying a repo marker is not a workdir, and
        // refusing is the only safe direction.
```

## scripts/tests/quality/QualityRun.cs

Zeile 76 (vor dem Entfernen):

```text
// --- 2. the name table -------------------------------------------------------------------------
// Real names from the operator's library first: the two that motivated the change.
```

## scripts/tests/reporting/ReportingRun.cs

Zeile 129 (vor dem Entfernen):

```text
        // --- 2c. UP-51 (operator order 07.12.2026: "Please put the full uncut file name in the
        // report and also the tolerance") — the report names the measured episode ------------------
```
Zeile 326 (vor dem Entfernen):

```text
        // -------------------------------------------------------------------------------------------
        // DL-16 (operator order 10.11.2026): "for empty subs move the one-time refetch to ten seconds.
        // Report only after the second failure." One empty answer proves nothing — it
        // was measured that night: a release answered 200 with nothing and delivered 83,119 B a few
        // hours later. So the candidate is asked once more, and only the second empty answer is a
        // finding. Driven through the source of the real walk plus the REAL delta builder.
        // -------------------------------------------------------------------------------------------
```
Zeile 355 (vor dem Entfernen):

```text
        // DL-16 (operator order 10.11.2026: "Should the SDH path report" — yes): the SDH walk measures
        // the same verdicts and filed nothing, because only the main path reported. The wordings come
        // verbatim from the run of that morning, and the mapping is the REAL one.
```
Zeile 378 (vor dem Entfernen):

```text
        // DL-15 (operator order 10.11.2026): a gate verdict died as soon as a LATER candidate saved
        // the language, because the only flush sat behind "nothing was saved". It is filed where it is
        // measured now — before the walk moves on.
```
Zeile 424 (vor dem Entfernen):

```text
        // DL-03 (operator decision 25.11.2026: "C", then "7 min floor", then "only in percent with
        // floor for series and movie", then "Please make the floor fixed, not configurable. Only the percentages
        // einstellbar"): the window is a SHARE of the runtime with a FIXED floor under it. The two
        // measured cases below are the REAL ones from the run of that morning — both were reported to
        // SubDL under the fixed 600 s window, both carry 88 % and 91 % of their film.
```
Zeile 467 (vor dem Entfernen):

```text
        // CF-14 (operator decision 25.11.2026: "Report subtitles in downloads can basically be completely replaced
        // by the tickbox in the source windows"): the card decides, the old switch only survives as
        // the fallback for a source file that says nothing. The behaviour is asked on the real switches, not
        // read off the source text.
```
Zeile 520 (vor dem Entfernen):

```text
        // ── SR-33 (operator order 01.12.2026: "Thought we had all this long ago"): the outcome
        // of a report carries its reason. Measured on 01.12.2026 the same call answers with
        // the correct id {"success":true,"state":"created"} — the blanket sentence claimed instead
        // eight rejections that never happened.
```

## scripts/tests/runonce/RunOnce.cs

Zeile 41 (vor dem Entfernen):

```text
        // T178 (operator finding 15.11.2026, second occurrence): this harness DELETES its working
        // directory. Handed a repository root by mistake — e.g. by a script that passes the checkout to
        // every suite — it removes the sources. A directory carrying a repo marker is not a workdir, and
        // refusing is the only safe direction.
```

## scripts/tests/seasonpack/SeasonPackRun.cs

Zeile 14 (vor dem Entfernen):

```text
// THE RULES THE OPERATOR SET (01.11.2026):
```
Zeile 272 (vor dem Entfernen):

```text
        // UP-35 (operator decision 01.11.2026): the SDH variant has to be readable in the NAME. The
        // `hi` field SubDL carries ends where the name begins — the zip, the member file and the entry
        // title show nothing but the name, so two English packs were indistinguishable but for the hash.
```
Zeile 387 (vor dem Entfernen):

```text
        // UP-07 (operator order 03.11.2026): the four spellings found in the library — and the ones
        // that must stay null because the name states no group.
```
Zeile 550 (vor dem Entfernen):

```text
        // UP-14/UP-44: the id comes from mySubtitles right after the upload. When the list has
        // nothing matching, the note stays WITHOUT an id — the name is no handle (operator order
        // 11.12.2026: "uploaded now, replaced by the id later").
```
Zeile 560 (vor dem Entfernen):

```text
        // TM-15 (operator 15.11.2026: "Release on tvst is not perfect"): the tvst ticket carries the
        // GROUP, never the media file name. The page cuts the release at the dash, so a file name
        // arrives there as "The Sample.S01E21.MULTI.1080p.WEB-DL" and the group is lost; an empty
        // field is allowed and is the majority on the page, hence the `?? string.Empty`. Bound as
        // source text, so a later edit cannot quietly put the file name back.
```
Zeile 612 (vor dem Entfernen):

```text
        // UP-20 (operator order 02.11.2026): "refetch und manual: erst einzelupload, dann
        // staffelpack". No season is buffered any more — the packable set stays EMPTY, every
        // position goes up the single way, and the container is planned at the END of the run from
        // the store (which by then holds this run's own uploads).
```
Zeile 624 (vor dem Entfernen):

```text
        // ST-36 (operator requirement 2026-11-22: "Season packs only for refetch and manual runs (i.e.
        // not for arrival runs) — and equal for all sources"): the arrival-run branch UP-20 was
        // dropped without replacement. It was the inequality itself — the same run built two SubDL packs at 2026-11-21 09:58
        // while tvsubtitles.net stayed outside with "stays with a full run".
```
Zeile 650 (vor dem Entfernen):

```text
        // ── 7. UP-22: a pack completed from what is already uploaded ───────────
        // Operator order 02.11.2026, revised the same day: a season may be FILLED with episodes whose
        // subtitle is already up — and a season whose episodes are ALL up is a pack of its own.
```
Zeile 681 (vor dem Entfernen):

```text
        // SR-45 (operator 2026-12-26): "Not the track must be refused, but the pack with the
        // language." The filler no longer asks the store for the text; the rejection happens one
        // level higher, across pack and language.
```
Zeile 969 (vor dem Entfernen):

```text
        // DL-12 (operator 11.11.2026, "aber wir fassen nur denselben release zusammen"): a pack carries
        // ONE release. The real helper is asked with the measured situation — eight episodes over three
        // encodes (GRP 4, MeGusta 2, two renamed files without a release).
```
Zeile 1003 (vor dem Entfernen):

```text
        // DL-13 (operator order 12.11.2026): the DOWNLOAD side gets the counterpart. An episode that
        // came out of a season pack hands the rest of the SAME release to the run loop, which works
        // them right after it. Only the same release counts, and completeness of the season is
        // explicitly NOT required this time.
```
Zeile 1029 (vor dem Entfernen):

```text
        // DL-04 (operator decision 13.11.2026): the ranking pays attention to the PRICE — nothing
        // that costs a download is taken while something free is on offer — and, at the same price,
        // a season pack beats a single because one fetch serves the whole season. The cache question
        // is asked by ENTRY ID, the address the download actually uses.
```
Zeile 1110 (vor dem Entfernen):

```text
        // ---- QA-15: jedes Metadatenfeld robust, Meldung + droppen, kein Run-Fail ----------------
        // Operator-Anweisung 17.11.2026: „in jedem Metadatenfeld Robustheit gegen Falscheintrag.
        // report and drop, no run fail." The table that decides this is checked.
```
Zeile 1402 (vor dem Entfernen):

```text
        // ── 10b. SR-05: a pack completes a pair only for ITS source ────────────────────────────
        // Finding 20.11.2026 (operator: "uploads at subdl count as done at subdl, updates at tvst
        // count as done at tvst"): the plan read the source-blind sum, a SubDL pack finished the
        // season for tvsubtitles too. Measured: 36 seasons / 177 pairs finished early, tvst packs 0.
```
Zeile 1637 (vor dem Entfernen):

```text
        // CF-17 (operator instruction 2026-11-26, verbatim: "season packs uploaded under subtitles
        // uploaded … season packs then only under seasonpacks, no longer counted under subtitles.
        // A zip is a season pack"): the accepted container counts as ONE season pack, its
        // episodes no longer count as subtitles — and the counter goes through the one place that
        // writes the statistic (StatusCounterDelta), not past it.
```
Zeile 1681 (vor dem Entfernen):

```text
        // LG-06 (operator, 2026-12-14: "Take zip file, count contents"): the coordinator counts
        // the container that goes out — not the member count of the plan.
```
Zeile 1690 (vor dem Entfernen):

```text
        // CF-16 (operator decision 2026-11-26: "2. For upload and download" — the statistic counts
        // per source): a run with two accepting sources is TWO deliveries. Until now the caller counted
        // one, regardless of how many sources received the text (on 2026-11-26: 42 subtitles, 70
        // deliveries to subdl and tvst).
```

## scripts/tests/sources/SourcesRun.cs

Zeile 378 (vor dem Entfernen):

```text
            // The fourth source has no legacy value in the plugin configuration (no account, no
            // key) — on first start it gets NO file, but lives from the defaults of its
            // declaration until the operator enters its key. That is why three still stand here.
```
Zeile 586 (vor dem Entfernen):

```text
            // ST-28: the two direction switches stand BEFORE the credentials — the coarsest question to a
            // source first. moviesubtitles only leads download (TM-14).
            // ST-30: the ADDRESS is no longer a field (operator notice 22.11.2026: "Url is fixed, no gui
            // need") — it stands as a constant in the client of this build. tvsubtitles now only
            // explains its two directions.
            // ST-29: the four possibilities stand as badges at the top of the card; tvsubtitles
            // now also explains the season zip (operator notice "Seadon zip toggle also for tvst"), moviesubtitles
            // only download (TM-14).
```
Zeile 596 (vor dem Entfernen):

```text
                // SR-30 (operator instruction 20.12.2026): the order of the declaration follows the
                // seat row — subsource, subf2m, addic7ed, tvst, yts, mst, subdl, os, wyzie.
```
Zeile 649 (vor dem Entfernen):

```text
                // SR-39 (operator 23.12.2026: "Auch mit pack Schalter fuer whyzie"): the pack question
                // hangs on the common packs switch and is off by default.
```
Zeile 671 (vor dem Entfernen):

```text
            // ST-31 (operator notice 22.11.2026: "Und order muss jetzt auf der general gui sein. Und für
            // jede Anzahl quellen funktionieren."): the order is a LIST of keys and
            // works for any count. The family is resolved to its side for the media kind,
            // unknown drops out, unmentioned is appended, and without a list the legacy value applies.
```
Zeile 731 (vor dem Entfernen):

```text
            //  (operator instruction 20.12.2026): what the list does not name takes its
            // SEAT — not the end. yts is thus before moviesubtitles, even if the
            // saved list names seven old sources and does not know yts.
```
Zeile 755 (vor dem Entfernen):

```text
            // ST-30 (operator notice 22.11.2026: "Too much talk in sources gui description. See previous
            // implementation"): every description is a few words — as in the previous implementation
            // ("Default: off."). A sentence with reasoning belongs in the docs, not on the card.
            // ST-30 (operator notice 22.11.2026: "and leave out the blah blah … no further description"):
            // a card carries NO description at all any more — only labels and switches.
            // CF-10 (operator answer 25.11.2026: "80"): a field MAY carry a short help line — one
            // line, at most 80 characters. The prohibition from ST-30 ("and leave out the blah blah") was read as
            // a prohibition, meant was "short". Everything else of that rule remains (no placeholder,
            // no set/not-set line, no request-per-season note).
```
Zeile 781 (vor dem Entfernen):

```text
            // CF-10 (operator notice 25.11.2026: "adjust api key description (Free API key after
            // registration under Subdl.com << link as with tmdb"): a hint may carry an address as a link
            // contribute. The source provides NO markup for this, but address and the word that is in the text to
            // becomes a link — the text remains the same sentence and the page builds the anchor.
```
Zeile 817 (vor dem Entfernen):

```text
            // ST-30 (operator finding 22.11.2026: "Not sure what access means for mst."): no field that
            // queries nothing. moviesubtitles requires no access — so the engine declares none.
```
Zeile 824 (vor dem Entfernen):

```text
            // ST-28/CF-15: API key, Email, Password — as the operator names them. Secrets are
            // the two keys and the password; the address remains plain text.
```
Zeile 834 (vor dem Entfernen):

```text
            // -------------------------------------------------------------------------------------
            // ST-33 (operator question 22.11.2026: "Please check whether the switches all
            // are evaluated. For the endpoints in particular" and "Mst does not go off"): EVERY
            // switch of EVERY source must have an effect that can be measured — not only in the
            // file. Checked per source: direction off -> IsDownloadEnabled/IsUploadEnabled
            // false, Pack off -> PackSlot without the source, Report off -> CanReport false.
            // -------------------------------------------------------------------------------------
```
Zeile 872 (vor dem Entfernen):

```text
                // (2) moviesubtitles.org: Download off — the operator finding "Mst does not go off".
```
Zeile 937 (vor dem Entfernen):

```text
            // -------------------------------------------------------------------------------------
            // ST-35 (operator notice 22.11.2026: "Only subdl drops out"): an exhausted quota
            // or a rejected key removes ONE source from the run — not the run.
            // -------------------------------------------------------------------------------------
```
Zeile 968 (vor dem Entfernen):

```text
            // ST-35 (operator notice 22.11.2026: "Applies generally. When a source fails
            // the others continue"): the rule applies to EVERY failure reason of a source, not only
            // to the quota.
```
Zeile 1121 (vor dem Entfernen):

```text
            // SR-29 (operator notice 30.11.2026): subsource.net is in the third seat, and the
            // help text of its key field is the sentence of the SubDL card with the address of this site.
```
Zeile 1134 (vor dem Entfernen):

```text
            // SR-29 (operator notice 30.11.2026): "Subsource please as subsource.net consistently in the
            // GUI" and "Os in the tab please write out to opensubtitles", afterwards "in the tab the .net
            // leave out". The tab carries the short label, the card the full name.
```
Zeile 1201 (vor dem Entfernen):

```text
            // SR-20 (operator instruction 29.11.2026: "Please fix secret fields"): the rule of ST-27
            // now only applies to `null` ("I say nothing about it"). An explicitly empty text
            // deletes — before it remained silently without effect, and a secret could not be removed.
```
Zeile 1219 (vor dem Entfernen):

```text
            // ---- CF-11: the same switch, the same name, the same help line --------------------
            // operator instruction 25.11.2026: "Please also add the GUI description for prefer season zips to the
            // tvst window. And change wording in both to prefer season pack".
```
Zeile 1236 (vor dem Entfernen):

```text
            // ---- CF-15: every written setting names itself ----------------------------
            // operator request 25.11.2026: "Maybe that should go into debug. Which config is changed when".
```
Zeile 1761 (vor dem Entfernen):

```text
        //     Operator announcement 22.11.2026: "Enable upload/download pro source then please also into the source
        //     field". The whole path is measured here: the engine DECLARES the two switches, the file
        //     CARRIES them, the configuration reader ASKS for them first, and the amendment fetches the
        //     old value exactly once.
        // -----------------------------------------------------------------------------------------
```
Zeile 1773 (vor dem Entfernen):

```text
        //     Operator decision 24.11.2026: "Second narrow contract as maintenance engine. With
        //     credentials from the source config file". What is measured: the contract stands BESIDE the four
        //     operations (ISourceEngine stays at four methods), only SubDL offers it, the access
        //     comes from the source's file, and the follow-up no longer talks to the source itself.
        // -----------------------------------------------------------------------------------------
```
Zeile 1797 (vor dem Entfernen):

```text
        //     Operator wish 25.11.2026: "Can we add an eye that reveals the password or the api
        //     key instead of ... for as long as you press it?" The value of a secret field
        //     leaves the plugin only on explicit request — via its own path, only
        //     for a real secret field. What is measured is exactly that: the value comes, an unknown field
        //     and an ordinary field are rejected, and the list carries nothing else.
        // -----------------------------------------------------------------------------------------
```
Zeile 1923 (vor dem Entfernen):

```text
        // -----------------------------------------------------------------------------------------
        // (s) SR-22: the bars PER SOURCE carry the plan the source itself names.
        //     operator order 29.11.2026: „muss jetzt SubDL plan: free, Opensubtitles plan: XXX".
        //     What is checked is the path, not a name: the plan sits on the slim quota contract,
        //     both sources fill it from their own report, and the lines in the endpoint as well as
        //     the indicator in the UI does not branch by source.
        // -----------------------------------------------------------------------------------------
```
Zeile 1931 (vor dem Entfernen):

```text
        // -----------------------------------------------------------------------------------------
        // SR-40 (operator finding 30.11.2026: „Subsource balken konnen so nicht stimmen os balken sind
        // weg"): the bar calculates used = limit - remaining. Remaining and limit must come from the SAME pot
        // come, and a source that keeps a quota retains its line even when it
        // cannot read it right now (failed login, HTTP 503).
        // -----------------------------------------------------------------------------------------
```
Zeile 1938 (vor dem Entfernen):

```text
        // -----------------------------------------------------------------------------------------
        // SR-30 (operator finding 30.11.2026: "The order of sources seems to be rearranged after plugin
        // update"): cards, saved list and run put the fifth source in place 1, but the
        // traffic-light block of the page still stood in the old sequence and put it last.
        // -----------------------------------------------------------------------------------------
```
Zeile 1944 (vor dem Entfernen):

```text
        // -----------------------------------------------------------------------------------------
        // SR-41 (operator order 30.11.2026: "And please check whether the api rate limits and
        // download/upload rate limits also affect subsource and os"): both throttles sit in
        // shared code, not per source — the API pause in the one client factory, the
        // transfer cadence in the shared fetch and send path. Measured on 30.11.2026.
        // -----------------------------------------------------------------------------------------
```
Zeile 1951 (vor dem Entfernen):

```text
        // -----------------------------------------------------------------------------------------
        // SR-41 (operator announcement 30.11.2026: "Exhausted fetch quota is not a reject but a
        // pass." / "Not a pass but a skip") and SR-34 ("And subsource also has packs that
        // should be cached").
        // -----------------------------------------------------------------------------------------
```
Zeile 1992 (vor dem Entfernen):

```text
        // SR-47 (operator decision 15.12.2026: „Ok" on the finding that a slow tvst colors seven
        // lights red): the sources are asked in parallel, each with its own timeout, and
        // a timeout only hits its own traffic lights.
```
Zeile 2005 (vor dem Entfernen):

```text
        // SR-44 (operator finding 01.12.2026: "That you find the error why after plugin update the
        // order changes"): a changed order must be verifiable in the log — the value
        // stands there, instead of disappearing behind "set".
```
Zeile 2022 (vor dem Entfernen):

```text
        // SR-34 (operator announcement 01.12.2026: „Evtl eine generelle Regel einführen dass wenn capability pack
        // for the source exists, it is also cached"): the rule hangs on the CAPABILITY, not on the
        // name. Every engine that offers containers must use the shared cache — the main search
        // via `OwnsArchiveFetch` (the path lies in the pipeline), every other in its own engine.
```
Zeile 2044 (vor dem Entfernen):

```text
        // LG-09 (operator instruction 12.12.2026: „aber Level Debug nur"): hits and cache are
        // reported, but at `Detail` — on a day with 968 hits the log would otherwise be unreadable.
```
Zeile 2076 (vor dem Entfernen):

```text
        // SR-34 (operator instruction 12.12.2026: „wir cachen alles. Zips, season packs, single subs,
        // what is not zipped is zipped. Everything we download"): EVERY source asks the
        // shared cache BEFORE the fetch — a hit costs no call and no unit.
```
Zeile 2211 (vor dem Entfernen):

```text
        // -----------------------------------------------------------------------------------------
        // SR-29 (operator instruction 20.12.2026: "addic7ed.com als NEUNTE Quelle einbauen, Sitzplatz
        // DIREKT VOR tvst"): seat, capabilities and the language check PER LINE.
        // The evidence is the REAL bodies of the feasibility study from 20.12.2026 (36 requests, all
        // fetched with curl); they are fixtures in the repo: one season in German (16 lines) and one
        // movie page (4 blocks). No network, no invented page.
        // -----------------------------------------------------------------------------------------
```
Zeile 2391 (vor dem Entfernen):

```text
        // SR-44 (operator instruction 20.12.2026: "free nebenander, darunter pro nebeneinander" und
        // "vielleicht auch nur mit einer ueberschrift: free libraries charlie, oscar ...."):
        // the four free libraries stand in ONE row, the nine pro libraries in the next.
```
Zeile 2466 (vor dem Entfernen):

```text
        // SR-40 (operator finding 30.11.2026: „Aber das resets at... Kann eigentlich nicht stimmen —
        // für subsource"): the only deadline the source names belongs to the minute pot. At a
        // day or hour count it was wrong; only what the source itself says may stand.
```
Zeile 2472 (vor dem Entfernen):

```text
        // SR-24 (operator instruction 04.12.2026: „kann jetzt auch ins recovery fire delegiert werden. Plus
        // 5 plus 15 Minuten jitter", reiterated: „Und pause ist verkehrt. Ich will ein Recovery fire, wie
        // fuer das tageslimit auch"): the empty hour no longer reports ANY special state, but like the
        // day reports "Spent" with an appointment — the next full hour.
```
Zeile 2535 (vor dem Entfernen):

```text
        // -----------------------------------------------------------------------------------------
        // (t) SR-22: two limits, two places. operator instruction 29.11.2026: „Das api rate limit
        //     auf die api calls, das andere limit auf upload/download" — and „wie die anderen auch".
        //     What is checked is the SEPARATION: the cadence hangs on the HTTP chain (every source, every
        //     attempt), the quota on fetch and delivery — and the cadence knows no quota.
        // -----------------------------------------------------------------------------------------
```
Zeile 2594 (vor dem Entfernen):

```text
        // -----------------------------------------------------------------------------------------
        // (u) SR-22: the quota applies PER SOURCE and for ALL its endpoints. operator instruction
        //     29.11.2026: „Api and download/upload rate limit apply globally for all endpoints".
        //     What is checked is that the reaction to a 429 asks the source that sent it:
        //     the old form without key answered with the first source of the registry (SubDL) and
        //     booked an exhausted daily quota of opensubtitles.com as short-term throttling.
        // -----------------------------------------------------------------------------------------
```
Zeile 2656 (vor dem Entfernen):

```text
        // -----------------------------------------------------------------------------------------
        // (v) SR-22: the debug channel of the fourth source. operator question 29.11.2026: „Haben wir debug
        //     fuer os eingefuehrt?" — answer was no: 0 log calls in the client and in the engine,
        //     while ScribeApiClient has 23 and the two side clients write two lines via SiteTrace
        //     per request. What is checked is the channel and its promise: no query in the
        //     line, so no key and no search word in a log file.
        // -----------------------------------------------------------------------------------------
```
Zeile 2754 (vor dem Entfernen):

```text
        // -----------------------------------------------------------------------------------------
        // (y) SR-24: the recovery fire hangs on the reset of the SOURCE. Operator instruction 29.11.2026:
        //     "Ferner muesste das recovery fire fuer ost.com auch eingefuehrt werden". Previously it derived
        //     exclusively from the SubDL header; the fourth source names its reset itself
        //     (reset_time_utc, measured 23:59:59 UTC) and still ended up on the emergency anchor.
        // -----------------------------------------------------------------------------------------
```
Zeile 2780 (vor dem Entfernen):

```text
        // Operator correction 29.11.2026: "API key not allowed for upload und nur wenn upload ...
        // enabled" — short sentence, and the question is only asked when delivery is enabled.
```
Zeile 2786 (vor dem Entfernen):

```text
        // Operator correction 29.11.2026: "The upload message and only that was already good on the traffic light.
        // Reachable, API key not allowed for upload" — the numbers stay in the bar, the sentence about delivery
        // stands at the traffic light. Exactly this separation: traffic light = state, bar = numbers.
```
Zeile 2810 (vor dem Entfernen):

```text
        // SR-31 (operator 25.12.2026): no anonymous access any more — without an account the line is a
        // WARNING that names what is missing, and there is no free download any more.
```
Zeile 2897 (vor dem Entfernen):

```text
        // -----------------------------------------------------------------------------------------
        // (ad) SR-24: "The later of all requirements must be taken each time" — one fire per
        //      direction, and the LATER deadline wins (operator's example: subdl 01:00, os 00:30).
        // -----------------------------------------------------------------------------------------
```
Zeile 3058 (vor dem Entfernen):

```text
        // SR-24 (operator announcement 30.11.2026): "Minutenlimit aussitzen aber plus 2 plus 5 Sekunden jitter
        // then" — the minute's extra has grown from 0.1-0.25 s to 2-5 s; hour and day windows
        // are NO longer sat out (the source pauses for the rest of the run).
        // Betreiberansage 01.12.2026: „Minute quota exceeded: wait until reset plus 3 plus 5 seconds".
```
Zeile 3075 (vor dem Entfernen):

```text
        // SR-29 (operator announcement 30.11.2026: „Subsource noch im manifest und in readme.md verankern").
```
Zeile 3084 (vor dem Entfernen):

```text
        // SR-40 (operator announcement 30.11.2026: „Und bitte prüfen das auch für ss die download marks geschrieben
        // werden"): WriteTrackMark exits when timestamp, fetch and delivery token are all empty — the
        // fifth source had none of the three and therefore wrote NOTHING. Now it records its token.
```
Zeile 3119 (vor dem Entfernen):

```text
        // Betreiberansage 01.12.2026: „Subsource hourly quota exceeded: does not participate in run, no
        // recovery fire." — there is no extra allowance for the hour budget any more, and one fire only
        // the DAY budget: deadline plus 30 to 300 minutes, the later one remains.
```
Zeile 3127 (vor dem Entfernen):

```text
                // Betreiberanweisung 04.12.2026: „Ins Stunden limit um 14:38 gelaufen -> recovery um 16:05
                // bis 16:35" — also 5 Minuten fest und bis zu 30 Minuten Jitter darauf (5..35).
```
Zeile 3135 (vor dem Entfernen):

```text
            // Beispiel des Betreibers: Limit um 14:38 -> Anker 16:00, Feuer 16:05..16:35.
```
Zeile 3166 (vor dem Entfernen):

```text
        // SR-24 (operator instruction 04.12.2026: „Und pause ist verkehrt. Ich will ein Recovery fire, wie
        // fuer das tageslimit auch"): no separate hour special path any more. The empty hour reports
        // "Spent" and runs through the same place as the day limit; the pause branch remains for a
        // source that pauses on its own, and does not create a fire.
```
Zeile 3178 (vor dem Entfernen):

```text
        // SR-24 (operator instruction 04.12.2026): the extra allowance is no longer randomized at the call site,
        // but routed in the collection point from the WINDOW of the answer — "hour" into its own hour fire,
        // everything else into the day coordination. Both call sites (search and fetch) take this path.
```
Zeile 3186 (vor dem Entfernen):

```text
        // ---- SR-23 (operator instruction 01.12.2026: „Wie reagiert mst denn generell auf not found, error,
        // not available. Dementsprechend den Status anpassen"): three cases, three reactions.
```
Zeile 3218 (vor dem Entfernen):

```text
        // ---- SR-23 (operator announcement 01.12.2026: „Quota ist erschöpft wieso steht das da nicht
        // 1800/1800"): the counters appear in EVERY response of the fifth source, even in a 429.
        // It is therefore read BEFORE every status check, and a truly unreadable response keeps
        // its line (KeepsQuota) instead of disappearing with the bar.
```
Zeile 3254 (vor dem Entfernen):

```text
        // ---- SR-23 (operator instruction 01.12.2026: „Die ladder soll auch für hi durchlaufen werden"):
        // the variants are missing like a regular language, so the ladder also runs for them —
        // one own pass per source with hi=1.
```
Zeile 3277 (vor dem Entfernen):

```text
        // ---- SR-25 (operator instruction 01.12.2026: „nur tvst und mst banner entfernen.
        // Vielleicht nicht ganz so scharfe Kriterien", „Log zeile ist ok"): the banner line of the
        // both collection pages is recognized solely by the host name and removed BEFORE the gates.
```
Zeile 3310 (vor dem Entfernen):

```text
        // SR-25 (operator instruction 02.12.2026: „Dann bau so wie geplant"): correction and
        // Bannerbereinigung liegen an EINER Stelle — `PrepareFetchedBytes`, aufgerufen am Eingang
        // of the gates (via `ref`, so the gate judges the bytes written) and in the
        // HI branch. The four old call sites are gone.
```
Zeile 3321 (vor dem Entfernen):

```text
        // SR-25 (operator instruction 02.12.2026: „Bannerzeilen unter expert gui download aus der
        // gui editierbar", „Einlesen nur beim start"): the list is a setting, in the GUI
        // editable under Expert → Download, and is read once at startup.
```
Zeile 3335 (vor dem Entfernen):

```text
        // SR-25 (operator instruction 02.12.2026: „Addicte7ed.com bitte ebenfalls zusammen mit mst und
        // tvst bannern entfernen"): measured 02.12.2026 on 31 files from opensubtitles.com — exactly
        // one bore `Se7enOfNin9 for addic7ed.com` (The Hunting Party S02E06). The line is now dropped
        // along with it, the dialogue next to it remains.
```
Zeile 3351 (vor dem Entfernen):

```text
        // SR-25 (operator instruction 08.12.2026: „Dann f2m in die bannerliste aufnehmen"): measured on the corpus of
        // subf2m.co — 4 of 329 files bore `<font color=#ff0000>[ wWw.F2M.Top ]</font>`.
        // The line exists ENTIRELY in markup: the cleanup removes the `[…]` along with it, after that remains
        // whitespace. A pattern that only matches the cleaned text would be a dead entry — the test
        // below is therefore the real line, not its host name alone.
```
Zeile 3372 (vor dem Entfernen):

```text
        // SR-26 (operator instruction 02.12.2026: „ich will das das plugin resourceneffizent
        // arbeitet. ohne GB an RAM"): ein Lauf nennt seine Kosten selbst — Allokation, lebender
        // heap, working set. Until then, "the plugin needs 1 GB" was a guess from the
        // process memory, which includes Jellyfin's scans; the three numbers separate "expensive"
        // (allocation per run) from "holds memory" (heap, working set).
```
Zeile 3391 (vor dem Entfernen):

```text
        // ---- RS-22_T / SR-28 (operator instruction 03.12.2026: „Ja aber in eine eigene datenbank.
        // Vorhaltezeit 65 tage egal ob erledigt oder nicht. Was gemeldet wurde wird als erledigt
        // markiert." + „Nach 65 tagen raus. Database in den database reset und refresh mit
        // aufnehmen"): Report jobs live in their own file, survive the run and are
        // only marked done after the source accepts.
```
Zeile 3439 (vor dem Entfernen):

```text
        // ---- RS-10 (Betreiber-Befund 06.12.2026: „Das recovery fire berücksichtigt das aber
        // anscheinend nicht", danach „Mein Freund. Lies die Aufgabenstellung"): SR-24 lets four
        // daily limits align to the maximum. Measured on prod at 17:27:08: subsource reported in the
        // SEARCH „Daily request limit reached", but the search direction stood at „hour, 731/1800,
        // Available" — the watcher dropped out before a vote was cast. The daily deadline (0/7200, reset
        // 07.12. 08:09 UTC) only the display component read. In the pot lay only os (23:59:59 UTC), which
        // fire stood at 01:55 local, seven hours before what subsource needs.
```
Zeile 3460 (vor dem Entfernen):

```text
        // ---- RS-06 (Betreiber-Anweisung 06.12.2026: „Ok. 3 strikes"): Non-answer costs one of
        // three strikes, only a source that ITSELF says it can no longer
        // continue. Measured in run 17:12–18:40 on prod: tvsubtitles.net (2 errors in 469 calls) and
        // moviesubtitles.org (0 errors in 33 calls) dropped out after each ONE non-answer for the whole
        // run — both without daily quota; afterwards the run ended at 679 of 1478 titles with
        // „no download source is left".
```
Zeile 3486 (vor dem Entfernen):

```text
        // ---- SR-23 (Betreiber-Korrektur 01.12.2026: „Aber ss resets later actually" und „Wieso steht
        // der hourly Zähler auf null aber recovery at 4am?"): subsource names its daily deadline itself,
        // and the hour line no longer judges with the day.
```
Zeile 3495 (vor dem Entfernen):

```text
        // SR-42 (Betreiberkorrektur 02.12.2026: „Balkendiagramm netto jeweils was für das limit
        // gemeldet wurde"): the daily line takes the source's self-report LITERALLY. The rolled
        // addition no longer stands on the bar — it belongs to the one line „Recovery fire", which the
        // schedule leads (the latest of the pending daily fires, SR-24/SR-24).
```
Zeile 3509 (vor dem Entfernen):

```text
        // SR-42 (Betreiberanweisung 02.12.2026, wörtlich: „Das recovery fire gehört nur in die workers
        // zeile und nur wenn es ansteht. Den Auftrag das da reinzuschreiben hat niemand gegeben"): der
        // Quota box carries NO fire any more — it describes the quota of the source, not our waiting time.
```
Zeile 3534 (vor dem Entfernen):

```text
        // ---- SR-24 (Betreiberanweisung 01.12.2026: „Ja trotzdem auf alle tageslimits beim recovery
        // fire plus 30... 300 minuten ansetzen. Alle 3 os, ss, subdl"): the rolled extra hangs on
        // every daily limit, not just the daily budget of the fifth source.
```
Zeile 3557 (vor dem Entfernen):

```text
        // SR-24 (Betreiberbefund 04.12.2026: „wieso gilt ss noch als on?"): die Teilnahme-Ampel der
        // order counted an UPLOAD direction that the fifth source does not even have — the
        // fallback „file says nothing = on" turned the missing field into a yes. Now a
        // direction only counts if the source supports it.
```
Zeile 3562 (vor dem Entfernen):

```text
        // SR-24 (Betreiberanweisung 04.12.2026: „Auch wenn api requests von subdl aufgebraucht sind bitte
        // ein Recovery fire triggern. Mit dem Zeitpunkt den subdl meldet plus 30 min plus 300 min"): one
        // 429 in SEARCH now asks the SEARCH quota and creates a fire from it — before, the
        // source silently dropped out of the run.
```
Zeile 3574 (vor dem Entfernen):

```text
        // SR-15 (Betreiberbefund 04.12.2026: „Wieso hat ss eigentlich keinen prefer season pack schalter
        // mit funktion text beschreibung wie subdl?"): a VISIBILITY condition speaks the language
        // of the FIELD it controls — a switch answers "true"/"false", only a secret field answers
        // "set"/"not set". The fifth source had `VisibleWhen(packsEnabled, "set")`; the condition was
        // never fulfilled and the switch remained invisible forever.
```
Zeile 3634 (vor dem Entfernen):

```text
        // Betreiberansage 01.12.2026: „Zero hits muss sauber erkannt werden und ist keine Systemstörung"
        // and „Für alle engines". Previously only tvst and msub reported their status; for subsource, os and
        // the main search therefore stood in every summary line with „no answer", although the same runs
        // 87 calls (subsource) and 96 calls (os) showed in their counters. The rule hangs on the
        // ENGINE, not the name: whoever searches also says what it heard.
```
Zeile 3779 (vor dem Entfernen):

```text
        // -----------------------------------------------------------------------------------------
        // Bericht.
        // -----------------------------------------------------------------------------------------
        // ── SR-24 (Betreiberanweisung 04.12.2026: „Gevotet wird das maximum der anstehenden
        // tageslimits von subdl download, subdl api, subsource api daily, ope subtitles daily. Erst max,
        // dann jitter 30 min bis 240 min." / „bitte mit den mettotageslimits ohne jitter. Den jitter
        // dann on top" / „Für stundenlimit subsource ein eigenes recovery fire einführen… 13:22 ->
        // Recovery zwischen 15:05 und 15:35"): two pots per direction.
```
Zeile 3816 (vor dem Entfernen):

```text
        // (3) The operator's example: exhausted at 13:22 -> anchor 15:00 -> fire 15:05..15:35.
```
Zeile 3870 (vor dem Entfernen):

```text
        // (7) Die Workers-Zeile (Betreiberfrage 04.12.2026: „Und gibt es eine statuszeile unter workers
        // dafür und geht die ampel auf defer?"): yes — GetPendingFires takes the EARLIER of the two pots per direction,
        // both pots, from them ScribeStatusController bakes the light (Deferred/DeferUntil), and the reason
        // belongs to the pending pot. Previously PendingFireReason only read the daily fire: if only the
        // hour was pending, the line carried an appointment without cause.
```
Zeile 3880 (vor dem Entfernen):

```text
        // ── SR-24 (Betreiberanweisung 02.12.2026: „Jitter für ss bitte ausreichend auf 15 bis 45
        // Minuten wählen. Jitter für os und subdl bleibt bei 30..300 Minuten"): two windows, not one.
```
Zeile 3888 (vor dem Entfernen):

```text
        // SR-24 (Betreiberanweisung 04.12.2026: „Erst max, dann jitter 30 min bis 240 min"): das obere Ende
        // the DAILY fires drop from 300 to 240 minutes; rolling happens after the vote, once.
```
Zeile 3903 (vor dem Entfernen):

```text
        // -----------------------------------------------------------------------------------------
        // ── SR-27 (Operatoranweisung 03.12.2026, „beim Anlegen pruefen, ob die gefundene Serie das
        // Jahr ueberhaupt fuehrt"): the series list of the page carries NO year, the page search does.
        // Gemessen 03.12.2026: „Trinity“ (Nr. 531, 2009-2009) und „Trinity Blood“ (Nr. 4272,
        // 2005-2026) — our medium is "Trinity" from 2026.
```
Zeile 5284 (vor dem Entfernen):

```text
            // The defaults are the operator's (CF-13): download on, upload off.
```
Zeile 5566 (vor dem Entfernen):

```text
        // SR-29 (operator finding 20.12.2026: „Ja Connections ampel nachziehen"): addic7ed.com now has
        // now its own tile — the status block of the page carries nine lights, in seat order
        // (SR-30). The traffic light is the reachability of the page: no account, no key.
```
Zeile 6498 (vor dem Entfernen):

```text
        // SR-36 / SR-38 (Betreiberanweisung 24.12.2026: "1 und 3"): addic7ed remembers what the
        // page itself said, and leaves a title alone for the rest of the run after two empty answers.
        // For SR-36 the test bench plugs in the shelf the way production does.
```

## scripts/tests/stopfire/Program.cs

Zeile 39 (vor dem Entfernen):

```text
// Persisted: a restart must not resurrect a fire the operator cancelled.
```
Zeile 98 (vor dem Entfernen):

```text
// --- UP-29 (operator finding 15.11.2026): a library-scan deferral is a SCHEDULED FIRE ----------
// "defer um 15 min taucht nirgendwo auf, stattdessen defer auf den alten anchor". What the user saw:
// the page paired a FRESH attempt with the PREVIOUS run's cause, because the reason came from the
// worker row while the moment came from the fire, and the 15-minute wait was an in-process timer that
// re-ran the ARRIVAL cycle (measured live: fired 03:53:10 into "event — no arrivals collected — no
// run" while the deferred download never resumed).
```
Zeile 187 (vor dem Entfernen):

```text
// --- UP-29: the SAME rule for the maintenance slots -------------------------------------------
// Operator order 15.11.2026: "that should have been the case long ago". Database refresh, OSHash refresh and the
// upload postprocessing defer for one cause — a busy run lock — and they wore the previous run's text
// beside a fresh moment just like the direction rows did.
```

## scripts/tests/subf2m/Program.cs

Zeile 265 (vor dem Entfernen):

```text
// LG-06 (operator, 14.12.2026: "The ZIP file count still does not work"): the engine returns ONE episode,
// but its answer must name the container — otherwise the run counts the season ZIP as one file with one subtitle.
```
Zeile 283 (vor dem Entfernen):

```text
// LG-06 (operator, 14.12.2026: "That is how it was meant from the start"): a fetched container counts
// as ONE file with its entries, even when the wanted episode was not in it. Two paths:
// fresh from the network and from the store — both report the container, neither vanishes.
```

## scripts/tests/tvsubtitles/TvSubtitlesRun.cs

Zeile 12 (vor dem Entfernen):

```text
// TM-10_T / TM-10-TM-10 (operator order 15.11.2026): the tvsubtitles.net client is driven with the
// pages the site actually served (fixtures/, captured 15.11.2026), never with the live site — a suite
// that touches the network cannot tell a broken parser from a broken day on their side.
```
Zeile 154 (vor dem Entfernen):

```text
        // ---- 2. the comment: three lines, the author stays out -----------------------------------
        // UP-35 (Operator-Vorgabe 17.11.2026): "Imdb: xxx / tmdb: xxx" / "SxxEyy: Tvshow title/
        // Episode Title" / "Year" — offizielle Schreibweise IMDb/TMDb, kein Client-Tag.
        // UP-17 (Operator 28.12.2026): "Ist ok so. Einarbeiten bitte" — the full release name is appended
        // as the last part when it is present; without it the comment stays as before.
```
Zeile 410 (vor dem Entfernen):

```text
        // ---- 5b. TM-16: post-creation search — several attempts, fresh, with wait time -----
        // The operator measured that the id is ready immediately, but the search can be empty at that moment.
        // Therefore after the POST it is queried up to four times, always fresh (without
        // shelf), with 1 s / 2 s / 4 s pause.
```
Zeile 648 (vor dem Entfernen):

```text
        // ---- Season in the fixture, judged by what the site actually serves -----------------------
        // Operator 17.11.2026: "season into fixture and check that tvst does the right thing". The
        // pages below are season 1 of The Sample (show 512), captured page by page on 17.11.2026 and
        // stored byte for byte. Nothing here builds its own HTML: the parser is asked the questions a
        // real run asks, and the release column answers the one that was wrong until TM-15 — the site
        // prints the uploader's GROUP there, not a file name. The single entry that does carry a file
        // name is our own upload from before that fix, and it is the reason the group is sent.
```
Zeile 842 (vor dem Entfernen):

```text
        // ── TM-26: the client rides along on every request to the site ─────────────────
        // Operator order 16.11.2026: "Then let's simply send the client along to tvst."
```
Zeile 933 (vor dem Entfernen):

```text
        // --- ST-29: the season-ZIP toggle of this source -------------------------------------------
        // Operator statement 22.11.2026: "Season zip toggle also for tvst". Off does NOT mean "no
        // container", but "single path first": with PreferSeasonZip=false the season ZIP must not
        // even be fetched (no season fetch, no ZIP fetch); the episode page delivers.
```
Zeile 1020 (vor dem Entfernen):

```text
        // --- SR-08: the three stages WITHIN tvst -------------------------------------------
        // Operator instruction 2026-11-21: "Within tvst first season zip, then single, then hi."
        // The stages are visible in the requests AND in the order of hits; both are
        // measured here with one handler that records every request in order.
```
Zeile 1123 (vor dem Entfernen):

```text
        // --- SR-10: the season ZIP lives in the shared archive cache, serving EVERY engine ---------
        // Operator decision 2026-11-21: "prefer tvst season packs and cache them too",
        // today confirmed: the same cache for all sources, own key space per source, the same
        // two GUI fields for deadline and size as properties of the cache, each engine for itself.
```
Zeile 1175 (vor dem Entfernen):

```text
        // CF-22 (operator 2026-11-26: "That was not the design"): the memo carries names and
        // numbers, no bytes. Whoever needs the content fetches it via the member — from disk.
```
Zeile 1261 (vor dem Entfernen):

```text
        // RS-18_T / RS-18 (operator instruction 2026-12-09: "Memo duration seems a bit long to me.
        // I'd say refetch interval minus 3 h dynamically"): a failure that is the site's ANSWER —
        // "the season carries no ZIP for this language" — is remembered. Always within a run,
        // beyond the run only with cadence (and then cadence minus three hours).
```
Zeile 1337 (vor dem Entfernen):

```text
        // RS-17_T / RS-17 (operator instruction 2026-12-09: "If de is not listed by tvst at all
        // in the overview"): the season page names the languages available per episode. If the
        // wanted one is missing, the single path is just as hopeless as the pack — and is not asked.
```
Zeile 1348 (vor dem Entfernen):

```text
        // The core of the operator instruction "First see what is there, then access": the zip button is
        // NOT pressed at all when the overview does not list the language.
```
