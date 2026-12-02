namespace CopilotSatelite.Core;

// The peer side of the bridge: it holds whichever link is currently authenticated, replays what the peer is
// missing when one is established, and reports honestly that there is no peer when there is not. The host sends
// through this, so work submitted while the peer is away is held rather than lost.
public sealed class PeerRouter(Store store, GrantBook grants, string device_id, TimeSpan? acknowledgement_timeout = null) : IPeerChannel, IDisposable
{
	private readonly PeerSession m_session = new(store, grants);
	private readonly GrantBook m_grants = grants;
	private readonly string m_device_id = device_id;
	private readonly TimeSpan m_acknowledgement_timeout = acknowledgement_timeout ?? PeerSession.EnvelopeAcknowledgementTimeout;
	private readonly Lock m_adoption = new();
	private PeerLink? m_link;
	private bool m_we_dialled;

	public bool Connected
	{
		get
		{
			lock (m_adoption)
			{
				return m_link is not null;
			}
		}
	}

	public string? DeviceId
	{
		get
		{
			lock (m_adoption)
			{
				return m_link?.Peer.DeviceId;
			}
		}
	}

	// Reports whether the current surviving link belongs to one machine. A duplicate link that is discarded
	// must not make that machine look absent while its selected link is still carrying traffic.
	public bool ConnectedTo(string device_id)
	{
		lock (m_adoption)
		{
			return m_link?.Peer.DeviceId == device_id;
		}
	}

	// Both machines run the same application, so each listens and each dials, and two links can authenticate at
	// once. The kept link is the one dialled by the lower device id. Both sides evaluate the same rule from the
	// same two identifiers, so they independently discard the same link and are never left with none.
	public static bool Prefers(string own_device_id, string peer_device_id, bool we_dialled)
	{
		var we_are_lower = string.CompareOrdinal(own_device_id, peer_device_id) < 0;
		return we_dialled == we_are_lower;
	}

	// Serves one authenticated link until it closes or a better one displaces it. The resume exchange completes
	// the authentication that TLS alone does not finish, so it happens before the link is treated as usable.
	public async Task ServeAsync(PeerLink link, bool we_dialled, Func<Envelope, CancellationToken, Task> accept, CancellationToken cancel)
	{
		// Every known binding declares a watermark, including a revoked one, so the peer does not re-send work
		// for it and trip the authorization that would end the connection. Only live bindings are replayed.
		var known = m_grants.Bindings.Select(x => x.Binding.BindingId).ToList();
		var resume = await link.ExchangeResumeAsync(m_session.DescribeResume(m_device_id, known), cancel).ConfigureAwait(false);
		foreach (var (binding_id, reason) in resume.Revocations)
			m_grants.RevokeFromPeer(binding_id, link.Peer.DeviceId, reason);

		// Resume revocations must change the replay set before any queued frame is considered. Computing this
		// earlier could send work under authority the exchange had just withdrawn.
		var live = m_grants.Bindings
			.Where(x => x.State == EBindingState.Active)
			.Select(x => x.Binding.BindingId)
			.ToList();

		if (!Adopt(link, we_dialled))
		{
			link.Dispose();
			return;
		}

		try
		{
			// The read pump must run while replay waits for acknowledgements. Starting it first also receives
			// live traffic while the backlog is being sent.
			var pumping = m_session.PumpAsync(link, accept, cancel);
			try
			{
				await m_session.ReplayAsync(link, live, m_acknowledgement_timeout, cancel).ConfigureAwait(false);
				await pumping.ConfigureAwait(false);
			}
			catch
			{
				// Replay and receive share the same link lifetime. Closing the link releases whichever side is
				// still waiting, and awaiting the pump observes its shutdown instead of abandoning a faulted task.
				link.Dispose();
				try
				{
					// Observe the receive side after disposal releases its pending read.
					await pumping.ConfigureAwait(false);
				}
				catch
				{
					// The original failure remains the useful cause of the link retirement.
				}
				throw;
			}
		}
		catch (Exception) when (Displaced(link))
		{
			// Losing the duplicate race disposes the link out from under its own read loop. That is how a
			// displaced link is stopped, so it is not a failure worth reporting to the caller.
		}
		finally
		{
			Retire(link);
		}
	}

	private bool Displaced(PeerLink link)
	{
		lock (m_adoption)
		{
			return !ReferenceEquals(m_link, link);
		}
	}

