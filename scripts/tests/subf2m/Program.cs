using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using Jellyfin.Plugin.SubScribe.Sources;
using Jellyfin.Plugin.SubScribe.Sources.Subf2m;
using Microsoft.Extensions.Logging.Abstractions;

// SR-29_T4 / SR-29: subf2m.co has no interface — the whole route is HTML. The test checks the READER
// against stored pages and against HTML that mimics the shape of the page. No network, no credentials.
string folder = AppContext.BaseDirectory;
int failures = 0;
int checks = 0;

void Check(bool ok, string title, string? finding = null)
{
    checks++;
    if (!ok)
    {
        failures++;
        Console.WriteLine("  FAIL  " + title + (finding is null ? string.Empty : "  [" + finding + "]"));
        return;
    }

    Console.WriteLine("  OK    " + title);
}

string Read(string name) => File.ReadAllText(Path.Combine(folder, "fixtures", name));

// ---------------------------------------------------------------------------------------------
// 1. Search: an IMDb identifier resolves exactly, and the seasons appear as separate pages.
// ---------------------------------------------------------------------------------------------
Console.WriteLine("(1) Search and season selection — the page names seasons (SR-29)");

string search = Read("suche_tt33043892.html");
var hits = Subf2mClient.ParseHits(search);
Check(hits.Count > 0, "the search page yields target pages (" + hits.Count + ")");

string? season1 = Subf2mClient.SelectPage(hits, 1, "Dexter: Resurrection");
string? season2 = Subf2mClient.SelectPage(hits, 2, "Dexter: Resurrection");
Check(season1 is not null && season1.Contains("-season-1", StringComparison.Ordinal),
    "season 1 is found via the digit", season1 ?? "null");
Check(season2 is not null && season2.Contains("-season-2", StringComparison.Ordinal),
    "season 2 is found via the digit", season2 ?? "null");

// 1c. A movie appears twice on the page: as a full page and as an empty shell with the year.
// Measured 09.12.2026: the-matrix-1999 had 0 entries in every language, the-matrix 47 Arabic ones.
// The search lists the shell first, so the full page must come first (SR-26).
var movieHits = Subf2mClient.ParseHits(Read("suche_the_matrix_1999.html"));
IReadOnlyList<string> moviePages = Subf2mClient.PageCandidates(movieHits, null, "The Matrix");
Check(moviePages.Contains("the-matrix") && moviePages.Contains("the-matrix-1999"),
    "both pages of the same movie are candidates", string.Join(" | ", moviePages));
Check(moviePages.Count > 0 && moviePages[0] == "the-matrix",
    "the full page stands before the empty shell", moviePages.Count > 0 ? moviePages[0] : "empty");
Check(Subf2mClient.SelectPage(movieHits, null, "The Matrix") == "the-matrix",
    "the first query goes to the full page, not the shell");

// 1d. Searching happens exclusively with the IMDb identifier (SR-26) — never with the title.
Check(Subf2mEngine.SearchQueries("tt0133093").SequenceEqual(new[] { "tt0133093" }),
    "the search term is the IMDb identifier, never the title");
Check(Subf2mEngine.SearchQueries(null).Count == 0 && Subf2mEngine.SearchQueries("   ").Count == 0,
    "without identifier no search happens — no title guessing");

// The page also spells out seasons ("-seventh-season") and returns them in arbitrary order —
// the digit is missing there. Measured on Game of Thrones: the hit list starts with the seventh season.
string spelledOut = """
<h2>Popular</h2>
<a href='/subtitles/game-of-thrones-seventh-season'>Game of Thrones</a>
<a href='/subtitles/game-of-thrones-first-season'>Game of Thrones</a>
<a href='/subtitles/game-of-thrones-third-season'>Game of Thrones</a>
""";
var got = Subf2mClient.ParseHits(spelledOut);
string? first = Subf2mClient.SelectPage(got, 1, "Game of Thrones");
string? seventh = Subf2mClient.SelectPage(got, 7, "Game of Thrones");
Check(first == "game-of-thrones-first-season",
    "season 1 is found despite spelled-out names", first ?? "null");
Check(seventh == "game-of-thrones-seventh-season",
    "season 7 is found via the ordinal word", seventh ?? "null");
