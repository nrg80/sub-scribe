using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using Jellyfin.Plugin.SubScribe.Sources;
using Jellyfin.Plugin.SubScribe.Sources.Subf2m;
using Microsoft.Extensions.Logging.Abstractions;

// T564 / F-M933: subf2m.co hat keine Schnittstelle — der ganze Weg ist HTML. Geprueft wird der LESER
// an abgelegten Seiten und an HTML, das die Form der Seite nachbildet. Kein Netz, keine Zugangsdaten.
string ordner = AppContext.BaseDirectory;
int fehler = 0;
int geprueft = 0;

void Check(bool ok, string titel, string? befund = null)
{
    geprueft++;
    if (!ok)
    {
        fehler++;
        Console.WriteLine("  FAIL  " + titel + (befund is null ? string.Empty : "  [" + befund + "]"));
        return;
    }

    Console.WriteLine("  OK    " + titel);
}

string Lies(string name) => File.ReadAllText(Path.Combine(ordner, "fixtures", name));

// ---------------------------------------------------------------------------------------------
// 1. Die Suche: eine IMDb-Kennung loest exakt auf, und die Staffeln stehen als eigene Seiten da.
// ---------------------------------------------------------------------------------------------
Console.WriteLine("(1) Suche und Staffelwahl — die Seite benennt Staffeln aus (F-M933)");

string suche = Lies("suche_tt33043892.html");
var treffer = Subf2mClient.ParseTreffer(suche);
Check(treffer.Count > 0, "die Suchseite liefert Zielseiten (" + treffer.Count + ")");

string? staffel1 = Subf2mClient.SeiteWaehlen(treffer, 1, "Dexter: Resurrection");
string? staffel2 = Subf2mClient.SeiteWaehlen(treffer, 2, "Dexter: Resurrection");
Check(staffel1 is not null && staffel1.Contains("-season-1", StringComparison.Ordinal),
    "Staffel 1 wird ueber die Ziffer gefunden", staffel1 ?? "null");
Check(staffel2 is not null && staffel2.Contains("-season-2", StringComparison.Ordinal),
    "Staffel 2 wird ueber die Ziffer gefunden", staffel2 ?? "null");

// 1c. Ein Film steht zweimal auf der Seite: als volle Seite und als leere Huelle mit Jahreszahl.
// Gemessen 09.12.2026: the-matrix-1999 hatte 0 Eintraege in jeder Sprache, the-matrix 47 arabische.
// Die Suche listet die Huelle zuerst, also muss die volle Seite vorn stehen (F-M937).
var filmTreffer = Subf2mClient.ParseTreffer(Lies("suche_the_matrix_1999.html"));
IReadOnlyList<string> filmSeiten = Subf2mClient.SeitenKandidaten(filmTreffer, null, "The Matrix");
Check(filmSeiten.Contains("the-matrix") && filmSeiten.Contains("the-matrix-1999"),
    "beide Seiten desselben Films sind Kandidaten", string.Join(" | ", filmSeiten));
Check(filmSeiten.Count > 0 && filmSeiten[0] == "the-matrix",
    "die volle Seite steht vor der leeren Huelle", filmSeiten.Count > 0 ? filmSeiten[0] : "leer");
Check(Subf2mClient.SeiteWaehlen(filmTreffer, null, "The Matrix") == "the-matrix",
    "die erste Frage geht an die volle Seite, nicht an die Huelle");

// 1d. Gesucht wird ausschließlich mit der IMDb-Kennung (F-M938) — nie mit dem Titel.
Check(Subf2mEngine.Suchbegriffe("tt0133093").SequenceEqual(new[] { "tt0133093" }),
    "der Suchbegriff ist die IMDb-Kennung, nie der Titel");
Check(Subf2mEngine.Suchbegriffe(null).Count == 0 && Subf2mEngine.Suchbegriffe("   ").Count == 0,
    "ohne Kennung wird gar nicht gesucht — kein Titelraten");

