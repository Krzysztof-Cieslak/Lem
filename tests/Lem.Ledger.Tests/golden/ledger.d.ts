// Generated from F# codecs by Lem.Contracts.TypeScript. Do not edit: change the codecs and regenerate.

/** A code span and what a check of the workspace now found for it. */
export interface AnchorCheck {
  anchor: DecisionAnchor;
  freshness: AnchorFreshness;
}

/** What a check of a code span against the workspace now found. */
export type AnchorFreshness =
  | { kind: "fresh" }
  | { kind: "moved"; span: LineSpan }
  | { kind: "stale" };

/** A settlement a conflicted decision could take: a settled event no later one follows. */
export interface ConflictCandidate {
  /**
   * A stored event's hash: `sha256:` and the SHA-256 of its canonical JSON.
   * Matches /^sha256:[0-9a-f]{64}$/.
   */
  event: string;
  /** Integer, at least 1. */
  seq: number;
  settlement: DecisionSettlement;
  /**
   * Integer, at least 0.
   *
   * @default 0
   */
  draftRevision?: number;
  /** Integer. */
  at: number;
}

/** An opened decision: the fold of its events. */
export interface Decision {
  /**
   * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
   * Matches /^d-[0-9a-f]{16}$/.
   */
  id: string;
  opening: DecisionOpening;
  scope: DecisionScope;
  options: DecisionOption[];
  criteria: DecisionCriterion[];
  suggestions: DecisionSuggestion[];
  findings: FindingEntry[];
  status: DecisionStatus;
  settlement?: DecisionSettlement;
  /** Integer, at least 1. */
  settledSeq?: number;
  why?: DecisionWhy;
  /**
   * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
   * Matches /^d-[0-9a-f]{16}$/.
   */
  supersededBy?: string;
  drafts?: DecisionDraftedWhy[];
  /** Integer, at least 1. */
  adoptedDraft?: number;
  /** The current anchors, when code spans moved; the opening's otherwise. */
  anchors?: DecisionAnchor[];
  /** The code spans that were lost: their lines changed, or their file is gone. */
  lost?: DecisionAnchor[];
  /** While conflicted: the concurrent settlements a person chooses from. */
  conflict?: ConflictCandidate[];
}

/** What a decision is about. */
export type DecisionAnchor =
  | {
      kind: "codeSpan";
      /** Non-empty. */
      path: string;
      span: LineSpan;
      /** Non-empty. */
      digest: string;
    }
  | {
      kind: "symbol";
      /** Non-empty. */
      lang: string;
      /** Non-empty. */
      name: string;
    }
  | {
      kind: "pathGlob";
      /** Non-empty. */
      glob: string;
    }
  | {
      kind: "commit";
      /** Non-empty. */
      sha: string;
    }
  | {
      kind: "sessionAt";
      /** Non-empty. */
      session: string;
      /** Integer, at least 1. */
      seq: number;
    }
  | {
      kind: "runStep";
      /** Non-empty. */
      run: string;
      /** Non-empty. */
      step: string;
    }
  | {
      kind: "related";
      /**
       * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
       * Matches /^d-[0-9a-f]{16}$/.
       */
      decision: string;
      relation: DecisionRelation;
    }
  | {
      kind: "topic";
      /** Non-empty. */
      topic: string;
    };

/** An answer to a decision: an option, options, text, or yes or no. */
export type DecisionAnswer =
  | {
      kind: "choose";
      /**
       * A key: what makes opening and appending idempotent.
       * From 1 to 256 characters.
       */
      option: string;
    }
  | {
      kind: "chooseMany";
      /** Items: A key: what makes opening and appending idempotent. From 1 to 256 characters. */
      options: string[];
    }
  | {
      kind: "text";
      /** Non-empty. */
      text: string;
    }
  | { kind: "confirm"; yes: boolean };

/** A decision the session asked for: its id, question and the response it takes, its context and options, and why the agent asked when it is the agent's question. */
export interface DecisionAsk {
  /**
   * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
   * Matches /^d-[0-9a-f]{16}$/.
   */
  decision: string;
  /** Non-empty. */
  question: string;
  response: DecisionResponse;
  context?: string;
  /** @default [] */
  options?: DecisionOption[];
  reason?: string;
}

