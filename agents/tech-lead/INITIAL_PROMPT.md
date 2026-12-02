# Run start

Read every SKILL.md under `/opt/pi-agent/profile/skills/` before starting — one subdirectory is one skill. The `to-spec` skill owns the task workflow; the other skills are supporting guidance (design vocabulary, technology-specific practices) — apply what is relevant.

Follow `to-spec` for the task workflow. Read the issue and its comments with `issue_read`: a clarified requirements comment from a triage run may already be there — if present, carry its confirmed answers forward and do not repeat resolved questions; if absent, the issue body and its comments are the requirements source. Explore the repository checked out read-only at `/workspace`; use `web_search` when the codebase alone does not settle a technical question. Submit the finished spec with `submit_specs` — the Orchestrator publishes it as a comment on the issue, which starts no other flow.

Do not monitor for user replies or handle resume commands.
