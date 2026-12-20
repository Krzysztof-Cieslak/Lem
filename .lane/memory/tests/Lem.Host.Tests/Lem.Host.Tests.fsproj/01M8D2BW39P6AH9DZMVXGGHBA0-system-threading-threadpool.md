---
id: 01M8D2BW39P6AH9DZMVXGGHBA0
anchor: '@file'
created: 2026-11-26T23:17:03Z
norm: '1'
sig: 81590f63c7cc7524
body_hash: 91ba134f24a2ff95
raw_hash: 19f179989041b12f
vouched: 2026-12-20T02:47:20Z
lines: 1-36
---

System.Threading.ThreadPool.ThreadTimeoutMs stays short (1 s) here: the kernel-stays live test relies on idle pool threads ending within its idle gap to catch a process tied to the thread that started it.
