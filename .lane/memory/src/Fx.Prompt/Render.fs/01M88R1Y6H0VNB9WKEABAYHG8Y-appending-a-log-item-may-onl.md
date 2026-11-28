---
id: 01M88R1Y6H0VNB9WKEABAYHG8Y
anchor: '@file'
created: 2026-11-25T06:59:54Z
norm: '1'
sig: a87afd278bac8225
body_hash: f1757cf2521fc3b2
raw_hash: d308cb4141d37845
vouched: 2026-11-28T23:02:10Z
lines: 1-470
---

Appending a log item may only append (role, part) pairs to the rendered history, and a reply's Shown blocks must render exactly as the suffix did (both through Piece.parts): otherwise a request stops being a prefix of the next, caches miss and Anthropic's prefix check on preserved thinking fails (400).
