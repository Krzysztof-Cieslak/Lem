# Spike: envd bootstrap into a Docker container (T010)

Spec: §9.2 (provider contract; bootstrap: `Platform` → `Upload` envd → `Exec` envd), §3 (envd is the
same binary), §17 (environment protocol), §18 (credentials stay on the host). Feeds T216 (benchmark
environment provider), T502 (`lem.env.docker`), T501 (SSH provider).

## Verdict

**A native `lem` uploaded into a container with `docker cp` and started with `docker exec -i … envd
--stdio` serves the environment protocol unchanged.** The host's `EnvClient` over the pipes of the
`docker` client passes every capability suite (files, file operations, files beneath roots, blobs,
processes, terminals, snapshots: 101 tests) and four container-specific tests; nothing in envd or the
protocol had to change. Evidence:

- `tests/Lem.Envd.Live.Tests/DockerTests.fs`: envd in a container that shares no files with the host
  (files written through envd are in the container, commands run there, blobs are hashed there); envd
  exits when its `docker` client is killed; envd as the main process of a container (images with no
  shell or `sleep`);
- the capability suites with `Reach.Docker` (`LiveTests.fs`): the same suites the in-process and
  stdio-child reaches pass, against the uploaded binary;
- CI: `DOCKER_TESTS=1` in the Linux job after the native publish (step *envd in a Docker container*).

**The binary that is uploaded is the real question, and the answer is a fully static Linux build.**
The release binaries are dynamically linked and do not run in many common images (below). A fully
static musl build (`StaticExecutable`, OpenSSL linked in, libc bound at link time) passes the same
105 tests and runs in every image tried, including ones with no C library at all. Making it a
release artifact is T010b.

## What was built

| Path | What |
|---|---|
| `tests/Lem.Envd.Live.Tests/Harness.fs` | `Docker`: finds a native binary (`ENVD_LINUX_BINARY`, else the linux-x64 publish), uploads it (`docker cp`), starts containers and removes them at exit; `Reach.Docker` starts envd in a shared container with `docker exec -i` |
| `tests/Lem.Envd.Live.Tests/DockerTests.fs` | The container-specific tests |
| `tests/Lem.Envd.Live.Tests/LiveTests.fs` | The capability suites also run with `Reach.Docker` when `DOCKER_TESTS=1` |
| `.github/workflows/ci.yml` | The Linux job runs them against the binary it just published |
| `docs/spikes/envd-bootstrap/Static.targets` | The libc entry points bound at link time in a static build |

Running them: `dotnet publish src/Lem.Cli -c Release -r linux-x64`, then
`DOCKER_TESTS=1 dotnet test --project tests/Lem.Envd.Live.Tests`. `DOCKER_TEST_IMAGE` picks the image
(default `buildpack-deps:bookworm-scm`: it has git, which the snapshot suite needs); without
`DOCKER_TESTS=1` the tests are skipped.

The shared container of the capability suites mounts the host's temporary directory at the same
path, because the suites make their directories there and check them through the host's paths; the
binary is still uploaded, not mounted. The container-specific tests mount nothing.

## The bootstrap, step by step

1. **Create** a container that idles: `docker run --detach <image> sleep infinity`. Images without
   `sleep` (distroless) cannot idle; see *envd as the main process*.
2. **Upload**: `docker cp` copies a host file into a container, running or only created, as any
   user the container runs as; it keeps the mode, so the binary is executable. It does **not** create
   missing parent directories (busybox has no `/opt`), so the upload copies a tree holding only
   `opt/lem/<binary>` into `/`.
3. **Exec**: `docker exec -i <container> /opt/lem/lem envd --stdio --workspace <w> --state <s>`. The
   client's standard input and output are envd's; JSON-RPC and the binary channels (terminals, blob
   transfers, output) pass through `docker` untouched. Its standard error is envd's, for the error
   message.
