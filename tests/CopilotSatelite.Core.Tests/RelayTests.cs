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

		var connecting = RelayLink.ConnectAsync(relay.Uri, key, Cancel());
		await using var other = await RelayLink.ConnectAsync(relay.Uri, key, Cancel());
		await using var one = await connecting;

		await Exchange(one, other, "hello from one");
		await Exchange(other, one, "hello from other");
	}

	// A lone end is released when the relay stops waiting, so the client can report it and try again.
	[Fact]
	public async Task a_lone_end_is_released_when_the_wait_ends()
	{
		await using var relay = await LocalRelay.StartAsync(new RelayLimits { MaxWait = TimeSpan.FromMilliseconds(200) });

		await Assert.ThrowsAsync<IOException>(() => RelayLink.ConnectAsync(relay.Uri, Key("lonely"), Cancel()));
	}

	// One address cannot hold more connections than its share of the relay.
	[Fact]
	public async Task an_address_over_its_connection_limit_is_refused()
	{
		await using var relay = await LocalRelay.StartAsync(new RelayLimits { ConnectionsPerAddress = 1 });
		using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Cancel());

		// Give the first end time to be accepted and start waiting before the second arrives.
		var holding = RelayLink.ConnectAsync(relay.Uri, Key("first"), cancel.Token);
		await Task.Delay(300);

		await Assert.ThrowsAsync<WebSocketException>(() => RelayLink.ConnectAsync(relay.Uri, Key("second"), Cancel()));

		cancel.Cancel();
		await Assert.ThrowsAnyAsync<Exception>(() => holding);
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
