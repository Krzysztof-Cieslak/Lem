// Generated from F# codecs by Lem.Contracts.TypeScript. Do not edit: change the codecs and regenerate.

export interface ActivityLine {
  kind: string;
  title: string;
}

/** An agent a session may invoke: mention it as @name in a prompt. */
export interface AgentEntry {
  name: string;
  description: string;
  input: string;
  output: string;
}

/** A person's answer at a run's approval gate: approve or not, with a reason. */
export interface AnswerGate {
  /**
   * A run's id.
   * Non-empty.
   */
  run: string;
  gate?: string;
  approve: boolean;
  reason?: string;
}

export interface AnswerSession {
  /** From 1 to 128 characters. */
  session: string;
  /** From 1 to 256 characters. */
  key: string;
  request: string;
  answer: unknown;
}

/** How a host call ran that no grant in force allowed: its grant's action and resource, and who let it. */
export interface Approval {
  action: string;
  resource: string;
  by: ApprovedBy;
}

/** How the grants guard decides a session's commands now: the mode (ask, auto: auto approvals run commands written plainly in the workspace, sandbox or not, deny, yolo: everything runs without asking, sandbox or not), the host's codeact.grants.mode, the sandbox driver that confines them (none: they run with the user's rights), and why yolo approvals are on, or auto approvals on or off. */
export interface ApprovalsView {
  session: string;
  mode: "ask" | "auto" | "deny" | "yolo";
  configured: string;
  sandbox?: string;
  reason: string;
}

/** Who let a host call run: auto approvals, a person who answered its grant request, or yolo approvals. */
export type ApprovedBy =
  | { kind: "auto" }
  | { kind: "person"; request: string }
  | { kind: "yolo" };

export interface Attribution {
  principal: string;
  via: string;
}

/** Why an identity provider did not vouch for a client. */
export type AuthError =
  | { kind: "noProof"; reason: string }
  | { kind: "rejected"; reason: string }
  | { kind: "expired" }
  | { kind: "unavailable"; reason: string };

/** A block of context: a section of the prefix or a view in the suffix. */
export interface Block {
  /** Non-empty. */
  id: string;
  version?: string;
  pieces: Piece[];
}

/** Limits per dimension; an absent dimension has no limit. */
export interface Budget {
  usd?: number;
  /** Integer. */
  tokens?: number;
  /** Integer. */
  steps?: number;
  /** Integer. */
  wallSeconds?: number;
}

/** A dimension of a run's budget. */
export type BudgetDimension = "usd" | "tokens" | "steps" | "wall";

/** The grant that allowed a raise, and what the run appended. */
export interface BudgetRaised {
  grant: string;
  /** Integer. */
  after: number;
  /** Integer. */
  count: number;
}

/** A run's limits, what it spent and what is reserved. */
export interface BudgetState {
  limits: Budget;
  spent: Spend;
  reserved: Spend;
  /**
   * Microseconds since the Unix epoch, UTC.
   * Integer.
   */
  deadline?: number;
}

export type CacheTtl = "short" | "long";

/** The workspace's files an action changed: the first ones in path order, and how many. */
export interface Changed {
  files: ChangedFile[];
  /** Integer, at least 0. */
  total: number;
}

export interface ChangedFile {
  path: string;
  kind: "added" | "modified" | "deleted";
}

/** A child run a step started, with the budget carved for it. */
export interface ChildRun {
  spec: ChildSpec;
  allotment: Budget;
  end?: RunEnd;
}

/** A child run as a step asks for it. */
export interface ChildSpec {
  /** Non-empty. */
  run: string;
  /** Non-empty. */
  kind: string;
  /** @default "" */
  title?: string;
  /** @default null */
  input?: unknown;
  /** @default {} */
  budget?: Budget;
}

/** Why the host refused a request of the client protocol. */
export type ClientError =
  | { kind: "forbidden"; failure: IdentityFailure }
  | { kind: "unknownSession"; session: string }
  | { kind: "unknownEnvironment"; id: string }
  | { kind: "unknownRun"; run: string }
  | { kind: "rejected"; code: string; message: string }
  | { kind: "cannotAnswer"; request: string }
  | { kind: "invalid"; reasons: string[] }
  | { kind: "unavailable"; reason: string };

/** What an accepted command appended: the head before it and how many events. */
export interface Committed {
  /** Integer. */
  after: number;
  /** Integer. */
  count: number;
}

/** A file whose content a part quotes, relative to the workspace (with /) when inside it. */
export interface ContentSource {
  /** Non-empty. */
  path: string;
  lines?: LineRange;
}