4. **Handshake**: `EnvClient.connect` as for any piped envd; envd reports the container's platform
   (`linux`, `x64`, `glibc` or `musl`, the workspace in the container's syntax).

**envd as the main process.** `docker create --interactive --entrypoint /opt/lem/lem <image> envd
--stdio …`, upload into the created container, then `docker start --attach --interactive`: the
attached client's pipes are envd's. Closing the connection ends envd and the container stops
cleanly (exit code 0). This serves images with no shell, at the price of one envd per container.

**Lifetime.** envd exits at the end of its standard input. Killing the `docker exec` client (a host
that dies) closes that input, so envd exits too: `docker exec` does not forward signals, but nothing
is left behind (tested). A provider still removes or stops its containers (`Destroy`).

## Which binary runs where

The linux-x64 publish, the linux-musl-x64 publish, and a fully static musl build, each uploaded and
asked for `initialize` (and, for the last column, the four container tests: blobs need SHA-256):

| Image | C library | glibc build | musl build | static build |
|---|---|---|---|---|
| `ubuntu:24.04`, `ubuntu:22.04`, `fedora:41` | glibc 2.35+ | runs | no loader | runs |
| `buildpack-deps:bookworm-scm`, `gcr.io/distroless/cc-debian12` | glibc 2.36, OpenSSL | runs | no loader | runs |
| `debian:bookworm-slim`, `busybox` (glibc) | glibc, **no OpenSSL** | starts, then **aborts** on the first hash | no loader | runs |
| `ubuntu:20.04` | glibc 2.31 | `GLIBC_2.34 not found` | no loader | runs |
| `amazonlinux:2` | glibc 2.26 | `GLIBC_2.34 not found` | no loader | runs |
| `alpine:3.20` | musl | `no such file or directory` (no glibc loader) | runs | runs |
| `gcr.io/distroless/static-debian12` | none | no loader | no loader | runs |

- **glibc 2.34 or later.** The release binary links `libc.so.6` with versioned symbols up to 2.34.
  Ubuntu 20.04, Debian 11, Amazon Linux 2 and RHEL 8 are older.
- **OpenSSL is loaded lazily.** .NET hashes (SHA-256) and does TLS through `libcrypto`/`libssl`, which
  it opens when first needed. Where they are absent, the process prints "No usable version of libssl
  was found" and **aborts** (exit 134): envd dies on its first blob or digest, and at start when no
  `--state` is given (the default state directory is named by a hash). Slim images often lack
  OpenSSL (`debian:*-slim`, busybox).
- **musl** needs its own build: a glibc binary has no loader on Alpine and a musl one none elsewhere.

### The fully static build

In the Alpine SDK image CI uses for musl (`ALPINE_SDK_IMAGE`), with `openssl-libs-static`, `cmake`,
`make` and `linux-headers` installed:

```sh
dotnet publish src/Lem.Cli -c Release -r linux-musl-x64 \
  -p:StaticExecutable=true -p:StaticOpenSslLinking=true \
  -p:CustomAfterMicrosoftCommonTargets=$PWD/docs/spikes/envd-bootstrap/Static.targets
```

- `StaticExecutable` links `-static-pie`: no loader, no shared libraries (`file`: *static-pie
  linked*). 48.7 MB, against 43.2 MB (glibc) and 43.0 MB (musl).
- `StaticOpenSslLinking` links OpenSSL's static libraries in; the ILCompiler package builds its crypto
  shim from source for it, hence `cmake`.
- **P/Invokes to `libc` must be bound at link time** (`DirectPInvoke`): a static binary cannot
  `dlopen`, so without it every call into `libc` fails with `DllNotFoundException` (files beneath
  roots, terminals). A blanket `DirectPInvoke Include="libc"` fails to link: the code also declares
  macOS's `$INODE64` entry points, which only resolve there. `Static.targets` lists the 39 Linux entry
  points one by one (`libc!openat`, …) of `Lem.Envd.Live`, `Lem.Pty`, `Lem.Keyring` and `Lem.Tui.Live`;
  a new import must be added there (T010b: generate or check the list).
- SQLite is linked into the binary already (`native/sqlite`, `DirectPInvoke`).

With it, the 101 capability tests and the 4 container tests pass in `buildpack-deps:bookworm-scm`, and
the container tests in `debian:bookworm-slim`, busybox, `ubuntu:20.04`, `amazonlinux:2`, `alpine:3.20`
and `fedora:41`; `initialize` answers in `distroless/static-debian12` as the main process.

## Measurements

Linux x64 (Docker 29.1.3), medians of 5–7 runs, wall time from the host:

| Step | Time |
|---|---|
| `docker run --detach … sleep infinity` | 140–155 ms |
| `docker cp` of the 43 MB binary | 52–62 ms |
| `docker exec -i` + envd start + `initialize` (glibc build, Debian) | ~100 ms |
| the same, static build (Debian / Alpine) | ~100 ms / ~87 ms |
| `docker exec <c> true` (the floor) | 55–75 ms |

envd itself starts and answers in about 25–35 ms above what `docker exec` costs; the static build
starts as fast as the dynamic ones. A whole bootstrap (create, upload, exec, handshake) is under
400 ms.

## Risks

- **The static build's `DirectPInvoke` list** goes stale silently: a missing entry is a
  `DllNotFoundException` at run time, only in that build. CI must build it and run the suites with it
  (T010b).
- **musl** differs from glibc where envd might notice: no NSS (user and host lookups use files only),
  and a slower `malloc` (the GC allocates most memory itself). envd's suites pass; heavier workloads (kernels, the component installer's downloads) are untested.
- **arm64** was not tried (no arm64 Docker host here); the same recipe applies to
  `linux-musl-arm64`.
- Docker's `exec` API through the CLI; a provider could use the Engine API directly (hijacked
  streams) to avoid a process per environment. Not needed for correctness.

## Recommendations

- **T010b**: publish fully static Linux builds (x64, arm64) as the envd that providers upload to
  other machines; CI builds them in the Alpine SDK image and runs `DOCKER_TESTS=1` with them in a
  few images (one without OpenSSL, one with an old glibc, Alpine).
- **T502 / T216 (Docker providers)**:
  - `Platform`: Linux and the architecture from `docker image inspect --format {{.Architecture}}`;
    with a static build there is no C library to detect, and nothing to run in the container first.
  - `Upload`: copy a tree into `/` (parents need not exist), to a versioned path such as
    `/opt/lem/<version>/lem`, so containers shared by hosts of different versions keep both.
  - `Exec` (`Piped`): `docker exec -i`, with an explicit `--state` under the lease's home. Images
    without a shell: envd as the main process (`docker create --interactive --entrypoint`, upload,
    `docker start --attach --interactive`).
  - No orphan handling is needed for envd: it exits with its input.
- **T501 (SSH)**: the same binary fits any Linux host over `scp` + `ssh` (the glibc build would fail
  on older distributions).
