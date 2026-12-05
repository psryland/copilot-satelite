namespace CopilotSatelite.Core;

// How an authenticated link to the paired machine was made.
public enum ELinkRoute
{
	// The other machine connected directly to this one's listening port.
	Answered,

	// This machine connected directly to the other's listening port.
	Dialled,

	// The two machines met through the relay.
	Relayed,
}

// The peer side of the bridge: it holds whichever link is currently authenticated, replays what the peer is
// missing when one is established, and reports honestly that there is no peer when there is not. The host sends
// through this, so work submitted while the peer is away is held rather than lost.
public sealed class PeerRouter(Store store, GrantBook grants, string device_id, TimeSpan? acknowledgement_timeout = null, TimeSpan? link_patience = null, IRemoteLaunchHandler? launcher = null) : IPeerChannel, IDisposable
{
	// How long a request that needs the paired machine waits for a link to come up before reporting it unreachable.
	public static readonly TimeSpan DefaultLinkPatience = TimeSpan.FromSeconds(30);

	private readonly PeerSession m_session = new(store, grants, launcher);
	private readonly GrantBook m_grants = grants;
	private readonly string m_device_id = device_id;
	private readonly TimeSpan m_acknowledgement_timeout = acknowledgement_timeout ?? PeerSession.EnvelopeAcknowledgementTimeout;
	private readonly TimeSpan m_link_patience = link_patience ?? DefaultLinkPatience;
	private readonly Lock m_adoption = new();
	private TaskCompletionSource m_adopted = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private PeerLink? m_link;
	private ELinkRoute m_route;

	// Raised when a request needs the paired machine and there is no link. The relay is only used on demand, so this
	// is the bridge's cue to open one.
	public event Action? LinkWanted;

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

	// Reports whether the current link is a direct one rather than through the relay.
	public bool ConnectedDirectly
	{
		get
		{
			// Read under the lock so the link and its route are seen together.
			lock (m_adoption)
			{
				return m_link is not null && m_route != ELinkRoute.Relayed;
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

	// Both machines run the same application, so each listens, each dials, and either may reach the relay, and
	// several links can authenticate at once. Links are ranked: a direct link dialled by the lower device id first,
	// then a relayed link, then a direct link dialled by the higher device id. Both sides compute the same rank for
	// the same link from the same two identifiers, so they keep and discard the same links and are never left with
	// none. A direct link outranks the relay because it does not depend on a third party being reachable.
	public static int Rank(string own_device_id, string peer_device_id, ELinkRoute route)
	{
		// The lower device id's direct dial is the canonical direct link, seen as Dialled on one side and Answered on the other.
		var we_are_lower = string.CompareOrdinal(own_device_id, peer_device_id) < 0;
		switch (route)
		{
			case ELinkRoute.Dialled:
			{
				return we_are_lower ? 2 : 0;
			}
			case ELinkRoute.Answered:
			{
				return we_are_lower ? 0 : 2;
			}
			case ELinkRoute.Relayed:
			{
				return 1;
			}
			default:
			{
				throw new ArgumentOutOfRangeException(nameof(route), route, "Unknown link route.");
			}
		}
	}

	// Serves one authenticated link until it closes or a better one displaces it. The resume exchange completes
	// the authentication that TLS alone does not finish, so it happens before the link is treated as usable.
	public async Task ServeAsync(PeerLink link, ELinkRoute route, Func<Envelope, CancellationToken, Task> accept, CancellationToken cancel)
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

		if (!Adopt(link, route))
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
	public async Task<OffersResult> OffersAsync(CancellationToken cancel)
	{
		var link = await LinkAsync(cancel).ConfigureAwait(false);
		var result = await link.RequestAsync<PeerOffersRequest, PeerOffersResult>(EPeerFrameKind.Offers, new PeerOffersRequest(), cancel).ConfigureAwait(false);
		return new OffersResult(link.Peer.DisplayName, result.Offers);
	}

	// The worker bridge creates the binding because it owns the share. This proxy bridge adopts the exact
	// returned definition and records which authenticated peer introduced it before exposing it locally.
	public async Task<Binding> BindAsync(string share_id, SessionRef proxy, CancellationToken cancel)
	{
		var link = await LinkAsync(cancel).ConfigureAwait(false);
		var result = await link.RequestAsync<PeerBindRequest, PeerBindResult>(
			EPeerFrameKind.Bind,
			new PeerBindRequest(share_id, proxy),
			cancel).ConfigureAwait(false);
		return m_grants.Adopt(result.Binding, link.Peer.DeviceId, result.WorkerLabel);
	}

	// Reads the repositories configured in the Copilot app on the connected paired machine.
	public async Task<PeerProjects> ProjectsAsync(CancellationToken cancel)
	{
		var link = await LinkAsync(cancel).ConfigureAwait(false);
		var result = await link.RequestAsync<PeerProjectsRequest, PeerProjectsResult>(EPeerFrameKind.Projects, new PeerProjectsRequest(), cancel).ConfigureAwait(false);
		return new PeerProjects(link.Peer, result.Projects);
	}

	// Asks the paired machine 'peer' to start a Copilot session on one of its repositories and offer it to this machine.
	public async Task<PeerLaunchResult> LaunchAsync(PairedPeer peer, string project_id, CancellationToken cancel)
	{
		// The repositories were listed on one machine, so the request must go to that same machine.
		var link = await LinkAsync(cancel).ConfigureAwait(false);
		if (link.Peer.DeviceId != peer.DeviceId)
			throw new ProtocolException($"{peer.DisplayName} is no longer the connected machine.");

		return await link.RequestAsync<PeerLaunchRequest, PeerLaunchResult>(EPeerFrameKind.Launch, new PeerLaunchRequest(project_id), cancel).ConfigureAwait(false);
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

	// Returns the current link, or asks for one and waits a bounded time for it to come up. A machine on another
	// network is only reached through the relay on demand, so a request may arrive before any link exists.
	private async Task<PeerLink> LinkAsync(CancellationToken cancel)
	{
		// Take the current link, or the signal for the next adoption, under one lock so an adoption cannot slip between.
		Task adopted;
		lock (m_adoption)
		{
			if (m_link is not null)
				return m_link;

			adopted = m_adopted.Task;
		}

		// Ask for a link, then wait for one to be adopted.
		LinkWanted?.Invoke();
		try
		{
			await adopted.WaitAsync(m_link_patience, cancel).ConfigureAwait(false);
		}
		catch (TimeoutException)
		{
			throw new ProtocolException("The paired machine is not connected.");
		}

		return m_link ?? throw new ProtocolException("The paired machine is not connected.");
	}

	// Takes the link only if it should be the surviving one. A duplicate that loses is refused rather than
	// silently replacing the link already carrying traffic.
	private bool Adopt(PeerLink link, ELinkRoute route)
	{
		lock (m_adoption)
		{
			// An existing link may hold a lower rank simply because it was the only one at the time, so it yields
			// when a strictly better link appears. Equal ranks keep the existing link so traffic is not disturbed.
			var displaced = m_link;
			if (displaced is not null && Rank(m_device_id, link.Peer.DeviceId, route) <= Rank(m_device_id, displaced.Peer.DeviceId, m_route))
				return false;

			m_link = link;
			m_route = route;
			displaced?.Dispose();

			// Release requests that were waiting for a link, and arm the signal for the next wait.
			var adopted = m_adopted;
			m_adopted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			adopted.TrySetResult();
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
