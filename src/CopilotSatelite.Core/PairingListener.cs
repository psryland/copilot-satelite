using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace CopilotSatelite.Core;

// Where a machine waits for a direct pairing on its own network. It is open only while the person is adding a machine,
// and it is separate from the peer port, which accepts only machines that are already paired.
//
// A connection must open with the key of the code this machine is showing. Anyone else is dropped before any TLS work
// is done for them. The key is only a filter: the six-digit comparison that follows is what authenticates the machine.
public sealed class PairingListener : IDisposable
{
	// How long a new connection has to send the code's key before it is dropped, so a silent connection cannot hold
	// up a real one for long.
	private static readonly TimeSpan PrefaceTimeout = TimeSpan.FromSeconds(5);

	private readonly TcpListener m_listener;

	private PairingListener(TcpListener listener)
	{
		m_listener = listener;
	}

	// The port actually listened on, which differs from the requested one when port 0 was asked for.
	public int Port => ((IPEndPoint)m_listener.LocalEndpoint).Port;

	// Starts listening on every address of this machine, IPv4 and IPv6. Throws SocketException when the port is taken.
	public static PairingListener Start(int port)
	{
		// One dual-mode socket covers both address families, so a name that resolves to either works.
		var listener = new TcpListener(IPAddress.IPv6Any, port);
		listener.Server.DualMode = true;
		listener.Start();
		return new PairingListener(listener);
	}

	// The bytes a joining machine sends first: the code's pipe key as raw bytes.
	public static byte[] Preface(string code)
	{
		return Convert.FromHexString(PairingCode.PipeKey(code));
	}

	// Waits for a connection that opens with this code's key, and returns it with the key already read. Connections
	// that send anything else, or nothing in time, are closed and the wait goes on.
	public async Task<Stream> AcceptAsync(string code, CancellationToken cancel)
	{
		var expected = Preface(code);
		while (true)
		{
			// Each connection is checked in turn; the bounded read keeps one silent caller from blocking the rest.
			var client = await m_listener.AcceptTcpClientAsync(cancel).ConfigureAwait(false);
			var accepted = false;
			try
			{
				var stream = client.GetStream();
				var received = new byte[expected.Length];
				using (var reading = CancellationTokenSource.CreateLinkedTokenSource(cancel))
				{
					reading.CancelAfter(PrefaceTimeout);
					await stream.ReadExactlyAsync(received, reading.Token).ConfigureAwait(false);
				}

				// A constant-time compare so the time taken says nothing about how much of a guess was right.
				accepted = CryptographicOperations.FixedTimeEquals(received, expected);
				if (accepted)
					return stream;
			}
			catch (Exception) when (!cancel.IsCancellationRequested)
			{
				// A caller that hung up or stayed silent is simply dropped.
			}
			finally
			{
				// Anything not handed back is closed, including when the whole wait is cancelled part way through.
				if (!accepted)
					client.Dispose();
			}

			cancel.ThrowIfCancellationRequested();
		}
	}

	public void Dispose()
	{
		// Stopping the listener refuses new connections; connections already handed out are owned by their callers.
		m_listener.Stop();
		m_listener.Dispose();
	}
}
