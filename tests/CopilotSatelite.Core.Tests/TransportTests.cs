using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

public sealed class ResumeTests : IDisposable
{
	private readonly string m_path = Path.Combine(Path.GetTempPath(), $"satelite-{Ids.New()}.db");

	private static Envelope At(string binding_id, SessionRef source, SessionRef target, long sequence)
	{
		return Make.Envelope(source: source, target: target, binding_id: binding_id, sequence: sequence);
	}

	[Fact]
	public void A_side_holding_nothing_asks_for_the_whole_stream()
	{
		using var store = new Store(m_path);
		Assert.Equal(-1L, store.HighestContiguous(Ids.New(), "inbound"));
	}

	[Fact]
	public void The_watermark_stops_at_the_first_gap_so_the_gap_is_re_sent()
	{
		using var store = new Store(m_path);
		var binding_id = Ids.New();
		var source = Make.Session();
		var target = Make.Session();

		// Sequence 2 arrived but 1 did not, which must not be read as "everything up to 2 was received".
		store.Enqueue(At(binding_id, source, target, 0), "inbound");
		store.Enqueue(At(binding_id, source, target, 2), "inbound");

		Assert.Equal(0L, store.HighestContiguous(binding_id, "inbound"));
	}

	[Fact]
	public void Filling_a_gap_advances_the_watermark_past_what_had_already_arrived()
	{
		using var store = new Store(m_path);
		var binding_id = Ids.New();
		var source = Make.Session();
		var target = Make.Session();

		store.Enqueue(At(binding_id, source, target, 0), "inbound");
		store.Enqueue(At(binding_id, source, target, 2), "inbound");
		store.Enqueue(At(binding_id, source, target, 1), "inbound");

		Assert.Equal(2L, store.HighestContiguous(binding_id, "inbound"));
	}

	[Fact]
	public void A_watermark_counts_only_what_was_durably_stored()
	{
		var binding_id = Ids.New();
		var source = Make.Session();
		var target = Make.Session();

		using (var store = new Store(m_path))
		{
			store.Enqueue(At(binding_id, source, target, 0), "inbound");
			store.Enqueue(At(binding_id, source, target, 1), "inbound");
		}

		using var reopened = new Store(m_path);
		Assert.Equal(1L, reopened.HighestContiguous(binding_id, "inbound"));
	}

	[Fact]
	public void Replay_sends_only_what_the_peer_is_missing()
	{
		using var store = new Store(m_path);
		var binding_id = Ids.New();
		var source = Make.Session();
		var target = Make.Session();

		for (var i = 0; i != 4; ++i)
			store.Enqueue(At(binding_id, source, target, i), "outbound");

		var replay = store.Replay(binding_id, "outbound", after_sequence: 1);

		Assert.Equal([2L, 3L], replay.Select(x => x.Sequence));
	}

	[Fact]
	public void A_peer_that_lost_its_store_receives_the_stream_from_the_beginning()
	{
		using var store = new Store(m_path);
		var binding_id = Ids.New();
		var source = Make.Session();
		var target = Make.Session();

		for (var i = 0; i != 3; ++i)
			store.Enqueue(At(binding_id, source, target, i), "outbound");

		Assert.Equal(3, store.Replay(binding_id, "outbound", after_sequence: -1).Count);
	}

	// A reconnect must not become a way for work that lost its authority to reach the peer after all.
	[Fact]
	public void Replay_never_re_sends_work_whose_authority_was_withdrawn()
	{
		using var store = new Store(m_path);
		var binding_id = Ids.New();
		var source = Make.Session();
		var target = Make.Session();

		store.Enqueue(At(binding_id, source, target, 0), "outbound");
		store.Enqueue(At(binding_id, source, target, 1), "outbound");
		store.InvalidateGeneration(source, "sender reloaded");

		Assert.Empty(store.Replay(binding_id, "outbound", after_sequence: -1));
	}

	public void Dispose()
	{
		foreach (var suffix in new[] { "", "-wal", "-shm" })
			File.Delete(m_path + suffix);
	}
}

