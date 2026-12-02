using System.Text.Json;
using System.Text.Json.Serialization;

namespace CopilotSatelite.Core;

// Envelope kinds are closed: a relay never forwards arbitrary session traffic.
public enum EEnvelopeKind
{
	Task,
	Reply,
	Status,
	Request,
	Decision,
	Resolution,
	Revocation,
}

// Delivery and execution are deliberately separate facts; see the delivery-fact table in the design notes.
public enum EDeliveryState
{
	Pending,
	Claimed,
	Admitted,
	Completed,
	Failed,
	AdmissionUnknown,
	Invalidated,
}

// The durable transport fact, kept separate from whether the target session admitted or completed the work.
public enum ETransportState
{
	Queued,
	InFlight,
	Accepted,
	TransportFailed,
	GenerationInvalidated,
	Revoked,
}

// A session generation. A reload mints a new instance, which fences work authorized for the previous one.
public sealed record SessionRef(string SessionId, string InstanceId)
{
	public bool IsValid => Ids.IsId(SessionId) && Ids.IsId(InstanceId);
}

// A connected session and the host metadata used to describe it. DisplayName is presentation-only; identity,
// authorization, and routing continue to use Session.
public sealed record ConnectedSession(SessionRef Session, string? HostSessionId, string? DisplayName = null);

// The worker-side bridge owns the binding; a proxy registration that no longer matches it has no execution authority.
public sealed record Binding(string BindingId, string ShareId, SessionRef Proxy, SessionRef Worker);

// Decisions must name the exact runtime request and the revision the human actually saw, so a stale
// form cannot silently approve a request whose content has since changed.
public sealed record DecisionRef(string RuntimeRequestId, string RequestHash);

public sealed record Envelope
{
	public required int Version { get; init; }
	public required string MessageId { get; init; }
	public required EEnvelopeKind Kind { get; init; }
	public required string BindingId { get; init; }
	public required SessionRef Source { get; init; }
	public required SessionRef Target { get; init; }
	public required long Sequence { get; init; }
	public required JsonElement Payload { get; init; }

	// Correlation. A task starts a conversation; everything else names the task it belongs to.
	public string? TaskId { get; init; }
	public string? ReplyToId { get; init; }

	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public DecisionRef? Decision { get; init; }
}

public static class Ids
{
	// Identifiers are opaque 32-character hex, never derived from task text or a human-friendly label.
	public static bool IsId(string? value)
	{
		return value is { Length: 32 } && value.All(char.IsAsciiHexDigitLower);
	}

	public static string New()
	{
		return Guid.NewGuid().ToString("N");
	}

	// A content hash is not an identifier: it is SHA-256 over what the human was shown, so it is twice as long
	// and is checked against its own rule rather than being squeezed into the identifier shape.
	public static bool IsHash(string? value)
	{
		return value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
	}
}

// Rejecting a bad envelope loudly is a requirement: silently dropping data would look like a delivered message.
public sealed class ProtocolException(string message) : Exception(message);

public static class Protocol
{
	// Bumped only for a wire-incompatible change. A peer announcing a different version is refused, not guessed at.
	public const int Version = 4;

	// Ten MiB of decoded image data expands by one third in JSON base64. The remaining space covers prompt and
	// envelope metadata while retaining a hard storage bound for an authenticated peer.
	public const int MaxPayloadBytes = 16 * 1024 * 1024;
	public const int MaxQueueDepth = 256;

	// Where a machine listens for its paired machines. Announcements carry the port so this is only the default
	// a machine offers, not something the other end assumes.
	public const int PeerPort = 47611;

	// The relay that joins machines on different networks, and pairs machines by session code. It carries only the
	// machines' own end-to-end TLS, so it needs no trust beyond being available.
	public static Uri Relay { get; } = new("wss://satelite-relay.delightfulpebble-17114254.australiaeast.azurecontainerapps.io/");