/** A criterion options are weighed by. */
export interface DecisionCriterion {
  /**
   * A key: what makes opening and appending idempotent.
   * From 1 to 256 characters.
   */
  key: string;
  /** Non-empty. */
  title: string;
  body?: string;
}

/** A drafted why: its generation, its text (Markdown) and the principal who sent it. */
export interface DecisionDraftedWhy {
  /** Integer, at least 1. */
  generation: number;
  /** Non-empty. */
  text: string;
  /** Non-empty. */
  by: string;
}

/** A decision's effective why: a person's, else the adopted draft, else the latest draft; with its source. */
export interface DecisionEffectiveWhy {
  /** Non-empty. */
  text: string;
  source: DecisionWhySource;
  /**
   * The draft's generation; 0 for a person's why.
   * Integer, at least 0.
   */
  generation: number;
}

/** An event of a decision (spec §12.4). */
export type DecisionEvent =
  | {
      /** A decision's question, frozen once opened. */
      kind: "opened";
      /**
       * A key: what makes opening and appending idempotent.
       * From 1 to 256 characters.
       */
      key: string;
      /** Non-empty. */
      question: string;
      /**
       * Markdown.
       *
       * @default ""
       */
      context?: string;
      response: DecisionResponse;
      scope: DecisionScope;
      /** @default [] */
      anchors?: DecisionAnchor[];
      by: LedgerActor;
      origin: DecisionOrigin;
    }
  | { kind: "optionAppended"; option: DecisionOption }
  | { kind: "criterionAppended"; criterion: DecisionCriterion }
  | {
      /** An answer suggested, and why. */
      kind: "suggested";
      answer: DecisionAnswer;
      rationale: string;
      by: LedgerActor;
    }
  | { kind: "findingAdded"; finding: DecisionFinding }
  | {
      kind: "findingSettled";
      /**
       * A finding's id within its decision.
       * From 1 to 256 characters.
       */
      finding: string;
      status: FindingStatus;
    }
  | {
      kind: "settled";
      settlement: DecisionSettlement;
      /** Integer, at least 0. */
      draftRevision: number;
    }
  | {
      kind: "whyDrafted";
      /** Integer, at least 1. */
      generation: number;
      /** Non-empty. */
      text: string;
    }
  | { kind: "whySet"; why: DecisionWhy }
  | { kind: "promoted"; scope: DecisionScope }
  | { kind: "reanchored"; anchors: DecisionAnchor[] }
  | { kind: "anchorLost"; anchor: DecisionAnchor }
  | {
      kind: "reopened";
      /**
       * A person's principal id, e.g. `user:alice`.
       * Non-empty.
       */
      by: string;
      reason?: string;
    }
  | {
      kind: "superseded";
      /**
       * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
       * Matches /^d-[0-9a-f]{16}$/.
       */
      by: string;
    }
  | {
      kind: "discarded";
      /**
       * A person's principal id, e.g. `user:alice`.
       * Non-empty.
       */
      by: string;
    }
  | {
      kind: "conflictResolved";
      /**
       * A stored event's hash: `sha256:` and the SHA-256 of its canonical JSON.
       * Matches /^sha256:[0-9a-f]{64}$/.
       */
      chosen: string;
      /** Items: A stored event's hash: `sha256:` and the SHA-256 of its canonical JSON. Matches /^sha256:[0-9a-f]{64}$/. */
      rejected: string[];
      /**
       * A person's principal id, e.g. `user:alice`.
       * Non-empty.
       */
      by: string;
    };

/** A fact about a decision's options or criteria, with evidence. */
export interface DecisionFinding {
  /**
   * A finding's id within its decision.
   * From 1 to 256 characters.
   */
  id: string;
  /** Non-empty. */
  text: string;
  /** @default [] */
  evidence?: FindingEvidence[];
  /**
   * A key: what makes opening and appending idempotent.
   * From 1 to 256 characters.
   */
  option?: string;
  /**
   * A key: what makes opening and appending idempotent.
   * From 1 to 256 characters.
   */
  criterion?: string;
  by: LedgerActor;
}