/** What a session's turns add to its context: frames, replies, receipts, pins, collapses. */
export type ContextEvent =
  | { kind: "framed"; sections: Block[] }
  | {
      kind: "updated";
      /** @default [] */
      changed?: Block[];
      /** @default [] */
      removed?: string[];
    }
  | {
      kind: "replied";
      /** Integer, at least 0. */
      turn: number;
      /** Integer, at least 0. */
      step: number;
      /** @default [] */
      shown?: Block[];
      parts: Part[];
      used?: ReplyUsage;
    }
  | {
      kind: "returned";
      /** Integer, at least 0. */
      turn: number;
      /** Integer, at least 0. */
      step: number;
      call?: string;
      name: string;
      pieces: Piece[];
      /** @default false */
      isError?: boolean;
      restarted?: KernelRestart;
      approvals?: Approval[];
      jobs?: StartedJob[];
      /** The background jobs whose end the action's host calls showed, by id. */
      jobsEnded?: string[];
      changed?: Changed;
      /** What the action did, in words for people, in the order its host calls began. */
      activity?: ActivityLine[];
    }
  | {
      kind: "pinned";
      /** Non-empty. */
      name: string;
      pin: Pin;
    }
  | { kind: "unpinned"; name: string }
  | {
      kind: "collapsed";
      /** The position of an event: its stream and sequence number. */
      from: EventRef;
      /** The position of an event: its stream and sequence number. */
      to: EventRef;
      summary: Piece[];
    };

export interface ContextNotice {
  session: string;
  item: RecordedContextEvent;
}

export interface ControlRun {
  /**
   * A run's id.
   * Non-empty.
   */
  run: string;
  /** Non-empty. */
  key: string;
  reason?: string;
}

/** A session in the host's workspace; with an id the client chose, creating again is harmless. */
export interface CreateSession {
  /** From 1 to 128 characters. */
  session?: string;
  title?: string;
}

/** An environment: where sessions' hands are. */
export interface EnvSummary {
  id: string;
  name: string;
  provider: string;
  phase: string;
  transport?: string;
  workspace?: string;
  reason?: string;
  warnings: string[];
  sandbox?: string;
  branch?: string;
  /** @default [] */
  variables?: string[];
}

export interface EventRef {
  /**
   * An event stream, `kind/id`.
   * Non-empty.
   */
  stream: string;
  /** Integer, at least 1. */
  seq: number;
}

/** Evidence for a result: what was checked and what it showed. */
export interface Evidence {
  /** Non-empty. */
  kind: string;
  summary: string;
  /** @default null */
  detail?: unknown;
}

/** A request's deadline and what happens then. */
export interface Expiry {
  /**
   * Microseconds since the Unix epoch, UTC.
   * Integer.
   */
  at: number;
  then: ExpiryPolicy;
}

/** What happens when a request's time runs out. */
export type ExpiryPolicy =
  | { kind: "cancel" }
  | { kind: "answer"; response: unknown };

/** Why an extension's method failed. */
export type ExtCallError =
  | { kind: "forbidden"; failure: IdentityFailure }
  | {
      kind: "failed";
      failure:
        | { kind: "unknownMethod"; name: string }
        | { kind: "invalidParams"; issues: Issue[] }
        | { kind: "failed"; message: string; data: unknown }
        | { kind: "crashed"; detail: string }
        | { kind: "unreachable"; reason: string };
    };

export interface ExtendRun {
  /**
   * A run's id.
   * Non-empty.
   */
  run: string;
  /** Non-empty. */
  key: string;
  increase: Budget;
  reason?: string;
}

/** A fork: a session whose history is this one's up to an event. */
export interface Fork {
  /** Non-empty. */
  child: string;
  /**
   * A sequence number in the session's stream.
   * Integer, at least 1.
   */
  upTo: number;
  /**
   * A sequence number in the session's stream.
   * Integer, at least 1.
   */
  seq: number;
  profile: string;
  /**
   * Variant overrides, by slot id (docs/modules/variants.md).
   *
   * @default {}
   */
  overrides?: { [key: string]: unknown };
  status: ForkStatus;
}

/** A root run to fork at one of its steps: the steps done before it are kept as recorded, it and what follows run again. */
export interface ForkRun {
  /**
   * A run's id.
   * Non-empty.
   */
  run: string;
  /** Non-empty. */
  key: string;
  /** Non-empty. */
  step: string;
}

export interface ForkSession {
  /** From 1 to 128 characters. */
  session: string;
  /** From 1 to 256 characters. */
  key: string;
  /** From 1 to 128 characters. */
  child?: string;
  /** Integer. */
  upTo?: number;
}

export type ForkStatus =
  | { kind: "starting" }
  | { kind: "ready" }
  | { kind: "failed"; reason: string };

/** A check that verifies a goal: a command (`run`, passing with exit code `expect`), a hidden command the worker never sees, an evaluator agent with a rubric, or an extension's check. */
export type GoalCheck =
  | {
      kind: "command";
      /** Non-empty. */
      name: string;
      /** Non-empty. */
      run: string;
      /**
       * Integer.
       *
       * @default 0
       */
      expect?: number;
    }
  | {
      kind: "hidden";
      /** Non-empty. */
      name: string;
      /** Non-empty. */
      run: string;
      /**
       * Integer.
       *
       * @default 0
       */
      expect?: number;
    }
  | {
      kind: "evaluator";
      /** Non-empty. */
      name: string;
      /**
       * Non-empty.
       *
       * @default "reviewer"
       */
      agent?: string;
      /** Non-empty. */
      rubric: string;
    }
  | {
      kind: "check";
      /** Non-empty. */
      name: string;
      /** Non-empty. */
      check: string;
      /** @default null */
      settings?: unknown;
    };

/** What each iteration's worker starts from: a fresh session told the progress, or the same session. */
export type GoalContext = "freshHandoff" | "continue";

