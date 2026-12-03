using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CopilotSatelite.Relay;

// The clients allowed to use this relay. Each client holds a bearer token; the relay keeps only the SHA-256 hash of
// each token, keyed by a name the operator chose, so the configuration cannot be used to connect.
//
// An empty list refuses everyone. A relay that has not been told who may use it is closed, never open.
public sealed class RelayAccess
{
	// The environment variable holding the client list as a JSON object of name to lowercase hex SHA-256 hash.
	public const string Variable = "RELAY_CLIENTS";

	private readonly (string name, byte[] hash)[] m_clients;

	public RelayAccess(IReadOnlyDictionary<string, string> hashes)
	{
		// Every entry must be a well-formed hash, so a typo in the configuration stops the relay rather than
		// silently locking a client out or, worse, matching something unintended.
		ArgumentNullException.ThrowIfNull(hashes);
		m_clients = [.. hashes.Select(pair => (pair.Key, Parse(pair.Key, pair.Value)))];
	}

	// The number of clients that may connect.
	public int Count => m_clients.Length;

	// Reads the client list from the relay's configuration. A missing variable is an empty list, which refuses
	// everyone; a malformed one is an error so the relay does not start in a state the operator did not intend.
	public static RelayAccess FromEnvironment()
	{
		// The value is JSON so names and hashes need no escaping rules of their own.
		var json = Environment.GetEnvironmentVariable(Variable);
		if (string.IsNullOrWhiteSpace(json))
			return new RelayAccess(new Dictionary<string, string>());

		return FromJson(json);
	}

	// Parses a client list in the same JSON shape as the environment variable.
	public static RelayAccess FromJson(string json)
	{
		// Anything other than an object of strings is rejected outright.
		var hashes = JsonSerializer.Deserialize<Dictionary<string, string>>(json)
			?? throw new FormatException($"{Variable} must be a JSON object of client name to token hash.");

		return new RelayAccess(hashes);
	}

	// The hash the relay stores for a token: lowercase hex SHA-256 of the token's UTF-8 bytes.
	public static string Hash(string token)
	{
		ArgumentException.ThrowIfNullOrEmpty(token);
		return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
	}

	// Returns the name of the client that holds this Authorization header value, or null when it holds none.
	public string? Authenticate(string? authorization)
	{
		// Only the bearer scheme is accepted, and the token is never compared directly: its hash is compared with
		// every stored hash in constant time, so the response time does not reveal how close a guess was.
		const string scheme = "Bearer ";
		if (authorization is null || !authorization.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
			return null;

		var token = authorization[scheme.Length..].Trim();
		if (token.Length == 0)
			return null;

		// Every entry is checked even after a match so the time taken does not depend on which client matched.
		var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
		string? found = null;
		foreach (var (name, stored) in m_clients)
		{
			if (CryptographicOperations.FixedTimeEquals(hash, stored))
				found = name;
		}

		return found;
	}

	private static byte[] Parse(string name, string hash)
	{
		// A stored hash is exactly 32 bytes written as 64 hex digits.
		if (string.IsNullOrWhiteSpace(name))
			throw new FormatException($"{Variable} contains a client with an empty name.");

		if (hash is not { Length: 64 } || !hash.All(char.IsAsciiHexDigit))
			throw new FormatException($"{Variable} entry '{name}' is not a 64-digit hex SHA-256 hash.");

		return Convert.FromHexString(hash);
	}
}
