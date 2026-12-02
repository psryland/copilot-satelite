using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace CopilotSatelite.Core;

public sealed class MachineStoreException(string message, Exception? inner = null) : Exception(message, inner);

// Everything about this machine that has to outlast the process.
public sealed record MachineIdentity(string DeviceId, string DisplayName, X509Certificate2 Certificate)
{
	public string Fingerprint => PeerTrust.Fingerprint(Certificate);
}

// Keeps this machine's identity and the machines it has paired with on disk. A ceremony that had to be repeated
// after every restart would not be worth performing, so both are written as soon as they change.
public sealed class MachineStore{
	private readonly string m_folder;

	public MachineStore(string folder)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(folder);
		m_folder = folder;
	}

	public string IdentityPath => Path.Combine(m_folder, "identity.json");
	public string KeyPath => Path.Combine(m_folder, "identity.pfx");
	public string PeersPath => Path.Combine(m_folder, "peers.json");

	// Returns this machine's identity, creating one on first run. The same identity must come back every time,
	// because it is the thing the other machine was shown and agreed to during pairing.
	public MachineIdentity LoadOrCreate(string? display_name = null)
	{
		Directory.CreateDirectory(m_folder);
		if (File.Exists(IdentityPath) && File.Exists(KeyPath))
			return Reload();

		var identity = new StoredIdentity(Ids.New(), display_name ?? Environment.MachineName);
		var certificate = DeviceIdentity.Create(identity.DeviceId);

		// The key is written first so a crash between the two writes leaves no identity claiming a key that
		// was never saved; a half-written pair is repaired by starting again.
		File.WriteAllBytes(KeyPath, certificate.Export(X509ContentType.Pkcs12));
		File.WriteAllText(IdentityPath, JsonSerializer.Serialize(identity, Protocol.Json));
		return new MachineIdentity(identity.DeviceId, identity.DisplayName, certificate);
	}

	public IReadOnlyList<PairedPeer> LoadPeers()
	{
		if (!File.Exists(PeersPath))
			return [];

		try
		{
			// Entries without a relay key were paired under an older protocol that this build no longer speaks, so
			// they are dropped and those machines pair again.
			var peers = JsonSerializer.Deserialize<List<PairedPeer>>(File.ReadAllText(PeersPath), Protocol.Json) ?? [];
			return peers.Where(peer => Ids.IsHash(peer.RelayKey)).ToList();
		}
		catch (JsonException error)
		{
			// Reporting no paired machines would look like a fresh install and invite the user to pair again,
			// quietly abandoning the machines they already trust. A damaged file is said out loud instead.
			throw new MachineStoreException($"The list of paired machines at {PeersPath} could not be read.", error);
		}
	}

	public void SavePeers(IEnumerable<PairedPeer> peers)
	{
		ArgumentNullException.ThrowIfNull(peers);
		Directory.CreateDirectory(m_folder);
		File.WriteAllText(PeersPath, JsonSerializer.Serialize(peers.ToList(), Protocol.Json));
	}

	private MachineIdentity Reload()
	{
		try
		{
			var stored = JsonSerializer.Deserialize<StoredIdentity>(File.ReadAllText(IdentityPath), Protocol.Json)
				?? throw new MachineStoreException($"The identity at {IdentityPath} is empty.");

			var certificate = X509CertificateLoader.LoadPkcs12(File.ReadAllBytes(KeyPath), null, X509KeyStorageFlags.Exportable);
			return new MachineIdentity(stored.DeviceId, stored.DisplayName, certificate);
		}
		catch (Exception error) when (error is JsonException or CryptographicException)
		{
			// Silently minting a new identity would make every machine paired with this one refuse it without
			// explaining why, so a damaged identity is reported rather than replaced.
			throw new MachineStoreException($"The identity in {m_folder} could not be read.", error);
		}
	}

	private sealed record StoredIdentity(string DeviceId, string DisplayName);
}
