---
id: 01M8J5Y5TZJVHJNQTH5XPG26VF
anchor: Usage
created: 2026-11-28T22:55:41Z
norm: '1'
---

`cacheWriteLong` is written only when it is not 0: usages recorded before it (context events, cassettes, golden files) must keep their JSON, and a missing field reads as 0.
