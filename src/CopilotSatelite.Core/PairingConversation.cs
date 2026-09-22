using System.Text;
using System.Text.Json;

namespace CopilotSatelite.Core;

// Carries the ceremony over a connection whose certificates have already been seen.
//
// This deliberately takes the observed fingerprint from its caller rather than reading one off the wire. The
// whole protection of the ceremony is that the code is derived from the key the peer actually holds, so a
// fingerprint that arrived as a message would be worth nothing.
public sealed class PairingConversation(Stream stream, PairingCeremony ceremony)
{
	// One JSON object per line. A peer that never sends a newline would otherwise be able to hold this machine
	// open while it grew a buffer without limit.
	private const int MaxLineBytes = 64 * 1024;

	public PairingCeremony Ceremony { get; } = ceremony;

	// Sends this machine's offer and takes the other's. Returns the state the ceremony reached, which is
	// Refused when the two machines turn out to be indistinguishable.
	public async Task<EPairingState> IntroduceAsync(string observed_fingerprint, CancellationToken cancel)
	{
		await SendAsync(Ceremony.Offer, cancel).ConfigureAwait(false);
		Ceremony.Introduce(await ReceiveAsync<PairingOffer>(cancel).ConfigureAwait(false), observed_fingerprint);
		return Ceremony.State;
	}

	// Sends this machine's ruling and, if it was an acceptance, waits for the other's.
	public async Task<EPairingState> SettleAsync(bool accepted, CancellationToken cancel)
	{
		await SendAsync(Ceremony.Confirm(accepted), cancel).ConfigureAwait(false);

		// A refusal settles the attempt on its own, and the other machine may well hang up the moment it is
		// told. Waiting for an answer that is not coming would turn a plain "no" into a stall.
		if (Ceremony.State is EPairingState.Refused)
			return Ceremony.State;

		Ceremony.Receive(await ReceiveAsync<PairingResponse>(cancel).ConfigureAwait(false));
		return Ceremony.State;
	}

	private async Task SendAsync<T>(T message, CancellationToken cancel)
	{
		var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, Protocol.Json) + "\n");
		try
		{
			await stream.WriteAsync(line, cancel).ConfigureAwait(false);
			await stream.FlushAsync(cancel).ConfigureAwait(false);
		}
		catch (Exception error) when (error is IOException or ObjectDisposedException)
		{
			throw new PairingException("The other machine could not be reached while pairing.");
		}
	}

	private async Task<T> ReceiveAsync<T>(CancellationToken cancel)
	{
		var line = await ReadLineAsync(cancel).ConfigureAwait(false);
		try
		{
			return JsonSerializer.Deserialize<T>(line, Protocol.Json)
				?? throw new PairingException("The other machine sent nothing where a message was expected.");
		}
		catch (JsonException)
		{
			// Anything may be listening on this port. Whatever it is, it is not a machine being paired with.
			throw new PairingException("The other machine sent something this build does not understand.");
		}
	}

	private async Task<byte[]> ReadLineAsync(CancellationToken cancel)
	{
		var buffer = new List<byte>(256);
		var one = new byte[1];
		while (true)
		{
			int read;
			try
			{
				read = await stream.ReadAsync(one, cancel).ConfigureAwait(false);
			}
			catch (Exception error) when (error is IOException or ObjectDisposedException)
			{
				// A connection dropped rather than closed arrives as a transport error. It means the same thing
				// here, and a caller should not have to know the difference to report it.
				throw new PairingException("The other machine closed the connection before the pairing finished.");
			}

			// The connection ended part-way through. Nothing is trusted on the strength of half a conversation.
			if (read == 0)
				throw new PairingException("The other machine closed the connection before the pairing finished.");

			if (one[0] == (byte)'\n')
				return [.. buffer];

			if (buffer.Count >= MaxLineBytes)
				throw new PairingException("The other machine sent more than a pairing message may contain.");

			buffer.Add(one[0]);
		}
	}
}
