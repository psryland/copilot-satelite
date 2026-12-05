namespace CopilotSatelite.Core;

// How an authenticated link to a paired machine was made.
public enum ELinkRoute
{
	// The other machine connected directly to this one's listening port.
	Answered,

	// This machine connected directly to the other's listening port.
	Dialled,

	// The two machines met through the relay.
	Relayed,
}

// The peer side of the bridge: it holds at most one authenticated link to each paired machine, replays what each
// machine is missing when its link is established, and reports honestly that a machine is absent when it is. The
// host sends through this, so work submitted while a machine is away is held rather than lost. Each binding belongs
// to one machine, so its work, revocations and replay only ever travel on that machine's link. 'paired' lists the
// device ids of every paired machine, so a request for offers can also reach machines that have no link yet.
public sealed class PeerRouter(Store store, GrantBook grants, string device_id, TimeSpan? acknowledgement_timeout = null, TimeSpan? link_patience = null, IRemoteLaunchHandler? launcher = null, Func<IEnumerable<string>>? paired = null) : IPeerChannel, IDisposable
{
	// How long a request that needs a paired machine waits for its link to come up before reporting it unreachable.
	public static readonly TimeSpan DefaultLinkPatience = TimeSpan.FromSeconds(30);

	// The link held for one paired machine, and the signal that releases requests waiting for the next one.
	private sealed class Slot
	{
		public PeerLink? Link;
		public ELinkRoute Route;
		public TaskCompletionSource Adopted = new(TaskCreationOptions.RunContinuationsAsynchronously);
	}

	private readonly PeerSession m_session = new(store, grants, launcher);
	private readonly GrantBook m_grants = grants;
	private readonly string m_device_id = device_id;
	private readonly TimeSpan m_acknowledgement_timeout = acknowledgement_timeout ?? PeerSession.EnvelopeAcknowledgementTimeout;
	private readonly TimeSpan m_link_patience = link_patience ?? DefaultLinkPatience;
	private readonly Func<IEnumerable<string>> m_paired = paired ?? (() => []);
	private readonly Lock m_adoption = new();
	private readonly Dictionary<string, Slot> m_slots = [];

	// Raised with a machine's device id when a request needs that machine and there is no link to it. The relay is only
	// used on demand, so this is the bridge's cue to open one.
	public event Action<string>? LinkWanted;

	// The paired machines with a link now, under the names they were paired with.
	public IReadOnlyList<MachineStatus> Machines
	{
		get
		{
			// Read under the lock so a link being adopted or retired is seen whole.
			lock (m_adoption)
			{
				return
				[
					.. m_slots.Values
						.Select(slot => slot.Link)
						.OfType<PeerLink>()
						.Select(link => new MachineStatus(link.Peer.DeviceId, link.Peer.DisplayName))
						.OrderBy(machine => machine.Name, StringComparer.OrdinalIgnoreCase),
				];
			}
		}
	}

	// Reports whether one machine has a surviving link. A duplicate link that is discarded must not make that
	// machine look absent while its selected link is still carrying traffic.
	public bool ConnectedTo(string device_id)
	{
		lock (m_adoption)
		{
			return m_slots.TryGetValue(device_id, out var slot) && slot.Link is not null;
		}
	}

	// Reports whether one machine's link is a direct one rather than through the relay.
	public bool ConnectedDirectlyTo(string device_id)
	{
		// Read under the lock so the link and its route are seen together.
		lock (m_adoption)
		{
			return m_slots.TryGetValue(device_id, out var slot) && slot.Link is not null && slot.Route != ELinkRoute.Relayed;
		}
	}

	// Both machines run the same application, so each listens, each dials, and either may reach the relay, and
	// several links between the same two machines can authenticate at once. Links are ranked: a direct link dialled by
	// the lower device id first, then a relayed link, then a direct link dialled by the higher device id. Both sides
	// compute the same rank for the same link from the same two identifiers, so they keep and discard the same links
	// and are never left with none. A direct link outranks the relay because it does not depend on a third party.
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

