# copilot-satelite

A Windows tray bridge for task-level communication between **existing Copilot desktop-app
sessions** on two PCs. It is not remote GUI control and not a replacement SDK-hosted agent.

## State of the work

- **M1 — feasibility.** Passed on two machines. A background session accepts a task, replies, and
  accepts a follow-up. The harness that proved it is kept in [`spike/`](spike/README.md) and is
  frozen until its replacement is proven.
- **M2 — the bridge.** The durable, authenticated core: protocol and validation, grants and
  generation fencing, a durable store with resume, the local session endpoint, and pinned mutual
  TLS between machines. See [`docs/bridge.md`](docs/bridge.md) for the rules it enforces.
- **M3–M5** — the production extension, tray and pairing UX, and packaging. Not started.

## Layout

| Path | Contents |
| --- | --- |
| `src/CopilotSatelite.Core` | The bridge: protocol, grants, store, local endpoint, peer transport |
| `tests/CopilotSatelite.Core.Tests` | Tests, including end-to-end runs over a real TLS connection |
| `spike/` | The M1 feasibility harness and its two-PC runbook — frozen |
| `docs/bridge.md` | How the bridge behaves and why |

## Building

```powershell
dotnet build -c Debug
dotnet test -c Debug
```

Targets .NET 10 on Windows.

## What one machine cannot establish

The tests run over loopback. Real LAN transport, one-way packet loss, verifying a peer
fingerprint over an untrusted channel, and both applications exiting simultaneously require two
machines and are not claimed here.
