using CopilotSatelite.Core;
using System.Reflection;

namespace CopilotSatelite.Tray;

// The tray icon and its menu. This owns what the user sees; the rules about what the menu may say live in
// TrayMenu so they can be checked without starting a user interface.
internal sealed class TrayShell : IDisposable
{
	private readonly NotifyIcon m_icon;
	private readonly CloseRequestWindow m_close_requests = new();
	private readonly MachineStore m_store;
	private readonly RelayStore m_relay_store;
	private readonly MachineIdentity m_identity;
	private readonly BridgeService m_bridge;
	private readonly CopilotSessionNames m_session_names;
	private readonly CancellationTokenSource m_running = new();
	private readonly System.Windows.Forms.Timer m_offer_timer;
	private readonly HashSet<string> m_seen_offers = [];
	private List<PairedPeer> m_peers;
	private List<MachineOffer> m_offers = [];
	private bool m_adding;
	private bool m_refreshing_offers;

	public TrayShell()
	{
		m_store = new MachineStore(Folder());
		m_identity = m_store.LoadOrCreate();
		m_peers = [.. m_store.LoadPeers()];
		m_relay_store = new RelayStore(Folder());
		m_session_names = new CopilotSessionNames(Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
			".copilot",
			"data.db"));

		// The bridge runs inside this process, so it starts when the icon appears and dies with it. A machine
		// that is not running its tray application is simply a machine that is not available.
		m_bridge = new BridgeService(m_identity, new Store(Path.Combine(Folder(), "bridge.db")), m_peers, PipeName, relay: LoadRelay());
		m_bridge.PresenceChanged += On_presence_changed;
		m_bridge.SessionsChanged += On_sessions_changed;
		_ = m_bridge.RunAsync(m_running.Token);

		m_icon = new NotifyIcon
		{
			Icon = TrayArtwork.Small(),
			Visible = true,
			ContextMenuStrip = new ContextMenuStrip(),
		};
		m_icon.BalloonTipClicked += (_, _) => ConnectSession();

		// The menu is rebuilt as it opens because presence changes while it is closed, and a menu describing a
		// machine that dropped a minute ago would be worse than none.
		m_icon.ContextMenuStrip.Opening += (_, _) => Rebuild();

