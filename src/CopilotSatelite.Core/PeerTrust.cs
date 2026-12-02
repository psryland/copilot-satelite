using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CopilotSatelite.Core;

// Why a peer was rejected during the TLS handshake. These are distinct from ordinary connection failures so a
// rejected identity is never retried as though it were a flaky network.
public enum EPeerRejection
{
	NoCertificate,
	NotPaired,
	FingerprintMismatch,
}

public sealed class PeerRejectedException(EPeerRejection reason, string message) : Exception(message)
{
	public EPeerRejection Reason { get; } = reason;
}

// A device this machine has paired with. The fingerprint is what pairing established; the display name exists
// only for the user interface and is never used to decide whether a peer is trusted. The relay key is the private
// pipe key the pair use to meet at the relay when they cannot connect directly.
public sealed record PairedPeer(string DeviceId, string Fingerprint, string DisplayName, string RelayKey);

// The set of peers this machine will talk to. Trust is explicit: a peer that is not in this set is refused even
// if it presents a certificate signed by something the operating system would otherwise accept.
public sealed class PeerTrust
{
	private readonly Dictionary<string, PairedPeer> m_peers = [];
	private readonly Lock m_lock = new();

	public void Pair(PairedPeer peer)
	{
		if (string.IsNullOrWhiteSpace(peer.Fingerprint))
			throw new ProtocolException("A paired peer must have a fingerprint.");

		if (!Ids.IsHash(peer.RelayKey))
			throw new ProtocolException("A paired peer must have a relay key.");

		lock (m_lock)
		{
			m_peers[peer.Fingerprint] = peer;
		}
	}

	// Unpairing takes effect on the next handshake. Existing links are torn down separately, because forgetting
	// a peer must not depend on that peer cooperating.
	public void Forget(string device_id)
	{
		lock (m_lock)
		{
			foreach (var (fingerprint, peer) in m_peers.ToArray())
			{
				if (peer.DeviceId == device_id)
					m_peers.Remove(fingerprint);
			}
		}
	}

	public IReadOnlyCollection<PairedPeer> Peers
	{
		get
		{
			lock (m_lock)
			{
				return m_peers.Values.ToArray();
			}
		}
	}

	// The certificate a peer presents is trusted only if its fingerprint is one pairing recorded. Chain and name
	// validation are irrelevant here: these are self-signed certificates on a private network, so the pinned
	// fingerprint is the whole of the trust decision.
	public PairedPeer Verify(X509Certificate2? certificate)
	{
		if (certificate is null)
			throw new PeerRejectedException(EPeerRejection.NoCertificate, "The peer presented no certificate.");

		var fingerprint = Fingerprint(certificate);
		lock (m_lock)
		{
			if (!m_peers.TryGetValue(fingerprint, out var peer))
				throw new PeerRejectedException(EPeerRejection.NotPaired, "The peer's certificate does not match any paired device.");

			return peer;
		}
	}

	// A SHA-256 hash of the whole certificate. This is the value shown to the user during pairing, so both
	// machines must compute it identically for the ceremony to mean anything.
	public static string Fingerprint(X509Certificate2 certificate)
	{
		return Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));
	}
}

// Creates and holds this device's own identity.
public static class DeviceIdentity
{
	// A long-lived self-signed certificate. There is no certificate authority on a home network, so the identity
	// is the key pair itself and pairing is what binds it to a device the user recognises.
	public static X509Certificate2 Create(string device_id, TimeProvider? clock = null)
	{
		var now = (clock ?? TimeProvider.System).GetUtcNow();
		using var key = RSA.Create(3072);
		var request = new CertificateRequest($"CN={device_id}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

		request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
		request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));

