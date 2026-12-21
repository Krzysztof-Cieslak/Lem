---
id: 01MAC72XZS0RH33PZJBC6HGN0P
anchor: '@file'
created: 2026-12-21T11:51:42Z
norm: '1'
sig: 652f623c99bf49d7
body_hash: 16b5261197b84818
raw_hash: 8bd3adaf2e75c433
lines: 1-1324
---

A cell is sent only once the wall clock started (its reading and first delay), and an interrupt waits until the cell was sent: otherwise guard time before the first round is lost, or an early interrupt finds no cell.
