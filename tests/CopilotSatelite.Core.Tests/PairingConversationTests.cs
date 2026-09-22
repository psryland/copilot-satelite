using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

public class PairingConversationTests
{
	private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

	// The ordinary case: two machines introduce themselves and two people see the same number.
	[Fact]
	public async Task both_machines_reach_the_same_code()
	{
		await using var wire = await Wire.ConnectAsync();
		var desktop = Conversation(wire.Left, "desktop");
		var laptop = Conversation(wire.Right, "laptop");

		await Task.WhenAll(
			desktop.IntroduceAsync(Fingerprint("laptop"), Cancel()),
			laptop.IntroduceAsync(Fingerprint("desktop"), Cancel()));

		Assert.Equal(desktop.Code(), laptop.Code());
	}

	[Fact]
	public async Task two_people_agreeing_pairs_both_machines()
	{
		await using var wire = await Wire.ConnectAsync();
		var desktop = Conversation(wire.Left, "desktop");
		var laptop = Conversation(wire.Right, "laptop");
		await Introduce(desktop, laptop);

		var states = await Task.WhenAll(desktop.SettleAsync(true, Cancel()), laptop.SettleAsync(true, Cancel()));

		Assert.Equal([EPairingState.Paired, EPairingState.Paired], states);
		Assert.Equal("laptop", desktop.Ceremony.Result!.DisplayName);
		Assert.Equal("desktop", laptop.Ceremony.Result!.DisplayName);
	}

	// The machine that is recorded must be the one holding the key that was seen, not the one named in a message.
	[Fact]
	public async Task the_machine_recorded_is_the_one_whose_key_was_seen()
	{
		await using var wire = await Wire.ConnectAsync();
		var desktop = Conversation(wire.Left, "desktop");

		// The far end holds the laptop's key but announces itself as something else entirely.
		var laptop = Conversation(wire.Right, "not-the-laptop", Fingerprint("laptop"));
		await Introduce(desktop, laptop);

		await Task.WhenAll(desktop.SettleAsync(true, Cancel()), laptop.SettleAsync(true, Cancel()));

		Assert.Equal(Fingerprint("laptop"), desktop.Ceremony.Result!.Fingerprint);
	}

	// A refusal is sent so the other person sees they were declined, rather than watching a connection fail and
	// wondering whether to try again.
	[Fact]
	public async Task saying_no_is_told_to_the_other_machine()
	{
		await using var wire = await Wire.ConnectAsync();
		var desktop = Conversation(wire.Left, "desktop");
		var laptop = Conversation(wire.Right, "laptop");
		await Introduce(desktop, laptop);

		var states = await Task.WhenAll(desktop.SettleAsync(false, Cancel()), laptop.SettleAsync(true, Cancel()));

		Assert.Equal([EPairingState.Refused, EPairingState.Refused], states);
		Assert.Null(laptop.Ceremony.Result);
	}

	// Refusing settles the attempt alone, so a machine that says no must not sit waiting for an answer that the
	// other end has no reason to send.
	[Fact]
	public async Task refusing_does_not_wait_for_the_other_machine()
	{
		await using var wire = await Wire.ConnectAsync();
		var desktop = Conversation(wire.Left, "desktop");
		var laptop = Conversation(wire.Right, "laptop");
		await Introduce(desktop, laptop);

		// The other end never answers, standing in for a user who closed the window.
		var state = await desktop.SettleAsync(false, Cancel()).WaitAsync(Patience);

		Assert.Equal(EPairingState.Refused, state);
	}

	[Fact]
	public async Task a_machine_that_hangs_up_part_way_pairs_with_nobody()
	{
		await using var wire = await Wire.ConnectAsync();
		var desktop = Conversation(wire.Left, "desktop");
		wire.Right.Dispose();

		await Assert.ThrowsAsync<PairingException>(() => desktop.IntroduceAsync(Fingerprint("laptop"), Cancel()));

		Assert.Null(desktop.Ceremony.Result);
		Assert.NotEqual(EPairingState.Paired, desktop.Ceremony.State);
	}

