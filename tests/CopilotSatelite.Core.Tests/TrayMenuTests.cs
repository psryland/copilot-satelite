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
		return new PairedPeer(device_id, new string('a', 64), name);
	}

	private static TrayState State(string machine, params PairedPeer[] peers)
	{
		return new TrayState
		{
			MachineName = machine,
			Peers = peers,
			Presence = new Dictionary<string, EPeerPresence>(),
		};
	}
}
