"""Fails if test coverage is too low. Usage: check-coverage.py <folder with cobertura files>

A line or branch counts as covered if either test project covers it. Reports only give the number of
branches covered per line, so the higher of the two is used, which can only understate the result.
"""
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

LINES_OVERALL = 85
BRANCHES_IN = {"Trading": 95, "Auth": 95}

lines, branches = {}, {}
reports = list(Path(sys.argv[1]).rglob("*.cobertura.xml"))
for report in reports:
    for cls in ET.parse(report).getroot().iter("class"):
        file = cls.get("filename").replace("\\", "/")
        if "src/SchwabMcp.Server/" not in file or "/obj/" in file:
            continue
        file = file.split("src/SchwabMcp.Server/")[1]
        for line in cls.iter("line"):
            key = (file, int(line.get("number")))
            lines[key] = max(lines.get(key, 0), int(line.get("hits")))
            if m := re.search(r"\((\d+)/(\d+)\)", line.get("condition-coverage") or ""):
                covered, total = int(m[1]), int(m[2])
                old = branches.get(key, (0, 0))
                branches[key] = (max(old[0], covered), max(old[1], total))

if not lines:
    sys.exit(f"No coverage data found in {len(reports)} report(s).")

failed = False


def check(name, covered, total, minimum):
    global failed
    percent = 100 * covered / total if total else 0
    failed |= percent < minimum
    print(f"{'ok  ' if percent >= minimum else 'FAIL'} {name}: {percent:.1f}% ({covered}/{total}), at least {minimum}%")


check("lines overall", sum(h > 0 for h in lines.values()), len(lines), LINES_OVERALL)
for folder, minimum in BRANCHES_IN.items():
    mine = {k: v for k, v in branches.items() if k[0].startswith(folder + "/")}
    check(f"branches in {folder}/", sum(c for c, _ in mine.values()), sum(t for _, t in mine.values()), minimum)
    for (file, number), (covered, total) in sorted(mine.items()):
        if covered < total:
            print(f"       {file}:{number} {covered}/{total}")
sys.exit(failed)
