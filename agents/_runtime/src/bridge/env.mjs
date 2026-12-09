/**
 * The Bridge-contract env parsers: the container's required values arrive as env from the
 * Run Worker (the per-Run credentials and the central settings file's Bridge group —
 * ADR-0011). A missing or malformed value is a wiring bug, never a default to hide: every
 * parser fails loudly naming the variable (stderr + exit 4), and no consumer reads
 * `process.env` directly for a required value.
 */

const env = process.env;

export function requiredEnv(name) {
  const value = env[name];
  if (typeof value !== "string" || value.length === 0)
    failRequired(`${name} is required`);
  return value;
}

export function requiredInt(name) {
  const parsed = Number(requiredEnv(name));
  if (!Number.isFinite(parsed) || parsed <= 0)
    failRequired(`${name} must be a positive number (got: ${env[name]})`);
  return parsed;
}

export function requiredIntList(name) {
  const values = requiredEnv(name).split(",").map((part) => Number(part.trim()));
  if (values.length === 0 || values.some((value) => !Number.isFinite(value) || value <= 0))
    failRequired(`${name} must be a comma-separated list of positive numbers (got: ${env[name]})`);
  return values;
}

function failRequired(message) {
  process.stderr.write(`required env: ${message}\n`);
  process.exit(4);
}
