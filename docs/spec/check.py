#!/usr/bin/env python3
"""Checks docs/spec against the pinned source: python3 docs/spec/check.py [--write]

Fails if a file or surface has no spec ID, an ID has no working check, or a citation does not match the code.
--write regenerates coverage.md. Needs only Python 3 and git.
"""
import pathlib, re, subprocess, sys

SPEC = pathlib.Path(__file__).resolve().parent
ROOT = SPEC.parent.parent
PIN = re.search(r"Pinned commit: `([0-9a-f]{40})`", (SPEC / "README.md").read_text()).group(1)
problems = []
bad = problems.append


def git(*a):
    return subprocess.run(["git", "-C", str(ROOT), *a], check=True, capture_output=True).stdout


files = git("ls-tree", "-r", "--name-only", PIN).decode().split("\n")[:-1]
source = {}


def lines(path):
    if path not in source:
        source[path] = git("show", f"{PIN}:{path}").decode("utf-8", "replace").split("\n")
    return source[path]


# ---- read the spec tables ----
ID = re.compile(r"^(?:F-)?[A-Z]{3}-\d{2,3}$|^MT-[A-Z]{3}-\d{2}$")
CITE = re.compile(r"`([\w./ -]+\.\w+|\.gitignore|firmware/\.gitignore):(\d+)(?:-(\d+))?`\s+`([^`]+)`")
CHECK = re.compile(r"`([\w./-]+)::(\w+)`|(MT-[A-Z]{3}-\d{2})")
rows, manual, findings, skipped = {}, {}, {}, {}
for doc in sorted(SPEC.glob("*.md")):
    if doc.name in ("coverage.md",):
        continue
    for n, line in enumerate(doc.read_text().split("\n"), 1):
        cells = [c.strip() for c in line.strip().strip("|").split("|")]
        where = f"{doc.name}:{n}"
        if not line.startswith("|") or len(cells) < 2:
            continue
        if cells[0].strip("`") in files and doc.name == "README.md":   # the out-of-scope table
            skipped[cells[0].strip("`")] = cells[1]
            continue
        if not ID.match(cells[0]):
            continue
        i = cells[0]
        if doc.name == "README.md":   # the ranked list only refers to IDs
            continue
        if i in rows or i in manual or i in findings:
            bad(f"{where} {i} is defined twice")
        want, name = (5, "ID, Severity, What breaks, Source, Proof") if i.startswith("F-") else (4, "ID, Steps, Pass, Needs") if i.startswith("MT-") else (4, "ID, Must, Source, Check")
        if len(cells) != want:
            bad(f"{where} {i} has {len(cells)} cells, wanted {want} ({name}); a | inside a cell is not allowed")
            continue
        (findings if i.startswith("F-") else manual if i.startswith("MT-") else rows)[i] = (where, cells)

# ---- citations: the quoted code must be on the cited lines at the pinned commit ----
used = {}   # file -> IDs
for i, (where, cells) in {**rows, **findings}.items():
    cell = cells[3] if i.startswith("F-") else cells[2]
    cites = CITE.findall(cell)
    if not cites:
        bad(f"{where} {i} cites no source (format: `path:line` `code on that line`)")
    if len(re.findall(r"`[^`]+:\d+(?:-\d+)?`", cell)) != len(cites):
        bad(f"{where} {i} has a citation without its quoted code")
    for path, a, b, code in cites:
        if path not in files:
            bad(f"{where} {i} cites {path}, which is not in the pinned commit")
            continue
        a, b = int(a), int(b or a)
        text = lines(path)
        if not 1 <= a <= b <= len(text) or b - a > 40:
            bad(f"{where} {i} cites {path}:{a}-{b}, but the range is invalid or over 40 lines")
        elif code not in "\n".join(text[a - 1:b]):
            bad(f"{where} {i} cites {path}:{a}{'-%d' % b if b > a else ''} but `{code}` is not there")
        used.setdefault(path, set()).add(i)

# ---- checks: every ID points at a test that exists or a manual step ----
auto, hand, bound_manual = set(), set(), set()


def resolve(where, i, cell):
    refs = CHECK.findall(cell)
    if not refs:
        bad(f"{where} {i} has no check")
    for path, name, mt in refs:
        if mt:
            bound_manual.add(mt)
            hand.add(i)
            if mt not in manual:
                bad(f"{where} {i} points at {mt}, which does not exist")
            continue
        f = ROOT / path
        if not f.is_file():
            bad(f"{where} {i} points at {path}, which does not exist")
            continue
        t = f.read_text(errors="replace")
        ok = re.search(r"\[(?:Fact|Theory)[^\n]*(?:\n\s*(?:\[|//)[^\n]*)*\n?[^\n]*\b" + name + r"\s*\(", t) if path.endswith(".cs") else re.search(r"\b" + name + r"\b", t)
        if not ok:
            bad(f"{where} {i} points at {path}::{name}, which is not a test there")
        auto.add(i)


for i, (where, cells) in rows.items():
    resolve(where, i, cells[3])
for i, (where, cells) in findings.items():
    resolve(where, i, cells[4])
for i, (where, cells) in manual.items():
    if len(cells[1]) < 15 or len(cells[2]) < 10:
        bad(f"{where} {i} needs real steps and a pass criterion")
    if i not in bound_manual:
        bad(f"{where} {i} is not used by any ID")

# ---- surfaces: read them from the code, so a new route without a spec ID fails here ----
def find(path, pattern, text=None):
    return re.findall(pattern, text if text is not None else "\n".join(lines(path)))


