using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace CopilotSatelite.Core.Tests;

// The router is what the host sends through, so these prove the two facts the host depends on: that there is
// exactly one link even when both machines dial, and that work held while the peer was away is delivered when
// it returns.
public sealed class RouterTests : IDisposable
{
	private readonly CancellationTokenSource m_cancel = new(TimeSpan.FromSeconds(30));
	private readonly List<string> m_paths = [];

	private readonly X509Certificate2 m_desktop_identity = DeviceIdentity.Create("desktop");
	private readonly X509Certificate2 m_laptop_identity = DeviceIdentity.Create("laptop");

	private readonly SessionRef m_worker = Make.Session();
	private readonly SessionRef m_proxy = Make.Session();

	private Store NewStore()
	{
		var path = Path.Combine(Path.GetTempPath(), $"satelite-{Ids.New()}.db");
		m_paths.Add(path);
		return new Store(path);
	}

	private (GrantBook desktop, GrantBook laptop, string binding_id) SharedBinding()
	{
		var desktop = new GrantBook();
		var share = desktop.CreateShare(m_worker, "laptop", "Laptop session");
		var binding = desktop.Bind(share.ShareId, m_proxy);

		var laptop = new GrantBook();
		laptop.Adopt(binding, "desktop", "Session");

		return (desktop, laptop, binding.BindingId);
	}

	private async Task<(PeerLink desktop, PeerLink laptop)> ConnectedPair()
	{
		var desktop_trust = new PeerTrust();
		desktop_trust.Pair(new PairedPeer("laptop", PeerTrust.Fingerprint(m_laptop_identity), "Laptop", new string('f', 64)));

		var laptop_trust = new PeerTrust();
		laptop_trust.Pair(new PairedPeer("desktop", PeerTrust.Fingerprint(m_desktop_identity), "Desktop", new string('f', 64)));

		using var listener = new PeerListener(new IPEndPoint(IPAddress.Loopback, 0));
		listener.Start();
		var port = listener.Endpoint.Port;

		var accept = Task.Run(async () =>
		{
			var transport = await listener.AcceptAsync(m_cancel.Token);
			return await PeerLink.AcceptAsync(transport, m_desktop_identity, desktop_trust, m_cancel.Token);
		});

		var socket = new TcpClient();
		await socket.ConnectAsync(IPAddress.Loopback, port, m_cancel.Token);
		var laptop = await PeerLink.ConnectAsync(socket.GetStream(), m_laptop_identity, laptop_trust, "desktop", m_cancel.Token);

		return (await accept, laptop);
	}

	// Completes the far end's half of the resume exchange so the router under test can get past it.
	private Task<ResumeRequest> AnswerResumeAsync(PeerLink link, params string[] binding_ids)
	{
		var watermarks = binding_ids.ToDictionary(x => x, _ => -1L);
		var resume = new ResumeRequest { Version = Protocol.Version, DeviceId = "laptop", Watermarks = watermarks };
		return link.ExchangeResumeAsync(resume, m_cancel.Token);
	}

	private async Task WaitUntilAsync(Func<bool> condition)
	{
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
		while (DateTime.UtcNow < deadline)
		{
			if (condition())
				return;

			await Task.Delay(20, m_cancel.Token);
		}

		throw new TimeoutException("The router never reached the expected state.");
	}

	// Receives one durable envelope and completes the acknowledgement its sender is awaiting.
	private async Task<Envelope> ReceiveAndAcknowledgeAsync(PeerLink link)
	{
		var message = await link.ReceiveAsync(m_cancel.Token)
			?? throw new InvalidOperationException("The peer closed before sending the expected envelope.");
		await link.RespondAsync(message.MessageId, new PeerAcknowledged(message.MessageId), m_cancel.Token);
		return message;
	}

	// A directly driven link needs a small result pump because production links always have PeerSession doing it.
	private async Task SendAndReceiveAcknowledgementAsync(PeerLink link, Envelope message)
	{
		var sending = link.SendAsync(message, m_cancel.Token);
		var response = await link.ReceiveFrameAsync(m_cancel.Token)
			?? throw new InvalidOperationException("The peer closed before acknowledging the envelope.");
		link.Complete(response);
		await sending;
	}

