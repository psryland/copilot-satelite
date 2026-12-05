using System.Data;
using Microsoft.Data.Sqlite;

namespace CopilotSatelite.Core;

// One queued or received message together with the two facts that must never be conflated: whether we managed
// to hand it to the peer, and what the peer's session actually did with it.
public sealed record StoredMessage(
	string MessageId,
	string BindingId,
	string Direction,
	long Sequence,
	string Frame,
	ETransportState Transport,
	EDeliveryState Delivery,
	string? Detail,
	string SourceSessionId,
	string SourceInstanceId);

// Durable outbox and inbox. Everything is written before it is acknowledged, so a crash can lose an
// acknowledgement but never a message that a caller was told had been accepted.
public sealed class Store : IDisposable
{
	private readonly SqliteConnection m_db;
	private readonly Lock m_lock = new();

	public Store(string path)
	{
		m_db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
		m_db.Open();

		// WAL plus synchronous FULL is the combination that keeps a committed row after an abrupt power loss,
		// which is what "persist before acknowledge" actually depends on.
		Execute("pragma journal_mode=wal");
		Execute("pragma synchronous=full");
		Execute("""
			create table if not exists messages (
				message_id text primary key,
				binding_id text not null,
				direction text not null,
				sequence integer not null,
				frame text not null,
				transport text not null,
				delivery text not null,
				detail text,
				source_session_id text not null,
				source_instance_id text not null,
				created_utc text not null
			)
			""");
		Execute("create index if not exists idx_messages_pending on messages (binding_id, direction, sequence)");
		Execute("""
			create table if not exists shares (
				share_id text primary key,
				worker_session_id text not null,
				worker_instance_id text not null,
				peer_device_id text not null,
				label text not null
			)
			""");
		Execute("""
			create table if not exists bindings (
				binding_id text primary key,
				share_id text not null,
				proxy_session_id text not null,
				proxy_instance_id text not null,
				worker_session_id text not null,
				worker_instance_id text not null,
				peer_device_id text not null,
				state text not null,
				reason text,
				worker_label text not null
			)
			""");

		// Stores created before bindings recorded the controlled session's name gain the column once.
		// Their existing rows get a generic name because the real one was never received.
		if (!HasColumn("bindings", "worker_label"))
			Execute("alter table bindings add column worker_label text not null default 'Session'");
	}

	// Whether an existing table already has a column, for one-time schema upgrades.
	private bool HasColumn(string table, string column)
	{
		// Each row of table_info describes one column, with its name in the second field.
		using var command = m_db.CreateCommand();
		command.CommandText = $"pragma table_info({table})";
		using var reader = command.ExecuteReader();
		while (reader.Read())
		{
			if (reader.GetString(1) == column)
				return true;
		}
		return false;
	}

	private void Execute(string sql)
	{
		using var command = m_db.CreateCommand();
		command.CommandText = sql;
		command.ExecuteNonQuery();
	}

	// Shares and bindings survive a tray restart. They are separate from message rows because authority can
	// exist before any task has been sent and revocation must survive after all related messages are gone.
	public IReadOnlyList<Share> LoadShares()
	{
		lock (m_lock)
		{
			using var command = m_db.CreateCommand();
			command.CommandText = "select share_id, worker_session_id, worker_instance_id, peer_device_id, label from shares";
			using var reader = command.ExecuteReader();
			var shares = new List<Share>();
			while (reader.Read())
			{
				shares.Add(new Share(
					reader.GetString(0),
					new SessionRef(reader.GetString(1), reader.GetString(2)),
					reader.GetString(3),
					reader.GetString(4)));
			}
			return shares;
		}
	}

	public IReadOnlyList<BindingRecord> LoadBindings()
	{
		lock (m_lock)
		{
			using var command = m_db.CreateCommand();
			command.CommandText = """
				select binding_id, share_id, proxy_session_id, proxy_instance_id,
				       worker_session_id, worker_instance_id, peer_device_id, state, reason, worker_label
				from bindings
				""";
			using var reader = command.ExecuteReader();
			var bindings = new List<BindingRecord>();
			while (reader.Read())
			{
				var binding = new Binding(
					reader.GetString(0),
					reader.GetString(1),
					new SessionRef(reader.GetString(2), reader.GetString(3)),
					new SessionRef(reader.GetString(4), reader.GetString(5)));
				bindings.Add(new BindingRecord(
					binding,
					reader.GetString(6),
					reader.GetString(9),
					Enum.Parse<EBindingState>(reader.GetString(7)),
					reader.IsDBNull(8) ? null : reader.GetString(8)));
			}
			return bindings;
		}
	}