// Die Seite schreibt Staffeln auch aus ("-seventh-season") und gibt sie in beliebiger Reihenfolge
// zurueck — die Ziffer fehlt dort. Gemessen an Game of Thrones: die Trefferliste beginnt mit der
// siebten Staffel.
string ausgeschrieben = """
<h2>Popular</h2>
<a href='/subtitles/game-of-thrones-seventh-season'>Game of Thrones</a>
<a href='/subtitles/game-of-thrones-first-season'>Game of Thrones</a>
<a href='/subtitles/game-of-thrones-third-season'>Game of Thrones</a>
""";
var got = Subf2mClient.ParseTreffer(ausgeschrieben);
string? erste = Subf2mClient.SeiteWaehlen(got, 1, "Game of Thrones");
string? siebte = Subf2mClient.SeiteWaehlen(got, 7, "Game of Thrones");
Check(erste == "game-of-thrones-first-season",
    "Staffel 1 wird trotz ausgeschriebener Namen gefunden", erste ?? "null");
Check(siebte == "game-of-thrones-seventh-season",
    "Staffel 7 wird ueber das Ordinalwort gefunden", siebte ?? "null");
Check(Subf2mClient.SeiteWaehlen(got, 9, "Game of Thrones") is null,
    "eine Staffel, die die Seite nicht fuehrt, ergibt keine Seite (kein Raten)");

// ---------------------------------------------------------------------------------------------
// 2. Die Eintraege einer Sprachseite: Bewertung, Folgenkennung, Behälter-Hinweis.
// ---------------------------------------------------------------------------------------------
Console.WriteLine("(2) Eintraege einer Sprachseite — Bewertung und Behälter (F-M933)");

string seite = Lies("langseite_en.html");
var eintraege = Subf2mClient.ParseEintraege(seite, "dexter-resurrection-season-1-2025", "english");
Check(eintraege.Count == 31, "die englische Sprachseite fuehrt 31 Eintraege (" + eintraege.Count + ")");
int gute = eintraege.Count(e => string.Equals(e.Bewertung, "good", StringComparison.OrdinalIgnoreCase));
Check(gute == 17, "davon sind 17 als good bewertet (" + gute + ")");
Check(eintraege.All(e => e.SpracheText.Length > 0),
    "jeder Eintrag nennt seine Sprache ausgeschrieben");
Check(eintraege.All(e => e.Id.Length > 0 && e.Slug == "dexter-resurrection-season-1-2025"),
    "jeder Eintrag traegt seine Kennung und den Slug der Zielseite");

var mitFolge = eintraege.Where(e => e.Folgen.Count > 0).ToList();
Check(mitFolge.Count > 0 && mitFolge.All(e => e.Folgen.All(f => f.StartsWith('S') && f.Contains('E'))),
    "Folgenkennungen werden gelesen (" + mitFolge.Count + " Eintraege mit SxxExx)");

// Ein Behälter ist NICHT am Namenszaehler zu erkennen — gemessen: "S01.COMPLETE" nennt EINEN Namen und
// enthaelt ZEHN Dateien, "s01e06.1080p" nennt zwei Namen fuer DIESELBE Datei. Der Hinweis hier ist nur
// eine Vorauswahl; die Wahrheit sagt das ZIP beim Abruf.
string behaelter = """
<li class='item'>
  <a href='/subtitles/beispiel-serie/english/4242/download'>download</a>
  <ul><li>Beispiel.Serie.S01.COMPLETE.1080p</li></ul>
  <span class='rate good'>good</span>
  <span class='language farsi-persian'>English</span>
</li>
""";
var b = Subf2mClient.ParseEintraege(behaelter, "beispiel-serie", "english");
Check(b.Count == 1 && b[0].PackHinweis && b[0].Releases.Count == 1,
    "ein Staffelname gilt als Behälter-Hinweis, obwohl er nur EINEN Namen nennt",
    b.Count == 1 ? b[0].Releases.Count + " Name(n), Hinweis=" + b[0].PackHinweis : "nicht gelesen");
Check(Subf2mClient.FolgenAus("Serie.S02E07.1080p.WEB").SequenceEqual(new[] { "S02E07" })
      && Subf2mClient.FolgenAus("Serie.3x12.HDTV").SequenceEqual(new[] { "S03E12" }),
    "SxxExx und NxNN werden beide als SxxExx gelesen");

