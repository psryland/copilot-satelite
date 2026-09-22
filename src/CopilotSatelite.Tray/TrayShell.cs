using CopilotSatelite.Core;

namespace CopilotSatelite.Tray;

// The tray icon and its menu. This owns what the user sees; the rules about what the menu may say live in
// TrayMenu so they can be checked without starting a user interface.
internal sealed class TrayShell : IDisposable
{
	private readonly NotifyIcon m_icon;
	private readonly MachineStore m_store;
	private readonly MachineIdentity m_identity;
	private readonly BridgeService m_bridge;
	private readonly CancellationTokenSource m_running = new();
	private List<PairedPeer> m_peers;
	private bool m_adding;

	public TrayShell()
	{
		m_store = new MachineStore(Folder());
		m_identity = m_store.LoadOrCreate();
		m_peers = [.. m_store.LoadPeers()];

		// The bridge runs inside this process, so it starts when the icon appears and dies with it. A machine
		// that is not running its tray application is simply a machine that is not available.
		m_bridge = new BridgeService(m_identity, new Store(Path.Combine(Folder(), "bridge.db")), m_peers, PipeName);
		m_bridge.PresenceChanged += On_presence_changed;
		_ = m_bridge.RunAsync(m_running.Token);

		m_icon = new NotifyIcon
		{
			Icon = TrayArtwork.Small(),
			Visible = true,
			ContextMenuStrip = new ContextMenuStrip(),
		};

		// The menu is rebuilt as it opens because presence changes while it is closed, and a menu describing a
		// machine that dropped a minute ago would be worse than none.
		m_icon.ContextMenuStrip.Opening += (_, _) => Rebuild();
		Rebuild();
	}

	// The local endpoint session extensions connect to. It is per-user rather than per-machine because the
	// bridge serves only the account it runs in.
	public static string PipeName => $"CopilotSatelite.{Environment.UserName}";

	// Where this machine's identity and the machines it trusts are kept.
	public static string Folder()
	{
		return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CopilotSatelite");
	}

	public void Dispose()
	{
		// Stopping the bridge before the icon goes means the paired machine sees the link close rather than
		// waiting for a connection that is never coming back.
		m_running.Cancel();
		m_bridge.PresenceChanged -= On_presence_changed;
		m_bridge.Dispose();
		m_running.Dispose();

		// The icon lingers in the notification area until the shell is told the process has gone.
		m_icon.Visible = false;
		m_icon.Dispose();
	}

	// The bridge reports presence from whichever task noticed the change, so the update is moved to the thread
	// that owns the icon before anything is touched.
	private void On_presence_changed()
	{
		if (m_icon.ContextMenuStrip is { IsHandleCreated: true } menu)
			menu.BeginInvoke(Rebuild);
	}

	private TrayState State()
	{
		return new TrayState
		{
			MachineName = m_identity.DisplayName,
			Peers = m_peers,
			Presence = m_bridge.Presence(),
			Sessions = [.. m_bridge.Sessions],
			Shares = [.. m_bridge.Shares],
			Adding = m_adding,
		};
	}

	// Offers a session to a machine. The bridge decides whether the offer is allowed, so a session that
	// disconnects between the menu opening and the window closing is refused rather than half granted.
	private void ShareSession()
	{
		var sessions = m_bridge.Sessions.ToArray();
		var machines = m_peers.ToArray();
		if (sessions.Length == 0 || machines.Length == 0)
			return;

		using var window = new ShareForm(sessions, machines);
		window.ShowDialog();
		if (window.Offer is not { } offer)
			return;

		try
		{
			m_bridge.Share(offer.worker, offer.device_id, offer.label);
		}
		catch (ProtocolException error)
		{
			MessageBox.Show(
				$"That session could not be shared.\n\n{error.Message}",
				"Copilot Satelite",
				MessageBoxButtons.OK,
				MessageBoxIcon.Warning);
		}

		Rebuild();
	}

	// Withdraws an offer. It is confirmed because the other machine may be part way through work that this
	// stops, and the row it is reached from is a single click away.
	private async void StopSharing(string share_id, string description)
	{
		var answer = MessageBox.Show(
			$"Stop sharing \u201c{description}\u201d?\n\nAnything the other machine is doing through it stops, and it has to be shared again before that machine can send more work.",
			"Stop sharing",
			MessageBoxButtons.YesNo,
			MessageBoxIcon.Warning,
			MessageBoxDefaultButton.Button2);

		if (answer == DialogResult.Yes)
		{
			try
			{
				await m_bridge.UnshareAsync(share_id);
			}
			catch (Exception error)
			{
				MessageBox.Show(
					$"The session was no longer shared locally, but the other machine could not be notified immediately.\n\n{error.Message}",
					"Copilot Satelite",
					MessageBoxButtons.OK,
					MessageBoxIcon.Warning);
			}
		}

		Rebuild();
	}