Check(Subf2mClient.SelectPage(got, 9, "Game of Thrones") is null,
    "a season the page does not carry yields no page (no guessing)");

// ---------------------------------------------------------------------------------------------
// 2. The entries of a language page: rating, episode identifier, container hint.
// ---------------------------------------------------------------------------------------------
Console.WriteLine("(2) Entries of a language page — rating and container (SR-29)");

string page = Read("langseite_en.html");
var entries = Subf2mClient.ParseEntries(page, "dexter-resurrection-season-1-2025", "english");
Check(entries.Count == 31, "the English language page carries 31 entries (" + entries.Count + ")");
int goodCount = entries.Count(e => string.Equals(e.Rating, "good", StringComparison.OrdinalIgnoreCase));
Check(goodCount == 17, "17 of them are rated good (" + goodCount + ")");
Check(entries.All(e => e.LanguageText.Length > 0),
    "every entry names its language in full");
Check(entries.All(e => e.Id.Length > 0 && e.Slug == "dexter-resurrection-season-1-2025"),
    "every entry carries its identifier and the target page slug");

var withEpisode = entries.Where(e => e.Episodes.Count > 0).ToList();
Check(withEpisode.Count > 0 && withEpisode.All(e => e.Episodes.All(f => f.StartsWith('S') && f.Contains('E'))),
    "episode identifiers are read (" + withEpisode.Count + " entries with SxxExx)");

// A container is NOT detectable by the name count — measured: "S01.COMPLETE" names ONE name and
// contains TEN files, "s01e06.1080p" names two names for THE SAME file. The hint here is only
// a preselection; the truth is told by the ZIP on fetch.
string container = """
<li class='item'>
  <a href='/subtitles/example-series/english/4242/download'>download</a>
  <ul><li>Example.Series.S01.COMPLETE.1080p</li></ul>
  <span class='rate good'>good</span>
  <span class='language farsi-persian'>English</span>
</li>
""";
var b = Subf2mClient.ParseEntries(container, "example-series", "english");
Check(b.Count == 1 && b[0].SeasonPackHint && b[0].Releases.Count == 1,
    "a season name counts as a container hint, although it names only ONE name",
    b.Count == 1 ? b[0].Releases.Count + " name(s), hint=" + b[0].SeasonPackHint : "not read");
Check(Subf2mClient.EpisodesFrom("Series.S02E07.1080p.WEB").SequenceEqual(new[] { "S02E07" })
      && Subf2mClient.EpisodesFrom("Series.3x12.HDTV").SequenceEqual(new[] { "S03E12" }),
    "SxxExx and NxNN are both read as SxxExx");

// ---------------------------------------------------------------------------------------------
// 3. The trap: an unknown language code returns the WHOLE movie list (measured on
//    /subtitles/avatar/farsi-persian -> 806 entries, every one says "Serbian").
// ---------------------------------------------------------------------------------------------
Console.WriteLine("(3) Language check — the unknown code is not a hit (SR-29)");

var foreign = Subf2mClient.ParseEntries("""
<li class='item'>
  <a href='/subtitles/avatar/farsi-persian/1/download'>download</a>
  <ul><li>Avatar.2009.Serbian</li></ul>
  <span class='language farsi-persian'>Serbian</span>
</li>
""", "avatar", "farsi-persian");
Check(foreign.Count == 1, "the reader does not find the foreign path (it checks <slug>/<language>/<id>)",
    foreign.Count + " entry/entries");
Check(Subf2mClient.LanguageMatches(
        new[] { new Subf2mEntry("1", "avatar", "korean", Array.Empty<string>(), "good", "Serbian") },
        "korean") == false,
    "an entry that says Serbian does not count as Korean");
Check(Subf2mClient.LanguageMatches(entries, "english"),
    "the English page counts as English");
Check(Subf2mClient.LanguageMatches(Array.Empty<Subf2mEntry>(), "korean"),
    "an empty language page is not read as a contradiction");

// ---------------------------------------------------------------------------------------------
// 4. The language table: 59 codes, harvested — with the page's errors.
// ---------------------------------------------------------------------------------------------
Console.WriteLine("(4) Language table — 59 codes from the harvest (SR-29)");

