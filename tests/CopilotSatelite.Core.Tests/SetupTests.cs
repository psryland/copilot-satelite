using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

// Installing, upgrading and removing the application. The rules that matter are about restraint: an uninstall
// removes what an installation put there and nothing else, and it never takes the user's own state with it
// unless it was asked to.
public sealed class SetupTests : IDisposable
{
	private readonly List<string> m_folders = [];

	// Standing in for the user's Run key, so these tests decide nothing about the machine they run on.
	private sealed class FakeStartup : IStartupEntry
	{
		public string? Command { get; private set; }

		public bool Enabled => Command is not null;

		public void Enable(string command)
		{
			Command = command;
		}

		public void Disable()
		{
			Command = null;
		}
	}

	private string NewFolder()
	{
		var path = Path.Combine(Path.GetTempPath(), $"satelite-setup-{Ids.New()}");
		Directory.CreateDirectory(path);
		m_folders.Add(path);
		return path;
	}

	// A build to install: the executable plus something in a subfolder, because a flat copy would pass a test
	// that a real installation would fail.
	private string Build(string version)
	{
		var source = NewFolder();
		File.WriteAllText(Path.Combine(source, "CopilotSatelite.exe"), version);
		Directory.CreateDirectory(Path.Combine(source, "extension"));
		File.WriteAllText(Path.Combine(source, "extension", "extension.mjs"), version);
		return source;
	}

	[Fact]
	public void An_installation_records_everything_it_put_there()
	{
		var target = NewFolder();
		var manifest = Setup.Install(Build("1.0"), target, "1.0", new FakeStartup(), start_with_windows: false);

		Assert.Equal(
			["CopilotSatelite.exe", Path.Combine("extension", "extension.mjs")],
			manifest.Files.Order(StringComparer.Ordinal));
		Assert.Equal("1.0", File.ReadAllText(Path.Combine(target, "CopilotSatelite.exe")));
		Assert.Equal("1.0", Setup.Read(target)?.Version);
	}

	// Starting with Windows is a convenience rather than a prerequisite, so an installation that was not asked
	// for it must not arrange it.
	[Fact]
	public void An_installation_only_starts_with_windows_when_it_was_asked_to()
	{
		var quiet = new FakeStartup();
		Setup.Install(Build("1.0"), NewFolder(), "1.0", quiet, start_with_windows: false);
		Assert.False(quiet.Enabled);

		var eager = new FakeStartup();
		var target = NewFolder();
		Setup.Install(Build("1.0"), target, "1.0", eager, start_with_windows: true);
		Assert.Contains(Path.Combine(target, "CopilotSatelite.exe"), eager.Command);
	}

	// The whole point of the manifest: an uninstall is not "delete the folder".
	[Fact]
	public void Uninstalling_leaves_behind_anything_the_installation_did_not_put_there()
	{
		var target = NewFolder();
		Setup.Install(Build("1.0"), target, "1.0", new FakeStartup(), start_with_windows: false);

		var theirs = Path.Combine(target, "notes.txt");
		File.WriteAllText(theirs, "something the user put here");

		Setup.Uninstall(target, new FakeStartup());

		Assert.True(File.Exists(theirs), "An uninstall removed a file it did not install.");
		Assert.False(File.Exists(Path.Combine(target, "CopilotSatelite.exe")));
		Assert.False(File.Exists(Path.Combine(target, Setup.ManifestName)));
	}

	// Identity and paired machines are the user's, and a reinstall that finds them intact is the difference
	// between carrying on and pairing every machine again.
	[Fact]
	public void Uninstalling_keeps_the_users_identity_and_paired_machines_unless_asked()
	{
		var target = NewFolder();
		var data = NewFolder();
		File.WriteAllText(Path.Combine(data, "peers.json"), "[]");

		Setup.Install(Build("1.0"), target, "1.0", new FakeStartup(), start_with_windows: false);
		Setup.Uninstall(target, new FakeStartup());

		Assert.True(File.Exists(Path.Combine(data, "peers.json")), "An uninstall removed the user's state without being asked.");

		Setup.Uninstall(target, new FakeStartup(), data);

		Assert.False(Directory.Exists(data));
	}

