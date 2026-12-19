---
id: 01MA7K3S0A7VK4QV5HJ5PMJJHP
anchor: AskPending
created: 2026-12-19T16:45:41Z
norm: '1'
supersedes: 01MA7JKPJ1N8PH908V3N0NPZP0
---

Once the decision opened for the asking session, a transient askOpen failure (AskFailure.Stopped, or no session host yet) must give LedgerError.AskPending, never a fallback: its Ask intent or Delivery.recover opens decision/<id> (keyed <opened>/ask), so CodeAct.ask's agent.question would ask twice. A session's refusal (AskFailure.Refused) refuses those too, so it must stay Unavailable and fall back, or the question never shows (T301j).
