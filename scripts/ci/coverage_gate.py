#!/usr/bin/env python3
"""Coverage gates for the PdfCore harness (fleet quality standard, section 2).

  floors   <cobertura.xml> <coverage/floors.json> [--base-ref REF]
      Fails when line, branch or method coverage is under its recorded floor, or (with --base-ref)
      when a floor in floors.json is lower than the one recorded at REF (floors only rise).
      Prints a note when the measured value beats floor + 2, so the record can be ratcheted.

  changed  <cobertura.xml> <base-sha> [--head HEAD] [--line-min 85] [--branch-min 80]
      Lines added or changed between base-sha and head, in files the harness measures, need
      85% line and 80% branch coverage. Renames count as changes. A modified Services/Diagnostics/Models file the
      harness does not compile in (WPF windows and the like) cannot be measured here and is listed, not failed.
      A NEW such file FAILS unless it is listed in coverage/unmeasured-allow.txt (--allow FILE): new logic must
      be testable by the harness or be named as an exception, with a reason, in a reviewed change.

  --self-test
      Proves each gate goes red (a gate that cannot fail is not a gate).

Standard library only. Exit 0 = pass, 1 = gate failed, 2 = usage or input error.
"""
import json
import re
import subprocess
import sys
import xml.etree.ElementTree as ET

METRICS = ("line", "branch", "method")


def parse_cobertura(path):
    """Return (totals, files) where files maps path -> {line: (hits, covered_branches, valid_branches)}."""
    root = ET.parse(path).getroot()
    lines_valid = int(root.get("lines-valid", 0))
    lines_cov = int(root.get("lines-covered", 0))
    br_valid = int(root.get("branches-valid", 0))
    br_cov = int(root.get("branches-covered", 0))
    files = {}
    methods = methods_hit = 0
    for cls in root.iter("class"):
        fn = cls.get("filename", "").replace("\\", "/")
        per = files.setdefault(fn, {})
        for m in cls.iter("method"):
            methods += 1
            if any(int(x.get("hits", 0)) > 0 for x in m.iter("line")):
                methods_hit += 1
        for ln in cls.iter("line"):
            n = int(ln.get("number"))
            hits = int(ln.get("hits", 0))
            cov = valid = 0
            if ln.get("branch") == "True":
                m = re.search(r"\((\d+)/(\d+)\)", ln.get("condition-coverage", ""))
                if m:
                    cov, valid = int(m.group(1)), int(m.group(2))
            old = per.get(n, (0, 0, 0))
            # A line can appear under several classes (lambdas, generics): keep the best hit and branch result.
            per[n] = (max(old[0], hits), max(old[1], cov), max(old[2], valid))
    pct = lambda a, b: 100.0 * a / b if b else 100.0
    totals = {"line": pct(lines_cov, lines_valid), "branch": pct(br_cov, br_valid), "method": pct(methods_hit, methods)}
    return totals, files


def check_floors(totals, floors, base_floors=None):
    """Return (errors, notes)."""
    errors, notes = [], []
    rec = floors.get("floors", {})
    for k in METRICS:
        if k not in rec:
            errors.append(f"floors.json has no '{k}' floor")
            continue
        if totals[k] < rec[k]:
            errors.append(f"{k} coverage {totals[k]:.2f}% is under its floor {rec[k]}%")
        elif totals[k] - 2 >= rec[k] + 1:
            notes.append(f"{k} coverage {totals[k]:.2f}% beats its floor {rec[k]}%; the record can rise to {int(totals[k]) - 2}")
    if base_floors is not None:
        for k, v in base_floors.get("floors", {}).items():
            if rec.get(k, 0) < v:
                errors.append(f"floor '{k}' was lowered from {v} to {rec.get(k)}; floors only rise (needs Derek's explicit yes)")
    return errors, notes


def added_lines(diff_text):
    """Parse `git diff -U0` output into {path: set(line numbers added or changed)}."""
    out, cur = {}, None
    for row in diff_text.splitlines():
        if row.startswith("+++ "):
            p = row[4:].strip()
            cur = p[2:] if p.startswith("b/") else None
            if cur is not None:
                out.setdefault(cur, set())
        elif row.startswith("@@") and cur is not None:
            m = re.match(r"@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@", row)
            if m:
                start, count = int(m.group(1)), int(m.group(2) if m.group(2) is not None else 1)
                out[cur].update(range(start, start + count))
    return out