// ---------------------------------------------------------------------------------------------
// 3. Die Falle: eine unbekannte Sprachkennung liefert die GANZE Filmliste (gemessen an
//    /subtitles/avatar/farsi-persian -> 806 Eintraege, jeder nennt "Serbian").
// ---------------------------------------------------------------------------------------------
Console.WriteLine("(3) Sprachpruefung — die unbekannte Kennung ist kein Treffer (F-M933)");

var fremd = Subf2mClient.ParseEintraege("""
<li class='item'>
  <a href='/subtitles/avatar/farsi-persian/1/download'>download</a>
  <ul><li>Avatar.2009.Serbian</li></ul>
  <span class='language farsi-persian'>Serbian</span>
</li>
""", "avatar", "farsi-persian");
Check(fremd.Count == 1, "der Leser findet den fremden Pfad nicht (er prueft <slug>/<sprache>/<id>)",
    fremd.Count + " Eintrag/Eintraege");
Check(Subf2mClient.SprachePasst(
        new[] { new Subf2mEintrag("1", "avatar", "korean", Array.Empty<string>(), "good", "Serbian") },
        "korean") == false,
    "ein Eintrag, der Serbian nennt, gilt nicht als Koreanisch");
Check(Subf2mClient.SprachePasst(eintraege, "english"),
    "die englische Seite gilt als Englisch");
Check(Subf2mClient.SprachePasst(Array.Empty<Subf2mEintrag>(), "korean"),
    "eine leere Sprachseite wird nicht als Widerspruch gelesen");

// ---------------------------------------------------------------------------------------------
// 4. Die Sprachtafel: 59 Kennungen, geerntet — mit den Fehlern der Seite.
// ---------------------------------------------------------------------------------------------
Console.WriteLine("(4) Sprachtafel — 59 Kennungen aus der Ernte (F-M933)");

Check(Subf2mLanguages.Supported.Count == 59,
    "die Tafel fuehrt 59 Kennungen (" + Subf2mLanguages.Supported.Count + ")");
Check(Subf2mLanguages.ToSite("fa") == "farsi_persian",
    "Persisch traegt einen UNTERSTRICH — farsi_persian ist die Seite", Subf2mLanguages.ToSite("fa") ?? "null");
Check(Subf2mLanguages.ToSite("zh-TW") == "big_5_code",
    "traditionelles Chinesisch ist big_5_code", Subf2mLanguages.ToSite("zh-TW") ?? "null");
Check(Subf2mLanguages.ToSite("zh") == "chinese-bg-code",
    "vereinfachtes Chinesisch ist chinese-bg-code", Subf2mLanguages.ToSite("zh") ?? "null");
Check(Subf2mLanguages.ToSite("DEU") == "german",
    "das ISO-Kennzeichen DEU landet auf german", Subf2mLanguages.ToSite("DEU") ?? "null");
Check(Subf2mLanguages.ToSite("Korean") == "korean",
    "ein ausgeschriebener Name landet auf seiner Kennung", Subf2mLanguages.ToSite("Korean") ?? "null");
Check(Subf2mLanguages.FromSite("ukranian") == "UKR",
    "der Fehler der Seite (ukranian) wird zurueckgelesen", Subf2mLanguages.FromSite("ukranian") ?? "null");
Check(Subf2mLanguages.FromSite("Farsi/Persian") == "FAS",
    "der ausgeschriebene Farsi-Name wird zurueckgelesen", Subf2mLanguages.FromSite("Farsi/Persian") ?? "null");
Check(Subf2mLanguages.ToSite("klingonisch") is null,
    "eine Sprache, die die Seite nicht fuehrt, ergibt null (kein geratener Code)");

// ---------------------------------------------------------------------------------------------
// 5. Der Griff: alles, was der Abruf braucht, steht darin (der Ablauf reicht KEINE Folge weiter).
// ---------------------------------------------------------------------------------------------
Console.WriteLine("(5) Der Griff traegt Slug, Sprache, Kennung und Folge (F-M933)");

string griff = Subf2mEngine.Griff("dexter-resurrection-season-1-2025", "english", "3629288", 3);
bool lesbar = Subf2mEngine.TryParseGriff(griff, out string gslug, out string gsprache,
    out string gid, out int gfolge);
