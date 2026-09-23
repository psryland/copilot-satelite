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
		DialogVisuals.Configure(this, "Share a session", new Size(520, 430));

		m_sessions = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
		m_machines = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
		m_label = new TextBox();
		DialogVisuals.StyleField(m_sessions);
		DialogVisuals.StyleField(m_machines);
		DialogVisuals.StyleField(m_label);

		foreach (var session in sessions)
			m_sessions.Items.Add(new SessionChoice(session));

		foreach (var machine in machines)
			m_machines.Items.Add(new MachineChoice(machine));

		m_sessions.SelectedIndex = 0;
		m_machines.SelectedIndex = 0;

		// A label is suggested rather than demanded, because the common case is one machine offering its one
		// session and being made to invent a name for it is friction with nothing behind it.
		m_label.Text = $"{Environment.MachineName} session";

		var share = new Button { Text = "Share session" };
		var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };

		share.Click += (_, _) => Agree();

		// A regular field grid keeps labels and inputs aligned while allowing Windows to scale the dialog for DPI.
		var content = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			Padding = new Padding(24, 18, 24, 18),
			ColumnCount = 1,
			RowCount = 7,
		};
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 24F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 47F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 24F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 47F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 24F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 47F));
		content.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
		content.Controls.Add(DialogVisuals.FieldLabel("Session to share"), 0, 0);
		content.Controls.Add(m_sessions, 0, 1);
		content.Controls.Add(DialogVisuals.FieldLabel("Share with"), 0, 2);
		content.Controls.Add(m_machines, 0, 3);
		content.Controls.Add(DialogVisuals.FieldLabel("Name shown on the other PC"), 0, 4);
		content.Controls.Add(m_label, 0, 5);
		content.Controls.Add(
			DialogVisuals.InformationPanel("The other PC can send work to this session and see its replies until you stop sharing."),
			0,
			6);

		Controls.Add(content);
		Controls.Add(DialogVisuals.ActionBar(share, cancel));
		Controls.Add(DialogVisuals.Header(
			"Share a session",
			"Choose what to share, who can use it, and the name they will see."));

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
			var display_id = id.Length <= 12 ? id : id[..12];
			return $"Session {display_id}";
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
