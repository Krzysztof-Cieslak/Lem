---
id: 01M8V9X8K99CZNT0CC4G6B3AY1
anchor: module WorkflowWorker
created: 2026-12-02T11:58:15Z
norm: '1'
---

The worker must stay deterministic for replay: the prelude assigns step ids by call order, sorts 'after' (parallel steps end in any order), and exceptions from a step (replay divergence, suspension) are rethrown after the cell, never surfaced as JS errors. Cells are TSX: no generic arrow functions in the prelude.
