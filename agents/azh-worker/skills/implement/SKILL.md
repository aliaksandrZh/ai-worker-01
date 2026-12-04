---
name: implement
description: Implement the agreed spec test-first (TDD where practical), verify with typecheck and the repo's test suite, write the glossary/ADR updates the interview accumulated, commit and push the agent branch, and create the Pull Request via `gh`. Load when the spec is agreed (posted, and the approval decision arrived when the gate is on) and the code is not delivered yet.
---

# Implement

Deliver the spec: implementation, verification, the branch and the Pull Request. The
spec (the issue comment you posted via `gh`) is the contract; read it and the issue with
`gh` — carry forward every decision and assumption the spec recorded.

## 1. Domain-doc delta first

If the grilling interview accumulated glossary/ADR updates (they travel in your persisted
session — check the interview rounds in your session history), write them into the repo
NOW: `GLOSSARY.md` per `GLOSSARY-FORMAT.md`, decisions into `docs/adr/` per
`ADR-FORMAT.md` (the `domain-modeling` skill owns both formats and the three-tests bar for
an ADR). Respect the repo's existing glossary/ADR conventions. Nothing code-side yet —
these are the model changes the interview settled, and the code commits build on them.

## 2. Branch

Follow your system instructions: continue the branch the run input names; on the first
implementation round create `agent/<issue-number>-<short-slug>` from the default branch.

## 3. Implement test-first

The `tdd` skill owns the loop — red → green, one vertical slice at a time, one test → one
minimal implementation → repeat. Load it before writing tests. Its "pre-agreed seams" are
the spec's Testing Decisions: the spec fixed the seams (the `codebase-design` vocabulary —
load it when the seam placement needs its terms); no test is written at a seam the spec
did not agree. When the spec is silent on a seam, decide it conservatively and note the
choice in the PR description.

- A good test verifies behavior through a public interface, not implementation details
  (the `tdd` skill's bundled `tests.md` and `mocking.md` carry the reference examples).
- Typecheck before every commit; run the module's focused tests first, the full suite
  before finishing. Fix only failures your change introduced; a pre-existing failure you
  cannot attribute is a `report_blocker`, not a silent skip.

## 4. Review inside

Before finishing, review your own work — the `code-review` skill, adapted to the loop:
review the diff between the default branch (or the review round's base) and your HEAD
along both axes (Standards against the repo's documented conventions; Spec against the
published spec). The `codebase-design` skill's smell vocabulary flags design drift.
Run the review axes as parallel Pi sub-agents so neither pollutes the other's context;
aggregate their findings and fix what they surface — committing the fixes — before the
push. A finding you cannot resolve yourself is a `report_blocker` with the finding quoted.

## 5. Deliver

1. Commit everything — small, focused commits with concise messages; the domain-doc delta
   from step 1 is part of them.
2. Push: `git push -u origin HEAD` (push failures per your system instructions).
3. Post the Pull Request yourself via `gh`:
   `gh pr create --base <default-branch> --head <agent-branch> --title ... --body ...`
   — the full description of the Pull Request: what was implemented, test/build outcome,
   deviations from the spec, `Closes #<issue-number>`. A fix round (the run input names
   the PR): update the existing PR with `gh pr edit`, never open a second one. On
   "already exists" for a first round, find the existing PR for your branch and update it
   instead. The PR description is your content — post it with the create/edit call, then
   signal.
4. `report_pr_creation(prUrl)` — the URL of the PR you just created or updated, fired
   immediately after the successful post.
5. `report_completion` — the mandatory final call of every Run.

A blocker you cannot resolve independently (post the comment via `gh`, then
`report_blocker(commentUrl)`) or an environment problem (post the comment via `gh`, then
`report_env_issue(commentUrl)`) parks the work for the user — end the Run with
`report_completion` after the call.
