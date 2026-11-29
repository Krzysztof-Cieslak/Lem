// Slips a cell is refused for before it runs (T153, docs/modules/interpreters.md "The kernel").
//
// JavaScript inserts no semicolon before a line that starts with `[`, `(` or a template literal: the
// line continues the expression before it. So
//     const r = await <global>.shell.run("make test")
//     [r.exitCode, r.stdout]
// reads `<global>.shell.run(…)[r.exitCode, r.stdout]`: the command starts, `r` is still undefined
// (replMode hoists it as a `var`), and the cell fails with a TypeError that says nothing of the cause.
//
// A small lexer finds lines whose first token is one of those after a line that ends in something
// that can end an expression; strings, template literals, comments and regular expressions are
// skipped, so text in them never counts. The transpiler then decides: the line is a slip only if an
// empty comment put before its first token changes nothing (it is code to the parser, not text) while
// a `;` changes the transpiled program (without it, the parser joined the lines). Anything else runs
// as written.

/** A token of a cell's code. Comments are skipped; a template literal (with its substitutions) is one token. */
interface Token {
  kind: "word" | "number" | "string" | "template" | "regex" | "punct";
  text: string;
  start: number;
  end: number;
  /** The 1-based lines the token starts and ends on. */
  line: number;
  endLine: number;
  /** A `(` or `)` around the condition of `if`, `while`, `for`, `with`, `switch` or `catch`. */
  control?: boolean;
}

/** A line that the parser reads as continuing the code before it. */
export interface Slip {
  /** The 1-based line and column of the token that starts the line. */
  line: number;
  column: number;
  /** The token: `[`, `(` or a backtick. */
  opener: string;
  /** The line the code before it ends on. */
  previous: number;
  lineText: string;
}

/** Words after which an expression starts: a `/` after them begins a regular expression, and they never end one. */
const BEFORE_EXPRESSION = new Set(
  "return typeof instanceof in of new delete void throw case do else yield await extends".split(" "),
);
/** Other words that never end an expression, and modifiers that a class member's name may follow on the next line. */
const STATEMENT_WORDS = new Set(
  (
    "if for while with switch catch try finally var let const function class import export break continue debugger default enum " +
    "static get set async accessor readonly public private protected abstract declare override"
  ).split(" "),
);
/** Words whose `(` opens a statement's condition, after which a statement (not a call) follows. */
const CONTROL_WORDS = new Set(["if", "for", "while", "with", "switch", "catch"]);

