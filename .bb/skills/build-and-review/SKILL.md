---
name: build-and-review
description: "Implement a task in a BB Worktree, get independent review from a child thread in the same environment, fix confirmed defects in at most three rounds, then report."
---

# Build and review

Two contexts only: this thread implements, one child thread reviews.

## 1. Prepare

1. Read AGENTS.md and the task: free-form text, a GitHub Issue URL, or
   `#<n>` meaning issue `<n>` of the current repository; fetch issues
   read-only with `gh issue view <n>`.
2. Work in the task's BB Worktree and record `BASE_SHA=$(git rev-parse HEAD)`.
3. Do not touch production services or use credentials without permission.

## 2. Implement

Implement and test in this worktree per AGENTS.md, then commit only the
task's changes. `git diff "$BASE_SHA"` must contain the complete change set
before review.

## 3. Review

1. Spawn the reviewer in the same environment:
   `bb thread spawn --parent-self --environment "$BB_ENVIRONMENT_ID" --prompt-file -`
2. Default to this thread's model: omit `--model`; the child inherits the
   live parent's last-turn model (else the project default). If the user named
   a provider or model, pass `--provider`/`--model` unchanged without asking
   again.
3. Prefer a read-only session mode when offered (OpenCode:
   `--option mode=plan`); BB has no read-only permission mode, so otherwise
   require read-only behavior in the prompt.
4. Pass the original task requirements and constraints: no external actions,
   production changes, or credentials without explicit user authorization.
   Include the baseline SHA; require review of the full `git diff` from it,
   AGENTS.md compliance, only non-destructive checks, and findings by severity
   with file:line and evidence. Separate defects from suggestions.
5. `bb thread wait <reviewer-id> --timeout 2h`; read `bb thread output`.
6. Fix confirmed defects, rerun affected tests, and commit; escalate disputed or
   substantial findings to the user; decide ordinary matters yourself. If none
   were confirmed, end the review early.
7. Otherwise run further rounds in the same reviewer thread with
   `bb thread tell <reviewer-id> --message-file -`, only after fixes; each
   reviews the full diff against all findings. Stop after three rounds and
   report unresolved findings.

## 4. Report

Summarize task/source, branch and commits, tests and skips, reviewer model and
rounds, findings and unresolved issues, and decisions needed. Push, merge,
deploy, issue edits, and other external actions require explicit authorization;
keep review discussion out of GitHub.
