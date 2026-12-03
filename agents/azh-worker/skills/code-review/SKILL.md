---
name: code-review
description: Two-axis review of a diff — Standards (does the code follow the repo's documented coding standards?) and Spec (does the code implement the published spec?). Both axes run as parallel sub-agents and the reports come back side by side. Load before finishing an implementation round, to review your own work before the push.
---

# Code review

Two-axis review of the diff between the delivery's base and your HEAD:

- **Standards**: does the code conform to this repo's documented coding standards?
- **Spec**: does the code faithfully implement the published spec?

Both axes run as **parallel sub-agents** so they don't pollute each other's context, then
aggregate their findings and fix what they surface before the push. Start every sub-agent
with a fresh context window.

## Process

### 1. Pin the diff

`git diff <base>...HEAD` (three-dot, so the comparison is against the merge-base), where
`<base>` is the default branch on a first round — or the review round's base for a fix
round. Note the commit list with `git log <base>..HEAD --oneline`. Confirm the diff is
non-empty; an empty diff is nothing to review.

### 2. Identify the spec source

The published spec: read the issue and its comments with `issue_read` — the spec is the
Orchestrator-published comment (`submit_specs` payload). No spec comment and no
spec-carrying round in the session → the issue body and its clarification rounds are the
requirements source; note in the report that the review ran against requirements, not a
spec.

### 3. Identify the standards sources

Search the repo for every file that documents how code should be written. When
`CODING_STANDARDS.md` or `CONTRIBUTING.md` exists, it must be on the list. On top of
whatever the repo documents, the Standards axis always carries the **smell baseline**
below: a fixed set of Fowler code smells (_Refactoring_, ch.3) that applies even when a
repo documents nothing. Two rules bind it:

- **The repo overrides.** A documented repo standard always wins; where it endorses
  something the baseline would flag, suppress the smell.
- **Always a judgement call.** Each smell is a labelled heuristic ("possible Feature
  Envy"), never a hard violation. Like any standard here, skip anything tooling already
  enforces.

Each smell reads *what it is* → *how to fix*; match it against the diff:

- **Mysterious Name**: a function, variable, or type whose name doesn't reveal what it
  does or holds. → rename it; if no honest name comes, the design's murky.
- **Duplicated Code**: the same logic shape appears in more than one hunk or file in the
  change. → extract the shared shape, call it from both.
- **Feature Envy**: a method that reaches into another object's data more than its own.
  → move the method onto the data it envies.
- **Data Clumps**: the same few fields or params keep travelling together (a type wanting
  to be born). → bundle them into one type, pass that.
- **Primitive Obsession**: a primitive or string standing in for a domain concept that
  deserves its own type. → give the concept its own small type.
- **Repeated Switches**: the same `switch`/`if`-cascade on the same type recurs across the
  change. → replace with polymorphism, or one map both sites share.
- **Shotgun Surgery**: one logical change forces scattered edits across many files in the
  diff. → gather what changes together into one module.
- **Divergent Change**: one file or module is edited for several unrelated reasons. →
  split so each module changes for one reason.
- **Speculative Generality**: abstraction, parameters, or hooks added for needs the spec
  doesn't have. → delete it; inline back until a real need shows.
- **Message Chains**: long `a.b().c().d()` navigation the caller shouldn't depend on. →
  hide the walk behind a method on the first object.
- **Middle Man**: a class or function that mostly just delegates onward. → cut it, call
  the real target direct.
- **Refused Bequest**: a subclass or implementer that ignores or overrides most of what it
  inherits. → drop the inheritance, use composition.

### 4. Spawn both sub-agents in parallel

Issue both sub-agent calls together, in the foreground, and aggregate the reports they
return.

**Standards sub-agent prompt** should include:

- The full diff command and commit list.
- The list of standards-source files you found in step 3, **plus the smell baseline from
  step 3** pasted in full (the sub-agent has no other access to it).
- The brief: "Report, per file/hunk where relevant, (a) every place the diff violates a
  documented standard: cite the standard (file + the rule); and (b) any baseline smell you
  spot: name it and quote the hunk. Distinguish hard violations from judgement calls:
  documented-standard breaches can be hard, but baseline smells are always judgement
  calls, and a documented repo standard overrides the baseline. Skip anything tooling
  enforces. Under 400 words."

**Spec sub-agent prompt** should include:

- The diff command and commit list.
- The spec (and, when the review runs against requirements, those instead).
- The brief: "Report: (a) requirements the spec asked for that are missing or partial; (b)
  behaviour in the diff that wasn't asked for (scope creep); (c) requirements that look
  implemented but where the implementation looks wrong. Quote the spec line for each
  finding. Under 400 words."

### 5. Aggregate and fix

Present the two reports under `## Standards` and `## Spec` headings (verbatim or lightly
cleaned — they travel into your session, not to a user), then fix what they surface:
every fix is a commit. Re-run the affected tests after the fixes. A finding you cannot
resolve yourself is a `report_blocker` with the finding quoted — never a silent skip.

End with a one-line summary: total findings per axis, and the worst issue _within each
axis_ (if any). Don't pick a single winner across axes: that's the reranking the
separation exists to prevent.

## Why two axes

A change can pass one axis and fail the other:

- Code that follows every standard but implements the wrong thing → **Standards pass,
  Spec fail.**
- Code that does exactly the spec asked but breaks the project's conventions → **Spec
  pass, Standards fail.**

Reporting them separately stops one axis from masking the other.
