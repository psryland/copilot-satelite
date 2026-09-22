using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CopilotSatelite.Core;

// What each side tells the other it already holds, so the peer knows where to resume from. Sent once per
// connection, before any message traffic.
public sealed record ResumeRequest
{
	public required int Version { get; init; }
	public required string DeviceId { get; init; }

	// The highest sequence held without a gap, per binding. A binding absent from this map is resumed from the
	// beginning, which is what makes a peer that lost its store recover rather than silently skip work.
	public required Dictionary<string, long> Watermarks { get; init; }
}

// A peer link carrying envelopes over an authenticated, pinned TLS connection. It is deliberately ignorant of
// what the messages mean: admission and execution decisions belong to the session that receives them.
public sealed class PeerLink : IDisposable
{
	private readonly SslStream m_stream;
	private readonly StreamReader m_reader;
	private readonly StreamWriter m_writer;
	private ResumeRequest? m_resume;

	private PeerLink(SslStream stream, PairedPeer peer)
	{
		m_stream = stream;
		m_reader = new StreamReader(stream, Encoding.UTF8, false, 1024, leaveOpen: true);
		m_writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
		Peer = peer;
	}

	public PairedPeer Peer { get; }

	// The peer's starting point, available once the resume exchange has completed.
	public ResumeRequest TheirResume
	{
		get => m_resume ?? throw new InvalidOperationException("The resume state has not been exchanged on this link yet.");
	}

	public static JsonSerializerOptions Json { get; } = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
	};

	// Accepting a peer establishes the pinned, mutually authenticated connection. Under TLS 1.3 a rejection by
	// the other side is not reported until the connection is used, so a caller must complete the resume exchange
	// before treating the peer as trusted: success here alone does not mean the peer accepted us.
	public static async Task<PeerLink> AcceptAsync(Stream transport, X509Certificate2 own, PeerTrust trust, CancellationToken cancel)
	{
		var stream = new SslStream(transport, leaveInnerStreamOpen: false);
		PairedPeer? verified = null;

		try
		{
			await stream.AuthenticateAsServerAsync(PeerTls.Server(own, trust, peer => verified = peer), cancel).ConfigureAwait(false);
			return new PeerLink(stream, Verified(verified));
		}
		catch
		{
			await stream.DisposeAsync().ConfigureAwait(false);
			throw;
		}
	}

	public static async Task<PeerLink> ConnectAsync(Stream transport, X509Certificate2 own, PeerTrust trust, string target_host, CancellationToken cancel)
	{
		var stream = new SslStream(transport, leaveInnerStreamOpen: false);
		PairedPeer? verified = null;

		try
		{
			await stream.AuthenticateAsClientAsync(PeerTls.Client(own, trust, target_host, peer => verified = peer), cancel).ConfigureAwait(false);
			return new PeerLink(stream, Verified(verified));
		}
		catch
		{
			await stream.DisposeAsync().ConfigureAwait(false);
			throw;
		}
	}

	// Both sides declare where they are in the stream. The link's own reader is used throughout: a reader created
	// just for the exchange would buffer ahead and silently discard envelopes the peer had already sent.
	public async Task<ResumeRequest> ExchangeResumeAsync(ResumeRequest ours, CancellationToken cancel)
	{
		// Writing before reading is safe because a resume frame fits in the transport buffers.
		await m_writer.WriteLineAsync(JsonSerializer.Serialize(ours, Json).AsMemory(), cancel).ConfigureAwait(false);

		var line = await m_reader.ReadLineAsync(cancel).ConfigureAwait(false)
			?? throw new ProtocolException("The peer closed the connection before sending its resume state.");

		var theirs = JsonSerializer.Deserialize<ResumeRequest>(line, Json)
			?? throw new ProtocolException("The peer sent an empty resume state.");

		if (theirs.Version != ours.Version)
			throw new ProtocolException($"The peer speaks protocol version {theirs.Version}; this link speaks {ours.Version}.");

		m_resume = theirs;
		return theirs;
	}

	// The validation callback is the only place a peer is identified. If it never ran, the handshake cannot be
	// treated as authenticated no matter what else succeeded.
	private static PairedPeer Verified(PairedPeer? peer)
	{
		return peer ?? throw new PeerRejectedException(EPeerRejection.NotPaired, "The handshake completed without identifying a paired peer.");
	}

	public async Task SendAsync(Envelope message, CancellationToken cancel)
	{
		Protocol.Validate(message);
		await m_writer.WriteLineAsync(Protocol.Serialize(message).AsMemory(), cancel).ConfigureAwait(false);
	}

	public async Task<Envelope?> ReceiveAsync(CancellationToken cancel)
	{
		var line = await m_reader.ReadLineAsync(cancel).ConfigureAwait(false);
		return line is null ? null : Protocol.Deserialize(line);
	}

	public void Dispose()
	{
		m_reader.Dispose();
		m_writer.Dispose();
		m_stream.Dispose();
	}
}

