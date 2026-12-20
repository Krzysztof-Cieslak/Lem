# Module spec: the TUI (`src/Lem.Tui`, `src/Lem.Tui.Live`, `lem`, `lem attach`)

Spec: §3 (clients; embedded mode: host, envd and TUI in one process), §17 (the client protocol),
§18 (a requested sandbox that cannot run is a persistent warning), §19.1–19.5 (a turn in the TUI, the grants view, sessions
that persist across disconnects), §20 (an Elm-style F# TUI). Task: T130.
Code: [`src/Lem.Tui`](../../src/Lem.Tui) (the pure core), [`src/Lem.Tui.Live`](../../src/Lem.Tui.Live)
(the terminal, the client, the composition roots); `lem` and `lem attach` in [`src/Lem.Cli`](../../src/Lem.Cli).
Tests: `tests/Lem.Tui.Tests`, `tests/Lem.Tui.Live.Tests`, the `tui-*` scenarios of the JIT-vs-native diff.

`lem` with no command starts a host for the current directory in its own process and the TUI on the
terminal it was started from. The TUI is a client of the client protocol like any other: in process
in embedded mode (`HostClient.embedded`), over the local listener with `lem attach` (the host `lem
serve` runs). Without a terminal (input or output redirected) `lem` prints the usage, as before.

## Architecture

Elm-style (spec §20): a model, messages, a pure `update` that gives the next model and the commands
to send, and a pure `view` that draws the model as a frame.

| Piece | Where |
|---|---|
| Columns of text: grapheme clusters, wide and zero-width characters, cutting, wrapping (`Text`) | `Lem.Tui/Text.fs` |
| Colours (16, the 256 of the xterm palette, 24-bit) and their lowering, styles, spans, rows, frames (`Ui`) | `Lem.Tui/Ui.fs` |
| What the terminal draws (`Terminal`), themes (`Theme`), the TUI's slots (`TuiSlots`) | `Lem.Tui/Theme.fs` |
| Markdown parsed and drawn as rows (`Markdown`), code highlighting (`Highlight`) | `Lem.Tui/Markdown.fs` |
| The product's name in blocks (`Wordmark`) | `Lem.Tui/Wordmark.fs` |
| Commands (`TuiCommand`, `Commands`) | `Lem.Tui/Commands.fs` |
| VT output: entering and leaving, SGR, the difference between two frames (`Vt`) | `Lem.Tui/Vt.fs` |
| A small terminal emulator for tests and the fake (`VtScreen`) | `Lem.Tui/VtScreen.fs` |
| Key decoding: CSI, SS3, CSI u, modifyOtherKeys, Alt, bracketed paste, the mouse wheel (`Keys`) | `Lem.Tui/Keys.fs` |
| The prompt editor (`Editor`) | `Lem.Tui/Editor.fs` |
| The session as a client sees it: state and the merged log (`Timeline`) | `Lem.Tui/Timeline.fs` |
| The detail (`Verbosity`), the transcript's items one selects, expands and collapses (`ItemId`, `Fold`, `Items`) | `Lem.Tui/Items.fs` |
| Model, messages, commands, cards, `update` (`App`) | `Lem.Tui/App.fs` |
| The screen (`View`) | `Lem.Tui/View.fs` |
| The terminal capability (`Tty`, `ITty`) and its fake (`FakeTty`) | `Lem.Tui/Tty.fs` |
| The loop (`Runtime`, `Inbox`) | `Lem.Tui/Runtime.fs` |
| The real terminal (`LocalTty`) and its P/Invokes | `Lem.Tui.Live/LocalTty.fs`, `Native/` |
| The client (`TuiClient`) and the composition roots (`TuiMain`) | `Lem.Tui.Live/TuiClient.fs`, `TuiMain.fs` |

- **The loop** (`Runtime.run`) folds messages from an `Inbox` (keys, ticks, the host's
  notifications, commands' outcomes), draws after each batch (`View.render`: the model settled, and
  its frame; the settled model is kept), and writes only the rows that changed
  (`Vt.diff`, in a synchronized update). Rows use exactly the terminal's columns (display widths: wide
  characters take two, combining marks none) and automatic wrap is off; a row that fills the width is
  not followed by an erase to the end of the line, which would take its last column (with wrap off the
  cursor stays there; T133i). Commands run one at a time in order on a worker; those sent
  before quitting go out before it returns. Keys come from the terminal through `Keys.decode`; a lone
  `ESC` waits 40 ms for the rest of a sequence. Ticks (100 ms while something moves, else 500 ms)
  move the clock on. The loop reads the terminal's size before it handles a batch with keys or a
  tick (only the loop tells the model the size), so resizes are noticed on ticks, and keys typed
  after a resize are handled at the new size even before a tick: the wheel scrolls the room the
  person sees.
