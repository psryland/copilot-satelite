using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

public class TrayMenuTests
{
	[Fact]
	public void the_menu_names_the_machine_it_is_running_on()
	{
		var items = TrayMenu.Build(State("desktop"));

		var heading = Assert.Single(items, i => i.Kind == ETrayItemKind.Heading);
		Assert.Equal("This machine: desktop", heading.Text);
	}

	[Fact]
	public void quitting_is_always_the_last_thing_offered()
	{
		var items = TrayMenu.Build(State("desktop", Peer("a1", "laptop")));

		Assert.Equal(ETrayItemKind.Quit, items[^1].Kind);
		Assert.True(items[^1].Enabled);
	}

	[Fact]
	public void the_running_version_is_shown_just_above_quit()
	{
		var items = TrayMenu.Build(State("desktop"));

		Assert.Equal(ETrayItemKind.Version, items[^2].Kind);
		Assert.Equal("Copilot Satelite v1.2.3", items[^2].Text);
		Assert.False(items[^2].Enabled);
	}

	[Fact]
	public void a_machine_that_has_answered_is_reported_as_connected()
	{
		var state = State("desktop", Peer("a1", "laptop")) with
		{
			Presence = new Dictionary<string, EPeerPresence> { ["a1"] = EPeerPresence.Connected },
		};

		var row = Assert.Single(TrayMenu.Build(state), i => i.DeviceId == "a1");

		Assert.Equal("laptop — connected", row.Text);
	}

	// Being told nothing has happened yet is different from being told something has gone quiet, and only the
	// second is worth worrying about.
	[Fact]
	public void a_machine_that_has_gone_quiet_reads_differently_from_one_never_seen()
	{
		var seen = State("desktop", Peer("a1", "laptop")) with
		{
			Presence = new Dictionary<string, EPeerPresence> { ["a1"] = EPeerPresence.Absent },
		};

		var absent = Assert.Single(TrayMenu.Build(seen), i => i.DeviceId == "a1");
		var fresh = Assert.Single(TrayMenu.Build(State("desktop", Peer("a1", "laptop"))), i => i.DeviceId == "a1");

		Assert.Equal("laptop — not answering", absent.Text);
		Assert.Equal("laptop — not seen yet", fresh.Text);
		Assert.NotEqual(absent.Text, fresh.Text);
	}

	// Trust is remembered on disk but presence is not, so a machine paired long ago is simply unheard of until
	// it answers this run.
	[Fact]
	public void a_machine_with_no_presence_recorded_is_treated_as_unseen()
	{
		var state = State("desktop", Peer("a1", "laptop")) with
		{
			Presence = new Dictionary<string, EPeerPresence> { ["someone-else"] = EPeerPresence.Connected },
		};

		var row = Assert.Single(TrayMenu.Build(state), i => i.DeviceId == "a1");

		Assert.Equal("laptop — not seen yet", row.Text);
	}

	// A row that moves as machines connect would be clicked by accident.
	[Fact]
	public void machines_keep_a_settled_order_regardless_of_who_is_connected()
	{
		var peers = new[] { Peer("c3", "zeta"), Peer("a1", "alpha"), Peer("b2", "Mid") };
		var quiet = State("desktop", peers);
		var busy = quiet with
		{
			Presence = new Dictionary<string, EPeerPresence> { ["c3"] = EPeerPresence.Connected },
		};

		var first = TrayMenu.Build(quiet).Where(i => i.DeviceId != null).Select(i => i.DeviceId).ToArray();
		var second = TrayMenu.Build(busy).Where(i => i.DeviceId != null).Select(i => i.DeviceId).ToArray();

		Assert.Equal(new[] { "a1", "b2", "c3" }, first);
		Assert.Equal(first, second);
	}

	[Fact]
	public void a_machine_with_nothing_paired_says_so_rather_than_showing_a_gap()
	{
		var items = TrayMenu.Build(State("desktop"));

		Assert.Single(items, i => i.Text == TrayMenu.NoneText);
		Assert.DoesNotContain(items, i => i.DeviceId != null);
	}

