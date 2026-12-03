---
id: 01M8YYGH3G6J4ZFKSZ04XJKF08
anchor: let install
created: 2026-12-03T21:56:01Z
norm: '1'
---

An environment's sandbox is made before its components install and is registered in ScriptSandboxes under environment:<id> meanwhile: the host's installer runs install scripts only in a registered sandbox that confines (staging the only writable path). Keep the sandbox before the components, and always remove the registration (finally).
