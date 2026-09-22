# Installing Copilot Satelite

Copilot Satelite installs into your own user profile. There is nothing to elevate, nothing is
shared with other accounts on the machine, and nothing is written outside two folders and one
registry value. The single setup executable contains the complete application and session
extension, so there are no adjacent files to unpack or keep together.

Install it on **both** machines. They are identical; neither is a server.

## Installing

1. Build the setup executable, or take one that was built earlier:

   ```powershell
   dotnet script tools/Publish.csx
   ```

   This writes `artifacts/CopilotSatelite-Setup.exe`. It is self-contained, so .NET does not need
   to be installed on the machine that runs it.

2. Run:

   ```powershell
   .\CopilotSatelite-Setup.exe
   ```

3. Answer the two questions: whether to install, and whether to start at sign-in.

Setup extracts its embedded payload to a unique temporary directory, runs the existing installer,
waits for it to finish, and removes the temporary files. The application is copied to
`%LOCALAPPDATA%\Programs\CopilotSatelite`.

### Windows will warn you

This build is not signed. The first time you run it, Windows SmartScreen says the publisher is
unknown and offers only a **Don't run** button; **More info** reveals **Run anyway**. That
warning is accurate — nothing about this application proves who built it. Signing it needs a
code-signing certificate, which is a purchase, not a code change.

## Starting it at sign-in

Choosing yes during installation adds one value named `CopilotSatelite` under
`HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run`. Removing the application
removes that value. You can also turn it off yourself in **Settings → Apps → Startup**, which the
application will not fight with.

An update keeps whatever you chose; it does not ask again and does not turn itself on.

## Updating

Run a newer `CopilotSatelite-Setup.exe`. It replaces the installed files and keeps the version it
replaced, so an update that turns out not to work can be undone:

```powershell
%LOCALAPPDATA%\Programs\CopilotSatelite\CopilotSatelite.exe --rollback
```

Only the immediately previous version is kept — one step back, not a history.

This machine's identity and the machines it has paired with live in a separate folder,
`%LOCALAPPDATA%\CopilotSatelite`, which an update never touches. Pairing survives updates.

## Removing it

```powershell
%LOCALAPPDATA%\Programs\CopilotSatelite\CopilotSatelite.exe --uninstall
```

Quit the application from the notification area first; Windows will not let a running program
delete itself, and you will be told so rather than left with a half-removed installation.

Removal takes away exactly the files the installation recorded writing, then the startup value.
Anything else you put in the folder is left alone.

You are asked separately whether to remove this machine's identity and its paired machines. The
default is to keep them, so a later installation carries on where this one left off. Choosing to
remove them means every machine must be paired again, and the other machines will refuse this one
until you forget it there too.

## Sharing a session

A Copilot session connects to the application by itself, as soon as it starts, provided the
application was already running. There is nothing to register: any session started since the
application did is available to share.

Once both machines are paired, right-click the tray icon and choose **Share a session…**. Pick a
connected session, pick the machine, and give it a name — the name is what you will see on the
other machine, so make it one you will recognise.

The session itself can do the same thing with `satelite_share`. It asks you to confirm the paired
machine and label before creating the offer.

Sessions are listed by the identifiers their runtime gave them, which are not meaningful. With
one session connected there is nothing to choose between; with several, the identifier is the
only thing that tells them apart.

In the existing Copilot session on the other machine:

1. Use `satelite_offers` to list the live offers that machine is allowed to see.
2. Use `satelite_bind` with the displayed `share_id`. Confirm the session label when Copilot asks.
3. Use `satelite_send` to send a task. Later calls send follow-ups through the same binding.
4. Use `satelite_status` to inspect the connection without sending anything.

Binding does not start a replacement agent or a new session. It connects the two Copilot sessions
that are already open. The owning session receives the task in the background and its replies,
progress and questions return to the sending session.

To stop sharing, click the offer's row in the menu and confirm. Anything the other machine is
doing through it stops immediately. The other session learns that the binding is gone on its next
status, bind, or send operation and may then bind another offer.

Forgetting a machine also stops everything shared with it.

## What the three folders are for

| Folder | Contents | Survives an update | Survives removal |
| --- | --- | --- | --- |
| `%LOCALAPPDATA%\Programs\CopilotSatelite` | The application, and the copy of the extension it installs from | Replaced | No |
| `%USERPROFILE%\.copilot\extensions\copilot-satelite` | The session extension Copilot loads | Replaced | No |
| `%LOCALAPPDATA%\CopilotSatelite` | Identity, paired machines, undelivered messages | Untouched | Only if you ask |

The first two are separate because Copilot only looks for extensions in its own folder, so a copy
has to go there; installing puts it there for you, and removing takes it away again. Your state is
kept apart from both, so replacing the application can never pick through it.

Only the files the installation put in the extensions folder are removed, so anything else you
keep there is left alone.

## Requirements

- Windows, 64-bit. The package is self-contained, so no .NET installation is needed.
- Both machines on the same network, able to reach each other on TCP port **47611** and to see
  each other's multicast on **239.7.61.12:47612**.
- The Copilot desktop application, for the sessions the bridge connects.
- Node.js, for the session extension. The extension has no third-party dependencies, so there is
  nothing to install for it.

## When something does not work

**The other machine never appears when adding one.** Discovery is multicast, which many networks
drop between wireless clients and does not cross subnets at all. Check both machines are on the
same network — a guest network, a VPN, or "client isolation" on a wireless access point will each
prevent it. Both applications must be running and showing the add-a-machine window.

**They find each other but will not pair.** The two machines must show the same words. If they do
not, something answered that should not have, and you should not continue.

**Paired, but nothing connects.** Only the machine with the lower identifier dials; the other
waits. If the waiting machine cannot be reached on port 47611 the pair never meets. Windows
Firewall prompts for permission the first time the application listens — if that prompt was
dismissed, allow `CopilotSatelite.exe` for private networks in **Windows Defender Firewall →
Allow an app**.

**Nothing is listening on 47611.** That is correct until at least one machine is paired. An
application that has never paired is not reachable at all.

**An update will not install.** The application is running. Quit it from the notification area
first.

**An update installed but misbehaves.** Use `--rollback`.

**A session will not connect to the bridge.** The extension talks to the application over a named
pipe belonging to your Windows account, so both must run as the same user. The application must
be running before the session starts.

**Copilot does not seem to have the extension at all.** It is installed into
`%USERPROFILE%\.copilot\extensions\copilot-satelite`, and Copilot only looks there when a session
starts — a session already running when you installed will not pick it up. Start a new session.
If the folder is empty, the installation did not complete; install again.