public class PeerTrustTests
{
	[Fact]
	public void A_peer_presenting_no_certificate_is_refused()
	{
		var trust = new PeerTrust();
		var error = Assert.Throws<PeerRejectedException>(() => trust.Verify(null));
		Assert.Equal(EPeerRejection.NoCertificate, error.Reason);
	}

	[Fact]
	public void An_unpaired_peer_is_refused_even_with_a_well_formed_certificate()
	{
		var trust = new PeerTrust();
		using var stranger = DeviceIdentity.Create("stranger");

		var error = Assert.Throws<PeerRejectedException>(() => trust.Verify(stranger));
		Assert.Equal(EPeerRejection.NotPaired, error.Reason);
	}

	[Fact]
	public void A_paired_peer_is_recognised_by_its_pinned_fingerprint()
	{
		var trust = new PeerTrust();
		using var peer = DeviceIdentity.Create("laptop");
		trust.Pair(new PairedPeer("laptop", PeerTrust.Fingerprint(peer), "Paul's laptop", new string('f', 64)));

		Assert.Equal("laptop", trust.Verify(peer).DeviceId);
	}

	// Pairing binds a key, not a name: a different key claiming the same device must not inherit its trust.
	[Fact]
	public void A_different_key_claiming_a_paired_device_name_is_refused()
	{
		var trust = new PeerTrust();
		using var genuine = DeviceIdentity.Create("laptop");
		using var impostor = DeviceIdentity.Create("laptop");
		trust.Pair(new PairedPeer("laptop", PeerTrust.Fingerprint(genuine), "Paul's laptop", new string('f', 64)));

		var error = Assert.Throws<PeerRejectedException>(() => trust.Verify(impostor));
		Assert.Equal(EPeerRejection.NotPaired, error.Reason);
	}

	[Fact]
	public void Forgetting_a_peer_withdraws_its_trust()
	{
		var trust = new PeerTrust();
		using var peer = DeviceIdentity.Create("laptop");
		trust.Pair(new PairedPeer("laptop", PeerTrust.Fingerprint(peer), "Paul's laptop", new string('f', 64)));

		trust.Forget("laptop");

		Assert.Throws<PeerRejectedException>(() => trust.Verify(peer));
		Assert.Empty(trust.Peers);
	}

	[Fact]
	public void The_same_certificate_fingerprints_identically_on_both_machines()
	{
		using var peer = DeviceIdentity.Create("desktop");
		using var restored = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(peer.RawData);

		Assert.Equal(PeerTrust.Fingerprint(peer), PeerTrust.Fingerprint(restored));
	}
}


// The link is exercised over a real socket and a real TLS handshake, because the properties worth proving are
// that an unpaired peer is actually refused and that the resume exchange does not eat the first envelope.
public sealed class PeerLinkTests : IDisposable
{
	private readonly CancellationTokenSource m_cancel = new(TimeSpan.FromSeconds(30));

	private static ResumeRequest Resume(string device_id, Dictionary<string, long>? watermarks = null)
	{
		return new ResumeRequest { Version = Protocol.Version, DeviceId = device_id, Watermarks = watermarks ?? [] };
	}

	private static (TcpListener listener, int port) Listener()
	{
		var listener = new TcpListener(IPAddress.Loopback, 0);
		listener.Start();
		return (listener, ((IPEndPoint)listener.LocalEndpoint).Port);
	}

	// A pair that has pinned each other's certificates, which is the only configuration that should connect.
	private static (PeerTrust server, PeerTrust client) MutualTrust(X509Certificate2 server_identity, X509Certificate2 client_identity)
	{
		var server = new PeerTrust();
		server.Pair(new PairedPeer("laptop", PeerTrust.Fingerprint(client_identity), "Laptop", new string('f', 64)));

		var client = new PeerTrust();
		client.Pair(new PairedPeer("desktop", PeerTrust.Fingerprint(server_identity), "Desktop", new string('f', 64)));

		return (server, client);
	}

