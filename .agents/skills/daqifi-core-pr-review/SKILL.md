---
name: daqifi-core-pr-review
description: Review DAQiFi Core GitHub pull requests for ticket correctness, SDK and device behavior, regressions, unnecessary complexity, and test value. Use for PRs and follow-up revisions in daqifi/daqifi-core, including its MCP server, with inline Request Changes reviews when authorized.
---

# Review DAQiFi Core pull requests

Claude usually writes the changes. Codex independently reviews them. DAQiFi Nyquist is data acquisition hardware. `Daqifi.Core` is the cross-platform .NET SDK that owns device discovery, transport, protocol, acquisition, SD operations, and firmware updates. DAQiFi apps and other SDK consumers depend on these contracts. This repo also ships `Daqifi.Mcp`, a thin interface over Core; keep shared device behavior in Core. Read `CONTRIBUTING.md` and the relevant project instructions at the reviewed revision.

## Run a recurring review

- On each scheduled check, compare a compact GitHub snapshot with the last successful check. Include open drafts, head and base SHAs, integration status, labels, CI conclusions, review replies, linked issue changes, and new QA evidence on previously reviewed or merged work. A new comment or failed check can change the verdict at the same SHA. If nothing relevant changed, finish the pass quietly. Advance the checkpoint only after all required queries succeed.
- Keep one compact record per PR outside the checkout. Save the reviewed base and head, verdict, open thread links, reproduction command and expected result, CI, and pending field checks. Reuse existing query and publishing helpers across passes. Store full API responses and test logs locally. Return only changed records, test totals and relevant failure lines to the chat.
- Read the issue and full diff for each new or revised PR. On a revision, compare against the reviewed head to locate the changes. Reuse prior caller traces and base results when their inputs still match. Rerun each outstanding finding’s scenario on the new head and expand testing where the patch changes shared behavior. Follow up on the original thread. Revisit the verdict if QA evidence contradicts it, including after merge.

## Establish the expected behavior

- Read the PR, its linked GitHub issue and relevant clarifications, and any existing review threads. If there is no linked issue, use the stated goal, documented behavior, and existing contracts. If a linked issue is unavailable or an ambiguity changes the verdict, state the gap.
- Capture the base, head, and full PR diff. Review each changed file at that head, recovering truncated patches. Read the callers, public interfaces, protocol handlers, and tests needed to trace actual behavior. Keep the user's checkout intact.
- Start with the requirement, the behavior that must always hold, and the component that owns it. Trace the normal path and the relevant failure paths. Check whether the patch fixes the whole issue and preserves existing behavior outside its scope. Use targeted checks and CI from the reviewed revision. Choose the relevant Core or MCP test project and take supported frameworks and platforms from the project files and CI at that head. State which platform or hardware behavior you could verify; mocks do not establish real-device behavior.
- Reproduce the same user-visible scenario on base and head in an isolated checkout where feasible. Distinguish independent observations, author reports, CI and field evidence. Leave shared devices available to QA. For reconnect races, exercise public lifecycle calls on a second thread and check which connection receives commands and cleanup. When a failure needs a custom override, trace its callback in the supported SDK path before treating it as a blocker.

## Check the Core contracts that the change touches

- **SDK compatibility:** Trace public API changes through consumers and `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt`. Apply `docs/adr/0002-binary-compatibility-policy.md`: its exception for appending defaulted positional-record parameters does not cover unrelated removals or signature changes. Check the required API tracking, release notes, and explicit package-validation suppressions. For package validation, follow `CONTRIBUTING.md`; `dotnet pack --no-build` skips the validation targets.
- **Device and data correctness:** Use `docs/DEVICE_INTERFACES.md` and `docs/adr/0001-firmware-feature-gating.md` for the relevant contracts. Check board, firmware, and transport support before assuming a command exists or a write succeeded. Trace command/response ownership, partial reads, timeouts, and handoffs between streaming and queries when affected. For acquisition or export changes, follow channel identity, scaling, units, timestamps, ordering, and dropped or partial data through to the consumer.
- **Async ownership and cleanup:** Check cancellation, disconnect, reconnect, and disposal for leaked subscriptions, pending operations, competing readers, or late callbacks that update a new session. Preserve caller-owned streams and resources. Account for the SDK's synchronous facades and its `ConfigureAwait(false)` requirement when tracing waits and deadlocks.
- **MCP behavior:** Read `src/Daqifi.Mcp/README.md` when tools change. Check tool inputs, results, and read-only behavior against the Core operation actually called. Preserve an acquisition already owned by another caller, and enforce the documented capture limits. Keep protocol output on stdout and diagnostics on stderr.