	public static JsonSerializerOptions Json { get; } = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
	};

	public static void Validate(Envelope message)
	{
		if (message.Version != Version)
			throw new ProtocolException($"Unsupported protocol version {message.Version}; this build speaks {Version}.");

		if (!Ids.IsId(message.MessageId) || !Ids.IsId(message.BindingId))
			throw new ProtocolException("Envelope identifiers must be 32-character lowercase hex.");

		if (!message.Source.IsValid || !message.Target.IsValid)
			throw new ProtocolException("Envelope endpoints must carry a valid session and instance.");

		if (message.Source == message.Target)
			throw new ProtocolException("An envelope cannot address its own session generation.");

		if (message.Sequence < 0)
			throw new ProtocolException("Per-stream sequence numbers are non-negative.");

		if (message.Payload.ValueKind != JsonValueKind.Object)
			throw new ProtocolException("Envelope payloads are JSON objects.");

		if (message.Payload.GetRawText().Length > MaxPayloadBytes)
			throw new ProtocolException($"Envelope payload exceeds the {MaxPayloadBytes} byte limit.");

		ValidateCorrelation(message);
		ValidateDecision(message);
	}

	// A task opens a conversation and therefore has no parent; everything else must name the task it belongs to,
	// so unrelated output can never be exported as a reply.
	private static void ValidateCorrelation(Envelope message)
	{
		switch (message.Kind)
		{
			case EEnvelopeKind.Task:
			{
				if (message.TaskId is not null)
					throw new ProtocolException("A task opens its own conversation and cannot name a parent task.");

				break;
			}
			case EEnvelopeKind.Revocation:
			{
				// Revocation applies to a binding rather than to one conversation, so a task ID is optional.
				if (message.TaskId is not null && !Ids.IsId(message.TaskId))
					throw new ProtocolException("A scoped revocation must name a valid task.");

				break;
			}
			case EEnvelopeKind.Reply:
			case EEnvelopeKind.Status:
			case EEnvelopeKind.Request:
			case EEnvelopeKind.Decision:
			case EEnvelopeKind.Resolution:
			{
				if (!Ids.IsId(message.TaskId))
					throw new ProtocolException($"A {message.Kind} envelope must name the task it belongs to.");

				break;
			}
			default:
			{
				throw new ArgumentOutOfRangeException(nameof(message), message.Kind, "Unhandled envelope kind.");
			}
		}

		if (message.ReplyToId is not null && !Ids.IsId(message.ReplyToId))
			throw new ProtocolException("A reply-to reference must be a valid message ID.");
	}

	// Only a decision may carry a runtime request reference, and it must carry one: without the displayed
	// revision there is no way to tell an informed approval from one made against different content.
	private static void ValidateDecision(Envelope message)
	{
		var is_decision = message.Kind == EEnvelopeKind.Decision;
		if (is_decision == (message.Decision is null))
			throw new ProtocolException("A runtime request reference is required on a decision and forbidden elsewhere.");

		if (message.Decision is null)
			return;

		if (!Ids.IsId(message.Decision.RuntimeRequestId) || !Ids.IsHash(message.Decision.RequestHash))
			throw new ProtocolException("A decision must name the runtime request and the exact revision shown to the human.");
	}

	public static string Serialize(Envelope message)
	{
		return JsonSerializer.Serialize(message, Json);
	}

	// Deserialization validates, so a malformed or hostile frame cannot enter the store as a trusted record.
	public static Envelope Deserialize(string text)
	{
		if (text.Length > MaxPayloadBytes * 2)
			throw new ProtocolException("Frame exceeds the maximum envelope size.");

		Envelope? message;
		try
		{
			message = JsonSerializer.Deserialize<Envelope>(text, Json);
		}
		catch (JsonException error)
		{
			throw new ProtocolException($"Malformed envelope: {error.Message}");
		}

		if (message is null)
			throw new ProtocolException("Empty envelope.");

		Validate(message);
		return message;
	}
}
