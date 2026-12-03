using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CopilotSatelite.Core;

// Keeps the relay this machine uses, and its token, in the machine's settings folder.
//
// The token is a credential: anyone holding it can use, and add to the cost of, the relay it was issued for. It is
// therefore encrypted with Windows data protection for the current user, so the file is useless when copied to another
// account or machine. The address is stored in the clear so it can be read without decrypting anything.
public sealed class RelayStore(string folder)
{
	private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("copilot-satelite:relay-token");

	public string Path => System.IO.Path.Combine(folder, "relay.json");

	private sealed record Stored(string Url, string ProtectedToken);

	// The configured relay, or null when none is set. A file that cannot be read is an error rather than "no relay",
	// so a damaged setting is reported instead of quietly turning relaying off.
	public RelayEndpoint? Load()
	{
		// No file is the normal state for a machine that only uses direct links.
		if (!File.Exists(Path))
			return null;

		try
		{
			var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(Path), Protocol.Json)
				?? throw new FormatException("The relay settings are empty.");

			var token = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored.ProtectedToken), Purpose, DataProtectionScope.CurrentUser));
			return new RelayEndpoint(new Uri(stored.Url), token);
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or FormatException or CryptographicException or ArgumentException)
		{
			throw new MachineStoreException($"The relay settings in {Path} could not be read. Enter them again in Relay settings.", error);
		}
	}

	// Saves the relay to use, or removes the setting when relay is null.
	public void Save(RelayEndpoint? relay)
	{
		try
		{
			// Removing the file is how "no relay" is recorded, so there is nothing to decrypt or get wrong.
			if (relay is null)
			{
				File.Delete(Path);
				return;
			}

			// Write to a temporary file first so a failure part way leaves the previous setting intact.
			Directory.CreateDirectory(folder);
			var protected_token = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(relay.Token), Purpose, DataProtectionScope.CurrentUser));
			var temp = Path + ".tmp";
			File.WriteAllText(temp, JsonSerializer.Serialize(new Stored(relay.Url.AbsoluteUri, protected_token), Protocol.Json));
			File.Move(temp, Path, overwrite: true);
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
		{
			throw new MachineStoreException($"The relay settings could not be saved to {Path}.", error);
		}
	}
}