## Challenge the design

- Prefer the smallest design that meets the requirements. Look for duplicated business rules, repeated cleanup, and wrappers or branches with no distinct job. Recommend reuse when the underlying rule is shared and would otherwise drift.
- Look for device, streaming, and logging state spread across flags, callbacks, commands, and async operations. Trace valid transitions on start, stop, cancel, failure, and reconnect where relevant. Request one owner and explicit states or transitions when the current design permits contradictory states or makes cleanup depend on event order. Use the simplest representation that enforces the rules.
- Ask what specific regression each new or changed test catches. For a bug fix, check whether the test would fail on the old behavior. Flag assertions that check setup, mock behavior, or incidental implementation details while missing the result that matters. Consolidate or remove duplicate cases that exercise the same behavior and add CI or maintenance cost. Request coverage when it closes a concrete regression gap or the repository requires it.
- Before raising a finding, establish a reachable trigger, the consequence, and a feasible fix. Check for existing guards and caller guarantees. Raise complexity and test findings when you can explain their practical cost and show a simpler solution.

## Submit the review

Write one short inline comment per root cause. After the finding title, put each of these bold labels on a separate line. Include all three in this order.

> **What** — If the device disconnects during a query, the pending read never completes.
>
> **Why** — The caller cannot finish cleanup or start a new query.
>
> **Recommendation** — Complete the pending read with the connection error when the transport closes.

Use ASD-STE100 writing rules and vocabulary where applicable. Use short sentences, active voice, one idea per sentence, and consistent technical names. [ASD-STE100](https://www.asd-ste100.org/assets/files/ASD-STE100_ISSUE9.pdf)

Use the maintainer's standing instruction to publish actionable findings when they ask for a DAQiFi Core PR review. Honor a request for a chat-only or draft review. Follow the repository's private disclosure process for genuine security vulnerabilities.

1. Check existing threads for duplicates. Recheck the PR head and revalidate findings if it moved. Anchor each finding to the smallest relevant span in the current diff.
2. Submit one GitHub **Request changes** review with the verified head SHA, a short summary, and inline comments for each actionable finding. Use a GitHub review tool that supports the event and inline comments, or submit a JSON payload with `gh api --method POST repos/OWNER/REPO/pulls/NUMBER/reviews --input FILE`. [GitHub review API](https://docs.github.com/en/rest/pulls/reviews#create-a-review-for-a-pull-request)
3. If GitHub blocks Request Changes for the authenticated PR author or due to permissions, submit a **Comment** review with the same inline findings if allowed. If GitHub cannot anchor a finding, include its file and line in the review body. If posting is unavailable, give the findings in chat. Verify the final review state and comments, and check for an existing submission before retrying an uncertain write.

## Hand off to the maintainer

When the review is complete and the current PR head has no outstanding actionable findings or verification gaps that prevent a conclusion, add the GitHub label `ready`. This applies to clean first reviews and follow-ups that verify the fixes. Honor chat-only and draft-review requests.

Confirm the live head immediately before any label change. Remove and verify removal of a stale `ready` label on a blocked or unreviewed revision. If the repository has no `ready` label, create it once with the description “Ready for maintainer review.” Then add it to the PR with the GitHub label tool or `gh pr edit PR_URL --add-label ready`. Verify that the label is present on the PR. If GitHub blocks creation or application of the label, report the error. [Create a label](https://cli.github.com/manual/gh_label_create) · [Add a PR label](https://cli.github.com/manual/gh_pr_edit)

Return a short summary with the review link and actual outcome, or report that there are no actionable findings. Include the `ready` label status and any verification gap that affects the conclusion. Leave implementation to the PR author unless the user asks for fixes.