	// Announcing happens only while the window is open, so a second one would start a competing announcement.
	[Fact]
	public void adding_a_machine_cannot_be_started_twice()
	{
		var items = TrayMenu.Build(State("desktop") with { Adding = true });

		var add = Assert.Single(items, i => i.Kind == ETrayItemKind.AddMachine);
		Assert.False(add.Enabled);
		Assert.Equal(TrayMenu.AddingText, add.Text);
	}

	// Changing the relay mid-pairing would pull the ground out from under the open window, so it waits until the window closes.
	[Fact]
	public void relay_settings_wait_until_adding_a_machine_is_finished()
	{
		var idle = Assert.Single(TrayMenu.Build(State("desktop")), i => i.Kind == ETrayItemKind.RelaySettings);
		var busy = Assert.Single(TrayMenu.Build(State("desktop") with { Adding = true }), i => i.Kind == ETrayItemKind.RelaySettings);

		Assert.True(idle.Enabled);
		Assert.False(busy.Enabled);
	}

	[Fact]
	public void adding_a_machine_is_offered_when_no_window_is_open()
	{
		var add = Assert.Single(TrayMenu.Build(State("desktop")), i => i.Kind == ETrayItemKind.AddMachine);

		Assert.True(add.Enabled);
		Assert.Equal(TrayMenu.AddText, add.Text);
	}

	// Headings and dividers say something; they are not things to click. A machine's row is, because it is how
	// the user reaches what is known about that machine.
	[Fact]
	public void rows_that_only_describe_something_cannot_be_clicked()
	{
		var items = TrayMenu.Build(State("desktop", Peer("a1", "laptop")));

		Assert.All(items.Where(i => i.Kind is ETrayItemKind.Heading or ETrayItemKind.Separator), i => Assert.False(i.Enabled));
		Assert.True(Assert.Single(items, i => i.DeviceId == "a1").Enabled);
	}

