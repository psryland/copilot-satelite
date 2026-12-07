using System.Net;
using System.Net.Sockets;
using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

// Two whole bridges, each assembled the way the tray assembles one, talking to each other over a real
// connection. The unit tests prove the parts; these prove that starting the service is enough to make a machine
// reachable, and that stopping trusting a machine actually stops it.
public sealed class ServiceTests : IDisposable
{
	private readonly CancellationTokenSource m_cancel = new(TimeSpan.FromSeconds(60));
	private readonly List<string> m_paths = [];
	private readonly List<BridgeService> m_services = [];

	private readonly MachineIdentity m_desktop = new("desktop", "127.0.0.1", DeviceIdentity.Create("desktop"));
	private readonly MachineIdentity m_laptop = new("laptop", "127.0.0.1", DeviceIdentity.Create("laptop"));

	// The machines are named by address rather than by hostname so the test reaches the loopback interface
	// instead of depending on this machine's name resolving to something a test can answer on.
	private PairedPeer AsPeer(MachineIdentity machine)
	{
		return new PairedPeer(machine.DeviceId, machine.Fingerprint, machine.DisplayName, new string('f', 64));
	}

	private Store NewStore()
	{
		var path = Path.Combine(Path.GetTempPath(), $"satelite-{Ids.New()}.db");
		m_paths.Add(path);
		return new Store(path);
	}

	// A port nothing is using. Asking the system for one and letting it go is racy in principle, but the window
	// is tiny and the alternative is a fixed port that collides with a real installation.
	private static int FreePort()
	{
		using var probe = new TcpListener(IPAddress.Loopback, 0);
		probe.Start();
		var port = ((IPEndPoint)probe.LocalEndpoint).Port;
		probe.Stop();
		return port;
	}

	private BridgeService NewService(MachineIdentity machine, IEnumerable<PairedPeer> peers, int port, int dial_port, string? pipe_name = null, RelayEndpoint? relay = null)
	{
		var service = new BridgeService(machine, NewStore(), peers, pipe_name ?? $@"satelite-test-{Ids.New()}", port, relay: relay)
		{
			DialPort = dial_port,
		};

		m_services.Add(service);
		return service;
	}

	// Both machines run and each can reach the other, which is what a pair of tray applications amounts to.
	private (BridgeService desktop, BridgeService laptop) Pair()
	{
		var (desktop, laptop, _, _) = PairWithPipes();
		return (desktop, laptop);
	}

	private (BridgeService desktop, BridgeService laptop, string desktop_pipe, string laptop_pipe) PairWithPipes()
	{
		var desktop_port = FreePort();
		var laptop_port = FreePort();
		var desktop_pipe = $@"satelite-test-{Ids.New()}";
		var laptop_pipe = $@"satelite-test-{Ids.New()}";

		var desktop = NewService(m_desktop, [AsPeer(m_laptop)], desktop_port, laptop_port, desktop_pipe);
		var laptop = NewService(m_laptop, [AsPeer(m_desktop)], laptop_port, desktop_port, laptop_pipe);

		_ = desktop.RunAsync(m_cancel.Token);
		_ = laptop.RunAsync(m_cancel.Token);
		return (desktop, laptop, desktop_pipe, laptop_pipe);
	}

	// Returns a session after its bridge registration, not merely after the client has written its greeting.
	private async Task<FakeSession> JoinAsync(BridgeService service, string pipe_name, SessionRef session)
	{
		// The client's greeting write can finish before the bridge has added the session to its connected set.
		var token = service.Register(session);
		var client = await FakeSession.ConnectAsync(pipe_name, token.Secret, m_cancel.Token);
		Assert.True(await Until(() => service.Sessions.Any(connected => connected.Session == session), TimeSpan.FromSeconds(10)), "The session never registered with its bridge.");
		return client;
	}