/** A goal: the objective, the checks that verify it, what the worker must not change, and its budgets and stop rules. */
export interface GoalSpec {
  /** Non-empty. */
  objective: string;
  verify: GoalCheck[];
  /**
   * Items: Non-empty.
   *
   * @default []
   */
  protect?: string[];
  /**
   * Items: Non-empty.
   *
   * @default []
   */
  notes?: string[];
  /**
   * Non-empty.
   *
   * @default "implementer"
   */
  agent?: string;
  /** @default "freshHandoff" */
  context?: GoalContext;
  /** @default {"maxIterations":10,"minIterations":1,"sameFailures":3,"emptyDiffs":2} */
  stop?: GoalStopRules;
  /** @default {} */
  budget?: Budget;
  /** @default {} */
  iteration?: Budget;
  /** A checkpoint commit per iteration in the user's git repository, on a branch the goal owns: true for `lem/goals/<run id>`, or { branch }. */
  commit?:
    | boolean
    | {
        /**
         * The branch the goal owns (never the current one); `lem/goals/<run id>` by default.
         * Non-empty.
         */
        branch?: string;
      };
}

/** When a goal stops without completing. */
export interface GoalStopRules {
  /**
   * Integer, at least 1.
   *
   * @default 10
   */
  maxIterations?: number;
  /**
   * Integer, at least 1.
   *
   * @default 1
   */
  minIterations?: number;
  /**
   * Integer, at least 1.
   *
   * @default 3
   */
  sameFailures?: number;
  /**
   * Integer, at least 1.
   *
   * @default 2
   */
  emptyDiffs?: number;
}

/** Lines an edit replaced: removed lines of the old version, from line, became added lines. */
export interface Hunk {
  /** Integer. */
  line: number;
  /** Integer. */
  removed: number;
  /** Integer. */
  added: number;
}

export interface IdRef {
  /** Non-empty. */
  id: string;
}

/** Why the host refused a client's identity in initialize. */
export type IdentityFailure =
  | { kind: "missing" }
  | { kind: "invalid"; issues: Issue[] }
  | {
      kind: "unknownProvider";
      /** Non-empty. */
      provider: string;
    }
  | {
      kind: "refused";
      /** Non-empty. */
      provider: string;
      error: AuthError;
    }
  | {
      kind: "invalidPrincipal";
      /** Non-empty. */
      provider: string;
      reason: string;
    }
  | {
      kind: "noRole";
      /** Non-empty. */
      principal: string;
    }
  | { kind: "tokenRejected" };

/** An input for the agent; its id is the sequence number of the event that received it. */
export interface Input {
  /**
   * A sequence number in the session's stream.
   * Integer, at least 1.
   */
  id: number;
  /** Who sent a command (the principal) and what delivered it. */
  by: Attribution;
  /**
   * Microseconds since the Unix epoch, UTC.
   * Integer.
   */
  at: number;
  content: InputContent;
}

/** What an input says: a prompt, a settled request, a finished job, a run's progress note, a watched run's end. */
export type InputContent =
  | { kind: "text"; text: string }
  | {
      kind: "resolved";
      /** Non-empty. */
      request: string;
      resolution: Resolution;
    }
  | {
      kind: "jobFinished";
      /** Non-empty. */
      job: string;
      note: string;
    }
  | {
      kind: "runNoted";
      /** Non-empty. */
      run: string;
      /** Non-empty. */
      text: string;
    }
  | {
      kind: "runEnded";
      /** Non-empty. */
      run: string;
      /** Non-empty. */
      how: string;
      summary: string;
    };

export interface Issue {
  path: (string | number)[];
  message: string;
}

/** A new kernel a cell ran in: its launch, and why the kernel before it is gone. */
export interface KernelRestart {
  /** Integer, at least 1. */
  launch: number;
  reason: string;
}

export interface KeyedSession {
  /** From 1 to 128 characters. */
  session: string;
  /** From 1 to 256 characters. */
  key: string;
}

export interface LastTurn {
  /** Integer, at least 1. */
  turn: number;
  end: TurnEnd;
  /**
   * Microseconds since the Unix epoch, UTC.
   * Integer.
   */
  at: number;
}

/** turn: cancelled when its turn ends; session: open until settled. */
export type Lifetime = "turn" | "session";

/** Lines of a file, 1-based and inclusive. */
export interface LineRange {
  /** Integer, at least 1. */
  first: number;
  /** Integer, at least 1. */
  last: number;
}

export type MediaKind = "image" | "pdf" | "audio" | "video";

export type MediaSource =
  | { kind: "base64"; data: string }
  | { kind: "url"; url: string }
  | { kind: "blob"; digest: string };

/** A model: `provider/model`. */
export type ModelRef = string;

/** Variant overrides of a session: slots to set, and slots whose override to remove. */
export interface OverrideSession {
  /** From 1 to 128 characters. */
  session: string;
  /** From 1 to 256 characters. */
  key: string;
  /** @default {} */
  set?: { [key: string]: unknown };
  /** @default [] */
  unset?: string[];
}

/** The step of another run that a child run does the work of. */
export interface ParentRef {
  /** Non-empty. */
  run: string;
  /** Non-empty. */
  step: string;
}

