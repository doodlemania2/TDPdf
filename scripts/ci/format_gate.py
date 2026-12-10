#!/usr/bin/env python3
"""Format ratchet for `dotnet format whitespace` (fleet quality standard, section 5).

The tree is not format-clean today, and reformatting 100 files in a CI-quality change would bury
real diffs and churn the upstream-sync merges. So the gate is a ratchet: the number of whitespace
findings may never rise above coverage/format-baseline.json, and the baseline only falls.

  format_gate.py <report-dir> <coverage/format-baseline.json> --exit-code N [--sdk VERSION] [--base-ref REF]
  format_gate.py --self-test

Comparison rule: the finding count is compared EXACTLY with the baseline (no tolerance). Over it fails; under it
passes with a note to lower the baseline. The count depends on the formatter in the SDK, so the baseline records the
SDK it was measured with. When the running SDK is in a different feature band (10.0.4xx vs 10.0.1xx) and the count
differs from the baseline, the failure message says the SDK band differs, so a formatter change is not mistaken for a
regression (and is never silently passed): re-measure with the CI SDK and lower or re-record the baseline in a real change.

`dotnet format --verify-no-changes` exit codes: 0 = clean (no report is written); 2 = findings, with a report. Any
other code, or a non-zero code without a report, means the formatter itself failed and the gate FAILS.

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


def band(v):
    """10.0.401 -> '10.0.4' (the SDK feature band); None when unparseable."""
    parts = (v or "").split(".")
    return ".".join(parts[:2] + [parts[2][:1]]) if len(parts) >= 3 and parts[2] else None


def check(found, baseline, base_baseline=None, sdk=None, baseline_sdk=None):
    errors, notes = [], []
    if found > baseline:
        msg = f"{found} whitespace findings, baseline is {baseline}. Format the lines you touched (`dotnet format whitespace <file>`)."
        if sdk and baseline_sdk and band(sdk) != band(baseline_sdk):
            msg += f" NOTE: the SDK feature band differs (running {sdk}, baseline measured with {baseline_sdk}); the formatter may have changed. Re-measure with this SDK before treating it as a regression."
        errors.append(msg)
    elif found < baseline:
        notes.append(f"{found} findings is under the baseline {baseline}; lower the baseline to {found} in your next real change.")
    if base_baseline is not None and baseline > base_baseline:
        errors.append(f"the baseline was raised from {base_baseline} to {baseline}; it only falls (needs Derek's explicit yes).")
    return errors, notes


def exit_verdict(code, found):
    """Return an error message when the formatter itself failed, else None."""
    if code == 0:
        return None
    if code == 2 and found is not None:
        return None
    return f"dotnet format exited {code}" + ("" if found is not None else " and wrote no report") + "; the formatter did not run properly"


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
    e = check(11, 10, sdk="10.0.301", baseline_sdk="10.0.401")[0]
    expect("a differing SDK band is named in the failure", len(e) == 1 and "feature band differs" in e[0])
    e = check(11, 10, sdk="10.0.402", baseline_sdk="10.0.401")[0]
    expect("the same SDK band adds no excuse", len(e) == 1 and "feature band" not in e[0])
    expect("band parses", band("10.0.401") == "10.0.4" and band("junk") is None)
    expect("exit 0 is clean", exit_verdict(0, None) is None)
    expect("exit 2 with a report is findings", exit_verdict(2, 5) is None)
    expect("exit 2 without a report fails", exit_verdict(2, None) is not None)
    expect("any other exit code fails", exit_verdict(1, 5) is not None)
    print("self-test:", "FAILED" if bad else "ok")
    return 1 if bad else 0


def main(argv):
    if len(argv) >= 2 and argv[1] == "--self-test":
        return self_test()
    if len(argv) < 3 or "--exit-code" not in argv:
        print(__doc__)
        return 2
    opt = lambda k: argv[argv.index(k) + 1] if k in argv else None
    code = int(opt("--exit-code"))
    found = count_findings(argv[1])
    bad = exit_verdict(code, found)
    if bad:
        print("::error::" + bad)
        return 1
    found = found or 0
    with open(argv[2], encoding="utf-8") as f:
        rec = json.load(f)
    baseline = rec["whitespace"]
    base_baseline = None
    ref = opt("--base-ref")
    if ref:
        try:
            out = subprocess.run(["git", "show", f"{ref}:{argv[2]}"], check=True, capture_output=True, text=True).stdout
            base_baseline = json.loads(out)["whitespace"]
        except (subprocess.CalledProcessError, ValueError, KeyError):
            print(f"(no baseline record at {ref}; skipping the only-falls check)")
    print(f"whitespace findings: {found} (baseline {baseline}, measured with SDK {rec.get('sdk')}; running SDK {opt('--sdk')})")
    errors, notes = check(found, baseline, base_baseline, opt("--sdk"), rec.get("sdk"))
    for n in notes:
        print("note: " + n)
    for e in errors:
        print("::error::" + e)
    return 1 if errors else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
