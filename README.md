# copilot-satelite

A Windows tray bridge for task-level communication between **existing Copilot desktop-app
sessions** on two PCs. It is not remote GUI control and not a replacement SDK-hosted agent.

The same application runs on both machines. Neither is a server.

## State of the work

- **M1 — feasibility.** Passed on two machines. A background session accepts a task, replies, and
  accepts a follow-up. The harness that proved it is kept in [`spike/`](spike/README.md) and is
  frozen until its replacement is proven.
- **M2 — the bridge.** The durable, authenticated core: protocol and validation, grants and
  generation fencing, a durable store with resume, the local session endpoint, and pinned mutual
  TLS between machines.
- **M3 — the session extension.** The production extension a Copilot session loads to reach the
  bridge, with its tools and its reconnection behaviour.
- **M4 — finding and trusting a machine.** Discovery on the local network, a pairing ceremony that
  shows the same words on both machines, and a tray menu that can show a paired machine and forget
  it.
- **M5 — installing.** The application installs, updates, rolls back and removes itself within the
  user's own profile, and runs the bridge while it sits in the notification area. See
  [`docs/installing.md`](docs/installing.md).
- **Sharing.** A connected session can be offered to a paired machine from the tray menu under a
  name the other end displays. An existing session there can discover and bind the offer with
  explicit human confirmation, send work, and converge withdrawal live or after reconnect.

[`docs/bridge.md`](docs/bridge.md) records the rules all of this enforces, and why.

## Layout

| Path | Contents |
| --- | --- |
| `src/CopilotSatelite.Core` | The bridge: protocol, grants, store, local endpoint, peer transport, discovery, pairing, installation |
| `src/CopilotSatelite.Tray` | The tray application, which hosts the bridge and installs itself |
| `src/extension` | The session extension, bundled with the application |
| `tests/CopilotSatelite.Core.Tests` | Tests, including end-to-end runs over a real TLS connection |
| `tools/` | Build and packaging scripts |
| `spike/` | The M1 feasibility harness and its two-PC runbook — frozen |
| `docs/` | How the bridge behaves, and how to install it |

## Building

```powershell
dotnet build -c Debug
dotnet test -c Debug
```

Targets .NET 10 on Windows.

To build the single setup executable a user runs:

```powershell
dotnet script tools/Publish.csx
```

This writes `artifacts\CopilotSatelite-Setup.exe`. `tools/RehearseInstall.csx` then exercises a
whole install, update, rollback and removal against its unpacked payload in a temporary folder,
without touching your own installation or the registry.

## What one machine cannot establish

The tests run over loopback. Real LAN transport, one-way packet loss, multicast discovery between
two machines, verifying a peer fingerprint over an untrusted channel, and both applications
exiting simultaneously require two machines and are not claimed here.