def check_changed(files, added, line_min=85.0, branch_min=80.0, new_files=frozenset(), allow=frozenset()):
    """Return (errors, notes, summary)."""
    errors, notes = [], []
    lc = lv = bc = bv = 0
    unmeasured = []
    for path, nums in sorted(added.items()):
        if not path.endswith(".cs") or path.startswith(("tests/", "third_party/", "build/")):
            continue
        per = files.get(path)
        if per is None:
            if path.startswith(("Services/", "Diagnostics/", "Models/")) or "/" not in path:
                unmeasured.append(path)
            continue
        for n in nums:
            if n in per:
                hits, c, v = per[n]
                lv += 1
                lc += 1 if hits > 0 else 0
                bc += c
                bv += v
    for path in unmeasured:
        if path in new_files and path not in allow and path.startswith(("Services/", "Diagnostics/", "Models/")):
            errors.append(f"new file {path} is not compiled into the PdfCore harness, so its lines have no coverage; add it to tests/PdfCore/PdfCore.Tests.csproj with tests, or list it in coverage/unmeasured-allow.txt with a reason")
    if unmeasured:
        notes.append(f"{len(unmeasured)} changed file(s) are not compiled into the harness, so not measurable here: " + ", ".join(unmeasured[:12]) + (" ..." if len(unmeasured) > 12 else ""))
    lp = 100.0 * lc / lv if lv else 100.0
    bp = 100.0 * bc / bv if bv else 100.0
    if lp < line_min:
        errors.append(f"changed-line coverage {lp:.1f}% ({lc}/{lv}) is under {line_min}%")
    if bp < branch_min:
        errors.append(f"changed-branch coverage {bp:.1f}% ({bc}/{bv}) is under {branch_min}%")
    return errors, notes, f"changed lines: {lc}/{lv} covered ({lp:.1f}%), branches {bc}/{bv} ({bp:.1f}%)"


def read_allow(lines):
    out = set()
    for ln in lines:
        ln = ln.split("#", 1)[0].strip()
        if ln:
            out.add(ln)
    return out


def git(*args):
    return subprocess.run(["git", *args], check=True, capture_output=True, text=True).stdout


def self_test():
    fails = 0

    def expect(name, cond):
        nonlocal fails
        print(("  ok    " if cond else "  FAIL  ") + name)
        fails += 0 if cond else 1

    floors = {"floors": {"line": 86, "branch": 73, "method": 90}}
    e, _ = check_floors({"line": 88.3, "branch": 75.7, "method": 92.7}, floors)
    expect("floors pass at the measured values", not e)
    e, _ = check_floors({"line": 85.9, "branch": 75.7, "method": 92.7}, floors)
    expect("floors go red when line coverage drops under the floor", len(e) == 1)
    e, _ = check_floors({"line": 99, "branch": 99, "method": 99}, {"floors": {"line": 86}})
    expect("floors go red when a metric has no recorded floor", len(e) == 2)
    e, _ = check_floors({"line": 88.3, "branch": 75.7, "method": 92.7}, {"floors": {"line": 80, "branch": 73, "method": 90}}, floors)
    expect("floors go red when a recorded floor was lowered", len(e) == 1)
    _, n = check_floors({"line": 95, "branch": 75.7, "method": 92.7}, floors)
    expect("ratchet note appears when the measured value beats the floor", len(n) == 1)

    diff = "+++ b/Services/A.cs\n@@ -1,0 +10,3 @@\n+x\n+y\n+z\n+++ b/Services/B.cs\n@@ -5 +7 @@\n+q\n+++ /dev/null\n"
    a = added_lines(diff)
    expect("diff parser reads ranges and single lines", a == {"Services/A.cs": {10, 11, 12}, "Services/B.cs": {7}})
    files = {"Services/A.cs": {10: (1, 0, 0), 11: (0, 0, 0), 12: (0, 0, 0)}}
    e, _, _ = check_changed(files, {"Services/A.cs": {10, 11, 12}})
    expect("changed-line gate goes red at 33% line coverage", len(e) == 1)
    e, _, _ = check_changed(files, {"Services/A.cs": {10}})
    expect("changed-line gate passes at 100%", not e)
    files = {"Services/A.cs": {10: (1, 1, 4)}}
    e, _, _ = check_changed(files, {"Services/A.cs": {10}})
    expect("changed-branch gate goes red at 25% branch coverage", len(e) == 1)
    e, n, _ = check_changed({}, {"Services/New.cs": {1, 2}, "tests/PdfCore/T.cs": {1}})
    expect("a Services file the harness does not compile is reported, not failed", not e and len(n) == 1)
    e, _, _ = check_changed({}, {"Services/New.cs": {1}}, new_files={"Services/New.cs"})
    expect("a NEW unmeasured Services file goes red", len(e) == 1)
    e, _, _ = check_changed({}, {"Services/New.cs": {1}}, new_files={"Services/New.cs"}, allow={"Services/New.cs"})
    expect("a NEW unmeasured file passes when allowlisted", not e)
    e, _, _ = check_changed({}, {"Services/Old.cs": {1}}, new_files=set())
    expect("a MODIFIED unmeasured file stays a note", not e)
    expect("allowlist parser skips comments and blanks", read_allow(["# c", "", "Services/A.cs  # why", "  Services/B.cs"]) == {"Services/A.cs", "Services/B.cs"})
    e, _, s = check_changed(files, {"README.md": {1}})
    expect("a change with no measurable lines passes", not e and "0/0" in s)
    print("self-test:", "FAILED" if fails else "ok")
    return 1 if fails else 0