		// Both ends of a peer link authenticate, so the same certificate has to be valid as client and server.
		request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
			[Oid.FromFriendlyName("Server Authentication", OidGroup.EnhancedKeyUsage), Oid.FromFriendlyName("Client Authentication", OidGroup.EnhancedKeyUsage)],
			true));

		using var created = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(5));

		// A freshly created certificate carries an ephemeral key, which Windows will not use for TLS
		// authentication. Round-tripping through PKCS#12 puts the key in a container Schannel accepts.
		var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
		return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx, password), password, X509KeyStorageFlags.Exportable);
	}

	// Exporting with a password keeps the private key from sitting in the clear even briefly; the caller is
	// responsible for protecting the stored blob with DPAPI.
	public static byte[] Export(X509Certificate2 certificate, string password)
	{
		return certificate.Export(X509ContentType.Pfx, password);
	}
}

// TLS options for both ends of a peer link. They are built here rather than at each call site so the two
// directions cannot drift apart and end up enforcing different rules.
public static class PeerTls
{
	public static SslServerAuthenticationOptions Server(X509Certificate2 own, PeerTrust trust, Action<PairedPeer> on_verified)
	{
		return new SslServerAuthenticationOptions
		{
			ServerCertificate = own,
			EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls13 | System.Security.Authentication.SslProtocols.Tls12,

			// The client must authenticate too: a bridge that accepted anonymous clients would expose every
			// shared session to anything that could reach the port.
			ClientCertificateRequired = true,
			RemoteCertificateValidationCallback = Validator(trust, on_verified),
		};
	}

	public static SslClientAuthenticationOptions Client(X509Certificate2 own, PeerTrust trust, string target_host, Action<PairedPeer> on_verified)
	{
		return new SslClientAuthenticationOptions
		{
			TargetHost = target_host,
			ClientCertificates = [own],
			EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls13 | System.Security.Authentication.SslProtocols.Tls12,
			RemoteCertificateValidationCallback = Validator(trust, on_verified),
		};
	}

	// TLS for the pairing ceremony, which necessarily happens before there is any trust to check. The peer's
	// certificate is recorded rather than judged, and the ceremony decides afterwards by asking two humans
	// whether the code derived from it matches.
	//
	// Nothing reached this way may be treated as a peer. These options exist only for the seconds a user is
	// adding a machine, and the connection is used for nothing but the ceremony.
	public static SslServerAuthenticationOptions Introducing(X509Certificate2 own, Action<string> on_observed)
	{
		return new SslServerAuthenticationOptions
		{
			ServerCertificate = own,
			EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls13 | System.Security.Authentication.SslProtocols.Tls12,
			ClientCertificateRequired = true,
			RemoteCertificateValidationCallback = Observer(on_observed),
		};
	}

	public static SslClientAuthenticationOptions Introducing(X509Certificate2 own, string target_host, Action<string> on_observed)
	{
		return new SslClientAuthenticationOptions
		{
			TargetHost = target_host,
			ClientCertificates = [own],
			EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls13 | System.Security.Authentication.SslProtocols.Tls12,
			RemoteCertificateValidationCallback = Observer(on_observed),
		};
	}

	// Records the fingerprint of whatever the peer presented. A peer that presents nothing is still refused:
	// without a certificate there is no key for the code to be derived from, so there would be nothing for the
	// two humans to compare.
	private static RemoteCertificateValidationCallback Observer(Action<string> on_observed)
	{
		return (_, certificate, _, _) =>
		{
			if (certificate is null)
				return false;

			try
			{
				using var presented = new X509Certificate2(certificate);
				on_observed(PeerTrust.Fingerprint(presented));
				return true;
			}
			catch (Exception)
			{
				return false;
			}
		};
	}

	// Chain errors are expected and ignored for self-signed peers; the pinned fingerprint decides. Any exception
	// is converted to a refusal so a fault in the trust lookup can never be read as successful validation.
	private static RemoteCertificateValidationCallback Validator(PeerTrust trust, Action<PairedPeer> on_verified)
	{
		return (_, certificate, _, _) =>
		{
			try
			{
				using var presented = certificate is null ? null : new X509Certificate2(certificate);
				on_verified(trust.Verify(presented));
				return true;
			}
			catch (Exception)
			{
				return false;
			}
		};
	}
}
