using System.Collections.Concurrent;
using System.Text.Json;

namespace CopilotSatelite.Core;

// Which way a message is travelling through this machine's store. Work this machine is sending is outbound
// regardless of which session originated it, and work arriving from the peer is inbound.
public static class Direction
{
	public const string Inbound = "inbound";
	public const string Outbound = "outbound";
}

// Where a session's work goes once the bridge has recorded it. The host is deliberately ignorant of how the
// peer is reached so the same routing can be exercised without a network.
public interface IPeerChannel
{
	bool Connected { get; }
	string? DeviceId { get; }
	Task SendAsync(Envelope message, CancellationToken cancel);
	Task<IReadOnlyList<PeerOffer>> OffersAsync(CancellationToken cancel);
	Task<Binding> BindAsync(string share_id, SessionRef proxy, CancellationToken cancel);
	Task RevokeAsync(string binding_id, string reason, CancellationToken cancel);
}

// One connected session. The host answers its requests and pushes deliveries to it, so both sides write to the
// same pipe; the writer is serialized because two interleaved frames would corrupt the newline framing.
internal sealed class SessionChannel(LocalConnection connection) : IDisposable
{
	private readonly SemaphoreSlim m_writing = new(1, 1);
	private readonly ConcurrentDictionary<string, TaskCompletionSource<ControlFrame>> m_pending = new();

	public LocalConnection Connection { get; } = connection;
	public SessionRef Session => Connection.Identity.Session;
	public string? HostSessionId => Connection.Identity.HostSessionId;

	// Deliveries this session has been given but not yet reported on, keyed by the message identifier that
	// correlates the eventual outcome.
	public ConcurrentDictionary<string, byte> Outstanding { get; } = new();

	public async Task WriteAsync(ControlFrame frame, CancellationToken cancel)
	{
		await m_writing.WaitAsync(cancel).ConfigureAwait(false);
		try
		{
			await Connection.SendAsync(frame, cancel).ConfigureAwait(false);
		}
		finally
		{
			m_writing.Release();
		}
	}

	// Sends a bridge-initiated request and waits for the session's correlated response.
	public async Task<ControlFrame> RequestAsync<T>(EControlKind kind, T payload, CancellationToken cancel)
	{
		var correlation_id = Ids.New();
		var completion = new TaskCompletionSource<ControlFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
		if (!m_pending.TryAdd(correlation_id, completion))
			throw new InvalidOperationException("A local control request reused a correlation identifier.");

		try
		{
			await WriteAsync(Control.Frame(kind, correlation_id, payload), cancel).ConfigureAwait(false);
			return await completion.Task.WaitAsync(cancel).ConfigureAwait(false);
		}
		finally
		{
			m_pending.TryRemove(correlation_id, out _);
		}
	}

	// Completes a bridge-initiated request when its response returns through the session's read loop.
	public bool Complete(ControlFrame frame)
	{
		return m_pending.TryRemove(frame.CorrelationId, out var completion) && completion.TrySetResult(frame);
	}

	public void Dispose()
	{
		foreach (var completion in m_pending.Values)
			completion.TrySetException(new IOException("The session disconnected before answering the local request."));

		m_pending.Clear();
		m_writing.Dispose();
		Connection.Dispose();
	}
}

// The bridge for one machine: it owns the durable store and the grant book, serves the sessions connected over
// the local pipe, and hands their work to the peer. It is headless on purpose, so the same host runs under a
// tray application, under a test, or under nothing at all.
public sealed class BridgeHost(Store store, GrantBook grants, IPeerChannel peer) : IDisposable
{
	private readonly Store m_store = store;
	private readonly GrantBook m_grants = grants;
	private readonly IPeerChannel m_peer = peer;
	private readonly ConcurrentDictionary<SessionRef, SessionChannel> m_sessions = new();

	public Store Store => m_store;
	public GrantBook Grants => m_grants;

	// The sessions connected right now. Sharing can only offer these, because a share names a session
	// generation and a generation that is not connected cannot be handed any work.
	public IReadOnlyCollection<ConnectedSession> Sessions =>
	[
		.. m_sessions.Values.Select(channel => new ConnectedSession(channel.Session, channel.HostSessionId)),
	];

	// Raised when a session connects or disconnects, so the tray can offer what is actually there.
	public event Action? SessionsChanged;

	// Reads the offers currently advertised by the connected peer.
	public Task<IReadOnlyList<PeerOffer>> OffersAsync(CancellationToken cancel)
	{
		return m_peer.OffersAsync(cancel);
	}

