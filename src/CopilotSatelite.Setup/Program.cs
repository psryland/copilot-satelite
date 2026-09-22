using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;

namespace CopilotSatelite.Setup;

// Presents one downloadable executable while delegating installation decisions and mutations to the packaged
// application, so the setup wrapper cannot drift from the installer's established behavior.
internal static class Program
{
	private const string PayloadName = "CopilotSatelite.Setup.payload.zip";
	private const string ApplicationName = "CopilotSatelite.exe";
	private const string ExtensionName = "extension/extension.mjs";

	// Verifies or runs the embedded payload. Extraction is isolated and removed after the real installer exits.
	[STAThread]
	private static int Main(string[] args)
	{
		if (args is ["--verify"])
			return Verify();

		if (args.Length != 0)
		{
			MessageBox.Show(
				$"“{args[0]}” is not something Copilot Satelite Setup understands.",
				"Copilot Satelite Setup",
				MessageBoxButtons.OK,
				MessageBoxIcon.Warning);
			return 1;
		}

		var temporary = Path.Combine(Path.GetTempPath(), "CopilotSatelite", Guid.NewGuid().ToString("N"));
		try
		{
			// Validate before writing anything so a truncated download cannot launch a partial installer.
			using var payload = OpenPayload();
			using var archive = new ZipArchive(payload, ZipArchiveMode.Read);
			Validate(archive);

			Directory.CreateDirectory(temporary);
			archive.ExtractToDirectory(temporary);

			// The packaged application owns all confirmation, upgrade, startup and extension-install behavior.
			var start = new ProcessStartInfo(Path.Combine(temporary, ApplicationName))
			{
				UseShellExecute = true,
			};
			start.ArgumentList.Add("--install");
			using var installer = Process.Start(start)
				?? throw new InvalidOperationException("Windows did not start the Copilot Satelite installer.");
			installer.WaitForExit();
			return installer.ExitCode;
		}
		catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
		{
			MessageBox.Show(
				$"Copilot Satelite Setup could not run.\n\n{error.Message}",
				"Copilot Satelite Setup",
				MessageBoxButtons.OK,
				MessageBoxIcon.Error);
			return 1;
		}
		finally
		{
			Cleanup(temporary);
		}
	}

	// Confirms the published executable contains the complete payload without opening installation UI.
	private static int Verify()
	{
		try
		{
			using var payload = OpenPayload();
			using var archive = new ZipArchive(payload, ZipArchiveMode.Read);
			Validate(archive);
			return 0;
		}
		catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
		{
			return 1;
		}
	}

	// Returns the payload embedded by the publishing script.
	private static Stream OpenPayload()
	{
		return Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadName)
			?? throw new InvalidDataException("The setup executable does not contain its installation payload.");
	}

	// Rejects a payload that cannot install both the tray application and its matching session extension.
	private static void Validate(ZipArchive archive)
	{
		var files = archive.Entries
			.Select(entry => entry.FullName.Replace('\\', '/'))
			.ToHashSet(StringComparer.OrdinalIgnoreCase);

		if (!files.Contains(ApplicationName))
			throw new InvalidDataException($"The installation payload does not contain {ApplicationName}.");

		if (!files.Contains(ExtensionName))
			throw new InvalidDataException($"The installation payload does not contain {ExtensionName}.");
	}

	// Removes only the unique extraction directory created by this process and reports residue rather than
	// broadening the deletion scope after an unexpected filesystem failure.
	private static void Cleanup(string temporary)
	{
		if (!Directory.Exists(temporary))
			return;

		try
		{
			Directory.Delete(temporary, recursive: true);
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException)
		{
			MessageBox.Show(
				$"Setup completed, but its temporary files could not be removed from:\n{temporary}\n\n{error.Message}",
				"Copilot Satelite Setup",
				MessageBoxButtons.OK,
				MessageBoxIcon.Warning);
		}
	}
}
