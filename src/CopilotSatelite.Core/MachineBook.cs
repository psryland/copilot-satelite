namespace CopilotSatelite.Core;

// The set of machines this one trusts, as a value rather than a file. Pairing with a machine that is already
// known has to mean replacing what is known about it, so the rule lives here where it can be checked.
public static class MachineBook
{
	// Returns the set that should be kept once a pairing has succeeded.
	public static IReadOnlyList<PairedPeer> With(IEnumerable<PairedPeer> known, PairedPeer added)
	{
		// A machine that was reinstalled comes back with the same name and identifier but a new key, and a
		// machine whose key survived a rename comes back the other way round. Either way it is the same
		// machine, and leaving the old entry behind would offer the user a peer that can never connect.
		var kept = known
			.Where(peer => peer.DeviceId != added.DeviceId && peer.Fingerprint != added.Fingerprint)
			.ToList();

		kept.Add(added);
		return kept;
	}

	// Returns the set that should be kept once the user has removed a machine.
	public static IReadOnlyList<PairedPeer> Without(IEnumerable<PairedPeer> known, string fingerprint)
	{
		return [.. known.Where(peer => peer.Fingerprint != fingerprint)];
	}
}
