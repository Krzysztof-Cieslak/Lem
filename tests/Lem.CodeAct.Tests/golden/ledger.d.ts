// Generated from F# codecs by Lem.Contracts.TypeScript. Do not edit: change the codecs and regenerate.

/** The host bridge: what cells can call, and the types it uses. */
declare namespace lem {
  /** Ends the turn with a result the host checks. If it is rejected, this throws with the reasons (code finishRejected): fix the result and call it again. */
  function finish(result: TurnResult): Promise<null>;

  /** The decision ledger (spec §12): choices among alternatives, with their rationale. Look up what was decided before choosing (relevant, check); open a decision for people, or ask one and wait for its answer; suggest an answer, add findings and draft why a decision was settled. Only people settle decisions, and a person's why wins over drafts. */
  const ledger: {
    /**
     * Adds a finding to an open decision: a fact about its options or criteria, with evidence.
     *
     * @param decision A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key. Matches /^d-[0-9a-f]{16}$/.
     * @param finding The finding: id, text, evidence, and the option or criterion it is about.
     */
    addFinding(decision: string, finding: LedgerFindingInput): Promise<Decision>;
    /**
     * Asks people a decision and ends your turn when the cell ends, waiting for the answer: it arrives as your next input. The same key again gives the same decision; one already settled is returned with its answer, and your turn goes on. Do not call finish in the same cell.
     *
     * @param opening The decision: key, question, response kind and options.
     */
    ask(opening: LedgerOpening): Promise<Decision>;
    /**
     * The settled decisions that already answer this: a decision's key in this session, or the digest of a code span decisions are anchored to. Reuse their answers instead of asking again. A conflicted one (status conflicted, its conflict the candidate settlements) has no answer: a person must resolve it first, so do not pick a candidate yourself.
     *
     * @param check A key or a digest.
     */
    check(check: LedgerCheck): Promise<DecisionList>;
    /**
     * Drafts why a decision is or was settled so (Markdown): people see the draft and may adopt it when they settle; a person's own why wins. Draft it when you know why, e.g. after a settlement you asked for arrives.
     *
     * @param decision A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key. Matches /^d-[0-9a-f]{16}$/.
     * @param text Why: Markdown. Non-empty.
     */
    draftWhy(decision: string, text: string): Promise<Decision>;
    /**
     * Opens a decision for people to settle, in this session: the same key again gives the same decision. Your turn goes on, and its answer is not sent to you: find it later with ledger.check or ledger.relevant, or use ledger.ask to wait for it.
     *
     * @param opening The decision: key, question, response kind and options.
     */
    open(opening: LedgerOpening): Promise<Decision>;
    /**
     * The decisions relevant to what you are about to do, best first: those anchored to the paths, under a path prefix that covers them, on the topics, or with the words. Read them before choosing, so you follow what was decided.
     *
     * @param search What to look for; every decision you may see by default.
     */
    relevant(search?: LedgerSearch): Promise<DecisionList>;
    /**
     * The digest of the lines of a range (from fs.read with lines, or a match of repo.grep), as decisions anchored to them record it: give it to ledger.check to find settled decisions about these lines. A range can also be given as an anchor when opening a decision.
     *
     * @param range Lines of a file.
     * @returns sha256:<hex>
     */
    spanDigest(range: FileRange): Promise<string>;
    /**
     * Suggests an answer to an open decision, with why: people see it when they settle it.
     *
     * @param decision A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key. Matches /^d-[0-9a-f]{16}$/.
     * @param answer The answer you suggest, fitting the decision's response.
     * @param rationale Why: Markdown. Non-empty.
     */
    suggest(decision: string, answer: DecisionAnswer, rationale: string): Promise<Decision>;
  };

  /** A code span and what a check of the workspace now found for it. */
  interface AnchorCheck {
    anchor: DecisionAnchor;
    freshness: AnchorFreshness;
  }

  /** What a check of a code span against the workspace now found. */
  type AnchorFreshness =
    | { kind: "fresh" }
    | { kind: "moved"; span: LineSpan }
    | { kind: "stale" };

  /** A settlement a conflicted decision could take: a settled event no later one follows. */
  interface ConflictCandidate {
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
  interface Decision {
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
  type DecisionAnchor =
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
  type DecisionAnswer =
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

  /** A criterion options are weighed by. */
  interface DecisionCriterion {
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
  interface DecisionDraftedWhy {
    /** Integer, at least 1. */
    generation: number;
    /** Non-empty. */
    text: string;
    /** Non-empty. */
    by: string;
  }

  /** A decision's effective why: a person's, else the adopted draft, else the latest draft; with its source. */
  interface DecisionEffectiveWhy {
    /** Non-empty. */
    text: string;
    source: DecisionWhySource;
    /**
     * The draft's generation; 0 for a person's why.
     * Integer, at least 0.
     */
    generation: number;
  }

  /** A fact about a decision's options or criteria, with evidence. */
  interface DecisionFinding {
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
  interface DecisionList {
    decisions: DecisionSummary[];
  }

  /** A decision's question, frozen once opened. */
  interface DecisionOpening {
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
  interface DecisionOption {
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
  type DecisionOrigin =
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
  type DecisionRelation = "dependsOn" | "refines" | "conflicts" | "relates";

