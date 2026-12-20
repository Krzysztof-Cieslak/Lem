# Module spec: the public SDKs (`Lem.Sdk`, `Lem.Sdk.Process`, `@lem/sdk`)

Spec: §16.1 (SDKs at launch: `Lem.Sdk` and `@lem/sdk`; other languages via raw JSON-RPC), §16.2–16.4,
§4.1 (TypeScript authors use `@lem/sdk` codecs that produce the same `Schema`), §7.2, §17 (generated
types), §20 (naming). Task: T109.
Code: [`src/Lem.Sdk`](../../src/Lem.Sdk), [`src/Lem.Sdk.Process`](../../src/Lem.Sdk.Process),
[`packages/sdk`](../../packages/sdk) (`@lem/sdk`), the samples
[`extensions/Lem.Ext.Sample`](../../extensions/Lem.Ext.Sample) and
[`packages/sample-extension`](../../packages/sample-extension), and
[`scripts/packages.ts`](../../scripts/packages.ts).
Tests: `tests/Lem.Sdk.Tests`, `tests/Lem.Sdk.Process.Tests` (the protocol's messages, the generated
TypeScript, the cross-language fixtures), `tests/Lem.Extensions.Tests` (architecture, transport parity,
server conformance), `bun test` in `packages/sdk` and `packages/sample-extension`.

An extension sees the host only through a public SDK. Built-ins are bundled extension packages that use
the same SDKs as third-party ones (spec §1 principle 9, §16.4). This spec says what each SDK exposes, how
they are packaged and versioned, and how to write an extension with them. The extension system itself
(manifests, the registry, hooks, runtimes, the protocol) is [extensions.md](extensions.md).

## What is public

| Package | Project | Who uses it | Contents |
|---|---|---|---|
| `<Name>.Sdk` (`Product.nugetPackage "Sdk"`) | `src/Lem.Sdk` | every F# extension; the core | manifests, contribution types, the hook algebra, extension methods, `Extension`, `ExtensionRuntime`, `IExtensionEnv` and `BasicExtensionEnv`, the extension capabilities (`Capability`, `HostServices`, `ExtensionCapabilities`, `IPackages`, `CapabilityDeniedException`), the `RemotePeer` shape, components, runtimes, interpreters (`InterpreterProvider`, [interpreters.md](interpreters.md)), environment providers (`EnvProvider`, `IProviderEnv`, specs and leases, [environments.md](environments.md)), sandbox drivers (`SandboxDriver`, `ISandboxEnv`, `SandboxPolicy`, `SandboxOverrides`, [sandbox.md](sandbox.md)), variant slots (`VariantSlots`), the chat wire contract, the model-egress hook points and `ModelAccess` ([models.md](models.md)), content exclusions (`ContentExclusions`, [egress.md](egress.md)), the grants capability (`IGrants`), `GrantStore` and the grants' contribution types ([grants.md](grants.md)), `LedgerStore` (with `ScopeQuery`, `LedgerCursor`, `LedgerPage`), its providers (`LedgerStoreProvider`, opened at a `LedgerStoreSite` in `ILedgerStoreEnv`/`LedgerStoreEnv`: the extension's environment with the host's files and shell, [ledger.md](ledger.md)) and their contribution type (`ledger-store`, privileged), the `IdentityProvider` contract and its contribution type ([identity.md](identity.md)), service credentials (`AuthMethod`, `CredentialStore` and `CredentialStoreDef`, `SecretSource`, their environments `IAuthEnv`, `IStoreEnv`, `ISecretSourceEnv` and contribution types, [auth.md](auth.md)) |
| `<Name>.Prelude`, `.Contracts`, `.Contracts.TypeScript`, `.Effects`, `.Variants`, `.Models`, `.Grants`, `.Ledger`, `.Identity` | exposed by `Lem.Sdk` | through `Lem.Sdk` | `Product`; JSON, `Schema` and codecs; TypeScript declarations from schemas; `Eff` and the capabilities (`IHttp`, and for service credentials `IKeyring`, `IPrivateFiles`, `IHostVariables`, `SecretText`); variant slots and `IVariants`; the canonical chat model, `ILlm` and cassettes; the grants log's model (actions, patterns, grants, requests, the effective rules); the decision ledger's model (decisions, stored events and their hashes, the decision machine's functions); principals (ids, roles, credentials, `initialize`'s identity members) |
| `<Name>.Sdk.Process` (`Product.nugetPackage "Sdk.Process"`) | `src/Lem.Sdk.Process` | F# extensions that run as their own process; the core (the protocol's messages) | `ExtensionProtocol` (messages and codecs), `ExtensionServer`, `ExtensionProcess.run` |
| `<Name>.Rpc`, `.Effects.Live` | exposed by `Lem.Sdk.Process` | through it | the JSON-RPC engine and transports; the real interpreters a process's `main` (a composition root) uses |
| `@<name>/sdk` (`Product.npmPackage "sdk"`) | `packages/sdk` | TypeScript extensions (and the Bun extension host, `packages/exthost-bun`) | codecs, the generated contract types, the extension API, the protocol's server |