	public void SaveShare(Share share)
	{
		lock (m_lock)
		{
			using var command = m_db.CreateCommand();
			command.CommandText = """
				insert into shares (share_id, worker_session_id, worker_instance_id, peer_device_id, label)
				values ($id, $worker_session, $worker_instance, $peer, $label)
				on conflict(share_id) do update set
					worker_session_id = excluded.worker_session_id,
					worker_instance_id = excluded.worker_instance_id,
					peer_device_id = excluded.peer_device_id,
					label = excluded.label
				""";
			command.Parameters.AddWithValue("$id", share.ShareId);
			command.Parameters.AddWithValue("$worker_session", share.Worker.SessionId);
			command.Parameters.AddWithValue("$worker_instance", share.Worker.InstanceId);
			command.Parameters.AddWithValue("$peer", share.PeerDeviceId);
			command.Parameters.AddWithValue("$label", share.Label);
			command.ExecuteNonQuery();
		}
	}

	public void RemoveShare(string share_id)
	{
		lock (m_lock)
		{
			using var command = m_db.CreateCommand();
			command.CommandText = "delete from shares where share_id = $id";
			command.Parameters.AddWithValue("$id", share_id);
			command.ExecuteNonQuery();
		}
	}

	public void SaveBinding(BindingRecord record)
	{
		lock (m_lock)
		{
			using var command = m_db.CreateCommand();
			command.CommandText = """
				insert into bindings (
					binding_id, share_id, proxy_session_id, proxy_instance_id,
					worker_session_id, worker_instance_id, peer_device_id, state, reason, worker_label)
				values (
					$id, $share, $proxy_session, $proxy_instance,
					$worker_session, $worker_instance, $peer, $state, $reason, $worker_label)
				on conflict(binding_id) do update set
					share_id = excluded.share_id,
					proxy_session_id = excluded.proxy_session_id,
					proxy_instance_id = excluded.proxy_instance_id,
					worker_session_id = excluded.worker_session_id,
					worker_instance_id = excluded.worker_instance_id,
					peer_device_id = excluded.peer_device_id,
					state = excluded.state,
					reason = excluded.reason,
					worker_label = excluded.worker_label
				""";
			command.Parameters.AddWithValue("$id", record.Binding.BindingId);
			command.Parameters.AddWithValue("$share", record.Binding.ShareId);
			command.Parameters.AddWithValue("$proxy_session", record.Binding.Proxy.SessionId);
			command.Parameters.AddWithValue("$proxy_instance", record.Binding.Proxy.InstanceId);
			command.Parameters.AddWithValue("$worker_session", record.Binding.Worker.SessionId);
			command.Parameters.AddWithValue("$worker_instance", record.Binding.Worker.InstanceId);
			command.Parameters.AddWithValue("$peer", record.PeerDeviceId);
			command.Parameters.AddWithValue("$state", record.State.ToString());
			command.Parameters.AddWithValue("$reason", (object?)record.Reason ?? DBNull.Value);
			command.Parameters.AddWithValue("$worker_label", record.WorkerLabel);
			command.ExecuteNonQuery();
		}
	}

	// Enqueue is the only way work enters the outbox, and it commits before returning so a caller that sees
	// success can rely on the message surviving a restart.
	public StoredMessage Enqueue(Envelope message, string direction)
	{
		return Add(message, direction, assign_sequence: false);
	}

	// Locally originated work has its place in the stream chosen here, inside the transaction that records it,
	// because two sessions submitting at the same moment would otherwise be handed the same sequence and one
	// would silently take the other's place during replay.
	public StoredMessage Append(Envelope message, string direction)
	{
		return Add(message, direction, assign_sequence: true);
	}

