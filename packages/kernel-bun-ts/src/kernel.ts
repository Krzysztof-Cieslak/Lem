// The bun-ts kernel (`lem.interpreter.bun-ts`, docs/modules/interpreters.md), the reference kernel of
// the kernel protocol (docs/modules/kernel-protocol.md): TypeScript cells on the pinned Bun. Cells are transpiled with `Bun.Transpiler({ loader: "tsx", replMode: true })` and
// evaluated in one persistent `node:vm` context: replMode hoists top-level declarations to `var`s on
// the context (they persist across cells) and wraps the cell in an async IIFE returning `{ value }`
// (top-level await works). See docs/spikes/bun-kernel.md for the semantics. A cell with a line the
// parser joins to the line before it (one that starts with `[`, `(` or a template) is refused as a
// syntax error before anything runs (slips.ts).
//
// Each cell runs in its own `Bun.ModuleGraph` when Bun has it: the timers, sockets and processes it
// starts belong to the cell, errors from its background work are attributed to it, and interrupting
// the cell disposes them without touching the values it stored.
//
// Cells are type-checked on request (`cell/check`, `cell/run` with `check`) with `bun check` against
// the host bridge's declarations, which the host generates from the bindings' codecs (checker.ts).

import { readFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import vm from "node:vm";
import { Checker, untypedBridge } from "./checker.ts";
import { contextGlobals } from "./globals.ts";
import { OutputBuffer, OutputStream } from "./output.ts";
import { type CellSource, hoistedNames, rewriteStack } from "./positions.ts";
import type {
  Activity,
  CellOutcome,
  CellCheck,
  CellRef,
  CellResult,
  CellRun,
  Checked,
  DecodeParams,
  Diagnostic,
  EncodeParams,
  HostCallError,
  KernelError,
  KernelInfo,
  KernelLimits,
  KernelSetup,
  PreviewParams,
  RecallParams,
  Value,
  ValueInfo,
  ValueRef,
} from "./protocol.d.ts";
import { Cancelled, RpcError, type RpcPeer } from "./rpc.ts";
import { continuationSlips, slipsMessage } from "./slips.ts";
import * as values from "./values.ts";

/** The kernel protocol versions this kernel speaks. */
export const kernelVersions = ["1"];

type ModuleGraphLike = { run<R>(fn: () => R): R; dispose(): void };
type ModuleGraphCtor = {
  new (options: { onError?: (error: unknown, kind: string) => void }): ModuleGraphLike;
  readonly current: ModuleGraphLike | undefined;
};
const ModuleGraph = (Bun as unknown as { ModuleGraph?: ModuleGraphCtor }).ModuleGraph;

const IDENTIFIER = /^[A-Za-z_$][\w$]*$/;
const CELL_ID = /^[A-Za-z0-9_-]{1,64}$/;
/** Names of the global that are the kernel's own, not host bindings. */
const RESERVED = new Set(["finish", "activity"]);
/** Words a cell cannot use as a variable's name (ECMAScript's reserved words, strict mode's and TypeScript's). */
const RESERVED_WORDS = new Set(
  (
    "await break case catch class const continue debugger default delete do else enum export extends false finally for function if import in " +
    "instanceof new null return super switch this throw true try typeof var void while with yield let static implements interface package " +
    "private protected public arguments eval"
  ).split(" "),
);

/** How the kernel process was started (its command line). */
export interface KernelOptions {
  /** The directory with the host bridge's declarations (`<global>.d.ts`), if the host wrote them. */
  bindingsDir?: string;
  /** Where the checker keeps its files (an owned directory). */
  checkDir?: string;
}

function failure(error: KernelError, message: string): RpcError {
  return RpcError.typed(error, message);
}

class Interrupt extends Error {
  constructor(readonly outcome: CellOutcome) {
    super(outcome.kind);
  }
}

/**
 * A cell's own time, which `timeoutMs` limits: it stops while one of the cell's host calls is in
 * flight (the host bounds those itself, and a person may take long to answer a grant), and goes on
 * with what was left when the last one returns. `expire` runs when it is used up.
 */
class CellClock {
  private used = 0;
  /** When the current stretch of the cell's own time began; undefined while paused. */
  private since: number | undefined = performance.now();
  private calls = 0;
  private armed = false;
  private timer: ReturnType<typeof setTimeout> | undefined;

  constructor(
    private readonly limit: number | undefined,
    private readonly expire: () => void,
  ) {}

  /** Starts the timer for what is left (the VM's own timeout covers the synchronous start). */
  arm(): void {
    this.armed = true;
    this.schedule();
  }

  /** A host call starts. */
  pause(): void {
    if (this.calls++ > 0 || this.since === undefined) return;
    this.used += performance.now() - this.since;
    this.since = undefined;
    this.clear();
  }

  /** A host call returned. */
  resume(): void {
    if (--this.calls > 0) return;
    this.calls = 0;
    this.since = performance.now();
    this.schedule();
  }

  stop(): void {
    this.armed = false;
    this.clear();
  }

  private schedule(): void {
    if (!this.armed || this.limit === undefined || this.since === undefined) return;
    this.clear();
    const remaining = Math.max(0, this.limit - this.used - (performance.now() - this.since));
    this.timer = setTimeout(this.expire, remaining);
  }

  private clear(): void {
    if (this.timer) clearTimeout(this.timer);
    this.timer = undefined;
  }
}

class Cell {
  readonly output: OutputBuffer;
  readonly stream: OutputStream;
  /** Aborts the cell's host calls. */
  readonly calls = new AbortController();
  graph: ModuleGraphLike | undefined;
  clock: CellClock | undefined;
  done = false;
  finished = false;
  activities = 0;
  interrupt!: (reason: Interrupt) => void;
  readonly interrupted: Promise<never>;

  constructor(
    readonly id: string,
    limit: number,
    send: (text: string) => void,
    overflow?: number,
  ) {
    this.output = new OutputBuffer(limit, overflow);
    this.stream = new OutputStream(limit, send);
    this.interrupted = new Promise<never>((_, reject) => (this.interrupt = reject));
    this.interrupted.catch(() => {});
  }
}

function isErrorLike(e: unknown): e is { name?: unknown; message?: unknown; stack?: unknown; code?: unknown } {
  return typeof e === "object" && e !== null && "message" in e;
}

/** The type the checker gives a value the host bound without declaring one. */
function declaredType(value: unknown): string {
  if (value === null) return "null";
  return typeof value === "string" || typeof value === "number" || typeof value === "boolean" ? typeof value : "any";
}

export class Kernel {
  private readonly context: vm.Context;
  private readonly transpiler = new Bun.Transpiler({ loader: "tsx", replMode: true, macro: false } as unknown as Bun.TranspilerOptions);
  private readonly cells = new Map<string, Cell>();
  private readonly sources = new Map<string, CellSource>();
  private readonly byGraph = new Map<ModuleGraphLike, Cell>();
  private readonly realm: values.Realm;
  private readonly outputs: Record<string, unknown>;
  /** The context's own globals (ECMAScript's, the kernel's and `Out`): `value/decode` never replaces them. */
  private readonly builtins: Set<string>;
  private readonly ContextError: ErrorConstructor;
  private active: Cell | undefined;
  private setup: KernelSetup | undefined;
  private limits: KernelLimits = { outputChars: 16_000, preview: { maxChars: 1000, maxItems: 10, maxDepth: 3, maxStringChars: 120 }, inlineBytes: 65_536, argumentBytes: 8_388_608 };
  private moduleBase = process.cwd();
  private checker: Checker | string | undefined;

  constructor(
    private readonly peer: RpcPeer,
    private readonly options: KernelOptions = {},
  ) {
    this.context = vm.createContext(contextGlobals(this.makeConsole()));
    const fromJson = vm.runInContext("JSON.parse", this.context) as (text: string) => unknown;
    const ContextObject = vm.runInContext("Object", this.context) as ObjectConstructor;
    this.realm = { fromJson, object: () => new ContextObject() as Record<string, unknown> };
    this.ContextError = vm.runInContext("Error", this.context);
    this.outputs = this.realm.object();
    this.context.Out = this.outputs;
    this.builtins = new Set([...Object.getOwnPropertyNames(vm.runInContext("globalThis", this.context)), ...Object.keys(this.context)]);
  }

  // ---- Handshake ---------------------------------------------------------------------------------

  /** Takes the host's `kernel` member of `initialize`; returns the kernel's. */
  initialize(setup: KernelSetup | undefined): KernelInfo {
    if (!setup) throw new RpcError(-32602, "initialize has no kernel member");
    const version = setup.versions.find((v) => kernelVersions.includes(v));
    if (version === undefined) throw new RpcError(-32004, `no common kernel protocol version; supported: ${kernelVersions.join(", ")}`, { supported: kernelVersions });
    if (!IDENTIFIER.test(setup.global)) throw new RpcError(-32602, `invalid global name: ${setup.global}`);
    this.setup = setup;
    this.limits = setup.limits;
    if (setup.moduleBase) this.moduleBase = setup.moduleBase;
    if (setup.deterministic) this.makeDeterministic();
    this.context[setup.global] = this.makeGlobal(setup.bindings);
    this.checker = this.makeChecker(setup.global);
    return {
      version,
      language: "typescript",
      caps: { snapshot: false, asyncHostCalls: "await", deterministic: setup.deterministic === true },
      details: {
        bun: Bun.version,
        typescript: (process.versions as Record<string, string | undefined>).typescript ?? null,
        moduleGraph: ModuleGraph !== undefined,
      },
    };
  }

  /** The checker, or why there is none (reported as a diagnostic of every check). */
  private makeChecker(globalName: string): Checker | string {
    try {
      let bridge = untypedBridge(globalName);
      if (this.options.bindingsDir) bridge = readFileSync(join(this.options.bindingsDir, `${globalName}.d.ts`), "utf8");
      return new Checker(process.execPath, this.options.checkDir ?? join(tmpdir(), `check-${process.pid}`), globalName, bridge);
    } catch (e) {
      return `the checker is not available: ${e instanceof Error ? e.message : String(e)}`;
    }
  }

  /** The global: `shell.run` becomes `<global>.shell.run(...args)`, plus `finish` and `activity`. */
  /**
   * The deterministic mode (the workflow worker, T403): what would make a run of the same cells with the
   * same host answers differ is not there. No timers, `fetch`, `performance` or `crypto` on the context;
   * `Date.now()`, `new Date()` without a time and `Math.random()` throw; `import()` rejects (`runCell`).
   */
  private makeDeterministic(): void {
    for (const name of ["setTimeout", "clearTimeout", "setInterval", "clearInterval", "fetch", "Request", "Response", "performance", "crypto"]) {
      delete (this.context as Record<string, unknown>)[name];
    }
    vm.runInContext(
      `(() => {
        const refuse = (what) => () => { throw new Error(what + " is not available in a workflow: a run replayed after a restart would differ"); };
        Math.random = refuse("Math.random()");
        const RealDate = Date;
        globalThis.Date = new Proxy(RealDate, {
          construct(target, args, newTarget) {
            if (args.length === 0) refuse("new Date() without a time")();
            return Reflect.construct(target, args, newTarget);
          },
          apply() { return refuse("Date()")(); },
          get(target, key, receiver) {
            if (key === "now") return refuse("Date.now()");
            return Reflect.get(target, key, receiver);
          },
        });
      })()`,
      this.context,
    );
  }

  private makeGlobal(bindings: string[]): object {
    const root: Record<string, unknown> = Object.create(null);
    for (const binding of bindings) {
      const path = binding.split(".");
      if (!path.every((p) => IDENTIFIER.test(p)) || RESERVED.has(path[0]!)) throw new RpcError(-32602, `invalid binding: ${binding}`);
      let node = root;
      for (const segment of path.slice(0, -1)) node = (node[segment] ??= Object.create(null)) as Record<string, unknown>;
      node[path.at(-1)!] = (...args: unknown[]) => this.hostCall(binding, args);
    }
    root.finish = (result: unknown) => this.finish(result);
    root.activity = (kind: unknown, title: unknown, detail?: unknown) => this.activity(kind, title, detail);
    const freeze = (node: Record<string, unknown>) => {
      for (const value of Object.values(node)) if (typeof value === "object" && value !== null) freeze(value as Record<string, unknown>);
      Object.freeze(node);
    };
    freeze(root);
    return root;
  }

  // ---- Output and errors -------------------------------------------------------------------------

  /** The cell that the calling code belongs to (async-context aware when ModuleGraph exists). */
  private currentCell(): Cell | undefined {
    const graph = ModuleGraph?.current;
    return (graph && this.byGraph.get(graph)) ?? this.active;
  }

  private emit(cell: Cell | undefined, kind: "text" | "error", text: string): void {
    if (cell && !cell.done) {
      cell.output.append(text);
      cell.stream.append(text);
      return;
    }
    this.peer.notify("cell/output", { cellId: cell?.id, kind, text: text.slice(0, this.limits.outputChars), late: true });
  }

  /** Text written by cells through process.stdout/stderr or the main realm's console. */
  capture(text: string): void {
    this.emit(this.currentCell(), "text", text);
  }

  /** Uncaught errors that escaped a cell (process-level backstop). */
  backgroundError(kind: string, error: unknown): void {
    this.emit(this.currentCell(), "error", `[${kind}] ${this.describe(error)}\n`);
  }

  private makeConsole(): Record<string, (...args: unknown[]) => void> {
    const format = (args: unknown[]) => args.map((a) => (typeof a === "string" ? a : values.preview(a, this.limits.preview).text)).join(" ");
    const write = (prefix: string) => (...args: unknown[]) => this.capture(prefix + format(args) + "\n");
    return { log: write(""), info: write(""), debug: write(""), warn: write("[warn] "), error: write("[error] "), trace: write("[trace] "), dir: write("") };
  }

  private describe(error: unknown): string {
    if (isErrorLike(error)) {
      return typeof error.stack === "string" ? rewriteStack(error.stack, this.sources).stack : `${String(error.name ?? "Error")}: ${String(error.message)}`;
    }
    return `Uncaught ${values.preview(error, this.limits.preview).text}`;
  }

  // ---- The host bridge ---------------------------------------------------------------------------

  private contextError(message: string, extra: Record<string, unknown>): Error {
    return Object.assign(new this.ContextError(message), extra);
  }

  private async hostCall(binding: string, args: unknown[]): Promise<unknown> {
    const cell = this.currentCell();
    // Trailing undefined arguments were not given.
    let given = args.length;
    while (given > 0 && args[given - 1] === undefined) given--;
    // Arguments (a file's text, a command's input) are copied up to their own limit, beyond
    // inlineBytes; an older host sends none, and inlineBytes stands.
    const limit = this.limits.argumentBytes ?? this.limits.inlineBytes;
    let encoded: Value[];
    try {
      encoded = args.slice(0, given).map((arg) => values.encode(arg, limit, true));
    } catch (e) {
      const reason = e instanceof values.TooLarge ? `${e.bytes} bytes of JSON, more than the ${e.limit} a host call takes` : e instanceof Error ? e.message : String(e);
      throw this.contextError(`cannot pass an argument of ${binding}: ${reason}`, { code: "invalidArguments" });
    }
    // The cell's clock stops while the host answers: a person may be deciding a grant.
    const clock = cell && !cell.done ? cell.clock : undefined;
    clock?.pause();
    try {
      const result = (await this.peer.request("host/call", { cellId: cell?.id, binding, args: encoded }, cell?.calls.signal)) as Value;
      return values.decode(this.realm, result);
    } catch (e) {
      if (e instanceof RpcError) {
        const typed = e.data as HostCallError | undefined;
        throw this.contextError(e.message, { code: typed?.kind ?? String(e.code), data: e.data === undefined ? undefined : this.realm.fromJson(JSON.stringify(e.data)) });
      }
      if (e instanceof Cancelled) throw this.contextError(`${binding} was cancelled`, { code: "cancelled" });
      throw e;
    } finally {
      clock?.resume();
    }
  }

  private async finish(result: unknown): Promise<void> {
    const cell = this.currentCell();
    let encoded: Value;
    try {
      encoded = values.encode(result ?? null, this.limits.inlineBytes, true);
    } catch (e) {
      throw this.contextError(`cannot finish with this result: ${e instanceof Error ? e.message : String(e)}`, { code: "finishRejected" });
    }
    try {
      await this.peer.request("finish", { cellId: cell?.id, result: encoded }, cell?.calls.signal);
    } catch (e) {
      if (e instanceof RpcError) throw this.contextError(e.message, { code: "finishRejected", data: e.data === undefined ? undefined : this.realm.fromJson(JSON.stringify(e.data)) });
      throw e;
    }
    if (cell) cell.finished = true;
  }

  private activity(kind: unknown, title: unknown, detail?: unknown): void {
    if (typeof kind !== "string" || kind === "" || typeof title !== "string") throw new this.ContextError("activity(kind, title, detail?) takes a non-empty kind and a title");
    const cell = this.currentCell();
    const activity: Activity = { kind, title };
    if (detail !== undefined) {
      const encoded = values.encode(detail, this.limits.inlineBytes);
      if (encoded.kind === "inline") activity.detail = encoded.value;
    }
    const late = !cell || cell.done;
    if (cell && !late) {
      cell.stream.flush();
      cell.activities++;
    }
    this.peer.notify("cell/activity", { cellId: cell?.id, activity, late });
  }

  // ---- Cells -------------------------------------------------------------------------------------

  private transpile(code: string): { js: string } | { error: CellOutcome } {
    let js: string;
    try {
      js = this.transpiler.transformSync(code);
    } catch (e) {
      const first = (e as { errors?: unknown[] }).errors?.[0] ?? e;
      const pos = (first as { position?: { line?: number; column?: number; lineText?: string } }).position;
      const message = isErrorLike(first) ? String(first.message) : String(first);
      return { error: { kind: "syntaxError", message, line: pos?.line, column: pos?.column, lineText: pos?.lineText } };
    }
    // A line the parser joins to the one before it is refused like a syntax error: nothing runs.
    const slips = continuationSlips(code, (c) => this.transpiler.transformSync(c), js);
    const first = slips[0];
    if (first) return { error: { kind: "syntaxError", message: slipsMessage(slips), line: first.line, column: first.column, lineText: first.lineText } };
    return { js };
  }

  private runtimeError(error: unknown): CellOutcome {
    if (error instanceof Interrupt) return error.outcome;
    if (!isErrorLike(error)) {
      const text = values.preview(error, this.limits.preview).text;
      return { kind: "runtimeError", name: "Uncaught", message: text, stack: `Uncaught ${text}` };
    }
    const mapped = typeof error.stack === "string" ? rewriteStack(error.stack, this.sources) : { stack: String(error.message), top: undefined };
    const outcome: CellOutcome = { kind: "runtimeError", name: String(error.name ?? "Error"), message: String(error.message), stack: mapped.stack };
    if (typeof error.code === "string") outcome.code = error.code;
    if (mapped.top) outcome.location = mapped.top;
    return outcome;
  }

  async runCell(params: CellRun, signal: AbortSignal): Promise<CellResult> {
    const cellId = params.cellId;
    if (typeof cellId !== "string" || !CELL_ID.test(cellId)) throw failure({ kind: "invalidCellId", cellId: String(cellId) }, `invalid cell id ${cellId}`);
    if (this.cells.has(cellId)) throw failure({ kind: "duplicateCell", cellId }, `cell ${cellId} already ran`);
    if (this.active) throw failure({ kind: "busy", running: this.active.id }, `cell ${this.active.id} is running`);
    const t0 = performance.now();
    const cell = new Cell(cellId, this.limits.outputChars, (text) => this.peer.notify("cell/output", { cellId, kind: "text", text, late: false }), this.limits.overflowChars);
    this.cells.set(cellId, cell);
    this.active = cell;
    const onAbort = () => this.interrupt(cell, new Interrupt({ kind: "cancelled" }));
    signal.addEventListener("abort", onAbort, { once: true });
    const result = (outcome: CellOutcome, declared: string[]): CellResult => {
      cell.stream.flush();
      cell.done = true;
      cell.clock?.stop();
      signal.removeEventListener("abort", onAbort);
      if (this.active === cell) this.active = undefined;
      const answer: CellResult = {
        cellId,
        outcome,
        output: cell.output.take(),
        declared,
        finished: cell.finished,
        notified: cell.stream.sent + cell.activities,
        durationMs: Math.round(performance.now() - t0),
      };
      // A cell that stopped early leaves what it had not assigned yet `undefined` (replMode hoists its
      // declarations to `var`s before it runs).
      if (outcome.kind === "runtimeError" || outcome.kind === "timedOut" || outcome.kind === "cancelled") {
        const unassigned = declared.filter((name) => this.context[name] === undefined);
        if (unassigned.length > 0) answer.unassigned = unassigned;
      }
      return answer;
    };

    const transpiled = this.transpile(params.code);
    if ("error" in transpiled) return result(transpiled.error, []);
    const { js } = transpiled;
    const declared = hoistedNames(js);
    if (params.check) {
      const diagnostics = await this.diagnostics(cellId, params.code, declared);
      if (diagnostics.length > 0) return result({ kind: "typeError", diagnostics }, []);
      // Cancelled while it was being checked.
      if (cell.calls.signal.aborted) return result({ kind: "cancelled" }, []);
    }
    if (this.checker instanceof Checker) this.checker.record(cellId, params.code, declared);
    const filename = join(this.moduleBase, `cell-${cellId}.ts`);
    this.sources.set(filename, { cellId, source: params.code, js });
    if (ModuleGraph) {
      cell.graph = new ModuleGraph({ onError: (error, kind) => this.emit(cell, "error", `[${kind}] ${this.describe(error)}\n`) });
      this.byGraph.set(cell.graph, cell);
    }

    const timedOut = (): Interrupt => new Interrupt({ kind: "timedOut", afterMs: params.timeoutMs ?? 0 });
    // The cell's own time: host calls in flight do not count (CellClock).
    const clock = new CellClock(params.timeoutMs, () => this.interrupt(cell, timedOut()));
    cell.clock = clock;
    try {
      // A deterministic kernel imports nothing: `import()` rejects (no loader).
      const script = this.setup?.deterministic
        ? new vm.Script(js, { filename })
        : new vm.Script(js, { filename, importModuleDynamically: vm.constants.USE_MAIN_CONTEXT_DEFAULT_LOADER } as vm.ScriptOptions);
      // displayErrors: false keeps Node-style source excerpts of the transpiled code out of `stack`.
      const options = { displayErrors: false, ...(params.timeoutMs ? { timeout: params.timeoutMs } : {}) };
      const execute = () => script.runInContext(this.context, options) as { value: unknown } | Promise<{ value: unknown }>;
      const returned = cell.graph ? cell.graph.run(execute) : execute();
      clock.arm();
      const completion = await Promise.race([Promise.resolve(returned), cell.interrupted]);
      const value = completion?.value;
      if (value === undefined) return result({ kind: "completed" }, declared);
      this.outputs[cellId] = value;
      return result({ kind: "completed", value: values.info(value, this.limits.preview) }, declared);
    } catch (e) {
      if (isErrorLike(e) && e.code === "ERR_SCRIPT_EXECUTION_TIMEOUT") {
        this.interrupt(cell, timedOut());
        return result(timedOut().outcome, declared);
      }
      return result(this.runtimeError(e), declared);
    } finally {
      clock.stop();
    }
  }

  /** Disposes what the cell started, cancels its host calls and rejects its completion. */
  private interrupt(cell: Cell, reason: Interrupt): void {
    cell.interrupt(reason);
    cell.calls.abort();
    if (cell.graph) {
      cell.graph.dispose();
      this.byGraph.delete(cell.graph);
      cell.graph = undefined;
    }
  }

  private async diagnostics(cellId: string, code: string, declared: string[]): Promise<Diagnostic[]> {
    if (!(this.checker instanceof Checker)) return [{ line: 0, column: 0, code: "check", message: this.checker ?? "not initialized" }];
    return this.checker.check(cellId, code, declared);
  }

  /** `cell/check`: what does not parse, and type errors against the bridge and earlier cells. */
  async checkCell(params: CellCheck): Promise<Checked> {
    const cellId = params.cellId;
    if (typeof cellId !== "string" || !CELL_ID.test(cellId)) throw failure({ kind: "invalidCellId", cellId: String(cellId) }, `invalid cell id ${cellId}`);
    const transpiled = this.transpile(params.code);
    if ("error" in transpiled) {
      const e = transpiled.error;
      const at = e.kind === "syntaxError" ? { line: e.line ?? 0, column: e.column ?? 0, message: e.message } : { line: 0, column: 0, message: e.kind };
      return { diagnostics: [{ line: at.line, column: at.column, code: "syntax", message: at.message }] };
    }
    return { diagnostics: await this.diagnostics(cellId, params.code, hoistedNames(transpiled.js)) };
  }

  cancelCell(params: CellRef): { wasRunning: boolean } {
    const cell = this.cells.get(params.cellId);
    if (!cell) throw failure({ kind: "unknownCell", cellId: params.cellId }, `unknown cell ${params.cellId}`);
    const wasRunning = !cell.done;
    // Cancelling a finished cell still stops what it left running in the background.
    this.interrupt(cell, new Interrupt({ kind: "cancelled" }));
    return { wasRunning };
  }

  // ---- Values ------------------------------------------------------------------------------------

  private lookup(ref: ValueRef): unknown {
    if (ref.kind === "variable") {
      if (IDENTIFIER.test(ref.name) && ref.name in this.context && ref.name !== this.setup?.global) return this.context[ref.name];
    } else if (Object.hasOwn(this.outputs, ref.cellId)) {
      return this.outputs[ref.cellId];
    }
    throw failure({ kind: "notFound", ref }, ref.kind === "variable" ? `no variable ${ref.name}` : `no output of cell ${ref.cellId}`);
  }

  previewValue(params: PreviewParams): ValueInfo {
    return values.info(this.lookup(params.ref), params.limits ?? this.limits.preview);
  }

  encodeValue(params: EncodeParams): Value {
    const value = this.lookup(params.ref);
    try {
      return values.encode(value, params.maxBytes ?? this.limits.inlineBytes);
    } catch (e) {
      if (e instanceof values.TooLarge) throw failure({ kind: "tooLarge", bytes: e.bytes, limit: e.limit }, `the value has ${e.bytes} bytes of JSON, more than ${e.limit}`);
      if (e instanceof values.NotEncodable) throw failure({ kind: "notEncodable", type: e.typeName, reason: e.message }, `a ${e.typeName} cannot be encoded: ${e.message}`);
      throw e;
    }
  }

  /** `value/decode`: binds a value to a top-level variable, which later cells (and their checks) see. */
  decodeValue(params: DecodeParams): ValueInfo {
    const name = params.name;
    // A name a cell could not write, or one of the context's own (the bridge's global, `Out`,
    // `console`, …): replacing those would break every later cell.
    if (!IDENTIFIER.test(name) || RESERVED_WORDS.has(name) || this.builtins.has(name) || name === this.setup?.global) {
      throw failure({ kind: "invalidName", name }, `invalid name ${name}`);
    }
    const value = values.decode(this.realm, params.value);
    this.context[name] = value;
    if (this.checker instanceof Checker) this.checker.bind(name, params.type ?? declaredType(value));
    return values.info(value, this.limits.preview);
  }

  recall(params: RecallParams): ValueInfo {
    const value = values.decode(this.realm, params.value);
    this.outputs[params.cellId] = value;
    return values.info(value, this.limits.preview);
  }
}
