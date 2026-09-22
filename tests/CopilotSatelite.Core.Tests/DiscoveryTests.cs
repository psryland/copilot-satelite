using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

public class DiscoveryTests
{
	[Fact]
	public void a_machine_is_offered_once_it_announces_itself()
	{
		var discovery = new Discovery(Self("aa"), new FakeChannel());
		var seen = new List<Beacon>();
		discovery.Seen += seen.Add;

		discovery.Accept(Datagram(Self("bb")));

		Assert.Equal("bb".PadRight(32, '0'), Assert.Single(discovery.Visible).DeviceId);
		Assert.Single(seen);
	}

	[Fact]
	public void a_machine_repeating_itself_is_offered_once()
	{
		var discovery = new Discovery(Self("aa"), new FakeChannel());
		var seen = new List<Beacon>();
		discovery.Seen += seen.Add;

		discovery.Accept(Datagram(Self("bb")));
		discovery.Accept(Datagram(Self("bb")));

		Assert.Single(discovery.Visible);
		Assert.Single(seen);
	}

	[Fact]
	public void a_machine_that_has_been_renamed_is_announced_again()
	{
		var discovery = new Discovery(Self("aa"), new FakeChannel());
		var seen = new List<Beacon>();
		discovery.Seen += seen.Add;

		discovery.Accept(Datagram(Self("bb") with { DisplayName = "Study" }));
		discovery.Accept(Datagram(Self("bb") with { DisplayName = "Loft" }));

		Assert.Equal("Loft", Assert.Single(discovery.Visible).DisplayName);
		Assert.Equal(2, seen.Count);
	}

	// Multicast is delivered back to the sender, so without this a user would be offered their own machine and
	// could pair it with itself.
	[Fact]
	public void this_machine_is_not_offered_to_itself()
	{
		var discovery = new Discovery(Self("aa"), new FakeChannel());

		discovery.Accept(Datagram(Self("aa")));

		Assert.Empty(discovery.Visible);
	}

	[Fact]
	public void a_machine_that_has_stopped_announcing_is_no_longer_offered()
	{
		var clock = new MovableClock(DateTimeOffset.UnixEpoch);
		var discovery = new Discovery(Self("aa"), new FakeChannel(), clock);
		discovery.Accept(Datagram(Self("bb")));

		clock.Advance(Discovery.Lifetime + TimeSpan.FromSeconds(1));

		Assert.Empty(discovery.Visible);
	}

	[Fact]
	public void a_machine_still_announcing_stays_offered()
	{
		var clock = new MovableClock(DateTimeOffset.UnixEpoch);
		var discovery = new Discovery(Self("aa"), new FakeChannel(), clock);
		discovery.Accept(Datagram(Self("bb")));

		clock.Advance(Discovery.Lifetime - TimeSpan.FromSeconds(1));
		discovery.Accept(Datagram(Self("bb")));
		clock.Advance(Discovery.Lifetime - TimeSpan.FromSeconds(1));

		Assert.Single(discovery.Visible);
	}

	// Anything on the network can send to a multicast group. Unrelated traffic must not be able to stop the user
	// adding a machine.
	[Theory]
	[InlineData("not json at all")]
	[InlineData("{}")]
	[InlineData("[1,2,3]")]
	public void traffic_that_is_not_an_announcement_is_ignored(string text)
	{
		var discovery = new Discovery(Self("aa"), new FakeChannel());

		discovery.Accept(Encoding.UTF8.GetBytes(text));
		discovery.Accept(Datagram(Self("bb")));

		Assert.Single(discovery.Visible);
	}

	[Fact]
	public void a_machine_speaking_a_different_protocol_is_not_offered()
	{
		var discovery = new Discovery(Self("aa"), new FakeChannel());

		discovery.Accept(Datagram(Self("bb") with { Version = Protocol.Version + 1 }));

		Assert.Empty(discovery.Visible);
	}

	[Theory]
	[InlineData("short-id")]
	[InlineData("")]
	public void a_machine_without_a_usable_identity_is_not_offered(string device_id)
	{
		var discovery = new Discovery(Self("aa"), new FakeChannel());

		discovery.Accept(Datagram(Self("bb") with { DeviceId = device_id }));

		Assert.Empty(discovery.Visible);
	}

