---
id: 01M89DK551BAFT73AYT2N52WR6
anchor: '@file'
created: 2026-11-25T13:16:18Z
norm: '1'
sig: db3b0ba23b6b6eca
body_hash: 2c1a252cb58f7a10
raw_hash: 023daa4d8c453e84
vouched: 2026-12-20T22:22:05Z
lines: 1-411
---

Every handler checks IdentityServer.caller with ClientProtocol.leastRole before acting, and a client's idempotency key is always client/<client id>/<key> (never the raw key): host-derived keys and other clients' must stay unreachable.
