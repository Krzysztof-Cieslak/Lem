// Agents in TypeScript (spec §7.2): `agent({...})` builds an agent's definition as the JSON the host's
// catalog reads, the same members a Markdown agent's frontmatter has, with the instructions in it. Input and
// output types may be codecs: their schemas' names are the handoff types (the host checks they exist), so a
// TypeScript agent and an F# one share types by name. Extensions contribute agents as `agent` data
// contributions (see docs/modules/agents.md).

import type { Codec } from "./codec.ts";
import type { Json } from "./json.ts";
import { typeName } from "./schema.ts";

/** The capabilities an agent may be given (docs/modules/agents.md). */
export type AgentCapability =
  | "fs.read"
  | "fs.write"
  | "repo"
  | "shell"
  | "shell.test"
  | "jobs"
  | "net"
  | "history"
  | "agents"
  | "llm"
  | "ledger.read"
  | "ledger.write";

/** What an agent's sandbox takes away from its environment's. */
export interface AgentSandbox {
  workspace?: "read-only" | "read-write";
  network?: "denied" | "allowed";
  protect?: string[];
  deny?: string[];
}

/** An agent, as `agent()` takes it. */
export interface AgentDefinition {
  /** Lowercase letters, digits and `-`. */
  name: string;
  description: string;
  /** A handoff type by name, or a codec whose named schema is one; none: a task as a string. */
  input?: string | Codec<unknown>;
  /** A handoff type by name, or a codec whose named schema is one; none: `TaskResult`. */
  output?: string | Codec<unknown>;
  model?: { role: string } | { model: string };
  /** None: what the caller may use. */
  capabilities?: AgentCapability[];
  sandbox?: AgentSandbox;
  context?: "fresh" | "shared" | { resume: string };
  budget?: { usd?: number; turns?: number; tokens?: number; wall?: number | string };
  /** Checks of the result, in words. */
  ensure?: string[];
  instructions: string;
}

function typeOf(type: string | Codec<unknown> | undefined): string | undefined {
  if (type === undefined || typeof type === "string") return type;
  return typeName(type.schema);
}

/** An agent's definition as JSON: what an extension contributes as an `agent`. */
export function agent(definition: AgentDefinition): Json {
  const result: Record<string, Json> = { name: definition.name, description: definition.description };
  const input = typeOf(definition.input);
  const output = typeOf(definition.output);
  if (input !== undefined) result.input = input;
  if (output !== undefined) result.output = output;
  if (definition.model !== undefined) result.model = { ...definition.model };
  if (definition.capabilities !== undefined) result.capabilities = [...definition.capabilities];
  if (definition.sandbox !== undefined) result.sandbox = JSON.parse(JSON.stringify(definition.sandbox)) as Json;
  if (definition.context !== undefined) result.context = typeof definition.context === "string" ? definition.context : { ...definition.context };
  if (definition.budget !== undefined) result.budget = JSON.parse(JSON.stringify(definition.budget)) as Json;
  if (definition.ensure !== undefined) result.ensure = [...definition.ensure];
  result.instructions = definition.instructions;
  return result;
}