	// Asks one connected local session to perform the bind selected in the tray.
	public async Task ConnectAsync(SessionRef proxy, PeerOffer offer, string peer_name, CancellationToken cancel)
	{
		if (!m_sessions.TryGetValue(proxy, out var channel))
			throw new ProtocolException("The selected Copilot session is no longer connected.");

		var response = await channel.RequestAsync(
			EControlKind.Connect,
			new ConnectNotice(offer.ShareId, offer.Label, peer_name),
			cancel).ConfigureAwait(false);

		switch (response.Kind)
		{
			case EControlKind.Result:
			{
				_ = Control.Read<AcknowledgedResult>(response);
				return;
			}
			case EControlKind.Failure:
			{
				throw new ProtocolException(Control.Read<FailureResult>(response).Reason);
			}
			default:
			{
				throw new ProtocolException($"A connect request received an unexpected {response.Kind} response.");
			}
		}
	}

	// Serving a session runs until its connection ends. A session that disconnects loses nothing durable: its
	// undelivered work stays in the store and its generation stays authoritative until something replaces it.
	public async Task ServeAsync(LocalConnection connection, CancellationToken cancel)
	{
		var channel = new SessionChannel(connection);

		// A reconnecting generation replaces its own earlier channel. The old one is dropped rather than left
		// to race for the same deliveries.
		if (m_sessions.TryRemove(channel.Session, out var previous))
			previous.Dispose();

		m_sessions[channel.Session] = channel;
		SessionsChanged?.Invoke();
		try
		{
			while (!cancel.IsCancellationRequested)
			{
				var frame = await connection.ReceiveAsync(cancel).ConfigureAwait(false);
				if (frame is null)
					break;

				await HandleAsync(channel, frame, cancel).ConfigureAwait(false);
			}
		}
		finally
		{
			// Only remove the channel if it is still the current one, or a reconnect that already replaced it
			// would be evicted by its predecessor's cleanup.
			if (m_sessions.TryGetValue(channel.Session, out var current) && ReferenceEquals(current, channel))
			{
				m_sessions.TryRemove(channel.Session, out _);
				SessionsChanged?.Invoke();
			}

			AbandonOutstanding(channel);
			channel.Dispose();
		}
	}

	// A session that vanishes mid-delivery leaves each outstanding message in an honest state: this machine
	// handed it over but never learned whether the runtime accepted it.
	private void AbandonOutstanding(SessionChannel channel)
	{
		foreach (var message_id in channel.Outstanding.Keys)
			m_store.DeliveryResult(message_id, EDeliveryState.AdmissionUnknown, "The session disconnected before reporting the outcome.");

		channel.Outstanding.Clear();
	}

	private async Task HandleAsync(SessionChannel channel, ControlFrame frame, CancellationToken cancel)
	{
		try
		{
			switch (frame.Kind)
			{
				case EControlKind.Share:
				{
					var request = Control.Read<ShareRequest>(frame);
					RequireOwnSession(channel, request.Worker);
					var share = m_grants.CreateShare(request.Worker, request.PeerDeviceId, request.Label);
					await RespondAsync(channel, frame, new ShareResult(share.ShareId), cancel).ConfigureAwait(false);
					break;
				}
				case EControlKind.Unshare:
				{
					var request = Control.Read<UnshareRequest>(frame);
					var revoked = m_grants.Unshare(request.ShareId);
					foreach (var binding in revoked)
						await m_peer.RevokeAsync(binding.BindingId, "share_revoked", cancel).ConfigureAwait(false);

					await RespondAsync(channel, frame, new AcknowledgedResult(request.ShareId), cancel).ConfigureAwait(false);
					break;
				}
				case EControlKind.Offers:
				{
					var offers = await m_peer.OffersAsync(cancel).ConfigureAwait(false);
					await RespondAsync(channel, frame, new OffersResult(offers), cancel).ConfigureAwait(false);
					break;
				}
				case EControlKind.Bind:
				{
					var request = Control.Read<BindRequest>(frame);
					RequireOwnSession(channel, request.Proxy);
					var binding = await m_peer.BindAsync(request.ShareId, request.Proxy, cancel).ConfigureAwait(false);
					await RespondAsync(channel, frame, new BindResult(binding), cancel).ConfigureAwait(false);
					break;
				}
				case EControlKind.Submit:
				{
					var result = await SubmitAsync(channel, Control.Read<SubmitRequest>(frame), cancel).ConfigureAwait(false);
					await RespondAsync(channel, frame, result, cancel).ConfigureAwait(false);
					break;
				}
				case EControlKind.Status:
				{
					await RespondAsync(channel, frame, Describe(), cancel).ConfigureAwait(false);
					break;
				}
				case EControlKind.Abandon:
				{
					var request = Control.Read<AbandonRequest>(frame);
					RequireOwnMessage(channel, request.MessageId);
					m_store.Abandon(request.MessageId, request.Reason);
					await RespondAsync(channel, frame, new AcknowledgedResult(request.MessageId), cancel).ConfigureAwait(false);
					break;
				}
				case EControlKind.Resubmit:
				{
					var result = Resubmit(channel, Control.Read<ResubmitRequest>(frame));
					await RespondAsync(channel, frame, result, cancel).ConfigureAwait(false);
					break;
				}
				case EControlKind.Result:
				{
					if (channel.Complete(frame))
						break;

					ReportDelivery(channel, frame);
					break;
				}
				case EControlKind.Failure:
				{
					if (channel.Complete(frame))
						break;

					throw new ProtocolException("A session sent a failure that did not answer a bridge request.");
				}
				case EControlKind.Delivery:
				case EControlKind.Connect:
				{
					throw new ProtocolException($"A session cannot send a {frame.Kind} frame; it is sent by the bridge.");
				}
				default:
				{
					throw new ArgumentOutOfRangeException(nameof(frame), frame.Kind, "Unhandled control kind.");
				}
			}
		}
		catch (Exception error) when (error is ProtocolException or BootstrapException or PeerRejectedException)
		{
			// A refusal is reported to the session that caused it rather than closing the connection, because
			// the session needs to tell its user which request was rejected and why.
			await RespondAsync(channel, frame, EControlKind.Failure, new FailureResult(error.Message), cancel).ConfigureAwait(false);
		}
	}

