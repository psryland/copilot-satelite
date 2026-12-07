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
    subgraph Laptop["Your PC (controlling session)"]
        S1["Copilot session<br/>model: satelite/remote"] -- named pipe --> T1["Satelite tray"]
    end
    subgraph Desktop["Other PC (controlled session)"]
        T2["Satelite tray"] -- named pipe --> S2["Copilot session<br/>does the actual work"]
    end
    T1 <-- "mutual TLS, direct TCP 47611 on one network" --> T2
    T1 <-. "the same mutual TLS, through your own relay (wss 443) across networks" .-> T2
```

The PCs talk directly when one can reach the other on TCP 47611. When they are on different
networks they can meet through a small relay that **you host in your own Azure subscription**.
Satelite has no built-in or shared relay: without one you set up, PCs on different networks cannot
connect. Your relay accepts only PCs holding a token you granted, and it only copies bytes between
the two PCs: they run the same pinned mutual TLS through it, so it sees only ciphertext and cannot
read the traffic or pose as either PC. See [`docs/relay-hosting.md`](docs/relay-hosting.md).

## Quick start

1. **Install on both PCs.** Download `CopilotSateliteInstaller_v<version>.msi` from the
   [latest release](https://github.com/psryland/copilot-satelite/releases/latest) and run it. It
   installs per-user and needs no administrator rights or .NET installation.
2. **Start the tray app on both PCs**, then start (or restart) the Copilot sessions you want to
   use. Sessions connect to the tray only when they start.
3. **Pair the PCs once.** On both PCs right-click the tray icon and choose **Add a machine…**.
   Each window shows a session code such as `K7PM-2XQA`. On the other PC, type that code and the
   first PC's name (for example `DESKTOP-ABC123`), then choose **Pair PCs**. Both PCs then show a
   six-digit number; confirm only if the numbers match. On different networks, set up your relay
   first (tray menu **Relay settings…**) and leave the name empty to pair through it.
4. **Allow control on the PC that does the work.** Tray menu **Let {machine} control a
   session…**, or ask that session to run `satelite_allow_control`.
5. **Take control from your PC.** Tray menu **Control a session on {machine}…**, or in a session
   ask Copilot to run `satelite_controllable` and then `satelite_take_control`. Confirm when
   asked. The controlling session is renamed `[OTHER-PC] - Session title` so you can see what it
   controls and where.
6. **Type prompts as normal.** While in control, the session uses the `satelite/remote` model, so
   each prompt runs on the other PC and the reply appears here. A tool-restricted **Satelite
   proxy** agent keeps local coding context out of forwarding requests. Your previous agent, model
   settings and session name are restored when control ends.

Steps 4 and 5 can be replaced by one: tray menu **Start a session on {machine}…** (or **…another
machine…** with several paired PCs), pick the machine, one of its Copilot repositories and a model,
and choose **Create**. Satelite starts a new session on that
repository there, starts a new chat here, and gives the chat control of it. Each PC needs at least
one desktop-app Copilot session already open, which Satelite uses to create the new one. Background
runs, including workflow monitors that the app lists as chats, do not register with the tray or
create sessions on its behalf. Deleted or archived sessions lose their offers and bindings after
a successful app-inventory check. Stopped sessions retain them; if no interactive session is
running, the check waits until one starts. A PC can pair with and
control sessions on several machines at once. To finish, choose the controlling session's row in
the tray menu and then **End session**, which archives it on both PCs.

There is also a `copilot-satelite` Copilot skill in
[psryland/copilot-skills](https://github.com/psryland/copilot-skills) that performs the install,
firewall, start-up, and diagnostic steps for you and walks you through pairing.

Full instructions, upgrade notes, and troubleshooting: [`docs/installing.md`](docs/installing.md).

## Session tools

The extension adds these tools to Copilot desktop-app sessions on a machine running the tray:

| Tool | Purpose |
| --- | --- |
| `satelite_status` | Show the peer connection and whether this session controls or is controlled. Sends nothing. |
| `satelite_allow_control` | Let a session on the paired PC control this session. Asks you to confirm. |
| `satelite_controllable` | List sessions on the paired PC that this PC may control. |
| `satelite_take_control` | Make this session control one of them. Asks you to confirm. |
| `satelite_send` | Send an explicit task to the controlled session. |

A session is either **controlled** (receives work from the other PC) or **controlling** (sends
work to the other PC), never both. Internally and in the protocol these roles are called the
**worker** and the **proxy**, an allowed session is a **share** or **offer**, and taking control
creates a **binding**. Questions the controlled session asks a human can be answered from either
PC; the model can never answer them on a human's behalf.

## Security model

- **Pairing** uses a session code to meet, directly on one network or through your relay, then a
  six-digit comparison derived from both certificates. A machine in the middle, including the relay, cannot make the two numbers
  match. Each PC pins the other's certificate fingerprint; afterwards all traffic is mutual TLS. The
  session code only routes the two connections; it is not a secret and grants nothing.
- **All traffic is end-to-end encrypted.** Direct and relayed links run the same pinned mutual TLS
  between the two PCs. The relay never holds a key. Each pair's relay address is derived from
  secrets exchanged inside that TLS, so knowing a session code does not let anyone join the pair
  later.
- **The relay is private and optional.** There is no default relay. Yours refuses every request
  except its health check unless it carries a bearer token you granted to that PC; tokens can be
  revoked one PC at a time, and each PC stores its token encrypted for the Windows user (DPAPI).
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
- On one network: TCP **47611** (links) and **47612** (pairing, only while an Add a machine window
  is open) reachable between the PCs, and Windows Firewall allowing `CopilotSatelite.exe` on
  private networks (accept the prompt the first time the tray listens).
- On different networks: your own relay, and outbound HTTPS (port 443) to it.

## Limitations

- The remote model mode is experimental. Image attachments are supported (up to 10 MiB); file,
  directory, and selection attachments are rejected.
- The reply is returned when the remote task finishes; there are no progress chunks during long
  tasks yet.
- Pairing two PCs is the only topology.
- The relay is a single small instance that scales to zero when unused, so the first relayed
  connection after a quiet period can take a few seconds while it starts. It costs money while it
  runs, including while it refuses requests; see the cost section of
  [`docs/relay-hosting.md`](docs/relay-hosting.md).

## Building from source

Targets .NET 10 on Windows.

```powershell
dotnet build -c Debug
dotnet test -c Debug
cd src\extension; node --test
```

The proxy context integration test also needs `SATELITE_TEST_SDK` set to an installed SDK's
`index.js` and `SATELITE_TEST_CLI` set to its matching CLI entry point. It uses a loopback provider,
does not call a real model, and is skipped when those paths are not supplied.

Build the installer (downloads WiX 3.14 on first use into the ignored `tools\wix\wix`):

```powershell
dotnet script tools\Publish.csx
```

This writes `artifacts\CopilotSateliteInstaller_v<version>.msi`. The application and the MSI are
signed as Rylogic Limited with Azure Artifact Signing (settings in `tools\signing.json`), which needs
the [Sign CLI](https://www.nuget.org/packages/sign) and an `az login` allowed to use that signing
account. Without that access, build with `dotnet script tools\Publish.csx -- --unsigned`. The version is `VersionPrefix`
in `Directory.Build.props`; increase it for every release so Windows Installer treats the MSI as
an upgrade, then tag `v<version>` and attach the MSI to a GitHub release.

## Layout

| Path | Contents |
| --- | --- |
| `src/CopilotSatelite.Core` | The bridge: protocol, grants, store, local endpoint, peer transport, relay client, and pairing |
| `src/CopilotSatelite.Tray` | The tray application that hosts the bridge |
| `src/CopilotSatelite.Relay` | The relay server (ASP.NET Core) that joins two WebSockets with the same pipe key |
| `infra/` | Azure Container App deployment for your relay (`main.bicep`, `deploy.ps1`) and its access list (`relay-access.ps1`) |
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
| Private, self-hosted cross-network relay with end-to-end TLS | Done |
| Per-user MSI install, upgrade, repair, and removal | Done |
| Sharing and binding with human confirmation | Done |
| Remote model mode (prompts routed to the shared session) | Experimental |

The tests run over loopback, including against a local instance of the relay. Real LAN transport,
one-way packet loss, and the hosted relay between two machines are verified manually on two PCs,
not by the automated suite.

## Hosting the relay

You need a relay only for PCs on different networks. Deploy it into your own Azure subscription
with `infra/deploy.ps1`, grant each PC a token with `infra/relay-access.ps1 -Grant <name>`, and
enter the URL and token in each PC's tray menu under **Relay settings…**. A new relay refuses
everyone until you grant a token. Revoke a PC with `-Revoke <name>`. Full steps, the access model,
and the Azure costs you remain exposed to are in [`docs/relay-hosting.md`](docs/relay-hosting.md).

