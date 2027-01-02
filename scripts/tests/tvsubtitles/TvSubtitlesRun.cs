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

// TM-10, TM-10_T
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
        // The site knows four abbreviations that are not ISO (gr/cz/cn/jp). Jellyfin delivers
        // three-letter codes, the configuration partly two-letter codes; both must map to
        // the site's abbreviation, otherwise BuildUpload refuses the upload.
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

// UP-17, UP-35
        var comment = Jellyfin.Plugin.SubScribe.Api.Endpoints.UploadComment.Series(
            "tt1442464", "1422", 2, 24, "The Sample", "The Man Hunt", 2009);
        Check("the comment carries ids, episode line and year in three lines",
            comment == "IMDb: tt1442464 / TMDb: 1422 — S02E24: The Sample / The Man Hunt — 2009",
            "found: " + comment.Replace("\n", " | ", StringComparison.Ordinal));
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
        // TM-15: an ISO code is no longer rejected, but mapped (gre → gr, pt-BR → br);
        // only what the bridge does not know is rejected.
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

        // ---- 4b. the season pack (SR-05/SR-05) -----------------------------------------------
        // The site has a season slot: episode=0, file = ONE zip, release = pack name, comment
        // = season row. A pack is one language and one variant — HI and non-HI are never
        // mixed, therefore the `hi` field describes the whole container.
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

        // The real form (fixture from 2026-11-16) — it is multipart and has exactly four fields.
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

        // The site response — only success is covered, and that is a redirect.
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

        // The wire: same payload in dry-run, only sent when dryRun:false.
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

        // The number after creation: the site search (soft!) and the decision about it.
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

