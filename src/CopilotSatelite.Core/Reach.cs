using System.Net;
using System.Net.Sockets;

namespace CopilotSatelite.Core;

// Where a paired machine lives.
//
// A name is recorded rather than an address. A home network hands out addresses that change, and a machine that
// remembered one would quietly become unreachable after a router restart. Resolving a name is not trustworthy,
// but it does not need to be: the pinned fingerprint means a wrong answer cannot impersonate the machine, only
// fail to be it.
public sealed record PeerAddress(string DeviceId, string HostName, int Port);

// Name resolution and outbound connections. Separated from the retry policy so the policy can be exercised
// without a network, and so a machine's several addresses are visibly tried rather than assumed to be one.
public interface INetwork
{
	Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancel);

	Task<Stream> ConnectAsync(IPAddress address, int port, CancellationToken cancel);
}

// Keeps trying to reach a paired machine.
//
// A machine that is switched off, asleep, or on another network is not a problem to be reported: it is the
// normal state of a laptop, and the right response is to keep looking until it comes back. A machine that
// answers but is not the one that was paired is the opposite, and stops the attempt at once.
public sealed class PeerReach(INetwork network, Func<TimeSpan, CancellationToken, Task>? wait = null)
{
	// Backs off quickly at first, because the common case is a machine that was restarted and is seconds away
	// from answering, then settles into a slow poll so an absent machine costs nothing to wait for.
	public static readonly TimeSpan[] Delays =
	[
		TimeSpan.FromSeconds(1),
		TimeSpan.FromSeconds(2),
		TimeSpan.FromSeconds(5),
		TimeSpan.FromSeconds(15),
		TimeSpan.FromSeconds(30),
	];

	private readonly Func<TimeSpan, CancellationToken, Task> m_wait = wait ?? ((span, cancel) => Task.Delay(span, cancel));

	// How many attempts have been made since the last success. Exposed so the user interface can say the
	// machine has not answered rather than silently showing nothing.
	public int Attempts { get; private set; }

	// Connects to a paired machine, waiting for it to appear if it is not there yet. Returns only when a
	// connection is open, or throws if the caller gave up or the machine turned out to be an impostor.
	public async Task<Stream> ConnectAsync(PeerAddress address, CancellationToken cancel)
	{
		while (true)
		{
			cancel.ThrowIfCancellationRequested();
			try
			{
				var stream = await AttemptAsync(address, cancel).ConfigureAwait(false);
				Attempts = 0;
				return stream;
			}
			catch (PeerRejectedException)
			{
				// Something answered and proved it holds a different key. Retrying would mean repeatedly
				// connecting to a stranger, so this is reported rather than waited out.
				throw;
			}
			catch (Exception) when (!cancel.IsCancellationRequested)
			{
				// Everything else means the machine is not reachable at the moment, which is ordinary.
			}

			var delay = Delays[Math.Min(Attempts, Delays.Length - 1)];
			Attempts++;
			await m_wait(delay, cancel).ConfigureAwait(false);
		}
	}

	// One attempt: resolve the name, then try each address it gives back.
	//
	// The name is resolved every time rather than once. That is the point of recording a name: an address
	// learned on a previous attempt is exactly the thing that goes stale.
	private async Task<Stream> AttemptAsync(PeerAddress address, CancellationToken cancel)
	{
		var found = await network.ResolveAsync(address.HostName, cancel).ConfigureAwait(false);
		if (found.Count == 0)
			throw new SocketException((int)SocketError.HostNotFound);

		// A machine may answer on more than one interface, and only some of them may be reachable from here.
		Exception? last = null;
		foreach (var candidate in found)
		{
			cancel.ThrowIfCancellationRequested();
			try
			{
				return await network.ConnectAsync(candidate, address.Port, cancel).ConfigureAwait(false);
			}
			catch (PeerRejectedException)
			{
				throw;
			}
			catch (Exception error)
			{
				last = error;
			}
		}

		throw last ?? new SocketException((int)SocketError.HostUnreachable);
	}
}

// Name resolution and connections as the operating system provides them.
public sealed class SystemNetwork : INetwork
{
	public async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancel)
	{
		// A literal address is accepted so a user whose network has no working name resolution can type one in
		// and still reach their machine.
		if (IPAddress.TryParse(host, out var literal))
			return [literal];

		return await Dns.GetHostAddressesAsync(host, cancel).ConfigureAwait(false);
	}

	public async Task<Stream> ConnectAsync(IPAddress address, int port, CancellationToken cancel)
	{
		var client = new TcpClient(address.AddressFamily);
		try
		{
			await client.ConnectAsync(address, port, cancel).ConfigureAwait(false);

			// Small frames are sent as soon as they are written: this carries a conversation, and holding a
			// reply back to fill a packet would add delay to every exchange.
			client.NoDelay = true;
			return client.GetStream();
		}
		catch (Exception)
		{
			client.Dispose();
			throw;
		}
	}
}
