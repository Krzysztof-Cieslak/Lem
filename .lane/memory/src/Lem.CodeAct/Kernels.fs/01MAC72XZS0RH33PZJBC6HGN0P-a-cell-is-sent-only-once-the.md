---
id: 01MAC72XZS0RH33PZJBC6HGN0P
anchor: '@file'
created: 2026-12-21T11:51:42Z
norm: '1'
---

A cell is sent only once the wall clock started (its reading and first delay), and an interrupt waits until the cell was sent: otherwise guard time before the first round is lost, or an early interrupt finds no cell.
