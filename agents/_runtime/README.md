# Agent runtime

The shared runtime used by all agent profile images. It contains two separate runtime components in one Node.js project:

- `src/bridge/` — supervises Pi in RPC mode, maps its events to RunEvents, and delivers callbacks to the Runtime API.
- `src/mcp/` — exposes the agent's communication tools as an MCP stdio server and generates the profile's `mcp.json`.

The Bridge and MCP server remain separate processes. Pi starts the MCP server; the Bridge starts and supervises Pi.

## Project structure

- `src/bridge/` — Runtime Bridge implementation.
- `src/mcp/` — MCP server, tool schemas and `mcp.json` generator.
- `test/bridge/` and `test/mcp/` — tests for both components.
- `tools.json` — shared tool catalog.
- `entry` — shared container entry point.

## Development

From this directory:

```sh
npm ci
npm run build
npm test
```

The build produces self-contained MCP bundles in `dist/mcp/`. Zod is bundled, so the agent image does not need `node_modules` at runtime. The Bridge runs directly from `src/bridge/bridge.mjs` and uses only Node.js built-ins.

## MCP manifest

Each profile's `agent.json` declares its available tools. The MCP server registers only the communication tools listed in that manifest. Context tools are passed to the GitHub MCP server by the generator; unknown names are not registered by the communication server.

The MCP server validates tool payload schemas and returns acknowledgements. It does not publish to GitHub or call the Orchestrator directly. The Bridge observes successful tool executions in Pi's RPC event stream and sends the corresponding callbacks to the Runtime API.
