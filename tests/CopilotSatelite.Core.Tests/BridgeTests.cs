using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

// The M2 exit proof: two machines, each with its own durable store and grant book, exchanging work over a real
// authenticated connection. The unit tests prove the pieces; these prove the pieces combine into a bridge that
// survives a connection being cut mid-stream.
public sealed class BridgeTests : IDisposable
{
	private readonly CancellationTokenSource m_cancel = new(TimeSpan.FromSeconds(30));
	private readonly List<string> m_paths = [];

	private readonly X509Certificate2 m_desktop_identity = DeviceIdentity.Create("desktop");
	private readonly X509Certificate2 m_laptop_identity = DeviceIdentity.Create("laptop");

	private readonly SessionRef m_worker = Make.Session();
	private readonly SessionRef m_proxy = Make.Session();

	private Store NewStore()
	{
		var path = Path.Combine(Path.GetTempPath(), $"satelite-{Ids.New()}.db");
		m_paths.Add(path);
		return new Store(path);
	}

	// The same binding on both machines, which is what a completed pairing and share leaves behind.
	private (GrantBook desktop, GrantBook laptop, string binding_id) SharedBinding()
	{
		var desktop = new GrantBook();
		var share = desktop.CreateShare(m_worker, "laptop", "Laptop session");
		var binding = desktop.Bind(share.ShareId, m_proxy);

		// The laptop does not own the share, so it records the binding the desktop created.
		var laptop = new GrantBook();
		laptop.Adopt(binding, "peer-device", "Session");

		return (desktop, laptop, binding.BindingId);
	}

	private async Task<(PeerLink desktop, PeerLink laptop)> ConnectedPair()
	{
		var desktop_trust = new PeerTrust();
		desktop_trust.Pair(new PairedPeer("laptop", PeerTrust.Fingerprint(m_laptop_identity), "Laptop", new string('f', 64)));

		var laptop_trust = new PeerTrust();
		laptop_trust.Pair(new PairedPeer("desktop", PeerTrust.Fingerprint(m_desktop_identity), "Desktop", new string('f', 64)));

		using var listener = new PeerListener(new IPEndPoint(IPAddress.Loopback, 0));
		listener.Start();
		var port = listener.Endpoint.Port;

		var accept = Task.Run(async () =>
		{
			var transport = await listener.AcceptAsync(m_cancel.Token);
			return await PeerLink.AcceptAsync(transport, m_desktop_identity, desktop_trust, m_cancel.Token);
		});

		var socket = new TcpClient();
		await socket.ConnectAsync(IPAddress.Loopback, port, m_cancel.Token);
		var laptop = await PeerLink.ConnectAsync(socket.GetStream(), m_laptop_identity, laptop_trust, "desktop", m_cancel.Token);

		return (await accept, laptop);
	}

	// A task is issued by the orchestrating proxy and carried to the worker session.
	private Envelope Work(string binding_id, long sequence)
	{
		return Make.Envelope(source: m_proxy, target: m_worker, binding_id: binding_id, sequence: sequence);
	}

	// Completes the result frames that a production PeerSession read pump would route back to pending sends.
	private async Task CompleteResponsesAsync(PeerLink link, int count)
	{
		for (var index = 0; index != count; ++index)
		{
			var response = await link.ReceiveFrameAsync(m_cancel.Token)
				?? throw new InvalidOperationException("The peer closed before acknowledging the expected envelope.");
			link.Complete(response);
		}
	}

	[Fact]
	public async Task Work_queued_on_one_machine_arrives_in_the_other_machines_store()
	{
		using var desktop_store = NewStore();
		using var laptop_store = NewStore();
		var (desktop_grants, laptop_grants, binding_id) = SharedBinding();

		var sent = Work(binding_id, 0);
		desktop_store.Enqueue(sent, "outbound");

		var (desktop_link, laptop_link) = await ConnectedPair();
		using var _ = desktop_link;
		using var __ = laptop_link;

		var desktop_session = new PeerSession(desktop_store, desktop_grants);
		var laptop_session = new PeerSession(laptop_store, laptop_grants);

		await Task.WhenAll(
			desktop_link.ExchangeResumeAsync(desktop_session.DescribeResume("desktop", [binding_id]), m_cancel.Token),
			laptop_link.ExchangeResumeAsync(laptop_session.DescribeResume("laptop", [binding_id]), m_cancel.Token));

		var pumping = laptop_session.PumpAsync(laptop_link, m_cancel.Token);
		var responses = CompleteResponsesAsync(desktop_link, 1);
		await desktop_session.ReplayAsync(desktop_link, [binding_id], m_cancel.Token);
		await responses;
		desktop_link.Dispose();

		await pumping.WaitAsync(TimeSpan.FromSeconds(15), m_cancel.Token);

		Assert.Equal(sent.MessageId, laptop_store.Find(sent.MessageId)?.MessageId);
	}

