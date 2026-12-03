// Workspace copies (`workspace-copy`, T304d) from a TypeScript extension: served over the extension
// protocol as `{op, input}` (prepare, collect, merge, discard), as the F# host's workflows call them
// (Lem.Sdk WorkspaceCopies). The provider here keeps its copies in memory, as a lane or a remote machine
// would keep them elsewhere, and merges its own way.

import { describe, expect, test } from "bun:test";
import { type Activation, Declare, type Extension, WorkspaceCopies, contribution } from "../src/extension.ts";
import { Manifest } from "../src/manifest.ts";
import { RpcPeer } from "../src/rpc.ts";
import { serveExtensions } from "../src/server.ts";

const calls: string[] = [];

const extension: Extension = {
  manifest: {
    ...Manifest.create("test.copies", "1.0.0", "bun"),
    contributions: [Declare.contribution(WorkspaceCopies.contributionType, "lane")],
  },
  activate: (): Activation => ({
    contributions: [
      contribution(WorkspaceCopies.contributionType, "lane", {
        description: "a lane per copy",
        prepare: (source) => {
          calls.push(`prepare ${source.key}`);
          return { directory: `/lanes/${source.key}`, state: { lane: source.key, base: (source.settings as { base?: string })?.base ?? "main" } };
        },
        collect: (copy) => {
          calls.push(`collect ${copy.key}`);
          return { changes: { branch: `lane/${copy.key}` }, files: ["a.ts"], summary: "1 file" };
        },
        merge: (merge) => {
          calls.push(`merge ${merge.copy.key} into ${merge.workspace}`);
          return merge.copy.key === "clash"
            ? { result: "conflict", message: "a.ts changed on both sides", files: ["a.ts"], forResolver: "git merge lane/clash" }
            : { result: "applied" };
        },
        discard: (copy, kept) => void calls.push(`discard ${copy.key} kept=${kept}`),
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

describe("workspace copies", () => {
  test("a TypeScript provider prepares, collects, merges (its own way) and discards over the protocol", async () => {
    const send = connect();
    await send("initialize", {
      protocolVersions: ["1"],
      peer: { name: "host", version: "0" },
      capabilities: { maxMessageSize: 1 << 20 },
      extensionProtocol: "1",
    });
    const activated = await send("extension/activate", { extension: "test.copies" });
    expect(activated.result.contributions).toEqual([{ type: "workspace-copy", id: "lane", value: { description: "a lane per copy" } }]);
    const invoke = (op: string, input: unknown) =>
      send("extension/invoke", { extension: "test.copies", type: "workspace-copy", id: "lane", input: { op, input } });

    const made = await invoke("prepare", { key: "impl/0", run: "r1", workspace: "/w", settings: { base: "dev" } });
    expect(made.result).toEqual({ output: { directory: "/lanes/impl/0", state: { lane: "impl/0", base: "dev" } } });
    const held = { key: "impl/0", run: "r1", state: { lane: "impl/0" } };
    expect((await invoke("collect", held)).result.output.changes).toEqual({ branch: "lane/impl/0" });
    expect((await invoke("merge", { copy: held, changes: {}, workspace: "/w" })).result.output).toEqual({ result: "applied" });
    const clash = await invoke("merge", { copy: { ...held, key: "clash" }, changes: {}, workspace: "/w" });
    expect(clash.result.output.result).toBe("conflict");
    expect((await invoke("discard", { copy: held, kept: true })).result).toEqual({ output: null });
    expect(calls).toEqual(["prepare impl/0", "collect impl/0", "merge impl/0 into /w", "merge clash into /w", "discard impl/0 kept=true"]);
    expect((await invoke("nope", {})).error).toBeDefined();
  });
});
