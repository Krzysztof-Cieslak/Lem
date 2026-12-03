// Writing an extension in TypeScript (spec §16.1–16.3): contribution types and hooks, methods with
// typed errors, activation, and the `Extension` value the server runs. It mirrors Lem.Sdk: a manifest
// declares, `activate` provides exactly what it declares (the host checks), and code runs in the
// extension's environment. Hook points belong to the host (or a native extension); a TypeScript
// extension names them with `Hook.gate`, `Hook.transform`, `Hook.observe` and `Hook.contribute` and the
// codec of what flows through them.

import { Codec, createCodec, type Validation, Validation as V } from "./codec.ts";
import type {
  AskOutcome,
  ContributedData,
  ContributionDecl,
  Decision as DecisionJson,
  GrantAsk,
  GrantCheck,
  GrantError,
  GrantQuery,
  GrantResolution,
  Manifest,
  MethodDecl,
  PackageInfo,
  ResolvedVariant,
} from "./generated/contracts.d.ts";
import type { Json } from "./json.ts";
import { decisionCodec, slotDeclCodec, transformSettings, type SlotDecl } from "./protocol.ts";
import { toJsonSchema } from "./schema.ts";

/**
 * The environment extension code runs in: its extension's id, the capabilities the host grants it,
 * and the caller's cancellation (`IExtensionEnv`). An extension's authority is this value.
 *
 * Every extension has the clock. `variants`, `packages` and `grants` work only if its manifest lists
 * them (`capabilities`); otherwise using them throws `CapabilityDenied`. They reach the host over the
 * connection (`host/*`), which answers with the extension's environment there.
 */
export interface ExtensionEnv {
  /** The id of the extension whose code runs. */
  readonly extension: string;
  /** Aborted when the host cancels the request, or the connection closes. */
  readonly signal: AbortSignal;
  /** The clock capability. */
  readonly clock: Clock;
  /** The extension's own variant slots (`variants`). */
  readonly variants: Variants;
  /** The extensions in effect and their data (`packages`). */
  readonly packages: Packages;
  /** Permissions, asked as the extension (`grants`). */
  readonly grants: Grants;
}

/** The capability names a manifest may list (`Capability`); the host refuses others. */
export const Capability = {
  clock: "clock",
  variants: "variants",
  packages: "packages",
  grants: "grants",
  /** Every name the host knows, sorted. */
  known: ["clock", "grants", "packages", "variants"] as readonly string[],
} as const;

/** Extension code used a capability its manifest does not list (`CapabilityDeniedException`). */
export class CapabilityDenied extends Error {
  constructor(
    readonly extension: string,
    readonly capability: string,
  ) {
    super(`${extension} has no capability ${capability}: list it in its manifest's capabilities`);
    this.name = "CapabilityDenied";
  }
}

/**
 * The extension's own variant slots, as the host resolved them (`IVariants`): read when it activated,
 * since the host's values do not change while it runs. Other slots are not there.
 */
export interface Variants {
  /** One of its slots, with its value and where it came from; `undefined` for other slots. */
  read(slot: string): ResolvedVariant | undefined;
  /** All its slots. */
  slots(): readonly ResolvedVariant[];
}

/** Why the packages capability did not list the contributions of a type (`PackagesError`). */
export type PackagesError = { readonly kind: "unknownType"; readonly type: string } | { readonly kind: "notData"; readonly type: string; readonly contributionKind: string };

/** The extensions in effect and the data contributions of a type (`IPackages`). */
export interface Packages {
  /** The active extensions, in admission order. */
  list(): Promise<PackageInfo[]>;
  /** The data contributions of a type in effect, as JSON, in registration order. */
  data(type: string): Promise<MethodResult<ContributedData[], PackagesError>>;
}

/**
 * Permissions (`IGrants`): checks and requests, never grants. Requests name the extension as the
 * requester (the host sets it), and it waits for and withdraws only its own requests.
 */
export interface Grants {
  check(query: GrantQuery): Promise<MethodResult<GrantCheck, GrantError>>;
  request(ask: GrantAsk): Promise<MethodResult<AskOutcome, GrantError>>;
  await(request: string): Promise<MethodResult<GrantResolution, GrantError>>;
  withdraw(request: string, reason: string): Promise<MethodResult<null, GrantError>>;
}