const WORD = /[A-Za-z_$#\u00a0-\uffff][\w$\u00a0-\uffff]*/y;
const NUMBER = /(?:\d|\.\d)(?:[eE][+-]?\d|[\w.])*/y;

class Lexer {
  private pos = 0;
  private line = 1;

  constructor(private readonly src: string) {
    // A hashbang line is a comment.
    if (src.startsWith("#!")) this.skipLine();
  }

  /** The code's tokens, up to its end, or up to the `}` that closes a template's substitution. */
  code(substitution = false): Token[] {
    const src = this.src;
    const tokens: Token[] = [];
    const parens: boolean[] = [];
    let braces = 0;
    while (this.pos < src.length) {
      const c = src[this.pos]!;
      const next = src[this.pos + 1];
      if (c === "\n") {
        this.line++;
        this.pos++;
        continue;
      }
      if (c === " " || c === "\t" || c === "\r" || c === "\f" || c === "\v" || c === "\u00a0" || c === "\ufeff" || c === "\u2028" || c === "\u2029") {
        this.pos++;
        continue;
      }
      if (c === "/" && next === "/") {
        this.skipLine();
        continue;
      }
      if (c === "/" && next === "*") {
        const end = src.indexOf("*/", this.pos + 2);
        this.advanceTo(end < 0 ? src.length : end + 2);
        continue;
      }
      const start = this.pos;
      const line = this.line;
      const prev = tokens.at(-1);
      const token = (kind: Token["kind"], text: string, extra: Partial<Token> = {}): void => {
        tokens.push({ kind, text, start, end: this.pos, line, endLine: this.line, ...extra });
      };
      if (c === "'" || c === '"') {
        this.string(c);
        token("string", c);
      } else if (c === "`") {
        this.template();
        token("template", c);
      } else if (c === "/" && regexMayFollow(tokens, tokens.length - 1) && this.regex()) {
        token("regex", c);
      } else if (this.match(WORD)) {
        token("word", src.slice(start, this.pos));
      } else if (this.match(NUMBER)) {
        token("number", src.slice(start, this.pos));
      } else {
        const pair = c + (next ?? "");
        const text = pair === "++" || pair === "--" || pair === "=>" ? pair : c;
        this.pos += text.length;
        if (c === "{") braces++;
        else if (c === "}") {
          if (substitution && braces === 0) return tokens;
          braces--;
        } else if (c === "(") {
          const last = tokens.length - 1;
          const forAwait = prev?.text === "await" && tokens[last - 1]?.kind === "word" && tokens[last - 1]!.text === "for";
          const control = prev?.kind === "word" && (isWordOf(CONTROL_WORDS, tokens, last) || forAwait);
          parens.push(control);
          token("punct", c, { control });
          continue;
        } else if (c === ")") {
          token("punct", c, { control: parens.pop() ?? false });
          continue;
        }
        token("punct", text);
      }
    }
    return tokens;
  }

  /** Consumes what a sticky pattern matches here, if it does. */
  private match(pattern: RegExp): boolean {
    pattern.lastIndex = this.pos;
    if (!pattern.test(this.src)) return false;
    this.pos = pattern.lastIndex;
    return true;
  }

  private advanceTo(end: number): void {
    for (let i = this.pos; i < end; i++) if (this.src[i] === "\n") this.line++;
    this.pos = end;
  }

  private skipLine(): void {
    const end = this.src.indexOf("\n", this.pos);
    this.pos = end < 0 ? this.src.length : end;
  }

  /** A string literal; an unterminated one ends at the line's end. */
  private string(quote: string): void {
    const src = this.src;
    this.pos++;
    while (this.pos < src.length) {
      const c = src[this.pos]!;
      if (c === "\\") {
        this.advanceTo(Math.min(src.length, this.pos + 2));
        // `\` before `\r\n` continues the line too.
        if (src[this.pos - 1] === "\r" && src[this.pos] === "\n") this.advanceTo(this.pos + 1);
      } else if (c === quote) {
        this.pos++;
        return;
      } else if (c === "\n") {
        return;
      } else {
        this.pos++;
      }
    }
  }

  /** A template literal, its substitutions lexed as code. */
  private template(): void {
    const src = this.src;
    this.pos++;
    while (this.pos < src.length) {
      const c = src[this.pos]!;
      if (c === "\\") this.advanceTo(Math.min(src.length, this.pos + 2));
      else if (c === "`") {
        this.pos++;
        return;
      } else if (c === "$" && src[this.pos + 1] === "{") {
        this.pos += 2;
        this.code(true);
      } else this.advanceTo(this.pos + 1);
    }
  }

  /** A regular expression literal from the `/` here; false (and nothing consumed) if none ends on this line. */
  private regex(): boolean {
    const src = this.src;
    let i = this.pos + 1;
    let inClass = false;
    while (i < src.length) {
      const c = src[i]!;
      if (c === "\n" || c === "\r") return false;
      if (c === "\\") {
        if (src[i + 1] === "\n" || src[i + 1] === "\r") return false;
        i += 2;
        continue;
      }
      if (c === "[") inClass = true;
      else if (c === "]") inClass = false;
      else if (c === "/" && !inClass) {
        i++;
        while (i < src.length && /[\w$]/.test(src[i]!)) i++;
        this.pos = i;
        return true;
      }
      i++;
    }
    return false;
  }
}

/** Whether the word at `i` is one of `words` (not a property's name, as in `promise.catch`). */
function isWordOf(words: Set<string>, tokens: Token[], i: number): boolean {
  const before = tokens[i - 1];
  return words.has(tokens[i]!.text) && !(before?.kind === "punct" && before.text === ".");
}

/** Whether a `/` after the token at `i` begins a regular expression (else it divides). */
function regexMayFollow(tokens: Token[], i: number): boolean {
  const prev = tokens[i];
  if (!prev) return true;
  switch (prev.kind) {
    case "word":
      return isWordOf(BEFORE_EXPRESSION, tokens, i);
    case "punct":
      if (prev.text === ")") return prev.control === true;
      // After a block's `}` a statement starts; an object literal is rarely divided.
      return prev.text !== "]" && prev.text !== "++" && prev.text !== "--";
    default:
      return false;
  }
}

/** Whether the code may end an expression at this token, so that a `(`, `[` or template after it continues it. */
function mayEndExpression(tokens: Token[], i: number): boolean {
  const t = tokens[i]!;
  switch (t.kind) {
    case "word":
      return !isWordOf(BEFORE_EXPRESSION, tokens, i) && !isWordOf(STATEMENT_WORDS, tokens, i);
    case "punct":
      if (t.text === ")") return t.control !== true;
      if (t.text === "]" || t.text === "}") return true;
      // TypeScript's non-null assertion: `run()!`.
      if (t.text === "!" && i > 0) return tokens[i - 1]!.end === t.start && mayEndExpression(tokens, i - 1);
      return false;
    default:
      return true;
  }
}

/** At most this many candidate lines are put to the transpiler per cell. */
const MAX_CANDIDATES = 16;

/**
 * The cell's lines that start with `[`, `(` or a template literal which the parser joins to the line
 * before. `transform` is the kernel's transpiler, and `compiled` what it made of `code`.
 */
export function continuationSlips(code: string, transform: (code: string) => string, compiled: string): Slip[] {
  const tokens = new Lexer(code).code();
  const slips: Slip[] = [];
  let candidates = 0;
  const lines = code.split("\n");
  for (let i = 1; i < tokens.length && candidates < MAX_CANDIDATES; i++) {
    const token = tokens[i]!;
    const prev = tokens[i - 1]!;
    const opens = token.kind === "template" || (token.kind === "punct" && (token.text === "(" || token.text === "["));
    if (!opens || token.line <= prev.endLine || !mayEndExpression(tokens, i - 1)) continue;
    candidates++;
    const insert = (text: string) => code.slice(0, token.start) + text + code.slice(token.start);
    try {
      // Text, not code, to the parser (a string, template or JSX text the lexer misread), or no join:
      // let it run.
      if (transform(insert("/**/")) !== compiled || transform(insert(";")) === compiled) continue;
    } catch {
      // A `;` cannot go there (inside brackets: a missing `,` is not this slip).
      continue;
    }
    const lineStart = code.lastIndexOf("\n", token.start - 1) + 1;
    slips.push({
      line: token.line,
      column: token.start - lineStart + 1,
      opener: token.text,
      previous: prev.endLine,
      lineText: (lines[token.line - 1] ?? "").replace(/\r$/, ""),
    });
  }
  return slips;
}

/** What a slip is and how to fix it, in one sentence. */
export function describeSlip(slip: Slip): string {
  const opener = JSON.stringify(slip.opener);
  return `line ${slip.line} starts with ${opener}, which JavaScript reads as continuing line ${slip.previous} (no semicolon is inserted before ${opener}); end line ${slip.previous} with ";"`;
}

/** The message of a cell refused for its slips (at least one). */
export function slipsMessage(slips: Slip[]): string {
  const [first, ...rest] = slips;
  const more = rest.map((s) => `line ${s.line} continues line ${s.previous}`);
  return describeSlip(first!) + (more.length === 0 ? "" : `. Also: ${more.join("; ")} (end those lines with ";" too)`);
}
