# The bridge

This describes the rules the two machines follow when they carry work between a pair of Copilot
desktop-app sessions. It covers what the code guarantees, what it deliberately refuses to guess,
and the behaviours that are easy to get wrong when changing it.

The pieces are `Protocol` (what a message is), `GrantBook` (who may send it), `Store` (what
survives a restart), `LocalEndpoint` (how a session on this machine talks to the tray), and
`PeerLink`/`PeerSession` (how the two machines talk to each other).

## Authority

Authority always comes from the connection and from a recorded grant. It never comes from an
identifier inside a message or a tool argument, because either can be supplied by whatever is on
the other end of the pipe.

A session proves it is itself when its connection opens, over the local named pipe, which is
restricted to the current user. The connection then carries that identity, and every envelope it
submits must name it as an endpoint.

Sharing is two-sided and explicit:

1. The machine that owns the work creates a **share** for one of its sessions, naming the peer
   device that may use it.
2. The authenticated peer asks the owning bridge to **bind** one of its own sessions to that
   share. The owning bridge verifies that the share belongs to that peer and creates the
   **binding** — the identity of the conversation.
3. The peer **adopts** that exact binding, recording the authenticated machine that introduced it
   before authorizing anything that arrives under it.

Adoption gives both ends the same authority record while leaving the worker bridge as its only
creator. Re-adopting the same binding is how a reconnect resumes rather than forking the
conversation, so it is idempotent. It refuses to redefine a known binding identity with different
participants or an introducing peer, and it enforces the same exclusivity as binding does: one
worker session has one proxy, or two orchestrators could drive the same session without either
seeing the other.

Direction is part of authorization, not a convention. Work flows proxy to worker; replies, status
and requests for a human flow worker to proxy; a decision answers a request and so flows proxy to
worker. A proxy cannot manufacture a request for a human, and a worker cannot answer its own.
Either side may withdraw its own participation.

## Generations

A session's identity and instance together are a *generation*. The extension derives both from the
Copilot session, so a session restarted by Copilot or reloaded is the same generation. It reconnects
to the bridge, keeps its shares and bindings, and receives work the bridge held while it was away.
It then asks the bridge (`resume`) which role it holds. A proxy returns to control mode with the
selections it saved before control, and a worker takes its role and binding back. A session left in
control mode whose binding has since ended returns to its own selections. Work held only in the old
process's memory, such as a reply for a turn in progress, is lost.

## Delivery and restart

Every message is recorded durably before it is sent, and carries a per-binding, per-direction
sequence number.

An envelope is **in flight** after writing starts and becomes transport **accepted** only when the
other bridge confirms that it durably recorded that exact message id. A successful local TLS
write is not acceptance: a half-open connection can buffer bytes after the other application has
already lost its side of the peer link. Missing acknowledgement for 30 seconds retires that stale
link, reports the provider request as failed, and leaves the attempted message with an unknown
outcome rather than replaying it automatically.

Provider tasks have a second 30-second admission bound. The worker extension emits
`task_admitted` as soon as its Copilot runtime accepts the prompt; that clears the bound while the
actual profiling, UI testing, or other agentic work remains unlimited. A worker session that is
closed, disconnected from its local bridge, or unable to accept the prompt therefore fails
visibly instead of leaving the Host turn spinning forever.

On reconnect each side sends a **resume request** describing, for every binding, the highest
sequence it has received *contiguously*, together with any bindings it has revoked. Contiguous is
the important word: a gap means everything after the gap is treated as not received, so nothing
is skipped on the strength of a later arrival. Revocations are applied first, then the peer
replays only what follows each surviving watermark.

Replay deliberately excludes messages that are invalidated by a replaced generation, revoked, or
of unknown outcome (below). A receiver also suppresses duplicates by message id, but that is a
second line of defence — it is not what makes resume correct.

> When testing replay, assert what crossed the connection, not what ended up in the receiving
> store. Duplicate suppression will absorb a re-sent message and let a broken watermark pass.