	// The reconnect contract end to end: the receiver keeps what it already had, and is sent only the remainder,
	// exactly once.
	[Fact]
	public async Task A_reconnect_delivers_the_remainder_without_repeating_what_already_arrived()
	{
		using var desktop_store = NewStore();
		using var laptop_store = NewStore();
		var (desktop_grants, laptop_grants, binding_id) = SharedBinding();

		var messages = new[] { Work(binding_id, 0), Work(binding_id, 1), Work(binding_id, 2) };
		foreach (var message in messages)
			desktop_store.Enqueue(message, "outbound");

		// The first connection delivers only the opening message before the link is cut.
		laptop_store.Enqueue(messages[0], "inbound");

		var (desktop_link, laptop_link) = await ConnectedPair();
		using var _ = desktop_link;
		using var __ = laptop_link;

		var desktop_session = new PeerSession(desktop_store, desktop_grants);
		var laptop_session = new PeerSession(laptop_store, laptop_grants);

		await Task.WhenAll(
			desktop_link.ExchangeResumeAsync(desktop_session.DescribeResume("desktop", [binding_id]), m_cancel.Token),
			laptop_link.ExchangeResumeAsync(laptop_session.DescribeResume("laptop", [binding_id]), m_cancel.Token));

		var responses = CompleteResponsesAsync(desktop_link, 2);
		var replaying = desktop_session.ReplayAsync(desktop_link, [binding_id], m_cancel.Token);

		// Reading the frames directly proves what crossed the connection. Pumping them into the store would let
		// the receiver's duplicate suppression hide a re-sent message and make this pass regardless.
		var arrived = new List<Envelope>();
		while (arrived.Count != 2)
		{
			var received = await laptop_link.ReceiveAsync(m_cancel.Token).WaitAsync(TimeSpan.FromSeconds(15), m_cancel.Token)
				?? throw new InvalidOperationException("The sender closed before replaying the expected envelope.");
			arrived.Add(received);
			laptop_grants.Authorize(received);
			laptop_store.Enqueue(received, "inbound");
			await laptop_link.RespondAsync(received.MessageId, new PeerAcknowledged(received.MessageId), m_cancel.Token);
		}
		await replaying;
		await responses;
		desktop_link.Dispose();

		Assert.Equal([messages[1].MessageId, messages[2].MessageId], arrived.Select(x => x.MessageId));

		var delivered = laptop_store.Replay(binding_id, "inbound", after_sequence: -1);

		Assert.Equal([0L, 1L, 2L], delivered.Select(x => x.Sequence));
		Assert.Equal(messages.Select(x => x.MessageId).Order(), delivered.Select(x => x.MessageId).Order());
	}

	// A binding the receiver has withdrawn must be refused on arrival, whatever the sender still believes.
	[Fact]
	public async Task Work_for_a_binding_the_receiver_revoked_is_refused_on_arrival()
	{
		using var desktop_store = NewStore();
		using var laptop_store = NewStore();
		var (desktop_grants, laptop_grants, binding_id) = SharedBinding();

		var sent = Work(binding_id, 0);
		desktop_store.Enqueue(sent, "outbound");

		laptop_grants.Revoke(binding_id, "Paul stopped sharing this session");

		var (desktop_link, laptop_link) = await ConnectedPair();
		using var _ = desktop_link;
		using var __ = laptop_link;

		var desktop_session = new PeerSession(desktop_store, desktop_grants);
		var laptop_session = new PeerSession(laptop_store, laptop_grants);

		await Task.WhenAll(
			desktop_link.ExchangeResumeAsync(desktop_session.DescribeResume("desktop", [binding_id]), m_cancel.Token),
			laptop_link.ExchangeResumeAsync(laptop_session.DescribeResume("laptop", [binding_id]), m_cancel.Token));

		var responses = CompleteResponsesAsync(desktop_link, 1);
		var pumping = laptop_session.PumpAsync(laptop_link, m_cancel.Token);
		await Assert.ThrowsAsync<ProtocolException>(() => desktop_session.ReplayAsync(desktop_link, [binding_id], m_cancel.Token));
		await responses;
		var refusal = await Assert.ThrowsAsync<ProtocolException>(async () => await pumping.WaitAsync(TimeSpan.FromSeconds(15), m_cancel.Token));

		// Asserting the reason keeps this from passing because the binding was simply never known.
		Assert.Contains("revoked", refusal.Message, StringComparison.OrdinalIgnoreCase);
		Assert.Null(laptop_store.Find(sent.MessageId));
	}

	// A send that was in flight when the link died is left for a person, not retried behind their back.
	[Fact]
	public async Task Work_in_flight_when_the_link_dies_is_left_unresolved()
	{
		using var desktop_store = NewStore();
		var (desktop_grants, laptop_grants, binding_id) = SharedBinding();

		var sent = Work(binding_id, 0);
		desktop_store.Enqueue(sent, "outbound");

		var (desktop_link, laptop_link) = await ConnectedPair();
		using var __ = laptop_link;

		using var laptop_store = NewStore();
		var desktop_session = new PeerSession(desktop_store, desktop_grants);
		var laptop_session = new PeerSession(laptop_store, laptop_grants);

		// The exchange is a round trip, so the peer has to take part even though it never acknowledges the work.
		await Task.WhenAll(
			desktop_link.ExchangeResumeAsync(desktop_session.DescribeResume("desktop", [binding_id]), m_cancel.Token),
			laptop_link.ExchangeResumeAsync(laptop_session.DescribeResume("laptop", [binding_id]), m_cancel.Token));

		// The peer never acknowledges, so the sender cannot know whether the work was admitted.
		var replaying = desktop_session.ReplayAsync(desktop_link, [binding_id], m_cancel.Token);
		await Task.Delay(100, m_cancel.Token);
		desktop_link.Dispose();
		await Assert.ThrowsAnyAsync<Exception>(() => replaying);

		desktop_store.MarkUnacknowledgedAsUnknown(binding_id, "the link dropped");

		Assert.Equal([sent.MessageId], desktop_store.Unresolved(binding_id).Select(x => x.MessageId));
		Assert.Empty(desktop_store.Replay(binding_id, "outbound", after_sequence: -1));
	}

	public void Dispose()
	{
		m_cancel.Dispose();
		m_desktop_identity.Dispose();
		m_laptop_identity.Dispose();

		foreach (var path in m_paths)
		{
			foreach (var suffix in new[] { "", "-wal", "-shm" })
				File.Delete(path + suffix);
		}
	}
}