- **The model folds the protocol's events.** The session's state is the session machine's own
  `evolve` over `session/subscribe`'s feed (a snapshot replaces what came before); the transcript is
  the session's events and its context events merged as `ContextLog.merge` merges them (a context
  event after the session event its cause names). Events arrive once: a replay after a reconnect
  changes nothing. Pending grant requests are `grants/pending` and then `grants/subscribe`'s events,
  for this session or the host (a session's install asks before the session exists).
- **Commands are data** (`Cmd`): prompt (steer or queue), interrupt, answer a request, answer a grant,
  redraw, quit. Their idempotency keys start with the run's prefix (`tui/<id>`), so a key is one
  intent: prompts are numbered, an interrupt is keyed by its turn, an answer by its request.
- **The terminal is a capability** (`Tty`: read, write, size, the token last). `LocalTty` is the real
  one: raw mode with termios (`cfmakeraw` on an opaque copy of the modes) on Linux and macOS; on
  Windows virtual terminal input and processing and UTF-8 code pages on the console, input read as
  key records (`ReadConsoleInputW`) and output with `WriteConsoleW`. A reader thread polls (100 ms)
  so it stops when the terminal is given back. The terminal is given back (`Vt.leave`, the saved modes)
  on quit, on the process's exit and on an unhandled exception. While the TUI draws, .NET's console
  writers write nowhere, and nothing else reads standard input (the host's processes have their own).
- `FakeTty` is the deterministic one: input the test types, output on a `VtScreen`.

## A turn on the screen (spec §19.2)

```
┃ replace deprecated Http.retry with RetryPolicy in billing

  I'll look at the call sites first.
  ◇ Read     src/Billing/Client.fs                                        ✓ 0.2s
  ◆ Edit     src/Billing/Client.fs                                        ✓ 0.3s
  ◇ Run      dotnet test tests/Billing                                     ✗ 48s
      exit 1
  ◇ Cell     rerun the tests                                               ✓ 46s
  ▸ 1 cell (3 lines)                            [Ctrl+O expand · Shift+↑ select]

  ✓ Done  Migrated 37 call sites to RetryPolicy.
    Evidence  dotnet test tests/Billing → 214 passed
    Verify    dotnet test tests/Billing
  ▣ lem · anthropic/claude-sonnet-5-5 · 1m39s

┃ › _
┃ anthropic/claude-sonnet-5-5 · env: default (local) · sandbox: off
lem · …/src/billing · session …00000000    Enter send · Alt+Enter newline  ● idle
```

- **Start screen**: a session without turns (nothing running, queued or asked, no history a
  snapshot replaced, not stopped) shows the product's name in blocks (`Wordmark`, drawn from
  `Product.Name`, so a rename redraws it; plain text when the terminal is too small) over the prompt's
  box in the middle of the screen, with the workspace and its branch and `Ctrl+P commands` under it
  and the notes a person should read first (an untrusted project, the host's warnings). The palette
  takes the name's place while it is open; the first prompt turns the screen into the transcript.
- **Layout**: the warnings at the top, the transcript under them from the top of the screen (its end
  when it is longer than the room), then what is asked, the prompts waiting, what happens, the
  prompt's box and the footer at the bottom.
- **Panels**: prompts sent, the prompt being typed and the cards are raised blocks: a bar at their
  left in the theme's colour (the card's for a card) and, where the theme paints panels (`dark`,
  `light`), the panel's background to the screen's edge with a row of padding above and below.
- **Prompt box**: the prompt being typed, and under it its info line: the main model, the
  environment (name and provider) and the sandbox driver that confines it (`env/get`'s `sandbox`:
  `bubblewrap`, `seatbelt`; the driver `none` shows as `off`, the host's default: the sandbox is
  opt-in, T137).
- **Footer**: the product, the workspace with its branch (`env/get`'s `branch`) and the session on
  the left (the product alone while selecting items, so their keys fit); the keys that apply (as many
  as fit beside the left side), whether the transcript is
  scrolled, what the session used (the context the last call held, its share of the window, and the
  cost: `73.4K (7%) · $2.11`, unless the sidebar shows it), the approval mode and the session's state
  (idle, the running turn, held, needs input, closed) on the right.
- **Approval mode** (spec §13.3, T134): `approvals: ask|auto|deny|off` in the footer, from
  `session/approvals` (`auto` in the accent colour; `deny` and `off`, which ask nobody, as warnings).
  Where no driver confines the commands (the default) auto says so as a warning:
  `approvals: auto · unsandboxed` (the auto-approved commands run with the user's rights); where the
  words do not fit, the mode alone. Switching auto on says once what it means: `approvals: auto ·
  unsandboxed: commands run unasked with your rights`, or `… confined by <driver>`. The TUI asks for it
  when the environment is known (the host names its confining driver) and again when a grant of `approvals.auto` or `approvals.yolo` is made, or any grant is revoked or expires (the
  TUI follows the grants log already: another client or `lem grants` may switch it). `Shift+Tab` and
  `/approvals` switch it (below). Yolo shows in the error colour (`approvals: yolo · unsandboxed`), and
  switching to it says `approvals: yolo · unsandboxed: everything runs unasked with your rights`, or
  `… confined by <driver>`; its activity lines say `yolo`.
- **Turn footer**: under each ended turn, `▣` with the product, the model its last call used, how
  long the turn took and how fast the model wrote (output tokens over the time its calls took).
- **Sidebar** (terminals 120 columns wide or more, 34 of them): the session's title (the one it was
  given, else its first prompt's first line), the context (tokens the last call held, the share of
  the window used), what the session cost, the model; the workspace and its branch at the bottom.
  What it shows comes from the replies' `used` (context events), so `lem attach` shows it too.
- **Banner**: the environment's warnings (`env/get`), every one on every screen while it exists:
  "runs unsandboxed" when the host asked for a sandbox (`auto`) that cannot run here (Windows, no
  bubblewrap; `Envs.warnings`, T113). The default, no sandbox, has no banner, only `sandbox: off` in
  the info line (T137); the `unconfined` golden screens keep the banner.
- **Transcript**: each turn's prompts (panels), what the model wrote, one activity line per action
  (`◇` reads and runs, `◆` changes; `Cell` with its `// intent:` line, `Read`, `Edit`, `Run`), its
  status (a spinner and the time while it runs, `✓`/`✗` and how long it took), a cell that ran in a new
  kernel (`↻ new kernel: <why>; names from earlier cells are gone`, from the receipt's `restarted`, in
  every verbosity; in full when verbose; T135), the first line of an
  error under a failed one, `auto` before the status of an action whose commands ran on auto approvals
  and `asked` before one a person allowed (the receipt's `approvals`; verbose lists each, with who let
  it run), the background jobs an action started (`▸ job j1 started  CI: gh pr checks --watch`, from
  the receipt's `jobs`, in every verbosity; T143), what an action did in words under its line (one row
  per line of the receipt's `activity`, `◆` for `Edit`, `◇` otherwise, the kind as a label padded like
  the actions' (`Read`, `Refs`, `Edit`, `Run`, `Test`, `Agent`, or a kernel's own word capitalized:
  `Review`) and its title: `◇ Refs     Http.retry → 4 matches in 2 files`; in every verbosity, quiet
  too; T205c), a job's end where the session delivered its notice
  (`▸ job j1 ended: <the notice's first line>`, as a steer or as the input of the turn it started),
  steering delivered at a step (`↳`), a compaction (`◇ Compact`: the earlier
  conversation is summarized; the summary in verbose), requests asked and settled, and the
  result card from the turn's `TurnEnd` (`✓ Done` with evidence and how to verify; `? Needs input`;
  `… Waiting`; `⏹ Interrupted`; `✗ Failed`; `✗ Abandoned`), with what its agent changed (below). The code of the cells not expanded is
  folded into one line (`▸ N cells (M lines)`, with the keys that show it where they fit).