	private StoredMessage Add(Envelope message, string direction, bool assign_sequence)
	{
		Protocol.Validate(message);

		lock (m_lock)
		{
			using var transaction = m_db.BeginTransaction(IsolationLevel.Serializable);

			// A replayed frame must land on the existing row rather than creating a second copy, because the
			// peer may legitimately resend anything it did not see acknowledged.
			var existing = Read(message.MessageId, transaction);
			if (existing is not null)
			{
				transaction.Commit();
				return existing;
			}

			var depth = Count(message.BindingId, direction, transaction);
			if (depth >= Protocol.MaxQueueDepth)
				throw new ProtocolException($"Queue for this binding is full ({Protocol.MaxQueueDepth}); refusing rather than dropping older work.");

			if (assign_sequence)
				message = message with { Sequence = HighestSequence(message.BindingId, direction, transaction) + 1 };

			var row = new StoredMessage(
				MessageId: message.MessageId,
				BindingId: message.BindingId,
				Direction: direction,
				Sequence: message.Sequence,
				Frame: Protocol.Serialize(message),
				Transport: ETransportState.Queued,
				Delivery: EDeliveryState.Pending,
				Detail: null,
				SourceSessionId: message.Source.SessionId,
				SourceInstanceId: message.Source.InstanceId);

			using (var command = m_db.CreateCommand())
			{
				command.Transaction = transaction;
				command.CommandText = """
					insert into messages
						(message_id, binding_id, direction, sequence, frame, transport, delivery, detail,
						 source_session_id, source_instance_id, created_utc)
					values
						($id, $binding, $direction, $sequence, $frame, $transport, $delivery, null,
						 $session, $instance, $created)
					""";
				command.Parameters.AddWithValue("$id", row.MessageId);
				command.Parameters.AddWithValue("$binding", row.BindingId);
				command.Parameters.AddWithValue("$direction", row.Direction);
				command.Parameters.AddWithValue("$sequence", row.Sequence);
				command.Parameters.AddWithValue("$frame", row.Frame);
				command.Parameters.AddWithValue("$transport", row.Transport.ToString());
				command.Parameters.AddWithValue("$delivery", row.Delivery.ToString());
				command.Parameters.AddWithValue("$session", row.SourceSessionId);
				command.Parameters.AddWithValue("$instance", row.SourceInstanceId);
				command.Parameters.AddWithValue("$created", DateTime.UtcNow.ToString("o"));
				command.ExecuteNonQuery();
			}

			transaction.Commit();
			return row;
		}
	}

	// Pending work is replayed in sequence order after a restart, which is what makes an interrupted send
	// resume instead of quietly disappearing.
	public IReadOnlyList<StoredMessage> Pending(string binding_id, string direction)
	{
		lock (m_lock)
		{
			using var command = m_db.CreateCommand();
			command.CommandText = """
				select message_id, binding_id, direction, sequence, frame, transport, delivery, detail,
				       source_session_id, source_instance_id
				from messages
				where binding_id = $binding and direction = $direction and transport in ('Queued', 'TransportFailed')
				order by sequence, rowid
				""";
			command.Parameters.AddWithValue("$binding", binding_id);
			command.Parameters.AddWithValue("$direction", direction);

			using var reader = command.ExecuteReader();
			var rows = new List<StoredMessage>();
			while (reader.Read())
				rows.Add(Materialize(reader));

			return rows;
		}
	}

	// Recording a transport outcome is separate from recording execution, so a message that reached the peer is
	// never presented as work the peer's session agreed to run.
	public void TransportResult(string message_id, ETransportState state, string? detail)
	{
		lock (m_lock)
		{
			var row = Read(message_id, transaction: null);
			if (row is null)
				return;

			// A late result from a send that was already in flight must not resurrect a message whose authority
			// has since been withdrawn: fencing and revocation are terminal, and overwriting them with a
			// retryable transport error would be permanently misleading.
			if (row.Transport is ETransportState.GenerationInvalidated or ETransportState.Revoked)
				return;

			Update(message_id, state, row.Delivery, detail);
		}
	}

	public void DeliveryResult(string message_id, EDeliveryState state, string? detail)
	{
		lock (m_lock)
		{
			var row = Read(message_id, transaction: null);
			if (row is null)
				return;

			Update(message_id, row.Transport, state, detail);
		}
	}

