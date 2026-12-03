// Goal checks (`goal-check`, T214) from a TypeScript extension: served over the extension protocol as
// JSON in (the workspace and the goal's settings) and out (whether it passed, and a summary), as the F#
// host's goals call them (Lem.Sdk GoalChecks).

import { describe, expect, test } from "bun:test";
import { type Activation, Declare, type Extension, GoalChecks, contribution } from "../src/extension.ts";
import { Manifest } from "../src/manifest.ts";
import { RpcPeer } from "../src/rpc.ts";
import { serveExtensions } from "../src/server.ts";

const extension: Extension = {
  manifest: {
    ...Manifest.create("test.goals", "1.0.0", "bun"),
    contributions: [Declare.contribution(GoalChecks.contributionType, "minimum")],
  },
  activate: (): Activation => ({
    contributions: [
      contribution(GoalChecks.contributionType, "minimum", {
        description: "a number in the settings is at least 3",
        run: (input) => {
          const value = (input.settings as { value?: number } | null)?.value ?? 0;
          return { passed: value >= 3, summary: `${input.workspace}: ${value}` };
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

describe("goal checks", () => {
  test("a TypeScript goal check is declared with its description and answers over the protocol", async () => {
    const send = connect();
    await send("initialize", {
      protocolVersions: ["1"],
      peer: { name: "host", version: "0" },
      capabilities: { maxMessageSize: 1 << 20 },
      extensionProtocol: "1",
    });
    const activated = await send("extension/activate", { extension: "test.goals" });
    expect(activated.result.contributions).toEqual([
      { type: "goal-check", id: "minimum", value: { description: "a number in the settings is at least 3" } },
    ]);
    const invoke = (input: unknown) => send("extension/invoke", { extension: "test.goals", type: "goal-check", id: "minimum", input });
    expect((await invoke({ workspace: "/w", settings: { value: 5 } })).result).toEqual({ output: { passed: true, summary: "/w: 5" } });
    expect((await invoke({ workspace: "/w", settings: { value: 1 } })).result).toEqual({ output: { passed: false, summary: "/w: 1" } });
    expect((await invoke({ settings: {} })).error.data.kind).toBe("invalid");
  });
});
