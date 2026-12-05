using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Collections.Concurrent;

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

	// Revocation is authority state rather than message progress. Repeating it on every connection means a
	// machine that was offline when access was withdrawn still converges before either side replays work.
	public Dictionary<string, string> Revocations { get; init; } = [];
}

// The live offers visible to an authenticated peer. The worker identity stays private until the peer binds;
// the label is the human-facing name and the opaque share id is the authority the bind request names.
public sealed record PeerOffer(string ShareId, string Label);

public sealed record PeerOffersRequest;
public sealed record PeerOffersResult(IReadOnlyList<PeerOffer> Offers);
public sealed record PeerBindRequest(string ShareId, SessionRef Proxy);

// The worker label lets the proxy machine name the session it now controls without another round trip.
public sealed record PeerBindResult(Binding Binding, string WorkerLabel);
public sealed record PeerRevokeRequest(string BindingId, string Reason);

// Asks the other machine which repositories are configured in its Copilot app.
public sealed record PeerProjectsRequest;
public sealed record PeerProjectsResult(IReadOnlyList<CopilotProject> Projects);

// Asks the other machine to create a Copilot session on one of its repositories and to let the asking machine
// control it. A null Model uses Copilot's default there. The result is the offer for that session, which the asking
// machine binds to like any other offer.
public sealed record PeerLaunchRequest(string ProjectId, string? Model = null);
public sealed record PeerLaunchResult(string ShareId, string Label);

// Asks the other machine which models its Copilot app can run.
public sealed record PeerModelsRequest;
public sealed record PeerModelsResult(IReadOnlyList<CopilotModel> Models);

// Asks the other machine to archive the Copilot session that the asking machine controls through one binding.
public sealed record PeerArchiveRequest(string BindingId);

// The repositories configured in the Copilot app on one paired machine.
public sealed record PeerProjects(PairedPeer Peer, IReadOnlyList<CopilotProject> Projects);

// What a machine does when a paired machine asks it to list its repositories or models, to start a session, or to
// archive a session it controls.
public interface IRemoteLaunchHandler
{
	Task<IReadOnlyList<CopilotProject>> ProjectsAsync(CancellationToken cancel);
	Task<IReadOnlyList<CopilotModel>> ModelsAsync(CancellationToken cancel);
	Task<PeerLaunchResult> LaunchAsync(PairedPeer requester, string project_id, string? model, CancellationToken cancel);
	Task ArchiveAsync(PairedPeer requester, string binding_id, CancellationToken cancel);
}
public sealed record PeerAcknowledged(string Id);
public sealed record PeerFailure(string Reason);

// Post-handshake traffic is typed because durable envelopes and live grant negotiation have different
// semantics. Correlation is required on every frame so concurrent requests cannot consume one another's reply.
public enum EPeerFrameKind
{
	Envelope,
	Offers,
	Bind,
	Revoke,
	Projects,
	Models,
	Launch,
	Archive,
	Result,
	Failure,
}

public sealed record PeerFrame
{
	public required int Version { get; init; }
	public required EPeerFrameKind Kind { get; init; }
	public required string CorrelationId { get; init; }
	public required JsonElement Payload { get; init; }
}

// A peer link carrying durable envelopes and live grant requests over an authenticated, pinned TLS connection.
// Admission and execution decisions still belong to the session that receives an envelope.
public sealed class PeerLink : IDisposable
{
	private readonly SslStream m_stream;
	private readonly StreamReader m_reader;
	private readonly StreamWriter m_writer;
	private readonly SemaphoreSlim m_writing = new(1, 1);
	private readonly ConcurrentDictionary<string, TaskCompletionSource<PeerFrame>> m_pending = new();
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
		var completion = new TaskCompletionSource<PeerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
		if (!m_pending.TryAdd(message.MessageId, completion))
			throw new InvalidOperationException("An envelope send reused a message identifier.");