- **Built-ins** (`extensions/`) reference `src/Lem.Sdk` and nothing else, and their compiled assemblies
  reference only `sdkSurface` (`Lem.Sdk`, `Lem.Prelude`, `Lem.Contracts`, `Lem.Contracts.TypeScript`,
  `Lem.Effects`, `Lem.Variants`, `Lem.Models`, `Lem.Grants`, `Lem.Ledger`, `Lem.Identity`, `FSharp.Core`) and the base class library. `ArchitectureTests` checks both, and that `Lem.Sdk` and
  `Lem.Sdk.Process` reference only their surfaces (`processSdkSurface` adds `Lem.Sdk.Process`, `Lem.Rpc`,
  `Lem.Effects.Live`). Widening a surface is a deliberate edit of those sets and of this table.
- **Not public:** `Lem.Extensions` (the registry, catalog, runtimes, bootstrap), `Lem.Machines(.Host)`,
  `Lem.Store`, `Lem.Kernel`, `Lem.Interpreters`, `Lem.Components`, `Lem.Transport.Http`, the CLI. Kernels
  are not extensions' code: an interpreter extension (`lem.interpreter.bun-ts`) contributes an
  `InterpreterProvider` (data and pure functions); its kernel is a process that speaks the kernel
  protocol, launched by the core (`Lem.Interpreters`).
  When machines become a contribution type, `Lem.Machines` (FSharp.Core only) joins `sdkSurface`.

### Decisions

- **`Lem.Sdk.Process` is its own package.** A built-in runs in the binary and must not see the RPC
  engine; a process extension needs it. Putting the protocol's server in `Lem.Sdk` would widen every
  extension's surface with `Lem.Rpc` and the live interpreters. The protocol's messages live with the
  server (the host references `Lem.Sdk.Process` for them), so both sides use one definition.
- **`Lem.Models` is exposed** (T118): wire adapters and provider definitions are extensions' contributions
  (spec §10.1, §16.2), so the canonical model they translate is public. It is pure and references only
  Prelude, Contracts and Effects.
- **`Lem.Contracts.TypeScript` is exposed** (T117): an interpreter generates its kernel's declarations
  from the bindings' schemas (`InterpreterProvider.Bindings`), host-side, and the TypeScript one needs
  the generator. It is pure and references only Contracts.
- **The bun-ts kernel keeps its own JSON-RPC peer** rather than `@lem/sdk`'s: the kernel protocol frames
  every message on a line of its own after stray bytes, and the kernel ships as a few flat TypeScript
  files carried in the binary, without dependencies.
- **`Lem.Grants` is exposed** (T123): extensions request permissions (`IGrants`), add actions to the
  vocabulary and contribute grant stores and policy (spec §13.2, §16.2), so the grants log's model is
  public. It is pure, references only Contracts and Identity (Fable: clients fold the log with it), and
  its host side (the actor, the host-local store, the service, the `grants/*` methods) stays in
  `Lem.Grants.Host`, which is not public.