Check(lesbar && gslug == "dexter-resurrection-season-1-2025" && gsprache == "english"
      && gid == "3629288" && gfolge == 3,
    "der Griff kommt vollstaendig zurueck", griff);
Check(Subf2mEngine.TryParseGriff("subdl:123", out _, out _, out _, out _) == false,
    "ein fremder Griff wird abgewiesen (die Engine raet nicht)", "subdl:123");

// ---------------------------------------------------------------------------------------------
// 6. Die Faehigkeiten: kein Upload, keine Meldung, Behälter ja — und der Sitz ueber tvst.
// ---------------------------------------------------------------------------------------------
Console.WriteLine("(6) Faehigkeiten und Sitz (F-M933)");

Check(!Subf2mEngine.Seat.CanUpload && !Subf2mEngine.Seat.CanReport,
    "kein Abgabe- und kein Meldeweg (die Seite ist reine Ausgabeseite)");
Check(Subf2mEngine.Seat.CanOfferSeasonPacks && !Subf2mEngine.Seat.CanSeasonPacks,
    "Staffelarchive ja, aber nicht im Upload-Slot (F-M654)");
// F-M1125: es gibt keine Faehigkeit mehr, die den Holweg verteilt — jede Quelle holt selbst.
Check(typeof(Jellyfin.Plugin.SubScribe.Sources.SourceCapabilities).GetProperty("OwnsArchiveFetch") is null,
    "F-M1125: die Holweg-Faehigkeit ist aus dem Quellen-Vertrag entfernt");
Check(typeof(Jellyfin.Plugin.SubScribe.Sources.Subdl.SubdlEngine).GetProperty("Seat") is not null
      && Jellyfin.Plugin.SubScribe.Sources.Subdl.SubdlEngine.Seat.IsMainSearch,
    "F-M1125: SubDL traegt nur noch seine ROLLE (Hauptsuche), keinen Sonderweg im Abruf");
Check(Subf2mEngine.Seat.Tab == "subf2m" && Subf2mEngine.Seat.DisplayName == "subf2m.co",
    "Reiter kurz, Karte mit vollem Namen", Subf2mEngine.Seat.Tab + " / " + Subf2mEngine.Seat.DisplayName);

var felder = Subf2mEngine.Declared.Select(x => x.Key).ToList();
Check(felder.SequenceEqual(new[] { "downloadEnabled", "packsEnabled", "preferSeasonZip", "goodTagOnly" }),
    "die vier Schalter stehen in dieser Folge", string.Join(", ", felder));
Check(Subf2mEngine.Declared.Single(x => x.Key == "goodTagOnly").Default == "false",
    "der good-Filter ist standardmaessig AUS (Ansage 09.12.2026)");
Check(Subf2mEngine.Declared.Single(x => x.Key == "preferSeasonZip").Help
      == "Takes the season pack instead of single episodes.",
    "der Hilfetext ist derselbe wie auf der SubDL- und tvst-Karte");

// F-M933 (i): der Rückfall der Behälter-Schalter ist die VORGABE der Quelle, nicht der Upload-Slot.
// Gemessen auf prod an 12.4.2.44: die Karte zeigte `packsEnabled` an, die Capabilities sagten aber
// `CanOfferSeasonPacks: false`, weil `seasonPacks` (Upload-Slot, bei dieser Quelle immer aus) als
// Rückfall stand — jeder Behälter fiel damit aus dem Angebot. Hier steht die Quelle ohne Schalterdatei.
// F-M933 (k): ohne `UsesEngineEndpoint` faellt die Quelle aus der Frage-Reihenfolge des Laufs
// (Filter `EndpointFor(...) is { Wired: true }`) — sie leuchtet gruen und wird trotzdem nie gefragt.
Check(Subf2mEngine.Seat.UsesEngineEndpoint,
    "F-M933 (k): die Quelle meldet ihren Engine-Endpunkt, sonst faellt sie still aus dem Lauf");
// F-M1125: den Archiv-Cache fuellt diese Engine aus ihrem Kontext (geprueft in `sources`, F-M849).