/** Capabilities that throw `CapabilityDenied` on use: what an extension gets for what its manifest does not list. */
export function deniedCapabilities(extension: string): { variants: Variants; packages: Packages; grants: Grants } {
  const denied = (capability: string) => () => {
    throw new CapabilityDenied(extension, capability);
  };
  const denyAsync = (capability: string) => async () => {
    throw new CapabilityDenied(extension, capability);
  };
  return {
    variants: { read: denied(Capability.variants), slots: denied(Capability.variants) },
    packages: { list: denyAsync(Capability.packages), data: denyAsync(Capability.packages) },
    grants: {
      check: denyAsync(Capability.grants),
      request: denyAsync(Capability.grants),
      await: denyAsync(Capability.grants),
      withdraw: denyAsync(Capability.grants),
    },
  };
}

/** The environment of an extension with the clock only, e.g. to test its activation. */
export function basicEnv(extension: string, signal: AbortSignal = new AbortController().signal, clock: Clock = systemClock): ExtensionEnv {
  return { extension, signal, clock, ...deniedCapabilities(extension) };
}

/** The current time, as the clock capability gives it. */
export interface Clock {
  now(): Date;
}

/** The system clock. */
export const systemClock: Clock = { now: () => new Date() };

/**
 * The kinds of contribution types a TypeScript extension contributes to (spec §16.3): data, hooks, and
 * code that stays in its process (an extension runtime).
 */
export type ContributionKind = "data" | "gate" | "transform" | "observe" | "code";

/** How an extension process runs a contribution's code for the host: JSON in, JSON out. */
export type Serve = (input: unknown, env: ExtensionEnv) => Promise<Validation<Json>>;

/**
 * A contribution type: a typed key named by the host (`gate:model-egress`, `sample.word`), and how its
 * values cross to the host: their JSON form (`toJson`) and, for code, how this process serves it.
 */
export interface ContributionType<T> {
  readonly name: string;
  readonly kind: ContributionKind;
  /** The JSON form of a value: a data value, or code's settings (a transform's priority). */
  toJson(value: T): Json | undefined;
  /** How this process serves a value's code; `undefined` for data. */
  readonly serve: ((value: T) => Serve) | undefined;
}

/** A gate: decides about an intent; gates combine Deny > Ask > Allow, and a gate that fails denies. */
export interface Gate<I> {
  check(intent: I, env: ExtensionEnv): Decision | Promise<Decision>;
}

/** A transform: rewrites a value. Lower priorities run first; one that fails fails the pipeline. */
export interface Transform<T> {
  readonly priority: number;
  apply(value: T, env: ExtensionEnv): T | Promise<T>;
}

/** An observer: sees events; it cannot change them, and its failures are reported, never propagated. */
export interface Observer<E> {
  observe(event: E, env: ExtensionEnv): void | Promise<void>;
}

/** What a gate decides: allow, ask a human, or deny (the generated type). */
export type Decision = DecisionJson;

export const Decision = {
  allow: { decision: "allow" } as Decision,
  ask(reason: string): Decision {
    return { decision: "ask", reason };
  },
  deny(reason: string): Decision {
    return { decision: "deny", reason };
  },
};

export const Transform = {
  /** A transform from a pure function. */
  ofFunction<T>(priority: number, apply: (value: T) => T): Transform<T> {
    return { priority, apply: (value) => apply(value) };
  },
};

function serving<T>(codec: Codec<T>, run: (value: T, env: ExtensionEnv) => Promise<Json>): Serve {
  return async (input, env) => {
    const decoded = codec.decode(input);
    return decoded.ok ? V.ok(await run(decoded.value, env)) : decoded;
  };
}

