---
id: 01M8J5Y5V4S6NQMC47W3YM1EM2
anchor: Usage.cost
created: 2026-11-28T22:55:41Z
norm: '1'
---

Long cache writes are priced at `Cost.CacheWriteLong` (falling back to the write price) and are a part of `CacheWrite`, never added to it: `uncached` subtracts `CacheWrite` only.
