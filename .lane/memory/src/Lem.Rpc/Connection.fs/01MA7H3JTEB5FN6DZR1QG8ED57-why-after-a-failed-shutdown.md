---
id: 01MA7H3JTEB5FN6DZR1QG8ED57
anchor: let answers
created: 2026-12-19T16:10:37Z
norm: '1'
---

Why: after a failed shutdown (TransportFailed, ProtocolViolation, HandshakeFailed) the connection sends no responses: the failure cancels the handlers, and their cancelled replies reached a client that must see Disconnected when the transport still took frames (T156c, in-process on CI). Local and Peer closes still answer (a peer that closed its output gets its answers).
