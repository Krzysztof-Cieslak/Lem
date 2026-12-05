---
id: 01M899TDGPGSKYHMX099KHWZ2D
anchor: '@file'
created: 2026-11-25T12:10:22Z
norm: '1'
sig: 652f623c99bf49d7
body_hash: a25ade2e0ef69fb3
raw_hash: 67ede83dca7a05b3
vouched: 2026-12-05T14:53:03Z
lines: 1-505
---

A call is in doubt exactly when the journal has its callStarted and the context log has no receipt for it: journal the start before the call does anything, and never add a second end record that could disagree with the receipt.
