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

A session proves it is itself by redeeming a single-use bootstrap token over the local named
pipe, which is restricted to the current user. The connection then carries that identity, and
every envelope it submits must name it as an endpoint.

Sharing is two-sided and explicit:

1. The machine that owns the work creates a **share** for one of its sessions, naming the peer
   device that may use it.
2. The peer **binds** one of its own sessions to that share, producing a **binding** — the
   identity of the conversation.
3. The owning machine now holds the binding; the peer must **adopt** it before it can authorize
   anything that arrives under it.

Adoption exists because only the binding side originally held the record. Re-adopting the same
binding is how a reconnect resumes rather than forking the conversation, so it is idempotent. It
refuses to redefine a known binding identity with different participants, and it enforces the
same exclusivity as binding does: one worker session has one proxy, or two orchestrators could
drive the same session without either seeing the other.

Direction is part of authorization, not a convention. Work flows proxy to worker; replies, status
and requests for a human flow worker to proxy; a decision answers a request and so flows proxy to
worker. A proxy cannot manufacture a request for a human, and a worker cannot answer its own.
Either side may withdraw its own participation.

## Generations

A session that reloads keeps its identity but gets a new instance. That pair is a *generation*.

When a generation is replaced the old one loses authority immediately: its binding is fenced and
its queued messages are invalidated. It is never carried over to the new instance, because the
new instance did not see whatever the old one was part-way through. A fenced binding reports that
it was fenced, rather than surfacing as a transport error that a caller might reasonably retry.

## Delivery and restart

Every message is recorded durably before it is sent, and carries a per-binding, per-direction
sequence number.

On reconnect each side sends a **resume request** describing, for every binding, the highest
sequence it has received *contiguously*. Contiguous is the important word: a gap means everything
after the gap is treated as not received, so nothing is skipped on the strength of a later
arrival. The peer replays only what follows that watermark.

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

## Reading framed streams

Every place two frames can be in flight at once has the same hazard: a buffering reader placed
over a stream will read ahead past the frame it was asked for and silently consume the next one.
Create one reader per stream and hand it on; never wrap a stream that another reader is already
reading. This has been the root cause of two separate defects — the local pipe handshake and the
peer resume exchange — and it is invisible in tests that do not put a second frame in flight.

## What is still unproven

Everything above is covered by tests on one machine over loopback. Real LAN transport, a network
partition that loses traffic in one direction only, verifying a fingerprint over an untrusted
channel, and both applications exiting at once can only be established on two machines.
