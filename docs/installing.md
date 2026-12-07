# Installing Copilot Satelite

Copilot Satelite uses a standard Windows Installer package. It installs for the current Windows
account, needs no administrator access, and includes both the self-contained tray application and
the matching Copilot session extension.

Install the same MSI on **both** machines. Neither machine is permanently the server.

## Building the installer

From the repository root:

```powershell
dotnet script tools\Publish.csx
```

The first build downloads WiX 3.14 into the ignored `tools\wix\wix` directory. The distributable
is written to:

```text
artifacts\CopilotSateliteInstaller_v<version>.msi
```

The MSI contains a self-contained .NET application, so the destination PC does not need .NET or
WiX installed.

## Installing

1. Quit Copilot Satelite from the notification area if an older copy is running.
2. Run the MSI.
3. Review the feature choices. The application and Copilot extension are required; **Start
   Copilot Satelite when I sign in** is optional.
4. Complete the wizard and optionally launch Satelite from the final page.

The application is installed in:

```text
%LOCALAPPDATA%\Programs\CopilotSatelite
```

The extension is installed in:

```text
%USERPROFILE%\.copilot\extensions\copilot-satelite
```

The extension includes the experimental Satelite model provider. It registers the provider with
each Copilot session at runtime, so there is no separate model-provider configuration to install
or maintain.

Copilot sessions load extensions only when they start. Start a new session after installing or
updating Satelite.

### Migrating from the pre-MSI build

Version 0.5 used a custom installer and is not registered with Windows Installer. Remove it once
before installing the 0.6 MSI. Its uninstaller must run from a temporary copy because Windows
cannot delete the installed executable while that same executable is running:

```powershell
$installed = "$env:LOCALAPPDATA\Programs\CopilotSatelite\CopilotSatelite.exe"
$uninstaller = "$env:TEMP\CopilotSatelite-uninstall.exe"
Copy-Item $installed $uninstaller
& $uninstaller --uninstall
Remove-Item $uninstaller
```

Choose to keep the machine identity and paired machines. The MSI does not remove or migrate the
legacy installation automatically.

## Updating

Run an MSI with a higher three-part version. Windows Installer replaces the installed application
and extension while preserving data under `%LOCALAPPDATA%\CopilotSatelite`, including this
machine's identity and paired machines.

The release version is `VersionPrefix` in `Directory.Build.props`. MSI compares its first three
numeric parts, so increment that value for every published build.

## Repairing or removing

Use **Settings > Apps > Installed apps > Copilot Satelite**. Windows Installer owns repair and
uninstall, including removal of the application, start-menu shortcut, optional startup value, and
the files it placed in the Copilot extension directory.

The machine identity, paired machines, and message history under
`%LOCALAPPDATA%\CopilotSatelite` are user data and are deliberately retained. Delete that folder
separately only when you intend to require pairing again.

## Code signing

Released builds sign both `CopilotSatelite.exe` and the MSI as **Rylogic Limited** using Azure
Artifact Signing, with a timestamp, so Windows shows a verified publisher. Check a download with:

```powershell
Get-AuthenticodeSignature .\CopilotSateliteInstaller_v<version>.msi
```

`tools\Publish.csx` signs by default and fails if it cannot. Signing needs the Sign CLI
(`dotnet tool install -g sign --prerelease`) and an Azure CLI login that is allowed to sign with the
account in `tools\signing.json`. Set `SIGN_AZURE_CONFIG_DIR` to use a separate Azure CLI profile.
Forks and local builds without that access pass `-- --unsigned`; Windows then reports an unknown
publisher.

## Pairing two machines

Pairing is done once, by a person at each machine, or one person moving between them.

1. On both machines right-click the tray icon and choose **Add a machine…**. Each window shows a
   session code such as `K7PM-2XQA`.
2. In the other machine's window, type that code. Case, spaces and dashes do not matter.
3. On one network, also type the first machine's name (as shown in its tray menu, for example
   `DESKTOP-ABC123`) or its IP address. On different networks, leave the name empty; both machines
   must have your relay set in **Relay settings…** first (see below).
4. Choose **Pair PCs**. Both machines show a six-digit number. Choose **Yes** on each only if the
   numbers match.

On one network the machines meet directly: the window that shows the code listens on TCP port
**47612** only while it is open. Across networks they meet through your relay. Either way the code
only says which two connections belong together; the six-digit numbers are what prove each machine
is talking to the other and not to something in between.

## Using a relay across networks

Satelite has no built-in relay. To connect machines on different networks, deploy your own into
your Azure subscription and grant each machine a token; see [relay-hosting.md](relay-hosting.md).
Then, on each machine, right-click the tray icon, choose **Relay settings…**, and enter the relay
URL (`wss://…/`) and that machine's token. The token is stored encrypted for your Windows user
(DPAPI) in `%LOCALAPPDATA%\CopilotSatelite\relay.json`. To stop using a relay, clear the URL.

