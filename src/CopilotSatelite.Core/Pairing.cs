using System.Security.Cryptography;
using System.Text;

namespace CopilotSatelite.Core;

// What each machine says about itself during the ceremony.
//
// There is deliberately no fingerprint here. The only fingerprint that counts is the one taken from the
// certificate the peer actually presented in the handshake, so a machine in the middle cannot claim to be
// somebody else: whatever it says, the code is computed from the key it actually holds.
public sealed record PairingOffer
{
	public required int Version { get; init; }
	public required string DeviceId { get; init; }
	public required string DisplayName { get; init; }

	// Ties the code to this attempt, so a code observed once cannot be made to appear again by replaying an
	// earlier exchange.
	public required string Nonce { get; init; }

	public bool IsWellFormed =>
		Version == Protocol.Version &&
		Ids.IsId(DeviceId) &&
		Ids.IsId(Nonce) &&
		!string.IsNullOrWhiteSpace(DisplayName);
}

// Each machine's human ruling, sent to the other so neither pairs alone.
public sealed record PairingResponse
{
	public required int Version { get; init; }
	public required bool Accepted { get; init; }
}

// How a pairing attempt ended.
public enum EPairingState
{
	// Waiting for the other machine's offer.
	Offering,

	// Both offers are in and the code can be shown; waiting on the two humans.
	Confirming,

	Paired,

	// Somebody said no, or the two machines could not be told apart. Ordinary, and not an error.
	Refused,
}

public sealed class PairingException(string message) : Exception(message);

// The ceremony that turns a machine seen on the network into a machine this one trusts.
//
// The code both screens show is derived from both certificates and both nonces. A machine in the middle holds
// its own key, so it can only ever produce a code that matches one screen, and the two humans see different
// numbers. This is the whole of the protection: neither machine can tell on its own whether it is talking to
// the other, and nothing on the network can be trusted to say so.
public sealed class PairingCeremony
{
	// Short enough to read aloud or compare at a glance, long enough that guessing it is not worth attempting
	// within the seconds the ceremony is open.
	public const int CodeDigits = 6;

	private readonly string m_fingerprint;
	private bool? m_local;
	private bool? m_remote;
	private PairingOffer? m_their_offer;
	private string? m_their_fingerprint;

	public PairingCeremony(string device_id, string display_name, string fingerprint)
	{
		if (!Ids.IsHash(fingerprint))
			throw new PairingException("This machine's own certificate fingerprint is not a SHA-256 hash.");

		m_fingerprint = fingerprint;
		Offer = new PairingOffer
		{
			Version = Protocol.Version,
			DeviceId = device_id,
			DisplayName = display_name,
			Nonce = Ids.New(),
		};
	}

	// This machine's offer, to be sent to the other.
	public PairingOffer Offer { get; }

	public EPairingState State { get; private set; } = EPairingState.Offering;

	// The paired peer, once both humans have accepted. Null in every other state, so a caller cannot record
	// trust for a ceremony that has not concluded.
	public PairedPeer? Result { get; private set; }

	// Takes the other machine's offer together with the fingerprint of the certificate it presented in the
	// handshake. The caller must pass the observed certificate rather than anything the peer claimed.
	public void Introduce(PairingOffer offer, string observed_fingerprint)
	{
		if (State != EPairingState.Offering)
			throw new PairingException("This pairing attempt has already moved past the introduction.");

		if (!offer.IsWellFormed)
			throw new PairingException("The other machine's offer is not one this build understands.");

		if (!Ids.IsHash(observed_fingerprint))
			throw new PairingException("The observed certificate fingerprint is not a SHA-256 hash.");

		// Two machines sharing an identity cannot be told apart, so there would be nothing for the code to
		// distinguish. This is a refusal rather than a throw because a restored backup is a plausible way to
		// arrive here, and the user deserves to be told rather than to see a crash.
		if (offer.DeviceId == Offer.DeviceId || observed_fingerprint == m_fingerprint)
		{
			State = EPairingState.Refused;
			return;
		}

		m_their_offer = offer;
		m_their_fingerprint = observed_fingerprint;
		State = EPairingState.Confirming;
	}

