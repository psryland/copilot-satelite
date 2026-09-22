# M1: existing-session feasibility spike

This is an opt-in, disposable experiment. Nothing installs an extension, changes a firewall rule, registers startup,
starts a Copilot agent, or opens an app session automatically.
Use two explicitly authorized test sessions, not unrelated active work.
If a second PC is unavailable, use the single-PC rehearsal below: it covers the riskiest gates without LAN setup.

## What is implemented

Each PC runs the same foreground C# bridge. Its session extension owns an official MCP client/stdio-server pair.
Only the extension calls its owning session's SDK. The bridges exchange envelopes over pinned mutual TLS.
Task receipt, SDK admission, replies, human requests, and runtime decision acceptance are distinct.
SDK mode/model/permission policy are not replaced.

The spike deliberately uses one activated session per bridge and a user-protected file journal (256 inbox and 256 outbox records).
Local control uses loopback HTTPS with the device's own client certificate rather than the planned production named pipe.
The peer certificate cannot access those local endpoints, even in a same-PC experiment.
Multiple sessions, automatic pairing/discovery, SQLite, WPF, and installation belong to later milestones.

## Build and local checks

Requirements: Windows, .NET 10 SDK, Node 18 or newer, npm. Copilot supplies its own extension SDK when it loads the extension.
The official MCP SDK is pinned to 1.29.0, whose dependency tree supports the laptop's existing Node 18;
1.30.0 introduces a Node-20-only transitive server dependency. No global Node installation changes are needed.

Run from the repository root:

```powershell
dotnet build .\spike\CopilotSatelite.Spike\CopilotSatelite.Spike.csproj -c Debug
Push-Location .\spike\extension
npm ci
npm run check
npm test
Pop-Location
```

The integration test starts two real bridge processes on **loopback only**, creates temporary user-only identities under `.spike-state`,
exercises the official MCP protocol, and stops its own processes and removes its own test directories.
It covers authentication, peer/local access separation, durable transport retry, lost SDK acknowledgements, replacement generations,
an exact 256-record capacity, and a failed durable write. The SDK-boundary tests use doubles: they do not run a model or grant any real approval.

## Single-PC rehearsal (no second machine)

Run this when a second PC is unavailable. It uses two authorized disposable sessions on one PC, each owning its own bridge,
and exercises every gate except genuine LAN transport and cross-machine faults. It is a partial gate, not a substitute for the two-PC run.

Both bridges listen on the default `127.0.0.1`, so no inbound firewall exception is involved.
Each state directory holds a separate key, so the two bridges are genuinely distinct peers rather than one device trusting itself.
Compare the two printed fingerprints directly in your own console: there is no untrusted channel to defend against here,
which is exactly why this variant cannot validate the real pairing ceremony.

```powershell
$bridge = ".\spike\CopilotSatelite.Spike\bin\Debug\net10.0-windows\CopilotSatelite.Spike.dll"
dotnet $bridge init .\.spike-state\rehearsal-proxy rehearsal-proxy 43171
dotnet $bridge init .\.spike-state\rehearsal-worker rehearsal-worker 43172

# Pair each with the other PRINTED fingerprint, not with its own
dotnet $bridge pair .\.spike-state\rehearsal-proxy https://127.0.0.1:43172 WORKER-FINGERPRINT
dotnet $bridge pair .\.spike-state\rehearsal-worker https://127.0.0.1:43171 PROXY-FINGERPRINT
```

Run each `dotnet $bridge run <state-dir>` in its own dedicated terminal, then install the extension into the two sessions exactly as
described under "Load the extension only into the chosen sessions", using `role: "proxy"` with the proxy state directory and
`role: "worker"` with the worker state directory. Each session must point at its **own** state directory and its own SDK session ID.

| Probe | Rehearsal coverage |
|---|---|
| Task/reply/follow-up, busy/idle, local interleaving | Full. Background delivery and origin correlation are app behavior, not transport behavior. |
| Questions/forms, plan/tool approval, concurrent decisions, stale mirror | Full. The two-UI race is between two app sessions, so one PC with two windows is sufficient. |
| Lifecycle | Full for reload/clear/replace/unload; app exit is only testable for both sessions at once. |
| Disconnect/reconnect | Mostly covered. Bridge stop/restart, peer-unreachable, queued redelivery, and generation fencing are all reproducible on loopback; only real network partition and asymmetric loss are not. |
| Pairing and discovery | Not covered. Fingerprint verification over a real untrusted channel and non-loopback TLS remain unproven. |

