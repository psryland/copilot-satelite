namespace CopilotSatelite.Relay;

// The bounds that keep one public relay usable by everyone. The relay holds every pipe in memory and runs as a single
// instance, so these are what stop one client, or a stranger, from taking all of it.
public sealed record RelayLimits
{
	// Connections one network address may hold at once. A pair of machines needs at most two each, so this leaves room
	// for several machines behind one NAT while still bounding a single abusive address.
	public int ConnectionsPerAddress { get; init; } = 16;

	// Pipe ends, waiting or joined, across the whole relay.
	public int MaxConnections { get; init; } = 4000;

	// How long one end may wait for the other. Clients reconnect when this ends, so it only bounds how long an
	// abandoned end can hold a slot.
	public TimeSpan MaxWait { get; init; } = TimeSpan.FromMinutes(2);

	// Sustained bytes per second carried in each direction of one pipe, and the burst allowed above it. The burst
	// covers the largest single message the bridge sends, so a large prompt is slowed rather than refused.
	public double BytesPerSecond { get; init; } = 4 * 1024 * 1024;
	public double BurstBytes { get; init; } = 24 * 1024 * 1024;
}
