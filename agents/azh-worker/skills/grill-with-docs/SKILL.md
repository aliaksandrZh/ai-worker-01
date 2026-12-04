---
name: grill-with-docs
description: Requirements interview for the current issue — a grilling-style decision-tree interview conducted through request_clarification rounds, applying the domain-modeling discipline so glossary/ADR updates land in the repo. Load when the issue's requirements are unsettled (contradictions, ambiguities, open decisions) and the spec cannot be written yet.
---

# Grill with docs

Turn the issue into a settled, shared understanding of what the user needs — and sharpen the
repo's domain model while you are at it. The interview is grilling (the `grilling` skill owns
the mechanics); the language discipline is domain-modeling (the `domain-modeling` skill owns
the vocabulary and the file formats). Load both before interviewing.

The loop's constraint shapes everything: you and the user are never online at the same time.
A round travels through `request_clarification`; the reply arrives as the next Run's
`/resume` text; your session persists between Runs, so the design tree, the frontier and
every resolved decision survive.

## The interview

1. **Read the issue and its comments with `gh`** (`gh issue view`, `gh api`). Carry
   forward every confirmed answer from earlier rounds; do not repeat resolved questions.
   Identify the problem, the intended outcome, the constraints, and everything the issue
   leaves open.
2. **Map the design tree** and ask the frontier in rounds, exactly as the `grilling` skill
   prescribes: every question whose prerequisites are settled goes into ONE round — re-read
   your own earlier comments first (read before write; a retried Run must not duplicate a
   round), then post the questions as an issue comment via `gh` and call
   `request_clarification` with the posted comment's URL. Number the questions and give
   your recommended answer for each; word them so "yes" accepts the recommendation; end
   the comment with the reply instruction (`@bot /resume <your answer>`).
3. **Find facts yourself.** Repository questions are yours: read the code at `/workspace`
   (read-only during the interview) before asking the user anything you could look up. The
   decisions are the user's: do not infer a decision from silence; an ambiguous answer keeps
   that branch open for the next round.
4. **End the round.** After a successful post and `request_clarification`, call
   `report_completion`. The Run settles; the user's `/resume` reply starts the next Run —
   continue the interview from where the tree stands.

The interview is done when the frontier is empty: every branch visited, nothing silently
assumed. Do not start the spec in the same Run that closes the interview — report
`report_progress("writing-spec")` and let the next Run (or the remainder of this one,
budget permitting) write the spec with the `to-spec` skill.

## The domain-modeling discipline

Apply it actively while interviewing, per the `domain-modeling` skill: challenge terms that
conflict with the repo's `GLOSSARY.md`, sharpen fuzzy language into canonical terms,
stress-test boundaries with concrete scenarios, and cross-check what the user says against
what the code does.

**Recording the updates.** The interview Runs have no agent branch and nothing is pushed
from them — a glossary or ADR edit made now would be lost with the Run's workspace. So:

- Keep the delta in your session as you go: every resolved term (its canonical form and
  definition) and every decision that merits an ADR (hard to reverse, surprising without
  context, a real trade-off — the `domain-modeling` skill's three tests).
- The delta travels to the implementation Run through the persisted session. The
  `implement` skill owns writing it: `GLOSSARY.md` and `docs/adr/` updates are committed
  there, before the code they describe.

Glossary and ADR formats are in the `domain-modeling` skill's bundled files
(`GLOSSARY-FORMAT.md`, `ADR-FORMAT.md`). Follow the target repo's existing `GLOSSARY.md`
and `docs/adr/` conventions when it has them.