/** Hook points (spec §16.3), named as the host defines them; the names carry the kind. */
export const Hook = {
  /** Gates on intents: the host sends the intent, the gate answers a `Decision`. */
  gate<I>(point: string, intent: Codec<I>): ContributionType<Gate<I>> {
    return {
      name: "gate:" + point,
      kind: "gate",
      toJson: () => undefined,
      serve: (gate) => serving(intent, async (value, env) => decisionCodec.encode(await gate.check(value, env))),
    };
  },
  /** Transforms of values; their priority is their JSON form. */
  transform<T>(point: string, value: Codec<T>): ContributionType<Transform<T>> {
    return {
      name: "transform:" + point,
      kind: "transform",
      toJson: (transform) => transformSettings.encode({ priority: transform.priority }),
      serve: (transform) => serving(value, async (current, env) => value.encode(await transform.apply(current, env))),
    };
  },
  /** Observers of events. */
  observe<E>(point: string, event: Codec<E>): ContributionType<Observer<E>> {
    return {
      name: "observe:" + point,
      kind: "observe",
      toJson: () => undefined,
      serve: (observer) =>
        serving(event, async (value, env) => {
          await observer.observe(value, env);
          return null;
        }),
    };
  },
  /** Data, concatenated across extensions. */
  contribute<T>(name: string, item: Codec<T>): ContributionType<T> {
    return { name, kind: "data", toJson: (value) => item.encode(value), serve: undefined };
  },
};

/** What a goal's extension check gets: the workspace and the check's settings from the goal. */
export interface GoalCheckInput {
  readonly workspace: string;
  readonly settings: Json;
}

/** What a goal's extension check answers: whether it passed, and what the worker reads. */
export interface GoalCheckOutput {
  readonly passed: boolean;
  readonly summary: string;
}

/**
 * A check goals can name (`goal-check`, spec §8.2): goals refer to it as `{ kind: "check", check: "<id>" }`.
 * The harness runs it after each iteration; the worker never calls it.
 */
export interface GoalCheck {
  readonly description: string;
  run(input: GoalCheckInput, env: ExtensionEnv): GoalCheckOutput | Promise<GoalCheckOutput>;
}

const goalCheckInput: Codec<GoalCheckInput> = Codec.record({
  workspace: Codec.string,
  settings: Codec.withDefault(Codec.json, null),
});

const goalCheckOutput: Codec<GoalCheckOutput> = Codec.record({
  passed: Codec.bool,
  summary: Codec.withDefault(Codec.string, ""),
});

/** Checks of goals an extension contributes (`goal-check`), the same as F# extensions' (`GoalChecks`). */
export const GoalChecks = {
  contributionType: {
    name: "goal-check",
    kind: "code",
    toJson: (check) => ({ description: check.description }),
    serve: (check) => serving(goalCheckInput, async (input, env) => goalCheckOutput.encode(await check.run(input, env))),
  } as ContributionType<GoalCheck>,
};

/** What an extension node is asked to do: its settings (templates filled in), and where it runs. */
export interface WorkflowNodeCall {
  /** The workflow run's id. */
  readonly run: string;
  /** The node's step id in the run (`review`, `impl/2/review`). */
  readonly node: string;
  /** The workspace the node works in (absolute; an isolated node's copy). */
  readonly workspace: string;
  readonly settings: Json;
}

/** A node's value, or why it failed. */
export type WorkflowNodeResult = { readonly value: Json } | { readonly error: string };

/**
 * A node kind an extension contributes to workflows (`workflow-node`, T304c): `{ node: "<id>", settings }` in a
 * workflow runs it as a durable step. `settings` and `output` are JSON Schemas (types, properties, required,
 * items, enum), so workflows are checked when they load.
 */
export interface WorkflowNodeKind {
  readonly description: string;
  readonly settings?: Json;
  readonly output?: Json;
  run(call: WorkflowNodeCall, env: ExtensionEnv): WorkflowNodeResult | Promise<WorkflowNodeResult>;
}

/** A workflow file to compile. */
export interface WorkflowSource {
  readonly path: string;
  readonly text: string;
}

/** A compiled workflow (its IR), or the problems that stop it. */
export type WorkflowCompiled = { readonly workflow: Json } | { readonly problems: readonly string[] };

/**
 * A format of workflow files an extension contributes (`workflow-format`, T304c): files whose name ends with one
 * of `extensions` are compiled to the workflow IR and join the catalog.
 */
export interface WorkflowFormatter {
  readonly description: string;
  readonly extensions: readonly string[];
  compile(source: WorkflowSource, env: ExtensionEnv): WorkflowCompiled | Promise<WorkflowCompiled>;
}

const workflowNodeCall: Codec<WorkflowNodeCall> = Codec.record({
  run: Codec.string,
  node: Codec.string,
  workspace: Codec.string,
  settings: Codec.withDefault(Codec.json, {}),
});

const workflowSource: Codec<WorkflowSource> = Codec.record({ path: Codec.string, text: Codec.string });

