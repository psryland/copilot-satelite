using System.IO.Pipes;
using System.Text;
using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

// Offering a session to another machine, and taking the offer back.
//
// These run a whole service with a real session connected to it over the local pipe, because the rules being
// checked are about what is actually there: a session that is connected, and a machine that is paired.
public sealed class SharingTests : IDisposable
{
	private readonly CancellationTokenSource m_cancel = new(TimeSpan.FromSeconds(60));
	private readonly List<string> m_paths = [];
	private readonly List<BridgeService> m_services = [];
	private readonly List<IDisposable> m_clients = [];

	private readonly MachineIdentity m_desktop = new("desktop", "127.0.0.1", DeviceIdentity.Create("desktop"));
	private readonly PairedPeer m_laptop;

	public SharingTests()
	{
		var laptop = new MachineIdentity("laptop", "127.0.0.1", DeviceIdentity.Create("laptop"));
		m_laptop = new PairedPeer(laptop.DeviceId, laptop.Fingerprint, laptop.DisplayName, new string('f', 64));
	}

	private Store NewStore()
	{
		var path = Path.Combine(Path.GetTempPath(), $"satelite-{Ids.New()}.db");
		m_paths.Add(path);
		return new Store(path);
	}

	// A service with no listening port claimed, because these tests never involve a second machine connecting.
	// Port zero lets the system pick, so a real installation's port is left alone.
	private (BridgeService service, string pipe) NewService(IEnumerable<PairedPeer> peers)
	{
		var pipe = $"satelite-test-{Ids.New()}";
		var service = new BridgeService(m_desktop, NewStore(), peers, pipe, port: 0);
		m_services.Add(service);
		_ = service.RunAsync(m_cancel.Token);
		return (service, pipe);
	}

	// Connects as a session's extension would: present the token the service minted, then stay connected.
	private async Task<SessionRef> ConnectSession(BridgeService service, string pipe)
	{
		var session = Make.Session();
		var token = service.Register(session);

		var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
		m_clients.Add(client);
		await client.ConnectAsync(m_cancel.Token);

		var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
		await writer.WriteLineAsync(Make.Hello(token.Secret));

		Assert.True(await Until(() => service.Sessions.Any(connected => connected.Session == session)), "The session never appeared as connected.");
		return session;
	}

	private static async Task<bool> Until(Func<bool> settled)
	{
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
		while (DateTime.UtcNow < deadline)
		{
			if (settled())
				return true;

			await Task.Delay(25);
		}

		return settled();
	}

	[Fact]
	public async Task A_connected_session_can_be_offered_to_a_paired_machine()
	{
		var (service, pipe) = NewService([m_laptop]);
		var session = await ConnectSession(service, pipe);

		var share = service.Share(session, "laptop", "Physics sandbox");

		var offered = Assert.Single(service.Shares);
		Assert.Equal(share.ShareId, offered.ShareId);
		Assert.Equal(session, offered.Worker);
		Assert.Equal("laptop", offered.PeerDeviceId);
		Assert.Equal("Physics sandbox", offered.Label);
	}

	[Fact]
	public async Task A_session_cannot_be_offered_twice()
	{
		var (service, pipe) = NewService([m_laptop]);
		var session = await ConnectSession(service, pipe);
		service.Share(session, "laptop", "Physics sandbox");

		var error = Assert.Throws<ProtocolException>(() => service.Share(session, "laptop", "Duplicate"));

		Assert.Contains("already shared", error.Message);
		Assert.Single(service.Shares);
	}

	// An offer to a machine that has not been paired could never be used, because the other end has no key to
	// authenticate with. Accepting it would put something in the menu that looks like granted access.
	[Fact]
	public async Task A_session_cannot_be_offered_to_a_machine_that_is_not_paired()
	{
		var (service, pipe) = NewService([m_laptop]);
		var session = await ConnectSession(service, pipe);

		Assert.Throws<ProtocolException>(() => service.Share(session, "a-machine-never-paired-with", "Anything"));
		Assert.Empty(service.Shares);
	}

	[Fact]
	public async Task A_session_that_is_not_connected_cannot_be_offered()
	{
		var (service, pipe) = NewService([m_laptop]);
		await ConnectSession(service, pipe);

		// Registered but never connected: the service minted a token that nothing presented.
		var absent = Make.Session();
		service.Register(absent);

		Assert.Throws<ProtocolException>(() => service.Share(absent, "laptop", "Not connected"));
		Assert.Empty(service.Shares);
	}

	[Fact]
	public async Task Withdrawing_an_offer_removes_it()
	{
		var (service, pipe) = NewService([m_laptop]);
		var session = await ConnectSession(service, pipe);
		var share = service.Share(session, "laptop", "Physics sandbox");

		await service.UnshareAsync(share.ShareId, m_cancel.Token);

		Assert.Empty(service.Shares);
	}

	// Withdrawing must stop work that was already authorised through the offer, not merely prevent new
	// bindings. A machine part way through a task would otherwise carry on with authority that is gone.
	[Fact]
	public async Task Withdrawing_an_offer_stops_work_already_authorised_through_it()
	{
		var (service, pipe) = NewService([m_laptop]);
		var session = await ConnectSession(service, pipe);
		var share = service.Share(session, "laptop", "Physics sandbox");
		var binding = service.Grants.Bind(share.ShareId, Make.Session());

		var message = Make.Envelope(source: binding.Proxy, target: session, binding_id: binding.BindingId, sequence: 0);
		service.Grants.Authorize(message);

		await service.UnshareAsync(share.ShareId, m_cancel.Token);

		Assert.Throws<ProtocolException>(() => service.Grants.Authorize(message));
	}

	// Forgetting a machine has to take away what was offered to it. Leaving the offer would mean re-pairing
	// silently restored access that was deliberately withdrawn.
	[Fact]
	public async Task Forgetting_a_machine_takes_away_what_was_offered_to_it()
	{
		var (service, pipe) = NewService([m_laptop]);
		var session = await ConnectSession(service, pipe);
		service.Share(session, "laptop", "Physics sandbox");

		service.Forget("laptop");

		Assert.Empty(service.Shares);
	}

	// A session that has gone is no longer something that can be offered, even though what was already
	// offered survives it: the bridge holds work for a session that will come back.
	[Fact]
	public async Task A_session_that_disconnects_can_no_longer_be_offered()
	{
		var (service, pipe) = NewService([m_laptop]);
		var session = await ConnectSession(service, pipe);

		m_clients[0].Dispose();
		m_clients.Clear();

		Assert.True(await Until(() => !service.Sessions.Any(connected => connected.Session == session)), "The session was still reported as connected.");
		Assert.Throws<ProtocolException>(() => service.Share(session, "laptop", "Gone"));
	}

	// The menu is redrawn from an event rather than by polling, so offering something has to raise it.
	[Fact]
	public async Task Offering_a_session_says_so()
	{
		var (service, pipe) = NewService([m_laptop]);
		var session = await ConnectSession(service, pipe);

		var told = 0;
		service.SessionsChanged += () => Interlocked.Increment(ref told);

		var share = service.Share(session, "laptop", "Physics sandbox");
		Assert.Equal(1, Volatile.Read(ref told));

		await service.UnshareAsync(share.ShareId, m_cancel.Token);
		Assert.Equal(2, Volatile.Read(ref told));
	}

	public void Dispose()
	{
		m_cancel.Cancel();

		foreach (var client in m_clients)
			client.Dispose();

		foreach (var service in m_services)
			service.Dispose();

		m_cancel.Dispose();

		foreach (var path in m_paths)
			File.Delete(path);
	}
}
