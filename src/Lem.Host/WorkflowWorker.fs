namespace Lem.Host

open System
open System.Text.RegularExpressions
open Lem.Contracts
open Lem.Effects
open Lem.Environments
open Lem.Kernel
open Lem.Interpreters
open Lem.CodeAct
open Lem.Sdk

/// The deterministic workflow worker (spec §8.4, T403): a plain-code workflow's TypeScript runs as one
/// cell of a bun-ts kernel in its deterministic mode (no clock, randomness, timers, imports or network),
/// in the workspace's environment with the workspace read-only and no network. Its `lem.*` calls are one
/// host binding (`step`): each is a node of the run, durable, so a run driven again runs the code again
/// and its finished steps answer from the log. The workflow's value comes back through `done`.
[<RequireQualifiedAccess>]
module WorkflowWorker =
    /// The bridge's global in the worker: the code's `lem` is the prelude's API, not the bridge.
    [<Literal>]
    let Global = "__lemhost"

    /// The `lem` API the code gets (`docs/modules/workflows.md`, "TypeScript workflows"), over `step`.
    let prelude (inputs: Json) : string =
        """// The workflow worker's prelude (T403).
const __inputs: any = """
        + Json.serialize inputs
        + """;
const __lem = (() => {
  const host: any = (globalThis as any).__lemhost;
  let count = 0;
  let notes = 0;
  let ended: string[] = [];
  const used = new Set<string>();
  const call = async (kind: string, spec: unknown, options: any = {}): Promise<any> => {
    const { id: named, ...rest } = options ?? {};
    const id = named ?? `s${++count}`;
    if (used.has(id)) throw new Error(`step ${id}: two steps have this id`);
    used.add(id);
    // The steps that ended since the last call: what this one may depend on (the graph of what ran).
    // A set: the order steps side by side end in is not the code's, so it is sorted.
    const after = [...ended].sort();
    ended = [];
    const value = await host.step(kind, spec ?? null, { ...rest, id, after });
    ended.push(id);
    return value;
  };
  return {
    /** Runs a command line in the workspace: `{ stdout, stderr, output, exitCode }`. */
    run: (command: string, options?: object) => call("run", command, options),
    /** Invokes an agent with its input: its typed output (`{ output: "Type" }` for a declared one). */
    agent: (agent: string, input: unknown, options?: object) => call("agent", { agent, input }, options),
    /** Works toward a goal until its checks pass (`{ objective, verify, ... }`). */
    goal: (goal: object, options?: object) => call("goal", goal, options),
    /** Runs a workflow (of the catalog by name, or its IR) with its inputs: its result. */
    workflow: (workflow: unknown, inputs?: object, options?: object) => call("sub", { workflow, inputs: inputs ?? {} }, options),
    /** Asks people (a grant request): `{ approved, timedOut, reason? }`. */
    approval: (question: string, options: { timeout?: number; id?: string } = {}) =>
      call("wait", { approval: question, ...(options.timeout ? { timeout: options.timeout } : {}) }, options),
    /** Waits this many seconds (durable: a restart waits for what is left). */
    timer: (seconds: number, options?: object) => call("wait", { seconds }, options),
    /** Waits until an instant (RFC 3339). */
    until: (instant: string, options?: object) => call("wait", { until: instant }, options),
    /** An extension's node kind with its settings. */
    node: (kind: string, settings?: object, options?: object) => call("node", { node: kind, settings: settings ?? {} }, options),
    /** Steps side by side: every value, or the first failure. */
    all: (steps: Promise<any>[]) => Promise.all(steps),
    /** The first step to end. */
    race: (steps: Promise<any>[]) => Promise.race(steps),
    /** Posts a progress note on the run (T304j): people see it as the run goes on, and the session that
     *  started the run reads it at its next step. A durable step of its own (`n1`, `n2`, ... unless named),
     *  recorded once; no other step depends on it. */
    notify: async (text: string, options: { id?: string } = {}): Promise<void> => {
      const id = options?.id ?? `n${++notes}`;
      if (used.has(id)) throw new Error(`step ${id}: two steps have this id`);
      used.add(id);
      await host.step("notify", String(text), { id, after: [] });
    },
  };
})();
const __lemrun = async (main: any) => {
  if (typeof main !== "function") throw new Error("export default a function: async (lem, inputs) => { ... }");
  const value = await main(__lem, __inputs);
  await (globalThis as any).__lemhost.done(value === undefined ? null : value);
};
"""

    /// The builder's prelude (T403b): `graph(w)` describes nodes; what it reads of nodes, inputs, items
    /// and results are references, which become templates (`${{ path }}`) in strings and JSON, and
    /// conditions with `.eq`, `.ne`, `.lt`, `.le`, `.gt`, `.ge`, `.and`, `.or`, `.not`.
    let builderPrelude: string =
        """// The workflow builder's prelude (T403b).
const __quote = (s: string) => "'" + s.replace(/\\/g, "\\\\").replace(/'/g, "\\'") + "'";
const __text = (v: any): string => {
  if (v !== null && typeof v === "object" && typeof v.__expr === "string") return v.__expr;
  if (typeof v === "string") return __quote(v);
  if (v === null || v === undefined) return "null";
  return String(v);
};
const __cond = (expr: string): any => ({
  __expr: expr,
  and: (o: any) => __cond(`(${expr} && ${__text(o)})`),
  or: (o: any) => __cond(`(${expr} || ${__text(o)})`),
  not: () => __cond(`!(${expr})`),
  toString: () => "${{ " + expr + " }}",
  toJSON: () => "${{ " + expr + " }}",
});
const __ref = (path: string): any =>
  new Proxy({}, {
    get(_t: any, key: any) {
      if (key === Symbol.toPrimitive || key === "toString" || key === "toJSON" || key === "valueOf") return () => "${{ " + path + " }}";
      if (key === "__expr") return path;
      if (typeof key === "symbol" || key === "then") return undefined;
      const ops: Record<string, string> = { eq: "==", ne: "!=", lt: "<", le: "<=", gt: ">", ge: ">=" };
      if (key in ops) return (v: any) => __cond(`(${path} ${ops[key]} ${__text(v)})`);
      if (key === "and") return (o: any) => __cond(`(${path} && ${__text(o)})`);
      if (key === "or") return (o: any) => __cond(`(${path} || ${__text(o)})`);
      if (key === "not") return () => __cond(`!(${path})`);
      return __ref(/^[0-9]+$/.test(key) ? `${path}[${key}]` : `${path}.${key}`);
    },
  });
const __plain = (v: any): any => (v === undefined ? undefined : JSON.parse(JSON.stringify(v)));
const __options = (o: any = {}) => {
  const out: any = {};
  for (const k of ["title", "budget", "retry", "continueOnError", "isolation", "env", "context", "output"]) {
    if (o[k] !== undefined) out[k] = __plain(o[k]);
  }
  if (o.needs !== undefined) out.needs = (Array.isArray(o.needs) ? o.needs : [o.needs]).map((n: any) => (typeof n === "string" ? n : n.__expr));
  if (o.when !== undefined) out.when = typeof o.when === "string" ? o.when : o.when.__expr;
  return out;
};
const __builder = (nodes: Record<string, any>) => {
  const add = (id: string, node: any, options?: any) => {
    if (id in nodes) throw new Error(`node ${id}: two nodes have this id`);
    nodes[id] = { ...__plain(node), ...__options(options) };
    return __ref(id);
  };
  const body = (make: (b: any, ...refs: any[]) => any, refs: any[]) => {
    const inner: Record<string, any> = {};
    const result = make(__builder(inner), ...refs);
    const ids = Object.keys(inner);
    if (result === undefined && ids.length === 1) return { node: inner[ids[0]] };
    return { nodes: inner, ...(result === undefined ? {} : { result: __plain(result) }) };
  };
  return {
    inputs: __ref("inputs"),
    run: (id: string, command: string, o?: any) => add(id, { run: String(command) }, o),
    agent: (id: string, agent: string, input: any, o?: any) => add(id, { agent, input }, o),
    goal: (id: string, goal: any, o?: any) => add(id, { goal }, o),
    workflow: (id: string, workflow: any, inputs?: any, o?: any) => add(id, { sub: { workflow, inputs: inputs ?? {} } }, o),
    approval: (id: string, question: string, o: any = {}) =>
      add(id, { wait: { approval: String(question), ...(o.timeout ? { timeout: o.timeout } : {}) } }, o),
    timer: (id: string, seconds: number, o?: any) => add(id, { wait: { seconds } }, o),
    until: (id: string, instant: string, o?: any) => add(id, { wait: { until: instant } }, o),
    node: (id: string, kind: string, settings?: any, o?: any) => add(id, { node: kind, settings: settings ?? {} }, o),
    /** A script node (T407c): `fn` called with the input (references become templates). Its text is copied
     * into the workflow, so it must not close over outer variables: only its argument. */
    script: (id: string, input: any, fn: Function, o?: any) => {
      if (typeof fn !== "function") throw new Error(`script ${id}: a function of its input`);
      const text = fn.toString();
      if (text.includes("[native code]")) throw new Error(`script ${id}: a function written in the file, not a built-in`);
      return add(id, { script: { language: "typescript", code: "return (" + text + ")(input);" }, input: __plain(input) ?? null }, o);
    },
    fanOut: (id: string, items: any, make: (b: any, item: any, index: any) => any, o?: any) =>
      add(
        id,
        {
          fanOut: {
            items: typeof items === "string" ? items : "${{ " + items.__expr + " }}",
            ...body(make, [__ref("item"), __ref("index")]),
            ...(o?.concurrency !== undefined ? { concurrency: o.concurrency } : {}),
            ...(o?.maxItems !== undefined ? { maxItems: o.maxItems } : {}),
            ...(o?.join !== undefined ? { join: o.join } : {}),
          },
        },
        o,
      ),
    loop: (id: string, loop: { max?: number; until: (result: any) => any }, make: (b: any) => any, o?: any) => {
      const until = loop.until(__ref("result"));
      return add(id, { loop: { ...(loop.max ? { max: loop.max } : {}), until: typeof until === "string" ? until : until.__expr, ...body(make, []) } }, o);
    },
  };
};
const __lembuild = async (workflow: any, graph: any) => {
  if (typeof workflow !== "object" || workflow === null) throw new Error("export const workflow = { name: ... }: the workflow's metadata");
  if (typeof graph !== "function") throw new Error("export function graph(w) { ... }: the workflow's nodes");
  const nodes: Record<string, any> = {};
  const result = graph(__builder(nodes));
  await (globalThis as any).__lemhost.done({ ...__plain(workflow), nodes, ...(result === undefined ? {} : { result: __plain(result) }) });
};
"""

    let private exports = Regex(@"^export\s+(?!default\b)", RegexOptions.Multiline)

    /// The cell the worker runs: the prelude, the code (a file's `export`s removed, its default export the
    /// workflow; code without one is the body of `async (lem, inputs) => { ... }`), then the run.
    let cell (code: string) (inputs: Json) : string =
        let body =
            if code.Contains "export default" then
                exports.Replace(code, "").Replace("export default", "const __main =")
            else
                "const __main = async (lem: any, inputs: any) => {\n" + code + "\n};"

        prelude inputs + "\n" + body + "\nawait __lemrun(__main);\n"

    /// The cell that builds a builder workflow's IR (T403b): the builder's prelude, the file (its `export`s
    /// removed), then `graph` called with the builder; the IR comes back through `done`.
    let buildCell (code: string) : string =
        builderPrelude
        + "\n"
        + exports.Replace(code, "")
        + "\nawait __lembuild(typeof workflow === \"undefined\" ? undefined : workflow, typeof graph === \"undefined\" ? undefined : graph);\n"

    /// The cell of a script node (T407c): a minimal prelude, the code as the body of
    /// `async (input) => {...}`, called with the node's input; its value (`null` for none) comes back through `done`. It has no
    /// steps: a script node is one step of its workflow.
    let nodeCell (code: string) (input: Json) : string =
        """// A script node (T407c).
const __node = async (input: any): Promise<any> => {
"""
        + code
        + """
};
await (globalThis as any).__lemhost.done((await __node("""
        + Json.serialize input
        + """)) ?? null);
"""

    /// What the worker's sandbox takes away: writes to the workspace and the network.
    let overrides: SandboxOverrides =
        {
            Workspace = Some WorkspaceAccess.ReadOnly
            Network = Some NetworkAccess.Denied
            Protect = []
            Deny = []
        }

    /// Runs a call's code in a fresh worker: its kernel started in the workspace's environment (`handle`)
    /// with the plan's interpreter, under `overrides`, closed when the code ends.
    let run
        (plan: KernelPlan)
        (handle: EnvHandle)
        (clock: Clock)
        (ids: Ids)
        (call: WorkerCall)
        : Eff<HostEnv, Result<Json, string>> =
        eff {
            let! host = Eff.ask<HostEnv>
            let! cancellation = Eff.cancellation
            let scope = Scope.ofCancellation cancellation

            let plan = { plan with Sandbox = overrides }

            let hands =
                EnvHands.ofHandle clock ids scope plan ("workflow-" + call.Session) handle

            let result: Json option ref = ref None
            // What a step threw (a replay's divergence, a run that cannot go on now): raised again once the
            // cell ends, so it is not an error the code can catch.
            let thrown: exn option ref = ref None

            let step =
                HostBinding.create3
                    "step"
                    "Runs one step of the workflow (the prelude's lem.* calls)."
                    (Arg.required "kind" "" Codec.string,
                     Arg.required "spec" "" Codec.json,
                     Arg.required "options" "" Codec.json)
                    Codec.json
                    (fun (kind, spec, options) ->
                        fun (_: EnvHands) ->
                            task {
                                try
                                    match! Eff.run host (call.Step kind spec options) with
                                    | Ok value -> return Ok value
                                    | Error reason -> return Error(HostCallError.Failed("stepFailed", reason, None))
                                with e ->
                                    lock thrown (fun () ->
                                        if thrown.Value.IsNone then
                                            thrown.Value <- Some e)

                                    return Error(HostCallError.Failed("stopped", "the workflow stopped", None))
                            })

            let finished =
                HostBinding.create1
                    "done"
                    "The workflow's value."
                    (Arg.required "value" "" Codec.json)
                    Codec.json
                    (fun value ->
                        result.Value <- Some value
                        EffResult.ok Json.Null)

            let finishing: Finishing<EnvHands> =
                {
                    Schema = Codec.json.Schema
                    Validate = fun _ -> EffResult.ok ()
                }

            let bridge =
                { Bridge.create finishing with
                    Global = Global
                    Description = Some "The workflow worker's host."
                    Deterministic = true
                }
                |> Bridge.add [] [ step; finished ]

            match hands.Interpreter.Launches with
            | None -> return Error "the interpreter cannot start kernels here"
            | Some launches ->
                let start =
                    Interpreter.startBridge
                        plan.Options
                        bridge
                        (fun _ -> Eff.ret ())
                        (fun _ -> Eff.ret ())
                        KernelProtocol.defaultLimits
                        (launches 1)

                match! Eff.ofTask (fun () -> Eff.run hands.Env start) with
                | Error e -> return Error $"the workflow worker did not start: {e}"
                | Ok kernel ->
                    try
                        let cellRun: CellRun =
                            {
                                CellId = "workflow"
                                Code =
                                    match call.Mode with
                                    | WorkerMode.Build -> buildCell call.Code
                                    | WorkerMode.Node -> nodeCell call.Code call.Inputs
                                    | WorkerMode.Code -> cell call.Code call.Inputs
                                Intent = Some "run the workflow"
                                TimeoutMs = call.TimeoutMs
                                Check = false
                            }

                        let! ran = Eff.ofTask (fun () -> Eff.run hands.Env (Kernel.run kernel cellRun))

                        match thrown.Value with
                        | Some e -> System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e).Throw()
                        | None -> ()

                        match ran with
                        | Error e -> return Error $"the workflow worker failed: {e}"
                        | Ok ran ->
                            match ran.Outcome with
                            | CellOutcome.Completed _ -> return Ok(result.Value |> Option.defaultValue Json.Null)
                            | other -> return Error(string other)
                    finally
                        Eff.run hands.Env (Kernel.close kernel) |> ignore
        }
