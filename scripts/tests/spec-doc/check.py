#!/usr/bin/env python3
# This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Sub Scribe is free software: you can redistribute it and/or modify it under
# the terms of the GNU General Public License as published by the Free Software
# Foundation, either version 3 of the License, or (at your option) any later
# version. Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the
# implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
# See the GNU General Public License for more details.

"""Structural checks for docs/requirements/*.md, no build needed.

Run: python3 scripts/tests/spec-doc/check.py [repo]
Exit code 0 = all checks pass.
"""

import json
import os
import re
import sys

results = []

# Order matches the area set used throughout the project.
AREAS = ["UP", "DL", "LG", "QA", "RS", "RT", "SR", "ST", "TM", "CF"]

# Tests that keep their legacy T-number names because they were retired with
# an old suite. They do not follow the <REGEL>_T... convention.
LEGACY_TEST_NAMES = {"T178", "T263", "T329", "T331", "T334", "T335",
                     "T336", "T337", "T403", "T537", "T584", "T694"}

RE_RULE_HEADING = re.compile(r"^## (?P<area>[A-Z]{2})-(?P<num>\d{2}) — (?P<title>.+)$", re.M)
RE_WHY = re.compile(r"\*\*Why\*\*")
RE_F_M = re.compile(r"F-M\d+")
RE_T_REF = re.compile(r"\bT\d+\b")
RE_DEPRECATED = re.compile(r"no longer|previously|until now", re.I)


def check(name, ok, detail=""):
    results.append((name, bool(ok), detail))


def repo_root(start):
    """Walk up until a directory containing build.yaml is found."""
    d = os.path.abspath(start)
    while d != os.path.dirname(d):
        if os.path.exists(os.path.join(d, "build.yaml")):
            return d
        d = os.path.dirname(d)
    return os.path.abspath(start)


