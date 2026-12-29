## 20. References

- Plugin template: github.com/jellyfin/jellyfin-plugin-template
- Reference plugin (download): Jellyfin OpenSubtitles plugin
- SubDL API: `https://api.subdl.com`

**F-M346:** The download's filename fallback is the last resort — it runs only when an item has no id at
all — and there it **confirms instead of guessing**. An IMDb id stated in the name (`tt` plus seven to
nine digits, the way uploaders write it: "The Counterfeiters 2007 tt0813547 sqi") is looked up through
`/find/{id}` and used **only when the title route agrees with it**. A contradiction is logged and
neither route is trusted. Reason: measured on 1224 real SubDL names, the id is the one part of a name
that survives every title variant — a translated title cannot be found by text search at all ("Tan Thuy
Hoang" is the Vietnamese title of "Qin Shi Huang"). One measured entry stated an id belonging to
a different film than its own title. The id is also stripped from the title, so a name never becomes one.

**F-M347:** A **series** whose name states season and episode but no year is resolved through the
**episode itself**: for the first few search candidates the plugin asks `tv/{id}/season/{s}/episode/{e}`
and accepts the first candidate that really carries that episode. No candidate with it means no
resolution. Reason: measured on 1224 names, **61 of 70 series names carry no year**, so the strict
title+year test cannot run for them, and the loose route's first hit was right only **4 of 14** times. A
**film** without a year stays unresolved for the same reason — never TMDb's most popular namesake. The
the loose first hit does not occur in the fallback; it still serves the Jellyfin-title rung.

**F-M348:** A parsed title that still carries brackets or percent signs is **not a title**, and the
fallback refuses it (54 of 1224 measured names), while leading bracket labels (`[NETFLIX]`,
`[Crunchyroll]`, `[cFpR]`) are stripped from the title (73 measured). Keeping one made the title search
miss.

**F-M349:** Names that dress their letters in presentation forms (mathematical alphanumerics, fullwidth)
are folded with Unicode **NFKD** before parsing — but **only when such a character is present**, so
ordinary names pass through byte-identical. Reason: the bold digits in
"[𝐜𝐅𝐩𝐑] 𝐃𝐀𝐅𝐓 𝐒𝐓𝐀𝐓𝐄 (𝟐𝟎𝟐𝟒) 𝐏𝐑𝐈𝐌𝐄 - 𝐓𝐛𝐕" are a year to no pattern, and such a name yielded the whole
string as title and no year (measured: **0 of 12** resolved). The check is a surrogate test, not a
regex:.NET's regex engine has no `\U` escape, and the first version threw at type-initialisation time —
caught by the harness, not by the build.

the plugin's own parser (reached by reflection, since the parser is internal), plus source assertions for
the wiring. The series route, the strict title+year route, the confirmation of an id stated in the name,
the refusal of a contradiction, the refusal of an unusable title, the episode call in the resolver and
the gate in front of the fold. The fold checks skip themselves on a runtime without ICU instead of
failing, because normalization is a globalization feature.

