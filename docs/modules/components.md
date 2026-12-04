# Module spec: components (`Lem.Sdk` model, `src/Lem.Components`, `src/Lem.Components.Live`)

Spec: §6.1 (with §1 principle 12, §6.2–6.3, §9.2, §13, §15, §16.1, §18). Task: T110.
Code: the model in [`src/Lem.Sdk`](../../src/Lem.Sdk) (`Semver.fs`, `Component.fs`); the planner,
lockfile, archive unpacking, installer machine, pipeline, capabilities and fakes in
[`src/Lem.Components`](../../src/Lem.Components) (pure); the real fetch and file interpreters in
[`src/Lem.Components.Live`](../../src/Lem.Components.Live).
Tests: `tests/Lem.Sdk.Tests/ComponentTests.fs`, `tests/Lem.Components.Tests` (archives, planner and
lockfile, machine, the installer conformance suite on the fakes), `tests/Lem.Components.Live.Tests`
(the same suite on a real disk, the live interpreters, the pinned Bun over the network), and the
`components-*` scenarios of the JIT-vs-native diff.

lem installs the programs it runs itself (the pinned Bun first), in its own directory, never through
`PATH` or user-global installs. A **component** is one version of such a program; the **planner**
(host side) resolves what extensions require into the lockfile `lem.components.lock`; the
**installer** (environment side) installs lockfile entries safely and recoverably.

## The model (in `Lem.Sdk`)

Extensions contribute components, so the model is part of the public SDK.

```fsharp
type Component =
  { Id: string                      // dotted lowercase, e.g. "bun"
    Version: SemVer                 // exact: one definition per version
    Methods: MethodChoice list      // in order of preference
    DependsOn: ComponentRef list    // { Id; Version = range text }
    Layout: InstallLayout           // { Executables }
    Exports: Exports                // { Bin: name -> path; Env: name -> value with ${dir} }
    Probe: Probe option             // { Argv; Expect }
    Platforms: TargetTriple list    // empty: wherever a method applies
    Size: SizeHint }                // { Download; Installed }, informational
and MethodChoice = { Platforms: TargetTriple list; Method: InstallMethod }
and InstallMethod =
  | Archive of ArchiveSpec          // { Url (https, ${version}); Digest; Format; Strip }
  | ReleaseIndex of ReleaseIndexSpec | Script of ScriptSpec | Package of PackageSpec
  | System of SystemSpec | Custom of CustomSpec
```

