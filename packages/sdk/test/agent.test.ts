import { describe, expect, test } from "bun:test";
import { agent } from "../src/agent.ts";
import { Codec } from "../src/codec.ts";

describe("agent()", () => {
  test("builds the JSON the host's catalog reads, types by name or by codec", () => {
    const ReviewRequest = Codec.record({ diff: Codec.string, intent: Codec.string }).named("ReviewRequest");
    const reviewer = agent({
      name: "reviewer",
      description: "Reviews a change. Read-only.",
      input: ReviewRequest,
      output: "Review",
      capabilities: ["fs.read", "repo", "shell.test", "llm"],
      sandbox: { workspace: "read-only" },
      model: { role: "review" },
      context: "fresh",
      budget: { usd: 2 },
      ensure: ["every finding cites file:line evidence"],
      instructions: "You review changes.",
    });
    expect(reviewer).toEqual({
      name: "reviewer",
      description: "Reviews a change. Read-only.",
      input: "ReviewRequest",
      output: "Review",
      model: { role: "review" },
      capabilities: ["fs.read", "repo", "shell.test", "llm"],
      sandbox: { workspace: "read-only" },
      context: "fresh",
      budget: { usd: 2 },
      ensure: ["every finding cites file:line evidence"],
      instructions: "You review changes.",
    });
  });

  test("leaves out what is not given", () => {
    expect(agent({ name: "a", description: "d", instructions: "do it" })).toEqual({ name: "a", description: "d", instructions: "do it" });
  });
});
