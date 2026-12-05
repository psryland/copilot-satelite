using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

// Stands in for the peer transport so routing can be exercised without a network. It records what was handed
// to it, which is what the tests assert on: the host's job is to decide what crosses, not how.
internal sealed class FakePeer : IPeerChannel
{
	public List<Envelope> Sent { get; } = [];
	public List<(string ShareId, string PeerDeviceId, SessionRef Proxy)> BindRequests { get; } = [];
	public IReadOnlyList<PeerOffer> Offers { get; set; } = [];
	public Binding? BindingToReturn { get; set; }
	public bool Connected { get; set; } = true;
	public string? DeviceId { get; set; } = "peer-device";
	public Exception? Fault { get; set; }

	public IReadOnlyList<MachineStatus> Machines
	{
		get
		{
			// The single test peer is listed only while it is connected.
			return Connected && DeviceId is not null ? [new MachineStatus(DeviceId, "Laptop")] : [];
		}
	}

	public bool ConnectedTo(string device_id)
	{
		return Connected && device_id == DeviceId;
	}

	public Task SendAsync(Envelope message, CancellationToken cancel)
	{
		if (Fault is not null)
			return Task.FromException(Fault);

		Sent.Add(message);
		return Task.CompletedTask;
	}

	public Task<OffersResult> OffersAsync(CancellationToken cancel)
	{
		// Every offer comes from the single test peer.
		var offers = Offers.Select(offer => new MachineOffer(offer.ShareId, offer.Label, DeviceId ?? "", "Laptop")).ToList();
		return Task.FromResult(new OffersResult(offers));
	}

	public Task<Binding> BindAsync(string share_id, string peer_device_id, SessionRef proxy, CancellationToken cancel)
	{
		BindRequests.Add((share_id, peer_device_id, proxy));
		return Task.FromResult(BindingToReturn ?? throw new ProtocolException("There is no peer offer in this test."));
	}

	public Task RevokeAsync(string binding_id, string reason, CancellationToken cancel)
	{
		return Task.CompletedTask;
	}
}

// A session as the bridge sees it: an authenticated pipe client that issues control requests and receives both
// the answers and unsolicited deliveries.
internal sealed class FakeSession : IDisposable
{
	private readonly NamedPipeClientStream m_pipe;
	private readonly StreamReader m_reader;
	private readonly StreamWriter m_writer;

	private FakeSession(NamedPipeClientStream pipe)
	{
		m_pipe = pipe;
		m_reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
		m_writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
	}

	public static async Task<FakeSession> ConnectAsync(string pipe_name, string secret, CancellationToken cancel)
	{
		var pipe = new NamedPipeClientStream(".", pipe_name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
		await pipe.ConnectAsync(cancel);

		var session = new FakeSession(pipe);
		await session.m_writer.WriteLineAsync(Make.Hello(secret).AsMemory(), cancel);
		return session;
	}

	public async Task SendAsync<T>(EControlKind kind, string correlation_id, T payload, CancellationToken cancel)
	{
		await m_writer.WriteLineAsync(Control.Serialize(Control.Frame(kind, correlation_id, payload)).AsMemory(), cancel);
	}

	// The bridge greets every connection before anything else. Absorbing it here mirrors the real client and
	// keeps each test reading the frame it is actually about.
	public async Task<ControlFrame> ReadAsync(CancellationToken cancel)
	{
		while (true)
		{
			var line = await m_reader.ReadLineAsync(cancel) ?? throw new IOException("The bridge closed the connection.");
			var frame = Control.Deserialize(line);
			if (frame.Kind != EControlKind.Welcome)
				return frame;

			Renewal = Control.Read<WelcomeNotice>(frame).RenewalToken;
		}
	}

	// The token this session would present to reconnect, once the bridge has offered one.
	public string? Renewal { get; private set; }

	// Most requests are a simple round trip, but a delivery can arrive while one is outstanding, so the reply is
	// matched by correlation rather than by being whatever turned up next.
	public async Task<ControlFrame> RequestAsync<T>(EControlKind kind, T payload, CancellationToken cancel)
	{
		var correlation_id = Ids.New();
		await SendAsync(kind, correlation_id, payload, cancel);

		while (true)
		{
			var frame = await ReadAsync(cancel);
			if (frame.CorrelationId == correlation_id)
				return frame;
		}
	}

	public void Dispose()
	{
		m_reader.Dispose();
		m_writer.Dispose();
		m_pipe.Dispose();
	}
}

// The host is exercised over a real named pipe rather than by calling its handlers directly, because the
// properties worth proving include that identity comes from the connection.
public sealed class HostTests : IAsyncLifetime
{
	private readonly CancellationTokenSource m_cancel = new(TimeSpan.FromSeconds(30));
	private readonly BootstrapRegistry m_registry = new();
	private readonly Store m_store = new(":memory:");
	private readonly GrantBook m_grants = new();
	private readonly FakePeer m_peer = new();
	private readonly List<Task> m_serving = [];
	private readonly string m_pipe_name = $"satelite-host-{Ids.New()}";
	private BridgeHost m_host = null!;
	private LocalEndpoint m_endpoint = null!;