	// Serves one authenticated link until it closes or a better link to the same machine displaces it. The resume
	// exchange completes the authentication that TLS alone does not finish, so it happens before the link is used.
	public async Task ServeAsync(PeerLink link, ELinkRoute route, Func<Envelope, CancellationToken, Task> accept, CancellationToken cancel)
	{
		// Exchange watermarks and revocations for this machine's bindings only.
		var peer_device_id = link.Peer.DeviceId;
		var resume = await link.ExchangeResumeAsync(m_session.DescribeResume(m_device_id, peer_device_id), cancel).ConfigureAwait(false);
		foreach (var (binding_id, reason) in resume.Revocations)
			m_grants.RevokeFromPeer(binding_id, peer_device_id, reason);

		// Resume revocations must change the replay set before any queued frame is considered. Computing this
		// earlier could send work under authority the exchange had just withdrawn.
		var live = m_grants.Bindings
			.Where(x => x.State == EBindingState.Active && x.PeerDeviceId == peer_device_id)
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

	// Reports whether 'link' is no longer the link held for its machine.
	private bool Displaced(PeerLink link)
	{
		lock (m_adoption)
		{
			return !m_slots.TryGetValue(link.Peer.DeviceId, out var slot) || !ReferenceEquals(slot.Link, link);
		}
	}

	// Sends one message on the link to the machine that owns its binding. The link serializes its own writes, so
	// replay and a session's submission can share it.
	public async Task SendAsync(Envelope message, CancellationToken cancel)
	{
		// The binding decides the machine, so work can never leave on another machine's link.
		var owner = m_grants.Find(message.BindingId)?.PeerDeviceId ?? throw new InvalidOperationException("The message's binding is unknown.");
		var link = Current(owner) ?? throw new InvalidOperationException("There is no link to the binding's machine.");

		// Bound the wait for the acknowledgement separately from the caller's cancellation.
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
			Retire(link);
			throw new TimeoutException($"The paired machine did not acknowledge the message within {m_acknowledgement_timeout.TotalSeconds:0.###} seconds.");
		}
		catch (IOException)
		{
			Retire(link);
			throw;
		}
	}

	// Offers are intentionally live rather than cached. A withdrawn share must disappear before another local
	// session can bind to stale authority. Every paired machine and every connected one is asked at once; a machine
	// without a link is given the usual time for one to come up, and one that cannot be reached or fails to answer is
	// left out rather than hiding the offers of the others.
	public async Task<OffersResult> OffersAsync(CancellationToken cancel)
	{
		// Ask every machine at once. The paired list is read outside the lock because its owner takes its own lock.
		var paired_ids = m_paired().ToArray();
		string[] device_ids;
		lock (m_adoption)
		{
			device_ids = [.. m_slots.Where(x => x.Value.Link is not null).Select(x => x.Key).Union(paired_ids, StringComparer.Ordinal)];
		}

		var asked = device_ids.Select(async device_id =>
		{
			// Name each offer after the machine as it was paired here, not as it describes itself.
			try
			{
				var link = await LinkAsync(device_id, cancel).ConfigureAwait(false);
				var result = await link.RequestAsync<PeerOffersRequest, PeerOffersResult>(EPeerFrameKind.Offers, new PeerOffersRequest(), cancel).ConfigureAwait(false);
				return result.Offers.Select(offer => new MachineOffer(offer.ShareId, offer.Label, link.Peer.DeviceId, link.Peer.DisplayName)).ToArray();
			}
			catch (Exception error) when (error is IOException or ProtocolException or PeerRejectedException)
			{
				return [];
			}
		});

		var answers = await Task.WhenAll(asked).ConfigureAwait(false);
		return new OffersResult([.. answers.SelectMany(x => x).OrderBy(x => x.PeerName, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Label, StringComparer.OrdinalIgnoreCase)]);
	}

	// The worker bridge creates the binding because it owns the share. This proxy bridge adopts the exact
	// returned definition and records which authenticated peer introduced it before exposing it locally.
	public async Task<Binding> BindAsync(string share_id, string peer_device_id, SessionRef proxy, CancellationToken cancel)
	{
		var link = await LinkAsync(peer_device_id, cancel).ConfigureAwait(false);
		var result = await link.RequestAsync<PeerBindRequest, PeerBindResult>(
			EPeerFrameKind.Bind,
			new PeerBindRequest(share_id, proxy),
			cancel).ConfigureAwait(false);
		return m_grants.Adopt(result.Binding, link.Peer.DeviceId, result.WorkerLabel);
	}

	// Reads the repositories configured in the Copilot app on one paired machine.
	public async Task<PeerProjects> ProjectsAsync(string peer_device_id, CancellationToken cancel)
	{
		var link = await LinkAsync(peer_device_id, cancel).ConfigureAwait(false);
		var result = await link.RequestAsync<PeerProjectsRequest, PeerProjectsResult>(EPeerFrameKind.Projects, new PeerProjectsRequest(), cancel).ConfigureAwait(false);
		return new PeerProjects(link.Peer, result.Projects);
	}

	// Reads the models the Copilot app on one paired machine can run.
	public async Task<IReadOnlyList<CopilotModel>> ModelsAsync(string peer_device_id, CancellationToken cancel)
	{
		var link = await LinkAsync(peer_device_id, cancel).ConfigureAwait(false);
		var result = await link.RequestAsync<PeerModelsRequest, PeerModelsResult>(EPeerFrameKind.Models, new PeerModelsRequest(), cancel).ConfigureAwait(false);
		return result.Models;
	}