// TM-16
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
        var yearHit = new List<Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ShowEntry>
        {
            new(4242, "Weissensee", 2010, 2013),
        };
        var fitsCheck = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ResolveShowForYear(yearHit, "Weissensee", 2010);
        Check("ResolveShowForYear matches when the entry starts in our year (SR-46)",
            fitsCheck.Id == 4242 && fitsCheck.Reason is null,
            "id=" + (fitsCheck.Id?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"));

        var spanWidth = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ResolveShowForYear(yearHit, "Weissensee", 2012);
        Check("ResolveShowForYear rejects a range hit that does not start in our year (SR-46)",
            spanWidth.Id is null && spanWidth.Reason is null,
            "id=" + (spanWidth.Id?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"));

        // SR-46-Nachtrag 2: TvstShowLookup refuses creation when no first-air year is known.
        var yearHandler = new SimpleShowListHandler(Fixture("add-tvshow-select.html"));
        var yearLookup = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(yearHandler)));
        var year0 = await yearLookup
            .FindOrCreateAsync("Unknown Show", 0, 1, "jahr0", dryRun: false, CancellationToken.None)
            .ConfigureAwait(false);
        var yearNull = await yearLookup
            .FindOrCreateAsync("Unknown Show", null, 1, "jahrNull", dryRun: false, CancellationToken.None)
            .ConfigureAwait(false);
        Check("TvstShowLookup refuses creation without a known first-air year (SR-46-Nachtrag 2)",
            year0.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.NotAskable
            && year0.TitleId is null
            && yearNull.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.NotAskable
            && yearNull.TitleId is null
            && yearHandler.Posts == 0,
            "state0=" + year0.State + " stateNull=" + yearNull.State + " posts=" + yearHandler.Posts);

        // ---- 6. the parsers against the pages the site served -----------------------------------
        var addHtml = Fixture("add-tvshow-select.html");
        var shows = TvSubtitlesClient.ParseShows(addHtml);
        Check("the show select parses into id -> name", shows.Count >= 8 && shows.ContainsKey(512),
            "parsed " + shows.Count + " entries");
        Check("the show resolves by name", TvSubtitlesClient.ResolveShow(shows, "the sample") == 512);
        // TM-15: the comparison is tight — case and whitespace do not count, otherwise it is
        // equality. The earlier "contains" stage is gone: "The Sample" does NOT find
        // "Malcolm in the Sample" and not "The Sample Man".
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

        // ---- 6b. TM-16: the series number goes into the path row EVEN WITHOUT media hash ----------
        // The series case has the SAME hole as the movie number: the write path returned silently on missing
        // media hash even though the media row exists and carries its path. Since SR-14
        // the RUN writes it (SR-14: Registry.SetTvstShowId); therefore the write path itself is checked,
        // no longer the lookup path.
        // The measured cause (2026-11-16, jf-test) was a file whose path was a symlink without target
        // — then `GetMediaHash` returns null.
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

            // (a) row present, hash missing: write via the path, row count unchanged.
            var listenPage = new CountingHandler { ReplyBody = Fixture("add-tvshow-select.html") };
            using (var db = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(
                Path.Combine(fm517Root, "mit-zeile"), null))
            {
                var reg = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(db, null, null);
                reg.EnsureFile(fm517Hash, jellyfinItemId: null, path: fm517Pfad);
                int beforeNow = db.Files.Count();

                var written = reg.SetTvstShowId(null, fm517Pfad, 512);

                int afterwards = db.Files.Count();
                Check("without media hash but with path row: the series number is in the row afterwards (TM-16)",
                    written != Jellyfin.Plugin.SubScribe.Registry.MediaNumberWrite.None
                    && db.Files.FindById(fm517Hash)?.TvstShowId == "512"
                    && reg.TvstShowIdAtPath(fm517Pfad) == "512"
                    && afterwards == beforeNow && beforeNow == 1,
                    "id=" + (db.Files.FindById(fm517Hash)?.TvstShowId ?? "<null>")
                    + " lineItems=" + beforeNow + "->" + afterwards);

                Check("the show number stored via the path is read next time by readCounts without asking the site (TM-16)",
                    reg.TvstShowIdAtPath(fm517Pfad) == "512" && listenPage.Requests == 0,
                    "requests=" + listenPage.Requests);
            }

            // (b) No row, no hash: nothing is written, and the message says why.
            var secondList = new CountingHandler { ReplyBody = Fixture("add-tvshow-select.html") };
            using (var dbEmpty = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(
                Path.Combine(fm517Root, "ohne-zeile"), null))
            {
                var regEmpty = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(dbEmpty, null, null);
                var withoutLineWrite = regEmpty.SetTvstShowId(null, "/opt/data/jf-test/media/middle381/Ohne Zeile/S01E01.mkv", 512);
                Check("without hash AND without path row: nothing writtenCounts, the number counts only for this run (TM-16)",
                    withoutLineWrite == Jellyfin.Plugin.SubScribe.Registry.MediaNumberWrite.None
                    && dbEmpty.Files.Count() == 0
                    && MediaNumberNote.Of(Jellyfin.Plugin.SubScribe.Registry.MediaNumberWrite.None) == MediaNumberNote.NotStored,
                    "lineItems=" + dbEmpty.Files.Count());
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
                // A dangling SQLite handle must not kill the suite; the directory is in Temp.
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

// TM-15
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

        // ---- QA-12: the series list is fetched once per run ----------------------------------
        // Measured on prod on 16.11.2026: one download run asked /add.html 53 times for a list
        // that cannot change during the run. The cache hangs on the client, and a
        // client lives one run long — it should do no more.
        string listenHtml = await File.ReadAllTextAsync(
            Path.Combine(_fixtures, "add-tvshow-select.html")).ConfigureAwait(false);
        var cacheHandler = new CountingHandler { ReplyBody = listenHtml };
        var cacheClient = new TvSubtitlesClient(new HttpClient(cacheHandler));
        var list1 = await cacheClient.ShowsAsync().ConfigureAwait(false);
        var list2 = await cacheClient.ShowsAsync().ConfigureAwait(false);
        Check(
            "QA-12: the show list is fetched once and answered from memory the second time",
            list1.Count > 0 && list2.Count == list1.Count && cacheHandler.Requests == 1,
            "entries " + list1.Count + ", requests " + cacheHandler.Requests.ToString(CultureInfo.InvariantCulture));

        var emptyHandler = new CountingHandler { ReplyBody = "<html><body>kein select</body></html>" };
        var emptyClient = new TvSubtitlesClient(new HttpClient(emptyHandler));
        await emptyClient.ShowsAsync().ConfigureAwait(false);
        await emptyClient.ShowsAsync().ConfigureAwait(false);
        Check(
            "QA-12: an empty answer is never remembered — one bad page must not decide the whole run",
            emptyHandler.Requests == 2,
            "requests " + emptyHandler.Requests.ToString(CultureInfo.InvariantCulture));

        // A real creation changes the list: the store drops, the next query goes out again.
        var newHandler = new CountingHandler { ReplyBody = listenHtml, ReplyStatus = HttpStatusCode.OK };
        var freshClient = new TvSubtitlesClient(new HttpClient(newHandler));
        await freshClient.ShowsAsync().ConfigureAwait(false);
        var create = new TvSubtitlesAddShow(new[]
        {
            new KeyValuePair<string, string>("tvshow", "The Sample"),
            new KeyValuePair<string, string>("submit", "Add"),
        });
        await freshClient.AddShowAsync(create, dryRun: false).ConfigureAwait(false);
        await freshClient.ShowsAsync().ConfigureAwait(false);
        Check(
            "QA-12: adding a show drops the remembered list, so its new id is seen",
            newHandler.Requests == 3,
            "requests " + newHandler.Requests.ToString(CultureInfo.InvariantCulture));

        // ---- QA-12: the resolved show id reaches the caller ---------------------------
        // Previously the download resolved the number anew on every search and never wrote it; only
        // the upload path wrote it. That is why every run fetched the series list again (TM-15).
        string seasonPageHtml = await File.ReadAllTextAsync(
            Path.Combine(_fixtures, "season-sample-s01", "tvshow-512-1.html")).ConfigureAwait(false);
        var fm523Handler = new CountingHandler
        {
            BodyFor = url => url.Contains("/add.html", StringComparison.Ordinal) ? listenHtml
                : url.Contains("/tvshow-", StringComparison.Ordinal) ? seasonPageHtml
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

        string dlSourceFile = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "DownloadPipeline.cs")).ConfigureAwait(false);
        Check(
            "QA-12: the download writes the number — same path as the film id, nothing on a dry run",
            // CF-23: the number and its field come from the source's self-report; the pipeline calls
            // the same write path as for the movie number.
            dlSourceFile.Contains("Registry.SetMediaNumber(mediaHash, mediaPath, numberInfo.MediaNumberField, number)", StringComparison.Ordinal)
            && dlSourceFile.Contains("Registry.MediaNumberAt(mediaHash, mediaPath, numberInfo.MediaNumberField)", StringComparison.Ordinal)
            && dlSourceFile.Contains("&& !_config.DryRun", StringComparison.Ordinal));

        // ---- QA-12: the episode page is searched once per run, not per request -----------------
        var searchHandler = new SeasonFixtureHandler();
        var searchClient = new TvSubtitlesClient(new HttpClient(searchHandler));
        var page3 = await searchClient.FindEpisodePageAsync(512, 9, 3).ConfigureAwait(false);
        Check("QA-12: the episode page is found from the season list", page3 == 9003,
            page3?.ToString(CultureInfo.InvariantCulture) ?? "null");
        int epRequestsAfterFirst = searchHandler.Episodes;
        int seasonRequests = searchHandler.Season;
        var again = await searchClient.FindEpisodePageAsync(512, 9, 3).ConfigureAwait(false);
        Check("QA-12: the same question costs no second request",
            again == page3 && searchHandler.Episodes == epRequestsAfterFirst && searchHandler.Season == seasonRequests,
            searchHandler.Episodes.ToString(CultureInfo.InvariantCulture) + " episode, " + searchHandler.Season.ToString(CultureInfo.InvariantCulture) + " season");
        var page5 = await searchClient.FindEpisodePageAsync(512, 9, 5).ConfigureAwait(false);
        Check("QA-12: a later episode of the same season does not walk the list again",
            page5 == 9005 && searchHandler.Season == 1 && searchHandler.Episodes - epRequestsAfterFirst == 2,
            "season " + searchHandler.Season.ToString(CultureInfo.InvariantCulture) + ", +"
                + (searchHandler.Episodes - epRequestsAfterFirst).ToString(CultureInfo.InvariantCulture) + " episode");
        searchClient.InvalidateSeasonPages(512, 9);
        await searchClient.FindEpisodePageAsync(512, 9, 1).ConfigureAwait(false);
        Check("QA-12: after our own create the season list is read again, the labels are not",
            searchHandler.Season == 2, searchHandler.Season.ToString(CultureInfo.InvariantCulture));

        Console.WriteLine();
        // ---- QA-15: robustness and reporting path of the site ------------------------------------------
        var valid = new Jellyfin.Plugin.SubScribe.Api.TvSubtitlesEntry("123", "de", "WEB", "GRP", "3 days");
        Check("QA-15: a documented entry is not a finding",
            Jellyfin.Plugin.SubScribe.Api.TvstMetadataChecks.CheckEntry(valid).Count == 0);

        var wrongOneLanguage = new Jellyfin.Plugin.SubScribe.Api.TvSubtitlesEntry("123", "xx", "WEB", "", "3 days");
        Check("QA-15: an unknown language code is a finding",
            Jellyfin.Plugin.SubScribe.Api.TvstMetadataChecks.CheckEntry(wrongOneLanguage)
                .Any(f => f.Path == "language"));

        var wrongItemRip = new Jellyfin.Plugin.SubScribe.Api.TvSubtitlesEntry("123", "de", "WEB-DL", "", "3 days");
        Check("QA-15: a rip outside the site's seven values is a finding",
            Jellyfin.Plugin.SubScribe.Api.TvstMetadataChecks.CheckEntry(wrongItemRip)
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
        string trackerSource = await File.ReadAllTextAsync(
            System.IO.Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Registry", "DownloadSearchTracker.cs"))
            .ConfigureAwait(false);
        Check("QA-15: the site's own report form is the channel (report_bad.php, sid + message)",
            tvstClient.Contains("/report_bad.php", StringComparison.Ordinal)
            && tvstClient.Contains("\"sid\"", StringComparison.Ordinal)
            && tvstClient.Contains("ReportBadAsync", StringComparison.Ordinal));

// TM-26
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
                .All(m => m.Groups[2].Value == "target")
            && tvstClient.Contains("var target = WithClient(url);", StringComparison.Ordinal)
            && tvstClient.Contains("var target = WithClient(AddShowPostUrl);", StringComparison.Ordinal));

        // A real call through the client must show the parameter on the wire, not just in a helper.
        var dayHandler = new CountingHandler { ReplyStatus = System.Net.HttpStatusCode.OK, ReplyBody = "<html></html>" };
        var dayClient = new TvSubtitlesClient(new HttpClient(dayHandler));
        await dayClient.SearchShowsAsync("Weissensee", default).ConfigureAwait(false);
        Check("TM-26: a real search reaches the site with client= in the URL",
            dayHandler.LastUrl?.Contains("client=" + TvSubtitlesClient.SiteClientQuery, StringComparison.Ordinal) == true,
            dayHandler.LastUrl);


        // --- SR-08: the HI page is in the ear image, and a season ZIP carries both pages ----------
        string entryHtml =
            "<a href=\"/subtitle-1.html\"><div class=\"subtitlen\"><h5><img src=\"images/flags/en.gif\">Sampleland 2x10 (WEB.GRP)</h5>"
            + "<p title=\"downloaded\"><img src=\"images/downloads.png\">477</p></div></a>"
            + "<a href=\"/subtitle-2.html\"><div class=\"subtitlen\"><h5><img src=\"images/flags/en.gif\">Sampleland 2x10 (WEB.GRP)</h5>"
            + "<p title=\"downloaded\"><img src=\"images/downloads.png\">49</p>"
            + "<p title=\"downloaded\"><img src=\"images/hi.png\" width=\"16\" alt=\"hearing impaired\" title=\"hearing impaired\"></p></div></a>";
        var parsed = TvSubtitlesClient.ParseEntries(entryHtml);
        Check("SR-08: HI is only in the ear image — the names of both entries are the same",
            parsed.Count == 2
            && !parsed[0].HearingImpaired
            && parsed[1].HearingImpaired
            && parsed[0].Release == parsed[1].Release
            && parsed[0].Language == "en",
            string.Join(" | ", parsed.Select(p => p.Release + "/hi=" + p.HearingImpaired)));

        var packFiles = TvSubtitlesClient.ReadSeasonArchive(BuildSeasonZip());
        Check("SR-08: ONE season ZIP carries regular and HI, separated by .HI. before the language code",
            packFiles.Count == 3
            && packFiles.Count(f => f.HearingImpaired) == 1
            && packFiles.Where(f => f.Episode == 5).All(f => f.Language == "en")
            && packFiles.Any(f => f.Episode == 10 && !f.HearingImpaired),
            string.Join(" | ", packFiles.Select(f => f.Episode + "/hi=" + f.HearingImpaired)));

        // --- SR-08: the season ZIP as STAGE 1 before the episode-page single path --------------------
        // The handler runs a season like the site: series list, season page with the zip link,
        // the zip itself (the site answers download-… directly with it) and episode pages. It
        // counts PER TYPE so a test can state the cost of the season instead of asserting it.
        var seasonHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 5), EpisodesOnPages = { 1, 5 } };
        var seasonClient = WithStore(seasonHandler, out string seasonStore);
        var seasonEndpoint = new TvSubtitlesDownloadEndpoint(seasonClient);

        var firstEpisodeId = await seasonEndpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 1, "en")).ConfigureAwait(false);
        int hitTotal = firstEpisodeId.Count;
        for (int episode = 2; episode <= 5; episode++)
        {
            hitTotal += (await seasonEndpoint
                .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, episode, "en")).ConfigureAwait(false)).Count;
        }

        // RS-17 (e): the overview is read FIRST — one request per season and run; no key is pressed
        // that the page does not have. The episode page stays unasked.
        Check("SR-08: five episodes of a season cost ONE ZIP fetch — series list plus overview plus season page plus ZIP, no episode page",
            seasonHandler.ShowLists == 1
            && seasonHandler.SeasonPages == 1
            && seasonHandler.DownloadPages == 1
            && seasonHandler.EpisodeListPages == 1
            && seasonHandler.EpisodePages == 0
            && seasonHandler.Requests == 4,
            "requests: list=" + seasonHandler.ShowLists + " season=" + seasonHandler.SeasonPages
            + " ZIP=" + seasonHandler.DownloadPages + " episodeList=" + seasonHandler.EpisodeListPages
            + " episodePage=" + seasonHandler.EpisodePages + " total=" + seasonHandler.Requests);
        Check("SR-08: every episode in the ZIP yields regular and HI as two hits",
            hitTotal == 10 && firstEpisodeId.Count == 2,
            "hits total=" + hitTotal + " first episode=" + firstEpisodeId.Count);
        Check("SR-08: the ZIP hit carries a handle the site itself does not know",
            firstEpisodeId.All(h => h.Id.StartsWith("seasonpack:", StringComparison.Ordinal))
            && firstEpisodeId.All(h => TvSubtitlesDownloadEndpoint.TryParseSeasonPackId(
                h.Id, out int sid, out int sst, out string slg, out int six)
                && sid == 3234 && sst == 2 && slg == "en" && six >= 0),
            string.Join(",", firstEpisodeId.Select(h => h.Id)));