	// The number both machines show their user. Available only once both offers are in: a code shown before
	// then would be a number this machine made up alone, which is precisely what the ceremony is there to avoid.
	public string Code
	{
		get
		{
			if (State is EPairingState.Offering)
				throw new PairingException("The code is not known until the other machine has introduced itself.");

			if (m_their_offer is null || m_their_fingerprint is null)
				throw new PairingException("This pairing attempt was refused before a code could be derived.");

			return Derive(m_fingerprint, Offer.Nonce, m_their_fingerprint, m_their_offer.Nonce);
		}
	}

	// Records this machine's human ruling and returns what to send to the other machine. Refusing is reported
	// rather than simply dropping the connection, so the other user sees that their machine was declined
	// instead of watching it fail and wondering whether to try again.
	public PairingResponse Confirm(bool accepted)
	{
		if (State is EPairingState.Offering)
			throw new PairingException("Nothing can be confirmed until the other machine has introduced itself.");

		m_local = accepted;
		Settle();
		return new PairingResponse { Version = Protocol.Version, Accepted = accepted };
	}

	// Records the other machine's human ruling.
	public void Receive(PairingResponse response)
	{
		if (State is EPairingState.Offering)
			throw new PairingException("The other machine cannot rule on a code it has not been shown.");

		if (response.Version != Protocol.Version)
			throw new PairingException($"The other machine speaks protocol version {response.Version}.");

		m_remote = response.Accepted;
		Settle();
	}

	// Pairs only once both machines have accepted. A single refusal settles the attempt immediately, because
	// there is nothing left for the other answer to change.
	private void Settle()
	{
		if (State is EPairingState.Refused or EPairingState.Paired)
			return;

		if (m_local is false || m_remote is false)
		{
			State = EPairingState.Refused;
			return;
		}

		if (m_local is not true || m_remote is not true)
			return;

		// The recorded fingerprint is the observed one. Recording the claimed one would undo the ceremony: the
		// machine that was confirmed is the one holding this key.
		State = EPairingState.Paired;
		var relay_key = DeriveRelayKey(m_fingerprint, Offer.Nonce, m_their_fingerprint!, m_their_offer!.Nonce);
		Result = new PairedPeer(m_their_offer.DeviceId, m_their_fingerprint!, m_their_offer.DisplayName, relay_key);
	}

	// Derives the relay pipe key the pair uses to find each other when they cannot connect directly. Both machines
	// compute the same key from the same inputs as the code. The nonces travelled only inside the pairing TLS, so
	// nobody else, including the relay, can compute it.
	public static string DeriveRelayKey(string own_fingerprint, string own_nonce, string their_fingerprint, string their_nonce)
	{
		// Sorted for the same reason as the code, and labelled differently so the key reveals nothing about the code.
		var ours = $"{own_fingerprint}:{own_nonce}";
		var theirs = $"{their_fingerprint}:{their_nonce}";
		var (first, second) = string.CompareOrdinal(ours, theirs) <= 0 ? (ours, theirs) : (theirs, ours);
		var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"copilot-satelite:relay:{Protocol.Version}:{first}:{second}"));
		return Convert.ToHexStringLower(hash);
	}

	// Derives the code from both certificates and both nonces. The two sides are sorted so that each machine
	// feeds the hash the same bytes in the same order, which is what lets them reach the same number without
	// either deciding it for the other.
	public static string Derive(string own_fingerprint, string own_nonce, string their_fingerprint, string their_nonce)
	{
		var ours = $"{own_fingerprint}:{own_nonce}";
		var theirs = $"{their_fingerprint}:{their_nonce}";
		var (first, second) = string.CompareOrdinal(ours, theirs) <= 0 ? (ours, theirs) : (theirs, ours);

		// The version is inside the hash so that a future change to the ceremony cannot produce a matching code
		// against a machine that is following the older rules.
		var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"copilot-satelite:pairing:{Protocol.Version}:{first}:{second}"));

		// Taken from the top of the hash and reduced to decimal digits, which are easier to compare aloud than
		// hex and carry no risk of a character being misread for another.
		var value = ((ulong)BitConverter.ToUInt32(hash, 0) << 16) | BitConverter.ToUInt16(hash, 4);
		return (value % (ulong)Math.Pow(10, CodeDigits)).ToString($"D{CodeDigits}");
	}
}