	public Task InitializeAsync()
	{
		m_host = new BridgeHost(m_store, m_grants, m_peer);
		m_endpoint = new LocalEndpoint(m_pipe_name, m_registry);
		return Task.CompletedTask;
	}

	// A connected session needs the host already serving it before it sends anything, so accepting and serving
	// are started together and the caller only waits for the client side.
	private async Task<FakeSession> JoinAsync(SessionRef session, string? host_session_id = null)
	{
		var token = m_registry.Issue(session, host_session_id);
		var listener = m_endpoint.CreateListener();
		var accept = m_endpoint.AcceptAsync(listener, m_cancel.Token);

		var client = await FakeSession.ConnectAsync(m_pipe_name, token.Secret, m_cancel.Token);
		var connection = await accept;
		m_serving.Add(m_host.ServeAsync(connection, m_cancel.Token));
		return client;
	}

	private Binding ShareAndBind(SessionRef worker, SessionRef proxy)
	{
		var share = m_grants.CreateShare(worker, "peer-device", "Laptop session");
		return m_grants.Bind(share.ShareId, proxy);
	}

	private static SubmitRequest TaskFor(Binding binding, SessionRef target, string text = "do the thing")
	{
		return new SubmitRequest(EEnvelopeKind.Task, binding.BindingId, target, Make.Payload(text));
	}

	[Fact]
	public async Task A_session_can_list_live_offers_from_the_authenticated_peer()
	{
		var proxy = Make.Session();
		var offer = new PeerOffer(Ids.New(), "Physics sandbox");
		m_peer.Offers = [offer];

		using var client = await JoinAsync(proxy);
		var frame = await client.RequestAsync(EControlKind.Offers, new { }, m_cancel.Token);

		Assert.Equal(EControlKind.Result, frame.Kind);
		var result = Control.Read<OffersResult>(frame);
		Assert.Equal([new MachineOffer(offer.ShareId, offer.Label, "peer-device", "Laptop")], result.Offers);
	}

	[Fact]
	public async Task The_tray_can_ask_a_connected_session_to_bind_an_offer()
	{
		var proxy = Make.Session();
		var offer = new MachineOffer(Ids.New(), "Physics sandbox", "peer-device", "DEV-PC");

		using var client = await JoinAsync(proxy);
		while (!m_host.Sessions.Any(session => session.Session == proxy))
			await Task.Delay(10, m_cancel.Token);

		var connecting = m_host.ConnectAsync(proxy, offer, m_cancel.Token);
		var request = await client.ReadAsync(m_cancel.Token);

		Assert.Equal(EControlKind.Connect, request.Kind);
		Assert.Equal(new ConnectNotice(offer.ShareId, offer.Label, "peer-device", "DEV-PC"), Control.Read<ConnectNotice>(request));

		await client.SendAsync(
			EControlKind.Result,
			request.CorrelationId,
			new AcknowledgedResult(offer.ShareId),
			m_cancel.Token);
		await connecting;
	}

	// Waits until the host is serving 'session', so a bridge-initiated request has a channel to go to.
	private async Task ServedAsync(SessionRef session)
	{
		while (!m_host.Sessions.Any(connected => connected.Session == session))
			await Task.Delay(10, m_cancel.Token);
	}