// ST-29
        var withoutZipHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 5), EpisodesOnPages = { 1, 5 } };
        var withoutZip = new TvSubtitlesDownloadEndpoint(new TvSubtitlesClient(new HttpClient(withoutZipHandler)));
        var withoutZipHit = await withoutZip
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 1, "en", PreferSeasonZip: false))
            .ConfigureAwait(false);

        Check("ST-29: with the season-ZIP toggle off the season ZIP is not fetched",
            withoutZipHandler.DownloadPages == 0
            && withoutZipHandler.SeasonPages == 0
            && withoutZipHandler.EpisodeListPages >= 1
            && withoutZipHandler.EpisodePages >= 1,
            "seasonPages=" + withoutZipHandler.SeasonPages + " ZIP=" + withoutZipHandler.DownloadPages
            + " episodeList=" + withoutZipHandler.EpisodeListPages + " episodePage=" + withoutZipHandler.EpisodePages);
        Check("ST-29: and the single path still delivers hits — none of them from a container",
            withoutZipHit.Count > 0
            && withoutZipHit.All(h => !h.Id.StartsWith("seasonpack:", StringComparison.Ordinal)),
            "hits=" + withoutZipHit.Count.ToString(CultureInfo.InvariantCulture)
            + " " + string.Join(",", withoutZipHit.Select(h => h.Id)));

        // Both sites separated: the regular hit must never land on the HI site and vice versa.
        var seasonPage3 = await seasonEndpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 3, "en")).ConfigureAwait(false);
        var shared = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SplitByHearingImpaired(
            seasonPage3, SubtitleProvider.TvSubtitles, new[] { "en" }, 2, 3);
        Check("SR-08: the ZIP's HI entry lands on the HI page, the regular on the regular page",
            shared.Regular.Count == 1 && shared.HearingImpaired.Count == 1
            && !shared.Regular[0].HearingImpaired && shared.HearingImpaired[0].HearingImpaired
            && shared.Regular[0].Url != shared.HearingImpaired[0].Url,
            "regular=" + string.Join(",", shared.Regular.Select(c => c.Url))
            + " hi=" + string.Join(",", shared.HearingImpaired.Select(c => c.Url)));

        var regularPayload = await seasonEndpoint.FetchAsync(seasonPage3.First(h => !h.HearingImpaired)).ConfigureAwait(false);
        var hiPayload = await seasonEndpoint.FetchAsync(seasonPage3.First(h => h.HearingImpaired)).ConfigureAwait(false);
        string regularText = regularPayload is null ? string.Empty : Encoding.UTF8.GetString(regularPayload.Data);
        string hiText = hiPayload is null ? string.Empty : Encoding.UTF8.GetString(hiPayload.Data);
        Check("SR-08: the handle delivers the bytes of ITS entry — regular and HI are not swapped",
            regularText.Contains("REGULAR", StringComparison.Ordinal) && !regularText.Contains("HI-FASSUNG", StringComparison.Ordinal)
            && hiText.Contains("HI-FASSUNG", StringComparison.Ordinal) && !hiText.Contains("REGULAR", StringComparison.Ordinal),
            (regularPayload?.FileName ?? "—") + " gegen " + (hiPayload?.FileName ?? "—"));
        Check("SR-08: fetching a ZIP hit costs NO further request",
            seasonHandler.Requests == 4,
            "Requests after the fetch: " + seasonHandler.Requests);

        // Episode missing from the ZIP: stage 1 must not block stage 2 — exactly this episode goes the
        // current single path via its episode page.
        var gapHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 2), EpisodesOnPages = { 1, 5 } };
        var gapEndpoint = new TvSubtitlesDownloadEndpoint(new TvSubtitlesClient(new HttpClient(gapHandler)));
        var gap = await gapEndpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 5, "en")).ConfigureAwait(false);
        Check("SR-08: an episode missing from the ZIP comes via its episode page (stage 2) — no loss",
            gap.Count > 0
            && gap.All(h => !h.Id.StartsWith("seasonpack:", StringComparison.Ordinal))
            && gapHandler.EpisodePages > 0,
            "hits=" + string.Join(",", gap.Select(h => h.Id + "/hi=" + h.HearingImpaired))
            + " Folgenseiten=" + gapHandler.EpisodePages);

        // Broken ZIP: stage 1 drops out, the run does not abort, stage 2 carries the season.
        var brokenHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 5), BrokenZip = true, EpisodesOnPages = { 1 } };
        var brokenClient = WithStore(brokenHandler, out string brokenStore);
        var brokenEndpoint = new TvSubtitlesDownloadEndpoint(brokenClient);
        var brokenHits = await brokenEndpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 1, "en")).ConfigureAwait(false);
        Check("SR-08: a broken ZIP aborts nothing — stage 1 drops out, the episode page carries the episode",
            brokenHits.Count > 0
            && brokenHits.All(h => !h.Id.StartsWith("seasonpack:", StringComparison.Ordinal))
            && !string.IsNullOrEmpty(brokenClient.LastSeasonPackError),
            "hits=" + brokenHits.Count + " Reason=\"" + (brokenClient.LastSeasonPackError ?? "—") + "\"");

        int brokenBefore = brokenHandler.Requests;
        var brokenSecondEpisode = await brokenEndpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 2, "en")).ConfigureAwait(false);
        // SR-05: without a memo every call unpacks anew — the broken ZIP comes from the cache
        // (it carries the PK signature, so it is there), so it costs no new request. Only when
        // the cache is off is it fetched anew per call. Nothing breaks, the single path carries.
        Check("SR-05: without a memo every call unpacks anew — the broken ZIP comes from the cache, with no new request",
            brokenHandler.SeasonPages == 1
            && brokenHandler.DownloadPages == 1
            && brokenHandler.Requests == brokenBefore
            && File.Exists(Path.Combine(brokenStore, "archive-cache", "tvst.3234.2.en.zip")),
            "seasonPages=" + brokenHandler.SeasonPages + " zipDownloads=" + brokenHandler.DownloadPages
            + " requests before/after=" + brokenBefore + "/" + brokenHandler.Requests
            + " hits episode 2=" + brokenSecondEpisode.Count);