/** Workflow node kinds an extension contributes (`workflow-node`), the same as F# extensions' (`WorkflowNodes`). */
export const WorkflowNodes = {
  contributionType: {
    name: "workflow-node",
    kind: "code",
    toJson: (kind) => ({
      description: kind.description,
      ...(kind.settings === undefined ? {} : { settings: kind.settings }),
      ...(kind.output === undefined ? {} : { output: kind.output }),
    }),
    serve: (kind) =>
      serving(workflowNodeCall, async (call, env) => {
        const result = await kind.run(call, env);
        return "error" in result ? { error: result.error } : { value: result.value };
      }),
  } as ContributionType<WorkflowNodeKind>,
};

/** Workflow formats an extension contributes (`workflow-format`), the same as F# extensions' (`WorkflowFormats`). */
export const WorkflowFormats = {
  contributionType: {
    name: "workflow-format",
    kind: "code",
    toJson: (format) => ({ description: format.description, extensions: [...format.extensions] }),
    serve: (format) =>
      serving(workflowSource, async (source, env) => {
        const result = await format.compile(source, env);
        return "problems" in result ? { problems: [...result.problems] } : { workflow: result.workflow };
      }),
  } as ContributionType<WorkflowFormatter>,
};

/** A kind of safe output (`safe-output-kind`, T405): what a workflow may ask a system outside to do, provider-neutral (intent and result JSON Schemas). */
export interface SafeOutputKind {
  readonly description: string;
  readonly intent: Json;
  readonly result: Json;
}

/** One recorded intent, as an applier is asked about it. */
export interface SafeOutputCall {
  readonly kind: string;
  readonly intent: Json;
  /** `host/owner/repo` (a git remote, normalized) or a named target. */
  readonly target: string;
  /** `<run>/outputs/<kind>/<n>`: applying again with the same key does nothing new. */
  readonly key: string;
  /** The workspace the workflow worked in (absolute). */
  readonly workspace: string;
}

/** An applier's answer: a value, or why it failed. */
export type SafeOutputResult<T> = { readonly value: T } | { readonly error: string };

/**
 * What carries out safe outputs for a system (`safe-output-applier`, T405, privileged): the kinds it handles, the
 * targets it serves (globs over `host/owner/repo`), and validate (problems), preview (Markdown) and apply (the result,
 * idempotent by `key`). The same as F# extensions' (`SafeOutputAppliers`).
 */
export interface SafeOutputApplier {
  readonly description: string;
  readonly kinds: readonly string[];
  readonly targets: readonly string[];
  validate(call: SafeOutputCall, env: ExtensionEnv): Promise<SafeOutputResult<readonly string[]>>;
  preview(call: SafeOutputCall, env: ExtensionEnv): Promise<SafeOutputResult<string>>;
  apply(call: SafeOutputCall, env: ExtensionEnv): Promise<SafeOutputResult<Json>>;
}

const safeOutputCall: Codec<SafeOutputCall> = Codec.record({
  kind: Codec.string,
  intent: Codec.json,
  target: Codec.string,
  key: Codec.string,
  workspace: Codec.string,
});

const safeOutputRequest: Codec<{ readonly op: string; readonly input: SafeOutputCall }> = Codec.record({
  op: Codec.string,
  input: safeOutputCall,
});

/** Safe-output kinds an extension contributes (`safe-output-kind`), the same as F# extensions' (`SafeOutputKinds`). */
export const SafeOutputKinds = {
  contributionType: {
    name: "safe-output-kind",
    kind: "data",
    toJson: (kind) => ({ description: kind.description, intent: kind.intent, result: kind.result }),
    serve: undefined,
  } as ContributionType<SafeOutputKind>,
};

/** Safe-output appliers an extension contributes (`safe-output-applier`), the same as F# extensions' (`SafeOutputAppliers`). */
export const SafeOutputAppliers = {
  contributionType: {
    name: "safe-output-applier",
    kind: "code",
    toJson: (applier) => ({
      description: applier.description,
      kinds: [...applier.kinds],
      targets: [...applier.targets],
    }),
    serve: (applier) =>
      serving(safeOutputRequest, async (request, env) => {
        const answer: SafeOutputResult<Json> =
          request.op === "validate"
            ? await applier.validate(request.input, env).then((r) => ("error" in r ? r : { value: [...r.value] }))
            : request.op === "preview"
              ? await applier.preview(request.input, env)
              : request.op === "apply"
                ? await applier.apply(request.input, env)
                : { error: "op: one of validate, preview, apply" };
        return "error" in answer ? { error: answer.error } : { value: answer.value };
      }),
  } as ContributionType<SafeOutputApplier>,
};

