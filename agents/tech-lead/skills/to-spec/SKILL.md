---
name: to-spec
description: Turn the issue's requirements into an implementation spec the coder builds from, and submit it for publication as the issue comment.
---

# To-spec

Turn the requirements on the issue into an implementation spec and submit it with `submit_specs`.

- **Interviewing the user IS allowed.** A blocker you cannot resolve yourself — a contradiction
  in the requirements, a genuinely ambiguous, costly decision — goes through
  `request_clarification` (the flow parks; the answer arrives as a new Run). Resolve everything
  else conservatively and note the choices as assumptions in the spec. Do not ask to complete a
  checklist; ask only what the spec cannot survive without.
- **You never publish anything yourself.** There is no issue tracker write, no label, no
  comment: the Orchestrator publishes what you submit.

## Process

1. **Read the requirements context.** Use `issue_read` for the issue and its comments. A
   clarified requirements comment from a triage run MAY already be there — if present, it is
   the requirements source: treat it as confirmed input, do not restate it and do not
   re-interview its confirmed points; if absent, the issue body and its comments are the
   requirements source. Earlier rounds of this spec (if any) are comments too. Identify what
   the requirements leave open technically, and read everything else as given.

   The spec is the TECHNICAL document between the requirements and the code: the requirements
   own WHAT and FOR WHOM (problem, product behavior, user stories); the spec owns HOW
   (modules, interfaces, seams, architecture). Do not repeat requirements content in the
   spec — reference it instead.

2. **Explore the codebase.** The repository is checked out read-only at `/workspace` — explore
   it with built-in file read/search (never execute anything in it). Understand the current
   state of the code in the area the requirements touch. Use the project's domain glossary
   vocabulary (GLOSSARY.md, when present) throughout the spec, and respect any ADRs
   (docs/adr/) in that area. Use `web_search` when the codebase alone does not settle a
   technical question (framework behavior, library versions, error messages, best practices).

3. **Sketch the seams.** Where will this feature be built and tested? The codebase-design
   skills own this vocabulary: module, interface, seam, adapter, depth. Prefer existing seams
   to new ones; use the highest seam possible; the fewer seams across the codebase the better
   — the ideal number is one. If the seam choice is genuinely ambiguous AND a wrong choice is
   costly, take it to `request_clarification` with your recommendation; otherwise decide,
   and record the choice in the spec's Implementation Decisions.

4. **Write the spec** using the template below, then submit it with ONE `submit_specs(specs)`
   call — a complete Markdown document, no preamble outside the document. Then
   `report_completion`.

The submitted document uses these sections (the template block is illustrative — it is not
part of the output):

## Scope Recap

Two to four sentences, maximum: what is being built, what it builds upon, and where the full
requirements live ("the requirements comment on this issue is the confirmed requirements
source"). Nothing more — no problem statement, no product narrative, no user stories: the
requirements own those.

## Implementation Decisions

A list of implementation decisions that were made. This can include:

- The modules that will be built/modified (name them with the codebase-design vocabulary:
  what sits behind each seam, why that seam, why that depth)
- The interfaces of those modules that will be modified (the full interface: invariants,
  ordering constraints, error modes — not just type signatures)
- Technical clarifications from the developer
- Architectural decisions
- Schema changes
- API contracts
- Specific interactions

Do NOT include specific file paths or code snippets. They may end up being outdated very
quickly.

Exception: if a prototype produced a snippet that encodes a decision more precisely than prose
can (state machine, reducer, schema, type shape), inline it within the relevant decision and
note briefly that it came from a prototype. Trim to the decision-rich parts, not a working
demo, just the important bits.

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
(each with the conservative choice taken), and technical risks the coder should watch for.

## Further Notes

Anything else the coder needs: repo/branch state, delivery shape (slicing, order), existing
conventions to reuse. Keep it brief.

