#!/usr/bin/env bash
# Which suites carry a change? — the fast lane for a hand-checked round.
#
# Anlass (Bediener-Anweisung 09.12.2026: „Das dauert ja immer länger... Wieso?" — „Optimieren unbedingt"):
# eine Runde fuhr dieselben Suiten dreimal — einmal von Hand, einmal in `counts`, einmal in
# `scripts/release.sh`. Gemessen an einer Runde: Build→`endpoints` 10m38s, `counts` 4m02s, `release.sh`
# 9m09s. Wer von Hand nur die BETROFFENEN Suiten faehrt und dann `release.sh` die volle Runde laufen
# laesst, spart einen vollen Durchgang.
#
# Aufruf:
#   scripts/tests/affected.sh                 # aus dem Arbeitsstand (git status)
#   scripts/tests/affected.sh --run           # die betroffenen Suiten gleich fahren
#   scripts/tests/affected.sh <datei> ...     # fuer genannte Dateien
#
# Die Zuordnung ist ABSICHTLICH grob und im Zweifel zu breit: eine Suite zu viel kostet Minuten, eine zu
# wenig kostet einen falschen gruenen Haken. Was hier nicht steht, faellt auf „alle Suiten".
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$ROOT"

RUN=0
LIST_ONLY=0
FILES=()
for a in "$@"; do
    case "$a" in
        --run) RUN=1 ;;
        # --list: nur die Namen der betroffenen Suiten, eine je Zeile ("ALL", wenn eine Datei keine
        # Zuordnung hat). So kann `scripts/release.sh` die Runde auf das Noetige kuerzen, statt jede
        # Suite zu fahren, die dieser Diff gar nicht beruehrt (Befund 10.12.2026: sechs Minuten je
        # Release, davon der groesste Teil Wiederholung).
        --list) LIST_ONLY=1 ;;
        *) FILES+=("$a") ;;
    esac
done