def main():
    root = repo_root(os.path.dirname(os.path.abspath(__file__)))
    path = sys.argv[1] if len(sys.argv) > 1 else root
    if os.path.isdir(path):
        root = path

    req_dir = os.path.join(root, "docs", "requirements")
    counts_path = os.path.join(root, "scripts", "tests", "counts.json")

    # ---- 1. All ten area files exist, each has an intro and rules ----
    area_files = {}
    missing_files = []
    for area in AREAS:
        p = os.path.join(req_dir, area + ".md")
        if not os.path.exists(p):
            missing_files.append(area + ".md")
            continue
        area_files[area] = open(p, encoding="utf-8").read()
        check("%s.md exists with intro and rules" % area,
              area_files[area].strip().startswith("# %s —" % area)
              and RE_RULE_HEADING.search(area_files[area]) is not None)

    if missing_files:
        check("all ten area files exist", False, ", ".join(missing_files))
    else:
        check("all ten area files exist", True)

    # ---- 2. IDs per area are gapless 01..N, no duplicates ----
    all_rules = {}          # "UP-42" -> (area, number, body)
    rules_by_test_key = {}  # "UP-42" used for test binding checks
    duplicate_ids = []
    gap_details = []
    for area, text in area_files.items():
        nums = []
        dupe = set()
        for m in RE_RULE_HEADING.finditer(text):
            rule_id = "%s-%s" % (m.group("area"), m.group("num"))
            if rule_id in all_rules:
                dupe.add(rule_id)
            nums.append(int(m.group("num")))
            # body = text from end of heading line up to next heading/EOF
            start = m.end()
            next_head = RE_RULE_HEADING.search(text, start)
            end = next_head.start() if next_head else len(text)
            all_rules[rule_id] = (area, int(m.group("num")), text[start:end].strip())
            rules_by_test_key[rule_id] = rule_id
        if dupe:
            duplicate_ids.extend(sorted(dupe))
        if nums:
            missing = [n for n in range(1, max(nums) + 1) if n not in nums]
            if missing:
                gap_details.append("%s: %s" % (area, ", ".join("%02d" % n for n in missing)))

    check("requirement ids are gapless within each area", not gap_details,
          "; ".join(gap_details))
    check("requirement ids are unique", not duplicate_ids,
          "duplicated: %s" % ", ".join(duplicate_ids))

    # ---- 3. Every rule has a non-empty body and a Why paragraph ----
    empty_body = []
    missing_why = []
    for rid, (area, num, body) in all_rules.items():
        if not body:
            empty_body.append(rid)
        if RE_WHY.search(body) is None:
            missing_why.append(rid)
    check("every rule has a non-empty rule text", not empty_body,
          ", ".join(empty_body[:10]))
    check("every rule has a Why paragraph", not missing_why,
          ", ".join(missing_why[:10]))

    # ---- 4. No deprecated references in the rule text (the paragraph before Why/Details) ----
    RE_NEXT_MARKER = re.compile(r"^\*\*")
    bad_refs = []
    for rid, (area, num, full_body) in all_rules.items():
        # The rule text is everything up to the first ** marker (Why or Details).
        lines = full_body.splitlines()
        body_lines = []
        for line in lines:
            if RE_NEXT_MARKER.match(line.strip()):
                break
            body_lines.append(line)
        body = "\n".join(body_lines).strip()
        reasons = []
        if RE_F_M.search(body):
            reasons.append("F-M…")
        if RE_T_REF.search(body):
            reasons.append("T<Zahl>")
        if RE_DEPRECATED.search(body):
            reasons.append("deprecated wording")
        if reasons:
            bad_refs.append("%s (%s)" % (rid, ", ".join(reasons)))
    check("rule texts contain no F-M/T/deprecated references", not bad_refs,
          "; ".join(bad_refs[:10]))

    # ---- 5. Tests in counts.json bind to existing rules and match their names ----
    if not os.path.exists(counts_path):
        check("counts.json exists", False, counts_path)
        bound_tests = {}
    else:
        check("counts.json exists", True)
        with open(counts_path, encoding="utf-8") as fh:
            book = json.load(fh)
        bound_tests = book.get("tests", {})
        known_suites = set(book.get("suites", {}).keys())

    unknown_suites = []
    bad_binding = []
    bad_name = []
    for name, spec in bound_tests.items():
        req = spec.get("requirement")
        suite = spec.get("suite")
        if suite not in known_suites:
            unknown_suites.append("%s -> %s" % (name, suite))
        if req is None:
            # Legacy T-names and retired entries do not need a requirement.
            if name not in LEGACY_TEST_NAMES:
                bad_binding.append("%s (no requirement)" % name)
            continue
        if req not in all_rules:
            if name not in LEGACY_TEST_NAMES:
                bad_binding.append("%s -> %s (unknown rule)" % (name, req))
            continue
        # If the test name follows <REGEL>_T... it must match the bound rule.
        m = re.match(r"^([A-Z]{2}-\d{2})_T(\d*)$", name)
        if m and m.group(1) != req:
            bad_name.append("%s -> %s" % (name, req))

    check("every bound suite is known", not unknown_suites,
          ", ".join(unknown_suites[:10]))
    check("every test with requirement binds to an existing rule", not bad_binding,
          "; ".join(bad_binding[:10]))
    check("test names match their requirement binding", not bad_name,
          "; ".join(bad_name[:10]))

    # ---- 6. Every rule has at least one test ----
    tested = set()
    for spec in bound_tests.values():
        req = spec.get("requirement")
        if req:
            tested.add(req)
    # The old checker never demanded a test for every requirement. A rule without a test
    # therefore has to say so itself: `**Ohne Test** — <reason>`. Only a silent gap fails.
    untested = sorted(set(all_rules) - tested)
    silent = []
    for rid in untested:
        body = all_rules[rid][2]
        m = re.search(r"^\*\*Ohne Test\*\*\s*[—–-]\s*(\S.*)$", body, re.M)
        if not m or len(m.group(1).strip()) < 8:
            silent.append(rid)
    check("every rule has a test or a reason why it has none", not silent,
          "%d silent: %s" % (len(silent), ", ".join(silent[:20])))

    # ---- 7. Docs carry no credentials, addresses or operator paths (NF-10) ----
    DOC_PATTERNS = [
        ("credential", re.compile(r"(?i)(?:api[_-]?key|token|passw(?:or)?d|secret|passwd)\s*[=:]\s*"
                                  r"(?!(?:set|unset|empty|none|required|configured|present|absent)\b)"
                                  r"(?!\{|<|\"|'|\.\.\.|…|TODO|X{3})[A-Za-z0-9][A-Za-z0-9_.-]{7,}")),
        ("key shape", re.compile(r"\b(?:ghp_|gho_|ghs_|sk-[A-Za-z0-9]{16,}|xox[baprs]-|AKIA[0-9A-Z]{16})")),
        ("hex secret", re.compile(r"\b[A-Fa-f0-9]{32,}\b")),
        ("e-mail", re.compile(r"\b[\w.+-]+@(?!example\.(?:org|com|net|invalid))[\w-]+\.[\w.]{2,}")),
        ("private host", re.compile(r"\b(?:192\.168|10\.\d{1,3}|172\.(?:1[6-9]|2\d|3[01]))\.\d{1,3}\.\d{1,3}\b")),
        ("operator path", re.compile(r"(?:/opt/data|/data/|/mnt/|/home/|C:\\Users)")),
        ("iban", re.compile(r"\b[A-Z]{2}\d{2}(?:\s?\d{4}){3,}\b")),
    ]
    doc_files = [os.path.join(root, "README.md")]
    docs_dir = os.path.join(root, "docs")
    for dirpath, _dirnames, filenames in os.walk(docs_dir):
        doc_files.extend(os.path.join(dirpath, f) for f in sorted(filenames) if f.endswith(".md"))
    leaks = []
    for f in doc_files:
        if not os.path.exists(f):
            continue
        with open(f, encoding="utf-8") as fh:
            body = fh.read()
        for name, rx in DOC_PATTERNS:
            for m in rx.finditer(body):
                leaks.append("%s: %s %r" % (
                    os.path.relpath(f, root), name, body[max(0, m.start() - 12):m.end() + 12].replace("\n", " ")))
    check("no document carries a credential, an address or an operator path (NF-10)",
          not leaks, "%d found: %s" % (len(leaks), " | ".join(leaks[:4])))

    # ---- report ----
    failed = [r for r in results if not r[1]]
    for name, ok, detail in results:
        line = "  %s %s" % ("OK  " if ok else "FAIL", name)
        if not ok and detail:
            line += "  (%s)" % detail
        print(line)
    print()
    print("   %d requirement definitions, %d tests"
          % (len(all_rules), len(bound_tests)))
    print(">>> SPEC-DOC %s: %d/%d Pruefungen bestanden"
          % ("OK" if not failed else "FEHLER", len(results) - len(failed), len(results)))
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