- **Versions** are semver 2.0 (`SemVer`: strict parsing, precedence that ignores build metadata).
  **Ranges** (`VersionRange`) are written as npm writes them: `1.4.5`, `=1.4.5`, `>=1.4 <2`, `^1.4`,
  `~1.4.5`, `1`, `1.x`, `*`, alternatives with `||`. Partial versions are X-ranges. A pre-release
  is in a range only if a comparator of the alternative names a pre-release of the same
  `major.minor.patch` (npm's rule).
- **Targets** (`TargetTriple`) are `<os>-<arch>[-<libc>]`: `linux-x64-glibc`, `linux-arm64-musl`,
  `macos-arm64`, `windows-x64`, … (`TargetTriple.all`, the product's eight targets);
  `TargetTriple.ofRid` gives a .NET runtime identifier's. There is no CPU feature level: Bun's x64
  `-baseline` builds are byte-identical to its default ones in 1.4.5, so `lem.runtime.bun` installs
  them everywhere (extensions/Lem.Ext.RuntimeBun/README.md).
- **Digests** are `sha256:<64 lowercase hex>` or `sha512:<128 lowercase hex>` (`Digest.algorithm`); the
  fetcher and `InstallFiles.Hash` hash with the algorithm of the digest they are checked against.
- **Archive formats**: `zip`, `tar.gz`, `tar`. `tar.xz` and `tar.zst` need decompressors .NET 11
  lacks (no LZMA, no Zstandard); adding them means a pinned, digest-checked native library like
  SQLite's, or a managed decoder. Bun ships zips, so nothing needs them yet.
- **Paths** in `Layout`, `Exports` and the probe's program are relative to the install directory,
  `/`-separated, with no `.`, `..`, `\` or `:` (`Component.isRelativePath`), and may use
  `${exeSuffix}`. URLs must be `https://`.
- **Methods implemented**: all but `Custom` (`Archive`; `ReleaseIndex`, `System`: T211a; `Script`,
  `Package`: T211b). `Custom` is typed and has a codec, so definitions can declare it; the planner
  skips it (and says so when nothing else is left: "not implemented by this installer"), and the
  installer refuses it (`installer.unsupported-method`).
- **`Script`** (`{kind: "script", url, digest, runner, args?}`): downloaded and checked like an
  archive, then run by `runner` (a program of the system, found as a `system` probe is) with `args`
  (`["${script}"]` by default; `${script}`, `${dir}`, `${version}`), in the staging directory, which
  it installs into. It runs only confined (`InstallerSettings.Scripts`): `ScriptsConfined` gets a
  `ConfineRequest` (the command, the one writable directory, network allowed, the holder, required)
  and returns the command to run; `ScriptsOff` (the default) refuses with how to allow it. The host
  confines in the sandbox of the environment whose `Ensure` asked (`ScriptSandboxes`,
  Lem.Environments): staging is its only writable path, and where its sandbox confines nothing
  (`sandbox.driver` none) the script is refused. The script is deleted after the install.
- **`Package`** (`{kind: "package", manager, spec, args, bin?}`): the manager is a component the
  definition depends on (the planner checks), so `Components.Ensure` installs it first and gives its
  exported program (`bin`, the manager's id by default) to the install (`InstallSpec.Tool`, not part
  of the key). It runs with `args` (`${spec}`, `${dir}`, `${version}`) in staging, confined where the
  environment's sandbox confines (network allowed), as it is elsewhere: the manager is a pinned
  component the person approved. Nothing is downloaded by the installer itself.
- What a script or a manager leaves in staging is then handled as an unpacked archive: declared files
  checked, receipt written, probed, activated (`RunFailed` when it exits with an error or runs past
  `InstallTimeout`, 30 minutes).
- **`ReleaseIndex`** (`{kind: "release-index", index, select, format, urlField?, digestField?,
  algorithm?, strip?, trust?, digest?}`): the installer downloads the index (JSON, at most
  `MaxIndexBytes`, retried like an archive, never kept), and the selector must pick exactly one entry
  (`ReleaseIndex.select`; identical entries count once). Its `urlField` (`url`) is the archive's
  https URL and its `digestField` (`hash`) the digest's hex in `algorithm` (`sha256` by default;
  .NET's indexes are `sha512` in capitals, lowercased here). **Trust**: `vendor-index` (the default)
  takes the index's digest; `pinned` requires `digest` in the definition, and the index's must equal
  it (with `vendor-index`, a `digest` given must equal it too). The archive is then installed as an
  `Archive` would be (`FetchedArchive.Resolved`), approval included. Selector syntax: members
  separated by `.`, each followed by filters on the items of the array it holds: `[*]`,
  `[name=value]`, `[name^=value]` (starts with), `[name$=value]` (ends with), all of which must hold;
  a member without filters is taken as it is. For .NET:
  `releases[*].sdks[version=${version}].files[rid=${rid}][name$=.tar.gz]` in
  `https://builds.dotnet.microsoft.com/dotnet/release-metadata/${major}.${minor}/releases.json`.
- **`System`** (`{kind: "system", probe, constraint}`): read-only, so no grant and nothing written.
  The probe's program (its first argument, absolute or looked for in `InstallerSettings.SystemPath`,
  the host's `PATH`; with `.exe` on Windows) runs with the rest, and the first version it prints
  (`1.2.3[-pre]`) must be in the range. Found: the install is `Found` with the program's directory as
  its directory (exports are relative to it, so a component that offers `system` should export paths
  that hold there, e.g. `dotnet${exeSuffix}`). Not found: the install fails `NotOnSystem` with why,
  and `Components.Ensure` installs the lockfile's fallback for the target instead, if there is one.
  A later `Ensure` looks again.
- **Codecs** for everything (`Component.codec`, strict: unknown members are issues), with paths in
  their issues. `InstallMethod`'s codec is built by `TaggedUnion` (in `Component.fs`) from one record
  codec per case: `Codec.union` refuses more than four cases under Native AOT (IL3054) in this
  version of `Lem.Contracts`. When T101b's `Codec.union { }` lands, it can replace the helper; the JSON
  stays the same.
- **Contribution type**: `ComponentDefinitions.contributionType` (`component`, data, privileged as
  spec §16.5 requires), in the host's core catalog. The contribution id is free (`bun-1.4.5`); the
  planner reads id and version from the value.

## The planner and the lockfile

```fsharp
Planner.plan : PlanSettings -> Component list -> Requirement list -> TargetTriple list -> Result<Lockfile, PlanError list>
```

- For each component, the **highest version in every range** asked for, by the requirements and by
  the dependencies of the versions chosen for other components, repeated until the choice settles.
  When the dependencies of a chosen version leave a component with no version, that version is set
  aside and a lower one tried (bounded: each step removes a definition). Otherwise errors say who
  asked for what and what exists (`NoVersion`), or name the unknown component, the invalid range, the
  dependency cycle, or two different definitions of one version.
- For each target, the **first method** of the chosen version that is for the target and that the
  installer implements (`PlanSettings.Methods`: `archive`, `release-index`, `system`). URL templates
  are expanded, and a release index's `index` and `select` (with `${version}`, `${major}`,
  `${minor}`, `${patch}`, `${rid}`, `${target}`; the selector must parse). When that method is
  `system`, the next method that is not is locked too, as the target's **fallback** (the lockfile's
  `fallback`, absent when there is none; `InstallSpec.Fallback`).
