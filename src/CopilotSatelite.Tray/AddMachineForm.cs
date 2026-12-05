using CopilotSatelite.Core;

namespace CopilotSatelite.Tray;

// The add-a-PC window. This window shows a code for the other PC's user to type, and accepts the other PC's code in return.
// PCs on the same network meet directly, by name or address; PCs on different networks meet at the user's own relay, if one is set.
// Whichever way they meet, both people then compare a six-digit number, which is what proves the two PCs are talking to each other.
// This PC listens for a pairing, and waits at the relay, only while the window is open.
internal sealed class AddMachineForm : Form
{
	private readonly MachineIdentity m_identity;
	private readonly RelayEndpoint? m_relay;
	private readonly PairingListener? m_listener;
	private readonly string m_code = PairingCode.Create();
	private readonly Label m_shown = new();
	private readonly TextBox m_typed = new();
	private readonly TextBox m_address = new();
	private readonly Label m_status = new();
	private readonly Button m_pair = new() { Text = "Pair PCs", Enabled = false };
	private readonly CancellationTokenSource m_closing = new();
	private CancellationTokenSource? m_hosting;
	private bool m_busy;

	// The machine that was added, if the two people agreed. The window reports it rather than writing it so that
	// what is kept stays the responsibility of the part of the application that owns the store.
	public PairedPeer? Added { get; private set; }