	// Runs both ends of one authenticated connection until the test closes it. Binding negotiation uses the
	// same read pumps as ordinary envelopes, so both sides have to be serving for a request to receive a reply.
	private async Task<(Store desktop_store, Store laptop_store, PeerRouter desktop, PeerRouter laptop, Task desktop_serving, Task laptop_serving)> RunningPair(
		GrantBook desktop_grants,
		GrantBook laptop_grants)
	{
		var desktop_store = NewStore();
		var laptop_store = NewStore();
		var desktop = new PeerRouter(desktop_store, desktop_grants, "desktop");
		var laptop = new PeerRouter(laptop_store, laptop_grants, "laptop");
		var (desktop_link, laptop_link) = await ConnectedPair();

		var desktop_serving = desktop.ServeAsync(desktop_link, ELinkRoute.Answered, (_, _) => Task.CompletedTask, m_cancel.Token);
		var laptop_serving = laptop.ServeAsync(laptop_link, ELinkRoute.Dialled, (_, _) => Task.CompletedTask, m_cancel.Token);
		await WaitUntilAsync(() => desktop.ConnectedTo("laptop") && laptop.ConnectedTo("desktop"));
		return (desktop_store, laptop_store, desktop, laptop, desktop_serving, laptop_serving);
	}

	// Both machines evaluate the same rule from the same two identifiers, so they must agree on which of two
	// simultaneous links survives. If they disagreed they would discard both and be left with no peer at all.
	[Theory]
	[InlineData(ELinkRoute.Dialled, ELinkRoute.Answered)]
	[InlineData(ELinkRoute.Answered, ELinkRoute.Dialled)]
	[InlineData(ELinkRoute.Relayed, ELinkRoute.Relayed)]
	public void Both_machines_rank_one_link_the_same(ELinkRoute lower_sees, ELinkRoute upper_sees)
	{
		// One link, seen from each end: a direct link is Dialled at one end and Answered at the other.
		Assert.Equal(PeerRouter.Rank("aaa-device", "zzz-device", lower_sees), PeerRouter.Rank("zzz-device", "aaa-device", upper_sees));
	}

	// The relay sits between the two direct links, so it replaces only the direct link neither machine prefers and
	// gives way to the one they do. That is what lets two machines on one network move off the relay.
	[Fact]
	public void The_relay_ranks_between_the_preferred_and_unpreferred_direct_links()
	{
		var preferred = PeerRouter.Rank("aaa-device", "zzz-device", ELinkRoute.Dialled);
		var relayed = PeerRouter.Rank("aaa-device", "zzz-device", ELinkRoute.Relayed);
		var unpreferred = PeerRouter.Rank("aaa-device", "zzz-device", ELinkRoute.Answered);

		Assert.True(preferred > relayed);
		Assert.True(relayed > unpreferred);
	}

	// A request to a machine without a link asks for one and is served once it arrives, rather than failing.
	[Fact]
	public async Task A_request_without_a_link_asks_for_one_and_waits_for_it()
	{
		using var desktop_store = NewStore();
		using var laptop_store = NewStore();
		using var desktop = new PeerRouter(desktop_store, new GrantBook(), "desktop", launcher: new FakeLauncher());
		using var laptop = new PeerRouter(laptop_store, new GrantBook(), "laptop");
		var wanted = new List<string>();
		laptop.LinkWanted += device => wanted.Add(device);

		var listing = laptop.ProjectsAsync("desktop", m_cancel.Token);
		Assert.Equal(["desktop"], wanted);
		Assert.False(listing.IsCompleted);

		var (desktop_link, laptop_link) = await ConnectedPair();
		var desktop_serving = desktop.ServeAsync(desktop_link, ELinkRoute.Relayed, (_, _) => Task.CompletedTask, m_cancel.Token);
		var laptop_serving = laptop.ServeAsync(laptop_link, ELinkRoute.Relayed, (_, _) => Task.CompletedTask, m_cancel.Token);

		Assert.Equal("p1", Assert.Single((await listing).Projects).Id);
		Assert.False(laptop.ConnectedDirectlyTo("desktop"));

		desktop.Drop("laptop");
		laptop.Drop("desktop");
		await Task.WhenAll(desktop_serving, laptop_serving);
	}

	// A request cannot wait forever for a machine that never appears; it reports the machine as unreachable.
	[Fact]
	public async Task A_request_reports_the_peer_unreachable_when_no_link_arrives_in_time()
	{
		using var store = NewStore();
		using var router = new PeerRouter(store, new GrantBook(), "laptop", link_patience: TimeSpan.FromMilliseconds(100));

		await Assert.ThrowsAsync<ProtocolException>(() => router.ProjectsAsync("desktop", m_cancel.Token));
	}