- **Markdown**: what the model wrote, questions, and a result card's summary, evidence and check
  are Markdown (`Markdown.render`): headings, paragraphs, **strong**, *emphasis*, ~~strike~~
  (muted), `code`, links (their address after the text when it differs), lists (nested, ordered),
  quotes, fenced code with keyword highlighting for F#, TypeScript and JavaScript, JSON and shells
  (line by line), rules and GitHub's tables (columns narrowed to fit, cells cut with `…`). What it
  does not follow shows as the text it is; an unclosed fence (a reply still streaming) runs to the
  end. Words wrap at spaces, across styles; a word longer than a row is cut; code is cut, never
  wrapped at spaces.
- **Changes** (spec §19.2, T205b): when a turn ends, the TUI asks the host what its agent changed
  (`session/changes` for that turn) and keeps it in the model by turn (`Model.Changes`). A turn that
  changed files shows a row under its result card, `Changes   14 files +41 −37` with `[d]iff  [u]ndo`
  at the right; one that changed none (or a host without snapshots) shows nothing. With the result card
  selected (`Shift+↑`):
  - `d` shows the turn's patch under the row (added lines green, removed red, hunks accented; a patch
    the host cut says so), and `d` again hides it.
  - `u` asks what undoing the turn would do (`session/undo` without `expect`) and shows it: the files
    it puts back and those it keeps because they changed since. `y` undoes it on the workspace's tree
    the preview showed (`expect`); any other key, `Esc` too, cancels. Done, the status line says
    `Undone: N files` and the turn's changes are asked again. When the workspace changed since the
    preview (`moved`) it says so and to press `u` again; other refusals show as notices.