/** A typed part of a message. */
export type Part =
  | {
      kind: "text";
      text: string;
      state?: ProviderState;
      /** The files its content quotes (provenance for content exclusions; never sent). */
      sources?: ContentSource[];
    }
  | {
      kind: "media";
      media: MediaKind;
      mediaType: string;
      source: MediaSource;
      name?: string;
      /** The files its content quotes (provenance for content exclusions; never sent). */
      sources?: ContentSource[];
    }
  | { kind: "reasoning"; text: string; state?: ProviderState }
  | {
      kind: "toolCall";
      id: string;
      name: string;
      arguments: string;
      state?: ProviderState;
    }
  | {
      kind: "toolResult";
      callId: string;
      name: string;
      content: ToolContent[];
      /** @default false */
      isError?: boolean;
      /** The files its content quotes (provenance for content exclusions; never sent). */
      sources?: ContentSource[];
    }
  | { kind: "refusal"; text: string }
  | {
      kind: "cacheBreakpoint";
      /** @default "short" */
      ttl?: CacheTtl;
    };

/** An open request, the client capabilities that can answer it, and who opened it when. */
export interface PendingRequest {
  request: RequestSpec;
  capabilities: string[];
  /** Who sent a command (the principal) and what delivered it. */
  by: Attribution;
  /**
   * Microseconds since the Unix epoch, UTC.
   * Integer.
   */
  at: number;
  /**
   * A sequence number in the session's stream.
   * Integer, at least 1.
   */
  seq: number;
}

/** A piece of context: text, a file's content, a withheld file, a reference, media, text quoting files, or what an edit changed (shows nothing). */
export type Piece =
  | { kind: "text"; text: string }
  | {
      /** A file's content as context shows it: path, version (digest), lines and text. */
      kind: "file";
      /** Non-empty. */
      path: string;
      digest: string;
      /** @default [] */
      lines?: LineRange[];
      text: string;
      shown?: string;
    }
  | { kind: "withheld"; path: string }
  | { kind: "ref"; ref: Reference }
  | {
      kind: "media";
      media: MediaKind;
      mediaType: string;
      source: MediaSource;
      name?: string;
      /** The files its content quotes (provenance for content exclusions; never sent). */
      sources?: ContentSource[];
    }
  | {
      /** Text with the files it may quote, e.g. a cell's output after it read them. */
      kind: "quote";
      text: string;
      /** @default [] */
      sources?: ContentSource[];
    }
  | {
      /** What an edit changed in a file: the version it changed, the one it left, and the lines it replaced. */
      kind: "edit";
      /** Non-empty. */
      path: string;
      from: string;
      to: string;
      /** @default [] */
      hunks?: Hunk[];
    };

export type Pin =
  | { kind: "value"; pieces: Piece[] }
  | {
      kind: "file";
      path: string;
      /** @default [] */
      lines?: LineRange[];
    };

export interface Preview {
  text: string;
  truncated: boolean;
}

/** steer: into the running turn at its next step; queue: a turn of its own after it. */
export type PromptMode = "steer" | "queue";

export interface PromptSession {
  /** From 1 to 128 characters. */
  session: string;
  /** From 1 to 256 characters. */
  key: string;
  text: string;
  mode: PromptMode;
}

/** Opaque provider state, replayed byte for byte. */
export interface ProviderState {
  family: string;
  model: ModelRef;
  kind: string;
  data: string;
}

/** A context event with its position, time, sender, key and cause. */
export interface RecordedContextEvent {
  /**
   * An event stream, `kind/id`.
   * Non-empty.
   */
  stream: string;
  /** Integer, at least 1. */
  seq: number;
  event: ContextEvent;
  /**
   * Microseconds since the Unix epoch, UTC.
   * Integer.
   */
  at: number;
  /** Who sent a command (the principal) and what delivered it. */
  by: Attribution;
  /**
   * The idempotency key of a command.
   * Non-empty.
   */
  key: string;
  /** The position of an event: its stream and sequence number. */
  cause?: EventRef;
}

/** A value shown by reference: its kind, the name the model passes, its type and preview. */
export interface Reference {
  /** Non-empty. */
  kind: string;
  id: string;
  type?: string;
  /** A bounded rendering of a value; truncated when something was left out. */
  preview: Preview;
}

/** A root run to run again from the start, as a new run, with its budget or this one. */
export interface RelaunchRun {
  /**
   * A run's id.
   * Non-empty.
   */
  run: string;
  /** Non-empty. */
  key: string;
  budget?: Budget;
}

/** toOpener: the opener waits for it in the log; asInput: it becomes an input for the agent. */
export type Reply = "toOpener" | "asInput";

/** What a model call used: the model, its tokens, its context window and its cost in US dollars. */
export interface ReplyUsage {
  model: ModelRef;
  tokens: Usage;
  /** Integer, at least 0. */
  context?: number;
  cost?: number;
}

/** Who opened a request: a turn, the session, or a follower of the log (a run step). */
export type RequestOrigin =
  | {
      kind: "turn";
      /** Integer, at least 1. */
      turn: number;
    }
  | { kind: "session" }
  | {
      kind: "stream";
      /** The position of an event: its stream and sequence number. */
      event: EventRef;
    };