	[Fact]
	public async Task The_bridge_reads_the_copilot_repositories_through_a_connected_session()
	{
		var session = Make.Session();
		var project = new CopilotProject("p1", "copilot-satelite", "psryland/copilot-satelite");

		using var client = await JoinAsync(session);
		await ServedAsync(session);

		var listing = m_host.RepositoriesAsync(m_cancel.Token);
		var request = await client.ReadAsync(m_cancel.Token);
		Assert.Equal(EControlKind.Repositories, request.Kind);

		await client.SendAsync(EControlKind.Result, request.CorrelationId, new RepositoriesResult([project]), m_cancel.Token);
		Assert.Equal([project], await listing);
	}

	[Fact]
	public async Task A_spawn_returns_the_created_session_identifier_and_a_refusal_becomes_an_error()
	{
		var session = Make.Session();
		var spawn = new SpawnRequest("p1", "Work", "Do the work");

		using var client = await JoinAsync(session);
		await ServedAsync(session);

		// The session reports the created session's identifier.
		var spawning = m_host.SpawnAsync(spawn, m_cancel.Token);
		var request = await client.ReadAsync(m_cancel.Token);
		Assert.Equal(EControlKind.Spawn, request.Kind);
		Assert.Equal(spawn, Control.Read<SpawnRequest>(request));
		await client.SendAsync(EControlKind.Result, request.CorrelationId, new SpawnResult("host-1"), m_cancel.Token);
		Assert.Equal("host-1", await spawning);

		// The session refuses, for example because Copilot denied the tool.
		spawning = m_host.SpawnAsync(spawn, m_cancel.Token);
		request = await client.ReadAsync(m_cancel.Token);
		await client.SendAsync(EControlKind.Failure, request.CorrelationId, new FailureResult("denied"), m_cancel.Token);
		var error = await Assert.ThrowsAsync<ProtocolException>(() => spawning);
		Assert.Equal("denied", error.Message);
	}

	[Fact]
	public async Task A_spawn_without_any_connected_session_is_refused()
	{
		await Assert.ThrowsAsync<ProtocolException>(() => m_host.SpawnAsync(new SpawnRequest(null, "Work", "Do the work"), m_cancel.Token));
	}

	// A session that never answers must not leave the caller waiting with no reason to show.
	[Fact]
	public async Task A_spawn_the_session_never_answers_fails_after_the_tool_patience()
	{
		m_host.Dispose();
		m_host = new BridgeHost(m_store, m_grants, m_peer) { ToolPatience = TimeSpan.FromMilliseconds(200) };
		var session = Make.Session();

		using var client = await JoinAsync(session);
		await ServedAsync(session);

		var spawning = m_host.SpawnAsync(new SpawnRequest(null, "Work", "Do the work"), m_cancel.Token);
		_ = await client.ReadAsync(m_cancel.Token);
		var error = await Assert.ThrowsAsync<ProtocolException>(() => spawning);
		Assert.Contains("in time", error.Message);
	}

	[Fact]
	public async Task A_session_cannot_ask_the_bridge_to_spawn_sessions()
	{
		var session = Make.Session();

		using var client = await JoinAsync(session);
		var frame = await client.RequestAsync(EControlKind.Spawn, new SpawnRequest(null, "Work", "Do the work"), m_cancel.Token);

		Assert.Equal(EControlKind.Failure, frame.Kind);
	}

	[Fact]
	public async Task Waiting_for_a_session_returns_it_when_it_connects_and_times_out_otherwise()
	{
		var session = Make.Session();

		// The wait starts before the session connects.
		var waiting = m_host.WaitForSessionAsync("host-1", TimeSpan.FromSeconds(10), m_cancel.Token);
		Assert.False(waiting.IsCompleted);
		using var client = await JoinAsync(session, "host-1");
		Assert.Equal(session, (await waiting).Session);

		// No session with this identifier ever connects.
		await Assert.ThrowsAsync<TimeoutException>(() => m_host.WaitForSessionAsync("host-2", TimeSpan.FromMilliseconds(100), m_cancel.Token));
	}

	[Fact]
	public async Task A_bind_request_uses_the_calling_session_as_the_proxy()
	{
		var proxy = Make.Session();
		var worker = Make.Session();
		var share_id = Ids.New();
		var binding = new Binding(Ids.New(), share_id, proxy, worker);
		m_peer.BindingToReturn = binding;

		using var client = await JoinAsync(proxy);
		var frame = await client.RequestAsync(EControlKind.Bind, new BindRequest(share_id, "peer-device", proxy), m_cancel.Token);

		Assert.Equal(EControlKind.Result, frame.Kind);
		Assert.Equal(binding, Control.Read<BindResult>(frame).Binding);
		Assert.Equal([(share_id, "peer-device", proxy)], m_peer.BindRequests);
	}

