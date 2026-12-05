using System.Text.Json;
using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

// Shared envelope construction. Tests state only the field under examination so an assertion failure points at
// the rule being tested rather than at incidental setup.
internal static class Make
{
	// The first line of a connection. Written the way the extension writes it, so a change to the greeting
	// breaks these tests rather than leaving them agreeing with an outdated shape.
	public static string Hello(string token)
	{
		return JsonSerializer.Serialize(new SessionHello(token, null, Version: Control.Version), Protocol.Json);
	}

	public static string Hello(SessionRef session, int? version = Control.Version)
	{
		return JsonSerializer.Serialize(new SessionHello(null, session, Version: version), Protocol.Json);
	}

	public static JsonElement Payload(string text = "hello")
	{
		return JsonDocument.Parse($$"""{"text":{{JsonSerializer.Serialize(text)}}}""").RootElement.Clone();
	}

	public static SessionRef Session()
	{
		return new SessionRef(Ids.New(), Ids.New());
	}

	// Supplies a connected session whose display metadata cannot affect its generated protocol identity.
	public static ConnectedSession ConnectedSession(string? display_name = null)
	{
		return new ConnectedSession(Session(), Ids.New(), display_name);
	}

	// Stands in for a real SHA-256 over what a human was shown, which is twice the length of an identifier.
	public static string Hash()
	{
		return Ids.New() + Ids.New();
	}

	public static Envelope Envelope(
		EEnvelopeKind kind = EEnvelopeKind.Task,
		SessionRef? source = null,
		SessionRef? target = null,
		string? binding_id = null,
		string? task_id = null,
		DecisionRef? decision = null,
		long sequence = 0,
		JsonElement? payload = null)
	{
		var needs_task = kind is not EEnvelopeKind.Task and not EEnvelopeKind.Revocation;
		return new Envelope
		{
			Version = Protocol.Version,
			MessageId = Ids.New(),
			Kind = kind,
			BindingId = binding_id ?? Ids.New(),
			Source = source ?? Session(),
			Target = target ?? Session(),
			Sequence = sequence,
			Payload = payload ?? Payload(),
			TaskId = task_id ?? (needs_task ? Ids.New() : null),
			Decision = decision ?? (kind == EEnvelopeKind.Decision ? new DecisionRef(Ids.New(), Hash()) : null),
		};
	}
}

public class ProtocolTests
{
	[Fact]
	public void An_envelope_survives_a_serialization_round_trip()
	{
		var original = Make.Envelope(EEnvelopeKind.Reply);
		var restored = Protocol.Deserialize(Protocol.Serialize(original));

		Assert.Equal(original.MessageId, restored.MessageId);
		Assert.Equal(original.Kind, restored.Kind);
		Assert.Equal(original.Source, restored.Source);
		Assert.Equal(original.TaskId, restored.TaskId);
		Assert.Equal(original.Payload.GetRawText(), restored.Payload.GetRawText());
	}

	[Fact]
	public void A_peer_speaking_another_protocol_version_is_refused_rather_than_guessed_at()
	{
		var message = Make.Envelope() with { Version = Protocol.Version + 1 };
		Assert.Throws<ProtocolException>(() => Protocol.Validate(message));
	}

	[Fact]
	public void An_oversized_payload_is_refused_so_one_frame_cannot_exhaust_local_storage()
	{
		var message = Make.Envelope(payload: Make.Payload(new string('x', Protocol.MaxPayloadBytes + 1)));
		Assert.Throws<ProtocolException>(() => Protocol.Validate(message));
	}

	[Fact]
	public void Ten_mibibytes_of_image_data_fit_through_local_and_peer_frames()
	{
		// Base64 expansion and envelope metadata remain below the explicit sixteen MiB wire bound.
		var data = Convert.ToBase64String(new byte[10 * 1024 * 1024]);
		var payload = JsonSerializer.SerializeToElement(new
		{
			prompt = "inspect this",
			attachments = new[] { new { data, mime_type = "image/png", display_name = "image.png" } },
		}, Protocol.Json);
		var message = Make.Envelope(payload: payload);
		Protocol.Validate(message);

		var request = new SubmitRequest(message.Kind, message.BindingId, message.Target, payload);
		var frame = Control.Frame(EControlKind.Submit, Ids.New(), request);
		var serialized = Control.Serialize(frame);

		Assert.NotEmpty(serialized);
		Assert.Equal(EControlKind.Submit, Control.Deserialize(serialized).Kind);
	}

	[Fact]
	public void A_task_cannot_name_a_parent_because_it_opens_its_own_conversation()
	{
		var message = Make.Envelope(EEnvelopeKind.Task) with { TaskId = Ids.New() };
		Assert.Throws<ProtocolException>(() => Protocol.Validate(message));
	}

	[Theory]
	[InlineData(EEnvelopeKind.Reply)]
	[InlineData(EEnvelopeKind.Status)]
	[InlineData(EEnvelopeKind.Request)]
	[InlineData(EEnvelopeKind.Resolution)]
	public void Output_cannot_be_exported_without_naming_the_task_it_belongs_to(EEnvelopeKind kind)
	{
		var message = Make.Envelope(kind) with { TaskId = null };
		Assert.Throws<ProtocolException>(() => Protocol.Validate(message));
	}

	[Fact]
	public void A_decision_without_the_revision_shown_to_the_human_is_refused()
	{
		var message = Make.Envelope(EEnvelopeKind.Decision) with { Decision = null };
		Assert.Throws<ProtocolException>(() => Protocol.Validate(message));
	}

	[Fact]
	public void Only_a_decision_may_carry_a_runtime_request_reference()
	{
		var message = Make.Envelope(EEnvelopeKind.Reply) with { Decision = new DecisionRef(Ids.New(), Make.Hash()) };
		Assert.Throws<ProtocolException>(() => Protocol.Validate(message));
	}

	// The extension computes this hash in another language, so its shape is a contract between the two. An
	// identifier-length value would mean something other than a full SHA-256 was sent.
	[Fact]
	public void A_decision_whose_revision_is_not_a_full_hash_is_refused()
	{
		var message = Make.Envelope(EEnvelopeKind.Decision) with { Decision = new DecisionRef(Ids.New(), Ids.New()) };
		Assert.Throws<ProtocolException>(() => Protocol.Validate(message));
	}

	[Fact]
	public void An_envelope_cannot_address_its_own_session_generation()
	{
		var session = Make.Session();
		var message = Make.Envelope(source: session, target: session);
		Assert.Throws<ProtocolException>(() => Protocol.Validate(message));
	}

	[Theory]
	[InlineData("")]
	[InlineData("{")]
	[InlineData("null")]
	[InlineData("""{"version":1}""")]
	public void A_malformed_frame_is_rejected_rather_than_entering_the_store_as_a_trusted_record(string frame)
	{
		Assert.Throws<ProtocolException>(() => Protocol.Deserialize(frame));
	}

	[Fact]
	public void A_friendly_label_is_never_accepted_where_an_opaque_identifier_is_required()
	{
		Assert.False(Ids.IsId("TestSession1"));
		Assert.False(Ids.IsId(Ids.New().ToUpperInvariant()));
		Assert.True(Ids.IsId(Ids.New()));
	}
}