	// Polls rather than waits on an event, because the thing being waited for is the product of several loops
	// and an event would have to be added to the product purely so a test could observe it.
	private static async Task<bool> Until(Func<bool> settled, TimeSpan timeout)
	{
		var deadline = DateTime.UtcNow + timeout;
		while (DateTime.UtcNow < deadline)
		{
			if (settled())
				return true;

			await Task.Delay(50);
		}

		return settled();
	}

	private static bool Connected(BridgeService service, string device_id)
	{
		return service.Presence().GetValueOrDefault(device_id) == EPeerPresence.Connected;
	}

	[Fact]
	public async Task Two_machines_that_have_paired_find_each_other_without_being_told_to()
	{
		var (desktop, laptop) = Pair();

		Assert.True(await Until(() => Connected(desktop, "laptop"), TimeSpan.FromSeconds(30)), "The desktop never saw the laptop.");
		Assert.True(await Until(() => Connected(laptop, "desktop"), TimeSpan.FromSeconds(30)), "The laptop never saw the desktop.");
	}

	// Removal confirmed by the app must withdraw the offer, fence both ends, and notify a connected controller.
	[Fact]
	public async Task Reconciliation_removes_a_missing_worker_and_notifies_its_controller()
	{
		// An offline worker represents a session whose extension has already disappeared.
		var (desktop, laptop, desktop_pipe, laptop_pipe) = PairWithPipes();
		Assert.True(await Until(() => Connected(desktop, "laptop") && Connected(laptop, "desktop"), TimeSpan.FromSeconds(30)));
		var reader = Make.Session();
		var worker = Make.Session();
		var proxy = Make.Session();
		using var app = await JoinAsync(desktop, desktop_pipe, reader);
		using var controller = await JoinAsync(laptop, laptop_pipe, proxy);
		var share = desktop.Grants.CreateShare(worker, "laptop", "Worker");
		var binding = desktop.Grants.Bind(share.ShareId, proxy);
		laptop.Grants.Adopt(binding, "desktop", "Worker");

		// A complete inventory confirms that the worker is no longer an app session.
		var checking = desktop.ReconcileSessionsAsync(m_cancel.Token);
		var query = await app.ReadAsync(m_cancel.Token);
		Assert.Equal(EControlKind.SessionInventory, query.Kind);
		await app.SendAsync(EControlKind.Result, query.CorrelationId, new SessionInventoryResult([reader.SessionId]), m_cancel.Token);
		await checking;
		Assert.Empty(desktop.Store.LoadShares());
		Assert.Equal(EBindingState.Revoked, desktop.Grants.Find(binding.BindingId)!.State);
		Assert.Equal(EBindingState.Revoked, laptop.Grants.Find(binding.BindingId)!.State);

		// The controller learns of the persisted peer revocation without submitting another prompt.
		var notifying = laptop.ReconcileSessionsAsync(m_cancel.Token);
		var notice = await controller.ReadAsync(m_cancel.Token);
		Assert.Equal(EControlKind.BindingEnded, notice.Kind);
		Assert.Equal(new BindingEndedNotice(binding.BindingId, "share_revoked"), Control.Read<BindingEndedNotice>(notice));
		await controller.SendAsync(EControlKind.Failure, notice.CorrelationId, new FailureResult("The handler is still starting"), m_cancel.Token);
		await Assert.ThrowsAsync<ProtocolException>(async () => await notifying);

		// A failed acknowledgement must not consume the notice for this connection.
		var retrying = laptop.ReconcileSessionsAsync(m_cancel.Token);
		var retry = await controller.ReadAsync(m_cancel.Token);
		Assert.Equal(new BindingEndedNotice(binding.BindingId, "share_revoked"), Control.Read<BindingEndedNotice>(retry));
		await controller.SendAsync(EControlKind.Result, retry.CorrelationId, new AcknowledgedResult(binding.BindingId), m_cancel.Token);
		await retrying;
		await laptop.ReconcileSessionsAsync(m_cancel.Token);
	}

