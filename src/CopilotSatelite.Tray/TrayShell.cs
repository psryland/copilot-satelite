using CopilotSatelite.Core;

namespace CopilotSatelite.Tray;

// The tray icon and its menu. This owns what the user sees; the rules about what the menu may say live in
// TrayMenu so they can be checked without starting a user interface.
internal sealed class TrayShell : IDisposable
{
	private readonly NotifyIcon m_icon;
	private readonly MachineStore m_store;
	private readonly MachineIdentity m_identity;
	private readonly GrantBook m_grants = new();
	private readonly Dictionary<string, EPeerPresence> m_presence = [];
	private List<PairedPeer> m_peers;
	private bool m_adding;

	public TrayShell()
	{
		m_store = new MachineStore(Folder());
		m_identity = m_store.LoadOrCreate();
		m_peers = [.. m_store.LoadPeers()];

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

	// Where this machine's identity and the machines it trusts are kept.
	public static string Folder()
	{
		return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CopilotSatelite");
	}

	public void Dispose()
	{
		// The icon lingers in the notification area until the shell is told the process has gone.
		m_icon.Visible = false;
		m_icon.Dispose();
	}

	private TrayState State()
	{
		return new TrayState
		{
			MachineName = m_identity.DisplayName,
			Peers = m_peers,
			Presence = m_presence,
			Adding = m_adding,
		};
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

		using var window = new MachineForm(peer, m_presence.GetValueOrDefault(device_id, EPeerPresence.NeverSeen));
		window.ShowDialog();
		if (window.Forgotten)
			Forget(peer);

		Rebuild();
	}

	// Forgetting a machine withdraws what was shared with it before the machine itself is dropped, so there is
	// no moment where it is no longer listed but its work is still authorized.
	private void Forget(PairedPeer peer)
	{
		m_grants.RevokePeer(peer.DeviceId, "machine_forgotten");

		var kept = MachineBook.Without(m_peers, peer.Fingerprint);
		try
		{
			m_store.SavePeers(kept);
			m_peers = [.. kept];
			m_presence.Remove(peer.DeviceId);
		}
		catch (MachineStoreException error)
		{
			// The machine has already lost its authority, so the state on screen is the truthful one even
			// though it did not reach the disk. Saying so is better than letting it reappear at the next start.
			m_peers = [.. kept];
			m_presence.Remove(peer.DeviceId);
			MessageBox.Show(
				$"\u201c{peer.DisplayName}\u201d was forgotten, but the change could not be saved and it may come back when this machine restarts.\n\n{error.Message}",
				"Copilot Satelite",
				MessageBoxButtons.OK,
				MessageBoxIcon.Warning);
		}
	}

	private void Remember(PairedPeer added)	{
		var kept = MachineBook.With(m_peers, added);
		try
		{
			m_store.SavePeers(kept);
			m_peers = [.. kept];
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