	[Fact]
	public async Task A_mutually_paired_pair_completes_a_handshake_and_exchanges_resume_state()
	{
		using var server_identity = DeviceIdentity.Create("desktop");
		using var client_identity = DeviceIdentity.Create("laptop");
		var (server_trust, client_trust) = MutualTrust(server_identity, client_identity);

		var (listener, port) = Listener();
		using var _ = listener;

		var binding_id = Ids.New();
		var accept = Task.Run(async () =>
		{
			var socket = await listener.AcceptTcpClientAsync(m_cancel.Token);
			var link = await PeerLink.AcceptAsync(socket.GetStream(), server_identity, server_trust, m_cancel.Token);
			await link.ExchangeResumeAsync(Resume("desktop"), m_cancel.Token);
			return link;
		});

		using var client_socket = new TcpClient();
		await client_socket.ConnectAsync(IPAddress.Loopback, port, m_cancel.Token);
		using var client_link = await PeerLink.ConnectAsync(client_socket.GetStream(), client_identity, client_trust, "desktop", m_cancel.Token);
		await client_link.ExchangeResumeAsync(Resume("laptop", new Dictionary<string, long> { [binding_id] = 4 }), m_cancel.Token);

		using var server_link = await accept;

		Assert.Equal("laptop", server_link.Peer.DeviceId);
		Assert.Equal("desktop", client_link.Peer.DeviceId);
		Assert.Equal(4L, server_link.TheirResume.Watermarks[binding_id]);
	}

	[Fact]
	public async Task An_unpaired_peer_cannot_complete_the_handshake()
	{
		using var server_identity = DeviceIdentity.Create("desktop");
		using var stranger = DeviceIdentity.Create("stranger");

		// The server has paired with nobody, so the stranger's certificate matches no pinned fingerprint.
		var server_trust = new PeerTrust();
		var stranger_trust = new PeerTrust();
		stranger_trust.Pair(new PairedPeer("desktop", PeerTrust.Fingerprint(server_identity), "Desktop", new string('f', 64)));

		var (listener, port) = Listener();
		using var _ = listener;

		var accept = Task.Run(async () =>
		{
			var socket = await listener.AcceptTcpClientAsync(m_cancel.Token);
			var link = await PeerLink.AcceptAsync(socket.GetStream(), server_identity, server_trust, m_cancel.Token);
			return await link.ExchangeResumeAsync(Resume("desktop"), m_cancel.Token);
		});

		using var client_socket = new TcpClient();
		await client_socket.ConnectAsync(IPAddress.Loopback, port, m_cancel.Token);

		// A rejection by the peer is not visible until the link is used, so the refusal is asserted across the
		// whole sequence a caller must complete before it may trust the connection.
		await Assert.ThrowsAnyAsync<Exception>(async () =>
		{
			var link = await PeerLink.ConnectAsync(client_socket.GetStream(), stranger, stranger_trust, "desktop", m_cancel.Token);
			await link.ExchangeResumeAsync(Resume("stranger"), m_cancel.Token);
		});

		await Assert.ThrowsAnyAsync<Exception>(async () => await accept);
	}

	[Fact]
	public async Task A_peer_trusting_an_unpaired_server_refuses_it()
	{
		using var server_identity = DeviceIdentity.Create("desktop");
		using var client_identity = DeviceIdentity.Create("laptop");

		var server_trust = new PeerTrust();
		server_trust.Pair(new PairedPeer("laptop", PeerTrust.Fingerprint(client_identity), "Laptop", new string('f', 64)));

		// The client has not paired with this server, so it must refuse even though the server would accept it.
		var client_trust = new PeerTrust();

		var (listener, port) = Listener();
		using var _ = listener;

		var accept = Task.Run(async () =>
		{
			var socket = await listener.AcceptTcpClientAsync(m_cancel.Token);
			var link = await PeerLink.AcceptAsync(socket.GetStream(), server_identity, server_trust, m_cancel.Token);
			return await link.ExchangeResumeAsync(Resume("desktop"), m_cancel.Token);
		});

		using var client_socket = new TcpClient();
		await client_socket.ConnectAsync(IPAddress.Loopback, port, m_cancel.Token);

		await Assert.ThrowsAnyAsync<Exception>(async () =>
			await PeerLink.ConnectAsync(client_socket.GetStream(), client_identity, client_trust, "desktop", m_cancel.Token));

		// The server is only told it has no peer once it tries to use the link.
		await Assert.ThrowsAnyAsync<Exception>(async () => await accept);
	}