	// A message that was handed to the transport but never acknowledged has an unknown outcome: it may have been
	// admitted by the peer, or lost. Resending is not safe and neither is discarding, so the ambiguity is recorded
	// as itself and left for a person to resolve.
	public int MarkUnacknowledgedAsUnknown(string binding_id, string reason)
	{
		lock (m_lock)
		{
			using var command = m_db.CreateCommand();
			command.CommandText = """
				update messages
				set delivery = 'AdmissionUnknown', detail = $detail
				where binding_id = $binding and direction = 'outbound'
				  and transport = 'InFlight' and delivery in ('Pending', 'Claimed')
				""";
			command.Parameters.AddWithValue("$binding", binding_id);
			command.Parameters.AddWithValue("$detail", reason);
			return command.ExecuteNonQuery();
		}
	}

	// Work whose outcome was never established. A caller shows these to a person rather than acting on them.
	public IReadOnlyList<StoredMessage> Unresolved(string binding_id)
	{
		lock (m_lock)
		{
			using var command = m_db.CreateCommand();
			command.CommandText = """
				select message_id, binding_id, direction, sequence, frame, transport, delivery, detail,
				       source_session_id, source_instance_id
				from messages
				where binding_id = $binding and delivery = 'AdmissionUnknown'
				order by sequence, rowid
				""";
			command.Parameters.AddWithValue("$binding", binding_id);

			using var reader = command.ExecuteReader();
			var rows = new List<StoredMessage>();
			while (reader.Read())
				rows.Add(Materialize(reader));

			return rows;
		}
	}

	// Abandoning an ambiguous message records the decision without claiming to know what the peer did with it.
	public void Abandon(string message_id, string reason)
	{
		lock (m_lock)
		{
			var row = Read(message_id, transaction: null)
				?? throw new InvalidOperationException($"No message {message_id} to abandon.");

			if (row.Delivery != EDeliveryState.AdmissionUnknown)
				throw new InvalidOperationException("Only a message with an unknown outcome can be abandoned.");

			Update(message_id, row.Transport, EDeliveryState.Failed, reason);
		}
	}

	// When a person decides ambiguous work should be tried again, it is queued as a new message rather than the
	// original being revived. The peer therefore sees a distinct message it can refuse if it already has the work.
	public StoredMessage Resubmit(string message_id, Envelope replacement, string reason)
	{
		lock (m_lock)
		{
			var row = Read(message_id, transaction: null)
				?? throw new InvalidOperationException($"No message {message_id} to resubmit.");

			if (row.Delivery != EDeliveryState.AdmissionUnknown)
				throw new InvalidOperationException("Only a message with an unknown outcome can be resubmitted.");

			if (replacement.MessageId == message_id)
				throw new InvalidOperationException("A resubmission must be a new message, not the ambiguous one.");

			Update(message_id, row.Transport, EDeliveryState.Failed, reason);
			return Append(replacement, row.Direction);
		}
	}

	// When a session generation is replaced, its unsent work loses authority. The reason is recorded distinctly
	// from a transport failure so an operator is never invited to expect an automatic retry that cannot happen.
	public int InvalidateGeneration(SessionRef replaced, string reason)
	{
		lock (m_lock)
		{
			using var command = m_db.CreateCommand();
			command.CommandText = """
				update messages
				set transport = 'GenerationInvalidated', delivery = 'Invalidated', detail = $detail
				where source_session_id = $session and source_instance_id = $instance
				  and transport in ('Queued', 'TransportFailed')
				""";
			command.Parameters.AddWithValue("$session", replaced.SessionId);
			command.Parameters.AddWithValue("$instance", replaced.InstanceId);
			command.Parameters.AddWithValue("$detail", reason);
			return command.ExecuteNonQuery();
		}
	}

	// The highest sequence for which this side holds an unbroken run from the start of the stream. A gap stops
	// the watermark, so a peer resuming from it re-sends the gap rather than assuming the later arrivals imply
	// the earlier ones were received.
	public long HighestContiguous(string binding_id, string direction)
	{
		lock (m_lock)
		{
			using var command = m_db.CreateCommand();
			command.CommandText = """
				select distinct sequence from messages
				where binding_id = $binding and direction = $direction
				order by sequence
				""";
			command.Parameters.AddWithValue("$binding", binding_id);
			command.Parameters.AddWithValue("$direction", direction);

			using var reader = command.ExecuteReader();

			// Streams start at zero, so an empty side reports -1 and receives the whole stream.
			var watermark = -1L;
			while (reader.Read())
			{
				var sequence = reader.GetInt64(0);
				if (sequence != watermark + 1)
					break;

				watermark = sequence;
			}

			return watermark;
		}
	}

