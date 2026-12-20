---
id: 01MA8KM0VRRHT42CDYTNVK3XFK
anchor: type LedgerStoreEnv
created: 2026-12-20T02:13:48Z
norm: '1'
---

Store functions take a CancellationToken, but IScopeWith gives back only IExtensionEnv: rebuild the provider's env per call with LedgerStoreEnv.withScope, never capture a scope.
