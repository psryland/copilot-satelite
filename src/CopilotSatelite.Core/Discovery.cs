using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace CopilotSatelite.Core;

// What a machine says about itself while it is being added. None of this is trusted: an announcement is only a
// hint about where to look, and the fingerprint in it is what the ceremony asks the two humans to confirm. A
// machine that lies here gets a code that does not match the other screen.
public sealed record Beacon
{
	public required int Version { get; init; }
	public required string DeviceId { get; init; }
	public required string DisplayName { get; init; }
	public required string HostName { get; init; }
	public required int Port { get; init; }
	public required string Fingerprint { get; init; }

	// A beacon arrives from anyone on the network, so every field is checked before it is shown to a human or
	// used to dial. The host name is deliberately not validated beyond being present: resolving it is allowed to
	// fail, and a pinned fingerprint means a wrong answer cannot impersonate anyone.
	public bool IsWellFormed =>
		Version == Protocol.Version &&
		Ids.IsId(DeviceId) &&
		Ids.IsHash(Fingerprint) &&
		!string.IsNullOrWhiteSpace(DisplayName) &&
		!string.IsNullOrWhiteSpace(HostName) &&
		Port is > 0 and <= 65535;
}

// A machine currently announcing itself, as this machine last heard it.
public sealed record Sighting(Beacon Beacon, DateTimeOffset SeenAt);

// Carries announcements to and from the local network. Discovery owns no sockets itself so its rules can be
// exercised without a network, and so a platform that needs a different socket setup can supply one.
public interface IBeaconChannel : IDisposable
{
	ValueTask SendAsync(byte[] datagram, CancellationToken cancel);

	ValueTask<byte[]> ReceiveAsync(CancellationToken cancel);
}

// Finds the other machine while the user is adding it.
//
// Announcing is not something this application does in the background: a laptop joins networks its owner does
// not control, and a machine that advertises there tells strangers what software it runs and what it is called.
// Nothing is sent unless the user has opened the add-a-machine flow, and paired machines are reached by name
// afterwards rather than by listening for each other.
public sealed class Discovery(Beacon self, IBeaconChannel channel, TimeProvider? clock = null)
{
	// How long a machine stays in the list after its last announcement. Long enough to survive a lost datagram,
	// short enough that a machine whose user has closed the dialog stops being offered.
	public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(15);

	// Announcements repeat because the other machine's user may open their dialog at any moment, and because a
	// multicast datagram may simply be dropped.
	public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

	private readonly Dictionary<string, Sighting> m_seen = [];
	private readonly TimeProvider m_clock = clock ?? TimeProvider.System;
	private readonly Lock m_lock = new();

	// Raised when a machine is heard from for the first time, or announces itself with different details.
	public event Action<Beacon>? Seen;

	// The machines currently announcing themselves, most recently heard first.
	public IReadOnlyList<Beacon> Visible
	{
		get
		{
			lock (m_lock)
			{
				Expire();
				return m_seen.Values.OrderByDescending(x => x.SeenAt).Select(x => x.Beacon).ToArray();
			}
		}
	}

	// Announces this machine and collects what it hears until cancelled. Cancelling is the only way this returns:
	// it is driven by the dialog being open, not by having found something, because the user may be waiting for a
	// machine that has not been switched on yet.
	public async Task RunAsync(CancellationToken cancel)
	{
		var listening = ListenAsync(cancel);
		var announcing = AnnounceAsync(cancel);
		await Task.WhenAll(listening, announcing).ConfigureAwait(false);
	}

	// Repeats this machine's announcement until cancelled.
	public async Task AnnounceAsync(CancellationToken cancel)
	{
		var datagram = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(self, Protocol.Json));
		try
		{
			while (!cancel.IsCancellationRequested)
			{
				await channel.SendAsync(datagram, cancel).ConfigureAwait(false);
				await Task.Delay(Interval, m_clock, cancel).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException) when (cancel.IsCancellationRequested)
		{
			// Closing the dialog is how announcing is meant to stop.
		}
	}

	// Collects announcements until cancelled.
	public async Task ListenAsync(CancellationToken cancel)
	{
		try
		{
			while (!cancel.IsCancellationRequested)
			{
				var datagram = await channel.ReceiveAsync(cancel).ConfigureAwait(false);
				Accept(datagram);
			}
		}
		catch (OperationCanceledException) when (cancel.IsCancellationRequested)
		{
			// Closing the dialog is how listening is meant to stop.
		}
	}

	// Records one announcement. Anything on the network can send to a multicast group, so a datagram that is not
	// a beacon this build understands is discarded rather than allowed to stop discovery: otherwise unrelated
	// traffic on the same group would make adding a machine impossible.
	public void Accept(byte[] datagram)
	{
		Beacon? beacon;
		try
		{
			beacon = JsonSerializer.Deserialize<Beacon>(datagram, Protocol.Json);
		}
		catch (JsonException)
		{
			return;
		}

		if (beacon is null || !beacon.IsWellFormed)
			return;

		// Multicast is delivered back to the sender, and offering the user their own machine would be a way to
		// pair a machine with itself.
		if (beacon.DeviceId == self.DeviceId)
			return;

		var changed = false;
		lock (m_lock)
		{
			changed = !m_seen.TryGetValue(beacon.DeviceId, out var previous) || previous.Beacon != beacon;
			m_seen[beacon.DeviceId] = new Sighting(beacon, m_clock.GetUtcNow());
		}

		// Raised outside the lock because a handler updates the user interface, and holding a lock across that
		// invites a deadlock against whatever thread is reading the visible list.
		if (changed)
			Seen?.Invoke(beacon);
	}

	// Drops machines that have stopped announcing. Called under the lock.
	private void Expire()
	{
		var cutoff = m_clock.GetUtcNow() - Lifetime;
		foreach (var (device_id, sighting) in m_seen.ToArray())
		{
			if (sighting.SeenAt < cutoff)
				m_seen.Remove(device_id);
		}
	}
}

// Announcements over UDP multicast on the local network.
public sealed class MulticastChannel : IBeaconChannel
{
	// A group in the administratively scoped range, which routers do not forward beyond the local network. The
	// port is fixed because two machines that have never met cannot agree on one.
	public static readonly IPAddress Group = IPAddress.Parse("239.7.61.12");
	public const int Port = 47612;

	private readonly UdpClient m_socket;
	private readonly IPEndPoint m_destination;

	public MulticastChannel(IPAddress? group = null, int port = Port)
	{
		var address = group ?? Group;

		// Both machines bind the same port on a network where they may be the same machine during development,
		// so the port is shared rather than owned exclusively.
		m_socket = new UdpClient(AddressFamily.InterNetwork);
		m_socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
		m_socket.Client.Bind(new IPEndPoint(IPAddress.Any, port));
		m_socket.JoinMulticastGroup(address);
		m_destination = new IPEndPoint(address, port);
	}

	public async ValueTask SendAsync(byte[] datagram, CancellationToken cancel)
	{
		await m_socket.SendAsync(datagram, m_destination, cancel).ConfigureAwait(false);
	}

	public async ValueTask<byte[]> ReceiveAsync(CancellationToken cancel)
	{
		var result = await m_socket.ReceiveAsync(cancel).ConfigureAwait(false);
		return result.Buffer.ToArray();
	}

	public void Dispose()
	{
		m_socket.Dispose();
	}
}
