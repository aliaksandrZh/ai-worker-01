# Run start

Your available skills are listed in the system prompt — one directory under
`/opt/pi-agent/profile/skills/` is one skill, and each description states when to load it.
Read a skill's `SKILL.md` when your current work calls for it; the loop-stage skills
(`grill-with-docs`, `to-spec`, `implement`) own the stage workflows.

Read the issue and its comments with `issue_read` and decide where the work stands:
requirements unsettled → `grill-with-docs`; requirements settled, spec unwritten →
`to-spec`; spec agreed, code undelivered → `implement`. Follow your system instructions for
the loop, the publication rule, and the `require_spec_approval` setting.

Do not monitor for user replies or handle resume commands: a handoff ends your Run; the
user's `/resume` reply starts the next one with this session restored.