	// A missing local creator must be reported before any remote worker is created.
	[Fact]
	public async Task Remote_launch_requires_a_local_interactive_session_before_contacting_the_peer()
	{
		// Neither machine has a local runtime available to create sessions.
		var (desktop, _) = Pair();
		var error = await Assert.ThrowsAsync<ProtocolException>(() => desktop.LaunchRemoteAsync(AsPeer(m_laptop), new CopilotProject("project", "Repository", null), null, cancel: m_cancel.Token));
		Assert.Contains("on this PC", error.Message);
		Assert.Empty(desktop.Grants.Shares);
	}

	// A stopped runtime still listed by the app retains its authority, and newer offers are outside an older query.
	[Fact]
	public async Task Reconciliation_preserves_a_disconnected_worker_and_offers_created_during_the_query()
	{
		// Only the inventory reader has a running extension.
		var (desktop, _, desktop_pipe, _) = PairWithPipes();
		var reader = Make.Session();
		var worker = Make.Session();
		using var app = await JoinAsync(desktop, desktop_pipe, reader);
		var share = desktop.Grants.CreateShare(worker, "laptop", "Stopped worker");
		var binding = desktop.Grants.Bind(share.ShareId, Make.Session());

		// A newer session must not be revoked by an inventory request that started before its offer existed.
		var checking = desktop.ReconcileSessionsAsync(m_cancel.Token);
		var query = await app.ReadAsync(m_cancel.Token);
		var newer = desktop.Grants.CreateShare(Make.Session(), "laptop", "Newer worker");
		await app.SendAsync(EControlKind.Result, query.CorrelationId, new SessionInventoryResult([reader.SessionId, worker.SessionId]), m_cancel.Token);
		await checking;
		Assert.Contains(desktop.Grants.Shares, candidate => candidate.ShareId == share.ShareId);
		Assert.Contains(desktop.Grants.Shares, candidate => candidate.ShareId == newer.ShareId);
		Assert.Equal(EBindingState.Active, desktop.Grants.Find(binding.BindingId)!.State);
	}

	// Failed and incomplete app responses are not evidence that a worker was removed.
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Reconciliation_preserves_authority_when_the_inventory_cannot_be_verified(bool fail)
	{
		// Keep a standing offer while the app cannot provide a usable inventory.
		var (desktop, _, desktop_pipe, _) = PairWithPipes();
		var reader = Make.Session();
		using var app = await JoinAsync(desktop, desktop_pipe, reader);
		var share = desktop.Grants.CreateShare(Make.Session(), "laptop", "Worker");
		var binding = desktop.Grants.Bind(share.ShareId, Make.Session());
		var checking = desktop.ReconcileSessionsAsync(m_cancel.Token);
		var query = await app.ReadAsync(m_cancel.Token);
		if (fail)
			await app.SendAsync(EControlKind.Failure, query.CorrelationId, new FailureResult("App unavailable"), m_cancel.Token);
		else
			await app.SendAsync(EControlKind.Result, query.CorrelationId, new SessionInventoryResult([]), m_cancel.Token);

		await Assert.ThrowsAsync<ProtocolException>(async () => await checking);
		Assert.Equal(share, Assert.Single(desktop.Grants.Shares));
		Assert.Equal(EBindingState.Active, desktop.Grants.Find(binding.BindingId)!.State);
	}

	// With no interactive runtime, reconciliation waits rather than treating the app as empty.
	[Fact]
	public async Task Reconciliation_preserves_authority_when_no_app_session_is_running()
	{
		// No local connection exists from which the app inventory could be queried.
		var (desktop, _) = Pair();
		var share = desktop.Grants.CreateShare(Make.Session(), "laptop", "Worker");
		await desktop.ReconcileSessionsAsync(m_cancel.Token);
		Assert.Equal(share, Assert.Single(desktop.Grants.Shares));
	}

