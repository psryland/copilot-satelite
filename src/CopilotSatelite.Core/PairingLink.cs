using System.Net.Security;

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
// Pairing always goes through the relay, keyed by a session code that one machine shows and the other's user types.
// The code only brings the two connections together; the six-digit comparison inside the TLS is what proves the two
// machines are talking to each other and not to the relay or anyone else.
public static class PairingLink
{
	// The TLS server name used over a relay pipe. It only affects the handshake's server name indication, because
	// the peer's certificate is judged by the people comparing codes, not by its name.
	private const string PipeHost = "copilot-satelite";

	// Waits at the relay for the machine whose user types this code, then starts the ceremony with it.
	public static async Task<PairingAttempt> HostAsync(MachineIdentity self, Uri relay, string code, CancellationToken cancel)
	{
		// The machine showing the code takes the TLS server role so the two ends never both try to be servers.
		var pipe = await RelayLink.ConnectAsync(relay, PairingCode.PipeKey(code), cancel).ConfigureAwait(false);
		return await AnswerAsync(self, pipe, cancel).ConfigureAwait(false);
	}

	// Meets the machine showing this code at the relay, then starts the ceremony with it.
	public static async Task<PairingAttempt> JoinAsync(MachineIdentity self, Uri relay, string code, CancellationToken cancel)
	{
		// The machine typing the code takes the TLS client role.
		var pipe = await RelayLink.ConnectAsync(relay, PairingCode.PipeKey(code), cancel).ConfigureAwait(false);
		return await DialAsync(self, pipe, cancel).ConfigureAwait(false);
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
