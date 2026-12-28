#!/usr/bin/env python3
"""Checks that the event model and its evidence agree with the tests.

Every rule (INV-...) that a slice document defines needs one row in model/evidence.md, and every test
named there as `Class.Method` has to exist. Whether the test proves the rule is for a reviewer.
"""

import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
RULE = r"INV-[A-Z]+-\d+"
TEST = re.compile(r"`(\w+Tests)\.(\w+)`")
METHOD = re.compile(r"\bpublic\s+(?:async\s+)?(?:void|Task|ValueTask)\s+(\w+)\s*\(")


def tests_in_source():
    """Returns the test names per class. A partial class has its tests in several files."""
    found = {}
    for path in ROOT.glob("src/*Tests/**/*.cs"):
        if {"bin", "obj"} & set(path.parts):
            continue
        text = path.read_text(encoding="utf-8-sig")
        classes = list(re.finditer(r"^public .*?\bclass (\w+)", text, re.MULTILINE))
        for index, match in enumerate(classes):
            end = classes[index + 1].start() if index + 1 < len(classes) else len(text)
            methods = METHOD.findall(text, match.end(), end)
            found.setdefault(match[1], set()).update(methods)
    return found


def main():
    problems = []

    defined = []
    for path in sorted(ROOT.glob("model/slices/*.md")):
        defined += re.findall(rf"^- ({RULE}) — ", path.read_text(encoding="utf-8"), re.MULTILINE)
    evidence = (ROOT / "model/evidence.md").read_text(encoding="utf-8")
    rows = re.findall(rf"^\| ({RULE}) \|", evidence, re.MULTILINE)

    problems += [f"{rule} is defined twice" for rule in sorted({r for r in defined if defined.count(r) > 1})]
    problems += [f"{rule} has two rows in evidence.md" for rule in sorted({r for r in rows if rows.count(r) > 1})]
    problems += [f"{rule} has no row in evidence.md" for rule in sorted(set(defined) - set(rows))]
    problems += [f"evidence.md has {rule}, which no slice defines" for rule in sorted(set(rows) - set(defined))]

    tests = tests_in_source()
    cited = set(TEST.findall(evidence))
    problems += [f"no test {name}.{test}" for name, test in sorted(cited) if test not in tests.get(name, ())]

    if not defined or not cited:
        problems.append("found no rules or no tests to check")
    for problem in problems:
        print(f"error: {problem}")
    if not problems:
        print(f"{len(defined)} rules and {len(cited)} tests are in place")
    return bool(problems)


if __name__ == "__main__":
    sys.exit(main())
