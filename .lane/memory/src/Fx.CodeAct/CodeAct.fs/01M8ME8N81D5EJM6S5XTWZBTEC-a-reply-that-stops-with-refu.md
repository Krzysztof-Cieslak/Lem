---
id: 01M8ME8N81D5EJM6S5XTWZBTEC
anchor: call
created: 2026-11-29T19:59:42Z
norm: '1'
supersedes: 01M8M6X9V8B1K98PRMH2TAEF25
---

A reply that stops with refusal or contentFilter is never counted as an empty reply: it is asked for again (unrecorded, the same request) only codeact.policy.refusalRetries times, since a repeat is usually refused again; then the turn ends on the last one with a reason that says so, never "empty replies".
