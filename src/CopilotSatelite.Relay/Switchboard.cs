using System.Net.WebSockets;

namespace CopilotSatelite.Relay;

// Joins two WebSocket connections that present the same key and carries bytes between them.
//
// The relay never interprets what it carries. Both machines run mutual TLS end to end over the pipe, so the relay
// sees only ciphertext and cannot impersonate either machine: the certificates are pinned at pairing. The key only
// decides which two connections meet. Only authorized clients reach the switchboard, and one that guessed a key could
// at most occupy a pipe, not read from it.
public sealed class Switchboard(RelayLimits limits, TimeProvider time)
{
	// Sent as one text message to both ends once they have met. Everything after it is binary pipe data.
	public const string Joined = "joined";

	private readonly Dictionary<string, End> m_waiting = new(StringComparer.Ordinal);
	private readonly Dictionary<string, int> m_per_client = new(StringComparer.Ordinal);
	private readonly Lock m_lock = new();
	private int m_connections;

	public RelayLimits Limits => limits;

	// One connection waiting at the relay. The partner is completed only after the joined notice has been sent to
	// both ends, so neither end's pump can write to a socket while that notice is still being sent on it.
	private sealed class End(WebSocket socket)
	{
		public WebSocket Socket { get; } = socket;
		public TaskCompletionSource<End> Partner { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
	}

	// A pipe key is the lowercase hex of a SHA-256 hash. Anything else is refused before the upgrade.
	public static bool IsKey(string? key)
	{
		// Fixed shape keeps the waiting table free of arbitrary client strings.
		return key is { Length: 64 } && key.All(char.IsAsciiHexDigitLower);
	}

	// Reserves a connection slot for a client, or refuses when the client or the relay is full.
	public bool TryOpen(string client)
	{
		// Both bounds are checked together so a refused connection changes nothing.
		lock (m_lock)
		{
			var held = m_per_client.GetValueOrDefault(client);
			if (held >= limits.ConnectionsPerClient || m_connections >= limits.MaxConnections)
				return false;

			m_per_client[client] = held + 1;
			++m_connections;
			return true;
		}
	}

	// Releases a slot reserved by TryOpen.
	public void Closed(string client)
	{
		// Empty entries are removed so the table only holds clients with live connections.
		lock (m_lock)
		{
			var held = m_per_client.GetValueOrDefault(client) - 1;
			if (held <= 0)
				m_per_client.Remove(client);
			else
				m_per_client[client] = held;

			--m_connections;
		}
	}

	// Pipe ends currently waiting for a partner.
	public int Waiting
	{
		get
		{
			// Read under the lock because pipes join and leave on other threads.
			lock (m_lock)
			{
				return m_waiting.Count;
			}
		}
	}

	// Serves one accepted connection: waits for the other end with the same key, then carries this end's traffic to
	// it until either end closes. Returns when this end's part of the pipe is finished.
	public async Task ServeAsync(string key, WebSocket socket, CancellationToken cancel)
	{
		// Meet the other end, or give up when the wait ends.
		var self = new End(socket);
		var partner = await MeetAsync(key, self, cancel).ConfigureAwait(false);
		if (partner is null)
		{
			await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "No partner arrived").ConfigureAwait(false);
			return;
		}

		// Carry this end's traffic to the partner. Each socket is written only by its partner's pump, so no
		// socket ever has two concurrent writers.
		await PumpAsync(socket, partner.Socket, cancel).ConfigureAwait(false);
	}

	// Pairs this end with a waiting end of the same key, or waits to be paired. Returns the partner, or null when
	// the wait ended first.
	private async Task<End?> MeetAsync(string key, End self, CancellationToken cancel)
	{
		// The second arrival does the joining, so exactly one side sends both joined notices.
		End? waiting;
		lock (m_lock)
		{
			if (m_waiting.Remove(key, out waiting) == false)
				m_waiting[key] = self;
		}

		if (waiting is not null)
		{
			// Tell both ends before either pump starts. A waiting end whose client has gone fails here, and both
			// ends are released so the clients reconnect rather than one of them waiting on a dead partner.
			try
			{
				await SendJoinedAsync(waiting.Socket, cancel).ConfigureAwait(false);
				await SendJoinedAsync(self.Socket, cancel).ConfigureAwait(false);
			}
			catch (Exception error)
			{
				waiting.Partner.TrySetException(error);
				return null;
			}

			waiting.Partner.TrySetResult(self);
			return waiting;
		}

		try
		{
			// Wait for the other end. The wait is bounded so an abandoned end does not hold its slot forever.
			return await self.Partner.Task.WaitAsync(limits.MaxWait, time, cancel).ConfigureAwait(false);
		}
		catch (Exception) when (Withdraw(key, self))
		{
			// Withdrawn before anyone joined, so nothing else will touch this end.
			return null;
		}
		catch (Exception)
		{
			// A partner took this end just as the wait ended, or failed to join it. Its result decides.
			try
			{
				return await self.Partner.Task.ConfigureAwait(false);
			}
			catch (Exception)
			{
				return null;
			}
		}
	}

	// Removes a waiting end if it is still waiting. Returns false when a partner has already taken it.
	private bool Withdraw(string key, End self)
	{
		// Only this exact end is removed; a newer end under the same key belongs to someone else.
		lock (m_lock)
		{
			if (!m_waiting.TryGetValue(key, out var current) || !ReferenceEquals(current, self))
				return false;

			m_waiting.Remove(key);
			return true;
		}
	}

	private static Task SendJoinedAsync(WebSocket socket, CancellationToken cancel)
	{
		// One small text message marks the boundary between the relay's notice and the pipe data.
		return socket.SendAsync(System.Text.Encoding.ASCII.GetBytes(Joined), WebSocketMessageType.Text, true, cancel);
	}

	// Copies messages from one end to the other, rate limited, until the source closes or fails.
	private async Task PumpAsync(WebSocket source, WebSocket target, CancellationToken cancel)
	{
		// Throttling delays rather than drops, so a large message is slowed instead of breaking the pipe.
		var bucket = new TokenBucket(time, limits.BurstBytes, limits.BytesPerSecond);
		var buffer = new byte[64 * 1024];
		try
		{
			while (true)
			{
				// Forward each fragment as it arrives, preserving message boundaries and types.
				var received = await source.ReceiveAsync(buffer, cancel).ConfigureAwait(false);
				if (received.MessageType == WebSocketMessageType.Close)
					break;

				var wait = bucket.Take(received.Count);
				if (wait > TimeSpan.Zero)
					await Task.Delay(wait, time, cancel).ConfigureAwait(false);

				await target.SendAsync(buffer.AsMemory(0, received.Count), received.MessageType, received.EndOfMessage, cancel).ConfigureAwait(false);
			}

			// A clean close is passed on so the other machine sees the end of the stream.
			await CloseAsync(target, WebSocketCloseStatus.NormalClosure, "Partner closed").ConfigureAwait(false);
		}
		catch (Exception)
		{
			// A broken end breaks the pipe. Aborting releases the partner's pending read immediately.
			target.Abort();
		}
	}

	private static async Task CloseAsync(WebSocket socket, WebSocketCloseStatus status, string reason)
	{
		// Closing is best effort; a socket that has already gone needs nothing more.
		try
		{
			if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
				await socket.CloseOutputAsync(status, reason, CancellationToken.None).ConfigureAwait(false);
		}
		catch (Exception)
		{
		}
	}
}
