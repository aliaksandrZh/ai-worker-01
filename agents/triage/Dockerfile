FROM agent-runtime-base:latest

COPY agent.json profile.yaml APPEND_SYSTEM.md INITIAL_PROMPT.md settings.json models.json /opt/pi-agent/profile/
COPY skills/ /opt/pi-agent/profile/skills/
RUN node /opt/agent-runtime/communication-channel/dist/generate-mcpjson.mjs \
      /opt/pi-agent/profile/agent.json \
      --bundle /opt/agent-runtime/communication-channel/dist/server.mjs \
      --manifest-arg /opt/pi-agent/profile/agent.json \
      --github-token-file /run/secrets/github-read-pat.txt \
      -o /opt/pi-agent/profile/mcp.json

RUN chown -R node:node /opt/pi-agent/profile
USER node
