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
}

public sealed class BootstrapException(EBootstrapFailure reason, string message) : Exception(message)
{
	public EBootstrapFailure Reason { get; } = reason;
}

// A token minted for exactly one session, to be written into that session's extension configuration and
// presented once when it connects.
public sealed record BootstrapToken(string Secret, SessionRef Session, DateTime ExpiresUtc);

// The identity a connection earned at bootstrap. Once established it is fixed for the life of the connection,
// which is what makes a session identifier in a later message unnecessary and therefore untrusted.
public sealed record ConnectionIdentity(SessionRef Session, DateTime EstablishedUtc);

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

	public BootstrapToken Issue(SessionRef session)
	{
		if (!session.IsValid)
			throw new ProtocolException("A bootstrap token must name a valid session generation.");

		lock (m_lock)
		{
			var issued = new BootstrapToken(
				Secret: Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
				Session: session,
				ExpiresUtc: m_clock.GetUtcNow().UtcDateTime + Lifetime);

			m_tokens[issued.Secret] = issued;
			m_current[session.SessionId] = session;
			return issued;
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

			return new ConnectionIdentity(token.Session, now);
		}
	}

	// A connection never names its own session; the caller supplies the identity established at bootstrap and
	// this confirms the message matches it. An identifier carried in the message itself is only ever a claim.
	public static void RequireOwnEndpoint(ConnectionIdentity identity, Envelope message)
	{
		if (message.Source != identity.Session)
			throw new BootstrapException(EBootstrapFailure.UnknownToken, "A connection may only send messages as the session it authenticated as.");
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
}
