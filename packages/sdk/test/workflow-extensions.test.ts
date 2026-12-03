// Workflow extension points (`workflow-node`, `workflow-format`, T304c) from a TypeScript extension: served
// over the extension protocol as the F# host's workflows call them (Lem.Sdk WorkflowNodes, WorkflowFormats).

import { describe, expect, test } from "bun:test";
import { type Activation, Declare, type Extension, WorkflowFormats, WorkflowNodes, contribution } from "../src/extension.ts";
import { Manifest } from "../src/manifest.ts";
import { RpcPeer } from "../src/rpc.ts";
import { serveExtensions } from "../src/server.ts";

const extension: Extension = {
  manifest: {
    ...Manifest.create("test.workflows", "1.0.0", "bun"),
    contributions: [
      Declare.contribution(WorkflowNodes.contributionType, "shout"),
      Declare.contribution(WorkflowFormats.contributionType, "lines"),
    ],
  },
  activate: (): Activation => ({
    contributions: [
      contribution(WorkflowNodes.contributionType, "shout", {
        description: "Upper-cases a text",
        settings: { type: "object", properties: { text: { type: "string" } }, required: ["text"] },
        output: { type: "object", properties: { loud: { type: "string" } } },
        run: (call) => {
          const text = (call.settings as { text?: unknown }).text;
          return typeof text === "string" ? { value: { loud: text.toUpperCase() } } : { error: "text: a string" };
        },
      }),
      contribution(WorkflowFormats.contributionType, "lines", {
        description: "One command per line",
        extensions: [".lines"],
        compile: (source) => {
          const lines = source.text.split("\n").filter((l) => l.trim() !== "");
          if (lines.length === 0) return { problems: [`${source.path}: no commands`] };
          return {
            workflow: {
              name: source.path.replace(/^.*\//, "").replace(/\.lines$/, ""),
              nodes: Object.fromEntries(lines.map((run, i) => [`step${i}`, { run, ...(i > 0 ? { needs: `step${i - 1}` } : {}) }])),
            },
          };
        },
      }),
    ],
    methods: [],
  }),
};

function connect() {
  const waiting = new Map<number, (message: any) => void>();
  const peer = new RpcPeer({
    write: (frame) => {
      const message = JSON.parse(frame);
      waiting.get(message.id)?.(message);
    },
  });
  serveExtensions(peer, [extension], { peer: { name: "test", version: "1.0.0" } });
  let next = 1;
  return (method: string, params: unknown): Promise<any> => {
    const id = next++;
    const answer = new Promise<any>((resolve) => waiting.set(id, resolve));
    peer.handleLine(JSON.stringify({ jsonrpc: "2.0", id, method, params }));
    return answer;
  };
}

describe("workflow extension points", () => {
  test("a node kind and a format, with their schemas, served over the protocol", async () => {
    const send = connect();
    await send("initialize", {
      protocolVersions: ["1"],
      peer: { name: "host", version: "0" },
      capabilities: { maxMessageSize: 1 << 20 },
      extensionProtocol: "1",
    });
    const activated = await send("extension/activate", { extension: "test.workflows" });
    const shout = activated.result.contributions.find((c: any) => c.type === "workflow-node");
    expect(shout.value.settings.required).toEqual(["text"]);
    expect(shout.value.output.properties.loud.type).toBe("string");
    const lines = activated.result.contributions.find((c: any) => c.type === "workflow-format");
    expect(lines.value).toEqual({ description: "One command per line", extensions: [".lines"] });

    const invoke = (type: string, id: string, input: unknown) =>
      send("extension/invoke", { extension: "test.workflows", type, id, input });

    const ran = await invoke("workflow-node", "shout", { run: "r", node: "n", workspace: "/w", settings: { text: "hi" } });
    expect(ran.result.output).toEqual({ value: { loud: "HI" } });
    const failed = await invoke("workflow-node", "shout", { run: "r", node: "n", workspace: "/w", settings: {} });
    expect(failed.result.output).toEqual({ error: "text: a string" });

    const compiled = await invoke("workflow-format", "lines", { path: "/w/build.lines", text: "make\nmake test\n" });
    expect(compiled.result.output.workflow.name).toBe("build");
    expect(compiled.result.output.workflow.nodes.step1).toEqual({ run: "make test", needs: "step0" });
    const empty = await invoke("workflow-format", "lines", { path: "/w/x.lines", text: "" });
    expect(empty.result.output).toEqual({ problems: ["/w/x.lines: no commands"] });
  });
});