  /** The kind of answer a decision asks for. */
  type DecisionResponse = "oneOf" | "manyOf" | "text" | "yesNo";

  /** Where a decision applies: a session, or a repository (or a path prefix in it). */
  type DecisionScope =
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

  /** A person's answer to a decision. */
  interface DecisionSettlement {
    answer: DecisionAnswer;
    /**
     * A person's principal id, e.g. `user:alice`.
     * Non-empty.
     */
    by: string;
    note?: string;
  }

  /** Where a decision stands. */
  type DecisionStatus = "open" | "settled" | "discarded" | "superseded" | "conflicted";

  /** An answer suggested, and why. */
  interface DecisionSuggestion {
    answer: DecisionAnswer;
    rationale: string;
    by: LedgerActor;
  }

  /** A decision in a list. */
  interface DecisionSummary {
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

  /** Why a decision was settled, as a person wrote it. */
  interface DecisionWhy {
    /** Non-empty. */
    text: string;
    /**
     * A person's principal id, e.g. `user:alice`.
     * Non-empty.
     */
    by: string;
  }

  /** Where a why comes from: a person wrote it, the settlement adopted a draft, or an unreviewed draft. */
  type DecisionWhySource = "person" | "adopted" | "draft";

  /** Evidence for a result: what was checked and what it showed. */
  interface Evidence {
    /** Non-empty. */
    kind: string;
    summary: string;
    /** @default null */
    detail?: unknown;
  }

  /** Lines of a file, as fs.read gives them or an edit left them (digest and lines are the whole file's). */
  interface FileRange {
    path: string;
    /**
     * The first line, 1-based.
     * Integer, at least 1.
     */
    start: number;
    /**
     * The last line, inclusive; start - 1 when there are none.
     * Integer, at least 0.
     */
    end: number;
    /** The lines, with their line endings. */
    text: string;
    /**
     * SHA-256 of the content: sha256:<hex>.
     * Matches /^sha256:[0-9a-fA-F]{64}$/.
     */
    digest: string;
    /**
     * The whole file's line count.
     * Integer, at least 0.
     */
    lines: number;
  }

  /** A finding and where it stands. */
  interface FindingEntry {
    finding: DecisionFinding;
    status: FindingStatus;
  }

  /** Something the person deciding sees with a finding. */
  interface FindingEvidence {
    /** Non-empty. */
    label: string;
    text: string;
  }

  /** Where a finding stands. */
  type FindingStatus = "open" | "confirmed" | "refuted" | "withdrawn";

  /** Who does something to a decision: an agent or a person. */
  type LedgerActor =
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

  /** What to check: a key, or a code span's digest (one of them). */
  interface LedgerCheck {
    /**
     * A decision's key in this session.
     * Non-empty.
     */
    key?: string;
    /**
     * The digest of a code span a decision is anchored to (sha256:<hex>).
     * Non-empty.
     */
    digest?: string;
  }

  /** A fact about a decision's options or criteria, with evidence. */
  interface LedgerFindingInput {
    /**
     * The finding's id within its decision.
     * Non-empty.
     */
    id: string;
    /** Non-empty. */
    text: string;
    /** @default [] */
    evidence?: FindingEvidence[];
    /**
     * The option it is about.
     * Non-empty.
     */
    option?: string;
    /**
     * The criterion it is about.
     * Non-empty.
     */
    criterion?: string;
  }

  /** Where a decision's history in the repository's git store is now: present (in the working tree or at HEAD); elsewhere (only on another branch: its settlement does not bind here, do not reuse it); missing (these events are no longer on this branch or any other: history was rewritten, or their files were deleted or reverted here). */
  type LedgerGitStatus =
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

  /** A decision to open in this session: its question, what it is about and its options. */
  interface LedgerOpening {
    /**
     * What makes opening idempotent: the same key again in this session gives the same decision.
     * Non-empty.
     */
    key: string;
    /**
     * The question, frozen once opened.
     * Non-empty.
     */
    question: string;
    /**
     * Markdown: what the person deciding should know.
     *
     * @default ""
     */
    context?: string;
    response: DecisionResponse;
    /** @default [] */
    anchors?: (DecisionAnchor | FileRange)[];
    /** @default [] */
    options?: DecisionOption[];
    /** @default [] */
    criteria?: DecisionCriterion[];
  }

  /** What to look for: decisions whose anchors, paths, topics or words match. */
  interface LedgerSearch {
    /**
     * Repo-relative paths: decisions anchored to them, or whose path prefix covers them.
     *
     * @default []
     */
    paths?: string[];
    /** @default [] */
    topics?: string[];
    /** Words matched against questions, options and why. */
    text?: string;
    /** @default [] */
    statuses?: DecisionStatus[];
    /**
     * At most this many decisions (20 by default).
     * Integer, at least 1.
     */
    limit?: number;
    /** Only stale decisions (true: settled, and what they were anchored to changed), or only others (false). */
    stale?: boolean;
  }

  /** Lines of a file, 1-based and inclusive. */
  interface LineSpan {
    /** Integer, at least 1. */
    start: number;
    /** Integer, at least 1. */
    end: number;
  }

  /** How a turn finishes its work (spec §4.5). */
  type TurnResult =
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
}