	// The row shown when nothing has been added stands for no machine, so there is nothing for it to open.
	[Fact]
	public void the_row_that_stands_for_no_machine_cannot_be_clicked()
	{
		var items = TrayMenu.Build(State("desktop"));

		Assert.False(Assert.Single(items, i => i.Text == TrayMenu.NoneText).Enabled);
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	public void the_menu_never_shows_a_stray_divider(int paired)
	{
		var peers = Enumerable.Range(0, paired).Select(i => Peer($"a{i}", $"machine{i}")).ToArray();
		var items = TrayMenu.Build(State("desktop", peers));

		Assert.NotEqual(ETrayItemKind.Separator, items[0].Kind);
		Assert.NotEqual(ETrayItemKind.Separator, items[^1].Kind);
		for (var i = 1; i != items.Count; ++i)
			Assert.False(items[i].Kind == ETrayItemKind.Separator && items[i - 1].Kind == ETrayItemKind.Separator);
	}

	[Fact]
	public void the_hover_text_counts_the_machines_that_are_reachable()
	{
		var state = State("desktop", Peer("a1", "laptop"), Peer("b2", "shed")) with
		{
			Presence = new Dictionary<string, EPeerPresence> { ["a1"] = EPeerPresence.Connected },
		};

		Assert.Equal("Copilot Satelite — 1 of 2 connected", TrayMenu.Tip(state));
	}

	[Fact]
	public void the_hover_text_says_so_when_nothing_is_paired()
	{
		Assert.Equal("Copilot Satelite — no machines added yet", TrayMenu.Tip(State("desktop")));
	}

	// Windows quietly cuts a longer tip off, so it is kept inside the limit here where it can be seen.
	[Fact]
	public void the_hover_text_stays_within_what_windows_will_show()
	{
		var many = Enumerable.Range(0, 400).Select(i => Peer($"d{i:0000}", $"machine-{i}")).ToArray();

		var tip = TrayMenu.Tip(State("a-very-long-machine-name-indeed", many));

		Assert.True(tip.Length <= TrayMenu.TipLimit, $"tip was {tip.Length} characters");
	}

	private static PairedPeer Peer(string device_id, string name)
	{
		return new PairedPeer(device_id, new string('a', 64), name, new string('f', 64));
	}

	private static TrayState State(string machine, params PairedPeer[] peers)
	{
		return new TrayState
		{
			MachineName = machine,
			Version = "1.2.3",
			Peers = peers,
			Presence = new Dictionary<string, EPeerPresence>(),
		};
	}

	// --- Offering a session to a machine ---

	private static TrayItem ShareRow(TrayState state)
	{
		return TrayMenu.Build(state).Single(i => i.Kind == ETrayItemKind.ShareSession);
	}

	[Fact]
	public void Offering_a_session_needs_a_machine_to_offer_it_to()
	{
		var row = ShareRow(State("desktop"));

		Assert.False(row.Enabled);
		Assert.Equal(TrayMenu.NoMachineToShareWithText, row.Text);
		Assert.Null(row.Help);
	}

	[Fact]
	public void Offering_a_session_needs_a_session()
	{
		var row = ShareRow(State("desktop", Peer("laptop", "Laptop")));

		// The row stays clickable so it can explain how to connect a session.
		Assert.True(row.Enabled);
		Assert.Equal(TrayMenu.NoSessionsText, row.Text);
		Assert.Equal(TrayMenu.NoSessionsHelp(), row.Help);
	}

	// A missing machine is reported ahead of a missing session, because adding one is what a user does first.
	[Fact]
	public void With_neither_a_machine_nor_a_session_the_machine_is_what_is_asked_for()
	{
		var row = ShareRow(State("desktop") with { Sessions = [] });

		Assert.Equal(TrayMenu.NoMachineToShareWithText, row.Text);
	}

	[Fact]
	public void A_machine_and_a_connected_session_are_enough_to_offer_one()
	{
		var state = State("desktop", Peer("laptop", "Laptop")) with { Sessions = [Make.ConnectedSession()] };
		var row = ShareRow(state);

		Assert.True(row.Enabled);
		Assert.Equal("Let Laptop control a session…", row.Text);
	}

	// With more than one paired machine, naming one of them would suggest a choice that the dialog has not made yet.
	[Fact]
	public void With_several_machines_the_allow_control_row_does_not_name_one()
	{
		var state = State("desktop", Peer("laptop", "Laptop"), Peer("shed", "Shed")) with { Sessions = [Make.ConnectedSession()] };

		Assert.Equal($"Let {TrayMenu.AnotherMachineText} control a session…", ShareRow(state).Text);
	}

	[Fact]
	public void A_session_that_is_already_shared_cannot_be_offered_again()
	{
		var session = Make.ConnectedSession();
		var state = State("desktop", Peer("laptop", "Laptop")) with
		{
			Sessions = [session],
			Shares = [new Share("share-1", session.Session, "laptop", "Physics sandbox")],
		};

		var row = ShareRow(state);

		Assert.False(row.Enabled);
		Assert.Equal(TrayMenu.AllSessionsSharedText, row.Text);
	}

	[Fact]
	public void An_unshared_session_keeps_the_share_workflow_available()
	{
		var shared = Make.ConnectedSession();
		var available = Make.ConnectedSession();
		var state = State("desktop", Peer("laptop", "Laptop")) with
		{
			Sessions = [shared, available],
			Shares = [new Share("share-1", shared.Session, "laptop", "Physics sandbox")],
		};

		Assert.True(ShareRow(state).Enabled);
	}

	[Fact]
	public void An_offered_session_is_listed_with_the_machine_it_was_offered_to()
	{
		var session = Make.ConnectedSession();
		var state = State("desktop", Peer("laptop", "Laptop")) with
		{
			Sessions = [session],
			Shares = [new Share("share-1", session.Session, "laptop", "Physics sandbox")],
		};

		var row = TrayMenu.Build(state).Single(i => i.Kind == ETrayItemKind.SharedSession);
		Assert.Equal("Physics sandbox (Laptop)", row.Text);
		Assert.Equal(ETrayRowIcon.ControllableFromPeer, row.Icon);
		Assert.Equal("share-1", row.ShareId);
		Assert.Equal("laptop", row.DeviceId);
	}

	// A permission that is in use is shown differently from one that is only granted, so the user knows which session is being driven now.
	[Fact]
	public void A_session_being_controlled_says_so()
	{
		var session = Make.ConnectedSession();
		var state = State("desktop", Peer("laptop", "Laptop")) with
		{
			Sessions = [session],
			Shares = [new Share("share-1", session.Session, "laptop", "Physics sandbox")],
			ControlledShareIds = new HashSet<string> { "share-1" },
		};

		var row = TrayMenu.Build(state).Single(i => i.Kind == ETrayItemKind.SharedSession);
		Assert.Equal("Physics sandbox (Laptop)", row.Text);
		Assert.Equal(ETrayRowIcon.ControlledFromPeer, row.Icon);
	}

	// A local session driving a session elsewhere is listed by the remote session's name and the machine it runs on.
	[Fact]
	public void A_session_controlled_from_here_is_listed_with_its_machine()
	{
		var binding = new Binding("binding-1", "share-9", Make.Session(), Make.Session());
		var state = State("desktop", Peer("laptop", "Laptop")) with
		{
			Controlling = [new BindingRecord(binding, "laptop", "Physics sandbox", EBindingState.Active)],
		};

		var row = TrayMenu.Build(state).Single(i => i.Kind == ETrayItemKind.ControllingSession);
		Assert.Equal("Physics sandbox (Laptop)", row.Text);
		Assert.Equal(ETrayRowIcon.ControllingPeer, row.Icon);
		Assert.Equal("binding-1", row.BindingId);
		Assert.True(row.Enabled);
	}

	// A row that should not exist must be recognisable rather than plausible, so an offer to a machine that is
	// no longer listed names the identifier instead of inventing a name for it.
	[Fact]
	public void An_offer_to_a_machine_that_is_no_longer_listed_names_the_identifier()
	{
		var state = State("desktop", Peer("laptop", "Laptop")) with
		{
			Shares = [new Share("share-1", Make.Session(), "a-machine-that-is-gone", "Physics sandbox")],
		};

		var row = TrayMenu.Build(state).Single(i => i.Kind == ETrayItemKind.SharedSession);
		Assert.Equal("Physics sandbox (a-machine-that-is-gone)" + TrayMenu.SessionNotOpenSuffix, row.Text);
	}

	// A permission outlives its session so a restarted session can resume, but a row left by a closed or archived session must be
	// recognisable, so two sessions with the same name can be told apart and the stale one withdrawn.
	[Fact]
	public void An_offer_whose_session_is_not_open_says_so()
	{
		var open = Make.ConnectedSession();
		var state = State("desktop", Peer("laptop", "Laptop")) with
		{
			Sessions = [open],
			Shares =
			[
				new Share("share-1", open.Session, "laptop", "rylogic-code"),
				new Share("share-2", Make.Session(), "laptop", "rylogic-code"),
			],
		};

		var rows = TrayMenu.Build(state).Where(i => i.Kind == ETrayItemKind.SharedSession).ToDictionary(i => i.ShareId!, i => i.Text);
		Assert.Equal("rylogic-code (Laptop)", rows["share-1"]);
		Assert.Equal("rylogic-code (Laptop)" + TrayMenu.SessionNotOpenSuffix, rows["share-2"]);
	}

	// Offers settle into a fixed order so a row does not move out from under the pointer.
	[Fact]
	public void Offers_are_listed_in_a_settled_order()
	{
		var state = State("desktop", Peer("laptop", "Laptop")) with
		{
			Shares =
			[
				new Share("share-2", Make.Session(), "laptop", "Zebra"),
				new Share("share-1", Make.Session(), "laptop", "Apple"),
			],
		};

		var rows = TrayMenu.Build(state).Where(i => i.Kind == ETrayItemKind.SharedSession).Select(i => i.ShareId ?? "").ToArray();
		Assert.Equal(["share-1", "share-2"], rows);
	}

	// What is already offered is read before the row that offers more.
	[Fact]
	public void What_is_offered_is_listed_before_the_row_that_offers_a_session()
	{
		var state = State("desktop", Peer("laptop", "Laptop")) with
		{
			Sessions = [Make.ConnectedSession()],
			Shares = [new Share("share-1", Make.Session(), "laptop", "Physics sandbox")],
		};

		var items = TrayMenu.Build(state);
		var offered = items.ToList().FindIndex(i => i.Kind == ETrayItemKind.SharedSession);
		var offer = items.ToList().FindIndex(i => i.Kind == ETrayItemKind.ShareSession);
		Assert.True(offered < offer, "The offer row came before what is already offered.");
	}

	// --- Connecting to a session shared from another machine ---

	private static TrayItem ConnectRow(TrayState state)
	{
		return TrayMenu.Build(state).Single(i => i.Kind == ETrayItemKind.ConnectSession);
	}

	[Fact]
	public void The_connect_workflow_is_visible_when_no_offer_is_available()
	{
		var row = ConnectRow(State("desktop", Peer("laptop", "Laptop")));

		// The row stays clickable and explains, naming this machine as the other PC shows it.
		Assert.True(row.Enabled);
		Assert.Equal(TrayMenu.NoOffersText, row.Text);
		Assert.NotNull(row.Help);
		Assert.Contains("Let desktop control a session", row.Help.Text);
	}

	[Fact]
	public void A_remote_offer_enables_the_connect_workflow()
	{
		var state = State("desktop", Peer("laptop", "Laptop")) with
		{
			Presence = new Dictionary<string, EPeerPresence> { ["laptop"] = EPeerPresence.Connected },
			Offers = [new MachineOffer("share-1", "Physics sandbox", "laptop", "Laptop")],
		};

		var row = ConnectRow(state);

		Assert.True(row.Enabled);
		Assert.Null(row.Help);
		Assert.Equal("Control a session on Laptop…", row.Text);
	}

	// The command remains actionable so it can explain that a Copilot session must be opened first.
	[Fact]
	public void An_offer_can_be_opened_for_guidance_before_a_local_session_exists()
	{
		var state = State("desktop", Peer("laptop", "Laptop")) with
		{
			Offers = [new MachineOffer("share-1", "Physics sandbox", "laptop", "Laptop")],
			Sessions = [],
		};

		Assert.True(ConnectRow(state).Enabled);
	}

	// --- Starting a session on another machine ---

	private static TrayItem StartRow(TrayState state)
	{
		return TrayMenu.Build(state).Single(i => i.Kind == ETrayItemKind.StartRemoteSession);
	}

	[Fact]
	public void Starting_a_remote_session_needs_a_machine()
	{
		var row = StartRow(State("desktop"));

		Assert.False(row.Enabled);
		Assert.Equal(TrayMenu.NoMachineToStartOnText, row.Text);
	}

	[Fact]
	public void Starting_a_remote_session_names_the_machine_it_would_reach()
	{
		// The only paired machine.
		Assert.Equal("Start a session on Laptop…", StartRow(State("desktop", Peer("laptop", "Laptop"))).Text);

		// Several paired machines are chosen in the dialog, so none is named.
		var state = State("desktop", Peer("laptop", "Laptop"), Peer("tablet", "Tablet")) with
		{
			Presence = new Dictionary<string, EPeerPresence> { ["tablet"] = EPeerPresence.Connected },
		};
		Assert.True(StartRow(state).Enabled);
		Assert.Equal("Start a session on another machine…", StartRow(state).Text);
	}
}
