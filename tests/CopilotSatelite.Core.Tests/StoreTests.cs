using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

// The store is exercised against a real file rather than an in-memory database, because restart replay is one of
// the properties under test and an in-memory database cannot demonstrate it.
public sealed class StoreTests : IDisposable
{
	private readonly string m_path = Path.Combine(Path.GetTempPath(), $"satelite-{Ids.New()}.db");

	// A store written before bindings carried the controlled session's name still opens, and its bindings get a generic name.
	[Fact]
	public void A_binding_saved_before_names_were_recorded_loads_with_a_generic_name()
	{
		// Write a bindings table in the earlier layout, which has no worker_label column.
		using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={m_path};Pooling=False"))
		{
			db.Open();
			using var command = db.CreateCommand();
			command.CommandText = """
				create table bindings (
					binding_id text primary key, share_id text not null, proxy_session_id text not null, proxy_instance_id text not null,
					worker_session_id text not null, worker_instance_id text not null, peer_device_id text not null, state text not null, reason text);
				insert into bindings values ('b1', 's1', 'ps', 'pi', 'ws', 'wi', 'laptop', 'Active', null);
				""";
			command.ExecuteNonQuery();
		}

		using var store = new Store(m_path);
		var record = Assert.Single(store.LoadBindings());
		Assert.Equal("Session", record.WorkerLabel);
	}

	[Fact]
	public void A_message_accepted_by_the_store_survives_a_restart()
	{
		var message = Make.Envelope();
		using (var store = new Store(m_path))
			store.Enqueue(message, "outbound");

		using var reopened = new Store(m_path);
		var pending = reopened.Pending(message.BindingId, "outbound");

		Assert.Single(pending);
		Assert.Equal(message.MessageId, pending[0].MessageId);
	}

	[Fact]
	public void A_resent_frame_lands_on_the_existing_row_instead_of_being_delivered_twice()
	{
		using var store = new Store(m_path);
		var message = Make.Envelope();

		store.Enqueue(message, "outbound");
		store.Enqueue(message, "outbound");

		Assert.Single(store.Pending(message.BindingId, "outbound"));
	}

	[Fact]
	public void Replay_is_ordered_by_sequence_so_a_follow_up_cannot_overtake_the_task_it_belongs_to()
	{
		using var store = new Store(m_path);
		var binding_id = Ids.New();
		var source = Make.Session();
		var target = Make.Session();

		foreach (var sequence in new long[] { 2, 0, 1 })
			store.Enqueue(Make.Envelope(source: source, target: target, binding_id: binding_id, sequence: sequence), "outbound");

		var pending = store.Pending(binding_id, "outbound");
		Assert.Equal([0L, 1L, 2L], pending.Select(x => x.Sequence));
	}

	[Fact]
	public void A_full_queue_refuses_new_work_rather_than_silently_discarding_older_work()
	{
		using var store = new Store(m_path);
		var binding_id = Ids.New();
		var source = Make.Session();
		var target = Make.Session();

		for (var i = 0; i != Protocol.MaxQueueDepth; ++i)
			store.Enqueue(Make.Envelope(source: source, target: target, binding_id: binding_id), "outbound");

		var overflow = Make.Envelope(source: source, target: target, binding_id: binding_id);
		Assert.Throws<ProtocolException>(() => store.Enqueue(overflow, "outbound"));
		Assert.Equal(Protocol.MaxQueueDepth, store.Pending(binding_id, "outbound").Count);
	}

	[Fact]
	public void A_send_failure_is_recorded_as_a_real_error_and_not_as_success()
	{
		using var store = new Store(m_path);
		var message = Make.Envelope();
		store.Enqueue(message, "outbound");

		store.TransportResult(message.MessageId, ETransportState.TransportFailed, "peer unreachable");

		var row = store.Find(message.MessageId)!;
		Assert.Equal(ETransportState.TransportFailed, row.Transport);
		Assert.Equal(EDeliveryState.Pending, row.Delivery);
		Assert.Equal("peer unreachable", row.Detail);
	}

	[Fact]
	public void Reaching_the_peer_is_not_recorded_as_the_peer_agreeing_to_run_the_work()
	{
		using var store = new Store(m_path);
		var message = Make.Envelope();
		store.Enqueue(message, "outbound");

		store.TransportResult(message.MessageId, ETransportState.Accepted, null);

		var row = store.Find(message.MessageId)!;
		Assert.Equal(ETransportState.Accepted, row.Transport);
		Assert.Equal(EDeliveryState.Pending, row.Delivery);
	}

	[Fact]
	public void An_acknowledgement_lost_in_flight_is_recorded_as_unknown_rather_than_guessed_at()
	{
		using var store = new Store(m_path);
		var message = Make.Envelope();
		store.Enqueue(message, "outbound");

		store.TransportResult(message.MessageId, ETransportState.InFlight, null);
		store.DeliveryResult(message.MessageId, EDeliveryState.AdmissionUnknown, "connection lost before acknowledgement");

		var row = store.Find(message.MessageId)!;
		Assert.Equal(EDeliveryState.AdmissionUnknown, row.Delivery);
		Assert.NotEqual(EDeliveryState.Failed, row.Delivery);
	}

	[Fact]
	public void Work_queued_by_a_replaced_generation_is_fenced_rather_than_retried()
	{
		using var store = new Store(m_path);
		var source = Make.Session();
		var message = Make.Envelope(source: source);
		store.Enqueue(message, "outbound");

		var fenced = store.InvalidateGeneration(source, "sender reloaded");

		Assert.Equal(1, fenced);
		var row = store.Find(message.MessageId)!;
		Assert.Equal(ETransportState.GenerationInvalidated, row.Transport);
		Assert.Equal(EDeliveryState.Invalidated, row.Delivery);
		Assert.Empty(store.Pending(message.BindingId, "outbound"));
	}

	// This is the defect the M1 spike exposed live: an in-flight send completing after the fence overwrote the
	// fencing reason with an ordinary transport error, leaving a permanently misleading record.
	[Fact]
	public void A_late_transport_result_cannot_overwrite_the_reason_a_message_was_fenced()
	{
		using var store = new Store(m_path);
		var source = Make.Session();
		var message = Make.Envelope(source: source);
		store.Enqueue(message, "outbound");
		store.InvalidateGeneration(source, "sender reloaded");

		store.TransportResult(message.MessageId, ETransportState.TransportFailed, "HttpRequestException");

		var row = store.Find(message.MessageId)!;
		Assert.Equal(ETransportState.GenerationInvalidated, row.Transport);
		Assert.Equal("sender reloaded", row.Detail);
	}

	[Fact]
	public void A_malformed_envelope_never_reaches_the_store()
	{
		using var store = new Store(m_path);
		var message = Make.Envelope(EEnvelopeKind.Task) with { TaskId = Ids.New() };

		Assert.Throws<ProtocolException>(() => store.Enqueue(message, "outbound"));
		Assert.Null(store.Find(message.MessageId));
	}

	public void Dispose()
	{
		foreach (var suffix in new[] { "", "-wal", "-shm" })
			File.Delete(m_path + suffix);
	}
}