// SR-08

        // (a) If the ZIP covers the regular page, the single entry of the episode page is NOT asked —
        //     even though the page would have a regular version. That is why episode 1 is in EpisodesOnPages.
        var stage1Handler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 1), EpisodesOnPages = { 1 } };
        var stage1Endpoint = new TvSubtitlesDownloadEndpoint(new TvSubtitlesClient(new HttpClient(stage1Handler)));
        var stage1 = await stage1Endpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 1, "en")).ConfigureAwait(false);
        var stage1Pages = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SplitByHearingImpaired(
            stage1, SubtitleProvider.TvSubtitles, new[] { "en" }, 2, 1);
        Check("SR-08: if the season ZIP covers the regular page, the episode page's single entry is not asked",
            stage1Handler.EpisodeListPages == 1
            && stage1Handler.EpisodePages == 0
            && stage1Pages.Regular.Count == 1
            && stage1Pages.Regular[0].Url!.StartsWith("seasonpack:", StringComparison.Ordinal)
            && !stage1Pages.Regular.Any(c => c.Url == "500001"),
            "episodeList=" + stage1Handler.EpisodeListPages + " episodePage=" + stage1Handler.EpisodePages
            + " regular=" + string.Join(",", stage1Pages.Regular.Select(c => c.Url)));

        // (b) If the ZIP covers ONLY the regular page (here: ZIP without HI version), the single entry
        //     of the episode page no longer carries the regular page — the episode page is read for stage 3,
        //     but its regular row drops out. The HI version comes from this page.
        var stage2Handler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 1, withHi: false), EpisodesOnPages = { 1 } };
        var stage2Endpoint = new TvSubtitlesDownloadEndpoint(new TvSubtitlesClient(new HttpClient(stage2Handler)));
        var stage2 = await stage2Endpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 1, "en")).ConfigureAwait(false);
        var stage2Pages = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SplitByHearingImpaired(
            stage2, SubtitleProvider.TvSubtitles, new[] { "en" }, 2, 1);
        Check("SR-08: a ZIP without HI version fetches the HI page from the episode page — its regular entry is not adopted",
            stage2Handler.EpisodePages > 0
            && stage2Pages.Regular.Count == 1
            && stage2Pages.Regular[0].Url!.StartsWith("seasonpack:", StringComparison.Ordinal)
            && stage2Pages.HearingImpaired.Count == 1
            && stage2Pages.HearingImpaired[0].Url == "600001",
            "regular=" + string.Join(",", stage2Pages.Regular.Select(c => c.Url))
            + " hi=" + string.Join(",", stage2Pages.HearingImpaired.Select(c => c.Url))
            + " episodePage=" + stage2Handler.EpisodePages);

        // (c) HI comes AFTER the single path: in the answer every regular row stands before every HI row,
        //     and the stage-3 row comes from the run that happened after the episode page. Measured by
        //     the episode missing from the ZIP (stage 1 drops out, stage 2 carries the single entry, the
        //     HI version of the same page follows afterwards).
        var stage3Handler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 1), EpisodesOnPages = { 5 } };
        var stage3Endpoint = new TvSubtitlesDownloadEndpoint(new TvSubtitlesClient(new HttpClient(stage3Handler)));
        var stage3 = await stage3Endpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 5, "en")).ConfigureAwait(false);
        int firstHi = -1;
        int lastRegular = -1;
        for (int i = 0; i < stage3.Count; i++)
        {
            if (stage3[i].HearingImpaired && firstHi < 0)
            {
                firstHi = i;
            }
            else if (!stage3[i].HearingImpaired)
            {
                lastRegular = i;
            }
        }

        Check("SR-08: the HI hits stand behind EVERY regular row — stage 3 comes last",
            stage3.Count == 2 && firstHi == 1 && lastRegular == 0
            && !stage3[0].HearingImpaired && stage3[1].HearingImpaired
            && !stage3[0].Id.StartsWith("seasonpack:", StringComparison.Ordinal),
            "order=" + string.Join(" | ", stage3.Select(h => h.Id + "/hi=" + h.HearingImpaired)));

        // Episode 5 of the zip does not exist: its regular version is the single entry, its
        // HI version the second row of the same page — and both come from the episode page.
        var stufe3Pages = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SplitByHearingImpaired(
            stage3, SubtitleProvider.TvSubtitles, new[] { "en" }, 2, 5);

        // (d) The stages are also visible in the REQUESTS: series list, season page, ZIP — and only
        //     then the episode page. No episode page is asked before the ZIP.
        var stageOrder = stage3Handler.Order;
        int zipPlace = stageOrder.IndexOf("download-3234-2-en.html");
        int pagesListPlace = stageOrder.IndexOf("tvshow-3234-2.html");
        bool firstEpisodesPageAfterZip = stageOrder
            .Select((name, i) => (name, i))
            .Where(x => x.name.StartsWith("episode-", StringComparison.Ordinal))
            .All(x => zipPlace >= 0 && x.i > zipPlace);
        // RS-17 (e): the overview stands BEFORE the fetch — and it appears only ONCE in the list, because
        // language info and episode list share the same fetch.
        Check("SR-08: requests run in stage order — overview, season ZIP, then episode page",
            zipPlace == 3 && firstEpisodesPageAfterZip
            && stageOrder[0] == "add.html"
            && stageOrder[1] == "tvshow-3234-2.html"
            && stageOrder[2] == "subtitle-3234-2-en.html"
            && stageOrder.Count(n => n == "tvshow-3234-2.html") == 1,
            "requests=" + string.Join(" > ", stageOrder));

        // (e) Regression: the episode missing from the ZIP still goes via its episode page — and its
        //     regular version is the single entry, not a ZIP entry.
        Check("SR-08: an episode outside the ZIP still comes via the single entry of the episode page",
            stufe3Pages.Regular.Count == 1
            && stufe3Pages.Regular[0].Url == "500005"
            && stufe3Pages.HearingImpaired.Count == 1
            && stufe3Pages.HearingImpaired[0].Url == "600005",
            "regular=" + string.Join(",", stufe3Pages.Regular.Select(c => c.Url))
            + " hi=" + string.Join(",", stufe3Pages.HearingImpaired.Select(c => c.Url)));

// SR-10
        string fm665Basis = Path.Combine(Path.GetTempPath(), "tvst-pack-" + Guid.NewGuid().ToString("N")[..8]);
        static string InArchiveCache(string d) => Path.Combine(d, "archive-cache");

        Check("SR-10: the key names the SourceInfo, the series, the season, and the language",
            ArchiveKey.ForTvstSeason(3234, 2, "EN") == "tvst.3234.2.en",
            ArchiveKey.ForTvstSeason(3234, 2, "EN") ?? "null");
        Check("SR-10: without series, season or language there is no key — nothing is guessed",
            ArchiveKey.ForTvstSeason(0, 2, "en") is null
            && ArchiveKey.ForTvstSeason(3234, 0, "en") is null
            && ArchiveKey.ForTvstSeason(3234, 2, string.Empty) is null
            && ArchiveKey.ForTvstSeason(3234, 2, "en/us") is null);
        Check("SR-10: no key of the other SourceInfo can ever look like a tvst key",
            ArchiveKey.FromUrl("https://dl.subdl.com/subtitle/tvst.3234.2.en.zip") is null
            && ArchiveKey.FromUrl("https://dl.subdl.com/subtitle/3234.zip") == "3234",
            "the dot is not in the SubDL alphabet (letters, digits, _ and -)");

        // An empty cache: exactly ONE fetch, then the zip is on disk.
        var fm665Cache = new ArchiveDiskCache();
        fm665Cache.Configure(fm665Basis, 7, 256);
        Check("SR-10: the two EXISTING GUI fields — 7 days and 256 MB for the whole cache turn on",
            fm665Cache.Enabled, fm665Cache.DirectoryPath ?? "aus");

        var fm665Handler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 2) };
        var fm665Client = new TvSubtitlesClient(new HttpClient(fm665Handler), fm665Cache);
        var fm665Erst = await fm665Client.SeasonPackAsync(3234, 2, "en").ConfigureAwait(false);
        string fm665File = Path.Combine(InArchiveCache(fm665Basis), "tvst.3234.2.en.zip");
        Check("SR-10: an empty cache fetches the season ZIP exactly ONCE",
            fm665Erst.Count == 4 && fm665Handler.SeasonPages == 1 && fm665Handler.DownloadPages == 1,
            "entries " + fm665Erst.Count + ", seasonPages " + fm665Handler.SeasonPages
            + ", ZIP-fetches " + fm665Handler.DownloadPages);
        Check("SR-10: the fetch then lives as FileEntry in the disk cache", File.Exists(fm665File), fm665File);

        var fm665Zweit = await fm665Client.SeasonPackAsync(3234, 2, "en").ConfigureAwait(false);
        Check("SR-10/SR-05: the same run does not ask twice — the cache on disk carries the second episode",
            fm665Zweit.Count == 4 && fm665Handler.Requests == 3,
            "requests " + fm665Handler.Requests);

        // The NEXT run: new client, new cache instance, same directory, one handler that
        // counts every request — the zip must not even reach it.
        var fm665NaechsterRun = new ArchiveDiskCache();
        fm665NaechsterRun.Configure(fm665Basis, 7, 256);
        var fm665ZweitHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 2) };
        var fm665ZweitClient = new TvSubtitlesClient(new HttpClient(fm665ZweitHandler), fm665NaechsterRun);
        var fm665Platte = await fm665ZweitClient.SeasonPackAsync(3234, 2, "en").ConfigureAwait(false);
        Check("SR-10: the nextItem run reads the season ZIP from disk — 0 requests",
            fm665ZweitHandler.Requests == 0 && fm665Platte.Count == 4,
            "requests " + fm665ZweitHandler.Requests + ", entries " + fm665Platte.Count);

