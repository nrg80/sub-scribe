## What a store is, and what it is not

A store has a key, a retention counted from the last use and a ceiling; a retention of `0` or a ceiling of `0`
switches it off. Every lookup is answered by the store first and by the world second, and every write happens only
after the world answered successfully. Nothing unsuccessful is ever written: a failed fetch, a failed extraction or
an empty body leaves no entry, so a transient fault cannot poison a store and the next run is free to try again.

## The answer shelf

Jellyfin, TMDb and the sources count differently, and every conversation between them needs an identifier, so the
plugin asks TMDb constantly. Measured over one day: 1.221 requests against 305 different addresses, of which 916
were repeats, with one series asked twenty-one times and one film nineteen times, sometimes twice within a second.
The same shape repeats on the subtitle sources: one run asked subsource.net 231 times for 45 distinct titles and
seasons, because the source answers per season and the run asks per episode.

### One shelf for every interface

The shelf keeps answers for four interfaces — TMDb, SubDL, OpenSubtitles and subsource.net — in one file beside the
plugin database: `api-search-cache.sqlite`, one table `answer` with `Scope`, `Key`, `Body`, `Bytes`, `Hits`,
`Written` and `TtlSeconds`. The scope names the source and the kind of question (`tmdb:search`, `answer:subdl:1`,
`answer:tvsubtitles:1`, `fact:id-stated`); the key names the question. For an address the key is host, path and query
without the credential — SubDL and TMDb pass it as a parameter, subsource and OpenSubtitles as a header.

### The lifetime is a column, not a constant

A fact lives by the kind of question: an identifier TMDb stated lives 365 days, one guessed from a title and a year
30 days, anything else 180 days. An answer that found nothing lives 30 minutes, because a title or a subtitle that
does not exist yet may exist soon. A lifetime follows the KIND of question, not the source (F-M989): a search answer lives **60 minutes**, a page
or detail answer **120 minutes**, an empty answer **30 minutes**, an identifier the source stated **30 days**, one
we guessed **7 days**. The earlier values were grown rather than measured. A subsource lookup lived
30 minutes, SubDL and OpenSubtitles one hour, TMDb one and three days. The shortest of them forced a second run
in the same hour to pay for the same question twice. The one exception that stays uneven is the empty answer: it
must expire sooner than a hit, or "nothing found" outlives the upload it hides.

### The parsed answer, and the page that carried it (F-M989)

Two layers keep two different things. The handler keeps **raw answers** for addresses it knows; above it, a
decorator around the download endpoints keeps the **parsed** answer — the offer list a search produced, for API
sources and HTML sources alike, under the key of the question and the parser version. The second layer is the one
that matters for the three sites without an interface: their search page is 150–300 KB of menus, graphics and a
session marker, and its charset depends on the language, while the answer is a few kilobytes of `SubtitleHit`.
Keeping the parse removes the charset question, the session question and the size question at once, and a
corrected parser reaches every entry immediately because its version is part of the key.

### The key is as wide as the source can answer (F-M994, F-M1118)

The key names the question, but not every part of it: the language is asked **once** for all target
languages of the run and narrowed afterwards, and a source that offers no season pack asks pack and
single under one key (F-M1118). What a source cannot answer differently must not split the stored
answer. The episode stays in the key unless the source takes the season alone (`SearchTakesSeasonAlone`);
wyzie.io cannot, because `season` without an episode answers `400` (measured 20.12.2026).

### One key, one question at a time (F-M1119)

A miss is not a licence to ask again. Measured on production on 20.12.2026: two workers read a miss for
the same key within 1,7 s and both spent a request, because the row is only written once the source has
answered. The wrapper now keeps the running question per key: the second caller waits for that answer
and narrows it for itself, so one key costs one request per window however many workers want it. The
running entry ends in every case — an error is passed on to the waiters rather than leaving them hanging.

### State is not an answer

Quota, remaining requests and rate limits are never stored. They change with every request, and a stored state is
a number from yesterday that a run would then decide on. This is the same rule that the statistics row needed on
12.12.2026: read the row, never a copy of it.

### One rule since 12.12.2026: the parsed answer, not the response (F-M991)

The shelf holds one kind of entry for the subtitle sources: the PARSED answer. A raw JSON body next to it was a
second copy of the same fact, with its own lifetime, its own key and its own age, and the two could disagree.
HTML and JSON are treated alike now — what is kept is the result after reading, never the response. Only the
identifier answers of TMDb stay raw, because they are read as a fact (year, runtime, mapping) and carry no title
search.

### What it will not store

Downloads and anything that is not a GET stay out. A subtitle file is a file, not an answer, and belongs in the
archive store. A body above 512 KB is refused for the same reason. A host without a rule in the handler's policy
table is asked and never kept, so a fifth source inherits nothing silently.

### The ceiling, the refresh and the reset

The ceiling is 128 MB over all rows, and the file is the ceiling: a trim deletes expired rows first, then the
oldest row until the total fits. The database refresh calls that trim, folds the file with `VACUUM`, and removes
the retired `tmdb-cache.sqlite` seven days after the move, so the old file stays as a way back until the new one
has proven itself. A reset empties the table and folds the file; the file stays, because the shelf is not the
switch.

### It still never closes a title

The shelf keeps a memory mirror of facts only, capped at 5000 entries, so a run over a season does not read the
disk for every episode; raw answers are never held in memory. And the ladder still compares how often the shelf
answered before and after its attempts: a run in which only the shelf spoke counts the attempt but does not close
the title, because an old answer is not a verdict about today.


### Once per run, and once a week

A download run writes into three stores: packs into the archive, audio signatures into the quality store,
and answers into the shelf. All three are trimmed in the run's `finally`, so a run that dies still leaves
its stores in order (F-M964). The weekly database refresh does the same three and folds the shelf with
`VACUUM`, which is the only step that returns space to the file system. A store that nobody writes into
does not grow, so the missing trim in that week costs nothing.

### How to watch it

Every question leaves one line at debug level: `hit` with scope, shortened key, age in minutes and bytes, `miss`
with its reason, `stored` with bytes and lifetime. A run writes hundreds of these, so they stay off the info level.
At the end of a download or upload run one info line sums hits, misses and writes per scope, with rows and megabytes;
the counters start again with every run (F-M965).

### Who joins

A new source joins the shelf with one entry in the handler's policy table — host, path, lifetime. The
list is in [ENGINE-INTEGRATION.md](ENGINE-INTEGRATION.md), together with the rest of the integration work.
A source without an entry is asked every run and stored never; that is deliberate.

