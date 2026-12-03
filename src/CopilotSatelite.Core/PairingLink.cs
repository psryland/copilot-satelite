using System.Net.Security;
using System.Net.Sockets;

namespace CopilotSatelite.Core;

// A pairing that has got as far as a code on the screen. Holding one open keeps the connection open, so it is
// disposed whether or not the two people go on to agree.
public sealed class PairingAttempt(PairingConversation conversation, Stream stream) : IDisposable
{
	// The number both people compare. Reading it is only meaningful once the introduction has happened, which
	// is why an attempt is only handed out after that point.
	public string Code => conversation.Ceremony.Code;

	// The machine on the other end, once both people have accepted. Null at every other point.
	public PairedPeer? Result => conversation.Ceremony.Result;

	public EPairingState State => conversation.Ceremony.State;

	// Tells the other machine what this person decided and reports what the pair settled on.
	public Task<EPairingState> SettleAsync(bool accepted, CancellationToken cancel)
	{
		// The conversation owns the exchange of rulings.
		return conversation.SettleAsync(accepted, cancel);
	}

	public void Dispose()
	{
		// The TLS stream owns the transport beneath it, so disposing it closes the whole connection.
		stream.Dispose();
	}
}

// Opens the connection a pairing ceremony runs over. Both directions are here together so the two ends cannot
// drift into using different rules for what may be accepted while pairing.
//
// Two machines meet by a session code that one machine shows and the other's user types. They meet either directly,
// when the user also types the showing machine's name or address on the same network, or through a relay that both
// machines are allowed to use. The code only brings the two connections together; the six-digit comparison inside
// the TLS is what proves the two machines are talking to each other and not to the relay or anyone else.
public static class PairingLink
{
	// The TLS server name used over a relay pipe. It only affects the handshake's server name indication, because
	// the peer's certificate is judged by the people comparing codes, not by its name.
	private const string PipeHost = "copilot-satelite";

	// How long to wait after a relay attempt fails before trying again while hosting.
	private static readonly TimeSpan RelayRetry = TimeSpan.FromSeconds(3);

	// Waits for the machine whose user types this code, directly on the listener and through the relay, whichever are
	// given, then starts the ceremony with the first to arrive. Relay problems are passed to relay_problem and the
	// direct wait carries on; a refused relay token stops the relay wait for good.
	public static async Task<PairingAttempt> HostAsync(MachineIdentity self, string code, PairingListener? listener, RelayEndpoint? relay, Action<Exception>? relay_problem, CancellationToken cancel)
	{
		// The machine showing the code takes the TLS server role so the two ends never both try to be servers.
		if (listener is null && relay is null)
			throw new ArgumentException("Hosting a pairing needs a listener, a relay, or both.");

		var transport = await FirstTransportAsync(code, listener, relay, relay_problem, cancel).ConfigureAwait(false);
		return await AnswerAsync(self, transport, cancel).ConfigureAwait(false);
	}

	// Meets the machine showing this code at the relay, then starts the ceremony with it.
	public static async Task<PairingAttempt> JoinAsync(MachineIdentity self, RelayEndpoint relay, string code, CancellationToken cancel)
	{
		// The machine typing the code takes the TLS client role.
		var pipe = await RelayLink.ConnectAsync(relay, PairingCode.PipeKey(code), cancel).ConfigureAwait(false);
		return await DialAsync(self, pipe, cancel).ConfigureAwait(false);
	}

	// Connects straight to the machine showing this code, by name or address on the same network, then starts the
	// ceremony with it. No relay is involved.
	public static async Task<PairingAttempt> JoinDirectAsync(MachineIdentity self, string host, int port, string code, CancellationToken cancel)
	{
		// The connection opens with the code's key so the showing machine can drop anyone who does not know the code
		// before spending a handshake on them. The machine typing the code takes the TLS client role.
		ArgumentException.ThrowIfNullOrWhiteSpace(host);
		var client = new TcpClient();
		try
		{
			await client.ConnectAsync(host.Trim(), port, cancel).ConfigureAwait(false);
			var stream = client.GetStream();
			await stream.WriteAsync(PairingListener.Preface(code), cancel).ConfigureAwait(false);
			return await DialAsync(self, stream, cancel).ConfigureAwait(false);
		}
		catch (Exception)
		{
			client.Dispose();
			throw;
		}
	}

