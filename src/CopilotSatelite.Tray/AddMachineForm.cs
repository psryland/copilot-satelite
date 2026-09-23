using System.Net;
using System.Net.Sockets;
using CopilotSatelite.Core;

namespace CopilotSatelite.Tray;

// The add-a-machine window. This machine announces itself, and accepts calls, for exactly as long as this window
// is open, which is why both are started here rather than when the application starts.
internal sealed class AddMachineForm : Form
{
	private readonly MachineIdentity m_identity;
	private readonly ListBox m_found = new() { Dock = DockStyle.Fill, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle };
	private readonly Label m_note = new();
	private readonly Label m_searching = new();
	private readonly Button m_pair = new() { Text = "Pair PCs", Enabled = false };
	private readonly System.Windows.Forms.Timer m_refresh = new() { Interval = 500 };
	private readonly CancellationTokenSource m_closing = new();
	private readonly MulticastChannel? m_channel;
	private readonly Discovery? m_discovery;
	private readonly TcpListener? m_listener;
	private readonly string? m_fault;
	private Beacon[] m_visible = [];
	private bool m_busy;

	// The machine that was added, if the two people agreed. The window reports it rather than writing it so that
	// what is kept stays the responsibility of the part of the application that owns the store.
	public PairedPeer? Added { get; private set; }

