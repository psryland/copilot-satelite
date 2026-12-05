namespace CopilotSatelite.Core;

// What can honestly be said about a machine from here.
public enum EPeerPresence
{
	// Added, but it has not answered once since this machine started.
	NeverSeen,

	// It has been reached before and is not answering at the moment.
	Absent,

	// A link to it is open now.
	Connected,
}

public enum ETrayItemKind
{
	Heading,
	Peer,
	AddMachine,
	RelaySettings,
	SharedSession,
	ShareSession,
	ControllingSession,
	ConnectSession,
	StartRemoteSession,
	Version,
	Quit,
	Separator,
}

// The direction marker shown beside a session row, so who controls whom can be read at a glance.
public enum ETrayRowIcon
{
	None,

	// A session on this machine that another machine is controlling now.
	ControlledFromPeer,

	// A session on this machine that another machine may control but is not controlling now.
	ControllableFromPeer,

	// A session on another machine that a session on this machine is controlling.
	ControllingPeer,
}

// An explanation shown in place of a row's action, for a row that cannot act yet but whose missing step the user can take.
public sealed record TrayHelp(string Title, string Text);

// One row of the tray menu. DeviceId is set only on rows that stand for a machine, ShareId only on rows
// that stand for a session offered to one, and BindingId only on rows for a session this machine controls.
// A row with Help shows that explanation when clicked instead of doing its action.
public sealed record TrayItem(ETrayItemKind Kind, string Text, bool Enabled = true, string? DeviceId = null, string? ShareId = null, string? BindingId = null, ETrayRowIcon Icon = ETrayRowIcon.None, TrayHelp? Help = null);

// Everything the menu is allowed to show. Presence is separate from the paired list because trust is
// remembered on disk while presence is only true for as long as this process has been running.
public sealed record TrayState
{
	public required string MachineName { get; init; }

	// The version of Satelite running on this machine, such as "0.10.1".
	public required string Version { get; init; }
	public required IReadOnlyList<PairedPeer> Peers { get; init; }
	public required IReadOnlyDictionary<string, EPeerPresence> Presence { get; init; }

	// The sessions connected to this machine's bridge right now, which are the ones that can be offered.
	public IReadOnlyList<ConnectedSession> Sessions { get; init; } = [];

	// The sessions another machine has been allowed to control.
	public IReadOnlyList<Share> Shares { get; init; } = [];

	// The shares that another machine's session is actively controlling now, as opposed to merely being allowed to.
	public IReadOnlySet<string> ControlledShareIds { get; init; } = new HashSet<string>();

	// The active bindings through which a session on this machine controls a session on another machine.
	public IReadOnlyList<BindingRecord> Controlling { get; init; } = [];

	// Offers currently available from the connected paired machines.
	public IReadOnlyList<MachineOffer> Offers { get; init; } = [];

	// True only while the add-a-machine window is open, which is also the only time this machine announces itself.
	public bool Adding { get; init; }
}

// Builds the tray menu. This is deliberately separate from the window that shows it so the rules about what
// the user is told can be stated and checked without starting a user interface.
public static class TrayMenu
{
	public const string AddText = "Add a machine…";
	public const string AddingText = "Adding a machine…";
	public const string NoneText = "No machines added yet";
	public const string NoOffersText = "No sessions offered by another PC — how do I get one?";
	public const string NoSessionsText = "No Copilot sessions connected — how do I connect one?";
	public const string AllSessionsSharedText = "All connected sessions can already be controlled";
	public const string SessionNotOpenSuffix = " — session not open";
	public const string NoMachineToShareWithText = "Add a machine before letting it control a session";

	// Used in place of a machine name when more than one machine could be meant.
	public const string AnotherMachineText = "another machine";
	public const string RelayText = "Relay settings…";
	public const string NoMachineToStartOnText = "Add a machine before starting a session on it";
	public const string QuitText = "Quit";

	// The row that names the running version.
	public static string VersionText(string version)
	{
		return $"Copilot Satelite v{version}";
	}

	// Windows silently truncates a longer tray tip. Nothing of variable length goes into the tip, so it stays
	// well inside this by construction; the limit is stated so a later addition can be checked against it.
	public const int TipLimit = 63;