/** A pending request: a decision card, grant request, gate, form, auth flow or install. */
export interface RequestSpec {
  /** Non-empty. */
  id: string;
  /** Non-empty. */
  kind: string;
  title: string;
  payload: unknown;
  origin: RequestOrigin;
  reply: Reply;
  lifetime: Lifetime;
  expiry?: Expiry;
}

/** How a pending request was settled. */
export type Resolution =
  | { kind: "answered"; response: unknown }
  | { kind: "cancelled"; reason: string }
  | { kind: "expired" }
  | { kind: "expiredWithAnswer"; response: unknown };

/** How a run ended. */
export type RunEnd =
  | {
      kind: "complete";
      /** @default null */
      output?: unknown;
      /** @default [] */
      evidence?: Evidence[];
    }
  | { kind: "failed"; reason: string }
  | { kind: "impossible"; evidence: Evidence[] }
  | { kind: "cancelled"; reason: string };

/** A run the host created. */
export interface RunEntry {
  run: string;
  kind: string;
  title: string;
  workspace?: string;
  session?: string;
}

/** What happened to a run (version 1 of the run's event schema). */
export type RunEvent =
  | {
      kind: "created";
      run: RunSpec;
      /** Who sent a command (the principal) and what delivered it. */
      by: Attribution;
      /**
       * Microseconds since the Unix epoch, UTC.
       * Integer.
       */
      at: number;
    }
  | {
      kind: "derived";
      origin: RunOrigin;
      /** @default [] */
      recorded?: RunStep[];
    }
  | {
      kind: "stepStarted";
      step: StepStart;
      /** Integer, at least 1. */
      attempt: number;
      /**
       * Microseconds since the Unix epoch, UTC.
       * Integer.
       */
      at: number;
    }
  | {
      kind: "childCarved";
      /** Non-empty. */
      step: string;
      child: ChildSpec;
      allotment: Budget;
    }
  | {
      kind: "charged";
      /** Non-empty. */
      step: string;
      spend: Spend;
    }
  | {
      kind: "stepWaiting";
      /** Non-empty. */
      step: string;
      reason: string;
    }
  | {
      kind: "stepResumed";
      /** Non-empty. */
      step: string;
    }
  | {
      kind: "stepEnded";
      /** Non-empty. */
      step: string;
      outcome: StepOutcome;
      /**
       * Microseconds since the Unix epoch, UTC.
       * Integer.
       */
      at: number;
    }
  | {
      kind: "childReported";
      /** Non-empty. */
      step: string;
      /** Non-empty. */
      run: string;
      end: RunEnd;
      spent: Spend;
    }
  | {
      kind: "stepInDoubt";
      /** Non-empty. */
      step: string;
    }
  | {
      kind: "stepCancelled";
      /** Non-empty. */
      step: string;
    }
  | {
      kind: "budgetExhausted";
      /** Non-empty. */
      dimensions: BudgetDimension[];
    }
  | {
      kind: "budgetExtended";
      increase: Budget;
      /** Non-empty. */
      grant?: string;
      /** Who sent a command (the principal) and what delivered it. */
      by: Attribution;
    }
  | {
      kind: "paused";
      reason: string;
      /** Who sent a command (the principal) and what delivered it. */
      by: Attribution;
    }
  | {
      kind: "resumed";
      /** Who sent a command (the principal) and what delivered it. */
      by: Attribution;
    }
  | {
      kind: "stuck";
      /** Non-empty. */
      signal: string;
    }
  | {
      kind: "blocked";
      /** Non-empty. Items: Non-empty. */
      decisions: string[];
    }
  | {
      kind: "ended";
      end: RunEnd;
      /** Who sent a command (the principal) and what delivered it. */
      by: Attribution;
      /**
       * Microseconds since the Unix epoch, UTC.
       * Integer.
       */
      at: number;
    }
  | {
      kind: "noted";
      /** Non-empty. */
      step?: string;
      /** Non-empty. */
      text: string;
      /**
       * Microseconds since the Unix epoch, UTC.
       * Integer.
       */
      at: number;
    };

/** What a run subscriber receives: the state at a sequence number, replacing what it had, or the next event. */
export type RunFeed =
  | {
      kind: "reset";
      /** Integer, at least 1. */
      seq: number;
      state: RunState;
    }
  | {
      /** A run event with its position, time, sender, key and cause. */
      kind: "event";
      /**
       * An event stream, `kind/id`.
       * Non-empty.
       */
      stream: string;
      /** Integer, at least 1. */
      seq: number;
      event: RunEvent;
      /**
       * Microseconds since the Unix epoch, UTC.
       * Integer.
       */
      at: number;
      /** Who sent a command (the principal) and what delivered it. */
      by: Attribution;
      /**
       * The idempotency key of a command.
       * Non-empty.
       */
      key: string;
      /** The position of an event: its stream and sequence number. */
      cause?: EventRef;
    };

/** A run of the host and where it is now: its status in a word, what it spent, what it waits on, its latest progress note. */
export interface RunListed {
  entry: RunEntry;
  status: string;
  usd: number;
  /** Integer. */
  createdAt: number;
  /** Integer. */
  endedAt?: number;
  waiting?: string;
  note?: string;
}

export interface RunNotice {
  run: string;
  item: RunFeed;
}

/** The run a run was relaunched from, or forked from at a step. */
export interface RunOrigin {
  /** Non-empty. */
  run: string;
  /** Non-empty. */
  step?: string;
}