If the relay refuses a machine's token, the tray says so and stops asking the relay for ten minutes
or until the relay settings change. It never falls back to any other relay.

Pairing again with a machine that was paired by an earlier version is required after upgrading to
0.7, because the older pairing records do not contain a relay address.

## Letting another machine control a session

A Copilot desktop-app session connects to the application by itself, as soon as it starts, provided
the application was already running. Headless background runs and workflow chats do not connect to the tray and cannot
be chosen to create new sessions. There is nothing to register: any desktop-app session started since
the application did can be controlled once you allow it. If the tray shows **No Copilot sessions
connected**, click it for help: start a new Copilot session, or reopen an existing one, while the
application is running.

Once both machines are paired, right-click the tray icon and choose **Let {machine} control a
session…**. Pick a connected session and the machine. The other machine sees the current Copilot
session title; later title changes are reflected automatically. The tray then lists it as
`{title} ({machine})` with a grey arrow while it is only allowed, and a green arrow while a session
there is in control. A session on this machine that controls a session elsewhere is listed as
`{remote title} ({machine})` with an orange arrow; clicking it stops that control.

The session itself can do the same thing with `satelite_allow_control`. It asks you to confirm
before allowing control; the tray then keeps the label aligned with the current session title.

Sessions are listed by the identifiers their runtime gave them, which are not meaningful. With
one session connected there is nothing to choose between; with several, the identifier is the
only thing that tells them apart.

In the existing Copilot session on the other machine, either use the tray's **Control a session on
{machine}…**, or the steps below. Until a session has been offered, that row reads **No sessions
offered by another PC**; click it to see what to do on the other PC.

1. Use `satelite_controllable` to list the sessions this machine may control.
2. Use `satelite_take_control` with the displayed `share_id`. Confirm the session label when
   Copilot asks.
3. Type an ordinary text prompt. Taking control selects the **Satelite proxy** agent and
   `satelite/remote` model and renames the session `[OTHER-PC] - Session title`, so the prompt
   runs in the controlled session and its reply appears as the local assistant response.
4. Use `satelite_send` when explicit task submission is preferable, or `satelite_status` to inspect
   the connection without sending anything.

Taking control does not start another reasoning process or a new session. It connects the two
Copilot sessions that are already open. The controlling session is a facade while control is
active: the controlled session receives each ordinary text prompt, performs its reasoning and tool
work on the remote machine, and returns the final reply through the local model-provider request.
The proxy agent does not expose local coding tools or use the local coding agent's prompt, so their
context cost cannot prevent a prompt from reaching the remote session. The session's normal tool
configuration is unchanged. The agent, exact model settings and session name that were in use
before taking control are restored when it fails or ends. A local tray restart preserves control
and proxy mode while the extension keeps attempting to reconnect in the background. Restarting
Copilot also preserves it: the session reconnects as itself, returns to control mode, and still
restores the selections from before control when it ends.

The tray checks the app's session inventory while there are standing offers or bindings. Deleting
or archiving a controlled session withdraws its offer and ends its binding; the connected controller
restores its local selections. Stopping a session runtime, losing a connection, or restarting the
app does not withdraw authority. If no interactive session is available to query the app, the
check waits until one starts; failed or incomplete queries never count as an empty inventory.

This provider mode is experimental. Ordinary prompts may include image blobs totalling at most
10 MiB of decoded image data; the MIME type and display name are preserved when the worker
session receives them. Local file, directory, and selection attachments remain unsupported and
are rejected rather than silently omitted. Copilot still lists the local facade session rather
than adding the remote session to its global session list. Long-running work, request
cancellation, and auxiliary model calls such as title generation and compaction need more
two-machine testing. The current streaming response begins when the remote task completes, so it
does not yet provide keepalive or progress chunks during a long profiling or UI task.

## Starting a new session on another machine