## Unknown outcomes

If the connection dies after a message was sent but before it was acknowledged, this machine
genuinely does not know whether the other machine acted on it. Resending could duplicate work;
dropping it could silently lose it. Guessing either way is wrong.

Such messages are marked **unknown** and surfaced for a person to resolve. They are never
replayed automatically. A person may abandon one, or resubmit it — and resubmitting queues a
*new* message rather than reusing the original id, because the peer's duplicate suppression would
otherwise swallow it if it had in fact arrived.

## Transport

Peers authenticate with mutual TLS against pinned certificate fingerprints established during
pairing. A certificate that is unknown, or whose fingerprint does not match the one recorded for
that device, is rejected; nothing else about the certificate grants trust.

Two behaviours to be aware of when changing this code:

- **Rejection by the peer is not observable until the link is used.** Under TLS 1.3 the handshake
  completes locally before the other side's verdict arrives, so `AcceptAsync` or `ConnectAsync`
  returning successfully does not mean the peer accepted *you*. The resume exchange is therefore
  part of authentication: a refusal surfaces no later than that. This is verified behaviour, not
  an assumption.
- **A self-signed certificate created in memory cannot be used for TLS.** Its private key is
  ephemeral and Schannel refuses it, so the device identity is round-tripped through PKCS#12 on
  creation. Removing that step fails every real connection.

Both sides check that the peer speaks the same protocol version, and each compares against the
version *it* is speaking rather than a compile-time constant — otherwise only one side refuses a
mismatch and the other is left waiting.

Both machines run the same application, so each one listens *and* dials, and two links can
authenticate at the same moment. The survivor is the one dialled by the lower device identifier.
Both sides compute that from the same two identifiers and so reach the same answer, which is what
stops them from politely dropping both. A displaced link is stopped by disposing it, and the read
loop treats that disposal as the intended stop rather than a fault.

## Sessions

A session reaches its bridge over a per-user named pipe. The first line it writes says either
which session it is, or a token it already holds. Because identity is established once, when the
connection opens, a session never states its own identity afterwards, and the bridge stamps the
source on everything it sends. A session identifier carried in a frame is only ever a claim, so
impersonating another session is not something the protocol allows to be attempted.

Frames on the pipe carry the control version (`Control.Version`), which is separate from the
machine-to-machine protocol version. The extension and the bridge must agree on it, and it changes
only when control frames change, so a peer protocol change does not lock out every session.

### Why a new session names itself instead of presenting a token

Only a session knows which session it is. It comes into existence when Copilot starts it, and the
bridge learns of it no earlier, so there is nowhere the bridge could have written a token for it
in advance. Registration therefore has to be started by the session, and a session that has just
started enrols by naming its identifier and a generation identifier that is fresh for that run.

Enrolling authenticates nothing beyond the pipe's own restriction to this Windows account, and
deliberately does not need to. It grants no reach: an enrolled session appears in the tray and can
be offered to a paired machine, but nothing can send it work until a human offers it. That offer
is the decision that grants access, and it is the gate this design relies on. A token would not
have added anything against a process already running as this user, because such a process could
equally read whatever file the token was written into.

Enrolling makes the named generation the current one, which retires any token still held by the
generation it replaces. Because the extension derives the instance from the session, a reloaded or
restarted session enrols as the same generation and takes over its earlier connection.

The identifier a session enrols with is not the one Copilot gave it. Protocol identifiers are
opaque 32-character hex, and a host session identifier is a dashed UUID that is nothing of the
sort, so the extension hashes it into the protocol's shape rather than bending the wire format to
one host's choice. The hash is stable, which is what lets a reconnection and the retirement of an
earlier run still recognise the same session, and it is defined for any identifier the host might
use in future.

### Renewal

A token is spent by the connection that uses it. The bridge therefore greets every accepted
connection with a fresh single-use renewal token, over the connection whose identity it has
already proved. The renewal is held only in memory: writing it down would recreate exactly the
replayable credential that single-use tokens removed. A renewal cannot resurrect a generation that
has since been replaced, or an extension belonging to a reloaded session could reclaim it.