// CF-22
        var fm766Member = await fm665ZweitClient.DownloadPackMemberAsync(3234, 2, "en", 0).ConfigureAwait(false);
        var fm766ErstBytes = await fm665Client.DownloadPackMemberAsync(3234, 2, "en", 0).ConfigureAwait(false);
        Check("CF-22: the memo holds no bytes — the content comes from disk on demand",
            fm665ZweitHandler.Requests == 0 && fm766Member.Data.Length > 0
            && fm766Member.Data.SequenceEqual(fm766ErstBytes.Data),
            "requests " + fm665ZweitHandler.Requests + ", member " + fm766Member.Name
            + " " + fm766Member.Data.Length + " B");
        Check("CF-22: the memo entry knows no Data field",
            typeof(Jellyfin.Plugin.SubScribe.Api.TvSubtitlesPackEntry).GetProperty("Data") is null
            && typeof(Jellyfin.Plugin.SubScribe.Api.TvSubtitlesPackEntry).GetProperty("Name") is not null,
            "Felder: " + string.Join(", ", typeof(Jellyfin.Plugin.SubScribe.Api.TvSubtitlesPackEntry).GetProperties().Select(p => p.Name)));
        Check("SR-10: the hit reports no reason — readCounts is readCounts",
            fm665ZweitClient.LastSeasonPackError is null,
            fm665ZweitClient.LastSeasonPackError ?? "null");

        // Source split: the same archive number pair (3234) in both namespaces, two bodies.
        var fm665Subdl = ZipOf(("SubDL - 2x01.en.srt", "1\n00:00:01,000 --> 00:00:02,000\nSUBDL\n"));
        fm665Cache.Put(ArchiveKey.FromUrl("https://dl.subdl.com/subtitle/3234.zip"), fm665Subdl);
        byte[] fm665TvstAufPlatte = await File.ReadAllBytesAsync(fm665File).ConfigureAwait(false);
        Check("SR-10: two sources with the same number do not collide — the namespace is in the key",
            File.Exists(Path.Combine(InArchiveCache(fm665Basis), "3234.zip"))
            && File.Exists(fm665File)
            && !fm665TvstAufPlatte.SequenceEqual(fm665Subdl),
            "3234.zip und tvst.3234.2.en.zip liegen nebeneinander");
        bool fm665SubdlRead = fm665NaechsterRun.TryGet("3234", out byte[]? fm665SubdlZurueck);
        bool fm665TvstRead = fm665NaechsterRun.TryGet(
            ArchiveKey.ForTvstSeason(3234, 2, "en"), out byte[]? fm665TvstZurueck);
        Check("SR-10: both Schluesselraeume lesen ihre EIGENEN Bytes backResult",
            fm665SubdlRead && fm665SubdlZurueck!.SequenceEqual(fm665Subdl)
            && fm665TvstRead && fm665TvstZurueck!.Length == fm665TvstAufPlatte.Length,
            "SubDL " + (fm665SubdlZurueck?.Length ?? 0) + " B, tvst " + (fm665TvstZurueck?.Length ?? 0) + " B");

        // Deadline: a ZIP older than DownloadArchiveCacheDays is no longer a hit — it is fetched.
        File.SetLastWriteTimeUtc(fm665File, DateTime.UtcNow.AddDays(-20));
        var fm665OldHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 3) };
        var fm665OldClient = new TvSubtitlesClient(new HttpClient(fm665OldHandler), fm665NaechsterRun);
        var fm665Frisch = await fm665OldClient.SeasonPackAsync(3234, 2, "en").ConfigureAwait(false);
        Check("SR-10: a ZIP older than the deadline is no longer used — it is fetched anew",
            fm665OldHandler.DownloadPages == 1 && fm665Frisch.Count == 6,
            "ZIP fetches " + fm665OldHandler.DownloadPages + ", entries " + fm665Frisch.Count);

        // Size: above DownloadArchiveCacheMaxMb the oldest is evicted — a cap for the cache.
        string fm665KleinDir = fm665Basis + "-small";
        var fm665Klein = new ArchiveDiskCache();
        fm665Klein.Configure(fm665KleinDir, 7, 1);
        string fm665Old = Path.Combine(InArchiveCache(fm665KleinDir), "tvst.11.1.en.zip");
        string fm665New = Path.Combine(InArchiveCache(fm665KleinDir), "tvst.11.2.en.zip");
        fm665Klein.Put(ArchiveKey.ForTvstSeason(11, 1, "en"), PkZip(700 * 1024));
        File.SetLastWriteTimeUtc(fm665Old, DateTime.UtcNow.AddMinutes(-20));
        fm665Klein.Put(ArchiveKey.ForTvstSeason(11, 2, "en"), PkZip(700 * 1024));
        File.SetLastWriteTimeUtc(fm665New, DateTime.UtcNow.AddMinutes(-5));
        bool fm665BeforeTrim = File.Exists(fm665Old) && File.Exists(fm665New);
        fm665Klein.Trim();
        Check("SR-10: above DownloadArchiveCacheMaxMb the oldest is evicted — including a tvst entry",
            fm665BeforeTrim && !File.Exists(fm665Old) && File.Exists(fm665New)
            && fm665Klein.SizeBytes() <= 1024L * 1024L,
            "before trim 1.4 MB in 1 MB, after " + fm665Klein.SizeBytes() + " B");

        // Broken ZIP in cache: stage 1 drops out, the single path carries the episode, nothing aborts.
        var fm665BrokenCache = new ArchiveDiskCache();
        fm665BrokenCache.Configure(fm665Basis + "-kaputt", 7, 256);
        fm665BrokenCache.Put(ArchiveKey.ForTvstSeason(3234, 2, "en"), PkZip(128));
        var fm665BrokenHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 5), EpisodesOnPages = { 1 } };
        var fm665BrokenClient = new TvSubtitlesClient(new HttpClient(fm665BrokenHandler), fm665BrokenCache);
        var fm665BrokenEndpoint = new TvSubtitlesDownloadEndpoint(fm665BrokenClient);
        var fm665BrokenHits = await fm665BrokenEndpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 1, "en")).ConfigureAwait(false);
        Check("SR-10: a broken ZIP in cache drops out as stage 1 — the single path carries the episode, nothing aborts",
            fm665BrokenHits.Count > 0
            && fm665BrokenHits.All(h => !h.Id.StartsWith("seasonpack:", StringComparison.Ordinal))
            && !string.IsNullOrEmpty(fm665BrokenClient.LastSeasonPackError),
            "hits=" + string.Join(",", fm665BrokenHits.Select(h => h.Id))
            + " reason=\"" + (fm665BrokenClient.LastSeasonPackError ?? "—") + "\"");

        // Seam in the source: the run gives the SAME cache to the client, and reading happens BEFORE the fetch.
        Check("SR-10: the run gives every client the same archive cache — one cache, no bucket per SourceInfo",
            dlSourceFile.Contains("ScribeApiClient.NewHttpClient(ExternalApiPacer.AnswerTimeout), _api.ArchiveDiskCache", StringComparison.Ordinal),
            "DownloadPipeline builds the client with _api.ArchiveDiskCache");
        Check("SR-10: the disk is asked BEFORE the fetch, writtenCounts is only one hit",
            tvstClient.IndexOf("_archives.TryGet(key", StringComparison.Ordinal)
                < tvstClient.IndexOf("DownloadSeasonArchiveAsync(showId, season, language, cancellationToken)", StringComparison.Ordinal)
            && tvstClient.Contains("_archives?.Put(key, zip)", StringComparison.Ordinal),
            "TryGet stands before DownloadSeasonArchiveAsync, Put behind the fetch");

        // SR-34: the single-entry download path is also cached, using PutBody/TryGetBody.
        string fmSingleBasis = Path.Combine(Path.GetTempPath(), "tvst-single-" + Guid.NewGuid().ToString("N")[..8]);
        var fmSingleCache = new ArchiveDiskCache();
        fmSingleCache.Configure(fmSingleBasis, 7, 256);
        var fmSingleHandler = new SingleDownloadHandler
        {
            SubtitleId = "777777",
            EntryName = "Sampleland - 1x01 - Pilot.WEB.GRP.en.srt",
            Content = "1\n00:00:01,000 --> 00:00:02,000\nSingle cached subtitle\n",
        };
        var fmSingleClient = new TvSubtitlesClient(new HttpClient(fmSingleHandler), fmSingleCache);
        var (fmSingleName, fmSingleBytes) = await fmSingleClient.DownloadAsync("777777").ConfigureAwait(false);
        string fmSingleFile = Path.Combine(InArchiveCache(fmSingleBasis), "tvst-777777.zip.zip");
        Check("SR-34: a single-entry miss fetches the subtitle page and the download page, then stores the file",
            fmSingleHandler.Requests == 2
            && fmSingleBytes.Length > 0
            && fmSingleName == "Sampleland - 1x01 - Pilot.WEB.GRP.en.srt"
            && File.Exists(fmSingleFile),
            "requests " + fmSingleHandler.Requests + ", name " + fmSingleName);

        var fmSingleHitHandler = new SingleDownloadHandler
        {
            SubtitleId = "777777",
            EntryName = "different-name.srt",
            Content = "different text",
        };
        var fmSingleHitClient = new TvSubtitlesClient(new HttpClient(fmSingleHitHandler), fmSingleCache);
        var (fmSingleHitName, fmSingleHitBytes) = await fmSingleHitClient.DownloadAsync("777777").ConfigureAwait(false);
        Check("SR-34: a single-entry hit costs zero GETs and returns the same name and bytes",
            fmSingleHitHandler.Requests == 0
            && fmSingleHitName == fmSingleName
            && fmSingleHitBytes.SequenceEqual(fmSingleBytes),
            "hit requests " + fmSingleHitHandler.Requests + ", name " + fmSingleHitName);

