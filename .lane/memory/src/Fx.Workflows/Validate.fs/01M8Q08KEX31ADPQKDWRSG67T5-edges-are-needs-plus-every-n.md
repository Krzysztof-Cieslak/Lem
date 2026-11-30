---
id: 01M8Q08KEX31ADPQKDWRSG67T5
anchor: let workflow
created: 2026-11-30T19:52:43Z
norm: '1'
---

Edges are needs plus every node an expression reads (and resumed nodes): a node only reads upstream values. Typed edges check paths against node values' schemas; a continueOnError node's value may be {error}, so its schema gets an optional error field.