Check(Subf2mLanguages.Supported.Count == 59,
    "the table carries 59 codes (" + Subf2mLanguages.Supported.Count + ")");
Check(Subf2mLanguages.ToSite("fa") == "farsi_persian",
    "Persian carries an UNDERSCORE — farsi_persian is the page", Subf2mLanguages.ToSite("fa") ?? "null");
Check(Subf2mLanguages.ToSite("zh-TW") == "big_5_code",
    "traditional Chinese is big_5_code", Subf2mLanguages.ToSite("zh-TW") ?? "null");
Check(Subf2mLanguages.ToSite("zh") == "chinese-bg-code",
    "simplified Chinese is chinese-bg-code", Subf2mLanguages.ToSite("zh") ?? "null");
Check(Subf2mLanguages.ToSite("DEU") == "german",
    "the ISO token DEU lands on german", Subf2mLanguages.ToSite("DEU") ?? "null");
Check(Subf2mLanguages.ToSite("Korean") == "korean",
    "a spelled-out name lands on its code", Subf2mLanguages.ToSite("Korean") ?? "null");
Check(Subf2mLanguages.FromSite("ukranian") == "UKR",
    "the page's error (ukranian) is read back", Subf2mLanguages.FromSite("ukranian") ?? "null");
Check(Subf2mLanguages.FromSite("Farsi/Persian") == "FAS",
    "the spelled-out Farsi name is read back", Subf2mLanguages.FromSite("Farsi/Persian") ?? "null");
Check(Subf2mLanguages.ToSite("klingon") is null,
    "a language the page does not carry yields null (no guessed code)");

// ---------------------------------------------------------------------------------------------
// 5. The handle: everything the fetch needs is in it (the flow passes NO episode onwards).
// ---------------------------------------------------------------------------------------------
Console.WriteLine("(5) The handle carries slug, language, identifier and episode (SR-29)");

string handle = Subf2mEngine.Handle("dexter-resurrection-season-1-2025", "english", "3629288", 3);
bool readable = Subf2mEngine.TryParseHandle(handle, out string hslug, out string hlanguage,
    out string hid, out int hepsisode);
Check(readable && hslug == "dexter-resurrection-season-1-2025" && hlanguage == "english"
      && hid == "3629288" && hepsisode == 3,
    "the handle comes back complete", handle);
Check(Subf2mEngine.TryParseHandle("subdl:123", out _, out _, out _, out _) == false,
    "a foreign handle is rejected (the engine does not guess)", "subdl:123");

// ---------------------------------------------------------------------------------------------
// 6. Capabilities: no upload, no report, container yes — and the seat via tvst.
// ---------------------------------------------------------------------------------------------
Console.WriteLine("(6) Capabilities and seat (SR-29)");

Check(!Subf2mEngine.Seat.CanUpload && !Subf2mEngine.Seat.CanReport,
    "no submission and no report path (the page is pure output)");
Check(Subf2mEngine.Seat.CanOfferSeasonPacks && !Subf2mEngine.Seat.CanSeasonPacks,
    "season archive yes, but not in the upload slot (SR-05)");
// SR-29: there is no longer a capability that distributes the fetch path — every source fetches itself.
Check(typeof(Jellyfin.Plugin.SubScribe.Sources.SourceCapabilities).GetProperty("OwnsArchiveFetch") is null,
    "SR-29: the fetch-path capability is removed from the source contract");
Check(typeof(Jellyfin.Plugin.SubScribe.Sources.Subdl.SubdlEngine).GetProperty("Seat") is not null
      && Jellyfin.Plugin.SubScribe.Sources.Subdl.SubdlEngine.Seat.IsMainSearch,
    "SR-29: SubDL only carries its ROLE (main search), no special fetch path");
Check(Subf2mEngine.Seat.Tab == "subf2m" && Subf2mEngine.Seat.DisplayName == "subf2m.co",
    "tab short, card with full name", Subf2mEngine.Seat.Tab + " / " + Subf2mEngine.Seat.DisplayName);

var fields = Subf2mEngine.Declared.Select(x => x.Key).ToList();
Check(fields.SequenceEqual(new[] { "downloadEnabled", "packsEnabled", "preferSeasonZip", "goodTagOnly" }),
    "the four switches are in this order", string.Join(", ", fields));