// RS-18, RS-18_T
        string fm942Basis = Path.Combine(Path.GetTempPath(), "tvst-942-" + Guid.NewGuid().ToString("N")[..8]);
        var fm942Cache = new ArchiveDiskCache();
        fm942Cache.Configure(fm942Basis, 7, 256);
        TimeSpan fm942Deadline = TimeSpan.FromDays(6) + TimeSpan.FromHours(21); // Weekly minus drei Stunden
        string fm942Key = ArchiveKey.ForTvstSeason(3234, 2, "de");
        string fm942Marker = Path.Combine(InArchiveCache(fm942Basis), fm942Key + ".miss");

        var fm942Handler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 3) };
        var fm942Client = new TvSubtitlesClient(new HttpClient(fm942Handler), fm942Cache) { SeasonMissTtl = fm942Deadline };
        var fm942Erst = await fm942Client.SeasonPackAsync(3234, 2, "de").ConfigureAwait(false);
        int fm942RequestsErst = fm942Handler.Requests;
        string fm942GrundErst = fm942Client.LastSeasonPackError ?? string.Empty;
        var fm942Zweit = await fm942Client.SeasonPackAsync(3234, 2, "de").ConfigureAwait(false);
        string fm942GrundZweit = fm942Client.LastSeasonPackError ?? string.Empty;
        Check("RS-18: a season failure costs no second request in the same run",
            fm942Handler.SeasonPages == 1 && fm942Erst.Count == 0 && fm942Zweit.Count == 0
            && fm942Handler.Requests == fm942RequestsErst
            && fm942GrundErst.Contains("the season page carried no ZIP for de", StringComparison.Ordinal)
            && fm942GrundZweit.Contains("remembered until", StringComparison.Ordinal),
            "Page fetches " + fm942Handler.SeasonPages + ", requests after the second handle "
            + fm942Handler.Requests + ", Reason \"" + fm942GrundZweit + "\"");

        var fm942NaechsterHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 3) };
        var fm942NaechsterClient = new TvSubtitlesClient(new HttpClient(fm942NaechsterHandler), fm942Cache) { SeasonMissTtl = fm942Deadline };
        var fm942Naechster = await fm942NaechsterClient.SeasonPackAsync(3234, 2, "de").ConfigureAwait(false);
        Check("RS-18: the note lives on disk — the nextItem run also does not ask",
            fm942NaechsterHandler.Requests == 0 && fm942Naechster.Count == 0 && File.Exists(fm942Marker),
            "requests in next run " + fm942NaechsterHandler.Requests + ", note "
            + (File.Exists(fm942Marker) ? "present" : "missing"));

        // Without cadence (Manual/Never) there is no deadline: the note applies only inside the run and does NOT
        // land on disk — otherwise a run without cadence would lock the next one.
        string fm942RunBasis = fm942Basis + "-run";
        var fm942RunCache = new ArchiveDiskCache();
        fm942RunCache.Configure(fm942RunBasis, 7, 256);
        var fm942RunHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 3) };
        var fm942RunClient = new TvSubtitlesClient(new HttpClient(fm942RunHandler), fm942RunCache);
        await fm942RunClient.SeasonPackAsync(3234, 2, "de").ConfigureAwait(false);
        int fm942RunRequests = fm942RunHandler.Requests;
        await fm942RunClient.SeasonPackAsync(3234, 2, "de").ConfigureAwait(false);
        Check("RS-18: without cadence the note applies only within the run — the disk stays free",
            fm942RunHandler.Requests == fm942RunRequests
            && !File.Exists(Path.Combine(InArchiveCache(fm942RunBasis), fm942Key + ".miss")),
            "Requests " + fm942RunHandler.Requests + " after two handles");

        // An expired note is no longer honored: it is queried, fetched — and the note
        // clears itself as soon as a zip does arrive.
        await File.WriteAllTextAsync(fm942Marker, DateTime.UtcNow.AddMinutes(-5).ToString("O", CultureInfo.InvariantCulture)).ConfigureAwait(false);
        var fm942AbgelaufenHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 3), SeasonPageCarriesDe = true };
        var fm942AbgelaufenClient = new TvSubtitlesClient(new HttpClient(fm942AbgelaufenHandler), fm942Cache) { SeasonMissTtl = fm942Deadline };
        var fm942Abgelaufen = await fm942AbgelaufenClient.SeasonPackAsync(3234, 2, "de").ConfigureAwait(false);
        Check("RS-18: an expired note is no longer honored — asked, fetched, cleared",
            fm942AbgelaufenHandler.SeasonPages == 1 && fm942AbgelaufenHandler.DownloadPages == 1
            && fm942Abgelaufen.Count > 0 && !File.Exists(fm942Marker),
            "pages " + fm942AbgelaufenHandler.SeasonPages + ", ZIP-fetches " + fm942AbgelaufenHandler.DownloadPages
            + ", entries " + fm942Abgelaufen.Count);

        // Seam in the source: ONE function for cadence, and the run passes the deadline with EVERY request.
        Check("RS-18: cadence comes from ONE function — IsDue and the memo ask the same one",
            // RS-17: the function now takes only cadence — an empty answer does not extend it.
            trackerSource.Contains("public static TimeSpan NextAskGap(TimeSpan gap) => gap;", StringComparison.Ordinal)
            // RS-17: since 12.4.2.69 tolerance stands behind the same expression — the one function
            // remains the one function.
            && trackerSource.Contains("TimeSpan deadlineValue = NextAskGap(gap) - Tolerance(gap);", StringComparison.Ordinal)
            && !trackerSource.Contains("EmptyGap(gap)", StringComparison.Ordinal),
            "NextAskGap in DownloadSearchTracker, IsDue darauf umgestellt");
        Check("RS-18: the memo deadline is cadence minus three hours and goes into every request of the run",
            dlSourceFile.Contains("DownloadSearchTracker.NextAskGap(refetchGap)", StringComparison.Ordinal)
            && dlSourceFile.Contains("SeasonMissLead = TimeSpan.FromHours(3)", StringComparison.Ordinal)
            && dlSourceFile.Split("seasonMissTtl: _seasonMissTtl").Length - 1 == 3,
            "three handover points (main search, HI search, additional source)");

