#!/usr/bin/env python3
"""Cancel CI runs of merge-queue entries that no longer exist.

Usage: cancel-stale-queue-runs.py   (needs gh, GH_TOKEN and GITHUB_REPOSITORY)

GitHub tests each queue entry on a branch of its own, gh-readonly-queue/..., and deletes the
branch when the entry leaves the queue or the queue is rebuilt. The run on it goes on, and its
macOS leg waits for the same few runners as the entries that are still in the queue (#1293).

A run is cancelled only when its branch is known to be gone. Any doubt cancels nothing.
"""

import json
import os
import subprocess
import sys

QUEUE_PREFIX = "gh-readonly-queue/"


class BranchListUnusable(Exception):
    """The list of branches cannot show that a branch is gone."""


def stale_runs(runs, refs):
    """Return the unfinished queue runs in `runs` whose branch is not in `refs`.

    `refs` is every branch of the repository, as refs/heads/<name>. main always exists, so a list
    without it is empty or cut short for some other reason than an empty queue.
    """
    branches = {ref.removeprefix("refs/heads/") for ref in refs}
    if "main" not in branches:
        raise BranchListUnusable(f"main is not among the {len(branches)} branches listed")

    return [
        run
        for run in runs
        if run["event"] == "merge_group"
        and run["status"] != "completed"
        and (run["head_branch"] or "").startswith(QUEUE_PREFIX)
        and run["head_branch"] not in branches
    ]


def gh(*args):
    """Run `gh api`, and raise when it fails."""
    return subprocess.run(["gh", "api", *args], check=True, stdout=subprocess.PIPE, text=True).stdout


def main():
    repo = f"repos/{os.environ['GITHUB_REPOSITORY']}"

    # The runs first. A run's branch exists before the run does, so one that is missing from a
    # list of branches read later has been deleted. The other way round, an entry that joins the
    # queue between the two calls would look stale.
    runs = json.loads(gh(f"{repo}/actions/workflows/ci.yml/runs?event=merge_group&per_page=100"))
    refs = gh("--paginate", f"{repo}/git/matching-refs/heads/", "--jq", ".[].ref").splitlines()

    stale = stale_runs(runs["workflow_runs"], refs)
    print(f"{len(stale)} stale run(s)")
    for run in stale:
        print(f"Cancelling {run['id']} ({run['head_branch']})")
        try:
            gh("--method", "POST", f"{repo}/actions/runs/{run['id']}/cancel")
        except subprocess.CalledProcessError:
            # Most likely it has just finished. The others still have to go.
            print(f"::warning::Could not cancel run {run['id']}.")


if __name__ == "__main__":
    try:
        main()
    except (BranchListUnusable, subprocess.CalledProcessError, ValueError, KeyError) as error:
        sys.exit(f"::error::Cancelled nothing: {error}")
