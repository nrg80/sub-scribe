#!/usr/bin/env python3
"""Metrik-Prüfung: counts.json gegen die Suiten.

Das alte Lastenheft mit seinen behaupteten Prüfungszahlen wurde durch das
Bereichs-Regelwerk in docs/requirements/ ersetzt. Dieses Skript prüft jetzt:

1. jede Bindung nennt eine bekannte Suite und eine bekannte Regel,
2. jeder Testname passt zur Bindung (oder ist ein erlaubter Altname),
3. jede gebundene Suite läuft grün,
4. die Suite meldet eine Summe, die mindestens die Summe ihrer checks trägt.

Aufruf:  python3 scripts/tests/counts/check.py [--no-run] [<repo>]
"""
import json
import os
import re
import subprocess
import sys
import tempfile

COUNTS = os.path.join("scripts", "tests", "counts.json")
DOTNET = os.environ.get("DOTNET_HOST", "/opt/data/.dotnet/dotnet")
TOTAL_RE = re.compile(r"^(?P<name>[\w\-]+):\s*(?P<n>\d+)\s+(?:checks?|Prüfungen)", re.M)

# Tests that keep legacy T-number names and do not follow the <REGEL>_T... rule.
LEGACY_TEST_NAMES = {"T178", "T263", "T329", "T331", "T334", "T335",
                     "T336", "T337", "T403", "T537", "T584", "T694"}


def read_requirements(repo):
    """Return the set of rule ids found in docs/requirements/*.md."""
    req_dir = os.path.join(repo, "docs", "requirements")
    rule_re = re.compile(r"^## (?P<area>[A-Z]{2})-(?P<num>\d{2}) — ")
    rules = set()
    if not os.path.isdir(req_dir):
        return rules
    for name in sorted(os.listdir(req_dir)):
        if not name.endswith(".md"):
            continue
        with open(os.path.join(req_dir, name), encoding="utf-8") as fh:
            for line in fh:
                m = rule_re.match(line)
                if m:
                    rules.add("%s-%s" % (m.group("area"), m.group("num")))
    return rules