Record rehearsal results as a separate matrix marked single-PC, and do not mark a two-PC-only row as passing from it.
The riskiest unknowns — background delivery, safe correlation, and authoritative two-UI decisions — are all inside the covered set,
so a rehearsal failure is a genuine no-go signal even though a rehearsal pass is not a full go.

## Two-PC setup

Use the same revision on both PCs. The following are manual experiment steps, not normal product setup.
Choose unused ports; use a private LAN. Do not change firewall/startup settings or close either app without Paul's consent.
Do not put credentials, certificates, keys, extension config, or journal files into Git.

### Create and verify the two identities

On the desktop, from this repository:

```powershell
$bridge = ".\spike\CopilotSatelite.Spike\bin\Debug\net10.0-windows\CopilotSatelite.Spike.dll"
dotnet $bridge init .\.spike-state\desktop desktop 43171 0.0.0.0
```

On the laptop:

```powershell
$bridge = ".\spike\CopilotSatelite.Spike\bin\Debug\net10.0-windows\CopilotSatelite.Spike.dll"
dotnet $bridge init .\.spike-state\laptop laptop 43171 0.0.0.0
```

`init` refuses an existing directory and creates a current-Windows-user-only directory.
Private keys remain there. Certificates expire after 30 days. No certificate is added to the machine's trusted-root store.
The Windows TLS implementation imports the PEM identity into a user key container for the bridge's lifetime because Schannel rejects ephemeral PEM keys.

Compare the **complete SHA-256 fingerprints** printed on the two PCs using a trusted channel.
On each PC run `pair` with the *other* PC's verified fingerprint and LAN hostname:

```powershell
# Desktop
dotnet $bridge pair .\.spike-state\desktop https://LAPTOP-HOSTNAME:43171 VERIFIED-LAPTOP-FINGERPRINT
# Laptop
dotnet $bridge pair .\.spike-state\laptop https://DESKTOP-HOSTNAME:43171 VERIFIED-DESKTOP-FINGERPRINT
```

Pairing with a different identity requires a fresh disposable state directory; there is no silent trust replacement.
Then run `dotnet $bridge run <that-PC-state-directory>` in a dedicated terminal on each PC.
The process remains attached to that terminal. Stop it with Ctrl+C. An inbound firewall consent may be required for the experiment;
no command in this repository creates a firewall exception.

### Load the extension only into the chosen sessions

In each disposable Copilot session, ask its agent to scaffold `copilot-satelite-spike` at **session scope** using
`extensions_manage` with `operation: "scaffold"` and `location: "session"`. Record the exact generated directory.
Do not install this spike at user or repository scope.

Copy the `.mjs` files, `package.json`, and `package-lock.json` from `spike\extension` to that directory.
Run `npm ci` in the destination directory, and create its `config.json` from `config.example.json`:

```json
{
  "state_directory": "C:\\absolute\\path\\to\\that-PC-state-directory",
  "expected_session_id": "THE-OWNING-SDK-SESSION-ID",
  "role": "proxy",
  "node_executable": "C:\\Program Files\\nodejs\\node.exe"
}
```

Use `proxy` on the desktop and `worker` on the laptop; neither binary has a permanent machine role.
Use `(Get-Command node).Source` for the MCP child executable.
The expected ID is the SDK session ID. In the observed app build this is the **same** value as the app's project-session ID,
so use that first. If it is unknown or a future build diverges, use `discover` as the expected ID and reload: the extension
deliberately fails before connecting to the bridge, and its local failure log identifies its actual owning SDK session.
Do not infer it from a sidebar name or select an arbitrary different session.

Run `extensions_reload`, then inspect the extension with `extensions_manage`.
Treat `inspect` as the only authority on load success: a reload summary has been observed reporting a failed extension as
"ready", while `inspect` correctly showed `Status: failed` with the refusal line.
This uses the installed Copilot SDK resolver; running `node extension.mjs` outside Copilot is not a supported substitute.
Revalidate the SDK declarations and actual app/CLI versions on both machines.

Each session gets three tools:

| Tool | Effect |
|---|---|
| `satelite_spike_status` | Local/peer metadata, delivery states, SDK registration identity, and heartbeat availability. No task payloads. |
| `satelite_spike_activate` | Presents a real human confirmation before activating that exact extension generation. |
| `satelite_spike_send` | On an activated proxy, queues a harmless task or follow-up for the peer's current online generation. Returns a delivery ID, not task success. |

Activate both sessions. Reloading an extension requires activation again and fences the old generation.
The bridge marks a session stale after five seconds without its heartbeat; bridge availability and task completion are not the same thing.