	private void Rebuild()
	{
		var menu = m_icon.ContextMenuStrip!;
		menu.Items.Clear();

		foreach (var item in TrayMenu.Build(State()))
		{
			switch (item.Kind)
			{
				case ETrayItemKind.Separator:
				{
					menu.Items.Add(new ToolStripSeparator());
					break;
				}
				case ETrayItemKind.AddMachine:
				{
					var entry = new ToolStripMenuItem(item.Text) { Enabled = item.Enabled };
					entry.Click += (_, _) => AddMachine();
					menu.Items.Add(entry);
					break;
				}
				case ETrayItemKind.Quit:
				{
					var entry = new ToolStripMenuItem(item.Text) { Enabled = item.Enabled };
					entry.Click += (_, _) => Application.ExitThread();
					menu.Items.Add(entry);
					break;
				}
				case ETrayItemKind.Peer:
				{
					var entry = new ToolStripMenuItem(item.Text) { Enabled = item.Enabled };
					if (item.DeviceId != null)
					{
						var device_id = item.DeviceId;
						entry.Click += (_, _) => Show_machine(device_id);
					}

					menu.Items.Add(entry);
					break;
				}
				case ETrayItemKind.ShareSession:
				{
					var entry = new ToolStripMenuItem(item.Text) { Enabled = item.Enabled };
					entry.Click += (_, _) => ShareSession();
					menu.Items.Add(entry);
					break;
				}
				case ETrayItemKind.SharedSession:
				{
					var entry = new ToolStripMenuItem(item.Text) { Enabled = item.Enabled };
					if (item.ShareId != null)
					{
						var share_id = item.ShareId;
						var text = item.Text;
						entry.Click += (_, _) => StopSharing(share_id, text);
					}

					menu.Items.Add(entry);
					break;
				}
				case ETrayItemKind.Heading:
				{
					menu.Items.Add(new ToolStripMenuItem(item.Text) { Enabled = item.Enabled });
					break;
				}
				default:
				{
					throw new ArgumentOutOfRangeException(nameof(item), item.Kind, "Unknown menu item.");
				}
			}
		}

		m_icon.Text = TrayMenu.Tip(State());
	}

	private void AddMachine()
	{
		// This machine announces itself only while this window is open, so the flag that suppresses a second
		// window is also what keeps the announcement bounded.
		m_adding = true;
		try
		{
			using var window = new AddMachineForm(m_identity);
			window.ShowDialog();

			// The window reports what was agreed rather than writing it, so that the decision to keep a machine
			// is made in one place.
			if (window.Added != null)
				Remember(window.Added);
		}
		finally
		{
			m_adding = false;
			Rebuild();
		}
	}

	// Opens what is known about one machine, and acts on the decision if the user forgets it.
	private void Show_machine(string device_id)
	{
		var peer = m_peers.FirstOrDefault(p => p.DeviceId == device_id);
		if (peer is null)
			return;

		using var window = new MachineForm(peer, m_bridge.Presence().GetValueOrDefault(device_id, EPeerPresence.NeverSeen));
		window.ShowDialog();
		if (window.Forgotten)
			Forget(peer);

		Rebuild();
	}

	// Forgetting a machine withdraws what was shared with it and drops its connection before the machine itself
	// is dropped, so there is no moment where it is no longer listed but its work is still authorized.
	private void Forget(PairedPeer peer)
	{
		m_bridge.Forget(peer.DeviceId);

		var kept = MachineBook.Without(m_peers, peer.Fingerprint);
		try
		{
			m_store.SavePeers(kept);
			m_peers = [.. kept];
		}
		catch (MachineStoreException error)
		{
			// The machine has already lost its authority, so the state on screen is the truthful one even
			// though it did not reach the disk. Saying so is better than letting it reappear at the next start.
			m_peers = [.. kept];
			MessageBox.Show(
				$"\u201c{peer.DisplayName}\u201d was forgotten, but the change could not be saved and it may come back when this machine restarts.\n\n{error.Message}",
				"Copilot Satelite",
				MessageBoxButtons.OK,
				MessageBoxIcon.Warning);
		}
	}

	private void Remember(PairedPeer added)
	{
		var kept = MachineBook.With(m_peers, added);
		try
		{
			m_store.SavePeers(kept);
			m_peers = [.. kept];

			// Trusting the machine only after it is written down means a pairing that cannot be saved does not
			// leave a machine connected that will have been forgotten by the next start.
			m_bridge.Pair(added);
		}
		catch (MachineStoreException error)
		{
			// A pairing that cannot be written down would be forgotten at the next restart, and silently
			// keeping it in memory would make that look like the machine had un-paired itself.
			MessageBox.Show(
				$"\u201c{added.DisplayName}\u201d was paired, but could not be saved.\n\n{error.Message}",
				"Copilot Satelite",
				MessageBoxButtons.OK,
				MessageBoxIcon.Warning);
		}
	}
}