	// Offers are only asked of machines connected now, so with none connected there are none, without waiting.
	[Fact]
	public async Task Offers_with_no_connected_machine_are_empty()
	{
		using var store = NewStore();
		using var router = new PeerRouter(store, new GrantBook(), "laptop");

		Assert.Empty((await router.OffersAsync(m_cancel.Token)).Offers);
	}

	// Stands in for the bridge that starts Copilot sessions on the machine asked to launch one.
	private sealed class FakeLauncher : IRemoteLaunchHandler
	{
		public List<(string DeviceId, string ProjectId, string? Model)> Launches { get; } = [];
		public List<(string DeviceId, string BindingId)> Archives { get; } = [];

		public Task<IReadOnlyList<CopilotProject>> ProjectsAsync(CancellationToken cancel)
		{
			return Task.FromResult<IReadOnlyList<CopilotProject>>([new CopilotProject("p1", "Physics", null)]);
		}

		public Task<IReadOnlyList<CopilotModel>> ModelsAsync(CancellationToken cancel)
		{
			return Task.FromResult<IReadOnlyList<CopilotModel>>([new CopilotModel("m1", "Model One")]);
		}

		public Task<PeerLaunchResult> LaunchAsync(PairedPeer requester, string project_id, string? model, CancellationToken cancel)
		{
			// An unknown repository is refused, the way the real bridge refuses one Copilot does not have.
			if (project_id != "p1")
				throw new ProtocolException("That repository is not configured in Copilot.");

			Launches.Add((requester.DeviceId, project_id, model));
			return Task.FromResult(new PeerLaunchResult("share-1", "Physics"));
		}

		public Task ArchiveAsync(PairedPeer requester, string binding_id, CancellationToken cancel)
		{
			Archives.Add((requester.DeviceId, binding_id));
			return Task.CompletedTask;
		}
	}

	// The laptop lists the desktop's repositories and models and asks it to start a session, and the desktop sees who asked.
	[Fact]
	public async Task A_machine_can_list_the_peer_repositories_and_ask_it_to_launch_a_session()
	{
		// Only the desktop can launch sessions.
		using var desktop_store = NewStore();
		using var laptop_store = NewStore();
		var launcher = new FakeLauncher();
		using var desktop = new PeerRouter(desktop_store, new GrantBook(), "desktop", launcher: launcher);
		using var laptop = new PeerRouter(laptop_store, new GrantBook(), "laptop");
		var (desktop_link, laptop_link) = await ConnectedPair();
		var desktop_serving = desktop.ServeAsync(desktop_link, ELinkRoute.Answered, (_, _) => Task.CompletedTask, m_cancel.Token);
		var laptop_serving = laptop.ServeAsync(laptop_link, ELinkRoute.Dialled, (_, _) => Task.CompletedTask, m_cancel.Token);

		// The laptop lists and launches; the desktop has no launcher to answer the reverse.
		var projects = await laptop.ProjectsAsync("desktop", m_cancel.Token);
		Assert.Equal("desktop", projects.Peer.DeviceId);
		Assert.Equal("p1", Assert.Single(projects.Projects).Id);
		Assert.Equal("m1", Assert.Single(await laptop.ModelsAsync("desktop", m_cancel.Token)).Id);

		var launched = await laptop.LaunchAsync("desktop", "p1", "m1", m_cancel.Token);
		Assert.Equal(new PeerLaunchResult("share-1", "Physics"), launched);
		Assert.Equal([("laptop", "p1", (string?)"m1")], launcher.Launches);

		var refused = await Assert.ThrowsAsync<ProtocolException>(() => laptop.LaunchAsync("desktop", "p2", null, m_cancel.Token));
		Assert.Equal("That repository is not configured in Copilot.", refused.Message);
		await Assert.ThrowsAsync<ProtocolException>(() => desktop.ProjectsAsync("laptop", m_cancel.Token));

		desktop.Drop("laptop");
		laptop.Drop("desktop");
		await Task.WhenAll(desktop_serving, laptop_serving);
	}