	[Fact]
	public async Task A_session_cannot_bind_a_neighbour_on_its_behalf()
	{
		var proxy = Make.Session();
		var neighbour = Make.Session();
		var share_id = Ids.New();
		m_peer.BindingToReturn = new Binding(Ids.New(), share_id, proxy, Make.Session());

		using var client = await JoinAsync(proxy);
		var frame = await client.RequestAsync(EControlKind.Bind, new BindRequest(share_id, "peer-device", neighbour), m_cancel.Token);

		Assert.Equal(EControlKind.Failure, frame.Kind);
		Assert.Empty(m_peer.BindRequests);
	}

	[Fact]
	public async Task A_session_submits_work_and_the_bridge_sends_it_to_the_peer()
	{
		var proxy = Make.Session();
		var worker = Make.Session();
		var binding = ShareAndBind(worker, proxy);

		using var client = await JoinAsync(proxy);
		var frame = await client.RequestAsync(EControlKind.Submit, TaskFor(binding, worker), m_cancel.Token);

		Assert.Equal(EControlKind.Result, frame.Kind);
		var result = Control.Read<SubmitResult>(frame);

		var sent = Assert.Single(m_peer.Sent);
		Assert.Equal(result.MessageId, sent.MessageId);
		Assert.Equal(EEnvelopeKind.Task, sent.Kind);
	}

	// A provider must establish correlation before dispatch because a fast worker can answer immediately.
	[Fact]
	public async Task A_session_can_choose_a_new_message_identifier_before_submitting_work()
	{
		// Preserve the caller's fresh opaque identifier while the bridge retains sequence ownership.
		var proxy = Make.Session();
		var worker = Make.Session();
		var binding = ShareAndBind(worker, proxy);
		var message_id = Ids.New();

		using var client = await JoinAsync(proxy);
		var request = TaskFor(binding, worker) with { MessageId = message_id };
		var frame = await client.RequestAsync(EControlKind.Submit, request, m_cancel.Token);

		Assert.Equal(message_id, Control.Read<SubmitResult>(frame).MessageId);
		Assert.Equal(message_id, Assert.Single(m_peer.Sent).MessageId);
	}

	// A session never states who it is. The bridge stamps the source from the connection, so a compromised or
	// confused session cannot attribute work to a neighbour.
	[Fact]
	public async Task Work_is_attributed_to_the_connection_that_submitted_it()
	{
		var proxy = Make.Session();
		var worker = Make.Session();
		var binding = ShareAndBind(worker, proxy);

		using var client = await JoinAsync(proxy);
		await client.RequestAsync(EControlKind.Submit, TaskFor(binding, worker), m_cancel.Token);

		Assert.Equal(proxy, Assert.Single(m_peer.Sent).Source);
	}

	[Fact]
	public async Task A_session_cannot_share_a_session_that_is_not_its_own()
	{
		var proxy = Make.Session();

		using var client = await JoinAsync(proxy);
		var frame = await client.RequestAsync(EControlKind.Share, new ShareRequest(Make.Session(), "peer-device", "Someone else"), m_cancel.Token);

		Assert.Equal(EControlKind.Failure, frame.Kind);
		Assert.Empty(m_grants.Bindings);
	}

	[Fact]
	public async Task Work_for_a_binding_that_does_not_authorize_it_never_reaches_the_peer()
	{
		var proxy = Make.Session();
		var worker = Make.Session();

		using var client = await JoinAsync(proxy);
		var request = new SubmitRequest(EEnvelopeKind.Task, Ids.New(), worker, Make.Payload());
		var frame = await client.RequestAsync(EControlKind.Submit, request, m_cancel.Token);

		Assert.Equal(EControlKind.Failure, frame.Kind);
		Assert.Empty(m_peer.Sent);
	}