/** What a workspace-copy provider is asked to copy: the enclosing workspace and the workflow's settings. */
export interface CopySource {
  readonly key: string;
  readonly label: string;
  readonly run: string;
  /** The enclosing workspace's directory (absolute, on the host's machine). */
  readonly workspace: string;
  readonly settings: Json;
}

/** A copy made: a local directory, and/or environment spec members laid over the workspace's, and state. */
export interface CopyMade {
  readonly directory?: string;
  readonly environment?: Json;
  readonly state: Json;
}

/** A copy whose work ended. */
export interface CopyHeld {
  readonly key: string;
  readonly run: string;
  readonly state: Json;
  readonly settings: Json;
  readonly directory?: string;
}

/** What the work in a copy changed, in the provider's own terms. */
export interface CopyChanges {
  readonly changes: Json;
  readonly files: readonly string[];
  readonly summary: string;
}

/** Bringing a copy's changes into a workspace. */
export interface CopyMerge {
  readonly copy: CopyHeld;
  readonly changes: Json;
  readonly workspace: string;
}

/** How a merge went. */
export type CopyMerged =
  | { readonly result: "applied" }
  | { readonly result: "conflict"; readonly message: string; readonly files: readonly string[]; readonly forResolver: string };

/**
 * A provider of workspace copies (`workspace-copy`, T304d): how an isolated workflow node gets its own copy
 * of the workspace (a lane, a sandbox, a remote machine) and how its changes come back. The host orders
 * merges, calls the resolver on a conflict, and records every call.
 */
export interface WorkspaceCopy {
  readonly description: string;
  prepare(source: CopySource, env: ExtensionEnv): CopyMade | Promise<CopyMade>;
  collect(copy: CopyHeld, env: ExtensionEnv): CopyChanges | Promise<CopyChanges>;
  merge(merge: CopyMerge, env: ExtensionEnv): CopyMerged | Promise<CopyMerged>;
  /** `kept`: the changes were not merged (a conflict, or `merge: "none"`). */
  discard(copy: CopyHeld, kept: boolean, env: ExtensionEnv): void | Promise<void>;
}

const copyHeld: Codec<CopyHeld> = Codec.record({
  key: Codec.string,
  run: Codec.string,
  state: Codec.withDefault(Codec.json, null),
  settings: Codec.withDefault(Codec.json, null),
  directory: Codec.optional(Codec.string),
});

const copyCodecs = {
  source: Codec.record({
    key: Codec.string,
    label: Codec.withDefault(Codec.string, ""),
    run: Codec.string,
    workspace: Codec.string,
    settings: Codec.withDefault(Codec.json, null),
  }) as Codec<CopySource>,
  held: copyHeld,
  merge: Codec.record({ copy: copyHeld, changes: Codec.withDefault(Codec.json, null), workspace: Codec.string }) as Codec<CopyMerge>,
  discard: Codec.record({ copy: copyHeld, kept: Codec.withDefault(Codec.bool, false) }),
};

const copyCall = Codec.record({ op: Codec.string, input: Codec.withDefault(Codec.json, null) });

/** Workspace-copy providers an extension contributes, the same as F# extensions' (`WorkspaceCopies`). */
export const WorkspaceCopies = {
  contributionType: {
    name: "workspace-copy",
    kind: "code",
    toJson: (copy) => ({ description: copy.description }),
    serve: (copy) =>
      serving(copyCall, async ({ op, input }, env) => {
        const decode = <T>(codec: Codec<T>): T => {
          const decoded = codec.decode(input);
          if (!decoded.ok) throw new TypeError(`workspace-copy ${op}: ${JSON.stringify(decoded.issues)}`);
          return decoded.value;
        };
        switch (op) {
          case "prepare":
            return (await copy.prepare(decode(copyCodecs.source), env)) as unknown as Json;
          case "collect":
            return (await copy.collect(decode(copyCodecs.held), env)) as unknown as Json;
          case "merge":
            return (await copy.merge(decode(copyCodecs.merge), env)) as unknown as Json;
          case "discard": {
            const { copy: held, kept } = decode(copyCodecs.discard);
            await copy.discard(held, kept, env);
            return null;
          }
          default:
            throw new TypeError(`workspace-copy: unknown op ${op}`);
        }
      }),
  } as ContributionType<WorkspaceCopy>,
};