	public static IReadOnlyList<TrayItem> Build(TrayState state)
	{
		ArgumentNullException.ThrowIfNull(state);

		var items = new List<TrayItem>
		{
			new(ETrayItemKind.Heading, $"This machine: {state.MachineName}", Enabled: false),
			new(ETrayItemKind.Separator, string.Empty, Enabled: false),
		};

		// Machines are listed in a settled order so a row does not move out from under the pointer when one
		// of them connects or drops.
		var ordered = state.Peers
			.OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
			.ThenBy(p => p.DeviceId, StringComparer.Ordinal);

		// The placeholder is not a machine, so it cannot be acted on the way a real row can.
		if (state.Peers.Count == 0)
			items.Add(new TrayItem(ETrayItemKind.Peer, NoneText, Enabled: false));

		// A machine's row opens what is known about it, which is also where it can be forgotten. Putting the
		// destructive action behind the row rather than in the menu keeps it out of reach of a stray click.
		foreach (var peer in ordered)
			items.Add(new TrayItem(ETrayItemKind.Peer, Describe(peer, PresenceOf(state, peer.DeviceId)), Enabled: true, peer.DeviceId));

		items.Add(new TrayItem(ETrayItemKind.Separator, string.Empty, Enabled: false));

		// What other machines may control comes before the row that allows more, so the standing state is read first
		// and the action last. Each row opens what the permission is, which is also where it can be withdrawn.
		foreach (var share in state.Shares.OrderBy(s => s.Label, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.ShareId, StringComparer.Ordinal))
		{
			// The icon says whether control is in use now, so the text only names the session and the machine. A session that is
			// not open here cannot do any work, which is said so a row left behind by a closed or archived session can be withdrawn.
			var icon = state.ControlledShareIds.Contains(share.ShareId) ? ETrayRowIcon.ControlledFromPeer : ETrayRowIcon.ControllableFromPeer;
			var text = Describe(share.Label, MachineName(state, share.PeerDeviceId));
			if (!state.Sessions.Any(session => session.Session == share.Worker))
				text += SessionNotOpenSuffix;

			items.Add(new TrayItem(ETrayItemKind.SharedSession, text, Enabled: true, share.PeerDeviceId, share.ShareId, Icon: icon));
		}

		// Allowing control is disabled with the reason in the row rather than hidden, so a user looking for it finds
		// out what is missing instead of concluding the feature is not there.
		// A missing session is the one reason the user can fix from here, so that row stays clickable and explains how.
		var (can_share, why_not, share_help) = CanShare(state);
		items.Add(new TrayItem(ETrayItemKind.ShareSession, can_share ? AllowControlText(state) : why_not, can_share || share_help != null, Help: share_help));

		items.Add(new TrayItem(ETrayItemKind.Separator, string.Empty, Enabled: false));

		// Sessions this machine controls come before the row that takes control of more, matching the section above.
		// Each row stops that control when clicked.
		foreach (var record in state.Controlling.OrderBy(r => r.WorkerLabel, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Binding.BindingId, StringComparer.Ordinal))
			items.Add(new TrayItem(ETrayItemKind.ControllingSession, Describe(record.WorkerLabel, MachineName(state, record.PeerDeviceId)), Enabled: true, record.PeerDeviceId, BindingId: record.Binding.BindingId, Icon: ETrayRowIcon.ControllingPeer));

		// Taking control is visible even when nothing is offered, so users looking for it learn where it will appear
		// instead of needing to know about the extension's tools. With no offer, clicking it explains how to get one.
		var has_offers = state.Offers.Count != 0;
		items.Add(new TrayItem(ETrayItemKind.ConnectSession, has_offers ? TakeControlText(state) : NoOffersText, Enabled: true, Help: has_offers ? null : NoOffersHelp(state)));

		// Starting a new session there needs only a paired machine; whether it can be reached is found out when the row is used.
		var can_start = state.Peers.Count != 0;
		items.Add(new TrayItem(ETrayItemKind.StartRemoteSession, can_start ? StartRemoteText(state) : NoMachineToStartOnText, can_start));
		items.Add(new TrayItem(ETrayItemKind.Separator, string.Empty, Enabled: false));

		// Offering to add a second machine while one is already being added would start a competing
		// announcement, so the row reports the flow instead of restarting it.
		items.Add(new TrayItem(ETrayItemKind.AddMachine, state.Adding ? AddingText : AddText, !state.Adding));

		// The relay is only for machines on other networks, so its settings sit with adding machines rather than up front.
		items.Add(new TrayItem(ETrayItemKind.RelaySettings, RelayText, !state.Adding));
		items.Add(new TrayItem(ETrayItemKind.Separator, string.Empty, Enabled: false));

		// The version sits beside Quit, out of the way, so the user can check it when comparing machines or reporting a problem.
		items.Add(new TrayItem(ETrayItemKind.Version, VersionText(state.Version), Enabled: false));
		items.Add(new TrayItem(ETrayItemKind.Quit, QuitText));
		return items;
	}

	// Whether a session can be offered at all, and if not, the reason to show in its place and any help for fixing it.
	// A missing machine is reported ahead of a missing session because adding one is what a user does first.
	private static (bool can_share, string why_not, TrayHelp? help) CanShare(TrayState state)
	{
		if (state.Peers.Count == 0)
			return (false, NoMachineToShareWithText, null);

		if (state.Sessions.Count == 0)
			return (false, NoSessionsText, NoSessionsHelp());

		if (state.Sessions.All(session => state.Shares.Any(share => share.Worker == session.Session)))
			return (false, AllSessionsSharedText, null);

		return (true, string.Empty, null);
	}

