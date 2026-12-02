# Triage labels

The engineering skills use five canonical triage roles. Keep these labels separate from workflow-stage columns and from AI-scope trigger labels.

| Canonical role | GitHub label | Meaning |
|---|---|---|
| `needs-triage` | `needs-triage` | A maintainer needs to evaluate the request |
| `needs-info` | `needs-info` | Waiting for the reporter to provide missing information |
| `ready-for-agent` | `ready-for-agent` | Requirements are sufficiently clear for an unattended agent |
| `ready-for-human` | `ready-for-human` | Requires human implementation or an explicit human decision |
| `wontfix` | `wontfix` | The request will not be actioned |

## Rules

- Use the canonical strings above unless the repository already has equivalent labels. If it does, document a one-to-one mapping instead of creating duplicates.
- Triage labels describe the disposition of a request; they are not board columns and do not represent a Workflow execution state.
- Applying triage labels is a human/repository-maintenance action in the current implementation. The Triage agent only clarifies and publishes requirements; it does not mutate labels.
- `ready-for-agent` is a classification signal, not authorization to start a run. Admission remains an Orchestrator policy decision.
- `wontfix` does not automatically close an item. Closing is a separate, explicit tracker operation.

## AI-scope labels (separate vocabulary)

The current GitHub automation also reads these exact-case labels:

| Label | Scope |
|---|---|
| `AI:Plan` | Permit/identify automated planning |
| `AI:Code` | Permit code implementation and review-fix rounds |
| `AI:Review` | Permit automated review |
| `AI:Test` | Permit automated testing |

These are read-only triggers in the current design. The Publisher does not add, remove, or rewrite labels. Board transitions and AI-scope labels are separate gates; a column change alone must not bypass a required scope label or Orchestrator admission policy.
