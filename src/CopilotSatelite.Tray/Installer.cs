using System.Diagnostics;
using System.Reflection;
using CopilotSatelite.Core;

namespace CopilotSatelite.Tray;

// Installing and removing the application, driven from the application itself.
//
// There is no separate installer program. Everything goes in the user's own profile, so there is nothing to
// elevate and nothing shared with other accounts, and the download is the thing that installs it. The cost is
// that Windows will warn about an unsigned application the first time it runs, which is said plainly rather
// than worked around.
internal static class Installer
{
	private const string Title = "Copilot Satelite";

	// Where the running copy lives, which is what an installation copies from.
	private static string Here => AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);

	private static string Version
	{
		get => Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0";
	}

	public static void Install()
	{
		var target = Setup.DefaultTarget();
		var extensions = Setup.DefaultExtensionTarget();
		var startup = new RegistryStartupEntry();

		// Installing from the installation folder would copy the application over itself, which cannot succeed
		// and would leave the manifest describing a copy that never happened.
		if (string.Equals(Here, target.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
		{
			Say("Copilot Satelite is already installed and running from the installed copy.", MessageBoxIcon.Information);
			return;
		}

		var existing = Safely(() => Setup.Read(target));
		var upgrading = existing is not null;
		var question = upgrading
			? $"Update Copilot Satelite from version {existing!.Version} to {Version}?\n\nIt will be installed for you only, in:\n{target}\n\nThe session extension will be installed in:\n{extensions}"
			: $"Install Copilot Satelite {Version}?\n\nIt will be installed for you only, in:\n{target}\n\nThe session extension will be installed in:\n{extensions}\n\nWindows may warn that the publisher is unknown, because this application is not signed.";

		if (MessageBox.Show(question, Title, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
			return;

		// Starting with Windows is offered rather than assumed, and an update keeps whatever was chosen before
		// instead of asking the same question again.
		var with_windows = upgrading
			? existing!.StartsWithWindows
			: MessageBox.Show("Start Copilot Satelite when you sign in?", Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

		try
		{
			Setup.Install(Here, target, Version, startup, with_windows, extensions);
		}
		catch (SetupException error)
		{
			Say(error.Message, MessageBoxIcon.Error);
			return;
		}

		var installed = Path.Combine(target, "CopilotSatelite.exe");
		if (MessageBox.Show($"Copilot Satelite {Version} is installed, and Copilot sessions started from now on will find its extension.\n\nStart it now?", Title, MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
			Process.Start(new ProcessStartInfo(installed) { UseShellExecute = true });
	}

	public static void Uninstall()
	{
		var target = Setup.DefaultTarget();
		var data = TrayShell.Folder();

		if (MessageBox.Show(
			$"Remove Copilot Satelite from:\n{target}?",
			Title, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
			return;

		// The machines this one has paired with are the user's, not the installation's. Removing them is a
		// separate question because a reinstall that finds them intact is the difference between carrying on
		// and performing the pairing ceremony on every machine again. It defaults to keeping them.
		var forget = MessageBox.Show(
			"Also remove this machine's identity, the machines it has paired with, and its message history?\n\n" +
			"Choose No to keep them, so a future installation continues where this one left off.",
			Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

		try
		{
			Setup.Uninstall(target, new RegistryStartupEntry(), forget ? data : null);
		}
		catch (SetupException error)
		{
			Say(error.Message, MessageBoxIcon.Error);
			return;
		}

		Say(forget ? "Copilot Satelite and its stored machines have been removed." : "Copilot Satelite has been removed. Its identity and paired machines were kept.", MessageBoxIcon.Information);
	}

	// Puts back the version the last update replaced, for when an update produces something that will not run.
	public static void Rollback()
	{
		var target = Setup.DefaultTarget();
		try
		{
			var restored = Setup.Rollback(target, new RegistryStartupEntry());
			Say($"Copilot Satelite has been put back to version {restored.Version}.", MessageBoxIcon.Information);
		}
		catch (SetupException error)
		{
			Say(error.Message, MessageBoxIcon.Error);
		}
	}

	// A damaged installation record must not stop an installation replacing it, because replacing it is the
	// repair. It still matters for removal, where it decides what may be deleted.
	private static InstallManifest? Safely(Func<InstallManifest?> read)
	{
		try
		{
			return read();
		}
		catch (SetupException)
		{
			return null;
		}
	}

	private static void Say(string message, MessageBoxIcon icon)
	{
		MessageBox.Show(message, Title, MessageBoxButtons.OK, icon);
	}
}