	// Anything at all may be listening on a port. Whatever answers, it is not a machine being paired with.
	[Fact]
	public async Task something_that_is_not_this_program_is_refused()
	{
		await using var wire = await Wire.ConnectAsync();
		var desktop = Conversation(wire.Left, "desktop");
		await wire.Right.WriteAsync(Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\n"), Cancel());
		await wire.Right.FlushAsync(Cancel());

		await Assert.ThrowsAsync<PairingException>(() => desktop.IntroduceAsync(Fingerprint("laptop"), Cancel()));
	}

	// A peer that never sends a newline would otherwise hold this machine open while its buffer grew without end.
	[Fact]
	public async Task a_machine_that_never_stops_talking_is_cut_off()
	{
		await using var wire = await Wire.ConnectAsync();
		var desktop = Conversation(wire.Left, "desktop");
		var flood = Task.Run(async () =>
		{
			var block = new byte[8192];
			Array.Fill(block, (byte)'x');
			try
			{
				for (var i = 0; i != 64; ++i)
					await wire.Right.WriteAsync(block, Cancel());
			}
			catch (Exception)
			{
				// The point of the test is that this end stops reading.
			}
		});

		await Assert.ThrowsAsync<PairingException>(() => desktop.IntroduceAsync(Fingerprint("laptop"), Cancel()).WaitAsync(Patience));
		await flood.WaitAsync(Patience);
	}

	// Two machines that cannot be told apart have nothing for the code to distinguish.
	[Fact]
	public async Task a_machine_cannot_pair_with_something_holding_its_own_key()
	{
		await using var wire = await Wire.ConnectAsync();
		var desktop = Conversation(wire.Left, "desktop");
		var twin = Conversation(wire.Right, "twin");

		var states = await Task.WhenAll(
			desktop.IntroduceAsync(Fingerprint("desktop"), Cancel()),
			twin.IntroduceAsync(Fingerprint("twin"), Cancel()));

		Assert.Equal([EPairingState.Refused, EPairingState.Refused], states);
	}

	private static async Task Introduce(PairingConversation left, PairingConversation right)
	{
		await Task.WhenAll(
			left.IntroduceAsync(Fingerprint("laptop"), Cancel()),
			right.IntroduceAsync(Fingerprint("desktop"), Cancel()));
	}

	private static CancellationToken Cancel()
	{
		return new CancellationTokenSource(Patience).Token;
	}

	private static PairingConversation Conversation(Stream stream, string name)
	{
		return Conversation(stream, name, Fingerprint(name));
	}

	private static PairingConversation Conversation(Stream stream, string name, string fingerprint)
	{
		return new PairingConversation(stream, new PairingCeremony(Ids.New(), name, fingerprint));
	}

	private static string Fingerprint(string name)
	{
		return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
	}

	// A real pair of connected streams over loopback, so the conversation is exercised with the blocking and
	// buffering a socket actually has.
	private sealed class Wire : IAsyncDisposable
	{
		private TcpListener? m_listener;
		private TcpClient? m_dialler;
		private TcpClient? m_answerer;

		public required Stream Left { get; init; }
		public required Stream Right { get; init; }

		public static async Task<Wire> ConnectAsync()
		{
			var listener = new TcpListener(IPAddress.Loopback, 0);
			listener.Start();

			var dialler = new TcpClient();
			var dialling = dialler.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
			var answerer = await listener.AcceptTcpClientAsync().WaitAsync(Patience);
			await dialling.WaitAsync(Patience);

			return new Wire
			{
				Left = dialler.GetStream(),
				Right = answerer.GetStream(),
				m_listener = listener,
				m_dialler = dialler,
				m_answerer = answerer,
			};
		}

		public ValueTask DisposeAsync()
		{
			m_dialler?.Dispose();
			m_answerer?.Dispose();
			m_listener?.Stop();
			m_listener?.Dispose();
			return ValueTask.CompletedTask;
		}
	}
}

internal static class ConversationExtensions
{
	public static string Code(this PairingConversation conversation)
	{
		return conversation.Ceremony.Code;
	}
}
