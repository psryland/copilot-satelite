# copilot-satelite

A planned Windows tray bridge for task-level communication between **existing Copilot desktop-app sessions** on two PCs.
It is not remote GUI control or a replacement SDK-hosted agent.

The repository currently contains the **M1 feasibility harness**, not the tray application:

- C#/.NET 10 bridge with pinned mutual TLS, explicit session activation, durable transport records, and generation fencing.
- Official MCP stdio adapter and a per-session JavaScript extension for tasks, correlated replies, and human-request mirroring.
- Local integration tests and a [two-PC experiment runbook](spike/README.md).

The local checks do **not** establish that background app sessions or native/proxy approval UIs work end to end.
The two-PC experiment is a go/no-go gate before discovery, WPF tray UX, or packaging.
