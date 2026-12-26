#!/usr/bin/env python3
"""Turn a line range into the character span Stryker.NET's mutate filter expects.

`File.cs{10..100}` counts characters, not lines, so a line range written there selects the first few hundred
characters and mutates nothing. Usage: stryker_span.py Services/X.cs 232-374   ->   **/Services/X.cs{12345..23456}
"""
import sys


def span(text, first, last):
    lines = [l + "\n" for l in text.split("\n")]
    lines[-1] = lines[-1][:-1]
    if not lines[-1]:
        lines.pop()
    if not 1 <= first <= last <= len(lines):
        raise SystemExit(f"stryker_span: lines {first}-{last} are not in a file of {len(lines)} lines")
    start = sum(len(l) for l in lines[: first - 1])
    return start, start + sum(len(l) for l in lines[first - 1 : last])


def main(path, lines):
    first, last = (int(n) for n in lines.split("-"))
    # utf-8-sig: Stryker's text has no byte order mark. newline="": keep the line endings it counts.
    with open(path, encoding="utf-8-sig", newline="") as f:
        text = f.read()
    if any(ord(c) > 0xFFFF for c in text):
        raise SystemExit("stryker_span: characters outside the BMP count twice in .NET; not supported")
    start, end = span(text, first, last)
    print("**/%s{%d..%d}" % (path, start, end))


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit(__doc__)
    main(sys.argv[1], sys.argv[2])