	// Removing the local controller must also end its authority on the worker's machine.
	[Fact]
	public async Task Reconciliation_revokes_a_missing_local_controller_on_both_machines()
	{
		// The controller is stopped, but another local session can query the app inventory.
		var (desktop, laptop, _, laptop_pipe) = PairWithPipes();
		Assert.True(await Until(() => Connected(desktop, "laptop") && Connected(laptop, "desktop"), TimeSpan.FromSeconds(30)));
		var reader = Make.Session();
		using var app = await JoinAsync(laptop, laptop_pipe, reader);
		var share = desktop.Grants.CreateShare(Make.Session(), "laptop", "Worker");
		var binding = desktop.Grants.Bind(share.ShareId, Make.Session());
		laptop.Grants.Adopt(binding, "desktop", "Worker");
		var checking = laptop.ReconcileSessionsAsync(m_cancel.Token);
		var query = await app.ReadAsync(m_cancel.Token);
		await app.SendAsync(EControlKind.Result, query.CorrelationId, new SessionInventoryResult([reader.SessionId]), m_cancel.Token);
		await checking;
		Assert.Equal(EBindingState.Revoked, laptop.Grants.Find(binding.BindingId)!.State);
		Assert.Equal(EBindingState.Revoked, desktop.Grants.Find(binding.BindingId)!.State);
	}

	// Machines on different networks cannot dial each other, so they meet through the relay, and only because one
	// has something to share and the other asked for it.
	[Fact]
	public async Task Machines_that_cannot_dial_each_other_connect_through_the_relay_when_wanted()
	{
		// Each dials a port nobody answers, so only the relay can join them.
		await using var relay = await LocalRelay.StartAsync();
		var desktop = NewService(m_desktop, [AsPeer(m_laptop)], FreePort(), FreePort(), relay: relay.Endpoint);
		var laptop = NewService(m_laptop, [AsPeer(m_desktop)], FreePort(), FreePort(), relay: relay.Endpoint);
		_ = desktop.RunAsync(m_cancel.Token);
		_ = laptop.RunAsync(m_cancel.Token);

		// A share on the desktop makes it wait at the relay; the laptop asking for offers makes it come too.
		var share = desktop.Grants.CreateShare(Make.Session(), "laptop", "Physics sandbox");
		var offers = await laptop.OffersAsync(m_cancel.Token);

		Assert.Equal(share.ShareId, Assert.Single(offers.Offers).ShareId);
		Assert.True(Connected(laptop, "desktop"));
	}

	// A second authenticated connection can finish just after the preferred link becomes active. Rejecting that
	// duplicate must not let its teardown overwrite the presence of the link that continues carrying traffic.
	[Fact]
	public async Task A_discarded_duplicate_does_not_hide_the_surviving_connection()
	{
		var desktop_port = FreePort();
		var laptop_port = FreePort();
		var desktop = NewService(m_desktop, [AsPeer(m_laptop)], desktop_port, laptop_port);
		var laptop = NewService(m_laptop, [AsPeer(m_desktop)], laptop_port, desktop_port);
		_ = desktop.RunAsync(m_cancel.Token);
		_ = laptop.RunAsync(m_cancel.Token);
		Assert.True(await Until(() => Connected(laptop, "desktop"), TimeSpan.FromSeconds(30)), "The machines never connected.");

		// The laptop prefers links dialled by the lower desktop identifier, so another incoming desktop link is
		// guaranteed to lose without displacing the connection already selected.
		var trust = new PeerTrust();
		trust.Pair(AsPeer(m_laptop));
		using var socket = new TcpClient();
		await socket.ConnectAsync(IPAddress.Loopback, laptop_port, m_cancel.Token);
		using var duplicate = await PeerLink.ConnectAsync(socket.GetStream(), m_desktop.Certificate, trust, m_laptop.DisplayName, m_cancel.Token);
		await duplicate.ExchangeResumeAsync(
			new ResumeRequest { Version = Protocol.Version, DeviceId = m_desktop.DeviceId, Watermarks = [] },
			m_cancel.Token);

		await Task.Delay(TimeSpan.FromSeconds(1), m_cancel.Token);
		Assert.True(Connected(laptop, "desktop"));
	}

