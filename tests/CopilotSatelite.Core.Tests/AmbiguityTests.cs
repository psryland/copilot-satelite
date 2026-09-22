using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

// A send whose outcome was never established is the one case where the bridge must not decide for itself.
// These tests exist to stop a future change from quietly turning "unknown" into either a retry or a discard.
public sealed class AmbiguityTests : IDisposable
{
	private readonly string m_path = Path.Combine(Path.GetTempPath(), $"satelite-{Ids.New()}.db");
	private readonly Store m_store;
	private readonly string m_binding = Ids.New();
	private readonly SessionRef m_source = Make.Session();
	private readonly SessionRef m_target = Make.Session();

	public AmbiguityTests()
	{
		m_store = new Store(m_path);
	}

	// A message handed to the transport, with no acknowledgement yet.
	private StoredMessage InFlight(long sequence = 0)
	{
		var stored = m_store.Enqueue(Make.Envelope(source: m_source, target: m_target, binding_id: m_binding, sequence: sequence), "outbound");
		m_store.TransportResult(stored.MessageId, ETransportState.Accepted, null);
		return stored;
	}

	[Fact]
	public void A_send_that_was_never_acknowledged_becomes_explicitly_unknown()
	{
		var stored = InFlight();

		Assert.Equal(1, m_store.MarkUnacknowledgedAsUnknown(m_binding, "the link dropped"));

		var after = m_store.Find(stored.MessageId);
		Assert.Equal(EDeliveryState.AdmissionUnknown, after!.Delivery);
		Assert.Equal("the link dropped", after.Detail);
	}

	// Work the peer confirmed it admitted is not ambiguous and must keep its settled outcome.
	[Fact]
	public void An_acknowledged_send_is_not_made_unknown()
	{
		var stored = InFlight();
		m_store.DeliveryResult(stored.MessageId, EDeliveryState.Admitted, null);

		Assert.Equal(0, m_store.MarkUnacknowledgedAsUnknown(m_binding, "the link dropped"));
		Assert.Equal(EDeliveryState.Admitted, m_store.Find(stored.MessageId)!.Delivery);
	}

	// Work still sitting in the outbox was never exposed to the peer, so its outcome is not in doubt.
	[Fact]
	public void Work_that_never_left_the_outbox_is_not_made_unknown()
	{
		var stored = m_store.Enqueue(Make.Envelope(source: m_source, target: m_target, binding_id: m_binding), "outbound");

		Assert.Equal(0, m_store.MarkUnacknowledgedAsUnknown(m_binding, "the link dropped"));
		Assert.Equal(EDeliveryState.Pending, m_store.Find(stored.MessageId)!.Delivery);
	}

	// The whole point of the decision: reconnecting must not quietly send the work a second time.
	[Fact]
	public void Reconnecting_does_not_resend_work_whose_outcome_is_unknown()
	{
		InFlight();
		m_store.MarkUnacknowledgedAsUnknown(m_binding, "the link dropped");

		Assert.Empty(m_store.Replay(m_binding, "outbound", after_sequence: -1));
	}

	[Fact]
	public void Unresolved_work_is_offered_for_a_person_to_decide()
	{
		var stored = InFlight();
		m_store.MarkUnacknowledgedAsUnknown(m_binding, "the link dropped");

		Assert.Equal([stored.MessageId], m_store.Unresolved(m_binding).Select(x => x.MessageId));
	}

	[Fact]
	public void An_unknown_outcome_survives_a_restart()
	{
		var stored = InFlight();
		m_store.MarkUnacknowledgedAsUnknown(m_binding, "the link dropped");
		m_store.Dispose();

		using var reopened = new Store(m_path);

		Assert.Equal(EDeliveryState.AdmissionUnknown, reopened.Find(stored.MessageId)!.Delivery);
	}

	[Fact]
	public void Abandoning_records_the_decision_and_clears_it_from_the_unresolved_list()
	{
		var stored = InFlight();
		m_store.MarkUnacknowledgedAsUnknown(m_binding, "the link dropped");

		m_store.Abandon(stored.MessageId, "Paul confirmed the laptop never ran it");

		Assert.Equal(EDeliveryState.Failed, m_store.Find(stored.MessageId)!.Delivery);
		Assert.Empty(m_store.Unresolved(m_binding));
	}

	// A retry is a new message, so the peer can recognise and refuse it if it already holds the original work.
	[Fact]
	public void Resubmitting_queues_a_new_message_rather_than_reviving_the_ambiguous_one()
	{
		var stored = InFlight();
		m_store.MarkUnacknowledgedAsUnknown(m_binding, "the link dropped");

		var replacement = Make.Envelope(source: m_source, target: m_target, binding_id: m_binding, sequence: 1);
		var queued = m_store.Resubmit(stored.MessageId, replacement, "Paul asked for it to be tried again");

		Assert.NotEqual(stored.MessageId, queued.MessageId);
		Assert.Equal(EDeliveryState.Pending, queued.Delivery);
		Assert.Equal(EDeliveryState.Failed, m_store.Find(stored.MessageId)!.Delivery);
		Assert.Empty(m_store.Unresolved(m_binding));
	}

	// Reusing the original identity would let the peer's duplicate suppression silently swallow the retry.
	[Fact]
	public void A_resubmission_cannot_reuse_the_ambiguous_message_identity()
	{
		var stored = InFlight();
		m_store.MarkUnacknowledgedAsUnknown(m_binding, "the link dropped");

		var same = Make.Envelope(source: m_source, target: m_target, binding_id: m_binding) with { MessageId = stored.MessageId };

		Assert.Throws<InvalidOperationException>(() => m_store.Resubmit(stored.MessageId, same, "retry"));
	}

	// Settled work must not be reopened through the ambiguity path, in either direction.
	[Fact]
	public void Work_with_a_known_outcome_cannot_be_abandoned_or_resubmitted()
	{
		var stored = InFlight();
		m_store.DeliveryResult(stored.MessageId, EDeliveryState.Admitted, null);

		Assert.Throws<InvalidOperationException>(() => m_store.Abandon(stored.MessageId, "no"));
		Assert.Throws<InvalidOperationException>(() =>
			m_store.Resubmit(stored.MessageId, Make.Envelope(source: m_source, target: m_target, binding_id: m_binding), "no"));
	}

	public void Dispose()
	{
		m_store.Dispose();
		foreach (var suffix in new[] { "", "-wal", "-shm" })
			File.Delete(m_path + suffix);
	}
}