Check(Subf2mEngine.Declared.Single(x => x.Key == "goodTagOnly").Default == "false",
    "the good filter is OFF by default (announcement 09.12.2026)");
Check(Subf2mEngine.Declared.Single(x => x.Key == "preferSeasonZip").Help
      == "Takes the season pack instead of single episodes.",
    "the help text is the same as on the SubDL and tvst cards");

// SR-29 (i): the container switch fallback is the source DEFAULT, not the upload slot.
// Measured in prod on 12.4.2.44: the card showed `packsEnabled`, but the capabilities said
// `CanOfferSeasonPacks: false`, because `seasonPacks` (upload slot, always off for this source) stood as
// the fallback — every container dropped out of the offer. Here the source stands without a switch file.
// SR-29 (k): without `UsesEngineEndpoint` the source drops out of the run's question order
// (filter `EndpointFor(...) is { Wired: true }`) — it shows green but is never asked.
Check(Subf2mEngine.Seat.UsesEngineEndpoint,
    "SR-29 (k): the source reports its engine endpoint, otherwise it silently drops out of the run");
// SR-29: the archive cache is filled by this engine from its context (checked in `sources`, SR-34).

var ctx = new SourceEngineContext(new HttpClient(), NullLogger.Instance, TimeProvider.System);
var withoutSlot = new Subf2mEngine(null, ctx, seasonPacks: false);
Check(withoutSlot.Capabilities.CanOfferSeasonPacks,
    "SR-29 (i): the fallback follows the default (on), not the upload slot",
    "CanOfferSeasonPacks=" + withoutSlot.Capabilities.CanOfferSeasonPacks);
Check(withoutSlot.PreferSeasonZip,
    "SR-29 (i): the preference for the season archive is also on by default",
    "PreferSeasonZip=" + withoutSlot.PreferSeasonZip);


// SR-29 (l): the subf2m.co container moves into the SHARED store. Before, there was not a single
// `Put` in the whole Subf2m folder — the read part was dead code and every season ZIP was loaded anew
// per episode. The probe here is the path itself: a network mock delivers two episodes in ONE ZIP,
// then the second episode is fetched. If the mock handler counts more than once, the container was not stored.
byte[] zipWithTwoEpisodes;
using (var memory = new MemoryStream())
{
    using (var writer = new System.IO.Compression.ZipArchive(memory, System.IO.Compression.ZipArchiveMode.Create, true))
    {
        foreach (string name in new[] { "Show.S01E01.srt", "Show.S01E02.srt" })
        {
            using Stream s = await writer.CreateEntry(name).OpenAsync().ConfigureAwait(false);
            byte[] content = System.Text.Encoding.UTF8.GetBytes(
                "1\r\n00:00:01,000 --> 00:00:02,000\r\n" + name + "\r\n");
            await s.WriteAsync(content).ConfigureAwait(false);
        }
    }

    zipWithTwoEpisodes = memory.ToArray();
}

var storeDirectory = Path.Combine(Path.GetTempPath(), "subf2m-t564-" + Guid.NewGuid().ToString("N"));
var store = new Jellyfin.Plugin.SubScribe.Api.ArchiveDiskCache();
store.Configure(storeDirectory, 1, 4);
var mock = new ZipMock(zipWithTwoEpisodes);
var ctxWithStore = new SourceEngineContext(
    new HttpClient(mock), NullLogger.Instance, TimeProvider.System, ArchiveCache: store);
var engineWithStore = new Subf2mEngine(new Subf2mClient(ctxWithStore.Http), ctxWithStore, seasonPacks: false);

SourceFetchAnswer firstEpisode = await engineWithStore
    .FetchAsync(new SourceFetchRequest(Subf2mEngine.Handle("show", "english", "4242", 1)), CancellationToken.None)
    .ConfigureAwait(false);
Check(firstEpisode.HasBytes && !firstEpisode.ServedFromCache && mock.Requests == 1,
    "SR-29 (l): the first fetch pulls the container from the network",
    "Requests=" + mock.Requests);
// LG-06 (operator, 14.12.2026: "The ZIP file count still does not work"): the engine returns ONE episode,
// but its answer must name the container — otherwise the run counts the season ZIP as one file with one subtitle.
Check(firstEpisode.ContainerSubtitles == 2,
    "LG-06: the engine names the entries of the container it opened",
    "container=" + firstEpisode.ContainerSubtitles);