	// Races the direct listener against the relay and returns the first transport to connect. The loser is cancelled,
	// and if it connected anyway in the meantime, that connection is closed.
	private static async Task<Stream> FirstTransportAsync(string code, PairingListener? listener, RelayEndpoint? relay, Action<Exception>? relay_problem, CancellationToken cancel)
	{
		// Start whichever ways in are available.
		using var racing = CancellationTokenSource.CreateLinkedTokenSource(cancel);
		var waits = new List<Task<Stream>>();
		Task<Stream>? winner = null;
		if (listener is not null)
			waits.Add(listener.AcceptAsync(code, racing.Token));
		if (relay is not null)
			waits.Add(WaitAtRelayAsync(relay, code, relay_problem, racing.Token));

		try
		{
			// Take the first success. A wait that ends in failure leaves the others running, unless all have failed.
			var pending = new List<Task<Stream>>(waits);
			while (true)
			{
				var done = await Task.WhenAny(pending).ConfigureAwait(false);
				if (done.IsCompletedSuccessfully)
				{
					winner = done;
					return done.Result;
				}

				pending.Remove(done);
				if (pending.Count == 0)
					return await done.ConfigureAwait(false);
			}
		}
		finally
		{
			// Stop the losers, and close any that connected at the same moment so their other end is not left waiting.
			racing.Cancel();
			foreach (var wait in waits.Where(w => w != winner))
			{
				try
				{
					await (await wait.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
				}
				catch (Exception)
				{
				}
			}
		}
	}

	// Waits at the relay under the code until the other machine arrives, reconnecting each time the relay gives up on
	// a lone wait. Problems are reported and retried, except a refused token, which will not fix itself.
	private static async Task<Stream> WaitAtRelayAsync(RelayEndpoint relay, string code, Action<Exception>? relay_problem, CancellationToken cancel)
	{
		var key = PairingCode.PipeKey(code);
		while (true)
		{
			// A lone wait ending is normal and not reported; anything else is worth telling the user about.
			try
			{
				return await RelayLink.ConnectAsync(relay, key, cancel).ConfigureAwait(false);
			}
			catch (RelayRefusedException error)
			{
				relay_problem?.Invoke(error);
				throw;
			}
			catch (Exception error) when (!cancel.IsCancellationRequested)
			{
				if (error is not IOException)
					relay_problem?.Invoke(error);
			}

			await Task.Delay(RelayRetry, cancel).ConfigureAwait(false);
		}
	}

	// Runs the client end of the pairing handshake over a transport the caller opened. Takes ownership of it.
	public static async Task<PairingAttempt> DialAsync(MachineIdentity self, Stream transport, CancellationToken cancel)
	{
		// Record whatever certificate the other end presents; the people comparing codes decide whether to trust it.
		var observed = "";
		var stream = new SslStream(transport, leaveInnerStreamOpen: false);
		try
		{
			await stream.AuthenticateAsClientAsync(PeerTls.Introducing(self.Certificate, PipeHost, seen => observed = seen), cancel).ConfigureAwait(false);
		}
		catch (Exception)
		{
			stream.Dispose();
			throw;
		}

		return await StartAsync(self, observed, stream, cancel).ConfigureAwait(false);
	}

	// Runs the server end of the pairing handshake over a transport the caller opened. Takes ownership of it.
	public static async Task<PairingAttempt> AnswerAsync(MachineIdentity self, Stream transport, CancellationToken cancel)
	{
		// Record whatever certificate the other end presents; the people comparing codes decide whether to trust it.
		var observed = "";
		var stream = new SslStream(transport, leaveInnerStreamOpen: false);
		try
		{
			await stream.AuthenticateAsServerAsync(PeerTls.Introducing(self.Certificate, seen => observed = seen), cancel).ConfigureAwait(false);
		}
		catch (Exception)
		{
			stream.Dispose();
			throw;
		}

		return await StartAsync(self, observed, stream, cancel).ConfigureAwait(false);
	}

	// Runs the introduction over an authenticated connection, carrying across the fingerprint that the
	// handshake actually saw rather than anything the peer went on to claim about itself.
	private static async Task<PairingAttempt> StartAsync(MachineIdentity self, string observed, SslStream stream, CancellationToken cancel)
	{
		try
		{
			// A handshake that produced no fingerprint cannot produce a code either, and continuing would show
			// the user a number derived from nothing. The handshake itself refuses a peer presenting no
			// certificate, so this only catches a future change that accepts one without recording it.
			if (!Ids.IsHash(observed))
				throw new PairingException("The other machine did not present a certificate to pair with.");

			var ceremony = new PairingCeremony(self.DeviceId, self.DisplayName, self.Fingerprint);
			var conversation = new PairingConversation(stream, ceremony);
			await conversation.IntroduceAsync(observed, cancel).ConfigureAwait(false);
			return new PairingAttempt(conversation, stream);
		}
		catch (Exception)
		{
			stream.Dispose();
			throw;
		}
	}
}