export interface RunRef {
  /**
   * A run's id.
   * Non-empty.
   */
  run: string;
}

/** A run as it is created. */
export interface RunSpec {
  /** Non-empty. */
  id: string;
  /** Non-empty. */
  kind: string;
  /** @default "" */
  title?: string;
  /** @default null */
  input?: unknown;
  /** @default {} */
  budget?: Budget;
  parent?: ParentRef;
  /**
   * Integer, at least 0.
   *
   * @default 0
   */
  depth?: number;
  /**
   * Integer, at least 0.
   *
   * @default 4
   */
  maxDepth?: number;
}

/** A run's state: the fold of its log. */
export interface RunState {
  id: string;
  /** Integer, at least 0. */
  seq: number;
  kind: string;
  title: string;
  /** @default null */
  input?: unknown;
  status: RunStatus;
  budget: BudgetState;
  parent?: ParentRef;
  /** Integer, at least 0. */
  depth: number;
  /** Integer, at least 0. */
  maxDepth: number;
  steps: RunStep[];
  /**
   * Microseconds since the Unix epoch, UTC.
   * Integer.
   */
  createdAt: number;
  /**
   * Microseconds since the Unix epoch, UTC.
   * Integer.
   */
  endedAt?: number;
  origin?: RunOrigin;
  /** Non-empty. */
  note?: string;
}

/** Where a run is (spec §19.3). */
export type RunStatus =
  | { kind: "new" }
  | { kind: "active" }
  | { kind: "paused"; reason: string }
  | {
      kind: "stuck";
      /** Non-empty. */
      signal: string;
    }
  | {
      kind: "blocked";
      /** Non-empty. Items: Non-empty. */
      decisions: string[];
    }
  | {
      kind: "budgetLimited";
      /** Non-empty. */
      dimensions: BudgetDimension[];
    }
  | { kind: "ended"; end: RunEnd };

/** A step of a run. */
export interface RunStep {
  /** Non-empty. */
  id: string;
  /** Non-empty. */
  parent?: string;
  /** Non-empty. */
  kind: string;
  label: string;
  input: string;
  /** Integer, at least 1. */
  attempt: number;
  status: StepStatus;
  spent: Spend;
  reserved: Spend;
  child?: ChildRun;
  /**
   * Microseconds since the Unix epoch, UTC.
   * Integer.
   */
  startedAt: number;
  /**
   * Microseconds since the Unix epoch, UTC.
   * Integer.
   */
  endedAt?: number;
  /** Integer, at least 1. */
  seq: number;
  /** Non-empty. */
  note?: string;
}

export interface RunView {
  /** Integer. */
  seq: number;
  state: RunState;
}

/** The turn in progress and the inputs delivered to it. */
export interface RunningTurn {
  /** Integer, at least 1. */
  turn: number;
  profile: string;
  inputs: Input[];
  /** Integer, at least 0. */
  step: number;
  /**
   * Microseconds since the Unix epoch, UTC.
   * Integer.
   */
  at: number;
  /**
   * A sequence number in the session's stream.
   * Integer, at least 1.
   */
  seq: number;
}

/** A session's turn (every turn's when absent); for session/undo, the workspace's tree its preview showed, to undo (none previews). */
export interface SessionChanges {
  /** From 1 to 128 characters. */
  session: string;
  /** Integer, at least 1. */
  turn?: number;
  /** Non-empty. */
  expect?: string;
}

/** A session the host created, and where it works. */
export interface SessionEntry {
  session: string;
  workspace: string;
  environment: string;
  title?: string;
}

