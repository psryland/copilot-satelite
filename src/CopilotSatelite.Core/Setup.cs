using System.Text.Json;
using Microsoft.Win32;

namespace CopilotSatelite.Core;

public sealed class SetupException(string message, Exception? inner = null) : Exception(message, inner);

// A record of exactly what an installation put on this machine. Uninstalling consults it rather than deleting a
// folder, so anything the user put alongside the application is left where it is, and an upgrade that goes wrong
// can be undone because the version it replaced is described as precisely as the one that replaced it.
public sealed record InstallManifest
{
	public required string Version { get; init; }
	public required DateTime InstalledUtc { get; init; }

	// Paths relative to the installation folder, so a manifest still describes the installation if it is moved.
	public required IReadOnlyList<string> Files { get; init; }

	// Where the session extension was placed, and what was placed there. It lives outside the installation
	// folder because Copilot only looks for extensions in one place, so it is recorded separately rather than
	// inferred: an installation that guessed where it had put something could remove the wrong folder.
	public string ExtensionFolder { get; init; } = "";

	public IReadOnlyList<string> ExtensionFiles { get; init; } = [];

	public required bool StartsWithWindows { get; init; }
}

// Whether the application starts with Windows. Behind an interface because the implementation writes to the
// user's registry, and a test that exercised the real one would change the machine it runs on.
public interface IStartupEntry
{
	bool Enabled { get; }

	void Enable(string command);

	void Disable();
}

// Starting with Windows, as a value under the current user's Run key. Per-user by construction: it needs no
// administrator, and it cannot affect anyone else who signs in to this machine.
public sealed class RegistryStartupEntry(string name = "CopilotSatelite") : IStartupEntry
{
	private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
	private readonly string m_name = name;

	public bool Enabled
	{
		get
		{
			using var key = Registry.CurrentUser.OpenSubKey(RunKey);
			return key?.GetValue(m_name) is not null;
		}
	}

	public void Enable(string command)
	{
		using var key = Registry.CurrentUser.CreateSubKey(RunKey)
			?? throw new SetupException("The current user's startup list could not be opened.");

		// Quoted because the installation path contains the user's name, which frequently contains a space.
		key.SetValue(m_name, $"\"{command}\"");
	}

	public void Disable()
	{
		using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
		key?.DeleteValue(m_name, throwOnMissingValue: false);
	}
}

// Installing, upgrading and removing the application for one user.
//
// Everything lives under the user's own profile and nothing is written outside the folders named here, so no
// administrator is involved and nothing is shared with other accounts. The cost of that choice is that Windows
// will warn about an unsigned application the first time it runs; that is disclosed rather than worked around.
public static class Setup
{
	public const string ManifestName = "installed.json";
	public const string PreviousFolder = ".previous";

	// Where the retained copy keeps the previous version's extension, within the retained copy itself.
	public const string RetainedExtension = ".extension";

	// The folder within the payload holding the session extension, and the name it is installed under.
	public const string ExtensionFolder = "extension";
	public const string ExtensionName = "copilot-satelite";