	// The point of the whole thing: work recorded on one machine turns up on the other because the service is
	// running, with nothing in the test driving the transfer.
	[Fact]
	public async Task Work_held_on_one_machine_is_carried_to_the_other_once_they_connect()
	{
		var (desktop, laptop) = Pair();

		var worker = Make.Session();
		var proxy = Make.Session();
		var share = desktop.Grants.CreateShare(worker, "laptop", "Laptop session");
		var binding = desktop.Grants.Bind(share.ShareId, proxy);
		laptop.Grants.Adopt(binding, "desktop", "Session");

		var sent = Make.Envelope(source: proxy, target: worker, binding_id: binding.BindingId, sequence: 0);
		desktop.Store.Enqueue(sent, "outbound");

		Assert.True(
			await Until(() => laptop.Store.Find(sent.MessageId) is not null, TimeSpan.FromSeconds(30)),
			"The work never reached the other machine.");
	}

	// The live-use path in one test: two existing sessions identify over real named pipes, the worker offers
	// itself, the proxy discovers and binds that offer through authenticated peer frames, and the first task is
	// authorized and delivered to the worker session.
	[Fact]
	public async Task Existing_sessions_can_share_bind_and_deliver_work_end_to_end()
	{
		var (desktop, laptop, desktop_pipe, laptop_pipe) = PairWithPipes();
		Assert.True(await Until(() => Connected(desktop, "laptop") && Connected(laptop, "desktop"), TimeSpan.FromSeconds(30)), "The machines never connected.");

		var worker = Make.Session();
		var proxy = Make.Session();
		using var worker_client = await JoinAsync(desktop, desktop_pipe, worker);
		using var proxy_client = await JoinAsync(laptop, laptop_pipe, proxy);

		var share_frame = await worker_client.RequestAsync(
			EControlKind.Share,
			new ShareRequest(worker, "laptop", "Physics sandbox"),
			m_cancel.Token);
		var share_id = Control.Read<ShareResult>(share_frame).ShareId;

		var offers_frame = await proxy_client.RequestAsync(EControlKind.Offers, new { }, m_cancel.Token);
		var offer = Assert.Single(Control.Read<OffersResult>(offers_frame).Offers);
		Assert.Equal(share_id, offer.ShareId);
		Assert.Equal("Physics sandbox", offer.Label);

		var bind_frame = await proxy_client.RequestAsync(
			EControlKind.Bind,
			new BindRequest(offer.ShareId, offer.PeerDeviceId, proxy),
			m_cancel.Token);
		var binding = Control.Read<BindResult>(bind_frame).Binding;

		var remaining_frame = await proxy_client.RequestAsync(EControlKind.Offers, new { }, m_cancel.Token);
		Assert.Empty(Control.Read<OffersResult>(remaining_frame).Offers);

		var submit_frame = await proxy_client.RequestAsync(
			EControlKind.Submit,
			new SubmitRequest(EEnvelopeKind.Task, binding.BindingId, worker, Make.Payload("report the branch")),
			m_cancel.Token);
		var submit = Control.Read<SubmitResult>(submit_frame);

		var delivery_frame = await worker_client.ReadAsync(m_cancel.Token);
		Assert.Equal(EControlKind.Delivery, delivery_frame.Kind);
		Assert.Equal(submit.MessageId, delivery_frame.CorrelationId);
		var delivered = Control.Read<DeliveryNotice>(delivery_frame).Message;
		Assert.Equal(proxy, delivered.Source);
		Assert.Equal(worker, delivered.Target);
		Assert.Equal("report the branch", delivered.Payload.GetProperty("text").GetString());

		await desktop.UnshareAsync(share_id, m_cancel.Token);
		Assert.True(
			await Until(() => laptop.Grants.Find(binding.BindingId)?.State == EBindingState.Revoked, TimeSpan.FromSeconds(10)),
			"The proxy bridge did not revoke the binding after the worker withdrew its share.");
	}