	// A refusal has to name what went wrong, or the session has nothing to tell its user beyond that something
	// failed somewhere.
	[Fact]
	public async Task A_refusal_explains_itself_and_leaves_the_connection_usable()
	{
		var proxy = Make.Session();
		var worker = Make.Session();
		var binding = ShareAndBind(worker, proxy);

		using var client = await JoinAsync(proxy);
		var refused = await client.RequestAsync(EControlKind.Submit, new SubmitRequest(EEnvelopeKind.Task, Ids.New(), worker, Make.Payload()), m_cancel.Token);

		Assert.Equal(EControlKind.Failure, refused.Kind);
		Assert.False(string.IsNullOrWhiteSpace(Control.Read<FailureResult>(refused).Reason));

		var accepted = await client.RequestAsync(EControlKind.Submit, TaskFor(binding, worker), m_cancel.Token);
		Assert.Equal(EControlKind.Result, accepted.Kind);
	}

	[Fact]
	public async Task Work_that_cannot_be_sent_is_recorded_as_held_rather_than_as_delivered()
	{
		var proxy = Make.Session();
		var worker = Make.Session();
		var binding = ShareAndBind(worker, proxy);
		m_peer.Connected = false;

		using var client = await JoinAsync(proxy);
		var frame = await client.RequestAsync(EControlKind.Submit, TaskFor(binding, worker), m_cancel.Token);

		var result = Control.Read<SubmitResult>(frame);
		var row = m_store.Find(result.MessageId);

		Assert.Equal(ETransportState.Queued, row!.Transport);
		Assert.Equal(EDeliveryState.Pending, row.Delivery);
		Assert.Empty(m_peer.Sent);
	}

	[Fact]
	public async Task A_send_without_a_peer_acknowledgement_is_reported_and_left_ambiguous()
	{
		var proxy = Make.Session();
		var worker = Make.Session();
		var binding = ShareAndBind(worker, proxy);
		m_peer.Fault = new IOException("the link dropped");
		var message_id = Ids.New();

		using var client = await JoinAsync(proxy);
		var frame = await client.RequestAsync(EControlKind.Submit, TaskFor(binding, worker) with { MessageId = message_id }, m_cancel.Token);

		Assert.Equal(EControlKind.Failure, frame.Kind);
		Assert.Contains("did not acknowledge", Control.Read<FailureResult>(frame).Reason);
		var row = m_store.Find(message_id);
		Assert.Equal(ETransportState.InFlight, row!.Transport);
		Assert.Equal(EDeliveryState.AdmissionUnknown, row.Delivery);
	}

	[Fact]
	public async Task Work_arriving_from_the_peer_is_delivered_to_the_session_it_names()
	{
		var proxy = Make.Session();
		var worker = Make.Session();
		var binding = ShareAndBind(worker, proxy);
		m_grants.Adopt(binding, "peer-device", "Session");

		using var client = await JoinAsync(worker);
		var inbound = Make.Envelope(EEnvelopeKind.Task, proxy, worker, binding.BindingId);
		Assert.True(await m_host.AcceptFromPeerAsync(inbound, m_cancel.Token));

		var frame = await client.ReadAsync(m_cancel.Token);
		Assert.Equal(EControlKind.Delivery, frame.Kind);
		Assert.Equal(inbound.MessageId, Control.Read<DeliveryNotice>(frame).Message.MessageId);
	}

	// The runtime's own identifier is what later correlates the work's output, so an admission that cannot name
	// it is not an admission.
	[Fact]
	public async Task An_admitted_delivery_records_the_runtime_identifier_that_correlates_its_output()
	{
		var proxy = Make.Session();
		var worker = Make.Session();
		var binding = ShareAndBind(worker, proxy);
		m_grants.Adopt(binding, "peer-device", "Session");

		using var client = await JoinAsync(worker);
		var inbound = Make.Envelope(EEnvelopeKind.Task, proxy, worker, binding.BindingId);
		await m_host.AcceptFromPeerAsync(inbound, m_cancel.Token);

		var delivery = await client.ReadAsync(m_cancel.Token);
		await client.SendAsync(EControlKind.Result, delivery.CorrelationId, new DeliveryOutcome(EDeliveryState.Admitted, "runtime-42", null), m_cancel.Token);

		await WaitForDeliveryAsync(inbound.MessageId, EDeliveryState.Admitted);
		Assert.Equal("runtime-42", m_store.Find(inbound.MessageId)!.Detail);
	}

