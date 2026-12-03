using CopilotSatelite.Core;

namespace CopilotSatelite.Tray;

// What is known about one paired machine, and the one destructive thing that can be done to it. Forgetting a
// machine is deliberately reached through this window rather than from the menu, so it cannot happen on a
// single stray click.
internal sealed class MachineForm : Form
{
	// True when the user asked for this machine to be forgotten. The window reports the decision rather than
	// carrying it out, so what is written stays with the part of the application that owns the store.
	public bool Forgotten { get; private set; }

	public MachineForm(PairedPeer peer, EPeerPresence presence)
	{
		Text = peer.DisplayName;
		Icon = TrayArtwork.Large();
		StartPosition = FormStartPosition.CenterScreen;
		ClientSize = new Size(440, 210);
		MinimizeBox = false;
		MaximizeBox = false;
		FormBorderStyle = FormBorderStyle.FixedDialog;

		var forget = new Button { Text = "Forget this machine", Dock = DockStyle.Bottom, Height = 32 };
		var close = new Button { Text = "Close", Dock = DockStyle.Bottom, Height = 32 };
		var detail = new Label
		{
			Dock = DockStyle.Fill,
			Padding = new Padding(12),
			Text = string.Join(
				Environment.NewLine + Environment.NewLine,
				$"Name: {peer.DisplayName}",
				$"State: {Presence(presence)}",

				// The key is shown in groups because the only thing a person can usefully do with it is compare
				// it with the other machine, and an unbroken run of hex cannot be compared by eye.
				$"Key: {Grouped(peer.Fingerprint)}"),
		};

		forget.Click += (_, _) => Confirm(peer);
		close.Click += (_, _) => Close();

		Controls.Add(detail);
		Controls.Add(forget);
		Controls.Add(close);
		CancelButton = close;
	}

	private void Confirm(PairedPeer peer)
	{
		var answer = MessageBox.Show(
			this,
			$"Forget \u201c{peer.DisplayName}\u201d?\n\nAnything it may control stops immediately, and the two machines have to be paired again before they can work together.",
			"Forget a machine",
			MessageBoxButtons.YesNo,
			MessageBoxIcon.Warning,
			MessageBoxDefaultButton.Button2);

		if (answer != DialogResult.Yes)
			return;

		Forgotten = true;
		DialogResult = DialogResult.OK;
		Close();
	}

	private static string Presence(EPeerPresence presence)
	{
		switch (presence)
		{
			case EPeerPresence.Connected:
			{
				return "Connected";
			}
			case EPeerPresence.Absent:
			{
				return "Not answering";
			}
			case EPeerPresence.NeverSeen:
			{
				return "Not seen since this machine started";
			}
			default:
			{
				throw new ArgumentOutOfRangeException(nameof(presence), presence, "Unknown presence.");
			}
		}
	}

	private static string Grouped(string fingerprint)
	{
		var groups = Enumerable
			.Range(0, (fingerprint.Length + 3) / 4)
			.Select(i => fingerprint.Substring(i * 4, Math.Min(4, fingerprint.Length - (i * 4))));
		return string.Join(" ", groups);
	}
}
