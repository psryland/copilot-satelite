using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

public class PairingLinkTests : IAsyncLifetime
{
	private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
	private LocalRelay m_relay = null!;

	public async Task InitializeAsync()
	{
		// Every pairing in these tests goes through a real relay, exactly as two PCs on different networks would.
		m_relay = await LocalRelay.StartAsync();
	}

	public async Task DisposeAsync()
	{
		// Stop the relay so no pipes outlive the test.
		await m_relay.DisposeAsync();
	}

	// Two machines that meet through the relay under one code must show their two people the same number.
	[Fact]
	public async Task two_machines_meeting_at_the_relay_show_the_same_code()
	{
		var (hosted, joined) = await Meet(Identity("desktop"), Identity("laptop"));
		using var _h = hosted;
		using var _j = joined;

		Assert.Equal(hosted.Code, joined.Code);
		Assert.Matches("^[0-9]{6}$", hosted.Code);
	}

	// The whole point of the ceremony: each machine records the other's real key, taken from the handshake, and
	// both derive the same relay key for their later links.
	[Fact]
	public async Task agreeing_records_the_key_each_machine_actually_presented()
	{
		var desktop = Identity("desktop");
		var laptop = Identity("laptop");
		var (hosted, joined) = await Meet(desktop, laptop);
		using var _h = hosted;
		using var _j = joined;

		var states = await Task.WhenAll(hosted.SettleAsync(true, Cancel()), joined.SettleAsync(true, Cancel()));

		Assert.Equal([EPairingState.Paired, EPairingState.Paired], states);
		Assert.Equal(laptop.Fingerprint, hosted.Result!.Fingerprint);
		Assert.Equal(desktop.Fingerprint, joined.Result!.Fingerprint);
		Assert.True(Ids.IsHash(hosted.Result.RelayKey));
		Assert.Equal(hosted.Result.RelayKey, joined.Result.RelayKey);
	}

	// One person saying no must leave neither machine with anything recorded.
	[Fact]
	public async Task one_person_saying_no_pairs_neither_machine()
	{
		var (hosted, joined) = await Meet(Identity("desktop"), Identity("laptop"));
		using var _h = hosted;
		using var _j = joined;

		var states = await Task.WhenAll(hosted.SettleAsync(true, Cancel()), joined.SettleAsync(false, Cancel()));

		Assert.Equal([EPairingState.Refused, EPairingState.Refused], states);
		Assert.Null(hosted.Result);
		Assert.Null(joined.Result);
	}

	// Pairing is the one moment an unknown certificate is accepted, so it must still require there to be one.
	// The refusal comes from the handshake rather than from anything this code checks afterwards, which is why
	// the assertion is that the hosting machine never reaches an attempt at all.
	[Fact]
	public async Task a_caller_that_presents_no_certificate_cannot_pair()
	{
		var code = PairingCode.Create();
		var hosting = PairingLink.HostAsync(Identity("laptop"), code, null, m_relay.Endpoint, null, Cancel());

		await using var pipe = await RelayLink.ConnectAsync(m_relay.Endpoint, PairingCode.PipeKey(code), Cancel());
		using var stream = new System.Net.Security.SslStream(pipe, leaveInnerStreamOpen: true, (_, _, _, _) => true);
		_ = stream.AuthenticateAsClientAsync("copilot-satelite", null, checkCertificateRevocation: false);

		await Assert.ThrowsAnyAsync<Exception>(() => hosting.WaitAsync(Patience));
		Assert.True(hosting.IsFaulted);
	}

	// A machine holding the same key cannot be told apart from this one, so there is nothing to confirm.
	[Fact]
	public async Task a_machine_holding_this_machines_own_key_is_refused()
	{
		var self = Identity("desktop");
		var (hosted, joined) = await Meet(self, self);
		using var _h = hosted;
		using var _j = joined;

		Assert.Equal(EPairingState.Refused, hosted.State);
		Assert.Equal(EPairingState.Refused, joined.State);
	}

	// Different codes must never be joined, or a mistyped code could pair with whoever happened to be waiting.
	[Fact]
	public async Task machines_using_different_codes_do_not_meet()
	{
		using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
		var hosting = PairingLink.HostAsync(Identity("desktop"), PairingCode.Create(), null, m_relay.Endpoint, null, cancel.Token);
		var joining = PairingLink.JoinAsync(Identity("laptop"), m_relay.Endpoint, PairingCode.Create(), cancel.Token);

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hosting);
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => joining);
	}

	// Machines on one network meet directly, with no relay at all, and still compare the same number.
	[Fact]
	public async Task two_machines_on_one_network_pair_directly()
	{
		using var listener = PairingListener.Start(0);
		var code = PairingCode.Create();

		var hosting = PairingLink.HostAsync(Identity("desktop"), code, listener, null, null, Cancel());
		using var joined = await PairingLink.JoinDirectAsync(Identity("laptop"), "localhost", listener.Port, code, Cancel());
		using var hosted = await hosting;

		Assert.Equal(hosted.Code, joined.Code);
	}

	// A connection that does not open with the code's key is dropped, and the machine that knows the code still gets in.
	[Fact]
	public async Task a_direct_caller_without_the_code_is_dropped()
	{
		using var listener = PairingListener.Start(0);
		var code = PairingCode.Create();
		var hosting = PairingLink.HostAsync(Identity("desktop"), code, listener, null, null, Cancel());

		// The stranger sends a different code's key; the listener closes it, so its read ends with nothing.
		using (var stranger = new System.Net.Sockets.TcpClient())
		{
			await stranger.ConnectAsync("localhost", listener.Port, Cancel());
			var stream = stranger.GetStream();
			await stream.WriteAsync(PairingListener.Preface(PairingCode.Create()), Cancel());
			Assert.Equal(0, await stream.ReadAsync(new byte[1], Cancel()));
		}

		using var joined = await PairingLink.JoinDirectAsync(Identity("laptop"), "localhost", listener.Port, code, Cancel());
		using var hosted = await hosting;
		Assert.Equal(hosted.Code, joined.Code);
	}

	// A machine whose relay token is refused is told why, and with no other way in the wait ends rather than retrying forever.
	[Fact]
	public async Task a_refused_relay_token_is_reported_and_ends_the_wait()
	{
		var problems = new List<Exception>();
		var hosting = PairingLink.HostAsync(Identity("desktop"), PairingCode.Create(), null, m_relay.As("not-granted"), problems.Add, Cancel());

		await Assert.ThrowsAsync<RelayRefusedException>(() => hosting);
		Assert.IsType<RelayRefusedException>(Assert.Single(problems));
	}

	// Hosts under a fresh code and joins with it, as the two Add a PC windows do.
	private async Task<(PairingAttempt hosted, PairingAttempt joined)> Meet(MachineIdentity host, MachineIdentity joiner)
	{
		// Both ends start together because each waits at the relay for the other.
		var code = PairingCode.Create();
		var hosting = PairingLink.HostAsync(host, code, null, m_relay.Endpoint, null, Cancel());
		var joining = PairingLink.JoinAsync(joiner, m_relay.Endpoint, code, Cancel());
		return (await hosting, await joining);
	}

	private static MachineIdentity Identity(string name)
	{
		return new MachineIdentity(Ids.New(), name, DeviceIdentity.Create(Ids.New()));
	}

	private static CancellationToken Cancel()
	{
		return new CancellationTokenSource(Patience).Token;
	}
}
