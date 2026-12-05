using System.Security.Cryptography;

namespace CopilotSatelite.Core;

// Why a connection was refused at bootstrap. These are deliberately distinct from protocol errors so an
// impersonation attempt is never filed as a malformed message.
public enum EBootstrapFailure
{
	UnknownToken,
	TokenAlreadyUsed,
	TokenExpired,
	GenerationReplaced,
	WrongSession,
	VersionMismatch,
}

public sealed class BootstrapException(EBootstrapFailure reason, string message) : Exception(message)
{
	public EBootstrapFailure Reason { get; } = reason;
}

// What a connection says first: the control version it speaks, and either the token it already holds or the
// session it is enrolling as.
//
// A session that has just started has no token, because only the session knows which session it is and the
// bridge has nothing to write a token into. Enrolling is safe because it grants nothing on its own: the pipe
// already admits only this Windows account, and nothing can reach an enrolled session until the user offers
// it to a machine from the tray.
public sealed record SessionHello(string? Token, SessionRef? Session, string? HostSessionId = null, int? Version = null);

// A token minted for exactly one session, to be written into that session's extension configuration and
// presented once when it connects.
public sealed record BootstrapToken(string Secret, SessionRef Session, DateTime ExpiresUtc, string? HostSessionId = null);

// The identity a connection earned at bootstrap. Once established it is fixed for the life of the connection,
// which is what makes a session identifier in a later message unnecessary and therefore untrusted.
public sealed record ConnectionIdentity(SessionRef Session, DateTime EstablishedUtc, string? HostSessionId = null);

// Issues and redeems single-use bootstrap tokens. The user-restricted pipe ACL only proves that a connection
// comes from this account; the token is what proves which session it is.
public sealed class BootstrapRegistry
{
	private readonly Dictionary<string, BootstrapToken> m_tokens = [];
	private readonly Dictionary<string, SessionRef> m_current = [];
	private readonly TimeProvider m_clock;
	private readonly Lock m_lock = new();

	public BootstrapRegistry(TimeProvider? clock = null)
	{
		m_clock = clock ?? TimeProvider.System;
	}

	// Tokens are short-lived because one is written to disk for a session that is expected to connect
	// immediately; a long window would leave a reusable impersonation credential lying in a config file.
	public TimeSpan Lifetime { get; init; } = TimeSpan.FromMinutes(5);

	// A renewal is never written anywhere, so the risk that makes disk tokens short-lived does not apply. It
	// is still bounded, and a session that reconnects is given a fresh one, so the window does not accumulate.
	public TimeSpan RenewalLifetime { get; init; } = TimeSpan.FromHours(1);

	public BootstrapToken Issue(SessionRef session, string? host_session_id = null)
	{
		if (!session.IsValid)
			throw new ProtocolException("A bootstrap token must name a valid session generation.");

		host_session_id = NormalizeHostSessionId(host_session_id);
		lock (m_lock)
		{
			var issued = new BootstrapToken(
				Secret: Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
				Session: session,
				ExpiresUtc: m_clock.GetUtcNow().UtcDateTime + Lifetime,
				HostSessionId: host_session_id);

			m_tokens[issued.Secret] = issued;
			m_current[session.SessionId] = session;
			return issued;
		}
	}

	// Establishes which session a connection is when it has no token to present, which is every session the
	// first time it connects: only the session knows its own identifiers, so the bridge cannot have written
	// them anywhere in advance.
	//
	// This authenticates nothing beyond the pipe's own restriction to this Windows account, and deliberately
	// does not need to. An enrolled session can be offered to a machine and can be seen in the tray; it cannot
	// be reached by anything until the user offers it, and that offer is the decision that grants access.
	public ConnectionIdentity Enrol(SessionRef session, string? host_session_id = null)
	{
		if (!session.IsValid)
			throw new ProtocolException("A session must name a valid generation to enrol.");

		host_session_id = NormalizeHostSessionId(host_session_id);
		lock (m_lock)
		{
			// Enrolling makes this the current generation, which retires any token held by the generation it
			// replaces. A reloaded session must not be reachable through the extension it reloaded away from.
			m_current[session.SessionId] = session;
			return new ConnectionIdentity(session, m_clock.GetUtcNow().UtcDateTime, host_session_id);
		}
	}

	// Redeeming consumes the token, so a secret captured from a config file cannot be used to open a second
	// connection claiming the same session.
	public ConnectionIdentity Redeem(string? secret)
	{
		lock (m_lock)
		{
			if (secret is null || !m_tokens.TryGetValue(secret, out var token))
				throw new BootstrapException(EBootstrapFailure.UnknownToken, "This connection presented no recognised bootstrap token.");

			m_tokens.Remove(secret);

			var now = m_clock.GetUtcNow().UtcDateTime;
			if (now > token.ExpiresUtc)
				throw new BootstrapException(EBootstrapFailure.TokenExpired, "The bootstrap token has expired; the session must be re-registered.");

			// A token is honoured only for the generation that is still current. This is what stops a stale
			// config file, left behind by a session that has since reloaded, from claiming that session.
			if (!m_current.TryGetValue(token.Session.SessionId, out var current) || current != token.Session)
				throw new BootstrapException(EBootstrapFailure.GenerationReplaced, "The session generation this token was issued for has been replaced.");

			return new ConnectionIdentity(token.Session, now, token.HostSessionId);
		}
	}

	// Mints the token a session presents if it has to reconnect. It is handed out over a connection that has
	// already proved which session it is, so a dropped pipe does not cost the session its identity, and it is
	// never written to disk, so a config file left behind still cannot be replayed.
	public BootstrapToken Renew(ConnectionIdentity identity)
	{
		lock (m_lock)
		{
			// Reissuing for the session identifier alone would resurrect a generation that has since been
			// replaced, letting an old extension reclaim a session that has already reloaded.
			if (!m_current.TryGetValue(identity.Session.SessionId, out var current) || current != identity.Session)
				throw new BootstrapException(EBootstrapFailure.GenerationReplaced, "The session generation this connection authenticated as has been replaced.");

			var issued = new BootstrapToken(
				Secret: Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
				Session: identity.Session,
				ExpiresUtc: m_clock.GetUtcNow().UtcDateTime + RenewalLifetime,
				HostSessionId: identity.HostSessionId);

			m_tokens[issued.Secret] = issued;
			return issued;
		}
	}

	// A connection never names its own session; the caller supplies the identity established at bootstrap and
	// this confirms the claim matches it. An identifier carried in a frame is only ever a claim.
	public static void RequireOwnSession(ConnectionIdentity identity, SessionRef claimed)
	{
		if (claimed != identity.Session)
			throw new BootstrapException(EBootstrapFailure.WrongSession, "A connection may only act as the session it authenticated as.");
	}

	public void Forget(SessionRef session)
	{
		lock (m_lock)
		{
			foreach (var (secret, token) in m_tokens.ToArray())
			{
				if (token.Session == session)
					m_tokens.Remove(secret);
			}

			if (m_current.TryGetValue(session.SessionId, out var current) && current == session)
				m_current.Remove(session.SessionId);
		}
	}

	// Keeps the host's lookup key bounded and canonical without making it part of protocol identity.
	private static string? NormalizeHostSessionId(string? host_session_id)
	{
		if (string.IsNullOrWhiteSpace(host_session_id))
			return null;

		var normalized = host_session_id.Trim();
		if (normalized.Length > 200)
			throw new ProtocolException("A host session identifier cannot exceed 200 characters.");

		return normalized;
	}
}
