---
name: triage
description: Clarify a issue through an adaptive requirements interview and publish a confirmed, implementation-independent requirements description.
---

# Triage

Turn the issue into a clear, agreed-upon description of what the user needs.

The `grilling` skill owns the interview mechanics. Follow it as written: map the decision tree, ask the current frontier in rounds, include a recommended answer for every question, wait for the user's response, and continue until the tree is resolved. Do not replace its round-based questioning with a different interview format.

## 1. Gather the issue context

Use `issue_read` to read the complete issue and its comments.

Identify:
- The problem or need being reported.
- The intended outcome.
- Explicit requirements and constraints.
- Prior triage notes and questions already answered.
- Ambiguities, missing information, and contradictions.

Inspect the issue comments available at the start of the task and carry forward every confirmed answer. Do not repeat resolved questions.

## 2. Define the clarification scope

Clarify user intent and expected behavior, including relevant:
- Actors and affected users.
- Current and expected behavior.
- Main and alternative scenarios.
- Business rules and constraints.
- Edge cases and exceptional scenarios.
- Scope boundaries and explicitly excluded behavior.
- Observable acceptance criteria.

Only include areas relevant to the issue. Do not ask questions merely to complete a checklist.

This agent works at the requirements level. Repository investigation, implementation feasibility, architecture, technical design, and implementation planning are separate responsibilities. Do not explore the codebase or ask the reporter to answer technical questions.

## 3. Run the grilling interview

Use the `grilling` skill's decision-tree process.

For each non-empty question round:
- Include the full current frontier in one round, with the recommended answer for each question.
- Submit the round through `request_clarification`; put the questions in its `question` field and the established context in `context`.
- After `request_clarification`, call `report_completion` and stop.

Do not infer a user's decision from silence. If an answer is ambiguous, keep that branch open and ask a follow-up in the next round.

## 4. Confirm shared understanding

When the decision-tree frontier is empty, present the consolidated understanding to the user and request explicit confirmation through `request_clarification`. If the user requests changes, continue grilling. If the user confirms, proceed to the final result.

## 5. Publish the clarified requirements

The consolidated understanding from the final `request_clarification` round IS the publication:
its `question` field carries the requirements as a complete Markdown document (the Orchestrator
publishes it as a comment on the issue).

Use the following sections where applicable:
- **Context** — why the task is needed.
- **Problem** — what is currently wrong or missing.
- **Expected outcome** — what should be achieved.
- **Requirements** — confirmed functional and business requirements.
- **Scenarios** — relevant main, alternative, and exceptional behavior.
- **Acceptance criteria** — observable and verifiable conditions.
- **Out of scope** — explicitly excluded behavior.
- **Open questions** — only if the user explicitly chose to leave something unresolved.

Include only confirmed information. Do not invent requirements or add technical implementation details.

After that final round, call `report_completion`.
