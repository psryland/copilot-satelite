using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace CopilotSatelite.Core;

// A relay this machine is allowed to use: where it is, and the token that the relay's operator issued to this machine.
//
// There is no built-in relay. Each user runs their own (see docs/relay-hosting.md) and gives each of their machines a
// token. The token travels in the request headers, so it is only ever sent over TLS; plain ws is accepted for a relay
// on this machine only, which is what tests use.
public sealed record RelayEndpoint
{
	public RelayEndpoint(Uri url, string token)
	{
		// Validate here, at the one place an endpoint is made, so nothing downstream can send a token in the clear.
		ArgumentNullException.ThrowIfNull(url);
		ArgumentNullException.ThrowIfNull(token);
		if (!url.IsAbsoluteUri)
			throw new ArgumentException("The relay address must be an absolute wss:// address.", nameof(url));

		var secure = url.Scheme == "wss" || (url.Scheme == "ws" && url.IsLoopback);
		if (!secure)
			throw new ArgumentException("The relay address must start with wss:// so its token is never sent unencrypted.", nameof(url));

		token = token.Trim();
		if (token.Length == 0 || token.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
			throw new ArgumentException("The relay token is empty or contains spaces.", nameof(token));

		// A trailing slash makes the pipe path resolve under the relay's address rather than replace its last segment.
		Url = url.AbsoluteUri.EndsWith('/') ? url : new Uri(url.AbsoluteUri + "/");
		Token = token;
	}

	public Uri Url { get; }
	public string Token { get; }

	// Never print the token, even in diagnostics.
	public override string ToString()
	{
		return Url.AbsoluteUri;
	}
}

// The relay refused this machine's token: it was never issued, was mistyped, or has been revoked.
public sealed class RelayRefusedException(Uri relay) : IOException($"The relay at {relay.Host} refused this machine's token. Ask the relay's owner for a new one, then enter it in Relay settings.");

// Opens a byte pipe to another machine through a Copilot Satelite relay.
//
// The relay joins the two connections that present the same key and copies bytes between them. It is not trusted
// with anything: the machines run the same pinned mutual TLS over the pipe that they run over a direct connection,
// so the relay carries only ciphertext and cannot pass itself off as either machine.
public static class RelayLink
{
	// The relay's notice that the other end has arrived. Everything after it is pipe data.
	public const string Joined = "joined";

	// Connects to the relay under a pipe key and returns the pipe once the other end has also connected. Waits for as
	// long as the relay holds a lone end; the caller decides whether to try again. Throws RelayRefusedException when
	// the relay does not accept the token.
	public static async Task<Stream> ConnectAsync(RelayEndpoint relay, string key, CancellationToken cancel)
	{
		ArgumentNullException.ThrowIfNull(relay);
		if (!Ids.IsHash(key))
			throw new ArgumentException("A relay pipe key is the lowercase hex of a SHA-256 hash.", nameof(key));

		// Connect under the key, presenting this machine's token. The key is in the path so the relay can refuse a
		// malformed one before upgrading. The response status is collected so a refused token can be told apart
		// from a relay that is simply unreachable.
		var socket = new ClientWebSocket();
		try
		{
			socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
			socket.Options.CollectHttpResponseDetails = true;
			socket.Options.SetRequestHeader("Authorization", $"Bearer {relay.Token}");
			try
			{
				await socket.ConnectAsync(new Uri(relay.Url, $"v1/pipe/{key}"), cancel).ConfigureAwait(false);
			}
			catch (WebSocketException) when (socket.HttpStatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
			{
				throw new RelayRefusedException(relay.Url);
			}

			// Wait for the joined notice. A close instead means the relay gave up waiting for the other end.
			var buffer = new byte[64];
			var received = await socket.ReceiveAsync(buffer, cancel).ConfigureAwait(false);
			if (received.MessageType != WebSocketMessageType.Text || !received.EndOfMessage || Encoding.ASCII.GetString(buffer, 0, received.Count) != Joined)
				throw new IOException("The relay closed the pipe before the other machine arrived.");

			return WebSocketStream.Create(socket, WebSocketMessageType.Binary, ownsWebSocket: true);
		}
		catch (Exception)
		{
			socket.Dispose();
			throw;
		}
	}
}

// The code one person reads off one screen and types into the other to pair two machines, directly or through a relay.
//
// The code only decides which two connections the relay joins. It does not authenticate either machine: the
// six-digit comparison that follows does that, and a machine in the middle, including the relay, produces numbers
// that do not match. A guessed code therefore lets a stranger start a pairing that the two people then refuse.
public static class PairingCode
{
	// No 0/O, 1/I/L or U, so a code read aloud or from a screen cannot be mistyped as another valid code.
	private const string Alphabet = "ABCDEFGHJKMNPQRSTVWXYZ23456789";
	private const int Length = 8;

	// A fresh random code, shown as two groups of four characters.
	public static string Create()
	{
		// Each character is chosen uniformly from the alphabet.
		var chars = new char[Length];
		for (var i = 0; i != Length; ++i)
			chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];

		return Format(new string(chars));
	}

	// Reads a code as a person typed it: case, spaces and dashes do not matter. Returns null if it is not a code.
	public static string? Parse(string? text)
	{
		// Keep only meaningful characters, then require exactly a code's worth from the alphabet.
		if (text is null)
			return null;

		var chars = text.Where(c => !char.IsWhiteSpace(c) && c != '-').Select(char.ToUpperInvariant).ToArray();
		if (chars.Length != Length || !chars.All(c => Alphabet.Contains(c, StringComparison.Ordinal)))
			return null;

		return Format(new string(chars));
	}

	// The relay pipe key for a code. Both machines compute it from the code alone.
	public static string PipeKey(string code)
	{
		// Hashing keeps the code itself off the relay's logs and gives the key the relay's fixed shape.
		var normalised = Parse(code) ?? throw new ArgumentException("Not a pairing code.", nameof(code));
		var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"copilot-satelite:pairing-code:{Protocol.Version}:{normalised}"));
		return Convert.ToHexStringLower(hash);
	}

	private static string Format(string chars)
	{
		// Two groups of four are easier to read and type than eight in a row.
		return $"{chars[..4]}-{chars[4..]}";
	}
}