A reconnecting session presents its renewal when it has one, because that is cheaper for the
bridge to check. When it has none, or the bridge refuses it — which is what a restarted bridge
does, having forgotten every renewal it issued — the session simply enrols again. Losing the
bridge is therefore never final, and restarting the tray application does not strand the sessions
that were connected to it.

### Roles

A session is either the worker, which receives tasks, or the proxy, which sends them. It cannot be
both, because the two disagree about which messages the session may act on.

Which one it is cannot be known when the session starts, so it starts as neither and refuses
everything. Being offered to a machine makes it the worker; binding to another machine's offer
makes it the proxy. Whichever happens first fixes it, and the other is then refused.

Sharing from the tray grants worker access in the bridge without invoking the extension's share
tool. The first bridge-authorized task therefore establishes the worker role and binding in that
session's extension before it is delivered to Copilot. An invalid task cannot establish a binding.

### Remote model routing

The proxy extension exposes a loopback OpenAI-compatible model provider to its own Copilot
session. Binding selects that model after remembering the exact previous model configuration.
Copilot then sends an ordinary inference request to the provider, which extracts the latest text
prompt and submits it as a correlated task to the worker. Worker assistant messages are collected
until the worker session becomes idle and are returned as the provider's assistant completion.
An assistant turn boundary only ends one model call and may be followed by tools and further
turns, so it cannot complete an agent task. Correlated replies, including late or replayed ones,
are consumed by the provider path instead of being injected as new local user messages.

The task message identifier is chosen by the proxy before submission, then validated for
uniqueness by the bridge. Installing correlation before dispatch prevents a fast worker reply
from arriving before the proxy knows which provider request owns it.

Copilot may retry a failed model request. The provider hashes the complete model and message
request and reuses the same pending remote turn for an identical retry, so a transport retry does
not repeat expensive remote work. A later intentional repetition normally has different
conversation history and therefore a different hash.

The provider is registered by the installed extension and listens only on an ephemeral
`127.0.0.1` port. No persistent provider configuration or externally reachable model endpoint is
created. The remembered model is restored if binding fails or ends.

The worker receives the exact user prompt without a Satelite transport prefix, so its model and
transcript see the same request the proxy user submitted. The `[Satelite reply]` label is reserved
for the explicit non-provider fallback path and should not appear during a healthy remote-model
request.

Image blobs use the same correlated task. The provider decodes Copilot's `image_url` data parts
into a transport-neutral base64 attachment carrying its image MIME type and optional display name;
the worker converts each one back into an SDK blob attachment. A prompt may contain at most
10 MiB of decoded image data. The JSON frame bound is 16 MiB to cover base64 expansion and
metadata without making the peer or durable store unbounded.

## Reconnecting

The extension keeps its runtime across connections and replaces only the connection underneath.
Work produced while the bridge is away stays in a bounded in-memory outbox and is sent when the
replacement attaches; a full outbox refuses the *new* item, keeping the oldest, which is the one
the other machine is already waiting on.

Every failed attempt falls back to enrolling. A bridge that restarted has forgotten the renewal
and would refuse it, and there is no way to tell that apart from a bridge that is merely not
listening yet, so the session stops guessing and names itself instead. The short retry sequence
reports a continuing outage, then reconnection continues every 15 seconds without discarding the
session's binding or changing its selected model.

The very first connection is treated as a reconnection that has already failed once. The tray
application is not a startup service, so a session more often than not starts before the bridge
exists, and that must leave the session working and waiting rather than failing its extension.
Nothing the session produces can leave the machine until the bridge is there, but restarting the
tray application no longer requires restarting or rebinding the Copilot session.

## Exporting progress

A remote human is shown tool *names* and a running count, and nothing else. Arguments, results,
reasoning, and subagent output stay in the session that produced them. Progress is a courtesy so
the other machine can see work is happening; it is not a window into the conversation.

