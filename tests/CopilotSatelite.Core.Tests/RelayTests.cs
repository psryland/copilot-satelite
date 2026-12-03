using System.Net.WebSockets;
using CopilotSatelite.Core;
using CopilotSatelite.Relay;

namespace CopilotSatelite.Core.Tests;

public class RelayTests
{
	private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

	// The relay's whole job: bytes written at one end arrive at the other, in both directions.
	[Fact]
	public async Task two_ends_with_the_same_key_carry_bytes_both_ways()
	{
		await using var relay = await LocalRelay.StartAsync();
		var key = Key("pipe");

		var connecting = RelayLink.ConnectAsync(relay.Endpoint, key, Cancel());
		await using var other = await RelayLink.ConnectAsync(relay.Endpoint, key, Cancel());
		await using var one = await connecting;

		await Exchange(one, other, "hello from one");
		await Exchange(other, one, "hello from other");
	}

	// A lone end is released when the relay stops waiting, so the client can report it and try again.
	[Fact]
	public async Task a_lone_end_is_released_when_the_wait_ends()
	{
		await using var relay = await LocalRelay.StartAsync(new RelayLimits { MaxWait = TimeSpan.FromMilliseconds(200) });

		await Assert.ThrowsAsync<IOException>(() => RelayLink.ConnectAsync(relay.Endpoint, Key("lonely"), Cancel()));
	}

	// One client cannot hold more connections than its share of the relay.
	[Fact]
	public async Task a_client_over_its_connection_limit_is_refused()
	{
		await using var relay = await LocalRelay.StartAsync(new RelayLimits { ConnectionsPerClient = 1 });
		using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Cancel());

		// Give the first end time to be accepted and start waiting before the second arrives.
		var holding = RelayLink.ConnectAsync(relay.Endpoint, Key("first"), cancel.Token);
		await Task.Delay(300);

		await Assert.ThrowsAsync<WebSocketException>(() => RelayLink.ConnectAsync(relay.Endpoint, Key("second"), Cancel()));

