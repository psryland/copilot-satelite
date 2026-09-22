using System.Net.Security;
using System.Net.Sockets;

namespace CopilotSatelite.Core;

// A pairing that has got as far as a code on the screen. Holding one open keeps the connection open, so it is
// disposed whether or not the two people go on to agree.
public sealed class PairingAttempt(PairingConversation conversation, Stream stream, TcpClient connection) : IDisposable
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
		return conversation.SettleAsync(accepted, cancel);
	}

	public void Dispose()
	{
		stream.Dispose();
		connection.Dispose();
	}
}

// Opens the connection a pairing ceremony runs over. Both directions are here together so the two ends cannot
// drift into using different rules for what may be accepted while pairing.
public static class PairingLink
{
	// Calls a machine the user picked out of the add-a-machine window.
	public static async Task<PairingAttempt> DialAsync(MachineIdentity self, string host, int port, CancellationToken cancel)
	{
		var connection = new TcpClient();
		try
		{
			await connection.ConnectAsync(host, port, cancel).ConfigureAwait(false);
			var observed = "";
			var stream = new SslStream(connection.GetStream(), leaveInnerStreamOpen: false);
			await stream.AuthenticateAsClientAsync(
				PeerTls.Introducing(self.Certificate, host, seen => observed = seen), cancel).ConfigureAwait(false);

			return await StartAsync(self, observed, stream, connection, cancel).ConfigureAwait(false);
		}
		catch (Exception)
		{
			connection.Dispose();
			throw;
		}
	}

	// Takes the call from a machine whose user picked this one. The listener belongs to the caller because it
	// must stop listening when the add-a-machine window closes.
	public static async Task<PairingAttempt> AnswerAsync(TcpListener listener, MachineIdentity self, CancellationToken cancel)
	{
		var connection = await listener.AcceptTcpClientAsync(cancel).ConfigureAwait(false);
		try
		{
			var observed = "";
			var stream = new SslStream(connection.GetStream(), leaveInnerStreamOpen: false);
			await stream.AuthenticateAsServerAsync(
				PeerTls.Introducing(self.Certificate, seen => observed = seen), cancel).ConfigureAwait(false);

			return await StartAsync(self, observed, stream, connection, cancel).ConfigureAwait(false);
		}
		catch (Exception)
		{
			connection.Dispose();
			throw;
		}
	}

	// Runs the introduction over an authenticated connection, carrying across the fingerprint that the
	// handshake actually saw rather than anything the peer went on to claim about itself.
	private static async Task<PairingAttempt> StartAsync(MachineIdentity self, string observed, SslStream stream, TcpClient connection, CancellationToken cancel)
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
			return new PairingAttempt(conversation, stream, connection);
		}
		catch (Exception)
		{
			stream.Dispose();
			throw;
		}
	}
}