		try
		{
			// Completion means the peer durably accepted this exact envelope, not merely that the local TLS
			// stream buffered its bytes.
			await SendFrameAsync(Frame(EPeerFrameKind.Envelope, message.MessageId, message), cancel).ConfigureAwait(false);
			var response = await completion.Task.WaitAsync(cancel).ConfigureAwait(false);
			if (response.Kind == EPeerFrameKind.Failure)
				throw new ProtocolException(Read<PeerFailure>(response).Reason);

			if (response.Kind != EPeerFrameKind.Result)
				throw new ProtocolException($"An envelope send received an unexpected {response.Kind} response.");

			var accepted = Read<PeerAcknowledged>(response);
			if (accepted.Id != message.MessageId)
				throw new ProtocolException("The peer acknowledged a different envelope.");
		}
		finally
		{
			m_pending.TryRemove(message.MessageId, out _);
		}
	}

	public async Task<Envelope?> ReceiveAsync(CancellationToken cancel)
	{
		var frame = await ReceiveFrameAsync(cancel).ConfigureAwait(false);
		if (frame is null)
			return null;

		if (frame.Kind != EPeerFrameKind.Envelope)
			throw new ProtocolException($"Expected an envelope but received a {frame.Kind} peer frame.");

		return Read<Envelope>(frame);
	}

	// Sends a live peer request and waits for the response consumed by the one read pump. The authenticated link
	// supplies the caller identity; no device identifier from the request is trusted.
	public async Task<TResult> RequestAsync<TRequest, TResult>(EPeerFrameKind kind, TRequest request, CancellationToken cancel)
	{
		if (kind is not EPeerFrameKind.Offers and not EPeerFrameKind.Bind and not EPeerFrameKind.Revoke and not EPeerFrameKind.Projects 		and not EPeerFrameKind.Launch and not EPeerFrameKind.Models and not EPeerFrameKind.Archive)
			throw new ArgumentOutOfRangeException(nameof(kind), kind, "Only peer request kinds can await a result.");

		var correlation_id = Ids.New();
		var completion = new TaskCompletionSource<PeerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
		if (!m_pending.TryAdd(correlation_id, completion))
			throw new InvalidOperationException("A peer request reused a correlation identifier.");

		try
		{
			await SendFrameAsync(Frame(kind, correlation_id, request), cancel).ConfigureAwait(false);
			var response = await completion.Task.WaitAsync(cancel).ConfigureAwait(false);
			if (response.Kind == EPeerFrameKind.Failure)
				throw new ProtocolException(Read<PeerFailure>(response).Reason);

			if (response.Kind != EPeerFrameKind.Result)
				throw new ProtocolException($"A peer request received an unexpected {response.Kind} response.");

			return Read<TResult>(response);
		}
		finally
		{
			m_pending.TryRemove(correlation_id, out _);
		}
	}

	// The peer session owns the sole read loop and gives result frames back here so request callers can await
	// them without a second reader racing for bytes from the TLS stream.
	public void Complete(PeerFrame frame)
	{
		if (frame.Kind is not EPeerFrameKind.Result and not EPeerFrameKind.Failure)
			throw new ArgumentOutOfRangeException(nameof(frame), frame.Kind, "Only result frames complete a peer request.");

		if (m_pending.TryGetValue(frame.CorrelationId, out var completion))
			completion.TrySetResult(frame);
	}

	public Task RespondAsync<T>(string correlation_id, T result, CancellationToken cancel)
	{
		return SendFrameAsync(Frame(EPeerFrameKind.Result, correlation_id, result), cancel);
	}

	public Task RefuseAsync(string correlation_id, string reason, CancellationToken cancel)
	{
		return SendFrameAsync(Frame(EPeerFrameKind.Failure, correlation_id, new PeerFailure(reason)), cancel);
	}

	public async Task<PeerFrame?> ReceiveFrameAsync(CancellationToken cancel)
	{
		var line = await m_reader.ReadLineAsync(cancel).ConfigureAwait(false);
		if (line is null)
			return null;

		PeerFrame? frame;
		try
		{
			frame = JsonSerializer.Deserialize<PeerFrame>(line, Json);
		}
		catch (JsonException error)
		{
			throw new ProtocolException($"Malformed peer frame: {error.Message}");
		}

		if (frame is null || frame.Version != Protocol.Version || !Ids.IsId(frame.CorrelationId) || frame.Payload.ValueKind != JsonValueKind.Object)
			throw new ProtocolException("Malformed peer frame.");

		return frame;
	}

	private static PeerFrame Frame<T>(EPeerFrameKind kind, string correlation_id, T payload)
	{
		return new PeerFrame
		{
			Version = Protocol.Version,
			Kind = kind,
			CorrelationId = correlation_id,
			Payload = JsonSerializer.SerializeToElement(payload, Json),
		};
	}

	private static T Read<T>(PeerFrame frame)
	{
		var value = frame.Payload.Deserialize<T>(Json);
		return value ?? throw new ProtocolException($"A {frame.Kind} peer frame carried no usable {typeof(T).Name}.");
	}

	// Replay, ordinary sends, responses, and requests all share one stream. Serializing writes prevents two
	// complete JSON lines from being interleaved when those paths run concurrently.
	private async Task SendFrameAsync(PeerFrame frame, CancellationToken cancel)
	{
		await m_writing.WaitAsync(cancel).ConfigureAwait(false);
		try
		{
			await m_writer.WriteLineAsync(JsonSerializer.Serialize(frame, Json).AsMemory(), cancel).ConfigureAwait(false);
		}
		finally
		{
			m_writing.Release();
		}
	}

	public void Dispose()
	{
		var error = new IOException("The peer link closed before answering the request.");
		foreach (var completion in m_pending.Values)
			completion.TrySetException(error);

		m_pending.Clear();
		m_writing.Dispose();
		m_reader.Dispose();
		m_writer.Dispose();
		m_stream.Dispose();
	}
}

