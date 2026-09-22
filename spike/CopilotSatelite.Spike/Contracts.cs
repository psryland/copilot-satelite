using System.Text.Json;
using System.Text.Json.Serialization;

namespace copilot_satelite.spike;

// The spike uses one explicitly activated session per bridge and one pinned peer.
public sealed record BridgeConfig(string DeviceId, string Name, int Port, string ListenAddress, string? PeerUrl = null, string? PeerPin = null);

// A fresh extension process must be explicitly activated before it may receive work.
public sealed record Registration(string SessionId, string InstanceId);

// Session generations fence messages away from replaced or reloaded extensions.
public sealed record Envelope(string Id, string Kind, Registration Source, Registration Target, string? RelatedId, JsonElement Payload);

// Claims are durable before SDK submission, so a lost acknowledgement never causes an automatic resubmission.
public sealed record Delivery(Envelope Message, string State, string? SdkMessageId = null, string? Detail = null);

// Transport acknowledgement records durable peer receipt, not execution.
public sealed record Outgoing(Envelope Message, bool Accepted = false, string? Error = null);

// Only metadata is returned by status; task and approval payloads stay in the protected journal.
public sealed record BridgeStatus(string DeviceId, Registration? Registration, bool Online, DateTimeOffset? LastSeen, object[] Inbox, object[] Outbox);

// The small atomic snapshot is a spike journal, not the proposed production database.
public sealed class Journal
{
	public Registration? Registration { get; set; }
	public List<Delivery> Inbox { get; set; } = [];
	public List<Outgoing> Outbox { get; set; } = [];
}

// Local request identities come from the extension-owned MCP client, not model arguments.
public sealed record LocalRequest(Registration Registration, Registration Target, string Id, string Kind, string? RelatedId, JsonElement Payload);
public sealed record Completion(Registration Registration, string Id, string State, string? SdkMessageId = null, string? Detail = null);

// Shared JSON settings keep the wire format independent of C# naming conventions.
public static class Wire
{
	public static JsonSerializerOptions Options { get; } = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
		UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
		WriteIndented = true,
	};

	public static T Read<T>(string path)
	{
		return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? throw new InvalidDataException($"Empty JSON in {path}.");
	}

	// Flush before atomic replacement so the old or new snapshot survives a process crash.
	public static void Save<T>(string path, T value)
	{
		var temp_path = path + ".tmp";
		using (var stream = new FileStream(temp_path, FileMode.Create, FileAccess.Write, FileShare.None))
		{
			JsonSerializer.Serialize(stream, value, Options);
			stream.Flush(flushToDisk: true);
		}
		File.Move(temp_path, path, overwrite: true);
	}
}