- The **lockfile** (`Lockfile`, named `Product.componentsLockFileName`) records the requirements
  (sorted, deduplicated), the targets, and each component with its method per target, layout,
  exports, probe and size. It is self-contained: installing needs no definitions.
- **Reproducibility**: `Lockfile.render` writes canonical JSON (RFC 8785 key order) indented, with a
  final newline; the same inputs in any order give the same bytes (an FsCheck property).
  `Lockfile.hash` is `sha256:` over `Json.serializeCanonical`, so formatting does not change it; it is
  what `Profile.withLockfile` records (spec §15).
- `Lockfile.isCurrent requires targets` says whether a lockfile can be used as it is (a frozen
  lockfile); `resolve` checks requirements against it; `installs target ids` gives the install specs,
  dependencies first.

## The installer

### Install keys and the install root

An `InstallSpec` is a lockfile entry for one target. Its **key** is `<id>@<version>-<hash>`, the hash
being the first 12 hex digits of the SHA-256 of the canonical JSON of what determines the files (id,
version, target, method with its digest, layout). Exports and the probe are not in it.

```
<root>/<id>/<version>-<hash>/   an active install, with its receipt (.lem-receipt.json)
<root>/.staging/<key>/          unpacking and probing
<root>/.downloads/<key>[.partial]
<root>/.locks/<key>.lock, root.lock
<root>/.roots/<installer>.json  the installs each installer's holders use
<root>/.trash/                  what a prune or a repair is deleting
```

The root is given by the composition root: `InstallRoot.defaultFor` is `~/.lem/runtimes`, or
`%LOCALAPPDATA%\lem\runtimes` on Windows (names from `Lem.Product`).

### The machine

`Installer.machine` (spec §4.4) runs as an actor per install root and process
(`ComponentInstaller.start`), on stream `components/<installer name>`, with intents one at a time.

| Command | Events | Intents |
|---|---|---|
| `Ensure(holder, spec)` | `Held` (if new for the holder), `Requested(attempt)` unless installed or in progress | `Publish`, `Inspect` |
| `Hold(holder, keys)` | `Held` (if changed) | `Publish` |
| `Prune` | `PruneStarted(round)` (unless one runs) | `Sweep` |
| `Inspected(key, found)` | `Found`, or `Missing` (+ `ApprovalRequested` the first time for the component) | `Fetch` or `Ask` |
| `Answered(key, answer)` | `Approved(id, by)` or `Failed(Denied)` | `Fetch` for every install of the component that waited |
| `Fetched(key, result)` | `Fetched` or `Failed` | `Build` |
| `Built(key, result)` | `Installed` or `Failed` | — |
| `Swept(round, removed)` | `Pruned` | — |