/** Variant slots an extension declares (`variant-slot`): enumerated, with their choices. */
export const VariantSlots = {
  contributionType: Hook.contribute<SlotDecl>("variant-slot", slotDeclCodec),
};

/** A contribution with its type erased: what an activation provides. */
export interface Contribution {
  readonly type: string;
  readonly id: string;
  readonly kind: ContributionKind;
  /** Its JSON form, sent to the host on activation. */
  readonly json: Json | undefined;
  /** How this process runs its code; `undefined` for data and for code that stays in its process. */
  readonly serve: Serve | undefined;
  /** The value as it was contributed, for this process (the server finds extension runtimes by it). */
  readonly value: unknown;
}

/** A contribution of a value under a type, with an id unique for the type. */
export function contribution<T>(type: ContributionType<T>, id: string, value: T): Contribution {
  return { type: type.name, id, kind: type.kind, json: type.toJson(value), serve: type.serve?.(value), value };
}

/** A method's outcome: its result, or one of its typed errors. */
export type MethodResult<R, E> = { readonly ok: true; readonly value: R } | { readonly ok: false; readonly error: E };

export function ok<R>(value: R): MethodResult<R, never> {
  return { ok: true, value };
}

export function err<E>(error: E): MethodResult<never, E> {
  return { ok: false, error };
}

/** Why an implemented method gave no result: its params did not decode, or a typed error. */
export type MethodFailure =
  | { readonly kind: "invalidParams"; readonly issues: import("./codec.ts").Issue[] }
  | { readonly kind: "failed"; readonly message: string; readonly data: Json };

/** An implemented method with its types erased. A method that throws is a defect. */
export interface MethodImpl {
  readonly name: string;
  invoke(params: unknown, env: ExtensionEnv): Promise<{ ok: true; result: Json } | { ok: false; failure: MethodFailure }>;
}

const noError: Codec<never> = createCodec<never>(
  { kind: "anyOf", schemas: [], description: "This method has no typed errors." },
  () => null,
  () => V.fail([{ path: [], message: "this method has no typed errors" }]),
);

/**
 * A method of an extension's RPC contract (`ExtMethod`): its name and the codecs of its params, result
 * and typed errors. One value declares it in the manifest and implements it.
 */
export class ExtMethod<P, R, E> {
  private constructor(
    readonly name: string,
    readonly description: string | undefined,
    readonly params: Codec<P>,
    readonly result: Codec<R>,
    readonly error: Codec<E>,
    readonly message: (error: E) => string,
  ) {}

  /** A method without typed errors. Names are camelCase segments separated by `/`. */
  static define<P, R>(name: string, params: Codec<P>, result: Codec<R>): ExtMethod<P, R, never> {
    return new ExtMethod(name, undefined, params, result, noError, () => "no error");
  }

  describe(description: string): ExtMethod<P, R, E> {
    return new ExtMethod(this.name, description, this.params, this.result, this.error, this.message);
  }

  /** Gives the method typed errors: its expected failures, with the text the host shows for each. */
  withErrors<E2>(error: Codec<E2>, message: (error: E2) => string): ExtMethod<P, R, E2> {
    return new ExtMethod(this.name, this.description, this.params, this.result, error, message);
  }

  /** The method's entry in the manifest, with JSON Schemas of its params and result. */
  declare(): MethodDecl {
    const decl: MethodDecl = { name: this.name };
    if (this.description !== undefined) decl.description = this.description;
    decl.params = toJsonSchema(this.params.schema);
    decl.result = toJsonSchema(this.result.schema);
    return decl;
  }