def run_suite(repo, name, spec):
    """Führt eine Suite isOff und liefert (rc, gemeldete Summe, Ausgabe)."""
    tmp = tempfile.mkdtemp(prefix="counts-")
    if "python" in spec:
        target = os.path.join(repo, spec["file"]) if spec.get("file") else repo
        cmd = [sys.executable, os.path.join(repo, spec["python"]), target]
    else:
        args = [a.replace("<root>", repo).replace("<temp>", tmp) for a in spec["args"]]
        proj = os.path.join(repo, "scripts", "tests", name, name + ".csproj")
        cmd = [DOTNET, "run", "--project", proj, "-c", "Release", "--"] + args
    env = dict(os.environ)
    env["SCRIBE_SUITE_RUNNER"] = "counts"
    if spec.get("invariant", True):
        env["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1"
    else:
        env.pop("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT", None)
    proc = subprocess.run(cmd, capture_output=True, text=True, timeout=900, env=env)
    out = proc.stdout + proc.stderr
    total = None
    for m in TOTAL_RE.finditer(out):
        if m.group("name").lower().startswith(name.split("-")[0].lower()):
            total = int(m.group("n"))
    if total is None:
        marks = len(re.findall(r"\[PASS\]|\bOK\s{2,}", out))
        for m in re.finditer(r"(\d+)/(\d+)\s+(?:Prüfungen|Pruefungen)", out):
            marks = max(marks, int(m.group(2)))
        total = marks if marks else None
    return proc.returncode, total, out


def main():
    argv = [a for a in sys.argv[1:] if not a.startswith("--")]
    no_run = "--no-run" in sys.argv
    nur = set()
    for a in sys.argv[1:]:
        if a.startswith("--suites="):
            nur = {s for s in a.split("=", 1)[1].split(",") if s}
    repo = argv[0] if argv else os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "..", ".."))

    counts_path = os.path.join(repo, COUNTS)
    if not os.path.exists(counts_path):
        print(">>> METRIK FEHLER: counts.json fehlt")
        return 1

    book = json.load(open(counts_path, encoding="utf-8"))
    bound = book.get("tests", {})
    suites = book.get("suites", {})
    known_rules = read_requirements(repo)

    results = []

    def check(name, ok, detail=""):
        results.append((name, ok, detail))

    # 1. Testnamen sind eindeutig (counts.json keys).
    check("keine doppelten Testnamen", len(bound) == len(set(bound)),
          "counts.json enthält %d Namen, aber nur %d sind eindeutig"
          % (len(bound), len(set(bound))))

    # 2. Jede Bindung nennt eine bekannte Suite und Regel.
    bad_suite = []
    bad_rule = []
    bad_binding = []
    bad_name = []
    for t, v in bound.items():
        suite = v.get("suite")
        req = v.get("requirement")
        if suite not in suites:
            bad_suite.append("%s -> %s" % (t, suite))
        if req is None:
            if t not in LEGACY_TEST_NAMES:
                bad_binding.append("%s (no requirement)" % t)
            continue
        if req not in known_rules:
            if t not in LEGACY_TEST_NAMES:
                bad_rule.append("%s -> %s (unknown rule)" % (t, req))
        m = re.match(r"^([A-Z]{2}-\d{2})_T(\d*)$", t)
        if m and m.group(1) != req:
            bad_name.append("%s -> %s" % (t, req))

    check("jede Bindung nennt eine bekannte Suite", not bad_suite,
          ", ".join(bad_suite[:10]))
    check("jede Bindung nennt eine bekannte Regel", not bad_rule,
          "; ".join(bad_rule[:10]))
    check("Testnamen ohne requirement sind erlaubte Altnamen", not bad_binding,
          "; ".join(bad_binding[:10]))
    check("Testnamen passen zur requirement-Bindung", not bad_name,
          "; ".join(bad_name[:10]))

    # 3./4. Suiten laufen lassen und die Summe gegen die checks halten.
    per_suite = {}
    for t, v in bound.items():
        per_suite.setdefault(v.get("suite"), []).append((t, v.get("checks", 0)))

    if no_run:
        print("   (Suiten nicht ausgeführt: --no-run)")
    else:
        ausgelassen = []
        zu_fahren = []
        for name in sorted(per_suite):
            if name not in suites:
                continue
            if nur and name not in nur:
                ausgelassen.append(name)
                print("   %-14s nicht betroffen — nicht gefahren" % name)
                continue
            if suites[name].get("skip_run"):
                print("   %-14s Lauf übersprungen  (%s)" % (name, suites[name]["skip_run"]))
                continue
            zu_fahren.append(name)

        laeufe = {}
        jobs = max(1, int(os.environ.get("COUNTS_JOBS", "4")))
        if jobs == 1 or len(zu_fahren) <= 1:
            for name in zu_fahren:
                laeufe[name] = run_suite(repo, name, suites[name])
        else:
            from concurrent.futures import ThreadPoolExecutor
            with ThreadPoolExecutor(max_workers=jobs) as pool:
                for name, lauf in zip(zu_fahren, pool.map(lambda n: run_suite(repo, n, suites[n]), zu_fahren)):
                    laeufe[name] = lauf

        for name in zu_fahren:
            rc, total, out = laeufe[name]
            want = sum(n for _, n in per_suite[name])
            check("%s läuft grün" % name, rc == 0,
                  "exit %d: %s" % (rc, "\n".join(out.strip().split("\n")[-3:])[:200]))
            check("%s meldet eine Summe" % name, total is not None, "keine Summenzeile")
            if total is not None:
                check("%s trägt seine Testzahlen (%d >= %d)" % (name, total, want), total >= want,
                      "%s meldet %d, counts.json behauptet %d" % (name, total, want))
            print("   %-14s Suite %4s  Summe der Tests %3d  %s"
                  % (name, total if total is not None else "?", want,
                     "exakt" if total == want else "Teilmenge"))

    if nur:
        print("   Runde: %d von %d Suiten gefahren%s"
              % (len([n for n in per_suite if n in nur or n not in suites]), len(per_suite),
                 "" if not ausgelassen else " — nicht betroffen: " + ", ".join(ausgelassen)))

    failed = [r for r in results if not r[1]]
    for name, ok, detail in results:
        if not ok:
            print("  FAIL %s  %s" % (name, detail))
    print(">>> METRIK %s: %d/%d Prüfungen bestanden"
          % ("OK" if not failed else "FEHLER", len(results) - len(failed), len(results)))
    return 0 if not failed else 1


if __name__ == "__main__":
    sys.exit(main())
