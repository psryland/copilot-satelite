using Microsoft.Data.Sqlite;

namespace CopilotSatelite.Core;

// Resolves the human-readable title Copilot stores for a host session without making that title part of the
// bridge's identity or authorization model.
public sealed class CopilotSessionNames
{
	private readonly string m_database_path;

	// Uses a specific metadata database so tests and non-default Copilot installations can choose the source.
	public CopilotSessionNames(string database_path)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(database_path);
		m_database_path = database_path;
	}

	// Returns the current title, or null when Copilot has no usable title or metadata database. Name lookup is
	// optional presentation behavior and must never prevent an otherwise valid session from being shared.
	public string? Find(string? host_session_id)
	{
		if (string.IsNullOrWhiteSpace(host_session_id) || !File.Exists(m_database_path))
			return null;

		try
		{
			var connection_string = new SqliteConnectionStringBuilder
			{
				DataSource = m_database_path,
				Mode = SqliteOpenMode.ReadOnly,
				Pooling = false,
			};
			using var connection = new SqliteConnection(connection_string.ToString());
			connection.Open();

			using var command = connection.CreateCommand();
			command.CommandText = "select title from sessions where id = $id";
			command.Parameters.AddWithValue("$id", host_session_id);
			var title = command.ExecuteScalar() as string;
			return string.IsNullOrWhiteSpace(title) ? null : title.Trim();
		}
		catch (SqliteException)
		{
			// Copilot owns this database and may change or temporarily lock it. The stable session ID remains a
			// truthful fallback, whereas failing the sharing flow would turn optional metadata into a dependency.
			return null;
		}
	}
}

// Builds the display-only name of a session that another machine may control.
public static class SharedSessionNames
{
	// The session's own Copilot title. The machine it runs on is shown separately wherever the name is displayed, so it is not repeated here.
	public static string Format(string? session_name)
	{
		// A missing Copilot title still needs a stable, human-readable fallback.
		return string.IsNullOrWhiteSpace(session_name) ? "Session" : session_name.Trim();
	}
}