	// The row that lets a paired machine control one of this machine's sessions. It names the machine whenever only one could be meant.
	public static string AllowControlText(TrayState state)
	{
		// A single paired machine is the only one that can be meant.
		ArgumentNullException.ThrowIfNull(state);
		var machine = state.Peers.Count == 1 ? state.Peers[0].DisplayName : AnotherMachineText;
		return $"Let {machine} control a session…";
	}

	// The row that takes control of a session offered by a connected machine. It names that machine when all offers come from one.
	public static string TakeControlText(TrayState state)
	{
		// Each offer records the machine it came from.
		ArgumentNullException.ThrowIfNull(state);
		var sources = state.Offers.Select(o => o.PeerDeviceId).Distinct(StringComparer.Ordinal).Count();
		var machine = sources == 1 ? state.Offers[0].PeerName : AnotherMachineText;
		return $"Control a session on {machine}…";
	}

	// The row that starts a new session on a paired machine and controls it from here. It names the machine when only one is paired.
	public static string StartRemoteText(TrayState state)
	{
		// The dialog lets the user choose among several paired machines, so only a single one is named here.
		ArgumentNullException.ThrowIfNull(state);
		var machine = state.Peers.Count == 1 ? state.Peers[0].DisplayName : AnotherMachineText;
		return $"Start a session on {machine}…";
	}

	// Explains how a Copilot session connects to this machine's Satelite.
	public static TrayHelp NoSessionsHelp()
	{
		// A session connects only when it starts while the tray is running, which is the step users miss.
		return new TrayHelp(
			"Connect a Copilot session",
			"A Copilot session connects to Copilot Satelite when the session starts, and only if Satelite is already running.\n\n" +
			"To connect one, start a new Copilot session, or close and reopen an existing one. It appears here within a few seconds.\n\n" +
			"Sessions that started before Satelite was running, installed or updated are not connected.");
	}

	// Explains how another machine offers one of its sessions to this machine.
	public static TrayHelp NoOffersHelp(TrayState state)
	{
		// The offer is made on the other machine, so the steps name this machine as it appears there.
		ArgumentNullException.ThrowIfNull(state);
		return new TrayHelp(
			"Control a session on another PC",
			"The other PC must first allow one of its sessions to be controlled from here.\n\n" +
			$"On the other PC, right-click the Copilot Satelite tray icon, choose \u201cLet {state.MachineName} control a session\u2026\u201d, and pick a session. " +
			"It then appears here within a few seconds.\n\n" +
			"If that row is not available on the other PC, it has no connected Copilot session yet. Start or restart one there first.");
	}

	// A session row's text: the session's name, then the other machine involved in its control.
	private static string Describe(string session_name, string machine_name)
	{
		return $"{session_name} ({machine_name})";
	}

	// A paired machine's display name. A machine that has been forgotten should have taken its permissions with it,
	// so naming the identifier rather than inventing a name makes a row that should not exist recognisable instead of plausible.
	private static string MachineName(TrayState state, string device_id)
	{
		return state.Peers.FirstOrDefault(p => p.DeviceId == device_id)?.DisplayName ?? device_id;
	}

	// The hover text. It says how many machines are reachable rather than naming one, because a name long
	// enough to be useful would not survive the length limit.
	public static string Tip(TrayState state)
	{
		ArgumentNullException.ThrowIfNull(state);

		var text = state.Peers.Count == 0
			? "Copilot Satelite — no machines added yet"
			: $"Copilot Satelite — {state.Peers.Count(p => PresenceOf(state, p.DeviceId) == EPeerPresence.Connected)} of {state.Peers.Count} connected";
		return text;
	}

	// A machine missing from the presence map has not been heard from, which is the same as never seen.
	private static EPeerPresence PresenceOf(TrayState state, string device_id)
	{
		return state.Presence.TryGetValue(device_id, out var presence) ? presence : EPeerPresence.NeverSeen;
	}

	private static string Describe(PairedPeer peer, EPeerPresence presence)
	{
		switch (presence)
		{
			case EPeerPresence.Connected:
			{
				return $"{peer.DisplayName} — connected";
			}
			case EPeerPresence.Absent:
			{
				return $"{peer.DisplayName} — not answering";
			}
			case EPeerPresence.NeverSeen:
			{
				return $"{peer.DisplayName} — not seen yet";
			}
			default:
			{
				throw new ArgumentOutOfRangeException(nameof(presence), presence, "Unknown presence.");
			}
		}
	}
}
