using CopilotSatelite.Core;

namespace CopilotSatelite.Tray;

internal static class Program
{
	[STAThread]
	private static void Main(string[] args)
	{
		ApplicationConfiguration.Initialize();

		if (args.Length != 0)
		{
			MessageBox.Show(
				$"\u201c{args[0]}\u201d is not something Copilot Satelite understands.",
				"Copilot Satelite", MessageBoxButtons.OK, MessageBoxIcon.Warning);
			return;
		}

		Run();
	}

	private static void Run()
	{
		// Two copies would fight over the same identity files and the same listening port, and each would
		// answer half the pairing attempts, so the second one steps aside.
		using var only_one = new Mutex(true, @"Local\CopilotSatelite.Tray", out var is_first);
		if (!is_first)
		{
			MessageBox.Show(
				"Copilot Satelite is already running. Look for it in the notification area.",
				"Copilot Satelite", MessageBoxButtons.OK, MessageBoxIcon.Information);
			return;
		}

		TrayShell shell;
		try
		{
			shell = new TrayShell();
		}
		catch (MachineStoreException error)
		{
			// Carrying on would mean quietly adopting a new identity that every paired machine would refuse
			// without saying why, so the reason is put in front of the user instead.
			MessageBox.Show(error.Message, "Copilot Satelite", MessageBoxButtons.OK, MessageBoxIcon.Error);
			return;
		}

		using (shell)
			Application.Run();
	}
}
