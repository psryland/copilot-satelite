using System.Net;
using System.Net.Sockets;

namespace CopilotSatelite.Core;

// The steps of starting a remote session, in order, reported so the person waiting can see which one is slow or failed.
public enum ELaunchStep
{
	StartingRemote,
	StartingLocal,
	Connecting,
}

// The bridge for one machine, assembled and running: it serves the sessions that connect over the local pipe,
// accepts the paired machine when it calls, and calls the paired machine when it does not.
//
// One machine talks to one other machine at a time. That is the shape of the bridge underneath, which carries a
// single peer link and reports a single connected device, and it matches what this is for: a desktop and a
// laptop. Several machines may be paired and any of them may be the one that connects, but they do not all
// connect at once, and a second machine calling while one is connected is turned away rather than queued.
public sealed class BridgeService : IDisposable, IRemoteLaunchHandler
{
	private readonly MachineIdentity m_identity;
	private readonly Store m_store;
	private readonly GrantBook m_grants;
	private readonly BootstrapRegistry m_registry = new();
	private readonly PeerTrust m_trust = new();
	private readonly PeerRouter m_router;
	private readonly BridgeHost m_host;
	private readonly LocalEndpoint m_endpoint;
	private readonly INetwork m_network;
	private volatile RelayEndpoint? m_relay;
	private readonly TimeProvider m_time;
	private readonly Dictionary<string, EPeerPresence> m_presence = [];
	private readonly Lock m_lock = new();
	private List<PairedPeer> m_peers;
	private CancellationTokenSource? m_dialling;
	private DateTimeOffset m_wanted_until;

	// How long a request for the paired machine keeps the relay in use after it is made, so the follow-up a user
	// makes straight after browsing offers does not have to wait for the relay again.
	public static readonly TimeSpan WantedFor = TimeSpan.FromMinutes(2);

	// How long the relay is left alone after it refuses this machine's token, unless the relay settings change.
	public static readonly TimeSpan RefusedBackoff = TimeSpan.FromMinutes(10);

	// The relay used to reach paired machines on other networks, or null to use direct links only. Changing it takes
	// effect at the next relay attempt; a link already open through the old relay stays open until it ends.
	public RelayEndpoint? Relay
	{
		get
		{
			return m_relay;
		}
		set
		{
			m_relay = value;
		}
	}

	public BridgeService(MachineIdentity identity, Store store, IEnumerable<PairedPeer> peers, string pipe_name, int port = Protocol.PeerPort, INetwork? network = null, RelayEndpoint? relay = null, TimeProvider? time = null)
	{
		ArgumentNullException.ThrowIfNull(identity);
		ArgumentNullException.ThrowIfNull(store);
		ArgumentException.ThrowIfNullOrWhiteSpace(pipe_name);

		m_identity = identity;
		m_store = store;
		m_grants = new GrantBook(store);
		m_network = network ?? new SystemNetwork();
		m_relay = relay;
		m_time = time ?? TimeProvider.System;
		m_peers = [.. peers];
		m_router = new PeerRouter(store, m_grants, identity.DeviceId, launcher: this);
		m_host = new BridgeHost(store, m_grants, m_router);
		m_endpoint = new LocalEndpoint(pipe_name, m_registry);
		Port = port;
		DialPort = port;

		foreach (var peer in m_peers)
			m_trust.Pair(peer);

		m_host.SessionsChanged += () => SessionsChanged?.Invoke();
		m_router.LinkWanted += Want;
	}

	public int Port { get; private set; }

	// The port paired machines are called on. Both machines run the same application, so this is the same port
	// this one listens on; it is settable separately only so two bridges can be run on one machine under a test.
	public int DialPort { get; set; }

	public Store Store => m_store;
	public GrantBook Grants => m_grants;

	// The sessions connected right now, which are the ones that can be offered to a machine.
	public IReadOnlyCollection<ConnectedSession> Sessions => m_host.Sessions;

	// The sessions currently offered to a machine.
	public IReadOnlyCollection<Share> Shares => m_grants.Shares;

	// The machines this one trusts.
	public IReadOnlyCollection<PairedPeer> Peers => Paired();

