## The envelope store

The audio fit needs the loudness of the file, one value per 20 ms frame. Decoding it is the expensive half of the
work: measured on 05.12.2026 a single audio fit took a median of 22 s, at least 14 s and at most 73 s, and a file has
several candidates. The envelope depends on the file and the track, never on the subtitle, so it is decoded once.

### Its own file, beside the state

The envelopes live in `audio-fit.sqlite` beside the state database, in a table of their own, and the state reset does
not touch that file: an envelope is a consumable, and clearing verdicts, locks and counters must not cost a decode.
The key is path, size, modification time and track, so a replaced file finds no entry of its own and simply misses.
It holds roughly 144 KB per hour of material before packing.

### Packed, and measured packed

Each envelope is a small header and one little-endian float per frame, packed with GZip before it is written
(F-M915). Rows of the old, unpacked form stay readable, and the ceiling measures the **packed** size, because that is
the space on disk. Measured on the test bench: 70.104 values took 246.533 bytes packed instead of 280.428 bytes raw,
88 per cent.

### Three days, 128 MB

The defaults are three days and 128 MB, and both are switches of the plugin. Pruning runs in two places: after every
write, and in the Database Refresh, which runs whether or not anything is downloaded. The second place is what keeps
an idle store from holding its old entries forever. First everything older than the retention goes, then the oldest
rows until the sum is under the ceiling. The store is fail-open: any read or write error counts as a miss, and a
damaged store may never hold up a fetch.