- Results for another step are rejected (`installer.stale`), so a late result changes nothing.
- A failed install is retried by the next `Ensure` (a new attempt).
- `Recover` (intents are not durable): republish the roots, then go on with every install from its
  step (`Inspect`, `Ask`, `Fetch`, or `Build` with the fetched archive), and finish a prune. Every
  step is safe to run again.

### The pipeline (`Pipeline.interpret`)

1. **Publish**: writes the installs this installer's holders use to its roots file, atomically,
   under the root lock. It runs before the installs that rely on it (intents are sequential).
2. **Inspect** (a `system` install: its probe, above, and nothing else; `SystemMissing` fails it): an
   install directory whose receipt matches the key is installed (perhaps by another
   installer): `Found`, with no approval and no download.
3. **Ask**: the first install of a component is a **grant** (spec §13). `InstallerSettings.Approve`
   answers it for an attempt (`ApprovalRequest`: the install, the holder whose `Ensure` started the
   attempt, and the attempt): the caller asks a person or applies a policy (default "ask"); tests
   approve. Approval is per component id and journaled (`Approved`), so a restart does not ask again
   and upgrades need none. `Approvals.viaGrants grants requester context` is the callback over the
   grants log ([grants.md](grants.md)): it asks `component.install` on `<id>@<version>`, suggesting
   `<id>@*`, and waits for a person if the rules say ask; the composition root passes it. Its key is
   what asks, `component.install/<install>/<holder>/<attempt>` (`Approvals.key`): the same attempt
   asking again is the same request, while a later attempt or another holder (the environment of a
   later run) is a new one, so an answer ("once", or a request withdrawn because nobody could answer)
   is final for its attempt only. The prompt's evidence shows the sizes as people read them
   (`Approvals.sizes`: `download 51.9 MiB, installed 110.0 MiB`).
