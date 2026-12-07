using System.Text.Json;

namespace CopilotSatelite.Core;

// What a session can ask its own bridge to do, and what the bridge sends back. These never cross the network:
// a peer's request arrives as an envelope and is authorized against the grant book, never as a control frame.
public enum EControlKind
{
	// Session to bridge.
	Share,
	Unshare,
	Offers,
	Bind,
	Submit,
	Status,
	Abandon,
	Resubmit,
	Resume,

	// Bridge to session.
	Welcome,
	Delivery,
	Connect,
	Repositories,
	Models,
	Spawn,
	Archive,
	SessionInventory,
	BindingEnded,
	Result,
	Failure,
}

// Correlates a response with the request that caused it. A delivery is unsolicited and carries its own
// identifier so the session can report the outcome of that specific message.
public sealed record ControlFrame
{
	public required int Version { get; init; }
	public required EControlKind Kind { get; init; }
	public required string CorrelationId { get; init; }
	public required JsonElement Payload { get; init; }
}

public sealed record ShareRequest(SessionRef Worker, string PeerDeviceId, string Label);
public sealed record ShareResult(string ShareId);
public sealed record UnshareRequest(string ShareId);
// One live offer from one paired machine. PeerName is the name that machine was paired under. It comes from the local
// pairing record rather than from the offer, so the other machine cannot choose how it is presented here.
public sealed record MachineOffer(string ShareId, string Label, string PeerDeviceId, string PeerName);

// The live offers of every connected paired machine.
public sealed record OffersResult(IReadOnlyList<MachineOffer> Offers);

// Binds to an offer. The offer's machine is named because a share identifier is only meaningful to the machine that made it.
public sealed record BindRequest(string ShareId, string PeerDeviceId, SessionRef Proxy);
public sealed record BindResult(Binding Binding);

// Asks a connected local session to bind itself to an offer selected by the user in the tray.
public sealed record ConnectNotice(string ShareId, string Label, string PeerDeviceId, string PeerName);

// A repository or folder configured in the Copilot app on one machine. Id is the app's project identifier, which
// is what a new session on that machine is created from. Repository is the GitHub owner/name, when there is one.
public sealed record CopilotProject(string Id, string Name, string? Repository);

// Asks a connected local session to list the repositories configured in its Copilot app.
public sealed record RepositoriesRequest;
public sealed record RepositoriesResult(IReadOnlyList<CopilotProject> Projects);

// A model that the Copilot app on one machine can run. Id is what a new session is created with.
public sealed record CopilotModel(string Id, string Name);

// Asks a connected local session to list the models available in its Copilot app, the preferred default first.
public sealed record ModelsRequest;
public sealed record ModelsResult(IReadOnlyList<CopilotModel> Models);

// Asks a connected local session to create a new Copilot session. A ProjectId creates a session on that repository's
// current checkout; no ProjectId creates a chat with no repository. A null Model uses Copilot's default model. The prompt
// starts the new session's runtime, which is what loads its extensions and connects it to this bridge.
public sealed record SpawnRequest(string? ProjectId, string Name, string Prompt, string? Model = null);

// The Copilot app's identifier for the created session. It is the HostSessionId the session reports when it connects.
public sealed record SpawnResult(string HostSessionId);

// Asks a connected local session to archive another Copilot session, named by its Copilot app identifier.
public sealed record ArchiveRequest(string HostSessionId);

// A complete app inventory, independent of which session runtimes are connected to the bridge.
public sealed record SessionInventoryResult(IReadOnlyList<string> SessionIds);

// Withdraws exactly one binding from a connected session, without affecting a later replacement binding.
public sealed record BindingEndedNotice(string BindingId, string Reason);

// A session submits the envelope it wants sent. The bridge assigns the sequence, because a session that chose
// its own could overwrite a neighbour's place in the stream.
public sealed record SubmitRequest(EEnvelopeKind Kind, string BindingId, SessionRef Target, JsonElement Payload)
{
	public string? MessageId { get; init; }
	public string? TaskId { get; init; }
	public string? ReplyToId { get; init; }
	public DecisionRef? Decision { get; init; }
}

public sealed record SubmitResult(string MessageId, long Sequence);

// Reported per binding so a session can say which conversation is impaired rather than only that "something"
// is wrong. Unresolved counts messages awaiting a human decision about an unknown outcome. PeerConnected reports
// whether the binding's own machine is connected now.
public sealed record BindingStatus(string BindingId, EBindingState State, string? Reason, int Pending, int Unresolved, string PeerDeviceId, bool PeerConnected);