	// What to re-send to a peer that resumed from the given watermark. Messages whose authority was withdrawn are
	// deliberately excluded: a reconnect must not become a way for fenced or revoked work to reach the peer.
	public IReadOnlyList<StoredMessage> Replay(string binding_id, string direction, long after_sequence)
	{
		lock (m_lock)
		{
			using var command = m_db.CreateCommand();
			command.CommandText = """
				select message_id, binding_id, direction, sequence, frame, transport, delivery, detail,
				       source_session_id, source_instance_id
				from messages
				where binding_id = $binding and direction = $direction and sequence > $after
				  and transport not in ('GenerationInvalidated', 'Revoked')
				  and delivery != 'AdmissionUnknown'
				order by sequence, rowid
				""";
			command.Parameters.AddWithValue("$binding", binding_id);
			command.Parameters.AddWithValue("$direction", direction);
			command.Parameters.AddWithValue("$after", after_sequence);

			using var reader = command.ExecuteReader();
			var rows = new List<StoredMessage>();
			while (reader.Read())
				rows.Add(Materialize(reader));

			return rows;
		}
	}

	public StoredMessage? Find(string message_id)
	{
		lock (m_lock)
		{
			return Read(message_id, transaction: null);
		}
	}

	private void Update(string message_id, ETransportState transport, EDeliveryState delivery, string? detail)
	{
		using var command = m_db.CreateCommand();
		command.CommandText = "update messages set transport = $transport, delivery = $delivery, detail = $detail where message_id = $id";
		command.Parameters.AddWithValue("$transport", transport.ToString());
		command.Parameters.AddWithValue("$delivery", delivery.ToString());
		command.Parameters.AddWithValue("$detail", (object?)detail ?? DBNull.Value);
		command.Parameters.AddWithValue("$id", message_id);
		command.ExecuteNonQuery();
	}

	private StoredMessage? Read(string message_id, SqliteTransaction? transaction)
	{
		using var command = m_db.CreateCommand();
		command.Transaction = transaction;
		command.CommandText = """
			select message_id, binding_id, direction, sequence, frame, transport, delivery, detail,
			       source_session_id, source_instance_id
			from messages where message_id = $id
			""";
		command.Parameters.AddWithValue("$id", message_id);

		using var reader = command.ExecuteReader();
		return reader.Read() ? Materialize(reader) : null;
	}

	private long Count(string binding_id, string direction, SqliteTransaction transaction)
	{
		using var command = m_db.CreateCommand();
		command.Transaction = transaction;
		command.CommandText = "select count(*) from messages where binding_id = $binding and direction = $direction and transport in ('Queued', 'TransportFailed')";
		command.Parameters.AddWithValue("$binding", binding_id);
		command.Parameters.AddWithValue("$direction", direction);
		return (long)(command.ExecuteScalar() ?? 0L);
	}

	// The highest sequence ever used for this stream, including messages that have since failed or been fenced.
	// Reusing a retired sequence would make the peer's contiguity check accept a gap as filled.
	private long HighestSequence(string binding_id, string direction, SqliteTransaction transaction)
	{
		using var command = m_db.CreateCommand();
		command.Transaction = transaction;
		command.CommandText = "select coalesce(max(sequence), -1) from messages where binding_id = $binding and direction = $direction";
		command.Parameters.AddWithValue("$binding", binding_id);
		command.Parameters.AddWithValue("$direction", direction);
		return (long)(command.ExecuteScalar() ?? -1L);
	}

	private static StoredMessage Materialize(SqliteDataReader reader)
	{
		return new StoredMessage(
			MessageId: reader.GetString(0),
			BindingId: reader.GetString(1),
			Direction: reader.GetString(2),
			Sequence: reader.GetInt64(3),
			Frame: reader.GetString(4),
			Transport: Enum.Parse<ETransportState>(reader.GetString(5)),
			Delivery: Enum.Parse<EDeliveryState>(reader.GetString(6)),
			Detail: reader.IsDBNull(7) ? null : reader.GetString(7),
			SourceSessionId: reader.GetString(8),
			SourceInstanceId: reader.GetString(9));
	}

	public void Dispose()
	{
		m_db.Dispose();
	}
}