/** Decisions. */
export interface DecisionList {
  decisions: DecisionSummary[];
}

/** A decision's question, frozen once opened. */
export interface DecisionOpening {
  /**
   * A key: what makes opening and appending idempotent.
   * From 1 to 256 characters.
   */
  key: string;
  /** Non-empty. */
  question: string;
  /**
   * Markdown.
   *
   * @default ""
   */
  context?: string;
  response: DecisionResponse;
  scope: DecisionScope;
  /** @default [] */
  anchors?: DecisionAnchor[];
  by: LedgerActor;
  origin: DecisionOrigin;
}

/** An option of a decision. */
export interface DecisionOption {
  /**
   * A key: what makes opening and appending idempotent.
   * From 1 to 256 characters.
   */
  key: string;
  /** Non-empty. */
  title: string;
  body?: string;
  preview?: string;
}

/** Where a settled answer is delivered: a session, a run step, or nowhere. */
export type DecisionOrigin =
  | {
      kind: "session";
      /** Non-empty. */
      session: string;
      /** Non-empty. */
      turn?: string;
    }
  | {
      kind: "runStep";
      /** Non-empty. */
      run: string;
      /** Non-empty. */
      step: string;
    }
  | { kind: "direct" };

/** How a decision relates to another. */
export type DecisionRelation = "dependsOn" | "refines" | "conflicts" | "relates";

/** The kind of answer a decision asks for. */
export type DecisionResponse = "oneOf" | "manyOf" | "text" | "yesNo";

/** Where a decision applies: a session, or a repository (or a path prefix in it). */
export type DecisionScope =
  | {
      kind: "session";
      /** Non-empty. */
      session: string;
    }
  | {
      kind: "repo";
      /** Non-empty. */
      repo: string;
      /** Non-empty. */
      path?: string;
    };

/** A decision's settlement, as the ledger delivers it: the answer, who settled it and the event, and an invitation to draft why when none was adopted or written. */
export interface DecisionSettled {
  /**
   * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
   * Matches /^d-[0-9a-f]{16}$/.
   */
  decision: string;
  settlement: DecisionSettlement;
  /** The position of an event: its stream and sequence number. */
  settled: LedgerRef;
  invite?: string;
}

/** A person's answer to a decision. */
export interface DecisionSettlement {
  answer: DecisionAnswer;
  /**
   * A person's principal id, e.g. `user:alice`.
   * Non-empty.
   */
  by: string;
  note?: string;
}

/** One decision's state: the fold of its stored events. */
export interface DecisionState {
  decision?: Decision;
  /** Integer, at least 0. */
  seq: number;
  /**
   * A stored event's hash: `sha256:` and the SHA-256 of its canonical JSON.
   * Matches /^sha256:[0-9a-f]{64}$/.
   */
  head?: string;
  /**
   * The events no other names as a parent, when not the head alone.
   * Items: A stored event's hash: `sha256:` and the SHA-256 of its canonical JSON. Matches /^sha256:[0-9a-f]{64}$/.
   */
  heads?: string[];
}

/** Where a decision stands. */
export type DecisionStatus = "open" | "settled" | "discarded" | "superseded" | "conflicted";

/** An answer suggested, and why. */
export interface DecisionSuggestion {
  answer: DecisionAnswer;
  rationale: string;
  by: LedgerActor;
}

/** A decision in a list. */
export interface DecisionSummary {
  /**
   * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
   * Matches /^d-[0-9a-f]{16}$/.
   */
  id: string;
  /**
   * A key: what makes opening and appending idempotent.
   * From 1 to 256 characters.
   */
  key: string;
  question: string;
  scope: DecisionScope;
  status: DecisionStatus;
  /**
   * A sequence number of a decision (0 before its first event).
   * Integer, at least 0.
   */
  seq: number;
  why?: DecisionEffectiveWhy;
  /** Settled with a code span lost: what it was anchored to changed. */
  stale?: boolean;
  /** Its lost code spans. */
  lost?: DecisionAnchor[];
  /** Its code spans as the workspace has them now, when checked. */
  checks?: AnchorCheck[];
  /** While conflicted: the concurrent settlements a person chooses from. */
  conflict?: ConflictCandidate[];
  git?: LedgerGitStatus;
}

