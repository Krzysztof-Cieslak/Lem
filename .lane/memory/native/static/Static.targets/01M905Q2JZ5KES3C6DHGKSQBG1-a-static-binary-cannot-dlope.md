---
id: 01M905Q2JZ5KES3C6DHGKSQBG1
anchor: '@file'
created: 2026-12-04T09:21:10Z
norm: '1'
---

A static binary cannot dlopen: every libc P/Invoke is bound at link time (DirectPInvoke libc). An import of an entry point musl or Linux lacks must name another library (macOS's: MacLibc in src/Lem.Envd.Live/Native/Posix.fs), or the static link fails.
