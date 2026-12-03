using Microsoft.Data.Sqlite;
using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

// Checks title lookup against the same minimal schema owned by the Copilot application.
public sealed class CopilotSessionNamesTests : IDisposable
{
	private readonly string m_path = Path.Combine(Path.GetTempPath(), $"copilot-metadata-{Ids.New()}.db");

	// Creates isolated Copilot metadata so lookup behavior does not depend on the installed application.
	public CopilotSessionNamesTests()
	{
		using var connection = new SqliteConnection($"Data Source={m_path};Pooling=False");
		connection.Open();

		using var command = connection.CreateCommand();
		command.CommandText = """
			create table sessions (id text primary key, title text);
			insert into sessions (id, title) values ('named-session', 'Branch context migration');
			insert into sessions (id, title) values ('unnamed-session', null);
			""";
		command.ExecuteNonQuery();
	}

	// The selector should use the exact title associated with the extension's host session identifier.
	[Fact]
	public void A_session_title_is_found_by_the_hosts_identifier()
	{
		var names = new CopilotSessionNames(m_path);

		Assert.Equal("Branch context migration", names.Find("named-session"));
	}

	// A stable short ID remains available when Copilot has no title to contribute.
	[Fact]
	public void Missing_or_unnamed_sessions_have_no_display_name()
	{
		var names = new CopilotSessionNames(m_path);

		Assert.Null(names.Find("unnamed-session"));
		Assert.Null(names.Find("missing-session"));
		Assert.Null(names.Find(null));
	}

	// The name is the Copilot title alone, because the machine is shown separately wherever the name is displayed.
	[Theory]
	[InlineData(" Physics sandbox ", "Physics sandbox")]
	[InlineData(null, "Session")]
	public void Shared_names_are_the_session_title(string? session_name, string expected)
	{
		// Formatting trims metadata and falls back to a readable name when there is no title.
		Assert.Equal(expected, SharedSessionNames.Format(session_name));
	}

	// Removes the isolated database once every connection has been disposed.
	public void Dispose()
	{
		File.Delete(m_path);
	}
}