	public AddMachineForm(MachineIdentity identity, RelayEndpoint? relay)
	{
		// Lay out the code to read out, the boxes for the other PC's code and name, and a status line.
		m_identity = identity;
		m_relay = relay;
		m_listener = Listen();

		DialogVisuals.Configure(this, "Add a PC", new Size(520, 520));

		var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
		var content = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			Padding = new Padding(24, 18, 24, 18),
			ColumnCount = 1,
			RowCount = 7,
		};
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 32F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 70F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 32F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 40F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 32F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 40F));
		content.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

		m_shown.Dock = DockStyle.Fill;
		m_shown.Text = m_code;
		m_shown.Font = new Font("Consolas", 28F, FontStyle.Bold, GraphicsUnit.Point);
		m_shown.BackColor = DialogVisuals.Information;
		m_shown.ForeColor = DialogVisuals.BodyText;
		m_shown.TextAlign = ContentAlignment.MiddleCenter;
		m_shown.Margin = new Padding(0);

		// A copy button beside the code, for when the other PC is reached by remote desktop and the code can be pasted.
		var copy = new Button { Text = "Copy", Dock = DockStyle.Fill, Margin = new Padding(8, 0, 0, 0) };
		copy.Click += async (_, _) =>
		{
			// Confirm the copy briefly on the button itself, so no extra message is needed.
			Clipboard.SetText(m_code);
			copy.Text = "Copied";
			await Task.Delay(1500);
			if (!copy.IsDisposed)
				copy.Text = "Copy";
		};
		var code_row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 0, 0, 10) };
		code_row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
		code_row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 88F));
		code_row.Controls.Add(m_shown, 0, 0);
		code_row.Controls.Add(copy, 1, 0);

		m_typed.Dock = DockStyle.Fill;
		m_typed.Font = new Font("Consolas", 14F, FontStyle.Regular, GraphicsUnit.Point);
		m_typed.CharacterCasing = CharacterCasing.Upper;
		m_typed.MaxLength = 16;
		m_typed.PlaceholderText = "XXXX-XXXX";

		m_address.Dock = DockStyle.Fill;
		m_address.Font = new Font("Segoe UI", 11F, FontStyle.Regular, GraphicsUnit.Point);
		m_address.PlaceholderText = m_relay is null ? "Name or address of the other PC" : "Leave empty to pair through your relay";

		m_status.Dock = DockStyle.Fill;
		m_status.ForeColor = DialogVisuals.MutedText;
		m_status.TextAlign = ContentAlignment.TopLeft;
		m_status.Margin = new Padding(0, 8, 0, 0);

		content.Controls.Add(DialogVisuals.FieldLabel("Type this code on the other PC"), 0, 0);
		content.Controls.Add(code_row, 0, 1);
		content.Controls.Add(DialogVisuals.FieldLabel("Or type the code shown on the other PC"), 0, 2);
		content.Controls.Add(m_typed, 0, 3);
		content.Controls.Add(DialogVisuals.FieldLabel("Other PC's name, if it is on this network"), 0, 4);
		content.Controls.Add(m_address, 0, 5);
		content.Controls.Add(m_status, 0, 6);

		Controls.Add(content);
		Controls.Add(DialogVisuals.ActionBar(m_pair, cancel));
		Controls.Add(DialogVisuals.Header(
			"Add a PC",
			"Open this window on both PCs, then type one PC's code into the other."));

		m_typed.TextChanged += (_, _) => Enable_pairing();
		m_pair.Click += (_, _) => Join_typed();
		AcceptButton = m_pair;
		CancelButton = cancel;

		_ = Host_code();
	}

	// Opens this PC to direct pairings from its own network. A taken port only rules out direct pairing in this direction,
	// so the window still works without it.
	private static PairingListener? Listen()
	{
		try
		{
			return PairingListener.Start(Protocol.PairingPort);
		}
		catch (System.Net.Sockets.SocketException)
		{
			return null;
		}
	}

	// What this PC is doing while it waits, so the person knows which ways in are open.
	private string WaitingText()
	{
		// Name the ways the other PC can reach this one.
		var ways = (m_listener, m_relay) switch
		{
			(not null, not null) => "on this network or through your relay",
			(not null, null) => "on this network",
			(null, not null) => $"through your relay (port {Protocol.PairingPort} is in use, so not directly)",
			(null, null) => null,
		};
		return ways is null
			? $"This PC cannot be reached: port {Protocol.PairingPort} is in use and no relay is set. You can still type the other PC's code and name."
			: $"Waiting for the other PC {ways}...";
	}

	// Waits at the relay under this window's code until the other PC's user types it, then pairs with that PC.
	// Keeps waiting until the window closes or this user types the other PC's code instead.
	private async Task Host_code()
	{
		// A fresh hosting scope, so typing the other PC's code can stop this one without closing the window.
		var hosting = CancellationTokenSource.CreateLinkedTokenSource(m_closing.Token);
		m_hosting = hosting;
		if (m_listener is null && m_relay is null)
		{
			Status(WaitingText(), error: true);
			return;
		}

		Status(WaitingText(), error: false);

		while (!hosting.IsCancellationRequested)
		{
			try
			{
				// The relay gives up on a lone wait after a while, so a returned attempt is the only way out of the loop.
				using var attempt = await PairingLink.HostAsync(m_identity, m_code, m_listener, m_relay, Relay_problem, hosting.Token);
				Busy(true);
				try
				{
					await Settle(attempt);
				}
				finally
				{
					Busy(false);
				}

				if (Added is not null)
					return;

				Status(WaitingText(), error: false);
			}
			catch (OperationCanceledException) when (hosting.IsCancellationRequested)
			{
				return;
			}
			catch (RelayRefusedException) when (m_listener is null)
			{
				// With no other way in, a refused relay token leaves nothing to wait for. Relay_problem has said why.
				return;
			}
			catch (Exception error) when (!hosting.IsCancellationRequested)
			{
				// The other PC may have left part way through. Say so, then try again.
				if (error is not IOException)
					Status($"Pairing did not complete. Retrying...\n{error.Message}", error: true);

				await Task.Delay(TimeSpan.FromSeconds(3), hosting.Token).ContinueWith(_ => { }, TaskScheduler.Default);
			}
		}
	}

	// Meets the PC whose code the user typed, then pairs with it.
	private async void Join_typed()
	{
		// Only one pairing at a time; a malformed code is rejected before anything is sent.
		var code = PairingCode.Parse(m_typed.Text);
		if (m_busy || code is null)
			return;

		if (code == m_code)
		{
			Explain("That is this PC's own code. Type it on the other PC instead.");
			return;
		}

		// Without a name for the other PC, the relay is the only way to reach it.
		var address = m_address.Text.Trim();
		if (address.Length == 0 && m_relay is null)
		{
			Explain("Type the other PC's name or address. PCs on different networks need a relay; see Relay settings in the tray menu.");
			return;
		}

		// Stop waiting under this PC's code so only one pairing can be under way.
		m_hosting?.Cancel();
		Busy(true);
		Status("Connecting to the other PC...", error: false);
		try
		{
			// Bound the wait so a mistyped code is reported rather than waiting until the relay gives up.
			using var waiting = CancellationTokenSource.CreateLinkedTokenSource(m_closing.Token);
			waiting.CancelAfter(TimeSpan.FromSeconds(30));
			using var attempt = address.Length != 0
				? await PairingLink.JoinDirectAsync(m_identity, address, Protocol.PairingPort, code, waiting.Token)
				: await PairingLink.JoinAsync(m_identity, m_relay!, code, waiting.Token);
			await Settle(attempt);
		}
		catch (Exception) when (m_closing.IsCancellationRequested)
		{
			return;
		}
		catch (Exception error)
		{
			var reason = error switch
			{
				RelayRefusedException => "Your relay refused this PC's token. Check Relay settings in the tray menu.",
				System.Net.Sockets.SocketException when address.Length != 0 => $"Could not reach '{address}'. Check the name, that the Add a PC window is open on it, and that its firewall allows port {Protocol.PairingPort}.",
				OperationCanceledException or IOException => "The other PC did not answer. Check the code, and that the Add a PC window is open on it.",
				_ => error.Message,
			};
			Explain($"Could not pair.\n\n{reason}");
		}
		finally
		{
			Busy(false);
		}

		// Go back to waiting under this PC's own code unless the pairing finished the window.
		if (Added is null && !m_closing.IsCancellationRequested)
			_ = Host_code();
	}

	// Puts the code in front of the person and tells the other machine what they said.
	private async Task Settle(PairingAttempt attempt)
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
			$"Does the other PC show this same number?\n\n{attempt.Code}",
			"Add a PC",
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
			? "The other PC did not agree, so nothing was added."
			: "Nothing was added.");
	}

	// Pairing takes both machines' full attention, so nothing else may be started while one is under way.
	private void Busy(bool busy)
	{
		// The typed code is locked while it is in use.
		m_busy = busy;
		m_typed.Enabled = !busy;
		m_address.Enabled = !busy;
		m_pair.Text = busy ? "Pairing..." : "Pair PCs";
		UseWaitCursor = busy;
		Enable_pairing();
	}

	private void Enable_pairing()
	{
		// Only a complete, well-formed code can be used.
		m_pair.Enabled = !m_busy && PairingCode.Parse(m_typed.Text) is not null;
	}

	private void Status(string message, bool error)
	{
		// Errors are coloured so a relay that cannot be reached is not mistaken for ordinary waiting.
		m_status.Text = message;
		m_status.ForeColor = error ? DialogVisuals.BodyText : DialogVisuals.MutedText;
		m_status.BackColor = error ? DialogVisuals.Error : BackColor;
	}

	// Called from the relay wait's own thread; the status line is updated on the window's thread.
	private void Relay_problem(Exception error)
	{
		// A refused token needs the person to act; anything else is retried.
		var message = error is RelayRefusedException
			? "Your relay refused this PC's token. Check Relay settings in the tray menu."
			: $"Cannot reach your relay. Retrying...\n{error.Message}";
		if (IsHandleCreated && !IsDisposed)
			BeginInvoke(() => Status(message, error: true));
	}

	private void Explain(string message)
	{
		// A modal note, because each of these needs the person's attention before they try again.
		MessageBox.Show(this, message, "Add a PC", MessageBoxButtons.OK, MessageBoxIcon.Information);
	}

	protected override void OnFormClosed(FormClosedEventArgs e)
	{
		// Closing the window is what stops this PC waiting for a pairing, so the wait and the listener must actually stop.
		m_closing.Cancel();
		m_listener?.Dispose();
		base.OnFormClosed(e);
	}

	protected override void Dispose(bool disposing)
	{
		// Release the cancellation sources once nothing can be waiting on them.
		if (disposing)
		{
			m_hosting?.Dispose();
			m_closing.Dispose();
		}

		base.Dispose(disposing);
	}
}