var ctx = new SourceEngineContext(new HttpClient(), NullLogger.Instance, TimeProvider.System);
var ohneSlot = new Subf2mEngine(null, ctx, seasonPacks: false);
Check(ohneSlot.Capabilities.CanOfferSeasonPacks,
    "F-M933 (i): der Rückfall folgt der Vorgabe (an), nicht dem Upload-Slot",
    "CanOfferSeasonPacks=" + ohneSlot.Capabilities.CanOfferSeasonPacks);
Check(ohneSlot.PreferSeasonZip,
    "F-M933 (i): die Vorliebe für das Staffelarchiv steht mit Vorgabe ebenfalls an",
    "PreferSeasonZip=" + ohneSlot.PreferSeasonZip);


// F-M933 (l): der Behälter von subf2m.co wandert in die GEMEINSAME Ablage. Vorher stand im ganzen
// Subf2m-Ordner kein einziges `Put` — der Leseteil war toter Code und jedes Staffel-ZIP wurde je Folge
// neu geladen. Die Probe hier ist der Weg selbst: ein Netz-Attrappen liefert zwei Folgen in EINEM ZIP,
// danach wird die zweite Folge geholt. Zählt der Attrappen-Handler öfter als einmal, wurde der Behälter
// nicht abgelegt.
byte[] zipMitZweiFolgen;
using (var speicher = new MemoryStream())
{
    using (var schreiber = new System.IO.Compression.ZipArchive(speicher, System.IO.Compression.ZipArchiveMode.Create, true))
    {
        foreach (string name in new[] { "Show.S01E01.srt", "Show.S01E02.srt" })
        {
            using Stream s = await schreiber.CreateEntry(name).OpenAsync().ConfigureAwait(false);
            byte[] inhalt = System.Text.Encoding.UTF8.GetBytes(
                "1\r\n00:00:01,000 --> 00:00:02,000\r\n" + name + "\r\n");
            await s.WriteAsync(inhalt).ConfigureAwait(false);
        }
    }

    zipMitZweiFolgen = speicher.ToArray();
}

var ablageVerzeichnis = Path.Combine(Path.GetTempPath(), "subf2m-t564-" + Guid.NewGuid().ToString("N"));
var ablage = new Jellyfin.Plugin.SubScribe.Api.ArchiveDiskCache();
ablage.Configure(ablageVerzeichnis, 1, 4);
var attrappe = new ZipAttrappe(zipMitZweiFolgen);
var ctxMitAblage = new SourceEngineContext(
    new HttpClient(attrappe), NullLogger.Instance, TimeProvider.System, ArchiveCache: ablage);
var engineMitAblage = new Subf2mEngine(new Subf2mClient(ctxMitAblage.Http), ctxMitAblage, seasonPacks: false);

SourceFetchAnswer ersteFolge = await engineMitAblage
    .FetchAsync(new SourceFetchRequest(Subf2mEngine.Griff("show", "english", "4242", 1)), CancellationToken.None)
    .ConfigureAwait(false);
Check(ersteFolge.HasBytes && !ersteFolge.ServedFromCache && attrappe.Anfragen == 1,
    "F-M933 (l): der erste Abruf holt den Behälter vom Netz",
    "Anfragen=" + attrappe.Anfragen);
// F-M1032 (Betreiber, 14.12.2026: „Die zip file Zählung klappt immer noch nicht"): die Engine
// liefert EINE Folge, ihre Antwort muss aber den Behälter nennen — sonst zählt der Lauf das
// Staffel-ZIP als eine Datei mit einem Untertitel.
Check(ersteFolge.ContainerSubtitles == 2,
    "F-M1032: die Engine nennt die Einträge des Behälters, den sie geöffnet hat",
    "container=" + ersteFolge.ContainerSubtitles);
Check(ablage.TryGet("subf2m-show-english-4242.zip", out byte[]? gelegt) && gelegt is { Length: > 0 },
    "F-M933 (l): nach dem ersten Abruf liegt das ZIP in der gemeinsamen Ablage");

SourceFetchAnswer zweiteFolge = await engineMitAblage
    .FetchAsync(new SourceFetchRequest(Subf2mEngine.Griff("show", "english", "4242", 2)), CancellationToken.None)
    .ConfigureAwait(false);
Check(zweiteFolge.HasBytes && zweiteFolge.ServedFromCache && attrappe.Anfragen == 1,
    "F-M933 (l): die zweite Folge kommt aus der Ablage, ohne neue Anfrage",
    "Anfragen=" + attrappe.Anfragen + " ausAblage=" + zweiteFolge.ServedFromCache);
