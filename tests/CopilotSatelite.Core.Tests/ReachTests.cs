using System.Net;
using System.Net.Sockets;
using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

public class ReachTests
{
	[Fact]
	public async Task a_machine_that_answers_is_connected_to_straight_away()
	{
		var network = new FakeNetwork();
		network.Answers("desktop.local", "192.168.1.10");
		var reach = new PeerReach(network, NoWait);

		var stream = await reach.ConnectAsync(Address(), CancellationToken.None);

		Assert.NotNull(stream);
		Assert.Equal(0, reach.Attempts);
		Assert.Equal(new[] { "192.168.1.10:47611" }, network.Dialled);
	}

	// The whole reason a name is recorded instead of an address: the address is expected to change.
	[Fact]
	public async Task the_name_is_resolved_again_on_every_attempt()
	{
		var network = new FakeNetwork();
		network.Answers("desktop.local", "192.168.1.10");
		network.RefuseNext(2);
		var reach = new PeerReach(network, NoWait);

		await reach.ConnectAsync(Address(), CancellationToken.None);

		Assert.Equal(3, network.Resolutions);
	}

	[Fact]
	public async Task a_machine_that_moved_is_reached_at_its_new_address()
	{
		var network = new FakeNetwork();
		network.Answers("desktop.local", "192.168.1.10");
		network.RefuseNext(1);
		network.AnswersAfterRefusal("desktop.local", "192.168.1.99");
		var reach = new PeerReach(network, NoWait);

		await reach.ConnectAsync(Address(), CancellationToken.None);

		Assert.Equal("192.168.1.99:47611", network.Dialled.Last());
	}

	// A laptop that is shut, asleep, or on another network is the normal state of affairs, not a failure to
	// report. Giving up would mean the machine never reconnects without the user noticing and intervening.
	[Fact]
	public async Task a_machine_that_is_not_there_yet_is_waited_for()
	{
		var network = new FakeNetwork();
		network.Answers("desktop.local", "192.168.1.10");
		network.RefuseNext(7);
		var reach = new PeerReach(network, NoWait);

		var stream = await reach.ConnectAsync(Address(), CancellationToken.None);

		Assert.NotNull(stream);
	}

	[Fact]
	public async Task a_name_that_does_not_resolve_is_waited_for_too()
	{
		var network = new FakeNetwork();
		network.ResolvesToNothingFor(3);
		network.Answers("desktop.local", "192.168.1.10");
		var reach = new PeerReach(network, NoWait);

		var stream = await reach.ConnectAsync(Address(), CancellationToken.None);

		Assert.NotNull(stream);
		Assert.Equal(4, network.Resolutions);
	}

	// Something answered and proved it holds a different key. Waiting it out would mean connecting to a
	// stranger over and over, so this stops rather than being treated as a flaky network.
	[Fact]
	public async Task a_machine_that_is_not_the_paired_one_is_not_retried()
	{
		var network = new FakeNetwork();
		network.Answers("desktop.local", "192.168.1.10");
		network.RejectsIdentity();
		var reach = new PeerReach(network, NoWait);
		var abandon = network.GiveUpAfter(20);

		await Assert.ThrowsAsync<PeerRejectedException>(() => reach.ConnectAsync(Address(), abandon));

		Assert.Single(network.Dialled);
	}

	[Fact]
	public async Task every_address_a_machine_answers_on_is_tried()
	{
		var network = new FakeNetwork();
		network.Answers("desktop.local", "10.0.0.5", "192.168.1.10");
		network.RefuseAddress("10.0.0.5");
		var reach = new PeerReach(network, NoWait);

		await reach.ConnectAsync(Address(), CancellationToken.None);

		Assert.Equal(new[] { "10.0.0.5:47611", "192.168.1.10:47611" }, network.Dialled);
		Assert.Equal(1, network.Resolutions);
	}

	[Fact]
	public async Task an_impostor_on_one_address_stops_the_attempt_before_the_others()
	{
		var network = new FakeNetwork();
		network.Answers("desktop.local", "10.0.0.5", "192.168.1.10");
		network.RejectsIdentity();
		var reach = new PeerReach(network, NoWait);
		var abandon = network.GiveUpAfter(20);

		await Assert.ThrowsAsync<PeerRejectedException>(() => reach.ConnectAsync(Address(), abandon));

		Assert.Single(network.Dialled);
	}