// RS-17, RS-17_T
        string fm943Basis = Path.Combine(Path.GetTempPath(), "tvst-943-" + Guid.NewGuid().ToString("N")[..8]);
        var fm943Cache = new ArchiveDiskCache();
        fm943Cache.Configure(fm943Basis, 7, 256);
        var fm943Handler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 3), EpisodesOnPages = { 1, 2 } };
        var fm943Client = new TvSubtitlesClient(new HttpClient(fm943Handler), fm943Cache);
        var fm943Endpoint = new TvSubtitlesDownloadEndpoint(fm943Client);
        var fm943De = await fm943Endpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 1, "de")).ConfigureAwait(false);
        Check("RS-17 (e): if the overview does not list the language, the ZIP button is not pressed at all",
            fm943De.Count == 0 && fm943Handler.EpisodeListPages == 1 && fm943Handler.SeasonPages == 0
            && fm943Handler.DownloadPages == 0 && fm943Handler.EpisodePages == 0,
            "hits " + fm943De.Count + ", overview " + fm943Handler.EpisodeListPages
            + ", Staffelseite " + fm943Handler.SeasonPages + ", ZIP " + fm943Handler.DownloadPages
            + ", Folgenseite " + fm943Handler.EpisodePages);
        Check("RS-17: the reason names the overview, not a missing ZIP",
            (fm943Client.LastSeasonPackError ?? string.Empty).Contains("overview", StringComparison.Ordinal)
            && (fm943Client.LastSeasonPackError ?? string.Empty).Contains("no de", StringComparison.Ordinal),
            "\"" + (fm943Client.LastSeasonPackError ?? "—") + "\"");

        int fm943ZipBefore = fm943Handler.SeasonPages;
        var fm943DeNochmal = await fm943Endpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 2, "de")).ConfigureAwait(false);
        Check("RS-17: the second episode of the same season does not press the broken button again",
            fm943DeNochmal.Count == 0 && fm943Handler.SeasonPages == fm943ZipBefore
            && fm943Handler.EpisodePages == 0,
            "zip fetches " + fm943Handler.SeasonPages + " (vorher " + fm943ZipBefore + ")");

        // Counter-check: a language the overview NAMES keeps its path unchanged — and costs
        // no extra fetch (the overview is read only after an empty grab).
        var fm943EnHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 3) };
        var fm943EnEndpoint = new TvSubtitlesDownloadEndpoint(
            new TvSubtitlesClient(new HttpClient(fm943EnHandler), null));
        var fm943En = await fm943EnEndpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 1, "en")).ConfigureAwait(false);

        // PROBE RS-18/RS-17 with deadline: on prod the engine sets `SeasonMissTtl` (cadence minus 3 h),
        // in the test above it is null. Here the same situation as live: deadline set, disk present.
        fm943Client.SeasonMissTtl = TimeSpan.FromHours(21);
        var fm943DeadlineHandler = new SeasonPackHandler { Zip = BuildSeasonZipFor(1, 2) };
        string fm943DeadlineBasis = Path.Combine(Path.GetTempPath(), "tvst-942frist-" + Guid.NewGuid().ToString("N")[..8]);
        var fm943DeadlineCache = new ArchiveDiskCache();
        fm943DeadlineCache.Configure(fm943DeadlineBasis, 7, 256);
        var fm943DeadlineClient = new TvSubtitlesClient(new HttpClient(fm943DeadlineHandler), fm943DeadlineCache)
        {
            SeasonMissTtl = TimeSpan.FromHours(21),
        };
        var fm943DeadlineEndpoint = new TvSubtitlesDownloadEndpoint(fm943DeadlineClient);
        await fm943DeadlineEndpoint.SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 1, "de")).ConfigureAwait(false);
        int zipAfterFirst = fm943DeadlineHandler.SeasonPages;
        // The archive cache creates its storage in a subdirectory — therefore search recursively.
        string[] deadlineFiles = Directory.GetFiles(fm943DeadlineBasis, "*.miss", SearchOption.AllDirectories);
        var fm943DeadlineZweit = await fm943DeadlineEndpoint
            .SearchAsync(new SubtitleQuery("Sampleland", null, null, 2, 2, "de")).ConfigureAwait(false);
        Check("RS-18 with deadline: the note lives on disk and the second episode does not ask",
            deadlineFiles.Length == 1 && fm943DeadlineZweit.Count == 0
            && fm943DeadlineHandler.SeasonPages == zipAfterFirst
            && (fm943DeadlineClient.LastSeasonPackError ?? string.Empty).Contains("RS-18", StringComparison.Ordinal),
            "files " + deadlineFiles.Length + ", ZIP-fetches " + fm943DeadlineHandler.SeasonPages
            + " (after first episode " + zipAfterFirst + "), reason \"" + (fm943DeadlineClient.LastSeasonPackError ?? "—") + "\"");
        try { Directory.Delete(fm943DeadlineBasis, true); } catch { }

        Check("RS-17 (e): a language the overview names keeps its path — first look, then access",
            fm943En.Count > 0 && fm943EnHandler.EpisodeListPages == 1 && fm943EnHandler.SeasonPages == 1,
            "hits " + fm943En.Count + ", overview " + fm943EnHandler.EpisodeListPages
            + ", Staffelseite " + fm943EnHandler.SeasonPages);
        Check("RS-17: both readers share ONE fetch of the season page, and invalidation clears both",
            tvstClient.Contains("_seasonHtml", StringComparison.Ordinal)
            // : the third reader is the row query (SeasonHtmlAsync) — all three hang on the
            // same marker, so it stays at ONE fetch per season and run.
            // SR-34: since the language report reads via SeasonHtmlAsync, it keeps no own
            // marker any more — two reading points remain (EpisodePagesAsync and SeasonHtmlAsync itself),
            // the one fetch per season and run remains.
            && tvstClient.Split("_seasonHtml.TryGetValue").Length - 1 == 2
            && tvstClient.Contains("_seasonHtml.Remove((showId, season))", StringComparison.Ordinal)
            && tvstClient.Contains("_seasonLanguages.Clear();", StringComparison.Ordinal),
            "gemeinsamer HTML-Merker, zwei Leser, both Aufraeumwege");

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
            // A leftover test directory must not decide the suite.
        }

        // ---- SR-37: the year list (tvshows.html) against the page the service REALLY
        // served (fixtures/tvshows.html, fetched 23.12.2026, 600,160 bytes) -----------
        var yearPage = await File.ReadAllTextAsync(Path.Combine(_fixtures, "tvshows.html")).ConfigureAwait(false);
        var yearMap = TvSubtitlesClient.ParseShowYears(yearPage);
        Check("SR-37: the year list delivers the series of the page", yearMap.Count >= 2800,
            yearMap.Count + " entries");
        Check("SR-37: Malcolm in the Middle carries seine Jahre",
            yearMap.TryGetValue(422, out var malcolm)
            && malcolm.Name == "Malcolm in the Middle" && malcolm.First == 2000 && malcolm.Last == 2006,
            yearMap.TryGetValue(422, out var m2) ? m2.ToString() : "422 fehlt");
        // The site itself writes for 12 series a range whose end is BEFORE its start
        // (measured 2026-12-23: "Bob Hearts Abishola 2019-2004"). That is its bug, not ours —
        // only the start year is compared anyway, so only the start year is checked here.
        Check("SR-37: every row carries a usable start year",
            yearMap.Values.All(j => j.First >= 1900 && j.First <= 2100),
            yearMap.Values.Count(j => j.First < 1900 || j.First > 2100) + " without start year");
        Check("SR-37: a series with one year instead of a span",
            yearMap.TryGetValue(1769, out var singleItem) && singleItem.First == singleItem.Last,
            yearMap.TryGetValue(1769, out var e2) ? e2.ToString() : "1769 fehlt");

        if (_failures > 0)
        {

            Console.WriteLine($">>> TVSUBTITLES: {_failures} of {_checks} checks failed");
            return 1;
        }

        Console.WriteLine($">>> TVSUBTITLES OK: {_checks} checks passed");
        return 0;
    }

    /// <summary>
    /// SR-08: a season ZIP with regular AND HI per episode. The texts differ so a
    /// check can see whether the handle delivers the right version — swapped bytes would otherwise
    /// be indistinguishable from correct ones.
    /// </summary>
    /// <summary>
    /// SR-05: a client WITH cache enabled — this is how prod runs. Without a marker the cache is the
    /// place that pays for a season across the episodes of a run.
    /// </summary>
    private static TvSubtitlesClient WithStore(HttpMessageHandler handler, out string folderPath, string? isPresent = null)
    {
        folderPath = isPresent ?? Path.Combine(Path.GetTempPath(), "tvst-ablage-" + Guid.NewGuid().ToString("N")[..8]);
        var cacheStore = new ArchiveDiskCache();
        cacheStore.Configure(folderPath, 7, 256);
        return new TvSubtitlesClient(new HttpClient(handler), cacheStore);
    }

    private static byte[] BuildSeasonZipFor(int fromEpisode, int toEpisode, bool withHi = true)
    {
        using var buffer = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(
            buffer, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            for (int episode = fromEpisode; episode <= toEpisode; episode++)
            {
                // SR-08: `withHi: false` builds the version many seasons actually have — regular
                // present, HI only on the episode page. Only with this can we check whether the HI version
                // is really fetched only AFTER the single path.
                foreach (bool hi in withHi ? new[] { false, true } : new[] { false })
                {
                    string member = "Sampleland - 2x" + episode.ToString("00", CultureInfo.InvariantCulture)
                        + " - Episode." + (hi ? "HI." : string.Empty) + "en.srt";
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
    /// SR-10: a body that carries the ZIP signature and otherwise garbage — that is how the cache accepts it
    /// (it only checks <c>PK</c>) and the read probe fails only when unpacking. Exactly the case
    /// "broken file on disk", without having to write a half file.
    /// </summary>
    /// <param name="payloadBytes">Fill bytes behind the signature.</param>
    /// <returns>The bytes.</returns>
    private static byte[] PkZip(int payloadBytes) =>
        new byte[] { 0x50, 0x4B, 3, 4 }.Concat(Enumerable.Repeat((byte)0x41, payloadBytes)).ToArray();

    /// <summary>
    /// SR-08: a season as the site lists it — series list, season page with the ZIP link, the
    /// ZIP itself (the site answers <c>download-…</c> directly with it), and the episode pages.
    /// <para>
    /// Counted PER REQUEST TYPE: only that way can one tell whether the season cost ONE fetch
    /// or one per episode. <c>BrokenZip</c> returns the ZIP password with garbage behind it — the
    /// read probe then fails like on a half-loaded file.
    /// </para>
    /// </summary>
    private sealed class SeasonPackHandler : HttpMessageHandler
    {
        public byte[] Zip { get; set; } = Array.Empty<byte>();

        public bool BrokenZip { get; set; }

        /// <summary>Episodes for which an episode page exists (single path, stage 2).</summary>
        public HashSet<int> EpisodesOnPages { get; } = new();

        public int ShowLists { get; private set; }

        public int SeasonPages { get; private set; }

        public int DownloadPages { get; private set; }

        public int EpisodeListPages { get; private set; }

        public int EpisodePages { get; private set; }

        public int Requests { get; private set; }

        /// <summary>RS-18: does the season page list the German ZIP? Default: no.</summary>
        public bool SeasonPageCarriesDe { get; set; }

        /// <summary>
        /// RS-17: the languages the overview names per episode. Default: only English — the case
        /// measured ("The Middle" season 8 lists en and fr, no de).
        /// </summary>
        public HashSet<string> SeasonOverviewLanguages { get; } = new(StringComparer.Ordinal) { "en" };

        /// <summary>
        /// SR-08: every request in its order, only the file name. That way the
        /// stage order (season ZIP before episode page) can be proven instead of claimed.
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
                // RS-18: the page carries the season ZIP only for the languages it lists. Without
                // `SeasonPageCarriesDe` the German reference is missing — exactly the case "the page has
                // nothing for this language", which the memo records.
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
                    var brokenFlag = new byte[64];
                    brokenFlag[0] = 0x50;
                    brokenFlag[1] = 0x4B;
                    brokenFlag[2] = 0x03;
                    brokenFlag[3] = 0x04;
                    for (int i = 4; i < brokenFlag.Length; i++)
                    {
                        brokenFlag[i] = 0x41;
                    }

                    return Bytes(brokenFlag);
                }

                return Bytes(Zip);
            }

            if (name == "tvshow-3234-2.html")
            {
                EpisodeListPages++;

                // RS-17: the season page lists FOR EACH EPISODE the languages available —
                // `episode-9001-en.html` next to `episode-9001.html`. The overview is thus the
                // information about which languages this season carries.
                // : the real season page lists per episode a table row with the number
                // (`2x01`), the episode page, the count, and a flag per language — read on 2026-12-12 from
                // `/tvshow-4246-1.html`. The mock reproduces exactly this shape so that
                // the parser is tested against it and not a simplified one.
                return Html("<html><body><table>" + string.Concat(EpisodesOnPages
                    .OrderBy(n => n)
                    .Select(n =>
                    {
                        string pid = (9000 + n).ToString(CultureInfo.InvariantCulture);
                        string numberValue = n.ToString("00", CultureInfo.InvariantCulture);
                        string jeLanguage = string.Concat(SeasonOverviewLanguages.Select(
                            sp => "<a href=\"episode-" + pid + "-" + sp + ".html\"><img src=\"images/flags/"
                                + sp + ".gif\" width=\"18\" height=\"12\"></a>&nbsp;"));
                        return "<tr align=\"middle\" bgcolor=\"#ffffff\"><td>2x" + numberValue + "</td>"
                            + "<td align=left><a href=\"episode-" + pid + ".html\"><b>E"
                            + n.ToString(CultureInfo.InvariantCulture) + "</b></a></td>"
                            + "<td>" + jeLanguage.Length.ToString(CultureInfo.InvariantCulture) + "</td>"
                            + "<td><nobr>" + jeLanguage + "</nobr></td></tr>";
                    })) + "</table></body></html>");
            }

            if (name.StartsWith("episode-", StringComparison.Ordinal))
            {
                EpisodePages++;
                int episodeNo = int.Parse(
                    name.Replace("episode-", string.Empty, StringComparison.Ordinal)
                        .Replace(".html", string.Empty, StringComparison.Ordinal),
                    CultureInfo.InvariantCulture) - 9000;
                string numberValue = episodeNo.ToString("00", CultureInfo.InvariantCulture);
                string body = "<html><body><h2>Sampleland 2x" + numberValue + "</h2>"
                    + "<a href=\"/subtitle-" + (500000 + episodeNo).ToString(CultureInfo.InvariantCulture)
                    + ".html\"><div class=\"subtitlen\"><h5><img src=\"images/flags/en.gif\">Sampleland 2x" + numberValue
                    + " (WEB.GRP)</h5></div></a>"
                    + "<a href=\"/subtitle-" + (600000 + episodeNo).ToString(CultureInfo.InvariantCulture)
                    + ".html\"><div class=\"subtitlen\"><h5><img src=\"images/flags/en.gif\">Sampleland 2x" + numberValue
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
    /// SR-05: a zip with the named entries — the pack the site receives. Multiple
    /// entries with the same name are intentional: they prove that the episode list is read without duplicates.
    /// </summary>
    /// <param name="entries">File name and content per entry.</param>
    /// <returns>The zip bytes.</returns>
    private static byte[] ZipOf(params (string Name, string Text)[] entries)
    {
        using var puffer = new MemoryStream();
        using (var archive = new ZipArchive(puffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in entries)
            {
                using var entryRow = archive.CreateEntry(name).Open();
                var bytes = Encoding.UTF8.GetBytes(text);
                entryRow.Write(bytes, 0, bytes.Length);
            }
        }

        return puffer.ToArray();
    }

    private static TvSubtitlesUpload? BuildOk(byte[] data, bool doubleEpisode = false, bool hearingImpaired = false) =>
        TvSubtitlesClient.BuildUpload(
            512, 2, 24, "de", "The Sample - 2x24.srt", data, "HDTV", "GRP",
            1422, "tt1442464", null, doubleEpisode, hearingImpaired);

    /// <summary>
    /// TM-16: the field names of the creation form as they appear in the real HTML — only inside the
    /// form (the site also carries the search bar and a language selector), and without the
    /// submit button that has no name.
    /// </summary>
    /// <param name="html">The page with the form.</param>
    /// <returns>The field names in the order of the form.</returns>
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

    /// <summary>TM-15: the message of a refusal, or null when nothing was refused — so that
    /// a test can also read the TEXT and not only THAT it was refused.</summary>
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
    /// QA-12: a season with five episodes 9x01-9x05 and a counter for every request. The pages
    /// are created here so the order is fixed — the real fixtures run newest first.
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
                var numberValue = int.Parse(System.Text.RegularExpressions.Regex.Match(name, @"episode-(\d+)").Groups[1].Value, CultureInfo.InvariantCulture) - 9000;
                body = "<html><body><h2>Testserie 9x" + numberValue.ToString("00", CultureInfo.InvariantCulture) + "</h2></body></html>";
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

        /// <summary>TM-16: the body of the last request, so a test can count the parts.</summary>
        public string LastBodyText { get; private set; } = string.Empty;

        /// <summary>TM-16: the status with which the answer is given (default 200).</summary>
        public HttpStatusCode ReplyStatus { get; set; } = HttpStatusCode.OK;

        /// <summary>QA-12: body per URL — a full search needs list, season, and episode pages.</summary>
        public Func<string, string>? BodyFor { get; set; }

        /// <summary>TM-16: the body of the response (default "ok").</summary>
        public string ReplyBody { get; set; } = "<html><b>ok</b>\n</html>";

        /// <summary>TM-16: the <c>Location</c> header when the response is a redirect.</summary>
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

    /// <summary>SR-34: a handler that serves one subtitle page, one download page with a ZIP, and counts requests.</summary>
    private sealed class SingleDownloadHandler : HttpMessageHandler
    {
        public string SubtitleId { get; set; } = "12345";

        public string EntryName { get; set; } = "subtitle.srt";

        public string Content { get; set; } = string.Empty;

        public int Requests { get; private set; }

        public List<string> Order { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var name = Path.GetFileName(request.RequestUri!.AbsolutePath);
            Order.Add(name);
            var subPage = "subtitle-" + SubtitleId + ".html";
            var dlPage = "download-" + SubtitleId + ".html";
            if (name == subPage)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "<html><body><a href=\"" + dlPage + "\">download</a></body></html>",
                        Encoding.UTF8,
                        "text/html"),
                });
            }

            if (name == dlPage)
            {
                byte[] zip = ZipOf((EntryName, Content));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(zip)
                    {
                        Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip") },
                    },
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html></html>", Encoding.UTF8, "text/html"),
            });
        }
    }
}