	// Asks one paired machine to start a Copilot session on one of its repositories and offer it to this machine.
	// A null 'model' uses Copilot's default on that machine.
	public async Task<PeerLaunchResult> LaunchAsync(string peer_device_id, string project_id, string? model, CancellationToken cancel)
	{
		var link = await LinkAsync(peer_device_id, cancel).ConfigureAwait(false);
		return await link.RequestAsync<PeerLaunchRequest, PeerLaunchResult>(EPeerFrameKind.Launch, new PeerLaunchRequest(project_id, model), cancel).ConfigureAwait(false);
	}

	// Asks the machine that owns a binding to archive the session this machine controls through it.
	public async Task ArchiveAsync(string binding_id, CancellationToken cancel)
	{
		var owner = m_grants.Find(binding_id)?.PeerDeviceId ?? throw new ProtocolException("There is no such binding.");
		var link = await LinkAsync(owner, cancel).ConfigureAwait(false);
		_ = await link.RequestAsync<PeerArchiveRequest, PeerAcknowledged>(EPeerFrameKind.Archive, new PeerArchiveRequest(binding_id), cancel).ConfigureAwait(false);
	}

	// Live notification gives the binding's machine an immediate answer. The persisted revocation in every resume
	// request is the fallback when that machine has no link or this one drops before its acknowledgement.
	public async Task RevokeAsync(string binding_id, string reason, CancellationToken cancel)
	{
		// Only the binding's own machine is told.
		var owner = m_grants.Find(binding_id)?.PeerDeviceId;
		var link = owner is null ? null : Current(owner);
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

	// Returns the link to one machine now, or null when there is none.
	private PeerLink? Current(string peer_device_id)
	{
		lock (m_adoption)
		{
			return m_slots.TryGetValue(peer_device_id, out var slot) ? slot.Link : null;
		}
	}

	// Returns the link to one machine, or asks for one and waits a bounded time for it to come up. A machine on
	// another network is only reached through the relay on demand, so a request may arrive before any link exists.
	private async Task<PeerLink> LinkAsync(string peer_device_id, CancellationToken cancel)
	{
		// Take the current link, or the signal for the next adoption, under one lock so an adoption cannot slip between.
		Task adopted;
		lock (m_adoption)
		{
			var slot = SlotFor(peer_device_id);
			if (slot.Link is not null)
				return slot.Link;

			adopted = slot.Adopted.Task;
		}

		// Ask for a link, then wait for one to be adopted.
		LinkWanted?.Invoke(peer_device_id);
		try
		{
			await adopted.WaitAsync(m_link_patience, cancel).ConfigureAwait(false);
		}
		catch (TimeoutException)
		{
			throw new ProtocolException("The paired machine is not connected.");
		}

		return Current(peer_device_id) ?? throw new ProtocolException("The paired machine is not connected.");
	}

	// Returns the slot for one machine, creating it on first use. Call only under m_adoption.
	private Slot SlotFor(string peer_device_id)
	{
		if (!m_slots.TryGetValue(peer_device_id, out var slot))
			m_slots[peer_device_id] = slot = new Slot();

		return slot;
	}

	// Takes the link only if it should be the surviving one for its machine. A duplicate that loses is refused rather
	// than silently replacing the link already carrying traffic. Links to other machines are never compared.
	private bool Adopt(PeerLink link, ELinkRoute route)
	{
		lock (m_adoption)
		{
			// An existing link may hold a lower rank simply because it was the only one at the time, so it yields
			// when a strictly better link appears. Equal ranks keep the existing link so traffic is not disturbed.
			var peer_device_id = link.Peer.DeviceId;
			var slot = SlotFor(peer_device_id);
			var displaced = slot.Link;
			if (displaced is not null && Rank(m_device_id, peer_device_id, route) <= Rank(m_device_id, peer_device_id, slot.Route))
				return false;

			slot.Link = link;
			slot.Route = route;
			displaced?.Dispose();

			// Release requests that were waiting for this machine, and arm the signal for the next wait.
			var adopted = slot.Adopted;
			slot.Adopted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			adopted.TrySetResult();
			return true;
		}
	}

	// Drops the link to one machine immediately, for when the user stops trusting it. Withdrawing trust alone
	// only takes effect at the next handshake, so a machine already connected would keep its link until it
	// chose to hang up.
	public void Drop(string device_id)
	{
		var link = Current(device_id);
		if (link is not null)
			Retire(link);
	}

	// Clears a link only if it is still its machine's current one, so a link that was already displaced does not
	// report its machine as disconnected on its way out.
	private void Retire(PeerLink link)
	{
		lock (m_adoption)
		{
			if (!m_slots.TryGetValue(link.Peer.DeviceId, out var slot) || !ReferenceEquals(slot.Link, link))
				return;

			slot.Link = null;
		}
		link.Dispose();
	}

	public void Dispose()
	{
		// Close every machine's link.
		PeerLink[] links;
		lock (m_adoption)
		{
			links = [.. m_slots.Values.Select(slot => slot.Link).OfType<PeerLink>()];
		}

		foreach (var link in links)
			link.Dispose();
	}
}