/** What happened in a session (spec §5); kept forever. */
export type SessionEvent =
  | {
      kind: "started";
      session: SessionStart;
      /** Who sent a command (the principal) and what delivered it. */
      by: Attribution;
      /**
       * Microseconds since the Unix epoch, UTC.
       * Integer.
       */
      at: number;
    }
  | {
      kind: "profileSelected";
      /** Non-empty. */
      profile: string;
      /**
       * Variant overrides, by slot id (docs/modules/variants.md).
       *
       * @default {}
       */
      overrides?: { [key: string]: unknown };
      /** @default [] */
      changed?: string[];
      /** Who sent a command (the principal) and what delivered it. */
      by: Attribution;
    }
  | { kind: "promptQueued"; input: Input }
  | { kind: "promptSteered"; input: Input }
  | {
      kind: "promptWithdrawn";
      /**
       * A sequence number in the session's stream.
       * Integer, at least 1.
       */
      input: number;
      /** Who sent a command (the principal) and what delivered it. */
      by: Attribution;
    }
  | {
      kind: "turnStarted";
      /** Integer, at least 1. */
      turn: number;
      /** Items: A sequence number in the session's stream. Integer, at least 1. */
      inputs: number[];
      profile: string;
      /**
       * Microseconds since the Unix epoch, UTC.
       * Integer.
       */
      at: number;
    }
  | {
      kind: "inputsDelivered";
      /** Integer, at least 1. */
      turn: number;
      /** Integer, at least 1. */
      step: number;
      /** Items: A sequence number in the session's stream. Integer, at least 1. */
      inputs: number[];
    }
  | {
      kind: "turnEnded";
      /** Integer, at least 1. */
      turn: number;
      end: TurnEnd;
      /**
       * Microseconds since the Unix epoch, UTC.
       * Integer.
       */
      at: number;
    }
  | {
      kind: "interrupted";
      /** Integer, at least 1. */
      turn?: number;
      /** Who sent a command (the principal) and what delivered it. */
      by: Attribution;
    }
  | { kind: "requestOpened"; pending: PendingRequest }
  | {
      /** A request settled; `input` is set when it became an input for the agent. */
      kind: "requestResolved";
      /** Non-empty. */
      request: string;
      resolution: Resolution;
      /** Who sent a command (the principal) and what delivered it. */
      by: Attribution;
      /**
       * Microseconds since the Unix epoch, UTC.
       * Integer.
       */
      at: number;
      /**
       * A sequence number in the session's stream.
       * Integer, at least 1.
       */
      input?: number;
    }
  | { kind: "jobNotified"; input: Input }
  | {
      kind: "forked";
      /** Non-empty. */
      child: string;
      /**
       * A sequence number in the session's stream.
       * Integer, at least 1.
       */
      upTo: number;
      /** Who sent a command (the principal) and what delivered it. */
      by: Attribution;
    }
  | {
      kind: "forkReady";
      /** Non-empty. */
      child: string;
    }
  | {
      kind: "forkFailed";
      /** Non-empty. */
      child: string;
      reason: string;
    }
  | {
      kind: "closed";
      /** Who sent a command (the principal) and what delivered it. */
      by: Attribution;
    }
  | {
      kind: "reopened";
      /** Who sent a command (the principal) and what delivered it. */
      by: Attribution;
    }
  | {
      kind: "archived";
      /** Who sent a command (the principal) and what delivered it. */
      by: Attribution;
    }
  | { kind: "runNoted"; input: Input }
  | {
      kind: "runWatched";
      /** Non-empty. */
      run: string;
    }
  | { kind: "runEndNotified"; input: Input };

/** What a session subscriber receives: the state at a sequence number, replacing what it had, or the next event. */
export type SessionFeed =
  | {
      kind: "reset";
      /** Integer, at least 1. */
      seq: number;
      state: SessionState;
    }
  | {
      /** A session event with its position, time, sender, key and cause. */
      kind: "event";
      /**
       * An event stream, `kind/id`.
       * Non-empty.
       */
      stream: string;
      /** Integer, at least 1. */
      seq: number;
      event: SessionEvent;
      /**
       * Microseconds since the Unix epoch, UTC.
       * Integer.
       */
      at: number;
      /** Who sent a command (the principal) and what delivered it. */
      by: Attribution;
      /**
       * The idempotency key of a command.
       * Non-empty.
       */
      key: string;
      /** The position of an event: its stream and sequence number. */
      cause?: EventRef;
    };

export interface SessionNotice {
  session: string;
  item: SessionFeed;
}

export interface SessionRef {
  /** From 1 to 128 characters. */
  session: string;
}

/** A session's start: its id, profile, overrides and, for a fork, its parent. */
export interface SessionStart {
  /** Non-empty. */
  id: string;
  /** Non-empty. */
  profile: string;
  /**
   * Variant overrides, by slot id (docs/modules/variants.md).
   *
   * @default {}
   */
  overrides?: { [key: string]: unknown };
  /** The position of an event: its stream and sequence number. */
  parent?: EventRef;
  title?: string;
}

/** A session's state: the fold of its log, and every client's view of it. */
export interface SessionState {
  id: string;
  /** Integer, at least 0. */
  seq: number;
  status: SessionStatus;
  title?: string;
  profile: string;
  /**
   * Variant overrides, by slot id (docs/modules/variants.md).
   *
   * @default {}
   */
  overrides?: { [key: string]: unknown };
  /** The position of an event: its stream and sequence number. */
  parent?: EventRef;
  /** @default [] */
  forks?: Fork[];
  /** Integer, at least 0. */
  turns: number;
  running?: RunningTurn;
  last?: LastTurn;
  /** @default false */
  held?: boolean;
  /** @default [] */
  queue?: Input[];
  /** @default [] */
  inbox?: Input[];
  /** @default [] */
  awaitingRequests?: string[];
  /** @default [] */
  awaitingJobs?: string[];
  awaitingRuns?: string[];
  watchedRuns?: string[];
  /** @default [] */
  requests?: PendingRequest[];
}

export type SessionStatus = "new" | "open" | "closed" | "archived";

export interface SessionView {
  /** Integer. */
  seq: number;
  state: SessionState;
}

/** A person switches a session, sandbox or not: yolo (a session grant of approvals.yolo: everything runs without asking), auto (yolo off, a session grant of approvals.auto) or ask (both off). Off is a revocation, and a session deny grant where the host's mode would still turn them on. */
export interface SetApprovals {
  /** From 1 to 128 characters. */
  session: string;
  mode: "ask" | "auto" | "yolo";
}

/** Amounts spent or reserved. */
export interface Spend {
  /** @default 0 */
  usd?: number;
  /**
   * Integer.
   *
   * @default 0
   */
  tokens?: number;
  /**
   * Integer.
   *
   * @default 0
   */
  steps?: number;
}