	public AddMachineForm(MachineIdentity identity)
	{
		m_identity = identity;

		DialogVisuals.Configure(this, "Add a PC", new Size(520, 430));
		m_found.Font = new Font("Segoe UI", 10F, FontStyle.Regular, GraphicsUnit.Point);
		m_found.ItemHeight = 26;

		var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
		var content = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			Padding = new Padding(24, 18, 24, 18),
			ColumnCount = 1,
			RowCount = 4,
		};
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 66F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 32F));
		content.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 34F));

		m_note.Dock = DockStyle.Fill;
		m_note.BackColor = DialogVisuals.Information;
		m_note.ForeColor = DialogVisuals.BodyText;
		m_note.Padding = new Padding(14, 10, 14, 10);
		m_note.TextAlign = ContentAlignment.MiddleLeft;
		m_note.Margin = new Padding(0, 0, 0, 10);

		m_searching.Dock = DockStyle.Fill;
		m_searching.Text = "Searching for nearby PCs...";
		m_searching.ForeColor = DialogVisuals.MutedText;
		m_searching.TextAlign = ContentAlignment.MiddleLeft;
		m_searching.Margin = new Padding(0, 8, 0, 0);

		content.Controls.Add(m_note, 0, 0);
		content.Controls.Add(DialogVisuals.FieldLabel("Nearby PCs"), 0, 1);
		content.Controls.Add(m_found, 0, 2);
		content.Controls.Add(m_searching, 0, 3);

		Controls.Add(content);
		Controls.Add(DialogVisuals.ActionBar(m_pair, cancel));
		Controls.Add(DialogVisuals.Header(
			"Add a PC",
			"Open this window on both PCs, then choose one below."));

		m_found.SelectedIndexChanged += (_, _) => Enable_pairing();
		m_found.DoubleClick += (_, _) => Pair_selected();
		m_pair.Click += (_, _) => Pair_selected();
		CancelButton = cancel;

		try
		{
			m_channel = new MulticastChannel();
			m_discovery = new Discovery(Announcement(), m_channel);

			// Whichever person clicks first does the calling, so this machine must be ready to be called for as
			// long as the other person can see it.
			m_listener = new TcpListener(IPAddress.Any, Protocol.PeerPort);
			m_listener.Start();
		}
		catch (Exception error)
		{
			// A machine with multicast or the port blocked is more use being told what went wrong than being
			// shown a window that cannot explain itself.
			m_fault = error.Message;
		}

		m_note.Text = m_fault is null
			? $"Visible to nearby PCs as \u201c{identity.DisplayName}\u201d."
			: $"This PC cannot be paired on this network.\n{m_fault}";

		if (m_fault != null)
		{
			m_note.BackColor = DialogVisuals.Error;
			m_searching.Text = "Discovery is unavailable.";
		}

		if (m_discovery != null)
			_ = m_discovery.RunAsync(m_closing.Token);

		if (m_listener != null)
			_ = Answer_calls();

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
		var visible = m_discovery?.Visible.ToArray() ?? [];
		var wanted = visible.Select(b => $"{b.DisplayName}  ({b.HostName})").ToArray();

		// Rewriting the list every tick would drop the selection under the user's hand, so it is only replaced
		// when what is on screen no longer matches what is out there.
		if (m_found.Items.Cast<string>().SequenceEqual(wanted))
			return;

		var chosen = m_found.SelectedItem as string;
		m_visible = visible;
		m_found.BeginUpdate();
		m_found.Items.Clear();
		m_found.Items.AddRange([.. wanted]);
		if (chosen != null)
			m_found.SelectedItem = chosen;

		m_found.EndUpdate();
		m_searching.Text = wanted.Length == 0
			? "Searching for nearby PCs..."
			: $"{wanted.Length} nearby PC{(wanted.Length == 1 ? "" : "s")} found";
		Enable_pairing();
	}

	// Calls the machine the user picked out of the list.
	private async void Pair_selected()
	{
		var chosen = m_found.SelectedIndex;
		if (m_busy || chosen < 0 || chosen >= m_visible.Length)
			return;

		var beacon = m_visible[chosen];
		Busy(true);
		try
		{
			using var attempt = await PairingLink.DialAsync(m_identity, beacon.HostName, beacon.Port, m_closing.Token);
			await Settle(attempt, beacon.DisplayName);
		}
		catch (Exception error) when (error is not OperationCanceledException)
		{
			Explain($"Could not pair with \u201c{beacon.DisplayName}\u201d.\n\n{error.Message}");
		}
		finally
		{
			Busy(false);
		}
	}

	// Takes calls from machines whose users picked this one, for as long as the window is open.
	private async Task Answer_calls()
	{
		while (!m_closing.IsCancellationRequested)
		{
			try
			{
				using var attempt = await PairingLink.AnswerAsync(m_listener!, m_identity, m_closing.Token);

				// The call is answered off the user interface thread, and everything from here on puts a
				// question to the person sitting in front of this window.
				await (Task)Invoke(() => Answer(attempt));
			}
			catch (OperationCanceledException)
			{
				return;
			}
			catch (Exception)
			{
				// One failed call says nothing about the next, and the usual cause is the other person closing
				// their window part way through. The window stays open and keeps listening.
			}
		}
	}

	private async Task Answer(PairingAttempt attempt)
	{
		Busy(true);
		try
		{
			await Settle(attempt, "the machine calling this one");
		}
		finally
		{
			Busy(false);
		}
	}

	// Puts the code in front of the person and tells the other machine what they said.
	private async Task Settle(PairingAttempt attempt, string other)
	{
		// Two machines that cannot be told apart have nothing for a code to distinguish, and the ceremony has
		// already settled itself by this point.
		if (attempt.State is EPairingState.Refused)
		{
			Explain("That machine could not be told apart from this one, so there is nothing to confirm.");
			return;
		}

		var answer = MessageBox.Show(
			this,
			$"Does {other} show this same number?\n\n{attempt.Code}",
			"Add a machine",
			MessageBoxButtons.YesNo,
			MessageBoxIcon.Question);

		var state = await attempt.SettleAsync(answer == DialogResult.Yes, m_closing.Token);
		if (state is EPairingState.Paired && attempt.Result != null)
		{
			Added = attempt.Result;
			DialogResult = DialogResult.OK;
			Close();
			return;
		}

		Explain(answer == DialogResult.Yes
			? "The other machine did not agree, so nothing was added."
			: "Nothing was added.");
	}

	// Pairing takes both machines' full attention, so nothing else may be started while one is under way.
	private void Busy(bool busy)
	{
		m_busy = busy;
		m_found.Enabled = !busy;
		m_pair.Text = busy ? "Pairing..." : "Pair PCs";
		UseWaitCursor = busy;
		Enable_pairing();
	}

	private void Enable_pairing()
	{
		m_pair.Enabled = !m_busy && m_found.SelectedIndex >= 0;
	}

	private void Explain(string message)
	{
		MessageBox.Show(this, message, "Add a machine", MessageBoxButtons.OK, MessageBoxIcon.Information);
	}

	protected override void OnFormClosed(FormClosedEventArgs e)
	{
		// Closing the window is what stops this machine announcing itself and accepting calls, so both must
		// actually stop.
		m_refresh.Stop();
		m_closing.Cancel();
		m_listener?.Stop();
		base.OnFormClosed(e);
	}

	protected override void Dispose(bool disposing)
	{
		if (disposing)
		{
			m_refresh.Dispose();
			m_closing.Dispose();
			m_channel?.Dispose();
			m_listener?.Dispose();
		}

		base.Dispose(disposing);
	}
}
