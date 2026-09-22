using System.Net;
using CopilotSatelite.Core;

namespace CopilotSatelite.Tray;

// The add-a-machine window. This machine announces itself for exactly as long as this window is open, which is
// why the announcement is started here rather than when the application starts.
internal sealed class AddMachineForm : Form
{
	private readonly MachineIdentity m_identity;
	private readonly ListBox m_found = new() { Dock = DockStyle.Fill, IntegralHeight = false };
	private readonly Label m_note = new() { Dock = DockStyle.Top, Height = 48, Padding = new Padding(8, 8, 8, 0) };
	private readonly System.Windows.Forms.Timer m_refresh = new() { Interval = 500 };
	private readonly CancellationTokenSource m_closing = new();
	private readonly MulticastChannel? m_channel;
	private readonly Discovery? m_discovery;
	private readonly string? m_fault;

	public AddMachineForm(MachineIdentity identity)
	{
		m_identity = identity;

		Text = "Add a machine";
		Icon = TrayArtwork.Large();
		StartPosition = FormStartPosition.CenterScreen;
		ClientSize = new Size(420, 300);
		MinimizeBox = false;
		MaximizeBox = false;
		FormBorderStyle = FormBorderStyle.FixedDialog;

		Controls.Add(m_found);
		Controls.Add(m_note);

		try
		{
			m_channel = new MulticastChannel();
			m_discovery = new Discovery(Announcement(), m_channel);
		}
		catch (Exception error)
		{
			// A machine with multicast blocked can still be added by name, so this explains itself rather than
			// failing to open.
			m_fault = error.Message;
		}

		m_note.Text = m_fault is null
			? $"Open this window on the other machine too.\nThis machine is announcing itself as \u201c{identity.DisplayName}\u201d."
			: $"This machine cannot announce itself on this network.\n{m_fault}";

		if (m_discovery != null)
			_ = m_discovery.RunAsync(m_closing.Token);

		m_refresh.Tick += (_, _) => Refresh_list();
		m_refresh.Start();
		Refresh_list();
	}

	// What this machine says about itself. The fingerprint is a hint only: the one that decides the code is the
	// certificate seen in the handshake, so a machine lying here gets a code that does not match the other screen.
	private Beacon Announcement()
	{
		return new Beacon
		{
			Version = Protocol.Version,
			DeviceId = m_identity.DeviceId,
			DisplayName = m_identity.DisplayName,
			HostName = Dns.GetHostName(),
			Port = Protocol.PeerPort,
			Fingerprint = m_identity.Fingerprint,
		};
	}

	private void Refresh_list()
	{
		var visible = m_discovery?.Visible ?? [];
		var wanted = visible.Select(b => $"{b.DisplayName}  ({b.HostName})").ToArray();

		// Rewriting the list every tick would drop the selection under the user's hand, so it is only replaced
		// when what is on screen no longer matches what is out there.
		if (m_found.Items.Cast<string>().SequenceEqual(wanted))
			return;

		var chosen = m_found.SelectedItem as string;
		m_found.BeginUpdate();
		m_found.Items.Clear();
		m_found.Items.AddRange([.. wanted]);
		if (chosen != null)
			m_found.SelectedItem = chosen;

		m_found.EndUpdate();
	}

	protected override void OnFormClosed(FormClosedEventArgs e)
	{
		// Closing the window is what stops this machine announcing itself, so it must actually stop.
		m_refresh.Stop();
		m_closing.Cancel();
		base.OnFormClosed(e);
	}

	protected override void Dispose(bool disposing)
	{
		if (disposing)
		{
			m_refresh.Dispose();
			m_closing.Dispose();
			m_channel?.Dispose();
		}

		base.Dispose(disposing);
	}
}
