# Triage

The standalone Triage flow turns a GitHub issue into confirmed requirements. It does not inspect the codebase, produce an implementation plan, or start another agent.

```mermaid
flowchart TD
    A["@bot /triage"] --> B["Triage agent reads issue and comments"]
    B --> C["Load clarify-requirements + grilling skills"]
    C --> D{"Unresolved decisions?"}
    D -->|Yes| E["request_clarification"]
    E --> F["Orchestrator publishes questions and parks Task"]
    F --> G["User answers and sends @bot /resume"]
    G --> H["New Run reads updated issue comments"]
    H --> D
    D -->|No| I["Ask user to confirm shared understanding"]
    I --> J["User confirms via /resume"]
    J --> K["submit_requirements"]
    K --> L["Orchestrator publishes requirements comment"]
    L --> M["report_completion"]
    M --> N(["Triage Task completed; no next flow is started"])
```

## Responsibilities

- Read the issue and its comments, including previous triage rounds.
- Use the `grilling` skill for the decision-tree interview and confirmation gate.
- Clarify user intent, business rules, expected behavior, scenarios, scope, and acceptance criteria.
- Publish the confirmed requirements as an issue comment through the Orchestrator.

## Boundaries

- No repository checkout or codebase inspection.
- No implementation feasibility analysis, architecture, technical design, or implementation plan.
- No labels, issue-state transitions, or automatic follow-up agent.
- Clarification rounds resume through `@bot /resume`; each round is a new Run of the same Task.
- The final requirements comment completes the standalone Triage Task.