	// Archiving goes to the machine that owns the binding, which learns who asked.
	[Fact]
	public async Task Archiving_asks_the_binding_owner_and_names_the_requester()
	{
		// The laptop controls a session on the desktop through one binding.
		var launcher = new FakeLauncher();
		var (desktop_grants, laptop_grants, binding_id) = SharedBinding();
		using var desktop_store = NewStore();
		using var laptop_store = NewStore();
		using var desktop = new PeerRouter(desktop_store, desktop_grants, "desktop", launcher: launcher);
		using var laptop = new PeerRouter(laptop_store, laptop_grants, "laptop");
		var (desktop_link, laptop_link) = await ConnectedPair();
		var desktop_serving = desktop.ServeAsync(desktop_link, ELinkRoute.Answered, (_, _) => Task.CompletedTask, m_cancel.Token);
		var laptop_serving = laptop.ServeAsync(laptop_link, ELinkRoute.Dialled, (_, _) => Task.CompletedTask, m_cancel.Token);

		await laptop.ArchiveAsync(binding_id, m_cancel.Token);
		Assert.Equal([("laptop", binding_id)], launcher.Archives);
		await Assert.ThrowsAsync<ProtocolException>(() => laptop.ArchiveAsync(Ids.New(), m_cancel.Token));

		desktop.Drop("laptop");
		laptop.Drop("desktop");
		await Task.WhenAll(desktop_serving, laptop_serving);
	}

	// Two machines that met through the relay and then find each other directly move to the direct link.
	[Fact]
	public async Task The_preferred_direct_link_displaces_a_relayed_one()
	{
		using var store = NewStore();
		var (grants, _, binding_id) = SharedBinding();
		using var router = new PeerRouter(store, grants, "desktop");

		var (relayed, relayed_far) = await ConnectedPair();
		using var _ = relayed_far;
		var relayed_serving = router.ServeAsync(relayed, ELinkRoute.Relayed, (_, _) => Task.CompletedTask, m_cancel.Token);
		await AnswerResumeAsync(relayed_far, binding_id);
		await WaitUntilAsync(() => router.ConnectedTo("laptop"));
		Assert.False(router.ConnectedDirectlyTo("laptop"));

		var (direct, direct_far) = await ConnectedPair();
		using var __ = direct_far;
		var direct_serving = router.ServeAsync(direct, ELinkRoute.Dialled, (_, _) => Task.CompletedTask, m_cancel.Token);
		await AnswerResumeAsync(direct_far, binding_id);

		await relayed_serving;
		Assert.True(router.ConnectedDirectlyTo("laptop"));

		direct_far.Dispose();
		await direct_serving;
	}

	[Fact]
	public async Task A_router_with_no_link_reports_no_peer_and_refuses_to_send()
	{
		using var store = NewStore();
		var (grants, _, binding_id) = SharedBinding();
		using var router = new PeerRouter(store, grants, "desktop");

		Assert.False(router.ConnectedTo("laptop"));
		Assert.Empty(router.Machines);
		await Assert.ThrowsAsync<InvalidOperationException>(() => router.SendAsync(Make.Envelope(source: m_proxy, target: m_worker, binding_id: binding_id), m_cancel.Token));
	}

	[Fact]
	public async Task A_peer_that_does_not_acknowledge_is_dropped_after_the_bound()
	{
		// Use the production timeout path with a short test-only bound.
		using var store = NewStore();
		var (grants, _, binding_id) = SharedBinding();
		using var router = new PeerRouter(store, grants, "desktop", TimeSpan.FromMilliseconds(100));
		var (link, far) = await ConnectedPair();
		using var _ = far;
		var serving = router.ServeAsync(link, ELinkRoute.Dialled, (_, _) => Task.CompletedTask, m_cancel.Token);
		await AnswerResumeAsync(far, binding_id);
		await WaitUntilAsync(() => router.ConnectedTo("laptop"));

		// Reading without acknowledging recreates the one-sided stale connection observed in the live test.
		var work = Make.Envelope(source: m_proxy, target: m_worker, binding_id: binding_id, sequence: 0);
		var sending = router.SendAsync(work, m_cancel.Token);
		Assert.Equal(work.MessageId, (await far.ReceiveAsync(m_cancel.Token))!.MessageId);
		await Assert.ThrowsAsync<TimeoutException>(() => sending);
		await WaitUntilAsync(() => !router.ConnectedTo("laptop"));
		await serving;
	}