	// Where an installation goes. Programs rather than the application data folder, because this is a program,
	// and keeping it apart from the identity and history means an upgrade never has to pick through user state.
	public static string DefaultTarget()
	{
		return Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
			"Programs",
			"CopilotSatelite");
	}

	// Where the session extension goes. Copilot discovers extensions by scanning its own configuration folder,
	// so this is the one location that works; installing the extension anywhere else would install nothing.
	public static string DefaultExtensionTarget()
	{
		return Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
			".copilot",
			"extensions",
			ExtensionName);
	}

	public static InstallManifest? Read(string target)
	{
		var path = Path.Combine(target, ManifestName);
		if (!File.Exists(path))
			return null;

		try
		{
			return JsonSerializer.Deserialize<InstallManifest>(File.ReadAllText(path), Protocol.Json);
		}
		catch (JsonException error)
		{
			// Guessing what an unreadable manifest described would mean guessing what to delete, so an
			// installation that cannot be described is reported rather than assumed.
			throw new SetupException($"The installation record at {path} could not be read.", error);
		}
	}

	// Installs or upgrades. The version being replaced is kept aside first, so an upgrade that produces an
	// application which will not start can be undone without the original download.
	public static InstallManifest Install(string source, string target, string version, IStartupEntry startup, bool start_with_windows, string? extension_target = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(source);
		ArgumentException.ThrowIfNullOrWhiteSpace(target);
		ArgumentException.ThrowIfNullOrWhiteSpace(version);
		ArgumentNullException.ThrowIfNull(startup);

		if (!Directory.Exists(source))
			throw new SetupException($"There is nothing to install at {source}.");

		var existing = Read(target);
		if (existing is not null)
			Retain(target, existing);

		var files = new List<string>();
		var extension_files = new List<string>();
		try
		{
			foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
			{
				var relative = Path.GetRelativePath(source, file);
				var destination = Path.Combine(target, relative);
				Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
				File.Copy(file, destination, overwrite: true);
				files.Add(relative);
			}

			// Copilot reads the extension from its own folder, not from wherever the application happens to be
			// installed, so a copy is placed there. A previous copy is cleared first, because a file the new
			// version no longer has would otherwise be loaded alongside the files that replaced it.
			if (extension_target is not null)
			{
				var payload = Path.Combine(source, ExtensionFolder);
				if (!Directory.Exists(payload))
					throw new SetupException($"This download has no session extension in it, so there is nothing for Copilot to load. Expected it at {payload}.");

				if (Directory.Exists(extension_target))
					Directory.Delete(extension_target, recursive: true);

				foreach (var file in Directory.EnumerateFiles(payload, "*", SearchOption.AllDirectories))
				{
					var relative = Path.GetRelativePath(payload, file);
					var destination = Path.Combine(extension_target, relative);
					Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
					File.Copy(file, destination, overwrite: true);
					extension_files.Add(relative);
				}
			}
		}
		catch (IOException error)
		{
			// The usual cause is the application still running, which holds its own files open. Saying so is
			// more use than the operating system's message about a file being used by another process.
			throw new SetupException(
				$"The application could not be written to {target}. If Copilot Satelite is running, quit it from the notification area and try again.",
				error);
		}

		var manifest = new InstallManifest
		{
			Version = version,
			InstalledUtc = DateTime.UtcNow,
			Files = files,
			ExtensionFolder = extension_target ?? "",
			ExtensionFiles = extension_files,
			StartsWithWindows = start_with_windows,
		};

		// Starting with Windows is a convenience, never a prerequisite: the application is equally usable when
		// it is started by hand, so this is applied exactly as asked and not turned on by default.
		if (start_with_windows)
			startup.Enable(Path.Combine(target, "CopilotSatelite.exe"));
		else
			startup.Disable();

		Write(target, manifest);
		return manifest;
	}

	// Puts the version being replaced somewhere it can be recovered from. Only the files the old manifest claims
	// are kept, so an upgrade does not quietly take a copy of anything else in the folder.
	private static void Retain(string target, InstallManifest existing)
	{
		var kept = Path.Combine(target, PreviousFolder);
		if (Directory.Exists(kept))
			Directory.Delete(kept, recursive: true);

		Directory.CreateDirectory(kept);
		foreach (var relative in existing.Files)
		{
			var from = Path.Combine(target, relative);
			if (!File.Exists(from))
				continue;

			var to = Path.Combine(kept, relative);
			Directory.CreateDirectory(Path.GetDirectoryName(to)!);
			File.Copy(from, to, overwrite: true);
		}

		File.WriteAllText(Path.Combine(kept, ManifestName), JsonSerializer.Serialize(existing, Protocol.Json));

		// The extension is kept aside too. Without it, going back would restore an application whose extension
		// is still the one from the version being undone, which is not the version being restored.
		foreach (var relative in existing.ExtensionFiles)
		{
			var from = Path.Combine(existing.ExtensionFolder, relative);
			if (!File.Exists(from))
				continue;

			var to = Path.Combine(kept, RetainedExtension, relative);
			Directory.CreateDirectory(Path.GetDirectoryName(to)!);
			File.Copy(from, to, overwrite: true);
		}
	}

	// Puts back the version the last upgrade replaced. The files the failed version added are removed first, or
	// a rollback would leave the new version's leftovers mixed in with the old one.
	public static InstallManifest Rollback(string target, IStartupEntry startup)
	{
		ArgumentNullException.ThrowIfNull(startup);

		var kept = Path.Combine(target, PreviousFolder);
		var record = Path.Combine(kept, ManifestName);
		if (!File.Exists(record))
			throw new SetupException("There is no previous version to go back to.");

		var previous = JsonSerializer.Deserialize<InstallManifest>(File.ReadAllText(record), Protocol.Json)
			?? throw new SetupException("The previous version's installation record is empty.");

		var current = Read(target);
		if (current is not null)
		{
			Remove(target, current);
			RemoveExtension(current);
		}

		foreach (var relative in previous.Files)
		{
			var from = Path.Combine(kept, relative);
			if (!File.Exists(from))
				continue;

			var to = Path.Combine(target, relative);
			Directory.CreateDirectory(Path.GetDirectoryName(to)!);
			File.Copy(from, to, overwrite: true);
		}

		// The extension goes back with the application it belongs to, so a session started after going back
		// talks to the version that was restored rather than the one that was undone.
		foreach (var relative in previous.ExtensionFiles)
		{
			var from = Path.Combine(kept, RetainedExtension, relative);
			if (!File.Exists(from))
				continue;

			var to = Path.Combine(previous.ExtensionFolder, relative);
			Directory.CreateDirectory(Path.GetDirectoryName(to)!);
			File.Copy(from, to, overwrite: true);
		}

		if (previous.StartsWithWindows)
			startup.Enable(Path.Combine(target, "CopilotSatelite.exe"));
		else
			startup.Disable();

		Write(target, previous);
		Directory.Delete(kept, recursive: true);
		return previous;
	}

	// Removes the application. The startup entry goes first: it is what would otherwise try to run an
	// application that is no longer there, and it must go even if removing the files turns out to be impossible.
	//
	// Identity, paired machines and message history are removed only when asked. They are the user's, and a
	// reinstall that found them intact is the difference between carrying on and pairing every machine again.
	public static void Uninstall(string target, IStartupEntry startup, string? data_folder = null)
	{
		ArgumentNullException.ThrowIfNull(startup);
		startup.Disable();

		// An installation that is already gone is not an error. Removing it again is exactly what a user does
		// when a previous attempt failed part way, and it has to reach the user's state below either way.
		if (Directory.Exists(target))
		{
			var manifest = Read(target);
			try
			{
				if (manifest is not null)
					Remove(target, manifest);
			}
			catch (Exception error) when (error is IOException or UnauthorizedAccessException)
			{
				// A running application holds its own files open. The startup entry has already been cleared,
				// so stopping here leaves the machine closer to removed than to installed.
				throw new SetupException(
					"Copilot Satelite could not be removed while it is running. Quit it from the notification area and try again.",
					error);
			}

			var kept = Path.Combine(target, PreviousFolder);
			if (Directory.Exists(kept))
				Directory.Delete(kept, recursive: true);

			File.Delete(Path.Combine(target, ManifestName));
			Prune(target);

			// The extension is outside the installation folder, so nothing above reaches it. Leaving it would
			// leave Copilot loading an extension whose bridge is gone, which fails on every session start.
			if (manifest is not null)
				RemoveExtension(manifest);
		}

		if (data_folder is not null && Directory.Exists(data_folder))
			Directory.Delete(data_folder, recursive: true);
	}

	// Deletes exactly the files an installation claims. A file that is not in the manifest was not put there by
	// an installation, so it is not an installation's to remove.
	private static void Remove(string target, InstallManifest manifest)
	{
		foreach (var relative in manifest.Files)
			File.Delete(Path.Combine(target, relative));
	}

	// Deletes exactly the extension files an installation claims, then the folder if nothing else is in it.
	// A file the user added there is theirs, and an installation that swept the folder would take it too.
	private static void RemoveExtension(InstallManifest manifest)
	{
		if (manifest.ExtensionFolder.Length == 0 || !Directory.Exists(manifest.ExtensionFolder))
			return;

		foreach (var relative in manifest.ExtensionFiles)
		{
			var path = Path.Combine(manifest.ExtensionFolder, relative);
			if (File.Exists(path))
				File.Delete(path);
		}

		Prune(manifest.ExtensionFolder);
	}

	// Removes the folders that are left behind empty, deepest first. A folder that still holds something the
	// installation did not put there is kept, along with everything above it.
	private static void Prune(string target)
	{
		if (!Directory.Exists(target))
			return;

		foreach (var folder in Directory.EnumerateDirectories(target, "*", SearchOption.AllDirectories).OrderByDescending(x => x.Length))
		{
			if (!Directory.EnumerateFileSystemEntries(folder).Any())
				Directory.Delete(folder);
		}

		if (!Directory.EnumerateFileSystemEntries(target).Any())
			Directory.Delete(target);
	}

	private static void Write(string target, InstallManifest manifest)
	{
		Directory.CreateDirectory(target);
		File.WriteAllText(Path.Combine(target, ManifestName), JsonSerializer.Serialize(manifest, Protocol.Json));
	}
}