		// Remote offers and app session lifecycle are refreshed together. Standing grants require a local app inventory query.
		m_offer_timer = new System.Windows.Forms.Timer { Interval = 3000 };
		m_offer_timer.Tick += async (_, _) =>
		{
			// Copilot titles can change without a bridge event, so standing shares are refreshed on the existing poll.
			if (SynchronizeShareNames())
				RebuildIfClosed();

			await RefreshOffersAsync();
		};
		m_offer_timer.Start();
		Rebuild();
		_ = RefreshOffersAsync();
	}

	// The local endpoint session extensions connect to. It is per-user rather than per-machine because the
	// bridge serves only the account it runs in.
	public static string PipeName => $"CopilotSatelite.{Environment.UserName}";

	// Where this machine's identity and the machines it trusts are kept.
	public static string Folder()
	{
		return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CopilotSatelite");
	}

	// The relay this user has set up, if any. Unreadable settings are reported and treated as none, so the tray still starts
	// and the person can enter them again.
	private RelayEndpoint? LoadRelay()
	{
		try
		{
			return m_relay_store.Load();
		}
		catch (MachineStoreException error)
		{
			MessageBox.Show($"The relay settings could not be read, so no relay will be used until they are entered again.\n\n{error.Message}", "Copilot Satelite", MessageBoxButtons.OK, MessageBoxIcon.Warning);
			return null;
		}
	}

	public void Dispose()
	{
		// Stopping the bridge before the icon goes means the paired machine sees the link close rather than
		// waiting for a connection that is never coming back.
		m_running.Cancel();
		m_offer_timer.Stop();
		m_offer_timer.Dispose();
		m_bridge.PresenceChanged -= On_presence_changed;
		m_bridge.SessionsChanged -= On_sessions_changed;
		m_bridge.Dispose();
		m_running.Dispose();

		// The icon lingers in the notification area until the shell is told the process has gone.
		m_icon.Visible = false;
		m_icon.Dispose();
		m_close_requests.Dispose();
	}

	// The bridge reports presence from whichever task noticed the change, so the update is moved to the thread
	// that owns the icon before anything is touched.
	private void On_presence_changed()
	{
		if (m_icon.ContextMenuStrip is { IsHandleCreated: true } menu)
		{
			menu.BeginInvoke(() =>
			{
				RebuildIfClosed();
				_ = RefreshOffersAsync();
			});
		}
	}

	private void On_sessions_changed()
	{
		if (m_icon.ContextMenuStrip is { IsHandleCreated: true } menu)
			menu.BeginInvoke(RebuildIfClosed);
	}

	// The product version without the source revision the SDK appends after '+'.
	private static readonly string s_version = (typeof(TrayShell).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown").Split('+')[0];

	private TrayState State()
	{
		// A binding for a share this machine owns means another machine controls one of its sessions. Any other
		// active binding was adopted from a peer, so a session here controls one there.
		var shares = m_bridge.Shares.ToArray();
		var active = m_bridge.Grants.Bindings.Where(binding => binding.State == EBindingState.Active).ToArray();
		var own_share_ids = shares.Select(share => share.ShareId).ToHashSet();
		return new TrayState
		{
			MachineName = m_identity.DisplayName,
			Version = s_version,
			Peers = m_peers,
			Presence = m_bridge.Presence(),
			Sessions = ConnectedSessions(),
			Shares = shares,
			ControlledShareIds = active
				.Select(binding => binding.Binding.ShareId)
				.Where(own_share_ids.Contains)
				.ToHashSet(),
			Controlling = [.. active.Where(binding => !own_share_ids.Contains(binding.Binding.ShareId))],
			Offers = [.. m_offers],
			Adding = m_adding,
		};
	}

	// Adds current Copilot titles to connected bridge identities only at the presentation boundary.
	private ConnectedSession[] ConnectedSessions()
	{
		return
		[
			.. m_bridge.Sessions.Select(session => session with
			{
				DisplayName = m_session_names.Find(session.HostSessionId),
			}),
		];
	}

	// Shows the explanation for a step the user must take before a row can act.
	private static void ShowHelp(TrayHelp help)
	{
		// Information, not a warning: nothing has gone wrong.
		MessageBox.Show(help.Text, help.Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
	}

	// Lets a machine control a session. The bridge decides whether the permission is allowed, so a session that
	// disconnects between the menu opening and the window closing is refused rather than half granted.
	private void ShareSession()
	{
		var sessions = ConnectedSessions()
			.Where(session => !m_bridge.Shares.Any(share => share.Worker == session.Session))
			.ToArray();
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
				$"The other machine could not be allowed to control that session.\n\n{error.Message}",
				"Copilot Satelite",
				MessageBoxButtons.OK,
				MessageBoxIcon.Warning);
		}

		Rebuild();
	}

	// Keeps the label of each controllable session aligned with its current Copilot title.
	private bool SynchronizeShareNames()
	{
		// A temporarily unavailable metadata database must not replace a useful existing label with a fallback.
		var sessions = ConnectedSessions()
			.Where(session => !string.IsNullOrWhiteSpace(session.DisplayName))
			.ToDictionary(session => session.Session);
		var changed = false;
		foreach (var share in m_bridge.Shares)
		{
			if (!sessions.TryGetValue(share.Worker, out var session))
				continue;

			var label = SharedSessionNames.Format(session.DisplayName);
			changed |= m_bridge.RenameShare(share.ShareId, label);
		}
		return changed;
	}

	// Refreshes remote offers and raises one notification for each offer first observed by this tray process.
	private async Task RefreshOffersAsync(bool notify = true)
	{
		if (m_refreshing_offers)
			return;

		m_refreshing_offers = true;
		try
		{
			// Every connected machine is asked; a machine that is not connected has nothing to offer.
			var offers = await m_bridge.OffersAsync(m_running.Token);
			m_offers = [.. offers.Offers];

			// The app inventory distinguishes removed sessions from stopped runtimes. A query failure must not hide remote offers.
			try
			{
				// This shares the poll's re-entry guard so an unresponsive app cannot accumulate inventory requests.
				await m_bridge.ReconcileSessionsAsync(m_running.Token);
			}
			catch (Exception error) when (error is ProtocolException or IOException)
			{
				// Report failures without treating unavailable metadata as proof that a session was removed.
				System.Diagnostics.Trace.TraceWarning($"Could not reconcile Copilot session lifecycle: {error}");
			}

			// Announce only offers not seen before, naming the machine when they all come from one.
			var new_offers = m_offers.Where(offer => m_seen_offers.Add(offer.ShareId)).ToArray();
			if (notify && new_offers.Length != 0)
			{
				var machine = new_offers.Select(o => o.PeerDeviceId).Distinct(StringComparer.Ordinal).Count() == 1 ? new_offers[0].PeerName : "other machines";
				m_icon.BalloonTipTitle = new_offers.Length == 1
					? $"You can control a session on {machine}"
					: $"You can control {new_offers.Length} sessions on {machine}";
				m_icon.BalloonTipText = new_offers.Length == 1
					? $"\u201c{new_offers[0].Label}\u201d on {machine} can be controlled from here. Click to take control."
					: $"Some sessions on {machine} can be controlled from here. Click to choose one.";
				m_icon.ShowBalloonTip(7000);
			}

			RebuildIfClosed();
		}
		catch (OperationCanceledException) when (m_running.IsCancellationRequested)
		{
		}
		catch (ProtocolException)
		{
			// The peer can drop between the presence snapshot and the request; the next poll will retry.
			m_offers = [];
			RebuildIfClosed();
		}
		catch (Exception error)
		{
			System.Diagnostics.Trace.TraceWarning($"Could not refresh the sessions available to control: {error}");
		}
		finally
		{
			m_refreshing_offers = false;
		}
	}

	// Makes the local Copilot session selected by the user control a session on another machine.
	private async void ConnectSession()
	{
		var offers = m_offers.ToArray();
		if (offers.Length == 0)
		{
			// The offer can be withdrawn between the menu opening and the click.
			ShowHelp(TrayMenu.NoOffersHelp(State()));
			return;
		}

		var sessions = ConnectedSessions();
		if (sessions.Length == 0)
		{
			ShowHelp(TrayMenu.NoSessionsHelp());
			return;
		}

		using var window = new ConnectForm(offers, sessions);
		window.ShowDialog();
		if (window.Connection is not { } connection)
			return;

		try
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(m_running.Token);
			timeout.CancelAfter(TimeSpan.FromSeconds(15));
			await m_bridge.ConnectAsync(connection.proxy, connection.offer, timeout.Token);
			m_offers.RemoveAll(offer => offer.ShareId == connection.offer.ShareId);
			m_icon.BalloonTipTitle = $"Controlling a session on {connection.offer.PeerName}";
			m_icon.BalloonTipText = $"The selected Copilot session now controls \u201c{connection.offer.Label}\u201d on {connection.offer.PeerName}.";
			m_icon.ShowBalloonTip(5000);
			await RefreshOffersAsync(notify: false);
		}
		catch (OperationCanceledException) when (m_running.IsCancellationRequested)
		{
		}
		catch (OperationCanceledException)
		{
			MessageBox.Show(
				"The selected Copilot session did not answer. Reload its extensions, then try again.",
				"Control a session on another machine",
				MessageBoxButtons.OK,
				MessageBoxIcon.Warning);
		}
		catch (Exception error)
		{
			MessageBox.Show(
				$"The other machine's session could not be controlled.\n\n{error.Message}",
				"Control a session on another machine",
				MessageBoxButtons.OK,
				MessageBoxIcon.Warning);
		}

		Rebuild();
	}

	// Starts a new session on one of a paired machine's repositories and a chat on this machine that controls it.
	private void StartRemoteSession()
	{
		// The form reports progress and failures itself, so only success is announced here.
		// Connected machines are listed first, so the first choice is one that can answer at once.
		var presence = m_bridge.Presence();
		var machines = m_peers.OrderByDescending(p => presence.GetValueOrDefault(p.DeviceId) == EPeerPresence.Connected).ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
		using var window = new LaunchForm(machines, m_bridge.RemoteProjectsAsync, m_bridge.RemoteModelsAsync, m_bridge.LaunchRemoteAsync);
		window.ShowDialog();
		if (window.Started is { } started)
		{
			m_icon.BalloonTipTitle = $"Session started on {started.peer.DisplayName}";
			m_icon.BalloonTipText = $"A new Copilot chat on this PC now controls a session on {started.project.Name} on {started.peer.DisplayName}.";
			m_icon.ShowBalloonTip(5000);
		}

		Rebuild();
	}

	// Withdraws another machine's permission to control a session. It is confirmed because the other machine may be part way through work
	// that this stops, and the row it is reached from is a single click away.
	private async void StopSharing(string share_id, string description)
	{
		var answer = MessageBox.Show(
			$"Withdraw control of \u201c{description}\u201d?\n\nAnything the other machine is doing through it stops, and it has to be allowed again before that machine can send more work.",
			"Withdraw control",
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
					$"Control was withdrawn on this PC, but the other machine could not be notified immediately.\n\n{error.Message}",
					"Copilot Satelite",
					MessageBoxButtons.OK,
					MessageBoxIcon.Warning);
			}
		}

		Rebuild();
	}

	// Ends a local session's control of a session on another machine. It is confirmed because the other session may be
	// part way through work for this one, and the row it is reached from is a single click away.
	private async void StopControlling(string binding_id, string description)
	{
		var answer = MessageBox.Show(
			$"Stop controlling \u201c{description}\u201d?\n\nThe session on this PC stops sending it work. It can be controlled again later if the other PC still allows it.",
			"Stop controlling",
			MessageBoxButtons.YesNo,
			MessageBoxIcon.Warning,
			MessageBoxDefaultButton.Button2);

		if (answer == DialogResult.Yes)
		{
			try
			{
				await m_bridge.StopControllingAsync(binding_id);
			}
			catch (Exception error)
			{
				MessageBox.Show(
					$"Control was stopped on this PC, but the other machine could not be notified immediately.\n\n{error.Message}",
					"Copilot Satelite",
					MessageBoxButtons.OK,
					MessageBoxIcon.Warning);
			}
		}

		Rebuild();
	}

	// Ends a session this PC controls: it is archived on the other machine, control stops, and the controlling session
	// here is archived too. It is confirmed because Satelite cannot undo it.
	private async void EndSession(string binding_id, string description)
	{
		var answer = MessageBox.Show(
			$"End \u201c{description}\u201d?\n\nThe session on the other PC is archived, control stops, and the controlling session on this PC is archived too. Archived sessions can be restored in the Copilot app.",
			"End session",
			MessageBoxButtons.YesNo,
			MessageBoxIcon.Warning,
			MessageBoxDefaultButton.Button2);

		if (answer == DialogResult.Yes)
		{
			// Archiving is quick, so a minute is ample even through the relay.
			try
			{
				using var timeout = CancellationTokenSource.CreateLinkedTokenSource(m_running.Token);
				timeout.CancelAfter(TimeSpan.FromSeconds(60));
				await m_bridge.EndRemoteSessionAsync(binding_id, timeout.Token);
			}
			catch (OperationCanceledException) when (m_running.IsCancellationRequested)
			{
			}
			catch (Exception error)
			{
				MessageBox.Show(
					$"The session could not be ended.\n\n{error.Message}",
					"End session",
					MessageBoxButtons.OK,
					MessageBoxIcon.Warning);
			}
		}

		Rebuild();
	}

	// Applies a background state change to the menu only while it is closed. Replacing the items of an open menu
	// closes it under the user's pointer, and the Opening handler rebuilds from fresh state anyway.
	private void RebuildIfClosed()
	{
		// The tooltip has no such problem, so it stays current even while the menu is open.
		if (m_icon.ContextMenuStrip!.Visible)
		{
			m_icon.Text = TrayMenu.Tip(State());
			return;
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
				case ETrayItemKind.RelaySettings:
				{
					var entry = new ToolStripMenuItem(item.Text) { Enabled = item.Enabled };
					entry.Click += (_, _) => RelaySettings();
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
					var help = item.Help;
					entry.Click += (_, _) =>
					{
						// A row that cannot act yet explains the missing step instead.
						if (help != null)
							ShowHelp(help);
						else
							ShareSession();
					};
					menu.Items.Add(entry);
					break;
				}
				case ETrayItemKind.ConnectSession:
				{
					var entry = new ToolStripMenuItem(item.Text) { Enabled = item.Enabled };
					var help = item.Help;
					entry.Click += (_, _) =>
					{
						// A row that cannot act yet explains the missing step instead.
						if (help != null)
							ShowHelp(help);
						else
							ConnectSession();
					};
					menu.Items.Add(entry);
					break;
				}
				case ETrayItemKind.StartRemoteSession:
				{
					var entry = new ToolStripMenuItem(item.Text) { Enabled = item.Enabled };
					entry.Click += (_, _) => StartRemoteSession();
					menu.Items.Add(entry);
					break;
				}
				case ETrayItemKind.SharedSession:
				{
					var entry = new ToolStripMenuItem(item.Text) { Enabled = item.Enabled, Image = TrayArtwork.RowIcon(item.Icon) };
					if (item.ShareId != null)
					{
						var share_id = item.ShareId;
						var text = item.Text;
						entry.Click += (_, _) => StopSharing(share_id, text);
					}

					menu.Items.Add(entry);
					break;
				}
				case ETrayItemKind.ControllingSession:
				{
					var entry = new ToolStripMenuItem(item.Text) { Enabled = item.Enabled, Image = TrayArtwork.RowIcon(item.Icon) };
					if (item.BindingId != null)
					{
						var binding_id = item.BindingId;
						var text = item.Text;
						entry.DropDownItems.Add("Stop controlling", null, (_, _) => StopControlling(binding_id, text));
						entry.DropDownItems.Add("End session (archive it on both PCs)", null, (_, _) => EndSession(binding_id, text));
					}

					menu.Items.Add(entry);
					break;
				}
				case ETrayItemKind.Heading:
				case ETrayItemKind.Version:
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
		// This machine waits at the relay for a pairing only while this window is open, so the flag that suppresses
		// a second window is also what keeps that wait bounded.
		m_adding = true;
		try
		{
			using var window = new AddMachineForm(m_identity, m_bridge.Relay);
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

	// Lets the user set or clear their own relay. The new setting is saved first and then handed to the running bridge,
	// so what is used and what is remembered never disagree.
	private void RelaySettings()
	{
		using var window = new RelayForm(m_bridge.Relay);
		if (window.ShowDialog() != DialogResult.OK)
			return;

		try
		{
			m_relay_store.Save(window.Chosen);
			m_bridge.Relay = window.Chosen;
		}
		catch (Exception error) when (error is MachineStoreException or IOException or UnauthorizedAccessException)
		{
			MessageBox.Show($"The relay settings could not be saved.\n\n{error.Message}", "Copilot Satelite", MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
