using CopilotSatelite.Core;

namespace CopilotSatelite.Tray;

// Presents a Copilot session by its current title while retaining its protocol identity as the selected value.
internal sealed class SessionChoice(ConnectedSession session)
{
	public SessionRef Session { get; } = session.Session;
	public string? DisplayName { get; } = session.DisplayName;

	public override string ToString()
	{
		var id = Session.SessionId;
		var display_id = id.Length <= 12 ? id : id[..12];
		var name = string.IsNullOrWhiteSpace(session.DisplayName) ? "Session" : session.DisplayName;
		return $"{name} \u2014 {display_id}";
	}
}