		cancel.Cancel();
		await Assert.ThrowsAnyAsync<Exception>(() => holding);
	}

	// A token the relay never granted, or has since revoked, cannot open a pipe. The granted client already waiting under
	// the same key is never joined to it: its lone wait simply runs out, so nothing reaches it.
	[Theory]
	[InlineData("never-granted")]
	[InlineData("revoked-token")]
	public async Task an_ungranted_token_cannot_reach_a_waiting_client(string token)
	{
		await using var relay = await LocalRelay.StartAsync(new RelayLimits { MaxWait = TimeSpan.FromSeconds(1) });
		var key = Key("pipe");

		var waiting = RelayLink.ConnectAsync(relay.Endpoint, key, Cancel());
		await Task.Delay(200);

		await Assert.ThrowsAsync<RelayRefusedException>(() => RelayLink.ConnectAsync(relay.As(token), key, Cancel()));
		await Assert.ThrowsAsync<IOException>(() => waiting);
	}

	// A relay that has not been told who may use it refuses everyone.
	[Fact]
	public async Task a_relay_with_no_clients_refuses_every_token()
	{
		await using var relay = await LocalRelay.StartAsync(tokens: new Dictionary<string, string>());

		await Assert.ThrowsAsync<RelayRefusedException>(() => RelayLink.ConnectAsync(relay.Endpoint, Key("pipe"), Cancel()));
	}

	// A request without a bearer token is refused before the relay looks at anything else, and only the health check is
	// open to it.
	[Theory]
	[InlineData(null)]
	[InlineData("Basic dGVzdDp0ZXN0")]
	[InlineData("Bearer ")]
	public async Task a_request_without_a_bearer_token_is_unauthorized(string? authorization)
	{
		await using var relay = await LocalRelay.StartAsync();
		using var http = new HttpClient { BaseAddress = new Uri(relay.Uri.AbsoluteUri.Replace("ws://", "http://", StringComparison.Ordinal)) };

		using var request = new HttpRequestMessage(HttpMethod.Get, $"v1/pipe/{Key("pipe")}");
		if (authorization is not null)
			request.Headers.TryAddWithoutValidation("Authorization", authorization);

		using var refused = await http.SendAsync(request, Cancel());
		using var health = await http.GetAsync("healthz", Cancel());

		Assert.Equal(System.Net.HttpStatusCode.Unauthorized, refused.StatusCode);
		Assert.Equal("Bearer", refused.Headers.WwwAuthenticate.Single().Scheme);
		Assert.Equal(System.Net.HttpStatusCode.OK, health.StatusCode);
	}

	// The relay's configuration holds only hashes, and a malformed entry stops it rather than locking a client out quietly.
	[Fact]
	public void the_client_list_matches_tokens_by_hash_and_rejects_malformed_entries()
	{
		var access = RelayAccess.FromJson($$"""{ "desktop": "{{RelayAccess.Hash("secret")}}" }""");

		Assert.Equal("desktop", access.Authenticate("Bearer secret"));
		Assert.Null(access.Authenticate("Bearer Secret"));
		Assert.Null(access.Authenticate("secret"));
		Assert.Throws<FormatException>(() => RelayAccess.FromJson("""{ "desktop": "not-a-hash" }"""));
	}

	// A token must never travel unencrypted, so only wss is accepted, except ws on the machine itself. The token is also
	// kept out of anything printed.
	[Theory]
	[InlineData("ws://relay.example.com/")]
	[InlineData("http://relay.example.com/")]
	[InlineData("https://relay.example.com/")]
	public void a_relay_address_that_would_expose_the_token_is_rejected(string url)
	{
		Assert.Throws<ArgumentException>(() => new RelayEndpoint(new Uri(url), "token"));
	}

	[Fact]
	public void a_relay_endpoint_never_prints_its_token()
	{
		var endpoint = new RelayEndpoint(new Uri("wss://relay.example.com/base"), "very-secret");

		Assert.Equal("wss://relay.example.com/base/", endpoint.ToString());
		Assert.DoesNotContain("very-secret", endpoint.ToString(), StringComparison.Ordinal);
	}

	// The saved relay comes back as it was saved, the token is not stored in the clear, and clearing it means no relay.
	[Fact]
	public void relay_settings_round_trip_with_the_token_protected()
	{
		var folder = Path.Combine(Path.GetTempPath(), $"satelite-relay-{Guid.NewGuid():N}");
		try
		{
			var store = new RelayStore(folder);
			store.Save(new RelayEndpoint(new Uri("wss://relay.example.com/"), "very-secret"));

			Assert.Equal(new RelayEndpoint(new Uri("wss://relay.example.com/"), "very-secret"), new RelayStore(folder).Load());
			Assert.DoesNotContain("very-secret", File.ReadAllText(store.Path), StringComparison.Ordinal);

			store.Save(null);
			Assert.Null(store.Load());
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	// A code is read the way a person types it, and both spellings of one code reach the same pipe.
	[Theory]
	[InlineData("abcd-efgh", "ABCD-EFGH")]
	[InlineData(" ABCD EFGH ", "ABCD-EFGH")]
	[InlineData("23456789", "2345-6789")]
	public void pairing_codes_are_read_as_typed(string typed, string expected)
	{
		Assert.Equal(expected, PairingCode.Parse(typed));
		Assert.Equal(PairingCode.PipeKey(expected), PairingCode.PipeKey(typed));
	}

	// Characters that look alike are not part of any code, so a misread one is caught rather than routed elsewhere.
	[Theory]
	[InlineData("ABCD-EFG0")]
	[InlineData("ABCD-EFGI")]
	[InlineData("ABCD-EFG")]
	[InlineData("ABCD-EFGHJ")]
	[InlineData("")]
	public void text_that_is_not_a_code_is_rejected(string typed)
	{
		Assert.Null(PairingCode.Parse(typed));
	}

	// Fresh codes are well formed and differ from each other.
	[Fact]
	public void created_codes_are_valid_and_distinct()
	{
		var codes = Enumerable.Range(0, 100).Select(_ => PairingCode.Create()).ToList();

		Assert.All(codes, code => Assert.Equal(code, PairingCode.Parse(code)));
		Assert.Equal(codes.Count, codes.Distinct().Count());
	}

	private static async Task Exchange(Stream from, Stream to, string text)
	{
		// Write one message and read exactly that many bytes at the other end.
		var sent = System.Text.Encoding.UTF8.GetBytes(text);
		await from.WriteAsync(sent, Cancel());
		await from.FlushAsync(Cancel());

		var received = new byte[sent.Length];
		await to.ReadExactlyAsync(received, Cancel());
		Assert.Equal(text, System.Text.Encoding.UTF8.GetString(received));
	}

	private static string Key(string name)
	{
		return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name)));
	}

	private static CancellationToken Cancel()
	{
		return new CancellationTokenSource(Patience).Token;
	}
}
