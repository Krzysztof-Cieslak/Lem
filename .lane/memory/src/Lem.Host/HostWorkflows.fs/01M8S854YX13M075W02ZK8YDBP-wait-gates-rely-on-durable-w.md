---
id: 01M8S854YX13M075W02ZK8YDBP
anchor: module Gates
created: 2026-12-01T16:49:08Z
norm: '1'
---

Wait gates rely on durable waiting steps: the node's work sends WaitStep, waits (grant await / clock), sends ResumeStep and returns (the context ends the step). After a restart nobody runs that work: Gates.resume (Host start, after waking runs) re-asks with the same key and ends the step with ResumeStep + EndStep; the program waits for it in the log. Keep both paths' outcome logic in Gates.outcome.