def main(argv):
    if len(argv) >= 2 and argv[1] == "--self-test":
        return self_test()
    if len(argv) < 4 or argv[1] not in ("floors", "changed"):
        print(__doc__)
        return 2
    totals, files = parse_cobertura(argv[2])
    if not files or not any(files.values()):
        print("::error::The coverage report measured no files; a run that measured nothing proves nothing.")
        return 1
    opts = argv[4:]
    if argv[1] == "floors":
        with open(argv[3], encoding="utf-8") as f:
            floors = json.load(f)
        base = None
        if "--base-ref" in opts:
            ref = opts[opts.index("--base-ref") + 1]
            try:
                base = json.loads(git("show", f"{ref}:{argv[3]}"))
            except (subprocess.CalledProcessError, json.JSONDecodeError):
                print(f"(no floors record at {ref}; skipping the only-rises check)")
        print("measured: " + ", ".join(f"{k} {totals[k]:.2f}%" for k in METRICS))
        errors, notes = check_floors(totals, floors, base)
    else:
        head = opts[opts.index("--head") + 1] if "--head" in opts else "HEAD"
        lmin = float(opts[opts.index("--line-min") + 1]) if "--line-min" in opts else 85.0
        bmin = float(opts[opts.index("--branch-min") + 1]) if "--branch-min" in opts else 80.0
        base = argv[3]
        if re.fullmatch(r"0+", base):
            print("New branch or forced push: no base to diff against, changed-line gate skipped.")
            return 0
        try:
            diff = git("diff", "-U0", "--no-color", "--diff-filter=AMR", f"{base}", head, "--", "*.cs")
            status = git("diff", "--name-status", "--diff-filter=AMR", f"{base}", head, "--", "*.cs")
        except subprocess.CalledProcessError as e:
            print(f"::error::cannot diff {base}..{head}: {e.stderr.strip()}")
            return 2
        new_files = {ln.split("\t", 1)[1] for ln in status.splitlines() if ln.startswith("A\t")}
        allow_path = opts[opts.index("--allow") + 1] if "--allow" in opts else "coverage/unmeasured-allow.txt"
        try:
            with open(allow_path, encoding="utf-8") as f:
                allow = read_allow(f.read().splitlines())
        except FileNotFoundError:
            allow = set()
        errors, notes, summary = check_changed(files, added_lines(diff), lmin, bmin, new_files, allow)
        print(summary)
    for n in notes:
        print("note: " + n)
    for e in errors:
        print("::error::" + e)
    return 1 if errors else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
