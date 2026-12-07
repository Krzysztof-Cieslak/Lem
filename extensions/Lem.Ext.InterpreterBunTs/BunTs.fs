/// `lem.interpreter.bun-ts` (spec §6.3): TypeScript cells in a persistent kernel on the pinned Bun.
/// A native extension that contributes one `InterpreterProvider`: the kernel's files (carried in the
/// binary, `KernelFiles`), its launch on `lem.runtime.bun`'s runtime, the host bridge's declarations
/// (`<global>.d.ts`, generated from the bindings' codecs), the prompt pack and `bun check`. See
/// README.md and docs/modules/interpreters.md.
module Lem.Ext.InterpreterBunTs.BunTs

open System
open Lem
open Lem.Contracts
open Lem.Contracts.TypeScript
open Lem.Effects
open Lem.Sdk

/// The extension's id: `lem.interpreter.bun-ts`.
let id = Product.extensionId "interpreter.bun-ts"

/// The interpreter's id, the value of the interpreter variant.
[<Literal>]
let InterpreterId = "bun-ts"

/// The runtime it runs on: `lem.runtime.bun`'s.
[<Literal>]
let RuntimeId = "bun"

/// The Bun it needs: the pinned one (the kernel relies on `Bun.Transpiler`'s replMode, `bun check`
/// and `Bun.ModuleGraph` as 1.4.5 has them).
let requires: ComponentRef list = [ { Id = RuntimeId; Version = "1.4.5" } ]

/// What the kernel can do: no snapshots (Jupyter semantics plus the journal, spec §6.5), awaited
/// host calls, no packages yet.
let caps: InterpreterCaps =
    {
        Snapshot = false
        AsyncHostCalls = AsyncHostCalls.Await
        Packages = None
        Deterministic = false
    }

/// The kernel's entry point, and the directory with the bridge's declarations for `bun check`.
let launch: InterpreterLaunch =
    {
        Runtime = RuntimeId
        Program = [ "${asset.main.ts}"; "--bindings=${bindings}" ]
    }

/// The kernel's files, from `KernelFiles` (generated from packages/kernel-bun-ts/src).
let assets: RuntimeFile list =
    KernelFiles.all
    |> List.map (fun (name, content) -> { Name = name; Content = content })

let private nullSchema = Schema.ofKind SchemaKind.Null

/// The bridge's declarations as a global script: `declare namespace <global> { … }` with every
/// binding (`shell.run` in `const shell: { run(…) }`), `finish`, and the types they use.
let declarations (surface: BindingSurface) : string =
    let methods =
        surface.Bindings
        |> List.map (fun binding ->
            ({
                Name = binding.Path
                Description = binding.Description
                Parameters =
                    binding.Params
                    |> List.map (fun p ->
                        ({
                            Name = p.Name
                            Description = p.Description
                            Schema = p.Schema
                            Optional = p.Optional
                        }
                        : Parameter))
                Returns = binding.Returns
            }
            : Method))

    let finish: Method =
        {
            Name = "finish"
            Description =
                Some
                    "Ends the turn with a result the host checks. If it is rejected, this throws with the reasons (code finishRejected): fix the result and call it again."
            Parameters = [ Parameter.required "result" surface.Finish ]
            Returns = nullSchema
        }

    // Only groups that have bindings (a session may leave a group out).
    let groups =
        surface.Groups
        |> List.filter (fun (group, _) ->
            surface.Bindings
            |> List.exists (fun b -> b.Path.StartsWith(group + ".", StringComparison.Ordinal)))

    DeclarationFile.render
        {
            Layout = Layout.Global(surface.Global, surface.Description)
            Types = []
            Members = Member.ofPaths groups (finish :: methods)
        }

/// The binding files: `<global>.d.ts`, which the kernel's checker reads, and its text without the
/// generated-file header for the prompt.
let bindings (surface: BindingSurface) : BindingFiles =
    let text = declarations surface

    let header = DeclarationFile.Header + "\n\n"

    {
        Files =
            [
                {
                    Name = surface.Global + ".d.ts"
                    Content = text
                }
            ]
        Declarations =
            if text.StartsWith(header, StringComparison.Ordinal) then
                text.Substring header.Length
            else
                text
    }

let private withGlobal (text: string) =
    text.Replace("{global}", Product.kernelGlobal)

/// Lines of prompt text or code, `{global}` the bridge's global.
let private text (lines: string list) : string = withGlobal (String.concat "\n" lines)

let private example (title: string) (code: string list) : PromptExample = { Title = title; Code = text code }

