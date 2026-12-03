// A TypeScript extension contributing a workflow node kind and a workflow format (T304c), loaded on the
// `bun` runtime by tests/Lem.Extensions.Tests (WorkflowExtensions.fs) and called through the F# SDK's
// contribution types, as the host's workflows call them.

import {
  type Activation,
  Declare,
  type Extension,
  WorkflowFormats,
  WorkflowNodes,
  contribution,
} from "../../src/extension.ts";
import { Manifest } from "../../src/manifest.ts";

export const manifest = {
  ...Manifest.create("tests.workflows", "1.0.0", "bun"),
  contributions: [
    Declare.contribution(WorkflowNodes.contributionType, "shout"),
    Declare.contribution(WorkflowFormats.contributionType, "lines"),
  ],
};

const extension: Extension = {
  manifest,
  activate: (): Activation => ({
    contributions: [
      contribution(WorkflowNodes.contributionType, "shout", {
        description: "Upper-cases a text",
        settings: { type: "object", properties: { text: { type: "string" } }, required: ["text"] },
        output: { type: "object", properties: { loud: { type: "string" } }, required: ["loud"] },
        run: (call) => {
          const text = (call.settings as { text?: unknown }).text;
          return typeof text === "string"
            ? { value: { loud: text.toUpperCase() } }
            : { error: "text: a string" };
        },
      }),
      contribution(WorkflowFormats.contributionType, "lines", {
        description: "One command per line",
        extensions: [".lines"],
        compile: (source) => {
          const lines = source.text.split("\n").filter((l) => l.trim() !== "");
          if (lines.length === 0) return { problems: [`${source.path}: no commands`] };
          const name = source.path.replace(/^.*[\\/]/, "").replace(/\.lines$/, "");
          return {
            workflow: {
              name,
              nodes: Object.fromEntries(
                lines.map((run, i) => [`step${i}`, i > 0 ? { run, needs: `step${i - 1}` } : { run }]),
              ),
            },
          };
        },
      }),
    ],
    methods: [],
  }),
};

export default extension;