	// A session may only act for its own generation. Because the bridge stamps the source of everything it
	// records, a session cannot describe itself as another one even if it tries.
	private static void RequireOwnSession(SessionChannel channel, SessionRef claimed)
	{
		BootstrapRegistry.RequireOwnSession(channel.Connection.Identity, claimed);
	}

	// Resolving an ambiguous message is a decision about that session's own work, so a neighbouring session
	// cannot abandon or resubmit it on its behalf.
	private void RequireOwnMessage(SessionChannel channel, string message_id)
	{
		var row = m_store.Find(message_id) ?? throw new ProtocolException("There is no such message.");
		RequireOwnSession(channel, new SessionRef(row.SourceSessionId, row.SourceInstanceId));
	}

	private async Task<SubmitResult> SubmitAsync(SessionChannel channel, SubmitRequest request, CancellationToken cancel)
	{
		// A provider-backed task chooses its identifier before submission so a very fast reply cannot beat local
		// correlation setup. The bridge still owns sequencing and refuses reuse.
		var message_id = request.MessageId ?? Ids.New();
		if (!Ids.IsId(message_id))
			throw new ProtocolException("A submitted message identifier must be 32-character lowercase hex.");

		if (m_store.Find(message_id) is not null)
			throw new ProtocolException("A submitted message identifier has already been used.");

		var message = Build(channel.Session, message_id, request.Kind, request.BindingId, request.Target, request.Payload, request.TaskId, request.ReplyToId, request.Decision);
		return await DispatchAsync(message, cancel).ConfigureAwait(false);
	}

	private static Envelope Build(SessionRef source, string message_id, EEnvelopeKind kind, string binding_id, SessionRef target, JsonElement payload, string? task_id, string? reply_to, DecisionRef? decision)
	{
		return new Envelope
		{
			Version = Protocol.Version,
			MessageId = message_id,
			Kind = kind,
			BindingId = binding_id,
			Source = source,
			Target = target,
			Sequence = 0,
			Payload = payload,
			TaskId = task_id,
			ReplyToId = reply_to,
			Decision = decision,
		};
	}

	// Recording precedes sending, so a crash between the two leaves work that will be replayed rather than work
	// that was sent and forgotten. Authorization precedes recording, so a refused message never occupies a queue.
	private async Task<SubmitResult> DispatchAsync(Envelope message, CancellationToken cancel)
	{
		m_grants.Authorize(message);

		var row = m_store.Append(message, Direction.Outbound);
		var sent = Protocol.Deserialize(row.Frame);
		if (!m_peer.Connected)
		{
			m_store.TransportResult(row.MessageId, ETransportState.Queued, "The peer is not connected; the message is held until it is.");
			return new SubmitResult(row.MessageId, row.Sequence);
		}

		try
		{
			m_store.TransportResult(row.MessageId, ETransportState.InFlight, null);
			await m_peer.SendAsync(sent, cancel).ConfigureAwait(false);
			m_store.TransportResult(row.MessageId, ETransportState.Accepted, null);
		}
		catch (Exception error)
		{
			// The write began on a link that appeared live, but without the peer's durable acknowledgement the
			// result is ambiguous and must never be replayed automatically.
			m_store.TransportResult(row.MessageId, ETransportState.InFlight, error.Message);
			m_store.DeliveryResult(row.MessageId, EDeliveryState.AdmissionUnknown, error.Message);
			throw new ProtocolException($"The paired machine did not acknowledge the message: {error.Message}");
		}

		return new SubmitResult(row.MessageId, row.Sequence);
	}

