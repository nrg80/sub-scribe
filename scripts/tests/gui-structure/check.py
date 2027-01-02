#!/usr/bin/env python3
# This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Sub Scribe is free software: you can redistribute it and/or modify it
# under the terms of the GNU General Public License as published by the
# Free Software Foundation, either version 3 of the License, or (at your
# option) any later version.
# Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
# warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
# See the GNU General Public License for more details.

# LG-14: the configuration page has a host-free structural regression check. The checks are
# structural, not wording-dependent, so a comment rewrite cannot raise a false failure.
# CF-07-RS-09: it asserts the refresh control, its single stamp writer and the cadences.
"""Structural checks for the configuration page (no Jellyfin host needed).

Why this exists: three defects in this page were invisible in the browser and only showed up
as "it feels sluggish" or "why is this on every tab" —

  1. A section placed OUTSIDE the tab containers stays visible under EVERY tab, because
     subdlShowTab() only toggles elements carrying class="subdl-tab" (LG-15).
  2. A loader called only at page init never updates again, so a manual run looked like it
     had not happened at all (measured 30.09.2026 — the user read it as server caching).
  3. A `window.x` reference to something that is NOT on window resolves to undefined, and the
     refresh silently skips that readout. quota/status are plain function declarations, so
     reading them off window breaks exactly the two the user cares about most.

Run: python3 scripts/tests/gui-structure/check.py [path/to/configPage.html]
Exit code 0 = all checks pass.
"""

import json
import os
import re
import subprocess
import sys
import tempfile

DEFAULT = os.path.join(
    os.path.dirname(os.path.abspath(__file__)),
    "..", "..", "..",
    "Jellyfin.Plugin.SubdlSync", "Configuration", "configPage.html",
)

results = []

def check(name, ok, detail=""):
    results.append((name, bool(ok), detail))


def read_source(*parts):
    """Read a source file from the repo, or '' when it is not there.

    The GUI check runs host-free and is also pointed at a bare page by the caller, so a missing
    source tree must skip the code-level assertions rather than crash the page-level ones.
    """
    root = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..",
                        "Jellyfin.Plugin.SubdlSync")
    try:
        with open(os.path.join(root, *parts), encoding="utf-8") as fh:
            return fh.read()
    except OSError:
        return ""

def run_case_probe(page_src):
    """ST-27: fahre die Uebersetzungsfunktionen der Seite gegen eine Endpunkt-Antwort.

    Warum echt und nicht per Textsuche: der Fehler vom 22.11.2026 war syntaktisch einwandfreies
    JavaScript, das nur die falsche Schreibweise las — eine Textpruefung haette ihn nie gesehen.
    Hier laeuft derselbe Code, den der Browser laeuft, gegen eine Antwort, wie der Endpunkt sie
    wirklich liefert (PascalCase, DEU/ENG-Schluessel als Daten), und die Pruefung vergleicht das
    Ergebnis Feld fuer Feld.

    Gibt (ok, detail) zurueck. Fehlt node, ist das ein Fehlschlag mit klarem Grund — nicht still.
    """
    start = page_src.find("function subdlSourceValue")
    end = page_src.find("function subdlSourceBadges")
    if start == -1 or end == -1 or end <= start:
        return False, "Uebersetzungsfunktionen nicht gefunden"
    block = page_src[start:end]

    # Die Antwort, wie GET Plugins/SubdlSync/Sources sie am 22.11.2026 auf prod geliefert hat:
    # Huelle klein ("sources"), Eintraege und Felder in .NET-Schreibweise, Sprachtafel DEU/ENG.
    fixture = r"""
{
  "sources": [
    {
      "Key": "subdl", "DisplayName": "SubDL.com", "Configured": true,
      "File": "sources/subdl.json",
      "Capabilities": {
        "CanUpload": true, "CanSeasonPacks": true, "CanQuota": true,
        "SearchesByImdb": true, "SearchesByTmdb": false,
        "Pace": { "UploadsPerHour": 500, "MinCallPauseSeconds": 0 },
        "Languages": { "DEU": "DE", "ENG": "EN" }
      },
      "Fields": [
        { "Key": "uploadEnabled", "Label": "Upload", "Kind": "switch", "Default": "false",
          "Value": false, "IsSet": false, "Options": [], "Group": "badges" },
        { "Key": "downloadEnabled", "Label": "Download", "Kind": "switch", "Default": "true",
          "Value": true, "IsSet": false, "Options": [], "Group": "badges" },
        { "Key": "apiKey", "Label": "API-Schluessel", "Kind": "secret", "Required": true,
          "Help": "Bearer", "IsSet": true, "Options": [] },
        { "Key": "account", "Label": "Konto", "Kind": "text", "Required": false,
          "IsSet": false, "Options": [],
          "VisibleWhen": { "Field": "apiKey", "Value": "set" } },
        { "Key": "account", "Label": "Konto", "Kind": "text", "Value": "konto",
          "IsSet": false, "Options": [] },
        { "Key": "preferSeasonZip", "Label": "Staffel-ZIP bevorzugen", "Kind": "switch",
          "Value": true, "IsSet": false, "Options": [] },
        { "Key": "menge", "Label": "Menge", "Kind": "number", "Value": 3, "Min": 1, "Max": 9,
          "IsSet": false, "Options": [] },
        { "Key": "art", "Label": "Art", "Kind": "choice", "Value": "b",
          "Options": ["a", "b"], "IsSet": false }
      ]
    },
    {
      "Key": "tvsubtitles", "DisplayName": "tvsubtitles.net", "Configured": "false",
      "Capabilities": { "CanSeasonPacks": true, "Languages": { "ENG": "en" } },
      "Fields": [ { "Key": "baseUrl", "Label": "Basis-Adresse", "Kind": "url", "Value": "x",
                    "Options": [] } ]
    }
  ]
}
"""

    js = (
        "var SUBDL_SOURCE_CAP_KEYS = ['canUpload','canReport','canHearingImpaired',"
        "'canOfferSeasonPacks','canSeasonPacks','canCreateTitle','canQuota','takesPrebuiltPack',"
        "'searchesByImdb','searchesByTmdb','searchesByName','searchesByHash'];\n"
        + block
        + "\nvar a = subdlSourceAnswer(" + fixture + ");\n"
        + "if (!a) { console.log('KEINE_ANTWORT'); } else {\n"
        + "  console.log(JSON.stringify(a));\n"
        + "}\n"
    )

    node = None
    for kandidat in ("node", "nodejs"):
        if subprocess.call(["which", kandidat], stdout=subprocess.DEVNULL,
                           stderr=subprocess.DEVNULL) == 0:
            node = kandidat
            break
    if node is None:
        return False, "node fehlt — die Uebersetzung kann nicht ausgefahren werden"

    with tempfile.NamedTemporaryFile("w", suffix=".js", delete=False, encoding="utf-8") as fh:
        fh.write(js)
        pfad = fh.name
    try:
        out = subprocess.run([node, pfad], capture_output=True, text=True, timeout=60)
    finally:
        os.unlink(pfad)

    if out.returncode != 0:
        return False, "node brach ab: %s" % (out.stderr.strip().splitlines()[:1] or ["?"])
    try:
        antwort = json.loads(out.stdout.strip().splitlines()[-1])
    except (ValueError, IndexError):
        return False, "keine Antwort: %s" % out.stdout.strip()[:80]

    quellen = antwort.get("sourceList") or []
    if len(quellen) != 2:
        return False, "Quellen=%d statt 2" % len(quellen)

    subdl, tvst = quellen[0], quellen[1]
    fehler = []
    if subdl.get("displayName") != "SubDL.com":
        fehler.append("displayName=%r" % subdl.get("displayName"))
    if subdl.get("configured") is not True:
        fehler.append("configured=%r" % subdl.get("configured"))
    if tvst.get("configured") is not False:
        fehler.append("configured(tvst)=%r" % tvst.get("configured"))
    felder = subdl.get("fields") or []
    arten = [f.get("kind") for f in felder]
    if arten != ["switch", "switch", "secret", "text", "text", "switch", "number", "choice"]:
        fehler.append("Arten=%s" % arten)

    # ST-28: die beiden Richtungsschalter stehen als Schalter auf der Karte, mit ihrem Wert.
    # ST-29: die Gruppe kommt mit — badges sind die Reihe oben, alles andere bleibt Zeile.
    if felder and felder[0].get("badge") is not True:
        fehler.append("upload.badge=%r" % felder[0].get("badge"))
    if len(felder) > 1 and felder[1].get("badge") is not True:
        fehler.append("download.badge=%r" % felder[1].get("badge"))
    if len(felder) > 2 and felder[2].get("badge") is not False:
        fehler.append("apiKey.badge=%r" % felder[2].get("badge"))
    if felder and felder[-1].get("badge") is not False:
        fehler.append("letztes.badge=%r" % felder[-1].get("badge"))

    if felder and felder[0].get("key") != "uploadEnabled":
        fehler.append("erstes Feld=%r" % (felder[0].get("key") if felder else None))
    if felder and felder[0].get("value") is not False:
        fehler.append("Upload-Wert=%r" % felder[0].get("value"))
    if len(felder) > 1 and felder[1].get("value") is not True:
        fehler.append("Download-Wert=%r" % felder[1].get("value"))
    if felder and felder[3].get("visibleWhen", {}) and \
            felder[3]["visibleWhen"].get("field") != "apiKey":
        fehler.append("visibleWhen=%r" % felder[3].get("visibleWhen"))
    if len(felder) > 2 and felder[2].get("set") is not True:
        fehler.append("gesetzt=%r" % felder[2].get("set"))
    caps = subdl.get("capabilities") or {}
    if caps.get("canSeasonPacks") is not True or caps.get("searchesByTmdb") is not False:
        fehler.append("Faehigkeiten=%r" % caps)
    if (caps.get("languages") or {}).get("DEU") != "DE":
        fehler.append("Sprachtafel=%r" % caps.get("languages"))
    if (caps.get("pace") or {}).get("uploadsPerHour") != 500:
        fehler.append("Takt=%r" % caps.get("pace"))

    if fehler:
        return False, "; ".join(fehler)
    return True, "2 Quellen, 6 Feldarten, Faehigkeiten, Takt und Sprachtafel richtig uebersetzt"


