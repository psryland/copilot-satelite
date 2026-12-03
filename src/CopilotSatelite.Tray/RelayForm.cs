using CopilotSatelite.Core;

namespace CopilotSatelite.Tray;

// The relay settings window. A relay lets PCs on different networks reach each other. There is no shared relay: each user
// runs their own and grants each PC a token, so the settings are the relay's address and this PC's token.
internal sealed class RelayForm : Form
{
	private readonly RelayEndpoint? m_current;
	private readonly TextBox m_url = new();
	private readonly TextBox m_token = new();

	// What the user chose: a relay, or null for none. Only meaningful when the window closes with OK.
	public RelayEndpoint? Chosen { get; private set; }

	public RelayForm(RelayEndpoint? current)
	{
		// Lay out the address, the token, and a note on what an empty form means.
		m_current = current;
		DialogVisuals.Configure(this, "Relay settings", new Size(520, 430));

		var save = new Button { Text = "Save" };
		var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
		var content = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			Padding = new Padding(24, 18, 24, 18),
			ColumnCount = 1,
			RowCount = 5,
		};
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 26F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 44F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 26F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 44F));
		content.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

		// The token is a secret, so it is never shown, including the one already saved.
		DialogVisuals.StyleField(m_url);
		DialogVisuals.StyleField(m_token);
		m_url.Text = current?.Url.ToString() ?? string.Empty;
		m_url.PlaceholderText = "wss://your-relay.example.com/";
		m_token.UseSystemPasswordChar = true;
		m_token.PlaceholderText = current is null ? "Token granted to this PC" : "Leave empty to keep the saved token";

		content.Controls.Add(DialogVisuals.FieldLabel("Relay address"), 0, 0);
		content.Controls.Add(m_url, 0, 1);
		content.Controls.Add(DialogVisuals.FieldLabel("This PC's token"), 0, 2);
		content.Controls.Add(m_token, 0, 3);
		content.Controls.Add(DialogVisuals.InformationPanel(
			"Only needed for PCs on different networks. Clear the address to stop using a relay. " +
			"See docs/relay-hosting.md to deploy your own relay and grant tokens."), 0, 4);

		Controls.Add(content);
		Controls.Add(DialogVisuals.ActionBar(save, cancel));
		Controls.Add(DialogVisuals.Header("Relay settings", "Your own relay, for reaching PCs on other networks."));

		save.Click += (_, _) => Save();
		AcceptButton = save;
		CancelButton = cancel;
	}

	// Checks what was typed and closes with it, or explains what is wrong and stays open.
	private void Save()
	{
		// An empty address means no relay, whatever is in the token box.
		var url = m_url.Text.Trim();
		if (url.Length == 0)
		{
			Chosen = null;
			DialogResult = DialogResult.OK;
			Close();
			return;
		}

		// An empty token keeps the saved one, but only for the relay it was granted by.
		var token = m_token.Text.Trim();
		var keep = token.Length == 0;
		if (keep)
		{
			if (m_current is null)
			{
				Explain("Enter the token this relay granted to this PC.");
				return;
			}

			token = m_current.Token;
		}

		// RelayEndpoint states the rules for a usable relay; its message is shown without the parameter name.
		try
		{
			Chosen = new RelayEndpoint(new Uri(url, UriKind.Absolute), token);
		}
		catch (ArgumentException error)
		{
			Explain(error.Message.Split(" (Parameter")[0]);
			return;
		}
		catch (UriFormatException)
		{
			Explain("The relay address is not a valid address. It should look like wss://your-relay.example.com/");
			return;
		}

		if (keep && Chosen.Url != m_current!.Url)
		{
			Explain("A different relay needs the token it granted to this PC.");
			return;
		}

		DialogResult = DialogResult.OK;
		Close();
	}

	private void Explain(string message)
	{
		// A modal note, because the window cannot be saved until it is dealt with.
		MessageBox.Show(this, message, "Relay settings", MessageBoxButtons.OK, MessageBoxIcon.Information);
	}
}