let private cells =
    "You act by writing TypeScript cells. They run one at a time in a persistent kernel (Bun): top-level declarations (`const`, `let`, functions, types) stay defined for later cells, and top-level `await` works."

let private intent =
    "- Start every cell with one line `// intent: <what the cell is for>`."

let private texts =
    "- Put file bodies, commit messages, patches, a command's input and any text with backticks or more than a few lines in the `cell` tool's `texts`, never in a template literal: `{\"code\": \"…\", \"texts\": {\"notes\": \"…\"}}` makes `notes` a string constant before the code runs, with nothing to escape. Pass texts on by name."

let private jobs =
    "- Run long builds, test runs and watches (`gh pr checks --watch`) as background jobs, never with `&`, `nohup` or sleep loops: `{global}.jobs.start(command)` returns at once with the job's id; `{global}.jobs.output(id)` shows its latest output, `{global}.jobs.wait(id, { timeoutMs })` waits within the cell's time, `{global}.jobs.kill(id)` stops it. When a job ends on its own you get a message with its exit code and last lines, between your steps or as a new turn. To wait longer than a cell, end the turn with `{ kind: \"waiting\", jobs: [id], note }`: the turn resumes when they end. Kill the jobs you no longer need before you finish."

/// A cell's wall time in the kernel-first pack (T304k): waits for host calls count, runs go on.
let private wallTime =
    "- A cell may take 30 minutes in all unless configured otherwise, waits for its host calls included (a workflow or an agent it runs); give the `cell` tool a `timeoutMs` for a longer one. When that time runs out the cell is stopped, but the runs it started go on: its result names them, a message tells you when each ends, and to wait for them end the turn with `{ kind: \"waiting\", runs: [id], note }`."

/// Jobs in the kernel-first pack (T145): a build or test waited for right away is a `shell.run`; jobs are
/// for work that runs while the model does something else, or longer than a cell.
let private jobsKernelFirst =
    "- Run a build or test you wait for right away with `{global}.shell.run` and a `timeoutMs`. Background jobs are for work that runs while you do something else, or longer than a cell (watches such as `gh pr checks --watch`, servers), never `&`, `nohup` or sleep loops: `{global}.jobs.start(command)` returns at once with the job's id; `{global}.jobs.output(id)` shows its latest output, `{global}.jobs.wait(id, { timeoutMs })` waits within the cell's time, `{global}.jobs.kill(id)` stops it. A job that ends before a call of yours saw it end sends you a message with its exit code and last lines, between your steps or as a new turn. To wait longer than a cell, end the turn with `{ kind: \"waiting\", jobs: [id], note }`: the turn resumes when they end. Kill the jobs you no longer need before you finish."

let private imports =
    "- `process`, `Bun` and `require` are not globals: import what you need, e.g. `const path = await import(\"node:path\")`."

let private finishing =
    "- End the turn with `await {global}.finish(result)`, with a result of the type `finish` declares. The host checks it; if it is rejected, the call throws with the reasons: fix the result and finish again."

let private writeAndCommit =
    example
        "Write a file and commit it, their texts in `texts` (here `\"texts\": {\"notes\": \"# Notes…\", \"message\": \"Add the notes…\"}`):"
        [
            "// intent: add the release notes and commit them"
            "await {global}.fs.write(\"docs/notes.md\", notes)"
            "const commit = await {global}.shell.run(\"git add docs/notes.md && git commit -F -\", { stdin: message })"
            "commit"
        ]

let private watchCi =
    example
        "Watch CI in a background job, and end the turn waiting for it:"
        [
            "// intent: wait for the pull request's checks outside the turn"
            "const ci = await {global}.jobs.start(\"gh pr checks --watch --fail-fast\", { name: \"CI\" })"
            "await {global}.finish({ kind: \"waiting\", jobs: [ci.id], note: \"the pull request's checks\" })"
        ]