	// Raised when a machine connects or drops, so the tray can say so without polling.
	public event Action? PresenceChanged;

	// Raised when a session connects or disconnects, so the tray offers what is actually there.
	public event Action? SessionsChanged;

	// Reads the live offers from the connected paired machine.
	public Task<OffersResult> OffersAsync(CancellationToken cancel = default)
	{
		return m_host.OffersAsync(cancel);
	}

	// Connects an offer through the selected local Copilot session.
	public Task ConnectAsync(SessionRef proxy, PeerOffer offer, string peer_name, CancellationToken cancel = default)
	{
		ArgumentNullException.ThrowIfNull(offer);
		ArgumentException.ThrowIfNullOrWhiteSpace(peer_name);
		return m_host.ConnectAsync(proxy, offer, peer_name, cancel);
	}

	// How long a newly created Copilot session is given to start and connect to the bridge.
	public static readonly TimeSpan SessionStartPatience = TimeSpan.FromSeconds(90);

	// Reads the repositories configured in the Copilot app on the connected paired machine.
	public Task<PeerProjects> RemoteProjectsAsync(CancellationToken cancel = default)
	{
		return m_router.ProjectsAsync(cancel);
	}

	// Starts a Copilot session on 'project' on the paired machine 'peer', starts a chat on this machine, and makes the
	// chat control the remote session. 'progress' reports each step as it begins, so a failure can name the step.
	// A remote session already started stays offered to this machine if a later step fails.
	public async Task<ConnectedSession> LaunchRemoteAsync(PairedPeer peer, CopilotProject project, IProgress<ELaunchStep>? progress = null, CancellationToken cancel = default)
	{
		ArgumentNullException.ThrowIfNull(peer);
		ArgumentNullException.ThrowIfNull(project);

		// The worker session and its offer are created by the paired machine, which owns them.
		progress?.Report(ELaunchStep.StartingRemote);
		var offer = await m_router.LaunchAsync(peer, project.Id, cancel).ConfigureAwait(false);

		// The controller needs no repository, so it is a chat. It must connect to the bridge before it can bind.
		progress?.Report(ELaunchStep.StartingLocal);
		var prompt = $"This chat was created by Copilot Satelite to control a Copilot session on {peer.DisplayName}. Do nothing now; wait for the user's prompts.";
		var host_session_id = await m_host.SpawnAsync(new SpawnRequest(null, SessionName($"{project.Name} on {peer.DisplayName}"), prompt), cancel).ConfigureAwait(false);
		var controller = await m_host.WaitForSessionAsync(host_session_id, SessionStartPatience, cancel).ConfigureAwait(false);

		// Binding is the same step the tray's Connect performs, so the chat ends up exactly as if the user had connected it.
		progress?.Report(ELaunchStep.Connecting);
		await m_host.ConnectAsync(controller.Session, new PeerOffer(offer.ShareId, offer.Label), peer.DisplayName, cancel).ConfigureAwait(false);
		return controller;
	}

	// Lists this machine's Copilot repositories for a paired machine.
	Task<IReadOnlyList<CopilotProject>> IRemoteLaunchHandler.ProjectsAsync(CancellationToken cancel)
	{
		return m_host.RepositoriesAsync(cancel);
	}

	// Starts a session on one of this machine's repositories and offers it to the paired machine that asked.
	// Pairing is the consent: a paired machine may already be offered any session, so no dialog is shown here.
	async Task<PeerLaunchResult> IRemoteLaunchHandler.LaunchAsync(PairedPeer requester, string project_id, CancellationToken cancel)
	{
		// Only a repository the Copilot app here already has configured may be used.
		var projects = await m_host.RepositoriesAsync(cancel).ConfigureAwait(false);
		var project = projects.FirstOrDefault(p => p.Id == project_id)
			?? throw new ProtocolException($"That repository is not configured in Copilot on {Environment.MachineName}.");

		// The new session must connect to the bridge before it can be offered.
		var prompt = $"This session was created by Copilot Satelite so {requester.DisplayName} can control it. Do nothing now; wait for tasks.";
		var host_session_id = await m_host.SpawnAsync(new SpawnRequest(project.Id, SessionName($"{project.Name} for {requester.DisplayName}"), prompt), cancel).ConfigureAwait(false);
		var worker = await m_host.WaitForSessionAsync(host_session_id, SessionStartPatience, cancel).ConfigureAwait(false);

		// Offer it to the machine that asked, named after the repository.
		var share = Share(worker.Session, requester.DeviceId, project.Name);
		return new PeerLaunchResult(share.ShareId, share.Label);
	}