/** A decision's state, and its effective why with its source. */
export interface DecisionView {
  decision?: Decision;
  /**
   * A sequence number of a decision (0 before its first event).
   * Integer, at least 0.
   */
  seq: number;
  /**
   * A stored event's hash: `sha256:` and the SHA-256 of its canonical JSON.
   * Matches /^sha256:[0-9a-f]{64}$/.
   */
  head?: string;
  /**
   * The events no other names as a parent, when not the head alone.
   * Items: A stored event's hash: `sha256:` and the SHA-256 of its canonical JSON. Matches /^sha256:[0-9a-f]{64}$/.
   */
  heads?: string[];
  why?: DecisionEffectiveWhy;
  /** Settled with a code span lost: what it was anchored to changed. */
  stale?: boolean;
}

/** Why a decision was settled, as a person wrote it. */
export interface DecisionWhy {
  /** Non-empty. */
  text: string;
  /**
   * A person's principal id, e.g. `user:alice`.
   * Non-empty.
   */
  by: string;
}

/** Where a why comes from: a person wrote it, the settlement adopted a draft, or an unreviewed draft. */
export type DecisionWhySource = "person" | "adopted" | "draft";

/** A finding and where it stands. */
export interface FindingEntry {
  finding: DecisionFinding;
  status: FindingStatus;
}

/** Something the person deciding sees with a finding. */
export interface FindingEvidence {
  /** Non-empty. */
  label: string;
  text: string;
}

/** Where a finding stands. */
export type FindingStatus = "open" | "confirmed" | "refuted" | "withdrawn";

/** Who does something to a decision: an agent or a person. */
export type LedgerActor =
  | {
      kind: "agent";
      /** Non-empty. */
      agent: string;
    }
  | {
      kind: "person";
      /**
       * A person's principal id, e.g. `user:alice`.
       * Non-empty.
       */
      user: string;
    };

/** What a command appended to a decision. */
export interface LedgerAppended {
  /**
   * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
   * Matches /^d-[0-9a-f]{16}$/.
   */
  decision: string;
  events: StoredDecisionEvent[];
}

/** A decision's state, its effective why with its source, and where its history in git is now. */
export interface LedgerDecisionView {
  decision?: Decision;
  /**
   * A sequence number of a decision (0 before its first event).
   * Integer, at least 0.
   */
  seq: number;
  /**
   * A stored event's hash: `sha256:` and the SHA-256 of its canonical JSON.
   * Matches /^sha256:[0-9a-f]{64}$/.
   */
  head?: string;
  /**
   * The events no other names as a parent, when not the head alone.
   * Items: A stored event's hash: `sha256:` and the SHA-256 of its canonical JSON. Matches /^sha256:[0-9a-f]{64}$/.
   */
  heads?: string[];
  why?: DecisionEffectiveWhy;
  /** Settled with a code span lost: what it was anchored to changed. */
  stale?: boolean;
  git?: LedgerGitStatus;
}

/** A person discards a decision. */
export interface LedgerDiscardParams {
  /**
   * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
   * Matches /^d-[0-9a-f]{16}$/.
   */
  decision: string;
  /**
   * The client's idempotency key: the same key again, also on another connection, gets the first outcome; without one, the command is keyed by the decision's state.
   * Non-empty.
   */
  key?: string;
}