	// A peer running an incompatible protocol must be refused during the exchange, not discovered later by a
	// message neither side can interpret.
	[Fact]
	public async Task A_peer_speaking_a_different_protocol_version_is_refused()
	{
		using var server_identity = DeviceIdentity.Create("desktop");
		using var client_identity = DeviceIdentity.Create("laptop");
		var (server_trust, client_trust) = MutualTrust(server_identity, client_identity);

		var (listener, port) = Listener();
		using var _ = listener;

		var accept = Task.Run(async () =>
		{
			var socket = await listener.AcceptTcpClientAsync(m_cancel.Token);
			var link = await PeerLink.AcceptAsync(socket.GetStream(), server_identity, server_trust, m_cancel.Token);
			return await link.ExchangeResumeAsync(Resume("desktop"), m_cancel.Token);
		});

		using var client_socket = new TcpClient();
		await client_socket.ConnectAsync(IPAddress.Loopback, port, m_cancel.Token);
		using var client_link = await PeerLink.ConnectAsync(client_socket.GetStream(), client_identity, client_trust, "desktop", m_cancel.Token);

		var newer = Resume("laptop") with { Version = Protocol.Version + 1 };

		await Assert.ThrowsAsync<ProtocolException>(async () => await client_link.ExchangeResumeAsync(newer, m_cancel.Token));
		await Assert.ThrowsAsync<ProtocolException>(async () => await accept);
	}

	// A reconnecting peer replays immediately after declaring its resume state, so envelopes can be waiting in
	// the connection before the other side reads its resume line. Anything buffered with that line must survive.
	[Fact]
	public async Task An_envelope_arriving_with_the_resume_line_is_not_swallowed()
	{
		using var server_identity = DeviceIdentity.Create("desktop");
		using var client_identity = DeviceIdentity.Create("laptop");
		var (server_trust, client_trust) = MutualTrust(server_identity, client_identity);

		var (listener, port) = Listener();
		using var _ = listener;

		var sent = Make.Envelope();
		var client_ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		// The server delays its exchange until the client's resume line and first envelope are both in flight.
		var accept = Task.Run(async () =>
		{
			var socket = await listener.AcceptTcpClientAsync(m_cancel.Token);
			var link = await PeerLink.AcceptAsync(socket.GetStream(), server_identity, server_trust, m_cancel.Token);
			await client_ready.Task.WaitAsync(m_cancel.Token);
			await link.ExchangeResumeAsync(Resume("desktop"), m_cancel.Token);
			return link;
		});

		using var client_socket = new TcpClient();
		await client_socket.ConnectAsync(IPAddress.Loopback, port, m_cancel.Token);
		using var client_link = await PeerLink.ConnectAsync(client_socket.GetStream(), client_identity, client_trust, "desktop", m_cancel.Token);

		var exchange = client_link.ExchangeResumeAsync(Resume("laptop"), m_cancel.Token);
		var sending = client_link.SendAsync(sent, m_cancel.Token);

		// Give both frames time to arrive before the server reads anything at all.
		await Task.Delay(250, m_cancel.Token);
		client_ready.SetResult();

		using var server_link = await accept;
		await exchange;

		var received = await server_link.ReceiveAsync(m_cancel.Token).WaitAsync(TimeSpan.FromSeconds(10), m_cancel.Token);
		await server_link.RespondAsync(received!.MessageId, new PeerAcknowledged(received.MessageId), m_cancel.Token);
		var response = await client_link.ReceiveFrameAsync(m_cancel.Token)
			?? throw new InvalidOperationException("The server closed before acknowledging the envelope.");
		client_link.Complete(response);
		await sending;

		Assert.Equal(sent.MessageId, received.MessageId);
	}

	public void Dispose()
	{
		m_cancel.Dispose();
	}
}