## Mirrored questions

A question the worker's runtime is waiting on is exported with a hash of exactly what was shown,
and the proxy refuses to display anything whose hash does not match. An answer given on the proxy
is only ever a *proposal*: it is sent back, and the worker's own runtime is the only thing that
can accept it. Nothing is resolved locally on the proxy.

Because the worker can resolve a request while a form is still open elsewhere, a resolution
retires the mirror. An answer given after that point is discarded rather than sent, and a
resolution that arrives before the form has even appeared retires it the moment it does. Where
the form's local identifier is not known it cannot be closed at all, so the human is told it is
inert instead of being left to answer something that will be ignored.

A question delivered twice — which is what a reconnect replay does — shows one form and still
settles both deliveries. Returning without an outcome would leave the replayed delivery
outstanding on the bridge forever.

## Reading framed streams

Every place two frames can be in flight at once has the same hazard: a buffering reader placed
over a stream will read ahead past the frame it was asked for and silently consume the next one.
Create one reader per stream and hand it on; never wrap a stream that another reader is already
reading. This has been the root cause of two separate defects — the local pipe handshake and the
peer resume exchange — and it is invisible in tests that do not put a second frame in flight.

## Adding a machine

A machine is added by two people at once, or one person at both. Both open the add-a-machine
window, and each window shows a fresh session code. Typing one machine's code into the other
brings the two together under a pipe key hashed from that code, in one of two ways. On one network
the typing machine connects directly to the other's name or address on TCP 47612 and opens with
the pipe key; the window that shows the code listens on that port only while it is open, and drops
any connection that does not open with its own code's key. Across networks both connect to the
user's relay under the pipe key. A showing window waits both ways at once and pairs over whichever
is joined first. The machine that shows the code is the TLS server and the one that typed it is the
client. Each screen then shows a six-digit
code and each person answers for their own machine. A single refusal settles the attempt, so the
refusing side does not wait for an answer that a machine which has already hung up will never send.

The session code is not a secret and authenticates nothing. It only decides which two connections
are joined. A stranger who guesses one can start a pairing, which the two people then refuse
because the numbers do not match.

The six-digit code is derived from both certificates and both nonces, sorted so the two ends agree
on the order, with the protocol version inside the hash. Each side feeds in the fingerprint its own
TLS handshake observed, never one carried in a message — a pairing offer deliberately contains no
fingerprint at all. That is what a machine in the middle, including the relay, cannot defeat: it
holds its own key, so it can only ever produce a code that matches one screen. Two ends that
present the same key are refused outright, because there is nothing for a code to tell apart.

Both machines also record a relay key for the pair, hashed from the two nonces. The nonces travel
only inside the pairing TLS, so the relay, and anyone who saw the session code, cannot compute it.

This is the one moment an unknown certificate is accepted, and it is bounded: a machine accepts an
unknown certificate only on a connection that opened with the key of a code its own window is
showing, and only while that window is open. A machine that is not being added is not reachable this way.

## Remembering machines

Identity and paired machines are kept on disk, because a ceremony that had to be repeated after
every restart would not be worth performing. A damaged identity or peers file is reported, never
replaced: minting a fresh identity would make every paired machine refuse this one without
explanation, and reporting no peers would look like a fresh install and invite re-pairing into a
weaker state.

A machine that pairs again replaces its old entry, whether it comes back with a new key under the
same identifier or the same key under a new one. Leaving the old entry behind would offer the
user a machine that can never connect.

Paired machines are reached by hostname, resolved on every attempt, because an address learned at
pairing time does not survive a new lease. A machine that is merely switched off is retried
indefinitely; one that actively refuses this machine is reported at once, because no amount of
retrying will change its mind.

Forgetting a machine withdraws what was shared with it before dropping the machine itself, so
there is never a moment where it is no longer listed but its work is still authorized.

## Running the bridge