/// How the model writes cells (spec §6.9, §6.10, §19.2), as it was before T146a: single steps.
let private concise: PromptPack =
    {
        Fence = "ts"
        Instructions =
            text
                [
                    cells
                    ""
                    intent
                    "- Work through the `{global}` bridge declared below, e.g. `await {global}.shell.run(\"git status\")` or `await {global}.fs.read(\"src/app.ts\")`. Paths are relative to the workspace. The host checks every call: a call that fails throws an error with a `code`: `invalidArguments` (with the reasons), or `failed`, whose `data.code` says why (e.g. `notFound`)."
                    "- The value of a cell's last expression comes back to you and stays available as `Out[\"<cell id>\"]`: a string as its text, a command's result as its output and exit code, a file or lines you read as numbered lines, an edit as the lines it left, anything else as a preview. End a cell with what you want to see; print with `console.log` only to see several things. Keep large values in variables and pass them on by name; text beyond a limit is cut in the middle."
                    texts
                    "- Edit files with `{global}.fs.edit` (text to replace, which must occur exactly once) or `{global}.fs.editRange` (exactly the lines of a range you read, if they did not change since), not by rewriting whole files or splicing text by hand."
                    "- A plain search (`grep -n`, `rg -n` or `git grep -n` as one command, no pipes) also returns `matches`: the lines it found as one-line ranges, checked against their files, so `{global}.fs.editRange(found.matches[0], text)` replaces the first without copying it. A command that times out is killed and keeps what it printed."
                    jobs
                    imports
                    finishing
                ]
        Examples =
            [
                example
                    "Look around, keeping what you find in variables:"
                    [
                        "// intent: find the tests that mention retries"
                        "const found = await {global}.shell.run(\"git grep -n retry -- tests\")"
                        "found"
                    ]
                example
                    "Change text in a file (changes apply in order) and check the change:"
                    [
                        "// intent: rename the helper, retry five times, and run its tests"
                        "await {global}.fs.edit(\"src/retry.ts\", [{ old: \"retryOld(\", new: \"retryNew(\", all: true }, { old: \"const attempts = 3\", new: \"const attempts = 5\" }])"
                        "const run = await {global}.shell.run(\"bun test test/retry.test.ts\")"
                        "run"
                    ]
                example
                    "Read some lines and replace exactly them (data.code stale if they changed since they were read):"
                    [
                        "// intent: bound the retry loop"
                        "const loop = await {global}.fs.read(\"src/retry.ts\", { lines: [40, 52] })"
                        "await {global}.fs.editRange(loop, loop.text.replace(\"while (true) {\", \"for (let i = 0; i < max; i++) {\"))"
                    ]
                writeAndCommit
                watchCi
                example
                    "Finish the turn:"
                    [
                        "// intent: report what was done"
                        "await {global}.finish({ kind: \"done\", summary: \"Renamed retryOld to retryNew and retry five times; its tests pass.\", verify: \"bun test test/retry.test.ts\" })"
                    ]
            ]
    }

