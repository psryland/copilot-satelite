# Hosting your own relay

Machines on one network connect directly and need no relay. To connect machines on **different
networks**, you deploy a relay into your own Azure subscription and authorize your own machines to
use it. Satelite has no built-in, default or shared relay, and it never falls back to one: until you
set a relay on a machine, that machine only connects on its own network.

The relay is a small ASP.NET Core service, run as an Azure Container App, that joins two
WebSockets and copies bytes between them. The machines run pinned mutual TLS end to end through it,
so the relay sees only ciphertext and cannot read the traffic or pose as either machine. See
[bridge.md](bridge.md#the-relay) for the design.

## Access control

The relay is private. Every request except `GET /healthz` must carry
`Authorization: Bearer <token>`, and the relay accepts the token only if its SHA-256 hash is in the
relay's client list. Without a granted token, a request gets `401 Unauthorized` before anything
else happens: it cannot wait at a pipe, find out whether anyone is waiting, or have anything
carried. A relay with an empty client list refuses everyone, and that is how a new relay starts.

- Each machine gets **its own token**, under a name you choose, so you can revoke one machine
  without touching the others.
- The relay stores **only the hashes** of tokens, in a Container App secret, so reading the
  configuration does not let anyone connect.
- Tokens are 256-bit random values. They are shown **once**, when granted, and cannot be recovered
  later; grant the name again to issue a new one.
- On each machine the token is stored in `%LOCALAPPDATA%\CopilotSatelite\relay.json`, encrypted
  for the current Windows user with DPAPI. The tray never shows it again.
- A machine only uses `wss://` relay URLs (plain `ws://` is allowed only for `localhost`, for
  testing), so the token is never sent unencrypted.
- Each authorized client may hold at most 16 connections at once, so one leaked token cannot fill
  the relay.

A relay token only lets a machine use the relay. It does not let anyone reach your machines or read
their traffic: that still requires pairing, which is confirmed by a person at each machine.

## Deploying

Prerequisites: the [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli), logged in
with `az login`, and an Azure subscription you are allowed to create resources in.

```powershell
git clone https://github.com/psryland/copilot-satelite
cd copilot-satelite
./infra/deploy.ps1 -Subscription '<your subscription name or id>'
```

Optional parameters are `-ResourceGroup` (default `rg-copilot-satelite`), `-Location` (default
`australiaeast`), `-NamePrefix` (default `satelite`) and `-RelayTag` (default `latest`).

The script creates a resource group containing a Log Analytics workspace, a Container Apps
environment and the relay Container App, and prints the relay URL, for example
`wss://satelite-relay.<random>.<region>.azurecontainerapps.io/`. It uses the public image
`ghcr.io/psryland/copilot-satelite-relay`, pinned by digest. The image contains no credentials;
your client list exists only in your deployment. To use an image you built yourself, change
`$relay_repository` in `deploy.ps1`, or build from `src/CopilotSatelite.Relay/Dockerfile`.

Running `deploy.ps1` again updates the deployment and keeps your existing client list. It also
re-enables ingress if you disabled it.

The relay can run anywhere that runs a container, if you put HTTPS in front of it. It listens on
port 8080 and reads its client list from the `RELAY_CLIENTS` environment variable: a JSON object
mapping each client name to the lowercase hex SHA-256 of its token, for example
`{"laptop":"9f86d0…"}`. A missing or empty value refuses everyone; a malformed value stops the
relay from starting.

## Granting a machine

```powershell
./infra/relay-access.ps1 -Subscription '<subscription>' -Grant laptop
```

This prints the relay URL and a new token. On that machine, right-click the Satelite tray icon,
choose **Relay settings…**, and enter both. Do this for each machine, with a different name each
time. Send the token to the machine over a channel you trust, or grant it while sitting at that
machine; anyone holding it can use your relay.

To see who is authorized:

```powershell
./infra/relay-access.ps1 -Subscription '<subscription>' -List
```

Granting and revoking restart the relay. The script waits until the previous replica has stopped,
usually one to two minutes, so the change is in force when it finishes. Connections open at that
moment drop; machines that are still authorized reconnect by themselves.

## Revoking access

- **One machine** (lost, retired, or its token leaked):

  ```powershell
  ./infra/relay-access.ps1 -Subscription '<subscription>' -Revoke laptop
  ```

  Its token is refused once the script finishes. If the machine itself is no longer trusted, also
  choose **Forget** for it in the tray menu of the machines it was paired with; relay access and
  pairing are separate.
- **Replace a token**: run `-Grant` with the same name again. The old token stops working.
- **Everyone, immediately**: turn off the relay's public endpoint. Nothing reaches it until you
  turn it back on, or run `deploy.ps1` again.

  ```powershell
  az containerapp ingress disable --name satelite-relay --resource-group rg-copilot-satelite --subscription '<subscription>'
  az containerapp ingress enable --name satelite-relay --resource-group rg-copilot-satelite --subscription '<subscription>' --type external --target-port 8080 --transport auto
  ```

- **Permanently**: delete the resource group. This also stops all charges.

  ```powershell
  az group delete --name rg-copilot-satelite --subscription '<subscription>'
  ```

## What it costs, and what authentication does not prevent

Authentication decides who can **use** the relay. It does not decide who can **reach** it. The URL
is a public Azure endpoint, and anyone who finds it can send requests. Refused requests are cheap,
but they are not free, and **authentication does not mean zero charges**.

- **Compute.** The relay scales to zero and uses no compute while nobody sends it requests. Any
  request, including one that is refused with 401, can start a replica or keep one running.
  Under a continuous stream of requests the single replica (0.25 vCPU, 0.5 GiB) would run all
  month. At the consumption list prices at the time of writing, after the monthly free grant,
  that is roughly USD 15 a month; check the
  [Azure Container Apps pricing](https://azure.microsoft.com/pricing/details/container-apps/) for
  your region. The relay never runs more than one replica, so compute cannot grow beyond this.
- **Requests.** The first 2 million requests a month in a subscription are free, then about
  USD 0.40 per million. Refused requests count. This charge is **not capped**: a sustained flood of
  requests is billed in proportion to its size.
- **Logs.** The relay writes only warnings and start-up information, not a line per request, but
  the Container Apps platform also writes system logs to Log Analytics, which is billed per GB
  ingested beyond its free allowance.
- **Data transfer.** Refusals are tiny. Relayed traffic between your machines counts towards
  outbound data transfer, which is free up to a monthly allowance and billed after it.

Ways to limit the exposure:

- Create a **budget with an alert** on the resource group in Azure Cost Management, so unexpected
  usage is reported to you quickly. A budget alerts; it does not stop charges.
- **Disable ingress** while you are not using the relay (see above), or delete the resource group
  when you no longer need it.
- If your machines have stable public IP addresses, Container Apps
  [IP restrictions](https://learn.microsoft.com/azure/container-apps/ip-restrictions) can reject
  other addresses at the ingress before they reach the relay. This reduces load on the relay but
  does not guarantee that rejected requests are free.
- Keep tokens private and revoke any that may have leaked; a leaked token lets its holder use your
  relay's capacity, though never read your traffic.
