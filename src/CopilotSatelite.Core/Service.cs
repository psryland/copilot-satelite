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
// accepts paired machines when they call, and calls paired machines when they do not.
//
// Every paired machine may be connected at once, each over its own link. Each machine is dialled directly, and met
// through the relay while there is a reason to reach it, independently of the others, so one machine being switched
// off never delays another.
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
	private readonly Dictionary<string, DateTimeOffset> m_wanted_until = [];
	private readonly Lock m_lock = new();
	private List<PairedPeer> m_peers;
	private CancellationTokenSource? m_reaching;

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
		m_router = new PeerRouter(store, m_grants, identity.DeviceId, launcher: this, paired: () => Paired().Select(x => x.DeviceId));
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

	// Reads the live offers from every connected paired machine.
	public Task<OffersResult> OffersAsync(CancellationToken cancel = default)
	{
		return m_host.OffersAsync(cancel);
	}

	// Connects an offer through the selected local Copilot session.
	public Task ConnectAsync(SessionRef proxy, MachineOffer offer, CancellationToken cancel = default)
	{
		ArgumentNullException.ThrowIfNull(offer);
		return m_host.ConnectAsync(proxy, offer, cancel);
	}

	// How long a newly created Copilot session is given to start and connect to the bridge.
	public static readonly TimeSpan SessionStartPatience = TimeSpan.FromSeconds(90);

	// Reads the repositories configured in the Copilot app on the paired machine 'peer', bringing its link up if needed.
	public Task<PeerProjects> RemoteProjectsAsync(PairedPeer peer, CancellationToken cancel = default)
	{
		ArgumentNullException.ThrowIfNull(peer);
		return m_router.ProjectsAsync(peer.DeviceId, cancel);
	}

	// Reads the models the Copilot app on the paired machine 'peer' can run, its preferred default first.
	public Task<IReadOnlyList<CopilotModel>> RemoteModelsAsync(PairedPeer peer, CancellationToken cancel = default)
	{
		ArgumentNullException.ThrowIfNull(peer);
		return m_router.ModelsAsync(peer.DeviceId, cancel);
	}

	// Starts a Copilot session on 'project' on the paired machine 'peer', starts a chat on this machine, and makes the
	// chat control the remote session. A null 'model' uses Copilot's default on 'peer'; this machine's chat always uses
	// its own default, because it only relays. 'progress' reports each step as it begins, so a failure can name the step.
	// A remote session already started stays offered to this machine if a later step fails.
	public async Task<ConnectedSession> LaunchRemoteAsync(PairedPeer peer, CopilotProject project, string? model, IProgress<ELaunchStep>? progress = null, CancellationToken cancel = default)
	{
		ArgumentNullException.ThrowIfNull(peer);
		ArgumentNullException.ThrowIfNull(project);

		// Refuse before creating a remote worker if this machine has no interactive caller for its controller chat.
		if (m_host.Sessions.Count == 0)
			throw new ProtocolException("Open an interactive Copilot project session or ordinary chat on this PC before starting a remote session.");

		// The worker session and its offer are created by the paired machine, which owns them.
		progress?.Report(ELaunchStep.StartingRemote);
		var offer = await m_router.LaunchAsync(peer.DeviceId, project.Id, model, cancel).ConfigureAwait(false);

		// The controller needs no repository, so it is a chat. It must connect to the bridge before it can bind.
		progress?.Report(ELaunchStep.StartingLocal);
		var prompt = $"This chat was created by Copilot Satelite to control a Copilot session on {peer.DisplayName}. Do nothing now; wait for the user's prompts.";
		var host_session_id = await m_host.SpawnAsync(new SpawnRequest(null, SessionName($"{project.Name} on {peer.DisplayName}"), prompt), cancel).ConfigureAwait(false);
		var controller = await m_host.WaitForSessionAsync(host_session_id, SessionStartPatience, cancel).ConfigureAwait(false);

		// Binding is the same step the tray's Connect performs, so the chat ends up exactly as if the user had connected it.
		progress?.Report(ELaunchStep.Connecting);
		await m_host.ConnectAsync(controller.Session, new MachineOffer(offer.ShareId, offer.Label, peer.DeviceId, peer.DisplayName), cancel).ConfigureAwait(false);
		return controller;
	}

	// Ends a session this machine controls: the other machine archives its session, control stops, and this
	// machine's controlling session is archived too. If the other machine cannot archive its session, nothing else is
	// changed, so the user can stop control on its own instead.
	public async Task EndRemoteSessionAsync(string binding_id, CancellationToken cancel = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(binding_id);
		var record = m_grants.Find(binding_id) ?? throw new ProtocolException("There is no such binding.");

		// The worker goes first, while the binding still proves this machine controls it.
		await m_router.ArchiveAsync(binding_id, cancel).ConfigureAwait(false);
		await StopControllingAsync(binding_id, cancel).ConfigureAwait(false);

		// The controlling session is archived last, after it has been told control ended.
		var controller = m_host.HostSessionIdOf(record.Binding.Proxy)
			?? throw new ProtocolException("The remote session was archived, but the controlling session here is not connected, so archive it yourself.");
		await m_host.ArchiveAsync(controller, cancel).ConfigureAwait(false);
	}

	// Lists this machine's Copilot repositories for a paired machine.
	Task<IReadOnlyList<CopilotProject>> IRemoteLaunchHandler.ProjectsAsync(CancellationToken cancel)
	{
		return m_host.RepositoriesAsync(cancel);
	}

	// Lists the models this machine's Copilot app can run, for a paired machine.
	Task<IReadOnlyList<CopilotModel>> IRemoteLaunchHandler.ModelsAsync(CancellationToken cancel)
	{
		return m_host.ModelsAsync(cancel);
	}

	// Starts a session on one of this machine's repositories and offers it to the paired machine that asked.
	// Pairing is the consent: a paired machine may already be offered any session, so no dialog is shown here.
	async Task<PeerLaunchResult> IRemoteLaunchHandler.LaunchAsync(PairedPeer requester, string project_id, string? model, CancellationToken cancel)
	{
		// Only a repository the Copilot app here already has configured may be used.
		var projects = await m_host.RepositoriesAsync(cancel).ConfigureAwait(false);
		var project = projects.FirstOrDefault(p => p.Id == project_id)
			?? throw new ProtocolException($"That repository is not configured in Copilot on {Environment.MachineName}.");

		// The new session must connect to the bridge before it can be offered.
		var prompt = $"This session was created by Copilot Satelite so {requester.DisplayName} can control it. Do nothing now; wait for tasks.";
		var host_session_id = await m_host.SpawnAsync(new SpawnRequest(project.Id, SessionName($"{project.Name} for {requester.DisplayName}"), prompt, model), cancel).ConfigureAwait(false);
		var worker = await m_host.WaitForSessionAsync(host_session_id, SessionStartPatience, cancel).ConfigureAwait(false);

		// Offer it to the machine that asked, named after the repository.
		var share = Share(worker.Session, requester.DeviceId, project.Name);
		return new PeerLaunchResult(share.ShareId, share.Label);
	}

	// Archives the session here that a paired machine controls through one of its bindings, when that machine ends it.
	// Pairing is the consent here too, but only for the asking machine's own bindings.
	async Task IRemoteLaunchHandler.ArchiveAsync(PairedPeer requester, string binding_id, CancellationToken cancel)
	{
		// The binding must be one the asking machine holds, with its worker session on this machine.
		var record = m_grants.Find(binding_id);
		if (record is null || record.PeerDeviceId != requester.DeviceId)
			throw new ProtocolException("That machine does not control such a session here.");

		var worker = m_host.HostSessionIdOf(record.Binding.Worker)
			?? throw new ProtocolException($"The controlled session on {Environment.MachineName} is not connected, so it cannot be archived from here.");
		await m_host.ArchiveAsync(worker, cancel).ConfigureAwait(false);

		// An archived session can never be controlled again, so its offer is withdrawn. The asking machine is not told
		// separately, because it stops its own control once this request succeeds.
		m_grants.Unshare(record.Binding.ShareId);
		SessionsChanged?.Invoke();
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

	// Removes authority for sessions absent from a successful app inventory, never merely for disconnected runtimes.
	public async Task ReconcileSessionsAsync(CancellationToken cancel = default)
	{
		// Peer revocations can arrive even when the local app inventory is unavailable.
		await m_host.NotifyRevocationsAsync(cancel).ConfigureAwait(false);
		var shares = m_grants.Shares.ToArray();
		var owned = shares.Select(share => share.ShareId).ToHashSet(StringComparer.Ordinal);
		var controllers = m_grants.Bindings.Where(record => record.State == EBindingState.Active && !owned.Contains(record.Binding.ShareId)).ToArray();
		if ((shares.Length == 0 && controllers.Length == 0) || m_host.Sessions.Count == 0)
			return;

		// Capture candidates before asking the app so a session created during the query is not removed by an older snapshot.
		var session_ids = await m_host.SessionIdsAsync(cancel).ConfigureAwait(false);
		foreach (var share in shares)
		{
			// A stopped runtime still appears in the app inventory and retains its offer.
			if (!session_ids.Contains(share.Worker.SessionId))
				await UnshareAsync(share.ShareId, cancel).ConfigureAwait(false);
		}
		foreach (var record in controllers)
		{
			// Removing a local controller must also end the authority it held on the paired machine.
			if (!session_ids.Contains(record.Binding.Proxy.SessionId))
				await StopControllingAsync(record.Binding.BindingId, cancel).ConfigureAwait(false);
		}

		// Connected sessions promptly restore their own model and name after their binding ends.
		await m_host.NotifyRevocationsAsync(cancel).ConfigureAwait(false);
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
		var reaching = ReachAsync(cancel);
		await Task.WhenAll(serving, listening, reaching).ConfigureAwait(false);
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

	// Reaches every paired machine, each on its own loops so a machine that is switched off, which is the normal state
	// of a laptop, never delays another. The loops restart whenever the set of paired machines changes. A link already
	// carried survives the restart, because only the attempt to reach is abandoned.
	private async Task ReachAsync(CancellationToken cancel)
	{
		while (!cancel.IsCancellationRequested)
		{
			// Run the dial and relay loops for each machine paired now until the set changes.
			var attempt = Renew(cancel);
			try
			{
				var loops = Paired().SelectMany(peer => new[] { DialPeerAsync(peer, attempt.Token, cancel), RelayPeerAsync(peer, attempt.Token, cancel) });
				await Task.WhenAll(loops).ConfigureAwait(false);
				await Task.Delay(Timeout.Infinite, attempt.Token).ConfigureAwait(false);
			}
			catch (Exception) when (!cancel.IsCancellationRequested)
			{
				// The set of paired machines changed and this round was abandoned so the new set is used.
			}
		}
	}

	// Calls one paired machine directly and keeps calling while there is no direct link to it. A relayed link does not
	// stop this, so two machines that meet through the relay move to a direct link when one becomes possible.
	private async Task DialPeerAsync(PairedPeer peer, CancellationToken attempt, CancellationToken cancel)
	{
		while (!attempt.IsCancellationRequested)
		{
			// Nothing to do while a direct link is already carried.
			if (m_router.ConnectedDirectlyTo(peer.DeviceId))
			{
				await Task.Delay(TimeSpan.FromSeconds(1), attempt).ConfigureAwait(false);
				continue;
			}

			try
			{
				await DialOnceAsync(peer, attempt, cancel).ConfigureAwait(false);
			}
			catch (Exception) when (!attempt.IsCancellationRequested)
			{
				// The machine turned out to be an impostor, or its link failed. Both are resolved by starting again.
			}

			await Task.Delay(TimeSpan.FromSeconds(1), attempt).ConfigureAwait(false);
		}
	}

	private async Task DialOnceAsync(PairedPeer peer, CancellationToken attempt, CancellationToken cancel)
	{
		// Reaching waits for a machine that is merely switched off, and gives up only if the machine that answers
		// proves to hold a different key.
		var reach = new PeerReach(m_network);
		var transport = await reach.ConnectAsync(new PeerAddress(peer.DeviceId, peer.DisplayName, DialPort), attempt).ConfigureAwait(false);
		PeerLink link;
		try
		{
			link = await PeerLink.ConnectAsync(transport, m_identity.Certificate, m_trust, peer.DisplayName, attempt).ConfigureAwait(false);
		}
		catch (Exception)
		{
			await transport.DisposeAsync().ConfigureAwait(false);
			throw;
		}

		// The link lives for the service, not the attempt, so a change to the paired set does not drop it.
		await Carried(CarryAsync(link, ELinkRoute.Dialled, cancel), attempt).ConfigureAwait(false);
	}

	// Waits for a carried link to end, or for 'attempt' to be abandoned while the link carries on. The link's own
	// failure is observed either way.
	private static async Task Carried(Task carrying, CancellationToken attempt)
	{
		// Observe a later failure, because the wait below may end first.
		_ = carrying.ContinueWith(task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
		await carrying.WaitAsync(attempt).ConfigureAwait(false);
	}

	// Meets one paired machine through the relay while there is a reason to. Machines on different networks cannot
	// reach each other's ports, so this is how they connect. It runs only on demand and only when a relay is
	// configured, so an idle machine holds no connection to the relay. Direct links still win when both exist, see
	// PeerRouter.Rank.
	private async Task RelayPeerAsync(PairedPeer peer, CancellationToken attempt, CancellationToken cancel)
	{
		while (!attempt.IsCancellationRequested)
		{
			// Check about once a second for a reason to use the relay.
			var relay = m_relay;
			if (relay is null || m_router.ConnectedTo(peer.DeviceId) || !RelayWanted(peer.DeviceId))
			{
				await Task.Delay(TimeSpan.FromSeconds(1), m_time, attempt).ConfigureAwait(false);
				continue;
			}

			try
			{
				await RelayOnceAsync(relay, peer, attempt, cancel).ConfigureAwait(false);
			}
			catch (RelayRefusedException) when (!attempt.IsCancellationRequested)
			{
				// A refused token will stay refused until someone enters a new one, which replaces the relay and ends
				// this wait early. Retrying sooner would only add refused requests to the relay owner's bill.
				await WaitForRelayChangeAsync(relay, RefusedBackoff, attempt).ConfigureAwait(false);
			}
			catch (Exception) when (!attempt.IsCancellationRequested)
			{
				// The relay may be unreachable, or the other machine did not arrive in time. Pause so a relay
				// that is down is not hammered, then look again.
				await Task.Delay(TimeSpan.FromSeconds(5), m_time, attempt).ConfigureAwait(false);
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

	private async Task RelayOnceAsync(RelayEndpoint relay, PairedPeer peer, CancellationToken attempt, CancellationToken cancel)
	{
		// Wait a bounded time for the other machine, so a change of plan, such as a direct link appearing, is noticed.
		Stream pipe;
		using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(attempt))
		{
			waiting.CancelAfter(TimeSpan.FromSeconds(60));
			pipe = await RelayLink.ConnectAsync(relay, peer.RelayKey, waiting.Token).ConfigureAwait(false);
		}

		// Run the same pinned mutual TLS as a direct link, so the relay carries only ciphertext. The lower device id
		// takes the client role so the two ends never both try to be the server.
		PeerLink link;
		try
		{
			var we_are_lower = string.CompareOrdinal(m_identity.DeviceId, peer.DeviceId) < 0;
			link = we_are_lower
				? await PeerLink.ConnectAsync(pipe, m_identity.Certificate, m_trust, peer.DisplayName, attempt).ConfigureAwait(false)
				: await PeerLink.AcceptAsync(pipe, m_identity.Certificate, m_trust, attempt).ConfigureAwait(false);
		}
		catch (Exception)
		{
			await pipe.DisposeAsync().ConfigureAwait(false);
			throw;
		}

		// The link lives for the service, not the attempt, so a change to the paired set does not drop it.
		await Carried(CarryAsync(link, ELinkRoute.Relayed, cancel), attempt).ConfigureAwait(false);
	}

	// Whether there is a reason to meet one paired machine through the relay: something is offered to it, a
	// connection with it is in use, or a request for it was made recently.
	private bool RelayWanted(string device_id)
	{
		// Shares and active bindings need the link to deliver work; a recent request needs it to be answered.
		if (m_grants.Shares.Any(x => x.PeerDeviceId == device_id) || m_grants.Bindings.Any(x => x.State == EBindingState.Active && x.PeerDeviceId == device_id))
			return true;

		lock (m_lock)
		{
			return m_wanted_until.TryGetValue(device_id, out var until) && m_time.GetUtcNow() < until;
		}
	}

	// Notes that a request needs one paired machine, which brings the relay into use for it for a while.
	private void Want(string device_id)
	{
		// Extend rather than replace, so the window always runs from the latest request.
		lock (m_lock)
		{
			m_wanted_until[device_id] = m_time.GetUtcNow() + WantedFor;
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

	// Abandons the round of reaching in progress so the next one sees the machines that are paired now.
	private void Redial()
	{
		lock (m_lock)
		{
			m_reaching?.Cancel();
		}
	}

	private CancellationTokenSource Renew(CancellationToken cancel)
	{
		lock (m_lock)
		{
			m_reaching?.Dispose();
			m_reaching = CancellationTokenSource.CreateLinkedTokenSource(cancel);
			return m_reaching;
		}
	}

	public void Dispose()
	{
		lock (m_lock)
		{
			m_reaching?.Dispose();
			m_reaching = null;
		}

		m_host.Dispose();
		m_router.Dispose();
		m_store.Dispose();
	}
}
