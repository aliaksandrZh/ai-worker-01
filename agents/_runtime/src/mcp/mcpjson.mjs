/**
 * mcp.json generator: the single entry point to an agent's tools, emitted from the agent's
 * agent.json manifest at image build (ticket 08). One server only (T4 — the GitHub MCP server
 * and its carrier left the worker; `gh` is the agent's one GitHub interface):
 *   - "communication": this bundle, which registers the manifest's COMMUNICATION tools
 *     (intersection with the vocabulary of agents/_runtime/tools.json) and takes the manifest
 *     path as its argument.
 */
export function generateMcpJson(manifest, opts = {}) {
  const tools = manifest?.tools;
  if (!Array.isArray(tools) || tools.some((t) => typeof t !== "string"))
    throw new Error("agent.json: 'tools' must be an array of tool names");
  return {
    mcpServers: {
      communication: {
        command: "node",
        args: [
          opts.bundle ?? "/opt/agent-runtime/mcp/server.mjs",
          opts.manifestArg ?? "/opt/pi-agent/profile/agent.json",
        ],
        exposure: "direct",
      },
    },
  };
}