	// Forgetting a machine has to take effect at once. Withdrawing trust alone only decides the next handshake,
	// so a machine already connected would keep working until it chose to hang up.
	[Fact]
	public async Task A_machine_that_is_forgotten_loses_its_connection_immediately()
	{
		var (desktop, laptop) = Pair();
		Assert.True(await Until(() => Connected(desktop, "laptop"), TimeSpan.FromSeconds(30)), "The machines never connected.");

		desktop.Forget("laptop");

		Assert.False(desktop.Presence().ContainsKey("laptop"));
		Assert.True(
			await Until(() => !Connected(laptop, "desktop"), TimeSpan.FromSeconds(30)),
			"The forgotten machine still had a live connection.");
	}

	// A machine nobody has paired with is not reachable at all. The port is opened because there is someone to
	// answer, not because the application is running.
	[Fact]
	public async Task A_machine_with_nothing_paired_is_not_listening()
	{
		var port = FreePort();
		var alone = NewService(m_desktop, [], port, port);
		_ = alone.RunAsync(m_cancel.Token);

		// Long enough that the listening loop has certainly had its turn; it opens the port immediately when
		// there is a machine to answer.
		await Task.Delay(TimeSpan.FromSeconds(3), m_cancel.Token);

		using var caller = new TcpClient();
		await Assert.ThrowsAnyAsync<SocketException>(async () => await caller.ConnectAsync(IPAddress.Loopback, port, m_cancel.Token));
	}

	// Being on the same network and knowing the port is not enough. Only a machine whose key was seen during a
	// pairing is answered.
	[Fact]
	public async Task A_machine_that_was_never_paired_with_cannot_connect()
	{
		var desktop_port = FreePort();

		// The desktop trusts the laptop, so it is listening; the stranger holds a key nobody has agreed to.
		var desktop = NewService(m_desktop, [AsPeer(m_laptop)], desktop_port, FreePort());
		_ = desktop.RunAsync(m_cancel.Token);

		using var stranger_key = DeviceIdentity.Create("stranger");
		var stranger_trust = new PeerTrust();
		stranger_trust.Pair(AsPeer(m_desktop));

		Assert.True(
			await Until(() => Reachable(desktop_port), TimeSpan.FromSeconds(30)),
			"The machine never started listening.");

		using var socket = new TcpClient();
		await socket.ConnectAsync(IPAddress.Loopback, desktop_port, m_cancel.Token);

		// The refusal may surface either in the handshake or on first use of the connection, because under
		// TLS 1.3 the other side's rejection is not reported until the connection carries something.
		await Assert.ThrowsAnyAsync<Exception>(async () =>
		{
			using var link = await PeerLink.ConnectAsync(socket.GetStream(), stranger_key, stranger_trust, "127.0.0.1", m_cancel.Token);
			await link.ExchangeResumeAsync(
				new ResumeRequest { Version = Protocol.Version, DeviceId = "stranger", Watermarks = [] },
				m_cancel.Token);
		});

		Assert.False(Connected(desktop, "stranger"));
	}

	private static bool Reachable(int port)
	{
		try
		{
			using var probe = new TcpClient();
			probe.Connect(IPAddress.Loopback, port);
			return true;
		}
		catch (SocketException)
		{
			return false;
		}
	}

	public void Dispose()
	{
		m_cancel.Cancel();
		foreach (var service in m_services)
			service.Dispose();

		m_cancel.Dispose();
		m_desktop.Certificate.Dispose();
		m_laptop.Certificate.Dispose();

		foreach (var path in m_paths)
		{
			foreach (var suffix in new[] { "", "-wal", "-shm" })
				File.Delete(path + suffix);
		}
	}
}