Check(zweiteFolge.ContainerSubtitles == 2,
    "F-M1032: auch der Weg aus der Ablage nennt die Einträge des Behälters",
    "container=" + zweiteFolge.ContainerSubtitles);

// F-M1033 (Betreiber, 14.12.2026: „So war es von Anfang an gemeint"): ein geholter Behälter zählt
// als EINE Datei mit seinen Einträgen, auch wenn die gewünschte Folge nicht darin war. Zwei Wege:
// frisch vom Netz und aus der Ablage — beide melden den Behälter, keiner verschwindet.
var frischeAblage = new Jellyfin.Plugin.SubScribe.Api.ArchiveDiskCache();
string frischesVerzeichnis = Path.Combine(Path.GetTempPath(), "subf2m-t618-" + Guid.NewGuid().ToString("N"));
frischeAblage.Configure(frischesVerzeichnis, 1, 4);
var zweiteAttrappe = new ZipAttrappe(zipMitZweiFolgen);
var ctxFrisch = new SourceEngineContext(
    new HttpClient(zweiteAttrappe), NullLogger.Instance, TimeProvider.System, ArchiveCache: frischeAblage);
var engineFrisch = new Subf2mEngine(new Subf2mClient(ctxFrisch.Http), ctxFrisch, seasonPacks: false);
SourceFetchAnswer ohneFolge = await engineFrisch
    .FetchAsync(new SourceFetchRequest(Subf2mEngine.Griff("show", "english", "4242", 9)), CancellationToken.None)
    .ConfigureAwait(false);
Check(ohneFolge.ContainerOnly && ohneFolge.ContainerSubtitles == 2 && !ohneFolge.ServedFromCache
      && ohneFolge.Fault is null && zweiteAttrappe.Anfragen == 1,
    "F-M1033: ein frisch geholter Behälter ohne passende Folge meldet sich als Behälter",
    "container=" + ohneFolge.ContainerSubtitles + " Anfragen=" + zweiteAttrappe.Anfragen);
SourceFetchAnswer ohneFolgeAusAblage = await engineFrisch
    .FetchAsync(new SourceFetchRequest(Subf2mEngine.Griff("show", "english", "4242", 9)), CancellationToken.None)
    .ConfigureAwait(false);
Check(ohneFolgeAusAblage.ContainerOnly && ohneFolgeAusAblage.ContainerSubtitles == 2
      && ohneFolgeAusAblage.ServedFromCache && zweiteAttrappe.Anfragen == 1,
    "F-M1033: derselbe Behälter kommt aus der Ablage, ohne zweite Anfrage",
    "Anfragen=" + zweiteAttrappe.Anfragen);

try
{
    Directory.Delete(frischesVerzeichnis, recursive: true);
}
catch (IOException)
{
    // Aufräumen ist Beiwerk — die Prüfungen stehen oben.
}

try
{
    Directory.Delete(ablageVerzeichnis, recursive: true);
}
catch (IOException)
{
    // Aufräumen ist Beiwerk — die Prüfungen stehen oben.
}

Console.WriteLine();
if (fehler == 0)
{
    Console.WriteLine(">>> SUBF2M OK: " + geprueft + " Prüfungen bestanden");
    return 0;
}

Console.WriteLine(">>> SUBF2M FEHLER: " + fehler + " von " + geprueft + " Prüfungen fehlgeschlagen");
return 1;

/// <summary>
/// F-M933 (l): ein Netz-Attrappen, das bei JEDER Anfrage denselben ZIP-Behälter liefert und mitzählt,
/// wie oft es gefragt wurde. Nur so lässt sich zeigen, dass die zweite Folge aus der Ablage kommt.
/// </summary>
internal sealed class ZipAttrappe : HttpMessageHandler
{
    private readonly byte[] _zip;

    public ZipAttrappe(byte[] zip) => _zip = zip;

    /// <summary>Gets die Zahl der Anfragen, die dieser Attrappen beantwortet hat.</summary>
    public int Anfragen { get; private set; }

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Anfragen++;
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(_zip),
        });
    }
}
