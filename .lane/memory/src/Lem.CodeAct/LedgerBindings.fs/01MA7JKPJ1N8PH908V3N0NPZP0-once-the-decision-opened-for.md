---
id: 01MA7JKPJ1N8PH908V3N0NPZP0
anchor: AskPending
created: 2026-12-19T16:36:54Z
norm: '1'
---

Once the decision opened for the asking session, a failed Delivery.askOpen must give LedgerError.AskPending, never Unavailable: its Ask intent or Delivery.recover opens decision/<id> anyway (keyed <opened>/ask), so any fallback (CodeAct.ask's agent.question) asks the question twice (T301j).