/// How the model writes cells working in the kernel (spec §6.10, T146a): the core's instructions
/// say why (`codeact.prompt.style`); this says how in TypeScript, and its examples read, search and
/// edit through the bridge and use what earlier cells kept by name. A session runs them in order,
/// so later examples use names earlier ones declared (each name declared once).
let private kernelFirst: PromptPack =
    {
        Fence = "ts"
        Instructions =
            text
                [
                    cells
                    ""
                    intent
                    "- Work through the `{global}` bridge declared below, e.g. `await {global}.fs.read(\"src/app.ts\", { lines: [1, 80] })`, `await {global}.repo.grep(\"retry\", { path: \"src\", glob: [\"*.ts\"] })` or `await {global}.shell.run(\"bun test\")`. Paths are relative to the workspace, or to the directory `await {global}.cd(dir)` sets for later calls and cells (results show paths relative to it; `{global}.cd()` goes back). The host checks every call: a call that fails throws an error with a `code`: `invalidArguments` (with the reasons), or `failed`, whose `data.code` says why (e.g. `notFound`)."
                    "- The value of a cell's last expression comes back to you and stays available as `Out[\"<cell id>\"]`: a string as its text, a command's result as its output and exit code, a file or lines you read as numbered lines, a search as the lines it found, an edit as the lines it left, anything else as a preview. End a cell with what you want to see, cut down in TypeScript (`.filter`, `.map`, `.slice(0, 20)`, `.length`); print with `console.log` only to see several things. What you are shown is cut in the middle beyond a limit; the variable keeps far more (a file you read whole, a command's output up to a much larger limit, beyond which `stdoutOverflow` says where all of it is)."
                    texts
                    "- What `{global}.fs.read(path, { lines: [first, last] })` returns, each match of `{global}.repo.grep` and each of an edit's `ranges` is a range: `{global}.fs.editRange(range, text)` replaces exactly its lines if they did not change since (else `data.code` is `stale`). `{global}.fs.edit(path, { old, new, all? })` replaces text that occurs exactly once (every occurrence with `all`)."
                    "- `{global}.shell.run(command)` runs one command line and returns its exit code, `stdout` and `stderr`; a command that times out is killed and keeps what it printed. Find the lines you need in its output in TypeScript (`run.stdout.split(\"\\n\").filter(…)`), not with pipes."
                    jobsKernelFirst
                    wallTime
                    imports
                    finishing
                ]
        Examples =
            [
                example
                    "Search, keeping the matches in a variable:"
                    [
                        "// intent: find the retry loops"
                        "const loops = await {global}.repo.grep(\"while (true) {\", { path: \"src\", glob: [\"*.ts\"], literal: true })"
                        "loops"
                    ]
                example
                    "In the next cell, use them by name: read a match with the lines after it, and replace exactly those lines (data.code stale if they changed since they were read):"
                    [
                        "// intent: bound the first loop"
                        "const at = loops.matches[0]"
                        "const loop = await {global}.fs.read(at.path, { lines: [at.start, at.start + 12] })"
                        "await {global}.fs.editRange(loop, loop.text.replace(\"while (true) {\", \"for (let i = 0; i < max; i++) {\"))"
                    ]
                example
                    "Take the steps you know in one cell, and end it with what decides the next one:"
                    [
                        "// intent: rename retryOld at every call, then run the tests"
                        "const calls = await {global}.repo.grep(\"retryOld(\", { path: \"src\", literal: true })"
                        "for (const m of calls.matches) await {global}.fs.editRange(m, m.text.replace(\"retryOld(\", \"retryNew(\"))"
                        "const tests = await {global}.shell.run(\"bun test\")"
                        "tests.exitCode === 0 ? `${calls.matches.length} calls renamed; the tests pass` : (tests.stdout + tests.stderr).split(\"\\n\").filter((line) => line.includes(\"fail\")).slice(0, 20)"
                    ]
                example
                    "Read several files in one cell, and show only what matters:"
                    [
                        "// intent: see which configs set a timeout"
                        "const timeouts: { path: string; timeoutMs: number }[] = []"
                        "for (const path of (await {global}.repo.files({ path: \"config\", glob: [\"*.json\"] })).files) {"
                        "  const config = JSON.parse((await {global}.fs.read(path)).text)"
                        "  if (config.timeoutMs !== undefined) timeouts.push({ path, timeoutMs: config.timeoutMs })"
                        "}"
                        "timeouts"
                    ]
                example
                    "Pass values straight from call to call: the file's text goes to the command, and only the verdict comes back to you:"
                    [
                        "// intent: check the new config against the schema"
                        "const settings = await {global}.fs.read(\"config/app.json\")"
                        "const validation = await {global}.shell.run(\"bun scripts/validate.ts --stdin\", { stdin: settings.text })"
                        "validation.exitCode === 0 ? \"valid\" : validation.stderr.split(\"\\n\").slice(0, 10)"
                    ]
                writeAndCommit
                watchCi
                example
                    "Finish the turn, its summary built from what the cells kept:"
                    [
                        "// intent: report what was done"
                        "await {global}.finish({ kind: \"done\", summary: `Bounded the retry loop and renamed retryOld to retryNew at ${calls.matches.length} calls; the tests pass.`, verify: \"bun test\" })"
                    ]
            ]
    }

/// How the model writes cells in a prompt style (spec §6.9, §6.10, §19.2; `codeact.prompt.style`).
/// `Concise` is the pack as it was before T146a, byte for byte (golden: prompt.md).
let promptPack (style: PromptStyle) : PromptPack =
    match style with
    | PromptStyle.Concise -> concise
    | PromptStyle.KernelFirst -> kernelFirst

/// The interpreter.
let provider: InterpreterProvider =
    {
        Id = InterpreterId
        Language = "typescript"
        Description =
            "TypeScript cells in a persistent kernel on the pinned Bun (node:vm context, Bun.Transpiler replMode, top-level await), type-checked with bun check."
        Requires = requires
        Launch = launch
        Assets = assets
        Bindings = bindings
        PromptPack = promptPack
        Check = Some CheckSpec.Kernel
        Caps = caps
    }

/// The package's manifest: native (the provider's bindings are a function), contributing the
/// interpreter. Its components are installed in the environment when a kernel starts there, not at
/// the host's bootstrap.
let manifest: Manifest =
    { Manifest.create id "1.0.0" Runtimes.Native with
        Description =
            Some
                "TypeScript cells on the pinned Bun: the bun-ts kernel, its launch, its bindings' declarations and prompt."
        Contributions = [ Declare.contribution InterpreterProviders.contributionType InterpreterId ]
    }

/// The package as a native extension.
let extension: Extension =
    {
        Manifest = manifest
        Activate =
            eff {
                return
                    Activation.create
                        [
                            Contribution.create InterpreterProviders.contributionType InterpreterId provider
                        ]
                        []
            }
    }

/// Every issue with the package's data: its manifest and its interpreter. Empty for what ships.
let check () : Issue list =
    Manifest.check manifest @ InterpreterProvider.validate provider
