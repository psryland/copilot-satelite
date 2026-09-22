using System.Text.Json;

namespace copilot_satelite.spike;

// Owns the crash boundaries exercised by the spike; mutations are serialized and atomically persisted.
public sealed class Store
{
	private readonly object m_lock = new();
	private readonly string m_path;
	private Journal m_journal;
	private bool m_faulted;
	private DateTimeOffset? m_last_seen;
	private const int Capacity = 256;

	public Store(string path)
	{
		m_path = path;
		m_journal = File.Exists(path) ? Wire.Read<Journal>(path) : new Journal();
	}

	public BridgeStatus Status(string device_id)
	{
		lock (m_lock)
		{
			RequireHealthy();
			return new BridgeStatus(device_id, m_journal.Registration, m_last_seen > DateTimeOffset.UtcNow.AddSeconds(-5), m_last_seen,
				m_journal.Inbox.Select(x => (object)new { x.Message.Id, x.Message.Kind, x.State, x.SdkMessageId, x.Detail }).ToArray(),
				m_journal.Outbox.Select(x => (object)new { x.Message.Id, x.Message.Kind, x.Accepted, x.Error }).ToArray());
		}
	}

	public Registration? Current()
	{
		lock (m_lock)
		{
			RequireHealthy();
			return m_journal.Registration;
		}
	}

	public void Activate(Registration registration)
	{
		ValidateRegistration(registration);
		lock (m_lock)
		{
			RequireHealthy();
			m_last_seen = DateTimeOffset.UtcNow;
			if (m_journal.Registration == registration)
				return;

			// Generation changes leave evidence intact but revoke its ability to deliver into another context.
			m_journal.Registration = registration;
			m_journal.Inbox = m_journal.Inbox.Select(x => x.State == "pending" ? x with { State = "invalidated" } : x).ToList();
			m_journal.Outbox = m_journal.Outbox.Select(x => x.Accepted ? x : x with { Error = "source_generation_invalidated" }).ToList();
			Save();
		}
	}

	public void RequireCurrent(Registration registration)
	{
		lock (m_lock)
		{
			RequireHealthy();
			if (m_journal.Registration is null || m_journal.Registration != registration)
				throw new InvalidOperationException("Session generation is not activated.");
		}
	}

	// Availability is a lease, not a persisted claim that a closed extension is still running.
	public void Heartbeat(Registration registration)
	{
		lock (m_lock)
		{
			RequireCurrent(registration);
			m_last_seen = DateTimeOffset.UtcNow;
		}
	}

	public Envelope Enqueue(LocalRequest request, Registration target)
	{
		lock (m_lock)
		{
			RequireCurrent(request.Registration);
			var message = new Envelope(request.Id, request.Kind, request.Registration, target, request.RelatedId, request.Payload);
			Validate(message);
			var previous = m_journal.Outbox.Find(x => x.Message.Id == message.Id);
			if (previous is not null)
			{
				RequireSame(previous.Message, message);
				return previous.Message;
			}
			if (m_journal.Outbox.Count >= Capacity)
				throw new InvalidOperationException("Spike outbox full. Preserve evidence and use a fresh test identity.");

			m_journal.Outbox.Add(new Outgoing(message));
			Save();
			return message;
		}
	}

	public void Receive(Envelope message)
	{
		Validate(message);
		lock (m_lock)
		{
			RequireHealthy();
			var previous = m_journal.Inbox.Find(x => x.Message.Id == message.Id);
			if (previous is not null)
			{
				RequireSame(previous.Message, message);
				return;
			}
			RequireCurrent(message.Target);
			if (m_journal.Inbox.Count >= Capacity)
				throw new InvalidOperationException("Spike inbox full.");

			m_journal.Inbox.Add(new Delivery(message, "pending"));
			Save();
		}
	}