	// Resubmitting builds a new message rather than re-sending the ambiguous one, because the peer's duplicate
	// suppression would swallow a repeat of something that did in fact arrive.
	private SubmitResult Resubmit(SessionChannel channel, ResubmitRequest request)
	{
		var original = m_store.Find(request.MessageId) ?? throw new ProtocolException("There is no such message to resubmit.");
		var frame = Protocol.Deserialize(original.Frame);
		RequireOwnSession(channel, frame.Source);

		var replacement = Build(frame.Source, Ids.New(), frame.Kind, frame.BindingId, frame.Target, request.Payload, frame.TaskId, frame.ReplyToId, frame.Decision);
		m_grants.Authorize(replacement);

		var row = m_store.Resubmit(request.MessageId, replacement, request.Reason);
		return new SubmitResult(row.MessageId, row.Sequence);
	}

	// Work arriving from the peer is authorized and recorded before the session is told about it, so a session
	// that crashes while handling it finds the message still queued rather than lost.
	public async Task<bool> AcceptFromPeerAsync(Envelope message, CancellationToken cancel)
	{
		m_grants.Authorize(message);
		var row = m_store.Enqueue(message, Direction.Inbound);

		if (!m_sessions.TryGetValue(message.Target, out var channel))
		{
			m_store.DeliveryResult(row.MessageId, EDeliveryState.Pending, "The target session is not connected; the message is held for it.");
			return false;
		}

		channel.Outstanding[row.MessageId] = 0;
		m_store.DeliveryResult(row.MessageId, EDeliveryState.Claimed, null);
		await channel.WriteAsync(Control.Frame(EControlKind.Delivery, row.MessageId, new DeliveryNotice(message)), cancel).ConfigureAwait(false);
		return true;
	}

	// The session reports what its runtime did with a delivery. Only the session holding that delivery may
	// report on it, so one session cannot mark another's work as handled.
	private void ReportDelivery(SessionChannel channel, ControlFrame frame)
	{
		var outcome = Control.Read<DeliveryOutcome>(frame);
		if (!channel.Outstanding.ContainsKey(frame.CorrelationId))
			throw new ProtocolException("That delivery was not outstanding on this connection.");

		// The outcome is checked before the delivery stops being outstanding, so a report this bridge refuses
		// leaves the session free to report again rather than stranding the work with nobody able to resolve it.
		var detail = outcome.State switch
		{
			EDeliveryState.Admitted => outcome.RuntimeMessageId ?? throw new ProtocolException("An admitted delivery must name the runtime message it became."),
			_ => outcome.Detail,
		};

		channel.Outstanding.TryRemove(frame.CorrelationId, out _);
		m_store.DeliveryResult(frame.CorrelationId, outcome.State, detail);
	}

	private StatusResult Describe()
	{
		var bindings = m_grants.Bindings
			.Select(x => new BindingStatus(
				x.Binding.BindingId,
				x.State,
				x.Reason,
				m_store.Pending(x.Binding.BindingId, Direction.Outbound).Count,
				m_store.Unresolved(x.Binding.BindingId).Count))
			.ToArray();

		return new StatusResult(m_peer.Connected, m_peer.DeviceId, bindings);
	}

	private static async Task RespondAsync<T>(SessionChannel channel, ControlFrame request, T payload, CancellationToken cancel)
	{
		await RespondAsync(channel, request, EControlKind.Result, payload, cancel).ConfigureAwait(false);
	}

	private static async Task RespondAsync<T>(SessionChannel channel, ControlFrame request, EControlKind kind, T payload, CancellationToken cancel)
	{
		await channel.WriteAsync(Control.Frame(kind, request.CorrelationId, payload), cancel).ConfigureAwait(false);
	}

	public void Dispose()
	{
		foreach (var channel in m_sessions.Values)
			channel.Dispose();

		m_sessions.Clear();
	}
}