if [[ ${#FILES[@]} -eq 0 ]]; then
    mapfile -t FILES < <(git status --porcelain | awk '{ $1=""; sub(/^ /, ""); print }')
fi

if [[ ${#FILES[@]} -eq 0 ]]; then
    echo "kein Unterschied zum letzten Commit — nichts zu fahren"
    exit 0
fi

declare -A SUITES=()
add() { SUITES["$1"]=1; }
ALL=0

for f in "${FILES[@]}"; do
    case "$f" in
        scripts/tests/*/*.cs)
            # Aenderung am Testprogramm: die Suite selbst fahren.
            s="${f#scripts/tests/}"; add "${s%%/*}" ;;
        docs/*|README.md)
            add spec-doc; add readability; add doc-hygiene ;;
        scripts/tests/counts.json|scripts/tests/*/check.py)
            add spec-doc ;;
        Jellyfin.Plugin.SubdlSync/Configuration/configPage.html)
            add gui-structure ;;
        # Der SubDL-Client wird von zehn Suiten gelesen (gemessen: grep -rl ScribeApiClient).
        # Ohne Zuordnung fiel jede Aenderung an ihm in die volle Runde.
        Jellyfin.Plugin.SubdlSync/Api/ScribeApiClient.cs)
            add sources; add endpoints; add archivecache; add seasonpack; add packretry; add quality; add textfold; add matrix; add framerate; add tvsubtitles ;;
        # Die Sitzplatz-Regel und der Quota-Dienst haben bis 20.12.2026 keine Zuordnung gehabt und
        # damit jede Aenderung an ihnen in die volle Runde gezwungen. Die Suiten sind gemessen:
        # `grep -rl <Symbol> scripts/tests --include=*.cs`.
        Jellyfin.Plugin.SubdlSync/Api/Endpoints/SourceOrder.cs)
            add sources; add endpoints; add offstate ;;
        Jellyfin.Plugin.SubdlSync/Api/ScribeQuotaService.cs)
            add sources; add endpoints; add offstate; add runonce; add stopfire; add seasonpack ;;
        Jellyfin.Plugin.SubdlSync/Api/ArchiveDiskCache.cs|Jellyfin.Plugin.SubdlSync/Api/ArchiveKey.cs)
            add archivecache; add tvsubtitles; add endpoints ;;
        Jellyfin.Plugin.SubdlSync/Api/TvSubtitlesClient.cs|Jellyfin.Plugin.SubdlSync/Api/Endpoints/TvSubtitles*)
            add tvsubtitles; add endpoints ;;
        Jellyfin.Plugin.SubdlSync/Api/SubtitleTextDecoding.cs|Jellyfin.Plugin.SubdlSync/Api/Endpoints/Subtitle*)
            add endpoints; add formats ;;
        Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs)
            add endpoints; add sources; add seasonpack; add packretry ;;
        Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs)
            add endpoints; add sources ;;
        # F-M957: die Delta-Regel der Statistik lesen drei Suiten — vorher fiel sie in "keine
        # Zuordnung" und zwang damit jede Aenderung an ihr in die volle Runde.
        Jellyfin.Plugin.SubdlSync/Pipeline/StatusCounterDelta.cs)
            add endpoints; add seasonpack; add reporting ;;
        Jellyfin.Plugin.SubdlSync/Qa/*)
            add formats; add fit; add endpoints ;;
        Jellyfin.Plugin.SubdlSync/Sources/*)
            add sources; add endpoints ;;
        Jellyfin.Plugin.SubdlSync/Registry/*|Jellyfin.Plugin.SubdlSync/Data/*)
            add endpoints; add reporting ;;
        Jellyfin.Plugin.SubdlSync/ScheduledTasks/*)
            add endpoints; add sources ;;
        Jellyfin.Plugin.SubdlSync/Api/ScribeReset.cs)
            add endpoints; add reporting; add statefile ;;
        Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs)
            add endpoints; add reporting; add gui-structure ;;
        Jellyfin.Plugin.SubdlSync/Plugin.cs)
            add endpoints; add reporting ;;
        Jellyfin.Plugin.SubdlSync/*.csproj|build.yaml|manifest.json)
            : ;;   # Version und Release-Artefakt: kein Pruefgegenstand
        scripts/*.sh|scripts/*.py|scripts/tests/affected.sh|Directory.Build.props)
            : ;;   # Werkzeug: kein Pruefgegenstand (die Bau-Sperre prueft sich selbst)
        *)
            ALL=1 ;;
    esac
done

if [[ $ALL -eq 1 ]]; then
    [[ $LIST_ONLY -eq 1 ]] && { echo "ALL"; exit 0; }
    echo "mindestens eine Datei ohne Zuordnung — volle Runde"
    echo "(die volle Runde faehrt ohnehin scripts/release.sh)"
    exit 0
fi

LIST="$(printf '%s\n' "${!SUITES[@]}" | sort)"
[[ $LIST_ONLY -eq 1 ]] && { printf '%s\n' "$LIST"; exit 0; }

# Dokumente haben eigene Pruefer, der Rest sind dotnet-Projekte.
PY_DONE=0
echo "betroffen:"
for s in $LIST; do
    if [[ -f "scripts/tests/$s/check.py" ]]; then
        echo "  $s (Dokumenten-Prüfer)"
        if [[ $RUN -eq 1 ]]; then
            python3 "scripts/tests/$s/check.py" "$ROOT" | tail -2
        fi
        PY_DONE=1
    else
        echo "  $s (Suite)"
    fi
done

if [[ $RUN -eq 0 ]]; then
    echo
    echo "fahren mit: scripts/tests/affected.sh --run"
    exit 0
fi

# Der Bau verlangt eine Aufrufer-Kennung (Directory.Build.props, ScribeSuiteRunnerGate).
export SCRIBE_SUITE_RUNNER=affected.sh
export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=0
export LD_LIBRARY_PATH="/opt/data/jf-test/libicu/usr/lib/aarch64-linux-gnu${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
export PluginDir="$ROOT/Jellyfin.Plugin.SubdlSync/bin/Release/net10.0"
export ScribeRepoRoot="$ROOT"

for s in $LIST; do
    [[ -f "scripts/tests/$s/check.py" ]] && continue
    echo "=== $s"
    /opt/data/.dotnet/dotnet run --project "scripts/tests/$s/$s.csproj" -c Release -- "$ROOT" 2>&1 \
        | grep -E "FAIL|bestanden|all green|OK" | tail -2
done

echo
echo "gruen heisst hier: die betroffenen Suiten. Die volle Runde faehrt scripts/release.sh."