	// The fingerprint is the whole point of the announcement: it is what the ceremony asks both humans to confirm.
	// One that is not even the right shape could not be compared, so the machine is not offered at all.
	[Fact]
	public void a_machine_without_a_usable_fingerprint_is_not_offered()
	{
		var discovery = new Discovery(Self("aa"), new FakeChannel());

		discovery.Accept(Datagram(Self("bb") with { Fingerprint = "nonsense" }));

		Assert.Empty(discovery.Visible);
	}

	[Theory]
	[InlineData(0)]
	[InlineData(-1)]
	[InlineData(70000)]
	public void a_machine_that_cannot_be_dialled_is_not_offered(int port)
	{
		var discovery = new Discovery(Self("aa"), new FakeChannel());

		discovery.Accept(Datagram(Self("bb") with { Port = port }));

		Assert.Empty(discovery.Visible);
	}

	[Fact]
	public async Task announcing_repeats_so_a_dialog_opened_later_still_hears_it()
	{
		var channel = new FakeChannel();
		var discovery = new Discovery(Self("aa"), channel);
		using var cancel = new CancellationTokenSource();

		var announcing = discovery.AnnounceAsync(cancel.Token);
		var first = await channel.Sent.Reader.ReadAsync();
		var second = await channel.Sent.Reader.ReadAsync();
		cancel.Cancel();
		await announcing;

		Assert.Equal(Datagram(Self("aa")), first);
		Assert.Equal(Datagram(Self("aa")), second);
	}

	// Nothing may be announced unless the user has opened the add-a-machine flow, because a laptop joins
	// networks its owner does not control.
	[Fact]
	public void nothing_is_announced_until_discovery_is_running()
	{
		var channel = new FakeChannel();
		_ = new Discovery(Self("aa"), channel);

		Assert.Equal(0, channel.Sent.Reader.Count);
	}

	[Fact]
	public async Task listening_stops_when_the_dialog_closes()
	{
		var channel = new FakeChannel();
		var discovery = new Discovery(Self("aa"), channel);
		using var cancel = new CancellationTokenSource();

		var listening = discovery.ListenAsync(cancel.Token);
		await channel.Deliver(Datagram(Self("bb")));
		cancel.Cancel();
		await listening;

		Assert.Single(discovery.Visible);
	}

	private static Beacon Self(string prefix)
	{
		return new Beacon
		{
			Version = Protocol.Version,
			DeviceId = prefix.PadRight(32, '0'),
			DisplayName = $"machine-{prefix}",
			HostName = $"{prefix}.local",
			Port = 47611,
			Fingerprint = prefix.PadRight(64, 'f'),
		};
	}

	private static byte[] Datagram(Beacon beacon)
	{
		return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(beacon, Protocol.Json));
	}
}

// A network that never drops anything and can be inspected.
internal sealed class FakeChannel : IBeaconChannel
{
	public Channel<byte[]> Sent { get; } = Channel.CreateUnbounded<byte[]>();

	private readonly Channel<byte[]> m_inbound = Channel.CreateUnbounded<byte[]>();

	public async ValueTask SendAsync(byte[] datagram, CancellationToken cancel)
	{
		await Sent.Writer.WriteAsync(datagram, cancel);
	}

	public async ValueTask<byte[]> ReceiveAsync(CancellationToken cancel)
	{
		return await m_inbound.Reader.ReadAsync(cancel);
	}

	// Puts a datagram on the wire and waits for it to be taken, so a test can act on the result.
	public async Task Deliver(byte[] datagram)
	{
		await m_inbound.Writer.WriteAsync(datagram);
		while (m_inbound.Reader.Count != 0)
			await Task.Delay(1);

		await Task.Delay(10);
	}

	public void Dispose()
	{
	}
}

// A clock a test can move forward.
internal sealed class MovableClock(DateTimeOffset now) : TimeProvider
{
	private DateTimeOffset m_now = now;

	public override DateTimeOffset GetUtcNow()
	{
		return m_now;
	}

	public void Advance(TimeSpan span)
	{
		m_now += span;
	}
}
