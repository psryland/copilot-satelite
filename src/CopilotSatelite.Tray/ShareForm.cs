using CopilotSatelite.Core;

namespace CopilotSatelite.Tray;

// Offering one connected session to one paired machine.
//
// A session is identified only by the ids its runtime gave it, which are not meaningful to a person, so the
// label typed here is what the other machine displays. The ids are still shown, because with more than one
// session connected they are the only way to tell which is which.
internal sealed class ShareForm : Form
{
	private readonly ComboBox m_sessions;
	private readonly ComboBox m_machines;
	private readonly TextBox m_label;

	// What the user agreed to, or null if they did not. The window reports the decision rather than carrying
	// it out, so what is granted stays with the part of the application that owns the grants.
	public (SessionRef worker, string device_id, string label)? Offer { get; private set; }

	public ShareForm(IReadOnlyList<SessionRef> sessions, IReadOnlyList<PairedPeer> machines)
	{
		Text = "Share a session";
		Icon = TrayArtwork.Large();
		StartPosition = FormStartPosition.CenterScreen;
		ClientSize = new Size(460, 250);
		MinimizeBox = false;
		MaximizeBox = false;
		FormBorderStyle = FormBorderStyle.FixedDialog;

		m_sessions = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
		m_machines = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
		m_label = new TextBox { Dock = DockStyle.Top };

		foreach (var session in sessions)
			m_sessions.Items.Add(new SessionChoice(session));

		foreach (var machine in machines)
			m_machines.Items.Add(new MachineChoice(machine));

		m_sessions.SelectedIndex = 0;
		m_machines.SelectedIndex = 0;

		// A label is suggested rather than demanded, because the common case is one machine offering its one
		// session and being made to invent a name for it is friction with nothing behind it.
		m_label.Text = $"{Environment.MachineName} session";

		var share = new Button { Text = "Share", Dock = DockStyle.Bottom, Height = 32 };
		var cancel = new Button { Text = "Cancel", Dock = DockStyle.Bottom, Height = 32 };

		share.Click += (_, _) => Agree();
		cancel.Click += (_, _) => Close();

		// Docked controls stack against the edge in the order they are added, so these are added bottom-up to
		// read top-down.
		Controls.Add(new Label { Dock = DockStyle.Fill, Padding = new Padding(4, 12, 4, 4), Text = "The other machine sees the name you give it here. It can send work to this session and see the replies until you stop sharing." });
		Controls.Add(m_label);
		Controls.Add(new Label { Dock = DockStyle.Top, Height = 20, Text = "Call it" });
		Controls.Add(m_machines);
		Controls.Add(new Label { Dock = DockStyle.Top, Height = 20, Text = "Share with" });
		Controls.Add(m_sessions);
		Controls.Add(new Label { Dock = DockStyle.Top, Height = 20, Text = "Session" });
		Controls.Add(share);
		Controls.Add(cancel);

		AcceptButton = share;
		CancelButton = cancel;
	}

	private void Agree()
	{
		var label = m_label.Text.Trim();
		if (label.Length == 0)
		{
			// An unnamed offer would appear on the other machine as a blank row, which is worse than being
			// asked for a name.
			MessageBox.Show(this, "Give the session a name so you can recognise it on the other machine.", "Share a session", MessageBoxButtons.OK, MessageBoxIcon.Information);
			return;
		}

		var session = (SessionChoice)m_sessions.SelectedItem!;
		var machine = (MachineChoice)m_machines.SelectedItem!;
		Offer = (session.Session, machine.Peer.DeviceId, label);
		DialogResult = DialogResult.OK;
		Close();
	}

	// The list shows a shortened id because the whole thing is too long to read and only has to be enough to
	// tell two connected sessions apart.
	private sealed class SessionChoice(SessionRef session)
	{
		public SessionRef Session { get; } = session;

		public override string ToString()
		{
			var id = Session.SessionId;
			return id.Length <= 12 ? id : id[..12];
		}
	}

	private sealed class MachineChoice(PairedPeer peer)
	{
		public PairedPeer Peer { get; } = peer;

		public override string ToString()
		{
			return Peer.DisplayName;
		}
	}
}
