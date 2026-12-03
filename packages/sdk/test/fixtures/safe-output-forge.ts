// An in-memory forge (T405): a TypeScript safe-output applier for `forge.test/**`, loaded on the `bun` runtime by
// tests/Lem.Extensions.Tests (SafeOutputs.fs), which runs the appliers' conformance suite on it as on
// lem.outputs.github: a system other than GitHub is an extension, not a change to lem.

import {
  type Activation,
  Declare,
  type Extension,
  type SafeOutputApplier,
  SafeOutputAppliers,
  type SafeOutputCall,
  contribution,
} from "../../src/extension.ts";
import type { Json } from "../../src/json.ts";
import { Manifest } from "../../src/manifest.ts";

export const manifest = {
  ...Manifest.create("tests.forge", "1.0.0", "bun"),
  contributions: [Declare.contribution(SafeOutputAppliers.contributionType, "forge")],
};

// Applied outputs by key: applying again with a key gives what it gave.
const applied = new Map<string, Json>();
let next = 1;

const field = (call: SafeOutputCall, name: string): Json | undefined =>
  typeof call.intent === "object" && call.intent !== null && !Array.isArray(call.intent)
    ? (call.intent as { readonly [key: string]: Json })[name]
    : undefined;

const applier: SafeOutputApplier = {
  description: "An in-memory forge (tests)",
  kinds: ["create-pull-request", "create-issue", "add-comment", "push-branch"],
  targets: ["forge.test/**"],
  validate: async (call) => {
    const problems: string[] = [];
    const title = field(call, "title");
    if (typeof title === "string" && title.length > 256) problems.push(`title: ${title.length} characters, at most 256`);
    const number = field(call, "number");
    if (call.kind === "add-comment" && !(typeof number === "number" && number >= 1)) problems.push("number: at least 1");
    return { value: problems };
  },
  preview: async (call) => {
    const what = field(call, "title") ?? field(call, "body") ?? field(call, "branch") ?? "";
    return { value: `### ${call.kind} in ${call.target}\n\n**${String(what)}**` };
  },
  apply: async (call) => {
    const known = applied.get(call.key);
    if (known !== undefined) return { value: known };
    const n = next++;
    const base = `https://${call.target}`;
    const branch = field(call, "branch");
    const value: Json =
      call.kind === "create-pull-request"
        ? { url: `${base}/pull/${n}`, number: n, branch: typeof branch === "string" ? branch : `lem/${n}` }
        : call.kind === "create-issue"
          ? { url: `${base}/issues/${n}`, number: n }
          : call.kind === "add-comment"
            ? { url: `${base}/issues/${String(field(call, "number"))}#comment-${n}` }
            : call.kind === "push-branch"
              ? { branch: typeof branch === "string" ? branch : `lem/${n}`, commit: n.toString(16).padStart(40, "0") }
              : null;
    if (value === null) return { error: `${call.kind}: not a kind this applier handles` };
    applied.set(call.key, value);
    return { value };
  },
};

const extension: Extension = {
  manifest,
  activate: (): Activation => ({
    contributions: [contribution(SafeOutputAppliers.contributionType, "forge", applier)],
    methods: [],
  }),
};

export default extension;