// Drives one peer link: replays whatever the peer is missing, then pumps messages in both directions. Delivery
// state is recorded as it happens so an interrupted connection leaves an accurate record rather than a guess.
public sealed class PeerSession(Store store, GrantBook grants, IRemoteLaunchHandler? launcher = null)
{
	// The maximum wait for the peer to prove that one envelope reached durable storage.
	public static readonly TimeSpan EnvelopeAcknowledgementTimeout = TimeSpan.FromSeconds(30);

	private readonly Store m_store = store;
	private readonly GrantBook m_grants = grants;
	private readonly IRemoteLaunchHandler? m_launcher = launcher;

	// Built from the inbox, because a watermark must describe what was durably stored rather than what was
	// merely seen: anything not written would otherwise never be re-sent after a crash. Only the bindings with
	// 'peer_device_id' are described, so one paired machine never learns about another machine's bindings.
	public ResumeRequest DescribeResume(string device_id, string peer_device_id)
	{
		// Every known binding with this peer declares a watermark, including a revoked one, so the peer does not re-send
		// work for it and trip the authorization that would end the connection.
		var bindings = m_grants.Bindings.Where(x => x.PeerDeviceId == peer_device_id).ToList();
		var watermarks = new Dictionary<string, long>();
		foreach (var binding in bindings)
			watermarks[binding.Binding.BindingId] = m_store.HighestContiguous(binding.Binding.BindingId, "inbound");

		var revocations = bindings
			.Where(x => x.State != EBindingState.Active)
			.ToDictionary(x => x.Binding.BindingId, x => x.Reason ?? x.State.ToString());
		return new ResumeRequest { Version = Protocol.Version, DeviceId = device_id, Watermarks = watermarks, Revocations = revocations };
	}

	// Re-sends everything the peer's watermark says it is missing. The link's read pump must already be active
	// so each durable acknowledgement can complete the corresponding send.
	public Task ReplayAsync(PeerLink link, IEnumerable<string> binding_ids, CancellationToken cancel)
	{
		// Direct callers use the same production acknowledgement bound as the router.
		return ReplayAsync(link, binding_ids, EnvelopeAcknowledgementTimeout, cancel);
	}

