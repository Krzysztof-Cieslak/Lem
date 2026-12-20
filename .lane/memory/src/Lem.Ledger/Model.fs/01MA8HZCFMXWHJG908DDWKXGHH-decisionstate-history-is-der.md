---
id: 01MA8HZCFMXWHJG908DDWKXGHH
anchor: DecisionHistory
created: 2026-12-20T01:45:03Z
norm: '1'
---

DecisionState.History is derived from the events, never written by Codecs.state, and its equality is always true, so states written before T302c read back equal. A state read from JSON lacks the ancestry: fold forks from the events (Decision.replay), never from a decoded state.
