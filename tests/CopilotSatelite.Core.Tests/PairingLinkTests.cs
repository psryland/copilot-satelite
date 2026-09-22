using System.Net;
using System.Net.Sockets;
using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

public class PairingLinkTests
{
	private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

	// Two machines that call each other over a real TLS connection must show their two people the same number.
	[Fact]
	public async Task two_machines_calling_over_tls_show_the_same_code()
	{
		using var listener = Listening(out var port);
		var desktop = Identity("desktop");
		var laptop = Identity("laptop");

		var answering = PairingLink.AnswerAsync(listener, laptop, Cancel());
		using var dialled = await PairingLink.DialAsync(desktop, "127.0.0.1", port, Cancel());
		using var answered = await answering;

		Assert.Equal(dialled.Code, answered.Code);
		Assert.Matches("^[0-9]{6}$", dialled.Code);
	}

	// The whole point of the ceremony: each machine records the other's real key, taken from the handshake.
	[Fact]
	public async Task agreeing_records_the_key_each_machine_actually_presented()
	{
		using var listener = Listening(out var port);
		var desktop = Identity("desktop");
		var laptop = Identity("laptop");

		var answering = PairingLink.AnswerAsync(listener, laptop, Cancel());
		using var dialled = await PairingLink.DialAsync(desktop, "127.0.0.1", port, Cancel());
		using var answered = await answering;

		var states = await Task.WhenAll(dialled.SettleAsync(true, Cancel()), answered.SettleAsync(true, Cancel()));

		Assert.Equal([EPairingState.Paired, EPairingState.Paired], states);
		Assert.Equal(laptop.Fingerprint, dialled.Result!.Fingerprint);
		Assert.Equal(desktop.Fingerprint, answered.Result!.Fingerprint);
	}

	// One person saying no must leave neither machine with anything recorded.
	[Fact]
	public async Task one_person_saying_no_pairs_neither_machine()
	{
		using var listener = Listening(out var port);
		var answering = PairingLink.AnswerAsync(listener, Identity("laptop"), Cancel());
		using var dialled = await PairingLink.DialAsync(Identity("desktop"), "127.0.0.1", port, Cancel());
		using var answered = await answering;

		var states = await Task.WhenAll(dialled.SettleAsync(true, Cancel()), answered.SettleAsync(false, Cancel()));

		Assert.Equal([EPairingState.Refused, EPairingState.Refused], states);
		Assert.Null(dialled.Result);
		Assert.Null(answered.Result);
	}

	// Pairing is the one moment an unknown certificate is accepted, so it must still require there to be one.
	// The refusal comes from the handshake rather than from anything this code checks afterwards, which is why
	// the assertion is that the answering machine never reaches an attempt at all.
	[Fact]
	public async Task a_caller_that_presents_no_certificate_cannot_pair()
	{
		using var listener = Listening(out var port);
		var answering = PairingLink.AnswerAsync(listener, Identity("laptop"), Cancel());

		using var anonymous = new TcpClient();
		await anonymous.ConnectAsync(IPAddress.Loopback, port, Cancel());
		using var stream = new System.Net.Security.SslStream(anonymous.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
		_ = stream.AuthenticateAsClientAsync("127.0.0.1", null, checkCertificateRevocation: false);

		await Assert.ThrowsAnyAsync<Exception>(() => answering.WaitAsync(Patience));
		Assert.True(answering.IsFaulted);
	}

	// A machine holding the same key cannot be told apart from this one, so there is nothing to confirm.
	[Fact]
	public async Task a_machine_holding_this_machines_own_key_is_refused()
	{
		using var listener = Listening(out var port);
		var self = Identity("desktop");

		var answering = PairingLink.AnswerAsync(listener, self, Cancel());
		using var dialled = await PairingLink.DialAsync(self, "127.0.0.1", port, Cancel());
		using var answered = await answering;

		Assert.Equal(EPairingState.Refused, dialled.State);
		Assert.Equal(EPairingState.Refused, answered.State);
	}

	private static TcpListener Listening(out int port)
	{
		var listener = new TcpListener(IPAddress.Loopback, 0);
		listener.Start();
		port = ((IPEndPoint)listener.LocalEndpoint).Port;
		return listener;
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