// Drives one peer link: replays whatever the peer is missing, then pumps messages in both directions. Delivery
// state is recorded as it happens so an interrupted connection leaves an accurate record rather than a guess.
public sealed class PeerSession(Store store, GrantBook grants)
{
	private readonly Store m_store = store;
	private readonly GrantBook m_grants = grants;

	// Built from the inbox, because a watermark must describe what was durably stored rather than what was
	// merely seen: anything not written would otherwise never be re-sent after a crash.
	public ResumeRequest DescribeResume(string device_id, IEnumerable<string> binding_ids)
	{
		var watermarks = new Dictionary<string, long>();
		foreach (var binding_id in binding_ids)
			watermarks[binding_id] = m_store.HighestContiguous(binding_id, "inbound");

		return new ResumeRequest { Version = Protocol.Version, DeviceId = device_id, Watermarks = watermarks };
	}

	// Re-sends everything the peer's watermark says it is missing. A binding the peer did not mention is replayed
	// in full, which is the honest interpretation of "I have nothing for this binding".
	public async Task ReplayAsync(PeerLink link, IEnumerable<string> binding_ids, CancellationToken cancel)
	{
		foreach (var binding_id in binding_ids)
		{
			var watermark = link.TheirResume.Watermarks.GetValueOrDefault(binding_id, -1L);
			foreach (var row in m_store.Replay(binding_id, "outbound", watermark))
			{
				await link.SendAsync(Protocol.Deserialize(row.Frame), cancel).ConfigureAwait(false);
				m_store.TransportResult(row.MessageId, ETransportState.Accepted, null);
			}
		}
	}

	// Receives until the peer closes, handing each message to whatever accepts it. A duplicate is absorbed by the
	// store's durable-ID check, and an envelope that fails validation or authorization ends the connection rather
	// than being skipped: continuing would leave a gap that the watermark would later report as received.
	public async Task PumpAsync(PeerLink link, Func<Envelope, CancellationToken, Task> accept, CancellationToken cancel)
	{
		while (!cancel.IsCancellationRequested)
		{
			var message = await link.ReceiveAsync(cancel).ConfigureAwait(false);
			if (message is null)
				return;

			await accept(message, cancel).ConfigureAwait(false);
		}
	}

	// Pumps into the store alone, for a bridge with no local session to route to. A host supplies its own accept
	// so that arriving work is also delivered.
	public Task PumpAsync(PeerLink link, CancellationToken cancel)
	{
		return PumpAsync(link, Record, cancel);
	}

	private Task Record(Envelope message, CancellationToken cancel)
	{
		m_grants.Authorize(message);
		m_store.Enqueue(message, "inbound");
		return Task.CompletedTask;
	}
}

// The LAN-facing listener. It binds only for peer traffic; local sessions reach the bridge through the named
// pipe, so nothing a session does is exposed to the network by this endpoint.
public sealed class PeerListener(IPEndPoint endpoint) : IDisposable
{
	private readonly TcpListener m_listener = new(endpoint);

	public IPEndPoint Endpoint => (IPEndPoint)m_listener.LocalEndpoint;

	public void Start()
	{
		m_listener.Start();
	}

	public async Task<Stream> AcceptAsync(CancellationToken cancel)
	{
		var client = await m_listener.AcceptTcpClientAsync(cancel).ConfigureAwait(false);
		return client.GetStream();
	}

	public void Dispose()
	{
		m_listener.Dispose();
	}
}