- **`Lem.Ledger` is exposed** (T301b): ledger stores are extensions' contributions (`LedgerStore`,
  spec §12.5, §16.2: the git store `lem.ledger.git`, T302), so the ledger's model is public. It is pure,
  references only Contracts and Identity (Fable: clients fold decisions with it), and keeps its own
  `LedgerRef` rather than the machine host's `EventRef`, so `Lem.Machines` stays private; the machine
  record, the actor, the working store and the service are in `Lem.Ledger.Host`, which is not public.
  The protocol types a client reads (`DecisionSummary`, `DecisionView`, `GitStatus`: where a decision's
  history in the git store is now, T302g) are in `Lem.Ledger` too; a store needs none of them: comparing git
  with the working store is the host's (`GitSync.compare`), not the `LedgerStore` contract's, so T302g changed
  no SDK type a store implements and `Versions.Sdk` stays `0.2`.
- **`Lem.Identity` is exposed** (T122): extensions contribute identity providers (spec §11.2, §16.2), whose
  contract speaks principals, credentials and roles, and the grants log reads a principal's kind from its
  id. It is pure and references only Contracts (Fable: clients decode `initialize`'s identity members
  with it); session tokens and the authenticator stay in `Lem.Identity.Host`, which is not public
  ([identity.md](identity.md)).
- **`Lem.Variants` is exposed**: extensions define slots (`VariantSlots.contributionType`, `variant-slot`,
  in the core catalog) and read their own through `IVariants` (the `variants` capability). It is pure and references only
  Contracts and Effects.
- **TypeScript values are the JSON shapes.** A TypeScript record is a plain object with the record's
  fields, a union an object with its tag, so the generated types (from the F# codecs) are the values'
  types, and nothing maps between a TypeScript class and its JSON.
- **Schemas have a wire form** (`Lem.Contracts.Codecs.schema`, below), so a TypeScript codec's schema
  is compared with the F# one exactly, not through JSON Schema, which loses names, unions, maps and
  tuples.

## Packages and versions

- `bun scripts/packages.ts` (after a Release build; CI runs it on every OS before the tests) packs every
  project with `<IsPackable>true</IsPackable>` into `artifacts/packages`, checks that each package id is
  `<LemPascalName>.<project name without "Lem.">` and that the packages depend only on each other and
  FSharp.Core, packs `@lem/sdk` with `bun pm pack`, and, outside the solution from those packages alone
  (`artifacts/package-consumer`), builds every package under `extensions/` from its sources against
  `<Name>.Sdk` (built-ins need nothing else) and the F# sample as a process extension against
  `<Name>.Sdk.Process`. The extension tests run that binary through the parity and server conformance
  suites (`PACKAGE_TESTS=1` requires it).
  CI uploads the packages from Linux. Publishing to nuget.org and npm comes with releases.
- **Package ids come from the naming constant:** `Directory.Build.targets` sets `PackageId` for packable
  projects from `LemPascalName` (`Directory.Build.props`, the same derivation as `Product.pascalName`);
  `packages/sdk/package.json`'s name is `Product.npmPackage "sdk"` (checked by
  `tests/Lem.Sdk.Process.Tests`). Never set a package id by hand.
