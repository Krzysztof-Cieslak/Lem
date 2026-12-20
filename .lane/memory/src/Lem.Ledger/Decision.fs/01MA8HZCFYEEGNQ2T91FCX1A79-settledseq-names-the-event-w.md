---
id: 01MA8HZCFYEEGNQ2T91FCX1A79
anchor: let private settle
created: 2026-12-20T01:45:03Z
norm: '1'
---

SettledSeq names the event where a settlement was first put in force (its Settled, or the resolution or reopening that put it there): Delivery.deliver folds to that seq and needs the settlement in force there, and react delivers only when SettledSeq = the event's seq, so a same-answer merge or a resolution choosing the delivered settlement delivers nothing new.
