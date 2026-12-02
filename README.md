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
    T1 <-- "mutual TLS, direct TCP 47611 on one network" --> T2
    T1 <-. "the same mutual TLS, through the relay (wss 443) across networks" .-> T2
```

The PCs talk directly when one can reach the other on TCP 47611. When they are on different
networks they meet through a small relay hosted in Azure. The relay only copies bytes between the
two PCs: the PCs run the same pinned mutual TLS through it, so it sees only ciphertext and cannot
read the traffic or pose as either PC.

## Quick start

1. **Install on both PCs.** Download `CopilotSateliteInstaller_v<version>.msi` from the
   [latest release](https://github.com/psryland/copilot-satelite/releases/latest) and run it. It
   installs per-user and needs no administrator rights or .NET installation.
2. **Start the tray app on both PCs**, then start (or restart) the Copilot sessions you want to
   use. Sessions connect to the tray only when they start.
3. **Pair the PCs once.** On both PCs right-click the tray icon and choose **Add a machine…**.
   Each window shows a session code such as `K7PM-2XQA`. Type the code shown on one PC into the
   other PC and choose **Pair PCs**. Both PCs then show a six-digit number; confirm only if the
   numbers match. The PCs do not need to be on the same network.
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

- **Pairing** uses a session code to meet through the relay, then a six-digit comparison derived
  from both certificates. A machine in the middle, including the relay, cannot make the two numbers
  match. Each PC pins the other's certificate fingerprint; afterwards all traffic is mutual TLS. The
  session code only routes the two connections; it is not a secret and grants nothing.
- **All traffic is end-to-end encrypted.** Direct and relayed links run the same pinned mutual TLS
  between the two PCs. The relay never holds a key. Each pair's relay address is derived from
  secrets exchanged inside that TLS, so knowing a session code does not let anyone join the pair
  later.
- **The relay is used only on demand**: while a session is shared or bound, or for a short time
  after a request. An idle PC holds no connection to it, and a direct link replaces a relayed one
  whenever both PCs can reach each other.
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
- Outbound HTTPS (port 443) to the relay, for pairing and for PCs on different networks.
- Optional, for a faster direct link on one network: TCP **47611** reachable between the PCs, and
  Windows Firewall allowing `CopilotSatelite.exe` on private networks (accept the prompt the first
  time the tray listens).

## Limitations

- The remote model mode is experimental. Image attachments are supported (up to 10 MiB); file,
  directory, and selection attachments are rejected.
- The reply is returned when the remote task finishes; there are no progress chunks during long
  tasks yet.
- The MSI is unsigned, so Windows reports an unknown publisher.
- Pairing two PCs is the only topology.
- The relay is a single small instance that scales to zero when unused, so the first relayed
  connection after a quiet period can take a few seconds while it starts.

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
| `src/CopilotSatelite.Core` | The bridge: protocol, grants, store, local endpoint, peer transport, relay client, and pairing |
| `src/CopilotSatelite.Tray` | The tray application that hosts the bridge |
| `src/CopilotSatelite.Relay` | The relay server (ASP.NET Core) that joins two WebSockets with the same pipe key |
| `infra/` | Azure Container App deployment for the relay (`main.bicep`, `deploy.ps1`) |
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
| Pairing by session code, and tray management | Done |
| Cross-network relay with end-to-end TLS | Done |
| Per-user MSI install, upgrade, repair, and removal | Done |
| Sharing and binding with human confirmation | Done |
| Remote model mode (prompts routed to the shared session) | Experimental |

The tests run over loopback, including against a local instance of the relay. Real LAN transport,
one-way packet loss, and the hosted relay between two machines are verified manually on two PCs,
not by the automated suite.

## Hosting the relay

The released application uses the relay at `Protocol.Relay` in
`src/CopilotSatelite.Core/Protocol.cs`. To host your own, the
[Relay image](.github/workflows/relay-image.yml) workflow publishes
`ghcr.io/psryland/copilot-satelite-relay` (the package must be public), and
`infra/deploy.ps1 -Subscription <name or id>` deploys it as an Azure Container App and prints the
URL to put in `Protocol.Relay`.