	// A claimed message is never automatically re-claimed, even after a restart.
	public Delivery? Claim(Registration registration)
	{
		lock (m_lock)
		{
			RequireCurrent(registration);
			var index = m_journal.Inbox.FindIndex(x => x.State == "pending" && x.Message.Target == registration);
			if (index < 0)
				return null;

			var delivery = m_journal.Inbox[index] with { State = "claimed" };
			m_journal.Inbox[index] = delivery;
			Save();
			return delivery;
		}
	}

	public void Complete(Completion completion)
	{
		lock (m_lock)
		{
			RequireCurrent(completion.Registration);
			var index = m_journal.Inbox.FindIndex(x => x.Message.Id == completion.Id && x.Message.Target == completion.Registration);
			if (index < 0)
				throw new InvalidOperationException("Unknown delivery.");

			var previous = m_journal.Inbox[index];
			if (completion.State is not ("admitted" or "handled" or "admission_unknown" or "failed"))
				throw new ArgumentException("Invalid delivery outcome.");

			if (completion.State == "admitted" && string.IsNullOrWhiteSpace(completion.SdkMessageId))
				throw new ArgumentException("SDK admission requires its returned message ID.");

			var next = previous with { State = completion.State, SdkMessageId = completion.SdkMessageId, Detail = completion.Detail };
			if (previous.State != "claimed" && previous != next)
				throw new InvalidOperationException("Delivery already settled; it cannot be overwritten.");

			m_journal.Inbox[index] = next;
			Save();
		}
	}

	public Outgoing? Next()
	{
		lock (m_lock)
		{
			RequireHealthy();
			return m_journal.Outbox.FirstOrDefault(x => !x.Accepted && x.Message.Source == m_journal.Registration);
		}
	}

	public void TransportResult(string id, bool accepted, string? error)
	{
		lock (m_lock)
		{
			RequireHealthy();
			var index = m_journal.Outbox.FindIndex(x => x.Message.Id == id);
			var previous = m_journal.Outbox[index];

			// A result already in flight when the generation changed must not overwrite the fencing reason,
			// because that would report a retryable transport error for a message that will never be sent.
			if (previous.Message.Source != m_journal.Registration)
				return;

			if (previous.Accepted == accepted && previous.Error == error)
				return;

			m_journal.Outbox[index] = previous with { Accepted = accepted, Error = error };
			Save();
		}
	}

	private void Save()
	{
		try
		{
			Wire.Save(m_path, m_journal);
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException)
		{
			// Never acknowledge an in-memory mutation after its durable commit failed.
			m_faulted = true;
			throw;
		}
	}

	private void RequireHealthy()
	{
		if (m_faulted)
			throw new InvalidOperationException("Journal write failed. Stop the bridge and recover the durable state before continuing.");
	}

	private static void ValidateRegistration(Registration? registration)
	{
		if (registration is null || string.IsNullOrWhiteSpace(registration.SessionId) || registration.SessionId.Length > 128 ||
			!Guid.TryParseExact(registration.InstanceId, "N", out _))
			throw new ArgumentException("Invalid session registration.");
	}

	private static void Validate(Envelope message)
	{
		ValidateRegistration(message.Source);
		ValidateRegistration(message.Target);
		if (!Guid.TryParseExact(message.Id, "N", out _) || message.Payload.ValueKind != JsonValueKind.Object ||
			message.Payload.GetRawText().Length > 65536 ||
			message.Kind is not ("task" or "reply" or "status" or "request" or "decision" or "resolution"))
			throw new ArgumentException("Invalid or oversized envelope.");

		if (message.Kind != "task" && !Guid.TryParseExact(message.RelatedId, "N", out _))
			throw new ArgumentException("Non-task messages require a related task ID.");
	}

	private static void RequireSame(Envelope previous, Envelope message)
	{
		if (previous.Id != message.Id || previous.Kind != message.Kind || previous.Source != message.Source ||
			previous.Target != message.Target || previous.RelatedId != message.RelatedId ||
			!JsonElement.DeepEquals(previous.Payload, message.Payload))
			throw new InvalidOperationException("Message ID reused with different content.");
	}
}
