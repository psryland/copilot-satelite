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
	Quit,
	Separator,
}

// One row of the tray menu. DeviceId is set only on rows that stand for a machine.
public sealed record TrayItem(ETrayItemKind Kind, string Text, bool Enabled = true, string? DeviceId = null);

// Everything the menu is allowed to show. Presence is separate from the paired list because trust is
// remembered on disk while presence is only true for as long as this process has been running.
public sealed record TrayState
{
	public required string MachineName { get; init; }
	public required IReadOnlyList<PairedPeer> Peers { get; init; }
	public required IReadOnlyDictionary<string, EPeerPresence> Presence { get; init; }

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
	public const string QuitText = "Quit";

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

		// Offering to add a second machine while one is already being added would start a competing
		// announcement, so the row reports the flow instead of restarting it.
		items.Add(new TrayItem(ETrayItemKind.AddMachine, state.Adding ? AddingText : AddText, !state.Adding));
		items.Add(new TrayItem(ETrayItemKind.Quit, QuitText));
		return items;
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