	// An admission with nothing to correlate against would leave output that can never be matched to the work,
	// so the claim is refused and the session keeps the delivery to report properly.
	[Fact]
	public async Task An_admission_that_names_no_runtime_message_is_refused_and_can_be_reported_again()
	{
		var proxy = Make.Session();
		var worker = Make.Session();
		var binding = ShareAndBind(worker, proxy);
		m_grants.Adopt(binding, "peer-device", "Session");

		using var client = await JoinAsync(worker);
		var inbound = Make.Envelope(EEnvelopeKind.Task, proxy, worker, binding.BindingId);
		await m_host.AcceptFromPeerAsync(inbound, m_cancel.Token);

		var delivery = await client.ReadAsync(m_cancel.Token);
		await client.SendAsync(EControlKind.Result, delivery.CorrelationId, new DeliveryOutcome(EDeliveryState.Admitted, null, null), m_cancel.Token);

		var refusal = await client.ReadAsync(m_cancel.Token);
		Assert.Equal(EControlKind.Failure, refusal.Kind);
		Assert.Contains("runtime message", Control.Read<FailureResult>(refusal).Reason);
		Assert.NotEqual(EDeliveryState.Admitted, m_store.Find(inbound.MessageId)!.Delivery);

		// The refused report did not consume the delivery, so the session can still resolve it honestly.
		await client.SendAsync(EControlKind.Result, delivery.CorrelationId, new DeliveryOutcome(EDeliveryState.Admitted, "runtime-7", null), m_cancel.Token);
		await WaitForDeliveryAsync(inbound.MessageId, EDeliveryState.Admitted);
		Assert.Equal("runtime-7", m_store.Find(inbound.MessageId)!.Detail);
	}

	[Fact]
	public async Task A_session_that_cannot_tell_whether_its_runtime_accepted_the_work_says_so()
	{
		var proxy = Make.Session();
		var worker = Make.Session();
		var binding = ShareAndBind(worker, proxy);
		m_grants.Adopt(binding, "peer-device", "Session");

		using var client = await JoinAsync(worker);
		var inbound = Make.Envelope(EEnvelopeKind.Task, proxy, worker, binding.BindingId);
		await m_host.AcceptFromPeerAsync(inbound, m_cancel.Token);

		var delivery = await client.ReadAsync(m_cancel.Token);
		await client.SendAsync(EControlKind.Result, delivery.CorrelationId, new DeliveryOutcome(EDeliveryState.AdmissionUnknown, null, "send() never returned"), m_cancel.Token);

		await WaitForDeliveryAsync(inbound.MessageId, EDeliveryState.AdmissionUnknown);
		Assert.Single(m_store.Unresolved(binding.BindingId));
	}

	// A session that disappears mid-delivery leaves the bridge genuinely unable to say whether the runtime took
	// the work. Recording it as failed would invite an unsafe automatic retry.
	[Fact]
	public async Task A_session_that_disconnects_mid_delivery_leaves_the_outcome_unknown()
	{
		var proxy = Make.Session();
		var worker = Make.Session();
		var binding = ShareAndBind(worker, proxy);
		m_grants.Adopt(binding, "peer-device", "Session");

		var client = await JoinAsync(worker);
		var inbound = Make.Envelope(EEnvelopeKind.Task, proxy, worker, binding.BindingId);
		await m_host.AcceptFromPeerAsync(inbound, m_cancel.Token);

		await client.ReadAsync(m_cancel.Token);
		client.Dispose();

		await WaitForDeliveryAsync(inbound.MessageId, EDeliveryState.AdmissionUnknown);
	}

	[Fact]
	public async Task Work_for_a_session_that_is_not_connected_is_held_rather_than_discarded()
	{
		var proxy = Make.Session();
		var worker = Make.Session();
		var binding = ShareAndBind(worker, proxy);
		m_grants.Adopt(binding, "peer-device", "Session");

		var inbound = Make.Envelope(EEnvelopeKind.Task, proxy, worker, binding.BindingId);
		Assert.False(await m_host.AcceptFromPeerAsync(inbound, m_cancel.Token));

		var row = m_store.Find(inbound.MessageId);
		Assert.Equal(EDeliveryState.Pending, row!.Delivery);
	}