	[Fact]
	public async Task Replayed_work_that_is_not_acknowledged_retires_the_link_after_the_bound()
	{
		// Queue work before the connection so the reconnect replay path owns the acknowledgement wait.
		using var store = NewStore();
		var (grants, _, binding_id) = SharedBinding();
		var work = store.Append(Make.Envelope(source: m_proxy, target: m_worker, binding_id: binding_id, sequence: 0), "outbound");
		using var router = new PeerRouter(store, grants, "desktop", TimeSpan.FromMilliseconds(100));
		var (link, far) = await ConnectedPair();
		using var _ = far;
		var serving = router.ServeAsync(link, ELinkRoute.Dialled, (_, _) => Task.CompletedTask, m_cancel.Token);
		await AnswerResumeAsync(far, binding_id);

		// Receiving without acknowledging must bound replay just as it bounds a live send.
		Assert.Equal(work.MessageId, (await far.ReceiveAsync(m_cancel.Token))!.MessageId);
		await Assert.ThrowsAsync<TimeoutException>(() => serving);
		Assert.False(router.ConnectedTo("laptop"));
		Assert.Equal(EDeliveryState.AdmissionUnknown, Assert.Single(store.Unresolved(binding_id)).Delivery);
	}

	[Fact]
	public async Task A_proxy_can_list_and_bind_only_the_offers_made_to_its_authenticated_machine()
	{
		var desktop_grants = new GrantBook();
		var offered = desktop_grants.CreateShare(m_worker, "laptop", "Physics sandbox");
		desktop_grants.CreateShare(Make.Session(), "shed", "Not for this machine");
		var laptop_grants = new GrantBook();

		var (desktop_store, laptop_store, desktop, laptop, desktop_serving, laptop_serving) = await RunningPair(desktop_grants, laptop_grants);
		using var store1 = desktop_store;
		using var store2 = laptop_store;
		using var _ = desktop;
		using var __ = laptop;

		var offers = await laptop.OffersAsync(m_cancel.Token);
		var visible = Assert.Single(offers.Offers);
		Assert.Equal(offered.ShareId, visible.ShareId);
		Assert.Equal("Physics sandbox", visible.Label);

		var binding = await laptop.BindAsync(offered.ShareId, "desktop", m_proxy, m_cancel.Token);
		Assert.Equal(m_proxy, binding.Proxy);
		Assert.Equal(m_worker, binding.Worker);
		Assert.Equal(binding, desktop_grants.Find(binding.BindingId)!.Binding);
		Assert.Equal("laptop", desktop_grants.Find(binding.BindingId)!.PeerDeviceId);
		Assert.Equal("desktop", laptop_grants.Find(binding.BindingId)!.PeerDeviceId);

		var revoked = desktop_grants.Unshare(offered.ShareId);
		Assert.Equal([binding], revoked);
		await desktop.RevokeAsync(binding.BindingId, "share_revoked", m_cancel.Token);
		await WaitUntilAsync(() => laptop_grants.Find(binding.BindingId)?.State == EBindingState.Revoked);
		Assert.Equal("share_revoked", laptop_grants.Find(binding.BindingId)!.Reason);

		desktop.Drop("laptop");
		laptop.Drop("desktop");
		await Task.WhenAll(desktop_serving, laptop_serving);
	}

	[Fact]
	public async Task A_revocation_missed_while_disconnected_is_applied_during_resume()
	{
		var desktop_grants = new GrantBook();
		var share = desktop_grants.CreateShare(m_worker, "laptop", "Physics sandbox");
		var binding = desktop_grants.Bind(share.ShareId, m_proxy);
		desktop_grants.Unshare(share.ShareId);

		var laptop_grants = new GrantBook();
		laptop_grants.Adopt(binding, "desktop", "Session");

		using var desktop_store = NewStore();
		using var laptop_store = NewStore();
		var queued = laptop_store.Append(
			Make.Envelope(EEnvelopeKind.Task, m_proxy, m_worker, binding.BindingId),
			"outbound");
		using var desktop = new PeerRouter(desktop_store, desktop_grants, "desktop");
		using var laptop = new PeerRouter(laptop_store, laptop_grants, "laptop");
		var (desktop_link, laptop_link) = await ConnectedPair();
		var desktop_serving = desktop.ServeAsync(desktop_link, ELinkRoute.Answered, (_, _) => Task.CompletedTask, m_cancel.Token);
		var laptop_serving = laptop.ServeAsync(laptop_link, ELinkRoute.Dialled, (_, _) => Task.CompletedTask, m_cancel.Token);
		await WaitUntilAsync(() => desktop.ConnectedTo("laptop") && laptop.ConnectedTo("desktop"));

		var record = laptop_grants.Find(binding.BindingId)!;
		Assert.Equal(EBindingState.Revoked, record.State);
		Assert.Equal("share_revoked", record.Reason);
		Assert.Equal(queued.MessageId, Assert.Single(laptop_store.Pending(binding.BindingId, "outbound")).MessageId);

		desktop.Drop("laptop");
		laptop.Drop("desktop");
		await Task.WhenAll(desktop_serving, laptop_serving);
	}