4. **Fetch** (under the install's lock): an install that appeared meanwhile is `Found`. A release
   index is fetched and read first, giving the archive (`FetchedArchive.Resolved`). Otherwise
   an archive left by an earlier attempt is reused if its digest matches; else it downloads to
   `.partial`, checks the digest (with the pinned digest's algorithm) computed while writing, and renames it into place. Network errors,
   HTTP 5xx, 408 and 429 are retried with a doubling delay (`DownloadAttempts`, `RetryDelay`); a
   wrong digest never is.
5. **Build** (under the install's lock): an install that appeared meanwhile is reused. Otherwise it
   clears what a crash left in staging, **verifies** the archive again, **unpacks** it into staging
   (`Archive`, below), checks that every exported and executable path exists, writes the receipt,
   **probes** the program in staging (exit 0 and, if set, exactly the expected output; with a
   timeout, and the installer's environment without runtime injection vectors), then **activates**
   it with one rename under the root lock. A broken directory in the way (no matching receipt) is
   moved to the trash first: that is the repair. On success the archive is deleted; on failure
   staging and the archive are, and the active installs are untouched.
6. **Sweep** (under the root lock): reads every installer's roots file and removes the install
   directories none of them names (moved to the trash, then deleted), the staging and download
   leftovers whose install lock is free, and the trash. A roots file it cannot read stops the prune
   (nothing is removed).

**Probe before activation.** Spec §6.1 lists the steps as stage → activate → probe; the installer
probes in staging and activates after. Activation is then the single commit point: an install
directory exists only complete and probed, a failing probe never exposes anything, and "rollback" is
deleting staging. The probe runs the program from the staging path, so components must be
relocatable (Bun is). A component that needs its final path to probe would need a second step
(activate, probe, deactivate on failure); none does yet.

**Between processes** (two envds, or a host and an envd, sharing a root): the install's lock keeps
one downloading and unpacking it while the others wait, then find it installed; the root lock
serializes roots, activation and pruning, so a prune never removes what any installer's holders use
or what is being activated. Locks are files opened exclusively (`flock` on Linux and macOS, sharing
modes on Windows), released by the OS when a process dies, and never deleted.

**Holders and pruning.** `Ensure` records that a holder (`extension:<id>`, a lockfile's user) uses an
install; `Hold` sets a holder's installs exactly, so moving a holder to a new lockfile releases the
old versions, and the next prune removes them unless another holder, in any installer, uses them.
These are the spec's refcounts: a holder set per install, persisted in the journal and published in
the root.

### Archives (`Archive.extract`)

Pure: it reads a stream (`System.Formats.Tar`, `GZipStream`, `ZipArchive`) and writes through an
`ExtractSink`, so the live interpreter (to disk) and the fake (to memory) share every check.

- Entry names: no absolute paths (`/`, `\`, drive letters), no `..`; `\` separates like `/`; no
  names unsafe on Windows (device names such as `NUL` or `COM1.txt`, `:` and the other forbidden
  characters, a trailing dot or space); no two entries that differ only in case; no duplicates.
- Only files, directories, symbolic links and (tar) hard links: devices, FIFOs, sparse and
  multi-volume entries are refused.
- Symbolic links are created **after every file**, so nothing is written through one (an entry under
  a link's path is refused); a link's target must stay inside without passing through another link.
  Hard links become copies of a file written before. On Windows, symbolic links are refused for now
  (creating them needs a privilege).
- Modes are not copied: a file is executable (0755, else 0644, minus the umask) if the archive marks
  any `x` bit or the layout lists it; setuid, setgid and sticky bits are dropped.
- Limits (`ExtractLimits`: entries, bytes per file, bytes in all, path length, depth) are counted on
  what is read, not on what headers claim.
- Corrupt archives are `Corrupt` errors, never exceptions.

### Capabilities

| Interface | Record | Operations | Interpreters |
|---|---|---|---|
| `IFetch` | `Fetch` | download a URL to a file, hashing it (`FileHash`), with a byte limit; `FetchError.Transient` | `HttpFetch` (HttpClient; redirects, no https→http downgrade, a stall timeout, errors without exception messages); `FakeFetch` (served from memory, scripted failures, held downloads) |
| `IInstallFiles` | `InstallFiles` | hash a file, unpack an archive, delete a tree without following links, replace a file atomically, try a lock | `LocalInstallFiles`; `InMemoryInstallFiles` (over any `Fs`) |
| `IComponents` | `Components` | `Ensure { Holder; Requires }`: install from the lockfile and say where (`InstalledComponent`, in `Lem.Sdk`: dir, bins, env; runtimes launch from it) | `ComponentInstaller.components actor lockfile target newKey` |

The installer also uses `IFs` (receipts, roots, renames), `IShell` (probes), `IClock` (retries, lock
waits, the probe timeout) and `ITrace`.

### The extension bootstrap

`Components.installFor` (the environment's `IComponents`) and `Components.installWith` (a `Components`
value) fit `HostSettings.InstallComponents` (the components phase of spec §16.1): they ensure an
admitted extension's `requires`, held by `extension:<id>`, and return the installed components, whose
commands fill its launch's `${bin.<name>}`. The host plans each extension's requirements from the
component definitions the in-binary extensions contribute (`Host.planFor`: components are privileged,
so project extensions cannot contribute them) and installs them with the same installer environments
use; installs for extensions never wait for a person (`ExtensionInstalls`, [host.md](host.md)). The
environments' lockfile (interpreters' requirements) is recorded in the profile (`Lockfile.hash`).

### On other machines (T216d)

An environment on a machine that is not the host's (a container, `lem.env.docker`) gets its
components from an installer **on that machine**: envd's (`EnvdComponents` in `Lem.Envd.Live`), over the
machine's install root (`<data dir>/runtimes`), started at the first request and stopped with envd.
The host plans the same requirements for the machine's target (`Host.plan`, cached per target) and
calls `components/ensure` (`RemoteComponents.over`; the wire types are `RemoteEnsure` and
`RemoteOutcome` in `Remote.fs`). The installer is named after the holder (`environment-<id>`), so its
roots file is the environment's. Downloads happen on that machine: its network and CA certificates.

**Approvals stay on the host.** envd's `Approve` answers only the installs the host listed as approved;
any other first install fails its attempt with `Remote.AwaitingHost`, and the request answers
`NeedsApproval` with the installs and attempts. The host asks its own approver for each (the grants
log, `Approvals.viaGrants` with yolo and extension rules, exactly as for its own installs), then calls
again with them approved (the installer's next attempt). A refusal fails the environment with the
reason. envd remembers approvals for its lifetime; a new envd asks again, and the grants log answers
what a person allowed for good.

Install scripts do not run there yet (no sandbox driver is wired into envd's installer): such a
component fails with the reason. Archives, release indexes and `system` methods work.

## Conformance suite v1

`InstallerConformance.tests name create` (`tests/Lem.Components.Tests/Conformance`) is a function from
an installer environment (filesystem, install files, fetch, shell, clock) to tests. The in-memory
fakes and the live interpreters on a temporary directory both pass it, on Linux, macOS and Windows:

- an archive is fetched, verified, staged, probed and activated, with the journal and no leftovers;
- a digest mismatch is rejected and nothing is installed;
- unsafe archives (traversal, absolute paths, devices, escaping links, writes through links,
  Windows device names, case collisions) are rejected and nothing is written outside the root;
- a failing probe (wrong output, error exit) rolls back, and the active version stays;
- a crash mid-install leaves nothing active, and a restart on the same journal finishes it, reusing
  the verified archive;
- installing again is idempotent, and another installer finds the install without approval;
- an upgrade keeps the old version until a prune, and a prune keeps what any installer uses;
- concurrent installers share one download and one install;
- installs from a lockfile come dependencies first, with their bins and environment;
- a first install needs approval, and a rejection installs nothing;
- transient download failures are retried, others are not;
- a release index gives the archive: fetched, the one entry the selector picks installed and checked
  against the index's digest (a first install is a grant; the index is not kept);
- a release index's archive must match the index's digest, and a pinned digest the index's;
- a release index with no entry, or several, for the selector installs nothing;
- a system program in range is used as it is: nothing installed or downloaded, no approval;
- a system program out of range, or none, is not on the system (`NotOnSystem`, saying why);
- a component the system lacks is installed by its definition's next method (the fallback);
- an install script runs confined into staging (its confinement writes only staging), and what it
  leaves is checked, probed and activated; the script is not kept;
- with scripts off, a script install fails saying why, and nothing runs;
- a failing script, or one that leaves out what the component declares, installs nothing;
- a package is installed by its manager, a dependency installed first (confined, with the network),
  and a package method whose manager is not a dependency is not planned;
- `custom` is refused (`installer.unsupported-method`): an extension installs it.

`tests/Lem.Ext.RuntimeBun.Tests` (`NETWORK_TESTS=1`; its own CI step on Linux, macOS and Windows, and
in the musl targets' Alpine containers) installs the pinned Bun for the runner's platform from GitHub through the
planner, the lockfile and the installer, and launches it (runtimes.md).

## Native AOT

Scenarios `components-model`, `components-planner`, `components-release-index` (selectors, picking
an entry, runtime identifiers, a system method's fallback in the lockfile), `components-archive` (tar, tar.gz and zip,
refusals, limits), `components-installer` (the machine on the fakes: install, retry, a second
installer, upgrade and prune, an unsafe archive), `components-local` (`LocalInstallFiles`: modes,
locks, deletion) and `components-http` (`HttpFetch` against a loopback server) run on the JIT and as a
native binary on every target. Digests are printed only of uncompressed or fixed bytes: compressed
bytes may differ between zlib builds.

## Left for later

| What | Task |
|---|---|
| `Custom` (an extension's installer as a contribution) | when an extension needs it |
| Install scripts for components installed outside an environment (an extension's, at the host's start): today they are refused, having no sandbox to run in | when a component needs it |
| Mirrors, `lem runtime bundle\|import`; placement `host-push` and `prebaked` | T211c, T503 |
| A system install's own version (it reports the component's; the probe found one in range) and exports for system programs whose files are not laid out as the archive's (a program found through a link: its directory is the link's) | when a component needs them |
| Install scripts on another machine (envd's installer has no sandbox driver; scripts are refused there) | when a component needs it |
| Persisting the installer's stream in `SqliteEventStore` (an `EventSchema` for `InstallerEvent`; easiest with T101b's `Codec.union { }`) (envd's installer keeps it in memory too: a new envd asks the host again, which its grants answer) | T111 |
| Writing the lockfile next to the project (`.lem/`), the frozen-lockfile check (the host plans at startup and records the hash in profiles) | T211c |
| Symbolic links on Windows (Developer Mode, or copies) | when a component needs them |
| `tar.xz` / `tar.zst` | when a component needs them |
| Resumable downloads; showing download progress | when large components arrive |