hub, ino, web, swift = "LampSync.cs", "firmware/lamp_hub/lamp_hub.ino", "web/index.html", "ios/App/ContentView.swift"
apply = "\n".join(lines(ino)).split("void apply(")[1].split("// ---------- JSON")[0]
surfaces = {
    "PC route": set(find("Remote/RemoteServer.cs", r'"(/api/[a-z/]+)"')) | {"/"},
    "Board route": set(find(ino, r'server\.on\("([^"]+)"')) | {"notFound"},
    "Board command key": set(find(ino, r'k == "(\w+)"', apply)),
    "Board config key": set(find(ino, r'server\.hasArg\("(\w+)"')) - {"k"},
    "Board UDP line": {"hello"},
    "USB serial line": {"scan", "info", "unlock", "wifi"},
    "IR command": {f"0x{int(v):02X}" for v in re.findall(r"= (\d+)", re.search(r"enum \{ BRIGHT_UP[^}]*", "\n".join(lines(ino))).group(0))} | {"HUES", "FX"},
    "Windows page": set(find(hub, r'"([^"]+)"', re.search(r"navNames = new\[\] \{[^}]*", "\n".join(lines(hub))).group(0))),
    "Tray item": set(find(hub, r'new ToolStripMenuItem\("([^"]+)"')),
    "Phone web page": set(find(web, r'class="page[^"]*" id="(p-\w+)"')) | {"lock"},
    "iPhone screen": set(find(swift, r'Tab\("(\w+)"')),
    "Widget": set(find("ios/Widget/LampWidget.swift", r"struct (\w+): (?:AppIntent|Widget) ")),
}
text_of = {i: " ".join(c[1:]) for i, (_, c) in rows.items()}
covered = {}
for kind, names in surfaces.items():
    if not names:
        bad(f"found no {kind} in the source: fix the pattern in check.py")
    for s in names:
        covered[kind, s] = sorted(i for i, t in text_of.items() if f"{kind} `{s}`" in t)
        if not covered[kind, s]:
            bad(f'{kind} `{s}` has no spec ID (write the words "{kind} `{s}`" in the Must cell of the row that covers it)')

# ---- files ----
for f in files:
    if f not in used and f not in skipped:
        bad(f"{f} has no spec ID and no out-of-scope reason")
    if f in used and f in skipped:
        bad(f"{f} is listed as out of scope but {sorted(used[f])[0]} cites it")

# ---- ranked list in README.md ----
for ref in set(re.findall(r"\bF-[A-Z]{3}-\d{2}\b", (SPEC / "README.md").read_text())):
    if ref not in findings:
        bad(f"README.md mentions {ref}, which does not exist")
ranked = re.findall(r"^\| (\d+) \| (.+?) \|(?: (\d+) \| (.+?) \|)?$", (SPEC / "README.md").read_text(), re.M)
held = {int(n): ids.split() for n, ids, count, _ in ranked if not count}
last = 10 ** 6
for n, gap, count, closes in ranked:
    if not count:
        continue
    ids = held.get(int(n), [])
    if len(set(ids)) != int(count) or any(i not in rows for i in ids):
        bad(f"README.md gap {n} says {count} IDs, but its list has {len(set(ids))} or names one that does not exist")
    if int(count) > last or len(held) > 10:
        bad(f"README.md gap {n} is out of order, or there are more than 10 gaps")
    last = int(count)
    proofs = " ".join(findings[f][1][4] for f in re.findall(r"F-[A-Z]{3}-\d{2}", gap) if f in findings)
    for t in re.findall(r"`(\w+)`", closes):
        if f"::{t}`" not in proofs:
            bad(f"README.md gap {n} is closed by {t}, which is not a test of its findings")
    for mt in re.findall(r"MT-[A-Z]{3}-\d{2}", closes):
        if mt not in manual:
            bad(f"README.md gap {n} names {mt}, which does not exist")
if not held or set(held) != {int(n) for n, _, count, _ in ranked if count}:
    bad("README.md needs a ranked gap table and the IDs behind each count")

both = auto & hand & set(rows)
counts = (f"{len(rows)} spec IDs: {len((auto - hand) & set(rows))} automated, {len(both)} automated and manual, {len((hand - auto) & set(rows))} manual only. "
          f"{len([i for i in auto & set(rows) if '(source check' in rows[i][1][1]])} of the automated ones only compare source text, marked (source check). "
          f"{len(findings)} findings. {len(manual)} manual steps. {len(files)} files: {len([f for f in files if f in used])} covered, {len(skipped)} out of scope. "
          f"{len(covered)} surfaces, {sum(1 for v in covered.values() if v)} covered.")
out = ["# Coverage", "", "Generated by `python3 docs/spec/check.py --write`. Do not edit.", "", counts, "", "## Files", "", "| File | Spec IDs |", "|---|---|"]
out += [f"| `{f}` | {', '.join(sorted(used[f])) if f in used else 'Out of scope: ' + skipped.get(f, 'MISSING')} |" for f in files]
out += ["", "## Surfaces", "", "| Kind | Surface | Spec IDs |", "|---|---|---|"]
out += [f"| {k} | `{s}` | {', '.join(v) or 'MISSING'} |" for (k, s), v in sorted(covered.items())]
text = "\n".join(out) + "\n"
target = SPEC / "coverage.md"
if "--write" in sys.argv:
    target.write_text(text)
elif not target.is_file() or target.read_text() != text:
    bad("coverage.md is out of date: run python3 docs/spec/check.py --write")

only = [a for a in sys.argv[1:] if a.endswith(".md")]   # a writer working on one document sees only its problems
if only:
    problems = [p for p in problems if p.split(":")[0] in only]
print("\n".join(problems))
print(counts)
sys.exit(1 if problems else 0)
