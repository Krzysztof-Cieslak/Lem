---
id: 01M9JTV6XHMCVJBVGDRA900X9Y
anchor: '@file'
created: 2026-12-11T15:16:46Z
norm: '1'
supersedes: 01M9JSZPMNSRAEMTJTYWPFSTB1
---

Watchers wait on WorkingStore.Changed (the projection's change signal) and the decision streams, not on the index head: an opening's index entry is written before its events (indexOpening), so the index can move before the projection has the decision. start refreshes each decision from its last indexed seq, which re-adds entries lost between an append and its refresh.
