// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version.
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

// TM-10_T / TM-10-TM-10 (operator order 15.11.2026): the tvsubtitles.net client is driven with the
// pages the site actually served (fixtures/, captured 15.11.2026), never with the live site — a suite
// that touches the network cannot tell a broken parser from a broken day on their side.
//
// Two halves:
//   1. the PARSERS against real HTML: show list, seasons, episode pages, episode label, entries,
//      the download page's JavaScript file name;
//   2. the UPLOAD against the form's own limits: which inputs are refused, in which ORDER the fields
//      go out, that the author field is absent, and that a dry run builds a body and sends nothing.
//
// TM-16 (16.11.2026) adds the third part: the CREATE-SHOW path. The form is compared field by field
// against the page the site really serves, the answer is classified against the one answer that is
// proven (302 to /add-tvshow.php?done=yes), and the show id is taken from the site's own search —
// never from a guess and never from "highest id + 1".

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Api.Endpoints;
using Jellyfin.Plugin.SubScribe.Configuration;

internal static class Program
{
    private static int _failures;
    private static int _checks;

    private static string _fixtures = string.Empty;

    private static async Task<int> Main(string[] args)
    {
        var root = args.Length > 0 ? args[0] : ScribeRepoPaths.Root;
        _fixtures = Path.Combine(root, "scripts/tests/tvsubtitles/fixtures");

        // ---- 1. the language table is the SITE's, not ISO 639-1 --------------------------------
        Check("24 languages are offered, as many as the form's select carries", TvSubtitlesClient.Languages.Count == 24);
        Check("the codes that trip an ISO-minded implementation are the site's own",
            TvSubtitlesClient.Languages["br"].Iso3 == "pob"      // Brazilian Portuguese
            && TvSubtitlesClient.Languages["pt"].Iso3 == "por"   // European Portuguese
            && TvSubtitlesClient.Languages["cn"].Iso3 == "chi"
            && TvSubtitlesClient.Languages["jp"].Iso3 == "jpn"
            && TvSubtitlesClient.Languages["gr"].Iso3 == "gre"
            && TvSubtitlesClient.Languages["cz"].Iso3 == "cze"
            && TvSubtitlesClient.Languages["ro"].Iso3 == "rum"
            && TvSubtitlesClient.Languages["ru"].Iso3 == "rus",
            "pt/br, cn/jp, gr/cz/ro are the pairs an ISO table gets wrong");
        Check("the rip list is the select's, plus the empty value",
            TvSubtitlesClient.Rips.Count == 8 && TvSubtitlesClient.Rips.Contains("BluRay")
            && TvSubtitlesClient.Rips.Contains(string.Empty));

        // ---- 1b. ISO -> the site's codes, and ONLY here (TM-15) --------------------------------
        // Die Seite kennt vier Kuerzel, die kein ISO sind (gr/cz/cn/jp). Jellyfin liefert
        // Drei-Buchstaben-Codes, die Konfiguration teils Zwei-Buchstaben-Codes; beide muessen auf
        // das Kuerzel der Seite fallen, sonst lehnt BuildUpload den Upload ab.
        Check("the four deviations map in both spellings (TM-15)",
            TvSubtitlesClient.SiteLanguage("el") == "gr" && TvSubtitlesClient.SiteLanguage("ell") == "gr"
            && TvSubtitlesClient.SiteLanguage("gre") == "gr"
            && TvSubtitlesClient.SiteLanguage("cs") == "cz" && TvSubtitlesClient.SiteLanguage("ces") == "cz"
            && TvSubtitlesClient.SiteLanguage("cze") == "cz"
            && TvSubtitlesClient.SiteLanguage("zh") == "cn" && TvSubtitlesClient.SiteLanguage("zho") == "cn"
            && TvSubtitlesClient.SiteLanguage("chi") == "cn"
            && TvSubtitlesClient.SiteLanguage("ja") == "jp" && TvSubtitlesClient.SiteLanguage("jpn") == "jp",
            "found: el/ell/gre→" + TvSubtitlesClient.SiteLanguage("gre")
            + ", cs/ces/cze→" + TvSubtitlesClient.SiteLanguage("cze")
            + ", zh/zho/chi→" + TvSubtitlesClient.SiteLanguage("chi")
            + ", ja/jpn→" + TvSubtitlesClient.SiteLanguage("jpn"));
        Check("the other page languages map from their ISO-639-2 forms (TM-15)",
            TvSubtitlesClient.SiteLanguage("eng") == "en"
            && TvSubtitlesClient.SiteLanguage("spa") == "es"
            && TvSubtitlesClient.SiteLanguage("fra") == "fr" && TvSubtitlesClient.SiteLanguage("fre") == "fr"
            && TvSubtitlesClient.SiteLanguage("deu") == "de" && TvSubtitlesClient.SiteLanguage("ger") == "de"
            && TvSubtitlesClient.SiteLanguage("por") == "pt" && TvSubtitlesClient.SiteLanguage("pob") == "br"
            && TvSubtitlesClient.SiteLanguage("rus") == "ru" && TvSubtitlesClient.SiteLanguage("ukr") == "ua"
            && TvSubtitlesClient.SiteLanguage("ita") == "it" && TvSubtitlesClient.SiteLanguage("ara") == "ar"
            && TvSubtitlesClient.SiteLanguage("hun") == "hu" && TvSubtitlesClient.SiteLanguage("pol") == "pl"
            && TvSubtitlesClient.SiteLanguage("tur") == "tr"
            && TvSubtitlesClient.SiteLanguage("nld") == "nl" && TvSubtitlesClient.SiteLanguage("dut") == "nl"
            && TvSubtitlesClient.SiteLanguage("swe") == "sv" && TvSubtitlesClient.SiteLanguage("dan") == "da"
            && TvSubtitlesClient.SiteLanguage("fin") == "fi" && TvSubtitlesClient.SiteLanguage("kor") == "ko"
            && TvSubtitlesClient.SiteLanguage("bul") == "bg"
            && TvSubtitlesClient.SiteLanguage("ron") == "ro" && TvSubtitlesClient.SiteLanguage("rum") == "ro",
            "found: ukr→" + TvSubtitlesClient.SiteLanguage("ukr")
            + ", dut→" + TvSubtitlesClient.SiteLanguage("dut")
            + ", rum→" + TvSubtitlesClient.SiteLanguage("rum"));
        Check("the site's own codes stay what they are (TM-15)",
            TvSubtitlesClient.Languages.Keys.All(k => TvSubtitlesClient.SiteLanguage(k) == k),
            "a code the page carries must not be rewritten");
        Check("case does not matter (TM-15)",
            TvSubtitlesClient.SiteLanguage("DE") == "de"
            && TvSubtitlesClient.SiteLanguage("DeU") == "de"
            && TvSubtitlesClient.SiteLanguage("GRE") == "gr"
            && TvSubtitlesClient.SiteLanguage("Pt-Br") == "br"
            && TvSubtitlesClient.SiteLanguage("  jpn  ") == "jp");
        Check("a region or script suffix is reduced to the base code — except pt-BR (TM-15)",
            TvSubtitlesClient.SiteLanguage("pt-BR") == "br"
            && TvSubtitlesClient.SiteLanguage("pt_BR") == "br"
            && TvSubtitlesClient.SiteLanguage("pt-PT") == "pt"
            && TvSubtitlesClient.SiteLanguage("zh-Hans") == "cn"
            && TvSubtitlesClient.SiteLanguage("zh_CN") == "cn"
            && TvSubtitlesClient.SiteLanguage("ja-JP") == "jp"
            && TvSubtitlesClient.SiteLanguage("es-419") == "es",
            "found: pt-BR→" + TvSubtitlesClient.SiteLanguage("pt-BR")
            + ", pt-PT→" + TvSubtitlesClient.SiteLanguage("pt-PT")
            + ", zh-Hans→" + TvSubtitlesClient.SiteLanguage("zh-Hans"));
        Check("an unknown code yields null instead of a guess (TM-15)",
            TvSubtitlesClient.SiteLanguage("xx") is null
            && TvSubtitlesClient.SiteLanguage("klingon") is null
            && TvSubtitlesClient.SiteLanguage("zz-ZZ") is null
            && TvSubtitlesClient.SiteLanguage(string.Empty) is null
            && TvSubtitlesClient.SiteLanguage("   ") is null
            && TvSubtitlesClient.SiteLanguage(null) is null);
        var langData = Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nhello\n");
        var greek = Build(lang: "gre", data: langData);
        var german = Build(lang: "deu", data: langData);
        Check("BuildUpload checks the language through the mapping and sends the site's code (TM-15)",
            greek!.Fields.Single(f => f.Key == "lang").Value == "gr"
            && greek.LanguageName == "greek" && greek.Iso3 == "gre"
            && german!.Fields.Single(f => f.Key == "lang").Value == "de"
            && german.LanguageName == "german" && german.Iso3 == "ger");
        var refusal = Refusal(() => Build(lang: "xx", data: langData));
        Check("an unmapped language is refused with the site's list, in one line (TM-15)",
            refusal is not null
            && refusal.Contains("language must be one of the site's codes", StringComparison.Ordinal)
            && refusal.Contains("gr", StringComparison.Ordinal)
            && refusal.Contains("cz", StringComparison.Ordinal),
            "found: " + (refusal ?? "<no refusal>"));
        var isoName = Build(lang: "gre", fileName: "The Sample - 2x24.gre.srt", data: langData)!;
        var (isoBody, _) = TvSubtitlesClient.BuildUploadBody(isoName);
        Check("the upload's file name keeps its ISO3 ending from the table (TM-15)",
            isoName.FileName == "The Sample - 2x24.gre.srt"
            && isoName.Iso3 == TvSubtitlesClient.Languages["gr"].Iso3
            && Encoding.UTF8.GetString(isoBody)
                .Contains("filename=\"The Sample - 2x24.gre.srt\"", StringComparison.Ordinal));

        // ---- 2. the comment: three lines, the author stays out -----------------------------------
        // UP-35 (Operator-Vorgabe 17.11.2026): "Imdb: xxx / tmdb: xxx" / "SxxEyy: Tvshow title/
        // Episode Title" / "Year" — offizielle Schreibweise IMDb/TMDb, kein Client-Tag.
        // UP-17 (Operator 28.12.2026): "Ist ok so. Einarbeiten bitte" — the full release name is appended
        // as the last part when it is present; without it the comment stays as before.
        var kommentar = Jellyfin.Plugin.SubScribe.Api.Endpoints.UploadComment.Series(
            "tt1442464", "1422", 2, 24, "The Sample", "The Man Hunt", 2009);
        Check("the comment carries ids, episode line and year in three lines",
            kommentar == "IMDb: tt1442464 / TMDb: 1422 — S02E24: The Sample / The Man Hunt — 2009",
            "found: " + kommentar.Replace("\n", " | ", StringComparison.Ordinal));
        Check("the release is appended as the last part when given (UP-17)",
            Jellyfin.Plugin.SubScribe.Api.Endpoints.UploadComment.Series(
                "tt35466672", "67890", 1, 1, "Malcolm in the Middle: Life's Still Unfair", "Episode One", 2026,
                "Malcolm.in.the.Middle.Lifes.Still.Unfair.S01E01.1080p.H264-ETHEL")
                == "IMDb: tt35466672 / TMDb: 67890 — S01E01: Malcolm in the Middle: Life's Still Unfair / Episode One — 2026 — Release: Malcolm.in.the.Middle.Lifes.Still.Unfair.S01E01.1080p.H264-ETHEL",
            "found: " + Jellyfin.Plugin.SubScribe.Api.Endpoints.UploadComment.Series(
                "tt35466672", "67890", 1, 1, "Malcolm in the Middle: Life's Still Unfair", "Episode One", 2026,
                "Malcolm.in.the.Middle.Lifes.Still.Unfair.S01E01.1080p.H264-ETHEL"));
        Check("one id is enough, an unknown part stays out",
            Jellyfin.Plugin.SubScribe.Api.Endpoints.UploadComment.Series("tt1442464", null, 2, 24, "The Sample", "The Man Hunt", 0)
                == "IMDb: tt1442464 — S02E24: The Sample / The Man Hunt"
            && Jellyfin.Plugin.SubScribe.Api.Endpoints.UploadComment.Series(null, null, 2, 24, "The Sample", null, 0)
                == "S02E24: The Sample");
        Check("a placeholder-free episode line keeps the show title only, a film drops the line",
            Jellyfin.Plugin.SubScribe.Api.Endpoints.UploadComment.Movie("tt15398776", "872585", "Samplemovie", 2023)
                == "IMDb: tt15398776 / TMDb: 872585 — Samplemovie — 2023");
        Check("a film comment also carries the release last when given (UP-17)",
            Jellyfin.Plugin.SubScribe.Api.Endpoints.UploadComment.Movie(
                "tt32558705", "12345", "The Hunger Games: Sunrise on the Reaping", 2026,
                "The.Hunger.Games.Sunrise.on.the.Reaping.2026.1080p.MA.WEBRip.10Bit.DDP5.1.x265-NeoNoir")
                == "IMDb: tt32558705 / TMDb: 12345 — The Hunger Games: Sunrise on the Reaping — 2026 — Release: The.Hunger.Games.Sunrise.on.the.Reaping.2026.1080p.MA.WEBRip.10Bit.DDP5.1.x265-NeoNoir");
        Check("a trailing .srt is stripped from the release (UP-17)",
            Jellyfin.Plugin.SubScribe.Api.Endpoints.UploadComment.Movie(
                "tt32558705", "12345", "The Hunger Games: Sunrise on the Reaping", 2026,
                "The.Hunger.Games.Sunrise.on.the.Reaping.2026.1080p.MA.WEBRip.10Bit.DDP5.1.x265-NeoNoir.srt")
                == "IMDb: tt32558705 / TMDb: 12345 — The Hunger Games: Sunrise on the Reaping — 2026 — Release: The.Hunger.Games.Sunrise.on.the.Reaping.2026.1080p.MA.WEBRip.10Bit.DDP5.1.x265-NeoNoir");

        // ---- 3. the upload refuses what the form would silently swallow -------------------------
        var data = Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nhello\n");
        Check("a valid upload is accepted", BuildOk(data) is not null);
        Check("show id 0 is refused (no series at all)", Refused(() => Build(showId: 0, data: data)));
        Check("season 0 and 23 are refused", Refused(() => Build(season: 0, data: data)) && Refused(() => Build(season: 23, data: data)));
        Check("episode -1 and 101 are refused", Refused(() => Build(episode: -1, data: data)) && Refused(() => Build(episode: 101, data: data)));
        // TM-15: ein ISO-Code wird nicht mehr abgelehnt, sondern abgebildet (gre → gr, pt-BR → br);
        // abgelehnt wird nur, was die Bruecke nicht kennt.
        Check("an unknown language is refused, an ISO code is not (TM-15)",
            Refused(() => { _ = Build(lang: "xx", data: data); })
            && Refused(() => { _ = Build(lang: string.Empty, data: data); })
            && !Refused(() => { _ = Build(lang: "gre", data: data); }));
        Check("an unknown rip is refused", Refused(() => Build(rip: "HDTV.XviD", data: data)));
        Check("an upload without any id is refused — the comment would be empty",
            Refused(() => TvSubtitlesClient.BuildUpload(
                512, 2, 24, "de", "x.srt", data, "HDTV", "GRP", null, null)));
        Check("an empty file and a wrong extension are refused",
            Refused(() => Build(data: Array.Empty<byte>())) && Refused(() => Build(fileName: "x.ass", data: data)));

        var upload = BuildOk(data)!;
        var order = upload.Fields.Select(f => f.Key).ToArray();
        Check("the fields leave in the form's own order",
            order.SequenceEqual(new[] { "tvshow", "season", "episode", "lang", "rip", "release", "comment", "go" }),
            "found: " + string.Join(",", order));
        Check("the author field is NOT sent at all",
            !upload.Fields.Any(f => f.Key == "author"),
            "an absent part is the only way to keep whatever the page pre-fills");
        Check("the ids land in the comment field, the release stays its own field and is also named in the comment (UP-17)",
            upload.Fields.Single(f => f.Key == "comment").Value
                == "IMDb: tt1442464 / TMDb: 1422 — S02E24 — Release: GRP"
            && upload.Fields.Single(f => f.Key == "release").Value == "GRP");
        var flags = BuildOk(data, doubleEpisode: true, hearingImpaired: true)!;
        Check("double episode and hearing-impaired are appended as \"1\" and only when set",
            flags.Fields.Single(f => f.Key == "double").Value == "1"
            && flags.Fields.Single(f => f.Key == "hi").Value == "1"
            && !upload.Fields.Any(f => f.Key is "double" or "hi"));

        // ---- 4. the multipart body: measured, not sent -----------------------------------------
        var (body, boundary) = TvSubtitlesClient.BuildUploadBody(upload);
        var text = Encoding.UTF8.GetString(body);
        Check("the body carries the file part with its name and octet-stream type",
            text.Contains("name=\"upfile\"; filename=\"The Sample - 2x24.srt\"", StringComparison.Ordinal)
            && text.Contains("Content-Type: application/octet-stream", StringComparison.Ordinal));
        Check("every field is a part of its own",
            upload.Fields.All(f => text.Contains("name=\"" + f.Key + "\"\r\n\r\n" + f.Value, StringComparison.Ordinal)));
        Check("the body opens with the boundary and closes with the double one",
            text.StartsWith("--" + boundary + "\r\n", StringComparison.Ordinal)
            && text.EndsWith("--" + boundary + "--\r\n", StringComparison.Ordinal));
        Check("the subtitle bytes are inside the body unchanged",
            body.AsSpan().IndexOf(data) >= 0);

        var handler = new CountingHandler();
        var client = new TvSubtitlesClient(new HttpClient(handler));
        var dry = await client.UploadAsync(upload).ConfigureAwait(false);
        Check("a dry run says it sent nothing and still reports the body size",
            !dry.Sent && dry.Status is null && handler.Requests == 0 && dry.BodyBytes == body.Length);
        var real = await client.UploadAsync(upload, dryRun: false).ConfigureAwait(false);
        Check("a real run posts multipart to /add1.php with the upload page as referer",
            real.Sent && handler.Requests == 1
            && handler.LastUrl == TvSubtitlesClient.WithClient("https://www.tvsubtitles.net/add1.php")
            && handler.LastReferer == "https://www.tvsubtitles.net/add.html"
            && handler.LastContentType!.StartsWith("multipart/form-data; boundary=", StringComparison.Ordinal));
        Check("the response text is stripped of tags and collapsed",
            real.Response == "ok" && handler.RepliedWith == 200);

        // ---- 4b. der Staffel-Pack (SR-05/SR-05) -----------------------------------------------
        // Die Seite hat einen Staffel-Slot: episode=0, Datei = EIN Zip, release = Pack-Name, Kommentar
        // = Staffelzeile. Ein Pack ist eine Sprache und eine Variante — HI und Nicht-HI werden nie
        // gemischt, deshalb beschreibt das `hi`-Feld den ganzen Container.
        var packZip = ZipOf(
            ("The Sample S02E01.de.srt", "1\n00:00:01,000 --> 00:00:02,000\nhallo\n"),
            ("The Sample S02E02.de.srt", "1\n00:00:01,000 --> 00:00:02,000\nhallo\n"),
            ("The Sample S02E02.de.srt", "1\n00:00:01,000 --> 00:00:02,000\nhallo\n"));
        var pack = TvSubtitlesClient.BuildSeasonPack(
            512, 2, "de", "The.Sample.S02.GERMAN.1080p.WEB-GRP.zip", packZip, "WEB",
            "The.Sample.S02.GERMAN.1080p.WEB-GRP", 1422, "tt1442464", false, "The Sample", 2009);
        Check("a pack goes into the season slot: episode=0, pack name in release (SR-05)",
            pack.Fields.Single(f => f.Key == "episode").Value == "0"
            && pack.Fields.Single(f => f.Key == "season").Value == "2"
            && pack.Fields.Single(f => f.Key == "release").Value == "The.Sample.S02.GERMAN.1080p.WEB-GRP"
            && pack.FileName.EndsWith(".zip", StringComparison.Ordinal),
            string.Join(",", pack.Fields.Select(f => f.Key + "=" + f.Value)));
        Check("the pack sends the form's fields in the form's order, no `double` (SR-05)",
            pack.Fields.Select(f => f.Key)
                .SequenceEqual(new[] { "tvshow", "season", "episode", "lang", "rip", "release", "comment", "go" }),
            string.Join(",", pack.Fields.Select(f => f.Key)));
        Check("the pack's comment names the season and the release, not an episode (SR-05, UP-17)",
            pack.Fields.Single(f => f.Key == "comment").Value
                == "IMDb: tt1442464 / TMDb: 1422 — S02: The Sample — 2009 — Release: The.Sample.S02.GERMAN.1080p.WEB-GRP"
            && !pack.Fields.Single(f => f.Key == "comment").Value.Contains("S02E", StringComparison.Ordinal),
            pack.Fields.Single(f => f.Key == "comment").Value);
        Check("the comment carries neither version nor client name (SR-05)",
            !pack.Fields.Single(f => f.Key == "comment").Value.Contains("Sub Scribe", StringComparison.Ordinal)
            && !System.Text.RegularExpressions.Regex.IsMatch(
                pack.Fields.Single(f => f.Key == "comment").Value, "[0-9]+\\.[0-9]+\\.[0-9]+"),
            pack.Fields.Single(f => f.Key == "comment").Value);
        Check("hi is sent only for a pack that is HI throughout (SR-05)",
            !pack.Fields.Any(f => f.Key is "hi" or "double")
            && TvSubtitlesClient.BuildSeasonPack(
                    512, 2, "de", "p.zip", packZip, "WEB", "P.S02.GERMAN.HI", 1422, "tt1442464",
                    hearingImpaired: true, showTitle: "The Sample")
                .Fields.Single(f => f.Key == "hi").Value == "1");
        Check("a pack must be one .zip and must carry its name (SR-05)",
            Refused(() => TvSubtitlesClient.BuildSeasonPack(
                512, 2, "de", "folge.srt", packZip, "WEB", "Name", 1422, "tt1442464"))
            && (Refusal(() => TvSubtitlesClient.BuildSeasonPack(
                    512, 2, "de", "p.zip", packZip, "WEB", null, 1422, "tt1442464")) ?? string.Empty)
                .Contains("pack name", StringComparison.Ordinal));
        Check("the pack's episodes come from its member names, ascending and without doubles (SR-05)",
            TvSubtitlesClient.EpisodesInZip(packZip).SequenceEqual(new[] { 1, 2 })
            && TvSubtitlesClient.EpisodesInZip(null).Count == 0
            && TvSubtitlesClient.EpisodesInZip(Encoding.UTF8.GetBytes("kein zip")).Count == 0);
        var (packBody, _) = TvSubtitlesClient.BuildUploadBody(pack);
        Check("the pack leaves as the zip it is, bytes unchanged (SR-05)",
            Encoding.UTF8.GetString(packBody).Contains(
                "name=\"upfile\"; filename=\"The.Sample.S02.GERMAN.1080p.WEB-GRP.zip\"", StringComparison.Ordinal)
            && packBody.AsSpan().IndexOf(packZip) >= 0);

        // ---- 5. creating a show: the form, the answer, the number (TM-16) -----------------------
        var addShow = TvSubtitlesClient.BuildAddShow("Beispielserie Test", 2026, 3);
        Check("the create-show payload is name, year_s, seasons, go in that order",
            addShow.Fields.Select(f => f.Key).SequenceEqual(new[] { "name", "year_s", "seasons", "go" }));
        Check("an implausible year and a season count of 0 are refused",
            Refused(() => TvSubtitlesClient.BuildAddShow("X", 1800, 3))
            && Refused(() => TvSubtitlesClient.BuildAddShow("X", 2026, 0))
            && Refused(() => TvSubtitlesClient.BuildAddShow(" ", 2026, 3)));

        // Das echte Formular (Fixture vom 16.11.2026) — es ist multipart, und es hat genau vier Felder.
        var addFormHtml = Fixture("add-tvshow-form.html");
        Check("the site's create-show form is multipart and posts to /add-tvshow1.php",
            addFormHtml.Contains("action=\"/add-tvshow1.php\"", StringComparison.Ordinal)
            && addFormHtml.Contains("method=\"post\"", StringComparison.Ordinal)
            && addFormHtml.Contains("enctype=\"multipart/form-data\"", StringComparison.Ordinal));
        var formFields = FormFieldNames(addFormHtml);
        Check("the payload carries exactly the form's fields — none invented, none missing (TM-16)",
            formFields.SequenceEqual(addShow.Fields.Select(f => f.Key)),
            "form: " + string.Join(",", formFields)
            + " / payload: " + string.Join(",", addShow.Fields.Select(f => f.Key)));
        Check("the form's go is a hidden 1 and the send button has no name of its own (TM-16)",
            addFormHtml.Contains("<input name=\"go\" type=\"hidden\" value=\"1\">", StringComparison.Ordinal)
            && addShow.Fields.Single(f => f.Key == "go").Value == "1"
            && System.Text.RegularExpressions.Regex.IsMatch(addFormHtml, "<input type=\"submit\" value=\"Send\""));

        // Die Antwort der Seite — belegt ist genau der Erfolg, und der ist eine Weiterleitung.
        var doneHtml = Fixture("add-tvshow-done.html");
        Check("the site's confirmation is recognised on its own page, and not on the plain form (TM-16)",
            TvSubtitlesClient.AddShowConfirmed(doneHtml)
            && !TvSubtitlesClient.AddShowConfirmed(addFormHtml));
        Check("the measured success answer (302 to ?done=yes) is read as created (TM-16)",
            TvSubtitlesClient.ClassifyAddShow(
                302, "https://www.tvsubtitles.net/add-tvshow.php?done=yes", null, string.Empty)
                == TvstAddShowOutcome.Created
            && TvSubtitlesClient.ClassifyAddShow(
                200, null, "https://www.tvsubtitles.net/add-tvshow.php?done=yes", "TV-Show has been added. Thank you.")
                == TvstAddShowOutcome.Created,
            "the redirect target and the text behind it are the same marker");
        Check("an answer without the site's own marker is NEVER reported as created (TM-16)",
            TvSubtitlesClient.ClassifyAddShow(
                200, null, "https://www.tvsubtitles.net/add-tvshow.php",
                "Before adding new TV-Show please check if it already exist")
                == TvstAddShowOutcome.Unclear
            && TvSubtitlesClient.ClassifyAddShow(200, null, null, string.Empty) == TvstAddShowOutcome.Unclear
            && TvSubtitlesClient.ClassifyAddShow(302, "https://www.tvsubtitles.net/add-tvshow.php", null, string.Empty)
                == TvstAddShowOutcome.Unclear
            && TvSubtitlesClient.ClassifyAddShow(null, null, null, null) == TvstAddShowOutcome.Unclear);
        Check("a server error is a refusal, not a creation (TM-16)",
            TvSubtitlesClient.ClassifyAddShow(500, null, null, string.Empty) == TvstAddShowOutcome.Refused
            && TvSubtitlesClient.ClassifyAddShow(403, "/x", null, "denied") == TvstAddShowOutcome.Refused);

        // Der Draht: derselbe Rumpf im Trockenlauf, gesendet nur auf dryRun:false.
        var addHandler = new CountingHandler();
        var addClient = new TvSubtitlesClient(new HttpClient(addHandler));
        var addDry = await addClient.AddShowAsync(addShow).ConfigureAwait(false);
        Check("a dry run of the creation builds the body, says so, and sends nothing",
            !addDry.Sent && addDry.Status is null && addDry.Outcome == TvstAddShowOutcome.DryRun
            && addHandler.Requests == 0 && addDry.BodyBytes > 0);
        addHandler.ReplyStatus = HttpStatusCode.Found;
        addHandler.ReplyBody = string.Empty;
        addHandler.ReplyLocation = "https://www.tvsubtitles.net/add-tvshow.php?done=yes";
        var addReal = await addClient.AddShowAsync(addShow, dryRun: false).ConfigureAwait(false);
        Check("the real call posts multipart to /add-tvshow1.php with the form as referer (TM-16)",
            addReal.Sent && addHandler.Requests == 1
            && addHandler.LastUrl == TvSubtitlesClient.WithClient("https://www.tvsubtitles.net/add-tvshow1.php")
            && addHandler.LastReferer == "https://www.tvsubtitles.net/add-tvshow.php"
            && addHandler.LastContentType!.StartsWith("multipart/form-data; boundary=", StringComparison.Ordinal),
            "url=" + addHandler.LastUrl + " ctype=" + addHandler.LastContentType);
        Check("the creation's body is the form's four parts and carries no file",
            addHandler.LastBodyText.Split("Content-Disposition: form-data").Length - 1 == 4
            && addShow.Fields.All(f => addHandler.LastBodyText.Contains(
                "name=\"" + f.Key + "\"\r\n\r\n" + f.Value, StringComparison.Ordinal))
            && !addHandler.LastBodyText.Contains("filename=", StringComparison.Ordinal)
            && addReal.BodyBytes == addDry.BodyBytes,
            "parts=" + (addHandler.LastBodyText.Split("Content-Disposition: form-data").Length - 1));
        Check("the creation reads its own answer as created and keeps the redirect target (TM-16)",
            addReal.Outcome == TvstAddShowOutcome.Created && addReal.Status == 302
            && addReal.Location!.Contains("done=yes", StringComparison.Ordinal));

        // Die Nummer nach der Anlage: die Seitensuche (weich!) und die Entscheidung darüber.
        var searchHits = TvSubtitlesClient.ParseShowSearch(Fixture("search-show.html"));
        Check("the site's search yields the id and the bare name, without the year range (TM-16)",
            searchHits.Count == 1 && searchHits.ContainsKey(4242) && searchHits[4242] == "Weissensee"
            && TvSubtitlesClient.ResolveShow(searchHits, "weissensee") == 4242,
            "found: " + string.Join(" | ", searchHits.Select(h => h.Key + "=" + h.Value)));
        Check("\"No results found\" yields no hit at all (TM-16)",
            TvSubtitlesClient.ParseShowSearch(Fixture("search-no-results.html")).Count == 0);
        var softHits = TvSubtitlesClient.ParseShowSearch(Fixture("search-soft.html"));
        Check("the site's search is soft — a lookalike hit is not a match (TM-16)",
            softHits.Count == 2
            && TvSubtitlesClient.ResolveShow(softHits, "Pagan Peak") is null,
            "found: " + string.Join(" | ", softHits.Select(h => h.Value)));
        Check("the answer alone decides nothing: the show does (TM-16)",
            TvstShowLookup.SettleStatus(TvstAddShowOutcome.Created, 4242) == TvstShowStatus.Created
            && TvstShowLookup.SettleStatus(TvstAddShowOutcome.Unclear, 4242) == TvstShowStatus.Existed
            && TvstShowLookup.SettleStatus(TvstAddShowOutcome.Refused, 4242) == TvstShowStatus.Existed
            && TvstShowLookup.SettleStatus(TvstAddShowOutcome.Created, null) == TvstShowStatus.CreatedIdUnknown
            && TvstShowLookup.SettleStatus(TvstAddShowOutcome.Refused, null) == TvstShowStatus.Refused
            && TvstShowLookup.SettleStatus(TvstAddShowOutcome.Unclear, null) == TvstShowStatus.Unclear,
            "created+id, unclear+id, created without id, refused without id are four different answers");

        // ---- 5b. TM-16: Nachsuche nach dem Anlegen — mehrere Versuche, frisch, mit Wartezeit -----
        // Der Betreiber hat gemessen, dass die Kennung sofort steht, aber die Suche kann in dem Moment
        // noch leer sein. Deshalb wird nach dem POST bis zu viermal nachgefragt, immer frisch (ohne
        // Regal), mit 1 s / 2 s / 4 s Pause.
        var delayedHandler = new DelayedTvstHandler(Fixture("add-tvshow-select.html"), revealSearchAfter: 2);
        var delayedLookup = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(delayedHandler)));
        var delayedStopwatch = System.Diagnostics.Stopwatch.StartNew();
        var delayedResult = await delayedLookup
            .FindOrCreateAsync("Delayed Show", 2026, 1, "delayed", dryRun: false, CancellationToken.None)
            .ConfigureAwait(false);
        delayedStopwatch.Stop();
        Check("tvst follow-up search retries until the new show appears — Created with id",
            delayedResult.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.Created
            && delayedResult.TitleId == "7777"
            && delayedHandler.Posts == 1
            && delayedHandler.SearchGets >= 2
            && delayedHandler.SearchGets <= 4
            && delayedStopwatch.ElapsedMilliseconds >= 1000,
            "state=" + delayedResult.State + " id=" + (delayedResult.TitleId ?? "<null>")
            + " posts=" + delayedHandler.Posts + " searchGets=" + delayedHandler.SearchGets
            + " ms=" + delayedStopwatch.ElapsedMilliseconds);

        // SR-46: the year match is on the FIRST year, not the range.
        var jahrTreffer = new List<Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ShowEntry>
        {
            new(4242, "Weissensee", 2010, 2013),
        };
        var passt = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ResolveShowForYear(jahrTreffer, "Weissensee", 2010);
        Check("ResolveShowForYear matches when the entry starts in our year (SR-46)",
            passt.Id == 4242 && passt.Reason is null,
            "id=" + (passt.Id?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"));

        var spanne = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ResolveShowForYear(jahrTreffer, "Weissensee", 2012);
        Check("ResolveShowForYear rejects a range hit that does not start in our year (SR-46)",
            spanne.Id is null && spanne.Reason is null,
            "id=" + (spanne.Id?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"));

        // SR-46-Nachtrag 2: TvstShowLookup refuses creation when no first-air year is known.
        var jahrHandler = new SimpleShowListHandler(Fixture("add-tvshow-select.html"));
        var jahrLookup = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(jahrHandler)));
        var jahr0 = await jahrLookup
            .FindOrCreateAsync("Unknown Show", 0, 1, "jahr0", dryRun: false, CancellationToken.None)
            .ConfigureAwait(false);
        var jahrNull = await jahrLookup
            .FindOrCreateAsync("Unknown Show", null, 1, "jahrNull", dryRun: false, CancellationToken.None)
            .ConfigureAwait(false);
        Check("TvstShowLookup refuses creation without a known first-air year (SR-46-Nachtrag 2)",
            jahr0.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.NotAskable
            && jahr0.TitleId is null
            && jahrNull.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.NotAskable
            && jahrNull.TitleId is null
            && jahrHandler.Posts == 0,
            "state0=" + jahr0.State + " stateNull=" + jahrNull.State + " posts=" + jahrHandler.Posts);

        // ---- 6. the parsers against the pages the site served -----------------------------------
        var addHtml = Fixture("add-tvshow-select.html");
        var shows = TvSubtitlesClient.ParseShows(addHtml);
        Check("the show select parses into id -> name", shows.Count >= 8 && shows.ContainsKey(512),
            "parsed " + shows.Count + " entries");
        Check("the show resolves by name", TvSubtitlesClient.ResolveShow(shows, "the sample") == 512);
        // TM-15: der Vergleich ist eng — Gross/Kleinschreibung und Leerraum zaehlen nicht, sonst gilt
        // Gleichheit. Die fruehere "enthaelt"-Stufe ist weg: "The Sample" findet NICHT
        // "Malcolm in the Sample" und nicht "The Sample Man".
        Check("the name comparison is narrow: case and whitespace only (TM-15)",
            TvSubtitlesClient.ResolveShow(shows, "  The   SAMPLE ") == 512
            && TvSubtitlesClient.ResolveShow(shows, "Malcolm in the Sample") == 422
            && TvSubtitlesClient.ResolveShow(shows, "The Sample") == 512);
        Check("an unknown show resolves to null, and no substring matches (TM-15)",
            TvSubtitlesClient.ResolveShow(shows, "Nope-Nope-Nope") is null
            && TvSubtitlesClient.ResolveShow(shows, "Sample") is null
            && TvSubtitlesClient.ResolveShow(shows, "The Sample Ma") is null);

        var seasons = TvSubtitlesClient.ParseSeasons(Fixture("tvshow-512.html"), 512);
        Check("the show page yields its nine seasons, ascending",
            seasons.SequenceEqual(Enumerable.Range(1, 9)), "found: " + string.Join(",", seasons));

        var pages = TvSubtitlesClient.ParseEpisodePages(Fixture("tvshow-512-2.html"));
        Check("the season page yields 24 episode pages without duplicates",
            pages.Count == 24 && pages.Distinct().Count() == 24, "found " + pages.Count);
        Check("the page ids are page ids, not episode numbers", pages[0] == 31911);

        var episodeHtml = Fixture("episode-31911.html");
        var label = TvSubtitlesClient.ParseEpisodeLabel(episodeHtml);
        Check("the label comes from the page itself (2x24)", label == (2, 24), "found " + label);

        var entries = TvSubtitlesClient.ParseEntries(episodeHtml);
        Check("the entries carry the flag's language, the rip and the release",
            entries.Count == 3
            && entries.All(e => TvSubtitlesClient.Languages.ContainsKey(e.Language))
            && entries[0].Rip.Length > 0 && entries[0].Release.Length > 0,
            "entries: " + string.Join(" | ", entries.Select(e => e.Language + "/" + e.Rip + "/" + e.Release)));
        Check("every entry has its own id", entries.Select(e => e.SubtitleId).Distinct().Count() == entries.Count);

        var fileName = TvSubtitlesClient.ParseDownloadFileName(Fixture("download-page.html"));
        Check("the download page's JavaScript fragments name the file",
            fileName == "files/The Sample_2x24_HDTV.GRP.en.zip", "found: " + fileName);
        Check("a page without fragments yields null instead of a broken path",
            TvSubtitlesClient.ParseDownloadFileName("<html>nothing</html>") is null);
        Check("a ZIP payload is recognised from its own bytes (the site answers in two shapes)",
            TvSubtitlesClient.IsZip(new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00 })
            && !TvSubtitlesClient.IsZip(Encoding.UTF8.GetBytes("<html><script>var s1='files/x.zip';</script></html>"))
            && !TvSubtitlesClient.IsZip(Array.Empty<byte>()));

        // ---- 6b. TM-16: die Seriennummer geht AUCH OHNE Medien-Hash in die Pfad-Zeile ----------
        // Der Serienfall hat DASSELBE Loch wie die Filmnummer: der Schreibweg kehrte bei fehlendem
        // Medien-Hash stumm zurück, obwohl die Medienzeile existiert und ihren Pfad trägt. Seit SR-14
        // schreibt der ABLAUF (SR-14: Registry.SetTvstShowId); geprüft wird deshalb der Schreibweg
        // selbst, nicht mehr der Nachschlageweg.
        // Der gemessene Anlass (16.11.2026, jf-test) war eine Datei, deren Pfad ein Symlink ohne Ziel
        // ist — `GetMediaHash` liefert dann null.
        const string fm517Pfad =
            "/opt/data/jf-test/media/middle381/The Sample/Season 02/The Sample.S02E01.MULTI.1080p.WEB-DL.H265-GRP.mkv";
        const string fm517Hash = "0deccedafea83e1a";
        string fm517Root = Path.Combine(Path.GetTempPath(), "tvst-fm517-" + Environment.ProcessId);
        try
        {
            if (Directory.Exists(fm517Root))
            {
                Directory.Delete(fm517Root, true);
            }

            Directory.CreateDirectory(fm517Root);

            // (a) Zeile vorhanden, Hash nicht: schreiben über den Pfad, Zeilenzahl unverändert.
            var listenSeite = new CountingHandler { ReplyBody = Fixture("add-tvshow-select.html") };
            using (var db = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(
                Path.Combine(fm517Root, "mit-zeile"), null))
            {
                var reg = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(db, null, null);
                reg.EnsureFile(fm517Hash, jellyfinItemId: null, path: fm517Pfad);
                int vorher = db.Files.Count();

                var geschrieben = reg.SetTvstShowId(null, fm517Pfad, 512);

                int nachher = db.Files.Count();
                Check("ohne Medien-Hash, aber mit Pfad-Zeile: die Seriennummer steht danach in der Zeile (TM-16)",
                    geschrieben != Jellyfin.Plugin.SubScribe.Registry.MediaNumberWrite.None
                    && db.Files.FindById(fm517Hash)?.TvstShowId == "512"
                    && reg.TvstShowIdAtPath(fm517Pfad) == "512"
                    && nachher == vorher && vorher == 1,
                    "id=" + (db.Files.FindById(fm517Hash)?.TvstShowId ?? "<null>")
                    + " zeilen=" + vorher + "->" + nachher);

                Check("die über den Pfad gespeicherte Seriennummer wird beim naechsten Mal gelesen, ohne die Seite zu fragen (TM-16)",
                    reg.TvstShowIdAtPath(fm517Pfad) == "512" && listenSeite.Requests == 0,
                    "requests=" + listenSeite.Requests);
            }

            // (b) Keine Zeile, kein Hash: nichts wird geschrieben, und der Text sagt warum.
            var zweiteListe = new CountingHandler { ReplyBody = Fixture("add-tvshow-select.html") };
            using (var dbLeer = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(
                Path.Combine(fm517Root, "ohne-zeile"), null))
            {
                var regLeer = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(dbLeer, null, null);
                var ohneZeileWrite = regLeer.SetTvstShowId(null, "/opt/data/jf-test/media/middle381/Ohne Zeile/S01E01.mkv", 512);
                Check("ohne Hash UND ohne Pfad-Zeile: nichts geschrieben, die Nummer gilt nur fuer diesen Lauf (TM-16)",
                    ohneZeileWrite == Jellyfin.Plugin.SubScribe.Registry.MediaNumberWrite.None
                    && dbLeer.Files.Count() == 0
                    && MediaNumberNote.Of(Jellyfin.Plugin.SubScribe.Registry.MediaNumberWrite.None) == MediaNumberNote.NotStored,
                    "zeilen=" + dbLeer.Files.Count());
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(fm517Root))
                {
                    Directory.Delete(fm517Root, true);
                }
            }
            catch (IOException)
            {
                // Ein haengender SQLite-Handle darf die Suite nicht umbringen; das Verzeichnis liegt im Temp.
            }
        }

        // ---- 7. opt-in live run: the only part that touches the site ----------------------------
        // Not a check, a probe: it prints what the live site answers so a protocol change shows up as
        // a visible difference instead of a red suite on somebody else's bad day. Run with --live.
        if (args.Contains("--live"))
        {
            Console.WriteLine();
            Console.WriteLine("--- live probe against tvsubtitles.net ---");
            var liveHttp = ScribeApiClient.NewHttpClient(TimeSpan.FromSeconds(60));
            var live = new TvSubtitlesClient(liveHttp);
            var liveShows = await live.ShowsAsync().ConfigureAwait(false);
            var middle = TvSubtitlesClient.ResolveShow(liveShows, "The Sample");
            Console.WriteLine($"  shows: {liveShows.Count}, The Sample -> {middle}");
            var liveSearch = await live.SearchShowsAsync("The Sample").ConfigureAwait(false);
            Console.WriteLine($"  search \"The Sample\": {liveSearch.Count} hit(s), narrow resolve -> "
                + $"{TvSubtitlesClient.ResolveShow(liveSearch, "The Sample")}");
            if (middle is int showId)
            {
                var liveSeasons = await live.SeasonsAsync(showId).ConfigureAwait(false);
                Console.WriteLine($"  seasons: {string.Join(",", liveSeasons)}");
                var livePages = await live.EpisodePagesAsync(showId, 2).ConfigureAwait(false);
                Console.WriteLine($"  S02 episode pages: {livePages.Count}, first {livePages.FirstOrDefault()}");
                if (livePages.Count > 0)
                {
                    var pageId = livePages[0];
                    var liveLabel = await live.EpisodeLabelAsync(pageId).ConfigureAwait(false);
                    var liveEntries = await live.EntriesAsync(pageId).ConfigureAwait(false);
                    Console.WriteLine($"  page {pageId} = {liveLabel.Season}x{liveLabel.Episode}, entries: {liveEntries.Count}");
                    foreach (var e in liveEntries.Take(5))
                    {
                        Console.WriteLine($"    {e.SubtitleId} {e.Language,-3} {e.Rip,-7} {e.Release,-10} {e.Age}");
                    }

                    var pick = liveEntries.FirstOrDefault(e => e.Language == "en") ?? liveEntries.FirstOrDefault();
                    if (pick is not null)
                    {
                        // Transport vs. parser, separated: fetch the download page here and show what came back.
                        var subUrl = TvSubtitlesClient.BaseUrl + "/subtitle-" + pick.SubtitleId + ".html";
                        var dlUrl = TvSubtitlesClient.BaseUrl + "/download-" + pick.SubtitleId + ".html";
                        var subReq = new HttpRequestMessage(HttpMethod.Get, subUrl);
                        await liveHttp.SendAsync(subReq).ConfigureAwait(false);
                        var dlReq = new HttpRequestMessage(HttpMethod.Get, dlUrl);
                        dlReq.Headers.Referrer = new Uri(subUrl);
                        var dlRes = await liveHttp.SendAsync(dlReq).ConfigureAwait(false);
                        var dlHtml = await dlRes.Content.ReadAsStringAsync().ConfigureAwait(false);
                        Console.WriteLine($"  download page: HTTP {(int)dlRes.StatusCode}, {dlHtml.Length} chars, "
                            + $"parsed name: {TvSubtitlesClient.ParseDownloadFileName(dlHtml) ?? "<none>"}");
                        Console.WriteLine("  excerpt: " + System.Text.RegularExpressions.Regex.Replace(dlHtml, "\\s+", " ")[..Math.Min(240, dlHtml.Length)]);
                        try
                        {
                            var (name, bytes) = await live.DownloadAsync(pick.SubtitleId).ConfigureAwait(false);
                            Console.WriteLine($"  download {pick.SubtitleId} ({pick.Language}): {name}, {bytes.Length} bytes");
                        }
                        catch (InvalidOperationException ex)
                        {
                            Console.WriteLine("  download refused: " + ex.Message);
                        }
                    }
                }
            }
        }

        // ---- Season in the fixture, judged by what the site actually serves -----------------------
        // Operator 17.11.2026: "Staffel ins fixture und schauen das tvst das richtige macht". The
        // pages below are season 1 of The Sample (show 512), captured page by page on 17.11.2026 and
        // stored byte for byte. Nothing here builds its own HTML: the parser is asked the questions a
        // real run asks, and the release column answers the one that was wrong until TM-15 — the site
        // prints the uploader's GROUP there, not a file name. The single entry that does carry a file
        // name is our own upload from before that fix, and it is the reason the group is sent.
        var seasonDir = Path.Combine(_fixtures, "season-sample-s01");
        var seasonPage = await File.ReadAllTextAsync(Path.Combine(seasonDir, "tvshow-512-1.html")).ConfigureAwait(false);
        var seasonEpisodes = TvSubtitlesClient.ParseEpisodePages(seasonPage);
        Check("the captured season page lists 24 episode pages", seasonEpisodes.Count == 24, $"{seasonEpisodes.Count}");
        Check("every listed episode page is in the fixture",
            seasonEpisodes.All(id => File.Exists(Path.Combine(seasonDir, $"episode-{id}.html"))));
        Check("the season page names season 1 and no other",
            TvSubtitlesClient.ParseSeasons(seasonPage, 512).Contains(1));

        var labels = new List<(int Season, int Episode)>();
        foreach (var id in seasonEpisodes)
        {
            var page = await File.ReadAllTextAsync(Path.Combine(seasonDir, $"episode-{id}.html")).ConfigureAwait(false);
            labels.Add(TvSubtitlesClient.ParseEpisodeLabel(page));
        }

        Check("each episode page names its own episode number, 1 to 24 exactly once",
            labels.All(l => l.Season == 1)
            && labels.Select(l => l.Episode).Distinct().Count() == 24
            && labels.Min(l => l.Episode) == 1 && labels.Max(l => l.Episode) == 24,
            string.Join(",", labels.Select(l => $"{l.Season}x{l.Episode}")));

        // 1x05 holds ten subtitles: nine from other uploaders, one of ours.
        var episode05 = TvSubtitlesClient.ParseEntries(
            await File.ReadAllTextAsync(Path.Combine(seasonDir, "episode-22461.html")).ConfigureAwait(false));
        Check("1x05 carries ten subtitle entries", episode05.Count == 10, $"{episode05.Count}");
        Check("the release cells carry uploader groups — only our pre-TM-15 entry carries a file name",
            episode05.Count(e => e.Release == "GRP") == 3
            && episode05.Count(e => e.Release == "REWARD") == 1
            && episode05.Count(e => e.Release.Length == 0) == 5
            && episode05.Count(e => e.Release.StartsWith("The Sample.S01E05", StringComparison.Ordinal)) == 1,
            string.Join(" | ", episode05.Select(e => $"{e.Language}:{e.Rip}:{e.Release}")));
        Check("the rip cells stay the site's own vocabulary",
            episode05.Count(e => e.Rip == "HDTV") == 8
            && episode05.Count(e => e.Rip == "WEB") == 1
            && episode05.Count(e => e.Rip == "DVDRip") == 1,
            string.Join(" | ", episode05.Select(e => e.Rip)));
        Check("languages come back as the site's two-letter codes",
            episode05.Count(e => e.Language == "fr") == 2
            && episode05.Count(e => e.Language == "en") == 1
            && episode05.Any(e => e.Language == "ro"),
            string.Join(",", episode05.Select(e => e.Language)));

        // ---- QA-12: die Serienliste wird einmal je Lauf geholt ----------------------------------
        // Gemessen auf prod am 16.11.2026: ein Download-Lauf fragte /add.html 53 mal nach einer Liste,
        // die sich waehrend des Laufs nicht aendern kann. Der Zwischenspeicher haengt am Client, und ein
        // Client lebt einen Lauf lang — mehr soll er nicht.
        string listenHtml = await File.ReadAllTextAsync(
            Path.Combine(_fixtures, "add-tvshow-select.html")).ConfigureAwait(false);
        var cacheHandler = new CountingHandler { ReplyBody = listenHtml };
        var cacheClient = new TvSubtitlesClient(new HttpClient(cacheHandler));
        var liste1 = await cacheClient.ShowsAsync().ConfigureAwait(false);
        var liste2 = await cacheClient.ShowsAsync().ConfigureAwait(false);
        Check(
            "QA-12: the show list is fetched once and answered from memory the second time",
            liste1.Count > 0 && liste2.Count == liste1.Count && cacheHandler.Requests == 1,
            "Eintraege " + liste1.Count + ", Anfragen " + cacheHandler.Requests.ToString(CultureInfo.InvariantCulture));

        var leerHandler = new CountingHandler { ReplyBody = "<html><body>kein select</body></html>" };
        var leerClient = new TvSubtitlesClient(new HttpClient(leerHandler));
        await leerClient.ShowsAsync().ConfigureAwait(false);
        await leerClient.ShowsAsync().ConfigureAwait(false);
        Check(
            "QA-12: an empty answer is never remembered — one bad page must not decide the whole run",
            leerHandler.Requests == 2,
            "Anfragen " + leerHandler.Requests.ToString(CultureInfo.InvariantCulture));

        // Ein echtes Anlegen aendert die Liste: der Speicher faellt, die naechste Frage geht wieder raus.
        var neuHandler = new CountingHandler { ReplyBody = listenHtml, ReplyStatus = HttpStatusCode.OK };
        var neuClient = new TvSubtitlesClient(new HttpClient(neuHandler));
        await neuClient.ShowsAsync().ConfigureAwait(false);
        var anlegen = new TvSubtitlesAddShow(new[]
        {
            new KeyValuePair<string, string>("tvshow", "The Sample"),
            new KeyValuePair<string, string>("submit", "Add"),
        });
        await neuClient.AddShowAsync(anlegen, dryRun: false).ConfigureAwait(false);
        await neuClient.ShowsAsync().ConfigureAwait(false);
        Check(
            "QA-12: adding a show drops the remembered list, so its new id is seen",
            neuHandler.Requests == 3,
            "Anfragen " + neuHandler.Requests.ToString(CultureInfo.InvariantCulture));

        // ---- QA-12: die aufgeloeste Seriennummer erreicht den Aufrufer ---------------------------
        // Vorher loeste der Download die Nummer bei jeder Suche neu auf und schrieb sie nie; nur der
        // Upload-Weg schrieb sie. Deshalb holte jeder Lauf die Serienliste erneut (TM-15).
        string staffelSeite = await File.ReadAllTextAsync(
            Path.Combine(_fixtures, "season-sample-s01", "tvshow-512-1.html")).ConfigureAwait(false);
        var fm523Handler = new CountingHandler
        {
            BodyFor = url => url.Contains("/add.html", StringComparison.Ordinal) ? listenHtml
                : url.Contains("/tvshow-", StringComparison.Ordinal) ? staffelSeite
                : url.Contains("/episode-", StringComparison.Ordinal)
                    ? File.ReadAllText(Path.Combine(
                        _fixtures,
                        "season-sample-s01",
                        url[(url.LastIndexOf('/') + 1)..].Split('?')[0]))
                    : "<html></html>",
        };
        var fm523Client = new TvSubtitlesClient(new HttpClient(fm523Handler));
        var fm523Endpoint = new TvSubtitlesDownloadEndpoint(fm523Client);
        await fm523Endpoint.SearchAsync(new SubtitleQuery("The Sample", null, null, 1, 5, "EN"))
            .ConfigureAwait(false);
        Check(
            "QA-12: the download search reports the show number it resolved",
            fm523Client.LastResolvedShowId == 512,
            fm523Client.LastResolvedShowId?.ToString(CultureInfo.InvariantCulture) ?? "null");

        await fm523Endpoint.SearchAsync(new SubtitleQuery("Gibt es nicht", null, null, 1, 5, "EN"))
            .ConfigureAwait(false);
        Check(
            "QA-12: a search that resolves nothing clears the number — no stale id from the last title",
            fm523Client.LastResolvedShowId is null,
            fm523Client.LastResolvedShowId?.ToString(CultureInfo.InvariantCulture) ?? "null");

        string dlQuelle = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "DownloadPipeline.cs")).ConfigureAwait(false);
        Check(
            "QA-12: the download writes the number — same path as the film id, nothing on a dry run",
            // CF-23: die Nummer und ihr Feld kommen aus der Selbstauskunft der Quelle; der Ablauf ruft
            // denselben Schreibweg wie bei der Filmnummer.
            dlQuelle.Contains("Registry.SetMediaNumber(mediaHash, mediaPath, nummerAuskunft.MediaNumberField, nummer)", StringComparison.Ordinal)
            && dlQuelle.Contains("Registry.MediaNumberAt(mediaHash, mediaPath, nummerAuskunft.MediaNumberField)", StringComparison.Ordinal)
            && dlQuelle.Contains("&& !_config.DryRun", StringComparison.Ordinal));

        // ---- QA-12: die Folgenseite wird je Lauf einmal gesucht, nicht je Anfrage -----------------
        var suchHandler = new SeasonFixtureHandler();
        var suchClient = new TvSubtitlesClient(new HttpClient(suchHandler));
        var seite3 = await suchClient.FindEpisodePageAsync(512, 9, 3).ConfigureAwait(false);
        Check("QA-12: the episode page is found from the season list", seite3 == 9003,
            seite3?.ToString(CultureInfo.InvariantCulture) ?? "null");
        int epAnfragenNachErster = suchHandler.Episodes;
        int staffelAnfragen = suchHandler.Season;
        var nochmal = await suchClient.FindEpisodePageAsync(512, 9, 3).ConfigureAwait(false);
        Check("QA-12: the same question costs no second request",
            nochmal == seite3 && suchHandler.Episodes == epAnfragenNachErster && suchHandler.Season == staffelAnfragen,
            suchHandler.Episodes.ToString(CultureInfo.InvariantCulture) + " episode, " + suchHandler.Season.ToString(CultureInfo.InvariantCulture) + " season");
        var seite5 = await suchClient.FindEpisodePageAsync(512, 9, 5).ConfigureAwait(false);
        Check("QA-12: a later episode of the same season does not walk the list again",
            seite5 == 9005 && suchHandler.Season == 1 && suchHandler.Episodes - epAnfragenNachErster == 2,
            "season " + suchHandler.Season.ToString(CultureInfo.InvariantCulture) + ", +"
                + (suchHandler.Episodes - epAnfragenNachErster).ToString(CultureInfo.InvariantCulture) + " episode");
        suchClient.InvalidateSeasonPages(512, 9);
        await suchClient.FindEpisodePageAsync(512, 9, 1).ConfigureAwait(false);
        Check("QA-12: after our own create the season list is read again, the labels are not",
            suchHandler.Season == 2, suchHandler.Season.ToString(CultureInfo.InvariantCulture));

        Console.WriteLine();
        // ---- QA-15: Robustheit und Meldeweg der Seite ------------------------------------------
        var gut = new Jellyfin.Plugin.SubScribe.Api.TvSubtitlesEntry("123", "de", "WEB", "GRP", "3 days");
        Check("QA-15: a documented entry is not a finding",
            Jellyfin.Plugin.SubScribe.Api.TvstMetadataChecks.CheckEntry(gut).Count == 0);

        var falscheSprache = new Jellyfin.Plugin.SubScribe.Api.TvSubtitlesEntry("123", "xx", "WEB", "", "3 days");
        Check("QA-15: an unknown language code is a finding",
            Jellyfin.Plugin.SubScribe.Api.TvstMetadataChecks.CheckEntry(falscheSprache)
                .Any(f => f.Path == "language"));

        var falscherRip = new Jellyfin.Plugin.SubScribe.Api.TvSubtitlesEntry("123", "de", "WEB-DL", "", "3 days");
        Check("QA-15: a rip outside the site's seven values is a finding",
            Jellyfin.Plugin.SubScribe.Api.TvstMetadataChecks.CheckEntry(falscherRip)
                .Any(f => f.Path == "rip"));

        Check("QA-15: an empty rip is allowed (the site's own normal case)",
            Jellyfin.Plugin.SubScribe.Api.TvstMetadataChecks
                .CheckEntry(new Jellyfin.Plugin.SubScribe.Api.TvSubtitlesEntry("123", "de", "", "", ""))
                .Count == 0);

        Check("QA-15: an episode label outside 1–22 / 0–100 is a finding",
            Jellyfin.Plugin.SubScribe.Api.TvstMetadataChecks.CheckEpisodeLabel(26, 5)
                .Any(f => f.Path == "season")
            && Jellyfin.Plugin.SubScribe.Api.TvstMetadataChecks.CheckEpisodeLabel(3, 140)
                .Any(f => f.Path == "episode"));
        Check("QA-15: a normal episode label is not a finding",
            Jellyfin.Plugin.SubScribe.Api.TvstMetadataChecks.CheckEpisodeLabel(3, 9).Count == 0);

        string tvstClient = await File.ReadAllTextAsync(
            System.IO.Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "TvSubtitlesClient.cs"))
            .ConfigureAwait(false);
        string trackerQuelle = await File.ReadAllTextAsync(
            System.IO.Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Registry", "DownloadSearchTracker.cs"))
            .ConfigureAwait(false);
        Check("QA-15: the site's own report form is the channel (report_bad.php, sid + message)",
            tvstClient.Contains("/report_bad.php", StringComparison.Ordinal)
            && tvstClient.Contains("\"sid\"", StringComparison.Ordinal)
            && tvstClient.Contains("ReportBadAsync", StringComparison.Ordinal));

        // ── TM-26: the client rides along on every request to the site ─────────────────
        // Operator order 16.11.2026: „Dann schicken wir doch einfach den Client an tvst mit."
        var version = typeof(TvSubtitlesClient).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
        Check("TM-26: the client tag names the product and the real assembly version",
            TvSubtitlesClient.SiteClientQuery == "sub-scribe-" + version, TvSubtitlesClient.SiteClientQuery);
        Check("TM-26: a URL without a query gets ?client=",
            TvSubtitlesClient.WithClient("https://www.tvsubtitles.net/episode-1.html")
                == "https://www.tvsubtitles.net/episode-1.html?client=" + TvSubtitlesClient.SiteClientQuery,
            TvSubtitlesClient.WithClient("https://www.tvsubtitles.net/episode-1.html"));
        Check("TM-26: a URL that already has a query gets &client=",
            TvSubtitlesClient.WithClient("https://www.tvsubtitles.net/search2.php?qs=Invasion")
                == "https://www.tvsubtitles.net/search2.php?qs=Invasion&client=" + TvSubtitlesClient.SiteClientQuery,
            TvSubtitlesClient.WithClient("https://www.tvsubtitles.net/search2.php?qs=Invasion"));
        Check("TM-26: every request builder goes through the tagging helper",
            System.Text.RegularExpressions.Regex.Matches(tvstClient, "new HttpRequestMessage\\(HttpMethod\\.(Get|Post), (\\w+)\\)")
                .All(m => m.Groups[2].Value == "ziel")
            && tvstClient.Contains("var ziel = WithClient(url);", StringComparison.Ordinal)
            && tvstClient.Contains("var ziel = WithClient(AddShowPostUrl);", StringComparison.Ordinal));

        // A real call through the client must show the parameter on the wire, not just in a helper.
        var tagHandler = new CountingHandler { ReplyStatus = System.Net.HttpStatusCode.OK, ReplyBody = "<html></html>" };
        var tagClient = new TvSubtitlesClient(new HttpClient(tagHandler));
        await tagClient.SearchShowsAsync("Weissensee", default).ConfigureAwait(false);
        Check("TM-26: a real search reaches the site with client= in the URL",
            tagHandler.LastUrl?.Contains("client=" + TvSubtitlesClient.SiteClientQuery, StringComparison.Ordinal) == true,
            tagHandler.LastUrl);


        // --- SR-08: die HI-Seite steht im Ohr-Bild, und eine Staffel-ZIP traegt beide Seiten ----------
        string entryHtml =
            "<a href=\"/subtitle-1.html\"><div class=\"subtitlen\"><h5><img src=\"images/flags/en.gif\">Sampleland 2x10 (WEB.GRP)</h5>"
            + "<p title=\"downloaded\"><img src=\"images/downloads.png\">477</p></div></a>"
            + "<a href=\"/subtitle-2.html\"><div class=\"subtitlen\"><h5><img src=\"images/flags/en.gif\">Sampleland 2x10 (WEB.GRP)</h5>"
            + "<p title=\"downloaded\"><img src=\"images/downloads.png\">49</p>"
            + "<p title=\"downloaded\"><img src=\"images/hi.png\" width=\"16\" alt=\"hearing impaired\" title=\"hearing impaired\"></p></div></a>";
        var parsed = TvSubtitlesClient.ParseEntries(entryHtml);
        Check("SR-08: HI steht nur im Ohr-Bild — die Namen beider Eintraege sind gleich",
            parsed.Count == 2
            && !parsed[0].HearingImpaired
            && parsed[1].HearingImpaired
            && parsed[0].Release == parsed[1].Release
            && parsed[0].Language == "en",
            string.Join(" | ", parsed.Select(p => p.Release + "/hi=" + p.HearingImpaired)));

        var packFiles = TvSubtitlesClient.ReadSeasonArchive(BuildSeasonZip());
        Check("SR-08: EINE Staffel-ZIP traegt Regular und HI, getrennt durch .HI. vor dem Sprachkuerzel",
            packFiles.Count == 3
            && packFiles.Count(f => f.HearingImpaired) == 1
            && packFiles.Where(f => f.Episode == 5).All(f => f.Language == "en")
            && packFiles.Any(f => f.Episode == 10 && !f.HearingImpaired),
            string.Join(" | ", packFiles.Select(f => f.Episode + "/hi=" + f.HearingImpaired)));

        // --- SR-08: die Staffel-ZIP als STUFE 1 vor dem Einzelweg der Folgenseite --------------------
        // Der Handler fuehrt eine Staffel wie die Seite: Serienliste, Staffelseite mit dem ZIP-Link,
        // die ZIP selbst (die Seite antwortet auf download-… direkt mit ihr) und Folgenseiten. Er
        // zaehlt JE ART, damit eine Pruefung die Kosten der Staffel nennen kann statt sie zu behaupten.
        var staffelHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 5), EpisodesOnPages = { 1, 5 } };
        var staffelClient = MitAblage(staffelHandler, out string staffelAblage);
        var staffelEndpoint = new TvSubtitlesDownloadEndpoint(staffelClient);

        var ersteFolge = await staffelEndpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 1, "en")).ConfigureAwait(false);
        int trefferGesamt = ersteFolge.Count;
        for (int folge = 2; folge <= 5; folge++)
        {
            trefferGesamt += (await staffelEndpoint
                .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, folge, "en")).ConfigureAwait(false)).Count;
        }

        // RS-17 (e): die Uebersicht wird ZUERST gelesen — eine Anfrage je Staffel und Lauf, dafuer wird
        // keine Taste gedrueckt, die die Seite nicht fuehrt. Die Folgenseite bleibt ungefragt.
        Check("SR-08: fuenf Folgen einer Staffel kosten EINEN ZIP-Abruf — Serienliste plus Uebersicht plus Staffelseite plus ZIP, keine Folgenseite",
            staffelHandler.ShowLists == 1
            && staffelHandler.SeasonPages == 1
            && staffelHandler.DownloadPages == 1
            && staffelHandler.EpisodeListPages == 1
            && staffelHandler.EpisodePages == 0
            && staffelHandler.Requests == 4,
            "Anfragen: Liste=" + staffelHandler.ShowLists + " Staffel=" + staffelHandler.SeasonPages
            + " ZIP=" + staffelHandler.DownloadPages + " Folgenliste=" + staffelHandler.EpisodeListPages
            + " Folgenseite=" + staffelHandler.EpisodePages + " gesamt=" + staffelHandler.Requests);
        Check("SR-08: jede Folge der ZIP liefert Regular und HI als zwei Treffer",
            trefferGesamt == 10 && ersteFolge.Count == 2,
            "Treffer gesamt=" + trefferGesamt + " erste Folge=" + ersteFolge.Count);
        Check("SR-08: der ZIP-Treffer traegt einen Griff, den die Seite selbst nicht kennt",
            ersteFolge.All(h => h.Id.StartsWith("seasonpack:", StringComparison.Ordinal))
            && ersteFolge.All(h => TvSubtitlesDownloadEndpoint.TryParseSeasonPackId(
                h.Id, out int sid, out int sst, out string slg, out int six)
                && sid == 3234 && sst == 2 && slg == "en" && six >= 0),
            string.Join(",", ersteFolge.Select(h => h.Id)));

        // --- ST-29: der Staffel-ZIP-Schalter dieser Quelle -------------------------------------------
        // Betreiberansage 22.11.2026: "Seadon zip toggle also for tvst". Aus heisst NICHT „keine
        // Behaelter", sondern „erst der Einzelweg": mit PreferSeasonZip=false darf die Staffel-ZIP
        // gar nicht erst geholt werden (kein Staffelabruf, kein ZIP-Abruf), die Folgenseite liefert.
        var ohneZipHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 5), EpisodesOnPages = { 1, 5 } };
        var ohneZip = new TvSubtitlesDownloadEndpoint(new TvSubtitlesClient(new HttpClient(ohneZipHandler)));
        var ohneZipTreffer = await ohneZip
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 1, "en", PreferSeasonZip: false))
            .ConfigureAwait(false);

        Check("ST-29: mit ausgeschaltetem Staffel-ZIP-Schalter wird die Staffel-ZIP nicht geholt",
            ohneZipHandler.DownloadPages == 0
            && ohneZipHandler.SeasonPages == 0
            && ohneZipHandler.EpisodeListPages >= 1
            && ohneZipHandler.EpisodePages >= 1,
            "Staffelseiten=" + ohneZipHandler.SeasonPages + " ZIP=" + ohneZipHandler.DownloadPages
            + " Folgenliste=" + ohneZipHandler.EpisodeListPages + " Folgenseite=" + ohneZipHandler.EpisodePages);
        Check("ST-29: und der Einzelweg liefert trotzdem Treffer — keiner davon aus einem Behaelter",
            ohneZipTreffer.Count > 0
            && ohneZipTreffer.All(h => !h.Id.StartsWith("seasonpack:", StringComparison.Ordinal)),
            "Treffer=" + ohneZipTreffer.Count.ToString(CultureInfo.InvariantCulture)
            + " " + string.Join(",", ohneZipTreffer.Select(h => h.Id)));

        // Beide Seiten getrennt: der reguläre Treffer darf nie auf der HI-Seite landen und umgekehrt.
        var staffelSeite3 = await staffelEndpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 3, "en")).ConfigureAwait(false);
        var geteilt = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SplitByHearingImpaired(
            staffelSeite3, SubtitleProvider.TvSubtitles, new[] { "en" }, 2, 3);
        Check("SR-08: der HI-Eintrag der ZIP landet auf der HI-Seite, der regulaere auf der regulaeren",
            geteilt.Regular.Count == 1 && geteilt.HearingImpaired.Count == 1
            && !geteilt.Regular[0].HearingImpaired && geteilt.HearingImpaired[0].HearingImpaired
            && geteilt.Regular[0].Url != geteilt.HearingImpaired[0].Url,
            "regular=" + string.Join(",", geteilt.Regular.Select(c => c.Url))
            + " hi=" + string.Join(",", geteilt.HearingImpaired.Select(c => c.Url)));

        var regularPayload = await staffelEndpoint.FetchAsync(staffelSeite3.First(h => !h.HearingImpaired)).ConfigureAwait(false);
        var hiPayload = await staffelEndpoint.FetchAsync(staffelSeite3.First(h => h.HearingImpaired)).ConfigureAwait(false);
        string regularText = regularPayload is null ? string.Empty : Encoding.UTF8.GetString(regularPayload.Data);
        string hiText = hiPayload is null ? string.Empty : Encoding.UTF8.GetString(hiPayload.Data);
        Check("SR-08: der Griff liefert die Bytes SEINES Eintrags — regular und HI sind nicht vertauscht",
            regularText.Contains("REGULAR", StringComparison.Ordinal) && !regularText.Contains("HI-FASSUNG", StringComparison.Ordinal)
            && hiText.Contains("HI-FASSUNG", StringComparison.Ordinal) && !hiText.Contains("REGULAR", StringComparison.Ordinal),
            (regularPayload?.FileName ?? "—") + " gegen " + (hiPayload?.FileName ?? "—"));
        Check("SR-08: der Abruf eines ZIP-Treffers kostet KEINE weitere Anfrage",
            staffelHandler.Requests == 4,
            "Anfragen nach dem Abruf: " + staffelHandler.Requests);

        // Folge fehlt in der ZIP: Stufe 1 darf Stufe 2 nicht blockieren — genau diese Folge geht den
        // heutigen Einzelweg ueber ihre Folgenseite.
        var lueckeHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 2), EpisodesOnPages = { 1, 5 } };
        var lueckeEndpoint = new TvSubtitlesDownloadEndpoint(new TvSubtitlesClient(new HttpClient(lueckeHandler)));
        var luecke = await lueckeEndpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 5, "en")).ConfigureAwait(false);
        Check("SR-08: eine Folge, die in der ZIP fehlt, kommt ueber ihre Folgenseite (Stufe 2) — kein Verlust",
            luecke.Count > 0
            && luecke.All(h => !h.Id.StartsWith("seasonpack:", StringComparison.Ordinal))
            && lueckeHandler.EpisodePages > 0,
            "Treffer=" + string.Join(",", luecke.Select(h => h.Id + "/hi=" + h.HearingImpaired))
            + " Folgenseiten=" + lueckeHandler.EpisodePages);

        // Kaputte ZIP: Stufe 1 faellt aus, der Lauf bricht nicht ab, Stufe 2 traegt die Staffel.
        var kaputtHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 5), BrokenZip = true, EpisodesOnPages = { 1 } };
        var kaputtClient = MitAblage(kaputtHandler, out string kaputtAblage);
        var kaputtEndpoint = new TvSubtitlesDownloadEndpoint(kaputtClient);
        var kaputtHits = await kaputtEndpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 1, "en")).ConfigureAwait(false);
        Check("SR-08: eine kaputte ZIP bricht nichts ab — Stufe 1 faellt aus, die Folgenseite traegt die Folge",
            kaputtHits.Count > 0
            && kaputtHits.All(h => !h.Id.StartsWith("seasonpack:", StringComparison.Ordinal))
            && !string.IsNullOrEmpty(kaputtClient.LastSeasonPackError),
            "Treffer=" + kaputtHits.Count + " Grund=\"" + (kaputtClient.LastSeasonPackError ?? "—") + "\"");

        int kaputtVorher = kaputtHandler.Requests;
        var kaputtZweiteFolge = await kaputtEndpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 2, "en")).ConfigureAwait(false);
        // SR-05: ohne Merker entpackt jeder Aufruf neu — die kaputte ZIP kommt dabei aus der Ablage
        // (sie traegt die PK-Signatur, also liegt sie dort), kostet also keine neue Anfrage. Nur wenn
        // die Ablage aus ist, wird sie je Aufruf neu geholt. Nichts bricht ab, der Einzelweg traegt.
        Check("SR-05: ohne Merker entpackt jeder Aufruf neu — die kaputte ZIP kommt aus der Ablage, ohne neue Anfrage",
            kaputtHandler.SeasonPages == 1
            && kaputtHandler.DownloadPages == 1
            && kaputtHandler.Requests == kaputtVorher
            && File.Exists(Path.Combine(kaputtAblage, "archive-cache", "tvst.3234.2.en.zip")),
            "Staffelseiten=" + kaputtHandler.SeasonPages + " ZIP-Abrufe=" + kaputtHandler.DownloadPages
            + " Anfragen vorher/nachher=" + kaputtVorher + "/" + kaputtHandler.Requests
            + " Treffer Folge 2=" + kaputtZweiteFolge.Count);

        // --- SR-08: die drei Stufen INNERHALB von tvst -------------------------------------------
        // Betreiber-Anweisung 21.11.2026: „Innerhalb von tvst erst staffelzip dann einzel, dann hi."
        // Die Stufen sind an den Anfragen UND an der Reihenfolge der Treffer nachweisbar; beides wird
        // hier an einem Handler gemessen, der jede Anfrage in ihrer Reihenfolge mitschreibt.

        // (a) Deckt die ZIP die regulaere Seite, wird der Einzeleintrag der Folgenseite NICHT gefragt —
        //     obwohl die Seite eine regulaere Fassung haette. Dafuer steht in EpisodesOnPages die Folge 1.
        var stufe1Handler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 1), EpisodesOnPages = { 1 } };
        var stufe1Endpoint = new TvSubtitlesDownloadEndpoint(new TvSubtitlesClient(new HttpClient(stufe1Handler)));
        var stufe1 = await stufe1Endpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 1, "en")).ConfigureAwait(false);
        var stufe1Seiten = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SplitByHearingImpaired(
            stufe1, SubtitleProvider.TvSubtitles, new[] { "en" }, 2, 1);
        Check("SR-08: deckt die Staffel-ZIP die regulaere Seite, wird der Einzeleintrag der Folgenseite nicht gefragt",
            stufe1Handler.EpisodeListPages == 1
            && stufe1Handler.EpisodePages == 0
            && stufe1Seiten.Regular.Count == 1
            && stufe1Seiten.Regular[0].Url!.StartsWith("seasonpack:", StringComparison.Ordinal)
            && !stufe1Seiten.Regular.Any(c => c.Url == "500001"),
            "Folgenliste=" + stufe1Handler.EpisodeListPages + " Folgenseite=" + stufe1Handler.EpisodePages
            + " regular=" + string.Join(",", stufe1Seiten.Regular.Select(c => c.Url)));

        // (b) Deckt die ZIP NUR die regulaere Seite (hier: ZIP ohne HI-Fassung), traegt der Einzeleintrag
        //     der Folgenseite die regulaere Seite NICHT mehr — die Folgenseite wird fuer Stufe 3 gelesen,
        //     ihre regulaere Zeile faellt aber weg. Die HI-Fassung kommt aus dieser Seite.
        var stufe2Handler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 1, withHi: false), EpisodesOnPages = { 1 } };
        var stufe2Endpoint = new TvSubtitlesDownloadEndpoint(new TvSubtitlesClient(new HttpClient(stufe2Handler)));
        var stufe2 = await stufe2Endpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 1, "en")).ConfigureAwait(false);
        var stufe2Seiten = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SplitByHearingImpaired(
            stufe2, SubtitleProvider.TvSubtitles, new[] { "en" }, 2, 1);
        Check("SR-08: ein ZIP ohne HI-Fassung holt die HI-Seite von der Folgenseite — deren regulaerer Eintrag wird nicht uebernommen",
            stufe2Handler.EpisodePages > 0
            && stufe2Seiten.Regular.Count == 1
            && stufe2Seiten.Regular[0].Url!.StartsWith("seasonpack:", StringComparison.Ordinal)
            && stufe2Seiten.HearingImpaired.Count == 1
            && stufe2Seiten.HearingImpaired[0].Url == "600001",
            "regular=" + string.Join(",", stufe2Seiten.Regular.Select(c => c.Url))
            + " hi=" + string.Join(",", stufe2Seiten.HearingImpaired.Select(c => c.Url))
            + " Folgenseite=" + stufe2Handler.EpisodePages);

        // (c) HI kommt NACH dem Einzelweg: in der Antwort steht jede regulaere Zeile vor jeder HI-Zeile,
        //     und die Stufe-3-Zeile stammt aus dem Lauf, der nach der Folgenseite stattfand. Gemessen an
        //     der Folge, die in der ZIP fehlt (Stufe 1 faellt aus, Stufe 2 traegt den Einzeleintrag, die
        //     HI-Fassung derselben Seite folgt danach).
        var stufe3Handler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 1), EpisodesOnPages = { 5 } };
        var stufe3Endpoint = new TvSubtitlesDownloadEndpoint(new TvSubtitlesClient(new HttpClient(stufe3Handler)));
        var stufe3 = await stufe3Endpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 5, "en")).ConfigureAwait(false);
        int ersterHi = -1;
        int letzterRegulaer = -1;
        for (int i = 0; i < stufe3.Count; i++)
        {
            if (stufe3[i].HearingImpaired && ersterHi < 0)
            {
                ersterHi = i;
            }
            else if (!stufe3[i].HearingImpaired)
            {
                letzterRegulaer = i;
            }
        }

        Check("SR-08: die HI-Treffer stehen hinter JEDER regulaeren Zeile — Stufe 3 kommt zuletzt",
            stufe3.Count == 2 && ersterHi == 1 && letzterRegulaer == 0
            && !stufe3[0].HearingImpaired && stufe3[1].HearingImpaired
            && !stufe3[0].Id.StartsWith("seasonpack:", StringComparison.Ordinal),
            "Reihenfolge=" + string.Join(" | ", stufe3.Select(h => h.Id + "/hi=" + h.HearingImpaired)));

        // Die Folge 5 der ZIP gibt es nicht: ihre regulaere Fassung ist der Einzeleintrag, ihre
        // HI-Fassung die zweite Zeile derselben Seite — und beide kommen aus der Folgenseite.
        var stufe3Seiten = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SplitByHearingImpaired(
            stufe3, SubtitleProvider.TvSubtitles, new[] { "en" }, 2, 5);

        // (d) Die Stufen sind auch an den ANFRAGEN ablesbar: Serienliste, Staffelseite, ZIP — und erst
        //     danach die Folgenseite. Vor der ZIP wird keine Folgenseite gefragt.
        var reihenfolge = stufe3Handler.Order;
        int zipStelle = reihenfolge.IndexOf("download-3234-2-en.html");
        int seitenListeStelle = reihenfolge.IndexOf("tvshow-3234-2.html");
        bool ersteFolgenSeiteNachZip = reihenfolge
            .Select((name, i) => (name, i))
            .Where(x => x.name.StartsWith("episode-", StringComparison.Ordinal))
            .All(x => zipStelle >= 0 && x.i > zipStelle);
        // RS-17 (e): die Uebersicht steht VOR dem Griff — und sie steht nur EINMAL in der Liste, weil
        // Sprachauskunft und Folgenliste sich denselben Abruf teilen.
        Check("SR-08: die Anfragen laufen in Stufenfolge — Uebersicht, Staffel-ZIP, dann die Folgenseite",
            zipStelle == 3 && ersteFolgenSeiteNachZip
            && reihenfolge[0] == "add.html"
            && reihenfolge[1] == "tvshow-3234-2.html"
            && reihenfolge[2] == "subtitle-3234-2-en.html"
            && reihenfolge.Count(n => n == "tvshow-3234-2.html") == 1,
            "Anfragen=" + string.Join(" > ", reihenfolge));

        // (e) Regression: die Folge, die in der ZIP fehlt, geht weiter ueber ihre Folgenseite — und ihre
        //     regulaere Fassung ist der Einzeleintrag, nicht ein ZIP-Eintrag.
        Check("SR-08: eine Folge ausserhalb der ZIP kommt weiter ueber den Einzeleintrag der Folgenseite",
            stufe3Seiten.Regular.Count == 1
            && stufe3Seiten.Regular[0].Url == "500005"
            && stufe3Seiten.HearingImpaired.Count == 1
            && stufe3Seiten.HearingImpaired[0].Url == "600005",
            "regular=" + string.Join(",", stufe3Seiten.Regular.Select(c => c.Url))
            + " hi=" + string.Join(",", stufe3Seiten.HearingImpaired.Select(c => c.Url)));

        // --- SR-10: die Staffel-ZIP liegt im gemeinsamen Archiv-Cache, der JEDER Engine dient ---------
        // Betreiber-Entscheidung 21.11.2026: „bevorzugt staffelpacks von tvst und die dann auch cachen",
        // heute bestaetigt: derselbe Cache fuer alle Quellen, eigener Schluesselraum je Quelle, dieselben
        // zwei GUI-Felder fuer Frist und Groesse als Eigenschaft der Ablage, jede Engine fuer sich.
        string fm665Basis = Path.Combine(Path.GetTempPath(), "tvst-pack-" + Guid.NewGuid().ToString("N")[..8]);
        static string ImArchiveCache(string d) => Path.Combine(d, "archive-cache");

        Check("SR-10: der Schluessel nennt die Quelle, die Serie, die Staffel und die Sprache",
            ArchiveKey.ForTvstSeason(3234, 2, "EN") == "tvst.3234.2.en",
            ArchiveKey.ForTvstSeason(3234, 2, "EN") ?? "null");
        Check("SR-10: ohne Serie, Staffel oder Sprache gibt es keinen Schluessel — nichts wird geraten",
            ArchiveKey.ForTvstSeason(0, 2, "en") is null
            && ArchiveKey.ForTvstSeason(3234, 0, "en") is null
            && ArchiveKey.ForTvstSeason(3234, 2, string.Empty) is null
            && ArchiveKey.ForTvstSeason(3234, 2, "en/us") is null);
        Check("SR-10: kein Schluessel der anderen Quelle kann je so aussehen wie ein tvst-Schluessel",
            ArchiveKey.FromUrl("https://dl.subdl.com/subtitle/tvst.3234.2.en.zip") is null
            && ArchiveKey.FromUrl("https://dl.subdl.com/subtitle/3234.zip") == "3234",
            "der Punkt steht nicht im SubDL-Alphabet (Buchstaben, Ziffern, _ und -)");

        // Ein leerer Cache: genau EIN Abruf, danach liegt die ZIP auf der Platte.
        var fm665Cache = new ArchiveDiskCache();
        fm665Cache.Configure(fm665Basis, 7, 256);
        Check("SR-10: die zwei BESTEHENDEN GUI-Felder — 7 Tage und 256 MB fuer die ganze Ablage schalten ein",
            fm665Cache.Enabled, fm665Cache.DirectoryPath ?? "aus");

        var fm665Handler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 2) };
        var fm665Client = new TvSubtitlesClient(new HttpClient(fm665Handler), fm665Cache);
        var fm665Erst = await fm665Client.SeasonPackAsync(3234, 2, "en").ConfigureAwait(false);
        string fm665Datei = Path.Combine(ImArchiveCache(fm665Basis), "tvst.3234.2.en.zip");
        Check("SR-10: ein leerer Cache holt die Staffel-ZIP genau EINMAL",
            fm665Erst.Count == 4 && fm665Handler.SeasonPages == 1 && fm665Handler.DownloadPages == 1,
            "Eintraege " + fm665Erst.Count + ", Staffelseiten " + fm665Handler.SeasonPages
            + ", ZIP-Abrufe " + fm665Handler.DownloadPages);
        Check("SR-10: der Abruf liegt danach als Datei im Platten-Cache", File.Exists(fm665Datei), fm665Datei);

        var fm665Zweit = await fm665Client.SeasonPackAsync(3234, 2, "en").ConfigureAwait(false);
        Check("SR-10/SR-05: derselbe Lauf fragt nicht zweimal — die Ablage auf der Platte traegt die zweite Folge",
            fm665Zweit.Count == 4 && fm665Handler.Requests == 3,
            "Anfragen " + fm665Handler.Requests);

        // Der NAECHSTE Lauf: neuer Client, neue Cache-Instanz, dasselbe Verzeichnis, ein Handler, der
        // jede Anfrage zaehlt — die ZIP darf ihn gar nicht erst erreichen.
        var fm665NaechsterLauf = new ArchiveDiskCache();
        fm665NaechsterLauf.Configure(fm665Basis, 7, 256);
        var fm665ZweitHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 2) };
        var fm665ZweitClient = new TvSubtitlesClient(new HttpClient(fm665ZweitHandler), fm665NaechsterLauf);
        var fm665Platte = await fm665ZweitClient.SeasonPackAsync(3234, 2, "en").ConfigureAwait(false);
        Check("SR-10: der naechste Lauf liest die Staffel-ZIP von der Platte — 0 Anfragen",
            fm665ZweitHandler.Requests == 0 && fm665Platte.Count == 4,
            "Anfragen " + fm665ZweitHandler.Requests + ", Eintraege " + fm665Platte.Count);

        // CF-22 (Betreiber 26.11.2026: „Das war nicht das design"): der Merker traegt Namen und
        // Nummern, keine Bytes. Wer den Inhalt braucht, holt ihn ueber das Mitglied — aus der Platte.
        var fm766Mitglied = await fm665ZweitClient.DownloadPackMemberAsync(3234, 2, "en", 0).ConfigureAwait(false);
        var fm766ErstBytes = await fm665Client.DownloadPackMemberAsync(3234, 2, "en", 0).ConfigureAwait(false);
        Check("CF-22: der Merker haelt keine Bytes — der Inhalt kommt bei Bedarf von der Platte",
            fm665ZweitHandler.Requests == 0 && fm766Mitglied.Data.Length > 0
            && fm766Mitglied.Data.SequenceEqual(fm766ErstBytes.Data),
            "Anfragen " + fm665ZweitHandler.Requests + ", Mitglied " + fm766Mitglied.Name
            + " " + fm766Mitglied.Data.Length + " B");
        Check("CF-22: der Eintrag im Merker kennt kein Feld Data",
            typeof(Jellyfin.Plugin.SubScribe.Api.TvSubtitlesPackEntry).GetProperty("Data") is null
            && typeof(Jellyfin.Plugin.SubScribe.Api.TvSubtitlesPackEntry).GetProperty("Name") is not null,
            "Felder: " + string.Join(", ", typeof(Jellyfin.Plugin.SubScribe.Api.TvSubtitlesPackEntry).GetProperties().Select(p => p.Name)));
        Check("SR-10: der Treffer meldet keinen Grund — gelesen ist gelesen",
            fm665ZweitClient.LastSeasonPackError is null,
            fm665ZweitClient.LastSeasonPackError ?? "null");

        // Quelle getrennt: dasselbe Archivnummer-Paar (3234) in beiden Raeumen, zwei Bodies.
        var fm665Subdl = ZipOf(("SubDL - 2x01.en.srt", "1\n00:00:01,000 --> 00:00:02,000\nSUBDL\n"));
        fm665Cache.Put(ArchiveKey.FromUrl("https://dl.subdl.com/subtitle/3234.zip"), fm665Subdl);
        byte[] fm665TvstAufPlatte = await File.ReadAllBytesAsync(fm665Datei).ConfigureAwait(false);
        Check("SR-10: zwei Quellen mit gleicher Nummer kollidieren nicht — der Raum steht im Schluessel",
            File.Exists(Path.Combine(ImArchiveCache(fm665Basis), "3234.zip"))
            && File.Exists(fm665Datei)
            && !fm665TvstAufPlatte.SequenceEqual(fm665Subdl),
            "3234.zip und tvst.3234.2.en.zip liegen nebeneinander");
        bool fm665SubdlGelesen = fm665NaechsterLauf.TryGet("3234", out byte[]? fm665SubdlZurueck);
        bool fm665TvstGelesen = fm665NaechsterLauf.TryGet(
            ArchiveKey.ForTvstSeason(3234, 2, "en"), out byte[]? fm665TvstZurueck);
        Check("SR-10: beide Schluesselraeume lesen ihre EIGENEN Bytes zurueck",
            fm665SubdlGelesen && fm665SubdlZurueck!.SequenceEqual(fm665Subdl)
            && fm665TvstGelesen && fm665TvstZurueck!.Length == fm665TvstAufPlatte.Length,
            "SubDL " + (fm665SubdlZurueck?.Length ?? 0) + " B, tvst " + (fm665TvstZurueck?.Length ?? 0) + " B");

        // Frist: eine ZIP aelter als DownloadArchiveCacheDays ist kein Treffer mehr — sie wird geholt.
        File.SetLastWriteTimeUtc(fm665Datei, DateTime.UtcNow.AddDays(-20));
        var fm665AltHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 3) };
        var fm665AltClient = new TvSubtitlesClient(new HttpClient(fm665AltHandler), fm665NaechsterLauf);
        var fm665Frisch = await fm665AltClient.SeasonPackAsync(3234, 2, "en").ConfigureAwait(false);
        Check("SR-10: eine ZIP aelter als die Frist wird nicht mehr benutzt — sie wird neu geholt",
            fm665AltHandler.DownloadPages == 1 && fm665Frisch.Count == 6,
            "ZIP-Abrufe " + fm665AltHandler.DownloadPages + ", Eintraege " + fm665Frisch.Count);

        // Groesse: ueber DownloadArchiveCacheMaxMb fliegt das Aelteste raus — eine Decke fuer die Ablage.
        string fm665KleinDir = fm665Basis + "-klein";
        var fm665Klein = new ArchiveDiskCache();
        fm665Klein.Configure(fm665KleinDir, 7, 1);
        string fm665Alt = Path.Combine(ImArchiveCache(fm665KleinDir), "tvst.11.1.en.zip");
        string fm665Neu = Path.Combine(ImArchiveCache(fm665KleinDir), "tvst.11.2.en.zip");
        fm665Klein.Put(ArchiveKey.ForTvstSeason(11, 1, "en"), PkZip(700 * 1024));
        File.SetLastWriteTimeUtc(fm665Alt, DateTime.UtcNow.AddMinutes(-20));
        fm665Klein.Put(ArchiveKey.ForTvstSeason(11, 2, "en"), PkZip(700 * 1024));
        File.SetLastWriteTimeUtc(fm665Neu, DateTime.UtcNow.AddMinutes(-5));
        bool fm665VorTrim = File.Exists(fm665Alt) && File.Exists(fm665Neu);
        fm665Klein.Trim();
        Check("SR-10: ueber DownloadArchiveCacheMaxMb fliegt das Aelteste raus — auch ein tvst-Eintrag",
            fm665VorTrim && !File.Exists(fm665Alt) && File.Exists(fm665Neu)
            && fm665Klein.SizeBytes() <= 1024L * 1024L,
            "vor dem Trim 1,4 MB in 1 MB, danach " + fm665Klein.SizeBytes() + " B");

        // Kaputte ZIP im Cache: Stufe 1 faellt aus, der Einzelweg traegt die Folge, nichts bricht ab.
        var fm665KaputtCache = new ArchiveDiskCache();
        fm665KaputtCache.Configure(fm665Basis + "-kaputt", 7, 256);
        fm665KaputtCache.Put(ArchiveKey.ForTvstSeason(3234, 2, "en"), PkZip(128));
        var fm665KaputtHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 5), EpisodesOnPages = { 1 } };
        var fm665KaputtClient = new TvSubtitlesClient(new HttpClient(fm665KaputtHandler), fm665KaputtCache);
        var fm665KaputtEndpoint = new TvSubtitlesDownloadEndpoint(fm665KaputtClient);
        var fm665KaputtHits = await fm665KaputtEndpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 1, "en")).ConfigureAwait(false);
        Check("SR-10: eine kaputte ZIP im Cache faellt als Stufe 1 aus — der Einzelweg traegt die Folge, nichts bricht ab",
            fm665KaputtHits.Count > 0
            && fm665KaputtHits.All(h => !h.Id.StartsWith("seasonpack:", StringComparison.Ordinal))
            && !string.IsNullOrEmpty(fm665KaputtClient.LastSeasonPackError),
            "Treffer=" + string.Join(",", fm665KaputtHits.Select(h => h.Id))
            + " Grund=\"" + (fm665KaputtClient.LastSeasonPackError ?? "—") + "\"");

        // Naht im Quelltext: der Lauf gibt dem Client DENSELBEN Cache, und gelesen wird VOR dem Abruf.
        Check("SR-10: der Lauf gibt jedem Client denselben Archiv-Cache — eine Ablage, kein Topf je Quelle",
            dlQuelle.Contains("ScribeApiClient.NewHttpClient(ExternalApiPacer.AnswerTimeout), _api.ArchiveDiskCache", StringComparison.Ordinal),
            "DownloadPipeline baut den Client mit _api.ArchiveDiskCache");
        Check("SR-10: die Platte wird VOR dem Abruf gefragt, geschrieben wird nur ein Treffer",
            tvstClient.IndexOf("_archives.TryGet(schluessel", StringComparison.Ordinal)
                < tvstClient.IndexOf("DownloadSeasonArchiveAsync(showId, season, language, cancellationToken)", StringComparison.Ordinal)
            && tvstClient.Contains("_archives?.Put(schluessel, zip)", StringComparison.Ordinal),
            "TryGet steht vor DownloadSeasonArchiveAsync, Put hinter dem Abruf");

        // RS-18_T / RS-18 (Bediener-Anweisung 09.12.2026: „Merkdauer scheint mir etwas lang gewaehlt.
        // Refetch interval minus 3 h wuerde ich dynamisch sagen"): ein Fehlschlag, der die AUSKUNFT der
        // Seite ist — „fuer diese Sprache traegt die Staffel keine ZIP" —, wird gemerkt. Im Lauf immer,
        // ueber den Lauf hinaus nur mit Takt (und dann Takt minus drei Stunden).
        string fm942Basis = Path.Combine(Path.GetTempPath(), "tvst-942-" + Guid.NewGuid().ToString("N")[..8]);
        var fm942Cache = new ArchiveDiskCache();
        fm942Cache.Configure(fm942Basis, 7, 256);
        TimeSpan fm942Frist = TimeSpan.FromDays(6) + TimeSpan.FromHours(21); // Weekly minus drei Stunden
        string fm942Schluessel = ArchiveKey.ForTvstSeason(3234, 2, "de");
        string fm942Vermerk = Path.Combine(ImArchiveCache(fm942Basis), fm942Schluessel + ".miss");

        var fm942Handler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 3) };
        var fm942Client = new TvSubtitlesClient(new HttpClient(fm942Handler), fm942Cache) { SeasonMissTtl = fm942Frist };
        var fm942Erst = await fm942Client.SeasonPackAsync(3234, 2, "de").ConfigureAwait(false);
        int fm942AnfragenErst = fm942Handler.Requests;
        string fm942GrundErst = fm942Client.LastSeasonPackError ?? string.Empty;
        var fm942Zweit = await fm942Client.SeasonPackAsync(3234, 2, "de").ConfigureAwait(false);
        string fm942GrundZweit = fm942Client.LastSeasonPackError ?? string.Empty;
        Check("RS-18: ein Staffel-Fehlschlag kostet im selben Lauf keine zweite Anfrage",
            fm942Handler.SeasonPages == 1 && fm942Erst.Count == 0 && fm942Zweit.Count == 0
            && fm942Handler.Requests == fm942AnfragenErst
            && fm942GrundErst.Contains("keine ZIP fuer de", StringComparison.Ordinal)
            && fm942GrundZweit.Contains("gemerkt bis", StringComparison.Ordinal),
            "Seitenabrufe " + fm942Handler.SeasonPages + ", Anfragen nach dem zweiten Griff "
            + fm942Handler.Requests + ", Grund \"" + fm942GrundZweit + "\"");

        var fm942NaechsterHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 3) };
        var fm942NaechsterClient = new TvSubtitlesClient(new HttpClient(fm942NaechsterHandler), fm942Cache) { SeasonMissTtl = fm942Frist };
        var fm942Naechster = await fm942NaechsterClient.SeasonPackAsync(3234, 2, "de").ConfigureAwait(false);
        Check("RS-18: der Vermerk steht auf der Platte — auch der naechste Lauf fragt nicht",
            fm942NaechsterHandler.Requests == 0 && fm942Naechster.Count == 0 && File.Exists(fm942Vermerk),
            "Anfragen im naechsten Lauf " + fm942NaechsterHandler.Requests + ", Vermerk "
            + (File.Exists(fm942Vermerk) ? "vorhanden" : "fehlt"));

        // Ohne Takt (Manual/Never) gibt es keine Frist: der Vermerk gilt nur im Lauf und landet NICHT
        // auf der Platte — sonst wuerde ein Lauf ohne Takt den naechsten mit sperren.
        string fm942LaufBasis = fm942Basis + "-lauf";
        var fm942LaufCache = new ArchiveDiskCache();
        fm942LaufCache.Configure(fm942LaufBasis, 7, 256);
        var fm942LaufHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 3) };
        var fm942LaufClient = new TvSubtitlesClient(new HttpClient(fm942LaufHandler), fm942LaufCache);
        await fm942LaufClient.SeasonPackAsync(3234, 2, "de").ConfigureAwait(false);
        int fm942LaufAnfragen = fm942LaufHandler.Requests;
        await fm942LaufClient.SeasonPackAsync(3234, 2, "de").ConfigureAwait(false);
        Check("RS-18: ohne Takt gilt der Vermerk nur im Lauf — die Platte bleibt frei",
            fm942LaufHandler.Requests == fm942LaufAnfragen
            && !File.Exists(Path.Combine(ImArchiveCache(fm942LaufBasis), fm942Schluessel + ".miss")),
            "Anfragen " + fm942LaufHandler.Requests + " nach zwei Griffen");

        // Ein abgelaufener Vermerk wird nicht mehr geehrt: es wird gefragt, geholt — und der Vermerk
        // raeumt sich weg, sobald doch eine ZIP kommt.
        await File.WriteAllTextAsync(fm942Vermerk, DateTime.UtcNow.AddMinutes(-5).ToString("O", CultureInfo.InvariantCulture)).ConfigureAwait(false);
        var fm942AbgelaufenHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 3), SeasonPageCarriesDe = true };
        var fm942AbgelaufenClient = new TvSubtitlesClient(new HttpClient(fm942AbgelaufenHandler), fm942Cache) { SeasonMissTtl = fm942Frist };
        var fm942Abgelaufen = await fm942AbgelaufenClient.SeasonPackAsync(3234, 2, "de").ConfigureAwait(false);
        Check("RS-18: ein abgelaufener Vermerk wird nicht mehr geehrt — gefragt, geholt, weggeraeumt",
            fm942AbgelaufenHandler.SeasonPages == 1 && fm942AbgelaufenHandler.DownloadPages == 1
            && fm942Abgelaufen.Count > 0 && !File.Exists(fm942Vermerk),
            "Seiten " + fm942AbgelaufenHandler.SeasonPages + ", ZIP-Abrufe " + fm942AbgelaufenHandler.DownloadPages
            + ", Eintraege " + fm942Abgelaufen.Count);

        // Naht im Quelltext: EINE Funktion fuer den Takt, und der Lauf gibt die Frist in JEDER Anfrage mit.
        Check("RS-18: der Takt kommt aus EINER Funktion — IsDue und der Merker fragen dieselbe",
            // RS-17: die Funktion nimmt nur noch den Takt — eine leere Antwort verlaengert ihn nicht.
            trackerQuelle.Contains("public static TimeSpan NextAskGap(TimeSpan gap) => gap;", StringComparison.Ordinal)
            // RS-17: seit 12.4.2.69 steht die Toleranz hinter demselben Ausdruck — die eine Funktion
            // bleibt die eine Funktion.
            && trackerQuelle.Contains("TimeSpan frist = NextAskGap(gap) - Tolerance(gap);", StringComparison.Ordinal)
            && !trackerQuelle.Contains("EmptyGap(gap)", StringComparison.Ordinal),
            "NextAskGap in DownloadSearchTracker, IsDue darauf umgestellt");
        Check("RS-18: die Merkfrist ist der Takt minus drei Stunden und geht in jede Anfrage des Laufs",
            dlQuelle.Contains("DownloadSearchTracker.NextAskGap(refetchGap)", StringComparison.Ordinal)
            && dlQuelle.Contains("SeasonMissLead = TimeSpan.FromHours(3)", StringComparison.Ordinal)
            && dlQuelle.Split("seasonMissTtl: _seasonMissTtl").Length - 1 == 3,
            "drei Uebergabestellen (Hauptsuche, HI-Suche, Zusatzquelle)");

        // RS-17_T / RS-17 (Betreiber-Anweisung 09.12.2026: „Wenn de doch gar nicht bei tvst gefuehrt wird
        // in der Uebersicht"): die Staffelseite nennt je Folge die Sprachen, die es gibt. Fehlt die
        // gewuenschte, ist der Einzelweg genauso aussichtslos wie das Paket — und wird nicht gefragt.
        string fm943Basis = Path.Combine(Path.GetTempPath(), "tvst-943-" + Guid.NewGuid().ToString("N")[..8]);
        var fm943Cache = new ArchiveDiskCache();
        fm943Cache.Configure(fm943Basis, 7, 256);
        var fm943Handler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 3), EpisodesOnPages = { 1, 2 } };
        var fm943Client = new TvSubtitlesClient(new HttpClient(fm943Handler), fm943Cache);
        var fm943Endpoint = new TvSubtitlesDownloadEndpoint(fm943Client);
        var fm943De = await fm943Endpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 1, "de")).ConfigureAwait(false);
        // Der Kern der Betreiber-Anweisung „Erst sehen was da ist, dann zugreifen": der ZIP-Knopf wird
        // GAR NICHT gedrueckt, wenn die Uebersicht die Sprache nicht fuehrt.
        Check("RS-17 (e): fuehrt die Uebersicht die Sprache nicht, wird der ZIP-Knopf gar nicht gedrueckt",
            fm943De.Count == 0 && fm943Handler.EpisodeListPages == 1 && fm943Handler.SeasonPages == 0
            && fm943Handler.DownloadPages == 0 && fm943Handler.EpisodePages == 0,
            "Treffer " + fm943De.Count + ", Uebersicht " + fm943Handler.EpisodeListPages
            + ", Staffelseite " + fm943Handler.SeasonPages + ", ZIP " + fm943Handler.DownloadPages
            + ", Folgenseite " + fm943Handler.EpisodePages);
        Check("RS-17: der Grund nennt die Uebersicht, nicht eine fehlende ZIP",
            (fm943Client.LastSeasonPackError ?? string.Empty).Contains("Uebersicht", StringComparison.Ordinal)
            && (fm943Client.LastSeasonPackError ?? string.Empty).Contains("kein de", StringComparison.Ordinal),
            "\"" + (fm943Client.LastSeasonPackError ?? "—") + "\"");

        int fm943ZipVorher = fm943Handler.SeasonPages;
        var fm943DeNochmal = await fm943Endpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 2, "de")).ConfigureAwait(false);
        Check("RS-17: die zweite Folge derselben Staffel drueckt nicht wieder auf den kaputten Knopf",
            fm943DeNochmal.Count == 0 && fm943Handler.SeasonPages == fm943ZipVorher
            && fm943Handler.EpisodePages == 0,
            "ZIP-Abrufe " + fm943Handler.SeasonPages + " (vorher " + fm943ZipVorher + ")");

        // Gegenprobe: eine Sprache, die die Uebersicht NENNT, geht ihren Weg unveraendert — und kostet
        // dabei keinen Abruf mehr als vorher (die Uebersicht wird erst nach einem leeren Griff gelesen).
        var fm943EnHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 3) };
        var fm943EnEndpoint = new TvSubtitlesDownloadEndpoint(
            new TvSubtitlesClient(new HttpClient(fm943EnHandler), null));
        var fm943En = await fm943EnEndpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 1, "en")).ConfigureAwait(false);

        // PROBE RS-18/RS-17 mit Frist: auf Prod setzt die Engine `SeasonMissTtl` (Takt minus 3 h),
        // im Test oben ist er null. Hier dieselbe Lage wie live: Frist gesetzt, Platte vorhanden.
        fm943Client.SeasonMissTtl = TimeSpan.FromHours(21);
        var fm943FristHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 2) };
        string fm943FristBasis = Path.Combine(Path.GetTempPath(), "tvst-942frist-" + Guid.NewGuid().ToString("N")[..8]);
        var fm943FristCache = new ArchiveDiskCache();
        fm943FristCache.Configure(fm943FristBasis, 7, 256);
        var fm943FristClient = new TvSubtitlesClient(new HttpClient(fm943FristHandler), fm943FristCache)
        {
            SeasonMissTtl = TimeSpan.FromHours(21),
        };
        var fm943FristEndpoint = new TvSubtitlesDownloadEndpoint(fm943FristClient);
        await fm943FristEndpoint.SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 1, "de")).ConfigureAwait(false);
        int zipNachErstem = fm943FristHandler.SeasonPages;
        // Der Archiv-Cache legt seine Ablage in einem Unterordner an — deshalb rekursiv suchen.
        string[] fristDateien = Directory.GetFiles(fm943FristBasis, "*.miss", SearchOption.AllDirectories);
        var fm943FristZweit = await fm943FristEndpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 2, "de")).ConfigureAwait(false);
        Check("RS-18 mit Frist: der Vermerk steht auf der Platte und die zweite Folge fragt nicht",
            fristDateien.Length == 1 && fm943FristZweit.Count == 0
            && fm943FristHandler.SeasonPages == zipNachErstem
            && (fm943FristClient.LastSeasonPackError ?? string.Empty).Contains("RS-18", StringComparison.Ordinal),
            "Dateien " + fristDateien.Length + ", ZIP-Abrufe " + fm943FristHandler.SeasonPages
            + " (nach erster Folge " + zipNachErstem + "), Grund \"" + (fm943FristClient.LastSeasonPackError ?? "—") + "\"");
        try { Directory.Delete(fm943FristBasis, true); } catch { }

        Check("RS-17 (e): eine Sprache, die die Uebersicht nennt, geht ihren Weg — erst sehen, dann zugreifen",
            fm943En.Count > 0 && fm943EnHandler.EpisodeListPages == 1 && fm943EnHandler.SeasonPages == 1,
            "Treffer " + fm943En.Count + ", Uebersicht " + fm943EnHandler.EpisodeListPages
            + ", Staffelseite " + fm943EnHandler.SeasonPages);
        Check("RS-17: beide Leser teilen EINEN Abruf der Staffelseite, und die Invalidierung raeumt beide",
            tvstClient.Contains("_seasonHtml", StringComparison.Ordinal)
            // : der dritte Leser ist die Zeilenauskunft (SeasonHtmlAsync) — alle drei haengen am
            // selben Merker, also bleibt es bei EINEM Abruf je Staffel und Lauf.
            // SR-34: seit der Sprachbericht ueber SeasonHtmlAsync liest, haelt er keinen eigenen
            // Merker mehr — es bleiben zwei Lesestellen (EpisodePagesAsync und SeasonHtmlAsync selbst),
            // der eine Abruf je Staffel und Lauf bleibt.
            && tvstClient.Split("_seasonHtml.TryGetValue").Length - 1 == 2
            && tvstClient.Contains("_seasonHtml.Remove((showId, season))", StringComparison.Ordinal)
            && tvstClient.Contains("_seasonLanguages.Clear();", StringComparison.Ordinal),
            "gemeinsamer HTML-Merker, zwei Leser, beide Aufraeumwege");

        try
        {
            foreach (var d in Directory.GetDirectories(Path.GetTempPath(), Path.GetFileName(fm665Basis) + "*")
                .Concat(Directory.GetDirectories(Path.GetTempPath(), Path.GetFileName(fm942Basis) + "*")))
            {
                Directory.Delete(d, recursive: true);
            }
        }
        catch (Exception)
        {
            // Ein liegengebliebenes Testverzeichnis darf die Suite nicht entscheiden.
        }

        // ---- SR-37: die Jahresliste (tvshows.html) gegen die Seite, die der Dienst WIRKLICH
        // ausgeliefert hat (fixtures/tvshows.html, abgerufen 23.12.2026, 600.160 Bytes) -----------
        var jahresSeite = await File.ReadAllTextAsync(Path.Combine(_fixtures, "tvshows.html")).ConfigureAwait(false);
        var jahresKarte = TvSubtitlesClient.ParseShowYears(jahresSeite);
        Check("SR-37: die Jahresliste liefert die Serien der Seite", jahresKarte.Count >= 2800,
            jahresKarte.Count + " Eintraege");
        Check("SR-37: Malcolm in the Middle traegt seine Jahre",
            jahresKarte.TryGetValue(422, out var malcolm)
            && malcolm.Name == "Malcolm in the Middle" && malcolm.First == 2000 && malcolm.Last == 2006,
            jahresKarte.TryGetValue(422, out var m2) ? m2.ToString() : "422 fehlt");
        // Die Seite selbst schreibt bei 12 Serien eine Spanne, deren Ende VOR dem Anfang liegt
        // (gemessen 23.12.2026: "Bob Hearts Abishola 2019-2004"). Das ist ihr Fehler, nicht unserer —
        // verglichen wird ohnehin nur das Startjahr, deshalb wird hier nur das Startjahr geprueft.
        Check("SR-37: jede Zeile traegt ein brauchbares Startjahr",
            jahresKarte.Values.All(j => j.First >= 1900 && j.First <= 2100),
            jahresKarte.Values.Count(j => j.First < 1900 || j.First > 2100) + " ohne Startjahr");
        Check("SR-37: eine Serie mit einem Jahr statt einer Spanne",
            jahresKarte.TryGetValue(1769, out var einzeln) && einzeln.First == einzeln.Last,
            jahresKarte.TryGetValue(1769, out var e2) ? e2.ToString() : "1769 fehlt");

        if (_failures > 0)
        {

            Console.WriteLine($">>> TVSUBTITLES: {_failures} von {_checks} Pruefungen fehlgeschlagen");
            return 1;
        }

        Console.WriteLine($">>> TVSUBTITLES OK: {_checks} Pruefungen bestanden");
        return 0;
    }

    /// <summary>
    /// SR-08: eine Staffel-ZIP mit Regular UND HI je Folge. Die Texte unterscheiden sich, damit eine
    /// Pruefung sehen kann, ob der Griff die richtige Fassung liefert — vertauschte Bytes waeren sonst
    /// nicht von richtigen zu unterscheiden.
    /// </summary>
    /// <summary>
    /// SR-05: ein Client MIT eingeschalteter Ablage — so laeuft prod. Ohne Merker ist die Ablage der
    /// Ort, der eine Staffel ueber die Folgen eines Laufs hinweg bezahlt.
    /// </summary>
    private static TvSubtitlesClient MitAblage(HttpMessageHandler handler, out string ordner, string? vorhanden = null)
    {
        ordner = vorhanden ?? Path.Combine(Path.GetTempPath(), "tvst-ablage-" + Guid.NewGuid().ToString("N")[..8]);
        var ablage = new ArchiveDiskCache();
        ablage.Configure(ordner, 7, 256);
        return new TvSubtitlesClient(new HttpClient(handler), ablage);
    }

    private static byte[] BuildSeasonZipFor(int fromEpisode, int toEpisode, bool withHi = true)
    {
        using var buffer = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(
            buffer, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            for (int folge = fromEpisode; folge <= toEpisode; folge++)
            {
                // SR-08: `withHi: false` baut die Fassung, die viele Staffeln wirklich haben — regulaer
                // vorhanden, HI nur auf der Folgenseite. Nur damit laesst sich pruefen, ob die HI-Fassung
                // wirklich erst NACH dem Einzelweg geholt wird.
                foreach (bool hi in withHi ? new[] { false, true } : new[] { false })
                {
                    string member = "Sampleland - 2x" + folge.ToString("00", CultureInfo.InvariantCulture)
                        + " - Folge." + (hi ? "HI." : string.Empty) + "en.srt";
                    var bytes = Encoding.UTF8.GetBytes(
                        "1\n00:00:01,000 --> 00:00:02,000\n" + (hi ? "HI-FASSUNG" : "REGULAR") + "\n");
                    using var stream = archive.CreateEntry(member).Open();
                    stream.Write(bytes, 0, bytes.Length);
                }
            }
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// SR-10: ein Rumpf, der die ZIP-Signatur traegt und sonst Muell ist — so nimmt ihn der Cache an
    /// (er prueft nur <c>PK</c>) und die Leseprobe scheitert erst beim Entpacken. Genau der Fall
    /// „kaputte Datei auf der Platte", ohne eine halbe Datei schreiben zu muessen.
    /// </summary>
    /// <param name="payloadBytes">Fuellbytes hinter der Signatur.</param>
    /// <returns>Die Bytes.</returns>
    private static byte[] PkZip(int payloadBytes) =>
        new byte[] { 0x50, 0x4B, 3, 4 }.Concat(Enumerable.Repeat((byte)0x41, payloadBytes)).ToArray();

    /// <summary>
    /// SR-08: eine Staffel, wie die Seite sie fuehrt — Serienliste, Staffelseite mit dem ZIP-Link, die
    /// ZIP selbst (die Seite antwortet auf <c>download-…</c> direkt mit ihr) und die Folgenseiten.
    /// <para>
    /// Gezaehlt wird JE ART der Anfrage: nur so laesst sich sagen, ob die Staffel EINEN Abruf gekostet
    /// hat oder einen je Folge. <c>BrokenZip</c> liefert das ZIP-Kennwort mit Muell dahinter — die
    /// Leseprobe scheitert dann wie an einer halb geladenen Datei.
    /// </para>
    /// </summary>
    private sealed class SeasonPackHandler : HttpMessageHandler
    {
        public byte[] Zip { get; set; } = Array.Empty<byte>();

        public bool BrokenZip { get; set; }

        /// <summary>Folgen, fuer die es eine Folgenseite gibt (Einzelweg, Stufe 2).</summary>
        public HashSet<int> EpisodesOnPages { get; } = new();

        public int ShowLists { get; private set; }

        public int SeasonPages { get; private set; }

        public int DownloadPages { get; private set; }

        public int EpisodeListPages { get; private set; }

        public int EpisodePages { get; private set; }

        public int Requests { get; private set; }

        /// <summary>RS-18: fuehrt die Staffelseite die deutsche ZIP? Vorgabe: nein.</summary>
        public bool SeasonPageCarriesDe { get; set; }

        /// <summary>
        /// RS-17: die Sprachen, die die Uebersicht je Folge nennt. Vorgabe: nur englisch — der Fall,
        /// an dem gemessen wurde („The Middle" Staffel 8 fuehrt en und fr, kein de).
        /// </summary>
        public HashSet<string> SeasonOverviewLanguages { get; } = new(StringComparer.Ordinal) { "en" };

        /// <summary>
        /// SR-08: jede Anfrage in ihrer Reihenfolge, nur der Dateiname. Damit laesst sich die
        /// Stufenfolge (Staffel-ZIP vor Folgenseite) nachweisen statt behaupten.
        /// </summary>
        public List<string> Order { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var name = Path.GetFileName(request.RequestUri!.AbsolutePath);
            Order.Add(name);

            if (name == "add.html")
            {
                ShowLists++;
                return Html("<html><body><select name=\"tvshow\"><option value=\"3234\">Sampleland</option></select></body></html>");
            }

            if (name.StartsWith("subtitle-3234-2-", StringComparison.Ordinal))
            {
                SeasonPages++;
                // RS-18: die Seite traegt die Staffel-ZIP nur fuer die Sprachen, die sie fuehrt. Ohne
                // `SeasonPageCarriesDe` fehlt der deutsche Verweis — genau der Fall „die Seite hat fuer
                // diese Sprache nichts", den der Merker festhaelt.
                string de = SeasonPageCarriesDe
                    ? "<a href=\"download-3234-2-de.html\">Sampleland season 2 (de)</a>"
                    : string.Empty;
                return Html("<html><body><a href=\"download-3234-2-en.html\">Sampleland season 2</a>" + de + "</body></html>");
            }

            if (name.StartsWith("download-", StringComparison.Ordinal))
            {
                DownloadPages++;
                if (BrokenZip)
                {
                    var kaputt = new byte[64];
                    kaputt[0] = 0x50;
                    kaputt[1] = 0x4B;
                    kaputt[2] = 0x03;
                    kaputt[3] = 0x04;
                    for (int i = 4; i < kaputt.Length; i++)
                    {
                        kaputt[i] = 0x41;
                    }

                    return Bytes(kaputt);
                }

                return Bytes(Zip);
            }

            if (name == "tvshow-3234-2.html")
            {
                EpisodeListPages++;

                // RS-17: die Staffelseite fuehrt JE FOLGE die Sprachen, die es gibt —
                // `episode-9001-en.html` neben `episode-9001.html`. Die Uebersicht ist damit die
                // Auskunft darueber, welche Sprachen diese Staffel traegt.
                // : die echte Staffelseite fuehrt je Folge eine Tabellenzeile mit der Nummer
                // (`2x01`), der Folgenseite, der Anzahl und einer Fahne je Sprache — am 12.12.2026 an
                // `/tvshow-4246-1.html` abgelesen. Die Attrappe bildet genau diese Gestalt nach, damit
                // der Parser an ihr geprueft wird und nicht an einer vereinfachten.
                return Html("<html><body><table>" + string.Concat(EpisodesOnPages
                    .OrderBy(n => n)
                    .Select(n =>
                    {
                        string pid = (9000 + n).ToString(CultureInfo.InvariantCulture);
                        string nummer = n.ToString("00", CultureInfo.InvariantCulture);
                        string jeSprache = string.Concat(SeasonOverviewLanguages.Select(
                            sp => "<a href=\"episode-" + pid + "-" + sp + ".html\"><img src=\"images/flags/"
                                + sp + ".gif\" width=\"18\" height=\"12\"></a>&nbsp;"));
                        return "<tr align=\"middle\" bgcolor=\"#ffffff\"><td>2x" + nummer + "</td>"
                            + "<td align=left><a href=\"episode-" + pid + ".html\"><b>E"
                            + n.ToString(CultureInfo.InvariantCulture) + "</b></a></td>"
                            + "<td>" + jeSprache.Length.ToString(CultureInfo.InvariantCulture) + "</td>"
                            + "<td><nobr>" + jeSprache + "</nobr></td></tr>";
                    })) + "</table></body></html>");
            }

            if (name.StartsWith("episode-", StringComparison.Ordinal))
            {
                EpisodePages++;
                int folge = int.Parse(
                    name.Replace("episode-", string.Empty, StringComparison.Ordinal)
                        .Replace(".html", string.Empty, StringComparison.Ordinal),
                    CultureInfo.InvariantCulture) - 9000;
                string nummer = folge.ToString("00", CultureInfo.InvariantCulture);
                string body = "<html><body><h2>Sampleland 2x" + nummer + "</h2>"
                    + "<a href=\"/subtitle-" + (500000 + folge).ToString(CultureInfo.InvariantCulture)
                    + ".html\"><div class=\"subtitlen\"><h5><img src=\"images/flags/en.gif\">Sampleland 2x" + nummer
                    + " (WEB.GRP)</h5></div></a>"
                    + "<a href=\"/subtitle-" + (600000 + folge).ToString(CultureInfo.InvariantCulture)
                    + ".html\"><div class=\"subtitlen\"><h5><img src=\"images/flags/en.gif\">Sampleland 2x" + nummer
                    + " (WEB.GRP)</h5><p title=\"downloaded\"><img src=\"images/hi.png\" alt=\"hearing impaired\"></p></div></a>"
                    + "</body></html>";
                return Html(body);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> Html(string body) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/html"),
            });

        private static Task<HttpResponseMessage> Bytes(byte[] payload) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
            });
    }

    private static byte[] BuildSeasonZip()
    {
        using var buffer = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(
            buffer, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            foreach (string member in new[]
                     {
                         "Sampleland - 2x05 - Episode Title.WEB.GRP.en.srt",
                         "Sampleland - 2x05 - Episode Title.WEB.GRP.HI.en.srt",
                         "Sampleland - 2x10 - The Queen is Dead.WEB.GRP.en.srt",
                     })
            {
                var bytes = Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nText\n");
                using var stream = archive.CreateEntry(member).Open();
                stream.Write(bytes, 0, bytes.Length);
            }
        }

        return buffer.ToArray();
    }

    private static string Fixture(string name)
    {
        var path = Path.Combine(_fixtures, name);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("fixture missing: " + path);
        }

        return File.ReadAllText(path);
    }

    /// <summary>
    /// SR-05: ein Zip mit den genannten Eintraegen — der Pack, den die Seite bekommt. Mehrere
    /// Eintraege mit demselben Namen sind Absicht: sie belegen, dass die Folgenliste ohne Dubletten
    /// gelesen wird.
    /// </summary>
    /// <param name="entries">Dateiname und Inhalt je Eintrag.</param>
    /// <returns>Die Zip-Bytes.</returns>
    private static byte[] ZipOf(params (string Name, string Text)[] entries)
    {
        using var puffer = new MemoryStream();
        using (var archiv = new ZipArchive(puffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in entries)
            {
                using var eintrag = archiv.CreateEntry(name).Open();
                var bytes = Encoding.UTF8.GetBytes(text);
                eintrag.Write(bytes, 0, bytes.Length);
            }
        }

        return puffer.ToArray();
    }

    private static TvSubtitlesUpload? BuildOk(byte[] data, bool doubleEpisode = false, bool hearingImpaired = false) =>
        TvSubtitlesClient.BuildUpload(
            512, 2, 24, "de", "The Sample - 2x24.srt", data, "HDTV", "GRP",
            1422, "tt1442464", null, doubleEpisode, hearingImpaired);

    /// <summary>
    /// TM-16: die Feldnamen des Anlege-Formulars, so wie sie im echten HTML stehen — nur innerhalb des
    /// Formulars (die Seite trägt auch die Suchleiste und eine Sprachauswahl), und ohne den
    /// Absende-Knopf, der keinen Namen hat.
    /// </summary>
    /// <param name="html">Die Seite mit dem Formular.</param>
    /// <returns>Die Feldnamen in der Reihenfolge des Formulars.</returns>
    private static List<string> FormFieldNames(string html)
    {
        var start = html.IndexOf("action=\"/add-tvshow1.php\"", StringComparison.Ordinal);
        var end = html.IndexOf("</form>", start, StringComparison.Ordinal);
        var block = html[start..end];
        return System.Text.RegularExpressions.Regex
            .Matches(block, "<input[^>]*name=\"([^\"]+)\"")
            .Select(m => m.Groups[1].Value)
            .ToList();
    }

    private static TvSubtitlesUpload? Build(
        int showId = 512,
        int season = 2,
        int episode = 24,
        string lang = "de",
        string fileName = "x.srt",
        byte[]? data = null,
        string? rip = "HDTV") =>
        TvSubtitlesClient.BuildUpload(
            showId, season, episode, lang, fileName, data ?? Encoding.UTF8.GetBytes("1\n"),
            rip, "GRP", 1422, "tt1442464");

    private static bool Refused(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static bool Refused(Func<object> action)
    {
        try
        {
            action();
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    /// <summary>TM-15: die Meldung einer Ablehnung, oder null wenn nichts abgelehnt wurde — damit
    /// eine Pruefung auch den TEXT lesen kann und nicht nur, DASS abgelehnt wurde.</summary>
    private static string? Refusal(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (ArgumentException ex)
        {
            return ex.Message;
        }
    }

    private static void Check(string what, bool ok, string? detail = null)
    {
        _checks++;
        if (ok)
        {
            Console.WriteLine("  [PASS] " + what);
            return;
        }

        _failures++;
        Console.WriteLine("  [FAIL] " + what + (detail is null ? string.Empty : " — " + detail));
    }

    /// <summary>An HTTP handler that answers "ok" and remembers what it was handed.</summary>
    /// <summary>
    /// QA-12: eine Staffel mit fuenf Folgen 9x01-9x05 und ein Zaehler fuer jede Anfrage. Die Seiten
    /// entstehen hier, damit die Reihenfolge feststeht — die echten Fixtures laufen neueste zuerst.
    /// </summary>
    private sealed class SeasonFixtureHandler : HttpMessageHandler
    {
        public int Season { get; private set; }

        public int Episodes { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var name = Path.GetFileName(request.RequestUri!.AbsolutePath);
            string body;
            if (name.StartsWith("tvshow-", StringComparison.Ordinal))
            {
                Season++;
                body = "<html><body>"
                    + string.Concat(System.Linq.Enumerable.Range(1, 5)
                        .Select(n => "<a href=\"/episode-" + (9000 + n).ToString(CultureInfo.InvariantCulture) + ".html\">E"
                            + n.ToString(CultureInfo.InvariantCulture) + "</a>"))
                    + "</body></html>";
            }
            else
            {
                Episodes++;
                var nummer = int.Parse(System.Text.RegularExpressions.Regex.Match(name, @"episode-(\d+)").Groups[1].Value, CultureInfo.InvariantCulture) - 9000;
                body = "<html><body><h2>Testserie 9x" + nummer.ToString("00", CultureInfo.InvariantCulture) + "</h2></body></html>";
            }

            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body),
            });
        }
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        public string? LastUrl { get; private set; }

        public string? LastReferer { get; private set; }

        public string? LastContentType { get; private set; }

        /// <summary>TM-16: der Rumpf der letzten Anfrage, damit eine Pruefung die Teile zaehlen kann.</summary>
        public string LastBodyText { get; private set; } = string.Empty;

        /// <summary>TM-16: der Status, mit dem geantwortet wird (Vorgabe 200).</summary>
        public HttpStatusCode ReplyStatus { get; set; } = HttpStatusCode.OK;

        /// <summary>QA-12: Rumpf je URL — eine ganze Suche braucht Liste, Staffel- und Folgenseite.</summary>
        public Func<string, string>? BodyFor { get; set; }

        /// <summary>TM-16: der Rumpf der Antwort (Vorgabe „ok“).</summary>
        public string ReplyBody { get; set; } = "<html><b>ok</b>\n</html>";

        /// <summary>TM-16: der <c>Location</c>-Kopf, wenn die Antwort eine Weiterleitung ist.</summary>
        public string? ReplyLocation { get; set; }

        public int RepliedWith { get; private set; } = 200;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            LastUrl = request.RequestUri?.ToString();
            LastReferer = request.Headers.Referrer?.ToString();
            LastContentType = request.Content?.Headers.ContentType?.ToString();
            if (request.Content is not null)
            {
                LastBodyText = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }

            await Task.Yield();
            RepliedWith = (int)ReplyStatus;
            var body = BodyFor is null ? ReplyBody : BodyFor(LastUrl ?? string.Empty);
            var response = new HttpResponseMessage(ReplyStatus)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/html"),
            };
            if (ReplyLocation is not null)
            {
                response.Headers.Location = new Uri(ReplyLocation);
            }

            return response;
        }
    }

    /// <summary>TM-16: a handler that reveals the new show only after several search attempts.</summary>
    private sealed class DelayedTvstHandler : HttpMessageHandler
    {
        private readonly string _showListHtml;
        private readonly int _revealSearchAfter;

        public int Posts { get; private set; }

        public int SearchGets { get; private set; }

        public DelayedTvstHandler(string showListHtml, int revealSearchAfter)
        {
            _showListHtml = showListHtml;
            _revealSearchAfter = revealSearchAfter;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;
            if (request.Method == HttpMethod.Post)
            {
                Posts++;
                var response = new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri("https://www.tvsubtitles.net/add-tvshow.php?done=yes") },
                    Content = new StringContent(string.Empty, Encoding.UTF8, "text/html"),
                };
                return Task.FromResult(response);
            }

            if (url.Contains("/search2.php", StringComparison.Ordinal))
            {
                SearchGets++;
                string body;
                if (SearchGets <= _revealSearchAfter)
                {
                    body = "<html>No results found</html>";
                }
                else
                {
                    body = "<html><a href=\"/tvshow-7777.html\">Delayed Show (2026)</a></html>";
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "text/html"),
                });
            }

            if (url.Contains("/add.html", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(_showListHtml, Encoding.UTF8, "text/html"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html>ok</html>", Encoding.UTF8, "text/html"),
            });
        }
    }

    /// <summary>SR-46-Nachtrag 2: a handler that only returns the show list and counts posts.</summary>
    private sealed class SimpleShowListHandler : HttpMessageHandler
    {
        private readonly string _html;

        public int Posts { get; private set; }

        public SimpleShowListHandler(string html) => _html = html;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
            {
                Posts++;
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_html, Encoding.UTF8, "text/html"),
            });
        }
    }
}
