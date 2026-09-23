using CopilotSatelite.Core;

namespace CopilotSatelite.Tray;

// Selects one incoming offer and the existing local Copilot session that will drive it.
internal sealed class ConnectForm : Form
{
	private readonly ComboBox m_offers;
	private readonly ComboBox m_sessions;

	// What the user agreed to connect, or null if the dialog was cancelled.
	public (AvailableOffer offer, SessionRef proxy)? Connection { get; private set; }

	public ConnectForm(IReadOnlyList<AvailableOffer> offers, IReadOnlyList<ConnectedSession> sessions)
	{
		DialogVisuals.Configure(this, "Connect to a shared session", new Size(520, 390));

		m_offers = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
		m_sessions = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
		DialogVisuals.StyleField(m_offers);
		DialogVisuals.StyleField(m_sessions);

		foreach (var offer in offers
			.OrderBy(offer => offer.Offer.Label, StringComparer.OrdinalIgnoreCase)
			.ThenBy(offer => offer.Peer.DisplayName, StringComparer.OrdinalIgnoreCase))
			m_offers.Items.Add(new OfferChoice(offer));

		foreach (var session in sessions
			.OrderBy(session => session.DisplayName, StringComparer.OrdinalIgnoreCase)
			.ThenBy(session => session.Session.SessionId, StringComparer.Ordinal))
			m_sessions.Items.Add(new SessionChoice(session));

		m_offers.SelectedIndex = 0;
		m_sessions.SelectedIndex = 0;

		var connect = new Button { Text = "Connect" };
		var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
		connect.Click += (_, _) => Agree();

		var content = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			Padding = new Padding(24, 18, 24, 18),
			ColumnCount = 1,
			RowCount = 5,
		};
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 24F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 47F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 24F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 47F));
		content.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
		content.Controls.Add(DialogVisuals.FieldLabel("Shared session"), 0, 0);
		content.Controls.Add(m_offers, 0, 1);
		content.Controls.Add(DialogVisuals.FieldLabel("Use this Copilot session"), 0, 2);
		content.Controls.Add(m_sessions, 0, 3);
		content.Controls.Add(
			DialogVisuals.InformationPanel("Work and questions from the shared session will appear in the selected local conversation."),
			0,
			4);

		Controls.Add(content);
		Controls.Add(DialogVisuals.ActionBar(connect, cancel));
		Controls.Add(DialogVisuals.Header(
			"Connect to a shared session",
			"Choose what was shared with you and which local conversation should control it."));

		AcceptButton = connect;
		CancelButton = cancel;
	}

	private void Agree()
	{
		var offer = (OfferChoice)m_offers.SelectedItem!;
		var session = (SessionChoice)m_sessions.SelectedItem!;
		Connection = (offer.Available, session.Session);
		DialogResult = DialogResult.OK;
		Close();
	}

	// Shows the human names while preserving the opaque share identifier carried by the offer.
	private sealed class OfferChoice(AvailableOffer available)
	{
		public AvailableOffer Available { get; } = available;

		public override string ToString()
		{
			// The shared label already includes its source machine.
			return Available.Offer.Label;
		}
	}
}

// Associates an offer with the authenticated peer currently advertising it.
internal sealed record AvailableOffer(PeerOffer Offer, PairedPeer Peer);