// A paired machine that is connected now, under the name it was paired with.
public sealed record MachineStatus(string DeviceId, string Name);
public sealed record StatusResult(IReadOnlyList<MachineStatus> Machines, IReadOnlyList<BindingStatus> Bindings);

public sealed record AbandonRequest(string MessageId, string Reason);
public sealed record ResubmitRequest(string MessageId, JsonElement Payload, string Reason);

// The part a session plays in Satelite on this machine.
public enum ESessionRole
{
	None,
	Proxy,
	Worker,
}

// What the bridge remembers about a session that has connected again, such as after Copilot restarts. BindingId,
// Counterpart and PeerDeviceId describe its active binding, when it has one. A worker with a share but no binding has
// only its role. PeerName is the paired name of the binding's machine while that machine is connected, else null.
public sealed record ResumeResult(ESessionRole Role, string? BindingId, SessionRef? Counterpart, string? PeerDeviceId, string? PeerName, string? Label);

// Confirms an operation whose only result is naming what it acted on.
public sealed record AcknowledgedResult(string Id);

// The first frame on every accepted connection. The renewal token lets the session prove itself again if the
// pipe drops, because the token it presented to get here has already been consumed.
public sealed record WelcomeNotice(string RenewalToken, DateTime ExpiresUtc);

// A message the peer sent, already authorized and durably recorded. The frame carrying it is correlated by the
// message identifier, so the session's outcome names that specific delivery without repeating it.
public sealed record DeliveryNotice(Envelope Message);

// How a session reports the fate of a delivery. Admitted carries the runtime's own identifier for the work,
// which is what later correlates its output; unknown means the session could not establish whether the
// runtime accepted it, and is never resolved by guessing.
public sealed record DeliveryOutcome(EDeliveryState State, string? RuntimeMessageId, string? Detail);

public sealed record FailureResult(string Reason);

public static class Control
{
	// The version of the local pipe between a session and its bridge. It is separate from Protocol.Version because the
	// two sides ship separately: a change to the machine-to-machine protocol must not break sessions whose control
	// frames have not changed. Bumped only for a control-frame change, together with Version in extension/bridge-client.mjs.
	public const int Version = 8;

	// A submit request can carry the same image payload as its resulting envelope, so the local and peer
	// boundaries share one explicit maximum.
	public const int MaxPayloadBytes = Protocol.MaxPayloadBytes;

	public static ControlFrame Frame<T>(EControlKind kind, string correlation_id, T payload)
	{
		if (!Ids.IsId(correlation_id))
			throw new ProtocolException("A control correlation identifier must be 32-character lowercase hex.");

		return new ControlFrame
		{
			Version = Version,
			Kind = kind,
			CorrelationId = correlation_id,
			Payload = JsonSerializer.SerializeToElement(payload, Protocol.Json),
		};
	}

	public static void Validate(ControlFrame frame)
	{
		if (frame.Version != Version)
			throw new ProtocolException($"Unsupported control version {frame.Version}; this build speaks {Version}.");

		if (!Ids.IsId(frame.CorrelationId))
			throw new ProtocolException("A control correlation identifier must be 32-character lowercase hex.");

		if (frame.Payload.ValueKind != JsonValueKind.Object)
			throw new ProtocolException("Control payloads are JSON objects.");

		if (frame.Payload.GetRawText().Length > MaxPayloadBytes)
			throw new ProtocolException($"Control payload exceeds the {MaxPayloadBytes} byte limit.");
	}

	// Deserializing is part of validation: a frame whose payload does not match its kind is refused here rather
	// than surfacing later as a null reference in whichever handler happened to receive it.
	public static T Read<T>(ControlFrame frame)
	{
		var value = frame.Payload.Deserialize<T>(Protocol.Json);
		return value ?? throw new ProtocolException($"A {frame.Kind} frame carried no usable {typeof(T).Name}.");
	}

	public static string Serialize(ControlFrame frame)
	{
		Validate(frame);
		return JsonSerializer.Serialize(frame, Protocol.Json);
	}

	public static ControlFrame Deserialize(string text)
	{
		if (text.Length > MaxPayloadBytes * 2)
			throw new ProtocolException("Frame exceeds the maximum control size.");

		ControlFrame? frame;
		try
		{
			frame = JsonSerializer.Deserialize<ControlFrame>(text, Protocol.Json);
		}
		catch (JsonException error)
		{
			throw new ProtocolException($"Malformed control frame: {error.Message}");
		}

		if (frame is null)
			throw new ProtocolException("Malformed control frame: the frame was null.");

		Validate(frame);
		return frame;
	}
}