	// The startup entry is what would try to run an application that is no longer installed, so removing it is
	// not optional.
	[Fact]
	public void Uninstalling_stops_the_application_starting_with_windows()
	{
		var target = NewFolder();
		var startup = new FakeStartup();
		Setup.Install(Build("1.0"), target, "1.0", startup, start_with_windows: true);
		Assert.True(startup.Enabled);

		Setup.Uninstall(target, startup);

		Assert.False(startup.Enabled);
	}

	[Fact]
	public void An_upgrade_replaces_the_application_and_says_which_version_is_there()
	{
		var target = NewFolder();
		Setup.Install(Build("1.0"), target, "1.0", new FakeStartup(), start_with_windows: false);
		Setup.Install(Build("2.0"), target, "2.0", new FakeStartup(), start_with_windows: false);

		Assert.Equal("2.0", File.ReadAllText(Path.Combine(target, "CopilotSatelite.exe")));
		Assert.Equal("2.0", Setup.Read(target)?.Version);
	}

	// An upgrade that produces an application which will not start has to be undoable without the original
	// download, or the user is stranded on a broken version.
	[Fact]
	public void An_upgrade_can_be_undone()
	{
		var target = NewFolder();
		var startup = new FakeStartup();
		Setup.Install(Build("1.0"), target, "1.0", startup, start_with_windows: true);
		Setup.Install(Build("2.0"), target, "2.0", startup, start_with_windows: false);

		var restored = Setup.Rollback(target, startup);

		Assert.Equal("1.0", restored.Version);
		Assert.Equal("1.0", File.ReadAllText(Path.Combine(target, "CopilotSatelite.exe")));
		Assert.Equal("1.0", File.ReadAllText(Path.Combine(target, "extension", "extension.mjs")));
		Assert.Equal("1.0", Setup.Read(target)?.Version);

		// The restored version started with Windows, so going back to it restores that too.
		Assert.True(startup.Enabled);
	}

	// Going back must not leave the failed version's files mixed in with the one being restored.
	[Fact]
	public void Going_back_removes_what_the_version_being_undone_added()
	{
		var target = NewFolder();
		Setup.Install(Build("1.0"), target, "1.0", new FakeStartup(), start_with_windows: false);

		var newer = Build("2.0");
		File.WriteAllText(Path.Combine(newer, "added-in-2.0.dll"), "2.0");
		Setup.Install(newer, target, "2.0", new FakeStartup(), start_with_windows: false);
		Assert.True(File.Exists(Path.Combine(target, "added-in-2.0.dll")));

		Setup.Rollback(target, new FakeStartup());

		Assert.False(File.Exists(Path.Combine(target, "added-in-2.0.dll")), "A file from the undone version was left behind.");
	}

	// Nothing is kept aside by a first installation, so there is nothing to go back to and saying so is better
	// than restoring an empty folder over a working application.
	[Fact]
	public void A_first_installation_cannot_be_undone()
	{
		var target = NewFolder();
		Setup.Install(Build("1.0"), target, "1.0", new FakeStartup(), start_with_windows: false);

		Assert.Throws<SetupException>(() => Setup.Rollback(target, new FakeStartup()));
	}

	// Guessing what an unreadable record described would mean guessing what to delete.
	[Fact]
	public void An_installation_that_cannot_be_described_is_reported_rather_than_assumed()
	{
		var target = NewFolder();
		File.WriteAllText(Path.Combine(target, Setup.ManifestName), "{ this is not json");

		Assert.Throws<SetupException>(() => Setup.Read(target));
	}

	// Removing an installation that is already gone is what a user does when a previous attempt failed part
	// way, so it has to finish the job rather than fail on the wreckage.
	[Fact]
	public void An_installation_that_is_already_gone_can_still_be_removed()
	{
		var target = NewFolder();
		var data = NewFolder();
		File.WriteAllText(Path.Combine(data, "peers.json"), "[]");

		var startup = new FakeStartup();
		Setup.Install(Build("1.0"), target, "1.0", startup, start_with_windows: true);
		Setup.Uninstall(target, startup);

		// The second attempt finds no application at all, and must still clear the startup entry and the state
		// it was asked to remove.
		startup.Enable("left over from a failed attempt");
		Setup.Uninstall(target, startup, data);

		Assert.False(startup.Enabled);
		Assert.False(Directory.Exists(data));
	}

	public void Dispose()
	{
		foreach (var folder in m_folders.Where(Directory.Exists))
			Directory.Delete(folder, recursive: true);
	}
}