Check(store.TryGet("subf2m-show-english-4242.zip", out byte[]? stored) && stored is { Length: > 0 },
    "SR-29 (l): after the first fetch the ZIP is in the shared store");

SourceFetchAnswer secondEpisode = await engineWithStore
    .FetchAsync(new SourceFetchRequest(Subf2mEngine.Handle("show", "english", "4242", 2)), CancellationToken.None)
    .ConfigureAwait(false);
Check(secondEpisode.HasBytes && secondEpisode.ServedFromCache && mock.Requests == 1,
    "SR-29 (l): the second episode comes from the store without a new request",
    "Requests=" + mock.Requests + " fromStore=" + secondEpisode.ServedFromCache);
Check(secondEpisode.ContainerSubtitles == 2,
    "LG-06: the path from the store also names the entries of the container",
    "container=" + secondEpisode.ContainerSubtitles);

// LG-06 (operator, 14.12.2026: "That is how it was meant from the start"): a fetched container counts
// as ONE file with its entries, even when the wanted episode was not in it. Two paths:
// fresh from the network and from the store — both report the container, neither vanishes.
var freshStore = new Jellyfin.Plugin.SubScribe.Api.ArchiveDiskCache();
string freshDirectory = Path.Combine(Path.GetTempPath(), "subf2m-t618-" + Guid.NewGuid().ToString("N"));
freshStore.Configure(freshDirectory, 1, 4);
var secondMock = new ZipMock(zipWithTwoEpisodes);
var ctxFresh = new SourceEngineContext(
    new HttpClient(secondMock), NullLogger.Instance, TimeProvider.System, ArchiveCache: freshStore);
var engineFresh = new Subf2mEngine(new Subf2mClient(ctxFresh.Http), ctxFresh, seasonPacks: false);
SourceFetchAnswer withoutEpisode = await engineFresh
    .FetchAsync(new SourceFetchRequest(Subf2mEngine.Handle("show", "english", "4242", 9)), CancellationToken.None)
    .ConfigureAwait(false);
Check(withoutEpisode.ContainerOnly && withoutEpisode.ContainerSubtitles == 2 && !withoutEpisode.ServedFromCache
      && withoutEpisode.Fault is null && secondMock.Requests == 1,
    "LG-06: a freshly fetched container without a matching episode reports itself as a container",
    "container=" + withoutEpisode.ContainerSubtitles + " Requests=" + secondMock.Requests);
SourceFetchAnswer withoutEpisodeFromStore = await engineFresh
    .FetchAsync(new SourceFetchRequest(Subf2mEngine.Handle("show", "english", "4242", 9)), CancellationToken.None)
    .ConfigureAwait(false);
Check(withoutEpisodeFromStore.ContainerOnly && withoutEpisodeFromStore.ContainerSubtitles == 2
      && withoutEpisodeFromStore.ServedFromCache && secondMock.Requests == 1,
    "LG-06: the same container comes from the store without a second request",
    "Requests=" + secondMock.Requests);

try
{
    Directory.Delete(freshDirectory, recursive: true);
}
catch (IOException)
{
    // Cleanup is accessory — the checks are above.
}

try
{
    Directory.Delete(storeDirectory, recursive: true);
}
catch (IOException)
{
    // Cleanup is accessory — the checks are above.
}

Console.WriteLine();
if (failures == 0)
{
    Console.WriteLine(">>> SUBF2M OK: " + checks + " checks passed");
    return 0;
}

Console.WriteLine(">>> SUBF2M ERROR: " + failures + " of " + checks + " checks failed");
return 1;

/// <summary>
/// SR-29 (l): a network mock that returns the same ZIP container on EVERY request and counts how
/// often it was asked. Only this can show that the second episode comes from the store.
/// </summary>
internal sealed class ZipMock : HttpMessageHandler
{
    private readonly byte[] _zip;

    public ZipMock(byte[] zip) => _zip = zip;

    /// <summary>Gets the number of requests this mock has answered.</summary>
    public int Requests { get; private set; }

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests++;
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(_zip),
        });
    }
}