	// Re-sends missing work with a caller-selected acknowledgement bound for focused timeout testing.
	public async Task ReplayAsync(PeerLink link, IEnumerable<string> binding_ids, TimeSpan acknowledgement_timeout, CancellationToken cancel)
	{
		// Replay each binding from the durable point the peer reported during resume.
		foreach (var binding_id in binding_ids)
		{
			// Preserve sequence order and bound each acknowledgement independently so a large backlog does not
			// share one shrinking timeout.
			var watermark = link.TheirResume.Watermarks.GetValueOrDefault(binding_id, -1L);
			foreach (var row in m_store.Replay(binding_id, "outbound", watermark))
			{
				// Mark attempted work before sending because losing the link makes its admission ambiguous.
				using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
				timeout.CancelAfter(acknowledgement_timeout);
				try
				{
					// Durable acknowledgement is the only transition from in-flight to accepted.
					m_store.TransportResult(row.MessageId, ETransportState.InFlight, null);
					await link.SendAsync(Protocol.Deserialize(row.Frame), timeout.Token).ConfigureAwait(false);
					m_store.TransportResult(row.MessageId, ETransportState.Accepted, null);
				}
				catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
				{
					// A timeout cannot distinguish a lost acknowledgement from lost work.
					var reason = $"The paired machine did not acknowledge replayed work within {acknowledgement_timeout.TotalSeconds:0.###} seconds.";
					m_store.DeliveryResult(row.MessageId, EDeliveryState.AdmissionUnknown, reason);
					throw new TimeoutException(reason);
				}
				catch (Exception error)
				{
					// Any other link failure after the attempt has the same ambiguous delivery outcome.
					m_store.DeliveryResult(row.MessageId, EDeliveryState.AdmissionUnknown, error.Message);
					throw;
				}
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
			var frame = await link.ReceiveFrameAsync(cancel).ConfigureAwait(false);
			if (frame is null)
				return;

			switch (frame.Kind)
			{
				case EPeerFrameKind.Envelope:
				{
					try
					{
						// Acknowledge only after the receiver has durably accepted the envelope and completed any
						// immediate local handoff required by its host.
						var message = frame.Payload.Deserialize<Envelope>(PeerLink.Json)
							?? throw new ProtocolException("An envelope frame carried no envelope.");
						Protocol.Validate(message);

						// A binding belongs to one paired machine, so another paired machine cannot send work through it.
						var owner = m_grants.Find(message.BindingId);
						if (owner is not null && owner.PeerDeviceId != link.Peer.DeviceId)
							throw new ProtocolException("That binding belongs to a different machine.");

						await accept(message, cancel).ConfigureAwait(false);
						await link.RespondAsync(frame.CorrelationId, new PeerAcknowledged(message.MessageId), cancel).ConfigureAwait(false);
					}
					catch (ProtocolException error)
					{
						await link.RefuseAsync(frame.CorrelationId, error.Message, cancel).ConfigureAwait(false);
						throw;
					}
					break;
				}
				case EPeerFrameKind.Offers:
				{
					try
					{
						_ = frame.Payload.Deserialize<PeerOffersRequest>(PeerLink.Json)
							?? throw new ProtocolException("An offers frame carried no request.");
						var offers = m_grants.Shares
							.Where(x => x.PeerDeviceId == link.Peer.DeviceId)
							.Where(x => !m_grants.Bindings.Any(binding =>
								binding.State == EBindingState.Active &&
								binding.Binding.ShareId == x.ShareId))
							.OrderBy(x => x.Label, StringComparer.OrdinalIgnoreCase)
							.ThenBy(x => x.ShareId, StringComparer.Ordinal)
							.Select(x => new PeerOffer(x.ShareId, x.Label))
							.ToArray();
						await link.RespondAsync(frame.CorrelationId, new PeerOffersResult(offers), cancel).ConfigureAwait(false);
					}
					catch (ProtocolException error)
					{
						await link.RefuseAsync(frame.CorrelationId, error.Message, cancel).ConfigureAwait(false);
					}
					break;
				}
				case EPeerFrameKind.Bind:
				{
					try
					{
						var request = frame.Payload.Deserialize<PeerBindRequest>(PeerLink.Json)
							?? throw new ProtocolException("A bind frame carried no request.");
						var binding = m_grants.Bind(request.ShareId, request.Proxy, link.Peer.DeviceId);
						var record = m_grants.Find(binding.BindingId) ?? throw new ProtocolException("The binding was revoked while it was being made.");
						await link.RespondAsync(frame.CorrelationId, new PeerBindResult(binding, record.WorkerLabel), cancel).ConfigureAwait(false);
					}
					catch (ProtocolException error)
					{
						await link.RefuseAsync(frame.CorrelationId, error.Message, cancel).ConfigureAwait(false);
					}
					break;
				}
				case EPeerFrameKind.Revoke:
				{
					try
					{
						var request = frame.Payload.Deserialize<PeerRevokeRequest>(PeerLink.Json)
							?? throw new ProtocolException("A revoke frame carried no request.");
						m_grants.RevokeFromPeer(request.BindingId, link.Peer.DeviceId, request.Reason);
						await link.RespondAsync(frame.CorrelationId, new PeerAcknowledged(request.BindingId), cancel).ConfigureAwait(false);
					}
					catch (ProtocolException error)
					{
						await link.RefuseAsync(frame.CorrelationId, error.Message, cancel).ConfigureAwait(false);
					}
					break;
				}
				case EPeerFrameKind.Projects:
				{
					// Answered off the read pump, because reading the list waits on a local session.
					_ = AnswerAsync(link, frame, async () =>
					{
						// Only the request's shape is checked; the requester is the authenticated peer.
						_ = frame.Payload.Deserialize<PeerProjectsRequest>(PeerLink.Json)
							?? throw new ProtocolException("A projects frame carried no request.");
						return new PeerProjectsResult(await Launcher().ProjectsAsync(cancel).ConfigureAwait(false));
					}, cancel);
					break;
				}
				case EPeerFrameKind.Models:
				{
					// Answered off the read pump, because reading the list waits on a local session.
					_ = AnswerAsync(link, frame, async () =>
					{
						// Only the request's shape is checked; the requester is the authenticated peer.
						_ = frame.Payload.Deserialize<PeerModelsRequest>(PeerLink.Json)
							?? throw new ProtocolException("A models frame carried no request.");
						return new PeerModelsResult(await Launcher().ModelsAsync(cancel).ConfigureAwait(false));
					}, cancel);
					break;
				}
				case EPeerFrameKind.Archive:
				{
					// Answered off the read pump, because archiving waits on a local session.
					_ = AnswerAsync(link, frame, async () =>
					{
						// The launcher checks that the binding is one this peer holds.
						var request = frame.Payload.Deserialize<PeerArchiveRequest>(PeerLink.Json)
							?? throw new ProtocolException("An archive frame carried no request.");
						await Launcher().ArchiveAsync(link.Peer, request.BindingId, cancel).ConfigureAwait(false);
						return new PeerAcknowledged(request.BindingId);
					}, cancel);
					break;
				}
				case EPeerFrameKind.Launch:
				{
					// Answered off the read pump, because starting a session takes up to a minute and the pump must keep
					// carrying other traffic, including the results of this machine's own requests.
					_ = AnswerAsync(link, frame, async () =>
					{
						// The project must be named; the launcher checks it is one configured here.
						var request = frame.Payload.Deserialize<PeerLaunchRequest>(PeerLink.Json)
							?? throw new ProtocolException("A launch frame carried no request.");
						if (string.IsNullOrWhiteSpace(request.ProjectId))
							throw new ProtocolException("A launch request must name a repository.");

						return await Launcher().LaunchAsync(link.Peer, request.ProjectId, request.Model, cancel).ConfigureAwait(false);
					}, cancel);
					break;
				}
				case EPeerFrameKind.Result:
				case EPeerFrameKind.Failure:
				{
					link.Complete(frame);
					break;
				}
				default:
				{
					throw new ArgumentOutOfRangeException(nameof(frame), frame.Kind, "Unhandled peer frame kind.");
				}
			}
		}
	}

	// Pumps into the store alone, for a bridge with no local session to route to. A host supplies its own accept
	// so that arriving work is also delivered.
	public Task PumpAsync(PeerLink link, CancellationToken cancel)
	{
		return PumpAsync(link, Record, cancel);
	}

	// The handler for repository and launch requests, or a refusal when this bridge cannot start sessions.
	private IRemoteLaunchHandler Launcher()
	{
		return m_launcher ?? throw new ProtocolException("The paired machine cannot start Copilot sessions.");
	}

	// Answers one peer request with the result of 'answer', or refuses it with the reason it failed. Any failure is
	// reported rather than ending the link, because a failed launch says nothing about the link's integrity.
	private static async Task AnswerAsync<T>(PeerLink link, PeerFrame frame, Func<Task<T>> answer, CancellationToken cancel)
	{
		try
		{
			// Produce the answer before responding so a failure is reported in place of a result.
			T result;
			try
			{
				result = await answer().ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (cancel.IsCancellationRequested)
			{
				return;
			}
			catch (Exception error)
			{
				await link.RefuseAsync(frame.CorrelationId, error.Message, cancel).ConfigureAwait(false);
				return;
			}

			await link.RespondAsync(frame.CorrelationId, result, cancel).ConfigureAwait(false);
		}
		catch (Exception)
		{
			// The link closed before the answer could be sent; the requester sees its request fail with the link.
		}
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