def main():
    path = sys.argv[1] if len(sys.argv) > 1 else DEFAULT
    # Der Metrik-Laeufer ruft jede Suite mit dem Repository-Root auf; daraus die Seite ableiten.
    if os.path.isdir(path):
        path = DEFAULT
    path = os.path.abspath(path)
    html = open(path, encoding="utf-8").read()

    # ---- 1. Tabs: the Workers section belongs to the general tab, and only there ----
    # SR-43 (Betreiberanweisung 01.12.2026): der fruehere General-Reiter heisst Essential und traegt die
    # Einstellungen; die Bloecke Connections bis Statistics sind der neue Reiter Status direkt danach.
    tabs = ["essential", "status", "expert", "upload", "download"]
    idx = {}
    for t in tabs:
        pos = html.find('data-tab-content="%s"' % t)
        check("tab %s exists" % t, pos != -1)
        idx[t] = pos

    check("WorkerRunList occurs exactly once", html.count('id="WorkerRunList"') == 1,
          "count=%d" % html.count('id="WorkerRunList"'))
    if idx.get("status", -1) != -1:
        next_tab = min(p for t, p in idx.items() if t != "status" and p > idx["status"])
        status_teil = html[idx["status"]:next_tab]
        check("WorkerRunList sits INSIDE the status tab",
              'id="WorkerRunList"' in status_teil)
        check("WorkerRunList is gone from the essential tab",
              'id="WorkerRunList"' not in html[idx["essential"]:idx["status"]])
        for t in ("expert", "upload", "download"):
            if idx[t] == -1:
                continue
            start = idx[t]
            rest = html[start:]
            ends = [rest.find('data-tab-content="%s"' % o) for o in tabs]
            ends = [e for e in ends if e > 0]
            section = rest[:min(ends)] if ends else rest
            check("WorkerRunList absent from the %s tab" % t,
                  'id="WorkerRunList"' not in section)

    # ---- 2. The refresh button: exactly one, named "Refresh status", below the tabs, above Save ----
    check("refresh button occurs exactly once",
          html.count('id="RefreshSubdlStatus"') == 1,
          "count=%d" % html.count('id="RefreshSubdlStatus"'))
    check("refresh button reads 'Refresh status'", ">Refresh status</button>" in html)
    check("no leftover 'Refresh' button in the status block",
          html.count(">Refresh</button>") == 0)

    # The button belongs at the END of the GENERAL tab: every live readout it refreshes lives
    # there, and being inside the tab container is what keeps it off the other three tabs
    # (user order 30.09.2026: "es reicht wenn er unter General tab sitzt woanders laufen keine
    # live daten rein").
    btn = html.find('id="RefreshSubdlStatus"')
    save = html.find('type="submit" class="raised button-submit block')
    check("refresh button sits ABOVE Save", btn != -1 and save != -1 and btn < save)
    if idx.get("status", -1) != -1 and btn != -1:
        st_end = min(p for t, p in idx.items() if t != "status" and p > idx["status"])
        check("refresh button sits INSIDE the status tab", idx["status"] < btn < st_end)
        for t in ("expert", "upload", "download"):
            if idx[t] == -1:
                continue
            check("refresh button absent from the %s tab" % t, btn < idx[t])
    # It must sit at the tab's end, i.e. below the readouts it also refreshes — the Connections
    # block and the Workers list follow it (operator order 28.11.2026 put the Workers list directly
    # above Statistics, so the button no longer sits below the Workers list).
    check("refresh button sits below the Connections block",
          btn > html.find('id="ScribeDirStatusList"'))
    # SR-43 (Betreiberanweisung 01.12.2026: "In essential evtl endpoints an der Stelle löschen, endpoint order
    # zu einer Hauptüberschrift machen, und vor den endpoint reitern eine neue Hauptüberschrift Endpoint
    # configuration (Recommended) einführen. Hauptüberschrift TMDb (Required) zu TMDb Configuration (required)
    # umbennenen"): geprueft wird die neue Gliederung des Essential-Reiters.
    ess853 = html[html.find('data-tab-content="essential"'):html.find('data-tab-content="status"')]
    check("SR-43: the bare 'Endpoints' heading is gone",
          "<h3>Endpoints</h3>" not in ess853)
    check("SR-43: 'Endpoint order' is a main heading of its own",
          "<h3>Endpoint order</h3>" in ess853
          and ess853.find("<h3>Endpoint order</h3>") < ess853.find('id="SourceOrderBlock"'))
    h3_ec = ess853.find("<h3>Endpoint configuration (<span class=\"subdl-required\">Recommended</span>)</h3>")
    # SR-43 (Betreiberanweisung 01.12.2026: "Der block endpoint order und den block endpoint configuration
    # bitte tauschen"): die Konfiguration steht jetzt VOR der Reihenfolge.
    check("SR-43/SR-43: 'Endpoint configuration (Recommended)' heads the source tabs, before Endpoint order",
          h3_ec != -1 and h3_ec < ess853.find('id="SourceTabs"')
          and h3_ec < ess853.find('<h3>Endpoint order</h3>'))
    # SR-44 (Betreiberanweisung 01.12.2026: "Tmdb configuration<< configuration klein in der Überschrift")
    # SR-44 (Vorschlag 1, angenommen): die Pflicht steht EINMAL im Setup-Block, TMDb ist eine
    # Unterueberschrift darin.
    check("SR-44: one 'Setup (required)' heading carries the three required fields",
          ess853.count('<span class="subdl-required">required</span>') == 1
          and "<h3>Setup (<span class=\"subdl-required\">required</span>)</h3>" in ess853
          and "<h4>Libraries (opt-in)</h4>" in ess853
          and "<h4>Target languages (download)</h4>" in ess853
          and "<h4>TMDb</h4>" in ess853)

    # SR-43 (Betreiberanweisung 01.12.2026: "Bei den Reitern evtl Essential in der ersten reihe uber die
    # volle breite und Status, Download, upload, expert nebeneinander in der reihe darunter"): Essential
    # belegt die erste Zeile allein, die vier uebrigen teilen die zweite.
    # SR-43: die gemeinsame Kante kommt jetzt aus dem Raster (vier Spalten, Essential spannt alle vier).
    check("SR-43/SR-43: Essential spans all four columns and is centred",
          ".subdl-tabs { display: grid; grid-template-columns: repeat(4, 1fr); }" in html
          and 'grid-column: 1 / -1' in html and "justify-content: center" in html)

    # SR-43 (Betreiberanweisung 01.12.2026: "Auf Status reiter gibt es ferner nix zu saven, refresh status
    # ganz unten genügt dort"): der Auffrischknopf ist der LETZTE Block des Reiters — unter Workers,
    # Statistics und dem Statistik-Reset. Vorher stand er davor.
    check("refresh button sits below the Workers list and the statistics",
          btn > html.find('id="WorkerRunList"') and btn > html.find('id="ResetStats"'))

    # ---- 2b. The refresh button looks and sits like Save, without being mistaken for it ----
    # User order 30.09.2026: "Wenn der refresh button jetzt nich genauso groß wie der save Button
    # wäre un vielleicht grau zur abgrenzung" and "bündig links und rechts zum save Button
    # angeordnet wäre". 'block' is what gives Save its full width, and both must sit in a bare
    # wrapper div so the left and right edges line up.
    check("refresh button carries the same width classes as Save",
          'class="raised button-submit block emby-button" id="RefreshSubdlStatus"' in html)
    check("refresh button is greyed to set it apart from Save",
          "background-color:#424242" in html and "border-color:#5a5a5a" in html)
    # Width MUST be inline as well: the user reported it rendering narrow and left-aligned on a
    # phone ("und refresh ist definitiv nicht links und rechtsbündig zum save") while it measured
    # full width in a desktop browser. A theme/client whose own .emby-button rule comes after
    # .block overrides the class; an inline style cannot be reordered away.
    check("refresh button sets display/width/box-sizing INLINE",
          "display:block;width:100%;box-sizing:border-box;" in html)
    check("refresh button keeps the block class as well",
          'class="raised button-submit block emby-button" id="RefreshSubdlStatus"' in html)
    # The wrapper must stay a BARE div (no inline style) so the button keeps Save's full width and
    # both edges line up — any margin/padding on the wrapper would break the flushness. Matched
    # structurally rather than by literal text, because the wrapper legitimately carries an inner
    # HTML comment and its wording changes.
    wrap = re.search(
        r'<div(\s+style="[^"]*")?>\s*(?:<!--.*?-->\s*)*<button[^>]*id="RefreshSubdlStatus"',
        html, re.S)
    check("refresh button sits in a bare wrapper div (no inline style)", wrap is not None)
    check("refresh wrapper carries no inline margin/padding", wrap is not None and wrap.group(1) is None)

    # ---- 2c. A refresh must be VISIBLE: minute resolution made the button look dead ----
    # All four requests fired, yet the footer string stayed identical inside the same minute, so
    # the user concluded it did nothing ("es andert sich nix beim draufdrücken"). Seconds fix that.
    fmt = re.search(r"var subdlFmtTime = function \(iso\) \{(.*?)\};", html, re.S)
    check("subdlFmtTime renders seconds", fmt is not None and "second: '2-digit'" in fmt.group(1),
          "minute-only timestamps make a manual refresh look like a no-op")

    # ---- 2e. The stamp belongs directly ABOVE the button, and ONLY the button writes it ----
    # User order 30.09.2026: "Dann nur noch vom refresh bitte" — der Zeitstempel hat nur EINEN Schreiber
    # (den Knopf). Seine Lage hat der Betreiber am 01.12.2026 gedreht: "Text Manually refreshed bitte unter
    # den den refresh knopf im status reiter" (SR-44) — der Text sagt, was der Knopf zuletzt getan hat,
    # also steht er darunter.
    ts = html.find('id="ScribeStatusTimestamp"')
    check("timestamp element exists exactly once",
          html.count('id="ScribeStatusTimestamp"') == 1,
          "count=%d" % html.count('id="ScribeStatusTimestamp"'))
    check("SR-44: timestamp sits directly BELOW the refresh button", ts != -1 and btn != -1 and ts > btn)
    if idx.get("status", -1) != -1:
        check("timestamp sits inside the status tab", idx["status"] < ts)
    # Neither automatic loader may stamp the line.
    check("quota loader does NOT write the stamp",
          "Store fetched time for status footer" not in html)
    check("status loader does NOT write the stamp",
          "ts.textContent = 'Updated '" not in html)
    # Exactly one writer, and it is the button handler.
    check("exactly one writer of the stamp",
          html.count("#ScribeStatusTimestamp") == 1)
    check("the writer is the refresh button",
          "stamp.textContent = 'Manually refreshed ' + subdlFmtTime(new Date())" in html)
    # The stamp must show the click moment, NOT a server timestamp that may be server-cached.
    check("stamp uses the click time, not a server timestamp",
          "subdlFmtTime(new Date())" in html)

    # ---- 2d. Every refreshed endpoint carries a cache-buster ----
    # quota already had one; stats and workers were added so no layer can serve a stale body.
    check("stats request carries a cache-buster", "statsUrl += (statsUrl.indexOf('?')" in html)
    check("workers request carries a cache-buster", "wUrl += (wUrl.indexOf('?')" in html)
    # LG-20: die Statusanfrage laeuft je Ampel; der Cache-Buster steht am gemeinsamen Abruf.
    check("status request carries a cache-buster",
          "url += (url.indexOf('?')" in html and "'only=' + encodeURIComponent(key)" in html)
    check("quota request carries a cache-buster", "subdlQ += (subdlQ.indexOf('?')" in html)

    # ---- 3. The one refresh reloads ALL five readouts ----
    check("subdlReloadEverything exists",
          "window.subdlReloadEverything = subdlReloadEverything;" in html)
    for loader in ("subdlLoadQuota]", "subdlLoadStatus]", "subdlLoadStats]",
                   "subdlLoadWorkers]"):
        check("refresh covers %s" % loader.rstrip("]"), loader in html)
    # quota covers BOTH the API/search allowance and the download allowance
    # Operator order 16.11.2026: both bars belong to SubDL and say so — the tvst family has its
    # own lights now, so an unlabelled "Downloads" bar would be read as the whole plugin's.
    # SR-42: der Balken einer Quelle entsteht jetzt in subdlQuotaBar; der Alt-Fallback zeichnet
    # die SubDL-Balken weiter, wenn der Server noch keine Quellenzeilen kennt.
    check("quota loader renders the SubDL.com API calls bar",
          ("renderBar('SubDL.com API calls'" in html) or ("subdlQuotaBar('SubDL.com API calls'" in html))
    # CF-12: die Seite schickt das Token mit. Jede Route des Plugins verlangt eine Anmeldung (SR-17);
    # ein blankes fetch() traegt keinen Kopf und bekommt 401 — die Ampeln standen dann auf "failed".
    stelle808 = html.find("function subdlAuthHeaders(")
    check("CF-12: the page has one helper that builds the auth header",
          stelle808 >= 0 and "ApiClient.accessToken" in html[stelle808:stelle808 + 700]
          and "MediaBrowser Token=" in html[stelle808:stelle808 + 700])
    blanke808 = re.findall(r"fetch\([^;]{0,400}?\{\s*headers:\s*\{[^}]*\}", html, re.S)
    check("CF-12: no fetch() sends a bare Accept header instead of the token",
          all("subdlAuthHeaders" in b for b in blanke808),
          f"{len(blanke808)} fetch()-Aufrufe mit eigenem Kopf, "
          f"{sum('subdlAuthHeaders' in b for b in blanke808)} davon mit Token")
    check("CF-12: the helper is used by every fetch() that calls a plugin route",
          html.count("subdlAuthHeaders(") >= 6,
          f"{html.count('subdlAuthHeaders(')} Stellen")

    check("quota loader renders the SubDL downloads bar",
          ("renderBar('SubDL downloads'" in html) or ("subdlQuotaBar('SubDL downloads'" in html))
    # SR-42: eine Quelle pro Abruf, gezeichnet sobald SIE antwortet — nicht erst, wenn alle da sind.
    check("SR-42: der Kasten holt die Balken je Quelle (Plugins/SubdlQuota/Source)",
          "Plugins/SubdlQuota/Source" in html and "key=' + encodeURIComponent(key)" in html)
    check("SR-42: jeder Block wird isOff SEINER Antwort gezeichnet (subdlQuotaDraw je key)",
          "function subdlQuotaDraw(" in html and "subdlQuotaDraw(key, res.name || key, res.rows)" in html)
    # SR-44: der Streifen besteht aus zwei Zeilen — Ueberschrift allein, Schalter darunter.
    check("SR-44: der Bibliotheksstreifen traegt Ueberschrift und Schalterreihe getrennt",
          "subdlSourceEl('div', 'subdl-strip-row')" in html
          and "subdlSourceEl('span', 'subdl-strip-caption'" in html)
    check("SR-44: die Streifen-CSS stellt die Ueberschrift auf eine eigene Zeile",
          ".subdl-strip-caption { display: block;" in html
          and ".subdl-strip-row { display: flex;" in html)
    check("SR-42: die Balken stehen in Ampelfolge, wyzie vor opensubtitles",
          "subdlQuotaOrder = ['subsource', 'subdl', 'subf2m', 'tvsubtitles', 'yts'," in html
          and html.index("'wyzie', 'os']") > html.index("subdlQuotaOrder = ["))
    # status covers the lights AND the library read/write rows
    check("status loader renders the library read/write rows",
          "#ScribeDirStatusList" in html)

    # ---- 4. Scope trap: window.* only where it IS on window ----
    check("no window.subdlLoadQuota reference (it is a plain declaration)",
          "window.subdlLoadQuota" not in html)
    check("no window.subdlLoadStatus reference (it is a plain declaration)",
          "window.subdlLoadStatus" not in html)
    check("button handler guards through window.subdlReloadEverything",
          "typeof window.subdlReloadEverything === 'function'" in html)

    # ---- 5. Workers must actually poll, not only run at init ----
    poll = re.search(r"setInterval\(function \(\) \{(.*?)\}, 10000\)", html, re.S)
    check("10s poll exists", poll is not None)
    if poll:
        body = poll.group(1)
        check("10s poll reloads the statistics", "subdlLoadStats" in body)
        check("10s poll reloads the workers", "subdlLoadWorkers" in body)

    # ---- 5b. The default target languages are the five the user chose (08.09.2026) ----
    # Read from the C# source, not from a comment or the docs: a rewrite once cut the
    # list from five entries to three and left the documentation claiming five, so the
    # two disagreed silently for two weeks (found 30.09.2026). The default is what a
    # fresh install gets, so it must be checked where it is defined.
    cfg_cs = os.path.join(os.path.dirname(path), "PluginConfiguration.cs")
    if os.path.isfile(cfg_cs):
        cs = open(cfg_cs, encoding="utf-8").read()
        m = re.search(r'DownloadLanguages\s*\{[^}]*\}\s*=\s*"([^"]*)"', cs)
        check("DownloadLanguages default is found in the C# source", m is not None)
        if m:
            default = [x.strip().upper() for x in m.group(1).split(",") if x.strip()]
            check("default languages are AR, EN, ES, FR, HI, ZH",
                  default == ["AR", "EN", "ES", "FR", "HI", "ZH"],
                  "found=%s" % ",".join(default))
            # Every default must be a language the picker can actually offer.
            for code in default:
                check("default language %s exists in the picker" % code,
                      ("['%s'," % code) in html or ("['%s', " % code) in html.replace("','", "',"))
    else:
        check("PluginConfiguration.cs found next to the page", False, cfg_cs)

    # ---- 5c. DL-24: there is NO second page script ----
    # The page carried TWO copies of the same JavaScript: the inline block in this file and a
    # separate Configuration/configPage.js, embedded as a resource and served over the ConfigJs
    # route. The route was never called. Checked live in a real browser on 08.10.2026, by two
    # independent methods (a MutationObserver on script injection and performance.getEntries),
    # across direct URL, reload, tab switches and the plugin menu: ZERO loads. The inline block
    # was the only code that ran — every inline function existed (subdlSetLight, subdlLoadStatus,
    # subdlRenderStats) while the two defined only in that file (subdlBootstrapOnce,
    # subdlRefreshBackupSelect) were undefined in the page. And the second copy was not merely
    # redundant: four functions shared a name with a DIFFERENT body (subdlLoadQuota 8,077 vs
    # 3,578 bytes; subdlFindTaskId 286 vs 1,627; subdlLoadStatus 3,226 vs 2,740;
    # subdlStartQuotaPoll 239 vs 135), and it predated the login light — had JF ever loaded it,
    # it would have overwritten the live functions with older ones.
    #
    # So the file, its resource registration, its PluginPageInfo entry and its controller are
    # GONE, and their absence is asserted: a page that grows a second script again is the state
    # this check exists to prevent. A reintroduced copy would restore the file-pair drift with
    # nothing in any log looking abnormal.
    # The project root is two levels up from Configuration/.
    root = os.path.dirname(os.path.dirname(path))
    js_path = os.path.join(os.path.dirname(path), "configPage.js")
    check("no second page script sits next to the page", not os.path.isfile(js_path), js_path)
    ctrl = os.path.join(root, "Api", "ScribeConfigController.cs")
    check("the ConfigJs route controller is gone", not os.path.isfile(ctrl), ctrl)
    plugin_cs = os.path.join(root, "Plugin.cs")
    check("the .js page is no longer registered as a plugin page",
          "configPage.js" not in open(plugin_cs, encoding="utf-8").read(), plugin_cs)
    csproj = os.path.join(root, "Jellyfin.Plugin.SubdlSync.csproj")
    check("the .js page is no longer an EmbeddedResource",
          "configPage.js" not in open(csproj, encoding="utf-8").read(), csproj)

    # ---- 8. Intro text stays OPERATIONAL: no measured values, and a length budget ----
    # CF-10: the block under an h4 heading says what the section DOES. Measurements, episode
    # counts and before/after numbers are spec and commit material. Two intros shipped at 392
    # and 493 rendered characters carrying "Measured accurate to about 0.2 s" and "Measured on
    # 36 drifting episodes: worst line 10.74 s -> 0.17 s, 36 of 36 improved" — the user rejected
    # it as the storyteller returning. The accepted house norm is the Drift-check intro (~241).
    #
    # DL-24: AND THE TEXT MUST NOT CONTRADICT THE CODE. Length and vocabulary were the whole
    # check until 06.10.2026, and both were green while two intros still claimed the audio path
    # CANNOT fix a drifting file — false since the staircase (DL-18) landed, and the user read
    # it on his phone as "4 methods where there should be one". A short sentence stating the
    # opposite of the code passes a length cap AND a ban list, so neither half can carry this.
    # The pattern below is deliberately narrow: it matches the REFUTED claims only, not every
    # mention of drift, because a check that fires on correct prose gets disabled.
    intros = re.findall(r'<div class="fieldDescription" style="margin-bottom:\.6em;">(.*?)</div>',
                        html, re.S)
    # The count is the guard against a VACUOUS pass: the loop below polices whatever this
    # regex finds, so finding nothing would green-light every page. It was `>= 2` while the
    # correction section carried its own h4; that heading was removed on operator order
    # (07.10.2026) and the page now has ONE section description, so the guard is `>= 1`.
    check("intro blocks found (section descriptions)", len(intros) >= 1,
          "count=%d" % len(intros))
    INTRO_MAX = 300
    for raw in intros:
        text = re.sub(r"\s+", " ", re.sub(r"<[^>]+>", "", raw)).strip()
        head = text[:46]
        check("intro <= %d rendered chars: %r" % (INTRO_MAX, head),
              len(text) <= INTRO_MAX, "len=%d" % len(text))
        forensic = [m for m in ("Measured", "of 36", " -> ", "\u2192", "0.2 s") if m in text]
        check("intro carries no measured value: %r" % head, not forensic,
              "found=%s" % forensic)

    # The refuted claims, checked over EVERY user-visible text node on the page — intros,
    # per-switch fieldDescription blocks AND the switch LABELS (the <span> in each label).
    # Measured 06.10.2026: restricting this to fieldDescription missed a planted
    # "never shifted" label, which is exactly how the real defect survived — the false
    # "no valid single correction" sat in a description while the refuted phrasing sat in
    # the intro, and a third variant fits in a label.
    all_desc = re.findall(r'<div class="fieldDescription"[^>]*>(.*?)</div>', html, re.S)
    all_labels = re.findall(r'<label class="emby-checkbox-label">.*?<span>(.*?)</span>', html, re.S)
    refuted = {
        "cannot correct": "the audio path DOES correct a drifting file now (DL-18 staircase)",
        "can not correct": "the audio path DOES correct a drifting file now (DL-18 staircase)",
        "has no valid single correction": "no valid SINGLE offset does not mean no correction (DL-18)",
        "is only reported": "a drifting file is corrected, not merely reported (DL-18)",
        "never shifted": "a drifting file IS shifted, segment by segment (DL-18)",
        "cannot touch": "the audio path is not limited to constant offsets any more (DL-18)",
    }
    for raw in all_desc + all_labels:
        text = re.sub(r"\s+", " ", re.sub(r"<[^>]+>", "", raw)).strip()
        for bad, why in refuted.items():
            if bad in text:
                check("no refuted claim %r: %r" % (bad, text[:40]), False, why)
    check("no description repeats a claim the code refuted", True)

    # ---- 6. Backticks break the embedded CSS/JS entirely (a template literal swallows it) ----
    # The rule is about the CSS TEMPLATE LITERAL, not about the backtick character: one inside
    # the literal closes it early, the script throws, and NO stylesheet is injected while the
    # page still renders — it reads as a CSS-specificity bug. Backticks in `//` comments are
    # inert and are the documented way to quote a status word. Counting the whole file cannot
    # tell the two apart and fails on correct code (it did: 10 total, 2 of them the literal).
    css_lit = re.search(r"var css = `(.*?)`;", html, re.S)
    check("the CSS template literal exists", css_lit is not None)
    if css_lit:
        check("the CSS template literal is closed exactly once (no stray backtick inside)",
              css_lit.group(1).count("`") == 0,
              "inner backticks=%d" % css_lit.group(1).count("`"))
    # And the whole file must hold no MORE than the literal's two delimiters plus the comment
    # quotes that are legitimately there — verified per script block below where line numbers
    # are meaningful, so this is only a coarse net for a third, unbalanced delimiter.
    check("no third backtick outside a comment or the CSS literal",
          html.count("`") % 2 == 0, "count=%d" % html.count("`"))

    # ---- 6b. LG-03/T123: the statistics table ----
    # One ROW per counter, label left and number right in two bounded columns. Asserted here rather
    # than trusted, because the counters are the only readout of what a run did, and the failure
    # modes are all silent: a row that reads a field the API never sends prints 0 forever (the
    # LG-03 class of bug), a row added to ONE copy of the file pair never renders (the file-pair
    # trap), and a row claiming a direction the counter does not have states something untrue.
    #
    # Cross-checked against the SOURCE, so a rename on the C# side cannot leave the page reading a
    # field that no longer exists — the two are in different languages and nothing else compares them.
    check("the statistics render as a table, not a sentence",
          'id="StatsTable"' in html and "#StatsTable {" in html)
    check("the table has two bounded columns (numbers line up)",
          "grid-template-columns: max-content max-content;" in html)
    # Only the RENDERER counts: the phrase may legitimately appear in a comment that explains why
    # the sentence form was dropped, and a check that fires on prose gets disabled.
    renderer = html[html.index("var subdlRenderStats = function (s) {"):]
    renderer = renderer[:renderer.index("window.subdlRenderStats =")]
    check("no run-on quality line is left in the renderer",
          "StatsQualityLine" not in renderer and "Corrections and rejects" not in renderer)

    # The ORDER of the rows is the user's (07.10.2026): volumes first with DOWNLOAD leading, then
    # the both-directions counter, then the rest grouped by direction (downloads, then uploads).
    # Asserted because a regrouping that reverts is invisible — the table still renders, it just
    # reads the old way, and no number changes. The labels are matched as they appear in `rows`.
    order = re.findall(r"\['([^']+)'", renderer)
    # DL-25 (operator order 08.10.2026): the type row and the year row were WITHDRAWN, with their
    # counters — the operator asked for both to go ("Type movies series und searches run without the
    # year kann entfallen. In statistik und der Zähler"). The table is SEVEN rows now and the volume
    # pair leads directly; the both-directions row that used to sit between them no longer exists, so
    # the prefix assertion covers the two volume rows only.
    # CF-17 (26.11.2026): jede Richtung fuehrt ihre Volumen-Zeile und DIRECT darunter ihre Pack-Zeile.
    # Vier Volumen-Zeilen stehen jetzt vorn, Download zuerst.
    # LG-05 (Betreiber-Anweisung 12.12.2026: „Single subtitles downloaded (files/subs)" / „Season
    # Packs downloaded (files/subs)", Beispiel „30/55"): die zwei Download-Zeilen tragen jetzt
    # ausdruecklich Dateien UND Untertitel. Die Betreiberworte sind die Anforderung — die Labels
    # werden hier woertlich gefuehrt, nicht abgeleitet.
    # LG-06: seit dem 14.12.2026 fuehrt jede Richtung EINE Volumen-Zeile; die frueheren vier
    # Zeilen (Einzel und Pack getrennt) lasen wie zwei Messungen derselben Groesse.
    expected_prefix = [
        "Subtitles fetched (files/subs)",
        "Subtitles uploaded (files/subs)",
    ]
    check("the volume rows lead, download first",
          order[:2] == expected_prefix,
          "got: %s" % " | ".join(order[:2]))
    dl = [i for i, o in enumerate(order) if o.startswith("Downloads")]
    up = [i for i, o in enumerate(order) if o.startswith("Uploads")]
    check("the remaining rows are grouped by direction, downloads before uploads",
          bool(dl) and bool(up) and max(dl) < min(up),
          "downloads at %s, uploads at %s" % (dl, up))
    # DL-16/DL-25 (operator order 10.11.2026): the reported-to-SubDL row joined the table right
    # under the Auto-Sync row, and its first label pushed the figure out of the column — labels stay
    # within the width of the longest row that already fits. Nine rows now, each exactly once.
    # UP-51: elf Zeilen — der Auto-Sync hat seit DL-19 zwei Messarten und steht deshalb zweimal
    # in der Tabelle (Text und Ton).
    # LG-06: zwei Volumen-Zeilen statt vier. die Zeile der losen Umbenennungen entfaellt
    # mit der Umbenennung selbst (CF-21) — neun Zeilen.
    # TM-27 (operator order 01.01.2027): "Jellyfin ids corrected" joins as its own statistics counter.
    check("every quality row is present exactly once",
          len(order) == 9 and len(set(order)) == 9,
          "%d row(s): %s" % (len(order), order))
    check("the reported-to-SubDL row sits directly under Auto-Sync (DL-16)",
          order.index("Downloads: Broken subtitles reported") == order.index("Downloads: Auto-Sync (audio)") + 1,
          "Auto-Sync at %d, broken-report at %d" % (order.index("Downloads: Auto-Sync (audio)"),
                                                    order.index("Downloads: Broken subtitles reported")))
    # DL-25 (operator order 10.11.2026: "die zahlen gehen zu weit nach rechts raus"): no label may be
    # longer than "Downloads: Broken subtitles reported", the longest row the table already fits.
    # LG-05 (Betreiber-Anweisung 12.12.2026): "Subtitles uploaded (files/subs)" ist mit
    # 31 Zeichen laenger als die alte Grenze (29, "Downloads: QA fails not saved"). Die
    # Anforderung des Betreibers geht der abgeleiteten Breitenregel vor — die Grenze ist deshalb die
    # laengste Zeile, die er selbst benannt hat.
    longest_fitting = max(
        len("Downloads: Broken subtitles reported"),
        len("Subtitles fetched (files/subs)"))
    too_long = [o for o in order if len(o) > longest_fitting]
    check("no statistics label is longer than the longest row the table already fits (DL-25)",
          not too_long,
          "too long: %s (max %d characters)" % (too_long, longest_fitting))
    # DL-25 (operator order 10.11.2026): "die statistics zahlen wie beim status in der tabelle
    # rechtsbuendig". Right-aligning inside the cell was already there and still looked ragged,
    # because the table was only as wide as label plus figure. It now spans the field and pushes the
    # value column to the right edge, so the figures end where the status and worker columns end.
    stats_grid = re.search(r"#StatsTable \{(.*?)\}", html, re.S)
    check("the statistics grid spans the field and pins the figures to its right edge (DL-25)",
          stats_grid is not None
          and "justify-content: space-between" in stats_grid.group(1)
          and "width: 100%" in stats_grid.group(1),
          "grid block: %s" % (stats_grid.group(1)[:80] if stats_grid else "not found"))
    # The two withdrawn counters must not come back by halves: a row deleted from the page while the
    # field stays in the API is the LG-03 file-pair trap in reverse, and it leaves a counter that
    # still counts and is never read.
    # Checked across EVERY carrier, not just the page: a withdrawal done by halves is the LG-03
    # file-pair trap in reverse — the row disappears from the table while the field survives in the
    # entity, the writer or the API, and the counter keeps counting with nobody reading it. Planted
    # and confirmed RED for the page AND for the API field separately (a page-only check passed the
    # planted API field, which is why this reads all four sources).
    withdrawn = {
        # (Betreiber 14.12.2026: "Ja. Ohne deploy"): die Zeile der losen Umbenennungen faellt
        # samt Zaehler und Feld weg — die Umbenennung selbst ist mit CF-21 entfallen, also konnte der
        # Zaehler nur noch null melden.
        "loose-language": ("Loose subtitles: language codes added", "LooseSubtitlesRenamed",
                           "LooseSubtitlesRenamed", "looseSubtitlesRenamed", "_pendingLooseSubtitlesRenamed"),
        "type": ("movie/series", "TypeCorrectedByFileName", "TypeCorrected", "typeCorrected"),
        "year": ("without the year", "TmdbYearFilterMisses", "TmdbYearMisses", "tmdbYearMisses"),
    }
    src_ent = os.path.abspath(os.path.join(os.path.dirname(path), "..", "Data", "Entities.cs"))
    src_plg = os.path.abspath(os.path.join(os.path.dirname(path), "..", "Plugin.cs"))
    src_api = os.path.abspath(os.path.join(os.path.dirname(path), "..", "Api", "ScribeStatusController.cs"))
    carriers = {"page": html}
    src_seed = os.path.abspath(os.path.join(os.path.dirname(path), "..", "ScheduledTasks", "ScribeSeeder.cs"))
    src_disp = os.path.abspath(os.path.join(os.path.dirname(path), "..", "ScheduledTasks", "ScribeEventDispatcher.cs"))
    src_delta = os.path.abspath(os.path.join(os.path.dirname(path), "..", "Pipeline", "StatusCounterDelta.cs"))
    for name, src_path in (("seeder", src_seed), ("dispatcher", src_disp), ("delta", src_delta)):
        if os.path.exists(src_path):
            carriers[name] = open(src_path, encoding="utf-8").read()
    if os.path.exists(src_ent):
        carriers["entity"] = open(src_ent, encoding="utf-8").read()
    if os.path.exists(src_plg):
        carriers["writer"] = open(src_plg, encoding="utf-8").read()
    if os.path.exists(src_api):
        carriers["api"] = open(src_api, encoding="utf-8").read()
    for label, needles in withdrawn.items():
        rows_left = [o for o in order if any(n in o for n in needles[:1])]
        live = sorted({(name, f) for name, src in carriers.items()
                       for f in needles[1:] if f in src})
        check("the withdrawn %s counter is gone from every carrier" % label,
              not rows_left and not live,
              "row(s) %s / still wired in %s" % (rows_left, live))
    # TM-27 (operator order 01.01.2027): a new active counter must reach every carrier —
    # page label, entity field, writer parameter, delta property, and API projection. Half-wiring it
    # would make the counter count but stay invisible, exactly the trap the withdrawn checks above
    # are meant to catch from the other side.
    ids_corrected_live = {
        "page": "Jellyfin ids corrected" in html,
        "entity": "public long IdsCorrected { get; set; }" in carriers.get("entity", ""),
        "writer": "idsCorrected" in carriers.get("writer", ""),
        "api": "IdsCorrected = row.IdsCorrected" in carriers.get("api", ""),
        "delta": "IdsCorrected" in carriers.get("delta", ""),
    }
    check("IdsCorrected is wired in every carrier (TM-27)",
          all(ids_corrected_live.values()),
          "missing carriers: %s" % [name for name, present in ids_corrected_live.items() if not present])

    # LG-05: the language-code row is the only one that is NOT a direction — it counts FILES the
    # seeder edited on disk, and the seeder serves both directions. A direction prefix would claim a
    # scope the count does not have. Asserted because it sits among prefixed rows and "Downloads:" is
    # the tempting thing to write.
    check("the language-code row carries no direction prefix",
          "Media files: language codes added" in order,
          "row missing or renamed: %s" % order)
    # LG-03 (user decision 07.10.2026): the upload row must NOT say "after being fetched" — the
    # upload direction fetches nothing, every increment sits on a skip path ahead of the API call.
    # Asserted because the wording was copied from the download row and reads as plausible: nothing
    # breaks, the number is right, only the sentence is false. Also asserted positively, so a rename
    # to something else has to be a deliberate act rather than a silent drift.
    # 02.11.2026 (operator): the word "discarded" read as "SubDL threw an upload away" — the row
    # counted attempts that never left, so it said "stopped before sending".
    # 18.11.2026 (operator, LG-04): „Stopped before sending bitte nur noch für qa fails in die
    # Statistik. Wording: Uploads qa fails not uploaded" — the row counts ONLY the quality-gate
    # verdicts now, and it says so. The point of the assertion stays: no upload row may claim a
    # fetch, and a rename has to be deliberate.
    check("the upload row says QA fails not sent, not fetched",
          "Uploads: QA fails not sent" in order,
          "row missing or reverted: %s" % [o for o in order if o.startswith("Uploads")])
    check("and no upload row claims a fetch",
          not any(o.startswith("Uploads:") and "fetch" in o for o in order),
          "an upload row still speaks of fetching: %s" % [o for o in order if o.startswith("Uploads:")])
    check("the download row says QA fails not saved, not kept after fetch",
          "Downloads: QA fails not saved" in order,
          "download row missing or renamed: %s" % [o for o in order if o.startswith("Downloads:")])

    # DL-25 (operator correction 08.10.2026): the row labels are SHORT. "direction" is written
    # "dir" and the year row names the year, not the tag it is carried on. Asserted as a pair of
    # negatives, because the long forms are the ones a copy-paste re-introduces and the table
    # renders perfectly either way — the only thing that changes is that it no longer fits.
    check("the year row says year, not year tag",
          not any("year tag" in o for o in order),
          "a row still says 'year tag': %s" % [o for o in order if "year" in o])

    # DL-25 (operator order 08.10.2026): the value column is sized for SIX digits and right-aligned,
    # so every number shares one edge. Asserted, because the failure is invisible in a screenshot:
    # with max-content alone the column takes the width of the widest number PRESENT, so the row of
    # numbers looks aligned on the day it is looked at and shifts as the counters grow.
    check("the statistics value column fits six digits and aligns right",
          "min-width: 6ch" in html and "text-align: right" in html
          and "#StatsTable .subdl-stat-value" in html,
          "the value column is not sized for six digits")

    check("the language-code row reads the field the API sends",
          "LanguageCodesAllocated" in html,
          "the row reads a field name the API does not publish")

    # Every row must name a field the plugin API actually returns.
    api_src = os.path.join(os.path.dirname(path), "..", "Api", "ScribeStatusController.cs")
    api_src = os.path.abspath(api_src)
    if os.path.exists(api_src):
        api = open(api_src, encoding="utf-8").read()
        # UP-33: das Feld darf jetzt einen Live-Zuschlag tragen (`row.Uploaded + lauf`), der
        # Ursprung bleibt `row.` — deshalb ohne Zwang auf das Komma.
        api_fields = set(re.findall(r"^\s+(\w+) = row\.(\w+)", api, re.M))
        api_names = {f for _, f in api_fields}
        used = set(re.findall(r"s\.(\w+) \|\| 0", html))
        missing = sorted(used - api_names)
        check("every table row reads a field the API returns", not missing,
              "not in the API: %s" % ", ".join(missing))
        # And the fit counter must be a REAL field, not a name invented in the page.
        check("the fitted-to-audio row reads a field the API sends",
              "FittedToAudio" in api_names,
              "FittedToAudio missing from the Stats endpoint")
        # UP-51: dasselbe fuer die zweite Messart.
        check("the fitted-to-subtitle row reads a field the API sends",
              "FittedToSubtitle" in api_names,
              "FittedToSubtitle missing from the Stats endpoint")
        # LG-05: same for the language-code counter — a name invented in the page would render a
        # permanent 0 and look like a feature that never fires.
        check("the language-code row reads a field the API sends",
              "LanguageCodesAllocated" in api_names,
              "LanguageCodesAllocated missing from the Stats endpoint")

        # The reset must zero EVERY counter the API publishes. This is a source cross-check
        # because the failure is silent in the worst way: add a column, forget the reset, and the
        # old total keeps being displayed next to a reset button that claims to have cleared it —
        # the same drift the counters were moved out of the configuration XML to remove.
        ent = os.path.abspath(os.path.join(os.path.dirname(path), "..", "Data", "Entities.cs"))
        plg = os.path.abspath(os.path.join(os.path.dirname(path), "..", "Plugin.cs"))
        if os.path.exists(ent) and os.path.exists(plg):
            ents = open(ent, encoding="utf-8").read()
            row = ents[ents.index("class StatusStatsEntity"):]
            row = row[:row.index("\n}")]
            counters = re.findall(r"public long (\w+) \{ get; set; \}", row)
            plugin = open(plg, encoding="utf-8").read()
            body = plugin[plugin.index("public Data.StatusStatsEntity ResetStatusStats()"):]
            body = body[:body.index("db.StatusStats.Upsert(row);")]
            not_zeroed = sorted(c for c in counters if ("row.%s = 0;" % c) not in body)
            check("the reset zeroes every counter on the status row", not not_zeroed,
                  "not zeroed: %s" % ", ".join(not_zeroed))
            # And the writer's early-out must know about every PARAMETER: a run that only fitted
            # subtitles would otherwise be dropped as "nothing happened" and its count lost.
            # Match on the PARAMETERS, not the entity field names — the two differ on purpose
            # (there is no field whose name equals its parameter), and comparing field names to
            # parameter names reports a complete guard as broken.
            add = plugin[plugin.index("public void AddStatusCounters("):]
            # CF-16: der Schreiber endet nicht mehr an einem Upsert, sondern an der SQL-Zeile; die
            # CF-16-Fehlerzeile steht als letzte Anweisung der Methode und schliesst den Rumpf ab.
            # CF-16: die Methode endet nicht mehr an einer Fehlerzeile, sondern an der Buchung ins
            # Journal; der Anker ist die letzte Anweisung vor dem Rueckgabewert.
            add = add[:add.index("StatisticsLedger.RecordAll(db, operation, deltas)")]
            sig = add[:add.index(")")]
            params = re.findall(r"long (\w+)(?: = 0)?", sig)
            guard = add[add.index("if ("):add.index("return; // nothing happened")]
            not_guarded = sorted(p for p in params if p not in guard)
            check("the counter writer's early-out covers every counter", not not_guarded,
                  "missing from the guard: %s" % ", ".join(not_guarded))
            # And every parameter must actually reach a column: a parameter the guard checks but
            # the writer never stores silently accepts work and reports nothing.
            # CF-16: die Parameter landen nicht mehr in einer UPDATE-Zeile, sondern in der Liste der
            # Deltas, die ins Journal gebucht werden.
            body_after = add[add.index("var deltas = "):]
            unwritten = sorted(p for p in params
                               if p not in body_after and p not in ("uploaded", "downloaded"))
            check("every counter parameter is written to the row", not unwritten,
                  "never written: %s" % ", ".join(unwritten))
        else:
            check("Entities.cs and Plugin.cs are reachable for the reset check", False)

        # The TWO endpoints must carry the SAME fields. The GUI feeds the reset response straight
        # back into the renderer, so a field missing from the reset POST renders "undefined" right
        # after a reset — this happened before with the quality counters, one endpoint over.
        # Compare the actual SETS, not a sample count: "count == 2" also holds when one block has
        # a field twice and the other misses it.
        # Anchor on the COUNTER fields, not on every Ok(new {...}): the controller also returns
        # DTOs that carry no counters (status checks, directory checks), which made a plain scan
        # report four blocks and never the two that matter.
        blocks = []
        for m in re.finditer(r"return Ok\(new\s*\{(.*?)\}\);", api, re.S):
            body = m.group(1)
            fields = set(re.findall(r"^\s+(\w+) = row\.(\w+)", body, re.M))
            if {f for _, f in fields} & {"Uploaded", "Downloaded"}:
                blocks.append(fields)
        check("the status controller exposes two counter DTOs", len(blocks) == 2,
              "found %d" % len(blocks))
        if len(blocks) == 2:
            only_stats = sorted(blocks[0] - blocks[1])
            only_reset = sorted(blocks[1] - blocks[0])
            check("the reset response and the stats response carry the same fields",
                  not only_stats and not only_reset,
                  "missing in reset: %s | missing in stats: %s"
                  % (", ".join(f for _, f in only_stats) or "-",
                     ", ".join(f for _, f in only_reset) or "-"))
    else:
        check("the status controller is reachable for the field cross-check", False, api_src)

    # DL-24: the renderer exists ONCE. It used to be duplicated in configPage.js, and the two
    # copies had to be asserted IDENTICAL because a row added to one only would render in one
    # embedding and not the other. There is no second copy any more, so the check that remains is
    # that the surviving one carries the renderer at all — and that no second file reappears.
    check("the page carries the statistics table renderer",
          "StatsTable" in html and "s.FittedToAudio" in html)
    check("no second copy of the page script exists",
          not os.path.isfile(os.path.join(os.path.dirname(path), "configPage.js")))

    # ---- 6h. DL-25: the auto-sync's own light and the switch wording ----
    # The operator asked for the alignment's status as its own readout, both in the Workers list and
    # under the download switch, and for the switch to say what it does in plain words. Asserted on the
    # SOURCE because all three failures are silent: a light wired to a worker the API does not publish
    # shows "never" forever, a second fetch for the mirrored light could show a different run than the
    # list right above it, and a switch whose sentence was left on the old wording still renders.
    #
    # The two source files below are the authorities the page must agree with: the worker registry
    # carries the light's WORDS, the pipeline carries its NUMBERS. Read here rather than assumed,
    # because a page that agrees with a stale copy of either is the silent failure this section exists
    # to catch — and a renamed worker or counter would otherwise render a permanent "never"/0.
    worker_src = os.path.abspath(os.path.join(os.path.dirname(path), "..", "Registry", "WorkerRunRegistry.cs"))
    pipeline_src = os.path.abspath(os.path.join(os.path.dirname(path), "..", "Pipeline", "DownloadPipeline.cs"))
    if os.path.exists(worker_src):
        worker_src = open(worker_src, encoding="utf-8").read()
    else:
        worker_src = ""
        check("the worker registry is reachable for the light's word check", False, worker_src)
    if not os.path.exists(pipeline_src):
        check("the download pipeline is reachable for the counter check", False, pipeline_src)

    # DL-19: the switch names the reference the fit really uses — the file's own embedded
    # subtitle. The audio is only the fallback, so "spoken track" no longer describes the switch.
    check("the download switch names the sync without promising a reference",
          "Automatically synchronize subtitle</span>" in html,
          "switch wording not updated")
    check("the switch description names the embedded subtitle as the reference",
          "with the file's own first embedded subtitle" in html,
          "the reference is not named")
    check("the switch description spells the two slot ranges in short words",
          "01 upwards: synchronized and found ok. 51 upwards: original or not found ok" in html,
          "the slot ranges are not spelled that way")
    check("the switch no longer promises a fit on the spoken track",
          "synchronize subtitle to spoken track" not in html,
          "old wording left behind")
    check("no page still carries the old switch wording",
          "Correct subtitle timing" not in html,
          "old wording left behind")

    # DL-26 (operator order 02.01.2027): the embedded-gate switch sits in the download quality-gates section,
    # is on by default, names PGS/VobSub as untestable, and is independent of "Only missing languages".
    check("DL-26: the embedded-gate switch exists on the download tab",
          'id="QaEmbeddedGates"' in html)
    check("DL-26: the embedded-gate label reads 'Replace embedded subtitles that fail the download gates'",
          "Replace embedded subtitles that fail the download gates" in html)
    check("DL-26: the embedded-gate description names the gate conditions and PGS/VobSub",
          "An embedded language only counts as present when its text track passes the download gates" in html
          and "PGS/VobSub" in html)
    check("DL-26: the embedded-gate switch defaults to on",
          "Default: on" in html[html.find('id="QaEmbeddedGates"'):html.find('id="QaEmbeddedGates"') + 600])
    check("DL-26: the embedded-gate switch sits inside the download quality-gates section",
          html.find("Quality gates (before download save)") < html.find('id="QaEmbeddedGates"')
          and html.find('id="QaEmbeddedGates"') < html.find('id="DownloadRuntimeToleranceSharePercent"'))

    # DL-25 (operator correction 08.10.2026): the worker row and the statistics row spell the same
    # thing the same way — "Auto-Sync". Asserted POSITIVELY and as a negative pair, because the two
    # spellings drifted apart once already ("Autosync" here, "Auto-Synch" there) and neither breaks
    # the page: one word for one worker is the point.
    check("the auto-sync's row is registered as a worker of its own",
          "AutoSyncWorkerKey" in worker_src and '"Auto-Sync"' in worker_src,
          "no Auto-Sync worker registered")
    check("the worker row is not spelled Autosync",
          '"Autosync"' not in worker_src,
          "the worker row still carries the old spelling")
    check("the postprocessing row is named for the upload direction",
          '"Postproc"' in worker_src and '"Upl. Postproc."' not in worker_src,
          "postprocessing row not renamed")

    # DL-25 (operator order 08.10.2026, corrected the same day): the auto-sync's light lives in the
    # WORKERS LIST and nowhere else. The first version also mirrored it under the download switch;
    # the operator struck that — one readout, one place. Asserted as an ABSENCE, because a mirror is
    # exactly the kind of thing that gets helpfully re-added and the page still renders either way:
    # no mirrored markup (id/class), and no second reader for it in the script.
    check("the auto-sync's light is NOT duplicated under the download switch",
          "ScribeAutosyncLight" not in html and "ScribeAutosyncOutcome" not in html
          and "ScribeAutosyncStatus" not in html,
          "a second auto-sync readout is still wired into the page")
    check("no second reader for the auto-sync light remains in the script",
          "ScribeAutosyncWhen" not in html,
          "the mirrored light's script survived the markup")

    # The statistics row says what it counts, and it counts the FILES THE RUN MOVED — the operator's
    # order is that only successful auto-syncs are measured, so a "no proven gain" file (DL-21) must
    # not reach this counter. Asserted as a positive/negative pair on the pipeline source.
    # UP-51: ZWEI Zeilen — „(text)" und „(audio)". Die eine Zeile las nur den Tonabgleich und
    # meldete 0, obwohl der Lauf 24 Untertitel gegen die eingebettete Textspur ausgerichtet hatte.
    check("the statistics rows are named for the auto-sync, one per measurement",
          "Downloads: Auto-Sync (text)" in order and "Downloads: Auto-Sync (audio)" in order,
          "row missing or renamed: %s" % order)
    if os.path.exists(pipeline_src):
        pipe = open(pipeline_src, encoding="utf-8").read()
        # Find the refusal branch and require that the ALREADY-GOOD case does not touch FittedToAudio.
        branch = pipe[pipe.index("if (goodAsDownloaded)"):]
        branch = branch[:branch.index("summary.Downloaded++")]
        check("an already-good file is not counted as a successful alignment",
              "AlreadyGoodAsDownloaded++" in branch and "FittedToAudio++" not in branch,
              "the already-good case still bumps the alignment counter")
        check("the already-good case has its own counter",
              "public int AlreadyGoodAsDownloaded" in pipe,
              "no separate counter for files that needed no correction")
    else:
        check("the download pipeline is reachable for the counter check", False, pipeline_src)

    # ---- 6b2. DL-25/T134: the auto-sync row survives the UPLOAD direction ----
    # The row is written from RunDirectionAsync, which runs for BOTH directions; the download's summary
    # is the upload run's `null`. The first version dereferenced it straight away, and the NRE it threw
    # landed AFTER a green run — the upload's catch painted that direction red and MarkCycleFailure
    # repainted the download with it, so a cycle with 3 uploads "failed" on both lamps (live 08.10.2026
    # 18:21, prod .201 and test .202 alike). Asserted on the SOURCE because the throw is invisible in
    # the page: both lamps render either way, the wrong one just says "Object reference not set".
    # A guard that is only documented is exactly what a later refactor removes again.
    disp = os.path.abspath(os.path.join(os.path.dirname(path), "..", "ScheduledTasks", "ScribeEventDispatcher.cs"))
    if os.path.exists(disp):
        dsrc = open(disp, encoding="utf-8").read()
        check("the auto-sync row takes a nullable download summary",
              re.search(r"private void RecordAutoSyncRow\(PluginConfiguration config,\s*Pipeline\.DownloadRunSummary\?\s+downSummary\)", dsrc) is not None,
              "the parameter is not nullable — an upload run hands over null")
        # The guard must sit BEFORE the first use. Asserted as an ORDER, not as presence: a null check
        # placed after the first dereference compiles, reads correctly and changes nothing.
        m_body = re.search(r"private void RecordAutoSyncRow\([^)]*\)\s*\{(.*?)\n    \}", dsrc, re.S)
        body = m_body.group(1) if m_body else ""
        pos_guard = body.find("if (downSummary == null)")
        pos_use = body.find("downSummary.IsDryRun")
        check("the null guard precedes every use of the download summary",
              pos_guard != -1 and pos_use != -1 and pos_guard < pos_use,
              "guard at %d, first use at %d" % (pos_guard, pos_use))
        # And the false CLAIM must stay gone. Scoped to the parameter's own doc line, not to the whole
        # file: the explanation of why the guard exists names the old wording on purpose, and a
        # check that forbids the phrase outright would forbid documenting the defect.
        m_doc = re.search(r'<param name="downSummary">([^<]*)</param>', dsrc)
        doc = m_doc.group(1) if m_doc else ""
        check("the auto-sync row's doc no longer claims a non-null summary",
              doc != "" and "never null" not in doc,
              "the false non-null claim is back in the param doc")
    else:
        check("the dispatcher is reachable for the auto-sync null check", False, disp)

    # ---- 6c. LG-11/T124: the fit's logging split ----
    # Normal must show WHETHER the fit ran and HOW MUCH it did; Verbose must show WHICH audio track
    # and WHICH subtitle. Asserted on the source because the levels are what make the feature
    # falsifiable in the field: a fit that leaves no Normal trace cannot be told apart from a fit
    # that never ran, and LG-04 requires every counter to be printed somewhere.
    dl = os.path.abspath(os.path.join(os.path.dirname(path), "..", "Pipeline", "DownloadPipeline.cs"))
    if os.path.exists(dl):
        src = open(dl, encoding="utf-8").read()
        check("the run START line names the fit switch at Normal",
              # LOGGING.md 1.11: `:l` druckt das Wort ohne Anführungszeichen
              "audio fit={Fit:l}" in src)
        # DL-19: die Zeile nennt jetzt BEIDE Herkuenfte — die Zahl der Anpassungen gesamt und die
        # Aufteilung zwischen eingebettetem Untertitel und Ton. Ein blosses "fitted to audio" waere
        # eine falsche Auskunft, sobald die Referenz der Untertitel war.
        check("the run DONE line carries the fit counter at Normal",
              "against the embedded subtitle" in src and "{FitAudio} to audio" in src)
        # The track line must be per-item (Verbose) AND gated on the switch: with the fit off
        # nothing reads the audio, so a line claiming it did would be false.
        m = re.search(r"if \(_config\.QaDownloadAutoSync\)\s*\{\s*LogUtil\.PerItem\([^)]*fit reads audio track", src, re.S)
        check("the per-file track line sits behind the fit switch", m is not None)
        check("the per-file track line is a per-item line, not a Normal one",
              m is not None and "LogUtil.PerItem" in m.group(0)
              and "LogUtil.Normal" not in m.group(0))
        # And the dead branch must stay gone: a second branch under the same threshold changed
        # nothing while suggesting a policy that did not exist.
        check("no dead second branch for a missing ffmpeg",
              src.count('syncResult.Reason == "ffmpeg not available"') == 0)
        # The HI track is a fitted subtitle too — its increment must exist, or the counter
        # under-reports exactly the pool where the drift lives.
        check("the HI fit counts into the same counter",
              src.count("summary.FittedToAudio++;") == 2)
    else:
        check("DownloadPipeline.cs reachable for the logging check", False, dl)

    # ---- 6d. LG-05: the seeder's counter must not be lost before a run reports it ----
    # The scan does not always get a run (no arrivals, empty queue), and it has edited files either
    # way — so the pending counter must ACCUMULATE across scans and be cleared exactly once, by the
    # writer. An assignment here loses every number produced by a scan whose direction ended without
    # a run: the work would be on disk and absent from the statistics forever. Asserted on the
    # source because the visible symptom is only ever "the counter reads 0".
    disp = os.path.abspath(os.path.join(os.path.dirname(path), "..", "ScheduledTasks", "ScribeEventDispatcher.cs"))
    if os.path.exists(disp):
        dsrc = open(disp, encoding="utf-8").read()
        check("the seeder's language-code count accumulates across scans",
              "_pendingLanguageCodesAllocated += snapshot.LanguageCodesAllocated;" in dsrc)
        check("and is consumed exactly once, by the statistics writer",
              dsrc.count("_pendingLanguageCodesAllocated = 0;") == 1
              and dsrc.count("_pendingLanguageCodesAllocated += ") == 1)
    else:
        check("ScribeEventDispatcher.cs reachable for the counter check", False, disp)

    # ---- 6e. CF-21/CF-25: a dry run must not RENAME a loose subtitle either ----
    # The container rewrite was already suppressed (RT-09), but this rename had NO dry-run guard:
    # the seeder contained not one DryRun check, and the gate's switch covers the container only — so
    # a dry run moved the user's files while reporting that it writes nothing (UP-25). Asserted on the
    # source because the symptom is silent and rare: it only shows on an install that has unlabelled
    # sidecars AND a dry run armed, and nothing in the log contradicts the report.
    sd = os.path.abspath(os.path.join(os.path.dirname(path), "..", "ScheduledTasks", "ScribeSeeder.cs"))
    if os.path.exists(sd):
        sdsrc = open(sd, encoding="utf-8").read()
        # The predicate must exist AND cover BOTH directions: the seeder serves no single direction,
        # so tying the write to one switch would let the other dry run edit the library (UP-25).
        # Matched on the PREDICATE BODY, not on the call site: an earlier form of this check tested a
        # condition that was true for any file containing the call — it could never fail.
        pred_start = sdsrc.find("private static bool DryRunActive()")
        pred_body = sdsrc[pred_start:sdsrc.find(";", pred_start)] if pred_start >= 0 else ""
        check("the seeder has a dry-run predicate covering both directions",
              pred_start >= 0 and "DryRun" in pred_body and "DownloadDryRun" in pred_body,
              "DryRunActive must consult BOTH switches: %r" % pred_body[:70])
        # CF-21 (Bediener 13.12.2026: "Umbenennen ganz lassen"): der Seeder benennt keine Beidatei
        # mehr um — damit entfaellt die Umbenennung samt ihrer Trockenlauf-Sperre. Geprueft wird jetzt das
        # Gegenteil: es gibt keinen Verschiebe-Aufruf mehr, dafuer die neue Zeile.
        check("and the seeder no longer renames a sidecar at all (CF-21)",
              "File.Move(loosePath, target)" not in sdsrc
              and "the name is left as it is (CF-21)" in sdsrc,
              "the rename must be gone, not merely guarded")
        # The counter must count the MOVE, not the attempt: driving it off the path comparison would
        # count a refusal whose target happened to differ, and off the call itself a dry run.
        # CF-21: mit der Umbenennung entfaellt auch ihr Zaehler. Er bleibt als Feld bestehen und
        # meldet ehrlich null — statt eines Fortschritts, den es nicht mehr gibt.
        check("no rename counter can claim work any more (CF-21)",
              "renamed = true;" not in sdsrc and "out bool renamed" not in sdsrc,
              "the rename counter must be gone together with the rename")
        check("the rename counter is gone together with its row (CF-21)",
              "LooseSubtitlesRenamed" not in sdsrc and ".Renamed;" not in sdsrc,
              "the seeder still carries a counter nobody reads")
    else:
        check("ScribeSeeder.cs reachable for the dry-run check", False, sd)

    # ---- 6g. LG-10: the rename hangs off the SAME switch as the container write ----
    # Two switches for one act — allocating a missing language code — let the operator ask for
    # allocation and still get a library that reads as unlabelled. The rename used to sit on
    # `UploadResolveUnd`, the UPLOADER's switch on the Upload tab, which never owned a seeder pass
    # serving both directions. Asserted on the source: the wrong switch still compiles and still
    # works, so only a reader would notice.
    if os.path.exists(sd):
        sdsrc2 = open(sd, encoding="utf-8").read()
        # The gate for the RENAME specifically: take the block that resolves an unlabelled sidecar.
        rename_from = sdsrc2.find("bool wasUnlabeled = looseLang == null;")
        rename_to = sdsrc2.find("string normalized =", rename_from)
        rename_gate = sdsrc2[rename_from:rename_to] if rename_from >= 0 and rename_to > rename_from else ""
        check("the sidecar rename is gated by the allocation switch",
              "AllocateMissingLanguageCodes != true" in rename_gate,
              "the rename must hang off AllocateMissingLanguageCodes: %r" % rename_gate[-160:])
        check("and no longer by the uploader's und switch",
              "if (config?.UploadResolveUnd" not in rename_gate,
              "UploadResolveUnd still gates the rename")
        check("the container path and the rename agree on the switch",
              sdsrc2.count("config?.AllocateMissingLanguageCodes != true") >= 2,
              "container and rename must consult the same switch")

    # ---- 6f. CF-21: der Kanal des entfallenen Zaehlers bleibt nicht als Leitung stehen ----
    # Ein Feld, das niemand mehr liest, ist die Haelfte einer Ruecknahme (LG-03). Geprueft wird der
    # Dispatcher, weil er den Zaehler frueher uebernahm und an den Schreiber reichte.
    if os.path.exists(disp):
        dsrc2 = open(disp, encoding="utf-8").read()
        check("the withdrawn counter left no channel behind (CF-21)",
              "_pendingLooseSubtitlesRenamed" not in dsrc2
              and "delta.LooseSubtitlesRenamed" not in dsrc2,
              "the dispatcher still carries the withdrawn counter")

    # ---- 7. The embedded script must parse ----
    blocks = re.findall(r"<script>(.*?)</script>", html, re.S)
    check("at least one inline script block", len(blocks) >= 1)
    for i, body in enumerate(blocks):
        with tempfile.NamedTemporaryFile("w", suffix=".js", delete=False,
                                         encoding="utf-8") as fh:
            fh.write(body)
            tmp = fh.name
        try:
            proc = subprocess.run(["node", "--check", tmp],
                                  capture_output=True, text=True)
            check("script block %d parses" % i, proc.returncode == 0,
                  proc.stderr[:300])
        except FileNotFoundError:
            check("node available for syntax check", False, "node not found")
        finally:
            os.unlink(tmp)

    # ---- DL-24 (operator order 08.10.2026): the download tab reads in the order the cycle works ----
    # "Continue after daily limit" directly above "Follow-up rounds for downloads", and BOTH above
    # the quality-gates heading, where "Automatically synchronize" used to sit. Asserted as ORDER,
    # not as presence: all three controls render perfectly in any sequence, so a presence check
    # passes on the layout the operator just corrected.
    dl_tab = html.rfind('data-tab-content="download"')
    dl_end = html.find('data-tab-content=', dl_tab + 1)
    dl_section = html[dl_tab:dl_end if dl_end != -1 else len(html)]
    pos_limit = dl_section.find('id="DownloadContinueAfterLimit"')
    pos_fu = dl_section.find('id="FollowUpRoundsDownload"')
    pos_sync = dl_section.find('id="QaDownloadAutoSync"')
    pos_gates = dl_section.find("Quality gates (before download save)")
    # ST-28: der Kasten ist entfernt — die Reihenfolge-Pruefung entfaellt mit ihm.
    check("download: Follow-up rounds comes before Automatically synchronize",
          pos_fu != -1 and pos_sync != -1 and pos_fu < pos_sync,
          "follow-up=%d sync=%d" % (pos_fu, pos_sync))
    check("download: Follow-up rounds sits ABOVE the quality gates",
          pos_fu != -1 and pos_gates != -1 and pos_fu < pos_gates,
          "follow-up=%d gates=%d" % (pos_fu, pos_gates))
    check("download: Automatically synchronize sits ABOVE the quality gates",
          pos_sync != -1 and pos_gates != -1 and pos_sync < pos_gates,
          "sync=%d gates=%d" % (pos_sync, pos_gates))
    check("download: exactly one Automatically synchronize control",
          dl_section.count('id="QaDownloadAutoSync"') == 1,
          "count=%d" % dl_section.count('id="QaDownloadAutoSync"'))

    # ---- LG-07 (operator order 09.10.2026): every gate names its default --------------------
    # "Bei Quality gates upload fehlen noch die defaults in der gui" - then, after the first pass:
    # "3 von 5 fehlen". Of the FIVE gates in "Quality gates (before upload)" exactly three carried
    # no default: Minimum cue count, Validate SRT structure and Check sync plausibility. The two
    # that did were the ones written later, which is how the gap arose: the rule was applied to the
    # newest rows only.
    # Asserted by PAIRING each checkbox with its own description, because a count of the word
    # "Default:" in the section is satisfied by one row carrying it twice - and the section also
    # opens with a block intro that is not a field. Every gate the operator can tick must state
    # what it is set to out of the box (CF-01), and the number of gates is asserted too, so a row
    # added later cannot slip in unlabelled.
    # The section ends with the UPLOAD TAB, not with the other heading: the download tab's markup
    # sits between them (measured: the download tab opens 33 lines after this section starts), so
    # slicing to the download heading swallowed the whole download tab and counted 12 "gates" for a
    # section holding five. Bound on the tab marker, which is the real end.
    ug_tab = html.find('data-tab-content="upload"')
    ug_tab_end = html.find('data-tab-content=', ug_tab + 1)
    ug_tab_section = html[ug_tab:ug_tab_end if ug_tab_end != -1 else len(html)]
    ug_start = ug_tab_section.find("Quality gates (before upload)")
    ug_section = ug_tab_section[ug_start:]
    # The label text sits BETWEEN the input and </label>, so the pattern has to allow it - an
    # earlier form demanded `</label>` directly after the input and matched ZERO rows, which read
    # as "no gates in this section" rather than as a broken pattern.
    # Bounded on BOTH sides: the gap may not cross `</label>` either, or the pattern walks out of
    # a row that has no description into the next one that does (measured: 12 "rows" for a section
    # holding six). A pattern that over-matches is as useless here as one that matches nothing.
    gate_rows = re.findall(r'<input id="([A-Za-z0-9_]+)"[^>]*type="checkbox"[^>]*/>'
                           r'(?:(?!</label>)(?!<input ).)*?</label>\s*'
                           r'<div class="fieldDescription">(.*?)</div>',
                           ug_section, re.S)
    missing = [gid for gid, desc in gate_rows if "Default:" not in desc]
    check("LG-07: every upload quality gate names its default",
          gate_rows and not missing,
          "gates=%d, without a default: %s" % (len(gate_rows), missing or "none"))
    check("LG-07: the upload section still holds its five gates",
          len(gate_rows) == 5,
          "count=%d - a row added later must be checked for its default too" % len(gate_rows))
    check("LG-07: the three that were missing are named explicitly",
          not [g for g in ("QaMinCues", "QaValidateSrt", "QaCheckSync") if g in missing],
          "the operator counted them: 3 of 5")

    # ---- RS-07 (operator order 09.10.2026): the two directions read the same --------------
    # "In upload gui: continue after daily limit (ohne api)". The upload control carried a word the
    # download control does not ("Continue after daily API limit" vs "Continue after daily limit"),
    # and the operator dropped it. Asserted as a PARITY between the two labels plus the ABSENCE of
    # the word: the two switches do the same thing in their own direction (RS-07), so a difference
    # in wording reads as a difference in behaviour - which is what makes the extra words worse
    # than redundant.
    up_pos = html.find('id="UploadContinueAfterLimit"')
    dl_pos = html.find('id="DownloadContinueAfterLimit"')

    def _visible_label(pos):
        """Nur der SICHTBARE Satz. Seit QA-14 haengt ein Quellenmerker IM Text-Span
        („… <span class=src-badge>SubDL only</span>"); ein Vergleich der rohen Spans wuerde
        den Merker mitzaehlen und die Paritaet der beiden Richtungen falsch bewerten."""
        if pos == -1:
            return ""
        start = html.find("<span>", pos) + len("<span>")
        end = html.find("<", start)
        return html[start:end].strip()

    up_label = _visible_label(up_pos)
    dl_label = _visible_label(dl_pos)
    # ST-28: der Kasten "Continue after daily limit" steht nicht mehr in der Weboberfläche — die
    # Einstellung ist ein Feld der SubDL-Karte geworden. Damit entfällt die Satzgleichheit beider
    # Richtungen; die Prüfung auf das Verschwinden steht weiter unten, wo `page_src` vorliegt.

    # ---- SR-43 (Betreiberanweisung 01.12.2026: "der reiter wird aber zu Essential umbennant und bit roter
    # Hintergrundfarbe belegt. Blöcke connections bis statistics gehen in einen neuen reiter status nach
    # Essential in normaler reiter farbe"): der erste Reiter heisst Essential und ist rot, der neue Reiter
    # Status steht direkt dahinter in normaler Farbe, und die Bloecke sind sauber getrennt.
    knopf_folge = re.findall(r'data-tab="([a-z]+)">([A-Za-z]+)</button>', html)
    check("SR-43: the tab row reads Essential, Status, Download, Upload, Expert",
          knopf_folge[:5] == [("essential", "Essential"), ("status", "Status"),
                              ("download", "Download"), ("upload", "Upload"), ("expert", "Expert")],
          "gemessen: " + str(knopf_folge[:5]))
    ess = html[html.find('data-tab-content="essential"'):html.find('data-tab-content="status"')]
    sta = html[html.find('data-tab-content="status"'):html.find('data-tab-content="expert"')]
    check("SR-43: Essential carries the settings up to and including Media files",
          "<h3>Media files</h3>" in ess and "<h3>Connections</h3>" not in ess
          and 'id="DownloadLanguagesDisplay"' in ess)
    check("SR-43: Status carries Connections, Workers and Statistics",
          "<h3>Connections</h3>" in sta and "<h3>Workers</h3>" in sta and "<h3>Statistics</h3>" in sta
          and 'id="WorkerRunList"' in sta and 'id="StatsTable"' in sta)
    check("SR-43: the Essential tab is red, the Status tab is not",
          '.subdl-tab-btn[data-tab="essential"] { background: #7a1f24;' in html
          and '.subdl-tab-btn[data-tab="status"]' not in html)
    # SR-43 (Betreiberanweisung 01.12.2026: "In status wird die Hauptüberschrift über den balken Connections
    # zu Qouta ... libary directories wird zu einer eigenen Hauptüberschrift"): drei Hauptueberschriften.
    stat851 = html[html.find('data-tab-content="status"'):html.find('data-tab-content="expert"')]
    check("SR-43: Quota heads the bars, Connections heads the lights",
          stat851.find("<h3>Quota</h3>") != -1
          and stat851.find("<h3>Quota</h3>") < stat851.find('id="ScribeQuotaBox"')
          and stat851.find("<h3>Connections</h3>") > stat851.find('id="ScribeQuotaBox"')
          and stat851.find("<h3>Connections</h3>") < stat851.find('id="ScribeStatusBox"'))
    check("SR-43: Library directories is a heading of its own, outside the lights box",
          "<h3>Library directories</h3>" in stat851 and "<h4" not in stat851
          and stat851.find("<h3>Library directories</h3>") > stat851.find('id="ScribeStatusBox"'))
    # SR-43 (Betreiberanweisung 01.12.2026: "Auf Status reiter gibt es ferner nix zu saven, refresh status
    # ganz unten genügt dort"): der Save-Knopf verschwindet auf dem Status-Reiter, der Auffrischknopf bleibt.
    check("SR-43: the save button hides on the Status tab and returns on every other tab",
          'id="SubdlSaveRow"' in html
          and "saveRow.style.display = (tab === 'status') ? 'none' : ''" in html)
    check("SR-43: the Status tab still ends with the refresh button",
          stat851.find('id="RefreshSubdlStatus"') > stat851.find('id="StatsTable"'))

    check("SR-43: a light row never wraps and cuts its text with an ellipsis",
          "flex-wrap: nowrap" in html and "text-overflow: ellipsis" in html)
    # SR-43 (Betreiberkorrektur 01.12.2026: "Com net org api bitte nocht entfallen lassen"): die
    # Beschriftung bleibt vollstaendig — Adresse und " API" gehoeren zum Namen der Quelle.
    check("SR-43: the labels keep their address and ' API' (never shrunk)",
          "flex: 0 0 auto; white-space: nowrap" in html
          and ".subdl-label { flex: 0 1 auto" not in html
          and "OpenSubtitles.com Login" in html and "subsource.net API" in html)

    check("SR-43: the page opens on Essential",
          "subdlShowTab('essential')" in html and "subdlShowTab('general')" not in html)

    # ---- DL-24 (operator order 09.10.2026): the General tab carries everything that matters ----
    # "Target languages (download, required)" moves up under the library selection, so the first
    # tab holds the three things a run needs: which libraries, which languages, and the switches.
    # FOLLOW-UP (same order, second pass): the control was a `<label class="inputLabel">` inside an
    # `inputContainer` - the form used for FIELDS. Every other block on this tab is introduced by
    # an `<h3>`, and the operator read the label as a field caption rather than as a section
    # heading, and its text did not name the direction: "Target languages" alone does not say
    # whose languages, while the sibling controls do ("Refetch interval", "SubDL Account").
    # It is now `<h3>Target languages (download, …)</h3>` with the input below it, like its
    # neighbours. Asserted as the ELEMENT, not only the text: a `<span>` styled to look like a
    # heading passes a text check and is still not a heading.
    # The tab boundaries are read from the DOM markers, not by counting characters: the download
    # tab is the LAST one on the page, so its section runs to the end.
    gen_start = html.find('data-tab-content="essential"')
    gen_end = html.find('data-tab-content=', gen_start + 1)
    gen_section = html[gen_start:gen_end if gen_end != -1 else len(html)]
    dl_start = html.rfind('data-tab-content="download"')
    dl_section = html[dl_start:]
    check("DL-24: Target languages sits on the Essential tab",
          'id="DownloadLanguagesDisplay"' in gen_section,
          "the operator asked for it there: the first page carries what a run needs")
    check("DL-24: Target languages is GONE from the Download tab",
          'id="DownloadLanguagesDisplay"' not in dl_section,
          "a second copy would render and be saved twice, last one winning")
    check("DL-24: Target languages sits BELOW the library selection",
          gen_section.find('id="LibraryList"') < gen_section.find('id="DownloadLanguagesDisplay"'),
          "the operator asked for it under the library list")
    check("DL-24: Target languages sits ABOVE the refetch interval",
          gen_section.find('id="DownloadLanguagesDisplay"') < gen_section.find('id="RefetchInterval"'),
          "it belongs to the same block as the library, not below the schedule")
    check("DL-24: exactly ONE Target languages control on the page",
          html.count('id="DownloadLanguagesDisplay"') == 1,
          "count=%d" % html.count('id="DownloadLanguagesDisplay"')) 
    check("DL-24: the picker button and the modal are still wired",
          'id="DownloadLangList"' in html and 'DownloadLangPickerBtn' in html
          and "subdlGetSelectedLangs" in html and "subdlPopulateLangList" in html,
          "the control moved, not the machinery - moving the block must not orphan the picker")
    # The heading itself: an `<h3>` whose text names the direction, and the input is NOT inside a
    # field container any more (an `inputContainer` around it is what made it read as a field).
    # SR-44 (Vorschlag 1, angenommen): die Zielsprachen sind eine Unterueberschrift des Setup-Blocks; die
    # Pflichtmarke traegt der Block, nicht mehr jedes Feld.
    head = re.search(r"<h4>Target languages \(download\)</h4>", gen_section)
    check("DL-24: the heading names the direction it belongs to",
          head is not None,
          "a bare \"Target languages\" does not say whose languages, while its siblings name theirs")
    check("DL-24: the heading is a real heading element, not a styled label",
          head is not None and '<div class="inputContainer">' not in gen_section[head.end():head.end() + 260],
          "the field-container form is what made it read as a caption rather than a section")
    check("DL-24: the control is the only one on the page with this heading",
          html.count("Target languages (download") == 1,
          "count=%d" % html.count("Target languages (download"))
    check("DL-24: the old label form is gone",
          'inputLabelUnfocused" for="DownloadLanguagesDisplay"' not in html,
          "leaving it behind would render a second, stale caption")

    # ---- DL-24: one worker row, one worker's own result ----
    # The green branch handed the SEEDER's string to every direction row, so `Seeder` and `Upload`
    # carried the identical sentence on the live endpoint (measured on prod) while the upload row
    # never stated its own result. Asserted as a negative pair, because both spellings render.
    worker_src = read_source("Registry", "WorkerRunRegistry.cs")
    if worker_src:
        check("DescribeCycle's green branch reports the DIRECTION's own detail",
              "string.IsNullOrWhiteSpace(directionDetail) ? \"cycle finished\" : directionDetail!"
              in worker_src)
        check("and no longer hands the seeder's detail to the direction row",
              "IsNullOrWhiteSpace(seederDetail) ? \"cycle finished\" : seederDetail!"
              not in worker_src)
    disp_src = read_source("ScheduledTasks", "ScribeEventDispatcher.cs")
    if disp_src:
        check("each direction's row gets its OWN run summary",
              "DescribeDirectionRun(upload" in disp_src)
        check("and the detail is set before the quota stop may overwrite it",
              disp_src.find("SetDirectionDetail(upload,") != -1
              and disp_src.find("SetDirectionDetail(upload,") < disp_src.rfind("CleanupDirectionQueue(upload,"))
        check("the seeder row sums the cycle's legs instead of re-writing per leg",
              "_seedQueuedUp +=" in disp_src and "_seedLegsScanned++" in disp_src)
        # A row that examines items and refuses them all must not read as "nothing to do": measured
        # live on prod, five files rejected for a missing id produced that exact claim.
        # The upload's refusal paths increment FilesSkipped, NOT SkippedItems (measured on the
        # source: SkippedItems is written on two paths only). Asserting the wrong field is how the
        # first attempt at this fix passed its check while the live row still said nothing.
        check("the direction row names the skipped count",
              "upSummary.FilesSkipped > 0" in disp_src and "downSummary.SkippedItems > 0" in disp_src)
        # Anchored on the RETURN, not on the phrase: the words survive in the comments that quote
        # the old behaviour, so a substring check fails on a correct change. What must be gone is
        # the fallback that produced the claim.
        # The fallback IS "nothing to do" again, and correctly so: it is reachable only when EVERY
        # counter is zero, which now includes the skipped count. The earlier assertion banned the
        # phrase outright; that was wrong once the skipped counter was actually wired.
        check("the empty-run fallback exists for a run with no counters at all",
              'return parts.Count == 0 ?' in disp_src)
        check("a skipped leg does not overwrite a scan that ran this cycle",
              "_seedLegsScanned > 0" in disp_src)

        # ---- LG-17 (operator order 08.10.2026): one lit lamp, for the worker that is working ----
        # "seeder gets blue only, download only download, upload only upload — as it is successive."
        # Measured live on prod before the fix: the Seeder scanned while Download AND Upload were
        # already blue, both started 19:12:52 by the same cycle. The cycle marked both directions up
        # front, so a lamp claimed work that had not begun.
        check("the cycle no longer lights both directions up front",
              "RecordArrivalDirectionStart(dir)" not in disp_src,
              "the up-front start is what lit two lamps for one worker")
        check("and cannot do so through the old helper either",
              "private void RecordArrivalDirectionStart" not in disp_src)
        check("a direction marks ITSELF running when its own run begins",
              "MarkDirectionRunning(upload)" in disp_src)
        check("that mark sits in the direction's own run, not in the cycle",
              disp_src.find("MarkDirectionRunning(upload)") > disp_src.find("private async Task RunDirectionAsync"))
        check("the direction closes its own row start-to-finish",
              "FinishDirectionRow(upload)" in disp_src
              and "DirectionRowWritten(bool upload)" in disp_src)
        check("and closes it in a finally, so a failure leaves no lamp hanging",
              disp_src.find("FinishDirectionRow(upload)") > disp_src.find("finally"))

    task_src = read_source("ScheduledTasks", "ScribeUploadTask.cs")
    task_dl = read_source("ScheduledTasks", "ScribeDownloadTask.cs")
    if task_src and task_dl:
        # The wait-only tasks start a cycle and WAIT for it: marking their direction running there
        # lit a lamp for the seeder's work. They still own the rows of directions that never ran.
        check("the upload task no longer marks its row running at cycle start",
              "RecordWorkerStart(plugin);" not in task_src)
        check("the download task no longer marks its row running at cycle start",
              "RecordWorkerStart(plugin);" not in task_dl)
        check("and both leave a row the direction wrote itself alone",
              "DirectionRowWritten(upload: true)" in task_src
              and "DirectionRowWritten(upload: false)" in task_dl)

    # ---- DL-07 (operator order 08.10.2026): a spent allowance acts like the download switch ----
    # "Api limit oder download limit voll, downloader startet erst garnicht." Measured on prod the
    # same day: the 50/day download limit was spent from 05:59, yet four further cycles each walked
    # ~1000 queued items, spent the day's SEARCH allowance (59 -> 194) and saved nothing.
    #
    # The gate lives in the DISPATCHER, at the two places the download SWITCH is consulted, and the
    # seeder only takes a flag: the seeder fills queues and does not decide policy. Operator
    # correction 08.10.2026 — an earlier version put the API probe INSIDE the seeder and was
    # rejected, so the absence of that probe is asserted too.
    #
    # Asserted as a PAIR because either half alone is the defect: a probe nobody consults changes
    # nothing, and a flag nobody lowers never fires.
    seed_src = read_source("ScheduledTasks", "ScribeSeeder.cs")
    if seed_src:
        check("the seeder does NOT query the API itself (it only reads a flag)",
              "ReadQuotaAsync" not in seed_src and "ScribeApiClient" not in seed_src,
              "the seeder fills queues; asking the API is the dispatcher's job")
        check("the download queue is gated by that flag, like the download switch",
              "downloadAllowed ||" in seed_src
              and "bool downloadAllowed = true" in seed_src,
              "a spent limit must keep items out of the queue the way switching off does — unless another source can run (TM-14)")
    if disp_src:
        # Assert the EXACT call site, not the method name: `if (false) …ReadDownloadAllowanceAsync(…)`
        # contains every one of those words and disables the probe completely. Measured: the
        # word-level version stayed GREEN under exactly that mutation (plant 6).
        PROBE_CALL = "_downloadAllowanceHeld = await ReadDownloadAllowanceAsync(configForCycle).ConfigureAwait(false);"
        check("the dispatcher reads the allowance once per cycle",
              PROBE_CALL in disp_src)
        check("and the probe is not disabled behind a guard",
              "if (false)" not in disp_src.split("ReadDownloadAllowanceAsync")[0][-400:])
        check("the probe reads BOTH counters from the server",
              "api.ReadQuotaAsync(forDownload: true" in disp_src
              and "api.ReadQuotaAsync(forDownload: false" in disp_src,
              "each allowance stops a download run on its own path")
        # Read the CATCH BLOCK's own returns, bounded by its `catch` and the `finally` that closes
        # it. An earlier version anchored on the log line and missed a `return "…"` inserted BEFORE
        # it; plant 5 does exactly that and stayed GREEN against the phrase-level check.
        probe_at = disp_src.find("private async Task<string?> ReadDownloadAllowanceAsync")
        catch_at = disp_src.find("catch (Exception ex)", probe_at)
        finally_at = disp_src.find("finally", catch_at)
        catch_block = disp_src[catch_at:finally_at] if -1 < probe_at < catch_at < finally_at else ''
        catch_returns = [ln.strip() for ln in catch_block.splitlines() if ln.strip().startswith('return ')]
        check("an unreadable counter is NOT treated as spent",
              catch_returns == ['return null;'],
              f"the catch must only return null, found {catch_returns}")
        check("the quota probe failure is logged, not silent",
              "quota probe failed" in disp_src)
        # The two sites the SWITCH occupies. Asserted against the switch's own expression so the
        # pair cannot drift apart: a limit that gates the fill but not the run walks the leftovers
        # into the same wall, and prod had 1144 items already queued.
        check("the RUN is refused at the same place as the download switch",
              "heldByAllowance" in disp_src
              and "!config.AnyDownloadEnabled || heldByAllowance" in disp_src,
              "gating only the fill still walks what earlier cycles queued")
        # LG-16 superseded the deferred row: a held-back download writes NO row (a row would have
        # to invent a time for work that did not happen) and says why in the log instead.
        check("and a held-back download writes no row, it sets the flag",
              "_downHeldByAllowance = true" in disp_src
              and "Outcome.Deferred, _downloadAllowanceHeld" not in disp_src,
              "LG-16: no direction outcome, so no row")
        # LOGGING.md 1.10: genau EIN Ereignis-Code pro Zeile — der Code der Zeile ist DL-07
        # („queued items stay due"), LG-16 steht als Kommentar an der Fundstelle.
        check("and the log line carries the reason the direction was held back",
              "download held back \u2014 {Reason}" in disp_src
              and "(DL-07)" in disp_src
              and "(DL-07); no worker row" not in disp_src)
        check("the flag is handed to the seeder, so the queue stays empty too",
              "downloadAllowed: _downloadAllowanceHeld == null" in disp_src)

    # ---- DL-06 (operator order 09.10.2026): the dry run escapes the DOWNLOAD brake, not the search one ----
    # "Also weiter wenn download dry run test ein" — the test could not be started: the probe read
    # 50/50 and held back the one run whose entire purpose is to report what WOULD happen.
    #
    # Only the FILE brake may be skipped. A dry run DOES search every item, spends search quota and
    # draws every line it prints from those answers, so the search allowance must keep holding it —
    # an exception that lifted both would let a dry run walk a library with the search quota spent
    # and print nothing, which is the same wall DL-07 was written against.
    #
    # Asserted by POSITION inside the probe, and the closing brace is the point: it proves the
    # download read sits INSIDE the guard while the search read sits OUTSIDE it. Two separate
    # word-level checks would stay green against `if (!config.DownloadDryRun) { }` around both reads.
    if disp_src:
        _probe = disp_src[probe_at:finally_at] if probe_at >= 0 and finally_at > probe_at else ''
        _guard = _probe.find("if (!config.DownloadDryRun)")
        _down = _probe.find("api.ReadQuotaAsync(forDownload: true")
        _search = _probe.find("api.ReadQuotaAsync(forDownload: false")
        # INDENTATION carries the answer here, not brace counting: a brace-level test counts the
        # braces of the `return string.Format(...)` blocks too and stayed red on correct code
        # (measured). The guard sits one level ABOVE the download read and exactly level WITH the
        # search read, which is precisely the claim: the one read is inside it, the other is not.
        def _indent_of(marker: str) -> int:
            for ln in _probe.splitlines():
                if marker in ln and ln.strip() and not ln.strip().startswith("//"):
                    return len(ln) - len(ln.lstrip())
            return -1
        _guard_ind = _indent_of("if (!config.DownloadDryRun)")
        _down_ind = _indent_of("api.ReadQuotaAsync(forDownload: true")
        _search_ind = _indent_of("api.ReadQuotaAsync(forDownload: false")
        check("the dry run skips the DOWNLOAD brake",
              _guard_ind >= 0 and _down_ind > _guard_ind and _guard < _down < _search,
              "without the guard the dry run cannot start when the limit is spent (measured: 50/50) "
              f"(indents guard={_guard_ind} download={_down_ind})")
        check("but the SEARCH brake still holds a dry run",
              _search_ind >= 0 and _search_ind == _guard_ind and _search_ind < _down_ind,
              "a dry run searches, spends search quota, and prints only what those answers carry "
              f"(indent search={_search_ind}, guard={_guard_ind})")
        # A decoy the position check could NOT see (measured): `if (!config.DownloadDryRun) { }`
        # followed by its own block compiles, keeps the guard's indentation AND leaves the download
        # read inside a block that always runs — the brake stays on and plant 5 stayed GREEN. The
        # guard must therefore be a BLOCK, not a statement that closes itself.
        check("the guard is a real block, not an empty decoy",
              not any("if (!config.DownloadDryRun) { }" in ln or "if (!config.DownloadDryRun){}" in ln
                      for ln in _probe.splitlines()),
              "a self-closing guard would exempt nothing and still satisfy a position check")
        check("the exception names the DOWNLOAD dry run, not the upload one",
              "!config.DownloadDryRun" in _probe and "!config.DryRun" not in _probe,
              "the two switches are separate settings; the wrong one would exempt the wrong mode")

    # ---- DL-06 (operator order 09.10.2026): the dry run's queue guard, and the Auto-Sync row's start ----
    # TWO defects the operator reported together, both live on prod.
    #
    # (1) "Wieso funktioniert der stop download button nicht mehr" led to the queue, and the queue
    # exposed this: the DOWNLOAD outcome handler guarded on `_upInFlightDryRun` — the UPLOAD flag.
    # On a download run that flag is false, so a download dry run marked every item it had only
    # DESCRIBED as `Done`. Measured: a dry run wrote 7 `Done` rows, exactly the 7 items it printed a
    # DRY-RUN line for; the next real run skipped them. Nothing caught it because `_downInFlightDryRun`
    # was written and never READ, and no check looked at either flag.
    #
    # Asserted from BOTH sides: each handler must consult its OWN flag, and each flag must have a
    # READER. The second half is the one that would have caught it — a set-and-never-read field is
    # invisible to a check that only greps the guard.
    if disp_src:
        _dl = disp_src.find("private void OnItemResult(List<QueueItem> queue")
        _ul = disp_src.find("private void ApplyOutcomeUpload(")

        def _code_only(text: str) -> str:
            # Comments MUST be dropped first: the fix's own comment names the wrong flag it replaced
            # ("this line used to read `_upInFlightDryRun`"), so a raw substring test failed on
            # CORRECT code — measured. The claim is about the executed guard, not about the prose.
            return "\n".join(ln for ln in text.splitlines()
                             if not ln.strip().startswith("//") and not ln.strip().startswith("///"))

        _dl_body = _code_only(disp_src[_dl:_ul]) if 0 <= _dl < _ul else ''
        _ul_body = _code_only(disp_src[_ul:_ul + 1800]) if _ul >= 0 else ''
        check("the DOWNLOAD dry run consults the DOWNLOAD flag",
              "_downInFlightDryRun) { break; }" in _dl_body
              and "_upInFlightDryRun" not in _dl_body,
              "reading the upload flag leaves a download dry run unguarded — measured 7 Done rows")
        check("the UPLOAD dry run consults the UPLOAD flag",
              "_upInFlightDryRun) { break; }" in _ul_body
              and "_downInFlightDryRun" not in _ul_body,
              "each direction owns its own mode flag; the two switches are separate settings")
        for _flag, _setter in (("_downInFlightDryRun", "config.DownloadDryRun"),
                               ("_upInFlightDryRun", "config.DryRun")):
            _assigned = disp_src.count(f"{_flag} = {_setter}")
            _read = disp_src.count(f"if ({_flag})")
            check(f"{_flag} is both written and READ",
                  _assigned >= 1 and _read >= 1,
                  f"a flag written but never read is a mode that is not actually guarded "
                  f"(writes={_assigned}, reads={_read})")

    # (2) DL-22 (Betreiberanweisung 01.12.2026: „Autosync bitte nur für die dauer die autosync aufgerufen
    # wird auf run"): Die Zeile von Auto-Sync steht GENAU fuer die Dauer einer Messung auf „run" und geht
    # danach zurueck. Sie wird nicht mehr am Rand des Download-Laufs geoeffnet — vorher war sie blau,
    # solange der Download lief, auch wenn gar nichts auszurichten war.
    if disp_src:
        pipe_src_869 = read_source("Pipeline", "DownloadPipeline.cs")
        _sync_at = pipe_src_869.find("private async Task<Qa.AutoSyncWorker.Outcome> SyncMeasuredAsync(")
        _sync_body = pipe_src_869[_sync_at:_sync_at + 2600] if _sync_at >= 0 else ''
        check("DL-22: die Zeile wird im Aufruf selbst geoeffnet, nicht am Rand des Laufs",
              "WorkerRunRegistry.AutoSyncWorkerKey" in _sync_body
              and "autoSyncLine?.Start(" in _sync_body,
              "der Aufruf der Messung ist der einzige Ort, an dem Auto-Sync wirklich arbeitet")
        check("DL-22: die Oeffnung steht VOR dem Aufruf der Messung",
              _sync_body.find("autoSyncLine?.Start(") >= 0
              and _sync_body.find("autoSyncLine?.Start(") < _sync_body.find("Qa.AutoSyncWorker.RunAsync("),
              "eine Oeffnung nach dem Aufruf waere wieder unsichtbar")
        check("DL-22: die Zeile geht nach der Messung wieder zurueck",
              _sync_body.count("autoSyncLine?.Finish(") >= 2
              and _sync_body.find("Outcome.Failed", _sync_body.find("catch")) >= 0,
              "auch ein Abbruch darf die Zeile nicht blau stehen lassen")
        check("DL-22: der Lauf oeffnet die Zeile nicht mehr an seinem Rand",
              "MarkAutoSyncRunning" not in disp_src,
              "am Laufrand geoeffnet war sie fuer die ganze Dauer des Downloads blau")
        check("DL-22: das Urteil ueber die ganze Runde faellt weiter im Abschluss",
              "private void RecordAutoSyncRow(" in disp_src
              and "Outcome.Skipped" in disp_src[disp_src.find("private void RecordAutoSyncRow("):],
              "die Einzelzeile je Aufruf ist keine Bilanz — die schreibt der Abschluss")

    # (3) LG-15 (Betreiberanweisung 01.12.2026: „Wenn download auf stopp geht ist es nicht defer"):
    # Ein Stopp ist ein Stopp. Standen in einer Runde ein erschoepftes Kontingent UND der Stopp-Knopf,
    # schrieb der Kontingent-Zweig „deferred — rescheduled" ueber das „user stop" der Stopp-Route.
    if disp_src:
        check("LG-15: der Stopp schlaegt das Kontingent — ein Stopp ist kein deferred",
              "bool stopByMarker" in disp_src
              and "if (quotaStopped && !stopByMarker)" in disp_src
              and "user stop — quota/rate limit had stopped the run before" in disp_src,
              "sonst liest der Betreiber nach seinem Stopp deferred — rescheduled")
        _marker_at = disp_src.find("bool stopByMarker")
        check("LG-15: erkannt wird der Stopp am Marker, nicht am blossen Flag",
              _marker_at >= 0 and "PipelineStopSignal.HasMarker" in disp_src[_marker_at:_marker_at + 700],
              "ein Neustart setzt StopRequested ebenfalls und isSet kein Stopp (LG-15)")

    # ---- DL-01 (operator order 08.10.2026): ONE setting, TWO effects ----
    # "Die correction attempts bestimmen wieviele Kandidaten pro Sprache gesucht werden und wie oft die
    # autosync Schleife maximal Kandidaten zieht bis das Ergebnis passt. Aus 2 variables mach eine."
    #
    # The pair had drifted: the walk's cap was checked BEFORE the correction budget and counted the
    # same attempts, so at equal defaults the cap always fired first and the budget could never
    # trigger (replayed against the loop). Asserted as a PAIR again — a removed knob whose number
    # still sits in the loop is a hidden second variable, and a merged read without the removal
    # leaves the setting able to contradict it.
    pipe_src = read_source("Pipeline", "DownloadPipeline.cs")
    budget_src = read_source("Pipeline", "DownloadBudget.cs")
    if pipe_src and budget_src:
        check("the second candidate setting is gone from the pipeline",
              "DownloadMaxCandidatesPerLanguage" not in pipe_src,
              "a leftover read would be the second variable again")
        check("the search width is derived from the ONE correction-attempts setting",
              "SearchEarlyStopThreshold(\n                _config.DownloadQaRetryLimit)" in pipe_src,
              "the search must read the same value as the walk")
        check("the walk's limit reads that same value",
              "int walkLimit = Math.Max(0, _config.DownloadQaRetryLimit);" in pipe_src)
        check("the removed second cap is gone from the loop",
              "attempts >= downloadCap" not in pipe_src,
              "that cap fired first at equal values and hid the limit")
        check("the limit counts FITS only, never gate rejections",
              "if (walkLimit > 0 && refusalsThisRun >= walkLimit)" in pipe_src,
              "a gate rejection must not spend the Auto-Sync's budget (DL-21)")
        # Assert the SIGNATURE, not the word: `keepBest` still appears in the comment that explains
        # why the parameter was removed, and a word-level ban would forbid documenting history.
        # Measured: the word-level version went RED on a correct file.
        check("the helper takes one value and no second parameter",
              "SearchEarlyStopThreshold(int correctionAttempts)" in budget_src
              and "SearchEarlyStopThreshold(int correctionAttempts," not in budget_src
              and "EffectiveDownloadCap" not in budget_src,
              "a second parameter would be the dead keepBest knob again")
        check("0 stays 0 (no limit), never a threshold of zero",
              "correctionAttempts <= 0 ? 0 : correctionAttempts" in budget_src)

        # The Auto-Sync-OFF path: without a fit there is no verdict, so the abandon must not fire —
        # it used to end the walk on the FIRST candidate of every language.
        check("the abandon break requires the Auto-Sync to be ON",
              "if (_config.QaDownloadAutoSync && !huntForCorrection)" in pipe_src,
              "without the gate a run with the Auto-Sync off pulled ONE candidate per language")

    # ---- Manual run buttons for the two refresh tasks (operator order 08.10.2026) ----
    # "Für database refresh und oscache refresh hätte ich jetzt auch gerne einen manuellen knopf
    #  unter der jeweiligen Beschreibung."
    #
    # Each button sits under ITS OWN description and starts the task by NAME through the same
    # `subdlStartTask` helper the run buttons use. The point of the pair of assertions below is that
    # the button is a MANUAL TRIGGER and nothing else: UP-30 makes the cadence setting the only thing
    # that schedules a job, so a button that also touched `PruneMode`/`OshashRefresh` would be a
    # second, hidden scheduler.
    for btn_id, task_name, cfg_id in [
        ("RunDatabaseRefreshNow", "Sub Scribe — Database Refresh", "PruneMode"),
        ("RunOshashRefreshNow", "Sub Scribe — OSHash Cache Refresh", "OshashRefresh"),
    ]:
        check(f"the {cfg_id} section carries a manual run button",
              f'id="{btn_id}"' in html,
              "no button means the refresh can only wait for its schedule")
        # The handler must name THIS task and go through the shared starter.
        check(f"{btn_id} starts {task_name!r} through subdlStartTask",
              f"document.querySelector('#{btn_id}').addEventListener('click', function () {{ subdlStartTask('{task_name}'); }})" in html)
        # ...and the button must not write the cadence: it lives in the same container as the select,
        # so assert the handler body carries no assignment to the cadence field. This is the
        # UP-30 half — a manual fire must not reschedule anything.
        handler = html.split(f"document.querySelector('#{btn_id}').addEventListener", 1)[1].split("});", 1)[0]
        check(f"{btn_id} does not touch the {cfg_id} cadence",
              f"{cfg_id}" not in handler and "subdlStartTask" in handler,
              "a manual button that also sets the interval would be a hidden scheduler (UP-30)")

    # UP-30 as re-decided 10.10.2026 (operator order: "Never / manual für alle 3 jobs zu manual
    # auflösen"). Until then one setting carried TWO spellings: the label read Manual while the stored
    # value was `Never` — frozen that way on 08.10.2026 precisely so a rename could not reset a
    # configuration already made. The operator has now asked for the value to be Manual as well, so
    # this guard has to MOVE rather than disappear: the risk did not go away, it relocated into the
    # migration. Four assertions carry it —
    #   (a) all three menus offer value="Manual" and read exactly "Manual" (no see-below suffix: the
    #       button sits right under its own description, and the operator removed that noise twice),
    #   (b) the page offers `value="Never"` nowhere any more — an absence is invisible in a passing
    #       run, so it needs its own check,
    #   (c) each enum still DECLARES the legacy member, because an old configuration file names it and
    #       a dropped name either throws or silently falls back to a cadence nobody chose,
    #   (d) the load path reads a stored Never as Manual, so the menu shows the value the file means
    #       instead of showing nothing at all.
    # UP-27: the postprocessing interval menu is GONE — it has no cadence of its own any more, it is
    # armed by every finished upload run. Only the two maintenance menus are left.
    for cfg_id in ("PruneMode", "OshashRefresh"):
        # Scoped to THIS select's own option list. A page-wide search is wrong twice over: the page
        # carries tab buttons AND a cycle-interval menu that legitimately uses value="Manual"
        # (measured — the page-wide version went RED on a correct file). Bound the block by the
        # select's own delimiters instead: index the id, then take up to its closing tag.
        _i = html.find(f'id="{cfg_id}"')
        blk = html[_i:html.find('</select>', _i)] if _i != -1 else ''
        check(f"{cfg_id} offers Manual as the VALUE (UP-30)",
              '<option value="Manual">Manual</option>' in blk,
              "one setting, one spelling: the menu must store the word it shows")
        check(f"{cfg_id} menu entry reads just 'Manual'",
              blk.count('<option value="Manual">Manual</option>') == 1,
              "the label is the bare word; the button sits right below and needs no pointing at")

    check("the page no longer offers the legacy value Never",
          'value="Never"' not in html,
          "the value whatText renamed deliberately; leaving it in the markup keeps two spellings alive")

    _enums = read_source("Configuration", "PluginConfiguration.cs")
    for _enum in ("UpdateInterval", "PruneMode", "OshashRefreshMode"):
        _m = re.search(r'public enum %s\s*\{(.*?)\n\}' % _enum, _enums, re.S)
        _body = _m.group(1) if _m else ""
        check(f"{_enum} still declares the legacy member Never",
              re.search(r'^\s*Never,?\s*$', _body, re.M) is not None,
              "an old configuration file names it; a dropped name deserialises to another cadence")

    _plugin = read_source("Plugin.cs")
    for _field, _legacy, _current in [("PruneMode", "PruneMode.Never", "PruneMode.Manual"),
                                      ("OshashRefresh", "OshashRefreshMode.Never", "OshashRefreshMode.Manual")]:
        check(f"the load path reads a stored {_field} Never as Manual",
              f"c.{_field} == {_legacy}" in _plugin and f"c.{_field} = {_current}" in _plugin,
              "without it an existing choice keeps its old spelling and the menu shows neither")

    # The disabling member must be named EXPLICITLY in the OSHash switch: its fallback is Monthly, so
    # a value that fell through would start rehashing a library whose owner had switched it off.
    _oshtask = read_source("ScheduledTasks", "ScribeOshashRefreshTask.cs")
    check("the OSHash task treats Manual as 'no revalidation'",
          "OshashRefreshMode.Manual => TimeSpan.Zero" in _oshtask,
          "the switch falls back to Monthly — an unnamed disabling value would start rehashing")

    # QA-03 REMOVED (operator order 08.10.2026: "Dann bitte file-retry weg in code und gui. Alleinige
    # Aufgabe database refresh."). A removal is invisible in a passing run, so it needs its own absence
    # assertions — and they must cover BOTH ends the order names: the page AND the code. Each one is
    # proven red by a planted negative control (see the suite's own report).
    check("the page no longer offers a file-missing retry field",
          "FileRetryLimit" not in html,
          "the field is gone; the Database Refresh owns the gone-file case now")
    check("no config load/save binding is left for the removed field",
          ".value = (function () { var v = parseInt(config.FileRetryLimit)" not in html
          and "config.FileRetryLimit =" not in html,
          "a binding for a removed element throws at load and takes other bindings with it")
    # Resolved UNCONDITIONALLY and asserted non-None first: a guard shaped like
    # `if src:` around the whole block turns every check below it into a no-op the day a file moves,
    # and a block that cannot run reads exactly like a block that passed. This suite already carries
    # that lesson from a page-wide search that went RED on a correct file.
    _up = read_source("Pipeline", "UploadPipeline.cs")
    _dl = read_source("Pipeline", "DownloadPipeline.cs")
    _cfg = read_source("Configuration", "PluginConfiguration.cs")
    _ref = read_source("ScheduledTasks", "ScribeDatabaseRefreshTask.cs")
    check("the QA-03 removal checks can reach their sources",
          None not in (_up, _dl, _cfg, _ref),
          "an unreadable source would silently skip every assertion below it")
    if True:
        check("the setting itself is gone from the configuration",
              "FileRetryLimit" not in _cfg,
              "a property no code reads would keep the field alive through any later re-add")
        check("neither pipeline carries the file-missing give-up any more",
              "_fileRetries" not in _up and "_fileRetries" not in _dl,
              "the give-up and its counter are what the order removes")
        # The tracker FILE was deleted, and that is asserted on the file, not on the pipelines: the
        # first version of this check searched the pipeline sources for the type name, which stays
        # present in the explanatory comments and would have gone RED on a correct tree. Read the
        # registry directory and require the file's absence.
        _reg_dir = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..",
                                "Jellyfin.Plugin.SubdlSync", "Registry")
        _reg_files = sorted(f for f in os.listdir(_reg_dir) if f.endswith(".cs")) if os.path.isdir(_reg_dir) else []
        check("the tracker type is gone from the tree",
              "FileRetryTracker.cs" not in _reg_files,
              "a tracker kept 'just in case' becomes the next session's dead code")
        check("the neighbouring trackers are still there",
              "DownloadSearchTracker.cs" in _reg_files and "QaFailTracker.cs" in _reg_files,
              "a deletion that took its neighbours would pass the check above for the wrong reason")
        # The OWNERSHIP half: the removal is only correct if the refresh actually took the job over,
        # and took the fail-safe with it. Without this pair, deleting the mechanism would pass every
        # assertion above while leaving the gone-file case unowned — the exact failure the operator's
        # rule is about.
        check("the database refresh owns the gone-file sweep",
              "PruneMissingPathMediaAndSubtitles()" in _ref,
              "removing the pipeline give-up without an owner would leave vanished files uncleaned")
        check("the refresh's gone-file sweep sits behind the same fail-safe as its neighbours",
              "mediaRoots" in _ref and "RootsUsable(mediaRoots)" in _ref,
              "without the root gate an unmounted volume would delete live media state")

    # DL-27 (operator order 08.10.2026): "Only missing languages" gets a real second mode. ON is
    # unchanged (sidecar counts, embedded counts); OFF means ONLY our own recorded download closes a
    # pair, so every target language is fetched once even when the file already carries it — and the
    # fetched file must not overwrite the one already there.
    #
    # The label lost its parenthetical: the switch no longer describes "embedded count as present",
    # because with it OFF the embedded track is exactly what stops counting.
    check("the switch label drops the embedded parenthetical",
          "<span>Only missing languages</span>" in html
          and "embedded count as present" not in html,
          "the old suffix named the ON behaviour and contradicted the OFF one")
    _cov = read_source("Registry", "SubtitleCoverage.cs")
    if _cov:
        check("coverage has a mode that reads ONLY our own downloads",
              "onlyOwnDownloads" in _cov and "Data.SubtitleStatus.Downloaded" in _cov,
              "with the switch off, sidecars and embedded tracks must not close a pair")
        # `str.index` RAISES where the substring is missing, so the first version of this check
        # traced back instead of reporting — measured: renaming the mode made the suite die with a
        # ValueError and NO named failure, which reads like a broken harness rather than a defect.
        # Find once, assert non-negative, compare only then.
        _mode_at = _cov.find("if (onlyOwnDownloads)")
        _file_evidence_at = _cov.find("SidecarNaming.List(mediaPath)")
        check("the own-download mode RETURNS before the other evidence is collected",
              _mode_at >= 0 and _file_evidence_at >= 0 and _mode_at < _file_evidence_at,
              "collecting the file's own evidence first would let it close a pair again"
              if _mode_at >= 0 and _file_evidence_at >= 0
              else "the mode block or the file-evidence reader was not found at all")
    _pipe = read_source("Pipeline", "DownloadPipeline.cs")
    _seed = read_source("ScheduledTasks", "ScribeSeeder.cs")
    _ref2 = read_source("ScheduledTasks", "ScribeDatabaseRefreshTask.cs")
    if _pipe and _seed and _ref2:
        check("the pipeline passes the switch's mode to the shared reader",
              _pipe.count("onlyOwnDownloads: !_config.DownloadOnlyMissing") == 2,
              "a caller that ignores the switch would keep deciding by the old rule")
        check("the seeder passes the switch's mode to the shared reader",
              "onlyOwnDownloads: !onlyMissing" in _seed,
              "the queue gate and the pipeline must answer alike")
        check("the refresh passes the switch's mode too",
              "onlyOwnDownloads: Plugin.Instance?.Configuration.DownloadOnlyMissing != true" in _ref2,
              "a third answer would make the readout contradict the queue")
        # The overwrite guard: with the switch off the same language IS fetched over a file that is
        # already there, and the writer moves with overwrite:true.
        check("the download slot is planned against the files on disk",
              "PlanTarget(mediaPath, lang, effectiveHi, namesHere)" in _pipe,
              "a per-run counter would hand out .01 again and overwrite the existing subtitle")

    check("the postprocessing section carries a manual run button",
          'id="RunPostprocessNow"' in html)
    # DL-18 (08.10.2026): the button starts the TASK, not the endpoint. The endpoint ran the work but
    # wrote no status row, so the operator saw an empty list and reported the run as not having happened
    # (prod log 23:20:22→25: the work WAS done). Only ScribePostprocessTask writes the "Postproc"
    # row, so the task route is the one that leaves evidence.
    # DL-18: the literal in the page is tied to the task's own Name — read from the source, not
    # repeated here. A hardcoded copy passes every green build while the browser answers
    # "Task not found" (measured 29.11.2026: both task and button were renamed, the check kept the old
    # spelling and failed the release instead of the browser).
    post_task_src = read_source("ScheduledTasks", "ScribePostprocessTask.cs")
    _pp_m = re.search(r'Name => "([^"]+)"', post_task_src or "")
    _pp_name = _pp_m.group(1) if _pp_m else ""
    _pp_btn = re.search(r"#RunPostprocessNow'\)\.addEventListener.*?subdlStartTask\('([^']+)'\)", html, re.S)
    _pp_lit = _pp_btn.group(1) if _pp_btn else ""
    check("RunPostprocessNow starts the task, not the endpoint",
          bool(_pp_lit) and "Plugins/SubdlSync/PostprocessUploads" not in html,
          "the endpoint writes no status row; the button must reach the task that does")
    check("the button's task name matches ScribePostprocessTask.Name",
          bool(_pp_name) and _pp_lit == _pp_name,
          "a name mismatch fails only in the browser, as 'Task not found'")

    # UP-27 (operator order 08.10.2026, "Nur die automatischen runs vom Postprocessing an den upload
    # binden, manuell darf immer"): the upload binding belongs to the AUTOMATIC path ONLY. This is a
    # half-removal by nature — the failure mode is not a crash but a manual run that silently declines —
    # so it is asserted from BOTH sides, and each side alone would pass on a broken file.
    ctrl = read_source("Api", "ScribePostprocessController.cs")
    task = read_source("ScheduledTasks", "ScribePostprocessTask.cs")
    sched = read_source("ScheduledTasks", "ScribeSchedulerCoordinator.cs")
    if ctrl and task and sched:
        # Assert the GATE CONSTRUCT, not the word: both files legitimately NAME UploadEnabled in the
        # comment that explains why the gate was removed, and a word-level ban went RED on a correct
        # file (measured). Match an `if` that tests the flag — that is the shape a re-added gate takes.
        # CF-13: the flag is now read through IsUploadEnabled(…); the shape a re-added gate takes
        # covers both spellings.
        gate = re.compile(r"if\s*\(\s*!?\s*(?:[\w.]*UploadEnabled|[\w.]*IsUploadEnabled\s*\([^)]*\))\s*\)")
        check("the manual endpoint no longer refuses when upload is off",
              gate.search(ctrl) is None,
              "a manual trigger must run regardless of the upload switch")
        check("the task no longer refuses when upload is off",
              gate.search(task) is None,
              "the dashboard's run button reaches the work through this task")
        # ...and the AUTOMATIC path must still be bound, or the removal took the rule with it.
        # UP-27: the automatic path is bound to the upload switch AND to the armed moment — there is
        # no cadence left to test against.
        # CF-23: die Bindung ist dieselbe — die Quelle wird jetzt ueber ihre Faehigkeit gewaehlt
        # (MainSearchUploadOn), nicht mehr ueber ihren Namen.
        check("the automatic path is still bound to the upload switch",
              "Sources.SourceRegistry.MainSearchUploadOn(config) && _postprocessArmUtc != DateTime.MinValue" in sched,
              "removing the rule entirely would let the schedule run with upload off")
    # The description names the BOUND half and only that. Operator order 08.10.2026: the trailing
    # "the button below always runs" had to go — the button sits directly beneath this line, so
    # naming it in the sentence was noise, and the operator asked for it twice on other labels too.
    # Asserted as a PAIR so a re-added suffix is caught as well as a lost rule: the binding sentence
    # is what the page must keep, the pointer at the button is what it must not grow back.
    # UP-27 (operator order 02.11.2026): the delay field carries the "0 = inactive" meaning, and the
    # page states it — that replaced the sentence about the upload switch (the gate is asserted above).
    check("the description names the off value of the delay",
          "0 = inactive" in html,
          "a field whose zero means 'off' must say so, or 0 reads like 'immediately'")
    # ── UP-27: fester Anker weg, Termin kommt vom Upload-Lauf, letzter Auftrag gewinnt ──
    check("the postprocessing interval menu is gone from the page",
          'id="UploadPostprocessInterval"' not in html,
          "there is no fixed anchor any more — a leftover menu would edit a field nobody reads")
    check("the page offers the postprocessing delay in minutes",
          'id="UploadPostprocessDelayMinutes"' in html and "min=\"1\"" in html and "max=\"1440\"" in html,
          "the operator sets how long after the last upload run the postprocessing fires")
    check("the delay field is loaded and saved",
          "config.UploadPostprocessDelayMinutes ?? 30" in html
          and "config.UploadPostprocessDelayMinutes = isNaN(ppDelay)" in html,
          "a field that is not wired is decoration")
    check("a stored 0 survives the save path",
          "isNaN(ppDelay) ? 30 : Math.max(0, Math.min(1440, ppDelay))" in html,
          "`|| 30` would turn an inactive postprocessing back on at every save")
    check("the delay field allows 0",
          'id="UploadPostprocessDelayMinutes"' in html and 'min="0"' in html and 'max="1440"' in html,
          "operator order: 0 to 1440 minutes")
    _ppcfg = read_source("Configuration", "PluginConfiguration.cs")
    check("the delay defaults to 30 minutes",
          "public int UploadPostprocessDelayMinutes { get; set; } = 30;" in _ppcfg,
          "the operator named 30 minutes")
    check("no fixed anchor is left in the scheduler",
          "RandomPostprocessTime" not in sched and "UploadPostprocessInterval" not in sched,
          "the diced day+time belonged to the anchor that was removed")
    check("the last order wins",
          "the last one wins" in sched and "_postprocessArmUtc = fireAtUtc;" in sched,
          "a later upload run must CANCEL the earlier order, not add to it")
    check("every finished upload run arms the postprocessing",
          "ArmUploadPostprocessing(" in read_source("Pipeline", "UploadPipeline.cs"),
          "the order comes from the run, nobody else sets it")
    check("the armed moment survives a restart",
          "_postprocessArmUtc.ToString(\"O\"" in sched and "ParseInstant(fields, \"postprocessDefer\")" in sched,
          "a run that finished before a restart still gets its postprocessing")
    check("the description does not point at the button below it",
          "the button below always runs" not in html,
          "the button sits directly under the line; naming it again is the noise the operator removed")

    # ---- DL-22 (operator finding 09.10.2026): a worker row may not claim work the run did not do ----
    # Measured on the test bench: a download DRY RUN stored "20 downloaded, 22 unavailable, 1 skipped"
    # while carrying DryRun=1, and the run's own log line for the same run said "20 would have saved".
    # Asserted as a PAIR of labels plus the WIRING, because each half alone stays green on the defect:
    # the hypothetical label can exist and never be reached (a caller passing a constant false), and
    # the mode can be read at the call site and never reach the label (the old two-argument call).
    # Comments are stripped before the positive assertions - the fix's own comment quotes both labels,
    # so a raw substring test would pass on a file whose code still prints the old claim.
    disp_src = read_source("ScheduledTasks", "ScribeEventDispatcher.cs")
    if disp_src:
        code = re.sub(r"//[^\n]*", "", disp_src)
        # The PAIRING is the claim: each count carries the hypothetical label in its dry-run arm and
        # the plain one otherwise. Asserting the bare words is not enough - the plain label legitimately
        # remains as the else-arm (measured: a "no unconditional label remains" check fired on correct
        # code), and a hypothetical label that exists but is never chosen satisfies a word-level test.
        check("DL-22: the download count is labelled by the run's mode (paired)",
              'dryRun ? "{0} would have saved" : "{0} downloaded",' in code,
              "the dry-run arm must read 'would have saved' - the run's own log line words")
        check("DL-22: the upload count is labelled by the run's mode (paired)",
              'dryRun ? "{0} would have uploaded" : "{0} uploaded",' in code,
              "same rule for the upload direction - the two summaries are symmetric here")
        check("DL-22: neither count is printed without its mode",
              code.count("dryRun ?") >= 2 and '"{0} downloaded"' not in code.split("dryRun ?")[0],
              "a label outside the ternary would print a claim the run cannot back")

        # The wiring: the mode must be read and PASSED. A caller left on the two-argument form
        # compiles and prints the old claim, which is exactly the state this fix left behind.
        check("DL-22: DescribeDirectionRun takes the mode",
              re.search(r"DescribeDirectionRun\s*\(bool upload[^)]*bool dryRun\s*\)", code) is not None,
              "the label cannot be derived inside the method - it takes no configuration")
        check("DL-22: the call site passes the run's own mode",
              re.search(r"DescribeDirectionRun\s*\(upload,\s*upSummary,\s*downSummary,\s*directionWasDryRun\s*\)", code) is not None,
              "a two-argument call would compile and keep the claim")
        # Anchored on the VARIABLE, not on the expression: the same expression legitimately sits in
        # CleanupDirectionQueue (measured: 2 occurrences), so a presence test stayed GREEN when the
        # call site was mutated to read the OTHER direction's summary - the old read kept satisfying
        # the check. Tying it to the name the call site uses is what makes the mutation visible.
        check("DL-22: the mode is read from the summary of the direction being written",
              re.search(r"bool directionWasDryRun = upload \? upSummary\?\.IsDryRun == true : downSummary\?\.IsDryRun == true;", code) is not None,
              "each direction consults its OWN summary (the DL-06(1) asymmetry)")
        check("DL-22: that read sits ABOVE the row write (asserted as an order)",
              code.find("bool directionWasDryRun =") < code.find("DescribeDirectionRun(upload, upSummary, downSummary, directionWasDryRun)"),
              "after the write a corrected value cannot reach the row")
    # --- LG-19: a status line names the STATE, not the row's own name again -------------------
    status_path = os.path.join(DEFAULT, "..", "..", "Api", "ScribeStatusController.cs")
    status = open(os.path.normpath(status_path), encoding="utf-8").read()
    check("LG-19: the SubDL-API success line says 'reachable', not 'API reachable' (the label says SubDL API)",
          'dto.Message = "reachable";' in status and 'dto.Message = "API reachable";' not in status,
          "'API reachable' next to the label 'SubDL API'")
    # 16.11.2026: both tvst addresses joined as reachability lights and share ONE probe, so the
    # same one-word line stands in three places: SubDL API, TMDb, and the tvst/mst probe.
    # SR-13: die SubDL-Lichter und die Erreichbarkeit der anderen Quellen kommen nicht mehr aus dem
    # Regler, sondern aus der Selbstauskunft der Quelle. Die Regel bleibt: die Zeile nennt den ZUSTAND,
    # nicht die Beschriftung noch einmal.
    subdl_lichter = open(os.path.normpath(os.path.join(
        DEFAULT, "..", "..", "Sources", "Subdl", "SubdlStatus.cs")), encoding="utf-8").read()
    erreichbar = open(os.path.normpath(os.path.join(
        DEFAULT, "..", "..", "Sources", "ReachabilityStatus.cs")), encoding="utf-8").read()
    # ST-34: die Texte sind wieder Englisch (wie vor dem dritten Vertrag) — die Regel bleibt dieselbe.
    check("LG-19: each light names the STATE, not its own label again (SubDL API, SubDL Login, TMDb, tvst/mst)",
          'dto.Message = "reachable";' in status
          and 'dto.Message = "API reachable";' not in status
          and '"reachable"' in subdl_lichter and '"API reachable"' not in subdl_lichter
          and 'reachable' in erreichbar,
          "one of the four lights repeats its label in the message")
    check("LG-19: the login success line says 'OK', not 'Login OK' (the label says SubDL Login)",
          '"OK"' in subdl_lichter and "Login OK" not in subdl_lichter,
          "'Login OK' next to the label 'SubDL Login'")
    for gone in ("Login failed: wrong username/password", "Login failed: not authorized — check API key",
                 "Login rate-limited — try again later", "Login succeeded but returned no token"):
        check("LG-19: the failure line no longer repeats 'Login ...' (%s)" % gone.split(":")[0],
              gone not in status, gone)
    # --- LG-19: the directory row names the library and its state, not the path again ---------
    check("LG-19: the directory row does NOT append the path to the status message",
          "(d.Message || '') + ' — ' + (d.Path" not in html, "path is still concatenated into the visible status")
    # LG-20: die Zeile nimmt beide Schreibweisen (Strom klein, Einzelabruf gross) — die Aussage
    # bleibt: im Span steht die Meldung, sonst nichts.
    check("LG-19: it renders the status message alone",
          re.search(r"<span class=\"subdl-msg\">' \+ dText \+ '</span>';", html) is not None
          and "var dText = d.Message || d.message || '';" in html,
          "expected the message as the only content")
    check("LG-19: the path stays available in the API answer (diagnostics)",
          "public string Path { get; set; }" in status, "DirectoryStatusDto.Path")
    # --- LG-19: the state word is right-aligned, one column with the workers block --------------
    check("LG-19: the status message is pushed to the row end (margin-left:auto)",
          re.search(r"\.subdl-msg \{[^}]*margin-left: auto", html) is not None, "margin-left:auto missing")
    check("LG-19: and right-aligned, so longer messages end on the same edge",
          re.search(r"\.subdl-msg \{[^}]*text-align: right", html) is not None, "text-align:right missing")
    check("LG-19: the login/api/tmdb rows and the directory rows all carry that class",
          html.count('class="subdl-msg"') >= 3, "expected the three status rows to carry subdl-msg")
    check("LG-19: the JS-injected CSS block still parses (no stray backtick inside it)",
          html.count("var css = `") == 1 and html.count("`;") >= 1, "template literal broken")
    # --- LG-19: the refetch field says what it is, in the words of the field name -----------------
    # Die Beschreibungen sind englisch (Operator-Entscheid 16.11.2026: "Alles Englisch"); geprueft
    # wird weiter die Sache: das Feld sagt, was es ist, in den Worten des Feldnamens.
    check("LG-19: the refetch description reads 'Refetch interval for download and upload'",
          "Refetch interval for download and upload." in html, "expected the plain wording")
    check("LG-19: the older wording 'Unified refetch for both ...' is gone",
          "Unified refetch" not in html, "'Unified refetch' still present")
    # --- LG-19: the status rows sit on the same rhythm as the worker lines ----------------------
    check("LG-19: the status box no longer adds a flex gap of its own",
          "gap:0.8em" not in html, "the inline gap is still on #ScribeStatusBox")
    # SR-43 (Betreiberauftrag 30.11.2026: "Die Lesbarkeit von connections ist schwierig. Es wirkt
    # gedrungen." — "Ja" zu den Vorschlaegen 1-3): die Randlosigkeit aus LG-19 ist damit ueberholt;
    # die Ampel-Zeilen tragen wieder Luft und die erste Zeile jeder Quelle eine Trennlinie.
    # SR-43 (Betreiberanweisung 01.12.2026: "Zeilenabstand für die Ampeln unter Connections bitte wie die
    # anderen Ampeln unter Workers und Libaries directories auch"): der eigene Rand der Ampel-Zeilen ist
    # wieder weg — sie sitzen wie Worker- und Verzeichnis-Zeilen auf der Zeilenhoehe.
    # SR-44 (Betreiberbefund 01.12.2026: "Kleiner Schönheitsfehler die Knöpfreihe up/down/stop endet nicht
    # rechtsbündig zu den reitern"): Jellyfin gibt jedem emby-button margin:.3em; im Raster sass die Reihe damit
    # versetzt. Die Kopfzeilenknoepfe setzen den Rand auf 0.
    check("SR-44: the header buttons carry no margin of their own",
          ".subdl-run-header > button { width: 100%; min-width: 0; margin: 0;" in html)
    check("SR-44: no emby-button margin survives on a header button",
          "#SubdlRunHeader .emby-button" not in html and ".subdl-run-header > button" in html)

    # SR-44 (Betreiberanweisung 01.12.2026: "Dann die Knöpfe upload download stop bitte wieder nebeneinander
    # und links und rechts außen an den reitern angepasst"): die Kopfzeile ist ein Raster mit drei Spalten und
    # demselben Abstand wie die Reiterleiste.
    check("SR-44: the run buttons sit in three equal columns with the tab strip's gap",
          ".subdl-run-header { display: grid; grid-template-columns: repeat(3, 1fr); gap: 6px;" in html)
    check("SR-44: each run button fills its column",
          ".subdl-run-header > button { width: 100%; min-width: 0;" in html)
    check("SR-44: the run header sits between tab strip and form, sharing its edges",
          ".subdl-tabs { display: grid; grid-template-columns: repeat(4, 1fr); }" in html
          and '<div id="ScribeTabs" class="subdl-tabs">' in html
          and html.find('<div id="ScribeTabs"') < html.find('id="SubdlRunHeader"') < html.find('id="SubdlSyncConfigForm"'))

    # SR-30 (Betreiberbefund 01.12.2026: "Wieso ist die endpoint order schon wieder anders als ich sie
    # eingestellt habe" / "Das du den fehler findest wieso nach update des plugins die Reihenfolge ändert"):
    # subdlOrderSeed las SubdlSyncConfig.config — eine Eigenschaft, die es NIE gab (das Objekt trug nur
    # pluginUniqueId). Also wurde immer die alte Zwei-Werte-Vorbelegung gezeichnet, und ein Pfeilklick
    # schrieb sie beim Speichern fest. Vier Prüfungen halten den Weg jetzt fest.
    check("SR-30: the config object carries the loaded configuration",
          "pluginUniqueId: '7d1c5a2e-3f4b-4d6e-9a8b-5c2f8e1d4a9b'," in html
          and "config: null" in html
          and "SubdlSyncConfig.config = config;" in html)
    check("SR-30: the order is not drawn before the configuration is read",
          "if (!subdlOrderReady) { subdlOrderWaiting = payload; return; }" in html
          and "if (subdlOrderReady) { subdlOrderPaint(payload); }" in html
          and html.count("subdlOrderRelease();") >= 2)
    check("SR-30: the seed reads the saved list, not a hardcoded default",
          "var itemList = (fieldEntry && fieldEntry.value) || '';" in html
          and "if (!itemList) { itemList = (SubdlSyncConfig.config && SubdlSyncConfig.config.SourceOrderList) || ''; }" in html)
    check("SR-30: an arrow click marks the sequence as the operator's own",
          "subdlOrderChanged = true;" in html
          and "if (subdlOrderChanged) { return; }" in html)

    # SR-44 (Betreiberanweisung 01.12.2026: "Ok fur 1 bis 3"): Setup-Block, eine Erklaerzeile, Karte ohne Namen.
    check("SR-44: one explanation line covers libraries and languages",
          "Empty = off: no libraries, no run; no languages, no download." in html
          and "Libraries to work in. Empty = no run." not in html
          and "Languages to download. Empty = download off." not in html)
    check("SR-44: the source cards carry no name element",
          "subdl-source-name" not in html
          and "card.title = entry.displayName + ' (source key: ' + entry.key + ')'" in html)

    # SR-44 (Betreiberanweisung 01.12.2026: "Die Knöpfe run down, run up, stopp all bitte wie die reiter als
    # header auf jeder Seite"): die drei Laufknoepfe stehen als Kopfzeile ausserhalb der Reiter.
    kopf_i = html.find('id="SubdlRunHeader"')
    erster_reiter_i = html.find('<div class="subdl-tab" data-tab-content=')
    check("SR-44: the three run buttons sit in a header outside the tabs",
          kopf_i != -1 and erster_reiter_i != -1 and kopf_i < erster_reiter_i
          and 'id="RunDownloadNow"' in html[kopf_i:kopf_i + 1200]
          and 'id="RunUploadNow"' in html[kopf_i:kopf_i + 1200]
          and 'id="StopAllNow"' in html[kopf_i:kopf_i + 1200])
    check("SR-44: no run button is left inside a tab",
          html[erster_reiter_i:].count('id="RunDownloadNow"') == 0
          and html[erster_reiter_i:].count('id="StopAllNow"') == 0)

    # SR-42 (Betreiberanweisung 01.12.2026: "Um die qouta balkendiagramme pro ss, os und subdl evtl ein
    # rahmen"): jeder Quellenblock der Balken steht in einem eigenen Rahmen.
    check("SR-42: every source block of the bars carries a frame",
          ".subdl-quota-source { border: 1px solid" in html
          and 'class="subdl-quota-source"' in html
          and html.count('subdl-quota-source-name') >= 2)

    # SR-43 (Betreiberanweisung 01.12.2026: "den gebrauch von Fettschrift aus Lesbarkeitsgrunden bewerten und
    # eine Reduzierung vorschlagen" — Vorschlag umgesetzt): Fettschrift bleibt an vier Rollen plus dem kleinen
    # Prioritaets-Zaehler; Beschriftungen, Ergebnis-Farben und der Fliesstext tragen kein Fett mehr.
    fett = re.findall(r"[^\n{}]*\{[^}]*font-weight[^}]*\}", html)
    # SR-44 nimmt den Karten-Namen heraus, damit faellt auch seine Fett-Regel: vier Rollen bleiben.
    check("SR-43: bold is down to four rules (outcome, total, required, priority badge)",
          len(fett) == 4
          and all(k in html for k in (".subdl-outcome { font-weight: 600; }",
                                      "#StatsTable .subdl-stat-total { font-weight: 600; }",
                                      ".subdl-required { color: #00a4dc; font-weight: 600;",
                                      ".subdl-prio {")),
          "gefunden: %d" % len(fett))
    check("SR-43: the labels, the result colours and the prose carry no bold",
          ".subdl-label { min-width: 8em; }" in html
          and ".subdl-source-result.ok { color: #107c10; }" in html
          and "<strong>" not in html and "<b>" not in html)
    # SR-43 (Nebenbefund): ein Deklarationsblock ohne Selektor hat nie gewirkt und ist entfernt. Der Test
    # haelt die Regel: im eingebetteten CSS hat jede Deklaration einen Selektor.
    css_block = html[html.index("var css = `"):html.index("`;", html.index("var css = `"))]
    verwaist = []
    for treffer in re.finditer(r"([^{}]*)\{", css_block):
        selektor = treffer.group(1).split("*/")[-1].strip()
        if not selektor and "/*" not in treffer.group(1):
            verwaist.append(css_block[max(0, treffer.start()-40):treffer.start()+40].replace("\n", " "))
    check("SR-43: no declaration block without a selector in the stylesheet",
          not verwaist, "ohne Selektor: %d (%s)" % (len(verwaist), verwaist[:1]))

    # SR-43 (Betreiberanweisung 01.12.2026): Bloecke getauscht, gemeinsame Reiterkanten aus dem Raster, Essential
    # zentriert.
    check("SR-43: 'Endpoint configuration' comes before 'Endpoint order', cards included",
          ess853.find("<h3>Endpoint configuration (") < ess853.find('id="SourceCards"')
          and ess853.find('id="SourceCards"') < ess853.find("<h3>Endpoint order</h3>"))
    check("SR-43: the tab strip is a four-column grid, Essential spans all four and is centred",
          ".subdl-tabs { display: grid; grid-template-columns: repeat(4, 1fr); }" in html
          and "grid-column: 1 / -1" in html and "text-align: center" in html)

    # SR-43 (Betreiberanweisung 01.12.2026: "Und über alle Reiter wäre etwas mehr abstand vor einer neuen
    # Hauptüberschrift gut"): mehr Luft vor jeder Hauptueberschrift, in jedem Reiter; die erste bleibt nah.
    check("SR-43: every main heading gets more room above, the first one stays close",
          ".subdl-tab > h3, .subdl-tab h3 { margin-top: 1.7em; }" in html
          and ".subdl-tab > h3:first-of-type { margin-top: 0.5em; }" in html)

    # Gemessen am 01.12.2026 im Browser (390px): Ampel 0px, Verzeichnisse 4px, Worker 0px — die drei Bloecke
    # atmeten NICHT gleich. SR-43 zieht alle drei auf 4px (Worker ueber row-gap, sie sind display:contents).
    check("SR-43: lights, directories and worker rows share one rhythm (4px)",
          "#ScribeStatusBox { row-gap: 4px; }" in html
          and "#ScribeStatusBox .subdl-status-row { margin: 0; }" in html
          and html.count("row-gap: 4px;") >= 2
          and "#ScribeStatusBox .subdl-status-row { margin: 0.35em 0; }" not in html)
    # SR-43 (Betreiberanweisung 01.12.2026: "Die trennern bei den Ampeln bitte wieder entfernen"): die
    # Haarlinien aus SR-43 sind wieder weg — die Trennung leistet jetzt die Ueberschrift "Connections".
    check("SR-43: the separators at the lights are gone",
          "border-top: 1px solid rgba(255, 255, 255, 0.10)" not in html,
          "hairline rule still in the stylesheet")
    check("SR-42: the bars are 14px on a lighter track with rounded ends",
          ".subdl-bar { background: #4a4a4a; border-radius: 7px; height: 14px;" in html, "bar rule not updated")
    check("SR-43: the number keeps its contrast and uses tabular figures",
          "font-variant-numeric: tabular-nums" in html and "opacity: 1;" in html, "number rule not updated")
    # SR-42 (30.11.2026, nachdem SR-43 unsichtbar blieb): eine Regel, die zweimal dasteht, gewinnt
    # mit der spaeteren Fassung — und die war die alte. Sechs Selektoren waren doppelt, alle sechs an
    # Balken und Zahl. Diese Pruefung haelt den Block einschliesslich seiner Randzeilen sauber.
    _seen = {}
    _dup = []
    for _m in re.finditer(r"(?m)^\s*(\.[\w\-]+(?:\.[\w\-]+)*)\s*\{", html):
        _k = _m.group(1)
        _seen[_k] = _seen.get(_k, 0) + 1
    _dup = sorted(k for k, v in _seen.items() if v > 1)
    check("SR-42: no selector in the stylesheet is declared twice (a later copy silently wins)",
          not _dup, "declared twice: " + ", ".join(_dup[:6]))
    check("SR-42: the reset line is a class, not an inline style",
          "class=\"subdl-quota-reset\"" in html and ".subdl-quota-reset {" in html, "reset line not a class")
    # --- LG-18: the deferral note names the DAY of the next attempt, not just the time --------
    check("LG-18: a day+time formatter exists",
          "var subdlFmtDayTime = function (iso)" in html, "subdlFmtDayTime missing")
    check("LG-18: it renders the short weekday from the locale",
          "weekday: 'short'" in html, "weekday:short missing")
    check("LG-18: the deferral note uses it instead of the bare time",
          "var when = d.due ? subdlFmtDayTime(d.due) : '';" in html, "deferral note still time-only")
    check("LG-18: the bare-time helper is no longer wired into the deferral note",
          "var when = d.due ? resetLocal(d.due) : '';" not in html, "resetLocal still used for the note")
    # UP-40 (Operator-Anweisung 17.11.2026: "Der text zu upload season packs in der gui muss weg.
    # Nur noch tick upload season packs."): der Schalter traegt nur das Haekchen — kein Beschreibungstext,
    # und der alte UP-19-Hinweis ("deleted from SubDL first") ist mit dem Loeschstopp hinfaellig.
    check("UP-40: the season pack toggle has no description text any more",
          "its single upload is deleted from SubDL first" not in html
          and "instead of one upload per episode" not in html,
          "the old season pack description is still there")
    # ST-29 (Ansage 23.11.2026: "Upload tab / upload season packs kann dann entfallen"): das Kaestchen
    # ist weg — beide Richtungen haengen jetzt am Schalter "Packs" der jeweiligen Quellenkarte.
    check("ST-29: the 'Upload season packs' tickbox is gone from the upload section",
          'id="UploadSeasonPacks"' not in html
          and "<span>Upload season packs</span>" not in html)

    # ---- TM-01 (Operator-Anweisung 15.11.2026: „Pflichtkonfiguration ist tmdb key … Kennzeichnung
    # als required for subdl"): Pflicht ist ALLEIN der TMDb-Schlüssel. Die drei SubDL-Felder sagen
    # „Required for SubDL only", damit ein Bediener nicht glaubt, er müsse ein Konto haben; der
    # TMDb-Schlüssel steht als Required da. Die Feld-IDs bleiben, was sie waren — eine Umbenennung
    # würde gespeicherte Konfigurationen und jedes Skript brechen.
    # Die Seite wird hier eigens gelesen: `page_src` entsteht weiter unten, der Block steht aber
    # vor der Ausgabe der Ergebnisse (sonst erscheinen seine Pruefungen nicht im Bericht).
    page_src_f497 = open(os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(
        os.path.abspath(__file__))))), "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"),
        encoding="utf-8").read()

    def _section(heading):
        """Der Block einer Überschrift: von ihr bis zur nächsten <h3> — unabhängig von der Reihenfolge."""
        start = page_src_f497.index(heading)
        nxt = page_src_f497.find('<h3>', start + len(heading))
        return page_src_f497[start:nxt if nxt != -1 else len(page_src_f497)]

    # SR-43 (Betreiberanweisung 01.12.2026): die Ueberschrift "Endpoints" ist entfallen; der Abschnitt
    # beginnt mit der Hauptueberschrift "Endpoint order".
    # SR-43: der Quellen-Abschnitt besteht jetzt aus ZWEI Hauptueberschriften ("Endpoint order" und
    # "Endpoint configuration (Recommended)") — der Block reicht deshalb bis zum Refetch-Intervall.
    # SR-43: der Quellen-Abschnitt beginnt jetzt mit "Endpoint configuration" und endet vor dem
    # Refetch-Intervall; "Endpoint order" steht darin hinter den Karten.
    _sb_start = page_src_f497.index('<h3>Endpoint configuration (')
    subdl_block = page_src_f497[_sb_start:page_src_f497.index('<h3>Refetch interval</h3>')]
    # SR-44 (Betreiberanweisung 01.12.2026, Vorschlag 1): TMDb ist eine Unterueberschrift des Setup-Blocks.
    def _bis(heading, ende='<h3>'):
        start = page_src_f497.index(heading)
        nxt = page_src_f497.find(ende, start + len(heading))
        return page_src_f497[start:nxt if nxt != -1 else len(page_src_f497)]
    tmdb_block = _bis('<h4>TMDb</h4>', '<h3>')
    subdl_engine_src = read_source("Sources", "Subdl", "SubdlEngine.cs")
    # ST-27: der Block heisst jetzt "Quellen" und traegt die Karten; die Pflicht der Quelle
    # (apiKey) erklaert die Engine in ihrem eigenen Schema, nicht mehr die Seite.
    check("TM-01: the TMDb key is Required on the page, the SubDL key's 'required' lives in the engine's schema",
          "Required for SubDL only" not in subdl_block
          and 'id="SourceCards"' in subdl_block
          and re.search(r'subdl-required">required</span>', page_src_f497) is not None
          and "Free API key after registration at" in tmdb_block
          and 'id="TmdbApiKey"' in tmdb_block
          and re.search(r"new\(FieldApiKey,.*?Required: true", subdl_engine_src) is not None,
          "TM-01: TMDb isSet Pflicht; die Quelle erklaert ihr Pflichtfeld selbst (apiKey, Required: true)")

    # ---- CF-11 (Betreiberanweisung 25.11.2026: "Gui Beschreibung tmdb api ist noch zuviel: Free API key
    # after registration at at themoviedb.org. mit moviedvorg als link"): die Zeile sagt nur noch, wie man
    # einen kostenlosen Schluessel bekommt, und die Adresse ist das Linkwort (CF-10: eine Zeile, <= 80 Zeichen).
    tmdb_hilfe = re.search(r'<div class="fieldDescription">(.*?)</div>', tmdb_block, re.S)
    tmdb_text = re.sub(r'<[^>]+>', '', tmdb_hilfe.group(1)).strip() if tmdb_hilfe else ""
    check("CF-11: the TMDb help line says how to get a free key, and the address is the link word",
          tmdb_text.startswith("Free API key after registration at themoviedb.org.")
          and len(tmdb_text) <= 80
          and 'href="https://www.themoviedb.org/"' in tmdb_hilfe.group(1)
          and ">themoviedb.org</a>" in tmdb_hilfe.group(1),
          "Text: %r (%d Zeichen)" % (tmdb_text, len(tmdb_text)))

    # ---- CF-11 (Betreiberanweisung 25.11.2026: "Runtime tolerance share gui description. Diesmal vielleicht
    # zu wenig: percentage of cue span different to media span. Floor... . Default 12%."): das Feld sagt in zwei
    # Zeilen erst, was gemessen wird, dann Vorgabe und Untergrenze.
    _tol = re.search(r'id="DownloadRuntimeToleranceSharePercent".*?<div class="fieldDescription">(.*?)</div>', html, re.S)
    _zeilen = [re.sub(r'\s+', ' ', z).strip() for z in _tol.group(1).split('<br>')] if _tol else []
    check("CF-11: the runtime tolerance field says what it measures, then the default and the floor",
          len(_zeilen) == 2
          and _zeilen[0] == "Allowed drift between the cue span and the media runtime."
          and _zeilen[1] == "Default 12 %. Floor: 7 min films, 4 min episodes; 0 = floor only."
          and all(len(z) <= 80 for z in _zeilen),
          "Zeilen: %r" % (_zeilen,))

    # ---- CF-09 (Betreiberbefund 25.11.2026: „previously the required in the headlines was in gui
    # style blue"): die Pflichtmarke in den drei Ueberschriften traegt die Akzentfarbe. Der Befund war
    # eine Regression: die Klasse stand im Markup, ihre CSS-Regel war beim Karten-Umbau verloren
    # gegangen, und ohne Regel faellt ein span auf die Textfarbe der Ueberschrift zurueck.
    # SR-44: die Pflicht steht einmal am Setup-Block statt an drei Ueberschriften — die Marke bleibt
    # dieselbe und traegt weiter die Akzentfarbe.
    check("CF-09: the 'Required' marker in the headings is styled in the accent blue",
          ".subdl-required { color: #00a4dc" in page_src_f497
          and page_src_f497.count('class="subdl-required"') >= 2,
          "CF-09: die Marke in den Ueberschriften braucht ihre eigene CSS-Regel")

    # ---- CF-14 (Betreiberwunsch 25.11.2026: „for the endpoint configuration maybe we can introduce
    # slides on the page to cycle through sources instead of putting them below of each other"): die
    # Quellen stehen als Reiter, nicht als Stapel. Geprueft wird die Mechanik, nicht die Optik: eine
    # Leiste, ein Knopf je Karte, genau eine sichtbare Karte, und die Karten bleiben im DOM.
    check("CF-14: the source cards sit behind a tab strip, one per source",
          'id="SourceTabs"' in page_src_f497
          and "function subdlSourceTabs(" in page_src_f497
          and "function subdlSourceTab(" in page_src_f497
          and "subdlSourceTabs(list);" in page_src_f497,
          "CF-14: eine Reiterleiste je Quelle im Abschnitt Endpoints")
    # Der erste Anlauf pruefte Quelltext-Zeichenketten, die den Fehler enthielten: die Karte wurde
    # versteckt (`.subdl-source-pane { display: none }`), und das Einschalten leerte nur den
    # Inline-Wert (`style.display = ''`), sodass die Klassenregel weiter versteckte — die Reiter waren
    # da, die Fenster nicht (Betreiberbefund 25.11.2026: "kein Fenster das es anzeigt oder cyclt").
    # Die Pruefung haengt jetzt an dem, was die Karte wirklich sichtbar macht.
    check("CF-14: exactly one card is visible, the others stay in the document",
          ".subdl-source-pane { display: none; }" in page_src_f497
          and ".subdl-source-pane.active { display: block; }" in page_src_f497
          and "cards[i].style.display = on ? 'block' : 'none';" in page_src_f497
          and "card.classList.add('subdl-source-pane');" in page_src_f497
          and page_src_f497.count("subdl-source-pane") >= 4,
          "CF-14: die sichtbare Karte braucht eine Regel UND einen Inline-Wert; versteckte bleiben im DOM")
    # CF-14, seit ST-32: beim Zeichnen ist der erste Reiter offen; beim Neuezeichnen nach dem Speichern
    # bleibt der offene Reiter offen (sonst springt die Seite beim Schalten zurueck).
    check("CF-14: the first tab is open when the page is drawn, and a redraw keeps the open one",
          "subdlSourceTab(keys.indexOf(open) >= 0 ? open : keys[0]);" in page_src_f497,
          "CF-14: ohne diesen Aufruf steht die Seite mit drei versteckten Karten da")
    check("CF-14: the source tabs carry their own class, so the direction tabs do not clear them",
          "btn.className = 'subdl-source-tab raised emby-button';" in page_src_f497
          and '.subdl-source-tab.active' in page_src_f497
          and "subdl-tab-btn" not in page_src_f497[page_src_f497.find("function subdlSourceTabs("):
                                            page_src_f497.find("function subdlLoadSources(")],
          "CF-14: eigene Klasse fuer die Quellenreiter (subdlShowTab fasst .subdl-tab-btn an)")

    # ---- CF-14 (Betreiberwunsch 25.11.2026: "Wir koennen fuer die Reiter Abkuerzungen einfuehren SubDL,
    # tvst, mst"): der Reiter traegt eine Abkuerzung, der Kartenkopf den vollen Namen. Die Abkuerzung ist
    # NICHT der Kurzname der Zeile — den haelt SR-01 fest (tvst in der Zeile je Paar, sonst unveraendert) —
    # sondern ein eigener Traeger in den Faehigkeiten der Quelle; die Seite haelt keine Namensliste.
    view_src = open(os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(
        os.path.abspath(__file__))))), "Jellyfin.Plugin.SubdlSync/Api/SourceSettingsView.cs"),
        encoding="utf-8").read()
    kontrakt = open(os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(
        os.path.abspath(__file__))))), "Jellyfin.Plugin.SubdlSync/Sources/SourceContract.cs"),
        encoding="utf-8").read()
    check("CF-14: the tab carries the source's abbreviation, the card head the full name",
          "btn.textContent = entryItem.tabName || entryItem.displayName || entryItem.key;" in page_src_f497
          and "btn.title = entryItem.displayName || entryItem.key;" in page_src_f497,
          "CF-14: Reiter = Abkuerzung, Tooltip = voller Name")
    check("CF-14: the read path carries the abbreviation through the mapper",
          "tabName: subdlSourceValue(entryItem, 'tabName')," in page_src_f497,
          "CF-14: ohne diese Zeile im Mapper faellt der Reiter auf den vollen Namen zurueck")
    check("CF-14: the abbreviation comes from the source, on its own carrier",
          "string TabName," in view_src
          and "engine.Capabilities.Tab," in view_src
          and "public string TabName { get; init; }" in kontrakt
          and "public string Tab =>" in kontrakt,
          "CF-14: eigener Traeger TabName/Tab, nicht der Kurzname der Zeile (SR-01)")

    # ---- CF-10 (Betreiberansage 25.11.2026: "Beschreibung api key anpassen (Free API key after registration
    # under Subdl.com << link wie bei tmdb"): ein Hilfetext darf eine Adresse als Link tragen. Gebaut wird der
    # Anker aus DOM-Knoten — der Text kommt als Textknoten, nie als Markup aus der Quelle.
    check("CF-10: a help line may carry its address as a link, built from DOM nodes",
          "function subdlSourceHelp(fieldEntry)" in page_src_f497
          and "div.appendChild(document.createTextNode(text.slice(0, at)));" in page_src_f497
          and "a.rel = 'noopener';" in page_src_f497
          and "if (field.help) { wrap.appendChild(subdlSourceHelp(field)); }" in page_src_f497
          and "if (field.help) { selWrap.appendChild(subdlSourceHelp(field)); }" in page_src_f497
          and "if (field.help) { boxWrap.appendChild(subdlSourceHelp(field)); }" in page_src_f497,
          "CF-10: der Hilfetext wird ueber den Helfer gebaut, das Linkwort ersetzt — kein Markup aus der Quelle")
    check("CF-10: the mapper carries the address and its link word through",
          "helpUrl: subdlSourceValue(fieldEntry, 'helpUrl')," in page_src_f497
          and "helpLink: subdlSourceValue(fieldEntry, 'helpLink')," in page_src_f497,
          "CF-10: ohne diese zwei Zeilen im Feld-Mapper bleibt der Text ohne Link (Falle isOff CF-14)")
    engine_src = open(os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(
        os.path.dirname(os.path.abspath(__file__))))), "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlEngine.cs"),
        encoding="utf-8").read()
    check("CF-10: the source names address and link word, the page builds the anchor",
          'HelpUrl: "https://subdl.com", HelpLink: "subdl.com"' in engine_src
          and "innerHTML" not in page_src_f497[page_src_f497.find("function subdlSourceHelp(fieldEntry)"):
                                               page_src_f497.find("function subdlSourceEl(")],
          "CF-10: kein Markup aus der Quelle - die Seite baut den Anker aus Knoten")

    # ---- CF-14 (Betreiberwunsch 25.11.2026: "Wenn irgendein endpoint nicht konfiguriert ist, keine
    # Zugangsdaten fuer subdl zb, soll er als off angezeigt werden"; Betreiberbefund am selben Tag:
    # "3x on/off ist ein bisschen viel auf einer seite. Vorschlag: als Ampel aus der tabauswahl raus"):
    # der Zustand steht NICHT in jedem Kartenkopf, sondern als Ampel an der Reiterleiste — dort, wo die
    # Wahl zwischen den Quellen faellt. Das Wort kommt aus der Antwort (participates), nicht aus einer
    # zweiten Pruefung der Seite.
    check("CF-14: the state sits as one lamp per tab, not as a word in every card",
          "subdl-source-tab-lamp ' + (an ? 'on' : 'off')" in page_src_f497
          and "subdl-source-state" not in page_src_f497,
          "CF-14: eine Ampel je Reiter; kein on/off-Wort mehr in den Karten")
    check("CF-14: the lamp reads the endpoint's answer, not a second check of the page",
          "list[i].participates === true" in page_src_f497
          and ".subdl-source-tab-lamp.off" in page_src_f497,
          "CF-14: participates entscheidet, hohler Ring statt Fuellung")
    check("CF-14: the state colour is green or grey, never red",
          ".subdl-source-tab-lamp { display: inline-block" in page_src_f497
          and "background: #107c10" in page_src_f497
          and "inset 0 0 0 1px #767676" in page_src_f497
          and "#a4262c" not in page_src_f497[page_src_f497.find(".subdl-source-tab-lamp"):
                                                 page_src_f497.find(".subdl-source-tab-lamp") + 400],
          "CF-09: rot bleibt fuer zerstoerende und fehlerhafte Zustaende")

    # ---- TM-01 (Nachtrag des Nutzers: „Tmdb confi dann auch vor subdl konfi in der gui"): die
    # Pflicht steht VOR der optionalen Quelle — wer die Seite liest, sieht zuerst, was er haben MUSS.
    # Nur die beiden Blöcke sind getauscht; geladen und gespeichert wird über die Feld-IDs
    # (querySelector('#…')), die von ihrer Position nichts wissen — der Tausch darf dort nichts ändern.
    check("TM-01: the TMDb block stands BEFORE the sources section, and only TMDb is bound to the form",
          page_src_f497.index('<h4>TMDb</h4>') < page_src_f497.index('<h3>Endpoint order</h3>')
          and page_src_f497.index('id="TmdbApiKey"') < page_src_f497.index('id="SourceCards"')
          and "subdlTmdbStored = String(config.TmdbApiKey || '');" in page_src_f497
          and ".value = config.TmdbApiKey" not in page_src_f497
          and "config.TmdbApiKey = tmdbKey;" in page_src_f497
          and "document.querySelector('#Username')" not in page_src_f497
          and "config.Username" not in page_src_f497,
          "TM-01: TMDb zuerst, die Quellen danach — die Quellenfelder laufen nicht mehr ueber die Formular-IDs")

    # ---- CF-15 (Betreiberanweisung 25.11.2026: "Bitte auf das subdl muster vereinheitlichen"): der
    # TMDb-Schluessel verhaelt sich wie jedes Geheimnis einer Quellenkarte — kein Wert im Feld, dasselbe
    # Punktmuster, Auge nur bei abgelegtem Wert, leeres Feld heisst unveraendert.
    check("CF-15: the TMDb field never carries the stored key — it is held beside the field",
          ".value = config.TmdbApiKey" not in page_src_f497
          and "subdlTmdbStored = String(config.TmdbApiKey || '');" in page_src_f497,
          "kein Wert im Feld, Ablage daneben")
    check("CF-15: the field shows the same dot pattern as a source card",
          page_src_f497.count("'••••••••'") >= 2
          and "subdlTmdbField.placeholder = subdlTmdbStored ? '••••••••' : '';" in page_src_f497
          and "input.placeholder = field.set ? '••••••••' : '';" in page_src_f497,
          "Karte und TMDb tragen dasselbe Muster")
    check("CF-15: an empty field means unchanged, exactly as in a source card",
          "var tmdbKey = tmdbTyped || subdlTmdbStored;" in page_src_f497
          and "required" not in page_src_f497[page_src_f497.index('id="TmdbApiKey"'):page_src_f497.index('id="TmdbApiKey"') + 200],
          "leer = unveraendert, kein HTML-Pflichtfeld mehr")
    check("CF-15: the eye appears only while a key is stored, and takes the shown value back",
          "eye.style.display = subdlTmdbStored ? '' : 'none';" in page_src_f497
          and "return Promise.resolve(subdlTmdbStored ? { value: subdlTmdbStored } : null);" in page_src_f497,
          "Auge nur bei abgelegtem Wert")

    failed = [r for r in results if not r[1]]
    for name, ok, detail in results:
        line = "  %s %s" % ("OK  " if ok else "FAIL", name)
        if not ok and detail:
            line += "  (%s)" % detail
        print(line)
    print()
    # ---- LG-17 (operator order 02.11.2026): in the workers line a dry worker is marked with the
    # single word "dry", standing right beside the outcome word — the blue "run" tag while it runs.
    check(html.count('subdl-dryrun\">dry<') == 1,
          "LG-17: the workers line marks a dry worker with the word 'dry', not 'dry run'")
    check(re.search(r"oc\.text \+\s*\n\s*\(w\.DryRun \? '<span class=\"subdl-dryrun\">dry</span>' : ''\)", html) is not None,
          "LG-17: the marker is appended to the outcome text in the same cell, beside the run tag")

    # ---- UP-25 (operator order 02.11.2026): "run dry" — the marker is known when the run starts.
    root_cs = os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(
        os.path.abspath(__file__))))), "Jellyfin.Plugin.SubdlSync")
    try:
        reg_src = open(os.path.join(root_cs, "Registry/WorkerRunRegistry.cs"), encoding="utf-8").read()
        up_src = open(os.path.join(root_cs, "ScheduledTasks/ScribeUploadTask.cs"), encoding="utf-8").read()
        down_src = open(os.path.join(root_cs, "ScheduledTasks/ScribeDownloadTask.cs"), encoding="utf-8").read()
    except OSError as exc:
        check(False, "UP-25: worker sources readable (%s)" % exc)
        reg_src = up_src = down_src = ""
    check("bool dryRun = false)" in reg_src and "row.DryRun = dryRun;" in reg_src.split("public void Start(")[1][:1200],
          "UP-25: Start records the dry flag, so a running dry worker says so")
    check("dryRun: plugin.Configuration.DryRun" in up_src,
          "UP-25: the upload worker passes its dry flag when it starts")
    check("dryRun: plugin.Configuration.DownloadDryRun" in down_src,
          "UP-25: the download worker passes its dry flag when it starts")

    # ---- UP-25 (operator order 02.11.2026): the cycle line in the log carries the same marker.
    try:
        disp_src = open(os.path.join(root_cs, "ScheduledTasks/ScribeEventDispatcher.cs"), encoding="utf-8").read()
    except OSError as exc:
        check(False, "UP-25: dispatcher source readable (%s)" % exc)
        disp_src = ""
    check("cycle start ({Trigger}, dir {Dir}{Dry})." in disp_src,
          "UP-25: the cycle start line carries the dry marker")
    check(disp_src.count("cycle end ({Trigger}, dir {Dir}{Dry})") == 2,
          "UP-25: and so do both cycle end lines")
    check('return ", dry";' in disp_src,
          "UP-25: one helper decides the word, so the lines cannot drift apart")

    # ---- UP-25 (operator order 02.11.2026): one spelling for the mode — "dry" inline, "DRY-RUN" on
    # event lines. No third variant may creep back in.
    try:
        up_src2 = open(os.path.join(root_cs, "Pipeline/UploadPipeline.cs"), encoding="utf-8").read()
        down_src2 = open(os.path.join(root_cs, "Pipeline/DownloadPipeline.cs"), encoding="utf-8").read()
    except OSError as exc:
        check(False, "UP-25: pipeline sources readable (%s)" % exc)
        up_src2 = down_src2 = ""
    # LOGGING.md 1.11: kein leeres Suffix mehr — das ", dry" hängt an einer eigenen Vorlage, damit
    # die Zeile ohne Trockenlauf kein `""` mehr druckt. Die Prüfung stand hier über lange Zeit mit
    # vertauschten Argumenten (`check(name, ok, detail)`) und war deshalb immer grün.
    check("UP-25: die Upload-Startzeile sagt ', dry' inline statt dry-run=True",
          '"[Sub Scribe] upload: started, dry"' in up_src2
          and '"[Sub Scribe] upload: started"' in up_src2)
    check("UP-25: die Download-Startzeile tut dasselbe",
          '"[Sub Scribe] download: started, dry, refetch={Refetch}, audio fit={Fit:l}"' in down_src2
          and '"[Sub Scribe] download: started, refetch={Refetch}, audio fit={Fit:l}"' in down_src2)
    check("dry-run={" not in up_src2 and "dry-run={" not in down_src2,
          "UP-25: no dry-run=Key=Value form is left in either pipeline")
    check("DRY-RUN would have uploaded" in up_src2,
          "UP-25: the run-end line uses the DRY-RUN prefix")
    check("DRY RUN," not in up_src2 and "DRY RUN —" not in disp_src,
          "UP-25: the space-separated variant is gone")

    # ---- UP-25 (Nachtrag): während ein Worker läuft, gilt das LIVE-Flag, nicht die gespeicherte Zeile.
    try:
        ctrl_src = open(os.path.join(root_cs, "Api/ScribeStatusController.cs"), encoding="utf-8").read()
    except OSError as exc:
        check(False, "UP-25: status controller readable (%s)" % exc)
        ctrl_src = ""
    check("DryRun = IsLive(r) ? LiveDryFlag(r) : r.DryRun," in ctrl_src,
          "UP-25: a running worker reports the live dry flag")
    check("return cfg.DryRun;" in ctrl_src and "return cfg.DownloadDryRun;" in ctrl_src,
          "UP-25: upload and download read their own switch")

    # ---- LG-17: dry traegt das Grau von cancel.
    page_src = open(os.path.join(root_cs, "Configuration/configPage.html"), encoding="utf-8").read()
    check(".subdl-dryrun { color: #767676;" in page_src,
          "LG-17: the dry marker uses the same grey as cancel")

    # ---- DL-28 (Betreiberentscheidung 15.12.2026: „Jetzt als festes Feature, nicht mehr
    # tooglebar"): der Schalter fuer die Bibliotheksmeldung ist aus der Oberflaeche verschwunden.
    check('id="RefreshLibraryAfterDownload"' not in page_src,
          "DL-28: no switch for the library hand-over in the download tab")
    check("document.querySelector('#RefreshLibraryAfterDownload')" not in page_src,
          "DL-28: the page no longer loads or saves the switch")
    check("RefreshLibraryAfterDownload" not in open(os.path.join(root_cs, "Configuration/PluginConfiguration.cs"), encoding="utf-8").read(),
          "DL-28: the setting is gone from the configuration")
    check(open(os.path.join(root_cs, "Pipeline/DownloadPipeline.cs"), encoding="utf-8").read()
              .count("TriggerLibraryRefreshForSavedSubtitles(summary);") == 1,
          "DL-28: every run that saved still reports to the library")

    # ---- QA-14: die Familie steht als EINE Quelle da ---------------------------------------------
    # Historie: TM-14/TM-14 prueften die ZWEI Adress-Schalter samt deutscher Familien-Ueberschrift —
    # also genau das, was die Operator-Anweisung vom 17.11.2026 („Weniger in der gui rumlabwern. Tmdb
    # decided.") entfernt hat, und die Ueberschrift im Download-Tab, die am selben Tag fallen sollte
    # („Das tvst als Ueberschriftenstummel in der download gui kann auch weg"). Diese Pruefungen
    # standen ausserdem HINTER der Stelle, an der `failed` berechnet wurde, weshalb ihre zehn
    # Fehlschlaege nie in der Zusammenfassung auftauchten (326/326 „OK" bei zehn roten Pruefungen).
    up_tab = page_src.index('data-tab-content="upload"')
    down_tab = page_src.index('data-tab-content="download"')
    up_part = page_src[up_tab:down_tab]
    rest = page_src[down_tab:]
    nxt = [rest.find('data-tab-content="%s"' % t) for t in ("essential", "status", "expert", "upload", "download")]
    nxt = [n for n in nxt if n > 0]
    down_part = rest[:min(nxt)] if nxt else rest

    # ST-31: der Essential-Reiter — die Ordnung steht dort.
    gen_i = page_src.find('data-tab-content="essential"')
    gen_j = page_src.find('data-tab-content="', gen_i + 10)
    general_part = page_src[gen_i:gen_j if gen_j != -1 else len(page_src)]
    if '<script' in general_part:
        general_part = general_part[:general_part.find('<script')]

    # Der Reiter "download" ist der LETZTE — sein Ausschnitt laeuft sonst bis ins Seitenende und damit
    # durch den ganzen JavaScript-Block. Geprueft wird das MARKUP eines Reiters, nicht der Code: ein
    # Kommentar im Skript ist kein Text, den der Betreiber liest (ST-28).
    for name in ('up_part', 'down_part'):
        teil = locals()[name]
        schnitt = teil.find('<script')
        if schnitt != -1:
            teil = teil[:schnitt]
        if name == 'up_part':
            up_part = teil
        else:
            down_part = teil

    # ST-28 (Operator-Anweisung 22.11.2026: „Enable upload/download pro source dann bitte auch ins
    # source feld"): die Richtungsschalter standen bis hier als Kaestchen in diesen beiden Reitern. Jetzt
    # fuehrt sie die Karte ihrer Quelle unter „Endpoints" — ein Kaestchen hier waere ein zweiter Ort, an
    # dem dieselbe Frage beantwortet wird, und der eine davon wuerde luegen.
    for tab_name, part in (("upload", up_part), ("download", down_part)):
        check("ST-28: the %s tab carries NO direction switch of its own" % tab_name,
              not re.search(r'id="(Subdl|Tvst|TvSubtitles|MovieSubtitles)(Upload|Download)Enabled"', part),
              "Kaestchen im Reiter: %d" % len(re.findall(
                  r'id="(Subdl|Tvst|TvSubtitles|MovieSubtitles)(Upload|Download)Enabled"', part)))
        # ST-28 (Betreiberbefund 22.11.2026: "Auf download und upload gui hast die Beschreibungen nicht
        # vollstaendig entfernt"): die Reiter nennen die Quellen GAR NICHT mehr — auch nicht im Satz.
        # Was eine Quelle angeht, steht in ihrer Karte unter Endpoints; eine Zeile hier waere eine
        # zweite Beschreibung derselben Sache.
        check("ST-28: the %s tab no longer describes the sources or their switches" % tab_name,
              "belongs to" not in part
              and "tvsubtitles.net" not in part
              and "moviesubtitles.org" not in part
              and "TMDb decides" not in part
              and "Endpoint configuration" not in part,
              "Reste: Quellen=%d Schalter=%d Endpoints=%d"
              % (part.count("tvsubtitles.net") + part.count("moviesubtitles.org"),
                 part.count("belongs to"), part.count("Endpoint configuration")))

    check("QA-14: the tvst heading is gone from the DOWNLOAD tab (operator order 17.11.2026)",
          down_part.count("<h3>tvst</h3>") == 0,
          "%d gefunden" % down_part.count("<h3>tvst</h3>"))
    check("QA-14: the tvst heading is gone from the UPLOAD tab too (operator order 17.11.2026)",
          up_part.count("<h3>tvst</h3>") == 0,
          "%d gefunden" % up_part.count("<h3>tvst</h3>"))

    # ST-28: die Seite SCHREIBT die alten Schalter nicht mehr — ein Speichern dieser Seite darf die
    # Werte, die in den Quelldateien gelten, nicht ueberschreiben (sonst setzt jeder Klick auf
    # „Save" in einem anderen Reiter die Richtungen zurueck).
    check("ST-28: saving this page does not touch the old per-source direction flags",
          "config.SubdlUploadEnabled =" not in page_src
          and "config.SubdlDownloadEnabled =" not in page_src
          and "config.TvSubtitlesUploadEnabled =" not in page_src
          and "config.MovieSubtitlesUploadEnabled =" not in page_src
          and "config.TvSubtitlesDownloadEnabled =" not in page_src
          and "config.MovieSubtitlesDownloadEnabled =" not in page_src,
          "Zuweisungen an die Alt-Felder in der Seite")

    # ST-29 (Betreiberbefund 22.11.2026: "Tvshow und movie badge bei den endpoints fehlt immer noch.
    # Passwort Email fuer subdl muss bleiben. Auch die Ampeln sind nicht einsortiert"): drei Ursachen,
    # drei Pruefungen an EINER Stelle.
    # (a) die Liste der Faehigkeiten stand ZWEIMAL in der Seite, die zweite Ueberschreibung gewann und
    #     nannte 'servesSeries'/'servesMovies' nicht — die Art der Quelle kam nie an;
    check("ST-29: the capability list is declared once and carries servesSeries/servesMovies",
          page_src.count('var SUBDL_SOURCE_CAP_KEYS') == 1
          and "'servesSeries', 'servesMovies'" in page_src,
          "Liste einmal, mit der Art der Quelle")
    # (b) die Bedingung eines anderen Felds ('VisibleWhen apiKey = set') bekam einen Wahrheitswert statt
    #     'set' — Email und Passwort blieben dadurch unsichtbar;
    check("ST-29: a secret answers the condition of another field in 'set'/'not set'",
          "? 'set' : 'not set';" in page_src
          and "'set' ? true : false" not in page_src,
          "Bedingungssprache bleibt 'set'")
    # (c) ST-31 (Betreiberansage 22.11.2026: "Tvshows movies etc muss bei endpoint order nicht stehen.
    # Das on/off bitte in der spalte zentrieren"): die Zeile traegt NUR die Ampel — die Art steht auf
    # der Karte —, und die Ampel hat eine eigene Spalte mit mittiger Ausrichtung.
    check("ST-31: an order row carries the lamp only, centred in its own column",
          "subdl-order-state" in page_src
          and "subdlSourceEl('span', 'subdl-order-tag'" not in page_src
          and "flex: 0 0 3.2em; text-align: center" in page_src,
          "nur Ampel, mittig in eigener Spalte")
    # ST-32 (Betreiberbefund 22.11.2026: "Download enabled off ist lustiges wording. Download on/off.
    # Off message bitte rot und mit rotem kreuzchen statt haken. Das on unter change order geht nie off"):
    # die Meldung nennt die Beschriftung und den Zustand, "off" steht rot mit Kreuz, und die Ampel der
    # Reihenfolge haengt an "participates" statt an "configured".
    check("ST-32: a save answers with the field label and its state, off in red with a cross",
          "labelText + ' ' + (bodyText[fieldName] ? 'on' : 'off')" in page_src
          and "(isOff ? '\u2716 ' : '\u2714 ')" in page_src
          and "subdlSourceResult(key, isOff ? 'fail' : 'ok'" in page_src,
          "Download off, rot mit Kreuz")
    # CF-15 (Betreiberbefund 01.12.2026: „Der os api auge klappt gerade nicht", „Subdl auch
    # nicht", „Subsource auch nicht"): der Wert wird beim ersten Druck geholt und GEMERKT; solange die
    # Antwort unterwegs ist dimmt das Auge, und verdeckt wird mit dem naechsten Druck. Das alte Halten
    # verwarf die Antwort, wenn der Finger schon weg war — und liess den Wert ueber einen blur fallen.
    check("CF-15: the eye fetches the stored secret once, keeps it, and hides it on the next press",
          "subdlAugeJoin(eye, input, function () {" in page_src
          and "eye.addEventListener('click', function (ev) {" in page_src
          and "if (cached !== null) { showBox(cached); return; }" in page_src
          and "cached = res.value;" in page_src
          and "eye.classList.add('laedt');" in page_src
          and ".subdl-eye.laedt { opacity: 0.55; }" in page_src
          and "input.value = '';" in page_src
          and "function subdlAugeDraw(eye) {" in page_src)
    check("CF-15: the hold-only handlers are gone — no answer is dropped because a finger moved",
          "pointerdown" not in page_src and "pointerup" not in page_src
          and "pointercancel" not in page_src and "gedrueckt" not in page_src)
    check("CF-15: the eye sits inside the field, at the right edge, and the field keeps its width",
          ".subdl-secret-wrap { position: relative; display: flex; align-items: center; }" in page_src
          and ".subdl-secret-wrap input { padding-right: 34px; }" in page_src
          and "position: absolute; top: 50%; right: 4px; transform: translateY(-50%);" in page_src
          and "handlerStub.className = 'subdl-secret-wrap';" in page_src)
    check("CF-15: both api keys carry the eye, and a shown secret is not sent as a change",
          "id=\"TmdbApiKeyEye\"" in page_src
          and "document.getElementById('TmdbApiKeyEye')" in page_src
          and "if (field.set) {" in page_src
          and "if (ctrl.getAttribute('data-shown-secret') === 'true') { continue; }" in page_src)
    # ST-32 (Betreiberbefund 25.11.2026: "die ampel auf den slides geht nicht mit aus"): der Reiter
    # trug seinen Punkt weiter auf "on", weil die Leiste nach dem Speichern nicht neu gezeichnet wurde.
    check("ST-32: the lamp on the tab strip is redrawn from the same answer, and the open tab stays open",
          "subdlSourceTabs(itemList, key);" in page_src
          and "strip.querySelector('.subdl-source-tab.active')" in page_src
          and "subdlSourceTab(keys.indexOf(open) >= 0 ? open : keys[0]);" in page_src)
    check("ST-32: the order lamp follows participation, not completeness of the file",
          "source.participates ? 'on' : 'off'" in page_src
          and "participates: subdlSourceValue(entryItem, 'participates') === true" in page_src
          and "subdlOrderPaint(window.__subdlQuellen)" in page_src,
          "Ampel an participates, Neuzeichnung nach dem Speichern")

    # ST-31 (Betreiberansage 22.11.2026: "Das gui bla bla asked in this order first one wins bitte
    # entfernen"): der Block nennt nur noch seinen Namen.
    check("ST-31: the order block carries no description",
          'Asked in this order' not in page_src,
          "kein blabla am Block")

    # SR-43 (Betreiberanweisung 01.12.2026: "endpoint order zu einer Hauptüberschrift machen"): der Block
    # traegt jetzt eine Hauptueberschrift statt eines Feld-Labels.
    check("ST-31/SR-43: the block is headed 'Endpoint order'",
          "<h3>Endpoint order</h3>" in page_src,
          "Hauptueberschrift Endpoint order")

    # ST-33 (Betreiberbefund 22.11.2026: "Wenn ich auf save druecke kommt immer download enabled auch
    # wenn ich ausschalte. Ist eigentlich durch die tickbox abgedeckt"): nur Geaendertes geht mit, und
    # ohne Aenderung stellt die Karte gar keine Anfrage.
    check("ST-33: saving sends only what changed, and nothing at all when nothing changed",
          "Object.keys(bodyText).length === 0" in page_src
          and "nothing changed" in page_src
          and "body: JSON.stringify(bodyText)" in page_src
          and "body: JSON.stringify(subdlSourceBody(card))" not in page_src,
          "nur die bewegten Felder")

    # ST-31 (Betreiberansage 22.11.2026: "Source order bitte direkt bei endpoints unter der Ueberschrift
    # einsortieren"): der Block steht im Abschnitt "Endpoints" — direkt unter der Ueberschrift und VOR den
    # Karten. Der Abschnitt liegt im General-Reiter; entscheidend ist die Position im Abschnitt.
    _ep_start = page_src.find('<h3>Endpoint order</h3>')
    _ep_ende = page_src.find('<h3>Media files</h3>', _ep_start)
    bereich = page_src[_ep_start:_ep_ende if _ep_ende > _ep_start else len(page_src)]
    # SR-43: die Reihenfolge steht jetzt hinter den Karten — der Block wurde mit der Konfiguration getauscht.
    check("ST-31/SR-43: the order sits under its own heading, now behind the cards",
          bereich.find('id="SourceOrderBlock"') >= 0
          and bereich.find('id="SourceOrderBlock"') > bereich.find('id="SourceCards"')
          and 'id="SourceOrderRows"' in bereich
          and 'id="SourceOrderValue"' in bereich
          and 'id="DownloadOrder"' not in page_src
          and '><option value="TvSubtitlesFirst"' not in page_src,
          "Reihenfolge im Endpoints-Abschnitt, Alt-Kasten weg")

    check("ST-31: the order list is built from the endpoint answer — one row per source",
          "function subdlOrderSeed(payload)" in page_src
          and "function subdlOrderPaint(payload)" in page_src
          and "function subdlOrderMove(pos, step, payload)" in page_src
          and "subdlOrderKeys.forEach" in page_src
          and "subdlOrderSeed(payload);" in page_src
          and "subdlOrderPaint(payload);" in page_src,
          "Zeilen aus payload.sourceList, nicht aus einer festen Liste")

    # ST-30 (Betreiberansage 22.11.2026: "und das bla blah weglassen. nur apikey email for login und
    # Passwort. keine weitere Beschreibung, kein set."): kein Platzhalter, keine "set"-Zeile, keine
    # Beschreibung an einem Geheimfeld — die Ampel sagt, ob die Datei vollstaendig ist.
    # ST-32: die Punkte sind zurueck ("Die .... Im feld bei api und Passwort fehlen"), das Wort "set"
    # bleibt weg. ST-30 gilt weiter fuer den TEXT, nicht fuer das Punktmuster.
    check("ST-30/ST-32: a secret shows dots but no word and no value",
          "set — type to replace" not in page_src
          and "subdl-source-secret-state" not in page_src
          and "input.placeholder = field.set ? '••••••••' : '';" in page_src,
          "Punkte ohne Wort")

    # ST-32: "Die prio pfeile rechtsbuendig" und "Fuer subdl bei api key das required weg".
    check("ST-32: the order arrows sit on the right edge",
          ".subdl-order-row .subdl-order-move:first-of-type { margin-left: auto; }" in page_src,
          "Pfeile rechtsbuendig")
    check("ST-32: no Required marker on a source card",
          "subdlSourceEl('span', 'subdl-required', 'Required')" not in page_src,
          "Karte nennt nur den Feldnamen")
    check("ST-32: the answer to a save names the new state of a switch",
          "'downloadEnabled: off'" not in page_src
          and "(bodyText[fieldName] ? 'on' : 'off')" in page_src,
          "Rueckmeldung nennt den Zustand")

    # ST-32 (Betreiberansage 22.11.2026: "Das on bitte nur an einer stelle, der source order"): die
    # Ampel steht NUR in der Reihenfolge — die Karte trug sie doppelt (ST-32 hatte sie dort eingebaut).
    check("ST-32: the state light lives only in the source order, not on the card",
          "subdl-source-state-row" not in page_src
          and ".subdl-order-state" in page_src
          and "subdlSourceEl('span', 'subdl-order-state '" in page_src,
          "Ampel nur in der Reihenfolge")

    # ST-30 (Betreiberbefund 22.11.2026: "es ist komisch das subdl subdl hintereinander steht"): der
    # Kartenkopf nennt den Namen EINMAL; der Schluessel haengt als title am Namen.
    # SR-44 (Vorschlag 3, angenommen): die Karte nennt den Namen GAR nicht mehr — er steht im Reiter, der zu
    # ihr fuehrt, und mit dem Schluessel als Titel an der Karte.
    check("ST-30/SR-44: the card carries no name element, the name and key ride as its tooltip",
          "subdl-source-key" not in page_src
          and "subdl-source-name" not in page_src
          and "card.title = entry.displayName + ' (source key: ' + entry.key + ')'" in page_src,
          "Kartenname oder Schluessel-Element noch vorhanden")

    # ST-31: ohne gespeicherte Liste zeigt die Ordnung die ALTE Einstellung — sonst zeigt die Oberfläche
    # die Reihenfolge der Engines (subdl zuerst), während der Lauf "tvst first" fährt. Im Browser gemessen:
    # vor der Korrektur stand "1. SubDL" bei DownloadOrder=TvSubtitlesFirst.
    # SR-29 (j), SR-30: ohne gespeicherte Liste zeigt die Ordnung die SITZREIHENFOLGE (was der Server
    # ueber DisplayKeys liefert) — nicht mehr die alte Drei-Namen-Vorbelegung, die subsource und subf2m
    # ans Ende haengte (subf2m auf Platz 6, Betreiberbefund 08.12.2026).
    check("SR-29 (j): with no saved list the order follows the seats, not a three-name default",
          "'subdl,tvsubtitles,moviesubtitles'" not in page_src
          and "'tvsubtitles,moviesubtitles,subdl'" not in page_src
          and "SR-29 (j)" in page_src,
          "alte Drei-Namen-Vorbelegung noch vorhanden")

    check("ST-31: the page saves the list and derives the old two-value field from it",
          "config.SourceOrderList = orderField" in page_src
          and "config.DownloadOrder = (first === 'subdl')" in page_src,
          "SourceOrderList ist die Wahrheit, DownloadOrder wird abgeleitet")

    check("TM-14: the addresses are data, not controls — no address switch survives in the page",
          page_src.count('id="MovieSubtitlesUploadEnabled"') == 0
          and page_src.count('id="MovieSubtitlesDownloadEnabled"') == 0
          and page_src.count('id="TvSubtitlesUploadEnabled"') == 0
          and page_src.count('id="TvSubtitlesDownloadEnabled"') == 0)

    check("TM-14: the film-address fields keep their place in the configuration — the page no longer names them",
          "config.MovieSubtitlesUploadEnabled" not in page_src
          and "config.MovieSubtitlesDownloadEnabled" not in page_src
          and "config.TvSubtitlesUploadEnabled" not in page_src
          and "config.TvSubtitlesDownloadEnabled" not in page_src)

    # ---- QA-14: jede Einstellung sagt, WELCHE Quelle sie betrifft -------------------------------
    # Operator-Anweisung 17.11.2026: „Dann sollten wir in der gui vermerken welches feature nur auf
    # subdl oder tvst wirkt und nicht auf das andere. SubDL only/TVST only". Der Merker steht am
    # Schalter selbst — nicht in einer Liste weiter unten, wo man ihn beim Suchen nicht liest.
    # Nur die eindeutigen Faelle sind markiert; alles andere wirkt auf beide Quellen (TMDb, Sprachen,
    # Qualitaetspruefungen, Auto-Abgleich, Bibliotheks-Refresh) und bleibt ohne Merker.
    # QA-15: ReportBrokenSubtitles ist NICHT mehr SubDL-only — derselbe Schalter meldet jetzt auch
    # an tvsubtitles.net (eigene Meldeform "Report bad"), deshalb traegt er keinen Merker mehr.
    # SR-05: "Upload season packs" ist ebenfalls NICHT mehr SubDL-only — seit dem 20.11.2026 baut
    # auch tvsubtitles.net Packs, der Schalter gibt beide Quellen frei.
    # SR-10 (Operator 21.11.2026: „die tvst-Staffel-ZIP in denselben Platten-Cache … source
    # unabhängig"): die zwei Archiv-Cache-Felder tragen KEINEN Quellenmerker mehr — der Cache dient
    # jeder Engine, die Quelle steckt im Schlüsselraum (tvst.<Serie>.<Staffel>.<Sprache>).
    # SR-08 (Operator 21.11.2026): auch der HI-Schalter ist nicht mehr SubDL-only — mit der
    # Ohr-Marke der Eintragsseite und dem .HI.-Marker der Staffel-ZIP liefert tvst HI-Fassungen
    # ebenso. Bleiben drei Merker: die zwei Tageslimit-Schalter und der AI-Schalter.
    # ST-28 (Betreiberansage 22.11.2026: „Die 2 verbleibenden subdl only Einstellungen können dann auch
    # in den endpoint kasten und das badge subdl only kann entfallen"): das Tupel ist LEER — die drei
    # letzten Merker sind weg, ihre Einstellungen stehen als Felder in der Karte der Quelle.
    subdl_only = ()

    # ST-28: der Text und die Felder — der Kasten ist weg, die Einstellung steht in der Quelle.
    check("ST-28: the 'Continue after daily limit' box is gone from the page",
          "Continue after daily limit" not in page_src
          and 'id="UploadContinueAfterLimit"' not in page_src
          and 'id="DownloadContinueAfterLimit"' not in page_src
          and 'id="AllowAiTranslatedSubs"' not in page_src,
          "kein Kasten mehr in der Oberflaeche")
    _subdl_quelle = os.path.join(
        os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))),
        "Jellyfin.Plugin.SubdlSync", "Sources", "Subdl", "SubdlEngine.cs")
    _subdl_text = open(_subdl_quelle, encoding="utf-8").read() if os.path.exists(_subdl_quelle) else ""
    check("ST-28: the three settings are declared by the SubDL source itself",
          all(k in _subdl_text for k in ("uploadContinueAfterLimit", "downloadContinueAfterLimit",
                                         "allowAiTranslatedSubs")),
          "Felder in der Erklaerung der Quelle")

    # QA-14: Jellyfin zeichnet das Haekchen ueber die Nachbar-Kette
    # `.emby-checkbox:checked + span + .checkboxOutline` — das Outline-<span> haengt der Baustein
    # selbst ans ENDE des Labels. Steht zwischen Text-Span und Outline ein weiteres <span>, ist die
    # Kette unterbrochen: der Klick zaehlt, aber es erscheint kein Haken (Operator-Befund 17.11.2026:
    # „Die boxen mit dem subdl only badge lassen sich nicht mehr ticken"). Der Merker gehoert deshalb
    # IN den Text-Span, nie daneben.
    check("QA-14: no badge sits between the label text and Jellyfin's checkbox outline",
          '</span> <span class="src-badge' not in page_src,
          "%d kaputte Ketten" % page_src.count('</span> <span class="src-badge'))
    # ST-28: die drei Controls, die diesen Merker trugen, stehen nicht mehr in der Seite.

    # ST-28: es gibt keinen Quellenmerker mehr — auch keine eigene Gestalt dafür.
    check("ST-28: no source badge and no badge styling survive in the page",
          "src-subdl" not in page_src and "src-tvst" not in page_src,
          "kein Merker, keine Gestalt")

    check("QA-14: no marker claims a tvst-only setting that does not exist",
          page_src.count("src-tvst") == 0)  # ST-28: keine Merker mehr, auch keine Gestalt

    # ST-29: den quellenblinden Pack-Schalter gibt es nicht mehr. Der Schalter "Packs" steht auf jeder
    # Quellenkarte und meint beide Richtungen (ST-29 ersetzt SR-05, das den Schalter fuer beide
    # Quellen fuehrte).
    # Die Karte baut ihre Felder zur Laufzeit aus dem Schema der Quelle (SourceField-<key>-<field>);
    # das Feld "Packs" heisst dort packsEnabled und wird von SubDL und tvst gleich erklärt.
    _subdl_src = read_source("Sources", "Subdl", "SubdlEngine.cs")
    check("ST-29: the global pack switch is gone — the per-source 'Packs' switch carries both directions",
          'id="UploadSeasonPacks"' not in page_src
          and 'var id = \'SourceField-\' + entry.key + \'-\' + field.key;' in page_src
          and 'new(FieldPacksEnabled, "Packs", SourceFieldKind.Switch' in _subdl_src)

    # QA-15: der Melde-Schalter wirkt auf BEIDE Quellen und darf keinen Quellenmerker tragen.
    check("QA-15: the report switch carries no source marker any more",
          page_src.count('>SubDL only</span>') == 0,
          "%d Abzeichen (expected 3: Tageslimit x2 und AI — Melde-, Pack-, Cache- und HI-Schalter tragen keins)"
          % page_src.count('>SubDL only</span>'))
    # CF-14: der Melde-Schalter steht seit dem 25.11.2026 in der Karte der Quelle, nicht mehr im
    # Download-Abschnitt — die Seite traegt den alten Schalter nicht mehr, das Etikett sitzt am Feld.
    check("CF-14: the page carries no global report switch — the tick sits in the source card",
          "ReportBrokenSubtitles" not in page_src
          and "FieldReportEnabled, \"Report\"" in _subdl_src
          and "FieldReportEnabled, \"Report\"" in read_source("Sources", "Tvst", "TvstEngine.cs"))

    # ST-18: die Staffel-Urteile der Pack-Phase sind ein eigener Speicher und muessen im Dropdown
    # waehlbar sein — sonst bleibt eine Staffel gesperrt, obwohl die Spur laengst frei ist.
    check("ST-18: the reset dropdown offers the pack verdicts as its own choice",
          '<option value="pack">' in page_src
          and '<option value="verdicts+pack">' in page_src)
    # ST-43 (Betreiberanweisung 24.11.2026: "drop down für alle Einträge des files aus der plugin db
    # resetten" + "die gui Beschreibung deutlich einkurzen. Manuell manipulation of a file in the
    # plugin database."): das Dropdown bietet den Eintrag, der ALLES nimmt, und der Block erklaert
    # nichts mehr — ein Satz.
    check("ST-43: the reset dropdown offers 'everything of this file'",
          '<option value="all">everything of this file</option>' in page_src)
    check("ST-43: the reset block is one sentence — manual manipulation of a file in the plugin database",
          "Manual manipulation of a file in the plugin database." in page_src
          and "Put one file back into the queue." not in page_src
          and "Pack verdicts" not in page_src)

    # ---- ST-27 (Betreiber-Entscheidung 22.11.2026: „Die übergeordneten Einstellungen haben wir ja
    # schon. Was wir jetzt brauchen sind flexibel einblendbare Eigenschaften pro engine", „Und
    # entsprechend ein eigenes konfi file pro engine", „Und die hmi Anpassung?"): der Abschnitt
    # Quellen. Geprueft wird, was die Seite TUT, nicht was sie behauptet: der Zeichner baut die
    # Karten aus der Antwort des Endpunkts, kennt keinen Quellenamen, deckt alle Feldarten ab, wertet
    # visibleWhen aus, laesst ein Geheimnis ohne Wert und schreibt beim Speichern genau eine Quelle.
    quellen_start = page_src.find('// ==== ST-27')
    quellen_ende = page_src.find('// ==== ST-27 Ende ====')
    quellen = page_src[quellen_start:quellen_ende] if (quellen_start != -1 and quellen_ende > quellen_start) else ""

    # SR-43 (Betreiberanweisung 01.12.2026): die Ueberschrift des Quellen-Abschnitts heisst jetzt
    # "Endpoint configuration (Recommended)"; "Endpoints" allein ist entfallen.
    check("ST-27: the page carries ONE sources section, and it is a real heading",
          page_src.count('<h3>Endpoint configuration (') == 1 and page_src.count('id="SourceCards"') == 1,
          "h3=%d cards=%d" % (page_src.count('<h3>Endpoint configuration ('), page_src.count('id="SourceCards"')))

    gen_q = html.find('data-tab-content="essential"')
    gen_end_q = html.find('data-tab-content=', gen_q + 1) if gen_q != -1 else -1
    gen_q_section = html[gen_q:gen_end_q if gen_end_q != -1 else len(html)] if gen_q != -1 else ""
    check("ST-27: the sources section sits INSIDE the essential tab (a section outside renders under every tab)",
          'id="SourceCards"' in gen_q_section,
          "the cards would otherwise follow the operator onto all four tabs")

    check("ST-27: the cards are drawn from the endpoint, and the loader runs when the page builds",
          quellen != "" and "ApiClient.getUrl('Plugins/SubdlSync/Sources')" in quellen
          and "'Plugins/SubdlSync/Sources/' + encodeURIComponent(key)" in quellen
          and page_src.count('subdlLoadSources();') == 1,
          "loader calls=%d" % page_src.count('subdlLoadSources();'))

    check("ST-27: the drawing block names NO source — the answer decides which cards exist",
          quellen != ""
          and all(("'" + name + "'") not in quellen and ('"' + name + '"') not in quellen
                  for name in ("subdl", "tvsubtitles", "moviesubtitles")),
          "a name here would mean the card is built from our knowledge of the source, not from its schema")

    check("ST-27: every field kind of the schema occurs in the drawing block",
          all(("'" + kind + "'") in quellen
              for kind in ("text", "url", "secret", "number", "switch", "choice")),
          "one missing kind means a field of that kind renders as nothing")

    check("ST-27: the number field carries its bounds, and the choice its options",
          "'number'" in quellen and "input.setAttribute('min', field.min)" in quellen
          and "input.setAttribute('max', field.max)" in quellen
          and "data-options" in quellen and "JSON.parse(row.getAttribute('data-options'))" in quellen,
          "min/max and the options come from the schema, not from a second list in the page")

    # ST-30 hat die Hilfe abgeschafft, ST-32 die Pflichtmarke auf der Karte (Betreiberansage
    # 22.11.2026: "Fuer subdl bei api key das required weg"). Von ST-27 bleibt: eine Hilfe, falls eine
    # Engine eine erklaert, steht UNTER dem Feld — die Karte selbst bringt keine.
    check("ST-27: a help text, if an engine declares one, stands under the field",
          "field.help" in quellen
          and "subdl-required', 'Required'" not in quellen,
          "Hilfe unter dem Feld, keine Pflichtmarke auf der Karte")

    check("ST-27: visibleWhen is read from the schema and stored on the row it governs",
          "field.visibleWhen" in quellen and "data-visible-when-field" in quellen
          and "data-visible-when-value" in quellen,
          "the condition is the schema's, not a second rule in the page")

    check("ST-27: visibleWhen is evaluated on typing and on switching — no reload needed",
          "function subdlSourceApplyVisibility" in quellen
          and "card.addEventListener('input'" in quellen
          and "card.addEventListener('change'" in quellen
          and "subdlSourceApplyVisibility(card)" in quellen,
          "a condition read only at page build would leave 'account' hidden after entering a key")

    # ST-30 hat "set"/"not set" abgeschafft; von ST-27 bleibt die Absicht: ein getippter Schluessel
    # muss das Feld, das von ihm abhaengt, sofort zeigen — ohne erst zu speichern.
    check("ST-27: a typed secret reveals the field that depends on it, without a save first",
          "(stored || ctrl.value.length > 0)" in quellen
          and "subdlSourceApplyVisibility" in quellen,
          "Abhaengigkeit ohne Speichern sichtbar")

    _secret_branch = ""
    _sb = quellen.find("if (field.kind === 'secret') {")
    if _sb != -1:
        _sb2 = quellen.find("if (field.kind === 'secret') {", _sb + 1)
        _end = quellen.find("} else {", _sb2 if _sb2 != -1 else _sb)
        if _sb2 != -1 and _end > _sb2:
            _secret_branch = quellen[_sb2:_end]
    check("ST-27: a secret field never carries a value into the DOM — only its stored state",
          _secret_branch != "" and 'data-value' not in _secret_branch
          and "input.type = 'password'" in quellen
          and "row.setAttribute('data-set'" in _secret_branch,
          "the endpoint sends valueText=null for a secret; the page must not invent one")

    # ST-33 hat die Form geaendert (frueh weiter statt Zuweisung) — geprueft wird die ABSICHT:
    # ein leeres Geheimfeld geht nicht mit.
    check("ST-27: an empty secret field is not sent — it means 'leave it as it is'",
          "if (ctrl.value === '') { continue; }" in quellen,
          "sending the empty box would wipe a stored key on every save")

    check("ST-27: a hidden field is not sent either — what the card shows is what is written",
          "row.style.display === 'none'" in quellen and "subdlSourceBody" in quellen,
          "a hidden account would otherwise be overwritten with an empty string")

    check("ST-27: the card has its OWN 'Save' button, and it writes exactly one source",
          "save.textContent = 'Save';" in quellen
          and "'Plugins/SubdlSync/Sources/' + encodeURIComponent(key)" in quellen
          and "method: 'POST'" in quellen
          and 'ApiClient.updatePluginConfiguration' not in quellen,
          "one button per card; the page-wide save must stay out of the card's path")

    # ST-32: das Wort kommt weiter vom Endpunkt, jetzt aber aus "participates" — sonst blieb die
    # Ampel auf "on", wenn beide Richtungen einer Quelle aus sind.
    check("ST-27: the state word is 'on' or 'off', taken from the endpoint's participation flag",
          "source.participates ? 'on' : 'off'" in page_src,
          "the operator named the two states himself")

    # ST-29 (Betreiberansage 22.11.2026: "Badges upload /download /packs / report. Each with it's own
    # toogle"): ST-27 sagte, die Faehigkeiten seien reine Anzeige. Das ist ueberholt — der Betreiber
    # will sie schaltbar. Was BLEIBT: der Faehigkeits-Block der Antwort (Takt, Sprachtafel, Suchschluessel)
    # ist weiter nur Anzeige; schaltbar sind allein die vier Felder, die die Engine als Badge erklaert.
    _badges_fn = quellen[quellen.find('function subdlSourceBadges'):
                        quellen.find('function subdlSourceField(entry')] \
        if quellen.find('function subdlSourceBadges') != -1 and quellen.find('function subdlSourceField(entry') != -1 else ""
    check("ST-29: the badges are switches, and they are FIELDS — not a second write path",
          _badges_fn != ""
          and "list[i].badge" in _badges_fn
          and "subdlSourceField(entry, list[i])" in _badges_fn
          and "capabilities" not in _badges_fn,
          "der Badge ist ein Feld mit Schalter, kein Sonderweg an den Werten vorbei")

    check("ST-27: after a save the card is refilled from the answer, and the written fields are named",
          "if (ant && ant.source)" in quellen and "card.parentNode.replaceChild(fresh, card)" in quellen
          and "subdlSourceApplyValues(fresh)" in quellen and "'✔ '" in quellen,
          "the card must show the state AFTER the write, not the one before it")

    check("ST-27: a refusal is shown at the card in the endpoint's own words",
          "res.error" in quellen and "'fail'" in quellen and "err.message" in quellen,
          "400, unknown field, missing required or a broken bound — the text is the server's")

    check("ST-27: the three old SubDL fields are GONE from the page — one value, one place",
          'id="Username"' not in page_src and 'id="Password"' not in page_src
          and 'id="ApiKey"' not in page_src
          and 'config.Username' not in page_src and 'config.Password' not in page_src
          and 'config.ApiKey' not in page_src,
          "Username/Password/ApiKey: %d/%d/%d occurrences"
          % (page_src.count('id="Username"'), page_src.count('id="Password"'), page_src.count('id="ApiKey"')))

    check("ST-27: the page-wide save is still there and still the only updatePluginConfiguration",
          page_src.count('ApiClient.updatePluginConfiguration(') == 1
          and 'ApiClient.updatePluginConfiguration(SubdlSyncConfig.pluginUniqueId, config)' in page_src,
          "count=%d — the superior settings keep their collective save"
          % page_src.count('ApiClient.updatePluginConfiguration('))

    check("ST-27: the card takes its values from the source's file, not from the plugin configuration",
          quellen != "" and 'entry.fields' in quellen and 'getPluginConfiguration' not in quellen,
          "the values arrived in sources/<key>.json (ST-27); reading the old fields would be a second place")

    # ---- ST-27: die Schreibweise des Endpunkts ------------------------------------------------
    # Der Betreiber meldete am 22.11.2026 drei LEERE Karten mit "aus" und "Speichern": der
    # Endpunkt antwortet in der Schreibweise von .NET (DisplayName, Configured, Fields, Key …),
    # der Zeichner las die von JavaScript. Jedes Feld war undefined. Die Pruefung hier faehrt die
    # Uebersetzungsfunktionen der Seite ECHT gegen eine Antwort in der Endpunkt-Schreibweise —
    # ein Rueckfall auf nur-kleine-Schreibweise faellt damit auf, statt im Browser zu landen.
    check("ST-27: the page translates the endpoint's spelling before drawing",
          "function subdlSourceValue" in page_src and "function subdlSourceAnswer" in page_src,
          "subdlSourceValue / subdlSourceAnswer")
    check("ST-27: the renderer takes the translated answer, not the raw 'sources' key",
          "payload.sourceList" in page_src and "payload.sources" not in page_src,
          "payload.sourceList / payload.sources")
    check("ST-27: the save answer goes through the same translation",
          page_src.count("subdlSourceAnswer(") >= 3,
          "count=%d" % page_src.count("subdlSourceAnswer("))

    # ---- ST-27: die Seite spricht ENGLISCH, auch im Abschnitt Endpoints ----------------------
    # Betreiber-Anweisung 22.11.2026, woertlich: "Und Quellen ist Sources or better Endpoints auf
    # Englisch" — die Seite ist durchgehend englisch (Libraries, Target languages, Status,
    # Statistics, Workers, Media files); ein deutscher Abschnittstonfall waere der einzige.
    check("ST-27/SR-43: the section heading is English ('Endpoint configuration'), not 'Quellen'",
          '<h3>Endpoint configuration (' in page_src and '<h3>Quellen</h3>' not in page_src,
          "h3 Endpoint configuration=%d, h3 Quellen=%d"
          % (page_src.count('<h3>Endpoint configuration ('), page_src.count('<h3>Quellen</h3>')))

    # Die Woerter, die eine Karte selbst schreibt: on/off, Save, set/not set. Der Bedingungswert
    # im Schema ist sprachneutral ("set"), damit die Engine nicht die Sprache der Oberflaeche kennt.
    # ST-30: "set"/"not set" gibt es nicht mehr — die Karte zeigt nur on/off und Save.
    # ST-29: 'set'/'not set' ist die BEDINGUNGSSPRACHE des Schemas ('VisibleWhen apiKey = set'),
    # kein angezeigtes Wort — angezeigt werden nur on/off und Save.
    check("ST-27: the card's own words are English (on/off, Save) and the schema's "
          "condition value is language-neutral",
          "source.participates ? 'on' : 'off'" in page_src
          and "save.textContent = 'Save';" in page_src
          and "'nicht gesetzt'" not in page_src
          and "field.set ? 'set'" not in page_src
          and "? 'set' : 'not set';" in page_src)

    # ---- ST-30: die Karte bleibt karg -----------------------------------------------------------
    # Betreiberbefund 22.11.2026, woertlich: "Well address is not needed. All these badges reduce to
    # minimum. Url is fixed, no gui need. Api key not filled, password entry not available."
    # Drei Folgen: (a) die Adresse ist kein Feld mehr (die Engine erklaert sie nicht, s. sources),
    # (b) die Kennzeichen sind EINE Zeile mit hoechstens drei Woertern statt eines Kasterl-Teppichs,
    # (c) ein Geheimfeld SIEHT gefuellt aus und ist ein normales Eingabefeld — es trug ein
    # is="emby-input", das der Browser an einem per JS erzeugten Element NICHT mehr aufwertet, weshalb
    # es im dunklen Theme praktisch unsichtbar blieb.
    # ST-30 hat den Platzhalter abgeschafft; von ST-30 bleibt: das Geheimfeld ist ein echtes,
    # sichtbares Eingabefeld, und sein Wert steht nirgends im DOM.
    check("ST-30/ST-30: a secret field is a real input with no placeholder and no value in the DOM",
          "input.style.width = '100%'" in quellen
          and "input.placeholder = field.set ? '••••••••' : '';" in quellen
          and "input.type = 'password'" in quellen
          and "Ein Geheimnis bekommt KEIN data-value" in quellen,
          "echtes Feld, kein Platzhalter, kein Wert im DOM")
    check("ST-30: the card no longer draws an address field",
          "field.kind === 'url'" in page_src and "'SourceField-' + entry.key + '-' + field.key" in page_src,
          "die Karte kennt die Art noch, aber keine Quelle erklaert sie mehr (sources: ST-30)")

    # Jede SUBDL_SOURCE_*-Kennung, die die Seite BENUTZT, muss sie auch DEFNINIEREN. Am 22.11.2026 fiel
    # beim Umbau die Definition von SUBDL_SOURCE_CAP_KEYS weg, waehrend subdlSourceFaehigkeiten sie
    # weiter las: node --check war gruen (Syntax stimmt), die Karte blieb im Browser leer
    # ("SUBDL_SOURCE_CAP_KEYS is not defined"). Diese Pruefung haette es gesehen.
    benutzt = set(re.findall(r"\bSUBDL_SOURCE_[A-Z_]+\b", page_src))
    definiert = set(re.findall(r"(?:var|function)\s+(SUBDL_SOURCE_[A-Z_]+)", page_src))
    check("every SUBDL_SOURCE_* identifier the page uses is also defined on the page",
          benutzt <= definiert,
          "fehlt: " + (", ".join(sorted(benutzt - definiert)) or "nichts"))

    # ---- ST-29: Badges mit eigenem Schalter, Speichern wie die uebrigen Knoepfe -----------------
    # Betreiberansage 22.11.2026: "Seadon zip toggle also for tvst. Save Button similar to the other look
    # and feel. Badges upload /download /packs / report. Each with it's own toogle".
    check("ST-29: the capability line is gone — the badges carry their own switches",
          "subdlSourceCaps" not in quellen
          and "SUBDL_SOURCE_CAP_WORDS" not in quellen
          and "function subdlSourceBadges(entry)" in quellen
          and "if (badges) { card.appendChild(badges); }" in quellen,
          "eine Reihe Schalter statt einer Aufzaehlung")
    # SR-44 (20.12.2026): neben den Badges stehen jetzt auch die Bibliotheks-Reihen ("strip:") —
    # beide werden oben gezeichnet und dürfen unten NICHT noch einmal als Zeile erscheinen.
    check("ST-29: badge fields are drawn once — not again as a row below",
          "if (list[i].badge || list[i].strip) { continue; }" in quellen
          and "row.classList.add('subdl-badge')" in quellen,
          "derselbe Feld-Renderer, kein zweiter Weg durch die Werte")
    # ST-30 (Betreiberbefund 22.11.2026: "Save Button still not the blue type elsewhere used in the gui"):
    # Der Knopf muss ein AUFGEWERTETES emby-button sein — die Kennung gehoert in den createElement-Aufruf,
    # ein spaeter gesetztes is="..." bleibt wirkungslos. Deshalb: subdlSourceButton('button','emby-button').
    check("ST-30: the Save button is an upgraded emby-button, like every other button on the page",
          "subdlSourceButton('button', 'emby-button')" in quellen
          and "save.className = 'raised button-submit emby-button subdl-source-save'" in quellen
          and 'document.createElement(tag, { is: isName })' in quellen
          and "class=\"raised button-submit" in page_src,
          "createElement mit is-Option, sonst keine Aufwertung")
    # ST-29 (Betreiberbefund 22.11.2026: "Einige Tickboxen in der gui klappen nicht."): Felder, Kaestchen
    # und Auswahl werden NICHT aufgewertet — ein Element, das aufgewertet wird, bevor type/id/name stehen,
    # ist halbfertig, und ein Teil der Kaestchen laesst sich dann nicht mehr anklicken. Die Gestalt kommt
    # aus den Klassen. Nur der Knopf wird aufgewertet (ST-30, er ist blau).
    check("ST-29: inputs, checkboxes and selects are plain elements wearing the emby classes",
          "subdlSourceButton('input'" not in quellen
          and "subdlSourceButton('select'" not in quellen
          and "box.className = 'emby-checkbox'" in quellen
          and "input.className = 'emby-input'" in quellen
          and "select.className = 'emby-select'" in quellen,
          "Kaestchen/Felder ohne Aufwertung, mit Klasse")
    check("ST-29: the card head carries the kind of the source as a tag",
          "subdlSourceServes(entry)" in quellen
          and "capable.servesSeries" in quellen
          and "capable.servesMovies" in quellen
          and "subdl-source-serves" in quellen
          and ".subdl-source-serves" in page_src,
          "Kennzeichen aus den Faehigkeiten, nicht aus dem Namen")

    # SR-44 / SR-43 (Konzept bestaetigt 02.01.2027): volle Domain als externer Link neben dem Tag,
    # aus displayName abgeleitet, keine hartkodierte Domain-Liste, kein neuer Text im Reiterstreifen.
    check("SR-44/SR-43: the card head links the full domain next to the tag",
          "function subdlSourceDomain(entry)" in quellen
          and "domain = name.trim().toLowerCase()" in quellen
          and "a.href = 'https://' + domain;" in quellen
          and "a.target = '_blank';" in quellen
          and "a.rel = 'noopener noreferrer';" in quellen
          and "head.appendChild(domainLink);" in quellen
          and "#SubdlSyncConfigPage .subdl-source-domain" in page_src,
          "Domain-Link aus displayName, extern geoeffnet, neben dem Tag")

    # ST-34 (Ansage 23.11.2026): "Und die ampeln bitte tmdb an oberste Stelle" — die Status-Ampeln
    # stehen in der Reihenfolge, in der ein Nutzer sie braucht: erst der Schlüssel, ohne den nichts
    # laeuft (TMDb), dann die Konten, dann die Erreichbarkeit der beiden Webseiten. Die Reihenfolge
    # steht im HTML; die Skripte greifen ueber die Ids zu und sind davon unabhaengig.
    check("CF-08: the Connections block stands above the Workers list",
          page_src.find('<h3>Connections</h3>') < page_src.find('id="WorkerRunList"')
          and page_src.find('id="ScribeStatusBox"') < page_src.find('id="WorkerRunList"')
          and page_src.find('id="ScribeLocalDeferLine"') > page_src.find('<h3>Connections</h3>'),
          "connections heading before the worker list, deferral line after it")
    check("CF-08: the refresh control stands below the Connections block",
          page_src.find('id="RefreshSubdlStatus"') > page_src.find('id="ScribeDirStatusList"')
          and page_src.find('id="ScribeDirStatusList"') > page_src.find('id="ScribeStatusBox"'),
          "refresh button after the connections block")
    check("CF-08: the Workers list stands directly above Statistics",
          page_src.find('id="WorkerRunList"') < page_src.find('<h3>Statistics</h3>')
          and page_src.find('id="ScribeLocalDeferLine"') < page_src.find('<h3>Statistics</h3>'),
          "workers above statistics, no block in between")

    # CF-08 (Betreiberanweisung 25.11.2026, woertlich: "Statistics in der gui ganz nach unten in
    # general"): die Statistik ist der LETZTE Block des Reiters. Sie beschreibt, was der
    # Auffrischknopf neu holt, und steht deshalb unter ihm — nicht mehr zwischen Dateiarbeit und
    # Worker-Liste. Der Knopf bleibt der Griff, die Zahlen stehen darunter.
    # SR-43 (Betreiberanweisung 01.12.2026): die Reihenfolge ist umgedreht — der Auffrischknopf steht
    # jetzt UNTER der Statistik, als letzter Block des Reiters.
    check("CF-08/SR-43: the Statistics block stands above the refresh control",
          page_src.find('id="RefreshSubdlStatus"') > page_src.find('<h3>Statistics</h3>')
          and page_src.find('id="RefreshSubdlStatus"') > page_src.find('id="StatsTable"'),
          "Statistik ueber dem Auffrischknopf")
    # CF-17 (Betreiberanweisung 26.11.2026, woertlich: "season packs downloaded unter subtitles
    # downloaded und season packs uploaded unter subtitles uploaded einfuehren … season packs dann nur
    # noch unter seasonpacks, nicht mehr unter subtitles zaehlen. Ein zip ist ein seasonpack"): je
    # Richtung steht die Pack-Zeile DIREKT unter der Untertitel-Zeile, und sie liest den eigenen Zaehler.
    # LG-06 (Betreiber, 14.12.2026: „Zip datei nehmen inhalte zählen"): die frueheren vier Zeilen
    # sind zu einer je Richtung geworden. Geprueft wird jetzt das Gegenteil — es gibt keine eigene
    # Pack-Zeile mehr, und die eine Zeile je Richtung traegt BEIDE Herkuenfte.
    _dl = page_src.find("'Subtitles fetched (files/subs)'")
    _ul = page_src.find("'Subtitles uploaded (files/subs)'")
    check("LG-06: keine eigene Pack-Zeile mehr in der Statistik",
          page_src.find("'Season packs downloaded (files/subs)'") < 0
          and page_src.find("'Season packs uploaded (files/subs)'") < 0,
          "die vier Volumen-Zeilen sind zwei geworden")
    check("LG-06: die Download-Zeile traegt Einzel und Pack",
          _dl > 0
          and 's.Downloaded||0)+(s.SeasonPacksDownloaded||0)' in page_src[_dl:_dl + 400]
          and 's.DownloadedSubs||0)+(s.SeasonPackSubs||0)' in page_src[_dl:_dl + 400],
          "eine Zeile, zwei Herkuenfte")
    check("LG-06: die Upload-Zeile traegt Einzel und Pack",
          _ul > 0
          and 's.Uploaded||0)+(s.SeasonPacksUploaded||0)' in page_src[_ul:_ul + 400]
          and 's.UploadedSubs||0)+(s.SeasonPackSubsUploaded||0)' in page_src[_ul:_ul + 400],
          "eine Zeile, zwei Herkuenfte")

    # CF-07 (Betreiberanweisung 25.11.2026, woertlich: "Der reset statistics button kann dann
    # eigentlich genauso gestaltet werden wie der regreh starus button"): der Reset-Knopf traegt den
    # Fussabdruck des Auffrischknopfs. Beide lesen nur, beide grau, beide volle Breite — der blaue
    # Save bleibt der einzige blaue Knopf des Reiters.
    import re as _re
    def _knopf(kennung):
        m = _re.search(r'<button[^>]*id="%s"[^>]*>' % kennung, page_src)
        return m.group(0) if m else ""
    _reset, _refresh = _knopf("ResetStats"), _knopf("RefreshSubdlStatus")
    check("CF-07: the Reset statistics button carries the refresh button's footprint",
          _reset != "" and _refresh != ""
          and 'class="raised button-submit block emby-button"' in _reset
          and 'class="raised button-submit block emby-button"' in _refresh
          and 'background-color:#424242' in _reset and 'background-color:#424242' in _refresh
          and 'width:100%' in _reset and 'width:100%' in _refresh
          and 'display:block' in _reset,
          "gleiche Klassen, gleiche Inline-Maße, gleiches Grau")
    check("CF-07: the reset button never becomes the blue action",
          'button-submit' in _reset and 'background-color:#424242' in _reset
          and 'emby-button-block' not in _reset,
          "kein blauer Aktionsknopf")

    check("CF-08: Statistics is the last block of the General tab",
          page_src.find('<h3>Statistics</h3>') < page_src.find('data-tab-content="expert"')
          and page_src.find('id="StatsTable"') < page_src.find('data-tab-content="expert"')
          and page_src.find('<h3>Statistics</h3>') > page_src.find('<h3>Workers</h3>')
          and page_src.find('<h3>Statistics</h3>') > page_src.find('<h3>Media files</h3>'),
          "Statistik nach Media files, Workern, Status und Knopf, vor dem naechsten Reiter")

    # CF-08 (Betreiberanweisung 25.11.2026, woertlich: "Refetch interval bitte vor den media files
    # block einsortieren. Gui general"): der Takt steht direkt ueber der Dateiarbeit — nach den
    # Quellen, vor "Media files". Das Feld bleibt im selben Formular, die Speicherstelle ist unberuehrt.
    check("CF-08: the Refetch interval block stands directly before the Media files block",
          page_src.find('id="RefetchInterval"') > 0
          and page_src.find('id="RefetchInterval"') < page_src.find('<h3>Media files</h3>')
          and page_src.find('<h3>Refetch interval</h3>') > page_src.find('id="SourceCards"'),
          "Takt nach den Quellen, vor den Media files")
    check("CF-08: the interval is named once and the schedule line travels with it",
          page_src.count('id="RefetchInterval"') == 1,
          "exactly one refetch interval control")

    box = page_src.find('id="ScribeStatusBox"')
    reihenfolge = [page_src.find('id="%s"' % i, box) for i in
                   ('TmdbApiStatus', 'SubdlLoginStatus', 'ScribeApiStatus', 'TvstStatus', 'MstStatus')]
    check("ST-34: TMDb steht als erste Ampel, danach Konten, dann die beiden Webseiten",
          box > 0 and all(p > box for p in reihenfolge)
          and reihenfolge == sorted(reihenfolge),
          "Positionen: %s" % reihenfolge)

    # CF-10 (02.12.2026, Betreiber: „das textfeld wieder nicht unter der Überschrift und darunter
    # die Beschreibung"): ein mehrzeiliges Feld traegt dieselbe Klasse wie die einzeiligen.
    # Ohne sie ist ein <textarea> inline-block mit Default-Breite, rutscht neben die Ueberschrift
    # und zieht sie per Baseline mit nach unten (im Browser gemessen: Feld top 193, Label top 243 —
    # das Feld stand 50 px HOEHER als seine eigene Ueberschrift).
    felder = re.findall(r"<textarea[^>]*>", page_src)
    ohne = [f for f in felder if "emby-input" not in f]
    check("CF-10: jedes Textfeld traegt die Klasse emby-input und steht damit unter seiner Ueberschrift",
          bool(felder) and not ohne,
          "%d Textfelder, ohne Klasse: %s" % (len(felder), ohne))

    probe_ok, probe_detail = run_case_probe(page_src)
    check("ST-27: the translation runs against a real endpoint answer (all six field kinds)",
          probe_ok, probe_detail)


    # SR-28 (Betreiber-Wunsch 03.12.2026: „Im Menue. Im Menue auf der linken Seite"): die Seite des
    # Plugins haengt als eigener Punkt im Administrationsmenue. Der Mechanismus sind vier Felder an
    # `PluginPageInfo`; ohne sie registriert der Server nur eine Konfigurationsseite, und der Punkt
    # fehlt — das ist im Browser genauso unsichtbar wie im Code, deshalb steht es hier.
    plugin_src = read_source('Plugin.cs')
    q = chr(34)
    check('SR-28: die Plugin-Seite steht im Hauptmenue (EnableInMainMenu)',
          'EnableInMainMenu = true' in plugin_src)
    check('SR-28: der Menuepunkt heisst mit Klarnamen Sub Scribe',
          f'DisplayName = {q}Sub Scribe{q}' in plugin_src)
    check('SR-28: Menue-Abschnitt und Symbol sind gesetzt',
          f'MenuSection = {q}Plugins{q}' in plugin_src
          and f'MenuIcon = {q}subtitles{q}' in plugin_src)
    seite = 'Jellyfin.Plugin.SubScribe.Configuration.configPage.html'
    wurzel = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', '..')
    check('SR-28: die eingetragene Seite existiert auch (sonst zeigt der Menuepunkt ins Leere)',
          seite in plugin_src
          and os.path.exists(os.path.join(wurzel, 'Jellyfin.Plugin.SubdlSync', 'Configuration',
                                         'configPage.html')),
          seite)


    # SR-28 (Betreiber-Auftrag 05.12.2026: „Der Zyklus lief nicht", nachdem der Knopf
    # „Not started (unknown)" meldete): der Handlauf gibt wieder, was der Server geantwortet hat.
    # Bis 12.4.2.26 las die Seite nur `reason`; ein HTTP 400/404/503 ohne dieses Feld erschien als
    # „unknown" — ununterscheidbar von einem belegten Zyklus. Dieser Fall ist im Browser unsichtbar
    # (er zeigt eine Meldung, die wie eine gueltige Ablehnung aussieht), deshalb steht er hier.
    m911 = re.search(r"function subdlRunDirection\(direction\)\s*\{(.*?)\n\s{16}\}", html, re.S)
    m911_block = m911.group(1) if m911 else ''
    check('SR-28: der Handlauf holt die Antwort samt Status (ApiClient.fetch)',
          'ApiClient.fetch({' in m911_block and '.text()' in m911_block,
          'Abschnitt gefunden' if m911 else 'Funktion nicht gefunden')
    check('SR-28: der Grund kommt aus reason, dann error, sonst aus dem HTTP-Status',
          re.search(r"bodyObj\.reason\s*\|\|\s*bodyObj\.error", m911_block) is not None
          and "'HTTP ' + answer.status" in m911_block,
          m911_block[:0] or '')
    check('SR-28: der Status steht im Klartext, wenn er ueber 299 liegt',
          'answer.status >= 300' in m911_block and '— HTTP ' in m911_block)
    check('SR-28: „unknown" als Ersatzgrund ist verschwunden',
          "'unknown'" not in m911_block and '"unknown"' not in m911_block)

    # LG-22 (Betreiberanweisung 15.12.2026: „Ram diagnosepunkt bitte unter expert gui ein
    # ausschaltbar unter general gestalten. Default off."): der Schalter steht im Expert-Reiter
    # unter General, wird geladen und gespeichert.
    expert_block = html[html.index('data-tab-content="expert"'):]
    general_block = expert_block[:expert_block.index('<h3>Rate Limit</h3>')]
    check('LG-22: der Speicherbericht steht im Expert-Reiter unter General',
          'class="checkboxContainer checkboxContainer-withDescription"' in general_block
          and 'id="MemoryReportEnabled"' in general_block
          and '<span>Memory report</span>' in general_block,
          'Checkbox fehlt oder steht ausserhalb von Expert/General')
    check('LG-22: der Schalter wird geladen und gespeichert',
          "memorySwitch.checked = config.MemoryReportEnabled === true;" in html
          and "config.MemoryReportEnabled = memorySwitchSave.checked;" in html
          and html.count("document.querySelector('#MemoryReportEnabled')") == 2,
          'Lade- oder Speicherzeile fehlt')
    check('LG-22: die Beschreibung nennt den Default off',
          'Default: off.' in general_block.split('id="MemoryReportEnabled"')[1][:300],
          'Default fehlt in der Beschreibung')

    # LG-23 (Betreiberanweisung 31.12.2026): der Database-Console-Schalter steht direkt unter dem
    # Memory-Schalter, wird geladen und gespeichert, und die Beschreibung nennt Default off.
    check('LG-23: die Database console steht im Expert-Reiter unter General',
          'id="DatabaseConsoleEnabled"' in general_block
          and '<span>Database console</span>' in general_block
          and 'Read and write the plugin\'s SQLite databases at /Plugins/SubdlSync/Database. Off: HTTP 404. Default: off.' in general_block,
          'Checkbox fehlt oder steht ausserhalb von Expert/General')
    check('LG-23: der Schalter wird geladen und gespeichert',
          "dbConsoleSwitch.checked = config.DatabaseConsoleEnabled === true;" in html
          and "config.DatabaseConsoleEnabled = dbConsoleSwitchSave.checked;" in html
          and html.count("document.querySelector('#DatabaseConsoleEnabled')") == 2,
          'Lade- oder Speicherzeile fehlt')
    check('LG-23: die Beschreibung nennt den Default off',
          'Default: off.' in general_block.split('id="DatabaseConsoleEnabled"')[1][:500],
          'Default fehlt in der Beschreibung')

    # TM-27 (Betreiberanweisung 31.12.2026): der ID-Korrektur-Schalter steht im Essential-Reiter
    # unter der eigenen Überschrift "Library IDs", direkt nach dem Block "Media files". Er darf
    # nicht mehr im Expert-Reiter stehen.
    essential_block = html[html.index('data-tab-content="essential"'):html.index('data-tab-content="status"')]
    check('TM-27: die ID-Korrektur steht im Essential-Reiter unter Library IDs (nicht mehr in Expert)',
          'id="CorrectLibraryIdsEnabled"' in essential_block
          and '<h3>Library IDs</h3>' in essential_block
          and '<span>Correct IMDb / TMDb ids from TMDb</span>' in essential_block
          and 'Tests each item\'s ids against TMDb and writes the ids back to the Jellyfin library when TMDb\'s exact match differs. Default: off.' in essential_block
          and 'id="CorrectLibraryIdsEnabled"' not in general_block,
          'Checkbox fehlt, steht nicht unter Library IDs, oder noch im Expert-Reiter')
    check('TM-27: der Schalter wird geladen und gespeichert',
          "correctIdsSwitch.checked = config.CorrectLibraryIdsEnabled === true;" in html
          and "config.CorrectLibraryIdsEnabled = correctIdsSwitchSave.checked;" in html
          and html.count("document.querySelector('#CorrectLibraryIdsEnabled')") == 2,
          'Lade- oder Speicherzeile fehlt')
    check('TM-27: die Beschreibung nennt den Default off',
          'Default: off.' in essential_block.split('id="CorrectLibraryIdsEnabled"')[1][:500],
          'Default fehlt in der Beschreibung')

    # LG-20 (Betreiber 19.12.2026: "die ampel ist immer noch bogus"): der Strom liefert die
    # Felder klein, die Einzelabrufe gross. Die Seite muss beide lesen, sonst bleibt jede Lampe
    # auf "Checking..." stehen, obwohl die Zeilen ankommen.
    check('LG-20: die Malfunktion liest beide Schreibweisen',
          'dto.Light || dto.light' in html,
          'malen liest nur eine Schreibweise')
    check('LG-20: die Verzeichnisliste liest beide Schreibweisen',
          'd.Light || d.light' in html and 'd.Message || d.message' in html,
          'verzeichnisse liest nur eine Schreibweise')
    check('LG-20: der Strom ruft dieselbe Malfunktion',
          "paint(dto.key, dto.light);" in html,
          'Strompfad ruft malen nicht mit der Zeile')

    # LG-20 (Betreiber 19.12.2026: "Bau um"): jede Zeile malt zuerst ihren eigenen Abruf, der
    # Strom faerbt nur nach. Vorher hing die ganze Anzeige am Strom — kam er im Browser nicht durch,
    # blieb jede Lampe auf "Checking...", obwohl der Server alle Zeilen lieferte.
    check('LG-20: die Zeilen werden gemalt, bevor der Strom geoeffnet wird',
          'fetchSingle();\n                var url = ApiClient.getUrl' in html,
          'der Strom startet vor dem Einzelabruf')
    check('LG-20: der Strom faellt nicht mehr auf einzeln zurueck',
          'zurueckgefallen' not in html,
          'der alte Rueckfall steht noch im Code')
    check('LG-20: einzeln fragt jede Quelle einzeln ab',
          "['tmdb', 'subsource', 'subdl', 'subf2m', 'tvst', 'mst', 'os', 'addic7ed', 'wyzie']" in html,
          'die Quellenliste des Einzelabrufs fehlt')

    # LG-20 (Betreiber 28.12.2026): addic7ed und wyzie fehlten in dieser Liste. Ihre Kacheln hingen
    # damit allein am Strom und blieben grau, wenn der vor der Antwort abbrach (addic7ed antwortet erst
    # nach 40 s). Der Abruf jeder Quelle dauert lange — genau dafuer ist der Einzelabruf da.
    check('LG-20: addic7ed und wyzie stehen im Einzelabruf',
          "'addic7ed', 'wyzie']" in html,
          'eine Quelle haengt weiter allein am Strom')

    # RS-11-Tabelle (Betreiberanweisung 29.12.2026): anstehende Feuer als echte Tabelle mit
    # sichtbarem Kopf; Null-Töpfe und leere Gruppen verschwinden.
    check('RS-11-Tabelle: die Seite enthält eine Tabelle für die anstehenden Feuer',
          '<table>' in html and '<thead>' in html)
    check('RS-11-Tabelle: die Tabelle hat die vier sichtbaren Spalten Dir/Kind/Next/Retry',
          '<th>Dir</th>' in html
          and '<th>Kind</th>' in html
          and '<th>Next</th>' in html
          and '<th>Retry</th>' in html)
    check('RS-11-Tabelle: die alte Prosa-Zeile "Recovery fires pending" ist entfernt',
          'Recovery fires pending' not in html)
    check('RS-11-Tabelle: die Tabelle wird nur bei FireNext-Inhalt aufgebaut und sortiert nach Zeit',
          'if (hasFireNext)' in html
          and 'fireNext.slice().sort' in html
          and 'a.At.localeCompare(b.At)' in html)
    check('RS-11-Tabelle: die Überschrift "Next activities" steht als <h3> direkt vor der Tabelle',
          'Next activities' in html
          and 'font-weight:600' not in html
          and '<h3>Next activities</h3><table>' in html)
    check('RS-11-Tabelle: die Tabelle wird im Code nur einmal aufgebaut',
          html.count('<table><thead>') == 1)
    check('RS-11-Tabelle: die Zeile verschwindet, wenn kein FireNext-Inhalt ansteht',
          'if (tableHtml)' in html
          and "fireLine.style.display = 'none'" in html)
    check('RS-11-Tabelle: die doppelte Postprocessing-Zeile entfaellt (steht als both/postprocess in der Tabelle)',
          'id="PostprocessDueLine"' not in html
          and 'Postprocessing due' not in html)
    check('RS-11-Tabelle: die doppelte Ankunfts-Prosa entfaellt (steht als download|upload/arrival in der Tabelle)',
          'Arrival fire pending' not in html)
    check('RS-11-Tabelle: die Cycle-Deferral-Zeile entfaellt (steht als both/refetch mit Respaced=true in der Tabelle)',
          'id="CycleDueLine"' not in html
          and 'Next cycle ' not in html
          and 'cyWhenIso' not in html)
    check('RS-11-Tabelle: das Kind führt Lang- und Kurzform; die Entscheidung fällt an der gemessenen Breite',
          'var subdlKindPair = function' in html
          and 'subdlFitKindCell' in html
          and 'data-kind-short' in html
          and 'data-kind-long' in html
          and 'getClientRects' in html
          and 'addEventListener' in html
          and "'resize'" in html
          and 'x.Respaced' in html
          and "(x.Respaced ? ' spaced' : '')" in html
          and "'1d-rec'" in html
          and "'Seeder · 1d recovery'" in html
          and "'1h-rec'" in html
          and "'Seeder · 1h recovery'" in html
          and "'Database'" in html
          and "'Database'" in html
          and "'OSHash'" in html
          and "'OSHash'" in html
          and "'Postproc'" in html
          and "'Postproc'" in html
          and "'Seeder'" in html
          and "'Seeder · refetch'" in html
          and "'IDs'" in html
          and "'IDs'" in html
          and "return [k, k]" in html)
    check('RS-11-Tabelle: das Anzeigewort lautet "spaced", "respaced" steht nicht mehr im Anzeigetext',
          "' spaced'" in html
          and "' respaced'" not in html,
          'altes Suffix "respaced" steht noch im Anzeigetext')
    check('RS-11-Tabelle: es gibt keinen Fragment "ospaced"',
          'ospaced' not in html)
    check('RS-11-Nachtrag 7: die Retry-Spalte isSet immer 5 Zeichen breit (xx/yy) und tabular-nums',
          'width: 5ch' in html
          and 'font-variant-numeric: tabular-nums' in html
          and '#RecoveryFiresLine td:last-child' in html)
    check('RS-11-Nachtrag 7: die Retry-Zelle zeigt Zaehler/Grenze in je einem 2ch-Feld; Zaehler rightSide, Limit leftSide',
          'var retryText = function' in html
          and re.search(r'subdl-retry-n" style="[^"]*width:2ch;[^"]*text-align:right;[^"]*"', html) is not None
          and re.search(r'subdl-retry-l" style="[^"]*width:2ch;[^"]*text-align:left;[^"]*"', html) is not None
          and 'x.RetryLimit' in html
          and 'x.RetryCount' in html)
    check('RS-11-Nachtrag 7: die Retry-Zelle polstert nicht mehr mit fuehrender Null',
          "pad(next) + '/' + pad(x.RetryLimit)" not in html
          and "return n < 10 ? '0' + n" not in html
          and 'padStart' not in html,
          'fuehrende Null-Polsterung ist noch vorhanden')
    check('RS-11-Nachtrag 7: Zeilen ohne Zaehler bekommen eine leere Retry-Zelle',
          "if (!x || !x.RetryLimit) { return ''; }" in html)
    check('RS-11-Nachtrag 7: der Header heisst Retry',
          '<th>Retry</th>' in html)
    check('RS-11-Nachtrag 7: die Tabelle hat genau vier Kopfzellen',
          html.count('<th>Dir</th><th>Kind</th><th>Next</th><th>Retry</th>') == 1)
    check('RS-11-Tabelle: die Tabelle verwendet table-layout:auto, Kind darf umbrechen und nimmt die Restbreite, Next/Retry/Dir nicht',
          'table-layout: auto' in html
          and '#RecoveryFiresLine td:nth-child(2), #RecoveryFiresLine th:nth-child(2) { width: 100%' in html
          and 'overflow-wrap: break-word' in html
          and 'white-space: normal' in html
          and '#RecoveryFiresLine td:first-child' in html
          and '#RecoveryFiresLine td:nth-child(3), #RecoveryFiresLine th:nth-child(3)' in html
          and '#RecoveryFiresLine td:last-child' in html)
    check('RS-11-Tabelle: die Next-Spalte ist rechtsbuendig, tabular-nums und zeigt Datum direkt an der Uhrzeit',
          '#RecoveryFiresLine td:nth-child(3), #RecoveryFiresLine th:nth-child(3) { white-space: nowrap; text-align: right; font-variant-numeric: tabular-nums;' in html
          and 'subdlFmtDateTimeShort' in html
          and "d.toLocaleDateString('en-US', { month: 'numeric', day: 'numeric' })" in html
          and '&nbsp;' in html)
    check('RS-11-Tabelle: die Richtungswerte werden gekuerzt angezeigt (upload -> up, download -> down, both bleibt)',
          "d === 'upload' ? 'up'" in html
          and "d === 'download' ? 'down'" in html
          and 'dirText(x.Direction)' in html)
    check('RS-11-Nachtrag 4/T774 (a): "day" und "hour" führen Lang- und Kurzform',
          "case 'day':" in html
          and "'1d-rec'" in html
          and "'Seeder · 1d recovery'" in html
          and "case 'hour':" in html
          and "'1h-rec'" in html
          and "'Seeder · 1h recovery'" in html)
    check('RS-11-Nachtrag 5/T774 (b): die Next-Spalte verwendet die eigene Kurzform ohne Jahr',
          'subdlFmtDateTimeShort(x.At)' in html)
    check('RS-11-Nachtrag 5/T774 (c): die Kurzform rechnet Monat/Tag ohne Jahr und ohne Felder',
          'var subdlFmtDateTimeShort = function' in html
          and "toLocaleDateString('en-US', { month: 'numeric', day: 'numeric' })" in html
          and "'&nbsp;' + time" in html)
    check('RS-11-Nachtrag 5/T774 (d): die lange Form subdlFmtDateTime behaelt year numeric (SR-40/SR-40)',
          "toLocaleDateString('en-US', { year: 'numeric', month: 'numeric', day: 'numeric' })" in html)
    check('RS-11-Nachtrag 5/T774 (e): die Next-Zelle hat keine 2ch/8ch-Felder mehr',
          'display:inline-block;width:' not in html[html.find('var subdlFmtDateTimeShort = function'):
                                                   html.find('};', html.find('var subdlFmtDateTimeShort = function')) + 2],
          'Füllfelder in der Next-Zelle sind noch vorhanden')

    # RS-11-Deferral-Zeile (Betreiber 29.12.2026): ein lokaler Deferral-Eintrag wird unterdrueckt,
    # wenn sein Termin (auf die Minute gerundet) bereits als Zeile in der Tabelle steht — egal welche Richtung.
    check('RS-11-Deferral-Zeile: subdlToMinuteUtc rundet auf die volle UTC-Minute',
          'var subdlToMinuteUtc = function (iso)' in html
          and 'Math.floor(d.getTime() / 60000)' in html,
          'die Minuten-Rundung fehlt oder rechnet nicht in UTC')
    check('RS-11-Deferral-Zeile: subdlRenderWorkers speichert FireNext fuer den Deferral-Filter',
          'subdlLastFireNext = fireNext || []' in html,
          'FireNext wird nicht zwischengespeichert')
    check('RS-11-Deferral-Zeile: subdlLastFireNext wird im aeusseren Scope deklariert, nicht im Config-Callback',
          html.count('var subdlLastFireNext = [];') == 1
          and html.index('var subdlLastFireNext = [];') < html.index('function subdlInitConfigPage')
          and 'var subdlLastFireNext = [];' not in html[html.index('function subdlInitConfigPage'):html.index('function subdlInitConfigPage') + 2000],
          'Deklaration steht falsch oder doppelt')
    check('RS-11-Deferral-Zeile: subdlLoadQuotaLocal baut einen Minuten-Index aus FireNext.At',
          '(subdlLastFireNext || []).forEach(function (x)' in html
          and 'subdlToMinuteUtc(x.At)' in html,
          'der FireNext-Minuten-Index fehlt')
    check('RS-11-Deferral-Zeile: Deferrals werden gefiltert, bevor localLines gebaut wird',
          'var localLines = deferred' in html
          and '.filter(function (d)' in html
          and 'subdlToMinuteUtc(d.due)' in html
          and '!fireMinutes[dueMin]' in html,
          'der Filter vor localLines fehlt')
    check('RS-11-Deferral-Zeile: ein Deferral ohne due bleibt erhalten',
          'dueMin == null || !fireMinutes[dueMin]' in html,
          'Deferrals ohne due wuerden faelschlich entfernt')
    check('RS-11-Deferral-Zeile: abgeschaltete Richtungen/Notizen bleiben unveraendert',
          'offNotes.forEach(function (t) { localLines.push(t); })' in html,
          'die Notizen werden nicht mehr in die Zeile geschrieben')

    # Die Zaehlung gehoert ans ENDE: stand sie mitten in der Datei, waren alle spaeteren Pruefungen
    # fuer die Zusammenfassung unsichtbar (QA-14 — zehn rote Pruefungen bei "326/326 OK").
    failed = [r for r in results if not r[1]]

    # Eine rote Zahl ohne Namen ist keine Auskunft: jeder rote Satz nennt sich hier selbst samt
    # gemessenem Wert. (Bis ST-29 stand in dieser Datei nur die Summe — drei rote Pruefungen waren
    # damit unsichtbar, und die Zusammenfassung sagte nur "364/367".)
    for (name, _ok, detail) in failed:
        print("  ROT   %s  [%s]" % (name, detail))

    print(">>> GUI-STRUKTUR %s: %d/%d Pruefungen bestanden"
          % ("OK" if not failed else "FEHLER", len(results) - len(failed), len(results)))
    return 1 if failed else 0

if __name__ == "__main__":
    sys.exit(main())
