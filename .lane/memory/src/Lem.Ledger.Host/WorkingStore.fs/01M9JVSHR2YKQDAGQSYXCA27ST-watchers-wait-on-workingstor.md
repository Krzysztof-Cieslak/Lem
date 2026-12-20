---
id: 01M9JVSHR2YKQDAGQSYXCA27ST
anchor: '@file'
created: 2026-12-11T15:33:20Z
norm: '1'
sig: f24e59bb6b3723f4
body_hash: d575191e865314ec
raw_hash: 2c110a4012a39ee6
vouched: 2026-12-20T03:39:31Z
lines: 1-319
supersedes: 01M9JTV6XHMCVJBVGDRA900X9Y
---

Watchers wait on WorkingStore.Changed (the projection's change signal) and the decision streams, not on the index head: an opening's index entry is written before its events (indexOpening). start indexes every event of a decision the index lacks (holes too, not only after its last entry); LedgerService shields a command's outcome and its refresh from the caller's cancellation.