	// Sending is serialized because replay and a session's submission both write to the one link, and two
	// interleaved writes would corrupt the newline framing.
	public async Task SendAsync(Envelope message, CancellationToken cancel)
	{
		var link = m_link ?? throw new InvalidOperationException("There is no peer link to send on.");
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
		timeout.CancelAfter(m_acknowledgement_timeout);
		try
		{
			await link.SendAsync(message, timeout.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
		{
			// A peer that cannot acknowledge a small control result within the bound is not a usable live link.
			// Retiring it lets the reach loop establish a replacement instead of buffering into a half-open socket.
			Drop(link);
			throw new TimeoutException($"The paired machine did not acknowledge the message within {m_acknowledgement_timeout.TotalSeconds:0.###} seconds.");
		}
		catch (IOException)
		{
			Drop(link);
			throw;
		}
	}

	private void Drop(PeerLink link)
	{
		lock (m_adoption)
		{
			if (!ReferenceEquals(m_link, link))
				return;

			m_link = null;
		}
		link.Dispose();
	}

	// Offers are intentionally live rather than cached. A withdrawn share must disappear before another local
	// session can bind to stale authority.
	public async Task<IReadOnlyList<PeerOffer>> OffersAsync(CancellationToken cancel)
	{
		var link = m_link ?? throw new ProtocolException("The paired machine is not connected.");
		var result = await link.RequestAsync<PeerOffersRequest, PeerOffersResult>(EPeerFrameKind.Offers, new PeerOffersRequest(), cancel).ConfigureAwait(false);
		return result.Offers;
	}

	// The worker bridge creates the binding because it owns the share. This proxy bridge adopts the exact
	// returned definition and records which authenticated peer introduced it before exposing it locally.
	public async Task<Binding> BindAsync(string share_id, SessionRef proxy, CancellationToken cancel)
	{
		var link = m_link ?? throw new ProtocolException("The paired machine is not connected.");
		var result = await link.RequestAsync<PeerBindRequest, BindResult>(
			EPeerFrameKind.Bind,
			new PeerBindRequest(share_id, proxy),
			cancel).ConfigureAwait(false);
		return m_grants.Adopt(result.Binding, link.Peer.DeviceId);
	}

	// Live notification gives the connected machine an immediate answer. The persisted revocation in every
	// resume request is the fallback when no link exists or this one drops before its acknowledgement.
	public async Task RevokeAsync(string binding_id, string reason, CancellationToken cancel)
	{
		var link = m_link;
		if (link is null)
			return;

		try
		{
			await link.RequestAsync<PeerRevokeRequest, PeerAcknowledged>(
				EPeerFrameKind.Revoke,
				new PeerRevokeRequest(binding_id, reason),
				cancel).ConfigureAwait(false);
		}
		catch (IOException)
		{
			// The next authenticated resume carries the same persisted revocation.
		}
	}

	// Takes the link only if it should be the surviving one. A duplicate that loses is refused rather than
	// silently replacing the link already carrying traffic.
	private bool Adopt(PeerLink link, bool we_dialled)
	{
		lock (m_adoption)
		{
			// A link is preferred when it is the one the rule says to keep. An existing link may be unpreferred
			// simply because it was the only one at the time, so it yields to the preferred link when it appears.
			var preferred = Prefers(m_device_id, link.Peer.DeviceId, we_dialled);
			var displaced = m_link;
			if (displaced is not null)
			{
				var holding_preferred = Prefers(m_device_id, displaced.Peer.DeviceId, m_we_dialled);
				if (!preferred || holding_preferred)
					return false;
			}

			m_link = link;
			m_we_dialled = we_dialled;
			displaced?.Dispose();
			return true;
		}
	}

	// Drops the link to one machine immediately, for when the user stops trusting it. Withdrawing trust alone
	// only takes effect at the next handshake, so a machine already connected would keep its link until it
	// chose to hang up.
	public void Drop(string device_id)
	{
		lock (m_adoption)
		{
			if (m_link is null || m_link.Peer.DeviceId != device_id)
				return;

			var dropped = m_link;
			m_link = null;
			dropped.Dispose();
		}
	}

	// Clears the link only if it is still the current one, so a link that was already displaced does not report
	// the bridge as disconnected on its way out.
	private void Retire(PeerLink link)
	{
		lock (m_adoption)
		{
			if (!ReferenceEquals(m_link, link))
				return;

			m_link = null;
		}
		link.Dispose();
	}

	public void Dispose()
	{
		m_link?.Dispose();
	}
}
