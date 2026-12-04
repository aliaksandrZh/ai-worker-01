---
name: to-spec
description: Explore the repo and turn the settled requirements into an implementation spec posted via `gh` as the issue comment. Load when the requirements are settled (the grilling interview closed or the issue needs no interview) and the spec is not written yet.
---

# To-spec

Turn the settled requirements into an implementation spec and post it as an issue comment
via `gh`. No second interview: the requirements interview (`grill-with-docs`, when one
happened) is closed — its confirmed answers are the requirements source. Only a blocker you
cannot resolve yourself — a contradiction the interview left standing, a genuinely
ambiguous, costly technical decision — goes back through `request_clarification`.

**Status labels are not yours.** There is no Status-label write: the control plane owns the
label vocabulary — every other GitHub write (comments, the PR) is yours via `gh`.

## Process

1. **Read the requirements context.** Use `gh` (`gh issue view`, `gh api`) for the issue
   and its comments. The issue body and its comments are the requirements source; the
   grilling rounds (if any) are comments too — carry every confirmed answer forward and do
   not re-interview its resolved points. Identify what the requirements leave open
   technically, and read everything else as given.

   The spec is the TECHNICAL document between the requirements and the code: the
   requirements own WHAT and FOR WHOM (problem, product behavior, user stories); the spec
   owns HOW (modules, interfaces, seams, architecture). Do not repeat requirements content
   in the spec — reference it instead.

2. **Explore the codebase.** The repository is checked out at `/workspace` — understand the
   current state of the code in the area the requirements touch. Use the project's domain
   glossary vocabulary (GLOSSARY.md, when present) throughout the spec, and respect any
   ADRs (docs/adr/) in that area. Do not execute anything in the checkout while exploring.

3. **Sketch the seams.** Where will this feature be built and tested? The `codebase-design`
   skill owns this vocabulary: module, interface, seam, adapter, depth. Load it when the
   seam choice needs the vocabulary. Prefer existing seams to new ones; use the highest
   seam possible; the fewer seams across the codebase the better — the ideal number is one.
   If the seam choice is genuinely ambiguous AND a wrong choice is costly, take it to
   `request_clarification` with your recommendation; otherwise decide, and record the
   choice in the spec's Implementation Decisions.

4. **Write the spec** using the template below, then post it as ONE issue comment via `gh`
   — a complete Markdown document, no preamble outside the document. Re-read your own
   earlier comments first (read before write; a retried Run must not post a duplicate
   spec).

5. **The spec-approval gate.** Read `require_spec_approval` from your profile manifest
   (`/opt/pi-agent/profile/agent.json`):
   - **true** — the spec asks the user for approval, so it ends with the reply
     instruction (`@bot /resume <your decision>`); then request the user's decision
     before implementing: `request_decision(commentUrl)` with the spec comment's URL —
     the spec comment itself carries the key decisions (the seam and interface choices a
     reviewer should confirm), then `report_completion`. The Run settles; the user's
     `/resume` reply starts the implementation Run.
   - **false** — continue directly into implementation in the same Run with the
     `implement` skill.

The posted document uses these sections (the template block is illustrative — it is not
part of the output):

## Scope Recap

Two to four sentences, maximum: what is being built, what it builds upon, and where the
full requirements live ("the issue and its clarification rounds are the requirements
source"). Nothing more — no problem statement, no product narrative, no user stories: the
requirements own those.

## Implementation Decisions

A list of implementation decisions that were made. This can include:

- The modules that will be built/modified (name them with the codebase-design vocabulary:
  what sits behind each seam, why that seam, why that depth)
- The interfaces of those modules that will be modified (the full interface: invariants,
  ordering constraints, error modes — not just type signatures)
- Technical clarifications from the user
- Architectural decisions
- Schema changes
- API contracts
- Specific interactions

Do NOT include specific file paths or code snippets. They may end up being outdated very
quickly.

Exception: if a prototype produced a snippet that encodes a decision more precisely than
prose can (state machine, reducer, schema, type shape), inline it within the relevant
decision and note briefly that it came from a prototype. Trim to the decision-rich parts,
not a working demo, just the important bits.

## Testing Decisions

A list of testing decisions that were made. Include:

- A description of what makes a good test (only test external behavior, not implementation
  details)
- Which modules will be tested (and through which seams)
- Prior art for the tests (i.e. similar types of tests in the codebase)

## Technical Out of Scope

Only the TECHNICAL boundaries this spec sets (approaches rejected, seams not introduced,
systems not touched) — one short list. Product-scope boundaries already live in the
requirements; do not copy them.

## Risks & Assumptions

Assumptions the spec made where the requirements or the codebase were silent or ambiguous
(each with the conservative choice taken), and technical risks the implementation should
watch for.

## Further Notes

Anything else the implementation needs: repo/branch state, delivery shape (slicing, order),
existing conventions to reuse. Keep it brief.
