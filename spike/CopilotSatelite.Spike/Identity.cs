using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;

namespace copilot_satelite.spike;

// Creates isolated, user-only spike identities; no trust is inferred from discovery or host names.
public static class Identity
{
	public static string Pin(X509Certificate2 certificate)
	{
		return Convert.ToHexString(SHA256.HashData(certificate.RawData));
	}

	public static X509Certificate2 Load(string directory)
	{
		// Schannel needs an OS-backed key, not the ephemeral key returned by the PEM loader.
		using var certificate = X509Certificate2.CreateFromPemFile(Path.Combine(directory, "identity.pem"), Path.Combine(directory, "identity.key"));
		var pkcs12 = certificate.Export(X509ContentType.Pkcs12);
		try
		{
			return X509CertificateLoader.LoadPkcs12(pkcs12, null, X509KeyStorageFlags.UserKeySet);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(pkcs12);
		}
	}

	public static bool Matches(X509Certificate2? certificate, string? pin)
	{
		return certificate is not null && pin is not null &&
			certificate.NotBefore.ToUniversalTime() <= DateTime.UtcNow && certificate.NotAfter.ToUniversalTime() >= DateTime.UtcNow &&
			CryptographicOperations.FixedTimeEquals(
				System.Text.Encoding.ASCII.GetBytes(Pin(certificate)),
				System.Text.Encoding.ASCII.GetBytes(pin));
	}

	// Refuse existing paths rather than changing permissions on a caller's existing directory.
	public static void Initialize(string directory, string name, int port, string listen_address)
	{
		if (Directory.Exists(directory) || File.Exists(directory))
			throw new InvalidOperationException("The identity directory must not already exist.");

		if (port is < 1024 or > 65535 || !IPAddress.TryParse(listen_address, out _))
			throw new ArgumentException("Use a port from 1024 to 65535 and a numeric listen address.");

		var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("No Windows user SID.");
		var security = new DirectorySecurity();
		security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
		security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
			InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
		new DirectoryInfo(directory).Create(security);

		using var key = RSA.Create(3072);
		var request = new CertificateRequest("CN=copilot-satelite-spike", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
		request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
		request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
		request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
			new OidCollection { new("1.3.6.1.5.5.7.3.1"), new("1.3.6.1.5.5.7.3.2") }, false));
		using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30));
		File.WriteAllText(Path.Combine(directory, "identity.pem"), certificate.ExportCertificatePem());
		File.WriteAllText(Path.Combine(directory, "identity.key"), key.ExportPkcs8PrivateKeyPem());
		Wire.Save(Path.Combine(directory, "config.json"), new BridgeConfig(Guid.NewGuid().ToString("N"), name, port, listen_address));
		Console.WriteLine($"Created {name}. SHA-256 certificate fingerprint: {Pin(certificate)}");
	}

	// Pairing is intentionally manual for M1 and must follow fingerprint comparison on both PCs.
	public static void Pair(string directory, string peer_url, string peer_pin)
	{
		if (!Uri.TryCreate(peer_url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
			uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
			throw new ArgumentException("Peer URL must be an HTTPS origin without credentials, path, query, or fragment.");

		peer_pin = peer_pin.ToUpperInvariant();
		if (peer_pin.Length != 64 || !peer_pin.All(Uri.IsHexDigit))
			throw new ArgumentException("Use the complete 64-character SHA-256 certificate fingerprint.");

		var config_path = Path.Combine(directory, "config.json");
		var config = Wire.Read<BridgeConfig>(config_path);
		using var identity = Load(directory);
		if (peer_pin == Pin(identity))
			throw new ArgumentException("The peer must have its own identity; do not pair a device with its own key.");

		if (config.PeerPin is not null && (config.PeerPin != peer_pin || config.PeerUrl != uri.GetLeftPart(UriPartial.Authority)))
			throw new InvalidOperationException("This disposable identity is already paired. Use a fresh state directory for another peer.");

		Wire.Save(config_path, config with { PeerUrl = uri.GetLeftPart(UriPartial.Authority), PeerPin = peer_pin });
		Console.WriteLine("Peer pin saved. Restart the bridge to apply it.");
	}
}