The tray application is what runs the bridge. It keeps four things going independently: it
answers sessions on this machine, it listens for the other machine, it dials the other machine,
and it meets the other machine through the relay when there is a reason to. They are separate so
that one failing does not stop the others — a machine with no network still serves its own
sessions, and a machine that cannot be dialled can still dial.

The listening port is opened only once at least one machine is paired. An application that has
never paired is not reachable at all, which is a smaller thing to explain to a firewall and a
smaller thing to get wrong.

Each machine dials one paired machine: the one with the lowest identifier, so that when several
are paired both ends make the same choice. Both directions are tried, so one getting through is
enough; when both do, the ranking described under the relay keeps the same link at both ends. Only
one machine is connected at a time even when several are paired, which matches a desktop and a
laptop and is a stated limit rather than an oversight.

Forgetting a machine drops its connection there and then. Withdrawing trust only decides the next
handshake, so a machine that is already connected would otherwise keep talking until it chose to
hang up.

## The relay

Machines on different networks cannot reach each other's ports, so they can meet through a relay:
a small service that joins the two WebSockets presenting the same pipe key and copies bytes between
them. It is trusted with nothing. The machines run the same pinned mutual TLS through the pipe that
they run over a direct connection, so the relay carries only ciphertext and cannot pose as either
machine. The lower device identifier takes the TLS client role so the two ends never both wait to
be called.

There is no built-in relay. Each user deploys their own and enters its URL and a token in the tray's
relay settings; with none set, machines on different networks simply do not connect, and nothing
ever falls back to someone else's relay. The token is stored encrypted for the Windows user with
DPAPI.

The relay is private. It refuses every request except its health check with 401 unless the request
carries a bearer token whose SHA-256 hash is in its client list, and an empty list refuses
everyone. This check comes before anything else, so a client without a token cannot wait at a
pipe, learn whether a pipe is waiting, or have bytes carried. The relay stores only hashes, so its
configuration cannot be used to connect, and each machine has its own token so one can be revoked
without the others. A machine whose token is refused reports it and stops asking that relay until
ten minutes pass or its settings change, rather than retrying into a wall. Deployment, granting and
revoking are in [relay-hosting.md](relay-hosting.md).

Authentication controls who can use the relay, not who can reach it. The relay's address is public,
so refused requests still arrive and are still handled by Azure; see the cost section in
relay-hosting.md.

The relay is used on demand: while something is shared with the paired machine, while a binding
is active, or for two minutes after a request needed the paired machine. An idle machine therefore
holds no connection to the relay, and the relay, which scales to zero, uses no compute while nobody
sends it requests. A request that finds no link asks for one and waits briefly for it, instead of failing at
once.

When two links exist, both machines keep the same one. A direct link dialled by the lower
identifier ranks highest, the relayed link next, and the other direct link lowest, and a new link
replaces the current one only if it ranks strictly higher. Dialling continues while a relayed link
is up, so a pair that meets through the relay moves to a direct link as soon as one becomes
possible.

The relay holds lone ends for a bounded time, limits connections per authorized client, and keeps everything
in memory. It runs as a single replica, because two replicas could hold the two ends of one pipe
in processes that cannot see each other.

A machine is trusted only once its pairing has been written to disk. Trusting it first would
allow a failed save to leave a machine connected now that will be a stranger after a restart.

## Installing

The standard WiX MSI installs for the current user. Application files go under the user's local
Programs folder, so nothing is elevated or shared with other accounts. Windows Installer owns the
application files, start-menu shortcut, optional startup value, upgrades, repairs, and removal.

The installation folder and the data folder are deliberately separate. Replacing the application
must never pick through identity, paired machines, or undelivered messages, and the easiest way
to guarantee that is for the update to have no reason to look at them.

Removal deliberately leaves the data folder alone. The paired machines are the user's, not the
installation's, and re-pairing needs the other machine and a person at it. A deliberate identity
reset is therefore separate from uninstalling the application.

## Installing the extension where Copilot looks

