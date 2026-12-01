---
id: 01M8S72AREYKHCHZ5383KDKG11
anchor: let namedSpecs
created: 2026-12-01T16:30:07Z
norm: '1'
---

A node's env (T304f) is a spec of config by name; one without a workspace path gets the project's. copyEnvironment reuses a live env record with the same spec name and path, so a named environment is made once and kept (like the workspace's); isolated copies are laid over the named spec (Place.Spec).
