---
id: 01M8Q9QWCENW0V7NHYCAXBX5X9
anchor: type ICopyEnv
created: 2026-11-30T22:38:21Z
norm: '1'
---

Workspace-copy providers are extensions (privileged): bundled ones are native and run commands only through ICopyEnv's shell (the workspace environment's, given by the host per call), never their own processes; failures are Result messages, CopyCommands.fail/caught for code that throws.