Copilot discovers extensions by scanning its own configuration folder, so a copy of the extension
is placed there. The installation folder is not one of the places it scans, so an installation
that only wrote there would install an extension that never loads.

Each extension file has its own MSI component. Upgrade, repair, and removal therefore affect only
files owned by this product; the surrounding Copilot extensions folder remains untouched.

Removal takes the extension away. Leaving it would leave Copilot loading an extension whose bridge
no longer exists, failing on every session that starts.

The extension has no third-party dependencies. Only `@github/copilot-sdk` is resolved for it
automatically, so anything else would have to be shipped alongside it; validating the one file the
bridge writes is a small enough job to do directly, and doing so keeps the payload honest.

## Sharing a session

A session is offered to one machine at a time, under a name the other end displays. Both
restrictions on an offer are the point of the feature rather than convenience checks: a machine
that has not been paired has no key to authenticate with, so an offer naming it could never be
used and would only sit in the menu looking like access that had been granted; and a session that
is not connected has no generation that can be handed work.

Withdrawing an offer fences the bindings derived from it. Stopping new bindings would not be
enough, because a machine part way through a task would carry on with authority that is gone.
The revocation is sent to a connected peer immediately. If the peer is away, the revoked binding
is included in the next resume exchange and is applied before any replay.

Forgetting a machine takes away everything offered to it. Leaving the offers would mean pairing
the machine again silently restored access that had been deliberately withdrawn.

An offer survives its session disconnecting, because the bridge holds work for a session that
will come back. What it does not survive is being offered again: a session that is not connected
cannot be chosen.

A session is named in the menu by the identifiers its runtime gave it, which mean nothing to a
person. The current Copilot title, followed by the source machine in brackets, is what both ends
display and is refreshed when the title changes. The identifiers are still shown when choosing,
because names are not identity and two sessions may have the same title.

An offer to a machine that is no longer listed names the identifier rather than inventing a name.
Such a row should not exist, and making it recognisable is better than making it plausible.

Offers and bindings survive the tray application restarting. They are authority records, not
session UI state, so forgetting them while the extension reconnects would either strand an active
conversation or allow old traffic to be mistaken for a new grant.

The paired machine lists offers over its authenticated peer connection. The owning bridge filters
that list by the authenticated device identity and creates the binding itself; a session cannot
gain access by supplying a share identifier it learned elsewhere. The proxy extension asks for
human confirmation before requesting the binding, then attaches its existing session to exactly
the binding the worker bridge returned.

If that binding is later revoked, the proxy bridge refuses it immediately. On its next status,
bind, or send operation the extension detaches the stale transport state and may bind the same
existing proxy session to another offer. Its proxy role is retained, and no queued work or task
correlation from the old binding is carried into the replacement.

## What is still unproven

Everything above is covered by tests on one machine over loopback. Real LAN transport, a network
partition that loses traffic in one direction only, verifying a fingerprint over an untrusted
channel, and both applications exiting at once can only be established on two machines.

The session behaviour is tested against a stand-in for the Copilot session runtime, not the real
one. That a task, its reply, and a follow-up genuinely arrive in a live session, and that a native
question answered on one machine at the same moment as its mirror resolves cleanly, are the two
things a second machine is needed to establish.

Pairing and relayed links are exercised over real TLS through a local instance of the relay, but
both ends are on one machine. That the two people see the same code on two screens, that the hosted
relay joins machines behind real networks and proxies, and that a pair met through the relay moves
to a direct link on a shared network, are the parts only two machines can settle.

Installing is exercised end to end against the real packaged application, but into a temporary
folder with a stand-in for the registry. That the installed copy runs on a machine which has
never had .NET on it, and what Windows SmartScreen actually does to a newly signed application on a
machine that has not seen it before, are not established here.

The install, update and removal questions themselves are windows the user answers, and no test
clicks them. What each answer then does is covered; that the right question is asked is not. The
same is true of the window that offers a session: the rules about what may be offered are
covered, the window itself is not.