	[Fact]
	public async Task Knowing_an_offer_id_does_not_let_the_wrong_authenticated_machine_bind_it()
	{
		var desktop_grants = new GrantBook();
		var offered = desktop_grants.CreateShare(m_worker, "shed", "Shed session");
		var laptop_grants = new GrantBook();

		var (desktop_store, laptop_store, desktop, laptop, desktop_serving, laptop_serving) = await RunningPair(desktop_grants, laptop_grants);
		using var store1 = desktop_store;
		using var store2 = laptop_store;
		using var _ = desktop;
		using var __ = laptop;

		var error = await Assert.ThrowsAsync<ProtocolException>(
			() => laptop.BindAsync(offered.ShareId, "desktop", m_proxy, m_cancel.Token));
		Assert.Contains("different machine", error.Message);
		Assert.Empty(desktop_grants.Bindings);
		Assert.Empty(laptop_grants.Bindings);

		desktop.Drop("laptop");
		laptop.Drop("desktop");
		await Task.WhenAll(desktop_serving, laptop_serving);
	}

	// The reconnect case that matters: work accepted while the peer was away is still owed, and the peer's
	// watermark is what says how much of it to send.
	[Fact]
	public async Task Work_held_while_the_peer_was_away_is_sent_when_it_returns()
	{
		using var store = NewStore();
		var (grants, _, binding_id) = SharedBinding();
		using var router = new PeerRouter(store, grants, "desktop");

		var held = Make.Envelope(source: m_proxy, target: m_worker, binding_id: binding_id, sequence: 0);
		store.Enqueue(held, Direction.Outbound);

		var (desktop_link, laptop_link) = await ConnectedPair();
		using var _ = laptop_link;

		var serving = router.ServeAsync(desktop_link, ELinkRoute.Dialled, (_, _) => Task.CompletedTask, m_cancel.Token);
		await AnswerResumeAsync(laptop_link, binding_id);

		var arrived = await ReceiveAndAcknowledgeAsync(laptop_link);
		Assert.Equal(held.MessageId, arrived!.MessageId);
		await WaitUntilAsync(() => store.Find(held.MessageId)?.Transport == ETransportState.Accepted);
		Assert.Equal(ETransportState.Accepted, store.Find(held.MessageId)!.Transport);

		laptop_link.Dispose();
		await serving;
	}

	[Fact]
	public async Task Work_arriving_from_the_peer_is_handed_to_the_bridge_rather_than_the_store()
	{
		using var store = NewStore();
		// The receiving book records the laptop as the machine that introduced the binding.
		var (desktop_grants, _, binding_id) = SharedBinding();
		var grants = new GrantBook();
		grants.Adopt(desktop_grants.Find(binding_id)!.Binding, "laptop", "Session");
		using var router = new PeerRouter(store, grants, "desktop");

		var accepted = new List<Envelope>();
		var (desktop_link, laptop_link) = await ConnectedPair();
		using var _ = laptop_link;

		var serving = router.ServeAsync(desktop_link, ELinkRoute.Dialled, (message, _) => { accepted.Add(message); return Task.CompletedTask; }, m_cancel.Token);
		await AnswerResumeAsync(laptop_link, binding_id);

		var inbound = Make.Envelope(source: m_proxy, target: m_worker, binding_id: binding_id, sequence: 0);
		await SendAndReceiveAcknowledgementAsync(laptop_link, inbound);
		await WaitUntilAsync(() => accepted.Count == 1);

		// The router does not record it itself; the bridge decides what happens to arriving work.
		Assert.Equal(inbound.MessageId, accepted[0].MessageId);
		Assert.Null(store.Find(inbound.MessageId));

		laptop_link.Dispose();
		await serving;
	}

