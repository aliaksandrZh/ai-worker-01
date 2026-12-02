```mermaid
flowchart TD
    A["Task created<br/><br/>Orchestrator admission"] --> S1

    subgraph TS["Tech Lead: Implementation Spec"]
        direction TD
        S1["Read requirements and explore the codebase<br/><br/>github_issue_read (issue + comments, triage result)<br/>built-in code read at /workspace<br/>web_search"]
        S1 --> S2["Design the seams and modules<br/><br/>codebase-design vocabulary:<br/>module · interface · seam · adapter · depth"]
        S2 --> Q{"Spec can be written?"}
        Q -->|Yes| S3["Write the spec and submit it<br/><br/>submit_specs · report_completion"]
    end

    Q -->|No — blocker| C1["Tech Lead → Orchestrator:<br/>request missing information<br/><br/>request_clarification"]
    C1 --> C2["Orchestrator → User:<br/>request clarification"]
    C2 --> W1["Waiting for Human"]
    W1 --> U1["User provides clarification"]
    U1 --> C3["@bot /resume command → Orchestrator:<br/>new Tech Lead Run (the pi session continues)"]
    C3 --> S1

    S3 --> PUB["Orchestrator: publishes the spec<br/>as a comment in the issue"]
    PUB --> DONE(["Done — no flow follows.<br/>The Coder follows the spec comment;<br/>the next step is a human command."])
```

> Every Tech Lead Run ends with `report_completion`. The flow is standalone and
> command-triggered (`@bot /to-spec`): nothing starts automatically — the Coder is launched
> by a human command and reads the published spec comment on the issue. The skill set the
> agent follows (to-spec + codebase-design, plus any baked technology skills) lives in the
> agent profile image (`agents/to-spec/skills/`).