  /** Implements the method. Params that do not decode never reach `handle`. */
  handle(handle: (params: P, env: ExtensionEnv) => MethodResult<R, E> | Promise<MethodResult<R, E>>): MethodImpl {
    const method = this;
    return {
      name: this.name,
      async invoke(params, env) {
        const decoded = method.params.decode(params);
        if (!decoded.ok) return { ok: false, failure: { kind: "invalidParams", issues: decoded.issues } };
        const outcome = await handle(decoded.value, env);
        return outcome.ok
          ? { ok: true, result: method.result.encode(outcome.value) }
          : { ok: false, failure: { kind: "failed", message: method.message(outcome.error), data: method.error.encode(outcome.error) } };
      },
    };
  }
}

/** What an activated extension provides: exactly what its manifest declares, and how to stop it. */
export interface Activation {
  readonly contributions: readonly Contribution[];
  readonly methods: readonly MethodImpl[];
  /** Releases what activation acquired. */
  deactivate?(env: ExtensionEnv): void | Promise<void>;
}

/** An extension: its manifest, and the activation that builds its contributions and methods. */
export interface Extension {
  readonly manifest: Manifest;
  activate(env: ExtensionEnv): Activation | Promise<Activation>;
}

/**
 * What an extension runtime is asked to activate (`ActivationRequest`): a package whose manifest names
 * the runtime, the package's directory on the host, and the environment the package's code runs in
 * (its own, not the runtime's: an extension's authority is its environment).
 */
export interface ActivationRequest {
  readonly manifest: Manifest;
  /** The package directory, absent when the host has none to give. */
  readonly root: string | undefined;
  /** The environment of the package's extension. */
  readonly environment: ExtensionEnv;
}

/**
 * An extension runtime (spec §16.1 `ExtensionRuntime`): loads packages whose manifest names it, e.g.
 * `bun` from the Bun extension host. Contributed under `ExtensionRuntimes.contributionType` with the
 * runtime's name as the contribution id; the host then activates those packages through this process
 * (`extension/activate` with the manifest and the package directory), and their code runs here.
 */
export interface ExtensionRuntime {
  /**
   * Loads and activates a package in its own environment (`request.environment`); `env` is the
   * runtime's. An expected failure (the package cannot be loaded) is `err(reason)`, which the host
   * reports as a failed activation; throwing is a defect.
   */
  activate(request: ActivationRequest, env: ExtensionEnv): Promise<MethodResult<Activation, string>>;
}

/** The extension system's contribution types a TypeScript extension contributes to. */
export const ExtensionRuntimes = {
  /** Extension runtimes, by name (the contribution id). Privileged: only trusted sources contribute one. */
  contributionType: {
    name: "extension-runtime",
    kind: "code",
    toJson: () => undefined,
    serve: undefined,
  } as ContributionType<ExtensionRuntime>,
};

/** Typed helpers to write a manifest's declarations (`Declare`). */
export const Declare = {
  /** Declares a contribution of a type with an id. */
  contribution<T>(type: ContributionType<T>, id: string): ContributionDecl {
    return { type: type.name, id };
  },
  /** Declares a data contribution with its value, for declarative manifests. */
  value<T>(type: ContributionType<T>, id: string, value: T): ContributionDecl {
    const json = type.toJson(value);
    return json === undefined ? { type: type.name, id } : { type: type.name, id, value: json };
  },
  /** Declares a method of the RPC contract. */
  method<P, R, E>(method: ExtMethod<P, R, E>): MethodDecl {
    return method.declare();
  },
};

/**
 * What an activation is missing or adds compared with the manifest, as the host checks it
 * (`extension.mismatch`): empty when it provides exactly what the manifest declares.
 */
export function activationMismatches(manifest: Manifest, activation: Activation): string[] {
  const key = (type: string, id: string) => type + "/" + id;
  const declared = new Set((manifest.contributions ?? []).map((c) => key(c.type, c.id)));
  const provided = new Set(activation.contributions.map((c) => key(c.type, c.id)));
  const declaredMethods = new Set((manifest.rpc?.methods ?? []).map((m) => m.name));
  const providedMethods = new Set(activation.methods.map((m) => m.name));
  return [
    ...[...declared].filter((c) => !provided.has(c)).map((c) => `declared but not provided: ${c}`),
    ...[...provided].filter((c) => !declared.has(c)).map((c) => `provided but not declared: ${c}`),
    ...[...declaredMethods].filter((m) => !providedMethods.has(m)).map((m) => `method declared but not provided: ${m}`),
    ...[...providedMethods].filter((m) => !declaredMethods.has(m)).map((m) => `method provided but not declared: ${m}`),
  ];
}
