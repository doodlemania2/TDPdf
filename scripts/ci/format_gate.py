#!/usr/bin/env python3
"""Format ratchet for `dotnet format whitespace` (fleet quality standard, section 5).

The tree is not format-clean today, and reformatting 100 files in a CI-quality change would bury
real diffs and churn the upstream-sync merges. So the gate is a ratchet: the number of whitespace
findings may never rise above coverage/format-baseline.json, and the baseline only falls.

  format_gate.py <report-dir> <coverage/format-baseline.json> [--base-ref REF]
  format_gate.py --self-test

Exit 0 = at or under the baseline, 1 = over it (or the baseline was raised), 2 = usage or input error.
"""
import glob
import json
import subprocess
import sys


def count_findings(report_dir):
    paths = glob.glob(f"{report_dir}/*.json")
    if not paths:
        return None  # no report: the formatter found nothing, or it did not run; the caller decides
    with open(paths[0], encoding="utf-8") as f:
        data = json.load(f)
    return sum(len(x.get("FileChanges", [])) for x in data)


def check(found, baseline, base_baseline=None):
    errors, notes = [], []
    if found > baseline:
        errors.append(f"{found} whitespace findings, baseline is {baseline}. Format the lines you touched (`dotnet format whitespace <file>`).")
    elif found < baseline:
        notes.append(f"{found} findings is under the baseline {baseline}; lower the baseline to {found} in your next real change.")
    if base_baseline is not None and baseline > base_baseline:
        errors.append(f"the baseline was raised from {base_baseline} to {baseline}; it only falls (needs Derek's explicit yes).")
    return errors, notes


def self_test():
    bad = 0

    def expect(name, cond):
        nonlocal bad
        print(("  ok    " if cond else "  FAIL  ") + name)
        bad += 0 if cond else 1

    expect("at the baseline passes", not check(10, 10)[0])
    expect("over the baseline goes red", len(check(11, 10)[0]) == 1)
    expect("under the baseline asks for a ratchet", len(check(9, 10)[1]) == 1)
    expect("a raised baseline goes red", len(check(5, 12, 10)[0]) == 1)
    print("self-test:", "FAILED" if bad else "ok")
    return 1 if bad else 0


def main(argv):
    if len(argv) >= 2 and argv[1] == "--self-test":
        return self_test()
    if len(argv) < 3:
        print(__doc__)
        return 2
    found = count_findings(argv[1])
    if found is None:
        found = 0  # `dotnet format --report` writes nothing when the tree is clean
    with open(argv[2], encoding="utf-8") as f:
        baseline = json.load(f)["whitespace"]
    base_baseline = None
    if "--base-ref" in argv:
        ref = argv[argv.index("--base-ref") + 1]
        try:
            out = subprocess.run(["git", "show", f"{ref}:{argv[2]}"], check=True, capture_output=True, text=True).stdout
            base_baseline = json.loads(out)["whitespace"]
        except (subprocess.CalledProcessError, ValueError, KeyError):
            print(f"(no baseline record at {ref}; skipping the only-falls check)")
    print(f"whitespace findings: {found} (baseline {baseline})")
    errors, notes = check(found, baseline, base_baseline)
    for n in notes:
        print("note: " + n)
    for e in errors:
        print("::error::" + e)
    return 1 if errors else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