## Required live experiment

Use harmless prompts, for example: send a unique marker and ask the worker to repeat it; then send a follow-up asking it to recall the marker.
Have a different tab selected on **both apps** before delivery. Record whether the true worker session, workspace, and history are preserved.
Never use mouse/keyboard automation or SDK-created replacement agents to make a failing probe appear to pass.

| Probe | Expected evidence |
|---|---|
| Task/reply/follow-up | Correlated root-agent output returns to the proxy while both tested sessions are backgrounded. No echo loop. |
| Busy/idle | `enqueue` preserves normal session behavior; an idle event is not declared task success. |
| Local interleaving | Ordinary local messages and subagent output do not get exported as remote results. |
| Questions/forms | A genuinely pending choice/free-text/form request can be answered from either UI. URL authentication stays local. |
| Plan/tool approval | Native UI remains available; either UI can resolve the same real pending request. The spike supports approve-once/deny for tool permissions, not persistent policy changes. |
| Concurrent decisions | Race conflicting answers. The worker runtime accepts one; the other is rejected as no longer pending. No second execution or broader permission grant. |
| Stale mirror | Resolve natively while the proxy form is open. The decision must be invalidated: no second decision may be emitted and no conflicting answer accepted. Cancelling the proxy form through the pending-elicitation API is the preferred outcome, but it needs a local request ID that is only learnable by observing the event; when that is unavailable the form may remain on screen and must be inert. |
| Disconnect/reconnect | Stop/restart a bridge before receipt, after receipt, during SDK admission, and around decision/reply acknowledgement. Inspect persistent IDs instead of assuming a retry was safe. |
| Lifecycle | With separate consent, reload/clear/replace/unload the test session or exit its app. No old message enters a new context. Missed ephemeral requests are explicitly investigated. |

To elicit questions, ask the worker to use its ordinary question tool, not merely write a question in assistant text.
For plan and tool-permission tests, choose disposable session settings that genuinely present those native requests;
the extension does not change modes or disable existing permission handling.
The mock tests cannot establish which events the app actually emits or whether subscription changes native UI behavior.

Human-request correlation uses known SDK message origins and their root turns/tool calls.
An uncorrelated request stays local and produces a visible warning plus an evidence record. This is an **M1 finding**, not a successful mirror.
Closing a proxy form does not reject a native worker request. Use the worker UI for a request whose mirror was dismissed.
The proxy extension never accepts an agent-generated "approved" tool argument as a human decision.

## Evidence and conservative recovery

Each state directory contains `journal.json`, per-generation `extension-*.json`, and `evidence.jsonl`.
The journals contain task/approval payloads; keep them private. The evidence log contains scoped event/request IDs, not full conversations or reasoning.
SDK/application version notes and a sanitized pass/fail matrix are still required from the actual two-PC run.

- Transport acceptance means durable peer receipt. A claimed message is **never re-claimed automatically**.
- If a bridge dies after a claim, `claimed` can mean the SDK has already admitted it. Investigate it; do not run the task again automatically.
- `admission_unknown` explicitly marks a failed/ambiguous SDK send. Use authoritative session history to decide recovery.
- An MCP submission error includes its attempted ID when receipt might be ambiguous; check status before deliberately sending anything again.
- Reconnection to the same live extension retries its durable fixed-target operations. Extension-process replacement does **not** replay the old
  extension spool or resume ephemeral approvals: old records remain evidence, and fresh activation requires local reconciliation.
- Old-generation inbox entries are invalidated, and new traffic cannot be claimed by the old registration.
- Journal write failure stops the bridge or extension rather than acknowledging unpersisted work.
- Pending/claimed work is not undone by disconnecting. Abort an already running task in its native worker UI; the spike has no session-wide abort tool.

This prototype deliberately does not guess recovery for missed ephemeral native requests, auto-resurrect closed sessions, or replay an old approval
after a reload. Those behaviors must be assessed in the live gate, not inferred from successful local tests.

**Go/no-go:** do not advance to the product if background delivery, safe origin correlation, authoritative two-UI decisions,
stale-control invalidation, or conservative recovery cannot be demonstrated through supported APIs.
Report the missing capability and revisit the design. A notify-only fallback is not the approved outcome.

## Cleanup

Stop only the experiment's bridge terminals, remove only the explicitly installed session-scoped spike extension, then reload that session's extensions.
Do not delete the Copilot session directory or its conversation. Preserve sanitized evidence before removing the two explicitly created state directories.
No startup entries or firewall rules are created by the harness; remove a manually created test exception only if it is known to belong to this experiment.
