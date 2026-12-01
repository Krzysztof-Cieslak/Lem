---
id: 01M8RZ63S6W3K1ZBZWNKF8NZH5
anchor: let packagesOf
created: 2026-12-01T14:12:22Z
norm: '1'
---

Config packages are read inside readConfig (an effect), so HostConfig carries them as candidates and Setup.candidates needs the config; a project's are read only once it is trusted and load as Source.Project (no privileged contributions). Codec.record ignores unknown members, so ConfigFile checks extensions' members by hand (a project may not set disabled).