Instead of allowing and taking control of sessions that already exist, the tray can create both
ends at once. Right-click the tray icon and choose **Start a session on {machine}…** (with several
paired machines, **Start a session on another machine…**). Pick the machine; the window then lists
the repositories configured in Copilot there and the models it offers. Filter, pick a repository,
optionally pick a model (otherwise Copilot's default is used), and choose **Create**. Satelite then:

1. starts a new Copilot session on that repository on the other machine, using the repository's
   existing checkout rather than a new worktree, and allows this machine to control it;
2. starts a new Copilot chat on this machine, which needs no repository;
3. gives the chat control of the new session.

Each step is shown in the window, and a failure is reported there so you can try again. Pairing is
the consent: the other machine does not ask before starting the session. If a later step fails,
the session on the other machine stays open and allowed, and you can take control of it as
described above.

Both machines need at least one Copilot session open, because Satelite creates sessions through
Copilot's own tools in a connected session. The row is unavailable until a machine is paired.
Both machines must run this version or later.

### Ending a session

Each session this PC controls has a row in the tray menu. Its submenu offers **Stop controlling**,
which leaves both sessions open, and **End session**, which archives the session on the other
machine, stops control, and archives the controlling chat here. Archived sessions can be restored
in the Copilot app.

### Several machines

A PC stays connected to every paired machine at once, so it can control sessions on several
machines, and be controlled from several, at the same time. Lists of shared sessions ask every
paired machine. A paired machine that is switched off can delay such a list by up to 30 seconds.

The sending bridge requires the receiving bridge to acknowledge that each prompt was durably
recorded. If a connection appears open but the other PC does not acknowledge within 30 seconds,
the prompt fails visibly and the stale link is replaced instead of leaving the Host session
waiting indefinitely. The worker Copilot session must also admit the prompt within 30 seconds;
after admission, the remote task itself may run for as long as needed.

To stop sharing, click the offer's row in the menu and confirm. Anything the other machine is
doing through it stops immediately. The other session learns that the binding is gone on its next
status, bind, or send operation and may then bind another offer.

Forgetting a machine also stops everything shared with it.

## What the three folders are for

| Folder | Contents | Survives an update | Survives removal |
| --- | --- | --- | --- |
| `%LOCALAPPDATA%\Programs\CopilotSatelite` | The application | Replaced | No |
| `%USERPROFILE%\.copilot\extensions\copilot-satelite` | The session extension Copilot loads | Replaced | No |
| `%LOCALAPPDATA%\CopilotSatelite` | Identity, paired machines, undelivered messages | Untouched | Yes |

The first two are separate because Copilot only looks for extensions in its own folder. User data
is kept apart from both, so Windows Installer never needs to inspect or modify it.

Only this product's MSI components are removed from the extensions folder; other extensions are
left alone.

## Requirements

- Windows, 64-bit. The package is self-contained, so no .NET installation is needed.
- On one network: TCP port **47611** (links) and **47612** (pairing, only while an add-a-machine
  window is open) reachable between the machines.
- On different networks: your own relay, and outbound HTTPS (port 443) to it.
- The Copilot desktop application, for the sessions the bridge connects.
- Node.js, for the session extension. The extension has no third-party dependencies, so there is
  nothing to install for it.

## When something does not work

**Pairing never starts.** Both applications must be running and showing the add-a-machine window,
and the code must be typed into the *other* machine's window. A code is only valid while the window
that shows it is open. On one network, check the name or address typed and that Windows Firewall
allows `CopilotSatelite.exe` on private networks (port 47612). Through a relay, both machines need
outbound HTTPS to it, a granted token in **Relay settings…**, and no proxy that blocks WebSockets.

**"Your relay refused this PC's token."** The token was never granted, was revoked, or was typed
wrongly. Grant the machine again with `relay-access.ps1 -Grant <name>` and enter the new token.

**The six-digit numbers differ.** Something other than the two machines took part, and you should
not continue. Choose **No** and try again with a fresh code.

**Paired, but nothing connects.** On one network each machine dials the other on port 47611, and
one direction getting through is enough; Windows Firewall prompts for permission the first time the application listens — if that
prompt was dismissed, allow `CopilotSatelite.exe` for private networks in **Windows Defender
Firewall > Allow an app**. Across networks the machines meet through your relay, but only while
something is shared, bound, or was asked for in the last two minutes, so an idle pair shows as not
connected. The first relayed connection after a quiet period can take several seconds while the
relay starts.

**Nothing is listening on 47611.** That is correct until at least one machine is paired. An
application that has never paired is not reachable at all.

**An update will not install.** The application is running. Quit it from the notification area
first.

**The install fails with "an unexpected error" (code 2330, argument 448).** A folder on the path
`%USERPROFILE%\.copilot\extensions` is a symbolic link or junction. Windows Installer refuses to
write through links. Make `extensions` a real folder; links for other extensions inside it are fine.

**An update installed but misbehaves.** Uninstall it from **Installed apps**, then install the
previous MSI. Identity and pairing data are retained.

**A session will not connect to the bridge.** The extension talks to the application over a named
pipe belonging to your Windows account, so both must run as the same user. The application must
be running before the session starts.

**Copilot does not seem to have the extension at all.** It is installed into
`%USERPROFILE%\.copilot\extensions\copilot-satelite`, and Copilot only looks there when a session
starts — a session already running when you installed will not pick it up. Start a new session.
If the folder is empty, repair the installation from **Installed apps**.