	// A Copilot session name within the app's 40 character limit.
	private static string SessionName(string name)
	{
		const int max_length = 40;
		return name.Length <= max_length ? name : name[..max_length].TrimEnd();
	}

	// Mints the token one session presents when its extension connects. The token is what proves which session
	// a connection is; the pipe's own restriction only proves it belongs to this user.
	public BootstrapToken Register(SessionRef session)
	{
		return m_registry.Issue(session);
	}

	// Offers one connected session to one paired machine, under a label the other end will display.
	//
	// Both restrictions are the point of the feature rather than convenience checks. A machine that is not
	// paired has no key to authenticate with, so a share naming it could never be used and would only sit in
	// the menu looking like access that had been granted. A session that is not connected has no generation
	// that can be handed work, and offering one would name a generation that no longer exists.
	public Share Share(SessionRef worker, string peer_device_id, string label)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(peer_device_id);
		ArgumentException.ThrowIfNullOrWhiteSpace(label);

		if (!Paired().Any(p => p.DeviceId == peer_device_id))
			throw new ProtocolException("A session can only be offered to a machine this one has paired with.");

		if (!m_host.Sessions.Any(session => session.Session == worker))
			throw new ProtocolException("A session can only be offered while it is connected.");

		var share = m_grants.CreateShare(worker, peer_device_id, label);
		SessionsChanged?.Invoke();
		return share;
	}

	// Updates the presentation name of an existing offer without replacing its authority identity.
	public bool RenameShare(string share_id, string label)
	{
		// A label change is immediately visible to later peer offer requests.
		return m_grants.RenameShare(share_id, label);
	}

	// Withdraws an offer. Any binding derived from it is fenced, so a machine already working through it
	// cannot carry on with authority the offer no longer grants.
	public async Task UnshareAsync(string share_id, CancellationToken cancel = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(share_id);
		var revoked = m_grants.Unshare(share_id);
		foreach (var binding in revoked)
			await m_router.RevokeAsync(binding.BindingId, "share_revoked", cancel).ConfigureAwait(false);

		SessionsChanged?.Invoke();
	}

	// Ends this machine's control of a session on another machine. The peer is told so its session is free to be
	// controlled again; a peer that cannot be reached learns of it when the link resumes.
	public async Task StopControllingAsync(string binding_id, CancellationToken cancel = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(binding_id);
		m_grants.Revoke(binding_id, "control_stopped");
		await m_router.RevokeAsync(binding_id, "control_stopped", cancel).ConfigureAwait(false);
		SessionsChanged?.Invoke();
	}

	// What can honestly be said about each machine right now.
	public IReadOnlyDictionary<string, EPeerPresence> Presence()
	{
		lock (m_lock)
		{
			return new Dictionary<string, EPeerPresence>(m_presence);
		}
	}

	// Starts trusting a newly paired machine. Dialling restarts so the new machine is tried immediately rather
	// than after however long the current wait happens to be.
	public void Pair(PairedPeer peer)
	{
		ArgumentNullException.ThrowIfNull(peer);
		lock (m_lock)
		{
			m_peers = [.. MachineBook.With(m_peers, peer)];
			m_trust.Pair(peer);
		}

		Redial();
	}

	// Stops trusting a machine. Trust is withdrawn first so a handshake already in flight cannot complete, and
	// the live link is then dropped: forgetting a machine must not depend on that machine cooperating.
	public void Forget(string device_id)
	{
		lock (m_lock)
		{
			m_peers = [.. m_peers.Where(p => p.DeviceId != device_id)];
			m_trust.Forget(device_id);
			m_presence.Remove(device_id);
		}

		m_grants.RevokePeer(device_id, "machine_forgotten");
		m_router.Drop(device_id);
		Redial();
		PresenceChanged?.Invoke();

		// Forgetting a machine takes away everything offered to it, so the offers in the menu must be redrawn
		// as well as the machines.
		SessionsChanged?.Invoke();
	}

	// Runs until cancelled. The loops are independent: a machine that cannot be reached must not stop local
	// sessions being served, and a session that misbehaves must not cost the machine its peer link.
	public async Task RunAsync(CancellationToken cancel)
	{
		var serving = ServeLocalAsync(cancel);
		var listening = ListenAsync(cancel);
		var dialling = DialAsync(cancel);
		var relaying = RelayAsync(cancel);
		await Task.WhenAll(serving, listening, dialling, relaying).ConfigureAwait(false);
	}

	// Accepts session connections forever. Each is served on its own task, because a session stays connected for
	// as long as it lives and waiting for one would mean never accepting the next.
	private async Task ServeLocalAsync(CancellationToken cancel)
	{
		while (!cancel.IsCancellationRequested)
		{
			var pipe = m_endpoint.CreateListener();
			try
			{
				var connection = await m_endpoint.AcceptAsync(pipe, cancel).ConfigureAwait(false);
				_ = ServeOneAsync(connection, cancel);
			}
			catch (Exception) when (!cancel.IsCancellationRequested)
			{
				// A connection that fails to identify itself is refused and forgotten. The listener is rebuilt
				// rather than reused, so one rejected caller cannot leave the endpoint unusable.
				await pipe.DisposeAsync().ConfigureAwait(false);
			}
		}
	}

	private async Task ServeOneAsync(LocalConnection connection, CancellationToken cancel)
	{
		try
		{
			await m_host.ServeAsync(connection, cancel).ConfigureAwait(false);
		}
		catch (Exception) when (!cancel.IsCancellationRequested)
		{
			// A session that dies takes nothing durable with it: its queued work stays in the store and its
			// outstanding deliveries are already recorded as unknown by the host.
		}
	}

	// Answers machines that call this one. The port is open only while at least one machine is paired, so a
	// machine that has never been paired is not reachable at all.
	private async Task ListenAsync(CancellationToken cancel)
	{
		while (!cancel.IsCancellationRequested)
		{
			if (Paired().Count == 0)
			{
				await Task.Delay(TimeSpan.FromSeconds(1), cancel).ConfigureAwait(false);
				continue;
			}

			using var listener = new PeerListener(new IPEndPoint(IPAddress.Any, Port));
			try
			{
				listener.Start();

				// A port of zero asks the system to choose one, which a test needs in order to run without
				// claiming the real port. Recording it is what lets the caller find out which one it got.
				Port = listener.Endpoint.Port;

				while (!cancel.IsCancellationRequested && Paired().Count != 0)
				{
					var transport = await listener.AcceptAsync(cancel).ConfigureAwait(false);
					_ = AnswerAsync(transport, cancel);
				}
			}
			catch (Exception) when (!cancel.IsCancellationRequested)
			{
				// The port may be held by something else, including a copy of this application that is still
				// shutting down. Waiting and trying again is better than giving up for the life of the process.
				await Task.Delay(TimeSpan.FromSeconds(5), cancel).ConfigureAwait(false);
			}
		}
	}

	private async Task AnswerAsync(Stream transport, CancellationToken cancel)
	{
		try
		{
			var link = await PeerLink.AcceptAsync(transport, m_identity.Certificate, m_trust, cancel).ConfigureAwait(false);
			await CarryAsync(link, ELinkRoute.Answered, cancel).ConfigureAwait(false);
		}
		catch (Exception) when (!cancel.IsCancellationRequested)
		{
			// Something called and could not prove it was a machine this one has paired with.
			await transport.DisposeAsync().ConfigureAwait(false);
		}
	}

	// Calls the paired machine and keeps calling. A machine that is switched off is the normal state of a
	// laptop, so this waits for it rather than reporting it.
	private async Task DialAsync(CancellationToken cancel)
	{
		while (!cancel.IsCancellationRequested)
		{
			var attempt = Renew(cancel);
			try
			{
				await DialOnceAsync(attempt.Token).ConfigureAwait(false);
			}
			catch (Exception) when (!cancel.IsCancellationRequested)
			{
				// Either the machine turned out to be an impostor, or the set of paired machines changed and
				// this round was abandoned so the new set is used. Both are resolved by starting again.
			}

			if (!cancel.IsCancellationRequested)
				await Task.Delay(TimeSpan.FromSeconds(1), cancel).ConfigureAwait(false);
		}
	}

	private async Task DialOnceAsync(CancellationToken cancel)
	{
		// Only one machine is dialled, because only one link is carried. It is the lowest identifier rather
		// than an arbitrary one so both machines make the same choice and do not sit waiting for each other.
		// The others are not unreachable: any paired machine may still call this one and be answered.
		var peer = Paired().OrderBy(p => p.DeviceId, StringComparer.Ordinal).FirstOrDefault();
		if (peer is null || m_router.ConnectedDirectly)
			return;

		// Reaching waits for a machine that is merely switched off, which is the normal state of a laptop, and
		// gives up only if the machine that answers proves to hold a different key. A relayed link does not stop
		// this, so two machines that meet through the relay move to a direct link when one becomes possible.
		var reach = new PeerReach(m_network);
		var transport = await reach.ConnectAsync(new PeerAddress(peer.DeviceId, peer.DisplayName, DialPort), cancel).ConfigureAwait(false);
		try
		{
			var link = await PeerLink.ConnectAsync(transport, m_identity.Certificate, m_trust, peer.DisplayName, cancel).ConfigureAwait(false);
			await CarryAsync(link, ELinkRoute.Dialled, cancel).ConfigureAwait(false);
		}
		catch (Exception)
		{
			await transport.DisposeAsync().ConfigureAwait(false);
			throw;
		}
	}

	// Meets the paired machine through the relay while there is a reason to. Machines on different networks cannot
	// reach each other's ports, so this is how they connect. It runs only on demand and only when a relay is
	// configured, so an idle machine holds no connection to the relay. Direct links still win when both exist, see
	// PeerRouter.Rank.
	private async Task RelayAsync(CancellationToken cancel)
	{
		while (!cancel.IsCancellationRequested)
		{
			// Check about once a second for a reason to use the relay.
			var relay = m_relay;
			var peer = Paired().OrderBy(p => p.DeviceId, StringComparer.Ordinal).FirstOrDefault();
			if (relay is null || peer is null || m_router.Connected || !RelayWanted())
			{
				await Task.Delay(TimeSpan.FromSeconds(1), m_time, cancel).ConfigureAwait(false);
				continue;
			}

			try
			{
				await RelayOnceAsync(relay, peer, cancel).ConfigureAwait(false);
			}
			catch (RelayRefusedException) when (!cancel.IsCancellationRequested)
			{
				// A refused token will stay refused until someone enters a new one, which replaces the relay and ends
				// this wait early. Retrying sooner would only add refused requests to the relay owner's bill.
				await WaitForRelayChangeAsync(relay, RefusedBackoff, cancel).ConfigureAwait(false);
			}
			catch (Exception) when (!cancel.IsCancellationRequested)
			{
				// The relay may be unreachable, or the other machine did not arrive in time. Pause so a relay
				// that is down is not hammered, then look again.
				await Task.Delay(TimeSpan.FromSeconds(5), m_time, cancel).ConfigureAwait(false);
			}
		}
	}

	// Waits until the configured relay is replaced or the time runs out.
	private async Task WaitForRelayChangeAsync(RelayEndpoint relay, TimeSpan limit, CancellationToken cancel)
	{
		// Polling once a second is enough for a settings change made by a person.
		var until = m_time.GetUtcNow() + limit;
		while (ReferenceEquals(m_relay, relay) && m_time.GetUtcNow() < until)
			await Task.Delay(TimeSpan.FromSeconds(1), m_time, cancel).ConfigureAwait(false);
	}

	private async Task RelayOnceAsync(RelayEndpoint relay, PairedPeer peer, CancellationToken cancel)
	{
		// Wait a bounded time for the other machine, so a change of plan, such as a direct link appearing, is noticed.
		Stream pipe;
		using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancel))
		{
			waiting.CancelAfter(TimeSpan.FromSeconds(60));
			pipe = await RelayLink.ConnectAsync(relay, peer.RelayKey, waiting.Token).ConfigureAwait(false);
		}

		// Run the same pinned mutual TLS as a direct link, so the relay carries only ciphertext. The lower device id
		// takes the client role so the two ends never both try to be the server.
		try
		{
			var we_are_lower = string.CompareOrdinal(m_identity.DeviceId, peer.DeviceId) < 0;
			var link = we_are_lower
				? await PeerLink.ConnectAsync(pipe, m_identity.Certificate, m_trust, peer.DisplayName, cancel).ConfigureAwait(false)
				: await PeerLink.AcceptAsync(pipe, m_identity.Certificate, m_trust, cancel).ConfigureAwait(false);

			await CarryAsync(link, ELinkRoute.Relayed, cancel).ConfigureAwait(false);
		}
		catch (Exception)
		{
			await pipe.DisposeAsync().ConfigureAwait(false);
			throw;
		}
	}

	// Whether there is a reason to meet the paired machine through the relay: something is offered to it, a
	// connection through it is in use, or a request for it was made recently.
	private bool RelayWanted()
	{
		// Shares and active bindings need the link to deliver work; a recent request needs it to be answered.
		if (m_grants.Shares.Count != 0 || m_grants.Bindings.Any(x => x.State == EBindingState.Active))
			return true;

		lock (m_lock)
		{
			return m_time.GetUtcNow() < m_wanted_until;
		}
	}

	// Notes that a request needs the paired machine, which brings the relay into use for a while.
	private void Want()
	{
		// Extend rather than replace, so the window always runs from the latest request.
		lock (m_lock)
		{
			m_wanted_until = m_time.GetUtcNow() + WantedFor;
		}
	}

	// Carries one link for as long as it lasts, and tells the tray when it starts and stops. Presence is recorded
	// around the link rather than from the router so a machine is reported absent the moment its link ends.
	private async Task CarryAsync(PeerLink link, ELinkRoute route, CancellationToken cancel)
	{
		var device_id = link.Peer.DeviceId;
		Note(device_id, EPeerPresence.Connected);
		try
		{
			await m_router.ServeAsync(link, route, m_host.AcceptFromPeerAsync, cancel).ConfigureAwait(false);
		}
		finally
		{
			// Both machines can authenticate simultaneous links before they select the same survivor. A
			// discarded duplicate must not overwrite the presence reported by the link still carrying traffic.
			if (!m_router.ConnectedTo(device_id))
				Note(device_id, EPeerPresence.Absent);
		}
	}

	private void Note(string device_id, EPeerPresence presence)
	{
		lock (m_lock)
		{
			// A machine forgotten while its link was open has no presence to report, and re-adding one here
			// would put a row back in the menu for a machine that is no longer trusted.
			if (!m_peers.Any(p => p.DeviceId == device_id))
				return;

			m_presence[device_id] = presence;
		}

		PresenceChanged?.Invoke();
	}

	private List<PairedPeer> Paired()
	{
		lock (m_lock)
		{
			return [.. m_peers];
		}
	}

	// Abandons the round of dialling in progress so the next one sees the machines that are paired now.
	private void Redial()
	{
		lock (m_lock)
		{
			m_dialling?.Cancel();
		}
	}

	private CancellationTokenSource Renew(CancellationToken cancel)
	{
		lock (m_lock)
		{
			m_dialling?.Dispose();
			m_dialling = CancellationTokenSource.CreateLinkedTokenSource(cancel);
			return m_dialling;
		}
	}

	public void Dispose()
	{
		lock (m_lock)
		{
			m_dialling?.Dispose();
			m_dialling = null;
		}

		m_host.Dispose();
		m_router.Dispose();
		m_store.Dispose();
	}
}