	[Fact]
	public async Task waiting_backs_off_and_then_settles()
	{
		var network = new FakeNetwork();
		network.Answers("desktop.local", "192.168.1.10");
		network.RefuseNext(7);
		var waits = new List<TimeSpan>();
		var reach = new PeerReach(network, (span, _) => { waits.Add(span); return Task.CompletedTask; });

		await reach.ConnectAsync(Address(), CancellationToken.None);

		Assert.Equal(PeerReach.Delays, waits.Take(PeerReach.Delays.Length));
		Assert.Equal(PeerReach.Delays[^1], waits[^1]);
	}

	[Fact]
	public async Task giving_up_stops_the_attempt()
	{
		var network = new FakeNetwork();
		network.Answers("desktop.local", "192.168.1.10");
		network.RefuseNext(int.MaxValue);
		using var cancel = new CancellationTokenSource();
		var reach = new PeerReach(network, (_, token) => { cancel.Cancel(); token.ThrowIfCancellationRequested(); return Task.CompletedTask; });

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reach.ConnectAsync(Address(), cancel.Token));
	}

	// The counter drives what the user is told, so a machine that came back must not keep looking overdue.
	[Fact]
	public async Task a_machine_that_comes_back_is_no_longer_counted_as_missing()
	{
		var network = new FakeNetwork();
		network.Answers("desktop.local", "192.168.1.10");
		network.RefuseNext(3);
		var reach = new PeerReach(network, NoWait);

		await reach.ConnectAsync(Address(), CancellationToken.None);

		Assert.Equal(0, reach.Attempts);
	}

	private static PeerAddress Address()
	{
		return new PeerAddress("00000000000000000000000000000001", "desktop.local", 47611);
	}

	private static Task NoWait(TimeSpan span, CancellationToken cancel)
	{
		return Task.CompletedTask;
	}
}

// A network whose answers a test decides.
internal sealed class FakeNetwork : INetwork
{
	private readonly Dictionary<string, string[]> m_names = [];
	private string[]? m_after_refusal;
	private string? m_refused_address;
	private int m_refusals;
	private int m_empty_resolutions;
	private bool m_impostor;

	public int Resolutions { get; private set; }

	public List<string> Dialled { get; } = [];

	public void Answers(string host, params string[] addresses)
	{
		m_names[host] = addresses;
	}

	// The same name resolving somewhere else, which is what a new lease looks like.
	public void AnswersAfterRefusal(string host, params string[] addresses)
	{
		_ = host;
		m_after_refusal = addresses;
	}

	public void RefuseNext(int count)
	{
		m_refusals = count;
	}

	public void RefuseAddress(string address)
	{
		m_refused_address = address;
	}

	public void ResolvesToNothingFor(int count)
	{
		m_empty_resolutions = count;
	}

	public void RejectsIdentity()
	{
		m_impostor = true;
	}

	public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancel)
	{
		Resolutions++;
		if (m_empty_resolutions > 0)
		{
			m_empty_resolutions--;
			return Task.FromResult<IReadOnlyList<IPAddress>>([]);
		}

		var addresses = m_refusals == 0 && m_after_refusal is not null ? m_after_refusal : m_names.GetValueOrDefault(host, []);
		return Task.FromResult<IReadOnlyList<IPAddress>>(addresses.Select(IPAddress.Parse).ToArray());
	}

	private readonly CancellationTokenSource m_abandon = new();
	private int m_budget = int.MaxValue;

	// Gives the caller a token that is cancelled once this many dials have been made, so a retry that should
	// have stopped reports a fault quickly rather than hanging.
	public CancellationToken GiveUpAfter(int dials)
	{
		m_budget = dials;
		return m_abandon.Token;
	}

	public Task<Stream> ConnectAsync(IPAddress address, int port, CancellationToken cancel)
	{
		Dialled.Add($"{address}:{port}");

		// A test asserting the loop stops needs the run to end even when it does not, so an exhausted budget
		// abandons the attempt instead of letting a fault spin here unbounded.
		if (Dialled.Count >= m_budget)
		{
			m_abandon.Cancel();
			throw new OperationCanceledException(m_abandon.Token);
		}

		if (m_impostor)
			throw new PeerRejectedException(EPeerRejection.FingerprintMismatch, "A different machine answered.");

		if (m_refused_address == address.ToString())
			throw new SocketException((int)SocketError.ConnectionRefused);

		if (m_refusals > 0)
		{
			m_refusals--;
			throw new SocketException((int)SocketError.ConnectionRefused);
		}

		return Task.FromResult<Stream>(new MemoryStream());
	}
}
