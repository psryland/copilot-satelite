# Copilot Satelite

Copilot Satelite lets a **GitHub Copilot desktop-app session on one Windows PC hand work to a
Copilot session on another PC**. Typical use: you drive from a laptop while the work runs on a
desktop that has the GPU, the devkit, the build cache, or the hardware under test.

It is a small tray application plus a Copilot session extension. It carries **prompts, replies,
and questions** between two existing sessions. It is not remote desktop, does not share files or
screens, and does not start a new agent; the session on the other PC does the work with its own
tools and its own checkout, exactly as if you had typed the prompt there.

The same application runs on both machines. Neither machine is the server.

```mermaid
flowchart LR
    subgraph Laptop["Your PC (proxy)"]
        S1["Copilot session<br/>model: satelite/remote"] -- named pipe --> T1["Satelite tray"]
    end
    subgraph Desktop["Other PC (worker)"]
        T2["Satelite tray"] -- named pipe --> S2["Copilot session<br/>does the actual work"]
    end
    T1 <-- "mutual TLS, TCP 47611" --> T2
```

## Quick start

1. **Install on both PCs.** Download `CopilotSateliteInstaller_v<version>.msi` from the
   [latest release](https://github.com/psryland/copilot-satelite/releases/latest) and run it. It
   installs per-user and needs no administrator rights or .NET installation.
2. **Start the tray app on both PCs**, then start (or restart) the Copilot sessions you want to
   use. Sessions connect to the tray only when they start.
3. **Pair the PCs once.** On both PCs right-click the tray icon, choose **Add a machine…**, pick
   the other PC, and check that both PCs show the same words before confirming.
4. **Share a session on the worker PC.** Tray menu **Share a session…**, or ask that session to
   run `satelite_share`.
5. **Connect from your PC.** Tray menu **Connect to a shared session…**, or in a session ask
   Copilot to run `satelite_offers` and then `satelite_bind`. Confirm when asked.
6. **Type prompts as normal.** While bound, the session uses the `satelite/remote` model, so each
   prompt runs on the other PC and the reply appears here. Your previous model is restored when
   the binding ends.

There is also a `copilot-satelite` Copilot skill in
[psryland/copilot-skills](https://github.com/psryland/copilot-skills) that performs the install,
firewall, start-up, and diagnostic steps for you and walks you through pairing.

Full instructions, upgrade notes, and troubleshooting: [`docs/installing.md`](docs/installing.md).

## Session tools

The extension adds these tools to every Copilot session on a machine running the tray:

| Tool | Purpose |
| --- | --- |
| `satelite_status` | Show the peer connection and this session's bindings. Sends nothing. |
| `satelite_share` | Offer this session to the paired PC. Asks you to confirm. |
| `satelite_offers` | List sessions the paired PC is offering. |
| `satelite_bind` | Connect this session to an offer. Asks you to confirm. |
| `satelite_send` | Send an explicit task to the bound session. |

A session is either a **worker** (shared, receives work) or a **proxy** (bound, sends work),
never both. Questions the worker asks a human can be answered from either PC; the model can never
answer them on a human's behalf.

## Security model

- **Pairing** uses multicast discovery on the local network and a word-comparison ceremony. Each
  PC pins the other's certificate fingerprint; afterwards all traffic is mutual TLS.
- **Nothing is shared by default.** A session is reachable from the other PC only after a human
  shares it, and the other PC can use it only after a human binds to it.
- **Authority comes from the connection and recorded grants**, never from identifiers inside a
  message. The local named pipe is restricted to the current Windows user.
- **Delivery is durable.** Messages are recorded before sending, acknowledged by the receiving
  bridge, and resumed after reconnecting. A stale link fails visibly within 30 seconds instead of
  hanging.
- Forgetting a machine or stopping a share revokes everything that depended on it immediately.

The rules and their rationale are in [`docs/bridge.md`](docs/bridge.md).

## Requirements

- Windows 10/11, 64-bit, on both PCs.
- The GitHub Copilot desktop app, and Node.js (used by Copilot to run the extension).
- Both PCs on the same network and subnet: TCP **47611** reachable, multicast
  **239.7.61.12:47612** allowed. Guest networks, VPNs, and Wi-Fi client isolation block discovery.
- Windows Firewall must allow `CopilotSatelite.exe` on private networks; accept the prompt the
  first time the tray listens.

## Limitations

- The remote model mode is experimental. Image attachments are supported (up to 10 MiB); file,
  directory, and selection attachments are rejected.
- The reply is returned when the remote task finishes; there are no progress chunks during long
  tasks yet.
- The MSI is unsigned, so Windows reports an unknown publisher.
- Pairing two PCs is the only topology; there is no relay across networks.

## Building from source

Targets .NET 10 on Windows.

```powershell
dotnet build -c Debug
dotnet test -c Debug
cd src\extension; node --test
```

Build the installer (downloads WiX 3.14 on first use into the ignored `tools\wix\wix`):

```powershell
dotnet script tools\Publish.csx
```

This writes `artifacts\CopilotSateliteInstaller_v<version>.msi`. The version is `VersionPrefix`
in `Directory.Build.props`; increase it for every release so Windows Installer treats the MSI as
an upgrade, then tag `v<version>` and attach the MSI to a GitHub release.

## Layout

| Path | Contents |
| --- | --- |
| `src/CopilotSatelite.Core` | The bridge: protocol, grants, store, local endpoint, peer transport, discovery, and pairing |
| `src/CopilotSatelite.Tray` | The tray application that hosts the bridge |
| `src/extension` | The Copilot session extension, bundled with the application |
| `tests/CopilotSatelite.Core.Tests` | Tests, including end-to-end runs over a real TLS connection |
| `installer/` | WiX source for the per-user MSI |
| `tools/` | Build, packaging, and WiX bootstrap scripts |
| `spike/` | The original two-PC feasibility harness, kept for reference and frozen |
| `docs/` | Bridge rules and installation guide |

## Project status

| Milestone | State |
| --- | --- |
| Feasibility on two machines | Done |
| Durable, authenticated bridge with pinned mutual TLS | Done |
| Session extension with reconnection | Done |
| Discovery, pairing, and tray management | Done |
| Per-user MSI install, upgrade, repair, and removal | Done |
| Sharing and binding with human confirmation | Done |
| Remote model mode (prompts routed to the shared session) | Experimental |

The tests run over loopback. Real LAN transport, one-way packet loss, and multicast between two
machines are verified manually on two PCs, not by the automated suite.