	// A duplicate that loses must not silently take over, or the link already carrying traffic would be torn
	// down and the backlog replayed for no reason.
	[Fact]
	public async Task A_duplicate_link_that_loses_the_race_is_refused_and_the_surviving_link_keeps_working()
	{
		using var store = NewStore();
		var (grants, _, binding_id) = SharedBinding();
		using var router = new PeerRouter(store, grants, "desktop");

		var (kept, kept_far) = await ConnectedPair();
		using var _ = kept_far;
		var keeping = router.ServeAsync(kept, ELinkRoute.Dialled, (_, _) => Task.CompletedTask, m_cancel.Token);
		await AnswerResumeAsync(kept_far, binding_id);
		await WaitUntilAsync(() => router.ConnectedTo("laptop"));

		var (loser, loser_far) = await ConnectedPair();
		using var __ = loser_far;
		var losing = router.ServeAsync(loser, ELinkRoute.Answered, (_, _) => Task.CompletedTask, m_cancel.Token);
		await AnswerResumeAsync(loser_far, binding_id);
		await losing;

		// The kept link is still the one the bridge sends on.
		Assert.True(router.ConnectedTo("laptop"));
		var work = Make.Envelope(source: m_proxy, target: m_worker, binding_id: binding_id, sequence: 0);
		var sending = router.SendAsync(work, m_cancel.Token);
		Assert.Equal(work.MessageId, (await ReceiveAndAcknowledgeAsync(kept_far)).MessageId);
		await sending;

		kept_far.Dispose();
		await keeping;
	}

	// A link adopted only because it was the sole one must yield to the link the rule actually prefers, or the
	// two machines would settle on different links and never exchange anything.
	[Fact]
	public async Task The_preferred_link_displaces_one_that_was_adopted_only_for_want_of_another()
	{
		using var store = NewStore();
		var (grants, _, binding_id) = SharedBinding();
		using var router = new PeerRouter(store, grants, "desktop");

		var (first, first_far) = await ConnectedPair();
		using var _ = first_far;
		var first_serving = router.ServeAsync(first, ELinkRoute.Answered, (_, _) => Task.CompletedTask, m_cancel.Token);
		await AnswerResumeAsync(first_far, binding_id);
		await WaitUntilAsync(() => router.ConnectedTo("laptop"));

		var (second, second_far) = await ConnectedPair();
		using var __ = second_far;
		var second_serving = router.ServeAsync(second, ELinkRoute.Dialled, (_, _) => Task.CompletedTask, m_cancel.Token);
		await AnswerResumeAsync(second_far, binding_id);

		// The displaced link's own loop ends quietly rather than reporting the disposal as a fault.
		await first_serving;
		Assert.True(router.ConnectedTo("laptop"));

		var work = Make.Envelope(source: m_proxy, target: m_worker, binding_id: binding_id, sequence: 0);
		var sending = router.SendAsync(work, m_cancel.Token);
		Assert.Equal(work.MessageId, (await ReceiveAndAcknowledgeAsync(second_far)).MessageId);
		await sending;

		second_far.Dispose();
		await second_serving;
	}

	// Once the last link is gone the router must admit it, so the bridge holds work instead of throwing it at a
	// connection that is not there.
	[Fact]
	public async Task A_closed_link_leaves_the_router_reporting_no_peer()
	{
		using var store = NewStore();
		var (grants, _, binding_id) = SharedBinding();
		using var router = new PeerRouter(store, grants, "desktop");

		var (link, far) = await ConnectedPair();
		var serving = router.ServeAsync(link, ELinkRoute.Dialled, (_, _) => Task.CompletedTask, m_cancel.Token);
		await AnswerResumeAsync(far, binding_id);
		await WaitUntilAsync(() => router.ConnectedTo("laptop"));
		Assert.Equal("laptop", Assert.Single(router.Machines).DeviceId);

		far.Dispose();
		await serving;

		Assert.False(router.ConnectedTo("laptop"));
		Assert.Empty(router.Machines);
	}

	public void Dispose()
	{
		m_cancel.Dispose();
		m_desktop_identity.Dispose();
		m_laptop_identity.Dispose();
		foreach (var path in m_paths)
			File.Delete(path);
	}
}