/** Why the ledger refused a command. */
export type LedgerError =
  | { kind: "invalid"; reason: string }
  | {
      kind: "unknownDecision";
      /**
       * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
       * Matches /^d-[0-9a-f]{16}$/.
       */
      decision: string;
    }
  | {
      kind: "questionFrozen";
      /**
       * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
       * Matches /^d-[0-9a-f]{16}$/.
       */
      decision: string;
    }
  | {
      kind: "keyTaken";
      /**
       * A key: what makes opening and appending idempotent.
       * From 1 to 256 characters.
       */
      key: string;
    }
  | {
      kind: "unknownOption";
      /**
       * A key: what makes opening and appending idempotent.
       * From 1 to 256 characters.
       */
      key: string;
    }
  | {
      kind: "unknownFinding";
      /**
       * A finding's id within its decision.
       * From 1 to 256 characters.
       */
      finding: string;
    }
  | {
      kind: "findingTaken";
      /**
       * A finding's id within its decision.
       * From 1 to 256 characters.
       */
      finding: string;
    }
  | {
      kind: "findingNotOpen";
      /**
       * A finding's id within its decision.
       * From 1 to 256 characters.
       */
      finding: string;
    }
  | {
      kind: "draftTaken";
      /** Integer. */
      generation: number;
    }
  | { kind: "notAPerson"; actor: string }
  | {
      kind: "wrongStatus";
      /**
       * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
       * Matches /^d-[0-9a-f]{16}$/.
       */
      decision: string;
      status: DecisionStatus;
    }
  | { kind: "invalidAnswer"; reason: string }
  | { kind: "notPromotable"; reason: string }
  | { kind: "deferred"; what: string }
  | { kind: "conflict"; code: string; message: string }
  | { kind: "unavailable"; reason: string }
  | {
      kind: "askPending";
      /**
       * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
       * Matches /^d-[0-9a-f]{16}$/.
       */
      decision: string;
      reason: string;
    };

/** A decision to get. */
export interface LedgerGetParams {
  /**
   * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
   * Matches /^d-[0-9a-f]{16}$/.
   */
  decision: string;
}

/** Where a decision's history in the repository's git store is now: present (in the working tree or at HEAD); elsewhere (only on another branch: its settlement does not bind here, do not reuse it); missing (these events are no longer on this branch or any other: history was rewritten, or their files were deleted or reverted here). */
export type LedgerGitStatus =
  | { status: "present" }
  | { status: "elsewhere" }
  | {
      status: "missing";
      /**
       * The events no longer on this branch or any other.
       * Items: A stored event's hash: `sha256:` and the SHA-256 of its canonical JSON. Matches /^sha256:[0-9a-f]{64}$/.
       */
      missing: string[];
    };

/** Where each decision's history in the repository's git store is now, by decision id: sent when a subscription starts and whenever it changes. */
export type LedgerGitStatuses = { [key: string]: LedgerGitStatus };

/** Which decisions to list: in a scope, with a status (all when left out). */
export interface LedgerListParams {
  scope?: DecisionScope;
  /** @default [] */
  statuses?: DecisionStatus[];
  /** Only stale decisions (true: settled with a code span lost), or only others (false). */
  stale?: boolean;
}

/** A decision's stored event and its sequence number. */
export interface LedgerNotice {
  /** Integer, at least 1. */
  seq: number;
  event: StoredDecisionEvent;
}

/**
 * Events seen per decision: each decision's id and the sequence number of the last of its events seen.
 * Values: Integer, at least 0.
 */
export type LedgerPosition = { [key: string]: number };

/** A person promotes a session decision to a repository. */
export interface LedgerPromoteParams {
  /**
   * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
   * Matches /^d-[0-9a-f]{16}$/.
   */
  decision: string;
  /** The repository; the host's when absent (another is refused). */
  repo?: string;
  /** A repo-relative path prefix; the whole repository when absent. */
  path?: string;
  /**
   * The client's idempotency key: the same key again, also on another connection, gets the first outcome; without one, the command is keyed by the decision's state.
   * Non-empty.
   */
  key?: string;
}

/** Decisions whose anchors, path prefix, topics or words match. */
export interface LedgerQuery {
  scope?: DecisionScope;
  /** @default [] */
  paths?: string[];
  /** @default [] */
  topics?: string[];
  text?: string;
  /** @default [] */
  statuses?: DecisionStatus[];
  /** Integer, at least 1. */
  limit?: number;
  /** Only stale decisions (true: settled with a code span lost), or only others (false). */
  stale?: boolean;
}

export interface LedgerRef {
  /**
   * An event stream, `kind/id`.
   * Non-empty.
   */
  stream: string;
  /** Integer, at least 1. */
  seq: number;
}

