using CopilotSatelite.Core;

namespace CopilotSatelite.Tray;

// Offering one connected session to one paired machine.
//
// A session is identified only by the ids its runtime gave it, which are not meaningful to a person, so the
// current Copilot title is shown alongside the source machine. The ids are still shown, because with more than
// one session connected they are the only way to distinguish duplicate or missing titles.
internal sealed class ShareForm : Form
{
	private readonly ComboBox m_sessions;
	private readonly ComboBox m_machines;
	private readonly TextBox m_label;
	private readonly string m_machine_name;

	// What the user agreed to, or null if they did not. The window reports the decision rather than carrying
	// it out, so what is granted stays with the part of the application that owns the grants.
	public (SessionRef worker, string device_id, string label)? Offer { get; private set; }

	public ShareForm(IReadOnlyList<ConnectedSession> sessions, IReadOnlyList<PairedPeer> machines, string machine_name)
	{
		// The offer name belongs to the source session and source machine rather than to the destination.
		ArgumentException.ThrowIfNullOrWhiteSpace(machine_name);
		m_machine_name = machine_name;
		DialogVisuals.Configure(this, "Share a session", new Size(520, 430));

		m_sessions = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
		m_machines = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
		m_label = new TextBox { ReadOnly = true };
		DialogVisuals.StyleField(m_sessions);
		DialogVisuals.StyleField(m_machines);
		DialogVisuals.StyleField(m_label);

		foreach (var session in sessions
			.OrderBy(session => session.DisplayName, StringComparer.OrdinalIgnoreCase)
			.ThenBy(session => session.Session.SessionId, StringComparer.Ordinal))
			m_sessions.Items.Add(new SessionChoice(session));

		foreach (var machine in machines)
			m_machines.Items.Add(new MachineChoice(machine));

		m_sessions.SelectedIndex = 0;
		m_machines.SelectedIndex = 0;

		// The shared name follows the selected Copilot session instead of asking the user to maintain a second name.
		m_sessions.SelectedIndexChanged += (_, _) => RefreshLabel();
		RefreshLabel();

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
		// Recompute at acceptance so the returned value cannot lag behind the selected session.
		var session = (SessionChoice)m_sessions.SelectedItem!;
		var machine = (MachineChoice)m_machines.SelectedItem!;
		Offer = (session.Session, machine.Peer.DeviceId, SharedSessionNames.Format(session.DisplayName, m_machine_name));
		DialogResult = DialogResult.OK;
		Close();
	}

	// Shows the exact derived name that the destination machine will receive.
	private void RefreshLabel()
	{
		// Selection is established before this handler is attached, but retaining the guard keeps construction safe.
		if (m_sessions.SelectedItem is not SessionChoice session)
			return;

		m_label.Text = SharedSessionNames.Format(session.DisplayName, m_machine_name);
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
