"""Compares a night with the nights before it, and writes the short result.

A night is a dict that goes to a JSON file as it is:
  date, commits {core, app}, checks {key: check}, notes [text], boards {name: text}
A check is {status, message, metrics [{name, value, unit, slack, higher_is_better}], builds {name: commit}, cause}.
Its key is "board / link / check". A night that found the boards in use has `busy`, the reason, and no checks. Its status is pass, flaky (failed once, then passed), fail or skip.
"""
from __future__ import annotations

from statistics import median

NIGHTS_TO_COMPARE = 7
SLOWER_BY = 1.25
ABOUT_THE_NIGHT = ("the night itself", "the nightly script")


def earlier_value(nights: list[dict], key: str, metric: str) -> float | None:
    """What is usual: the median of the last nights, newest first, so that one odd night does not count."""
    values = [
        m["value"]
        for night in nights
        for m in night["checks"].get(key, {}).get("metrics", [])
        if m["name"] == metric and night["checks"][key]["status"] in ("pass", "flaky")
    ]
    return median(values[:NIGHTS_TO_COMPARE]) if values else None


def is_worse(metric: dict, usual: float | None) -> bool:
    if usual is None:
        return False
    value = metric["value"]
    if metric["higher_is_better"]:
        return value * SLOWER_BY < usual and usual - value > metric["slack"]
    return value > usual * SLOWER_BY and value - usual > metric["slack"]


def worse_metrics(check: dict, nights: list[dict], key: str) -> list[tuple[dict, float]]:
    found = []
    for metric in check["metrics"]:
        usual = earlier_value(nights, key, metric["name"])
        if is_worse(metric, usual):
            found.append((metric, usual))
    return found


def better_of(first: dict, second: dict) -> dict:
    """Each number the better one of two runs: a busy computer makes a run slower, and nothing makes it faster."""
    others = {m["name"]: m for m in second["metrics"]}
    metrics = []
    for m in first["metrics"]:
        other = others.get(m["name"], m)
        best = max if m["higher_is_better"] else min
        metrics.append({**m, "value": best(m["value"], other["value"])})
    return {**first, "metrics": metrics}


def failing_since(nights: list[dict], key: str) -> str | None:
    """The date of the first night of the failure that the last night had, or None if it had none."""
    since = None
    for night in nights:
        check = night["checks"].get(key)
        if check is None or check["status"] == "skip":
            continue  # a night without this check says nothing
        if check["status"] != "fail":
            break
        since = night["date"]
    return since


def _shorter(keys: list[str]) -> list[str]:
    """One line for each board and link that has many entries: a board that was left out would hide the rest."""
    groups: dict[str, list[str]] = {}
    for key in keys:
        groups.setdefault(key.rpartition(" / ")[0], []).append(key)
    return [line for group, found in groups.items() for line in (found if len(found) <= 3 else [f"{group}: {len(found)} checks"])]


def _plural(count: int, one: str, more: str) -> str:
    return f"{count} {one if count == 1 else more}"


def summary(night: dict, nights: list[dict]) -> str:
    """The short result, in Markdown. `nights` are the earlier ones, newest first."""
    if "busy" in night:
        return f"**Night of {night['date']}: nothing was tested, because the boards are in use**\n\n- {night['busy']}\n"
    checks = night["checks"]
    last = nights[0]["checks"] if nights else {}
    new, still, slower, fixed, flaky, gone = [], [], [], [], [], []
    for key, check in checks.items():
        since = failing_since(nights, key)
        cause = f" {check['cause']}" if check.get("cause") else ""
        if check["status"] == "fail":
            (still if since else new).append(f"{key}: {check['message']}." + (f" Since {since}." if since else "") + cause)
            continue
        if check["status"] == "skip":
            continue
        if since:
            fixed.append(f"{key}")
        if check["status"] == "flaky":
            flaky.append(f"{key}: failed once, then passed. {check['message']}.")
        for metric, usual in worse_metrics(check, nights, key):
            slower.append(f"{key}, {metric['name']}: {metric['value']:.0f} {metric['unit']}, usually {usual:.0f}.{cause}")
    for key, before in last.items():
        if key not in ABOUT_THE_NIGHT and before["status"] != "skip" and checks.get(key, {"status": "skip"})["status"] == "skip":
            gone.append(key)

    passed = sum(c["status"] in ("pass", "flaky") for c in checks.values())
    parts = [_plural(len(new), "new failure", "new failures")] if new else []
    parts += [f"{len(still)} still failing"] if still else []
    parts += [f"{len(slower)} slower"] if slower else []
    parts += [f"{passed} passed"]
    lines = [f"**Night of {night['date']}: {', '.join(parts)}**", ""]
    for name, commit in night["commits"].items():
        before = nights[0]["commits"].get(name) if nights else None
        lines.append(f"- {name} {commit[:8]}" + ("" if before is None else ", no change" if before == commit else f", last night {before[:8]}"))
    for title, entries in (
        ("New failures", new), ("Still failing", still), ("Slower", slower), ("Works again", fixed),
        ("Passed at the second try", flaky), ("Ran last night, but not tonight", _shorter(gone)), ("Notes", night["notes"]),
    ):
        if entries:
            lines += ["", f"{title}:"] + [f"- {e}" for e in entries]
    if night["boards"]:
        lines += ["", "Boards now: " + "; ".join(f"{name} {state}" for name, state in night["boards"].items()) + "."]
    return "\n".join(lines) + "\n"
