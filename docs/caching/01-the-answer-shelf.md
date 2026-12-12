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
`Written` and `TtlSeconds`. The scope names the source and the kind of question (`tmdb:search`, `subsource:page`,
`subdl:search`, `fact:id-stated`); the key names the question. For an address the key is host, path and query
without the credential — SubDL and TMDb pass it as a parameter, subsource and OpenSubtitles as a header.

### The lifetime is a column, not a constant

A fact lives by the kind of question: an identifier TMDb stated lives 365 days, one guessed from a title and a year
30 days, anything else 180 days. An answer that found nothing lives 30 minutes, because a title or a subtitle that
does not exist yet may exist soon. A raw answer lives one day after a TMDb search, three days otherwise, one hour
one hour for a SubDL or OpenSubtitles search, and 30 minutes for both a subsource title lookup and a subsource page.
The subsource title lookup is deliberately short: it carries one entry per season, so a long lifetime would hide
a new season for as long as it lasts. Half an hour covers a whole run and hides a new season for no longer than that.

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