/** A person reopens a settled decision. */
export interface LedgerReopenParams {
  /**
   * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
   * Matches /^d-[0-9a-f]{16}$/.
   */
  decision: string;
  reason?: string;
  /**
   * The client's idempotency key: the same key again, also on another connection, gets the first outcome; without one, the command is keyed by the decision's state.
   * Non-empty.
   */
  key?: string;
}

/** A person resolves a conflicted decision: one candidate in force, every other rejected. */
export interface LedgerResolveConflictParams {
  /**
   * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
   * Matches /^d-[0-9a-f]{16}$/.
   */
  decision: string;
  /**
   * The candidate's settled event to put in force.
   * Matches /^sha256:[0-9a-f]{64}$/.
   */
  chosen: string;
  /**
   * Every other candidate's settled event.
   * Items: A stored event's hash: `sha256:` and the SHA-256 of its canonical JSON. Matches /^sha256:[0-9a-f]{64}$/.
   */
  rejected: string[];
  /**
   * The client's idempotency key: the same key again, also on another connection, gets the first outcome; without one, the command is keyed by the decision's state.
   * Non-empty.
   */
  key?: string;
}

/** A person writes why a decision was settled; it wins over every draft. */
export interface LedgerSetWhyParams {
  /**
   * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
   * Matches /^d-[0-9a-f]{16}$/.
   */
  decision: string;
  /** Markdown. */
  text: string;
  /**
   * The client's idempotency key: the same key again, also on another connection, gets the first outcome; without one, the command is keyed by the decision's state.
   * Non-empty.
   */
  key?: string;
}

/** A person settles an open decision. */
export interface LedgerSettleParams {
  /**
   * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
   * Matches /^d-[0-9a-f]{16}$/.
   */
  decision: string;
  answer: DecisionAnswer;
  note?: string;
  /**
   * Integer, at least 0.
   *
   * @default 0
   */
  draftRevision?: number;
  /**
   * The client's idempotency key: the same key again, also on another connection, gets the first outcome; without one, the command is keyed by the decision's state.
   * Non-empty.
   */
  key?: string;
}

/** One decision's events, or every decision's, after a position: replayed, then live. */
export interface LedgerSubscribeParams {
  /**
   * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
   * Matches /^d-[0-9a-f]{16}$/.
   */
  decision?: string;
  /** @default {} */
  after?: LedgerPosition;
}

/** A person records that another decision supersedes this one. */
export interface LedgerSupersedeParams {
  /**
   * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
   * Matches /^d-[0-9a-f]{16}$/.
   */
  decision: string;
  /**
   * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
   * Matches /^d-[0-9a-f]{16}$/.
   */
  by: string;
  /**
   * The client's idempotency key: the same key again, also on another connection, gets the first outcome; without one, the command is keyed by the decision's state.
   * Non-empty.
   */
  key?: string;
}

/** The workspace as a decisions panel shows it: whether the host has a git store for it, the checked-out branch, HEAD, and the decisions whose files are not committed. */
export interface LedgerWorkspace {
  git: boolean;
  branch?: string;
  head?: string;
  /**
   * Items: A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key. Matches /^d-[0-9a-f]{16}$/.
   *
   * @default []
   */
  uncommitted?: string[];
}

/** Lines of a file, 1-based and inclusive. */
export interface LineSpan {
  /** Integer, at least 1. */
  start: number;
  /** Integer, at least 1. */
  end: number;
}

/** A decision's event as stores keep it, with its hash and causal parents. */
export interface StoredDecisionEvent {
  /** Integer, exactly 1. */
  schemaVersion: number;
  /**
   * A stored event's hash: `sha256:` and the SHA-256 of its canonical JSON.
   * Matches /^sha256:[0-9a-f]{64}$/.
   */
  hash: string;
  /** Items: A stored event's hash: `sha256:` and the SHA-256 of its canonical JSON. Matches /^sha256:[0-9a-f]{64}$/. */
  parents: string[];
  /**
   * A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key.
   * Matches /^d-[0-9a-f]{16}$/.
   */
  decision: string;
  event: DecisionEvent;
  /** Non-empty. */
  by: string;
  /**
   * Microseconds since the Unix epoch, UTC.
   * Integer.
   */
  at: number;
}