- **A question shows once**, where the agent asked it. The agent's question (`agent.question`)
  shows as its text, never its request's title; when it repeats what the reply just before it said
  (CodeAct asks with a reply's text), the reply is all that shows. `? Needs input` and the question
  card do not repeat it (the card shows it only when the transcript does not have it: earlier
  events replaced by a snapshot).
- **Drafts**: a reply without an action (no tool call, no receipt after it) that another reply of the
  same turn followed was a draft: CodeAct nudged the model on (`codeact.policy.textOnly = nudge`)
  and what came next replaced it. Drafts show only in verbose, dimmed.
- **Streaming**: what the model writes in the running turn shows (dimmed) as it arrives
  (`session/streaming`), and the status line says when it writes a cell; the recorded reply replaces it
  (a compaction's summary streams too, and its recorded collapse replaces it).
- **Verbosity** (`Ctrl+O` cycles): *quiet* (prompts, activity lines, result cards), *normal* (also what
  the model wrote and errors; the default), *verbose* (also every cell's code and the first 12 lines
  of what each action returned, a compaction's summary, the evidence's details for tools and drafts).
- **One item** (T133j): the transcript's items, an action (its activity line), what the model wrote,
  a compaction and a result card, can be selected and expanded or collapsed on their own, over the
  detail. `Shift+↑` selects the newest item (`Ctrl+↑` and `Alt+↑` too, where the terminal passes them
  on: Windows Terminal takes `Alt+↑` for its panes, macOS `Ctrl+↑` for Mission Control); `↑` `↓` move
  (past the newest, selecting ends), `Enter` or `Space` expands the item, or collapses it if it
  shows more than its line, `→` expands and `←` collapses, `Home` `End` select the oldest and the
  newest, and `Esc` ends selecting. Any other key ends it and does what it does (typing goes to the
  prompt); scrolling, `Ctrl+O` and `Ctrl+L` keep it. While selecting, the item has the keyboard over
  the prompt and the cards (their letters still answer: they end selecting). A click on an item
  expands or collapses it as `Enter` would, without selecting (see the mouse below).
  - *Expanded*: an action with its code and all it returned (verbose's bound of 12 lines does not
    apply), what the model wrote in full, a compaction with its whole summary, a result card with
    its evidence's details. *Collapsed*: an action's line alone (its new kernel's line stays), the
    first row of what the model wrote or of a result card (` …` says there is more), a compaction's
    line. A reply chosen this way shows even when quiet hides the others.
  - What was chosen is kept in the model by item (`ItemId`: a turn and the model's id for the call,
    or the turn and the reply's or compaction's number in it, or the turn's result card), stable
    while the transcript grows, so it stays as output arrives and streams, and when `Ctrl+O` changes
    the detail of everything else; it goes with the session shown.
  - The item selected has `›` at the left of its first row and a bar at the left of the others, and
    is brought into view when the selection moves or the item changes (`View.settle`: all of it, or
    its first rows when it is taller than the room); scrolling the view away leaves it there. The
    footer shows the keys.
- **Pending inputs**: steered prompts waiting for the next step and queued prompts, under the
  transcript, until a turn takes them.
- **Status line**: what happens (starting, the running action or "thinking"/"writing", a notice);
  no row when nothing does.
- **Scrolling**: at its end the transcript follows new output. Scrolled up (`PgUp`, the wheel), it
  stays on the rows it shows while output arrives, and the footer says `↑ scrolled · PgDn` (an arrow
  alone where the words do not fit): before each frame the runtime settles the model
  (`View.render`), which moves the scroll by the rows the transcript gained or lost and keeps it
  within the transcript, so scrolling back down starts at once. Back at the end (`PgDn` or the wheel,
  `Ctrl+End`, `Esc` with no turn running, or sending a prompt) it follows again.
- **The mouse**: the TUI asks for mouse reports (`?1000h`, in SGR's encoding `?1006h`): in the
  alternate screen terminals keep no scrollback and would send the wheel as `↑` `↓`, which go through
  the prompts sent. The wheel's vertical notches scroll (`KeyCode.WheelUp`/`WheelDown`, with their
  modifiers), and a press of the first button (`KeyCode.Click`, its cell from 0) on an item of the
  transcript expands or collapses it (T133j; `View.settle` keeps which item each row of the frame
  showed, `ItemsAt`, and the main column's width, so the sidebar's columns are not the transcript's);
  a click anywhere else, releases, the other buttons, drags and the horizontal wheel are dropped.
  Handling clicks takes nothing from selecting text: the reports already took the mouse. xterm's
  first encoding
  (`ESC [ M` and three characters) is read too, for terminals without SGR's (GNU screen 4, mosh
  before 1.4), so their reports never land in the prompt as text; a report cut between reads waits
  for its rest. On Windows the reports come as text in virtual terminal input mode (`LocalTty`'s),
  through ConPTY too (the PTY test sends one through it). Selecting text takes `Shift` while the TUI
  runs (`Option` in iTerm2, `Fn` in Terminal.app). `Vt.leave` turns the reports off with everything else on every way out (quit, the
  process's exit, an unhandled exception); a killed process leaves them on, as it leaves the
  alternate screen.

## Colours and themes (spec §19.6)

Every style the view draws comes from a `Theme`: colours by what they mean (text, muted, accent,
success, warning, error, the cards', panels, Markdown and code). `tui.theme` (`TuiSlots.theme`, a
core slot the host registers) picks it:

| `tui.theme` | Draws |
|---|---|
| `auto` (default) | `light` when the terminal says its background is light (`COLORFGBG`), else `dark` |
| `dark`, `light` | 24-bit colours on a background the theme paints itself (every row filled), with raised panels |
| `ansi16` | the terminal's own 16 colours and background: nothing its theme does not map |

- **Depth.** How many colours the terminal shows comes from the process's variables
  (`ColorDepth.detect`): `NO_COLOR` (any non-empty value) turns colours off and keeps bold, dim,
  italics, underline and reverse; `COLORTERM=truecolor|24bit` and the terminals known to draw 24-bit
  colour (Windows Terminal, iTerm2, WezTerm, kitty, Ghostty, VS Code; the Windows console with VT
  processing) give 24 bits; a `TERM` with `256color` the palette; anything else 16.
- **Lowering.** The frame is lowered to the depth before it is drawn (`Frame.lower`): 24-bit colours
  to the palette's nearest (the cube's or the grays'), or to the nearest of the 16. The painted themes
  need 256 colours or more: below that every choice draws `ansi16`, so nothing depends on how a
  terminal's theme maps the 16.
- `lem` reads `tui.theme` from the host's resolution (host config, `--variant tui.theme=light`, a
  trusted project's config); `lem attach` uses the default (the serving host's resolution is not its
  own).

The info line names the variables a person chose for the environment's commands (`vars: GH_TOKEN`, from `EnvSummary.variables`; never values). A project's request for a credential is a card like any grant request, offering `[y] once`, `[r] this repo` and `[n] deny` (no host-wide answer).


## Keys

| Key | Does |
|---|---|
| `Enter` | sends the prompt: **steered** into the running turn (delivered at its next step), or a new turn when idle; on the agent's question it is the answer |
| `Tab` | sends the prompt **queued**: its own turn after the work in progress |
| `Shift+Tab` | switches auto approvals for the session (no card open; as `/approvals`) |
| `Alt+Enter`, `Shift+Enter`, `Ctrl+Enter`, `Ctrl+J` | a new line in the prompt (Shift and Ctrl only where the terminal reports them) |
| `Esc` | interrupts the running turn (the control path); with none running, goes back to the transcript's end; while selecting items or in the palette, only ends that |
| `Ctrl+C` | clears the prompt, else interrupts the running turn; pressed again within 3 s, exits |
| `Ctrl+D` | exits when the prompt is empty |
| `↑` `↓` | moves between the prompt's lines; past the first or last, goes through the prompts sent |
| `←` `→` `Home` `End`, `Ctrl+A/E/B/F`, `Ctrl/Alt+←/→`, `Alt+B/F` | moves the cursor |
| `Backspace` `Delete`, `Ctrl+W`, `Alt+Backspace`, `Ctrl+U`, `Ctrl+K` | deletes |
| `PgUp` `PgDn`, the mouse wheel (or a trackpad) | scrolls the transcript: a page (its rows on the screen but two, kept for context), three rows a notch |
| `Ctrl+Home` `Ctrl+End` | goes to the transcript's top, its end |
| `Ctrl+O` | cycles the detail (quiet, normal, verbose) |
| `Shift+↑` (or `Ctrl+↑`, `Alt+↑`) | selects the transcript's newest item |
| While selecting: `↑` `↓`, `Enter` `Space`, `→` `←`, `Home` `End`, `Esc` | moves (past the newest, ends), expands or collapses the item, expands it, collapses it, goes to the oldest and the newest, ends selecting |
| On a selected result card with a `Changes` row: `d`, `u` | shows or hides the turn's patch; previews undoing the turn (`y` undoes, any other key cancels) |
| `Ctrl+L` | draws everything again |
| `Ctrl+P` | opens the command palette (`Esc` or `Ctrl+P` closes it) |
| `/` at the start of the prompt | the commands it may name show above the prompt; `Tab` completes the first, `Enter` runs it |

Steering by default matches spec §5 (a prompt reaches the agent at its next step boundary; with no
turn running it starts one); queueing is the deliberate second key.

## Commands (spec §19.5)

Commands are values (`TuiCommand`: a name, what it does, the keys that also run it, what it takes
after its name, and its action, `Commands.all`), so later screens add their own. They run from the
palette (`Ctrl+P`: a fuzzy search over names and titles, `↑` `↓`, `Enter`) or as a prompt that starts
with `/` (`//` sends a prompt that starts with `/`); a `/` prompt never reaches the agent, and one
that names no command says so.

| Command | Does |
|---|---|
| `/new` | leaves the session shown for a new one in the workspace (`session/create`) |
| `/sessions` | picks another session of the host (`session/list`, newest first) and shows it |
| `/runs` | the runs panel (below) |
| `/decisions` | the decisions panel (below) |
| `/grants` | the grants view (below) |
| `/workflow [name [key=value…]]` | starts a workflow of the catalog (`workflow/list`): without a name, a picker; a name alone opens the form for its inputs (below); `key=value…` starts it at once (a value is JSON, else text; the missing required inputs are named with their types) |
| `/<name>` | a workflow with `command: true`, as `/workflow <name>` |
| `/model provider/model` | sets `model.role.main` for the session from its next turn on (`session/overrides`) |
| `/detail` | cycles the detail (as `Ctrl+O`) |
| `/theme [auto\|dark\|light\|ansi16]` | changes the colours for this run (without a name: a picker) |
| `/approvals [ask\|auto\|yolo]` | asks for every command, runs commands written plainly in the workspace without asking, or runs everything without asking, sandbox or not (`session/setApprovals`: a person's session grant of `approvals.auto` or `approvals.yolo`; without a name it switches between ask and auto, and from yolo back to ask, as `Shift+Tab` does: neither ever lands on yolo). Refused, with the host's reason, where policy forbids it; also during a turn (the next command) |
| `/yolo` | as `/approvals yolo`: everything runs without asking (deny grants and policy still refuse) |
| `/exit` | leaves; the session stays |

Switching sessions ends the subscriptions of the one shown before the next starts (`TuiClient.run`),
and notices of any session but the one shown are dropped (`Following`): the model is the next
session's alone. Grants stay (they are the host's).

## Workflow inputs (T305c)

A workflow picked without inputs written (`/workflow` and the picker, `/workflow <name>`, `/<name>`)
opens a form for its inputs in the place of what is asked (`WorkflowForm`, `View.workflowForm`); a
workflow with no inputs starts at once. It has the keyboard until `Esc` closes it.

- **One field per input** of the catalog (`workflow/list`): its name, its type in a word and what is
  written; the selected field's description under the fields. Types: `string` is text, `number`,
  `integer`, `boolean`, `object` and `array` are checked as such, `any` (and a type the TUI does not
  know) is JSON, else text.
- **Defaults filled in**: a string's as it is, anything else as JSON. A field left at its default, or
  an optional one emptied, is not sent: the host fills the default in.
- **Checked as typed**: a value that is not of its type shows what is wrong beside the field (under it
  where both do not fit), `required` on an empty required one.
- **Keys**: `Tab`/`↓` and `Shift+Tab`/`↑` move between fields; a field is edited as the prompt is, on
  one line (a paste's lines are joined); a boolean switches with `Space`, `←` `→` (`t`/`y` true,
  `f`/`n` false, `Backspace` empties it); `Enter` starts the workflow (`workflow/start`) when every
  field holds a value of its type, else goes to the first wrong one and says why.
- The run it starts opens in the runs panel (below).

## The runs panel (spec §19.3, T215)

`/runs` opens it in the transcript's place; it has the keyboard until `Esc` closes it.

- **The list**: the host's runs (`run/list`), newest first: title, kind, status (once followed) and id.
  `↑` `↓` select, `Enter` opens one.
- **A run's timeline**: its title and kind, status, what it spent of its budget and how long it has run;
  then its steps (`RunTimeline.rows`, in `Lem.Runs`: pure, from runs' states), in the order they started,
  children under their parents: a mark (`✓` done, `✗` failed, `⊘` skipped, the spinner while running,
  `◻` waiting, `?` in doubt), the label, why it waits, failed or was skipped (else its kind), its cost
  and its time. A step with a child run (an agent, a goal, a sub workflow) has `▸`: `Enter` or `→` shows
  the child's steps under it (following its log), `←` hides them.
- **Controls**: a key acts only when `RunTimeline.controls` offers it for the run and the selected row
  (T215b). The footer lists them: the row's controls first, then the run's.
  - `p` pauses, `r` resumes and `c` cancels the run (`run/pause`, `run/resume`, `run/cancel`).
  - On a step waiting at an approval gate (its waiting reason, `TimelineRow.Approval`), `y` approves and `n` refuses (`run/answer`).
  - `b` raises the budget. It asks on the panel's last line for dollars, then optionally steps (`5`, `$2.50 10`); `Enter` sends `run/extendBudget`, and the host asks for and answers its `budget.raise` grant as the person. `Esc` cancels.
  - `f` forks the run at the selected step (`run/fork`), and `R` relaunches it (`run/relaunch`): root workflow and goal runs only. The new run opens in the panel and is followed, and its header says where it came from.
  - `a` attaches to the session the selected step works in: it leaves the session shown and opens that one, as the session picker does.
  - `Esc` goes back to the list.
- A workflow started here (the form, `/workflow <name> key=value…`, `/<name>`) opens in the panel on its
  timeline once `workflow/start` answers, instead of notices for its steps and end (T305c): the runs
  followed (`FollowedRun`: started here, opened here, the workspace's active ones) make no notices.
- **In the sidebar** (wide terminals, T215c): the workspace's workflows and goals (`run/list`'s entries
  whose workspace is the session's): the active ones, this session's first, with a mark, the title, what
  they spent and for how long, and what one waits on under it (`◻ approval: Open PR?`); then the last
  three that ended (`✓ lint-fix 4m ago`), and `+ more · /runs` when they do not fit. Active ones are
  followed quietly, so they move live, with their latest progress note under them (`◇ halfway`, T304j); the
  list is asked for again every 20 s, every 2 s while the session runs a turn (T304j: runs its cells start
  show up at once), and when a workflow starts here. Runs this session started (`RunEntry.Session`) are
  followed too, whatever their kind or workspace, and a note they post shows in the transcript as
  `◇ run <id>: <text>`. Without the sidebar the footer says `● 2 runs · 1 waiting`. Runs record their workspace and the
  session that started them (`RunEntry`); `run/list` gives each one's status, spend and what it waits on
  (`RunListed`).
- Attach, fork, relaunch and raising a budget from here: T215b. The graph layout (`Tab`): T307.

## The decisions panel (spec §19.4, T303a)

`/decisions` opens it in the transcript's place (closing the runs panel); it has the keyboard until `Esc`
closes it. A workflow started here closes it for the runs panel.

- **Feed** (P4 a): `ledger/list` with every status and `ledger/workspace` when it opens, on `r`, and every
  20 s while it is open (`Msg.Tick`); nothing is polled while it is closed.
- **The list**: a status mark and word (`◆ conflicted`, `● open`, `✓ settled`, `✗ discarded`, `→ superseded`),
  the scope (`this session`, `session`, `repo`, `repo:<path>`) and the question, with marks for `stale`,
  `history missing` (`GitStatus.Missing`), `other branch` (`Elsewhere`) and `uncommitted` (in `ledger/workspace`'s
  `Uncommitted`); conflicted first, then open, settled, the rest. The header has the open and conflicted
  counts, the branch (`detached` without one) and `N uncommitted` when the host has a git store. `↑` `↓`
  select, `Enter` opens one.
- **Filters** (pure, on the summaries listed: `App.decisionShown`), keys on the panel's last line: `s` status
  (open + conflicted, the default; open; settled; conflicted; all), `c` scope (all; this session; this repo),
  `b` branch (all; this branch: present or never in git; other branches; history missing).
- **A decision** (`Enter`): `ledger/get`, and `ledger/subscribe {decision}` replayed from its first event and
  then live (`Decision.evolve`, each event once; `ledger/gitStatus` updates its git line); `Esc` goes back and
  cancels the subscription (`TuiClient`'s `DecisionFeeds`). It shows scope, key, response, who opened it and
  when, stale, where its history in git is (history missing says that restoring the `.lem/ledger` files from
  git is a person's act, outside lem), uncommitted, the context, options, criteria, findings with their status,
  suggestions, the settlement and its note, the effective why with its source and the drafts, anchors (lost
  ones marked), a conflict's candidates (answer, by, time, hash) and the history (time, event, by). `↑` `↓`
  `PgUp` `PgDn` `Home` scroll (no further than its last row); `r` gets it and the list again.
- **Actions** (owners only, `Setup.Owner`; offered by status, `App.decisionControlsOf`, and listed on the last
  line): an open decision settles with the decision card's keys (`y`/`n`, the options' numbers, numbers mark
  and `s` settles many, `t` writes a text answer), `N` writes a note sent with it, `a` adopts the latest drafted
  why; `w` writes why (open, settled); `o` reopens (settled); `x` twice discards (open, settled); `P` promotes a
  session decision to the host's repository, a path prefix written first (empty: all of it); a candidate's
  number resolves a conflict (`ledger/resolveConflict`, every other candidate rejected). Keys of these commands
  are `<decision>/<seq seen>/<action>[/<digest>]`, as decision cards key theirs. The host's refusal shows on the
  panel's line; once taken, the decision, the list and the workspace are asked for again. No supersede (P6 b).
- **Sidebar and footer**: once the panel listed them, a `Decisions` section with the open and conflicted counts
  (wide terminals), or `◆ N decisions` in the footer.

## The grants view (spec §19.4, T303b)

`/grants` opens it in the transcript's place (closing the decisions and runs panels, which close it in turn;
a workflow started here closes it for the runs panel); it has the keyboard until `Esc` closes it. The cards
stay as they are, one at a time.

- **Feed**: `grants/list {all: false}` when it opens, and again on `a`, which switches between the grants in
  force and every grant (`{all: true}`, with each one's status). After that the grants log's events the TUI
  already follows (`grants/subscribe` → `Msg.Grant`) keep it live, each once (by the list's sequence number): a
  grant made is added, a revoked or expired one changes its status and leaves the grants in force (a `once`
  grant is spent as it is made). A list older than the events already folded is asked for again. No polling.
- **Pending requests**: every request a card would show (this session's and the host's), oldest first: its
  summary, who asks (the agent or extension, else the principal), the scopes it offers and its age.
- **Grants**: oldest first: effect (`allow`, `deny`), action, resource, scope (`this session`, `session`,
  `repo <repo>[:<path>]`, `host`, `once`), who made it, `until <time>` when it expires, and the status when
  every grant shows. Grants of `approvals.auto` and `approvals.yolo` show like any other.
- **Keys**: `↑` `↓` select across both sections. `Enter` on a request shows it in full (action, resource, the
  requester, when it was asked, the scopes offered, its evidence) and answers it with its card's keys (`y` once,
  `s` session, `r` repo, `a` host: only the scopes it offers; `n` deny), so any request can be answered out of
  order; `Tab` picks a suggestion for a persistent answer, as on the card. `Enter` on a grant shows every field
  (id, effect, action, resource, scope, who made it and when, expiry, reason, origin, status, and a revocation's
  person, time and reason). `R` there writes an optional reason on the panel's last line; `Enter` sends
  `grants/revoke {grant, reason}`, `Esc` cancels. The host's refusal shows on the panel's line. `Esc` goes back,
  then closes.
- **Cards wait**: while the view is open, permission cards are not shown (the view lists and answers them; their
  keys mean other things there); other cards show as under the other panels. A failed `grants/list` stops loading
  and shows why on the panel's line (`a` lists again). A revoke whose grant stops being in force meanwhile closes its
  editor and says so.
- **Viewers** (`Setup.Owner` false; identity.md: viewers see the grants view, owners revoke) see the same rows
  without answer or revoke keys.
- Revoking an `approvals.auto` or `approvals.yolo` grant switches the approvals off; the footer's mode is asked
  for again on the `Revoked` event, as for `lem grants revoke`.
- Not here: making grants (`grants/grant`; `lem grants allow|deny` does), answering several requests with one
  key, grouping requests by turn or call.

## Cards: what the person is asked (spec §19.4)

The first open card has the keyboard; `(1 of N)` says more wait (batched, oldest first). Permissions
come first (a tool call waits on them), then the session's open requests the TUI can answer
(`initialize` offers `confirm`, `choice`, `agent.question`, `decision.outcomeUnknown`), and the ledger's
decisions (`ledger.decision`) when the person owns the host (`Setup.Owner`: embedded and `lem attach`); requests
only another client can answer (or decisions, for a viewer) are listed as waiting.

| Card | Shows | Answers |
|---|---|---|
| Permission (`grants/pending`, this session's or the host's: an install, T127b's shell commands, writes and connections) | summary, action and resource, evidence (up to six: which turn and call asked, the command line, …) | `[y]` once, `[s]` this session, `[r]` this repo, `[a]` always on this host (only the scopes the request offers; the keys `lem run` uses, `GrantPrompts`), `[n]` deny once; with suggestions, `Tab` picks the pattern a persistent answer grants (below) |
| Decision (`decision.outcomeUnknown`, crash recovery) | the question, the call (its code), the end of what it printed, the selected option's detail | `[c]`ompleted, `[f]`ailed, `[r]`erun, `[i]`nspect (an option's first letter, or its number) |
| Confirm | the message | `[y]` `[n]` |
| Choice | the question | `[1]`…`[n]` |
| Question (`agent.question`) | that the agent waits for an answer (the question itself only when the transcript does not show it) | the prompt's text and `Enter` |
| Decision of the ledger (`ledger.decision`: `lem.ledger.ask`, or the agent's question, T301g; owners only) | the question (an agent's question only when the transcript does not show it), a cell's decision's context (its first 6 lines), the options and the selected one's body (4 lines) | `ledger/settle` keyed `<request id>/<request seq>/<answer digest>` (the same answer again settles once; another, e.g. after a refusal, is sent anew): text: the prompt's text and `Enter`; yes/no: `[y]` `[n]`; one of: `[1]`…`[n]`; many of: `[1]`…`[n]` mark (marks belong to their card), `[s]` sends; `[x]` twice in a row (`Ctrl+X` twice for text) discards (`ledger/discard`), any other key in between takes it back; the card asks `ledger/get` once for the decision's latest drafted why and shows it (T301h): `[a]` (`Alt+A` for text) adopts it, sent as the settlement's `draftRevision` |

`←` `→` (or `Tab`, `Shift+Tab`) select an option and `Enter` answers with it. On a permission whose request
suggests broader patterns (`Suggestions`, e.g. `npm run *` for `npm run build`) and offers a persistent scope,
`Tab` (`Shift+Tab` back) cycles the pattern a session, repo or host answer grants instead: the resource asked
for, each suggestion, and back; a row (`s/r/a grant npm run *  · tab 1/2`) says which, and it is sent as
`GrantAnswer.Resource` (`None` for the resource asked for). Once and deny always answer the resource asked for.
A broader grant lets the host close sibling requests it covers (`Covered`). Cards without suggestions keep
`Tab` for the options. An answer being sent
shows as sending and is not sent twice; one the host refuses can be given again.

## The client protocol

The TUI uses `session/create` (or `session/list` to resume), `env/get`, `session/subscribe`,
`session/context`, `session/prompt`, `session/interrupt`, `session/answer`, `grants/pending`,
`grants/subscribe`, `grants/answer`, `session/overrides` for `/model`, and `session/approvals` and
`session/setApprovals` for the approval mode (host.md, T134). T130 added:

| Method | Params → result | Least role |
|---|---|---|
| `session/context` | `{session, after}` → runs until cancelled, sending `session/contextEvent` `{session, item}` (a context event with its envelope) after `after`, then live, and `session/streaming` `{session, turn, fresh, text, tool?}` as the model writes | viewer |

Streaming is not durable: the host taps the model streams of running turns (`Streams.runner` around
CodeAct's runner, `ChatStream.tap`: text deltas and tool calls started) and sends them to the
session's `session/context` subscribers; the complete reply arrives as its context event.

## `lem`, `lem attach`

```
lem [--session <id> | --continue] [--title <text>] [--model <provider/model>]
   [--surface cells-only|hybrid] [--variant <slot>=<value>]...
lem attach [--session <id> | --continue]
```

- `lem` starts the host (its errors are printed before the TUI starts), then a new session; `--session`
  resumes one, `--continue` the workspace's newest. A new session creates the workspace's environment,
  which may first ask for permissions (installing Bun): they show as cards while the TUI says it is
  starting.
- An untrusted project: the TUI says that its config is not read and that `lem trust` trusts it (the
  host reads project config only at its start).
- The host's warnings (an extension that failed to load, …) are shown at the top of the transcript.
- On exit the terminal is given back and the session's id is printed with how to continue it; the
  host stops (turns are interrupted; they are recovered at the next start).
- `lem attach` finds the listener in the data directory (`listener.json` and its token) and shows a
  session of that host; sessions persist across disconnects (spec §19.5): the TUI subscribes from the
  start of the session's log and the context log, so what happened while away is there.

## Native AOT

`tui-view` (every scripted screen at two sizes, widths of sample text, wrapping, key decoding and a
frame difference), `tui-loop` (the loop on a fake terminal: a permission given, an interrupt, Ctrl+C
twice, the commands in order) and `tui-protocol` (the new notices' JSON, the least role, and the
terminal check's P/Invoke without a terminal).

## Testing

- `Lem.Tui.Tests`: approval modes (golden renders of a turn whose commands ran on auto approvals and one
  a person allowed, unsandboxed at 80, 40 and 24 columns and verbose, and confined by bubblewrap;
  `Shift+Tab` and `/approvals` switching, the note without a sandbox and with one, a refusal's reason, the mode asked for with the environment and after grants of auto approvals); the
  start screen (the wordmark, the first prompt to the transcript, golden
  renders with and without the palette); commands (parsing, the palette's search, `Ctrl+P`, `/model`, `/theme`, `/new`
  and `/sessions`, completion, golden renders of the palette and of `/` suggestions); usage (a turn's speed, the footer's usage, the sidebar at 130 columns); Markdown (inlines, blocks, an unclosed fence, no row wider than asked at any
  width, highlighting, golden renders of a sample at 80, 40 and 24 columns and its styles in the dark
  theme); colour depths from variables, lowering, SGR codes, the theme a choice gives, and
  golden styles of a screen at every depth (`styles-*.txt`); text widths (CJK, emoji, combining marks), wrapping, rows; key decoding (sequences
  cut between reads, pastes, mouse reports in both encodings, cut too); the editor over grapheme clusters; frames on a `VtScreen` and the frame
  difference (`VtScreen` keeps the cursor on the last column as a terminal with wrap off does, so a
  row that fills the width and then erases to the end of the line loses its last column there too);
  full width: every screen at 24 to 200 columns (odd widths, both sides of the sidebar's threshold)
  has no row wider than the terminal, painted themes fill every row to exactly its width, and the
  frame drawn on a `VtScreen` shows every column of every row; golden renders (`golden/`, `UPDATE_GOLDEN=1`) of scripted sessions (made by the session
  machine itself) at 80×24, 40×20, 24×14 and 120×24 (the sidebar's threshold), each also checked for
  width (starting, a finished turn, a running turn with steering
  and a queued prompt, the agent's question after a draft, the loop guard's question, permissions, a
  decision, wide characters and a failure, a compacted turn, verbose, scrolled up while the reply
  streams in, an item selected, two expanded on their own, a reply and a result card collapsed, a
  background job started by a cell whose turn waits for it, and its end starting the next turn);
  questions shown once and drafts; keys and cards through `update`; one item (selecting and moving,
  expanding and collapsing a cell, a reply and a result card, what was chosen kept as output
  arrives and streams and over `Ctrl+O`, brought into view only when it moves, other keys ending
  it, a card open meanwhile, ids that stay as the transcript grows, clicks on items and elsewhere,
  the sidebar's columns); scrolling (a page,
  the wheel, the top and the end, the view kept on its rows while output grows or shrinks and
  following it at the end); streaming; snapshots; resizes; the loop on a `FakeTty` (the wheel
  through the decoder, a report cut between reads, new output while scrolled up, the wheel right
  after the terminal shrinks, `Shift+↑` and `Enter` expanding a cell, a click collapsing it).
- `Lem.Tui.Live.Tests`: the TUI on an embedded host through the client protocol on a `FakeTty` (a
  session started, a prompt to its result card, a permission given on the card, `/new` and `/sessions` back to it, Ctrl+C twice); with the
  bun-ts kernel (network; required in CI) the first install's permission given on the card and a turn
  of cells to `✓ Done`; and the `lem` binary on a PTY (ConPTY on Windows): keys, `Shift+↑` selecting
  the result card, resizes (each waits for a whole frame at the new size: rows a frame of the old
  size puts past the bottom land on the last row), the wheel on a short screen, Ctrl+C twice, exit
  code 0 and the terminal given back.

## Left to later tasks

| What | Task |
|---|---|
| More `/` commands (`/compact`, `/env`, `/goal`; `/context` came with T201c), a model picker from the catalog, the environment picker | T215, later |
| Reconnecting `lem attach` after the listener restarts; notifications outside the terminal | T507 |
| Clicks on cards, the prompt and the footer; asking the terminal for its background (OSC 11) | later |