	// Reporting on a delivery is scoped to the connection that holds it, so a neighbouring session cannot mark
	// someone else's work as handled.
	[Fact]
	public async Task A_session_cannot_report_on_a_delivery_it_was_never_given()
	{
		var proxy = Make.Session();
		var worker = Make.Session();
		var binding = ShareAndBind(worker, proxy);
		m_grants.Adopt(binding, "peer-device", "Session");

		using var worker_client = await JoinAsync(worker);
		var inbound = Make.Envelope(EEnvelopeKind.Task, proxy, worker, binding.BindingId);
		await m_host.AcceptFromPeerAsync(inbound, m_cancel.Token);
		await worker_client.ReadAsync(m_cancel.Token);

		using var proxy_client = await JoinAsync(proxy);
		var frame = await proxy_client.RequestAsync(EControlKind.Result, new DeliveryOutcome(EDeliveryState.Admitted, "stolen", null), m_cancel.Token);

		Assert.Equal(EControlKind.Failure, frame.Kind);
		Assert.NotEqual(EDeliveryState.Admitted, m_store.Find(inbound.MessageId)!.Delivery);
	}

	[Fact]
	public async Task A_session_cannot_claim_to_be_the_bridge()
	{
		var proxy = Make.Session();

		using var client = await JoinAsync(proxy);
		var frame = await client.RequestAsync(EControlKind.Delivery, new DeliveryNotice(Make.Envelope()), m_cancel.Token);

		Assert.Equal(EControlKind.Failure, frame.Kind);
	}

	[Fact]
	public async Task Status_reports_the_peer_and_each_binding_this_machine_knows()
	{
		var proxy = Make.Session();
		var worker = Make.Session();
		var binding = ShareAndBind(worker, proxy);
		m_peer.Connected = false;

		using var client = await JoinAsync(proxy);
		await client.RequestAsync(EControlKind.Submit, TaskFor(binding, worker), m_cancel.Token);
		var frame = await client.RequestAsync(EControlKind.Status, new object(), m_cancel.Token);

		var status = Control.Read<StatusResult>(frame);
		Assert.Empty(status.Machines);

		var reported = Assert.Single(status.Bindings);
		Assert.Equal(binding.BindingId, reported.BindingId);
		Assert.Equal(1, reported.Pending);
	}

	// A session that connects again, such as after Copilot restarts, learns the role the bridge still holds for it.
	[Fact]
	public async Task Resume_reports_each_session_its_role_binding_and_counterpart()
	{
		var proxy = Make.Session();
		var worker = Make.Session();
		var offered = Make.Session();
		var binding = ShareAndBind(worker, proxy);
		m_grants.CreateShare(offered, "peer-device", "Waiting session");

		// Each end of the binding sees the other, and a session that is only offered is a worker with no binding.
		using var proxy_client = await JoinAsync(proxy);
		var as_proxy = Control.Read<ResumeResult>(await proxy_client.RequestAsync(EControlKind.Resume, new object(), m_cancel.Token));
		Assert.Equal(new ResumeResult(ESessionRole.Proxy, binding.BindingId, worker, "peer-device", as_proxy.PeerName, "Laptop session"), as_proxy);

		using var worker_client = await JoinAsync(worker);
		var as_worker = Control.Read<ResumeResult>(await worker_client.RequestAsync(EControlKind.Resume, new object(), m_cancel.Token));
		Assert.Equal(ESessionRole.Worker, as_worker.Role);
		Assert.Equal(proxy, as_worker.Counterpart);

		using var offered_client = await JoinAsync(offered);
		var as_offered = Control.Read<ResumeResult>(await offered_client.RequestAsync(EControlKind.Resume, new object(), m_cancel.Token));
		Assert.Equal(new ResumeResult(ESessionRole.Worker, null, null, null, null, "Waiting session"), as_offered);

		using var other_client = await JoinAsync(Make.Session());
		var as_other = Control.Read<ResumeResult>(await other_client.RequestAsync(EControlKind.Resume, new object(), m_cancel.Token));
		Assert.Equal(ESessionRole.None, as_other.Role);
	}

	// Waits for the host's read loop to catch up rather than assuming a frame written by the client has already
	// been processed, which would make these assertions a race.
	private async Task WaitForDeliveryAsync(string message_id, EDeliveryState expected)
	{
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
		while (DateTime.UtcNow < deadline)
		{
			if (m_store.Find(message_id)?.Delivery == expected)
				return;

			await Task.Delay(25, m_cancel.Token);
		}

		Assert.Fail($"The delivery never reached {expected}; it is {m_store.Find(message_id)?.Delivery.ToString() ?? "missing"}.");
	}

	public async Task DisposeAsync()
	{
		await m_cancel.CancelAsync();
		m_host.Dispose();
		m_store.Dispose();
		m_cancel.Dispose();
	}
}