- **Versions.** Packages carry the product's version (`Version`, `Product.Version`). What an extension
  is built against is `Versions.Sdk` (`major.minor`, the manifest's `sdk`) and `Versions.Protocol` (the
  extension protocol, the manifest's `protocol`); the TypeScript SDK gets both from the generated
  `product.ts`. A host admits extensions of its SDK major version with a minor version it has.
- **Compatibility policy.**
  - Before 1.0 (now `0.2`; `0.2` made `ledger-store` contribute a `LedgerStoreProvider` instead of a
    `LedgerStore`, and added `LedgerPage.Skipped`, T302d), any minor version may break extensions: bump `Versions.Sdk`'s minor version
    when a change to `Lem.Sdk`, what it exposes, or `@lem/sdk` would break an extension built against the
    previous one (a removed or renamed member, a changed codec or JSON form, a changed hook semantics).
  - From 1.0, minor versions only add; breaking changes need a new major version, and hosts keep
    admitting the previous major for a deprecation period.
  - A change an old extension process or host would misread is a new **protocol** version
    (`Versions.Protocol`), listed in `ExtensionProtocol.versions` next to the old one while both are
    served.
  - Generated contract types change only with the F# codecs, and the F# side's JSON forms are versioned
    as events are ([store.md](store.md)): add fields and cases, never change what an old one means.

## The TypeScript SDK (`packages/sdk`)

| Path | Contents |
|---|---|
| `src/generated/contracts.d.ts` | **Generated** from the F# codecs (`SdkDeclarations` in `tests/Lem.Sdk.Process.Tests`, with T102's generator): `Schema`, `Issue`, `Manifest` and its parts, `Decision`, `TransformSettings`, `SlotDecl`, every extension protocol message and typed error, `ExtensionRequests` (method → params, result, error), `ErrorCodes`, `ExtensionConstants`, the handshake, and the canonical model's types (`ChatRequest`, `ChatEvent`, `ChatResponse`, `ChatFailure`, `ModelInfo`, `ProviderDef` and what they use; types only, no runtime codecs yet) |
| `src/generated/product.ts` | **Generated** from `Lem.Product` and `Versions`: the product name, version, SDK and protocol versions, the manifest file name, `extensionId` |
| `src/json.ts`, `src/schema.ts`, `src/codec.ts` | JSON as the F# side writes and describes it; JSON Schema emitted as `Schema.toJsonSchema` does; the codec combinators |
| `src/manifest.ts`, `src/protocol.ts` | Runtime mirrors of the F# contracts: the manifest codec, `Manifest.check` and `Manifest.hash`; decisions, slots, the protocol's messages and typed errors |
| `src/extension.ts` | The extension API: `ExtensionEnv`, contribution types and hooks, `ExtMethod`, `Activation`, `Extension`, `Declare` |
| `src/rpc.ts`, `src/server.ts`, `src/stdio.ts` | JSON-RPC on NDJSON as the host speaks it; the protocol's server (`serveExtensions`); the process entry point (`runStdio`) |

Never edit the generated files: change the F# codecs and run `UPDATE_GOLDEN=1 dotnet test --project
tests/Lem.Sdk.Process.Tests`. The protocol constants and error codes are typed with the generated literal
types, so a change on the F# side that `src/` does not follow fails `bun check`.

### Codecs

The combinators mirror Lem.Contracts' (docs/modules/contracts.md): the same schema (in the wire form), the
same JSON, the same issues (paths and messages).

| F# (`Codec.`) | TypeScript (`Codec.`) | TypeScript value |
|---|---|---|
| `unit`, `bool`, `string`, `int`, `float`, `number`, `json` | `unit`, `bool`, `string`, `int`, `float`, `number`, `json` | `null`, `boolean`, `string`, `number`, … |
| `literal`, `enum` | `literal(v)`, `enum(["a", "b"])` | the literal, the strings |
| `list`, `array`, `option`, `stringMap`, `keyValues`, `tuple2`/`tuple3` | `array` (`list`), `nullable`, `stringMap`, `keyValues`, `tuple(...)` | `T[]`, `T \| null`, `Record<string, V>`, tuples |
| `record { field / optionalField / defaultField }` | `record({ name: codec, note: Codec.optional(c), tags: Codec.withDefault(c, []) })` | an object with those fields |
| `union "kind" { case0 … case4, caseOf }` | `union("kind", { done: { summary: Codec.string }, cancelled: {}, moved: Codec.caseOf(span) })` | `{ kind: "done"; summary: string } \| …` |
| `named`, `describe`, `describeCase`, `recursive`, `strict` | `.named`, `.describe`, `.describeCase`, `Codec.recursive`, `.strict()` | |
| `refine`, `minLength` … `maxItems`, `map`, `tryMap` | `.refine`, `.minLength` … `.maxItems`, `.map`, `.tryMap` | |

- Fields are written in the order given, unions with the tag first; `stringMap` sorts keys as F#'s `Map`
  does, `keyValues` keeps member order.
- **Known differences:** numbers are JavaScript numbers (exact to 2^53; described with JavaScript's
  shortest text, so `1e3` reads as `number 1000`); `JSON.parse` keeps the last of duplicate keys where
  the F# reader rejects them; there are no previews (the host previews values with the F# codecs).
- **The proof:** `tests/Lem.Sdk.Process.Tests` writes `packages/sdk/test/fixtures/codecs.json` (a domain
  using every combinator: each codec's schema, JSON Schema, and inputs with the output or the issues)
  and `protocol.json` (the schemas of the mirrored contracts, manifests with their checks and hashes);
  `bun test` defines the same codecs and must match them exactly.

### Schemas on the wire

`Codecs.schema` (Lem.Contracts) is the JSON form of `Schema`: tagged by `kind` (`any`, `null`, `boolean`,
`integer`, `number`, `string`, `const`, `enum`, `array`, `tuple`, `map`, `object`, `union`, `anyOf`,
`nullable`, `ref`, `named`), each case with its facets and an optional `description`; fields as
`{name, schema, presence}` (`presence` is `required`, `optional` or `defaulted` with its `value`), union
cases as `{tag, description?, fields, unknownFields}`, bounds as `{kind: "inclusive" | "exclusive",
value}`. It is strict: a facet a reader does not know is an issue, never a constraint silently dropped.
Changing it changes the generated `Schema` type and every fixture.

## Writing an extension in F#

A **built-in** (or any extension compiled into the binary) is a native extension: see
[extensions.md](extensions.md) and `extensions/Lem.Ext.Sample`. The same value runs as its own
**process** with `Lem.Sdk.Process`:

```fsharp
// A project referencing only <Name>.Sdk.Process (it brings Lem.Sdk and the rest).
[<EntryPoint>]
let main _ = ExtensionProcess.run "acme-tools" "1.2.0" [ Acme.Tools.extension ]
```

```json
{ "id": "acme.tools", "version": "1.2.0", "sdk": "0.2", "protocol": "1", "runtime": "process",
  "launch": { "exe": "${root}/bin/acme-tools${exeSuffix}", "envAllowlist": ["PATH", "DOTNET_ROOT*"] },
  "contributions": [ … ], "rpc": { "methods": [ … ] } }
```

`ExtensionProcess.run` serves the extensions on standard input and output with the system clock and
returns the exit code when the host closes standard input; whatever the extension writes to
`Console.Out` goes to standard error. Tests of an extension run its `Activate` in a `BasicExtensionEnv`
(or their own `IExtensionEnv`) and its contributions with `Hooks.*`.

## Writing an extension in TypeScript

```ts
import { Codec, Declare, Decision, ExtMethod, Hook, Manifest, contribution, err, ok, runStdio } from "@lem/sdk";

const greeting = Hook.gate("sample.greeting", Codec.record({ name: Codec.string, language: Codec.string }));
const divide = ExtMethod.define("divide", Codec.record({ dividend: Codec.int, divisor: Codec.int }), Codec.int)
  .withErrors(Codec.union("kind", { divideByZero: {} }), () => "division by zero");

const manifest: Manifest = {
  ...Manifest.create("acme.tools", "1.2.0", "bun"),
  contributions: [Declare.contribution(greeting, "polite")],
  rpc: { methods: [Declare.method(divide)] },
};

await runStdio([{
  manifest,
  activate: () => ({
    contributions: [contribution(greeting, "polite", { check: (g) => (g.name ? Decision.allow : Decision.deny("no name")) })],
    methods: [divide.handle((d) => (d.divisor === 0 ? err({ kind: "divideByZero" as const }) : ok(Math.trunc(d.dividend / d.divisor))))],
  }),
}], { peer: { name: "acme-tools", version: "1.2.0" } });
```

- Hook points belong to the host (or a native extension): name them with `Hook.gate`, `transform`,
  `observe` or `contribute` and the codec of what flows through them. A TypeScript extension cannot
  define contribution types or contribute interpreter middleware (both are in-process F#).
- Code runs in `ExtensionEnv` (`extension`, `signal`: the request's cancellation, `clock`, and the
  capabilities its manifest lists: `variants` (`read(slot)`, `slots()`: its own slots, read when it
  activated), `packages` (`list()`, `data(type)`), `grants` (`check`, `request`, `await`, `withdraw`);
  one it does not list throws `CapabilityDenied`). They reach the host over the connection (`host/*`,
  [extensions.md](extensions.md#requests-from-the-process-host)); `basicEnv(id)` is an environment
  with the clock only, for tests. Throwing is a defect: a gate denies, a transform fails the pipeline, an observer is reported, a method is `Crashed`.
  Expected failures of a method are its typed errors (`err(...)`).
- `activationMismatches(manifest, activation)` lists what an activation provides beyond or short of its
  manifest, as the host checks it; use it in the extension's tests.
- **On the `bun` runtime** (`lem.exthost.bun`, [extensions.md](extensions.md#runtimes)): the package is a
  directory with the manifest (`runtime: "bun"`) and `extension.js`, the extension's module bundled
  with its dependencies (`bun build --target=bun`), its default export the extension
  (`export default extension`). Every Bun package of a host shares the extension host's process. As
  `tests/Lem.Extensions.Tests/BunRuntime.fs` loads the sample.
- **As its own process** (the `process` runtime): its manifest's `launch` starts the pinned Bun on its
  bundle, whose module calls `runStdio`, with `lem.runtime.bun`'s hardened launch (flags, untrusted
  overrides, files, environment; T114), as `tests/Lem.Extensions.Tests/TypeScriptSample.fs` does.
- Import the SDK by its package name; inside this repository, by a relative path, so that no source
  hardcodes the product name.
- **Extension runtimes in TypeScript:** an extension contributes one under
  `ExtensionRuntimes.contributionType` (privileged) with the runtime's name as id. Its `activate(request,
  env)` gets the package's manifest, its directory and the package's own environment
  (`request.environment`; `env` is the runtime's), and answers `ok(activation)` or `err(reason)` (a
  failed activation); throwing is a defect. The server then serves the package as it serves its own
  extensions. The Bun extension host is one (`packages/exthost-bun`).
## Testing

- **Transport parity** (`ParitySuite`, [extensions.md](extensions.md)): the sample in the host's process,
  behind the process runtime in memory, in a child process (`Lem.Aot.Scenarios ext-peer`, which runs
  `ExtensionProcess.run`), built from the SDK packages, and in TypeScript on the pinned Bun, as a process
  and as a package on the `bun` runtime: one transcript.
- **Server conformance** (`tests/Lem.Extensions.Tests/Parity/ServerConformance.fs`): a function from a way
  to reach a process serving the sample's contract to tests of the protocol as the host sees it (the
  handshake, activation, every method's typed errors, defects, deactivation). The F# server in process,
  as a child, from the packages, and the TypeScript server on Bun pass it. A server in another language
  is done when it passes it with a sample implementing `Lem.Ext.Sample`'s contract.
- **The samples' contract:** the TypeScript sample's manifest is the F# sample's, member for member and
  hash for hash (`packages/sample-extension/test/fixtures/manifest.json`). Both list every capability
  and have a slot (`sample.style`) and methods that use them (`style`, `packages`, `data`, `check`,
  `ask`), so the transcript covers `host/*` on every runtime; the test host's capabilities are
  `SampleHost.services`.
- **The pinned Bun** comes from `tests/Lem.Kernel.Tests/PinnedBun.fs` (linked into the extension tests);
  CI caches it. Offline, those tests are skipped locally and fail in CI. The launch is
  `lem.runtime.bun`'s (`RuntimeBun.launch`), with its owned directories under the package directory.
- CI: `bun check --no-script` and `bun test` in `packages/sdk`, `packages/sample-extension` and
  `packages/exthost-bun` (Lint),
  `bun scripts/packages.ts` and the suites on Linux, macOS and Windows (Build and test).

## Left to later tasks

| What | Task |
|---|---|
| Publishing the packages to nuget.org and npm | with the first release |