export interface StartGoal {
  /** Non-empty. */
  key: string;
  goal: GoalSpec;
  session?: string;
}

/** A workflow to start: its IR (docs/modules/workflows.md), or the name of a workflow of the catalog, and its inputs by name. */
export interface StartWorkflow {
  /** Non-empty. */
  key: string;
  workflow: unknown;
  /** @default {} */
  inputs?: unknown;
  session?: string;
}

/** A background job an action started: its id, name and command. */
export interface StartedJob {
  id: string;
  name: string;
  command: string;
}

/** How a step ended. */
export type StepOutcome =
  | {
      kind: "done";
      /** @default null */
      output?: unknown;
    }
  | { kind: "failed"; reason: string }
  | { kind: "skipped"; reason: string };

/** A step as the run's program starts it. */
export interface StepStart {
  /** Non-empty. */
  id: string;
  /** Non-empty. */
  parent?: string;
  /** Non-empty. */
  kind: string;
  /** @default "" */
  label?: string;
  /** @default "" */
  input?: string;
  /** @default {"usd":0,"tokens":0,"steps":0} */
  reserve?: Spend;
}

/** Where a step is. */
export type StepStatus =
  | { kind: "running" }
  | { kind: "waiting"; reason: string }
  | { kind: "ended"; outcome: StepOutcome }
  | { kind: "cancelled" }
  | { kind: "inDoubt" };

/** What the model is writing in a running turn, as it writes it: text the reply adds, or a tool call it started. Not recorded: the complete reply arrives as a context event. */
export interface StreamingNotice {
  session: string;
  /** Integer. */
  turn: number;
  /** @default false */
  fresh?: boolean;
  /** @default "" */
  text?: string;
  tool?: string;
}

export interface SubscribeRun {
  /**
   * A run's id.
   * Non-empty.
   */
  run: string;
  /**
   * Integer, at least 0.
   *
   * @default 0
   */
  after?: number;
}

export interface SubscribeSession {
  /** From 1 to 128 characters. */
  session: string;
  /**
   * Integer, at least 0.
   *
   * @default 0
   */
  after?: number;
}

export type ToolContent =
  | { kind: "text"; text: string }
  | {
      kind: "media";
      media: MediaKind;
      mediaType: string;
      source: MediaSource;
      name?: string;
      /** The files its content quotes (provenance for content exclusions; never sent). */
      sources?: ContentSource[];
    };

/** What the agent changed in a turn (or every turn): the files, the lines added and removed, and the patch. */
export interface TurnChanges {
  /** Integer. */
  turn?: number;
  files: { path: string; kind: "added" | "modified" | "deleted" }[];
  /** Integer. */
  added: number;
  /** Integer. */
  removed: number;
  patch: string;
  /** @default false */
  truncated?: boolean;
}

/** How a turn ended. */
export type TurnEnd =
  | { kind: "completed"; result: TurnResult }
  | { kind: "interrupted" }
  | { kind: "failed"; reason: string }
  | { kind: "abandoned"; reason: string };

/** How a turn finishes its work (spec §4.5). */
export type TurnResult =
  | {
      kind: "done";
      summary: string;
      /** @default [] */
      evidence?: Evidence[];
      verify?: string;
    }
  | {
      kind: "needInput";
      /** Non-empty. Items: Non-empty. */
      requests: string[];
    }
  | {
      kind: "waiting";
      /** Non-empty. Items: Non-empty. */
      jobs?: string[];
      /** Non-empty. Items: Non-empty. */
      runs?: string[];
      note: string;
    };

/** What session/undo previewed or did: the workspace's tree it applies to, the files it puts back, the files it leaves (changed again since) and its patch. */
export interface UndoResult {
  /** Integer. */
  turn?: number;
  tree: string;
  revert: { path: string; kind: "added" | "modified" | "deleted" }[];
  kept: { path: string; kind: "added" | "modified" | "deleted" }[];
  patch: string;
  /** @default false */
  truncated?: boolean;
  applied: boolean;
}

/** Tokens used: input (cached included), output (reasoning included), and their parts. */
export interface Usage {
  /**
   * Integer.
   *
   * @default 0
   */
  input?: number;
  /**
   * Integer.
   *
   * @default 0
   */
  output?: number;
  /**
   * Integer.
   *
   * @default 0
   */
  cacheRead?: number;
  /**
   * Integer.
   *
   * @default 0
   */
  cacheWrite?: number;
  /** Integer. */
  cacheWriteLong?: number;
  /**
   * Integer.
   *
   * @default 0
   */
  reasoning?: number;
}

export interface ValidateWorkflow {
  workflow: unknown;
  inputs?: unknown;
}

export interface WorkflowCatalog {
  workflows: WorkflowEntry[];
  /** @default [] */
  issues?: WorkflowIssue[];
}

/** A workflow of the catalog: its name, description and inputs, and where it is. */
export interface WorkflowEntry {
  name: string;
  description?: string;
  inputs: WorkflowInput[];
  /** @default false */
  command?: boolean;
  origin: string;
  path: string;
}

export interface WorkflowInput {
  name: string;
  type: string;
  description?: string;
  default?: unknown;
}

export interface WorkflowIssue {
  path: string;
  message: string;
}

export interface WorkflowProblems {
  problems: string[];
}
